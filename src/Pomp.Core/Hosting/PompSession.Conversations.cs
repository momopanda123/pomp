using System;
using System.Collections.Generic;
using System.IO;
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
        private ConversationTabStore _tabs = null!;
        // The current conversation's partner (docs/architecture.md §8.8): main for a POMP conversation, else the agent or team whose own conversation it is.
        private ConversationPartnerPayload _partner = new ConversationPartnerPayload();
        private string? _partnerSession, _partnerMessage;
        // The partner a conversation/tab "open" is starting a conversation for: the next conversation the engine reports becomes that partner's.
        private ConversationPartnerPayload? _newConversationPartner;
        private readonly Dictionary<string, Dictionary<string, string>> _teamInstances = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        private readonly HashSet<string> _unavailableTeams = new HashSet<string>(StringComparer.Ordinal);
        private OmpConnection? _teamInstancesConnection;
        private AgentRunHistory? _runHistory;
        private string _runHistoryRoot = "";
        private readonly List<QueuedChat> _chatQueue = new List<QueuedChat>();
        private string? _queueSession, _queueReason;
        private bool _queuePaused, _queueDispatchScheduled;
        // A completed prompt can leave async/admitted work behind. Only engine settlement releases ordinary sends.
        private bool _chatEngineSettled = true;
        private bool ChatRunBusyLocked() => _turns.Count > 0 || _info.IsStreaming || !_chatEngineSettled;
        // A background run may outlive the tracked prompt. Its cached streaming bit must not disable settlement polling.
        private bool QueueWaitingForSettlementLocked() =>
            !_chatEngineSettled && _turns.Count == 0 && !_queuePaused && _chatQueue.Count > 0
            && _queueSession == _info.SessionId && _pendingSessionChange == null && !_sessionSwitchUncertain
            && ChatBridgeState == BridgeState.Running && !_epoch.IsCancellationRequested;
        private Func<Task>? _pendingSessionChange;
        private string? _pendingSessionRequestId;
        private string? _pendingSessionAction;
        private ConversationPartnerPayload? _pendingSessionPartner;
        private string? _pendingSessionId;
        private OmpConnection? _pendingSessionConnection;
        private string? _pendingSourceSessionId;
        private string? _pendingSourceRoot;
        private bool SessionChangeBusy()
        {
            lock (_stateLock)
                if (_info.IsStreaming || _info.HasPendingAsyncWork || _turns.Count > 0 || (!_chatEngineSettled && _recoveryStatus != "failed")) return true;
            return _ui.PendingRequestCount > 0 || _terminalJobs.HasUnfinishedWork || _interactiveTerminal.HasUnfinishedWork;
        }

        // Test on the child command queue as well as before enqueueing: a just-admitted send must
        // retain its engine, and an outstanding prompt acknowledgement must not hold up another tab.
        private int _admittingChat;
        private bool NeedsOwnEngine
        {
            get
            {
                lock (_stateLock) if (_admittingChat > 0 || _chatQueue.Count > 0) return true;
                return SessionChangeBusy() || _goalRunner.IsExecuting;
            }
        }

        internal bool IsConversationChangeBusy => NeedsOwnEngine;

        internal async Task<bool> TryChangeIdleConversationAsync(string? requestId, JObject? history = null, string? historyId = null)
        {
            if (NeedsOwnEngine) return false;
            var handled = false;
            async Task ChangeAsync()
            {
                if (NeedsOwnEngine) return;
                handled = true;
                if (history == null) await HandleNewInTabAsync(requestId).ConfigureAwait(false);
                else await HandleRecentSessionsAsync(history, expectedId: historyId, deferPublish: true).ConfigureAwait(false);
            }
            Task change;
            lock (_stateLock)
            {
                // QueueChatInput claims its place under the same lock. Never wait behind a
                // send admitted between our initial busy check and ordering this transition.
                if (_admittingChat > 0 || _chatQueue.Count > 0) return false;
                change = _commands.Enqueue(ChangeAsync);
            }
            await change.ConfigureAwait(false);
            return handled;
        }
        // One omp engine cannot switch sessions while it is replying. Leave the run intact, then take
        // the next idle slot on the command queue before admitting another queued chat message.
        private void DeferSessionChange(Func<Task> action, string requestId, string actionName, ConversationPartnerPayload? partner, string? sessionId)
        {
            lock (_stateLock)
            {
                if (_pendingSessionChange != null) throw new InvalidOperationException(PompLanguage.Pick("이전 대화 전환이 대기 중이에요.", "A conversation switch is already pending."));
                _pendingSessionChange = action;
                _pendingSessionRequestId = requestId;
                _pendingSessionAction = actionName;
                _pendingSessionPartner = partner == null ? null : CopyPartner(partner);
                _pendingSessionId = sessionId;
                _pendingSessionConnection = _epochConnection;
                _pendingSourceSessionId = _info.SessionId;
                _pendingSourceRoot = _workingDirectory;
            }
            PublishTabs();
            var lifetime = _disposeCts.Token;
            var lastPendingRefresh = DateTime.MinValue;
            _ = Task.Run(async () =>
            {
                while (!lifetime.IsCancellationRequested)
                {
                    await Task.Delay(200, lifetime).ConfigureAwait(false);
                    // The prompt can settle before its idle state arrives; async children may finish without a frame.
                    // Reconcile engine state while waiting so an old busy snapshot cannot strand the switch.
                    bool refreshPending;
                    lock (_stateLock)
                        refreshPending = _pendingSessionChange == action && _turns.Count == 0
                            && (_info.IsStreaming || _info.HasPendingAsyncWork || !_chatEngineSettled);
                    if (refreshPending && DateTime.UtcNow - lastPendingRefresh >= TimeSpan.FromSeconds(3))
                    {
                        lastPendingRefresh = DateTime.UtcNow;
                        RequestInfoRefresh();
                    }
                    // Await the serialized command: a stop or send must still be able to run while we wait.
                    await _commands.Enqueue(async () =>
                    {
                        Func<Task>? ready = null;
                        bool lost = false;
                        // Read before the state lock: ui/ready holds the hub lock while it takes the state lock for the snapshot.
                        var externalWork = _ui.PendingRequestCount > 0 || _terminalJobs.HasUnfinishedWork || _interactiveTerminal.HasUnfinishedWork;
                        lock (_stateLock)
                        {
                            if (_pendingSessionChange != action) return;
                            lost = _pendingSessionConnection == null || !ReferenceEquals(_pendingSessionConnection, _epochConnection)
                                || _pendingSourceSessionId != _info.SessionId || _pendingSourceRoot != _workingDirectory || _bridge.State != BridgeState.Running;
                            if (!lost && (externalWork || _info.IsStreaming || _info.HasPendingAsyncWork || _turns.Count > 0 || (!_chatEngineSettled && _recoveryStatus != "failed"))) return;
                            ready = _pendingSessionChange;
                            _pendingSessionChange = null;
                            _pendingSessionAction = null;
                            _pendingSessionRequestId = null;
                            _pendingSessionPartner = null;
                            _pendingSessionId = null;
                            _pendingSessionConnection = null;
                            _pendingSourceSessionId = null;
                            _pendingSourceRoot = null;
                        }
                        PublishTabs();
                        if (lost)
                        {
                            _ui.Post(UiMessageTypes.SessionNewResult, new SessionNewResultPayload { RequestId = requestId, Status = "failed",
                                Message = PompLanguage.Pick("원래 대화가 바뀌어 요청을 적용하지 않았어요.", "The original conversation changed; the switch was not applied.") });
                        }
                        else if (ready != null)
                        {
                            try { await ready().ConfigureAwait(false); }
                            finally { ScheduleQueueDispatch(); }
                        }
                    }).ConfigureAwait(false);
                    lock (_stateLock) if (_pendingSessionChange != action) return;
                }
            }, lifetime).ContinueWith(t =>
            {
                if (t.Exception != null && !(t.Exception.InnerException is OperationCanceledException))
                    _logger.Warn("Pending conversation switch failed: " + t.Exception.InnerException?.Message);
            }, TaskScheduler.Default);
        }
        private static ConversationPartnerPayload CopyPartner(ConversationPartnerPayload value) => new ConversationPartnerPayload { Kind = value.Kind, Id = value.Id };
        private static string? Target(string? value) => string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
        private static ChatSendPayload CopySend(ChatSendPayload value) => new ChatSendPayload
        {
            ClientMessageId = value.ClientMessageId, Text = value.Text ?? "", ExpectedCommand = value.ExpectedCommand, ReadOnly = value.ReadOnly,
            IncludeEditorContext = !(value.RequestFiles?.Count > 0) && value.IncludeEditorContext,
            CapturedEditorContext = value.CapturedEditorContext,
            Team = Target(value.Team), Agent = Target(value.Agent), AgentInstance = Target(value.AgentInstance), Main = value.Main == true ? true : null,
            Attachments = PromptDisplay.CopyAttachments(value.Attachments), RequestFiles = PromptDisplay.CopyRequestFiles(value.RequestFiles),
        };
        private ConversationPartnerPayload ValidatePartner(ConversationPartnerPayload value)
        {
            if (value.Kind == "main") return new ConversationPartnerPayload();
            var roster = GetAgentRoster();
            if (value.Kind == "agent" && roster.ListRoles().Any(r => r.Name == value.Id && !r.Shadowed && string.IsNullOrEmpty(r.Error))) return CopyPartner(value);
            if (value.Kind == "team" && roster.ListTeams().Any(t => t.Id == value.Id && !t.Shadowed && string.IsNullOrEmpty(t.Error))) return CopyPartner(value);
            throw new InvalidOperationException(PompLanguage.Pick("대화 상대를 찾을 수 없어요.", "Conversation partner was not found."));
        }
        internal void CheckConversationPartner(ConversationPartnerPayload partner) => ValidatePartner(partner);
        private ConversationTabsStatePayload TabsView(bool includePlan = true, string? workspace = null, Dictionary<(string, string?), string?>? titles = null,
            ConversationTabStore.Snapshot? tabs = null)
        {
            ConversationTabsStatePayload state; string root;
            bool running; string? active;
            lock (_stateLock) { root = workspace ?? _workingDirectory; active = _info.SessionId; running = _info.IsStreaming || _info.HasPendingAsyncWork || _turns.Count > 0;
                state = new ConversationTabsStatePayload {
                    Root = root, SessionId = _partnerSession, Partner = CopyPartner(_partner), Message = _partnerMessage,
                    PendingAction = _pendingSessionAction, PendingRequestId = _pendingSessionRequestId,
                    PendingPartner = _pendingSessionPartner == null ? null : CopyPartner(_pendingSessionPartner),
                    PendingSessionId = _pendingSessionId }; }
            tabs ??= _tabs.Read(root);
            AgentRoster? roster = null;
            IReadOnlyList<AgentRole>? roles = null;
            IReadOnlyList<AgentTeam>? teams = null;
            string? Title(ConversationPartnerPayload partner)
            {
                if (partner.Kind == "main") return null;
                var key = (partner.Kind, partner.Id);
                if (titles != null && titles.TryGetValue(key, out var saved)) return saved;
                roster ??= GetAgentRoster();
                roles ??= roster.ListRoles();
                string? title;
                if (partner.Kind == "agent") title = roles.FirstOrDefault(r => r.Name == partner.Id && !r.Shadowed && string.IsNullOrEmpty(r.Error))?.Title;
                else
                {
                    teams ??= roster.ListTeams(roles);
                    title = teams.FirstOrDefault(t => t.Id == partner.Id && !t.Shadowed && string.IsNullOrEmpty(t.Error))?.Title;
                }
                title ??= partner.Id;
                if (titles != null) titles[key] = title;
                return title;
            }
            state.Title = Title(state.Partner);
            state.Tabs = tabs.Conversations.Where(e => e.Open && e.Partner.Kind != "main").Select(e => new ConversationTabPayload { SessionId = e.SessionId, Partner = CopyPartner(e.Partner),
                Title = Title(e.Partner) ?? (IsAcpId(e.SessionId) ? "Antigravity ACP" : null),
                IsRunning = running && active == e.SessionId }).ToList();
            if (includePlan && ConversationPlan is ConversationPlanPayload plan) state.Plans.Add(plan);
            return state;
        }
        private void PublishTabs()
        {
            // The managing host publishes the whole strip on NotifyConversationChanged below.
            if (!_managedWorkspace) _ui.Post(UiMessageTypes.ConversationTabsState, TabsView(), UiDelivery.State);
            // A closed tab (or a new conversation in it) no longer holds computer use.
            NotifyConversationChanged();
            ReleaseClosedComputerOwner();
        }
        /// <summary>
        /// session/new (the header's +, /new) and the new conversation after deleting the current one: a new conversation in the current tab,
        /// retaining the selected agent or team.
        /// </summary>
        private async Task HandleNewInTabAsync(string? requestId)
        {
            ConversationPartnerPayload partner; string? current;
            lock (_stateLock) { partner = CopyPartner(_partner); current = _info.SessionId; }
            if (!_managedWorkspace && requestId != null && SessionChangeBusy())
            {
                try { DeferSessionChange(() => HandleNewInTabAsync(requestId), requestId, "new", partner, current); }
                catch (Exception ex) { _ui.Post(UiMessageTypes.SessionNewResult, new SessionNewResultPayload { RequestId = requestId, Status = "failed", Message = ex.Message }); }
                return;
            }
            var assign = partner.Kind == "main" ? null : ValidatePartner(partner);
            lock (_stateLock) _newConversationPartner = assign;
            try { await HandleNewSessionAsync(requestId).ConfigureAwait(false); }
            finally { lock (_stateLock) _newConversationPartner = null; }
        }
        /// <summary>
        /// Apply the selected role to a new conversation, retaining session model choices on restore.
        /// </summary>
        private async Task ApplyConversationPartnerAsync(string session, bool assigned, bool requireSuccess = false)
        {
            OmpConnection? connection;
            lock (_stateLock)
            {
                if (_info.SessionId != session || _sessionSwitchUncertain || _recoveryStatus != "ready" || _turns.Count > 0 || _info.IsStreaming || _bridge.State != BridgeState.Running)
                {
                    if (requireSuccess) throw StaleBubble();
                    return;
                }
                connection = _epochConnection;
            }
            if (connection == null) { if (requireSuccess) throw StaleBubble(); return; }
            try
            {
                await RequireEngineCommandsAsync(connection, _disposeCts.Token, "pomp-partner").ConfigureAwait(false);
                var response = await connection.SendCommandAsync(OmpCommands.Prompt(assigned ? "/pomp-partner new" : "/pomp-partner"), TimeSpan.FromSeconds(15), _disposeCts.Token).ConfigureAwait(false);
                if (!response.Success)
                {
                    if (requireSuccess) throw new InvalidOperationException(response.Error ?? "Could not apply the conversation partner.");
                    _logger.Warn("The conversation partner could not be applied: " + response.Error);
                }
                if (assigned) await SendToolsAsync("reset").ConfigureAwait(false);
            }
            catch (Exception ex) when (!requireSuccess && !(ex is OperationCanceledException)) { _logger.Warn("The conversation partner could not be applied: " + ex.Message); }
            RequestInfoRefresh();
        }
        // Job ids belong to one engine; retain only team ids so the next team send can explain a restart.
        private void SyncTeamInstancesLocked()
        {
            if (ReferenceEquals(_teamInstancesConnection, _epochConnection) && _teamInstancesConnection?.IsClosed != true) return;
            foreach (var team in _teamInstances.Where(t => t.Value.Count > 0)) _unavailableTeams.Add(team.Key);
            _peerDispatch = null;
            _teamInstances.Clear(); _teamInstancesConnection = _epochConnection;
        }
        private void ConversationObserved(string? sessionId)
        {
            // A freshly spawned engine reports its throwaway initial conversation before recovery switches to
            // the tab's saved one. It must never replace that tab in the shared store.
            lock (_stateLock)
                if (_managedInitialSession != null && sessionId != _managedInitialSession) return;
            lock (_stateLock) if (_managedInitialSession == sessionId) _managedInitialSession = null;
            string root; bool changed, rootChanged, hadSession; ConversationPartnerPayload? assign = null;
            lock (_stateLock)
            {
                SyncTeamInstancesLocked(); hadSession = _partnerSession != null; changed = _partnerSession != sessionId; root = _workingDirectory; rootChanged = root != _runHistoryRoot;
                if (changed && !string.IsNullOrEmpty(sessionId)) { assign = _newConversationPartner; _newConversationPartner = null; }
            }
            if (rootChanged && root.Length > 0)
            {
                var history = new AgentRunHistory(_environment.DataDirectory, root, _logger);
                lock (_stateLock) { _runHistory = history; _runHistoryRoot = root; }
                PublishRunHistory();
            }
            if (!changed) return;
            if (!IsAcp && _acpBoundSession != null && _acpBoundSession != sessionId) ReleaseAcpSelection();
            ConversationPartnerPayload value;
            try
            {
                ConversationPartnerPayload? fallback;
                string? slot;
                bool replaceSlot;
                lock (_stateLock)
                {
                    fallback = _managedWorkspace && _partner.Kind != "main" ? _partner : null;
                    slot = ConversationSlot;
                    replaceSlot = _managedWorkspace;
                }
                value = string.IsNullOrEmpty(sessionId) ? new ConversationPartnerPayload()
                    : _hiddenBackground ? _tabs.ObserveBackground(root, sessionId!, assign ?? fallback)
                    : _tabs.Observe(root, sessionId!, assign, slot, fallback, replaceSlot: replaceSlot);
            }
            catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex)) { _logger.Warn("Chat tabs could not be saved: " + ex.Message); value = assign ?? new ConversationPartnerPayload(); }
            bool explicitModel;
            lock (_stateLock)
            {
                explicitModel = _explicitInitialModel && assign != null;
                if (explicitModel) _explicitInitialModel = false;
                _partnerSession = sessionId; _partner = value; _teamInstances.Clear(); _unavailableTeams.Clear(); _peerDispatch = null; _partnerMessage = null;
            }
            PauseChatQueue(PompLanguage.Pick("대화가 바뀌었어요.", "Conversation changed."), onlyIfItems: !hadSession);
            PublishTabs();
            // What this conversation sent to other tabs: its records go to the engine, and outcomes that arrived meanwhile are shown.
            ScheduleRelayFlush();
            PullRelayBacklog();
            // A branched agent/team is applied before its retry, not later on the chat command queue.
            lock (_stateLock)
                if (!IsAcp && !explicitModel && !string.IsNullOrEmpty(sessionId) && !(_bubbleTransition && assign != null))
                    _commands.Enqueue(() => ApplyConversationPartnerAsync(sessionId!, assign != null));
        }
        private ConversationPartnerPayload? DefaultPartner(ChatSendPayload send)
        {
            // An explicit target, or an explicit "this conversation itself" (page actions), overrides the partner.
            if (send.Main == true || !string.IsNullOrWhiteSpace(send.Team) || !string.IsNullOrWhiteSpace(send.Agent) || !string.IsNullOrWhiteSpace(send.AgentInstance)) return null;
            lock (_stateLock) return CopyPartner(_partner);
        }
        private void ResolvePartnerTarget(ChatSendPayload send, ConversationPartnerPayload? partner)
        {
            if (partner == null) return;
            if (partner.Kind == "main")
            {
                lock (_stateLock)
                    if (_managedWorkspace && _partner.Kind == "main") throw new InvalidOperationException(PompLanguage.Pick("에이전트를 선택해 주세요.", "Select an agent first."));
                return;
            }
            partner = ValidatePartner(partner);
            send.Team = null; send.Agent = null; send.AgentInstance = null;
            // A team conversation sends every message to its team. An agent conversation is that agent itself (the engine gives the
            // conversation the role's persona), so the message goes as typed: no relay and no subagent.
            if (partner.Kind == "team") send.Team = partner.Id;
        }
        private string TeamContinuation(AgentTeam team)
        {
            // Isolated members cannot be resumed later (docs/architecture.md §8.11): an isolation team always starts new ones, in Git only.
            if (team.Isolation)
            {
                string root; lock (_stateLock) { root = _workingDirectory; _teamInstances.Remove(team.Id); }
                if (FindGitRoot(root) == null)
                    throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 Git 저장소가 아니에요.", "The workspace is not a Git repository."));
                return " --new";
            }

            bool partnerChanged = false; string continuation;
            lock (_stateLock)
            {
                SyncTeamInstancesLocked(); _teamInstances.TryGetValue(team.Id, out var members);
                var hadMembers = members?.Count > 0 || _unavailableTeams.Contains(team.Id);
                var available = (members ?? new Dictionary<string, string>()).Where(m => team.Members.Contains(m.Key) && AgentRoster.IsValidName(m.Key) && !m.Key.Any(char.IsControl) && AgentInstanceId.IsMatch(m.Value) && !m.Value.Any(char.IsControl) && _backgroundAgents.HasTeamMember(_info.SessionId, m.Value)).Take(6).ToArray();
                if (members != null) { members.Clear(); foreach (var member in available) members[member.Key] = member.Value; }
                // Always one marker, so a user message that itself starts with "--continue" is never read as continuation metadata.
                continuation = available.Length == 0 ? " --new" : " --continue " + string.Join(",", available.Select(m => m.Key + "=" + m.Value));
                if (available.Length == 0 && hadMembers && _partner.Kind == "team" && _partner.Id == team.Id)
                {
                    _partnerMessage = PompLanguage.Pick("이전 구성원을 찾을 수 없어 새로 시작해요", "The previous members are unavailable; starting the team again"); partnerChanged = true;
                }
                _unavailableTeams.Remove(team.Id);
            }
            if (partnerChanged) PublishTabs();
            return continuation;
        }
        private ChatQueueStatePayload QueueView()
        {
            lock (_stateLock) return new ChatQueueStatePayload
            {
                SessionId = _chatQueue.Count == 0 ? null : _queueSession, Paused = _queuePaused, Reason = _queueReason,
                Items = _chatQueue.Select(q => new ChatQueueItemPayload
                {
                    Id = q.Id, Text = q.Send.Text, IncludeEditorContext = q.Send.IncludeEditorContext,
                    Attachments = PromptDisplay.CopyAttachments(q.Send.Attachments), RequestFiles = PromptDisplay.CopyRequestFiles(q.Send.RequestFiles),
                    Team = q.Send.Team ?? (q.Partner?.Kind == "team" ? q.Partner.Id : null),
                    Agent = q.Send.Agent ?? (q.Partner?.Kind == "agent" ? q.Partner.Id : null),
                    AgentInstance = q.Send.AgentInstance, CreatedAt = q.CreatedAt, CanSteer = CanSteerQueued(q),
                }).ToList(),
            };
        }
        private int QueueBytes()
        {
            // The UI gets only the context choice. Count the private snapshots retained by the host too.
            var bytes = System.Text.Encoding.UTF8.GetByteCount(Pomp.Json.PompJson.Serialize(QueueView()));
            foreach (var item in _chatQueue)
                if (item.Send.CapturedEditorContext is { } snapshot) bytes += System.Text.Encoding.UTF8.GetByteCount(snapshot.Text);
            return bytes;
        }
        private void PublishChatQueue()
        {
            _ui.Post(UiMessageTypes.ChatQueueState, QueueView(), UiDelivery.State);
            // A message another conversation sent here may wait in this queue: its sender hears where it stands.
            PublishInboundRelays();
        }
        private void PauseChatQueue(string reason, bool onlyIfItems = false)
        {
            lock (_stateLock) { if (onlyIfItems && _chatQueue.Count == 0) return; _queuePaused = true; _queueReason = reason; }
            PublishChatQueue();
        }
        private static int ValidateQueuedSend(ChatSendPayload send)
        {
            var scope = PromptDisplay.ValidateRequestFiles(send.RequestFiles);
            if (send.ReadOnly && !string.IsNullOrWhiteSpace(send.AgentInstance))
                throw new InvalidOperationException(PompLanguage.Pick("대상 또는 참고 자료가 올바르지 않아요. 다시 선택해 주세요.", "Invalid target or reference. Select it again."));
            if ((scope.Length > 0 || send.CapturedEditorContext != null || send.ReadOnly) && (send.ExpectedCommand != null || (send.Text ?? "").TrimStart().StartsWith("/", StringComparison.Ordinal)))
                throw new InvalidOperationException(PompLanguage.Pick("대상을 지정한 요청은 슬래시 명령과 함께 사용할 수 없어요. 일반 요청으로 보내 주세요.", "Scoped requests cannot be combined with slash commands. Send a plain-language request instead."));
            if (string.IsNullOrWhiteSpace(send.Text) && (send.Attachments == null || send.Attachments.Count == 0) && !(send.RequestFiles?.Count > 0)) throw new ArgumentException(PompLanguage.Pick("메시지가 비어 있어요.", "Message is empty."));
            if (send.Attachments?.Any(a => a.Path == null || a.Path.Length > 4096 || a.Path.Any(char.IsControl)) == true) throw new ArgumentException(PompLanguage.Pick("첨부 파일 경로가 올바르지 않아요.", "An attachment path is invalid."));
            // The attached paths go into the same prompt, so their number is bounded only by the frame size. The read_buffer header is the
            // longer of the two (PromptDisplay.AttachmentsHeader), so it bounds either.
            var paths = send.Attachments?.Select(a => "- " + a.Path).ToList() ?? new List<string>();
            var message = paths.Count == 0 ? send.Text : PromptDisplay.AttachmentsHeader(true) + "\n" + string.Join("\n", paths) + "\n\n" + send.Text;
            var prefix = scope.Length > 0 ? scope : send.CapturedEditorContext?.Text;
            if (!string.IsNullOrEmpty(prefix)) message = prefix + "\n\n" + message;
            if (send.ReadOnly) message = PromptDisplay.ReadOnlyRequest(message ?? string.Empty);
            var probe = new JObject { ["type"] = "prompt", ["id"] = "prompt-queue", ["message"] = message };
            var bytes = Pomp.Transport.NdjsonWriter.Encode(probe).Length;
            if (bytes > MaxPromptFrameBytes) throw new ArgumentException(PompLanguage.Pick("메시지가 너무 커요.", "Message is too large."));
            var recipients = (send.Main == true ? 1 : 0) + (string.IsNullOrWhiteSpace(send.Team) ? 0 : 1)
                + (string.IsNullOrWhiteSpace(send.Agent) ? 0 : 1) + (string.IsNullOrWhiteSpace(send.AgentInstance) ? 0 : 1);
            if (recipients > 1) throw new ArgumentException(PompLanguage.Pick("보낼 대상이 너무 많아요.", "Too many targets."));
            return bytes;
        }
        // Called under the send decision's state lock; Stop must not race a first-item pause reset.
        private QueuedChat EnqueueChatLocked(ChatSendPayload send, ConversationPartnerPayload? partner, long generation, bool allowResume = true, InboundRelay? relay = null)
        {
            ValidateQueuedSend(send);
            if (_sessionSwitchUncertain || _recoveryStatus != "ready" || ChatBridgeState != BridgeState.Running)
                throw new InvalidOperationException(PompLanguage.Pick("활성 대화가 확인되지 않았어요.", "The active conversation is not confirmed."));
            // No count limit: the queue is bounded by its size (QueueBytes below).
            var empty = _chatQueue.Count == 0;
            if (empty) _queueSession = _info.SessionId;
            if (_queueSession != _info.SessionId) throw new InvalidOperationException(PompLanguage.Pick("이 대기열은 다른 대화의 항목이에요.", "This queue belongs to another conversation."));
            var item = new QueuedChat { Id = Guid.NewGuid().ToString("N"), Send = CopySend(send), Partner = partner == null ? null : CopyPartner(partner), Relay = relay };
            item.Send.ExpectedCommand ??= CurrentSlashAction(item.Send.Text);
            _chatQueue.Add(item);
            if (QueueBytes() > 1800 * 1024) { _chatQueue.Remove(item); throw new InvalidOperationException(PompLanguage.Pick("대기열이 너무 커요.", "The queue is too large.")); }
            if (empty && allowResume && generation == _chatStopGeneration) { _queuePaused = false; _queueReason = null; }
            if (relay != null) relay.State = RelayState.Queued;
            return item;
        }
        private void PublishQueuedChat(ChatSendPayload send, QueuedChat item)
        {
            // A detached tab also needs the acknowledgement to retire its page-local copy on resume.
            _ui.Post(UiMessageTypes.ChatQueued, new ChatQueuedPayload { ClientMessageId = send.ClientMessageId, ItemId = item.Id });
            PublishChatQueue();
        }
        private Task HandleQueueAsync(JObject args)
        {
            var requestId = (string?)args["requestId"] ?? "";
            try
            {
                var command = Pomp.Json.PompJson.ToObject<ChatQueueCommandPayload>(args) ?? throw new ArgumentException(PompLanguage.Pick("대기열 명령 형식이 올바르지 않아요.", "The queue command is invalid."));
                // Sends now: the item goes to the running agent (or, with nothing running, starts a turn) instead of waiting its turn.
                if (command.Action == "steer") return SteerQueuedAsync(requestId, command.Id);
                lock (_stateLock)
                {
                    var item = _chatQueue.FirstOrDefault(q => q.Id == command.Id);
                    switch (command.Action)
                    {
                        case "clear": _chatQueue.Clear(); _queueSession = null; break;
                        case "pause": _queuePaused = true; _queueReason = PompLanguage.Pick("사용자가 대기열을 일시정지했어요.", "Queue paused by the user."); break;
                        case "resume": ResumeQueueLocked(); break;
                        case "edit":
                            if (item == null || command.Text == null) throw new ArgumentException(PompLanguage.Pick("대기열 항목이나 글이 올바르지 않아요.", "The queue item or text is invalid."));
                            var candidate = CopySend(item.Send); candidate.Text = command.Text; ValidateQueuedSend(candidate);
                            candidate.ExpectedCommand = CurrentSlashAction(command.Text);
                            var previous = item.Send; item.Send = candidate;
                            if (QueueBytes() > 1800 * 1024) { item.Send = previous; throw new InvalidOperationException(PompLanguage.Pick("대기열이 너무 커요.", "The queue is too large.")); }
                            break;
                        case "remove":
                            if (item == null) throw new ArgumentException(PompLanguage.Pick("대기열 항목을 찾을 수 없어요.", "Queue item was not found."));
                            _chatQueue.Remove(item); break;
                        case "move":
                            if (item == null || !command.Index.HasValue || command.Index < 0 || command.Index >= _chatQueue.Count) throw new ArgumentException(PompLanguage.Pick("대기열 위치가 올바르지 않아요.", "The queue position is invalid."));
                            _chatQueue.Remove(item); _chatQueue.Insert(command.Index.Value, item); break;
                        default: throw new ArgumentException(PompLanguage.Pick("알 수 없는 대기열 명령이에요.", "Unknown queue command."));
                    }
                }
                PublishChatQueue(); Reply(UiMessageTypes.ChatQueueReply, requestId, null); ScheduleQueueDispatch();
            }
            catch (Exception ex) { Reply(UiMessageTypes.ChatQueueReply, requestId, ex.Message); }
            return Task.CompletedTask;
        }
        /// <summary>The queue's resume action (also a messenger's, <see cref="ResumeQueue"/>); throws with the reason it cannot resume now.</summary>
        private void ResumeQueueLocked()
        {
            if (_sessionSwitchUncertain || _recoveryStatus != "ready" || ChatBridgeState != BridgeState.Running) throw new InvalidOperationException(PompLanguage.Pick("대화가 복원되지 않았어요.", "The conversation is not recovered."));
            if (_chatQueue.Count > 0 && _queueSession != _info.SessionId) throw new InvalidOperationException(PompLanguage.Pick("이 대기열은 다른 대화의 항목이에요.", "This queue belongs to another conversation."));
            _queuePaused = false; _queueReason = null;
        }

        /// <summary>
        /// Messages wait in a paused queue (after a stop, a failure or the pause action) until it is resumed. An empty queue is never paused
        /// in effect: the next message is admitted (and resumes it, <see cref="EnqueueChatLocked"/>).
        /// </summary>
        internal bool QueuePaused { get { lock (_stateLock) return QueueHeldLocked(); } }

        private bool QueueHeldLocked() => _queuePaused && _chatQueue.Count > 0;

        /// <summary>Resumes a paused queue like the queue's resume action; false when nothing waits in a paused queue or it cannot resume now.</summary>
        internal bool ResumeQueue()
        {
            lock (_stateLock)
            {
                if (!QueueHeldLocked()) return false;
                try { ResumeQueueLocked(); }
                catch (InvalidOperationException ex) { _logger.Info("The queue was not resumed: " + ex.Message); return false; }
            }
            PublishChatQueue();
            ScheduleQueueDispatch();
            return true;
        }

        private void ScheduleQueueDispatch()
        {
            // The engine may be idle now: what this conversation sent to other tabs is written to it.
            ScheduleRelayFlush();
            lock (_stateLock)
            {
                if (!_refreshRunning && QueueWaitingForSettlementLocked()) RequestInfoRefresh();
                if (_queueDispatchScheduled || _pendingSessionChange != null || _queuePaused || _chatQueue.Count == 0 || _queueSession != _info.SessionId || ChatRunBusyLocked() || ChatBridgeState != BridgeState.Running || _sessionSwitchUncertain) return;
                _queueDispatchScheduled = true;
                _commands.Enqueue(async () =>
                {
                    QueuedChat? next = null; long generation;
                    lock (_stateLock)
                    {
                        _queueDispatchScheduled = false; generation = _chatStopGeneration;
                        if (_pendingSessionChange == null && !_queuePaused && _chatQueue.Count > 0 && _queueSession == _info.SessionId && !ChatRunBusyLocked() && ChatBridgeState == BridgeState.Running && !_sessionSwitchUncertain) next = _chatQueue[0];
                    }
                    if (next == null) return;
                    // A message an event rule queued keeps its marker: its turn must never forward again (PompSession.AgentHooks.cs).
                    var send = CopySend(next.Send);
                    send.ClientMessageId = (next.Send.ClientMessageId?.StartsWith(HookMessagePrefix, StringComparison.Ordinal) == true ? HookMessagePrefix : "queue-") + Guid.NewGuid().ToString("N");
                    await HandleChatSendAsync(send, generation, expectedSession: _queueSession, bypassQueue: true, capturedPartner: next.Partner, queuedItemId: next.Id, relay: next.Relay).ConfigureAwait(false);
                    if (next.Relay != null) PublishInboundRelays();
                });
            }
        }
        private AgentRunHistory? RunHistory() { lock (_stateLock) return _runHistory; }
        private void PublishRunHistory() => _ui.Post(UiMessageTypes.AgentsHistoryState, RunHistory()?.View() ?? new AgentsHistoryStatePayload(), UiDelivery.State);
        private async Task HandleRunHistoryAsync(JObject args)
        {
            var requestId = (string?)args["requestId"] ?? "";
            try
            {
                var command = Pomp.Json.PompJson.ToObject<AgentsHistoryCommandPayload>(args) ?? throw new ArgumentException(PompLanguage.Pick("기록 명령 형식이 올바르지 않아요.", "The history command is invalid."));
                var history = RunHistory() ?? throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 연결되지 않았어요.", "No workspace is connected."));
                if (command.Action == "refresh") { PublishRunHistory(); Reply(UiMessageTypes.AgentsHistoryReply, requestId, null); return; }
                if (command.Action == "clear" && command.Ids != null)
                {
                    if (args["ids"] is not JArray ids || ids.Any(id => id.Type != JTokenType.String)
                        || args["root"]?.Type != JTokenType.String || args["sessionId"]?.Type != JTokenType.String)
                        throw new ArgumentException(PompLanguage.Pick("기록 명령 형식이 올바르지 않아요.", "The history command is invalid."));
                    // The request list spans the workspace. The session identifies the view, not each selected row.
                    lock (_stateLock)
                        if (WorkspaceSwitchBlock() != null || _sessionSwitchUncertain || _pendingSessionChange != null
                            || history != _runHistory || _workingDirectory != _runHistoryRoot || !WorkPathComparer.Equals(command.Root, _workingDirectory)
                            || string.IsNullOrEmpty(command.SessionId) || command.SessionId != _info.SessionId)
                            throw new InvalidOperationException(PompLanguage.Pick("작업 영역 또는 대화가 바뀌었어요.", "The workspace or conversation changed."));
                }
                var entry = history.Command(command);
                if (command.Action == "rerun")
                {
                    var target = entry.Target.Kind == "main" ? (RelayHost as PompConversationHost)?.InitialPartner(ConversationRoot)
                        ?? throw new InvalidOperationException(PompLanguage.Pick("대화 상대를 찾을 수 없어요.", "Conversation partner was not found."))
                        : new ConversationPartnerPayload { Kind = entry.Target.Kind, Id = entry.Target.Id };
                    var send = new ChatSendPayload { ClientMessageId = "history-" + Guid.NewGuid().ToString("N"), Text = entry.Text,
                        Attachments = PromptDisplay.CopyAttachments(entry.Attachments),
                        RequestFiles = PromptDisplay.CopyRequestFiles(entry.RequestFiles), ReadOnly = entry.ReadOnly,
                        IncludeEditorContext = entry.HasEditorContext, CapturedEditorContext = entry.CapturedEditorContext,
                        Team = target.Kind == "team" ? target.Id : null, Agent = target.Kind == "agent" ? target.Id : null,
                        AgentInstance = target.Kind == "dm" ? target.Id : null };
                    if (send.RequestFiles?.Any(file => file.Range is { Fingerprint: null }) == true)
                        throw new InvalidOperationException(PompLanguage.Pick("코드 범위를 다시 선택해 주세요.", "Select the code range again."));
                    long generation; string? session;
                    lock (_stateLock)
                    {
                        generation = _chatStopGeneration;
                        session = _info.SessionId;
                        // Child identifiers are scoped to the conversation, not unique across tabs.
                        if (target.Kind == "dm" && entry.SessionId != session) throw StaleBubble();
                    }
                    if (!await HandleChatSendAsync(send, generation, expectedSession: session, acceptQueued: true).ConfigureAwait(false))
                        throw new InvalidOperationException(PompLanguage.Pick("실행 기록을 다시 보내지 못했어요.", "Run history could not be sent again."));
                }
                PublishRunHistory(); Reply(UiMessageTypes.AgentsHistoryReply, requestId, null);
            }
            catch (Exception ex)
            {
                if (args["ids"] != null) PublishRunHistory();
                Reply(UiMessageTypes.AgentsHistoryReply, requestId, ex.Message);
            }
        }
        private void BeginRun(TurnState turn, ChatSendPayload send, InboundRelay? relay = null)
        {
            if (relay != null)
                lock (_stateLock)
                {
                    // The sending conversation made the run's history entry; the members this turn starts are counted for it.
                    if (_relayRuns.Count >= 64) _relayRuns.Clear();
                    _relayRuns[turn.PromptId] = relay;
                }
            var kind = send.Team != null ? "team" : send.Agent != null ? "agent" : null;
            if (kind == null) { lock (_stateLock) _peerDispatch = null; return; }
            var id = send.Team ?? send.Agent!;
            var roster = GetAgentRoster(); var team = kind == "team" ? roster.ListTeams().FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase) && !t.Shadowed && string.IsNullOrEmpty(t.Error)) : null;
            var title = kind == "team" ? team?.Title : roster.ListRoles().FirstOrDefault(r => r.Name == id && !r.Shadowed)?.Title;
            var history = RunHistory();
            string session;
            lock (_stateLock)
            {
                SyncTeamInstancesLocked(); session = _info.SessionId ?? "";
                turn.Team = team?.Id; turn.TeamMembers = team == null ? null : new HashSet<string>(team.Members, StringComparer.Ordinal); turn.TeamConnection = _epochConnection;
                BeginPeerDispatchLocked(turn, session);
            }
            if (history == null || relay != null) return;
            try
            {
                var runId = history.Begin(session, new AgentRunTargetPayload { Kind = kind, Id = id, Title = title ?? id }, send.Text,
                    turn.PromptId, send.RequestFiles, send.Attachments, send.ReadOnly, send.CapturedEditorContext);
                bool active;
                lock (_stateLock) { turn.History = history; turn.RunId = runId; active = _turns.ContainsKey(turn.PromptId); }
                if (!active) history.End(runId, "error");
                PublishRunHistory();
            }
            catch (Exception ex) { _logger.Warn("Run history could not be started: " + ex.Message); }
        }
        private void ObserveRunJob(string session, JObject job, bool fresh)
        {
            TurnState? turn; AgentRunHistory? history; bool partnerChanged = false; bool duringHookTurn; InboundRelay? relayed = null;
            lock (_stateLock)
            {
                if (_info.SessionId != session) return;
                SyncTeamInstancesLocked(); turn = _turns.Values.FirstOrDefault(); history = turn?.History ?? _runHistory;
                // The job's own turn when known (it may have ended already), else the turn running now.
                var ownPrompt = (string?)job["promptId"];
                if (!string.IsNullOrEmpty(ownPrompt)) _relayRuns.TryGetValue(ownPrompt!, out relayed);
                duringHookTurn = !string.IsNullOrEmpty(ownPrompt) && _turns.TryGetValue(ownPrompt!, out var own)
                    ? IsHookTurn(own)
                    : (!string.IsNullOrEmpty(ownPrompt) && _hookPrompts.Contains(ownPrompt!)) || (turn != null && IsHookTurn(turn));
                if (fresh && _turns.TryGetValue((string?)job["promptId"] ?? "", out var teamTurn) && teamTurn.Team != null && teamTurn.TeamMembers != null && ReferenceEquals(teamTurn.TeamConnection, _teamInstancesConnection) && _teamInstancesConnection?.IsClosed != true)
                {
                    var role = (string?)job["agent"] ?? ""; var id = (string?)job["id"] ?? "";
                    if (teamTurn.TeamMembers.Contains(role) && AgentRoster.IsValidName(role) && !role.Any(char.IsControl) && AgentInstanceId.IsMatch(id) && !id.Any(char.IsControl))
                    {
                        if (!_teamInstances.TryGetValue(teamTurn.Team, out var members)) _teamInstances[teamTurn.Team] = members = new Dictionary<string, string>(StringComparer.Ordinal);
                        members[role] = id; _unavailableTeams.Remove(teamTurn.Team);
                        if (_partner.Kind == "team" && _partner.Id == teamTurn.Team && _partnerMessage != null) { _partnerMessage = null; partnerChanged = true; }
                    }
                }
            }
            try
            {
                if (history?.Observe(session, turn?.RunId, job, fresh) == true) PublishRunHistory();
                if (relayed?.RunId != null && history != null)
                {
                    // The entry is the sending conversation's and names the delivery, not this tab's prompt.
                    var member = (JObject)job.DeepClone(); member["promptId"] = relayed.Id;
                    history.Observe(relayed.SourceSession, relayed.RunId, member, fresh);
                }
            }
            catch (Exception ex) { _logger.Warn("Run history progress could not be saved: " + ex.Message); }
            if (partnerChanged) PublishTabs();
            ObserveHookJob(job, fresh, duringHookTurn);
        }
        private void Reply(string type, string requestId, string? error) => _ui.Post(type, new UiCommandReplyPayload { RequestId = requestId, Ok = error == null, Error = error }, UiDelivery.State);
        private sealed class QueuedChat
        {
            public string Id { get; set; } = "";
            public ChatSendPayload Send { get; set; } = new ChatSendPayload();
            public ConversationPartnerPayload? Partner { get; set; }
            /// <summary>Set when another conversation sent this message here (<see cref="AcceptRelay"/>).</summary>
            public InboundRelay? Relay { get; set; }
            public string CreatedAt { get; } = DateTimeOffset.UtcNow.ToString("O");
        }
    }
}
