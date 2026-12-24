using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Tools;
using Pomp.Ui;

// dotnet run --project tests/AgentRoles -- --problem-agent. Real conversation host; only the engine is a local NDJSON peer.
internal sealed class ProblemAgentChecks : IUiChannel, IOmpProcessLauncher
{
    private readonly BlockingCollection<JObject> replies = new BlockingCollection<JObject>();
    private readonly ConcurrentQueue<(string Session, string Model, string Thinking, string Text)> prompts = new();
    private int launched, overlapped;
    public bool IsReady => true;
    public event EventHandler<UiMessage>? MessageReceived;
    public Task PostAsync(UiMessage message, CancellationToken cancellationToken = default)
    {
        if (message.Type == UiMessageTypes.ProblemsReply) replies.Add(message.Payload!);
        return Task.CompletedTask;
    }

    public IOmpProcess Start(OmpLaunchOptions options)
    {
        if (!options.Arguments.Contains("rpc-ui")) throw new InvalidOperationException("Only isolated chat engines are available.");
        var session = "chat-" + Interlocked.Increment(ref launched);
        string provider = "old", model = "initial", thinking = "high";
        // Like omp just after its start: a local command answers late, and the engine reports itself unsettled for a moment.
        int holds = 0, toolCommands = 0;
        AcpUltraChecks.Peer? peer = null;
        async void Hold()
        {
            Interlocked.Increment(ref holds);
            await Task.Delay(150).ConfigureAwait(false);
            if (Interlocked.Decrement(ref holds) == 0 && !peer!.HasExited) peer.Reply(new JObject { ["type"] = "session_settled" });
        }
        async void AnswerTools(JObject notification, JObject response)
        {
            if (Interlocked.Increment(ref toolCommands) > 1) Interlocked.Increment(ref overlapped);
            await Task.Delay(250).ConfigureAwait(false);
            Interlocked.Decrement(ref toolCommands);
            if (peer!.HasExited) return;
            peer.Reply(notification);
            peer.Reply(response);
        }
        peer = new AcpUltraChecks.Peer(command =>
        {
            var type = (string?)command["type"];
            var ok = true; JToken? data = null;
            switch (type)
            {
                case "get_available_commands":
                    data = JObject.Parse("{commands:[{name:'pomp-partner',source:'extension'},{name:'pomp-permissions',source:'extension'},{name:'pomp-tools',source:'extension'}]}"); break;
                case "get_state":
                    data = new JObject { ["sessionId"] = session, ["isSettled"] = Volatile.Read(ref holds) == 0, ["thinkingLevel"] = thinking,
                        ["model"] = new JObject { ["provider"] = provider, ["id"] = model } }; break;
                case "set_model":
                    Hold(); model = (string)command["modelId"]!; provider = (string)command["provider"]!; ok = model != "missing"; break;
                case "get_available_thinking_levels": data = new JArray("low", "high"); break;
                case "set_thinking_level":
                    // A successful response with a clamped level must not dispatch with the wrong settings.
                    if (model != "clamped") thinking = (string)command["level"]!;
                    break;
                case "prompt":
                    var text = (string)command["message"]!;
                    if (text.StartsWith("/", StringComparison.Ordinal)) Hold();
                    if (text == "/pomp-partner new") { provider = "old"; model = "role"; thinking = "high"; }
                    if (text.StartsWith("/pomp-tools ", StringComparison.Ordinal))
                    {
                        var tools = new JObject { ["id"] = text.Split(' ').Last(), ["sessionId"] = session, ["available"] = true,
                            ["all"] = new JArray(), ["defaults"] = new JArray(), ["active"] = new JArray() };
                        AnswerTools(new JObject { ["type"] = "extension_ui_request", ["method"] = "notify", ["id"] = Guid.NewGuid().ToString("N"),
                            ["message"] = "pomp-tools-result:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(tools.ToString())) },
                            new JObject { ["type"] = "response", ["id"] = command["id"], ["command"] = type, ["data"] = new JObject { ["agentInvoked"] = false }, ["success"] = true });
                        return null;
                    }
                    if (!text.StartsWith("/", StringComparison.Ordinal)) prompts.Enqueue((session, provider + "/" + model, thinking, text));
                    data = new JObject { ["agentInvoked"] = false }; break;
            }
            return new JObject { ["type"] = "response", ["id"] = command["id"], ["command"] = type, ["data"] = data, ["success"] = ok };
        });
        peer.Reply(new JObject { ["type"] = "ready" });
        return peer;
    }

    internal static void Run(string root)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
        var env = new OfflineKnowledgeHost(workspace, Path.Combine(root, "profile"));
        var page = new ProblemAgentChecks();
        var options = new PompSessionOptions { UserHome = root, UserTeamsDirectory = Path.Combine(root, "teams"),
            Resolver = new OmpExecutableResolver(path => path == Path.Combine(root, "omp.exe"), key => key == "PATH" ? root : null) };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = new PompConversationHost(new KnowledgeGuardChecks.Approver(), env, env, NullPompLogger.Instance, () => new CustomToolRegistry(), page, options);
        host.AttachUi(page);
        page.MessageReceived?.Invoke(page, new UiMessage(UiMessageTypes.UiReady));
        host.EnsureStartedAsync(timeout.Token).GetAwaiter().GetResult();
        var source = host.ActiveSession;
        source.WaitForConversationAsync(timeout.Token).GetAwaiter().GetResult();
        var id = source.ConversationId!;
        const string text = "Fix the following problems.\n- [Error] CS0103 Missing (src/Worker.cs:17)";
        JObject Solve(string model, string? session = null, string? directory = null, string agent = "developer", object? body = null)
        {
            var requestId = Guid.NewGuid().ToString("N");
            page.MessageReceived?.Invoke(page, new UiMessage(UiMessageTypes.ProblemsCommand, new { requestId, action = "solve", root = directory ?? workspace,
                sessionId = session ?? id, agent, provider = "openai", modelId = model, thinkingLevel = "low", text = body ?? text }));
            if (!page.replies.TryTake(out var reply, 30000) || (string?)reply["requestId"] != requestId)
                throw new InvalidOperationException("No matching problem reply: " + reply);
            return reply;
        }
        var first = Solve("selected");
        if ((bool?)first["ok"] != true || first["sessionId"]?.Value<string>() is not string target || target == id ||
            !page.prompts.TryDequeue(out var sent) || sent != (target, "openai/selected", "low", text))
            throw new InvalidOperationException("Expected the selected model and level in a new agent tab: " + first);
        var second = Solve("other", agent: source.ConversationPartner.Id!);
        if ((bool?)second["ok"] != true || (string?)second["sessionId"] is not string sibling || sibling == id || sibling == target ||
            !page.prompts.TryDequeue(out var again) || again != (sibling, "openai/other", "low", text))
            throw new InvalidOperationException("Same-role requests need their own tab: " + second);
        foreach (var failure in new[] { Solve("missing"), Solve("clamped"), Solve("other", session: target), Solve("other", directory: root),
            Solve("other", agent: "unknown-agent"), Solve("other", body: 42), Solve("other", body: "/new"), Solve("other", body: new string('X', 12001)) })
            if ((bool?)failure["ok"] != false || failure["sessionId"] != null || string.IsNullOrWhiteSpace((string?)failure["error"]))
                throw new InvalidOperationException("Expected isolated refusal: " + failure);
        var tabs = new ConversationTabStore(env.DataDirectory, NullPompLogger.Instance).Read(workspace).Conversations.Where(row => row.Open).ToList();
        if (!page.prompts.IsEmpty || source != host.ActiveSession || source.ConversationId != id || tabs.Count != 3 ||
            !tabs.Any(row => row.SessionId == id) || !tabs.Any(row => row.SessionId == target && row.Partner.Id == "developer") || !tabs.Any(row => row.SessionId == sibling))
            throw new InvalidOperationException("A rejected request sent a prompt, changed the active session, or leaked a tab.");
        // The host matches one tool result at a time: a second command drops the result of the first.
        if (page.overlapped > 0) throw new InvalidOperationException("Two tool commands of one conversation ran at once.");
        Console.WriteLine("PASS: problem requests create separate agent tabs, confirm model and reasoning, and refuse stale or failed selections.");
    }
}
