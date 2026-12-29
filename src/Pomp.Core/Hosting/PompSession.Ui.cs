using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Internal;
using Pomp.Protocol;
using Pomp.Ui;
using Pomp.Features;
using Newtonsoft.Json.Linq;

namespace Pomp.Hosting
{
    // UI → host: chat commands (docs/ui-protocol.md "UI → Host").
    public sealed partial class PompSession
    {
        /// <summary>Largest serialized prompt command sent to omp: its RPC transport asks clients to keep one inbound command within 1 MiB.</summary>
        internal const int MaxPromptFrameBytes = 1024 * 1024 - 2048;

        private long _promptCounter;
        private long _chatStopGeneration;
        private CancellationTokenSource? _sendingPrompt;

        /// <summary>Called on the channel's thread: returns immediately; order-sensitive commands run one after the other on a queue.</summary>
        private void OnUiCommand(object? sender, UiMessage message)
        {
            switch (message.Type)
            {
                case UiMessageTypes.ComposerPredict:
                    _ = PredictComposerAsync(message.Payload ?? new JObject());
                    break;
                case UiMessageTypes.SetupCommand:
                    var setup = message.Payload ?? new JObject();
                    var setupAction = setup.GetString("action");
                    var antigravity = setup.GetString("provider") == AcpCatalog.Provider;
                    bool serialize, switching;
                    // Serialize a change of chat recipient with admission, not with login or catalog discovery.
                    lock (_stateLock)
                    {
                        serialize = setupAction is "setModel" or "setThinking" && (IsAcp || AcpSelected || _pendingModelSwitches > 0 || antigravity);
                        switching = serialize && setupAction == "setModel";
                        if (switching) { _pendingModelSwitches++; _pendingModelAntigravity = antigravity; }
                    }
                    if (serialize)
                    {
                        _commands.Enqueue(async () =>
                        {
                            var decremented = false;
                            void EndSwitch()
                            {
                                if (!switching) return;
                                lock (_stateLock)
                                {
                                    if (decremented) return;
                                    decremented = true;
                                    _pendingModelSwitches--;
                                }
                            }
                            try
                            {
                                bool busy;
                                string? lostAcp = null;
                                if (switching) busy = ModelSwitchBusy();
                                else lock (_stateLock)
                                {
                                    busy = ModeBusyLocked();
                                    if ((IsAcp || AcpSelected) && _acpClient == null) lostAcp = AcpSignedOut;
                                }
                                // Release _pendingModelSwitches before SetupState reaches the page so immediate follow-ups see the settled state.
                                if (lostAcp != null) { EndSwitch(); _providerSetup.Publish(setup.GetString("requestId"), lostAcp); }
                                else if (!busy) await _providerSetup.HandleAsync(setup, EndSwitch).ConfigureAwait(false);
                                else { EndSwitch(); _providerSetup.Publish(setup.GetString("requestId"), ModeBusyMessage); }
                            }
                            finally { EndSwitch(); }
                        });
                    }
                    else if (setupAction == "setModel" && _goalRunner.IsExecuting)
                        _providerSetup.Publish(setup.GetString("requestId"), ModeBusyMessage);
                    else _providerSetup.HandleAsync(setup).Forget(_logger, "engine setup");
                    break;
                case GoalCommandMessage:
                    // On the chat command queue: the idle check and the send cannot interleave with another message.
                    var goal = message.Payload ?? new JObject();
                    lock (_stateLock)
                    {
                        var goalGeneration = _chatStopGeneration;
                        var goalRecipient = RecipientLocked();
                        _commands.Enqueue(() => HandleGoalAsync(goal, goalGeneration, goalRecipient));
                    }
                    break;
                case CodeSearchTool.CommandMessage:
                    _codeSearch?.HandleAsync(message.Payload ?? new JObject(), _disposeCts.Token).Forget(_logger, "code index");
                    break;
                case UiMessageTypes.AdvisorsCommand:
                    _advisors.HandleAsync(message.Payload ?? new JObject(), _disposeCts.Token).Forget(_logger, "advisor control");
                    break;
                case UiMessageTypes.ProblemsCommand:
                    _problems.HandleAsync(message.Payload ?? new JObject(), _disposeCts.Token).Forget(_logger, "problems");
                    break;
                case InteractiveTerminal.CommandMessage:
                    _interactiveTerminal.HandleAsync(message.Payload ?? new JObject(), _disposeCts.Token).Forget(_logger, "interactive terminal");
                    break;
                case TerminalJobs.CommandMessage:
                    _terminalJobs.Handle(message.Payload ?? new JObject());
                    break;
                case "workspace/countDraftTokens":
                    CountDraftTokensAsync(message.Payload ?? new JObject()).Forget(_logger, "draft token count");
                    break;
                case IsolationResults.CommandMessage:
                    _isolationResults?.HandleAsync(message.Payload ?? new JObject()).Forget(_logger, "isolation results");
                    break;
                case UiMessageTypes.ChatSend:
                    var send = ReadChatInput(message);
                    if (send == null) break;
                    // A message for another agent or team runs in that partner's tab: this conversation's goal run goes on.
                    if (RelayTarget(send) == null)
                    {
                        _goalRunner?.Stop(PompLanguage.Pick("채팅을 직접 입력해서 목표 실행을 중지했어요.", "Goal execution stopped by manual chat input."));
                        TakeOverAutomationRun();
                    }
                    QueueChatInput(send, steer: false, selectedSession: message.Payload.GetString("sessionId"));

                    break;
                case UiMessageTypes.ChatSteer:
                    var steer = ReadChatInput(message);
                    if (steer != null) { TakeOverAutomationRun(); QueueChatInput(steer, steer: true, selectedSession: message.Payload.GetString("sessionId")); }

                    break;
                case UiMessageTypes.BtwAsk:
                    // Beside the chat queue: a side question never waits for (or holds up) the conversation's own commands.
                    HandleBtwAskAsync(message.Payload ?? new JObject()).Forget(_logger, "side question");
                    break;
                case UiMessageTypes.BtwCancel:
                    HandleBtwCancelAsync(message.Payload ?? new JObject()).Forget(_logger, "side question cancel");
                    break;
                case UiMessageTypes.ChatStop:
                    QueueChatStop(selectedSession: message.Payload.GetString("sessionId"));
                    break;
                case UiMessageTypes.ChatMessageAction:
                    QueueMessageAction(message.Payload ?? new JObject());
                    break;
                case UiMessageTypes.ChatLoadOlder:
                    // Reads only from the cached restored history slice: stays responsive even while a live turn runs.
                    var olderArgs = message.Payload ?? new JObject();
                    Task.Run(() => HandleLoadOlderHistory(olderArgs)).Forget(_logger, "load older chat history");
                    break;
                case UiMessageTypes.AgentPlanAction:
                    RunPlanCommandAsync(message, reply => _ui.Post(reply.Type, reply.Payload, UiDelivery.State)).Forget(_logger, "plan action");
                    break;
                case UiMessageTypes.ChatQueue:
                    Recipient queueRecipient;
                    lock (_stateLock) queueRecipient = RecipientLocked();
                    _commands.Enqueue(() => HandleQueueAsync(message.Payload ?? new JObject(), queueRecipient));
                    break;
                case UiMessageTypes.AgentPlan:
                    // On the chat queue: no prompt can be admitted between the idle check and the engine edit.
                    _commands.Enqueue(() => HandleAgentPlanAsync(message.Payload ?? new JObject()));
                    break;
                case UiMessageTypes.AgentPlanPage:
                    // From the cached plan (no engine round trip): not held behind a running reply, and off the page's thread.
                    Task.Run(() => HandleAgentPlanPage(message.Payload ?? new JObject())).Forget(_logger, "plan page");
                    break;
                case UiMessageTypes.AgentPlanEdit:
                    // On the chat queue like the whole-plan edit: no prompt can be admitted between the idle check and the engine edit.
                    _commands.Enqueue(() => HandleAgentPlanEditAsync(message.Payload ?? new JObject()));
                    break;
                case UiMessageTypes.ToolsCommand:
                    QueueResourceCommand(message, UiMessageTypes.ToolsReply, HandleToolsAsync);
                    break;
                case UiMessageTypes.SkillsCommand:
                    QueueResourceCommand(message, UiMessageTypes.SkillsReply, HandleSkillsAsync);
                    break;
                case UiMessageTypes.McpCommand:
                    QueueResourceCommand(message, UiMessageTypes.McpReply, HandleMcpAsync);
                    break;
                case UiMessageTypes.CatalogCommand:
                    QueueResourceCommand(message, UiMessageTypes.CatalogReply, HandleCatalogAsync);
                    break;
                case UiMessageTypes.RulesCommand:
                    _commands.Enqueue(() => HandleRulesAsync(message.Payload ?? new JObject()));
                    break;
                case UiMessageTypes.HooksCommand:
                    QueueResourceCommand(message, UiMessageTypes.HooksReply, HandleHooksAsync);
                    break;
                case UiMessageTypes.PreviewOpen:
                    // Reads one local file and opens a VS tab: no model request, so not held behind a running reply.
                    var preview = message.Payload ?? new JObject();
                    Task.Run(() => HandlePreviewOpenAsync(preview)).Forget(_logger, "preview");
                    break;
                case UiMessageTypes.KnowledgeCommand:
                    // Storage and opt-in job controls must not wait behind the current reply.
                    var knowledge = message.Payload ?? new JObject();
                    Task.Run(() => HandleKnowledgeAsync(knowledge)).Forget(_logger, "knowledge");
                    break;
                case UiMessageTypes.AgentHooksCommand:
                    var hooks = message.Payload ?? new JObject();
                    Task.Run(() => HandleAgentHooksAsync(hooks)).Forget(_logger, "event rules");
                    break;
                case UiMessageTypes.AgentsHistory:
                    Recipient rerunRecipient;
                    lock (_stateLock) rerunRecipient = RecipientLocked();
                    _commands.Enqueue(() => HandleRunHistoryAsync(message.Payload ?? new JObject(), rerunRecipient));
                    break;
                case UiMessageTypes.AgentsCommand:
                    HandleAgentsCommandAsync(message.Payload ?? new JObject()).Forget(_logger, "agents");
                    break;
                case UiMessageTypes.ComputerSet:
                    // Through the command queue: the toggle is an omp prompt (/computer on|off) and must not interleave with a chat send.
                    var computer = message.Payload ?? new JObject();
                    lock (_stateLock) _commands.Enqueue(() => HandleComputerSetAsync(computer));
                    break;
                case UiMessageTypes.DictationSet:
                    // Not through the command queue: voice input types into the draft while a reply runs or a chat send waits.
                    HandleDictationSetAsync(message.Payload ?? new JObject()).Forget(_logger, "voice input");
                    break;
                case ProjectHookController.CommandMessage:
                    _projectHooks?.Handle(message.Payload ?? new JObject());
                    break;
                case BackgroundAgents.CommandMessage:
                    _backgroundAgents.HandleAsync(message.Payload ?? new JObject()).Forget(_logger, "background control");
                    break;
                case "feedback/command":
                    Recipient feedbackRecipient;
                    lock (_stateLock) feedbackRecipient = RecipientLocked();
                    _commands.Enqueue(() => HandleFeedbackAsync(message.Payload ?? new JObject(), feedbackRecipient));
                    break;
                case "feedback/image":
                    HandleFeedbackImageAsync(message.Payload ?? new JObject()).Forget(_logger, "feedback image");
                    break;
                case UiMessageTypes.ChatQuestions:
                    // Apply independently of pending dialogs. Also put a barrier on chat input so even an immediate send
                    // from a client that didn't wait for questionsResult cannot overtake the atomic preference write.
                    var questions = message.Payload ?? new JObject();
                    var questionChange = Task.Run(() => HandleChatQuestions(questions));
                    _commands.Enqueue(() => questionChange);
                    break;
                case UiMessageTypes.PermissionMode:
                    // Independent of the turn queue: a pending approval stays pending, and future calls read the new setting.
                    HandlePermissionModeAsync(message.Payload ?? new JObject()).Forget(_logger, "permission mode");
                    break;
                case UiMessageTypes.WorkspaceTrust:
                    // Not queued behind chat commands: it is what lets omp start at all.
                    HandleWorkspaceTrustAsync(message.Payload ?? new JObject()).Forget(_logger, "workspace trust");
                    break;
                case "session/recover":
                    _commands.Enqueue(IsAcp ? () => RestartAsync(_disposeCts.Token) : RecoverSessionAsync);
                    break;
                case UiMessageTypes.SessionHistory:
                    if ((string?)message.Payload?["action"] == "delete") _goalRunner?.Stop(PompLanguage.Pick("대화 삭제를 요청해서 목표 실행을 중지했어요.", "Goal execution stopped for conversation deletion."));
                    if ((string?)message.Payload?["action"] == "switch") _goalRunner?.Stop(PompLanguage.Pick("대화 전환을 요청해서 목표 실행을 중지했어요.", "Goal execution stopped for conversation switching."));
                    _commands.Enqueue(() => HandleRecentSessionsAsync(message.Payload ?? new JObject()));
                    break;
                case UiMessageTypes.SessionMode:
                    QueueModeChange(message.PayloadAs<SessionModePayload>() ?? new SessionModePayload());
                    break;
                case UiMessageTypes.SessionFast:
                    var fast = message.PayloadAs<SessionFastPayload>();
                    if (fast != null)
                    {
                        HandleFastModeAsync(fast).Forget(_logger, "fast mode");
                    }

                    break;
                case UiMessageTypes.SessionNew:
                    _goalRunner?.Stop(PompLanguage.Pick("새 대화를 요청해서 목표 실행을 중지했어요.", "Goal execution stopped for a new conversation."));
                    var requestId = message.PayloadAs<SessionNewPayload>()?.RequestId;
                    _commands.Enqueue(() => HandleNewInTabAsync(requestId));
                    break;
                case UiMessageTypes.BridgeRestart:
                    _goalRunner?.Stop(PompLanguage.Pick("다시 시작을 요청해서 목표 실행을 중지했어요.", "Goal execution stopped for restart."));
                    // Re-offer any deferred startup updates when the user restarts POMP.
                    _options.KnowledgeUpdates.ClearDeferred();
                    // Not queued behind chat commands: a restart can take a while (graceful stop, handshake, retries).
                    RestartAsync(_disposeCts.Token).Forget(_logger, "restart");
                    break;
                case UiMessageTypes.LogOpen:
                    Invoke(_environment.ShowLog, "show the log");
                    break;
                case UiMessageTypes.SettingsOpen:
                    Invoke(_environment.ShowSettings, "show the settings");
                    break;
                case UiMessageTypes.WorkspaceFindFiles:
                    // Not queued behind chat commands: the @-mention list must stay responsive while a prompt is sent.
                    var find = message.PayloadAs<WorkspaceFindFilesPayload>();
                    if (find != null)
                    {
                        FindWorkspaceFilesAsync(find).Forget(_logger, "workspace file search");
                    }

                    break;
                case UiMessageTypes.WorkspaceCountBasketTokens:
                    HandleCountBasketTokensAsync(message.Payload ?? new JObject()).Forget(_logger, "basket tokens");
                    break;
                case UiMessageTypes.WorkspacePickFiles:
                    var pick = message.PayloadAs<WorkspacePickFilesPayload>();
                    if (pick != null)
                    {
                        PickWorkspaceFilesAsync(pick).Forget(_logger, "file picker");
                    }

                    break;
                default:
                    _logger.Debug("Ignoring the UI message '" + message.Type + "'.");
                    break;
            }
        }

        private ChatSendPayload? ReadChatInput(UiMessage message)
        {
            try
            {
                PromptDisplay.CheckRequestShape(message.Payload?["requestFiles"]);
                var send = message.PayloadAs<ChatSendPayload>();
                if (send?.Attachments?.Any(a => a == null || a.Kind != null || a.ProjectPath != null || a.Range != null) == true)
                    throw new InvalidOperationException();
                return send;
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or InvalidOperationException)
            {
                _ui.Post(UiMessageTypes.Error, new UiErrorInfo
                {
                    Code = "queue_rejected", ClientMessageId = message.Payload.GetString("clientMessageId"), Retryable = false,
                    Message = PompLanguage.Pick("메시지 또는 요청 범위 형식이 올바르지 않아요.", "The message or request scope has an invalid format."),
                }, UiDelivery.State);
                // A one-shot Persistent was selected for this message only.
                if (message.Payload?["restoreMode"] is { Type: not JTokenType.Null }) _commands.Enqueue(RestoreUnusedModeAsync);
                return null;
            }
        }

        // Another tab's conversation or a subagent answers it: this conversation's chat model has no say.
        private bool AnswersHere(ChatSendPayload send, InboundRelay? relay) =>
            string.IsNullOrWhiteSpace(send.AgentInstance) && (relay != null || RelayTarget(send) == null);

        /// <summary><paramref name="relay"/>: the message came from another conversation (<see cref="AcceptRelay"/>); its admission is reported to it.</summary>
        private void QueueChatInput(ChatSendPayload send, bool steer, InboundRelay? relay = null, string? selectedSession = null)
        {
            // Neither editor capture nor the serial command queue may change the recipient.
            Recipient recipient;
            lock (_stateLock) recipient = RecipientLocked();
            var capture = CaptureSendContextAsync(send, _disposeCts.Token);
            lock (_stateLock)
            {
                var session = selectedSession ?? _info.SessionId;
                var connection = _epochConnection;
                var epoch = _epoch.Token;
                var generation = _chatStopGeneration;
                var wasBusy = ChatRunBusyLocked() || _chatQueue.Count > 0;
                ++_admittingChat;
                _commands.Enqueue(async () =>
                {
                    var refused = true;
                    try
                    {
                        try { await capture.ConfigureAwait(false); }
                        catch (Exception ex)
                        {
                            RejectChatInput(send.ClientMessageId, ex.Message, relay);
                            return;
                        }
                        bool changed;
                        string? lost;
                        lock (_stateLock)
                        {
                            changed = session != _info.SessionId || !ReferenceEquals(connection, _epochConnection)
                                || ((IsAcp || connection != null) && epoch.IsCancellationRequested);
                            lost = LostRecipientLocked(recipient);
                        }
                        if (changed) { RejectChangedConversation(send.ClientMessageId, relay); return; }
                        if (lost != null && AnswersHere(send, relay)) { RejectChatInput(send.ClientMessageId, lost, relay); return; }
                        if (steer)
                        {
                            await HandleChatSteerAsync(send, generation, recipient).ConfigureAwait(false);
                            return;
                        }
                        refused = false;
                        if (send.RestoreMode != null && relay == null) await SendOneShotAsync(send, generation, session, wasBusy, recipient).ConfigureAwait(false);
                        else await HandleChatSendAsync(send, generation, recipient, expectedSession: session, forceQueue: wasBusy, relay: relay).ConfigureAwait(false);
                    }
                    finally
                    {
                        // A one-shot Persistent refused before SendOneShotAsync, which restores the earlier mode itself.
                        try { if (refused && send.RestoreMode != null && relay == null) await RestoreUnusedModeAsync().ConfigureAwait(false); }
                        finally
                        {
                            lock (_stateLock) --_admittingChat;
                            if (relay != null) SettleRelayAdmission(relay);
                        }
                    }
                });
            }
        }

        private void RejectChangedConversation(string? clientMessageId, InboundRelay? relay, string? queuedItemId = null) =>
            RejectChatInput(clientMessageId, PompLanguage.Pick("대화 또는 연결이 바뀌어 메시지를 보내지 않았어요.", "The conversation or connection changed; the message was not sent."), relay, queuedItemId);

        // Before admission exactly one place owns the input: the existing queue, the sending tab or this page.
        private void RejectChatInput(string? clientMessageId, string message, InboundRelay? relay, string? queuedItemId = null)
        {
            if (queuedItemId != null) PauseChatQueue(message);
            else if (relay != null) relay.Refusal = message;
            else _ui.Post(UiMessageTypes.Error, new UiErrorInfo { Code = "queue_rejected", ClientMessageId = clientMessageId, Message = message, Retryable = false }, UiDelivery.State);
        }

        /// <summary>workspace/findFiles → workspace/files (the @-mention list).</summary>
        private CancellationTokenSource? _mentionSearch;
        private async Task FindWorkspaceFilesAsync(WorkspaceFindFilesPayload request)
        {
            using var search = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            var previous = Interlocked.Exchange(ref _mentionSearch, search); Cancel(previous);
            WorkspaceFilesPayload answer;
            try
            {
                var query = (request.Query ?? string.Empty).Trim();
                var symbolQuery = query.StartsWith("#", StringComparison.Ordinal);
                string? owner = null;
                if (symbolQuery) lock (_stateLock) owner = _info.SessionId;
                var root = await TryGetWorkspaceRootAsync().ConfigureAwait(false);
                if (symbolQuery)
                {
                    var limit = Math.Max(1, Math.Min(20, request.Limit ?? 20));
                    if (query.Length < 2) answer = new WorkspaceFilesPayload { Error = PompLanguage.Pick("검색어가 비어 있어요.", "The query is empty.") };
                    else
                    {
                        search.Token.ThrowIfCancellationRequested();
                        lock (_stateLock) if (_sessionSwitchUncertain || owner != _info.SessionId) return;
                        if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException(StaleRange);
                        var term = query.Substring(1);
                        RequireSymbolSearch(root!, term, limit);
                        Task<Pomp.Tools.HostToolResult> SearchCode()
                        {
                            search.Token.ThrowIfCancellationRequested();
                            lock (_stateLock) if (_sessionSwitchUncertain || owner != _info.SessionId) throw new OperationCanceledException();
                            if (WorkspaceSwitchBlock() != null || !WorkPathComparer.Equals(root, ConversationRoot))
                                throw new InvalidOperationException(StaleRange);
                            if (!_registry.TryGet("search_codebase", out var codeSearch))
                                return Task.FromResult(Pomp.Tools.HostToolResult.Error(PompLanguage.Pick("실시간 코드 검색을 사용할 수 없어요.", "Live code search is unavailable.")));
                            var args = new JObject { ["query"] = term, ["limit"] = limit };
                            return codeSearch.ExecuteAsync(new Pomp.Tools.HostToolInvocation("mention-" + request.RequestId, "mention", "search_codebase", args), search.Token);
                        }
                        answer = await WorkspaceSymbolSearch.FindAsync(term.Length <= 2000 ? _adapters as IWorkspaceSymbolSearch : null,
                            root!, term, limit, SearchCode, search.Token).ConfigureAwait(false);
                        lock (_stateLock) if (_sessionSwitchUncertain || owner != _info.SessionId) return;
                        if (WorkspaceSwitchBlock() != null) throw new OperationCanceledException();
                    }
                }
                else if (query.StartsWith("folder:", StringComparison.OrdinalIgnoreCase)) answer = await WorkspaceReferenceSearch.FindAsync(root, query.Substring(7), "folder", request.Limit ?? WorkspaceFileSearch.DefaultLimit, search.Token).ConfigureAwait(false);
                else if (query.StartsWith("doc:", StringComparison.OrdinalIgnoreCase)) answer = await WorkspaceReferenceSearch.FindAsync(root, query.Substring(4), "document", request.Limit ?? WorkspaceFileSearch.DefaultLimit, search.Token).ConfigureAwait(false);
                else answer = await WorkspaceFileSearch.FindAsync(_adapters, root, query, request.Limit ?? WorkspaceFileSearch.DefaultLimit, _logger, search.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (search.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { answer = new WorkspaceFilesPayload { Error = StaleRange }; }
            catch (TimeoutException ex) { answer = new WorkspaceFilesPayload { Error = ex.Message }; }
            catch (Exception ex)
            {
                _logger.Warn("The workspace search failed: " + ex.Message);
                answer = new WorkspaceFilesPayload { Error = PompLanguage.Pick("작업 영역 검색이 실패했어요: ", "The workspace search failed: ") + ex.Message };
            }
            finally { Interlocked.CompareExchange(ref _mentionSearch, null, search); }
            if (search.IsCancellationRequested) return;
            answer.RequestId = request.RequestId ?? string.Empty;
            _ui.Post(UiMessageTypes.WorkspaceFiles, answer, UiDelivery.State);
        }

        /// <summary>workspace/pickFiles → a native multi-select file dialog → workspace/files.</summary>
        private async Task PickWorkspaceFilesAsync(WorkspacePickFilesPayload request)
        {
            var answer = new WorkspaceFilesPayload { RequestId = request.RequestId ?? string.Empty };
            try
            {
                if (!(_environment is IPompFilePicker picker))
                {
                    answer.Error = PompLanguage.Pick("파일을 첨부할 수 없어요.", "Attaching files is not available.");
                }
                else
                {
                    var root = await TryGetWorkspaceRootAsync().ConfigureAwait(false);
                    var files = await picker.PickFilesAsync(root, PompLanguage.Pick("POMP 메시지에 첨부할 파일", "Attach files to the POMP message"), null, true, _disposeCts.Token).ConfigureAwait(false) ?? Array.Empty<string>();
                    answer.Files = files
                        .Where(path => !string.IsNullOrWhiteSpace(path))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Select(path => new WorkspaceFileEntry { FullPath = path, Path = root == null ? path : WorkspaceFileSearch.Relative(root, path) })
                        .ToList();
                }
            }
            catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.Warn("The file dialog failed: " + ex.Message);
                answer.Error = PompLanguage.Pick("파일 선택 대화 상자에서 오류가 발생했어요: ", "The file dialog failed: ") + ex.Message;
            }

            _ui.Post(UiMessageTypes.WorkspaceFiles, answer, UiDelivery.State);
        }

        private async Task<string?> TryGetWorkspaceRootAsync()
        {
            try
            {
                return await _environment.GetWorkspaceRootAsync(_disposeCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _logger.Debug("No workspace root for the file search: " + ex.Message);
                return null;
            }
        }

        private void Invoke(Action action, string what)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _logger.Error("Could not " + what, ex);
            }
        }

        /// <summary>
        /// chat/send: (editor context + attachments +) text → <c>prompt</c>; the turn ends with <c>prompt_result</c>. A send that skips the
        /// queue (<paramref name="bypassQueue"/>) is refused while the run is busy; only the queue's own item waits in the queue instead.
        /// A message for another agent or team is not this conversation's: it goes to that partner's tab (<see cref="RelayOut"/>) before
        /// any queue or turn of this one.
        /// <paramref name="relay"/>: the message came from another conversation and its queue item and turn carry that.
        /// </summary>
        /// <param name="sendNow">The queue's "send now": it goes although the queue is paused.</param>
        private async Task<bool> HandleChatSendAsync(ChatSendPayload send, long generation, Recipient recipient, CancellationToken requestToken = default, string? expectedSession = null, bool bypassQueue = false, ConversationPartnerPayload? capturedPartner = null, string? queuedItemId = null, bool forceQueue = false, string? engineText = null, InboundRelay? relay = null, StoredPrompt? replay = null, bool acceptQueued = false, bool sendNow = false)
        {
            if (requestToken.IsCancellationRequested) return false;
            if (HasWorkInput(send))
            {
                try
                {
                    string? owner;
                    lock (_stateLock) owner = _info.SessionId;
                    if (expectedSession != null && expectedSession != owner) throw StaleBubble();
                    await ValidateScopedSendAsync(send, requestToken, capture: replay == null && queuedItemId == null && relay == null).ConfigureAwait(false);
                    if (replay != null) replay.Text = PromptDisplay.RefreshRequestFiles(replay.Text, send.RequestFiles);
                    lock (_stateLock)
                        if (owner != _info.SessionId || generation != _chatStopGeneration) throw StaleBubble();
                }
                catch (Exception ex)
                {
                    RejectChatInput(send.ClientMessageId, ex.Message, relay, queuedItemId);
                    return false;
                }
            }
            var accepted = false;
            var text = send.Text ?? string.Empty;
            var attachments = (send.Attachments ?? new List<ChatAttachment>())
                .Where(a => !string.IsNullOrWhiteSpace(a?.Path))
                .Select(a => a.Path)
                .ToList();
            if (replay == null && string.IsNullOrWhiteSpace(text) && attachments.Count == 0 && !(send.RequestFiles?.Count > 0))
            {
                return false;
            }

            bool conversationChanged;
            string? lost;
            lock (_stateLock)
            {
                expectedSession ??= _info.SessionId;
                conversationChanged = expectedSession != _info.SessionId || _oneShotRestore != send.RestoreMode;
                lost = LostRecipientLocked(recipient);
                // The choice it waited for has been applied: from here on it is an ordinary input for that model.
                recipient = recipient.Settled;
            }
            var restoreMode = send.RestoreMode;
            if (conversationChanged) { RejectChangedConversation(send.ClientMessageId, relay, queuedItemId); return false; }
            if (lost != null && AnswersHere(send, relay)) { RejectChatInput(send.ClientMessageId, lost, relay, queuedItemId); return false; }
            send = CopySend(send);
            if (relay == null && RelayTarget(send) is ConversationPartnerPayload foreign) return RelayOut(send, foreign, queuedItemId);
            if (!string.IsNullOrWhiteSpace(send.AgentInstance))
            {
                QueuedChat? direct = null;
                if (queuedItemId != null)
                {
                    lock (_stateLock)
                    {
                        var item = _chatQueue.FirstOrDefault(q => q.Id == queuedItemId);
                        if (item == null || (_queuePaused && !sendNow) || generation != _chatStopGeneration || _queueSession != _info.SessionId
                            || ChatRunBusyLocked() || _bridge.State != BridgeState.Running || _sessionSwitchUncertain) return false;
                        direct = item;
                        _chatQueue.Remove(item);
                    }
                    PublishChatQueue();
                }
                var delivered = await HandleDirectSubagentSendAsync(send, generation, requestToken, expectedSession, direct).ConfigureAwait(false);
                if (queuedItemId != null) ScheduleQueueDispatch();
                return delivered;
            }
            var partner = capturedPartner ?? DefaultPartner(send);
            QueuedChat? queued = null;
            try
            {
                lock (_stateLock)
                {
                    if (LostRecipientLocked(recipient) is string gone) throw new InvalidOperationException(gone);
                    if (!bypassQueue && (forceQueue || ChatRunBusyLocked() || _chatQueue.Count > 0 || generation != _chatStopGeneration)) queued = EnqueueChatLocked(send, partner, generation, recipient, relay: relay);
                }
            }
            catch (Exception ex)
            {
                RejectChatInput(send.ClientMessageId, ex.Message, relay, queuedItemId);
                return false;
            }
            if (queued != null)
            {
                PublishQueuedChat(send, queued); ScheduleQueueDispatch(); return acceptQueued;
            }
            Exception? partnerError = null;
            try { ResolvePartnerTarget(send, partner); }
            catch (Exception ex) { partnerError = ex; }

            // Bind before baseline discovery: a reconnect during that await must not retarget this input.
            CancellationToken epoch;
            Pomp.Bridge.OmpConnection? connection;
            lock (_stateLock)
            {
                epoch = _epoch.Token;
                connection = _epochConnection;
            }
            // Agents started by this prompt must come after the first job snapshot, before registering the turn.
            if (!IsAcp) await _backgroundAgents.EnsureBaselineAsync(TimeSpan.FromSeconds(3), requestToken).ConfigureAwait(false);
            if (requestToken.IsCancellationRequested) return false;
            lock (_stateLock)
                conversationChanged = expectedSession != _info.SessionId || !ReferenceEquals(connection, _epochConnection)
                    || ((IsAcp || connection != null) && epoch.IsCancellationRequested);
            if (conversationChanged) { RejectChangedConversation(send.ClientMessageId, relay, queuedItemId); return false; }
            using var sending = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, epoch, requestToken);
            bool stopped;
            bool busy;
            var promptId = "prompt-" + Interlocked.Increment(ref _promptCounter).ToString(CultureInfo.InvariantCulture);
            var targetKind = !string.IsNullOrWhiteSpace(send.Team) ? "team" : !string.IsNullOrWhiteSpace(send.Agent) ? "agent" : !string.IsNullOrWhiteSpace(send.AgentInstance) ? "dm" : "main";
            var targetId = (send.Team ?? send.Agent ?? send.AgentInstance ?? "").Trim();
            var turn = new TurnState(promptId, send.ClientMessageId)
            {
                Connection = connection, ReadOnly = send.ReadOnly,
                RestoreDraft = relay == null && queuedItemId == null && replay == null && engineText == null,
                Generation = generation,
                FeedbackTarget = new AgentRunTargetPayload { Kind = targetKind, Id = targetId, Title = targetKind == "main" ? "POMP" : targetId.Substring(0, Math.Min(40, targetId.Length)) },
            };
            try
            {
                lock (_stateLock)
                {
                    if (LostRecipientLocked(recipient) is string gone) throw new InvalidOperationException(gone);
                    if (queuedItemId != null)
                    {
                        var item = _chatQueue.FirstOrDefault(q => q.Id == queuedItemId);
                        if (item == null || (_queuePaused && !sendNow) || generation != _chatStopGeneration || _queueSession != _info.SessionId || ChatRunBusyLocked() || ChatBridgeState != BridgeState.Running || _sessionSwitchUncertain) return false;
                        turn.Reserved = item;
                        _chatQueue.Remove(item);
                    }
                    stopped = generation != _chatStopGeneration;
                    // One message at a time: omp keeps queued messages across an abort, so queuing inside omp would defeat Stop.
                    busy = ChatRunBusyLocked();
                    if (busy)
                    {
                        // A host send that skips the queue (a goal run's start or follow-up) is refused, never parked to run later.
                        if (restoreMode != null) throw new InvalidOperationException(ModeBusyMessage);
                        if (bypassQueue && queuedItemId == null) return false;
                        queued = EnqueueChatLocked(send, partner, generation, recipient, allowResume: !stopped, relay: relay);
                    }
                    else
                    {
                        if (!stopped) _lastChatStop = null;
                        turn.Elapsed.Restart();
                        _sendingPrompt = sending; _turns[promptId] = turn; _backgroundAgents.SetCurrentTurnPrompt(promptId);
                        _chatEngineSettled = false; _streamingRevision++;
                        if (relay != null) { turn.Relays.Add(relay); relay.State = RelayState.Running; BeginRelayRunLocked(relay); }
                    }
                }
            }
            catch (Exception ex)
            {
                RejectChatInput(send.ClientMessageId, ex.Message, relay, queuedItemId);
                return false;
            }
            if (queuedItemId != null) PublishChatQueue();
            if (busy)
            {
                PublishQueuedChat(send, queued!); ScheduleQueueDispatch(); return acceptQueued;
            }

            if (stopped)
            {
                sending.Cancel();
            }

            // Gather once, after admission and before announcing the turn, so the bubble names the exact editor snapshot sent.
            // This courtesy must not bypass the ordinary cancellation/epoch handling below or its start-before-end guarantee.
            var editorContext = send.CapturedEditorContext;
            if (editorContext == null && !stopped && !sending.IsCancellationRequested && send.IncludeEditorContext && !text.TrimStart().StartsWith("/", StringComparison.Ordinal))
            {
                try
                {
                    var contextTask = _contextBuilder.BuildAsync(sending.Token);
                    contextTask.Observe(); // An uncooperative IDE adapter may finish after Stop has released this wait.
                    editorContext = await contextTask.WithCancellation(sending.Token).ConfigureAwait(false);
                    if (sending.IsCancellationRequested) editorContext = null;
                }
                catch (OperationCanceledException) { /* The turn is still announced, then ended by the existing handling below. */ }
                catch (Exception ex) { _logger.Warn("Could not build the editor context: " + ex.Message); }
            }

            // Posted first (and before any event of this prompt can arrive), so the UI sees turnStarted → assistant... → turnEnd.
            // The user's input as typed rides along, so a replayed transcript (page reload) can show the user bubble again.
            var started = new ChatTurnStartedPayload
            {
                PromptId = promptId,
                ClientMessageId = send.ClientMessageId,
                Text = text,
                Attachments = attachments.Count == 0 ? null : attachments.Select(path => new ChatAttachment { Path = path }).ToList(),
                RequestFiles = PromptDisplay.CopyRequestFiles(send.RequestFiles),
                EditorContext = replay?.EditorContext ?? editorContext?.EditorContext,
                HasEditorContext = editorContext != null || PromptDisplay.HasEditorContext(replay?.Text),
                ReadOnly = send.ReadOnly,
                Team = string.IsNullOrWhiteSpace(send.Team) ? null : send.Team!.Trim(),
                Agent = string.IsNullOrWhiteSpace(send.Agent) ? null : send.Agent!.Trim(),
                AgentInstance = string.IsNullOrWhiteSpace(send.AgentInstance) ? null : send.AgentInstance!.Trim(),
                Main = string.IsNullOrWhiteSpace(send.Team) && string.IsNullOrWhiteSpace(send.Agent) && string.IsNullOrWhiteSpace(send.AgentInstance) ? true : null,
            };
            _ui.Post(UiMessageTypes.ChatTurnStarted, started);
            PostRunningMessageTarget(expectedSession, "user", promptId, promptId);

            ChatTurnEndPayload? endedEarly;
            lock (_stateLock)
            {
                turn.StartPosted = true;
                endedEarly = turn.PendingEnd;
            }

            if (endedEarly != null)
            {
                // The turn already ended (omp exited) between its registration and its announcement: report that, send nothing.
                _ui.Post(UiMessageTypes.ChatTurnEnd, endedEarly);
                if (endedEarly.Error?.Code == "queue_rejected") PublishChatQueue();
                lock (_stateLock)
                {
                    _sendingPrompt = null;
                }

                return false;
            }
            if (relay != null) PublishInboundRelays();

            string? body = null;
            var acpBegun = false;
            try
            {
                if (partnerError != null) throw partnerError;
                if (_sessionSwitchUncertain) throw new InvalidOperationException(PompLanguage.Pick("세션 전환 후 활성 대화를 확실히 알 수 없어요.", "The active conversation is uncertain after a session switch."));
                if (WorkspaceSwitchBlock() is string workspaceBlock) throw new InvalidOperationException(workspaceBlock);
                var state = ChatBridgeState;
                if (state != BridgeState.Running)
                {
                    throw new OmpBridgeException(PompLanguage.Pick("연결되어 있지 않아요(상태: {0}).", "Not connected (state: {0}).", state));
                }

                sending.Token.ThrowIfCancellationRequested();
                body = await ComposeRequestAsync(send, editorContext?.Text, attachments, engineText, replay, sending.Token).ConfigureAwait(false);
                // A queued turn may beat the idle notification that retries a deferred server edit.
                if (LocalServersSyncPending && !AcpSelected)
                {
                    bool local;
                    lock (_stateLock) local = _info.Model?.Provider?.StartsWith("local-", StringComparison.Ordinal) == true;
                    if (local) await _providerSetup.SyncLocalServersAsync().WithCancellation(sending.Token).ConfigureAwait(false);
                }
                var selectionText = replay == null && engineText == null && send.ExpectedCommand == null ? text : null;
                await PrepareTurnContextAsync(promptId, selectionText, attachments, started.EditorContext?.Path, started.RequestFiles, sending.Token).ConfigureAwait(false);
                sending.Token.ThrowIfCancellationRequested();
                bool useAcp;
                lock (_stateLock)
                {
                    // Sign-out can clear the selection while the editor or knowledge lookup is still pending.
                    // Never let that change the recipient to the native model.
                    if (LostRecipientLocked(recipient) is string gone) throw new InvalidOperationException(gone);
                    useAcp = AcpAnswers(send, replay);
                }
                if (useAcp)
                {
                    turn.Acp = true;
                    // A fast follow-up can reach the command queue before the previous turn's idle flush.
                    if (connection != null) await FlushRelayRecordsAsync(connection, sending.Token).ConfigureAwait(false);
                    sending.Token.ThrowIfCancellationRequested();
                    BeginRun(turn, send, relay);
                    turn.SubmittedText = body;
                    acpBegun = true;
                    BeginAcpExchange(turn, body, started.Timestamp, expectedSession);
                    try { await StartAcpPromptAsync(turn, body, epoch, sending.Token).ConfigureAwait(false); }
                    catch (Exception ex)
                    {
                        // Refused in the same moment, it goes back to the composer: kept as stopped too, it would be there twice.
                        bool userStopped;
                        lock (_stateLock) userStopped = UserStoppedLocked(turn);
                        EndUnstartedAcpExchange(turn, stopped: ex is OperationCanceledException && (userStopped ||
                            sending.IsCancellationRequested && !epoch.IsCancellationRequested && !_disposeCts.IsCancellationRequested));
                        throw;
                    }
                    turn.Reserved = null;
                    return true;
                }
                CheckNativePartner();
                // Team dispatch and new agent assignments go through their extension commands.
                // Existing subagents were already sent directly by steer_subagent above.
                var message = ApplyTarget(turn, send, ref body, replay != null);
                sending.Token.ThrowIfCancellationRequested();
                if (turn.HostTeam is { } teamRequest)
                {
                    if (connection?.SupportsHostTool(HostControlTools.RunTeam) == false) throw new InvalidOperationException(MissingComponent());
                    await RequireEngineCommandsAsync(connection, sending.Token,
                        teamRequest.Team is { Isolation: true, Mode: "pipeline" } ? PipelineTeamCommand : TeamCommand).ConfigureAwait(false);
                }
                // An agent conversation answers as the agent only with the engine extension that gives it the role (extensions/partner.ts).
                if (partner?.Kind == "agent") await RequireEngineCommandsAsync(connection, sending.Token, "pomp-partner").ConfigureAwait(false);

                // omp reads each command as one line and asks clients to stay within its physical frame limit (1 MiB).
                var probe = OmpCommands.Prompt(message, null);
                probe["id"] = promptId;
                if (replay?.Images != null) probe["images"] = replay.Images;
                var size = Pomp.Transport.NdjsonWriter.Encode(probe).Length;
                if (size > MaxPromptFrameBytes)
                {
                    throw new InvalidOperationException(PompLanguage.Pick("메시지가 너무 커요.", "The message is too large."));
                }

                lock (_stateLock)
                {
                    if (expectedSession != null && _info.SessionId != expectedSession) throw new InvalidOperationException(PompLanguage.Pick("보내기 전에 대화가 바뀌었어요.", "Conversation changed before dispatch."));
                    if (restoreMode != null && (_oneShotRestore != restoreMode || _info.Mode?.HasPersistent != true)) throw new InvalidOperationException(ModeChangedMessage);
                    if (PersistentEndedLocked())
                        throw new InvalidOperationException(PompLanguage.Pick("Persistent를 껐다가 다시 켜세요.", "Turn Persistent off and then back on."));
                }
                // What this conversation sent to other tabs meanwhile is kept in the engine's conversation before the next message.
                if (connection != null) await FlushRelayRecordsAsync(connection, sending.Token).ConfigureAwait(false);
                await RequireEngineCommandsAsync(connection, sending.Token, "pomp-permissions").ConfigureAwait(false);
                if (WorkspaceSwitchBlock() is string block) throw new InvalidOperationException(block);
                lock (_stateLock)
                    if (LocalServersSyncPending && _info.Model?.Provider?.StartsWith("local-", StringComparison.Ordinal) == true)
                        throw new InvalidOperationException(PompLanguage.Pick("로컬 서버 변경 사항이 적용되지 않았어요. 계정에서 새로고침해 주세요.",
                            "Local server changes have not been applied. Refresh in Accounts."));
                BeginRun(turn, send, relay);
                await BeginHostRunAsync(turn, connection!, sending.Token).ConfigureAwait(false);
                var nativeMcp = TrackMcpCommand(message);
                ResponseFrame response;
                try
                {
                    // Only the prompt itself can run the user's request. Preflight RPCs cannot.
                    lock (_stateLock)
                    {
                        sending.Token.ThrowIfCancellationRequested();
                        if (!_turns.ContainsKey(promptId)) return false;
                        turn.SubmittedText = body;
                        turn.Submitted = true;
                    }
                    response = await connection!.SendCommandAsync(probe, _options.PromptTimeout, sending.Token).ConfigureAwait(false);
                }
                finally { FinishMcpCommand(nativeMcp); }
                if (!response.Success)
                {
                    EndTurn(promptId, "error", new UiErrorInfo { Code = response.Code ?? "prompt_rejected",
                        Message = response.Error ?? PompLanguage.Pick("메시지를 거부했어요.", "The message was rejected."), Retryable = false }, rejected: true);
                    return false;
                }

                turn.Reserved = null;
                sending.Token.ThrowIfCancellationRequested();
                accepted = true;
                // A prompt that finished locally (a slash command) never gets a prompt_result: the response is its completion.
                if (response.Data.GetBool("agentInvoked") == false)
                {
                    // A local command may admit background work without agent_start/prompt_result.
                    lock (_stateLock) { _chatEngineSettled = false; _streamingRevision++; }
                    EndTurn(promptId, "completed", null);
                    RequestInfoRefresh();
                    if (restoreMode != null) return false;
                }
            }
            catch (OperationCanceledException) when (epoch.IsCancellationRequested && !_disposeCts.IsCancellationRequested && !UserStopped(turn))
            {
                // omp ended (or was replaced) before it took the message. Usually the turn has been ended already.
                EndTurn(
                    promptId,
                    "error",
                    new UiErrorInfo { Code = "connection_lost", Message = PompLanguage.Pick("메시지를 보내기 전에 연결이 끊겼어요.", "The connection was lost before the message was sent."), Retryable = true });
            }
            catch (OperationCanceledException ex) when (!turn.Submitted && !sending.IsCancellationRequested)
            {
                // A preflight dependency cancelled its own work; the user did not stop the send.
                EndTurn(promptId, "error", new UiErrorInfo { Code = "send_failed", Message = ex.Message });
            }
            catch (OperationCanceledException)
            {
                if (!acpBegun && !turn.Submitted)
                    await BeginStoppedAcpExchangeAsync(turn, send, expectedSession, body, editorContext?.Text, attachments, engineText, replay, started.Timestamp).ConfigureAwait(false);
                bool scopedAbort; lock (_stateLock) scopedAbort = turn.ScopedAbort;
                // A scoped Stop released the acknowledgement wait. Keep its owner until the queued abort (or prompt_result)
                // so that it can stop this process without ever substituting the next active turn. One that was never sent has
                // nothing to abort: it ends here, so that a connection lost before the stop runs cannot leave it open.
                if (!scopedAbort || !turn.Submitted) EndStoppedTurn(turn);
            }
            catch (TimeoutException ex) when (turn.Submitted)
            {
                // The frame might have been written: a blind resend could run the message twice.
                _logger.Warn("omp did not acknowledge the message: " + ex.Message);
                EndTurn(
                    promptId,
                    "error",
                    new UiErrorInfo
                    {
                        Code = "timeout",
                        Message = PompLanguage.Pick("제한 시간 안에 메시지 수신이 확인되지 않았어요.", "The message was not acknowledged in time."),
                        Retryable = false,
                    });
            }
            catch (Exception ex)
            {
                _logger.Warn("Sending the message failed: " + ex.Message);
                EndTurn(promptId, "error", new UiErrorInfo { Code = "send_failed", Message = ex.Message, Retryable = true });
            }
            finally
            {
                lock (_stateLock)
                {
                    _sendingPrompt = null;
                }
            }
            return accepted;
        }

        /// <summary>What the recipient of a request gets. Refuses what may not be sent.</summary>
        /// <param name="engineText">The host's own commands (a goal run) say exactly what the engine gets; the bubble keeps what the user typed.</param>
        private async Task<string> ComposeRequestAsync(ChatSendPayload send, string? editorContext, IReadOnlyList<string> attachments, string? engineText, StoredPrompt? replay, CancellationToken token)
        {
            var text = send.Text ?? string.Empty;
            // Computer use is switched by the page (computer/set), never by a typed command the host would not see.
            RefuseComputerCommand(text);
            if (send.Team != null && engineText == null && replay == null) send.ExpectedCommand ??= CurrentSlashAction(text);
            var body = replay?.Text ?? engineText ?? await ComposeMessageAsync(editorContext, text, attachments, token, send.RequestFiles, expectedCommand: send.ExpectedCommand).ConfigureAwait(false);
            if (send.ReadOnly && replay == null) body = PromptDisplay.ReadOnlyRequest(body);
            token.ThrowIfCancellationRequested();
            ValidateChatTarget(send);
            return body;
        }

        /// <summary>Whether Antigravity answers a composed request, not omp.</summary>
        private bool AcpAnswers(ChatSendPayload send, StoredPrompt? replay)
        {
            // Queued under another model, perhaps: that one must not answer or act now.
            if (replay == null && AcpSelected && send.ExpectedCommand is string engineAction && NeedsEngineModel(engineAction)) throw UnavailableAction(engineAction);
            var useAcp = IsAcp || (AcpSelected && send.ExpectedCommand == null);
            if (replay != null && (useAcp != (replay.Acp != null) || (useAcp && !ReferenceEquals(replay.Acp, _acpClient)))) throw StaleBubble();
            return useAcp;
        }

        /// <summary>
        /// A request that was stopped while it was still being put together is in the chat already: its conversation keeps it like one that was
        /// stopped right before the CLI got it (<see cref="EndUnstartedAcpExchange"/>), so that it can be continued, reopened and told to the CLI.
        /// Not one that omp would have answered or that would have been refused, and never in another conversation.
        /// </summary>
        private async Task BeginStoppedAcpExchangeAsync(TurnState turn, ChatSendPayload send, string? session, string? body, string? editorContext,
            IReadOnlyList<string> attachments, string? engineText, StoredPrompt? replay, long? timestamp)
        {
            if (!IsAcp && !AcpSelected) return;
            try
            {
                body ??= await ComposeRequestAsync(send, editorContext, attachments, engineText, replay, CancellationToken.None).ConfigureAwait(false);
                if (!AcpAnswers(send, replay)) return;
                turn.Acp = true; // omp has nothing of it to settle.
                BeginAcpExchange(turn, body, timestamp, session);
            }
            catch (Exception ex) { _logger.Warn("The stopped request was not kept: " + ex.Message); }
        }

        /// <summary>The user stopped it, even if the stop has not run yet (it waits on the command queue behind the send).</summary>
        private bool UserStoppedLocked(TurnState turn) => turn.StopRequested || turn.ScopedAbort || turn.Generation != _chatStopGeneration;

        private bool UserStopped(TurnState turn) { lock (_stateLock) return UserStoppedLocked(turn); }

        private void EndStoppedTurn(TurnState turn)
        {
            EndUnstartedAcpExchange(turn, stopped: true);
            EndTurn(turn.PromptId, "aborted", null);
        }

        internal static bool HasExtensionCommand(ResponseFrame response, string name)
        {
            if (!response.Success || response.Data is not JObject data || data["commands"] is not JArray commands || commands.Count > 4096)
                return false;
            foreach (var item in commands)
                if (item is JObject command && command.GetString("name") == name && command.GetString("source") == "extension") return true;
            return false;
        }

        internal void RejectSetupCommand(string? requestId, string reason) => _providerSetup.Publish(requestId, reason);

        private static string MissingComponent() => PompLanguage.Pick("필요한 POMP 구성 요소가 로드되지 않았어요. 메시지는 보내지 않았어요.", "A required POMP component is not loaded. The message was not sent.");

        /// <summary>Check the live command list, not the installed manifest or an earlier connection's capabilities.</summary>
        private async Task<ResponseFrame> RequireEngineCommandsAsync(OmpConnection? connection, CancellationToken token, params string[] required)
        {
            token.ThrowIfCancellationRequested();
            if (connection == null) throw new OmpBridgeException(PompLanguage.Pick("이 요청을 시작했을 때 연결이 없었어요.", "There was no connection when this request started."));
            ResponseFrame response;
            try
            {
                // A late answer comes from an engine that is still starting or busy, not from one without the component.
                response = await connection.SendCommandAsync(new JObject { ["type"] = OmpCommandTypes.GetAvailableCommands }, _options.Bridge.DefaultCommandTimeout, token).ConfigureAwait(false);
            }
            catch (TimeoutException ex) { throw new InvalidOperationException(MissingComponent(), ex); }
            foreach (var name in required)
                if (!HasExtensionCommand(response, name)) throw new InvalidOperationException(MissingComponent());
            lock (_stateLock)
                if (!ReferenceEquals(connection, _epochConnection)) throw new OperationCanceledException(PompLanguage.Pick("확인하는 동안 연결이 바뀌었어요.", "The connection changed during the check."), token);
            return response;
        }

        /// <summary>
        /// The prompt text: the <c>&lt;vs_context&gt;</c> block (design: addAdditionalContext) and attached file paths before the user's
        /// words. A slash command stays at the start because omp parses it there; the attached paths follow its own text (<see cref="ComposeSlashCommand"/>).
        /// </summary>
        private Task<string> ComposeMessageAsync(string? editorContext, string text, IReadOnlyList<string> attachments, CancellationToken cancellationToken, IReadOnlyList<ChatAttachment>? requestFiles = null, bool childSession = false, string? expectedCommand = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (expectedCommand != null || text.TrimStart().StartsWith("/", StringComparison.Ordinal))
            {
                if (requestFiles?.Count > 0)
                    throw new InvalidOperationException(PompLanguage.Pick("대상을 지정한 요청은 슬래시 명령과 함께 사용할 수 없어요. 일반 요청으로 보내 주세요.", "Scoped requests cannot be combined with slash commands. Send a plain-language request instead."));
                if (IsAcp || (AcpSelected && expectedCommand == null))
                {
                    if (expectedCommand != null) throw new InvalidOperationException(AcpLocalOnly);
                    return Task.FromResult(attachments.Count == 0 ? text : text + "\n\n" + PromptDisplay.AttachmentsHeader(CanReadBuffer()) + "\n" + string.Join("\n", attachments.Select(path => "- " + path)));
                }
                return Task.FromResult(ComposeSlashCommand(text, attachments, expectedCommand));
            }

            var parts = new List<string>();
            if (requestFiles?.Count > 0)
            {
                // A child's tool set is not the parent's: give it the conditional buffer/disk instructions.
                parts.Add(PromptDisplay.ValidateRequestFiles(requestFiles, readBuffer: childSession || CanReadBuffer()));
            }
            else if (!string.IsNullOrEmpty(editorContext))
            {
                parts.Add(editorContext!);
            }

            if (attachments.Count > 0)
            {
                parts.Add(PromptDisplay.AttachmentsHeader(CanReadBuffer()) + "\n" + string.Join("\n", attachments.Select(path => "- " + path)));
            }

            if (text.Length > 0)
            {
                parts.Add(text);
            }

            return Task.FromResult(string.Join("\n\n", parts));
        }

        private Task? _lastChatStop;

        private Task QueueChatStop(Func<Task>? stop = null, Func<bool>? currentLocked = null, string? selectedSession = null)
        {
            CancellationTokenSource? sending;
            Task completion;
            lock (_stateLock)
            {
                if (currentLocked != null && !currentLocked()) throw StaleBubble();
                if (selectedSession != null)
                {
                    var connection = _epochConnection;
                    var token = _epoch.Token;
                    bool StillSelected() => _info.SessionId == selectedSession && !_sessionSwitchUncertain && ReferenceEquals(_epochConnection, connection) && !token.IsCancellationRequested;
                    if ((!IsAcp && connection == null) || !StillSelected()) return Task.CompletedTask;
                    stop = () => HandleChatStopAsync(connection, StillSelected, token);
                }
                _chatStopGeneration++;
                _queuePaused = true;
                var owner = _epochConnection;
                var writes = _writeHolds.BeginQueued(owner);
                foreach (var turn in _turns.Values)
                {
                    // Stop wins against workers and a pipeline capture now, rather than after the abort command reaches omp.
                    if (turn.HostTeam != null || turn.JobsStop != null)
                    {
                        turn.StopRequested = true;
                        RequestJobsStopLocked(turn);
                    }
                    else if (turn.Acp && turn.Team != null) turn.StopRequested = true;
                }
                sending = _sendingPrompt;
                // Release a preceding prompt response wait, but keep abort behind its already-written frame.
                completion = _commands.Enqueue(async () =>
                {
                    var held = await writes.ConfigureAwait(false);
                    try
                    {
                        if (stop != null) await stop().ConfigureAwait(false);
                        else await HandleChatStopAsync().ConfigureAwait(false);
                    }
                    finally { FinishWriteStop(owner, held); }
                });
                _lastChatStop = completion;
            }
            _goalRunner?.Stop(PompLanguage.Pick("사용자가 대화를 중지해서 목표 실행을 중지했어요.", "Goal execution stopped because the user stopped the conversation."));
            PauseChatQueue(PompLanguage.Pick("사용자가 대화를 중지했어요.", "Conversation stopped by the user."));
            Cancel(sending);
            return completion;
        }

        /// <summary>
        /// chat/stop → <c>abort</c>. The turn ends when omp reports <c>prompt_result</c> with status aborted; if omp is idle and
        /// still has not reported it after <see cref="PompSessionOptions.StopSettleDelay"/>, the turn is ended here so the chat
        /// never stays blocked.
        /// </summary>
        private async Task<bool> HandleChatStopAsync(OmpConnection? bound = null, Func<bool>? currentLocked = null, CancellationToken token = default)
        {
            if (bound == null) token = _disposeCts.Token;
            lock (_stateLock) if (currentLocked != null && !currentLocked()) throw StaleBubble();
            _projectHooks?.CancelCurrent();
            _terminalJobs.CancelAll();
            await _interactiveTerminal.StopAsync(token).ConfigureAwait(false);
            int open;
            lock (_stateLock)
            {
                if (currentLocked != null && !currentLocked()) throw StaleBubble();
                open = _turns.Count;
                foreach (var turn in _turns.Values)
                {
                    turn.StopRequested = true;
                    RequestJobsStopLocked(turn);
                }
            }
            _logger.Info("Stopping the reply: " + open + " open turn(s).");
            if (IsAcp || _acpRun != null) { CancelAcpPrompt(); return true; }

            // omp's approval prompts have no abort signal of their own: unblock whatever it still waits for.
            CancelPendingOmpRequests();
            return await AbortEngineAsync(bound, token).ConfigureAwait(false);
        }

        /// <summary><c>abort</c> on <paramref name="bound"/> (else the current engine); false, with a notice, when the engine did not stop.</summary>
        private async Task<bool> AbortEngineAsync(OmpConnection? bound, CancellationToken token)
        {
            try
            {
                // A steer omp still holds would start a new run after a plain abort: take it back with the rest of omp's queue.
                string[] steers;
                lock (_stateLock) steers = _steersSent.ToArray();
                var withdraw = steers.Length > 0;
                var command = withdraw ? OmpCommands.AbortAndRestoreQueue() : OmpCommands.Abort();
                var response = await (bound == null ? _bridge.SendCommandAsync(command, TimeSpan.FromSeconds(15), token)
                    : bound.SendCommandAsync(command, TimeSpan.FromSeconds(15), token)).ConfigureAwait(false);
                if (!response.Success)
                {
                    PostNotice("warning", PompLanguage.Pick("이번 응답을 중단하지 못했어요: ", "The response could not be stopped: ") + response.Error);
                    return false;
                }

                // A rejected or timed-out abort must retry the withdrawal. A terminal event may already have
                // cleared this batch; never consume IDs appended while the command was in flight.
                if (withdraw)
                {
                    lock (_stateLock)
                        if (_steersSent.Count >= steers.Length && _steersSent[0] == steers[0])
                            _steersSent.RemoveRange(0, steers.Length);
                }
                var withdrawn = Math.Min((response.Data?["steering"] as JArray)?.Count ?? 0, steers.Length);
                if (withdrawn > 0)
                {
                    // omp delivers steers in order, so the ones it still held are the newest.
                    _ui.Post(UiMessageTypes.ChatSteerWithdrawn, new ChatSteerWithdrawnPayload { SteerIds = steers.Skip(steers.Length - withdrawn).ToList() });
                    PostNotice("info", PompLanguage.Pick("작업 중인 에이전트에게 아직 전달되지 않은 메시지 {0}개는 보내지 않았어요.", "{0} message(s) not yet delivered to the working agent were not sent.", withdrawn));
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _logger.Warn("Abort failed: " + ex.Message);
                PostNotice("warning", PompLanguage.Pick("이번 응답 처리를 중지하지 못했어요: ", "Could not stop the turn: ") + ex.Message);
                return false;
            }

            return true;
        }

        /// <summary>
        /// session/new → <c>new_session</c>; the permission session grants are forgotten. Answers with exactly one
        /// <c>session/newResult</c>: the page keeps its transcript until it reads "completed".
        /// </summary>
        private async Task HandleNewSessionAsync(string? requestId)
        {
            // The conversation host allocates a separate engine for busy conversations. Never
            // answer or cancel an approval on behalf of a managed New request.
            if (!_managedWorkspace) CancelPendingOmpRequests();
            string status;
            string? message = null;
            bool wasUncertain; OmpConnection? connection; CancellationToken epoch; string? previousSession, previousFile;
            lock (_stateLock) { wasUncertain = _sessionSwitchUncertain; connection = _epochConnection; epoch = _epoch.Token; previousSession = _info.SessionId; previousFile = _sessionFile; }
            var requested = false;
            try
            {
                // Not connected comes first: with the engine down (e.g. waiting for workspace trust) that is the reason, not what it left behind.
                if (connection == null || _bridge.State != BridgeState.Running) throw new InvalidOperationException(PompLanguage.Pick("POMP가 연결되지 않았어요.", "POMP is not connected."));
                if (WorkspaceSwitchBlock() is string block) throw new InvalidOperationException(block);
                if (_managedWorkspace && SessionChangeBusy()) throw new InvalidOperationException(PompLanguage.Pick("현재 대화의 작업이 진행 중이에요.", "The current conversation is busy."));
                if (_interactiveTerminal.HasUnfinishedWork) throw new InvalidOperationException(PompLanguage.Pick("대화형 터미널이 아직 끝나지 않았어요.", "The interactive terminal has not finished."));
                if (_sessionSwitchUncertain && _recoveryStatus != "failed") throw new InvalidOperationException(PompLanguage.Pick("세션 전환 결과가 확실하지 않아요.", "The session switch outcome is uncertain."));
                lock (_stateLock)
                {
                    epoch.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(connection, _epochConnection)) throw new OperationCanceledException(epoch);
                    _sessionSwitchUncertain = true; requested = true;
                }
                var response = await connection.SendCommandAsync(OmpCommands.NewSession(), TimeSpan.FromSeconds(30), epoch).ConfigureAwait(false);
                epoch.ThrowIfCancellationRequested();
                if (!response.Success)
                {
                    _sessionSwitchUncertain = wasUncertain;
                    status = "failed";
                    message = PompLanguage.Pick("새 세션을 시작하지 못했어요: ", "Could not start a new session: ") + response.Error;
                }
                else if (response.Data.GetBool("cancelled") == true)
                {
                    _sessionSwitchUncertain = wasUncertain;
                    status = "cancelled";
                    message = PompLanguage.Pick("확장이 새 세션을 취소했어요.", "An extension cancelled the new session.");
                }
                else
                {
                    var current = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(15), epoch).ConfigureAwait(false);
                    if (!current.Success || current.Data is not JObject currentState) throw new InvalidOperationException(PompLanguage.Pick("새 대화를 확인하지 못했어요.", "Could not confirm the new conversation."));
                    currentState = await WaitForSettledStateAsync(connection, currentState, epoch, "New conversation").ConfigureAwait(false);
                    if (currentState.GetBool("isSettled") != true || string.IsNullOrEmpty(currentState.GetString("sessionId"))
                        || currentState.GetString("sessionId") == previousSession || SameSessionPath(currentState.GetString("sessionFile"), previousFile))
                        throw new InvalidOperationException(PompLanguage.Pick("새 대화를 확인하지 못했어요.", "Could not confirm the new conversation."));
                    epoch.ThrowIfCancellationRequested();
                    if (!ApplyState(currentState, acceptRecovery: true, currentLocked: () => ReferenceEquals(connection, _epochConnection), confirmSession: true, newConversation: true))
                        throw new OperationCanceledException(epoch);
                    _gate.ResetSession();
                    EndAllTurns("aborted", null);
                    // The page clears its transcript on "completed"; a later reload must not bring the old conversation back.
                    ClearRestoredHistory();
                    _ui.ClearTranscript();
                    status = "completed";
                }
            }
            catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.Warn("new_session failed: " + ex.Message);
                if (requested)
                    PublishRecovery("failed", PompLanguage.Pick("새 대화를 확인하지 못했어요.", "The new conversation could not be confirmed."),
                        () => !epoch.IsCancellationRequested && ReferenceEquals(connection, _epochConnection) && _sessionSwitchUncertain && _bridge.State == BridgeState.Running);
                status = "failed";
                message = PompLanguage.Pick("새 세션을 시작하지 못했어요: ", "Could not start a new session: ") + ex.Message;
            }

            _ui.Post(UiMessageTypes.SessionNewResult, new SessionNewResultPayload { RequestId = requestId, Status = status, Message = message });
        }
    }
}
