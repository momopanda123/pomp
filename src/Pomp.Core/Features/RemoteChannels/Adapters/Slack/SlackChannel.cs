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
    /// <summary>Slack through an app in Socket Mode: events and button presses over WebSocket, the Web API for sending.</summary>
    public sealed class SlackChannelFactory : IRemoteChannelFactory
    {
        public ChannelTypeInfo Info { get; } = new ChannelTypeInfo
        {
            Id = "slack",
            Name = "Slack",
            Order = 30,
            // Slack keeps "/" for its own slash commands.
            CommandPrefix = "!",
            Help = "1. api.slack.com/apps → Create New App. Turn on Socket Mode and create an app-level token (xapp-) with connections:write.\n"
                + "2. OAuth & Permissions → bot scopes: chat:write, app_mentions:read, im:history, channels:history, groups:history, files:read, files:write, users:read.\n"
                + "3. Event Subscriptions → bot events: message.im, app_mention (and message.channels / message.groups to follow threads). Turn on Interactivity, and on App Home allow messages from the Messages tab.\n"
                + "4. Install the app, paste the bot token (xoxb-) and the app token here, and invite the bot to channels (/invite @bot).\n"
                + "5. DMs and mentions (@bot) are handled. Slack takes \"/\" for its own commands, so use \"!\": pair with \"!pair CODE\" in a DM, then !help, !new, !stop.",
            HelpKo = "1. api.slack.com/apps → Create New App. Socket Mode를 켜고 connections:write 범위의 앱 수준 토큰(xapp-)을 만듭니다.\n"
                + "2. OAuth & Permissions → 봇 범위: chat:write, app_mentions:read, im:history, channels:history, groups:history, files:read, files:write, users:read.\n"
                + "3. Event Subscriptions → 봇 이벤트: message.im, app_mention(스레드를 따라가려면 message.channels·message.groups도). Interactivity를 켜고, App Home에서 Messages 탭의 메시지를 허용합니다.\n"
                + "4. 앱을 설치하고 봇 토큰(xoxb-)과 앱 토큰을 여기에 넣은 뒤, 채널에 봇을 초대합니다(/invite @봇).\n"
                + "5. DM과 멘션(@봇)을 받습니다. Slack은 \"/\"를 자기 명령으로 가로채므로 \"!\"를 씁니다. 봇 DM에서 \"!pair 코드\"로 페어링하고, !help, !new, !stop을 씁니다.",
            Capabilities = new ChannelCapabilities
            {
                Buttons = true,
                Edit = true,
                Threads = true,
                Attachments = true,
                MaxMessageLength = 3000,
                Markup = ChannelMarkup.Slack,
            },
            Fields = new[]
            {
                new ChannelConfigField
                {
                    Key = "botToken",
                    Label = "Bot token",
                    LabelKo = "봇 토큰",
                    Type = ChannelFieldType.Secret,
                    Required = true,
                    Placeholder = "xoxb-…",
                },
                new ChannelConfigField
                {
                    Key = "appToken",
                    Label = "App token",
                    LabelKo = "앱 토큰",
                    Type = ChannelFieldType.Secret,
                    Required = true,
                    Placeholder = "xapp-…",
                },
                new ChannelConfigField
                {
                    Key = "apiBaseUrl",
                    Label = "API base URL",
                    LabelKo = "API 주소",
                    Type = ChannelFieldType.Url,
                    Default = SlackChannelAdapter.DefaultApiBaseUrl,
                    Advanced = true,
                },
            },
        };

        public IRemoteChannelAdapter Create(RemoteChannelContext context) => new SlackChannelAdapter(context);
    }

    internal sealed class SlackChannelAdapter : IRemoteChannelAdapter, IRemoteChannelTester
    {
        public const string DefaultApiBaseUrl = "https://slack.com/api";
        private const string Platform = "Slack";
        private const int RecentCapacity = 500;

        /// <summary>Web API errors meaning the token itself is refused: retrying cannot help until the settings change.</summary>
        private static readonly HashSet<string> RejectedTokenCodes = new HashSet<string>(StringComparer.Ordinal)
        {
            "invalid_auth", "not_authed", "account_inactive", "token_revoked", "token_expired", "not_allowed_token_type",
        };

        /// <summary>The host Slack serves private files from; the bot token is sent nowhere else.</summary>
        private const string FileHost = "files.slack.com";

        private readonly IPompLogger _logger;
        private readonly string _botToken;
        private readonly string _appToken;
        private readonly string _apiBase;
        private readonly HttpClient _http;
        private readonly object _gate = new object();
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private readonly ConcurrentDictionary<string, string?> _userNames = new ConcurrentDictionary<string, string?>(StringComparer.Ordinal);
        /// <summary>Event ids, and channel + ts, already handled.</summary>
        private readonly ChatRecentKeys _recent = new ChatRecentKeys(RecentCapacity);
        /// <summary>Threads (channel + thread_ts) the bot wrote in: replies there are meant for it.</summary>
        private readonly ChatRecentKeys _botThreads = new ChatRecentKeys(RecentCapacity);
        private Regex? _mention;
        private CancellationTokenSource? _stop;
        private Task? _loop;
        private Task _work = Task.CompletedTask;
        private TaskCompletionSource<Exception?>? _ready;
        private IRemoteChannelSink? _sink;
        private string _botUserId = "";
        private bool _disposed;

        public SlackChannelAdapter(RemoteChannelContext context)
        {
            _logger = context.Logger;
            _botToken = context.Value("botToken");
            _appToken = context.Value("appToken");
            _apiBase = context.Value("apiBaseUrl", DefaultApiBaseUrl).TrimEnd('/');
            _http = ChannelHttp.Create(TimeSpan.FromMinutes(5));
        }

        /// <summary>The first reconnect delay (tests shorten it).</summary>
        internal TimeSpan BackoffMin { get; set; } = TimeSpan.FromSeconds(1);

        /// <summary>Creates the Socket Mode socket (tests simulate a Windows without a WebSocket client).</summary>
        internal Func<ClientWebSocket> CreateSocket { get; set; } = () => new ClientWebSocket();

        /// <summary>How long start waits for the hello envelope before it returns and keeps trying in the background.</summary>
        internal TimeSpan ReadyTimeout { get; set; } = TimeSpan.FromSeconds(15);

        public async Task StartAsync(IRemoteChannelSink sink, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(SlackChannelAdapter));
                if (_loop != null) throw new InvalidOperationException("Already started.");
            }

            var (identity, url) = await ValidateAsync(cancellationToken).ConfigureAwait(false);
            sink.SetIdentity(identity);
            sink.SetState(ChannelState.Connecting);

            var ready = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(SlackChannelAdapter));
                _ready = ready;
                _sink = sink;
                _stop = new CancellationTokenSource();
                var token = _stop.Token;
                _loop = Task.Run(() => RunAsync(sink, url, token));
            }
            var done = await Task.WhenAny(ready.Task, Task.Delay(ReadyTimeout, cancellationToken)).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                await StopAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (done != ready.Task)
            {
                // Not connected: fail (the hub retries) rather than report a connection that never said hello.
                await StopAsync().ConfigureAwait(false);
                throw new ChatApiException(L("Slack Socket Mode가 제때 연결되지 않았어요(hello 없음).", "Slack Socket Mode did not connect in time (no hello)."));
            }
            if (await ready.Task.ConfigureAwait(false) is Exception failure)
            {
                await StopAsync().ConfigureAwait(false);
                throw failure;
            }
            _logger.Info("Slack: started as " + identity + ".");
        }

        /// <summary>The Remote tab's test: both tokens (auth.test, apps.connections.open); the socket is not opened.</summary>
        public async Task<string?> TestAsync(CancellationToken cancellationToken) => (await ValidateAsync(cancellationToken).ConfigureAwait(false)).Identity;

        /// <summary>Checks the WebSocket client and both tokens; returns the bot's identity and a fresh Socket Mode URL.</summary>
        private async Task<(string? Identity, string Url)> ValidateAsync(CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(_botToken)) throw new ChatApiException(L("Slack 봇 토큰이 없어요.", "The Slack bot token is missing."));
            if (string.IsNullOrEmpty(_appToken)) throw new ChatApiException(L("Slack 앱 토큰이 없어요.", "The Slack app token is missing."));
            EnsureWebSocketClient(CreateSocket, Platform);
            var auth = await ApiAsync("auth.test", null, _botToken, cancellationToken).ConfigureAwait(false);
            _botUserId = auth.Value<string>("user_id") ?? "";
            _mention = new Regex("<@" + Regex.Escape(_botUserId) + @"(\|[^>]*)?>\s?", RegexOptions.CultureInvariant);
            var url = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var user = auth.Value<string>("user");
            return (string.IsNullOrEmpty(user) ? null : "@" + user, url);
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

        // ---- Socket Mode ----

        /// <summary>A fresh Socket Mode URL (each one is good for a single connection).</summary>
        private async Task<string> OpenConnectionAsync(CancellationToken cancellationToken)
        {
            var open = await ApiAsync("apps.connections.open", null, _appToken, cancellationToken).ConfigureAwait(false);
            var url = open.Value<string>("url");
            if (string.IsNullOrEmpty(url)) throw new ChatApiException(L("Slack이 Socket Mode 주소를 주지 않았어요.", "Slack gave no Socket Mode address."));
            return url!;
        }

        private async Task RunAsync(IRemoteChannelSink sink, string firstUrl, CancellationToken cancellationToken)
        {
            var backoff = new ChannelBackoff(BackoffMin);
            string? url = firstUrl;
            while (!cancellationToken.IsCancellationRequested)
            {
                var asked = false;
                string? refusal = null;
                try
                {
                    url ??= await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                    var connectUrl = url;
                    url = null;
                    asked = await RunSessionAsync(sink, connectUrl, backoff, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested) { break; }
                catch (RemoteChannelFatalException ex)
                {
                    // A revoked token or a disabled Socket Mode link: reconnecting cannot help until the settings change.
                    Refused(ex.Message);
                    break;
                }
                catch (Exception ex)
                {
                    _logger.Warn("Slack: the Socket Mode connection failed: " + Describe(ex, _botToken, _appToken));
                    // Another refusal from Slack (e.g. ratelimited): show why while retrying slowly.
                    if (ex is ChatApiException api && api.Code != null) refusal = ex.Message;
                }
                if (cancellationToken.IsCancellationRequested) break;
                if (asked) continue; // Slack asked for a new connection: open it at once.
                if (refusal != null) sink.SetState(ChannelState.Error, refusal);
                else sink.SetState(ChannelState.Reconnecting, L("Slack에 다시 연결하는 중이에요.", "Reconnecting to Slack."));
                try { await Task.Delay(backoff.Next(), cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }

        /// <summary>Serves one connection; true when Slack asked to reconnect (a disconnect envelope).</summary>
        private async Task<bool> RunSessionAsync(IRemoteChannelSink sink, string url, ChannelBackoff backoff, CancellationToken cancellationToken)
        {
            using var socket = CreateSocket();
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(15));
                await socket.ConnectAsync(new Uri(url), connect.Token).ConfigureAwait(false);
            }
            using var abort = cancellationToken.Register(() => socket.Abort());
            while (true)
            {
                var text = await ReceiveTextAsync(socket, cancellationToken).ConfigureAwait(false);
                if (text == null) return false;
                var envelope = ParseObject(text);
                if (envelope == null) continue;

                // Ack first: Slack resends an envelope that is not acknowledged within 3 s.
                if (envelope.Value<string>("envelope_id") is string envelopeId && envelopeId.Length > 0)
                    await SendFrameAsync(socket, new JObject { ["envelope_id"] = envelopeId }, cancellationToken).ConfigureAwait(false);

                switch (envelope.Value<string>("type"))
                {
                    case "hello":
                        backoff.Reset();
                        sink.SetState(ChannelState.Connected);
                        _ready?.TrySetResult(null);
                        break;
                    case "disconnect":
                        var reason = envelope.Value<string>("reason");
                        _logger.Info("Slack: disconnect requested (" + reason + ").");
                        try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).ConfigureAwait(false); }
                        catch (Exception) { }
                        // link_disabled: Socket Mode was turned off or the app was uninstalled; a new connection would be refused too.
                        if (reason == "link_disabled")
                            throw new RemoteChannelFatalException(L("Slack 앱의 Socket Mode가 꺼졌거나 앱이 제거됐어요(link_disabled). 앱 설정을 확인하고 연결을 다시 켜세요.",
                                "Slack turned off this app's Socket Mode link or the app was removed (link_disabled). Check the app settings and switch the connection on again."));
                        return true;
                    case "events_api":
                        if (envelope["payload"] is JObject eventPayload) Enqueue(() => HandleEventAsync(sink, eventPayload));
                        break;
                    case "interactive":
                        if (envelope["payload"] is JObject interaction) Enqueue(() => HandleInteractionAsync(sink, interaction));
                        break;
                }
            }
        }

        private async Task SendFrameAsync(WebSocket socket, JObject frame, CancellationToken cancellationToken)
        {
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { await SendTextAsync(socket, frame.ToString(Formatting.None), cancellationToken).ConfigureAwait(false); }
            finally { _sendLock.Release(); }
        }

        /// <summary>Handles events one after another, in arrival order, off the socket loop.</summary>
        private void Enqueue(Func<Task> handle)
        {
            lock (_gate)
            {
                _work = _work.ContinueWith(async _ =>
                {
                    try { await handle().ConfigureAwait(false); }
                    catch (Exception ex) { _logger.Warn("Slack: an event could not be handled: " + Describe(ex, _botToken, _appToken)); }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            }
        }

        /// <summary>True the first time a key is seen (event ids, and channel + ts so a mention's message and app_mention count once).</summary>
        private bool FirstTime(string key) => _recent.Add(key);

        private async Task HandleEventAsync(IRemoteChannelSink sink, JObject payload)
        {
            if (payload.Value<string>("event_id") is string eventId && !FirstTime("e:" + eventId)) return;
            if (payload["event"] is not JObject e) return;
            var inbound = MapEvent(e);
            if (inbound == null || !FirstTime("m:" + inbound.RoomId + ":" + inbound.MessageId)) return;
            inbound.UserName = await UserNameAsync(inbound.UserId).ConfigureAwait(false);
            sink.Receive(inbound);
        }

        /// <summary>The hub's view of a message or app_mention event, or null for edits, bots (this one included) and other events.</summary>
        internal ChannelInbound? MapEvent(JObject e)
        {
            var type = e.Value<string>("type");
            if (type != "message" && type != "app_mention") return null;
            var subtype = e.Value<string>("subtype");
            if (subtype != null && subtype != "file_share" && subtype != "thread_broadcast") return null;
            var user = e.Value<string>("user");
            // Every bot's message is skipped (not only this bot's): two bots must not answer each other forever.
            if (string.IsNullOrEmpty(user) || user == _botUserId || !string.IsNullOrEmpty(e.Value<string>("bot_id")) || e["bot_profile"] != null) return null;

            var raw = e.Value<string>("text") ?? "";
            var files = (e["files"] as JArray)?.OfType<JObject>().Where(IsPrivateFile).Select(File).ToList() ?? new List<ChannelInboundFile>();
            var channel = e.Value<string>("channel") ?? "";
            var direct = e.Value<string>("channel_type") == "im" || (e["channel_type"] == null && channel.StartsWith("D", StringComparison.Ordinal));
            var mentioned = type == "app_mention" || (_mention != null && _mention.IsMatch(raw));
            var text = Unescape(_mention != null ? _mention.Replace(raw, "") : raw).Trim();
            if (text.Length == 0 && files.Count == 0) return null;
            var command = text.StartsWith("!", StringComparison.Ordinal) || text.StartsWith("/", StringComparison.Ordinal);
            var thread = e.Value<string>("thread_ts");
            var inThreadOfBot = !string.IsNullOrEmpty(thread)
                && (e.Value<string>("parent_user_id") == _botUserId || _botThreads.Contains(channel + ":" + thread));

            return new ChannelInbound
            {
                Kind = ChannelInboundKind.Message,
                MessageId = e.Value<string>("ts") ?? "",
                RoomId = channel,
                ThreadId = e.Value<string>("thread_ts"),
                UserId = user!,
                Direct = direct,
                Addressed = direct || mentioned || command || inThreadOfBot,
                Text = text,
                At = FromUnixSeconds(e.Value<string>("ts")),
                Files = files,
            };
        }

        private async Task HandleInteractionAsync(IRemoteChannelSink sink, JObject payload)
        {
            if (payload.Value<string>("type") != "block_actions") return;
            var action = (payload["actions"] as JArray)?.OfType<JObject>().FirstOrDefault();
            var actionId = action?.Value<string>("action_id");
            var container = payload["container"] as JObject;
            var message = payload["message"] as JObject;
            var channel = (payload["channel"] as JObject)?.Value<string>("id") ?? container?.Value<string>("channel_id");
            if (string.IsNullOrEmpty(actionId) || string.IsNullOrEmpty(channel)) return;
            var user = payload["user"] as JObject;
            var userId = user?.Value<string>("id") ?? "";
            sink.Receive(new ChannelInbound
            {
                Kind = ChannelInboundKind.Action,
                MessageId = container?.Value<string>("message_ts") ?? message?.Value<string>("ts") ?? "",
                RoomId = channel!,
                ThreadId = container?.Value<string>("thread_ts") ?? message?.Value<string>("thread_ts"),
                UserId = userId,
                UserName = await UserNameAsync(userId).ConfigureAwait(false) ?? user?.Value<string>("name") ?? user?.Value<string>("username"),
                Direct = channel!.StartsWith("D", StringComparison.Ordinal),
                Addressed = true,
                ActionId = actionId,
                At = DateTimeOffset.UtcNow,
            });
        }

        /// <summary>A user's display name (users.info, cached); null when it cannot be read (e.g. no users:read scope).</summary>
        private async Task<string?> UserNameAsync(string userId)
        {
            if (string.IsNullOrEmpty(userId)) return null;
            if (_userNames.TryGetValue(userId, out var cached)) return cached;
            string? name = null;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var info = await ApiAsync("users.info?user=" + Uri.EscapeDataString(userId), null, _botToken, timeout.Token, get: true).ConfigureAwait(false);
                var user = info["user"] as JObject;
                var profile = user?["profile"] as JObject;
                name = new[] { profile?.Value<string>("display_name"), profile?.Value<string>("real_name"), user?.Value<string>("real_name"), user?.Value<string>("name") }
                    .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            }
            catch (Exception ex) when (ex is ChatApiException || ex is OperationCanceledException)
            {
                _logger.Debug("Slack: users.info failed: " + Describe(ex, _botToken));
            }
            _userNames[userId] = name;
            return name;
        }

        private ChannelInboundFile File(JObject file) => new ChannelInboundFile
        {
            Name = file.Value<string>("name") ?? "file",
            MediaType = file.Value<string>("mimetype"),
            Size = file.Value<long?>("size"),
            Open = cancellationToken => DownloadAsync(file.Value<string>("url_private_download")!, cancellationToken),
        };

        /// <summary>
        /// A file Slack hosts itself. Remote and external files (Google Drive, Dropbox, …) live elsewhere: the bot token must not go
        /// there and Slack would only answer with a sign-in page, so they are left out.
        /// </summary>
        private bool IsPrivateFile(JObject file)
        {
            if (file.Value<bool?>("is_external") == true || file.Value<string>("filetype") == "remote") return false;
            var mode = file.Value<string>("mode");
            if (mode == "external" || mode == "tombstone" || mode == "hidden_by_limit") return false;
            return Uri.TryCreate(file.Value<string>("url_private_download"), UriKind.Absolute, out var url) && IsFileHost(url);
        }

        /// <summary>Where the bot token may go for a file: https://files.slack.com, or the configured API server (self-hosted tests).</summary>
        private bool IsFileHost(Uri url)
        {
            if (url.Scheme == Uri.UriSchemeHttps && string.Equals(url.Host, FileHost, StringComparison.OrdinalIgnoreCase)) return true;
            return Uri.TryCreate(_apiBase, UriKind.Absolute, out var api)
                && url.Scheme == api.Scheme && string.Equals(url.Host, api.Host, StringComparison.OrdinalIgnoreCase) && url.Port == api.Port;
        }

        /// <summary>Downloads a private file with the bot token, following redirects by hand only while they stay on Slack's file host.</summary>
        private async Task<Stream> DownloadAsync(string url, CancellationToken cancellationToken)
        {
            var current = new Uri(url);
            for (var hop = 0; hop < 5; hop++)
            {
                var target = current;
                if (!IsFileHost(target))
                    throw new ChatApiException(L("Slack 파일이 Slack 밖의 주소로 넘겨져 받지 않았어요.", "The Slack file pointed outside Slack, so it was not downloaded."));
                var download = await ChatAdapterSupport.DownloadAsync(_http, () =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, target);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _botToken);
                    return request;
                }, Platform, cancellationToken).ConfigureAwait(false);
                if (download.Body != null) return download.Body;
                if (download.Status >= 300 && download.Status < 400 && download.Location != null)
                {
                    current = download.Location.IsAbsoluteUri ? download.Location : new Uri(target, download.Location);
                    continue;
                }
                throw new ChatApiException(L("Slack에서 파일을 받지 못했어요(HTTP " + download.Status + ").", "Could not download the file from Slack (HTTP " + download.Status + ")."), download.Status);
            }
            throw new ChatApiException(L("Slack 파일 주소가 너무 많이 넘겨졌어요.", "The Slack file redirected too often."));
        }

        private static string Unescape(string text) => text.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&amp;", "&");

        // ---- sending ----

        public async Task<string?> SendAsync(ChannelOutbound message, CancellationToken cancellationToken)
        {
            if (message.File is ChannelOutboundFile file)
            {
                if (message.Buttons.Count == 0)
                {
                    await UploadAsync(message, file, message.Text, cancellationToken).ConfigureAwait(false);
                    return null;
                }
                // Buttons cannot ride on a file comment: the message first, then the file under it.
                var id = await PostAsync(message, cancellationToken).ConfigureAwait(false);
                await UploadAsync(message, file, null, cancellationToken).ConfigureAwait(false);
                return id;
            }
            return await PostAsync(message, cancellationToken).ConfigureAwait(false);
        }

        private async Task<string?> PostAsync(ChannelOutbound message, CancellationToken cancellationToken)
        {
            var payload = new JObject
            {
                ["channel"] = message.RoomId,
                ["text"] = message.Text,
                ["unfurl_links"] = false,
                ["unfurl_media"] = false,
            };
            if (message.Buttons.Count > 0) payload["blocks"] = Blocks(message);
            if (!string.IsNullOrEmpty(message.ThreadId))
            {
                payload["thread_ts"] = message.ThreadId;
                payload["reply_broadcast"] = false;
                _botThreads.Add(message.RoomId + ":" + message.ThreadId);
            }
            var sent = await ApiAsync("chat.postMessage", payload, _botToken, cancellationToken).ConfigureAwait(false);
            return sent.Value<string>("ts");
        }

        public async Task EditAsync(string messageId, ChannelOutbound message, CancellationToken cancellationToken)
        {
            var payload = new JObject
            {
                ["channel"] = message.RoomId,
                ["ts"] = messageId,
                ["text"] = message.Text,
                // The section alone drops the buttons the message had.
                ["blocks"] = Blocks(message),
            };
            await ApiAsync("chat.update", payload, _botToken, cancellationToken).ConfigureAwait(false);
        }

        public Task<string?> AskAsync(ChannelPrompt prompt, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Slack shows approvals as buttons drawn by the hub.");

        private static JArray Blocks(ChannelOutbound message)
        {
            var blocks = new JArray
            {
                new JObject
                {
                    ["type"] = "section",
                    ["text"] = new JObject { ["type"] = "mrkdwn", ["text"] = message.Text.Length == 0 ? " " : message.Text },
                },
            };
            if (message.Buttons.Count > 0)
            {
                blocks.Add(new JObject
                {
                    ["type"] = "actions",
                    ["elements"] = new JArray(message.Buttons.Take(25).Select(button =>
                    {
                        var element = new JObject
                        {
                            ["type"] = "button",
                            ["text"] = new JObject { ["type"] = "plain_text", ["text"] = Cut(button.Label, 75) },
                            ["action_id"] = button.Id,
                            ["value"] = button.Id,
                        };
                        if (button.Style == "primary" || button.Style == "danger") element["style"] = button.Style;
                        return element;
                    })),
                });
            }
            return blocks;
        }

        /// <summary>The external upload flow: get an upload URL, POST the bytes there (no token: it is pre-signed), then share the file.</summary>
        private async Task UploadAsync(ChannelOutbound message, ChannelOutboundFile file, string? comment, CancellationToken cancellationToken)
        {
            var name = string.IsNullOrEmpty(file.Name) ? "file" : file.Name;
            var ticket = await ApiAsync("files.getUploadURLExternal", null, _botToken, cancellationToken, form: new Dictionary<string, string>
            {
                ["filename"] = name,
                ["length"] = file.Content.Length.ToString(CultureInfo.InvariantCulture),
            }).ConfigureAwait(false);
            var uploadUrl = ticket.Value<string>("upload_url");
            var fileId = ticket.Value<string>("file_id");
            if (string.IsNullOrEmpty(uploadUrl) || string.IsNullOrEmpty(fileId)) throw new ChatApiException(L("Slack이 업로드 주소를 주지 않았어요.", "Slack gave no upload address."));

            var uploaded = await ChatAdapterSupport.SendAsync(_http, () =>
            {
                var bytes = new ByteArrayContent(file.Content);
                bytes.Headers.ContentType = MediaTypeHeaderValue.Parse(string.IsNullOrEmpty(file.MediaType) ? "application/octet-stream" : file.MediaType);
                return new HttpRequestMessage(HttpMethod.Post, uploadUrl) { Content = bytes };
            }, Platform, cancellationToken, null, TimeSpan.FromMinutes(2)).ConfigureAwait(false);
            if (!uploaded.Success) throw new ChatApiException(L("Slack에 파일을 올리지 못했어요(HTTP " + uploaded.Status + ").", "Could not upload the file to Slack (HTTP " + uploaded.Status + ")."), uploaded.Status);

            var complete = new Dictionary<string, string>
            {
                ["files"] = new JArray(new JObject { ["id"] = fileId, ["title"] = name }).ToString(Formatting.None),
                ["channel_id"] = message.RoomId,
            };
            if (!string.IsNullOrEmpty(message.ThreadId))
            {
                complete["thread_ts"] = message.ThreadId!;
                _botThreads.Add(message.RoomId + ":" + message.ThreadId);
            }
            if (!string.IsNullOrEmpty(comment)) complete["initial_comment"] = comment!;
            await ApiAsync("files.completeUploadExternal", null, _botToken, cancellationToken, form: complete).ConfigureAwait(false);
        }

        // ---- Web API ----

        /// <summary>Calls a Web API method; <c>ok:false</c> throws with Slack's error code only.</summary>
        private async Task<JObject> ApiAsync(string method, JObject? payload, string token, CancellationToken cancellationToken, bool get = false, Dictionary<string, string>? form = null)
        {
            var url = _apiBase + "/" + method;
            var result = await ChatAdapterSupport.SendAsync(_http, () =>
            {
                var request = new HttpRequestMessage(get ? HttpMethod.Get : HttpMethod.Post, url)
                {
                    Content = get ? null : form != null ? new FormUrlEncodedContent(form) : payload != null ? JsonBody(payload) : null,
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                return request;
            }, Platform, cancellationToken).ConfigureAwait(false);

            var json = result.Json;
            if (json == null)
                throw new ChatApiException("Slack " + method.Split('?')[0] + ": HTTP " + result.Status.ToString(CultureInfo.InvariantCulture), result.Status);
            if (json.Value<bool?>("ok") != true)
            {
                var code = json.Value<string>("error") ?? "unknown_error";
                if (RejectedTokenCodes.Contains(code)) throw TokenRejected(code, token == _appToken);
                throw new ChatApiException("Slack " + method.Split('?')[0] + ": " + code, result.Status, code);
            }
            return json;
        }

        /// <summary>
        /// Slack refused a token (invalid_auth, token_revoked, …) on any call: fatal at start or test; once running it reports Error
        /// and ends the Socket Mode loop, since retrying cannot help until the settings change.
        /// </summary>
        private RemoteChannelFatalException TokenRejected(string code, bool appToken)
        {
            var message = appToken
                ? L("Slack이 앱 토큰을 거부했어요(" + code + "). Socket Mode를 켜고 connections:write 범위의 xapp 토큰을 넣으세요.",
                    "Slack rejected the app token (" + code + "). Turn on Socket Mode and use an xapp token with connections:write.")
                : L("Slack이 봇 토큰을 거부했어요(" + code + ").", "Slack rejected the bot token (" + code + ").");
            Refused(message);
            return new RemoteChannelFatalException(message);
        }

        /// <summary>Once running: reports Error with the reason and stops receiving (no-op before start and after stop).</summary>
        private void Refused(string message)
        {
            IRemoteChannelSink? sink;
            lock (_gate)
            {
                sink = _stop != null && !_stop.IsCancellationRequested ? _sink : null;
                _stop?.Cancel();
            }
            if (sink == null) return;
            // Still starting: the start fails with the same reason, fatally.
            _ready?.TrySetResult(new RemoteChannelFatalException(message));
            _logger.Warn("Slack: refused (" + message + "); receiving stopped.");
            sink.SetState(ChannelState.Error, message);
        }
    }
}
