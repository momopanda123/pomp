using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;

namespace Pomp.Features.RemoteChannels.Adapters
{
    /// <summary>A failed messenger API call. The message is user-facing and never contains a token or a token-bearing URL.</summary>
    internal sealed class ChatApiException : Exception
    {
        public ChatApiException(string message, int status = 0, string? code = null)
            : base(message)
        {
            Status = status;
            Code = code;
        }

        /// <summary>The HTTP status, or 0 when the server was not reached.</summary>
        public int Status { get; }

        /// <summary>The platform's error code or description (Slack "invalid_auth", Telegram "Conflict: …").</summary>
        public string? Code { get; }
    }

    /// <summary>A download response: a redirect or failure (status and location only), or the body still streaming.</summary>
    internal sealed class ChatDownload
    {
        public ChatDownload(int status, Uri? location, Stream? body)
        {
            Status = status;
            Location = location;
            Body = body;
        }

        public int Status { get; }
        public Uri? Location { get; }
        /// <summary>The body for a 2xx answer; disposing it releases the response. Null otherwise.</summary>
        public Stream? Body { get; }
    }

    /// <summary>A response body that releases its response (and connection) when disposed.</summary>
    internal sealed class ChatResponseStream : Stream
    {
        private readonly Stream _inner;
        private readonly HttpResponseMessage _response;

        public ChatResponseStream(Stream inner, HttpResponseMessage response)
        {
            _inner = inner;
            _response = response;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                _response.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>A thread-safe set that forgets its oldest keys beyond a capacity (dedupe ids, threads the bot wrote in).</summary>
    internal sealed class ChatRecentKeys
    {
        private readonly int _capacity;
        private readonly HashSet<string> _keys = new HashSet<string>(StringComparer.Ordinal);
        private readonly Queue<string> _order = new Queue<string>();

        public ChatRecentKeys(int capacity) => _capacity = capacity;

        /// <summary>Adds the key; false when it was already there.</summary>
        public bool Add(string key)
        {
            lock (_keys)
            {
                if (!_keys.Add(key)) return false;
                _order.Enqueue(key);
                while (_order.Count > _capacity) _keys.Remove(_order.Dequeue());
                return true;
            }
        }

        public bool Contains(string key)
        {
            lock (_keys) return _keys.Contains(key);
        }
    }

    /// <summary>One HTTP response read to the end.</summary>
    internal sealed class ChatHttpResult
    {
        private JObject? _json;
        private bool _parsed;

        public ChatHttpResult(int status, byte[] body, HttpResponseHeaders headers)
        {
            Status = status;
            Body = body;
            Location = headers.Location;
            if (headers.RetryAfter?.Delta is TimeSpan delta) RetryAfter = delta;
        }

        public int Status { get; }
        public byte[] Body { get; }
        public Uri? Location { get; }
        /// <summary>The Retry-After header as a delay, if any.</summary>
        public TimeSpan? RetryAfter { get; }
        public bool Success => Status >= 200 && Status < 300;
        public string Text => Encoding.UTF8.GetString(Body);

        /// <summary>The body as a JSON object, or null when it is not one.</summary>
        public JObject? Json
        {
            get
            {
                if (_parsed) return _json;
                _parsed = true;
                try { _json = ChatAdapterSupport.ParseObject(Text); }
                catch (JsonException) { _json = null; }
                return _json;
            }
        }
    }

    /// <summary>Shared plumbing of the built-in chat adapters (Telegram, Discord, Slack): rate-limited HTTP calls, WebSocket text frames, safe log text.</summary>
    internal static class ChatAdapterSupport
    {
        /// <summary>How often one call is retried after HTTP 429.</summary>
        public const int MaxRateLimitRetries = 2;

        /// <summary>The longest Retry-After honored; a longer one fails the call instead of stalling it.</summary>
        public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(30);

        /// <summary>The default timeout of one API call.</summary>
        public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

        /// <summary>The largest inbound file the hub takes (docs/remote-channels.md §4: 20 MB each); a larger announced size is refused before reading.</summary>
        public const long MaxDownloadBytes = 20L * 1024 * 1024;

        private static readonly Regex UrlPattern = new Regex(@"\b[a-z][a-z0-9+.-]*://\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static string L(string korean, string english) => PompLanguage.Pick(korean, english);

        public static string L(string korean, string english, params object?[] values) => PompLanguage.Pick(korean, english, values);

        /// <summary>Parses a JSON object keeping dates as the strings they are; null when the text is another JSON value.</summary>
        public static JObject? ParseObject(string text)
        {
            using var reader = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None };
            return JToken.ReadFrom(reader) as JObject;
        }

        /// <summary>
        /// Sends a request built by <paramref name="build"/> (called again for each attempt) and reads the whole response. HTTP 429 is
        /// retried at most <see cref="MaxRateLimitRetries"/> times after the delay <paramref name="retryAfter"/> reads from the body
        /// (else the Retry-After header, else one second) when it is at most <see cref="MaxRetryAfter"/>.
        /// </summary>
        public static async Task<ChatHttpResult> SendAsync(HttpClient http, Func<HttpRequestMessage> build, string platform, CancellationToken cancellationToken,
            Func<ChatHttpResult, TimeSpan?>? retryAfter = null, TimeSpan? timeout = null)
        {
            for (var attempt = 0; ; attempt++)
            {
                ChatHttpResult result;
                using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    timeoutCts.CancelAfter(timeout ?? CallTimeout);
                    try
                    {
                        using var request = build();
                        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
                        var body = response.Content == null ? Array.Empty<byte>() : await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                        result = new ChatHttpResult((int)response.StatusCode, body, response.Headers);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new ChatApiException(L("{0} 응답이 너무 늦어요.", "{0} did not answer in time.", platform));
                    }
                    catch (HttpRequestException)
                    {
                        // The inner exception may name the URL, which carries Telegram's token: it is dropped on purpose.
                        throw new ChatApiException(L("{0}에 연결하지 못했어요.", "Could not reach {0}.", platform));
                    }
                }

                if (result.Status == 429 && attempt < MaxRateLimitRetries)
                {
                    var delay = retryAfter?.Invoke(result) ?? result.RetryAfter ?? TimeSpan.FromSeconds(1);
                    if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
                    if (delay <= MaxRetryAfter)
                    {
                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }
                return result;
            }
        }

        /// <summary>
        /// Starts a download without buffering it: answers with the status and redirect location, or with the body as a stream the caller
        /// disposes (the hub copies it with its own size cap). A Content-Length above <see cref="MaxDownloadBytes"/> is refused at once.
        /// HTTP 429 is retried like <see cref="SendAsync"/> (Retry-After header).
        /// </summary>
        public static async Task<ChatDownload> DownloadAsync(HttpClient http, Func<HttpRequestMessage> build, string platform, CancellationToken cancellationToken)
        {
            for (var attempt = 0; ; attempt++)
            {
                HttpResponseMessage response;
                using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    timeoutCts.CancelAfter(CallTimeout);
                    try
                    {
                        using var request = build();
                        response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new ChatApiException(L("{0} 응답이 너무 늦어요.", "{0} did not answer in time.", platform));
                    }
                    catch (HttpRequestException)
                    {
                        throw new ChatApiException(L("{0}에 연결하지 못했어요.", "Could not reach {0}.", platform));
                    }
                }

                var status = (int)response.StatusCode;
                if (status < 200 || status >= 300)
                {
                    var location = response.Headers.Location;
                    var delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1);
                    response.Dispose();
                    if (status == 429 && attempt < MaxRateLimitRetries && delay <= MaxRetryAfter)
                    {
                        await Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    return new ChatDownload(status, location, null);
                }

                try
                {
                    if (response.Content == null)
                    {
                        response.Dispose();
                        return new ChatDownload(status, null, new MemoryStream(Array.Empty<byte>(), writable: false));
                    }
                    if (response.Content.Headers.ContentLength > MaxDownloadBytes)
                        throw new ChatApiException(L("파일이 20 MB보다 커서 받지 않았어요.", "The file is larger than 20 MB, so it was not downloaded."), status);
                    var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    return new ChatDownload(status, null, new ChatResponseStream(body, response));
                }
                catch
                {
                    response.Dispose();
                    throw;
                }
            }
        }

        /// <summary>A UTF-8 JSON body.</summary>
        public static StringContent JsonBody(JToken value) =>
            new StringContent(value.ToString(Formatting.None), Encoding.UTF8, "application/json");

        /// <summary>Seconds (a JSON number or a numeric string) as a delay.</summary>
        public static TimeSpan? Seconds(JToken? token)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float) return TimeSpan.FromSeconds(token.Value<double>());
            return double.TryParse(token.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ? TimeSpan.FromSeconds(seconds) : null;
        }

        /// <summary>Safe log text for an exception: its type and message with URLs and the given secrets removed.</summary>
        public static string Describe(Exception exception, params string?[] secrets)
        {
            var text = exception is ChatApiException ? exception.Message : exception.GetType().Name + ": " + exception.Message;
            text = UrlPattern.Replace(text, "<url>");
            foreach (var secret in secrets)
            {
                if (!string.IsNullOrEmpty(secret)) text = text.Replace(secret, "***");
            }
            return text;
        }

        /// <summary>Unix seconds (with an optional fraction, e.g. Slack's "1700000000.000100") as a time.</summary>
        public static DateTimeOffset FromUnixSeconds(string? value)
        {
            if (value != null && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                return DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(seconds * 1000));
            return DateTimeOffset.UtcNow;
        }

        /// <summary>The next whole text message, or null when the peer closed the connection.</summary>
        public static async Task<string?> ReceiveTextAsync(WebSocket socket, CancellationToken cancellationToken)
        {
            var buffer = new byte[16 * 1024];
            using var message = new MemoryStream();
            while (true)
            {
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                message.Write(buffer, 0, result.Count);
                if (message.Length > 16 * 1024 * 1024) throw new InvalidDataException("WebSocket message too large.");
                if (result.EndOfMessage) return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            }
        }

        /// <summary>Sends one text frame; callers serialize sends on one socket.</summary>
        public static Task SendTextAsync(WebSocket socket, string text, CancellationToken cancellationToken)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            return socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken);
        }

        /// <summary>Waits for a background loop to end, at most <paramref name="limit"/>; never throws.</summary>
        public static async Task WaitQuietlyAsync(Task? task, TimeSpan limit)
        {
            if (task == null) return;
            try { await Task.WhenAny(task, Task.Delay(limit)).ConfigureAwait(false); }
            catch (Exception) { }
        }

        /// <summary>
        /// Throws <see cref="RemoteChannelFatalException"/> when this system has no WebSocket client (Windows 7 under .NET Framework
        /// throws <see cref="PlatformNotSupportedException"/> from the constructor), so start fails clearly instead of reconnecting forever.
        /// </summary>
        public static void EnsureWebSocketClient(Func<ClientWebSocket> create, string platform)
        {
            try { create().Dispose(); }
            catch (PlatformNotSupportedException)
            {
                throw new RemoteChannelFatalException(L(
                    "{0} 연결에는 WebSocket이 필요한데 이 Windows에서는 쓸 수 없어요(Windows 8 이상 필요).",
                    "Connecting to {0} needs WebSockets, which this Windows does not support (Windows 8 or later is required).",
                    platform));
            }
        }

        /// <summary>A button label cut to the platform's limit.</summary>
        public static string Cut(string text, int max)
        {
            if (text.Length <= max) return text;
            var end = Math.Max(0, max - 1); // room for the ellipsis
            // Never keep half of a surrogate pair (an emoji) or a CR without its LF.
            if (end > 0 && char.IsHighSurrogate(text[end - 1])) end--;
            if (end > 0 && text[end - 1] == '\r' && text[end] == '\n') end--;
            return text.Substring(0, end) + "…";
        }
    }
}
