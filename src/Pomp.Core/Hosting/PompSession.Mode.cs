using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.AgentClients;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Json;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        // A mode event may overtake an outstanding get_state without changing the streaming flag.
        private long _modeRevision;
        private bool _modeRequestPending;
        private bool _offerPersistent;
        private string? _oneShotRestore;
        private (long Streaming, long Mode) SnapshotRevisionLocked => (_streamingRevision, _modeRevision);
        private PompModePolicy ModePolicy => (_settings as IPompModeSettings)?.ModePolicy ?? PompModePolicy.Default;

        private static List<UltraWorkerEntry> UltraWorkersOrDefault(List<UltraWorkerEntry>? workers, string? worker, string? thinking, int maxCount = PompModePolicy.MaxUltraWorkersLimit)
        {
            if (workers is not { Count: > 0 })
                return new List<UltraWorkerEntry>(1) { new UltraWorkerEntry { Worker = worker, Thinking = thinking } };
            var limit = Math.Max(PompModePolicy.MinMaxUltraWorkers, maxCount);
            return workers.Count <= limit ? workers : workers.GetRange(0, limit);
        }

        // The UI hub takes its lock before the session lock on ready. Check ownership under that same
        // ordering, so a slow post (including a /context measurement) cannot roll a later mode event back.
        private void PostSessionInfo(SessionInfoPayload info)
        {
            SessionInfoPayload display;
            lock (_stateLock) display = DisplayInfoLocked(info);
            _ui.Post(UiMessageTypes.SessionInfo, display, UiDelivery.State,
                () => { lock (_stateLock) return ReferenceEquals(_info, info); });
        }

        private SessionInfoPayload SetModeLocked(PompModePayload? mode)
        {
            _modeRevision++;
            var updated = CloneInfo(_info);
            updated.Mode = mode;
            _info = updated;
            _infoJson = PompJson.Serialize(updated);
            return updated;
        }

        private void ClearMode(OmpConnection? origin = null)
        {
            SessionInfoPayload updated;
            lock (_stateLock)
            {
                if (origin != null && !ReferenceEquals(origin, _epochConnection)) return;
                _offerPersistent = false;
                _oneShotRestore = null;
                if (origin == null)
                {
                    // The engine is gone; the next one has to be told the selection again. The level a run replaced is still needed:
                    // recovery gives it to the next engine.
                    _hostModeSent = "";
                    _hostSent = null;
                }
                if (_info.Mode == null) return;
                updated = SetModeLocked(null);
            }
            PostSessionInfo(updated);
        }

        private bool ModeBusyLocked() => _chatQueue.Count != 0 || BusyBesidesQueueLocked();

        private bool BusyBesidesQueueLocked() => ChatRunBusyLocked() || _info.HasPendingAsyncWork ||
            _pendingSessionChange != null || _sessionSwitchUncertain || _recoveryStatus != "ready" || Volatile.Read(ref _workspaceSwitching) != 0;

        /// <summary>
        /// Like <see cref="ModeBusyLocked"/>, but a lost Antigravity CLI or a sign-out does not trap the conversation behind its own paused
        /// queue: another model can be chosen, and what waits stays paused until the user resumes it.
        /// </summary>
        private bool CanSwitchWithPausedQueueLocked() => !IsAcp && _queuePaused &&
            ((AcpSelected && _acpClient == null) ||
             (_chatQueue.Count > 0 && _chatQueue.TrueForAll(item => item.Recipient.Antigravity && LostRecipientLocked(item.Recipient) != null)));

        private bool ModelSwitchBusyLocked() => CanSwitchWithPausedQueueLocked() ? BusyBesidesQueueLocked() : ModeBusyLocked();

        /// <summary>
        /// Whether the chat model must stay: also during a goal run, which was confirmed for that model. Not called under the state lock,
        /// because the runner cancels its follow-up under its own lock.
        /// </summary>
        private bool ModelSwitchBusy()
        {
            if (_goalRunner.IsExecuting) return true;
            lock (_stateLock) return ModelSwitchBusyLocked();
        }

        /// <summary>The selection of the model this conversation talks to now.</summary>
        private PompModePayload? ChatModeLocked => IsAcp || AcpSelected ? _acpMode : _info.Mode;

        private static string ModeBusyMessage => PompLanguage.Pick("현재 대화의 작업이 끝난 뒤 다시 시도하세요.", "Wait until the current conversation is idle.");
        private static string ModeChangedMessage => PompLanguage.Pick("대화나 모델이 바뀌었어요. 다시 시도하세요.", "The conversation or model changed. Try again.");
        private static string ModeUnavailableMessage => PompLanguage.Pick("현재 엔진이나 모델에서 지원하지 않는 모드예요.", "This mode is unavailable on the current engine or model.");

        private static bool NormalizeUltraWorkers(SessionModePayload request, bool acp, int maxUltraWorkers)
        {
            if (!request.HasUltra)
                return request.UltraWorkers == null && request.UltraWorker == null && request.UltraThinking == null;
            var workers = request.UltraWorkers;
            if (workers != null && (workers.Count == 0 || workers.Count > maxUltraWorkers)) return false;
            workers = UltraWorkersOrDefault(workers, request.UltraWorker, request.UltraThinking, maxUltraWorkers);
            foreach (var entry in workers)
                if (entry == null || entry.Worker?.Length is 0 or > 512 ||
                    (entry.Thinking is string level && !ValidThinkingLevel(level, acp || entry.Worker != null))) return false;
            request.UltraWorkers = workers;
            request.UltraWorker = workers[0].Worker;
            request.UltraThinking = workers[0].Thinking;
            return true;
        }

        private static bool ValidThinkingLevel(string value, bool acp) =>
            ProviderSetup.IsExplicitThinkingLevel(value) || (acp && value is "none" or "extra");

        private void QueueModeChange(SessionModePayload request)
        {
            var result = new SessionModeResultPayload { RequestId = request.RequestId };
            lock (_stateLock)
            {
                var connection = _epochConnection;
                var acp = IsAcp || AcpSelected;
                var mode = acp ? _acpMode : _info.Mode;
                if (string.IsNullOrWhiteSpace(request.RequestId) || !PompModes.IsKnown(request.Mode) ||
                    (request.PersistentThinking is string level && (!request.HasPersistent || (level != "auto" && !ValidThinkingLevel(level, acp)))) ||
                    !NormalizeUltraWorkers(request, acp, ModePolicy.MaxUltraWorkers))
                    result.Error = PompLanguage.Pick("잘못된 추론 모드 요청이에요.", "Invalid reasoning mode request.");
                else if (acp ? _acpClient == null : connection == null || connection.IsClosed || _bridge.State != BridgeState.Running)
                    result.Error = PompLanguage.Pick("POMP가 연결되지 않았어요.", "POMP is not connected.");
                else if (request.SessionId != null && request.SessionId != _info.SessionId) result.Error = ModeChangedMessage;
                else if (request.RestoreMode != null && (!request.HasPersistent || request.RestoreMode is not ("normal" or "ultra") ||
                    request.RestoreMode != mode?.Mode)) result.Error = ModeChangedMessage;
                else if (_modeRequestPending || _pendingModelSwitches > 0 || ModeBusyLocked()) result.Error = ModeBusyMessage;
                else if (request.HasPersistent && mode is { HasPersistent: true, Phase: "expired" or "limited" })
                    result.Error = PompLanguage.Pick("Persistent를 끈 다음 다시 켜세요.", "Turn Persistent off and then back on.");
                else if (mode == null || (request.HasPersistent && !mode.PersistentAvailable) || (request.HasUltra && !mode.UltraAvailable))
                    result.Error = ModeUnavailableMessage;
                else if (acp)
                {
                    var client = _acpClient!;
                    var model = client.Model.Id;
                    _modeRequestPending = true;
                    _commands.Enqueue(() => ChangeAcpModeAsync(request, result, client, model));
                    return;
                }
                else
                {
                    // The same queue as chat, new_session and history switches. A turn cannot overtake its mode change.
                    var revision = _modeRevision;
                    var epoch = _epoch.Token;
                    _modeRequestPending = true;
                    _commands.Enqueue(() => ChangeModeAsync(request, result, connection!, revision, epoch));
                    return;
                }
            }
            _ui.Post(UiMessageTypes.SessionModeResult, result, UiDelivery.State);
        }

        private async Task SetModeAsync(SessionModePayload request, OmpConnection connection, long revision, CancellationToken epoch)
        {
            if (request.UltraWorkers != null)
                foreach (var entry in request.UltraWorkers)
                    if (entry.Worker != null) ValidateAcpWorkerSelection(entry.Worker);
            // Read policy at dispatch, not when the user opened the editor or the command was queued.
            var limit = ModePolicy.MaxMinutes;
            if (request.MaxMinutes is JToken maxMinutes &&
                (!request.HasPersistent || PositiveInteger(maxMinutes) is not long requested || requested > limit))
                throw new InvalidOperationException(PompLanguage.Pick("시간 제한: 1~{0}분", "Time limit: 1–{0} min", limit));
            SessionInfoPayload original;
            lock (_stateLock)
            {
                if (revision != _modeRevision || epoch.IsCancellationRequested || !ReferenceEquals(connection, _epochConnection))
                    throw new InvalidOperationException(ModeChangedMessage);
                original = _info;
                _offerPersistent = false;
            }
            await SetHostModeAsync(request, connection, original, epoch).ConfigureAwait(false);
        }

        private async Task ChangeModeAsync(SessionModePayload request, SessionModeResultPayload result, OmpConnection connection, long revision, CancellationToken epoch)
        {
            try
            {
                if (_goalRunner?.IsExecuting == true) throw new InvalidOperationException(ModeBusyMessage);
                lock (_stateLock) if (ModeBusyLocked()) throw new InvalidOperationException(ModeBusyMessage);
                await SetModeAsync(request, connection, revision, epoch).ConfigureAwait(false);
                result.Ok = true;
            }
            catch (OperationCanceledException) when (epoch.IsCancellationRequested) { result.Error = ModeChangedMessage; }
            catch (Exception ex) { result.Error = ex.Message; }
            finally
            {
                lock (_stateLock) _modeRequestPending = false;
            }
            if (_disposeCts.IsCancellationRequested) return;
            _ui.Post(UiMessageTypes.SessionModeResult, result, UiDelivery.State);
            RequestInfoRefresh();
        }

        // The host run owns restoration after an admitted agent turn, including background work and Stop. A rejected or entirely
        // local command starts no run that ends. Undo it on the same command queue.
        private async Task SendOneShotAsync(ChatSendPayload send, long generation, string? session, bool wasBusy, Recipient recipient)
        {
            bool invalid;
            lock (_stateLock)
                invalid = wasBusy || ModeBusyLocked() || generation != _chatStopGeneration ||
                    (_acpMode ?? _info.Mode)?.HasPersistent != true || _oneShotRestore != send.RestoreMode;
            var accepted = false;
            try
            {
                if (invalid || RelayTarget(send) != null || !string.IsNullOrWhiteSpace(send.AgentInstance))
                {
                    _ui.Post(UiMessageTypes.Error, new UiErrorInfo { Code = "queue_rejected", ClientMessageId = send.ClientMessageId,
                        Message = PompLanguage.Pick("현재 대화가 유휴 상태이고 Persistent가 활성화되어 있어야 해요.", "A Persistent task needs an idle, active Persistent conversation.") }, UiDelivery.State);
                    return;
                }
                accepted = await HandleChatSendAsync(send, generation, recipient, expectedSession: session, bypassQueue: true).ConfigureAwait(false);
            }
            finally
            {
                if (accepted) { lock (_stateLock) _oneShotRestore = null; }
                else await RestoreUnusedModeAsync().ConfigureAwait(false);
            }
        }

        private async Task RestoreUnusedModeAsync()
        {
            if (RestoreAcpMode()) return;
            try { await RestoreHostModeAsync().ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { PostNotice("error", PompLanguage.Pick("이전 모드를 복원하지 못했어요: ", "Could not restore the previous mode: ") + ex.Message); }
        }
    }
}
