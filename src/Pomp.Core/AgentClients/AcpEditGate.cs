using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Internal;
using Pomp.Permissions;
using Pomp.Protocol;
using Pomp.Tools;

namespace Pomp.AgentClients
{
    // agy reads hooks from each --add-dir. Do not change the user's workspace, CLI profile or grants.
    internal sealed class AcpEditGate : IDisposable
    {
        internal const string Reason = "Choose an edit plan with pomp-vs.choose_edit_plan before making changes, running commands or delegating.";
        private const string Unavailable = "{\"decision\":\"deny\",\"reason\":\"POMP could not verify permission for this tool call.\"}";
        private const string PlanRequired = "{\"decision\":\"deny\",\"reason\":\"" + Reason + "\"}";
        private const string SubagentsBlocked = "{\"decision\":\"deny\",\"reason\":\"This team allows only its configured members.\"}";
        private const string Ask = "{\"decision\":\"force_ask\"}";
        private const string Automatic = "{\"decision\":\"auto_approve\"}";
        private const string Normal = "{\"decision\":\"allow\"}";
        // CLI policy files, environment secrets and VCS metadata are not ordinary project edits.
        private static readonly Regex SensitivePath = new Regex(@"(?:^|/)(?:\.agents|\.git|\.vscode|\.gemini|\.env(?:\.[^/]*)?)(?:/|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly string[] ReadTools =
        {
            HostToolNames.GetEditorContext, HostToolNames.ReadBuffer, HostToolNames.QuerySolution,
            HostToolNames.ReadErrorList, HostToolNames.ReadOutputWindow, HostToolNames.ListBreakpoints, HostToolNames.GetDebugState,
            HostToolNames.ListBookmarks, "search_codebase", "build_codebase_context",
        };

        internal static bool ReadOnly(string name) => Array.IndexOf(ReadTools, name) >= 0;
        internal static JObject Denied() => new JObject
        {
            ["isError"] = true, ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = Reason }),
        };

        private static string Deny(string reason) => new JObject { ["decision"] = "deny", ["reason"] = reason }.ToString(Formatting.None);

        private readonly PathGuard _workspace;
        private readonly Func<string, OmpApprovalMode?> _mode;
        private readonly Func<bool>? _blockSubagents;
        private readonly Func<AcpToolPolicy>? _toolPolicy;
        private readonly Func<bool>? _readOnlyRun;
        private readonly Func<ISet<string>?>? _disabledTools;
        private volatile bool _permitted;
        internal bool Permitted => _permitted;
        internal void Permit() => _permitted = true;
        internal void Revoke() => _permitted = false;

        // Ask before agy applies its own defaults. auto_approve only replaces a default prompt;
        // an explicit CLI ask/deny or a provider safety check is still authoritative.
        internal string Decide(JObject call)
        {
            var name = call.GetString("name");
            if (string.IsNullOrEmpty(name) || _mode(name!) is not { } mode) return Unavailable;
            var host = name switch
            {
                "call_mcp_tool" when call.GetString("server") == AcpMcpServer.Name => call.GetString("tool"),
                _ when name!.StartsWith("mcp_pomp-vs_", StringComparison.Ordinal) || name.StartsWith("mcp_pomp_vs_", StringComparison.Ordinal)
                    => name.Substring("mcp_pomp-vs_".Length),
                _ => null,
            };
            if (_blockSubagents?.Invoke() == true && AcpToolPolicy.IsSubagentTool(name!))
                return SubagentsBlocked;

            var policy = _toolPolicy?.Invoke() ?? AcpToolPolicy.All;
            var readOnlyRun = _readOnlyRun?.Invoke() == true;
            var disabled = _disabledTools?.Invoke();
            if (policy.CheckRoleAndToggles(name!, host, call, readOnlyRun, disabled) is string policyBlocked)
                return Deny(policyBlocked);
            if (AcpToolPolicy.CheckProjectPolicy(_workspace.Root, name!, host, call) is string projectBlocked)
                return Deny(projectBlocked);

            if (host == null && AcpToolPolicy.IsAgyReadTool(name!, call.GetString("action"))) return Normal;

            // POMP dispatches these through its own gates. Do not ask twice, and never use an edit
            // proposal to grant desktop access. Delegation, unlike a VS tool, starts work directly.
            if (host != null && (ReadOnly(host) || host is "choose_edit_plan" or "current_time" or "sleep" or AcpControlTools.Computer))
                return Automatic;
            if (!Permitted) return PlanRequired;
            if (host is "delegate_task" or "run_team") return mode == OmpApprovalMode.Yolo ? Automatic : Ask;
            if (host != null && (HostToolNames.All.Contains(host) || host is "task_status" or "task_cancel")) return Automatic;

            if (name is "write_file" or "edit_file")
            {
                var path = call.GetString("path");
                if (mode == OmpApprovalMode.AlwaysAsk || path == null || path != path.Trim() ||
                    !_workspace.TryResolve(path, out var target, out _) || target == _workspace.Root ||
                    SensitivePath.IsMatch(_workspace.ToDisplayPath(target))) return Ask;
                var request = new PermissionRequest { Source = PermissionSource.OmpApproval, ToolName = name, Kind = PermissionKind.FileWrite, Target = target };
                return PermissionGate.AllowedByMode(mode, request, forced: false) ? Automatic : Ask;
            }
            if (name is "run_command" or "manage_task" or "invoke_subagent" or "define_subagent" or "manage_subagents" or "send_message" &&
                call["bypass"] is null or JValue { Value: null or false })
                return mode == OmpApprovalMode.Yolo ? Automatic : Ask;
            // Browser, sandbox escapes, unfamiliar tools and external MCP servers are not ordinary edits or commands.
            return Ask;
        }

        // A separate, decision-only credential: the hook file must never confer access to MCP.
        // Send only the classification fields, not prompts or file contents.
        internal byte[] Key { get; } = new byte[64];
        private string HookCommand(int port)
        {
            var script = $$"""
                $ErrorActionPreference='Stop'
                $result='{{Unavailable}}'
                try {
                  $key=[Convert]::FromBase64String('{{Convert.ToBase64String(Key)}}')
                  $port={{port.ToString(CultureInfo.InvariantCulture)}}
                  $client=[Net.Sockets.TcpClient]::new()
                  {{AcpMcpServer.Connect}}
                  $inputData=[IO.StreamReader]::new([Console]::OpenStandardInput(),[Text.Encoding]::UTF8).ReadToEnd()
                  $tool=($inputData | ConvertFrom-Json).toolCall
                  $a=$tool.args
                  $p=if($null -ne $a.Path){$a.Path}elseif($null -ne $a.path){$a.path}else{$a.file_path}
                  $cmd=if($null -ne $a.CommandLine){$a.CommandLine}else{$a.command}
                  if($cmd -is [string] -and $cmd.Length -gt 4096){$cmd=$cmd.Substring(0,4096)}
                  $cwd=if($null -ne $a.Cwd){$a.Cwd}elseif($null -ne $a.cwd){$a.cwd}else{$a.workdir}
                  $line=@{name=$tool.name;path=$p;command=$cmd;cwd=$cwd;server=$a.ServerName;tool=$a.ToolName;bypass=$a.BypassSandbox;action=$a.Action} | ConvertTo-Json -Compress
                  $data=[Text.Encoding]::UTF8.GetBytes($line+"`n")
                  $stream.Write($data,0,$data.Length)
                  $reply=[IO.StreamReader]::new($stream).ReadLine()
                  if ($reply) { $result=$reply }
                } catch {} finally { if ($client) { $client.Close() } }
                [Console]::WriteLine($result)
                """;
            // agy ignores failing hooks. Failures must produce a valid denial and exit successfully.
            var shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            return "(\"" + shell + "\" -NoLogo -NonInteractive -NoProfile -EncodedCommand " +
                Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) + ") || (echo " + Unavailable + " & exit /b 0)";
        }

        internal string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "pomp-acp-" + Guid.NewGuid().ToString("N"));
        private FileStream? _manifest;

        internal AcpEditGate(int port, string root, Func<string, OmpApprovalMode?> mode,
            Func<bool>? blockSubagents = null,
            Func<AcpToolPolicy>? toolPolicy = null,
            Func<bool>? readOnlyRun = null,
            Func<ISet<string>?>? disabledTools = null)
        {
            _workspace = new PathGuard(root);
            _mode = mode;
            _blockSubagents = blockSubagents;
            _toolPolicy = toolPolicy;
            _readOnlyRun = readOnlyRun;
            _disabledTools = disabledTools;
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(Key);
            var hook = new JObject
            {
                ["pomp-permissions"] = new JObject
                {
                    ["PreToolUse"] = new JArray(new JObject
                    {
                        ["matcher"] = "*", ["hooks"] = new JArray(new JObject { ["type"] = "command", ["command"] = HookCommand(port) }),
                    }),
                },
            };
            var folder = Directory.CreateDirectory(Path.Combine(DirectoryPath, ".agents"));
            var config = Path.Combine(folder.FullName, "hooks.json");
            try
            {
                var bytes = Encoding.UTF8.GetBytes(hook.ToString(Formatting.None));
                using (var target = new FileStream(config, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    target.Write(bytes, 0, bytes.Length);
                _manifest = File.OpenRead(config);
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            Revoke();
            _manifest?.Dispose();
            try { Directory.Delete(DirectoryPath, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
