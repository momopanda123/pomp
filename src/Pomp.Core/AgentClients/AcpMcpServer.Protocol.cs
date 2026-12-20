using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;
using Pomp.Internal;
using Pomp.Json;
using Pomp.Protocol;
using Pomp.Tools;
using Pomp.Transport;

namespace Pomp.AgentClients
{
    internal sealed partial class AcpMcpServer
    {
        private bool Offered(HostToolDefinition tool) => tool.Hidden != true && tool.Name != HostToolNames.RemoveProjectFile &&
            (HostToolNames.All.Contains(tool.Name) || tool.Name == "search_codebase" || (_control != null && tool.Name == "build_codebase_context")) &&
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

        // Only the definitions exposed by this MCP endpoint belong in ACP's estimate.
        // The orchestration tools are MCP-only; the registry subset is the VS host share.
        internal (long Host, long Mcp) DefinitionTokens()
        {
            static long Count(HostToolDefinition tool) => PompSession.EstimateTokens(tool.Name)
                + PompSession.EstimateTokens(tool.Description) + PompSession.EstimateTokens(tool.Parameters.ToString(Formatting.None));
            return (_registry.GetDefinitions().Where(Offered).Sum(Count), AcpControlTools.Definitions.Where(ControlOffered).Sum(Count));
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
            foreach (var tool in _registry.GetDefinitions())
            {
                if (!Offered(tool)) continue;
                tools.Add(ToolEntry(tool, AcpEditGate.ReadOnly(tool.Name)));
            }
            return new JObject { ["tools"] = tools };
        }

        // One transport identity per helper, including reconnects. Only the reader starts calls;
        // it must remain free to receive cancellation and EOF while an approval or a build is pending.
        private sealed class Connection
        {
            private sealed class Pending
            {
                internal readonly string HostId = "acp-mcp-" + Guid.NewGuid().ToString("N");
                internal volatile bool ClientCancelled;
            }

            private readonly AcpMcpServer _server;
            private readonly Stream _stream;
            private readonly NdjsonWriter _writer;
            private readonly CancellationToken _closed;
            private readonly ConcurrentDictionary<object, Pending> _pending = new ConcurrentDictionary<object, Pending>();
            private bool _initialized;

            internal Connection(AcpMcpServer server, Stream stream, CancellationToken closed)
            {
                _server = server;
                _stream = stream;
                _writer = new NdjsonWriter(stream);
                _closed = closed;
            }

            internal async Task ReadAsync()
            {
                var reader = new NdjsonLineReader(_stream, maxLineBytes: 2 * 1024 * 1024);
                while (!_closed.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(_closed).ConfigureAwait(false);
                    if (line.Kind == NdjsonLineKind.EndOfStream) return;
                    if (line.Kind != NdjsonLineKind.Line)
                    {
                        await SendAsync(Error(null, -32700, "Invalid or oversized MCP frame")).ConfigureAwait(false);
                        continue;
                    }
                    JObject message;
                    try { message = PompJson.ParseObject(line.Text); }
                    catch (JsonException)
                    {
                        await SendAsync(Error(null, -32700, "Parse error")).ConfigureAwait(false);
                        continue;
                    }
                    var reply = Route(message);
                    if (reply != null) await SendAsync(reply).ConfigureAwait(false);
                }
            }

            private static object? RequestId(JToken? token) => token is JValue { Value: long or string { Length: <= 256 } } value ? value.Value : null;

            private JObject? Route(JObject message)
            {
                if (message["jsonrpc"] is not JValue { Value: "2.0" } || message["method"] is not JValue { Value: string method })
                    return Error(null, -32600, "Invalid request");
                var parameters = message["params"] as JObject;
                if (message["id"] == null)
                {
                    if (method == "notifications/cancelled" && RequestId(parameters?["requestId"]) is object target && _pending.TryGetValue(target, out var pending))
                    {
                        pending.ClientCancelled = true;
                        Cancel(pending);
                    }
                    return null;
                }
                var id = RequestId(message["id"]);
                if (id == null) return Error(null, -32600, "Invalid request id");
                if (method == "ping") return Result(id, new JObject());
                if (method == "initialize" && !_initialized)
                {
                    if (parameters?["protocolVersion"] is not JValue { Value: string version }) return Error(id, -32602, "Missing protocolVersion");
                    _initialized = true;
                    return Result(id, new JObject
                    {
                        ["protocolVersion"] = version is "2024-11-05" or "2025-03-26" or "2025-06-18" ? version : "2025-11-25",
                        ["capabilities"] = new JObject { ["tools"] = new JObject() },
                        ["serverInfo"] = new JObject { ["name"] = Name, ["version"] = "1.0" },
                    });
                }
                if (!_initialized) return Error(id, -32002, "Server not initialized");
                if (method == "tools/list") return Result(id, _server.Tools());
                if (method != "tools/call") return Error(id, -32601, "Method not found");
                if (parameters == null || parameters["name"] is not JValue { Value: string name } || name.Length > 128 || parameters["arguments"] is not (null or JObject))
                    return Error(id, -32602, "Invalid tool arguments");
                var turn = _server._turnToken();
                if (turn.IsCancellationRequested || _closed.IsCancellationRequested)
                    return Error(id, -32000, PompLanguage.Pick("진행 중인 요청이 없어요.", "No active turn."));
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
                if ((!control || name == "run_team") && _server.EditGate is { Permitted: false } && !AcpEditGate.ReadOnly(name))
                    return Result(id, AcpEditGate.Denied());
                var arguments = parameters["arguments"] as JObject ?? new JObject();
                if (control && _server.EditGate is { IsolatedCoordinator: true } gate &&
                    gate.CheckPolicy("call_mcp_tool", name, arguments) is string blocked)
                    return Error(id, -32602, blocked);
                if (!_server._calls.Wait(0))
                    return Error(id, -32000, PompLanguage.Pick("실행 중인 도구가 너무 많아요.", "Too many concurrent tool calls."));
                var progressToken = parameters["_meta"] is JObject callMeta && callMeta["progressToken"] is JValue { Value: long or string } tokenValue
                    ? tokenValue.DeepClone() : null;
                var call = new Pending();
                if (!_pending.TryAdd(id, call))
                {
                    _server._calls.Release();
                    return Error(id, -32600, "Duplicate request id");
                }
                DispatchAsync(id, call, name, arguments, turn, control, progressToken).Forget(_server._logger, "ACP MCP tool call");
                return null;
            }

            private void Cancel(Pending call) => _server._dispatcher.HandleCancel(new HostToolCancelFrame { TargetId = call.HostId }, this);

            private async Task SendProgressAsync(JToken progressToken, long tick, string? message, CancellationToken stop)
            {
                if (stop.IsCancellationRequested || _closed.IsCancellationRequested) return;
                var progressParams = new JObject { ["progressToken"] = progressToken.DeepClone(), ["progress"] = tick };
                if (!string.IsNullOrEmpty(message)) progressParams["message"] = message;
                var frame = new JObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/progress", ["params"] = progressParams };
                try { await SendAsync(frame).ConfigureAwait(false); }
                catch (Exception) { }
            }

            private async Task DispatchAsync(object id, Pending call, string name, JObject arguments, CancellationToken turn, bool control, JToken? progressToken)
            {
                CancellationTokenSource? done = null;
                Task? heartbeat = null;
                long progressTick = 0;
                try
                {
                    done = CancellationTokenSource.CreateLinkedTokenSource(turn, _closed);
                    var doneToken = done.Token;
                    if (progressToken != null)
                    {
                        heartbeat = Task.Run(async () =>
                        {
                            try
                            {
                                while (!doneToken.IsCancellationRequested && !call.ClientCancelled)
                                {
                                    await Task.Delay(TimeSpan.FromSeconds(15), doneToken).ConfigureAwait(false);
                                    if (doneToken.IsCancellationRequested || call.ClientCancelled) break;
                                    var tick = Interlocked.Increment(ref progressTick);
                                    await SendProgressAsync(progressToken, tick, null, doneToken).ConfigureAwait(false);
                                }
                            }
                            catch (OperationCanceledException) { }
                        });
                    }
                    JObject? result = null;
                    _server._onToolCall?.Invoke(name, call.HostId);
                    var frame = new HostToolCallFrame { Id = call.HostId, ToolCallId = call.HostId, ToolName = name, Arguments = arguments };
                    // HandleCallAsync registers the call before its first yield. Register cancellation afterwards
                    // so even a token cancelled during registration finds the correct call in the dispatcher.
                    var dispatch = _server._dispatcher.HandleInternalCallAsync(frame, this, (reply, _) =>
                    {
                        var type = (string?)reply["type"];
                        if (type == OmpCommandTypes.HostToolResult) result = Project(reply);
                        else if (type == OmpCommandTypes.HostToolUpdate && progressToken != null && !call.ClientCancelled)
                        {
                            var tick = Interlocked.Increment(ref progressTick);
                            return SendProgressAsync(progressToken, tick, (string?)reply["text"], doneToken);
                        }
                        return Task.CompletedTask;
                    }, control ? (invocation, token) =>
                    {
                        if (turn.IsCancellationRequested || turn != _server._turnToken()) throw new OperationCanceledException(turn);
                        return _server._control!(invocation, token);
                    } : null);
                    using (turn.Register(() => Cancel(call)))
                    using (_closed.Register(() => Cancel(call)))
                        await dispatch.ConfigureAwait(false);
                    done.Cancel();
                    if (heartbeat != null)
                    {
                        try { await heartbeat.ConfigureAwait(false); } catch (Exception) { }
                        heartbeat = null;
                    }
                    if (!call.ClientCancelled && !_closed.IsCancellationRequested)
                    {
                        var response = result == null || turn.IsCancellationRequested
                            ? Error(id, -32800, PompLanguage.Pick("도구 호출이 취소됐어요.", "Tool call cancelled.")) : Result(id, result);
                        await SendAsync(response).ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (done != null)
                    {
                        try { done.Cancel(); } catch (ObjectDisposedException) { }
                    }
                    if (heartbeat != null)
                    {
                        try { await heartbeat.ConfigureAwait(false); } catch (Exception) { }
                    }
                    done?.Dispose();
                    _pending.TryRemove(id, out _);
                    _server._calls.Release();
                }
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

            private async Task SendAsync(JObject reply)
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                using (timeout.Token.Register(_stream.Dispose))
                    await _writer.WriteAsync(reply, _closed).ConfigureAwait(false);
            }

            private static JObject Result(object id, JObject result) => new JObject { ["jsonrpc"] = "2.0", ["id"] = new JValue(id), ["result"] = result };
            private static JObject Error(object? id, int code, string message) => new JObject
            {
                ["jsonrpc"] = "2.0", ["id"] = new JValue(id), ["error"] = new JObject { ["code"] = code, ["message"] = message },
            };
        }
    }
}
