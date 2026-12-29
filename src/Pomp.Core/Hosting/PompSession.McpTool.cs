using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Permissions;
using Pomp.Tools;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        private sealed class ManageMcpTool : IPreparedHostTool
        {
            private const string Name = "manage_mcp";
            private const string PrivateValues = "Use ${VARIABLE} for env/header values, or Bearer ${VARIABLE} for Authorization. Preserve an existing value with ••••. Enter other values privately in Tools → MCP; never ask for credentials in chat.";
            private readonly PompSession owner;
            public ManageMcpTool(PompSession owner) { this.owner = owner; }
            public HostToolDefinition Definition { get; } = new HostToolDefinition
            {
                Name = Name, Label = "Manage native MCP servers", LoadMode = "discoverable",
                Description = "Use when the user asks to manage POMP MCP. list returns safe metadata, scope, enabled status, hash and restartRequired. For one existing row, pass exact scope/name/expectedHash from list. get returns a sanitized definition (no credential values, raw args or endpoint path/query). create requires an unused scoped name and a server definition; defaults to disabled. update patches the specified fields (supplied args/env/headers replace their whole collection). enable/disable/delete change only configuration, not the engine. test connects to the selected configured server; apply/restart restarts this conversation's engine using its full configuration. These run only after separate approval, when idle: report queued, not success. Never grant trust, run an alternative command, or collect plaintext credentials. " + PrivateValues,
                Parameters = JObject.Parse(@"{'type':'object','additionalProperties':false,'required':['action'],'properties':{
                    'action':{'type':'string','enum':['list','get','create','update','delete','enable','disable','test','apply','restart']},
                    'scope':{'type':'string','enum':['project','user']},'name':{'type':'string','minLength':1,'maxLength':100},
                    'expectedHash':{'type':'string'},'server':{'type':'object','additionalProperties':false,'properties':{
                        'type':{'type':'string','enum':['stdio','http','sse']},'command':{'type':'string'},'args':{'type':'array','items':{'type':'string'}},
                        'url':{'type':'string'},'enabled':{'type':'boolean'},'env':{'type':'object','additionalProperties':{'type':'string'}},
                        'headers':{'type':'object','additionalProperties':{'type':'string'}}}}}}"),
            };
            private static string? Text(JObject obj, string key) => obj[key]?.Type == JTokenType.String ? (string?)obj[key] : null;
            private static PermissionKind Kind(string? action) => action switch
            {
                "list" => PermissionKind.None, "get" => PermissionKind.Other, "test" or "restart" or "apply" => PermissionKind.ProcessExec, _ => PermissionKind.FileWrite,
            };
            public PermissionKind ResolvePermission(HostToolInvocation invocation) => Kind(Text(invocation.Arguments, "action"));
            public Task<PermissionRequest?> DescribePermissionAsync(HostToolInvocation invocation, CancellationToken token) => Task.FromResult<PermissionRequest?>(null);
            public Task<HostToolResult> ExecuteAsync(HostToolInvocation invocation, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (Text(invocation.Arguments, "action") != "list" || invocation.Arguments.Count != 1) return Task.FromResult(HostToolResult.Error("Only list without other fields runs without approval."));
                try
                {
                    lock (owner._stateLock)
                    {
                        var context = owner.CaptureResourceToolContext(invocation);
                        var store = owner.McpFiles(); var view = store.View();
                        var result = new JObject { ["servers"] = new JArray(view.Servers.Select(Metadata)), ["profile"] = store.Profile ?? "default",
                            ["runningProfileMatches"] = store.SameFiles(owner._runningMcpFiles), ["restartRequired"] = owner._mcpRestartRequired, ["complete"] = view.Message == null };
                        if (owner._lastAgentMcp is AgentMcpStatus last && last.Root == context.Root && last.SessionId == context.SessionId && last.Profile == store.Profile)
                            result["lastRuntimeAction"] = new JObject { ["action"] = last.Action, ["name"] = last.Name, ["status"] = last.Status, ["message"] = last.Message };
                        return Task.FromResult(JsonResult(result));
                    }
                }
                catch (Exception) { return Task.FromResult(HostToolResult.Error("Cannot list MCP for this conversation, workspace and active profile.")); }
            }
            public Task<IPreparedHostToolCall> PrepareAsync(HostToolInvocation invocation, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                try { return Task.FromResult<IPreparedHostToolCall>(new Prepared(owner, invocation)); }
                catch (Refusal) { throw; }
                catch (Exception) { throw new Refusal("Cannot prepare this MCP request. Verify the scope, profile, server definition and current hash from list. " + PrivateValues); }
            }
            private sealed class Refusal : InvalidOperationException { internal Refusal(string text) : base(text) { } }
            private static HostToolResult JsonResult(JObject json) => HostToolResult.Text(json.ToString(Formatting.None));
            private static JObject Metadata(McpServerPayload row) => new JObject { ["name"] = row.Name, ["scope"] = row.Scope, ["type"] = row.Type, ["enabled"] = row.Enabled, ["valid"] = row.Error == null, ["hash"] = row.Hash };
            private static string? Origin(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0 && (uri.Scheme == "https" || uri.Scheme == "http") ? uri.GetLeftPart(UriPartial.Authority) : null;
            private static string Executable(string? command)
            {
                if (string.IsNullOrEmpty(command)) return "[withheld]";
                // A shell expression in the command slot is not an executable name to disclose.
                var leaf = command!.Replace('\\', '/').Split('/').Last();
                return Regex.IsMatch(leaf, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,79}\z") ? leaf : "[withheld]";
            }
            private static JObject Sanitized(McpServerPayload row)
            {
                var result = Metadata(row);
                if (row.Error == null)
                {
                    if (row.Type == "stdio") { result["executable"] = Executable(row.Command); result["argumentCount"] = row.Args?.Count ?? 0; }
                    else result["endpointOrigin"] = Origin(row.Url);
                    result["envKeys"] = new JArray(row.Env?.Keys.AsEnumerable() ?? Enumerable.Empty<string>());
                    result["headerKeys"] = new JArray(row.Headers?.Keys.AsEnumerable() ?? Enumerable.Empty<string>());
                }
                return result;
            }
            private static JObject NativeFields(McpServerPayload row)
            {
                var config = new JObject { ["type"] = row.Type };
                if (row.Command != null) config["command"] = row.Command;
                if (row.Args != null) config["args"] = new JArray(row.Args);
                if (row.Url != null) config["url"] = row.Url;
                if (row.Env != null) config["env"] = JObject.FromObject(row.Env);
                if (row.Headers != null) config["headers"] = JObject.FromObject(row.Headers);
                return config;
            }
            private static bool MaskOrReference(string name, JToken token, bool header, McpServerPayload? row)
            {
                if (token.Type != JTokenType.String) return false;
                var value = (string)token!;
                if (value == NativeMcpConfig.Mask) return header ? row?.Headers?.Keys.Contains(name, StringComparer.OrdinalIgnoreCase) == true : row?.Env?.ContainsKey(name) == true;
                if (header && name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) && value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) value = value.Substring(7);
                return Regex.IsMatch(value, @"\A\$\{[A-Za-z_][A-Za-z_0-9]{0,127}\}\z");
            }
            private static JObject Server(JObject patch, McpServerPayload? row)
            {
                if (patch.Count == 0 || patch.Properties().Any(p => p.Name is not ("type" or "command" or "args" or "url" or "env" or "headers") && !(p.Name == "enabled" && row == null))) throw new Refusal("Invalid definition fields. Use enable or disable to change an existing server's switch.");
                var config = row == null ? new JObject { ["enabled"] = false } : NativeFields(row);
                foreach (var p in patch.Properties())
                {
                    if (p.Name is "env" or "headers" && (p.Value is not JObject map || map.Properties().Any(entry => !MaskOrReference(entry.Name, entry.Value, p.Name == "headers", row)))) throw new Refusal(PrivateValues);
                    if (p.Name == "url" && (p.Value.Type != JTokenType.String || Origin((string?)p.Value) == null || ((string)p.Value!).IndexOfAny(new[] { '?', '#' }) >= 0 || ((string)p.Value!).Contains("${"))) throw new Refusal("Use an HTTP(S) endpoint without inline credentials, query, fragment or substitutions. Enter sensitive URLs privately in Tools → MCP.");
                    if (p.Name == "command" && (p.Value.Type != JTokenType.String || ((string)p.Value!).Contains("${")) || p.Name == "args" && (p.Value is not JArray a || a.Any(t => t.Type != JTokenType.String || ((string)t!).Contains("${")))) throw new Refusal("Use a literal executable and argument array. Keep credentials in privately configured env/headers, not the command line.");
                    config[p.Name] = p.Value.DeepClone();
                }
                if (row != null && patch["type"] != null && Text(patch, "type") != row.Type)
                {
                    if (Text(patch, "type") == "stdio") { if (patch["url"] == null) config.Remove("url"); if (patch["headers"] == null) config.Remove("headers"); }
                    else { if (patch["command"] == null) config.Remove("command"); if (patch["args"] == null) config.Remove("args"); if (patch["env"] == null) config.Remove("env"); }
                }
                if ((Text(config, "type") ?? (config["url"] == null ? "stdio" : "http")) is "http" or "sse" &&
                    (patch["env"] is JObject { HasValues: true } || patch["args"] is JArray { HasValues: true }))
                    throw new Refusal("HTTP/SSE servers do not accept process arguments or environment variables. Configure request headers instead.");
                // A retained secret must not silently travel to a model-selected replacement endpoint/program.
                if (row != null && (Text(config, "url") != row.Url || Text(config, "command") != row.Command || !JToken.DeepEquals(config["args"], row.Args == null ? null : new JArray(row.Args))) &&
                    new[] { "env", "headers" }.Any(k => (config[k] as JObject)?.Properties().Any(p => (string?)p.Value == NativeMcpConfig.Mask) == true))
                    throw new Refusal("Cannot redirect preserved private values to a changed command, arguments or URL. Remove them, supply explicit variable references, or edit the destination privately in Tools → MCP.");
                NativeMcpConfig.Validate(config);
                return config;
            }
            private static string PreviewTarget(JObject server)
            {
                var type = Text(server, "type") ?? (server["url"] == null ? "stdio" : "http");
                string preview;
                if (type == "stdio")
                {
                    // Do not quote arbitrary positional arguments, shell snippets, paths or key=value arguments from disk in a transcript.
                    string Argument(string arg) => Regex.IsMatch(arg, @"\A(?:--?[a-zA-Z][a-zA-Z0-9-]{0,32}|@?[a-zA-Z0-9_.-]+(?:/[a-zA-Z0-9_.-]+)?@[0-9]+(?:\.[0-9]+){1,3})\z") ? arg : "[value withheld]";
                    preview = type + " · " + Executable(Text(server, "command")) + " · args: " + (server["args"] is JArray args ? new JArray(args.Values<string>().Select(s => Argument(s!))).ToString(Formatting.None) : "[]");
                }
                else preview = type + " · " + (Origin(Text(server, "url")) ?? "[withheld]") + " (path/query withheld)";
                foreach (var k in new[] { "env", "headers" })
                    if (server[k] is JObject map && map.Count != 0) preview += "\n" + k + ": " + string.Join(", ", map.Properties().Select(p => p.Name + "=" + ((string?)p.Value == NativeMcpConfig.Mask ? "[private]" : (string?)p.Value)));
                return preview;
            }
            private sealed class Prepared : IPreparedHostToolCall
            {
                private readonly PompSession owner;
                private readonly ResourceToolContext context;
                private readonly NativeMcpConfig store;
                private readonly string action;
                private readonly McpCommandPayload command = new McpCommandPayload();
                private readonly string? revision;
                private int used;
                private bool Restart => action is "apply" or "restart";
                private bool Runtime => Restart || action == "test";
                internal Prepared(PompSession owner, HostToolInvocation invocation)
                {
                    this.owner = owner;
                    var args = invocation.Arguments;
                    action = Text(args, "action") ?? "";
                    if (action is not ("get" or "create" or "update" or "delete" or "enable" or "disable" or "test" or "apply" or "restart")) throw new Refusal("Unknown MCP action.");
                    if (args.Properties().Any(p => p.Name != "action" && (Restart || p.Name is not ("scope" or "name") && !(p.Name == "expectedHash" && action != "create") && !(p.Name == "server" && action is "create" or "update")))) throw new Refusal("Unexpected fields for this MCP action.");
                    lock (owner._stateLock)
                    {
                        context = owner.CaptureResourceToolContext(invocation); store = owner.McpFiles();
                        CheckScope();
                    }
                    string detail;
                    if (Restart)
                    {
                        lock (ToolResourceFiles.Gate)
                        {
                            revision = store.SnapshotHash(); var view = store.View();
                            if (view.Message != null || view.Servers.Any(s => s.Error != null) || revision != store.SnapshotHash()) throw new Refusal("Cannot preview the complete native configuration. Review Tools → MCP before restarting.");
                            var preview = owner.IsAcp
                                ? PompLanguage.Pick("응답이 끝난 뒤 다음 활성 MCP 서버와 함께 Antigravity 세션을 다시 시작합니다:", "After the turn, restart the Antigravity session with these enabled MCP servers:")
                                : PompLanguage.Pick("응답이 끝난 뒤 이 대화의 엔진을 다시 시작합니다. 프로젝트·사용자 설정과 시작 확장도 다시 불러옵니다. 활성 네이티브 서버:", "After the turn, restart this conversation's engine with its project/user settings and startup extensions. Enabled native servers:");
                            detail = preview + "\n" + string.Join("\n", view.Servers.Where(s => s.Enabled).Select(s => s.Scope + "/" + s.Name + ": " + PreviewTarget(NativeFields(s))));
                        }
                    }
                    else
                    {
                        command.Scope = Text(args, "scope"); command.Name = Text(args, "name"); NativeMcpConfig.ValidateName(command.Name ?? "");
                        if (command.Scope is not ("project" or "user")) throw new Refusal("Choose an explicit project or user scope.");
                        command.Action = action is "create" or "update" ? "save" : action;
                        command.ExpectedHash = Text(args, "expectedHash");
                        McpServerPayload? row;
                        lock (ToolResourceFiles.Gate)
                        {
                            // User toggles can also depend on a project fallback that the user-row CAS does not cover.
                            if (action is not ("get" or "test")) revision = store.SnapshotHash();
                            row = FindRow();
                        }
                        if (action is "create" or "update") command.Server = Server(args["server"] as JObject ?? throw new Refusal("Supply an MCP server definition."), row);
                        if (action == "create" && store.EnabledOnCreate(command.Name!, command.Server!) != (bool)command.Server!["enabled"]!)
                            throw new Refusal("This name's existing profile-wide switch conflicts with the requested enabled state. Choose a different name or review the override in Tools → MCP.");
                        if (action == "test") CheckTestable();
                        var target = command.Server ?? (row?.Error == null && row != null ? NativeFields(row) : null);
                        detail = "Scope: " + (command.Scope == "user" ? "user (all workspaces using this profile)" : "project (this workspace)") + "\nServer: " + command.Name + "\n" + (target == null ? "[invalid definition]" : PreviewTarget(target)) + "\n" + (action switch
                        {
                            "get" => "Share only the sanitized executable name or endpoint origin, argument count and env/header names with the agent.",
                            "test" => "After this turn, run the configured stdio process or connect to the endpoint with its configured credentials and list its tools. No other server is substituted.",
                            "enable" or "disable" => "Change the saved switch (including native name-wide overrides where applicable). Does not start or stop a server now.",
                            "delete" => "Delete only this definition; a same-name fallback from another scope may become active. Does not restart the engine.",
                            _ => "Save the definition; no test, engine restart or workspace trust grant. " + (action == "create" ? "Enabled: " + ((bool?)command.Server!["enabled"] == true ? "yes" : "no") : "The existing enabled switch is unchanged."),
                        });
                    }
                    if (Runtime) { CheckRuntimePolicy(); RequireTrust(); }
                    if (detail.Length > 16000) throw new Refusal("The complete approval preview is too large. Review this configuration privately in Tools → MCP.");
                    Permission = new PermissionRequest { Source = PermissionSource.HostTool, ToolName = Name, Kind = Kind(action), RequiresUserDecision = false, CanRemember = false,
                        Title = PompLanguage.Pick("MCP 요청을 한 번 허용할까요?", "Allow this MCP action once?") + " · " + action, Target = command.Name ?? "engine",
                        Message = "Workspace: " + context.Root + "\nProfile: " + (store.Profile ?? "default") + "\nAction: " + action + "\n" + detail };
                }
                private McpServerPayload? FindRow()
                {
                    var view = store.View(); var row = view.Servers.FirstOrDefault(s => s.Name == command.Name && s.Scope == command.Scope);
                    if (action == "create")
                    {
                        if (row != null || view.Message != null) throw new Refusal("The name is already used or the configuration cannot be listed completely.");
                        return null;
                    }
                    if (row == null || row.Hash == null || row.Hash != command.ExpectedHash || row.Error != null && action is not ("get" or "delete")) throw new Refusal("The MCP row is missing, invalid or changed. List again and select its exact scope, name and hash.");
                    return row;
                }
                private void CheckScope(bool afterTurn = false)
                {
                    owner.CheckResourceToolContext(context, afterTurn);
                    var active = owner.McpFiles();
                    if (active.Profile != store.Profile || owner._runningMcpFiles?.Profile != store.Profile || !store.SameFiles(active) || !store.SameFiles(owner._runningMcpFiles)) throw new Refusal("The engine's active profile changed. This approval is no longer valid.");
                }
                private void CheckTestable()
                {
                    if (owner.IsAcp) throw new Refusal("MCP server testing requires a native omp engine. Save changes and use apply or restart to load the server in Antigravity.");
                    try { store.CheckTestTarget(command); }
                    catch (Exception) { throw new Refusal("Cannot uniquely test this enabled native row. Check the hash, both scopes, and that the exact name has no spaces."); }
                }
                private void RequireTrust()
                {
                    try { owner.RequireMcpTrust(context.Root); }
                    catch (Exception) { throw new Refusal("Review and trust the current workspace configuration in POMP before connecting or restarting. The tool cannot grant trust."); }
                }
                private void CheckRuntimePolicy()
                {
                    if (owner.AutomationApprovalBlock() != null || ProjectExecutionPolicy.CheckTool(context.Root, Name, new JObject { ["action"] = action }) != null || ProjectExecutionPolicy.CheckHostPermission(context.Root, PermissionKind.ProcessExec) != null)
                        throw new Refusal("Current project or automation policy blocks this MCP runtime action.");
                }
                public PermissionRequest Permission { get; }
                public void Dispose() { }
                public Task<HostToolResult> ExecuteAsync(CancellationToken token)
                {
                    token.ThrowIfCancellationRequested();
                    if (Interlocked.Exchange(ref used, 1) != 0) return Task.FromResult(HostToolResult.Error("This MCP approval was already used."));
                    try
                    {
                        if (Runtime)
                        {
                            RequireTrust(); CheckRuntimePolicy();
                            lock (owner._stateLock)
                            {
                                CheckScope(); CheckRuntimeTarget();
                                if (owner._agentMcpPending) throw new Refusal("A previously approved MCP runtime action is still pending in this conversation.");
                                owner._agentMcpPending = true;
                                owner._lastAgentMcp = Status("queued", "Waiting for the approved turn to settle.");
                            }
                            _ = RunAfterTurnAsync(owner._disposeCts.Token);
                            var queuedMessage = Restart
                                ? "Approved and queued. POMP will restart automatically once this turn finishes and report the result in this chat. Do not ask the user to approve or restart manually."
                                : "Approved and queued. POMP will run the test automatically once this turn finishes and report the result in this chat.";
                            return Task.FromResult(JsonResult(new JObject { ["action"] = action, ["status"] = "queued", ["message"] = queuedMessage }));
                        }
                        if (action == "get")
                            lock (owner._stateLock) { CheckScope(); return Task.FromResult(JsonResult(Sanitized(FindRow()!))); }
                        try
                        {
                            owner.ChangeMcp(store, command.Scope, () =>
                            {
                                lock (owner._stateLock)
                                {
                                    token.ThrowIfCancellationRequested(); CheckScope();
                                    lock (ToolResourceFiles.Gate)
                                    {
                                        if (store.SnapshotHash() != revision) throw new Refusal("Configuration changed after the approval preview. List again.");
                                        store.Mutate(command);
                                    }
                                }
                            }, preserveTrust: false);
                        }
                        finally { owner.RefreshMcp(); owner.RefreshCatalog(); }
                        return Task.FromResult(JsonResult(new JObject { ["action"] = action, ["scope"] = command.Scope, ["name"] = command.Name, ["status"] = "saved", ["restartRequired"] = owner.McpView().RestartRequired }));
                    }
                    catch (Refusal ex) { return Task.FromResult(HostToolResult.Error(ex.Message)); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception) { return Task.FromResult(HostToolResult.Error("Could not complete the MCP action. Check the current scope/profile, list again for a fresh hash, and review Tools → MCP.")); }
                }
                private void CheckRuntimeTarget()
                {
                    if (Restart) { if (revision != store.SnapshotHash()) throw new Refusal("MCP settings changed after the restart preview. Request a new approval."); }
                    else CheckTestable();
                }
                private AgentMcpStatus Status(string status, string message) => new AgentMcpStatus(context.Root, context.SessionId, store.Profile, action, command.Name, status, message);
                private bool Busy()
                {
                    if (owner.HasWorkAtRisk) return true;
                    lock (owner._stateLock) return owner.ResourcesBusyLocked() || !owner._chatEngineSettled || owner._pendingSessionChange != null;
                }
                private bool restartedTab;
                // Null means more work arrived before dispatch. A failed precondition is terminal, never a retry.
                private async Task<string?> RunWhenIdleAsync(CancellationToken lifetime)
                {
                    OmpConnection? nativeConn;
                    bool standaloneAcp;
                    string? restoreAcpModel = null, restoreAcpThinking = null;
                    lock (owner._stateLock)
                    {
                        CheckScope(afterTurn: true);
                        standaloneAcp = owner.IsAcp;
                        nativeConn = context.NativeOrigin ?? (standaloneAcp ? null : owner._epochConnection);
                        if (Restart && !standaloneAcp && owner.AcpSelected)
                        {
                            restoreAcpModel = owner._acpDisplayModel?.Id;
                            restoreAcpThinking = owner._acpDisplayThinking;
                        }
                    }
                    if (nativeConn == null && !standaloneAcp) throw new Refusal("The native omp engine is no longer connected.");
                    if (Busy()) return null;
                    if (nativeConn != null)
                    {
                        var state = await ReadPlanStateAsync(nativeConn, lifetime, context.SessionId, idle: false).ConfigureAwait(false);
                        if (state["isSettled"]?.Type != JTokenType.Boolean || !(bool)state["isSettled"]! || PlanStateWorking(state) || Busy()) return null;
                    }
                    CheckRuntimePolicy(); CheckRuntimeTarget(); RequireTrust();
                    lock (owner._stateLock) CheckScope(afterTurn: true);
                    if (Busy()) return null;
                    if (Restart)
                    {
                        lock (owner._stateLock)
                        {
                            CheckScope(afterTurn: true);
                            owner._approvedMcpLaunch = new ApprovedMcpLaunch(store, revision!);
                        }
                        try { await owner.RestartAsync(lifetime).ConfigureAwait(false); }
                        finally { lock (owner._stateLock) owner._approvedMcpLaunch = null; }
                        lock (owner._stateLock)
                        {
                            if (standaloneAcp)
                            {
                                if (owner.ChatBridgeState != BridgeState.Running || ReferenceEquals(context.AcpClient, owner._acpClient) || !store.SameFiles(owner._runningMcpFiles))
                                    throw new Refusal("The requested Antigravity session/profile did not restart. See session status and workspace trust in POMP.");
                                restartedTab = true;
                                return PompLanguage.Pick("Antigravity 세션을 다시 시작했어요.", "Antigravity session restarted.");
                            }
                            if (owner._bridge.State != BridgeState.Running || ReferenceEquals(nativeConn, owner._epochConnection) || !store.SameFiles(owner._runningMcpFiles)) throw new Refusal("The requested engine/profile did not restart. See engine status and workspace trust in POMP.");
                            restartedTab = true;
                        }
                        if (restoreAcpModel != null)
                        {
                            // OnRunning already queued RecoverSessionAsync; this runs right after recovery to keep the selected Antigravity model with the refreshed MCP servers.
                            _ = owner._commands.Enqueue(async () =>
                            {
                                try
                                {
                                    bool shouldRestore;
                                    lock (owner._stateLock)
                                        shouldRestore = !owner.IsAcp && !owner.AcpSelected && owner._acpClient == null &&
                                            owner._workingDirectory == context.Root && owner._info.SessionId == context.SessionId &&
                                            owner._bridge.State == BridgeState.Running && owner._recoveryStatus == "ready";
                                    if (!shouldRestore) return;
                                    await owner.SelectAcpModelAsync(restoreAcpModel, owner._disposeCts.Token).ConfigureAwait(false);
                                    if (!string.IsNullOrWhiteSpace(restoreAcpThinking))
                                    {
                                        AgentClients.AcpClient? client;
                                        lock (owner._stateLock) client = owner._acpClient;
                                        if (client != null && client.Thinking != restoreAcpThinking)
                                        {
                                            await client.SetThinkingAsync(restoreAcpThinking!, owner.CurrentEpochToken()).ConfigureAwait(false);
                                            owner.PublishAcpInfo();
                                        }
                                    }
                                }
                                catch (Exception ex) when (!(ex is OperationCanceledException))
                                {
                                    owner._logger.Warn("Could not restore Antigravity model after MCP restart: " + ex.Message);
                                }
                            });
                        }
                        return PompLanguage.Pick("엔진을 다시 시작했어요. 각 MCP 서버의 연결 상태는 개별 테스트로 확인하세요.", "Engine restarted. Test individual servers to confirm connectivity.");
                    }
                    await owner.TestMcpAsync(command, () =>
                    {
                        CheckScope(afterTurn: true);
                        if (owner.ResourcesBusyLocked() || owner._info.HasPendingAsyncWork || !owner._chatEngineSettled) throw new Refusal("The conversation became busy before the MCP test.");
                    }, () =>
                    {
                        CheckRuntimePolicy();
                        if (Busy()) throw new Refusal("Another task became active before the MCP test.");
                    }).ConfigureAwait(false);
                    return PompLanguage.Pick("서버 연결 및 도구 목록 조회를 확인했어요.", "Connected and listed tools.");
                }
                private static string RuntimeFailure(Exception error) => error is Refusal ? error.Message : "Not completed. The conversation, profile, configuration, trust or server availability changed. Check Tools → MCP.";
                private async Task RunAfterTurnAsync(CancellationToken lifetime)
                {
                    var clock = Stopwatch.StartNew(); var refresh = TimeSpan.Zero;
                    string? status = null; var success = false;
                    try
                    {
                        // Never wait on the engine or command queue from the host-tool call that the engine awaits.
                        while (status == null)
                        {
                            await Task.Delay(250, lifetime).ConfigureAwait(false);
                            lock (owner._stateLock) owner.CheckResourceToolContext(context, afterTurn: owner._turns.Count == 0, waitingToSettle: true);
                            if (clock.Elapsed > TimeSpan.FromMinutes(5)) throw new Refusal("The engine did not become idle within five minutes. The approval expired without running the action.");
                            if (Busy())
                            {
                                if (!owner.IsAcp && clock.Elapsed >= refresh) { refresh = clock.Elapsed + TimeSpan.FromSeconds(3); owner.RequestInfoRefresh(); }
                                continue;
                            }
                            await owner._commands.Enqueue(async () =>
                            {
                                // SerialQueue logs and consumes exceptions; capture the outcome here before it reaches the queue.
                                try { status = await RunWhenIdleAsync(lifetime).ConfigureAwait(false); success = status != null; }
                                catch (Exception ex) { status = RuntimeFailure(ex); }
                            }).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
                    catch (Exception ex) { status = RuntimeFailure(ex); }
                    finally
                    {
                        lock (owner._stateLock)
                        {
                            owner._agentMcpPending = false;
                            if (status != null) owner._lastAgentMcp = Status(success ? "completed" : "failed", status);
                        }
                    }
                    if (!lifetime.IsCancellationRequested)
                    {
                        bool sameTab;
                        lock (owner._stateLock)
                        {
                            sameTab = context.Root == owner._workingDirectory && (context.SessionId == owner._info.SessionId || Restart && success && (owner._sessionSwitchUncertain || restartedTab));
                        }
                        if (sameTab) owner.PostNotice(success ? "info" : "warning", "MCP " + action + (command.Name == null ? "" : " · " + command.Name) + ": " + status);
                        owner.RefreshMcp();
                    }
                }
            }
        }
        private sealed record AgentMcpStatus(string Root, string SessionId, string? Profile, string Action, string? Name, string Status, string Message);
        private bool _agentMcpPending;
        private AgentMcpStatus? _lastAgentMcp;
        private sealed record ApprovedMcpLaunch(NativeMcpConfig Store, string Revision);
        private ApprovedMcpLaunch? _approvedMcpLaunch;

        // Restart resolves the actual working directory again, after the old process has stopped.
        // A valid trust grant for another directory or profile is not approval to launch it.
        private void CheckApprovedMcpLaunch(string root)
        {
            ApprovedMcpLaunch? pin;
            lock (_stateLock) pin = _approvedMcpLaunch;
            if (pin == null) return;
            var launch = new NativeMcpConfig(root, _options.UserHome, OmpProfile(), Path.Combine(_environment.DataDirectory, "workspace"));
            if (launch.Profile != pin.Store.Profile || !launch.SameFiles(pin.Store) || launch.SnapshotHash() != pin.Revision)
                throw new InvalidOperationException("The approved MCP launch scope or configuration changed. Engine launch refused.");
        }
    }
}
