using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Internal;
using Pomp.Json;
using Pomp.Permissions;
using Pomp.Ui;

namespace Pomp.Hosting
{
    /// <summary>How a host → UI message behaves while the page is not ready yet.</summary>
    internal enum UiDelivery
    {
        /// <summary>Part of the conversation: queued (bounded) until <c>ui/ready</c>, then replayed in order.</summary>
        Transcript,

        /// <summary>A state snapshot (bridge state, session info, dialogs): dropped while not ready, because the snapshot sent on <c>ui/ready</c> covers it.</summary>
        State,
    }

    /// <summary>The user's answer to an omp dialog.</summary>
    internal sealed class DialogAnswer
    {
        public string? Value { get; set; }

        public bool? Confirmed { get; set; }

        public bool Cancelled { get; set; }

        /// <summary>The values of a submitted form (<c>dialog/respond.data</c>); null for every other answer.</summary>
        public JObject? Data { get; set; }
    }

    /// <summary>
    /// Binds the session to one chat UI channel: an ordered outbox (messages are posted one after the other, so the page sees them
    /// in the order they were produced), the <c>ui/ready</c> handshake (snapshot + re-posted pending requests), the bookkeeping of
    /// pending permission/dialog requests, and routing of UI → host messages. It is also the <see cref="IPermissionPrompt"/>.
    /// Locking rule: nothing here calls out (channel, handlers) while holding the lock; the snapshot provider runs under the
    /// lock, so callers must never invoke the hub while holding a lock the provider needs.
    /// </summary>
    internal sealed class UiHub : IPermissionPrompt, IDisposable
    {
        private const int MaxPreReadyMessages = 2000;

        // Essential messages must not silently disappear: overflow faults delivery and denies pending approvals.
        private const int MaxOutboxMessages = 10000;
        private const long MaxQueueBytes = 8 * 1024 * 1024;
        private const int MaxMessageBytes = 2 * 1024 * 1024;
        private const int MaxPendingRequests = 128;

        // Pending approvals and dialogs are replayed on every ui/ready together with the snapshot, so together they must stay well below the queue budget.
        private const long MaxPendingBytes = MaxQueueBytes / 2;
        private const int MaxMergedCharacters = 65536;

        // The session's chat/* log replayed after every ui/ready: with the pending requests it must still fit the outbox.
        private const long MaxTranscriptBytes = 3 * 1024 * 1024;
        private const int MaxTranscriptMessages = 3000;
        // How far back a worker frame looks for its task's last one: well over the frames that 16 parallel workers interleave.
        private const int MaxWorkerFoldDistance = 64;
        // Keep a single dispatch short enough to yield the VS UI thread to input between batches.
        private const int MaxReplayDispatchFrames = 64;
        private const long MaxReplayDispatchBytes = 128 * 1024;
        private readonly List<UiMessage> _transcript = new List<UiMessage>();
        private readonly List<long> _transcriptSizes = new List<long>();
        private long _transcriptBytes;

        // What no longer fits the log, oldest first: compressed pages that the page asks for while scrolling up (chat/loadOlder). Their cursors
        // continue those of the session's restored items, _olderBase of which come before the first page.
        private const long MaxOlderPageBytes = 512 * 1024;
        private const long MaxOlderBytes = 32 * 1024 * 1024;
        // What answers that are still being written may keep in the log beyond its cut; the oldest of the rest goes to the pages in parts.
        private const long MaxUnfinishedBytes = 512 * 1024;
        private const int MaxUnfinishedMessages = 300;
        private readonly List<OlderPage> _older = new List<OlderPage>();
        private long _olderBytes;
        private int _olderBase;
        private int _olderDropped;
        // The page that shows a bubble: the last one when an answer goes on over several.
        private readonly Dictionary<string, OlderPage> _olderBubbles = new Dictionary<string, OlderPage>(StringComparer.Ordinal);
        // Answers that are wholly on the pages but have not ended, by message id: the start (and target) that opens them again when more text comes.
        private readonly Dictionary<string, List<UiMessage>> _movedAnswers = new Dictionary<string, List<UiMessage>>(StringComparer.Ordinal);
        private string? _firstPrompt;
        private bool _lastTurnReadOnly;
        // The log is being filled: the page gets the result as one replay (Replay).
        private bool _restoring;

        // The side question of _sideSession as it stands and the last answer to btw/ask: not part of the log, but missed by a page that shows
        // another conversation.
        private string? _sideSession;
        // The answer so far is kept up to here, as an Antigravity one is; omp's final record has the whole answer.
        private const int MaxSideAnswerChars = 20000;
        private JObject? _btwRecord;
        private UiMessage? _btwReply;
        private long _outboxBytes;
        private long _preReadyBytes;
        private long _pendingBytes;

        // Cancelled when the delivery epoch ends: a post of an old epoch that reaches the channel late is skipped there, never shown
        // after the new epoch's snapshot.
        private CancellationTokenSource _generationCts = new CancellationTokenSource();

        // Bytes charged for the last queued message, the only one later messages can be folded into.
        private long _outboxTailBytes;
        private long _preReadyTailBytes;
        private long _drainGeneration;
        private long _scheduledGeneration = -1;
        private bool _deliveryFailed;

        private readonly IPompLogger _logger;
        private readonly object _lock = new object();
        // Only the tail can merge. Once sealed, its byte charge and payload are fixed until delivery.
        private readonly Queue<(UiMessage Message, long Bytes, bool Replay)> _outbox = new Queue<(UiMessage, long, bool)>();
        private UiMessage? _outboxTail;
        private bool _outboxTailReplay;
        private int _droppedWhileFull;
        private readonly List<UiMessage> _preReady = new List<UiMessage>();
        private readonly Dictionary<string, PendingPermission> _permissions = new Dictionary<string, PendingPermission>(StringComparer.Ordinal);
        private readonly Dictionary<string, PendingDialog> _dialogs = new Dictionary<string, PendingDialog>(StringComparer.Ordinal);
        // Captured when the request opens: an unanswered request from an earlier turn does not belong to the next relay.
        private readonly Func<string?>? _requestTurn;
        private readonly bool _scopePermissionIds;
        private IUiChannel? _channel;
        private bool _ready;
        private bool _draining;
        private long _sequence;

        // Stopwatch timestamp of the last Attach; the first ui/ready after it measures how long the page took to come up.
        private long _attachedAt;
        private bool _awaitingFirstReady;
        private bool _hasBeenReady;
        private HashSet<string>? _statePostedDuringResume;
        private UiMessage? _resumePanelsAfter;

        public UiHub(IPompLogger logger, Func<string?>? requestTurn = null, bool scopePermissionIds = false)
        {
            _logger = logger;
            _requestTurn = requestTurn;
            _scopePermissionIds = scopePermissionIds;
        }

        /// <summary>Produces the messages sent right after <c>ui/ready</c> (host/hello, bridge/state, session/info).</summary>
        public Func<bool, IEnumerable<UiMessage>>? SnapshotProvider { get; set; }

        /// <summary>Tool catalogs and other panel state; a warm tab restores the chat before building these.</summary>
        internal Func<IEnumerable<UiMessage>>? PanelSnapshotProvider { get; set; }

        /// <summary>UI → host messages that are not handled by the hub itself (chat/send, chat/stop, session/new, bridge/restart, log/open, settings/open).</summary>
        public event EventHandler<UiMessage>? CommandReceived;

        /// <summary>
        /// The first <c>ui/ready</c> of an attached channel, with the time since <see cref="Attach"/>: the tool window attaches
        /// before WebView2 starts, so this is the chat's first render time. Raised outside the lock.
        /// </summary>
        public event EventHandler<TimeSpan>? PageReady;

        /// <summary>
        /// Every <c>ui/ready</c> of the attached channel, also a page that reloaded on the same channel: the snapshot, transcript and
        /// pending requests are queued by then. Raised outside the lock, before <see cref="PageReady"/>.
        /// </summary>
        public event EventHandler<bool>? Ready;

        public bool HasChannel
        {
            get
            {
                lock (_lock)
                {
                    return _channel != null;
                }
            }
        }

        public bool IsReady
        {
            get
            {
                lock (_lock)
                {
                    return _channel != null && _ready && !_deliveryFailed;
                }
            }
        }

        // Only the page epoch that asked gets a transient inspection reply. Don't charge a second large permission
        // body against its essential outbox: unlike chat frames, the page matches replies by command id, not ordering.
        internal CancellationToken PageEpoch { get { lock (_lock) return _ready && !_deliveryFailed ? _generationCts.Token : new CancellationToken(true); } }

        internal async Task PostTransientReplyAsync(UiMessage reply, CancellationToken epoch)
        {
            IUiChannel? channel;
            lock (_lock)
            {
                if (epoch != _generationCts.Token || !_ready || _deliveryFailed) return;
                channel = _channel;
            }
            if (channel == null) return;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(epoch);
                deadline.CancelAfter(TimeSpan.FromSeconds(30));
                await channel.PostAsync(reply, deadline.Token).WithCancellation(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (epoch.IsCancellationRequested) { }
        }

        public int PendingRequestCount
        {
            get
            {
                lock (_lock)
                {
                    return _permissions.Count + _dialogs.Count;
                }
            }
        }

        /// <summary>
        /// Only the oldest live registration of the current turn is actionable. Never journal its body or native id. <c>DialogId</c> is the
        /// oldest open dialog of the turn (a remote conversation can answer some, <see cref="HandleRelayDialog"/>).
        /// </summary>
        public (string? Turn, string? ApprovalId, bool Dialog, string? Tool, string? DialogId) PendingForRelay()
        {
            lock (_lock)
            {
                var turn = _requestTurn?.Invoke();
                if (turn == null) return default;
                var first = FirstPermissionLocked(turn);
                var dialog = FirstDialogLocked(turn);
                return (turn, first?.ApprovalId, dialog != null, first?.RelayTool, dialog?.Key);
            }
        }

        private KeyValuePair<string, PendingDialog>? FirstDialogLocked(string turn)
        {
            KeyValuePair<string, PendingDialog>? first = null;
            foreach (var pair in _dialogs)
                if (pair.Value.Turn == turn && !pair.Value.Completion.Task.IsCompleted && (first == null || pair.Value.Sequence < first.Value.Value.Sequence)) first = pair;
            return first;
        }

        private PendingPermission? FirstPermissionLocked(string turn)
        {
            PendingPermission? first = null;
            foreach (var candidate in _permissions.Values)
                if (candidate.Turn == turn && (first == null || candidate.Sequence < first.Sequence) && candidate.IsLive) first = candidate;
            return first;
        }

        // A mounted tool's "name" can include a URI, and malformed engine prompts can put prose in that field.
        // Only a bounded, bare tool identifier may leave the recipient's tab.
        private static string? RelayToolName(string? name)
        {
            static bool Letter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
            if (name == null || name.Length == 0 || name.Length > 64 || !Letter(name[0])) return null;
            for (int i = 1; i < name.Length; i++)
                if (!Letter(name[i]) && name[i] is not (>= '0' and <= '9' or '_' or '-')) return null;
            return name;
        }

        public void Attach(IUiChannel channel)
        {
            if (channel == null)
            {
                throw new ArgumentNullException(nameof(channel));
            }

            IUiChannel? previous;
            CancellationTokenSource stale;
            lock (_lock)
            {
                previous = _channel;
                if (ReferenceEquals(previous, channel))
                {
                    return;
                }

                _channel = channel;
                _ready = false;
                _deliveryFailed = false;
                _attachedAt = Stopwatch.GetTimestamp();
                _awaitingFirstReady = true;
                stale = NextGenerationLocked();
                _draining = false;
                ClearOutboxLocked();
                _preReady.Clear();
                _preReadyBytes = 0;
            }

            CancelGeneration(stale);

            if (previous != null)
            {
                previous.MessageReceived -= OnMessageReceived;
            }

            channel.MessageReceived += OnMessageReceived;
            if (channel.IsReady)
            {
                HandleReady(channel);
            }
        }

        public void Detach(IUiChannel channel)
        {
            CancellationTokenSource stale;
            lock (_lock)
            {
                if (!ReferenceEquals(_channel, channel))
                {
                    return;
                }

                _channel = null;
                _ready = false;
                // The failure was that page's. Without a page, approvals wait for the next one instead of being denied.
                _deliveryFailed = false;
                stale = NextGenerationLocked();
                _draining = false;
                ClearOutboxLocked();
                _preReady.Clear();
                _preReadyBytes = 0;
            }

            CancelGeneration(stale);
            channel.MessageReceived -= OnMessageReceived;
        }

        public void Dispose()
        {
            IUiChannel? channel;
            var permissions = new List<PendingPermission>();
            var dialogs = new List<PendingDialog>();
            CancellationTokenSource stale;
            lock (_lock)
            {
                channel = _channel;
                _channel = null;
                _ready = false;
                stale = NextGenerationLocked();
                _draining = false;
                ClearOutboxLocked();
                _preReady.Clear();
                _preReadyBytes = 0;
                permissions.AddRange(_permissions.Values);
                dialogs.AddRange(_dialogs.Values);
            }

            CancelGeneration(stale);

            if (channel != null)
            {
                channel.MessageReceived -= OnMessageReceived;
            }

            foreach (var pending in permissions)
            {
                pending.Completion.TrySetCanceled();
            }

            foreach (var pending in dialogs)
            {
                pending.Completion.TrySetCanceled();
            }
        }

        /// <summary>Queues a host → UI message.</summary>
        public void Post(string type, object? payload, UiDelivery delivery = UiDelivery.Transcript)
            => Post(type, payload, delivery, null);

        // Check transcript ownership in the same critical section as replay/clear. The lock order
        // is the same as a ready snapshot: hub first, then session state, never the reverse.
        /// <summary>False when <paramref name="isCurrent"/> refused: nothing was logged or sent.</summary>
        internal bool Post(string type, object? payload, UiDelivery delivery, Func<bool>? isCurrent)
        {
            UiMessage message;
            try
            {
                message = new UiMessage(type, payload);
            }
            catch (Exception ex)
            {
                _logger.Error("Could not serialize the UI message '" + type + "'", ex);
                return true;
            }

            bool startDrain;
            lock (_lock)
            {
                if (isCurrent != null && !isCurrent()) return false;
                if (delivery == UiDelivery.State) _statePostedDuringResume?.Add(message.Type);
                KeepSideQuestionLocked(message);
                // A send can finish validation while its tab has no page. Keep its receipt in this
                // session's bounded replay log; only a page still tracking the id can act on it.
                var logged = IsTranscriptMessage(message) && (delivery == UiDelivery.Transcript || IsSendRejection(message));
                if (logged) LogTranscriptLocked(message);

                startDrain = !(logged && _restoring) && EnqueueLocked(message, delivery);
            }

            if (startDrain)
            {
                StartDrain();
            }
            return true;
        }

        /// <summary>Forgets the replayable transcript (a new omp session started: the page clears its transcript too).</summary>
        public void ClearTranscript()
        {
            lock (_lock)
            {
                _transcript.Clear();
                _transcriptSizes.Clear();
                _transcriptBytes = 0;
                _older.Clear();
                _olderBytes = 0;
                _olderBase = _olderDropped = 0;
                _olderBubbles.Clear();
                _movedAnswers.Clear();
                _firstPrompt = null;
            }
        }

        /// <summary>
        /// Fills the log with what <paramref name="restore"/> posts and shows it as one replay: however long the restored conversation is, the
        /// page gets what fits the log and asks for the rest.
        /// </summary>
        internal void Replay(string sessionId, Action restore)
        {
            lock (_lock) _restoring = true;
            try { restore(); }
            finally
            {
                var startDrain = false;
                lock (_lock)
                {
                    _restoring = false;
                    if (_channel != null && _ready && !_deliveryFailed)
                    {
                        AppendReplayLocked(sessionId);
                        startDrain = !_draining;
                        _draining = true;
                    }
                }
                if (startDrain) StartDrain();
            }
        }

        /// <summary>The session keeps <paramref name="count"/> restored items from before the log (<c>chat/olderHistory</c>).</summary>
        internal void SetOlderHistory(string sessionId, int count)
        {
            lock (_lock) _olderBase = count;
            Post(UiMessageTypes.ChatOlderHistory, new { sessionId, cursor = count, remaining = count }, UiDelivery.State);
        }

        /// <summary>
        /// The page of the log's earlier part before <paramref name="cursor"/> and the cursor of the one before it (0: none); null when the
        /// cursor belongs to the session's restored items.
        /// </summary>
        internal (JArray Frames, int Next)? ReadOlder(int cursor)
        {
            OlderPage page;
            int next;
            lock (_lock)
            {
                if (cursor <= _olderBase) return null;
                var index = cursor - _olderBase - _olderDropped - 1;
                if (index < 0 || index >= _older.Count) return (new JArray(), 0);
                page = _older[index];
                next = index > 0 || _olderDropped == 0 ? cursor - 1 : 0;
            }

            JArray frames;
            using (var reader = new StreamReader(new GZipStream(new MemoryStream(page.Data), CompressionMode.Decompress), Encoding.UTF8))
                frames = (JArray)PompJson.ParseObject(reader.ReadToEnd())["frames"]!;
            lock (_lock)
                foreach (var update in page.Updates.Values.SelectMany(updates => updates))
                    frames.Add(new JObject { ["type"] = update.Type, ["payload"] = update.Payload!.DeepClone() });
            return (frames, next);
        }

        /// <summary>One compressed page, the bubbles it shows and what was reported about them since (branch targets, relay states, an answer's end).</summary>
        private sealed class OlderPage
        {
            internal byte[] Data = Array.Empty<byte>();
            internal readonly HashSet<string> Bubbles = new HashSet<string>(StringComparer.Ordinal);
            internal readonly Dictionary<string, List<UiMessage>> Updates = new Dictionary<string, List<UiMessage>>(StringComparer.Ordinal);
        }

        /// <summary>A side question (<c>/btw</c>) of this conversation is still being answered.</summary>
        internal bool SideQuestionRunning
        {
            get { lock (_lock) return _btwRecord != null && (string?)LatestSideTurn(_btwRecord)["status"] == "running"; }
        }

        private static JToken LatestSideTurn(JObject record) => record["followUps"]?.LastOrDefault() ?? record;

        /// <summary>Messages of the replayable transcript (tests and diagnostics).</summary>
        internal int TranscriptCount
        {
            get
            {
                lock (_lock)
                {
                    return _transcript.Count;
                }
            }
        }

        // Some providers omit an aborted assistant message when constructing the next model request.
        // Return only the visible tail of the last reply in this turn, never reasoning or an older turn.
        internal bool TryGetStoppedReply(string? promptId, out string? excerpt, out bool readOnly)
        {
            excerpt = null;
            lock (_lock)
            {
                readOnly = _lastTurnReadOnly;
                int end = _transcript.FindLastIndex(m => m.Type == UiMessageTypes.ChatTurnEnd || m.Type == UiMessageTypes.ChatTurnStarted);
                if (end < 0 || _transcript[end].Type != UiMessageTypes.ChatTurnEnd) return false;
                var result = _transcript[end].Payload;
                if ((string?)result?["status"] != "aborted" || (promptId != null && (string?)result?["promptId"] != promptId)) return false;
                const int limit = 8192;
                var count = 0;
                string? messageId = null;
                var first = end;
                for (var i = end - 1; i >= 0 && count < limit; i--)
                {
                    var frame = _transcript[i];
                    if (frame.Type == UiMessageTypes.ChatTurnStarted || frame.Type == UiMessageTypes.ChatTurnEnd) break;
                    if (frame.Type != UiMessageTypes.ChatAssistantDelta || (string?)frame.Payload?["kind"] != "text") continue;
                    var id = (string?)frame.Payload?["messageId"];
                    if (messageId != null && messageId != id) break;
                    messageId = id;
                    first = i;
                    count += ((string?)frame.Payload?["delta"])?.Length ?? 0;
                }
                if (count > 0)
                {
                    var text = new StringBuilder(Math.Min(limit, count));
                    var skip = Math.Max(0, count - limit);
                    for (var i = first; i < end; i++)
                    {
                        var frame = _transcript[i];
                        if (frame.Type != UiMessageTypes.ChatAssistantDelta || (string?)frame.Payload?["messageId"] != messageId
                            || (string?)frame.Payload?["kind"] != "text" || !((string?)frame.Payload?["delta"] is string delta)) continue;
                        text.Append(delta, skip, delta.Length - skip);
                        skip = 0;
                    }
                    excerpt = text.ToString();
                }
                return true;
            }
        }

        /// <summary>First user prompt in the live transcript (trimmed single-line, max 120 chars), used as a fallback title before a session is named.</summary>
        internal string? FirstPromptTitle()
        {
            lock (_lock) return _firstPrompt ?? FirstLoggedPromptLocked();
        }

        private string? FirstLoggedPromptLocked()
        {
            for (var i = 0; i < _transcript.Count; i++)
            {
                var frame = _transcript[i];
                if (frame.Type != UiMessageTypes.ChatTurnStarted) continue;
                var raw = (string?)frame.Payload?["text"];
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var sb = new StringBuilder(Math.Min(120, raw!.Length));
                var prevSpace = false;
                foreach (var ch in raw)
                {
                    if (char.IsControl(ch) || char.IsWhiteSpace(ch))
                    {
                        if (sb.Length > 0 && !prevSpace) { sb.Append(' '); prevSpace = true; }
                    }
                    else
                    {
                        sb.Append(ch);
                        prevSpace = false;
                    }
                    if (sb.Length >= 120) break;
                }
                var trimmed = sb.ToString().Trim();
                if (trimmed.Length > 0) return trimmed;
            }
            return null;
        }

        private static bool IsSendRejection(UiMessage message) => message.Type == UiMessageTypes.Error &&
            message.Payload.GetString("code") == "queue_rejected" && !string.IsNullOrEmpty(message.Payload.GetString("clientMessageId"));

        private static bool IsTranscriptMessage(UiMessage message) =>
            message.Type.StartsWith("chat/", StringComparison.Ordinal) || IsWorkerFrame(message) || IsSendRejection(message);

        private static bool IsWorkerFrame(UiMessage message) =>
            message.Type is UiMessageTypes.UltraWorkerUpdate or UiMessageTypes.UltraWorkerDelta;

        private static UiMessage Clone(UiMessage message) => new UiMessage(message.Type, message.Payload?.DeepClone(), message.Id);

        /// <summary>Appends a copy to the replay log (lock held); consecutive deltas/updates fold like in the outbox.</summary>
        private void LogTranscriptLocked(UiMessage message)
        {
            NoteOlderUpdateLocked(message);
            if (message.Type == UiMessageTypes.ChatTurnStarted) _lastTurnReadOnly = (bool?)message.Payload!["readOnly"] == true;
            if (ItemKey(message) is string item && item.StartsWith("assistant:", StringComparison.Ordinal) &&
                (string?)message.Payload!["messageId"] is string answer && _movedAnswers.TryGetValue(answer, out var opening))
            {
                _movedAnswers.Remove(answer);
                if (message.Type == UiMessageTypes.ChatAssistantEnd)
                {
                    // Nothing of it is in the log: its end (tokens, an error) belongs to the bubble on the page.
                    NoteBubbleLocked(item, message);
                    return;
                }
                foreach (var frame in opening) AppendTranscriptLocked(frame);
            }

            // A copy: the outbox folds later messages into its own tail, which must not change the logged one (or the reverse).
            var copy = Clone(message);
            var index = _transcript.Count - 1;
            if (index < 0 || !TryMerge(_transcript[index], copy)) index = FoldWorkerFrameLocked(copy);
            if (index >= 0)
            {
                var merged = MessageBytes(_transcript[index]);
                _transcriptBytes += merged - _transcriptSizes[index];
                _transcriptSizes[index] = merged;
            }
            else AppendTranscriptLocked(copy);

            TrimTranscriptLocked();
        }

        private void AppendTranscriptLocked(UiMessage message)
        {
            var bytes = MessageBytes(message);
            _transcript.Add(message);
            _transcriptSizes.Add(bytes);
            _transcriptBytes += bytes;
        }

        /// <summary>
        /// Folds a worker frame into its own task's last logged frame and returns that index, or -1. Parallel workers interleave, so folding
        /// only into the tail would let a long run push its own turn out of the log. Each task's frames keep their order.
        /// </summary>
        private int FoldWorkerFrameLocked(UiMessage next)
        {
            if (!IsWorkerFrame(next)) return -1;
            var oldest = Math.Max(0, _transcript.Count - MaxWorkerFoldDistance);
            for (var i = _transcript.Count - 1; i >= oldest && _transcript[i].Type != UiMessageTypes.ChatTurnStarted; i--)
            {
                if (!IsWorkerFrame(_transcript[i]) || !SameWorkerTask(_transcript[i].Payload!, next.Payload!)) continue;
                // A replay may still have this sealed frame queued: replace it instead of changing it.
                var folded = Clone(_transcript[i]);
                if (!TryMerge(folded, next))
                {
                    // A status only carries the latest progress and tokens, which every worker frame can carry.
                    if ((string?)next.Payload!["kind"] != "status") return -1;
                    MergeWorkerProgress(folded.Payload!, next.Payload);
                }
                _transcript[i] = folded;
                return i;
            }
            return -1;
        }

        /// <summary>
        /// Moves the oldest part of the log to pages for <see cref="ReadOlder"/> until the log is three quarters full, so that the next messages
        /// fit without moving it again. The log goes on at a turn's start, or inside the last turn when that one alone is too long. Of the
        /// answers still being written before the cut it keeps the newest whole; the others go on from the pages as a bubble of their own.
        /// </summary>
        private void TrimTranscriptLocked()
        {
            if (_transcriptBytes <= MaxTranscriptBytes && _transcript.Count <= MaxTranscriptMessages)
            {
                return;
            }

            var cut = 0;
            var left = _transcriptBytes;
            while (left > MaxTranscriptBytes / 4 * 3 || _transcript.Count - cut > MaxTranscriptMessages / 4 * 3) left -= _transcriptSizes[cut++];
            var start = _transcript.FindIndex(cut, message => message.Type == UiMessageTypes.ChatTurnStarted);
            if (start >= 0) cut = start;
            _firstPrompt ??= FirstLoggedPromptLocked();

            // A tool call or an answer is one item, wherever its frames are. One that has not ended stays in the log if it fits.
            var items = new List<(string? Turn, List<int> Frames)>();
            var open = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            var workers = new Dictionary<string, int>(StringComparer.Ordinal);
            string? turn = null;
            for (var i = 0; i < cut; i++)
            {
                var message = _transcript[i];
                var payload = message.Payload!;
                if (IsWorkerFrame(message))
                {
                    // Older pages show no worker sub-chats. One that still works keeps its start.
                    var task = (string?)payload["taskId"] ?? "";
                    var kind = message.Type == UiMessageTypes.UltraWorkerUpdate ? (string?)payload["kind"] : null;
                    if (kind == "start") workers[task] = i;
                    else if (kind == "end") workers.Remove(task);
                    continue;
                }

                // The target of an answer that is still being written goes with it.
                if (message.Type == UiMessageTypes.ChatMessageTarget && open.TryGetValue((string?)payload["role"] + ":" + (string?)payload["bubbleId"], out var writing))
                {
                    writing.Add(i);
                    continue;
                }

                var key = ItemKey(message);
                if (key != null && open.TryGetValue(key, out var item)) item.Add(i);
                else
                {
                    items.Add((turn, item = new List<int> { i }));
                    if (key != null) open.Add(key, item);
                }

                switch (message.Type)
                {
                    case UiMessageTypes.ChatToolEnd:
                    case UiMessageTypes.ChatAssistantEnd:
                        open.Remove(key!);
                        break;
                    case UiMessageTypes.ChatTurnStarted when turn == null:
                        turn = (string?)payload["promptId"];
                        workers.Clear();
                        break;
                    case UiMessageTypes.ChatTurnEnd when turn == (string?)payload["promptId"]:
                        turn = null;
                        open.Clear();
                        break;
                }
            }

            var unfinished = new HashSet<List<int>>();
            var keep = new List<int>(workers.Values);
            var later = Enumerable.Range(cut, _transcript.Count - cut).Where(i => ItemKey(_transcript[i]) != null).ToLookup(i => ItemKey(_transcript[i])!);
            var ends = new List<int>();
            long budget = MaxUnfinishedBytes;
            var room = MaxUnfinishedMessages;
            foreach (var entry in open.OrderByDescending(entry => entry.Value[0]))
            {
                var frames = entry.Value;
                if (_transcript[frames[0]].Type == UiMessageTypes.ChatToolStart)
                {
                    // Of an unfinished tool call only its start and last progress still matter.
                    unfinished.Add(frames);
                    keep.AddRange(new[] { frames[0], frames[frames.Count - 1] }.Distinct());
                    continue;
                }

                var rest = later[entry.Key].ToList();
                if (rest.Count == 1 && _transcript[rest[0]].Type == UiMessageTypes.ChatAssistantEnd)
                {
                    // Only its end is after the cut: it goes along.
                    frames.Add(rest[0]);
                    ends.Add(rest[0]);
                    continue;
                }

                budget -= frames.Sum(i => _transcriptSizes[i]);
                room -= frames.Count;
                if (budget >= 0 && room >= 0)
                {
                    unfinished.Add(frames);
                    keep.AddRange(frames);
                    continue;
                }

                var opening = frames.Where(i => _transcript[i].Type is UiMessageTypes.ChatAssistantStart or UiMessageTypes.ChatMessageTarget).ToList();
                if (rest.Count > 0) keep.AddRange(opening);
                else _movedAnswers[(string)_transcript[frames[0]].Payload!["messageId"]!] = opening.Select(i => _transcript[i]).ToList();
            }

            StoreOlderLocked(items.Where(item => !unfinished.Contains(item.Frames)));
            for (var i = cut; i < _transcript.Count; i++) NoteOlderUpdateLocked(_transcript[i]);

            keep.Sort();
            var kept = keep.Select(i => (_transcript[i], _transcriptSizes[i])).ToList();
            if (turn != null)
            {
                var opener = TurnOpener(turn);
                kept.Insert(0, (opener, MessageBytes(opener)));
            }

            foreach (var end in ends.OrderByDescending(i => i)) { _transcript.RemoveAt(end); _transcriptSizes.RemoveAt(end); }
            _transcript.RemoveRange(0, cut);
            _transcriptSizes.RemoveRange(0, cut);
            _transcript.InsertRange(0, kept.Select(entry => entry.Item1));
            _transcriptSizes.InsertRange(0, kept.Select(entry => entry.Item2));
            _transcriptBytes = _transcriptSizes.Sum();
        }

        /// <summary>A turn that goes on from an earlier page: its request is there.</summary>
        private static UiMessage TurnOpener(string promptId) => new UiMessage(UiMessageTypes.ChatTurnStarted, new JObject { ["promptId"] = promptId });

        private static bool IsTurnOpener(UiMessage message) => message.Type == UiMessageTypes.ChatTurnStarted && message.Payload is JObject { Count: 1 };

        private static string? ItemKey(UiMessage message)
        {
            switch (message.Type)
            {
                case UiMessageTypes.ChatToolStart:
                case UiMessageTypes.ChatToolUpdate:
                case UiMessageTypes.ChatToolEnd:
                    return "tool:" + (string?)message.Payload!["toolCallId"];
                case UiMessageTypes.ChatAssistantStart:
                case UiMessageTypes.ChatAssistantDelta:
                case UiMessageTypes.ChatAssistantNarration:
                case UiMessageTypes.ChatAssistantEnd:
                    return "assistant:" + (string?)message.Payload!["messageId"];
                default:
                    return null;
            }
        }

        /// <summary>The bubble a frame shows, in the form that <see cref="NoteBubbleLocked"/> looks it up.</summary>
        private static string? BubbleKey(string type, JToken payload)
        {
            switch (type)
            {
                case UiMessageTypes.ChatTurnStarted: return "user:" + (string?)payload["promptId"];
                case UiMessageTypes.ChatSteered: return "user:" + (string?)payload["steerId"];
                case UiMessageTypes.ChatSubagentAccepted: return "user:" + (string?)payload["messageId"];
                case UiMessageTypes.ChatAssistantStart: return "assistant:" + (string?)payload["messageId"];
                case UiMessageTypes.ChatRelaySent: return "relay:" + (string?)payload["relayId"];
                default: return null;
            }
        }

        /// <summary>Keeps what <paramref name="message"/> says about bubbles on the older pages; false when it concerns none of them.</summary>
        private bool NoteOlderUpdateLocked(UiMessage message)
        {
            if (_olderBubbles.Count == 0) return false;
            var payload = message.Payload!;
            switch (message.Type)
            {
                case UiMessageTypes.ChatMessageTarget: return NoteBubbleLocked((string?)payload["role"] + ":" + (string?)payload["bubbleId"], message);
                case UiMessageTypes.ChatRelayStatus: return NoteBubbleLocked("relay:" + (string?)payload["relayId"], message);
                case UiMessageTypes.ChatRelayResult:
                    // The answer has an entry of its own where it arrived. The sent message only changes its state.
                    return NoteBubbleLocked("relay:" + (string?)payload["relayId"], new UiMessage(UiMessageTypes.ChatRelayStatus, new JObject
                        { ["relayId"] = payload["relayId"], ["status"] = payload["status"], ["detail"] = payload["error"], ["sessionId"] = payload["sessionId"] }));
                case UiMessageTypes.ChatSteerWithdrawn:
                    var noted = false;
                    foreach (var steer in payload["steerIds"] as JArray ?? new JArray()) noted |= NoteBubbleLocked("user:" + (string?)steer, message);
                    return noted;
                default: return false;
            }
        }

        private bool NoteBubbleLocked(string key, UiMessage update)
        {
            if (!_olderBubbles.TryGetValue(key, out var page)) return false;
            if (!page.Updates.TryGetValue(key, out var updates)) page.Updates.Add(key, updates = new List<UiMessage>());
            updates.RemoveAll(old => old.Type == update.Type);
            updates.Add(update);
            return true;
        }

        private void StoreOlderLocked(IEnumerable<(string? Turn, List<int> Frames)> items)
        {
            var page = new List<string>();
            var current = new OlderPage();
            long bytes = 0;
            void Close()
            {
                if (page.Count == 0) return;
                using var buffer = new MemoryStream();
                using (var writer = new StreamWriter(new GZipStream(buffer, CompressionLevel.Fastest), new UTF8Encoding(false)))
                {
                    writer.Write("{\"frames\":[");
                    for (var i = 0; i < page.Count; i++) { if (i > 0) writer.Write(','); writer.Write(page[i]); }
                    writer.Write("]}");
                }
                current.Data = buffer.ToArray();
                _older.Add(current);
                _olderBytes += current.Data.Length;
                page.Clear(); current = new OlderPage(); bytes = 0;
            }

            void Add(UiMessage message, long size, string? turn)
            {
                if (page.Count == 0 && turn != null) page.Add(PompJson.Serialize(TurnOpener(turn)));
                page.Add(PompJson.Serialize(message));
                bytes += size;
                if (BubbleKey(message.Type, message.Payload!) is string key) { current.Bubbles.Add(key); _olderBubbles[key] = current; }
            }

            foreach (var (turn, frames) in items)
            {
                var first = _transcript[frames[0]];
                if (IsTurnOpener(first)) continue;
                var ended = _transcript[frames[frames.Count - 1]].Type == UiMessageTypes.ChatToolEnd;
                var answer = ItemKey(first)?.StartsWith("assistant:", StringComparison.Ordinal) == true;
                // A part of an answer ends on its page: only the last one has more to come, in the log.
                UiMessage PartEnd() => new UiMessage(UiMessageTypes.ChatAssistantEnd, new JObject { ["messageId"] = first.Payload!["messageId"] });
                var open = answer;
                var text = false;
                long size = 0;
                foreach (var i in frames) size += _transcriptSizes[i];
                if (bytes > 0 && bytes + size > MaxOlderPageBytes) Close();
                foreach (var i in frames)
                {
                    var message = _transcript[i];
                    // Superseded by the result.
                    if (ended && message.Type == UiMessageTypes.ChatToolUpdate) continue;
                    if (message.Type == UiMessageTypes.ChatAssistantDelta)
                    {
                        // A page must stay one deliverable message, whatever a single answer holds: the answer goes on on the next one.
                        if (text && bytes + _transcriptSizes[i] > MaxOlderPageBytes)
                        {
                            Add(PartEnd(), 0, turn);
                            Close();
                            Add(first, _transcriptSizes[frames[0]], turn);
                        }
                        text = true;
                    }
                    if (message.Type == UiMessageTypes.ChatAssistantEnd) open = false;
                    // A bubble's target can follow long after it: then it goes with the page of its bubble.
                    if (message.Type == UiMessageTypes.ChatMessageTarget && !current.Bubbles.Contains((string?)message.Payload!["role"] + ":" + (string?)message.Payload["bubbleId"]))
                    { NoteOlderUpdateLocked(message); continue; }
                    if (message.Type != UiMessageTypes.ChatMessageTarget) NoteOlderUpdateLocked(message);
                    Add(message, _transcriptSizes[i], turn);
                }
                if (open) Add(PartEnd(), 0, turn);
            }
            Close();

            while (_olderBytes > MaxOlderBytes)
            {
                var gone = _older[0];
                _olderBytes -= gone.Data.Length;
                _older.RemoveAt(0);
                _olderDropped++;
                foreach (var key in gone.Bubbles)
                    if (_olderBubbles.TryGetValue(key, out var last) && ReferenceEquals(last, gone)) _olderBubbles.Remove(key);
            }
        }

        /// <summary>The cursor of what comes before the log; 0 when nothing does.</summary>
        private int OlderCursorLocked() => _older.Count > 0 ? _olderBase + _olderDropped + _older.Count : _olderBase;

        /// <summary>A side question stays with its conversation, also when only its engine restarts. The next conversation starts without one.</summary>
        private void SideQuestionOwnerLocked(string? session)
        {
            if (string.IsNullOrEmpty(session) || session == _sideSession) return;
            _sideSession = session;
            _btwRecord = null;
            _btwReply = null;
        }

        private void KeepSideQuestionLocked(UiMessage message)
        {
            switch (message.Type)
            {
                case UiMessageTypes.SessionInfo:
                    SideQuestionOwnerLocked(message.Payload.GetString("sessionId"));
                    break;
                case UiMessageTypes.BtwReply:
                    _btwReply = message;
                    break;
                case UiMessageTypes.BtwRecord:
                    _btwRecord = (JObject?)message.Payload!["record"]?.DeepClone();
                    break;
                case UiMessageTypes.BtwDelta when _btwRecord != null && (string?)_btwRecord["id"] == (string?)message.Payload!["recordId"]:
                    var latest = LatestSideTurn(_btwRecord);
                    var answer = (string?)latest["answer"] ?? "";
                    // Longer than the limit only once it was cut: the marker is its end. A pair split over two deltas is cut as a whole.
                    if ((string?)latest["status"] == "running" && answer.Length <= MaxSideAnswerChars)
                        latest["answer"] = TextUtil.Truncate(answer + (string?)message.Payload["delta"], MaxSideAnswerChars);
                    break;
                case UiMessageTypes.BridgeState when _btwRecord != null && message.PayloadAs<BridgeStatePayload>()?.State != Bridge.BridgeState.Running:
                    // Whoever was answering is gone: no final record follows.
                    var answering = LatestSideTurn(_btwRecord);
                    if ((string?)answering["status"] == "running") answering["status"] = "interrupted";
                    break;
            }
        }

        /// <summary>Shows an approval dialog and waits for the answer. Cancelling the token closes the dialog (<c>permission/dismiss</c>) and throws.</summary>
        public async Task<PermissionResponse> PromptAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            var approvalId = _scopePermissionIds || _requestTurn != null ? Guid.NewGuid().ToString("N") : request.RequestId;
            var payload = new PermissionRequestPayload
            {
                RequestId = _scopePermissionIds ? approvalId : request.RequestId,
                Source = request.Source,
                Kind = request.Kind == PermissionKind.None ? PermissionKind.Other : request.Kind,
                ToolName = request.ToolName,
                Title = request.Title,
                Message = request.Message,
                Tasks = request.Tasks,
                Target = request.Target,
                Diff = request.Diff,
                TimeoutMs = request.Timeout.HasValue ? (int?)Math.Min(int.MaxValue, (long)request.Timeout.Value.TotalMilliseconds) : null,
                CanRemember = request.CanRemember,
            };
            var message = new UiMessage(UiMessageTypes.PermissionRequest, payload);
            var pending = new PendingPermission(message, request.RequestId, approvalId, request.CanRemember, cancellationToken, payload.TimeoutMs)
                { Bytes = MessageBytes(message), RelayTool = RelayToolName(request.ToolName) };
            var startDrain = false;
            bool accepted;
            lock (_lock)
            {
                if (_permissions.TryGetValue(request.RequestId, out var previous))
                {
                    if (previous.IsLive)
                        throw new InvalidOperationException("A permission request with id '" + request.RequestId + "' is already pending.");
                    // A cancelled engine may unwind after its successor reuses the same native id.
                    previous.Completion.TrySetCanceled();
                    startDrain = RemovePermissionLocked(previous, "cancelled");
                }
                accepted = CanAcceptPendingLocked(pending.Bytes);
                if (accepted)
                {
                    pending.Turn = _requestTurn?.Invoke();
                    pending.Sequence = ++_sequence;
                    _permissions.Add(request.RequestId, pending);
                    _pendingBytes += pending.Bytes;
                    // Not ready yet: the request is replayed from the pending table on ui/ready.
                    startDrain |= EnqueueLocked(message, UiDelivery.State);
                }
            }

            if (startDrain)
            {
                StartDrain();
            }

            RaisePendingRequestsChanged();
            if (!accepted) return PermissionResponse.DeniedBySystem("The chat UI cannot accept another approval request.");

            var started = DateTime.UtcNow;
            using (cancellationToken.Register(() => pending.Completion.TrySetCanceled()))
            {
                try
                {
                    return await pending.Completion.Task.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    var timedOut = request.Timeout.HasValue && DateTime.UtcNow - started >= request.Timeout.Value - TimeSpan.FromMilliseconds(50);
                    bool drain;
                    lock (_lock)
                    {
                        if (!_permissions.TryGetValue(request.RequestId, out var current) || !ReferenceEquals(current, pending)) throw;
                        drain = RemovePermissionLocked(pending, timedOut ? "timeout" : "cancelled");
                    }
                    if (drain) StartDrain();
                    RaisePendingRequestsChanged();
                    throw;
                }
            }
        }

        /// <summary>
        /// Shows an omp dialog (select/confirm/input/editor/form) and waits for the answer. Cancelling the token closes it (<c>dialog/dismiss</c>) and throws.
        /// Only with <paramref name="remoteAnswerable"/> can a messenger answer it (<see cref="HandleRelayDialog"/>).
        /// </summary>
        public async Task<DialogAnswer> RequestDialogAsync(DialogRequestPayload payload, CancellationToken cancellationToken, bool remoteAnswerable = false)
        {
            if (payload == null)
            {
                throw new ArgumentNullException(nameof(payload));
            }

            var message = new UiMessage(UiMessageTypes.DialogRequest, payload);
            var pending = new PendingDialog(message) { Bytes = MessageBytes(message), Turn = _requestTurn?.Invoke(), RemoteAnswerable = remoteAnswerable };
            var startDrain = false;
            lock (_lock)
            {
                if (!CanAcceptPendingLocked(pending.Bytes))
                {
                    return new DialogAnswer { Cancelled = true };
                }

                if (_dialogs.ContainsKey(payload.RequestId))
                {
                    throw new InvalidOperationException("A dialog with id '" + payload.RequestId + "' is already pending.");
                }

                pending.Sequence = ++_sequence;
                _dialogs.Add(payload.RequestId, pending);
                _pendingBytes += pending.Bytes;
                startDrain = EnqueueLocked(message, UiDelivery.State);
            }

            if (startDrain)
            {
                StartDrain();
            }

            RaisePendingRequestsChanged();

            using (cancellationToken.Register(() => pending.Completion.TrySetCanceled()))
            {
                try
                {
                    return await pending.Completion.Task.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    RemoveDialog(payload.RequestId, pending);
                    Post(UiMessageTypes.DialogDismiss, new DismissPayload { RequestId = payload.RequestId, Reason = "cancelled" }, UiDelivery.State);
                    throw;
                }
                finally
                {
                    RemoveDialog(payload.RequestId, pending);
                }
            }
        }

        // Remove and order the dismissal before a ready replay or a replacement request can enter the queue.
        private bool RemovePermissionLocked(PendingPermission pending, string? dismissal)
        {
            _permissions.Remove(pending.NativeId);
            _pendingBytes -= pending.Bytes;
            return dismissal != null && EnqueueLocked(new UiMessage(UiMessageTypes.PermissionDismiss,
                new DismissPayload { RequestId = pending.Message.Payload.GetString("requestId")!, Reason = dismissal }), UiDelivery.State);
        }

        private void RemoveDialog(string requestId, PendingDialog pending)
        {
            var removed = false;
            lock (_lock)
            {
                if (_dialogs.TryGetValue(requestId, out var current) && ReferenceEquals(current, pending))
                {
                    _dialogs.Remove(requestId);
                    _pendingBytes -= pending.Bytes;
                    removed = true;
                }
            }

            if (removed) RaisePendingRequestsChanged();
        }

        /// <summary>
        /// An approval or question was added or left the pending table (<see cref="PendingRequestCount"/> changed): a conversation that is not
        /// on screen tells the tab strip that it waits for the user. Raised outside the lock; a handler never runs under it.
        /// </summary>
        public event EventHandler? PendingRequestsChanged;

        private void RaisePendingRequestsChanged()
        {
            try { PendingRequestsChanged?.Invoke(this, EventArgs.Empty); }
            catch (Exception ex) { _logger.Warn("A pending request observer failed: " + ex.Message); }
        }

        // ---- UI → host -------------------------------------------------------------------------------------------

        private void OnMessageReceived(object? sender, UiMessage message)
        {
            var channel = sender as IUiChannel;
            lock (_lock)
            {
                if (channel == null || !ReferenceEquals(_channel, channel))
                {
                    return;
                }
            }

            try
            {
                switch (message.Type)
                {
                    case UiMessageTypes.UiReady:
                        HandleReady(channel);
                        break;
                    case UiMessageTypes.UiLog:
                        HandleLog(message);
                        break;
                    case UiMessageTypes.PermissionRespond:
                        HandlePermissionRespond(message);
                        break;
                    case UiMessageTypes.DialogRespond:
                        HandleDialogRespond(message);
                        break;
                    default:
                        CommandReceived?.Invoke(this, message);
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.Error("Failed to handle the UI message '" + message.Type + "'", ex);
            }
        }

        internal void HandleReady(IUiChannel channel, bool resumeTab = false)
        {
            var replayRequested = resumeTab;
            bool startDrain;
            CancellationTokenSource stale;
            TimeSpan? firstReady = null;
            lock (_lock)
            {
                if (!ReferenceEquals(_channel, channel))
                {
                    return;
                }

                resumeTab &= _hasBeenReady;
                _hasBeenReady = true;
                _ready = true;
                if (_awaitingFirstReady)
                {
                    _awaitingFirstReady = false;
                    if (!resumeTab)
                        firstReady = TimeSpan.FromTicks((long)((Stopwatch.GetTimestamp() - _attachedAt) * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency)));
                }
                // A ready handshake replaces the delivery epoch, including any blocked old drain.
                var lostDelivery = _deliveryFailed;
                _deliveryFailed = false;
                stale = NextGenerationLocked();
                if (resumeTab) _statePostedDuringResume = new HashSet<string>(StringComparer.Ordinal);
                _draining = false;
                ClearOutboxLocked();
                if (lostDelivery)
                {
                    AppendOutboxLocked(new UiMessage(UiMessageTypes.Error, new
                    {
                        code = "ui_delivery_failed", message = PompLanguage.Pick("채팅 전달에 실패했어요. 대기 중이던 승인은 거부되었어요.", "Chat delivery failed. Pending approvals were denied."), retryable = false,
                    }));
                }

                var snapshot = SnapshotProvider?.Invoke(resumeTab);
                string? session = null;
                if (snapshot != null)
                {
                    foreach (var message in snapshot)
                    {
                        if (message.Type == UiMessageTypes.SessionInfo) session = message.Payload.GetString("sessionId");
                        AppendOutboxLocked(message);
                    }
                }

                // The page kept this conversation's side question; what happened to it meanwhile is only here.
                SideQuestionOwnerLocked(session);
                if (_btwRecord != null) AppendOutboxLocked(new UiMessage(UiMessageTypes.BtwRecord, new JObject { ["record"] = _btwRecord.DeepClone() }));
                if (_btwReply != null) AppendOutboxLocked(_btwReply);

                if (replayRequested || _transcript.Count > 0 || OlderCursorLocked() > 0 || _olderDropped > 0) AppendReplayLocked(session);

                // Only questions someone still waits for: a finished waiter removes its entry right after, without another dismissal.
                var pending = new List<KeyValuePair<long, UiMessage>>();
                foreach (var permission in _permissions.Values)
                {
                    if (permission.IsLive)
                    {
                        pending.Add(new KeyValuePair<long, UiMessage>(permission.Sequence, permission.Message));
                    }
                }

                foreach (var dialog in _dialogs.Values)
                {
                    if (!dialog.Completion.Task.IsCompleted)
                    {
                        pending.Add(new KeyValuePair<long, UiMessage>(dialog.Sequence, dialog.Message));
                    }
                }

                pending.Sort((a, b) => a.Key.CompareTo(b.Key));
                foreach (var item in pending)
                {
                    AppendOutboxLocked(item.Value);
                }

                // Never chat/* here: those posted before ready are part of the replayed transcript above.
                for (int i = 0; i < _preReady.Count; i++)
                    AppendOutboxLocked(_preReady[i]);

                _preReady.Clear();
                _preReadyBytes = 0;
                // Disk-backed panels and VS probes must not contend with replay or its pending approvals on the UI thread.
                if (resumeTab) _resumePanelsAfter = _outboxTail;
                startDrain = !_draining && _outboxTail != null;
                if (startDrain)
                {
                    _draining = true;
                }
            }

            // Synchronously, before the channel posts anything else: an old epoch's message that reaches it late is skipped.
            CancelGeneration(stale);
            if (startDrain)
            {
                StartDrain();
            }

            if (!resumeTab) NotifyReady(firstReady, resumeTab: false);
        }

        /// <summary>
        /// The session's transcript again (a reloaded page starts empty; a recovered one rebuilds after replayBegin), then where the page can ask
        /// for what came before. Only the log tail can still grow. Sealed frames need no copy or re-serialization under this lock.
        /// </summary>
        private void AppendReplayLocked(string? sessionId)
        {
            AppendOutboxLocked(new UiMessage(UiMessageTypes.ChatReplayBegin, new ChatReplayBeginPayload { Truncated = _olderDropped > 0 }));
            for (int i = 0; i < _transcript.Count; i++)
            {
                var tail = i == _transcript.Count - 1;
                AppendOutboxLocked(tail ? Clone(_transcript[i]) : _transcript[i], _transcriptSizes[i], replay: true);
            }

            var cursor = OlderCursorLocked();
            if (cursor > 0 && !string.IsNullOrEmpty(sessionId))
                AppendOutboxLocked(new UiMessage(UiMessageTypes.ChatOlderHistory, new { sessionId, cursor, remaining = cursor }));
            AppendOutboxLocked(new UiMessage(UiMessageTypes.ChatReplayEnd, new JObject()));
        }

        private void FinishTabResume(long generation)
        {
            try
            {
                if (PanelSnapshotProvider is { } panels)
                {
                    using var messages = panels().GetEnumerator();
                    while (true)
                    {
                        lock (_lock) if (generation != _drainGeneration || _deliveryFailed) return;
                        if (!messages.MoveNext()) break; // Build this view outside the journal lock.
                        var message = messages.Current;
                        bool start;
                        lock (_lock)
                        {
                            if (generation != _drainGeneration || _deliveryFailed) return;
                            if (_statePostedDuringResume!.Contains(message.Type)) continue; // The live update wins.
                            start = EnqueueLocked(message, UiDelivery.State);
                        }
                        if (start) StartDrain();
                    }
                }
            }
            catch (Exception ex) { _logger.Warn("Restoring the conversation's panels failed: " + ex.Message); }
            finally
            {
                lock (_lock) if (generation == _drainGeneration) _statePostedDuringResume = null;
            }
            lock (_lock) if (generation != _drainGeneration || _deliveryFailed) return;
            NotifyReady(null, resumeTab: true); // Same page: no first-render metric, workspace code-index capture or engine warm-up.
        }

        private void NotifyReady(TimeSpan? firstReady, bool resumeTab)
        {
            try
            {
                Ready?.Invoke(this, resumeTab);
            }
            catch (Exception ex)
            {
                _logger.Warn("A ready handler failed: " + ex.Message);
            }

            if (firstReady.HasValue)
            {
                try
                {
                    PageReady?.Invoke(this, firstReady.Value);
                }
                catch (Exception ex)
                {
                    _logger.Warn("A page-ready handler failed: " + ex.Message);
                }
            }
        }

        /// <summary>Starts a new delivery epoch (lock held). Cancel the returned source of the old epoch once the lock is released.</summary>
        private CancellationTokenSource NextGenerationLocked()
        {
            _drainGeneration++;
            _statePostedDuringResume = null;
            _resumePanelsAfter = null;
            var stale = _generationCts;
            _generationCts = new CancellationTokenSource();
            return stale;
        }

        private void CancelGeneration(CancellationTokenSource stale)
        {
            try
            {
                stale.Cancel();
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                _logger.Debug("Cancelling an old UI delivery epoch failed: " + ex.Message);
            }
        }

        private void HandleLog(UiMessage message)
        {
            var log = message.PayloadAs<UiLogPayload>();
            if (log == null)
            {
                return;
            }

            PompLogLevel level;
            switch ((log.Level ?? "info").ToLowerInvariant())
            {
                case "debug":
                    level = PompLogLevel.Debug;
                    break;
                case "warning":
                case "warn":
                    level = PompLogLevel.Warning;
                    break;
                case "error":
                    level = PompLogLevel.Error;
                    break;
                default:
                    level = PompLogLevel.Info;
                    break;
            }

            _logger.Log(level, "[ui] " + log.Message);
        }

        private PendingPermission? PermissionForPageLocked(string id)
        {
            if (!_scopePermissionIds) return _permissions.TryGetValue(id, out var local) ? local : null;
            foreach (var candidate in _permissions.Values)
                if (candidate.ApprovalId == id) return candidate;
            return null;
        }

        /// <summary>
        /// The user's answer to a request of this conversation, also when another conversation is on the page by now: the owner of the
        /// page has matched the request to this conversation. An answered or withdrawn request ignores it.
        /// </summary>
        internal void HandleAnswer(UiMessage message)
        {
            try
            {
                if (message.Type == UiMessageTypes.PermissionRespond) HandlePermissionRespond(message);
                else if (message.Type == UiMessageTypes.DialogRespond) HandleDialogRespond(message);
            }
            catch (Exception ex) { _logger.Error("Failed to handle the UI message '" + message.Type + "'", ex); }
        }

        private void HandlePermissionRespond(UiMessage message)
        {
            var id = message.Payload.GetString("requestId");
            if (string.IsNullOrEmpty(id)) return;
            lock (_lock)
            {
                var pending = PermissionForPageLocked(id!);
                if (pending == null || !pending.IsLive || !pending.Completion.TrySetResult(PermissionAnswer(pending, message.Payload))) return;
                RemovePermissionLocked(pending, null);
            }
            RaisePendingRequestsChanged();
        }

        // The session predicate reads only ownership state, in the same hub → session lock order as a ready snapshot.
        // Taking the registration and completing its asynchronous waiter is one operation for both answering surfaces.
        internal string? HandleRelayApproval(string approvalId, Func<string, bool> ownsTurn, JObject args, out JObject? permission)
        {
            permission = null;
            var action = args.GetString("action");
            bool drain;
            lock (_lock)
            {
                var turn = _requestTurn?.Invoke();
                if (turn == null || FirstPermissionLocked(turn) is not PendingPermission pending ||
                    pending.ApprovalId != approvalId || !ownsTurn(turn)) return "stale";
                if (action == "inspect")
                {
                    permission = (JObject)pending.Message.Payload!.DeepClone();
                    permission["requestId"] = approvalId;
                    // Cancellation/timeout is owned by the gate. Never restart its countdown on inspection.
                    permission.Remove("timeoutMs");
                    return null;
                }
                if (action != "respond") return "invalidAction";
                var answer = PermissionAnswer(pending, args);
                if (answer.SystemReason != null) return "invalidDecision";
                if (!pending.IsLive || !pending.Completion.TrySetResult(answer)) return "stale";
                drain = RemovePermissionLocked(pending, "answered");
            }
            if (drain) StartDrain();
            RaisePendingRequestsChanged();
            return null;
        }

        /// <summary>A dialog only a person in VS may answer (approval-shaped, or the run is read-only).</summary>
        internal const string RelayDialogInVs = "vsOnly";

        /// <summary>
        /// The oldest open dialog of the current turn, for a remote conversation: with no <paramref name="answer"/> its request (as the page gets
        /// it, without the countdown) in <paramref name="dialog"/>; else answers it like <c>dialog/respond</c> and closes it on the page.
        /// Null when done, <see cref="RelayDialogInVs"/> when it was not opened as remote-answerable (neither read nor answered), else "stale"
        /// (answered, withdrawn, another turn or no longer the oldest).
        /// </summary>
        internal string? HandleRelayDialog(string dialogId, Func<string, bool> ownsTurn, DialogAnswer? answer, out JObject? dialog)
        {
            dialog = null;
            bool drain;
            lock (_lock)
            {
                var turn = _requestTurn?.Invoke();
                if (turn == null || FirstDialogLocked(turn) is not KeyValuePair<string, PendingDialog> first || first.Key != dialogId || !ownsTurn(turn)) return "stale";
                var pending = first.Value;
                if (!pending.RemoteAnswerable) return RelayDialogInVs;
                if (answer == null)
                {
                    dialog = (JObject)pending.Message.Payload!.DeepClone();
                    dialog.Remove("timeoutMs");
                    return null;
                }
                if (!pending.Completion.TrySetResult(answer)) return "stale";
                _dialogs.Remove(dialogId);
                _pendingBytes -= pending.Bytes;
                drain = EnqueueLocked(new UiMessage(UiMessageTypes.DialogDismiss, new DismissPayload { RequestId = dialogId, Reason = "answered" }), UiDelivery.State);
            }
            if (drain) StartDrain();
            RaisePendingRequestsChanged();
            return null;
        }

        private static PermissionResponse PermissionAnswer(PendingPermission pending, JObject? args)
        {
            // Validate before deserialization: missing, numeric and unknown enum values all deny immediately.
            var namedChoice = args.GetString("decision");
            PermissionDecision decision;
            switch (namedChoice)
            {
                case "allow": decision = PermissionDecision.Allow; break;
                case "allowForSession": decision = PermissionDecision.AllowForSession; break;
                case "alwaysAllow": decision = PermissionDecision.AlwaysAllow; break;
                case "deny": decision = PermissionDecision.Deny; break;
                default:
                    return PermissionResponse.DeniedBySystem("The chat UI sent an invalid permission response.");
            }

            if (!pending.CanRemember && (decision == PermissionDecision.AllowForSession || decision == PermissionDecision.AlwaysAllow))
            {
                // The dialog offered no "remember" choice for this request: a remembered answer counts for this call only.
                decision = PermissionDecision.Allow;
            }

            return new PermissionResponse(decision, args.GetString("note"));
        }

        private void HandleDialogRespond(UiMessage message)
        {
            var response = message.PayloadAs<DialogRespondPayload>();
            if (response == null || string.IsNullOrEmpty(response.RequestId))
            {
                return;
            }

            PendingDialog? pending;
            lock (_lock)
            {
                if (_dialogs.TryGetValue(response.RequestId, out pending))
                {
                    _dialogs.Remove(response.RequestId);
                    _pendingBytes -= pending.Bytes;
                }
            }

            if (pending == null)
            {
                _logger.Debug("Ignoring a dialog response for the unknown request '" + response.RequestId + "'.");
                return;
            }

            RaisePendingRequestsChanged();

            pending.Completion.TrySetResult(new DialogAnswer
            {
                Value = response.Value,
                Confirmed = response.Confirmed,
                Cancelled = response.Cancelled == true,
                Data = response.Cancelled == true ? null : response.Data as JObject,
            });
        }

        // ---- outbox ----------------------------------------------------------------------------------------------

        /// <summary>Must be called with the lock held. Returns true when the caller has to start the drain loop.</summary>
        private bool EnqueueLocked(UiMessage message, UiDelivery delivery)
        {
            if (_channel == null || _deliveryFailed) return false;

            var bytes = MessageBytes(message);
            if (!_ready)
            {
                // chat/* messages are replayed from the transcript log on ui/ready, so only the other transcript messages wait here.
                if (delivery == UiDelivery.Transcript && !IsTranscriptMessage(message))
                {
                    if (bytes > MaxMessageBytes || _preReadyBytes + bytes > MaxQueueBytes || _preReady.Count >= MaxPreReadyMessages)
                    {
                        FailDeliveryLocked("The chat page's pre-ready queue overflowed.");
                        return false;
                    }
                    if (_preReady.Count > 0 && TryMerge(_preReady[_preReady.Count - 1], message))
                    {
                        // Charge what the merged message costs now (a replaced tool update may even be smaller than before).
                        var merged = MessageBytes(_preReady[_preReady.Count - 1]);
                        _preReadyBytes += merged - _preReadyTailBytes;
                        _preReadyTailBytes = merged;
                        return false;
                    }
                    _preReady.Add(message);
                    _preReadyBytes += bytes;
                    _preReadyTailBytes = bytes;
                }
                return false;
            }

            if (bytes > MaxMessageBytes || _outboxBytes + bytes > MaxQueueBytes || (_outboxTail != null && _outbox.Count + 1 >= MaxOutboxMessages))
            {
                if (message.Type == UiMessageTypes.ChatToolUpdate || message.Type == UiMessageTypes.ChatNotice)
                {
                    _droppedWhileFull++;
                }
                else
                {
                    FailDeliveryLocked("The chat page's outbound queue overflowed.");
                }
                return false;
            }
            if (TryMerge(_outboxTail, message))
            {
                // Only the tail can grow, so re-measuring it keeps the byte count exact however many updates are folded.
                var merged = MessageBytes(_outboxTail!);
                _outboxBytes += merged - _outboxTailBytes;
                _outboxTailBytes = merged;
                return false;
            }

            AppendOutboxLocked(message, bytes);
            if (_draining)
            {
                return false;
            }

            _draining = true;
            return true;
        }

        private void StartDrain()
        {
            lock (_lock)
            {
                if (_scheduledGeneration == _drainGeneration) return;
                var generation = _drainGeneration;
                _scheduledGeneration = generation;
                Task.Run(() => DrainAsync(generation)).Forget(_logger, "UI outbox");
            }
        }

        private async Task DrainAsync(long generation)
        {
            List<UiMessage>? batch = null;
            while (true)
            {
                UiMessage? message = null;
                bool replay = false;
                bool resumePanels = false;
                bool stalePermission = false;
                IUiChannel? channel = null;
                var epoch = CancellationToken.None;
                int dropped;
                lock (_lock)
                {
                    if (generation != _drainGeneration) return;
                    epoch = _generationCts.Token;
                    dropped = _droppedWhileFull;
                    _droppedWhileFull = 0;
                    if (_outboxTail == null || _channel == null || !_ready)
                    {
                        _draining = false;
                        _scheduledGeneration = -1;
                    }
                    else
                    {
                        if (_outbox.Count != 0)
                        {
                            var entry = _outbox.Dequeue();
                            message = entry.Message;
                            replay = entry.Replay;
                            _outboxBytes -= entry.Bytes;
                            if (replay && _channel is IUiReplayChannel && _outbox.Count > 0 && _outbox.Peek().Replay)
                            {
                                batch ??= new List<UiMessage>(MaxReplayDispatchFrames);
                                batch.Add(message);
                                long bytes = entry.Bytes;
                                while (batch.Count < MaxReplayDispatchFrames && _outbox.Count > 0)
                                {
                                    var next = _outbox.Peek();
                                    if (!next.Replay || bytes + next.Bytes > MaxReplayDispatchBytes) break;
                                    _outbox.Dequeue();
                                    batch.Add(next.Message);
                                    bytes += next.Bytes;
                                    _outboxBytes -= next.Bytes;
                                }
                            }
                        }
                        else
                        {
                            message = _outboxTail;
                            replay = _outboxTailReplay;
                            _outboxBytes = 0;
                            _outboxTail = null;
                            _outboxTailBytes = 0;
                        }

                        channel = _channel;
                        if (message.Type == UiMessageTypes.PermissionRequest)
                        {
                            var pending = PermissionForPageLocked(message.Payload.GetString("requestId")!);
                            stalePermission = pending == null || !pending.IsLive || !ReferenceEquals(pending.Message, message);
                        }
                        if (ReferenceEquals(message, _resumePanelsAfter))
                        {
                            resumePanels = true;
                            _resumePanelsAfter = null;
                        }
                    }
                }

                if (dropped > 0)
                {
                    _logger.Warn(dropped + " progress/notice message(s) for the chat page were dropped because it was not keeping up.");
                }

                if (message == null || channel == null)
                {
                    return;
                }

                try
                {
                    if (!stalePermission)
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(epoch);
                        deadline.CancelAfter(TimeSpan.FromSeconds(30));
                        if (batch != null && batch.Count != 0)
                        {
                            await ((IUiReplayChannel)channel).PostReplayAsync(batch, deadline.Token).WithCancellation(deadline.Token).ConfigureAwait(false);
                            batch.Clear();
                        }
                        else await channel.PostAsync(replay ? Clone(message) : message, deadline.Token).WithCancellation(deadline.Token).ConfigureAwait(false);
                    }
                    if (resumePanels) Task.Run(() => FinishTabResume(generation)).Forget(_logger, "restore conversation panels");
                }
                catch (OperationCanceledException) when (epoch.IsCancellationRequested)
                {
                    // The epoch ended (ready, re-attach, detach): its messages are replaced by the next epoch's snapshot.
                    return;
                }
                catch (Exception ex)
                {
                    _logger.Warn("Posting '" + message.Type + "' to the UI failed: " + ex.Message);
                    lock (_lock)
                    {
                        if (generation == _drainGeneration && ReferenceEquals(channel, _channel))
                        {
                            FailDeliveryLocked("The chat channel failed; pending approvals were denied.");
                            _draining = false;
                            _scheduledGeneration = -1;
                        }
                    }
                    return;
                }
            }
        }

        private void AppendOutboxLocked(UiMessage message) => AppendOutboxLocked(message, MessageBytes(message));

        private void AppendOutboxLocked(UiMessage message, long bytes, bool replay = false)
        {
            if (_deliveryFailed) return;
            if (bytes > MaxMessageBytes || _outboxBytes + bytes > MaxQueueBytes || (_outboxTail != null && _outbox.Count + 1 >= MaxOutboxMessages))
            {
                FailDeliveryLocked("The chat page's outbound queue overflowed.");
                return;
            }
            if (_outboxTail != null) _outbox.Enqueue((_outboxTail, _outboxTailBytes, _outboxTailReplay));
            _outboxBytes += bytes;
            _outboxTail = message;
            _outboxTailReplay = replay;
            _outboxTailBytes = bytes;
        }

        private void ClearOutboxLocked()
        {
            _outbox.Clear();
            _outboxTail = null;
            _outboxBytes = 0;
            _outboxTailBytes = 0;
        }

        private static long MessageBytes(UiMessage message) =>
            System.Text.Encoding.UTF8.GetByteCount(Pomp.Json.PompJson.Serialize(message));

        private bool CanAcceptPendingLocked(long bytes) =>
            !_deliveryFailed
            && _permissions.Count + _dialogs.Count < MaxPendingRequests
            && bytes <= MaxMessageBytes
            && _pendingBytes + bytes <= MaxPendingBytes;

        private void FailDeliveryLocked(string reason)
        {
            if (_deliveryFailed) return;
            _deliveryFailed = true;
            ClearOutboxLocked();
            _preReady.Clear();
            _preReadyBytes = 0;
            // These completion sources run continuations asynchronously, so no caller code executes under the lock.
            foreach (var pending in _permissions.Values) pending.Completion.TrySetResult(PermissionResponse.DeniedBySystem(reason));
            foreach (var pending in _dialogs.Values) pending.Completion.TrySetResult(new DialogAnswer { Cancelled = true });
            _permissions.Clear();
            _dialogs.Clear();
            _pendingBytes = 0;
            var error = new UiMessage(UiMessageTypes.Error, new { code = "ui_delivery_failed", message = reason + " Reload the chat page; the transcript may be incomplete.", retryable = false });
            _outboxTail = error;
            _outboxTailReplay = false;
            _outboxBytes = MessageBytes(error);
            _outboxTailBytes = _outboxBytes;
            Task.Run(() => { _logger.Warn(reason); RaisePendingRequestsChanged(); }).Forget(_logger, "UI delivery failure");
            if (_ready && !_draining)
            {
                _draining = true;
                var generation = _drainGeneration;
                _scheduledGeneration = generation;
                Task.Run(() => DrainAsync(generation)).Forget(_logger, "UI failure notification");
            }
        }

        /// <summary>
        /// Folds <paramref name="next"/> into <paramref name="queued"/> (a message not yet handed to the channel) when that keeps
        /// the page's result identical: text of the same assistant message and kind is appended, a tool's progress text replaced.
        /// </summary>
        private static bool TryMerge(UiMessage? queued, UiMessage next)
        {
            if (queued == null || queued.Type != next.Type || queued.Payload == null || next.Payload == null)
            {
                return false;
            }

            switch (next.Type)
            {
                case UiMessageTypes.ChatAssistantDelta:
                    if ((string?)queued.Payload["messageId"] != (string?)next.Payload["messageId"] || (string?)queued.Payload["kind"] != (string?)next.Payload["kind"])
                    {
                        return false;
                    }

                    if (((string?)queued.Payload["delta"] ?? string.Empty).Length + ((string?)next.Payload["delta"] ?? string.Empty).Length > MaxMergedCharacters) return false;
                    queued.Payload["delta"] = (string?)queued.Payload["delta"] + (string?)next.Payload["delta"];
                    return true;
                case UiMessageTypes.ChatToolUpdate:
                    if ((string?)queued.Payload["toolCallId"] != (string?)next.Payload["toolCallId"])
                    {
                        return false;
                    }

                    queued.Payload["text"] = next.Payload["text"]?.DeepClone();
                    return true;
                case UiMessageTypes.UltraWorkerDelta:
                    if (!SameWorkerTask(queued.Payload, next.Payload) || (string?)queued.Payload["messageId"] != (string?)next.Payload["messageId"]
                        || (string?)queued.Payload["deltaKind"] != (string?)next.Payload["deltaKind"])
                    {
                        return false;
                    }

                    if (((string?)queued.Payload["delta"] ?? string.Empty).Length + ((string?)next.Payload["delta"] ?? string.Empty).Length > MaxMergedCharacters) return false;
                    queued.Payload["delta"] = (string?)queued.Payload["delta"] + (string?)next.Payload["delta"];
                    MergeWorkerProgress(queued.Payload, next.Payload);
                    return true;
                case UiMessageTypes.UltraWorkerUpdate:
                    var kind = (string?)next.Payload["kind"];
                    if ((string?)queued.Payload["kind"] != kind || !SameWorkerTask(queued.Payload, next.Payload)) return false;
                    switch (kind)
                    {
                        case "toolUpdate" when (string?)queued.Payload["toolCallId"] == (string?)next.Payload["toolCallId"]:
                            queued.Payload["text"] = next.Payload["text"]?.DeepClone();
                            break;
                        case "status" when (string?)queued.Payload["status"] == (string?)next.Payload["status"]:
                            break;
                        default:
                            return false;
                    }

                    MergeWorkerProgress(queued.Payload, next.Payload);
                    return true;
                default:
                    return false;
            }
        }

        private static bool SameWorkerTask(JToken queued, JToken next) =>
            (string?)queued["taskId"] == (string?)next["taskId"] && (string?)queued["sessionId"] == (string?)next["sessionId"];

        private static void MergeWorkerProgress(JToken queued, JToken next)
        {
            if ((string?)next["progressText"] is string progress) queued["progressText"] = progress;
            if ((long?)next["tokens"] is long tokens) queued["tokens"] = tokens;
        }

        private sealed class PendingPermission
        {
            private readonly CancellationToken _cancellation;
            private readonly long _expires;
            public PendingPermission(UiMessage message, string nativeId, string approvalId, bool canRemember, CancellationToken cancellation, int? timeoutMs)
            {
                Message = message;
                CanRemember = canRemember;
                NativeId = nativeId;
                ApprovalId = approvalId;
                _cancellation = cancellation;
                _expires = timeoutMs is int ms && ms > 0 ? Stopwatch.GetTimestamp() + (long)(ms * (Stopwatch.Frequency / 1000d)) : long.MaxValue;
            }

            public UiMessage Message { get; }
            public string NativeId { get; }
            public string ApprovalId { get; }
            public bool IsLive => !_cancellation.IsCancellationRequested && !Completion.Task.IsCompleted &&
                (_expires == long.MaxValue || Stopwatch.GetTimestamp() < _expires);

            public bool CanRemember { get; }
            public string? Turn { get; set; }
            public string? RelayTool { get; set; }

            public long Sequence { get; set; }

            /// <summary>Serialized UTF-8 size, counted against the pending budget while the request is in the table.</summary>
            public long Bytes { get; set; }

            public TaskCompletionSource<PermissionResponse> Completion { get; } =
                new TaskCompletionSource<PermissionResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class PendingDialog
        {
            public PendingDialog(UiMessage message)
            {
                Message = message;
            }

            public UiMessage Message { get; }
            public string? Turn { get; set; }

            /// <summary>A plain question a messenger may answer; host-local, never sent to the page.</summary>
            public bool RemoteAnswerable { get; set; }

            public long Sequence { get; set; }

            /// <summary>Serialized UTF-8 size, counted against the pending budget while the dialog is in the table.</summary>
            public long Bytes { get; set; }

            public TaskCompletionSource<DialogAnswer> Completion { get; } =
                new TaskCompletionSource<DialogAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
