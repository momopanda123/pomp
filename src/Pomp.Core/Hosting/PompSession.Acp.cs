using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
        private HashSet<string>? _acpHistory;
        private AcpRun? _acpRun;

        private void ConfigureAcp(string root, string? id, ConversationPartnerPayload? partner, bool direct, string? model)
        {
            _acpAgent = partner?.Kind == "agent" ? partner.Id : null;
            // Select a backend once. A role edited under a live tab must never reroute the user's next message.
            IsAcp = direct || IsAcpId(id);
            if (!IsAcp && _acpAgent != null && id == null) IsAcp = UsesAcpRole(root, _options, _acpAgent);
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
            string? name; string? provider;
            lock (_stateLock)
            {
                name = _partner.Kind == "agent" ? _partner.Id : null;
                provider = _info.Model?.Provider;
            }
            if (AcpCatalog.IsReserved(provider) || (name != null && AcpRole(GetAgentRoster(), name) != null))
                throw new InvalidOperationException(RoleChanged);
        }

        private AgentRole? CurrentAcpRole()
        {
            if (_acpAgent == null) return null;
            var role = SelectedAcpPartner(_acpAgent);
            if (string.IsNullOrEmpty(role.Model) || role.Model == "inherit") return role;
            return AcpRole(role) ?? throw new InvalidOperationException(RoleChanged);
        }

        private void RequireAcpWorkspace(string root)
        {
            if (WorkspaceSwitchBlock() is string problem) throw new InvalidOperationException(problem);
            // An external agent owns its native tools. A policy enforced by an omp plugin cannot be promised here.
            if (ProjectExecutionPolicy.Exists(root))
                throw new InvalidOperationException(PompLanguage.Pick("Antigravity CLI에는 이 작업 영역의 .pomp/permissions.json을 적용할 수 없어요.", "Antigravity CLI cannot enforce this workspace's .pomp/permissions.json."));
            var trust = _workspaceTrust.Evaluate(root, _settings.LoadDiscoveredOmpExtensions);
            if (trust.Required && !trust.Trusted)
            {
                PublishTrust(trust);
                throw new OmpBridgeException(PompLanguage.Pick("이 작업 영역의 설정을 먼저 신뢰해 주세요.", "Trust the workspace configuration first."), BridgeFailureReasons.WorkspaceTrustRequired);
            }
        }

        private void AcpState(BridgeState state, string? message = null, string? reason = null)
        {
            var payload = new BridgeStatePayload { State = state, Message = message, Reason = reason };
            lock (_stateLock) _bridgeState = payload;
            _ui.Post(UiMessageTypes.BridgeState, payload, UiDelivery.State);
            _providerSetup.BridgeStateChanged(state);
            PublishComputerState();
            PostHelloIfChanged();
            NotifyConversationChanged();
        }

        private async Task StartAcpAsync(bool restart, CancellationToken token, bool login = false)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _disposeCts.Token);
            await _acpStart.WaitAsync(lifetime.Token).ConfigureAwait(false);
            try
            {
                if (!restart && ChatBridgeState != BridgeState.Stopped) return;
                if (restart) CloseAcp();
                var root = _recoveryRoot;
                var savedId = _managedInitialSession ?? ConversationId;
                CancellationTokenSource old;
                lock (_stateLock)
                {
                    old = _epoch;
                    _epoch = new CancellationTokenSource();
                    _workingDirectory = root;
                    _recoveryStatus = "recovering";
                    _sessionSwitchUncertain = true;
                    _managedInitialTranscriptReady = false;
                    _info = new SessionInfoPayload { WorkingDirectory = root, SessionId = savedId, RecoveryStatus = _recoveryStatus };
                }
                Cancel(old);
                _gate.ResetSession();
                AcpState(BridgeState.Starting);
                var current = await ResolveWorkspaceRootAsync(Path.GetFullPath(_environment.DataDirectory), lifetime.Token).ConfigureAwait(false);
                if (!string.Equals(NormalizePath(current), NormalizePath(root), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 바뀌었어요.", "The workspace changed."));
                RequireAcpWorkspace(root);
                if (_partner.Kind == "team") AcpTeam(_partner.Id!);
                var role = CurrentAcpRole();
                var client = new AcpClient(_options.AcpLauncher ?? _processLauncher, _logger, _options.AntigravityCliLocator);
                var projection = new AcpProjection(this, client, savedId != null);
                client.Update += projection.Update;
                client.Permission = projection.RequestPermissionAsync;
                var mcp = AcpChatTools(client, root);
                lock (_stateLock)
                {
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
                await client.OpenAsync(root, savedId?.Substring(AcpPrefix.Length), login, mcp.Descriptor, lifetime.Token, editGate: mcp.EditGate).ConfigureAwait(false);
                var id = AcpPrefix + client.SessionId;
                if (string.IsNullOrWhiteSpace(client.SessionId) || id.Length > 256 || id.Any(char.IsControl) || (savedId != null && savedId != id))
                    throw new InvalidOperationException(PompLanguage.Pick("Antigravity 대화 ID가 올바르지 않아요.", "Invalid Antigravity session ID."));
                await ConfigureAcpModelAsync(client, role, _acpInitialModel, lifetime.Token).ConfigureAwait(false);
                _acpInitialModel = null;
                ShowPendingAcpPrefix(client);
                projection.EndReplay();
                var meter = new AcpMeter(client, mcp, PreviewAcpBrief(client, id, AcpMode()), projection.ReplayedBrief, resumed: false);
                lock (_stateLock)
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    _sessionSwitchUncertain = false;
                    _managedInitialTranscriptReady = true;
                    _chatEngineSettled = true;
                    _info.SessionId = id;
                    _info.RecoveryStatus = _recoveryStatus = "ready";
                    meter.SetPrefix(AcpBranchPrompt(client, ""));
                    projection.Meter = meter;
                    ResetAcpModeLocked(client);
                    _acpMode!.DefaultPersistent = savedId == null && ModePolicy.DefaultPersistent;
                }
                EnsureComputerOwner();
                ConversationObserved(id);
                KnowledgeSessionObserved(id);
                PublishAcpInfo();
                AcpState(BridgeState.Running);
                PublishAgentsState();
                MonitorAcpAsync(client).Forget(_logger, "Antigravity ACP connection");
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                CloseAcp();
                if (!_disposeCts.IsCancellationRequested) AcpState(BridgeState.Stopped);
                throw;
            }
            catch (Exception ex)
            {
                AcpFailed(ex);
            }
            finally { _acpStart.Release(); }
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

        private void CloseAcp(string? error = null)
        {
            AcpClient? client; AcpMcpServer? mcp; AcpRun? run;
            lock (_stateLock)
            {
                client = _acpClient; _acpClient = null;
                mcp = _acpMcp; _acpMcp = null;
                run = _acpRun; _acpRun = null;
                ResetAcpModeLocked(null);
                _acpProjection = null;
                _acpHistory = null;
            }
            RevokeAcpDesktop();
            if (IsAcp) CancelEpoch();
            Cancel(run?.Stop);
            client?.Dispose();
            mcp?.Dispose();
            if (run != null) run.Projection.Finish(run.Turn, error == null ? "cancelled" : "error", error, run.OutputTokens, run.GenerationMs);
            if (!IsAcp)
            {
                if (run != null)
                {
                    if (error != null && AcpSelected) SaveAcpExchange(run.Turn, "error");
                    SetStreaming(false);
                    EndTurn(run.Turn.PromptId, error == null ? "aborted" : "error", error == null ? null :
                        new UiErrorInfo { Code = "connection_lost", Message = error, Retryable = true });
                }
                return;
            }
            _dispatcher.CancelAll();
            SetStreaming(false);
            EndAllTurns(error == null ? "aborted" : "error", error == null ? null : new UiErrorInfo { Code = "connection_lost", Message = error, Retryable = true });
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
            bool changedMode = false;
            lock (_stateLock)
            {
                if (!ReferenceEquals(client, _acpClient) || _recoveryStatus != "ready" || _acpProjection?.Meter == null) return;
                var state = client.ContextState();
                var model = state.Model;
                if (_acpRun == null && _acpModeModel != model.Id)
                {
                    changedMode = _acpMode?.Mode != "normal";
                    ResetAcpModeLocked(client);
                }
                var thinking = _acpRun?.NormalThinking ?? client.Thinking;
                var usage = _acpProjection.Meter.Usage(state);
                if (!configurationChanged && ReferenceEquals(IsAcp ? _info.ContextUsage : _acpDisplayUsage, usage) &&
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
            if (configurationChanged) _options.AcpCatalog.Update(client.Models);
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
            if (!string.IsNullOrEmpty(level) && level is not ("inherit" or "default" or "auto") && level != client.Thinking)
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
                Effort = mode.PersistentThinking is null or "auto" ? thinking : mode.PersistentThinking;
                Proposals = proposals;
                Stop = CancellationTokenSource.CreateLinkedTokenSource(epoch, disposed);
            }
            internal readonly AcpEditGate Gate;
            internal (AcpDesktopGrant Grant, DesktopSnapshot Screen)? Desktop;
            internal readonly PompModePayload Mode;
            internal readonly bool Proposals;
            internal readonly string? NormalThinking, Effort;
            internal readonly long StartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            internal readonly Dictionary<string, AcpTask> Jobs = new Dictionary<string, AcpTask>();
            internal AcpAssignment[]? Team;
            internal AgentTeam? TeamInfo;
            internal AcpAssignment? Worker;
            internal string? Limit, Plan;
            internal bool Deciding, Declined, Prompting, TeamStarted;
            internal long? Tokens;
            internal long Estimate;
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
            var proposals = QuestionsEnabled;
            AcpRun run;
            lock (_stateLock)
            {
                token.ThrowIfCancellationRequested();
                if (_acpClient != client || _acpMode == null || _acpRun != null || !_turns.ContainsKey(turn.PromptId)) throw new OperationCanceledException();
                if (_acpMode.DefaultPersistent) _acpMode = AcpMode();
                if (_acpMode is { Mode: "persistent", Phase: "expired" or "limited" })
                    throw new InvalidOperationException(PompLanguage.Pick("Persistent를 껐다가 다시 켜세요.", "Turn Persistent off and then back on."));
                run = new AcpRun(turn, _acpProjection!, _acpMcp!.EditGate!, _acpMode, client.Thinking, proposals, epoch, _disposeCts.Token);
            }
            JArray content;
            try
            {
                var header = AcpMainPrompt(client, role, turn.Team, _info.SessionId!, run.Mode, proposals, run.Brief, run);
                run.Brief.Total = EstimateTokens(header);
                content = AcpContent(header + AcpBranchPrompt(client, body));
                lock (_stateLock)
                {
                    token.ThrowIfCancellationRequested();
                    if (_acpClient != client || !_turns.ContainsKey(turn.PromptId)) throw new OperationCanceledException();
                    if (!proposals) run.Gate.Permit();
                    _acpRun = run;
                    if (run.Mode.Mode == "persistent")
                        run.Deadline = new Timer(_ => LimitAcpRun(run, "expired"), null, run.Mode.DurationMinutes!.Value * 60000, Timeout.Infinite);
                }
            }
            catch { run.Stop.Dispose(); throw; }
            SetStreaming(true);
            AcpPhase(run, "running");
            CompleteAcpPromptAsync(client, run, content).Forget(_logger, "Antigravity ACP turn");
            return Task.CompletedTask;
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
                        await client.SetThinkingAsync(run.Effort, run.Stop.Token).ConfigureAwait(false);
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
                var result = await client.PromptAsync(content, run.Stop.Token, steer ? null : run.RecordUsage).ConfigureAwait(false);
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
            lock (_stateLock)
            {
                if (reason != "end_turn") run.Reason = reason;
                run.Failure ??= error;
                if (--run.Pending != 0) return;
                current = _acpRun == run;
                run.Prompting = false;
                run.Deadline?.Dispose();
                run.Gate.Revoke();
            }
            var aborted = run.Stop.IsCancellationRequested || run.Turn.StopRequested || run.Reason == "cancelled";
            Cancel(run.Stop);
            await DrainAcpTasksAsync(run).ConfigureAwait(false);
            if (current && run.NormalThinking != null && run.Effort != run.NormalThinking && client.Thinking != run.NormalThinking)
            {
                try { await client.SetThinkingAsync(run.NormalThinking, CurrentEpochToken()).ConfigureAwait(false); }
                catch (Exception ex) { PostNotice("error", PompLanguage.Pick("이전 추론 수준을 복원하지 못했어요: ", "Could not restore thinking level: ") + ex.Message); }
            }
            if (run.Mode is { Mode: "persistent", TokenLimit: > 0 } && run.Tokens >= run.Mode.TokenLimit) run.Limit ??= "limited";
            if (run.Team != null && !run.TeamStarted && !run.Declined && !aborted)
                run.Failure ??= new UiErrorInfo { Code = "acp_team_skipped", Message = PompLanguage.Pick("Antigravity가 팀 실행을 요청하지 않았어요.", "Antigravity did not request the team run.") };
            AcpPhase(run, run.Limit ?? (aborted ? "cancelled" : run.Failure == null ? "completed" : "error"));
            lock (_stateLock)
            {
                run.Stop.Dispose();
                if (_acpRun != run) return;
                _acpRun = null;
            }
            RestoreAcpMode();
            PublishAcpInfo();
            run.Projection.Finish(run.Turn, aborted ? "cancelled" : run.Reason, run.Failure?.Message, run.OutputTokens, run.GenerationMs);
            // If the connection monitor detached this selected CLI after we claimed the run,
            // CloseAcp had no turn to end. The native conversation still owns its journal.
            lock (_stateLock)
                if (!ReferenceEquals(_acpClient, client) && (_acpClient != null || !AcpSelected || !_turns.ContainsKey(run.Turn.PromptId))) return;
            var status = aborted ? "aborted" : run.Failure == null ? "completed" : "error";
            SaveAcpExchange(run.Turn, status);
            SetStreaming(false);
            EndTurn(run.Turn.PromptId, status, aborted ? null : run.Failure);
        }

        internal string ResolveAcpHistory(JObject args)
        {
            var id = args.GetString("id");
            lock (_stateLock)
            {
                if (id == null || args.GetString("root") != _workingDirectory || _acpHistory?.Contains(id) != true || _sessionSwitchUncertain)
                    throw new InvalidOperationException(PompLanguage.Pick("이 작업 영역의 Antigravity 대화를 다시 선택해 주세요.", "Select an Antigravity session from this workspace again."));
                return id;
            }
        }

        internal async Task PublishAcpHistoryAsync(JObject args, string? error = null)
        {
            var root = ConversationRoot;
            var answer = new JObject { ["requestId"] = args.GetString("requestId"), ["root"] = root, ["entries"] = new JArray() };
            try
            {
                var client = _acpClient ?? throw new InvalidOperationException(AcpLocalOnly);
                if (args.GetString("action") is not (null or "refresh"))
                    error = PompLanguage.Pick("이 작업은 Antigravity CLI에서 관리해요.", "This action is managed by Antigravity CLI.");
                var rows = await client.WorkspaceSessionsAsync(CurrentEpochToken()).ConfigureAwait(false);
                var partners = _tabs.All(root);
                var entries = new List<JObject>();
                var active = ConversationId;
                answer["current"] = new JObject { ["sessionId"] = active, ["name"] = ConversationName };
                foreach (var item in rows.OfType<JObject>())
                {
                    var id = AcpPrefix + item.GetString("sessionId");
                    if (id.Length <= AcpPrefix.Length || id.Length > 256 || id.Any(char.IsControl)) continue;
                    entries.Add(new JObject
                    {
                        ["id"] = id, ["sessionId"] = id, ["name"] = item.GetString("title"), ["modifiedUtc"] = item["updatedAt"], ["current"] = id == active,
                        ["partner"] = partners.TryGetValue(id, out var p) && p.Kind != "main" ? PompJson.ToJObject(p) : null,
                    });
                }
                var hidden = StateBudget.Fit(entries, StateBudget.Bytes(new UiMessage(UiMessageTypes.SessionHistoryState, answer)) + 2048);
                if (hidden > 0) answer["hidden"] = hidden;
                answer["entries"] = new JArray(entries);
                lock (_stateLock)
                {
                    if (!ReferenceEquals(client, _acpClient)) return;
                    _acpHistory = new HashSet<string>(entries.Select(e => (string)e["id"]!), StringComparer.Ordinal);
                }
            }
            catch (Exception ex) { error ??= ex.Message; }
            if (error != null) answer["error"] = error;
            _ui.Post(UiMessageTypes.SessionHistoryState, answer, UiDelivery.State);
        }
    }
}
