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

        private static (JObject Target, JObject Command, bool Exclude, JObject? Partial) AcpJournalCut(ChatMessageBranch branch, AcpBubble target, string action)
        {
            static bool Matches(AcpBubble? saved, AcpBubble? live) => saved != null && live != null && saved.Role == live.Role &&
                saved.Index == live.Index && (saved.Text == live.Text || (!saved.Complete && saved.OriginalHash != null && saved.OriginalHash == ContentHash.Compute(live.Text)));
            JObject? previous = null;
            foreach (var row in branch.Path)
            {
                if (ChatMessageBranch.AcpRecord(row) is JObject record && record.GetString("relayId") == target.Exchange.Id)
                {
                    var saved = ReadAcpExchange(record);
                    if (target.Index >= saved.Messages.Count || !Matches(saved.Messages[target.Index], target) ||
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

        private JArray SaveAcpPrefix(string root, string session, AcpBubble target, string action)
        {
            var selected = _acpTranscript.IndexOf(target.Exchange);
            if (selected < 0) throw StaleBubble();
            var prefix = new Stack<JObject>();
            var remaining = AcpPrefixBytes - 2048;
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
            }
            var retained = new JArray(prefix);
            var file = AcpPrefixPath(root, session);
            if (File.Exists(file)) throw StaleBubble();
            if (retained.Count != 0)
            {
                var content = new JObject { ["sessionId"] = session, ["turns"] = retained }.ToString(Formatting.None);
                AtomicFile.WriteAllText(file, content);
            }
            return retained;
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
            StoredPrompt? retry = null;
            if (action == "retry")
            {
                var raw = target!.Request!.Text;
                retry = new StoredPrompt { Text = raw, RequestFiles = PromptDisplay.RequestFiles(raw, retry: true), EditorContext = PromptDisplay.EditorContext(raw, root) };
            }
            var rewind = action == "rewind" ? target?.Request?.Display : null;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(epoch, _disposeCts.Token);
            await _acpStart.WaitAsync(lifetime.Token).ConfigureAwait(false);
            AcpClient? client = null;
            AcpMcpServer? mcp = null;
            var installed = false;
            try
            {
                CheckMessageActionIdle(currentLocked);
                RequireAcpWorkspace(root);
                if (IsAcp) CurrentAcpRole(); else if (_partner.Kind != "team") SelectedAcpPartner();
                lock (_stateLock)
                    if (!IsAcp && _info.Mode?.Mode is "ultra" or "persistent")
                        throw new InvalidOperationException(PompLanguage.Pick("일반 모드에서 다시 시도하세요.", "Switch to Normal mode before branching into Antigravity."));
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
                await client.OpenAsync(root, null, false, mcp.Descriptor, lifetime.Token, editGate: mcp.EditGate).ConfigureAwait(false);
                var id = AcpPrefix + client.SessionId;
                if (id.Length > 256 || id.Any(char.IsControl) || id == source || client.SessionId == old?.SessionId) throw StaleBubble();
                await ConfigureAcpModelAsync(client, null, model, lifetime.Token).ConfigureAwait(false);
                if (thinking != null && client.Thinking != thinking) await client.SetThinkingAsync(thinking, lifetime.Token).ConfigureAwait(false);
                if (client.Model.Id != model || client.Completion.IsCompleted) throw StaleBubble();
                CheckMessageActionIdle(currentLocked);
                RequireAcpWorkspace(root);

                string next;
                JArray? records = null;
                if (IsAcp)
                {
                    next = id;
                    records = SaveAcpPrefix(root, next, target!, action);
                }
                else
                {
                    await RevokeComputerForAcpAsync().ConfigureAwait(false);
                    var changed = await ChangeAtMessageAsync(connection!, source, role, entry, action, root, epoch, currentLocked, target).ConfigureAwait(false);
                    rewind ??= changed;
                    next = ConversationId ?? throw StaleBubble();
                }

                var meter = new AcpMeter(client, mcp, PreviewAcpBrief(client, next, AcpMode()), replayed: false, resumed: false);
                CancellationTokenSource? previous = null;
                AcpMcpServer? oldMcp = null;
                lock (_stateLock)
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    if (IsAcp)
                    {
                        if (!currentLocked() || ModeBusyLocked()) throw StaleBubble();
                        previous = _epoch;
                        _epoch = new CancellationTokenSource();
                        epoch = _epoch.Token;
                        oldMcp = _acpMcp;
                        _newConversationPartner = CopyPartner(_partner);
                        _info = new SessionInfoPayload { WorkingDirectory = root, SessionId = next, RecoveryStatus = "ready" };
                        ClearAcpActionsLocked();
                    }
                    else
                    {
                        if (next == source || next != _info.SessionId || !ReferenceEquals(connection, _epochConnection) ||
                            _acpClient != null || _sessionSwitchUncertain || root != _workingDirectory) throw StaleBubble();
                        _acpBoundSession = next;
                        _acpDisplayModel = client.Model;
                        _acpDisplayThinking = client.Thinking;
                        _offerPersistent = false;
                        if (_acpContext.Session == next) _acpContext.Client = client.SessionId;
                        meter.SetPrefix(AcpBranchPrompt(client, ""));
                        _acpDisplayUsage = meter.Usage(client.ContextState());
                    }
                    _acpResume = default;
                    ResetAcpModeLocked(client);
                    _acpClient = client;
                    projection.Meter = meter;
                    _acpProjection = projection;
                    _acpMcp = mcp;
                    _acpHistory = null;
                    installed = true;
                }
                if (previous != null)
                {
                    RevokeAcpDesktop();
                    Cancel(previous);
                    oldMcp?.Dispose();
                    old?.Dispose();
                    _gate.ResetSession();
                    _ui.ClearTranscript();
                    _ui.Post(UiMessageTypes.SessionNewResult, new SessionNewResultPayload { Status = "completed" });
                    ConversationObserved(next);
                    KnowledgeSessionObserved(next);
                }
                PublishAcpInfo();
                if (records != null) ShowAcpPrefix(root, next, records, epoch);
                NotifyConversationChanged();
                MonitorAcpAsync(client).Forget(_logger, "Antigravity branch connection");
                if (retry != null)
                {
                    retry.Acp = client;
                    var send = new ChatSendPayload
                    {
                        Text = target!.Request!.Display, Attachments = PromptDisplay.ReferenceAttachments(retry.Text),
                        RequestFiles = retry.RequestFiles, IncludeEditorContext = false, Main = true,
                    };
                    if (!await HandleChatSendAsync(send, generation, epoch, next, bypassQueue: true, replay: retry).ConfigureAwait(false))
                        throw new InvalidOperationException(PompLanguage.Pick("분기는 열었지만 원래 요청은 보내지 못했어요.", "The branch was opened but the original request was not sent."));
                }
                return rewind;
            }
            finally
            {
                if (!installed) { mcp?.Dispose(); client?.Dispose(); }
                _acpStart.Release();
            }
        }
    }
}
