using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Internal;
using Pomp.Tools;

namespace Pomp.AgentClients
{
    /// <summary>One ACP session's private stdio server. The descriptor is a capability, never a saved MCP setting.</summary>
    internal sealed partial class AcpMcpServer : IDisposable
    {
        // Only this fixed byte pump goes on the command line. No shell evaluation of the environment,
        // workspace, or MCP messages. Verify the second half of the key before forwarding any stdio:
        // a helper started after VS exited must not trust another process that reused the port.
        private const string Bridge = """
            $ErrorActionPreference = 'Stop'
            $key = [Convert]::FromBase64String($env:POMP_MCP_KEY)
            $env:POMP_MCP_KEY = $null
            $client = [Net.Sockets.TcpClient]::new()
            try {
                $client.Connect([Net.IPAddress]::Loopback, [int]$env:POMP_MCP_PORT)
                $client.NoDelay = $true
                $stream = $client.GetStream()
                $stream.ReadTimeout = 5000
                $stream.Write($key, 0, 32)
                $proof = [IO.BinaryReader]::new($stream).ReadBytes(32)
                if ([Convert]::ToBase64String($proof) -cne [Convert]::ToBase64String($key, 32, 32)) { exit 1 }
                $stream.ReadTimeout = -1
                $up = [Console]::OpenStandardInput().CopyToAsync($stream)
                $down = $stream.CopyToAsync([Console]::OpenStandardOutput())
                [void][Threading.Tasks.Task]::WaitAny([Threading.Tasks.Task[]]@($up, $down))
            } finally {
                $client.Close()
            }
            """;
        private static readonly string EncodedBridge = Convert.ToBase64String(Encoding.Unicode.GetBytes(Bridge));

        private readonly ICustomToolRegistry _registry;
        private readonly HostToolDispatcher _dispatcher;
        private readonly IPompLogger _logger;
        private readonly Func<string, bool> _allowed;
        private readonly Func<CancellationToken> _turnToken;
        private readonly Func<HostToolInvocation, CancellationToken, Task<HostToolResult>>? _control;
        private readonly Action<string, string>? _onToolCall;
        internal AcpEditGate? EditGate { get; }
        private readonly AcpClient? _desktopClient;
        internal string? DesktopScope { get; }
        private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        private readonly byte[] _key = new byte[64];
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly SemaphoreSlim _connections = new SemaphoreSlim(4);
        private readonly SemaphoreSlim _calls = new SemaphoreSlim(8);

        internal AcpMcpServer(ICustomToolRegistry registry, HostToolDispatcher dispatcher, IPompLogger logger,
            Func<string, bool> allowed, Func<CancellationToken> turnToken,
            Func<HostToolInvocation, CancellationToken, Task<HostToolResult>>? control = null, AcpClient? desktopClient = null,
            Action<string, string>? onToolCall = null)
        {
            _registry = registry;
            _dispatcher = dispatcher;
            _logger = logger;
            _allowed = allowed;
            _turnToken = turnToken;
            _control = control;
            _desktopClient = desktopClient;
            _onToolCall = onToolCall;
            if (desktopClient != null) DesktopScope = Guid.NewGuid().ToString("N");
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(_key);
            _listener.Start(4);
            Descriptor = new JObject
            {
                ["name"] = "pomp-vs",
                ["command"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
                ["args"] = new JArray("-NoLogo", "-NoProfile", "-NonInteractive", "-OutputFormat", "Text", "-EncodedCommand", EncodedBridge),
                ["env"] = new JArray(
                    new JObject { ["name"] = "POMP_MCP_PORT", ["value"] = ((IPEndPoint)_listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture) },
                    new JObject { ["name"] = "POMP_MCP_KEY", ["value"] = Convert.ToBase64String(_key) }),
            };
            // Discovery and child workers never receive the parent's orchestration tools.
            if (control != null)
            {
                try { EditGate = new AcpEditGate(); }
                catch { _listener.Stop(); throw; }
            }
            AcceptAsync().Forget(_logger, "ACP MCP listener");
        }

        internal JObject Descriptor { get; }

        public void Dispose()
        {
            _stop.Cancel();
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
                    var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    ServeAsync(client).Forget(_logger, "ACP MCP connection");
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
                    if (!await AuthenticateAsync(stream, closed.Token).ConfigureAwait(false)) return;
                    closed.CancelAfter(Timeout.Infinite);
                    await new Connection(this, stream, closed.Token).ReadAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
                finally
                {
                    closed.Cancel();
                    _connections.Release();
                }
            }
        }

        private async Task<bool> AuthenticateAsync(NetworkStream stream, CancellationToken token)
        {
            var proof = new byte[32];
            for (var offset = 0; offset < proof.Length;)
            {
                var count = await stream.ReadAsync(proof, offset, proof.Length - offset, token).ConfigureAwait(false);
                if (count == 0) return false;
                offset += count;
            }
            var difference = 0;
            for (var i = 0; i < proof.Length; ++i) difference |= proof[i] ^ _key[i];
            if (difference != 0) return false;
            await stream.WriteAsync(_key, proof.Length, proof.Length, token).ConfigureAwait(false);
            return true;
        }
    }
}
