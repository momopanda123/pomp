using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Hosting;

namespace Pomp.Features.RemoteChannels.Adapters.External
{
    /// <summary>One transport connection to an external adapter: a child process's stdio or a WebSocket to a relay.</summary>
    internal interface IExternalLink : IDisposable
    {
        /// <summary>Starts reading in the background: every message text goes to <paramref name="received"/> in order, then <paramref name="closed"/> runs once with a user-facing reason.</summary>
        void Start(Action<string> received, Action<string> closed);

        /// <summary>Sends one message; writes are serialized. Throws <see cref="IOException"/> when the connection is gone.</summary>
        Task SendAsync(string json, CancellationToken cancellationToken);

        /// <summary>Lets the peer go on its own (after <c>shutdown</c>) for up to <paramref name="grace"/>, then forces the end.</summary>
        Task CloseAsync(TimeSpan grace);
    }

    /// <summary>
    /// The stdio and WebSocket runtimes: open a link, send <c>init</c>, wait for <c>hello</c> (15 s), correlate requests with
    /// results (30 s), and reopen the link with backoff when it drops after being connected.
    /// </summary>
    internal abstract class ExternalLinkAdapter : IRemoteChannelAdapter, IRemoteChannelTester
    {
        private readonly object _gate = new object();
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private ChannelBackoff? _backoff;
        private IRemoteChannelSink? _sink;
        private Connection? _current;
        private Task? _stopping;
        private bool _started;
        private int _nextRequest;
        private bool _testing;
        private ChannelCapabilities _capabilities = ExternalPeer.DefaultCapabilities();

        protected ExternalLinkAdapter(RemoteChannelContext context, ExternalPeer peer)
        {
            Context = context;
            Peer = peer;
        }

        protected RemoteChannelContext Context { get; }

        internal ExternalPeer Peer { get; }

        internal TimeSpan HelloTimeout { get; set; } = ExternalPeer.HelloTimeout;

        internal TimeSpan RequestTimeout { get; set; } = ExternalPeer.RequestTimeout;

        /// <summary>The first reconnect delay; it doubles up to <see cref="MaxReconnectDelay"/>.</summary>
        internal TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(1);

        internal TimeSpan MaxReconnectDelay { get; set; } = TimeSpan.FromSeconds(60);

        /// <summary>What the adapter's hello declared.</summary>
        public ChannelCapabilities Capabilities => Volatile.Read(ref _capabilities);

        /// <summary>How long a closing link may take after <c>shutdown</c> before it is forced.</summary>
        protected abstract TimeSpan CloseGrace { get; }

        /// <summary>Opens a new link; throws <see cref="RemoteChannelException"/> with a user-facing reason when it cannot.</summary>
        protected abstract Task<IExternalLink> OpenAsync(CancellationToken cancellationToken);

        public async Task StartAsync(IRemoteChannelSink sink, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (_stopping != null) throw new ObjectDisposedException(GetType().Name);
                if (_started) throw new InvalidOperationException("The adapter was already started.");
                _started = true;
                _sink = sink;
            }
            sink.SetState(ChannelState.Connecting);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
            await ConnectAsync(sink, linked.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// The Remote tab's test: open the link, send <c>init</c> marked <c>test: true</c> (deliver nothing), wait for <c>hello</c>, then
        /// shut down. Returns the name the adapter gave.
        /// </summary>
        public async Task<string?> TestAsync(CancellationToken cancellationToken)
        {
            var sink = new TestSink();
            _testing = true;
            try
            {
                await StartAsync(sink, cancellationToken).ConfigureAwait(false);
                return sink.Identity;
            }
            finally
            {
                await StopAsync().ConfigureAwait(false);
            }
        }

        public async Task<string?> SendAsync(ChannelOutbound message, CancellationToken cancellationToken)
        {
            var capabilities = Capabilities;
            var result = await RequestAsync(re => ExternalPeer.Send(re, message, capabilities), cancellationToken).ConfigureAwait(false);
            return ExternalPeer.Str(result, "messageId");
        }

        public async Task EditAsync(string messageId, ChannelOutbound message, CancellationToken cancellationToken)
        {
            var capabilities = Capabilities;
            if (!capabilities.Edit) throw new NotSupportedException("The external adapter cannot edit messages.");
            await RequestAsync(re => ExternalPeer.Edit(re, messageId, message, capabilities), cancellationToken).ConfigureAwait(false);
        }

        public async Task<string?> AskAsync(ChannelPrompt prompt, CancellationToken cancellationToken)
        {
            if (!Capabilities.Approvals) throw new NotSupportedException("The external adapter does not show approvals itself.");
            var result = await RequestAsync(re => ExternalPeer.Ask(re, prompt), cancellationToken).ConfigureAwait(false);
            return ExternalPeer.Str(result, "messageId");
        }

        public Task StopAsync()
        {
            lock (_gate)
            {
                if (_stopping == null)
                {
                    var connection = _current;
                    _current = null;
                    if (connection != null) connection.Closed = true;
                    _stopping = Task.Run(() => StopCoreAsync(connection));
                }
                return _stopping;
            }
        }

        public void Dispose()
        {
            Connection? connection;
            lock (_gate)
            {
                connection = _current;
                _current = null;
                if (connection != null) connection.Closed = true;
                _stopping ??= Task.CompletedTask;
            }
            _stop.Cancel();
            if (connection == null) return;
            FailPending(connection);
            connection.Link.Dispose();
        }

        private async Task StopCoreAsync(Connection? connection)
        {
            _stop.Cancel();
            if (connection == null) return;
            FailPending(connection);
            try
            {
                var send = connection.Link.SendAsync(ExternalPeer.Serialize(ExternalPeer.Shutdown()), CancellationToken.None);
                _ = send.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                await Task.WhenAny(send, Task.Delay(250)).ConfigureAwait(false);
                await connection.Link.CloseAsync(CloseGrace).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Peer.Log(PompLogLevel.Debug, "closing failed: " + Peer.Clean(ex.Message, 200));
            }
            finally
            {
                connection.Link.Dispose();
            }
        }

        private async Task ConnectAsync(IRemoteChannelSink sink, CancellationToken cancellationToken)
        {
            var link = await OpenAsync(cancellationToken).ConfigureAwait(false);
            var connection = new Connection(link);
            lock (_gate)
            {
                if (_stopping != null)
                {
                    link.Dispose();
                    throw new OperationCanceledException(cancellationToken);
                }
                _current = connection;
            }
            try
            {
                link.Start(text => OnReceived(connection, text), reason => OnClosed(connection, reason));
                using (var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    // One deadline for writing init and receiving hello: an adapter that never reads cannot hang the start.
                    timer.CancelAfter(HelloTimeout);
                    var helloOrTimeout = Task.WhenAny(connection.Hello.Task, Task.Delay(Timeout.Infinite, timer.Token));
                    try
                    {
                        await link.SendAsync(ExternalPeer.Serialize(Peer.Init(_testing)), timer.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException || ex is OperationCanceledException)
                    {
                        // Closed at once (the hello wait reports why) or the deadline passed.
                    }
                    var first = await helloOrTimeout.ConfigureAwait(false);
                    timer.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (first != connection.Hello.Task)
                    {
                        var seconds = ((int)HelloTimeout.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                        throw new RemoteChannelException(PompLanguage.Pick(
                            "외부 어댑터가 " + seconds + "초 안에 hello를 보내지 않았어요. 어댑터가 프로토콜 v1을 따르는지 확인하세요.",
                            "The external adapter did not send hello within " + seconds + " seconds. Check that it speaks protocol v1."));
                    }
                }
                var failure = await connection.Hello.Task.ConfigureAwait(false);
                if (failure != null) throw new RemoteChannelException(failure);

                lock (_gate)
                {
                    if (connection.Closed || _current != connection)
                        throw new RemoteChannelException(connection.CloseReason ?? PompLanguage.Pick("외부 어댑터 연결이 끊겼어요.", "The external adapter disconnected."));
                    connection.Ready = true;
                    connection.ReadyAt = DateTime.UtcNow;
                    // Under the lock so a drop right after this cannot report Reconnecting before Connected.
                    sink.SetState(ChannelState.Connected);
                }
            }
            catch
            {
                lock (_gate)
                {
                    connection.Closed = true;
                    if (_current == connection) _current = null;
                }
                FailPending(connection);
                link.Dispose();
                throw;
            }
        }

        private void OnReceived(Connection connection, string text)
        {
            if (connection.Closed) return;
            var message = Peer.Parse(text);
            if (message == null) return;
            var sink = _sink!;
            try
            {
                switch (ExternalPeer.Str(message, "type"))
                {
                    case "hello":
                        OnHello(connection, message, sink);
                        return;
                    case "result":
                        var re = ExternalPeer.Str(message, "re");
                        if (re == null || !connection.Pending.TryRemove(re, out var pending)) Peer.Log(PompLogLevel.Debug, "ignored a result for no pending request.");
                        else pending.TrySetResult(message);
                        return;
                }
                if (!connection.Hello.Task.IsCompleted && ExternalPeer.Str(message, "type") != "log")
                {
                    Peer.Log(PompLogLevel.Warning, "ignored a message sent before hello.");
                    return;
                }
                if (!Peer.Dispatch(message, sink)) Peer.Log(PompLogLevel.Debug, "ignored an unknown message type: " + Peer.Clean(ExternalPeer.Str(message, "type"), 40));
            }
            catch (Exception ex)
            {
                Peer.Log(PompLogLevel.Warning, "could not handle a message: " + Peer.Clean(ex.Message, 200));
            }
        }

        private void OnHello(Connection connection, JObject hello, IRemoteChannelSink sink)
        {
            var protocol = ExternalPeer.Int(hello, "protocol");
            if (protocol != null && protocol != ExternalPeer.ProtocolVersion)
            {
                connection.Hello.TrySetResult(PompLanguage.Pick(
                    "외부 어댑터가 지원하지 않는 프로토콜 버전(" + protocol.Value.ToString(CultureInfo.InvariantCulture) + ")을 써요. POMP는 v1을 씁니다.",
                    "The external adapter speaks protocol " + protocol.Value.ToString(CultureInfo.InvariantCulture) + "; POMP speaks v1."));
                return;
            }
            var capabilities = ExternalPeer.ReadCapabilities(hello["capabilities"]);
            Volatile.Write(ref _capabilities, capabilities);
            sink.SetCapabilities(capabilities.Clone());
            var name = Peer.Clean(ExternalPeer.Str(hello, "name"), 100);
            if (name.Length > 0) sink.SetIdentity(name);
            Peer.Log(PompLogLevel.Info, "hello" + (name.Length > 0 ? " from " + name : "") + ".");
            connection.Hello.TrySetResult(null);
        }

        private void OnClosed(Connection connection, string reason)
        {
            bool reconnect;
            bool longLived;
            string detail;
            lock (_gate)
            {
                detail = Peer.Clean(connection.AbortReason ?? reason, 300);
                connection.CloseReason = detail;
                reconnect = connection.Ready && !connection.Closed && _current == connection && _stopping == null;
                longLived = connection.Ready && DateTime.UtcNow - connection.ReadyAt > TimeSpan.FromSeconds(60);
                connection.Closed = true;
                if (_current == connection) _current = null;
                if (reconnect) _sink!.SetState(ChannelState.Reconnecting, detail);
            }
            connection.Hello.TrySetResult(PompLanguage.Pick("외부 어댑터가 hello 전에 끊겼어요: ", "The external adapter closed before hello: ") + detail);
            FailPending(connection);
            if (!reconnect) return;
            Peer.Log(PompLogLevel.Warning, "disconnected (" + detail + "); reconnecting.");
            _ = Task.Run(() => ReconnectAsync(longLived));
        }

        private async Task ReconnectAsync(bool resetBackoff)
        {
            var backoff = _backoff ??= new ChannelBackoff(ReconnectDelay, MaxReconnectDelay);
            // A link that stayed up a while starts over at the first delay; a crash loop keeps doubling.
            if (resetBackoff) backoff.Reset();
            var token = _stop.Token;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(backoff.Next(), token).ConfigureAwait(false);
                    await ConnectAsync(_sink!, token).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    var detail = ex is RemoteChannelException ? ex.Message : Peer.Clean(ex.Message, 300);
                    Peer.Log(PompLogLevel.Warning, "reconnect failed: " + detail);
                    lock (_gate)
                    {
                        if (_stopping == null) _sink!.SetState(ChannelState.Reconnecting, detail);
                    }
                }
            }
        }

        private async Task<JObject> RequestAsync(Func<string, JObject> build, CancellationToken cancellationToken)
        {
            Connection? connection;
            lock (_gate) connection = _current != null && _current.Ready ? _current : null;
            if (connection == null) throw NotConnected();

            var re = "r" + Interlocked.Increment(ref _nextRequest).ToString(CultureInfo.InvariantCulture);
            var json = ExternalPeer.Serialize(build(re));
            var pending = new TaskCompletionSource<JObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.Pending[re] = pending;
            // One deadline for writing the request and getting its result: an adapter that stops reading blocks the write.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(RequestTimeout);
            try
            {
                lock (_gate)
                {
                    if (connection.Closed) throw NotConnected();
                }
                await connection.Link.SendAsync(json, deadline.Token).ConfigureAwait(false);
                var first = await Task.WhenAny(pending.Task, Task.Delay(Timeout.Infinite, deadline.Token)).ConfigureAwait(false);
                if (first != pending.Task) throw new OperationCanceledException(deadline.Token);
                var result = await pending.Task.ConfigureAwait(false) ?? throw NotConnected();
                if (ExternalPeer.Bool(result, "ok") != true) throw Peer.Refusal(result);
                return result;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                var seconds = ((int)RequestTimeout.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                var message = PompLanguage.Pick(
                    "외부 어댑터가 " + seconds + "초 안에 답하지 않아 연결을 다시 열어요.",
                    "The external adapter did not answer within " + seconds + " seconds; reconnecting.");
                Abandon(connection, message);
                throw new TimeoutException(message);
            }
            finally
            {
                deadline.Cancel();
                connection.Pending.TryRemove(re, out _);
            }
        }

        /// <summary>
        /// Treats a link that missed a deadline as dead: disposing it kills the process tree or aborts the socket, which ends a
        /// blocked write; the read pump then reports the close and the usual reconnect follows.
        /// </summary>
        private void Abandon(Connection connection, string reason)
        {
            lock (_gate)
            {
                if (connection.Closed) return;
                connection.AbortReason ??= reason;
            }
            Peer.Log(PompLogLevel.Warning, "a request missed its deadline; dropping the connection.");
            // Closing a pipe handle can wait for the blocked write to fail; never on the caller's thread.
            _ = Task.Run(() => connection.Link.Dispose());
        }

        private static IOException NotConnected() =>
            new IOException(PompLanguage.Pick("외부 어댑터가 연결되어 있지 않아요.", "The external adapter is not connected."));

        private static void FailPending(Connection connection)
        {
            foreach (var pair in connection.Pending)
            {
                if (connection.Pending.TryRemove(pair.Key, out var pending)) pending.TrySetResult(null);
            }
        }

        private sealed class Connection
        {
            public Connection(IExternalLink link) => Link = link;

            public IExternalLink Link { get; }

            /// <summary>Null once hello arrived; otherwise why the connection cannot start.</summary>
            public TaskCompletionSource<string?> Hello { get; } = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>Requests waiting for their result; null completes one as disconnected.</summary>
            public ConcurrentDictionary<string, TaskCompletionSource<JObject?>> Pending { get; } = new ConcurrentDictionary<string, TaskCompletionSource<JObject?>>(StringComparer.Ordinal);

            /// <summary>Guarded by the adapter's lock.</summary>
            public bool Ready;

            public DateTime ReadyAt;

            /// <summary>Guarded by the adapter's lock; read without it only as a hint.</summary>
            public volatile bool Closed;

            public string? CloseReason;

            /// <summary>Why POMP dropped the link itself (a missed deadline); shown instead of the link's own reason.</summary>
            public string? AbortReason;
        }

        /// <summary>Keeps what a test needs (the adapter's name) and drops anything the adapter delivers anyway.</summary>
        private sealed class TestSink : IRemoteChannelSink
        {
            public string? Identity { get; private set; }

            public void Receive(ChannelInbound inbound)
            {
            }

            public void SetState(ChannelState state, string? detail = null)
            {
            }

            public void SetIdentity(string? identity) => Identity = identity ?? Identity;

            public void SetCapabilities(ChannelCapabilities capabilities)
            {
            }
        }
    }

    internal static class ExternalLinks
    {
        /// <summary>Awaits <paramref name="task"/>, or throws <see cref="OperationCanceledException"/> as soon as the token fires (the task keeps running).</summary>
        public static async Task WithCancellation(Task task, CancellationToken cancellationToken)
        {
            if (!task.IsCompleted && cancellationToken.CanBeCanceled)
            {
                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
                {
                    if (await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false) != task) throw new OperationCanceledException(cancellationToken);
                }
            }
            await task.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads newline-delimited UTF-8 lines from a byte stream without decoding more than one line at a time. Lines longer
    /// than the limit are dropped whole (the callback reports it), a leading BOM and a trailing CR are removed, blank lines are skipped.
    /// </summary>
    internal sealed class ExternalLineReader
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private readonly Stream _stream;
        private readonly int _maxBytes;
        private readonly Action _dropped;
        private readonly byte[] _buffer = new byte[64 * 1024];
        private readonly MemoryStream _line = new MemoryStream();
        private int _start;
        private int _end;
        private bool _first = true;

        public ExternalLineReader(Stream stream, int maxBytes, Action dropped)
        {
            _stream = stream;
            _maxBytes = maxBytes;
            _dropped = dropped;
        }

        /// <summary>The next line, or null at the end of the stream.</summary>
        public async Task<string?> ReadLineAsync()
        {
            var dropping = false;
            while (true)
            {
                if (_start == _end)
                {
                    _start = 0;
                    _end = await _stream.ReadAsync(_buffer, 0, _buffer.Length).ConfigureAwait(false);
                    if (_end == 0)
                    {
                        if (dropping || _line.Length == 0) return null;
                        var last = Decode();
                        return last.Length == 0 ? null : last;
                    }
                }
                var newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                var stop = newline < 0 ? _end : newline;
                if (!dropping)
                {
                    if (_line.Length + (stop - _start) > _maxBytes)
                    {
                        dropping = true;
                        _line.SetLength(0);
                    }
                    else
                    {
                        _line.Write(_buffer, _start, stop - _start);
                    }
                }
                _start = newline < 0 ? _end : newline + 1;
                if (newline < 0) continue;
                if (dropping)
                {
                    dropping = false;
                    _dropped();
                    continue;
                }
                var text = Decode();
                if (text.Length > 0) return text;
            }
        }

        private string Decode()
        {
            var bytes = _line.GetBuffer();
            var offset = 0;
            var count = (int)_line.Length;
            if (_first && count >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                offset = 3;
                count -= 3;
            }
            _first = false;
            if (count > 0 && bytes[offset + count - 1] == (byte)'\r') count--;
            var text = Utf8.GetString(bytes, offset, count);
            _line.SetLength(0);
            return string.IsNullOrWhiteSpace(text) ? "" : text;
        }
    }
}
