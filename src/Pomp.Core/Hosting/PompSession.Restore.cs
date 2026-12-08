using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        /// <summary>Most messages put back into the chat after a session switch (the newest ones).</summary>
        internal const int RestoredMessageLimit = 120;

        private const int RestoredTextLimit = 20000;

        /// <summary>
        /// Rebuild chat from the active branch without executing tools or resubmitting prompts.
        /// </summary>
        private async Task RestoreTranscriptAsync(OmpConnection connection, CancellationToken token, ChatMessageBranch? branch = null)
        {
            string root; string? sessionId, teamId;
            lock (_stateLock)
            {
                root = _workingDirectory; sessionId = _info.SessionId;
                teamId = _partner.Kind == "team" && _partnerSession == sessionId ? _partner.Id : null;
            }
            void CheckCurrent()
            {
                token.ThrowIfCancellationRequested();
                lock (_stateLock)
                    if (!ReferenceEquals(connection, _epochConnection) || root != _workingDirectory || sessionId != _info.SessionId)
                        throw new OperationCanceledException(token);
            }
            CheckCurrent();
            IEnumerable<JObject> messages;
            try
            {
                branch ??= await ReadMessageBranchAsync(connection, token).ConfigureAwait(false);
                messages = branch.Messages(includeTeamResults: teamId != null);
                lock (_stateLock)
                    if (sessionId != null && ReferenceEquals(connection, _epochConnection) && sessionId == _info.SessionId)
                    { SetBubbleScopeLocked(connection, sessionId); _bubbleCursor = branch.Leaf; }
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is TimeoutException)
            {
                // An older/limited engine can still show its transcript. Do not invent action targets for it.
                var response = await connection.SendCommandAsync(new JObject { ["type"] = "get_messages" }, TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
                if (!response.Success || !(response.Data?["messages"] is JArray all))
                    throw new InvalidOperationException(response.Error ?? "Could not read the conversation transcript.", ex);
                messages = all.OfType<JObject>();
            }
            CheckCurrent();

            var turn = new RestoredTurn();
            var shown = new Queue<(RestoredTurn Turn, string Role, string Text, ChatEditorContext? EditorContext, ChatAdvisorNotesPayload? Notes, object? Card, List<ChatAttachment>? RequestFiles, JObject? Message)>(RestoredMessageLimit);
            var skipped = 0;
            void Show(string role, string text = "", ChatEditorContext? editorContext = null, ChatAdvisorNotesPayload? notes = null,
                object? card = null, List<ChatAttachment>? requestFiles = null, JObject? message = null)
            {
                if (shown.Count == RestoredMessageLimit) { shown.Dequeue(); skipped++; }
                shown.Enqueue((turn, role, text, editorContext, notes, card, requestFiles, message));
            }
            var pendingTools = new Dictionary<string, RestoredTool>(StringComparer.Ordinal);
            void AddTool(string? callId, string? name, JObject? args, JObject? result = null)
            {
                if (string.IsNullOrEmpty(callId) || string.IsNullOrEmpty(name)) return;
                if (!pendingTools.TryGetValue(callId!, out var tool))
                {
                    tool = new RestoredTool(callId!, name!);
                    Show("tool", card: tool);
                    pendingTools.Add(callId!, tool);
                }
                if (args != null) tool.Args = args;
                if (result != null)
                {
                    tool.Result = result;
                    pendingTools.Remove(callId!);
                }
                if (turn.Status != "error" && turn.Status != "aborted") turn.Status = tool.IsTerminalYield ? "completed" : null;
            }
            Queue<ChatTeamMessagePayload>? exchanges = null;
            if (sessionId != null && teamId != null)
            {
                try { exchanges = TeamMessageJournal.Read(root, sessionId, teamId, RestoredMessageLimit); }
                catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
                { _logger.Warn("Could not restore the team exchange: " + ex.Message); }
            }
            // Native messages and IRC deliveries both carry Unix milliseconds. Keep the engine's
            // branch order and the observed delivery order, including two identical sends in one ms.
            void ShowExchangesBefore(long? stamp)
            {
                while (exchanges != null && exchanges.Count != 0 && (!stamp.HasValue || exchanges.Peek().Timestamp < stamp.Value))
                    Show("team", card: exchanges.Dequeue());
            }
            // What this conversation sent to other agents and teams, and how it ended ("pomp-relay" custom messages, PompSession.Relay.cs).
            var relaySent = new HashSet<string>(StringComparer.Ordinal); var relayResults = new Dictionary<string, ChatRelayResultPayload>(StringComparer.Ordinal);
            var teamRoles = teamId == null ? null : new HashSet<string>(StringComparer.Ordinal);
            var teamJobs = teamId == null ? null : new Dictionary<string, string>(StringComparer.Ordinal);
            var teamResultStamps = teamId == null ? null : new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var message in messages)
            {
                if (exchanges?.Count > 0 && MessageTimestamp(message) is long stamp) ShowExchangesBefore(stamp);
                var role = message.GetString("role");
                if (teamId != null && role == "user" && ChatMessageBranch.IsUserRequest(message))
                    ReadTeamRoles(ChatMessageBranch.RequestText(message), teamId, teamRoles!);
                if (teamId != null && IsResultDelivery(message))
                {
                    // Keep the native tool card at its start and the author's report at delivery, before the lead's synthesis.
                    if (role == "toolResult") AddTool(message.GetString("toolCallId"), message.GetString("toolName"), null, message);
                    foreach (var report in TeamResults(message, teamId, teamRoles!, teamJobs!, teamResultStamps!, enroll: true))
                        Show("team", card: report);
                    continue;
                }
                if (role == "custom" && message.GetString("customType") == "advisor" && !(message["display"]?.Type == JTokenType.Boolean && !(bool)message["display"]!))
                {
                    // The notes advisors gave, where they came in the conversation.
                    var notes = AdvisorNotesPayload(message);
                    if (notes.Notes.Count > 0) Show("advisor", notes: notes);
                    continue;
                }

                if (role == "custom" && message.GetString("customType") == RelayCustomType)
                {
                    // Each once, where the engine has it: a record written twice (an unconfirmed write, sent again) is one entry.
                    var details = message["details"] as JObject;
                    if (RelaySentFromRecord(details) is ChatRelaySentPayload sent) { if (relaySent.Add(sent.RelayId)) { sent.Timestamp ??= MessageTimestamp(message); Show("relay", card: sent); } }
                    else if (RelayResultFromRecord(details) is ChatRelayResultPayload result && !relayResults.ContainsKey(result.RelayId)) { relayResults[result.RelayId] = result; Show("relay", card: result); }
                    continue;
                }

                if (message.GetString("type") == "custom" && message.GetString("customType") == "tool_execution_start")
                {
                    var start = message.GetObject("data");
                    var callId = start.GetString("toolCallId");
                    // The execution marker only has an argument summary; keep the full arguments from the assistant if present.
                    if (callId != null && !pendingTools.ContainsKey(callId))
                        AddTool(callId, start.GetString("toolName"), start.GetObject("args"));
                    continue;
                }
                if (role == "toolResult")
                {
                    AddTool(message.GetString("toolCallId"), message.GetString("toolName"), null, message);
                    continue;
                }
                if (role == "user")
                {
                    if (!ChatMessageBranch.IsUserRequest(message)) continue;
                    pendingTools.Clear();
                    turn = new RestoredTurn();
                }
                if (role != "user" && role != "assistant")
                {
                    continue;
                }

                var text = MessageText(message["content"]);
                var editorContext = role == "user" ? PromptDisplay.EditorContext(text, root) : null;
                var requestFiles = role == "user" ? PromptDisplay.RequestFiles(text) : null;
                if (role == "user")
                {
                    text = PromptDisplay.UserText(text, keepRoutingBrief: true);
                }

                if (role == "assistant")
                {
                    var reason = message.GetString("stopReason");
                    turn.Status = reason == "toolUse" ? null : NormalizeStatus(reason);
                }
                if (role == "assistant" || text.Length > 0 || requestFiles?.Count > 0 || PromptDisplay.ReferenceAttachments(ChatMessageBranch.RequestText(message)) != null)
                {
                    if (text.Length > RestoredTextLimit)
                        text = role == "assistant" && turn.Status == "aborted" ? "…" + text.Substring(text.Length - RestoredTextLimit + 1) : text.Substring(0, RestoredTextLimit);
                    Show(role!, text, editorContext, requestFiles: requestFiles, message: message);
                }
                if (role == "assistant" && message["content"] is JArray blocks)
                    foreach (var block in blocks.OfType<JObject>())
                        if (block.GetString("type") == "toolCall")
                            AddTool(block.GetString("id"), block.GetString("name"), block.GetObject("arguments"));
            }
            ShowExchangesBefore(null);

            if (shown.Count == 0)
            {
                CheckCurrent();
                PostUnsavedRelay(sessionId, relaySent, relayResults.Keys);
                return;
            }

            CheckCurrent();
            PostNotice("info", skipped > 0
                ? SetupText.Get("이전 대화의 최근 항목 " + RestoredMessageLimit + "개를 다시 표시했어요.", "Showing the last " + RestoredMessageLimit + " items of this conversation.")
                : SetupText.Get("이전 대화 내용을 다시 표시했어요.", "Showing this conversation again."));

            string? openPrompt = null;
            RestoredTurn? openTurn = null;
            var index = 0;
            foreach (var (itemTurn, role, text, editorContext, notes, card, requestFiles, message) in shown)
            {
                CheckCurrent();
                index++;
                if (notes != null)
                {
                    _ui.Post(UiMessageTypes.ChatAdvisorNotes, notes);
                    continue;
                }

                if (card is ChatTeamMessagePayload exchange)
                {
                    _ui.Post(UiMessageTypes.ChatTeamMessage, exchange, UiDelivery.Transcript, () =>
                    {
                        lock (_stateLock) return !token.IsCancellationRequested && ReferenceEquals(connection, _epochConnection)
                            && root == _workingDirectory && sessionId == _info.SessionId && _partnerSession == sessionId
                            && _partner.Kind == "team" && _partner.Id == exchange.TeamId;
                    });
                    continue;
                }

                if (card is ChatRelaySentPayload sent)
                {
                    // Ended: the kept outcome. Still on its way in this window: where it stands now. Else its outcome was never recorded.
                    if (relayResults.TryGetValue(sent.RelayId, out var ended)) { sent.Status = ended.Status; sent.SessionId = ended.SessionId; }
                    else ApplyLiveRelayState(root, sessionId, sent);
                    _ui.Post(UiMessageTypes.ChatRelaySent, sent);
                    continue;
                }

                if (card is ChatRelayResultPayload outcome)
                {
                    _ui.Post(UiMessageTypes.ChatRelayResult, outcome);
                    continue;
                }

                var row = branch == null ? null : message?.Parent?.Parent as JObject;
                var entry = row.GetString("id");
                var id = "restored-" + (entry ?? index.ToString(CultureInfo.InvariantCulture));
                if (role == "user")
                {
                    if (openPrompt != null)
                    {
                        _ui.Post(UiMessageTypes.ChatTurnEnd, new ChatTurnEndPayload { PromptId = openPrompt, Status = openTurn?.Status ?? "completed" });
                    }

                    openPrompt = id;
                    openTurn = itemTurn;
                    _ui.Post(UiMessageTypes.ChatTurnStarted, new ChatTurnStartedPayload { PromptId = id, Text = text, EditorContext = editorContext, RequestFiles = requestFiles,
                        Attachments = PromptDisplay.ReferenceAttachments(ChatMessageBranch.RequestText(message)), Timestamp = MessageTimestamp(message) });
                    if (row != null) PostStoredMessageTarget(connection, sessionId, role, id, row, branch!);
                    continue;
                }

                if (openPrompt == null)
                {
                    // An answer before any question (a trimmed history): give it a turn of its own.
                    openPrompt = id + "-turn";
                    openTurn = itemTurn;
                    _ui.Post(UiMessageTypes.ChatTurnStarted, new ChatTurnStartedPayload { PromptId = openPrompt, Timestamp = null });
                }

                if (card is RestoredTool tool)
                {
                    // Unpaired starts are intentionally left open: the turn end marks them interrupted, not successful.
                    _ui.Post(UiMessageTypes.ChatToolStart, new ChatToolStartPayload { ToolCallId = tool.Id, ToolName = tool.Name,
                        Args = tool.Args == null ? null : JsonExtensions.Compact(tool.Args, ToolArgumentStringChars), IsHostTool = _registry.TryGet(tool.Name, out _) });
                    if (tool.Result != null)
                    {
                        var output = JsonExtensions.ExtractText(tool.Result);
                        _ui.Post(UiMessageTypes.ChatToolEnd, new ChatToolEndPayload { ToolCallId = tool.Id, ToolName = tool.Name,
                            IsError = tool.Result.GetBool("isError") == true, ResultText = output.Length == 0 ? null : TextUtil.Truncate(output, ToolResultDisplayChars) });
                    }
                    continue;
                }

                var reason = message.GetString("stopReason");
                if (text.Length == 0 && reason != "error") continue; // Tool-only steps and empty abort markers need no blank answer bubble.
                _ui.Post(UiMessageTypes.ChatAssistantStart, new ChatAssistantStartPayload { MessageId = id, Timestamp = MessageTimestamp(message) });
                _ui.Post(UiMessageTypes.ChatAssistantDelta, new ChatAssistantDeltaPayload { MessageId = id, Kind = "text", Delta = text });
                _ui.Post(UiMessageTypes.ChatAssistantEnd, AssistantEndPayload(id, message));
                if (row != null) PostStoredMessageTarget(connection, sessionId, role, id, row, branch!);
            }

            if (openPrompt != null)
            {
                CheckCurrent();
                _ui.Post(UiMessageTypes.ChatTurnEnd, new ChatTurnEndPayload { PromptId = openPrompt, Status = openTurn?.Status ?? "aborted" });
            }

            CheckCurrent();
            PostUnsavedRelay(sessionId, relaySent, relayResults.Keys);
            PublishRestoredRelayStates();
        }

        // Track the native outcome before trimming or merging tool records. An unanswered tail is interrupted;
        // an intervening user steer without a terminal assistant record isn't evidence of a stop.
        private sealed class RestoredTurn { public string? Status; }

        private sealed class RestoredTool
        {
            public RestoredTool(string id, string name) { Id = id; Name = name; }
            public string Id { get; }
            public string Name { get; }
            public JObject? Args;
            public JObject? Result;

            // omp ends the run on a successful yield, except when it returns a list of still-required output types.
            public bool IsTerminalYield
            {
                get
                {
                    if (Name != "yield" || Result == null || Result.GetBool("isError") == true) return false;
                    var details = Result.GetObject("details");
                    return details.GetString("status") != "success" || !(details.GetArray("type") is JArray types)
                        || types.Count == 0 || !types.All(t => t.Type == JTokenType.String);
                }
            }
        }

        /// <summary>After the restored messages: what the engine does not hold yet of this conversation's messages to other tabs, then the outcomes that arrived while it was not shown.</summary>
        private void PostUnsavedRelay(string? sessionId, ISet<string> restoredSent, IEnumerable<string> restoredResults)
        {
            if (string.IsNullOrEmpty(sessionId)) return;
            var host = RelayHost;
            string root;
            lock (_stateLock) root = _workingDirectory;
            PostUnsavedRelayRecords(root, sessionId!, restoredSent, new HashSet<string>(restoredResults, StringComparer.Ordinal));
            if (host == null) return;
            foreach (var update in host.TakeBacklog(root, sessionId!)) PostRelayUpdate(sessionId!, update);
        }

        private static string MessageText(JToken? content)
        {
            if (content?.Type == JTokenType.String)
            {
                return ((string?)content ?? string.Empty).Trim();
            }

            // Narration (thinking the model addressed to the user) restores as answer text, as it showed live.
            return string.Join("\n\n", (content as JArray ?? new JArray()).OfType<JObject>()
                .Select(block => (block.AnswerText() ?? string.Empty).Trim())
                .Where(text => text.Length > 0));
        }
    }
}
