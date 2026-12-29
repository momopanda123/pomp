using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Json;
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        /// <summary>Initial items shown immediately when restoring a long conversation; older items load on demand when scrolling up.</summary>
        internal const int RestoredMessageLimit = 120;

        /// <summary>Conversations up to this many items restore completely in one shot without lazy paging.</summary>
        internal const int ImmediateRestoreThreshold = 160;

        /// <summary>Older items loaded per scroll-up batch.</summary>
        internal const int OlderHistoryPageSize = 80;

        private const int TurnAlignmentLookback = 40;
        private const long OlderPageByteBudget = 512 * 1024;
        private const int TeamExchangeRestoreLimit = 2000;
        private const int RestoredTextLimit = 20000;

        private string? _restoredHistorySession;
        private List<RestoredDisplayItem>? _restoredHistory;

        private void ClearRestoredHistoryLocked()
        {
            _restoredHistorySession = null;
            _restoredHistory = null;
        }

        /// <summary>Forgets the earlier items of a conversation that is no longer current. One whose engine only restarts keeps them, like its transcript.</summary>
        private void ClearRestoredHistory()
        {
            lock (_stateLock) if (_restoredHistorySession != _info.SessionId) ClearRestoredHistoryLocked();
        }

        /// <summary>
        /// Rebuild chat from the active branch without executing tools or resubmitting prompts.
        /// Long conversations show the most recent turns immediately and keep all earlier turns available on scroll-up.
        /// </summary>
        private async Task RestoreTranscriptAsync(OmpConnection connection, CancellationToken token, ChatMessageBranch? branch = null, bool keepAcp = false, bool beginReplayImmediately = false)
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
            var replayBegan = false;
            void BeginReplay()
            {
                if (replayBegan) return;
                replayBegan = true;
                // State delivery wraps a live ready page atomically without polluting _transcript or detached startup replays.
                _ui.Post(UiMessageTypes.ChatReplayBegin, new ChatReplayBeginPayload { Truncated = false }, UiDelivery.State, () =>
                {
                    lock (_stateLock) return !token.IsCancellationRequested && ReferenceEquals(connection, _epochConnection)
                        && root == _workingDirectory && sessionId == _info.SessionId;
                });
            }
            try
            {
            CheckCurrent();
            if (beginReplayImmediately) BeginReplay();
            IEnumerable<JObject> messages;
            try
            {
                branch ??= await ReadMessageBranchAsync(connection, token).ConfigureAwait(false);
                messages = branch.Messages(includeTeamResults: teamId != null);
                lock (_stateLock)
                    if (sessionId != null && ReferenceEquals(connection, _epochConnection) && sessionId == _info.SessionId)
                    { SetBubbleScopeLocked(sessionId); _bubbleCursor = branch.Leaf; }
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is TimeoutException)
            {
                _logger.Warn("Could not read the conversation branch for transcript restore; falling back to get_messages: " + ex.Message);
                // An older/limited engine can still show its transcript. Do not invent action targets for it.
                var response = await connection.SendCommandAsync(new JObject { ["type"] = "get_messages" }, TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
                if (!response.Success || !(response.Data?["messages"] is JArray all))
                    throw new InvalidOperationException(response.Error ?? "Could not read the conversation transcript.", ex);
                messages = all.OfType<JObject>();
            }
            CheckCurrent();

            var turn = new RestoredTurn();
            var rawItems = new List<(RestoredTurn Turn, string Role, string Text, ChatEditorContext? EditorContext, ChatAdvisorNotesPayload? Notes, object? Card, List<ChatAttachment>? RequestFiles, JObject? Message)>();
            void Show(string role, string text = "", ChatEditorContext? editorContext = null, ChatAdvisorNotesPayload? notes = null,
                object? card = null, List<ChatAttachment>? requestFiles = null, JObject? message = null)
            {
                rawItems.Add((turn, role, text, editorContext, notes, card, requestFiles, message));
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
                try { exchanges = TeamMessageJournal.Read(root, sessionId, teamId, TeamExchangeRestoreLimit); }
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
                    if (details.GetString("kind") == "acp" && details.GetString("relayId") is string exchange)
                    {
                        if (!relaySent.Add(exchange)) continue;
                        var acp = ReadAcpExchange(details!);
                        turn = new RestoredTurn { Status = acp.Status };
                        foreach (var item in acp.Messages) Show(item.Role, card: item);
                    }
                    else if (RelaySentFromRecord(details) is ChatRelaySentPayload sent) { if (relaySent.Add(sent.RelayId)) { sent.Timestamp ??= MessageTimestamp(message); Show("relay", card: sent); } }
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
                    // Steered into the running turn: that one goes on. After a stop omp began a run of its own with it.
                    if (turn.Requested && turn.Status != "aborted" && (message.GetBool("steering") == true || message.GetBool("liveSteered") == true)) turn.Status = null;
                    else
                    {
                        pendingTools.Clear();
                        turn = new RestoredTurn();
                    }
                    turn.Requested = true;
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
                    // User prompts already fit the transport budget. Cutting them here can bisect a code
                    // reference and turn a restored copy into ordinary, incomplete JSON.
                    if (role == "assistant" && text.Length > RestoredTextLimit)
                        text = turn.Status == "aborted" ? "…" + text.Substring(text.Length - RestoredTextLimit + 1) : text.Substring(0, RestoredTextLimit);
                    Show(role!, text, editorContext, requestFiles: requestFiles, message: message);
                }
                if (role == "assistant" && message["content"] is JArray blocks)
                    foreach (var block in blocks.OfType<JObject>())
                        if (block.GetString("type") == "toolCall")
                            AddTool(block.GetString("id"), block.GetString("name"), block.GetObject("arguments"));
            }
            ShowExchangesBefore(null);

            var allItems = MaterializeRestoredItems(rawItems, branch, root, sessionId, relayResults);
            if (allItems.Count == 0)
            {
                CheckCurrent();
                lock (_stateLock) ClearRestoredHistoryLocked();
                PostUnsavedRelay(sessionId, relaySent, relayResults.Keys);
                return;
            }

            CheckCurrent();

            var initialTarget = allItems.Count <= ImmediateRestoreThreshold
                ? 0
                : AlignToTurnStart(allItems, allItems.Count - RestoredMessageLimit, TurnAlignmentLookback);
            var startIndex = FitInitialSliceBudget(allItems, initialTarget);
            var acpContext = keepAcp || allItems.Any(item => item.Acp != null) ? AcpHistoryPrompt(allItems) : null;

            lock (_stateLock)
            {
                if (!ReferenceEquals(connection, _epochConnection) || root != _workingDirectory || sessionId != _info.SessionId)
                    throw new OperationCanceledException(token);
                if (sessionId != null)
                {
                    // Bind every restored bubble's entryId now so Fork/Retry works immediately on both initial and scroll-loaded older items.
                    SetBubbleScopeLocked(sessionId);
                    if (acpContext != null && _acpClient == null) _acpContext = (sessionId, null, acpContext);
                    _acpTranscript.Clear();
                    foreach (var item in allItems)
                    {
                        if (item.Acp != null)
                        {
                            if (item.Acp.Index == 0) _acpTranscript.Add(item.Acp.Exchange);
                            _acpTargets[(item.Role, item.Id)] = item.Acp;
                        }
                        else if (item.EntryId != null && (item.Role == "user" || item.Role == "assistant"))
                            RegisterStoredBubbleTargetLocked(connection, sessionId, item.Role, item.Id, item.EntryId);
                    }
                }
                if (startIndex > 0 && sessionId != null)
                {
                    _restoredHistorySession = sessionId;
                    _restoredHistory = allItems;
                }
                else
                {
                    ClearRestoredHistoryLocked();
                }
            }

            BeginReplay();
            EmitRestoredSlice(allItems, startIndex, allItems.Count, sessionId, (type, payload, teamCheck) =>
            {
                CheckCurrent();
                if (teamCheck != null)
                {
                    _ui.Post(type, payload, UiDelivery.Transcript, () =>
                    {
                        lock (_stateLock) return !token.IsCancellationRequested && ReferenceEquals(connection, _epochConnection)
                            && root == _workingDirectory && sessionId == _info.SessionId && _partnerSession == sessionId
                            && _partner.Kind == "team" && _partner.Id == teamCheck;
                    });
                }
                else
                {
                    _ui.Post(type, payload);
                }
            });

            if (startIndex > 0 && sessionId != null)
            {
                CheckCurrent();
                // Announce older history after the initial slice has been posted so a live page has already
                // populated its viewport and scrolled to the bottom before scroll-up loading becomes eligible.
                _ui.SetOlderHistory(sessionId, startIndex);
            }

            CheckCurrent();
            PostUnsavedRelay(sessionId, relaySent, relayResults.Keys);
            PublishRestoredRelayStates();
            RestoreSideQuestionAsync(connection, sessionId, token).Forget(_logger, "restore the side question");
            }
            finally
            {
                if (replayBegan)
                {
                    _ui.Post(UiMessageTypes.ChatReplayEnd, new JObject(), UiDelivery.State, () =>
                    {
                        lock (_stateLock) return ReferenceEquals(connection, _epochConnection)
                            && root == _workingDirectory && sessionId == _info.SessionId;
                    });
                }
            }
        }

        /// <summary>
        /// The newest side question omp keeps with a reopened conversation. Its answer can have ended after the page left and before this
        /// engine started; a page that has no panel for it ignores the record.
        /// </summary>
        private async Task RestoreSideQuestionAsync(OmpConnection connection, string? sessionId, CancellationToken token)
        {
            long sequence;
            lock (_stateLock) sequence = _btwSequence;
            var response = await connection.SendCommandAsync(new JObject { ["type"] = "get_btw_history" }, TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
            if (!response.Success || !(response.Data?["records"] is JArray records) || !(records.FirstOrDefault() is JObject record)) return;
            _ui.Post(UiMessageTypes.BtwRecord, new BtwRecordPayload { Record = WithoutBtwContext(record)! }, UiDelivery.State, () =>
            {
                // A question asked or answered meanwhile is newer than the saved one.
                lock (_stateLock) return ReferenceEquals(connection, _epochConnection) && sessionId == _info.SessionId && sequence == _btwSequence;
            });
        }

        private List<RestoredDisplayItem> MaterializeRestoredItems(
            List<(RestoredTurn Turn, string Role, string Text, ChatEditorContext? EditorContext, ChatAdvisorNotesPayload? Notes, object? Card, List<ChatAttachment>? RequestFiles, JObject? Message)> rawItems,
            ChatMessageBranch? branch,
            string root,
            string? sessionId,
            Dictionary<string, ChatRelayResultPayload> relayResults)
        {
            var items = new List<RestoredDisplayItem>(rawItems.Count);
            var index = 0;
            foreach (var (itemTurn, role, text, editorContext, notes, card, requestFiles, message) in rawItems)
            {
                index++;
                if (notes != null)
                {
                    items.Add(new RestoredDisplayItem { Turn = itemTurn, Role = "advisor", Notes = notes });
                    continue;
                }
                if (card is ChatTeamMessagePayload exchange)
                {
                    items.Add(new RestoredDisplayItem { Turn = itemTurn, Role = "team", TeamMessage = exchange });
                    continue;
                }
                if (card is ChatRelaySentPayload sent)
                {
                    if (relayResults.TryGetValue(sent.RelayId, out var ended)) { sent.Status = ended.Status; sent.SessionId = ended.SessionId; }
                    else ApplyLiveRelayState(root, sessionId, sent);
                    items.Add(new RestoredDisplayItem { Turn = itemTurn, Role = "relaySent", RelaySent = sent });
                    continue;
                }
                if (card is ChatRelayResultPayload outcome)
                {
                    items.Add(new RestoredDisplayItem { Turn = itemTurn, Role = "relayResult", RelayResult = outcome });
                    continue;
                }
                if (card is AcpBubble acp)
                {
                    items.Add(AcpDisplayItem(acp, itemTurn, root));
                    continue;
                }
                if (card is RestoredTool tool)
                {
                    var toolStart = new ChatToolStartPayload
                    {
                        ToolCallId = tool.Id,
                        ToolName = tool.Name,
                        Args = tool.Args == null ? null : JsonExtensions.Compact(tool.Args, ToolArgumentStringChars),
                        IsHostTool = _registry.TryGet(tool.Name, out _),
                    };
                    ChatToolEndPayload? toolEnd = null;
                    if (tool.Result != null)
                    {
                        var output = JsonExtensions.ExtractText(tool.Result);
                        toolEnd = new ChatToolEndPayload
                        {
                            ToolCallId = tool.Id,
                            ToolName = tool.Name,
                            IsError = tool.Result.GetBool("isError") == true,
                            ResultText = output.Length == 0 ? null : TextUtil.Truncate(output, ToolResultDisplayChars),
                        };
                    }
                    items.Add(new RestoredDisplayItem
                    {
                        Turn = itemTurn,
                        Role = "tool",
                        Id = "restored-tool-" + index.ToString(CultureInfo.InvariantCulture),
                        ToolStart = toolStart,
                        ToolEnd = toolEnd,
                    });
                    continue;
                }

                var row = branch == null ? null : message?.Parent?.Parent as JObject;
                var entry = row.GetString("id");
                var id = "restored-" + (entry ?? index.ToString(CultureInfo.InvariantCulture));
                var request = entry != null && branch != null ? branch.RequestFor(entry) : null;
                var retryEntryId = request?.GetString("id");
                var canRetry = ChatMessageBranch.CanRetry(request);

                if (role == "user")
                {
                    var raw = ChatMessageBranch.RequestText(message);
                    items.Add(new RestoredDisplayItem
                    {
                        Turn = itemTurn,
                        Role = "user",
                        Id = id,
                        Text = text,
                        Timestamp = MessageTimestamp(message),
                        EditorContext = editorContext,
                        HasEditorContext = PromptDisplay.HasEditorContext(raw),
                        ReadOnly = PromptDisplay.IsReadOnlyRequest(raw),
                        RequestFiles = requestFiles,
                        Attachments = PromptDisplay.ReferenceAttachments(raw),
                        Team = raw == null ? null : PromptDisplay.RequestTeam(raw),
                        EntryId = entry,
                        RetryEntryId = retryEntryId,
                        CanRetry = canRetry,
                    });
                    continue;
                }

                var reason = message.GetString("stopReason");
                if (text.Length == 0 && reason != "error") continue; // Tool-only steps and empty abort markers need no blank answer bubble.
                items.Add(new RestoredDisplayItem
                {
                    Turn = itemTurn,
                    Role = "assistant",
                    Id = id,
                    Text = text,
                    Timestamp = MessageTimestamp(message),
                    AssistantEnd = AssistantEndPayload(id, message),
                    EntryId = entry,
                    RetryEntryId = retryEntryId,
                    CanRetry = canRetry,
                });
            }

            // Track which item is the final turn-scoped item of each turn so paging mid-turn never emits a bogus aborted banner.
            for (var i = 0; i < items.Count; i++)
            {
                var role = items[i].Role;
                if (role == "user") items[i].Turn.Request ??= items[i];
                if (role == "user" || role == "assistant" || role == "tool")
                    items[i].Turn.LastItemIndex = i;
            }
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i].Turn.LastItemIndex == i)
                    items[i].EndsTurn = true;
            }
            return items;
        }

        private static int AlignToTurnStart(List<RestoredDisplayItem> items, int index, int maxLookback)
        {
            if (index <= 0) return 0;
            var floor = Math.Max(0, index - maxLookback);
            for (var i = index; i >= floor; i--)
                if (items[i].Role == "user" && !items[i].Steered) return i;
            return index;
        }

        private const long InitialRestoreByteBudget = 1536 * 1024;

        private static int FitInitialSliceBudget(List<RestoredDisplayItem> items, int startIndex)
        {
            long bytes = 0;
            var floor = items.Count;
            for (var i = items.Count - 1; i >= startIndex; i--)
            {
                var itemBytes = EstimateDisplayItemBytes(items[i]);
                if (floor < items.Count && bytes + itemBytes > InitialRestoreByteBudget) break;
                bytes += itemBytes;
                floor = i;
            }
            return Math.Max(startIndex, floor);
        }

        private static long EstimateDisplayItemBytes(RestoredDisplayItem item)
        {
            long bytes = 512 + item.Text.Length * 2L;
            if (item.ToolStart?.Args != null) bytes += item.ToolStart.Args.ToString(Newtonsoft.Json.Formatting.None).Length;
            if (item.ToolEnd?.ResultText != null) bytes += item.ToolEnd.ResultText.Length * 2L;
            if (item.TeamMessage?.Text != null) bytes += item.TeamMessage.Text.Length * 2L;
            if (item.RelaySent?.Text != null) bytes += item.RelaySent.Text.Length * 2L;
            if (item.RelayResult?.Text != null) bytes += item.RelayResult.Text.Length * 2L;
            if (item.Notes != null)
                foreach (var note in item.Notes.Notes) bytes += 128 + note.Note.Length * 2L;
            return bytes;
        }

        private static void EmitRestoredSlice(
            List<RestoredDisplayItem> items,
            int from,
            int to,
            string? sessionId,
            Action<string, object, string?> emit)
        {
            string? openPrompt = null;
            RestoredTurn? openTurn = null;
            var openTurnEnded = false;
            for (var i = from; i < to; i++)
            {
                var item = items[i];
                if (item.Role == "advisor" && item.Notes != null)
                {
                    emit(UiMessageTypes.ChatAdvisorNotes, item.Notes, null);
                    continue;
                }
                if (item.Role == "team" && item.TeamMessage != null)
                {
                    emit(UiMessageTypes.ChatTeamMessage, item.TeamMessage, item.TeamMessage.TeamId);
                    continue;
                }
                if (item.Role == "relaySent" && item.RelaySent != null)
                {
                    emit(UiMessageTypes.ChatRelaySent, item.RelaySent, null);
                    continue;
                }
                if (item.Role == "relayResult" && item.RelayResult != null)
                {
                    emit(UiMessageTypes.ChatRelayResult, item.RelayResult, null);
                    continue;
                }
                if (openPrompt == null && (item.Steered || item.Role is "assistant" or "tool"))
                {
                    // The start of a paged slice is inside a turn: a synthetic opener, under the limit of the request on the earlier page.
                    openPrompt = item.Id + "-turn";
                    openTurn = item.Turn;
                    emit(UiMessageTypes.ChatTurnStarted, new ChatTurnStartedPayload { PromptId = openPrompt, ReadOnly = item.Turn.Request?.ReadOnly == true, Timestamp = null }, null);
                }
                if (item.Steered)
                {
                    openTurnEnded = item.EndsTurn;
                    emit(UiMessageTypes.ChatSteered, new ChatSteeredPayload
                    {
                        SteerId = item.Id,
                        Text = item.Text,
                        EditorContext = item.EditorContext,
                        RequestFiles = item.RequestFiles,
                        Attachments = item.Attachments,
                        Timestamp = item.Timestamp,
                    }, null);
                    if (item.EntryId != null && sessionId != null)
                        emit(UiMessageTypes.ChatMessageTarget, BuildStoredMessageTargetPayload(sessionId, "user", item.Id, item.EntryId, item.RetryEntryId, item.CanRetry), null);
                    continue;
                }
                if (item.Role == "user")
                {
                    if (openPrompt != null)
                    {
                        emit(UiMessageTypes.ChatTurnEnd, new ChatTurnEndPayload { PromptId = openPrompt, Status = openTurn?.Status ?? "completed" }, null);
                    }
                    openPrompt = item.Id;
                    openTurn = item.Turn;
                    openTurnEnded = item.EndsTurn;
                    emit(UiMessageTypes.ChatTurnStarted, new ChatTurnStartedPayload
                    {
                        PromptId = item.Id,
                        Team = item.Team, Main = item.Team == null ? true : null,
                        Text = item.Text,
                        EditorContext = item.EditorContext,
                        HasEditorContext = item.HasEditorContext,
                        ReadOnly = item.ReadOnly,
                        RequestFiles = item.RequestFiles,
                        Attachments = item.Attachments,
                        Timestamp = item.Timestamp,
                    }, null);
                    if (item.EntryId != null && sessionId != null)
                        emit(UiMessageTypes.ChatMessageTarget, BuildStoredMessageTargetPayload(sessionId, "user", item.Id, item.EntryId, item.RetryEntryId, item.CanRetry), null);
                    continue;
                }

                openTurnEnded = item.EndsTurn;

                if (item.Role == "tool" && item.ToolStart != null)
                {
                    emit(UiMessageTypes.ChatToolStart, item.ToolStart, null);
                    if (item.ToolEnd != null) emit(UiMessageTypes.ChatToolEnd, item.ToolEnd, null);
                    continue;
                }

                if (item.Role == "assistant" && item.AssistantEnd != null)
                {
                    emit(UiMessageTypes.ChatAssistantStart, new ChatAssistantStartPayload { MessageId = item.Id, Timestamp = item.Timestamp }, null);
                    emit(UiMessageTypes.ChatAssistantDelta, new ChatAssistantDeltaPayload { MessageId = item.Id, Kind = "text", Delta = item.Text }, null);
                    emit(UiMessageTypes.ChatAssistantEnd, item.AssistantEnd, null);
                    if (item.EntryId != null && sessionId != null)
                        emit(UiMessageTypes.ChatMessageTarget, BuildStoredMessageTargetPayload(sessionId, "assistant", item.Id, item.EntryId, item.RetryEntryId, item.CanRetry), null);
                }
            }

            if (openPrompt != null)
            {
                var status = !openTurnEnded
                    ? "completed"
                    : to == items.Count
                        ? openTurn?.Status ?? "aborted"
                        : openTurn?.Status ?? "completed";
                emit(UiMessageTypes.ChatTurnEnd, new ChatTurnEndPayload { PromptId = openPrompt, Status = status }, null);
            }
        }

        /// <summary>
        /// Serves the next older page when the user scrolls near the top of the transcript: first what no longer fits the replay log, then the
        /// restored items from before it.
        /// </summary>
        private void HandleLoadOlderHistory(JObject args)
        {
            var requestId = args.GetString("requestId") ?? string.Empty;
            var sessionId = args.GetString("sessionId");
            var beforeToken = args["before"];
            var before = beforeToken?.Type == JTokenType.Integer ? (int)Math.Min(int.MaxValue, Math.Max(0, (long)beforeToken)) : -1;

            List<RestoredDisplayItem>? history;
            string? partnerTeam = null;
            bool current;
            lock (_stateLock)
            {
                current = !string.IsNullOrEmpty(sessionId) && sessionId == _info.SessionId;
                history = current && _restoredHistorySession == sessionId ? _restoredHistory : null;
                if (_partner.Kind == "team" && _partnerSession == sessionId) partnerTeam = _partner.Id;
            }

            if (current && _ui.ReadOlder(before) is (JArray logged, int next))
            {
                _ui.Post(UiMessageTypes.ChatOlderLoaded, new { requestId, sessionId, ok = true, before, nextCursor = next, remaining = next, frames = logged }, UiDelivery.State);
                return;
            }

            if (history == null || before < 0)
            {
                _ui.Post(UiMessageTypes.ChatOlderLoaded, new { requestId, sessionId, ok = false, stale = true }, UiDelivery.State);
                return;
            }

            var end = Math.Min(before, history.Count);
            if (end <= 0)
            {
                _ui.Post(UiMessageTypes.ChatOlderLoaded, new { requestId, sessionId, ok = true, before = 0, nextCursor = 0, remaining = 0, frames = new JArray() }, UiDelivery.State);
                return;
            }

            var start = AlignToTurnStart(history, Math.Max(0, end - OlderHistoryPageSize), TurnAlignmentLookback);
            JArray frames;
            while (true)
            {
                frames = new JArray();
                long bytes = 0;
                EmitRestoredSlice(history, start, end, sessionId, (type, payload, teamCheck) =>
                {
                    if (teamCheck != null && teamCheck != partnerTeam) return;
                    var frame = new JObject
                    {
                        ["type"] = type,
                        ["payload"] = payload as JObject ?? PompJson.ToJObject(payload),
                    };
                    bytes += Encoding.UTF8.GetByteCount(frame.ToString(Newtonsoft.Json.Formatting.None)) + 1;
                    frames.Add(frame);
                });
                if (bytes <= OlderPageByteBudget || end - start <= 1) break;
                // Trim from the front while keeping at least one item so a single message never overflows the UI hub budget.
                start = Math.Min(end - 1, start + Math.Max(1, (end - start) / 2));
            }

            _ui.Post(UiMessageTypes.ChatOlderLoaded, new
            {
                requestId,
                sessionId,
                ok = true,
                before = end,
                nextCursor = start,
                remaining = start,
                frames,
            }, UiDelivery.State);
        }

        // Track the native outcome before trimming or merging tool records. An unanswered tail is interrupted;
        // an intervening user steer without a terminal assistant record isn't evidence of a stop.
        private sealed class RestoredTurn
        {
            public string? Status;
            /// <summary>A user message began it: a steered one after that belongs to it.</summary>
            public bool Requested;
            /// <summary>The message that began it, as shown; later user messages of the turn were steered into it.</summary>
            public RestoredDisplayItem? Request;
            public int LastItemIndex = -1;
        }

        private sealed class RestoredDisplayItem
        {
            public RestoredTurn Turn = null!;
            public bool Steered => Role == "user" && Turn.Request != null && !ReferenceEquals(Turn.Request, this);
            public bool EndsTurn;
            public string Role = string.Empty;
            public string Id = string.Empty;
            public string Text = string.Empty;
            public long? Timestamp;
            public ChatEditorContext? EditorContext;
            public bool HasEditorContext;
            public bool ReadOnly;
            public string? Team;
            public List<ChatAttachment>? RequestFiles;
            public List<ChatAttachment>? Attachments;
            public ChatAssistantEndPayload? AssistantEnd;
            public ChatToolStartPayload? ToolStart;
            public ChatToolEndPayload? ToolEnd;
            public ChatAdvisorNotesPayload? Notes;
            public ChatTeamMessagePayload? TeamMessage;
            public ChatRelaySentPayload? RelaySent;
            public ChatRelayResultPayload? RelayResult;
            public string? EntryId;
            public string? RetryEntryId;
            public bool CanRetry;
            public AcpBubble? Acp;
        }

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
            if (host != null) DeliverBacklog(host, root, sessionId!, restoring: true);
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
