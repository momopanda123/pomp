using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Adapters;
using Pomp.AgentClients;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features.ModelShare;
using Pomp.Hosting;
using Pomp.Internal;
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.Features
{
    internal enum ModelListRefresh { SavedServers, SyncLocalServers, Reconcile, Online }

    internal sealed class LocalServerStatusEntry
    {
        public LocalServerStatusEntry(string id, string address, string status, int models, string? code)
        {
            Id = id;
            Address = address;
            Status = status;
            Models = models;
            Code = code;
        }

        public string Id { get; }
        public string Address { get; }
        public string Status { get; }
        public int Models { get; }
        public string? Code { get; }
    }

    /// <summary>
    /// Host-only engine setup (docs/ui-protocol.md "Engine setup"): provider accounts and RPC sign-in through the auth helper
    /// (<see cref="OmpAuthHelper"/>), the console sign-in fallback, sign-out (<c>omp auth-broker logout</c>), encrypted API keys, the
    /// running engine's model and thinking-level pickers and the account usage report (<c>omp usage --json</c>). Nothing secret is ever
    /// published or logged.
    /// </summary>
    internal sealed partial class ProviderSetup : IDisposable
    {
        private const string GetLoginProvidersCommand = "get_login_providers";
        private const string GetLogoutAccountsCommand = "get_logout_accounts";
        private const string LoginCommand = "login";
        private const string LogoutCommand = "logout";
        private const string GetThinkingLevelsCommand = "get_available_thinking_levels";

        private static readonly string[] ThinkingAllowlist = { "off", "minimal", "low", "medium", "high", "xhigh", "max", "auto" };

        internal static bool IsExplicitThinkingLevel(string level) => level != "auto" && ThinkingAllowlist.Contains(level);

        private readonly object _lock = new object();
        private readonly object _publishLock = new object();
        private readonly SemaphoreSlim _commands = new SemaphoreSlim(1, 1);
        private readonly ProviderCredentialStore _credentials;
        private readonly IPompSettings _settings;
        private readonly IPompHostEnvironment _environment;
        private readonly OmpExecutableResolver _resolver;
        private readonly UiHub _ui;
        private readonly Func<BridgeState> _bridgeState;
        private readonly Func<JObject, CancellationToken, Task<ResponseFrame>> _send;
        private readonly Func<JObject?> _currentModel;
        private readonly Func<string?> _currentThinking;
        private readonly Action _refreshInfo;
        private readonly Func<Task> _restart;
        private readonly CredentialEpoch _credentialEpoch;
        private readonly Func<bool> _engineCredentialsStale;
        private readonly Func<ModelListRefresh, CancellationToken, Task> _refreshModelSources;
        private readonly Func<ProcessStartInfo, IProviderLoginProcess> _startLogin;
        private readonly Action<string> _openUrl;
        private readonly Func<OmpLaunchOptions, CancellationToken, Task<string>> _runUsage;
        private readonly Func<OmpLaunchOptions, CancellationToken, Task<string>> _runAcpUsage;
        private readonly OmpAuthHelper _helper;
        private readonly TimeSpan _providersTimeout;
        private readonly TimeSpan _loginTimeout;
        private readonly IPompLogger _logger;
        private readonly CancellationToken _token;
        private readonly ModelShareService? _modelShare;
        private readonly AcpCatalog _acpCatalog;

        internal Func<AcpClient?>? Acp { get; set; }
        internal Func<string?>? FindAcpExecutable { get; set; }
        internal Func<CancellationToken, Task>? ConnectAcp { get; set; }
        internal Action? DisconnectAcp { get; set; }
        internal Func<string, CancellationToken, Task>? SelectAcpModel { get; set; }
        // Returns true when an ACP handoff already obtained the resulting native session state.
        internal Func<string, string, Task<bool>>? NativeModelSelected { get; set; }
        internal Func<bool>? HasNativeEngine { get; set; }
        internal Func<bool>? LocalServersPending { get; set; }
        internal Action? AcpConfigurationChanged { get; set; }

        private bool NativeRunning => HasNativeEngine?.Invoke() ?? (_bridgeState() == BridgeState.Running && Acp?.Invoke() == null);

        private IProviderLoginProcess? _login;
        private LoginRun? _run;
        private JObject _loginState = new JObject { ["state"] = "idle" };
        private JArray? _providers;
        private string? _providersError;
        private JArray? _models;
        private string? _modelsError;
        private Dictionary<string, LocalServerStatusEntry>? _localServerStatuses;
        private bool _reconcileModels;
        private JArray? _thinkingLevels;
        private bool _thinkingRefreshQueued;
        private JObject? _usage;
        private JObject? _acpReport;
        private bool _acpChecked;
        private int _acpEpoch;
        private int _usageRevision;
        private bool _usageLoading;
        private bool _helperStale;
        private bool _disposed;

        /// <param name="credentialEpoch">The window's credential changes, shared by every tab's engine.</param>
        /// <param name="engineCredentialsStale">True while this engine runs with credentials from before the latest change.</param>
        /// <param name="refreshModelSources">Updates the running engine's catalog before it lists models.</param>
        public ProviderSetup(ProviderCredentialStore credentials, IPompSettings settings, IPompHostEnvironment environment,
            OmpExecutableResolver resolver, IOmpProcessLauncher launcher, PompSessionOptions options, UiHub ui, Func<BridgeState> bridgeState,
            Func<JObject, CancellationToken, Task<ResponseFrame>> send, Func<JObject?> currentModel, Func<string?> currentThinking,
            Action refreshInfo, Func<Task> restart, CredentialEpoch credentialEpoch, Func<bool> engineCredentialsStale,
            Func<ModelListRefresh, CancellationToken, Task> refreshModelSources, IPompLogger logger, CancellationToken token)
        {
            _credentials = credentials; _settings = settings; _environment = environment; _resolver = resolver; _ui = ui;
            _bridgeState = bridgeState; _send = send; _currentModel = currentModel; _currentThinking = currentThinking; _refreshInfo = refreshInfo;
            _restart = restart; _credentialEpoch = credentialEpoch; _engineCredentialsStale = engineCredentialsStale; _refreshModelSources = refreshModelSources;
            _logger = logger; _token = token;
            _startLogin = options.StartProviderLogin ?? SystemProviderLoginProcess.Start;
            _openUrl = options.OpenUrl ?? DefaultOpenUrl;
            _providersTimeout = options.AuthHelperProvidersTimeout;
            _loginTimeout = options.AuthHelperLoginTimeout;
            _runUsage = options.RunUsage ?? ((launch, cancellationToken) => OmpUsageRunner.RunAsync(launcher, launch, options.UsageTimeout, OmpUsageRunner.MaxOutputBytes, logger, cancellationToken));
            _runAcpUsage = options.AcpLauncher == null ? _runUsage : (launch, cancellationToken) =>
                OmpUsageRunner.RunAsync(options.AcpLauncher, launch, options.UsageTimeout, OmpUsageRunner.MaxOutputBytes, logger, cancellationToken);
            // A sign-out is one local database write: the page waits for it, so it ends well before a usage run may (a shorter usage limit applies to it too).
            _logoutTimeout = options.UsageTimeout < MaxLogoutTime ? options.UsageTimeout : MaxLogoutTime;
            _runLogout = (launch, cancellationToken) => OmpLogoutRunner.RunAsync(launcher, launch, _logoutTimeout, logger, cancellationToken);
            _runAcpLogout = options.AcpLauncher == null ? _runLogout : (launch, cancellationToken) =>
                OmpLogoutRunner.RunAsync(options.AcpLauncher, launch, _logoutTimeout, logger, cancellationToken);
            _helper = new OmpAuthHelper(launcher, BuildHelperLaunch, options.Bridge, logger, options.AuthHelperIdleTimeout, options.AuthHelperStartTimeout);
            _modelShare = options.ModelShare;
            _acpCatalog = options.AcpCatalog;
            _lastModelSelectionFingerprint = CurrentModelSelectionFingerprint();
            if (_modelShare != null) _modelShare.Changed += OnModelShareChanged;
            _acpCatalog.Changed += OnAcpCatalogChanged;
        }

        /// <summary>
        /// Each command gets one correlated snapshot; asynchronous completions (sign-in progress and result, usage) get unsolicited ones.
        /// Commands that only touch sign-in or usage state are not queued behind the others, so a prompt answer or a cancel never waits.
        /// </summary>
        public async Task HandleAsync(JObject request)
        {
            var requestId = Text(request, "requestId") ?? string.Empty;
            var action = Text(request, "action");
            string? error = null;
            var restart = false;
            LoginRun? login = null;
            IProviderLoginProcess? observe = null;
            var entered = false;
            try
            {
                if (!RunsUnqueued(action))
                {
                    await _commands.WaitAsync(_token).ConfigureAwait(false);
                    entered = true;
                }

                _token.ThrowIfCancellationRequested();
                var acp = Acp?.Invoke();
                switch (action)
                {
                    case "refresh": break;
                    case "listProviders":
                        await ListProvidersAsync().ConfigureAwait(false);
                        break;
                    case "login":
                        login = StartLogin(request);
                        break;
                    case "answerPrompt":
                        await AnswerPromptAsync(request).ConfigureAwait(false);
                        break;
                    case "cancelLogin":
                        CancelLogin();
                        break;
                    case "loginConsole":
                        observe = StartConsoleLogin(request);
                        break;
                    case "saveKey":
                        _credentials.Save(
                            Text(request, "provider"),
                            Text(request, "key"),
                            Text(request, "id"),
                            request["label"]?.Type == JTokenType.String ? Text(request, "label") : null,
                            out var saveChangedLaunch);
                        if (saveChangedLaunch)
                        {
                            restart = CredentialsChanged();
                            CredentialSourcesChanged();
                        }
                        break;
                    case "activateKey":
                        if (_credentials.SetActiveKey(Text(request, "provider"), Text(request, "id")))
                        {
                            restart = CredentialsChanged();
                            CredentialSourcesChanged();
                        }
                        break;
                    case "removeKey":
                        _credentials.Remove(Text(request, "provider"), Text(request, "id"), out var removeChangedLaunch);
                        if (removeChangedLaunch)
                        {
                            restart = CredentialsChanged();
                            CredentialSourcesChanged();
                        }
                        break;
                    case "saveLocalServer":
                        _credentials.SaveLocalServer(Text(request, "id"), Text(request, "name"), Text(request, "address"), Text(request, "key"), Text(request, "api"), out var saveIsShared);
                        restart = saveIsShared ? CredentialsChanged() : await LocalServersChangedAsync().ConfigureAwait(false);
                        break;
                    case "removeLocalServer":
                        _credentials.RemoveLocalServer(Text(request, "id"), out var removeIsShared);
                        restart = removeIsShared ? CredentialsChanged() : await LocalServersChangedAsync().ConfigureAwait(false);
                        break;
                    case "connectSharedModels":
                        await ConnectSharedModelsAsync(request).ConfigureAwait(false);
                        restart = CredentialsChanged();
                        break;
                    case "shareEnable":
                        await RequireModelShare().SetEnabledAsync(request.GetBool("enabled") ?? throw InvalidShareCommand(), _token).ConfigureAwait(false);
                        break;
                    case "shareConfigure":
                        await RequireModelShare().ConfigureAsync(Text(request, "address") ?? throw InvalidShareCommand(), SharePort(request), _token).ConfigureAwait(false);
                        break;
                    case "shareNewCode":
                        RequireModelShare().NewCode();
                        break;
                    case "shareRevoke":
                        RequireModelShare().Revoke(Text(request, "name") ?? throw InvalidShareCommand());
                        break;
                    case "logout":
                        restart = await LogoutAsync(request).ConfigureAwait(false);
                        if (Text(request, "provider") != AcpCatalog.Provider)
                            await ReloadProvidersAfterLogoutAsync().ConfigureAwait(false);
                        break;
                    case "listModels":
                    case "refreshModels":
                        // Selecting a CLI for chat does not replace a running native engine's catalog.
                        if (!NativeRunning && (acp != null || _acpCatalog.Connected)) break;
                        await ListModelsAsync(action == "refreshModels").ConfigureAwait(false);
                        if (action == "refreshModels") _credentialEpoch.NotifyModelListsChanged(this);
                        break;
                    case "setModel" when Text(request, "provider") == AcpCatalog.Provider:
                    case "setThinking" when acp != null:
                        await ApplyAcpConfigurationAsync(acp, action, request).ConfigureAwait(false);
                        break;
                    case "setModel":
                        await SetModelAsync(request).ConfigureAwait(false);
                        break;
                    case "listThinking":
                        // ACP supplies this in the session configuration; Publish reads it directly.
                        if (acp == null) await ListThinkingAsync().ConfigureAwait(false);
                        break;
                    case "setThinking":
                        await SetThinkingAsync(request).ConfigureAwait(false);
                        break;
                    case "listUsage":
                        StartUsage();
                        break;
                    case "setEditorModel":
                        await SetEditorModelAsync(request).ConfigureAwait(false);
                        break;
                    case "setModelRole":
                        await SetModelRoleAsync(request).ConfigureAwait(false);
                        break;
                    case "resolveEditorModel":
                        await ResolveEditorModelAsync().ConfigureAwait(false);
                        break;
                    default: throw new ProviderSetupException(SetupText.Get("알 수 없는 설정 명령입니다.", "Unknown setup command."));
                }
            }
            catch (ProviderSetupException ex) { error = ex.Message; }
            catch (OperationCanceledException) { error = SetupText.Get("설정 작업이 취소되었습니다.", "Setup was cancelled."); }
            catch (Exception)
            {
                // Do not publish arbitrary exception/omp response text: it might contain a submitted credential.
                error = SetupText.Get("설정 명령을 완료하지 못했습니다.", "Setup could not complete this command.");
                _logger.Warn("An engine setup command failed.");
            }
            finally
            {
                Publish(requestId, error);
                if (entered) _commands.Release();
            }
            if (login != null) Task.Run(() => RunLoginAsync(login)).Forget(_logger, "provider sign-in");
            if (observe != null) ObserveConsoleLoginAsync(observe).Forget(_logger, "provider login completion");
            if (restart) await RestartSafelyAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Sharing commands only touch <see cref="ModelShareService"/>, which serializes its own work: starting the shared servers may take
        /// seconds and must not hold up the other setup commands. Connecting to another PC saves a server and is queued like the rest.
        /// </summary>
        private static bool RunsUnqueued(string? action) => action == "refresh" || action == "answerPrompt" || action == "cancelLogin" || action == "listUsage"
            || action == "shareEnable" || action == "shareConfigure" || action == "shareNewCode" || action == "shareRevoke";

        private void OnAcpCatalogChanged()
        {
            if (!_acpCatalog.Connected)
            {
                lock (_lock)
                {
                    ++_acpEpoch;
                    _acpReport = null;
                    _acpChecked = false;
                }
            }
            Publish();
        }

        private async Task ApplyAcpConfigurationAsync(AcpClient? acp, string action, JObject request)
        {
            if (_bridgeState() != BridgeState.Running) throw new ProviderSetupException(SetupText.Get("연결되어 있지 않습니다.", "Not connected."));
            try
            {
                if (acp == null)
                {
                    var id = Text(request, "modelId");
                    if (SelectAcpModel is not { } select || id == null || !_acpCatalog.Contains(id))
                        throw new ProviderSetupException(SetupText.Get("이 세션에서 사용할 수 없는 모델입니다.", "This model is not available in this session."));
                    await select(id, _token).ConfigureAwait(false);
                    return;
                }

                if (action == "setModel")
                {
                    var id = Text(request, "modelId");
                    if (id == null || !acp.Models.Any(model => (string?)model["id"] == id))
                        throw new ProviderSetupException(SetupText.Get("이 세션에서 사용할 수 없는 모델입니다.", "This model is not available in this session."));
                    if (id != acp.Model.Id) await acp.SetModelAsync(id, _token).ConfigureAwait(false);
                }
                else
                {
                    var level = Text(request, "level");
                    if (level == null || !acp.ThinkingLevels.Any(item => (string?)item == level))
                        throw new ProviderSetupException(SetupText.Get("지원하지 않는 추론 수준입니다.", "Unsupported thinking level."));
                    await acp.SetThinkingAsync(level, _token).ConfigureAwait(false);
                }
            }
            catch (AcpRpcException ex) { throw new ProviderSetupException(ex.Message); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException)
            {
                throw new ProviderSetupException(SetupText.Get("Antigravity ACP 설정을 적용하지 못했습니다.", "Could not apply the Antigravity ACP setting."));
            }

            if (!ReferenceEquals(acp, Acp?.Invoke())) throw new OperationCanceledException();
            _acpCatalog.Update(acp.Models);
            AcpConfigurationChanged?.Invoke();
        }

        public void Publish(string? requestId = null, string? error = null)
        {
            // One snapshot at a time, in the order they were taken: the page keeps the last one it receives.
            lock (_publishLock)
            {
                JObject state;
                Dictionary<string, LocalServerStatusEntry>? localServerStatuses;
                bool stale;
                var acp = Acp?.Invoke();
                var native = NativeRunning;
                lock (_lock)
                {
                    if (_disposed) return;
                    stale = native && _engineCredentialsStale();
                    localServerStatuses = _localServerStatuses == null ? null : new Dictionary<string, LocalServerStatusEntry>(_localServerStatuses, StringComparer.Ordinal);
                    state = new JObject
                    {
                        ["login"] = _loginState.DeepClone(),
                        ["apiKeyProviders"] = ProviderCredentialStore.ApiKeyProviders(),
                        // The running engine started before the latest credential change (in this tab or another): it needs a restart.
                        ["restartRecommended"] = stale,
                        ["usageLoading"] = _usageLoading,
                    };
                    var providers = (JArray?)_providers?.DeepClone() ?? new JArray();
                    // A missing native list tells the picker to request one. Do not replace that signal with only the ACP rows.
                    var models = native ? (JArray?)_models?.DeepClone() : new JArray();
                    if (models == null && _modelsError != null) models = new JArray();
                    _acpCatalog.AppendTo(providers, models, acp?.Models);
                    state["providers"] = providers;
                    if (_providersError != null) state["providersError"] = _providersError;
                    if ((native && _models != null) || models?.Count > 0) state["models"] = models;
                    if (_modelsError != null && (native || models?.Count == 0)) state["modelsError"] = _modelsError;
                    var levels = acp?.ThinkingLevels ?? (native ? _thinkingLevels : null);
                    if (levels != null) state["thinkingLevels"] = levels.DeepClone();
                    if (_usage != null)
                    {
                        // Keep the two sources separate in the cache. An omp retry must not revive a
                        // previous CLI account or recursively append its old windows.
                        var usage = (JObject)_usage.DeepClone();
                        if (_acpChecked && _acpCatalog.Connected)
                        {
                            if (_acpReport != null) ((JArray)usage["reports"]!).Add(_acpReport.DeepClone());
                            else
                            {
                                var missing = usage["unreportedProviders"] as JArray;
                                if (missing == null) usage["unreportedProviders"] = missing = new JArray();
                                missing.Add(AcpCatalog.Provider);
                            }
                        }
                        state["usage"] = usage;
                    }
                    state["editorModel"] = EditorModelState();
                    state["modelRoles"] = ModelRolesState();
                }
                state["keys"] = _credentials.SavedKeys();
                // A persisted edit is not a failed save. Keep its retry notice even after deletion of the last row.
                var pending = native && LocalServersPending?.Invoke() == true;
                if (pending) state["localServerSyncPending"] = true;
                state["localServers"] = LocalServersWithStatus(localServerStatuses, native, stale);
                var modelShare = ModelShareState();
                if (modelShare != null) state["modelShare"] = modelShare;
                if (acp != null)
                {
                    var model = acp.Model;
                    state["currentModel"] = new JObject { ["provider"] = model.Provider, ["id"] = model.Id };
                }
                else
                {
                    var model = _currentModel();
                    if (model != null && !IsReservedModel(model)) state["currentModel"] = model;
                }
                var thinking = acp != null ? acp.Thinking : SetupSanitize.Token(_currentThinking());
                if (thinking != null) state["currentThinking"] = thinking;
                if (requestId != null) state["requestId"] = requestId;
                if (error != null) state["error"] = error;
                _ui.Post(UiMessageTypes.SetupState, state, UiDelivery.State);
            }
        }

        public void UpdateLocalServerStatuses(IReadOnlyList<LocalServerStatusEntry> entries, bool publish = true)
        {
            var next = new Dictionary<string, LocalServerStatusEntry>(StringComparer.Ordinal);
            foreach (var entry in entries) next[entry.Id] = entry;
            bool disposed;
            lock (_lock)
            {
                _localServerStatuses = next;
                disposed = _disposed;
            }
            if (publish && !disposed) Publish();
        }

        public void MarkLocalServerOffline(string? id, string? code)
        {
            if (string.IsNullOrWhiteSpace(id) || !id!.StartsWith("local-", StringComparison.Ordinal)) return;
            var savedAddress = _credentials.LocalServers().OfType<JObject>()
                .FirstOrDefault(row => string.Equals((string?)row["id"], id, StringComparison.Ordinal))?["address"]?.Value<string>();
            bool disposed;
            lock (_lock)
            {
                if (_localServerStatuses == null) _localServerStatuses = new Dictionary<string, LocalServerStatusEntry>(StringComparer.Ordinal);
                var address = savedAddress ?? (_localServerStatuses.TryGetValue(id, out var existing) ? existing.Address : string.Empty);
                if (string.IsNullOrEmpty(address)) return;
                _localServerStatuses[id] = new LocalServerStatusEntry(id, address, "offline", 0, code);
                disposed = _disposed;
            }
            if (!disposed) Publish();
        }

        internal static JArray AnnotateLocalServers(JArray servers, IReadOnlyDictionary<string, LocalServerStatusEntry>? statuses, bool native, bool stale)
        {
            if (!native || statuses == null) return servers;
            foreach (var server in servers.OfType<JObject>())
            {
                var id = (string?)server["id"];
                var address = TrimTrailingSlashes((string?)server["address"]);
                if (id != null && statuses.TryGetValue(id, out var entry))
                {
                    if (string.Equals(TrimTrailingSlashes(entry.Address), address, StringComparison.OrdinalIgnoreCase))
                    {
                        server["status"] = entry.Status;
                        if (entry.Status == "offline")
                        {
                            var detail = PompSession.FormatLocalServerStatusDetail(entry.Code);
                            if (!string.IsNullOrEmpty(detail)) server["statusDetail"] = detail;
                        }
                    }
                    else if (stale && server.GetBool("shared") == true)
                    {
                        server["status"] = "restartRequired";
                    }
                }
                else if (stale && server.GetBool("shared") == true)
                {
                    server["status"] = "restartRequired";
                }
            }
            return servers;
        }

        private JArray LocalServersWithStatus(IReadOnlyDictionary<string, LocalServerStatusEntry>? statuses, bool native, bool stale) =>
            AnnotateLocalServers(_credentials.LocalServers(), statuses, native, stale);

        private static string TrimTrailingSlashes(string? address) =>
            string.IsNullOrWhiteSpace(address) ? string.Empty : address!.Trim().TrimEnd('/');

        public void BridgeStateChanged(BridgeState state)
        {
            lock (_lock)
            {
                if (state != BridgeState.Running)
                {
                    // A list belongs to the credentials and the model of one running process.
                    _models = null;
                    _modelsError = null;
                    _localServerStatuses = null;
                    _reconcileModels = false;
                    _thinkingLevels = null;
                }

                // Which model the editor choice means belongs to one running process too (the page asks again).
                ForgetEditorModel();
            }

            Publish();
            if (state == BridgeState.Running) ScheduleThinkingRefresh();
        }

        /// <summary>The session info changed its model or thinking level (<c>session/info</c>).</summary>
        public void SessionInfoChanged(bool modelChanged)
        {
            if (modelChanged)
            {
                // The levels a model offers depend on the model.
                bool editorKnown;
                lock (_lock)
                {
                    _thinkingLevels = null;
                    editorKnown = _editorEffective != null || _roleEffective.Count > 0;
                    ForgetEditorModel();
                }

                ScheduleThinkingRefresh();
                // "Same as chat" (and the automatic fallback) follow the chat model: show what it means now.
                if (editorKnown) Task.Run(async () => { await ResolveEditorModelAsync().ConfigureAwait(false); Publish(); }).Forget(_logger, "editor model refresh");
            }

            Publish();
        }

        /// <summary>
        /// A sign-in in another tab reached this engine without a restart: the cached model list is dropped, so the next model picker asks
        /// the engine again (the page asks when the state carries no list).
        /// </summary>
        public void ForgetModels()
        {
            lock (_lock)
            {
                _models = null;
                _modelsError = null;
                _reconcileModels = true;
            }

            Publish();
        }

        /// <summary>
        /// What every engine of the window starts with changed: each one launched before now runs with stale credentials (this tab's
        /// shows the restart notice, the other tabs' restart once idle). True when this engine is not running and should start now.
        /// </summary>
        private bool CredentialsChanged()
        {
            lock (_lock)
            {
                _models = null;
                _modelsError = null;
            }

            _credentialEpoch.Advance();
            return Acp?.Invoke() == null && _bridgeState() != BridgeState.Running;
        }

        /// <summary>
        /// Non-shared local model servers changed: sync them live into the running engine without advancing the restart epoch.
        /// Starts the engine only when no native engine is running yet (e.g. adding the first local server).
        /// </summary>
        private async Task<bool> LocalServersChangedAsync()
        {
            lock (_lock)
            {
                _models = null;
                _modelsError = null;
                ForgetEditorModel();
            }

            _credentialEpoch.AdvanceLocalServers(this);
            if (Acp?.Invoke() == null && _bridgeState() != BridgeState.Running) return true;
            if (!NativeRunning || !_settings.LoadOmpExtensions) return false;
            await ApplyLocalServersAsync().ConfigureAwait(false);
            return false;
        }

        private async Task ApplyLocalServersAsync()
        {
            try
            {
                await FetchModelsAsync(ModelListRefresh.SyncLocalServers).ConfigureAwait(false);
                _refreshInfo();
            }
            catch (Exception ex) when (ex is ProviderSetupException || ex is OmpBridgeException || ex is TimeoutException ||
                (ex is OperationCanceledException && !_token.IsCancellationRequested))
            {
                // Do not report a write error or repopulate the picker from an unconfirmed engine.
                _logger.Debug("Local model server sync did not complete: " + ex.GetType().Name);
                lock (_lock) _modelsError = SetupText.Get("모델 목록을 새로 고치지 못했습니다.", "The model list could not be refreshed.");
            }
        }

        /// <summary>Applies pending non-shared local server edits to this tab's running engine without restarting it.</summary>
        public async Task SyncLocalServersAsync()
        {
            try { await _commands.WaitAsync(_token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            try
            {
                if (_disposed || !NativeRunning || !_settings.LoadOmpExtensions || LocalServersPending?.Invoke() == false) return;
                lock (_lock)
                {
                    _models = null;
                    _modelsError = null;
                    ForgetEditorModel();
                }
                await ApplyLocalServersAsync().ConfigureAwait(false);
            }
            finally { _commands.Release(); }
            Publish();
        }

        /// <summary>
        /// The saved keys (or another process's sign-in) changed what omp sees: the helper's environment is stale, so it is ended (after a
        /// running sign-in, which must not be cut short) and a loaded provider list is read again from a fresh one.
        /// </summary>
        private void CredentialSourcesChanged()
        {
            bool defer;
            lock (_lock)
            {
                defer = _run != null;
                if (defer) _helperStale = true;
            }

            if (!defer) _helper.Kill("the saved credentials changed");
            ScheduleProvidersRefresh();
        }

        /// <summary>
        /// Refreshes provider state and credentials epoch after the startup update upgrades legacy <c>provider-keys.json</c>.
        /// </summary>
        internal void NotifyApiKeysUpgraded()
        {
            CredentialSourcesChanged();
            var restart = CredentialsChanged();
            Publish();
            if (restart) RestartSafelyAsync().Forget(_logger, "engine restart after API key upgrade");
        }

        private async Task RestartSafelyAsync()
        {
            if (_token.IsCancellationRequested) return;
            try { await _restart().ConfigureAwait(false); }
            catch (Exception) { _logger.Warn("The engine could not restart after provider credentials changed."); }
        }

        // ---- model sharing ----------------------------------------------------------------------------------------------

        private ModelShareService RequireModelShare() =>
            _modelShare ?? throw new ProviderSetupException(SetupText.Get("이 창에서는 모델 공유를 사용할 수 없습니다.", "Model sharing is not available here."));

        private static ProviderSetupException InvalidShareCommand() =>
            new ProviderSetupException(SetupText.Get("모델 공유 명령이 올바르지 않습니다.", "The model sharing command is invalid."));

        private static int SharePort(JObject request)
        {
            var port = request["port"]?.Type == JTokenType.Integer ? request.GetLong("port") : null;
            if (port == null || port < 1 || port > 65535)
                throw new ProviderSetupException(SetupText.Get("포트는 1에서 65535 사이의 숫자여야 합니다.", "The port must be a number from 1 to 65535."));
            return (int)port.Value;
        }

        /// <summary>The sharing state for the page, or null without a sharing service (a state that cannot be read is left out).</summary>
        private JObject? ModelShareState()
        {
            if (_modelShare == null) return null;
            try { return _modelShare.State(); }
            catch (Exception ex)
            {
                _logger.Warn("The model sharing state could not be read: " + ex.GetType().Name);
                return null;
            }
        }

        private void OnModelShareChanged(object? sender, EventArgs e) => Publish();

        /// <summary>
        /// Registers with another PC's model sharing (address + one-time code) and saves the result as a local model server; the caller
        /// restarts the engine. The code and the issued token never leave this method except into the encrypted store.
        /// </summary>
        private async Task ConnectSharedModelsAsync(JObject request)
        {
            var connection = await SharedModelConnector.ConnectAsync(Text(request, "address"), Text(request, "code"), _token).ConfigureAwait(false);
            var name = _credentials.SaveSharedServer(connection.ServerName, connection.Url, connection.Token, connection.CertificatePem);
            _logger.Info("Connected to another PC's shared models; saved as local model server \"" + name + "\".");
        }

        // ---- provider list (through the auth helper) --------------------------------------------------------------------

        private async Task ListProvidersAsync()
        {
            lock (_lock)
            {
                // The helper is busy with a sign-in; the list is read again when that ends.
                if (_run != null) return;
            }

            await RefreshProvidersAsync().ConfigureAwait(false);
        }

        /// <summary>Reads the provider list from the helper; the caller holds the command lock. A failure is recorded in <c>providersError</c> and thrown.</summary>
        private async Task RefreshProvidersAsync()
        {
            string message;
            try
            {
                var response = await _helper.SendAsync(new JObject { ["type"] = GetLoginProvidersCommand }, _providersTimeout, _token).ConfigureAwait(false);
                if (response.Success)
                {
                    var providers = ParseProviders(response.Data);
                    if (providers != null)
                    {
                        await LoadProviderAccountsAsync(providers).ConfigureAwait(false);
                        lock (_lock) { _providers = providers; _providersError = null; }
                        return;
                    }

                    message = SetupText.Get("공급자 목록이 올바르지 않습니다.", "The provider list is invalid.");
                }
                else message = SetupText.Get("공급자 목록을 가져오지 못했습니다.", "The provider list could not be loaded.");
            }
            catch (OperationCanceledException) { throw; }
            catch (ProviderSetupException ex) { message = ex.Message; }
            catch (AuthHelperStartException) { message = HelperStartText(); }
            catch (TimeoutException) { message = SetupText.Get("로그인이 제때 응답하지 않았습니다.", "Sign-in did not respond in time."); }
            catch (Exception ex)
            {
                _logger.Warn("The provider list could not be loaded: " + ex.GetType().Name);
                message = SetupText.Get("공급자 목록을 불러오지 못했습니다.", "The provider list could not be loaded.");
            }

            lock (_lock) _providersError = message;
            throw new ProviderSetupException(message);
        }

        /// <summary>Re-reads an already loaded provider list in the background (credentials changed under it).</summary>
        private void ScheduleProvidersRefresh()
        {
            lock (_lock)
            {
                if (_disposed || _providers == null) return;
            }

            Task.Run(async () =>
            {
                try { await _commands.WaitAsync(_token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                try
                {
                    lock (_lock)
                    {
                        if (_run != null) return; // The sign-in refreshes the list itself when it ends.
                    }

                    await RefreshProvidersAsync().ConfigureAwait(false);
                }
                catch (ProviderSetupException) { /* providersError is published below. */ }
                catch (OperationCanceledException) { return; }
                finally { _commands.Release(); }
                Publish();
            }).Forget(_logger, "provider list refresh");
        }

        /// <summary>
        /// Sign-in methods whose credentials are stored under another provider (omp's <c>storeCredentialsAs</c>, 18.8): the device-code login
        /// <c>openai-codex-device</c> stores as <c>openai-codex</c>, Z.AI's browser sign-in <c>zai-coding-plan</c> as <c>zai</c>,
        /// <c>devin-cli</c> / <c>devin-windsurf</c> as <c>devin</c>, and the 1-year token login <c>anthropic-long-lived</c> (19.2) as
        /// <c>anthropic</c>. omp's
        /// <c>get_login_providers</c> answers <c>authenticated</c> from the stored credential of the provider an entry stores as, and does not
        /// name that provider, so such an entry reads as signed in whenever the other one is and the page would list a second account for the
        /// same sign-in. The RPC has no field to derive it from: the table is the engine's own (<see cref="OmpProviderCatalog"/>).
        /// </summary>
        private static IReadOnlyDictionary<string, string> StoredUnder => OmpProviderCatalog.StoredUnder;

        private static bool IsNativeProvider(string id) =>
            !AcpCatalog.IsReserved(id) && (!StoredUnder.TryGetValue(id, out var storedAs) || !AcpCatalog.IsReserved(storedAs));

        private static JArray? ParseProviders(JToken? data)
        {
            var raw = (data as JObject)?["providers"] as JArray ?? data as JArray;
            if (raw == null) return null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var providers = new JArray();
            foreach (var item in raw.OfType<JObject>())
            {
                var id = Text(item, "id");
                if (id == null || !SetupSanitize.IsProviderId(id) || !IsNativeProvider(id) || !seen.Add(id)) continue;
                providers.Add(new JObject
                {
                    ["id"] = id,
                    ["name"] = SetupSanitize.Line(Text(item, "name"), 200) ?? id,
                    // An entry omp signs in to with a pasted API key belongs with the API keys, not with the subscription sign-ins.
                    ["kind"] = OmpProviderCatalog.IsApiKey(id) ? "apiKey" : "signIn",
                    // A sign-in method stays in the list (it is another way to sign in) but is never an account itself: the provider it stores as is.
                    ["authenticated"] = !StoredUnder.ContainsKey(id) && (item.GetBool("authenticated") ?? false),
                    ["available"] = item.GetBool("available") ?? true,
                });
                if (providers.Count == 256) break;
            }

            return providers;
        }

        private async Task LoadProviderAccountsAsync(JArray providers)
        {
            foreach (var item in providers.OfType<JObject>())
            {
                if (item.GetBool("authenticated") != true) continue;
                var id = Text(item, "id");
                if (id == null || StoredUnder.ContainsKey(id)) continue;
                try
                {
                    var response = await _helper.SendAsync(new JObject { ["type"] = GetLogoutAccountsCommand, ["providerId"] = id }, _providersTimeout, _token).ConfigureAwait(false);
                    if (response.Success)
                    {
                        var accounts = ParseLogoutAccounts(response.Data);
                        if (accounts != null) item["accounts"] = accounts;
                    }
                    else
                    {
                        _logger.Debug("Stored account listing was not available for " + id + ".");
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is TimeoutException || ex is AuthHelperStartException || ex is ProviderSetupException)
                {
                    _logger.Debug("Could not load stored accounts for " + id + ": " + ex.GetType().Name);
                    break;
                }
                catch (Exception ex)
                {
                    _logger.Debug("Could not load stored accounts for " + id + ": " + ex.GetType().Name);
                }
            }
        }

        internal static JArray? ParseLogoutAccounts(JToken? data)
        {
            var raw = (data as JObject)?["accounts"] as JArray ?? data as JArray;
            if (raw == null) return null;
            var seen = new HashSet<long>();
            var accounts = new JArray();
            foreach (var item in raw.OfType<JObject>())
            {
                if (OmpUsageReader.SafePositiveId(item["credentialId"]) is not long credentialId || !seen.Add(credentialId)) continue;
                var label = SetupSanitize.Line(Text(item, "label"), 200) ?? ("#" + credentialId.ToString(CultureInfo.InvariantCulture));
                var detail = SetupSanitize.Line(Text(item, "detail"), 200);
                var type = Text(item, "type") == "api_key" ? "api_key" : "oauth";
                var entry = new JObject
                {
                    ["credentialId"] = credentialId,
                    ["label"] = label,
                    ["type"] = type,
                    ["active"] = item.GetBool("active") ?? false,
                };
                if (detail != null) entry["detail"] = detail;
                accounts.Add(entry);
                if (accounts.Count == 64) break;
            }
            return accounts;
        }

        private string HelperStartText() => SetupText.Get(
            "로그인을 시작하지 못했습니다.",
            "Sign-in could not be started.");

        // ---- launches of omp that are not the chat engine ---------------------------------------------------------------

        /// <summary>
        /// The auth helper's launch: <c>omp</c> with <see cref="OmpAuthHelper.Arguments"/> in an empty folder of POMP's own; the
        /// environment is the host's plus the saved API keys and a closed <c>OPENAI_BASE_URL</c> (never a <c>POMP_*</c> variable).
        /// </summary>
        private OmpLaunchOptions BuildHelperLaunch()
        {
            var launch = NewAuxiliaryLaunch();
            foreach (var argument in OmpAuthHelper.Arguments) launch.Arguments.Add(argument);
            launch.Environment["OPENAI_BASE_URL"] = OmpAuthHelper.ClosedBaseUrl;
            return launch;
        }

        /// <summary>omp resolved like for the engine, started in <c>&lt;data&gt;\workspace</c> with the saved keys in its environment.</summary>
        private OmpLaunchOptions NewAuxiliaryLaunch()
        {
            var resolution = _resolver.Resolve(_settings.OmpExecutablePath, _environment.ExtensionDirectory);
            // The same engine policy as the chat engine (docs/architecture.md "엔진 버전"): a damaged bundled engine starts nothing.
            var refusal = BundledEngine.Refusal(resolution, _environment.ExtensionDirectory, out _);
            if (refusal != null) throw new ProviderSetupException(refusal);
            if (!resolution.Found) throw new ProviderSetupException(OmpNotFoundText());
            if (resolution.ConfiguredPathProblem != null)
                _logger.Warn(resolution.ConfiguredPathProblem + " Using " + resolution.Path + " (" + resolution.Source + ") instead.");
            var launch = new OmpLaunchOptions { ExecutablePath = resolution.Path!, WorkingDirectory = AuxiliaryWorkspace() };
            BundledEngine.UseOwnNatives(launch, _environment.DataDirectory);
            foreach (var pair in _credentials.GetLaunchEnvironment())
            {
                if (!pair.Key.StartsWith("POMP_", StringComparison.OrdinalIgnoreCase)) launch.Environment[pair.Key] = pair.Value;
            }

            // The pinned certificates of shared model servers, should this omp reach one.
            _credentials.ApplyLocalServersCertificates(launch.Environment);
            return launch;
        }

        private string AuxiliaryWorkspace()
        {
            try
            {
                return Directory.CreateDirectory(Path.Combine(Path.GetFullPath(_environment.DataDirectory), "workspace")).FullName;
            }
            catch (Exception)
            {
                throw new ProviderSetupException(SetupText.Get("POMP 데이터 폴더를 준비하지 못했습니다.", "The POMP data folder could not be prepared."));
            }
        }

        private static string OmpNotFoundText() => SetupText.Get(
            "POMP 에이전트 실행 파일을 찾을 수 없습니다.",
            "The POMP agent executable was not found.");

        // ---- models -----------------------------------------------------------------------------------------------------

        // A worker can use a different provider from the current chat. Do not change the chat model to discover its levels.
        private static JArray ModelThinkingLevels(JObject model)
        {
            var levels = new JArray();
            if (model["reasoning"] is not JValue { Value: true } ||
                model["thinking"] is not JObject thinking || thinking["efforts"] is not JArray efforts) return levels;
            foreach (var level in ThinkingAllowlist)
            {
                if (level is "off" or "auto" || !efforts.Any(e => e.Type == JTokenType.String && (string?)e == level)) continue;
                if (levels.Count == 0) levels.Add("off");
                levels.Add(level);
            }
            return levels;
        }

        private async Task<JArray> FetchModelsAsync(ModelListRefresh refresh)
        {
            if (!NativeRunning) throw new ProviderSetupException(SetupText.Get("연결되어 있지 않습니다.", "Not connected."));
            await _refreshModelSources(refresh, _token).ConfigureAwait(false);
            if (LocalServersPending?.Invoke() == true)
                throw new ProviderSetupException(SetupText.Get("로컬 서버 변경 사항을 기다리고 있습니다.", "Local server changes are pending."));
            var response = await _send(OmpCommands.GetAvailableModels(), _token).ConfigureAwait(false);
            if (!response.Success) throw new ProviderSetupException(SetupText.Get("모델 목록을 가져오지 못했습니다.", "The model list could not be loaded."));
            var raw = response.Data is JArray array ? array : (response.Data as JObject)?["models"] as JArray;
            if (raw == null) throw new ProviderSetupException(SetupText.Get("모델 목록이 올바르지 않습니다.", "The model list is invalid."));
            var rows = new List<JObject>(raw.Count);
            foreach (var item in raw.OfType<JObject>())
            {
                var provider = Text(item, "provider");
                var id = Text(item, "id");
                if (!ValidNativeModelPart(provider) || !ValidNativeModelPart(id)) continue;
                var model = new JObject { ["provider"] = provider, ["id"] = id, ["thinkingLevels"] = ModelThinkingLevels(item) };
                var name = Text(item, "name");
                if (!string.IsNullOrEmpty(name) && name!.Length <= 200 && !name.Any(char.IsControl)) model["name"] = name;
                rows.Add(model);
            }

            // Provider order is not a priority order: an entire account may follow a large gateway's models.
            var omitted = StateBudget.Fit(rows, 2);
            var models = new JArray(rows);
            if (!NativeRunning) throw new ProviderSetupException(SetupText.Get("모델 목록을 불러오는 중 연결이 끊겼습니다.", "The connection was lost while loading models."));
            lock (_lock)
            {
                _models = models;
                _modelsError = omitted == 0 ? null : SetupText.Get("목록 크기 제한으로 모델 {0}개를 표시하지 못했습니다.", "{0} models did not fit in the list.", omitted);
            }
            return models;
        }

        private async Task ListModelsAsync(bool online)
        {
            ModelListRefresh refresh;
            lock (_lock)
            {
                refresh = online ? ModelListRefresh.Online : _reconcileModels ? ModelListRefresh.Reconcile : ModelListRefresh.SavedServers;
                _reconcileModels = false;
            }
            try
            {
                await FetchModelsAsync(refresh).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var message = ex is ProviderSetupException ? ex.Message : SetupText.Get("모델 목록을 불러오지 못했습니다.", "Available models could not be loaded.");
                lock (_lock) { _modelsError = message; _reconcileModels |= refresh is ModelListRefresh.Online or ModelListRefresh.Reconcile; }
                throw new ProviderSetupException(message);
            }
        }

        private async Task SetModelAsync(JObject request)
        {
            var provider = Text(request, "provider");
            var id = Text(request, "modelId");
            if (!ValidNativeModelPart(provider) || !ValidNativeModelPart(id)) throw new ProviderSetupException(SetupText.Get("모델 공급자나 ID 형식이 올바르지 않습니다.", "Model provider or ID is invalid."));
            if (!NativeRunning) throw new ProviderSetupException(SetupText.Get("연결되어 있지 않습니다.", "Not connected."));
            var response = await _send(OmpCommands.SetModel(provider!, id!), _token).ConfigureAwait(false);
            if (!response.Success) throw new ProviderSetupException(SetupText.Get("그 모델을 선택하지 못했습니다.", "That model could not be selected."));
            // The engine has changed even if the ACP handoff cannot be confirmed.
            lock (_lock) _thinkingLevels = null;
            var refreshed = NativeModelSelected is { } selected && await selected(provider!, id!).ConfigureAwait(false);
            try
            {
                var levels = await FetchThinkingLevelsAsync().ConfigureAwait(false);
                lock (_lock) _thinkingLevels = levels;
            }
            catch (Exception) { /* The page can ask with listThinking. */ }

            if (!refreshed) _refreshInfo();
        }

        // ---- thinking level ---------------------------------------------------------------------------------------------

        private async Task<JArray> FetchThinkingLevelsAsync()
        {
            if (!NativeRunning) throw new ProviderSetupException(SetupText.Get("연결되어 있지 않습니다.", "Not connected."));
            var response = await _send(new JObject { ["type"] = GetThinkingLevelsCommand }, _token).ConfigureAwait(false);
            if (!response.Success) throw new ProviderSetupException(SetupText.Get("추론 수준 목록을 가져오지 못했습니다.", "The thinking levels could not be loaded."));
            var raw = response.Data is JArray array ? array : (response.Data as JObject)?["levels"] as JArray;
            if (raw == null) throw new ProviderSetupException(SetupText.Get("추론 수준 목록이 올바르지 않습니다.", "The thinking level list is invalid."));
            var levels = new JArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in raw)
            {
                var level = item.Type == JTokenType.String ? SetupSanitize.Token((string?)item) : null;
                // omp 19.6 lists its own Persistent run as an effort. POMP starts Persistent with its mode control, not with a level.
                if (level == null || level == "persistent" || !seen.Add(level)) continue;
                levels.Add(level);
                if (levels.Count == 16) break;
            }

            if (!NativeRunning) throw new ProviderSetupException(SetupText.Get("추론 수준 목록을 불러오는 중 연결이 끊겼습니다.", "The connection was lost while loading thinking levels."));
            return levels;
        }

        private async Task ListThinkingAsync()
        {
            var levels = await FetchThinkingLevelsAsync().ConfigureAwait(false);
            lock (_lock) _thinkingLevels = levels;
        }

        private async Task SetThinkingAsync(JObject request)
        {
            var level = Text(request, "level");
            bool allowed;
            lock (_lock)
            {
                // The last list says what the current model offers; without one only the known names pass.
                allowed = level != null && SetupSanitize.Token(level) == level
                    && (_thinkingLevels != null ? _thinkingLevels.Any(item => (string?)item == level) : ThinkingAllowlist.Contains(level));
            }

            if (!allowed) throw new ProviderSetupException(SetupText.Get("지원하지 않는 추론 수준입니다.", "Unsupported thinking level."));
            if (!NativeRunning) throw new ProviderSetupException(SetupText.Get("연결되어 있지 않습니다.", "Not connected."));
            var response = await _send(OmpCommands.SetThinkingLevel(level!), _token).ConfigureAwait(false);
            if (!response.Success) throw new ProviderSetupException(SetupText.Get("그 추론 수준을 적용하지 못했습니다.", "That thinking level could not be applied."));
            _refreshInfo();
        }

        /// <summary>Reads the thinking levels of the running engine in the background (the engine started or its model changed).</summary>
        private void ScheduleThinkingRefresh()
        {
            if (Acp?.Invoke() != null) return;
            lock (_lock)
            {
                if (_disposed || _thinkingRefreshQueued) return;
                _thinkingRefreshQueued = true;
            }

            Task.Run(async () =>
            {
                try
                {
                    await _commands.WaitAsync(_token).ConfigureAwait(false);
                    try
                    {
                        lock (_lock) _thinkingRefreshQueued = false;
                        if (Acp?.Invoke() != null) return;
                        var levels = await FetchThinkingLevelsAsync().ConfigureAwait(false);
                        lock (_lock) _thinkingLevels = levels;
                    }
                    finally { _commands.Release(); }
                }
                catch (Exception) { /* The page can ask with listThinking. */ }
                finally { lock (_lock) _thinkingRefreshQueued = false; }
                Publish();
            }).Forget(_logger, "thinking level refresh");
        }

        // ---- usage ------------------------------------------------------------------------------------------------------

        /// <summary>One request and completion number for both CLIs. Their timeouts run in parallel.</summary>
        private void StartUsage()
        {
            var native = NativeRunning;
            int? acpEpoch;
            lock (_lock)
            {
                if (_disposed) throw new OperationCanceledException();
                if (_usageLoading) return;
                _usageLoading = true;
                acpEpoch = _acpCatalog.Connected ? _acpEpoch : (int?)null;
            }

            // Validate the native executable before acknowledging listUsage. A connected CLI can
            // still report its own limits when native launch fails or no native session is running.
            OmpLaunchOptions? launch = null;
            string? error = null;
            try
            {
                if (native || !acpEpoch.HasValue)
                {
                    launch = NewAuxiliaryLaunch();
                    launch.Arguments.Add("usage");
                    launch.Arguments.Add("--json");
                }
            }
            catch (ProviderSetupException ex) when (acpEpoch.HasValue) { error = ex.Message; }
            catch
            {
                lock (_lock) _usageLoading = false;
                throw;
            }

            Task.Run(() => RunUsageAsync(launch, acpEpoch, error)).Forget(_logger, "account usage");
        }

        private async Task<JObject?> ReadAcpUsageAsync()
        {
            try
            {
                // agy owns its credentials. Never pass the omp key store, workspace config or a model prompt.
                var executable = FindAcpExecutable?.Invoke();
                if (string.IsNullOrWhiteSpace(executable)) return null;
                var launch = new OmpLaunchOptions
                {
                    ExecutablePath = executable!, WorkingDirectory = AuxiliaryWorkspace(), Arguments = { "usage", "--json" },
                };
                var text = await _runAcpUsage(launch, _token).ConfigureAwait(false);
                return OmpUsageReader.ParseAcpReport(text, DateTimeOffset.UtcNow);
            }
            catch (OperationCanceledException) when (_token.IsCancellationRequested) { return null; }
            catch (Exception ex)
            {
                _logger.Warn("Antigravity usage failed: " + ex.GetType().Name);
                return null;
            }
        }

        private async Task RunUsageAsync(OmpLaunchOptions? launch, int? acpEpoch, string? error)
        {
            var acp = acpEpoch.HasValue ? ReadAcpUsageAsync() : null;
            JObject? usage = null;
            try
            {
                if (launch != null)
                {
                    var text = await _runUsage(launch, _token).ConfigureAwait(false);
                    usage = OmpUsageReader.Parse(text, DateTimeOffset.UtcNow);
                }
                else if (error == null) usage = new JObject { ["reports"] = new JArray(), ["fetchedAt"] = DateTimeOffset.UtcNow.ToString("O") };
            }
            catch (OperationCanceledException)
            {
                lock (_lock) _usageLoading = false;
                return;
            }
            catch (ProviderSetupException ex) { error = ex.Message; }
            catch (Exception ex)
            {
                _logger.Warn("omp usage failed: " + ex.GetType().Name);
                error = SetupText.Get("사용량을 불러오지 못했습니다.", "Usage could not be loaded.");
            }

            var acpReport = acp == null ? null : await acp.ConfigureAwait(false);
            lock (_lock)
            {
                if (_disposed) return;
                _usageLoading = false;
                if (acpEpoch == _acpEpoch)
                {
                    _acpChecked = true;
                    _acpReport = acpReport;
                }
                _usage = usage ?? OmpUsageReader.WithError(_usage, error ?? string.Empty, DateTimeOffset.UtcNow);
                // generatedAt is the provider's clock, not a completion token. Failures deliberately retain it.
                _usage["revision"] = ++_usageRevision;
            }

            Publish();
        }

        // ---- shared helpers ---------------------------------------------------------------------------------------------

        private static bool IsReservedModel(JObject? model) =>
            model != null && (AcpCatalog.IsReserved(Text(model, "provider")) || AcpCatalog.IsReserved(Text(model, "id")));

        internal static bool ValidNativeModelPart(string? text) =>
            !string.IsNullOrWhiteSpace(text) && text!.Length <= 200 && !text.Any(char.IsControl) && !AcpCatalog.IsReserved(text);
        private static string? Text(JObject value, string field) => value[field]?.Type == JTokenType.String ? (string?)value[field] : null;

        private static void DefaultOpenUrl(string url)
        {
            // The URL was validated as an absolute http(s) address: the shell opens it in the default browser.
            using (Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })) { }
        }

        public void Dispose()
        {
            LoginRun? run;
            IProviderLoginProcess? console;
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                run = _run;
                console = _login;
                _run = null;
                _login = null;
            }

            try { run?.Cts.Cancel(); }
            catch (Exception) { /* Shutdown is best effort. */ }
            try { console?.Kill(); }
            catch (Exception) { _logger.Warn("The provider login console could not be stopped during shutdown."); }
            try { console?.Dispose(); }
            catch (Exception) { /* Shutdown is best effort. */ }
            if (_modelShare != null) _modelShare.Changed -= OnModelShareChanged;
            _acpCatalog.Changed -= OnAcpCatalogChanged;
            _helper.Dispose();
        }
    }

    /// <summary>Setup texts shown in the chat in the language chosen in POMP's options; Visual Studio's language by default (never credential material).</summary>
    internal static class SetupText
    {
        public static string Get(string korean, string english) =>
            PompLanguage.Pick(korean, english);

        public static string Get(string korean, string english, params object?[] values) => PompLanguage.Pick(korean, english, values);
    }

    /// <summary>Text that omp or a provider supplied and the setup page shows: bounded, without control or bidi/zero-width characters.</summary>
    internal static class SetupSanitize
    {
        private static readonly Regex ProviderId = new Regex("\\A[a-z0-9][a-z0-9.-]{0,63}\\z", RegexOptions.CultureInvariant);
        public static bool IsProviderId(string text) => ProviderId.IsMatch(text);

        /// <summary>One line of at most <paramref name="max"/> characters (whitespace runs become one space); null when nothing is left.</summary>
        public static string? Line(string? text, int max) => Clean(text, max, false);

        /// <summary>Like <see cref="Line"/> but keeps line breaks (at most one blank line in a row).</summary>
        public static string? Block(string? text, int max) => Clean(text, max, true);

        /// <summary>A short name such as a thinking level: a letter, then letters, digits, <c>-</c> or <c>_</c> (at most 32 characters).</summary>
        public static string? Token(string? text)
        {
            if (string.IsNullOrEmpty(text) || text!.Length > 32 || !char.IsLetter(text[0])) return null;
            foreach (var c in text)
            {
                if (!(c < 128 && (char.IsLetterOrDigit(c) || c == '-' || c == '_'))) return null;
            }

            return text;
        }

        private static string? Clean(string? text, int max, bool keepLineBreaks)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var builder = new StringBuilder(Math.Min(text!.Length, max + 2));
            var pendingBreaks = 0;
            var pendingSpace = false;
            for (var i = 0; i < text.Length && builder.Length < max; i++)
            {
                var c = text[i];
                if (c == '\r' || c == '\n')
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    if (keepLineBreaks) pendingBreaks++;
                    else pendingSpace = true;
                    continue;
                }

                if (char.IsWhiteSpace(c)) { pendingSpace = true; continue; }
                if (char.IsControl(c)) continue;
                var category = char.GetUnicodeCategory(c);
                if (category == UnicodeCategory.Format || category == UnicodeCategory.OtherNotAssigned || category == UnicodeCategory.PrivateUse) continue;
                var width = 1;
                if (char.IsSurrogate(c))
                {
                    if (!(char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))) continue;
                    width = 2;
                }

                // The separator in front of a character counts too: the result never exceeds max.
                var separator = builder.Length == 0 ? 0 : pendingBreaks > 0 ? Math.Min(pendingBreaks, 2) : pendingSpace ? 1 : 0;
                if (builder.Length + separator + width > max) break;
                if (separator > 0) builder.Append(pendingBreaks > 0 ? '\n' : ' ', separator);
                pendingBreaks = 0;
                pendingSpace = false;
                builder.Append(c);
                if (width == 2) builder.Append(text[++i]);
            }

            return builder.Length == 0 ? null : builder.ToString();
        }
    }
}
