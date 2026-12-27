using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.AgentClients;
using Pomp.Bridge;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Ui;

// The CLI reports efforts for its current model only. Ultra needs them for every model that can be a worker.
internal sealed class AcpLevelsChecks : IUiChannel, IOmpProcessLauncher
{
    private readonly object gate = new object();
    private readonly List<List<string>> processes = new List<List<string>>();
    private JObject? setup;
    public bool IsReady => true;
    public event EventHandler<UiMessage>? MessageReceived;

    public Task PostAsync(UiMessage message, CancellationToken cancellationToken = default)
    {
        if (message.Type == UiMessageTypes.SetupState) lock (gate) setup = message.Payload;
        return Task.CompletedTask;
    }

    public IOmpProcess Start(OmpLaunchOptions options)
    {
        var requests = new List<string>();
        lock (gate) processes.Add(requests);
        string model = "alpha", thinking = "Low";
        return new AcpUltraChecks.Peer(request =>
        {
            var response = new JObject { ["jsonrpc"] = "2.0", ["id"] = request["id"] };
            var method = (string)request["method"]!;
            var value = (string?)request["params"]?["value"];
            lock (gate) requests.Add(value == null ? method : (string)request["params"]!["configId"]! + "=" + value);
            switch (method)
            {
                case "initialize":
                    response["result"] = JObject.Parse("{protocolVersion:1,agentInfo:{version:'1.5.30'},agentCapabilities:{}}");
                    return response;
                case "session/new":
                    break;
                case "session/set_config_option" when value == "stale":
                    response["error"] = JObject.Parse("{code:-32602,message:'refused'}");
                    return response;
                case "session/set_config_option":
                    if ((string?)request["params"]!["configId"] == "model") model = value!; else thinking = value!;
                    break;
                default: throw new InvalidOperationException(request.ToString());
            }
            response["result"] = new JObject { ["sessionId"] = "levels", ["configOptions"] = AcpUltraChecks.Configuration(model, thinking) };
            return response;
        });
    }

    private JToken? Levels(string id)
    {
        lock (gate) return setup?["models"]?.FirstOrDefault(row => (string?)row["id"] == id)?["thinkingLevels"];
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private void Await(Func<bool> done, string label)
    {
        if (!SpinWait.SpinUntil(done, TimeSpan.FromSeconds(30))) throw new InvalidOperationException($"{label}: {setup}");
    }

    private void Command(string model)
    {
        var id = Guid.NewGuid().ToString("N");
        MessageReceived?.Invoke(this, new UiMessage(UiMessageTypes.SetupCommand, new JObject {
            ["requestId"] = id, ["action"] = "setModel", ["provider"] = AcpCatalog.Provider, ["modelId"] = model }));
        Await(() => { lock (gate) return (string?)setup?["requestId"] == id; }, "select " + model);
        Check(setup!["error"] == null, "select " + model + ": " + setup["error"]);
    }

    internal static void Run(string root)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
        var data = Path.Combine(root, "data");
        var file = Path.Combine(data, "credentials", "acp-catalog.json");
        // What 0.7.9 saved: an empty list for every model but the current one.
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{\"models\":[{\"provider\":\"antigravity-acp\",\"id\":\"beta\",\"name\":\"beta\",\"thinkingLevels\":[]}]}");
        var page = new AcpLevelsChecks();
        var host = new OfflineKnowledgeHost(workspace, data);
        var options = new PompSessionOptions { UserHome = root, UserTeamsDirectory = Path.Combine(root, "teams"),
            AntigravityCliLocator = () => "offline", AcpLauncher = page };
        using (var session = host.Session(options))
        {
            session.InitializeConversation(workspace, null, null, new ConversationPartnerPayload { Kind = "agent", Id = "developer" }, acp: true);
            session.AttachUi(page);
            session.EnsureStartedAsync(CancellationToken.None).GetAwaiter().GetResult();
            page.Await(() => page.Levels("beta") != null, "worker efforts");
            Check(JToken.DeepEquals(page.Levels("beta"), new JArray("high", "auto", "low")), "beta: " + page.Levels("beta"));
            Check(JToken.DeepEquals(page.Levels("single"), new JArray("low")), "single: " + page.Levels("single"));
            Check(page.Levels("stale") == null, "A refused model must stay unknown, not become a model without efforts.");

            page.Command("beta");
            page.Command("alpha");
            Check(JToken.DeepEquals(page.Levels("beta"), new JArray("high", "auto", "low")), "Changing the chat model forgot another model's efforts.");
            lock (page.gate)
            {
                Check(page.processes.Count == 2, $"Expected the chat and one background session, got {page.processes.Count}.");
                Check(page.processes.SelectMany(requests => requests).All(request => request != "session/prompt"), "Reading efforts sent a prompt.");
                Check(page.processes.Count(requests => requests.Contains("model=stale")) == 1 &&
                    page.processes.Single(requests => !requests.Contains("model=stale")).Where(request => request.StartsWith("model=", StringComparison.Ordinal))
                        .SequenceEqual(new[] { "model=beta", "model=alpha" }), "Reading efforts changed the chat's own model.");
            }
        }

        var restored = new AcpCatalog();
        restored.BindStore(data);
        Check(JToken.DeepEquals(restored.Models.First(row => (string?)row["id"] == "beta")["thinkingLevels"], new JArray("high", "auto", "low")), "Efforts were not saved.");

        // A chat can publish while the background session is still reading.
        Check(restored.ClaimVerification(out var generation) && !restored.ClaimVerification(out _), "A restored catalog is verified once.");
        restored.Update(JArray.Parse("[{provider:'antigravity-acp',id:'new',name:'new'}]"));
        restored.UpdateIfGeneration(JArray.Parse("[{provider:'antigravity-acp',id:'old',name:'old',thinkingLevels:['low']},{provider:'antigravity-acp',id:'new',name:'new',thinkingLevels:['high']}]"), generation);
        Check(restored.Models.Count == 1 && JToken.DeepEquals(restored.Models[0]["thinkingLevels"], new JArray("high")), "Late efforts must fill the newer list without replacing it.");
        restored.Forget();
        restored.UpdateIfGeneration(JArray.Parse("[{provider:'antigravity-acp',id:'new',name:'new',thinkingLevels:['high']}]"), generation);
        Check(!restored.Connected, "A late answer must not undo a sign-out.");
        Console.WriteLine("PASS: ACP worker efforts are read for every model in one background session, kept across model changes and restarts.");
    }
}
