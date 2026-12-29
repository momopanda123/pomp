using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Internal;
using Pomp.Json;
using Pomp.Permissions;
using Pomp.Protocol;
using Pomp.Tools;
using Pomp.Transport;

namespace Pomp.AgentClients
{
    /// <summary>
    /// One ACP session's private MCP server on the loopback interface. The descriptor is a capability, never a saved MCP setting.
    /// It is HTTP because agy waits only about 10 seconds for the tools of a new session and never offers late ones: a stdio helper
    /// can take longer than that just to start on a busy PC. Permission hooks use a separate socket with their own key.
    /// </summary>
    internal sealed partial class AcpMcpServer : IDisposable
    {
        internal const string Name = "pomp-vs";
        // Verify the second half of the key before sending anything: a hook started after VS exited must not trust another
        // process that reused the port.
        internal const string Connect = """
            if (!$client.ConnectAsync([Net.IPAddress]::Loopback, $port).Wait(5000)) { throw 'Connection timeout' }
            $client.NoDelay = $true
            $stream = $client.GetStream()
            $stream.ReadTimeout = $stream.WriteTimeout = 5000
            $stream.Write($key, 0, 32)
            $proof = [IO.BinaryReader]::new($stream).ReadBytes(32)
            if ([Convert]::ToBase64String($proof) -cne [Convert]::ToBase64String($key, 32, 32)) { throw 'Wrong server' }
            """;

        private readonly ICustomToolRegistry _registry;
        private readonly HostToolDispatcher _dispatcher;
        private readonly IPompLogger _logger;
        private readonly Func<string, bool> _allowed;
        private readonly Func<CancellationToken> _turnToken;
        private readonly Func<HostToolInvocation, CancellationToken, Task<HostToolResult>>? _control;
        private readonly Action<string, string>? _onToolCall;
        private readonly Func<AcpToolPolicy>? _toolPolicy;
        private readonly Func<bool>? _readOnlyRun;
        private readonly Func<ISet<string>?>? _disabledTools;
        internal AcpEditGate? EditGate { get; }
        internal bool HasControls => _control != null;
        private readonly AcpClient? _desktopClient;
        private readonly AcpClient? _sessionClient;
        internal string? DesktopScope { get; }
        private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        private readonly HttpListener _http;
        private readonly string _authorization;
        private readonly ConcurrentDictionary<string, McpSession> _sessions = new ConcurrentDictionary<string, McpSession>(StringComparer.Ordinal);
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly SemaphoreSlim _connections = new SemaphoreSlim(32);
        private readonly SemaphoreSlim _calls = new SemaphoreSlim(8);

        internal AcpMcpServer(ICustomToolRegistry registry, HostToolDispatcher dispatcher, IPompLogger logger,
            Func<string, bool> allowed, Func<CancellationToken> turnToken,
            Func<HostToolInvocation, CancellationToken, Task<HostToolResult>>? control = null, AcpClient? desktopClient = null,
            Action<string, string>? onToolCall = null, (string Root, Func<OmpApprovalMode?> Mode)? approvals = null,
            Func<bool>? blockSubagents = null, Func<AcpToolPolicy>? toolPolicy = null,
            Func<bool>? readOnlyRun = null, Func<ISet<string>?>? disabledTools = null, ToolFileRoots roots = default,
            Func<bool>? isolatedCoordinator = null, AcpClient? sessionClient = null)
        {
            _registry = registry;
            _dispatcher = dispatcher;
            _logger = logger;
            _allowed = allowed;
            _turnToken = turnToken;
            _control = control;
            _desktopClient = desktopClient;
            _sessionClient = sessionClient ?? desktopClient;
            _onToolCall = onToolCall;
            _toolPolicy = toolPolicy;
            _readOnlyRun = readOnlyRun;
            _disabledTools = disabledTools;
            if (desktopClient != null) DesktopScope = Guid.NewGuid().ToString("N");
            var secret = new byte[32];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(secret);
            _authorization = "Bearer " + Convert.ToBase64String(secret);
            _http = Listen(out var url);
            Descriptor = new JObject
            {
                ["type"] = "http", ["name"] = Name, ["url"] = url,
                ["headers"] = new JArray(new JObject { ["name"] = "Authorization", ["value"] = _authorization }),
            };
            // Both chat and worker sessions have a per-call permission hook. Discovery never prompts.
            if (approvals is { } policy)
            {
                try
                {
                    _listener.Start(32);
                    EditGate = new AcpEditGate(((IPEndPoint)_listener.LocalEndpoint).Port, policy.Root, name =>
                        _turnToken().IsCancellationRequested || !_allowed(name) ? null : policy.Mode(),
                        roots, blockSubagents, toolPolicy, readOnlyRun, disabledTools, isolatedCoordinator, HasControls);
                    // The parent already gated delegation. Workers cannot request their own edit plan.
                    if (!HasControls) EditGate.Permit();
                }
                catch { _listener.Stop(); _http.Close(); throw; }
                AcceptAsync().Forget(_logger, "ACP permission listener");
            }
            AcceptHttpAsync().Forget(_logger, "ACP MCP listener");
        }

        internal JObject Descriptor { get; }

        public void Dispose()
        {
            _stop.Cancel();
            foreach (var session in _sessions.Values) session.Close();
            _http.Close();
            _listener.Stop();
            EditGate?.Dispose();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    await _connections.WaitAsync(_stop.Token).ConfigureAwait(false);
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                    catch (SocketException ex) when (!_stop.IsCancellationRequested)
                    {
                        // A connection that broke before it was accepted. Later permission checks still need this listener.
                        _connections.Release();
                        _logger.Debug("ACP permission connection failed: " + ex.SocketErrorCode);
                        await Task.Delay(100, _stop.Token).ConfigureAwait(false);
                        continue;
                    }
                    ServeAsync(client).Forget(_logger, "ACP permission check");
                }
            }
            catch (Exception ex) when (_stop.IsCancellationRequested &&
                ex is OperationCanceledException or SocketException or InvalidOperationException) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            using (var closed = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
            using (closed.Token.Register(client.Close)) // Framework NetworkStream reads cannot be cancelled by token alone.
            {
                try
                {
                    client.NoDelay = true;
                    var stream = client.GetStream();
                    closed.CancelAfter(5000);
                    if (!await AuthenticateAsync(stream, EditGate!.Key, closed.Token).ConfigureAwait(false)) return;
                    // One bounded decision per connection.
                    var line = await new NdjsonLineReader(stream, maxLineBytes: 128 * 1024, bufferSize: 1024)
                        .ReadLineAsync(closed.Token).ConfigureAwait(false);
                    if (line.Kind != NdjsonLineKind.Line) return;
                    var answer = EditGate!.Decide(PompJson.ParseObject(line.Text));
                    var bytes = Encoding.UTF8.GetBytes(answer + "\n");
                    await stream.WriteAsync(bytes, 0, bytes.Length, closed.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException or JsonException) { }
                finally
                {
                    closed.Cancel();
                    _connections.Release();
                }
            }
        }

        private static async Task<bool> AuthenticateAsync(NetworkStream stream, byte[] key, CancellationToken token)
        {
            var proof = new byte[32];
            for (var offset = 0; offset < proof.Length;)
            {
                var count = await stream.ReadAsync(proof, offset, proof.Length - offset, token).ConfigureAwait(false);
                if (count == 0) return false;
                offset += count;
            }
            var difference = 0;
            for (var i = 0; i < proof.Length; ++i) difference |= proof[i] ^ key[i];
            if (difference != 0) return false;
            await stream.WriteAsync(key, proof.Length, proof.Length, token).ConfigureAwait(false);
            return true;
        }
    }
}
