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
using Pomp.Permissions;
using Pomp.Tools;

namespace Pomp.Hosting
{
    public sealed partial class PompSession : IInlineAssistant
    {
        private const string InlineResultPrefix = "pomp-inline-result:";
        private const string InlineEditTool = "apply_inline_edit";
        // 42,000 UTF-16 units of edit input plus metadata, even if every character is a JSON \uXXXX escape.
        private const int MaxEditArgument = 350000;
        private const int MaxInlineArgument = 100000;
        private readonly SemaphoreSlim inlineSlot = new SemaphoreSlim(1, 1);
        // One in-flight editor request per engine, independent of its chat turn and approval table.
        // Both fields are protected by _stateLock. A switch away and back still invalidates old work.
        private InlineTicket? _inlineTicket;
        private long _inlineSessionRevision;
        private int _explicitEditorRequests;

        public async Task<string> CompleteInlineAsync(InlineRequest request, InlineSource source, CancellationToken cancellationToken)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (request.IsEdit && (request.Selection.Length > 24000 || request.Instruction.Length > 2000))
                throw new InlineErrorException("input-too-large", InlineError("input-too-large"));
            var mode = request.IsEdit ? "edit" : request.IsCaption ? "caption" : "complete";
            // The engine side gives up first (completion: the option, default 10 s; caption 12 s; edit 45 s); the host waits a little longer for its answer.
            var completionSeconds = Math.Max(InlineCompletionLimits.MinSeconds, Math.Min(InlineCompletionLimits.MaxSeconds,
                (_settings as IInlineModelSettings)?.InlineCompletionTimeoutSeconds ?? InlineCompletionLimits.DefaultSeconds));
            var wait = TimeSpan.FromSeconds(mode == "edit" ? 50 : mode == "caption" ? 16 : completionSeconds + 4);
            var spec = EditorModelSetting.EngineSpec((_settings as IInlineModelSettings)?.InlineModel);
            // A superseded completion releases its slot and only cancels its own provider request, never a chat turn.
            var inference = SendInlineAsync(mode, request, spec, wait, waitForSlot: true, cancellationToken, expectedSession: source.SessionId,
                engineTimeoutMs: mode == "complete" ? completionSeconds * 1000 : (int?)null,
                beforeSend: token => RequireInlineSourceAsync(source, mode != "caption", token));
            try { return (await inference.WithCancellation(cancellationToken).ConfigureAwait(false))?.Text ?? string.Empty; }
            catch (OperationCanceledException) { inference.Observe(); throw; }
        }

        /// <summary>Which model the engine means by <paramref name="spec"/> (null = the chat model) right now; no model is called.</summary>
        internal async Task<JObject?> ResolveEditorModelAsync(string? spec, CancellationToken cancellationToken)
        {
            var reply = await SendInlineAsync("resolve", new InlineRequest(), spec, TimeSpan.FromSeconds(10), waitForSlot: true, cancellationToken).ConfigureAwait(false);
            return reply?.Model;
        }

        /// <summary>Batch-resolves the helper model and omp model role specs in one round-trip; no model is called.</summary>
        internal async Task<IReadOnlyDictionary<string, JObject?>> ResolveModelsAsync(IReadOnlyDictionary<string, string?> specs, CancellationToken cancellationToken)
        {
            var reply = await SendInlineAsync("resolve", new InlineRequest(), null, TimeSpan.FromSeconds(10), waitForSlot: true, cancellationToken, resolveSpecs: specs).ConfigureAwait(false);
            return reply?.Models ?? new Dictionary<string, JObject?>(StringComparer.Ordinal);
        }

        /// <summary>One <c>/pomp-inline</c> request; null when another one is running and <paramref name="waitForSlot"/> is false.</summary>
        private Task<InlineReply?> SendInlineAsync(string mode, InlineRequest request, string? model, TimeSpan resultTimeout, bool waitForSlot, CancellationToken cancellationToken, string? expectedSession = null, int? engineTimeoutMs = null, bool idleOnly = false, IReadOnlyDictionary<string, string?>? resolveSpecs = null, Func<CancellationToken, Task>? beforeSend = null, string? knowledgeServerHash = null, string? thinkingLevel = null)
        {
            // Typing predictions and passive captions are disposable; user-requested edits and knowledge generation are not.
            var task = RunInlineAsync(mode, request, model, resultTimeout, waitForSlot, cancellationToken, expectedSession, engineTimeoutMs, idleOnly, resolveSpecs, beforeSend, knowledgeServerHash, thinkingLevel);
            return !task.IsCompleted && mode is "edit" or "knowledge-batch" ? TrackEditorWorkAsync(task) : task;
        }

        private async Task<InlineReply?> TrackEditorWorkAsync(Task<InlineReply?> task)
        {
            Interlocked.Increment(ref _explicitEditorRequests);
            try { return await task.ConfigureAwait(false); }
            finally { Interlocked.Decrement(ref _explicitEditorRequests); }
        }

        private async Task<InlineReply?> RunInlineAsync(string mode, InlineRequest request, string? model, TimeSpan resultTimeout, bool waitForSlot, CancellationToken cancellationToken, string? expectedSession, int? engineTimeoutMs, bool idleOnly, IReadOnlyDictionary<string, string?>? resolveSpecs, Func<CancellationToken, Task>? beforeSend, string? knowledgeServerHash = null, string? thinkingLevel = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckInlineAdmission(idleOnly);
            OmpConnection? origin; string? ownerSession; long revision; CancellationToken epoch;
            lock (_stateLock)
            {
                origin = _epochConnection; ownerSession = _info.SessionId;
                epoch = _epoch.Token; revision = _inlineSessionRevision;
                if (expectedSession != null && expectedSession != ownerSession)
                    throw new InlineErrorException("conversation-changed", InlineError("conversation-changed"));
            }
            void RequireCurrentLocked()
            {
                if (_sessionSwitchUncertain || WorkspaceSwitchBlock() != null || string.IsNullOrEmpty(ownerSession) ||
                    ownerSession != _info.SessionId || revision != _inlineSessionRevision || epoch != _epoch.Token ||
                    !ReferenceEquals(origin, _epochConnection))
                    throw new InlineErrorException("conversation-changed", InlineError("conversation-changed"));
            }

            if (mode == "prompt" && !_settings.ComposerPredictions) throw new InlineErrorException("disabled", "disabled");
            var knowledge = mode == "knowledge-batch";
            if (knowledge && beforeSend == null) throw new ArgumentNullException(nameof(beforeSend));
            using var admission = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, epoch);
            if (!await inlineSlot.WaitAsync(waitForSlot ? TimeSpan.FromSeconds(60) : TimeSpan.Zero, admission.Token).ConfigureAwait(false))
            {
                if (waitForSlot) throw new TimeoutException(PompLanguage.Pick("다른 편집기 요청이 실행 중이에요.", "Another editor request is still running."));
                return null;
            }

            var id = Guid.NewGuid().ToString("N");
            var authorization = beforeSend == null ? null : new InlineAuthorization(ownerSession!);
            var ticket = new InlineTicket(id, origin) { Authorization = authorization };
            var started = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                admission.Token.ThrowIfCancellationRequested();
                CheckInlineAdmission(idleOnly, alreadyAdmitted: true);
                await RequireEngineCommandsAsync(origin, admission.Token, "pomp-permissions", "pomp-inline").ConfigureAwait(false);
                // Revalidate the live editor (or load knowledge) only after the slot and engine command checks.
                if (beforeSend != null) await beforeSend(admission.Token).ConfigureAwait(false);
                admission.Token.ThrowIfCancellationRequested();
                CheckInlineAdmission(idleOnly, alreadyAdmitted: true);
                lock (_stateLock)
                {
                    RequireCurrentLocked();
                    _inlineTicket = ticket;
                }
                if (mode == "prompt" && !_settings.ComposerPredictions) throw new InlineErrorException("disabled", "disabled");
                var payload = new JObject { ["id"] = id, ["sessionId"] = ownerSession, ["mode"] = mode,
                    ["prefix"] = Tail(request.Prefix, 12000), ["selection"] = Bound(request.Selection, 24000),
                    ["suffix"] = Bound(request.Suffix, 4000), ["instruction"] = Bound(request.Instruction, 2000),
                    ["language"] = Bound(request.Language, 100) };
                if (!string.IsNullOrWhiteSpace(model)) payload["model"] = Bound(model!, 512);
                // Only the engine knows whether a helper role or @chat resolves to a local model.
                if (LocalServersSyncPending) payload["localServerSyncPending"] = true;
                if (!string.IsNullOrWhiteSpace(thinkingLevel)) payload["thinkingLevel"] = Bound(thinkingLevel!, 32);
                if (resolveSpecs != null && resolveSpecs.Count > 0)
                {
                    var specsPayload = new JObject();
                    foreach (var entry in resolveSpecs.Take(16))
                    {
                        if (!string.IsNullOrEmpty(entry.Key) && entry.Key.Length <= 64)
                            specsPayload[entry.Key] = Bound(entry.Value ?? string.Empty, 512);
                    }
                    payload["specs"] = specsPayload;
                }
                if (engineTimeoutMs != null) payload["timeoutMs"] = engineTimeoutMs.Value;
                if (authorization != null)
                {
                    payload["permit"] = authorization.Permit;
                    if (knowledgeServerHash != null) payload["serverHash"] = knowledgeServerHash;
                }
                var command = InlineCommand(payload);
                // The extension bounds the base64 argument too (JSON escaping can exceed the character bound).
                if (((string)command["message"]!).Length > "/pomp-inline ".Length + (mode == "edit" ? MaxEditArgument : MaxInlineArgument))
                {
                    if (knowledge) throw new KnowledgeBatchInputException("large");
                    throw new InlineErrorException("input-too-large", InlineError("input-too-large"));
                }
                admission.Token.ThrowIfCancellationRequested();
                // In the pinned RPC engine a registered extension command is admitted BEFORE streaming
                // or queue handling (AgentSession.#dispatchPrompt). Never send a streamingBehavior:
                // source is only for the extension's tool-free model call, never a steer or follow-up.
                var cancelable = authorization != null || mode is "complete" or "rule-select" or "knowledge-select";
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancelable ? admission.Token : epoch);
                async Task SendAsync(JObject frame, CancellationToken token)
                {
                    var response = await origin!.SendCommandAsync(frame, TimeSpan.FromSeconds(12), token).ConfigureAwait(false);
                    if (!response.Success) throw new InvalidOperationException(PompLanguage.Pick("편집기 요청을 거부했어요.", "The inline request was rejected."));
                }

                async Task AuthorizeAsync(InlineAuthorization gate, CancellationToken token)
                {
                    // Credentials and local token counting are finished. Re-read the target outside
                    // the state lock and off the RPC reader; a rejection must reach the caller unchanged.
                    var challenge = await gate.Ready.Task.WithCancellation(token).ConfigureAwait(false);
                    var resume = InlineCommand(new JObject { ["id"] = id, ["sessionId"] = ownerSession, ["mode"] = "continue",
                        ["challenge"] = challenge, ["permit"] = gate.Permit });
                    token.ThrowIfCancellationRequested();
                    await beforeSend!(token).ConfigureAwait(false);
                    CheckInlineAdmission(idleOnly, alreadyAdmitted: true);
                    Task sending;
                    lock (_stateLock)
                    {
                        RequireCurrentLocked();
                        token.ThrowIfCancellationRequested();
                        if (ticket.Completion.Task.IsCompleted) return;
                        gate.Granted = true;
                        sending = SendAsync(resume, token);
                    }
                    await sending.ConfigureAwait(false);
                }

                InlineReply result;
                var cancelOnExit = authorization != null;
                try
                {
                    await SendAsync(command, authorization != null ? admission.Token : epoch).ConfigureAwait(false);
                    deadline.CancelAfter(resultTimeout);
                    using var expire = deadline.Token.Register(() => ticket.Completion.TrySetCanceled());
                    if (authorization != null)
                    {
                        var grant = AuthorizeAsync(authorization, deadline.Token);
                        // A switch, timeout or authenticated failure can arrive at any stage, including
                        // while the recheck is waiting for the workspace or the writer gate.
                        if (await Task.WhenAny(grant, ticket.Completion.Task).ConfigureAwait(false) == grant)
                            await grant.ConfigureAwait(false);
                        else { deadline.Cancel(); grant.Observe(); }
                    }
                    result = await ticket.Completion.Task.ConfigureAwait(false);
                    cancelOnExit = false;
                }
                catch (Exception ex) when (!knowledge && cancelable && !epoch.IsCancellationRequested &&
                    (ex is TimeoutException || ex is OperationCanceledException && deadline.IsCancellationRequested))
                {
                    cancelOnExit = true;
                    if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
                    throw new TimeoutException(PompLanguage.Pick("보조 모델 요청 시간이 초과됐어요.", "Inline assistance timed out."));
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !epoch.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                { throw new TimeoutException(PompLanguage.Pick("보조 모델 요청 시간이 초과됐어요.", "Inline assistance timed out.")); }
                finally
                {
                    // Also cancel an update whose pre-disclosure check failed or whose command has not
                    // yet been acknowledged. A late cancel cannot affect a newer request or the chat.
                    if (cancelOnExit && !epoch.IsCancellationRequested)
                    {
                        var cancel = InlineCommand(new JObject { ["id"] = id, ["sessionId"] = ownerSession, ["mode"] = "cancel" });
                        origin!.SendCommandAsync(cancel, TimeSpan.FromSeconds(3), epoch).Observe();
                    }
                }
                epoch.ThrowIfCancellationRequested();
                cancellationToken.ThrowIfCancellationRequested();
                if (mode != "resolve")
                    _logger.Debug("Editor " + mode + " answered by " + ((string?)result.Model?["provider"] ?? "?") + "/" + ((string?)result.Model?["id"] ?? "?") + " in " + started.ElapsedMilliseconds + " ms.");
                lock (_stateLock) RequireCurrentLocked();
                return result;
            }
            finally
            {
                lock (_stateLock) _inlineTicket = null;
                inlineSlot.Release();
            }
        }

        private static JObject InlineCommand(JObject payload) => new JObject
        {
            ["type"] = "prompt",
            ["message"] = "/pomp-inline " + Convert.ToBase64String(Encoding.UTF8.GetBytes(payload.ToString(Formatting.None)))
        };

        // Before sending source to the engine, at its provider handoff, and on both sides of manual approval.
        // The callback verifies the exact open buffer, not a disk copy or the editor that happens to have focus now.
        private async Task RequireInlineSourceAsync(InlineSource source, bool write, CancellationToken token)
        {
            var root = source.Root;
            var path = source.Path;
            var current = await AdapterGuard.RunAsync(_environment.GetWorkspaceRootAsync, _options.AdapterTimeout, _logger,
                "inline workspace", token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            lock (_stateLock)
                if (_sessionSwitchUncertain || WorkspaceSwitchBlock() != null || string.IsNullOrEmpty(source.SessionId) ||
                    source.SessionId != _info.SessionId || string.IsNullOrWhiteSpace(root) ||
                    !WorkPathComparer.Equals(NormalizePath(root), NormalizePath(current)) ||
                    !WorkPathComparer.Equals(NormalizePath(root), NormalizePath(_workingDirectory)))
                    throw new OperationCanceledException();

            await Task.Run(() =>
            {
                var full = ResolveEditorPath(root, path);
                var file = new FileInfo(full);
                if (!file.Exists) throw new InvalidOperationException(StaleRange);
                if (write && file.IsReadOnly)
                    throw new InvalidOperationException(PompLanguage.Pick("읽기 전용 파일이에요.", "The file is read-only."));
                RequireWorkspaceTrust(root);
                var args = new JObject { ["path"] = full };
                var roots = ToolRoots();
                var block = ProjectExecutionPolicy.CheckTool(root, HostToolNames.ReadBuffer, args, roots);
                if (write) block ??= ApprovalBlock(PermissionKind.FileWrite) ?? ProjectExecutionPolicy.CheckTool(root, InlineEditTool, args, roots);
                if (block != null) throw new InvalidOperationException(block);
            }, token).ConfigureAwait(false);
            await source.CheckEditor(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }

        /// <summary>One explicit decision for the editor's frozen selection replacements, even in automatic approval modes.</summary>
        public async Task<bool> RequestInlineEditAsync(InlineSource source, string preview, CancellationToken cancellationToken)
        {
            CancellationToken epoch;
            long revision;
            lock (_stateLock) { epoch = _epoch.Token; revision = _inlineSessionRevision; }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, epoch);
            async Task CheckAsync()
            {
                await RequireInlineSourceAsync(source, true, linked.Token).ConfigureAwait(false);
                lock (_stateLock)
                    if (revision != _inlineSessionRevision || epoch != _epoch.Token)
                        throw new OperationCanceledException();
            }

            await CheckAsync().ConfigureAwait(false);
            var answer = await _gate.RequestAsync(new PermissionRequest
            {
                Kind = PermissionKind.FileWrite, Source = PermissionSource.HostTool, ToolName = InlineEditTool, Target = source.Path,
                Title = PompLanguage.Pick("편집기에 수정을 적용할까요?", "Apply the inline edit?"),
                Message = PompLanguage.Pick("편집기에서 한 번에 실행 취소할 수 있어요. 파일은 저장하지 않아요.", "One undoable editor edit. The file will not be saved."),
                Diff = preview, CanRemember = false, RequiresUserDecision = true,
            }, linked.Token).ConfigureAwait(false);
            if (!answer.IsAllowed) return false;
            await CheckAsync().ConfigureAwait(false);
            return true;
        }

        private bool HandleInlineNotification(string? message, OmpConnection? origin)
        {
            if (HandleTokenCountNotification(message, origin) || HandleLocalModelsNotification(message, origin)) return true;
            if (message == null || !message.StartsWith(InlineResultPrefix, StringComparison.Ordinal)) return false;
            // Also consume late results: they must not leak code into the chat transcript.
            // A 40,000-unit result may expand to six JSON bytes per unit before base64.
            if (message.Length > MaxEditArgument) return true;
            try
            {
                var payload = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(message.Substring(InlineResultPrefix.Length))));
                var id = payload["id"]?.Type == JTokenType.String ? (string?)payload["id"] : null;
                var error = payload["error"]?.Type == JTokenType.String ? (string?)payload["error"] : null;
                InlineTicket? ticket;
                lock (_stateLock)
                {
                    ticket = _inlineTicket;
                    if (ticket == null || id != ticket.Id || !ReferenceEquals(ticket.Origin, origin) || ticket.Completion.Task.IsCompleted) return true;
                    if (ticket.Authorization is { } authorization)
                    {
                        if (!ReferenceEquals(origin, _epochConnection) || authorization.SessionId != _info.SessionId ||
                            payload["sessionId"]?.Type != JTokenType.String || (string?)payload["sessionId"] != authorization.SessionId) return true;
                        if (payload["challenge"] != null)
                        {
                            if (payload["challenge"]?.Type == JTokenType.String && payload["text"] == null && payload["error"] == null &&
                                Guid.TryParseExact((string?)payload["challenge"], "N", out _))
                                authorization.Ready.TrySetResult((string)payload["challenge"]!);
                            return true;
                        }
                        // The extension never puts the private permit in its readiness notification.
                        // Only authenticated failures (e.g. context too small) can finish before grant.
                        if (payload["permit"]?.Type != JTokenType.String || (string?)payload["permit"] != authorization.Permit ||
                            (!authorization.Granted && error == null)) return true;
                    }
                }
                var text = payload["text"]?.Type == JTokenType.String ? (string?)payload["text"] : null;
                if (error != null) ticket.Completion.TrySetException(new InlineErrorException(InlineErrorCode(error), InlineError(error)));
                else if (text == null || text.Length > 40000 || text.IndexOf('\0') >= 0) ticket.Completion.TrySetException(new InlineErrorException("invalid-result", PompLanguage.Pick("편집기 결과가 올바르지 않아요.", "The inline result is invalid.")));
                else ticket.Completion.TrySetResult(new InlineReply(text, InlineModelOf(payload["model"] as JObject), InlineModelsOf(payload["models"] as JObject)));
            }
            catch (Exception ex) when (ex is FormatException || ex is JsonException || ex is InvalidCastException)
            { _logger.Debug("Ignored a malformed inline result."); }
            return true;
        }
        private sealed class InlineErrorException : InvalidOperationException
        {
            public InlineErrorException(string code, string message) : base(message) { Code = code; }
            public string Code { get; }
        }

        private static string InlineErrorCode(string error)
        {
            switch (error)
            {
                case "conversation-changed": case "Conversation changed before inline inference. Request a fresh suggestion.": return "conversation-changed";
                case "invalid-model": case "Invalid inline model selection.": return "invalid-model";
                case "model-unavailable": case "The editor model is unavailable.": case "The editor model is unavailable. Choose another one in POMP (Accounts > Editor model).": return "model-unavailable";
                case "timed-out": case "Inline model request timed out.": return "timed-out";
                case "invalid-result": return "invalid-result";
                case "input-too-large": return "input-too-large";
                default: return "request-failed";
            }
        }

        private static string InlineError(string error)
        {
            switch (error)
            {
                case "conversation-changed": case "Conversation changed before inline inference. Request a fresh suggestion.":
                    return PompLanguage.Pick("편집기 요청 전에 대화가 바뀌었어요.", "The conversation changed before the editor request.");
                case "invalid-model": case "Invalid inline model selection.":
                    return PompLanguage.Pick("보조 모델이 올바르지 않아요.", "The helper model selection is invalid.");
                case "model-unavailable": case "The editor model is unavailable.": case "The editor model is unavailable. Choose another one in POMP (Accounts > Editor model).":
                    return PompLanguage.Pick("보조 모델을 사용할 수 없어요.", "The helper model is unavailable.");
                case "timed-out": case "Inline model request timed out.":
                    return PompLanguage.Pick("보조 모델 요청 시간이 초과됐어요.", "The helper model request timed out.");
                case "invalid-result":
                    return PompLanguage.Pick("편집기 결과가 올바르지 않아요.", "The editor result is invalid.");
                case "input-too-large":
                    return PompLanguage.Pick("입력 한도 초과", "Input too large");
                default:
                    return PompLanguage.Pick("보조 모델 요청에 실패했어요.", "The helper model request failed.");
            }
        }

        private sealed class InlineBusyException : InvalidOperationException
        {
            public InlineBusyException(string message) : base(message) { }
        }

        private void InvalidateInlineSessionLocked()
        {
            _inlineSessionRevision++;
            _inlineTicket?.Completion.TrySetException(new InlineErrorException("conversation-changed", InlineError("conversation-changed")));
        }

        private void CheckInlineAdmission(bool idleOnly, bool alreadyAdmitted = false)
        {
            if (!_settings.LoadOmpExtensions || _bridge.State != BridgeState.Running)
            {
                var reason = PompLanguage.Pick("POMP에 연결되어 있지 않거나 확장이 꺼져 있어요.", "POMP is not connected or its extensions are off.");
                // Stop changes the bridge state before cancelling its epoch. A queued request
                // lost its engine in either case; do not surface it as a new editor error.
                if (alreadyAdmitted) throw new OperationCanceledException(reason);
                throw new InlineErrorException("disconnected", reason);
            }
            lock (_stateLock)
                if (_sessionSwitchUncertain || _recoveryStatus != "ready" || WorkspaceSwitchBlock() != null)
                    throw new InlineErrorException("conversation-changed", InlineError("conversation-changed"));
            // Speculative work keeps the idle-only policy; explicit editor requests need no chat slot.
            if (!idleOnly) return;
            if (_ui.PendingRequestCount > 0) throw new InlineBusyException(PompLanguage.Pick("승인이나 질문이 대기 중이에요.", "An approval or question is pending."));
            lock (_stateLock) if (_info.IsStreaming || _turns.Count != 0) throw new InlineBusyException(PompLanguage.Pick("에이전트가 응답 중이에요.", "The main agent is busy."));
        }

        /// <summary>The model the engine used (<c>{ provider, id, name? }</c>), only when its parts are plain bounded text.</summary>
        private static JObject? InlineModelOf(JObject? model)
        {
            static string? Part(JToken? token) => token?.Type == JTokenType.String && ((string)token!).Length is > 0 and <= 200 && !((string)token!).Any(char.IsControl) ? (string)token! : null;
            var provider = Part(model?["provider"]);
            var id = Part(model?["id"]);
            if (provider == null || id == null) return null;
            var result = new JObject { ["provider"] = provider, ["id"] = id };
            var name = Part(model!["name"]);
            if (name != null) result["name"] = name;
            return result;
        }

        private static IReadOnlyDictionary<string, JObject?>? InlineModelsOf(JObject? models)
        {
            if (models == null) return null;
            var result = new Dictionary<string, JObject?>(StringComparer.Ordinal);
            foreach (var prop in models.Properties().Take(16))
            {
                if (prop.Name.Length == 0 || prop.Name.Length > 64) continue;
                result[prop.Name] = InlineModelOf(prop.Value as JObject);
            }
            return result;
        }

        private static string Bound(string text, int max) => text.Length <= max ? text : text.Substring(0, max);
        private static string Tail(string text, int max) => text.Length <= max ? text : text.Substring(text.Length - max);
        private sealed class InlineAuthorization
        {
            public InlineAuthorization(string sessionId) { SessionId = sessionId; }
            public string SessionId { get; }
            public string Permit { get; } = Guid.NewGuid().ToString("N");
            public TaskCompletionSource<string> Ready { get; } = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool Granted; // Protected by _stateLock.
        }

        private sealed class InlineTicket
        {
            public InlineTicket(string id, OmpConnection? origin) { Id = id; Origin = origin; }
            public string Id { get; }
            public OmpConnection? Origin { get; }
            public InlineAuthorization? Authorization { get; set; }
            public TaskCompletionSource<InlineReply> Completion { get; } = new TaskCompletionSource<InlineReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class InlineReply
        {
            public InlineReply(string text, JObject? model, IReadOnlyDictionary<string, JObject?>? models = null) { Text = text; Model = model; Models = models; }
            public string Text { get; }
            public JObject? Model { get; }
            public IReadOnlyDictionary<string, JObject?>? Models { get; }
        }
    }
}
