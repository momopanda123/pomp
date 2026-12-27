using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.AgentClients;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Ui;

// dotnet run --project tests/AgentRoles -- --acp-ultra. Only the two external NDJSON peers are simulated.
internal sealed class AcpUltraChecks : IUiChannel, IOmpProcessLauncher
{
    private static readonly JArray Initial = JArray.Parse("[{worker:'model:openai/first',thinking:'low'},{worker:'model:openai/second',thinking:'medium'}]");
    private static readonly JArray Edited = JArray.Parse("[{worker:'model:openai/first',thinking:'low'},{worker:'model:openai/third',thinking:'high'},{}]");
    private readonly BlockingCollection<JObject> replies = new BlockingCollection<JObject>();
    private JObject? info;
    private const string QueuedText = "Check the pending changes";
    private TaskCompletionSource<string?>? steered;
    private JArray? queueItems;
    public bool IsReady => true;
    public event EventHandler<UiMessage>? MessageReceived;
    public Task PostAsync(UiMessage message, CancellationToken cancellationToken = default)
    {
        if (message.Type == UiMessageTypes.SessionInfo) info = message.Payload;
        if (message.Type is UiMessageTypes.SetupState or UiMessageTypes.SessionModeResult && message.Payload?["requestId"] != null)
            replies.Add(message.Payload, cancellationToken);
        if (message.Type == UiMessageTypes.ChatTurnEnd) replies.Add(message.Payload!, cancellationToken);
        if (message.Type == UiMessageTypes.ChatQueueState && message.Payload?["items"] is JArray items)
        {
            queueItems = items;
            if (items.Count > 0) replies.Add(message.Payload, cancellationToken);
        }
        if (message.Type == UiMessageTypes.ChatSteered) steered?.TrySetResult((string?)message.Payload?["text"]);
        return Task.CompletedTask;
    }

    private void Command(string type, JObject args, bool fail = false)
    {
        var id = Guid.NewGuid().ToString("N");
        args["requestId"] = id;
        MessageReceived?.Invoke(this, new UiMessage(type, args));
        if (!replies.TryTake(out var reply, TimeSpan.FromSeconds(5)) || (string?)reply["requestId"] != id ||
            ((string?)reply["error"] != null) != fail || (type == UiMessageTypes.SessionMode && ((bool?)reply["ok"] == true) == fail))
            throw new InvalidOperationException($"Unexpected result for {args}: {reply?["error"] ?? reply?["currentModel"]}");
    }

    private void Model(string provider, string model, bool fail = false) => Command(UiMessageTypes.SetupCommand,
        new JObject { ["action"] = "setModel", ["provider"] = provider, ["modelId"] = model }, fail);

    private void Mode(JArray? rows) => Command(UiMessageTypes.SessionMode, rows == null ? new JObject { ["mode"] = "normal" } :
        new JObject { ["mode"] = "ultra", ["ultraWorkers"] = rows });

    private static void CheckMode(JToken? mode, JArray? rows)
    {
        if ((string?)mode?["mode"] != (rows == null ? "normal" : "ultra") || !JToken.DeepEquals(mode?["ultraWorkers"], rows) ||
            (string?)mode?["ultraWorker"] != (string?)rows?[0]?["worker"] || (string?)mode?["ultraThinking"] != (string?)rows?[0]?["thinking"])
            throw new InvalidOperationException($"Expected workers {rows}, got {mode}");
    }

    // The native chat after its engine took over: what the page shows and what the extension was last told.
    private void CheckNative(string model, JArray? rows)
    {
        if ((string?)info?["model"]?["id"] != model || (string?)info?["model"]?["provider"] != "openai")
            throw new InvalidOperationException($"Expected native model {model}, got {info}");
        CheckMode(info["mode"], rows);
        if ((string?)nativeMode?["mode"] != (rows == null ? "normal" : "ultra") || !JToken.DeepEquals(nativeMode?["ultraWorkers"], rows) ||
            (string?)nativeMode?["model"] != model || (string?)nativeMode?["ultraWorker"] != (string?)rows?[0]?["worker"])
            throw new InvalidOperationException($"Expected /pomp-mode for {model} with workers {rows}, got {nativeMode}");
    }

    private void CheckAcp(string model, JArray rows)
    {
        if ((string?)info?["model"]?["id"] != model || (string?)info?["model"]?["provider"] != AcpCatalog.Provider)
            throw new InvalidOperationException($"Expected ACP model {model}, got {info}");
        CheckMode(info["mode"], rows);
    }

    private void Persistent(string? level, string? restore = null, bool fail = false) => Command(UiMessageTypes.SessionMode,
        new JObject { ["mode"] = "persistent", ["persistentThinking"] = level, ["restoreMode"] = restore }, fail);

    private JObject Receive(string? method)
    {
        if (!replies.TryTake(out var frame, TimeSpan.FromSeconds(5)) || (string?)frame["method"] != method)
            throw new InvalidOperationException($"Expected {method ?? "turn end"}, got {frame}.");
        return frame;
    }

    // A normal send during a turn captures this tab's agent. Exercise the same queue state and command as the button.
    private void SendNow(string sessionId)
    {
        MessageReceived?.Invoke(this, new UiMessage(UiMessageTypes.ChatSend, new { sessionId,
            clientMessageId = Guid.NewGuid().ToString("N"), text = QueuedText, includeEditorContext = false }));
        var queue = Receive(null);
        var item = queue["items"]?[0];
        if ((string?)queue["sessionId"] != sessionId || (string?)item?["agent"] != "developer" || (string?)item?["text"] != QueuedText)
            throw new InvalidOperationException("Unexpected queued message: " + queue);
        if ((bool?)item?["canSteer"] != true)
            throw new InvalidOperationException("Send Now disabled for this conversation's own agent: " + queue);
        steered = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        MessageReceived?.Invoke(this, new UiMessage(UiMessageTypes.ChatQueue, new {
            requestId = Guid.NewGuid().ToString("N"), action = "steer", id = (string)item!["id"]! }));
        if (!steered.Task.Wait(TimeSpan.FromSeconds(30)) || steered.Task.Result != QueuedText)
            throw new InvalidOperationException("No steered bubble for the selected message.");
        if (queueItems?.Count != 0) throw new InvalidOperationException("The steered message is still queued for another turn.");
        steered = null;
    }

    private void Turn(string text, string? effort, string status = "completed", bool steer = false, string? restore = null, string? attachment = null)
    {
        var ordinary = thinking;
        var changes = thinkingChanges;
        var sessionId = (string)info!["sessionId"]!;
        var initial = info["mode"]!;
        var send = new JObject { ["sessionId"] = sessionId, ["clientMessageId"] = Guid.NewGuid().ToString("N"),
            ["text"] = text, ["includeEditorContext"] = false, ["restoreMode"] = restore };
        if (attachment != null) send["attachments"] = new JArray(new JObject { ["path"] = attachment });
        MessageReceived?.Invoke(this, new UiMessage(UiMessageTypes.ChatSend, send));
        var prompt = Receive("session/prompt");
        if (thinking != effort || (attachment != null && !((string)prompt["params"]!["prompt"]![0]!["text"]!).Contains(attachment)))
            throw new InvalidOperationException($"Expected {effort} for {text}, got {thinking}.");

        if (steer)
        {
            SendNow(sessionId);
            var queued = Receive("session/prompt");
            if ((string?)queued["params"]?["prompt"]?[0]?["text"] != QueuedText)
                throw new InvalidOperationException("Wrong ACP queued steer: " + queued);
            acp!.Reply(new JObject { ["jsonrpc"] = "2.0", ["id"] = queued["id"], ["result"] = JObject.Parse("{stopReason:'end_turn'}") });
            MessageReceived?.Invoke(this, new UiMessage(UiMessageTypes.ChatSteer, new { sessionId,
                clientMessageId = Guid.NewGuid().ToString("N"), text = "계속해", includeEditorContext = false }));
            var follow = Receive("session/prompt");
            if (thinking != effort) throw new InvalidOperationException("Steering changed the active effort.");
            acp!.Reply(new JObject { ["jsonrpc"] = "2.0", ["id"] = follow["id"],
                ["result"] = JObject.Parse("{stopReason:'end_turn',usage:{totalTokens:99}}") });
        }
        if (status == "aborted")
        {
            MessageReceived?.Invoke(this, new UiMessage(UiMessageTypes.ChatStop, new { sessionId }));
            Receive("session/cancel");
        }
        var response = new JObject { ["jsonrpc"] = "2.0", ["id"] = prompt["id"] };
        if (status == "error") response["error"] = JObject.Parse("{code:-32603,message:'prompt failed'}");
        else response["result"] = new JObject { ["stopReason"] = status == "aborted" ? "cancelled" : "end_turn",
            ["usage"] = new JObject { ["totalTokens"] = 23 } };
        acp!.Reply(response);
        var end = Receive(null);
        if ((string?)end["status"] != status || thinking != ordinary || (string?)info!["thinkingLevel"] != ordinary?.ToLowerInvariant() ||
            thinkingChanges - changes != (ordinary == effort ? 0 : 2))
            throw new InvalidOperationException($"Expected {status} and restoration to {ordinary}, got {end}, {thinking}, {info}.");
        if (restore == "ultra") CheckMode(info["mode"], Edited);
        else if ((string?)info["mode"]?["mode"] != (string?)initial["mode"] || ((string?)initial["mode"] == "persistent" &&
            ((string?)info["mode"]?["persistentThinking"] != (string?)initial["persistentThinking"] ||
             (string?)info["mode"]?["effort"] != effort?.ToLowerInvariant() ||
             (status == "completed" && (int?)info["mode"]?["tokens"] != 23))))
            throw new InvalidOperationException("Incorrect Persistent effort or turn accounting: " + info);
    }

    private void CheckPersistent(string workspace)
    {
        const string complex = "동시 요청에서 저장 결과가 사라지는 원인을 추적해 주세요.\n" +
            "취소와 재시도가 겹쳐도 이전 데이터를 덮어쓰지 않도록 수정하세요.\n" +
            "성공, 타임아웃, 재시작 시나리오별로 회귀 테스트를 추가하고 결과를 비교해 주세요.";
        Persistent("auto", restore: "ultra");
        Turn("Hello", "Auto", restore: "ultra");
        Persistent("high");
        Turn("Hello", "High");
        Mode(null);
        Model(AcpCatalog.Provider, "alpha");
        Persistent("auto");
        Turn("안녕", "Low", attachment: Path.Combine(workspace, "source.cs"));
        Turn("/status", "Low", attachment: Path.Combine(workspace, "source.cs"));
        Turn(complex, "High", steer: true);
        Turn("Show how the session reads a saved conversation and resolves its current model.", "Medium");
        Turn("Thanks", "Low");
        Turn("버그 재현\n원인 분석\n회귀 검증", "High");
        Turn(complex, "High", status: "aborted");
        Turn(complex, "High", status: "error");
        Persistent("high");
        Turn("Hi", "High");
        Persistent(null);
        Turn(complex, "Low");
        Mode(null);
        Turn(complex, "Low");

        Model(AcpCatalog.Provider, "sparse");
        Persistent("auto");
        Turn("Hi", "Low");
        Turn(complex, "High");
        Mode(null);
        foreach (var model in new[] { "single", "stale", "missing", "ungraded" })
        {
            Model(AcpCatalog.Provider, model);
            Persistent("high", fail: true);
            Persistent("auto");
            Turn(complex, thinking);
            Mode(null);
        }
    }

    // Starts and ends with the edited rows on beta.
    private void CheckAvailability(string role)
    {
        File.WriteAllText(role, "---\nname: developer\ndescription: Check the change.\ntools: read, grep\n---\nReport findings.\n");
        Mode(null);
        if ((bool?)info!["mode"]?["ultraAvailable"] != false) throw new InvalidOperationException("Ultra was offered to a role that cannot delegate: " + info);
        Command(UiMessageTypes.SessionMode, new JObject { ["mode"] = "ultra", ["ultraWorkers"] = Edited }, fail: true);
        File.Delete(role);
        Model(AcpCatalog.Provider, "alpha");
        if (!SpinWait.SpinUntil(() => (bool?)info!["mode"]?["ultraAvailable"] == true, TimeSpan.FromSeconds(30)))
            throw new InvalidOperationException("Ultra did not come back with the role's tools: " + info);
        Mode(Edited);
        Model(AcpCatalog.Provider, "beta");
        CheckAcp("beta", Edited);
    }

    internal static void Run(string root)
    {
        var page = new AcpUltraChecks();
        using (page.replies)
        {
            var workspace = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
            var host = new OfflineKnowledgeHost(workspace, Path.Combine(root, "data"));
            var options = new PompSessionOptions { UserHome = root, UserTeamsDirectory = Path.Combine(root, "teams"),
                AntigravityCliLocator = () => "offline", AcpLauncher = page };
            var partner = new ConversationPartnerPayload { Kind = "agent", Id = "developer" };
            using (var session = host.Session(options))
            {
                session.InitializeConversation(workspace, "native", null, partner);
                host.Open(session, "native");
                const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
                static void Set(object target, string field, object? value) => target.GetType().GetField(field, Hidden)!.SetValue(target, value);
                using var native = new OmpConnection(new Peer(page.Native), options.Bridge, NullPompLogger.Instance,
                    () => Guid.NewGuid().ToString("N"), _ => { }, Console.Error.WriteLine);
                native.Start();
                Set(session, "_epochConnection", native);
                Set(session, "_packageLoaded", true);
                Set(session, "_recoveryStatus", "ready");
                Set(session, "_sessionSwitchUncertain", false);
                Set(session, "_partnerSession", "native");
                var nativeInfo = new SessionInfoPayload { SessionId = "native", RecoveryStatus = "ready", WorkingDirectory = workspace,
                    Model = new ModelInfoPayload { Provider = "openai", Id = "main" } };
                Set(session, "_info", nativeInfo);
                Set(session.Bridge, "_connection", native);
                Set(session.Bridge, "_state", BridgeState.Running);
                Set(session, "_bridgeState", new BridgeStatePayload { State = BridgeState.Running });
                ((Task)typeof(PompSession).GetMethod("ReadCommandsAsync", Hidden)!.Invoke(session, new object[] { native, CancellationToken.None, 0L })!).GetAwaiter().GetResult();
                options.AcpCatalog.Update(KnownModels());
                session.AttachUi(page);
                try
                {
                    nativeInfo.IsStreaming = true;
                    page.SendNow("native");
                    nativeInfo.IsStreaming = false;
                    // The engine's state names no mode: the host offers its own, and the selection reaches the extension.
                    typeof(PompSession).GetMethod("RequestInfoRefresh", Hidden)!.Invoke(session, null);
                    if (!SpinWait.SpinUntil(() => (string?)page.info?["mode"]?["mode"] == "normal", TimeSpan.FromSeconds(30)))
                        throw new InvalidOperationException("The host offered no modes for the native chat: " + page.info);
                    page.Mode(Initial);
                    page.CheckNative("main", Initial);
                    page.Model(AcpCatalog.Provider, "alpha");
                    page.CheckAcp("alpha", Initial);
                    page.Model(AcpCatalog.Provider, "beta");
                    page.CheckAcp("beta", Initial);
                    page.Mode(Edited);
                    page.Model("openai", "refused", fail: true);
                    page.CheckAcp("beta", Edited);
                    page.Model("openai", "unconfirmed", fail: true);
                    page.CheckAcp("beta", Edited);
                    // The native chat cannot run Ultra as an agent without `task`: the rows stay with the ACP chat.
                    var role = Path.Combine(Directory.CreateDirectory(new AgentRoster(workspace, root, options.UserTeamsDirectory).ProjectRolesDirectory!).FullName, "developer.md");
                    File.WriteAllText(role, "---\nname: developer\ndescription: Check the change.\ntools: read, grep\n---\nReport findings.\n");
                    page.Model("openai", "other", fail: true);
                    page.CheckAcp("beta", Edited);
                    File.Delete(role);
                    page.Model("openai", "other");
                    page.CheckNative("other", Edited);
                    page.Model(AcpCatalog.Provider, "alpha");
                    page.CheckAcp("alpha", Edited);
                    page.Mode(null);
                    page.Model("openai", "main");
                    page.CheckNative("main", null);
                    page.Model(AcpCatalog.Provider, "alpha");
                    page.Mode(Initial);
                    page.Model("openai", "main");
                    page.CheckNative("main", Initial);
                }
                finally
                {
                    Set(session, "_bridgeState", new BridgeStatePayload { State = BridgeState.Stopped });
                    Set(session.Bridge, "_state", BridgeState.Stopped);
                    Set(session.Bridge, "_connection", null);
                    Set(session, "_epochConnection", null);
                }
            }
            using var standalone = host.Session(options);
            standalone.InitializeConversation(workspace, null, null, partner, acp: true);
            standalone.AttachUi(page);
            standalone.EnsureStartedAsync(CancellationToken.None).GetAwaiter().GetResult();
            page.Mode(Edited);
            page.Model(AcpCatalog.Provider, "beta");
            page.CheckAcp("beta", Edited);
            page.CheckAvailability(Path.Combine(new AgentRoster(workspace, root, options.UserTeamsDirectory).ProjectRolesDirectory!, "developer.md"));
            page.CheckPersistent(workspace);
        }
        Console.WriteLine("PASS: ACP Persistent selects effort per request, honors native Auto and fixed levels, and restores ordinary thinking.");
        Console.WriteLine("PASS: Ultra rows survive native/ACP round trips, rejected selection and standalone ACP changes; turning Ultra off reaches the native engine.");
    }

    // omp itself: it knows no POMP modes, only its extension takes the host's selection with /pomp-mode.
    private const string ModePrompt = "/pomp-mode ";
    private string nativeId = "main";
    private volatile JObject? nativeMode;
    private JObject Native(JObject command)
    {
        var type = (string?)command["type"];
        JToken? data = null;
        if (type == "prompt" && (string?)command["message"] is { } text && text.StartsWith(ModePrompt, StringComparison.Ordinal))
        {
            nativeMode = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(text.Substring(ModePrompt.Length))));
            data = new JObject { ["agentInvoked"] = false };
        }
        else if (type == "get_available_commands") data = JObject.Parse("{commands:[{name:'pomp-permissions',source:'extension'},{name:'pomp-mode',source:'extension'}]}");
        else if (type == "set_thinking_level") data = new JObject();
        else if (type == "set_model" && (string?)command["modelId"] is "main" or "other") nativeId = (string)command["modelId"]!;
        else if (type == "get_state") data = new JObject { ["sessionId"] = "native", ["isSettled"] = true,
            ["model"] = new JObject { ["provider"] = "openai", ["id"] = nativeId } };
        else if (type == "get_available_thinking_levels") data = new JArray("low", "high");
        else if (type == "steer" && (string?)command["message"] == QueuedText) data = new JObject();
        return new JObject { ["type"] = "response", ["id"] = command["id"], ["command"] = type, ["data"] = data,
            ["success"] = data != null || (type == "set_model" && (string?)command["modelId"] != "refused") };
    }

    private Peer? acp;
    private string acpModel = "alpha";
    private string? thinking;
    private int thinkingChanges;

    // Every worker's efforts are already known, so no background session reads them (AcpLevelsChecks covers that).
    internal static JArray KnownModels()
    {
        var models = new AcpConfiguration(Configuration("alpha")).Models;
        foreach (var row in models) row["thinkingLevels"] = new AcpConfiguration(Configuration((string)row["id"]!)).ThinkingLevels;
        return models;
    }

    internal static JArray Configuration(string model, string? current = "Low") => new JArray(
        new JObject { ["type"] = "select", ["id"] = "model", ["currentValue"] = model,
            ["options"] = JArray.Parse("[{value:'alpha'},{value:'beta'},{value:'single'},{value:'stale'},{value:'missing'},{value:'sparse'},{value:'ungraded'}]") },
        JObject.Parse("{type:'select',id:'mode',currentValue:'default',options:[{value:'default'}]}"),
        new JObject { ["type"] = "select", ["id"] = "thought_level", ["currentValue"] = current,
            ["options"] = JArray.Parse(model switch
            {
                "alpha" => "[{value:'High'},{value:'Low'},{value:'Medium'}]",
                "beta" => "[{value:'High'},{value:'Auto'},{value:'Low'}]",
                "single" => "[{value:'Low'}]",
                "ungraded" => "[{value:'Low'},{value:'Custom'}]",
                _ => "[{value:'High'},{value:'Low'}]",
            }) });

    public IOmpProcess Start(OmpLaunchOptions options) => acp = new Peer(request =>
    {
        var response = new JObject { ["jsonrpc"] = "2.0", ["id"] = request["id"] };
        switch ((string?)request["method"])
        {
            case "initialize":
                response["result"] = JObject.Parse("{protocolVersion:1,agentInfo:{version:'1.5.30'},agentCapabilities:{}}");
                break;
            case "session/new":
                acpModel = "alpha"; thinking = "Low";
                response["result"] = new JObject { ["sessionId"] = "offline", ["configOptions"] = Configuration(acpModel, thinking) };
                break;
            case "session/set_config_option":
                var value = (string)request["params"]!["value"]!;
                if ((string?)request["params"]!["configId"] == "model")
                {
                    acpModel = value;
                    thinking = value switch { "stale" => "Legacy", "missing" => null, "sparse" => "High", "ungraded" => "Custom", _ => "Low" };
                }
                else if ((string?)request["params"]!["configId"] == "thought_level") { thinking = value; thinkingChanges++; }
                else throw new InvalidOperationException(request.ToString());
                response["result"] = new JObject { ["configOptions"] = Configuration(acpModel, thinking) };
                break;
            case "session/prompt":
            case "session/cancel":
                replies.Add(request);
                return null;
            default: throw new InvalidOperationException(request.ToString());
        }
        return response;
    });

    internal sealed class Peer : IOmpProcess
    {
        private readonly MultiAccountChecks.DuplexPipeStream output = new MultiAccountChecks.DuplexPipeStream();
        public Peer(Func<JObject, JObject?> respond) => StandardInput = new MultiAccountChecks.CommandInputStream(command =>
        {
            if (respond(command) is JObject response) Reply(response);
        });
        internal void Reply(JObject response) => output.WriteData(Encoding.UTF8.GetBytes(response.ToString(Formatting.None) + "\n"));
        public int Id => 4242;
        public Stream StandardInput { get; }
        public Stream StandardOutput => output;
        public Stream StandardError => Stream.Null;
        public bool HasExited { get; private set; }
        public int? ExitCode => HasExited ? 0 : (int?)null;
        public event EventHandler? Exited;
        public void Kill()
        {
            if (HasExited) return;
            HasExited = true;
            output.Complete();
            Exited?.Invoke(this, EventArgs.Empty);
        }
        public void Dispose() => Kill();
    }
}
