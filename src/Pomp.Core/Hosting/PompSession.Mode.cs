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
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        // A mode event may overtake an outstanding get_state without changing the streaming flag.
        private long _modeRevision;
        private bool _modeRequestPending;
        private int? _pendingDurationMinutes;
        // omp echoes only the first worker. Keep the rest scoped to the active selection.
        private List<UltraWorkerEntry>? _nativeUltraWorkers, _pendingUltraWorkers, _restoreUltraWorkers;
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

        private void TrackNativeModeLocked(PompModePayload? mode)
        {
            _nativeUltraWorkers = mode?.UltraWorkers;
            if (mode?.Mode != "persistent") _restoreUltraWorkers = null;
            if (mode == null) _pendingUltraWorkers = null;
        }

        private PompModePayload? ReadModeLocked(JObject? data, int? durationMinutes, List<UltraWorkerEntry>? requested = null)
        {
            if (data == null || data.GetString("mode") is not string mode || mode is not ("normal" or "persistent" or "ultra") ||
                data.GetBool("persistentAvailable") is not bool persistent || data.GetBool("ultraAvailable") is not bool ultra) return null;
            var policy = ModePolicy;
            var phase = data.GetString("phase");
            var worker = data.GetString("ultraWorker");
            var thinking = data.GetString("ultraThinking");
            bool Matches(List<UltraWorkerEntry>? entries) => entries != null && entries[0].Worker == worker && entries[0].Thinking == thinking;
            var workers = Matches(requested) ? requested : _nativeUltraWorkers ?? _restoreUltraWorkers;
            if (mode != "normal" || phase is not (null or "ready")) _offerPersistent = false;
            return new PompModePayload
            {
                Mode = mode, PersistentAvailable = persistent, UltraAvailable = ultra,
                PersistentManaged = persistent && data.GetBool("persistentManaged") == true,
                PersistentThinking = mode == "persistent" ? data.GetString("persistentThinking") : null,
                UltraManaged = ultra && data.GetBool("ultraManaged") == true,
                UltraWorker = worker, UltraThinking = thinking,
                UltraWorkers = mode == "ultra" ? UltraWorkersOrDefault(Matches(workers) ? workers : null, worker, thinking, policy.MaxUltraWorkers) : null,
                MaxUltraWorkers = policy.MaxUltraWorkers,
                Phase = phase is "ready" or "requesting" or "running" or "resting" or "completed" or "cancelled" or "expired" or "error" or "limited" ? phase : null,
                StartedAt = data.GetLong("startedAt"), Deadline = data.GetLong("deadline"), Tokens = data.GetLong("tokens"),
                SentMode = data.GetString("sentMode"), SentTier = data.GetString("sentTier"), ResponseTier = data.GetString("responseTier"),
                Effort = data.GetString("effort"),
                Warning = data.GetString("warning") is string warning ? StripTerminalEscapes(warning) : null,
                DefaultPersistent = _offerPersistent && persistent && policy.DefaultPersistent,
                Confirm = policy.Confirm, MaxMinutes = policy.MaxMinutes, TokenLimit = policy.TokenLimit,
                DurationMinutes = mode == "persistent" ? durationMinutes : null,
            };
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
            TrackNativeModeLocked(mode);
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
                if (_info.Mode == null) return;
                updated = SetModeLocked(null);
            }
            PostSessionInfo(updated);
        }

        private void ObserveMode(OmpFrame frame)
        {
            var origin = _bridge.OriginOf(frame);
            SessionInfoPayload updated;
            PompModePayload previous;
            lock (_stateLock)
            {
                if (origin == null || origin.IsClosed || !ReferenceEquals(origin, _epochConnection) || _epoch.IsCancellationRequested ||
                    _sessionSwitchUncertain || _recoveryStatus != "ready" || Volatile.Read(ref _workspaceSwitching) != 0 || _info.Mode == null ||
                    frame.Json.GetString("sessionId") != _info.SessionId) return;
                previous = _info.Mode;
                // set_pomp_mode publishes the new selection before its reply. The engine echoes the
                // live deadline, but not the selected budget, in mode events and get_state.
                var mode = ReadModeLocked(frame.Json.GetObject("pompMode"), _pendingDurationMinutes ?? previous.DurationMinutes, _pendingUltraWorkers);
                if (mode == null) return;
                updated = SetModeLocked(mode);
            }
            PostSessionInfo(updated);
        }

        private bool ModeBusyLocked() => ChatRunBusyLocked() || _info.HasPendingAsyncWork || _chatQueue.Count != 0 ||
            _pendingSessionChange != null || _sessionSwitchUncertain || _recoveryStatus != "ready" || Volatile.Read(ref _workspaceSwitching) != 0;

        private static string ModeBusyMessage => PompLanguage.Pick("현재 대화의 작업이 끝난 뒤 다시 시도하세요.", "Wait until the current conversation is idle.");
        private static string ModeChangedMessage => PompLanguage.Pick("대화나 모델이 바뀌었어요. 다시 시도하세요.", "The conversation or model changed. Try again.");

        private static bool NormalizeUltraWorkers(SessionModePayload request, bool acp, int maxUltraWorkers)
        {
            if (request.Mode != "ultra")
                return request.UltraWorkers == null && request.UltraWorker == null && request.UltraThinking == null;
            var workers = request.UltraWorkers;
            if (workers != null && (workers.Count == 0 || workers.Count > maxUltraWorkers)) return false;
            workers = UltraWorkersOrDefault(workers, request.UltraWorker, request.UltraThinking, maxUltraWorkers);
            foreach (var entry in workers)
                if (entry == null || entry.Worker?.Length is 0 or > 512 ||
                    (entry.Thinking is string level && !ValidThinkingLevel(level, acp))) return false;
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
                if (string.IsNullOrWhiteSpace(request.RequestId) || request.Mode is not ("normal" or "persistent" or "ultra") ||
                    (request.PersistentThinking is string level && (request.Mode != "persistent" || (level != "auto" && !ValidThinkingLevel(level, acp)))) ||
                    !NormalizeUltraWorkers(request, acp, ModePolicy.MaxUltraWorkers))
                    result.Error = PompLanguage.Pick("잘못된 추론 모드 요청이에요.", "Invalid reasoning mode request.");
                else if (acp ? _acpClient == null : connection == null || connection.IsClosed || _bridge.State != BridgeState.Running)
                    result.Error = PompLanguage.Pick("POMP가 연결되지 않았어요.", "POMP is not connected.");
                else if (request.SessionId != null && request.SessionId != _info.SessionId) result.Error = ModeChangedMessage;
                else if (request.RestoreMode != null && (request.Mode != "persistent" || request.RestoreMode is not ("normal" or "ultra") ||
                    request.RestoreMode != mode?.Mode)) result.Error = ModeChangedMessage;
                else if (_modeRequestPending || ModeBusyLocked()) result.Error = ModeBusyMessage;
                else if (request.Mode == "persistent" && mode is { Mode: "persistent", Phase: "expired" or "limited" })
                    result.Error = PompLanguage.Pick("Persistent를 끈 다음 다시 켜세요.", "Turn Persistent off and then back on.");
                else if (mode == null || (request.Mode == "persistent" && !mode.PersistentAvailable) || (request.Mode == "ultra" && !mode.UltraAvailable))
                    result.Error = PompLanguage.Pick("현재 엔진이나 모델에서 지원하지 않는 모드예요.", "This mode is unavailable on the current engine or model.");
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
            // Read policy at dispatch, not when the user opened the editor or the command was queued.
            var mode = request.Mode;
            if (request.UltraWorkers != null)
                foreach (var entry in request.UltraWorkers)
                    if (entry.Worker != null) ValidateAcpWorkerSelection(entry.Worker);
            var policy = ModePolicy;
            var minutes = policy.MaxMinutes;
            if (request.MaxMinutes is JToken maxMinutes)
            {
                if (mode != "persistent" || PositiveInteger(maxMinutes) is not long requested || requested > minutes)
                    throw new InvalidOperationException(PompLanguage.Pick($"시간 제한: 1~{minutes}분", $"Time limit: 1–{minutes} min"));
                minutes = (int)requested;
            }
            SessionInfoPayload original;
            lock (_stateLock)
            {
                if (revision != _modeRevision || epoch.IsCancellationRequested || !ReferenceEquals(connection, _epochConnection))
                    throw new InvalidOperationException(ModeChangedMessage);
                original = _info;
                _offerPersistent = false;
                if (mode == "persistent") _pendingDurationMinutes = minutes;
                if (_modeRequestPending) _pendingUltraWorkers = request.UltraWorkers;
            }
            var command = new JObject
            {
                ["type"] = "set_pomp_mode", ["mode"] = mode, ["maxMinutes"] = minutes,
                ["tokenLimit"] = policy.TokenLimit, ["inherit"] = policy.Inherit,
            };
            if (request.RestoreMode != null) command["restoreMode"] = request.RestoreMode;
            if (request.PersistentThinking != null) command["persistentThinking"] = request.PersistentThinking;
            if (request.UltraWorker != null) command["ultraWorker"] = request.UltraWorker;
            if (request.UltraThinking != null) command["ultraThinking"] = request.UltraThinking;
            var response = await connection.SendCommandAsync(command, TimeSpan.FromSeconds(10), epoch).ConfigureAwait(false);
            if (!response.Success)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(response.Error)
                    ? PompLanguage.Pick("추론 모드를 바꾸지 못했어요.", "Could not change the reasoning mode.") : StripTerminalEscapes(response.Error!));
            SessionInfoPayload updated;
            lock (_stateLock)
            {
                if (epoch.IsCancellationRequested || !ReferenceEquals(connection, _epochConnection) || _sessionSwitchUncertain ||
                    _info.SessionId != original.SessionId || _info.Model?.Provider != original.Model?.Provider || _info.Model?.Id != original.Model?.Id)
                    throw new InvalidOperationException(ModeChangedMessage);
                var confirmed = ReadModeLocked(response.Data as JObject, minutes, request.UltraWorkers);
                if (confirmed?.Mode != mode || confirmed.PersistentThinking != request.PersistentThinking ||
                    (mode == "ultra" && (confirmed.UltraWorker != request.UltraWorker || confirmed.UltraThinking != request.UltraThinking)) ||
                    (revision != _modeRevision && (_info.Mode?.Mode != mode || _info.Mode.PersistentThinking != confirmed.PersistentThinking ||
                        _info.Mode.UltraWorker != confirmed.UltraWorker || _info.Mode.UltraThinking != confirmed.UltraThinking)))
                    throw new InvalidOperationException(PompLanguage.Pick("요청한 모드를 확인하지 못했어요.", "The engine did not confirm the requested mode."));
                updated = revision == _modeRevision ? SetModeLocked(confirmed) : _info;
                _oneShotRestore = request.RestoreMode;
                _restoreUltraWorkers = request.RestoreMode == "ultra" ? original.Mode?.UltraWorkers : null;
            }
            PostSessionInfo(updated);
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
                lock (_stateLock)
                {
                    _modeRequestPending = false;
                    _pendingDurationMinutes = null;
                    _pendingUltraWorkers = null;
                }
            }
            if (_disposeCts.IsCancellationRequested) return;
            _ui.Post(UiMessageTypes.SessionModeResult, result, UiDelivery.State);
            RequestInfoRefresh();
        }

        // The engine owns restoration after an admitted agent turn, including background work and Stop.
        // A rejected or entirely local command has no such terminal event. Undo it on the same command queue.
        private async Task SendOneShotAsync(ChatSendPayload send, long generation, string? session, bool wasBusy)
        {
            bool invalid;
            lock (_stateLock)
                invalid = wasBusy || ModeBusyLocked() || generation != _chatStopGeneration ||
                    (_acpMode ?? _info.Mode)?.Mode != "persistent" || _oneShotRestore != send.RestoreMode;
            var accepted = false;
            try
            {
                if (invalid || RelayTarget(send) != null || !string.IsNullOrWhiteSpace(send.AgentInstance))
                {
                    _ui.Post(UiMessageTypes.Error, new UiErrorInfo { Code = "queue_rejected", ClientMessageId = send.ClientMessageId,
                        Message = PompLanguage.Pick("현재 대화가 유휴 상태이고 Persistent가 활성화되어 있어야 해요.", "A Persistent task needs an idle, active Persistent conversation.") }, UiDelivery.State);
                    return;
                }
                accepted = await HandleChatSendAsync(send, generation, expectedSession: session, bypassQueue: true).ConfigureAwait(false);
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
            OmpConnection? connection;
            CancellationToken epoch;
            long revision;
            SessionModePayload restore;
            lock (_stateLock)
            {
                connection = _epochConnection;
                epoch = _epoch.Token;
                revision = _modeRevision;
                if (_oneShotRestore == null || connection == null || epoch.IsCancellationRequested || _info.Mode?.Mode != "persistent") return;
                var maxUltraWorkers = ModePolicy.MaxUltraWorkers;
                restore = new SessionModePayload
                {
                    Mode = _oneShotRestore, UltraWorker = _info.Mode.UltraWorker, UltraThinking = _info.Mode.UltraThinking,
                    UltraWorkers = _oneShotRestore == "ultra"
                        ? UltraWorkersOrDefault(_restoreUltraWorkers, _info.Mode.UltraWorker, _info.Mode.UltraThinking, maxUltraWorkers)
                        : null,
                };
            }
            try
            {
                if (!NormalizeUltraWorkers(restore, acp: false, ModePolicy.MaxUltraWorkers)) throw new InvalidOperationException(ModeChangedMessage);
                await SetModeAsync(restore, connection, revision, epoch).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (epoch.IsCancellationRequested) { }
            catch (Exception ex) { PostNotice("error", PompLanguage.Pick("이전 모드를 복원하지 못했어요: ", "Could not restore the previous mode: ") + ex.Message); }
            RequestInfoRefresh();
        }
    }
}
