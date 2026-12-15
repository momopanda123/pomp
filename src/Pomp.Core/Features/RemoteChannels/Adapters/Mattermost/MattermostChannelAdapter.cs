using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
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
    /// One Mattermost account: REST API v4 for identity, posts, edits and files; the WebSocket event stream for new posts,
    /// authenticated on the upgrade (and by <c>authentication_challenge</c>) and resumed with <c>connection_id</c>/<c>sequence_number</c>.
    /// The receive loop only reads frames; posts are mapped in order on a separate worker, so slow REST calls never stall the stream.
    /// </summary>
    internal sealed class MattermostChannelAdapter : IRemoteChannelAdapter, IRemoteChannelTester
    {
        public const string ServerUrlKey = "serverUrl";
        public const string TokenKey = "token";

        private const int MaxRetries = 2;
        private const int MaxRemembered = 500;
        private const int MaxQueuedPosts = 1000;
        private const int MaxMessageBytes = 4 * 1024 * 1024;
        private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(75);
        private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(15);
        /// <summary>A connection that lasted this long resets the reconnect backoff; shorter ones keep it growing.</summary>
        private static readonly TimeSpan StableConnection = TimeSpan.FromSeconds(30);

        private readonly RemoteChannelContext _context;
        private readonly IPompLogger _log;
        private readonly HttpClient _http = ChannelHttp.Create(TimeSpan.FromSeconds(120));
        private readonly object _gate = new object();
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private readonly HashSet<string> _sent = new HashSet<string>(StringComparer.Ordinal);
        private readonly Queue<string> _sentOrder = new Queue<string>();
        private readonly Queue<JObject> _posts = new Queue<JObject>();
        private readonly SemaphoreSlim _postsReady = new SemaphoreSlim(0);
        // Post worker only.
        private readonly Dictionary<string, bool> _botRoots = new Dictionary<string, bool>(StringComparer.Ordinal);

        private IRemoteChannelSink? _sink;
        private CancellationTokenSource? _stop;
        private Task? _loop;
        private Task? _worker;
        private volatile ClientWebSocket? _socket;
        private string _base = "";
        private string _token = "";
        private string _botId = "";
        private string _botName = "";
        private Regex? _mention;
        private string? _connectionId;
        private long _nextSequence;
        private int _actionSequence;
        private long _lastReceiveTicks;
        private long _connectedTicks;
        // 1 once the current connection proved its session (an event or an OK reply).
        private int _authenticated;

        public MattermostChannelAdapter(RemoteChannelContext context)
        {
            _context = context;
            _log = context.Logger;
        }

        /// <summary>The first reconnect delay (tests shorten it).</summary>
        internal TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(1);

        public static ChannelCapabilities Capabilities() => new ChannelCapabilities
        {
            Buttons = false,
            Edit = true,
            Threads = true,
            Attachments = true,
            Approvals = false,
            MaxMessageLength = 4000,
            Markup = ChannelMarkup.Markdown,
        };

        public async Task<string?> TestAsync(CancellationToken cancellationToken)
        {
            Configure();
            var me = await CallAsync(HttpMethod.Get, "/api/v4/users/me", null, cancellationToken).ConfigureAwait(false);
            var name = (string?)me["username"];
            if (string.IsNullOrEmpty(name)) throw new RemoteChannelException(Failed(200, "users/me"));
            return "@" + name;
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
            ChatAdapterSupport.EnsureWebSocketClient(() => new ClientWebSocket(), "Mattermost");

            sink.SetState(ChannelState.Connecting);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop.Token);
            var me = await CallAsync(HttpMethod.Get, "/api/v4/users/me", null, linked.Token).ConfigureAwait(false);
            _botId = (string?)me["id"] ?? "";
            _botName = (string?)me["username"] ?? "";
            if (_botId.Length == 0) throw new RemoteChannelException(Failed(200, "users/me"));
            _mention = _botName.Length == 0 ? null : new Regex(
                @"(?<![\w.@-])@" + Regex.Escape(_botName) + @"(?![\w-]|\.[\w-])[:,]?[ \t]?",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            sink.SetIdentity("@" + _botName);

            lock (_gate) _worker = Task.Run(() => ProcessPostsAsync(stop.Token));
            ClientWebSocket socket;
            try
            {
                socket = await ConnectAsync(linked.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is RemoteChannelFatalException) && !linked.IsCancellationRequested)
            {
                // The server closes the stream of a session it does not accept without saying why.
                if (await TokenRejectedAsync(linked.Token).ConfigureAwait(false)) throw new RemoteChannelFatalException(TokenRejected());
                throw new RemoteChannelException((PompLanguage.IsKorean ? "Mattermost 실시간 연결을 열지 못했어요: " : "Could not open the Mattermost event stream: ") + ex.Message);
            }
            sink.SetState(ChannelState.Connected);
            lock (_gate) _loop = Task.Run(() => RunAsync(socket, stop.Token));
        }

        public async Task<string?> SendAsync(ChannelOutbound message, CancellationToken cancellationToken)
        {
            var body = new JObject
            {
                ["channel_id"] = message.RoomId,
                ["message"] = message.Text,
                ["props"] = NoGroupHighlight(),
            };
            if (!string.IsNullOrEmpty(message.ThreadId)) body["root_id"] = message.ThreadId;
            if (message.File != null)
                body["file_ids"] = new JArray(await UploadAsync(message.RoomId, message.File, cancellationToken).ConfigureAwait(false));
            var post = await CallAsync(HttpMethod.Post, "/api/v4/posts", JsonBody(body), cancellationToken).ConfigureAwait(false);
            var id = (string?)post["id"];
            if (!string.IsNullOrEmpty(id)) Remember(id!);
            return id;
        }

        public Task EditAsync(string messageId, ChannelOutbound message, CancellationToken cancellationToken) =>
            CallAsync(HttpMethod.Put, "/api/v4/posts/" + Uri.EscapeDataString(messageId) + "/patch",
                JsonBody(new JObject { ["message"] = message.Text, ["props"] = NoGroupHighlight() }), cancellationToken);

        public Task<string?> AskAsync(ChannelPrompt prompt, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Mattermost shows approvals as text.");

        public async Task StopAsync()
        {
            CancellationTokenSource? stop;
            Task? loop;
            Task? worker;
            lock (_gate)
            {
                stop = _stop;
                loop = _loop;
                worker = _worker;
            }
            if (stop == null) return;
            try { stop.Cancel(); }
            catch (ObjectDisposedException) { }
            _socket?.Abort();
            var pending = new[] { loop, worker }.Where(task => task != null).Cast<Task>().ToArray();
            if (pending.Length > 0) await Task.WhenAny(Task.WhenAll(pending), Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        }

        public void Dispose()
        {
            CancellationTokenSource? stop;
            lock (_gate) stop = _stop;
            try { stop?.Cancel(); }
            catch (ObjectDisposedException) { }
            _socket?.Abort();
            _socket?.Dispose();
            _http.Dispose();
        }

        internal static string ParseServer(string value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.Host.Length == 0)
                throw new RemoteChannelFatalException(PompLanguage.IsKorean ? "Mattermost 서버 주소가 올바르지 않아요(https://…)." : "The Mattermost server URL is not valid (https://…).");
            return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        }

        private void Configure()
        {
            _base = ParseServer(_context.Value(ServerUrlKey));
            _token = _context.Value(TokenKey);
            if (_token.Length == 0) throw new RemoteChannelFatalException(PompLanguage.IsKorean ? "Mattermost 토큰이 없어요." : "The Mattermost token is missing.");
        }

        /// <summary>An answer quoting @channel, @all or @here must not notify the whole channel.</summary>
        private static JObject NoGroupHighlight() => new JObject { ["disable_group_highlight"] = true };

        private Uri WebSocketUri()
        {
            var secure = _base.StartsWith("https:", StringComparison.OrdinalIgnoreCase);
            var url = (secure ? "wss" : "ws") + _base.Substring(secure ? 5 : 4) + "/api/v4/websocket";
            var connection = _connectionId;
            if (!string.IsNullOrEmpty(connection))
                url += "?connection_id=" + Uri.EscapeDataString(connection) + "&sequence_number=" + Interlocked.Read(ref _nextSequence).ToString(CultureInfo.InvariantCulture);
            return new Uri(url);
        }

        /// <summary>
        /// Opens the event stream. The upgrade itself carries the token: the server resumes a connection (<c>connection_id</c>,
        /// <c>sequence_number</c>) only for a request that already has a session, and then replays the missed events without a hello.
        /// A new connection returns after the server's hello. The challenge is still sent for servers that authenticate it instead.
        /// </summary>
        private async Task<ClientWebSocket> ConnectAsync(CancellationToken cancellationToken)
        {
            var socket = new ClientWebSocket();
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
            socket.Options.SetRequestHeader("Authorization", "Bearer " + _token);
            var resuming = !string.IsNullOrEmpty(_connectionId);
            Interlocked.Exchange(ref _authenticated, 0);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(ConnectTimeout);
                await socket.ConnectAsync(WebSocketUri(), timeout.Token).ConfigureAwait(false);
                _socket = socket;
                Interlocked.Exchange(ref _connectedTicks, DateTime.UtcNow.Ticks);
                Interlocked.Exchange(ref _actionSequence, 1);
                var challenge = new JObject
                {
                    ["seq"] = 1,
                    ["action"] = "authentication_challenge",
                    ["data"] = new JObject { ["token"] = _token },
                };
                await SendTextAsync(socket, challenge.ToString(Formatting.None), timeout.Token).ConfigureAwait(false);
                if (!resuming)
                {
                    var buffer = new byte[16 * 1024];
                    while (true)
                    {
                        var text = await ReceiveAsync(socket, buffer, timeout.Token).ConfigureAwait(false)
                            ?? throw new WebSocketException(PompLanguage.IsKorean ? "서버가 연결을 닫았어요." : "The server closed the connection.");
                        var message = ParseObject(text);
                        if (message == null) continue;
                        if (ChallengeFailed(message)) throw new RemoteChannelFatalException(TokenRejected());
                        if (Handle(message)) break;
                    }
                }
                Interlocked.Exchange(ref _lastReceiveTicks, DateTime.UtcNow.Ticks);
                return socket;
            }
            catch
            {
                if (ReferenceEquals(_socket, socket)) _socket = null;
                socket.Dispose();
                throw;
            }
        }

        private async Task RunAsync(ClientWebSocket socket, CancellationToken cancellationToken)
        {
            var backoff = new ChannelBackoff(ReconnectDelay);
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await PumpAsync(socket, cancellationToken).ConfigureAwait(false);
                    _log.Info("Mattermost: the event stream closed.");
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    _log.Warn("Mattermost: the event stream failed: " + ex.Message);
                }
                socket.Dispose();
                if (cancellationToken.IsCancellationRequested || !await AfterConnectionAsync(backoff, cancellationToken).ConfigureAwait(false)) return;
                _sink?.SetState(ChannelState.Reconnecting);
                while (true)
                {
                    try
                    {
                        await Task.Delay(backoff.Next(), cancellationToken).ConfigureAwait(false);
                        socket = await ConnectAsync(cancellationToken).ConfigureAwait(false);
                        _sink?.SetState(ChannelState.Connected);
                        break;
                    }
                    catch (Exception) when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (RemoteChannelFatalException ex)
                    {
                        _log.Warn("Mattermost: " + ex.Message);
                        _sink?.SetState(ChannelState.Error, ex.Message);
                        return;
                    }
                    catch (Exception ex)
                    {
                        _log.Warn("Mattermost: reconnecting failed: " + ex.Message);
                        if (!await AfterConnectionAsync(backoff, cancellationToken).ConfigureAwait(false)) return;
                        _sink?.SetState(ChannelState.Reconnecting, ex.Message);
                    }
                }
            }
        }

        /// <summary>
        /// After a connection ended or failed. One whose session the server never confirmed is checked against <c>users/me</c> (the server
        /// closes the stream of a revoked or expired token without a reason): a rejected token reports an error and ends reconnecting.
        /// Only a connection that stayed up resets the backoff, so a server closing every stream at once is retried ever more slowly.
        /// </summary>
        private async Task<bool> AfterConnectionAsync(ChannelBackoff backoff, CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _authenticated) == 0)
            {
                if (!await TokenRejectedAsync(cancellationToken).ConfigureAwait(false)) return true;
                _log.Warn("Mattermost: the token was rejected; not reconnecting.");
                _sink?.SetState(ChannelState.Error, TokenRejected());
                return false;
            }
            if (DateTime.UtcNow.Ticks - Interlocked.Read(ref _connectedTicks) >= StableConnection.Ticks) backoff.Reset();
            return true;
        }

        private async Task<bool> TokenRejectedAsync(CancellationToken cancellationToken)
        {
            try
            {
                await CallAsync(HttpMethod.Get, "/api/v4/users/me", null, cancellationToken).ConfigureAwait(false);
                return false;
            }
            catch (RemoteChannelFatalException)
            {
                return true;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _log.Debug("Mattermost: the token could not be checked: " + ex.Message);
                return false;
            }
        }

        private async Task PumpAsync(ClientWebSocket socket, CancellationToken cancellationToken)
        {
            using var pump = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var pinger = PingAsync(socket, pump.Token);
            try
            {
                var buffer = new byte[16 * 1024];
                while (true)
                {
                    var text = await ReceiveAsync(socket, buffer, pump.Token).ConfigureAwait(false);
                    if (text == null) return;
                    Interlocked.Exchange(ref _lastReceiveTicks, DateTime.UtcNow.Ticks);
                    var message = ParseObject(text);
                    if (message == null) continue;
                    if (ChallengeFailed(message))
                    {
                        Interlocked.Exchange(ref _authenticated, 0);
                        return;
                    }
                    Handle(message);
                }
            }
            finally
            {
                pump.Cancel();
                await pinger.ConfigureAwait(false);
            }
        }

        /// <summary>Pings the server and aborts a connection that stays silent (half-open TCP never reports itself).</summary>
        private async Task PingAsync(ClientWebSocket socket, CancellationToken cancellationToken)
        {
            try
            {
                while (true)
                {
                    await Task.Delay(PingInterval, cancellationToken).ConfigureAwait(false);
                    if (DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastReceiveTicks) > SilenceLimit.Ticks)
                    {
                        _log.Warn("Mattermost: the event stream went silent; reconnecting.");
                        socket.Abort();
                        return;
                    }
                    var ping = new JObject { ["seq"] = Interlocked.Increment(ref _actionSequence), ["action"] = "ping" };
                    await SendTextAsync(socket, ping.ToString(Formatting.None), cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // Cancelled with the pump, or the socket broke (the receive loop reports it).
            }
        }

        private static bool ChallengeFailed(JObject message) =>
            message.Value<long?>("seq_reply") == 1 && string.Equals((string?)message["status"], "FAIL", StringComparison.OrdinalIgnoreCase);

        /// <summary>Takes one frame without waiting on anything; true for the server's hello.</summary>
        private bool Handle(JObject message)
        {
            var name = (string?)message["event"];
            if (name == null)
            {
                if (string.Equals((string?)message["status"], "OK", StringComparison.OrdinalIgnoreCase)) Interlocked.Exchange(ref _authenticated, 1);
                return false;
            }
            Interlocked.Exchange(ref _authenticated, 1);
            var sequence = message.Value<long?>("seq");
            if (sequence != null) Interlocked.Exchange(ref _nextSequence, sequence.Value + 1);
            var data = message["data"] as JObject;
            switch (name)
            {
                case "hello":
                    var connection = (string?)data?["connection_id"];
                    if (!string.IsNullOrEmpty(_connectionId) && !string.Equals(_connectionId, connection, StringComparison.Ordinal))
                        _log.Info("Mattermost: the event stream could not be resumed; events while disconnected may be missing.");
                    _connectionId = string.IsNullOrEmpty(connection) ? null : connection;
                    return true;
                case "posted":
                    if (data != null) Enqueue(data);
                    return false;
                default:
                    return false;
            }
        }

        private void Enqueue(JObject data)
        {
            lock (_gate)
            {
                if (_posts.Count >= MaxQueuedPosts)
                {
                    _posts.Dequeue();
                    _log.Warn("Mattermost: too many posts waiting; the oldest was dropped.");
                }
                _posts.Enqueue(data);
            }
            _postsReady.Release();
        }

        /// <summary>Maps posts in arrival order, off the receive loop.</summary>
        private async Task ProcessPostsAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                try
                {
                    await _postsReady.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                JObject? data;
                lock (_gate) data = _posts.Count > 0 ? _posts.Dequeue() : null;
                if (data == null) continue;
                try
                {
                    await OnPostedAsync(data, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _log.Warn("Mattermost: a post could not be read: " + ex.Message);
                }
            }
        }

        private async Task OnPostedAsync(JObject data, CancellationToken cancellationToken)
        {
            var post = ParseObject((string?)data["post"]);
            if (post == null) return;
            var userId = (string?)post["user_id"] ?? "";
            var postId = (string?)post["id"] ?? "";
            var channelId = (string?)post["channel_id"] ?? "";
            if (userId.Length == 0 || postId.Length == 0 || channelId.Length == 0) return;
            if (string.Equals(userId, _botId, StringComparison.Ordinal)) return;
            if (!string.IsNullOrEmpty((string?)post["type"])) return; // system posts (joins, header changes, …)

            var direct = string.Equals((string?)data["channel_type"], "D", StringComparison.Ordinal);
            var raw = (string?)post["message"] ?? "";
            var mentioned = _mention != null && _mention.IsMatch(raw);
            var text = mentioned ? _mention!.Replace(raw, "").Trim() : raw.Trim();
            mentioned |= Mentions(data).Contains(_botId);
            var rootId = (string?)post["root_id"];
            if (string.IsNullOrEmpty(rootId)) rootId = null;
            var addressed = direct || mentioned || text.StartsWith("/", StringComparison.Ordinal) || text.StartsWith("!", StringComparison.Ordinal)
                || (rootId != null && await IsBotPostAsync(rootId, cancellationToken).ConfigureAwait(false));
            var createAt = post.Value<long?>("create_at");
            var sender = ((string?)data["sender_name"] ?? "").TrimStart('@');
            var roomName = (string?)data["channel_display_name"];
            if (string.IsNullOrEmpty(roomName)) roomName = (string?)data["channel_name"];

            _sink?.Receive(new ChannelInbound
            {
                Kind = ChannelInboundKind.Message,
                MessageId = postId,
                RoomId = channelId,
                RoomName = string.IsNullOrEmpty(roomName) ? null : roomName,
                ThreadId = rootId,
                UserId = userId,
                UserName = sender.Length == 0 ? null : sender,
                Direct = direct,
                Addressed = addressed,
                Text = text,
                At = createAt != null ? DateTimeOffset.FromUnixTimeMilliseconds(createAt.Value) : DateTimeOffset.UtcNow,
                Files = await FilesAsync(post, addressed, cancellationToken).ConfigureAwait(false),
            });
        }

        private static HashSet<string> Mentions(JObject data)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            var raw = (string?)data["mentions"];
            if (string.IsNullOrEmpty(raw)) return result;
            try
            {
                if (JToken.Parse(raw!) is JArray ids)
                    foreach (var id in ids) if (id.Type == JTokenType.String) result.Add((string)id!);
            }
            catch (JsonException)
            {
            }
            return result;
        }

        private async Task<bool> IsBotPostAsync(string postId, CancellationToken cancellationToken)
        {
            lock (_gate) if (_sent.Contains(postId)) return true;
            if (_botRoots.TryGetValue(postId, out var known)) return known;
            var root = await LookupAsync("/api/v4/posts/" + Uri.EscapeDataString(postId), cancellationToken).ConfigureAwait(false);
            if (root == null) return false;
            var mine = string.Equals((string?)root["user_id"], _botId, StringComparison.Ordinal);
            if (_botRoots.Count >= MaxRemembered) _botRoots.Clear();
            _botRoots[postId] = mine;
            return mine;
        }

        /// <summary>
        /// The post's files. Names come from the post's metadata; only a post the hub will take (addressed) asks the server for
        /// missing file info, and within a short limit.
        /// </summary>
        private async Task<IReadOnlyList<ChannelInboundFile>> FilesAsync(JObject post, bool addressed, CancellationToken cancellationToken)
        {
            if (!(post["file_ids"] is JArray ids) || ids.Count == 0) return Array.Empty<ChannelInboundFile>();
            var known = (post["metadata"]?["files"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
            var files = new List<ChannelInboundFile>();
            foreach (var token in ids)
            {
                if (token.Type != JTokenType.String) continue;
                var id = (string)token!;
                if (id.Length == 0) continue;
                var info = known.FirstOrDefault(file => string.Equals((string?)file["id"], id, StringComparison.Ordinal));
                if (info == null && addressed)
                    info = await LookupAsync("/api/v4/files/" + Uri.EscapeDataString(id) + "/info", cancellationToken).ConfigureAwait(false);
                var name = (string?)info?["name"];
                var mime = (string?)info?["mime_type"];
                files.Add(new ChannelInboundFile
                {
                    Name = string.IsNullOrEmpty(name) ? "file-" + id : name!,
                    MediaType = string.IsNullOrEmpty(mime) ? null : mime,
                    Size = info?.Value<long?>("size"),
                    Open = ct => DownloadAsync("/api/v4/files/" + Uri.EscapeDataString(id), ct),
                });
            }
            return files;
        }

        /// <summary>A GET that helps map a post: null when it fails or takes longer than <see cref="LookupTimeout"/>.</summary>
        private async Task<JObject?> LookupAsync(string path, CancellationToken cancellationToken)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(LookupTimeout);
            try
            {
                return await CallAsync(HttpMethod.Get, path, null, limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _log.Debug("Mattermost: lookup failed: " + (ex is OperationCanceledException ? "timed out" : ex.Message));
                return null;
            }
        }

        /// <summary>
        /// Streams a file: the stream owns the response (disposing it frees the connection); a Content-Length over 20 MB is refused
        /// from the headers.
        /// </summary>
        private async Task<Stream> DownloadAsync(string path, CancellationToken cancellationToken)
        {
            var download = await ChatAdapterSupport.DownloadAsync(_http, () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, _base + path);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
                return request;
            }, "Mattermost", cancellationToken).ConfigureAwait(false);
            return download.Body ?? throw new RemoteChannelException(download.Status == 401 ? TokenRejected() : Failed(download.Status, null));
        }

        private async Task<string> UploadAsync(string channelId, ChannelOutboundFile file, CancellationToken cancellationToken)
        {
            var result = await CallAsync(HttpMethod.Post, "/api/v4/files", () =>
            {
                // channel_id must precede the file part: the server reads the form as a stream.
                var form = new MultipartFormDataContent();
                form.Add(new StringContent(channelId), "channel_id");
                var content = new ByteArrayContent(file.Content);
                content.Headers.ContentType = MediaTypeHeaderValue.TryParse(file.MediaType, out var type) ? type : new MediaTypeHeaderValue("application/octet-stream");
                form.Add(content, "files", string.IsNullOrEmpty(file.Name) ? "file" : file.Name);
                return form;
            }, cancellationToken).ConfigureAwait(false);
            var id = (string?)(result["file_infos"] as JArray)?.FirstOrDefault()?["id"];
            if (string.IsNullOrEmpty(id)) throw new RemoteChannelException(Failed(200, "files"));
            return id!;
        }

        /// <summary>One authenticated REST call; honors 429 waits up to 30 s, twice. A rejected token throws <see cref="RemoteChannelFatalException"/>.</summary>
        private async Task<JObject> CallAsync(HttpMethod method, string path, Func<HttpContent>? content, CancellationToken cancellationToken)
        {
            for (var attempt = 0; ; attempt++)
            {
                using var request = new HttpRequestMessage(method, _base + path);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
                if (content != null) request.Content = content();
                using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var text = response.Content == null ? "" : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (status == 429 && attempt < MaxRetries)
                {
                    var delay = RetryDelay(response);
                    if (delay <= MaxRetryDelay)
                    {
                        _log.Debug("Mattermost: rate limited; retrying in " + delay.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + " s.");
                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }
                if (status == (int)HttpStatusCode.Unauthorized) throw new RemoteChannelFatalException(TokenRejected());
                if (status < 200 || status >= 300) throw new RemoteChannelException(Failed(status, (string?)ParseObject(text)?["message"]));
                return ParseObject(text) ?? new JObject();
            }
        }

        private static TimeSpan RetryDelay(HttpResponseMessage response)
        {
            var retry = response.Headers.RetryAfter;
            if (retry?.Delta != null) return retry.Delta.Value;
            if (retry?.Date != null) return Max(retry.Date.Value - DateTimeOffset.UtcNow);
            if (response.Headers.TryGetValues("X-Ratelimit-Reset", out var values)
                && double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                return Max(TimeSpan.FromSeconds(seconds));
            return TimeSpan.FromSeconds(1);
        }

        private static TimeSpan Max(TimeSpan value) => value < TimeSpan.Zero ? TimeSpan.Zero : value;

        private static Func<HttpContent> JsonBody(JObject body)
        {
            var json = body.ToString(Formatting.None);
            return () => new StringContent(json, Encoding.UTF8, "application/json");
        }

        private void Remember(string id)
        {
            lock (_gate)
            {
                if (!_sent.Add(id)) return;
                _sentOrder.Enqueue(id);
                if (_sentOrder.Count > MaxRemembered) _sent.Remove(_sentOrder.Dequeue());
            }
        }

        private async Task SendTextAsync(ClientWebSocket socket, string text, CancellationToken cancellationToken)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        /// <summary>The next text message, or null once the server closed.</summary>
        private static async Task<string?> ReceiveAsync(ClientWebSocket socket, byte[] buffer, CancellationToken cancellationToken)
        {
            using var message = new MemoryStream();
            while (true)
            {
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                message.Write(buffer, 0, result.Count);
                if (message.Length > MaxMessageBytes) throw new InvalidDataException("A Mattermost event is too large.");
                if (result.EndOfMessage) return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            }
        }

        private static JObject? ParseObject(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            try { return JToken.Parse(text!) as JObject; }
            catch (JsonException) { return null; }
        }

        private static string TokenRejected() =>
            PompLanguage.IsKorean ? "Mattermost가 토큰을 거부했어요. 토큰과 봇 계정 상태를 확인하세요." : "Mattermost rejected the token. Check the token and the bot account.";

        private static string Failed(int status, string? detail)
        {
            var text = (PompLanguage.IsKorean ? "Mattermost 요청이 실패했어요" : "The Mattermost request failed")
                + " (HTTP " + status.ToString(CultureInfo.InvariantCulture) + ")";
            return string.IsNullOrWhiteSpace(detail) ? text + "." : text + ": " + detail;
        }
    }
}
