using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Protocol;
using Pomp.Tools;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        private static string NativeWorkerUnavailable => PompLanguage.Pick(
            "선택한 모델이나 추론 단계로 POMP 작업자를 시작할 수 없어요. 계정과 모델 설정을 확인해 주세요.",
            "Could not start the POMP worker with the selected model and reasoning level. Check the account and model settings.");
        private static string NativeWorkerPolicyError => PompLanguage.Pick(
            "POMP 작업자의 도구 제한을 적용할 수 없어요.", "Could not enforce the POMP worker's tool restrictions.");
        private static string NativeWorkerFailed => PompLanguage.Pick(
            "POMP 작업자가 최종 답변을 완료하지 못했어요.", "The POMP worker did not complete a final answer.");

        // An ACP task never enters the tab's command queue or touches its engine, model or journal.
        private async Task<string> RunNativeAcpWorkerAsync(string root, AgentRole? role, string model, string? thinking,
            string body, Action<string>? progress, CancellationToken token, string? workRoot = null, AcpWorkerStream? stream = null)
        {
            token.ThrowIfCancellationRequested();
            CancellationToken epoch;
            string? session;
            lock (_stateLock)
            {
                epoch = _epoch.Token;
                session = _info.SessionId;
                if (!string.Equals(NormalizePath(root), NormalizePath(_workingDirectory), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 바뀌었어요.", "The workspace changed."));
                root = _workingDirectory;
            }
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, epoch, _disposeCts.Token);
            var stop = lifetime.Token;
            bool Current()
            {
                lock (_stateLock)
                    return !stop.IsCancellationRequested && _epoch.Token == epoch && !string.IsNullOrEmpty(session) &&
                        _info.SessionId == session && _workingDirectory == root && _bridgeState.State == BridgeState.Running &&
                        _recoveryStatus == "ready" && !_sessionSwitchUncertain && !_unattended && (IsAcp || AcpSelected) && WorkspaceSwitchBlock() == null;
            }
            void RequireCurrent()
            {
                if (!Current()) throw new OperationCanceledException(stop);
                RequireAcpWorkspace(root);
                RefuseInReviewOnlyWorkspace();
            }
            RequireCurrent();
            if (role != null && model != role.Model) throw new InvalidOperationException(RoleChanged);
            var modelRoles = ModelRolesForOverlay();
            if (role != null && model.StartsWith("@", StringComparison.Ordinal) && modelRoles.TryGetValue(model.Substring(1), out var pin) && !string.IsNullOrWhiteSpace(pin))
                model = pin.Trim();
            var alias = role != null && model.StartsWith("@", StringComparison.Ordinal) && model.Length > 1;
            var slash = model.IndexOf('/');
            if (AgentRoster.IsAntigravitySelector(model) || model.StartsWith("-", StringComparison.Ordinal) ||
                model.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is ',' or '[' or ']' or '*' or '?') ||
                (alias ? slash >= 0 : slash <= 0 || slash == model.Length - 1 || model[0] == '@'))
                throw new InvalidOperationException(NativeWorkerUnavailable);
            var level = thinking ?? role?.ThinkingLevel;
            if (level is "" or "inherit" or "default" or "auto") level = null;
            if (level != null && !ProviderSetup.IsExplicitThinkingLevel(level)) throw new InvalidOperationException(NativeWorkerUnavailable);

            string? definition = null;
            if (role?.Scope == "bundled")
            {
                definition = await BuiltinRoleDefinitionAsync(role.Name).WithCancellation(stop).ConfigureAwait(false);
                role = role.Copy();
                role.Instructions = AgentRoster.BuiltinRoleForm(definition).GetString("instructions") ?? role.Instructions;
            }
            var tools = NativeWorkerTools(role, definition);
            // Even a task beginning with '/' or '!' must be ordinary input, never a local omp command.
            var message = "POMP delegated task. Do the work yourself. Return your final report as text.\n\n" +
                (role == null ? body : AcpRolePrompt(role, body));
            if (AutomationApprovalBlock() != null && !PromptDisplay.IsReadOnlyRequest(message))
                message = PromptDisplay.ReadOnlyRequest(message);
            var id = Guid.NewGuid().ToString("N");
            var directory = Path.Combine(Path.GetFullPath(_environment.DataDirectory), "omp", "worker-" + id);
            var blocked = _settings.BlockOmpNetworkTools;
            var guarded = tools != null || alias || blocked;
            var resolution = _resolver.Resolve(_settings.OmpExecutablePath, _environment.ExtensionDirectory);
            var refusal = await Task.Run(() => BundledEngine.Refusal(resolution, _environment.ExtensionDirectory, out _), stop).ConfigureAwait(false);
            if (refusal != null) throw new InvalidOperationException(refusal);
            if (!resolution.Found) throw new InvalidOperationException(OmpExecutableResolver.DescribeNotFound(resolution));
            var prompting = false;
            var owner = EditorSessionContext;
            var edits = _settings.LoadOmpExtensions && owner.TaskId.Length != 0 &&
                _adapters.TextBuffers is Pomp.Adapters.ITextDiskEditAdapter { TracksDiskEdits: true } &&
                OmpExtensionArguments.ContainsModule(_environment.ExtensionDirectory, "./extensions/live-edits.ts")
                    ? new WorkerDiskEdits(owner) : null;
            try
            {
                var launch = NativeWorkerLaunch(resolution.Path!, directory, root, workRoot ?? root, model, level, guarded, blocked, modelRoles, edits != null);
                RequireCurrent();
                var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                var admission = guarded ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
                string? answer = null, selected = null;
                var settling = false;
                string? activeMessage = null;
                var sawText = false;
                var messages = 0;
                string NextMessage() => "nw-" + (++messages).ToString(System.Globalization.CultureInfo.InvariantCulture);
                var worker = role == null ? model : role.Name + " (" + model + ")";
                OmpConnection connection = null!;
                void Frame(OmpFrame frame)
                {
                    if (stop.IsCancellationRequested || done.Task.IsCompleted) return;
                    var json = frame.Json;
                    if (frame.Type == OmpFrameTypes.ExtensionUiRequest)
                    {
                        var method = json.GetString("method");
                        if (edits != null && Volatile.Read(ref prompting) && Current())
                        {
                            if (method == OmpUiMethods.Notify && HandleDiskEditNotification(json.GetString("message"), connection, edits)) return;
                            if (method == OmpUiMethods.Confirm && json.GetString("title") == DiskEditHoldTitle &&
                                HandleDiskEditHold(frame.As<ExtensionUiRequestFrame>(), connection, edits)) return;
                        }
                        if (method == OmpUiMethods.Notify && json.GetString("message") == "pomp-native-worker:" + id)
                            admission?.TrySetResult(true);
                        else if (method == OmpUiMethods.Cancel)
                            CancelOmpRequest(id + ":" + json.GetString("targetId"), connection);
                        else if (ExpectsUiAnswer(method))
                            ReplyAsync(frame).Observe();
                        return;
                    }
                    if (!Volatile.Read(ref prompting)) return;
                    var output = stream != null && Current() ? stream : null;
                    switch (frame.Type)
                    {
                        case OmpFrameTypes.AgentStart:
                            answer = null;
                            break;
                        case OmpFrameTypes.ToolExecutionStart:
                            answer = null;
                            if (progress != null && Current()) progress(PompLanguage.Pick("도구 사용 중", "Using a tool"));
                            if (output != null && json.GetString("toolCallId") is { Length: > 0 } startedCall)
                            {
                                var name = json.GetString("toolName") ?? "";
                                var args = json.GetObject("args") ?? json.GetObject("arguments");
                                if (args != null) args = JsonExtensions.Compact(args, 1000);
                                output.OnToolStart(startedCall, name, args?.ToString(Formatting.None), WorkerToolProgress(name, null, args));
                            }
                            break;
                        case OmpFrameTypes.ToolExecutionUpdate:
                            if (output != null && json.GetString("toolCallId") is { Length: > 0 } runningCall &&
                                JsonExtensions.ExtractText(json["partialResult"]) is { Length: > 0 } partial)
                                output.OnToolUpdate(runningCall, partial, null);
                            break;
                        case OmpFrameTypes.ToolExecutionEnd:
                            if (output != null && json.GetString("toolCallId") is { Length: > 0 } endedCall)
                                output.OnToolEnd(endedCall, json.GetString("toolName") ?? "", JsonExtensions.ExtractText(json["result"]),
                                    json.GetBool("isError") ?? json.GetObject("result").GetBool("isError") ?? false, null);
                            break;
                        case OmpFrameTypes.MessageStart:
                            if (json.GetObject("message").GetString("role") == "assistant")
                            {
                                activeMessage = json.GetString("messageId") ?? NextMessage();
                                sawText = false;
                            }
                            break;
                        case OmpFrameTypes.MessageUpdate:
                            if (output != null && json.GetObject("assistantMessageEvent") is JObject change &&
                                change.GetString("type") is "text_delta" or "thinking_delta" && change.GetString("delta") is { Length: > 0 } delta)
                            {
                                var thinkingDelta = change.GetString("type") == "thinking_delta";
                                sawText |= !thinkingDelta;
                                output.OnText(activeMessage ??= json.GetString("messageId") ?? NextMessage(), thinkingDelta ? "thinking" : "text", delta);
                            }
                            break;
                        case OmpFrameTypes.ModelChanged:
                        case OmpFrameTypes.ConfigUpdate:
                            if (json["model"] is JObject next && ModelName(next) != selected) done.TrySetResult(null);
                            break;
                        case OmpFrameTypes.MessageEnd:
                            if (json["message"] is JObject reply && reply.GetString("role") == "assistant")
                            {
                                if (reply.GetString("provider") is string provider && reply.GetString("model") is string used && provider + "/" + used != selected)
                                    done.TrySetResult(null);
                                answer = reply.GetString("stopReason") == "stop" ? MessageText(reply["content"]) : null;
                                if (output != null)
                                {
                                    // Some providers send the text only with the finished message.
                                    if (!sawText) output.OnText(activeMessage ?? json.GetString("messageId") ?? NextMessage(), "text", MessageText(reply["content"]));
                                    if (MessageUsage.Tokens(reply["usage"]) is > 0 and var spent) output.OnTokens(reportedDelta: spent);
                                }
                                activeMessage = null;
                                sawText = false;
                            }
                            break;
                        case OmpFrameTypes.PromptResult when json.GetString("id") == id:
                            if (json.GetString("status") != "completed" || json.GetBool("agentInvoked") != true) done.TrySetResult(null);
                            else if (json.GetBool("sessionSettled") == true) done.TrySetResult(answer);
                            else settling = true;
                            break;
                        case OmpFrameTypes.SessionSettled when settling:
                            done.TrySetResult(answer);
                            break;
                    }
                }
                async Task ReplyAsync(OmpFrame frame)
                {
                    try
                    {
                        var request = frame.As<ExtensionUiRequestFrame>();
                        var response = OmpCommands.ExtensionUiCancelled(request.Id);
                        var permission = OmpApprovalMapper.TryMap(request);
                        if (permission != null && Volatile.Read(ref prompting) && Current() && permission.ToolName is not ("task" or "computer") &&
                            (tools == null || tools.Contains(permission.ToolName)) && ApprovalBlock(permission.Kind) == null)
                        {
                            permission.RequestId = id + ":" + request.Id;
                            permission.Title = worker + " — " + permission.Title;
                            permission.CanRemember = false;
                            using var pending = CancellationTokenSource.CreateLinkedTokenSource(stop);
                            var state = RegisterOmpRequest(permission.RequestId, pending, connection);
                            try
                            {
                                var decision = await _gate.RequestForSessionAsync(permission, pending.Token, computerEnabled: false, worktree: workRoot).ConfigureAwait(false);
                                if (state.CancelledByOmp) return;
                                var allow = decision.IsAllowed && !pending.IsCancellationRequested && Current() && ApprovalBlock(permission.Kind) == null;
                                response = OmpCommands.ExtensionUiValue(request.Id, allow ? OmpApprovalMapper.ApproveThisCall(request) : OmpApprovalPrompt.Deny);
                            }
                            finally { UnregisterOmpRequest(permission.RequestId, state); }
                        }
                        await connection.SendFrameAsync(response, stop).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is JsonException or OmpBridgeException or IOException or OperationCanceledException or InvalidOperationException)
                    { done.TrySetResult(null); }
                }
                static string? ModelName(JObject? value) => value.GetString("provider") is string provider && value.GetString("id") is string name &&
                    provider.Length != 0 && name.Length != 0 ? provider + "/" + name : null;

                // No raw stderr, provider errors or private frames are relayed to the ACP conversation.
                connection = new OmpConnection(_processLauncher.Start(launch), _options.Bridge, NullPompLogger.Instance,
                    () => Guid.NewGuid().ToString("N"), Frame, _ => { });
                using var owned = connection;
                connection.Start();
                var handshake = await connection.HandshakeAsync(Array.Empty<HostToolDefinition>(), launch.HandshakeTimeout, stop).ConfigureAwait(false);
                var state = handshake.State;
                selected = ModelName(state?["model"] as JObject);
                if (selected == null || AcpCatalog.IsReserved(selected) || (!alias && selected != model) ||
                    (level != null && level != state.GetString("thinkingLevel"))) throw new InvalidOperationException(NativeWorkerUnavailable);
                if ((state?["dumpTools"] as JArray)?.OfType<JObject>().Any(t => t.GetString("name") == "task") == true)
                    throw new InvalidOperationException(NativeWorkerPolicyError);
                var commands = await connection.SendCommandAsync(new JObject { ["type"] = OmpCommandTypes.GetAvailableCommands }, _options.PromptTimeout, stop).ConfigureAwait(false);
                if (!HasExtensionCommand(commands, "pomp-permissions") || guarded && !HasExtensionCommand(commands, "pomp-native-worker"))
                    throw new InvalidOperationException(NativeWorkerPolicyError);
                if (guarded)
                {
                    var settings = new JObject { ["id"] = id };
                    if (tools != null) settings["tools"] = new JArray(tools);
                    if (alias) settings["alias"] = model;
                    var command = OmpCommands.Prompt("/pomp-native-worker " + Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.ToString(Formatting.None))));
                    var configured = await connection.SendCommandAsync(command, _options.PromptTimeout, stop).ConfigureAwait(false);
                    // rpc-ui acknowledges prompt delivery before the extension command has necessarily run.
                    // Wait for its private receipt, not merely a successful enqueue, before sending any work.
                    using var receipt = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    receipt.CancelAfter(launch.HandshakeTimeout);
                    try
                    {
                        if (!configured.Success || await Task.WhenAny(admission!.Task, connection.Completion).WithCancellation(receipt.Token).ConfigureAwait(false) != admission.Task)
                            throw new InvalidOperationException(NativeWorkerPolicyError);
                    }
                    catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new InvalidOperationException(NativeWorkerPolicyError); }
                }
                RequireCurrent();
                var prompt = OmpCommands.Prompt(message);
                prompt["id"] = id;
                Volatile.Write(ref prompting, true);
                var accepted = await connection.SendCommandAsync(prompt, _options.PromptTimeout, stop).ConfigureAwait(false);
                if (!accepted.Success || (accepted.Data as JObject).GetBool("agentInvoked") == false) throw new InvalidOperationException(NativeWorkerFailed);
                if (await Task.WhenAny(done.Task, connection.Completion).WithCancellation(stop).ConfigureAwait(false) != done.Task)
                    throw new InvalidOperationException(NativeWorkerFailed);
                var result = await done.Task.ConfigureAwait(false);
                RequireCurrent();
                if (string.IsNullOrWhiteSpace(result)) throw new InvalidOperationException(NativeWorkerFailed);
                return result!;
            }
            catch (Exception ex) when (ex is OmpBridgeException or TimeoutException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                stop.ThrowIfCancellationRequested();
                throw new InvalidOperationException(prompting ? NativeWorkerFailed : NativeWorkerUnavailable);
            }
            finally
            {
                Cancel(lifetime);
                if (edits != null) ReleaseWorkerDiskEdits(edits);
                try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private HashSet<string>? NativeWorkerTools(AgentRole? role, string? definition)
        {
            if (role == null || role.Tools == "all") return null;
            if (role.Tools == "readOnly") return new HashSet<string>(StringComparer.Ordinal) { "read", "find", "grep", "glob", "lsp" };
            if (role.Tools != "custom") throw new InvalidOperationException(NativeWorkerPolicyError);
            try
            {
                if (definition == null)
                {
                    var file = GetAgentRoster().FileOf(role.Scope, role.Name);
                    var bytes = ToolResourceFiles.Read(file, 64 * 1024);
                    if (AgentRoster.ComputeSha256(bytes) != role.Hash) throw new InvalidOperationException(RoleChanged);
                    definition = ToolResourceFiles.Text(bytes);
                }
                var end = definition.IndexOf("\n---", StringComparison.Ordinal);
                if (end <= 3 || !ResourceYaml.Mapping(definition.Substring(3, end - 3)).TryGetValue("tools", out var raw))
                    throw new InvalidOperationException(NativeWorkerPolicyError);
                var names = raw is List<object?> items ? items.Select(ResourceYaml.StringValue) :
                    (ResourceYaml.StringValue(raw) ?? throw new InvalidOperationException(NativeWorkerPolicyError)).Split(',');
                var tools = new HashSet<string>(StringComparer.Ordinal);
                foreach (var name in names)
                {
                    if (!PlainToolName(name)) throw new InvalidOperationException(NativeWorkerPolicyError);
                    var tool = name!.Trim();
                    if (tool is not ("yield" or "task")) tools.Add(tool);
                }
                return tools;
            }
            catch (Exception ex) when (ex is YamlDotNet.Core.YamlException or IOException or UnauthorizedAccessException or DecoderFallbackException)
            { throw new InvalidOperationException(NativeWorkerPolicyError); }
        }

        private OmpLaunchOptions NativeWorkerLaunch(string engine, string directory, string policyRoot, string root, string model, string? thinking,
            bool guarded, bool blockNetwork, IReadOnlyDictionary<string, string> modelRoles, bool trackEdits)
        {
            var data = Path.GetFullPath(_environment.DataDirectory);
            var launch = new OmpLaunchOptions { ExecutablePath = engine, WorkingDirectory = Path.Combine(data, "workspace"), HandshakeTimeout = _options.EngineStartTimeout };
            Directory.CreateDirectory(launch.WorkingDirectory); // Keep repository .env out of the provider process.
            Directory.CreateDirectory(directory);
            var profile = OmpProfile();
            var disabled = new HashSet<string>(StringComparer.Ordinal);
            var hasRetryMaxRetries = false;
            foreach (var file in new[] { OmpConfigLayers.UserConfigPath(_options.UserHome, profile, launch.WorkingDirectory), OmpConfigLayers.ProjectConfigPath(root) })
            {
                var values = OmpConfigLayers.Read(file, _logger, requireComplete: true);
                disabled.UnionWith(values.DisabledProviders);
                hasRetryMaxRetries |= values.HasRetryMaxRetries;
            }
            var overlay = Path.Combine(directory, "config.yml");
            // A private worker has no conversation guard. A help://eval mention can switch on a
            // prelude despite its startup setting, so deny both control tools at invocation too.
            AtomicFile.WriteAllText(overlay, OmpOverlayWriter.Build(Array.Empty<string>(), blockNetwork ? OmpNetworkTools.Names : new[] { "browser" },
                new ComputerUseOptions(ComputerUsePolicy.Off, browser: false, confirmReads: false),
                textQuestionsOnly: true, extendedContext: ExtendedContextSetting, modelRoles: modelRoles,
                disabledProviders: disabled, nativeWorker: true, defaultMaxRetries: hasRetryMaxRetries ? (int?)null : OmpOverlayWriter.DefaultMaxRetries));
            var extra = new List<string> { "--no-session", "--no-prewalk", "--no-skills" };
            if (profile != null) { extra.Add("--profile"); extra.Add(profile); }
            void Load(string name)
            {
                var package = OmpExtensionArguments.FindPackageDirectory(_environment.ExtensionDirectory);
                if (package == null) throw new InvalidOperationException(NativeWorkerPolicyError);
                var path = Path.Combine(package, "extensions", name + ".ts");
                ProjectData.CheckDirectPath(path);
                if (!File.Exists(path)) throw new InvalidOperationException(NativeWorkerPolicyError);
                extra.Add("--trusted-extension"); extra.Add(path);
            }
            Load("permissions");
            if (guarded) Load("native-worker");
            if (trackEdits) Load("live-edits");
            BundledEngine.UseOwnNatives(launch, data);
            foreach (var pair in _providerCredentials.GetLaunchEnvironment())
                if (!pair.Key.StartsWith("POMP_", StringComparison.OrdinalIgnoreCase)) launch.Environment[pair.Key] = pair.Value;
            if (_settings.LoadOmpExtensions && _providerCredentials.LocalServersLaunchValue() is string servers)
            {
                Load("local-models");
                launch.Environment["POMP_LOCAL_MODELS"] = servers;
                _providerCredentials.ApplyLocalServersCertificates(launch.Environment);
            }
            foreach (var arg in OmpLaunchArguments.Build(root, overlay, false, Array.Empty<string>(), model, thinking, extra)) launch.Arguments.Add(arg);
            launch.Environment["POMP_HOST"] = "1";
            launch.Environment["POMP_NATIVE_WORKER"] = "1";
            launch.Environment["POMP_ACP_WORKERS"] = "0";
            // Live edits are confined to the actual copy; policy and original stores belong to the host workspace.
            launch.Environment["POMP_SOLUTION_ROOT"] = root;
            launch.Environment["POMP_NATIVE_POLICY_ROOT"] = policyRoot;
            launch.Environment["POMP_STATE_DIR"] = directory;
            launch.Environment["POMP_DATA_DIR"] = data;
            launch.Environment["POMP_USER_HOME"] = ToolResourceFiles.Home(_options.UserHome);
            launch.Environment["POMP_NETWORK"] = blockNetwork ? "block" : "allow";
            launch.Environment["PI_AUTO_QA"] = "0";
            launch.Environment["OMP_DAEMON_DIR"] = Path.Combine(directory, "daemon");
            return launch;
        }
    }
}
