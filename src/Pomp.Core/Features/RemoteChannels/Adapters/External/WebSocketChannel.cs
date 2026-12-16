using System;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Pomp.Diagnostics;
using Pomp.Features.RemoteChannels.Adapters.External;
using Pomp.Hosting;

namespace Pomp.Features.RemoteChannels.Adapters
{
    /// <summary>External adapter behind a relay server POMP connects to over WebSocket (docs/remote-channels.md §8.4).</summary>
    public sealed class WebSocketChannelFactory : IRemoteChannelFactory
    {
        public ChannelTypeInfo Info { get; } = new ChannelTypeInfo
        {
            Id = "websocket",
            Name = "WebSocket relay",
            NameKo = "WebSocket 중계",
            Order = 110,
            Help = "Connects a messenger POMP has no built-in adapter for (an in-house messenger, Microsoft Teams, LINE, JANDI, Dooray!, n8n) through a relay "
                + "server you run: POMP connects out to it over WebSocket and exchanges one protocol v1 JSON message per text frame, reconnecting with backoff. "
                + "Protocol: docs/remote-channels.md §8.",
            HelpKo = "내장되지 않은 메신저(사내 메신저, Teams, LINE, 잔디, 두레이, n8n)를 직접 운영하는 중계 서버로 연결합니다. "
                + "POMP가 WebSocket으로 접속해 텍스트 프레임 하나에 프로토콜 v1 JSON 메시지 하나씩 주고받고, 끊기면 백오프 뒤 다시 접속합니다. "
                + "프로토콜은 docs/remote-channels.md §8을 보세요.",
            Capabilities = ExternalPeer.DefaultCapabilities(),
            Fields = new[]
            {
                new ChannelConfigField
                {
                    Key = "url", Label = "Relay URL", LabelKo = "중계 서버 주소", Type = ChannelFieldType.Url, Required = true,
                    Placeholder = "wss://relay.example.com/pomp",
                },
                new ChannelConfigField
                {
                    Key = "token", Label = "Access token", LabelKo = "접속 토큰", Type = ChannelFieldType.Secret,
                },
                ExternalPeer.PrivateFileHostsField(),
            },
        };

        public IRemoteChannelAdapter Create(RemoteChannelContext context) => new WebSocketChannelAdapter(context);
    }
}

namespace Pomp.Features.RemoteChannels.Adapters.External
{
    internal sealed class WebSocketChannelAdapter : ExternalLinkAdapter
    {
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

        public WebSocketChannelAdapter(RemoteChannelContext context)
            : base(context, new ExternalPeer(context, new[] { context.Value("token") }, localPaths: false))
        {
        }

        protected override TimeSpan CloseGrace => TimeSpan.FromSeconds(2);

        /// <summary>Creates the client socket (replaceable by tests to play a system without WebSocket support).</summary>
        internal Func<ClientWebSocket> CreateSocket { get; set; } = () => new ClientWebSocket();

        protected override async Task<IExternalLink> OpenAsync(CancellationToken cancellationToken)
        {
            if (!Uri.TryCreate(Context.Value("url"), UriKind.Absolute, out var url) || (url.Scheme != "ws" && url.Scheme != "wss"))
                throw new RemoteChannelException(PompLanguage.Pick("중계 서버 주소는 ws:// 또는 wss://로 시작해야 해요.", "The relay URL must start with ws:// or wss://."));

            // Windows 7 under .NET Framework has no WebSocket client: a clear, final error instead of PlatformNotSupportedException.
            ChatAdapterSupport.EnsureWebSocketClient(CreateSocket, PompLanguage.Pick("중계 서버", "the relay"));
            var socket = CreateSocket();
            var token = Context.Value("token");
            if (token.Length > 0) socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ConnectTimeout);
            try
            {
                await socket.ConnectAsync(url, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                socket.Dispose();
                throw new RemoteChannelException(PompLanguage.Pick("중계 서버가 15초 안에 응답하지 않았어요.", "The relay did not answer within 15 seconds."));
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                socket.Dispose();
                var reason = Peer.Clean((ex.InnerException ?? ex).Message, 200);
                throw new RemoteChannelException(PompLanguage.Pick("중계 서버에 연결하지 못했어요: ", "Could not connect to the relay: ") + reason);
            }
            Peer.Log(PompLogLevel.Info, "connected to the relay " + url.Host + ".");
            return new ExternalWebSocketLink(socket, Peer);
        }
    }

    /// <summary>One relay connection: a text frame (possibly fragmented) is one message; binary frames are ignored.</summary>
    internal sealed class ExternalWebSocketLink : IExternalLink
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private readonly ClientWebSocket _socket;
        private readonly ExternalPeer _peer;
        private readonly SemaphoreSlim _send = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _closing = new CancellationTokenSource();
        private int _disposed;

        public ExternalWebSocketLink(ClientWebSocket socket, ExternalPeer peer)
        {
            _socket = socket;
            _peer = peer;
        }

        public void Start(Action<string> received, Action<string> closed) => _ = Task.Run(() => PumpAsync(received, closed));

        public async Task SendAsync(string json, CancellationToken cancellationToken)
        {
            var bytes = Utf8.GetBytes(json);
            await _send.WaitAsync(cancellationToken).ConfigureAwait(false);
            Task send;
            try
            {
                // Not the caller's token: cancelling a ClientWebSocket send aborts the socket. A relay that stops reading is
                // handled by the caller's deadline, which disposes this link and so ends the send.
                send = _socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
            }
            catch (Exception ex)
            {
                send = Task.FromException(ex);
            }
            _ = send.ContinueWith(task =>
            {
                _ = task.Exception;
                _send.Release();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            try
            {
                await ExternalLinks.WithCancellation(send, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException || ex is ObjectDisposedException || ex is InvalidOperationException || ex is IOException)
            {
                throw new IOException(PompLanguage.Pick("중계 서버와 연결되어 있지 않아요.", "Not connected to the relay."));
            }
        }

        public async Task CloseAsync(TimeSpan grace)
        {
            try
            {
                using var timeout = new CancellationTokenSource(grace);
                if (await _send.WaitAsync(grace).ConfigureAwait(false))
                {
                    try
                    {
                        if (_socket.State == WebSocketState.Open || _socket.State == WebSocketState.CloseReceived)
                            await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "shutdown", timeout.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        _send.Release();
                    }
                }
            }
            catch (Exception ex) when (ex is WebSocketException || ex is ObjectDisposedException || ex is InvalidOperationException || ex is OperationCanceledException || ex is IOException)
            {
                // Closing best effort; the abort below ends it either way.
            }
            Dispose();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            _closing.Cancel();
            _socket.Abort();
            _socket.Dispose();
        }

        private async Task PumpAsync(Action<string> received, Action<string> closed)
        {
            var buffer = new byte[16 * 1024];
            using var message = new MemoryStream();
            var dropping = false;
            string reason;
            try
            {
                while (true)
                {
                    var result = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), _closing.Token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        reason = PompLanguage.Pick("중계 서버가 연결을 닫았어요.", "The relay closed the connection.")
                            + (string.IsNullOrEmpty(result.CloseStatusDescription) ? "" : " " + _peer.Clean(result.CloseStatusDescription, 100));
                        await AnswerCloseAsync().ConfigureAwait(false);
                        break;
                    }
                    if (!dropping)
                    {
                        if (result.MessageType != WebSocketMessageType.Text)
                        {
                            dropping = true;
                            _peer.Log(PompLogLevel.Debug, "ignored a binary frame.");
                        }
                        else if (message.Length + result.Count > ExternalPeer.MaxMessageBytes)
                        {
                            dropping = true;
                            _peer.Log(PompLogLevel.Warning, "ignored a message larger than 1 MB.");
                        }
                        else
                        {
                            message.Write(buffer, 0, result.Count);
                        }
                    }
                    if (!result.EndOfMessage) continue;
                    if (!dropping && message.Length > 0) received(Utf8.GetString(message.GetBuffer(), 0, (int)message.Length));
                    message.SetLength(0);
                    dropping = false;
                }
            }
            catch (Exception ex) when (ex is WebSocketException || ex is ObjectDisposedException || ex is InvalidOperationException || ex is OperationCanceledException || ex is IOException)
            {
                reason = PompLanguage.Pick("중계 서버와의 연결이 끊겼어요.", "The connection to the relay dropped.");
            }
            closed(reason);
        }

        private async Task AnswerCloseAsync()
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                if (!await _send.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false)) return;
                try
                {
                    if (_socket.State == WebSocketState.CloseReceived)
                        await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token).ConfigureAwait(false);
                }
                finally
                {
                    _send.Release();
                }
            }
            catch (Exception ex) when (ex is WebSocketException || ex is ObjectDisposedException || ex is InvalidOperationException || ex is OperationCanceledException || ex is IOException)
            {
            }
        }
    }
}
