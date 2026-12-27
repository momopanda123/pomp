using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Internal;
using Pomp.Tools;
using Pomp.Ui;

// dotnet run --project tests/AgentRoles -- --history-open
internal sealed class HistoryOpenChecks : IUiReplayChannel, IOmpProcessLauncher
{
    private readonly List<UiMessage> allMessages = new List<UiMessage>();
    private readonly object msgGate = new object();
    private int launched;

    public bool IsReady => true;
    public event EventHandler<UiMessage>? MessageReceived;

    public Task PostAsync(UiMessage message, CancellationToken cancellationToken = default)
    {
        Record(message);
        return Task.CompletedTask;
    }

    public Task PostReplayAsync(IReadOnlyList<UiMessage> frames, CancellationToken cancellationToken)
    {
        foreach (var frame in frames) Record(frame);
        return Task.CompletedTask;
    }

    private void Record(UiMessage message)
    {
        var copy = new UiMessage(message.Type, message.Payload?.DeepClone(), message.Id);
        lock (msgGate) allMessages.Add(copy);
    }

    private UiMessage WaitFor(Func<UiMessage, bool> predicate, string description, int timeoutMs = 6000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            lock (msgGate)
            {
                var found = allMessages.LastOrDefault(predicate);
                if (found != null) return found;
            }
            Thread.Sleep(20);
        }
        throw new TimeoutException("Timed out waiting for: " + description);
    }

    private int MessageCount { get { lock (msgGate) return allMessages.Count; } }

    private List<UiMessage> MessagesSince(int startIndex)
    {
        lock (msgGate) return allMessages.Skip(startIndex).ToList();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("HistoryOpenChecks failed: " + message);
    }

    private static (string SessionId, List<JObject> Messages) ReadJournal(string path)
    {
        var id = "";
        var messages = new List<JObject>();
        foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var obj = JObject.Parse(line);
            if ((string?)obj["type"] == "session") id = (string?)obj["id"] ?? "";
            else if ((string?)obj["type"] == "message" && obj["message"] is JObject msg) messages.Add(msg);
        }
        return (id, messages);
    }

    public IOmpProcess Start(OmpLaunchOptions options)
    {
        if (!options.Arguments.Contains("rpc-ui")) throw new InvalidOperationException("Unexpected launch: " + string.Join(" ", options.Arguments));
        var session = "ephemeral-" + Interlocked.Increment(ref launched);
        string? sessionFile = null;
        var sessionMessages = new List<JObject>();
        AcpUltraChecks.Peer? peer = null;
        peer = new AcpUltraChecks.Peer(command =>
        {
            var type = (string?)command["type"];
            var ok = true;
            JToken? data = null;
            switch (type)
            {
                case "get_available_commands":
                    data = JObject.Parse("{commands:[{name:'pomp-partner',source:'extension'},{name:'pomp-permissions',source:'extension'},{name:'pomp-tools',source:'extension'}]}");
                    break;
                case "get_state":
                    data = new JObject
                    {
                        ["sessionId"] = session,
                        ["sessionFile"] = sessionFile,
                        ["sessionName"] = "",
                        ["isSettled"] = true,
                        ["thinkingLevel"] = "high",
                        ["model"] = new JObject { ["provider"] = "openai", ["id"] = "gpt-5" },
                    };
                    break;
                case "switch_session":
                    var path = (string?)command["sessionPath"];
                    if (string.IsNullOrEmpty(path) || !File.Exists(path)) { ok = false; break; }
                    (session, sessionMessages) = ReadJournal(path!);
                    sessionFile = path;
                    data = new JObject { ["cancelled"] = false };
                    break;
                case "get_messages":
                    data = new JObject { ["messages"] = new JArray(sessionMessages.Select(m => m.DeepClone())) };
                    break;
                case "get_messages_page":
                    data = new JObject { ["messages"] = new JArray(sessionMessages.Select(m => m.DeepClone())), ["totalMessages"] = sessionMessages.Count };
                    break;
                case "get_available_thinking_levels":
                    data = new JArray("low", "high");
                    break;
                case "prompt":
                    var text = (string)command["message"]!;
                    if (text.StartsWith("/pomp-tools ", StringComparison.Ordinal))
                    {
                        var tools = new JObject
                        {
                            ["id"] = text.Split(' ').Last(),
                            ["sessionId"] = session,
                            ["available"] = true,
                            ["all"] = new JArray(),
                            ["defaults"] = new JArray(),
                            ["active"] = new JArray(),
                        };
                        peer!.Reply(new JObject
                        {
                            ["type"] = "extension_ui_request",
                            ["method"] = "notify",
                            ["id"] = Guid.NewGuid().ToString("N"),
                            ["message"] = "pomp-tools-result:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(tools.ToString())),
                        });
                    }
                    data = new JObject { ["agentInvoked"] = false };
                    break;
            }
            return new JObject { ["type"] = "response", ["id"] = command["id"], ["command"] = type, ["data"] = data, ["success"] = ok };
        });
        peer.Reply(new JObject { ["type"] = "ready" });
        return peer;
    }

    private static string WriteJournal(string sessionsDir, string workspace, string sessionId, string userText, string assistantText, DateTimeOffset stamp)
    {
        var path = Path.Combine(sessionsDir, stamp.ToString("yyyy-MM-ddTHH-mm-ss-fffZ") + "_" + sessionId + ".jsonl");
        var lines = new[]
        {
            new JObject { ["type"] = "session", ["id"] = sessionId, ["cwd"] = workspace }.ToString(Formatting.None),
            new JObject
            {
                ["type"] = "message",
                ["id"] = "u-" + sessionId,
                ["timestamp"] = stamp.ToString("O"),
                ["message"] = new JObject { ["role"] = "user", ["content"] = userText, ["timestamp"] = stamp.ToUnixTimeMilliseconds() },
            }.ToString(Formatting.None),
            new JObject
            {
                ["type"] = "message",
                ["id"] = "a-" + sessionId,
                ["parentId"] = "u-" + sessionId,
                ["timestamp"] = stamp.AddSeconds(1).ToString("O"),
                ["message"] = new JObject { ["role"] = "assistant", ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = assistantText }), ["timestamp"] = stamp.AddSeconds(1).ToUnixTimeMilliseconds() },
            }.ToString(Formatting.None),
        };
        File.WriteAllLines(path, lines, new UTF8Encoding(false));
        return path;
    }

    private static void CheckActivity(JToken entry, DateTimeOffset expected, string label)
    {
        Check(DateTimeOffset.TryParse((string?)entry["activityUtc"], out var actual) && actual == expected,
            $"{label}: expected activity at {expected:O}, got {entry["activityUtc"] ?? "<missing>"}");
    }

    private static void CheckJournalActivity(string root, string data, DateTimeOffset start)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(root, "journal-activity")).FullName;
        var dir = Directory.CreateDirectory(Path.Combine(workspace, ".pomp", "local", "sessions")).FullName;
        var path = Path.Combine(dir, "old.jsonl");
        var store = new RecentSessionStore(data, workspace);
        void Append(object row) => File.AppendAllText(path, JsonConvert.SerializeObject(row) + "\n", new UTF8Encoding(false));
        JToken Entry() => store.List(path, "old")["entries"]!.Single();
        Append(new { type = "session", id = "old", cwd = workspace, timestamp = start });
        Append(new { type = "model_change", timestamp = start.AddDays(1) });
        CheckActivity(Entry(), start, "empty session creation");

        var ask = start.AddMinutes(1);
        Append(new { type = "message", timestamp = ask, message = new { role = "user", content = "question" } });
        CheckActivity(Entry(), ask, "journal envelope timestamp");
        var reply = ask.AddSeconds(2);
        Append(new { type = "message", timestamp = start.AddDays(1), message = new { role = "assistant", content = "answer", timestamp = reply.ToUnixTimeMilliseconds() } });
        Append(new { type = "title_change", timestamp = start.AddDays(2), title = "renamed" });
        Append(new { type = "message", timestamp = start.AddDays(2), message = new { role = "toolResult", content = new string('x', 100000) } });
        Append(new { type = "thinking_level_change", timestamp = start.AddDays(3) });
        Check(store.Remember("old", path, "renamed"), "remember old session");
        CheckActivity(Entry(), reply, "revisit and configuration changes");
        var sent = reply.AddMinutes(1);
        Append(new { type = "custom_message", customType = "pomp-relay", timestamp = start.AddDays(4),
            details = new { kind = "sent", relayId = "r1", text = "request", at = sent, target = new { kind = "main" } } });
        CheckActivity(Entry(), sent, "relay in long session");
        var answer = sent.AddSeconds(1);
        Append(new { type = "message", message = new { role = "custom", customType = "pomp-relay",
            details = new { kind = "result", status = "done", relayId = "r1", text = "done", at = answer, target = new { kind = "main" } } } });
        CheckActivity(Entry(), answer, "relay result");
        var acp = answer.AddMinutes(1);
        Append(new { type = "custom_message", customType = "pomp-relay", timestamp = start.AddDays(5),
            details = new { kind = "acp", relayId = "a1", at = answer, parts = new[] {
                new { role = "user", text = "hi", timestamp = answer.ToUnixTimeMilliseconds() },
                new { role = "assistant", text = "hello", timestamp = acp.ToUnixTimeMilliseconds() },
            } } });
        Append(new { type = "session_info", timestamp = start.AddDays(5), name = "changed" });
        CheckActivity(Entry(), acp, "latest ACP bubble, not journal flush");
        var next = acp.AddMinutes(1);
        Append(new { type = "message", message = new { role = "user", content = new string('y', 85000), timestamp = next.ToUnixTimeMilliseconds() } });
        Append(new { type = "model_change", timestamp = start.AddDays(6) });
        CheckActivity(Entry(), next, "new large message beyond the title scan");
        Append(new { type = "custom_message", customType = "pomp-relay", timestamp = start.AddDays(7),
            details = new { kind = "sent", relayId = "delayed", text = "older request", at = ask, target = new { kind = "main" } } });
        CheckActivity(Entry(), next, "flushing an older relay must not move a long session backwards");
        var legacy = Path.Combine(dir, "2020-01-02T03-04-05-006Z_legacy.jsonl");
        File.WriteAllText(legacy, "{\"type\":\"session\",\"id\":\"legacy\"}\n{\"type\":\"model_change\"}\n");
        CheckActivity(store.List()["entries"]!.Single(e => (string?)e["sessionId"] == "legacy"),
            new DateTimeOffset(2020, 1, 2, 3, 4, 5, 6, TimeSpan.Zero), "legacy creation survives a journal rewrite");
    }

    private static void CheckLateQuestionTitle(string root, string data)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(root, "late-question")).FullName;
        var dir = Directory.CreateDirectory(Path.Combine(workspace, ".pomp", "local", "sessions")).FullName;
        string Title(string id, int before)
        {
            File.WriteAllLines(Path.Combine(dir, id + ".jsonl"), new[]
            {
                JsonConvert.SerializeObject(new { type = "title", v = 1, title = "" }),
                JsonConvert.SerializeObject(new { type = "session", id, cwd = workspace }),
                JsonConvert.SerializeObject(new { type = "custom", customType = "committed-head", data = new string('h', before) }),
                JsonConvert.SerializeObject(new { type = "message", message = new { role = "user", content = new[] { new { type = "text", text = "first question" } } } }),
                JsonConvert.SerializeObject(new { type = "message", message = new { role = "user", content = "second question" } }),
            }, new UTF8Encoding(false));
            return (string)new RecentSessionStore(data, workspace).List()["entries"]!.Single(e => (string?)e["sessionId"] == id)["title"]!;
        }
        Check(Title("small", 100) == "first question", "title inside the first scan");
        Check(Title("large", 98530) == "first question", "title behind a record larger than the first scan");
        Check(Title("beyond", 1100000) == "", "the search for a title must stay bounded");
    }

    private sealed class AcpHistory : IOmpProcessLauncher
    {
        internal DateTimeOffset Updated;
        internal DateTimeOffset? Answer;
        internal DateTimeOffset? LiveAnswer;
        internal DateTimeOffset? LastMessage;

        public IOmpProcess Start(OmpLaunchOptions options)
        {
            AcpUltraChecks.Peer? peer = null;
            peer = new AcpUltraChecks.Peer(request =>
            {
                JObject result;
                switch ((string?)request["method"])
                {
                    case "initialize":
                        result = JObject.Parse("{protocolVersion:1,agentInfo:{version:'1.5.30'},agentCapabilities:{loadSession:true,sessionCapabilities:{list:{}}}}");
                        break;
                    case "session/list":
                        result = JObject.FromObject(new { sessions = new[] { new { sessionId = "saved", cwd = options.WorkingDirectory,
                            updatedAt = Updated, lastMessageAt = LastMessage } } });
                        break;
                    case "session/load":
                        Updated = Updated.AddDays(1);
                        foreach (var kind in new[] { "user_message_chunk", "agent_message_chunk" })
                            peer!.Reply(JObject.FromObject(new { jsonrpc = "2.0", method = "session/update", @params = new { sessionId = "saved",
                                update = new { sessionUpdate = kind, timestamp = kind == "agent_message_chunk" ? Answer?.ToUnixTimeMilliseconds() : null,
                                    content = new { type = "text", text = "saved " + kind } } } }));
                        result = JObject.Parse("{sessionId:'saved',configOptions:[{type:'select',id:'model',currentValue:'alpha',options:[{value:'alpha'}]}," +
                            "{type:'select',id:'mode',currentValue:'default',options:[{value:'default'}]}]}");
                        break;
                    case "session/prompt" when LiveAnswer.HasValue:
                        Answer = LiveAnswer;
                        peer!.Reply(JObject.FromObject(new { jsonrpc = "2.0", method = "session/update", @params = new { sessionId = "saved",
                            update = new { sessionUpdate = "agent_message_chunk", timestamp = Answer.Value.ToUnixTimeMilliseconds(),
                                content = new { type = "text", text = "new answer" } } } }));
                        result = JObject.Parse("{stopReason:'end_turn'}");
                        break;
                    default: throw new InvalidOperationException("Unexpected ACP command: " + request["method"]);
                }
                return new JObject { ["jsonrpc"] = "2.0", ["id"] = request["id"], ["result"] = result };
            });
            return peer;
        }
    }

    private static void CheckAcpActivity(string root, string data, DateTimeOffset start)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(root, "acp-activity")).FullName;
        var env = new OfflineKnowledgeHost(workspace, data);
        var cli = new AcpHistory { Updated = start };
        var options = new PompSessionOptions { UserHome = root, UserTeamsDirectory = Path.Combine(root, "teams"),
            AntigravityCliLocator = () => "offline", AcpLauncher = cli };
        void Reopen(DateTimeOffset expected, string label)
        {
            using var session = env.Session(options);
            session.InitializeConversation(workspace, "acp:saved", null, new ConversationPartnerPayload { Kind = "agent", Id = "developer" }, acp: true);
            var page = new HistoryOpenChecks();
            session.AttachUi(page);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            session.EnsureStartedAsync(timeout.Token).GetAwaiter().GetResult();
            if (cli.LiveAnswer.HasValue)
            {
                var mark = page.MessageCount;
                page.MessageReceived?.Invoke(page, new UiMessage(UiMessageTypes.ChatSend,
                    new { sessionId = "acp:saved", clientMessageId = "new", text = "new question", includeEditorContext = false }));
                var end = page.WaitFor(m => m.Type == UiMessageTypes.ChatTurnEnd && page.MessagesSince(mark).Contains(m), label + " turn end");
                Check((string?)end.Payload?["status"] == "completed", $"{label}: {end.Payload}");
            }
            session.PublishManagedHistoryAsync(workspace, label).GetAwaiter().GetResult();
            var state = page.WaitFor(m => m.Type == UiMessageTypes.SessionHistoryState && (string?)m.Payload?["requestId"] == label, label).Payload!;
            Check((string?)state["error"] == null, $"{label}: {state["error"]}");
            CheckActivity(state["entries"]!.Single(), expected, label);
        }

        Reopen(start, "legacy ACP before load");
        new ConversationTabStore(data, NullPompLogger.Instance).SetAcpTitle(workspace, "acp:saved", "renamed");
        Reopen(start, "legacy ACP repeated load");
        cli.LastMessage = start.AddMinutes(1);
        Reopen(cli.LastMessage.Value, "external ACP message");
        cli.LastMessage = null;
        Reopen(start.AddMinutes(1), "ACP reload without provider message metadata");
        cli.Answer = start.AddDays(2).AddMinutes(1);
        Reopen(cli.Answer.Value, "new ACP answer");
        Reopen(cli.Answer.Value, "ACP repeated load");
        cli.LiveAnswer = start.AddYears(20);
        Reopen(cli.LiveAnswer.Value, "live ACP answer");
        cli.LiveAnswer = null;
        Reopen(cli.Answer.Value, "live ACP answer after reopen");
    }

    internal static void Run(string root)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(root, "ws")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        var teamsDir = Directory.CreateDirectory(Path.Combine(root, "teams")).FullName;
        var sessionsDir = Directory.CreateDirectory(Path.Combine(workspace, ".pomp", "local", "sessions")).FullName;

        // Register team t1; leave t-retired absent from teams/ to cover deleted/retired historical teams.
        var wsTeamsDir = Directory.CreateDirectory(Path.Combine(workspace, ".pomp", "teams")).FullName;
        File.WriteAllText(Path.Combine(wsTeamsDir, "t1.json"),
            new JObject
            {
                ["id"] = "t1",
                ["title"] = "t1",
                ["description"] = "Test team",
                ["members"] = new JArray("developer", "reviewer"),
            }.ToString(Formatting.Indented));

        var devRoleDir = Directory.CreateDirectory(Path.Combine(workspace, ".pomp", "agents")).FullName;
        File.WriteAllText(Path.Combine(devRoleDir, "developer.md"), "---\nname: \"developer\"\ndescription: \"Dev\"\npomp-title: \"Developer\"\nmodel: \"antigravity-acp/claude-sonnet-5-5\"\n---\nDev instructions.\n");

        var t0 = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
        CheckJournalActivity(root, data, t0);
        CheckLateQuestionTitle(root, data);
        CheckAcpActivity(root, data, t0);
        var paths = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["s-pomp-1"] = WriteJournal(sessionsDir, workspace, "s-pomp-1", "pomp first question", "pomp first answer", t0),
            ["s-pomp-2"] = WriteJournal(sessionsDir, workspace, "s-pomp-2", "pomp second question", "pomp second answer", t0.AddMinutes(1)),
            ["s-pomp-slot"] = WriteJournal(sessionsDir, workspace, "s-pomp-slot", "pomp slotted question", "pomp slotted answer", t0.AddMinutes(1).AddSeconds(30)),
            ["s-dev-1"] = WriteJournal(sessionsDir, workspace, "s-dev-1", "dev first question", "dev first answer", t0.AddMinutes(2)),
            ["s-dev-2"] = WriteJournal(sessionsDir, workspace, "s-dev-2", "dev second question", "dev second answer", t0.AddMinutes(3)),
            ["s-t1-1"] = WriteJournal(sessionsDir, workspace, "s-t1-1", "t1 first question", "t1 first answer", t0.AddMinutes(4)),
            ["s-t1-2"] = WriteJournal(sessionsDir, workspace, "s-t1-2", "t1 second question", "t1 second answer", t0.AddMinutes(5)),
            ["s-retired-1"] = WriteJournal(sessionsDir, workspace, "s-retired-1", "retired team question", "retired team answer", t0.AddMinutes(6)),
        };

        var tabStore = new ConversationTabStore(data, NullPompLogger.Instance);
        var pomp = new ConversationPartnerPayload { Kind = "agent", Id = "pomp" };
        var dev = new ConversationPartnerPayload { Kind = "agent", Id = "developer" };
        var t1 = new ConversationPartnerPayload { Kind = "team", Id = "t1" };
        var retired = new ConversationPartnerPayload { Kind = "team", Id = "t-retired" };
        tabStore.Observe(workspace, "s-dev-1", dev);
        tabStore.Observe(workspace, "s-dev-2", dev);
        tabStore.Observe(workspace, "s-dev-1", dev); // s-dev-1 open (cold), s-dev-2 closed
        tabStore.Observe(workspace, "s-pomp-2", pomp);
        tabStore.Observe(workspace, "s-pomp-slot", pomp, slot: Guid.NewGuid().ToString("N"));
        tabStore.Close(workspace, "s-pomp-slot");
        tabStore.Observe(workspace, "s-pomp-1", pomp); // s-pomp-1 open, s-pomp-2 & s-pomp-slot closed
        tabStore.Observe(workspace, "s-t1-1", t1);
        tabStore.Observe(workspace, "s-t1-2", t1);
        tabStore.Close(workspace, "s-t1-2"); // both t1 sessions closed
        tabStore.Observe(workspace, "s-retired-1", retired);
        tabStore.Close(workspace, "s-retired-1");
        tabStore.Select(workspace, "s-pomp-1");

        var recent = new RecentSessionStore(data, workspace);
        foreach (var kv in paths) recent.Remember(kv.Key, kv.Value, "");
        var listedEntries = (recent.List()["entries"] as JArray)!.OfType<JObject>().ToList();
        var handleOf = listedEntries.ToDictionary(e => (string)e["sessionId"]!, e => (string)e["id"]!, StringComparer.Ordinal);

        var env = new OfflineKnowledgeHost(workspace, data);
        var page = new HistoryOpenChecks();
        var options = new PompSessionOptions
        {
            UserHome = root,
            UserTeamsDirectory = teamsDir,
            Resolver = new OmpExecutableResolver(path => path == Path.Combine(root, "omp.exe"), key => key == "PATH" ? root : null),
            AntigravityCliLocator = () => "offline", AcpLauncher = new AcpHistory { Updated = t0.AddMinutes(20) },
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var host = new PompConversationHost(new KnowledgeGuardChecks.Approver(), env, env, NullPompLogger.Instance, () => new CustomToolRegistry(), page, options);
        host.AttachUi(page);
        page.MessageReceived?.Invoke(page, new UiMessage(UiMessageTypes.UiReady));
        host.EnsureStartedAsync(timeout.Token).GetAwaiter().GetResult();
        host.ActiveSession.WaitForConversationAsync(timeout.Token).GetAwaiter().GetResult();
        Thread.Sleep(200);

        void AssertNoDuplicatePartners(string label)
        {
            var saved = tabStore.Read(workspace);
            var open = saved.Conversations.Where(c => c.Open).ToList();
            var partnerKeys = open.Select(c => c.Partner.Kind + ":" + c.Partner.Id).ToList();
            Check(partnerKeys.Count == partnerKeys.Distinct(StringComparer.Ordinal).Count(),
                $"{label}: duplicate open partner tabs [{string.Join(", ", partnerKeys)}]");
        }

        List<UiMessage> SwitchHistory(string label, string targetSessionId, string expectedPartnerKey)
        {
            var mark = page.MessageCount;
            var req = "req-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            page.MessageReceived?.Invoke(page, new UiMessage(UiMessageTypes.SessionHistory, new JObject
            {
                ["action"] = "switch",
                ["requestId"] = req,
                ["root"] = workspace,
                ["id"] = handleOf[targetSessionId],
            }));
            page.WaitFor(m => m.Type == UiMessageTypes.SessionHistoryState && (string?)m.Payload?["requestId"] == req, label);
            Thread.Sleep(250);
            var msgs = page.MessagesSince(mark);

            Check(host.ActiveSession.ConversationId == targetSessionId, $"{label}: active session was {host.ActiveSession.ConversationId}, expected {targetSessionId}");
            var saved = tabStore.Read(workspace);
            Check(saved.Selected == targetSessionId, $"{label}: disk selected was {saved.Selected}, expected {targetSessionId}");
            AssertNoDuplicatePartners(label);

            var newResults = msgs.Where(m => m.Type == UiMessageTypes.SessionNewResult && (string?)m.Payload?["requestId"] == req).ToList();
            Check(newResults.Count == 1 && (string?)newResults[0].Payload?["status"] == "completed",
                $"{label}: expected 1 completed session/newResult, got {newResults.Count}");

            var historyStates = msgs.Where(m => m.Type == UiMessageTypes.SessionHistoryState && (string?)m.Payload?["requestId"] == req).ToList();
            Check(historyStates.Count == 1,
                $"{label}: expected exactly 1 session/historyState for requestId {req}, got {historyStates.Count}");
            var hs = historyStates[0].Payload!;
            Check(string.IsNullOrEmpty((string?)hs["error"]), $"{label}: unexpected history error {(string?)hs["error"]}");
            Check((string?)hs["current"]?["sessionId"] == targetSessionId,
                $"{label}: historyState.current was {(string?)hs["current"]?["sessionId"]}, expected {targetSessionId}");
            var markedCurrent = (hs["entries"] as JArray)?.OfType<JObject>().Where(e => (bool?)e["current"] == true).Select(e => (string?)e["sessionId"]).ToList() ?? new List<string?>();
            Check(markedCurrent.Count == 1 && markedCurrent[0] == targetSessionId,
                $"{label}: expected single entry.current={targetSessionId}, got [{string.Join(",", markedCurrent)}]");

            var lastTabs = msgs.LastOrDefault(m => m.Type == UiMessageTypes.ConversationTabsState);
            Check(lastTabs != null && (string?)lastTabs.Payload?["sessionId"] == targetSessionId,
                $"{label}: last conversation/tabsState.sessionId was {(string?)lastTabs?.Payload?["sessionId"]}, expected {targetSessionId}");
            var tabsList = (lastTabs!.Payload?["tabs"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
            Check(tabsList.Any(t => (string?)t["sessionId"] == targetSessionId && $"{(string?)t["partner"]?["kind"]}:{(string?)t["partner"]?["id"]}" == expectedPartnerKey),
                $"{label}: expected {targetSessionId} ({expectedPartnerKey}) in published tabs");

            var lastInfo = msgs.LastOrDefault(m => m.Type == UiMessageTypes.SessionInfo);
            Check(lastInfo != null && (string?)lastInfo.Payload?["sessionId"] == targetSessionId,
                $"{label}: last session/info.sessionId was {(string?)lastInfo?.Payload?["sessionId"]}, expected {targetSessionId}");

            return msgs;
        }

        List<UiMessage> ActivateTab(string label, string targetSessionId, string expectedPartnerKey)
        {
            var mark = page.MessageCount;
            var req = "req-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            page.MessageReceived?.Invoke(page, new UiMessage(UiMessageTypes.ConversationTab, new JObject
            {
                ["action"] = "activate",
                ["requestId"] = req,
                ["sessionId"] = targetSessionId,
            }));
            page.WaitFor(m => m.Type == UiMessageTypes.SessionNewResult && (string?)m.Payload?["requestId"] == req, label);
            page.WaitFor(m => m.Type == UiMessageTypes.ChatReplayEnd && page.MessagesSince(mark).Contains(m), label + " replayEnd");
            Thread.Sleep(150);
            var msgs = page.MessagesSince(mark);

            Check(host.ActiveSession.ConversationId == targetSessionId, $"{label}: active session was {host.ActiveSession.ConversationId}, expected {targetSessionId}");
            var saved = tabStore.Read(workspace);
            Check(saved.Selected == targetSessionId, $"{label}: disk selected was {saved.Selected}, expected {targetSessionId}");
            AssertNoDuplicatePartners(label);

            var lastTabs = msgs.LastOrDefault(m => m.Type == UiMessageTypes.ConversationTabsState);
            Check(lastTabs != null && (string?)lastTabs.Payload?["sessionId"] == targetSessionId,
                $"{label}: last conversation/tabsState.sessionId was {(string?)lastTabs?.Payload?["sessionId"]}, expected {targetSessionId}");
            var tabsList = (lastTabs!.Payload?["tabs"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
            Check(tabsList.Any(t => (string?)t["sessionId"] == targetSessionId && $"{(string?)t["partner"]?["kind"]}:{(string?)t["partner"]?["id"]}" == expectedPartnerKey),
                $"{label}: expected {targetSessionId} ({expectedPartnerKey}) in published tabs");

            var lastInfo = msgs.LastOrDefault(m => m.Type == UiMessageTypes.SessionInfo);
            Check(lastInfo != null && (string?)lastInfo.Payload?["sessionId"] == targetSessionId,
                $"{label}: last session/info.sessionId was {(string?)lastInfo?.Payload?["sessionId"]}, expected {targetSessionId}");

            return msgs;
        }

        // 1. Switch to s-dev-2 while Developer (s-dev-1) is already open cold.
        var switched = SwitchHistory("cold-open-developer-other-session", "s-dev-2", "agent:developer");
        var history = switched.Last(m => m.Type == UiMessageTypes.SessionHistoryState).Payload!;
        CheckActivity(history["entries"]!.Single(e => (string?)e["sessionId"] == "s-dev-2"), t0.AddMinutes(3).AddSeconds(1), "opened session");
        // 2. Switch to legacy-slotted s-pomp-slot while POMP (s-pomp-1) is already open warm (not current).
        SwitchHistory("warm-open-pomp-slotted-session", "s-pomp-slot", "agent:pomp");
        // 3. Open closed t1 (s-t1-1) when t1 tab is not open yet.
        SwitchHistory("closed-team-t1", "s-t1-1", "team:t1");
        // 4. Activate already-open warm Developer (s-dev-2).
        ActivateTab("warm-activate-developer", "s-dev-2", "agent:developer");
        // 5. Switch to s-dev-1 while Developer is already open and current on s-dev-2 (single session/historyState).
        SwitchHistory("current-open-developer-other-session", "s-dev-1", "agent:developer");
        // 6. Switch to s-t1-2 while t1 is already open warm on s-t1-1 (not current, single session/historyState).
        SwitchHistory("warm-open-team-other-session", "s-t1-2", "team:t1");
        // 7. Open a historical session of a retired/deleted team not in .pomp/teams/, then re-activate it while open warm.
        SwitchHistory("retired-team-open", "s-retired-1", "team:t-retired");
        ActivateTab("switch-away-to-pomp", "s-pomp-slot", "agent:pomp");
        ActivateTab("retired-team-reactivate-while-open", "s-retired-1", "team:t-retired");

        // 8. An Antigravity conversation is in every conversation's list, and opens from and to an omp one.
        List<string> Rows(IEnumerable<UiMessage> sent) => sent.Last(m => m.Type == UiMessageTypes.SessionHistoryState).Payload!["entries"]!
            .Select(e => (string)e["sessionId"]!).OrderBy(id => id, StringComparer.Ordinal).ToList();
        JToken Command(string label, JObject args)
        {
            args["requestId"] = label;
            args["root"] = workspace;
            page.MessageReceived?.Invoke(page, new UiMessage(UiMessageTypes.SessionHistory, args));
            var state = page.WaitFor(m => m.Type == UiMessageTypes.SessionHistoryState && (string?)m.Payload?["requestId"] == label, label).Payload!;
            Check(string.IsNullOrEmpty((string?)state["error"]), $"{label}: {(string?)state["error"]}");
            return state;
        }
        string? TitleIn(JToken state, string id) => (string?)state["entries"]!.Single(e => (string?)e["sessionId"] == id)["title"];
        tabStore.ObserveBackground(workspace, "acp:saved", pomp);
        handleOf["acp:saved"] = "acp:saved";
        var fromOmp = Rows(SwitchHistory("omp-lists-acp", "s-t1-1", "team:t1"));
        Check(fromOmp.Contains("acp:saved") && fromOmp.Contains("s-dev-1"), "an omp conversation left out: " + string.Join(",", fromOmp));
        var opened = SwitchHistory("acp-from-omp", "acp:saved", "agent:pomp");
        Check(Rows(opened).SequenceEqual(fromOmp), "the Antigravity conversation lists others: " + string.Join(",", Rows(opened)));
        Check(TitleIn(opened.Last(m => m.Type == UiMessageTypes.SessionHistoryState).Payload!, "acp:saved") == "saved user_message_chunk", "an unnamed Antigravity conversation must show its first question");
        var renamed = Command("rename-omp-from-acp", new JObject { ["action"] = "rename", ["id"] = handleOf["s-t1-1"], ["sessionId"] = "s-t1-1", ["name"] = "Renamed team chat" });
        Check(renamed["entries"]!.Count() == fromOmp.Count, "renaming changed the list");
        var preview = Command("preview-omp-from-acp", new JObject { ["action"] = "preview", ["id"] = handleOf["s-dev-1"] });
        Check((string?)preview["preview"]?["messages"]?[0]?["text"] == "dev first question", "preview of an omp conversation from an Antigravity one: " + preview["preview"]);
        SwitchHistory("omp-from-acp", "s-pomp-2", "agent:pomp");
        renamed = Command("rename-acp-from-omp", new JObject { ["action"] = "rename", ["id"] = "acp:saved", ["sessionId"] = "acp:saved", ["name"] = "Renamed CLI chat" });
        Check(TitleIn(renamed, "acp:saved") == "Renamed CLI chat", "renaming an Antigravity conversation from an omp one");
        var deleted = Command("delete-acp-from-omp", new JObject { ["action"] = "delete", ["id"] = "acp:saved", ["sessionId"] = "acp:saved" });
        Check(deleted["entries"]!.All(e => (string?)e["sessionId"] != "acp:saved") && host.ActiveSession.ConversationId == "s-pomp-2", "deleting an Antigravity conversation from an omp one");
        Console.WriteLine("PASS: omp and Antigravity conversations share one list; open, rename, preview and delete follow the row's kind.");

        Console.WriteLine("PASS: history open/switch/activate keeps single partner tabs, emits one historyState per switch, and preserves retired open tabs.");
    }
}
