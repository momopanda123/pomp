using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Protocol;
using Pomp.Tools;
using Pomp.Ui;

// AgentRoles.exe --acp-live <agy.exe> [model] [case]. Manual only: it uses the signed-in Antigravity account and takes about 8 minutes.
// Most cases keep a real CLI waiting past its 3 minute tool limit. Run it when agy changes; --acp-modes covers the same paths offline.
internal sealed partial class AcpModeChecks
{
    private const int LongMs = 210_000;
    private static string? only;

    /// <summary>Records what each real CLI says it runs with.</summary>
    private sealed class Recorder : IOmpProcessLauncher
    {
        private readonly SystemOmpProcessLauncher inner = new SystemOmpProcessLauncher();
        private readonly List<MemoryStream> outputs = new List<MemoryStream>();

        public IOmpProcess Start(OmpLaunchOptions options)
        {
            var copy = new MemoryStream();
            lock (outputs) outputs.Add(copy);
            return new Process(inner.Start(options), copy);
        }

        /// <summary>The model and effort each CLI that answered a prompt last reported, one entry per process.</summary>
        internal string[] Selections()
        {
            string[] texts;
            lock (outputs) texts = outputs.Select(copy => { lock (copy) return Encoding.UTF8.GetString(copy.ToArray()); }).ToArray();
            return texts.Select(text => text.Substring(0, text.LastIndexOf('\n') + 1).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(JObject.Parse).ToArray())
                .Where(replies => replies.Any(reply => (string?)reply.SelectToken("params.update.sessionUpdate") == "agent_message_chunk"))
                .Select(replies => replies.Select(reply => reply.SelectToken("result.configOptions") ?? reply.SelectToken("params.update.configOptions")).OfType<JArray>().Last())
                .Select(options => string.Join("/", new[] { "model", "thought_level" }.Select(id => ((string?)options.FirstOrDefault(option => (string?)option["id"] == id)?["currentValue"] ?? "-").ToLowerInvariant())))
                .ToArray();
        }

        private sealed class Process : IOmpProcess
        {
            private readonly IOmpProcess inner;
            internal Process(IOmpProcess inner, MemoryStream copy) { this.inner = inner; StandardOutput = new Tee(inner.StandardOutput, copy); }
            public int Id => inner.Id;
            public Stream StandardInput => inner.StandardInput;
            public Stream StandardOutput { get; }
            public Stream StandardError => inner.StandardError;
            public bool HasExited => inner.HasExited;
            public int? ExitCode => inner.ExitCode;
            public event EventHandler? Exited { add => inner.Exited += value; remove => inner.Exited -= value; }
            public void Kill() => inner.Kill();
            public void Dispose() => inner.Dispose();
        }

        private sealed class Tee : Stream
        {
            private readonly Stream inner;
            private readonly MemoryStream copy;
            internal Tee(Stream inner, MemoryStream copy) { this.inner = inner; this.copy = copy; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                var read = inner.Read(buffer, offset, count);
                lock (copy) copy.Write(buffer, offset, read);
                return read;
            }
            protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }

    private static string Live(string root, string name, string agy, string model, OmpApprovalMode approval, string partner,
        Func<AcpModeChecks, SlowBuild, string> exercise, Recorder? recorder = null)
    {
        if (only != null && only != name) return "SKIP " + name;
        var workspace = Directory.CreateDirectory(Path.Combine(root, name, "work")).FullName;
        var data = Path.Combine(root, name, "data");
        var host = new OfflineKnowledgeHost(workspace, data);
        ChatQuestionPreference.Set(data, partner == "team");
        var roster = new AgentRoster(workspace, root, Path.Combine(root, name, "teams"));
        if (partner == "team")
        {
            foreach (var member in new[] { "first", "second" })
                roster.SaveRole("project", new JObject { ["name"] = member, ["title"] = member, ["description"] = "Runs the build.", ["tools"] = "all",
                    ["instructions"] = "Call the pomp-vs build_solution tool exactly once, wait for its result and report it. Use no other tool except wait_for_call." }, null);
            roster.SaveTeam("project", new JObject { ["id"] = "team", ["title"] = "Builders", ["goal"] = "Report the build result.", ["instructions"] = "Each member runs the build once.",
                ["members"] = new JArray("first", "second"), ["mode"] = "parallel", ["membersOnly"] = false, ["isolation"] = false }, null);
        }
        if (recorder != null)
            roster.SaveRole("project", new JObject { ["name"] = "fitted", ["title"] = "fitted", ["description"] = "Answers.", ["tools"] = "all",
                ["instructions"] = "Answer without tools.", ["model"] = "antigravity-acp/" + model, ["thinkingLevel"] = "max" }, null);
        var page = new AcpModeChecks { patience = TimeSpan.FromMinutes(12) };
        var build = new SlowBuild();
        build.Approval.SetResult(true);
        var registry = new CustomToolRegistry();
        registry.Register(build);
        var options = new PompSessionOptions { UserHome = root, UserTeamsDirectory = Path.Combine(root, name, "teams"),
            AntigravityCliLocator = () => agy, AcpLauncher = recorder ?? (IOmpProcessLauncher)new SystemOmpProcessLauncher() };
        using var session = host.Session(options, registry, new KnowledgeGuardChecks.Approver { ApprovalMode = approval });
        session.InitializeConversation(workspace, null, null, new ConversationPartnerPayload { Kind = partner == "team" ? "team" : "agent", Id = partner }, acp: true);
        session.AttachUi(page);
        session.EnsureStartedAsync(CancellationToken.None).GetAwaiter().GetResult();
        foreach (var command in new[] { new JObject { ["action"] = "setModel", ["provider"] = AcpCatalog.Provider, ["modelId"] = model },
            new JObject { ["action"] = "setThinking", ["level"] = "low" } })
        {
            var id = Guid.NewGuid().ToString("N");
            command["requestId"] = id;
            var from = page.Mark;
            page.MessageReceived?.Invoke(page, new UiMessage(UiMessageTypes.SetupCommand, command));
            var error = page.WaitFor(from, UiMessageTypes.SetupState, m => (string?)m["requestId"] == id, "setup")["error"];
            Check(error == null, name + ": " + error);
        }
        var clock = Stopwatch.StartNew();
        try { return $"PASS {name}: " + exercise(page, build) + $" [{clock.Elapsed.TotalSeconds:F0}s, builds {build.Starts}, tools {page.ToolNames()}]"; }
        catch (Exception ex) { return $"FAILED {name} [{clock.Elapsed.TotalSeconds:F0}s, builds {build.Starts}, cancelled {build.Cancelled}, tools {page.ToolNames()}]: {ex.Message}"; }
    }

    /// <summary>The efforts the chat model offers.</summary>
    private JArray Offered()
    {
        lock (gate) return messages.Where(m => m.Type == UiMessageTypes.SetupState).Select(m => m.Payload?["thinkingLevels"]).OfType<JArray>().Last();
    }

    private string ToolNames()
    {
        lock (gate) return string.Join(",", messages.Where(m => m.Type == UiMessageTypes.ChatToolStart).Select(m => (string?)m.Payload?["toolName"]));
    }

    private string Built(string prompt, SlowBuild build, int builds, Action<int>? working = null)
    {
        var from = Send(prompt);
        working?.Invoke(from);
        Check(SpinWait.SpinUntil(() => build.Starts >= builds, patience), "The build was not started.");
        Thread.Sleep(LongMs);
        build.Build.SetResult(true);
        var reply = Finish(from);
        Check(reply.IndexOf("succeeded", StringComparison.OrdinalIgnoreCase) >= 0 && build.Starts == builds && build.Cancelled == 0, "Unexpected build result: " + reply);
        return reply;
    }

    internal static void RunLive(string root, string agy, string model, string? only)
    {
        AcpModeChecks.only = only;
        var levels = new Recorder();
        const string once = "Call the pomp-vs build_solution tool exactly once and use no other tool, except as its reply asks. Then reply with the exact build result.";
        var cases = new Func<string>[]
        {
            () => Live(root, "persistent-sleep", agy, model, OmpApprovalMode.Yolo, "pomp", (page, _) =>
            {
                page.Mode("persistent");
                var from = page.Send("Call the pomp-vs sleep tool once with duration_ms 210000 and use no other tool, except as its reply asks. Then reply with the exact final result of the wait.");
                var reply = page.Finish(from);
                Check(reply.Contains("Wait completed"), "Unexpected wait result: " + reply);
                return reply;
            }),
            () => Live(root, "chat-build", agy, model, OmpApprovalMode.Yolo, "pomp", (page, build) => page.Built(once, build, 1)),
            () => Live(root, "ultra-worker-build", agy, model, OmpApprovalMode.Yolo, "pomp", (page, build) =>
            {
                page.Mode("ultra");
                return page.Built("Use delegate_task with exactly one task whose text is: \"" + once.Replace("\"", "'") + "\" Collect its report with task_status, then reply with the report.", build, 1);
            }),
            () => Live(root, "ultra-worker-levels", agy, model, OmpApprovalMode.Yolo, "pomp", (page, _) =>
            {
                // A chosen effort of another model, and a role whose effort this model may not have.
                page.Mode("ultra", Workers("[{worker:'model:antigravity-acp/gemini-helium',thinking:'medium'},{worker:'agent:fitted'}]"));
                var reply = page.Ask("Use delegate_task once with exactly two tasks: \"Reply with only the word maple. Use no tools.\" and \"Reply with only the word cedar. Use no tools.\" " +
                    "Collect both reports with task_status, then reply with both words.");
                var selections = string.Join(", ", levels.Selections().OrderBy(s => s, StringComparer.Ordinal));
                var expected = string.Join(", ", new[] { model + "/low", model + "/" + PompSession.FitAcpEffort("max", page.Offered()), "gemini-helium/medium" }.OrderBy(s => s, StringComparer.Ordinal));
                Check(selections == expected, $"Expected the CLIs to run {expected}, got {selections}. Reply: {reply}");
                Check(reply.IndexOf("maple", StringComparison.OrdinalIgnoreCase) >= 0 && reply.IndexOf("cedar", StringComparison.OrdinalIgnoreCase) >= 0, "A report is missing: " + reply);
                return reply + " " + selections;
            }, levels),
            () => Live(root, "team-build", agy, model, OmpApprovalMode.Yolo, "team", (page, build) => page.Built(
                "First call choose_edit_plan with the single plan 'Run the build'. Then run the team and reply with the members' build results.", build, 2, from =>
                {
                    var dialog = page.WaitFor(from, UiMessageTypes.DialogRequest, _ => true, "plan");
                    page.MessageReceived?.Invoke(page, new UiMessage(UiMessageTypes.DialogRespond, new JObject { ["requestId"] = dialog["requestId"], ["value"] = dialog["options"]![0] }));
                })),
            () => Live(root, "slow-approvals", agy, model, OmpApprovalMode.AlwaysAsk, "pomp", (page, build) =>
            {
                // The user is away while POMP's own tool, then the CLI's own command, waits for an answer.
                build.Build.SetResult(true);
                var from = page.Send("Do these two steps in order. 1) Call the pomp-vs build_solution tool exactly once and get its result as its reply asks. " +
                    "2) Run the shell command `echo pomp-live` exactly once. Then reply with the build result and the command's output.");
                for (var i = 0; i < 2; i++)
                {
                    var request = page.WaitFor(from, UiMessageTypes.PermissionRequest, _ => true, "approval " + (i + 1));
                    from = page.Mark;
                    Thread.Sleep(LongMs);
                    page.MessageReceived?.Invoke(page, new UiMessage(UiMessageTypes.PermissionRespond, new JObject { ["requestId"] = request["requestId"], ["decision"] = "allow" }));
                }
                var reply = page.Finish(from);
                Check(reply.Contains("pomp-live") && reply.IndexOf("succeeded", StringComparison.OrdinalIgnoreCase) >= 0 && build.Starts == 1, "Unexpected result: " + reply);
                return reply;
            }),
        };
        bool failed = false, ran = false;
        Task.WaitAll(cases.Select(run => Task.Factory.StartNew(() =>
        {
            string line;
            try { line = run(); } catch (Exception ex) { line = "FAILED: " + ex; }
            if (line.StartsWith("FAILED", StringComparison.Ordinal)) failed = true;
            if (!line.StartsWith("SKIP", StringComparison.Ordinal)) ran = true;
            Console.WriteLine(line.Replace("\n", " "));
        }, TaskCreationOptions.LongRunning)).ToArray());
        Check(ran, "No live ACP check is named " + only + ".");
        Check(!failed, "A live ACP check failed.");
    }
}
