// dotnet run --project tests/AgentRoles -- --host-control. A real PompSession against the RPC surface of omp, which knows none of POMP's
// modes: they, the workers, teams and screen control are the host's. Only the omp processes and the desktop are simulated.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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

internal static class HostControlPlaneChecks
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    public static void Run(string root)
    {
        TeamBusLimits();
        DisabledMcpTool();
        ConcreteAstTargets(root);
        PathlessToolPolicy(root);
        BoundedHostJobs(root);
        var path = Environment.GetEnvironmentVariable("PATH");
        try
        {
            using (var page = new Harness(Path.Combine(root, "main")))
            {
                page.ModesArePublished();
                page.ProviderCatalogSync();
                CatalogOrder(root);
                page.Delegation();
                page.Computer();
            }
            using (var page = new Harness(Path.Combine(root, "worker-notes"), workerNotes: true))
            {
                page.WorkerNotes();
                page.RolesFollowUpdate();
            }
            using (var page = new Harness(Path.Combine(root, "parallel"), "par-team")) page.ParallelTeam();
            using (var page = new Harness(Path.Combine(root, "lead"), "lead-team")) page.LeadTeam();
            using (var page = new Harness(Path.Combine(root, "duo"), "duo-team")) page.DuoTeam();
            using (var page = new Harness(Path.Combine(root, "team-messages"), "par-team")) page.TeamMessagePolicy();
            using (var page = new Harness(Path.Combine(root, "cancelled-message"), "par-team")) page.CancelledTeamMessage();
            using (var page = new Harness(Path.Combine(root, "write-mode"), configure: settings => settings.ApprovalMode = OmpApprovalMode.Write)) page.WorkerWriteMode();
            using (var page = new Harness(Path.Combine(root, "worker-config"))) page.WorkerConfigFromWorkspace();
            using (var page = new Harness(Path.Combine(root, "computer-trust"), configure: settings =>
            {
                settings.ApprovalMode = OmpApprovalMode.Yolo;
                settings.ComputerUse = new ComputerUseOptions(ComputerUsePolicy.PerConversation, browser: false, confirmReads: false);
            })) page.ComputerNeedsTrust();
            StopSafety(root);
            using (var page = new Harness(Path.Combine(root, "worker-mcp"), prepare: engine =>
                { if (!engine.Worker) engine.Tools = new[] { "read", "task", "mcp__docs_search", "mcp__docs_read", "mcp__wiki_read" }.ToDictionary(name => name, _ => true); })) page.WorkerWithoutMcpServer();
            using (var page = new Harness(Path.Combine(root, "pipeline"), "pipe-team")) page.PipelineTeam();
            using (var page = new Harness(Path.Combine(root, "team-limits"), "par-team"))
            {
                page.TeamTokens();
                page.DeniedTeam();
            }
            using (var page = new Harness(Path.Combine(root, "declined"), "par-team")) page.DeclinedTeam();
            using (var page = new Harness(Path.Combine(root, "reviewed"), "iso-team")) page.ReviewedEditsTeam();
            using (var page = new Harness(Path.Combine(root, "policy")))
            {
                page.DeniedDelegation();
                page.LimitedRunDelegation();
            }
            using (var page = new Harness(Path.Combine(root, "limited-team"), "par-team")) page.LimitedRunTeam();
            using (var page = new Harness(Path.Combine(root, "extension-off"))) page.WithoutExtension();
            foreach (var confirmReads in new[] { true, false })
                using (var page = new Harness(Path.Combine(root, "confirm-" + confirmReads), configure: settings =>
                    settings.ComputerUse = new ComputerUseOptions(ComputerUsePolicy.PerConversation, browser: false, confirmReads: confirmReads)))
                    page.ComputerAsksOnce();
            using (var page = new Harness(Path.Combine(root, "computer-options"))) page.ComputerOptionsAtRuntime();
            using (var page = new Harness(Path.Combine(root, "unguarded"), prepare: engine => engine.GuardAvailable = false)) page.MissingWorkerGuard();
            using (var page = new Harness(Path.Combine(root, "screen"), prepare: engine => engine.ExtraCommands = new[] { "pomp-computer-sync" })) page.ScreenControl();
            // omp fits "high" to a model that only goes up to "medium".
            using (var page = new Harness(Path.Combine(root, "fitted"), prepare: engine =>
                { if (engine.Worker && engine.Thinking == "high") engine.Thinking = "medium"; })) page.FittedThinking();
            using (var page = new Harness(Path.Combine(root, "fallback"), prepare: engine =>
                engine.Models = new[] { "openai/main", "openai/gpt-5.6" })) page.ModelFallback();
            using (var page = new Harness(Path.Combine(root, "auto"), prepare: engine => { if (!engine.Worker) engine.Configured = "auto"; })) page.AutoThinking();
            using (var page = new Harness(Path.Combine(root, "tools"), prepare: engine =>
                { if (!engine.Worker) engine.Tools = new Dictionary<string, bool> { ["read"] = true, ["task"] = true, ["write"] = true }; })) page.RestrictedTools();
            foreach (var agent in new[] { "scout", "reader", "narrow" })
                using (var page = new Harness(Path.Combine(root, agent), agent: agent)) page.RestrictedAgent(agent);
            using (var page = new Harness(Path.Combine(root, "capable"), agent: "capable")) page.AgentLosesTask();
            using (var page = new Harness(Path.Combine(root, "timeout"), promptTimeout: TimeSpan.FromSeconds(1))) page.UnacknowledgedRun();
            using (var page = new Harness(Path.Combine(root, "native"), prepare: engine =>
            {
                engine.Model = "openai-codex/gpt-5.4";
                engine.ThinkingLevels = new JArray("low", "high", "persistent");
            })) page.NativePersistent();
            using (var page = new Harness(Path.Combine(root, "persistent")))
            {
                page.Persistent();
                page.PersistentLimits();
                page.OneShot();
                page.LostBeforeSettling();
                page.SwitchAndRestart();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", path);
            OmpProviderCatalog.ResetToDefaults();
        }
    }

    internal static void EngineCapabilities(string root)
    {
        using var page = new Harness(Path.Combine(root, "capabilities"));
        page.CommandUpdates();
        using var partial = new Harness(Path.Combine(root, "partial-tools"), "par-team", prepare: e => e.PartialRegistration = true);
        partial.PartialTools();
    }

    internal static void CatalogOrder(string root)
    {
        using var older = new Harness(Path.Combine(root, "catalog-first"));
        var first = older.CatalogRequest();
        using var newer = new Harness(Path.Combine(root, "catalog-second"));
        newer.SendCatalog(newer.CatalogRequest(), "proof-new");
        older.SendCatalog(first, "proof-old");
        Check(OmpProviderCatalog.IsApiKey("proof-new") && !OmpProviderCatalog.IsApiKey("proof-old"),
            "A delayed answer from an older conversation replaced the newer provider catalog.");
        Console.WriteLine("PASS: two open conversations cannot roll the provider catalog back.");
    }

    internal static void CloseWhileReplying(string root)
    {
        using (var page = new Harness(Path.Combine(root, "worker-tools"))) page.WorkerToolCount();
        using (var page = new Harness(Path.Combine(root, "close-reply"), "par-team")) page.ClosedReply();
    }

    internal static void StopSafety(string root)
    {
        WriteHoldRules(root);
        using (var page = new Harness(Path.Combine(root, "stopped-writes"))) page.StoppedWrites();
        using (var page = new Harness(Path.Combine(root, "pending-stop"))) page.PendingStop();
        using (var page = new Harness(Path.Combine(root, "parked-stop"), stopSettleDelay: TimeSpan.FromMilliseconds(100))) page.ParkedStop();
    }

    private static bool Refused(Action change)
    {
        try { change(); return false; }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return true; }
    }

    private static void WriteHoldRules(string parent)
    {
        var folder = Directory.CreateDirectory(Path.Combine(parent, "write-holds")).FullName;
        string At(string name)
        {
            var file = Path.Combine(folder, name);
            File.WriteAllText(file, name);
            return file;
        }
        var (own, child, background) = (At("own.txt"), At("child.txt"), At("background.txt"));
        var fresh = Path.Combine(folder, "missing", "deeper", "fresh.txt");
        var holds = new EngineWriteHolds();
        var engine = new object();
        Check(holds.TryAdd(engine, "1", "Main", true, new[] { own, fresh }) && holds.TryAdd(engine, "2", "0-Child", true, new[] { child }) &&
            holds.TryAdd(engine, "3", "1-Background", false, new[] { background }), "A call was refused although nothing was stopped.");
        using (holds.Begin(engine))
        {
            Check(new[] { own, child }.All(file => Refused(() => File.WriteAllText(file, "new")) && Refused(() => File.Delete(file)) && Refused(() => File.Move(file, file + ".moved")) &&
                File.ReadAllText(file) == Path.GetFileName(file)), "A file of the stopped reply could be changed, or not be read.");
            Check(Refused(() => Directory.CreateDirectory(Path.GetDirectoryName(fresh)!)), "The folder of a new file could be created.");
            Check(!Refused(() => File.WriteAllText(background, "new")), "A background subagent's file was locked.");
            Check(!holds.TryAdd(engine, "4", "Main", true, new[] { own }) && holds.TryAdd(engine, "5", "1-Background", false, new[] { background }), "Wrong calls were refused during the stop.");
        }
        Check(!Refused(() => File.WriteAllText(own, "new")) && !Refused(() => Directory.CreateDirectory(Path.GetDirectoryName(fresh)!)) && holds.TryAdd(engine, "6", "Main", true, new[] { own }),
            "The stop left something locked or refused.");

        holds.Remove("6");
        holds.Remove("1");
        using (holds.Begin(engine)) Check(!Refused(() => File.WriteAllText(own, "newer")), "A finished call's file was locked.");
        using (holds.Begin(engine, "1-Background"))
            Check(Refused(() => File.WriteAllText(background, "x")) && !Refused(() => File.WriteAllText(child, "x")) && !holds.TryAdd(engine, "7", "1-Background", false, new[] { background }),
                "Stopping one subagent did not hold exactly its files.");
        using (holds.Begin(new object())) Check(!Refused(() => File.WriteAllText(child, "y")), "The stop of an engine that ended locked a file of the current one.");
        // The tool has begun to write: nothing is left to prevent, and the stop goes on.
        using (new FileStream(child, FileMode.Open, FileAccess.Write, FileShare.Read)) holds.Begin(engine).Dispose();
        Check(holds.TryAdd(new object(), "8", "Main", true, new[] { own }), "The first call of a new engine was refused.");
        using (holds.Begin(engine)) Check(!Refused(() => File.WriteAllText(child, "z")), "A call of an engine that ended was kept.");
        Console.WriteLine("PASS: a stop locks exactly the files its calls were about to write, delete or create, and lets go of them afterwards.");
    }

    private static void TeamBusLimits()
    {
        var names = new[] { "a", "b", "c", "d", "e" };
        var bus = new HostTeamBus(names.Length, names.Select(name => (name, "job-" + name)));
        string? Admit(string from, string to) => bus.Admit(from, to, out _, out _);
        Check(Admit("a", "a") != null && Admit("a", "z") != null && Admit("z", "a") != null, "A self-message or a non-member was admitted.");
        Check(bus.Teammates("a").OrderBy(n => n).SequenceEqual(new[] { "b", "c", "d", "e" }), "Wrong teammates.");
        Check(bus.Admit("a", "b", out var from, out var to) == null && from == "job-a" && to == "job-b" && Admit("a", "b") == null &&
            Admit("a", "b") != null && Admit("b", "a") == null, "A pair is limited to two messages in one direction.");
        // Five members allow 30 messages; the pairs alone would allow 40.
        var admitted = 3;
        foreach (var sender in names)
            foreach (var recipient in names)
                while (admitted < 30 && sender != recipient && Admit(sender, recipient) == null) admitted++;
        Check(admitted == 30, "Fewer than six messages per member were admitted: " + admitted);
        Check(Admit("e", "d")?.Contains("limit") == true, "The run's total limit was not applied.");

        bus = new HostTeamBus(names.Length, names.Select(name => (name, "job-" + name)));
        foreach (var recipient in new[] { "b", "c", "d" })
            Check(Admit("a", recipient) == null && Admit("a", recipient) == null, "A member's first six messages were refused.");
        Check(Admit("a", "e") != null && Admit("b", "a") == null, "One member used the messages of the others.");
        bus.Refund("a", "b");
        Check(Admit("a", "c") != null && Admit("a", "b") == null && Admit("a", "b") != null, "An undelivered message was not given back exactly once.");

        bus = new HostTeamBus(2, new[] { ("a", "job-a"), ("b", "job-b") });
        var delivered = new List<string>();
        Task Deliver(string text, CancellationToken token) { token.ThrowIfCancellationRequested(); delivered.Add(text); return Task.CompletedTask; }
        bus.DeliverAsync("b", "early").Wait();
        Check(bus.Join("b", Deliver).SequenceEqual(new[] { "early" }) && delivered.Count == 0, "A message for a member that had not started was lost.");
        bus.DeliverAsync("b", "late").Wait();
        Check(delivered.SequenceEqual(new[] { "late" }), "A message did not reach a working member.");
        var reported = false;
        try { bus.DeliverAsync("b", "stopped", () => reported = true, new CancellationToken(true)).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        Check(!reported && delivered.Count == 1, "A stopped sender's message was delivered.");
        bus.Leave("b");
        var rejected = false;
        try { bus.DeliverAsync("b", "gone").GetAwaiter().GetResult(); }
        catch (InvalidOperationException) { rejected = true; }
        Check(rejected, "The sender received a delivery acknowledgment for a member that already left.");
        Check(delivered.Count == 1 && bus.Admit("a", "b", out _, out _)?.Contains("finished") == true, "A finished member took a message.");
        Console.WriteLine("PASS: team message bus refuses self and outsiders, limits pairs and the run, holds early messages and drops late ones.");
    }

    /// <summary>A native chat switches single MCP tools off by omp's names; an ACP worker calls them through call_mcp_tool.</summary>
    private static void DisabledMcpTool()
    {
        var off = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "mcp__my_docs_search" };
        string? Refusal(string server, string tool) => AcpToolPolicy.All.CheckRoleAndToggles("call_mcp_tool", null,
            new JObject { ["server"] = server, ["tool"] = tool }, readOnlyRun: false, disabledTools: off);
        Check(Refusal("My Docs", "search") != null, "An ACP worker may call an MCP tool that is off in the conversation.");
        Check(Refusal("My Docs", "read") == null && Refusal("wiki", "search") == null, "Switching one MCP tool off took others away.");
        string? Direct(string name, params string[] disabled) => AcpToolPolicy.All.CheckRoleAndToggles(name, null, new JObject { ["name"] = name },
            readOnlyRun: false, disabledTools: new HashSet<string>(disabled, StringComparer.OrdinalIgnoreCase));
        foreach (var name in new[] { "mcp__my_docs__search", "mcp__my_docs_search", "mcp_my_docs_search", "mcp__my-docs__search", "mcp_my-docs_search" })
        {
            foreach (var entry in new[] { "mcp:my-docs", "mcp:My Docs", "mcp:my_docs", "mcp__my_docs_search" })
                Check(Direct(name, entry) != null, name + " runs although " + entry + " is off.");
            foreach (var entry in new[] { "mcp:docs", "mcp:my_docs_two", "mcp__my_docs_read", "mcp__docs_search" })
                Check(Direct(name, entry) == null, entry + " switched " + name + " off.");
        }
        Check(Direct("mcp__my_docs__search", "mcp:my") == null, "A server was switched off with one whose name starts alike.");
        off = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "mcp:my-docs" };
        Check(Refusal("My Docs", "read") != null && Refusal("wiki", "read") == null, "The names of a disabled server were not compared normalized.");
        Console.WriteLine("PASS: a single MCP tool that is off in a native chat is off for its ACP workers.");
    }

    /// <summary>Write mode approves an ast_edit of one file inside the workspace or the work tree, and nothing that only looks like it.</summary>
    private static void ConcreteAstTargets(string parent)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(parent, "ast-targets")).FullName;
        var tree = Directory.CreateDirectory(Path.Combine(workspace, ".pomp", "local", "wt", "job")).FullName;
        var sibling = Directory.CreateDirectory(tree + "-other").FullName;
        var config = Directory.CreateDirectory(Path.Combine(tree, ".pomp")).FullName;
        foreach (var file in new[] { Path.Combine(workspace, "a.cs"), Path.Combine(tree, "a.cs"), Path.Combine(sibling, "a.cs"), Path.Combine(config, "permissions.json") })
            File.WriteAllText(file, "x");
        var user = new KnowledgeGuardChecks.Approver { ApprovalMode = OmpApprovalMode.Write, Answer = PermissionDecision.Deny };
        var gate = new PermissionGate(user, user, workspaceRoot: () => workspace);
        bool Approved(string target, string? worktree) => gate.RequestForSessionAsync(new PermissionRequest
        {
            Source = PermissionSource.OmpApproval, Kind = PermissionKind.FileWrite, ToolName = "ast_edit", Target = target,
        }, CancellationToken.None, computerEnabled: false, worktree: worktree).GetAwaiter().GetResult().IsAllowed;
        foreach (var root in new[] { null, tree, tree + Path.DirectorySeparatorChar })
            Check(Approved("a.cs", root), "An ordinary edit of one file was not approved in " + (root ?? "the workspace"));
        foreach (var target in new[] { "../../../../a.cs", Path.Combine(workspace, "a.cs"), "../job-other/a.cs", Path.Combine(sibling, "a.cs"), ".", ".pomp/permissions.json" })
            Check(!Approved(target, tree), "Approved without asking from a work tree: " + target);
        if (Path.DirectorySeparatorChar == '\\')
        {
            var before = Environment.CurrentDirectory;
            try
            {
                Environment.CurrentDirectory = config;
                Check(!Approved(config.Substring(0, 2) + "permissions.json", tree), "A drive-relative path hid the project policy.");
            }
            finally { Environment.CurrentDirectory = before; }
        }
        Console.WriteLine("PASS: a work tree's ast_edit is approved only for an ordinary file inside it.");
    }

    /// <summary>A deny of every tool in a folder leaves the tools without a path alone; an agent's own team_message is not POMP's.</summary>
    private static void PathlessToolPolicy(string parent)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(parent, "pathless")).FullName;
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(workspace, ".pomp")).FullName, "permissions.json");
        void Rules(params object[] rules) =>
            File.WriteAllText(file, JObject.FromObject(new { version = 1, @default = "deny", rules }).ToString());
        string? Tool(string tool, JObject? args = null) => ProjectExecutionPolicy.CheckTool(workspace, tool, args ?? new JObject());
        string? Acp(string name, string? host = null) => AcpToolPolicy.CheckProjectPolicy(workspace, name, host, new JObject { ["name"] = name });
        var all = new { tool = "*", effect = "allow" };
        var folder = new { tool = "*", effect = "deny", paths = new[] { "secret" } };

        Rules(all, folder);
        Check(Tool("resolve") == null && Tool("team_message") == null, "A folder's deny rule stopped a tool that takes no path.");
        Check(Tool("read", new JObject { ["path"] = "secret/a.txt" }) != null && Tool("read", new JObject { ["path"] = "a.txt" }) == null && Tool("bash") != null,
            "A folder's deny rule changed for other tools.");
        Check(Acp("team_message") != null, "An agent's own tool escaped a folder's deny rule by its name.");
        foreach (var tool in new[] { "resolve", "team_message" })
        {
            Rules(all, new { tool, effect = "deny" });
            Check(Tool(tool) != null, "An explicit deny was ignored for " + tool);
            Rules(all, new { tool, effect = "deny", paths = new[] { "secret" } });
            Check(Tool(tool) != null, "An explicit deny with paths was ignored for " + tool);
            Rules(all, new { tool = "*", effect = "deny" });
            Check(Tool(tool) != null, "A deny of every tool was ignored for " + tool);
        }

        Rules();
        Check(Tool("team_message") == null && Acp("mcp__pomp-vs__team_message", "team_message") == null, "POMP's team_message needs a rule.");
        Check(Tool("resolve") != null && Acp("team_message") != null, "A tool without an allow rule was allowed.");
        Rules(new { tool = "team_message", effect = "allow" });
        Check(Acp("team_message") == null, "An allow rule for an agent's own tool was ignored.");
        // The agent's name for an MCP tool and omp's name for it both work in a rule.
        foreach (var rule in new[] { "mcp__docs__search", "mcp__docs_search" })
        {
            Rules(new { tool = rule, effect = "allow" });
            Check(Acp("mcp__docs__search") == null && Acp("mcp__docs__read") != null, "Wrong allow for " + rule);
            Rules(all, new { tool = rule, effect = "deny" });
            Check(Acp("mcp__docs__search") != null && Acp("mcp__docs__read") == null, "Wrong deny for " + rule);
        }
        Console.WriteLine("PASS: path rules leave pathless tools alone, and only POMP's own team_message needs no rule.");
    }

    /// <summary>The list of the background tasks with more finished workers than it has room for.</summary>
    private static void BoundedHostJobs(string parent)
    {
        const int budget = 448 * 1024;
        var workspace = Directory.CreateDirectory(Path.Combine(parent, "jobs", "work")).FullName;
        var host = new OfflineKnowledgeHost(workspace, Path.Combine(parent, "jobs", "data"));
        using var hub = new UiHub(NullPompLogger.Instance);
        var answers = true;
        using var agents = new BackgroundAgents((_, __) => Task.FromResult(new ResponseFrame
        {
            Success = Volatile.Read(ref answers), Error = "busy", Data = new JObject { ["subagents"] = new JArray(), ["messages"] = new JArray() },
        }), host, hub);
        var stopped = new ConcurrentQueue<string>();
        agents.StopMember = (id, _) => { stopped.Enqueue(id); return Task.CompletedTask; };
        agents.SetSession(workspace, "owner");
        agents.Connect();
        void Refreshed(string state) => Check(SpinWait.SpinUntil(() =>
        {
            agents.RefreshAsync().GetAwaiter().GetResult();
            return (string?)agents.View()["state"] == state;
        }, Patience), "The background list never became " + state + ".");
        Refreshed("live");
        void Job(string id, string status, string? result = null) => agents.SetHostJob("owner", new JObject
            { ["id"] = id, ["agent"] = "alpha", ["status"] = status, ["assignment"] = "work", ["result"] = result });
        Job("first-running", "running");
        for (var i = 0; i < 90; i++) Job("done-" + i, "completed", new string('x', 8000));
        Job("last-running", "running");
        void Listed(string when)
        {
            var jobs = (JArray)agents.View()["jobs"]!;
            var ids = jobs.Select(job => (string)job["id"]!).ToArray();
            Check(ids.Contains("first-running") && ids.Contains("last-running") && ids.Contains("done-89") && !ids.Contains("done-0"),
                when + ": a running worker left the list for a finished one: " + string.Join(", ", ids));
            Check(jobs.Sum(job => Encoding.UTF8.GetByteCount(job.ToString(Newtonsoft.Json.Formatting.None))) <= budget, when + ": the list outgrew its budget.");
        }
        Listed("At once");
        Refreshed("live");
        Listed("After a refresh");
        var kept = (System.Collections.IDictionary)typeof(BackgroundAgents).GetField("hostJobs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(agents)!;
        Check(kept.Count < 60, "Finished workers are kept without a bound: " + kept.Count);

        Volatile.Write(ref answers, false);
        Refreshed("unavailable");
        void Stop(string id) => agents.HandleAsync(new JObject { ["action"] = "stop", ["requestId"] = "stop-" + id, ["id"] = id,
            ["sessionId"] = "owner", ["root"] = workspace }).GetAwaiter().GetResult();
        Stop("last-running");
        Stop("done-89");
        Stop("engine-job");
        Check(stopped.SequenceEqual(new[] { "last-running" }), "Without an engine snapshot, only POMP's own running worker can be stopped: " + string.Join(", ", stopped));
        Console.WriteLine("PASS: the background list stays bounded, never drops a running worker for a finished one, and stops POMP's own without the engine.");
    }

    private sealed class Settings : IPompSettings, IPompModeSettings, IComputerUseSettings
    {
        public PompModePolicy ModePolicy { get; set; } = PompModePolicy.Default;
        public ComputerUseOptions ComputerUse { get; set; } = ComputerUseOptions.Default;
        public OmpApprovalMode ApprovalMode { get; set; } = OmpApprovalMode.AlwaysAsk;
        public IReadOnlyCollection<string> AlwaysAllowedPolicyKeys => Array.Empty<string>();
        public void AddAlwaysAllowed(string key) { }
        public void RemoveAlwaysAllowed(string key) { }
        public event EventHandler? Changed;
        internal void Raise() => Changed?.Invoke(this, EventArgs.Empty);
        public string? OmpExecutablePath => null;
        public string? Model => null;
        public string? ThinkingLevel => null;
        public string? ExtraArguments => null;
        public bool LoadOmpExtensions { get; set; } = true;
        public bool LoadDiscoveredOmpExtensions => false;
        public bool BlockOmpNetworkTools => true;
        public bool VerifyAfterEdits => false;
        public bool IncludeEditorContextByDefault => false;
        public bool ComposerPredictions => false;
        public bool WordCompletion => false;
        public bool ShowTurnBenchmarks => false;
        public bool AutoExpandThinking => false;
        public bool ShowRemainingQuota => false;
    }

    /// <summary>A host that can see and operate the desktop, as Visual Studio is.</summary>
    private sealed class Desktop : IPompHostEnvironment, IDesktopControl
    {
        private readonly OfflineKnowledgeHost host;
        internal int Captures;
        internal readonly List<DesktopInput> Inputs = new List<DesktopInput>();
        internal Desktop(OfflineKnowledgeHost host) => this.host = host;
        public string HostVersion => host.HostVersion;
        public string VsVersion => host.VsVersion;
        public string ExtensionDirectory => host.ExtensionDirectory;
        public string DataDirectory => host.DataDirectory;
        public Task<string> GetWorkspaceRootAsync(CancellationToken token) => host.GetWorkspaceRootAsync(token);
        public void ShowLog() => host.ShowLog();
        public void ShowSettings() => host.ShowSettings();
        public DesktopSnapshot Capture(CancellationToken token)
        {
            Interlocked.Increment(ref Captures);
            return new DesktopSnapshot(new byte[] { 1, 2, 3 }, 100, 50);
        }
        public void Input(DesktopSnapshot screen, DesktopInput input, CancellationToken token) { lock (Inputs) Inputs.Add(input); }
    }

    /// <summary>The answer to <c>omp --version</c>.</summary>
    private sealed class VersionProcess : IOmpProcess
    {
        public int Id => 1;
        public Stream StandardInput { get; } = new MemoryStream();
        public Stream StandardOutput { get; } = new MemoryStream(Encoding.UTF8.GetBytes("omp/19.8.14\n"));
        public Stream StandardError => Stream.Null;
        public bool HasExited => true;
        public int? ExitCode => 0;
        public event EventHandler? Exited { add { } remove { } }
        public void Kill() { }
        public void Dispose() { }
    }

    /// <summary>One omp process in rpc-ui mode: the chat's, or a worker's own.</summary>
    private sealed class Engine
    {
        private readonly object gate = new object();
        private readonly List<JObject> received = new List<JObject>();
        private readonly List<JObject> heldStates = new List<JObject>();
        private readonly Action<Engine> assigned;
        private int calls;
        private bool holdState;
        private volatile string? running;
        internal readonly AcpUltraChecks.Peer Process;
        internal readonly bool Worker;
        internal volatile string Model;
        internal volatile string Thinking;
        /// <summary>The level the host started this process with; <see cref="Thinking"/> is what omp made of it.</summary>
        internal readonly string Requested;
        /// <summary>The selected level ("auto" while <see cref="Thinking"/> is what it resolved to); null leaves it out of the state.</summary>
        internal volatile string? Configured;
        internal string[] ExtraCommands = Array.Empty<string>();
        internal bool GuardAvailable;
        internal bool RefuseSteer;
        /// <summary>Steers are answered only by <see cref="ReleaseSteer"/>.</summary>
        internal volatile bool HoldSteer;
        internal string? EditorSnapshot;
        /// <summary>The config overlay this process was started with.</summary>
        internal string Overlay = "";
        /// <summary>The names of the extensions it was started with.</summary>
        internal string[] Extensions = Array.Empty<string>();
        /// <summary>What get_available_models lists, as "provider/id"; empty for an engine that gives no list.</summary>
        internal string[] Models = Array.Empty<string>();
        /// <summary>The conversation's tools and whether each is on; null for an engine without /pomp-tools.</summary>
        internal Dictionary<string, bool>? Tools;
        internal JArray HostTools = new JArray();
        internal bool PartialRegistration;
        /// <summary>The prompts that went to the model, each with the thinking level in use when it arrived.</summary>
        internal readonly BlockingCollection<(string Text, string Thinking)> Prompts = new BlockingCollection<(string, string)>();
        internal string Assignment = "";
        internal string Conversation = "host-chat";
        internal bool WithholdPromptAck;
        internal bool MissingModeCommand, RefuseNextAbort, DelayAbortResult;
        internal bool Quiet;
        internal void FinishWithoutResult() => running = null;
        /// <summary>What the engine does between receiving the stop and answering it.</summary>
        internal Action? Stopping;
        internal JArray? ThinkingLevels;

        internal Engine(bool worker, string model, string thinking, Action<Engine> assigned)
        {
            Worker = worker;
            Model = model;
            Thinking = Requested = thinking;
            this.assigned = assigned;
            Process = new AcpUltraChecks.Peer(Respond);
            Emit(new JObject { ["type"] = "ready" });
        }

        internal JObject HeldSteer(string text) => WaitFor(c => (string?)c["type"] == "steer" && ((string)c["message"]!).Contains(text), "steer " + text);
        internal void ReleaseSteer(JObject command) => Emit(Response(command, null));
        internal bool Exited => Process.HasExited;
        internal void Emit(JObject frame) { if (!Process.HasExited) Process.Reply(frame); }
        internal JObject[] Received(string type) { lock (gate) return received.Where(c => (string?)c["type"] == type).ToArray(); }
        internal string[] Commands(string prefix) => Received("prompt").Select(c => (string)c["message"]!).Where(m => m.StartsWith(prefix, StringComparison.Ordinal)).ToArray();

        private JObject WaitFor(Func<JObject, bool> match, string label)
        {
            var clock = Stopwatch.StartNew();
            lock (gate)
                while (true)
                {
                    if (received.FirstOrDefault(match) is { } frame) return frame;
                    var left = Patience - clock.Elapsed;
                    if (left <= TimeSpan.Zero || !Monitor.Wait(gate, left)) throw new TimeoutException("No " + label + " from the host.");
                }
        }

        private static JObject Response(JObject command, JToken? data) => new JObject
            { ["type"] = "response", ["id"] = command["id"], ["command"] = command["type"], ["success"] = true, ["data"] = data };

        private static JObject ModelRow(string model) => new JObject { ["provider"] = model.Split('/')[0], ["id"] = model.Split('/')[1] };

        private JObject State()
        {
            var state = new JObject
            {
                ["sessionId"] = Worker ? "worker" : Conversation, ["isSettled"] = running == null, ["isStreaming"] = running != null && !Quiet,
                ["thinkingLevel"] = Thinking, ["messageCount"] = 1, ["model"] = ModelRow(Model),
            };
            if (Configured != null) state["configuredThinkingLevel"] = Configured;
            if (ThinkingLevels != null) state["thinkingLevels"] = ThinkingLevels;
            return state;
        }

        /// <summary>The extension's answer to /pomp-tools: the selection, after a "set" changed it.</summary>
        private void ShowTools(string arguments)
        {
            const string request = " --request ";
            var at = arguments.IndexOf(request, StringComparison.Ordinal);
            if (arguments.StartsWith("set ", StringComparison.Ordinal))
            {
                var on = JArray.Parse(arguments.Substring(4, at - 4)).Select(name => (string)name!).ToArray();
                foreach (var name in Tools!.Keys.ToArray()) Tools[name] = on.Contains(name);
            }
            Notify("pomp-tools-result:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(new JObject
            {
                ["id"] = arguments.Substring(at + request.Length), ["sessionId"] = "host-chat", ["available"] = true,
                ["all"] = new JArray(Tools!.Keys.Select(name => new JObject { ["name"] = name })),
                ["active"] = new JArray(Tools.Where(tool => tool.Value).Select(tool => tool.Key)), ["defaults"] = new JArray(Tools.Keys),
            }.ToString())));
        }

        /// <summary>A busy engine answers get_state later; everything else goes on.</summary>
        internal void HoldState() { lock (gate) holdState = true; }

        internal void ReleaseState()
        {
            JObject[] held;
            lock (gate) { holdState = false; held = heldStates.ToArray(); heldStates.Clear(); }
            foreach (var command in held) Emit(Response(command, State()));
        }

        private JObject? Respond(JObject command)
        {
            var type = (string?)command["type"];
            var assignment = false;
            lock (gate)
            {
                received.Add(command);
                Monitor.PulseAll(gate);
                if (type == "get_state" && holdState) { heldStates.Add(command); return null; }
            }
            JToken? data = null;
            switch (type)
            {
                case "host_tool_result" or "host_tool_update" or "extension_ui_response": return null;
                case "set_host_tools":
                    HostTools = (JArray)command["tools"]!;
                    data = new JObject { ["toolNames"] = new JArray(HostTools.Select(t => t["name"])
                        .Where(name => !PartialRegistration || (string?)name is not ("task_status" or "run_team"))) };
                    break;
                case "get_state": data = State(); break;
                case "steer" when HoldSteer: return null;
                case "steer" when RefuseSteer:
                    var refusal = Response(command, null);
                    refusal["success"] = false;
                    return refusal;
                case "get_available_commands":
                    data = new JObject { ["commands"] = new JArray((Worker ? new[] { "pomp-permissions", "pomp-native-worker" }.Concat(GuardAvailable ? new[] { "pomp-guard" } : Array.Empty<string>())
                        : new[] { "pomp-permissions", "pomp-question-policy", "pomp-mode", "pomp-team", "pomp-team-pipeline", "pomp-provider-meta", "pomp-partner" })
                        .Concat(ExtraCommands).Concat(Tools == null ? Array.Empty<string>() : new[] { "pomp-tools" })
                        .Where(name => !MissingModeCommand || name != "pomp-mode")
                        .Select(name => new JObject { ["name"] = name, ["source"] = "extension" })) };
                    break;
                case "get_available_models" when Models.Length > 0: data = new JObject { ["models"] = new JArray(Models.Select(ModelRow)) }; break;
                case "set_thinking_level":
                    var level = (string)command["level"]!;
                    if (Configured != null) Configured = level;
                    Thinking = level == "auto" ? "low" : level;
                    break;
                case "get_subagents": data = new JObject { ["subagents"] = new JArray() }; break;
                case "get_subagent_messages": data = new JObject { ["messages"] = new JArray() }; break;
                case "prompt":
                    var text = (string)command["message"]!;
                    var model = !text.StartsWith("/", StringComparison.Ordinal) || text.StartsWith("/pomp-team", StringComparison.Ordinal);
                    data = new JObject { ["agentInvoked"] = model };
                    if (text.StartsWith("/pomp-native-worker ", StringComparison.Ordinal))
                    {
                        var settings = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(text.Substring(text.IndexOf(' ') + 1))));
                        Notify("pomp-native-worker:" + (string)settings["id"]!);
                    }
                    if (text.StartsWith("/pomp-tools ", StringComparison.Ordinal)) ShowTools(text.Substring(text.IndexOf(' ') + 1));
                    if (model)
                    {
                        running = (string)command["id"]!;
                        Assignment = text;
                        assignment = true;
                    }
                    break;
                case "abort" or "abort_and_restore_queue" when RefuseNextAbort:
                    RefuseNextAbort = false;
                    var failure = Response(command, null);
                    failure["success"] = false;
                    return failure;
                case "abort" or "abort_and_restore_queue":
                    Stopping?.Invoke();
                    // Like omp: the command is answered, then the stopped prompt reports itself.
                    var restored = type == "abort_and_restore_queue" ? new JObject { ["steering"] = new JArray("pending") } : new JObject();
                    Emit(Response(command, restored));
                    if (!DelayAbortResult) Settle("aborted");
                    return null;
            }
            var response = Response(command, data);
            if (!assignment) return response;
            if (!WithholdPromptAck) Emit(response);
            Prompts.Add(((string)command["message"]!, Thinking));
            if (Worker) assigned(this);
            return null;
        }

        internal void Notify(string message) => Emit(new JObject { ["type"] = "extension_ui_request", ["id"] = Guid.NewGuid().ToString("N"),
            ["method"] = "notify", ["message"] = message, ["notifyType"] = "info" });

        internal void Message(string text, long tokens = 0, string stopReason = "stop", long cached = 0)
        {
            var message = new JObject
            {
                ["role"] = "assistant", ["provider"] = Model.Split('/')[0], ["model"] = Model.Split('/')[1], ["stopReason"] = stopReason,
                ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = text }),
            };
            if (tokens > 0) message["usage"] = new JObject { ["totalTokens"] = tokens };
            if (cached > 0) message["usage"] = new JObject { ["totalTokens"] = tokens + cached, ["input"] = tokens, ["cacheRead"] = cached };
            Emit(new JObject { ["type"] = "message_start", ["message"] = message.DeepClone() });
            Emit(new JObject { ["type"] = "message_update", ["message"] = message.DeepClone(),
                ["assistantMessageEvent"] = new JObject { ["type"] = "text_delta", ["delta"] = text } });
            Emit(new JObject { ["type"] = "message_end", ["message"] = message });
        }

        internal void Settle(string status = "completed")
        {
            var id = running;
            if (id == null) return;
            running = null;
            Emit(new JObject { ["type"] = "agent_end" });
            Emit(new JObject { ["type"] = "prompt_result", ["id"] = id, ["agentInvoked"] = true, ["status"] = status, ["sessionSettled"] = true });
            Emit(new JObject { ["type"] = "session_settled" });
        }

        /// <summary>The prompt has its answer, but the session goes on (background work): <see cref="Settle"/> ends it.</summary>
        internal void Answer(string report)
        {
            Message(report);
            Emit(new JObject { ["type"] = "agent_end" });
            Emit(new JObject { ["type"] = "prompt_result", ["id"] = running, ["agentInvoked"] = true, ["status"] = "completed", ["sessionSettled"] = false });
        }

        /// <summary>A worker's final answer.</summary>
        internal void Complete(string report, long tokens = 0, string stopReason = "stop")
        {
            Message(report, tokens, stopReason);
            Settle();
        }

        internal Task<(bool Error, string Text, JArray Content)> Call(string tool, JObject? arguments = null, string? plan = null)
        {
            var id = "call-" + Interlocked.Increment(ref calls);
            if (plan != null)
                Notify("pomp-worker-plan:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(new JObject
                {
                    ["sessionId"] = "host-chat", ["toolCallId"] = "tc-" + id, ["plan"] = plan,
                }.ToString())));
            Emit(new JObject { ["type"] = "host_tool_call", ["id"] = id, ["toolCallId"] = "tc-" + id, ["toolName"] = tool, ["arguments"] = arguments ?? new JObject() });
            return Task.Run(() =>
            {
                var reply = WaitFor(c => (string?)c["type"] == "host_tool_result" && (string?)c["id"] == id, tool + " result");
                var content = (JArray)reply["result"]!["content"]!;
                return ((bool?)reply["isError"] == true, (string?)content[0]["text"] ?? "", content);
            });
        }

        /// <summary>The choices of a prompt that comes from the approval mode; an Eval prelude and an explicit policy offer only two.</summary>
        internal static readonly string[] ModeChoices = { "Approve", "Always Approve", "Approve Once", "Deny" }, TwoChoices = { "Approve", "Deny" };

        /// <summary>omp's tool approval prompt, and the host's answer to it.</summary>
        internal void AskApproval(string id, string title = "Allow tool: write\nPath: note.txt\nContent:\nx", string[]? choices = null) =>
            Emit(new JObject { ["type"] = "extension_ui_request", ["id"] = id, ["method"] = "select", ["title"] = title, ["options"] = new JArray(choices ?? ModeChoices) });

        /// <summary>What extensions/stop-guard.ts sends before a file tool may start.</summary>
        internal void Hold(string id, string agent, bool reply, params string[] paths) =>
            Emit(new JObject { ["type"] = "extension_ui_request", ["id"] = id, ["method"] = "confirm", ["title"] = "pomp-write-hold", ["message"] = Convert.ToBase64String(
                Encoding.UTF8.GetBytes(new JObject { ["id"] = id, ["agent"] = agent, ["reply"] = reply, ["paths"] = new JArray(paths) }.ToString())) });

        internal bool HoldAnswer(string id) => (bool)ApprovalAnswer(id)["confirmed"]!;

        /// <summary>What the host told this worker's extension before its first prompt.</summary>
        internal JObject WorkerSettings()
        {
            const string prefix = "/pomp-native-worker ";
            return JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(Commands(prefix).Single().Substring(prefix.Length))));
        }

        internal JObject ApprovalAnswer(string id) => WaitFor(c => (string?)c["type"] == "extension_ui_response" && (string?)c["id"] == id, "approval answer");
    }

    private sealed class Harness : IUiChannel, IOmpProcessLauncher, IDisposable
    {
        private readonly object gate = new object();
        private readonly List<UiMessage> messages = new List<UiMessage>();
        private readonly List<Engine> engines = new List<Engine>();
        private readonly BlockingCollection<Engine> workers = new BlockingCollection<Engine>();
        private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly Settings settings = new Settings();
        private readonly Desktop desktop;
        private readonly PompSession session;
        private readonly AgentRoster roster;
        private readonly Action<Engine>? prepare;
        private readonly string workspace, data, home;
        private Engine chat = null!;
        private bool manualAssignmentApproval;
        private string ompPath = "";

        public bool IsReady => true;
        public event EventHandler<UiMessage>? MessageReceived;

        /// <param name="prepare">Changes each omp process before the host reads from it.</param>
        internal Harness(string root, string? team = null, string? agent = null, Action<Engine>? prepare = null, TimeSpan? promptTimeout = null, bool workerNotes = false,
            Action<Settings>? configure = null, TimeSpan? stopSettleDelay = null)
        {
            this.prepare = prepare;
            configure?.Invoke(settings);
            workspace = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
            data = Path.Combine(root, "data");
            home = Directory.CreateDirectory(Path.Combine(root, "home")).FullName;
            var binaries = Directory.CreateDirectory(Path.Combine(root, "bin")).FullName;
            var omp = Path.Combine(binaries, "omp.exe");
            File.WriteAllText(omp, "");
            ompPath = omp;
            var host = new OfflineKnowledgeHost(workspace, data);
            host.OpenDocuments = new[] { new Pomp.Adapters.OpenDocumentInfo { Path = Path.Combine(workspace, "source.cs"), IsDirty = true } };
            ChatQuestionPreference.Set(data, false);
            if (workerNotes) AcpModeChecks.SeedWorkerNotes(data, workspace, home, "host-chat");
            desktop = new Desktop(host);
            NativePipelineIntegration.InstallBundle(host.ExtensionDirectory, omp);
            var options = new PompSessionOptions
            {
                UserHome = home, UserTeamsDirectory = Path.Combine(root, "teams"), AntigravityCliLocator = () => null,
                Resolver = new OmpExecutableResolver(file => file == omp, key => key == "PATH" ? binaries : null),
            };
            if (promptTimeout.HasValue) options.PromptTimeout = promptTimeout.Value;
            if (stopSettleDelay.HasValue) options.StopSettleDelay = stopSettleDelay.Value;
            roster = new AgentRoster(workspace, home, options.UserTeamsDirectory);
            foreach (var name in new[] { "alpha", "beta", "gamma" }) roster.SaveRole("project", Role(name, "all"), null);
            roster.SaveRole("project", Role("reader", "readOnly"), null);
            // As a person writes them: POMP's own form saves neither a tool list by name nor a list of models over several lines.
            foreach (var (name, frontmatter) in new[] { ("narrow", "tools: read, grep"), ("capable", "tools: read, grep, task"), ("stager", "tools: read, write, ast_edit"), ("deep", "thinking-level: high"),
                ("block", "model:\n  - missing/x\n  - openai/gpt-5.6"), ("comma", "model: missing/x, openai/gpt-5.6"), ("flow", "model: [missing/x, openai/gpt-5.6]") })
                File.WriteAllText(Path.Combine(roster.ProjectRolesDirectory!, name + ".md"),
                    "---\nname: " + name + "\ndescription: Check the change.\n" + frontmatter + "\n---\nROLE_" + name + "\n");
            foreach (var (id, mode, members) in new[] { ("par-team", "parallel", new[] { "alpha", "beta" }),
                ("duo-team", "lead", new[] { "alpha", "beta" }), ("lead-team", "lead", new[] { "alpha", "beta", "gamma" }),
                ("pipe-team", "pipeline", new[] { "alpha", "beta" }), ("iso-team", "parallel", new[] { "alpha", "beta" }) })
                roster.SaveTeam("project", new JObject { ["id"] = id, ["title"] = id, ["goal"] = "Check modules", ["instructions"] = "Collect results.",
                    ["members"] = new JArray(members), ["mode"] = mode, ["membersOnly"] = false, ["isolation"] = id == "iso-team" }, null);
            session = new PompSession(settings, desktop, host, new CustomToolRegistry(), NullPompLogger.Instance, this, options);
            session.InitializeConversation(workspace, null, null, team != null ? new ConversationPartnerPayload { Kind = "team", Id = team }
                : agent != null ? new ConversationPartnerPayload { Kind = "agent", Id = agent } : null);
            session.AttachUi(this);
            using var timeout = new CancellationTokenSource(Patience);
            session.EnsureStartedAsync(timeout.Token).GetAwaiter().GetResult();
            session.WaitForConversationAsync(timeout.Token).GetAwaiter().GetResult();
        }

        private static JObject Role(string name, string tools) => new JObject
        {
            ["name"] = name, ["title"] = name, ["description"] = "Check the change.", ["instructions"] = "ROLE_" + name, ["tools"] = tools,
        };

        public void Dispose()
        {
            session.Dispose();
            workers.Dispose();
        }

        public IOmpProcess Start(OmpLaunchOptions launch)
        {
            if (launch.Arguments.Contains("--version")) return new VersionProcess();
            if (launch.Arguments.Contains("unpack"))
            {
                var folder = launch.Arguments[launch.Arguments.IndexOf("--dir") + 1];
                File.WriteAllText(Path.Combine(folder, "explore.md"), "UNPACK_" + new FileInfo(ompPath).Length);
                return new VersionProcess();
            }
            if (!launch.Arguments.Contains("rpc-ui")) throw new InvalidOperationException("Unexpected process: " + string.Join(" ", launch.Arguments));
            var worker = launch.Environment.TryGetValue("POMP_NATIVE_WORKER", out var native) && native == "1";
            string Argument(string name, string otherwise)
            {
                var at = launch.Arguments.IndexOf(name);
                return at < 0 ? otherwise : launch.Arguments[at + 1];
            }
            var engine = new Engine(worker, Argument("--model", "openai/main"), Argument("--thinking", "low"), workers.Add);
            engine.GuardAvailable = launch.Arguments.Any(arg => Path.GetFileName(arg) == "pre-edit.ts");
            engine.Extensions = launch.Arguments.Zip(launch.Arguments.Skip(1), (flag, value) => (flag, value)).Where(pair => pair.flag == "-e").Select(pair => Path.GetFileName(pair.value)).ToArray();
            if (worker) engine.EditorSnapshot = launch.Environment["POMP_WORKER_EDITOR_STATE"];
            if (Argument("--config", "") is { Length: > 0 } overlay) engine.Overlay = File.ReadAllText(overlay);
            prepare?.Invoke(engine);
            lock (gate)
            {
                engines.Add(engine);
                if (!worker) chat = engine;
            }
            return engine.Process;
        }

        public Task PostAsync(UiMessage message, CancellationToken cancellationToken = default)
        {
            lock (gate) { messages.Add(message); Monitor.PulseAll(gate); }
            if (!manualAssignmentApproval && message.Type == UiMessageTypes.PermissionRequest && message.Payload is JObject approval &&
                (string?)approval["toolName"] == "task")
                AnswerAssignment(approval, true);
            return Task.CompletedTask;
        }

        // ---- the page ------------------------------------------------------------------------------------------------

        private int Mark { get { lock (gate) return messages.Count; } }

        private JObject WaitFor(int from, string type, Func<JObject, bool> match, string label)
        {
            var clock = Stopwatch.StartNew();
            lock (gate)
                while (true)
                {
                    for (var i = from; i < messages.Count; i++)
                        if (messages[i].Type == type && messages[i].Payload is JObject payload && match(payload)) return payload;
                    var left = Patience - clock.Elapsed;
                    if (left <= TimeSpan.Zero || !Monitor.Wait(gate, left))
                        throw new TimeoutException(label + ". Last messages:\n" + string.Join("\n", messages.Skip(Math.Max(from, messages.Count - 10))
                            .Select(m => m.Type + " " + m.Payload?.ToString(Newtonsoft.Json.Formatting.None))));
                }
        }

        private JObject[] Payloads(int from, string type)
        {
            lock (gate) return messages.Skip(from).Where(m => m.Type == type && m.Payload != null).Select(m => m.Payload!).ToArray();
        }

        private void Post(string type, JObject payload) => MessageReceived?.Invoke(this, new UiMessage(type, payload));

        private JObject Info { get { lock (gate) return messages.Last(m => m.Type == UiMessageTypes.SessionInfo).Payload!; } }
        private string Session => (string)Info["sessionId"]!;

        private JObject WaitMode(int from, Func<JObject, bool> match, string label) =>
            (JObject)WaitFor(from, UiMessageTypes.SessionInfo, p => p["mode"] is JObject mode && match(mode), label)["mode"]!;

        private bool TryMode(string mode, JObject? fields = null)
        {
            var id = Guid.NewGuid().ToString("N");
            var request = fields ?? new JObject();
            request["requestId"] = id;
            request["mode"] = mode;
            var from = Mark;
            Post(UiMessageTypes.SessionMode, request);
            return (bool?)WaitFor(from, UiMessageTypes.SessionModeResult, m => (string?)m["requestId"] == id, "select " + mode)["ok"] == true;
        }

        private void Mode(string mode, JObject? fields = null) => Check(TryMode(mode, fields), "Could not select " + mode + " " + fields);

        /// <summary>One command of the page that is answered with its request id.</summary>
        private JObject Request(string type, string replyType, JObject fields)
        {
            var id = Guid.NewGuid().ToString("N");
            fields["requestId"] = id;
            var from = Mark;
            Post(type, fields);
            return WaitFor(from, replyType, p => (string?)p["requestId"] == id, "answer to " + fields);
        }

        private void Screen(bool on)
        {
            var reply = Request(UiMessageTypes.ComputerSet, UiMessageTypes.ComputerReply, new JObject { ["desktop"] = on });
            Check((bool?)reply["ok"] == true, "Switching screen control failed: " + reply);
        }

        private JObject ScreenState() => JObject.Parse(File.ReadAllText(Directory.GetFiles(data, ComputerUse.StateFileName, SearchOption.AllDirectories).Single()));

        private void AnswerAssignment(JObject approval, bool allow) =>
            Post(UiMessageTypes.PermissionRespond, new JObject { ["requestId"] = approval["requestId"], ["decision"] = allow ? "allow" : "deny" });

        private JObject AssignmentApproval(int from) =>
            WaitFor(from, UiMessageTypes.PermissionRequest, p => (string?)p["toolName"] == "task", "assignment approval");

        private Task<(bool Error, string Text, JArray Content)> Delegate(params string[] tasks) =>
            chat.Call("delegate_task", new JObject { ["tasks"] = new JArray(tasks) });

        private string[] Delegated(params string[] tasks)
        {
            var started = Delegate(tasks).Result;
            Check(!started.Error, "Delegation failed: " + started.Text);
            return JObject.Parse(started.Text)["taskIds"]!.Select(t => (string)t!).ToArray();
        }

        private (bool Error, string Text, JArray Content) Report(string id) => chat.Call("task_status", new JObject { ["taskId"] = id }).Result;

        /// <summary>The project's policy: default deny, with these rules.</summary>
        private void Policy(params (string Tool, string Effect)[] rules) => Policy(false, rules);

        private void Policy(bool reviewedEdits, params (string Tool, string Effect)[] rules) =>
            File.WriteAllText(Path.Combine(workspace, ".pomp", "permissions.json"), new JObject
            {
                ["version"] = 1, ["default"] = "deny", ["requireReviewedEdits"] = reviewedEdits,
                ["rules"] = new JArray(rules.Select(rule => new JObject { ["tool"] = rule.Tool, ["effect"] = rule.Effect })),
            }.ToString());

        private int Send(string text, JObject? fields = null)
        {
            var from = Mark;
            var payload = fields ?? new JObject();
            payload["sessionId"] = Session;
            payload["clientMessageId"] = Guid.NewGuid().ToString("N");
            payload["text"] = text;
            payload["includeEditorContext"] = false;
            Post(UiMessageTypes.ChatSend, payload);
            return from;
        }

        private (string Text, string Thinking) Prompt()
        {
            if (!chat.Prompts.TryTake(out var prompt, Patience))
                throw new TimeoutException("The message did not reach the engine: " + string.Join("\n", Payloads(0, UiMessageTypes.ChatTurnEnd).Reverse().Take(3)
                    .Concat(Payloads(0, UiMessageTypes.Error)).Select(p => p.ToString(Newtonsoft.Json.Formatting.None))));
            return prompt;
        }

        private JObject End(int from, string status = "completed")
        {
            var end = WaitFor(from, UiMessageTypes.ChatTurnEnd, _ => true, "turn end");
            Check((string?)end["status"] == status, $"Expected {status}: {end}");
            return end;
        }

        private void Finish(int from, string status = "completed")
        {
            chat.Settle();
            End(from, status);
        }

        private Engine Worker()
        {
            Check(workers.TryTake(out var worker, Patience), "No worker received an assignment.");
            return worker!;
        }

        private Engine[] Workers(params string[] roles)
        {
            var found = roles.Select(_ => Worker()).ToArray();
            return roles.Select(role => found.Single(worker => worker.Assignment.Contains("ROLE_" + role))).ToArray();
        }

        private JObject[] ModeCommands() => chat.Commands("/pomp-mode ")
            .Select(command => JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(command.Substring("/pomp-mode ".Length))))).ToArray();

        private JObject LastModeCommand(string mode)
        {
            Check(SpinWait.SpinUntil(() => (string?)ModeCommands().LastOrDefault()?["mode"] == mode, Patience), "The extension was not told about " + mode + ".");
            return ModeCommands().Last();
        }

        private void Thinking(string level) =>
            Check(SpinWait.SpinUntil(() => chat.Thinking == level, Patience), $"Expected thinking {level}, the engine has {chat.Thinking}.");

        // ---- scenarios -----------------------------------------------------------------------------------------------

        internal void PartialTools()
        {
            CatalogRequest();
            var mode = WaitMode(0, m => (bool?)m["persistentAvailable"] == true, "Persistent without delegation");
            Check((bool?)mode["ultraAvailable"] == false, "Ultra was offered without task_status.");
            var from = Send("ask the team", new JObject { ["team"] = "par-team" });
            End(from, "error");
            Check(chat.Prompts.Count == 0, "A team request reached a model that cannot call run_team.");
            Console.WriteLine("PASS: incomplete host tool registration keeps Persistent but not Ultra or an unusable team prompt.");
        }

        internal void CommandUpdates()
        {
            var original = CatalogRequest();
            void Update(JToken commands)
            {
                var mark = Mark;
                chat.Emit(new JObject { ["type"] = OmpFrameTypes.AvailableCommandsUpdate, ["commands"] = commands });
                chat.Notify("after-commands");
                WaitFor(mark, UiMessageTypes.ChatNotice, p => (string?)p["message"] == "after-commands", "command fence");
            }
            bool Offered() => (bool?)Info["mode"]?["ultraAvailable"] == true || (bool?)Info["mode"]?["persistentAvailable"] == true;
            Update(new JArray());
            Check(!Offered(), "An empty command list still offered Persistent or Ultra.");
            Update(new JArray(new JObject { ["name"] = "pomp-mode", ["source"] = "file" }));
            Check(!Offered(), "A same-named file command was mistaken for the mode extension.");
            Update(new JArray(new JObject { ["name"] = "pomp-mode", ["source"] = "extension" }));
            Check(Offered(), "A newly loaded mode extension was ignored.");
            Update(new JValue("invalid"));
            Check(Offered(), "A malformed event removed a known capability.");
            Console.WriteLine("PASS: mode controls follow actual extension commands, including removal, reload and malformed updates.");
            Update(new JArray(new JObject { ["name"] = "pomp-provider-meta", ["source"] = "extension" }));
            Check(SpinWait.SpinUntil(() => chat.Commands("/pomp-provider-meta ").Length == 2, Patience),
                "The reloaded provider extension was not asked for its catalog.");
            SendCatalog(original, "withdrawn-source");
            Check(!OmpProviderCatalog.IsApiKey("withdrawn-source"), "The previous extension replaced the current catalog.");
            var second = chat.Commands("/pomp-provider-meta ")[1].Split(' ')[1];
            Restart();
            Check(CatalogRequest() != second, "The new process reused a catalog request from its predecessor.");
            Console.WriteLine("PASS: extension reload and same-binary reconnect both rediscover the running provider catalog.");
        }

        internal void ModesArePublished()
        {
            var mode = WaitMode(0, m => (bool?)m["persistentAvailable"] == true, "the host's modes");
            Check((string?)mode["mode"] == "normal" && (bool?)mode["persistentAvailable"] == true && (bool?)mode["persistentManaged"] == true &&
                (bool?)mode["ultraAvailable"] == true && (bool?)mode["ultraManaged"] == true, "Host modes are unavailable: " + mode);
            var offered = chat.HostTools.Select(t => (string?)t["name"]).ToArray();
            foreach (var tool in new[] { "delegate_task", "task_status", "task_cancel", "run_team", "computer" })
                Check(offered.Contains(tool), "The chat engine was not offered " + tool + ": " + string.Join(", ", offered));
            // Nothing waits for the version: it reaches the page when the background check answers.
            WaitFor(0, UiMessageTypes.EngineInfo, p => (string?)p["version"] == "19.8.14" && (string?)p["source"] == "installed", "the engine's version");
            Console.WriteLine("PASS: omp gets Persistent and Ultra from the host, and the control tools; its version follows in the background.");
        }

        internal string CatalogRequest()
        {
            Check(SpinWait.SpinUntil(() => chat.Commands("/pomp-provider-meta ").Length == 1, Patience), "The provider catalog was not requested.");
            return chat.Commands("/pomp-provider-meta ")[0].Split(' ')[1];
        }

        internal void SendCatalog(string id, string provider)
        {
            var from = Mark;
            chat.Notify("pomp-provider-meta:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(new JObject
                { ["requestId"] = id, ["apiKeys"] = new JArray { new JArray(provider, "Proof " + provider, "PROOF_HOST_API_KEY") } }.ToString())));
            chat.Notify("after-catalog");
            WaitFor(from, UiMessageTypes.ChatNotice, p => (string?)p["message"] == "after-catalog", "the notice after the catalog");
        }

        internal void ProviderCatalogSync()
        {
            var request = CatalogRequest();
            var from = Mark;
            SendCatalog("someone-else", "proof-stale");
            chat.Notify("pomp-provider-meta:not base64");
            SendCatalog(request, "proof-host");
            var ids = OmpProviderCatalog.ApiKeys.Select(entry => entry.Id).ToArray();
            Check(ids.Contains("proof-host") && !ids.Contains("proof-stale"), "The running omp's catalog was not applied: " + string.Join(", ", ids));
            Check(Payloads(from, UiMessageTypes.ChatNotice).All(p => !((string)p["message"]!).Contains("pomp-provider-meta")), "Catalog data reached the chat.");
            Console.WriteLine("PASS: the runtime provider catalog is consumed, applied once for this request and never shown.");
        }

        internal void Persistent()
        {
            var from = Mark;
            Mode("persistent", new JObject { ["persistentThinking"] = "high", ["maxMinutes"] = 3 });
            Thinking("low");
            var told = LastModeCommand("persistent");
            settings.ModePolicy = new PompModePolicy(maxMinutes: 1);
            Check((string?)told["clock"] == "pomp" && (string?)told["provider"] == "openai" && (string?)told["model"] == "main" && told["deadline"] == null,
                "Wrong /pomp-mode selection: " + told);
            from = Send("work");
            Check(Prompt().Thinking == "high", "The run did not use the locked level.");
            var running = WaitMode(from, m => (string?)m["phase"] == "running", "running");
            Check((long)running["deadline"]! - (long)running["startedAt"]! == 60000, "Wrong displayed duration: " + running);
            var actualRun = typeof(PompSession).GetField("_hostRun", Hidden)!.GetValue(session)!;
            Check((long)actualRun.GetType().GetField("Deadline", Hidden)!.GetValue(actualRun)! == (long)running["deadline"]!,
                "The host timer uses a different deadline from the one on the page.");
            settings.ModePolicy = PompModePolicy.Default;
            Check((long?)ModeCommands().Last()["deadline"] == (long)running["deadline"]!, "The extension did not get the run's deadline.");
            Check(running["sentMode"] == null, "The selected mode was reported as an observed provider request: " + running);
            var resting = Mark;
            chat.Notify("pomp-mode-resting:1");
            WaitMode(resting, m => (string?)m["phase"] == "resting", "resting");
            var awake = Mark;
            chat.Notify("pomp-mode-resting:0");
            WaitMode(awake, m => (string?)m["phase"] == "running", "running again");
            chat.Notify("after-resting");
            WaitFor(resting, UiMessageTypes.ChatNotice, p => (string?)p["message"] == "after-resting", "the notice after resting");
            Check(Payloads(resting, UiMessageTypes.ChatNotice).Length == 1, "Resting was shown in the chat.");
            Finish(from);
            Thinking("low");
            WaitMode(from, m => (string?)m["phase"] == "completed", "completed");

            // A queued message starts right after the run. The level must be locked again although get_state has not answered yet.
            from = Send("first");
            Check(Prompt().Thinking == "high", "The second run did not lock the level.");
            var queued = Mark;
            Send("second");
            WaitFor(queued, UiMessageTypes.ChatQueueState, p => ((JArray)p["items"]!).Count == 1, "queued message");
            chat.HoldState();
            chat.Settle();
            var (text, level) = Prompt();
            chat.ReleaseState();
            Check(text.Contains("second") && level == "high", $"The queued Persistent run started with thinking {level}, not the locked high.");
            var second = WaitFor(queued, UiMessageTypes.ChatTurnStarted, p => (string?)p["text"] == "second", "queued turn");
            chat.Settle();
            WaitFor(queued, UiMessageTypes.ChatTurnEnd, p => (string?)p["promptId"] == (string?)second["promptId"], "queued turn end");
            Thinking("low");
            Mode("normal");
            LastModeCommand("normal");
            Console.WriteLine("PASS: Persistent sends the selection and deadline, locks and restores its thinking level, also for a queued run, and rests silently.");
        }

        internal void NativePersistent()
        {
            void Observed(string model, string? tier)
            {
                var body = new JObject { ["model"] = model, ["provider"] = "openai-codex", ["mode"] = "persistent", ["effort"] = "disabled" };
                if (tier != null) body["tier"] = tier;
                chat.Notify("pomp-mode-sent:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(body.ToString())));
            }
            Check(!TryMode("persistent", new JObject { ["persistentThinking"] = "medium" }), "An unadvertised fixed level was accepted.");
            Mode("persistent", new JObject { ["persistentThinking"] = "auto" });
            var from = Send("native");
            Check(Prompt().Thinking == "persistent", "The advertised native effort was ignored.");
            var running = WaitMode(from, m => (string?)m["phase"] == "running", "native run");
            Check((bool?)running["persistentManaged"] == false && running["sentMode"] == null && running["sentTier"] == null,
                "The host invented request data or used ordinary effort: " + running);
            Observed("other", "priority");
            Observed("gpt-5.4", "flex");
            WaitMode(from, m => (string?)m["sentTier"] == "flex" && (string?)m["sentMode"] == "persistent" &&
                (string?)m["effort"] == "disabled", "observed outgoing request");
            var next = Mark;
            Observed("gpt-5.4", null);
            WaitMode(next, m => (string?)m["sentMode"] == "persistent" && m["sentTier"] == null && m["responseTier"] == null, "omitted tier");
            Check(!Payloads(from, UiMessageTypes.SessionInfo).Any(p => (string?)p["mode"]?["sentTier"] == "priority") &&
                !Payloads(from, UiMessageTypes.ChatNotice).Any(p => ((string?)p["message"])?.StartsWith("pomp-mode-sent:") == true),
                "Foreign or internal request metadata escaped to the page.");
            Finish(from);
            Thinking("low");
            Mode("persistent", new JObject { ["persistentThinking"] = "high" });
            from = Send("ordinary fixed effort");
            Check(Prompt().Thinking == "high", "The dedicated effort displaced the explicit choice.");
            running = WaitMode(from, m => (string?)m["phase"] == "running", "fixed run");
            Check((bool?)running["persistentManaged"] == true && running["sentMode"] == null, "Request evidence crossed runs.");
            Finish(from);
            Thinking("low");
            Console.WriteLine("PASS: native Persistent follows the model's advertised efforts; only observed request metadata is displayed.");
        }

        internal void UnacknowledgedRun()
        {
            settings.ModePolicy = new PompModePolicy(tokenLimit: 100);
            Mode("persistent");
            chat.WithholdPromptAck = true;
            var from = Send("run despite missing acknowledgment");
            Prompt();
            var end = End(from, "error");
            Check((string?)end["error"]?["code"] == "timeout", "Expected acknowledgment timeout: " + end);
            chat.Message("still spending", tokens: 10, cached: 100);
            WaitMode(from, m => (string?)m["phase"] == "limited", "budget enforced after timeout");
            Check(SpinWait.SpinUntil(() => chat.Received("abort").Length == 1, Patience), "Unacknowledged work escaped the limit.");
            Console.WriteLine("PASS: a lost acknowledgment does not release a running request from its limit.");
        }

        internal void PersistentLimits()
        {
            settings.ModePolicy = new PompModePolicy(tokenLimit: 100);
            Mode("persistent");
            var aborts = chat.Received("abort").Length;
            var from = Send("spend");
            Prompt();
            chat.Message("working", tokens: 60);
            var counted = WaitMode(from, m => (long?)m["tokens"] == 60, "first tokens");
            Check((string?)counted["phase"] == "running" && chat.Received("abort").Length == aborts, "Stopped below the limit: " + counted);
            chat.Message("still working", tokens: 10, cached: 40);
            End(from, "aborted");
            Check(chat.Received("abort").Length == aborts + 1, "Reaching the limit must abort once.");
            var limited = WaitMode(from, m => (string?)m["phase"] == "limited", "limited");
            Check((long?)limited["tokens"] == 110 && !TryMode("persistent"), "A limited run must stay stopped: " + limited);
            var refused = Mark;
            Send("more");
            var rejected = WaitFor(refused, UiMessageTypes.ChatTurnEnd, _ => true, "refused message");
            Check((string?)rejected["status"] == "error" && chat.Prompts.Count == 0, "A limited Persistent run accepted a message: " + rejected);
            Mode("normal");
            settings.ModePolicy = PompModePolicy.Default;

            Mode("persistent");
            from = Send("until the deadline");
            Prompt();
            var run = typeof(PompSession).GetField("_hostRun", Hidden)!.GetValue(session)!;
            aborts = chat.Received("abort").Length;
            chat.RefuseNextAbort = true;
            // The production timer, brought forward from a minute at the least.
            run.GetType().GetField("Deadline", Hidden)!.SetValue(run, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 100);
            typeof(PompSession).GetMethod("ArmHostDeadlineLocked", Hidden)!.Invoke(session, new[] { run });
            End(from, "aborted");
            WaitMode(from, m => (string?)m["phase"] == "expired", "expired");
            Check(chat.Received("abort").Length == aborts + 2, "The live expired request escaped a refused abort.");
            Check(!TryMode("persistent"), "An expired run must be turned off first.");
            Mode("normal");
            Console.WriteLine("PASS: Persistent aborts at its token limit and deadline and stays stopped until turned off.");
        }

        internal void OneShot()
        {
            const string rows = "[{worker:'model:openai/second',thinking:'high'}]";
            Mode("ultra", new JObject { ["ultraWorkers"] = JArray.Parse(rows) });
            foreach (var restore in new[] { "ultra", "normal" })
            {
                if (restore == "normal") Mode("normal");
                Mode("persistent", new JObject { ["restoreMode"] = restore });
                var from = Send("once " + restore, new JObject { ["restoreMode"] = restore });
                Prompt();
                Check((string?)ModeCommands().Last()["mode"] == "persistent", "The one-shot run did not tell the extension.");
                Finish(from);
                var restored = WaitMode(from, m => (string?)m["mode"] == restore, "restored " + restore);
                var told = LastModeCommand(restore);
                if (restore == "ultra")
                    Check(JToken.DeepEquals(restored["ultraWorkers"], JArray.Parse(rows)) && JToken.DeepEquals(told["ultraWorkers"], JArray.Parse(rows)),
                        "The Ultra rows were not restored: " + restored + told);
            }
            Console.WriteLine("PASS: a one-shot Persistent restores Ultra or normal after its run.");
        }

        internal void LostBeforeSettling()
        {
            Mode("persistent");
            var from = Send("answered, not settled");
            Prompt();
            object? Run() => typeof(PompSession).GetField("_hostRun", Hidden)!.GetValue(session);
            chat.Answer("done, background work goes on");
            End(from);
            Check(Run() != null, "The run ended before the engine settled.");
            Restart();
            Check(Run() == null, "A run of the lost engine is left: its deadline would stop the next engine's work.");
            Mode("normal");
            Console.WriteLine("PASS: a run that waits for its engine to settle ends with the engine.");
        }

        private void Restart()
        {
            using var timeout = new CancellationTokenSource(Patience);
            session.RestartAsync(timeout.Token).GetAwaiter().GetResult();
            session.WaitForConversationAsync(timeout.Token).GetAwaiter().GetResult();
        }

        internal void WithoutExtension()
        {
            Mode("ultra");
            settings.LoadOmpExtensions = false;
            Restart();
            var controls = new[] { "delegate_task", "task_status", "task_cancel", "run_team", "computer" };
            Check(!chat.HostTools.Any(tool => controls.Contains((string?)tool["name"])), "Control tools that nothing can switch on were registered: " + chat.HostTools);
            Check(!chat.Overlay.Contains("delegate_task"), "A tool POMP does not offer was allowed in the engine: " + chat.Overlay);
            Check(SpinWait.SpinUntil(() => Info["mode"] is JObject, Patience), "No mode was shown.");
            var mode = Info["mode"]!;
            Check((string?)mode["mode"] == "normal" && (bool?)mode["ultraAvailable"] == false && (bool?)mode["persistentAvailable"] == false,
                "Ultra stayed on without the extension: " + mode);
            Check(!TryMode("ultra") && !TryMode("persistent"), "A mode was selected without the extension.");
            foreach (var guard in new[] { "permissions.ts", "role-guard.ts", "stop-guard.ts" })
                Check(chat.Extensions.Contains(guard), "Without the extension the engine runs without " + guard + ": " + string.Join(", ", chat.Extensions));
            var from = Send("plain message");
            Prompt();
            Finish(from);
            Console.WriteLine("PASS: with the extension off, no control tool is registered and no mode stays on.");
        }

        internal void SwitchAndRestart()
        {
            void Switch(string id)
            {
                var from = Mark;
                chat.Conversation = id;
                chat.Emit(new JObject { ["type"] = OmpFrameTypes.SessionInfoUpdate });
                WaitFor(from, UiMessageTypes.SessionInfo, info => (string?)info["sessionId"] == id &&
                    (string?)info["mode"]?["mode"] == "normal", "normal mode on switching to " + id);
            }

            chat.MissingModeCommand = true;
            Check(!TryMode("ultra") && (string?)Info["mode"]?["mode"] == "normal", "Ultra was selected with no mode extension.");
            chat.MissingModeCommand = false;
            Mode("ultra");
            var sent = ModeCommands().Count(m => (string?)m["mode"] == "ultra");
            Switch("other-chat");
            Switch("host-chat");
            Mode("ultra");
            Check(ModeCommands().Count(m => (string?)m["mode"] == "ultra") > sent,
                "The extension forgot Ultra on a switch, but the host reused an acknowledgment for the old conversation.");
            Mode("persistent", new JObject { ["persistentThinking"] = "high" });
            Send("interrupt during a temporary effort");
            Check(Prompt().Thinking == "high", "The interrupted run never applied the temporary level.");
            var previous = chat;
            Restart();
            Check(chat != previous && chat.Thinking == "low" && (string?)Info["thinkingLevel"] == "low",
                "Recovery saved the temporary Persistent effort as the user's choice: " + Info);
            Console.WriteLine("PASS: selecting Ultra after A -> B -> A reaches the extension, and recovery preserves the ordinary level.");
        }

        internal void RolesFollowUpdate()
        {
            string Definition() => ((Task<string>)typeof(PompSession).GetMethod("BuiltinRoleDefinitionAsync", Hidden)!
                .Invoke(session, new object[] { "explore" })!).GetAwaiter().GetResult();
            var before = Definition();
            File.AppendAllText(ompPath, "updated");
            File.SetLastWriteTimeUtc(ompPath, DateTime.UtcNow.AddMinutes(1));
            var after = Definition();
            Check(before == "UNPACK_0" && after == "UNPACK_7", "An in-place omp update kept the old built-in roles: " + before + " / " + after);
            Console.WriteLine("PASS: built-in role definitions follow an omp updated in place.");
        }

        internal void WorkerNotes()
        {
            Mode("ultra");
            var from = Send("notes");
            Prompt();
            Delegated("inspect notes");
            var member = Worker();
            AcpModeChecks.CheckWorkerNotes(member.Assignment);
            member.Complete("notes checked");
            Finish(from);
            Console.WriteLine("PASS: an automatic worker sees only the defaults enabled in its conversation.");
        }

        internal void Delegation()
        {
            settings.ModePolicy = new PompModePolicy(maxUltraWorkers: 2);
            Mode("normal");
            var from = Send("plain");
            Prompt();
            Check(chat.Call("delegate_task", new JObject { ["tasks"] = new JArray("x") }).Result.Error, "Delegation ran outside Ultra.");
            Check(chat.Call("run_team").Result.Error, "run_team ran without a team.");
            Finish(from);

            Mode("ultra", new JObject { ["ultraWorkers"] = JArray.Parse("[{worker:'model:openai/second',thinking:'high'},{}]") });
            Check(((JArray)LastModeCommand("ultra")["ultraWorkers"]!).Count == 2, "The extension did not get the worker rows.");
            from = Send("delegate");
            Prompt();
            var prompt = (string)WaitFor(from, UiMessageTypes.ChatTurnStarted, _ => true, "turn")["promptId"]!;
            JObject Tasks(params string[] tasks) => new JObject { ["tasks"] = new JArray(tasks) };
            manualAssignmentApproval = true;
            var refused = Delegate("not authorized");
            var denied = AssignmentApproval(from);
            Check(workers.Count == 0 && (bool?)denied["canRemember"] != true, "Work started before a one-call decision.");
            AnswerAssignment(denied, false);
            Check(refused.Result.Error && workers.Count == 0, "A denied assignment was launched.");
            var next = Mark;
            var request = chat.Call("delegate_task", Tasks("task zero", "task one", "task two"));
            var approval = AssignmentApproval(next);
            Check(workers.Count == 0 && approval["tasks"]!.Select(t => (string?)t["task"]).SequenceEqual(new[] { "task zero", "task one", "task two" }),
                "The assignment card omitted a task or allowed early execution: " + approval);
            AnswerAssignment(approval, true);
            manualAssignmentApproval = false;
            var started = request.Result;
            Check(!started.Error, "Delegation failed: " + started.Text);
            var ids = JObject.Parse(started.Text)["taskIds"]!.Select(t => (string)t!).ToArray();
            var both = new[] { Worker(), Worker() };
            var zero = both.Single(w => w.Assignment.Contains("task zero"));
            var one = both.Single(w => w.Assignment.Contains("task one"));
            Check(zero.Model == "openai/second" && zero.Thinking == "high" && one.Model == "openai/main" && one.Thinking == "low",
                $"Rows were not applied: {zero.Model}/{zero.Thinking}, {one.Model}/{one.Thinking}");
            Check(zero.HostTools.Count == 0 && one.HostTools.Count == 0, "A delegated worker got host tools: " + zero.HostTools + one.HostTools);
            Check(ids.Length == 3 && workers.Count == 0, "Excess work must be queued, not refused or started.");
            Check(chat.Call("task_status", new JObject { ["taskId"] = "pomp-unknown" }).Result.Error, "An unknown task had a status.");

            chat.Message("waiting", tokens: 10);
            zero.Emit(new JObject { ["type"] = "tool_execution_start", ["toolCallId"] = "w1", ["toolName"] = "read", ["args"] = new JObject { ["path"] = "source.cs" } });
            zero.Emit(new JObject { ["type"] = "tool_execution_end", ["toolCallId"] = "w1", ["toolName"] = "read", ["result"] = "file text" });
            zero.Complete("report zero", tokens: 30);
            var report = chat.Call("task_status", new JObject { ["taskId"] = ids[0] }).Result;
            Check(!report.Error && report.Text == "report zero", "Wrong report: " + report.Text);
            var two = Worker();
            Check(two.Model == zero.Model && two.Assignment.Contains("task two"), "The queued assignment did not keep its row.");
            two.Complete("report two");
            Check(Report(ids[2]).Text == "report two", "The queued report was lost.");
            var cancelled = chat.Call("task_cancel", new JObject { ["taskId"] = ids[1] }).Result;
            Check(cancelled.Error, "A cancelled task reported success: " + cancelled.Text);
            Check(SpinWait.SpinUntil(() => one.Exited && zero.Exited, Patience), "A finished or cancelled worker process was left running.");
            Finish(from);

            JObject[] Updates(int task) => Payloads(from, UiMessageTypes.UltraWorkerUpdate).Where(p => (string?)p["taskId"] == ids[task]).ToArray();
            var first = Updates(0);
            Check(first.All(p => (string?)p["promptId"] == prompt && (string?)p["sessionId"] == "host-chat" && (int?)p["workerIndex"] == 0),
                "A sub-chat frame had the wrong owner.");
            Check(first.Select(p => (string?)p["kind"]).Where(k => k != "status").SequenceEqual(new[] { "start", "toolStart", "toolEnd", "end" }) &&
                (string?)first.Last()["status"] == "completed" && (long?)first.Last()["tokens"] == 30,
                "Wrong sub-chat: " + string.Join("\n", first.Select(p => p.ToString(Newtonsoft.Json.Formatting.None))));
            Check(string.Concat(Payloads(from, UiMessageTypes.UltraWorkerDelta).Where(p => (string?)p["taskId"] == ids[0]).Select(p => (string?)p["delta"])) == "report zero",
                "The worker's text was not streamed.");
            Check((string?)Updates(1).Last()["kind"] == "end" && (string?)Updates(1).Last()["status"] == "cancelled" && (int?)Updates(1).Last()["workerIndex"] == 1,
                "The cancelled worker's sub-chat did not end.");
            WaitMode(from, m => (long?)m["tokens"] == 40, "the run's tokens include its worker's");

            ChatQuestionPreference.Set(data, true);
            from = Send("edit parser and decoder");
            Prompt();
            Check(Delegate("no plan").Result.Error, "The worker was launched before the plan arrived.");
            const string scope = "Only parser.cs, not decoder.cs";
            var selected = chat.Call("delegate_task", new JObject { ["tasks"] = new JArray("review parser"), ["roles"] = new JArray("reader") }, scope).Result;
            Check(!selected.Error, "A plan for this call was refused: " + selected.Text);
            var scoped = Worker();
            Check(scoped.Assignment.Contains(scope) && scoped.Assignment.Contains("ROLE_reader") && scoped.Model == "openai/second",
                "The approved plan, selected role or model pin was lost.");
            scoped.AskApproval("not-an-editor");
            Check(scoped.ApprovalAnswer("not-an-editor")["value"] == null, "A model pin widened the role's tool list.");
            scoped.Complete("scope checked");
            Check(Report((string)JObject.Parse(selected.Text)["taskIds"]![0]!).Text == "scope checked", "The approved worker's result was lost.");
            Check(Delegate("stale plan").Result.Error, "A different call reused a plan notification.");
            Finish(from);
            ChatQuestionPreference.Set(data, false);

            from = Send("delegate then finish early");
            Prompt();
            var last = Delegated("finish independently").Single();
            var finishing = Worker();
            chat.Settle();
            finishing.Complete("final worker result");
            End(from);
            Check(Payloads(from, UiMessageTypes.UltraWorkerUpdate).Any(p => (string?)p["taskId"] == last && (string?)p["status"] == "completed"
                && (string?)p["text"] == "final worker result"), "Ending the parent reply cancelled the outstanding worker.");

            from = Send("delegate then stop");
            Prompt();
            Check(!chat.Call("delegate_task", Tasks("hang")).Result.Error, "Delegation failed.");
            var hanging = Worker();
            Post(UiMessageTypes.ChatStop, new JObject { ["sessionId"] = Session });
            End(from, "aborted");
            Check(SpinWait.SpinUntil(() => hanging.Exited, Patience), "Stop left a worker running.");
            Mode("normal");
            settings.ModePolicy = PompModePolicy.Default;
            Console.WriteLine("PASS: Ultra runs parallel workers within MaxUltraWorkers, streams them, reports, cancels one and stops with the turn.");
        }

        private int TeamSend(bool readOnly = false) => Send("check it", new JObject { ["readOnly"] = readOnly });

        private int TeamTurn(string team, bool readOnly = false)
        {
            var from = TeamSend(readOnly);
            var text = Prompt().Text;
            var command = "/pomp-team " + team + " --new ";
            Check(text.StartsWith(command, StringComparison.Ordinal), "Wrong team command: " + text);
            return from;
        }

        private static string[] Teammates(Engine worker) =>
            worker.HostTools.SingleOrDefault()?.SelectToken("parameters.properties.to.enum")?.Values<string>().Select(v => v!).ToArray() ?? Array.Empty<string>();

        private static JObject To(string to, string message) => new JObject { ["to"] = to, ["message"] = message };

        internal void ParallelTeam()
        {
            var from = TeamTurn("par-team");
            Check(chat.Call("delegate_task", new JObject { ["tasks"] = new JArray("x") }).Result.Error, "A team turn delegated outside its team.");
            manualAssignmentApproval = true;
            var run = chat.Call("run_team");
            var assignment = AssignmentApproval(from);
            Check(workers.Count == 0 && assignment["tasks"]!.Select(t => (string?)t["agent"]).SequenceEqual(new[] { "alpha", "beta" }),
                "The team started before the member assignments were approved.");
            AnswerAssignment(assignment, true);
            manualAssignmentApproval = false;
            var members = Workers("alpha", "beta");
            var (alpha, beta) = (members[0], members[1]);
            foreach (var member in members)
            {
                var documents = JObject.Parse(File.ReadAllText(member.EditorSnapshot!))["openDocuments"]!;
                Check(documents.Any(d => (bool?)d["isDirty"] == true && Path.GetFileName((string)d["path"]!) == "source.cs"),
                    "The guard could not see the editor's unsaved changes.");
            }
            Check(Teammates(alpha).SequenceEqual(new[] { "beta" }) && Teammates(beta).SequenceEqual(new[] { "alpha" }),
                "Members must get team_message only: " + alpha.HostTools + beta.HostTools);
            var captures = desktop.Captures;
            Check(alpha.Call("computer", new JObject { ["action"] = "screenshot" }).Result.Error && desktop.Captures == captures, "A worker saw the screen.");

            alpha.RefuseSteer = true;
            Check(beta.Call("team_message", To("alpha", "not delivered")).Result.Error, "Rejected steer was reported as delivered.");
            var sent = alpha.Call("team_message", To("beta", "look at the lock")).Result;
            Check(!sent.Error, "Message refused: " + sent.Text);
            Check(SpinWait.SpinUntil(() => beta.Received("steer").Any(s => ((string)s["message"]!).Contains("look at the lock")), Patience), "beta never got the message.");
            Check(!alpha.Call("team_message", To("beta", "second")).Result.Error && alpha.Call("team_message", To("beta", "third")).Result.Error,
                "The pair limit was not applied.");
            Check(alpha.Call("team_message", To("alpha", "self")).Result.Error && alpha.Call("team_message", To("gamma", "outsider")).Result.Error,
                "A member messaged itself or an outsider.");

            var approvals = Mark;
            alpha.AskApproval("allowed");
            var asked = WaitFor(approvals, UiMessageTypes.PermissionRequest, p => (string?)p["toolName"] == "write", "member's approval");
            Post(UiMessageTypes.PermissionRespond, new JObject { ["requestId"] = asked["requestId"], ["decision"] = "allow" });
            Check(((string?)alpha.ApprovalAnswer("allowed")["value"])?.StartsWith("Approve", StringComparison.Ordinal) == true, "An allowed write was not approved.");

            var jobs = WaitFor(from, "workspace/backgroundState", p => (string?)p["state"] == "live" &&
                ((JArray)p["jobs"]!).Count(j => (string?)j["team"] == "par-team" && (string?)j["status"] == "running") == 2, "running members");
            var row = ((JArray)jobs["jobs"]!).Single(j => (string?)j["agent"] == "alpha" && (string?)j["team"] == "par-team" && (string?)j["status"] == "running");
            Post("workspace/background", new JObject { ["action"] = "stop", ["requestId"] = "stop-alpha", ["id"] = row["id"], ["sessionId"] = jobs["sessionId"], ["root"] = jobs["root"] });
            Check(SpinWait.SpinUntil(() => alpha.Exited, Patience), "The stopped member kept running.");
            Check(!beta.Exited, "Stopping one member stopped its teammate.");
            beta.Complete("beta report");
            var result = run.Result;
            Check(!result.Error && result.Text.Contains("alpha (failed): ") && result.Text.Contains("beta: beta report"), "Team result: " + result.Text);
            Check(chat.Commands("/pomp-stop").Length == 0, "A host member was stopped through the engine.");
            Check(chat.Call("run_team").Result.Error, "The team ran twice for one request.");
            Finish(from);
            var exchanges = Payloads(from, UiMessageTypes.ChatTeamMessage);
            Check(exchanges.Any(m => (string?)m["fromRole"] == "alpha" && (string?)m["toRole"] == "beta" && (string?)m["text"] == "look at the lock" &&
                (string?)m["from"] == (string?)row["id"]) && exchanges.Count(m => (string?)m["messageKind"] == "result") == 1 &&
                exchanges.Single(m => (string?)m["messageKind"] == "result")["fromRole"]!.Value<string>() == "beta" && exchanges.Length == 3,
                "Team exchanges: " + string.Join("\n", exchanges.Select(m => m.ToString(Newtonsoft.Json.Formatting.None))));
            Check(Directory.GetFiles(workspace, "*.ndjson", SearchOption.AllDirectories).Any(file => File.ReadAllText(file).Contains("look at the lock")),
                "The exchange was not journaled.");

            from = TeamTurn("par-team", readOnly: true);
            run = chat.Call("run_team");
            members = Workers("alpha", "beta");
            Check(members.All(m => PromptDisplay.IsReadOnlyRequest(m.Assignment)), "A read-only team's member was not told: " + members[0].Assignment);
            Check(!members[1].Assignment.Contains("beta report"), "A fresh read-only review inherited the last assignment.");
            approvals = Mark;
            members[0].AskApproval("refused");
            Check(members[0].ApprovalAnswer("refused")["value"] == null && Payloads(approvals, UiMessageTypes.PermissionRequest).Length == 0,
                "A read-only member could write.");
            foreach (var member in members) member.Complete("read-only report");
            Check(!run.Result.Error, "Read-only team: " + run.Result.Text);
            Finish(from);
            WorkersHadNoScreen();
            Console.WriteLine("PASS: a parallel host team bounds its messages, stops one member alone and keeps read-only members read-only.");
        }

        internal void DuoTeam()
        {
            var from = TeamTurn("duo-team");
            var run = chat.Call("run_team");
            var members = Workers("alpha", "beta");
            Check(!members[0].Call("team_message", To("beta", "proposal")).Result.Error, "Proposal refused.");
            Check(!members[1].Call("team_message", To("alpha", "counterpoint")).Result.Error, "Reply refused.");
            members[1].Answer("beta first");
            // Its next call is answered only after the host has read that answer.
            Check(!members[1].Call("team_message", To("alpha", "goodbye")).Result.Error, "The last message of a member was refused.");
            Check(members[0].Call("team_message", To("beta", "too late")).Result.Error && members[1].Received("steer").All(s => !((string)s["message"]!).Contains("too late")),
                "A message to a member that had finished was reported as delivered.");
            members[0].Complete("alpha first");
            members[1].Settle();
            Check(!run.Result.Error, "Discussion failed.");
            Finish(from);
            from = TeamTurn("duo-team");
            run = chat.Call("run_team");
            members = Workers("alpha", "beta");
            var a = members[0].Assignment;
            var b = members[1].Assignment;
            Check(a.Contains("proposal") && a.Contains("counterpoint") && a.Contains("alpha first") && !a.Contains("beta first") &&
                b.Contains("proposal") && b.Contains("counterpoint") && b.Contains("beta first") && !b.Contains("alpha first"),
                "The discussion lost history or exposed a private report: " + a + b);
            foreach (var member in members) member.Complete("second");
            Check(!run.Result.Error, "Follow-up failed.");
            Finish(from);
            Console.WriteLine("PASS: two members exchange proposals and keep their own history on follow-up.");
        }

        internal void LeadTeam()
        {
            var from = TeamTurn("lead-team");
            var run = chat.Call("run_team");
            var members = Workers("alpha", "beta", "gamma");
            Check(Teammates(members[0]).SequenceEqual(new[] { "beta", "gamma" }), "The lead cannot take part in discussion.");
            Check(!members[0].Call("team_message", To("beta", "propose")).Result.Error &&
                !members[1].Call("team_message", To("alpha", "counter")).Result.Error &&
                members[0].Received("steer").Any(s => ((string)s["message"]!).Contains("counter")), "The lead missed the response.");
            members[2].Complete("gamma report");
            members[1].Complete("beta report");
            members[0].Complete("alpha report");
            var result = run.Result;
            Check(!result.Error && new[] { "alpha", "beta", "gamma" }.All(n => result.Text.Contains(n + " report")), "Lead result: " + result.Text);
            Finish(from);
            WorkersHadNoScreen();
            from = TeamTurn("lead-team");
            chat.Settle();
            Check((string?)End(from, "error")["error"]?["code"] == "team_incomplete", "The parent finished without dispatching any member.");
            Console.WriteLine("PASS: the lead exchanges messages with members, and an undispatched team cannot finish successfully.");
        }

        internal void PipelineTeam()
        {
            var from = TeamTurn("pipe-team");
            var run = chat.Call("run_team");
            var stage = Workers("alpha")[0];
            Check(stage.HostTools.Count == 0 && !workers.TryTake(out _, 200), "The second stage did not wait for the first.");
            stage.Complete("alpha report");
            stage = Workers("beta")[0];
            Check(stage.Assignment.Contains("Previous stage report:\nalpha: alpha report"), "The stage did not get the report: " + stage.Assignment);
            stage.Complete("beta report");
            Check(!run.Result.Error, "Pipeline: " + run.Result.Text);
            Finish(from);

            from = TeamTurn("pipe-team");
            run = chat.Call("run_team");
            Workers("alpha")[0].Complete("broken", stopReason: "error");
            var result = run.Result;
            Check(result.Error && result.Text.Contains("alpha (failed)") && workers.Count == 0, "A failed stage did not stop the pipeline: " + result.Text);
            chat.Settle();
            var end = End(from, "error");
            Check((string?)end["error"]?["code"] == "pipeline_incomplete", "Wrong pipeline failure: " + end);
            WorkersHadNoScreen();
            Console.WriteLine("PASS: a pipeline team hands each report to the next stage and stops at a failed one.");
        }

        internal void TeamTokens()
        {
            long Usage() => (long)typeof(PompSession).GetField("_usageTokens", Hidden)!.GetValue(session)!;
            settings.ModePolicy = new PompModePolicy(tokenLimit: 100);
            Mode("persistent");
            var before = Usage();
            var from = TeamTurn("par-team");
            chat.Call("run_team");
            var members = Workers("alpha", "beta");
            void InHistory(string agent, long tokens) => WaitFor(from, UiMessageTypes.AgentsHistoryState, p => p["entries"]!.SelectMany(entry => entry["members"]!)
                .Any(member => (string?)member["agent"] == agent && (long?)member["tokens"] == tokens), agent + "'s " + tokens + " tokens in the run history");

            members[0].Complete("alpha report", tokens: 30);
            var counted = WaitMode(from, m => (long?)m["tokens"] == 30, "a member's tokens in the Persistent run");
            Check((string?)counted["phase"] == "running" && Usage() - before == 30, $"A member's tokens were not counted once in the conversation: {Usage() - before}, {counted}");
            InHistory("alpha", 30);

            // The coordinator has reported nothing: only the members' tokens can reach the budget.
            members[1].Message("still working", tokens: 10, cached: 70);
            End(from, "aborted");
            WaitMode(from, m => (string?)m["phase"] == "limited" && (long?)m["tokens"] == 110, "the budget the members used up");
            Check(SpinWait.SpinUntil(() => members[1].Exited, Patience), "A member went on after the budget was used up.");
            Check(Usage() - before == 40, "The work counter must exclude cache reads: " + (Usage() - before));
            InHistory("beta", 10);
            Mode("normal");
            settings.ModePolicy = PompModePolicy.Default;
            Console.WriteLine("PASS: a team member's tokens count in the conversation, the run history and the Persistent budget.");
        }

        private void DeniedByPolicy(string tool, (bool Error, string Text, JArray Content) result) =>
            Check(result.Error && result.Text.Contains("Denied by a matching .pomp/permissions.json rule") && workers.Count == 0,
                "A project that denies `task` ran " + tool + ": " + result.Text);

        internal void DeniedTeam()
        {
            var from = TeamTurn("par-team");
            Policy(("task", "deny"), ("*", "allow"));
            DeniedByPolicy("run_team", chat.Call("run_team").Result);
            Policy(("*", "allow"));
            // The refusal did not use up the one run of this request.
            var run = chat.Call("run_team");
            foreach (var member in Workers("alpha", "beta")) member.Complete("member report");
            Check(!run.Result.Error, "A project that allows every tool refused its team: " + run.Result.Text);
            Finish(from);
            Console.WriteLine("PASS: a project policy that denies `task` denies run_team.");
        }

        internal void DeclinedTeam()
        {
            void Decline()
            {
                chat.Emit(new JObject { ["type"] = "tool_execution_start", ["toolCallId"] = "plan", ["toolName"] = "choose_edit_plan", ["args"] = new JObject() });
                chat.Emit(new JObject { ["type"] = "tool_execution_end", ["toolCallId"] = "plan", ["toolName"] = "choose_edit_plan", ["result"] = new JObject
                {
                    ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = "The user chose to change nothing." }), ["details"] = new JObject { ["declined"] = true },
                } });
            }
            var from = TeamTurn("par-team");
            var queued = TeamSend();
            WaitFor(queued, UiMessageTypes.ChatQueueState, p => ((JArray)p["items"]!).Count == 1, "queued team message");
            Decline();
            Finish(from);
            Prompt(); // The queue went on by itself.
            var second = WaitFor(queued, UiMessageTypes.ChatTurnStarted, _ => true, "queued team turn");
            Decline();
            chat.Settle();
            var end = WaitFor(queued, UiMessageTypes.ChatTurnEnd, p => (string?)p["promptId"] == (string?)second["promptId"], "queued team turn end");
            Check((string?)end["status"] == "completed", "Choosing to change nothing failed the team's turn: " + end);
            Console.WriteLine("PASS: a team turn whose edit plan the user declined completes and the queue goes on.");
        }

        internal void ReviewedEditsTeam()
        {
            Policy(true, ("*", "allow"));
            // The workspace is no Git repository: a work tree for an isolated member could not even be made.
            var from = TeamTurn("iso-team", readOnly: true);
            var run = chat.Call("run_team");
            foreach (var member in Workers("alpha", "beta"))
            {
                Check(PromptDisplay.IsReadOnlyRequest(member.Assignment), "The member was not told that the request is read-only.");
                var mark = Mark;
                member.AskApproval("write");
                Check(member.ApprovalAnswer("write")["value"] == null && Payloads(mark, UiMessageTypes.PermissionRequest).Length == 0, "A reviewing member could write.");
                member.AskApproval("message", "Allow tool: team_message\nto: teammate", Engine.TwoChoices);
                var asked = WaitFor(mark, UiMessageTypes.PermissionRequest, p => (string?)p["toolName"] == "team_message", "the message's approval");
                Post(UiMessageTypes.PermissionRespond, new JObject { ["requestId"] = asked["requestId"], ["decision"] = "allow" });
                Check((string?)member.ApprovalAnswer("message")["value"] == "Approve", "An approved team message was refused.");
                member.Complete("review report");
            }
            Check(!run.Result.Error, "A read-only team was refused in a workspace that only blocks edits: " + run.Result.Text);
            Finish(from);

            from = TeamSend();
            End(from, "error");
            Check(chat.Prompts.Count == 0 && workers.Count == 0, "A team that may edit started in a workspace that requires reviewed edits.");
            Console.WriteLine("PASS: requireReviewedEdits lets a read-only team report, without a work tree, and refuses one that may edit.");
        }

        /// <summary>In a turn that runs: the limits of an automation run or a remote message, with an approval mode that asks for nothing.</summary>
        private void ReadOnlyRunRefuses(Func<Task<(bool Error, string Text, JArray Content)>> start)
        {
            settings.ApprovalMode = OmpApprovalMode.Yolo;
            session.BeginAutomationRun("readOnly", null);
            var from = Mark;
            var refused = start().Result;
            Check(refused.Error && refused.Text.Contains("read-only") && workers.Count == 0 && Payloads(from, UiMessageTypes.PermissionRequest).Length == 0,
                "A read-only run started workers: " + refused.Text);
            session.BeginAutomationRun("ask", null);
        }

        internal void LimitedRunDelegation()
        {
            Mode("ultra");
            var from = Send("delegate");
            Prompt();
            ReadOnlyRunRefuses(() => Delegate("limited task"));
            var mark = Mark;
            var id = Delegated("asked task").Single();
            AssignmentApproval(mark);
            Worker().Complete("asked report");
            Check(Report(id).Text == "asked report", "An approved assignment did not run.");
            session.BeginAutomationRun("mode", null);
            mark = Mark;
            id = Delegated("unasked task").Single();
            Worker().Complete("unasked report");
            Check(Report(id).Text == "unasked report" && Payloads(mark, UiMessageTypes.PermissionRequest).Length == 0, "The chat's own approval mode was not applied.");
            Finish(from);
            Console.WriteLine("PASS: a read-only run cannot delegate in any approval mode, a run with access \"ask\" always asks.");
        }

        internal void LimitedRunTeam()
        {
            var from = TeamTurn("par-team");
            ReadOnlyRunRefuses(() => chat.Call("run_team"));
            var mark = Mark;
            var run = chat.Call("run_team");
            AssignmentApproval(mark);
            foreach (var member in Workers("alpha", "beta")) member.Complete("member report");
            Check(!run.Result.Error, "An approved team did not run: " + run.Result.Text);
            Finish(from);
            Console.WriteLine("PASS: a read-only run cannot start a team in any approval mode.");
        }

        internal void MissingWorkerGuard()
        {
            Mode("ultra");
            var from = Send("delegate");
            Prompt();
            var id = Delegated("edit the open document").Single();
            Check(Report(id).Error && workers.Count == 0, "A worker without the Visual Studio pre-edit guard received the assignment.");
            Finish(from);
        }

        internal void DeniedDelegation()
        {
            Mode("ultra");
            var from = Send("delegate");
            Prompt();
            Policy(("*", "allow"), ("task", "deny"));
            DeniedByPolicy("delegate_task", Delegate("refused task").Result);
            Policy(("*", "allow"));
            var id = Delegated("allowed task").Single();
            Worker().Complete("allowed report");
            Check(Report(id).Text == "allowed report", "A project that allows every tool refused its worker.");
            Finish(from);
            Console.WriteLine("PASS: a project policy that denies `task` denies delegate_task.");
        }

        internal void FittedThinking()
        {
            Mode("ultra", new JObject { ["ultraWorkers"] = JArray.Parse("[{worker:'agent:alpha',thinking:'high'},{worker:'agent:deep'}," +
                "{worker:'model:openai/second',thinking:'high'},{worker:'model:openai/second',thinking:'medium'}]") });
            var from = Send("delegate");
            Prompt();
            var tasks = new[] { "row for a role", "level of a role", "explicit unsupported", "explicit supported" };
            var ids = Delegated(tasks);
            var working = new[] { Worker(), Worker(), Worker() };
            Check(working.All(w => !w.Assignment.Contains(tasks[2])), "An explicitly chosen level was replaced silently.");
            foreach (var index in new[] { 0, 1, 3 })
            {
                var worker = working.Single(w => w.Assignment.Contains(tasks[index]));
                Check(worker.Requested == (index == 3 ? "medium" : "high") && worker.Thinking == "medium", $"{tasks[index]}: {worker.Requested} became {worker.Thinking}.");
                worker.Complete("report " + index);
                var report = Report(ids[index]);
                Check(!report.Error && report.Text == "report " + index, tasks[index] + " failed: " + report.Text);
            }
            // The user picked this level for this model: another one is not what was asked for.
            var refused = Report(ids[2]);
            Engine strict;
            lock (gate) strict = engines.Single(e => e.Model == "openai/second" && e.Requested == "high");
            Check(refused.Error && strict.Received("prompt").Length == 0, "An explicitly chosen level was replaced silently: " + refused.Text);
            Check(SpinWait.SpinUntil(() => strict.Exited, Patience), "The refused worker was left running.");
            Finish(from);
            Console.WriteLine("PASS: a worker takes the level omp fits to its model, unless the user chose the level for that model.");
        }

        internal void ModelFallback()
        {
            var listed = Request(UiMessageTypes.SetupCommand, UiMessageTypes.SetupState, new JObject { ["action"] = "listModels" });
            Check(listed["error"] == null || listed["error"]!.Type == JTokenType.Null, "The models were not listed: " + listed["error"]);
            var roles = new[] { "block", "comma", "flow" };
            Mode("ultra", new JObject { ["ultraWorkers"] = new JArray(roles.Select(role => new JObject { ["worker"] = "agent:" + role })) });
            var from = Send("delegate");
            Prompt();
            var ids = Delegated("first", "second", "third");
            foreach (var worker in Workers(roles))
            {
                Check(worker.Model == "openai/gpt-5.6", "A fallback list did not skip the model omp does not have: " + worker.Model);
                worker.Complete("fallback report");
            }
            Check(ids.All(id => Report(id).Text == "fallback report"), "A worker of a role with a fallback list failed.");
            Finish(from);
            Console.WriteLine("PASS: a role's model fallback list, as a YAML block, a flow list or comma separated, starts the first model omp has.");
        }

        internal void AutoThinking()
        {
            var mark = 0;
            // A state read while a level is being set can make the host send that level twice.
            void Sent(params string[] expected)
            {
                string[] Levels()
                {
                    var levels = chat.Received("set_thinking_level").Skip(mark).Select(c => (string)c["level"]!).ToArray();
                    return levels.Where((level, i) => i == 0 || level != levels[i - 1]).ToArray();
                }
                Check(SpinWait.SpinUntil(() => Levels().SequenceEqual(expected), Patience),
                    "Expected the levels " + string.Join(", ", expected) + ", omp got " + string.Join(", ", Levels()));
            }
            void Shown(string level) => Check(SpinWait.SpinUntil(() => (string?)Info["thinkingLevel"] == level, Patience), "The page never showed " + level + ".");
            void Choose(string configured, string resolved)
            {
                chat.Configured = configured;
                chat.Thinking = resolved;
                chat.Emit(new JObject { ["type"] = "thinking_level_changed" });
                Shown(resolved);
                mark = chat.Received("set_thinking_level").Length;
            }

            Shown("low");
            Mode("persistent", new JObject { ["persistentThinking"] = "high" });
            var from = Send("fixed level");
            Check(Prompt().Thinking == "high", "The run did not use the fixed level.");
            Sent("high");
            Finish(from);
            // Not "low", which auto had resolved to.
            Sent("high", "auto");
            Mode("normal");
            Shown("low");

            Choose("high", "high");
            Mode("persistent", new JObject { ["persistentThinking"] = "auto" });
            from = Send("adaptive level");
            Prompt();
            Sent("auto");
            Check(chat.Configured == "auto" && (string?)Info["mode"]!["persistentThinking"] == "auto", "The adaptive run did not leave the level to omp: " + chat.Configured);
            Finish(from);
            Sent("auto", "high");
            Mode("normal");
            Shown("high");

            Choose("auto", "low");
            Mode("persistent", new JObject { ["persistentThinking"] = "high" });
            var switched = Mark;
            chat.Model = "openai/other";
            chat.Emit(new JObject { ["type"] = "model_changed" });
            WaitFor(switched, UiMessageTypes.SessionInfo, p => (string?)p["model"]?["id"] == "other" && (string?)p["mode"]?["mode"] == "normal", "normal mode on the new model");
            Sent();
            Shown("low");
            Console.WriteLine("PASS: Persistent restores auto, can use auto itself, and does not apply temporary effort to an idle model.");
        }

        private const string UltraNeeded = "Delegation requires an active Ultra request";

        private void CannotDelegate(string why)
        {
            var from = Send("delegate");
            Prompt();
            var refused = Delegate("refused task").Result;
            Check(refused.Error && refused.Text.Contains(UltraNeeded) && workers.Count == 0, why + ": " + refused.Text);
            Finish(from);
        }

        internal void WorkerWithoutMcpServer()
        {
            WriteUserConfig("disabledExtensions:\n  - skill:mine\n");
            WaitFor(0, UiMessageTypes.ToolsState, p => (bool?)p["available"] == true && ((JArray)p["tools"]!).Count == 5, "the conversation's tools");
            Mode("ultra");
            Engine Started()
            {
                var from = Send("delegate");
                Prompt();
                var id = Delegated("look it up").Single();
                var worker = Worker();
                worker.Complete("report");
                Check(Report(id).Text == "report", "Delegation failed.");
                Finish(from);
                return worker;
            }
            var all = Started();
            Check(all.WorkerSettings()["offServers"] == null && all.Overlay.Contains("disabledExtensions:\n  - 'skill:mine'\n") && !all.Overlay.Contains("mcp:"),
                "A server was switched off although all are on: " + all.Overlay);
            var reply = Request(UiMessageTypes.ToolsCommand, UiMessageTypes.ToolsReply, new JObject { ["action"] = "set", ["active"] = new JArray("read", "task", "mcp__wiki_read") });
            Check((bool?)reply["ok"] == true, "The tool selection was refused: " + reply);
            var worker = Started();
            Check(worker.WorkerSettings()["offServers"]!.Values<string>().SequenceEqual(new[] { "docs" }), "The worker's guard does not know the server that is off: " + worker.WorkerSettings());
            Check(worker.Overlay.Contains("disabledExtensions:\n  - 'skill:mine'\n  - 'mcp:docs'\n"), "The worker's omp connects a server that is off in the conversation: " + worker.Overlay);
            Check(worker.Overlay.Contains("    mcp__docs_search: deny\n") && !worker.Overlay.Contains("mcp:docs: deny"), "Wrong tool policies: " + worker.Overlay);
            Console.WriteLine("PASS: a worker neither connects nor calls an MCP server that is off in its conversation.");
        }

        private void WriteUserConfig(string yaml)
        {
            var folder = Directory.CreateDirectory(Path.Combine(home, ".omp", "agent")).FullName;
            File.WriteAllText(Path.Combine(folder, "config.yml"), yaml);
        }

        internal void TeamMessagePolicy()
        {
            (bool Error, string Text) Message(Action<Engine> look)
            {
                var from = TeamTurn("par-team");
                var run = chat.Call("run_team");
                var members = Workers("alpha", "beta");
                look(members[0]);
                var sent = members[0].Call("team_message", To("beta", "hello")).Result;
                foreach (var member in members) member.Complete("report");
                Check(!run.Result.Error, "The team failed: " + run.Result.Text);
                Finish(from);
                return (sent.Error, sent.Text);
            }
            const string allowed = "    team_message: allow\n";
            Check(!Message(member => Check(member.Overlay.Contains(allowed), "Messages to the team are not allowed by default: " + member.Overlay)).Error, "A message was refused.");
            foreach (var policy in new[] { "deny", "prompt" })
            {
                WriteUserConfig("tools:\n  approval:\n    team_message: " + policy + "\n    bash: deny\n");
                Message(member => Check(!member.Overlay.Contains("team_message"), "The overlay replaced the user's " + policy + ": " + member.Overlay));
            }
            WriteUserConfig("tools:\n  approval:\n    bash: deny\n    team_message: sometimes\n");
            Message(member => Check(member.Overlay.Contains(allowed), "Another tool's policy, or no policy at all, took the default away: " + member.Overlay));

            Policy(("run_team", "allow"));
            var sentTo = Message(_ => { });
            Check(!sentTo.Error, "A project policy without a rule for team_message refused it: " + sentTo.Text);
            Policy(("run_team", "allow"), ("team_message", "allow"), ("team_message", "deny"));
            sentTo = Message(_ => { });
            Check(sentTo.Error && sentTo.Text.Contains("permissions.json"), "The project's deny rule was ignored: " + sentTo.Text);
            Console.WriteLine("PASS: team messages are allowed by default; a deny of the user's omp settings or of the project's policy stays.");
        }

        internal void CancelledTeamMessage()
        {
            var from = TeamTurn("par-team");
            var run = chat.Call("run_team");
            var members = Workers("alpha", "beta");
            var (alpha, beta) = (members[0], members[1]);
            beta.HoldSteer = true;
            alpha.Emit(new JObject { ["type"] = "host_tool_call", ["id"] = "given-up", ["toolCallId"] = "tc", ["toolName"] = "team_message", ["arguments"] = To("beta", "given up") });
            var steer = beta.HeldSteer("given up");
            alpha.Emit(new JObject { ["type"] = "host_tool_cancel", ["id"] = "cancel", ["targetId"] = "given-up" });
            beta.HoldSteer = false;
            // Answered after the host has read the cancellation.
            Check(!alpha.Call("team_message", To("beta", "kept")).Result.Error, "A message after a cancelled one was refused.");
            // A member may send another two: the cancelled one is given back once its delivery has ended.
            Check(SpinWait.SpinUntil(() => !alpha.Call("team_message", To("beta", "kept too")).Result.Error, Patience), "A cancelled message used up the sender's limit.");
            Check(alpha.Call("team_message", To("beta", "too many")).Result.Error, "A cancelled message was given back more than once.");
            beta.ReleaseSteer(steer);
            foreach (var member in members) member.Complete("report");
            Check(!run.Result.Error, "The team failed: " + run.Result.Text);
            Finish(from);
            var texts = Payloads(from, UiMessageTypes.ChatTeamMessage).Select(m => (string?)m["text"]).ToArray();
            Check(texts.Contains("kept") && !texts.Contains("given up"), "A cancelled message was reported as exchanged: " + string.Join(", ", texts));
            Console.WriteLine("PASS: cancelling team_message ends its delivery.");
        }

        internal void WorkerWriteMode()
        {
            Directory.CreateDirectory(Path.Combine(workspace, "src"));
            File.WriteAllText(Path.Combine(workspace, "one.cs"), "x");
            Mode("ultra");
            var from = Send("delegate");
            Prompt();
            var unknown = chat.Call("delegate_task", new JObject { ["tasks"] = new JArray("x"), ["roles"] = new JArray("nobody") }).Result;
            Check(unknown.Error && unknown.Text.Contains("Unknown role 'nobody'"), "An unknown role was not named: " + unknown.Text);
            var id = Delegated("edit files").Single();
            var worker = Worker();
            const string ast = "Allow tool: ast_edit\nPattern: a\nReplacement: b\nPaths: ";
            foreach (var (name, title) in new[] { ("write", "Allow tool: write\nPath: note.txt\nContent:\nx"), ("edit", "Allow tool: edit\nFile: one.cs"), ("ast", ast + "one.cs") })
            {
                var mark = Mark;
                worker.AskApproval(name, title);
                Check((string?)worker.ApprovalAnswer(name)["value"] == "Approve Once" && Payloads(mark, UiMessageTypes.PermissionRequest).Length == 0,
                    "Write mode did not approve a worker's " + name + ".");
            }
            foreach (var (name, title) in new[] { ("reason", "Allow tool: edit\nReason: outside the workspace\nFile: one.cs"), ("folder", ast + "src"),
                ("config", "Allow tool: write\nPath: AGENTS.md\nContent:\nx"), ("command", "Allow tool: bash\nCommand: dir") })
            {
                var mark = Mark;
                worker.AskApproval(name, title);
                var asked = WaitFor(mark, UiMessageTypes.PermissionRequest, _ => true, name + " to reach the user");
                Check((bool?)asked["canRemember"] == false, "A worker's approval could be remembered: " + asked);
                Post(UiMessageTypes.PermissionRespond, new JObject { ["requestId"] = asked["requestId"], ["decision"] = "deny" });
                Check((string?)worker.ApprovalAnswer(name)["value"] == "Deny", name + " ignored the user.");
            }
            worker.Complete("done");
            Check(!Report(id).Error, "The worker failed.");
            Finish(from);
            Console.WriteLine("PASS: Write mode approves a worker's ordinary edits and leaves forced prompts, folders, configuration and commands to the user.");
        }

        /// <summary>An isolated worker's work tree has only what is committed: its limits come from the workspace itself.</summary>
        internal void WorkerConfigFromWorkspace()
        {
            string Overlay(string denied)
            {
                var folder = Path.Combine(data, "config-" + denied);
                string At(string name) => Directory.CreateDirectory(Path.Combine(folder, name)).FullName;
                var (original, copy) = (At("original"), At("copy"));
                Directory.CreateDirectory(Path.Combine(folder, denied, ".omp"));
                File.WriteAllText(Path.Combine(folder, denied, ".omp", "config.yml"), "tools:\n  approval:\n    team_message: deny\n");
                typeof(PompSession).GetMethod("NativeWorkerLaunch", Hidden)!.Invoke(session, new object?[] { ompPath, Path.Combine(folder, "state"), original, copy,
                    "openai/main", null, false, true, Array.Empty<string>(), new Dictionary<string, string>(), false, true });
                return File.ReadAllText(Path.Combine(folder, "state", "config.yml"));
            }
            Check(!Overlay("original").Contains("team_message: allow"), "An isolated worker ignored the workspace's omp settings.");
            Check(Overlay("copy").Contains("team_message: allow"), "An isolated worker took its limits from its copy.");
            Console.WriteLine("PASS: an isolated worker follows the workspace's own omp settings.");
        }

        internal void ComputerNeedsTrust()
        {
            var from = Send("use the screen");
            Prompt();
            Screen(true);
            Check(!chat.Call("computer", new JObject { ["action"] = "screenshot" }).Result.Error, "The granted screen could not be read.");
            Directory.CreateDirectory(Path.Combine(workspace, ".omp"));
            File.WriteAllText(Path.Combine(workspace, ".omp", "config.yml"), "tools: {}\n");
            Check(chat.Call("computer", new JObject { ["action"] = "click", ["x"] = 1, ["y"] = 1 }).Result.Error && desktop.Inputs.Count == 0,
                "Input ran unasked in a workspace that is no longer trusted.");
            Check(chat.Call("computer", new JObject { ["action"] = "screenshot" }).Result.Error && desktop.Captures == 1, "An untrusted workspace read the screen.");
            Check(Payloads(from, UiMessageTypes.PermissionRequest).Length == 0, "This check is about actions that are not confirmed.");
            Finish(from);
            Console.WriteLine("PASS: an unconfirmed desktop action still needs a trusted workspace.");
        }

        // A parked prompt has no stream and no prompt_result. Only get_state can distinguish it from an idle session.
        internal void ParkedStop()
        {
            chat.Quiet = chat.DelayAbortResult = true;
            var from = Send("parked");
            Prompt();
            var file = Path.Combine(workspace, "parked.txt");
            File.WriteAllText(file, "old");
            chat.Hold("parked", "Main", true, file);
            Check(chat.HoldAnswer("parked"), "The parked write was not admitted.");
            var reads = chat.Received("get_state").Length;
            Post(UiMessageTypes.ChatStop, new JObject { ["sessionId"] = Session });
            Check(SpinWait.SpinUntil(() => chat.Received("get_state").Length >= reads + 3 || Payloads(from, UiMessageTypes.ChatTurnEnd).Length != 0, Patience),
                "No state checks after an unreported stop.");
            Check(Payloads(from, UiMessageTypes.ChatTurnEnd).Length == 0 && Refused(() => File.Delete(file)),
                "The host took a quiet stream for settlement and allowed the parked write.");
            chat.FinishWithoutResult();
            End(from, "aborted");
            Check(!Refused(() => File.Delete(file)), "The settled engine never released the parked write.");
            Console.WriteLine("PASS: without a prompt result, a quiet engine must report settlement before the stop releases its files.");
        }

        /// <summary>Closing Visual Studio during a reply: omp must be asked to stop, and keep running until it has recorded what it wrote.</summary>
        internal void ClosedReply()
        {
            var from = TeamTurn("par-team");
            WaitFor(from, UiMessageTypes.AgentsHistoryState, p => p["entries"]!.Any(run => (string?)run["status"] == "running"), "the running history entry");
            var stopped = false;
            chat.Stopping = () =>
            {
                Thread.Sleep(200); // omp writes the partial answer before it reports the end.
                stopped = !chat.Exited;
            };
            session.Dispose();
            Check(chat.Received("abort").Length == 1 && stopped, "The engine was ended without recording the reply it was writing.");
            var runs = JObject.Parse(File.ReadAllText(Path.Combine(ProjectData.LocalFolder(workspace), "agent-history.json")))["entries"]!;
            Check(runs.Any() && runs.All(run => (string?)run["status"] != "running" && run["endedAt"]!.Type != JTokenType.Null),
                "A reply that closing cut off stays \"running\" in the history: " + runs);
            Console.WriteLine("PASS: closing during a reply stops the engine first, so the partial answer is kept and its history entry ends.");
        }

        internal void WorkerToolCount()
        {
            Mode("ultra");
            var from = Send("delegate");
            Prompt();
            Delegated("look around");
            var worker = Worker();
            foreach (var call in new[] { "one", "two" })
                worker.Emit(new JObject { ["type"] = "tool_execution_start", ["toolCallId"] = call, ["toolName"] = "read", ["args"] = new JObject() });
            worker.Complete("report");
            WaitFor(from, "workspace/backgroundState", p => ((JArray)p["jobs"]!).Any(j => (string?)j["status"] == "completed" && (long?)j["progress"]?["toolCount"] == 2),
                "the finished worker's tool calls");
            Finish(from);
            Console.WriteLine("PASS: a finished worker shows how many tools it used.");
        }

        internal void PendingStop()
        {
            var commands = (SerialQueue)typeof(PompSession).GetField("_commands", Hidden)!.GetValue(session)!;
            void Stop()
            {
                Post(UiMessageTypes.ChatStop, new JObject { ["sessionId"] = Session });
                Check(commands.Enqueue(() => Task.CompletedTask).Wait(Patience), "Stop blocked the command queue.");
            }
            string Steer(string text)
            {
                var mark = Mark;
                Post(UiMessageTypes.ChatSteer, new JObject { ["sessionId"] = Session, ["text"] = text,
                    ["clientMessageId"] = Guid.NewGuid().ToString("N"), ["includeEditorContext"] = false });
                return (string)WaitFor(mark, UiMessageTypes.ChatSteered, _ => true, "steer " + text)["steerId"]!;
            }
            var from = Send("protect a pending edit");
            Prompt();
            var file = Path.Combine(workspace, "in-flight.txt");
            var fresh = Path.Combine(workspace, "reserved.txt");
            File.WriteAllText(file, "original");
            chat.Hold("busy", "Main", true, file, fresh);
            Check(chat.HoldAnswer("busy"), "The original write was not admitted.");
            Steer("already delivered");
            var pending = Steer("pending");
            chat.RefuseNextAbort = true;
            chat.DelayAbortResult = true;
            Stop();
            var refusedProtected = Refused(() => File.WriteAllText(file, "after refusal")) &&
                Refused(() => File.WriteAllText(fresh, "after refusal"));
            Check(!Payloads(from, UiMessageTypes.ChatSteerWithdrawn).Any(), "A failed abort withdrew messages.");
            Stop();
            var delayedProtected = Refused(() => File.WriteAllText(file, "after ack")) && Refused(() => File.Delete(file)) &&
                Refused(() => File.WriteAllText(fresh, "after ack"));
            chat.Hold("during-stop", "1-Child", true, file);
            var rejected = !chat.HoldAnswer("during-stop");
            chat.Settle("aborted");
            End(from, "aborted");
            var withdrawn = Payloads(from, UiMessageTypes.ChatSteerWithdrawn);
            var retried = chat.Received("abort_and_restore_queue").Length == 2 && chat.Received("abort").Length == 0 &&
                withdrawn.Length == 1 && withdrawn[0]["steerIds"]!.Values<string>().SequenceEqual(new[] { pending });
            Check(refusedProtected && delayedProtected && rejected && retried,
                $"Stop safety: protected after refusal={refusedProtected}, after ack={delayedProtected}, late write rejected={rejected}, retry withdrew only the pending steer={retried}.");
            Check(!File.Exists(fresh) && File.ReadAllText(file) == "original" && !Refused(() => File.WriteAllText(file, "mine")),
                "The aborted write changed the file or its lock outlived the turn.");
            from = Send("next reply");
            Prompt();
            chat.Hold("subsequent", "Main", true, file);
            Check(chat.HoldAnswer("subsequent"), "A retained stop blocked the next reply.");
            Finish(from);
            Console.WriteLine("PASS: refused and delayed stops retain file protection and retry only pending steering.");
        }

        /// <summary>The stop arrives after omp read a file and before it writes it.</summary>
        internal void StoppedWrites()
        {
            string At(string name) => Path.Combine(workspace, name);
            foreach (var name in new[] { "edit.txt", "delete.txt", "done.txt", "background.txt" }) File.WriteAllText(At(name), "old");
            var from = Send("change files");
            Prompt();
            chat.Hold("invalid", "Main", true);
            Check(!chat.HoldAnswer("invalid"), "The host acknowledged a write with no file targets.");
            chat.Hold("edit", "Main", true, At("edit.txt"), At("delete.txt"), At("created.txt"));
            chat.Hold("done", "Main", true, At("done.txt"));
            chat.Hold("background", "0-Background", true, At("background.txt"));
            chat.Hold("child", "1-Child", true, At("child.txt"));
            Check(new[] { "edit", "done", "background", "child" }.All(chat.HoldAnswer), "A file tool was refused although nothing was stopped.");
            chat.Notify("pomp-write-detach:background");
            chat.Notify("pomp-write-done:done");
            chat.Notify("after-done");
            WaitFor(from, UiMessageTypes.ChatNotice, p => (string?)p["message"] == "after-done", "the notice after the finished call");
            Check(Payloads(from, UiMessageTypes.ChatNotice).Length == 1, "The guard's messages were shown in the chat.");
            var changed = "";
            chat.Stopping = () =>
            {
                foreach (var name in new[] { "edit.txt", "created.txt", "child.txt", "done.txt", "background.txt" })
                    if (!Refused(() => File.WriteAllText(At(name), "new"))) changed += name + " ";
                if (!Refused(() => File.Delete(At("delete.txt")))) changed += "delete.txt ";
                chat.Hold("late", "Main", true, At("late.txt"));
            };
            // Hold the serial command queue ahead of abort. File protection must already be effective.
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var commands = (SerialQueue)typeof(PompSession).GetField("_commands", Hidden)!.GetValue(session)!;
            commands.Enqueue(() => release.Task);
            try
            {
                Post(UiMessageTypes.ChatStop, new JObject { ["sessionId"] = Session });
                chat.Hold("queued", "1-Child", true, At("queued.txt"));
                Check(!chat.HoldAnswer("queued"), "A queued stop admitted a new child write.");
                Check(SpinWait.SpinUntil(() => File.Exists(At("created.txt")), Patience),
                    "A queued stop did not reserve the new file until abort could run.");
                Check(Refused(() => File.WriteAllText(At("edit.txt"), "late")) && Refused(() => File.Delete(At("delete.txt"))),
                    "A queued stop did not block a write or deletion.");
            }
            finally { release.TrySetResult(true); }
            End(from, "aborted");
            Check(changed == "done.txt background.txt ", "Files that omp could change after the stop: " + changed);
            Check(!chat.HoldAnswer("late"), "A file tool could start after the stop.");
            // The placeholder of a new file goes with the locks, which the stop keeps until just after the turn has ended.
            Check(File.ReadAllText(At("edit.txt")) == "old" && File.ReadAllText(At("delete.txt")) == "old" &&
                SpinWait.SpinUntil(() => !File.Exists(At("created.txt")), Patience), "The stop changed a file.");
            chat.Stopping = null;
            Check(SpinWait.SpinUntil(() => !Refused(() => File.WriteAllText(At("edit.txt"), "mine")), Patience), "The file stayed locked after the stop.");
            from = Send("again");
            Prompt();
            chat.Hold("next", "Main", true, At("edit.txt"));
            Check(chat.HoldAnswer("next"), "The next reply cannot change files.");
            Finish(from);
            Console.WriteLine("PASS: omp cannot write, delete or create a file after the user stopped its reply; background work and the next reply go on.");
        }

        internal void RestrictedTools()
        {
            void Select(params string[] active)
            {
                var reply = Request(UiMessageTypes.ToolsCommand, UiMessageTypes.ToolsReply, new JObject { ["action"] = "set", ["active"] = new JArray(active) });
                Check((bool?)reply["ok"] == true, "The tool selection was refused: " + reply);
            }
            WaitFor(0, UiMessageTypes.ToolsState, p => (bool?)p["available"] == true && ((JArray)p["tools"]!).Count == 3, "the conversation's tools");
            Mode("ultra");
            var changed = Mark;
            Select("read");
            WaitMode(changed, m => (string?)m["mode"] == "ultra" && (bool?)m["ultraAvailable"] == false, "Ultra without the task tool");
            CannotDelegate("A conversation whose task tool is off delegated");
            Mode("normal");
            Check(!TryMode("ultra"), "Ultra was selected with the task tool off.");

            changed = Mark;
            Select("read", "task");
            WaitMode(changed, m => (bool?)m["ultraAvailable"] == true, "Ultra with the task tool");
            Mode("ultra");
            var from = Send("delegate");
            Prompt();
            var id = Delegated("allowed task").Single();
            Worker().Complete("allowed report");
            Check(Report(id).Text == "allowed report", "Delegation did not come back with the task tool.");

            // `write` is still off in this conversation; the role lists it, and ast_edit with it.
            var started = chat.Call("delegate_task", new JObject { ["tasks"] = new JArray("staged edit"), ["roles"] = new JArray("stager") }).Result;
            Check(!started.Error, "Delegation to the role failed: " + started.Text);
            var stager = Worker();
            var given = stager.WorkerSettings()["tools"]!.Select(name => (string)name!).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            Check(given.SequenceEqual(new[] { "ast_edit", "read", "reject", "resolve" }), "Wrong tools for the worker: " + string.Join(", ", given));
            Check(stager.Overlay.Contains("\n    write: deny\n"), "A tool that is off in the conversation is not denied in its worker's engine: " + stager.Overlay);
            var asked = Mark;
            stager.AskApproval("tool that is off");
            Check(stager.ApprovalAnswer("tool that is off")["value"] == null && Payloads(asked, UiMessageTypes.PermissionRequest).Length == 0,
                "A worker could use a tool that is off in its conversation.");
            stager.Complete("staged report");
            Check(Report((string)JObject.Parse(started.Text)["taskIds"]![0]!).Text == "staged report", "The role's worker failed.");
            Finish(from);
            Console.WriteLine("PASS: a worker leaves out the tools that are off in its conversation and can finish what ast_edit staged.");
            Console.WriteLine("PASS: switching the task tool off takes Ultra and delegate_task away, switching it on gives them back.");
        }

        internal void RestrictedAgent(string agent)
        {
            WaitMode(0, m => (bool?)m["ultraAvailable"] == false, "no Ultra for " + agent);
            Check(!TryMode("ultra"), "Ultra was selected in the tab of " + agent + ".");
            CannotDelegate(agent + " delegated");
            Check((bool?)Info["mode"]!["ultraAvailable"] == false && (bool?)Info["mode"]!["persistentAvailable"] == true, "Wrong modes for " + agent + ": " + Info["mode"]);
            Console.WriteLine("PASS: the agent " + agent + ", whose role has no task tool, gets neither Ultra nor delegate_task.");
        }

        internal void AgentLosesTask()
        {
            Mode("ultra");
            var from = Send("delegate");
            Prompt();
            var id = Delegated("allowed task").Single();
            Worker().Complete("allowed report");
            Check(Report(id).Text == "allowed report", "An agent whose role has the task tool could not delegate.");
            Finish(from);

            var changed = Mark;
            var reply = Request(UiMessageTypes.AgentsCommand, UiMessageTypes.AgentsReply, new JObject
            {
                ["action"] = "saveRole", ["scope"] = "project", ["role"] = Role("capable", "readOnly"),
                ["expectedHash"] = roster.ListRoles().Single(role => role.Name == "capable").Hash,
            });
            Check((bool?)reply["ok"] == true, "The role was not saved: " + reply);
            WaitMode(changed, m => (string?)m["mode"] == "ultra" && (bool?)m["ultraAvailable"] == false, "Ultra after the role lost the task tool");
            CannotDelegate("An agent delegated after its role lost the task tool");
            Mode("normal");
            Check(!TryMode("ultra"), "Ultra was selected after the role lost the task tool.");
            Console.WriteLine("PASS: an agent delegates only while its role has the task tool.");
        }

        internal void ScreenControl()
        {
            const string click = "Allow tool: computer\nAction: click";
            string Answer(string id) => (string?)chat.ApprovalAnswer(id)["value"] ?? "";
            void WithoutAsking(string id, string expected)
            {
                var mark = Mark;
                chat.AskApproval(id, click);
                Check(Answer(id) == expected && Payloads(mark, UiMessageTypes.PermissionRequest).Length == 0, id + ": the approval mode's prompt was not answered from the consent: " + Answer(id));
            }
            void Asks(string id, string title, string[] choices, string decision, string expected)
            {
                var mark = Mark;
                chat.AskApproval(id, title, choices);
                var asked = WaitFor(mark, UiMessageTypes.PermissionRequest, p => (string?)p["toolName"] == "computer", id + " to reach the user");
                Check(chat.Received("extension_ui_response").All(r => (string?)r["id"] != id), id + " was answered before the user decided.");
                Post(UiMessageTypes.PermissionRespond, new JObject { ["requestId"] = asked["requestId"], ["decision"] = decision });
                Check(Answer(id) == expected, id + " was answered with " + Answer(id));
            }
            void Synced(int times, bool on)
            {
                Check(SpinWait.SpinUntil(() => chat.Commands("/pomp-computer-sync").Length == times, Patience), "The running engine was not told that screen control is " + (on ? "on" : "off") + ".");
                Check((bool?)ScreenState()["desktop"] == on, "The guard's file was not written: " + ScreenState());
            }

            var from = Send("use the screen");
            Prompt();
            WithoutAsking("before consent", "Deny");
            Screen(true);
            Synced(1, on: true);
            WithoutAsking("after consent", "Approve Once");
            Asks("prelude refused", click, Engine.TwoChoices, "deny", "Deny");
            Asks("prelude allowed", click, Engine.TwoChoices, "allow", "Approve");
            Asks("safety check", click + "\n" + OmpApprovalPrompt.ProviderSafetyChecksPrefix + " confirm the purchase", Engine.ModeChoices, "deny", "Deny");
            Asks("safety check within a line", click + " " + OmpApprovalPrompt.ProviderSafetyChecksPrefix + " confirm the purchase", Engine.ModeChoices, "deny", "Deny");
            Screen(false);
            Synced(2, on: false);
            WithoutAsking("after revocation", "Deny");
            Check(Payloads(from, UiMessageTypes.ChatTurnEnd).Length == 0, "The switches did not happen during the reply.");
            Finish(from);
            Console.WriteLine("PASS: screen control answers only the approval mode's prompts, leaves preludes and safety checks to the user, and reaches a running reply.");
        }

        /// <summary>omp asks for every computer call, because of ConfirmReads or the user's own policy: the user still answers once per action.</summary>
        internal void ComputerAsksOnce()
        {
            var from = Send("use the screen");
            Prompt();
            Screen(true);
            foreach (var decision in new[] { "deny", "allow" })
            {
                var mark = Mark;
                var captures = desktop.Captures;
                chat.Emit(new JObject { ["type"] = "tool_execution_start", ["toolCallId"] = decision, ["toolName"] = "computer", ["args"] = new JObject { ["action"] = "screenshot" } });
                chat.AskApproval("policy " + decision, "Allow tool: computer\nAction: screenshot", Engine.TwoChoices);
                Check((string?)chat.ApprovalAnswer("policy " + decision)["value"] == "Approve" && Payloads(mark, UiMessageTypes.PermissionRequest).Length == 0,
                    "The engine's prompt was not left to the host's own confirmation.");
                var pending = chat.Call("computer", new JObject { ["action"] = "screenshot" });
                var asked = WaitFor(mark, UiMessageTypes.PermissionRequest, p => (string?)p["toolName"] == "computer", "the one confirmation");
                Check(desktop.Captures == captures, "The screen was read before the user decided.");
                Post(UiMessageTypes.PermissionRespond, new JObject { ["requestId"] = asked["requestId"], ["decision"] = decision });
                var result = pending.Result;
                chat.Emit(new JObject { ["type"] = "tool_execution_end", ["toolCallId"] = decision, ["toolName"] = "computer", ["result"] = result.Text });
                Check(result.Error == (decision == "deny") && desktop.Captures == captures + (decision == "deny" ? 0 : 1), "The decision was not followed: " + result.Text);
                Check(Payloads(mark, UiMessageTypes.PermissionRequest).Length == 1, "One computer action was asked about more than once.");
            }
            Screen(false);
            Finish(from);
            Console.WriteLine("PASS: a computer action that omp's policy asks about is confirmed exactly once.");
        }

        internal void ComputerOptionsAtRuntime()
        {
            var screenshot = new JObject { ["action"] = "screenshot" };
            Task<(bool Error, string Text, JArray Content)> Capture() => chat.Call("computer", (JObject)screenshot.DeepClone());
            JObject Apply(ComputerUsePolicy policy, bool confirmReads)
            {
                var mark = Mark;
                settings.ComputerUse = new ComputerUseOptions(policy, browser: false, confirmReads: confirmReads);
                settings.Raise();
                return WaitFor(mark, UiMessageTypes.ComputerState, p => (string?)p["policy"] == (policy == ComputerUsePolicy.Off ? "off" : "perConversation") &&
                    (bool?)p["confirmReads"] == confirmReads && (policy != ComputerUsePolicy.Off || (bool?)p["desktop"] == false), "the published computer options");
            }
            JObject Asked(int from) => WaitFor(from, UiMessageTypes.PermissionRequest, p => (string?)p["toolName"] == "computer", "the capture's confirmation");

            var from = Send("use the screen");
            Prompt();
            Screen(true);
            Check(!Capture().Result.Error && desktop.Captures == 1, "The granted screen could not be read.");

            Check((bool?)Apply(ComputerUsePolicy.PerConversation, confirmReads: true)["desktop"] == true, "Changing only ConfirmReads took the grant away.");
            var mark = Mark;
            var pending = Capture();
            var asked = Asked(mark);
            Check(desktop.Captures == 1, "The screen was read before its confirmation.");
            Post(UiMessageTypes.PermissionRespond, new JObject { ["requestId"] = asked["requestId"], ["decision"] = "allow" });
            Check(!pending.Result.Error && desktop.Captures == 2 && Payloads(mark, UiMessageTypes.PermissionRequest).Length == 1,
                "After ConfirmReads was switched on, a capture must ask exactly once: " + pending.Result.Text);

            // Off while a confirmation waits: neither that action nor a later one runs.
            mark = Mark;
            pending = Capture();
            Asked(mark);
            var off = Apply(ComputerUsePolicy.Off, confirmReads: true);
            Check((bool?)off["available"] == false, "Screen control is still offered: " + off);
            Check(pending.Result.Error, "A waiting action outlived the grant.");
            Check(Capture().Result.Error && chat.Call("computer", new JObject { ["action"] = "click", ["x"] = 1, ["y"] = 1 }).Result.Error &&
                desktop.Captures == 2 && desktop.Inputs.Count == 0, "The desktop was used after the option was switched off.");
            Check((bool?)ScreenState()["desktop"] == false, "The guard still allows screen control: " + ScreenState());
            using (var other = new ComputerOwnerLock(Path.Combine(data, "state"), Process.GetCurrentProcess().Id))
                Check(other.TryTake("other-chat", "Other", "other") == null, "Another conversation cannot take the released screen control.");

            Apply(ComputerUsePolicy.PerConversation, confirmReads: false);
            Check(Capture().Result.Error && desktop.Captures == 2, "Switching the option on again brought the old grant back.");
            Finish(from);
            Console.WriteLine("PASS: switching computer use off at runtime ends the grant and frees the owner record; ConfirmReads alone keeps the grant.");
        }

        private void WorkersHadNoScreen()
        {
            lock (gate)
                Check(engines.Where(e => e.Worker).All(e => e.HostTools.All(t => (string?)t["name"] == "team_message")), "A worker was offered more than team_message.");
        }

        internal void Computer()
        {
            var screenshot = new JObject { ["action"] = "screenshot" };
            var click = new JObject { ["action"] = "click", ["x"] = 10, ["y"] = 5 };
            var from = Send("before consent");
            Prompt();
            Check(chat.Call("computer", (JObject)screenshot.DeepClone()).Result.Error && desktop.Captures == 0, "The screen was read without consent.");
            Finish(from);

            var owner = Path.Combine(data, "state", ComputerOwnerLock.FileName);
            Screen(true);
            Check((bool?)ScreenState()["desktop"] == true && (string?)ScreenState()["sessionId"] == "host-chat", "The guard's state file: " + ScreenState());
            Check((string?)JObject.Parse(File.ReadAllText(owner))["sessionId"] == "host-chat", "The owner lock was not taken.");
            Check(chat.Commands("/computer").Length == 0, "omp's own computer prelude was switched on.");

            from = Send("use the screen");
            Prompt();
            var early = chat.Call("computer", (JObject)click.DeepClone()).Result;
            Check(early.Error && early.Text.Contains("screenshot"), "Input was accepted without a screenshot: " + early.Text);
            var seen = chat.Call("computer", (JObject)screenshot.DeepClone()).Result;
            Check(!seen.Error && desktop.Captures == 1 && (string?)seen.Content[1]["type"] == "image" && seen.Text.StartsWith("100 × 50", StringComparison.Ordinal),
                "Screenshot: " + seen.Content);

            (bool Error, string Text, JArray Content) Click(string decision)
            {
                var mark = Mark;
                var pending = chat.Call("computer", (JObject)click.DeepClone());
                var asked = WaitFor(mark, UiMessageTypes.PermissionRequest, p => (string?)p["toolName"] == "computer", "input approval");
                Check(desktop.Inputs.Count == 0, "Input ran before its approval.");
                Post(UiMessageTypes.PermissionRespond, new JObject { ["requestId"] = asked["requestId"], ["decision"] = decision });
                return pending.Result;
            }
            Check(Click("deny").Error && desktop.Inputs.Count == 0, "A declined click ran.");
            Check(chat.Call("computer", (JObject)click.DeepClone()).Result.Error, "A screenshot authorized a second attempt.");
            Check(!chat.Call("computer", (JObject)screenshot.DeepClone()).Result.Error, "Second screenshot failed.");
            var clicked = Click("allow");
            Check(!clicked.Error && desktop.Inputs.Count == 1 && desktop.Inputs[0] is { Action: "click", X: 10, Y: 5 }, "Approved click: " + clicked.Text);

            Screen(false);
            Check((bool?)ScreenState()["desktop"] == false && !File.Exists(owner), "Switching off kept the grant.");
            Check(chat.Commands("/pomp-computer-sync").Length == 0, "An engine without the sync command was sent it.");
            Check(chat.Call("computer", (JObject)screenshot.DeepClone()).Result.Error && desktop.Captures == 2, "The screen was read after revocation.");
            Finish(from);
            // The Ultra workers of this chat ran before and while it was able to use the screen.
            WorkersHadNoScreen();
            Console.WriteLine("PASS: screen control needs the toggle, a screenshot and an approval, is the host's own and never a worker's.");
        }
    }
}
