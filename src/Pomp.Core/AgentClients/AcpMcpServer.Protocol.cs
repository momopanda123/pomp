using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Hosting;
using Pomp.Internal;
using Pomp.Json;
using Pomp.Protocol;
using Pomp.Tools;

namespace Pomp.AgentClients
{
    internal sealed partial class AcpMcpServer
    {
        internal static bool IsKnowledgeTool(string name) => name is "manage_knowledge" or "propose_knowledge";

        internal static bool IsChatOnlyHostTool(string name) => IsKnowledgeTool(name) || name is
            "manage_skills" or "manage_mcp" or "present_case_feedback" or "request_goal_run" or "chat_sessions";

        internal bool OwnsOrigin(object? origin) => origin is McpSession session && session.BelongsTo(this);

        private bool Offered(HostToolDefinition tool) => tool.Hidden != true && tool.Name != HostToolNames.RemoveProjectFile &&
            (HostToolNames.All.Contains(tool.Name) || tool.Name == "search_codebase" ||
                (_control != null && (tool.Name == "build_codebase_context" || IsChatOnlyHostTool(tool.Name)))) &&
            EditGate?.AllowsHost(tool.Name) != false && _allowed(tool.Name) &&
            (_toolPolicy?.Invoke() ?? AcpToolPolicy.All).AllowsHostTool(tool.Name, _readOnlyRun?.Invoke() == true, _disabledTools?.Invoke());

        private bool ControlOffered(HostToolDefinition tool)
        {
            if (_control == null || EditGate?.AllowsHost(tool.Name) == false) return false;
            var readOnly = _readOnlyRun?.Invoke() == true || (_toolPolicy?.Invoke()?.IsReadOnly == true);
            if (tool.Name == AcpControlTools.Computer && (_desktopClient == null || readOnly)) return false;
            if (readOnly && tool.Name is "delegate_task" or "task_status" or "task_cancel" or "run_team") return false;
            return true;
        }

        private bool WaitOffered => EditGate?.AllowsHost(AcpControlTools.WaitForCall) != false;

        /// <summary>
        /// agy abandons a tool call after 3 minutes, whatever progress it reports, and cancels it. Answer earlier instead: the
        /// operation goes on and <see cref="AcpControlTools.WaitForCall"/> collects its result.
        /// </summary>
        internal static TimeSpan CallSlice { get; set; } = TimeSpan.FromSeconds(150);

        // Only the definitions exposed by this MCP endpoint belong in ACP's estimate.
        // The orchestration tools are MCP-only; the registry subset is the VS host share.
        internal (long Host, long Mcp) DefinitionTokens()
        {
            static long Count(HostToolDefinition tool) => PompSession.EstimateTokens(tool.Name)
                + PompSession.EstimateTokens(tool.Description) + PompSession.EstimateTokens(tool.Parameters.ToString(Formatting.None));
            return (_registry.GetDefinitions().Where(Offered).Sum(Count), AcpControlTools.Definitions.Where(ControlOffered).Sum(Count)
                + (WaitOffered ? Count(AcpControlTools.WaitForCallDefinition) : 0));
        }

        private static JObject ToolEntry(HostToolDefinition tool, bool readOnly)
        {
            var entry = new JObject { ["name"] = tool.Name, ["description"] = tool.Description, ["inputSchema"] = tool.Parameters.DeepClone() };
            if (readOnly)
                entry["annotations"] = new JObject { ["readOnlyHint"] = true, ["destructiveHint"] = false };
            return entry;
        }

        private JObject Tools()
        {
            var tools = new JArray();
            foreach (var entry in AcpControlTools.Definitions)
                if (ControlOffered(entry))
                    tools.Add(ToolEntry(entry, entry.Name is "choose_edit_plan" or "current_time" or "sleep" or "task_status"));
            if (WaitOffered) tools.Add(ToolEntry(AcpControlTools.WaitForCallDefinition, readOnly: true));
            foreach (var tool in _registry.GetDefinitions())
            {
                if (!Offered(tool)) continue;
                tools.Add(ToolEntry(tool, AcpEditGate.ReadOnly(tool.Name)));
            }
            return new JObject { ["tools"] = tools };
        }

        private const int MaxRequestBytes = 2 * 1024 * 1024;
        private const int MaxSessions = 16;
        private const string SessionHeader = "Mcp-Session-Id";

        /// <summary>The CLI asked for the tools. Until then a new session has none, and agy never adds them later.</summary>
        internal bool Discovered { get; private set; }

        private static HttpListener Listen(out string url)
        {
            for (var attempt = 0; ; attempt++)
            {
                var free = new TcpListener(IPAddress.Loopback, 0);
                free.Start();
                url = "http://127.0.0.1:" + ((IPEndPoint)free.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/";
                free.Stop();
                var listener = new HttpListener { IgnoreWriteExceptions = true };
                listener.Prefixes.Add(url);
                try
                {
                    listener.Start();
                    return listener;
                }
                catch (HttpListenerException) when (attempt < 10) { listener.Close(); } // Another program took the port in between.
            }
        }

        private async Task AcceptHttpAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    HttpListenerContext context;
                    try { context = await _http.GetContextAsync().ConfigureAwait(false); }
                    catch (HttpListenerException ex) when (!_stop.IsCancellationRequested && _http.IsListening)
                    {
                        // One failed connection must not take the tools away from the rest of the conversation.
                        _logger.Debug("ACP MCP connection failed: " + ex.Message);
                        await Task.Delay(100, _stop.Token).ConfigureAwait(false);
                        continue;
                    }
                    ServeHttpAsync(context).Forget(_logger, "ACP MCP request");
                }
            }
            catch (Exception ex) when (_stop.IsCancellationRequested &&
                ex is HttpListenerException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { }
        }

        private bool Authorized(HttpListenerRequest request)
        {
            // A browser page can reach the loopback interface; it always states its origin. agy does not.
            if (request.Headers["Origin"] != null || request.Headers["Authorization"] is not { } value || value.Length != _authorization.Length) return false;
            var difference = 0;
            for (var i = 0; i < value.Length; i++) difference |= value[i] ^ _authorization[i];
            return difference == 0;
        }

        // Streamable HTTP with plain JSON replies: one POST per message and no server-initiated stream.
        private async Task ServeHttpAsync(HttpListenerContext context)
        {
            var response = context.Response;
            try
            {
                var request = context.Request;
                var sessionId = request.Headers[SessionHeader];
                if (!Authorized(request)) { response.StatusCode = 401; return; }
                if (request.HttpMethod == "DELETE")
                {
                    if (sessionId != null && _sessions.TryRemove(sessionId, out var ended)) ended.Close();
                    response.StatusCode = 204;
                    return;
                }
                if (request.HttpMethod != "POST")
                {
                    response.StatusCode = 405;
                    response.AddHeader("Allow", "POST, DELETE");
                    return;
                }
                JObject? reply;
                if (await ReadAsync(request).ConfigureAwait(false) is not { } text) { response.StatusCode = 413; return; }
                JObject? message = null;
                try { message = PompJson.ParseObject(text); } catch (JsonException) { }
                if (message == null)
                {
                    response.StatusCode = 400;
                    reply = Error(null, -32700, "Parse error");
                }
                else if (message["method"] is JValue { Value: "initialize" })
                {
                    var session = new McpSession(this);
                    reply = await session.HandleAsync(message).ConfigureAwait(false);
                    if (reply?["result"] != null)
                    {
                        // Sessions at work are never closed, so the count can pass the limit until they are idle.
                        foreach (var idle in _sessions)
                        {
                            if (_sessions.Count < MaxSessions) break;
                            if (idle.Value.Idle && _sessions.TryRemove(idle.Key, out var old)) old.Close();
                        }
                        var id = Guid.NewGuid().ToString("N");
                        _sessions[id] = session;
                        if (_stop.IsCancellationRequested) session.Close(); // Dispose may have closed the sessions just before.
                        response.AddHeader(SessionHeader, id);
                    }
                }
                else if (sessionId == null)
                {
                    // agy first probes for a newer protocol without a session. It falls back to initialize.
                    reply = message["id"] == null ? null : Error(McpSession.RequestId(message["id"]), -32601, "Initialize first");
                }
                else if (_sessions.TryGetValue(sessionId, out var session)) reply = await session.HandleAsync(message).ConfigureAwait(false);
                else { response.StatusCode = 404; return; }

                if (reply == null) { response.StatusCode = 202; return; }
                var bytes = Encoding.UTF8.GetBytes(reply.ToString(Formatting.None));
                response.ContentType = "application/json";
                response.ContentLength64 = bytes.Length;
                await response.OutputStream.WriteAsync(bytes, 0, bytes.Length, _stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }
            finally
            {
                try { response.Close(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
            }
        }

        private async Task<string?> ReadAsync(HttpListenerRequest request)
        {
            if (request.ContentLength64 > MaxRequestBytes) return null;
            using var body = new MemoryStream();
            var buffer = new byte[16 * 1024];
            for (int count; (count = await request.InputStream.ReadAsync(buffer, 0, buffer.Length, _stop.Token).ConfigureAwait(false)) > 0;)
            {
                if (body.Length + count > MaxRequestBytes) return null;
                body.Write(buffer, 0, count);
            }
            return Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length);
        }

        private static JObject Result(object id, JObject result) => new JObject { ["jsonrpc"] = "2.0", ["id"] = new JValue(id), ["result"] = result };
        private static JObject Error(object? id, int code, string message) => new JObject
        {
            ["jsonrpc"] = "2.0", ["id"] = new JValue(id), ["error"] = new JObject { ["code"] = code, ["message"] = message },
        };

        // One MCP client. Request ids are unique only within it: agy and its subagents may each connect.
        private sealed class McpSession
        {
            private sealed class Pending
            {
                internal readonly string HostId = "acp-mcp-" + Guid.NewGuid().ToString("N");
                internal readonly TaskCompletionSource<bool> Cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            private readonly AcpMcpServer _server;
            private readonly CancellationTokenSource _close = new CancellationTokenSource();
            private readonly CancellationToken _closed;
            private readonly ConcurrentDictionary<object, Pending> _pending = new ConcurrentDictionary<object, Pending>();
            // Calls answered with "still running", by HostId. Their turn's end cancels them and removes them, collected or not.
            private readonly ConcurrentDictionary<string, (string Name, Task<JObject?> Work, CancellationToken Turn)> _running =
                new ConcurrentDictionary<string, (string, Task<JObject?>, CancellationToken)>(StringComparer.Ordinal);

            internal McpSession(AcpMcpServer server)
            {
                _server = server;
                _closed = _close.Token;
            }

            internal bool BelongsTo(AcpMcpServer server) => ReferenceEquals(_server, server);

            internal bool Idle => _pending.IsEmpty && _running.IsEmpty;
            internal void Close() => _close.Cancel();

            /// <summary>The reply, or null for a notification and for a request its client gave up on.</summary>
            internal Task<JObject?> HandleAsync(JObject message) => Route(message, out var answer) is { } reply ? Task.FromResult<JObject?>(reply) : answer ?? Task.FromResult<JObject?>(null);

            internal static object? RequestId(JToken? token) => token is JValue { Value: long or string { Length: <= 256 } } value ? value.Value : null;

            private JObject? Route(JObject message, out Task<JObject?>? answer)
            {
                answer = null;
                if (message["jsonrpc"] is not JValue { Value: "2.0" } || message["method"] is not JValue { Value: string method })
                    return Error(null, -32600, "Invalid request");
                var parameters = message["params"] as JObject;
                if (message["id"] == null)
                {
                    if (method == "notifications/cancelled" && RequestId(parameters?["requestId"]) is object target && _pending.TryGetValue(target, out var pending))
                    {
                        // For wait_for_call this reaches no operation: giving up on a wait leaves the awaited call running.
                        pending.Cancelled.TrySetResult(true);
                        Cancel(pending);
                    }
                    return null;
                }
                var id = RequestId(message["id"]);
                if (id == null) return Error(null, -32600, "Invalid request id");
                if (method == "ping") return Result(id, new JObject());
                if (method == "initialize")
                {
                    if (parameters?["protocolVersion"] is not JValue { Value: string version }) return Error(id, -32602, "Missing protocolVersion");
                    return Result(id, new JObject
                    {
                        ["protocolVersion"] = version is "2024-11-05" or "2025-03-26" or "2025-06-18" ? version : "2025-11-25",
                        ["capabilities"] = new JObject { ["tools"] = new JObject() },
                        ["serverInfo"] = new JObject { ["name"] = Name, ["version"] = "1.0" },
                    });
                }
                if (method == "tools/list")
                {
                    _server.Discovered = true;
                    return Result(id, _server.Tools());
                }
                if (method != "tools/call") return Error(id, -32601, "Method not found");
                if (parameters == null || parameters["name"] is not JValue { Value: string name } || name.Length > 128 || parameters["arguments"] is not (null or JObject))
                    return Error(id, -32602, "Invalid tool arguments");
                var turn = _server._turnToken();
                if (turn.IsCancellationRequested || _closed.IsCancellationRequested)
                    return Error(id, -32000, PompLanguage.Pick("진행 중인 요청이 없어요.", "No active turn."));
                if (name == AcpControlTools.WaitForCall)
                {
                    if (!_server.WaitOffered || parameters["arguments"] is not JObject { Count: 1 } target ||
                        target["callId"] is not JValue { Value: string callId } || !_running.TryGetValue(callId, out var running) || running.Turn != turn)
                        return Error(id, -32602, "Unknown callId for this request.");
                    var waiter = new Pending();
                    if (!_pending.TryAdd(id, waiter)) return Error(id, -32600, "Duplicate request id");
                    answer = AnswerAsync(id, waiter, callId, running.Name, running.Work, turn);
                    return null;
                }
                // Discovery is cached by agy. Check the current turn's authority again,
                // including for controls that bypass the VS tool dispatcher.
                var definition = AcpControlTools.Definitions.FirstOrDefault(t => t.Name == name);
                var control = definition != null;
                if (control ? !_server.ControlOffered(definition!) : !_server._registry.TryGet(name, out var tool) || !_server.Offered(tool.Definition))
                    return Error(id, -32602, PompLanguage.Pick("알 수 없거나 비활성화된 도구예요.", "Unknown or disabled tool."));

                if (name == AcpControlTools.Computer)
                {
                    // agy adds these outside the model's arguments. A CLI subagent can share the
                    // root's MCP connection but cannot act as that root, even with the button on.
                    var session = _server._desktopClient?.SessionId;
                    if (!control || string.IsNullOrEmpty(session) || parameters["_meta"] is not JObject meta ||
                        meta["antigravity.google/conversation_id"] is not JValue { Value: string caller } || caller != session ||
                        meta["antigravity.google/root_conversation_id"] is not JValue { Value: string root } || root != session)
                        return Error(id, -32602, "Desktop control requires the active top-level conversation.");
                }
                if (IsChatOnlyHostTool(name) && parameters["_meta"] is JObject chatMeta)
                {
                    // A CLI subagent shares the root's MCP connection, but these POMP tools belong to the top-level chat.
                    var caller = chatMeta["antigravity.google/conversation_id"] is JValue { Value: string callerId } ? callerId : null;
                    var root = chatMeta["antigravity.google/root_conversation_id"] is JValue { Value: string rootId } ? rootId : null;
                    var session = _server._sessionClient?.SessionId;
                    if ((caller != null && root != null && caller != root) ||
                        (!string.IsNullOrEmpty(session) && ((caller != null && caller != session) || (root != null && root != session))))
                        return Error(id, -32602, "This POMP tool requires the active top-level conversation.");
                }
                // agy runs a tool whose hook took too long, so what the hook refuses is refused here too.
                if ((!control || name is "delegate_task" or "run_team") && _server.EditGate is { Permitted: false } &&
                    !AcpEditGate.ReadOnly(name) && !IsChatOnlyHostTool(name))
                    return Result(id, AcpEditGate.Denied());
                var arguments = parameters["arguments"] as JObject ?? new JObject();
                if (control && _server.EditGate?.CheckPolicy("call_mcp_tool", name, arguments) is string blocked)
                    return Error(id, -32602, blocked);
                if (!_server._calls.Wait(0))
                    return Error(id, -32000, PompLanguage.Pick("실행 중인 도구가 너무 많아요.", "Too many concurrent tool calls."));
                var call = new Pending();
                if (!_pending.TryAdd(id, call))
                {
                    _server._calls.Release();
                    return Error(id, -32600, "Duplicate request id");
                }
                answer = AnswerAsync(id, call, call.HostId, name, RunAsync(call, name, arguments, turn, control), turn);
                return null;
            }

            private void Cancel(Pending call) => _server._dispatcher.HandleCancel(new HostToolCancelFrame { TargetId = call.HostId }, this);

            /// <summary>Exactly one reply per request, before agy gives up on it: the result, or how to keep waiting for it.</summary>
            private async Task<JObject?> AnswerAsync(object id, Pending request, string callId, string name, Task<JObject?> work, CancellationToken turn)
            {
                try
                {
                    using (var wait = CancellationTokenSource.CreateLinkedTokenSource(_closed))
                    {
                        await Task.WhenAny(work, request.Cancelled.Task, Task.Delay(CallSlice, wait.Token)).ConfigureAwait(false);
                        wait.Cancel();
                    }
                    if (_closed.IsCancellationRequested || request.Cancelled.Task.IsCompleted)
                    {
                        work.Observe();
                        return null;
                    }
                    if (work.IsCompleted)
                    {
                        _running.TryRemove(callId, out _);
                        return await work.ConfigureAwait(false) is { } result && !turn.IsCancellationRequested ? Result(id, result)
                            : Error(id, -32800, PompLanguage.Pick("도구 호출이 취소됐어요.", "Tool call cancelled."));
                    }
                    if (_running.TryAdd(callId, (name, work, turn))) turn.Register(() => _running.TryRemove(callId, out _));
                    work.Observe();
                    return Result(id, new JObject
                    {
                        ["isError"] = false,
                        ["content"] = new JArray(new JObject
                        {
                            ["type"] = "text",
                            ["text"] = name + " is still running, or waiting for the user's approval. Do not call it again and do not end this request. Call "
                                + AcpControlTools.WaitForCall + " with callId " + callId + " until it returns the result.",
                        }),
                    });
                }
                finally { _pending.TryRemove(id, out _); }
            }

            /// <summary>The tool's MCP result, or null when it was cancelled.</summary>
            private async Task<JObject?> RunAsync(Pending call, string name, JObject arguments, CancellationToken turn, bool control)
            {
                try
                {
                    JObject? result = null;
                    _server._onToolCall?.Invoke(name, call.HostId);
                    var frame = new HostToolCallFrame { Id = call.HostId, ToolCallId = call.HostId, ToolName = name, Arguments = arguments };
                    // HandleCallAsync registers the call before its first yield. Register cancellation afterwards
                    // so even a token cancelled during registration finds the correct call in the dispatcher.
                    var dispatch = _server._dispatcher.HandleInternalCallAsync(frame, this, (reply, _) =>
                    {
                        // agy ignores progress: it neither extends the call nor reaches the chat.
                        if ((string?)reply["type"] == OmpCommandTypes.HostToolResult) result = Project(reply);
                        return Task.CompletedTask;
                    }, control ? (invocation, token) =>
                    {
                        if (turn.IsCancellationRequested || turn != _server._turnToken()) throw new OperationCanceledException(turn);
                        return _server._control!(invocation, token);
                    } : null);
                    using (turn.Register(() => Cancel(call)))
                    using (_closed.Register(() => Cancel(call)))
                        await dispatch.ConfigureAwait(false);
                    return result;
                }
                finally { _server._calls.Release(); }
            }

            private static JObject Project(JObject frame)
            {
                // Never expose renderer-only details (e.g. editor snapshots) as model context.
                var payload = (JObject)frame["result"]!;
                var content = (JArray)payload["content"]!;
                if (content.Count > 128 || content.Sum(item => (long)(((string?)item["text"])?.Length ?? 0)) > 512 * 1024)
                {
                    var text = PompLanguage.Pick("도구 결과가 너무 커서 보낼 수 없어요. 작업 상태를 확인하세요.", "Tool output is too large to send. Check the operation's status before retrying.");
                    return new JObject { ["isError"] = true, ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = text }) };
                }
                payload.Remove("details");
                payload["isError"] = (bool?)frame["isError"] ?? false;
                return payload;
            }

        }
    }
}
