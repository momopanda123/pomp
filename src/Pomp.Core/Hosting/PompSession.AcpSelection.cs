using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.AgentClients;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        // The native conversation owns its journal and jobs. Only its displayed model and the recipient of
        // ordinary chat input change; native get_state, model recovery and worker selection stay truthful.
        private string? _acpBoundSession;
        private (string? Owner, string? Id, string? Model, ContextUsagePayload? Usage) _acpResume;
        private ModelInfoPayload? _acpDisplayModel;
        private ContextUsagePayload? _acpDisplayUsage;
        private string? _acpDisplayThinking;
        private bool AcpSelected { get { lock (_stateLock) return _acpBoundSession != null && _acpBoundSession == _info.SessionId && _acpDisplayModel != null; } }

        private SessionInfoPayload DisplayInfoLocked(SessionInfoPayload native)
        {
            if (!IsAcp && (_acpDisplayModel == null || native.SessionId != _acpBoundSession)) return native;
            var display = CloneInfo(native);
            display.Mode = _acpMode;
            display.FastMode = null;
            if (!IsAcp)
            {
                display.Model = _acpDisplayModel;
                display.ThinkingLevel = _acpDisplayThinking;
                display.ContextUsage = _acpDisplayUsage;
            }
            return display;
        }

        private AgentRole SelectedAcpPartner()
        {
            string? name;
            lock (_stateLock)
            {
                if (_partner.Kind != "agent") throw new ProviderSetupException(PompLanguage.Pick(
                    "팀에서는 에이전트별로 모델을 지정해 주세요.", "Choose a model for each agent in the team."));
                name = _partner.Id;
            }
            return SelectedAcpPartner(name);
        }

        private AgentRole SelectedAcpPartner(string? name)
        {
            var role = GetAgentRoster().ListRoles().FirstOrDefault(r => !r.Shadowed && r.Name == name && string.IsNullOrEmpty(r.Error));
            if (role == null) throw new ProviderSetupException(RoleChanged);
            if (role.Tools != "all") throw new ProviderSetupException(PompLanguage.Pick(
                "이 역할의 도구 제한은 Antigravity CLI에 적용할 수 없어요.", "Antigravity CLI cannot enforce this role's tool restrictions."));
            return role;
        }

        private async Task ConnectAcpAsync(CancellationToken token)
        {
            string root; bool standalone;
            lock (_stateLock)
            {
                root = _workingDirectory.Length > 0 ? _workingDirectory : _recoveryRoot;
                standalone = !IsAcp && _bridgeState.Reason == BridgeFailureReasons.SetupRequired && string.IsNullOrEmpty(_info.SessionId);
                if (_unattended || root.Length == 0) throw new ProviderSetupException(AcpLocalOnly);
            }
            RequireAcpWorkspace(root);
            if (standalone || (IsAcp && _acpClient == null))
            {
                // No native model has ever opened this conversation. Reuse the same unstarted host instead
                // of opening another tab or starting an omp login helper with Antigravity credentials.
                IsAcp = true;
                await StartAcpAsync(true, token, login: true).ConfigureAwait(false);
                if (_acpClient == null) throw new ProviderSetupException(CurrentBridgeState().Message ?? AcpLocalOnly);
                return;
            }

            // Discovery alone must not select a model, start a turn, expose tools or retain a CLI process.
            using var client = new AcpClient(_options.AcpLauncher ?? _processLauncher, _logger, _options.AntigravityCliLocator);
            using var mcp = new AcpMcpServer(_registry, _dispatcher, _logger, _ => false, () => new CancellationToken(true));
            await client.OpenAsync(root, null, true, mcp.Descriptor, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (ConversationRoot != root || WorkspaceSwitchBlock() != null) throw new ProviderSetupException(ModeChangedMessage);
            _options.AcpCatalog.Update(client.Models);
        }

        private async Task SelectAcpModelAsync(string modelId, CancellationToken token)
        {
            await _acpStart.WaitAsync(token).ConfigureAwait(false);
            try
            {
                string session, root; (string? Owner, string? Id, string? Model, ContextUsagePayload? Usage) resume; CancellationToken epoch;
                lock (_stateLock)
                {
                    if (IsAcp || _unattended || _epochConnection == null || string.IsNullOrEmpty(_info.SessionId))
                        throw new ProviderSetupException(AcpLocalOnly);
                    if (ModeBusyLocked() || _modeRequestPending) throw new ProviderSetupException(ModeBusyMessage);
                    if (_info.Mode is { Mode: "ultra" or "persistent" }) throw new ProviderSetupException(PompLanguage.Pick(
                        "일반 모드에서 채팅 모델을 변경하거나 Ultra의 작업 모델로 ACP를 선택하세요.",
                        "Switch to Normal to change chat models, or select ACP as the Ultra worker."));
                    session = _info.SessionId!; root = _workingDirectory; epoch = _epoch.Token;
                    resume = _acpResume.Owner == session ? _acpResume : default;
                }
                if (_partner.Kind == "team") AcpTeam(_partner.Id!);
                else SelectedAcpPartner();
                RequireAcpWorkspace(root);
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, epoch, _disposeCts.Token);
                var client = new AcpClient(_options.AcpLauncher ?? _processLauncher, _logger, _options.AntigravityCliLocator);
                var projection = new AcpProjection(this, client, replaying: false);
                client.Update += projection.Update;
                client.Permission = projection.RequestPermissionAsync;
                var mcp = AcpChatTools(client, root);
                try
                {
                    // Replay goes to the CLI only: POMP already has this conversation's bubbles.
                    await client.OpenAsync(root, resume.Id, false, mcp.Descriptor, lifetime.Token, resumeIfAvailable: true, editGate: mcp.EditGate).ConfigureAwait(false);
                    await ConfigureAcpModelAsync(client, null, modelId, lifetime.Token).ConfigureAwait(false);
                    var resumed = resume.Id != null && client.SessionId == resume.Id;
                    if (resumed) client.ResumeContext(resume.Model, resume.Usage);
                    var meter = new AcpMeter(client, mcp, PreviewAcpBrief(client, session, AcpMode()), replayed: false, resumed: resumed && resume.Usage != null);
                    lifetime.Token.ThrowIfCancellationRequested();
                    await RevokeComputerForAcpAsync().ConfigureAwait(false);
                    lock (_stateLock)
                    {
                        lifetime.Token.ThrowIfCancellationRequested();
                        if (session != _info.SessionId || _acpClient != null || ModeBusyLocked() || _modeRequestPending ||
                            _info.Mode is { Mode: "ultra" or "persistent" }) throw new ProviderSetupException(ModeChangedMessage);
                        if (!resumed && _bubbleSession == session && ReferenceEquals(_bubbleConnection, _epochConnection))
                        {
                            // Preserve a not-yet-sent fork prefix, or reconstruct this tab's prior ACP
                            // exchanges. Never inherit the missing CLI session's usage or run a prompt here.
                            var prefix = _acpContext.Session == session ? _acpContext.Text : null;
                            if (prefix == null && _acpTranscript.Count != 0) prefix = AcpHistoryPrompt(RecentAcpMessages());
                            _acpContext = (session, client.SessionId, prefix);
                        }
                        _acpBoundSession = session;
                        _acpResume = default;
                        ResetAcpModeLocked(client);
                        _acpClient = client;
                        _acpProjection = projection;
                        _acpMcp = mcp;
                        _acpDisplayModel = client.Model;
                        meter.SetPrefix(AcpBranchPrompt(client, ""));
                        projection.Meter = meter;
                        _acpDisplayUsage = meter.Usage(client.ContextState());
                        _offerPersistent = false;
                    }
                }
                catch
                {
                    mcp.Dispose(); client.Dispose();
                    throw;
                }
                PublishAcpInfo();
                MonitorAcpAsync(client).Forget(_logger, "Antigravity chat connection");
            }
            finally { _acpStart.Release(); }
        }

        private void ReleaseAcpSelection(string? failure = null)
        {
            lock (_stateLock)
            {
                if (_acpBoundSession == null) return;
                if (failure == null)
                {
                    _acpBoundSession = null;
                    _acpDisplayModel = null;
                    _acpDisplayThinking = null;
                    _acpDisplayUsage = null;
                }
            }
            CloseAcp(failure);
            PostHelloIfChanged();
            PublishComputerState();
        }

        private void DeselectAcp()
        {
            lock (_stateLock)
            {
                if (!AcpSelected) return;
                if (_acpClient is { CanResume: true } client)
                    _acpResume = (_acpBoundSession, client.SessionId, client.Model.Id, _acpDisplayUsage);
            }
            ReleaseAcpSelection();
            SessionInfoPayload info;
            lock (_stateLock) info = _info = CloneInfo(_info);
            PostSessionInfo(info);
        }

        internal void DisconnectAcp()
        {
            lock (_stateLock) _acpResume = default;
            if (IsAcp)
            {
                CloseAcp();
                AcpState(BridgeState.Stopped);
                return;
            }
            if (AcpSelected)
            {
                ReleaseAcpSelection();
                SessionInfoPayload info;
                lock (_stateLock) info = _info = CloneInfo(_info);
                PostSessionInfo(info);
            }
        }

        internal async Task VerifyRestoredAcpCatalogAsync(CancellationToken token)
        {
            if (!_options.AcpCatalog.ClaimStartupVerification(out var generation)) return;
            try
            {
                var workspace = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetFullPath(_environment.DataDirectory), "workspace")).FullName;
                using var client = new AcpClient(_options.AcpLauncher ?? _processLauncher, _logger, _options.AntigravityCliLocator);
                using var mcp = new AcpMcpServer(_registry, _dispatcher, _logger, _ => false, () => new CancellationToken(true));
                await client.OpenAsync(workspace, null, allowLogin: false, mcp.Descriptor, token).ConfigureAwait(false);
                _options.AcpCatalog.UpdateIfGeneration(client.Models, generation);
            }
            catch (AcpRpcException ex) when (ex.Code == -32000)
            {
                _logger.Info("Saved Antigravity ACP sign-in is no longer active; clearing cached state.");
                _options.AcpCatalog.ForgetIfGeneration(generation);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.Debug("Could not verify saved Antigravity ACP sign-in: " + ex.GetType().Name);
            }
        }

        private void SaveAcpExchange(TurnState turn, string status) => CompleteAcpExchange(turn.PromptId, status);
    }
}
