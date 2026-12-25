using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;

namespace Pomp.Features.RemoteChannels
{
    /// <summary>
    /// Connects this window's POMP to the user's messengers (docs/remote-channels.md): owns connector leases, runs adapters,
    /// authenticates and routes inbound messages into conversations, answers the common commands and renders replies.
    /// One per <see cref="IRemoteChannelHost"/> (VS window).
    /// </summary>
    public sealed partial class RemoteChannelHub : IDisposable
    {
        internal static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(10);
        internal static readonly TimeSpan LeaseStaleAfter = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan TakeoverPollInterval = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

        private readonly IRemoteChannelHost _host;
        private readonly IPompLogger _logger;
        private readonly RemoteChannelRegistry _registry;
        private readonly Func<DateTimeOffset> _clock;
        private readonly string _folder;
        private readonly RemoteChannelStore _store;
        private readonly RemoteChannelActivity _activity;
        private readonly string _windowId = Guid.NewGuid().ToString("N");
        private readonly int _pid;
        private readonly object _gate = new object();
        private readonly object _usageGate = new object();
        private readonly object _marksGate = new object();
        private readonly Dictionary<string, Runtime> _runtimes = new Dictionary<string, Runtime>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _pairingCodes = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly SemaphoreSlim _cycleGate = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _commandGate = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _life = new CancellationTokenSource();
        private readonly ConcurrentDictionary<string, DeliveryTrack> _tracks = new ConcurrentDictionary<string, DeliveryTrack>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, PendingPrompt> _prompts = new ConcurrentDictionary<string, PendingPrompt>(StringComparer.Ordinal);
        private List<RemoteConnector>? _connectors;
        private Timer? _timer;
        private bool _started;
        private bool _disposed;
        private readonly RemoteSerialQueue _publishQueue;
        private int _publishPending;
        private string? _markedRoot;
        private bool _timerCycles;
        private long _storeStamp;
        private FileSystemWatcher? _folderWatcher;
        private FileSystemWatcher? _storeWatcher;
        private int _cyclePending;

        public RemoteChannelHub(IRemoteChannelHost host, string dataDirectory, IPompLogger logger, RemoteChannelRegistry? registry = null, Func<DateTimeOffset>? clock = null)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _logger = logger ?? NullPompLogger.Instance;
            _registry = registry ?? new RemoteChannelRegistry();
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _folder = Path.Combine(dataDirectory, "remote-channels");
            _store = new RemoteChannelStore(_folder, _logger);
            _activity = new RemoteChannelActivity(_folder, _logger);
            _publishQueue = new RemoteSerialQueue(_logger);
            using (var process = Process.GetCurrentProcess()) _pid = process.Id;
            _host.DeliveryChanged += OnDeliveryChanged;
            _host.WorkspaceChanged += OnWorkspaceChanged;
        }

        /// <summary>Starts taking the leases of enabled connectors and running their adapters; idempotent. Returns at once.</summary>
        public void Start()
        {
            lock (_gate)
            {
                if (_started || _disposed) return;
                _started = true;
            }
            if (!Directory.Exists(_folder))
            {
                // Nothing configured: no timer, no files; only notice when another window creates the folder.
                StartFolderWatcher();
                return;
            }
            _ = Task.Run(StartupAsync);
        }

        /// <summary>Tests: how long connectors.json's lock is waited for.</summary>
        internal TimeSpan StoreLockTimeout
        {
            get => _store.LockTimeout;
            set => _store.LockTimeout = value;
        }

        /// <summary>Tests: how many times the one-shot timer was armed.</summary>
        internal int TimerArms { get; private set; }

        /// <summary>How often a window without enabled connectors checks connectors.json for changes made in another window.</summary>
        internal TimeSpan WatchInterval { get; set; } = TimeSpan.FromSeconds(15);

        /// <summary>The page's remote/command; answered with remote/state carrying its requestId. Returns at once.</summary>
        public void HandleCommand(JObject payload)
        {
            if (payload == null || _disposed) return;
            var requestId = payload["requestId"]?.Type == JTokenType.String ? (string?)payload["requestId"] : payload["requestId"]?.ToString();
            var action = payload["action"]?.Type == JTokenType.String ? (string?)payload["action"] : null;
            _ = Task.Run(async () =>
            {
                CommandResult result;
                TestPlan? test = null;
                await _commandGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    result = action == "test"
                        ? PrepareTest(RemoteJson.Str(payload, "id"), out test) ?? CommandResult.Ok()
                        : await ExecuteAsync(action ?? "", payload).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Warn("Remote channels: " + (action ?? "?") + " failed (" + ex.GetType().Name + ").");
                    result = CommandResult.Fail(RemoteChannelTexts.CommandFailed);
                }
                finally
                {
                    _commandGate.Release();
                }
                if (test != null)
                {
                    // The network part runs without the gate: a slow test never holds up the Remote tab's other commands.
                    try
                    {
                        result = await RunTestAsync(test).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.Warn("Remote channels: test failed (" + ex.GetType().Name + ").");
                        result = CommandResult.Fail(RemoteChannelTexts.CommandFailed);
                    }
                }
                Publish(requestId, result);
            });
        }

        /// <summary>Posts remote/state to the page (on ui/ready, and by the hub itself whenever it changed).</summary>
        public void PublishState(string? requestId = null) => Publish(requestId, requestId == null ? null : CommandResult.Ok());

        /// <summary>Stops every adapter and releases the leases.</summary>
        public void Dispose()
        {
            List<Runtime> runtimes;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _timer?.Dispose();
                _timer = null;
                _folderWatcher?.Dispose();
                _folderWatcher = null;
                _storeWatcher?.Dispose();
                _storeWatcher = null;
                runtimes = _runtimes.Values.ToList();
            }
            _host.DeliveryChanged -= OnDeliveryChanged;
            _host.WorkspaceChanged -= OnWorkspaceChanged;
            _life.Cancel();
            foreach (var track in _tracks.Values) track.Drop();
            var stops = runtimes.Select(rt => StopAdapterAsync(rt)).ToArray();
            try
            {
                Task.WaitAll(stops, StopTimeout + TimeSpan.FromMilliseconds(500));
            }
            catch (AggregateException)
            {
                // Adapters' own failures while stopping: nothing left to do.
            }
            foreach (var rt in runtimes)
            {
                if (rt.Leased) ReleaseLease(rt);
            }
        }

        /// <summary>Tests: one lease/adapter pass as the heartbeat timer runs it.</summary>
        internal Task RunCycleAsync() => CycleAsync();

        /// <summary>Tests: a timer or an adapter is alive.</summary>
        internal bool HasBackgroundWork
        {
            get
            {
                lock (_gate) return _timer != null || _runtimes.Values.Any(rt => rt.Active || rt.Adapter != null);
            }
        }

        private async Task StartupAsync()
        {
            try
            {
                CleanInbox();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _logger.Debug("Remote channels: inbox not cleaned (" + ex.GetType().Name + ").");
            }
            await CycleAsync().ConfigureAwait(false);
        }

        private void RequestCycle()
        {
            lock (_gate)
            {
                if (!_started || _disposed) return;
            }
            if (Interlocked.Exchange(ref _cyclePending, 1) == 1) return; // One queued pass serves every request made before it starts.
            _ = Task.Run(CycleAsync);
        }

        private void OnWorkspaceChanged(object? sender, EventArgs e)
        {
            lock (_gate)
            {
                // A fatal start failure is retried after a workspace change: the next pass sees a changed fingerprint and restarts.
                foreach (var rt in _runtimes.Values)
                    if (rt.Fatal) rt.AdapterFingerprint = null;
            }
            RequestCycle();
        }

        // Leases and adapters

        private enum LeaseDecision { None, Own, HandOver, Elsewhere, Reserved }

        private async Task CycleAsync()
        {
            await _cycleGate.WaitAsync().ConfigureAwait(false);
            Interlocked.Exchange(ref _cyclePending, 0);
            try
            {
                if (_disposed) return;
                var stamp = StoreStamp();
                var loaded = _store.Load();
                Interlocked.Exchange(ref _storeStamp, loaded == null ? 0 : stamp); // A failed load is retried on the next watch tick.
                List<RemoteConnector> connectors;
                lock (_gate)
                {
                    if (loaded != null) _connectors = loaded;
                    connectors = _connectors ?? new List<RemoteConnector>();
                }
                var root = _host.WorkspaceRoot;
                foreach (var connector in connectors)
                {
                    try
                    {
                        await ReconcileAsync(connector, root).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!(ex is OutOfMemoryException))
                    {
                        _logger.Warn("Remote channels: " + connector.Id + " lease pass failed (" + ex.GetType().Name + ").");
                    }
                }
                List<Runtime> removed;
                lock (_gate)
                {
                    removed = _runtimes.Values.Where(rt => !connectors.Any(c => c.Id == rt.Id)).ToList();
                    foreach (var rt in removed)
                    {
                        _runtimes.Remove(rt.Id);
                        rt.Removed = true;
                    }
                }
                foreach (var rt in removed)
                {
                    await StopAdapterAsync(rt).ConfigureAwait(false);
                    if (rt.Leased) ReleaseLease(rt);
                }
                if (root != null && !RemoteSessionMap.SameRoot(root, _markedRoot) && connectors.Count > 0) UpdateMarks();
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                _logger.Warn("Remote channels: lease pass failed (" + ex.GetType().Name + ").");
            }
            finally
            {
                // Always re-armed (one-shot timer): a pass that threw must not end the heartbeat for good.
                try
                {
                    bool needed, fast;
                    lock (_gate)
                    {
                        needed = (_connectors ?? new List<RemoteConnector>()).Any(c => c.Enabled);
                        fast = _runtimes.Values.Any(rt => rt.WantTakeover);
                    }
                    ArmTimer(needed, fast);
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    _logger.Warn("Remote channels: timer not armed (" + ex.GetType().Name + ").");
                }
                _cycleGate.Release();
            }
            if (_disposed)
            {
                List<Runtime> leased;
                lock (_gate) leased = _runtimes.Values.Where(rt => rt.Leased).ToList();
                foreach (var rt in leased) ReleaseLease(rt);
                return;
            }
            SchedulePublish();
        }

        /// <summary>
        /// Enabled connectors: a lease pass every 10 s (2 s while a takeover is pending). Otherwise, while the remote-channels folder
        /// exists, a cheap check of connectors.json's stamp; without the folder, no timer at all, only a watcher for its creation.
        /// </summary>
        private void ArmTimer(bool needed, bool fast)
        {
            var folderExists = Directory.Exists(_folder);
            lock (_gate)
            {
                if (_disposed) return;
                if (!needed && !fast && !folderExists)
                {
                    _timer?.Dispose();
                    _timer = null;
                }
                else
                {
                    _timer ??= new Timer(_ => OnTimer(), null, Timeout.Infinite, Timeout.Infinite);
                    _timerCycles = needed || fast;
                    _timer.Change(fast ? TakeoverPollInterval : needed ? HeartbeatInterval : WatchInterval, Timeout.InfiniteTimeSpan);
                    TimerArms++;
                }
            }
            if (folderExists)
            {
                StopFolderWatcher();
                StartStoreWatcher();
            }
            else
            {
                StartFolderWatcher();
            }
        }

        /// <summary>Changes another window makes to connectors.json start a pass at once (the stamp poll is the fallback).</summary>
        private void StartStoreWatcher()
        {
            lock (_gate)
            {
                if (_disposed || _storeWatcher != null) return;
                try
                {
                    var watcher = new FileSystemWatcher(_folder, Path.GetFileName(_store.FilePath))
                    {
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                        IncludeSubdirectories = false,
                    };
                    FileSystemEventHandler changed = (s, e) => RequestCycle();
                    watcher.Created += changed;
                    watcher.Changed += changed;
                    watcher.Deleted += changed;
                    watcher.Renamed += (s, e) => RequestCycle();
                    watcher.EnableRaisingEvents = true;
                    _storeWatcher = watcher;
                }
                catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is PlatformNotSupportedException || ex is UnauthorizedAccessException)
                {
                    _logger.Debug("Remote channels: connectors.json not watched (" + ex.GetType().Name + ").");
                    return;
                }
            }
            if (StoreStamp() != Interlocked.Read(ref _storeStamp)) RequestCycle(); // Written while the watcher was set up.
        }

        private void OnTimer()
        {
            bool cycles;
            lock (_gate)
            {
                if (_disposed) return;
                cycles = _timerCycles;
            }
            if (cycles || StoreStamp() != Interlocked.Read(ref _storeStamp))
            {
                RequestCycle();
                return;
            }
            lock (_gate)
            {
                if (!_disposed) _timer?.Change(WatchInterval, Timeout.InfiniteTimeSpan);
            }
        }

        /// <summary>connectors.json's last write time and size (0 when missing): a change made by another window changes it.</summary>
        private long StoreStamp()
        {
            try
            {
                var file = new FileInfo(_store.FilePath);
                return file.Exists ? file.LastWriteTimeUtc.Ticks ^ (file.Length << 1) ^ 1 : 0;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return 0;
            }
        }

        private void StartFolderWatcher()
        {
            var parent = Path.GetDirectoryName(_folder);
            lock (_gate)
            {
                if (_disposed || _folderWatcher != null || string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return;
                try
                {
                    var watcher = new FileSystemWatcher(parent!, Path.GetFileName(_folder)) { NotifyFilter = NotifyFilters.DirectoryName, IncludeSubdirectories = false };
                    watcher.Created += (s, e) => RequestCycle();
                    watcher.Renamed += (s, e) => RequestCycle();
                    watcher.EnableRaisingEvents = true;
                    _folderWatcher = watcher;
                }
                catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is PlatformNotSupportedException || ex is UnauthorizedAccessException)
                {
                    _logger.Debug("Remote channels: folder not watched (" + ex.GetType().Name + ").");
                    return;
                }
            }
            if (Directory.Exists(_folder)) RequestCycle(); // Created while the watcher was set up.
        }

        private void StopFolderWatcher()
        {
            FileSystemWatcher? watcher;
            lock (_gate)
            {
                watcher = _folderWatcher;
                _folderWatcher = null;
            }
            watcher?.Dispose();
        }

        /// <summary>The runtime is still the one registered for its connector (not deleted while a pass ran).</summary>
        private bool Registered(Runtime rt)
        {
            lock (_gate) return !rt.Removed && _runtimes.TryGetValue(rt.Id, out var current) && ReferenceEquals(current, rt);
        }

        private Runtime GetRuntime(RemoteConnector connector)
        {
            lock (_gate)
            {
                if (!_runtimes.TryGetValue(connector.Id, out var rt))
                {
                    rt = new Runtime(connector.Id, _logger);
                    _runtimes.Add(connector.Id, rt);
                }
                rt.Config = connector;
                return rt;
            }
        }

        private string LeasePath(string id) => Path.Combine(_folder, "leases", id + ".json");

        private async Task ReconcileAsync(RemoteConnector connector, string? root)
        {
            var rt = GetRuntime(connector);
            if (!connector.Enabled)
            {
                await StandDownAsync(rt).ConfigureAwait(false);
                lock (_gate)
                {
                    rt.WantTakeover = false;
                    SetLease(rt, "none", null, null, false);
                }
                SetState(rt, "off", null);
                return;
            }
            var factory = _registry.Find(connector.Type);
            if (factory == null)
            {
                await StandDownAsync(rt).ConfigureAwait(false);
                SetState(rt, "error", RemoteChannelTexts.UnknownType);
                return;
            }
            var waiting = WaitingReason(connector, factory.Info, root);
            if (waiting != null)
            {
                lock (_gate) rt.WantTakeover = false; // This window cannot run it: a pending takeover request is moot.
                await StandDownAsync(rt).ConfigureAwait(false);
                ShowLease(rt, RemoteLeaseFile.Read(LeasePath(connector.Id)));
                SetState(rt, "waiting", waiting);
                return;
            }

            var now = _clock();
            var decision = LeaseDecision.None;
            bool wantTakeover;
            lock (_gate) wantTakeover = rt.WantTakeover;
            var record = RemoteLeaseFile.Update(LeasePath(connector.Id), current => Decide(current, wantTakeover, now, out decision));
            switch (decision)
            {
                case LeaseDecision.Own:
                {
                    if (!Registered(rt))
                    {
                        ReleaseLease(rt);
                        return;
                    }
                    bool start, restart;
                    lock (_gate)
                    {
                        rt.Leased = true;
                        rt.WantTakeover = false;
                        SetLease(rt, "this", _host.WindowLabel, record?.Since, false);
                        start = !rt.Active;
                        restart = rt.Active && rt.AdapterFingerprint != connector.Fingerprint();
                    }
                    if (restart) await StopAdapterAsync(rt).ConfigureAwait(false);
                    if (start || restart) BeginStart(rt);
                    break;
                }
                case LeaseDecision.HandOver:
                    await StopAdapterAsync(rt).ConfigureAwait(false);
                    ReleaseLease(rt);
                    lock (_gate) SetLease(rt, "other", record?.TakeoverLabel, null, false);
                    SetState(rt, "elsewhere", null);
                    break;
                case LeaseDecision.Elsewhere:
                    await StandDownAsync(rt).ConfigureAwait(false);
                    ShowLease(rt, record);
                    SetState(rt, "elsewhere", null);
                    break;
                case LeaseDecision.Reserved:
                    await StandDownAsync(rt).ConfigureAwait(false);
                    lock (_gate) SetLease(rt, "none", record?.TakeoverLabel, null, false);
                    SetState(rt, "elsewhere", RemoteChannelTexts.ElsewhereFree);
                    break;
            }
        }

        private RemoteLeaseRecord? Decide(RemoteLeaseRecord? current, bool wantTakeover, DateTimeOffset now, out LeaseDecision decision)
        {
            bool Fresh(DateTimeOffset? at) => at.HasValue && now - at.Value <= LeaseStaleAfter;
            var label = _host.WindowLabel;
            if (current != null && current.Window == _windowId)
            {
                if (current.HasTakeover && current.TakeoverWindow != _windowId && Fresh(current.TakeoverAt))
                {
                    decision = LeaseDecision.HandOver;
                    return current;
                }
                decision = LeaseDecision.Own;
                var renewed = current.Clone();
                renewed.Heartbeat = now;
                renewed.Label = label;
                if (renewed.HasTakeover && !Fresh(renewed.TakeoverAt))
                {
                    renewed.TakeoverWindow = null;
                    renewed.TakeoverLabel = null;
                    renewed.TakeoverAt = null;
                }
                return renewed;
            }
            if (current != null && current.HasOwner && Fresh(current.Heartbeat))
            {
                decision = LeaseDecision.Elsewhere;
                if (!wantTakeover) return current;
                var request = current.Clone();
                request.TakeoverWindow = _windowId;
                request.TakeoverLabel = label;
                request.TakeoverAt = now;
                return request;
            }
            if (current != null && current.HasTakeover && current.TakeoverWindow != _windowId && Fresh(current.TakeoverAt))
            {
                decision = LeaseDecision.Reserved;
                return current;
            }
            if (_disposed)
            {
                decision = LeaseDecision.None;
                return current;
            }
            decision = LeaseDecision.Own;
            return new RemoteLeaseRecord { Pid = _pid, Window = _windowId, Label = label, Since = now, Heartbeat = now };
        }

        private void ShowLease(Runtime rt, RemoteLeaseRecord? record)
        {
            var now = _clock();
            lock (_gate)
            {
                if (record != null && record.HasOwner && record.Window != _windowId && now - record.Heartbeat <= LeaseStaleAfter)
                    SetLease(rt, "other", record.Label, record.Since, record.TakeoverWindow == _windowId);
                else
                    SetLease(rt, "none", null, null, false);
            }
        }

        private void SetLease(Runtime rt, string owner, string? label, DateTimeOffset? since, bool takeoverPending)
        {
            rt.LeaseOwner = owner;
            rt.LeaseLabel = label;
            rt.LeaseSince = since;
            rt.TakeoverPending = takeoverPending;
        }

        /// <summary>Stops the adapter and lets go of the lease when this window had it.</summary>
        private async Task StandDownAsync(Runtime rt)
        {
            bool leased;
            lock (_gate) leased = rt.Leased || rt.Active || rt.Adapter != null;
            if (!leased) return;
            await StopAdapterAsync(rt).ConfigureAwait(false);
            ReleaseLease(rt);
        }

        private void ReleaseLease(Runtime rt)
        {
            lock (_gate) rt.Leased = false;
            try
            {
                var path = LeasePath(rt.Id);
                if (!File.Exists(path)) return;
                RemoteLeaseFile.Update(path, current =>
                {
                    if (current == null || current.Window != _windowId) return current;
                    if (!current.HasTakeover) return null;
                    var released = current.Clone();
                    released.Window = "";
                    released.Pid = 0;
                    return released;
                });
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _logger.Debug("Remote channels: lease of " + rt.Id + " not released (" + ex.GetType().Name + ").");
            }
        }

        private string? WaitingReason(RemoteConnector connector, ChannelTypeInfo type, string? root)
        {
            if (string.IsNullOrEmpty(root)) return RemoteChannelTexts.WaitingNoWorkspace;
            if (!string.IsNullOrEmpty(connector.Workspace) && !RemoteSessionMap.SameRoot(connector.Workspace, root))
                return RemoteChannelTexts.WaitingPinned(connector.Workspace!);
            foreach (var field in type.Fields)
            {
                if (field.Required && field.IsSecret && !connector.Secrets.ContainsKey(field.Key))
                    return RemoteChannelTexts.WaitingSecret(Label(field));
            }
            return null;
        }

        private void BeginStart(Runtime rt)
        {
            RemoteConnector config;
            int generation;
            CancellationTokenSource cts;
            lock (_gate)
            {
                if (_disposed || rt.Active || !rt.Leased || rt.Removed) return;
                rt.Active = true;
                generation = ++rt.Generation;
                cts = new CancellationTokenSource();
                rt.Cts = cts;
                config = rt.Config;
                var fingerprint = config.Fingerprint();
                if (rt.Fatal || fingerprint != rt.AdapterFingerprint) rt.FailureReported = false; // A new attempt reports its own failure.
                rt.Fatal = false;
                rt.AdapterFingerprint = fingerprint;
                if (rt.FailureReported)
                {
                    rt.State = "reconnecting"; // A retry after a failure: keep its reason in view.
                }
                else
                {
                    rt.State = "connecting";
                    rt.Detail = null;
                }
            }
            SchedulePublish();
            _ = Task.Run(() => RunAdapterAsync(rt, config, generation, cts.Token));
        }

        private async Task RunAdapterAsync(Runtime rt, RemoteConnector config, int generation, CancellationToken cancellationToken)
        {
            var factory = _registry.Find(config.Type);
            if (factory == null) return;
            var secrets = new List<string>();
            var context = BuildContext(config, factory.Info, secrets);
            if (context == null)
            {
                lock (_gate)
                {
                    if (generation != rt.Generation) return;
                }
                SetState(rt, "error", RemoteChannelTexts.SecretUnreadable);
                return;
            }
            IRemoteChannelAdapter? adapter = null;
            try
            {
                Directory.CreateDirectory(context.StateDirectory);
                adapter = factory.Create(context);
                lock (_gate)
                {
                    if (generation != rt.Generation)
                    {
                        var stale = adapter;
                        adapter = null;
                        _ = StopQuietlyAsync(stale);
                        return;
                    }
                    rt.Adapter = adapter;
                    rt.Secrets = secrets;
                }
                await adapter.StartAsync(new Sink(this, rt, generation), cancellationToken).ConfigureAwait(false);
                bool connected;
                var becameConnected = false;
                lock (_gate)
                {
                    connected = generation == rt.Generation;
                    if (connected)
                    {
                        rt.Backoff.Reset();
                        var retried = rt.FailureReported;
                        rt.FailureReported = false;
                        if (rt.State == "connecting" || rt.State == "error" || (retried && rt.State == "reconnecting"))
                        {
                            rt.State = "connected";
                            rt.Detail = null;
                            becameConnected = true;
                        }
                    }
                }
                if (connected)
                {
                    // An adapter that reported Connected itself while starting already has its activity entry.
                    if (becameConnected) AddActivity(new RemoteActivityEntry { Connector = rt.Id, Kind = RemoteActivityKind.State, Text = RemoteChannelTexts.ActivityConnected(rt.Identity) });
                    SchedulePublish();
                }
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                // Stopped while starting.
            }
            catch (Exception ex)
            {
                var detail = Scrub(ex.Message, secrets);
                _logger.Warn("Remote channels: " + config.Id + " (" + config.Type + ") did not start: " + detail);
                var fatal = ex is RemoteChannelFatalException;
                TimeSpan delay;
                bool notify;
                lock (_gate)
                {
                    if (generation != rt.Generation) return;
                    rt.Adapter = null;
                    notify = !rt.FailureReported; // Once per failure streak, not on every retry.
                    rt.FailureReported = true;
                    rt.Fatal = fatal;
                    rt.State = "error";
                    rt.Detail = detail;
                    delay = rt.Backoff.Next();
                }
                SchedulePublish();
                if (notify)
                {
                    AddActivity(new RemoteActivityEntry { Connector = rt.Id, Level = "error", Kind = RemoteActivityKind.State, Text = detail });
                    try { _host.Notify("error", RemoteChannelTexts.NotifyFailed(config.Name, detail)); }
                    catch (Exception notifyError) { _logger.Debug("Remote channels: notify failed (" + notifyError.GetType().Name + ")."); }
                }
                if (adapter != null) await StopQuietlyAsync(adapter).ConfigureAwait(false);
                // Fatal (rejected token, …): retrying cannot help. Active stays set, so only a settings change, a disable/enable,
                // a new lease or a workspace change starts it again.
                if (fatal) return;
                try
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                lock (_gate)
                {
                    if (generation != rt.Generation || !rt.Leased) return;
                    rt.Active = false;
                }
                BeginStart(rt);
            }
        }

        private RemoteChannelContext? BuildContext(RemoteConnector config, ChannelTypeInfo type, List<string> secrets)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in type.Fields)
            {
                if (field.IsSecret)
                {
                    if (!config.Secrets.TryGetValue(field.Key, out var blob)) continue;
                    var plain = RemoteChannelStore.Unprotect(blob);
                    if (plain == null) return null;
                    values[field.Key] = plain;
                    AddSecretParts(secrets, plain);
                    continue;
                }
                if (config.Values.TryGetValue(field.Key, out var value) && !string.IsNullOrEmpty(value)) values[field.Key] = value;
                else if (field.Default != null) values[field.Key] = field.Default;
            }
            return new RemoteChannelContext
            {
                ConnectorId = config.Id,
                ConnectorName = config.Name,
                Values = values,
                StateDirectory = Path.Combine(_folder, "state", config.Id),
                Logger = _logger,
            };
        }

        private async Task StopAdapterAsync(Runtime rt)
        {
            IRemoteChannelAdapter? adapter;
            CancellationTokenSource? cts;
            lock (_gate)
            {
                rt.Generation++;
                rt.Active = false;
                rt.Fatal = false;
                rt.FailureReported = false; // The next start is a new attempt.
                adapter = rt.Adapter;
                rt.Adapter = null;
                rt.Capabilities = null;
                cts = rt.Cts;
                rt.Cts = null;
            }
            cts?.Cancel();
            if (adapter != null) await StopQuietlyAsync(adapter).ConfigureAwait(false);
        }

        /// <summary>
        /// Stops an adapter gracefully for at most 2 s, then always disposes it, also when the stop timed out or threw: Dispose ends
        /// what is left at once (an external adapter's process tree).
        /// </summary>
        private async Task StopQuietlyAsync(IRemoteChannelAdapter adapter)
        {
            try
            {
                var stop = adapter.StopAsync();
                var finished = await Task.WhenAny(stop, Task.Delay(StopTimeout)).ConfigureAwait(false);
                if (finished != stop) _logger.Debug("Remote channels: an adapter did not stop in time.");
                _ = stop.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            }
            catch (Exception ex)
            {
                _logger.Debug("Remote channels: adapter stop failed (" + ex.GetType().Name + ").");
            }
            finally
            {
                DisposeQuietly(adapter);
            }
        }

        private void DisposeQuietly(IRemoteChannelAdapter adapter)
        {
            try
            {
                adapter.Dispose();
            }
            catch (Exception ex)
            {
                _logger.Debug("Remote channels: adapter dispose failed (" + ex.GetType().Name + ").");
            }
        }

        private void SetState(Runtime rt, string state, string? detail)
        {
            lock (_gate)
            {
                if (rt.State == state && rt.Detail == detail) return;
                rt.State = state;
                rt.Detail = detail;
            }
            SchedulePublish();
        }

        private static string StateName(ChannelState state) => state switch
        {
            ChannelState.Connecting => "connecting",
            ChannelState.Connected => "connected",
            ChannelState.Reconnecting => "reconnecting",
            ChannelState.Error => "error",
            _ => "off",
        };

        private void OnAdapterState(Runtime rt, int generation, ChannelState state, string? detail)
        {
            string name;
            bool changed;
            lock (_gate)
            {
                if (generation != rt.Generation) return;
                name = StateName(state);
                detail = detail == null ? null : Scrub(detail, rt.Secrets);
                changed = rt.State != name;
                rt.State = name;
                rt.Detail = detail;
            }
            if (changed && (name == "connected" || name == "error"))
            {
                var text = detail ?? (name == "error" ? RemoteChannelTexts.ActivityError : RemoteChannelTexts.ActivityConnected(rt.Identity));
                AddActivity(new RemoteActivityEntry { Connector = rt.Id, Level = name == "error" ? "error" : "info", Kind = RemoteActivityKind.State, Text = text });
            }
            SchedulePublish();
        }

        private void OnAdapterIdentity(Runtime rt, int generation, string? identity)
        {
            lock (_gate)
            {
                if (generation != rt.Generation) return;
                rt.Identity = identity == null ? null : Scrub(identity, rt.Secrets); // Shown in the tab, activity and test results.
            }
            SchedulePublish();
        }

        private void OnAdapterCapabilities(Runtime rt, int generation, ChannelCapabilities? capabilities)
        {
            lock (_gate)
            {
                if (generation != rt.Generation) return;
                rt.Capabilities = capabilities?.Clone();
            }
            SchedulePublish();
        }

        private void OnAdapterReceive(Runtime rt, int generation, ChannelInbound? inbound)
        {
            if (inbound == null) return;
            lock (_gate)
            {
                if (generation != rt.Generation || _disposed) return;
            }
            rt.Inbound.Enqueue(() => ProcessInboundAsync(rt, inbound));
        }

        private ChannelCapabilities Caps(Runtime rt)
        {
            lock (_gate) return rt.Capabilities ?? _registry.Find(rt.Config.Type)?.Info.Capabilities ?? new ChannelCapabilities();
        }

        /// <summary>
        /// Notes what must never be shown of a secret: the whole value and, for several lines (KEY=VALUE environment lines), every
        /// line and every value after its '=', so an adapter error quoting one of them is scrubbed too.
        /// </summary>
        internal static void AddSecretParts(List<string> secrets, string plain)
        {
            void Add(string part)
            {
                part = part.Trim();
                if (part.Length >= 4 && !secrets.Contains(part)) secrets.Add(part);
            }
            Add(plain);
            foreach (var line in plain.Replace("\r\n", "\n").Split('\n'))
            {
                Add(line);
                var eq = line.IndexOf('=');
                if (eq >= 0) Add(line.Substring(eq + 1));
            }
            secrets.Sort((a, b) => b.Length.CompareTo(a.Length)); // Longer first: a part never leaves the rest of a longer one behind.
        }

        /// <summary>Removes any secret the adapter got from a text meant for people (exception messages, state details).</summary>
        internal static string Scrub(string? text, IReadOnlyList<string> secrets)
        {
            var result = text ?? "";
            foreach (var secret in secrets)
            {
                if (secret.Length >= 4) result = result.Replace(secret, "***");
            }
            return result;
        }

        private static string Label(ChannelConfigField field) =>
            string.IsNullOrEmpty(field.Label) ? field.Key : Pomp.Hosting.PompLanguage.Pick(string.IsNullOrEmpty(field.LabelKo) ? field.Label : field.LabelKo, field.Label);

        private void AddActivity(RemoteActivityEntry entry)
        {
            entry.At = _clock();
            _activity.Add(entry);
            SchedulePublish();
        }

        private void CleanInbox()
        {
            var inbox = Path.Combine(_folder, "inbox");
            if (!Directory.Exists(inbox)) return;
            var cutoff = TimeZoneInfo.ConvertTime(_clock(), TimeZoneInfo.Local).Date.AddDays(-7);
            foreach (var connector in Directory.GetDirectories(inbox))
            {
                foreach (var day in Directory.GetDirectories(connector))
                {
                    if (DateTime.TryParseExact(Path.GetFileName(day), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && date < cutoff)
                        Directory.Delete(day, true);
                }
            }
        }

        /// <summary>Tab badges: every conversation a room of any connector is mapped to in this window's workspace.</summary>
        private void UpdateMarks()
        {
            var root = _host.WorkspaceRoot;
            if (string.IsNullOrEmpty(root)) return;
            List<RemoteConnector> connectors;
            lock (_gate) connectors = (_connectors ?? new List<RemoteConnector>()).ToList();
            lock (_marksGate)
            {
                var marks = new List<RemoteSessionMark>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var connector in connectors)
                {
                    Dictionary<string, RemoteSessionEntry> map;
                    try { map = RemoteSessionMap.Load(RemoteSessionMap.PathFor(_folder, connector.Id, root!)); }
                    catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
                    {
                        _logger.Warn("Remote channels: session map not read (" + ex.GetType().Name + ").");
                        continue;
                    }
                    foreach (var entry in map.Values)
                    {
                        if (string.IsNullOrEmpty(entry.SessionId) || !seen.Add(entry.SessionId!)) continue;
                        marks.Add(new RemoteSessionMark { SessionId = entry.SessionId!, ChannelType = connector.Type, ChannelLabel = connector.Name });
                    }
                }
                _markedRoot = root;
                try
                {
                    _host.MarkRemoteSessions(root!, marks);
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    _logger.Debug("Remote channels: marks not set (" + ex.GetType().Name + ").");
                }
            }
        }

        private void SchedulePublish()
        {
            if (_disposed || Interlocked.Exchange(ref _publishPending, 1) == 1) return;
            _ = Task.Delay(150).ContinueWith(_ =>
            {
                Interlocked.Exchange(ref _publishPending, 0);
                Publish(null, null);
            }, TaskScheduler.Default);
        }

        private sealed class Runtime
        {
            public Runtime(string id, IPompLogger logger)
            {
                Id = id;
                Inbound = new RemoteSerialQueue(logger);
            }

            public string Id { get; }
            public RemoteConnector Config { get; set; } = new RemoteConnector();
            public string State { get; set; } = "off";
            public string? Detail { get; set; }
            public string? Identity { get; set; }
            public ChannelCapabilities? Capabilities { get; set; }
            public string LeaseOwner { get; set; } = "none";
            public string? LeaseLabel { get; set; }
            public DateTimeOffset? LeaseSince { get; set; }
            public bool TakeoverPending { get; set; }
            public bool Leased { get; set; }
            public bool WantTakeover { get; set; }
            /// <summary>The connector was deleted: nothing may start it again.</summary>
            public bool Removed { get; set; }
            /// <summary>The last start failed with <see cref="RemoteChannelFatalException"/>: no retry until something changes.</summary>
            public bool Fatal { get; set; }
            /// <summary>The current failure streak was already reported (chat notice, activity); cleared by a successful start.</summary>
            public bool FailureReported { get; set; }
            /// <summary>An adapter runs, starts, or waits to retry.</summary>
            public bool Active { get; set; }
            public int Generation { get; set; }
            public CancellationTokenSource? Cts { get; set; }
            public IRemoteChannelAdapter? Adapter { get; set; }
            public string? AdapterFingerprint { get; set; }
            public IReadOnlyList<string> Secrets { get; set; } = Array.Empty<string>();
            public ChannelBackoff Backoff { get; } = new ChannelBackoff();
            public RemoteSerialQueue Inbound { get; }

            // Touched only on the inbound queue.
            public HashSet<string> Seen { get; } = new HashSet<string>(StringComparer.Ordinal);
            public Queue<string> SeenOrder { get; } = new Queue<string>();
            /// <summary>When each unpaired DM sender last got the pairing hint (within 24 h, at most <see cref="MaxHinted"/>).</summary>
            public Dictionary<string, DateTimeOffset> Hinted { get; } = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            public Dictionary<string, int> StaleRooms { get; } = new Dictionary<string, int>(StringComparer.Ordinal);
        }

        private sealed class Sink : IRemoteChannelSink
        {
            private readonly RemoteChannelHub _hub;
            private readonly Runtime _runtime;
            private readonly int _generation;

            public Sink(RemoteChannelHub hub, Runtime runtime, int generation)
            {
                _hub = hub;
                _runtime = runtime;
                _generation = generation;
            }

            public void Receive(ChannelInbound inbound) => _hub.OnAdapterReceive(_runtime, _generation, inbound);

            public void SetState(ChannelState state, string? detail = null) => _hub.OnAdapterState(_runtime, _generation, state, detail);

            public void SetIdentity(string? identity) => _hub.OnAdapterIdentity(_runtime, _generation, identity);

            public void SetCapabilities(ChannelCapabilities capabilities) => _hub.OnAdapterCapabilities(_runtime, _generation, capabilities);
        }
    }

    /// <summary>Runs queued work one item at a time on the thread pool; idle costs nothing.</summary>
    internal sealed class RemoteSerialQueue
    {
        private readonly Queue<Func<Task>> _items = new Queue<Func<Task>>();
        private readonly IPompLogger _logger;
        private bool _running;

        public RemoteSerialQueue(IPompLogger logger)
        {
            _logger = logger;
        }

        public void Enqueue(Func<Task> work)
        {
            lock (_items)
            {
                _items.Enqueue(work);
                if (_running) return;
                _running = true;
            }
            _ = Task.Run(DrainAsync);
        }

        private async Task DrainAsync()
        {
            while (true)
            {
                Func<Task> work;
                lock (_items)
                {
                    if (_items.Count == 0)
                    {
                        _running = false;
                        return;
                    }
                    work = _items.Dequeue();
                }
                try
                {
                    await work().ConfigureAwait(false);
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    _logger.Warn("Remote channels: queued work failed (" + ex.GetType().Name + ").");
                }
            }
        }
    }
}
