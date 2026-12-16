using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using static Pomp.Features.RemoteChannels.Adapters.ChatAdapterSupport;

namespace Pomp.Features.RemoteChannels.Adapters
{
    /// <summary>Telegram through the Bot API: long polling (<c>getUpdates</c>), inline keyboards, forum topics, HTML text.</summary>
    public sealed class TelegramChannelFactory : IRemoteChannelFactory
    {
        public ChannelTypeInfo Info { get; } = new ChannelTypeInfo
        {
            Id = "telegram",
            Name = "Telegram",
            Order = 10,
            Help = "1. In Telegram, talk to @BotFather: /newbot, pick a name and a username, and copy the bot token.\n"
                + "2. Paste the token here and turn the connection on. POMP receives by long polling; the bot must not have a webhook.\n"
                + "3. Send the bot a direct message, or add it to a group and mention it (@bot), reply to it or use /commands.\n"
                + "4. To let the bot see every group message, turn off its privacy mode (@BotFather → /setprivacy); mentions and commands work either way.",
            HelpKo = "1. Telegram에서 @BotFather와 대화합니다. /newbot으로 이름과 사용자 이름을 정하고 봇 토큰을 복사합니다.\n"
                + "2. 토큰을 여기에 붙여 넣고 연결을 켭니다. POMP는 롱 폴링으로 받으므로 봇에 웹훅이 없어야 합니다.\n"
                + "3. 봇에게 DM을 보내거나, 그룹에 봇을 넣고 멘션(@봇), 봇 메시지에 답장, /명령으로 부릅니다.\n"
                + "4. 그룹의 모든 메시지를 봇이 보게 하려면 프라이버시 모드를 끕니다(@BotFather → /setprivacy). 멘션과 명령은 어느 쪽이든 됩니다.",
            Capabilities = new ChannelCapabilities
            {
                Buttons = true,
                Edit = true,
                Threads = true,
                Attachments = true,
                MaxMessageLength = 4096,
                Markup = ChannelMarkup.Html,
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
                    Placeholder = "123456789:AA…",
                },
                new ChannelConfigField
                {
                    Key = "apiBaseUrl",
                    Label = "Bot API server",
                    LabelKo = "Bot API 서버",
                    Type = ChannelFieldType.Url,
                    Default = TelegramChannelAdapter.DefaultApiBaseUrl,
                    Advanced = true,
                },
            },
        };

        public IRemoteChannelAdapter Create(RemoteChannelContext context) => new TelegramChannelAdapter(context);
    }

    internal sealed class TelegramChannelAdapter : IRemoteChannelAdapter, IRemoteChannelTester
    {
        public const string DefaultApiBaseUrl = "https://api.telegram.org";
        private const string Platform = "Telegram";
        private const string OffsetFileName = "telegram-offset.txt";

        private readonly RemoteChannelContext _context;
        private readonly IPompLogger _logger;
        private readonly string _token;
        private readonly string _apiBase;
        // Separate handlers keep the long poll, file downloads and answers out of each other's way: on .NET Framework each handler
        // is its own connection group, limited to two connections per host.
        private readonly HttpClient _http;
        private readonly HttpClient _pollHttp;
        private readonly HttpClient _fileHttp;
        private readonly object _gate = new object();
        private CancellationTokenSource? _stop;
        private Task? _loop;
        private IRemoteChannelSink? _sink;
        private long _botId;
        private string _botUsername = "";
        private long? _offset;
        private bool _disposed;

        public TelegramChannelAdapter(RemoteChannelContext context)
        {
            _context = context;
            _logger = context.Logger;
            _token = context.Value("token");
            _apiBase = context.Value("apiBaseUrl", DefaultApiBaseUrl).TrimEnd('/');
            // Longer than any long poll; each call has its own shorter deadline.
            _http = ChannelHttp.Create(TimeSpan.FromMinutes(5));
            _pollHttp = ChannelHttp.Create(TimeSpan.FromMinutes(5));
            _fileHttp = ChannelHttp.Create(TimeSpan.FromMinutes(5));
        }

        /// <summary>The getUpdates long-poll timeout in seconds (tests shorten it).</summary>
        internal int PollTimeoutSeconds { get; set; } = 50;

        /// <summary>The first reconnect delay (tests shorten it).</summary>
        internal TimeSpan BackoffMin { get; set; } = TimeSpan.FromSeconds(1);

        public async Task StartAsync(IRemoteChannelSink sink, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(TelegramChannelAdapter));
                if (_loop != null) throw new InvalidOperationException("Already started.");
            }

            var identity = await ValidateAsync(cancellationToken).ConfigureAwait(false);
            _offset = LoadOffset();
            sink.SetIdentity(identity);
            sink.SetState(ChannelState.Connected);
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(TelegramChannelAdapter));
                _sink = sink;
                _stop = new CancellationTokenSource();
                var token = _stop.Token;
                _loop = Task.Run(() => PollLoopAsync(sink, token));
            }
            _logger.Info("Telegram: connected as @" + _botUsername + ".");
        }

        /// <summary>The Remote tab's test: the token and the webhook check only; no getUpdates, so no update is consumed.</summary>
        public Task<string?> TestAsync(CancellationToken cancellationToken) => ValidateAsync(cancellationToken);

        /// <summary>Checks the token (getMe) and that no webhook blocks long polling; returns the bot's identity.</summary>
        private async Task<string?> ValidateAsync(CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(_token)) throw new ChatApiException(L("Telegram 봇 토큰이 없어요.", "The Telegram bot token is missing."));
            var me = await CallAsync("getMe", null, cancellationToken).ConfigureAwait(false);
            _botId = me.Value<long?>("id") ?? 0;
            _botUsername = me.Value<string>("username") ?? "";

            var webhook = await CallAsync("getWebhookInfo", null, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(webhook.Value<string>("url")))
            {
                throw new ChatApiException(L("이 봇에는 웹훅이 설정되어 있어 롱 폴링으로 받을 수 없어요. 웹훅을 지우거나(deleteWebhook) 다른 봇을 쓰세요.",
                    "This bot has a webhook set, so POMP cannot receive by long polling. Delete the webhook (deleteWebhook) or use another bot."));
            }
            return _botUsername.Length > 0 ? "@" + _botUsername : me.Value<string>("first_name");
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
            _pollHttp.Dispose();
            _fileHttp.Dispose();
        }

        // ---- receiving ----

        private async Task PollLoopAsync(IRemoteChannelSink sink, CancellationToken cancellationToken)
        {
            var backoff = new ChannelBackoff(BackoffMin);
            var connected = true;
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var payload = new JObject
                    {
                        ["timeout"] = PollTimeoutSeconds,
                        ["allowed_updates"] = new JArray("message", "callback_query"),
                    };
                    if (_offset is long offset) payload["offset"] = offset;
                    var updates = await CallAsync("getUpdates", payload, cancellationToken, TimeSpan.FromSeconds(PollTimeoutSeconds + 15), client: _pollHttp).ConfigureAwait(false) as JArray;
                    if (!connected)
                    {
                        connected = true;
                        sink.SetState(ChannelState.Connected);
                    }
                    backoff.Reset();
                    if (updates == null || updates.Count == 0) continue;

                    foreach (var update in updates)
                    {
                        if (update.Value<long?>("update_id") is long id && (_offset == null || id + 1 > _offset)) _offset = id + 1;
                    }
                    SaveOffset();
                    foreach (var update in updates.OfType<JObject>())
                    {
                        try { await HandleUpdateAsync(sink, update, cancellationToken).ConfigureAwait(false); }
                        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                        {
                            _logger.Warn("Telegram: an update could not be handled: " + Describe(ex, _token));
                        }
                    }
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (RemoteChannelFatalException)
                {
                    // The token was revoked: CallAsync reported the error; polling again cannot help.
                    break;
                }
                catch (Exception ex)
                {
                    connected = false;
                    if (ex is ChatApiException api && api.Status == 409)
                    {
                        sink.SetState(ChannelState.Error, L("다른 프로그램이 같은 봇으로 메시지를 받고 있어요(409 Conflict). 다른 POMP 창이나 봇 서버를 끄세요.",
                            "Another program receives messages with the same bot (409 Conflict). Stop the other POMP window or bot server."));
                    }
                    else
                    {
                        sink.SetState(ChannelState.Reconnecting, L("Telegram에 다시 연결하는 중이에요.", "Reconnecting to Telegram."));
                    }
                    _logger.Warn("Telegram: polling failed: " + Describe(ex, _token));
                    try { await Task.Delay(backoff.Next(), cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }

        private async Task HandleUpdateAsync(IRemoteChannelSink sink, JObject update, CancellationToken cancellationToken)
        {
            if (update["callback_query"] is JObject callback)
            {
                await HandleCallbackAsync(sink, callback, cancellationToken).ConfigureAwait(false);
                return;
            }
            if (update["message"] is JObject message)
            {
                var inbound = MapMessage(message);
                if (inbound != null) sink.Receive(inbound);
            }
        }

        private async Task HandleCallbackAsync(IRemoteChannelSink sink, JObject callback, CancellationToken cancellationToken)
        {
            // Stop the button's spinner first, whatever follows.
            try { await CallAsync("answerCallbackQuery", new JObject { ["callback_query_id"] = callback.Value<string>("id") }, cancellationToken).ConfigureAwait(false); }
            catch (ChatApiException ex) { _logger.Warn("Telegram: answerCallbackQuery failed: " + Describe(ex, _token)); }

            var data = callback.Value<string>("data");
            if (string.IsNullOrEmpty(data) || callback["message"] is not JObject message || message["chat"] is not JObject chat) return;
            var from = callback["from"] as JObject;
            sink.Receive(new ChannelInbound
            {
                Kind = ChannelInboundKind.Action,
                MessageId = Id(message["message_id"]),
                RoomId = Id(chat["id"]),
                RoomName = RoomName(chat),
                ThreadId = TopicOf(message),
                UserId = Id(from?["id"]),
                UserName = UserName(from),
                Direct = chat.Value<string>("type") == "private",
                Addressed = true,
                ActionId = data,
                At = DateTimeOffset.UtcNow,
            });
        }

        /// <summary>The hub's view of a message, or null for the bot's own messages and messages without text or files.</summary>
        internal ChannelInbound? MapMessage(JObject message)
        {
            if (message["chat"] is not JObject chat) return null;
            var from = message["from"] as JObject;
            if (from?.Value<long?>("id") == _botId) return null;

            var text = message.Value<string>("text") is string plain && plain.Length > 0 ? plain : message.Value<string>("caption") ?? "";
            var entities = (message["entities"] ?? message["caption_entities"]) as JArray;
            var files = Files(message);
            if (text.Length == 0 && files.Count == 0) return null;

            var direct = chat.Value<string>("type") == "private";
            var addressed = direct;
            var cuts = new List<(int Start, int Length)>();
            if (entities != null)
            {
                foreach (var entity in entities.OfType<JObject>())
                {
                    var type = entity.Value<string>("type");
                    var start = entity.Value<int?>("offset") ?? -1;
                    var length = entity.Value<int?>("length") ?? 0;
                    if (start < 0 || length <= 0 || start + length > text.Length) continue;
                    var part = text.Substring(start, length);
                    if (type == "mention" && IsMe(part.Substring(1)))
                    {
                        addressed = true;
                        // The mention and one space after it: "@pomp_bot fix this" → "fix this".
                        cuts.Add((start, start + length < text.Length && text[start + length] == ' ' ? length + 1 : length));
                    }
                    else if (type == "text_mention" && (entity["user"] as JObject)?.Value<long?>("id") == _botId)
                    {
                        addressed = true;
                    }
                    else if (type == "bot_command" && start == 0)
                    {
                        var at = part.IndexOf('@');
                        if (at < 0) addressed = true;
                        else if (IsMe(part.Substring(at + 1)))
                        {
                            addressed = true;
                            cuts.Add((at, length - at)); // "/help@pomp_bot" → "/help"
                        }
                    }
                }
            }
            var trimmed = text.TrimStart();
            if (!addressed && trimmed.StartsWith("!", StringComparison.Ordinal)) addressed = true;
            if (!addressed && trimmed.StartsWith("/", StringComparison.Ordinal) && (entities == null || !entities.OfType<JObject>().Any(e => e.Value<string>("type") == "bot_command")))
                addressed = true;
            if (!addressed && message["reply_to_message"] is JObject replied && replied["forum_topic_created"] == null
                && (replied["from"] as JObject)?.Value<long?>("id") == _botId)
                addressed = true;

            foreach (var (start, length) in cuts.OrderByDescending(cut => cut.Start)) text = text.Remove(start, length);
            text = text.Trim();

            return new ChannelInbound
            {
                Kind = ChannelInboundKind.Message,
                MessageId = Id(message["message_id"]),
                RoomId = Id(chat["id"]),
                RoomName = RoomName(chat),
                ThreadId = TopicOf(message),
                UserId = Id(from?["id"]),
                UserName = UserName(from),
                Direct = direct,
                Addressed = addressed,
                Text = text,
                At = message.Value<long?>("date") is long date ? DateTimeOffset.FromUnixTimeSeconds(date) : DateTimeOffset.UtcNow,
                Files = files,
            };
        }

        private bool IsMe(string username) => _botUsername.Length > 0 && string.Equals(username, _botUsername, StringComparison.OrdinalIgnoreCase);

        private List<ChannelInboundFile> Files(JObject message)
        {
            var files = new List<ChannelInboundFile>();
            if (message["photo"] is JArray photos && photos.Count > 0)
            {
                // Telegram lists the sizes from small to large; the largest is the original.
                var largest = photos.OfType<JObject>().OrderBy(p => (long)(p.Value<int?>("width") ?? 0) * (p.Value<int?>("height") ?? 0)).ThenBy(p => p.Value<long?>("file_size") ?? 0).Last();
                files.Add(File(largest.Value<string>("file_id") ?? "", "photo_" + Id(message["message_id"]) + ".jpg", "image/jpeg", largest.Value<long?>("file_size")));
            }
            if (message["document"] is JObject document)
            {
                files.Add(File(document.Value<string>("file_id") ?? "", document.Value<string>("file_name") ?? "document", document.Value<string>("mime_type"), document.Value<long?>("file_size")));
            }
            return files;
        }

        private ChannelInboundFile File(string fileId, string name, string? mediaType, long? size) => new ChannelInboundFile
        {
            Name = name,
            MediaType = mediaType,
            Size = size,
            Open = cancellationToken => DownloadAsync(fileId, cancellationToken),
        };

        private async Task<Stream> DownloadAsync(string fileId, CancellationToken cancellationToken)
        {
            var file = await CallAsync("getFile", new JObject { ["file_id"] = fileId }, cancellationToken).ConfigureAwait(false);
            var path = file.Value<string>("file_path");
            if (string.IsNullOrEmpty(path)) throw new ChatApiException(L("Telegram이 파일 위치를 주지 않았어요.", "Telegram gave no file path."));
            if (file.Value<long?>("file_size") > MaxDownloadBytes)
                throw new ChatApiException(L("파일이 20 MB보다 커서 받지 않았어요.", "The file is larger than 20 MB, so it was not downloaded."));
            var url = _apiBase + "/file/bot" + _token + "/" + path;
            var download = await ChatAdapterSupport.DownloadAsync(_fileHttp, () => new HttpRequestMessage(HttpMethod.Get, url), Platform, cancellationToken).ConfigureAwait(false);
            return download.Body ?? throw new ChatApiException(L("Telegram에서 파일을 받지 못했어요(HTTP " + download.Status + ").", "Could not download the file from Telegram (HTTP " + download.Status + ")."), download.Status);
        }

        // ---- sending ----

        public async Task<string?> SendAsync(ChannelOutbound message, CancellationToken cancellationToken)
        {
            if (message.File == null) return await SendTextAsync(message, cancellationToken).ConfigureAwait(false);

            const int MaxCaption = 1024;
            if (message.Text.Length <= MaxCaption) return await SendDocumentAsync(message, message.Text, message.Buttons, message.ReplyTo, cancellationToken).ConfigureAwait(false);

            // The text does not fit a caption: the text first, then the file under it.
            var id = await SendTextAsync(message, cancellationToken).ConfigureAwait(false);
            await SendDocumentAsync(message, "", Array.Empty<ChannelButton>(), null, cancellationToken).ConfigureAwait(false);
            return id;
        }

        private async Task<string?> SendTextAsync(ChannelOutbound message, CancellationToken cancellationToken)
        {
            var payload = new JObject
            {
                ["chat_id"] = ChatId(message.RoomId),
                ["text"] = message.Text,
                ["link_preview_options"] = new JObject { ["is_disabled"] = true },
            };
            if (message.Markup == ChannelMarkup.Html) payload["parse_mode"] = "HTML";
            AddThreadAndReply(payload, message.ThreadId, message.ReplyTo);
            if (message.Buttons.Count > 0) payload["reply_markup"] = Keyboard(message.Buttons);
            var sent = await WithPlainFallbackAsync(payload, "text", fields => CallAsync("sendMessage", fields, cancellationToken)).ConfigureAwait(false);
            return sent["message_id"] is JToken id ? Id(id) : null;
        }

        private async Task<string?> SendDocumentAsync(ChannelOutbound message, string caption, IReadOnlyList<ChannelButton> buttons, string? replyTo, CancellationToken cancellationToken)
        {
            var file = message.File!;
            var fields = new JObject { ["chat_id"] = ChatId(message.RoomId) };
            if (caption.Length > 0)
            {
                fields["caption"] = caption;
                if (message.Markup == ChannelMarkup.Html) fields["parse_mode"] = "HTML";
            }
            AddThreadAndReply(fields, message.ThreadId, replyTo);
            if (buttons.Count > 0) fields["reply_markup"] = Keyboard(buttons);

            var sent = await WithPlainFallbackAsync(fields, "caption", attempt => CallAsync("sendDocument", null, cancellationToken, content: () =>
            {
                var form = new MultipartFormDataContent();
                foreach (var field in attempt.Properties())
                {
                    var value = field.Value.Type == JTokenType.Object ? field.Value.ToString(Newtonsoft.Json.Formatting.None) : field.Value.ToString();
                    form.Add(new StringContent(value), field.Name);
                }
                var bytes = new ByteArrayContent(file.Content);
                bytes.Headers.ContentType = MediaTypeHeaderValue.Parse(string.IsNullOrEmpty(file.MediaType) ? "application/octet-stream" : file.MediaType);
                form.Add(bytes, "document", string.IsNullOrEmpty(file.Name) ? "file" : file.Name);
                return form;
            })).ConfigureAwait(false);
            return sent["message_id"] is JToken id ? Id(id) : null;
        }

        public async Task EditAsync(string messageId, ChannelOutbound message, CancellationToken cancellationToken)
        {
            var payload = new JObject
            {
                ["chat_id"] = ChatId(message.RoomId),
                ["message_id"] = long.Parse(messageId, CultureInfo.InvariantCulture),
                ["text"] = message.Text,
                ["link_preview_options"] = new JObject { ["is_disabled"] = true },
                // An empty keyboard removes the buttons.
                ["reply_markup"] = Keyboard(message.Buttons),
            };
            if (message.Markup == ChannelMarkup.Html) payload["parse_mode"] = "HTML";
            try { await WithPlainFallbackAsync(payload, "text", fields => CallAsync("editMessageText", fields, cancellationToken)).ConfigureAwait(false); }
            catch (ChatApiException ex) when (ex.Status == 400 && (ex.Code ?? "").IndexOf("message is not modified", StringComparison.OrdinalIgnoreCase) >= 0)
            {
            }
        }

        public Task<string?> AskAsync(ChannelPrompt prompt, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Telegram shows approvals as buttons drawn by the hub.");

        private static readonly Regex HtmlTag = new Regex("<[^<>]*>", RegexOptions.CultureInvariant);

        /// <summary>
        /// Calls with HTML; when Telegram cannot parse it ("can't parse entities"), sends once more as plain text (tags dropped, entities
        /// decoded, no parse_mode) so an answer or an approval is never lost to a formatting slip.
        /// </summary>
        private async Task<JToken> WithPlainFallbackAsync(JObject fields, string textKey, Func<JObject, Task<JToken>> call)
        {
            try { return await call(fields).ConfigureAwait(false); }
            catch (ChatApiException ex) when (ex.Status == 400 && fields["parse_mode"] != null
                && (ex.Code ?? "").IndexOf("can't parse entities", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                _logger.Warn("Telegram: the HTML was refused (" + ex.Code + "); sending plain text.");
                var plain = (JObject)fields.DeepClone();
                plain.Remove("parse_mode");
                plain[textKey] = PlainText(fields.Value<string>(textKey) ?? "");
                return await call(plain).ConfigureAwait(false);
            }
        }

        /// <summary>Telegram HTML as plain text: tags dropped, entities decoded.</summary>
        internal static string PlainText(string html) => WebUtility.HtmlDecode(HtmlTag.Replace(html, ""));

        private static void AddThreadAndReply(JObject payload, string? threadId, string? replyTo)
        {
            if (!string.IsNullOrEmpty(threadId) && long.TryParse(threadId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var thread)) payload["message_thread_id"] = thread;
            if (!string.IsNullOrEmpty(replyTo) && long.TryParse(replyTo, NumberStyles.Integer, CultureInfo.InvariantCulture, out var reply))
                payload["reply_parameters"] = new JObject { ["message_id"] = reply, ["allow_sending_without_reply"] = true };
        }

        private static JObject Keyboard(IReadOnlyList<ChannelButton> buttons)
        {
            var rows = new JArray();
            for (var i = 0; i < buttons.Count; i += 3)
            {
                rows.Add(new JArray(buttons.Skip(i).Take(3).Select(button => new JObject
                {
                    ["text"] = button.Label,
                    ["callback_data"] = button.Id,
                })));
            }
            return new JObject { ["inline_keyboard"] = rows };
        }

        // ---- Bot API ----

        /// <summary>Calls a Bot API method and returns its <c>result</c>; a refusal throws with Telegram's description (never the URL).</summary>
        private async Task<JToken> CallAsync(string method, JObject? payload, CancellationToken cancellationToken, TimeSpan? timeout = null, Func<HttpContent>? content = null, HttpClient? client = null)
        {
            var url = _apiBase + "/bot" + _token + "/" + method;
            var result = await ChatAdapterSupport.SendAsync(client ?? _http, () => new HttpRequestMessage(payload == null && content == null ? HttpMethod.Get : HttpMethod.Post, url)
            {
                Content = content != null ? content() : payload != null ? JsonBody(payload) : null,
            }, Platform, cancellationToken, RetryAfter, timeout).ConfigureAwait(false);

            var json = result.Json;
            if (result.Success && json?.Value<bool?>("ok") == true) return json["result"] ?? JValue.CreateNull();
            var description = json?.Value<string>("description");
            var status = json?.Value<int?>("error_code") ?? result.Status;
            if (status == 401 || status == 404 || result.Status == 401 || result.Status == 404) throw TokenRejected();
            throw new ChatApiException(Platform + " " + method + ": " + (description ?? "HTTP " + result.Status.ToString(CultureInfo.InvariantCulture)), status == 0 ? result.Status : status, description);
        }

        private static TimeSpan? RetryAfter(ChatHttpResult result) => Seconds(result.Json?["parameters"]?["retry_after"]);

        /// <summary>
        /// The Bot API refused the token (401, or 404 for a token it does not know): at start or test it is a fatal error; once running
        /// (revoked with /revoke, bot deleted) it reports Error and ends the poll loop, since retrying cannot help.
        /// </summary>
        private RemoteChannelFatalException TokenRejected()
        {
            var message = L("Telegram이 봇 토큰을 거부했어요(token rejected). @BotFather가 준 토큰을 확인하세요.",
                "Telegram rejected the bot token (token rejected). Check the token @BotFather gave.");
            IRemoteChannelSink? sink;
            lock (_gate)
            {
                sink = _stop != null && !_stop.IsCancellationRequested ? _sink : null;
                _stop?.Cancel();
            }
            if (sink != null)
            {
                _logger.Warn("Telegram: the bot token was rejected; receiving stopped.");
                sink.SetState(ChannelState.Error, message);
            }
            return new RemoteChannelFatalException(message);
        }

        // ---- offset ----

        private string? OffsetPath => string.IsNullOrEmpty(_context.StateDirectory) ? null : Path.Combine(_context.StateDirectory, OffsetFileName);

        /// <summary>The saved offset when it belongs to this bot (update ids are per bot).</summary>
        private long? LoadOffset()
        {
            var path = OffsetPath;
            try
            {
                if (path == null || !System.IO.File.Exists(path)) return null;
                var parts = System.IO.File.ReadAllText(path).Trim().Split(':');
                if (parts.Length == 2 && parts[0] == _botId.ToString(CultureInfo.InvariantCulture)
                    && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset))
                    return offset;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _logger.Warn("Telegram: the update offset could not be read: " + ex.Message);
            }
            return null;
        }

        private void SaveOffset()
        {
            var path = OffsetPath;
            if (path == null || _offset == null) return;
            try
            {
                // Written whole to a temporary file, then swapped in: a crash mid-write never leaves a torn offset (which would replay).
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temporary = path + ".tmp";
                System.IO.File.WriteAllText(temporary, _botId.ToString(CultureInfo.InvariantCulture) + ":" + _offset.Value.ToString(CultureInfo.InvariantCulture));
                if (System.IO.File.Exists(path)) System.IO.File.Replace(temporary, path, null);
                else System.IO.File.Move(temporary, path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _logger.Warn("Telegram: the update offset could not be saved: " + ex.Message);
            }
        }

        // ---- mapping helpers ----

        private static string Id(JToken? token) => token == null || token.Type == JTokenType.Null ? "" : Convert.ToString(((JValue)token).Value, CultureInfo.InvariantCulture) ?? "";

        private static JToken ChatId(string roomId) =>
            long.TryParse(roomId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? new JValue(id) : new JValue(roomId);

        /// <summary>The forum topic of a message (only topic messages; reply chains in plain groups are not threads).</summary>
        private static string? TopicOf(JObject message) =>
            message.Value<bool?>("is_topic_message") == true && message["message_thread_id"] is JToken thread ? Id(thread) : null;

        private static string? RoomName(JObject chat)
        {
            var title = chat.Value<string>("title");
            if (!string.IsNullOrEmpty(title)) return title;
            return UserName(chat);
        }

        private static string? UserName(JObject? user)
        {
            if (user == null) return null;
            var name = ((user.Value<string>("first_name") ?? "") + " " + (user.Value<string>("last_name") ?? "")).Trim();
            if (name.Length > 0) return name;
            var username = user.Value<string>("username");
            return string.IsNullOrEmpty(username) ? null : "@" + username;
        }
    }
}
