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
        private const string SubagentsBlocked = "{\"decision\":\"deny\",\"reason\":\"This request delegates only through its configured workers: use pomp-vs delegate_task or run_team.\"}";
        private const string GateDirectoryBlocked = "{\"decision\":\"deny\",\"reason\":\"POMP internal hook directory cannot be modified.\"}";
        private const string Ask = "{\"decision\":\"force_ask\"}";
        private const string Automatic = "{\"decision\":\"auto_approve\"}";
        private const string Normal = "{\"decision\":\"allow\"}";
        // CLI policy files, environment secrets and VCS metadata are not ordinary project edits.
        private static readonly Regex SensitivePath = new Regex(@"(?:^|/)(?:\.agents|\.git|\.vscode|\.gemini|\.env(?:\.[^/]*)?)(?:/|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly string[] ReadTools =
        {
            HostToolNames.GetEditorContext, HostToolNames.ReadBuffer, HostToolNames.QuerySolution,
            HostToolNames.GetMsBuildProperties, HostToolNames.ReadErrorList, HostToolNames.ReadOutputWindow,
            HostToolNames.ListBreakpoints, HostToolNames.GetDebugState, HostToolNames.ListBookmarks,
            "search_codebase", "build_codebase_context", "present_case_feedback", AcpControlTools.Todo,
        };

        internal static bool ReadOnly(string name) => Array.IndexOf(ReadTools, name) >= 0;
        internal static JObject Denied() => new JObject
        {
            ["isError"] = true, ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = Reason }),
        };

        private static string Deny(string reason) => new JObject { ["decision"] = "deny", ["reason"] = reason }.ToString(Formatting.None);

        private static bool IsBrowserTool(string name) =>
            string.Equals(name, "browser", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("browser_", StringComparison.OrdinalIgnoreCase);

        private readonly string _policyRoot;
        private readonly ToolFileRoots _roots;
        private readonly PathGuard _workspace;
        private readonly PathGuard _gateGuard;
        private readonly Func<string, OmpApprovalMode?> _mode;
        private readonly Func<bool>? _blockSubagents;
        private readonly Func<bool>? _isolatedCoordinator;
        private readonly Func<AcpToolPolicy>? _toolPolicy;
        private readonly Func<bool>? _readOnlyRun;
        private readonly Func<ISet<string>?>? _disabledTools;
        private readonly bool _hasControls;
        private volatile bool _permitted;
        internal bool Permitted => _permitted;
        internal void Permit() => _permitted = true;
        internal void Revoke() => _permitted = false;

        internal bool IsolatedWorker => _roots.Worktree != null;
        internal bool IsolatedCoordinator => _isolatedCoordinator?.Invoke() == true;

        // The registry is bound to the live Visual Studio solution, not the CLI's cwd.
        // Even read_buffer and search_codebase would give an isolated member the wrong files.
        internal bool AllowsHost(string host) => !IsolatedWorker &&
            (!AcpMcpServer.IsChatOnlyHostTool(host) || _hasControls) &&
            (!IsolatedCoordinator || ReadOnly(host) || AcpControlTools.OnlyWaits(host) || host is "task_status" or "run_team");

        internal string? CheckPolicy(string name, string? host, JObject call)
        {
            var policy = _toolPolicy?.Invoke() ?? AcpToolPolicy.All;
            return policy.CheckRoleAndToggles(name, host, call, _readOnlyRun?.Invoke() == true, _disabledTools?.Invoke())
                ?? AcpToolPolicy.CheckProjectPolicy(_policyRoot, name, host, call, _roots);
        }

        private bool InCopy(string? path, bool allowRoot, out string resolved)
        {
            resolved = "";
            return !string.IsNullOrWhiteSpace(path) && path == path!.Trim() && path[0] != '~' &&
                _workspace.TryResolve(path, out resolved, out _) && (allowRoot || _workspace.ToDisplayPath(resolved) != ".");
        }

        private bool WorkerToolAllowed(string name, JObject call)
        {
            if (call["cwd"] is not (null or JValue { Value: null }) && !InCopy(call.GetString("cwd"), true, out _)) return false;
            var read = AcpToolPolicy.IsFileRead(name);
            if (read || AcpToolPolicy.FileMutationKind(name) != null)
            {
                if (!InCopy(call.GetString("path"), read, out _)) return false;
                if (call["destination"] is not (null or JValue { Value: null }) || string.Equals(name, "move_file", StringComparison.OrdinalIgnoreCase))
                    return InCopy(call.GetString("destination"), false, out _);
                return true;
            }
            // Commands still run under CLI policy; checking cwd is not an OS sandbox.
            return name is "run_command" or "manage_task" or "search_web" or "ask_question" or "update_steps" ||
                AcpToolPolicy.IsSubagentTool(name);
        }

        // ACP may ask before a tool_call update, or after agy's own rules overrode a hook
        // decision. Recheck on both sides of the UI prompt. Never turn a denial into Ask.
        internal bool AllowsPermission(JObject call, string? trackedName = null)
        {
            // A title is too little to allow a call by, but enough to refuse one.
            if (_blockSubagents?.Invoke() == true && new[] { call.GetString("name"), trackedName, call.GetString("title") }
                .Any(name => name != null && AcpToolPolicy.IsSubagentTool(name))) return false;
            if (!_hasControls && AcpToolPolicy.PermissionHostTool(call, trackedName) is { Host: var host } && AcpMcpServer.IsChatOnlyHostTool(host))
                return false;
            if (!IsolatedWorker && !IsolatedCoordinator) return !AcpToolPolicy.TargetsKnowledge(_policyRoot, call, _roots);
            var tool = AcpToolPolicy.PermissionCall(call, trackedName)
                ?? (!IsolatedWorker && AcpToolPolicy.IsChooseEditPlanPermission(call, trackedName)
                    ? new JObject { ["name"] = "mcp_pomp-vs_choose_edit_plan" } : null);
            if (tool == null || Decide(tool) is not (Ask or Automatic or Normal)) return false;
            if (!IsolatedWorker || call.GetArray("locations") == null && call.GetArray("content") == null) return true;

            // A request may describe additional files in locations or diff blocks. Only
            // the endpoints that just passed both worktree and project policy are covered.
            InCopy(tool.GetString("path"), true, out var source);
            InCopy(tool.GetString("destination"), true, out var destination);
            bool Covered(string? path)
            {
                if (Path.DirectorySeparatorChar == '\\' && path is { Length: > 3 } && path[0] == '/' && path[2] == ':' && path[3] == '/')
                    path = path.Substring(1);
                return InCopy(path, true, out var full) && (string.Equals(source, full, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(destination, full, StringComparison.OrdinalIgnoreCase));
            }
            if (call.GetArray("locations") is JArray locations)
                foreach (var entry in locations)
                    if (entry is not JObject location || !Covered(location.GetString("path"))) return false;
            if (call.GetArray("content") is JArray content)
                foreach (var block in content.OfType<JObject>())
                    if (block.GetString("type") == "diff" && !Covered(block.GetString("path"))) return false;
            return true;
        }

        internal bool AutoApproves(JObject call) => Decide(call) == Automatic;

        // Ask before agy applies its own defaults. auto_approve only replaces a default prompt;
        // an explicit CLI ask/deny or a provider safety check is still authoritative.
        internal string Decide(JObject call)
        {
            var rawName = call.GetString("name");
            if (string.IsNullOrEmpty(rawName)) return Unavailable;
            var name = AcpToolPolicy.NormalizeToolName(rawName!);
            if (string.IsNullOrEmpty(name) || _mode(name) is not { } mode) return Unavailable;
            var host = AcpToolPolicy.HostTool(name, call);
            if (IsolatedWorker && !WorkerToolAllowed(name, call))
                return Deny("Use the isolated work tree's native file tools only for workspace access. Visual Studio tools target the original workspace.");
            if (IsolatedCoordinator && (host != null ? !AllowsHost(host) : !AcpToolPolicy.IsAgyReadTool(name, call.GetString("action"))))
                return Deny("An isolated team's coordinator is read-only. Only run_team can start work in the isolated copy.");
            if (!_hasControls && host != null && AcpMcpServer.IsChatOnlyHostTool(host))
                return Deny("This POMP tool is only available in the main conversation.");
            if (_blockSubagents?.Invoke() == true && AcpToolPolicy.IsSubagentTool(name))
                return SubagentsBlocked;

            if (CheckPolicy(name, host, call) is string blocked) return Deny(blocked);

            var bypass = call["bypass"] is not (null or JValue { Value: null or false });
            if (host == null && AcpToolPolicy.IsAgyReadTool(name, call.GetString("action")))
            {
                if (bypass) return Ask;
                return mode == OmpApprovalMode.Yolo && !string.Equals(name, "ask_question", StringComparison.OrdinalIgnoreCase)
                    ? Automatic : Normal;
            }

            // POMP dispatches these through its own gates. Do not ask twice, and never use an edit
            // proposal to grant desktop access. Delegation, unlike a VS tool, starts work directly.
            if (host != null && (ReadOnly(host) || AcpControlTools.OnlyWaits(host) || host == AcpControlTools.Computer || AcpMcpServer.IsChatOnlyHostTool(host)))
                return Automatic;
            if (host == "task_status" && IsolatedCoordinator) return Automatic;
            if (!Permitted) return PlanRequired;
            if (host is "delegate_task" or "run_team") return mode == OmpApprovalMode.Yolo ? Automatic : Ask;
            if (host != null && (HostToolNames.All.Contains(host) || host is "task_status" or "task_cancel")) return Automatic;

            if (AcpToolPolicy.FileMutationKind(name) != null)
            {
                var move = string.Equals(name, "move_file", StringComparison.OrdinalIgnoreCase);
                var path = call.GetString("path");
                var destination = call.GetString("destination");
                if (TargetsGateDirectory(path) || TargetsGateDirectory(destination)) return GateDirectoryBlocked;
                // Multiple aliases for one endpoint arrive as an array, not a verified path.
                if (call["path"] is JArray || call["destination"] is JArray || move && (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(destination))) return Unavailable;
                if (bypass || mode == OmpApprovalMode.AlwaysAsk) return Ask;
                var artifactDir = call.GetString("artifactDir");
                return CanAutoWrite(mode, name, path, artifactDir) &&
                    (destination == null || CanAutoWrite(mode, name, destination, artifactDir)) ? Automatic : Ask;
            }
            if (IsBrowserTool(name) || bypass) return Ask;
            return mode == OmpApprovalMode.Yolo ? Automatic : Ask;
        }

        private bool CanAutoWrite(OmpApprovalMode mode, string name, string? path, string? artifactDir)
        {
            if (string.IsNullOrWhiteSpace(path) || path != path!.Trim()) return false;
            if (mode == OmpApprovalMode.Yolo) return true;
            if (!_workspace.TryResolve(path, out var target, out _)) return !IsolatedWorker && IsInsideArtifactDirectory(artifactDir, path);
            var relative = _workspace.ToDisplayPath(target);
            if (relative == "." || SensitivePath.IsMatch(relative)) return false;
            // The copy itself lives under .pomp/local/wt. Classify its contents, not that
            // administrative prefix, after checking containment and the original policy.
            var request = new PermissionRequest { Source = PermissionSource.OmpApproval, ToolName = name, Kind = PermissionKind.FileWrite,
                Target = IsolatedWorker ? relative : target };
            return PermissionGate.AllowedByMode(mode, request, forced: false);
        }

        private bool TargetsGateDirectory(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var candidate = path!.Trim();
            try
            {
                var combined = Path.IsPathRooted(candidate) ? candidate : Path.Combine(_workspace.Root, candidate);
                return _gateGuard.IsInsideRoot(Path.GetFullPath(combined));
            }
            catch { return false; }
        }

        private bool IsInsideArtifactDirectory(string? artifactDir, string path)
        {
            if (string.IsNullOrWhiteSpace(artifactDir) || artifactDir!.Any(char.IsControl) || !Path.IsPathRooted(path)) return false;
            PathGuard guard;
            try { guard = new PathGuard(artifactDir!); }
            catch (ArgumentException) { return false; }
            var pathRoot = Path.GetPathRoot(guard.Root);
            if (string.Equals(guard.Root, pathRoot, StringComparison.OrdinalIgnoreCase) ||
                guard.IsInsideRoot(_workspace.Root) || guard.IsInsideRoot(_gateGuard.Root) ||
                _gateGuard.IsInsideRoot(guard.Root))
                return false;
            return guard.TryResolve(path, out var target, out _) && target != guard.Root;
        }

        // A separate, decision-only credential: the hook file must never confer access to MCP.
        // Send only the classification fields, not prompts or file contents.
        internal byte[] Key { get; } = new byte[64];
        private string HookCommand(int port)
        {
            var script = $$"""
                $ErrorActionPreference='Stop'
                $result='{{Unavailable}}'
                $client=$null
                try {
                  $inputData=[IO.StreamReader]::new([Console]::OpenStandardInput(),[Text.Encoding]::UTF8).ReadToEnd()
                  $raw=($inputData | ConvertFrom-Json)
                  $tool=$raw.toolCall
                  $a=$tool.args
                  $tname=[string]$tool.name
                  if($tname.StartsWith('default_api:',[StringComparison]::Ordinal)){$tname=$tname.Substring(12)}
                  $dest=$null
                  if($tname -eq 'move_file'){
                    $p=$a.Path,$a.file_path,$a.filePath,$a.Source,$a.SourcePath,$a.source_path,$a.SourceFile,$a.source_file,$a.oldPath,$a.old_path,$a.From | Where-Object { $null -ne $_ }
                    $dest=$a.TargetFile,$a.target_file,$a.TargetPath,$a.target_path,$a.Destination,$a.DestinationFile,$a.destination_file,$a.DestinationPath,$a.destination_path,$a.newPath,$a.new_path,$a.To | Where-Object { $null -ne $_ }
                  }elseif($tname -in 'read_file','list_dir','find_by_name','grep_search','view_file','view_file_outline','view_code_item'){
                    $p=$a.Path,$a.file_path,$a.filePath,$a.TargetFile,$a.target_file,$a.TargetPath,$a.target_path,$a.AbsolutePath,$a.DirectoryPath,$a.SearchPath,$a.File | Where-Object { $null -ne $_ }
                  }else{
                    $p=$a.Path,$a.file_path,$a.filePath,$a.TargetFile,$a.target_file,$a.TargetPath,$a.target_path | Where-Object { $null -ne $_ }
                  }
                  $cmd=if($null -ne $a.CommandLine){$a.CommandLine}else{$a.command}
                  if($cmd -is [string] -and $cmd.Length -gt 4096){$cmd=$cmd.Substring(0,4096)}
                  $cwd=if($null -ne $a.Cwd){$a.Cwd}else{$a.workdir}
                  $srv=if($null -ne $a.ServerName){$a.ServerName}elseif($null -ne $a.server){$a.server}else{$a.server_name}
                  $tl=if($null -ne $a.ToolName){$a.ToolName}elseif($null -ne $a.tool){$a.tool}else{$a.tool_name}
                  $line=@{name=$tname;path=$p;destination=$dest;command=$cmd;cwd=$cwd;server=$srv;tool=$tl;bypass=$a.BypassSandbox;action=$a.Action;artifactDir=$raw.artifactDirectoryPath} | ConvertTo-Json -Compress
                  $key=[Convert]::FromBase64String('{{Convert.ToBase64String(Key)}}')
                  $port={{port.ToString(CultureInfo.InvariantCulture)}}
                  $client=[Net.Sockets.TcpClient]::new()
                  {{AcpMcpServer.Connect}}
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

        internal AcpEditGate(int port, string root, Func<string, OmpApprovalMode?> mode, ToolFileRoots roots,
            Func<bool>? blockSubagents = null,
            Func<AcpToolPolicy>? toolPolicy = null,
            Func<bool>? readOnlyRun = null,
            Func<ISet<string>?>? disabledTools = null,
            Func<bool>? isolatedCoordinator = null,
            bool hasControls = false)
        {
            _policyRoot = root;
            _roots = roots;
            _workspace = new PathGuard(roots.Worktree ?? root);
            _gateGuard = new PathGuard(DirectoryPath);
            _mode = mode;
            _blockSubagents = blockSubagents;
            _isolatedCoordinator = isolatedCoordinator;
            _toolPolicy = toolPolicy;
            _readOnlyRun = readOnlyRun;
            _disabledTools = disabledTools;
            _hasControls = hasControls;
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(Key);
            var hook = new JObject
            {
                ["pomp-permissions"] = new JObject
                {
                    ["PreToolUse"] = new JArray(new JObject
                    {
                        ["matcher"] = "*", ["hooks"] = new JArray(new JObject
                        {
                            // agy lets a tool run when its hook takes too long. PowerShell alone can need more than the default 30 s on a busy PC.
                            ["type"] = "command", ["command"] = HookCommand(port), ["timeout"] = 300,
                        }),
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
