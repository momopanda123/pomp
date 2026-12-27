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
    // Set: the page takes no further message until this completes.
    private TaskCompletionSource<bool>? hold;
    public bool IsReady => true;
    public event EventHandler<UiMessage>? MessageReceived;

    public Task PostAsync(UiMessage message, CancellationToken cancellationToken = default)
    {
        lock (gate) { messages.Add(message); Monitor.PulseAll(gate); }
        return hold?.Task ?? Task.CompletedTask;
    }

    public IOmpProcess Start(OmpLaunchOptions options)
    {
        if (options.Arguments.Contains("rpc-ui")) return Engine();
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
        Check(resting["sentMode"] == null && resting["sentTier"] == null && (string?)resting["effort"] == "high", "Nobody observed the CLI's request: " + resting);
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

    internal static void SeedWorkerNotes(string data, string workspace, string home, string session)
    {
        var store = new KnowledgeStore(data, workspace, home);
        store.Create("Pinned", null, "project", "WORKER_DEFAULT_NOTE", mode: KnowledgeStore.ModePinned);
        var excluded = store.Create("Excluded", null, "project", "EXCLUDED_NOTE", mode: KnowledgeStore.ModePinned);
        var picked = store.Create("Manual", null, "project", "PICKED_ONLY_NOTE", mode: KnowledgeStore.ModeManual);
        new KnowledgeSelection(data, workspace).Merge(session, KnowledgeSelection.Choice.None,
            new KnowledgeSelection.Choice(new[] { picked }, new[] { excluded }, Array.Empty<string>()), store.List().Select(k => k.Id));
    }

    internal static void CheckWorkerNotes(string assignment) =>
        Check(assignment.Contains("WORKER_DEFAULT_NOTE") && !assignment.Contains("PICKED_ONLY_NOTE") && !assignment.Contains("EXCLUDED_NOTE"),
            "A worker lost default knowledge or saw notes restricted to the main conversation.");

    private void Ultra(string workspace, PompSessionOptions options)
    {
        Mode("ultra");
        Check(Ask("ultra 2") == "alpha/Low [alpha/Low task 0] [alpha/Low task 1]", "Automatic workers must use the chat's model.");
        lock (gate) CheckWorkerNotes(processes.First(cli => cli.WorkerPrompt != null).WorkerPrompt!);
        Mode("ultra", Workers("[{worker:'model:antigravity-acp/beta',thinking:'high'},{}]"));
        var from = Send("ultra 3");
        var reply = Finish(from);
        Check(reply == "alpha/Low [beta/High task 0] [alpha/Low task 1] [beta/High task 2]", "Rows must be assigned in order: " + reply);
        Check((string?)CurrentMode?["phase"] == "completed" && (long?)CurrentMode?["tokens"] == 38 + 3 * 17, "The turn's tokens must include its workers: " + CurrentMode);
        WaitFor(from, UiMessageTypes.SessionInfo, m => (string?)m.SelectToken("mode.phase") == "running" && (long?)m.SelectToken("mode.tokens") >= 3 * 17, "live worker tokens");
        for (var i = 0; i < 3; i++) Stream(from, "task " + i, i % 2, (i % 2 == 0 ? "beta/High" : "alpha/Low") + " task " + i, 17);
        var workers = Reload(from);
        Check(workers.Select(m => (string?)m["taskId"]).Distinct().Count() == 3, "A reload after the turn must replay all its workers.");
        foreach (var task in workers.GroupBy(m => (string?)m["taskId"]))
        {
            var log = "Replayed worker:\n" + string.Join("\n", task.Select(m => m.ToString(Formatting.None)));
            var thinking = task.Single(m => (string?)m["deltaKind"] == "thinking");
            Check((string?)thinking["delta"] == "Reading first.\n  Then   compare. " && (string?)thinking["progressText"] == "Then compare.", "Deltas were not merged. " + log);
            Check((string?)task.First()["kind"] == "start" && (string?)task.Last()["kind"] == "end" && (long?)task.Last()["tokens"] == 17, "Wrong order. " + log);
            Check((string?)task.Single(m => (string?)m["deltaKind"] == "text")["delta"] == (string?)task.Last()["text"], "Wrong answer. " + log);
        }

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
        from = Send("ultra 1");
        reply = Finish(from);
        Check(!reply.Contains("beta/") && (bool?)WaitFor(from, UiMessageTypes.ChatToolEnd, m => (string?)m["toolName"] == "task", "task end")["isError"] == true,
            "An explicit level was silently replaced: " + reply);
        Check((string?)Updates(from, "end").Single()["status"] == "error", "A refused worker's sub-chat must end with an error.");

        Mode("ultra");
        from = Send("ultra-hang");
        Cli? worker = null;
        Check(SpinWait.SpinUntil(() => { lock (gate) return (worker = processes.FirstOrDefault(cli => cli.Hanging)) != null; }, Patience), "The worker did not start its assignment.");
        WaitFor(from, UiMessageTypes.UltraWorkerDelta, m => (string?)m["progressText"] == "Then compare.", "hanging worker's text");
        workers = Reload(from);
        Check(workers.Length == 2 && (string?)workers[0]["kind"] == "start" && (string?)workers[1]["delta"] == "Reading first.\n  Then   compare. ",
            "A reload during the turn must replay the running worker: " + string.Join("\n", workers.Select(m => m.ToString(Formatting.None))));
        from = Mark; // The replay repeated earlier turns' ends.
        Stop();
        Finish(from, "aborted");
        Check(worker!.Process.HasExited && (bool?)WaitFor(from, UiMessageTypes.ChatToolEnd, m => (string?)m["toolName"] == "task", "worker end")["isError"] == true,
            "Stop left a worker running.");
        Check((string?)Updates(from, "end").Single()["status"] == "cancelled", "Stop must end the worker's sub-chat.");
        Check(Ask("next") == "alpha/Low next", "The turn after Stop did not run.");
    }

    private JObject[] Payloads(int from, string type) { lock (gate) return messages.Skip(from).Where(m => m.Type == type).Select(m => (JObject)m.Payload!).ToArray(); }
    private JObject[] Updates(int from, string kind) => Payloads(from, UiMessageTypes.UltraWorkerUpdate).Where(m => (string?)m["kind"] == kind).ToArray();

    // The page reloads: the worker frames replayed for the turn that was sent at the mark, all of them after its start.
    private JObject[] Reload(int turn)
    {
        var prompt = (string?)WaitFor(turn, UiMessageTypes.ChatTurnStarted, _ => true, "turn start")["promptId"];
        var from = Mark;
        MessageReceived?.Invoke(this, new UiMessage(UiMessageTypes.UiReady, new JObject()));
        WaitFor(from, UiMessageTypes.ChatReplayEnd, _ => true, "replay end");
        List<UiMessage> log;
        lock (gate) log = messages.Skip(from).SkipWhile(m => m.Type != UiMessageTypes.ChatReplayBegin).TakeWhile(m => m.Type != UiMessageTypes.ChatReplayEnd).ToList();
        bool Owned(UiMessage m) => m.Type is UiMessageTypes.UltraWorkerUpdate or UiMessageTypes.UltraWorkerDelta && (string?)m.Payload!["promptId"] == prompt;
        var start = log.FindIndex(m => m.Type == UiMessageTypes.ChatTurnStarted && (string?)m.Payload!["promptId"] == prompt);
        Check(start > 0 && !log.Take(start).Any(Owned), "Worker frames must follow their turn's start: " + string.Join(", ", log.Select(m => m.Type)));
        return log.Skip(start).Where(Owned).Select(m => (JObject)m.Payload!).ToArray();
    }

    // Two workers that stream at once for a long time, with a page that opens late and reads slowly.
    private static void Journal()
    {
        using var hub = new UiHub(NullPompLogger.Instance);
        void Delta(string task, string text, long tokens, string message = "m1") => hub.Post(UiMessageTypes.UltraWorkerDelta, new UltraWorkerDeltaPayload
            { SessionId = "s", PromptId = "p", TaskId = task, MessageId = message, Delta = text, Tokens = tokens });
        void Update(string task, string kind, string? tool = null, string? text = null, long? tokens = null, string? progress = null) =>
            hub.Post(UiMessageTypes.UltraWorkerUpdate, new UltraWorkerUpdatePayload { SessionId = "s", PromptId = "p", TaskId = task, Kind = kind,
                Status = kind is "start" or "status" ? "running" : null, ToolCallId = tool, Text = text, Tokens = tokens, ProgressText = progress });
        hub.Post(UiMessageTypes.ChatTurnStarted, new ChatTurnStartedPayload { PromptId = "p", Text = "go" });
        foreach (var task in new[] { "a", "b" }) Update(task, "start");
        const int Rounds = 1000; // More frames than the log keeps, so an unfolded run would drop its own turn.
        for (var i = 1; i <= Rounds; i++)
            foreach (var task in new[] { "a", "b" })
            {
                Update(task, "status", tokens: i);
                Delta(task, "x", i);
            }
        Update("a", "toolUpdate", "t1", "one", progress: "Reading");
        Update("a", "toolUpdate", "t1", "one two", tokens: 1001);
        Update("a", "toolUpdate", "t2", "other");
        Update("a", "status", tokens: 1002);
        Update("a", "status", tokens: 1003, progress: "Done");
        Delta("a", "next", 1004, "m2");
        Delta("b", "y", 1001);

        var page = new AcpModeChecks { hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
        hub.Attach(page);
        // The replay is still queued: this text must reach the page once, not also inside the queued frame.
        Delta("b", "!", 1002);
        page.hold.SetResult(true);
        page.WaitFor(0, UiMessageTypes.UltraWorkerDelta, m => ((string)m["delta"]!).EndsWith("!", StringComparison.Ordinal), "live text after the replay");
        Check((bool?)page.WaitFor(0, UiMessageTypes.ChatReplayBegin, _ => true, "replay")["truncated"] != true, "Worker frames pushed their turn out of the log.");
        JObject[] Of(string task) { lock (page.gate) return page.messages.Where(m => (string?)m.Payload?["taskId"] == task).Select(m => (JObject)m.Payload!).ToArray(); }
        var a = Of("a");
        var text = new string('x', Rounds);
        Check(a.Length == 5 && (string?)a[1]["delta"] == text && (long?)a[1]["tokens"] == Rounds, "Interleaved text was not merged: " + a.Length);
        Check((string?)a[2]["text"] == "one two" && (string?)a[2]["progressText"] == "Reading" && (long?)a[2]["tokens"] == 1001, "Tool updates: " + a[2]);
        Check((string?)a[3]["toolCallId"] == "t2" && (string?)a[3]["text"] == "other" && (long?)a[3]["tokens"] == 1003 && (string?)a[3]["progressText"] == "Done", "Status updates: " + a[3]);
        Check((string?)a[4]["messageId"] == "m2" && (string?)a[4]["delta"] == "next", "A new message must stay separate: " + a[4]);
        Check(string.Concat(Of("b").Select(m => (string?)m["delta"])) == text + "y!", "Queued text was changed or repeated.");
    }

    // One worker's sub-chat: its own prompt, a thinking step with a tool call, then the answer as a separate message.
    private void Stream(int from, string assignment, int index, string answer, long tokens)
    {
        var start = Updates(from, "start").Single(m => (string?)m["assignment"] == assignment);
        var task = (string)start["taskId"]!;
        var turn = (string?)WaitFor(from, UiMessageTypes.ChatTurnStarted, _ => true, "turn start")["promptId"];
        JObject[] all;
        lock (gate) all = messages.Skip(from).Where(m => m.Type is UiMessageTypes.UltraWorkerUpdate or UiMessageTypes.UltraWorkerDelta && (string?)m.Payload!["taskId"] == task)
            .Select(m => (JObject)m.Payload!).ToArray();
        var log = assignment + ":\n" + string.Join("\n", all.Select(m => m.ToString(Formatting.None)));
        Check(all.All(m => (int?)m["workerIndex"] == index && (string?)m["sessionId"] == Session && (string?)m["promptId"] == turn), "Wrong owner. " + log);
        Check(WaitFor(from, UiMessageTypes.ChatToolStart, m => (string?)m["toolCallId"] == task, "task card") != null &&
            all[0] == start && (string?)start["status"] == "running" && !string.IsNullOrEmpty((string?)start["workerLabel"]), "Wrong start. " + log);
        JObject One(string kind) => all.Single(m => (string?)m["kind"] == kind);
        string Text(string kind) => string.Concat(all.Where(m => (string?)m["deltaKind"] == kind).Select(m => (string?)m["delta"]));
        Check(Text("thinking") == "Reading first.\n  Then   compare. " && Text("text") == answer, "Wrong text. " + log);
        var thinking = all.Last(m => (string?)m["deltaKind"] == "thinking");
        var text = all.Last(m => (string?)m["deltaKind"] == "text");
        Check((string?)thinking["progressText"] == "Then compare." && (long?)thinking["tokens"] > 0, "Wrong live progress. " + log);
        Check((string?)thinking["messageId"] != (string?)text["messageId"], "Text after a tool call belongs to a new message. " + log);
        var tool = One("toolStart");
        var result = One("toolEnd");
        Check((string?)tool["toolCallId"] == (string?)result["toolCallId"] && ((string)tool["toolArgs"]!).Contains("source.cs") && ((string)tool["progressText"]!).Contains("source.cs") &&
            (string?)result["text"] is string output && output.Contains("file text") && (bool?)result["isError"] == false, "Wrong tool call. " + log);
        var end = One("end");
        Check(all.Last() == end && (string?)end["status"] == "completed" && (string?)end["text"] == answer && (long?)end["tokens"] == tokens, "Wrong end. " + log);
    }

    // omp itself, both as an ACP chat's private worker and as a native Ultra chat. It knows no POMP modes: the extension only takes
    // /pomp-mode, and the host counts the run from the messages' usage and the subagents' progress.
    private readonly List<JObject> subagents = new List<JObject>();
    // A native turn stays open until the test ends it; set once the engine has sent everything else.
    private Action<long>? engineProgress;
    private volatile Action? engineFinish;
    private volatile JObject? engineMode;

    private IOmpProcess Engine()
    {
        AcpUltraChecks.Peer peer = null!;
        void Emit(string json, JToken? id = null)
        {
            var frame = JObject.Parse(json);
            if (id != null) frame["id"] = id.DeepClone();
            if (!peer.HasExited) peer.Reply(frame);
        }
        void Work(JToken id)
        {
            Emit("{type:'agent_start'}");
            Emit("{type:'message_start',messageId:'m1',message:{role:'assistant'}}");
            Emit("{type:'message_update',messageId:'m1',assistantMessageEvent:{type:'thinking_delta',delta:'Reading first.\\n  Then '}}");
            Emit("{type:'message_update',messageId:'m1',assistantMessageEvent:{type:'thinking_delta',delta:'  compare. '}}");
            Emit("{type:'message_end',messageId:'m1',message:{role:'assistant',stopReason:'toolUse',content:[],usage:{input:10,output:5,cacheRead:900}}}");
            Emit("{type:'tool_execution_start',toolCallId:'t1',toolName:'read',args:{path:'source.cs'}}");
            Emit("{type:'tool_execution_update',toolCallId:'t1',toolName:'read',partialResult:{content:[{type:'text',text:'file'}]}}");
            Emit("{type:'tool_execution_end',toolCallId:'t1',toolName:'read',result:{content:[{type:'text',text:'file text'}]}}");
            Emit("{type:'message_start',message:{role:'assistant'}}");
            // The first task streams its answer; the second sends it only with the finished message.
            if (Interlocked.Increment(ref engineRuns) == 1) Emit("{type:'message_update',assistantMessageEvent:{type:'text_delta',delta:'Checked.'}}");
            Emit("{type:'message_end',message:{role:'assistant',stopReason:'stop',content:[{type:'text',text:'Checked.'}],usage:{input:20,output:5,cacheRead:900}}}");
            Emit("{type:'prompt_result',agentInvoked:true,status:'completed',sessionSettled:true}", id);
        }
        void Chat(JToken id, string text)
        {
            var worker = "worker-" + text;
            void Progress(long tokens)
            {
                lock (subagents)
                {
                    subagents.RemoveAll(job => (string?)job["id"] == worker);
                    subagents.Add(new JObject { ["id"] = worker, ["agent"] = "task", ["status"] = "running", ["progress"] = new JObject { ["tokens"] = tokens } });
                }
                peer.Reply(new JObject { ["type"] = "subagent_progress", ["payload"] = new JObject { ["id"] = worker, ["progress"] = new JObject { ["tokens"] = tokens } } });
            }
            void End()
            {
                Emit("{type:'agent_end'}");
                Emit("{type:'prompt_result',agentInvoked:true,status:'completed',sessionSettled:true}", id);
                Emit("{type:'session_settled'}");
            }
            Emit("{type:'agent_start'}");
            if (text == "main")
            {
                Emit("{type:'message_start',messageId:'c1',message:{role:'assistant'}}");
                Emit("{type:'message_end',messageId:'c1',message:{role:'assistant',stopReason:'toolUse',content:[],usage:{input:50,output:10,cacheRead:900}}}");
            }
            peer.Reply(new JObject { ["type"] = "subagent_lifecycle", ["payload"] = new JObject { ["id"] = worker, ["agent"] = "task", ["status"] = "started" } });
            Progress(40);
            engineProgress = Progress;
            engineFinish = End;
        }
        peer = new AcpUltraChecks.Peer(command =>
        {
            var type = (string?)command["type"];
            JToken? data = null;
            Action? then = null;
            switch (type)
            {
                case "get_available_commands":
                    data = new JObject { ["commands"] = new JArray(new[] { "pomp-permissions", "pomp-native-worker", "pomp-guard", "pomp-mode" }
                        .Select(name => new JObject { ["name"] = name, ["source"] = "extension" })) };
                    break;
                case "get_state":
                    data = new JObject { ["sessionId"] = "native", ["isSettled"] = true, ["model"] = JObject.Parse("{provider:'openai',id:'first'}") };
                    break;
                case "get_subagents": lock (subagents) data = new JObject { ["subagents"] = new JArray(subagents) }; break;
                case "prompt":
                    var text = (string)command["message"]!;
                    var id = command["id"]!;
                    const string guard = "/pomp-native-worker ", mode = "/pomp-mode ";
                    data = new JObject { ["agentInvoked"] = !text.StartsWith("/", StringComparison.Ordinal) };
                    if (text.StartsWith(guard, StringComparison.Ordinal))
                    {
                        var worker = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(text.Substring(guard.Length))))["id"];
                        then = () => Emit("{type:'extension_ui_request',method:'notify',id:'n',message:'pomp-native-worker:" + worker + "'}");
                    }
                    else if (text.StartsWith(mode, StringComparison.Ordinal)) engineMode = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(text.Substring(mode.Length))));
                    else if (text.StartsWith("POMP delegated task", StringComparison.Ordinal)) then = () => Work(id);
                    else if (!text.StartsWith("/", StringComparison.Ordinal)) then = () => Chat(id, text);
                    break;
            }
            peer.Reply(new JObject { ["type"] = "response", ["id"] = command["id"], ["command"] = type, ["data"] = data, ["success"] = true });
            then?.Invoke();
            return null;
        });
        peer.Reply(new JObject { ["type"] = "ready" });
        return peer;
    }

    private int engineRuns;

    private static void NativeWorkers(string root)
    {
        PompSession Open(string name, AcpModeChecks page, bool acp)
        {
            var workspace = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            var env = new OfflineKnowledgeHost(workspace, Path.Combine(root, name + "-data"));
            // A private worker starts only with POMP's own policy modules, and a native chat has modes only with the package.
            var extensions = Directory.CreateDirectory(Path.Combine(env.ExtensionDirectory, OmpExtensionArguments.PackageDirectoryName, "extensions")).FullName;
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(extensions)!, "package.json"), "{\"omp\":{\"extensions\":[\"./extensions/permissions.ts\"]}}");
            foreach (var module in new[] { "permissions", "pre-edit", "native-worker" }) File.WriteAllText(Path.Combine(extensions, module + ".ts"), "");
            ChatQuestionPreference.Set(env.DataDirectory, false);
            var options = new PompSessionOptions { UserHome = root, UserTeamsDirectory = Path.Combine(root, "teams"), AntigravityCliLocator = () => acp ? "offline" : null, AcpLauncher = page,
                Resolver = new OmpExecutableResolver(path => path == Path.Combine(root, "omp.exe"), key => key == "PATH" ? root : null) };
            options.AcpCatalog.Update(AcpUltraChecks.KnownModels());
            var session = new PompSession(new KnowledgeGuardChecks.Approver(), env, env, new CustomToolRegistry(), NullPompLogger.Instance, page, options);
            if (acp) session.InitializeConversation(workspace, null, null, new ConversationPartnerPayload { Kind = "agent", Id = "pomp" }, acp: true);
            session.AttachUi(page);
            session.EnsureStartedAsync(CancellationToken.None).GetAwaiter().GetResult();
            if (!acp) session.WaitForConversationAsync(CancellationToken.None).GetAwaiter().GetResult();
            return session;
        }
        var chat = new AcpModeChecks();
        using (Open("acp", chat, acp: true))
        {
            chat.Mode("ultra", Workers("[{worker:'model:openai/first'}]"));
            foreach (var form in new[] { "streamed", "finished" })
            {
                var from = chat.Send("ultra 1");
                var reply = chat.Finish(from);
                Check(reply == "alpha/Low [Checked.]", form + " native worker: " + reply);
                chat.Stream(from, "task 0", 0, "Checked.", 40);
                Check((long?)chat.CurrentMode?["tokens"] == 38 + 40 + 2 * 900, "The run budget must include both worker cache reads: " + chat.CurrentMode);
            }
        }
        var native = new AcpModeChecks();
        using (Open("native", native, acp: false))
        {
            native.Mode("ultra");
            Check((string?)native.engineMode?["mode"] == "ultra" && (string?)native.engineMode["model"] == "first", "The extension was not told about Ultra: " + native.engineMode);
            // Each run counts its own worker once, on top of the main agent's usage; a late, lower report takes nothing back.
            // The main agent's cache reads count toward the run's budget.
            foreach (var (text, first, reports, last) in new[] { ("worker", 40L, new long[0], 40L), ("main", 1000L, new long[0], 1000L),
                ("live", 40L, new[] { 70L }, 70L), ("late", 40L, new[] { 70L, 50L }, 70L) })
            {
                native.engineFinish = null;
                var from = native.Send(text);
                Check(SpinWait.SpinUntil(() => native.engineFinish != null, Patience), text + ": the engine did not start its turn.");
                var started = (long)native.WaitFor(from, UiMessageTypes.SessionInfo, m => (string?)m.SelectToken("mode.phase") == "running" &&
                    (long?)m.SelectToken("mode.tokens") == first, text + " first tokens").SelectToken("mode.startedAt")!;
                foreach (var report in reports) native.engineProgress!(report);
                native.WaitFor(from, UiMessageTypes.SessionInfo, m => (string?)m.SelectToken("mode.phase") == "running" &&
                    (long?)m.SelectToken("mode.startedAt") == started && (long?)m.SelectToken("mode.tokens") == last, text + " live tokens");
                native.engineFinish!();
                native.Finish(from);
                native.WaitFor(from, UiMessageTypes.SessionInfo, m => (string?)m.SelectToken("mode.phase") == "completed" && (long?)m.SelectToken("mode.startedAt") == started, text + " end");
                var counts = native.Payloads(from, UiMessageTypes.SessionInfo).Where(m => (long?)m.SelectToken("mode.startedAt") == started)
                    .Select(m => (long?)m.SelectToken("mode.tokens") ?? 0).ToArray();
                Check(counts.SequenceEqual(counts.OrderBy(n => n)) && counts.Last() == last && (long?)native.CurrentMode?["tokens"] == last,
                    text + ": wrong tokens: " + string.Join(", ", counts));
            }
        }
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
        Check(Payloads(0, UiMessageTypes.UltraWorkerUpdate).Length + Payloads(0, UiMessageTypes.UltraWorkerDelta).Length == 0, "Team members have no Ultra sub-chat.");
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

        // The members' tokens alone and the coordinator's alone stay under the limit. Their sum passes it while the coordinator
        // answers, which stops the run.
        ChatQuestionPreference.Set(data, false);
        var budget = new AcpModeChecks();
        var limited = new PompSessionOptions { UserHome = root, UserTeamsDirectory = Path.Combine(root, "teams"),
            AntigravityCliLocator = () => "offline", AcpLauncher = budget };
        limited.AcpCatalog.Update(AcpUltraChecks.KnownModels());
        using var chat = host.Session(limited, settings: new KnowledgeGuardChecks.Approver { ModePolicy = new PompModePolicy(tokenLimit: 60) });
        chat.InitializeConversation(workspace, null, null, new ConversationPartnerPayload { Kind = "team", Id = "parallel-team" }, acp: true);
        chat.AttachUi(budget);
        chat.EnsureStartedAsync(CancellationToken.None).GetAwaiter().GetResult();
        budget.Mode("persistent");
        budget.Finish(budget.Send("team"), "aborted");
        Check((string?)budget.CurrentMode?["phase"] == "limited" && (long?)budget.CurrentMode?["tokens"] >= 60, "The token limit left out the team's members: " + budget.CurrentMode);
    }

    // What a role may do in an ACP chat, and what the MCP endpoint refuses although the CLI's own permission hook was skipped.
    private static void RolePolicies(string root)
    {
        static bool Allows(AcpToolPolicy policy, string name, string? host = null) =>
            policy.CheckRoleAndToggles(name, host, new JObject(), readOnlyRun: false, disabledTools: null) == null;
        var roles = new AgentRoster(root, Path.Combine(root, "policy-home"), Path.Combine(root, "policy-teams")).ListRoles();
        foreach (var name in new[] { "scout", "reviewer", "security-reviewer" })
        {
            var policy = AcpToolPolicy.FromRole(roles.Single(role => role.Name == name && role.Scope == "bundled"));
            foreach (var read in new[] { "read_file", "grep_search", "view_file" }) Check(Allows(policy, read), name + " cannot use " + read);
            Check(policy.AllowsHostTool(HostToolNames.ReadBuffer, false, null), name + " cannot read a buffer.");
            foreach (var write in new[] { "write_file", "edit_file", "run_command", "invoke_subagent" }) Check(!Allows(policy.WithDesktop(), write), name + " may use " + write);
            foreach (var control in new[] { HostToolNames.EditBufferHashline, HostToolNames.BuildSolution, "delegate_task", "computer" })
                Check(!Allows(policy.WithDesktop(), "call_mcp_tool", control), name + " may use " + control);
        }
        var custom = AcpToolPolicy.FromRole(new AgentRole { Name = "reader", Tools = "custom", CustomToolNames = new[] { "read" } });
        Check(!Allows(custom, "call_mcp_tool", "computer") && Allows(custom.WithDesktop(), "call_mcp_tool", "computer") &&
            !Allows(custom.WithDesktop(), "write_file"), "Only the user's switch adds screen control to a custom role, and nothing else.");

        var registry = new CustomToolRegistry();
        using var dispatcher = new HostToolDispatcher(registry, new SlowBuild(), (_, _) => throw new InvalidOperationException("Unexpected send."));
        var current = AcpToolPolicy.All;
        var starts = 0;
        using var server = new AcpMcpServer(registry, dispatcher, NullPompLogger.Instance, _ => true, () => CancellationToken.None,
            control: (_, _) => { starts++; return Task.FromResult(HostToolResult.Text("started")); },
            approvals: (root, () => OmpApprovalMode.Yolo), toolPolicy: () => current);
        var tools = new AcpMcpClient(server.Descriptor);
        string Delegate() => tools.CallOnce("delegate_task", new JObject { ["tasks"] = new JArray("x") });
        Check(Delegate() == AcpEditGate.Reason && starts == 0, "Work was delegated before an edit plan was chosen.");
        server.EditGate!.Permit();
        current = custom;
        Check(Delegate() != "started" && starts == 0, "A role without the task tool delegated.");
        current = AcpToolPolicy.All;
        Check(Delegate() == "started" && starts == 1, "Permitted delegation was refused.");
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
        Journal();
        Console.WriteLine("PASS: Parallel workers' streams fold per task in the replay log and never push their turn out of it.");
        var workspace = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
        var data = Path.Combine(root, "data");
        var page = new AcpModeChecks();
        var settings = new KnowledgeGuardChecks.Approver();
        var host = new OfflineKnowledgeHost(workspace, data);
        ChatQuestionPreference.Set(data, false);
        SeedWorkerNotes(data, workspace, root, "acp:modes");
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
        NativeWorkers(Path.Combine(root, "native"));
        Console.WriteLine("PASS: Ultra workers on ACP and omp stream their own sub-chats and their tokens count once in the turn's total.");
        page.Proposals(data);
        Console.WriteLine("PASS: ACP Ultra workers wait for the user's edit plan.");
        Teams(root);
        Console.WriteLine("PASS: ACP teams outlast a tool call, run once, report failures, count toward the token limit and stop with the request.");
        RolePolicies(workspace);
        Console.WriteLine("PASS: Bundled read roles read and never write, and the ACP endpoint applies the role and the edit plan itself.");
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
        internal string? WorkerPrompt;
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
                    if (worker) WorkerPrompt = text;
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

        private void Update(JObject update) => Process.Reply(new JObject { ["jsonrpc"] = "2.0", ["method"] = "session/update",
            ["params"] = new JObject { ["sessionId"] = "modes", ["update"] = update } });

        private void Complete(string? text, string reason, long tokens = 38)
        {
            JToken? id;
            lock (gate) { id = prompt; prompt = null; }
            if (id == null) return;
            if (text != null) Update(new JObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = new JObject { ["type"] = "text", ["text"] = text } });
            Process.Reply(Frame(id, new JObject { ["stopReason"] = reason, ["usage"] = new JObject { ["totalTokens"] = tokens } }));
        }

        private void Answer(string used, string body, bool worker, string? reports)
        {
            void Think()
            {
                Update(JObject.Parse("{sessionUpdate:'agent_thought_chunk',content:{type:'text',text:'Reading first.\\n  Then '}}"));
                Update(JObject.Parse("{sessionUpdate:'agent_thought_chunk',content:{type:'text',text:'  compare. '}}"));
            }
            if (body == "hang") { Think(); Hanging = true; return; }
            if (worker || reports != null)
            {
                if (worker)
                {
                    Thread.Sleep(MemberDelay);
                    Think();
                    Update(JObject.Parse("{sessionUpdate:'tool_call',toolCallId:'t1',kind:'read',title:'Read source.cs',status:'pending',rawInput:{path:'source.cs'}}"));
                    Update(JObject.Parse("{sessionUpdate:'tool_call_update',toolCallId:'t1',status:'completed',content:[{type:'content',content:{type:'text',text:'file text'}}]}"));
                }
                Complete(used + " " + (reports ?? body), worker && FailMembers ? "refusal" : "end_turn", worker ? 17 : 38);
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
