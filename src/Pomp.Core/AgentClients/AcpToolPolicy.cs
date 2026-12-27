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
            // omp's bundled scout and reviewers name no tools here, only that they are limited: they read, and nothing else is assumed.
            if (string.Equals(role.Tools, "readOnly", StringComparison.OrdinalIgnoreCase) || role.CustomToolNames == null)
                return new AcpToolPolicy("readOnly", null);
            return new AcpToolPolicy("custom", role.CustomToolNames);
        }

        /// <summary>This policy while the user's screen control is on in the chat: that switch, not a custom role's list, decides about it.</summary>
        internal AcpToolPolicy WithDesktop() => IsCustom ? new AcpToolPolicy(RoleTools, CustomAllowed!.Append(AcpControlTools.Computer)) : this;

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

        internal static string NormalizeToolName(string name) =>
            name.StartsWith("default_api:", StringComparison.Ordinal) ? name.Substring("default_api:".Length) : name;

        internal static bool IsAgyReadTool(string name, string? action)
        {
            name = NormalizeToolName(name);
            return AgyReadTools.Contains(name) ||
                ((string.Equals(name, "manage_task", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(name, "manage_subagents", StringComparison.OrdinalIgnoreCase)) &&
                 action is "status" or "list");
        }

        internal static bool IsSubagentTool(string name) => AgySubagentTools.Contains(NormalizeToolName(name));

        internal static bool IsFileRead(string name)
        {
            name = NormalizeToolName(name);
            return AgyFileReadTools.Contains(name) &&
                !string.Equals(name, "list_resources", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(name, "read_resource", StringComparison.OrdinalIgnoreCase);
        }

        internal static string? HostTool(string name, JObject call)
        {
            name = NormalizeToolName(name);
            return name switch
            {
                "call_mcp_tool" when call.GetString("server") == AcpMcpServer.Name => call.GetString("tool"),
                _ when name.StartsWith("mcp_pomp-vs_", StringComparison.Ordinal) || name.StartsWith("mcp_pomp_vs_", StringComparison.Ordinal)
                    => name.Substring("mcp_pomp-vs_".Length),
                _ when name.StartsWith("mcp__pomp-vs__", StringComparison.Ordinal) || name.StartsWith("mcp__pomp_vs__", StringComparison.Ordinal)
                    => name.Substring("mcp__pomp-vs__".Length),
                _ => null,
            };
        }

        internal static string NormalizeServerSegment(string server)
        {
            var normalized = Regex.Replace(Regex.Replace(server.ToLowerInvariant(), "[^a-z0-9_]+", "_"), "_+", "_").Trim('_');
            return normalized.Length == 0 ? "server" : normalized;
        }

        internal static string? ExtractExternalMcpServer(string name, JObject call)
        {
            name = NormalizeToolName(name);
            if (string.Equals(name, "call_mcp_tool", StringComparison.Ordinal))
            {
                var server = call.GetString("server");
                return string.IsNullOrEmpty(server) || server == AcpMcpServer.Name ? null : server;
            }
            if (name.StartsWith("mcp_pomp-vs_", StringComparison.Ordinal) || name.StartsWith("mcp_pomp_vs_", StringComparison.Ordinal) ||
                name.StartsWith("mcp__pomp-vs__", StringComparison.Ordinal) || name.StartsWith("mcp__pomp_vs__", StringComparison.Ordinal))
                return null;
            return SplitDirectMcpName(name) is { } direct ? direct.Name.Substring(0, direct.At) : null;
        }

        /// <summary>
        /// The part after the prefix of <c>mcp__server__tool</c>, <c>mcp__server_tool</c> or <c>mcp_server_tool</c>, and its first
        /// separator. After a single underscore the server's name may go on: <see cref="IsOnServer"/> tries every place.
        /// </summary>
        private static (string Name, int At, string Separator)? SplitDirectMcpName(string name)
        {
            if (!name.StartsWith("mcp_", StringComparison.Ordinal)) return null;
            var wide = name.StartsWith("mcp__", StringComparison.Ordinal);
            var rest = name.Substring(wide ? 5 : 4);
            var at = wide ? rest.IndexOf("__", StringComparison.Ordinal) : -1;
            if (at > 0) return (rest, at, "__");
            at = rest.IndexOf('_');
            return at > 0 ? (rest, at, "_") : null;
        }

        /// <summary>Whether the external MCP call can be one of the server with this normalized name.</summary>
        private static bool IsOnServer(string name, JObject call, string server)
        {
            name = NormalizeToolName(name);
            if (SplitDirectMcpName(name) is not { } direct)
                return ExtractExternalMcpServer(name, call) is string named && NormalizeServerSegment(named) == server;
            for (var at = direct.At; at > 0; at = direct.Name.IndexOf(direct.Separator, at + 1, StringComparison.Ordinal))
                if (NormalizeServerSegment(direct.Name.Substring(0, at)) == server) return true;
            return false;
        }

        /// <summary>Whether the conversation has this external MCP tool's server (<c>mcp:server</c>) or the tool itself (<c>mcp__server_tool</c>) off.</summary>
        private static string? ExternalMcpRefusal(string name, JObject call, ISet<string> disabledTools)
        {
            const string server = "mcp:", tool = "mcp__";
            var canonical = CanonicalToolName(name, null, call);
            var normalized = canonical.StartsWith(tool, StringComparison.Ordinal) ? NormalizeServerSegment(canonical.Substring(tool.Length)) : null;
            var off = disabledTools.Contains(canonical) || disabledTools.Contains(name);
            foreach (var entry in disabledTools)
            {
                if (entry.StartsWith(server, StringComparison.OrdinalIgnoreCase))
                {
                    if (IsOnServer(name, call, NormalizeServerSegment(entry.Substring(server.Length))))
                        return "This MCP server is disabled in the current conversation's tool settings.";
                }
                else if (normalized != null && entry.StartsWith(tool, StringComparison.OrdinalIgnoreCase))
                    off = off || NormalizeServerSegment(entry.Substring(tool.Length)) == normalized;
            }
            return off ? "This tool is disabled in the current conversation's tool settings." : null;
        }

        // Role filters, project rules and the approval gate must classify the same file tools.
        internal static string? FileMutationKind(string name)
        {
            name = NormalizeToolName(name);
            if (string.Equals(name, "write_file", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "write_to_file", StringComparison.OrdinalIgnoreCase)) return "write";
            if (string.Equals(name, "edit_file", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "replace_file_content", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "multi_replace_file_content", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "delete_file", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "move_file", StringComparison.OrdinalIgnoreCase)) return "edit";
            return null;
        }

        private static readonly HashSet<string> FileTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "path", "file_path", "filePath", "targetFile", "target_file", "targetPath", "target_path",
        };
        private static readonly HashSet<string> MoveSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "source", "sourcePath", "source_path", "sourceFile", "source_file", "oldPath", "old_path", "from",
        };
        private static readonly HashSet<string> MoveDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "destination", "destinationFile", "destination_file", "destinationPath", "destination_path", "newPath", "new_path", "to",
        };

        private static readonly HashSet<string> ReadTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "absolutePath", "directoryPath", "searchPath", "file",
        };

        private static string? Endpoint(string key, bool move, bool read)
        {
            if (move && MoveSources.Contains(key)) return "path";
            if (move && MoveDestinations.Contains(key)) return "destination";
            if (read && ReadTargets.Contains(key)) return "path";
            if (!FileTargets.Contains(key)) return null;
            return move && key.StartsWith("target", StringComparison.OrdinalIgnoreCase) ? "destination" : "path";
        }

        // Only infer an unnamed call_mcp_tool wrapper when no file locations/diffs are attached and
        // every argument key strictly belongs to the call_mcp_tool schema without duplicate aliases.
        private static bool IsStrictMcpWrapperCall(JObject call, JObject? args)
        {
            if (args == null) return false;
            if (call.GetArray("locations") is { Count: > 0 } || call.GetArray("content") is { Count: > 0 }) return false;
            var servers = 0;
            var tools = 0;
            var payloads = 0;
            foreach (var prop in args.Properties())
            {
                if (string.Equals(prop.Name, "ServerName", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(prop.Name, "server", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(prop.Name, "server_name", StringComparison.OrdinalIgnoreCase))
                {
                    if (++servers > 1 || prop.Value is not JValue { Value: string s } || string.IsNullOrEmpty(s)) return false;
                }
                else if (string.Equals(prop.Name, "ToolName", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(prop.Name, "tool", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(prop.Name, "tool_name", StringComparison.OrdinalIgnoreCase))
                {
                    if (++tools > 1 || prop.Value is not JValue { Value: string t } || string.IsNullOrEmpty(t)) return false;
                }
                else if (string.Equals(prop.Name, "Arguments", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(prop.Name, "arguments", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(prop.Name, "args", StringComparison.OrdinalIgnoreCase))
                {
                    if (++payloads > 1 || prop.Value is not (JObject or JValue { Value: null })) return false;
                }
                else
                {
                    return false;
                }
            }
            return servers == 1 && tools == 1;
        }

        // Convert ACP's structured permission request to the same fields as the PreToolUse
        // hook. A display title is not a tool identity, and replacement text is not a path.
        internal static JObject? PermissionCall(JObject call, string? trackedName = null)
        {
            var kind = call.GetString("kind");
            if (call.GetObject("rawInput") != null && call.GetObject("args") != null) return null;
            var args = call.GetObject("rawInput") ?? call.GetObject("args");
            string? Arg(string field) => args?.GetValue(field, StringComparison.OrdinalIgnoreCase) is JValue { Value: string value } ? value : null;
            var server = Arg("ServerName") ?? Arg("server") ?? Arg("server_name");
            var mcpTool = Arg("ToolName") ?? Arg("tool") ?? Arg("tool_name");
            var explicitName = call.GetString("name") ?? trackedName;
            var name = explicitName != null ? NormalizeToolName(explicitName) : kind switch
            {
                "edit" => "edit_file", "delete" => "delete_file", "move" => "move_file", "read" => "read_file",
                null or "other" when IsStrictMcpWrapperCall(call, args) => "call_mcp_tool",
                _ => null,
            };
            if (string.IsNullOrEmpty(name)) return null;
            var move = string.Equals(name, "move_file", StringComparison.OrdinalIgnoreCase);
            if ((kind is "edit" or "delete" or "move" && FileMutationKind(name!) == null) || (kind == "move" && !move))
                return null;
            var read = IsFileRead(name!);
            if (kind == "execute" && (read || FileMutationKind(name!) != null)) return null;
            var result = new JObject { ["name"] = name };
            if (args != null)
            {
                foreach (var field in args.Properties())
                {
                    var target = Endpoint(field.Name, move, read);
                    if (target == null) continue;
                    if (result[target] != null || field.Value.Type != JTokenType.String) return null;
                    result[target] = (string?)field.Value;
                }
                result["command"] = Arg("CommandLine") ?? Arg("command");
                result["cwd"] = Arg("cwd") ?? Arg("workdir");
                result["action"] = Arg("action");
                result["server"] = server;
                result["tool"] = mcpTool;
            }
            if (!move && (FileMutationKind(name!) != null || read) && result["path"] == null)
                result["path"] = (call.GetArray("locations")?.First as JObject).GetString("path")
                    ?? call.GetArray("content")?.OfType<JObject>().FirstOrDefault(b => b.GetString("type") == "diff").GetString("path");
            return result;
        }

        internal static (JObject Tool, string Host)? PermissionHostTool(JObject? call, string? trackedName = null)
        {
            if (call == null) return null;
            var tool = PermissionCall(call, trackedName);
            if (tool == null) return null;
            var host = HostTool(tool.GetString("name") ?? "", tool);
            return string.IsNullOrEmpty(host) ? null : (tool, host!);
        }

        // ACP ToolCallUpdate may omit `name` on MCP permission requests. Only match choose_edit_plan
        // when kind, locations, content, plans payload and server-qualified identity all strictly match.
        internal static bool IsChooseEditPlanPermission(JObject? call, string? trackedName = null)
        {
            if (call == null) return false;
            if (PermissionHostTool(call, trackedName) is { Host: "choose_edit_plan" }) return true;
            if (call.GetString("name") != null) return false;
            if (call.GetString("kind") is not (null or "other")) return false;
            if (call.GetArray("locations") is { Count: > 0 } || call.GetArray("content") is { Count: > 0 }) return false;
            if (call.GetObject("rawInput") != null && call.GetObject("args") != null) return false;
            var args = call.GetObject("rawInput") ?? call.GetObject("args");
            if (args is not { Count: 1 } || args["plans"] is not JArray { Count: >= 1 and <= 4 } plans) return false;
            foreach (var item in plans)
            {
                if (item.Type != JTokenType.String || (string?)item is not string plan || string.IsNullOrWhiteSpace(plan) || plan.Length > 1200)
                    return false;
            }
            var rawLabel = trackedName ?? call.GetString("title");
            if (string.IsNullOrEmpty(rawLabel)) return false;
            var label = NormalizeToolName(rawLabel!);
            return label is "mcp_pomp-vs_choose_edit_plan" or "mcp_pomp_vs_choose_edit_plan"
                or "mcp__pomp-vs__choose_edit_plan" or "mcp__pomp_vs__choose_edit_plan"
                or "pomp-vs: choose_edit_plan" or "pomp-vs/choose_edit_plan" or "pomp-vs.choose_edit_plan";
        }

        // ACP session/request_permission may arrive before a tool_call update. Inspect its
        // structured endpoints, never the rendered title, edit text or command.
        internal static bool TargetsKnowledge(string root, JObject call, ToolFileRoots roots)
        {
            var rawName = call.GetString("name");
            var name = rawName != null ? NormalizeToolName(rawName) : null;
            if (name == null ? call.GetString("kind") is not ("edit" or "delete" or "move") : FileMutationKind(name) == null)
                return false;
            bool Reserved(string? path) => path != null && KnowledgeFileGuard.Protected(root, path, roots);
            if (call.GetArray("locations") is JArray locations)
                foreach (var entry in locations.OfType<JObject>())
                    if (Reserved(entry.GetString("path"))) return true;
            if (call.GetArray("content") is JArray blocks)
                foreach (var block in blocks.OfType<JObject>())
                    if (block.GetString("type") == "diff" && Reserved(block.GetString("path"))) return true;
            var args = call.GetObject("rawInput") ?? call.GetObject("args");
            if (args == null) return false;
            var move = call.GetString("kind") == "move" || string.Equals(name, "move_file", StringComparison.OrdinalIgnoreCase);
            foreach (var field in args.Properties())
                if (field.Value.Type == JTokenType.String && Endpoint(field.Name, move, false) != null
                    && Reserved((string?)field.Value)) return true;
            return false;
        }

        internal static string CanonicalToolName(string name, string? host, JObject call)
        {
            name = NormalizeToolName(name);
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
            if (SplitDirectMcpName(name) is { } direct)
                return "mcp__" + NormalizeServerSegment(direct.Name.Substring(0, direct.At)) + "_" + direct.Name.Substring(direct.At + direct.Separator.Length);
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
            if (AcpControlTools.OnlyWaits(host))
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
                    // A chat that keeps its omp session lists omp's own `task`, which stands for Ultra's workers there.
                    if (host is "delegate_task" or "task_status" or "task_cancel" or "run_team" &&
                        (disabledTools.Contains("subagent") || host != "run_team" && disabledTools.Contains("task")))
                        return "Subagent delegation is disabled in the current conversation's tool settings.";
                }
                else
                {
                    if (ExtractExternalMcpServer(name, call) != null)
                    {
                        // A native chat lists each MCP tool by omp's name for it.
                        if (ExternalMcpRefusal(name, call, disabledTools) is string refusal) return refusal;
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
        internal static string? CheckProjectPolicy(string root, string name, string? host, JObject call, ToolFileRoots roots = default)
        {
            // File calls must pass the knowledge guard even without a project policy, before
            // the ACP hook can return auto_approve or force_ask for either endpoint.
            if (FileMutationKind(name) == null && !ProjectExecutionPolicy.Exists(root)) return null;
            if (AcpControlTools.OnlyWaits(host)) return null;

            var policyArgs = new JObject();
            if (call.GetString("path") is string path && path.Length > 0) policyArgs["path"] = path;
            if (call.GetString("destination") is string destination) policyArgs["destination"] = destination;
            if (call.GetString("command") is string command && command.Length > 0) policyArgs["command"] = command;
            if (call.GetString("cwd") is string cwd && cwd.Length > 0) policyArgs["cwd"] = cwd;

            var canonical = CanonicalToolName(name, host, call);
            // The implicit allow of team_message is for POMP's own tool, not for an agent's tool of that name.
            string? Check(string tool) => ProjectExecutionPolicy.CheckTool(root, tool, policyArgs, roots, allowImplicitTeamMessage: host != null);
            static bool NoRule(string reason) => reason.IndexOf("no matching allow rule", StringComparison.OrdinalIgnoreCase) >= 0;
            var error = Check(canonical);
            if (!string.Equals(canonical, name, StringComparison.Ordinal))
            {
                if (error != null && NoRule(error))
                {
                    var rawError = Check(name);
                    // A rule may name an MCP tool as the agent does: its denial counts too.
                    if (rawError == null || !NoRule(rawError)) error = rawError;
                }
                else if (error == null && host == null && SplitDirectMcpName(name) != null && Check(name) is string denied && !NoRule(denied))
                    error = denied;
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
