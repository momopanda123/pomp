using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.AgentClients;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Permissions;
using Pomp.Protocol;
using Pomp.Tools;
using Pomp.Ui;

// Persistent and Ultra on ACP, end to end: a real session and its real MCP endpoint. Only the CLI is simulated;
// like agy, it calls POMP's tools over the session's own MCP server while a prompt is running.
internal sealed partial class AcpModeChecks : IUiChannel, IOmpProcessLauncher
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private TimeSpan patience = Patience;
    private readonly object gate = new object();
    private readonly List<UiMessage> messages = new List<UiMessage>();
    private readonly List<Cli> processes = new List<Cli>();
    public bool IsReady => true;
    public event EventHandler<UiMessage>? MessageReceived;

    public Task PostAsync(UiMessage message, CancellationToken cancellationToken = default)
    {
        lock (gate) { messages.Add(message); Monitor.PulseAll(gate); }
        return Task.CompletedTask;
    }

    public IOmpProcess Start(OmpLaunchOptions options)
    {
        var cli = new Cli();
        lock (gate) processes.Add(cli);
        return cli.Process;
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private int Mark { get { lock (gate) return messages.Count; } }

    private JObject WaitFor(int from, string type, Func<JObject, bool> match, string label)
    {
        var clock = Stopwatch.StartNew();
        lock (gate)
            while (true)
            {
                for (var i = from; i < messages.Count; i++)
                    if (messages[i].Type == type && messages[i].Payload is JObject payload && match(payload)) return payload;
                var left = patience - clock.Elapsed;
                if (left <= TimeSpan.Zero || !Monitor.Wait(gate, left))
                    throw new TimeoutException(label + ". Last messages:\n" + string.Join("\n", messages.Skip(Math.Max(from, messages.Count - 8)).Select(m => m.Type + " " + m.Payload?.ToString(Formatting.None))));
            }
    }

    private JToken? CurrentMode { get { lock (gate) return messages.Last(m => m.Type == UiMessageTypes.SessionInfo).Payload?["mode"]; } }
    private string Session { get { lock (gate) return (string)messages.Last(m => m.Type == UiMessageTypes.SessionInfo).Payload!["sessionId"]!; } }

    private bool TryMode(string mode, JObject? fields = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var request = fields ?? new JObject();
        request["requestId"] = id;
        request["mode"] = mode;
        var from = Mark;
        MessageReceived?.Invoke(this, new UiMessage(UiMessageTypes.SessionMode, request));
        return (bool?)WaitFor(from, UiMessageTypes.SessionModeResult, m => (string?)m["requestId"] == id, "select " + mode)["ok"] == true;
    }

    private void Mode(string mode, JObject? fields = null) => Check(TryMode(mode, fields), "Could not select " + mode + " " + fields);

    private int Send(string text, string? restore = null)
    {
        var from = Mark;
        MessageReceived?.Invoke(this, new UiMessage(UiMessageTypes.ChatSend, new JObject { ["sessionId"] = Session,
            ["clientMessageId"] = Guid.NewGuid().ToString("N"), ["text"] = text, ["includeEditorContext"] = false, ["restoreMode"] = restore }));
        return from;
    }

    private string Finish(int from, string status = "completed")
    {
        var end = WaitFor(from, UiMessageTypes.ChatTurnEnd, _ => true, "turn end");
        Check((string?)end["status"] == status, $"Expected {status}: {end}");
        lock (gate) return string.Concat(messages.Skip(from).Where(m => m.Type == UiMessageTypes.ChatAssistantDelta).Select(m => (string?)m.Payload?["delta"]));
    }

    private string Ask(string text, string? restore = null) => Finish(Send(text, restore));

    private void Stop() => MessageReceived?.Invoke(this, new UiMessage(UiMessageTypes.ChatStop, new { sessionId = Session }));

    private void WaitForPhase(int from, string phase) =>
        WaitFor(from, UiMessageTypes.SessionInfo, m => (string?)m.SelectToken("mode.phase") == phase, "phase " + phase);

    private static JObject Workers(string rows) => new JObject { ["ultraWorkers"] = JArray.Parse(rows) };

    // agy ends every tool call after 3 minutes. Shorten POMP's own, earlier limit instead of waiting for it.
    private static T Short<T>(Func<T> action)
    {
        var slice = AcpMcpServer.CallSlice;
        Check(slice <= TimeSpan.FromSeconds(170), "A tool call can outlast agy's 3 minute limit.");
        AcpMcpServer.CallSlice = TimeSpan.FromMilliseconds(50);
        try { return action(); }
        finally { AcpMcpServer.CallSlice = slice; }
    }

    private void Persistent(KnowledgeGuardChecks.Approver settings, PompSession session)
    {
        const string workers = "[{worker:'model:antigravity-acp/beta',thinking:'high'}]";
        Mode("ultra", Workers(workers));
        Mode("persistent", new JObject { ["persistentThinking"] = "high", ["maxMinutes"] = 3, ["restoreMode"] = "ultra" });
        var from = Send("clock", "ultra");
        var reply = Finish(from);
        Check(reply.StartsWith("alpha/High UTC ", StringComparison.Ordinal) && reply.EndsWith("Wait completed.", StringComparison.Ordinal), "clock: " + reply);
        var resting = WaitFor(from, UiMessageTypes.SessionInfo, m => (string?)m.SelectToken("mode.phase") == "resting", "resting")["mode"]!;
        Check((long)resting["deadline"]! - (long)resting["startedAt"]! == 180000, "The selected time limit was not applied: " + resting);
        Check((string?)CurrentMode?["mode"] == "ultra" && JToken.DeepEquals(CurrentMode!["ultraWorkers"], JArray.Parse(workers)), "Ultra was not restored: " + CurrentMode);

        Mode("persistent");
        reply = Short(() => Ask("long-wait"));
        Check(int.Parse(reply.Split(' ')[1]) > 1 && reply.EndsWith(" Wait completed.", StringComparison.Ordinal), "A long wait must continue in further calls: " + reply);

        from = Send("pause");
        WaitForPhase(from, "resting");
        Stop();
        Finish(from, "aborted");
        Check((string?)CurrentMode?["phase"] == "cancelled", "Stop: " + CurrentMode);
        Check(Ask("next") == "alpha/Low next", "The turn after Stop did not run.");

        from = Send("pause");
        WaitForPhase(from, "resting");
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var run = typeof(PompSession).GetField("_acpRun", Hidden)!.GetValue(session)!;
        // The same timer as production, brought forward from one minute at the least.
        typeof(PompSession).GetMethod("ArmAcpDeadlineLocked", Hidden)!.Invoke(session, new[] { run, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 100 });
        Finish(from, "aborted");
        Check((string?)CurrentMode?["phase"] == "expired" && !TryMode("persistent"), "An expired run must stay stopped until it is turned off: " + CurrentMode);
        Mode("normal");

        settings.ModePolicy = new PompModePolicy(tokenLimit: 30);
        Mode("persistent");
        Ask("next");
        Check((string?)CurrentMode?["phase"] == "limited" && (int?)CurrentMode?["tokens"] == 38 && !TryMode("persistent"), "Token limit: " + CurrentMode);
        settings.ModePolicy = PompModePolicy.Default;
        Mode("normal");
        Mode("persistent");
        Mode("normal");
    }

    private void Ultra(string workspace, PompSessionOptions options)
    {
        Mode("ultra");
        Check(Ask("ultra 2") == "alpha/Low [alpha/Low task 0] [alpha/Low task 1]", "Automatic workers must use the chat's model.");
        Mode("ultra", Workers("[{worker:'model:antigravity-acp/beta',thinking:'high'},{}]"));
        var reply = Ask("ultra 3");
        Check(reply == "alpha/Low [beta/High task 0] [alpha/Low task 1] [beta/High task 2]", "Rows must be assigned in order: " + reply);

        // Nobody chose these levels for these models, so they follow what the model supports.
        var roster = new AgentRoster(workspace, options.UserHome, options.UserTeamsDirectory);
        void Save(string name, string? model, string level) => roster.SaveRole("project", new JObject { ["name"] = name, ["title"] = name,
            ["description"] = "Check the change.", ["instructions"] = "Report findings.", ["tools"] = "all", ["model"] = model, ["thinkingLevel"] = level }, null);
        Save("other-model", "antigravity-acp/beta", "xhigh");
        Save("chat-model", null, "max");
        Mode("ultra", Workers("[{worker:'agent:other-model'},{worker:'agent:chat-model'},{thinking:'minimal'},{worker:'model:antigravity-acp/beta',thinking:'low'}]"));
        reply = Ask("ultra 4");
        Check(reply == "alpha/Low [beta/High task 0] [alpha/High task 1] [alpha/Low task 2] [beta/Low task 3]", "Fitted levels: " + reply);

        // An explicit choice is applied exactly or refused, never replaced.
        Check(!TryMode("ultra", Workers("[{worker:'model:antigravity-acp/alpha',thinking:'xhigh'}]")), "An unsupported explicit level was accepted.");
        Check(!TryMode("ultra", Workers("[{worker:'model:antigravity-acp/gone'}]")), "An unknown model was accepted.");
        Mode("ultra", Workers("[{worker:'model:antigravity-acp/beta',thinking:'medium'}]"));
        var from = Send("ultra 1");
        reply = Finish(from);
        Check(!reply.Contains("beta/") && (bool?)WaitFor(from, UiMessageTypes.ChatToolEnd, m => (string?)m["toolName"] == "task", "task end")["isError"] == true,
            "An explicit level was silently replaced: " + reply);

        Mode("ultra");
        from = Send("ultra-hang");
        Cli? worker = null;
        Check(SpinWait.SpinUntil(() => { lock (gate) return (worker = processes.FirstOrDefault(cli => cli.Hanging)) != null; }, Patience), "The worker did not start its assignment.");
        Stop();
        Finish(from, "aborted");
        Check(worker!.Process.HasExited && (bool?)WaitFor(from, UiMessageTypes.ChatToolEnd, m => (string?)m["toolName"] == "task", "worker end")["isError"] == true,
            "Stop left a worker running.");
        Check(Ask("next") == "alpha/Low next", "The turn after Stop did not run.");
    }

    private void Proposals(string data)
    {
        ChatQuestionPreference.Set(data, true);
        Mode("ultra");
        foreach (var accept in new[] { true, false })
        {
            var from = Send("plan");
            var dialog = WaitFor(from, UiMessageTypes.DialogRequest, _ => true, "edit plan");
            var choices = dialog["options"]!.Values<string>().ToArray();
            MessageReceived?.Invoke(this, new UiMessage(UiMessageTypes.DialogRespond, new JObject {
                ["requestId"] = dialog["requestId"], ["value"] = accept ? choices[0] : choices.Last() }));
            var steps = JArray.Parse(Finish(from)).Values<string>().ToArray();
            Check(steps[0]!.Contains("choose_edit_plan"), "A worker started before the user chose a plan: " + steps[0]);
            Check(accept ? steps[1]!.Contains("Minimal fix") && steps[2]!.StartsWith("[alpha/Low", StringComparison.Ordinal)
                : steps[1]!.Contains("declined") && !steps[2]!.Contains("alpha/"), "Plan choice " + accept + ": " + string.Join(" | ", steps));
        }
        ChatQuestionPreference.Set(data, false);
    }

    // The same conversation switches between POMP running the team before the prompt and the coordinator asking for it.
    private void Team(string mode, string data)
    {
        ChatQuestionPreference.Set(data, false);
        var reply = Ask("team");
        Check(reply.Contains("first: alpha/Low") && reply.Contains("second: beta/High"), mode + " team without proposals: " + reply);

        ChatQuestionPreference.Set(data, true);
        string Coordinate(string text, string status, Action<int>? working = null)
        {
            var from = Send(text);
            var dialog = WaitFor(from, UiMessageTypes.DialogRequest, _ => true, "team plan");
            MessageReceived?.Invoke(this, new UiMessage(UiMessageTypes.DialogRespond, new JObject {
                ["requestId"] = dialog["requestId"], ["value"] = dialog["options"]![0] }));
            working?.Invoke(from);
            var answer = Finish(from, status);
            lock (gate)
            {
                Check(processes.Skip(1).All(cli => cli.Process.HasExited), mode + ": " + text + " left a member running.");
                var members = messages.Skip(from).Count(m => m.Type == UiMessageTypes.ChatToolStart && (string?)m.Payload?["toolName"] == "task");
                Check(status != "completed" || members == 2, $"{mode}: {members} member runs for one team run.");
            }
            return answer;
        }
        Cli.MemberDelay = 300;
        reply = Coordinate("team", "completed");
        Check(reply.Contains("first: alpha/Low") && reply.Contains("second: beta/High"), mode + " team: " + reply);
        Check(int.Parse(reply.Split(' ')[1]) > 1, "The team's wait was not split: " + reply);
        // Leaving early must not look like a finished team or keep its members working.
        Coordinate("team-leave", "error");
        Coordinate("team", "aborted", from =>
        {
            WaitFor(from, UiMessageTypes.ChatToolStart, m => (string?)m["toolName"] == "task", "member start");
            Stop();
        });
        Cli.MemberDelay = 0;
        Cli.FailMembers = true;
        reply = Coordinate("team", "error");
        Check(reply.Contains("(failed)"), "The coordinator did not receive the failure: " + reply);
        Cli.FailMembers = false;
        Check(Coordinate("team", "completed").Contains("first: alpha/Low"), mode + ": the next team run failed.");
    }

    private static void Teams(string root)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(root, "team-work")).FullName;
        var data = Path.Combine(root, "team-data");
        var host = new OfflineKnowledgeHost(workspace, data);
        var roster = new AgentRoster(workspace, root, Path.Combine(root, "teams"));
        foreach (var name in new[] { "first", "second" })
            roster.SaveRole("project", new JObject { ["name"] = name, ["title"] = name, ["description"] = "Check the change.", ["instructions"] = "Report findings.",
                ["tools"] = "all", ["model"] = name == "second" ? "antigravity-acp/beta" : null, ["thinkingLevel"] = name == "second" ? "xhigh" : null }, null);
        Short(() =>
        {
            foreach (var mode in new[] { "parallel", "pipeline", "lead" })
            {
                roster.SaveTeam("project", new JObject { ["id"] = mode + "-team", ["title"] = mode, ["goal"] = "Check modules", ["instructions"] = "Collect results.",
                    ["members"] = new JArray("first", "second"), ["mode"] = mode, ["membersOnly"] = false, ["isolation"] = false }, null);
                var page = new AcpModeChecks();
                var options = new PompSessionOptions { UserHome = root, UserTeamsDirectory = Path.Combine(root, "teams"),
                    AntigravityCliLocator = () => "offline", AcpLauncher = page };
                options.AcpCatalog.Update(AcpUltraChecks.KnownModels());
                using var session = host.Session(options);
                session.InitializeConversation(workspace, null, null, new ConversationPartnerPayload { Kind = "team", Id = mode + "-team" }, acp: true);
                session.AttachUi(page);
                session.EnsureStartedAsync(CancellationToken.None).GetAwaiter().GetResult();
                page.Team(mode, data);
            }
            return true;
        });
    }

    private sealed class SlowBuild : IHostTool, IPermissionGate
    {
        internal TaskCompletionSource<bool> Approval = new TaskCompletionSource<bool>();
        internal TaskCompletionSource<bool> Build = new TaskCompletionSource<bool>();
        internal int Starts, Cancelled;
        public HostToolDefinition Definition { get; } = new HostToolDefinition { Name = HostToolNames.BuildSolution };
        public PermissionKind ResolvePermission(HostToolInvocation invocation) => PermissionKind.FileWrite;
        public Task<PermissionRequest?> DescribePermissionAsync(HostToolInvocation invocation, CancellationToken token) => Task.FromResult<PermissionRequest?>(null);
        public void ResetSession() { }
        private async Task Until(Task task, CancellationToken token)
        {
            if (await Task.WhenAny(task, Task.Delay(Timeout.Infinite, token)) == task) return;
            Interlocked.Increment(ref Cancelled);
            token.ThrowIfCancellationRequested();
        }
        public async Task<PermissionResponse> RequestAsync(PermissionRequest request, CancellationToken token)
        {
            await Until(Approval.Task, token);
            return new PermissionResponse(PermissionDecision.Allow);
        }
        public async Task<HostToolResult> ExecuteAsync(HostToolInvocation invocation, CancellationToken token)
        {
            Interlocked.Increment(ref Starts);
            await Until(Build.Task, token);
            return HostToolResult.Text("Build succeeded.");
        }
    }

    // Visual Studio's own tools, for a worker as well as the chat: a build or an approval can take far longer than agy waits.
    private static void HostCalls(string root, bool chat)
    {
        var turn = new CancellationTokenSource();
        var build = new SlowBuild();
        var registry = new CustomToolRegistry();
        registry.Register(build);
        using var dispatcher = new HostToolDispatcher(registry, build, (_, _) => throw new InvalidOperationException("Unexpected send."));
        var policy = AcpToolPolicy.All;
        using var server = new AcpMcpServer(registry, dispatcher, NullPompLogger.Instance, _ => true, () => turn.Token,
            control: chat ? (_, _) => throw new InvalidOperationException("Unexpected control.") : (Func<HostToolInvocation, CancellationToken, Task<HostToolResult>>?)null,
            approvals: (root, () => OmpApprovalMode.AlwaysAsk), toolPolicy: () => policy);
        server.EditGate!.Permit();
        var tools = new AcpMcpClient(server.Descriptor);
        JObject Id(string id) => new JObject { ["callId"] = id };
        string Start()
        {
            var reply = tools.CallOnce(HostToolNames.BuildSolution, new JObject());
            return AcpMcpClient.RunningId(reply) ?? throw new InvalidOperationException("Expected a running call: " + reply);
        }
        Short(() =>
        {
            var id = Start();
            policy = AcpToolPolicy.FromRole(new AgentRole { Name = "reader", Tools = "readOnly" });
            Check((string?)JObject.Parse(server.EditGate.Decide(new JObject { ["name"] = "mcp_pomp-vs_wait_for_call" }))["decision"] == "auto_approve", "Waiting must not ask again.");
            policy = AcpToolPolicy.All;
            Check(AcpMcpClient.RunningId(tools.CallOnce("wait_for_call", Id(id))) == id && build.Starts == 0, "The approval was not kept open.");
            build.Approval.SetResult(true);
            Check(SpinWait.SpinUntil(() => build.Starts == 1, Patience), "The approved build did not start.");
            var slice = AcpMcpServer.CallSlice;
            AcpMcpServer.CallSlice = Patience; // Only the cancellation can end this wait.
            tools.Abandon("wait_for_call", Id(id));
            AcpMcpServer.CallSlice = slice;
            Check(AcpMcpClient.RunningId(tools.CallOnce("wait_for_call", Id(id))) == id, "Abandoning a wait lost the build.");
            build.Build.SetResult(true);
            Check(tools.CallOnce("wait_for_call", Id(id)) == "Build succeeded." && build.Starts == 1 && build.Cancelled == 0, "The build's result was lost.");
            Check(tools.CallOnce("wait_for_call", Id(id)).Contains("Unknown callId"), "A collected result was offered twice.");

            build.Build = new TaskCompletionSource<bool>();
            id = Start();
            Check(SpinWait.SpinUntil(() => build.Starts == 2, Patience), "The second build did not start.");
            turn.Cancel();
            Check(SpinWait.SpinUntil(() => build.Cancelled == 1, Patience), "The build outlived its turn.");
            turn = new CancellationTokenSource();
            Check(tools.CallOnce("wait_for_call", Id(id)).Contains("Unknown callId"), "A later turn collected an earlier turn's call.");

            // Results nobody collected keep their sessions past the limit of 16; once the turn ends, the next client brings the count back.
            var clients = new List<AcpMcpClient>();
            for (var i = 0; i < 20; i++)
            {
                build.Build = new TaskCompletionSource<bool>();
                clients.Add(new AcpMcpClient(server.Descriptor));
                Check(AcpMcpClient.RunningId(clients[i].CallOnce(HostToolNames.BuildSolution, new JObject())) != null, "Expected a running call.");
                build.Build.SetResult(true);
            }
            bool Open(AcpMcpClient client)
            {
                try { return client.Request("ping", new JObject())["result"] != null; }
                catch (IOException) { return false; }
            }
            Check(clients.All(Open), "A session with an uncollected result was closed.");
            turn.Cancel();
            turn = new CancellationTokenSource();
            clients.Add(new AcpMcpClient(server.Descriptor));
            Check(clients.Count(Open) == 16 && Open(clients.Last()), "The idle sessions over the limit stayed open.");
            return true;
        });
    }

    private static void Levels()
    {
        foreach (var (level, supported, expected) in new[]
        {
            ("high", "low,medium,high", "high"), ("xhigh", "low,medium,high", "high"), ("max", "low,high,xhigh", "xhigh"),
            ("medium", "low,high", "low"), ("minimal", "low,high", "low"), ("off", "medium,high", "medium"),
            ("Low", "low", "low"), ("XHigh", "low,medium,high", "high"), ("high", "custom,low", "low"), ("custom", "custom,low", "custom"), ("high", "custom", null), ("high", "", null),
        })
        {
            var actual = PompSession.FitAcpEffort(level, new JArray(supported.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)));
            Check(actual == expected, $"{level} on [{supported}]: expected {expected ?? "the model's default"}, got {actual}.");
        }
    }

    internal static void Run(string root)
    {
        Levels();
        var workspace = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
        var data = Path.Combine(root, "data");
        var page = new AcpModeChecks();
        var settings = new KnowledgeGuardChecks.Approver();
        var host = new OfflineKnowledgeHost(workspace, data);
        ChatQuestionPreference.Set(data, false);
        var options = new PompSessionOptions { UserHome = root, UserTeamsDirectory = Path.Combine(root, "teams"),
            AntigravityCliLocator = () => "offline", AcpLauncher = page };
        options.AcpCatalog.Update(AcpUltraChecks.KnownModels());
        using var session = host.Session(options, settings: settings);
        session.InitializeConversation(workspace, null, null, new ConversationPartnerPayload { Kind = "agent", Id = "pomp" }, acp: true);
        session.AttachUi(page);
        session.EnsureStartedAsync(CancellationToken.None).GetAwaiter().GetResult();
        page.Persistent(settings, session);
        Console.WriteLine("PASS: ACP Persistent applies its effort and limits, splits long waits, stops, expires and restores Ultra.");
        page.Ultra(workspace, options);
        Console.WriteLine("PASS: ACP Ultra runs parallel workers in order, fits inherited efforts, keeps explicit ones and stops with the turn.");
        page.Proposals(data);
        Console.WriteLine("PASS: ACP Ultra workers wait for the user's edit plan.");
        Teams(root);
        Console.WriteLine("PASS: ACP teams outlast a tool call, run once, report failures and stop with the request.");
        HostCalls(workspace, chat: true);
        HostCalls(workspace, chat: false);
        Console.WriteLine("PASS: Slow builds and approvals survive agy's tool limit in chats and workers, run once and end with their turn.");
    }

    private sealed class Cli
    {
        private readonly object gate = new object();
        private string model = "alpha", thinking = "Low";
        private JObject? server;
        private JToken? prompt;
        internal readonly AcpUltraChecks.Peer Process;
        internal volatile bool Hanging;
        internal static volatile int MemberDelay;
        internal static volatile bool FailMembers;

        internal Cli() => Process = new AcpUltraChecks.Peer(Respond);

        private static JObject Frame(JToken? id, JToken result) => new JObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

        private JObject? Respond(JObject request)
        {
            var args = request["params"] as JObject;
            switch ((string?)request["method"])
            {
                case "initialize":
                    return Frame(request["id"], JObject.Parse("{protocolVersion:1,agentInfo:{version:'1.6.3'},agentCapabilities:{}}"));
                case "session/new":
                    server = (JObject)args!["mcpServers"]![0]!;
                    return Frame(request["id"], new JObject { ["sessionId"] = "modes", ["configOptions"] = AcpUltraChecks.Configuration(model, thinking) });
                case "session/set_config_option":
                    if ((string?)args!["configId"] == "model") { model = (string)args["value"]!; thinking = "Low"; }
                    else thinking = (string)args["value"]!;
                    return Frame(request["id"], new JObject { ["configOptions"] = AcpUltraChecks.Configuration(model, thinking) });
                case "session/prompt":
                    lock (gate) prompt = request["id"];
                    var text = (string)args!["prompt"]![0]!["text"]!;
                    var body = text.Substring(text.LastIndexOf('\n') + 1);
                    // The turn restores its effort afterwards, so the answer states the one in use now.
                    var used = model + "/" + thinking;
                    var worker = text.Contains("POMP worker:");
                    // POMP supplies a finished team's reports as a second block.
                    var reports = args["prompt"]!.Count() > 1 ? (string?)args["prompt"]![1]!["text"] : null;
                    Task.Run(() => Answer(used, body, worker, reports));
                    return null;
                case "session/cancel":
                    Complete(null, "cancelled");
                    return null;
                default: throw new InvalidOperationException(request.ToString());
            }
        }

        private void Complete(string? text, string reason)
        {
            JToken? id;
            lock (gate) { id = prompt; prompt = null; }
            if (id == null) return;
            if (text != null)
                Process.Reply(new JObject { ["jsonrpc"] = "2.0", ["method"] = "session/update", ["params"] = new JObject { ["sessionId"] = "modes",
                    ["update"] = new JObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = new JObject { ["type"] = "text", ["text"] = text } } } });
            Process.Reply(Frame(id, new JObject { ["stopReason"] = reason, ["usage"] = new JObject { ["totalTokens"] = 38 } }));
        }

        private void Answer(string used, string body, bool worker, string? reports)
        {
            if (body == "hang") { Hanging = true; return; }
            if (worker || reports != null)
            {
                if (worker) Thread.Sleep(MemberDelay);
                Complete(used + " " + (reports ?? body), worker && FailMembers ? "refusal" : "end_turn");
                return;
            }
            string reply;
            try { reply = Script(body) is string result ? body == "plan" ? result : used + " " + result : used + " " + body; }
            catch (Exception ex) when (ex is IOException or WebException) { return; } // Stopped with the turn.
            Complete(reply, "end_turn");
        }

        private string? Script(string body)
        {
            if (!(body is "clock" or "long-wait" or "pause" or "plan" or "team" or "team-leave" || body.StartsWith("ultra", StringComparison.Ordinal))) return null;
            var tools = new AcpMcpClient(server!);
            string Sleep(long ms) => tools.Call("sleep", new JObject { ["duration_ms"] = ms });
            string Delegate(params string[] tasks)
            {
                var started = tools.Call("delegate_task", new JObject { ["tasks"] = new JArray(tasks) });
                return !started.StartsWith("{", StringComparison.Ordinal) ? started : string.Join(" ", JObject.Parse(started)["taskIds"]!
                    .Select(id => "[" + tools.Call("task_status", new JObject { ["taskId"] = id }) + "]"));
            }
            switch (body)
            {
                case "clock": return tools.Call("current_time", new JObject()) + " " + Sleep(5);
                case "pause": return Sleep(60000);
                case "ultra-hang": return Delegate("hang");
                case "team" or "team-leave":
                    tools.Call("choose_edit_plan", new JObject { ["plans"] = new JArray("Minimal fix", "Full rewrite") });
                    if (body == "team-leave") return AcpMcpClient.RunningId(tools.CallOnce("run_team", new JObject())) == null ? "finished" : "left";
                    var report = tools.Call("run_team", new JObject());
                    return tools.Waits + " " + report;
                case "plan":
                    var early = Delegate("too early");
                    var choice = tools.Call("choose_edit_plan", new JObject { ["plans"] = new JArray("Minimal fix", "Full rewrite") });
                    return new JArray(early, choice, Delegate("planned work")).ToString(Formatting.None);
                case "long-wait":
                    var waited = Sleep(400);
                    return tools.Waits + " " + waited;
                default: return Delegate(Enumerable.Range(0, int.Parse(body.Split(' ')[1])).Select(i => "task " + i).ToArray());
            }
        }
    }
}
