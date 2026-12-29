using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Features.RemoteChannels;
using Pomp.Internal;
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.Hosting
{
    /// <summary>The conversation host's part of a message to another agent or team (docs/architecture.md §8.3).</summary>
    internal interface IPartnerRelayHost
    {
        /// <summary>Why nothing can be delivered now (no workspace, the workspace is changing); null when it can.</summary>
        string? Refusal(PompSession source);

        /// <summary>Takes the message over and returns at once; progress and the outcome come back through <see cref="PompSession.ApplyRelayUpdate"/>.</summary>
        void Deliver(PompSession source, PartnerRelay relay);

        /// <summary>Where this source conversation's delivery stands; null when it is no longer live or belongs elsewhere.</summary>
        RelayUpdate? StatusOf(string root, string sourceSession, string relayId);

        /// <summary>Current states to re-publish when a source finishes restoring its transcript.</summary>
        IReadOnlyList<RelayUpdate> LiveFor(string root, string sourceSession);

        /// <summary>The outcomes that arrived while their conversation was not shown (each once).</summary>
        IReadOnlyList<RelayUpdate> TakeBacklog(string root, string sessionId);
    }

    /// <summary>One message on its way to another partner's conversation tab.</summary>
    internal sealed class PartnerRelay
    {
        public string Id { get; set; } = "";
        public ConversationPartnerPayload Target { get; set; } = new ConversationPartnerPayload();
        /// <summary>One conversation chosen by its id instead of the partner's current one; <see cref="Target"/> is its partner.</summary>
        public string? TargetSession { get; set; }
        /// <summary>The message as that tab gets it: no target (the tab's own partner answers), the user's text, files and editor-context choice.</summary>
        public ChatSendPayload Send { get; set; } = new ChatSendPayload();
        /// <summary>An event rule sent it: its turn must not forward again.</summary>
        public bool FromHook { get; set; }
        public string SourceSession { get; set; } = "";
        /// <summary>Page correlation at the sender, distinct from the recipient's synthetic message id.</summary>
        public string? SourceClientMessageId { get; set; }
        public string Root { get; set; } = "";
        /// <summary>The run-history entry the sending conversation made for it (a remote message: the hub's delivery id).</summary>
        public string? RunId { get; set; }
        /// <summary>A remote message (docs/remote-channels.md): its access (ask, readOnly or mode), applied when its turn starts; null for any other message.</summary>
        public string? RunAccess { get; set; }
        /// <summary>A remote message's token budget for its turn (null = none).</summary>
        public long? RunBudget { get; set; }
    }

    /// <summary>A change of a relayed message; the last one ("done", "failed", "stopped") carries the outcome.</summary>
    internal sealed class RelayUpdate
    {
        public string RelayId { get; set; } = "";
        public ConversationPartnerPayload Target { get; set; } = new ConversationPartnerPayload();
        public string Status { get; set; } = "";
        public string? Detail { get; set; }
        public string? ApprovalId { get; set; }
        /// <summary>"waiting" for a dialog: its id in the receiving conversation (host-local, never sent to the page).</summary>
        public string? DialogId { get; set; }
        public string? Text { get; set; }
        public bool Truncated { get; set; }
        public string? Error { get; set; }
        public string? RejectedClientMessageId { get; set; }
        /// <summary>The recipient's conversation, once the message reached it.</summary>
        public string? SessionId { get; set; }
        public string? RunId { get; set; }
        public bool FromHook { get; set; }
        public bool Terminal => Status == "done" || Status == "failed" || Status == "stopped";
        // Host-local ordering only; neither the revision nor this flag is part of a UI message.
        public long Revision { get; set; }
        public volatile bool Superseded;
    }

    internal sealed class RelayChangedEventArgs : EventArgs
    {
        public RelayChangedEventArgs(RelayUpdate update) { Update = update; }
        public RelayUpdate Update { get; }
    }

    // A message to another agent or team is not run by the conversation it was sent from: the host delivers it to that partner's own
    // conversation tab, where it is an ordinary message. The sending conversation shows the message with the recipient and a status, and
    // one entry with the outcome and the final answer when the work there ends. Both are kept in the engine's conversation as
    // "pomp-relay" custom messages (extensions/relay.ts), written only while the engine is idle.
    public sealed partial class PompSession
    {
        internal const string RelayCustomType = "pomp-relay";
        private const string RelayCommand = "pomp-relay";
        private const string RelayResultPrefix = "pomp-relay-result:";
        /// <summary>The relayed part of a final answer, like the other relayed texts (a member's result, an advisor's note).</summary>
        internal const int RelayTextLimit = 8000;
        private const int MaxRelayRecords = 64;
        private const int MaxRelayRecordAttempts = 3;

        /// <summary>The page's own commands (slashCommands.ts BUILTIN_COMMANDS and its aliases): typed text that starts with one is a command.</summary>
        private static readonly HashSet<string> PageCommandNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "new", "sessions", "rename", "model", "thinking", "effort", "permissions", "compact", "accounts", "login", "usage", "work",
            "agents", "computer", "agent", "team", "goal", "persistent", "ultra", "steer", "btw", "help", "pomp-compact", "stear",
        };

        /// <summary>Set by the conversation host for each of its conversations; a conversation without one cannot reach another tab.</summary>
        internal IPartnerRelayHost? RelayHost { get; set; }

        /// <summary>Set by the conversation host: an outcome taken from its backlog (workspace, sending conversation) that is not shown here any more goes back.</summary>
        internal Action<string, string, RelayUpdate>? RelayUndelivered { get; set; }

        /// <summary>A message this conversation received from another one changed (it waits, works, ended).</summary>
        internal event EventHandler<RelayChangedEventArgs>? RelayChanged;

        private enum RelayState { Admitting, Queued, Running }

        /// <summary>A message another conversation sent here, from its admission to the end of its turn.</summary>
        private sealed class InboundRelay
        {
            public InboundRelay(PartnerRelay relay)
            {
                Id = relay.Id; SourceSession = relay.SourceSession; RunId = relay.RunId; RunAccess = relay.RunAccess; RunBudget = relay.RunBudget;
                SourceClientMessageId = relay.SourceClientMessageId;
            }
            public string Id { get; }
            public string SourceSession { get; }
            public string? SourceClientMessageId { get; }
            public string? RunId { get; }
            public string? RunAccess { get; }
            public long? RunBudget { get; }
            public RelayState State { get; set; } = RelayState.Admitting;
            /// <summary>The host said "delivered" when it handed the message over.</summary>
            public string LastStatus { get; set; } = "delivered";
            public string? LastDetail { get; set; }
            public string? LastApprovalId { get; set; }
            public string? LastDialogId { get; set; }
            /// <summary>Why this conversation did not take the message.</summary>
            public string? Refusal { get; set; }
            public bool Done { get; set; }
        }

        /// <summary>A sent message or an outcome the engine's conversation does not hold yet.</summary>
        private sealed class RelayRecord
        {
            public string Session { get; set; } = "";
            public JObject Details { get; set; } = new JObject();
            public int Attempts { get; set; }
        }

        private sealed class RelayTicket
        {
            public RelayTicket(OmpConnection origin) { Origin = origin; }
            public OmpConnection Origin { get; }
            public TaskCompletionSource<JObject> Completion { get; } = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        // A snapshot read outside the session lock must not overwrite a newer publication.
        private long _inboundRelayPublication;
        private readonly Dictionary<string, InboundRelay> _inboundRelays = new Dictionary<string, InboundRelay>(StringComparer.Ordinal);
        /// <summary>The relayed turns by their prompt id, kept after the turn so a member that ends later still counts for the sender's run entry.</summary>
        private readonly Dictionary<string, InboundRelay> _relayRuns = new Dictionary<string, InboundRelay>(StringComparer.Ordinal);
        private readonly List<RelayRecord> _relayRecords = new List<RelayRecord>();
        private readonly ConcurrentDictionary<string, RelayTicket> _relayTickets = new ConcurrentDictionary<string, RelayTicket>(StringComparer.Ordinal);
        private bool _relayFlushScheduled;

        // ---- the sending conversation -------------------------------------------------------------------------------------

        /// <summary>
        /// The other agent or team <paramref name="send"/> is for, or null when this conversation takes it. This conversation's own
        /// partner as the target means this conversation: the target is taken off and the message goes the usual way.
        /// </summary>
        private ConversationPartnerPayload? RelayTarget(ChatSendPayload send)
        {
            if (send.Main == true || !string.IsNullOrWhiteSpace(send.AgentInstance)) return null;
            var team = Target(send.Team); var agent = Target(send.Agent);
            if ((team == null) == (agent == null)) return null;
            ConversationPartnerPayload partner;
            lock (_stateLock) partner = CopyPartner(_partner);
            if (team != null)
            {
                if (partner.Kind == "team" && string.Equals(partner.Id, team, StringComparison.OrdinalIgnoreCase)) { send.Team = null; return null; }
                return new ConversationPartnerPayload { Kind = "team", Id = team };
            }
            if (partner.Kind == "agent" && string.Equals(partner.Id, agent, StringComparison.Ordinal)) { send.Agent = null; return null; }
            return new ConversationPartnerPayload { Kind = "agent", Id = agent };
        }

        /// <summary>The agent or team as the roster has it; throws with the reason when a message cannot go to it.</summary>
        private ConversationPartnerPayload CheckRelayTarget(ConversationPartnerPayload target, bool readOnly = false)
        {
            if (target.Kind == "main") return target;
            if (target.Kind == "agent")
            {
                var name = target.Id ?? "";
                var role = GetAgentRoster().ListRoles().FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.Ordinal) && !r.Shadowed && string.IsNullOrEmpty(r.Error));
                if (role == null || !AgentRoster.IsValidName(name))
                    throw new InvalidOperationException(PompLanguage.Pick("에이전트 '{0}'을(를) 찾을 수 없어요.", "Agent '{0}' was not found.", name));
                if (!readOnly) RefuseInReviewOnlyWorkspace();
                return new ConversationPartnerPayload { Kind = "agent", Id = role.Name };
            }

            var team = ResolveTeam(target.Id ?? "");
            // A read-only request changes nothing: its members need neither a work tree nor a workspace that may be edited.
            if (readOnly) return new ConversationPartnerPayload { Kind = "team", Id = team.Id };
            if (team.Isolation)
            {
                // Isolated members work in Git work trees (docs/architecture.md §8.11).
                string root; lock (_stateLock) root = _workingDirectory;
                if (FindGitRoot(root) == null)
                    throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 Git 저장소가 아니에요.", "The workspace is not a Git repository."));
            }
            RefuseInReviewOnlyWorkspace();
            return new ConversationPartnerPayload { Kind = "team", Id = team.Id };
        }

        /// <summary>
        /// A command is run by the conversation it is typed in: text whose first word is a command this conversation knows (the engine's,
        /// an extension's, a skill, POMP's own or the page's) is not sent to another partner. Any other text goes as it is.
        /// </summary>
        private void RefuseRelayCommand(string text, string? expectedCommand = null)
        {
            var match = SlashToken.Match(text);
            if (!match.Success) return;
            var name = match.Groups[2].Value;
            int colon = name.IndexOf(':');
            var prefix = colon < 0 ? name : name.Substring(0, colon);
            var known = expectedCommand != null || name.StartsWith("skill:", StringComparison.Ordinal) || SlashPolicy.Workspace.Contains(prefix) || SlashPolicy.Unavailable.Contains(name) || PompCommandNames.ContainsKey(name) || PompCommandNames.Values.Contains(name, StringComparer.Ordinal) || PageCommandNames.Contains(name);
            if (!known)
            {
                JArray rows;
                lock (_stateLock) rows = _availableCommands;
                known = rows.OfType<JObject>().Any(row => { var listed = row.GetString("name"); return listed == name || listed == "skill:" + name || IsBuiltinName(row, prefix); });
            }
            if (known)
                throw new InvalidOperationException(PompLanguage.Pick("명령은 다른 대화 상대에게 보낼 수 없어요. 그 상대의 탭에서 실행해 주세요.", "A command cannot be sent to another conversation partner. Run it in that partner's tab."));
        }

        private string RelayTargetTitle(ConversationPartnerPayload target)
        {
            if (target.Kind == "main") return PompLanguage.Pick("에이전트", "Agent");
            var roster = GetAgentRoster();
            var title = target.Kind == "team"
                ? roster.ListTeams().FirstOrDefault(t => t.Id == target.Id && !t.Shadowed)?.Title
                : roster.ListRoles().FirstOrDefault(r => r.Name == target.Id && !r.Shadowed)?.Title;
            return string.IsNullOrWhiteSpace(title) ? target.Id ?? "" : title!;
        }

        /// <summary>
        /// Hands a message for another agent or team to the host. This conversation starts no turn, queues nothing and its engine gets
        /// nothing: the transcript shows the message with its recipient, and later the outcome. False (with the reason told to the page,
        /// which keeps the draft) when it cannot be sent. <paramref name="targetSession"/> names one conversation of that partner;
        /// <paramref name="refused"/> gets the reason instead of the page. <paramref name="currentLocked"/>: whoever asked may still send.
        /// </summary>
        private bool RelayOut(ChatSendPayload send, ConversationPartnerPayload target, string? queuedItemId, string? targetSession = null, Action<string>? refused = null, Func<bool>? currentLocked = null)
        {
            void Refuse(string reason)
            {
                if (refused != null) { refused(reason); return; }
                if (queuedItemId != null) PauseChatQueue(reason);
                _ui.Post(UiMessageTypes.Error, new UiErrorInfo { Code = "queue_rejected", ClientMessageId = send.ClientMessageId, Message = reason, Retryable = false }, UiDelivery.State);
            }

            string session, root; IPartnerRelayHost host;
            var relayId = "relay-" + Guid.NewGuid().ToString("N");
            var text = send.Text ?? "";
            var attachments = (send.Attachments ?? new List<ChatAttachment>()).Where(a => !string.IsNullOrWhiteSpace(a?.Path)).Select(a => a.Path).ToList();
            JObject record;
            try
            {
                ValidateQueuedSend(send);
                RefuseRelayCommand(text, send.ExpectedCommand);
                target = CheckRelayTarget(target, send.ReadOnly);
                if (WorkspaceSwitchBlock() is string block) throw new InvalidOperationException(block);
                host = RelayHost ?? throw new InvalidOperationException(PompLanguage.Pick("이 연결에서는 다른 대화 상대의 탭으로 보낼 수 없어요.", "This connection cannot send to another partner's tab."));
                if (host.Refusal(this) is string refusal) throw new InvalidOperationException(refusal);
                lock (_stateLock)
                {
                    session = _info.SessionId ?? ""; root = _workingDirectory;
                    if (session.Length == 0 || _sessionSwitchUncertain)
                        throw new InvalidOperationException(PompLanguage.Pick("활성 대화가 확인되지 않았어요.", "The active conversation is not confirmed."));
                }
                record = new JObject
                {
                    ["kind"] = "sent", ["relayId"] = relayId, ["target"] = new JObject { ["kind"] = target.Kind, ["id"] = target.Id },
                    ["text"] = text,
                    ["attachments"] = attachments.Count == 0 ? null : new JArray(attachments),
                    ["requestFiles"] = PromptDisplay.RequestFilesJson(send.RequestFiles),
                    ["readOnly"] = send.ReadOnly,
                    ["hasEditorContext"] = send.CapturedEditorContext != null,
                    ["at"] = DateTimeOffset.UtcNow.ToString("O"),
                };
                if (Pomp.Transport.NdjsonWriter.Encode(RelayRecordCommand(session, record, new string('0', 32))).Length > MaxPromptFrameBytes)
                    throw new InvalidOperationException(PompLanguage.Pick("요청 범위가 너무 커서 전달 기록에 저장할 수 없어요.", "The request scope is too large to preserve in relay history."));
            }
            catch (Exception ex) { Refuse(ex.Message); return false; }

            // A relay record is larger than a plain prompt. Keep the item until both budgets and the recipient pass.
            if (queuedItemId != null)
            {
                lock (_stateLock)
                {
                    if (_queuePaused || session != _queueSession || _chatQueue.RemoveAll(item => item.Id == queuedItemId) == 0) return false;
                }
                PublishChatQueue();
            }
            // The admission: from here on the message is sent, and a stop of this conversation comes too late.
            if (!_ui.Post(UiMessageTypes.ChatRelaySent, new ChatRelaySentPayload
            {
                RelayId = relayId, ClientMessageId = string.IsNullOrEmpty(send.ClientMessageId) ? null : send.ClientMessageId, Text = text,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Attachments = attachments.Count == 0 ? null : attachments.Select(path => new ChatAttachment { Path = path }).ToList(),
                RequestFiles = PromptDisplay.CopyRequestFiles(send.RequestFiles),
                Target = CopyPartner(target), Status = "sending", ReadOnly = send.ReadOnly,
                HasEditorContext = send.CapturedEditorContext != null,
            }, UiDelivery.Transcript, () => { lock (_stateLock) return _info.SessionId == session && !_sessionSwitchUncertain && currentLocked?.Invoke() != false; }))
            {
                Refuse(PompLanguage.Pick("대화 또는 연결이 바뀌어 메시지를 보내지 않았어요.", "The conversation or connection changed; the message was not sent."));
                return false;
            }
            var fromHook = send.ClientMessageId?.StartsWith(HookMessagePrefix, StringComparison.Ordinal) == true;
            // One run-history entry per relayed message, made here: its status follows the delivery, and a rerun sends it again.
            string? runId = null;
            try
            {
                runId = RunHistory()?.Begin(session, new AgentRunTargetPayload { Kind = target.Kind, Id = target.Id ?? "", Title = RelayTargetTitle(target) },
                    text, relayId, send.RequestFiles, send.Attachments, send.ReadOnly, send.CapturedEditorContext);
                if (runId != null) PublishRunHistory();
            }
            catch (Exception ex) { _logger.Warn("Run history could not be started: " + ex.Message); }

            NoteAcpRelay(session, record);
            AddRelayRecord(session, record);
            host.Deliver(this, new PartnerRelay
            {
                Id = relayId, Target = CopyPartner(target), TargetSession = targetSession, FromHook = fromHook, SourceSession = session, Root = root, RunId = runId,
                SourceClientMessageId = send.ClientMessageId,
                Send = new ChatSendPayload
                {
                    ClientMessageId = (fromHook ? HookMessagePrefix : "") + relayId, Text = send.Text ?? "", IncludeEditorContext = send.IncludeEditorContext,
                    CapturedEditorContext = send.CapturedEditorContext, ReadOnly = send.ReadOnly,
                    Attachments = attachments.Count == 0 ? null : attachments.Select(path => new ChatAttachment { Path = path }).ToList(),
                    RequestFiles = PromptDisplay.CopyRequestFiles(send.RequestFiles),
                },
            });
            return true;
        }

        /// <summary>The conversation is restored and shown as it is: a relay entry posted now stays in its transcript.</summary>
        private bool RelayReadyLocked(string session) =>
            _info.SessionId == session && !_sessionSwitchUncertain && _recoveryStatus == "ready" && _managedInitialTranscriptReady;

        /// <summary>
        /// The host's news about a message this conversation sent. False when this is not that conversation now (or it is still being
        /// restored): the host keeps an outcome until the conversation is shown again.
        /// </summary>
        internal bool ApplyRelayUpdate(string sourceSession, RelayUpdate update) => PostRelayUpdate(sourceSession, update);

        /// <summary>
        /// Shows a relayed message's state or outcome while <paramref name="sourceSession"/> is this conversation: ready, or with
        /// <paramref name="restoring"/> being restored right now. False when it is not (any more): the outcome is still to be delivered.
        /// </summary>
        private bool PostRelayUpdate(string sourceSession, RelayUpdate update, bool restoring = false)
        {
            bool Current() { lock (_stateLock) return restoring ? _info.SessionId == sourceSession : RelayReadyLocked(sourceSession); }
            if (!Current()) return false;
            if (!update.Terminal)
            {
                if (update.RunId != null && !string.IsNullOrEmpty(update.SessionId))
                {
                    try { if (RunHistory()?.SetTargetSession(update.RunId, update.SessionId) == true) PublishRunHistory(); }
                    catch (Exception ex) { _logger.Warn("Run history could not be saved: " + ex.Message); }
                }
                _ui.Post(UiMessageTypes.ChatRelayStatus, new ChatRelayStatusPayload { RelayId = update.RelayId, Status = update.Status,
                    Detail = update.Detail, SessionId = update.SessionId, ApprovalId = update.ApprovalId }, UiDelivery.Transcript, () => !update.Superseded && Current());
                return true;
            }

            var text = string.IsNullOrWhiteSpace(update.Text) ? null : update.Text;
            var record = new JObject
            {
                ["kind"] = "result", ["relayId"] = update.RelayId, ["target"] = new JObject { ["kind"] = update.Target.Kind, ["id"] = update.Target.Id },
                ["status"] = update.Status, ["text"] = text, ["truncated"] = update.Truncated ? true : (bool?)null,
                ["error"] = update.Error ?? update.Detail, ["sessionId"] = update.SessionId, ["at"] = DateTimeOffset.UtcNow.ToString("O"),
            };
            // The note first: it is kept once, however often the outcome is delivered.
            if (!NoteAcpRelay(sourceSession, record) || !_ui.Post(UiMessageTypes.ChatRelayResult, new ChatRelayResultPayload
            {
                RelayId = update.RelayId, Target = CopyPartner(update.Target), Status = update.Status, Text = text,
                Truncated = update.Truncated ? true : (bool?)null, Error = update.Error ?? update.Detail, SessionId = update.SessionId,
                RejectedClientMessageId = update.RejectedClientMessageId,
            }, UiDelivery.Transcript, Current)) return false;
            AddRelayRecord(sourceSession, record);
            if (update.RunId != null)
            {
                try { RunHistory()?.End(update.RunId, update.Status == "done" ? "completed" : update.Status == "stopped" ? "aborted" : "error", update.SessionId); PublishRunHistory(); }
                catch (Exception ex) { _logger.Warn("Run history could not be saved: " + ex.Message); }
            }
            // The run ended in another tab, but the event rules of the conversation that asked for it see its end, as they did when the
            // run was this conversation's own. A message that never reached the other tab ran nothing.
            if (update.Target.Kind != "main" && (update.Status == "done" || update.SessionId != null))
            {
                var done = update.Status == "done"; var team = update.Target.Kind == "team";
                // It reads the current conversation: hold it for the check.
                lock (_stateLock)
                    if (Current())
                        RaiseHookEvent(team ? (done ? "team.completed" : "team.failed") : (done ? "agent.completed" : "agent.failed"), team ? "team" : "agent", update.Target.Id ?? "",
                            text ?? (team ? "Team run " : "Agent run ") + (done ? "completed" : update.Status == "stopped" ? "aborted" : "error") + ".", update.RelayId + ":" + update.Status, update.FromHook);
            }
            return true;
        }

        /// <summary>Shows the outcomes the host kept for <paramref name="session"/>; those it cannot show any more go back.</summary>
        private void DeliverBacklog(IPartnerRelayHost host, string root, string session, bool restoring)
        {
            foreach (var update in host.TakeBacklog(root, session))
                if (!PostRelayUpdate(session, update, restoring)) RelayUndelivered?.Invoke(root, session, update);
        }

        /// <summary>Shows the outcomes that arrived while this conversation was not shown.</summary>
        internal void PullRelayBacklog()
        {
            string session, root; var host = RelayHost;
            if (host == null) return;
            lock (_stateLock)
            {
                session = _info.SessionId ?? ""; root = _workingDirectory;
                if (session.Length == 0 || !RelayReadyLocked(session)) return;
            }
            DeliverBacklog(host, root, session, restoring: false);
        }

        private void PublishRestoredRelayStates()
        {
            var host = RelayHost;
            if (host == null) return;
            string? session; string root;
            lock (_stateLock)
            {
                session = _info.SessionId; root = _workingDirectory;
                if (session == null || !RelayReadyLocked(session)) return;
            }
            foreach (var update in host.LiveFor(root, session)) ApplyRelayUpdate(session, update);
            PullRelayBacklog();
        }

        // ---- kept in the engine's conversation ----------------------------------------------------------------------------

        private void AddRelayRecord(string session, JObject details)
        {
            if (IsAcp) return; // No engine keeps this conversation: the note is its record (NoteAcpRelay).
            lock (_stateLock)
            {
                _relayRecords.Add(new RelayRecord { Session = session, Details = details });
                if (_relayRecords.Count > MaxRelayRecords)
                {
                    _relayRecords.RemoveAt(0);
                    _logger.Warn("A relayed message's record was dropped before the engine could keep it.");
                }
            }
            ScheduleRelayFlush();
        }

        private bool RelayCommandAvailableLocked() => _availableCommands.OfType<JObject>().Any(row => row.GetString("name") == RelayCommand);

        /// <summary>The engine can take a record now without it reaching a running agent: connected, restored and idle.</summary>
        private bool RelayFlushReadyLocked() =>
            !ChatRunBusyLocked() && _bridge.State == BridgeState.Running && !_sessionSwitchUncertain && _recoveryStatus == "ready"
            && _epochConnection != null && RelayCommandAvailableLocked();

        /// <summary>Writes the waiting records once the engine is idle; a no-op while it works (the end of the run comes back here).</summary>
        private void ScheduleRelayFlush()
        {
            lock (_stateLock)
            {
                if (_relayFlushScheduled || _relayRecords.Count == 0 || !RelayFlushReadyLocked() || !_relayRecords.Any(record => record.Session == _info.SessionId)) return;
                _relayFlushScheduled = true;
            }
            _commands.Enqueue(async () =>
            {
                lock (_stateLock) _relayFlushScheduled = false;
                await FlushRelayRecordsAsync(null, _disposeCts.Token).ConfigureAwait(false);
            });
        }

        /// <summary>
        /// Gives the current conversation's waiting records to the engine, oldest first. On the command queue (no prompt can go out in
        /// between); <paramref name="beforePrompt"/> is the connection of a prompt about to be sent, so the records come before it.
        /// Never throws: a record that cannot be written now stays for the next idle moment.
        /// </summary>
        private async Task FlushRelayRecordsAsync(OmpConnection? beforePrompt, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    RelayRecord? record; OmpConnection? origin; string? session;
                    lock (_stateLock)
                    {
                        session = _info.SessionId; origin = _epochConnection;
                        if (beforePrompt != null ? !ReferenceEquals(origin, beforePrompt) || !RelayCommandAvailableLocked() : !RelayFlushReadyLocked()) return;
                        record = _relayRecords.FirstOrDefault(item => item.Session == session);
                    }
                    if (record == null || origin == null || session == null) return;
                    var outcome = await SendRelayRecordAsync(origin, session, record, token).ConfigureAwait(false);
                    lock (_stateLock)
                    {
                        if (outcome == "ok" || (outcome != "busy" && ++record.Attempts >= MaxRelayRecordAttempts)) _relayRecords.Remove(record);
                    }
                    if (outcome != "ok") return;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.Warn("A relayed message's record was not kept: " + ex.Message); }
        }

        /// <summary>
        /// The conversation closes: ends an Antigravity reply that still runs and gives omp the records it does not hold yet, while omp can
        /// still take them. Waits at most <paramref name="limit"/>. True when omp was given some: it needs its regular end to keep them.
        /// </summary>
        private bool FlushRelayRecordsForClose(TimeSpan limit)
        {
            OmpConnection? connection;
            lock (_stateLock)
            {
                connection = _epochConnection;
                if (connection == null || connection.IsClosed || _acpBoundSession == null && !AcpTurnOpenLocked() && !RelayRecordWaitingLocked()) return false;
            }
            var given = false;
            // Not disposed: queued work that outlasts the wait still uses its token.
            var deadline = new CancellationTokenSource(limit);
            var token = deadline.Token;
            // The end of the reply queues follow-up work: from inside the queue, the records go out before it.
            var flush = _commands.Enqueue(async () =>
            {
                if (token.IsCancellationRequested) return;
                ReleaseAcpSelection();
                // A reply that was just ending by itself is recorded by its own run, right before its turn closes.
                while (true)
                {
                    lock (_stateLock) if (!AcpTurnOpenLocked()) break;
                    await Task.Delay(10, token).ConfigureAwait(false);
                }
                lock (_stateLock) if (!RelayRecordWaitingLocked()) return;
                Volatile.Write(ref given, true);
                await FlushRelayRecordsAsync(connection, token).ConfigureAwait(false);
            });
            if (!AsyncUtil.WaitForAsync(flush, limit).GetAwaiter().GetResult())
                _logger.Warn("Closing the conversation before omp kept its last messages.");
            Cancel(deadline);
            return Volatile.Read(ref given);
        }

        private bool AcpTurnOpenLocked() => _turns.Values.Any(turn => turn.Acp);

        private bool RelayRecordWaitingLocked() => _relayRecords.Any(record => record.Session == _info.SessionId);

        /// <summary>While the conversation closes, omp is heard only about the records it was given.</summary>
        private void OnClosingFrame(object? sender, OmpFrameEventArgs e)
        {
            if (e.Frame.Type == OmpFrameTypes.ExtensionUiRequest && e.Frame.Json.GetString("method") == OmpUiMethods.Notify)
                HandleRelayNotification(e.Frame.Json.GetString("message"), _bridge.OriginOf(e.Frame));
        }

        private static JObject RelayRecordCommand(string session, JObject details, string request)
        {
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(new JObject { ["sessionId"] = session, ["record"] = details }.ToString(Formatting.None)));
            return OmpCommands.Prompt("/" + RelayCommand + " " + encoded + " --request " + request);
        }

        /// <summary>"ok", "busy" (the engine works: later) or the reason it was not written.</summary>
        private async Task<string> SendRelayRecordAsync(OmpConnection origin, string session, RelayRecord record, CancellationToken token)
        {
            var request = Guid.NewGuid().ToString("N");
            var prompt = RelayRecordCommand(session, record.Details, request);
            if (Pomp.Transport.NdjsonWriter.Encode(prompt).Length > MaxPromptFrameBytes) return "too-large";
            var ticket = new RelayTicket(origin);
            _relayTickets[request] = ticket;
            try
            {
                // An extension command runs at once and starts no turn; it refuses while the agent works.
                var response = await origin.SendCommandAsync(prompt, TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
                if (!response.Success) return "refused";
                if (!await AsyncUtil.WaitForAsync(ticket.Completion.Task, TimeSpan.FromSeconds(5)).WithCancellation(token).ConfigureAwait(false)) return "no-answer";
                var result = await ticket.Completion.Task.ConfigureAwait(false);
                return (bool?)result["ok"] == true ? "ok" : (string?)result["error"] == "busy" ? "busy" : "refused";
            }
            catch (TimeoutException) { return "no-answer"; }
            finally { _relayTickets.TryRemove(request, out _); }
        }

        private bool HandleRelayNotification(string? message, OmpConnection? origin)
        {
            if (message == null || !message.StartsWith(RelayResultPrefix, StringComparison.Ordinal)) return false;
            // Malformed and late answers are consumed too: none belongs in the transcript.
            if (message.Length > 4000) return true;
            try
            {
                var result = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(message.Substring(RelayResultPrefix.Length))));
                var request = result["request"]?.Type == JTokenType.String ? (string?)result["request"] : null;
                if (request != null && _relayTickets.TryGetValue(request, out var ticket) && ReferenceEquals(ticket.Origin, origin)) ticket.Completion.TrySetResult(result);
            }
            catch (Exception ex) when (ex is FormatException || ex is JsonException || ex is InvalidCastException)
            { _logger.Debug("Ignored a malformed relay record answer."); }
            return true;
        }

        private static ConversationPartnerPayload? RelayRecordTarget(JObject details)
        {
            var target = details["target"] as JObject;
            var kind = target.GetString("kind"); var id = target.GetString("id");
            if (kind == "main" && target?["id"]?.Type is null or JTokenType.Null) return new ConversationPartnerPayload();
            return (kind == "agent" || kind == "team") && !string.IsNullOrEmpty(id) && id!.Length <= 128 && !id.Any(char.IsControl)
                ? new ConversationPartnerPayload { Kind = kind!, Id = id } : null;
        }

        private static string? RelayRecordId(JObject? details)
        {
            var id = details.GetString("relayId");
            return string.IsNullOrEmpty(id) || id!.Length > 128 || id.Any(char.IsControl) ? null : id;
        }

        /// <summary>The bubble of a kept "sent" record; null when the record is not one.</summary>
        private static ChatRelaySentPayload? RelaySentFromRecord(JObject? details)
        {
            var id = RelayRecordId(details);
            if (id == null || details.GetString("kind") != "sent" || RelayRecordTarget(details!) is not ConversationPartnerPayload target) return null;
            var text = details.GetString("text") ?? "";
            // A stale path still describes the original request. A malformed record must not break the rest of the transcript.
            List<ChatAttachment>? requestFiles;
            try { requestFiles = PromptDisplay.RequestFilesArgument(details!["requestFiles"], requireExisting: false); }
            catch (InvalidOperationException) { return null; }
            var files = (details!["attachments"] as JArray)?.Where(item => item.Type == JTokenType.String).Select(item => (string)item!)
                .Where(path => path.Length > 0 && path.Length <= 4096 && !path.Any(char.IsControl)).Select(path => new ChatAttachment { Path = path }).ToList();
            return new ChatRelaySentPayload
            {
                RelayId = id, Text = text, Target = target,
                Timestamp = DateTimeOffset.TryParse((string?)details!["at"], out var at) ? at.ToUnixTimeMilliseconds() : (long?)null,
                Attachments = files == null || files.Count == 0 ? null : files, Status = "unknown",
                RequestFiles = requestFiles, ReadOnly = details.GetBool("readOnly") == true,
                HasEditorContext = details.GetBool("hasEditorContext") == true,
            };
        }


        /// <summary>The outcome entry of a kept "result" record; null when the record is not one.</summary>
        private static ChatRelayResultPayload? RelayResultFromRecord(JObject? details)
        {
            var id = RelayRecordId(details);
            var status = details.GetString("status");
            if (id == null || details.GetString("kind") != "result" || RelayRecordTarget(details!) is not ConversationPartnerPayload target
                || (status != "done" && status != "failed" && status != "stopped")) return null;
            var text = details.GetString("text"); var error = details.GetString("error"); var session = details.GetString("sessionId");
            return new ChatRelayResultPayload
            {
                RelayId = id, Target = target, Status = status!,
                Text = string.IsNullOrWhiteSpace(text) ? null : text!.Length > RelayTextLimit ? text.Substring(0, RelayTextLimit) : text,
                Truncated = details!["truncated"]?.Type == JTokenType.Boolean && (bool)details["truncated"]! ? true : (bool?)null,
                Error = string.IsNullOrWhiteSpace(error) ? null : TextUtil.Truncate(error!, 2000),
                SessionId = string.IsNullOrEmpty(session) || session!.Length > 256 || session.Any(char.IsControl) ? null : session,
            };
        }

        /// <summary>
        /// After a restored transcript: the records the engine does not hold yet (so they were not restored) are shown at the end, a sent
        /// message that is still on its way gets its present state, and the outcomes that arrived meanwhile follow.
        /// </summary>
        private void PostUnsavedRelayRecords(string root, string session, ISet<string> restoredSent, ISet<string> restoredResults)
        {
            List<JObject> waiting;
            lock (_stateLock) waiting = _relayRecords.Where(record => record.Session == session).Select(record => record.Details).ToList();
            var results = new HashSet<string>(waiting.Select(RelayResultFromRecord).OfType<ChatRelayResultPayload>().Select(result => result.RelayId), StringComparer.Ordinal);
            foreach (var details in waiting)
            {
                if (RelaySentFromRecord(details) is ChatRelaySentPayload sent && !restoredSent.Contains(sent.RelayId))
                {
                    if (!results.Contains(sent.RelayId)) ApplyLiveRelayState(root, session, sent);
                    _ui.Post(UiMessageTypes.ChatRelaySent, sent);
                }
                else if (RelayResultFromRecord(details) is ChatRelayResultPayload result && !restoredResults.Contains(result.RelayId))
                    _ui.Post(UiMessageTypes.ChatRelayResult, result);
            }
        }

        /// <summary>A restored sent message without a kept outcome: what the host knows of it now, else "unknown".</summary>
        private void ApplyLiveRelayState(string root, string? session, ChatRelaySentPayload sent)
        {
            var live = session == null ? null : RelayHost?.StatusOf(root, session, sent.RelayId);
            if (live == null || live.Target.Kind != sent.Target.Kind || live.Target.Id != sent.Target.Id) return;
            sent.Status = live.Status; sent.Detail = live.Detail; sent.SessionId = live.SessionId; sent.ApprovalId = live.ApprovalId;
        }

        // ---- the receiving conversation -----------------------------------------------------------------------------------

        internal CancellationToken RelayApprovalPage => _ui.PageEpoch;

        private bool RelayConnectedLocked() => IsAcp ? ChatBridgeState == BridgeState.Running : _epochConnection != null && !_epochConnection.IsClosed;

        internal bool CanRequestRelayApproval(string source, string root)
        {
            lock (_stateLock) return _info.SessionId == source && !_sessionSwitchUncertain && _recoveryStatus == "ready" &&
                !_epoch.IsCancellationRequested && RelayConnectedLocked() && _workingDirectory == root && WorkspaceSwitchBlock() == null;
        }

        internal string? HandleRelayApproval(PartnerRelay relay, RelayUpdate update, JObject args, CancellationToken workspace, CancellationToken page, out JObject? permission) =>
            _ui.HandleRelayApproval(update.ApprovalId!, turn => RelayOwnsTurn(relay, update, workspace, page, turn), args, out permission);

        /// <summary>
        /// The dialog a relayed message's turn waits for (<see cref="RelayUpdate.DialogId"/>): with no <paramref name="answer"/> its request
        /// (<c>dialog/request</c> payload) in <paramref name="dialog"/>, else answers it as the page would. Null when done,
        /// <see cref="UiHub.RelayDialogInVs"/> when only a person in VS may answer it (an approval-shaped dialog, or any dialog of a read-only
        /// remote message: none can grant or confirm an action there), else "stale".
        /// </summary>
        internal string? HandleRelayDialog(PartnerRelay relay, RelayUpdate update, CancellationToken workspace, DialogAnswer? answer, out JObject? dialog)
        {
            dialog = null;
            if (relay.RunAccess is not (RemoteAccess.Ask or RemoteAccess.Mode)) return UiHub.RelayDialogInVs;
            return _ui.HandleRelayDialog(update.DialogId!, turn => RelayOwnsTurn(relay, update, workspace, CancellationToken.None, turn), answer, out dialog);
        }

        /// <summary>Whether <paramref name="turn"/> is the running turn of the relayed message <paramref name="update"/> is the latest state of.</summary>
        private bool RelayOwnsTurn(PartnerRelay relay, RelayUpdate update, CancellationToken workspace, CancellationToken page, string turn)
        {
            lock (_stateLock) return !update.Superseded && !workspace.IsCancellationRequested && !page.IsCancellationRequested && !_epoch.IsCancellationRequested &&
                RelayConnectedLocked() && WorkspaceSwitchBlock() == null && _lastChatStop == null &&
                _info.SessionId == update.SessionId && !_sessionSwitchUncertain && _recoveryStatus == "ready" && _workingDirectory == relay.Root &&
                _inboundRelays.TryGetValue(relay.Id, out var inbound) && !inbound.Done && inbound.State == RelayState.Running &&
                _turns.TryGetValue(turn, out var owner) && ReferenceEquals(owner.Connection, _epochConnection) && owner.Relays.Contains(inbound);
        }

        internal void PostRelayApprovalReply(string? selectedId, JObject reply, CancellationToken page)
        {
            lock (_stateLock) if (_info.SessionId != selectedId) return;
            _ui.PostTransientReplyAsync(new UiMessage(UiMessageTypes.ChatRelayApprovalReply, reply), page).Forget(_logger, "relay approval reply");
        }

        /// <summary>
        /// A message another conversation sent to this one's partner: taken like a message typed here (this tab's partner, editor
        /// context, files, its queue while it is busy). Its states and its end are reported through <see cref="RelayChanged"/>.
        /// </summary>
        internal void AcceptRelay(PartnerRelay relay)
        {
            var inbound = new InboundRelay(relay);
            string session;
            lock (_stateLock)
            {
                if (relay.Target.Kind != _partner.Kind || relay.Target.Id != _partner.Id) throw StaleBubble();
                session = _info.SessionId ?? throw StaleBubble();
                // It may have become a branch of the named conversation since the host found it.
                if (relay.TargetSession != null && (relay.TargetSession != session || _sessionSwitchUncertain)) throw StaleBubble();
                _inboundRelays[relay.Id] = inbound;
            }
            _goalRunner?.Stop(PompLanguage.Pick("채팅을 직접 입력해서 목표 실행을 중지했어요.", "Goal execution stopped by manual chat input."));
            QueueChatInput(relay.Send, steer: false, inbound, selectedSession: session);
        }

        /// <summary>After the message went through admission: one that was neither queued nor started was not taken.</summary>
        private void SettleRelayAdmission(InboundRelay relay)
        {
            bool refused;
            lock (_stateLock) refused = !relay.Done && relay.State == RelayState.Admitting;
            if (refused)
                FinishInboundRelay(relay, "failed", relay.Refusal ?? PompLanguage.Pick("받는 대화가 메시지를 받지 못했어요.", "That conversation did not take the message."), null);
            else PublishInboundRelays();
        }

        private void FinishInboundRelay(InboundRelay relay, string status, string? error, string? text)
        {
            string? session;
            lock (_stateLock)
            {
                if (relay.Done) return;
                relay.Done = true; _inboundRelays.Remove(relay.Id); session = _info.SessionId;
                EndRelayRunLocked(relay.Id);
            }
            var truncated = text != null && text.Length > RelayTextLimit;
            RelayChanged?.Invoke(this, new RelayChangedEventArgs(new RelayUpdate
            {
                RelayId = relay.Id, Status = status, Error = status == "done" ? null : error, SessionId = session,
                RejectedClientMessageId = status == "failed" && (relay.State == RelayState.Admitting || relay.Refusal != null)
                    ? relay.SourceClientMessageId : null,
                Text = string.IsNullOrWhiteSpace(text) ? null : truncated ? text!.Substring(0, RelayTextLimit) : text, Truncated = truncated,
            }));
        }

        /// <summary>
        /// Tells the senders where their messages stand here, when that changed: waiting in this tab's queue ("delivered"), held there
        /// ("waiting": the queue is paused), running ("working"), or its own turn blocked by a permission ("approval") or other dialog
        /// ("waiting"). A message that left the queue without starting (removed, cleared) ends as "stopped".
        /// </summary>
        private void PublishInboundRelays()
        {
            long revision;
            lock (_stateLock)
            {
                if (_inboundRelays.Count == 0) return;
                revision = ++_inboundRelayPublication;
            }
            List<RelayUpdate>? changes = null; List<InboundRelay>? gone = null;
            // Read before the state lock: the hub's lock is never taken inside it.
            var pending = _ui.PendingForRelay();
            lock (_stateLock)
            {
                if (revision != _inboundRelayPublication) return;
                foreach (var relay in _inboundRelays.Values)
                {
                    if (relay.Done || relay.State == RelayState.Admitting) continue;
                    string status; string? detail = null, approvalId = null, dialogId = null;
                    if (relay.State == RelayState.Running)
                    {
                        if (pending.Turn == null || !_turns.TryGetValue(pending.Turn, out var owner) || !owner.Relays.Contains(relay)) continue;
                        approvalId = pending.ApprovalId;
                        status = approvalId != null ? "approval" : pending.Dialog ? "waiting" : "working";
                        if (approvalId == null) dialogId = pending.DialogId;
                        if (approvalId != null) detail = pending.Tool;
                    }
                    else if (!_chatQueue.Any(item => ReferenceEquals(item.Relay, relay))) { (gone ??= new List<InboundRelay>()).Add(relay); continue; }
                    else
                    {
                        var held = _queuePaused || _queueSession != _info.SessionId;
                        status = held ? "waiting" : "delivered";
                        if (held) detail = PompLanguage.Pick("받는 탭의 대기열이 멈춰 있어요.", "That tab's queue is paused.");
                    }
                    if (relay.LastStatus == status && relay.LastDetail == detail && relay.LastApprovalId == approvalId && relay.LastDialogId == dialogId) continue;
                    relay.LastStatus = status; relay.LastDetail = detail; relay.LastApprovalId = approvalId; relay.LastDialogId = dialogId;
                    (changes ??= new List<RelayUpdate>()).Add(new RelayUpdate { RelayId = relay.Id, Revision = revision, Status = status,
                        Detail = detail, SessionId = _info.SessionId, ApprovalId = approvalId, DialogId = dialogId });
                }
            }
            if (gone != null)
                foreach (var relay in gone)
                    FinishInboundRelay(relay, "stopped", PompLanguage.Pick("받는 탭의 대기열에서 지워졌어요.", "It was removed from that tab's queue."), null);
            if (changes != null)
                foreach (var change in changes) RelayChanged?.Invoke(this, new RelayChangedEventArgs(change));
        }

        /// <summary>An approval or question was raised or answered: the tab strip and the senders of relayed messages hear that this conversation waits.</summary>
        private void OnPendingRequestsChanged(object? sender, EventArgs e)
        {
            if (Volatile.Read(ref _disposed) == 1) return;
            NotifyConversationChanged();
            PublishInboundRelays();
        }
    }
}
