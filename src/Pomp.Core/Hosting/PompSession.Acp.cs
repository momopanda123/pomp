using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.AgentClients;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Json;
using Pomp.Ui;

namespace Pomp.Hosting
{
    // A CLI owns its agent loop, not a model endpoint. A normal chat retains its omp session while
    // the user talks to the CLI; an ACP-only conversation can also start without an omp account.
    public sealed partial class PompSession
    {
        private const string AcpPrefix = "acp:";
        private const string AcpRolePrefix = "antigravity-acp/";
        internal static string AcpLocalOnly => PompLanguage.Pick("Antigravity ACP는 로컬 대화에서만 사용할 수 있어요.", "Antigravity ACP is available in local conversations only.");
        internal static bool IsAcpId(string? id) => id?.StartsWith(AcpPrefix, StringComparison.Ordinal) == true;
        internal bool IsAcp { get; private set; }
        internal string? AcpModelId => _acpClient?.Model.Id;
        private BridgeState ChatBridgeState => IsAcp ? CurrentBridgeState().State : _bridge.State;
        private readonly SemaphoreSlim _acpStart = new SemaphoreSlim(1, 1);
        private volatile AcpClient? _acpClient;
        private AcpMcpServer? _acpMcp;
        private AcpProjection? _acpProjection;
        private string? _acpAgent, _acpInitialModel;
        private AcpRun? _acpRun;

        private void ConfigureAcp(string root, string? id, ConversationPartnerPayload? partner, bool direct, string? model)
        {
            _acpAgent = partner?.Kind == "agent" ? partner.Id : null;
            // Select a backend once. A role edited under a live tab must never reroute the user's next message.
            IsAcp = direct || IsAcpId(id);
            if (!_explicitInitialModel && !IsAcp && _acpAgent != null && id == null) IsAcp = UsesAcpRole(root, _options, _acpAgent);
            if (!IsAcp) return;
            _acpInitialModel = model;
        }

        private static string RoleChanged => PompLanguage.Pick("에이전트의 모델 공급자가 바뀌었어요. 새 대화로 시작해 주세요.", "This agent's model provider changed. Start a new conversation.");

        internal static bool UsesAcpRole(string root, PompSessionOptions options, string? name)
        {
            var roles = new AgentRoster(root, options.UserHome, options.UserTeamsDirectory).ListRoles();
            var role = roles.FirstOrDefault(r => !r.Shadowed && r.Name == name);
            return AgentRoster.IsAntigravitySelector(role?.Model);
        }

        private void CheckNativePartner()
        {
            string? provider;
            lock (_stateLock) provider = _info.Model?.Provider;
            if (AcpCatalog.IsReserved(provider))
                throw new InvalidOperationException(RoleChanged);
        }

        private AgentRole? CurrentAcpRole()
        {
            if (_acpAgent == null) return null;
            var role = SelectedAcpPartner(_acpAgent);
            if (AgentRoster.IsAntigravitySelector(role.Model)) return AcpRole(role) ?? throw new InvalidOperationException(RoleChanged);
            return role;
        }

        private void RequireAcpWorkspace(string root)
        {
            if (WorkspaceSwitchBlock() is string problem) throw new InvalidOperationException(problem);
            var trust = _workspaceTrust.Evaluate(root, _settings.LoadDiscoveredOmpExtensions);
            if (trust.Required && !trust.Trusted)
            {
                PublishTrust(trust);
                throw new OmpBridgeException(PompLanguage.Pick("이 작업 영역의 설정을 먼저 신뢰해 주세요.", "Trust the workspace configuration first."), BridgeFailureReasons.WorkspaceTrustRequired);
            }
        }

        /// <param name="currentLocked">The state still holds. Asked under _stateLock: a sign-out publishes its own from another thread.</param>
        private void AcpState(BridgeState state, string? message = null, string? reason = null, Func<bool>? currentLocked = null)
        {
            var payload = new BridgeStatePayload { State = state, Message = message, Reason = reason };
            lock (_stateLock)
            {
                if (currentLocked != null && !currentLocked()) return;
                _bridgeState = payload;
            }
            // The page ends with the state that was set last, whichever thread gets there first.
            if (!_ui.Post(UiMessageTypes.BridgeState, payload, UiDelivery.State, () => { lock (_stateLock) return ReferenceEquals(_bridgeState, payload); })) return;
            _providerSetup.BridgeStateChanged(state);
            if (IsAcp) ResourceBridgeStateChanged(state);
            PublishComputerState();
            PostHelloIfChanged();
            NotifyConversationChanged();
        }

        private async Task StartAcpAsync(bool restart, CancellationToken token, bool login = false, bool fresh = false)
        {
            // Before the wait: a start that was asked for before a sign-out opens no CLI after it.
            long signOuts;
            lock (_stateLock) signOuts = _acpSignOuts;
            bool SignedInLocked() => signOuts == _acpSignOuts;
            bool SignedOut() { lock (_stateLock) return !SignedInLocked(); }
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _disposeCts.Token);
            await _acpStart.WaitAsync(lifetime.Token).ConfigureAwait(false);
            var root = _recoveryRoot;
            string? savedId = null, movedId = null;
            AcpClient? client = null;
            AcpMcpServer? mcp = null;
            void Discard()
            {
                mcp?.Dispose();
                client?.Dispose();
                if (movedId != null) UndoAcpMove(root, savedId!, movedId);
            }
            try
            {
                if (SignedOut()) throw new InvalidOperationException(AcpSignedOut);
                if (!restart && ChatBridgeState != BridgeState.Stopped) return;
                if (restart) CloseAcp();
                lock (_stateLock)
                {
                    if (fresh) _managedInitialSession = null;
                    savedId = fresh ? null : (_managedInitialSession ?? _info.SessionId);
                }
                CancellationTokenSource old;
                AcpBtw? sideQuestion;
                lock (_stateLock)
                {
                    old = _epoch;
                    _epoch = new CancellationTokenSource();
                    sideQuestion = DetachAcpBtwLocked();
                    _workingDirectory = root;
                    _recoveryStatus = "restoring";
                    _sessionSwitchUncertain = true;
                    _managedInitialTranscriptReady = false;
                    _info = new SessionInfoPayload { WorkingDirectory = root, SessionId = savedId, RecoveryStatus = _recoveryStatus };
                }
                Cancel(old);
                CancelAcpBtw(sideQuestion);
                _gate.ResetSession();
                AcpState(BridgeState.Starting, currentLocked: SignedInLocked);
                var current = await ResolveWorkspaceRootAsync(Path.GetFullPath(_environment.DataDirectory), lifetime.Token).ConfigureAwait(false);
                if (!string.Equals(NormalizePath(current), NormalizePath(root), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 바뀌었어요.", "The workspace changed."));
                RequireAcpWorkspace(root);
                InitializeKnowledge(root);
                if (_partner.Kind == "team") AcpTeam(_partner.Id!);
                var role = CurrentAcpRole();
                client = new AcpClient(_options.AcpLauncher ?? _processLauncher, _logger, _options.AntigravityCliLocator);
                var projection = new AcpProjection(this, client, savedId != null);
                client.Update += projection.Update;
                client.Permission = projection.RequestPermissionAsync;
                mcp = AcpChatTools(client, root);
                lock (_stateLock)
                {
                    // From here on a sign-out finds this client and closes it.
                    if (!SignedInLocked()) throw new InvalidOperationException(AcpSignedOut);
                    _acpClient = client;
                    _acpMcp = mcp;
                    _acpProjection = projection;
                }
                lifetime.Token.ThrowIfCancellationRequested();
                if (savedId != null && !IsAcpId(savedId)) throw new InvalidOperationException(RoleChanged);
                if (restart)
                {
                    _ui.ClearTranscript();
                    _ui.Post(UiMessageTypes.SessionNewResult, new SessionNewResultPayload { Status = "completed" }, UiDelivery.State);
                }
                await RestoreAcpPrefixAsync(root, savedId, lifetime.Token).ConfigureAwait(false);
                CheckApprovedMcpLaunch(root);
                _runningMcpFiles = McpFiles();
                IReadOnlyList<JObject> McpServers(bool allowHttp, bool allowSse)
                {
                    // An edit is noted after it is written: one noted before this is in what the CLI gets.
                    lock (_stateLock) _mcpEditedDuringLaunch = false;
                    return AcpExternalMcpServers(allowHttp, allowSse);
                }
                // Not while the outcome of a message to another tab is on its way: it is addressed to the old conversation.
                bool Replace() => restart && !(RelayHost?.LiveFor(root, savedId!).Count > 0) && OnlyPompHasAcp(root, savedId!);
                try
                {
                    await client.OpenAsync(root, savedId?.Substring(AcpPrefix.Length), login, mcp, lifetime.Token,
                        extraMcpServers: McpServers, replaceMissing: Replace).ConfigureAwait(false);
                }
                catch (AcpRpcException missing) when (client.SessionMissing && OnlyPompHasAcp(root, savedId!))
                {
                    ShowAcpWithoutCli(root, savedId!, missing.Message, SignedInLocked, lifetime.Token);
                    return;
                }
                var id = AcpPrefix + client.SessionId;
                var moved = savedId != null && savedId != id;
                if (string.IsNullOrWhiteSpace(client.SessionId) || id.Length > 256 || id.Any(char.IsControl) || (moved && !client.SessionMissing))
                    throw new InvalidOperationException(PompLanguage.Pick("Antigravity 대화 ID가 올바르지 않아요.", "Invalid Antigravity session ID."));
                await ConfigureAcpModelAsync(client, _explicitInitialModel ? null : role, _acpInitialModel, lifetime.Token).ConfigureAwait(false);
                _acpInitialModel = null;
                if (moved)
                {
                    movedId = id;
                    MoveAcp(root, savedId!, id);
                }
                ShowPendingAcpPrefix(client);
                projection.EndReplay();
                ShowAcpRelays(all: true);
                if (savedId != null) RememberAcpActivity(client, root, id);
                var meter = new AcpMeter(client, mcp, PreviewAcpBrief(client, id, AcpMode()), projection.ReplayedBrief, resumed: false);
                var savedTitle = _tabs.GetAcpTitle(root, id);
                lock (_stateLock)
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    if (!SignedInLocked() || !ReferenceEquals(client, _acpClient)) throw new InvalidOperationException(AcpSignedOut);
                    if (moved)
                    {
                        // As a branch: the same tab and partner go on with another id.
                        _managedInitialSession = null;
                        _newConversationPartner = CopyPartner(_partner);
                        movedId = null;
                    }
                    _sessionSwitchUncertain = false;
                    _managedInitialTranscriptReady = true;
                    _chatEngineSettled = true;
                    _info.SessionId = id;
                    if (!string.IsNullOrWhiteSpace(savedTitle)) _info.SessionName = savedTitle;
                    _info.RecoveryStatus = _recoveryStatus = "ready";
                    meter.SetPrefix(AcpBranchPrompt(client, ""));
                    projection.Meter = meter;
                    ResetAcpModeLocked(client);
                    _acpMode!.DefaultPersistent = savedId == null && ModePolicy.DefaultPersistent;
                }
                EnsureComputerOwner();
                ConversationObserved(id);
                KnowledgeSessionObserved(id);
                _isolationResults?.SetContext(root, id);
                PublishAcpInfo();
                AcpState(BridgeState.Running, currentLocked: () => ReferenceEquals(client, _acpClient));
                PublishAgentsState();
                PublishRestoredRelayStates();
                if (moved) EndAcpMove(root, savedId!, id);
                MonitorAcpAsync(client).Forget(_logger, "Antigravity ACP connection");
            }
            // Whatever fails after a sign-out fails because of it. The start ends as the sign-out left it.
            catch (Exception ex) when ((ex is OperationCanceledException && lifetime.IsCancellationRequested) || SignedOut())
            {
                Discard();
                CloseAcp();
                if (!_disposeCts.IsCancellationRequested)
                {
                    // As for an omp engine that is not coming: the page must not show a restore nobody carries on.
                    PublishRecovery("failed", PompLanguage.Pick("연결되지 않아 이전 대화를 확인하지 못했어요. 기록은 유지했습니다.",
                        "Not connected, so the previous conversation could not be confirmed. Its displayed history was kept."), () => _recoveryStatus == "restoring");
                    AcpState(BridgeState.Stopped, SignedOut() ? AcpSignedOut : null);
                }
                if (ex is OperationCanceledException && lifetime.IsCancellationRequested) throw;
            }
            catch (Exception ex)
            {
                Discard();
                AcpFailed(ex);
                // Signed out while the failure was being reported.
                if (SignedOut()) AcpState(BridgeState.Stopped, AcpSignedOut);
            }
            finally { _acpStart.Release(); }
        }

        /// <summary>
        /// Whether POMP's own records are the whole conversation: a branch, requests the CLI was not given or messages to other tabs, and
        /// nothing that says the CLI was ever prompted. agy drops such a session when it exits. Any other one that is missing took answers
        /// with it, or was never this workspace's.
        /// </summary>
        private bool OnlyPompHasAcp(string root, string session)
        {
            var saved = _tabs.ReadAcpMeta(root);
            var relaysKept = File.Exists(AcpRelayPath(root, session));
            lock (_stateLock)
            {
                // Kept but not read: they must not be left behind.
                if (relaysKept && _acpRelays.Count == 0 || !relaysKept && _pendingAcpPrefix == null) return false;
                var known = _pendingAcpPrefix?.OfType<JObject>().Select(ReadAcpExchange).ToList() ?? new List<AcpExchange>();
                var users = known.Sum(AcpUsers);
                if (_acpRelays.Exists(relay => relay.Told || relay.After > users)) return false;
                known.AddRange(_acpRelays.Where(relay => relay.IsRequest).Select(relay => ReadAcpExchange(relay.Details)));
                // The first question is noted before the CLI gets it, and every request that ends moves the time on to its last message.
                if (known.Count == 0 && saved.Sessions.TryGetValue(session, out var row) && row.Question != null) return false;
                var latest = known.SelectMany(exchange => exchange.Messages).Max(message => message.Timestamp);
                return !saved.ActivityUtc.TryGetValue(session, out var active) ||
                    latest is long time && active <= DateTimeOffset.FromUnixTimeMilliseconds(time).UtcDateTime;
            }
        }

        /// <summary>
        /// Opens a conversation whose empty CLI session is gone, as it was kept and under its own id: whoever opens a tab checks that id.
        /// It has no CLI until the user restarts it, and then goes on in a new session.
        /// </summary>
        private void ShowAcpWithoutCli(string root, string id, string message, Func<bool> signedInLocked, CancellationToken token)
        {
            CloseAcp();
            JArray? prefix;
            lock (_stateLock) { prefix = _pendingAcpPrefix; _pendingAcpPrefix = null; }
            if (prefix != null) ShowAcpPrefix(root, id, prefix, token);
            ShowAcpRelays(all: true);
            var title = _tabs.GetAcpTitle(root, id);
            SessionInfoPayload info;
            lock (_stateLock)
            {
                token.ThrowIfCancellationRequested();
                if (!signedInLocked()) throw new InvalidOperationException(AcpSignedOut);
                _sessionSwitchUncertain = false;
                _managedInitialTranscriptReady = true;
                _chatEngineSettled = true;
                info = _info = CloneInfo(_info);
                if (!string.IsNullOrWhiteSpace(title)) info.SessionName = title;
                info.RecoveryStatus = _recoveryStatus = "ready";
            }
            ConversationObserved(id);
            KnowledgeSessionObserved(id);
            _isolationResults?.SetContext(root, id);
            PostSessionInfo(info);
            AcpState(BridgeState.Failed, message, currentLocked: signedInLocked);
            PublishAgentsState();
            PublishRestoredRelayStates();
        }

        /// <summary>Copies all that POMP keeps of a conversation to its new CLI session and shows it under that id. The original stays until the tab names the new one.</summary>
        private void MoveAcp(string root, string from, string to)
        {
            foreach (var (source, copy) in new[] { (AcpPrefixPath(root, from), AcpPrefixPath(root, to)), (AcpRelayPath(root, from), AcpRelayPath(root, to)) })
            {
                if (!File.Exists(source)) continue;
                var saved = PompJson.ParseObject(File.ReadAllText(source));
                saved["sessionId"] = to;
                AtomicFile.WriteAllText(copy, saved.ToString(Formatting.None));
            }
            CopyBasketChoices(root, from, to);
            if (_tabs.GetAcpTitle(root, from) is string title) _tabs.SetAcpTitle(root, to, title);
            SessionInfoPayload info;
            lock (_stateLock)
            {
                info = _info = CloneInfo(_info);
                info.SessionId = to;
                // What waits goes along. ConversationObserved publishes the queue under the new id once the move is final.
                if (_queueSession == from) _queueSession = to;
            }
            PostSessionInfo(info);
        }

        private void UndoAcpMove(string root, string from, string to)
        {
            var restoredQueue = false;
            lock (_stateLock)
            {
                _info = CloneInfo(_info);
                _info.SessionId = from;
                if (_queueSession == to) { _queueSession = from; restoredQueue = true; }
            }
            if (restoredQueue) PublishChatQueue();
            try { DeleteAcpHistoryFiles(root, to); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _logger.Warn("A copy of the Antigravity conversation was left behind: " + ex.Message); }
        }

        /// <summary>The conversation goes on under its new id: outcomes kept for the old one are its own, and nothing is kept twice.</summary>
        private void EndAcpMove(string root, string from, string to)
        {
            foreach (var update in RelayHost?.TakeBacklog(root, from) ?? Array.Empty<RelayUpdate>())
                if (!PostRelayUpdate(to, update)) RelayUndelivered?.Invoke(root, to, update);
            // Until the tab names the new id on disk, the old one is what opens next time.
            var tabs = _tabs.Read(root);
            if (tabs.Main != to && !tabs.Conversations.Exists(tab => tab.SessionId == to)) return;
            try { DeleteAcpHistoryFiles(root, from); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _logger.Warn("The original of the moved Antigravity conversation was left behind: " + ex.Message); }
        }

        private async Task MonitorAcpAsync(AcpClient client)
        {
            Exception? failure = null;
            try { await client.Completion.ConfigureAwait(false); }
            catch (Exception ex) { failure = ex; }
            await _acpStart.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposeCts.IsCancellationRequested || !ReferenceEquals(_acpClient, client)) return;
                failure ??= new IOException(PompLanguage.Pick("Antigravity CLI 연결이 끊어졌어요.", "Antigravity CLI disconnected."));
                if (IsAcp) AcpFailed(failure);
                else
                {
                    bool stopGoal;
                    lock (_stateLock) stopGoal = _goalRecipient.Antigravity;
                    if (stopGoal) _goalRunner?.Stop(PompLanguage.Pick("연결이 끊겨서 목표 실행을 중지했어요.", "Goal execution stopped because the connection was lost."));
                    // Keep the selected provider. Never resend a failed or subsequent request to the native model.
                    PostNotice("error", failure.Message);
                    ReleaseAcpSelection(failure.Message);
                }
            }
            finally { _acpStart.Release(); }
        }

        private void AcpFailed(Exception failure)
        {
            if (failure is AcpRpcException { Code: -32000 }) _options.AcpCatalog.Forget();
            var message = failure.Message;
            _goalRunner?.Stop(PompLanguage.Pick("연결이 끊겨서 목표 실행을 중지했어요.", "Goal execution stopped because the connection was lost."));
            CloseAcp(message);
            SessionInfoPayload info;
            lock (_stateLock)
            {
                _sessionSwitchUncertain = true;
                info = _info = CloneInfo(_info);
                info.RecoveryStatus = _recoveryStatus = "failed";
                info.RecoveryMessage = message;
            }
            PostSessionInfo(info);
            AcpState(BridgeState.Failed, message, (failure as OmpBridgeException)?.Reason);
        }

        /// <param name="release">Antigravity is no longer this conversation's chat model. Else a lost CLI stays selected until the user chooses a new recipient.</param>
        private void CloseAcp(string? error = null, bool release = false, string? reason = null)
        {
            AcpClient? client; AcpMcpServer? mcp; AcpRun? run;
            bool selected, refused = false;
            lock (_stateLock)
            {
                client = _acpClient; _acpClient = null;
                mcp = _acpMcp; _acpMcp = null;
                run = _acpRun; _acpRun = null;
                // Whether the running exchange is this conversation's: read before the selection goes.
                selected = AcpSelected;
                // Lost, signed out or restarted before its run began: the turn ends as refused and its text returns to the composer
                // (EndTurn). The send's token ends with the connection, so the sender would take the exchange for one the user stopped.
                if (_acpRecording is { } open && _turns.TryGetValue(open.Messages[0].BubbleId, out var turn) && !turn.Submitted && !UserStoppedLocked(turn))
                {
                    DropAcpExchangeLocked();
                    refused = true;
                }
                // CancelEpoch can synchronously finish a sender. Decide its outcome before releasing the lock;
                // whichever path removes the turn first must return the same draft or queued item.
                if (!_disposeCts.IsCancellationRequested)
                    foreach (var pending in _turns.Values)
                        if ((IsAcp || pending.Acp) && !pending.Submitted && !UserStoppedLocked(pending))
                            pending.Refusal ??= error ?? reason ?? AcpSignedOut;
                if (release)
                {
                    _acpBoundSession = null;
                    _acpDisplayModel = null;
                    _acpDisplayThinking = null;
                    _acpDisplayUsage = null;
                }
                ResetAcpModeLocked(null, selected && !release ? AcpModeForModel(_acpMode) : null);
                _acpProjection = null;
            }
            if (refused) SaveAcpRelays();
            RevokeAcpDesktop();
            if (IsAcp) CancelEpoch();
            Cancel(run?.Stop);
            if (run != null)
            {
                // A request being handed over: whether the CLI got it is known only once that settles. Stop is cancelled, so nothing
                // more goes out; disposing the client first could hide a request that did.
                run.HandOver?.Wait(AcpHandOverLimit);
                lock (_stateLock) if (!run.Sent) KeepUnsentAcpLocked(client!, run);
            }
            client?.Dispose();
            mcp?.Dispose();
            var status = error == null ? "aborted" : "error";
            if (run != null) run.Projection.Finish(run.Turn, error == null ? "cancelled" : "error", error, run.OutputTokens, run.GenerationMs);
            if (!IsAcp)
            {
                if (run != null)
                {
                    // Also when the selection was released: the journal keeps the request and the reply so far, for a reload and for "continue".
                    if (selected) SaveAcpExchange(run.Turn, status);
                    EndAcpTurn(run.Turn, status, error == null ? null : new UiErrorInfo { Code = "connection_lost", Message = error, Retryable = true });
                }
                return;
            }
            // No omp journal keeps an ACP-only conversation: what the CLI was not given is kept here, with how it ended.
            if (run is { Sent: false }) SaveAcpExchange(run.Turn, status);
            _dispatcher.CancelAll();
            SetStreaming(false);
            EndAllTurns(status, error == null ? null : new UiErrorInfo { Code = "connection_lost", Message = error, Retryable = true });
        }

        /// <summary>The run ended before the CLI got anything (its team was still working, its settings failed): the next request carries the earlier conversation.</summary>
        private void KeepUnsentAcpLocked(AcpClient client, AcpRun run)
        {
            if (_acpContext.Text == null && _acpContext.Client == client.SessionId) _acpContext.Text = run.Context;
            if (_acpRecording?.Messages[0].BubbleId == run.Turn.PromptId) _acpRecording.Unsent = true;
        }

        private void PublishAcpInfo()
        {
            var client = _acpClient;
            if (client != null) PublishAcpUsage(client, configurationChanged: true);
            PostHelloIfChanged();
            PublishComputerState();
        }

        private void PublishAcpUsage(AcpClient client, bool configurationChanged = false)
        {
            SessionInfoPayload info;
            var changedUltra = RefreshAcpUltra(client);
            bool changedMode = false;
            lock (_stateLock)
            {
                if (!ReferenceEquals(client, _acpClient) || _recoveryStatus != "ready" || _acpProjection?.Meter == null) return;
                var state = client.ContextState();
                var model = state.Model;
                if (_acpRun == null && _acpModeModel != model.Id)
                {
                    changedMode = _acpMode?.Mode != "normal";
                    ResetAcpModeLocked(client, AcpModeForModel(_acpMode));
                }
                var thinking = _acpRun?.NormalThinking ?? client.Thinking;
                var usage = _acpProjection.Meter.Usage(state);
                if (!configurationChanged && !changedUltra && ReferenceEquals(IsAcp ? _info.ContextUsage : _acpDisplayUsage, usage) &&
                    ReferenceEquals(IsAcp ? _info.Model : _acpDisplayModel, model)) return;
                info = _info = CloneInfo(_info);
                if (IsAcp)
                {
                    info.Model = model;
                    info.ThinkingLevel = thinking;
                    info.ContextUsage = usage;
                }
                else
                {
                    _acpDisplayModel = model;
                    _acpDisplayThinking = thinking;
                    _acpDisplayUsage = usage;
                }
            }
            if (configurationChanged)
            {
                _options.AcpCatalog.Update(client.Models);
                VerifyAcpCatalog();
            }
            if (changedMode) RefreshAcpBrief();
            PostSessionInfo(info);
        }

        private static async Task ConfigureAcpModelAsync(AcpClient client, AgentRole? role, string? selected, CancellationToken token)
        {
            var model = AgentRoster.IsAcpWorkerModel(role?.Model) ? role!.Model!.Substring(AcpRolePrefix.Length) : selected;
            if (AcpCatalog.IsOrchestratorPreset(model)) model = null;
            if ((string.IsNullOrEmpty(model) || model == "default") && AcpCatalog.IsOrchestratorPreset(client.Model.Id))
                model = client.Models.OfType<JObject>().Select(m => m.GetString("id")).FirstOrDefault(id => !string.IsNullOrEmpty(id) && id != "default");
            if (!string.IsNullOrEmpty(model) && model != "default" && model != client.Model.Id)
                await client.SetModelAsync(model!, token).ConfigureAwait(false);
            var level = role?.ThinkingLevel;
            if (!string.IsNullOrEmpty(level) && level is not ("inherit" or "default" or "auto") && level != client.Thinking &&
                client.ThinkingLevels.Values<string>().Contains(level, StringComparer.OrdinalIgnoreCase))
                await client.SetThinkingAsync(level!, token).ConfigureAwait(false);
        }

        private sealed class AcpRun
        {
            internal AcpRun(TurnState turn, AcpProjection projection, AcpEditGate gate, PompModePayload mode,
                string? thinking, bool proposals, CancellationToken epoch, CancellationToken disposed)
            {
                Turn = turn;
                Projection = projection;
                Gate = gate;
                Mode = mode;
                NormalThinking = thinking;
                Proposals = proposals;
                Stop = CancellationTokenSource.CreateLinkedTokenSource(epoch, disposed);
            }
            internal readonly AcpEditGate Gate;
            internal readonly DesktopSlot Desktop = new DesktopSlot();
            internal readonly PompModePayload Mode;
            internal readonly bool Proposals;
            internal readonly string? NormalThinking;
            internal string? Effort;
            internal readonly long StartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            internal readonly Dictionary<string, WorkerTask> Jobs = new Dictionary<string, WorkerTask>();
            internal WorkerAssignment[]? Team;
            internal AgentTeam? TeamInfo;
            internal WorkerAssignment[]? Workers;
            internal AcpToolPolicy RolePolicy = AcpToolPolicy.All;
            internal string? Limit, Plan;
            internal Task<string?>? PendingChoice;
            internal bool Deciding, Declined, Prompting, TeamStarted, TeamSucceeded;
            // What this request carries besides its own text, and whether it went out: only then does the CLI know it.
            internal bool Sent;
            /// <summary>Set once the request is being handed to the CLI; completes when <see cref="Sent"/> is final.</summary>
            internal Task? HandOver;
            internal string? Context;
            internal List<AcpRelay>? Relays;
            internal long? Tokens;
            internal long Estimate;
            internal long LastTokenPostTick;
            // Both are read under _stateLock. Workers bill their own sessions, so the CLI's count never includes them.
            internal long WorkerTokens => Jobs.Values.Sum(j => j.BudgetTokens);
            internal long? DisplayTokens
            {
                get
                {
                    var main = Tokens ?? (Estimate > 0 ? Estimate : (long?)null);
                    var workers = WorkerTokens;
                    return main == null && workers == 0 ? (long?)null : (main ?? 0) + workers;
                }
            }
            internal readonly AcpBrief Brief = new AcpBrief();
            internal Timer? Deadline;
            internal CancellationTokenSource? Sleep;
            internal readonly TurnState Turn;
            internal readonly AcpProjection Projection;
            internal long? OutputTokens;
            internal double? GenerationMs;

            internal void RecordUsage(JObject result)
            {
                OutputTokens = AcpUsage.Output(result);
                GenerationMs = AcpUsage.Duration(result);
                var tokens = AcpUsage.TurnTokens(result);
                Tokens = tokens ?? Tokens ?? OutputTokens;
            }

            internal readonly CancellationTokenSource Stop;
            // session/prompt doubles as steer. Do not start the next queued turn until all these calls settle.
            internal int Pending = 1;
            internal string Reason = "end_turn";
            internal UiErrorInfo? Failure;
        }

        private CancellationToken AcpTurnToken(AcpClient client)
        {
            lock (_stateLock)
                return ReferenceEquals(client, _acpClient) && _acpRun is { Prompting: true } && !_acpRun.Turn.StopRequested && !_sessionSwitchUncertain
                    ? _acpRun.Stop.Token : new CancellationToken(true);
        }

        private void CancelAcpPrompt()
        {
            AcpRun? run;
            lock (_stateLock) run = _acpRun;
            Cancel(run?.Stop);
        }

        private static JArray AcpContent(string body)
        {
            var content = new JArray(new JObject { ["type"] = "text", ["text"] = body });
            if (Pomp.Transport.NdjsonWriter.Encode(new JObject { ["prompt"] = content }).Length > MaxPromptFrameBytes)
                throw new ArgumentException(PompLanguage.Pick("메시지가 너무 커요.", "Message is too large."));
            return content;
        }

        private Task StartAcpPromptAsync(TurnState turn, string body, CancellationToken epoch, CancellationToken token)
        {
            var client = _acpClient ?? throw new InvalidOperationException(PompLanguage.Pick(
                "Antigravity 연결이 끊어졌어요. 사용할 모델을 다시 선택해 주세요.", "Antigravity disconnected. Select a model again."));
            RequireAcpWorkspace(ConversationRoot);
            var role = turn.Team == null ? (IsAcp ? CurrentAcpRole() : SelectedAcpPartner()) ?? throw new InvalidOperationException(RoleChanged) : null;
            if (turn.Team != null && !PromptDisplay.IsReadOnlyRequest(body)) RefuseInReviewOnlyWorkspace();
            var proposals = !turn.ReadOnly && !_unattended && QuestionsEnabled;
            AcpRun run;
            lock (_stateLock)
            {
                token.ThrowIfCancellationRequested();
                if (_acpClient != client || _acpMode == null || _acpRun != null || !_turns.ContainsKey(turn.PromptId)) throw new OperationCanceledException();
                if (_acpMode.DefaultPersistent) _acpMode = AcpMode();
                if (_acpMode is { HasPersistent: true, Phase: "expired" or "limited" })
                    throw new InvalidOperationException(PompLanguage.Pick("Persistent를 껐다가 다시 켜세요.", "Turn Persistent off and then back on."));
                run = new AcpRun(turn, _acpProjection!, _acpMcp!.EditGate!, _acpMode, client.Thinking, proposals, epoch, _disposeCts.Token)
                {
                    RolePolicy = AcpToolPolicy.FromRole(role),
                };
            }
            JArray content;
            try
            {
                // Resolve once before publishing the run. A steer shares this effort and the same restoration.
                run.Effort = AcpEffort(run.Mode, run.NormalThinking, client.ThinkingLevels, body);
                var header = AcpMainPrompt(client, role, turn.Team, _info.SessionId!, run.Mode, proposals, run.Brief, run);
                run.Brief.Total = EstimateTokens(header);
                content = AcpContent(WithAcpRelays(header, out run.Relays) + AcpBranchPrompt(client, body));
                lock (_stateLock)
                {
                    token.ThrowIfCancellationRequested();
                    if (_acpClient != client || !_turns.ContainsKey(turn.PromptId)) throw new OperationCanceledException();
                    // Put back when the CLI does not get this request.
                    run.Context = _acpContext.Text;
                    _acpContext.Text = null;
                    if (!proposals) run.Gate.Permit();
                    _acpRun = run;
                    turn.Submitted = true;
                    if (run.Mode.HasPersistent)
                        ArmAcpDeadlineLocked(run, run.StartedAt + run.Mode.DurationMinutes!.Value * 60000L);
                }
            }
            catch { run.Stop.Dispose(); throw; }
            SetStreaming(true);
            AcpPhase(run, "running");
            CompleteAcpPromptAsync(client, run, content).Forget(_logger, "Antigravity ACP turn");
            return Task.CompletedTask;
        }

        private const long AcpDeadlineMaxStepMs = 86_400_000L; // 24h step avoids 32-bit int overflow for multi-day Persistent runs (up to 30 days).

        private void ArmAcpDeadlineLocked(AcpRun run, long deadlineMs)
        {
            run.Deadline?.Dispose();
            var remaining = deadlineMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (remaining <= 0)
            {
                run.Deadline = new Timer(_ => LimitAcpRun(run, "expired"), null, 0, Timeout.Infinite);
                return;
            }
            var step = Math.Min(remaining, AcpDeadlineMaxStepMs);
            run.Deadline = new Timer(_ => OnAcpDeadlineTick(run, deadlineMs), null, step, Timeout.Infinite);
        }

        private void OnAcpDeadlineTick(AcpRun run, long deadlineMs)
        {
            bool expired;
            lock (_stateLock)
            {
                if (run != _acpRun || run.Stop.IsCancellationRequested || run.Limit != null) return;
                var remaining = deadlineMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                expired = remaining <= 0;
                if (!expired) ArmAcpDeadlineLocked(run, deadlineMs);
            }
            if (expired) LimitAcpRun(run, "expired");
        }

        private bool SteerAcpPrompt(TurnState turn, string message, string steerId)
        {
            RequireAcpWorkspace(ConversationRoot);
            var content = AcpContent(message);
            AcpRun run; AcpClient client;
            lock (_stateLock)
            {
                if (_acpClient == null || _acpRun?.Turn != turn || !_acpRun.Prompting || _acpRun.Stop.IsCancellationRequested) return false;
                client = _acpClient; run = _acpRun; run.Pending++;
            }
            Cancel(run.Sleep);
            run.Projection.AddSteer(turn, message, steerId);
            CompleteAcpPromptAsync(client, run, content, steer: true).Forget(_logger, "Antigravity ACP steer");
            return true;
        }

        private async Task CompleteAcpPromptAsync(AcpClient client, AcpRun run, JArray content, bool steer = false)
        {
            string reason;
            UiErrorInfo? error = null;
            try
            {
                if (!steer)
                {
                    if (run.Effort != null && run.Effort != run.NormalThinking)
                    {
                        run.Stop.Token.ThrowIfCancellationRequested();
                        // Stop must not discard an in-flight config reply: the CLI may already have applied it.
                        await client.SetThinkingAsync(run.Effort, CurrentEpochToken()).ConfigureAwait(false);
                        run.Stop.Token.ThrowIfCancellationRequested();
                    }
                    if (run.Team != null && !run.Proposals)
                    {
                        var reports = await AcpTeamReportsAsync(run, run.Stop.Token).ConfigureAwait(false);
                        content.Add(new JObject { ["type"] = "text", ["text"] = reports });
                    }
                    run.Stop.Token.ThrowIfCancellationRequested();
                    if (run.Team != null && Pomp.Transport.NdjsonWriter.Encode(new JObject { ["prompt"] = content }).Length > MaxPromptFrameBytes)
                        throw new ArgumentException(PompLanguage.Pick("메시지가 너무 커요.", "Message is too large."));
                    run.Projection.BeginPrompt(content, run.Brief);
                    lock (_stateLock) run.Prompting = true;
                }
                // Steers can return a copy of the original prompt's running total. They are not new turns.
                var result = await (steer ? client.PromptAsync(content, run.Stop.Token) : HandOverAcpPrompt(client, run, content)).ConfigureAwait(false);
                reason = result.GetString("stopReason") ?? "end_turn";
                if (reason != "end_turn" && reason != "cancelled")
                    error = new UiErrorInfo { Code = reason, Message = PompLanguage.Pick("Antigravity 응답이 중단됐어요: ", "Antigravity stopped the reply: ") + reason };
            }
            catch (OperationCanceledException) when (run.Stop.IsCancellationRequested) { reason = "cancelled"; }
            catch (Exception ex)
            {
                if (ex is AcpRpcException { Code: -32000 }) _options.AcpCatalog.Forget();
                reason = "error";
                error = new UiErrorInfo { Code = "acp_prompt_failed", Message = ex.Message, Retryable = false };
            }
            bool current;
            Task<string?>? pendingChoice;
            lock (_stateLock)
            {
                if (reason != "end_turn") run.Reason = reason;
                run.Failure ??= error;
                if (--run.Pending != 0) return;
                current = _acpRun == run;
                if (current && !run.Sent) KeepUnsentAcpLocked(client, run);
                run.Prompting = false;
                pendingChoice = run.PendingChoice;
                run.PendingChoice = null;
                run.Deadline?.Dispose();
                run.Gate.Revoke();
                // With proposals, a failed run_team call is a tool result. The coordinator
                // can still return a normal end_turn, which must not turn a failed team green.
                if (run.Team != null && !run.TeamSucceeded && !run.Declined && !run.Stop.IsCancellationRequested &&
                    !run.Turn.StopRequested && run.Reason == "end_turn")
                {
                    run.Reason = "error";
                    run.Failure ??= run.TeamStarted
                        ? new UiErrorInfo { Code = "acp_team_failed", Message = PompLanguage.Pick("팀 실행을 완료하지 못했어요.", "The team run did not finish.") }
                        : new UiErrorInfo { Code = "acp_team_skipped", Message = PompLanguage.Pick("Antigravity가 팀 실행을 요청하지 않았어요.", "Antigravity did not request the team run.") };
                }
            }
            var aborted = run.Stop.IsCancellationRequested || run.Turn.StopRequested || run.Reason == "cancelled";
            Cancel(run.Stop);
            await DrainAcpTasksAsync(run).ConfigureAwait(false);
            if (pendingChoice != null)
            {
                try { await pendingChoice.ConfigureAwait(false); }
                catch (Exception) { }
            }
            if (current && run.NormalThinking != null && run.Effort != run.NormalThinking && client.Thinking != run.NormalThinking)
            {
                try { await client.SetThinkingAsync(run.NormalThinking, CurrentEpochToken()).ConfigureAwait(false); }
                catch (Exception ex) { PostNotice("error", PompLanguage.Pick("이전 추론 수준을 복원하지 못했어요: ", "Could not restore thinking level: ") + ex.Message); }
            }
            lock (_stateLock)
                if (run.Mode is { HasPersistent: true, TokenLimit: > 0 } && run.DisplayTokens >= run.Mode.TokenLimit) run.Limit ??= "limited";
            AcpPhase(run, run.Limit ?? (aborted ? "cancelled" : run.Failure == null ? "completed" : "error"));
            bool claimed;
            lock (_stateLock)
            {
                claimed = _acpRun == run;
                if (claimed) _acpRun = null;
            }
            // Cancelled above, and no longer reachable as the current run. Never dispose it inside the lock: on .NET Framework that waits
            // for a cancellation of the epoch that is running this source's callbacks, and those take the lock.
            run.Stop.Dispose();
            if (!claimed) return;
            // The run is claimed: a sign-out or a lost CLI from here on finds no run to close, so only this call can end its turn,
            // whatever becomes of the client and of the bookkeeping below.
            var status = aborted ? "aborted" : run.Failure == null ? "completed" : "error";
            try
            {
                run.Projection.Finish(run.Turn, aborted ? "cancelled" : run.Reason, run.Failure?.Message, run.OutputTokens, run.GenerationMs);
                RestoreAcpMode();
                PublishAcpInfo();
                bool open;
                lock (_stateLock) open = _turns.ContainsKey(run.Turn.PromptId);
                // An omp engine that exits right now ends the turn itself; its conversation still gets the exchange. So does a lost CLI
                // for a request it was not given.
                if (open || !IsAcp || !run.Sent)
                {
                    SaveAcpExchange(run.Turn, status);
                    if (IsAcp) RememberAcpActivity(client, ConversationRoot, AcpPrefix + client.SessionId);
                }
            }
            finally { EndAcpTurn(run.Turn, status, aborted ? null : run.Failure); }
        }

        private static readonly TimeSpan AcpHandOverLimit = TimeSpan.FromSeconds(2);

        /// <summary>Gives the CLI the run's request. <see cref="CloseAcp"/> waits until it is known whether that went out.</summary>
        private Task<JObject> HandOverAcpPrompt(AcpClient client, AcpRun run, JArray content)
        {
            var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_stateLock)
            {
                // Closed meanwhile: nothing goes to a CLI that is no longer this conversation's.
                if (_acpRun != run) throw new OperationCanceledException();
                run.HandOver = settled.Task;
            }
            var prompt = client.PromptAsync(content, run.Stop.Token, run.RecordUsage, () =>
            {
                AcpPromptSent(client, run);
                settled.TrySetResult(true);
            });
            // Else it failed or was stopped before it went out.
            prompt.ContinueWith(_ => settled.TrySetResult(true), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return prompt;
        }

        private void AcpPromptSent(AcpClient client, AcpRun run)
        {
            lock (_stateLock)
            {
                run.Sent = true;
                // By the exchange, not by _acpRun: CloseAcp detaches the run and then waits for this.
                if (_acpRecording?.Messages[0].BubbleId != run.Turn.PromptId) return;
                _acpRecording.Sent = true;
                _acpKnown = (client.SessionId, _acpRecording.Id);
                ForgetUntoldAcpLocked();
            }
            AcpRelaysTold(run.Relays!);
        }

        private void EndAcpTurn(TurnState turn, string status, UiErrorInfo? error)
        {
            bool idle;
            // A conversation closed and reopened meanwhile can already run its next turn, also one of the omp model.
            lock (_stateLock) idle = _acpRun == null && _turns.Keys.All(prompt => prompt == turn.PromptId);
            try { if (idle) SetStreaming(false); }
            finally { EndTurn(turn.PromptId, status, error); }
        }

        /// <summary>How long a complete reply may wait for the end of its request before the chat says what holds it (AcpProjection.WatchHeldPrompt).</summary>
        internal static TimeSpan AcpHeldPromptDelay { get; set; } = TimeSpan.FromSeconds(30);

        private void RememberAcpActivity(AcpClient client, string root, string id)
        {
            DateTime? latest = null;
            DateTime? fallback;
            string? question;
            lock (_stateLock)
            {
                if (!ReferenceEquals(client, _acpClient) || _info.SessionId != id) return;
                for (var i = _acpTranscript.Count - 1; i >= 0 && latest == null; i--)
                {
                    var messages = _acpTranscript[i].Messages;
                    for (var j = messages.Count - 1; j >= 0; j--)
                        if (messages[j].Timestamp is long ms && ms > 0 && ms <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                        {
                            latest = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
                            break;
                        }
                }
                var before = client.BeforeLoadUtc;
                if (before.LastMessage is DateTime listed && (!latest.HasValue || listed > latest)) latest = listed;
                fallback = (_acpTranscript.Count == 0 ? before.Created : null) ?? before.Updated;
                question = _acpTranscript.FirstOrDefault()?.Messages.FirstOrDefault(m => m.Role == "user")?.Text;
            }
            _tabs.RememberAcpActivity(root, id, latest, fallback, RecentSessionStore.QuestionTitle(question));
        }

        /// <summary>The Antigravity conversation a list row names. Any conversation of the workspace may ask: all show the same list.</summary>
        internal string ResolveAcpHistory(JObject args)
        {
            var root = ConversationRoot;
            string? active;
            lock (_stateLock) active = _info.SessionId;
            if (args.GetString("id") is string id && string.Equals(NormalizePath(args.GetString("root")), NormalizePath(root), StringComparison.OrdinalIgnoreCase) &&
                _tabs.ListAcpSessions(root, active).Any(row => (string?)row["id"] == id)) return id;
            throw new InvalidOperationException(PompLanguage.Pick("이 작업 영역의 Antigravity 대화를 다시 선택해 주세요.", "Select an Antigravity session from this workspace again."));
        }

        internal void SetAcpName(string name)
        {
            SessionInfoPayload updated;
            string id;
            lock (_stateLock)
            {
                id = _info.SessionId ?? throw new InvalidOperationException(PompLanguage.Pick("대화가 준비되지 않았어요.", "The conversation is not ready."));
                updated = _info = CloneInfo(_info);
                updated.SessionName = name;
            }
            _tabs.SetAcpTitle(ConversationRoot, id, name);
            PostSessionInfo(updated);
            NotifyConversationChanged();
        }

        /// <summary>Keeps what the CLI reports, so that every conversation of the workspace can list it. A CLI that cannot list leaves the known rows.</summary>
        private async Task RefreshAcpSessionsAsync(string root)
        {
            if (_acpClient is not { } client) return;
            try
            {
                var listed = new Dictionary<string, ConversationTabStore.AcpSessionRow>(StringComparer.Ordinal);
                foreach (var item in (await client.WorkspaceSessionsAsync(CurrentEpochToken()).ConfigureAwait(false)).OfType<JObject>())
                {
                    // The store keeps milliseconds: anything finer would look like a change at every refresh.
                    DateTime? Time(string field) => RecentSessionStore.TimestampUtc(item[field]) is DateTime at ? at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMillisecond)) : (DateTime?)null;
                    var title = LimitPlanText(OneLine(item.GetString("title") ?? ""), 160);
                    listed[AcpPrefix + item.GetString("sessionId")] = new ConversationTabStore.AcpSessionRow
                    { Title = title.Length == 0 ? null : title, UpdatedUtc = Time("updatedAt"), LastMessageUtc = Time("lastMessageAt") };
                }
                if (ReferenceEquals(client, _acpClient)) _tabs.RememberAcpSessions(root, listed);
            }
            catch (Exception ex) when (!_disposeCts.IsCancellationRequested) { _logger.Warn("Could not refresh the Antigravity conversations: " + ex.Message); }
        }

        /// <summary>
        /// A list command from an Antigravity conversation, or for one. The row's kind decides how it is carried out, not the conversation that asks.
        /// </summary>
        private async Task HandleAcpHistoryAsync(JObject args, Func<string, string, bool>? ownedElsewhere,
            Func<string, string, string, CancellationToken, Task<bool>>? renameElsewhere)
        {
            var root = ConversationRoot;
            string? error = null, preview = null;
            try
            {
                var action = args.GetString("action") ?? "refresh";
                var targetId = args.GetString("id");
                if (action == "rename")
                {
                    var name = args.GetString("name");
                    if (name == null || name.Any(char.IsControl) || (name = name.Trim()).Length < 1 || name.Length > 120)
                        throw new ArgumentException(PompLanguage.Pick("세션 이름이 올바르지 않아요.", "The session name is invalid."));
                    if (targetId == null)
                    {
                        if (args.GetString("sessionId") is string reqId && reqId != ConversationId)
                            throw new InvalidOperationException(PompLanguage.Pick("다른 대화로 바뀌었어요.", "Switched to another conversation."));
                        SetAcpName(name);
                    }
                    else if (!IsAcpId(targetId))
                    {
                        var store = new RecentSessionStore(_environment.DataDirectory, root);
                        var target = await Task.Run(() => store.ResolveForRename(args.GetString("root") ?? "", targetId, args.GetString("sessionId") ?? "", null, null, null), _disposeCts.Token).ConfigureAwait(false);
                        if (renameElsewhere == null || !await renameElsewhere(target.SessionId, target.Path, name, _disposeCts.Token).ConfigureAwait(false))
                            await Task.Run(() => store.RenameOffline(target.Path, target.SessionId, name), _disposeCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        var resolved = ResolveAcpHistory(args);
                        if (resolved == ConversationId) SetAcpName(name);
                        else if (renameElsewhere == null || !await renameElsewhere(resolved, "", name, _disposeCts.Token).ConfigureAwait(false))
                            _tabs.SetAcpTitle(root, resolved, name);
                    }
                }
                else if (action == "delete" && targetId != null && !IsAcpId(targetId))
                    await DeleteRecentSessionAsync(new RecentSessionStore(_environment.DataDirectory, root), args, root, null, _disposeCts.Token, ownedElsewhere).ConfigureAwait(false);
                else if (action == "delete")
                {
                    var resolved = ResolveAcpHistory(args);
                    if (ownedElsewhere?.Invoke(resolved, "") == true) throw new SessionDeletionException(OpenElsewhere);
                    _tabs.HideAcpSession(root, resolved);
                    var clearedQueue = false;
                    lock (_stateLock)
                    {
                        if (_queueSession == resolved)
                        {
                            _chatQueue.Clear();
                            _queueSession = null;
                            _queueReason = null;
                            _queuePaused = false;
                            clearedQueue = true;
                        }
                    }
                    if (clearedQueue) PublishChatQueue();
                    try
                    {
                        if (resolved == ConversationId) await StartAcpAsync(true, _disposeCts.Token, fresh: true).ConfigureAwait(false);
                        else { _tabs.Remove(root, resolved); PublishTabs(); }
                    }
                    finally { DeleteAcpHistoryFiles(root, resolved); }
                }
                else if (action == "preview" && targetId != null && !IsAcpId(targetId)) preview = targetId;
                else if (action is not ("refresh" or "switch"))
                    error = PompLanguage.Pick("지원하지 않는 세션 기록 명령이에요.", "Unsupported session history action.");
            }
            catch (Exception ex)
            {
                _logger.Warn("Antigravity conversation list command failed: " + ex.Message);
                error = ex.Message;
            }
            await PublishManagedHistoryAsync(root, args.GetString("requestId"), error, preview).ConfigureAwait(false);
        }
    }
}
