using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Adapters;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        private string _recoveryStatus = "ready";
        private string? _recoveryFile;
        private string? _recoverySession;
        // The model and thinking level in force for the conversation being recovered: the new engine gets them back explicitly.
        private ModelInfoPayload? _recoveryModel;
        private string? _recoveryThinking;
        /// <summary>Wait until the newly launched engine has established its tab's conversation and replayed its history.</summary>
        internal async Task WaitForConversationAsync(CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _disposeCts.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(100));
            while (true)
            {
                lock (_stateLock)
                {
                    if (_recoveryStatus == "failed") throw new InvalidOperationException(_info.RecoveryMessage ?? "Conversation recovery failed.");
                    // ApplyState receives the engine ID before it finishes binding the tab and its session context.
                    if (_recoveryStatus == "ready" && !_sessionSwitchUncertain && _managedInitialTranscriptReady &&
                        !string.IsNullOrEmpty(_info.SessionId) && _partnerSession == _info.SessionId) return;
                }
                // The host's own state, not the bridge's: a failure that is answered with a second start is known together with it.
                lock (_stateLock)
                    if (_relaunch == null && _bridgeState.State is BridgeState.Failed or BridgeState.Stopped)
                        throw new InvalidOperationException("The conversation engine did not start.");
                await Task.Delay(30, timeout.Token).ConfigureAwait(false);
            }
        }
        private string _recoveryRoot = "";

        /// <summary>How long recovery (and a session switch check) waits for the engine to settle before it judges, and how often it looks again.</summary>
        private static readonly TimeSpan RecoverySettleTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan RecoverySettlePoll = TimeSpan.FromSeconds(1);
        private TaskCompletionSource<bool> _settledSignal = NewSettledSignal();

        private static TaskCompletionSource<bool> NewSettledSignal() => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Wakes a recovery that waits for the engine to settle (omp sent session_settled).</summary>
        private void SignalSessionSettled() => Interlocked.Exchange(ref _settledSignal, NewSettledSignal()).TrySetResult(true);

        /// <summary>
        /// The engine state once it is settled. omp reports isSettled only when no run is live or admitted, nothing is queued and no
        /// background work can wake the session, which a just-started engine often is not yet. omp sends session_settled only after
        /// agent activity, so the state is also read again every second. After the timeout the last state is returned as it is.
        /// </summary>
        private async Task<JObject> WaitForSettledStateAsync(OmpConnection connection, JObject state, CancellationToken token, string purpose = "Conversation recovery", TimeSpan? limit = null)
        {
            if (state.GetBool("isSettled") == true) return state;
            var started = DateTime.UtcNow; var deadline = started + (limit ?? RecoverySettleTimeout);
            while (state.GetBool("isSettled") != true && DateTime.UtcNow < deadline)
            {
                var signal = Volatile.Read(ref _settledSignal).Task;
                var wait = deadline - DateTime.UtcNow;
                if (wait > RecoverySettlePoll) wait = RecoverySettlePoll;
                if (wait > TimeSpan.Zero) await Task.WhenAny(signal, Task.Delay(wait, token)).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var reply = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                if (!reply.Success || reply.Data is not JObject next) throw new InvalidOperationException("Could not read the active conversation.");
                state = next;
            }
            var waited = (long)(DateTime.UtcNow - started).TotalMilliseconds;
            if (state.GetBool("isSettled") == true) _logger.Debug($"{purpose} waited {waited} ms for the engine to settle.");
            else _logger.Debug($"The engine did not settle within {waited} ms ({purpose}).");
            return state;
        }

        private void BeginSessionRecoveryLocked()
        {
            if (!string.Equals(NormalizePath(_workingDirectory), NormalizePath(_recoveryRoot), StringComparison.OrdinalIgnoreCase))
            {
                _recoveryFile = null; _recoverySession = null; _recoveryModel = null; _recoveryThinking = null;
            }
            if (_recoveryStatus == "ready" && string.Equals(NormalizePath(_workingDirectory), NormalizePath(_sessionFolderRoot), StringComparison.OrdinalIgnoreCase))
            {
                _recoveryFile = _sessionFile; _recoverySession = _info.SessionId;
                _recoveryModel = _info.Model; _recoveryThinking = OrdinaryThinkingLocked;
            }
            _hostThinkingBefore = _hostThinkingApplied = null;
            _recoveryRoot = _workingDirectory;
            _recoveryStatus = "restoring";
            _sessionSwitchUncertain = true;
            _info = CloneInfo(_info);
            _info.Mode = null;
            _offerPersistent = false;
            _modeRevision++;
            _info.RecoveryStatus = "restoring"; _info.RecoveryMessage = null;
        }

        /// <summary>False when <paramref name="currentLocked"/> no longer holds. Never call this while holding the state lock.</summary>
        private bool PublishRecovery(string status, string? message = null, Func<bool>? currentLocked = null)
        {
            SessionInfoPayload info;
            lock (_stateLock)
            {
                if (currentLocked != null && !currentLocked()) return false;
                _recoveryStatus = status;
                info = CloneInfo(_info);
                info.RecoveryStatus = status; info.RecoveryMessage = message;
                _info = info; _infoJson = "";
            }
            PostSessionInfo(info);
            return true;
        }

        /// <summary>
        /// The engine this recovery waited for is not coming (it gave up or was stopped): the recovery ends as failed instead of running on
        /// for good. The next start begins a new one for the same conversation.
        /// </summary>
        private void EndUnstartedRecovery(BridgeStatePayload state) =>
            PublishRecovery("failed", PompLanguage.Pick("연결되지 않아 이전 대화를 확인하지 못했어요. 기록은 유지했습니다.", "Not connected, so the previous conversation could not be confirmed. Its displayed history was kept."),
                () => _recoveryStatus == "restoring" && ReferenceEquals(_bridgeState, state));

        private async Task RecoverSessionAsync()
        {
            OmpConnection? connection; CancellationToken token; string root; string? path, id;
            ModelInfoPayload? model; string? thinking;
            bool restoreInitial, modelSettingChanged, thinkingSettingChanged; long launchSerial;
            lock (_stateLock)
            {
                connection = _epochConnection; token = _epoch.Token; root = _recoveryRoot;
                path = _recoveryFile; id = _recoverySession; model = _recoveryModel; thinking = _recoveryThinking;
                restoreInitial = !_managedInitialTranscriptReady;
                modelSettingChanged = _modelSettingChanged; thinkingSettingChanged = _thinkingSettingChanged; launchSerial = _launchSerial;
                if (connection == null || _bridge.State != BridgeState.Running || _recoveryStatus == "ready") return;
                _sessionSwitchUncertain = true;
            }
            if (!PublishRecovery("restoring", currentLocked: () => !token.IsCancellationRequested && ReferenceEquals(connection, _epochConnection) && root == _workingDirectory)) return;
            try
            {
                var reply = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                if (!reply.Success || reply.Data is not JObject state) throw new InvalidOperationException("Could not read the active conversation.");
                // Judge only a settled engine: right after a start it may still be draining queued or background work.
                state = await WaitForSettledStateAsync(connection, state, token).ConfigureAwait(false);
                if (state.GetBool("isSettled") != true) throw new InvalidOperationException("The conversation is not settled yet.");
                // The engine was restarted because the Model or Thinking level setting changed: what it started with is what the user
                // asked for, so that (not the conversation's earlier choice) is applied again after the conversation is restored.
                if (modelSettingChanged)
                {
                    var launched = state.GetObject("model");
                    var provider = launched?.GetString("provider"); var modelId = launched?.GetString("id");
                    model = string.IsNullOrEmpty(provider) || string.IsNullOrEmpty(modelId) ? null : new ModelInfoPayload { Provider = provider!, Id = modelId! };
                }
                if (thinkingSettingChanged) thinking = SelectedThinking(state);
                if (restoreInitial && id != null && path == null)
                    path = await Task.Run(() => new RecentSessionStore(_environment.DataDirectory, root).FindConversationFile(id), token).ConfigureAwait(false);
                var unsaved = false;
                if (!string.IsNullOrEmpty(id) && (state.GetString("sessionId") != id || (!string.IsNullOrEmpty(path) && !SameSessionPath(state.GetString("sessionFile"), path))))
                {
                    // A lazy conversation with no journal has nothing to restore. A journal that was found but then disappeared
                    // during this launch is different: fail recovery rather than substituting the new engine's conversation.
                    unsaved = string.IsNullOrEmpty(path) || !await Task.Run(() => { ProjectData.CheckDirectPath(path!); return File.Exists(path); }, token).ConfigureAwait(false);
                    if (unsaved && restoreInitial && path != null) throw new FileNotFoundException("The previous conversation file is unavailable.");
                }
                if (unsaved)
                {
                    id = null; path = null;
                    PostNotice("info", PompLanguage.Pick("이전 대화의 세션 파일이 없어 새 대화로 이어가요.", "The previous conversation has no session file; it continues as a new one."));
                }
                else if (!string.IsNullOrEmpty(id) && (state.GetString("sessionId") != id || (!string.IsNullOrEmpty(path) && !SameSessionPath(state.GetString("sessionFile"), path))))
                {
                    if (state.GetBool("isStreaming") == true || state.GetBool("hasPendingAsyncWork") == true || _ui.PendingRequestCount > 0)
                        throw new InvalidOperationException("The conversation is not idle; the previous conversation cannot be restored safely.");
                    ProjectData.CheckDirectPath(path!);
                    var switched = await SwitchSessionAsync(connection, path!, token).ConfigureAwait(false);
                    if (!switched.Success || switched.Data.GetBool("cancelled") == true) throw new InvalidOperationException("The previous conversation could not be restored." + (switched.Error != null ? " " + switched.Error : ""));
                    reply = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                    if (!reply.Success || reply.Data is not JObject restored) throw new InvalidOperationException("Could not confirm the restored conversation.");
                    state = await WaitForSettledStateAsync(connection, restored, token).ConfigureAwait(false);
                }
                if (state.GetBool("isSettled") != true) throw new InvalidOperationException("The conversation is not settled yet.");
                if (string.IsNullOrEmpty(state.GetString("sessionId")) || (!string.IsNullOrEmpty(id) && (state.GetString("sessionId") != id || (!string.IsNullOrEmpty(path) && !SameSessionPath(state.GetString("sessionFile"), path)))))
                    throw new InvalidOperationException("The requested conversation was not confirmed.");
                // Also restore picker choices when the new engine already opened the right conversation.
                state = await RestoreModelAsync(connection, state, model, thinking, token).ConfigureAwait(false);
                if (state.GetBool("isSettled") != true) throw new InvalidOperationException("The conversation is not settled yet.");
                if (string.IsNullOrEmpty(state.GetString("sessionId")) || (!string.IsNullOrEmpty(id) && (state.GetString("sessionId") != id || (!string.IsNullOrEmpty(path) && !SameSessionPath(state.GetString("sessionFile"), path)))))
                    throw new InvalidOperationException("The requested conversation was not confirmed.");
                token.ThrowIfCancellationRequested();
                lock (_stateLock)
                {
                    if (!ReferenceEquals(connection, _epochConnection) || root != _workingDirectory) throw new OperationCanceledException(token);
                    if (restoreInitial && unsaved) _managedInitialSession = null; // Assign the unsaved tab's partner to its successor.
                    else if (restoreInitial) _newConversationPartner = null; // A restored partner retains its model, permissions and tab position.
                }
                if (!ApplyState(state, acceptRecovery: true, currentLocked: () => !token.IsCancellationRequested && ReferenceEquals(connection, _epochConnection) && root == _workingDirectory,
                    confirmSession: true, newConversation: id == null && !unsaved))
                    throw new OperationCanceledException(token);
                // Applied: a later restart for another reason keeps the conversation's model and level again.
                if (modelSettingChanged || thinkingSettingChanged)
                    lock (_stateLock)
                        if (_launchSerial == launchSerial) { _modelSettingChanged = false; _thinkingSettingChanged = false; }
                if (restoreInitial)
                {
                    await RestoreTranscriptAsync(connection, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    lock (_stateLock)
                        if (ReferenceEquals(connection, _epochConnection) && root == _workingDirectory)
                            _managedInitialTranscriptReady = true;
                }
                PublishRestoredRelayStates();
                // The host transcript is deliberately retained, including tool output and interrupted turns.
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (PublishRecovery("failed", PompLanguage.Pick("이전 대화를 확인하지 못했어요. 기록은 유지했습니다.", "Could not confirm the previous conversation. Its displayed history was kept."),
                    () => ReferenceEquals(connection, _epochConnection) && root == _workingDirectory && !token.IsCancellationRequested))
                    _logger.Warn("Conversation recovery failed: " + ex.Message);
            }
        }

        /// <summary>
        /// The new engine starts on its launch model, and a conversation's session file may not name one (a new conversation's inherited
        /// model is never written): a model or thinking level chosen in the picker (not saved in the settings) would silently change with a
        /// restart. A no-op when the recovered conversation already has them.
        /// </summary>
        private async Task<JObject> RestoreModelAsync(OmpConnection connection, JObject state, ModelInfoPayload? model, string? thinking, CancellationToken token)
        {
            var changed = false;
            var current = state.GetObject("model");
            if (model != null && !string.IsNullOrEmpty(model.Provider) && !AcpCatalog.IsReserved(model.Provider) && !string.IsNullOrEmpty(model.Id)
                && (current?.GetString("provider") != model.Provider || current?.GetString("id") != model.Id))
            {
                var reply = await connection.SendCommandAsync(OmpCommands.SetModel(model.Provider, model.Id), TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
                if (reply.Success) changed = true;
                else _logger.Warn("Could not keep the conversation's model after the engine restarted: " + reply.Error);
            }
            if (!string.IsNullOrEmpty(thinking) && !string.Equals(SelectedThinking(state), thinking, StringComparison.Ordinal))
            {
                var reply = await connection.SendCommandAsync(OmpCommands.SetThinkingLevel(thinking!), TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                if (reply.Success) changed = true;
                else _logger.Warn("Could not keep the conversation's thinking level after the engine restarted: " + reply.Error);
            }
            if (!changed) return state;
            var refreshed = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
            return refreshed.Success && refreshed.Data is JObject next ? next : state;
        }

        /// <summary>The level chosen in the engine: "auto" stays "auto", not the level it last resolved to.</summary>
        private static string? SelectedThinking(JObject state) => state.GetString("configuredThinkingLevel") ?? state.GetString("thinkingLevel");

        private static bool SameSessionPath(string? first, string? second) => !string.IsNullOrEmpty(first) && !string.IsNullOrEmpty(second)
            && string.Equals(NormalizePath(first), NormalizePath(second), Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}
