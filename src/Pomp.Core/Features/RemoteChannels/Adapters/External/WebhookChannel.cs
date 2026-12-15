using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Features.RemoteChannels.Adapters.External;
using Pomp.Hosting;
using Pomp.Json;

namespace Pomp.Features.RemoteChannels.Adapters
{
    /// <summary>External adapter as signed HTTP: POMP listens on loopback and POSTs to an outbound URL (docs/remote-channels.md §8.5).</summary>
    public sealed class WebhookChannelFactory : IRemoteChannelFactory
    {
        public const int DefaultPort = 47620;

        public ChannelTypeInfo Info { get; } = new ChannelTypeInfo
        {
            Id = "webhook",
            Name = "Webhook",
            NameKo = "웹훅",
            Order = 120,
            Help = "Connects a messenger POMP has no built-in adapter for (an in-house messenger, Microsoft Teams, LINE, JANDI, Dooray!, an n8n workflow) "
                + "with signed HTTP: your relay POSTs protocol v1 messages to http://127.0.0.1:<port>/pomp/<connector id>, and POMP POSTs its messages to "
                + "the outbound URL. Both directions carry X-Pomp-Timestamp and an HMAC-SHA256 X-Pomp-Signature. To receive from outside this PC, use a "
                + "tunnel (ngrok, cloudflared). Protocol: docs/remote-channels.md §8.",
            HelpKo = "내장되지 않은 메신저(사내 메신저, Teams, LINE, 잔디, 두레이, n8n 워크플로)를 서명한 HTTP로 연결합니다. "
                + "중계 쪽은 프로토콜 v1 메시지를 http://127.0.0.1:<포트>/pomp/<연결 id>로 POST하고, POMP는 보낼 주소로 POST합니다. "
                + "양방향 모두 X-Pomp-Timestamp와 HMAC-SHA256 X-Pomp-Signature를 붙입니다. 이 PC 밖에서 받으려면 터널(ngrok, cloudflared)을 쓰세요. "
                + "프로토콜은 docs/remote-channels.md §8을 보세요.",
            InboundUrl = "http://127.0.0.1:{listenPort}/pomp/{id}",
            Capabilities = ExternalPeer.DefaultCapabilities(),
            Fields = new[]
            {
                new ChannelConfigField
                {
                    Key = "listenPort", Label = "Listening port", LabelKo = "받는 포트", Type = ChannelFieldType.Number, Required = true,
                    Default = DefaultPort.ToString(CultureInfo.InvariantCulture),
                },
                new ChannelConfigField
                {
                    Key = "outboundUrl", Label = "Outbound URL", LabelKo = "보낼 주소", Type = ChannelFieldType.Url, Required = true,
                    Placeholder = "https://relay.example.com/pomp",
                },
                new ChannelConfigField
                {
                    Key = "secret", Label = "Signing secret", LabelKo = "서명 키", Type = ChannelFieldType.Secret, Required = true,
                },
                new ChannelConfigField
                {
                    Key = "buttons", Label = "Buttons", LabelKo = "버튼", Type = ChannelFieldType.Bool, Advanced = true,
                },
                new ChannelConfigField
                {
                    Key = "edit", Label = "Message edits", LabelKo = "메시지 수정", Type = ChannelFieldType.Bool, Advanced = true,
                },
                new ChannelConfigField
                {
                    Key = "maxMessageLength", Label = "Max message length", LabelKo = "최대 메시지 길이", Type = ChannelFieldType.Number, Advanced = true,
                    Default = ExternalPeer.DefaultMaxMessageLength.ToString(CultureInfo.InvariantCulture),
                },
                new ChannelConfigField
                {
                    Key = "markup", Label = "Formatting", LabelKo = "서식", Type = ChannelFieldType.Select, Default = ChannelMarkup.Markdown, Advanced = true,
                    Options = new[] { ChannelMarkup.Plain, ChannelMarkup.Markdown, ChannelMarkup.Html, ChannelMarkup.Slack },
                },
                ExternalPeer.PrivateFileHostsField(),
            },
        };

        public IRemoteChannelAdapter Create(RemoteChannelContext context) => new WebhookChannelAdapter(context);
    }
}

namespace Pomp.Features.RemoteChannels.Adapters.External
{
    /// <summary>
    /// A minimal HTTP/1.1 receiver on 127.0.0.1 and ::1 (TcpListener: no http.sys URL reservation) for signed adapter messages, and a
    /// signed POST sender. One request per connection; only <c>POST /pomp/&lt;connector id&gt;</c> with a Content-Length or chunked
    /// body of at most 1 MB; a signature is accepted once.
    /// </summary>
    internal sealed class WebhookChannelAdapter : IRemoteChannelAdapter, IRemoteChannelTester
    {
        public const string ConnectorHeader = "X-Pomp-Connector";
        public const string TimestampHeader = "X-Pomp-Timestamp";
        public const string SignatureHeader = "X-Pomp-Signature";
        private const int MaxHeaderBytes = 16 * 1024;
        private const int MaxConnections = 32;
        private const int MaxRememberedSignatures = 10_000;
        private static readonly TimeSpan MaxSkew = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(15);

        private readonly RemoteChannelContext _context;
        private readonly ExternalPeer _peer;
        private readonly object _gate = new object();
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly HashSet<TcpClient> _clients = new HashSet<TcpClient>();
        private readonly List<TcpListener> _listeners = new List<TcpListener>();
        private readonly List<Task> _accepting = new List<Task>();
        private readonly Dictionary<string, long> _seen = new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly Queue<KeyValuePair<string, long>> _seenOrder = new Queue<KeyValuePair<string, long>>();
        private readonly string _path;
        private HttpClient? _http;
        private IRemoteChannelSink? _sink;
        private Settings? _settings;
        private ChannelCapabilities _capabilities = ExternalPeer.DefaultCapabilities();
        private bool _started;
        private bool _stopped;
        private int _nextRequest;

        public WebhookChannelAdapter(RemoteChannelContext context)
        {
            _context = context;
            _peer = new ExternalPeer(context, new[] { context.Value("secret") }, localPaths: false);
            _path = "/pomp/" + context.ConnectorId;
        }

        /// <summary>How long one inbound request may take to arrive.</summary>
        internal TimeSpan ReadTimeout { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>The bound port once started.</summary>
        internal int Port { get; private set; }

        /// <summary>Whether ::1 is bound too.</summary>
        internal bool ListensOnIPv6 { get; private set; }

        internal ExternalPeer Peer => _peer;

        public ChannelCapabilities Capabilities => Volatile.Read(ref _capabilities);

        public Task StartAsync(IRemoteChannelSink sink, CancellationToken cancellationToken)
        {
            var settings = ReadSettings();
            lock (_gate)
            {
                if (_stopped) throw new ObjectDisposedException(nameof(WebhookChannelAdapter));
                if (_started) throw new InvalidOperationException("The adapter was already started.");
                _started = true;
                _sink = sink;
                _settings = settings;
                _capabilities = settings.Capabilities;
            }

            var listeners = Listen(settings.Port);
            var http = ChannelHttp.Create(SendTimeout);
            http.MaxResponseContentBufferSize = ExternalPeer.MaxMessageBytes;
            lock (_gate)
            {
                if (_stopped)
                {
                    foreach (var listener in listeners) listener.Stop();
                    http.Dispose();
                    throw new ObjectDisposedException(nameof(WebhookChannelAdapter));
                }
                _listeners.AddRange(listeners);
                _http = http;
                Port = ((IPEndPoint)listeners[0].LocalEndpoint).Port;
                ListensOnIPv6 = listeners.Count > 1;
                foreach (var listener in listeners) _accepting.Add(Task.Run(() => AcceptAsync(listener)));
            }
            sink.SetCapabilities(settings.Capabilities.Clone());
            sink.SetState(ChannelState.Connected);
            _peer.Log(PompLogLevel.Info, "listening on 127.0.0.1" + (ListensOnIPv6 ? " and [::1]" : "") + ":" + Port + _path + ".");
            return Task.CompletedTask;
        }

        /// <summary>
        /// The Remote tab's test without receiving anything: the port must be free (bound and released at once), and the outbound URL
        /// must answer a signed <c>ping</c> with a 2xx within 15 s.
        /// </summary>
        public async Task<string?> TestAsync(CancellationToken cancellationToken)
        {
            var settings = ReadSettings();
            foreach (var listener in Listen(settings.Port)) listener.Stop();
            using (var http = ChannelHttp.Create(SendTimeout))
            {
                http.MaxResponseContentBufferSize = ExternalPeer.MaxMessageBytes;
                await PostAsync(http, settings, ExternalPeer.Ping(), readAnswer: false, cancellationToken).ConfigureAwait(false);
            }
            return "127.0.0.1:" + settings.Port.ToString(CultureInfo.InvariantCulture) + " ⇄ " + settings.Outbound.Host;
        }

        public async Task<string?> SendAsync(ChannelOutbound message, CancellationToken cancellationToken)
        {
            var capabilities = Capabilities;
            var answer = await PostAsync(ExternalPeer.Send(NextRe(), message, capabilities), cancellationToken).ConfigureAwait(false);
            return ExternalPeer.Str(answer, "messageId");
        }

        public async Task EditAsync(string messageId, ChannelOutbound message, CancellationToken cancellationToken)
        {
            var capabilities = Capabilities;
            if (!capabilities.Edit) throw new NotSupportedException("The webhook connector has message edits turned off.");
            await PostAsync(ExternalPeer.Edit(NextRe(), messageId, message, capabilities), cancellationToken).ConfigureAwait(false);
        }

        public Task<string?> AskAsync(ChannelPrompt prompt, CancellationToken cancellationToken) =>
            throw new NotSupportedException("The webhook connector does not show approvals itself.");

        public async Task StopAsync()
        {
            Task[] accepting;
            lock (_gate)
            {
                if (_stopped) return;
                _stopped = true;
                accepting = _accepting.ToArray();
            }
            CloseAll();
            await Task.WhenAny(Task.WhenAll(accepting), Task.Delay(2000)).ConfigureAwait(false);
            _http?.Dispose();
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_stopped) return;
                _stopped = true;
            }
            CloseAll();
            _http?.Dispose();
        }

        /// <summary>sha256=&lt;hex HMAC-SHA256(secret, timestamp + "." + body)&gt;.</summary>
        internal static byte[] Sign(byte[] secret, string timestamp, byte[] body)
        {
            using var hmac = new HMACSHA256(secret);
            var prefix = Encoding.UTF8.GetBytes(timestamp + ".");
            hmac.TransformBlock(prefix, 0, prefix.Length, null, 0);
            hmac.TransformFinalBlock(body, 0, body.Length);
            return hmac.Hash!;
        }

        internal static string Hex(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return builder.ToString();
        }

        private void CloseAll()
        {
            TcpListener[] listeners;
            TcpClient[] clients;
            lock (_gate)
            {
                listeners = _listeners.ToArray();
                clients = new TcpClient[_clients.Count];
                _clients.CopyTo(clients);
                _clients.Clear();
            }
            _stop.Cancel();
            foreach (var listener in listeners) listener.Stop();
            foreach (var client in clients) client.Dispose();
        }

        private Settings ReadSettings()
        {
            var port = _context.Number("listenPort", WebhookChannelFactory.DefaultPort);
            if (port < 1 || port > 65535)
                throw new RemoteChannelException(PompLanguage.Pick("받는 포트는 1에서 65535 사이여야 해요.", "The listening port must be between 1 and 65535."));
            if (!Uri.TryCreate(_context.Value("outboundUrl"), UriKind.Absolute, out var outbound) || (outbound.Scheme != Uri.UriSchemeHttp && outbound.Scheme != Uri.UriSchemeHttps))
                throw new RemoteChannelException(PompLanguage.Pick("보낼 주소는 http:// 또는 https://로 시작해야 해요.", "The outbound URL must start with http:// or https://."));
            var secret = _context.Value("secret");
            if (secret.Length == 0)
                throw new RemoteChannelException(PompLanguage.Pick("서명 키를 입력하세요.", "Enter the signing secret."));
            var markup = _context.Value("markup", ChannelMarkup.Markdown);
            var capabilities = new ChannelCapabilities
            {
                Buttons = _context.Flag("buttons"),
                Edit = _context.Flag("edit"),
                // Threads cost nothing: a relay that has none never sends one.
                Threads = true,
                MaxMessageLength = Math.Min(Math.Max(_context.Number("maxMessageLength", ExternalPeer.DefaultMaxMessageLength), 100), 100_000),
                Markup = ExternalPeer.IsMarkup(markup) ? markup : ChannelMarkup.Markdown,
            };
            return new Settings(port, outbound, Encoding.UTF8.GetBytes(secret), capabilities);
        }

        /// <summary>Binds 127.0.0.1 and, where the OS has IPv6, ::1 (so <c>localhost</c> works either way); loopback only.</summary>
        private List<TcpListener> Listen(int port)
        {
            var listeners = new List<TcpListener> { Bind(IPAddress.Loopback, port) };
            if (Socket.OSSupportsIPv6)
            {
                try
                {
                    listeners.Add(Bind(IPAddress.IPv6Loopback, ((IPEndPoint)listeners[0].LocalEndpoint).Port));
                }
                catch (RemoteChannelException)
                {
                    listeners[0].Stop();
                    throw;
                }
                catch (SocketException ex)
                {
                    _peer.Log(PompLogLevel.Debug, "IPv6 loopback unavailable (" + ex.SocketErrorCode + "); listening on 127.0.0.1 only.");
                }
            }
            return listeners;
        }

        private static TcpListener Bind(IPAddress address, int port)
        {
            var listener = new TcpListener(address, port);
            try
            {
                listener.ExclusiveAddressUse = true;
                listener.Start();
                return listener;
            }
            catch (SocketException ex)
            {
                listener.Stop();
                if (ex.SocketErrorCode == SocketError.AddressAlreadyInUse || ex.SocketErrorCode == SocketError.AccessDenied)
                {
                    throw new RemoteChannelException(PompLanguage.Pick(
                        port + " 포트를 이미 다른 프로그램이 쓰고 있어요. 다른 포트를 고르세요.",
                        "Port " + port + " is already in use by another program. Choose another port."));
                }
                if (address.AddressFamily == AddressFamily.InterNetworkV6) throw;
                throw new RemoteChannelException(PompLanguage.Pick(port + " 포트로 받지 못해요: ", "Cannot listen on port " + port + ": ") + ex.Message);
            }
        }

        private string NextRe() => "w" + Interlocked.Increment(ref _nextRequest).ToString(CultureInfo.InvariantCulture);

        private Task<JObject?> PostAsync(JObject message, CancellationToken cancellationToken)
        {
            HttpClient? http;
            Settings? settings;
            lock (_gate)
            {
                http = _stopped ? null : _http;
                settings = _settings;
            }
            if (http == null || settings == null)
                throw new IOException(PompLanguage.Pick("웹훅 연결이 시작되지 않았어요.", "The webhook connector is not running."));
            return PostAsync(http, settings, message, readAnswer: true, cancellationToken);
        }

        /// <summary>POSTs one signed message; any 2xx is delivered. With <paramref name="readAnswer"/>, a JSON <c>{ok:false}</c> is a refusal.</summary>
        private async Task<JObject?> PostAsync(HttpClient http, Settings settings, JObject message, bool readAnswer, CancellationToken cancellationToken)
        {
            var body = ExternalPeer.Encode(message);
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            using var request = new HttpRequestMessage(HttpMethod.Post, settings.Outbound) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            request.Headers.ExpectContinue = false;
            request.Headers.TryAddWithoutValidation(ConnectorHeader, _context.ConnectorId);
            request.Headers.TryAddWithoutValidation(TimestampHeader, timestamp);
            request.Headers.TryAddWithoutValidation(SignatureHeader, "sha256=" + Hex(Sign(settings.Secret, timestamp, body)));

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(PompLanguage.Pick("보낼 주소가 15초 안에 답하지 않았어요.", "The outbound URL did not answer within 15 seconds."));
            }
            catch (HttpRequestException ex)
            {
                throw new IOException(PompLanguage.Pick("보낼 주소에 연결하지 못했어요: ", "Could not reach the outbound URL: ") + _peer.Clean((ex.InnerException ?? ex).Message, 200));
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                if (status < 200 || status >= 300)
                    throw new IOException(PompLanguage.Pick("보낼 주소가 HTTP " + status + "로 답했어요.", "The outbound URL answered HTTP " + status + "."));
                if (!readAnswer) return null;
                byte[] bytes;
                try
                {
                    bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                }
                catch (HttpRequestException)
                {
                    throw new IOException(PompLanguage.Pick("보낼 주소의 답이 너무 커요.", "The outbound URL's answer is too large."));
                }
                var text = Encoding.UTF8.GetString(bytes).Trim();
                if (text.Length == 0) return null;
                JObject answer;
                try
                {
                    answer = PompJson.ParseObject(text);
                }
                catch (JsonException)
                {
                    // A 2xx that is not JSON still means delivered.
                    return null;
                }
                if (ExternalPeer.Bool(answer, "ok") == false) throw _peer.Refusal(answer);
                return answer;
            }
        }

        private async Task AcceptAsync(TcpListener listener)
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is ObjectDisposedException || ex is InvalidOperationException || (ex is SocketException && _stop.IsCancellationRequested))
                {
                    return;
                }
                catch (SocketException ex)
                {
                    _peer.Log(PompLogLevel.Debug, "accept failed: " + ex.SocketErrorCode);
                    continue;
                }
                lock (_gate)
                {
                    if (_stopped || _clients.Count >= MaxConnections)
                    {
                        client.Dispose();
                        continue;
                    }
                    _clients.Add(client);
                }
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(ReadTimeout);
                // Socket reads ignore tokens on .NET Framework; closing the client ends a stalled one.
                using var registration = timeout.Token.Register(() => client.Dispose());
                var stream = client.GetStream();
                var status = await HandleAsync(stream, timeout.Token).ConfigureAwait(false);
                if (status == 0) return;
                await WriteStatusAsync(stream, status, timeout.Token).ConfigureAwait(false);
                // Rejected before the body was read: drain a little of it, or closing with unread data resets the connection
                // and the client may never see the answer.
                client.Client.Shutdown(SocketShutdown.Send);
                var drain = new byte[8192];
                var drained = 0;
                int read;
                while (drained < 256 * 1024 && (read = await stream.ReadAsync(drain, 0, drain.Length, timeout.Token).ConfigureAwait(false)) > 0) drained += read;
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is SocketException || ex is OperationCanceledException || ex is InvalidOperationException)
            {
                // The client went away or took too long.
            }
            catch (Exception ex)
            {
                _peer.Log(PompLogLevel.Warning, "request failed: " + _peer.Clean(ex.Message, 200));
            }
            finally
            {
                lock (_gate) _clients.Remove(client);
                client.Dispose();
            }
        }

        /// <summary>The status to answer, or 0 to close without one.</summary>
        private async Task<int> HandleAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            var reader = new HttpReader(stream, cancellationToken);
            var requestLine = await reader.ReadLineAsync(MaxHeaderBytes).ConfigureAwait(false);
            if (requestLine == null) return 0;
            var parts = requestLine.Split(' ');
            if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) return 400;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var headerBytes = requestLine.Length;
            while (true)
            {
                var line = await reader.ReadLineAsync(MaxHeaderBytes).ConfigureAwait(false);
                if (line == null) return 0;
                if (line.Length == 0) break;
                headerBytes += line.Length + 2;
                if (headerBytes > MaxHeaderBytes) return 431;
                var colon = line.IndexOf(':');
                if (colon <= 0) return 400;
                headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
            }

            var target = parts[1];
            var query = target.IndexOf('?');
            if (!string.Equals(query < 0 ? target : target.Substring(0, query), _path, StringComparison.Ordinal)) return 404;
            if (parts[0] != "POST") return 405;

            var chunked = false;
            long length = 0;
            if (headers.TryGetValue("Transfer-Encoding", out var encoding))
            {
                // Proxies and tunnels (ngrok, cloudflared, HTTP/2 front ends) send chunked bodies; nothing else is decoded, and a
                // length next to it would be ambiguous.
                if (!string.Equals(encoding, "chunked", StringComparison.OrdinalIgnoreCase) || headers.ContainsKey("Content-Length")) return 400;
                chunked = true;
            }
            else if (!headers.TryGetValue("Content-Length", out var lengthText)
                || !long.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out length))
            {
                return 411;
            }
            if (length > ExternalPeer.MaxMessageBytes) return 413;

            // Everything the headers alone can prove wrong (connector, stale time, malformed or already used signature) is refused
            // before 100 Continue and before a body buffer exists; only the HMAC needs the body.
            if (!headers.TryGetValue(ConnectorHeader, out var connector) || !string.Equals(connector, _context.ConnectorId, StringComparison.Ordinal)) return 401;
            if (!ReadSignatureHeaders(headers, out var timestamp, out var seconds, out var given))
            {
                _peer.Log(PompLogLevel.Warning, "rejected a request with a missing, malformed or stale signature.");
                return 401;
            }
            var signature = Hex(given);
            if (Seen(signature))
            {
                _peer.Log(PompLogLevel.Warning, "rejected a replayed request.");
                return 401;
            }

            if (headers.TryGetValue("Expect", out var expect) && string.Equals(expect, "100-continue", StringComparison.OrdinalIgnoreCase))
            {
                var go = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                await stream.WriteAsync(go, 0, go.Length, cancellationToken).ConfigureAwait(false);
            }

            byte[] body;
            if (chunked)
            {
                var (decoded, status) = await reader.ReadChunkedAsync(ExternalPeer.MaxMessageBytes).ConfigureAwait(false);
                if (decoded == null) return status;
                body = decoded;
            }
            else
            {
                body = new byte[length];
                if (!await reader.ReadExactAsync(body).ConfigureAwait(false)) return 0;
            }

            byte[] secret;
            lock (_gate) secret = _settings?.Secret ?? Array.Empty<byte>();
            if (secret.Length == 0 || !FixedTimeEquals(given, Sign(secret, timestamp, body)))
            {
                _peer.Log(PompLogLevel.Warning, "rejected a request with a bad signature.");
                return 401;
            }
            if (!Remember(signature, seconds))
            {
                _peer.Log(PompLogLevel.Warning, "rejected a replayed request.");
                return 401;
            }

            JObject message;
            try
            {
                message = PompJson.ParseObject(Encoding.UTF8.GetString(body));
            }
            catch (JsonException)
            {
                return 400;
            }
            var type = ExternalPeer.Str(message, "type");
            if (string.IsNullOrEmpty(type)) return 400;

            IRemoteChannelSink? sink;
            lock (_gate) sink = _stopped ? null : _sink;
            if (sink == null) return 503;
            if (!_peer.Dispatch(message, sink)) _peer.Log(PompLogLevel.Debug, "ignored a " + _peer.Clean(type, 40) + " message.");
            return 202;
        }

        /// <summary>A timestamp inside the ±5 min window and a well-formed <c>sha256=</c> + 64 hex digit signature.</summary>
        private static bool ReadSignatureHeaders(Dictionary<string, string> headers, out string timestamp, out long seconds, out byte[] signature)
        {
            timestamp = "";
            seconds = 0;
            signature = Array.Empty<byte>();
            if (!headers.TryGetValue(TimestampHeader, out var stamp)
                || !long.TryParse(stamp, NumberStyles.None, CultureInfo.InvariantCulture, out seconds)) return false;
            timestamp = stamp;
            if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds) > (long)MaxSkew.TotalSeconds) return false;
            if (!headers.TryGetValue(SignatureHeader, out var header) || !header.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase)) return false;
            var hex = header.Substring(7).Trim();
            if (hex.Length != 64) return false;
            var parsed = FromHex(hex);
            if (parsed == null) return false;
            signature = parsed;
            return true;
        }

        /// <summary>Whether this signature was already accepted (still inside its window).</summary>
        private bool Seen(string signature)
        {
            lock (_gate) return _seen.ContainsKey(signature);
        }

        /// <summary>
        /// Accepts a verified signature once: it is remembered until its timestamp leaves the ±5 min window (at most 10 000 kept;
        /// beyond that the oldest are forgotten first).
        /// </summary>
        private bool Remember(string signature, long seconds)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            lock (_gate)
            {
                while (_seenOrder.Count > 0 && (_seenOrder.Peek().Value < now || _seenOrder.Count >= MaxRememberedSignatures))
                {
                    var old = _seenOrder.Dequeue();
                    if (_seen.TryGetValue(old.Key, out var expiry) && expiry == old.Value) _seen.Remove(old.Key);
                }
                if (_seen.ContainsKey(signature)) return false;
                var until = seconds + (long)MaxSkew.TotalSeconds + 1;
                _seen[signature] = until;
                _seenOrder.Enqueue(new KeyValuePair<string, long>(signature, until));
                return true;
            }
        }

        private static async Task WriteStatusAsync(NetworkStream stream, int status, CancellationToken cancellationToken)
        {
            var head = Encoding.ASCII.GetBytes("HTTP/1.1 " + status.ToString(CultureInfo.InvariantCulture) + " " + Reason(status)
                + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(head, 0, head.Length, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        private static string Reason(int status) => status switch
        {
            202 => "Accepted",
            400 => "Bad Request",
            401 => "Unauthorized",
            404 => "Not Found",
            405 => "Method Not Allowed",
            411 => "Length Required",
            413 => "Payload Too Large",
            431 => "Request Header Fields Too Large",
            503 => "Service Unavailable",
            _ => "Status",
        };

        private static byte[]? FromHex(string hex)
        {
            if (hex.Length == 0 || hex.Length % 2 != 0) return null;
            var bytes = new byte[hex.Length / 2];
            for (var i = 0; i < bytes.Length; i++)
            {
                var high = HexValue(hex[i * 2]);
                var low = HexValue(hex[i * 2 + 1]);
                if (high < 0 || low < 0) return null;
                bytes[i] = (byte)((high << 4) | low);
            }
            return bytes;
        }

        private static int HexValue(char c) =>
            c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;

        /// <summary>Compares in time independent of where the first difference is.</summary>
        private static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            var difference = 0;
            for (var i = 0; i < a.Length; i++) difference |= a[i] ^ b[i];
            return difference == 0;
        }

        private sealed class Settings
        {
            public Settings(int port, Uri outbound, byte[] secret, ChannelCapabilities capabilities)
            {
                Port = port;
                Outbound = outbound;
                Secret = secret;
                Capabilities = capabilities;
            }

            public int Port { get; }
            public Uri Outbound { get; }
            public byte[] Secret { get; }
            public ChannelCapabilities Capabilities { get; }
        }

        /// <summary>CRLF lines, exact byte counts and chunked bodies from a socket, buffering only what was read ahead.</summary>
        private sealed class HttpReader
        {
            private readonly Stream _stream;
            private readonly CancellationToken _cancellationToken;
            private readonly byte[] _buffer = new byte[8192];
            private int _start;
            private int _end;

            public HttpReader(Stream stream, CancellationToken cancellationToken)
            {
                _stream = stream;
                _cancellationToken = cancellationToken;
            }

            /// <summary>The next line without its CRLF; null at the end of the stream or past <paramref name="max"/> bytes.</summary>
            public async Task<string?> ReadLineAsync(int max)
            {
                using var line = new MemoryStream();
                while (true)
                {
                    if (_start == _end && !await FillAsync().ConfigureAwait(false)) return null;
                    var newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                    var stop = newline < 0 ? _end : newline;
                    line.Write(_buffer, _start, stop - _start);
                    if (line.Length > max) return null;
                    _start = newline < 0 ? _end : newline + 1;
                    if (newline < 0) continue;
                    var bytes = line.GetBuffer();
                    var count = (int)line.Length;
                    if (count > 0 && bytes[count - 1] == (byte)'\r') count--;
                    return Encoding.ASCII.GetString(bytes, 0, count);
                }
            }

            public async Task<bool> ReadExactAsync(byte[] target)
            {
                var offset = 0;
                while (offset < target.Length)
                {
                    if (_start == _end && !await FillAsync().ConfigureAwait(false)) return false;
                    var take = Math.Min(target.Length - offset, _end - _start);
                    Buffer.BlockCopy(_buffer, _start, target, offset, take);
                    _start += take;
                    offset += take;
                }
                return true;
            }

            /// <summary>The decoded body, or null with the status to answer (0: the client went away, 400 malformed, 413 too large).</summary>
            public async Task<(byte[]? Body, int Status)> ReadChunkedAsync(int max)
            {
                using var body = new MemoryStream();
                while (true)
                {
                    var sizeLine = await ReadLineAsync(1024).ConfigureAwait(false);
                    if (sizeLine == null) return (null, 0);
                    var semicolon = sizeLine.IndexOf(';');
                    var sizeText = (semicolon < 0 ? sizeLine : sizeLine.Substring(0, semicolon)).Trim();
                    if (sizeText.Length == 0 || sizeText.Length > 8
                        || !int.TryParse(sizeText, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var size) || size < 0) return (null, 400);
                    if (size == 0)
                    {
                        // Trailers up to the blank line.
                        while (true)
                        {
                            var trailer = await ReadLineAsync(MaxHeaderBytes).ConfigureAwait(false);
                            if (trailer == null) return (null, 0);
                            if (trailer.Length == 0) return (body.ToArray(), 0);
                        }
                    }
                    if (body.Length + size > max) return (null, 413);
                    var chunk = new byte[size];
                    if (!await ReadExactAsync(chunk).ConfigureAwait(false)) return (null, 0);
                    body.Write(chunk, 0, size);
                    var end = await ReadLineAsync(2).ConfigureAwait(false);
                    if (end == null) return (null, 0);
                    if (end.Length != 0) return (null, 400);
                }
            }

            private async Task<bool> FillAsync()
            {
                _start = 0;
                _end = await _stream.ReadAsync(_buffer, 0, _buffer.Length, _cancellationToken).ConfigureAwait(false);
                return _end > 0;
            }
        }
    }
}
