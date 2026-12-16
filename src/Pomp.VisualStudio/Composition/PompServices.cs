using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Features.ModelShare;
using Pomp.Hosting;
using Pomp.Tools;
using Pomp.VisualStudio.Adapters;
using Pomp.VisualStudio.Commands;
using Pomp.VisualStudio.Hosting;
using Pomp.VisualStudio.Interop;
using Pomp.VisualStudio.Logging;
using Pomp.VisualStudio.Editor;
using Pomp.VisualStudio.Options;
using Task = System.Threading.Tasks.Task;

namespace Pomp.VisualStudio.Composition
{
    /// <summary>A menu invocation can outlive either a tab switch or an idle New Conversation that reuses the same child.</summary>
    internal readonly struct EditorChatSelection
    {
        internal EditorChatSelection(PompSession session) { Session = session; Id = session.EditorSessionContext.SessionId; }
        internal PompSession Session { get; }
        internal string Id { get; }
        internal bool IsSelected(PompServices services) => PompServices.Current == services &&
            ReferenceEquals(services.ActiveSession, Session) && Session.EditorSessionContext.SessionId == Id;
    }

    /// <summary>
    /// Composition root of the Visual Studio layer: owns the logger, settings, host environment, adapters and the
    /// conversation host. The host owns one session per open conversation and follows solution changes; only changes
    /// to launch settings restart the owned sessions.
    /// </summary>
    internal sealed class PompServices : IDisposable
    {
        private static PompServices? currentServices;
        public static PompServices? Current => Volatile.Read(ref currentServices);

        private static readonly TimeSpan RestartDebounce = TimeSpan.FromMilliseconds(750);

        private readonly object gate = new object();
        private PompConversationHost? session;
        private bool sessionStartRequested;
        private CancellationTokenSource? restartDebounce;
        private LaunchSettings? requestedLaunchSettings;
        private bool restartPending;
        private bool disposed;

        private PompServices(
            PompPackage package,
            VsPompLogger logger,
            PompOptionsPage settings,
            VsHostEnvironment environment,
            VsAdapterFactory adapters)
        {
            Package = package;
            JoinableTaskFactory = package.JoinableTaskFactory;
            Logger = logger;
            Settings = settings;
            Environment = environment;
            Adapters = adapters;
            Commands = new PompCommandActions(package, this);
            EditorFollow = new EditorFollowService(this);
            // One share per Visual Studio process, started through the same kind of launcher the engine uses (kill-on-close job object).
            ModelShare = new ModelShareService(environment, settings, new SystemOmpProcessLauncher(logger), new VsModelShareCertificateFactory(), logger);
        }

        public PompPackage Package { get; }

        public JoinableTaskFactory JoinableTaskFactory { get; }

        public VsPompLogger Logger { get; }

        /// <summary>The options page instance; persisted values are always current.</summary>
        public PompOptionsPage Settings { get; }

        public VsHostEnvironment Environment { get; }

        /// <summary>All Visual Studio adapters (design Layer 3); hand these to the host tool catalog.</summary>
        public VsAdapterFactory Adapters { get; }

        /// <summary>Command implementations shared by the menu commands and the chat page's shortcut.</summary>
        public PompCommandActions Commands { get; }

        /// <summary>Host-only edit traces, navigation and owned bookmarks; never invokes the model.</summary>
        public EditorFollowService EditorFollow { get; }

        /// <summary>This PC's model sharing (Accounts tab); started when it was left on, stopped with the services.</summary>
        public ModelShareService ModelShare { get; }

        /// <summary>
        /// Reads the host's current epoch, not a potentially delayed WebView projection, and makes it the conversation the editor
        /// displays. Returns that conversation's context, or null without a session.
        /// </summary>
        public EditorSessionContext? RefreshEditorSession()
        {
            Microsoft.VisualStudio.Shell.ThreadHelper.ThrowIfNotOnUIThread();
            PompConversationHost? source;
            lock (gate) source = session;
            if (source == null) return null;
            var state = source.EditorSessionContext;
            EditorFollow.SetSession(state.WorkspaceRoot, state.SessionId, state.IsStreaming, state.TaskId, state.SessionTitle);
            return state;
        }

        // A shutdown query must not create the chat host or start an engine.
        internal bool HasWorkAtRisk
        {
            get
            {
                PompConversationHost? host;
                lock (gate) host = session;
                return host?.HasWorkAtRisk == true;
            }
        }

        /// <summary>The chat session (created on first use, on the UI thread).</summary>
        public PompConversationHost Session
        {
            get
            {
                lock (gate)
                {
                    if (disposed)
                    {
                        throw new ObjectDisposedException(nameof(PompServices));
                    }

                    return session ??= CreateSession();
                }
            }
        }
        /// <summary>The selected conversation for editor commands that act on chat input or model context.</summary>
        public PompSession ActiveSession => Session.ActiveSession;

        // The editor can outlive both the selected tab and a session switch within that tab.
        internal bool IsSelectedEditorSession(PompSession owner, string id) =>
            Current == this && ReferenceEquals(ActiveSession, owner) && id.Length != 0 && owner.EditorSessionContext.SessionId == id;

        /// <summary>Notifies editor features when another conversation is selected.</summary>
        public event EventHandler? ActiveSessionChanged;

        private void OnActiveSessionChanged(object? sender, EventArgs args) => ActiveSessionChanged?.Invoke(this, args);

        /// <summary>The selected conversation's knowledge for the editor, or null when the services are disposed.</summary>
        public IKnowledgeEditor? KnowledgeEditor
        {
            get
            {
                try
                {
                    return ActiveSession;
                }
                catch (ObjectDisposedException)
                {
                    return null;
                }
            }
        }

        /// <summary>Creates the services. Must run on (or switches to) the UI thread.</summary>
        public static async Task<PompServices> CreateAsync(PompPackage package, CancellationToken cancellationToken)
        {
            var joinableTaskFactory = package.JoinableTaskFactory;
            await joinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

            var logger = new VsPompLogger(joinableTaskFactory, VsHostEnvironment.ResolveDataDirectory());
            var settings = (PompOptionsPage)package.GetDialogPage(typeof(PompOptionsPage));
            var environment = new VsHostEnvironment(package, joinableTaskFactory, logger);
            var adapters = await VsAdapterFactory.CreateAsync(package, joinableTaskFactory, logger, cancellationToken);

            var services = new PompServices(package, logger, settings, environment, adapters);
            services.SubscribeLifecycleEvents();
            services.ModelShare.StartIfEnabled();
            Volatile.Write(ref currentServices, services);
            services.StartRemoteChannelsIfConfigured();

            logger.Info($"Pomp {environment.HostVersion} loaded in Visual Studio {environment.VsVersion} ({(System.Environment.Is64BitProcess ? "x64" : "x86")}). Extension folder: {environment.ExtensionDirectory}");
            return services;
        }

        /// <summary>
        /// Lazily starts omp once the chat page has loaded (design: process start deferred until the window is shown; the chat window
        /// calls this when its start page finished loading, which includes the reload after a renderer crash and the fallback panel's
        /// Retry). Idempotent while omp runs or after it failed. Failures are logged; the UI shows the bridge state.
        /// </summary>
        public void StartSession()
        {
            _ = JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await JoinableTaskFactory.SwitchToMainThreadAsync();
                    IPompSession current;
                    lock (gate)
                    {
                        if (disposed)
                        {
                            return;
                        }

                        sessionStartRequested = true;
                        current = session ??= CreateSession();

                        // The launch settings this first start asks for: the baseline the next Apply is compared with (see OnSettingsChanged).
                        requestedLaunchSettings ??= LaunchSettings.Capture(Settings);
                    }

                    await current.EnsureStartedAsync(Package.DisposalToken);
                }
                catch (OperationCanceledException)
                {
                    // Shutting down.
                }
                catch (Exception ex)
                {
                    Logger.Error("Starting the agent session failed.", ex);
                }
            });
        }

        /// <summary>
        /// Messenger remote control (docs/remote-channels.md) works without the chat window: with an enabled connection the conversation
        /// host and its engine start now (<see cref="StartSession"/>; the page attaches later and ui/ready replays the state). The check is a
        /// file read off the UI thread; without a connection nothing else happens.
        /// </summary>
        private void StartRemoteChannelsIfConfigured()
        {
            _ = JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await TaskScheduler.Default;
                    if (!PompConversationHost.HasEnabledRemoteConnectors(Environment.DataDirectory)) return;
                    Logger.Info("Messenger connections are enabled: starting the conversation host without the chat window.");
                    StartSession();
                }
                catch (Exception ex)
                {
                    Logger.Warn("Starting messenger remote control failed.", ex);
                }
            });
        }

        public void Dispose()
        {
            Interlocked.CompareExchange(ref currentServices, null, this);
            IPompSession? current;
            CancellationTokenSource? pendingRestart;
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                current = session;
                session = null;
                pendingRestart = restartDebounce;
                restartDebounce = null;
            }

            Settings.Changed -= OnSettingsChanged;
            if (current is PompConversationHost host) host.ActiveSessionChanged -= OnActiveSessionChanged;

            pendingRestart?.Cancel();
            pendingRestart?.Dispose();

            // A failure here (a view redraw during shutdown) must not skip stopping omp below.
            try
            {
                JoinableTaskFactory.Run(async () =>
                {
                    await JoinableTaskFactory.SwitchToMainThreadAsync();
                    EditorFollow.Dispose();
                });
            }
            catch (Exception ex)
            {
                Logger.Warn("Disposing the Live editor features failed.", ex);
            }

            try
            {
                // The real session's Dispose also stops the omp process tree (no zombies when VS exits).
                current?.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Warn("Disposing the agent session failed.", ex);
            }

            try
            {
                // Stops the TLS listener and the omp share servers before the logger closes.
                ModelShare.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Warn("Stopping model sharing failed.", ex);
            }

            Adapters.Dispose();
            Logger.Info("Pomp services disposed.");
            Logger.Dispose();
        }

        /// <summary>Each open conversation receives its own registry and engine; the tool window keeps one UI owner.</summary>
        private PompConversationHost CreateSession()
        {
            ICustomToolRegistry CreateRegistry()
            {
                var registry = new CustomToolRegistry();
                foreach (var tool in HostToolCatalog.CreateDefault(Adapters, Environment, Logger))
                    registry.Register(tool);
                return registry;
            }
            var host = new PompConversationHost(Settings, Environment, Adapters, Logger, CreateRegistry, null, ModelShare);
            host.ActiveSessionChanged += OnActiveSessionChanged;
            return host;
        }

        private void SubscribeLifecycleEvents()
        {
            // The conversation host owns solution-root changes; subscribing here would restart engines twice.
            Settings.Changed += OnSettingsChanged;
        }

        /// <summary>
        /// Raised (UI thread) after the options dialog applied. Visual Studio calls Apply for every page that was opened, changed or not,
        /// and most settings do not affect a running omp (approvals, editor-context default): only a change in one of the
        /// launch settings restarts the session, because a restart ends the running turn and the conversation.
        /// <para>
        /// A change is detected against the launch settings most recently REQUESTED (the first start, or the last Apply that
        /// differed), not against an assumed state of the running process: omp is launched with the live settings at every start
        /// (the automatic retry, a manual restart and a solution change launch it too), so the process may already be ahead of any
        /// cached baseline. A change stores itself as the new request and marks a restart as pending; the debounced restart then runs
        /// unconditionally. An Apply that undoes a change inside the debounce window (A to B to A) thus restarts once, redundantly,
        /// instead of risking that the process keeps B.
        /// </para>
        /// </summary>
        private void OnSettingsChanged(object? sender, EventArgs e)
        {
            var applied = LaunchSettings.Capture(Settings);
            bool launchChanged;
            lock (gate)
            {
                // No request yet = omp was never started; the first start reads the current values anyway.
                launchChanged = requestedLaunchSettings != null && !requestedLaunchSettings.Equals(applied);
                if (launchChanged)
                {
                    requestedLaunchSettings = applied;
                    restartPending = true;
                }
            }

            if (!launchChanged)
            {
                Logger.Debug("Settings applied; none of the omp launch settings changed, so omp keeps running.");
                return;
            }

            ScheduleRestart("a launch setting changed");
        }

        /// <summary>
        /// (Re)starts the debounce of a pending restart: every further change moves the restart back, and once the settings stayed quiet
        /// for <see cref="RestartDebounce"/> the session is restarted, if it was started.
        /// </summary>
        private void ScheduleRestart(string reason)
        {
            CancellationTokenSource cts;
            lock (gate)
            {
                if (disposed || session == null || !sessionStartRequested)
                {
                    return;
                }

                restartDebounce?.Cancel();
                restartDebounce?.Dispose();
                cts = restartDebounce = new CancellationTokenSource();
            }

            var token = cts.Token;
            _ = JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await Task.Delay(RestartDebounce, token);
                    await JoinableTaskFactory.SwitchToMainThreadAsync(token);

                    // A pending restart is unconditional: whatever the running process was launched with, the next launch reads the live
                    // settings, and nothing is compared with an earlier baseline here (that comparison is what could wrongly skip it).
                    IPompSession? current;
                    bool restart;
                    lock (gate)
                    {
                        current = disposed ? null : session;
                        restart = restartPending;
                        restartPending = false;
                    }

                    if (current != null && restart)
                    {
                        Logger.Info("Restarting the agent session because " + reason + ".");
                        await current.RestartAsync(Package.DisposalToken);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Superseded by a newer change, or shutting down.
                }
                catch (Exception ex)
                {
                    Logger.Error("Restarting the agent session failed.", ex);
                }
            });
        }

        /// <summary>
        /// The settings that change how omp is launched (compared as a snapshot of the most recently requested launch settings).
        /// The always-allowed permission keys and the editor-context default are deliberately absent: they never need a new process.
        /// </summary>
        private sealed class LaunchSettings : IEquatable<LaunchSettings>
        {
            private readonly string? ompExecutablePath;
            private readonly string? model;
            private readonly string? thinkingLevel;
            private readonly string? extraArguments;
            private readonly bool loadOmpExtensions;
            private readonly bool loadDiscoveredOmpExtensions;
            private readonly bool blockOmpNetworkTools;
            private readonly bool verifyAfterEdits;
            private readonly ComputerUsePolicy computerPolicy;
            private readonly bool browserControl;
            private readonly bool computerConfirmReads;

            private LaunchSettings(IPompSettings settings)
            {
                ompExecutablePath = settings.OmpExecutablePath;
                model = settings.Model;
                thinkingLevel = settings.ThinkingLevel;
                extraArguments = settings.ExtraArguments;
                loadOmpExtensions = settings.LoadOmpExtensions;
                loadDiscoveredOmpExtensions = settings.LoadDiscoveredOmpExtensions;
                blockOmpNetworkTools = settings.BlockOmpNetworkTools;
                verifyAfterEdits = settings.VerifyAfterEdits;
                // Computer use lives in omp's config overlay and its start-up state (docs/architecture.md §8.5).
                var computer = (settings as IComputerUseSettings)?.ComputerUse ?? ComputerUseOptions.Default;
                computerPolicy = computer.Policy;
                browserControl = computer.Browser;
                computerConfirmReads = computer.ConfirmReads;
            }

            public static LaunchSettings Capture(IPompSettings settings) => new LaunchSettings(settings);

            public bool Equals(LaunchSettings? other)
            {
                return other != null
                       && string.Equals(ompExecutablePath, other.ompExecutablePath, StringComparison.Ordinal)
                       && string.Equals(model, other.model, StringComparison.Ordinal)
                       && string.Equals(thinkingLevel, other.thinkingLevel, StringComparison.Ordinal)
                       && string.Equals(extraArguments, other.extraArguments, StringComparison.Ordinal)
                       && loadOmpExtensions == other.loadOmpExtensions
                       && loadDiscoveredOmpExtensions == other.loadDiscoveredOmpExtensions
                       && blockOmpNetworkTools == other.blockOmpNetworkTools
                       && verifyAfterEdits == other.verifyAfterEdits
                       && computerPolicy == other.computerPolicy
                       && browserControl == other.browserControl
                       && computerConfirmReads == other.computerConfirmReads;
            }

            public override bool Equals(object? obj) => Equals(obj as LaunchSettings);

            public override int GetHashCode()
            {
                unchecked
                {
                    var hash = 17;
                    hash = (hash * 31) + (ompExecutablePath?.GetHashCode() ?? 0);
                    hash = (hash * 31) + (model?.GetHashCode() ?? 0);
                    hash = (hash * 31) + (thinkingLevel?.GetHashCode() ?? 0);
                    hash = (hash * 31) + (extraArguments?.GetHashCode() ?? 0);
                    hash = (hash * 31) + (loadOmpExtensions ? 1 : 0);
                    hash = (hash * 31) + (loadDiscoveredOmpExtensions ? 1 : 0);
                    hash = (hash * 31) + (blockOmpNetworkTools ? 1 : 0);
                    hash = (hash * 31) + (verifyAfterEdits ? 1 : 0);
                    hash = (hash * 31) + (int)computerPolicy;
                    hash = (hash * 31) + (browserControl ? 1 : 0);
                    hash = (hash * 31) + (computerConfirmReads ? 1 : 0);
                    return hash;
                }
            }
        }
    }
}
