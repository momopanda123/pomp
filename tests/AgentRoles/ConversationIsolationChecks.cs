using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Permissions;
using Pomp.Tools;
using Pomp.Ui;

// Several agent and team chats at once, in one conversation host with one page. Only the engines are simulated (local NDJSON peers).
// Runs with: dotnet run --project tests/AgentRoles -- --background-sessions
internal sealed class ConversationIsolationChecks : IUiChannel, IOmpProcessLauncher, IDisposable
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private const int Limit = 15000;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("ConversationIsolationChecks failed: " + message);
    }

    private static void Until(Func<bool> condition, string description)
    {
        if (!SpinWait.SpinUntil(condition, Limit)) throw new TimeoutException("ConversationIsolationChecks timed out: " + description);
    }

    /// <summary>One simulated engine: a reply runs until the check finishes it.</summary>
    private sealed class Engine
    {
        private readonly object gate = new object();
        private readonly List<JObject> received = new List<JObject>();
        private string? running;
        private string? sessionFile;
        internal string Session = "";
        internal string Model = "initial";
        internal AcpUltraChecks.Peer Peer = null!;

        internal bool Running { get { lock (gate) return running != null; } }

        internal List<JObject> Received(string type) { lock (gate) return received.Where(c => (string?)c["type"] == type).ToList(); }

        /// <summary>The requests of the user, without the host's own local commands.</summary>
        internal List<string> Prompts => Received("prompt").Select(c => (string)c["message"]!).Where(IsRequest).ToList();

        private static bool IsRequest(string text) => !text.StartsWith("/", StringComparison.Ordinal) || text.StartsWith("/pomp-team ", StringComparison.Ordinal);

        internal void Say(string text)
        {
            var message = new JObject { ["role"] = "assistant", ["timestamp"] = 1000, ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = text }) };
            Peer.Reply(new JObject { ["type"] = "message_start", ["message"] = message });
            Peer.Reply(new JObject { ["type"] = "message_end", ["message"] = message.DeepClone() });
        }

        internal void Ask(string id, string command) => Peer.Reply(new JObject
        {
            ["type"] = "extension_ui_request", ["method"] = "select", ["id"] = id, ["title"] = "Allow tool: bash\nCommand: " + command,
            ["options"] = new JArray("Approve", "Always Approve", "Approve Once", "Deny"),
        });

        internal void Finish(string status = "completed")
        {
            string? id;
            lock (gate) { id = running; running = null; }
            if (id == null) return;
            Peer.Reply(new JObject { ["type"] = "agent_end" });
            Peer.Reply(new JObject { ["type"] = "prompt_result", ["id"] = id, ["agentInvoked"] = true, ["status"] = status, ["sessionSettled"] = true });
            Peer.Reply(new JObject { ["type"] = "session_settled" });
        }

        internal JObject? Respond(JObject command)
        {
            lock (gate) received.Add(command);
            var type = (string?)command["type"];
            if (type == "extension_ui_response") return null;
            JToken? data = null;
            Action? after = null;
            switch (type)
            {
                case "get_available_commands":
                    data = new JObject { ["commands"] = new JArray(new[] { "pomp-partner", "pomp-permissions", "pomp-tools", "pomp-team" }
                        .Select(name => new JObject { ["name"] = name, ["source"] = "extension" })) };
                    break;
                case "get_state":
                    data = new JObject { ["sessionId"] = Session, ["sessionFile"] = sessionFile, ["isSettled"] = !Running, ["isStreaming"] = Running, ["thinkingLevel"] = "high",
                        ["model"] = new JObject { ["provider"] = "openai", ["id"] = Model } };
                    break;
                case "switch_session":
                    sessionFile = (string)command["sessionPath"]!;
                    Session = (string)JObject.Parse(File.ReadLines(sessionFile).First())["id"]!;
                    data = new JObject { ["cancelled"] = false };
                    break;
                case "new_session": Session += "-new"; sessionFile = null; data = new JObject { ["cancelled"] = false }; break;
                case "get_messages": data = new JObject { ["messages"] = new JArray() }; break;
                case "get_messages_page": data = new JObject { ["messages"] = new JArray(), ["totalMessages"] = 0 }; break;
                case "get_available_thinking_levels": data = new JArray("low", "high"); break;
                case "set_model": Model = (string)command["modelId"]!; break;
                case "abort": after = () => Finish("aborted"); break;
                case "prompt":
                    var text = (string)command["message"]!;
                    if (text.StartsWith("/pomp-tools ", StringComparison.Ordinal))
                    {
                        var tools = new JObject { ["id"] = text.Split(' ').Last(), ["sessionId"] = Session, ["available"] = true,
                            ["all"] = new JArray(), ["defaults"] = new JArray(), ["active"] = new JArray() };
                        Peer.Reply(new JObject { ["type"] = "extension_ui_request", ["method"] = "notify", ["id"] = Guid.NewGuid().ToString("N"),
                            ["message"] = "pomp-tools-result:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(tools.ToString())) });
                    }
                    var request = IsRequest(text);
                    data = new JObject { ["agentInvoked"] = request };
                    if (request)
                    {
                        lock (gate) running = (string)command["id"]!;
                        after = () => Peer.Reply(new JObject { ["type"] = "agent_start" });
                    }
                    break;
            }
            Peer.Reply(new JObject { ["type"] = "response", ["id"] = command["id"], ["command"] = type, ["data"] = data, ["success"] = true });
            after?.Invoke();
            return null;
        }
    }

    private readonly UiInbox inbox = new UiInbox();
    private readonly List<UiMessage> log = new List<UiMessage>();
    private readonly ConcurrentDictionary<int, Engine> engines = new ConcurrentDictionary<int, Engine>();
    private readonly string workspace;
    private readonly OfflineKnowledgeHost env;
    private readonly CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    private readonly PompConversationHost host;
    private int launched, requests;
    private volatile Task? holdStart, holdSwitch;

    public bool IsReady => true;
    public event EventHandler<UiMessage>? MessageReceived;

    private ConversationIsolationChecks(string root)
    {
        workspace = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
        var teams = Directory.CreateDirectory(Path.Combine(workspace, ".pomp", "teams")).FullName;
        File.WriteAllText(Path.Combine(teams, "crew.json"), new JObject { ["id"] = "crew", ["title"] = "Crew", ["description"] = "Test team",
            ["members"] = new JArray("developer", "reviewer") }.ToString());
        env = new OfflineKnowledgeHost(workspace, Path.Combine(root, "profile"));
        var options = new PompSessionOptions { UserHome = root, UserTeamsDirectory = Path.Combine(root, "teams"),
            Resolver = new OmpExecutableResolver(path => path == Path.Combine(root, "omp.exe"), key => key == "PATH" ? root : null) };
        host = new PompConversationHost(new KnowledgeGuardChecks.Approver(), env, env, NullPompLogger.Instance, () => new CustomToolRegistry(), this, options);
        host.AttachUi(this);
        Send(UiMessageTypes.UiReady, new { });
        host.EnsureStartedAsync(timeout.Token).GetAwaiter().GetResult();
        host.ActiveSession.WaitForConversationAsync(timeout.Token).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        host.Dispose();
        timeout.Dispose();
    }

    public IOmpProcess Start(OmpLaunchOptions options)
    {
        if (!options.Arguments.Contains("rpc-ui")) throw new InvalidOperationException("Only isolated chat engines are available.");
        var number = Interlocked.Increment(ref launched);
        var engine = new Engine { Session = "chat-" + number };
        engine.Peer = new AcpUltraChecks.Peer(engine.Respond);
        engines[number] = engine;
        void Ready() => engine.Peer.Reply(new JObject { ["type"] = "ready" });
        if (holdStart is { } hold) hold.ContinueWith(_ => Ready(), TaskScheduler.Default);
        else Ready();
        return engine.Peer;
    }

    public Task PostAsync(UiMessage message, CancellationToken cancellationToken = default)
    {
        var copy = new UiMessage(message.Type, message.Payload?.DeepClone(), message.Id);
        lock (log) log.Add(copy);
        inbox.Add(copy);
        return message.Type == UiMessageTypes.SessionNewResult && holdSwitch is { } hold ? hold : Task.CompletedTask;
    }

    private void Send(string type, object payload) => MessageReceived?.Invoke(this, new UiMessage(type, payload));

    private JObject Receive(string type, Func<JObject, bool> match, string description) =>
        inbox.Take(type, match, Limit) ?? throw new TimeoutException("ConversationIsolationChecks timed out: " + description);

    private Engine Current => engines.Values.Single(e => e.Session == host.ActiveSession.ConversationId && !e.Peer.HasExited);

    private string Tab(string action, object target)
    {
        var id = "tab-" + Interlocked.Increment(ref requests);
        var payload = JObject.FromObject(target);
        payload["requestId"] = id; payload["action"] = action;
        Send(UiMessageTypes.ConversationTab, payload);
        return id;
    }

    /// <summary>The combo: another agent or team, or a tab that is open already.</summary>
    private Engine Switch(string action, object target)
    {
        var mark = Mark();
        var id = Tab(action, target);
        var result = Receive(UiMessageTypes.SessionNewResult, p => (string?)p["requestId"] == id, action + " result");
        Check((string?)result["status"] == "completed", action + " was refused: " + result);
        WaitShown(mark);
        return Current;
    }

    /// <summary>Like the page, sends nothing to the selected conversation before its snapshot has arrived.</summary>
    private void WaitShown(int mark)
    {
        var session = host.ActiveSession.ConversationId;
        Until(() => { lock (log) return log.Skip(mark).Any(m => m.Type == UiMessageTypes.SessionInfo && (string?)m.Payload?["sessionId"] == session); }, "the snapshot of " + session);
    }

    private Engine Open(string kind, string partner) => Switch("open", new { partner = new { kind, id = partner } });
    private Engine Activate(Engine engine) => Switch("activate", new { sessionId = engine.Session });

    private void Chat(Engine engine, string text) =>
        Send(UiMessageTypes.ChatSend, new { sessionId = engine.Session, clientMessageId = text, text, includeEditorContext = false });

    private void Begin(Engine engine, string text)
    {
        var before = engine.Prompts.Count;
        Chat(engine, text);
        Until(() => engine.Prompts.Count == before + 1 && engine.Running, "'" + text + "' reached its engine");
        Check(engine.Prompts.Last().Contains(text), "The engine got another request: " + engine.Prompts.Last());
    }

    private JObject Approval(string command) => Receive(UiMessageTypes.PermissionRequest, p => ((string?)p["message"])?.Contains(command) == true, "approval of " + command);
    private void Allow(JObject request) => Send(UiMessageTypes.PermissionRespond, new { requestId = (string?)request["requestId"], decision = "allow" });

    private int Mark() { lock (log) return log.Count; }
    private string Since(int mark) { lock (log) return string.Join("\n", log.Skip(mark).Select(m => m.Type + " " + m.Payload?.ToString(Formatting.None))); }

    internal static void Run(string root)
    {
        FailedPage();
        ParallelAgentAndTeam(Path.Combine(root, "parallel"));
        SendWhileReplaced(Path.Combine(root, "replaced"));
        EditorRequestWhileReplaced(Path.Combine(root, "editor-request"));
        StopWhileAnotherStarts(Path.Combine(root, "stop"));
        LateCommands(Path.Combine(root, "late"));
        QueueSurvivesCredentialChange(Path.Combine(root, "credentials"));
        Console.WriteLine("PASS: agent and team chats run side by side; switching, late answers, stop, queue, model and credential changes stay with their own conversation.");
    }

    // A -> team -> A while both work. Both engines use the same native request id.
    private static void ParallelAgentAndTeam(string root)
    {
        using var chat = new ConversationIsolationChecks(root);
        var agent = chat.Current;
        chat.Begin(agent, "agent work");
        agent.Ask("ask-1", "agent-command");
        var first = chat.Approval("agent-command");
        chat.Chat(agent, "agent follow-up");
        chat.Receive(UiMessageTypes.ChatQueueState, p => (p["items"] as JArray)?.Count == 1, "the agent's queued message");

        var team = chat.Open("team", "crew");
        Check(!ReferenceEquals(team, agent) && agent.Running && !agent.Peer.HasExited, "Opening the team chat ended the agent's work.");
        chat.Begin(team, "team work");
        Check(team.Prompts.Single().StartsWith("/pomp-team crew ", StringComparison.Ordinal), "The team chat did not address its team: " + team.Prompts.Single());
        team.Ask("ask-1", "team-command");
        var second = chat.Approval("team-command");
        var mark = chat.Mark();
        agent.Say("agent-late-text");
        chat.Allow(first);
        chat.Send(UiMessageTypes.SetupCommand, new { requestId = "team-model", action = "setModel", provider = "openai", modelId = "team-model" });
        Until(() => team.Model == "team-model", "the team's model");
        Check(team.Received("extension_ui_response").Count == 0, "The agent's answer approved the team's command.");
        Until(() => agent.Received("extension_ui_response").Count == 1, "a late answer reached the conversation that asked");
        Check((string?)agent.Received("extension_ui_response").Single()["value"] is "Approve" or "Approve Once", "The late answer was changed.");
        Check(!chat.Since(mark).Contains("agent-late-text"), "The agent's reply showed in the team chat.");

        mark = chat.Mark();
        Check(ReferenceEquals(chat.Activate(agent), agent), "The agent's tab got another engine.");
        Until(() => chat.Since(mark).Contains("agent-late-text"), "the reply that arrived while the agent's tab was hidden");
        chat.Receive(UiMessageTypes.ChatQueueState, p => (string?)p["sessionId"] == agent.Session && (p["items"] as JArray)?.Count == 1, "the queue on return");
        Check(agent.Model == "initial" && team.Running && !team.Peer.HasExited, "Returning changed the agent's model or stopped the team.");
        chat.Send(UiMessageTypes.ChatStop, new { sessionId = team.Session });
        chat.Allow(second);
        Until(() => team.Received("extension_ui_response").Count == 1, "the team's late answer");
        chat.Send(UiMessageTypes.ChatStop, new { sessionId = agent.Session });
        Until(() => agent.Received("abort").Count == 1, "the agent's stop");
        Check(team.Received("abort").Count == 0 && team.Running, "A stop reached the other conversation.");
        Check(agent.Prompts.Count == 1, "Stop released the agent's queue.");

        team.Say("team-late-text");
        team.Finish();
        mark = chat.Mark();
        chat.Activate(team);
        Until(() => chat.Since(mark).Contains("team-late-text"), "the team's finished reply");
        Check(!chat.Since(mark).Contains("agent-late-text"), "The agent's transcript was replayed into the team chat.");
        // This leader asked no member, so its run ended as incomplete. That does not hold up the next message.
        Until(() => !chat.host.ActiveSession.HasWorkAtRisk, "the end of the team's run");
        chat.Begin(team, "team second request");
        Check(chat.launched == 2, "Switching between open chats started another engine.");
    }

    // The editor's prompt picker reopens an old conversation of the agent on screen. Its engine starts for a while, and the
    // conversation that was idle until then gets a message: it must go on in the background.
    private static void SendWhileReplaced(string root)
    {
        using var chat = new ConversationIsolationChecks(root);
        var previous = chat.Current;
        var partner = chat.host.ActiveSession.ConversationPartner;
        chat.SaveConversation("old-chat", partner);
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.holdStart = start.Task;
        var select = Task.Run(() => chat.host.SelectPromptSessionAsync(partner.Kind, partner.Id!, "old-chat", false, chat.timeout.Token));
        Until(() => chat.engines.ContainsKey(2), "the engine of the reopened conversation");
        chat.Begin(previous, "sent while the other engine starts");
        chat.holdStart = null;
        start.SetResult(true);
        Check(select.Wait(Limit) && select.Result.ConversationId == "old-chat", "The old conversation was not opened.");
        Check(!previous.Peer.HasExited && previous.Running, "Opening an old conversation ended a message that was sent meanwhile.");
        Until(() => chat.host.SnapshotBackgroundSessions().Any(b => b.SessionId == previous.Session && b.IsRunning), "the running conversation in the background list");
        var open = new ConversationTabStore(chat.env.DataDirectory, NullPompLogger.Instance).Read(chat.workspace).Conversations.Where(row => row.Open).ToList();
        Check(open.Count == 1 && open[0].SessionId == "old-chat", "The agent got a second tab.");
    }

    // The conversation is busy for the background list and for closing VS, so a new conversation must not dispose it either.
    private static void EditorRequestWhileReplaced(string root)
    {
        using var chat = new ConversationIsolationChecks(root);
        var previous = chat.Current;
        var session = chat.host.ActiveSession;
        var requests = typeof(PompSession).GetField("_explicitEditorRequests", Private)!;
        requests.SetValue(session, 1);
        chat.Send(UiMessageTypes.SessionNew, new { requestId = "new" });
        var result = chat.Receive(UiMessageTypes.SessionNewResult, p => (string?)p["requestId"] == "new", "the new conversation");
        Check((string?)result["status"] == "completed", "The new conversation was refused: " + result);
        Check(!ReferenceEquals(chat.host.ActiveSession, session) && !previous.Peer.HasExited && previous.Received("new_session").Count == 0,
            "A new conversation replaced one with a running editor request.");
        requests.SetValue(session, 0);
    }

    private static void StopWhileAnotherStarts(string root)
    {
        using var chat = new ConversationIsolationChecks(root);
        var agent = chat.Current;
        chat.Begin(agent, "long work");
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.holdStart = start.Task;
        var open = chat.Tab("open", new { partner = new { kind = "team", id = "crew" } });
        try
        {
            Until(() => chat.engines.ContainsKey(2), "the team's engine start");
            var stop = chat.Tab("stop", new { sessionId = agent.Session });
            var reply = chat.Receive(UiMessageTypes.ConversationTabReply, p => (string?)p["requestId"] == stop, "a stop while another chat's engine starts");
            Check((bool?)reply["ok"] == true, "The stop was refused: " + reply);
            Until(() => agent.Received("abort").Count == 1, "the stopped engine");
        }
        finally { chat.holdStart = null; start.TrySetResult(true); }
        chat.Receive(UiMessageTypes.SessionNewResult, p => (string?)p["requestId"] == open && (string?)p["status"] == "completed", "the team chat");
    }

    // The host has selected the team, the page still shows the agent: what it sends now is about the agent.
    private static void LateCommands(string root)
    {
        using var chat = new ConversationIsolationChecks(root);
        var agent = chat.Current;
        var team = chat.Open("team", "crew");
        chat.Begin(team, "team work");
        chat.Chat(team, "team follow-up");
        chat.Receive(UiMessageTypes.ChatQueueState, p => (p["items"] as JArray)?.Count == 1, "the team's queued message");
        chat.Activate(agent);
        chat.Begin(agent, "agent work");
        agent.Ask("ask-1", "agent-command");
        var approval = chat.Approval("agent-command");

        var shown = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.holdSwitch = shown.Task;
        var mark = chat.Mark();
        chat.Tab("activate", new { sessionId = team.Session });
        Until(() => chat.host.ActiveSession.ConversationId == team.Session, "the host's selection");
        chat.Send(UiMessageTypes.SetupCommand, new { requestId = "late-model", action = "setModel", provider = "openai", modelId = "meant-for-agent" });
        chat.Send(UiMessageTypes.ChatQueue, new { requestId = "late-queue", action = "clear" });
        chat.Send(UiMessageTypes.SessionNew, new { requestId = "late-new" });
        chat.Allow(approval);
        var queue = chat.Receive(UiMessageTypes.ChatQueueReply, p => (string?)p["requestId"] == "late-queue", "the refused queue command");
        var fresh = chat.Receive(UiMessageTypes.SessionNewResult, p => (string?)p["requestId"] == "late-new", "the refused new conversation");
        Until(() => agent.Received("extension_ui_response").Count == 1, "the answer given while the page still showed the agent");
        chat.holdSwitch = null;
        shown.SetResult(true);
        chat.WaitShown(mark);
        // The switch was posted to WebView2, but a command from the old view can still be in transit.
        chat.Send(UiMessageTypes.ChatQueue, new { requestId = "inflight-clear", sessionId = agent.Session, action = "clear" });
        chat.Send(UiMessageTypes.SetupCommand, new { requestId = "inflight-model", sessionId = agent.Session, action = "setModel", provider = "openai", modelId = "agent-only" });
        var cleared = chat.Receive(UiMessageTypes.ChatQueueReply, p => (string?)p["requestId"] == "inflight-clear", "queue owner check");
        var model = chat.Receive(UiMessageTypes.SetupState, p => (string?)p["requestId"] == "inflight-model", "model owner check");
        Check((bool?)cleared["ok"] == false && model["error"] != null, "The new chat accepted an old page's queue or model command.");
        chat.Send(UiMessageTypes.SetupCommand, new { requestId = "after", action = "listThinking" });
        chat.Receive(UiMessageTypes.SetupState, p => (string?)p["requestId"] == "after", "commands after the switch");
        Check(team.Model == "initial" && agent.Model == "initial", "A late model choice changed a conversation: " + team.Model + ", " + agent.Model);
        Check((bool?)queue["ok"] == false && (string?)fresh["status"] == "failed", "A late command was accepted: " + queue + fresh);
        Check(chat.host.ActiveSession.QueuedCount == 1 && chat.launched == 2, "A late command changed the other conversation.");
    }

    // An account change restarts idle engines of the other tabs. One with a message still to send is not idle.
    private static void QueueSurvivesCredentialChange(string root)
    {
        using var chat = new ConversationIsolationChecks(root);
        var agent = chat.Current;
        var session = chat.host.ActiveSession;
        chat.Begin(agent, "first");
        chat.Chat(agent, "second");
        Until(() => session.QueuedCount == 1, "the queued message");
        chat.Open("team", "crew");
        ((CredentialEpoch)typeof(PompConversationHost).GetField("_credentialEpoch", Private)!.GetValue(chat.host)!).Advance();
        agent.Finish();
        Until(() => agent.Prompts.Count == 2 || agent.Peer.HasExited || session.QueuePaused, "the hidden conversation's next message");
        Check(agent.Prompts.Count == 2 && !agent.Peer.HasExited, "An account change paused a hidden conversation's queue.");
        agent.Finish();
        Until(() => agent.Peer.HasExited && chat.launched == 3, "the restart with the new accounts once nothing was left to do");
    }

    // The page failed while the agent was shown. In the background the agent needs no page, so its questions must wait again.
    private static void FailedPage()
    {
        var hub = new UiHub(NullPompLogger.Instance);
        var broken = new BrokenPage();
        hub.Attach(broken);
        broken.Ready();
        hub.Post(UiMessageTypes.ChatTurnStarted, new ChatTurnStartedPayload { PromptId = "p", Text = "work" });
        Until(() => !hub.IsReady, "the failed page");
        hub.Detach(broken);
        using var cancel = new CancellationTokenSource();
        var answer = hub.PromptAsync(new PermissionRequest { RequestId = "ask", ToolName = "bash", Title = "bash" }, cancel.Token);
        Check(!answer.IsCompleted && hub.PendingRequestCount == 1, "A failed page denies approvals of a conversation that is no longer on it.");
        cancel.Cancel();
        try { answer.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        hub.Dispose();
    }

    private sealed class BrokenPage : IUiChannel
    {
        public bool IsReady { get; private set; }
        public event EventHandler<UiMessage>? MessageReceived;
        internal void Ready() { IsReady = true; MessageReceived?.Invoke(this, new UiMessage(UiMessageTypes.UiReady)); }
        public Task PostAsync(UiMessage message, CancellationToken cancellationToken = default) => Task.FromException(new IOException("closed"));
    }

    private void SaveConversation(string id, ConversationPartnerPayload partner)
    {
        var sessions = Directory.CreateDirectory(Path.Combine(workspace, ".pomp", "local", "sessions")).FullName;
        var file = Path.Combine(sessions, "2026-12-01T00-00-00-000Z_" + id + ".jsonl");
        File.WriteAllLines(file, new[]
        {
            new JObject { ["type"] = "session", ["id"] = id, ["cwd"] = workspace }.ToString(Formatting.None),
            new JObject { ["type"] = "message", ["id"] = "u", ["message"] = new JObject { ["role"] = "user", ["content"] = "old question" } }.ToString(Formatting.None),
        }, new UTF8Encoding(false));
        new RecentSessionStore(env.DataDirectory, workspace).Remember(id, file, "");
        new ConversationTabStore(env.DataDirectory, NullPompLogger.Instance).ObserveBackground(workspace, id, partner);
    }
}
