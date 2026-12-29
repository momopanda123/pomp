using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.AgentClients;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Permissions;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        // Per connection. A session/load emits the transcript as ordinary updates, before its response.
        private sealed class AcpProjection
        {
            private readonly PompSession _owner;
            private readonly AcpClient _client;
            private readonly object _sync = new object();
            private readonly Dictionary<(int Steer, string Id), Message> _messages = new Dictionary<(int, string), Message>();
            private int _steer;
            private readonly string _idPrefix = "acp-" + Guid.NewGuid().ToString("N") + "-";
            private Message? _generating;
            private long _started, _generationTicks, _contextTokens;
            private long? _reportedOutput, _userTimestamp;
            private long _contextRevision;
            private long _lastContextPost;
            internal AcpMeter? Meter;
            internal bool ReplayedBrief;
            // Once POMP edits the workflow, the CLI's unversioned scratch plan is not its owner.
            internal bool ManagedPlan;
            private bool _incompleteUser;
            private readonly Dictionary<string, Tool> _tools = new Dictionary<string, Tool>(StringComparer.Ordinal);
            // This request's calls, oldest first, also after they ended: what a side question is told about them.
            private readonly List<AcpToolNote> _notes = new List<AcpToolNote>();
            private const int MaxToolNotes = 60;
            // The latest model call ended with reply text. See WatchHeldPrompt.
            private bool _replied;
            private int _heldSerial;
            private Timer? _held;
            private string? _anonymous, _historyTurn, _userId, _replyId, _workerMessageId, _workerRemoteId;
            private StringBuilder? _user, _reply;
            private bool _replaying, _workerFailed;
            private int _serial;

            private readonly bool _isolatedWorker;

            internal AcpProjection(PompSession owner, AcpClient client, bool replaying, bool isolatedWorker = false)
            {
                _owner = owner; _client = client; _replaying = replaying; _isolatedWorker = isolatedWorker;
            }

            private string NextId() => _idPrefix + (++_serial).ToString(System.Globalization.CultureInfo.InvariantCulture);

            private sealed class Message
            {
                internal readonly ChatAssistantEndPayload End = new ChatAssistantEndPayload();
                internal long Ticks;
                private long _units;

                // Same estimate as EstimateTokens, rounded once per message, not once per streamed
                // fragment. No retention of model output or thoughts for metering.
                internal void Add(string text)
                {
                    foreach (var c in text) _units += c < 128 ? 1 : 4;
                }
                internal long Tokens => (_units + 3) / 4;
            }

            internal void BeginPrompt(JArray content, AcpBrief brief)
            {
                lock (_sync)
                {
                    Working();
                    _notes.Clear();
                    _contextRevision = _client.ContextRevision;
                    _reportedOutput = null;
                    long tokens = 0;
                    foreach (var block in content.OfType<JObject>())
                    {
                        // No conversion from media bytes to tokens. Count only visible text.
                        if (block.GetString("type") == "text") tokens += EstimateTokens(block.GetString("text"));
                        else if (block.GetString("type") == "resource") tokens += EstimateTokens(block.GetObject("resource").GetString("text"));
                    }
                    _client.EstimateContext(_contextRevision, tokens);
                    lock (_owner._stateLock)
                    {
                        if (_owner._enginePlan?.OpenCount == 0) ManagedPlan = false;
                        Meter!.SetBrief(brief, submitted: true);
                    }
                    _owner.PublishAcpUsage(_client);
                    _lastContextPost = 0;
                    _started = Stopwatch.GetTimestamp();
                }
            }

            internal void AddSteer(TurnState turn, string message, string steerId)
            {
                lock (_sync)
                {
                    // The CLI may omit or reuse messageId after steering. A branch taken before the
                    // steer must not include text that arrived after this user bubble.
                    Working();
                    _owner.RecordAcpSteer(turn, message, steerId);
                    _steer++;
                    _anonymous = null;
                    if (_started != 0)
                    {
                        PauseGeneration();
                        _started = Stopwatch.GetTimestamp();
                    }
                    _contextTokens += EstimateTokens(message);
                    FlushContext();
                }
            }

            private void FlushContext()
            {
                if (_contextTokens == 0) return;
                _client.EstimateContext(_contextRevision, _contextTokens);
                _contextTokens = 0;
                if (!_replaying) _owner.PublishAcpUsage(_client);
            }

            // Measure from submission or tool completion. A permission prompt and parallel tool
            // executions are one pause, not model generation and not one subtraction per tool.
            private void PauseGeneration()
            {
                if (_started == 0) return;
                var ticks = Stopwatch.GetTimestamp() - _started;
                _generationTicks += ticks;
                if (_generating != null) _generating.Ticks += ticks;
                _generating = null;
                _started = 0;
            }

            private static double? Milliseconds(long ticks) => ticks > 0 ? ticks * 1000.0 / Stopwatch.Frequency : null;

            private void Working()
            {
                _replied = false;
                _heldSerial++;
                _held?.Dispose();
                _held = null;
            }

            // Only the answer to session/prompt ends a turn, and agy can hold it back long after its reply: while a command it
            // moved to the background still runs, or without telling why. usage_update ends a model call, so reply text followed
            // by one, and by no tool call, is a complete reply. Silence proves nothing more: never end the turn here, because
            // a cancel would also end the work agy waits for. Say what keeps the turn open instead.
            private void WatchHeldPrompt()
            {
                if (!_replied || _held != null) return;
                var serial = _heldSerial;
                _held = new Timer(_ => ReportHeldPrompt(serial), null, AcpHeldPromptDelay, Timeout.InfiniteTimeSpan);
            }

            private void ReportHeldPrompt(int serial)
            {
                lock (_sync)
                {
                    if (serial != _heldSerial) return;
                    Working();
                    lock (_owner._stateLock)
                        if (_owner._acpRun is not { Prompting: true } run || run.Projection != this || run.Turn.StopRequested || run.Stop.IsCancellationRequested) return;
                    var commands = _tools.Values.Select(tool => tool.Args.GetString("CommandLine") ?? tool.Args.GetString("command"))
                        .Where(command => !string.IsNullOrWhiteSpace(command)).Select(command => "- " + LimitPlanText(OneLine(command!), 160)).Take(5).ToList();
                    _owner.PostNotice("info", commands.Count == 0
                        ? PompLanguage.Pick("답변은 끝났지만 Antigravity가 요청을 끝내지 않았어요. 백그라운드 작업이나 하위 에이전트가 남아 있을 수 있어요. 기다리지 않으려면 중지를 누르세요.",
                            "The reply is complete, but Antigravity has not ended this request. A background task or subagent may still be running. To stop waiting, select Stop.")
                        : PompLanguage.Pick("답변은 끝났지만 Antigravity가 실행 중인 명령을 기다리고 있어요. 명령이 끝나면 답변이 이어질 수 있어요.\n{0}\n기다리지 않으려면 중지를 누르세요. 실행 중인 명령도 종료돼요.",
                            "The reply is complete, but Antigravity is waiting for a running command. It may continue when the command ends.\n{0}\nTo stop waiting, select Stop. This also ends the command.",
                            string.Join("\n", commands)));
                }
            }

            internal AcpToolNote[] ToolNotes()
            {
                lock (_sync) return _notes.Select(note => note.Copy()).ToArray();
            }

            internal void Update(JObject update)
            {
                lock (_sync)
                {
                    if (!ReferenceEquals(_client, _owner._acpClient)) return;
                    var type = update.GetString("sessionUpdate");
                    var remoteId = update.GetString("messageId");
                    if (_replaying && (type != "user_message_chunk" || (remoteId != null && _userId != remoteId))) FlushUser();
                    switch (type)
                    {
                        case "user_message_chunk":
                            // Live sends and steering have correlated bubbles of their own.
                            if (!_replaying) return;
                            _userId = remoteId;
                            _user ??= new StringBuilder();
                            _userTimestamp ??= AcpUsage.Timestamp(update);
                            var text = ContentText(update["content"]);
                            var count = Math.Min(text.Length, MaxPromptFrameBytes - _user.Length);
                            _incompleteUser |= count != text.Length || (update["content"] as JObject).GetString("type") != "text";
                            _user.Append(text, 0, count);
                            return;
                        case "agent_message_chunk":
                        case "agent_thought_chunk":
                        case "tool_call":
                        case "tool_call_update":
                            TurnState? turn;
                            lock (_owner._stateLock) turn = _owner._acpRun?.Turn;
                            if (turn == null && !_replaying) return;
                            if (_replaying && _historyTurn == null) StartReplayTurn("");
                            if (type == "tool_call" || type == "tool_call_update")
                            {
                                // Progress of a command left in the background does not resume the agent; its end does.
                                if (type == "tool_call" || update.GetString("status") is "completed" or "failed" or "cancelled") Working();
                                _anonymous = null;
                                PauseGeneration();
                                ProjectTool(update);
                                if (!_replaying && _tools.Count == 0) _started = Stopwatch.GetTimestamp();
                            }
                            else Chunk(remoteId, update, type == "agent_thought_chunk", turn);
                            return;
                        case "config_option_update":
                        case "current_model_update":
                            _owner.PublishAcpInfo();
                            return;
                        case "usage_update":
                            _reportedOutput = AcpUsage.Output(update) ?? _reportedOutput;
                            if (!_replaying)
                            {
                                _owner.ObserveAcpTokens(_client, AcpUsage.TurnTokens(update));
                                _owner.PublishAcpUsage(_client);
                                WatchHeldPrompt();
                            }
                            return;
                        case "session_info_update":
                            // The CLI titles a session after POMP's own instructions. The name is the user's; else the first question shows.
                            return;
                        case "plan":
                            if (update["entries"] is JArray plan) ChangeInfo(info =>
                            {
                                if (ManagedPlan) return;
                                var tasks = plan.OfType<JObject>().Select(e => new AgentPlanTaskPayload
                                {
                                    Content = LimitPlanText(OneLine(e.GetString("content") ?? "").Replace('\t', ' '), MaxPlanContentChars),
                                    Status = e.GetString("status") is string status && PlanStatuses.Contains(status) ? status : "pending",
                                }).ToList();
                                var phases = new List<AgentPlanPhasePayload>();
                                if (tasks.Count > 0) phases.Add(new AgentPlanPhasePayload { Name = "Antigravity", Tasks = tasks });
                                _owner.ApplyAcpPlanLocked(info, phases, PlanJson(phases));
                            });
                            return;
                        case "notice":
                            _owner.PostNotice(update.GetString("severity") is "error" or "warning" ? update.GetString("severity")! : "info",
                                (update.GetString("title") + "\n" + update.GetString("description")).Trim());
                            return;
                    }
                }
            }

            private void ChangeInfo(Action<SessionInfoPayload> change)
            {
                SessionInfoPayload info;
                lock (_owner._stateLock)
                {
                    if (!_owner.IsAcp || !ReferenceEquals(_client, _owner._acpClient)) return;
                    info = _owner._info = CloneInfo(_owner._info);
                    change(info);
                }
                if (_replaying) return;
                _owner.PostSessionInfo(info);
                _owner.NotifyConversationChanged();
            }

            private void Chunk(string? remoteId, JObject update, bool thinking, TurnState? turn)
            {
                var text = ContentText(update["content"]);
                var key = (_steer, remoteId ?? (_anonymous ??= NextId()));
                if (!_messages.TryGetValue(key, out var message))
                {
                    if (text.Length == 0) return;
                    message = new Message();
                    _messages.Add(key, message);
                    var start = new ChatAssistantStartPayload
                    {
                        MessageId = message.End.MessageId = NextId(),
                        Timestamp = AcpUsage.Timestamp(update) ?? (_replaying ? null : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                    };
                    _owner.RecordAcpAssistant(_client, start.MessageId, start.Timestamp, thinking ? "" : text);
                    _owner._ui.Post(UiMessageTypes.ChatAssistantStart, start);
                    if (turn != null) _owner.PostRunningMessageTarget(_owner.ConversationId, "assistant", start.MessageId, turn.PromptId);
                }
                else if (!thinking && text.Length > 0) _owner.RecordAcpAssistant(_client, message.End.MessageId, null, text);
                message.End.OutputTokens = AcpUsage.MessageOutput(update) ?? message.End.OutputTokens;
                message.End.GenerationDurationMs = AcpUsage.Duration(update) ?? message.End.GenerationDurationMs;
                if (text.Length == 0) return;
                Working();
                _replied = !thinking && !_replaying;
                if (!_replaying && _generating != message)
                {
                    if (_generating != null) PauseGeneration();
                    if (_started == 0) _started = Stopwatch.GetTimestamp();
                    _generating = message;
                }
                var previous = message.Tokens;
                message.Add(text);
                _contextTokens += message.Tokens - previous;
                if (!_replaying)
                {
                    _owner.ObserveAcpTokens(_client, AcpUsage.TurnTokens(update), message.Tokens - previous);
                    var now = Stopwatch.GetTimestamp();
                    if (now - _lastContextPost >= Stopwatch.Frequency / 5)
                    {
                        _lastContextPost = now;
                        FlushContext();
                    }
                }
                var id = message.End.MessageId;
                _owner._ui.Post(UiMessageTypes.ChatAssistantDelta, new ChatAssistantDeltaPayload { MessageId = id, Kind = thinking ? "thinking" : "text", Delta = text });
                if (thinking || turn == null) return;
                // Native conversations also persist the answer locally. ACP tabs only need a relay preview.
                if (_owner.IsAcp)
                {
                    lock (_owner._stateLock) if (turn.Relays.Count == 0) return;
                }
                AppendReply(id, text, _owner.IsAcp ? RelayTextLimit + 1 : RestoredTextLimit);
            }

            private void AppendReply(string? id, string text, int limit = RelayTextLimit + 1)
            {
                if (_replyId != id) { _replyId = id; _reply?.Clear(); }
                _reply ??= new StringBuilder();
                _reply.Append(text, 0, Math.Min(text.Length, limit - _reply.Length));
            }

            // One model step of a worker is one message. Agents that send no messageId start the next one at a tool call.
            private string WorkerMessage(string? remoteId)
            {
                if (remoteId != null && _workerRemoteId != null && remoteId != _workerRemoteId) _workerMessageId = null;
                _workerRemoteId = remoteId ?? _workerRemoteId;
                return _workerMessageId ??= NextId();
            }

            // A delegated job has no chat projection. Retain metadata for permission questions
            // and Live, but never forward titles, arguments, thoughts or tool results to the parent.
            // Only an Ultra worker's own sub-chat (stream) shows them.
            internal void WorkerUpdate(JObject update, Action<string>? progress, CancellationToken stop, WorkerStream? stream = null)
            {
                var type = update.GetString("sessionUpdate");
                string? messageId = null;
                var text = "";
                Tool? tool = null;
                var first = false;
                lock (_sync)
                {
                    if (_workerEnded || stop.IsCancellationRequested) return;
                    switch (type)
                    {
                        case "notice":
                            if (update.GetString("severity") == "error") _workerFailed = true;
                            return;
                        case "agent_thought_chunk":
                        case "agent_message_chunk":
                            if (type == "agent_message_chunk")
                            {
                                var block = update["content"] as JObject;
                                AppendReply(update.GetString("messageId"), block.GetString("type") == "text" ? block.GetString("text") ?? "" : "");
                            }
                            if (stream == null) return;
                            text = ContentText(update["content"]);
                            if (text.Length == 0) return;
                            messageId = WorkerMessage(update.GetString("messageId"));
                            break;
                        case "tool_call":
                        case "tool_call_update":
                            // Some agents omit messageId or reuse it across tool rounds.
                            if (type == "tool_call") _reply?.Clear();
                            first = type == "tool_call";
                            if (update.GetString("toolCallId") is string id)
                            {
                                first |= !_tools.ContainsKey(id);
                                tool = TrackTool(id, update, out _, stop);
                                if (update.GetString("status") is "completed" or "failed" or "cancelled") _tools.Remove(id);
                            }
                            if (first) _workerMessageId = _workerRemoteId = null;
                            break;
                        case "usage_update":
                            break;
                        default:
                            return;
                    }
                }
                if (type == "tool_call") progress?.Invoke(WorkerToolLabel(update.GetString("kind")));
                if (stream == null) return;
                if (first && tool != null) stream.CountTool();
                // Outside the lock: counting tokens can reach a budget and cancel this worker.
                if (messageId != null) stream.OnText(messageId, type == "agent_thought_chunk" ? "thinking" : "text", text);
                else if (type == "usage_update")
                {
                    if (AcpUsage.TurnTokens(update) is long turnTokens) stream.OnTokens(reportedTotal: turnTokens);
                }
                else if (tool != null && stream.Visible)
                {
                    if (first)
                        stream.OnToolStart(tool.Id, tool.Title, tool.Args?.ToString(Formatting.None), WorkerToolProgress(update.GetString("kind"),
                            update.GetString("title") ?? (update["locations"] as JArray)?.OfType<JObject>().FirstOrDefault().GetString("path"), tool.Args));
                    var output = ToolOutput(update);
                    if (output.Length > 0) tool.Text = LimitPlanText(output, 4000);
                    var status = update.GetString("status");
                    if (status is "completed" or "failed" or "cancelled") stream.OnToolEnd(tool.Id, tool.Title, tool.Text, status != "completed", null);
                    else if (output.Length > 0) stream.OnToolUpdate(tool.Id, tool.Text, null);
                }
            }

            internal string WorkerReply()
            {
                lock (_sync)
                {
                    if (_workerFailed) throw new InvalidOperationException(PompLanguage.Pick("Antigravity가 작업 오류를 보고했어요.", "Antigravity reported a task error."));
                    if (_reply != null && _reply.Length > RelayTextLimit)
                    {
                        var marker = PompLanguage.Pick("\n[이후 내용 생략]", "\n[Reply truncated]");
                        var end = RelayTextLimit - marker.Length;
                        _reply.Length = char.IsHighSurrogate(_reply[end - 1]) ? end - 1 : end;
                        for (var i = 0; i < _reply.Length; i++)
                            if (!char.IsWhiteSpace(_reply[i])) return _reply.Append(marker).ToString();
                    }
                    else if (_reply != null)
                    {
                        var text = _reply.ToString();
                        if (!string.IsNullOrWhiteSpace(text)) return text;
                    }
                    throw new InvalidOperationException(PompLanguage.Pick("Antigravity의 최종 답변이 비어 있어요.", "Antigravity returned no final answer."));
                }
            }

            private static string ContentText(JToken? content)
            {
                if (content is not JObject block) return "";
                return block.GetString("type") switch
                {
                    "text" => block.GetString("text") ?? "",
                    "resource_link" => block.GetString("uri") ?? block.GetString("name") ?? "",
                    "resource" when block["resource"] is JObject resource => resource.GetString("text") ?? resource.GetString("uri") ?? "",
                    "image" or "audio" or "video" => "[" + (block.GetString("mimeType") ?? block.GetString("type")) + "]",
                    _ => "",
                };
            }

            private sealed class Tool
            {
                internal string Id = "";
                internal string? RawName;
                internal string Title = "";
                internal JObject? Args;
                internal string Text = "";
                internal AcpDiskEdit? Edit;
                internal AcpToolNote? Note;
            }

            private bool _workerEnded;

            internal void ReleaseEdits()
            {
                lock (_sync)
                {
                    _workerEnded = true;
                    foreach (var tool in _tools.Values) tool.Edit?.End(null);
                    _tools.Clear();
                }
            }

            private static string ToolOutput(JObject call)
            {
                var text = new StringBuilder();
                if (call["content"] is JArray content)
                {
                    foreach (var block in content.OfType<JObject>())
                    {
                        if (block.GetString("type") == "diff")
                            text.Append("--- ").AppendLine(block.GetString("path")).AppendLine(block.GetString("oldText"))
                                .Append("+++ ").AppendLine(block.GetString("path")).AppendLine(block.GetString("newText"));
                        else if (block.GetString("type") == "content") text.AppendLine(ContentText(block["content"]));
                        if (text.Length > 100000) break;
                    }
                }
                if (text.Length == 0 && call["rawOutput"] is JToken output && output.Type != JTokenType.Null)
                    text.Append(output.Type == JTokenType.String ? (string?)output : output.ToString(Formatting.Indented));
                if (text.Length > 100000) { text.Length = 100000; text.Append(PompLanguage.Pick("\n[이후 내용 생략]", "\n[Display truncated]")); }
                return text.ToString();
            }

            private Tool TrackTool(string id, JObject update, out bool changed, CancellationToken? worker = null)
            {
                var first = !_tools.TryGetValue(id, out var tool);
                if (first) _tools[id] = tool = new Tool { Id = NextId(), Title = update.GetString("kind") ?? "Antigravity" };
                if (!_replaying)
                {
                    var status = update.GetString("status");
                    // Never treat a replayed or orphaned result as a new edit, or count an MCP
                    // buffer edit a second time. The CLI's actual full diff is on the final update.
                    // Disk-edit holds resolve relative paths against the open VS workspace.
                    if (first && !_isolatedWorker && update.GetString("sessionUpdate") == "tool_call" && update.GetString("kind") == "edit" &&
                        (worker != null || _owner._acpMcp?.EditGate?.IsolatedCoordinator != true) &&
                        status is not ("failed" or "cancelled") && !(worker ?? _owner.AcpTurnToken(_client)).IsCancellationRequested)
                        tool!.Edit = AcpDiskEdit.Start(_owner, update);
                    if (tool!.Edit != null && status is "completed" or "failed" or "cancelled")
                    {
                        tool.Edit.End(status == "completed" && !(worker ?? _owner.AcpTurnToken(_client)).IsCancellationRequested ? update : null);
                        tool.Edit = null;
                    }
                }
                var rawName = update.GetString("name");
                if (!string.IsNullOrEmpty(rawName)) tool!.RawName = rawName;
                if (update["rawInput"] is JObject args) tool!.Args = Pomp.Internal.JsonExtensions.Compact(args, 1500);
                var title = rawName ?? update.GetString("title");
                changed = first || title != null || update["rawInput"] is JObject;
                // Under omp's name the page shows the cases themselves. The wrapper's arguments can arrive after its name.
                if (changed && tool!.RawName != null && PresentsCases(tool.RawName, tool.Args)) title = "present_case_feedback";
                if (title != null) tool!.Title = title is "choose_edit_plan" or "ask" ? "Antigravity: " + title : LimitPlanText(title, 500);
                return tool!;
            }

            private static bool PresentsCases(string name, JObject? args)
            {
                var host = AcpToolPolicy.HostTool(name, args ?? new JObject());
                // agy's own wrapper spells its fields ServerName and ToolName.
                if (host == null && args != null && AcpToolPolicy.NormalizeToolName(name) == "call_mcp_tool")
                    host = AcpToolPolicy.PermissionHostTool(new JObject { ["name"] = name, ["rawInput"] = args })?.Host;
                return host == "present_case_feedback";
            }

            private void ProjectTool(JObject update)
            {
                if (update.GetString("toolCallId") is not string id) return;
                var tool = TrackTool(id, update, out var changed);
                if (tool.Note == null)
                {
                    if (_notes.Count == MaxToolNotes) _notes.RemoveAt(0);
                    _notes.Add(tool.Note = new AcpToolNote());
                }
                if (changed)
                {
                    tool.Note.Name = tool.Title;
                    if (update["rawInput"] is JObject) tool.Note.Input = LimitPlanText(tool.Args!.ToString(Formatting.None), 400);
                }
                if (changed)
                    _owner._ui.Post(UiMessageTypes.ChatToolStart, new ChatToolStartPayload { ToolCallId = tool.Id, ToolName = tool.Title, Args = tool.Args });
                // The image belongs to the model, not the transcript or its raw-output fallback.
                var text = tool.Title is "mcp_pomp-vs_computer" or "mcp_pomp_vs_computer" && update.GetString("status") != "failed"
                    ? "" : ToolOutput(update);
                if (text.Length > 0) tool.Text = text;
                if (update.GetString("status") is "completed" or "failed" or "cancelled")
                {
                    _tools.Remove(id);
                    if (_contextRevision == _client.ContextRevision)
                    {
                        _contextTokens += EstimateTokens(tool.Text);
                        if (tool.Args != null)
                            foreach (var item in tool.Args.Descendants())
                                if (item.Type == JTokenType.String) _contextTokens += EstimateTokens((string?)item);
                    }
                    if (!_replaying) FlushContext();
                    EndTool(tool, update.GetString("status") != "completed", tool.Text);
                }
                else if (text.Length > 0)
                    _owner._ui.Post(UiMessageTypes.ChatToolUpdate, new ChatToolUpdatePayload { ToolCallId = tool.Id, Text = text });
            }

            private void EndTool(Tool tool, bool failed, string text)
            {
                tool.Note!.Status = failed ? "failed" : "completed";
                tool.Note.Result = text.Length == 0 ? null : TextUtil.Truncate(text, 400);
                _owner._ui.Post(UiMessageTypes.ChatToolEnd,
                    new ChatToolEndPayload { ToolCallId = tool.Id, ToolName = tool.Title, IsError = failed, ResultText = text });
            }

            internal async Task<JToken> RequestPermissionAsync(JObject parameters, CancellationToken token)
            {
                var turn = _owner.AcpTurnToken(_client);
                var call = parameters.GetObject("toolCall");
                string? trackedName = null;
                lock (_sync)
                {
                    if (call?.GetString("toolCallId") is string id && _tools.TryGetValue(id, out var tool))
                        trackedName = tool.RawName;
                }
                if (_owner.AcpPermissionGate(_client, call, trackedName) is not { } gate)
                    return new JObject { ["outcome"] = new JObject { ["outcome"] = "cancelled" } };
                // ACP can request permission before emitting a tool_call.
                lock (_sync) { Working(); PauseGeneration(); }
                try
                {
                    return await RequestPermissionAsync(parameters, token, turn, () => ReferenceEquals(_owner._acpClient, _client), null, gate).ConfigureAwait(false);
                }
                finally
                {
                    lock (_sync)
                        if (!turn.IsCancellationRequested && _tools.Count == 0 && _started == 0) _started = Stopwatch.GetTimestamp();
                }
            }

            internal async Task<JToken> RequestPermissionAsync(JObject parameters, CancellationToken token,
                CancellationToken turn, Func<bool> current, string? worker, AcpEditGate gate)
            {
                static JObject Cancelled() => new JObject { ["outcome"] = new JObject { ["outcome"] = "cancelled" } };
                if (parameters["options"] is not JArray options || parameters["toolCall"] is not JObject call) return Cancelled();
                string? Option(string kind) => options.OfType<JObject>().FirstOrDefault(o => o.GetString("kind") == kind)?.GetString("optionId");
                var allow = Option("allow_once"); var reject = Option("reject_once");
                if (string.IsNullOrEmpty(allow) || reject == allow) return Cancelled();
                var kind = call.GetString("kind");
                var permissionKind = kind == "execute" ? PermissionKind.ProcessExec : kind is "edit" or "delete" or "move" ? PermissionKind.FileWrite : PermissionKind.Other;
                var title = call.GetString("title") ?? call.GetString("name");
                string? trackedName = null;
                string? message = call["rawInput"]?.ToString(Formatting.Indented);
                lock (_sync)
                {
                    if (call.GetString("toolCallId") is string id && _tools.TryGetValue(id, out var tool))
                    {
                        trackedName = tool.RawName;
                        title ??= tool.Title;
                        message ??= tool.Args?.ToString(Formatting.Indented);
                    }
                }
                bool Valid() => !turn.IsCancellationRequested && !token.IsCancellationRequested && current() &&
                    _owner.WorkspaceSwitchBlock() == null && !_owner._unattended &&
                    _owner.AutomationApprovalBlock() == null &&
                    ProjectExecutionPolicy.CheckHostPermission(_owner.ConversationRoot, permissionKind) == null &&
                    gate.AllowsPermission(call, trackedName);
                if (!Valid()) return Cancelled();
                using var pending = CancellationTokenSource.CreateLinkedTokenSource(turn, token);
                // POMP's own private pomp-vs tools (choose_edit_plan, read-only VS queries, and VS/computer
                // tools already gated inside POMP's own HostToolDispatcher/PermissionGate) must never trigger
                // a duplicate "Antigravity ACP" permission prompt when AcpEditGate already auto-approves them.
                if (ShouldAutoApprovePompHostPermission(call, trackedName, worker, gate))
                {
                    return new JObject { ["outcome"] = new JObject { ["outcome"] = "selected", ["optionId"] = allow } };
                }
                if (worker != null) title = worker + " — " + (title ?? "Antigravity ACP");
                var request = new PermissionRequest
                {
                    Source = PermissionSource.OmpApproval, ToolName = "Antigravity ACP", Title = title ?? "Antigravity ACP",
                    Kind = permissionKind,
                    Target = (call["locations"] as JArray)?.OfType<JObject>().FirstOrDefault()?.GetString("path"),
                    Message = message, Diff = ToolOutput(call), RequiresUserDecision = true, CanRemember = false,
                };
                // The CLI's rules have already run. Never convert an ACP question to a stored grant or auto-approve it.
                var response = await _owner._ui.PromptAsync(request, pending.Token).ConfigureAwait(false);
                var selected = response.IsAllowed ? allow : reject;
                if (string.IsNullOrEmpty(selected) || response.SystemReason != null || !Valid()) return Cancelled();
                return new JObject { ["outcome"] = new JObject { ["outcome"] = "selected", ["optionId"] = selected } };
            }

            private bool ShouldAutoApprovePompHostPermission(JObject call, string? trackedName, string? worker, AcpEditGate gate)
            {
                if (AcpToolPolicy.PermissionHostTool(call, trackedName) is { Tool: var tool, Host: var host })
                {
                    if (host == AcpControlTools.Computer && (worker != null || !_owner.AcpDesktopEnabled(_client)))
                        return false;
                    return gate.AutoApproves(tool);
                }
                if (worker == null && _owner.AcpProposalsActive(_client) && AcpToolPolicy.IsChooseEditPlanPermission(call, trackedName))
                {
                    return gate.AutoApproves(new JObject { ["name"] = "mcp_pomp-vs_choose_edit_plan" });
                }
                return false;
            }

            private void StartReplayTurn(string text)
            {
                _historyTurn = NextId();
                _notes.Clear();
                // Replay describes the whole session, never add it on top of a reported snapshot.
                _contextRevision = 0;
                _contextTokens = EstimateTokens(text);
                ReplayedBrief |= text.StartsWith("<!-- pomp-agent:", StringComparison.Ordinal);
                var started = _owner.RecordAcpUser(_client, _historyTurn, text, _userTimestamp, !_incompleteUser && text.Length != 0);
                _owner._ui.Post(UiMessageTypes.ChatTurnStarted, started);
                _userTimestamp = null;
                _incompleteUser = false;
            }

            private void FlushUser()
            {
                if (_user == null) return;
                Finish(null, "end_turn", null);
                StartReplayTurn(_user.ToString());
                _user = null;
            }

            internal void EndReplay()
            {
                lock (_sync)
                {
                    if (!_replaying) return;
                    FlushUser();
                    Finish(null, "end_turn", null);
                    _replaying = false;
                }
            }

            internal void Finish(TurnState? turn, string reason, string? error, long? output = null, double? generationMs = null)
            {
                lock (_sync)
                {
                    Working();
                    PauseGeneration();
                    output ??= _reportedOutput;
                    generationMs ??= Milliseconds(_generationTicks);
                    foreach (var message in _messages.Values)
                    {
                        var end = message.End;
                        // Only a single message can inherit the prompt's aggregate. A multi-step
                        // turn retains the exact aggregate in turnEnd, never duplicated per bubble.
                        if (_messages.Count == 1)
                        {
                            end.OutputTokens ??= output;
                            end.GenerationDurationMs ??= generationMs;
                            output ??= end.OutputTokens;
                        }
                        end.GenerationDurationMs ??= Milliseconds(message.Ticks);
                        if (!end.OutputTokens.HasValue)
                        {
                            end.OutputTokens = message.Tokens;
                            end.Estimated = true;
                        }
                        end.StopReason = reason;
                        end.ErrorMessage = error;
                        _owner.EndAcpAssistant(_client, end);
                        _owner._ui.Post(UiMessageTypes.ChatAssistantEnd, end);
                    }
                    if (turn != null && output.HasValue && generationMs is > 0 and < long.MaxValue)
                    {
                        lock (_owner._stateLock)
                        {
                            foreach (var message in _messages.Values) turn.BenchmarkMessageIds.Add(message.End.MessageId);
                            turn.OutputTokens = output.Value;
                            turn.GenerationDurationMs = generationMs.Value;
                        }
                    }
                    foreach (var tool in _tools.Values)
                    {
                        tool.Edit?.End(null);
                        EndTool(tool, true, error ?? PompLanguage.Pick("도구 호출이 끝나지 않았어요.", "The tool call did not finish."));
                    }
                    if (_historyTurn != null)
                    {
                        _owner.EndAcpReplayTurn(_client, _historyTurn);
                        _owner._ui.Post(UiMessageTypes.ChatTurnEnd, new ChatTurnEndPayload { PromptId = _historyTurn, Status = "completed" });
                    }
                    if (turn != null) turn.FinalText = _reply?.ToString();
                    FlushContext();
                    _generationTicks = 0;
                    _steer = 0;
                    _reportedOutput = null;
                    _messages.Clear(); _tools.Clear();
                    _historyTurn = _anonymous = _replyId = null; _reply = null;
                }
            }
        }
    }
}
