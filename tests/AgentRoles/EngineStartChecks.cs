using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Hosting;
using Pomp.Tools;

// dotnet run --project tests/AgentRoles -- --engine-start. Real session and bridge; the engine is a local NDJSON peer that starts slowly.
internal sealed class EngineStartChecks : IOmpProcessLauncher
{
    private const int AnswerSeconds = 6;
    private int launches;

    public IOmpProcess Start(OmpLaunchOptions options)
    {
        if (!options.Arguments.Contains("rpc-ui")) throw new InvalidOperationException("Only chat engines are available.");
        // The bridge's own default is far shorter than a virus scan of a new engine file takes.
        if (options.HandshakeTimeout < TimeSpan.FromSeconds(60)) throw new InvalidOperationException("The engine gets too little time to start: " + options.HandshakeTimeout);
        Interlocked.Increment(ref launches);
        AcpUltraChecks.Peer? peer = null;
        async void Later(JObject frame)
        {
            await Task.Delay(TimeSpan.FromSeconds(AnswerSeconds)).ConfigureAwait(false);
            if (!peer!.HasExited) peer.Reply(frame);
        }
        peer = new AcpUltraChecks.Peer(command =>
        {
            var type = (string?)command["type"];
            var data = type switch
            {
                "get_state" => new JObject { ["sessionId"] = "slow", ["isSettled"] = true },
                "get_available_commands" => JObject.Parse("{commands:[{name:'pomp-permissions',source:'extension'}]}"),
                _ => null,
            };
            var response = new JObject { ["type"] = "response", ["id"] = command["id"], ["command"] = type, ["data"] = data, ["success"] = true };
            if (type != "get_available_commands") return response;
            Later(response);
            return null;
        });
        peer.Reply(new JObject { ["type"] = "ready" });
        return peer;
    }

    /// <summary>An engine that answers late is still starting. Ending it would only make the next attempt start over, just as slowly.</summary>
    internal static void Run(string root)
    {
        HostControlPlaneChecks.EngineCapabilities(root);
        var engine = new EngineStartChecks();
        var env = new OfflineKnowledgeHost(Directory.CreateDirectory(Path.Combine(root, "work")).FullName, Path.Combine(root, "profile"));
        var options = new PompSessionOptions { UserHome = root, UserTeamsDirectory = Path.Combine(root, "teams"), AntigravityCliLocator = () => null,
            Resolver = new OmpExecutableResolver(path => path == Path.Combine(root, "omp.exe"), key => key == "PATH" ? root : null) };
        using var session = new PompSession(new KnowledgeGuardChecks.Approver(), env, env, new CustomToolRegistry(), NullPompLogger.Instance, engine, options);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        session.EnsureStartedAsync(timeout.Token).GetAwaiter().GetResult();
        if (session.Bridge.State != BridgeState.Running || engine.launches != 1)
            throw new InvalidOperationException($"A slow engine was not waited for: {session.Bridge.State} after {engine.launches} starts.");
        Console.WriteLine($"PASS: an engine that lists its commands only after {AnswerSeconds} s is waited for, not started again.");
    }
}
