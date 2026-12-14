using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Adapters;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Features.ModelShare;
using Pomp.Internal;
using Pomp.Tools;
using Pomp.Ui;

namespace Pomp.Hosting
{
    /// <summary>One chat UI with independent OMP conversations. Plans address their owner explicitly.</summary>
    public sealed partial class PompConversationHost : IPompSession, IEditorSessionContextSource
    {
        private readonly object _gate = new object();
        private readonly IPompSettings _settings;
        private readonly IPompHostEnvironment _environment;
        private readonly IVsAdapterFactory _adapters;
        private readonly IPompLogger _logger;
        private readonly Func<ICustomToolRegistry> _registry;
        private readonly IOmpProcessLauncher? _launcher;
        private readonly PompSessionOptions _options;
        private readonly ConversationTabStore _tabs;
        private readonly SerialQueue _tabCommands;
        private readonly Dictionary<PompSession, Channel> _channels = new Dictionary<PompSession, Channel>();
        private IUiChannel? _page;
        private PompSession _active;
        private string? _activeConversationId; // A child can start a fresh session without being replaced.
        private string _root = "";
        private bool _disposed;
        private long _tabsPublication;
        // Last published partner labels, not conversation state. Reuse only when selecting an already-open tab of the same root.
        private Dictionary<(string, string?), string?>? _tabTitles;
        private string? _tabTitlesRoot;
        // Editor features create the host before the chat is shown: solution events start nothing until a start was requested.
        private bool _startRequested;
        // What the host's own origin check found for _originRoot; the first native child of that root tells the user.
        private WorkspaceOrigin.Outcome? _origin;
        private string _originRoot = "";
        private CancellationTokenSource _workspaceEpoch = new CancellationTokenSource();
        private CancellationTokenSource? _workspaceDebounce;
        // Every tab's engine starts from the same saved accounts and model servers: one change makes all of them stale.
        private readonly CredentialEpoch _credentialEpoch = new CredentialEpoch();
        private readonly WorkspaceTrust _workspaceTrust;

        public PompConversationHost(IPompSettings settings, IPompHostEnvironment environment, IVsAdapterFactory adapters,
            IPompLogger logger, Func<ICustomToolRegistry> registry, IOmpProcessLauncher? launcher = null)
            : this(settings, environment, adapters, logger, registry, launcher, (PompSessionOptions?)null) { }

        /// <summary>Like the main constructor, with this PC's model sharing for the Accounts tab (owned and disposed by the caller).</summary>
        public PompConversationHost(IPompSettings settings, IPompHostEnvironment environment, IVsAdapterFactory adapters,
            IPompLogger logger, Func<ICustomToolRegistry> registry, IOmpProcessLauncher? launcher, ModelShareService? modelShare)
            : this(settings, environment, adapters, logger, registry, launcher, modelShare == null ? null : new PompSessionOptions { ModelShare = modelShare }) { }

        internal PompConversationHost(IPompSettings settings, IPompHostEnvironment environment, IVsAdapterFactory adapters,
            IPompLogger logger, Func<ICustomToolRegistry> registry, IOmpProcessLauncher? launcher, PompSessionOptions? options)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _environment = environment ?? throw new ArgumentNullException(nameof(environment));
            _adapters = adapters ?? throw new ArgumentNullException(nameof(adapters));
            _logger = logger ?? NullPompLogger.Instance;
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _launcher = launcher;
            _options = options ?? new PompSessionOptions();
            _workspaceTrust = new WorkspaceTrust(environment.DataDirectory, ToolResourceFiles.Home(_options.UserHome), _logger);
            _tabs = new ConversationTabStore(environment.DataDirectory, _logger);
            _tabCommands = new SerialQueue(_logger);
            _credentialEpoch.Advanced += OnCredentialsAdvanced;
            _credentialEpoch.ModelListsChanged += OnModelListsChanged;
            _active = CreateChild();
            try { _adapters.Solution.SolutionChanged += OnSolutionChanged; }
            catch (Exception ex) { _logger.Warn("Could not subscribe to workspace changes: " + ex.Message); }
        }

        public PompSession ActiveSession { get { lock (_gate) return _active; } }
        public EditorSessionContext EditorSessionContext => ActiveSession.EditorSessionContext;
        /// <summary>Whether exiting VS would interrupt work in any conversation, including tabs not on screen.</summary>
        public bool HasWorkAtRisk
        {
            get
            {
                PompSession[] sessions;
                lock (_gate) { if (_disposed) return false; sessions = _channels.Keys.ToArray(); }
                return sessions.Any(session => session.HasWorkAtRisk);
            }
        }

        /// <summary>Rebinds editor features when the selected conversation changes.</summary>
        public event EventHandler? ActiveSessionChanged;

        private PompSession CreateChild()
        {
            var session = new PompSession(_settings, _environment, _adapters, _registry(), _logger, _launcher, _options, managedWorkspace: true, credentialEpoch: _credentialEpoch, workspaceTrust: _workspaceTrust);
            session.ConversationStateChanged += OnConversationStateChanged;
            session.AgentRosterChanged += OnAgentRosterChanged;
            session.KnowledgeStoreMutated += OnKnowledgeStoreMutated;
            session.RelayHost = this;
            session.AutomationHost = this;
            session.RelayChanged += OnRelayChanged;
            _channels.Add(session, new Channel(this, session));
            return session;
        }

        private void OnAgentRosterChanged()
        {
            PompSession visible;
            lock (_gate) { if (_disposed || _page == null) return; visible = _active; }
            // Detached tabs read the shared files on resume. Publish the visible tab's own restart status, not the writer's.
            visible.PublishAgentsState();
        }

        private void OnKnowledgeStoreMutated(PompSession writer)
        {
            var root = writer.ConversationRoot;
            PompSession[] others;
            lock (_gate)
            {
                if (_disposed || _channels.Count < 2 || !_channels.ContainsKey(writer)) return;
                others = _channels.Keys.Where(s => s != writer && SameRoot(s.ConversationRoot, root)).ToArray();
            }
            foreach (var session in others) session.RefreshSharedKnowledge();
        }

        private void OnConversationStateChanged(object? sender, EventArgs e)
        {
            PublishTabs();
            if (!(sender is PompSession session)) return;
            bool identityChanged = false;
            lock (_gate)
            {
                if (!_disposed && ReferenceEquals(session, _active))
                {
                    var id = session.ConversationId;
                    identityChanged = id != _activeConversationId;
                    _activeConversationId = id;
                }
            }
            if (identityChanged) ActiveSessionChanged?.Invoke(this, EventArgs.Empty);
            // A background tab whose run just ended may still have the old accounts and model servers.
            if (!ReferenceEquals(session, ActiveSession)) session.RestartIfCredentialsStale();
            // The outcome of a message this conversation sent to another tab may have arrived while it was not shown.
            if (HasRelayBacklog()) session.PullRelayBacklog();
        }

        /// <summary>
        /// Saved keys, model servers or sign-ins changed in the selected tab: every tab shows whether its own engine needs a restart, and
        /// the other tabs' idle engines restart right away (a busy one when its run ends), so each tab's model list has the change.
        /// </summary>
        private void OnCredentialsAdvanced(object? sender, EventArgs e)
        {
            PompSession[] sessions; PompSession active;
            lock (_gate) { if (_disposed) return; sessions = _channels.Keys.ToArray(); active = _active; }
            Task.Run(() =>
            {
                foreach (var session in sessions)
                {
                    session.PublishSetupState();
                    if (!ReferenceEquals(session, active)) session.RestartIfCredentialsStale();
                }
            }).Forget(_logger, "apply the changed accounts to the other tabs");
        }

        /// <summary>A sign-in in one tab is live for every engine (they read the same omp profile): the other tabs ask theirs for the list again.</summary>
        private void OnModelListsChanged(object? sender, EventArgs e)
        {
            PompSession[] sessions;
            lock (_gate) { if (_disposed) return; sessions = _channels.Keys.ToArray(); }
            Task.Run(() => { foreach (var session in sessions) session.ForgetModelList(sender); }).Forget(_logger, "refresh the other tabs' model lists");
        }

        public void AttachUi(IUiChannel channel)
        {
            if (channel == null) throw new ArgumentNullException(nameof(channel));
            PompSession active; Channel proxy;
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(PompConversationHost));
                if (ReferenceEquals(_page, channel)) return;
                if (_page != null) _page.MessageReceived -= Receive;
                _page = channel;
                channel.MessageReceived += Receive;
                active = _active; proxy = _channels[active];
            }
            active.DetachUi(proxy);
            active.AttachUi(proxy);
        }

        public void DetachUi(IUiChannel channel)
        {
            PompSession active; Channel proxy;
            lock (_gate)
            {
                if (!ReferenceEquals(_page, channel)) return;
                _page = null; channel.MessageReceived -= Receive;
                active = _active; proxy = _channels[active];
            }
            active.DetachUi(proxy);
        }

        private void Receive(object? sender, UiMessage message)
        {
            PompSession owner; Channel proxy;
            lock (_gate)
            {
                if (_disposed || !ReferenceEquals(sender, _page)) return;
                owner = _active; proxy = _channels[owner];
            }
            if (message.Type == UiMessageTypes.ChatRelayApproval)
            {
                RouteRelayApproval(owner, message.Payload ?? new JObject());
                return;
            }
            if (message.Type == UiMessageTypes.SessionNew && message.Payload.GetString("backend") is string ownerKind && ownerKind != "omp")
            {
                Reply(UiMessageTypes.SessionNewResult, (string?)message.Payload?["requestId"],
                    PompLanguage.Pick("이 대화는 OMP 대화가 아니에요.", "This is not an OMP conversation."));
                return;
            }
            if (message.Type == UiMessageTypes.SessionNew)
            {
                var sourceId = owner.ConversationId;
                _tabCommands.Enqueue(() => HandleNewAsync(owner, sourceId, (string?)message.Payload?["requestId"]));
                return;
            }
            if (message.Type == UiMessageTypes.AgentPlan || message.Type == UiMessageTypes.AgentPlanPage ||
                message.Type == UiMessageTypes.AgentPlanEdit || message.Type == UiMessageTypes.AgentPlanAction)
            {
                RoutePlanCommand(message);
                return;
            }
            if (message.Type == UiMessageTypes.ConversationTab)
            {
                _tabCommands.Enqueue(() => HandleTabAsync(message.Payload ?? new JObject()));
                return;
            }
            if (message.Type == UiMessageTypes.SessionHistory && (string?)message.Payload?["action"] == "switch")
            {
                var sourceId = owner.ConversationId;
                _tabCommands.Enqueue(() => HandleOpenHistoryTabAsync(message.Payload ?? new JObject(), owner, sourceId));
                return;
            }
            if (message.Type == UiMessageTypes.SessionHistory && (string?)message.Payload?["action"] == "delete")
            {
                _tabCommands.Enqueue(async () =>
                {
                    // Keep tab open/close/history switches serialized until recycling has finished.
                    await owner.RunHistoryCommandAsync(message.Payload ?? new JObject(), (id, path) =>
                    {
                        PompSession[] sessions;
                        lock (_gate) sessions = _channels.Keys.Where(session => !ReferenceEquals(session, owner)).ToArray();
                        return sessions.Any(session => session.JournalOwner.Id == id ||
                            string.Equals(session.ConversationFile, path, StringComparison.OrdinalIgnoreCase));
                    }).ConfigureAwait(false);
                });
                return;
            }
            if (message.Type == UiMessageTypes.SessionHistory && (string?)message.Payload?["action"] == "rename" && !string.IsNullOrEmpty((string?)message.Payload?["id"]))
            {
                _tabCommands.Enqueue(async () =>
                {
                    // Serialize list-row renames with tab lifecycle so a target cannot open or close mid-rename.
                    await owner.RunHistoryCommandAsync(message.Payload ?? new JObject(), renameElsewhere: async (id, path, newName, token) =>
                    {
                        PompSession? sibling;
                        lock (_gate)
                            sibling = _channels.Keys.FirstOrDefault(session => !ReferenceEquals(session, owner) &&
                                (session.JournalOwner.Id == id || string.Equals(session.ConversationFile, path, StringComparison.OrdinalIgnoreCase)));
                        if (sibling == null) return false;
                        await sibling.RenameLiveConversationAsync(id, newName, token).ConfigureAwait(false);
                        return true;
                    }).ConfigureAwait(false);
                });
                return;
            }
            if ((message.Type == UiMessageTypes.ChatSend || message.Type == UiMessageTypes.ChatSteer || message.Type == UiMessageTypes.ChatStop)
                && message.Payload?["sessionId"] is JToken expected && (expected.Type != JTokenType.String || (string?)expected != owner.ConversationId))
            {
                if (message.Type != UiMessageTypes.ChatStop && sender is IUiChannel page)
                    _ = page.PostAsync(new UiMessage(UiMessageTypes.Error, new UiErrorInfo { Code = "queue_rejected",
                        ClientMessageId = message.Payload.GetString("clientMessageId"), Retryable = false,
                        Message = PompLanguage.Pick("대화가 바뀌어 메시지를 보내지 않았어요.", "The conversation changed; the message was not sent.") }));
                return;
            }
            proxy.Deliver(message);
        }
        private void OnSolutionChanged(object? sender, EventArgs e)
        {
            CancellationTokenSource old, next, debounce;
            CancellationTokenSource? pending;
            PompSession[] sessions;
            lock (_gate)
            {
                if (_disposed || !_startRequested) return;
                old = _workspaceEpoch; _workspaceEpoch = next = new CancellationTokenSource();
                pending = _workspaceDebounce;
                debounce = _workspaceDebounce = new CancellationTokenSource();
                sessions = _channels.Keys.ToArray();
            }
            old.Cancel(); old.Dispose(); pending?.Cancel(); pending?.Dispose();
            foreach (var session in sessions) session.FreezeWorkspace();
            _ = SettleWorkspaceAsync(next.Token, debounce.Token);
        }

        private async Task SettleWorkspaceAsync(CancellationToken epoch, CancellationToken debounce)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(750), debounce).ConfigureAwait(false);
                await _tabCommands.Enqueue(async () =>
                {
                    var root = await WorkspaceRootAsync(epoch).ConfigureAwait(false);
                    PompSession[] old; PompSession previous, replacement; PompSession? created = null;
                    IUiChannel? page; Channel oldProxy, newProxy;
                    lock (_gate)
                    {
                        epoch.ThrowIfCancellationRequested();
                        if (SameRoot(root, _root) && SameRoot(_active.ConversationRoot, root))
                        {
                            foreach (var session in _channels.Keys) session.UnfreezeWorkspace();
                            return;
                        }
                        old = _channels.Keys.ToArray();
                    }
                    // Before any store of this root is read, and never under _gate.
                    await ReconcileOriginAsync(root, epoch).ConfigureAwait(false);
                    try
                    {
                        lock (_gate)
                        {
                            epoch.ThrowIfCancellationRequested();
                            replacement = created = CreateChild();
                        }
                        InitializeWorkspaceConversation(replacement, root);
                        HandOrigin(replacement, root);
                        await replacement.EnsureStartedAsync(epoch).ConfigureAwait(false);
                        lock (_gate)
                        {
                            epoch.ThrowIfCancellationRequested();
                            if (_disposed) throw new ObjectDisposedException(nameof(PompConversationHost));
                            // The page can attach, detach or reload while the new engine starts.
                            // Bind the replacement to the page present at commit, not the one startup saw.
                            previous = _active;
                            page = _page; oldProxy = _channels[previous]; newProxy = _channels[replacement];
                            if (page != null)
                            {
                                newProxy.DeferReady();
                                replacement.AttachUi(newProxy);
                            }
                            _root = root; _active = replacement;
                            _activeConversationId = replacement.ConversationId;
                        }
                    }
                    catch { if (created != null) RemoveChild(created); throw; }
                    ActiveSessionChanged?.Invoke(this, EventArgs.Empty);
                    if (page != null)
                    {
                        previous.DetachUi(oldProxy);
                        try
                        {
                            await page.PostAsync(new UiMessage(UiMessageTypes.SessionNewResult, new SessionNewResultPayload { Status = "completed" })).ConfigureAwait(false);
                        }
                        catch (Exception ex) { _logger.Warn("Could not announce the workspace conversation: " + ex.Message); }
                        finally { newProxy.AllowReady(); }
                    }
                    foreach (var session in old) RemoveChild(session);
                    PublishTabs();
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.Warn("Changing the conversation workspace failed: " + ex.Message); }
        }
        private string SelectedRoot(PompSession source, string? sourceId)
        {
            lock (_gate)
            {
                if (_disposed || !ReferenceEquals(source, _active) || source.ConversationId != sourceId) throw new InvalidOperationException(
                    PompLanguage.Pick("요청한 대화가 더 이상 선택되어 있지 않아요.", "The requesting conversation is no longer selected."));
                return _root;
            }
        }

        private async Task HandleNewAsync(PompSession source, string? sourceId, string? requestId)
        {
            try
            {
                var root = SelectedRoot(source, sourceId);
                if (await source.TryChangeIdleConversationAsync(requestId).ConfigureAwait(false)) return;
                if (!SameRoot(root, await WorkspaceRootAsync(_workspaceEpoch.Token).ConfigureAwait(false)))
                    throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 바뀌었어요.", "Workspace changed."));
                var partner = _tabs.Get(root, source.ConversationId);
                try { source.CheckConversationPartner(partner); }
                catch (InvalidOperationException) { partner = new ConversationPartnerPayload(); }
                await ActivateAsync(root, null, partner.Kind == "main" ? null : partner, requestId, slot: Guid.NewGuid().ToString("N")).ConfigureAwait(false);
            }
            catch (Exception ex) { Reply(UiMessageTypes.SessionNewResult, requestId, ex.Message); }
        }

        private async Task HandleOpenHistoryTabAsync(JObject args, PompSession current, string? sourceId)
        {
            string root; lock (_gate) root = _root;
            var requestId = args.GetString("requestId");
            string? error = null;
            try
            {
                SelectedRoot(current, sourceId);
                if (args.GetString("backend") is string backend && backend != "omp")
                    throw new InvalidOperationException(PompLanguage.Pick("이 대화는 OMP 대화가 아니에요.", "This is not an OMP conversation."));
                if (!SameRoot(root, await WorkspaceRootAsync(_workspaceEpoch.Token).ConfigureAwait(false)))
                    throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 바뀌었어요.", "Workspace changed."));
                var store = new RecentSessionStore(_environment.DataDirectory, root);
                var (id, path) = store.ResolveForOpen(args.GetString("root") ?? "", args.GetString("id") ?? "", current.ConversationFile);
                var saved = _tabs.Read(root);
                var row = saved.Conversations.FirstOrDefault(e => e.SessionId == id);
                var partner = row?.Partner;
                var live = Find(root, id);
                if (live == null)
                {
                    lock (_gate) live = _channels.Keys.FirstOrDefault(s => SameRoot(s.ConversationRoot, root) &&
                        string.Equals(s.ConversationFile, path, StringComparison.OrdinalIgnoreCase));
                }
                if (live != null && (live.JournalOwner.Id != id || (live.ConversationId == id && live.ConversationFile is string liveFile && !string.Equals(liveFile, path, StringComparison.OrdinalIgnoreCase))))
                    throw new InvalidOperationException(PompLanguage.Pick("선택한 대화와 파일의 세션 ID가 달라요.", "The selected conversation and the file have different session IDs."));

                // Never switch a live writer to its own file. Reattaching also restores its
                // transcript and pending dialogs without aborting or re-authorizing anything.
                var slot = row?.Slot;
                if (live == null && row?.Open != true && id != saved.Main)
                {
                    var ownerId = slot != null ? saved.Conversations.FirstOrDefault(e => e.Open && e.Slot == slot)?.SessionId
                        : partner == null || partner.Kind == "main" ? saved.Main : _tabs.OpenSession(root, partner);
                    // Reuse an idle additional tab of this family when browsing the archive.
                    // Reading the next journal does not require another engine per entry.
                    var currentPartner = saved.Conversations.FirstOrDefault(e => e.SessionId == sourceId)?.Partner;
                    var compatibleSlot = current.ConversationSlot != null && slot == null &&
                        (currentPartner?.Kind ?? "main") == (partner?.Kind ?? "main") && currentPartner?.Id == partner?.Id;
                    var owner = compatibleSlot ? current : ownerId == null ? null : Find(root, ownerId);
                    if (owner != null)
                    {
                        if (await owner.TryChangeIdleConversationAsync(requestId, args, id).ConfigureAwait(false))
                        {
                            if (ReferenceEquals(owner, current)) return; // Its page already got the result.
                            if (owner.ConversationId != id || !string.Equals(owner.ConversationFile, path, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException(PompLanguage.Pick("요청한 대화를 복원하지 못했어요.", "The requested conversation was not restored."));
                            live = owner;
                            slot = owner.ConversationSlot;
                        }
                        else slot = Guid.NewGuid().ToString("N");
                    }
                }
                await ActivateAsync(root, id, partner, requestId, existing: live, slot: slot, file: path).ConfigureAwait(false);
            }
            catch (Exception ex) { error = ex.Message; Reply(UiMessageTypes.SessionNewResult, requestId, error); }
            await ActiveSession.PublishManagedHistoryAsync(root, requestId, error).ConfigureAwait(false);
        }

        private async Task<string> WorkspaceRootAsync(CancellationToken token)
        {
            var root = await _environment.GetWorkspaceRootAsync(token).ConfigureAwait(false);
            return !string.IsNullOrWhiteSpace(root) && Directory.Exists(root) ? root! : Path.Combine(_environment.DataDirectory, "workspace");
        }
        private static bool SameRoot(string a, string b)
        {
            if (!Path.IsPathRooted(a) || !Path.IsPathRooted(b)) return false;
            try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException) { return false; }
        }
        /// <summary>
        /// Data recorded for another folder is rebased before the host reads any store of <paramref name="root"/>
        /// (the engine start of a child would be too late for the saved-conversation lookup). A failure only costs the saved conversation.
        /// </summary>
        private async Task ReconcileOriginAsync(string root, CancellationToken token)
        {
            try
            {
                var origin = await WorkspaceOrigin.ReconcileAsync(root, _environment as IPompRecycleBin, _logger, token).ConfigureAwait(false);
                if (origin.Change != WorkspaceOrigin.Change.None) lock (_gate) { _origin = origin; _originRoot = root; }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            { _logger.Warn("Could not check where this workspace's POMP data came from: " + ex.Message); }
        }

        /// <summary>The native child that starts in a reconciled root reports the change to the user, as its own check would have.</summary>
        private void HandOrigin(PompSession child, string root)
        {
            WorkspaceOrigin.Outcome origin;
            lock (_gate)
            {
                if (_origin == null || !SameRoot(_originRoot, root)) return;
                origin = _origin; _origin = null;
            }
            child.AdoptWorkspaceOrigin(origin);
        }

        private void InitializeWorkspaceConversation(PompSession child, string root)
        {
            var tabs = _tabs.Read(root);
            var selected = tabs.Selected == null ? null : tabs.Conversations.FirstOrDefault(e => e.SessionId == tabs.Selected && e.Open);
            // Resolve the native journal in recovery, after the engine's session folder (including any legacy references) has moved.
            child.InitializeConversation(root, selected?.SessionId ?? tabs.Main, null, selected?.Partner, selected?.Slot);
        }

        public async Task EnsureStartedAsync(CancellationToken token)
        {
            bool first;
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(PompConversationHost));
                _startRequested = true; first = _root.Length == 0;
            }
            var root = await WorkspaceRootAsync(token).ConfigureAwait(false);
            // Before the first store read of this root, and never under _gate.
            if (first) await ReconcileOriginAsync(root, token).ConfigureAwait(false);
            PompSession? initialized = null;
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(PompConversationHost));
                if (_root.Length == 0)
                {
                    InitializeWorkspaceConversation(_active, root);
                    _root = root; initialized = _active;
                }
            }
            if (initialized != null) HandOrigin(initialized, root);
            StartAutomationTimer();
            await ActiveSession.EnsureStartedAsync(token).ConfigureAwait(false);
        }

        public async Task RestartAsync(CancellationToken token)
        {
            PompSession[] sessions;
            lock (_gate) { if (_disposed) throw new ObjectDisposedException(nameof(PompConversationHost)); sessions = _channels.Keys.ToArray(); }
            // Settings affect all engines, not just the selected conversation. Every restart restores its own session.
            foreach (var session in sessions) await session.RestartAsync(token).ConfigureAwait(false);
            PublishTabs();
        }

        private async Task HandleTabAsync(JObject args)
        {
            var requestId = (string?)args["requestId"] ?? "";
            var action = (string?)args["action"];
            var switching = action != "close";
            try
            {
                string root;
                lock (_gate) { if (_disposed) return; root = _root; }
                if (root.Length == 0) throw new InvalidOperationException(PompLanguage.Pick("연결된 작업 영역이 없어요.", "No workspace is connected."));
                var current = ActiveSession;
                if (action == "open")
                {
                    var partner = args["partner"]?.ToObject<ConversationPartnerPayload>() ?? throw new ArgumentException(PompLanguage.Pick("대화 상대가 비어 있어요.", "The conversation partner is empty."));
                    if (partner.Kind != "agent" && partner.Kind != "team") throw new ArgumentException(PompLanguage.Pick("대화 상대가 올바르지 않아요.", "The conversation partner is invalid."));
                    current.CheckConversationPartner(partner);
                    var id = _tabs.OpenSession(root, partner) ?? MostRecent(root, partner);
                    if (id == current.ConversationId) throw new InvalidOperationException(PompLanguage.Pick("이미 열려 있는 탭이에요.", "That tab is already open."));
                    await ActivateAsync(root, id, partner, requestId).ConfigureAwait(false);
                }
                else if (action == "activate")
                {
                    var requested = (string?)args["sessionId"];
                    var live = requested == null ? null : Find(root, requested);
                    if (live != null && live.ConversationId == requested && !ReferenceEquals(live, current))
                    {
                        // No recovery, roster or slot lookup: the manifest write itself checks that this live row is still open.
                        await ActivateAsync(root, requested, null, requestId, existing: live, openTab: true, requireOpenRow: true).ConfigureAwait(false);
                        return;
                    }
                    var snapshot = _tabs.Read(root);
                    var id = requested;
                    ConversationPartnerPayload? partner = null;
                    if (id != null)
                    {
                        var entry = snapshot.Conversations.FirstOrDefault(e => e.Open && e.SessionId == id)
                            ?? throw new InvalidOperationException(PompLanguage.Pick("탭을 찾을 수 없어요.", "The tab was not found."));
                        partner = entry.Partner;
                    }
                    else id = snapshot.Main;
                    if (id == current.ConversationId || (id == null && current.ConversationSlot == null &&
                        !snapshot.Conversations.Any(e => e.SessionId == current.ConversationId && e.Partner.Kind != "main")))
                        throw new InvalidOperationException(PompLanguage.Pick("이미 열려 있는 탭이에요.", "That tab is already open."));
                    await ActivateAsync(root, id, partner, requestId, existing: id == null ? UnstartedSession(root) : null,
                        selectBeforeStart: id == null && partner == null, slot: snapshot.Conversations.FirstOrDefault(e => e.SessionId == id)?.Slot, openTab: true).ConfigureAwait(false);
                }
                else if (action == "close")
                {
                    var snapshot = _tabs.Read(root);
                    var id = (string?)args["sessionId"];
                    if (id == null || !snapshot.Conversations.Any(e => e.Open && e.SessionId == id)) throw new InvalidOperationException(PompLanguage.Pick("탭을 찾을 수 없어요.", "The tab was not found."));
                    var target = Find(root, id);
                    if (current.ConversationId == id)
                    {
                        switching = true;
                        await ActivateAsync(root, snapshot.Main, null, requestId, existing: snapshot.Main == null ? UnstartedSession(root) : null,
                            selectBeforeStart: snapshot.Main == null).ConfigureAwait(false);
                    }
                    if (target != null && !ReferenceEquals(target, ActiveSession)) RemoveChild(target);
                    _tabs.Close(root, id);
                    PublishTabs();
                    if (!switching) Reply(UiMessageTypes.ConversationTabReply, requestId, null);
                }
                else throw new ArgumentException(PompLanguage.Pick("알 수 없는 탭 명령이에요.", "Unknown tab command."));
            }
            catch (Exception ex)
            {
                if (switching) Reply(UiMessageTypes.SessionNewResult, requestId, ex.Message);
                else Reply(UiMessageTypes.ConversationTabReply, requestId, ex.Message);
            }
        }

        private string? MostRecent(string root, ConversationPartnerPayload partner)
        {
            var entries = new RecentSessionStore(_environment.DataDirectory, root).List(null, null, null)["entries"] as JArray;
            var candidates = new HashSet<string>(_tabs.Read(root).Conversations.Where(e => e.Slot == null &&
                e.Partner.Kind == partner.Kind && e.Partner.Id == partner.Id).Select(e => e.SessionId), StringComparer.Ordinal);
            return entries?.OfType<JObject>().Select(entry => (string?)entry["sessionId"]).FirstOrDefault(id => id != null && candidates.Contains(id));
        }

        private PompSession? UnstartedSession(string root)
        {
            lock (_gate) return _channels.Keys.FirstOrDefault(session => session.JournalOwner.Id == null && session.ConversationSlot == null
                && (string.IsNullOrEmpty(session.ConversationRoot) || SameRoot(session.ConversationRoot, root)));
        }

        private PompSession? Find(string root, string id)
        {
            lock (_gate) return _channels.Keys.FirstOrDefault(session =>
            {
                var owner = session.JournalOwner;
                return owner.Id == id && SameRoot(owner.Root, root);
            });
        }

        private async Task ActivateAsync(string root, string? id, ConversationPartnerPayload? partner, string? requestId,
            PompSession? existing = null, bool selectBeforeStart = false, string? slot = null, string? file = null,
            bool openTab = false, bool requireOpenRow = false)
        {
            CancellationToken epoch;
            lock (_gate) { if (_disposed) throw new ObjectDisposedException(nameof(PompConversationHost)); epoch = _workspaceEpoch.Token; }
            var (destination, created) = await OpenChildAsync(root, id, partner, existing, selectBeforeStart, epoch, slot, file).ConfigureAwait(false);
            if (epoch.IsCancellationRequested)
            {
                if (created) RemoveChild(destination);
                epoch.ThrowIfCancellationRequested();
            }
            PompSession previous; IUiChannel? page; Channel oldProxy, newProxy;
            ConversationTabStore.Snapshot selectedTabs; long selectedPublication;
            try
            {
                if ((partner != null || slot != null) && destination.ConversationId is string destinationId && (!openTab || created || id != destinationId))
                    _tabs.Observe(root, destinationId, created ? partner : null, slot);
                lock (_gate)
                {
                    if (_disposed) throw new ObjectDisposedException(nameof(PompConversationHost));
                    epoch.ThrowIfCancellationRequested();
                    var selectedId = destination.ConversationId;
                    if (requireOpenRow && selectedId != id)
                        throw new InvalidOperationException(PompLanguage.Pick("요청한 대화를 복원하지 못했어요.", "The requested conversation was not restored."));
                    selectedTabs = _tabs.Select(root, selectedId, requireOpenRow);
                    selectedPublication = _tabsPublication;
                    previous = _active; page = _page; oldProxy = _channels[previous]; newProxy = _channels[destination];
                    if (page != null)
                    {
                        newProxy.DeferReady();
                        destination.AttachUi(newProxy);
                    }
                    _active = destination;
                    _activeConversationId = selectedId;
                }
            }
            catch
            {
                if (created) RemoveChild(destination);
                throw;
            }
            if (!ReferenceEquals(previous, destination)) ActiveSessionChanged?.Invoke(this, EventArgs.Empty);
            if (page != null)
            {
                if (!ReferenceEquals(previous, destination)) previous.DetachUi(oldProxy);
                try
                {
                    await page.PostAsync(new UiMessage(UiMessageTypes.SessionNewResult, new SessionNewResultPayload
                    {
                        RequestId = requestId, Status = "completed", ReplaySessionId = !created && page.IsReady ? destination.ConversationId : null,
                    })).ConfigureAwait(false);
                    // Bind the destination's draft before any queued editor prefill or prompt is replayed.
                    PublishTabs(reuseTitles: !created, manifest: selectedTabs, manifestPublication: selectedPublication);
                }
                catch (Exception ex) { _logger.Warn("Could not announce the active conversation: " + ex.Message); }
                finally { newProxy.AllowReady(resumeTab: !created); }
            }
            if (selectBeforeStart)
            {
                // Keep setup/error UI reachable when authentication or startup fails after selection.
                try { await destination.EnsureStartedAsync(epoch).ConfigureAwait(false); }
                catch (Exception ex) when (!(ex is OperationCanceledException)) { _logger.Warn("The selected conversation could not start: " + ex.Message); }
            }
            // The tab left behind may still run with accounts or model servers from before a change.
            previous.RestartIfCredentialsStale();
        }

        /// <summary>
        /// The live conversation <paramref name="id"/> (or <paramref name="existing"/>), else a new child started for it and, with
        /// <paramref name="partner"/>, for that agent or team. The child is not selected and gets no page: a conversation can work in the
        /// background. With <paramref name="startLater"/> the caller starts the engine after selecting it.
        /// </summary>
        /// <param name="unattended">An automation run's new tab: its engine starts without Q&amp;A (<see cref="PompSession.PrepareUnattended"/>).</param>
        private async Task<(PompSession Session, bool Created)> OpenChildAsync(string root, string? id, ConversationPartnerPayload? partner,
            PompSession? existing, bool startLater, CancellationToken epoch, string? slot = null, string? file = null, bool unattended = false)
        {
            var destination = existing ?? (id == null ? null : Find(root, id));
            epoch.ThrowIfCancellationRequested();
            if (destination != null)
            {
                if (id != null && destination.ConversationId != id)
                {
                    await destination.EnsureStartedAsync(epoch).ConfigureAwait(false);
                    await destination.WaitForConversationAsync(epoch).ConfigureAwait(false);
                    if (destination.ConversationId != id) throw new InvalidOperationException(PompLanguage.Pick("요청한 대화를 복원하지 못했어요.", "The requested conversation was not restored."));
                }
                return (destination, false);
            }
            file ??= id == null ? null : new RecentSessionStore(_environment.DataDirectory, root).FindConversationFile(id);
            if (file == null) id = null; // A never-materialized conversation has no journal. Keep its ownership until its successor is confirmed.
            lock (_gate) destination = CreateChild();
            try
            {
                destination.InitializeConversation(root, id, file, partner, slot);
                if (unattended) destination.PrepareUnattended();
                HandOrigin(destination, root);
                if (!startLater)
                {
                    await destination.EnsureStartedAsync(epoch).ConfigureAwait(false);
                    await destination.WaitForConversationAsync(epoch).ConfigureAwait(false);
                    epoch.ThrowIfCancellationRequested();
                    if (!SameRoot(root, destination.ConversationRoot)) throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 바뀌었어요.", "Workspace changed."));
                    if (id != null && destination.ConversationId != id) throw new InvalidOperationException(PompLanguage.Pick("요청한 대화를 복원하지 못했어요.", "The requested conversation was not restored."));
                }
            }
            catch { RemoveChild(destination); throw; }
            return (destination, true);
        }

        private void RemoveChild(PompSession child)
        {
            Channel? proxy;
            lock (_gate) { if (!_channels.TryGetValue(child, out proxy)) return; _channels.Remove(child); }
            child.DetachUi(proxy);
            child.ConversationStateChanged -= OnConversationStateChanged;
            child.AgentRosterChanged -= OnAgentRosterChanged;
            child.KnowledgeStoreMutated -= OnKnowledgeStoreMutated;
            child.RelayChanged -= OnRelayChanged;
            StopRelaysTo(child);
            child.Dispose();
        }

        private void Reply(string type, string? id, string? error)
        {
            IUiChannel? page; lock (_gate) page = _page;
            if (page == null) return;
            var payload = type == UiMessageTypes.SessionNewResult
                ? new UiMessage(type, new SessionNewResultPayload { RequestId = id, Status = error == null ? "completed" : "failed", Message = error })
                : new UiMessage(type, new UiCommandReplyPayload { RequestId = id ?? "", Ok = error == null, Error = error });
            _ = page.PostAsync(payload);
        }

        private void RoutePlanCommand(UiMessage message)
        {
            IUiChannel? page; string root; CancellationToken epoch;
            lock (_gate) { page = _page; root = _root; epoch = _workspaceEpoch.Token; }
            if (page == null) return;
            void Respond(UiMessage result)
            {
                lock (_gate)
                    if (_disposed || epoch.IsCancellationRequested || !ReferenceEquals(page, _page)) return;
                page.PostAsync(result).Forget(_logger, "plan reply");
            }
            void Refuse(string error) => Respond(new UiMessage(
                message.Type == UiMessageTypes.AgentPlanPage ? UiMessageTypes.AgentPlanPageResult : UiMessageTypes.AgentPlanResult,
                new UiCommandReplyPayload { RequestId = (string?)message.Payload?["requestId"] ?? "", Ok = false, Error = error }));
            var requestedRoot = (string?)message.Payload?["root"];
            var id = (string?)message.Payload?["sessionId"];
            if (epoch.IsCancellationRequested || string.IsNullOrEmpty(requestedRoot) || !SameRoot(requestedRoot!, root) || string.IsNullOrEmpty(id))
            {
                Refuse(PompLanguage.Pick("워크플로의 대화나 작업 영역이 바뀌었어요.", "The workflow's conversation or workspace changed."));
                return;
            }
            var owner = Find(root, id!);
            if (owner == null)
            {
                Refuse(PompLanguage.Pick("워크플로의 대화가 닫혔어요.", "The workflow's conversation is closed."));
                return;
            }
            async Task Dispatch()
            {
                try { await owner.RunPlanCommandAsync(message, Respond).ConfigureAwait(false); }
                catch (Exception ex) { Refuse(ex.Message); }
            }
            Dispatch().Forget(_logger, "conversation plan command");
        }

        private void PublishTabs(bool reuseTitles = false, ConversationTabStore.Snapshot? manifest = null, long manifestPublication = 0)
        {
            IUiChannel? page; PompSession active; PompSession[] sessions; string root; long publication;
            Dictionary<(string, string?), string?>? cached;
            lock (_gate)
            {
                // A background tab might have changed slots while we were announcing the selection.
                if (_tabsPublication != manifestPublication) manifest = null;
                page = _page; active = _active; sessions = _channels.Keys.ToArray(); root = _root; publication = ++_tabsPublication;
                cached = reuseTitles && _tabTitlesRoot == root ? _tabTitles : null;
            }
            if (page == null || root.Length == 0) return;
            var titles = cached == null ? new Dictionary<(string, string?), string?>() : new Dictionary<(string, string?), string?>(cached);
            var state = active.GetConversationTabs(root, titles, manifest);
            state.SessionId = active.ConversationId;
            var live = sessions.Where(session => SameRoot(session.ConversationRoot, root)).ToArray();
            // Project each live engine once. A non-live persisted tab retains its role/title
            // (or session id) and explicitly does not advertise busy work or pending decisions.
            var rows = state.Tabs.ToDictionary(tab => tab.SessionId, StringComparer.Ordinal);
            state.MainRunning = state.MainWaiting = false;
            foreach (var child in live)
            {
                var id = child.ConversationId;
                if (id == null) continue;
                if (state.Main == id) { state.MainRunning = child.ConversationRunning; state.MainWaiting = child.ConversationWaiting; }
                else if (rows.TryGetValue(id, out var row))
                {
                    row.IsRunning = child.ConversationRunning; row.Waiting = child.ConversationWaiting;
                    if (child.ConversationSlot != null && child.ConversationName is string name && !string.IsNullOrWhiteSpace(name)) row.Title = name;
                }
            }
            state.Plans = live.Select(session => session.ConversationPlan).OfType<ConversationPlanPayload>().ToList();
            lock (_gate)
            {
                // Concurrent engine updates must not publish an older projection after a newer one.
                if (_disposed || publication != _tabsPublication || !ReferenceEquals(_page, page)
                    || !ReferenceEquals(_active, active) || !SameRoot(root, _root)) return;
                _tabTitles = titles; _tabTitlesRoot = root;
                _ = page.PostAsync(new UiMessage(UiMessageTypes.ConversationTabsState, state));
            }
        }

        private Task PostFromChildAsync(PompSession session, UiMessage message, CancellationToken token)
        {
            IUiChannel? page;
            lock (_gate) page = !_disposed && ReferenceEquals(session, _active) ? _page : null;
            if (message.Type == UiMessageTypes.ConversationTabsState) { PublishTabs(); return Task.CompletedTask; }
            return page == null ? Task.CompletedTask : page.PostAsync(message, token);
        }

        public void Dispose()
        {
            PompSession[] children; Timer? automation;
            lock (_gate)
            {
                if (_disposed) return;
                _workspaceEpoch.Cancel();
                _workspaceDebounce?.Cancel();
                _disposed = true;
                if (_page != null) _page.MessageReceived -= Receive;
                _page = null;
                children = _channels.Keys.ToArray();
                automation = _automationTimer; _automationTimer = null;
            }
            automation?.Dispose();
            StopAutomationRuns();
            _credentialEpoch.Advanced -= OnCredentialsAdvanced;
            _credentialEpoch.ModelListsChanged -= OnModelListsChanged;
            try { _adapters.Solution.SolutionChanged -= OnSolutionChanged; }
            catch (Exception ex) { _logger.Warn("Could not unsubscribe from workspace changes: " + ex.Message); }
            _workspaceDebounce?.Dispose();
            _workspaceEpoch.Dispose();
            foreach (var child in children) RemoveChild(child);
        }

        private sealed class Channel : IUiReplayChannel
        {
            private readonly PompConversationHost _owner;
            private readonly PompSession _session;
            // Engine request ids are local to their process. A response from the tab we just
            // left must never authorize a different engine whose pending prompt has the same id.
            private readonly string _requestPrefix = Guid.NewGuid().ToString("N") + ":";
            private bool _deferReady;
            public Channel(PompConversationHost owner, PompSession session) { _owner = owner; _session = session; }
            public bool IsReady { get { lock (_owner._gate) return !_deferReady && _owner._page?.IsReady == true; } }
            public event EventHandler<UiMessage>? MessageReceived;
            public void DeferReady() { lock (_owner._gate) _deferReady = true; }
            public void AllowReady(bool resumeTab = false)
            {
                bool ready;
                lock (_owner._gate)
                {
                    _deferReady = false;
                    ready = ReferenceEquals(_owner._active, _session) && _owner._page?.IsReady == true;
                }
                if (!ready) return;
                if (resumeTab) _session.ResumeTab(this);
                else Deliver(new UiMessage(UiMessageTypes.UiReady, new JObject()));
            }
            public void Deliver(UiMessage message)
            {
                lock (_owner._gate) if (_deferReady && message.Type == UiMessageTypes.UiReady) return;
                if (message.Type == UiMessageTypes.PermissionRespond || message.Type == UiMessageTypes.DialogRespond)
                {
                    var request = message.Payload.GetString("requestId");
                    if (request == null || !request.StartsWith(_requestPrefix, StringComparison.Ordinal)) return;
                    message = WithRequestId(message, request.Substring(_requestPrefix.Length));
                }
                MessageReceived?.Invoke(this, message);
            }
            public Task PostAsync(UiMessage message, CancellationToken token = default)
            {
                if ((message.Type == UiMessageTypes.PermissionRequest || message.Type == UiMessageTypes.PermissionDismiss ||
                    message.Type == UiMessageTypes.DialogRequest || message.Type == UiMessageTypes.DialogDismiss) && message.Payload.GetString("requestId") is string request)
                    message = WithRequestId(message, _requestPrefix + request);
                return _owner.PostFromChildAsync(_session, message, token);
            }
            public async Task PostReplayAsync(IReadOnlyList<UiMessage> frames, CancellationToken token)
            {
                IUiChannel? page;
                lock (_owner._gate) page = !_owner._disposed && ReferenceEquals(_session, _owner._active) ? _owner._page : null;
                if (page == null) return;
                if (page is IUiReplayChannel batch) await batch.PostReplayAsync(frames, token).ConfigureAwait(false);
                else foreach (var frame in frames)
                {
                    token.ThrowIfCancellationRequested();
                    // Ordinary channels don't promise to leave the hub's retained frames alone.
                    await page.PostAsync(new UiMessage(frame.Type, frame.Payload?.DeepClone(), frame.Id), token).ConfigureAwait(false);
                }
            }
            private static UiMessage WithRequestId(UiMessage message, string id)
            {
                var payload = (JObject)message.Payload!.DeepClone();
                payload["requestId"] = id;
                return new UiMessage(message.Type, payload, message.Id);
            }
        }
    }
}
