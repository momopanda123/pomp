using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        private string _recordedSession = "";
        private string? _sessionFile;
        private string _sessionFolderRoot = "";
        private volatile bool _sessionSwitchUncertain;
        private string _uncertainSessionPath = "";
        private OmpConnection? _uncertainSessionConnection;

        /// <summary>The start of omp's error when none of a session's saved models resolves any more (omp 18.6.3 and later).</summary>
        private const string ModelNotRestoredPrefix = "Could not restore model ";

        /// <summary>
        /// switch_session to <paramref name="path"/>. omp 18.6.3 refuses a session whose saved models it cannot resolve (removed from the
        /// catalog, provider signed out); then the switch is sent again bound to the model the engine uses now, and a notice says so. The
        /// engine is asked for that model: the host's copy can still name the unavailable one (a restart right after signing out of its
        /// provider), and binding to it fails again with "Model not found".
        /// </summary>
        private async Task<ResponseFrame> SwitchSessionAsync(OmpConnection connection, string path, CancellationToken token)
        {
            var response = await connection.SendCommandAsync(new JObject { ["type"] = "switch_session", ["sessionPath"] = path }, TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
            var error = response.Success ? null : response.Error;
            if (error == null || !error.StartsWith(ModelNotRestoredPrefix, StringComparison.Ordinal)) return response;
            var saved = error.Substring(ModelNotRestoredPrefix.Length).Trim();
            var cut = 0;
            while (cut < saved.Length && !char.IsWhiteSpace(saved[cut]) && saved[cut] != ',') cut++;
            saved = saved.Substring(0, cut).TrimEnd('.');
            var model = await EngineModelAsync(connection, token).ConfigureAwait(false);
            if (model == null) { lock (_stateLock) model = _info.Model; }
            if (model == null || string.IsNullOrEmpty(model.Provider) || AcpCatalog.IsReserved(model.Provider) || string.IsNullOrEmpty(model.Id)) return response;
            var retry = await connection.SendCommandAsync(new JObject { ["type"] = "switch_session", ["sessionPath"] = path, ["provider"] = model.Provider, ["modelId"] = model.Id },
                TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
            if (retry.Success && retry.Data.GetBool("cancelled") != true)
            {
                var current = model.Provider + "/" + model.Id;
                PostNotice("info", saved.Length > 0 && saved.Length <= 200
                    ? PompLanguage.Pick("저장된 모델 {0}을(를) 쓸 수 없어 {1}(으)로 열었어요.", "The saved model {0} is unavailable; the conversation uses {1}.", saved, current)
                    : PompLanguage.Pick("저장된 모델을 쓸 수 없어 {0}(으)로 열었어요.", "The saved model is unavailable; the conversation uses {0}.", current));
            }
            return retry;
        }

        /// <summary>The model the engine uses now (get_state), or null when it cannot be read.</summary>
        private static async Task<ModelInfoPayload?> EngineModelAsync(OmpConnection connection, CancellationToken token)
        {
            try
            {
                var reply = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
                if (!reply.Success || reply.Data is not JObject state || state["model"] is not JObject model) return null;
                var provider = model.GetString("provider"); var id = model.GetString("id");
                return string.IsNullOrEmpty(provider) || string.IsNullOrEmpty(id) ? null : new ModelInfoPayload { Provider = provider!, Id = id! };
            }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { return null; }
        }

        private void RememberSession(JObject state)
        {
            string root;
            lock (_stateLock) root = _workingDirectory;
            var path = state.GetString("sessionFile"); var id = state.GetString("sessionId"); var name = state.GetString("sessionName") ?? "";
            if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(path) || string.IsNullOrEmpty(id)) return;
            var key = root + "\n" + path + "\n" + name;
            lock (_stateLock) if (_recordedSession == key) return;
            _sessionReferences.Enqueue(() => Task.Run(() => {
                try { if (new RecentSessionStore(_environment.DataDirectory, root).Remember(id!, path!, name)) { lock (_stateLock) _recordedSession = key; } }
                catch (Exception ex) { _logger.Warn("Recent session reference was not saved: " + ex.Message); }
            }));
        }

        private async Task HandleRecentSessionsAsync(JObject args, Func<string, string, bool>? ownedElsewhere = null, string? expectedId = null,
            Func<string, string, string, CancellationToken, Task<bool>>? renameElsewhere = null, bool deferPublish = false)
        {
            if (IsAcp || IsAcpId(args.GetString("id"))) { await HandleAcpHistoryAsync(args, ownedElsewhere, renameElsewhere).ConfigureAwait(false); return; }
            var requestId = args.GetString("requestId"); var action = args.GetString("action") ?? "refresh"; var switched = false; var engineSettled = false; string? pageSession = null;
            string knownRoot; lock (_stateLock) knownRoot = _workingDirectory;
            var answer = new JObject { ["requestId"] = requestId, ["root"] = knownRoot, ["entries"] = new JArray() };
            RecentSessionStore? store = null;
            try
            {
                if (args.GetString("backend") is string ownerKind && ownerKind != "omp")
                    throw new InvalidOperationException(PompLanguage.Pick("이 대화는 OMP 대화가 아니에요.", "This is not an OMP conversation."));
                if (action != "refresh" && action != "switch" && action != "messages" && action != "preview" && action != "rename" && action != "compact" && action != "delete") throw new ArgumentException(PompLanguage.Pick("알 수 없는 세션 기록 명령이에요.", "Unknown session-history command."));
                if (!_managedWorkspace && action == "switch" && SessionChangeBusy())
                {
                    DeferSessionChange(() => HandleRecentSessionsAsync(args, ownedElsewhere), requestId ?? "", "history-switch", null, null);
                    return;
                }
                string? name = null; string? instructions = null;
                if (action == "rename")
                {
                    name = args.GetString("name");
                    if (name == null || name.Any(char.IsControl) || (name = name.Trim()).Length < 1 || name.Length > 120) throw new ArgumentException(PompLanguage.Pick("세션 이름이 올바르지 않아요.", "The session name is invalid."));
                }
                if (action == "compact")
                {
                    if (args["instructions"] != null && args["instructions"]!.Type != JTokenType.Null && args["instructions"]!.Type != JTokenType.String) throw new ArgumentException(PompLanguage.Pick("컨텍스트 압축 지침 형식이 올바르지 않아요.", "The compaction instructions are invalid."));
                    instructions = args.GetString("instructions");
                    if (instructions != null && instructions.Length > 2000) throw new ArgumentException(PompLanguage.Pick("컨텍스트 압축 지침이 너무 길어요.", "The compaction instructions are too long."));
                }
                var root = await _environment.GetWorkspaceRootAsync(_disposeCts.Token).ConfigureAwait(false);
                store = new RecentSessionStore(_environment.DataDirectory, root);
                answer["root"] = root;
                bool engineWorkspaceMatches;
                lock (_stateLock)
                {
                    engineWorkspaceMatches = string.Equals(NormalizePath(root), NormalizePath(_workingDirectory), StringComparison.OrdinalIgnoreCase);
                    if (!string.Equals(NormalizePath(root), NormalizePath(_sessionFolderRoot), StringComparison.OrdinalIgnoreCase))
                    {
                        _sessionFile = null; _sessionFolderRoot = "";
                    }
                }
                if (!engineWorkspaceMatches && action != "refresh" && action != "preview") throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 바뀌었어요.", "Workspace changed."));
                OmpConnection? connection; CancellationToken epoch;
                lock (_stateLock) { connection = _epochConnection; epoch = _epoch.Token; }
                using var token = CancellationTokenSource.CreateLinkedTokenSource(epoch, _disposeCts.Token);
                if (_recoveryStatus == "restoring") throw new InvalidOperationException(PompLanguage.Pick("대화를 복원하고 있어요.", "Conversation recovery is in progress."));
                if (_recoveryStatus == "failed" && action != "refresh" && action != "preview" && action != "switch") throw new InvalidOperationException(PompLanguage.Pick("대화가 복원되지 않았어요.", "The conversation is not recovered."));
                if (_sessionSwitchUncertain && _recoveryStatus == "ready" && action != "preview")
                {
                    if (connection == null || _bridge.State != BridgeState.Running) throw new InvalidOperationException(PompLanguage.Pick("POMP가 연결되지 않았어요.", "POMP is not connected."));
                    var recovered = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(10), token.Token).ConfigureAwait(false);
                    if (!recovered.Success || !(recovered.Data is JObject recoveredState)) throw new InvalidOperationException(PompLanguage.Pick("활성 세션이 아직 확실하지 않아요.", "The active session is still uncertain."));
                    // Judge the switch only once the engine is settled: right after it, omp may still be loading or draining work.
                    recoveredState = await WaitForSettledStateAsync(connection, recoveredState, token.Token, "Session switch check").ConfigureAwait(false);
                    if (recoveredState.GetBool("isSettled") != true || (ReferenceEquals(_uncertainSessionConnection, connection) && !SameSessionPath(recoveredState.GetString("sessionFile"), _uncertainSessionPath)))
                        throw new InvalidOperationException(PompLanguage.Pick("요청한 세션 전환은 확인되지 않았어요.", "The requested session switch is not confirmed."));
                    token.Token.ThrowIfCancellationRequested();
                    if (!ApplyState(recoveredState, currentLocked: () => ReferenceEquals(connection, _epochConnection), confirmSession: true))
                        throw new OperationCanceledException(token.Token);
                    _gate.ResetSession(); ClearRestoredHistory(); _ui.ClearTranscript();
                    _ui.Post(UiMessageTypes.SessionNewResult, new SessionNewResultPayload { Status = "completed" });
                    try { await RestoreTranscriptAsync(connection, token.Token, beginReplayImmediately: true).ConfigureAwait(false); }
                    catch (Exception ex) when (!(ex is OperationCanceledException)) { _logger.Warn("Could not restore the reconciled session's transcript: " + ex.Message); }
                }
                if (action != "preview" && engineWorkspaceMatches && _bridge.State == BridgeState.Running && connection != null)
                {
                    (long Streaming, long Mode) revision; lock (_stateLock) revision = SnapshotRevisionLocked;
                    var latest = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(10), token.Token).ConfigureAwait(false);
                    if (!latest.Success || !(latest.Data is JObject latestState)) throw new InvalidOperationException(PompLanguage.Pick("현재 세션 상태를 확인할 수 없어요.", "Cannot establish the current session state."));
                    token.Token.ThrowIfCancellationRequested();
                    // A reply of a connection that was replaced meanwhile must not overwrite the new connection's state.
                    if (!ApplyState(latestState, revision, currentLocked: () => ReferenceEquals(connection, _epochConnection)) && !ReferenceEquals(connection, _epochConnection))
                        throw new OperationCanceledException(token.Token);
                    pageSession = latestState.GetString("sessionId");
                    engineSettled = latestState.GetBool("isSettled") == true;
                }
                else if (action != "refresh" && action != "preview") throw new InvalidOperationException(PompLanguage.Pick("POMP가 연결되지 않았어요.", "POMP is not connected."));

                if (action == "switch" || action == "messages" || action == "compact" || action == "delete")
                {
                    if (action == "messages" && args.GetString("sessionId") != pageSession) throw new InvalidOperationException(PompLanguage.Pick("세션이 바뀌었어요.", "Session changed."));
                    lock (_stateLock) if (_info.IsStreaming || _info.HasPendingAsyncWork || _turns.Count > 0 || (action != "messages" && !engineSettled)) throw new InvalidOperationException(PompLanguage.Pick("현재 세션이나 백그라운드 작업이 진행 중이에요.", "The current session or background work is still running."));
                    if (_ui.PendingRequestCount > 0) throw new InvalidOperationException(PompLanguage.Pick("대기 중인 승인이나 질문이 있어요.", "An approval or question is pending."));
                    if (_bridge.State != BridgeState.Running) throw new InvalidOperationException(PompLanguage.Pick("POMP가 연결되지 않았어요.", "POMP is not connected."));
                }
                if (action == "switch")
                {
                    if (_terminalJobs.HasUnfinishedWork || _interactiveTerminal.HasUnfinishedWork) throw new InvalidOperationException(PompLanguage.Pick("실행 중인 터미널 작업이 있어요.", "A terminal job is still running."));
                    string? activeFile; lock (_stateLock) activeFile = _sessionFile;
                    var path = await Task.Run(() =>
                    {
                        var rootArg = args.GetString("root") ?? ""; var handle = args.GetString("id") ?? "";
                        if (expectedId == null) return store.Resolve(rootArg, handle, activeFile);
                        var target = store.ResolveForOpen(rootArg, handle, activeFile);
                        if (target.Id != expectedId) throw new InvalidOperationException(PompLanguage.Pick("선택한 대화가 바뀌었어요.", "The selected conversation changed."));
                        return target.Path;
                    }, token.Token).ConfigureAwait(false);
                    token.Token.ThrowIfCancellationRequested();
                    lock (_stateLock)
                    {
                        if (!ReferenceEquals(connection, _epochConnection)) throw new OperationCanceledException(token.Token);
                        _uncertainSessionPath = path; _uncertainSessionConnection = connection; _sessionSwitchUncertain = true;
                    }
                    var response = await SwitchSessionAsync(connection!, path, token.Token).ConfigureAwait(false);
                    token.Token.ThrowIfCancellationRequested();
                    if (!response.Success || response.Data.GetBool("cancelled") == true)
                    {
                        lock (_stateLock)
                            if (ReferenceEquals(connection, _epochConnection)) _sessionSwitchUncertain = _recoveryStatus != "ready";
                        throw new InvalidOperationException(response.Error ?? PompLanguage.Pick("세션 전환이 취소됐어요.", "The session switch was cancelled."));
                    }
                    token.Token.ThrowIfCancellationRequested();
                    var current = await connection!.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(10), token.Token).ConfigureAwait(false);
                    token.Token.ThrowIfCancellationRequested();
                    if (!current.Success || current.Data is not JObject currentState || !SameSessionPath(currentState.GetString("sessionFile"), path) || string.IsNullOrEmpty(currentState.GetString("sessionId")))
                        throw new InvalidOperationException(PompLanguage.Pick("선택한 세션 상태를 확인하지 못했어요.", "Could not confirm the selected session state."));
                    currentState = await WaitForSettledStateAsync(connection, currentState, token.Token, "Session switch").ConfigureAwait(false);
                    if (currentState.GetBool("isSettled") != true || !SameSessionPath(currentState.GetString("sessionFile"), path) || string.IsNullOrEmpty(currentState.GetString("sessionId"))
                        || (expectedId != null && currentState.GetString("sessionId") != expectedId))
                        throw new InvalidOperationException(PompLanguage.Pick("선택한 세션 상태를 확인하지 못했어요.", "Could not confirm the selected session state."));
                    token.Token.ThrowIfCancellationRequested();
                    if (!ApplyState(currentState, acceptRecovery: true, currentLocked: () => ReferenceEquals(connection, _epochConnection), confirmSession: true))
                        throw new OperationCanceledException(token.Token);
                    pageSession = currentState.GetString("sessionId");
                    lock (_stateLock) _recordedSession = "";
                    switched = true; _gate.ResetSession(); EndAllTurns("aborted", null); ClearRestoredHistory(); _ui.ClearTranscript();
                    _ui.Post(UiMessageTypes.SessionNewResult, new SessionNewResultPayload { RequestId = requestId, Status = "completed" });
                    try { await RestoreTranscriptAsync(connection, token.Token, beginReplayImmediately: true).ConfigureAwait(false); }
                    catch (Exception ex) when (!(ex is OperationCanceledException)) { _logger.Warn("Could not restore the switched session's transcript: " + ex.Message); }
                }
                if (action == "delete")
                    await DeleteRecentSessionAsync(store, args, root, connection!, token.Token, ownedElsewhere).ConfigureAwait(false);
                if (action == "rename")
                {
                    if (args.GetString("id") is string selectedHandle && !string.IsNullOrEmpty(selectedHandle))
                    {
                        var selectedRoot = args.GetString("root") ?? "";
                        var selectedSessionId = args.GetString("sessionId") ?? "";
                        string? currentFile, currentId, currentName;
                        lock (_stateLock) { currentFile = _sessionFile; currentId = _info.SessionId; currentName = _info.SessionName; }
                        await _sessionReferences.Enqueue(() => Task.CompletedTask).ConfigureAwait(false);
                        var target = await Task.Run(() => store.ResolveForRename(selectedRoot, selectedHandle, selectedSessionId, currentFile, currentId, currentName), token.Token).ConfigureAwait(false);
                        token.Token.ThrowIfCancellationRequested();
                        if (target.SessionId == pageSession || SameSessionPath(target.Path, currentFile))
                            await RenameActiveConnectionAsync(connection!, name!, token.Token).ConfigureAwait(false);
                        else if (renameElsewhere != null && await renameElsewhere(target.SessionId, target.Path, name!, token.Token).ConfigureAwait(false))
                        {
                            // Renamed via the live sibling tab's engine.
                        }
                        else
                            await Task.Run(() => store.RenameOffline(target.Path, target.SessionId, name!), token.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        if (args.GetString("sessionId") is string expectedSession && expectedSession != pageSession)
                            throw new InvalidOperationException(PompLanguage.Pick("세션이 바뀌었어요.", "Session changed."));
                        await RenameActiveConnectionAsync(connection!, name!, token.Token).ConfigureAwait(false);
                    }
                }
                if (action == "compact")
                {
                    var command = OmpCommands.Compact(instructions);
                    // omp sends no event for a compaction it was asked for (only automatic ones have auto_compaction_*): the chat hears it from here.
                    PostNotice("info", PompLanguage.Pick("컨텍스트 압축 중", "Compacting context"));
                    var response = await connection!.SendCommandAsync(command, TimeSpan.FromMinutes(5), token.Token).ConfigureAwait(false);
                    if (!response.Success) throw new InvalidOperationException(response.Error ?? PompLanguage.Pick("현재 세션을 업데이트하지 못했어요.", "Could not update the current session."));
                    (long Streaming, long Mode) revision; lock (_stateLock) revision = SnapshotRevisionLocked;
                    var current = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(10), token.Token).ConfigureAwait(false);
                    if (!current.Success || current.Data is not JObject currentState) throw new InvalidOperationException(PompLanguage.Pick("현재 세션 상태를 새로고침하지 못했어요.", "Could not refresh the current session state."));
                    token.Token.ThrowIfCancellationRequested();
                    // The breakdown measured before the compaction is stale: ApplyState measures the conversation again.
                    ForgetContextBreakdown();
                    ApplyState(currentState, revision, currentLocked: () => ReferenceEquals(connection, _epochConnection));
                    PostNotice("info", CompactedNotice((response.Data as JObject)?.GetLong("tokensBefore"), currentState.GetObject("contextUsage")?.GetLong("tokens")));
                }
                if ((action == "switch" && !deferPublish) || action == "messages")
                {
                    var cursor = args.GetString("cursor");
                    if (cursor != null && cursor.Length > 2048) throw new ArgumentException(PompLanguage.Pick("기록 커서가 올바르지 않아요.", "The history cursor is invalid."));
                    var pageCommand = new JObject { ["type"] = "get_messages_page", ["limit"] = 40 };
                    if (action == "messages" && cursor != null) pageCommand["cursor"] = cursor;
                    var page = await connection!.SendCommandAsync(pageCommand, TimeSpan.FromSeconds(20), token.Token).ConfigureAwait(false);
                    if (!page.Success) throw new InvalidOperationException(page.Error ?? PompLanguage.Pick("세션 메시지를 읽지 못했어요.", "Could not read session messages."));
                    var texts = new JArray(); var remaining = 100000; var messageBytes = 0;
                    void Add(string role, string? text)
                    {
                        var requestFiles = role == "user" ? PromptDisplay.RequestFiles(text) : null;
                        if (role == "user") text = PromptDisplay.UserPreview(text);
                        var length = Math.Min(remaining, Math.Min(text?.Length ?? 0, 12000));
                        var item = new JObject { ["role"] = role, ["text"] = (text ?? "").Substring(0,length), ["truncated"] = length < (text?.Length ?? 0), ["requestFiles"] = PromptDisplay.RequestFilesJson(requestFiles) };
                        messageBytes += System.Text.Encoding.UTF8.GetByteCount(item.ToString(Newtonsoft.Json.Formatting.None)) + 1;
                        if (messageBytes > 1800 * 1024) throw new InvalidOperationException(PompLanguage.Pick("파일 범위를 포함한 기록 페이지가 너무 커요.", "This history page is too large to display with its complete file scopes."));
                        texts.Add(item); remaining -= length;
                    }
                    HashSet<string>? exchanges = null;
                    foreach (var message in (page.Data?["messages"] as JArray ?? new JArray()).OfType<JObject>())
                    {
                        if (ChatMessageBranch.AcpRecord(message) is JObject record)
                        {
                            if (!(exchanges ??= new HashSet<string>(StringComparer.Ordinal)).Add(record.GetString("relayId")!)) continue;
                            foreach (var item in ChatMessageBranch.AcpMessages(record)) Add(item.Role, item.Text);
                            continue;
                        }
                        var role = message.GetString("role"); if (role != "user" && role != "assistant") continue;
                        var content = message["content"];
                        Add(role, content?.Type == JTokenType.String ? (string?)content : string.Join("\n", (content as JArray ?? new JArray()).OfType<JObject>().Select(p => p.AnswerText()).Where(t => t != null)));
                    }
                    answer["messages"] = texts; answer["nextCursor"] = page.Data?["nextCursor"]; answer["totalMessages"] = page.Data?["totalMessages"];
                    answer["sessionId"] = pageSession;
                }
            }
            catch (Exception ex)
            {
                if (deferPublish && !switched) throw;
                if (action == "delete")
                {
                    answer["error"] = ex is SessionDeletionException ? ex.Message : PompLanguage.Pick("대화를 삭제하지 못했어요.", "Could not delete the conversation.");
                    // The page shows only the generic text for these: the log keeps what actually failed.
                    if (!(ex is SessionDeletionException)) _logger.Warn("Conversation deletion failed: " + ex.GetType().Name + ": " + ex.Message + (ex.InnerException != null ? " (" + ex.InnerException.Message + ")" : ""));
                }
                else answer["error"] = (_sessionSwitchUncertain ? PompLanguage.Pick("세션 전환 결과가 확실하지 않아요. ", "Session switch outcome is uncertain. ") : "") + (switched ? PompLanguage.Pick("세션은 바뀌었지만 기록을 불러오지 못했어요: ", "Session changed, but history could not be loaded: ") : "") + ex.Message;
                // The page shows no session-list error for header /rename or /compact: the chat says what happened (for /compact like its start and end).
                if (action == "compact") PostNotice("warning", PompLanguage.Pick("컨텍스트를 압축하지 못했어요: ", "The context could not be compacted: ") + ex.Message);
                if (action == "rename" && string.IsNullOrEmpty(args.GetString("id"))) PostNotice("warning", PompLanguage.Pick("대화 이름을 바꾸지 못했어요: ", "The conversation could not be renamed: ") + ex.Message);
                if (action == "switch" && !switched) _ui.Post(UiMessageTypes.SessionNewResult, new SessionNewResultPayload { RequestId = requestId, Status = "failed", Message = ex.Message });
            }
            if (deferPublish) return;
            // File enumeration/parsing (and reference writes) must not hold the chat/Stop command queue hostage.
            PublishRecentSessionsAsync(store, answer, action == "preview" ? args.GetString("id") ?? "" : null).Forget(_logger, "session history listing");
        }

        private async Task RenameActiveConnectionAsync(OmpConnection connection, string name, CancellationToken token)
        {
            var response = await connection.SendCommandAsync(new JObject { ["type"] = "set_session_name", ["name"] = name }, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
            if (!response.Success) throw new InvalidOperationException(response.Error ?? PompLanguage.Pick("현재 세션을 업데이트하지 못했어요.", "Could not update the current session."));
            (long Streaming, long Mode) revision; lock (_stateLock) revision = SnapshotRevisionLocked;
            var current = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
            if (!current.Success || current.Data is not JObject currentState) throw new InvalidOperationException(PompLanguage.Pick("현재 세션 상태를 새로고침하지 못했어요.", "Could not refresh the current session state."));
            token.ThrowIfCancellationRequested();
            ApplyState(currentState, revision, currentLocked: () => ReferenceEquals(connection, _epochConnection));
            if (currentState.GetString("sessionFile") is string file && !string.IsNullOrEmpty(file))
                RecentSessionStore.InvalidateCache(file);
        }

        internal Task RenameLiveConversationAsync(string expectedSessionId, string name, CancellationToken callerToken) =>
            _commands.Enqueue(async () =>
            {
                if (IsAcp)
                {
                    if (ConversationId != expectedSessionId) throw new InvalidOperationException(PompLanguage.Pick("선택한 대화가 바뀌었어요. 목록을 새로 고쳐 주세요.", "The selected conversation changed. Refresh the list."));
                    SetAcpName(name);
                    return;
                }
                OmpConnection? connection; CancellationToken epoch;
                lock (_stateLock) { connection = _epochConnection; epoch = _epoch.Token; }
                if (_recoveryStatus == "restoring") throw new InvalidOperationException(PompLanguage.Pick("대화를 복원하고 있어요.", "Conversation recovery is in progress."));
                if (_recoveryStatus == "failed") throw new InvalidOperationException(PompLanguage.Pick("대화가 복원되지 않았어요.", "The conversation is not recovered."));
                if (_sessionSwitchUncertain) throw new InvalidOperationException(PompLanguage.Pick("활성 세션이 아직 확실하지 않아요.", "The active session is still uncertain."));
                if (connection == null || _bridge.State != BridgeState.Running) throw new InvalidOperationException(PompLanguage.Pick("해당 탭의 대화가 연결되어 있지 않아요.", "The conversation in that tab is not connected."));
                using var token = CancellationTokenSource.CreateLinkedTokenSource(epoch, _disposeCts.Token, callerToken);
                (long Streaming, long Mode) revision; lock (_stateLock) revision = SnapshotRevisionLocked;
                var latest = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(10), token.Token).ConfigureAwait(false);
                if (!latest.Success || latest.Data is not JObject latestState) throw new InvalidOperationException(PompLanguage.Pick("세션 상태를 확인할 수 없어요.", "Cannot establish the session state."));
                token.Token.ThrowIfCancellationRequested();
                if (!ApplyState(latestState, revision, currentLocked: () => ReferenceEquals(connection, _epochConnection)) && !ReferenceEquals(connection, _epochConnection))
                    throw new OperationCanceledException(token.Token);
                if (latestState.GetString("sessionId") != expectedSessionId)
                    throw new InvalidOperationException(PompLanguage.Pick("선택한 대화가 바뀌었어요. 목록을 새로 고쳐 주세요.", "The selected conversation changed. Refresh the list."));
                await RenameActiveConnectionAsync(connection, name, token.Token).ConfigureAwait(false);
                await _sessionReferences.Enqueue(() => Task.CompletedTask).ConfigureAwait(false);
            });

        /// <summary>The chat notice after a /compact: the context before and after when the engine reported both.</summary>
        private static string CompactedNotice(long? before, long? after) =>
            before is long from && after is long to && from > 0 && to >= 0
                ? PompLanguage.Pick(
                    "컨텍스트를 압축했어요: {0} → {1} 토큰",
                    "Context compacted: {0} → {1} tokens",
                    from.ToString("N0", CultureInfo.InvariantCulture), to.ToString("N0", CultureInfo.InvariantCulture))
                : PompLanguage.Pick("컨텍스트를 압축했어요.", "Context compacted.");

        internal async Task PublishManagedHistoryAsync(string root, string? requestId, string? error = null, string? previewId = null)
        {
            if (IsAcp && previewId == null) await RefreshAcpSessionsAsync(root).ConfigureAwait(false);
            var answer = new JObject { ["requestId"] = requestId, ["root"] = root, ["entries"] = new JArray() };
            if (error != null) answer["error"] = error;
            await PublishRecentSessionsAsync(root.Length == 0 ? null : new RecentSessionStore(_environment.DataDirectory, root), answer, previewId).ConfigureAwait(false);
        }

        // Every conversation of a workspace lists the same rows: omp's journals and the Antigravity sessions known here.
        private async Task PublishRecentSessionsAsync(RecentSessionStore? store, JObject answer, string? previewId)
        {
            try
            {
                string? path, id, name;
                lock (_stateLock)
                {
                    var sameRoot = string.Equals(NormalizePath(answer.GetString("root")), NormalizePath(IsAcp ? _workingDirectory : _sessionFolderRoot), StringComparison.OrdinalIgnoreCase);
                    path = sameRoot ? _sessionFile : null; id = sameRoot ? _info.SessionId : null; name = sameRoot ? _info.SessionName : null;
                }
                if (!string.IsNullOrEmpty(id))
                {
                    var current = new JObject { ["sessionId"] = id };
                    if (!string.IsNullOrEmpty(name)) current["name"] = name;
                    answer["current"] = current;
                }
                await _sessionReferences.Enqueue(() => Task.CompletedTask).ConfigureAwait(false);
                if (store != null)
                {
                    var listing = await Task.Run(() => store.List(path, id, name), _disposeCts.Token).ConfigureAwait(false);
                    answer["root"] = listing["root"];
                    var listedRoot = (string?)listing["root"] ?? "";
                    var partners = _tabs.All(listedRoot);
                    // The sort is stable: omp's rows keep the store's order.
                    var entries = (listing["entries"] as JArray ?? new JArray()).OfType<JObject>().Concat(_tabs.ListAcpSessions(listedRoot, IsAcp ? id : null))
                        .OrderByDescending(entry => RecentSessionStore.TimestampUtc(entry["modifiedUtc"]) ?? DateTime.MinValue).ToList();
                    ConversationPartnerPayload? initial = null;
                    foreach (var entry in entries)
                    {
                        // A session started in the CLI itself belongs to no agent.
                        var partner = (string?)entry["sessionId"] is string sessionId && partners.TryGetValue(sessionId, out var chosen)
                            ? chosen : IsAcpId((string?)entry["sessionId"]) ? null : initial ??= (RelayHost as PompConversationHost)?.InitialPartner(listedRoot);
                        entry["partner"] = partner == null || partner.Kind == "main" ? JValue.CreateNull() : Pomp.Json.PompJson.ToJObject(partner);
                    }
                    if (previewId != null && answer["error"] == null)
                        answer["preview"] = await Task.Run(() => store.Preview(previewId, path), _disposeCts.Token).ConfigureAwait(false);
                    // No count limit: every conversation while the message fits the UI hub; past it the oldest are counted, never dropped silently.
                    var hidden = StateBudget.Fit(entries, StateBudget.Bytes(new UiMessage(UiMessageTypes.SessionHistoryState, answer)) + 2048);
                    answer["entries"] = new JArray(entries);
                    if (hidden > 0) answer["hidden"] = hidden;
                }
            }
            catch (Exception ex) { answer["error"] = (answer.GetString("error") is string error ? error + " " : "") + ex.Message; }
            _ui.Post(UiMessageTypes.SessionHistoryState, answer, UiDelivery.State);
        }
    }
}
