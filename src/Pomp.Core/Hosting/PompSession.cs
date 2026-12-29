using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Adapters;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Internal;
using Pomp.Json;
using Pomp.Permissions;
using Pomp.Protocol;
using Pomp.Tools;
using Pomp.Ui;
using Pomp.Features;

namespace Pomp.Hosting
{
    /// <summary>Tunables of <see cref="PompSession"/> that tests shrink; the defaults are the production values.</summary>
    internal sealed class PompSessionOptions
    {
        public OmpBridgeOptions Bridge { get; set; } = new OmpBridgeOptions();

        /// <summary>Id of the host process used for <c>POMP_STATE_DIR</c>; defaults to the current process.</summary>
        public int? HostProcessId { get; set; }

        public TimeSpan StateRefreshInterval { get; set; } = TimeSpan.FromSeconds(2);

        public TimeSpan SolutionChangeDebounce { get; set; } = TimeSpan.FromMilliseconds(750);

        public TimeSpan AdapterTimeout { get; set; } = TimeSpan.FromSeconds(2);

        public TimeSpan PromptTimeout { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// How long an engine may take to get ready. After 30 s it is often alive and still starting: the first start after an install or update
        /// waits while the virus scanner checks the new files, and a busy PC is slow. Ending it then only makes the next attempt start over.
        /// </summary>
        public TimeSpan EngineStartTimeout { get; set; } = TimeSpan.FromSeconds(90);

        /// <summary>After a successful abort, how long an idle omp may take to report the stopped turns before the host ends them.</summary>
        public TimeSpan StopSettleDelay { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>Executable lookup; tests inject one that does not depend on the machine.</summary>
        public OmpExecutableResolver? Resolver { get; set; }

        internal Func<string?>? AntigravityCliLocator { get; set; }
        internal IOmpProcessLauncher? AcpLauncher { get; set; }
        internal AcpCatalog AcpCatalog { get; } = new AcpCatalog();
        internal readonly KnowledgeBatchCoordinator KnowledgeBatches = new KnowledgeBatchCoordinator();
        internal readonly KnowledgeUpdatePrompts KnowledgeUpdates = new KnowledgeUpdatePrompts();

        /// <summary>Usage metrics sink (tests); by default the session keeps <see cref="UsageMetrics.FileName"/> in the data folder.</summary>
        public UsageMetrics? Metrics { get; set; }

        /// <summary>Interactive (console) login process factory; tests never open a real console.</summary>
        public Func<ProcessStartInfo, IProviderLoginProcess>? StartProviderLogin { get; set; }

        /// <summary>Opens a sign-in page in the default browser (only ever called with an absolute http(s) address); tests record instead.</summary>
        public Action<string>? OpenUrl { get; set; }

        /// <summary>How long the auth helper omp (RPC sign-in) lives without a command in flight; a running sign-in is never idle.</summary>
        public TimeSpan AuthHelperIdleTimeout { get; set; } = TimeSpan.FromMinutes(2);

        /// <summary>How long the auth helper may take to start (until omp's ready frame): the same engine, see <see cref="EngineStartTimeout"/>.</summary>
        public TimeSpan AuthHelperStartTimeout { get; set; } = TimeSpan.FromSeconds(90);

        /// <summary>Time limit of <c>get_login_providers</c> on the auth helper.</summary>
        public TimeSpan AuthHelperProvidersTimeout { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>Time limit of one RPC sign-in; the helper is ended when it expires.</summary>
        public TimeSpan AuthHelperLoginTimeout { get; set; } = TimeSpan.FromMinutes(15);

        /// <summary>Time limit of one <c>omp usage --json</c> run.</summary>
        public TimeSpan UsageTimeout { get; set; } = TimeSpan.FromSeconds(45);

        /// <summary>
        /// Runs <c>omp usage --json</c> and returns its output (tests); by default it is started through the session's process launcher with
        /// <see cref="UsageTimeout"/> and a 2 MiB output limit.
        /// </summary>
        public Func<OmpLaunchOptions, CancellationToken, Task<string>>? RunUsage { get; set; }

        /// <summary>User profile home directory for agent roles (tests); defaults to user profile.</summary>
        public string? UserHome { get; set; }

        /// <summary>User teams directory (tests); defaults to %APPDATA%\Pomp\teams.</summary>
        public string? UserTeamsDirectory { get; set; }

        /// <summary>This PC's model sharing (one per Visual Studio process); null when the host offers none.</summary>
        public Features.ModelShare.ModelShareService? ModelShare { get; set; }
    }

    /// <summary>
    /// The chat session orchestrator (design Layer 2): owns one omp process bridge and connects it with the chat UI, the host tool
    /// dispatcher, the permission gate and the Visual Studio adapters. It launches omp with the arguments of architecture.md §4, keeps
    /// <c>vs-state.json</c> current, translates omp frames into the UI protocol (docs/ui-protocol.md) and UI messages into omp
    /// commands, and answers omp's approval prompts and extension dialogs through the UI.
    /// A conversation host constructs one per open conversation after registering its host tools in <paramref name="registry"/>.
    /// </summary>
    public sealed partial class PompSession : IPompSession
    {
        private readonly IPompSettings _settings;
        private readonly IOmpProcessLauncher _processLauncher;
        private readonly IPompHostEnvironment _environment;
        private readonly IVsAdapterFactory _adapters;
        private readonly ICustomToolRegistry _registry;
        private readonly IPompLogger _logger;
        private readonly PompSessionOptions _options;
        private readonly OmpProcessBridge _bridge;
        private readonly UiHub _ui;
        private readonly ProviderCredentialStore _providerCredentials;
        private readonly ProviderSetup _providerSetup;
        private readonly GoalRunner _goalRunner;
        private readonly TerminalJobs _terminalJobs;
        private readonly InteractiveTerminal _interactiveTerminal;
        private readonly BackgroundAgents _backgroundAgents;
        private readonly ProjectHookController? _projectHooks;
        /// <summary>IDE save/build events for routine event rules (docs/architecture.md §8.10); separate from the .pomp/hooks scripts.</summary>
        private readonly IProjectEventSource? _projectEvents;
        private readonly CodeReviewController? _codeReview;
        private readonly ProblemsController _problems;
        private readonly AdvisorController _advisors;
        private readonly CodeSearchTool? _codeSearch;
        private readonly PermissionGate _gate;
        private readonly HostToolDispatcher _dispatcher;
        private readonly EditorContextBuilder _contextBuilder;
        private readonly VsStateWriter _vsState;
        private readonly OmpExecutableResolver _resolver;
        private readonly OmpInstaller _installer;
        private readonly SerialQueue _commands;
        private readonly SerialQueue _sessionReferences;
        private readonly SerialQueue _diskEdits;
        private readonly CancellationTokenSource _disposeCts = new CancellationTokenSource();
        private readonly int _hostProcessId;
        private readonly bool _managedWorkspace;
        private readonly UsageMetrics _metrics;
        private readonly bool _ownsMetrics;
        // A conversation host assigns each engine a private guard/VS state and config overlay.
        private readonly string _engineKey = Guid.NewGuid().ToString("N");
        // The window's credential changes (shared by every tab of a conversation host) and the count this engine was launched with.
        private readonly CredentialEpoch _credentialEpoch;
        private int _engineCredentialEpoch;
        private int _credentialRestart;
        private int _syncedLocalServersGeneration;
        private int _localServersSyncing;
        private string? _localModelsToken;
        /// <summary>True while the engine runs with credentials from before the window's latest change (it lacks new keys or shared servers).</summary>
        internal bool EngineCredentialsStale => !IsAcp && Volatile.Read(ref _engineCredentialEpoch) != _credentialEpoch.Current;
        /// <summary>True while non-shared local model servers changed after the last live sync to this engine.</summary>
        internal bool LocalServersSyncPending => !IsAcp && _settings.LoadOmpExtensions && Volatile.Read(ref _syncedLocalServersGeneration) != _credentialEpoch.LocalServersGeneration;

        /// <summary>
        /// A background tab's engine that runs with credentials older than the window's latest change restarts once nothing is in flight
        /// (its conversation is restored); a busy one is asked again when its run ends. The selected tab is not restarted here: it shows
        /// the restart notice instead.
        /// </summary>
        internal void RestartIfCredentialsStale()
        {
            if (Volatile.Read(ref _disposed) == 1 || !EngineCredentialsStale || _bridge.State != BridgeState.Running || SessionChangeBusy()) return;
            if (Interlocked.CompareExchange(ref _credentialRestart, 1, 0) != 0) return;
            _logger.Info("A background conversation's engine restarts with the changed accounts and model servers.");
            Task.Run(async () =>
            {
                try { await RestartAsync(_disposeCts.Token).ConfigureAwait(false); }
                catch (ObjectDisposedException) { }
                finally { Volatile.Write(ref _credentialRestart, 0); }
            }).Forget(_logger, "restart with the changed credentials");
        }
        /// <summary>Publishes this tab's setup state again (its restart notice follows its own engine; a background tab's state is cached for its next visit).</summary>
        internal void PublishSetupState()
        {
            if (Volatile.Read(ref _disposed) == 0) _providerSetup.Publish();
        }
        /// <summary>A sign-in made by <paramref name="origin"/> (another tab's setup) is live for this engine too: its model list is read again.</summary>
        internal void ForgetModelList(object? origin)
        {
            if (Volatile.Read(ref _disposed) == 0 && !ReferenceEquals(origin, _providerSetup)) _providerSetup.ForgetModels();
        }

        /// <summary>Non-shared local servers changed in another tab: drop cached models and sync this engine once idle.</summary>
        internal void SyncLocalServersFromOtherTab(object? origin)
        {
            if (Volatile.Read(ref _disposed) != 0 || ReferenceEquals(origin, _providerSetup)) return;
            _providerSetup.ForgetModels();
            SyncLocalServersIfNeeded();
        }

        internal void SyncLocalServersIfNeeded()
        {
            if (Volatile.Read(ref _disposed) == 1 || !LocalServersSyncPending || _bridge.State != BridgeState.Running || SessionChangeBusy()) return;
            if (Interlocked.CompareExchange(ref _localServersSyncing, 1, 0) != 0) return;
            var before = Volatile.Read(ref _syncedLocalServersGeneration);
            Task.Run(async () =>
            {
                try { await _providerSetup.SyncLocalServersAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { }
                catch (OperationCanceledException) { }
                finally
                {
                    Volatile.Write(ref _localServersSyncing, 0);
                    if (Volatile.Read(ref _syncedLocalServersGeneration) != before && LocalServersSyncPending)
                        SyncLocalServersIfNeeded();
                }
            }).Forget(_logger, "sync local model servers");
        }
        internal event EventHandler? ConversationStateChanged;
        internal string? ConversationId { get { lock (_stateLock) return _info.SessionId; } }
        // Recovery claims its saved journal before a newly starting process reports any id.
        // Do not start a second writer in the gap between host initialization and get_state.
        internal (string Root, string? Id) JournalOwner
        {
            get { lock (_stateLock) return (_managedInitialSession != null ? _recoveryRoot : _workingDirectory, _managedInitialSession ?? _info.SessionId); }
        }
        internal string? ConversationFile { get { lock (_stateLock) return _sessionFile; } }
        internal bool ConversationRunning { get { lock (_stateLock) return _info.IsStreaming || _info.HasPendingAsyncWork || _turns.Count > 0; } }
        internal bool ConversationWaiting => _ui.PendingRequestCount > 0;
        private bool _awaitingTurnSettlement;
        internal bool HasWorkAtRisk
        {
            get
            {
                // A tab may not yet have an authoritative get_state after activation. That blocks engine
                // reuse, but is not work that closing VS would lose. Attribute late work to an admitted turn.
                lock (_stateLock)
                    if (_admittingChat > 0 || _turns.Count > 0 || _chatQueue.Count > 0 || _awaitingTurnSettlement || _info.HasPendingAsyncWork) return true;
                return ConversationWaiting || _dispatcher.ActiveCount != 0 || _terminalJobs.HasUnfinishedWork || _interactiveTerminal.HasUnfinishedWork ||
                    _goalRunner.IsExecuting || Volatile.Read(ref _explicitEditorRequests) != 0;
            }
        }
        internal string? ConversationName { get { lock (_stateLock) return _info.SessionName; } }
        internal string? ConversationTitle { get { var name = ConversationName; return !string.IsNullOrWhiteSpace(name) ? name : _ui.FirstPromptTitle(); } }
        internal ConversationPartnerPayload ConversationPartner { get { lock (_stateLock) return CopyPartner(_partner); } }
        private volatile bool _hiddenBackground;
        internal bool IsHiddenBackground => _hiddenBackground;
        internal void SetHiddenBackground(bool value) => _hiddenBackground = value;
        internal string? ConversationSlot { get; private set; }
        internal void SetConversationSlot(string? slot) { lock (_stateLock) ConversationSlot = slot; }
        internal string ConversationRoot { get { lock (_stateLock) return _workingDirectory; } }
        internal ConversationTabsStatePayload GetConversationTabs(string root, Dictionary<(string, string?), string?> titles, ConversationTabStore.Snapshot? tabs) =>
            TabsView(includePlan: false, workspace: root, titles: titles, tabs: tabs);
        internal Task RunHistoryCommandAsync(JObject args, Func<string, string, bool>? ownedElsewhere = null,
            Func<string, string, string, CancellationToken, Task<bool>>? renameElsewhere = null) =>
            _commands.Enqueue(() => HandleRecentSessionsAsync(args, ownedElsewhere, renameElsewhere: renameElsewhere));
        internal void InitializeConversation(string root, string? id, string? file, ConversationPartnerPayload? partner, string? slot = null,
            bool acp = false, string? modelId = null, bool explicitModel = false)
        {
            _explicitInitialModel = explicitModel;
            ConfigureAcp(root, id, partner, acp, modelId);
            lock (_stateLock)
            {
                _recoveryRoot = root;
                _recoverySession = id;
                _recoveryFile = file;
                _newConversationPartner = partner == null ? null : CopyPartner(partner);
                if (partner != null) _partner = CopyPartner(partner);
                ConversationSlot = slot;
                _managedInitialSession = id;
                _managedInitialTranscriptReady = id == null;
            }
        }
        // An explicit first-turn choice owns backend selection and applies the partner before the selected model.
        private bool _explicitInitialModel;
        private string? _managedInitialSession;
        private bool _managedInitialTranscriptReady = true;
        // The conversation host checked this root's origin before its first store read; the engine start reports what it found.
        private WorkspaceOrigin.Outcome? _adoptedWorkspaceOrigin;
        internal void AdoptWorkspaceOrigin(WorkspaceOrigin.Outcome origin) { lock (_stateLock) _adoptedWorkspaceOrigin = origin; }
        internal void FreezeWorkspace() { Interlocked.Exchange(ref _workspaceSwitching, 1); _gate.ResetSession(); }
        private void NotifyConversationChanged()
        {
            ConversationStateChanged?.Invoke(this, EventArgs.Empty);
            SyncLocalServersIfNeeded();
        }
        internal void UnfreezeWorkspace() => Interlocked.Exchange(ref _workspaceSwitching, 0);

        private readonly object _stateLock = new object();
        // Guards _lastHelloJson only (the JSON of the host/hello last built for the page); never held while posting.
        private readonly object _helloLock = new object();
        private string? _lastHelloJson;
        private BridgeStatePayload _bridgeState = new BridgeStatePayload { State = BridgeState.Stopped };
        private SessionInfoPayload _info = new SessionInfoPayload();
        private string _infoJson = string.Empty;
        private CancellationTokenSource _epoch = new CancellationTokenSource();
        private OmpConnection? _epochConnection;
        private readonly WorkspaceTrust _workspaceTrust;
        private string _workingDirectory = string.Empty;
        private bool _staleStateCleaned;
        private bool _refreshRunning;
        private bool _refreshQueued;

        // Bumped by prompt admission/completion and streaming events (_stateLock): older get_state replies cannot clear activity.
        private long _streamingRevision;
        private Timer? _solutionTimer;
        private int _disposed;

        // Set when a solution/folder opens or closes, cleared when omp (re)starts or the root turned out unchanged: in between, the
        // running omp still belongs to the previous workspace while host tools would act on the newly opened one.
        private int _workspaceSwitching;

        /// <param name="settings">User settings (options page).</param>
        /// <param name="environment">Facts about the IDE/extension; provides the workspace root.</param>
        /// <param name="adapters">Visual Studio adapters (editor context, <c>vs-state.json</c>, solution change notifications).</param>
        /// <param name="registry">Host tools, already filled by the composition root; they are offered to omp during every handshake.</param>
        /// <param name="logger">Log sink.</param>
        /// <param name="launcher">Process launcher; defaults to <see cref="SystemOmpProcessLauncher"/>.</param>
        public PompSession(
            IPompSettings settings,
            IPompHostEnvironment environment,
            IVsAdapterFactory adapters,
            ICustomToolRegistry registry,
            IPompLogger logger,
            IOmpProcessLauncher? launcher = null)
            : this(settings, environment, adapters, registry, logger, launcher, null)
        {
        }

        internal PompSession(
            IPompSettings settings,
            IPompHostEnvironment environment,
            IVsAdapterFactory adapters,
            ICustomToolRegistry registry,
            IPompLogger logger,
            IOmpProcessLauncher? launcher,
            PompSessionOptions? options,
            bool managedWorkspace = false,
            CredentialEpoch? credentialEpoch = null,
            WorkspaceTrust? workspaceTrust = null)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _environment = environment ?? throw new ArgumentNullException(nameof(environment));
            _adapters = adapters ?? throw new ArgumentNullException(nameof(adapters));
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _logger = logger ?? NullPompLogger.Instance;
            _options = options ?? new PompSessionOptions();
            if (OmpExtensionArguments.FindPackageDirectory(environment.ExtensionDirectory) is string package)
            {
                try { GetAgentRoster().SeedDefaultTeam(package); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _logger.Warn("Could not initialize the default user team: " + ex.Message); }
            }
            _resolver = _options.Resolver ?? new OmpExecutableResolver();
            _hostProcessId = _options.HostProcessId ?? CurrentProcessId();
            _managedWorkspace = managedWorkspace;
            _credentialEpoch = credentialEpoch ?? new CredentialEpoch();
            _engineCredentialEpoch = _credentialEpoch.Current;
            _syncedLocalServersGeneration = _credentialEpoch.LocalServersGeneration;

            _ownsMetrics = _options.Metrics == null;
            _metrics = _options.Metrics ?? new UsageMetrics(MetricsPath(environment), _logger);
            _commands = new SerialQueue(_logger);
            _sessionReferences = new SerialQueue(_logger);
            _diskEdits = new SerialQueue(_logger);
            _ui = new UiHub(_logger, () =>
            {
                lock (_stateLock)
                    foreach (var turn in _turns.Values) return turn.PromptId;
                return null;
            }, scopePermissionIds: managedWorkspace);
            // "Always allow" is remembered per workspace: the root the running omp was started in.
            _gate = new PermissionGate(settings, _ui, _logger, _metrics, () => Volatile.Read(ref _workingDirectory))
            {
                AskEveryTime = RunAsksEveryApproval, UserHome = _options.UserHome, DataDirectory = environment.DataDirectory,
            };
            _workspaceTrust = workspaceTrust ?? new WorkspaceTrust(environment.DataDirectory, ToolResourceFiles.Home(_options.UserHome), _logger);
            if (adapters is IInstalledSkillAdapters skillAdapters) { _installedSkills = new InstalledSkills(skillAdapters.InstalledSkills); registry.Register(_installedSkills); }
            _terminalJobs = new TerminalJobs(environment, _ui);
            _terminalJobs.ResolveSessionId = invocation => { lock (_stateLock) return !_sessionSwitchUncertain && (invocation.Origin == null || ReferenceEquals(invocation.Origin, _epochConnection)) ? _info.SessionId ?? "" : ""; };
            registry.Register(_terminalJobs.RunTool()); registry.Register(_terminalJobs.StatusTool());
            // POMP's own shortcuts and settings for the model (read-only), so "which key / where is the setting" has an answer.
            registry.Register(new PompSettingsTool(settings, environment));
            _isolationResults = CreateIsolationResults(adapters, environment);
            if (adapters is IIsolatedExecutionAdapters isolated)
                registry.Register(new IsolatedExecutionTool(adapters.TextBuffers, isolated.IsolatedRunner, environment, () => (settings as IIsolatedExecutionSettings)?.EnableExperimentalIsolation == true));
            if (adapters is ICodeIndexAdapters codeAdapters)
            {
                _codeSearch = new CodeSearchTool(codeAdapters.CodeSource, environment, settings, _ui);
                registry.Register(_codeSearch);
                registry.Register(new ContextOutlineTool(codeAdapters.CodeSource, environment, ReadContextBudgetAsync));
                registry.Register(new CodeSummaryTool(codeAdapters.CodeSource, environment));
            }
            if (adapters is ICodeReviewAdapters reviewAdapters)
            {
                _codeReview = new CodeReviewController(reviewAdapters.CodeReview, environment, _ui, CurrentReviewReporter);
                registry.Register(_codeReview.ReviewTool()); registry.Register(_codeReview.ReportTool());
            }
            _problems = new ProblemsController(adapters, environment, _codeReview, _ui);
            _advisors = new AdvisorController(_ui, adapters.Editor, _workspaceTrust, () => _settings.LoadDiscoveredOmpExtensions, CaptureAdvisorContext, SendAdvisorAsync,
                Path.Combine(Path.GetFullPath(_environment.DataDirectory), "exports"));
            // The sign-in helper and `omp usage` start through the same launcher as the engine (tests substitute it for all three).
            var processLauncher = launcher ?? new SystemOmpProcessLauncher(_logger);
            _processLauncher = processLauncher;
            _installer = new OmpInstaller(_resolver, processLauncher, _logger);
            _bridge = new OmpProcessBridge(
                BuildLaunchOptionsAsync,
                processLauncher,
                registry,
                _logger,
                _options.Bridge, VerifyEnginePoliciesAsync,
                () => _packageLoaded ? HostControlTools.NativeDefinitions(_environment is IDesktopControl) : Array.Empty<HostToolDefinition>());
            _options.AcpCatalog.BindStore(environment.DataDirectory, _logger);
            _providerCredentials = new ProviderCredentialStore(environment.DataDirectory, _logger);
            _providerSetup = new ProviderSetup(_providerCredentials, settings, environment, _resolver, processLauncher, _options, _ui,
                () => ChatBridgeState, (command, token) => _bridge.SendCommandAsync(command, TimeSpan.FromSeconds(15), token),
                CurrentSetupModel, CurrentSetupThinking, RequestInfoRefresh, () => RestartAsync(_disposeCts.Token), _credentialEpoch,
                () => EngineCredentialsStale, RefreshModelSourcesAsync, _logger, _disposeCts.Token, _installer)
            {
                ResolveEditorModel = ResolveEditorModelAsync,
                ResolveModels = ResolveModelsAsync,
                Acp = () => _acpClient,
                FindAcpExecutable = _options.AntigravityCliLocator ?? (() => AgentClients.AcpExecutable.Find(string.IsNullOrWhiteSpace(ConversationRoot) ? null : new PathGuard(ConversationRoot))),
                AcpConfigurationChanged = PublishAcpInfo,
                HasNativeEngine = () => !IsAcp && _bridge.State == BridgeState.Running,
                CurrentSessionId = () => ConversationId,
                LocalServersPending = () => LocalServersSyncPending,
                ConnectAcp = ConnectAcpAsync,
                DisconnectAcp = () => (AcpLogoutRequested ?? DisconnectAcp)(),
                SelectAcpModel = SelectAcpModelAsync,
                NativeModelSelected = DeselectAcpAsync,
            };
            _interactiveTerminal = new InteractiveTerminal((command, token) => _bridge.SendCommandAsync(command, TimeSpan.FromSeconds(10), token), environment, _ui, _gate,
                () => (settings as IInteractiveTerminalSettings)?.EnableInteractiveTerminal == true,
                () => { lock (_stateLock) { if (_sessionSwitchUncertain) return "Conversation switch is unconfirmed."; } return AutomationApprovalBlock(); });
            registry.Register(_interactiveTerminal);
            _backgroundAgents = new BackgroundAgents((command, token) => _bridge.SendCommandAsync(command, TimeSpan.FromSeconds(10), token), environment, _ui);
            _backgroundAgents.JobObserved = ObserveRunJob;
            _backgroundAgents.StopMember = StopMemberAsync;
            _tabs = new ConversationTabStore(environment.DataDirectory, _logger);
            registry.Register(new CaseFeedbackTool(this));
            registry.Register(new KnowledgeProposalTool(this));
            registry.Register(new ManageKnowledgeTool(this));
            registry.Register(new ManageSkillsTool(this));
            registry.Register(new ManageMcpTool(this));
            _dispatcher = new HostToolDispatcher(registry, _gate, (frame, token) => _bridge.SendFrameAsync(frame, token), _logger);
            _dispatcher.AdmissionCheck = (invocation, kind) => WorkspaceSwitchBlock()
                ?? ProjectExecutionPolicy.CheckTool(_workingDirectory, invocation.ToolName, invocation.Arguments, ToolRoots())
                ?? ProjectExecutionPolicy.CheckHostPermission(_workingDirectory, kind)
                ?? (kind == Pomp.Permissions.PermissionKind.None ? null : AutomationApprovalBlock());
            _dispatcher.OwnerContext = () => EditorSessionContext;
            _contextBuilder = new EditorContextBuilder(adapters, _logger, CurrentEditorContextLimits, path => RequireEditorRead(path));
            _vsState = new VsStateWriter(adapters, _logger, _options.AdapterTimeout);

            if (adapters is IProjectEventAdapters events)
            {
                _projectHooks = new ProjectHookController(events.ProjectEvents, environment, _gate, _terminalJobs, _ui, () => { lock (_stateLock) return _info.IsStreaming || _info.HasPendingAsyncWork || _sessionSwitchUncertain; });
                _projectEvents = events.ProjectEvents;
                _projectEvents.Occurred += OnProjectEventForRules;
            }
            _goalRunner = new GoalRunner(GoalContinuationReady, QueueGoalContinuationAsync, ConversationTokens, (level, text) => PostNotice(level, text));
            registry.Register(new GoalRequestTool(this));
            registry.Register(new ChatSessionsTool(this));
            _ui.SnapshotProvider = BuildSnapshot;
            _ui.PanelSnapshotProvider = () => BuildPanelSnapshot(includeTabs: false);
            _ui.CommandReceived += OnUiCommand;
            _ui.PageReady += OnPageReady;
            _ui.Ready += OnUiReady;
            _ui.PendingRequestsChanged += OnPendingRequestsChanged;
            _dispatcher.Completed += OnHostToolCompleted;
            _bridge.StateChanged += OnBridgeStateChanged;
            _bridge.FrameReceived += OnFrameReceived;
            _bridge.DiagnosticReceived += OnDiagnostic;
            _bridge.ConnectionStarted += OnConnectionStarted;
            _bridge.ConnectionEnded += OnConnectionEnded;
            PompLanguage.Changed += OnHelloSettingsChanged;
            _settings.Changed += OnHelloSettingsChanged;
            if (!managedWorkspace)
            {
                try { _adapters.Solution.SolutionChanged += OnSolutionChanged; }
                catch (Exception ex) { _logger.Warn("Could not subscribe to solution changes: " + ex.Message); }
            }
            SubscribeSharedResources();
        }

        /// <inheritdoc />
        public IOmpProcessBridge Bridge => _bridge;

        /// <inheritdoc />
        public void AttachUi(IUiChannel channel)
        {
            ThrowIfDisposed();
            _ui.Attach(channel);
        }

        internal void ResumeTab(IUiChannel channel)
        {
            // The correlated switch has already completed. Like a page's ui/ready handler, a failed snapshot cannot undo it.
            try { _ui.HandleReady(channel, resumeTab: true); }
            catch (Exception ex) { _logger.Error("Failed to restore the selected conversation's UI.", ex); }
        }

        /// <inheritdoc />
        public void DetachUi(IUiChannel channel)
        {
            _ui.Detach(channel);
            StopUnattendedDictation();
            // A page can disappear between its one-shot activation and the matching chat/send.
            lock (_stateLock)
                if (_oneShotRestore != null || _modeRequestPending) _commands.Enqueue(RestoreUnusedModeAsync);
        }

        internal Action? AcpLogoutRequested { get; set; }

        /// <inheritdoc />
        public async Task EnsureStartedAsync(CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            if (IsAcp)
            {
                await StartAcpAsync(restart: false, cancellationToken).ConfigureAwait(false);
                return;
            }
            VerifyAcpCatalog();
            switch (_bridge.State)
            {
                case BridgeState.Running:
                case BridgeState.Failed:
                case BridgeState.Stopping:
                    // Failed needs an explicit restart (the UI offers one); nothing to wait for otherwise.
                    return;
            }

            try
            {
                await _bridge.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OmpBridgeException ex)
            {
                Task? relaunch;
                lock (_stateLock) relaunch = _relaunch?.Task;
                if (relaunch != null) await relaunch.WithCancellation(cancellationToken).ConfigureAwait(false);
                // Already reported through bridge/state and the log (a refusal such as an untrusted workspace, once as information).
                else if (ex.Reason == null) _logger.Warn("omp did not start: " + ex.Message);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The bridge was stopped while we waited.
            }
        }

        /// <inheritdoc />
        public async Task RestartAsync(CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            PauseChatQueue(PompLanguage.Pick("다시 시작했어요.", "Restarted."));
            if (IsAcp)
            {
                await StartAcpAsync(restart: true, cancellationToken).ConfigureAwait(false);
                return;
            }
            try
            {
                await _bridge.RestartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OmpBridgeException ex)
            {
                if (ex.Reason == null) _logger.Warn("omp did not restart: " + ex.Message);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        /// <summary>
        /// Stops a reply that still runs, so its engine records what it has written. Closing several conversations asks all of them first:
        /// their engines then finish side by side while each <see cref="Dispose"/> waits for its own.
        /// </summary>
        internal void StopForClose()
        {
            lock (_stateLock) if (_turns.Count == 0 || _turns.Values.All(turn => turn.StopRequested) && _lastChatStop != null) return;
            QueueChatStop().Forget(_logger, "stop before closing");
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            StopForClose();

            try
            {
                _adapters.Solution.SolutionChanged -= OnSolutionChanged;
            }
            catch (Exception)
            {
                // Best effort.
            }

            Timer? solutionTimer;
            Task? stop;
            lock (_stateLock)
            {
                solutionTimer = _solutionTimer;
                stop = _lastChatStop;
                _solutionTimer = null;
                _hostRun?.Timer?.Dispose();
                _hostRun = null;
            }

            solutionTimer?.Dispose();
            StopKnowledgeBatch();
            _bridge.StateChanged -= OnBridgeStateChanged;
            if (!IsAcp) _bridge.FrameReceived += OnClosingFrame;
            _bridge.FrameReceived -= OnFrameReceived;
            _bridge.DiagnosticReceived -= OnDiagnostic;
            _bridge.ConnectionStarted -= OnConnectionStarted;
            _bridge.ConnectionEnded -= OnConnectionEnded;
            PompLanguage.Changed -= OnHelloSettingsChanged;
            _settings.Changed -= OnHelloSettingsChanged;
            _ui.CommandReceived -= OnUiCommand;
            _ui.PageReady -= OnPageReady;
            _ui.Ready -= OnUiReady;
            _ui.PendingRequestsChanged -= OnPendingRequestsChanged;
            UnsubscribeSharedResources();
            // An explicit stop is queued behind the prompt. Let omp record its partial message and close
            // the journal on stdin EOF before Dispose kills the process. Never wait indefinitely for a tool.
            var grace = _options.Bridge.GracefulStopTimeout;
            if (stop != null && IsAcp)
            {
                // The run ends once the CLI has confirmed the cancellation.
                bool Ended() { lock (_stateLock) return _acpRun == null; }
                if (!SpinWait.SpinUntil(() => stop.IsCompleted && Ended(), grace))
                    _logger.Warn("Closing the conversation before Antigravity confirmed its stop.");
            }
            else if (!IsAcp)
            {
                if (stop != null && !AsyncUtil.WaitForAsync(stop, grace).GetAwaiter().GetResult())
                    _logger.Warn("Closing the conversation before omp confirmed its stop.");
                // Before omp's stdin closes: its journal is the only place that keeps an Antigravity reply of this conversation.
                if (FlushRelayRecordsForClose(grace) || stop != null)
                {
                    var shutdown = _bridge.StopAsync(false, CancellationToken.None);
                    shutdown.Forget(_logger, "closing the stopped conversation");
                    if (!AsyncUtil.WaitForAsync(shutdown, grace).GetAwaiter().GetResult())
                        _logger.Warn("The stopped conversation did not finish closing within the shutdown grace period.");
                }
                _bridge.FrameReceived -= OnClosingFrame;
            }

            EndOpenRuns();

            Cancel(_disposeCts);
            if (IsAcp) CloseAcp();
            else ReleaseAcpSelection();
            CancelComposerPrediction();
            _taskApprovalDetails.Clear();
            _providerSetup.Dispose();
            CancelEpoch();
            DisposeComputerOwner();
            _goalRunner.Dispose();
            _isolationResults?.Dispose();
            _projectHooks?.Dispose();
            if (_projectEvents != null) _projectEvents.Occurred -= OnProjectEventForRules;
            _terminalJobs.Dispose();
            _interactiveTerminal.Dispose();
            _backgroundAgents.Dispose();
            _problems.Dispose();
            _advisors.Dispose();
            _codeReview?.Dispose();
            _codeSearch?.Dispose();
            _dispatcher.Dispose();
            _dispatcher.Completed -= OnHostToolCompleted;
            _bridge.Dispose();
            // After omp has ended: until then a stopped call could still write.
            _writeHolds.Dispose();
            try { File.Delete(Path.Combine(Path.GetFullPath(_environment.DataDirectory), "omp", "pomp-overlay-" + _engineKey + ".yml")); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _logger.Debug("Could not remove the engine overlay: " + ex.Message); }
            _ui.Dispose();
            lock (_knowledgeStateFileLock) _vsState.DeleteDirectory();
            _vsState.Dispose();
            if (_ownsMetrics)
            {
                _metrics.Dispose();
                _logger.Info(_metrics.Describe());
            }
        }

        /// <summary>The turns closing cut off: no engine event ends them any more, and their history entries would say "running" for good.</summary>
        private void EndOpenRuns()
        {
            TurnState[] open;
            lock (_stateLock) open = _turns.Values.Where(turn => turn.History != null && turn.RunId != null).ToArray();
            foreach (var turn in open)
            {
                try { turn.History!.End(turn.RunId!, "aborted"); }
                catch (Exception ex) { _logger.Warn("Run history could not be saved: " + ex.Message); }
            }
        }

        private static string? MetricsPath(IPompHostEnvironment environment)
        {
            try
            {
                var directory = environment.DataDirectory;
                return string.IsNullOrWhiteSpace(directory) ? null : Path.Combine(Path.GetFullPath(directory), UsageMetrics.FileName);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is System.Security.SecurityException)
            {
                return null;
            }
        }

        /// <summary>
        /// Every <c>ui/ready</c>, also a reloaded page on the same channel: the states that are not part of the snapshot are sent again
        /// (a reloaded page starts without them).
        /// </summary>
        private void OnUiReady(object? sender, bool resumeTab)
        {
            _providerSetup.Publish();
            _isolationResults?.Publish();
            var resumedRoot = resumeTab ? ConversationRoot : "";
            _terminalJobs.Publish();
            _interactiveTerminal.Publish();
            _projectHooks?.Publish();
            _backgroundAgents.Publish();
            if (resumedRoot.Length == 0 || !_problems.TryPublishSnapshot(resumedRoot))
                _problems.RefreshAsync(_disposeCts.Token).Forget(_logger, "problems snapshot");
            _advisors.Publish();
            _codeSearch?.Publish();
        }

        /// <summary>The first <c>ui/ready</c> of an attached page (after <see cref="OnUiReady"/>): one-time warm-up and the first-render time.</summary>
        private void OnPageReady(object? sender, TimeSpan elapsed)
        {
            if (!IsAcp) _backgroundAgents.InitializeAsync().Forget(_logger, "background task metadata");
            _codeSearch?.WarmAsync(false, _disposeCts.Token).Forget(_logger, "warm code index");
            _metrics.Time("ui.pageReady", elapsed);
            _logger.Info("The chat page was ready " + (long)elapsed.TotalMilliseconds + " ms after the tool window attached it.");
        }

        /// <summary>Host tool metrics, including per-file outcomes of buffer edits (the design's edit-accuracy metric).</summary>
        private void OnHostToolCompleted(object? sender, HostToolCompletedEventArgs e)
        {
            if (e.Cancelled)
            {
                _metrics.Count("tool." + e.ToolName + ".cancelled");
                return;
            }

            _metrics.Count("tool." + e.ToolName + (e.IsError ? ".error" : ".ok"));
            _metrics.Time("tool." + e.ToolName, e.ExecutionDuration);
            if (e.ToolName == HostToolNames.EditBufferHashline && e.Details?["files"] is JArray files)
            {
                foreach (var file in files.OfType<JObject>())
                {
                    if (file["status"]?.Type == JTokenType.String)
                    {
                        _metrics.Count("edit." + (string?)file["status"]);
                    }
                }
            }
        }

        // ---- launch ----------------------------------------------------------------------------------------------

        private ToolFileRoots ToolRoots(string? worktree = null) => new ToolFileRoots(worktree, _options.UserHome, _environment.DataDirectory);

        /// <summary>Everything needed for one omp start; called by the bridge for every attempt (also automatic restarts).</summary>
        private async Task<OmpLaunchOptions> BuildLaunchOptionsAsync(CancellationToken cancellationToken)
        {
            var resolution = await ResolveEngineAsync(cancellationToken).ConfigureAwait(false);
            var dataDirectory = Path.GetFullPath(_environment.DataDirectory);
            var root = await ResolveWorkspaceRootAsync(dataDirectory, cancellationToken).ConfigureAwait(false);
            // A managed child belongs to the workspace it was created for, including on
            // automatic restart during a solution change. Only the host creates the new owner.
            lock (_stateLock)
                if (_managedWorkspace && !string.Equals(NormalizePath(root), NormalizePath(_recoveryRoot), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 바뀌었어요.", "Workspace changed."));
            CheckApprovedMcpLaunch(root);
            // omp applies no project trust (docs/architecture.md "작업 영역 신뢰"): engine configuration in the workspace that the user
            // has not trusted as it is now keeps omp from starting there; the chat shows what would run.
            Volatile.Write(ref _launchTrustRoot, NormalizePath(root));
            Volatile.Write(ref _trustedKnowledgeRoot, "");
            var trust = _workspaceTrust.Evaluate(root, _settings.LoadDiscoveredOmpExtensions);
            PublishTrust(trust);
            if (trust.Required && !trust.Trusted)
                throw new OmpBridgeException(PompLanguage.Pick("이 작업 영역의 설정을 신뢰하지 않았어요.", "This workspace's configuration is not trusted."), BridgeFailureReasons.WorkspaceTrustRequired);

            // A .pomp copied from another project keeps only its settings; a moved project keeps its history (WorkspaceOrigin).
            try { ReportWorkspaceOrigin(await WorkspaceOrigin.ReconcileAsync(root, _environment as IPompRecycleBin, _logger, cancellationToken).ConfigureAwait(false)); }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { _logger.Warn("Could not check where this workspace's POMP data came from: " + ex.Message); }
            WorkspaceOrigin.Outcome? adoptedOrigin;
            lock (_stateLock) { adoptedOrigin = _adoptedWorkspaceOrigin; _adoptedWorkspaceOrigin = null; }
            if (adoptedOrigin != null) ReportWorkspaceOrigin(adoptedOrigin);
            InitializeKnowledge(root);

            // omp treats any --config overlay problem as a hard startup error: the file must exist (absolute path) before the spawn.
            var overlayPath = Path.Combine(dataDirectory, "omp", "pomp-overlay-" + _engineKey + ".yml");
            var hostTools = _registry.GetDefinitions().Select(definition => definition.Name).ToList();
            var blockNetwork = _settings.BlockOmpNetworkTools;

            var stateDirectory = Path.Combine(dataDirectory, "state", _hostProcessId.ToString(CultureInfo.InvariantCulture), _engineKey);
            try
            {
                // The state file only feeds omp's pre-edit guard: failing to provide it must not stop omp from starting.
                CleanStaleStateDirectories(Path.Combine(dataDirectory, "state"));
                WorkerDirectories.DeleteStale(dataDirectory, _hostProcessId, IsProcessRunning, _logger);
                _vsState.SetDirectory(stateDirectory);
                await _vsState.WriteAsync(true, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _logger.Warn("Could not prepare vs-state.json: " + ex.Message);
            }

            var package = OmpExtensionArguments.FindPackageDirectory(_environment.ExtensionDirectory);
            var loadPackage = _packageLoaded = _settings.LoadOmpExtensions && package != null;
            // The disk guard is independent of both optional extensions and the project rule file.
            if ((package != null || ProjectExecutionPolicy.Exists(root)) && !OmpExtensionArguments.ContainsModule(_environment.ExtensionDirectory, "./extensions/permissions.ts"))
                throw new OmpBridgeException(PompLanguage.Pick("작업 영역 파일 보호를 적용할 수 없어요.", "Workspace file protection cannot be enforced."));
            // Subagents cannot ask for approval: without the extension's guard keeping them away, neither computer nor browser use runs.
            var computerGuardInstalled = loadPackage && OmpExtensionArguments.ContainsModule(_environment.ExtensionDirectory, "./extensions/computer-guard.ts");
            var computer = PrepareComputerUse(stateDirectory, computerGuardInstalled, blockNetwork);
            // Isolated tasks only with the extension that limits them to isolation teams (docs/architecture.md §8.11).
            var worktreeBase = loadPackage && OmpExtensionArguments.ContainsModule(_environment.ExtensionDirectory, "./extensions/teams.ts") ? ProjectData.Folder(root, "wt") : null;
            // The conversations live in the workspace's .pomp folder.
            var sessionDirectory = ProjectData.Sessions(root);
            // The project's roles reach omp as a copy in a plugin folder (never .pomp itself, whose skills and commands omp would load too).
            string? pluginDirectory = null;
            try { pluginDirectory = new AgentRoster(root, _options.UserHome, _options.UserTeamsDirectory).SyncEngineAgents(_environment.ExtensionDirectory); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _logger.Warn("Could not prepare the project roles for the engine: " + ex.Message); }
            ConfigureQuestionPolicy(dataDirectory);
            var extensionArguments = OmpExtensionArguments.ChatPolicies(package, loadPackage, _questionPolicyInstalled);
            lock (_overlayRewriteLock)
                WriteOverlay(overlayPath, root, hostTools, blockNetwork ? OmpNetworkTools.Names : null, computer, worktreeBase);
            // omp loads the .env of the folder it is started in (before --cwd moves it into the workspace): start it in POMP's own
            // folder so a repository's .env can never set provider endpoints, proxies or keys for the engine.
            var launchDirectory = Path.Combine(dataDirectory, "workspace");
            Directory.CreateDirectory(launchDirectory);
            var launch = new OmpLaunchOptions { ExecutablePath = resolution.Path!, WorkingDirectory = launchDirectory, HandshakeTimeout = _options.EngineStartTimeout };
            var launchModel = LaunchModel() ?? string.Empty;
            var launchThinking = _settings.ThinkingLevel ?? string.Empty;
            lock (_stateLock)
            {
                // A launch with another Model or Thinking level setting than the one before: recovery keeps the new values.
                if (_launchSettingsKnown)
                {
                    _modelSettingChanged |= !string.Equals(launchModel, _launchedModel, StringComparison.Ordinal);
                    _thinkingSettingChanged |= !string.Equals(launchThinking, _launchedThinking, StringComparison.Ordinal);
                }
                _launchSettingsKnown = true; _launchedModel = launchModel; _launchedThinking = launchThinking; _launchSerial++;
            }
            foreach (var argument in OmpLaunchArguments.Build(
                root,
                overlayPath,
                _settings.LoadDiscoveredOmpExtensions,
                extensionArguments,
                LaunchModel(),
                _settings.ThinkingLevel,
                ArgumentSplitter.Split(_settings.ExtraArguments),
                sessionDirectory,
                pluginDirectory))
            {
                launch.Arguments.Add(argument);
            }

            // Counted before the credentials are read: a change while this launch is built leaves the engine stale, never missed.
            Volatile.Write(ref _engineCredentialEpoch, _credentialEpoch.Current);
            Volatile.Write(ref _syncedLocalServersGeneration, _credentialEpoch.LocalServersGeneration);
            // The store emits only allowlisted API-key names; host-owned POMP_* values are assigned afterwards.
            foreach (var pair in _providerCredentials.GetLaunchEnvironment())
            {
                if (!pair.Key.StartsWith("POMP_", StringComparison.OrdinalIgnoreCase)) launch.Environment[pair.Key] = pair.Value;
            }

            // The model servers the user saved in the account tab; the POMP extension registers them (extensions/local-models.ts).
            // Servers shared by another PC are reached over TLS with a pinned certificate that only this omp trusts (NODE_EXTRA_CA_CERTS).
            var localServers = _providerCredentials.LocalServersLaunchValue();
            if (localServers != null)
            {
                launch.Environment["POMP_LOCAL_MODELS"] = localServers;
                _providerCredentials.ApplyLocalServersCertificates(launch.Environment);
            }
            if (_settings.LoadOmpExtensions)
            {
                var syncToken = CreateLocalModelsToken();
                lock (_stateLock) _localModelsToken = syncToken;
                launch.Environment["POMP_LOCAL_MODELS_TOKEN"] = syncToken;
            }
            else
            {
                lock (_stateLock) _localModelsToken = null;
            }
            launch.Environment["POMP_HOST"] = "1";
            launch.Environment["POMP_NATIVE_WORKER"] = "0";
            launch.Environment["POMP_HOST_VERSION"] = _environment.HostVersion ?? string.Empty;
            launch.Environment["POMP_VS_VERSION"] = _environment.VsVersion ?? string.Empty;
            launch.Environment["POMP_SOLUTION_ROOT"] = root;
            launch.Environment["POMP_STATE_DIR"] = stateDirectory;
            launch.Environment["POMP_DATA_DIR"] = dataDirectory;
            launch.Environment["POMP_USER_HOME"] = ToolResourceFiles.Home(_options.UserHome);
            // Explicit .pomp skill aliases must honor the same live switches as native /skill:<name>.
            launch.Environment["POMP_SKILL_OVERLAY"] = overlayPath;
            // An automation run's tab runs unattended: no edit-plan card or question dialog waits for someone who is not there (the guard reads a missing file as OFF).
            if (_questionPolicyInstalled) launch.Environment["POMP_QUESTIONS_FILE"] = _unattended ? ChatQuestionPreference.UnattendedFilePath(dataDirectory) : ChatQuestionPreference.FilePath(dataDirectory);
            // Isolated members work in copies under this folder; the permission guard accepts exactly those as their working directory.
            if (worktreeBase != null) launch.Environment["POMP_WORKTREE_BASE"] = worktreeBase;

            // The omp-side package only recommends host tools that this host really offers (the same list as set_host_tools).
            launch.Environment["POMP_HOST_TOOLS"] = string.Join(",", hostTools);

            // Read by the omp extension's network guard, which also blocks read of an http(s) URL (no per-tool policy can).
            launch.Environment["POMP_NETWORK"] = blockNetwork ? "block" : "allow";

            // Read by the extension's computer guard: with browser control on, subagents never get Eval (they would drive it unasked).
            launch.Environment["POMP_BROWSER"] = computer.Browser ? "1" : "0";

            // Read by the extension's verification gate: with the "Verify after edits" option off, the gate never nudges.
            launch.Environment["POMP_VERIFY_GATE"] = _settings.VerifyAfterEdits ? "1" : "0";

            // Read by the extension's command output (VS status, guard), which shows in the chat in the POMP language.
            launch.Environment["POMP_LANGUAGE"] = PompLanguage.Current.Code;

            // omp's own tool-issue reporting (the report_issue tool, sent to the engine vendor's collector) is for omp's development.
            // Left on, the model spends a tool call on such a report whenever a tool surprises it.
            launch.Environment["PI_AUTO_QA"] = "0";

            // Since 19.0 omp runs named bash services, PTYs, language servers and shared MCP servers in one per-user daemon that
            // every omp process on the machine joins. This engine's job object cannot be left (WindowsJobObject), so a daemon it
            // starts dies with it, taking the units of other conversations and of the user's own omp terminals along. A daemon
            // directory of this engine's own keeps those apart: its background work lives and ends with this engine alone.
            launch.Environment["OMP_DAEMON_DIR"] = Path.Combine(stateDirectory, "daemon");

            lock (_stateLock)
            {
                if (!string.Equals(NormalizePath(root), NormalizePath(_workingDirectory), StringComparison.OrdinalIgnoreCase))
                {
                    _sessionFile = null;
                    _sessionFolderRoot = "";
                    if (_workingDirectory.Length > 0) _managedInitialSession = null;
                }
                _workingDirectory = root;
                // Pin the actual launch argv, not a subsequently changed profile setting.
                _runningMcpFiles = new NativeMcpConfig(root, _options.UserHome, LaunchProfile(launch.Arguments as IReadOnlyList<string> ?? launch.Arguments.ToArray()), launchDirectory);
                _mcpEditedDuringLaunch = false;
            }

            PublishKnowledgeChanged();
            // After the root is current: the role memory the extension reads belongs to this workspace (docs/architecture.md §8.9).
            PrepareRoleMemory(stateDirectory);
            return launch;
        }

        private async Task<string> ResolveWorkspaceRootAsync(string dataDirectory, CancellationToken cancellationToken)
        {
            string? root = null;
            try
            {
                root = await _environment.GetWorkspaceRootAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _logger.Warn("Could not determine the workspace root: " + ex.Message);
            }

            if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
            {
                return root!;
            }

            // An empty folder of pomp's own, never the user profile: omp's reads are approved without asking.
            var fallback = Path.Combine(dataDirectory, "workspace");
            Directory.CreateDirectory(fallback);
            _logger.Warn("The workspace root '" + root + "' is not usable; starting omp in '" + fallback + "'.");
            return fallback;
        }

        /// <summary>Removes state folders left behind by Visual Studio processes that no longer exist (crash, kill).</summary>
        private void CleanStaleStateDirectories(string stateRoot)
        {
            if (_staleStateCleaned)
            {
                return;
            }

            _staleStateCleaned = true;
            try
            {
                if (!Directory.Exists(stateRoot))
                {
                    return;
                }

                foreach (var directory in Directory.GetDirectories(stateRoot))
                {
                    if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid == _hostProcessId)
                    {
                        continue;
                    }

                    if (IsProcessRunning(pid))
                    {
                        continue;
                    }

                    try
                    {
                        Directory.Delete(directory, true);
                    }
                    catch (Exception ex)
                    {
                        _logger.Debug("Could not delete the stale state folder '" + directory + "': " + ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Debug("Stale state folder cleanup failed: " + ex.Message);
            }
        }

        private static bool IsProcessRunning(int pid)
        {
            try
            {
                using (var process = Process.GetProcessById(pid))
                {
                    return !process.HasExited;
                }
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (Exception)
            {
                // Access denied etc.: assume it is alive and leave the folder alone.
                return true;
            }
        }

        private static int CurrentProcessId()
        {
            using (var process = Process.GetCurrentProcess())
            {
                return process.Id;
            }
        }

        // ---- bridge state ------------------------------------------------------------------------------------------

        private void OnBridgeStateChanged(object? sender, BridgeStateChangedEventArgs e)
        {
            BridgeStatePayload payload;
            var refusedModel = _settings.Model;
            TaskCompletionSource<bool>? relaunch = null;
            lock (_stateLock)
            {
                payload = new BridgeStatePayload
                {
                    State = e.State,
                    Message = e.Message,
                    Attempt = e.Attempt > 0 ? (int?)e.Attempt : null,
                    NextRetryMs = e.NextRetryIn.HasValue ? (int?)Math.Min(int.MaxValue, (long)e.NextRetryIn.Value.TotalMilliseconds) : null,
                    Reason = e.Reason,
                };
                _bridgeState = payload;
                // omp exits at start-up when its --model is no longer in its list: start once more with omp's own default model.
                if (e.State == BridgeState.Failed && e.Reason == BridgeFailureReasons.ModelNotFound && !string.IsNullOrWhiteSpace(refusedModel) && refusedModel != _refusedModel)
                {
                    _refusedModel = refusedModel;
                    relaunch = _relaunch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            _ui.Post(UiMessageTypes.BridgeState, payload, UiDelivery.State);

            if (e.State == BridgeState.Running)
            {
                ApplyExtendedContextSetting(); // also catch Apply between writing the launch overlay and reaching Running
                ApplyModelRoleSettings();
                OnRunning();
            }
            ObserveAdvisorContext();
            _providerSetup.BridgeStateChanged(e.State);
            ComputerBridgeStateChanged(e.State);
            DictationBridgeStateChanged(e.State);
            ResourceBridgeStateChanged(e.State);
            MainInstructionsBridgeStateChanged(e.State);
            NotifyConversationChanged();
            if (relaunch != null)
            {
                PostNotice("warning", PompLanguage.Pick("저장된 모델 {0}을(를) 찾을 수 없어 기본 모델로 시작해요.", "The saved model {0} was not found; starting with the default model.", refusedModel!.Trim()));
                Task.Run(() => StartWithoutSavedModelAsync(relaunch)).Forget(_logger, "start without the saved model");
            }
            else if (e.State == BridgeState.Failed || e.State == BridgeState.Stopped) EndUnstartedRecovery(payload);
        }

        // The configured model omp refused at start-up; launches leave it out until the setting names another model.
        private string? _refusedModel;
        // The second start while it is under way: the failure of the first is not the conversation's (_stateLock).
        private TaskCompletionSource<bool>? _relaunch;

        /// <summary>omp was started with POMP's whole extension. Without it nothing switches the modes, teams and screen control on.</summary>
        private volatile bool _packageLoaded;
        // The Model and Thinking level settings of the latest launch, and whether either differed from the launch before it. Until a
        // recovery has applied them, the conversation's earlier model or level is not put back over the new setting (_stateLock).
        private bool _launchSettingsKnown, _modelSettingChanged, _thinkingSettingChanged;
        private string _launchedModel = string.Empty, _launchedThinking = string.Empty;
        private long _launchSerial;

        private string? LaunchModel()
        {
            var model = _settings.Model;
            lock (_stateLock) return AcpCatalog.IsReserved(model) || (model != null && model == _refusedModel) ? null : model;
        }

        private async Task StartWithoutSavedModelAsync(TaskCompletionSource<bool> relaunch)
        {
            try { await _bridge.StartAsync(CancellationToken.None).ConfigureAwait(false); }
            finally
            {
                lock (_stateLock) if (_relaunch == relaunch) _relaunch = null;
                relaunch.TrySetResult(true);
            }
        }

        private JObject? CurrentSetupModel()
        {
            lock (_stateLock)
            {
                var model = DisplayInfoLocked(_info).Model;
                return model == null ? null : new JObject { ["provider"] = model.Provider, ["id"] = model.Id };
            }
        }

        private string? CurrentSetupThinking()
        {
            lock (_stateLock)
            {
                return DisplayInfoLocked(_info).ThinkingLevel;
            }
        }

        private void OnRunning()
        {
            PostHelloIfChanged();
            PublishRunningCommands();
            _backgroundAgents.Connect();
            _interactiveTerminal.Connect();
            _interactiveTerminal.ProbeAsync(_disposeCts.Token).Forget(_logger, "terminal capability");
            _vsState.Start(_options.StateRefreshInterval);
            _commands.Enqueue(RecoverSessionAsync);
            // The command list may have been read before the recovery was queued.
            _commands.Enqueue(RequestProviderCatalogAsync);
        }

        /// <summary>
        /// A new omp process exists: everything it asks of the user belongs to a fresh epoch (raised before its first frame). It is a
        /// new omp session too (crash recovery, restart, other workspace), so "allow for this session" grants end here.
        /// </summary>
        private void OnConnectionStarted(object? sender, EventArgs e)
        {
            _metrics.Count("omp.started");
            _gate.ResetSession();
            Interlocked.Exchange(ref _workspaceSwitching, 0);
            BeginEpoch();
        }

        /// <summary>Why a tool call or approval must not run now: the open solution changed and omp has not restarted in it yet.</summary>
        private string? WorkspaceSwitchBlock() => Volatile.Read(ref _workspaceSwitching) == 1
            ? PompLanguage.Pick("작업 영역이 바뀌는 중이에요.", "The workspace is changing.")
            : null;

        /// <summary>The omp process went away: everything that depended on it is finished.</summary>
        private void OnConnectionEnded(object? sender, ConnectionEndedEventArgs e)
        {
            if (!e.StoppedByHost)
            {
                _metrics.Count("omp.lost");
            }

            _vsState.Stop();
            _goalRunner?.Stop(PompLanguage.Pick("연결이 끊겨서 목표 실행을 중지했어요.", "Goal execution stopped because the connection was lost."));
            PauseChatQueue(PompLanguage.Pick("연결이 끊겼어요.", "Disconnected."));
            _backgroundAgents.Disconnect();
            _interactiveTerminal.Disconnect();
            _projectHooks?.SetSession(_workingDirectory, "");
            // A restart by the host ends turns as stopped. One that never got out was not stopped by the user: its text returns.
            if (e.StoppedByHost && !_disposeCts.IsCancellationRequested)
                lock (_stateLock)
                    foreach (var pending in _turns.Values)
                        if (!pending.Submitted && !UserStoppedLocked(pending))
                            pending.Refusal ??= PompLanguage.Pick("메시지를 보내기 전에 연결이 끊겼어요.", "The connection was lost before the message was sent.");
            CancelEpoch();
            ReleaseAcpSelection();
            ClearRestoredHistory();
            ClearMode();
            ClearCommands();
            _dispatcher.CancelAll();

            // Close the in-flight messages and tool cards first: the UI finalizes whatever is still open when the turn ends.
            ResetStreamingState(e.StoppedByHost ? PompLanguage.Pick("연결이 중지됐어요", "The connection was stopped") : e.Message);
            EndAllTurns(
                e.StoppedByHost ? "aborted" : "error",
                e.StoppedByHost ? null : new UiErrorInfo { Code = "connection_lost", Message = e.Message, Retryable = true });
            // A run whose turn had ended before was still waiting for this omp to settle: its timer must not stop work of the next one.
            SettleHostRun();
        }

        private void OnDiagnostic(object? sender, string line)
        {
            // Already logged (at debug level) by the bridge; nothing else to do with stderr.
        }

        private BridgeStatePayload CurrentBridgeState()
        {
            lock (_stateLock)
            {
                return _bridgeState;
            }
        }

        // ---- epoch: everything asked of the user by the current omp process is cancelled when that process ends -------

        private long _engineEpoch;

        private void BeginEpoch()
        {
            var connection = _bridge.CaptureConnection();
            CancellationTokenSource? old;
            SessionInfoPayload info;
            lock (_stateLock)
            {
                old = _epoch;
                _epoch = new CancellationTokenSource();
                _epochConnection = connection;
                _engineEpoch++;
                SetCommandsLocked(new JArray());
                _commandCatalogRevision++;
                BeginSessionRecoveryLocked();
                _sessionFile = null;
                _recordedSession = "";
                // Individual rule switches govern event rules; reset per-session runtime state on a new engine connection.
                _hookAutoForward = true;
                info = _info;
            }

            // Not under the state lock: the page's ready handler takes that lock while holding the hub's.
            PostSessionInfo(info);
            ObserveAdvisorContext();
            Cancel(old);
        }

        private void CancelEpoch()
        {
            CancellationTokenSource old;
            lock (_stateLock) old = _epoch;
            Cancel(old);
        }

        private CancellationToken CurrentEpochToken()
        {
            lock (_stateLock)
            {
                return _epoch.Token;
            }
        }

        private void Cancel(CancellationTokenSource? source)
        {
            try
            {
                source?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (AggregateException ex)
            {
                // A callback registered on the token threw (all of them still ran): the cleanup that follows must still happen.
                _logger.Warn("A cancellation callback failed: " + ex.InnerException?.Message);
            }
        }

        // ---- solution changes --------------------------------------------------------------------------------------

        private void OnSolutionChanged(object? sender, EventArgs e)
        {
            _goalRunner?.Stop(PompLanguage.Pick("작업 영역이 바뀌어서 목표 실행을 중지했어요.", "Goal execution stopped because the workspace changed."));
            if (Volatile.Read(ref _disposed) == 1)
            {
                return;
            }

            // Until omp restarts in the new root (or the root proves unchanged), nothing the previous workspace's omp asks may run
            // and its "this session" grants end now: host tools resolve the root per call and would act on the new workspace.
            Interlocked.Exchange(ref _workspaceSwitching, 1);
            _isolationResults?.SetContext("", "");
            _gate.ResetSession();

            lock (_stateLock)
            {
                if (_solutionTimer == null)
                {
                    _solutionTimer = new Timer(_ => OnSolutionChangeSettled(), null, _options.SolutionChangeDebounce, Timeout.InfiniteTimeSpan);
                }
                else
                {
                    _solutionTimer.Change(_options.SolutionChangeDebounce, Timeout.InfiniteTimeSpan);
                }
            }
        }

        private void OnSolutionChangeSettled()
        {
            RestartForNewWorkspaceAsync().Forget(_logger, "solution change restart");
        }

        private async Task RestartForNewWorkspaceAsync()
        {
            if (Volatile.Read(ref _disposed) == 1)
            {
                return;
            }

            var state = _bridge.State;
            if (state == BridgeState.Stopped || state == BridgeState.Stopping)
            {
                // omp was never started (tool window not opened) or was stopped on purpose: the next start picks up the new root.
                return;
            }

            string root;
            try
            {
                root = await _environment.GetWorkspaceRootAsync(_disposeCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _logger.Warn("Could not determine the new workspace root: " + ex.Message);
                return;
            }

            string current;
            lock (_stateLock)
            {
                current = _workingDirectory;
            }

            if (string.Equals(NormalizePath(root), NormalizePath(current), StringComparison.OrdinalIgnoreCase))
            {
                _logger.Debug("The solution changed but the workspace root is the same; omp keeps running.");
                Interlocked.Exchange(ref _workspaceSwitching, 0);
                _isolationResults?.SetContext(current, _info.SessionId ?? "");
                return;
            }

            _logger.Info("The workspace root changed ('" + current + "' -> '" + root + "'); restarting omp.");
            await RestartAsync(_disposeCts.Token).ConfigureAwait(false);
            PublishAgentsState();
            PublishKnowledgeChanged();
        }

        private static string NormalizePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            try
            {
                return Path.GetFullPath(path!).TrimEnd('\\', '/');
            }
            catch (Exception)
            {
                return path!.TrimEnd('\\', '/');
            }
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) == 1)
            {
                throw new ObjectDisposedException(nameof(PompSession));
            }
        }
    }

    /// <summary>Runs work items one after the other, in the order they were queued (UI commands must not overtake each other).</summary>
    internal sealed class SerialQueue
    {
        private readonly IPompLogger _logger;
        private readonly object _lock = new object();
        private Task _tail = Task.CompletedTask;

        public SerialQueue(IPompLogger logger)
        {
            _logger = logger;
        }

        public Task Enqueue(Func<Task> work)
        {
            lock (_lock)
            {
                _tail = _tail.ContinueWith(_ => RunAsync(work), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
                return _tail;
            }
        }

        private async Task RunAsync(Func<Task> work)
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _logger.Error("A queued UI command failed", ex);
            }
        }
    }
}
