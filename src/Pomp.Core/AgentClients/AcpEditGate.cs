using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Tools;

namespace Pomp.AgentClients
{
    // agy reads hooks from each --add-dir. Never edit the user's workspace, CLI profile or grants.
    // A grant is a delete-on-close handle, held only for the lifetime of this particular request.
    internal sealed class AcpEditGate : IDisposable
    {
        internal const string Reason = "Choose an edit plan with pomp-vs.choose_edit_plan before making changes, running commands or delegating.";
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

        // PreToolUse also covers native agy tools (including calls its settings would auto-approve).
        // Unknown tools require a plan. No untrusted argument is ever interpolated into a command.
        // agy ignores hooks that fail: emit a valid deny decision even on a parser or process error.
        private static string HookCommand()
        {
            // Desktop actions have a separate, user-controlled gate, never the edit-plan grant.
            var safe = string.Join("|", ReadTools) + "|choose_edit_plan|current_time|sleep|" + AcpControlTools.Computer;
            var deny = "{\"decision\":\"deny\",\"reason\":\"" + Reason + "\"}";
            var script = $$"""
                $ErrorActionPreference='Stop'
                $result='{{deny}}'
                try {
                  $tool=([Console]::In.ReadToEnd() | ConvertFrom-Json).toolCall
                  $name=$tool.name
                  if ($name -eq 'call_mcp_tool' -and $tool.args.ServerName -eq 'pomp-vs') { $name='mcp_pomp-vs_'+$tool.args.ToolName }
                  if ($name -match '^(read_file|search_web|ask_question|list_resources|mcp_pomp[-_]vs_({{safe}}))$') { $result='{}' }
                } catch {}
                [Console]::WriteLine($result)
                """;
            // On Windows, agy runs commands under cmd in the folder containing hooks.json.
            var shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            return "if exist permitted (echo {}) else (\"" + shell + "\" -NoLogo -NonInteractive -NoProfile -EncodedCommand " +
                Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) + " || echo " + deny + ")";
        }

        private static readonly byte[] Hook = Encoding.UTF8.GetBytes(new JObject
        {
            ["pomp-edit-plan"] = new JObject
            {
                ["PreToolUse"] = new JArray(new JObject
                {
                    ["matcher"] = "*", ["hooks"] = new JArray(new JObject { ["type"] = "command", ["command"] = HookCommand() }),
                }),
            },
        }.ToString(Formatting.None));

        internal string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "pomp-acp-" + Guid.NewGuid().ToString("N"));
        private string Folder => Path.Combine(DirectoryPath, ".agents");
        private string Config => Path.Combine(Folder, "hooks.json");
        private readonly object _sync = new object();
        private FileStream? _manifest, _permit;
        internal bool Permitted { get { lock (_sync) return _permit != null; } }

        internal AcpEditGate()
        {
            Directory.CreateDirectory(Folder);
            try
            {
                using (var target = new FileStream(Config, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    target.Write(Hook, 0, Hook.Length);
                // Readers that only share reads (rather than reads and writes) must also see the hook.
                _manifest = File.OpenRead(Config);
            }
            catch { Dispose(); throw; }
        }

        internal void Permit()
        {
            lock (_sync)
            {
                if (_manifest == null) throw new ObjectDisposedException(nameof(AcpEditGate));
                _permit ??= new FileStream(Path.Combine(Folder, "permitted"), FileMode.CreateNew, FileAccess.Write,
                    FileShare.Read, 1, FileOptions.DeleteOnClose);
            }
        }

        internal void Revoke()
        {
            lock (_sync) { _permit?.Dispose(); _permit = null; }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                Revoke();
                _manifest?.Dispose(); _manifest = null;
                try { Directory.Delete(DirectoryPath, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
