using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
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
using Pomp.Permissions;
using Pomp.Protocol;
using Pomp.Tools;
using Pomp.Ui;

namespace Pomp.Hosting
{
    // omp → host: frame routing, translation into the UI protocol (docs/ui-protocol.md) and the bookkeeping behind it.
    public sealed partial class PompSession
    {
        private const int ToolResultDisplayChars = 4000;
        private const int ToolArgumentStringChars = 1500;

        private readonly Dictionary<string, TurnState> _turns = new Dictionary<string, TurnState>(StringComparer.Ordinal);
        private readonly Dictionary<string, AssistantMessageState> _assistantMessages = new Dictionary<string, AssistantMessageState>(StringComparer.Ordinal);
        private readonly HashSet<string> _suppressedAssistantIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, ToolState> _toolStarts = new Dictionary<string, ToolState>(StringComparer.Ordinal);
        private readonly Dictionary<string, OmpRequestState> _ompRequests = new Dictionary<string, OmpRequestState>(StringComparer.Ordinal);
        private string? _currentAssistantId;
        private long _localMessageCounter;

        private void OnFrameReceived(object? sender, OmpFrameEventArgs e)
        {
            var frame = e.Frame;
            if (frame.Type == OmpFrameTypes.MessageStart || frame.Type == OmpFrameTypes.MessageUpdate || frame.Type == OmpFrameTypes.MessageEnd || frame.Type == OmpFrameTypes.CommandOutput)
            {
                var origin = _bridge.OriginOf(frame);
                lock (_stateLock)
                {
                    if (origin != null && (origin.IsClosed || !ReferenceEquals(origin, _epochConnection))) return;
                    // Each omp process counts its messages from msg-0. The bubbles of the one before a restart are still shown.
                    if (frame.Json.GetString("messageId") is string id) frame.Json["messageId"] = "e" + _engineEpoch.ToString(CultureInfo.InvariantCulture) + "-" + id;
                }
            }
            try
            {
                switch (frame.Type)
                {
                    case "pomp_terminal_state":
                        _interactiveTerminal.Observe(frame.Json);
                        break;
                    case "irc_message":
                        ObserveTeamMessage(frame);
                        break;
                    case "subagent_lifecycle":
                    case "subagent_progress":
                        var jobOrigin = _bridge.OriginOf(frame);
                        lock (_stateLock) if (jobOrigin != null && (jobOrigin.IsClosed || !ReferenceEquals(jobOrigin, _epochConnection))) break;
                        if (frame.Json["payload"] is JObject jobPayload)
                        {
                            if (frame.Type == "subagent_lifecycle")
                            {
                                string root, session;
                                lock (_stateLock) { if (Volatile.Read(ref _workspaceSwitching) == 1) break; root = _workingDirectory; session = _info.SessionId ?? ""; }
                                ObserveTeamMember(jobOrigin, jobPayload);
                                _backgroundAgents.ObserveLifecycle(jobPayload); _isolationResults?.Observe(jobPayload, root, session);
                            }
                            else _backgroundAgents.ObserveProgress(jobPayload);
                            ObserveHostEngineTokens();
                        }
                        else _backgroundAgents.Schedule();
                        break;
                    case OmpFrameTypes.AgentStart:
                        SetStreaming(true, _bridge.OriginOf(frame));
                        break;
                    case "turn_end":
                        _taskApprovalDetails.Clear();
                        break;
                    case OmpFrameTypes.AgentEnd:
                        HandleAgentEnd(frame);
                        break;
                    case OmpFrameTypes.MessageStart:
                        HandleMessageStart(frame);
                        break;
                    case OmpFrameTypes.MessageUpdate:
                        HandleMessageUpdate(frame);
                        break;
                    case OmpFrameTypes.MessageEnd:
                        HandleMessageEnd(frame);
                        break;
                    case OmpFrameTypes.ToolExecutionStart:
                        HandleToolStart(frame);
                        break;
                    case OmpFrameTypes.ToolExecutionUpdate:
                        HandleToolUpdate(frame);
                        break;
                    case OmpFrameTypes.ToolExecutionEnd:
                        HandleToolEnd(frame);
                        break;
                    case OmpFrameTypes.PromptResult:
                        HandlePromptResult(frame);
                        break;
                    case OmpFrameTypes.AvailableCommandsUpdate:
                        ObserveCommands(frame);
                        break;
                    case OmpFrameTypes.SessionSettled:
                        RequestInfoRefresh();
                        SignalSessionSettled();
                        SettleHostRun();
                        break;
                    case OmpFrameTypes.ExtensionUiRequest:
                        HandleExtensionUiRequest(frame);
                        break;
                    case OmpFrameTypes.HostToolCall:
                        HandleHostToolCall(frame);
                        break;
                    case OmpFrameTypes.HostToolCancel:
                        _dispatcher.HandleCancel(frame.As<HostToolCancelFrame>(), _bridge.OriginOf(frame));
                        break;
                    case OmpFrameTypes.HostUriRequest:
                        HandleHostUriRequest(frame);
                        break;
                    case OmpFrameTypes.ExtensionError:
                        HandleExtensionError(frame);
                        break;
                    case OmpFrameTypes.Notice:
                        var noticeLevel = NormalizeLevel(frame.Json.GetString("level"));
                        var noticeText = frame.Json.GetString("message") ?? string.Empty;
                        if (IsEngineHousekeepingNotice(noticeLevel, noticeText))
                        {
                            // e.g. "Tool commands: added installed_skills, run_terminal" when the mounted tool commands change
                            // (omp 19 sends it only with its tool-command notices switched on).
                            _logger.Debug("omp notice: " + noticeText);
                            break;
                        }

                        PostNotice(noticeLevel, noticeText);
                        // omp 18.5: when another omp process owns the session file, the next write moves this conversation to a sibling
                        // file with a new session id; read the state again so the conversation list and the session file follow it.
                        if (frame.Json.GetString("source") == "session-persistence") RequestInfoRefresh();
                        break;
                    case OmpFrameTypes.CommandOutput:
                        // Output of POMP's own commands is shown by their surfaces, not as a chat notice.
                        if (!ObserveMcpOutput(frame) && !ObserveContextOutput(frame) && !ObserveSkillReloadOutput(frame)) PostNotice("info", NativeCommandChatText(frame.Json.GetString("text") ?? string.Empty), "pre");
                        break;
                    case OmpFrameTypes.Response:
                        HandleStrayResponse(frame);
                        break;
                    case OmpFrameTypes.ModelChanged:
                        ClearMode(_bridge.OriginOf(frame));
                        RequestInfoRefresh();
                        break;
                    case OmpFrameTypes.ThinkingLevelChanged:
                    case OmpFrameTypes.SessionInfoUpdate:
                    case OmpFrameTypes.ConfigUpdate:
                        RequestInfoRefresh();
                        break;
                    case OmpFrameTypes.AutoCompactionStart:
                        PostNotice("info", PompLanguage.Pick("컨텍스트 압축 중", "Compacting context"));
                        break;
                    case OmpFrameTypes.AutoRetryStart:
                        HandleAutoRetryStart(frame);
                        break;
                    case OmpFrameTypes.AutoRetryEnd:
                        HandleAutoRetryEnd(frame);
                        break;
                    case OmpFrameTypes.BtwRecord:
                    case OmpFrameTypes.BtwDelta:
                        HandleBtwFrame(frame);
                        break;
                    case OmpFrameTypes.DictationState:
                    case OmpFrameTypes.DictationTranscript:
                    case OmpFrameTypes.DictationEnd:
                        HandleDictationFrame(frame);
                        break;
                    default:
                        // turn_start/turn_end, subagent frames, host_uri_cancel...: nothing to show.
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.Error("Failed to handle the omp frame '" + frame.Type + "'", ex);
            }
        }

        // ---- agent / messages ----------------------------------------------------------------------------------------

        private void HandleAgentEnd(OmpFrame frame)
        {
            // Only a terminal agent_end completes a run: retries, compaction continuations and reminders keep it going.
            if (frame.Json.GetBool("isTerminal") == false)
            {
                return;
            }

            _taskApprovalDetails.Clear();
            SetStreaming(false, _bridge.OriginOf(frame));
            RequestInfoRefresh();
            // The context meter's breakdown changes with every turn (docs/ui-protocol.md "session/info").
            ScheduleContextRefresh();
            // So do the advisors' context use and spend.
            _advisors.Refresh();
        }

        private void HandleMessageStart(OmpFrame frame)
        {
            var messageId = frame.Json.GetString("messageId");
            if (!IsAssistantMessage(frame.Json, messageId))
            {
                return;
            }

            var origin = _bridge.OriginOf(frame);
            var id = messageId ?? NewLocalMessageId();
            lock (_stateLock)
            {
                if (HasDisconnectErrorLocked(origin) && IsEmptyAbortedMessage(frame.Json.GetObject("message")))
                {
                    _suppressedAssistantIds.Add(id);
                    return;
                }
                _currentAssistantId = id;
            }

            EnsureAssistantStarted(id, frame);
        }

        private void HandleMessageUpdate(OmpFrame frame)
        {
            var messageId = frame.Json.GetString("messageId") ?? CurrentAssistantId();
            if (!IsAssistantMessage(frame.Json, messageId))
            {
                return;
            }

            var update = frame.Json.GetObject("assistantMessageEvent");
            string kind;
            switch (update.GetString("type"))
            {
                case "text_delta":
                    kind = "text";
                    break;
                case "thinking_delta":
                    kind = "thinking";
                    break;
                case "thinking_end":
                    PostNarration(messageId, update);
                    return;
                default:
                    return;
            }

            var delta = update.GetString("delta");
            if (string.IsNullOrEmpty(delta) || messageId == null)
            {
                return;
            }

            EnsureAssistantStarted(messageId);
            lock (_stateLock)
            {
                if (_assistantMessages.TryGetValue(messageId, out var state))
                {
                    state.SawDelta = true;
                }
            }

            _ui.Post(UiMessageTypes.ChatAssistantDelta, new ChatAssistantDeltaPayload { MessageId = messageId, Kind = kind, Delta = delta! });
        }

        private void HandleMessageEnd(OmpFrame frame)
        {
            ObserveBubbleEnd(frame);
            if (frame.Json["message"] is JObject delivery && IsResultDelivery(delivery)) ObserveTeamResults(frame, delivery);
            if (PostAdvisorNotes(frame.Json.GetObject("message")))
            {
                return;
            }

            var messageId = frame.Json.GetString("messageId") ?? CurrentAssistantId();
            if (!IsAssistantMessage(frame.Json, messageId) || messageId == null)
            {
                return;
            }

            var origin = _bridge.OriginOf(frame);
            var message = frame.Json.GetObject("message");
            bool disconnectAbort;
            lock (_stateLock)
            {
                var suppressed = _suppressedAssistantIds.Remove(messageId);
                disconnectAbort = HasDisconnectErrorLocked(origin);
                if (suppressed || (disconnectAbort && IsEmptyAbortedMessage(message) && !_assistantMessages.ContainsKey(messageId)))
                {
                    if (_currentAssistantId == messageId) _currentAssistantId = null;
                    return;
                }
            }

            var end = AssistantEndPayload(messageId, message);
            if (disconnectAbort && string.Equals(end.StopReason, "aborted", StringComparison.Ordinal))
            {
                // The turn will end with the concrete connection_failed error; avoid showing "Interrupted by user" on the bubble.
                end.ErrorMessage = null;
            }
            lock (_stateLock) ObserveTurnUsageLocked(frame, messageId, end);
            // A direct agent answers in the parent session. A team answers through attributed member deliveries.
            lock (_stateLock)
            {
                var relayed = _turns.Values.FirstOrDefault(turn => turn.Team == null && turn.Relays.Count > 0);
                if (relayed != null)
                {
                    var answer = MessageText(message?["content"]);
                    if (answer.Length > 0) relayed.FinalText = answer;
                }
            }
            CountUsage(frame, message);
            ObserveHostMainTokens(origin, MessageUsage.BudgetTokens(message?["usage"]) + MessageUsage.UnreportedOutput(message));
            EnsureAssistantStarted(messageId);

            AssistantMessageState? state;
            lock (_stateLock)
            {
                _assistantMessages.TryGetValue(messageId, out state);
                _assistantMessages.Remove(messageId);
                if (_currentAssistantId == messageId)
                {
                    _currentAssistantId = null;
                }
            }

            if (state != null && !state.SawDelta)
            {
                // Nothing was streamed (a provider without deltas): deliver the finished content in one go.
                PostFinalContent(messageId, message);
            }

            _ui.Post(UiMessageTypes.ChatAssistantEnd, end);

            // Each finished model call changes the context usage: keep the status bar meter current during long tool loops.
            RequestInfoRefresh();
        }

        private void PostFinalContent(string messageId, JObject? message)
        {
            if (message?["content"] is JArray content)
            {
                foreach (var block in content)
                {
                    var type = block.GetString("type");
                    string? text;
                    string kind;
                    if (type == "thinking")
                    {
                        text = block.GetString("thinking") ?? block.GetString("text");
                        // Narration (prose addressed to the user, sent as thinking) shows as answer text.
                        kind = block.IsNarration() ? "text" : "thinking";
                    }
                    else if (type == "text")
                    {
                        text = block.GetString("text");
                        kind = "text";
                    }
                    else
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(text))
                    {
                        _ui.Post(UiMessageTypes.ChatAssistantDelta, new ChatAssistantDeltaPayload { MessageId = messageId, Kind = kind, Delta = text! });
                    }
                }
            }
            else if (message?["content"] is JValue value && value.Type == JTokenType.String && !string.IsNullOrEmpty((string?)value))
            {
                _ui.Post(UiMessageTypes.ChatAssistantDelta, new ChatAssistantDeltaPayload { MessageId = messageId, Kind = "text", Delta = (string)value! });
            }
        }

        /// <summary>
        /// omp 18.12+ marks a thinking block that is prose the model addressed to the user (Anthropic narration) on its closed form only:
        /// once that block ends, the page moves what it streamed as thinking to the answer text.
        /// </summary>
        private void PostNarration(string? messageId, JObject? update)
        {
            var index = update.GetLong("contentIndex");
            var content = update.GetString("content");
            if (messageId == null || index == null || string.IsNullOrEmpty(content)) return;
            var blocks = update.GetObject("partial").GetArray("content");
            if (blocks == null || index < 0 || index >= blocks.Count || !blocks[(int)index.Value].IsNarration()) return;
            lock (_stateLock)
            {
                // Nothing streamed yet: the finished message is delivered whole, narration already as text (PostFinalContent).
                if (!_assistantMessages.TryGetValue(messageId, out var state) || !state.SawDelta) return;
            }

            _ui.Post(UiMessageTypes.ChatAssistantNarration, new ChatAssistantNarrationPayload { MessageId = messageId, Text = content! });
        }

        /// <summary>
        /// The notes advisors give the chat agent (the engine's "advisor" custom message, shown to the user): posted as one card of the
        /// chat. True for such a message.
        /// </summary>
        private bool PostAdvisorNotes(JObject? message)
        {
            if (message?.GetString("role") != "custom" || message.GetString("customType") != "advisor") return false;
            if (message["display"]?.Type == JTokenType.Boolean && !(bool)message["display"]!) return true;
            var payload = AdvisorNotesPayload(message);
            if (payload.Notes.Count > 0) _ui.Post(UiMessageTypes.ChatAdvisorNotes, payload);
            return true;
        }

        /// <summary>The notes of an "advisor" custom message, bounded (at most 32 notes of 8,000 characters).</summary>
        internal static ChatAdvisorNotesPayload AdvisorNotesPayload(JObject message)
        {
            var payload = new ChatAdvisorNotesPayload();
            foreach (var row in ((message["details"] as JObject)?["notes"] as JArray ?? new JArray()).OfType<JObject>().Take(32))
            {
                var note = row.GetString("note")?.Trim();
                if (string.IsNullOrEmpty(note)) continue;
                var advisor = row.GetString("advisor") ?? string.Empty;
                var severity = row.GetString("severity");
                payload.Notes.Add(new ChatAdvisorNotePayload
                {
                    Advisor = advisor.Length > 200 ? advisor.Substring(0, 200) : advisor,
                    Severity = severity == null ? null : severity.Length > 32 ? severity.Substring(0, 32) : severity,
                    Note = note!.Length > 8000 ? note.Substring(0, 8000) : note,
                });
            }
            return payload;
        }

        /// <summary>Only assistant messages reach the UI; user echoes, tool results and custom messages (role "custom") never do.</summary>
        private bool IsAssistantMessage(JObject frame, string? messageId)
        {
            var role = frame.GetObject("message").GetString("role");
            if (role != null)
            {
                return string.Equals(role, "assistant", StringComparison.Ordinal);
            }

            if (messageId == null)
            {
                return false;
            }

            lock (_stateLock)
            {
                return _assistantMessages.ContainsKey(messageId);
            }
        }

        private void EnsureAssistantStarted(string messageId, OmpFrame? startFrame = null)
        {
            bool isNew;
            string? owner = null, session = null;
            lock (_stateLock)
            {
                isNew = !_assistantMessages.ContainsKey(messageId);
                if (isNew)
                {
                    _assistantMessages[messageId] = new AssistantMessageState();
                }
                var state = _assistantMessages[messageId];
                if (startFrame != null && !state.SawStart)
                {
                    state.SawStart = true;
                    state.GenerationStartedAt = Stopwatch.GetTimestamp();
                    var origin = _bridge.OriginOf(startFrame);
                    if ((origin == null || (!origin.IsClosed && ReferenceEquals(origin, _epochConnection))) && _turns.Count == 1)
                    {
                        var turn = _turns.Values.First();
                        if (turn.BenchmarkMessageIds.Add(messageId))
                        {
                            state.BenchmarkOwner = turn;
                            turn.BenchmarkOpenCalls++;
                        }
                    }
                    owner = state.BenchmarkOwner?.PromptId;
                    session = _info.SessionId;
                }
            }

            if (isNew)
            {
                _ui.Post(UiMessageTypes.ChatAssistantStart, new ChatAssistantStartPayload { MessageId = messageId, Timestamp = MessageTimestamp(startFrame?.Json.GetObject("message")) ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                if (owner != null) PostRunningMessageTarget(session, "assistant", messageId, owner);
            }
        }

        // omp timestamps are Unix milliseconds. Never date a restored message at replay time.
        private static long? MessageTimestamp(JObject? message) => PositiveInteger(message?["timestamp"]);

        private static long? PositiveInteger(JToken? value)
        {
            if (value?.Type != JTokenType.Integer) return null;
            try { var count = (long)value; return count > 0 ? count : (long?)null; }
            catch (OverflowException) { return null; }
        }

        private static ChatAssistantEndPayload AssistantEndPayload(string id, JObject? message)
        {
            var duration = message.GetDouble("duration");
            var output = PositiveInteger(message.GetObject("usage")?["output"]);
            var unreported = MessageUsage.UnreportedOutput(message);
            return new ChatAssistantEndPayload
            {
                MessageId = id, StopReason = message.GetString("stopReason"), ErrorMessage = CleanProviderErrorMessage(message.GetString("errorMessage")),
                OutputTokens = unreported > 0 ? output.GetValueOrDefault() + unreported : output, Estimated = unreported > 0 ? true : (bool?)null,
                GenerationDurationMs = duration > 0 && !double.IsInfinity(duration.Value) ? duration : null,
            };
        }

        private bool HasDisconnectErrorLocked(OmpConnection? origin) =>
            _turns.Values.Any(turn => turn.DisconnectError != null && (origin == null || turn.Connection == null || ReferenceEquals(turn.Connection, origin)));

        private static bool IsEmptyAbortedMessage(JObject? message)
        {
            if (message == null || !string.Equals(message.GetString("stopReason"), "aborted", StringComparison.Ordinal)) return false;
            var content = message["content"];
            if (content == null || content.Type == JTokenType.Null) return true;
            if (content is JArray arr) return arr.Count == 0;
            if (content is JValue val && val.Type == JTokenType.String) return string.IsNullOrEmpty((string?)val);
            return false;
        }

        private const string BunVerboseFetchHint = "For more information, pass `verbose: true` in the second argument to fetch()";

        internal static string? CleanProviderErrorMessage(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return raw;
            var text = raw!.Trim();
            var idx = text.IndexOf(BunVerboseFetchHint, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0) text = text.Remove(idx, BunVerboseFetchHint.Length).Trim();
            return text.Length == 0 ? null : text;
        }

        private void HandleAutoRetryStart(OmpFrame frame)
        {
            var origin = _bridge.OriginOf(frame);
            lock (_stateLock)
                if (origin != null && (origin.IsClosed || !ReferenceEquals(origin, _epochConnection))) return;
            var attempt = frame.Json.GetLong("attempt");
            var maxAttempts = frame.Json.GetLong("maxAttempts");
            var delayMs = frame.Json.GetDouble("delayMs");
            var reason = CleanProviderErrorMessage(frame.Json.GetString("errorMessage"));
            var message = new StringBuilder(PompLanguage.Pick("공급자 연결 재시도 중", "Retrying provider connection"));
            if (attempt.HasValue && attempt.Value > 0)
            {
                message.Append(" (").Append(attempt.Value.ToString(CultureInfo.InvariantCulture));
                if (maxAttempts.HasValue && maxAttempts.Value > 0)
                    message.Append('/').Append(maxAttempts.Value.ToString(CultureInfo.InvariantCulture));
                message.Append(')');
            }
            if (delayMs.HasValue && delayMs.Value >= 1000 && !double.IsInfinity(delayMs.Value))
            {
                var seconds = Math.Max(1, (int)Math.Round(delayMs.Value / 1000.0));
                message.Append(PompLanguage.Pick(" · {0}초 후", " · in {0}s", seconds.ToString(CultureInfo.InvariantCulture)));
            }
            if (!string.IsNullOrWhiteSpace(reason))
            {
                var oneLine = reason!.Replace('\r', ' ').Replace('\n', ' ').Trim();
                message.Append(": ").Append(TextUtil.Truncate(oneLine, 180));
            }
            PostNotice("warning", message.ToString());
        }

        private void HandleAutoRetryEnd(OmpFrame frame)
        {
            var origin = _bridge.OriginOf(frame);
            lock (_stateLock)
                if (origin != null && (origin.IsClosed || !ReferenceEquals(origin, _epochConnection))) return;
            var success = frame.Json.GetBool("success");
            if (success == true)
            {
                _logger.Debug("omp auto-retry recovered.");
                return;
            }
            var finalError = CleanProviderErrorMessage(frame.Json.GetString("finalError") ?? frame.Json.GetString("errorMessage"));
            _logger.Warn("omp auto-retry ended without recovery" + (string.IsNullOrWhiteSpace(finalError) ? "." : ": " + finalError));
        }

        // RPC message_end carries AssistantMessage.usage.output (including reasoning/tool arguments)
        // and optional duration (provider request milliseconds), not usage.totalTokens or ttft.
        // Ownership is frozen at message_start, never inferred from whichever prompt ends next.
        private void ObserveTurnUsageLocked(OmpFrame frame, string messageId, ChatAssistantEndPayload end)
        {
            var origin = _bridge.OriginOf(frame);
            if (origin != null && (origin.IsClosed || !ReferenceEquals(origin, _epochConnection))) return;
            _assistantMessages.TryGetValue(messageId, out var state);
            if (end.GenerationDurationMs == null && state?.SawStart == true)
                end.GenerationDurationMs = (Stopwatch.GetTimestamp() - state.GenerationStartedAt) * 1000.0 / Stopwatch.Frequency;
            var turn = state?.BenchmarkOwner;
            if (turn == null)
            {
                // A missing start makes coverage unknowable. A known ownerless start is unrelated,
                // and a repeated end already recorded by this turn must not invalidate its aggregate.
                if (state?.SawStart != true && _turns.Count == 1)
                {
                    var active = _turns.Values.First();
                    if (!active.BenchmarkMessageIds.Contains(messageId)) active.BenchmarkIncomplete = true;
                }
                return;
            }
            if (!_turns.TryGetValue(turn.PromptId, out var activeTurn) || !ReferenceEquals(turn, activeTurn)) return;
            turn.BenchmarkOpenCalls--;
            var tokens = end.OutputTokens;
            // Providers initialize missing usage to zero, including tool-only assistant messages.
            // Neither content length nor totalTokens can repair an unknown output-token bucket.
            if (!tokens.HasValue || tokens.Value <= 0 || tokens.Value > long.MaxValue - turn.OutputTokens)
                turn.BenchmarkIncomplete = true;
            else turn.OutputTokens += tokens.Value;

            var milliseconds = end.GenerationDurationMs.GetValueOrDefault();
            if (milliseconds < 0 || milliseconds >= long.MaxValue - turn.GenerationDurationMs)
                turn.BenchmarkIncomplete = true;
            else turn.GenerationDurationMs += milliseconds;
        }

        private string? CurrentAssistantId()
        {
            lock (_stateLock)
            {
                return _currentAssistantId;
            }
        }

        private string NewLocalMessageId() => "local-" + Interlocked.Increment(ref _localMessageCounter).ToString(CultureInfo.InvariantCulture);

        // ---- tools -----------------------------------------------------------------------------------------------------

        private void HandleToolStart(OmpFrame frame)
        {
            var toolCallId = frame.Json.GetString("toolCallId");
            var toolName = frame.Json.GetString("toolName");
            if (string.IsNullOrEmpty(toolCallId) || string.IsNullOrEmpty(toolName))
            {
                return;
            }

            lock (_stateLock)
            {
                _toolStarts[toolCallId!] = new ToolState(toolName!);
            }

            var args = frame.Json.GetObject("args") ?? frame.Json.GetObject("arguments");
            var network = OmpNetworkTools.Describe(toolName!, args);
            if (network != null)
            {
                // The design: omp's network access is allowed by default and logged; the option blocks the known network tools.
                _metrics.Count("network." + toolName);
                _logger.Info("omp network tool call: " + toolName + " " + network
                    + (_settings.BlockOmpNetworkTools ? " (network tools are blocked by the pomp option; omp should refuse the call)" : string.Empty));
            }

            _ui.Post(
                UiMessageTypes.ChatToolStart,
                new ChatToolStartPayload
                {
                    ToolCallId = toolCallId!,
                    ToolName = toolName!,
                    Args = args == null ? null : JsonExtensions.Compact(args, ToolArgumentStringChars),
                    IsHostTool = IsHostToolName(toolName!),
                });
        }

        private void HandleToolUpdate(OmpFrame frame)
        {
            var toolCallId = frame.Json.GetString("toolCallId");
            if (string.IsNullOrEmpty(toolCallId))
            {
                return;
            }

            var text = JsonExtensions.ExtractText(frame.Json["partialResult"]);
            if (text.Length == 0)
            {
                return;
            }

            _ui.Post(UiMessageTypes.ChatToolUpdate, new ChatToolUpdatePayload { ToolCallId = toolCallId!, Text = TextUtil.Truncate(text, ToolResultDisplayChars) });
        }

        private void HandleToolEnd(OmpFrame frame)
        {
            _taskApprovalDetails.End(frame.Json.GetString("toolCallId") ?? "");
            var toolCallId = frame.Json.GetString("toolCallId");
            if (string.IsNullOrEmpty(toolCallId))
            {
                return;
            }

            ToolState? state;
            lock (_stateLock)
            {
                _toolStarts.TryGetValue(toolCallId!, out state);
                _toolStarts.Remove(toolCallId!);
            }

            var result = frame.Json["result"];
            var isError = frame.Json.GetBool("isError") ?? (result as JObject).GetBool("isError") ?? false;
            var name = frame.Json.GetString("toolName") ?? state?.Name;
            if (!string.IsNullOrEmpty(name) && !IsHostToolName(name!))
            {
                // omp's own tools (host tools are counted by the dispatcher, with their details).
                _metrics.Count("tool." + name + (isError ? ".error" : ".ok"));
                if (state != null)
                {
                    _metrics.Time("tool." + name, TimeSpan.FromMilliseconds(state.ElapsedMilliseconds));
                }
            }

            var text = JsonExtensions.ExtractText(result);
            _ui.Post(
                UiMessageTypes.ChatToolEnd,
                new ChatToolEndPayload
                {
                    ToolCallId = toolCallId!,
                    ToolName = frame.Json.GetString("toolName") ?? state?.Name ?? string.Empty,
                    IsError = isError,
                    ResultText = text.Length == 0 ? null : TextUtil.Truncate(text, ToolResultDisplayChars),
                    DurationMs = state?.ElapsedMilliseconds,
                });

            // The extension's edit plan card: the user chose to change nothing. A team that then never starts did not fail.
            if (!isError && name == "choose_edit_plan")
                lock (_stateLock)
                    if (ActiveNativeTurnLocked(_bridge.OriginOf(frame)) is { } turn)
                        turn.EditDeclined = (result as JObject).GetObject("details").GetBool("declined") == true;

            // The plan changed with this tool: the plan snapshot follows it now, not only at the end of the next assistant message.
            if (!isError && (name == "todo" || name == "todo_write")) RequestInfoRefresh();
        }

        private bool IsHostToolName(string name) => _registry.TryGet(name, out _) || HostControlTools.IsNative(name, _environment is Pomp.Features.IDesktopControl);

        // ---- turns -----------------------------------------------------------------------------------------------------

        private void HandlePromptResult(OmpFrame frame)
        {
            var result = frame.As<PromptResultFrame>();
            if (string.IsNullOrEmpty(result.Id))
            {
                return;
            }
            var origin = _bridge.OriginOf(frame);
            bool stopRequested;
            UiErrorInfo? disconnectError;
            lock (_stateLock)
            {
                if (!_turns.TryGetValue(result.Id!, out var turn) || (origin != null && (origin.IsClosed || !ReferenceEquals(origin, _epochConnection)))) return;
                stopRequested = turn.StopRequested;
                disconnectError = turn.DisconnectError;
                _chatEngineSettled = result.SessionSettled;
                _awaitingTurnSettlement = !result.SessionSettled;
                _streamingRevision++;
            }

            var status = NormalizeStatus(result.Status);
            UiErrorInfo? error = null;
            if (status == "aborted" && !stopRequested && disconnectError != null)
            {
                status = "error";
                error = disconnectError;
            }
            else if (status == "error")
            {
                var cleaned = CleanProviderErrorMessage(result.Error?.Message);
                error = new UiErrorInfo
                {
                    Code = result.Error?.HttpStatus is int http ? "http_" + http.ToString(CultureInfo.InvariantCulture) : "provider_error",
                    Message = string.IsNullOrWhiteSpace(cleaned) ? PompLanguage.Pick("이번 응답 처리가 실패했어요.", "The turn failed.") : cleaned!,
                    Retryable = result.Error?.Retryable ?? false,
                };
            }
            else if (status == "aborted" && !stopRequested)
            {
                // POMP sent no abort for this turn: omp stopped it by itself. Say so instead of showing it as the user's Stop.
                var reason = CleanProviderErrorMessage(result.Error?.Message);
                _logger.Warn("omp ended prompt " + result.Id + " as aborted although POMP did not stop it" + (string.IsNullOrWhiteSpace(reason) ? "." : ": " + reason));
                error = new UiErrorInfo
                {
                    Code = "engine_aborted",
                    Message = string.IsNullOrWhiteSpace(reason) ? PompLanguage.Pick("POMP에서 중지하지 않았는데 엔진이 응답을 중단했어요.", "The engine stopped the response although POMP did not stop it.") : reason!,
                    Retryable = false,
                };
            }

            EndTurn(result.Id!, status, error);
            bool settledIdle;
            lock (_stateLock) settledIdle = result.SessionSettled && _turns.Count == 0;
            if (settledIdle) SetStreaming(false, origin);
            RequestInfoRefresh();
        }

        private static string NormalizeStatus(string? status)
        {
            switch (status)
            {
                case "aborted":
                    return "aborted";
                case "error":
                    return "error";
                default:
                    return "completed";
            }
        }

        /// <summary>A response that no command was waiting for: a late error for an accepted prompt, or a "parse" failure.</summary>
        private void HandleStrayResponse(OmpFrame frame)
        {
            var response = frame.As<ResponseFrame>();
            if (response.Success)
            {
                _logger.Debug("Unmatched omp response for '" + response.Command + "' (id " + response.Id + ").");
                return;
            }

            _logger.Warn("omp command '" + response.Command + "' failed: " + response.Error + (response.Code != null ? " (" + response.Code + ")" : string.Empty));
            if (!string.IsNullOrEmpty(response.Id)
                && (response.Command == OmpCommandTypes.Prompt || response.Command == OmpCommandTypes.AbortAndPrompt))
            {
                // "prompt" is acknowledged first and may fail afterwards while it is scheduled: that ends the turn.
                EndTurn(
                    response.Id!,
                    "error",
                    new UiErrorInfo { Code = response.Code ?? "prompt_failed", Message = response.Error ?? PompLanguage.Pick("요청을 실행하지 못했어요.", "The request could not be run."), Retryable = false });
            }
        }

        private void EndTurn(string promptId, string status, UiErrorInfo? error, bool rejected = false)
        {
            ChatTurnEndPayload end;
            Pomp.Features.AgentRunHistory? history; string? runId; string? team; bool fromHook; bool announced;
            List<InboundRelay>? relays = null; string? answer = null;
            TurnState finished; string? source; OmpConnection? connection; CancellationToken epoch;
            lock (_stateLock)
            {
                if (!_turns.TryGetValue(promptId, out var turn))
                {
                    return;
                }

                if (turn.Refusal is string refusal)
                {
                    status = "error";
                    error = new UiErrorInfo { Code = "connection_lost", Message = refusal };
                }
                // The connection can end during preflight, even before turnStarted. Recover under
                // the same lock as turn removal, and never infer refusal from an unanswered write.
                if (status == "error" && (!turn.Submitted || rejected) && error != null)
                {
                    if (_turns.Count == 1 && !_info.IsStreaming) _chatEngineSettled = true;
                    var code = error.Code;
                    if (turn.Reserved is { } queued && _queueSession == _info.SessionId && turn.Generation == _chatStopGeneration)
                    {
                        _chatQueue.Insert(0, queued);
                        code = "queue_rejected";
                        if (queued.Relay is { } inbound)
                        {
                            turn.Relays.Remove(inbound);
                            EndRelayRunLocked(inbound.Id);
                            inbound.State = RelayState.Queued;
                        }
                    }
                    else if (turn.RestoreDraft) code = "draft_rejected";
                    else if (turn.Reserved == null)
                        foreach (var relay in turn.Relays) relay.Refusal = error.Message;
                    error = new UiErrorInfo { Code = code, Message = error.Message, Retryable = false, ClientMessageId = turn.ClientMessageId };
                }

                if (status == "completed" && turn.StopRequested && (turn.HostTeam != null || turn.JobsStop != null || turn.TeamPatch != null))
                    status = "aborted";
                if (status == "completed" && !turn.Acp && turn.HostTeam == null && turn.Jobs.Values.Any(job => !job.Completion.Task.IsCompleted))
                {
                    if (!turn.FinishingWorkers)
                    {
                        turn.FinishingWorkers = true;
                        FinishWorkersAsync(turn, turn.Jobs.Values.Select(j => j.Completion.Task).ToArray()).Forget(_logger, "finish Ultra workers");
                    }
                    return;
                }
                if (status == "completed" && turn.HostTeam is { Succeeded: false } unfinished && (unfinished.Started || !turn.EditDeclined))
                {
                    status = "error";
                    var pipeline = unfinished.Team.Mode == "pipeline";
                    error = new UiErrorInfo
                    {
                        Code = pipeline ? "pipeline_incomplete" : "team_incomplete",
                        Message = pipeline
                            ? PompLanguage.Pick("순차 실행을 완료하지 못했어요. 미완료 단계: {0}", "The pipeline did not finish. Incomplete stage: {0}", unfinished.ActiveMembers[unfinished.Stage])
                            : PompLanguage.Pick("팀 실행을 완료하지 못했어요.", "The team did not finish."),
                    };
                }
                end = new ChatTurnEndPayload { PromptId = promptId, Status = status, Error = error };
                finished = turn; source = _info.SessionId; connection = _epochConnection; epoch = _epoch.Token;
                turn.Elapsed.Stop();
                var completeUsage = !turn.BenchmarkIncomplete && turn.BenchmarkOpenCalls == 0 && turn.BenchmarkMessageIds.Count > 0;
                end.Benchmark = new ChatTurnBenchmarkPayload
                {
                    DurationMs = turn.Elapsed.ElapsedMilliseconds,
                    OutputTokens = completeUsage ? turn.OutputTokens : (long?)null,
                    GenerationDurationMs = completeUsage ? (long)turn.GenerationDurationMs : (long?)null,
                };
                _turns.Remove(promptId);
                RequestJobsStopLocked(turn);
                if (_hostRun?.Turn == turn) _hostRun.Outcome = status == "completed" ? "completed" : status == "aborted" ? "cancelled" : "error";
                // ACP has no later omp session_settled. This also covers rejection before the prompt was written.
                if (IsAcp || turn.Acp) _chatEngineSettled = true;
                ReleaseStoppedWritesIfIdleLocked();
                _lastCompletedResourceTurn = status == "completed" ? promptId : null;
                team = turn.Team; fromHook = IsHookTurn(turn);
                RememberHookTurnLocked(turn);
                // Pause before releasing the state lock: an idle refresh must not dispatch behind a failed turn.
                if (status != "completed")
                {
                    var keepSignedOut = _queuePaused && _queueReason == AcpSignedOut && status == "aborted";
                    _queuePaused = true;
                    if (!keepSignedOut)
                        _queueReason = status == "aborted" ? PompLanguage.Pick("응답이 중지됐어요.", "Turn aborted.") :
                            error?.Code == "queue_rejected" ? error.Message : PompLanguage.Pick("응답에 오류가 발생했어요.", "Turn failed.");
                }
                history = turn.History; runId = turn.RunId;
                if (turn.Relays.Count > 0) { relays = turn.Relays.ToList(); answer = team == null ? turn.FinalText : turn.TeamReplies?.ToString(); }
                // With the turn's removal: a queued message that starts once the lock is released cannot take this one's tokens.
                foreach (var relay in turn.Relays) EndRelayRunLocked(relay.Id);
                _backgroundAgents.SetCurrentTurnTeam(null);
                _backgroundAgents.SetCurrentTurnPrompt(null);
                _metrics.Count("turn." + status);
                _metrics.Time("turn", turn.Elapsed.Elapsed);
                announced = turn.StartPosted;
                // The sender has not announced this turn yet (e.g. omp exited meanwhile): it posts this end after the start,
                // so the page never sees an end before its start.
                if (!announced) turn.PendingEnd = end;
            }
            if (finished.TeamPatch is PendingTeamPatch patch)
            {
                if (status == "completed" && _isolationResults != null && patch.Session == source && !epoch.IsCancellationRequested)
                    _isolationResults.ObserveTeamPatch(patch.Path, patch.Title, patch.Job, patch.Root, patch.Session);
                else DiscardTeamPatch(patch.Path);
            }
            ChangeContextTurn(null, ending: promptId);
            if (status != "completed") _goalRunner.Stop(PompLanguage.Pick("응답이 중단되어 목표 실행을 중지했어요.", "Goal execution stopped because the response was interrupted."));
            CloseTurnJobsAsync(finished).Forget(_logger, "close delegated work");
            // Ahead of the next queued message: a finished run leaves its one-shot mode and thinking level first.
            bool runSettled;
            // A timed-out acknowledgment does not mean omp stopped. Keep the run's limits until settlement.
            lock (_stateLock) runSettled = _chatEngineSettled || (status != "completed" && error?.Code != "timeout");
            if (runSettled) SettleHostRun();
            else if (error?.Code == "timeout") RequestInfoRefresh();

            if (!announced)
            {
                EndRelayedTurn(relays, status, error, answer);
                return;
            }

            _ui.Post(UiMessageTypes.ChatTurnEnd, end);
            if (finished.BubbleEnds.Count != 0 && connection != null && source != null)
                _commands.Enqueue(() => ResolveLiveTargetsAsync(finished, connection, source, epoch));
            PublishTabs();
            // A reply may have written a skill (the model was asked to make one): the list and the engine catch up.
            if (!IsAcp) _commands.Enqueue(CatchUpSkillsAfterReplyAsync);
            if (history != null && runId != null)
            {
                try { history.End(runId, status); PublishRunHistory(); }
                catch (Exception ex) { _logger.Warn("Run history could not be saved: " + ex.Message); }
            }
            // The relayed messages of this turn end (their limits, tokens and outcome) before the next queued message can start its own turn.
            EndRelayedTurn(relays, status, error, answer);
            if (status != "completed")
            {
                // The pause and its reason were set with the turn's removal above: an explicit resume right after the end must not be undone here.
                PublishChatQueue();
                // The run is over however it ended: what this conversation sent to other tabs meanwhile can be kept now.
                ScheduleRelayFlush();
            }
            else ScheduleQueueDispatch();
            // A run another conversation asked for ends for that conversation's event rules (ApplyRelayUpdate), not for this tab's.
            if (team != null && relays == null) RaiseHookEvent(status == "completed" ? "team.completed" : "team.failed", "team", team, "Team run " + status + ".", promptId, fromHook);
        }

        /// <summary>The turn of a message another conversation sent here ended: that conversation gets the outcome and the final answer only.</summary>
        private void EndRelayedTurn(List<InboundRelay>? relays, string status, UiErrorInfo? error, string? answer)
        {
            if (relays == null) return;
            foreach (var relay in relays)
                FinishInboundRelay(relay, status == "completed" ? "done" : status == "aborted" ? "stopped" : "failed", error?.Message, status == "completed" ? answer : null);
        }

        private void EndAllTurns(string status, UiErrorInfo? error)
        {
            _taskApprovalDetails.Clear();
            List<string> ids;
            lock (_stateLock)
            {
                ids = _turns.Keys.ToList();
            }

            foreach (var id in ids)
            {
                EndTurn(id, status, error);
            }
        }

        /// <summary>The process is gone: close whatever the UI still shows as running.</summary>
        private void ResetStreamingState(string reason)
        {
            List<string> assistantIds;
            List<KeyValuePair<string, ToolState>> tools;
            lock (_stateLock)
            {
                assistantIds = _assistantMessages.Keys.ToList();
                tools = _toolStarts.ToList();
                _assistantMessages.Clear();
                _suppressedAssistantIds.Clear();
                _toolStarts.Clear();
                _currentAssistantId = null;
                _chatEngineSettled = true;
                _awaitingTurnSettlement = false;
            }

            foreach (var id in assistantIds)
            {
                _ui.Post(UiMessageTypes.ChatAssistantEnd, new ChatAssistantEndPayload { MessageId = id, StopReason = "aborted", ErrorMessage = reason });
            }

            foreach (var tool in tools)
            {
                _ui.Post(
                    UiMessageTypes.ChatToolEnd,
                    new ChatToolEndPayload
                    {
                        ToolCallId = tool.Key,
                        ToolName = tool.Value.Name,
                        IsError = true,
                        ResultText = reason,
                        DurationMs = tool.Value.ElapsedMilliseconds,
                    });
            }

            SetStreaming(false);
        }

        // ---- session info ------------------------------------------------------------------------------------------------

        /// <param name="streaming">The new state.</param>
        /// <param name="origin">The connection whose frame reported it, if any. Checked under the lock that the connection-ended
        /// reset also takes: once that process is closed its late events change nothing.</param>
        private void SetStreaming(bool streaming, Pomp.Bridge.OmpConnection? origin = null)
        {
            SessionInfoPayload updated;
            lock (_stateLock)
            {
                if (origin != null && origin.IsClosed)
                {
                    return;
                }

                _streamingRevision++;
                if (streaming) { _chatEngineSettled = false; _offerPersistent = false; }
                // The run is over: a steer it took was delivered (or taken back by SteerAsync), so Stop needs no withdrawal any more.
                if (!streaming)
                {
                    _steersSent.Clear();
                    ReleaseStoppedWritesIfIdleLocked();
                }
                if (_info.IsStreaming == streaming)
                {
                    return;
                }

                updated = CloneInfo(_info);
                updated.IsStreaming = streaming;
                _info = updated;
                _infoJson = PompJson.Serialize(updated);
            }

            PostSessionInfo(updated);
            PublishTabs();
            if (!streaming) ScheduleQueueDispatch();
        }

        private static string LimitPlanText(string text, int limit) => text.Length <= limit ? text : text.Substring(0, limit);

        /// <summary>
        /// Applies a <c>get_state</c> payload and posts <c>session/info</c> when something changed; false when it was not applied.
        /// With <paramref name="revision"/> (taken when the request was sent), activity flags and mode progress are ignored
        /// independently when newer events have already been handled.
        /// <paramref name="currentLocked"/> is checked under the state lock in the same section that commits the snapshot. <paramref name="confirmSession"/> also ends an
        /// uncertain switch and, with <paramref name="acceptRecovery"/>, records this conversation as the recovered one. Never call
        /// this (or post to the page) while holding the state lock: the page's ready handler takes that lock while holding the hub's.
        /// </summary>
        private bool ApplyState(JObject state, (long Streaming, long Mode)? revision = null, bool acceptRecovery = false, Func<bool>? currentLocked = null,
            bool confirmSession = false, bool newConversation = false)
        {
            lock (_stateLock) if ((!acceptRecovery && _recoveryStatus != "ready") || (currentLocked != null && !currentLocked())) return false;
            ModelInfoPayload? model = null;
            var modelObject = state.GetObject("model");
            if (modelObject != null)
            {
                var modelId = modelObject.GetString("id");
                if (!string.IsNullOrEmpty(modelId))
                {
                    model = new ModelInfoPayload
                    {
                        Provider = modelObject.GetString("provider") ?? string.Empty,
                        Id = modelId!,
                        Name = modelObject.GetString("name"),
                        ContextWindow = modelObject.GetLong("contextWindow") is long capacity && capacity > 0 && capacity <= 1000000000 ? capacity : (long?)null,
                    };
                }
            }

            ContextUsagePayload? usage = null;
            var usageObject = state.GetObject("contextUsage");
            if (usageObject != null)
            {
                var tokens = usageObject.GetLong("tokens");
                var window = usageObject.GetLong("contextWindow");
                if (tokens.HasValue && window.HasValue && window.Value > 0)
                {
                    usage = new ContextUsagePayload
                    {
                        Tokens = tokens.Value,
                        ContextWindow = window.Value,
                        Percent = usageObject.GetDouble("percent") ?? (tokens.Value * 100.0 / window.Value),
                    };
                }
            }

            FastModePayload? fastMode = null;
            if (modelObject != null)
            {
                var fastEnabled = state.GetBool("fastModeEnabled") ?? false;
                fastMode = new FastModePayload
                {
                    // Enabled implies available: the user must always be able to turn it off again.
                    Available = fastEnabled || HasServiceTierFamily(modelObject),
                    Enabled = fastEnabled,
                    Active = state.GetBool("fastModeActive") ?? false,
                };
            }

            var phases = new List<AgentPlanPhasePayload>();
            var planTruncated = false; var taskCount = 0;
            if (state["todoPhases"] is JArray rawPhases)
            {
                foreach (var phase in rawPhases.OfType<JObject>())
                {
                    if (phases.Count >= 20 || taskCount >= 200) { planTruncated = true; break; }
                    if (!(phase["tasks"] is JArray tasks)) continue;
                    var shown = new AgentPlanPhasePayload { Name = LimitPlanText(phase.GetString("name") ?? "", 200) };
                    foreach (var task in tasks.OfType<JObject>())
                    {
                        if (taskCount >= 200) { planTruncated = true; break; }
                        var status = task.GetString("status");
                        if (status == null || !PlanStatuses.Contains(status)) continue;
                        shown.Tasks.Add(new AgentPlanTaskPayload { Content = LimitPlanText(task.GetString("content") ?? "", 600), Status = status }); taskCount++;
                    }
                    phases.Add(shown);
                }
            }

            // The whole plan (the page above holds the first 20 phases / 200 tasks), kept for the paged plan view and its row edits.
            PlanSnapshot? previousPlan; lock (_stateLock) previousPlan = _enginePlan;
            var plan = state["todoPhases"] is JArray wholePlan ? PlanSnapshot.Of(wholePlan, previousPlan) : null;

            SessionInfoPayload updated;
            bool modelChanged, thinkingChanged, changed, planChanged, settlementChanged, engineSettled;
            lock (_stateLock)
            {
                // While a switch of conversation is unconfirmed, only the switch itself (confirmSession) may change what the page shows: a
                // background refresh sent after new_session would otherwise publish the engine's new id before the host confirmed it (or
                // after it refused it). A bubble transition takes no other state at all.
                if ((!acceptRecovery && (_recoveryStatus != "ready" || (_sessionSwitchUncertain && (_bubbleTransition || !confirmSession)))) || (currentLocked != null && !currentLocked())) return false;
                var currentActivity = !revision.HasValue || revision.Value.Streaming == _streamingRevision;
                var currentMode = !revision.HasValue || revision.Value.Mode == _modeRevision;
                modelChanged = _info.Model?.Provider != model?.Provider || _info.Model?.Id != model?.Id;
                var scopeChanged = modelChanged || _info.SessionId != state.GetString("sessionId");
                if (scopeChanged && !currentMode)
                {
                    // A concurrent snapshot/event changed the binding. Let a fresh read resolve it.
                    if (_refreshRunning) _refreshQueued = true;
                    return false;
                }
                if (scopeChanged || confirmSession)
                {
                    _modeRevision++;
                    _offerPersistent = newConversation && ModePolicy.DefaultPersistent && state.GetLong("messageCount") == 0;
                    _oneShotRestore = null;
                }
                if (state.GetBool("isStreaming") == true || state.GetLong("messageCount") > 0) _offerPersistent = false;
                var settled = currentActivity ? state.GetBool("isSettled") == true : _chatEngineSettled;
                engineSettled = settled;
                settlementChanged = settled != _chatEngineSettled;
                _chatEngineSettled = settled;
                if (settled)
                {
                    _awaitingTurnSettlement = false;
                    ReleaseStoppedWritesIfIdleLocked();
                }
                // A live policy toggle can change the window without changing the provider or model ID.
                // The previous /context measurement includes the old free space and compaction buffer.
                var previousWindow = _info.Model?.ContextWindow ?? _info.ContextUsage?.ContextWindow;
                var currentWindow = model?.ContextWindow ?? usage?.ContextWindow;
                if (previousWindow.HasValue && currentWindow.HasValue && previousWindow != currentWindow) ForgetContextBreakdown();
                if (usage != null) usage.Breakdown = ContextBreakdownFor(state.GetString("sessionId"));
                thinkingChanged = !string.Equals(_info.ThinkingLevel, state.GetString("thinkingLevel"), StringComparison.Ordinal);
                _sessionFile = state.GetString("sessionFile");
                _sessionFolderRoot = _workingDirectory;
                var recoveryMessage = _info.RecoveryMessage;
                if (confirmSession)
                {
                    _sessionSwitchUncertain = false;
                    if (acceptRecovery)
                    {
                        _recoveryStatus = "ready"; recoveryMessage = null;
                        _recoveryFile = _sessionFile; _recoverySession = state.GetString("sessionId"); _recoveryRoot = _workingDirectory;
                    }
                }
                _taskApprovalDetails.SetSession(state.GetString("sessionId") ?? "");
                _enginePlan = plan;
                _configuredThinkingLevel = state.GetString("configuredThinkingLevel");
                updated = new SessionInfoPayload
                {
                    RecoveryStatus = _recoveryStatus,
                    RecoveryMessage = recoveryMessage,
                    Model = model,
                    ThinkingLevel = state.GetString("thinkingLevel"),
                    SessionId = state.GetString("sessionId"),
                    SessionName = state.GetString("sessionName"),
                    TodoPhases = phases, PlanTruncated = planTruncated,
                    HasPendingAsyncWork = currentActivity ? state.GetBool("hasPendingAsyncWork") ?? false : _info.HasPendingAsyncWork,
                    PlanTaskCount = plan?.TaskCount ?? 0, PlanOpenCount = plan?.OpenCount ?? 0, PlanRevision = plan?.Revision,
                    ContextUsage = usage,
                    IsStreaming = _acpRun != null || (currentActivity ? state.GetBool("isStreaming") ?? _info.IsStreaming : _info.IsStreaming),
                    WorkingDirectory = string.IsNullOrEmpty(_workingDirectory) ? null : _workingDirectory,
                    FastMode = fastMode,
                    Mode = HostModeForStateLocked(state.GetString("sessionId"), model, state),
                };
                // A request parked before the first launch belongs to the first confirmed conversation, not a later idle "+" in this child.
                if (confirmSession)
                    foreach (var pending in _pendingPrefills) pending.Payload.SessionId ??= updated.SessionId;
                if (_info.SessionId != updated.SessionId) InvalidateInlineSessionLocked();
                planChanged = _info.SessionId != updated.SessionId || _info.SessionName != updated.SessionName ||
                    _info.PlanRevision != updated.PlanRevision || _info.IsStreaming != updated.IsStreaming ||
                    _info.HasPendingAsyncWork != updated.HasPendingAsyncWork || _info.RecoveryStatus != updated.RecoveryStatus;
                // Event-rule forwarding belongs to one conversation: any confirmed change of conversation turns it off.
                if (!string.IsNullOrEmpty(updated.SessionId)) ResetHooksIfSessionChangedLocked(updated.SessionId!);
                var json = PompJson.Serialize(updated);
                changed = json != _infoJson;
                if (changed)
                {
                    _info = updated;
                    _infoJson = json;
                }
            }

            // These publish to the page, so they run after the state lock is released.
            if (modelChanged) EnqueueHostModeSync();
            if (engineSettled) SettleHostRun();
            RememberSession(state);
            // A conversation the breakdown was not measured for yet (first state, new or switched session): measure it once idle.
            if (!string.IsNullOrEmpty(state.GetString("sessionId")) && !ContextMeasured(state.GetString("sessionId")) && state.GetBool("isStreaming") != true) ScheduleContextRefresh();
            ObserveAdvisorContext();
            if (modelChanged) _advisors.Refresh();
            _backgroundAgents.SetSession(_workingDirectory, state.GetString("sessionId") ?? "");
            if (Volatile.Read(ref _workspaceSwitching) == 0) _isolationResults?.SetContext(_workingDirectory, state.GetString("sessionId") ?? "");
            _interactiveTerminal.SetSession(_workingDirectory, state.GetString("sessionId") ?? "");
            _interactiveTerminal.ProbeAsync(_disposeCts.Token).Forget(_logger, "terminal capability");
            _projectHooks?.SetSession(_workingDirectory, state.GetString("sessionId") ?? "");
            if (!changed)
            {
                if (settlementChanged) ScheduleQueueDispatch();
                return true;
            }

            PostSessionInfo(updated);
            // The engine setup shows the model and the thinking level (and re-reads the levels a model offers).
            // Provider publication reads the host state under its own publication lock. Do not invert
            // that order when recovery applies a snapshot while holding the host state lock.
            if (modelChanged || thinkingChanged)
                Task.Run(() => _providerSetup.SessionInfoChanged(modelChanged)).Forget(_logger, "provider session refresh");
            ComputerSessionObserved(updated.SessionId);
            ResourceSessionObserved(updated.SessionId);
            KnowledgeSessionObserved(updated.SessionId);
            ConversationObserved(updated.SessionId);
            if (planChanged) NotifyConversationChanged();
            if (!updated.IsStreaming) ScheduleQueueDispatch();
            return true;
        }

        /// <summary>Refreshes <c>session/info</c> from <c>get_state</c> (coalesced: bursts of triggers cause one extra refresh at most).</summary>
        private void RequestInfoRefresh()
        {
            lock (_stateLock)
            {
                if (_refreshRunning)
                {
                    _refreshQueued = true;
                    return;
                }

                _refreshRunning = true;
            }

            Task.Run(RefreshLoopAsync).Forget(_logger, "session info refresh");
        }

        private async Task RefreshLoopAsync()
        {
            while (true)
            {
                try
                {
                    if (_bridge.State == BridgeState.Running && Volatile.Read(ref _disposed) == 0)
                    {
                        (long Streaming, long Mode) revision; OmpConnection? connection; CancellationToken token; string? session;
                        lock (_stateLock)
                        {
                            revision = SnapshotRevisionLocked; connection = _epochConnection; token = _epoch.Token;
                            session = _info.SessionId;
                        }

                        if (connection != null)
                        {
                            var response = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                            if (response.Success && response.Data is JObject state)
                                ApplyState(state, revision, currentLocked: () => !token.IsCancellationRequested && ReferenceEquals(connection, _epochConnection) && session == _info.SessionId);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.Debug("Refreshing the session info failed: " + ex.Message);
                }

                bool waitForSettlement;
                CancellationToken settleToken;
                lock (_stateLock)
                {
                    waitForSettlement = !_refreshQueued && QueueWaitingForSettlementLocked();
                    if (!_refreshQueued && !waitForSettlement)
                    {
                        _refreshRunning = false;
                        return;
                    }

                    _refreshQueued = false;
                    settleToken = _epoch.Token;
                }
                if (waitForSettlement)
                {
                    // Async work can settle without session_settled (for example, cancellation after a yield).
                    // Poll only while an unpaused ordinary queue is waiting, without blocking the command worker.
                    try { await Task.Delay(TimeSpan.FromSeconds(1), settleToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { } // The next iteration observes the current epoch or exits.
                }
            }
        }

        private static SessionInfoPayload CloneInfo(SessionInfoPayload source) => new SessionInfoPayload
        {
            RecoveryStatus = source.RecoveryStatus,
            RecoveryMessage = source.RecoveryMessage,
            Model = source.Model,
            ThinkingLevel = source.ThinkingLevel,
            SessionId = source.SessionId,
            SessionName = source.SessionName,
            TodoPhases = source.TodoPhases, PlanTruncated = source.PlanTruncated, HasPendingAsyncWork = source.HasPendingAsyncWork,
            PlanTaskCount = source.PlanTaskCount, PlanOpenCount = source.PlanOpenCount, PlanRevision = source.PlanRevision,
            ContextUsage = source.ContextUsage,
            IsStreaming = source.IsStreaming,
            WorkingDirectory = source.WorkingDirectory,
            FastMode = source.FastMode,
            Mode = source.Mode,
        };

        /// <summary>
        /// Whether omp's fast mode (/fast, set_fast_mode) can switch this model: its provider family has a priority service tier.
        /// Mirrors the pinned engine's service-tier families (OpenAI, Anthropic, Google, and Devin models with a fast lane). A Codex
        /// model whose discovered tiers lack "priority" has no fast mode, and Fireworks and GitHub Copilot are never inferred as
        /// openai-class. An unknown shape says no; omp still has the last word (set_fast_mode fails for a model without a tier).
        /// </summary>
        internal static bool HasServiceTierFamily(JObject model)
        {
            var provider = model.GetString("provider") ?? string.Empty;
            var api = model.GetString("api") ?? string.Empty;
            if (api == "devin-agent") return model["priorityLane"] is JObject;
            if (api == "openai-codex-responses" && model["serviceTiers"] is JArray tiers && tiers.Count > 0
                && !tiers.Any(tier => tier.Type == JTokenType.String && (string?)tier == "priority"))
                return false;
            if (provider == "fireworks" || provider == "github-copilot") return api == "anthropic-messages";
            var identityClass = model.GetObject("identity")?.GetString("class");
            switch (provider)
            {
                case "openai":
                case "openai-codex":
                case "google":
                case "google-vertex":
                    return true;
                case "openrouter":
                    return identityClass == "anthropic" || identityClass == "gemini" || identityClass == "openai";
            }

            return api == "anthropic-messages" || (identityClass == "openai" && api is "openai-completions" or "openai-responses" or "openai-codex-responses");
        }

        private HostHelloPayload BuildHello() => new HostHelloPayload
        {
            Version = _environment.HostVersion ?? string.Empty,
            VsVersion = _environment.VsVersion,
            Locale = PompLanguage.Locale,
            IncludeEditorContextByDefault = _settings.IncludeEditorContextByDefault,
            DefaultStrictWorkScope = (_settings as IWorkScopeSettings)?.DefaultStrictWorkScope == true,
            QuestionsEnabled = QuestionsEnabled,
            ComposerPredictions = _settings.ComposerPredictions,
            WordCompletion = _settings.WordCompletion,
            ShowTurnBenchmarks = _settings.ShowTurnBenchmarks,
            AutoExpandThinking = _settings.AutoExpandThinking,
            ShowRemainingQuota = _settings.ShowRemainingQuota,
            ApprovalMode = _settings.ApprovalMode,
            Shortcuts = (_settings as IUiShortcutSettings)?.Shortcuts ?? new UiShortcutsPayload(),
        };

        /// <summary>A host/hello that is about to be sent: remembers its JSON, so a later identical one is not sent again.</summary>
        private HostHelloPayload BuildHelloToSend()
        {
            var hello = BuildHello();
            var json = PompJson.Serialize(hello);
            lock (_helloLock)
            {
                _lastHelloJson = json;
            }

            return hello;
        }

        /// <summary>The language or another setting was changed in the options: the page gets a new host/hello when it differs from the last one sent.</summary>
        private void OnHelloSettingsChanged(object? sender, EventArgs e)
        {
            if (!_settings.ComposerPredictions) CancelComposerPrediction();
            _interactiveTerminal.Publish();
            _interactiveTerminal.ProbeAsync(_disposeCts.Token).Forget(_logger, "terminal capability");
            DictationSettingsChanged();
            if (ReferenceEquals(sender, _settings)) ComputerOptionsChanged();
            if (ReferenceEquals(sender, _settings) && (IsAcp || AcpSelected))
            {
                SessionInfoPayload? updatedAcp = null;
                lock (_stateLock)
                {
                    if (_acpMode != null && _acpRun == null)
                    {
                        var policy = ModePolicy;
                        var wasDefault = _acpMode.DefaultPersistent;
                        var nextDuration = _acpMode.DurationMinutes is int d ? Math.Min(d, policy.MaxMinutes) : (int?)null;
                        var nextWorkers = _acpMode.HasUltra
                            ? UltraWorkersOrDefault(_acpMode.UltraWorkers, _acpMode.UltraWorker, _acpMode.UltraThinking, policy.MaxUltraWorkers)
                            : null;
                        _acpMode = new PompModePayload
                        {
                            Mode = _acpMode.Mode, PersistentAvailable = _acpMode.PersistentAvailable, UltraAvailable = _acpMode.UltraAvailable,
                            PersistentManaged = _acpMode.PersistentManaged, UltraManaged = _acpMode.UltraManaged,
                            Confirm = policy.Confirm, MaxMinutes = policy.MaxMinutes, TokenLimit = policy.TokenLimit,
                            DurationMinutes = _acpMode.HasPersistent ? nextDuration ?? policy.MaxMinutes : null,
                            PersistentThinking = _acpMode.PersistentThinking, UltraWorker = nextWorkers?[0].Worker ?? _acpMode.UltraWorker, UltraThinking = nextWorkers?[0].Thinking ?? _acpMode.UltraThinking,
                            UltraWorkers = nextWorkers, MaxUltraWorkers = policy.MaxUltraWorkers,
                            Phase = _acpMode.Phase, StartedAt = _acpMode.StartedAt, Deadline = _acpMode.Deadline, Tokens = _acpMode.Tokens,
                            Effort = _acpMode.Effort, SentMode = _acpMode.SentMode, DefaultPersistent = wasDefault && policy.DefaultPersistent,
                        };
                        updatedAcp = _info = CloneInfo(_info);
                    }
                }
                if (updatedAcp != null) PostSessionInfo(updatedAcp);
            }
            ApplyExtendedContextSetting();
            ApplyModelRoleSettings();
            if (ReferenceEquals(sender, _settings)) _providerSetup.NotifySettingsChanged();
            if (ReferenceEquals(sender, _settings) && _bridge.State == BridgeState.Running) RequestInfoRefresh();
            if (ReferenceEquals(sender, _settings)) RefreshHostModePolicy();
            PostHelloIfChanged();
        }

        private void PostHelloIfChanged()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var hello = BuildHello();
            var json = PompJson.Serialize(hello);
            lock (_helloLock)
            {
                if (string.Equals(json, _lastHelloJson, StringComparison.Ordinal))
                {
                    return;
                }

                _lastHelloJson = json;
            }

            _ui.Post(UiMessageTypes.HostHello, hello, UiDelivery.State);
        }

        /// <summary>The identity, queue and outstanding UI actions must be restored before the ordered chat replay.</summary>
        private IEnumerable<UiMessage> BuildSnapshot(bool resumeTab)
        {
            BridgeStatePayload bridge;
            SessionInfoPayload info;
            lock (_stateLock)
            {
                bridge = _bridgeState;
                info = DisplayInfoLocked(_info);
            }

            yield return new UiMessage(UiMessageTypes.HostHello, BuildHelloToSend());
            yield return new UiMessage(UiMessageTypes.BridgeState, bridge);
            yield return new UiMessage(UiMessageTypes.SessionInfo, info);
            yield return new UiMessage(UiMessageTypes.ChatQueueState, QueueView());
            if (!resumeTab)
                foreach (var panel in BuildPanelSnapshot(includeTabs: true)) yield return panel;
            foreach (var request in GoalRequestSnapshot()) yield return request;
            foreach (var request in TakePendingUiRequests()) yield return request;
        }

        private IEnumerable<UiMessage> BuildPanelSnapshot(bool includeTabs)
        {
            EngineInfoPayload? engine;
            lock (_stateLock) engine = _engineInfo;
            yield return new UiMessage(UiMessageTypes.CommandsState, CommandsSnapshot());
            if (engine != null) yield return new UiMessage(UiMessageTypes.EngineInfo, engine);
            yield return new UiMessage(UiMessageTypes.ToolsState, ToolsView());
            yield return new UiMessage(UiMessageTypes.SkillsState, SkillsView());
            yield return new UiMessage(UiMessageTypes.McpState, McpView());
            yield return new UiMessage(UiMessageTypes.CatalogState, CatalogView());
            yield return new UiMessage(UiMessageTypes.RulesState, RulesView());
            yield return new UiMessage(UiMessageTypes.HooksState, HooksView());
            yield return ComputerStateMessage();
            yield return DictationStateMessage();
            yield return AgentsStateMessage();
            // ActivateAsync already publishes the projection for all children. Do not read the tab store and roster again.
            if (includeTabs) yield return new UiMessage(UiMessageTypes.ConversationTabsState, TabsView());
            yield return new UiMessage(UiMessageTypes.AgentsHistoryState, RunHistory()?.View() ?? new AgentsHistoryStatePayload());
        }

        // ---- notices -------------------------------------------------------------------------------------------------------

        private void PostNotice(string level, string message, string? format = null)
        {
            message = StripTerminalEscapes(message);
            if (string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            _ui.Post(UiMessageTypes.ChatNotice, new ChatNoticePayload { Level = level, Message = message, Format = format });
        }

        /// <summary>Tells the user what happened to a <c>.pomp</c> that was recorded for another workspace root.</summary>
        private void ReportWorkspaceOrigin(WorkspaceOrigin.Outcome origin)
        {
            if (origin.Change == WorkspaceOrigin.Change.None) return;
            var from = origin.From ?? string.Empty;
            var copied = origin.Change == WorkspaceOrigin.Change.Copied;
            _logger.Info("POMP data " + (copied ? "copied" : "moved") + " from " + from + "; paths were rewritten, conversations kept.");
            PostNotice("info", copied
                ? PompLanguage.Pick(
                    "{0}에서 복사한 POMP 데이터의 대화와 기록 경로를 이 작업 영역으로 고쳐, 이전 대화를 그대로 이어 쓸 수 있어요.",
                    "The POMP data copied from {0} now points at this workspace: its conversations and records carry on here.",
                    from)
                : PompLanguage.Pick("작업 영역이 {0}에서 옮겨져, POMP 대화와 기록의 경로를 새 위치로 고쳤어요.", "This workspace moved from {0}; POMP's conversations and records now point at the new location.", from));
            if (origin.Quarantine != null && !origin.Recycled)
                PostNotice("warning", PompLanguage.Pick(
                    "이전 위치의 격리 작업 사본을 휴지통으로 옮기지 못해 {0}에 모아 두었어요. 필요 없으면 지워도 돼요.",
                    "The isolation copies of the old location could not be recycled; they are gathered in {0}. You can delete it.",
                    origin.Quarantine));
        }

        private static readonly System.Text.RegularExpressions.Regex TerminalEscape = new System.Text.RegularExpressions.Regex(
            @"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[@-Z\\-_])", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        /// <summary>omp formats command output for a terminal: colour/cursor escape sequences mean nothing in the chat page.</summary>
        internal static string StripTerminalEscapes(string text) =>
            text.IndexOf('\u001B') < 0 ? text : TerminalEscape.Replace(text, string.Empty);

        /// <summary>
        /// Informational notices about omp's own plumbing (omp 19: which tool commands were mounted or unmounted) that mean nothing
        /// to the user; they go to the log. Warnings and errors are always shown.
        /// </summary>
        internal static bool IsEngineHousekeepingNotice(string level, string message) =>
            level == "info" && System.Text.RegularExpressions.Regex.IsMatch(message, @"\ATool commands: (?:added|removed) ", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        private static string NormalizeLevel(string? level)
        {
            switch (level)
            {
                case "warning":
                case "warn":
                    return "warning";
                case "error":
                    return "error";
                default:
                    return "info";
            }
        }

        private void HandleExtensionError(OmpFrame frame)
        {
            var frameData = frame.As<ExtensionErrorFrame>();
            string? name = null;
            if (!string.IsNullOrEmpty(frameData.ExtensionPath))
            {
                try
                {
                    name = Path.GetFileName(frameData.ExtensionPath!.TrimEnd('\\', '/'));
                }
                catch (ArgumentException)
                {
                    name = frameData.ExtensionPath;
                }
            }

            var message = "omp extension" + (string.IsNullOrEmpty(name) ? string.Empty : " '" + name + "'")
                + (string.IsNullOrEmpty(frameData.Event) ? string.Empty : " (" + frameData.Event + ")")
                + " failed: " + (frameData.Error ?? "unknown error");
            _logger.Warn(message);
            var source = (string.IsNullOrEmpty(name) ? string.Empty : " '" + name + "'")
                + (string.IsNullOrEmpty(frameData.Event) ? string.Empty : " (" + frameData.Event + ")");
            var pageMessage = PompLanguage.Pick("확장{0}에서 오류가 발생했어요: {1}", "Extension{0} failed: {1}",
                source, frameData.Error ?? PompLanguage.Pick("알 수 없는 오류", "unknown error"));
            PostNotice("warning", pageMessage);
        }

        // ---- host tools / host URIs ---------------------------------------------------------------------------------------

        private void HandleHostToolCall(OmpFrame frame)
        {
            var origin = _bridge.OriginOf(frame);
            HostToolCallFrame call;
            try
            {
                call = frame.As<HostToolCallFrame>();
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException || ex is InvalidCastException)
            {
                // Never leave omp waiting for a result that cannot be produced.
                _logger.Warn("Malformed host_tool_call frame: " + ex.Message);
                var id = frame.Json.GetString("id");
                if (!string.IsNullOrEmpty(id))
                {
                    SendFrameQuietlyAsync(OmpCommands.HostToolResult(id!, HostToolResult.Error("The host_tool_call frame was malformed: " + ex.Message)), origin)
                        .Forget(_logger, "host_tool_result");
                }

                return;
            }

            if (origin != null && origin.IsClosed)
            {
                // A frame still buffered from an omp process that has ended: its result could never be delivered, and a tool must
                // not run (or ask for approval) on behalf of a process that is gone.
                _logger.Debug("Ignoring host_tool_call '" + call.ToolName + "' of an omp process that has ended.");
                return;
            }

            Func<JObject, CancellationToken, Task>? reply = null;
            if (origin != null)
            {
                reply = (result, token) => origin.SendFrameAsync(result, token);
            }

            var handling = origin != null && HostControlTools.IsNative(call.ToolName, _environment is Pomp.Features.IDesktopControl)
                ? _dispatcher.HandleInternalCallAsync(call, origin, reply!, HandleHostControlAsync)
                : _dispatcher.HandleCallAsync(call, origin, reply);
            handling.Forget(_logger, "host tool '" + call.ToolName + "'");
        }

        /// <summary>pomp registers no host URI schemes, so every request is answered with an error (omp never asks in practice).</summary>
        private void HandleHostUriRequest(OmpFrame frame)
        {
            var id = frame.Json.GetString("id");
            if (string.IsNullOrEmpty(id))
            {
                return;
            }

            var reply = new JObject
            {
                ["type"] = OmpCommandTypes.HostUriResult,
                ["id"] = id,
                ["isError"] = true,
                ["error"] = "pomp does not register any tool URI schemes.",
            };
            SendFrameQuietlyAsync(reply, _bridge.OriginOf(frame)).Forget(_logger, "host_uri_result");
        }

        /// <summary>
        /// Sends a reply to a request of omp. With an <paramref name="origin"/> it goes to that omp process only: once that process has
        /// ended the reply is dropped rather than reaching a restarted process, which may even reuse the request id.
        /// </summary>
        private async Task SendFrameQuietlyAsync(JObject frame, Pomp.Bridge.OmpConnection? origin)
        {
            try
            {
                if (origin != null)
                {
                    await origin.SendFrameAsync(frame, _disposeCts.Token).ConfigureAwait(false);
                }
                else
                {
                    await _bridge.SendFrameAsync(frame, _disposeCts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _logger.Debug("Could not send '" + ((string?)frame["type"] ?? "frame") + "' to omp: " + ex.Message);
            }
        }

        // ---- extension UI (dialogs and tool approvals) ----------------------------------------------------------------------

        private void HandleExtensionUiRequest(OmpFrame frame)
        {
            var origin = _bridge.OriginOf(frame);
            ExtensionUiRequestFrame request;
            try
            {
                request = frame.As<ExtensionUiRequestFrame>();
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException || ex is InvalidCastException)
            {
                // A dialog we cannot show would leave omp waiting: answer it as cancelled.
                _logger.Warn("Malformed extension_ui_request frame: " + ex.Message);
                var id = frame.Json.GetString("id");
                if (!string.IsNullOrEmpty(id) && ExpectsUiAnswer(frame.Json.GetString("method")))
                {
                    SendFrameQuietlyAsync(OmpCommands.ExtensionUiCancelled(id!), origin).Forget(_logger, "extension_ui_response");
                }

                return;
            }

            switch (request.Method)
            {
                case OmpUiMethods.Select:
                case OmpUiMethods.Confirm:
                case OmpUiMethods.Input:
                case OmpUiMethods.Editor:
                    if (origin != null && origin.IsClosed)
                    {
                        // Asked by an omp process that has ended: no answer can reach it, so the user is not asked.
                        return;
                    }

                    if (HandleDiskEditHold(request, origin) || HandleWriteHold(request, origin)) break;
                    var permission = OmpApprovalMapper.TryMap(request);
                    if (permission != null)
                    {
                        if (permission.ToolName == "task")
                        {
                            lock (_stateLock) permission.Tasks = _taskApprovalDetails.Match(_info.SessionId ?? "", request.Title ?? "");
                        }
                        HandleApprovalAsync(request, permission, origin).Forget(_logger, "omp approval '" + permission.ToolName + "'");
                    }
                    else
                    {
                        HandleDialogAsync(request, frame.Json, origin).Forget(_logger, "omp dialog '" + request.Method + "'");
                    }

                    break;
                case OmpUiMethods.Form:
                    if (origin != null && origin.IsClosed)
                    {
                        return;
                    }

                    HandleDialogAsync(request, frame.Json, origin).Forget(_logger, "omp dialog '" + request.Method + "'");
                    break;
                case OmpUiMethods.Cancel:
                    CancelOmpRequest(frame.Json.GetString("targetId"), origin);
                    break;
                case OmpUiMethods.Notify:
                    if (IsEngineHousekeepingNotice(NormalizeLevel(frame.Json.GetString("notifyType")), request.Message ?? "")) break;
                    if (HandleWorkerPlan(request.Message, origin)) break;
                    if (HandleTaskDetailsNotification(request.Message, origin) || HandleToolsNotification(request.Message, origin) || HandleInlineNotification(request.Message, origin) || HandleMemberStopNotification(request.Message, origin) || HandleAdvisorNotification(request.Message, origin) || HandleReviewReporterNotification(request.Message, origin) || HandleDiskEditNotification(request.Message, origin) || HandleWriteDone(request.Message) || HandleRelayNotification(request.Message, origin) || HandleHostRestingNotification(request.Message, origin) || HandleProviderMetaNotification(request.Message, origin)) break;
                    PostNotice(NormalizeLevel(frame.Json.GetString("notifyType")), request.Message ?? string.Empty);
                    break;
                default:
                    if (ExpectsUiAnswer(request.Method))
                    {
                        // A dialog kind this host cannot show (omp's "ask", or one a later engine adds): omp waits for an answer, so
                        // it gets the one every dialog accepts. Answering a request that expected none is harmless (omp drops it).
                        _logger.Warn("Cancelling the omp UI request '" + request.Method + "': this host has no dialog for it.");
                        if (!string.IsNullOrEmpty(request.Id) && (origin == null || !origin.IsClosed))
                        {
                            SendFrameQuietlyAsync(OmpCommands.ExtensionUiCancelled(request.Id), origin).Forget(_logger, "extension_ui_response");
                        }

                        break;
                    }

                    // setStatus, setWidget, setTitle, set_editor_text, open_url: presentation only, no place for them in the chat UI.
                    _logger.Debug("Ignoring the omp UI method '" + request.Method + "'.");
                    break;
            }
        }

        /// <summary>
        /// False only for the methods omp documents as fire-and-forget (presentation updates, <c>open_url</c>, its own <c>cancel</c>):
        /// every other method, known to this host or not, is a dialog omp waits on.
        /// </summary>
        internal static bool ExpectsUiAnswer(string? method)
        {
            switch (method)
            {
                case OmpUiMethods.Cancel:
                case OmpUiMethods.Notify:
                case OmpUiMethods.SetStatus:
                case OmpUiMethods.SetWidget:
                case OmpUiMethods.SetTitle:
                case OmpUiMethods.SetEditorText:
                case OmpUiMethods.OpenUrl:
                    return false;
                default:
                    return true;
            }
        }

        private string? ApprovalBlock(PermissionKind kind, bool teamDispatch = false) =>
            WorkspaceSwitchBlock() ?? Pomp.Features.ProjectExecutionPolicy.CheckHostPermission(_workingDirectory, kind) ?? AutomationApprovalBlock(teamDispatch);

        /// <summary>omp's tool-approval prompt: ask the gate (which may answer from its rules) and reply Approve/Deny.</summary>
        private async Task HandleApprovalAsync(ExtensionUiRequestFrame request, PermissionRequest permission, Pomp.Bridge.OmpConnection? origin)
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(CurrentEpochToken(), _disposeCts.Token))
            {
                var state = RegisterOmpRequest(request.Id, cts, origin);
                PermissionResponse response;
                try
                {
                    // The engine allows only calls produced by the active team router for
                    // read-only work. Dispatch still goes through project and user approval.
                    var teamDispatch = permission.ToolName == "task" && permission.Tasks?.Count > 0;
                    var block = ApprovalBlock(permission.Kind, teamDispatch);
                    if (block != null) response = PermissionResponse.DeniedBySystem(block);
                    // The host's computer tool confirms each action itself: a prompt for it only needs the user's consent. A provider
                    // safety check, or a prompt that may not be for the host's tool, is decided by a person like any other.
                    else if (permission.ToolName == HostControlTools.Computer && _environment is Pomp.Features.IDesktopControl &&
                             permission.Message?.Contains(OmpApprovalPrompt.ProviderSafetyChecksPrefix) != true &&
                             (!permission.RequiresUserDecision || ConfirmsDesktopItself(permission, origin)))
                        response = HasComputerConsent(origin) ? new PermissionResponse(PermissionDecision.Allow)
                            : PermissionResponse.DeniedBySystem("Screen control is not enabled for this conversation.");
                    else response = await _gate.RequestForSessionAsync(permission, cts.Token, computerEnabled: false).ConfigureAwait(false);
                    block = ApprovalBlock(permission.Kind, teamDispatch);
                    if (response.IsAllowed && block != null) response = PermissionResponse.DeniedBySystem(block);
                }
                finally
                {
                    UnregisterOmpRequest(request.Id, state);
                }

                if (state.CancelledByOmp)
                {
                    // omp withdrew the question: no answer is expected.
                    return;
                }

                if (!response.IsAllowed && response.SystemReason != null)
                {
                    _logger.Info("'" + permission.ToolName + "' was denied without an answer from the user: " + response.SystemReason);
                }
                else if (!response.IsAllowed && !string.IsNullOrWhiteSpace(response.Note))
                {
                    _logger.Info("The user denied '" + permission.ToolName + "' with the note: " + response.Note);
                }

                var value = response.IsAllowed ? OmpApprovalMapper.ApproveThisCall(request) : OmpApprovalPrompt.Deny;
                await SendFrameQuietlyAsync(OmpCommands.ExtensionUiValue(request.Id, value), origin).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Whether a messenger may answer this dialog (docs/remote-channels.md "질문에 답하기"): a plain select, confirm or input question,
        /// never one shaped like an approval. An approval select the mapper did not recognise, a computer-use confirmation or any choice
        /// that reads as a grant stays for a person in VS.
        /// </summary>
        internal static bool RemoteAnswerable(ExtensionUiRequestFrame request)
        {
            if (request.Method is not (OmpUiMethods.Select or OmpUiMethods.Confirm or OmpUiMethods.Input)) return false;
            static bool Approval(string? text) => text != null && text.TrimStart().StartsWith(OmpApprovalPrompt.TitlePrefix.TrimEnd(), StringComparison.OrdinalIgnoreCase);
            if (Approval(request.Title) || Approval(request.Message)) return false;
            return request.Options?.Any(option => option == null || option == OmpApprovalPrompt.Deny
                || option.StartsWith("Approve", StringComparison.OrdinalIgnoreCase) || option.StartsWith("Always ", StringComparison.OrdinalIgnoreCase)) != true;
        }

        /// <summary>A select/confirm/input/editor/form dialog of omp: show it in the UI and forward the answer.</summary>
        private async Task HandleDialogAsync(ExtensionUiRequestFrame request, JObject json, Pomp.Bridge.OmpConnection? origin)
        {
            if (request.Timeout is int expired && expired <= 0)
            {
                // omp times such a dialog out at once (a zero-delay timer) and forgets it without a cancel: nothing to show or answer.
                return;
            }

            var form = request.Method == OmpUiMethods.Form;
            var payload = new DialogRequestPayload
            {
                RequestId = request.Id,
                Method = request.Method,
                Title = request.Title,
                Message = request.Message,
                Options = request.Options,
                Placeholder = request.Placeholder,
                DefaultValue = json.GetString("prefill") ?? json.GetString("defaultValue"),
                Html = form ? json.GetString("html") : null,
                TimeoutMs = request.Timeout,
            };
            if (form && string.IsNullOrEmpty(payload.Html))
            {
                // Nothing the page could draw: omp must not wait for it.
                await SendFrameQuietlyAsync(OmpCommands.ExtensionUiCancelled(request.Id), origin).ConfigureAwait(false);
                return;
            }

            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(CurrentEpochToken(), _disposeCts.Token))
            {
                var timeout = request.Timeout is int ms && ms > 0 ? TimeSpan.FromMilliseconds(ms) : (TimeSpan?)null;
                if (timeout.HasValue)
                {
                    cts.CancelAfter(timeout.Value);
                }

                var state = RegisterOmpRequest(request.Id, cts, origin);
                var started = Stopwatch.StartNew();
                DialogAnswer answer;
                var timedOut = false;
                try
                {
                    answer = await _ui.RequestDialogAsync(payload, cts.Token, RemoteAnswerable(request)).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    timedOut = timeout.HasValue && started.Elapsed >= timeout.Value - TimeSpan.FromMilliseconds(50) && !state.CancelledByOmp;
                    answer = new DialogAnswer { Cancelled = true };
                }
                finally
                {
                    UnregisterOmpRequest(request.Id, state);
                }

                if (state.CancelledByOmp)
                {
                    return;
                }

                JObject reply;
                if (answer.Cancelled)
                {
                    reply = OmpCommands.ExtensionUiCancelled(request.Id, timedOut);
                }
                else if (form)
                {
                    // The page validated the values against the form; an answer without them cannot be a submission.
                    reply = answer.Data != null ? OmpCommands.ExtensionUiData(request.Id, answer.Data) : OmpCommands.ExtensionUiCancelled(request.Id);
                }
                else if (request.Method == OmpUiMethods.Confirm)
                {
                    reply = OmpCommands.ExtensionUiConfirmed(request.Id, answer.Confirmed ?? false);
                }
                else
                {
                    reply = OmpCommands.ExtensionUiValue(request.Id, answer.Value ?? string.Empty);
                }

                await SendFrameQuietlyAsync(reply, origin).ConfigureAwait(false);
            }
        }

        private OmpRequestState RegisterOmpRequest(string id, CancellationTokenSource cts, Pomp.Bridge.OmpConnection? origin)
        {
            var state = new OmpRequestState(cts, origin);
            lock (_stateLock)
            {
                _ompRequests[id] = state;
            }

            return state;
        }

        private void UnregisterOmpRequest(string id, OmpRequestState state)
        {
            lock (_stateLock)
            {
                // A restarted omp may reuse the id while this request unwinds: remove only this request's own entry.
                if (_ompRequests.TryGetValue(id, out var current) && ReferenceEquals(current, state))
                {
                    _ompRequests.Remove(id);
                }
            }
        }

        /// <summary>omp cancelled a pending dialog (<c>extension_ui_request</c> with method <c>cancel</c>): close it in the UI, send no answer.</summary>
        private void CancelOmpRequest(string? targetId, Pomp.Bridge.OmpConnection? origin)
        {
            if (string.IsNullOrEmpty(targetId))
            {
                return;
            }

            OmpRequestState? state;
            lock (_stateLock)
            {
                _ompRequests.TryGetValue(targetId!, out state);
            }

            if (state == null || (origin != null && state.Origin != null && !ReferenceEquals(origin, state.Origin)))
            {
                return;
            }

            state.CancelledByOmp = true;
            Cancel(state.Cts);
        }

        /// <summary>The user pressed Stop: dialogs omp still waits for are answered as cancelled/denied so its tool calls unwind.</summary>
        private void CancelPendingOmpRequests()
        {
            List<OmpRequestState> pending;
            lock (_stateLock)
            {
                pending = _ompRequests.Values.ToList();
            }

            foreach (var state in pending)
            {
                Cancel(state.Cts);
            }
        }

        // ---- state records -----------------------------------------------------------------------------------------------

        private sealed class TurnState
        {
            public TurnState(string promptId, string? clientMessageId)
            {
                PromptId = promptId;
                ClientMessageId = clientMessageId;
            }

            public string PromptId { get; }
            public OmpConnection? Connection { get; set; }

            public string? ClientMessageId { get; }
            public bool Submitted { get; set; }
            public bool RestoreDraft { get; set; }
            public string? Refusal { get; set; }
            public long Generation { get; set; }
            public QueuedChat? Reserved { get; set; }
            public string? SubmittedText { get; set; }
            public Dictionary<string, string>? SubmittedSteers { get; set; }
            public bool ScopedAbort { get; set; }
            public bool ReadOnly { get; set; }
            public bool Acp { get; set; }
            /// <summary>POMP sent omp an abort while this turn was open (Stop, a message's cancel, a plan's stop).</summary>
            public bool StopRequested { get; set; }
            /// <summary>Fast pre-request / watchdog local-server disconnect error captured right before the extension aborted the turn.</summary>
            public UiErrorInfo? DisconnectError { get; set; }
            public readonly Dictionary<string, JObject> BubbleEnds = new Dictionary<string, JObject>(StringComparer.Ordinal);
            public Pomp.Features.AgentRunHistory? History { get; set; }
            public string? RunId { get; set; }
            public AgentRunTargetPayload? FeedbackTarget { get; set; }
            public string? Team { get; set; }
            /// <summary>The native team this turn runs through run_team.</summary>
            public HostTeamPending? HostTeam { get; set; }
            /// <summary>The workers of run_team and delegate_task; under the state lock.</summary>
            public Dictionary<string, WorkerTask> Jobs { get; } = new Dictionary<string, WorkerTask>(StringComparer.Ordinal);
            public Dictionary<string, string>? WorkerPlans { get; set; }
            public string? WorkerPlan { get; set; }
            public SemaphoreSlim? WorkerSlots { get; set; }
            public SemaphoreSlim? WorkerAdmission { get; set; }
            public bool FinishingWorkers { get; set; }
            public CancellationTokenSource? JobsStop { get; set; }
            public Task? JobsCancellation { get; set; }
            public DesktopSlot Desktop { get; } = new DesktopSlot();
            public PendingTeamPatch? TeamPatch { get; set; }
            /// <summary>The user's last answer to an edit plan card of this turn was to change nothing.</summary>
            public bool EditDeclined { get; set; }
            public HashSet<string>? TeamMembers { get; set; }
            public OmpConnection? TeamConnection { get; set; }
            /// <summary>The messages of other conversations this turn answers (<see cref="AcceptRelay"/>): its end is reported to them.</summary>
            public List<InboundRelay> Relays { get; } = new List<InboundRelay>();
            /// <summary>The last answer text of the turn so far; kept only for a turn with <see cref="Relays"/>.</summary>
            public string? FinalText { get; set; }
            public StringBuilder? TeamReplies { get; private set; }

            public void RecordTeamReply(ChatTeamMessagePayload report)
            {
                if (Relays.Count == 0) return;
                var replies = TeamReplies ??= new StringBuilder();
                // One extra character lets FinishInboundRelay signal truncation without retaining an unbounded transcript.
                void Append(string value)
                {
                    var room = RelayTextLimit + 1 - replies.Length;
                    if (room > 0) replies.Append(value, 0, Math.Min(room, value.Length));
                }
                if (replies.Length > 0) Append("\n\n");
                // Team roles are unique; keep transient engine addresses out of the returned chat text.
                Append(report.FromRole ?? report.From);
                Append(":\n"); Append(report.Text);
            }

            /// <summary>Running since the turn was created (the turn-duration metric).</summary>
            public System.Diagnostics.Stopwatch Elapsed { get; } = System.Diagnostics.Stopwatch.StartNew();
            public HashSet<string> BenchmarkMessageIds { get; } = new HashSet<string>(StringComparer.Ordinal);
            public int BenchmarkOpenCalls { get; set; }
            public bool BenchmarkIncomplete { get; set; }
            public long OutputTokens { get; set; }
            public double GenerationDurationMs { get; set; }

            /// <summary>Set (under the state lock) once chat/turnStarted was posted; until then an end is kept in <see cref="PendingEnd"/>.</summary>
            public bool StartPosted { get; set; }

            /// <summary>An end that happened before the start was posted; the sender posts it right after the start.</summary>
            public ChatTurnEndPayload? PendingEnd { get; set; }
        }

        private sealed class AssistantMessageState
        {
            public bool SawDelta { get; set; }
            public bool SawStart { get; set; }
            public TurnState? BenchmarkOwner { get; set; }
            public long GenerationStartedAt { get; set; }
        }

        private sealed class ToolState
        {
            private readonly Stopwatch _stopwatch = Stopwatch.StartNew();

            public ToolState(string name)
            {
                Name = name;
            }

            public string Name { get; }

            public long ElapsedMilliseconds => _stopwatch.ElapsedMilliseconds;
        }

        private sealed class OmpRequestState
        {
            public OmpRequestState(CancellationTokenSource cts, Pomp.Bridge.OmpConnection? origin)
            {
                Cts = cts;
                Origin = origin;
            }

            public CancellationTokenSource Cts { get; }

            /// <summary>The omp process that asked; only its own <c>cancel</c> may withdraw the request.</summary>
            public Pomp.Bridge.OmpConnection? Origin { get; }

            public volatile bool CancelledByOmp;
        }
    }
}
