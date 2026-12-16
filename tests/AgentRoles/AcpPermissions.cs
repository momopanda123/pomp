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
    private static void VerifyBridge(AcpMcpServer server, bool useHookKey)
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
        VerifyRulesAndMcpDescriptors(root);
        VerifyAcpSessionMeta(root);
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
            Expect("allow", gate.Decide(new JObject { ["name"] = "read_file" }));
            Expect("allow", gate.Decide(new JObject { ["name"] = "search_web" }));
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
            Expect("allow", gate.Decide(new JObject { ["name"] = "read_file" }));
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
            Expect("allow", gate.Decide(new JObject { ["name"] = "read_file" }));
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
            Expect("allow", gate.Decide(new JObject { ["name"] = "read_file" }));
            Expect("deny", gate.Decide(new JObject { ["name"] = "write_file", ["path"] = "src/a.cs" }));
            Expect("deny", gate.Decide(new JObject { ["name"] = "run_command" }));
        }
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
        Expect("allow", gate.Decide(new JObject { ["name"] = "read_file", ["path"] = "src/a.cs" }));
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
        var rulesCs = catalog.BuildPromptRules(Path.Combine(ws, "src", "App.cs"));
        if (!rulesCs.Contains("Always use strict types.") || !rulesCs.Contains("Follow C# conventions.") || rulesCs.Contains("Should not appear."))
            throw new InvalidOperationException("Unexpected ACP rules output for C# file: " + rulesCs);
        var rulesMd = catalog.BuildPromptRules(Path.Combine(ws, "README.md"));
        if (!rulesMd.Contains("Always use strict types.") || rulesMd.Contains("Follow C# conventions."))
            throw new InvalidOperationException("Glob rule leaked to non-matching file: " + rulesMd);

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
