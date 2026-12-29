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
using Pomp.Features.RemoteChannels;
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
        private string? _lastDefaultAgent;
        private readonly Dictionary<PompSession, Channel> _channels = new Dictionary<PompSession, Channel>();
        private IUiChannel? _page;
        // The page that still shows the previous conversation: the switch to _active is committed but not yet announced to it.
        private IUiChannel? _pageBehind;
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
            _options.AcpCatalog.BindStore(environment.DataDirectory, _logger);
            _workspaceTrust = new WorkspaceTrust(environment.DataDirectory, ToolResourceFiles.Home(_options.UserHome), _logger);
            _tabs = new ConversationTabStore(environment.DataDirectory, _logger);
            _tabCommands = new SerialQueue(_logger);
            _credentialEpoch.Advanced += OnCredentialsAdvanced;
            _credentialEpoch.ModelListsChanged += OnModelListsChanged;
            _credentialEpoch.LocalServersChanged += OnLocalServersChanged;
            _lastDefaultAgent = NormalizeDefaultAgent((_settings as IDefaultAgentSettings)?.DefaultAgent);
            _settings.Changed += OnSettingsChanged;
            _active = CreateChild();
            try { _adapters.Solution.SolutionChanged += OnSolutionChanged; }
            catch (Exception ex) { _logger.Warn("Could not subscribe to workspace changes: " + ex.Message); }
            _remoteEvents = new SerialQueue(_logger);
            _remote = new RemoteChannelHub(this, environment.DataDirectory, _logger);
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
            session.RelayUndelivered = KeepRelayOutcome;
            session.AutomationHost = this;
            session.AcpLogoutRequested = DisconnectAllAcpTabs;
            session.RelayChanged += OnRelayChanged;
            _channels.Add(session, new Channel(this, session));
            return session;
        }

        private void DisconnectAllAcpTabs()
        {
            PompSession[] sessions;
            lock (_gate) { if (_disposed) return; sessions = _channels.Keys.ToArray(); }
            foreach (var session in sessions) session.DisconnectAcp();
        }

        private void OnAgentRosterChanged()
        {
            PompSession visible;
            lock (_gate) { if (_disposed || _page == null) return; visible = _active; }
            // Detached tabs read the shared files on resume. Publish the visible tab's own restart status, not the writer's.
            visible.PublishAgentsState();
            _tabCommands.Enqueue(RefreshPartnersAsync).Forget(_logger, "refresh conversation partners");
        }

        private async Task RefreshPartnersAsync()
        {
            string root;
            lock (_gate) { if (_disposed || _root.Length == 0) return; root = _root; }
            var partners = new WorkspacePartners(root, _options);
            var open = _tabs.Read(root).Conversations.Where(row => row.Open).ToList();
            foreach (var row in open)
            {
                if (partners.Available(row.Partner)) continue;
                var child = Find(root, row.SessionId);
                // A roster edit must not abort a turn or discard its pending approvals.
                if (child != null && child.HasWorkAtRisk) continue;
                if (child != null && ReferenceEquals(child, ActiveSession))
                {
                    var next = open.FirstOrDefault(e => partners.Available(e.Partner));
                    var partner = next?.Partner ?? partners.Initial(InitialAgent);
                    if (partner != null)
                    {
                        await ActivateAsync(root, next?.SessionId ?? MostRecent(root, partner), partner, null,
                            slot: next?.Slot, closeSessionId: row.SessionId, closeOnlyIdle: true).ConfigureAwait(false);
                        continue;
                    }
                }
                else if (child != null) RemoveChild(child);
                _tabs.Close(root, row.SessionId);
            }
            PublishTabs();
        }

        private void OnKnowledgeStoreMutated(PompSession writer)
        {
            var root = writer.KnowledgeRoot;
            PompSession[] others;
            lock (_gate)
            {
                if (_disposed || _channels.Count < 2 || !_channels.ContainsKey(writer)) return;
                others = _channels.Keys.Where(s => s != writer && SameRoot(s.KnowledgeRoot, root)).ToArray();
            }
            foreach (var session in others) session.RefreshSharedKnowledge();
        }

        private void OnConversationStateChanged(object? sender, EventArgs e)
        {
            if (sender is PompSession changed) SyncBackgroundSessionState(changed);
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
            if (!ReferenceEquals(session, ActiveSession)) session.RestartWhenIdleIfCredentialsStale();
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
            ForgetRemoteModels();
            Task.Run(() =>
            {
                foreach (var session in sessions)
                {
                    session.PublishSetupState();
                    if (!ReferenceEquals(session, active)) session.RestartWhenIdleIfCredentialsStale();
                }
            }).Forget(_logger, "apply the changed accounts to the other tabs");
        }

        /// <summary>A sign-in in one tab is live for every engine (they read the same omp profile): the other tabs ask theirs for the list again.</summary>
        private void OnModelListsChanged(object? sender, EventArgs e)
        {
            PompSession[] sessions;
            lock (_gate) { if (_disposed) return; sessions = _channels.Keys.ToArray(); }
            ForgetRemoteModels();
            Task.Run(() => { foreach (var session in sessions) session.ForgetModelList(sender); }).Forget(_logger, "refresh the other tabs' model lists");
        }

        /// <summary>Non-shared local model servers changed in one tab: sync every other running engine without restarting it.</summary>
        private void OnLocalServersChanged(object? sender, EventArgs e)
        {
            PompSession[] sessions;
            lock (_gate) { if (_disposed) return; sessions = _channels.Keys.ToArray(); }
            ForgetRemoteModels();
            Task.Run(() => { foreach (var session in sessions) session.SyncLocalServersFromOtherTab(sender); }).Forget(_logger, "sync local model servers to the other tabs");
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
            PompSession owner; Channel proxy; bool behind;
            lock (_gate)
            {
                if (_disposed || !ReferenceEquals(sender, _page)) return;
                owner = _active; proxy = _channels[owner];
                behind = ReferenceEquals(sender, _pageBehind);
            }
            if (message.Type == UiMessageTypes.PermissionRespond || message.Type == UiMessageTypes.DialogRespond)
            {
                RouteAnswer(message);
                return;
            }
            if (message.Type == UiMessageTypes.ChatRelayApproval)
            {
                RouteRelayApproval(owner, message.Payload ?? new JObject());
                return;
            }
            // The Remote tab belongs to the window, not to a conversation.
            if (message.Type == UiMessageTypes.RemoteCommand)
            {
                _remote.HandleCommand(message.Payload ?? new JObject());
                return;
            }
            if (message.Type == UiMessageTypes.UiReady)
            {
                proxy.Deliver(message);
                _remote.PublishState();
                return;
            }
            if (behind && RefuseLateCommand((IUiChannel)sender!, message)) return;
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
            if (message.Type == UiMessageTypes.ProblemsCommand && message.Payload.GetString("action") == "solve")
            {
                var page = (IUiChannel)sender!;
                CancellationToken epoch;
                lock (_gate) epoch = _workspaceEpoch.Token;
                _tabCommands.Enqueue(() => SolveProblemsAsync(page, owner, message.Payload!, epoch));
                return;
            }
            if (message.Type == UiMessageTypes.ConversationTab)
            {
                // A stop opens, closes and selects nothing: it does not wait until another conversation's engine has started.
                if (message.Payload.GetString("action") == "stop")
                {
                    Task.Run(() => HandleTabAsync(message.Payload!)).Forget(_logger, "stop a background conversation");
                    return;
                }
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
                    var deletedId = (string?)message.Payload?["sessionId"];
                    // Keep tab open/close/history switches serialized until recycling has finished.
                    await owner.RunHistoryCommandAsync(message.Payload ?? new JObject(), (id, path) =>
                    {
                        PompSession[] sessions;
                        lock (_gate) sessions = _channels.Keys.Where(session => !ReferenceEquals(session, owner)).ToArray();
                        return sessions.Any(session => session.JournalOwner.Id == id ||
                            string.Equals(session.ConversationFile, path, StringComparison.OrdinalIgnoreCase));
                    }).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(deletedId))
                    {
                        var removed = false;
                        lock (_gate) removed = _unseenCompleted.Remove(deletedId!);
                        if (removed) PublishTabs();
                    }
                });
                return;
            }
            if (message.Type == UiMessageTypes.SessionHistory && (string?)message.Payload?["action"] == "rename" && !string.IsNullOrEmpty((string?)message.Payload?["id"]))
            {
                _tabCommands.Enqueue(async () =>
                {
                    var renamedSessionId = (string?)message.Payload?["sessionId"];
                    var renamedTitle = ((string?)message.Payload?["name"])?.Trim();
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
                    if (!string.IsNullOrEmpty(renamedSessionId) && !string.IsNullOrEmpty(renamedTitle))
                    {
                        var updated = false;
                        lock (_gate)
                        {
                            if (_unseenCompleted.TryGetValue(renamedSessionId!, out var unseen))
                            {
                                unseen.Title = renamedTitle;
                                updated = true;
                            }
                        }
                        if (updated) PublishTabs();
                    }
                });
                return;
            }
            if (message.Type is UiMessageTypes.ChatSend or UiMessageTypes.ChatSteer or UiMessageTypes.ChatStop or UiMessageTypes.BtwAsk or UiMessageTypes.BtwCancel
                && message.Payload?["sessionId"] is JToken expected && (expected.Type != JTokenType.String || (string?)expected != owner.ConversationId))
            {
                if (message.Type is UiMessageTypes.ChatSend or UiMessageTypes.ChatSteer) RejectLateSend((IUiChannel)sender!, message);
                else if (message.Type == UiMessageTypes.BtwAsk) RejectLateQuestion((IUiChannel)sender!, message);
                return;
            }
            proxy.Deliver(message);
        }

        private static void RejectLateSend(IUiChannel page, UiMessage message) =>
            _ = page.PostAsync(new UiMessage(UiMessageTypes.Error, new UiErrorInfo { Code = "queue_rejected",
                ClientMessageId = message.Payload.GetString("clientMessageId"), Retryable = false,
                Message = PompLanguage.Pick("대화가 바뀌어 메시지를 보내지 않았어요.", "The conversation changed; the message was not sent.") }));

        private static void RejectLateQuestion(IUiChannel page, UiMessage message) =>
            _ = page.PostAsync(new UiMessage(UiMessageTypes.BtwReply, new BtwReplyPayload { RequestId = message.Payload.GetString("requestId") ?? "", Ok = false,
                Error = PompLanguage.Pick("대화가 바뀌어 질문하지 않았어요. 다시 질문해 주세요.", "The conversation changed; the question was not asked. Ask it again.") }));

        /// <summary>
        /// A command from a page that still shows the previous conversation was meant for that one, and most commands name none (a model
        /// choice, clearing the queue): it must not act on the conversation selected meanwhile. False for what names its own target.
        /// </summary>
        private bool RefuseLateCommand(IUiChannel page, UiMessage message)
        {
            var requestId = message.Payload.GetString("requestId");
            var changed = PompLanguage.Pick("대화가 바뀌어 요청을 적용하지 않았어요.", "The conversation changed; the request was not applied.");
            switch (message.Type)
            {
                case UiMessageTypes.UiLog:
                case UiMessageTypes.ConversationTab:
                case UiMessageTypes.AgentPlan:
                case UiMessageTypes.AgentPlanPage:
                case UiMessageTypes.AgentPlanEdit:
                case UiMessageTypes.AgentPlanAction:
                    return false;
                case UiMessageTypes.ProblemsCommand when message.Payload.GetString("action") == "solve":
                    return false;
                case UiMessageTypes.ChatSend:
                case UiMessageTypes.ChatSteer:
                    RejectLateSend(page, message);
                    return true;
                case UiMessageTypes.BtwAsk:
                    RejectLateQuestion(page, message);
                    return true;
                case UiMessageTypes.SessionNew:
                case UiMessageTypes.SessionHistory when message.Payload.GetString("action") == "switch":
                    Reply(UiMessageTypes.SessionNewResult, requestId, changed);
                    return true;
                case UiMessageTypes.ChatQueue:
                    Reply(UiMessageTypes.ChatQueueReply, requestId, changed);
                    return true;
                case UiMessageTypes.SetupCommand:
                    ActiveSession.RejectSetupCommand(requestId, changed);
                    return true;
                default:
                    _logger.Debug("Ignoring '" + message.Type + "': the page still shows the previous conversation.");
                    return true;
            }
        }

        /// <summary>An answer goes to the conversation that asked, whichever is selected by now; one that closed meanwhile gets none.</summary>
        private void RouteAnswer(UiMessage message)
        {
            if (message.Payload.GetString("requestId") is not string request) return;
            Channel? asked;
            lock (_gate) asked = _channels.Values.FirstOrDefault(channel => channel.Asked(request));
            asked?.Answer(message, request);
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
                            _pageBehind = page;
                            _root = root; _active = replacement;
                            _activeConversationId = replacement.ConversationId;
                            ClearAllBackgroundTrackingLocked();
                        }
                    }
                    catch { if (created != null) RemoveChild(created); throw; }
                    ActiveSessionChanged?.Invoke(this, EventArgs.Empty);
                    OnRemoteWorkspaceChanged(root);
                    if (page != null)
                    {
                        previous.DetachUi(oldProxy);
                        try
                        {
                            await page.PostAsync(new UiMessage(UiMessageTypes.SessionNewResult, new SessionNewResultPayload { Status = "completed" })).ConfigureAwait(false);
                        }
                        catch (Exception ex) { _logger.Warn("Could not announce the workspace conversation: " + ex.Message); }
                        finally { PageCaughtUp(page); newProxy.AllowReady(); }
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
                var partner = _tabs.Get(root, source.ConversationId);
                if (partner.Kind == "main") partner = RequireDefaultPartner(root);
                source.CheckConversationPartner(partner);
                var model = source.AcpModelId;
                var acp = model != null && PompSession.InheritAcp(root, _options, partner);
                if (!acp && !source.IsAcp && !(partner.Kind == "agent" && PompSession.UsesAcpRole(root, _options, partner.Id)) &&
                    await source.TryChangeIdleConversationAsync(requestId).ConfigureAwait(false)) return;
                if (!SameRoot(root, await WorkspaceRootAsync(_workspaceEpoch.Token).ConfigureAwait(false)))
                    throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 바뀌었어요.", "Workspace changed."));
                var replaceIdle = !source.IsConversationChangeBusy;
                if (!replaceIdle) EnsureBackgroundCapacity(root);
                await ActivateAsync(root, null, partner, requestId,
                    slot: source.ConversationSlot,
                    replaceSlot: true,
                    closeSessionId: replaceIdle ? source.ConversationId : null,
                    demoteToBackground: replaceIdle ? null : source,
                    demotePartner: replaceIdle ? null : partner,
                    acp: acp, modelId: acp ? model : null).ConfigureAwait(false);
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
                if (PompSession.IsAcpId(args.GetString("id")))
                {
                    var selected = current.ResolveAcpHistory(args);
                    if (selected == sourceId)
                    {
                        Reply(UiMessageTypes.SessionNewResult, requestId, null);
                        await ActiveSession.PublishManagedHistoryAsync(root, requestId).ConfigureAwait(false);
                        return;
                    }
                    var acpLive = Find(root, selected);
                    var savedAcp = _tabs.Read(root);
                    var entry = savedAcp.Conversations.FirstOrDefault(e => e.SessionId == selected);
                    var historyPartner = entry?.Partner ?? (acpLive != null ? BackgroundPartner(acpLive) : null) ?? RequireDefaultPartner(root);
                    var currentPartner = _tabs.Get(root, sourceId);
                    if (currentPartner.Kind == "main") currentPartner = RequireDefaultPartner(root);
                    if (acpLive != null && acpLive.IsHiddenBackground)
                    {
                        await ActivateHiddenBackgroundAsync(root, acpLive, historyPartner, current, currentPartner, requestId).ConfigureAwait(false);
                    }
                    else if (entry?.Open == true)
                    {
                        await ActivateAsync(root, selected, historyPartner, requestId, existing: acpLive, slot: entry.Slot, openTab: true).ConfigureAwait(false);
                    }
                    else
                    {
                        var ownerId = ResolveHistoryOwnerId(savedAcp, historyPartner, entry?.Slot, current, currentPartner, sourceId);
                        var owner = ownerId == null ? null : (ownerId == sourceId ? current : Find(root, ownerId));
                        var ownerBusy = owner != null && owner.IsConversationChangeBusy;
                        if (ownerBusy) EnsureBackgroundCapacity(root);
                        await ActivateAsync(root, selected, historyPartner, requestId,
                            existing: acpLive,
                            slot: owner?.ConversationSlot,
                            replaceSlot: true,
                            closeSessionId: ownerBusy ? null : owner?.ConversationId,
                            disposeReplaced: !ownerBusy && owner != null && !ReferenceEquals(owner, current) ? owner : null,
                            demoteToBackground: ownerBusy ? owner : null,
                            demotePartner: ownerBusy ? historyPartner : null).ConfigureAwait(false);
                    }
                    await ActiveSession.PublishManagedHistoryAsync(root, requestId).ConfigureAwait(false);
                    return;
                }

                var rawId = args.GetString("id") ?? "";
                var directLive = string.IsNullOrEmpty(rawId) ? null : Find(root, rawId);
                string id;
                string? path;
                if (directLive != null && directLive.IsHiddenBackground)
                {
                    id = rawId;
                    path = directLive.ConversationFile;
                }
                else
                {
                    var store = new RecentSessionStore(_environment.DataDirectory, root);
                    (id, path) = store.ResolveForOpen(args.GetString("root") ?? "", rawId, current.ConversationFile);
                }

                var saved = _tabs.Read(root);
                var row = saved.Conversations.FirstOrDefault(e => e.SessionId == id);
                var live = directLive ?? Find(root, id);
                if (live == null && !string.IsNullOrEmpty(path))
                {
                    lock (_gate) live = _channels.Keys.FirstOrDefault(s => SameRoot(s.ConversationRoot, root) &&
                        string.Equals(s.ConversationFile, path, StringComparison.OrdinalIgnoreCase));
                }
                if (live != null && path != null && (live.JournalOwner.Id != id || (live.ConversationId == id && live.ConversationFile is string liveFile && !string.Equals(liveFile, path, StringComparison.OrdinalIgnoreCase))))
                    throw new InvalidOperationException(PompLanguage.Pick("선택한 대화와 파일의 세션 ID가 달라요.", "The selected conversation and the file have different session IDs."));

                var partner = row?.Partner ?? (live != null ? BackgroundPartner(live) : null) ?? RequireDefaultPartner(root);
                var currentPartnerRow = saved.Conversations.FirstOrDefault(e => e.SessionId == sourceId)?.Partner ?? current.ConversationPartner;
                if (currentPartnerRow.Kind == "main") currentPartnerRow = RequireDefaultPartner(root);

                if (live != null && ReferenceEquals(live, current))
                {
                    lock (_gate) ClearUnseenCompletedLocked(id);
                    Reply(UiMessageTypes.SessionNewResult, requestId, null);
                    PublishTabs();
                    await ActiveSession.PublishManagedHistoryAsync(root, requestId, null).ConfigureAwait(false);
                    return;
                }

                // Promoting a live hidden background session back into its agent tab never spawns a duplicate tab.
                if (live != null && live.IsHiddenBackground)
                {
                    await ActivateHiddenBackgroundAsync(root, live, partner, current, currentPartnerRow, requestId).ConfigureAwait(false);
                    await ActiveSession.PublishManagedHistoryAsync(root, requestId, null).ConfigureAwait(false);
                    return;
                }

                // Already an open visible tab (another agent/team tab or a dedicated remote/automation tab): jump to it directly.
                if (live != null && row?.Open == true)
                {
                    await ActivateAsync(root, id, partner, requestId, existing: live, openTab: true, requireOpenRow: true).ConfigureAwait(false);
                    await ActiveSession.PublishManagedHistoryAsync(root, requestId, null).ConfigureAwait(false);
                    return;
                }

                if (live == null && row?.Open != true)
                {
                    var ownerId = ResolveHistoryOwnerId(saved, partner, row?.Slot, current, currentPartnerRow, sourceId);
                    var owner = ownerId == null ? null : (ownerId == sourceId ? current : Find(root, ownerId));
                    if (owner != null)
                    {
                        // An Antigravity conversation has no omp engine to switch: its tab gets a new one.
                        if (!owner.IsAcp && await owner.TryChangeIdleConversationAsync(requestId, args, id).ConfigureAwait(false))
                        {
                            lock (_gate) ClearUnseenCompletedLocked(id);
                            if (ReferenceEquals(owner, current))
                            {
                                PublishTabs();
                                await ActiveSession.PublishManagedHistoryAsync(root, requestId, null).ConfigureAwait(false);
                                return;
                            }
                            if (owner.ConversationId != id || (path != null && !string.Equals(owner.ConversationFile, path, StringComparison.OrdinalIgnoreCase)))
                                throw new InvalidOperationException(PompLanguage.Pick("요청한 대화를 복원하지 못했어요.", "The requested conversation was not restored."));
                            await ActivateAsync(root, id, partner, requestId, existing: owner, slot: owner.ConversationSlot, openTab: true).ConfigureAwait(false);
                            await ActiveSession.PublishManagedHistoryAsync(root, requestId, null).ConfigureAwait(false);
                            return;
                        }
                        // Owner is busy: keep it running in hidden background and switch the agent's visible tab to the chosen conversation.
                        var ownerBusy = !owner.IsAcp || owner.IsConversationChangeBusy;
                        if (ownerBusy) EnsureBackgroundCapacity(root);
                        await ActivateAsync(root, id, partner, requestId,
                            slot: owner.ConversationSlot,
                            file: path,
                            replaceSlot: true,
                            closeSessionId: ownerBusy ? null : owner.ConversationId,
                            disposeReplaced: !ownerBusy && !ReferenceEquals(owner, current) ? owner : null,
                            demoteToBackground: ownerBusy ? owner : null,
                            demotePartner: ownerBusy ? partner : null).ConfigureAwait(false);
                        await ActiveSession.PublishManagedHistoryAsync(root, requestId, null).ConfigureAwait(false);
                        return;
                    }
                }
                await ActivateAsync(root, id, partner, requestId, existing: live, slot: row?.Open == true ? row.Slot : null, file: path, replaceSlot: row?.Open != true).ConfigureAwait(false);
            }
            catch (Exception ex) { error = ex.Message; Reply(UiMessageTypes.SessionNewResult, requestId, error); }
            await ActiveSession.PublishManagedHistoryAsync(root, requestId, error).ConfigureAwait(false);
        }

        private static string? ResolveHistoryOwnerId(ConversationTabStore.Snapshot saved, ConversationPartnerPayload partner,
            string? rowSlot, PompSession current, ConversationPartnerPayload currentPartner, string? sourceId)
        {
            if (SamePartner(currentPartner, partner) && (current.ConversationSlot == null || current.ConversationSlot == rowSlot))
                return sourceId;
            if (rowSlot != null)
            {
                var sameSlot = saved.Conversations.FirstOrDefault(e => e.Open && e.Slot == rowSlot && SamePartner(e.Partner, partner))?.SessionId;
                if (sameSlot != null) return sameSlot;
            }
            return saved.Conversations.FirstOrDefault(e => e.Open && e.Slot == null && SamePartner(e.Partner, partner))?.SessionId;
        }

        private async Task ActivateHiddenBackgroundAsync(string root, PompSession live, ConversationPartnerPayload livePartner,
            PompSession current, ConversationPartnerPayload currentPartner, string? requestId)
        {
            var id = live.ConversationId ?? live.JournalOwner.Id;
            if (SamePartner(currentPartner, livePartner))
            {
                var replaceIdle = !current.IsConversationChangeBusy;
                await ActivateAsync(root, id, livePartner, requestId,
                    existing: live,
                    slot: current.ConversationSlot,
                    replaceSlot: true,
                    closeSessionId: replaceIdle ? current.ConversationId : null,
                    demoteToBackground: replaceIdle ? null : current,
                    demotePartner: replaceIdle ? null : currentPartner).ConfigureAwait(false);
                return;
            }
            var partnerOpenId = _tabs.OpenSession(root, livePartner);
            var partnerOpen = partnerOpenId == null ? null : Find(root, partnerOpenId);
            if (partnerOpen != null && !ReferenceEquals(partnerOpen, live))
            {
                if (partnerOpen.IsConversationChangeBusy)
                {
                    await ActivateAsync(root, id, livePartner, requestId,
                        existing: live,
                        slot: null,
                        replaceSlot: true,
                        demoteToBackground: partnerOpen,
                        demotePartner: livePartner).ConfigureAwait(false);
                }
                else
                {
                    await ActivateAsync(root, id, livePartner, requestId,
                        existing: live,
                        slot: null,
                        replaceSlot: true,
                        closeSessionId: partnerOpen.ConversationId,
                        disposeReplaced: partnerOpen).ConfigureAwait(false);
                }
                return;
            }
            await ActivateAsync(root, id, livePartner, requestId, existing: live, slot: null, replaceSlot: true).ConfigureAwait(false);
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

        private static string NormalizeDefaultAgent(string? raw)
        {
            var configured = raw?.Trim();
            return string.IsNullOrEmpty(configured) || string.Equals(configured, "main", StringComparison.OrdinalIgnoreCase)
                ? "pomp" : configured!;
        }

        private sealed class WorkspacePartners
        {
            private readonly AgentRoster roster;
            private readonly IReadOnlyList<AgentRole> roles;
            private IReadOnlyList<AgentTeam>? teams;
            private IReadOnlyList<AgentTeam> Teams => teams ??= roster.ListTeams(roles);

            public WorkspacePartners(string root, PompSessionOptions options)
            {
                roster = new AgentRoster(root, options.UserHome, options.UserTeamsDirectory);
                roles = roster.ListRoles();
            }

            public bool Available(ConversationPartnerPayload partner) => partner.Kind == "agent"
                ? roles.Any(r => r.Name == partner.Id && !r.Shadowed && string.IsNullOrEmpty(r.Error))
                : partner.Kind == "team" && Teams.Any(t => t.Id == partner.Id && !t.Shadowed && string.IsNullOrEmpty(t.Error));

            public ConversationPartnerPayload? Initial(string configured)
            {
                var teamOnly = configured.StartsWith("team:", StringComparison.OrdinalIgnoreCase);
                var key = teamOnly ? configured.Substring(5).Trim() : configured;
                bool Matches(string? value) => string.Equals(value, key, StringComparison.OrdinalIgnoreCase);
                var usable = roles.Where(r => !r.Shadowed && string.IsNullOrEmpty(r.Error));
                var role = teamOnly ? null : usable.FirstOrDefault(r => Matches(r.Name)) ?? usable.FirstOrDefault(r => Matches(r.Title));
                if (role == null)
                {
                    var team = Teams.FirstOrDefault(t => !t.Shadowed && string.IsNullOrEmpty(t.Error) && (Matches(t.Id) || Matches(t.Title)));
                    if (team != null) return new ConversationPartnerPayload { Kind = "team", Id = team.Id };
                    role = usable.FirstOrDefault();
                }
                return role == null ? null : new ConversationPartnerPayload { Kind = "agent", Id = role.Name };
            }
        }

        private string InitialAgent => NormalizeDefaultAgent((_settings as IDefaultAgentSettings)?.DefaultAgent);

        internal ConversationPartnerPayload? InitialPartner(string root) => new WorkspacePartners(root, _options).Initial(InitialAgent);

        private ConversationPartnerPayload RequireDefaultPartner(string root) => InitialPartner(root)
            ?? throw new InvalidOperationException(PompLanguage.Pick("먼저 에이전트를 등록해 주세요.", "Create an agent first."));

        private void OnSettingsChanged(object? sender, EventArgs e)
        {
            ScheduleBackgroundSweep();
            var next = NormalizeDefaultAgent((_settings as IDefaultAgentSettings)?.DefaultAgent);
            string root;
            lock (_gate)
            {
                if (_disposed || string.Equals(_lastDefaultAgent, next, StringComparison.OrdinalIgnoreCase)) return;
                _lastDefaultAgent = next;
                root = _root;
            }
            if (root.Length == 0) return;
            _tabCommands.Enqueue(async () =>
            {
                try
                {
                var partner = RequireDefaultPartner(root);
                var current = ActiveSession;
                var currentPartner = _tabs.Get(root, current.ConversationId);
                if (currentPartner.Kind == partner.Kind && string.Equals(currentPartner.Id, partner.Id, StringComparison.Ordinal) && current.ConversationSlot == null) return;
                    var id = _tabs.OpenSession(root, partner) ?? MostRecent(root, partner);
                    await ActivateAsync(root, id, partner, null).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Warn("Switching to the configured default agent failed: " + ex.Message);
                }
            }).Forget(_logger, "apply default agent setting");
        }

        private void InitializeWorkspaceConversation(PompSession child, string root)
        {
            var partners = new WorkspacePartners(root, _options);
            var initial = partners.Initial(InitialAgent);
            var tabs = _tabs.PrepareWorkspace(root, initial, partners.Available);
            var selected = tabs.Conversations.FirstOrDefault(e => e.Open && e.SessionId == tabs.Selected)
                ?? tabs.Conversations.FirstOrDefault(e => e.Open);
            if (selected != null)
                child.InitializeConversation(root, selected.SessionId, null, selected.Partner, selected.Slot);
            else
                child.InitializeConversation(root, initial == null ? null : MostRecent(root, initial), null, initial);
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
            if (initialized != null)
            {
                HandOrigin(initialized, root);
                OnRemoteWorkspaceChanged(root);
            }
            StartAutomationTimer();
            _remote.Start();
            await ActiveSession.EnsureStartedAsync(token).ConfigureAwait(false);
        }

        public async Task RestartAsync(CancellationToken token)
        {
            DisposeIdleBackgroundSessions();
            PompSession[] sessions;
            lock (_gate) { if (_disposed) throw new ObjectDisposedException(nameof(PompConversationHost)); sessions = _channels.Keys.ToArray(); }
            _options.KnowledgeUpdates.ClearDeferred();
            // Settings affect all engines, not just the selected conversation. Every restart restores its own session.
            foreach (var session in sessions) await session.RestartAsync(token).ConfigureAwait(false);
            PublishTabs();
        }

        private async Task HandleTabAsync(JObject args)
        {
            var requestId = (string?)args["requestId"] ?? "";
            var action = (string?)args["action"];
            var expectSwitch = action is "open" or "activate" || (action == "close" && (bool?)args["switching"] == true);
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
                    if (id != null && id == current.ConversationId) throw new InvalidOperationException(PompLanguage.Pick("이미 열려 있는 탭이에요.", "That tab is already open."));
                    var model = current.AcpModelId;
                    var acp = id == null && model != null && PompSession.InheritAcp(root, _options, partner);
                    await ActivateAsync(root, id, partner, requestId, acp: acp, modelId: acp ? model : null).ConfigureAwait(false);
                }
                else if (action == "activate")
                {
                    var id = (string?)args["sessionId"];
                    var live = id == null ? null : Find(root, id);
                    if (live != null && live.ConversationId == id && !ReferenceEquals(live, current))
                    {
                        if (live.IsHiddenBackground)
                        {
                            var livePartner = BackgroundPartner(live);
                            var currentPartner = _tabs.Get(root, current.ConversationId);
                            if (currentPartner.Kind == "main") currentPartner = RequireDefaultPartner(root);
                            await ActivateHiddenBackgroundAsync(root, live, livePartner, current, currentPartner, requestId).ConfigureAwait(false);
                            return;
                        }
                        await ActivateAsync(root, id, null, requestId, existing: live, openTab: true, requireOpenRow: true).ConfigureAwait(false);
                        return;
                    }
                    var savedTabs = _tabs.Read(root);
                    var entry = savedTabs.Conversations.FirstOrDefault(e => e.Open && e.SessionId == id);
                    if (entry != null)
                    {
                        if (id == current.ConversationId) throw new InvalidOperationException(PompLanguage.Pick("이미 열려 있는 탭이에요.", "That tab is already open."));
                        await ActivateAsync(root, id, entry.Partner, requestId, slot: entry.Slot, openTab: true).ConfigureAwait(false);
                        return;
                    }
                    // Fallback when a hidden background session was auto-reaped right before activation (or clicked as an unseen-completed entry).
                    var unseen = id == null ? null : GetUnseenCompleted(root, id);
                    var archived = id == null ? null : savedTabs.Conversations.FirstOrDefault(e => e.SessionId == id);
                    var fallbackPartner = unseen?.Partner ?? archived?.Partner;
                    if (id == null || fallbackPartner == null)
                        throw new InvalidOperationException(PompLanguage.Pick("탭을 찾을 수 없어요.", "The tab was not found."));
                    if (id == current.ConversationId)
                    {
                        lock (_gate) ClearUnseenCompletedLocked(id);
                        Reply(UiMessageTypes.SessionNewResult, requestId, null);
                        PublishTabs();
                        return;
                    }
                    var currentPartnerFallback = _tabs.Get(root, current.ConversationId);
                    if (currentPartnerFallback.Kind == "main") currentPartnerFallback = RequireDefaultPartner(root);
                    var samePartnerFallback = SamePartner(currentPartnerFallback, fallbackPartner);
                    var ownerFallback = samePartnerFallback ? current : (_tabs.OpenSession(root, fallbackPartner) is string openId ? Find(root, openId) : null);
                    var busyOwner = ownerFallback != null && ownerFallback.IsConversationChangeBusy;
                    if (busyOwner) EnsureBackgroundCapacity(root);
                    await ActivateAsync(root, id, fallbackPartner, requestId,
                        slot: ownerFallback?.ConversationSlot,
                        replaceSlot: true,
                        closeSessionId: !busyOwner ? ownerFallback?.ConversationId : null,
                        disposeReplaced: !busyOwner && ownerFallback != null && !ReferenceEquals(ownerFallback, current) ? ownerFallback : null,
                        demoteToBackground: busyOwner ? ownerFallback : null,
                        demotePartner: busyOwner ? fallbackPartner : null).ConfigureAwait(false);
                }
                else if (action == "stop")
                {
                    var id = (string?)args["sessionId"];
                    if (string.IsNullOrEmpty(id)) throw new ArgumentException(PompLanguage.Pick("대화 정보가 올바르지 않아요.", "The conversation id is invalid."));
                    StopBackgroundSession(root, id!);
                    Reply(UiMessageTypes.ConversationTabReply, requestId, null);
                }
                else if (action == "close")
                {
                    var id = (string?)args["sessionId"];
                    var open = _tabs.Read(root).Conversations.Where(e => e.Open).ToList();
                    var index = open.FindIndex(e => e.SessionId == id);
                    if (id == null || index < 0) throw new InvalidOperationException(PompLanguage.Pick("탭을 찾을 수 없어요.", "The tab was not found."));
                    if (open.Count == 1) throw new InvalidOperationException(PompLanguage.Pick("마지막 탭은 닫을 수 없어요.", "The last tab cannot be closed."));
                    var closingEntry = open[index];
                    var target = Find(root, id);
                    var closingPrimary = closingEntry.Slot == null && !open.Any(e => e.SessionId != id && e.Slot == null && SamePartner(e.Partner, closingEntry.Partner));
                    if (ReferenceEquals(target, current) || current.ConversationId == id)
                    {
                        var next = open[index > 0 ? index - 1 : 1];
                        await ActivateAsync(root, next.SessionId, next.Partner, expectSwitch ? requestId : null,
                            slot: next.Slot, openTab: true, closeSessionId: id).ConfigureAwait(false);
                        if (closingPrimary) ClosePartnerBackgroundSessions(root, closingEntry.Partner);
                        if (!expectSwitch) Reply(UiMessageTypes.ConversationTabReply, requestId, null);
                    }
                    else
                    {
                        var detached = target != null && DetachChild(target);
                        _tabs.Close(root, id);
                        if (closingPrimary) ClosePartnerBackgroundSessions(root, closingEntry.Partner);
                        PublishTabs();
                        Reply(UiMessageTypes.ConversationTabReply, requestId, null);
                        if (detached) target!.Dispose();
                    }
                }
                else if (action == "reorder")
                {
                    var id = (string?)args["sessionId"];
                    var targetId = (string?)args["targetSessionId"];
                    var after = (bool?)args["after"] == true;
                    if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(targetId))
                        throw new ArgumentException(PompLanguage.Pick("탭 정보가 올바르지 않아요.", "The tab target is invalid."));
                    if (_tabs.Reorder(root, id!, targetId!, after)) PublishTabs(reuseTitles: true);
                    Reply(UiMessageTypes.ConversationTabReply, requestId, null);
                }
                else throw new ArgumentException(PompLanguage.Pick("알 수 없는 탭 명령이에요.", "Unknown tab command."));
            }
            catch (Exception ex)
            {
                if (expectSwitch) Reply(UiMessageTypes.SessionNewResult, requestId, ex.Message);
                else Reply(UiMessageTypes.ConversationTabReply, requestId, ex.Message);
            }
        }

        private string? MostRecent(string root, ConversationPartnerPayload partner)
        {
            // A role can be reassigned from an omp provider. Never return its old omp journal as an ACP session.
            if (partner.Kind == "agent" && PompSession.UsesAcpRole(root, _options, partner.Id))
                return _tabs.Read(root).Conversations.LastOrDefault(e => e.Slot == null && e.Partner.Kind == "agent" &&
                    e.Partner.Id == partner.Id && PompSession.IsAcpId(e.SessionId))?.SessionId;
            var entries = new RecentSessionStore(_environment.DataDirectory, root).List(null, null, null)["entries"] as JArray;
            var candidates = new HashSet<string>(_tabs.Read(root).Conversations.Where(e => e.Slot == null &&
                e.Partner.Kind == partner.Kind && e.Partner.Id == partner.Id).Select(e => e.SessionId), StringComparer.Ordinal);
            return entries?.OfType<JObject>().Select(entry => (string?)entry["sessionId"]).FirstOrDefault(id => id != null && candidates.Contains(id));
        }

        private PompSession? Find(string root, string id)
        {
            lock (_gate) return _channels.Keys.FirstOrDefault(session =>
            {
                var owner = session.JournalOwner;
                return owner.Id == id && SameRoot(owner.Root, root);
            });
        }

        private void PageCaughtUp(IUiChannel page) { lock (_gate) if (ReferenceEquals(_pageBehind, page)) _pageBehind = null; }

        /// <param name="closeSessionId">The conversation whose tab ends with this switch: the selected one, or <paramref name="disposeReplaced"/>.
        /// With <paramref name="replaceSlot"/> it was idle when the switch began; if it works by the time the new engine runs, it goes on in the background.</param>
        /// <param name="closeOnlyIdle">Keep that conversation's tab instead when it works by then.</param>
        private async Task ActivateAsync(string root, string? id, ConversationPartnerPayload? partner, string? requestId,
            PompSession? existing = null, string? slot = null, string? file = null,
            bool openTab = false, bool requireOpenRow = false, string? closeSessionId = null,
            bool replaceSlot = false, PompSession? demoteToBackground = null, ConversationPartnerPayload? demotePartner = null,
            PompSession? disposeReplaced = null,
            bool acp = false, string? modelId = null, bool closeOnlyIdle = false)
        {
            CancellationToken epoch;
            lock (_gate) { if (_disposed) throw new ObjectDisposedException(nameof(PompConversationHost)); epoch = _workspaceEpoch.Token; }
            var (destination, created) = await OpenChildAsync(root, id, partner, existing, epoch, slot, file,
                acp: acp, modelId: modelId).ConfigureAwait(false);
            if (epoch.IsCancellationRequested)
            {
                if (created) RemoveChild(destination);
                epoch.ThrowIfCancellationRequested();
            }
            PompSession previous; PompSession? closing; IUiChannel? page; Channel oldProxy, newProxy;
            ConversationTabStore.Snapshot selectedTabs; long selectedPublication;
            var demotedIdleAtZeroTimeout = false;
            try
            {
                if ((partner != null || slot != null || replaceSlot) && destination.ConversationId is string destinationId && (!openTab || created || id != destinationId || replaceSlot))
                    _tabs.Observe(root, destinationId, created || replaceSlot ? partner : null, slot, replaceSlot: replaceSlot);
                lock (_gate)
                {
                    if (_disposed) throw new ObjectDisposedException(nameof(PompConversationHost));
                    epoch.ThrowIfCancellationRequested();
                    var selectedId = destination.ConversationId;
                    if (requireOpenRow && selectedId != id)
                        throw new InvalidOperationException(PompLanguage.Pick("요청한 대화를 복원하지 못했어요.", "The requested conversation was not restored."));
                    previous = _active;
                    closing = disposeReplaced ?? (closeSessionId != null ? previous : null);
                    if (ReferenceEquals(closing, destination) || ReferenceEquals(closing, demoteToBackground)) closing = null;
                    // Starting the new engine took a while: a message, a queued one or an event rule can have started work meanwhile.
                    if (closing != null && (replaceSlot || closeOnlyIdle) && _channels.ContainsKey(closing) && IsSessionActiveForBackground(closing))
                    {
                        // One over the background limit is better than ending work the user has just started.
                        if (replaceSlot) { demoteToBackground = closing; demotePartner = partner; }
                        else closeSessionId = null;
                        closing = null;
                    }
                    selectedTabs = _tabs.Select(root, selectedId, requireOpenRow, closeSessionId: closeSessionId);
                    selectedPublication = _tabsPublication;
                    page = _page; oldProxy = _channels[previous]; newProxy = _channels[destination];
                    if (destination.IsHiddenBackground) PromoteFromBackgroundLocked(destination, slot);
                    if (demoteToBackground != null && !ReferenceEquals(demoteToBackground, destination) && _channels.ContainsKey(demoteToBackground))
                    {
                        DemoteToBackgroundLocked(demoteToBackground, root, demotePartner ?? demoteToBackground.ConversationPartner);
                        if (BackgroundPolicy.IdleTimeoutSeconds == 0 && !IsSessionActiveForBackground(demoteToBackground))
                            demotedIdleAtZeroTimeout = true;
                    }
                    ClearUnseenCompletedLocked(selectedId);
                    if (page != null)
                    {
                        newProxy.DeferReady();
                        destination.AttachUi(newProxy);
                        if (!ReferenceEquals(previous, destination)) _pageBehind = page;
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
            var detached = closing != null && DetachChild(closing);
            if (page != null)
            {
                if (!ReferenceEquals(previous, closing) && !ReferenceEquals(previous, destination)) previous.DetachUi(oldProxy);
                try
                {
                    await page.PostAsync(new UiMessage(UiMessageTypes.SessionNewResult, new SessionNewResultPayload
                    {
                        RequestId = requestId, Status = "completed", ReplaySessionId = !created && page.IsReady ? destination.ConversationId : null,
                    })).ConfigureAwait(false);
                    PageCaughtUp(page);
                    // Bind the destination's draft before any queued editor prefill or prompt is replayed.
                    PublishTabs(reuseTitles: !created, manifest: selectedTabs, manifestPublication: selectedPublication);
                }
                catch (Exception ex) { _logger.Warn("Could not announce the active conversation: " + ex.Message); }
                finally { PageCaughtUp(page); newProxy.AllowReady(resumeTab: !created); }
            }
            else if (closing != null || demoteToBackground != null)
            {
                PublishTabs();
            }
            if (detached) closing!.Dispose();
            // The tab left behind may still run with accounts or model servers from before a change.
            if (!ReferenceEquals(previous, closing)) previous.RestartWhenIdleIfCredentialsStale();
            if (demotedIdleAtZeroTimeout) ScheduleBackgroundSweep();
        }

        /// <summary>
        /// The live conversation <paramref name="id"/> (or <paramref name="existing"/>), else a new child started for it and, with
        /// <paramref name="partner"/>, for that agent or team. The child is not selected and gets no page: a conversation can work in the
        /// background. With <paramref name="startLater"/> the caller starts the engine after selecting it.
        /// </summary>
        /// <param name="unattended">An automation run's new tab: its engine starts without Q&amp;A (<see cref="PompSession.PrepareUnattended"/>).</param>
        private async Task<(PompSession Session, bool Created)> OpenChildAsync(string root, string? id, ConversationPartnerPayload? partner,
            PompSession? existing, CancellationToken epoch, string? slot = null, string? file = null, bool unattended = false,
            bool acp = false, string? modelId = null, bool allowAcp = true, bool explicitModel = false, bool background = false)
        {
            var destination = existing ?? (id == null ? null : Find(root, id));
            epoch.ThrowIfCancellationRequested();
            if (destination != null)
            {
                if (!allowAcp && destination.IsAcp) throw new InvalidOperationException(PompSession.AcpLocalOnly);
                if (id != null && destination.ConversationId != id)
                {
                    await destination.EnsureStartedAsync(epoch).ConfigureAwait(false);
                    await destination.WaitForConversationAsync(epoch).ConfigureAwait(false);
                    if (destination.ConversationId != id) throw new InvalidOperationException(PompLanguage.Pick("요청한 대화를 복원하지 못했어요.", "The requested conversation was not restored."));
                }
                return (destination, false);
            }
            if (!PompSession.IsAcpId(id))
            {
                file ??= id == null ? null : new RecentSessionStore(_environment.DataDirectory, root).FindConversationFile(id);
                if (file == null) id = null; // An empty omp conversation has no journal.
            }
            lock (_gate) destination = CreateChild();
            // Before it starts: the conversation it reports must not take its partner's tab.
            if (background) destination.SetHiddenBackground(true);
            try
            {
                destination.InitializeConversation(root, id, file, partner, slot, acp, modelId, explicitModel);
                if (!allowAcp && destination.IsAcp) throw new InvalidOperationException(PompSession.AcpLocalOnly);
                if (unattended) destination.PrepareUnattended();
                HandOrigin(destination, root);
                await destination.EnsureStartedAsync(epoch).ConfigureAwait(false);
                await destination.WaitForConversationAsync(epoch).ConfigureAwait(false);
                epoch.ThrowIfCancellationRequested();
                if (!SameRoot(root, destination.ConversationRoot)) throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 바뀌었어요.", "Workspace changed."));
                if (id != null && destination.ConversationId != id) throw new InvalidOperationException(PompLanguage.Pick("요청한 대화를 복원하지 못했어요.", "The requested conversation was not restored."));
            }
            catch { RemoveChild(destination); throw; }
            return (destination, true);
        }

        private bool DetachChild(PompSession child)
        {
            Channel? proxy;
            lock (_gate)
            {
                if (!_channels.TryGetValue(child, out proxy)) return false;
                _channels.Remove(child);
                if (_background.Remove(child))
                {
                    child.SetHiddenBackground(false);
                    StopBackgroundTimerIfEmptyLocked();
                }
            }
            child.DetachUi(proxy);
            child.ConversationStateChanged -= OnConversationStateChanged;
            child.AgentRosterChanged -= OnAgentRosterChanged;
            child.KnowledgeStoreMutated -= OnKnowledgeStoreMutated;
            child.RelayChanged -= OnRelayChanged;
            StopRelaysTo(child);
            return true;
        }

        private void RemoveChild(PompSession child)
        {
            if (DetachChild(child)) child.Dispose();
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
            // ConversationObserved publishes the next snapshot after binding the ID to its agent.
            if (state.SessionId != active.ConversationId) return;
            var live = sessions.Where(session => SameRoot(session.ConversationRoot, root)).ToArray();
            // Project each live engine once. A non-live persisted tab retains its role/title
            // (or session id) and explicitly does not advertise busy work or pending decisions.
            var rows = state.Tabs.ToDictionary(tab => tab.SessionId, StringComparer.Ordinal);
            foreach (var child in live)
            {
                var id = child.ConversationId;
                if (id == null) continue;
                if (rows.TryGetValue(id, out var row))
                {
                    row.IsRunning = child.ConversationRunning; row.Waiting = child.ConversationWaiting;
                    if (child.ConversationSlot != null && child.ConversationName is string name && !string.IsNullOrWhiteSpace(name)) row.Title = name;
                }
            }
            state.Plans = live.Select(session => session.ConversationPlan).OfType<ConversationPlanPayload>().ToList();
            state.BackgroundSessions = BuildBackgroundSessionPayloads(root, new HashSet<string>(rows.Keys, StringComparer.Ordinal));
            ApplyRemoteMarks(root, state.Tabs);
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
            DisposeBackgroundTimer();
            // The hub stops its adapters and releases its leases (sockets, processes, files); VS disposes the host on its UI thread, so
            // that runs beside the rest of the shutdown and is waited for only briefly (a lease left behind is taken over after 30 s).
            var hub = Task.Run(_remote.Dispose);
            StopAutomationRuns();
            _credentialEpoch.Advanced -= OnCredentialsAdvanced;
            _credentialEpoch.ModelListsChanged -= OnModelListsChanged;
            _credentialEpoch.LocalServersChanged -= OnLocalServersChanged;
            _settings.Changed -= OnSettingsChanged;
            try { _adapters.Solution.SolutionChanged -= OnSolutionChanged; }
            catch (Exception ex) { _logger.Warn("Could not unsubscribe from workspace changes: " + ex.Message); }
            _workspaceDebounce?.Dispose();
            _workspaceEpoch.Dispose();
            foreach (var child in children) child.StopForClose();
            foreach (var child in children) RemoveChild(child);
            try { if (!hub.Wait(RemoteHubDisposeWait)) _logger.Warn("The messenger connections were still closing when the window closed."); }
            catch (AggregateException ex) { _logger.Warn("Closing the messenger connections failed: " + ex.InnerException?.Message); }
        }

        /// <summary>How long closing the window waits for the remote channel hub to stop (its own Dispose takes about 2 s at most).</summary>
        private static readonly TimeSpan RemoteHubDisposeWait = TimeSpan.FromSeconds(2.5);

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
                MessageReceived?.Invoke(this, message);
            }
            public bool Asked(string request) => request.StartsWith(_requestPrefix, StringComparison.Ordinal);
            public void Answer(UiMessage message, string request) =>
                _session.AnswerRequest(WithRequestId(message, request.Substring(_requestPrefix.Length)));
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
