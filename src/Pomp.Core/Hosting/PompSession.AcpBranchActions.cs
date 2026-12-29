using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Adapters;
using Pomp.AgentClients;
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
        private static int KeepAcpMessages(AcpBubble target, string action) => action == "fork"
            ? target.Index + 1 : target.Request?.Index ?? throw StaleBubble();

        private (JObject Target, JObject Command, bool Exclude, JObject? Partial) AcpJournalCut(ChatMessageBranch branch, AcpBubble target, string action)
        {
            static bool Matches(AcpBubble? saved, AcpBubble? live) => saved != null && live != null && saved.Role == live.Role &&
                saved.Index == live.Index && (saved.Text == live.Text || (!saved.Complete && saved.OriginalHash != null && saved.OriginalHash == ContentHash.Compute(live.Text)));
            JObject? previous = null;
            foreach (var row in branch.Path)
            {
                if (ChatMessageBranch.AcpRecord(row) is JObject record && record.GetString("relayId") == target.Exchange.Id)
                {
                    var saved = ReadAcpExchange(record);
                    if (saved.Target?.Kind != target.Exchange.Target?.Kind || saved.Target?.Id != target.Exchange.Target?.Id ||
                        target.Index >= saved.Messages.Count || !Matches(saved.Messages[target.Index], target) ||
                        !Matches(saved.Messages[target.Index].Request, target.Request)) throw StaleBubble();
                    var count = KeepAcpMessages(target, action);
                    var whole = count == saved.Messages.Count;
                    var cut = whole ? row : previous;
                    var command = cut == null ? OmpCommands.NewSession() : new JObject { ["type"] = "fork", ["entryId"] = cut.GetString("id") };
                    return (row, command, !whole, !whole && count != 0 ? AcpJournalRecord(saved, count) : null);
                }
                // omp forks from transcript entries, never settings, compactions or tool-start markers.
                if (row.GetString("type") is "message" or "custom_message") previous = row;
            }
            throw StaleBubble();
        }

        private (JArray Turns, List<AcpRelay> Relays) SaveAcpPrefix(string root, string session, AcpBubble target, string action)
        {
            var selected = _acpTranscript.IndexOf(target.Exchange);
            if (selected < 0) throw StaleBubble();
            var prefix = new Stack<JObject>();
            var remaining = AcpPrefixBytes - 2048;
            var oldest = selected + 1;
            for (var i = selected; i >= 0; i--)
            {
                var exchange = _acpTranscript[i];
                var count = i == selected ? KeepAcpMessages(target, action) : exchange.Messages.Count;
                if (count == 0) continue;
                var record = AcpJournalRecord(exchange, count);
                // The standalone prefix has no legacy readers: don't persist a second copy of either preview.
                record.Remove("text"); record.Remove("answer");
                remaining -= Encoding.UTF8.GetByteCount(record.ToString(Formatting.None)) + 1;
                if (remaining < 0)
                {
                    if (prefix.Count == 0) throw new InvalidOperationException(PompLanguage.Pick("분기할 메시지가 너무 커요.", "The message is too large to preserve in a branch."));
                    break;
                }
                prefix.Push(record);
                oldest = i;
            }
            var retained = new JArray(prefix);
            var file = AcpPrefixPath(root, session);
            if (File.Exists(file)) throw StaleBubble();
            if (retained.Count != 0)
            {
                var content = new JObject { ["sessionId"] = session, ["turns"] = retained }.ToString(Formatting.None);
                AtomicFile.WriteAllText(file, content);
            }
            var earlier = _acpTranscript.Take(selected).Sum(AcpUsers);
            var users = earlier + AcpUsers(target.Exchange, KeepAcpMessages(target, action));
            // A fork ends with its message; what went to another tab after that is not part of it. An unsent message does not count,
            // so what came before it cannot be told from what came after: keep both.
            return (retained, AcpRelaysBefore(users, oldest > selected ? 0 : _acpTranscript.Take(oldest).Sum(AcpUsers), includeLast: action != "fork" || target.Exchange.Unsent));
        }

        /// <summary>The state of the MCP files; null when it cannot be told.</summary>
        private static string? McpHash(NativeMcpConfig files)
        {
            try { return files.SnapshotHash(); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException) { return null; }
        }

        private async Task<string?> ChangeAcpBranchAsync(OmpConnection? connection, string source, string role, string entry, string action,
            string root, CancellationToken epoch, Func<bool> currentLocked, AcpBubble? target)
        {
            CheckMessageActionIdle(currentLocked);
            if (target == null && action == "retry") throw new InvalidOperationException(PompLanguage.Pick(
                "이전 모델의 요청이에요. Antigravity가 아닌 채팅 모델을 선택한 다음 다시 시도하세요.",
                "Select a non-Antigravity chat model before retrying this native request."));
            if (action == "retry" && target?.CanRetry != true) throw new InvalidOperationException(PompLanguage.Pick(
                "원래 요청을 그대로 다시 보낼 수 없어요.", "The original request cannot be safely resubmitted."));
            var retry = action == "retry"
                ? await PrepareReplayAsync(target!.Request!.Text, root, epoch, target.Exchange).ConfigureAwait(false)
                : null;
            var rewind = action == "rewind" ? target?.Request?.Text : null;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(epoch, _disposeCts.Token);
            await _acpStart.WaitAsync(lifetime.Token).ConfigureAwait(false);
            AcpClient? client = null;
            AcpMcpServer? mcp = null;
            var installed = false;
            // An Antigravity chat's selection, once omp is asked to open the branch: it must outlive a failure after that.
            (ModelInfoPayload Model, string? Thinking, PompModePayload Mode)? selected = null;
            NativeMcpConfig? mcpFiles = null;
            string? mcpHash = null;
            IReadOnlyList<JObject> McpServers(bool allowHttp, bool allowSse)
            {
                try
                {
                    mcpFiles = McpFiles();
                    // One state of the files: what this CLI starts with is what a later edit is compared to.
                    lock (ToolResourceFiles.Gate)
                    {
                        mcpHash = McpHash(mcpFiles);
                        return mcpFiles.AcpDescriptors(allowHttp, allowSse);
                    }
                }
                catch { return Array.Empty<JObject>(); }
            }
            try
            {
                CheckMessageActionIdle(currentLocked);
                RequireAcpWorkspace(root);
                if (IsAcp) CurrentAcpRole(); else if (_partner.Kind != "team") SelectedAcpPartner();
                PompModePayload? mode;
                PompModePayload selection;
                long signOuts;
                lock (_stateLock)
                {
                    signOuts = _acpSignOuts;
                    // An Antigravity chat has its own mode; the engine's belongs to its native model. A Persistent run does not move to
                    // another conversation, so it is refused rather than dropped. Ultra and its worker slots go along.
                    mode = IsAcp || AcpSelected ? _acpMode : null;
                    if (mode != null ? mode.HasPersistent : !IsAcp && _info.Mode is { Mode: not "normal" })
                        throw new InvalidOperationException(PompLanguage.Pick("일반 모드에서 다시 시도하세요.", "Switch to Normal mode before branching into Antigravity."));
                    selection = AcpModeForModel(mode);
                }
                var old = _acpClient;
                var model = old?.Model.Id ?? target?.Exchange.Model;
                var thinking = old == null ? target?.Exchange.Thinking : old.Thinking;
                if (string.IsNullOrEmpty(model)) throw new InvalidOperationException(PompLanguage.Pick(
                    "이전 요청에 모델 정보가 없어요. 먼저 Antigravity 모델을 선택하세요.",
                    "This older request has no model information. Select an Antigravity model first."));
                long generation;
                lock (_stateLock) generation = _chatStopGeneration;

                // Prepare before mutating either conversation. A failed launch/configuration leaves the
                // original process, transcript and native file intact. No prompt is sent when preparing.
                client = new AcpClient(_options.AcpLauncher ?? _processLauncher, _logger, _options.AntigravityCliLocator);
                var projection = new AcpProjection(this, client, replaying: false);
                client.Update += projection.Update;
                client.Permission = projection.RequestPermissionAsync;
                mcp = AcpChatTools(client, root);
                await client.OpenAsync(root, null, false, mcp, lifetime.Token, extraMcpServers: McpServers).ConfigureAwait(false);
                var id = AcpPrefix + client.SessionId;
                if (id.Length > 256 || id.Any(char.IsControl) || id == source || client.SessionId == old?.SessionId) throw StaleBubble();
                await ConfigureAcpModelAsync(client, null, model, lifetime.Token).ConfigureAwait(false);
                if (thinking != null && client.Thinking != thinking) await client.SetThinkingAsync(thinking, lifetime.Token).ConfigureAwait(false);
                if (client.Model.Id != model || client.Completion.IsCompleted) throw StaleBubble();
                ValidateAcpUltraWorkers(client, selection.UltraWorkers);
                lock (_stateLock)
                {
                    if (signOuts != _acpSignOuts) throw new InvalidOperationException(AcpSignedOut);
                    if (mode != null && mode != _acpMode) throw new InvalidOperationException(ModeChangedMessage);
                }
                CheckMessageActionIdle(currentLocked);
                RequireAcpWorkspace(root);

                string next;
                JArray? records = null;
                List<AcpRelay>? relays = null;
                if (IsAcp)
                {
                    next = id;
                    (records, relays) = SaveAcpPrefix(root, next, target!, action);
                    CopyBasketChoices(root, source, next);
                }
                else
                {
                    await RevokeComputerForAcpAsync().ConfigureAwait(false);
                    if (mode != null) selected = (client.Model, client.Thinking, selection);
                    // Asked under _stateLock, up to the moment omp is told to fork.
                    var changed = await ChangeAtMessageAsync(connection!, source, role, entry, action, root, epoch,
                        () => signOuts == _acpSignOuts && currentLocked(), target).ConfigureAwait(false);
                    rewind ??= changed;
                    next = ConversationId ?? throw StaleBubble();
                }

                var meter = new AcpMeter(client, mcp, PreviewAcpBrief(client, next, selection), replayed: false, resumed: false);
                CancellationTokenSource? previous = null;
                AcpMcpServer? oldMcp = null;
                AcpBtw? sideQuestion = null;
                lock (_stateLock)
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    if (signOuts != _acpSignOuts) throw new InvalidOperationException(AcpSignedOut);
                    if (IsAcp)
                    {
                        if (!currentLocked() || ModeBusyLocked()) throw StaleBubble();
                        previous = _epoch;
                        _epoch = new CancellationTokenSource();
                        epoch = _epoch.Token;
                        sideQuestion = DetachAcpBtwLocked();
                        oldMcp = _acpMcp;
                        _newConversationPartner = CopyPartner(_partner);
                        _info = new SessionInfoPayload { WorkingDirectory = root, SessionId = next, RecoveryStatus = "ready" };
                        // omp keeps its own servers; here the new CLI is all that runs.
                        _runningMcpFiles = mcpFiles;
                        _mcpRestartRequired = false;
                        ClearAcpActionsLocked();
                        foreach (var relay in relays!) { _acpRelays.Add(relay); _acpRelayReplay.Enqueue(relay); }
                    }
                    else
                    {
                        if (next == source || next != _info.SessionId || !ReferenceEquals(connection, _epochConnection) ||
                            _acpClient != null || _sessionSwitchUncertain || root != _workingDirectory) throw StaleBubble();
                        _acpBoundSession = next;
                        _acpBoundSignOuts = signOuts;
                        _acpDisplayModel = client.Model;
                        _acpDisplayThinking = client.Thinking;
                        _offerPersistent = false;
                        if (_acpContext.Session == next) _acpContext.Client = client.SessionId;
                        meter.SetPrefix(AcpBranchPrompt(client, ""));
                        _acpDisplayUsage = meter.Usage(client.ContextState());
                    }
                    _acpResume = default;
                    ResetAcpModeLocked(client, selection);
                    _acpClient = client;
                    projection.Meter = meter;
                    _acpProjection = projection;
                    _acpMcp = mcp;
                    installed = true;
                }
                if (previous != null)
                {
                    RevokeAcpDesktop();
                    Cancel(previous);
                    CancelAcpBtw(sideQuestion);
                    oldMcp?.Dispose();
                    old?.Dispose();
                    _gate.ResetSession();
                    _ui.ClearTranscript();
                    _ui.Post(UiMessageTypes.SessionNewResult, new SessionNewResultPayload { Status = "completed" });
                    ConversationObserved(next);
                    KnowledgeSessionObserved(next);
                    // Edited since the CLI got its servers. An edit from here on asks for the restart itself.
                    if (mcpFiles == null || McpHash(mcpFiles) != mcpHash)
                        lock (_stateLock) if (ReferenceEquals(client, _acpClient)) _mcpRestartRequired = true;
                    RefreshMcp();
                }
                PublishAcpInfo();
                _providerSetup.Publish();
                if (records != null)
                {
                    if (relays!.Count != 0) SaveAcpRelays();
                    _ui.Replay(next, () =>
                    {
                        ShowAcpPrefix(root, next, records, epoch);
                        ShowAcpRelays(all: true);
                    });
                }
                NotifyConversationChanged();
                MonitorAcpAsync(client).Forget(_logger, "Antigravity branch connection");
                if (retry != null)
                {
                    retry.Acp = client;
                    if (!await HandleChatSendAsync(retry.RetrySend(), generation, new Recipient(true, signOuts), epoch, next, bypassQueue: true, replay: retry).ConfigureAwait(false))
                        throw new InvalidOperationException(PompLanguage.Pick("분기는 열었지만 원래 요청은 보내지 못했어요.", "The branch was opened but the original request was not sent."));
                }
                return rewind;
            }
            catch when (!installed && selected != null)
            {
                KeepAcpSelectionInBranch(source, selected.Value.Model, selected.Value.Thinking, selected.Value.Mode);
                throw;
            }
            finally
            {
                if (!installed) { mcp?.Dispose(); client?.Dispose(); }
                _acpStart.Release();
            }
        }
    }
}
