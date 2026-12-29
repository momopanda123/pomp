using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.AgentClients;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Internal;
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        private string? _bubbleSession, _bubbleCursor;
        private bool _bubbleTransition;
        private readonly Dictionary<(string, string), string> _bubbleEntries = new Dictionary<(string, string), string>();

        private static InvalidOperationException StaleBubble() => new InvalidOperationException(PompLanguage.Pick("이 메시지의 대화 또는 실행이 이미 바뀌었어요.", "This message’s conversation or run is no longer current."));

        /// <summary>The entry ids are the saved conversation's: they stay valid when its engine only restarted.</summary>
        private void SetBubbleScopeLocked(string session)
        {
            if (session == _bubbleSession) return;
            _bubbleSession = session; _bubbleCursor = null; _bubbleEntries.Clear();
            ClearAcpActionsLocked();
            ClearRestoredHistoryLocked();
        }

        private void RegisterStoredBubbleTargetLocked(OmpConnection connection, string session, string role, string bubble, string entry)
        {
            if (session != _info.SessionId || !ReferenceEquals(connection, _epochConnection)) return;
            SetBubbleScopeLocked(session);
            _bubbleEntries[(role, bubble)] = entry;
        }

        private static object BuildStoredMessageTargetPayload(string session, string role, string bubble, string entry, string? retryEntryId, bool canRetry) =>
            new { sessionId = session, role, bubbleId = bubble, entryId = entry, retryEntryId, canRetry };

        private void PostRunningMessageTarget(string? session, string role, string bubble, string prompt)
        {
            lock (_stateLock) if (session == null || session != _info.SessionId || !_turns.ContainsKey(prompt)) return;
            _ui.Post(UiMessageTypes.ChatMessageTarget, new { sessionId = session, role, bubbleId = bubble, promptId = prompt });
        }

        private void PostStoredMessageTarget(OmpConnection connection, string? session, string role, string bubble, JObject row, ChatMessageBranch branch)
        {
            var entry = row.GetString("id")!;
            lock (_stateLock)
            {
                if (session == null || session != _info.SessionId || !ReferenceEquals(connection, _epochConnection)) return;
                SetBubbleScopeLocked(session); _bubbleEntries[(role, bubble)] = entry;
            }
            var request = branch.RequestFor(entry);
            _ui.Post(UiMessageTypes.ChatMessageTarget, new { sessionId = session, role, bubbleId = bubble, entryId = entry,
                retryEntryId = request?.GetString("id"), canRetry = ChatMessageBranch.CanRetry(request) });
        }

        private void ObserveBubbleEnd(OmpFrame frame)
        {
            var message = frame.Json.GetObject("message");
            if (message == null || message["timestamp"]?.Type != JTokenType.Integer) return;
            lock (_stateLock)
            {
                if (_turns.Count != 1) return;
                var turn = _turns.Values.First();
                var id = frame.Json.GetString("messageId") ?? _currentAssistantId;
                if (message.GetString("role") == "assistant" && id != null && _assistantMessages.TryGetValue(id, out var active) && ReferenceEquals(active.BenchmarkOwner, turn)) turn.BubbleEnds[id] = message;
                else if (ChatMessageBranch.RequestText(message) is string text)
                {
                    if (message.GetBool("steering") == true || message.GetBool("liveSteered") == true)
                    {
                        if (turn.SubmittedSteers == null) return;
                        string? steer = null;
                        foreach (var candidate in turn.SubmittedSteers)
                        {
                            if (candidate.Value != text) continue;
                            if (steer != null) return; // omp has no host steer id: indistinguishable admissions cannot be bound.
                            steer = candidate.Key;
                        }
                        if (steer != null) turn.BubbleEnds[steer] = message;
                    }
                    else if (turn.SubmittedText != null && (turn.SubmittedText == text ||
                        turn.Team != null && turn.SubmittedText == PromptDisplay.TeamRequestBody(text, turn.Team)))
                    {
                        turn.BubbleEnds[turn.PromptId] = message;
                        turn.SubmittedText = null;
                    }
                }
            }
        }

        /// <summary>Above this session file size, read history from disk and sync only the tail via RPC so get_entries never hits the 64 MiB transport ceiling.</summary>
        private const long LargeSessionFileBytes = 8 * 1024 * 1024;

        private async Task<ChatMessageBranch> ReadMessageBranchAsync(OmpConnection connection, CancellationToken token, string? since = null)
        {
            if (since != null) return await ReadMessageBranchViaRpcAsync(connection, token, since).ConfigureAwait(false);
            string? sessionFile;
            lock (_stateLock)
                sessionFile = ReferenceEquals(connection, _epochConnection) ? _sessionFile : null;
            var hasFile = !string.IsNullOrEmpty(sessionFile) && File.Exists(sessionFile);
            if (hasFile)
            {
                try
                {
                    if (new FileInfo(sessionFile!).Length >= LargeSessionFileBytes)
                        return await ReadMessageBranchFromDiskAsync(connection, sessionFile!, token).ConfigureAwait(false);
                }
                catch (IOException) { hasFile = false; }
                catch (UnauthorizedAccessException) { hasFile = false; }
            }
            try
            {
                return await ReadMessageBranchViaRpcAsync(connection, token, null).ConfigureAwait(false);
            }
            catch (Exception ex) when (hasFile && (ex is InvalidOperationException || ex is TimeoutException))
            {
                _logger.Debug("get_entries RPC failed (" + ex.Message + "); reading conversation branch from disk.");
                return await ReadMessageBranchFromDiskAsync(connection, sessionFile!, token).ConfigureAwait(false);
            }
        }

        private static async Task<ChatMessageBranch> ReadMessageBranchViaRpcAsync(OmpConnection connection, CancellationToken token, string? since)
        {
            var command = new JObject { ["type"] = "get_entries" };
            if (since != null) command["since"] = since;
            var response = await connection.SendCommandAsync(command, TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
            if (!response.Success || !(response.Data is JObject data)) throw new InvalidOperationException(response.Error ?? "Could not read the conversation branch.");
            return new ChatMessageBranch(data, since);
        }

        private static async Task<ChatMessageBranch> ReadMessageBranchFromDiskAsync(OmpConnection connection, string sessionFile, CancellationToken token)
        {
            var disk = await Task.Run(() => ChatMessageBranch.ReadDiskEntries(sessionFile, maxToolResultChars: ToolResultDisplayChars, maxToolArgChars: ToolArgumentStringChars), token).ConfigureAwait(false);
            if (disk.Entries.Count == 0) return await ReadMessageBranchViaRpcAsync(connection, token, null).ConfigureAwait(false);
            string? leafId = null;
            var synced = false;
            // Ask omp for only entries after the newest disk entry IDs to get the authoritative leafId and any unflushed tail.
            for (var i = disk.RecentIds.Count - 1; i >= 0; i--)
            {
                var candidate = disk.RecentIds[i];
                var response = await connection.SendCommandAsync(new JObject { ["type"] = "get_entries", ["since"] = candidate }, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                if (!response.Success || !(response.Data is JObject tailData) || tailData.Property("leafId") == null) continue;
                leafId = tailData.GetString("leafId");
                if (tailData["entries"] is JArray tailEntries)
                {
                    foreach (var row in tailEntries.OfType<JObject>())
                    {
                        var id = row.GetString("id");
                        if (string.IsNullOrEmpty(id)) continue;
                        if (disk.Index.TryGetValue(id!, out var existing))
                            disk.Entries[existing] = row;
                        else
                        {
                            disk.Index.Add(id!, disk.Entries.Count);
                            disk.Entries.Add(row);
                        }
                    }
                }
                synced = true;
                break;
            }
            if (!synced) leafId = disk.LastActiveLeaf;
            return new ChatMessageBranch(disk.Entries, leafId);
        }

        private async Task ResolveLiveTargetsAsync(TurnState turn, OmpConnection connection, string session, CancellationToken epoch)
        {
            string? cursor;
            lock (_stateLock)
            {
                if (epoch.IsCancellationRequested || session != _info.SessionId || !ReferenceEquals(connection, _epochConnection)) return;
                SetBubbleScopeLocked(session); cursor = _bubbleCursor;
            }
            try
            {
                ChatMessageBranch branch;
                try { branch = await ReadMessageBranchAsync(connection, epoch, cursor).ConfigureAwait(false); }
                catch (InvalidOperationException) when (cursor != null) { branch = await ReadMessageBranchAsync(connection, epoch).ConfigureAwait(false); }
                // A queued turn may already have written its user entry. Advance only through this turn’s observations,
                // never to the engine’s newest leaf. A deduplicated entry shared by two indistinguishable events is not a target.
                var matched = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var bubble in turn.BubbleEnds)
                    if (branch.Match(bubble.Value)?.GetString("id") is string entry)
                        matched[entry] = matched.ContainsKey(entry) ? null : bubble.Key;
                string? last = null;
                foreach (var row in branch.Path)
                {
                    var entry = row.GetString("id")!;
                    if (!matched.TryGetValue(entry, out var bubble)) continue;
                    last = entry;
                    if (bubble != null) PostStoredMessageTarget(connection, session, row["message"].GetString("role")!, bubble, row, branch);
                }
                lock (_stateLock)
                    if (last != null && !epoch.IsCancellationRequested && session == _info.SessionId && ReferenceEquals(connection, _epochConnection)) _bubbleCursor = last;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { _logger.Warn("Could not identify saved chat messages: " + ex.Message); }
        }

        /// <summary>
        /// The stopped request as Antigravity's next one has to know it: as it was composed, and whether a recipient of the continuation never
        /// got it (the CLI, or the members a team starts anew). Refused when it cannot be told: it may have been read-only.
        /// </summary>
        private async Task<(string Text, bool Repeat)> StoppedAcpRequestAsync(OmpConnection? connection, string prompt, CancellationToken epoch)
        {
            string? entry;
            lock (_stateLock)
            {
                if (_acpTargets.TryGetValue(("user", prompt), out var request)) return (request.Text, request.Exchange.Unsent || request.Exchange.Team != null);
                // Stopped while its prompt was still being put together.
                if (_acpRecording?.Messages[0] is { } unsent && unsent.BubbleId == prompt) return (unsent.Text, true);
                if (connection == null || !_bubbleEntries.TryGetValue(("user", prompt), out entry)) throw StaleBubble();
            }
            // Another model's request: the conversation it was part of goes along anyway.
            var branch = await ReadMessageBranchAsync(connection, epoch).ConfigureAwait(false);
            if (!branch.Entries.TryGetValue(entry, out var row) || ChatMessageBranch.RequestText(row.GetObject("message")) is not string text) throw StaleBubble();
            if (PromptDisplay.RequestTeam(text) is not string team) return (text, false);
            return (PromptDisplay.TeamRequestBody(text, team) ?? throw StaleBubble(), true);
        }

        private void QueueMessageAction(JObject args)
        {
            var requestId = args.GetString("requestId");
            var action = args.GetString("action"); var session = args.GetString("sessionId");
            var role = args.GetString("role"); var bubble = args.GetString("bubbleId"); var prompt = args.GetString("promptId");
            void Reply(string? error, string? rewind = null) => _ui.Post(UiMessageTypes.ChatMessageActionResult,
                new
                {
                    requestId, ok = error == null, error,
                    rewindText = rewind == null ? null : PromptDisplay.UserText(rewind),
                    rewindReadOnly = PromptDisplay.IsReadOnlyRequest(rewind),
                    rewindRequestFiles = PromptDisplay.RequestFiles(rewind),
                    rewindAttachments = PromptDisplay.ReferenceAttachments(rewind),
                }, UiDelivery.State);
            try
            {
                OmpConnection? connection; AcpClient? client; CancellationToken epoch; string root; string? model;
                Recipient recipient;
                lock (_stateLock)
                {
                    recipient = RecipientLocked();
                    if (session == null || session != _info.SessionId || (IsAcp ? _acpClient == null : _epochConnection?.IsClosed != false) ||
                        _sessionSwitchUncertain || _recoveryStatus != "ready" || WorkspaceSwitchBlock() != null) throw StaleBubble();
                    connection = _epochConnection; client = _acpClient; epoch = _epoch.Token; root = _workingDirectory;
                    model = client?.Model.Id;
                }
                bool CurrentLocked() => !epoch.IsCancellationRequested && ReferenceEquals(connection, _epochConnection) && session == _info.SessionId && root == _workingDirectory
                    && ReferenceEquals(client, _acpClient) && model == client?.Model.Id && !_sessionSwitchUncertain && WorkspaceSwitchBlock() == null && ChatBridgeState == BridgeState.Running;
                if (action == "continue")
                {
                    long generation;
                    lock (_stateLock) generation = _chatStopGeneration;
                    _commands.Enqueue(async () =>
                    {
                        try
                        {
                            lock (_stateLock)
                                if (!CurrentLocked() || _pendingSessionChange != null || generation != _chatStopGeneration) throw StaleBubble();
                            if (string.IsNullOrEmpty(prompt) || !_ui.TryGetStoppedReply(prompt, out var excerpt, out var readOnly)) throw StaleBubble();
                            // Append to the current branch, never fork/retry or unpause other queued work.
                            var text = PompLanguage.Pick("중단한 작업을 이어서 진행해 주세요. 이미 끝낸 단계는 반복하지 말고 마지막 도구 결과와 현재 변경 사항을 확인한 뒤 미완료 단계부터 진행해 주세요.",
                                "Continue the interrupted task. Check the last tool result and current changes, then proceed from the first unfinished step without repeating completed work.");
                            var send = new ChatSendPayload { Text = text, IncludeEditorContext = false, ReadOnly = readOnly };
                            StoredPrompt? composed = null;
                            if (client != null)
                            {
                                var (request, repeat) = await StoppedAcpRequestAsync(connection, prompt!, epoch).ConfigureAwait(false);
                                send.ReadOnly = PromptDisplay.IsReadOnlyRequest(request);
                                var body = PromptDisplay.ContinuePrompt(text, excerpt, repeat ? request : null);
                                composed = new StoredPrompt { Text = send.ReadOnly ? PromptDisplay.ReadOnlyRequest(body) : body, Acp = client };
                                if (!IsAcp && PromptDisplay.HasScope(composed.Text))
                                    CheckAcpJournalBudget(System.Text.Encoding.UTF8.GetByteCount(Newtonsoft.Json.JsonConvert.ToString(composed.Text)), steering: false);
                            }
                            if (!await HandleChatSendAsync(send, generation, recipient, epoch, session, bypassQueue: true, replay: composed,
                                engineText: composed == null ? PromptDisplay.ContinuePrompt(text, excerpt) : null).ConfigureAwait(false))
                                throw new InvalidOperationException(PompLanguage.Pick("중단한 작업을 재개하지 못했어요.", "Could not continue the interrupted task."));
                            Reply(null);
                        }
                        catch (Exception ex) { Reply(ex.Message); }
                    });
                    return;
                }
                if ((role != "user" && role != "assistant") || string.IsNullOrEmpty(bubble)) throw StaleBubble();
                if (action == "cancel")
                {
                    bool CurrentTurnLocked() => CurrentLocked() && prompt != null && _turns.TryGetValue(prompt, out var turn) &&
                        (turn.Acp ? _acpRecording?.Messages.Any(m => m.Role == role && m.BubbleId == bubble) == true :
                        role == "user" ? bubble == prompt || (turn.SubmittedSteers?.ContainsKey(bubble!) == true && _steersSent.Contains(bubble!)) : turn.BenchmarkMessageIds.Contains(bubble!));
                    bool ClaimAbortLocked()
                    {
                        if (!CurrentTurnLocked() || _turns[prompt!].ScopedAbort) return false;
                        _turns[prompt!].ScopedAbort = true;
                        return true;
                    }
                    QueueChatStop(async () =>
                    {
                        try
                        {
                            // Not sent yet when the stop arrived: its sender has ended it already.
                            bool ended;
                            lock (_stateLock) ended = !_turns.ContainsKey(prompt!);
                            if (ended) { Reply(null); return; }
                            var stopped = await HandleChatStopAsync(connection, CurrentTurnLocked, epoch).ConfigureAwait(false);
                            if (!stopped)
                            {
                                lock (_stateLock) if (CurrentTurnLocked()) _turns[prompt!].ScopedAbort = false;
                            }
                            Reply(stopped ? null : PompLanguage.Pick("응답을 중지하지 못했어요.", "Could not stop the response."));
                        }
                        catch (Exception ex) { Reply(ex.Message); }
                    }, ClaimAbortLocked);
                    return;
                }
                var entry = args.GetString("entryId");
                if ((action != "rewind" && action != "retry" && action != "fork") || entry == null) throw StaleBubble();
                CheckMessageActionIdle(CurrentLocked);
                _commands.Enqueue(async () =>
                {
                    try
                    {
                        AcpBubble? acp;
                        bool useAcp;
                        lock (_stateLock)
                        {
                            if (!CurrentLocked() || (!IsAcp && _bubbleSession != session)) throw StaleBubble();
                            if (_acpTargets.TryGetValue((role!, bubble!), out acp))
                            {
                                if (acp.EntryId != entry) throw StaleBubble();
                            }
                            else if (IsAcp || !_bubbleEntries.TryGetValue((role!, bubble!), out var bound) || bound != entry) throw StaleBubble();
                            useAcp = acp != null || AcpSelected;
                        }
                        var rewindText = useAcp
                            ? await ChangeAcpBranchAsync(connection, session!, role!, entry, action!, root, epoch, CurrentLocked, acp).ConfigureAwait(false)
                            : await ChangeAtMessageAsync(connection!, session!, role!, entry, action!, root, epoch, CurrentLocked).ConfigureAwait(false);
                        Reply(null, rewindText);
                    }
                    catch (Exception ex) { Reply(ex.Message); }
                });
            }
            catch (Exception ex) { Reply(ex.Message); }
        }

        private sealed class StoredPrompt
        {
            public string Text = string.Empty;
            public JArray? Images;
            public List<ChatAttachment>? RequestFiles;
            public ChatEditorContext? EditorContext;
            public AcpClient? Acp;
            public string? Team;

            public ChatSendPayload RetrySend() => new ChatSendPayload
            {
                Text = PromptDisplay.UserText(Text, keepRoutingBrief: Acp == null),
                ReadOnly = PromptDisplay.IsReadOnlyRequest(Text),
                Attachments = PromptDisplay.ReferenceAttachments(Text), RequestFiles = RequestFiles,
                CapturedEditorContext = PromptDisplay.StoredContext(Text, EditorContext),
                IncludeEditorContext = PromptDisplay.HasEditorContext(Text), Team = Team, Main = Team == null ? true : null,
            };
        }

        private async Task<StoredPrompt> PrepareReplayAsync(string raw, string root, CancellationToken epoch, AcpExchange? exchange = null)
        {
            // A native team tab can also contain main-only turns. Only the extension's saved team
            // envelope dispatches again; ACP strips its role brief and keeps the recipient separately.
            var team = exchange == null ? PromptDisplay.RequestTeam(raw) : exchange.Team;
            lock (_stateLock)
            {
                if (exchange != null && (exchange.Target?.Kind != _partner.Kind || exchange.Target?.Id != _partner.Id)) throw StaleBubble();
                if (team != null && (_partner.Kind != "team" || _partner.Id != team)) throw StaleBubble();
            }
            if (exchange == null && team != null) raw = PromptDisplay.TeamRequestBody(raw, team) ?? throw StaleBubble();
            var files = PromptDisplay.RequestFiles(raw, retry: true);
            var editor = PromptDisplay.EditorContext(raw, null);
            if (PromptDisplay.HasEditorContext(raw)) RequireEditorRead(editor?.Path == "(untitled)" ? null : editor?.Path);
            await ValidateWorkRangesAsync(files, epoch).ConfigureAwait(false);
            return new StoredPrompt
            {
                Text = PromptDisplay.RefreshRequestFiles(raw, files), RequestFiles = files,
                EditorContext = PromptDisplay.EditorContext(raw, root), Team = team,
            };
        }

        private void CheckMessageActionIdle(Func<bool> currentLocked)
        {
            lock (_stateLock) if (!currentLocked() || _pendingSessionChange != null || _chatQueue.Count != 0 || _bubbleTransition || _modeRequestPending) throw StaleBubble();
            if (SessionChangeBusy()) throw MessageActionBusy();
        }

        private static InvalidOperationException MessageActionBusy() =>
            new InvalidOperationException(PompLanguage.Pick("현재 대화의 작업이 끝난 뒤에 다시 시도해 주세요.", "Wait until the conversation and background work are idle."));

        /// <summary>How long a message action waits for an engine that has just opened the conversation or ended a turn.</summary>
        private static readonly TimeSpan MessageActionSettle = TimeSpan.FromSeconds(5);

        private async Task<string?> ChangeAtMessageAsync(OmpConnection connection, string source, string role, string entry, string action, string root, CancellationToken epoch, Func<bool> currentLocked, AcpBubble? acp = null)
        {
            CheckMessageActionIdle(currentLocked);
            var keepAcp = acp != null || AcpSelected;
            await FlushRelayRecordsAsync(connection, epoch).ConfigureAwait(false);
            lock (_stateLock)
                if (_relayRecords.Any(record => record.Session == source && record.Details.GetString("kind") == "acp"))
                    throw new InvalidOperationException(PompLanguage.Pick("Antigravity 메시지를 대화 기록에 저장한 뒤 다시 시도하세요.", "Wait for the Antigravity messages to be saved before branching."));
            var branch = await ReadMessageBranchAsync(connection, epoch).ConfigureAwait(false);
            var isRetry = action == "retry";
            var isBranch = action != "fork";
            JObject target, command;
            JObject? partialRecord = null;
            StoredPrompt? replay = null;
            string? rewindText = null;
            if (acp != null)
            {
                // An omp relay entry is an entire exchange. Cut at the preceding transcript row when
                // keeping less than that exchange, then append just the retained part to the NEW file.
                (target, command, isBranch, partialRecord) = AcpJournalCut(branch, acp, action);
                if (partialRecord != null) await RequireEngineCommandsAsync(connection, epoch, RelayCommand).ConfigureAwait(false);
            }
            else
            {
                if (!branch.Entries.TryGetValue(entry, out var clicked) || clicked.GetString("type") != "message" || clicked["message"].GetString("role") != role) throw StaleBubble();
                target = isBranch ? branch.RequestFor(entry) ?? (role == "user" ? clicked : null) ?? throw StaleBubble() : clicked;
                command = new JObject { ["type"] = isBranch ? "branch" : "fork", ["entryId"] = target.GetString("id") };
            }
            if (acp == null && isBranch)
            {
                if (isRetry)
                {
                    if (!ChatMessageBranch.CanRetry(target)) throw new InvalidOperationException(PompLanguage.Pick("이 요청을 원래 형식 그대로 다시 보낼 수 없어요.", "This request cannot be safely resubmitted in its original form."));
                    var message = target.GetObject("message")!;
                    var raw = ChatMessageBranch.RequestText(message)!;
                    replay = await PrepareReplayAsync(raw, root, epoch).ConfigureAwait(false);
                    replay.Images = ChatMessageBranch.Images(message);
                    var probe = OmpCommands.Prompt(replay.Text); probe["id"] = "prompt-9223372036854775807";
                    if (replay.Images != null) probe["images"] = replay.Images;
                    if (Pomp.Transport.NdjsonWriter.Encode(probe).Length > MaxPromptFrameBytes) throw new InvalidOperationException(PompLanguage.Pick("원본 요청이 너무 커서 재시도할 수 없어요.", "The original request exceeds the prompt size limit."));
                }
                else
                {
                    rewindText = ChatMessageBranch.RequestText(target.GetObject("message"));
                }
            }
            var before = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(10), epoch).ConfigureAwait(false);
            if (!before.Success || before.Data is not JObject current) throw StaleBubble();
            // Still the clicked conversation: its engine is only finishing what it did last, which is no reason to call the message outdated.
            current = await WaitForSettledStateAsync(connection, current, epoch, "Message action", MessageActionSettle).ConfigureAwait(false);
            var file = current.GetString("sessionFile");
            if (current.GetString("sessionId") != source || string.IsNullOrEmpty(file)) throw StaleBubble();
            if (current.GetBool("isSettled") != true) throw MessageActionBusy();
            CheckMessageActionIdle(currentLocked);
            ConversationPartnerPayload partner;
            lock (_stateLock)
            {
                if (!currentLocked() || !SameSessionPath(file, _sessionFile)) throw StaleBubble();
                partner = CopyPartner(_partner); _bubbleTransition = true; _sessionSwitchUncertain = true;
            }
            var confirmed = false;
            try
            {
                _goalRunner?.Stop(PompLanguage.Pick("대화 분기로 목표 실행을 중지했어요.", "Goal execution stopped for conversation branching."));
                var result = await connection.SendCommandAsync(command, TimeSpan.FromSeconds(60), epoch).ConfigureAwait(false);
                epoch.ThrowIfCancellationRequested();
                if (!result.Success || result.Data.GetBool("cancelled") == true)
                {
                    var unchanged = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(10), epoch).ConfigureAwait(false);
                    if (unchanged.Success && unchanged.Data.GetString("sessionId") == source && SameSessionPath(file, unchanged.Data.GetString("sessionFile")))
                        lock (_stateLock) if (ReferenceEquals(connection, _epochConnection)) _sessionSwitchUncertain = false;
                    throw new InvalidOperationException(result.Error ?? PompLanguage.Pick("대화 분기가 취소되었어요.", "Conversation branching was cancelled."));
                }
                var state = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(15), epoch).ConfigureAwait(false);
                if (!state.Success || !(state.Data is JObject fresh)) throw StaleBubble();
                fresh = await WaitForSettledStateAsync(connection, fresh, epoch, "Conversation branch").ConfigureAwait(false);
                var next = fresh.GetString("sessionId");
                if (fresh.GetBool("isSettled") != true || string.IsNullOrEmpty(next) || next == source || string.IsNullOrEmpty(fresh.GetString("sessionFile")) || SameSessionPath(file, fresh.GetString("sessionFile"))) throw StaleBubble();
                epoch.ThrowIfCancellationRequested();
                CopyBasketChoices(root, source, next!);
                lock (_stateLock) _newConversationPartner = partner.Kind == "main" ? null : partner;
                if (!ApplyState(fresh, acceptRecovery: true, currentLocked: () => !epoch.IsCancellationRequested && ReferenceEquals(connection, _epochConnection) && root == _workingDirectory, confirmSession: true)) throw StaleBubble();
                confirmed = true;
                _gate.ResetSession(); ClearRestoredHistory(); _ui.ClearTranscript(); _ui.Post(UiMessageTypes.SessionNewResult, new SessionNewResultPayload { Status = "completed" });
                var loaded = await ReadMessageBranchAsync(connection, epoch).ConfigureAwait(false);
                if (!loaded.HasCut(branch, target, includeTarget: !isBranch)) throw new InvalidOperationException(PompLanguage.Pick("선택한 메시지의 분기 지점을 확인하지 못했어요.", "The selected branch point could not be confirmed."));
                if (partialRecord != null)
                {
                    var record = new RelayRecord { Session = next!, Details = partialRecord };
                    if (await SendRelayRecordAsync(connection, next!, record, epoch).ConfigureAwait(false) != "ok") throw StaleBubble();
                    loaded = await ReadMessageBranchAsync(connection, epoch).ConfigureAwait(false);
                    if (!loaded.HasCut(branch, target, includeTarget: false, appended: partialRecord)) throw StaleBubble();
                }
                await RestoreTranscriptAsync(connection, epoch, loaded, keepAcp, beginReplayImmediately: true).ConfigureAwait(false);
                if (partner.Kind != "main") await ApplyConversationPartnerAsync(next!, assigned: true, requireSuccess: true).ConfigureAwait(false);
                if (replay != null)
                {
                    static InvalidOperationException NotSent() => new InvalidOperationException(PompLanguage.Pick("원래 요청을 보내지 못했어요.", "The original request was not sent."));
                    // Applying the agent leaves the engine unsettled for a moment, and a send that skips the queue would be refused.
                    var ready = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(15), epoch).ConfigureAwait(false);
                    if (!ready.Success || ready.Data is not JObject settled) throw NotSent();
                    settled = await WaitForSettledStateAsync(connection, settled, epoch, "Message retry").ConfigureAwait(false);
                    if (settled.GetBool("isSettled") != true) throw NotSent();
                    if (settled.GetString("sessionId") != next) throw StaleBubble();
                    // A background refresh may still hold an answer from before that. It must not make the conversation busy again.
                    lock (_stateLock) _streamingRevision++;
                    if (!ApplyState(settled, currentLocked: () => !epoch.IsCancellationRequested && ReferenceEquals(connection, _epochConnection) && next == _info.SessionId)) throw StaleBubble();
                    long generation; lock (_stateLock) { if (next != _info.SessionId || !ReferenceEquals(connection, _epochConnection)) throw StaleBubble(); generation = _chatStopGeneration; }
                    // Antigravity's messages branch in ChangeAcpBranchAsync: this is an omp conversation.
                    if (!await HandleChatSendAsync(replay.RetrySend(), generation, default, epoch, next, bypassQueue: true, replay: replay).ConfigureAwait(false)) throw NotSent();
                }
                return rewindText;
            }
            catch (Exception ex)
            {
                if (confirmed) throw new InvalidOperationException(PompLanguage.Pick("원본 대화는 유지되고 새 분기가 열렸지만 작업을 마치지 못했어요: ", "The original is unchanged and the new branch is open, but the action did not finish: ") + ex.Message, ex);
                PublishRecovery("failed", PompLanguage.Pick("분기 후 활성 대화를 확인하지 못했어요. 복원 후 계속해 주세요.", "Could not confirm the active conversation after branching. Recover it before continuing."),
                    () => !epoch.IsCancellationRequested && ReferenceEquals(connection, _epochConnection) && _sessionSwitchUncertain);
                throw;
            }
            finally { lock (_stateLock) { _bubbleTransition = false; _newConversationPartner = null; } }
        }
    }
}
