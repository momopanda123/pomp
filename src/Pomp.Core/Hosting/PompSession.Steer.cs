using System;
using System.Collections.Generic;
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
    // Explicit steering reaches the running agent without starting an independent turn.
    public sealed partial class PompSession
    {
        private enum SteerOutcome { Sent, NotRunning, Failed }

        /// <summary>
        /// The steers the current run took, oldest first (their <c>chat/steered</c> ids): Stop must take them back from omp's queue (a
        /// plain abort would run them) and marks the ones it withdrew as not delivered.
        /// </summary>
        private readonly List<string> _steersSent = new List<string>();

        /// <summary>Steering commands are message wrappers, not commands for the running engine to execute.</summary>
        private static string SteerText(string? text)
        {
            var value = (text ?? string.Empty).TrimStart();
            if ((value.StartsWith("/steer", StringComparison.Ordinal) || value.StartsWith("/stear", StringComparison.Ordinal))
                && (value.Length == 6 || char.IsWhiteSpace(value[6]))) return value.Substring(6).Trim();
            return value;
        }

        /// <summary>Goes to this conversation itself, with message text rather than an engine slash command.</summary>
        private static bool CanSteer(ChatSendPayload send)
        {
            if (send.ReadOnly || !string.IsNullOrWhiteSpace(send.Team) || !string.IsNullOrWhiteSpace(send.Agent) || !string.IsNullOrWhiteSpace(send.AgentInstance)) return false;
            var text = SteerText(send.Text);
            return !text.StartsWith("/", StringComparison.Ordinal) && (text.Length > 0 || send.Attachments?.Count > 0 || send.RequestFiles?.Count > 0);
        }

        // Called under _stateLock for both the button and the command. DefaultPartner captures the
        // tab's own agent even for an untargeted send. Teams and relays require separate dispatch.
        private bool CanSteerQueued(QueuedChat item)
        {
            if (item.Relay != null || !CanSteer(item.Send)) return false;
            var partner = item.Partner;
            if (partner == null || partner.Kind == "main") return true;
            return partner.Kind == "agent" && _partner.Kind == "agent" && !string.IsNullOrEmpty(partner.Id) && partner.Id == _partner.Id
                && !string.IsNullOrEmpty(_queueSession) && _queueSession == _info.SessionId && _queueSession == _partnerSession;
        }

        private bool IsSteerableLocked(long generation) =>
            generation == _chatStopGeneration && (_turns.Count > 0 || _info.IsStreaming) && ChatBridgeState == BridgeState.Running && !_sessionSwitchUncertain;

        /// <summary>chat/steer: to the running agent; otherwise use ordinary send/queue handling.</summary>
        private async Task HandleChatSteerAsync(ChatSendPayload send, long generation, Recipient recipient)
        {
            send.Text = SteerText(send.Text);
            if (HasWorkInput(send))
            {
                try
                {
                    string? owner;
                    lock (_stateLock) owner = _info.SessionId;
                    await ValidateScopedSendAsync(send, _disposeCts.Token, capture: true, steering: true).ConfigureAwait(false);
                    lock (_stateLock)
                        if (owner != _info.SessionId || generation != _chatStopGeneration) throw StaleBubble();
                }
                catch (Exception ex)
                {
                    _ui.Post(UiMessageTypes.Error, new UiErrorInfo { Code = "queue_rejected", ClientMessageId = send.ClientMessageId, Message = ex.Message, Retryable = false }, UiDelivery.State);
                    return;
                }
            }
            if (CanSteer(send))
            {
                var outcome = await SteerAsync(send, generation, recipient).ConfigureAwait(false);
                if (outcome == SteerOutcome.Sent) return;
                if (outcome == SteerOutcome.Failed)
                {
                    _ui.Post(UiMessageTypes.Error, new UiErrorInfo { Code = "queue_rejected", ClientMessageId = send.ClientMessageId,
                        Message = PompLanguage.Pick("메시지를 전달하지 못했어요.", "The message was not delivered."), Retryable = false }, UiDelivery.State);
                    return;
                }
            }
            await HandleChatSendAsync(send, generation, recipient).ConfigureAwait(false);
        }

        /// <summary>Queue's send-now action: steer the selected item into the running agent.</summary>
        private async Task SteerQueuedAsync(string requestId, string? id, Recipient recipient)
        {
            QueuedChat item;
            ChatSendPayload send;
            long generation;
            string? session;
            try
            {
                lock (_stateLock)
                {
                    item = _chatQueue.FirstOrDefault(q => q.Id == id) ?? throw new ArgumentException(PompLanguage.Pick("대기열 항목을 찾을 수 없어요.", "Queue item was not found."));
                    if (item.Relay?.RunAccess != null) throw new InvalidOperationException(RunLimitedSteerRefusal);
                    if (!CanSteerQueued(item)) throw new InvalidOperationException(PompLanguage.Pick("대상을 고른 메시지나 명령은 지금 보낼 수 없어요.", "A message with a chosen recipient or a command cannot be sent now."));
                    if (_queueSession != _info.SessionId) throw new InvalidOperationException(PompLanguage.Pick("이 대기열은 다른 대화의 항목이에요.", "This queue belongs to another conversation."));
                    send = CopySend(item.Send);
                    send.Text = SteerText(send.Text);
                    generation = _chatStopGeneration;
                    session = _queueSession;
                }
                await ValidateScopedSendAsync(send, _disposeCts.Token, capture: false, steering: true).ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (LostRecipientLocked(recipient) is string gone) throw new InvalidOperationException(gone);
                    if (session != _info.SessionId || generation != _chatStopGeneration || !_chatQueue.Remove(item)) throw StaleBubble();
                    // "Send now" is the user's latest word on who gets it.
                    item.Recipient = recipient.Settled;
                }
            }
            catch (Exception ex) { Reply(UiMessageTypes.ChatQueueReply, requestId, ex.Message); return; }

            PublishChatQueue();
            Reply(UiMessageTypes.ChatQueueReply, requestId, null);
            send.ClientMessageId = (send.ClientMessageId?.StartsWith(HookMessagePrefix, StringComparison.Ordinal) == true ? HookMessagePrefix : "queue-") + Guid.NewGuid().ToString("N");
            switch (await SteerAsync(send, generation, recipient).ConfigureAwait(false))
            {
                case SteerOutcome.NotRunning:
                    // Nothing to steer: it goes out as a queued message does, from the front of the queue. So it stays there
                    // while background work holds the engine, and a refusal leaves it there with the reason.
                    item.Send = send;
                    if (!ReturnToQueue(item, session, resume: generation)) break;
                    await HandleChatSendAsync(send, generation, item.Recipient, expectedSession: session, bypassQueue: true,
                        capturedPartner: item.Partner, queuedItemId: item.Id, relay: item.Relay, sendNow: true).ConfigureAwait(false);
                    PublishChatQueue();
                    ScheduleQueueDispatch();
                    break;
                case SteerOutcome.Failed:
                    ReturnToQueue(item, session, resume: null);
                    string? lost;
                    lock (_stateLock) lost = LostRecipientLocked(item.Recipient);
                    if (lost != null) PauseChatQueue(lost);
                    break;
            }
        }

        /// <summary>Not delivered: the item goes back to the front of the queue, unless the conversation changed meanwhile.</summary>
        /// <param name="resume">The stop count at which an otherwise empty queue may run again, as for a newly queued message.</param>
        private bool ReturnToQueue(QueuedChat item, string? session, long? resume)
        {
            lock (_stateLock)
            {
                if (_chatQueue.Count == 0)
                {
                    _queueSession = session;
                    if (resume == _chatStopGeneration) { _queuePaused = false; _queueReason = null; }
                }
                if (_queueSession != session) return false;
                _chatQueue.Insert(0, item);
            }
            PublishChatQueue();
            return true;
        }

        private async Task<EditorContextResult?> DeliveryEditorContextAsync(ChatSendPayload send, CancellationToken token)
        {
            if (!send.IncludeEditorContext || send.RequestFiles?.Count > 0) return null;
            if (send.CapturedEditorContext != null) return send.CapturedEditorContext;
            try
            {
                var contextTask = _contextBuilder.BuildAsync(token);
                contextTask.Observe();
                send.CapturedEditorContext = await contextTask.WithCancellation(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { _logger.Warn("Could not build the editor context: " + ex.Message); }
            if (send.CapturedEditorContext == null) send.IncludeEditorContext = false;
            return send.CapturedEditorContext;
        }

        /// <summary>
        /// Send to the existing child session, not as a request for the main model to relay. RPC acknowledges
        /// admission to that child; its subsequent run is independent of (and may outlive) the main turn.
        /// </summary>
        private async Task<bool> HandleDirectSubagentSendAsync(ChatSendPayload send, long generation, CancellationToken requestToken, string? expectedSession, QueuedChat? queued)
        {
            var promptId = "subagent-" + Interlocked.Increment(ref _promptCounter).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var text = send.Text ?? string.Empty;
            var attachments = (send.Attachments ?? new List<ChatAttachment>())
                .Where(a => !string.IsNullOrWhiteSpace(a?.Path)).Select(a => a.Path).ToList();
            EditorContextResult? editorContext = null;

            var submitted = false;
            var status = "error";
            UiErrorInfo? failure = null;
            try
            {
                ValidateQueuedSend(send);
                if (!string.IsNullOrWhiteSpace(send.Team) || !string.IsNullOrWhiteSpace(send.Agent) || send.Main == true)
                    throw new InvalidOperationException(PompLanguage.Pick("보낼 대상이 너무 많아요.", "Too many targets."));
                RefuseComputerCommand(text);
                RefuseRelayCommand(text, send.ExpectedCommand);
                CancellationToken epoch;
                OmpConnection? connection;
                AgentRunHistory? history;
                string? session;
                lock (_stateLock)
                {
                    if (generation != _chatStopGeneration || _sessionSwitchUncertain || _bridge.State != BridgeState.Running)
                        throw new InvalidOperationException(PompLanguage.Pick("활성 대화가 확인되지 않았어요.", "The active conversation is not confirmed."));
                    session = _info.SessionId;
                    if (string.IsNullOrEmpty(session) || (expectedSession != null && expectedSession != session))
                        throw new InvalidOperationException(PompLanguage.Pick("대화가 바뀌었어요.", "Conversation changed."));
                    epoch = _epoch.Token;
                    connection = _epochConnection;
                    history = _runHistory;
                }
                using var sending = CancellationTokenSource.CreateLinkedTokenSource(requestToken, _disposeCts.Token, epoch);
                editorContext = await DeliveryEditorContextAsync(send, sending.Token).ConfigureAwait(false);

                var message = await ComposeMessageAsync(editorContext?.Text, text, attachments, sending.Token, send.RequestFiles, childSession: true).ConfigureAwait(false);
                ValidateAgentInstance(send.AgentInstance!);
                var command = OmpCommands.SteerSubagent(send.AgentInstance!, message);
                if (Pomp.Transport.NdjsonWriter.Encode(command).Length > MaxPromptFrameBytes - 128)
                    throw new InvalidOperationException(PompLanguage.Pick("메시지가 너무 커요.", "Message is too large."));
                lock (_stateLock)
                {
                    if (generation != _chatStopGeneration || session != _info.SessionId || _sessionSwitchUncertain
                        || !ReferenceEquals(connection, _epochConnection) || _bridge.State != BridgeState.Running)
                        throw new InvalidOperationException(PompLanguage.Pick("대화가 바뀌었어요.", "Conversation changed."));
                }
                submitted = true;
                var response = await connection!.SendCommandAsync(command, _options.PromptTimeout, sending.Token).ConfigureAwait(false);
                if (!response.Success)
                {
                    submitted = false;
                    throw new InvalidOperationException(response.Error ?? PompLanguage.Pick("에이전트가 메시지를 거부했어요.", "The agent refused the message."));
                }
                status = "completed";
                if (history != null)
                {
                    try
                    {
                        history.RecordAcceptedDirect(session!, promptId, send);
                        if (ReferenceEquals(history, RunHistory())) PublishRunHistory();
                    }
                    catch (Exception ex) { _logger.Warn("Direct delivery history could not be saved: " + ex.Message); }
                }
                _ui.Post(UiMessageTypes.ChatSubagentAccepted, new ChatSubagentAcceptedPayload
                {
                    MessageId = promptId, ClientMessageId = send.ClientMessageId, Text = text,
                    AgentInstance = send.AgentInstance!, EditorContext = editorContext?.EditorContext,
                    Attachments = attachments.Count == 0 ? null : attachments.Select(path => new ChatAttachment { Path = path }).ToList(),
                    RequestFiles = PromptDisplay.CopyRequestFiles(send.RequestFiles),
                });
                return true;
            }
            catch (OperationCanceledException)
            {
                status = "aborted";
                return false;
            }
            catch (TimeoutException ex)
            {
                _logger.Warn("The direct subagent message was not acknowledged: " + ex.Message);
                failure = new UiErrorInfo { Code = "subagent_unconfirmed", Message = PompLanguage.Pick("에이전트가 메시지를 받았는지 확인되지 않았어요.", "It is not known whether the agent received the message."), Retryable = false };
                return false;
            }
            catch (Exception ex)
            {
                _logger.Warn("Direct subagent message failed: " + ex.Message);
                if (!submitted && queued != null)
                {
                    lock (_stateLock)
                    {
                        if (generation == _chatStopGeneration && _queueSession == expectedSession && expectedSession == _info.SessionId)
                        {
                            _chatQueue.Insert(0, queued);
                            _queuePaused = true;
                            _queueReason = ex.Message;
                        }
                    }
                    PublishChatQueue();
                }
                failure = new UiErrorInfo { Code = !submitted && queued == null ? "draft_rejected" : "subagent_rejected", Message = ex.Message, Retryable = false };
                return false;
            }
            finally
            {
                if (status != "completed")
                {
                    _ui.Post(UiMessageTypes.ChatTurnStarted, new ChatTurnStartedPayload
                    {
                        PromptId = promptId, ClientMessageId = send.ClientMessageId, Text = text,
                        AgentInstance = send.AgentInstance, EditorContext = editorContext?.EditorContext,
                        HasEditorContext = editorContext != null, ReadOnly = send.ReadOnly,
                        Attachments = attachments.Count == 0 ? null : attachments.Select(path => new ChatAttachment { Path = path }).ToList(),
                        RequestFiles = PromptDisplay.CopyRequestFiles(send.RequestFiles),
                    });
                    _ui.Post(UiMessageTypes.ChatTurnEnd, new ChatTurnEndPayload { PromptId = promptId, Status = status, Error = failure });
                }
            }
        }

        /// <summary>
        /// Sends one <c>steer</c> to the agent running now, composed like a chat message (editor context, attachment paths). The run is
        /// checked under the state lock right before the command; when it ended before omp took the message, the message is taken back
        /// from omp's steering queue (so it cannot wait there for an unrelated later run) and the caller sends it normally.
        /// </summary>
        private async Task<SteerOutcome> SteerAsync(ChatSendPayload send, long generation, Recipient recipient)
        {
            var text = send.Text ?? string.Empty;
            var attachments = (send.Attachments ?? new List<ChatAttachment>()).Where(a => !string.IsNullOrWhiteSpace(a?.Path)).Select(a => a.Path).ToList();
            if (string.IsNullOrWhiteSpace(text) && attachments.Count == 0 && !(send.RequestFiles?.Count > 0)) return SteerOutcome.Failed;
            OmpConnection? connection;
            CancellationToken epoch;
            lock (_stateLock)
            {
                // Team rounds consume a fixed assignment, not the main agent's steering
                // inbox. Keep the message in the normal team route with its own scope and
                // permissions. A request entering/leaving a read-only turn needs that too.
                if (LostRecipientLocked(recipient) != null) return SteerOutcome.Failed;
                if (!IsSteerableLocked(generation) || (_partner.Kind == "team" && send.Main != true) ||
                    _turns.Values.Any(turn => turn.Team != null || turn.ReadOnly)) return SteerOutcome.NotRunning;
                epoch = _epoch.Token;
                connection = _epochConnection;
            }

            using var sending = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, epoch);
            try
            {
                if (!HasWorkInput(send)) ValidateQueuedSend(send);
                var editorContext = await DeliveryEditorContextAsync(send, sending.Token).ConfigureAwait(false);

                var message = await ComposeMessageAsync(editorContext?.Text, text, attachments, sending.Token, send.RequestFiles).ConfigureAwait(false);
                var command = OmpCommands.Steer(message);
                if (Pomp.Transport.NdjsonWriter.Encode(command).Length > MaxPromptFrameBytes)
                {
                    PostNotice("error", PompLanguage.Pick("메시지가 너무 커서 작업 중인 에이전트에게 보내지 못했어요.", "The message is too large to send to the working agent."));
                    return SteerOutcome.Failed;
                }

                var steerId = "steer-" + Interlocked.Increment(ref _promptCounter).ToString(System.Globalization.CultureInfo.InvariantCulture);
                TurnState? owner;
                string? session;
                lock (_stateLock)
                {
                    if (LostRecipientLocked(recipient) != null) return SteerOutcome.Failed;
                    if (!IsSteerableLocked(generation) || !ReferenceEquals(connection, _epochConnection)) return SteerOutcome.NotRunning;
                    owner = _turns.Count == 1 ? _turns.Values.First() : null;
                    if (owner?.ReadOnly == true || owner?.Team != null) return SteerOutcome.NotRunning;
                    // A steer only reaches a run of its own recipient (never omp's extension run while Antigravity is selected, or vice versa).
                    if (recipient.Antigravity != (owner?.Acp == true)) return SteerOutcome.NotRunning;
                    session = _info.SessionId;
                    if (owner != null) (owner.SubmittedSteers ??= new Dictionary<string, string>(StringComparer.Ordinal))[steerId] = message;
                }

                if (IsAcp || owner?.Acp == true)
                {
                    if (owner == null || !SteerAcpPrompt(owner, message, steerId)) return SteerOutcome.NotRunning;
                    _ui.Post(UiMessageTypes.ChatSteered, new ChatSteeredPayload
                    {
                        SteerId = steerId, ClientMessageId = send.ClientMessageId, Text = text, EditorContext = editorContext?.EditorContext,
                        Attachments = send.Attachments, RequestFiles = PromptDisplay.CopyRequestFiles(send.RequestFiles),
                    });
                    PostRunningMessageTarget(session, "user", steerId, owner.PromptId);
                    return SteerOutcome.Sent;
                }

                var response = await connection!.SendCommandAsync(command, _options.PromptTimeout, sending.Token).ConfigureAwait(false);
                if (!response.Success)
                {
                    PostNotice("warning", PompLanguage.Pick("작업 중인 에이전트에게 보내지 못했어요: ", "Could not send to the working agent: ") + response.Error);
                    return SteerOutcome.Failed;
                }

                bool running;
                lock (_stateLock)
                {
                    running = _turns.Count > 0 || _info.IsStreaming;
                    if (running) _steersSent.Add(steerId);
                }

                if (!running)
                {
                    var removed = await connection.SendCommandAsync(OmpCommands.RemoveQueuedMessage(message, "steering"), TimeSpan.FromSeconds(15), sending.Token).ConfigureAwait(false);
                    if (removed.Success && removed.Data.GetBool("removed") == true) return SteerOutcome.NotRunning;
                    _logger.Info("A steered message reached omp after its run ended; omp handles it.");
                }

                _ui.Post(UiMessageTypes.ChatSteered, new ChatSteeredPayload
                {
                    SteerId = steerId,
                    ClientMessageId = string.IsNullOrEmpty(send.ClientMessageId) ? null : send.ClientMessageId,
                    Text = text,
                    Attachments = attachments.Count == 0 ? null : attachments.Select(path => new ChatAttachment { Path = path }).ToList(),
                    RequestFiles = PromptDisplay.CopyRequestFiles(send.RequestFiles),
                    EditorContext = editorContext?.EditorContext,
                });
                if (owner != null) PostRunningMessageTarget(session, "user", steerId, owner.PromptId);
                return SteerOutcome.Sent;
            }
            catch (OperationCanceledException) when (!_disposeCts.IsCancellationRequested)
            {
                PostNotice("warning", PompLanguage.Pick("연결이 끊겨 작업 중인 에이전트에게 보내지 못했어요.", "The connection was lost before the message reached the working agent."));
                return SteerOutcome.Failed;
            }
            catch (TimeoutException ex)
            {
                // The frame was written: omp may still take it, so it is not resent.
                _logger.Warn("omp did not acknowledge the steer: " + ex.Message);
                PostNotice("warning", PompLanguage.Pick("작업 중인 에이전트가 메시지를 받았는지 확인되지 않았어요.", "The working agent did not confirm the message in time."));
                return SteerOutcome.Sent;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _logger.Warn("Steering failed: " + ex.Message);
                PostNotice("warning", PompLanguage.Pick("작업 중인 에이전트에게 보내지 못했어요: ", "Could not send to the working agent: ") + ex.Message);
                return SteerOutcome.Failed;
            }
        }
    }
}
