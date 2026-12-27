using System;
using System.Collections.Generic;
using System.IO;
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

internal static class KnowledgeGuardChecks
{
    internal sealed class Approver : IPompSettings, IPompModeSettings, IPermissionPrompt
    {
        public PompModePolicy ModePolicy { get; set; } = PompModePolicy.Default;
        private readonly HashSet<string> allowed = new HashSet<string>();
        public OmpApprovalMode ApprovalMode { get; set; }
        public PermissionDecision Answer { get; set; } = PermissionDecision.Allow;
        public int Prompts { get; private set; }
        public Task<PermissionResponse> PromptAsync(PermissionRequest request, CancellationToken token)
        {
            Prompts++;
            return Task.FromResult(new PermissionResponse(Answer));
        }
        public IReadOnlyCollection<string> AlwaysAllowedPolicyKeys => allowed;
        public void AddAlwaysAllowed(string key) { if (allowed.Add(key)) Changed?.Invoke(this, EventArgs.Empty); }
        public void RemoveAlwaysAllowed(string key) { if (allowed.Remove(key)) Changed?.Invoke(this, EventArgs.Empty); }
        public event EventHandler? Changed;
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

    private static PermissionRequest Native(string details) => OmpApprovalMapper.TryMap(new ExtensionUiRequestFrame
    {
        Method = OmpUiMethods.Select,
        Title = "Allow tool: " + details,
        Options = new List<string> { "Approve", "Always Approve", "Approve Once", "Deny" },
    }) ?? throw new InvalidOperationException("Invalid approval fixture.");

    // From the repository root, set POMP_TEST_ENGINE to an installed official omp. Use the
    // production launch arguments with a disposable profile and no model requests.
    internal static void VerifyEngineStartup(string engine, string sandbox, Action<OmpConnection>? exercise = null)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(sandbox, "engine-workspace")).FullName;
        var profile = Directory.CreateDirectory(Path.Combine(sandbox, "engine-profile")).FullName;
        var package = Path.GetFullPath(Path.Combine("src", "Pomp.OmpExtension"));
        var overlay = Path.Combine(profile, "config.yml");
        File.WriteAllText(overlay, "task:\n  maxRecursionDepth: 1\n");
        var settings = new Approver { LoadOmpExtensions = false };
        var modules = OmpExtensionArguments.ChatPolicies(package, settings.LoadOmpExtensions, questions: true);
        var arguments = OmpLaunchArguments.Build(workspace, overlay, settings.LoadDiscoveredOmpExtensions, modules, "openai/gpt-5.5", null,
            new[] { "--offline", "--no-session", "--no-prewalk", "--no-skills", "--no-rules", "--no-context-files", "--api-key", OmpAuthHelper.PlaceholderApiKey });
        var launch = new OmpLaunchOptions { ExecutablePath = Path.GetFullPath(engine), WorkingDirectory = profile, HandshakeTimeout = new PompSessionOptions().EngineStartTimeout };
        foreach (var arg in arguments) launch.Arguments.Add(arg);
        var env = launch.Environment;
        var inherit = new HashSet<string>(new[] { "PATH", "SystemRoot", "ComSpec", "PATHEXT", "TEMP", "TMP" }, StringComparer.OrdinalIgnoreCase);
        foreach (string key in Environment.GetEnvironmentVariables().Keys)
            if (!inherit.Contains(key)) env[key] = string.Empty;
        env["HOME"] = env["USERPROFILE"] = profile;
        env["APPDATA"] = env["LOCALAPPDATA"] = Path.Combine(profile, "app");
        env["OMP_AGENT_DIR"] = env["PI_CODING_AGENT_DIR"] = Path.Combine(profile, "agent");
        env["OMP_DAEMON_DIR"] = Path.Combine(profile, "daemon");
        env["POMP_STATE_DIR"] = Path.Combine(profile, "pomp");
        env["PI_NATIVE_CACHE_DIR"] = Path.Combine(profile, "native");
        env["OMP_SKIP_SETUP"] = env["PI_NO_TITLE"] = env["POMP_HOST"] = "1";
        env["PI_AUTO_QA"] = env["PI_AUTO_QA_PUSH"] = "0";
        env["OPENAI_BASE_URL"] = OmpAuthHelper.ClosedBaseUrl;
        env["POMP_QUESTIONS_FILE"] = ChatQuestionPreference.FilePath(profile);
        env["POMP_SOLUTION_ROOT"] = workspace;
        // Use the same UTF-8 framing, protocol negotiation and command discovery as a chat.
        using var connection = new OmpConnection(new SystemOmpProcessLauncher().Start(launch), new OmpBridgeOptions(),
            NullPompLogger.Instance, () => Guid.NewGuid().ToString("N"), frame =>
            {
                if (frame.Type == OmpFrameTypes.ExtensionError) Console.Error.WriteLine(frame.Json);
            }, Console.Error.WriteLine);
        connection.Start();
        try
        {
            connection.HandshakeAsync(Array.Empty<HostToolDefinition>(), launch.HandshakeTimeout, CancellationToken.None).GetAwaiter().GetResult();
            var commands = connection.SendCommandAsync(new JObject { ["type"] = OmpCommandTypes.GetAvailableCommands },
                new OmpBridgeOptions().DefaultCommandTimeout, CancellationToken.None).GetAwaiter().GetResult();
            if (!PompSession.HasExtensionCommand(commands, "pomp-permissions") ||
                !PompSession.HasExtensionCommand(commands, ChatQuestionPreference.Capability) ||
                PompSession.HasExtensionCommand(commands, "pomp-inline"))
                throw new InvalidOperationException("Unexpected engine modules with optional extensions off: " + (commands.Error ?? commands.Data?.ToString()));
            Console.WriteLine("PASS: bundled RPC engine registered question and permission guards without the optional package.");
            exercise?.Invoke(connection);
        }
        finally { connection.StopGracefullyAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(); }
    }

    internal static void Run(string root)
    {
        var sandbox = Path.Combine(root, "knowledge-guard");
        if (Environment.GetEnvironmentVariable("POMP_TEST_ENGINE") is string engine) VerifyEngineStartup(engine, sandbox);
        var workspace = Directory.CreateDirectory(Path.Combine(sandbox, "workspace")).FullName;
        var data = Path.Combine(sandbox, "data");
        var home = Path.Combine(sandbox, "home");
        var userFile = Path.Combine(home, ".pomp", "knowledge.v3.json");
        var approver = new Approver();
        var gate = new PermissionGate(approver, approver, workspaceRoot: () => workspace) { DataDirectory = data, UserHome = home };
        PermissionResponse Decide(PermissionRequest request) => gate.RequestAsync(request, CancellationToken.None).GetAwaiter().GetResult();
        void Denied(PermissionRequest request, string? worktree = null)
        {
            var before = approver.Prompts;
            var result = gate.RequestForSessionAsync(request, CancellationToken.None, computerEnabled: false, worktree: worktree).GetAwaiter().GetResult();
            if (result.IsAllowed || result.SystemReason == null || before != approver.Prompts)
                throw new InvalidOperationException("Expected system denial without asking: " + request.Message);
        }
        PermissionRequest Write(string file) => Native("write\nPath: " + file + "\nContent:\nexample");

        // Install real grants on ordinary operations, then use the same policy keys for protected ones.
        approver.Answer = PermissionDecision.AllowForSession;
        if (!Decide(Write("note.txt")).IsAllowed || gate.SessionGrants.Count != 1) throw new InvalidOperationException("Session approval failed.");
        approver.Answer = PermissionDecision.AlwaysAllow;
        if (!Decide(Native("edit\nFile: note.txt")).IsAllowed || approver.AlwaysAllowedPolicyKeys.Count != 1)
            throw new InvalidOperationException("Persistent approval failed.");
        approver.Answer = PermissionDecision.Allow;
        var copy = Directory.CreateDirectory(Path.Combine(workspace, ".pomp", "local", "wt", "acp-test")).FullName;
        foreach (var mode in new[] { OmpApprovalMode.AlwaysAsk, OmpApprovalMode.Write, OmpApprovalMode.Yolo })
        {
            approver.ApprovalMode = mode;
            Denied(Write(Path.Combine(copy, ".pomp", "knowledge.v3.json")), copy);
            Denied(Write(Path.Combine(copy, ".pomp", "knowledge", "notes.md")), copy);
            Denied(Write("../../../../.pomp/knowledge.json"), copy);
            Denied(Write("../../../../.pomp/knowledge/team.md"), copy);
            Denied(Write(userFile), copy);
            Denied(Write(Path.Combine(home, ".pomp", "knowledge", "personal.md")), copy);
            Denied(Write(LegacyStoreUpdates.LegacyPath(data, "knowledge", workspace)), copy);
            Denied(Write(".pomp/knowledge.json"));
            Denied(Write(".pomp/knowledge/coding-conventions.md"));
            Denied(Write(".pomp/knowledge/sub/nested.md"));
            Denied(Write(".pomp/knowledge"));
            Denied(Write("~/.pomp/knowledge/personal.md"));
            Denied(Write(".pomp/local/knowledge.lock"));
            Denied(Write("~/.pomp/knowledge.lock"));
            Denied(Write("src/../.pomp/knowledge.v3.json"));
            Denied(Write("~/.pomp/knowledge.v24.json"));
            Denied(Write(new Uri(userFile).AbsoluteUri));
            Denied(Write(".pomp/local/knowledge.json"));
            Denied(Write(".pomp/local/knowledge.backup.json"));
            Denied(Write(".pomp/local/knowledge-backups/original.bak"));
            Denied(Write("~/.pomp/knowledge/knowledge-backups/mine.bak"));
            Denied(Write("~/.pomp/knowledge-backups"));
            Denied(Write("~/.pomp/knowledge-backups/mine.bak"));
            Denied(Write(Path.Combine(home, ".pomp", "knowledge-backups", "mine.bak")), copy);
            Denied(Write("~/.pomp/knowledge.backup.json"));
            Denied(Write(".pomp/local/knowledge-order.v3.json"));
            Denied(Write(".pomp/local/knowledge-sessions.json"));
            Denied(Write("~/.pomp/knowledge.v3.complete"));
            Denied(Write(LegacyStoreUpdates.LegacyPath(data, "knowledge-v2", workspace)));
            Denied(Native("edit\nFile: note.txt\nFile: " + LegacyStoreUpdates.LegacyPath(data, "knowledge", workspace)));
            Denied(Native("edit\nFile: note.txt\nMove: note.txt → " + userFile));
            Denied(Native("edit\nFile: note.txt\nMove: .pomp/knowledge.v3.json → note.txt"));
            Denied(Native("write\nReason: protected folder\nPath: .pomp/knowledge.v3.json\nContent:\ntext"));
            Denied(Native("ast_edit\nPattern: old\nReplacement: new\nPaths: a.json, .pomp/knowledge.v5.json"));
        }

        foreach (var request in new[]
        {
            Native("write\nPath: notes.md\nContent:\nFile: .pomp/knowledge.json\nPath: " + userFile),
            Native("ast_edit\nPattern: old\nReplacement: .pomp/knowledge.v3.json\nPaths: source.cs"),
            Write(".pomp/permissions.json"), Write("fixtures/.pomp/knowledge.v3.json"), Write("fixtures/.pomp/knowledge/example.md"), Write(".pomp/knowledge-notes.md"), Write(".pomp/knowledge.v3.json.example"),
            new PermissionRequest { Source = PermissionSource.HostTool, ToolName = "manage_knowledge", Kind = PermissionKind.FileWrite,
                RequiresUserDecision = true, Target = ".pomp/knowledge.json" },
        })
            if (!Decide(request).IsAllowed) throw new InvalidOperationException("Blocked a non-store target or guarded knowledge action.");

        foreach (var configured in new[] { false, true })
        {
            if (configured)
            {
                var folder = Directory.CreateDirectory(Path.Combine(workspace, ".pomp"));
                File.WriteAllText(Path.Combine(folder.FullName, "permissions.json"),
                    "{\"version\":1,\"default\":\"deny\",\"rules\":[{\"tool\":\"*\",\"effect\":\"allow\"}]}");
            }
            var move = new JObject { ["path"] = "note.txt", ["destination"] = ".pomp/knowledge.v3.json" };
            var batch = new JObject { ["files"] = new JArray("note.txt", new JObject { ["path"] = ".pomp/local/knowledge-sessions.v3.json" }) };
            if (AcpToolPolicy.CheckProjectPolicy(workspace, "move_file", null, move) == null
                || AcpToolPolicy.CheckProjectPolicy(workspace, "delete_file", null, new JObject { ["path"] = ".pomp/knowledge.json" }) == null
                || ProjectExecutionPolicy.CheckTool(workspace, "apply_isolation_result", batch) == null
                || ProjectExecutionPolicy.CheckTool(workspace, "rename_project_file", new JObject { ["path"] = ".pomp/copy", ["newName"] = "knowledge.v3.json" }) == null
                || ProjectExecutionPolicy.CheckTool(workspace, "edit_buffer_hashline", new JObject { ["input"] = "[a.cs#1234]\nPUT >1:\n+text\n[.pomp/knowledge.json#1234]\nCUT 1.=1" }) == null)
                throw new InvalidOperationException("Project policy allowed direct knowledge changes.");
            if (ProjectExecutionPolicy.CheckTool(workspace, "edit", new JObject { ["input"] = "@@:open notes.md\n@@:find\nx\n@@:rep\n.pomp/knowledge.json" }) != null
                || ProjectExecutionPolicy.CheckTool(workspace, "propose_knowledge", new JObject { ["text"] = ".pomp/knowledge.json" }) != null)
                throw new InvalidOperationException("Knowledge path mentioned as content was treated as an edit.");
        }
    }
}
