using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using static Pomp.Features.RemoteChannels.Adapters.ChatAdapterSupport;

namespace Pomp.Features.RemoteChannels.Adapters
{
    /// <summary>Discord through a bot: the Gateway WebSocket for messages and button presses, the REST API v10 for sending.</summary>
    public sealed class DiscordChannelFactory : IRemoteChannelFactory
    {
        public ChannelTypeInfo Info { get; } = new ChannelTypeInfo
        {
            Id = "discord",
            Name = "Discord",
            Order = 20,
            Help = "1. Discord Developer Portal → New Application → Bot: reset and copy the bot token.\n"
                + "2. Invite the bot: OAuth2 → URL Generator, scope \"bot\", permissions View Channels, Send Messages, Read Message History, Attach Files.\n"
                + "3. Paste the token here and turn the connection on. DMs, mentions (@bot), replies to the bot and !commands are handled.\n"
                + "4. To read every message in server channels, turn on Message Content Intent (Bot page) and \"Read server messages\" here.\n"
                + "5. Without that intent, mention the bot in server channels (\"@bot !pair CODE\"); a reply that does not ping the bot is not seen. Threads are followed as threads of their channel.",
            HelpKo = "1. Discord Developer Portal → New Application → Bot에서 봇 토큰을 재발급해 복사합니다.\n"
                + "2. OAuth2 → URL Generator에서 scope \"bot\", 권한 View Channels·Send Messages·Read Message History·Attach Files로 봇을 서버에 초대합니다.\n"
                + "3. 토큰을 여기에 붙여 넣고 연결을 켭니다. DM, 멘션(@봇), 봇 메시지에 대한 답장, !명령을 받습니다.\n"
                + "4. 서버 채널의 모든 메시지를 읽으려면 Bot 페이지에서 Message Content Intent를 켜고 여기서 \"서버 메시지 읽기\"를 켭니다.\n"
                + "5. 이 intent가 없으면 서버 채널에서는 봇을 멘션하세요(\"@봇 !pair 코드\"). 봇을 호출(ping)하지 않는 답장은 보이지 않습니다. 스레드는 그 채널의 스레드로 이어집니다.",
            Capabilities = new ChannelCapabilities
            {
                Buttons = true,
                Edit = true,
                Threads = true,
                Attachments = true,
                MaxMessageLength = 2000,
                Markup = ChannelMarkup.Markdown,
            },
            Fields = new[]
            {
                new ChannelConfigField
                {
                    Key = "token",
                    Label = "Bot token",
                    LabelKo = "봇 토큰",
                    Type = ChannelFieldType.Secret,
                    Required = true,
                },
                new ChannelConfigField
                {
                    Key = "readServerMessages",
                    Label = "Read server messages",
                    LabelKo = "서버 메시지 읽기",
                    Type = ChannelFieldType.Bool,
                    Default = "false",
                },
                new ChannelConfigField
                {
                    Key = "apiBaseUrl",
                    Label = "API base URL",
                    LabelKo = "API 주소",
                    Type = ChannelFieldType.Url,
                    Default = DiscordChannelAdapter.DefaultApiBaseUrl,
                    Advanced = true,
                },
            },
        };

        public IRemoteChannelAdapter Create(RemoteChannelContext context) => new DiscordChannelAdapter(context);
    }

    internal sealed class DiscordChannelAdapter : IRemoteChannelAdapter, IRemoteChannelTester
    {
        public const string DefaultApiBaseUrl = "https://discord.com/api/v10";
        private const string Platform = "Discord";
        private const string UserAgent = "DiscordBot (https://github.com/pomp, 1.0)";

        private const int IntentGuilds = 1 << 0;
        private const int IntentGuildMessages = 1 << 9;
        private const int IntentDirectMessages = 1 << 12;
        private const int IntentMessageContent = 1 << 15;

        private static readonly Regex BotMention = new Regex(@"<@!?(\d+)>", RegexOptions.CultureInvariant);

        /// <summary>How many channels' thread parents are remembered before the cache starts over.</summary>
        private const int ChannelCacheCapacity = 2000;

        /// <summary>Channel id → parent channel id for threads (types 10, 11, 12), "" for other channels.</summary>
        private readonly ConcurrentDictionary<string, string> _threadParents = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        private Task _work = Task.CompletedTask;

        private readonly IPompLogger _logger;
        private readonly string _token;
        private readonly string _apiBase;
        private readonly bool _readServerMessages;
        private readonly HttpClient _http;
        private readonly object _gate = new object();
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private readonly Random _random = new Random();
        private CancellationTokenSource? _stop;
        private Task? _loop;
        private TaskCompletionSource<Exception?>? _ready;
        private ChannelBackoff? _backoff;
        private string _gatewayUrl = "";
        private string _botId = "";
        private string? _sessionId;
        private string? _resumeUrl;
        /// <summary>The last dispatch sequence, -1 for none; read by the heartbeat task, so accessed with Interlocked.</summary>
        private long _sequence = -1;
        private volatile bool _heartbeatAcked;
        private bool _disposed;

        public DiscordChannelAdapter(RemoteChannelContext context)
        {
            _logger = context.Logger;
            _token = context.Value("token");
            _apiBase = context.Value("apiBaseUrl", DefaultApiBaseUrl).TrimEnd('/');
            _readServerMessages = context.Flag("readServerMessages");
            _http = ChannelHttp.Create(TimeSpan.FromMinutes(5));
        }

        /// <summary>The first reconnect delay (tests shorten it).</summary>
        internal TimeSpan BackoffMin { get; set; } = TimeSpan.FromSeconds(1);

        /// <summary>The wait before reconnecting after an invalid session: a random time in [min, 5 × min] (Discord asks for 1–5 s).</summary>
        internal TimeSpan InvalidSessionDelay { get; set; } = TimeSpan.FromSeconds(1);

        /// <summary>Creates the Gateway socket (tests simulate a Windows without a WebSocket client).</summary>
        internal Func<ClientWebSocket> CreateSocket { get; set; } = () => new ClientWebSocket();

        /// <summary>How long start waits for READY; without it start fails (the hub retries).</summary>
        internal TimeSpan ReadyTimeout { get; set; } = TimeSpan.FromSeconds(15);

        public async Task StartAsync(IRemoteChannelSink sink, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(DiscordChannelAdapter));
                if (_loop != null) throw new InvalidOperationException("Already started.");
            }

            var identity = await ValidateAsync(cancellationToken).ConfigureAwait(false);
            sink.SetIdentity(identity);
            sink.SetState(ChannelState.Connecting);

            var ready = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(DiscordChannelAdapter));
                _ready = ready;
                _backoff = new ChannelBackoff(BackoffMin);
                _stop = new CancellationTokenSource();
                var token = _stop.Token;
                _loop = Task.Run(() => RunAsync(sink, token));
            }

            var done = await Task.WhenAny(ready.Task, Task.Delay(ReadyTimeout, cancellationToken)).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                await StopAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (done != ready.Task)
            {
                // Not connected: fail (the hub retries) rather than report a connection that never got READY.
                await StopAsync().ConfigureAwait(false);
                throw new ChatApiException(L("Discord Gateway가 제때 준비되지 않았어요(READY 없음).", "The Discord Gateway did not get ready in time (no READY)."));
            }
            if (await ready.Task.ConfigureAwait(false) is Exception failure)
            {
                await StopAsync().ConfigureAwait(false);
                throw failure;
            }
            _logger.Info("Discord: started as " + identity + ".");
        }

        /// <summary>The Remote tab's test: the token (/users/@me) and the Gateway address (/gateway/bot); no Gateway session.</summary>
        public Task<string?> TestAsync(CancellationToken cancellationToken) => ValidateAsync(cancellationToken);

        /// <summary>Checks the WebSocket client, the token and the Gateway address; returns the bot's identity.</summary>
        private async Task<string?> ValidateAsync(CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(_token)) throw new ChatApiException(L("Discord 봇 토큰이 없어요.", "The Discord bot token is missing."));
            EnsureWebSocketClient(CreateSocket, Platform);
            JObject me;
            try { me = await RestAsync(HttpMethod.Get, "/users/@me", null, cancellationToken, auth: true).ConfigureAwait(false); }
            catch (ChatApiException ex) when (ex.Status == 401)
            {
                throw new RemoteChannelFatalException(ex.Message);
            }
            _botId = me.Value<string>("id") ?? "";
            var gateway = await RestAsync(HttpMethod.Get, "/gateway/bot", null, cancellationToken, auth: true).ConfigureAwait(false);
            _gatewayUrl = gateway.Value<string>("url") ?? "";
            if (_gatewayUrl.Length == 0) throw new ChatApiException(L("Discord가 Gateway 주소를 주지 않았어요.", "Discord gave no Gateway address."));
            var name = me.Value<string>("username") ?? "";
            return name.Length > 0 ? "@" + name : null;
        }

        public async Task StopAsync()
        {
            Task? loop;
            lock (_gate)
            {
                _stop?.Cancel();
                loop = _loop;
            }
            await WaitQuietlyAsync(loop, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _stop?.Cancel();
            }
            _http.Dispose();
        }

        // ---- Gateway ----

        private enum SessionEnd
        {
            /// <summary>Reconnect after the backoff delay.</summary>
            Retry,
            /// <summary>Reconnect at once (op 7).</summary>
            Now,
            /// <summary>Invalid session: reconnect after 1–5 s.</summary>
            InvalidSession,
            /// <summary>Do not reconnect (rejected token, disallowed intents).</summary>
            Fatal,
        }

        private async Task RunAsync(IRemoteChannelSink sink, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                SessionEnd end;
                try { end = await RunSessionAsync(sink, cancellationToken).ConfigureAwait(false); }
                catch (Exception) when (cancellationToken.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    _logger.Warn("Discord: the Gateway connection failed: " + Describe(ex, _token));
                    end = SessionEnd.Retry;
                }
                if (end == SessionEnd.Fatal || cancellationToken.IsCancellationRequested) break;

                sink.SetState(ChannelState.Reconnecting, L("Discord에 다시 연결하는 중이에요.", "Reconnecting to Discord."));
                var delay = end switch
                {
                    SessionEnd.Now => TimeSpan.Zero,
                    SessionEnd.InvalidSession => TimeSpan.FromMilliseconds(InvalidSessionDelay.TotalMilliseconds * (1 + 4 * NextRandom())),
                    _ => _backoff!.Next(),
                };
                try { await Task.Delay(delay, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }

        private async Task<SessionEnd> RunSessionAsync(IRemoteChannelSink sink, CancellationToken cancellationToken)
        {
            var resume = _sessionId != null;
            var baseUrl = resume && !string.IsNullOrEmpty(_resumeUrl) ? _resumeUrl! : _gatewayUrl;
            using var socket = CreateSocket();
            using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var established = false;
            Task? heartbeat = null;
            try
            {
                using (var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    connect.CancelAfter(TimeSpan.FromSeconds(15));
                    await socket.ConnectAsync(new Uri(baseUrl.TrimEnd('/') + "/?v=10&encoding=json"), connect.Token).ConfigureAwait(false);
                }
                using var abort = session.Token.Register(() => socket.Abort());
                while (true)
                {
                    var text = await ReceiveTextAsync(socket, session.Token).ConfigureAwait(false);
                    if (text == null) return Closed(sink, socket);
                    var frame = ParseObject(text);
                    if (frame == null) continue;
                    if (frame["s"] is JToken s && s.Type == JTokenType.Integer) Interlocked.Exchange(ref _sequence, s.Value<long>());
                    switch (frame.Value<int?>("op"))
                    {
                        case 10: // HELLO
                            var interval = TimeSpan.FromMilliseconds(frame["d"]?.Value<double?>("heartbeat_interval") ?? 41250);
                            _heartbeatAcked = true;
                            heartbeat = Task.Run(() => HeartbeatAsync(socket, interval, session));
                            if (resume)
                                await SendFrameAsync(socket, new JObject { ["op"] = 6, ["d"] = new JObject { ["token"] = _token, ["session_id"] = _sessionId, ["seq"] = SequenceToken() } }, session.Token).ConfigureAwait(false);
                            else
                                await SendFrameAsync(socket, Identify(), session.Token).ConfigureAwait(false);
                            break;
                        case 11: // HEARTBEAT ACK
                            _heartbeatAcked = true;
                            break;
                        case 1: // HEARTBEAT request
                            await SendFrameAsync(socket, new JObject { ["op"] = 1, ["d"] = SequenceToken() }, session.Token).ConfigureAwait(false);
                            break;
                        case 7: // RECONNECT
                            return SessionEnd.Now;
                        case 9: // INVALID SESSION
                            if (frame.Value<bool?>("d") != true) ForgetSession();
                            return SessionEnd.InvalidSession;
                        case 0:
                            var type = frame.Value<string>("t");
                            if (type == "READY" || type == "RESUMED") established = true;
                            Dispatch(sink, type, frame["d"] as JObject);
                            break;
                    }
                }
            }
            catch (WebSocketException) when (!cancellationToken.IsCancellationRequested && socket.CloseStatus.HasValue)
            {
                return Closed(sink, socket);
            }
            finally
            {
                session.Cancel();
                await WaitQuietlyAsync(heartbeat, TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                // A resume that never got RESUMED (unreachable resume URL, refused session): start over from /gateway/bot with IDENTIFY.
                if (resume && !established && !cancellationToken.IsCancellationRequested) ForgetSession();
            }
        }

        private JToken SequenceToken()
        {
            var sequence = Interlocked.Read(ref _sequence);
            return sequence >= 0 ? new JValue(sequence) : JValue.CreateNull();
        }

        private JObject Identify()
        {
            var intents = IntentGuilds | IntentGuildMessages | IntentDirectMessages;
            if (_readServerMessages) intents |= IntentMessageContent;
            return new JObject
            {
                ["op"] = 2,
                ["d"] = new JObject
                {
                    ["token"] = _token,
                    ["intents"] = intents,
                    ["properties"] = new JObject { ["os"] = "windows", ["browser"] = "pomp", ["device"] = "pomp" },
                },
            };
        }

        /// <summary>What a close by Discord means: fatal codes stop for good, session codes start a new session, the rest resume.</summary>
        private SessionEnd Closed(IRemoteChannelSink sink, WebSocket socket)
        {
            var code = (int?)socket.CloseStatus ?? 0;
            _logger.Info("Discord: the Gateway closed (" + code.ToString(CultureInfo.InvariantCulture) + ").");
            string? fatal = code switch
            {
                4004 => L("Discord가 봇 토큰을 거부했어요(token rejected).", "Discord rejected the bot token (token rejected)."),
                4014 => L("Discord가 요청한 intent를 허용하지 않았어요. Developer Portal의 Bot 페이지에서 Message Content Intent를 켜거나, 이 연결의 \"서버 메시지 읽기\"를 끄세요.",
                    "Discord did not allow the requested intents. Turn on Message Content Intent on the Bot page of the Developer Portal, or turn off \"Read server messages\" for this connection."),
                4010 or 4011 or 4012 or 4013 => L("Discord가 연결을 거부했어요(" + code + ").", "Discord refused the connection (" + code + ")."),
                _ => null,
            };
            if (fatal != null)
            {
                sink.SetState(ChannelState.Error, fatal);
                // Reconnecting cannot help until the settings change; Discord resets a token after 1,000 IDENTIFYs a day.
                _ready?.TrySetResult(new RemoteChannelFatalException(fatal));
                return SessionEnd.Fatal;
            }
            if (code == 4007 || code == 4009) ForgetSession();
            return SessionEnd.Retry;
        }

        private void ForgetSession()
        {
            _sessionId = null;
            _resumeUrl = null;
            Interlocked.Exchange(ref _sequence, -1);
        }

        private async Task HeartbeatAsync(ClientWebSocket socket, TimeSpan interval, CancellationTokenSource session)
        {
            try
            {
                // The first beat after interval × jitter, as Discord asks.
                await Task.Delay(TimeSpan.FromMilliseconds(interval.TotalMilliseconds * NextRandom()), session.Token).ConfigureAwait(false);
                while (!session.IsCancellationRequested)
                {
                    if (!_heartbeatAcked)
                    {
                        // A zombied connection: drop it and resume.
                        _logger.Info("Discord: no heartbeat ACK; reconnecting.");
                        socket.Abort();
                        return;
                    }
                    _heartbeatAcked = false;
                    await SendFrameAsync(socket, new JObject { ["op"] = 1, ["d"] = SequenceToken() }, session.Token).ConfigureAwait(false);
                    await Task.Delay(interval, session.Token).ConfigureAwait(false);
                }
            }
            catch (Exception) when (session.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.Warn("Discord: heartbeat failed: " + Describe(ex, _token));
                socket.Abort();
            }
        }

        private async Task SendFrameAsync(WebSocket socket, JObject frame, CancellationToken cancellationToken)
        {
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { await SendTextAsync(socket, frame.ToString(Formatting.None), cancellationToken).ConfigureAwait(false); }
            finally { _sendLock.Release(); }
        }

        private double NextRandom()
        {
            lock (_random) return _random.NextDouble();
        }

        private void Dispatch(IRemoteChannelSink sink, string? type, JObject? data)
        {
            if (data == null) return;
            switch (type)
            {
                case "READY":
                    _sessionId = data.Value<string>("session_id");
                    _resumeUrl = data.Value<string>("resume_gateway_url");
                    if ((data["user"] as JObject)?.Value<string>("id") is string id) _botId = id;
                    Connected(sink);
                    break;
                case "RESUMED":
                    Connected(sink);
                    break;
                case "GUILD_CREATE":
                    foreach (var channel in ((data["channels"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
                        .Concat((data["threads"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>()))
                        Remember(channel);
                    break;
                case "CHANNEL_CREATE":
                case "THREAD_CREATE":
                case "THREAD_UPDATE":
                    Remember(data);
                    break;
                case "MESSAGE_CREATE":
                    // In order, off the socket loop: a message in an unknown channel may need a channel lookup.
                    if (MapMessage(data) is ChannelInbound inbound) Enqueue(() => DeliverAsync(sink, inbound));
                    break;
                case "INTERACTION_CREATE":
                    if (data.Value<int?>("type") == 3) _ = Task.Run(() => HandleComponentAsync(sink, data));
                    break;
            }
        }

        /// <summary>Handles messages one after another, in arrival order.</summary>
        private void Enqueue(Func<Task> handle)
        {
            lock (_gate)
            {
                _work = _work.ContinueWith(async _ =>
                {
                    try { await handle().ConfigureAwait(false); }
                    catch (Exception ex) { _logger.Warn("Discord: a message could not be handled: " + Describe(ex, _token)); }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            }
        }

        private async Task DeliverAsync(IRemoteChannelSink sink, ChannelInbound inbound)
        {
            if (!inbound.Direct) await PlaceInThreadAsync(inbound).ConfigureAwait(false);
            sink.Receive(inbound);
        }

        /// <summary>A message in a thread channel belongs to the thread's parent channel: RoomId = parent, ThreadId = the thread.</summary>
        private async Task PlaceInThreadAsync(ChannelInbound inbound)
        {
            var parent = await ThreadParentAsync(inbound.RoomId).ConfigureAwait(false);
            if (string.IsNullOrEmpty(parent)) return;
            inbound.ThreadId = inbound.RoomId;
            inbound.RoomId = parent!;
        }

        /// <summary>Notes whether a channel is a thread (types 10, 11, 12: announcement, public, private thread) and of which channel.</summary>
        private void Remember(JObject channel)
        {
            var id = channel.Value<string>("id");
            if (string.IsNullOrEmpty(id)) return;
            var type = channel.Value<int?>("type");
            var parent = type == 10 || type == 11 || type == 12 ? channel.Value<string>("parent_id") ?? "" : "";
            if (_threadParents.Count >= ChannelCacheCapacity) _threadParents.Clear();
            _threadParents[id!] = parent;
        }

        /// <summary>The parent channel when <paramref name="channelId"/> is a thread, "" when it is not, null when unknown (lookup failed).</summary>
        private async Task<string?> ThreadParentAsync(string channelId)
        {
            if (channelId.Length == 0) return null;
            if (_threadParents.TryGetValue(channelId, out var known)) return known;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var channel = await RestAsync(HttpMethod.Get, "/channels/" + Uri.EscapeDataString(channelId), null, timeout.Token, auth: true).ConfigureAwait(false);
                if (channel.Value<string>("id") == null) channel["id"] = channelId;
                Remember(channel);
                return _threadParents.TryGetValue(channelId, out var parent) ? parent : null;
            }
            catch (Exception ex) when (ex is ChatApiException || ex is OperationCanceledException)
            {
                _logger.Debug("Discord: the channel could not be looked up: " + Describe(ex, _token));
                return null;
            }
        }

        private void Connected(IRemoteChannelSink sink)
        {
            _backoff?.Reset();
            sink.SetState(ChannelState.Connected);
            _ready?.TrySetResult(null);
        }

        /// <summary>The hub's view of a message, or null for bots (this one included) and system messages.</summary>
        internal ChannelInbound? MapMessage(JObject message)
        {
            var author = message["author"] as JObject;
            if (author == null || author.Value<bool?>("bot") == true || author.Value<string>("id") == _botId) return null;
            var kind = message.Value<int?>("type") ?? 0;
            if (kind != 0 && kind != 19) return null; // default and reply; the rest are system messages

            var content = message.Value<string>("content") ?? "";
            var files = (message["attachments"] as JArray)?.OfType<JObject>().Select(Attachment).ToList() ?? new List<ChannelInboundFile>();
            if (content.Length == 0 && files.Count == 0) return null;

            var direct = message["guild_id"] == null || message["guild_id"]!.Type == JTokenType.Null;
            var mentioned = (message["mentions"] as JArray)?.OfType<JObject>().Any(user => user.Value<string>("id") == _botId) == true
                || BotMention.Matches(content).Cast<Match>().Any(match => match.Groups[1].Value == _botId);
            var repliedToBot = ((message["referenced_message"] as JObject)?["author"] as JObject)?.Value<string>("id") == _botId;
            var text = BotMention.Replace(content, match => match.Groups[1].Value == _botId ? "" : match.Value).Trim();
            var command = text.StartsWith("/", StringComparison.Ordinal) || text.StartsWith("!", StringComparison.Ordinal);
            var member = message["member"] as JObject;

            return new ChannelInbound
            {
                Kind = ChannelInboundKind.Message,
                MessageId = message.Value<string>("id") ?? "",
                RoomId = message.Value<string>("channel_id") ?? "",
                UserId = author.Value<string>("id") ?? "",
                UserName = member?.Value<string>("nick") ?? author.Value<string>("global_name") ?? author.Value<string>("username"),
                Direct = direct,
                Addressed = direct || mentioned || repliedToBot || command,
                Text = text,
                At = DateTimeOffset.TryParse(message.Value<string>("timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when) ? when : DateTimeOffset.UtcNow,
                Files = files,
            };
        }

        private ChannelInboundFile Attachment(JObject attachment)
        {
            var url = attachment.Value<string>("url") ?? "";
            return new ChannelInboundFile
            {
                Name = attachment.Value<string>("filename") ?? "file",
                MediaType = attachment.Value<string>("content_type"),
                Size = attachment.Value<long?>("size"),
                // CDN links are signed; the bot token is not sent there.
                Open = async cancellationToken =>
                {
                    if (attachment.Value<long?>("size") > MaxDownloadBytes)
                        throw new ChatApiException(L("파일이 20 MB보다 커서 받지 않았어요.", "The file is larger than 20 MB, so it was not downloaded."));
                    var download = await ChatAdapterSupport.DownloadAsync(_http, () => new HttpRequestMessage(HttpMethod.Get, url), Platform, cancellationToken).ConfigureAwait(false);
                    return download.Body ?? throw new ChatApiException(L("Discord에서 파일을 받지 못했어요(HTTP " + download.Status + ").", "Could not download the file from Discord (HTTP " + download.Status + ")."), download.Status);
                },
            };
        }

        private async Task HandleComponentAsync(IRemoteChannelSink sink, JObject interaction)
        {
            try
            {
                // Deferred update first: Discord wants an answer within 3 s, and the hub edits the message itself.
                var path = "/interactions/" + interaction.Value<string>("id") + "/" + interaction.Value<string>("token") + "/callback";
                await RestAsync(HttpMethod.Post, path, new JObject { ["type"] = 6 }, CancellationToken.None, auth: false).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Warn("Discord: the interaction callback failed: " + Describe(ex, _token, interaction.Value<string>("token")));
            }

            var customId = (interaction["data"] as JObject)?.Value<string>("custom_id");
            if (string.IsNullOrEmpty(customId)) return;
            var user = ((interaction["member"] as JObject)?["user"] ?? interaction["user"]) as JObject;
            if (interaction["channel"] is JObject channel) Remember(channel);
            var action = new ChannelInbound
            {
                Kind = ChannelInboundKind.Action,
                MessageId = (interaction["message"] as JObject)?.Value<string>("id") ?? "",
                RoomId = interaction.Value<string>("channel_id") ?? (interaction["channel"] as JObject)?.Value<string>("id") ?? "",
                UserId = user?.Value<string>("id") ?? "",
                UserName = (interaction["member"] as JObject)?.Value<string>("nick") ?? user?.Value<string>("global_name") ?? user?.Value<string>("username"),
                Direct = interaction["guild_id"] == null || interaction["guild_id"]!.Type == JTokenType.Null,
                Addressed = true,
                ActionId = customId,
                At = DateTimeOffset.UtcNow,
            };
            if (!action.Direct) await PlaceInThreadAsync(action).ConfigureAwait(false);
            sink.Receive(action);
        }

        // ---- sending ----

        public async Task<string?> SendAsync(ChannelOutbound message, CancellationToken cancellationToken)
        {
            var payload = new JObject
            {
                ["content"] = message.Text,
                // Answers never ping @everyone, roles or users.
                ["allowed_mentions"] = new JObject { ["parse"] = new JArray() },
            };
            if (!string.IsNullOrEmpty(message.ReplyTo))
                payload["message_reference"] = new JObject { ["message_id"] = message.ReplyTo, ["fail_if_not_exists"] = false };
            if (message.Buttons.Count > 0) payload["components"] = Components(message.Buttons);

            var path = "/channels/" + Uri.EscapeDataString(TargetChannel(message)) + "/messages";
            JObject sent;
            if (message.File is ChannelOutboundFile file)
            {
                var name = string.IsNullOrEmpty(file.Name) ? "file" : file.Name;
                payload["attachments"] = new JArray(new JObject { ["id"] = 0, ["filename"] = name });
                sent = await RestAsync(HttpMethod.Post, path, null, cancellationToken, auth: true, content: () =>
                {
                    var form = new MultipartFormDataContent();
                    var json = new StringContent(payload.ToString(Formatting.None));
                    json.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    form.Add(json, "payload_json");
                    var bytes = new ByteArrayContent(file.Content);
                    bytes.Headers.ContentType = MediaTypeHeaderValue.Parse(string.IsNullOrEmpty(file.MediaType) ? "application/octet-stream" : file.MediaType);
                    form.Add(bytes, "files[0]", name);
                    return form;
                }).ConfigureAwait(false);
            }
            else
            {
                sent = await RestAsync(HttpMethod.Post, path, payload, cancellationToken, auth: true).ConfigureAwait(false);
            }
            return sent.Value<string>("id");
        }

        public async Task EditAsync(string messageId, ChannelOutbound message, CancellationToken cancellationToken)
        {
            var payload = new JObject
            {
                ["content"] = message.Text,
                ["allowed_mentions"] = new JObject { ["parse"] = new JArray() },
                // An empty list removes the buttons.
                ["components"] = Components(message.Buttons),
            };
            var path = "/channels/" + Uri.EscapeDataString(TargetChannel(message)) + "/messages/" + Uri.EscapeDataString(messageId);
            await RestAsync(new HttpMethod("PATCH"), path, payload, cancellationToken, auth: true).ConfigureAwait(false);
        }

        public Task<string?> AskAsync(ChannelPrompt prompt, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Discord shows approvals as buttons drawn by the hub.");

        /// <summary>A thread is a channel of its own on Discord: messages for a thread go to the thread's id.</summary>
        private static string TargetChannel(ChannelOutbound message) => string.IsNullOrEmpty(message.ThreadId) ? message.RoomId : message.ThreadId!;

        private static JArray Components(IReadOnlyList<ChannelButton> buttons)
        {
            var rows = new JArray();
            for (var i = 0; i < buttons.Count && rows.Count < 5; i += 5)
            {
                rows.Add(new JObject
                {
                    ["type"] = 1,
                    ["components"] = new JArray(buttons.Skip(i).Take(5).Select(button => new JObject
                    {
                        ["type"] = 2,
                        ["style"] = button.Style switch { "primary" => 1, "danger" => 4, _ => 2 },
                        ["label"] = Cut(button.Label, 80),
                        ["custom_id"] = button.Id,
                    })),
                });
            }
            return rows;
        }

        // ---- REST ----

        /// <summary>Calls the REST API and returns the JSON object it answered (empty for 204); a refusal throws without the token.</summary>
        private async Task<JObject> RestAsync(HttpMethod method, string path, JObject? payload, CancellationToken cancellationToken, bool auth, Func<HttpContent>? content = null)
        {
            var url = _apiBase + path;
            var result = await ChatAdapterSupport.SendAsync(_http, () =>
            {
                var request = new HttpRequestMessage(method, url)
                {
                    Content = content != null ? content() : payload != null ? JsonBody(payload) : null,
                };
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                if (auth) request.Headers.TryAddWithoutValidation("Authorization", "Bot " + _token);
                return request;
            }, Platform, cancellationToken, RetryAfter).ConfigureAwait(false);

            if (result.Success) return result.Json ?? new JObject();
            if (result.Status == 401)
                throw new ChatApiException(L("Discord가 봇 토큰을 거부했어요(token rejected). Developer Portal의 Bot 페이지에서 토큰을 확인하세요.",
                    "Discord rejected the bot token (token rejected). Check the token on the Bot page of the Developer Portal."), 401);
            var reason = result.Json?.Value<string>("message");
            throw new ChatApiException("Discord: " + (reason ?? "HTTP " + result.Status.ToString(CultureInfo.InvariantCulture)) + " (" + result.Status.ToString(CultureInfo.InvariantCulture) + ")", result.Status, reason);
        }

        private static TimeSpan? RetryAfter(ChatHttpResult result) => Seconds(result.Json?["retry_after"]);
    }
}
