using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.AgentClients;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Permissions;
using Pomp.Protocol;
using Pomp.Tools;

// Run the generated Windows hook against the real loopback endpoint. No model, login or CLI profile is involved.
internal sealed class AcpPermissions : IPermissionGate
{
    public Task<PermissionResponse> RequestAsync(PermissionRequest request, CancellationToken token) =>
        throw new InvalidOperationException("A preflight must not dispatch a VS operation.");
    public void ResetSession() => throw new InvalidOperationException("A preflight must not reset permissions.");

    private static void Expect(string expected, string json)
    {
        var actual = (string?)JObject.Parse(json)["decision"];
        if (actual != expected) throw new InvalidOperationException($"Expected {expected}, got {actual}.");
    }

    private static void RunHook(AcpEditGate gate, string input, string expected)
    {
        var cwd = Path.Combine(gate.DirectoryPath, ".agents");
        var config = JObject.Parse(File.ReadAllText(Path.Combine(cwd, "hooks.json")));
        var command = (string)config.SelectToken("$..PreToolUse[0].hooks[0].command")!;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /s /c \"" + command + "\"")
        {
            WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        var bytes = Encoding.UTF8.GetBytes(input);
        process.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
        process.StandardInput.Close();
        if (!process.WaitForExit(10000)) { process.Kill(); throw new TimeoutException("ACP permission hook timed out."); }
        if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output.Result))
            throw new InvalidOperationException("ACP would ignore this failed permission hook: " + error.Result);
        Expect(expected, output.Result);
    }

    private static string ToolCall(string name, object args, string? artifactDirectoryPath = null) =>
        JObject.FromObject(new { toolCall = new { name, args }, artifactDirectoryPath }).ToString(Newtonsoft.Json.Formatting.None);

    // The shared listener must still accept the VS bridge, but not a hook credential used as an MCP key.
    internal delegate JObject BridgeRequest(string? tool, JObject? arguments = null);
    internal static void VerifyBridge(AcpMcpServer server, bool useHookKey, Action<BridgeRequest>? exercise = null)
    {
        var descriptor = server.Descriptor;
        var start = new ProcessStartInfo((string)descriptor["command"]!, string.Join(" ", descriptor["args"]!.Values<string>()))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var pair in descriptor["env"]!) start.EnvironmentVariables[(string)pair["name"]!] = (string)pair["value"]!;
        if (useHookKey) start.EnvironmentVariables["POMP_MCP_KEY"] = Convert.ToBase64String(server.EditGate!.Key);
        using var process = Process.Start(start)!;
        try
        {
            var response = process.StandardOutput.ReadLineAsync();
            process.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}");
            if (!response.Wait(10000) || response.Result == null) throw new TimeoutException("No response from the ACP bridge.");
            if (useHookKey) Expect("deny", response.Result);
            else if ((string?)JObject.Parse(response.Result).SelectToken("result.serverInfo.name") != "pomp-vs")
                throw new InvalidOperationException("The VS MCP bridge was not initialized.");
            var id = 1;
            JObject Request(string? tool, JObject? arguments)
            {
                var frame = new JObject { ["jsonrpc"] = "2.0", ["id"] = ++id, ["method"] = tool == null ? "tools/list" : "tools/call" };
                if (tool != null) frame["params"] = new JObject { ["name"] = tool, ["arguments"] = arguments ?? new JObject() };
                process.StandardInput.WriteLine(frame.ToString(Newtonsoft.Json.Formatting.None));
                var line = process.StandardOutput.ReadLineAsync();
                if (!line.Wait(5000) || line.Result == null) throw new TimeoutException("No MCP reply for " + tool);
                return JObject.Parse(line.Result);
            }
            exercise?.Invoke(Request);
        }
        finally
        {
            process.StandardInput.Close();
            if (!process.WaitForExit(2000)) process.Kill();
        }
    }

    internal static void Verify(string root)
    {
        using var turn = new CancellationTokenSource();
        var mode = OmpApprovalMode.AlwaysAsk;
        var registry = new CustomToolRegistry();
        using var dispatcher = new HostToolDispatcher(registry, new AcpPermissions(), (_, _) => throw new InvalidOperationException("Unexpected tool dispatch."));
        using var chat = new AcpMcpServer(registry, dispatcher, NullPompLogger.Instance, _ => true, () => turn.Token,
            control: (_, _) => throw new InvalidOperationException("Unexpected control call."), approvals: (root, () => mode));
        using var worker = new AcpMcpServer(registry, dispatcher, NullPompLogger.Instance, _ => true, () => turn.Token, approvals: (root, () => mode));
        var parent = chat.EditGate!;
        var child = worker.EditGate!;
        VerifyBridge(chat, useHookKey: false);
        VerifyBridge(chat, useHookKey: true);
        var edit = new JObject { ["name"] = "edit_file", ["path"] = "src/파일.cs" };
        var execute = new JObject { ["name"] = "run_command" };
        const string fileCall = "{\"toolCall\":{\"name\":\"write_file\",\"args\":{\"Path\":\"src/파일.cs\",\"Content\":\"example\"}}}";
        const string commandCall = "{\"toolCall\":{\"name\":\"run_command\",\"args\":{\"CommandLine\":\"echo hello\"}}}";
        Expect("allow", parent.Decide(new JObject { ["name"] = "read_file" }));
        Expect("allow", parent.Decide(new JObject { ["name"] = "read_resource" }));
        Expect("allow", parent.Decide(new JObject { ["name"] = "update_steps" }));
        Expect("deny", parent.Decide(edit));
        Expect("deny", parent.Decide(new JObject { ["name"] = "mcp_pomp-vs_delegate_task" }));
        Expect("auto_approve", parent.Decide(new JObject { ["name"] = "call_mcp_tool", ["server"] = "pomp-vs", ["tool"] = "choose_edit_plan" }));
        parent.Permit();
        Expect("allow", parent.Decide(new JObject { ["name"] = "manage_subagents", ["action"] = "list" }));
        RunHook(parent, fileCall, "force_ask");
        Expect("force_ask", child.Decide(execute));
        mode = OmpApprovalMode.Write;
        RunHook(child, fileCall, "auto_approve");
        Expect("auto_approve", parent.Decide(edit));
        Expect("force_ask", child.Decide(execute));
        Expect("force_ask", parent.Decide(new JObject { ["name"] = "mcp_pomp-vs_delegate_task" }));
        Expect("force_ask", parent.Decide(new JObject { ["name"] = "call_mcp_tool", ["server"] = "external", ["tool"] = "edit_buffer_hashline" }));
        var artifactDir = Path.Combine(Path.GetTempPath(), "pomp-acp-artifact-test-" + Guid.NewGuid().ToString("N"));
        var scratchFile = Path.Combine(artifactDir, "scratch", "diag_weld.cpp");
        Expect("auto_approve", parent.Decide(new JObject { ["name"] = "edit_file", ["path"] = scratchFile, ["artifactDir"] = artifactDir }));
        RunHook(parent, new JObject
        {
            ["artifactDirectoryPath"] = artifactDir,
            ["toolCall"] = new JObject { ["name"] = "edit_file", ["args"] = new JObject { ["Path"] = scratchFile, ["Target"] = "a", ["Replacement"] = "b" } },
        }.ToString(Newtonsoft.Json.Formatting.None), "auto_approve");
        RunHook(parent, ToolCall("write_file", new { filePath = "src/a.cs", BypassSandbox = true }), "force_ask");
        RunHook(parent, ToolCall("write_to_file", new { TargetFile = scratchFile, BypassSandbox = true }, artifactDir), "force_ask");
        RunHook(child, ToolCall("replace_file_content", new { TargetFile = scratchFile }, artifactDir), "auto_approve");
        RunHook(parent, ToolCall("move_file", new { Path = "src/a.cs", TargetFile = "src/b.cs" }), "auto_approve");
        RunHook(parent, ToolCall("move_file", new { source = "src/a.cs", destination = ".env" }), "force_ask");
        Expect("force_ask", parent.Decide(new JObject { ["name"] = "move_file", ["path"] = "src/a.cs", ["destination"] = "../outside.cs" }));
        Expect("deny", parent.Decide(new JObject { ["name"] = "move_file", ["path"] = "src/a.cs", ["destination"] = parent.DirectoryPath, ["bypass"] = true }));
        RunHook(parent, ToolCall("move_file", new { oldPath = "../outside.cs", newPath = "src/b.cs" }), "force_ask");
        RunHook(parent, ToolCall("move_file", new { Path = "src/a.cs", TargetFile = scratchFile }, artifactDir), "auto_approve");
        RunHook(parent, ToolCall("move_file", new { Path = "src/a.cs", TargetFile = "src/b.cs", BypassSandbox = true }), "force_ask");
        // Relative sensitive paths must never match artifactDirectoryPath under Write mode.
        Expect("force_ask", parent.Decide(new JObject { ["name"] = "write_file", ["path"] = ".env", ["artifactDir"] = artifactDir }));
        Expect("force_ask", parent.Decide(new JObject { ["name"] = "write_file", ["path"] = Path.Combine(artifactDir, "..", "escape.cpp"), ["artifactDir"] = artifactDir }));
        foreach (var path in new[] { null, "../other.cs", "AGENTS.md", "src/../.pomp/permissions.json", ".agents/hooks.json", ".env" })
            Expect("force_ask", parent.Decide(new JObject { ["name"] = "write_file", ["path"] = path }));
        mode = OmpApprovalMode.Yolo;
        RunHook(parent, commandCall, "auto_approve");
        Expect("auto_approve", child.Decide(execute));
        Expect("auto_approve", parent.Decide(new JObject { ["name"] = "call_mcp_tool", ["server"] = "pomp-vs", ["tool"] = "run_team" }));
        foreach (var path in new[] { scratchFile, "../other.cs", "AGENTS.md", ".agents/hooks.json", ".env" })
            Expect("auto_approve", parent.Decide(new JObject { ["name"] = "edit_file", ["path"] = path }));
        RunHook(parent, new JObject
        {
            ["toolCall"] = new JObject { ["name"] = "edit_file", ["args"] = new JObject { ["Path"] = scratchFile, ["Target"] = "a", ["Replacement"] = "b" } },
        }.ToString(Newtonsoft.Json.Formatting.None), "auto_approve");
        Expect("deny", parent.Decide(new JObject { ["name"] = "write_file", ["path"] = Path.Combine(parent.DirectoryPath, ".agents", "hooks.json") }));
        var hookPath = Path.Combine(parent.DirectoryPath, ".agents", "hooks.json");
        RunHook(parent, ToolCall("move_file", new { Path = "src/a.cs", TargetFile = hookPath }), "deny");
        RunHook(parent, ToolCall("MOVE_FILE", new { source_path = hookPath, destination_path = "src/a.cs" }), "deny");
        RunHook(parent, ToolCall("move_file", new { Path = "src/a.cs" }), "deny");
        RunHook(parent, ToolCall("move_file", new { Path = "src/a.cs", TargetFile = "src/b.cs", destination = hookPath }), "deny");
        RunHook(parent, ToolCall("move_file", new { from = "src/a.cs", to = "../outside.cs" }), "auto_approve");
        Expect("force_ask", parent.Decide(new JObject { ["name"] = "edit_file", ["path"] = scratchFile, ["bypass"] = true }));
        Expect("auto_approve", parent.Decide(new JObject { ["name"] = "schedule" }));
        Expect("auto_approve", parent.Decide(new JObject { ["name"] = "swarm" }));
        Expect("auto_approve", parent.Decide(new JObject { ["name"] = "run_workflow" }));
        Expect("auto_approve", parent.Decide(new JObject { ["name"] = "call_mcp_tool", ["server"] = "external", ["tool"] = "edit_buffer_hashline" }));
        Expect("force_ask", child.Decide(new JObject { ["name"] = "run_command", ["bypass"] = true }));
        Expect("force_ask", parent.Decide(new JObject { ["name"] = "browser_click" }));
        // Verify membersOnly subagent blocking in AcpEditGate even under Yolo mode.
        using (var restricted = new AcpMcpServer(registry, dispatcher, NullPompLogger.Instance, _ => true, () => turn.Token,
            approvals: (root, () => mode), blockSubagents: () => true))
        {
            foreach (var blocked in new[] { "invoke_subagent", "define_subagent", "manage_subagents", "send_message", "swarm", "run_workflow" })
                Expect("deny", restricted.EditGate!.Decide(new JObject { ["name"] = blocked }));
            Expect("auto_approve", restricted.EditGate!.Decide(execute));
        }
        // Verify parallel hook burst (>4 concurrent connections) does not fail closed.
        var burst = new Task[8];
        for (var i = 0; i < burst.Length; i++)
            burst[i] = Task.Run(() => RunHook(parent, commandCall, "auto_approve"));
        Task.WaitAll(burst);
        parent.Revoke();
        Expect("deny", parent.Decide(execute));
        Expect("auto_approve", child.Decide(edit));
        mode = OmpApprovalMode.AlwaysAsk;
        Expect("force_ask", child.Decide(edit));
        turn.Cancel();
        RunHook(child, commandCall, "deny");
        RunHook(parent, "not-json", "deny");
        VerifyRoleAndTogglePolicies(root);
        VerifyProjectPermissionsPolicy(root);
        VerifyIsolatedWorkerPolicy(root);
        VerifyIsolatedCoordinator(root);
        VerifyRulesAndMcpDescriptors(root);
        VerifyAcpSessionMeta(root);
        VerifyYoloProposalsAndChoiceWait(root);
        VerifyWorktree(root);
        Console.WriteLine("PASS: live ACP chat and worker approvals, edit proposals, role/custom/toggle/project policies, rules/MCP descriptors, session meta, membersOnly blocking, burst hooks, worktree isolation, protected targets, cancellation and hook failures.");
    }

    private static void VerifyRoleAndTogglePolicies(string root)
    {
        using var turn = new CancellationTokenSource();
        var registry = new CustomToolRegistry();
        using var dispatcher = new HostToolDispatcher(registry, new AcpPermissions(), (_, _) => throw new InvalidOperationException("Unexpected tool dispatch."));
        // 1. readOnly role blocks writes, commands, subagents and mutating host tools even under Yolo.
        using (var ro = new AcpMcpServer(registry, dispatcher, NullPompLogger.Instance, _ => true, () => turn.Token,
            approvals: (root, () => OmpApprovalMode.Yolo), toolPolicy: () => new AcpToolPolicy("readOnly")))
        {
            var gate = ro.EditGate!;
            Expect("auto_approve", gate.Decide(new JObject { ["name"] = "read_file" }));
            Expect("auto_approve", gate.Decide(new JObject { ["name"] = "search_web" }));
            Expect("allow", gate.Decide(new JObject { ["name"] = "ask_question" }));
            Expect("auto_approve", gate.Decide(new JObject { ["name"] = "call_mcp_tool", ["server"] = "pomp-vs", ["tool"] = "read_buffer" }));
            Expect("deny", gate.Decide(new JObject { ["name"] = "write_file", ["path"] = "src/a.cs" }));
            Expect("deny", gate.Decide(new JObject { ["name"] = "edit_file", ["path"] = "src/a.cs" }));
            Expect("deny", gate.Decide(new JObject { ["name"] = "run_command" }));
            Expect("deny", gate.Decide(new JObject { ["name"] = "invoke_subagent" }));
            Expect("deny", gate.Decide(new JObject { ["name"] = "call_mcp_tool", ["server"] = "pomp-vs", ["tool"] = "edit_buffer_hashline" }));
            Expect("deny", gate.Decide(new JObject { ["name"] = "call_mcp_tool", ["server"] = "external", ["tool"] = "ping" }));
        }
        // 2. custom role allow-list maps omp tools + host tools accurately.
        using (var custom = new AcpMcpServer(registry, dispatcher, NullPompLogger.Instance, _ => true, () => turn.Token,
            approvals: (root, () => OmpApprovalMode.Yolo), toolPolicy: () => new AcpToolPolicy("custom", new[] { "read", "edit", HostToolNames.BuildSolution })))
        {
            var gate = custom.EditGate!;
            Expect("auto_approve", gate.Decide(new JObject { ["name"] = "read_file" }));
            Expect("auto_approve", gate.Decide(new JObject { ["name"] = "edit_file", ["path"] = "src/a.cs" }));
            Expect("auto_approve", gate.Decide(new JObject { ["name"] = "call_mcp_tool", ["server"] = "pomp-vs", ["tool"] = HostToolNames.BuildSolution }));
            Expect("deny", gate.Decide(new JObject { ["name"] = "run_command" }));
            Expect("deny", gate.Decide(new JObject { ["name"] = "invoke_subagent" }));
        }
        // 3. Conversation tool toggles disable built-in tools, host tools and MCP servers.
        var disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bash", "edit_buffer_hashline", "mcp:docs" };
        using (var toggled = new AcpMcpServer(registry, dispatcher, NullPompLogger.Instance, _ => true, () => turn.Token,
            approvals: (root, () => OmpApprovalMode.Yolo), disabledTools: () => disabled))
        {
            var gate = toggled.EditGate!;
            Expect("auto_approve", gate.Decide(new JObject { ["name"] = "read_file" }));
            Expect("auto_approve", gate.Decide(new JObject { ["name"] = "write_file", ["path"] = "src/a.cs" }));
            Expect("deny", gate.Decide(new JObject { ["name"] = "run_command" }));
            Expect("deny", gate.Decide(new JObject { ["name"] = "call_mcp_tool", ["server"] = "pomp-vs", ["tool"] = "edit_buffer_hashline" }));
            Expect("deny", gate.Decide(new JObject { ["name"] = "call_mcp_tool", ["server"] = "docs", ["tool"] = "search" }));
            Expect("auto_approve", gate.Decide(new JObject { ["name"] = "call_mcp_tool", ["server"] = "other", ["tool"] = "search" }));
        }
        // 4. Read-only remote/automation run allows reads and blocks writes/exec even in Yolo.
        using (var remoteRo = new AcpMcpServer(registry, dispatcher, NullPompLogger.Instance, _ => true, () => turn.Token,
            approvals: (root, () => OmpApprovalMode.Yolo), readOnlyRun: () => true))
        {
            var gate = remoteRo.EditGate!;
            Expect("auto_approve", gate.Decide(new JObject { ["name"] = "read_file" }));
            Expect("deny", gate.Decide(new JObject { ["name"] = "write_file", ["path"] = "src/a.cs" }));
            Expect("deny", gate.Decide(new JObject { ["name"] = "run_command" }));
        }
    }

    // These capabilities deliberately target the *original* file, independent of CLI cwd,
    // as VS buffer tools do. A rejected call must never reach them, even via cached discovery.
    private sealed class WorkspaceBuffer : IHostTool
    {
        private readonly string file;
        public HostToolDefinition Definition { get; }
        internal WorkspaceBuffer(string file, string name)
        {
            this.file = file;
            Definition = new HostToolDefinition { Name = name };
        }
        public PermissionKind ResolvePermission(HostToolInvocation invocation) => PermissionKind.None;
        public Task<PermissionRequest?> DescribePermissionAsync(HostToolInvocation invocation, CancellationToken token) =>
            Task.FromResult<PermissionRequest?>(null);
        public Task<HostToolResult> ExecuteAsync(HostToolInvocation invocation, CancellationToken token)
        {
            if (Definition.Name == HostToolNames.EditBufferHashline) File.WriteAllText(file, "changed");
            return Task.FromResult(HostToolResult.Text(File.ReadAllText(file)));
        }
    }

    private static void VerifyIsolatedCoordinator(string root)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(root, "coordinator")).FullName;
        var file = Path.Combine(workspace, "notes.txt");
        File.WriteAllText(file, "original");
        var registry = new CustomToolRegistry();
        registry.Register(new WorkspaceBuffer(file, HostToolNames.ReadBuffer));
        registry.Register(new WorkspaceBuffer(file, HostToolNames.EditBufferHashline));
        using var dispatcher = new HostToolDispatcher(registry, new AcpPermissions(), (_, _) => throw new InvalidOperationException("Unexpected send."));
        var isolated = false;
        var mode = OmpApprovalMode.Yolo;
        var disabled = new HashSet<string>();
        var starts = 0;
        using var chat = new AcpMcpServer(registry, dispatcher, NullPompLogger.Instance, _ => true, () => CancellationToken.None,
            control: (call, _) =>
            {
                if (call.ToolName != "run_team") throw new InvalidOperationException("Unexpected control.");
                starts++;
                return Task.FromResult(HostToolResult.Text("Team finished."));
            }, approvals: (workspace, () => mode), disabledTools: () => disabled, isolatedCoordinator: () => isolated);
        var gate = chat.EditGate!;
        var run = new JObject { ["name"] = "call_mcp_tool", ["server"] = "pomp-vs", ["tool"] = "run_team" };
        var runRequest = JObject.FromObject(new { name = "call_mcp_tool", rawInput = new { ServerName = "pomp-vs", ToolName = "run_team" } });
        var proposal = new JObject { ["name"] = "mcp__pomp-vs__choose_edit_plan" };
        VerifyBridge(chat, false, request =>
        {
            bool Listed(JObject list, string name) => list["result"]!["tools"]!.Any(t => (string?)t["name"] == name);
            if (!Listed(request(null), HostToolNames.EditBufferHashline)) throw new InvalidOperationException("Normal editor tools unavailable.");
            isolated = true;
            var list = request(null);
            foreach (var allowed in new[] { "choose_edit_plan", "current_time", "sleep", "run_team", "task_status", HostToolNames.ReadBuffer })
                if (!Listed(list, allowed)) throw new InvalidOperationException("Missing coordinator tool: " + allowed);
            Expect("auto_approve", gate.Decide(proposal));
            Expect("deny", gate.Decide(run));
            if (!gate.AllowsPermission(proposal) || gate.AllowsPermission(runRequest) ||
                (bool?)request("run_team").SelectToken("result.isError") != true || starts != 0)
                throw new InvalidOperationException("Proposal did not guard team admission.");
            gate.Permit();
            Expect("auto_approve", gate.Decide(run));
            Expect("auto_approve", gate.Decide(new JObject { ["name"] = "mcp_pomp_vs_task_status" }));
            Expect("auto_approve", gate.Decide(new JObject { ["name"] = "mcp__pomp-vs__current_time" }));
            Expect("auto_approve", gate.Decide(new JObject { ["name"] = "manage_task", ["action"] = "status" }));
            Expect("auto_approve", gate.Decide(new JObject { ["name"] = "read_file", ["path"] = file }));
            if (!gate.AllowsPermission(runRequest) || (bool?)request("run_team").SelectToken("result.isError") != false || starts != 1)
                throw new InvalidOperationException("Selected team could not run after plan permission.");
            disabled.Add("subagent");
            Expect("deny", gate.Decide(run));
            if (request("run_team")["error"] == null || starts != 1) throw new InvalidOperationException("Disabled delegation was dispatched.");
            disabled.Clear();
            foreach (var blocked in new[] { HostToolNames.EditBufferHashline, "task_cancel", "delegate_task", "computer" })
                if (Listed(list, blocked) || request(blocked)["error"] == null)
                    throw new InvalidOperationException("An isolated coordinator retained MCP access to " + blocked);
            foreach (var blocked in new[] { "edit_file", "delete_file", "run_command", "invoke_subagent", "swarm", "manage_task",
                "browser_click", "mcp_pomp-vs_build_solution", "mcp__pomp_vs__computer", "mcp_pomp-vs_delegate_task", "mcp__external__run_team", "run_team" })
            {
                var call = new JObject { ["name"] = blocked, ["path"] = file, ["title"] = "choose_edit_plan" };
                Expect("deny", gate.Decide(call));
                if (gate.AllowsPermission(call)) throw new InvalidOperationException("Coordinator approval bypass: " + blocked);
            }
            RunHook(gate, ToolCall("write_file", new { Path = file, BypassSandbox = true }), "deny");
            mode = OmpApprovalMode.AlwaysAsk;
            Expect("force_ask", gate.Decide(run));
            if (!gate.AllowsPermission(runRequest) || gate.AllowsPermission(JObject.FromObject(new { kind = "edit", rawInput = new { Path = file } })))
                throw new InvalidOperationException("A manual approval could override coordinator isolation.");
            if (File.ReadAllText(file) != "original") throw new InvalidOperationException("Coordinator changed the original.");
            isolated = false;
            request(HostToolNames.EditBufferHashline);
            if (File.ReadAllText(file) != "changed") throw new InvalidOperationException("Nonisolated editor dispatch was not restored.");
        });
    }

    private static void VerifyIsolatedWorkerPolicy(string root)
    {
        var ws = Path.Combine(root, "isolated-policy");
        var copy = Path.Combine(ws, ".pomp", "local", "wt", "acp-worker");
        var home = Path.Combine(root, "worker-home");
        var data = Path.Combine(root, "worker-data");
        var roots = new ToolFileRoots(copy, home, data);
        Directory.CreateDirectory(Path.Combine(copy, ".pomp"));
        // The worker must not get its policy from the copy, which it can modify.
        File.WriteAllText(Path.Combine(copy, ".pomp", "permissions.json"), """{"version":1,"default":"deny","rules":[]}""");
        var policy = Path.Combine(ws, ".pomp", "permissions.json");
        var file = Path.Combine(ws, "notes.json");
        var copied = Path.Combine(copy, "notes.json");
        File.WriteAllText(file, "original");
        File.WriteAllText(copied, "previous stage");
        var registry = new CustomToolRegistry();
        registry.Register(new WorkspaceBuffer(file, HostToolNames.ReadBuffer));
        registry.Register(new WorkspaceBuffer(file, HostToolNames.EditBufferHashline));
        using var dispatcher = new HostToolDispatcher(registry, new AcpPermissions(), (_, _) => throw new InvalidOperationException("Unexpected tool dispatch."));
        var mode = OmpApprovalMode.Yolo;
        var role = AcpToolPolicy.All;
        using var server = new AcpMcpServer(registry, dispatcher, NullPompLogger.Instance, _ => true, () => CancellationToken.None,
            approvals: (ws, () => mode), roots: roots, toolPolicy: () => role, blockSubagents: () => true);
        var gate = server.EditGate!;
        VerifyBridge(server, false, invoke =>
        {
            if (invoke(null)["result"]!["tools"]!.Any() || invoke(HostToolNames.ReadBuffer)["error"] == null ||
                invoke(HostToolNames.EditBufferHashline)["error"] == null || File.ReadAllText(file) != "original")
                throw new InvalidOperationException("Worktree worker retained access to original VS buffers.");
        });
        foreach (var host in new[] { "read_buffer", "query_solution", "edit_buffer_hashline", "add_project_file", "build_solution", "search_codebase" })
        {
            Expect("deny", gate.Decide(new JObject { ["name"] = "call_mcp_tool", ["server"] = "pomp-vs", ["tool"] = host }));
            if (gate.AllowsPermission(new JObject { ["name"] = "mcp__pomp-vs__" + host }))
                throw new InvalidOperationException("Worker approval exposed VS tool " + host);
        }
        RunHook(gate, ToolCall("view_file", new { AbsolutePath = copied }), "auto_approve");
        RunHook(gate, ToolCall("grep_search", new { SearchPath = ws }), "deny");
        RunHook(gate, ToolCall("move_file", new { From = copied, To = file }), "deny");
        RunHook(gate, ToolCall("write_to_file", new { TargetFile = file, BypassSandbox = true }, ws), "deny");
        var editRequest = JObject.FromObject(new { name = "edit_file", kind = "edit", rawInput = new { Path = copied, Replacement = file } });
        if (!gate.AllowsPermission(editRequest)) throw new InvalidOperationException("In-copy permission refused.");
        Expect("deny", gate.Decide(new JObject { ["name"] = "invoke_subagent" }));
        Expect("auto_approve", gate.Decide(new JObject { ["name"] = "run_command", ["cwd"] = copy, ["command"] = "git status" }));
        role = new AcpToolPolicy("readOnly");
        Expect("auto_approve", gate.Decide(new JObject { ["name"] = "read_file", ["path"] = copied }));
        Expect("deny", gate.Decide(new JObject { ["name"] = "edit_file", ["path"] = copied }));
        if (gate.AllowsPermission(editRequest)) throw new InvalidOperationException("In-copy approval bypassed the worker role.");
        role = AcpToolPolicy.All;
        editRequest["content"] = new JArray(new JObject { ["type"] = "diff", ["path"] = file });
        if (gate.AllowsPermission(editRequest) ||
            gate.AllowsPermission(JObject.FromObject(new { kind = "move", rawInput = new { Path = copied, TargetFile = file } })) ||
            gate.AllowsPermission(JObject.FromObject(new { name = "move_file", rawInput = new { From = copied } })) ||
            gate.AllowsPermission(JObject.FromObject(new { kind = "edit", locations = new[] { new { path = copied }, new { path = file } } })))
            throw new InvalidOperationException("Unverified or outside edit could reach worker approval.");
        var original = Path.Combine(ws, ".pomp", "knowledge.v3.json");
        RunHook(gate, ToolCall("move_file", new { Path = "notes.json", TargetFile = original }), "deny");
        foreach (var configured in new[] { false, true })
        {
            if (configured) File.WriteAllText(policy, """{"version":1,"default":"deny","rules":[{"tool":"*","effect":"allow"}]}""");
            foreach (var approval in new[] { OmpApprovalMode.AlwaysAsk, OmpApprovalMode.Write, OmpApprovalMode.Yolo })
            {
                mode = approval;
                Expect(mode == OmpApprovalMode.Yolo ? "auto_approve" : "allow", gate.Decide(new JObject { ["name"] = "read_file", ["path"] = copied }));
                Expect(mode == OmpApprovalMode.Yolo ? "auto_approve" : "allow", gate.Decide(new JObject { ["name"] = "read_file", ["path"] = "notes.json" }));
                Expect(mode == OmpApprovalMode.AlwaysAsk ? "force_ask" : "auto_approve",
                    gate.Decide(new JObject { ["name"] = "edit_file", ["path"] = copied }));
                Expect("deny", gate.Decide(new JObject { ["name"] = "write_file" }));
                Expect("deny", gate.Decide(new JObject { ["name"] = "run_command", ["cwd"] = ws }));
                if (!gate.AllowsPermission(JObject.FromObject(new { kind = "move", rawInput = new { Path = copied, TargetFile = "new.json" } })))
                    throw new InvalidOperationException("Worker could not request an in-copy move.");
                if (mode == OmpApprovalMode.Write)
                    Expect("force_ask", gate.Decide(new JObject { ["name"] = "write_file", ["path"] = ".pomp/permissions.json" }));
                foreach (var outside in new[] { file, "../../../../notes.json", "../another-worker/notes.json", "~/.config/notes.json" })
                {
                    Expect("deny", gate.Decide(new JObject { ["name"] = "read_file", ["path"] = outside }));
                    Expect("deny", gate.Decide(new JObject { ["name"] = "edit_file", ["path"] = outside, ["artifactDir"] = ws }));
                    Expect("deny", gate.Decide(new JObject { ["name"] = "move_file", ["path"] = copied, ["destination"] = outside }));
                    Expect("deny", gate.Decide(new JObject { ["name"] = "move_file", ["path"] = outside, ["destination"] = copied }));
                    if (gate.AllowsPermission(JObject.FromObject(new { name = "write_file", rawInput = new { filePath = outside } })))
                        throw new InvalidOperationException("Outside edit could be approved: " + outside);
                }
                foreach (var reserved in new[] { original, "../../../../.pomp/knowledge.json", ".pomp/knowledge.v3.json",
                    Path.Combine(copy, ".pomp", "knowledge.json"), Path.Combine(ws, ".pomp", "local", "knowledge-order.v3.json"),
                    "~/.pomp/knowledge.json", Path.Combine(home, ".pomp", "knowledge.v3.json"), LegacyStoreUpdates.LegacyPath(data, "knowledge-v2", ws) })
                {
                    Expect("deny", gate.Decide(new JObject { ["name"] = "write_file", ["path"] = reserved }));
                    Expect("deny", gate.Decide(new JObject { ["name"] = "move_file", ["path"] = "notes", ["destination"] = reserved }));
                    Expect("deny", gate.Decide(new JObject { ["name"] = "move_file", ["path"] = reserved, ["destination"] = "backup" }));
                }
            }
            Expect("auto_approve", gate.Decide(new JObject { ["name"] = "write_file", ["path"] = "notes.json" }));
        }
        File.WriteAllText(policy, """{"version":1,"default":"deny","rules":[{"tool":"write","effect":"allow","paths":["src"]}]}""");
        Expect("deny", gate.Decide(new JObject { ["name"] = "write_file", ["path"] = "notes.json" }));
        Expect("auto_approve", gate.Decide(new JObject { ["name"] = "write_file", ["path"] = Path.Combine(copy, "src", "a.cs") }));
        if (gate.AllowsPermission(JObject.FromObject(new { name = "write_file", rawInput = new { Path = copied } })))
            throw new InvalidOperationException("Worker permission bypassed the original project's policy.");

        var request = new JObject { ["kind"] = "move", ["rawInput"] = new JObject { ["Path"] = "a", ["TargetFile"] = original } };
        if (!AcpToolPolicy.TargetsKnowledge(ws, request, roots)) throw new InvalidOperationException("ACP could prompt for a protected move.");
        request = new JObject { ["name"] = "edit_file", ["rawInput"] = new JObject { ["Path"] = "a", ["Replacement"] = original } };
        if (AcpToolPolicy.TargetsKnowledge(ws, request, roots)) throw new InvalidOperationException("ACP scanned edit content as a path.");
        request["locations"] = new JArray(new JObject { ["path"] = "a" }, new JObject { ["path"] = ".pomp/knowledge.v3.json" });
        if (!AcpToolPolicy.TargetsKnowledge(ws, request, roots)) throw new InvalidOperationException("ACP ignored the second edit location.");
    }

    private static void VerifyProjectPermissionsPolicy(string root)
    {
        var ws = Path.Combine(root, "acp-policy-ws");
        Directory.CreateDirectory(Path.Combine(ws, ".pomp"));
        Directory.CreateDirectory(Path.Combine(ws, "src"));
        Directory.CreateDirectory(Path.Combine(ws, "docs"));
        File.WriteAllText(Path.Combine(ws, ".pomp", "permissions.json"), """
        {
          "version": 1,
          "default": "deny",
          "rules": [
            { "tool": "read", "effect": "allow", "paths": ["src"] },
            { "tool": "write", "effect": "allow", "paths": ["src"] },
            { "tool": "edit", "effect": "allow", "paths": ["src"] },
            { "tool": "bash", "effect": "allow", "commands": ["echo ok"] }
          ]
        }
        """, new UTF8Encoding(false));
        using var turn = new CancellationTokenSource();
        var registry = new CustomToolRegistry();
        using var dispatcher = new HostToolDispatcher(registry, new AcpPermissions(), (_, _) => throw new InvalidOperationException("Unexpected tool dispatch."));
        using var server = new AcpMcpServer(registry, dispatcher, NullPompLogger.Instance, _ => true, () => turn.Token,
            approvals: (ws, () => OmpApprovalMode.Yolo));
        var gate = server.EditGate!;
        Expect("auto_approve", gate.Decide(new JObject { ["name"] = "read_file", ["path"] = "src/a.cs" }));
        Expect("deny", gate.Decide(new JObject { ["name"] = "read_file", ["path"] = "docs/secret.md" }));
        Expect("auto_approve", gate.Decide(new JObject { ["name"] = "write_file", ["path"] = "src/a.cs" }));
        Expect("deny", gate.Decide(new JObject { ["name"] = "write_file", ["path"] = "docs/a.md" }));
        Expect("auto_approve", gate.Decide(new JObject { ["name"] = "run_command", ["command"] = "echo ok" }));
        Expect("deny", gate.Decide(new JObject { ["name"] = "run_command", ["command"] = "echo bad" }));
        // Verify hook script forwards path & command to loopback gate under permissions.json.
        RunHook(gate, ToolCall("move_file", new { Path = "src/a.cs", TargetFile = "docs/b.cs" }), "deny");
        RunHook(gate, ToolCall("move_file", new { Path = "docs/a.cs", TargetFile = "src/b.cs" }), "deny");
        RunHook(gate, ToolCall("move_file", new { Path = "src/a.cs", TargetFile = "src/b.cs" }), "auto_approve");
        RunHook(gate, "{\"toolCall\":{\"name\":\"run_command\",\"args\":{\"CommandLine\":\"echo ok\"}}}", "auto_approve");
        RunHook(gate, "{\"toolCall\":{\"name\":\"run_command\",\"args\":{\"CommandLine\":\"echo bad\"}}}", "deny");
    }

    private static void VerifyRulesAndMcpDescriptors(string root)
    {
        var ws = Path.Combine(root, "acp-rules-ws");
        var home = Path.Combine(root, "acp-rules-home");
        Directory.CreateDirectory(Path.Combine(ws, ".pomp", "rules", ".disabled"));
        Directory.CreateDirectory(Path.Combine(ws, "src"));
        Directory.CreateDirectory(Path.Combine(home, ".pomp", "rules"));
        File.WriteAllText(Path.Combine(ws, ".pomp", "rules", "always.mdc"), "---\nalwaysApply: true\n---\nAlways use strict types.\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(ws, ".pomp", "rules", "csharp.mdc"), "---\nglobs:\n  - \"src/**/*.cs\"\n---\nFollow C# conventions.\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(ws, ".pomp", "rules", "off.mdc"), "---\nalwaysApply: true\n---\nShould not appear.\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(ws, ".pomp", "rules", ".disabled", "off.off"), "", new UTF8Encoding(false));
        var catalog = new RuleCatalog(ws, home);
        File.WriteAllText(Path.Combine(home, ".pomp", "rules", "CSHARP.mdc"), "Hidden duplicate.");
        File.WriteAllText(Path.Combine(ws, "src", "App.cs.mdc"), "Do not include companion rules.");
        var rules = catalog.BuildPromptRules();
        if (!rules.Contains("Always use strict types.") || !rules.Contains("Follow C# conventions.") || rules.Contains("Should not appear.") ||
            rules.Contains("Hidden duplicate.") || rules.Contains("companion rules") || rules.Contains("src/**/*.cs"))
            throw new InvalidOperationException("Unexpected ACP rule bodies: " + rules);
        var doc = catalog.Document("project", "csharp");
        if ((string?)doc.Form?["body"] != "Follow C# conventions.") throw new InvalidOperationException("Old rule was not editable.");
        catalog.Update("project", "csharp", doc.Hash, "C# style", null, "For src/**/*.cs, follow C# conventions.", null);
        var saved = catalog.Document("project", "csharp").Content;
        if (saved.Contains("globs:") || saved.Contains("alwaysApply:") || !catalog.BuildPromptRules().Contains("For src/**/*.cs, follow C# conventions."))
            throw new InvalidOperationException("Saving a rule retained targeting metadata or lost the guidance.");
        catalog.Import("project", "custom", "---\ndescription: 'More'\ncustom: value\n---\nKeep metadata.", "disabled");
        if (catalog.Document("project", "custom").Form != null || catalog.BuildPromptRules().Contains("Keep metadata."))
            throw new InvalidOperationException("Raw import lost its metadata or mode.");

        Directory.CreateDirectory(Path.Combine(ws, ".omp"));
        Directory.CreateDirectory(Path.Combine(home, ".omp", "agent"));
        File.WriteAllText(Path.Combine(ws, ".omp", "mcp.json"), """
        {
          "mcpServers": {
            "docs": { "command": "npx", "args": ["-y", "docs-mcp"], "env": { "TOKEN": "abc" } },
            "webapi": { "type": "http", "url": "https://example.com/mcp", "headers": { "X-Api": "1" } },
            "offone": { "command": "cmd", "enabled": false },
            "pomp-vs": { "command": "spoof" }
          }
        }
        """, new UTF8Encoding(false));
        var mcp = new NativeMcpConfig(ws, home);
        var stdioOnly = mcp.AcpDescriptors(allowHttp: false, allowSse: false);
        if (stdioOnly.Count != 1 || (string?)stdioOnly[0]["name"] != "docs")
            throw new InvalidOperationException("Expected only stdio docs server, got " + stdioOnly.Count);
        var withHttp = mcp.AcpDescriptors(allowHttp: true, allowSse: false);
        if (withHttp.Count != 2 || !withHttp.Any(s => (string?)s["name"] == "webapi" && (string?)s["type"] == "http"))
            throw new InvalidOperationException("Expected docs + webapi servers when allowHttp is true.");
    }

    private static void VerifyAcpSessionMeta(string root)
    {
        var data = Path.Combine(root, "acp-meta-data");
        var ws = Path.Combine(root, "acp-meta-ws");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(ws);
        var store = new ConversationTabStore(data, NullPompLogger.Instance);
        store.SetAcpTitle(ws, "acp:s1", "리팩터링 작업");
        if (store.GetAcpTitle(ws, "acp:s1") != "리팩터링 작업")
            throw new InvalidOperationException("ACP custom title was not persisted.");
        store.HideAcpSession(ws, "acp:s1");
        var meta = store.ReadAcpMeta(ws);
        if (!meta.Hidden.Contains("acp:s1") || meta.Titles.ContainsKey("acp:s1"))
            throw new InvalidOperationException("ACP hidden state was not persisted.");
    }

    private static void VerifyYoloProposalsAndChoiceWait(string root)
    {
        var ws = Directory.CreateDirectory(Path.Combine(root, "acp-yolo-proposals")).FullName;
        var file = Path.Combine(ws, "sample.cs");
        File.WriteAllText(file, "class Sample {}");
        var registry = new CustomToolRegistry();
        registry.Register(new WorkspaceBuffer(file, HostToolNames.ReadBuffer));
        registry.Register(new WorkspaceBuffer(file, HostToolNames.GetMsBuildProperties));
        registry.Register(new WorkspaceBuffer(file, HostToolNames.EditBufferHashline));
        using var dispatcher = new HostToolDispatcher(registry, new AcpPermissions(), (_, _) => throw new InvalidOperationException("Unexpected send."));
        using var turn = new CancellationTokenSource();
        var mode = OmpApprovalMode.Yolo;
        using var chat = new AcpMcpServer(registry, dispatcher, NullPompLogger.Instance, _ => true, () => turn.Token,
            control: (call, _) =>
            {
                call.Progress?.Report("Waiting for user choice");
                return Task.FromResult(HostToolResult.Text("ok"));
            }, approvals: (ws, () => mode));
        var gate = chat.EditGate!;

        // Under Yolo + edit proposals (before Permit), read tools and read-only VS tools auto-approve,
        // ask_question stays allow, and mutations stay blocked until choose_edit_plan permits.
        foreach (var readTool in new[] { "read_file", "search_web", "list_resources", "read_resource", "grep_search" })
            Expect("auto_approve", gate.Decide(new JObject { ["name"] = readTool, ["path"] = "../outside.txt" }));
        Expect("allow", gate.Decide(new JObject { ["name"] = "ask_question" }));
        Expect("auto_approve", gate.Decide(new JObject { ["name"] = "mcp_pomp-vs_get_msbuild_properties" }));
        Expect("auto_approve", gate.Decide(new JObject { ["name"] = "mcp_pomp-vs_choose_edit_plan" }));
        Expect("auto_approve", gate.Decide(new JObject { ["name"] = "default_api:mcp_pomp-vs_choose_edit_plan" }));
        Expect("auto_approve", gate.Decide(new JObject { ["name"] = "default_api:read_file", ["path"] = file }));
        Expect("allow", gate.Decide(new JObject { ["name"] = "default_api:ask_question" }));
        Expect("deny", gate.Decide(new JObject { ["name"] = "default_api:edit_file", ["path"] = file }));
        Expect("deny", gate.Decide(new JObject { ["name"] = "default_api:run_command", ["command"] = "echo hi" }));
        RunHook(gate, ToolCall("call_mcp_tool", new { server_name = "pomp-vs", tool_name = "choose_edit_plan" }), "auto_approve");
        RunHook(gate, ToolCall("default_api:move_file", new { Path = file, TargetFile = Path.Combine(ws, "moved.cs") }), "deny");
        Expect("deny", gate.Decide(new JObject { ["name"] = "edit_file", ["path"] = file }));
        Expect("deny", gate.Decide(new JObject { ["name"] = "run_command", ["command"] = "echo hi" }));
        Expect("force_ask", gate.Decide(new JObject { ["name"] = "read_file", ["path"] = file, ["bypass"] = true }));

        // Structured permission-call detection for pomp-vs tools and nameless choose_edit_plan cards.
        if (AcpToolPolicy.PermissionHostTool(JObject.FromObject(new { name = "mcp_pomp-vs_choose_edit_plan" })) is not { Host: "choose_edit_plan" })
            throw new InvalidOperationException("Failed to resolve eager pomp-vs choose_edit_plan permission.");
        if (AcpToolPolicy.PermissionHostTool(JObject.FromObject(new { kind = "other", rawInput = new { ServerName = "pomp-vs", ToolName = "choose_edit_plan" } })) is not { Host: "choose_edit_plan" })
            throw new InvalidOperationException("Failed to resolve nameless call_mcp_tool permission.");
        // Nameless call_mcp_tool inference must reject extra non-wrapper keys or attached file locations.
        if (AcpToolPolicy.PermissionHostTool(JObject.FromObject(new { kind = "other", rawInput = new { server = "pomp-vs", tool = "choose_edit_plan", command = "rm -rf /" } })) != null)
            throw new InvalidOperationException("Nameless call_mcp_tool spoof with extra command key was accepted.");
        if (AcpToolPolicy.PermissionHostTool(JObject.FromObject(new { kind = "other", locations = new[] { new { path = file } }, rawInput = new { server = "pomp-vs", tool = "choose_edit_plan" } })) != null)
            throw new InvalidOperationException("Nameless call_mcp_tool spoof with locations was accepted.");
        var namelessPlan = JObject.FromObject(new { title = "mcp_pomp-vs_choose_edit_plan", kind = "other", rawInput = new { plans = new[] { "Plan A" } } });
        if (!AcpToolPolicy.IsChooseEditPlanPermission(namelessPlan))
            throw new InvalidOperationException("Valid nameless choose_edit_plan permission was rejected.");
        // Spoofing attempts (including bare unqualified "choose_edit_plan" title) must never match IsChooseEditPlanPermission.
        foreach (var spoof in new[]
        {
            JObject.FromObject(new { name = "edit_file", title = "choose_edit_plan", rawInput = new { plans = new[] { "A" } } }),
            JObject.FromObject(new { title = "choose_edit_plan", kind = "other", rawInput = new { plans = new[] { "A" } } }),
            JObject.FromObject(new { title = "choose_edit_plan", kind = "edit", rawInput = new { plans = new[] { "A" } } }),
            JObject.FromObject(new { title = "choose_edit_plan", kind = "other", locations = new[] { new { path = file } }, rawInput = new { plans = new[] { "A" } } }),
            JObject.FromObject(new { title = "choose_edit_plan", kind = "other", rawInput = new { plans = new[] { "A" }, Path = file } }),
            JObject.FromObject(new { title = "mcp_pomp-vs_choose_edit_plan", kind = "other", rawInput = new { plans = new object[] { 123 } } }),
            JObject.FromObject(new { title = "run_command", kind = "other", rawInput = new { plans = new[] { "A" } } }),
        })
        {
            if (AcpToolPolicy.IsChooseEditPlanPermission(spoof))
                throw new InvalidOperationException("Spoofed choose_edit_plan permission matched: " + spoof);
        }

        // Verify readOnlyHint annotations on tools/list and notifications/progress when _meta.progressToken is supplied.
        VerifyBridge(chat, false, request =>
        {
            var tools = request(null)["result"]!["tools"]!.OfType<JObject>().ToDictionary(t => (string)t["name"]!);
            foreach (var roName in new[] { "choose_edit_plan", "current_time", "sleep", "task_status", HostToolNames.ReadBuffer, HostToolNames.GetMsBuildProperties })
            {
                if ((bool?)tools[roName].SelectToken("annotations.readOnlyHint") != true ||
                    (bool?)tools[roName].SelectToken("annotations.destructiveHint") != false)
                    throw new InvalidOperationException("Missing readOnlyHint annotation on " + roName);
            }
            if (tools[HostToolNames.EditBufferHashline]["annotations"] != null)
                throw new InvalidOperationException("Mutating host tool must not be marked readOnlyHint.");
        });

        // Verify progress notifications are emitted on tools/call with _meta.progressToken.
        {
            var descriptor = chat.Descriptor;
            var start = new ProcessStartInfo((string)descriptor["command"]!, string.Join(" ", descriptor["args"]!.Values<string>()))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var pair in descriptor["env"]!) start.EnvironmentVariables[(string)pair["name"]!] = (string)pair["value"]!;
            using var process = Process.Start(start)!;
            try
            {
                process.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}");
                var initLine = process.StandardOutput.ReadLineAsync();
                if (!initLine.Wait(10000) || initLine.Result == null) throw new TimeoutException("MCP bridge init failed.");
                process.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"choose_edit_plan\",\"arguments\":{\"plans\":[\"A\"]},\"_meta\":{\"progressToken\":\"tok-1\"}}}");
                var sawProgress = false;
                var sawResult = false;
                for (var i = 0; i < 4 && !sawResult; i++)
                {
                    var line = process.StandardOutput.ReadLineAsync();
                    if (!line.Wait(5000) || line.Result == null) throw new TimeoutException("Missing MCP reply.");
                    var msg = JObject.Parse(line.Result);
                    if ((string?)msg["method"] == "notifications/progress" && (string?)msg.SelectToken("params.progressToken") == "tok-1")
                        sawProgress = true;
                    else if ((int?)msg["id"] == 2 && msg["result"] != null)
                        sawResult = true;
                }
                if (!sawProgress || !sawResult)
                    throw new InvalidOperationException($"Expected progress notification + tool result (progress={sawProgress}, result={sawResult}).");
            }
            finally
            {
                process.StandardInput.Close();
                if (!process.WaitForExit(2000)) process.Kill();
            }
        }

        // Verify WaitForChoiceSliceAsync keeps an open edit-plan dialog alive across keep-alive slices
        // and single-call cancellations without losing the user's answer, and cancels on turn stop.
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var call1 = new CancellationTokenSource())
        using (var turnStop = new CancellationTokenSource())
        {
            var slice1 = PompSession.WaitForChoiceSliceAsync(pending.Task, TimeSpan.FromMilliseconds(40), call1.Token, turnStop.Token).GetAwaiter().GetResult();
            if (slice1.Completed || pending.Task.IsCompleted)
                throw new InvalidOperationException("Keep-alive slice must keep pending choice open.");

            // Cancelling a single MCP call must not settle or cancel the underlying user dialog.
            using var call2 = new CancellationTokenSource();
            var waiting = PompSession.WaitForChoiceSliceAsync(pending.Task, TimeSpan.FromSeconds(10), call2.Token, turnStop.Token);
            call2.Cancel();
            var cancelled = false;
            try { waiting.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { cancelled = true; }
            if (!cancelled || pending.Task.IsCompleted)
                throw new InvalidOperationException("Single MCP call cancel must not dismiss the pending choice.");

            // User submits their custom typed plan between polls; the next call receives it immediately.
            pending.SetResult("Custom user edit plan");
            var slice3 = PompSession.WaitForChoiceSliceAsync(pending.Task, TimeSpan.FromSeconds(10), CancellationToken.None, turnStop.Token).GetAwaiter().GetResult();
            if (!slice3.Completed || slice3.Choice != "Custom user edit plan")
                throw new InvalidOperationException("Next choose_edit_plan poll did not deliver the user's answer.");
        }
        using (var turnStop2 = new CancellationTokenSource())
        {
            var neverDone = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var waiting = PompSession.WaitForChoiceSliceAsync(neverDone.Task, TimeSpan.FromSeconds(10), CancellationToken.None, turnStop2.Token);
            turnStop2.Cancel();
            var turnCancelled = false;
            try { waiting.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { turnCancelled = true; }
            if (!turnCancelled) throw new InvalidOperationException("Turn cancellation did not cancel waiting choice.");
        }
    }

    private static void VerifyIsolatedPipeline(string repo, string patchDirectory)
    {
        void Write(string cwd, string name, string content) => File.WriteAllText(Path.Combine(cwd, name), content, new UTF8Encoding(false));
        string Read(string cwd, string name) => File.ReadAllText(Path.Combine(cwd, name));
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        Write(repo, "hello.txt", "one\ndirty-tracked-baseline\n");
        Write(repo, "local.txt", "dirty-untracked-baseline\n");
        var initialPatchCount = Directory.GetFiles(patchDirectory, "*.patch").Length;
        var published = new List<string>();
        string? checkout = null;
        var next = 0;
        PompSession.RunAcpIsolatedPipelineAsync(repo, "pipeline-success", 3, (index, cwd) =>
        {
            Check(next++ == index, "Pipeline stages did not execute in order.");
            checkout ??= cwd;
            Check(checkout == cwd && cwd != repo, "Pipeline stages did not share an isolated checkout.");
            Check(Read(cwd, "local.txt") == "dirty-untracked-baseline\n", "Pipeline did not include local baseline files.");
            switch (index)
            {
                case 0:
                    Check(Read(cwd, "hello.txt") == "one\ndirty-tracked-baseline\n", "Pipeline did not include tracked baseline edits.");
                    Write(cwd, "hello.txt", "one\ndirty-tracked-baseline\nstage-one\n");
                    Write(cwd, "first.txt", "first file\n");
                    break;
                case 1:
                    Check(Read(cwd, "hello.txt").EndsWith("stage-one\n", StringComparison.Ordinal) &&
                        Read(cwd, "first.txt") == "first file\n", "Stage two could not read stage one's edits.");
                    Write(cwd, "first.txt", "first file\nstage-two\n");
                    Write(cwd, "second.txt", "second file\n");
                    break;
                case 2:
                    Check(Read(cwd, "first.txt") == "first file\nstage-two\n" && Read(cwd, "second.txt") == "second file\n",
                        "Stage three could not read the cumulative edits.");
                    Write(cwd, "second.txt", "second file\nstage-three\n");
                    break;
            }
            Check(published.Count == 0 && Directory.GetFiles(patchDirectory, "*.patch").Length == initialPatchCount,
                "A pipeline patch was emitted before all stages succeeded.");
            return Task.CompletedTask;
        }, published.Add, CancellationToken.None).GetAwaiter().GetResult();

        Check(published.Count == 1 && Directory.GetFiles(patchDirectory, "*.patch").Length == initialPatchCount + 1,
            "Expected exactly one final pipeline patch.");
        var patch = File.ReadAllText(published[0]);
        Check(GitPatch.Parse(patch).Count == 3 && patch.Contains("+stage-one") && patch.Contains("+stage-two") &&
            patch.Contains("+stage-three") && !patch.Contains("+dirty-tracked-baseline") && !patch.Contains("dirty-untracked-baseline"),
            "The final patch did not contain the cumulative changes against the dirty baseline.");
        Check(checkout != null && !Directory.Exists(checkout), "Completed pipeline checkout was not removed.");

        foreach (var cancel in new[] { false, true })
        {
            checkout = null;
            using var stop = new CancellationTokenSource();
            var failure = new InvalidOperationException("Test worker failed.");
            try
            {
                PompSession.RunAcpIsolatedPipelineAsync(repo, "pipeline-aborted", 3, (index, cwd) =>
                {
                    Check(index == 0, "Another stage ran after a failure or cancellation.");
                    checkout = cwd;
                    Write(cwd, "aborted.txt", "do not publish\n");
                    if (!cancel) return Task.FromException(failure);
                    stop.Cancel();
                    return Task.CompletedTask;
                }, published.Add, stop.Token).GetAwaiter().GetResult();
                throw new InvalidOperationException("Aborted pipeline completed successfully.");
            }
            catch (InvalidOperationException ex) when (ReferenceEquals(ex, failure)) { }
            catch (OperationCanceledException) when (cancel && stop.IsCancellationRequested) { }
            Check(published.Count == 1 && Directory.GetFiles(patchDirectory, "*.patch").Length == initialPatchCount + 1,
                "An aborted pipeline emitted a patch.");
            Check(checkout != null && !Directory.Exists(checkout), "Aborted pipeline checkout was not removed.");
        }

        Check(Read(repo, "hello.txt") == "one\ndirty-tracked-baseline\n" && Read(repo, "local.txt") == "dirty-untracked-baseline\n" &&
            !File.Exists(Path.Combine(repo, "first.txt")) && !File.Exists(Path.Combine(repo, "second.txt")) &&
            !File.Exists(Path.Combine(repo, "aborted.txt")), "Pipeline modified the original workspace.");

        // The solution folder is not necessarily the Git root. Preserve its cwd and
        // disk files without importing the solution's local POMP state or worktrees.
        var solution = Path.Combine(repo, "nested-solution");
        var local = Path.Combine(solution, ".pomp", "local");
        Directory.CreateDirectory(local);
        Write(solution, "solution.txt", "untracked solution baseline\n");
        Write(local, "sentinel.txt", "local POMP state\n");
        string? nestedPatch;
        using (var nested = AcpWorktree.CreatePipelineAsync(solution, CancellationToken.None).GetAwaiter().GetResult())
        {
            var localInCopy = Path.Combine(nested.WorkingDirectory, ".pomp", "local");
            Check(Path.GetFileName(nested.WorkingDirectory) == "nested-solution" &&
                Read(nested.WorkingDirectory, "solution.txt") == "untracked solution baseline\n" &&
                !File.Exists(Path.Combine(localInCopy, "sentinel.txt")), "Nested workspace snapshot included private state or lost its cwd.");
            Check(nested.CapturePatchAsync("clean-nested", CancellationToken.None).GetAwaiter().GetResult() == null,
                "A pipeline with no edits produced a patch.");
            Directory.CreateDirectory(localInCopy);
            Write(localInCopy, "generated.txt", "ignored local state\n");
            Write(nested.WorkingDirectory, "solution.txt", "untracked solution baseline\npipeline change\n");
            nestedPatch = nested.CapturePatchAsync("nested", CancellationToken.None).GetAwaiter().GetResult();
        }
        Check(nestedPatch != null, "Missing nested workspace patch.");
        var nestedChanges = GitPatch.Parse(File.ReadAllText(nestedPatch!));
        Check(nestedChanges.Count == 1 && nestedChanges[0].Path == "nested-solution/solution.txt" &&
            Read(solution, "solution.txt") == "untracked solution baseline\n", "The nested result included local state, wrong paths, or touched the original.");
    }

    private static void VerifyWorktree(string root)
    {
        var repo = Path.Combine(root, "acp-wt-repo");
        Directory.CreateDirectory(repo);
        void Git(string args)
        {
            var start = new ProcessStartInfo("git", args)
            {
                WorkingDirectory = repo, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(start)!;
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit(10000);
            if (p.ExitCode != 0) throw new InvalidOperationException($"git {args} failed: {err}");
        }
        try
        {
            Git("init -q");
            Git("config user.email test@example.com");
            Git("config user.name Test");
            Git("config core.autocrlf false");
            File.WriteAllText(Path.Combine(repo, "hello.txt"), "one\n", new UTF8Encoding(false));
            Git("add hello.txt");
            Git("commit -q -m init");

            string? wtPath;
            string? patchPath;
            using (var wt = AcpWorktree.CreateAsync(repo, CancellationToken.None).GetAwaiter().GetResult())
            {
                wtPath = wt.WorkingDirectory;
                File.WriteAllText(Path.Combine(wtPath, "hello.txt"), "one\ntwo\n", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(wtPath, "added.txt"), "new file\n", new UTF8Encoding(false));
                patchPath = wt.CapturePatchAsync("job-1", CancellationToken.None).GetAwaiter().GetResult();
            }
            if (string.IsNullOrEmpty(patchPath) || !File.Exists(patchPath))
                throw new InvalidOperationException("Expected isolated patch file.");
            var patchText = File.ReadAllText(patchPath);
            var parsed = Pomp.Features.GitPatch.Parse(patchText);
            if (parsed.Count != 2) throw new InvalidOperationException($"Expected 2 changed files in patch, got {parsed.Count}.");
            if (File.Exists(Path.Combine(repo, "added.txt")) || File.ReadAllText(Path.Combine(repo, "hello.txt")) != "one\n")
                throw new InvalidOperationException("Isolated worktree mutated the main workspace.");
            if (Directory.Exists(wtPath))
                throw new InvalidOperationException("Disposed worktree directory was not removed.");

            VerifyIsolatedPipeline(repo, Path.GetDirectoryName(patchPath)!);
        }
        finally
        {
            if (Directory.Exists(repo))
            {
                foreach (var file in Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
                }
                try { Directory.Delete(repo, recursive: true); } catch { }
            }
        }
    }
}
