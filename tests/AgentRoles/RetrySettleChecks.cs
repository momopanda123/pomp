using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Tools;
using Pomp.Ui;

/// <summary>The host's messages to the page, in order. Taking one leaves the others for later, whichever arrived first.</summary>
internal sealed class UiInbox
{
    private readonly List<UiMessage> messages = new List<UiMessage>();

    internal void Add(UiMessage message)
    {
        lock (messages)
        {
            messages.Add(message);
            Monitor.PulseAll(messages);
        }
    }

    internal JObject? Take(string type, Func<JObject, bool> match, int milliseconds)
    {
        var clock = Stopwatch.StartNew();
        lock (messages)
            for (var next = 0; ;)
            {
                for (; next < messages.Count; next++)
                    if (messages[next].Type == type && messages[next].Payload is JObject payload && match(payload))
                    {
                        messages.RemoveAt(next);
                        return payload;
                    }
                var left = milliseconds - (int)clock.ElapsedMilliseconds;
                if (left <= 0) return null;
                Monitor.Wait(messages, left);
            }
    }
}

// dotnet run --project tests/AgentRoles -- --retry-settle. Real conversation host; the engine is a local NDJSON peer which, like omp,
// answers /pomp-partner at once but stays unsettled for a moment afterwards.
internal sealed class RetrySettleChecks : IUiChannel, IOmpProcessLauncher
{
    private const string Request = "Explain the build.";
    private readonly UiInbox inbox = new UiInbox();
    private readonly ConcurrentQueue<(string Session, string Text, bool Settled)> prompts = new();
    private int branches;
    public bool IsReady => true;
    public event EventHandler<UiMessage>? MessageReceived;
    public Task PostAsync(UiMessage message, CancellationToken cancellationToken = default)
    {
        inbox.Add(message);
        return Task.CompletedTask;
    }

    private void Send(string type, object payload) => MessageReceived?.Invoke(this, new UiMessage(type, payload));

    private JObject Receive(string type, Func<JObject, bool> match) =>
        inbox.Take(type, match, 30000) ?? throw new TimeoutException("No matching " + type + ".");

    public IOmpProcess Start(OmpLaunchOptions options)
    {
        if (!options.Arguments.Contains("rpc-ui")) throw new InvalidOperationException("Only isolated chat engines are available.");
        var session = "chat";
        var entries = new List<JObject>();
        var serial = 0;
        var holds = 0;
        AcpUltraChecks.Peer? peer = null;
        void Emit(JObject frame) { if (!peer!.HasExited) peer.Reply(frame); }
        async void Hold()
        {
            Interlocked.Increment(ref holds);
            await Task.Delay(800).ConfigureAwait(false);
            if (Interlocked.Decrement(ref holds) == 0) Emit(new JObject { ["type"] = "session_settled" });
        }
        JObject Append(string role, string text)
        {
            var id = "entry-" + ++serial;
            var message = new JObject { ["role"] = role, ["timestamp"] = 1000 + serial, ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = text }) };
            entries.Add(new JObject { ["type"] = "message", ["id"] = id, ["parentId"] = (string?)entries.LastOrDefault()?["id"], ["message"] = message });
            return message;
        }
        async void Answer(JToken? id, string text)
        {
            await Task.Delay(50).ConfigureAwait(false);
            Emit(new JObject { ["type"] = "agent_start" });
            foreach (var message in new[] { Append("user", text), Append("assistant", "Done.") })
            {
                Emit(new JObject { ["type"] = "message_start", ["message"] = message.DeepClone() });
                Emit(new JObject { ["type"] = "message_end", ["message"] = message.DeepClone() });
            }
            Emit(new JObject { ["type"] = "agent_end" });
            Emit(new JObject { ["type"] = "prompt_result", ["id"] = id?.DeepClone(), ["agentInvoked"] = true, ["status"] = "completed", ["sessionSettled"] = true });
            Emit(new JObject { ["type"] = "session_settled" });
        }
        peer = new AcpUltraChecks.Peer(command =>
        {
            var type = (string?)command["type"];
            JToken? data = null;
            switch (type)
            {
                case "get_available_commands":
                    data = JObject.Parse("{commands:[{name:'pomp-partner',source:'extension'},{name:'pomp-permissions',source:'extension'},{name:'pomp-tools',source:'extension'}]}"); break;
                case "get_state":
                    data = new JObject { ["sessionId"] = session, ["sessionFile"] = Path.Combine(options.WorkingDirectory ?? "", session + ".jsonl"),
                        ["isSettled"] = Volatile.Read(ref holds) == 0, ["thinkingLevel"] = "high", ["model"] = new JObject { ["provider"] = "openai", ["id"] = "initial" } }; break;
                case "get_available_thinking_levels": data = new JArray("low", "high"); break;
                case "get_entries": data = new JObject { ["entries"] = new JArray(entries.Select(e => e.DeepClone())), ["leafId"] = (string?)entries.LastOrDefault()?["id"] }; break;
                case "branch":
                    entries.RemoveRange(entries.FindIndex(e => (string?)e["id"] == (string?)command["entryId"]), entries.Count - entries.FindIndex(e => (string?)e["id"] == (string?)command["entryId"]));
                    session = "branch-" + Interlocked.Increment(ref branches);
                    data = new JObject { ["cancelled"] = false }; break;
                case "prompt":
                    var text = (string)command["message"]!;
                    data = new JObject { ["agentInvoked"] = false };
                    if (text == "/pomp-partner new") Hold();
                    if (text.StartsWith("/pomp-tools ", StringComparison.Ordinal))
                    {
                        var tools = new JObject { ["id"] = text.Split(' ').Last(), ["sessionId"] = session, ["available"] = true,
                            ["all"] = new JArray(), ["defaults"] = new JArray(), ["active"] = new JArray() };
                        Emit(new JObject { ["type"] = "extension_ui_request", ["method"] = "notify", ["id"] = Guid.NewGuid().ToString("N"),
                            ["message"] = "pomp-tools-result:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(tools.ToString())) });
                    }
                    if (!text.StartsWith("/", StringComparison.Ordinal))
                    {
                        prompts.Enqueue((session, text, Volatile.Read(ref holds) == 0));
                        data = new JObject { ["agentInvoked"] = true };
                        Answer(command["id"], text);
                    }
                    break;
            }
            return new JObject { ["type"] = "response", ["id"] = command["id"], ["command"] = type, ["data"] = data, ["success"] = true };
        });
        peer.Reply(new JObject { ["type"] = "ready" });
        return peer;
    }

    internal static void Run(string root)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
        var env = new OfflineKnowledgeHost(workspace, Path.Combine(root, "profile"));
        var page = new RetrySettleChecks();
        var options = new PompSessionOptions { UserHome = root, UserTeamsDirectory = Path.Combine(root, "teams"),
            Resolver = new OmpExecutableResolver(path => path == Path.Combine(root, "omp.exe"), key => key == "PATH" ? root : null) };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var host = new PompConversationHost(new KnowledgeGuardChecks.Approver(), env, env, NullPompLogger.Instance, () => new CustomToolRegistry(), page, options);
        host.AttachUi(page);
        page.Send(UiMessageTypes.UiReady, new { });
        host.EnsureStartedAsync(timeout.Token).GetAwaiter().GetResult();
        var chat = host.ActiveSession;
        chat.WaitForConversationAsync(timeout.Token).GetAwaiter().GetResult();
        new RuleCatalog(workspace, root).Create("project", "quiet", "", "pinned", "Say little.");
        page.Send(UiMessageTypes.KnowledgeCommand, new { requestId = "leave-out", root = workspace, action = "selectRule", id = "project:quiet", on = false });
        var left = page.Receive(UiMessageTypes.KnowledgeState, p => (string?)p["requestId"] == "leave-out");
        if (left["error"] != null || (bool?)left["rules"]!.Single()["selected"] != false) throw new InvalidOperationException("The rule was not left out: " + left);
        // Untick the default knowledge and tick another: not what a new conversation starts with.
        var notes = new KnowledgeStore(env.DataDirectory, workspace, root);
        var usual = notes.Create("Usual", null, "project", "Default note.", mode: "pinned");
        var extra = notes.Create("Extra", null, "project", "Picked note.", mode: "manual");
        page.Send(UiMessageTypes.KnowledgeCommand, new { requestId = "pick", root = workspace, action = "select", ids = new[] { extra } });
        var picked = page.Receive(UiMessageTypes.KnowledgeState, p => (string?)p["requestId"] == "pick");
        if (picked["error"] != null || (string?)picked["selected"]!.Single() != extra || usual == extra) throw new InvalidOperationException("The knowledge was not chosen: " + picked);
        page.Send(UiMessageTypes.ChatSend, new { sessionId = chat.ConversationId, clientMessageId = "first", text = Request, includeEditorContext = false });

        for (var i = 0; i < 2; i++)
        {
            var session = chat.ConversationId;
            var bubble = page.Receive(UiMessageTypes.ChatMessageTarget, p => (string?)p["sessionId"] == session && (string?)p["role"] == "user" && p["entryId"] != null && (bool?)p["canRetry"] == true);
            // The first conversation applies its agent too; a retry is only offered once that engine is idle.
            JObject reply; var attempt = 0;
            do
            {
                if (attempt > 0) Thread.Sleep(200);
                var requestId = "retry-" + i + "-" + attempt++;
                page.Send(UiMessageTypes.ChatMessageAction, new { requestId, action = "retry", sessionId = session, role = "user", bubbleId = (string?)bubble["bubbleId"], entryId = (string?)bubble["entryId"] });
                reply = page.Receive(UiMessageTypes.ChatMessageActionResult, p => (string?)p["requestId"] == requestId);
            }
            while ((bool?)reply["ok"] != true && chat.ConversationId == session && attempt < 20);
            if ((bool?)reply["ok"] != true || chat.ConversationId == session)
                throw new InvalidOperationException("The retry did not continue in its branch: " + reply);
        }
        if (!SpinWait.SpinUntil(() => page.prompts.Count == 3, 30000) || page.prompts.Any(p => p.Text != Request || !p.Settled) ||
            !page.prompts.Select(p => p.Session).SequenceEqual(new[] { "chat", "branch-1", "branch-2" }))
            throw new InvalidOperationException("Each retry must send the request once, to its settled branch: " + string.Join(" | ", page.prompts));
        page.Send(UiMessageTypes.KnowledgeCommand, new { requestId = "after", root = workspace, action = "refresh" });
        var kept = page.Receive(UiMessageTypes.KnowledgeState, p => (string?)p["requestId"] == "after");
        if ((string?)kept["sessionId"] != "branch-2" || (bool?)kept["rules"]!.Single()["selected"] != false || (string?)kept["selected"]!.Single() != extra)
            throw new InvalidOperationException("A retry changed the knowledge or rules ticked in the conversation: " + kept);
        Console.WriteLine("PASS: a retry waits for the branch engine to settle after applying its agent, then sends the original request once, with the same knowledge and rules ticked.");
    }
}
