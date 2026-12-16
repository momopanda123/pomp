using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Permissions;
using Pomp.Tools;

namespace Pomp.AgentClients
{
    /// <summary>
    /// Enforces POMP's role tool restrictions (all / readOnly / custom), conversation tool toggles,
    /// read-only remote/automation runs, and workspace <c>.pomp/permissions.json</c> rules for ACP sessions.
    /// </summary>
    internal sealed class AcpToolPolicy
    {
        private static readonly HashSet<string> AgyReadTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "read_file", "search_web", "ask_question", "list_resources", "read_resource", "update_steps",
            "list_dir", "find_by_name", "grep_search", "view_file", "view_file_outline", "view_code_item",
        };

        private static readonly HashSet<string> AgyFileReadTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "read_file", "list_resources", "read_resource",
            "list_dir", "find_by_name", "grep_search", "view_file", "view_file_outline", "view_code_item",
        };

        private static readonly HashSet<string> AgySubagentTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "invoke_subagent", "define_subagent", "manage_subagents", "send_message", "swarm", "run_workflow",
        };

        private static readonly HashSet<string> OmpReadGroupNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "read", "find", "grep", "glob", "ls", "lsp", "ast_grep", "ast_grep_search", "search", "code_search",
        };

        private static readonly HashSet<string> OmpEditGroupNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "edit", "apply_patch", "ast_edit", "notebook",
        };

        private static readonly HashSet<string> OmpExecGroupNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "bash", "exec", "eval", "python", "terminal",
        };

        private static readonly HashSet<string> OmpWebGroupNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "web_search", "fetch", "web_fetch",
        };

        private static readonly HashSet<string> OmpAgentGroupNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "task", "agent", "subagent", "send_message", "agent_message", "wait",
        };

        internal string RoleTools { get; }
        internal HashSet<string>? CustomAllowed { get; }

        internal static AcpToolPolicy All { get; } = new AcpToolPolicy("all", null);

        internal static AcpToolPolicy FromRole(AgentRole? role)
        {
            if (role == null || string.Equals(role.Tools, "all", StringComparison.OrdinalIgnoreCase))
                return All;
            if (string.Equals(role.Tools, "readOnly", StringComparison.OrdinalIgnoreCase))
                return new AcpToolPolicy("readOnly", null);
            return new AcpToolPolicy("custom", role.CustomToolNames ?? Array.Empty<string>());
        }

        internal AcpToolPolicy(string roleTools, IEnumerable<string>? customTools = null)
        {
            RoleTools = string.IsNullOrEmpty(roleTools) ? "all" : roleTools;
            if (string.Equals(RoleTools, "custom", StringComparison.OrdinalIgnoreCase))
            {
                CustomAllowed = new HashSet<string>(customTools ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            }
        }

        internal bool IsReadOnly => string.Equals(RoleTools, "readOnly", StringComparison.OrdinalIgnoreCase);
        internal bool IsCustom => string.Equals(RoleTools, "custom", StringComparison.OrdinalIgnoreCase);

        internal static bool IsAgyReadTool(string name, string? action) =>
            AgyReadTools.Contains(name) ||
            ((string.Equals(name, "manage_task", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(name, "manage_subagents", StringComparison.OrdinalIgnoreCase)) &&
             action is "status" or "list");

        internal static bool IsSubagentTool(string name) => AgySubagentTools.Contains(name);

        internal static string NormalizeServerSegment(string server)
        {
            var normalized = Regex.Replace(Regex.Replace(server.ToLowerInvariant(), "[^a-z0-9_]+", "_"), "_+", "_").Trim('_');
            return normalized.Length == 0 ? "server" : normalized;
        }

        internal static string? ExtractExternalMcpServer(string name, JObject call)
        {
            if (string.Equals(name, "call_mcp_tool", StringComparison.Ordinal))
            {
                var server = call.GetString("server");
                return string.IsNullOrEmpty(server) || server == AcpMcpServer.Name ? null : server;
            }
            if (name.StartsWith("mcp_pomp-vs_", StringComparison.Ordinal) || name.StartsWith("mcp_pomp_vs_", StringComparison.Ordinal) ||
                name.StartsWith("mcp__pomp-vs__", StringComparison.Ordinal) || name.StartsWith("mcp__pomp_vs__", StringComparison.Ordinal))
                return null;
            if (name.StartsWith("mcp__", StringComparison.Ordinal))
            {
                var rest = name.Substring(5);
                var sep = rest.IndexOf("__", StringComparison.Ordinal);
                if (sep <= 0) sep = rest.IndexOf('_');
                return sep > 0 ? rest.Substring(0, sep) : null;
            }
            if (name.StartsWith("mcp_", StringComparison.Ordinal))
            {
                var rest = name.Substring(4);
                var sep = rest.IndexOf('_');
                return sep > 0 ? rest.Substring(0, sep) : null;
            }
            return null;
        }

        // Role filters, project rules and the approval gate must classify the same file tools.
        internal static string? FileMutationKind(string name)
        {
            if (string.Equals(name, "write_file", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "write_to_file", StringComparison.OrdinalIgnoreCase)) return "write";
            if (string.Equals(name, "edit_file", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "replace_file_content", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "multi_replace_file_content", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "delete_file", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "move_file", StringComparison.OrdinalIgnoreCase)) return "edit";
            return null;
        }

        internal static string CanonicalToolName(string name, string? host, JObject call)
        {
            if (host != null) return host;
            if (AgyFileReadTools.Contains(name)) return "read";
            if (FileMutationKind(name) is string kind) return kind;
            if (string.Equals(name, "run_command", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "manage_task", StringComparison.OrdinalIgnoreCase)) return "bash";
            if (string.Equals(name, "search_web", StringComparison.OrdinalIgnoreCase)) return "web_search";
            if (string.Equals(name, "ask_question", StringComparison.OrdinalIgnoreCase)) return "ask";
            if (string.Equals(name, "update_steps", StringComparison.OrdinalIgnoreCase)) return "todo";
            if (AgySubagentTools.Contains(name)) return "subagent";
            if (name.StartsWith("browser_", StringComparison.OrdinalIgnoreCase)) return "browser";
            if (string.Equals(name, "call_mcp_tool", StringComparison.Ordinal))
            {
                var server = call.GetString("server");
                var tool = call.GetString("tool");
                if (!string.IsNullOrEmpty(server) && !string.IsNullOrEmpty(tool))
                    return "mcp__" + NormalizeServerSegment(server!) + "_" + tool;
            }
            return name;
        }

        /// <summary>Whether a <c>pomp-vs</c> host tool is allowed under this role policy and optional disabled set.</summary>
        internal bool AllowsHostTool(string hostTool, bool readOnlyRun, ISet<string>? disabledTools)
        {
            if (disabledTools != null && disabledTools.Contains(hostTool))
                return false;
            if (readOnlyRun || IsReadOnly)
                return AcpEditGate.ReadOnly(hostTool);
            if (IsCustom)
            {
                if (CustomAllowed == null || CustomAllowed.Count == 0) return false;
                if (CustomAllowed.Contains(hostTool)) return true;
                if (AcpEditGate.ReadOnly(hostTool) && CustomAllowed.Any(t => OmpReadGroupNames.Contains(t))) return true;
                return false;
            }
            return true;
        }

        /// <summary>
        /// Evaluates role tool limits and conversation tool toggles for an ACP <c>PreToolUse</c> call.
        /// Returns a denial reason when blocked, or <c>null</c> when allowed to proceed to permission mode checks.
        /// </summary>
        internal string? CheckRoleAndToggles(string name, string? host, JObject call, bool readOnlyRun, ISet<string>? disabledTools)
        {
            var action = call.GetString("action");
            if (host is "choose_edit_plan" or "current_time" or "sleep")
                return null;

            // 1. Read-only restriction (from role.Tools == "readOnly" or read-only remote/automation run).
            if (readOnlyRun || IsReadOnly)
            {
                if (host != null)
                {
                    if (!AcpEditGate.ReadOnly(host))
                        return readOnlyRun
                            ? "This run is read-only and cannot modify files, run commands, or control the workspace."
                            : "This agent role is restricted to read-only tools.";
                }
                else if (!IsAgyReadTool(name, action))
                {
                    return readOnlyRun
                        ? "This run is read-only and cannot modify files, run commands, or delegate."
                        : "This agent role is restricted to read-only tools.";
                }
            }

            // 2. Custom role tool allow-list (frontmatter tools: [...]).
            if (IsCustom)
            {
                if (!MatchesCustomAllowed(name, host, call, action))
                    return "This tool is not permitted by the agent role's tool list.";
            }

            // 3. Conversation-level tool toggles (Tools -> Conversation settings).
            if (disabledTools != null && disabledTools.Count > 0)
            {
                if (host != null)
                {
                    if (disabledTools.Contains(host))
                        return "This tool is disabled in the current conversation's tool settings.";
                    if (host is "delegate_task" or "task_status" or "task_cancel" or "run_team" &&
                        disabledTools.Contains("subagent"))
                        return "Subagent delegation is disabled in the current conversation's tool settings.";
                }
                else
                {
                    var externalServer = ExtractExternalMcpServer(name, call);
                    if (externalServer != null)
                    {
                        var norm = NormalizeServerSegment(externalServer);
                        if (disabledTools.Contains("mcp:" + externalServer) ||
                            disabledTools.Contains("mcp:" + norm) ||
                            disabledTools.Contains(name))
                            return "This MCP server is disabled in the current conversation's tool settings.";
                    }
                    else
                    {
                        var canonical = CanonicalToolName(name, null, call);
                        if (disabledTools.Contains(canonical) || disabledTools.Contains(name))
                            return "This tool is disabled in the current conversation's tool settings.";
                    }
                }
            }

            return null;
        }

        private bool MatchesCustomAllowed(string name, string? host, JObject call, string? action)
        {
            if (CustomAllowed == null || CustomAllowed.Count == 0) return false;
            if (host != null)
            {
                if (CustomAllowed.Contains(host)) return true;
                if (AcpEditGate.ReadOnly(host) && CustomAllowed.Any(t => OmpReadGroupNames.Contains(t))) return true;
                if (host is "delegate_task" or "task_status" or "task_cancel" or "run_team" &&
                    CustomAllowed.Any(t => OmpAgentGroupNames.Contains(t))) return true;
                return false;
            }
            if (CustomAllowed.Contains(name)) return true;
            if (AgyFileReadTools.Contains(name)) return CustomAllowed.Any(t => OmpReadGroupNames.Contains(t));
            if (FileMutationKind(name) is string kind)
                return (kind == "write" && CustomAllowed.Contains("write")) || CustomAllowed.Any(t => OmpEditGroupNames.Contains(t));
            if (string.Equals(name, "run_command", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "manage_task", StringComparison.OrdinalIgnoreCase))
                return (action is "status" or "list" && CustomAllowed.Any(t => OmpReadGroupNames.Contains(t))) ||
                       CustomAllowed.Any(t => OmpExecGroupNames.Contains(t));
            if (string.Equals(name, "search_web", StringComparison.OrdinalIgnoreCase))
                return CustomAllowed.Any(t => OmpWebGroupNames.Contains(t));
            if (string.Equals(name, "ask_question", StringComparison.OrdinalIgnoreCase))
                return CustomAllowed.Contains("ask");
            if (string.Equals(name, "update_steps", StringComparison.OrdinalIgnoreCase))
                return CustomAllowed.Contains("todo") || CustomAllowed.Contains("todo_write");
            if (AgySubagentTools.Contains(name))
                return CustomAllowed.Any(t => OmpAgentGroupNames.Contains(t));
            if (name.StartsWith("browser_", StringComparison.OrdinalIgnoreCase))
                return CustomAllowed.Contains("browser");
            var externalServer = ExtractExternalMcpServer(name, call);
            if (externalServer != null)
            {
                var canonical = CanonicalToolName(name, null, call);
                return CustomAllowed.Contains(canonical) ||
                       CustomAllowed.Contains("mcp__" + NormalizeServerSegment(externalServer)) ||
                       CustomAllowed.Contains(externalServer);
            }
            return false;
        }

        /// <summary>
        /// Evaluates workspace <c>.pomp/permissions.json</c> for an ACP tool call when the policy file exists.
        /// Mirrors native <c>ProjectExecutionPolicy.CheckTool</c> and <c>CheckHostPermission</c>.
        /// </summary>
        internal static string? CheckProjectPolicy(string root, string name, string? host, JObject call)
        {
            if (!ProjectExecutionPolicy.Exists(root)) return null;
            if (host is "choose_edit_plan" or "current_time" or "sleep") return null;

            var policyArgs = new JObject();
            if (call.GetString("path") is string path && path.Length > 0) policyArgs["path"] = path;
            if (call.GetString("destination") is string destination) policyArgs["destination"] = destination;
            if (call.GetString("command") is string command && command.Length > 0) policyArgs["command"] = command;
            if (call.GetString("cwd") is string cwd && cwd.Length > 0) policyArgs["cwd"] = cwd;

            var canonical = CanonicalToolName(name, host, call);
            var error = ProjectExecutionPolicy.CheckTool(root, canonical, policyArgs);
            if (error != null && !string.Equals(canonical, name, StringComparison.Ordinal) &&
                error.IndexOf("no matching allow rule", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var rawError = ProjectExecutionPolicy.CheckTool(root, name, policyArgs);
                if (rawError == null) error = null;
            }
            if (error != null) return error;

            var action = call.GetString("action");
            var isRead = host != null ? AcpEditGate.ReadOnly(host) : IsAgyReadTool(name, action);
            if (!isRead)
            {
                var kind = FileMutationKind(name) != null
                    ? PermissionKind.FileWrite
                    : name is "run_command" or "manage_task"
                        ? PermissionKind.ProcessExec
                        : PermissionKind.Other;
                return ProjectExecutionPolicy.CheckHostPermission(root, kind);
            }
            return null;
        }
    }
}
