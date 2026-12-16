using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Hosting;

namespace Pomp.Features.RemoteChannels.Adapters
{
    /// <summary>
    /// One Matrix account: <c>/sync</c> long polling (its own HTTP client, so sends never wait behind the poll) for room messages
    /// and invites, <c>m.room.message</c> events with HTML from the Markdown for answers, <c>m.replace</c> for edits, the media
    /// repository for files. Direct chats are the rooms the bot's <c>m.direct</c> account data or an <c>is_direct</c> invite names,
    /// with that one partner; the sync position and the direct rooms survive restarts in the state folder, and the first start
    /// skips the backlog. End-to-end encrypted rooms cannot be read.
    /// </summary>
    internal sealed class MatrixChannelAdapter : IRemoteChannelAdapter, IRemoteChannelTester
    {
        public const string HomeserverUrlKey = "homeserverUrl";
        public const string AccessTokenKey = "accessToken";
        public const string AutoJoinKey = "autoJoin";
        public const string JoinDirect = "direct";
        public const string JoinAll = "all";
        public const string JoinOff = "off";
        internal const string SyncFileName = "matrix-sync.json";
        internal const string RoomsFileName = "matrix-rooms.json";

        private const int MaxRetries = 2;
        private const int MaxRemembered = 500;
        private const int SyncTimeoutMs = 30000;
        private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(10);
        private static readonly string[] TextTypes = { "m.text", "m.notice", "m.emote" };
        private static readonly string[] FileTypes = { "m.file", "m.image", "m.video", "m.audio" };

        private readonly RemoteChannelContext _context;
        private readonly IPompLogger _log;
        private readonly HttpClient _http = ChannelHttp.Create(TimeSpan.FromSeconds(120));
        // The long poll holds a connection for 30 s; .NET Framework allows two per host and handler, so it gets its own.
        private readonly HttpClient _syncHttp = ChannelHttp.Create(TimeSpan.FromSeconds(90));
        private readonly object _gate = new object();
        private readonly HashSet<string> _sent = new HashSet<string>(StringComparer.Ordinal);
        private readonly Queue<string> _sentOrder = new Queue<string>();
        private readonly List<string> _encryptedRooms = new List<string>();
        // Start and sync loop only.
        private readonly Dictionary<string, RoomInfo> _rooms = new Dictionary<string, RoomInfo>(StringComparer.Ordinal);
        private readonly HashSet<string> _joinAttempted = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _direct = new Dictionary<string, string>(StringComparer.Ordinal);

        private IRemoteChannelSink? _sink;
        private CancellationTokenSource? _stop;
        private Task? _loop;
        private string _base = "";
        private string _token = "";
        private string _userId = "";
        private string _join = JoinDirect;
        private Regex? _userMention;
        private Regex? _namePrefix;
        private string? _since;
        private long _transaction;

        public MatrixChannelAdapter(RemoteChannelContext context)
        {
            _context = context;
            _log = context.Logger;
        }

        /// <summary>The first retry delay after a failed sync (tests shorten it).</summary>
        internal TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(1);

        public static ChannelCapabilities Capabilities() => new ChannelCapabilities
        {
            Buttons = false,
            Edit = true,
            Threads = true,
            Attachments = true,
            Approvals = false,
            MaxMessageLength = 8000,
            Markup = ChannelMarkup.Markdown,
        };

        /// <summary>The join mode: <see cref="JoinDirect"/> (also for empty or the older "true"), <see cref="JoinAll"/>, <see cref="JoinOff"/> (also "false").</summary>
        internal static string JoinMode(string value) => value.Trim().ToLowerInvariant() switch
        {
            JoinAll => JoinAll,
            JoinOff => JoinOff,
            "false" => JoinOff,
            _ => JoinDirect,
        };

        public async Task<string?> TestAsync(CancellationToken cancellationToken)
        {
            Configure();
            var whoami = await CallAsync(HttpMethod.Get, "/_matrix/client/v3/account/whoami", null, cancellationToken).ConfigureAwait(false);
            var userId = (string?)whoami["user_id"];
            if (string.IsNullOrEmpty(userId)) throw new RemoteChannelException(Failed(200, "whoami"));
            return userId;
        }

        public async Task StartAsync(IRemoteChannelSink sink, CancellationToken cancellationToken)
        {
            var stop = new CancellationTokenSource();
            lock (_gate)
            {
                if (_stop != null) throw new InvalidOperationException("The adapter was already started.");
                _stop = stop;
                _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            }
            Configure();

            sink.SetState(ChannelState.Connecting);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop.Token);
            var whoami = await CallAsync(HttpMethod.Get, "/_matrix/client/v3/account/whoami", null, linked.Token).ConfigureAwait(false);
            _userId = (string?)whoami["user_id"] ?? "";
            if (_userId.Length == 0) throw new RemoteChannelException(Failed(200, "whoami"));
            var displayName = await DisplayNameAsync(linked.Token).ConfigureAwait(false);
            // The user id is unambiguous anywhere; the display name only as a leading "name:", "name," or "@name".
            _userMention = new Regex(@"(?<![\w@])" + Regex.Escape(_userId) + @"(?![\w-]|[.:][\w-])[:,]?[ \t]?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            _namePrefix = displayName == null ? null : new Regex(
                @"^\s*(?:@" + Regex.Escape(displayName) + @"(?![\w-])[:,]?|" + Regex.Escape(displayName) + @"[:,])[ \t]*",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            sink.SetIdentity(_userId);

            LoadRooms();
            await LoadDirectAccountDataAsync(linked.Token).ConfigureAwait(false);
            _since = LoadSince();
            if (_since == null)
            {
                // First start: remember where the timeline is now; messages from before POMP was connected are not answered.
                var initial = await SyncAsync(null, 0, Filter(1), linked.Token).ConfigureAwait(false);
                await ProcessAsync(initial, true, linked.Token).ConfigureAwait(false);
                Advance((string?)initial["next_batch"]);
            }
            sink.SetState(ChannelState.Connected, EncryptedDetail());
            lock (_gate) _loop = Task.Run(() => RunAsync(stop.Token));
        }

        public async Task<string?> SendAsync(ChannelOutbound message, CancellationToken cancellationToken)
        {
            string? id = null;
            if (message.Text.Length > 0 || message.File == null)
            {
                var content = TextContent(message.Text, message.Markup, "");
                Relate(content, message);
                id = await SendEventAsync(message.RoomId, content, cancellationToken).ConfigureAwait(false);
            }
            if (message.File != null)
            {
                var file = message.File;
                var name = string.IsNullOrEmpty(file.Name) ? "file" : file.Name;
                var uri = await UploadAsync(name, file, cancellationToken).ConfigureAwait(false);
                var content = new JObject
                {
                    ["msgtype"] = "m.file",
                    ["body"] = name,
                    ["filename"] = name,
                    ["url"] = uri,
                    ["info"] = new JObject { ["mimetype"] = file.MediaType, ["size"] = file.Content.Length },
                    ["m.mentions"] = new JObject(),
                };
                Relate(content, message);
                var fileId = await SendEventAsync(message.RoomId, content, cancellationToken).ConfigureAwait(false);
                id ??= fileId;
            }
            return id;
        }

        public async Task EditAsync(string messageId, ChannelOutbound message, CancellationToken cancellationToken)
        {
            var content = TextContent(message.Text, message.Markup, "* ");
            content["m.new_content"] = TextContent(message.Text, message.Markup, "");
            content["m.relates_to"] = new JObject { ["rel_type"] = "m.replace", ["event_id"] = messageId };
            await SendEventAsync(message.RoomId, content, cancellationToken).ConfigureAwait(false);
        }

        public Task<string?> AskAsync(ChannelPrompt prompt, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Matrix shows approvals as text.");

        public async Task StopAsync()
        {
            CancellationTokenSource? stop;
            Task? loop;
            lock (_gate)
            {
                stop = _stop;
                loop = _loop;
            }
            if (stop == null) return;
            try { stop.Cancel(); }
            catch (ObjectDisposedException) { }
            if (loop != null) await Task.WhenAny(loop, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        }

        public void Dispose()
        {
            CancellationTokenSource? stop;
            lock (_gate) stop = _stop;
            try { stop?.Cancel(); }
            catch (ObjectDisposedException) { }
            _http.Dispose();
            _syncHttp.Dispose();
        }

        internal static string ParseServer(string value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.Host.Length == 0)
                throw new RemoteChannelFatalException(PompLanguage.IsKorean ? "Matrix 홈서버 주소가 올바르지 않아요(https://…)." : "The Matrix homeserver URL is not valid (https://…).");
            return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        }

        private void Configure()
        {
            _base = ParseServer(_context.Value(HomeserverUrlKey));
            _token = _context.Value(AccessTokenKey);
            if (_token.Length == 0) throw new RemoteChannelFatalException(PompLanguage.IsKorean ? "Matrix 액세스 토큰이 없어요." : "The Matrix access token is missing.");
            _join = JoinMode(_context.Value(AutoJoinKey, JoinDirect));
        }

        /// <summary>A text message: <paramref name="text"/> as the plain body, and as HTML when it is Markdown; never notifies anyone.</summary>
        private static JObject TextContent(string text, string markup, string prefix)
        {
            var content = new JObject { ["msgtype"] = "m.text", ["body"] = prefix + text };
            if (markup == ChannelMarkup.Markdown)
            {
                content["format"] = "org.matrix.custom.html";
                content["formatted_body"] = prefix + MatrixMarkdown.ToHtml(text);
            }
            // An answer quoting @room or a user id must not notify the room or that user.
            content["m.mentions"] = new JObject();
            return content;
        }

        private async Task RunAsync(CancellationToken cancellationToken)
        {
            var backoff = new ChannelBackoff(ReconnectDelay);
            var reconnecting = false;
            while (!cancellationToken.IsCancellationRequested)
            {
                JObject batch;
                // No position (first start, or the server refused the saved one): skip the backlog again.
                var initial = _since == null;
                try
                {
                    batch = initial
                        ? await SyncAsync(null, 0, Filter(1), cancellationToken).ConfigureAwait(false)
                        : await SyncAsync(_since, SyncTimeoutMs, Filter(50), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (RemoteChannelFatalException ex)
                {
                    _log.Warn("Matrix: " + ex.Message);
                    _sink?.SetState(ChannelState.Error, ex.Message);
                    return;
                }
                catch (Exception ex)
                {
                    if (!initial && ex is MatrixRequestException refused && refused.Status >= 400 && refused.Status < 500 && refused.Status != 429)
                    {
                        _log.Warn("Matrix: the homeserver refused the saved sync position (" + ex.Message + "); starting from now.");
                        _since = null;
                    }
                    else
                    {
                        _log.Warn("Matrix: sync failed: " + ex.Message);
                        reconnecting = true;
                        _sink?.SetState(ChannelState.Reconnecting, ex.Message);
                    }
                    try { await Task.Delay(backoff.Next(), cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }
                if (reconnecting)
                {
                    reconnecting = false;
                    _sink?.SetState(ChannelState.Connected, EncryptedDetail());
                }
                // Only a position the server accepted ends a failure streak (a refused one must not loop without delay).
                if (!initial) backoff.Reset();
                try
                {
                    await ProcessAsync(batch, initial, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // A malformed batch is skipped rather than fetched again forever.
                    _log.Warn("Matrix: a sync batch could not be read: " + ex.Message);
                }
                Advance((string?)batch["next_batch"]);
            }
        }

        private Task<JObject> SyncAsync(string? since, int timeoutMs, string filter, CancellationToken cancellationToken)
        {
            var query = "timeout=" + timeoutMs.ToString(CultureInfo.InvariantCulture) + "&filter=" + Uri.EscapeDataString(filter);
            if (since != null) query += "&since=" + Uri.EscapeDataString(since);
            return CallAsync(HttpMethod.Get, "/_matrix/client/v3/sync?" + query, null, cancellationToken, _syncHttp);
        }

        /// <summary>Only what the adapter reads: messages, encrypted events, room names, members (lazily loaded) and m.direct.</summary>
        private static string Filter(int timelineLimit)
        {
            var none = new JObject { ["not_types"] = new JArray("*") };
            return new JObject
            {
                ["presence"] = none.DeepClone(),
                ["account_data"] = new JObject { ["types"] = new JArray("m.direct") },
                ["room"] = new JObject
                {
                    ["account_data"] = none.DeepClone(),
                    ["ephemeral"] = none.DeepClone(),
                    ["state"] = new JObject { ["types"] = new JArray("m.room.member", "m.room.name"), ["lazy_load_members"] = true },
                    ["timeline"] = new JObject
                    {
                        ["limit"] = timelineLimit,
                        ["types"] = new JArray("m.room.message", "m.room.encrypted", "m.room.member", "m.room.name"),
                    },
                },
            }.ToString(Formatting.None);
        }

        private void Advance(string? nextBatch)
        {
            if (string.IsNullOrEmpty(nextBatch) || string.Equals(nextBatch, _since, StringComparison.Ordinal)) return;
            _since = nextBatch;
            WriteState(SyncFileName, new JObject { ["since"] = nextBatch });
        }

        private string? LoadSince()
        {
            var since = (string?)ReadState(SyncFileName)?["since"];
            return string.IsNullOrEmpty(since) ? null : since;
        }

        private void LoadRooms()
        {
            if (!(ReadState(RoomsFileName)?["direct"] is JObject direct)) return;
            foreach (var room in direct.Properties())
                if (room.Value.Type == JTokenType.String) _direct[room.Name] = (string)room.Value!;
        }

        private void SaveRooms()
        {
            var direct = new JObject();
            foreach (var room in _direct) direct[room.Key] = room.Value;
            WriteState(RoomsFileName, new JObject { ["direct"] = direct });
        }

        /// <summary>The bot's m.direct account data (user → rooms): who each direct room is with.</summary>
        private async Task LoadDirectAccountDataAsync(CancellationToken cancellationToken)
        {
            try
            {
                var content = await CallAsync(HttpMethod.Get, "/_matrix/client/v3/user/" + Uri.EscapeDataString(_userId) + "/account_data/m.direct", null, cancellationToken).ConfigureAwait(false);
                MergeDirect(content);
            }
            catch (MatrixRequestException ex) when (ex.Status == 404)
            {
                // No direct chats recorded for the bot.
            }
            catch (Exception ex) when (!(ex is RemoteChannelFatalException) && !cancellationToken.IsCancellationRequested)
            {
                _log.Debug("Matrix: the bot's direct chats are unavailable: " + ex.Message);
            }
        }

        private void MergeDirect(JObject content)
        {
            var changed = false;
            foreach (var user in content.Properties())
            {
                if (!(user.Value is JArray rooms)) continue;
                foreach (var room in rooms)
                {
                    if (room.Type != JTokenType.String) continue;
                    var roomId = (string)room!;
                    if (_direct.TryGetValue(roomId, out var known) && known == user.Name) continue;
                    _direct[roomId] = user.Name;
                    changed = true;
                }
            }
            if (changed) SaveRooms();
        }

        /// <summary>A state file of this account on this homeserver, or null (missing, unreadable, or another account's).</summary>
        private JObject? ReadState(string fileName)
        {
            var path = StatePath(fileName);
            if (path == null || !File.Exists(path)) return null;
            try
            {
                var saved = JObject.Parse(File.ReadAllText(path));
                if (string.Equals((string?)saved["userId"], _userId, StringComparison.Ordinal) && string.Equals((string?)saved["homeserver"], _base, StringComparison.OrdinalIgnoreCase))
                    return saved;
                _log.Info("Matrix: saved state belongs to another account or homeserver; starting from now.");
                return null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                _log.Warn("Matrix: saved state could not be read: " + ex.Message);
                return null;
            }
        }

        private void WriteState(string fileName, JObject state)
        {
            var path = StatePath(fileName);
            if (path == null) return;
            state["userId"] = _userId;
            state["homeserver"] = _base;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temp = path + ".tmp";
                File.WriteAllText(temp, state.ToString(Formatting.None));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _log.Warn("Matrix: state could not be saved: " + ex.Message);
            }
        }

        private string? StatePath(string fileName) =>
            string.IsNullOrWhiteSpace(_context.StateDirectory) ? null : Path.Combine(_context.StateDirectory, fileName);

        private async Task ProcessAsync(JObject batch, bool initial, CancellationToken cancellationToken)
        {
            if (batch["account_data"]?["events"] is JArray accountData)
            {
                foreach (var ev in accountData.OfType<JObject>())
                    if ((string?)ev["type"] == "m.direct" && ev["content"] is JObject direct) MergeDirect(direct);
            }
            if (!(batch["rooms"] is JObject rooms)) return;
            if (rooms["leave"] is JObject left)
            {
                var changed = false;
                foreach (var room in left.Properties())
                {
                    _rooms.Remove(room.Name);
                    _joinAttempted.Remove(room.Name);
                    changed |= _direct.Remove(room.Name);
                }
                if (changed) SaveRooms();
            }
            if (rooms["invite"] is JObject invited)
            {
                foreach (var room in invited.Properties())
                    await OnInviteAsync(room.Name, room.Value as JObject, cancellationToken).ConfigureAwait(false);
            }
            if (!(rooms["join"] is JObject joined)) return;
            foreach (var entry in joined.Properties())
            {
                if (!(entry.Value is JObject room)) continue;
                var info = Room(entry.Name);
                if (room["state"]?["events"] is JArray state)
                    foreach (var ev in state.OfType<JObject>()) ApplyState(info, ev);
                if (!(room["timeline"]?["events"] is JArray timeline)) continue;
                foreach (var ev in timeline.OfType<JObject>())
                {
                    if (ev["state_key"] != null)
                    {
                        ApplyState(info, ev);
                        continue;
                    }
                    if (initial) continue;
                    try
                    {
                        await OnEventAsync(entry.Name, info, ev, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        _log.Warn("Matrix: an event could not be read: " + ex.Message);
                    }
                }
            }
        }

        /// <summary>
        /// Joins per the join mode: <see cref="JoinDirect"/> only invitations to a direct chat (<c>is_direct</c>), <see cref="JoinAll"/>
        /// every one. A direct chat is remembered with its inviter; the hub's allowlists still decide whom the bot answers.
        /// </summary>
        private async Task OnInviteAsync(string roomId, JObject? invite, CancellationToken cancellationToken)
        {
            if (_join == JoinOff || _joinAttempted.Contains(roomId)) return;
            var mine = (invite?["invite_state"]?["events"] as JArray)?.OfType<JObject>()
                .LastOrDefault(ev => (string?)ev["type"] == "m.room.member" && (string?)ev["state_key"] == _userId);
            var inviter = (string?)mine?["sender"];
            var isDirect = mine?["content"]?["is_direct"]?.Type == JTokenType.Boolean && (bool)mine["content"]!["is_direct"]! && !string.IsNullOrEmpty(inviter);
            if (_join == JoinDirect && !isDirect) return;
            _joinAttempted.Add(roomId);
            try
            {
                await CallAsync(HttpMethod.Post, "/_matrix/client/v3/join/" + Uri.EscapeDataString(roomId), JsonBody(new JObject()), cancellationToken).ConfigureAwait(false);
                _log.Info(isDirect ? "Matrix: joined a direct chat after an invitation." : "Matrix: joined a room after an invitation.");
                if (isDirect)
                {
                    _direct[roomId] = inviter!;
                    SaveRooms();
                }
            }
            catch (Exception ex) when (!(ex is RemoteChannelFatalException) && !cancellationToken.IsCancellationRequested)
            {
                _log.Warn("Matrix: joining an invited room failed: " + ex.Message);
            }
        }

        private RoomInfo Room(string roomId)
        {
            if (!_rooms.TryGetValue(roomId, out var info)) _rooms[roomId] = info = new RoomInfo();
            return info;
        }

        private static void ApplyState(RoomInfo info, JObject ev)
        {
            var type = (string?)ev["type"];
            var content = ev["content"] as JObject;
            if (type == "m.room.name")
            {
                var name = (string?)content?["name"];
                info.Name = string.IsNullOrWhiteSpace(name) ? null : name;
                info.NameKnown = true;
            }
            else if (type == "m.room.member")
            {
                var user = (string?)ev["state_key"];
                if (string.IsNullOrEmpty(user)) return;
                var displayName = (string?)content?["displayname"];
                if ((string?)content?["membership"] == "join") info.Members[user!] = string.IsNullOrWhiteSpace(displayName) ? user! : displayName!;
                else info.Members.Remove(user!);
            }
        }

        private async Task OnEventAsync(string roomId, RoomInfo room, JObject ev, CancellationToken cancellationToken)
        {
            var type = (string?)ev["type"];
            var sender = (string?)ev["sender"] ?? "";
            var eventId = (string?)ev["event_id"] ?? "";
            if (sender.Length == 0 || eventId.Length == 0 || string.Equals(sender, _userId, StringComparison.Ordinal)) return;
            if (type == "m.room.encrypted")
            {
                ReportEncrypted(roomId, room);
                return;
            }
            if (type != "m.room.message" || !(ev["content"] is JObject content)) return;
            if (ev["unsigned"]?["redacted_because"] != null) return;
            var relates = content["m.relates_to"] as JObject;
            if ((string?)relates?["rel_type"] == "m.replace" || content["m.new_content"] != null) return; // edits

            var msgtype = (string?)content["msgtype"];
            var body = (string?)content["body"] ?? "";
            var replyTo = (string?)relates?["m.in_reply_to"]?["event_id"];
            string text;
            IReadOnlyList<ChannelInboundFile> files = Array.Empty<ChannelInboundFile>();
            if (TextTypes.Contains(msgtype))
            {
                text = replyTo != null ? StripReplyFallback(body) : body;
            }
            else if (FileTypes.Contains(msgtype))
            {
                var filename = (string?)content["filename"];
                // A caption is the body when a separate filename is given (Matrix 1.10).
                text = !string.IsNullOrEmpty(filename) && !string.Equals(filename, body, StringComparison.Ordinal) ? body : "";
                var file = InboundFile(string.IsNullOrEmpty(filename) ? body : filename!, content);
                if (file != null) files = new[] { file };
                else if (text.Length == 0) return;
            }
            else
            {
                return;
            }

            var threadId = (string?)relates?["rel_type"] == "m.thread" ? (string?)relates?["event_id"] : null;
            if (string.IsNullOrEmpty(threadId)) threadId = null;
            // Intentional mentions (m.mentions) decide when the client sent them; otherwise the body is read.
            bool mentioned;
            if (content["m.mentions"] is JObject mentions)
                mentioned = mentions["user_ids"] is JArray ids && ids.Any(id => id.Type == JTokenType.String && (string)id! == _userId);
            else
                mentioned = _userMention!.IsMatch(text) || (_namePrefix?.IsMatch(text) ?? false);
            if (mentioned)
            {
                text = _userMention!.Replace(text, "");
                if (_namePrefix != null) text = _namePrefix.Replace(text, "");
            }
            text = text.Trim();
            // A direct chat is one the bot recorded as such, with the one partner it was recorded for; any other room, even with two
            // members, is a room, so the hub's room allowlist applies.
            var direct = _direct.TryGetValue(roomId, out var partner) && string.Equals(partner, sender, StringComparison.Ordinal);
            var addressed = direct || mentioned || IsSent(replyTo) || IsSent(threadId)
                || text.StartsWith("/", StringComparison.Ordinal) || text.StartsWith("!", StringComparison.Ordinal);
            if (addressed) await DescribeAsync(roomId, room, sender, cancellationToken).ConfigureAwait(false);
            var timestamp = ev.Value<long?>("origin_server_ts");

            _sink?.Receive(new ChannelInbound
            {
                Kind = ChannelInboundKind.Message,
                MessageId = eventId,
                RoomId = roomId,
                RoomName = room.Name,
                ThreadId = threadId,
                UserId = sender,
                UserName = room.Members.TryGetValue(sender, out var name) ? name : sender,
                Direct = direct,
                Addressed = addressed,
                Text = text,
                At = timestamp != null ? DateTimeOffset.FromUnixTimeMilliseconds(timestamp.Value) : DateTimeOffset.UtcNow,
                Files = files,
            });
        }

        /// <summary>
        /// The room name and the sender's display name when this run has not seen them (after a restart incremental syncs do not
        /// resend room state). Only for messages the hub will take, each looked up once.
        /// </summary>
        private async Task DescribeAsync(string roomId, RoomInfo room, string sender, CancellationToken cancellationToken)
        {
            var path = "/_matrix/client/v3/rooms/" + Uri.EscapeDataString(roomId) + "/state/";
            if (!room.NameKnown)
            {
                room.NameKnown = true;
                var name = (string?)(await LookupAsync(path + "m.room.name", cancellationToken).ConfigureAwait(false))?["name"];
                if (!string.IsNullOrWhiteSpace(name)) room.Name = name;
            }
            if (!room.Members.ContainsKey(sender))
            {
                var member = await LookupAsync(path + "m.room.member/" + Uri.EscapeDataString(sender), cancellationToken).ConfigureAwait(false);
                var displayName = (string?)member?["displayname"];
                room.Members[sender] = string.IsNullOrWhiteSpace(displayName) ? sender : displayName!;
            }
        }

        /// <summary>A GET that helps describe a message: null when missing, failed or slower than <see cref="LookupTimeout"/>.</summary>
        private async Task<JObject?> LookupAsync(string path, CancellationToken cancellationToken)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(LookupTimeout);
            try
            {
                return await CallAsync(HttpMethod.Get, path, null, limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && !(ex is RemoteChannelFatalException))
            {
                if (!(ex is MatrixRequestException missing && missing.Status == 404))
                    _log.Debug("Matrix: lookup failed: " + (ex is OperationCanceledException ? "timed out" : ex.Message));
                return null;
            }
        }

        private ChannelInboundFile? InboundFile(string name, JObject content)
        {
            // Encrypted attachments carry "file" instead of "url" and cannot be decrypted here.
            var url = (string?)content["url"];
            if (string.IsNullOrEmpty(url) || !url!.StartsWith("mxc://", StringComparison.Ordinal)) return null;
            var rest = url.Substring(6);
            var slash = rest.IndexOf('/');
            if (slash <= 0 || slash == rest.Length - 1) return null;
            var server = rest.Substring(0, slash);
            var mediaId = rest.Substring(slash + 1);
            var mime = (string?)content["info"]?["mimetype"];
            return new ChannelInboundFile
            {
                Name = string.IsNullOrWhiteSpace(name) ? "file-" + mediaId : name,
                MediaType = string.IsNullOrEmpty(mime) ? null : mime,
                Size = content["info"]?.Value<long?>("size"),
                Open = ct => DownloadAsync(server, mediaId, ct),
            };
        }

        private void ReportEncrypted(string roomId, RoomInfo room)
        {
            if (room.EncryptedReported) return;
            room.EncryptedReported = true;
            lock (_gate) _encryptedRooms.Add(room.Name ?? roomId);
            _log.Warn("Matrix: a room is end-to-end encrypted; its messages cannot be read.");
            _sink?.SetState(ChannelState.Connected, EncryptedDetail());
        }

        private string? EncryptedDetail()
        {
            string rooms;
            lock (_gate)
            {
                if (_encryptedRooms.Count == 0) return null;
                rooms = string.Join(", ", _encryptedRooms);
            }
            return PompLanguage.IsKorean ? "암호화된 방의 메시지는 읽을 수 없어요: " + rooms : "Messages in encrypted rooms cannot be read: " + rooms;
        }

        private static string StripReplyFallback(string body)
        {
            if (!body.StartsWith("> ", StringComparison.Ordinal)) return body;
            var lines = body.Split('\n');
            var index = 0;
            while (index < lines.Length && lines[index].StartsWith(">", StringComparison.Ordinal)) index++;
            if (index < lines.Length && lines[index].Trim().Length == 0) index++;
            return string.Join("\n", lines, index, lines.Length - index);
        }

        private static void Relate(JObject content, ChannelOutbound message)
        {
            if (!string.IsNullOrEmpty(message.ThreadId))
            {
                content["m.relates_to"] = new JObject
                {
                    ["rel_type"] = "m.thread",
                    ["event_id"] = message.ThreadId,
                    ["is_falling_back"] = true,
                    ["m.in_reply_to"] = new JObject { ["event_id"] = string.IsNullOrEmpty(message.ReplyTo) ? message.ThreadId : message.ReplyTo },
                };
            }
            else if (!string.IsNullOrEmpty(message.ReplyTo))
            {
                content["m.relates_to"] = new JObject { ["m.in_reply_to"] = new JObject { ["event_id"] = message.ReplyTo } };
            }
        }

        private async Task<string?> SendEventAsync(string roomId, JObject content, CancellationToken cancellationToken)
        {
            var transaction = "pomp" + DateTime.UtcNow.Ticks.ToString("x", CultureInfo.InvariantCulture) + "-" + Interlocked.Increment(ref _transaction).ToString(CultureInfo.InvariantCulture);
            var result = await CallAsync(HttpMethod.Put,
                "/_matrix/client/v3/rooms/" + Uri.EscapeDataString(roomId) + "/send/m.room.message/" + Uri.EscapeDataString(transaction),
                JsonBody(content), cancellationToken).ConfigureAwait(false);
            var id = (string?)result["event_id"];
            if (string.IsNullOrEmpty(id)) return null;
            lock (_gate)
            {
                if (_sent.Add(id!))
                {
                    _sentOrder.Enqueue(id!);
                    if (_sentOrder.Count > MaxRemembered) _sent.Remove(_sentOrder.Dequeue());
                }
            }
            return id;
        }

        private bool IsSent(string? eventId)
        {
            if (string.IsNullOrEmpty(eventId)) return false;
            lock (_gate) return _sent.Contains(eventId!);
        }

        private async Task<string> UploadAsync(string name, ChannelOutboundFile file, CancellationToken cancellationToken)
        {
            var result = await CallAsync(HttpMethod.Post, "/_matrix/media/v3/upload?filename=" + Uri.EscapeDataString(name), () =>
            {
                var content = new ByteArrayContent(file.Content);
                content.Headers.ContentType = MediaTypeHeaderValue.TryParse(file.MediaType, out var type) ? type : new MediaTypeHeaderValue("application/octet-stream");
                return content;
            }, cancellationToken).ConfigureAwait(false);
            var uri = (string?)result["content_uri"];
            if (string.IsNullOrEmpty(uri)) throw new RemoteChannelException(Failed(200, "upload"));
            return uri!;
        }

        private async Task<string?> DisplayNameAsync(CancellationToken cancellationToken)
        {
            try
            {
                var profile = await CallAsync(HttpMethod.Get, "/_matrix/client/v3/profile/" + Uri.EscapeDataString(_userId) + "/displayname", null, cancellationToken).ConfigureAwait(false);
                var name = (string?)profile["displayname"];
                return string.IsNullOrWhiteSpace(name) ? null : name!.Trim();
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && !(ex is RemoteChannelFatalException))
            {
                _log.Debug("Matrix: the bot's display name is unavailable: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Authenticated media (v1.11), else the legacy media endpoint; redirects are followed without the token. Streams the
        /// content (the stream owns the response; disposing it frees the connection) and refuses a Content-Length over 20 MB.
        /// </summary>
        private async Task<Stream> DownloadAsync(string server, string mediaId, CancellationToken cancellationToken)
        {
            var path = "/" + Uri.EscapeDataString(server) + "/" + Uri.EscapeDataString(mediaId);
            var download = await MediaAsync(_base + "/_matrix/client/v1/media/download" + path, cancellationToken).ConfigureAwait(false);
            if (download.Body == null && (download.Status == 404 || download.Status == 400 || download.Status == 405))
                download = await MediaAsync(_base + "/_matrix/media/v3/download" + path, cancellationToken).ConfigureAwait(false);
            return download.Body ?? throw new RemoteChannelException(download.Status == 401 ? TokenRejected() : Failed(download.Status, null));
        }

        private async Task<ChatDownload> MediaAsync(string url, CancellationToken cancellationToken)
        {
            for (var hop = 0; ; hop++)
            {
                var target = url;
                var authorized = hop == 0;
                var download = await ChatAdapterSupport.DownloadAsync(_http, () =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, target);
                    if (authorized) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
                    return request;
                }, "Matrix", cancellationToken).ConfigureAwait(false);
                var status = download.Status;
                if (download.Body == null && hop < 3 && download.Location != null && (status == 301 || status == 302 || status == 303 || status == 307 || status == 308))
                {
                    url = new Uri(new Uri(url), download.Location).AbsoluteUri;
                    continue;
                }
                return download;
            }
        }

        /// <summary>
        /// One authenticated Client-Server call; honors M_LIMIT_EXCEEDED waits up to 30 s, twice. A rejected token throws
        /// <see cref="RemoteChannelFatalException"/>, any other refusal <see cref="MatrixRequestException"/>.
        /// </summary>
        private async Task<JObject> CallAsync(HttpMethod method, string path, Func<HttpContent>? content, CancellationToken cancellationToken, HttpClient? client = null)
        {
            for (var attempt = 0; ; attempt++)
            {
                using var request = new HttpRequestMessage(method, _base + path);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
                if (content != null) request.Content = content();
                using var response = await (client ?? _http).SendAsync(request, cancellationToken).ConfigureAwait(false);
                var text = response.Content == null ? "" : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                var json = ParseObject(text);
                var status = (int)response.StatusCode;
                if (status == 429 && attempt < MaxRetries)
                {
                    var delay = RetryDelay(response, json);
                    if (delay <= MaxRetryDelay)
                    {
                        _log.Debug("Matrix: rate limited; retrying in " + delay.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + " s.");
                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }
                if (status == (int)HttpStatusCode.Unauthorized) throw new RemoteChannelFatalException(TokenRejected());
                if (status < 200 || status >= 300)
                {
                    var code = (string?)json?["errcode"];
                    var error = (string?)json?["error"];
                    throw new MatrixRequestException(status, Failed(status, code == null ? error : error == null ? code : code + " " + error));
                }
                return json ?? new JObject();
            }
        }

        private static TimeSpan RetryDelay(HttpResponseMessage response, JObject? body)
        {
            var retry = response.Headers.RetryAfter;
            if (retry?.Delta != null) return retry.Delta.Value;
            if (retry?.Date != null)
            {
                var wait = retry.Date.Value - DateTimeOffset.UtcNow;
                return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
            }
            var ms = body?.Value<long?>("retry_after_ms");
            return ms != null && ms.Value >= 0 ? TimeSpan.FromMilliseconds(ms.Value) : TimeSpan.FromSeconds(1);
        }

        private static Func<HttpContent> JsonBody(JObject body)
        {
            var json = body.ToString(Formatting.None);
            return () => new StringContent(json, Encoding.UTF8, "application/json");
        }

        private static JObject? ParseObject(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            try { return JToken.Parse(text!) as JObject; }
            catch (JsonException) { return null; }
        }

        private static string TokenRejected() =>
            PompLanguage.IsKorean ? "Matrix 홈서버가 액세스 토큰을 거부했어요. 토큰을 확인하세요." : "The Matrix homeserver rejected the access token. Check the token.";

        private static string Failed(int status, string? detail)
        {
            var text = (PompLanguage.IsKorean ? "Matrix 요청이 실패했어요" : "The Matrix request failed")
                + " (HTTP " + status.ToString(CultureInfo.InvariantCulture) + ")";
            return string.IsNullOrWhiteSpace(detail) ? text + "." : text + ": " + detail;
        }

        /// <summary>A Client-Server call the homeserver refused; the message is user-facing.</summary>
        private sealed class MatrixRequestException : Exception
        {
            public MatrixRequestException(int status, string message)
                : base(message)
            {
                Status = status;
            }

            public int Status { get; }
        }

        private sealed class RoomInfo
        {
            public string? Name;
            /// <summary>The name was seen in this run's state or looked up (null then means the room has none).</summary>
            public bool NameKnown;
            public bool EncryptedReported;
            /// <summary>Joined members: display name, or the user id when they have none.</summary>
            public readonly Dictionary<string, string> Members = new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }
}
