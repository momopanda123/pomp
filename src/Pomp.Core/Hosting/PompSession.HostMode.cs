using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using Pomp.Json;
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.Hosting
{
    // Persistent and Ultra of a native omp chat: the host keeps the selection, the deadline and the token budget, and tells the
    // extension with /pomp-mode (extensions: current_time, sleep, delegation guidance). Everything here is under _stateLock.
    public sealed partial class PompSession
    {
        private const string ModeCommand = "pomp-mode";

        private sealed class HostRun
        {
            internal HostRun(TurnState turn, OmpConnection connection, long startedAt, long? deadline)
            {
                Turn = turn;
                Connection = connection;
                StartedAt = startedAt;
                Deadline = deadline;
            }

            internal readonly TurnState Turn;
            internal readonly OmpConnection Connection;
            internal readonly long StartedAt;
            internal readonly long? Deadline;
            internal long MainTokens, EngineTokens, LastPublishTick;
            internal string Phase = "running";
            /// <summary>"expired" or "limited": POMP stopped the run itself.</summary>
            internal string? Limit;
            internal string Outcome = "completed";
            internal Timer? Timer;
        }

        private PompModePayload? _hostMode, _hostRestore;
        private string? _hostModeSession, _hostModeModel;
        // While a run uses a level of its own: the conversation's level it replaced, kept until omp has that one again.
        private string? _hostThinkingBefore, _hostThinkingApplied;
        // The levels omp offers for the model ("persistent" among them: the provider's own Persistent); null when it lists none.
        private string[]? _hostThinkingLevels;
        private bool _hostModelWithoutTools;
        // What the extension saw omp send for the conversation's last request; null while nothing was observed.
        private (string Mode, string? Tier, string? Effort, string? Warning)? _hostSent;
        // omp's selected level ("auto" while its thinkingLevel is what that resolved to); null when the state carries none.
        private string? _configuredThinkingLevel;
        private string? SelectedThinkingLocked => _configuredThinkingLevel ?? _info.ThinkingLevel;
        // The agent tab whose role lacks `task` (read outside _stateLock, see RefreshPartnerDelegation); null otherwise.
        private string? _ultraDeniedAgent;
        private HostRun? _hostRun;
        // The mode the extension holds, as last sent: null for normal, empty while unknown. It forgets the mode on a session switch.
        private string? _hostModeSent = "";
        // The worker slots the delegate_task description of a connection names; its handshake registers the tool without any.
        // Read and written on the command queue only.
        private (OmpConnection Connection, string List)? _describedSlots;

        private bool HasEngineCommandLocked(string name) => _availableCommands.OfType<JObject>()
            .Any(command => (string?)command["name"] == name && (string?)command["source"] == "extension");

        private bool PersistentEndedLocked() => _hostMode is { HasPersistent: true, Phase: "expired" or "limited" };

        /// <summary>Offer the modes only after this engine reports the extension command.</summary>
        private bool HostModesAvailableLocked() =>
            _packageLoaded && !_hostModelWithoutTools && HasEngineCommandLocked(ModeCommand);

        /// <summary>The mode shown with an engine state: the conversation's selection (normal for a new one), null without a model.</summary>
        private PompModePayload? HostModeForStateLocked(string? session, ModelInfoPayload? model, JObject? state = null)
        {
            if (model == null || string.IsNullOrEmpty(session)) return null;
            _hostThinkingLevels = (state?["thinkingLevels"] as JArray)?.Values<string>().Select(level => level ?? "").ToArray();
            _hostModelWithoutTools = state.GetObject("model").GetBool("supportsTools") == false;
            var name = model.Provider + "/" + model.Id;
            if (_hostMode == null || _hostModeSession != session)
            {
                EndHostRunLocked();
                _hostMode = AcpMode();
                _hostModeSession = session;
                _hostRestore = null;
                _hostSent = null;
                _hostModeSent = "";
                // omp starts a new conversation with the level in use; an existing one comes with its own.
                if (state.GetLong("messageCount") != 0) _hostThinkingBefore = _hostThinkingApplied = null;
                // Also lets the extension put back a level that a run of this conversation left behind when it was cut off.
                _commands.Enqueue(FinishHostRunAsync);
            }
            else if (_hostModeModel != name)
            {
                _hostSent = null;
                // omp fits the run's level to the new model: that is still not the user's choice.
                if (_hostThinkingBefore != null) _hostThinkingApplied = SelectedThinkingLocked;
                // Another main model starts afresh, but keeps the Ultra worker rows.
                if (_hostRun == null)
                {
                    _hostMode = AcpModeForModel(_hostModelWithoutTools ? null : _hostMode);
                    if (_hostThinkingBefore != null) _commands.Enqueue(FinishHostRunAsync);
                }
            }
            // The extension was switched off after the selection: nothing follows it any more.
            if (!_packageLoaded && _hostMode.Mode != "normal")
            {
                _hostMode = AcpMode();
                _hostRestore = null;
            }
            _hostModeModel = name;
            return HostModeViewLocked();
        }

        private PompModePayload HostModeViewLocked()
        {
            var mode = _hostMode!;
            var run = _hostRun;
            var view = run == null
                ? AcpMode(from: mode, phase: mode.Phase ?? "ready", start: mode.StartedAt, tokens: mode.Tokens)
                : AcpMode(from: mode, phase: run.Limit ?? run.Phase, start: run.StartedAt, tokens: RunTokensLocked(run));
            view.PersistentAvailable = HostModesAvailableLocked();
            view.PersistentManaged = !NativePersistentLocked(view.PersistentThinking);
            view.UltraAvailable = CanUseHostUltraLocked();
            if (_hostSent is { } sent)
            {
                view.SentMode = sent.Mode;
                view.SentTier = sent.Tier;
                view.Effort = sent.Effort;
                view.Warning = sent.Warning;
            }
            if (run != null) view.Deadline = run.Deadline;
            else
            {
                view.TokenLimit = ModePolicy.TokenLimit;
                if (view.DurationMinutes > view.MaxMinutes) view.DurationMinutes = view.MaxMinutes;
                view.DefaultPersistent = view.Mode == "normal" && _offerPersistent && ModePolicy.DefaultPersistent;
            }
            return view;
        }

        /// <summary>
        /// The host's workers replace `task`: an agent whose role lacks it, or a tool selection of this conversation without it,
        /// keeps Ultra off.
        /// </summary>
        private bool CanUseHostUltraLocked()
        {
            if (!HostModesAvailableLocked()) return false;
            if (_epochConnection is not { } engine || !engine.SupportsHostTool(HostControlTools.DelegateTask) ||
                !engine.SupportsHostTool(HostControlTools.TaskStatus) || !engine.SupportsHostTool(HostControlTools.TaskCancel)) return false;
            if (_partner.Kind == "agent" && _ultraDeniedAgent == _partner.Id) return false;
            if (!_toolsView.Available || _toolsView.SessionId == null || _toolsView.SessionId != (_hostModeSession ?? _info.SessionId)) return true;
            foreach (var tool in _toolsView.Tools)
                if (tool.Name == "task") return tool.Active;
            return false;
        }

        /// <summary>The mode shown again when what decides the modes' availability changed; null when it did not.</summary>
        private SessionInfoPayload? PublishUltraAvailabilityLocked() =>
            _info.Mode is { } shown && (shown.UltraAvailable != CanUseHostUltraLocked() || shown.PersistentAvailable != HostModesAvailableLocked())
                ? PublishHostModeLocked() : null;

        /// <summary>Reads the agent tab's role outside the state lock (it is a file) and shows the mode again when that changes Ultra.</summary>
        private void RefreshPartnerDelegation()
        {
            string? agent;
            lock (_stateLock) agent = _partner.Kind == "agent" ? _partner.Id : null;
            var denied = false;
            if (agent != null)
            {
                try
                {
                    var role = GetAgentRoster().ListRoles().FirstOrDefault(r => r.Name == agent && !r.Shadowed && string.IsNullOrEmpty(r.Error));
                    // Bundled roles with Tools == "custom" (scout, reviewer, security-reviewer) have CustomToolNames == null and no `task`.
                    denied = role != null && (role.Tools == "readOnly" ||
                        (role.Tools == "custom" && (role.CustomToolNames == null || !role.CustomToolNames.Contains("task", StringComparer.OrdinalIgnoreCase))));
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException)
                {
                    _logger.Warn("Could not read the agent's tools: " + ex.Message);
                    denied = true;
                }
            }
            SessionInfoPayload? info;
            lock (_stateLock)
            {
                _ultraDeniedAgent = denied ? agent : null;
                info = PublishUltraAvailabilityLocked();
            }
            if (info != null) PostSessionInfo(info);
        }

        private static long RunTokensLocked(HostRun run) =>
            run.MainTokens + run.EngineTokens + run.Turn.Jobs.Values.Sum(job => job.BudgetTokens);

        /// <summary>Null while no mode is shown: the engine is gone or its model changed, and its next state brings the mode back.</summary>
        private SessionInfoPayload? PublishHostModeLocked() =>
            _info.Mode != null && _hostMode != null && _info.Model != null ? SetModeLocked(HostModeViewLocked()) : null;

        /// <summary>A changed policy (limits, workers, defaults) applies to the next selection shown.</summary>
        private void RefreshHostModePolicy()
        {
            SessionInfoPayload? info;
            lock (_stateLock) info = PublishHostModeLocked();
            if (info == null) return;
            PostSessionInfo(info);
            EnqueueHostModeSync();
        }

        private async Task SetHostModeAsync(SessionModePayload request, OmpConnection connection, SessionInfoPayload original, CancellationToken epoch)
        {
            if (request.HasUltra)
            {
                RefreshPartnerDelegation();
                lock (_stateLock) if (!CanUseHostUltraLocked()) throw new InvalidOperationException(ModeUnavailableMessage);
            }
            bool team;
            lock (_stateLock) team = _partner.Kind == "team";
            if (request.UltraWorkers != null && !team)
            {
                var roles = GetAgentRoster().ListRoles();
                foreach (var entry in request.UltraWorkers) ResolveHostWorker(entry.Worker, entry.Thinking, roles);
            }
            void CheckCurrentLocked()
            {
                if (epoch.IsCancellationRequested || !ReferenceEquals(connection, _epochConnection) || _sessionSwitchUncertain || _hostMode == null ||
                    _info.SessionId != original.SessionId || _info.Model?.Provider != original.Model?.Provider || _info.Model?.Id != original.Model?.Id)
                    throw new InvalidOperationException(ModeChangedMessage);
            }
            PompModePayload selected;
            lock (_stateLock)
            {
                CheckCurrentLocked();
                if (request.HasPersistent) CheckHostThinkingLocked(request.PersistentThinking);
                EndHostRunLocked();
                selected = AcpMode(request);
            }
            // A level of its own is set only while a run lasts, so a selection never changes the conversation's.
            await RestoreHostThinkingAsync(connection, epoch).ConfigureAwait(false);
            // The mode is shown only once the extension has taken it.
            await SyncHostModeAsync(connection, epoch, selected).ConfigureAwait(false);

            SessionInfoPayload info;
            lock (_stateLock)
            {
                CheckCurrentLocked();
                _hostRestore = request.RestoreMode == null ? null : _hostMode;
                _hostMode = selected;
                _offerPersistent = false;
                _oneShotRestore = request.RestoreMode;
                info = SetModeLocked(HostModeViewLocked());
            }
            PostSessionInfo(info);
        }

        /// <summary>A one-shot Persistent whose message was never sent: the selection before it comes back.</summary>
        private async Task RestoreHostModeAsync()
        {
            SessionInfoPayload? info;
            OmpConnection? connection;
            CancellationToken epoch;
            lock (_stateLock)
            {
                if (_oneShotRestore == null || _hostRestore == null || _hostRun != null) return;
                _hostMode = AcpMode(from: _hostRestore);
                _hostRestore = null;
                _oneShotRestore = null;
                info = PublishHostModeLocked();
                connection = _epochConnection;
                epoch = _epoch.Token;
            }
            if (info != null) PostSessionInfo(info);
            if (connection == null) return;
            await RestoreHostThinkingAsync(connection, epoch).ConfigureAwait(false);
            await SyncHostModeAsync(connection, epoch).ConfigureAwait(false);
        }

        // ---- the level of a Persistent run ---------------------------------------------------------------------------------

        /// <summary>
        /// Whether a run with this selector uses the provider's own Persistent, which omp offers as a level of the models that have it
        /// (Codex). A fixed level is an ordinary one under POMP's clock and limits.
        /// </summary>
        private bool NativePersistentLocked(string? selector) =>
            selector is null or "auto" && _hostThinkingLevels != null && _hostThinkingLevels.Contains("persistent");

        private void CheckHostThinkingLocked(string? selector)
        {
            // omp would quietly fit another level to the model.
            if (selector != null && !NativePersistentLocked(selector) && _hostThinkingLevels != null && !_hostThinkingLevels.Contains(selector))
                throw new InvalidOperationException(PompLanguage.Pick("지원하지 않는 추론 수준입니다.", "Unsupported thinking level."));
        }

        /// <summary>The conversation's own level, also while a run uses another one.</summary>
        private string? OrdinaryThinkingLocked =>
            _hostThinkingBefore != null && SelectedThinkingLocked == _hostThinkingApplied ? _hostThinkingBefore : SelectedThinkingLocked;

        /// <summary>Remembers the level a run is about to replace; returns the one to set, null when omp already has it.</summary>
        private string? ReplaceThinkingLocked(string? level)
        {
            var current = SelectedThinkingLocked;
            if (level == null || level == current) return null;
            // "inherit" is omp's selector for no level of the conversation's own.
            _hostThinkingBefore = current ?? "inherit";
            _hostThinkingApplied = level;
            return level;
        }

        /// <summary>Puts the conversation's level back after a run. It is forgotten only once omp has it, so a failure is tried again.</summary>
        private async Task RestoreHostThinkingAsync(OmpConnection connection, CancellationToken token)
        {
            string? before;
            lock (_stateLock)
            {
                before = _hostThinkingBefore;
                if (before == null) return;
                // A level the user picked meanwhile stays.
                if (SelectedThinkingLocked != _hostThinkingApplied && SelectedThinkingLocked != before)
                {
                    _hostThinkingBefore = _hostThinkingApplied = null;
                    return;
                }
            }
            await SetHostThinkingAsync(connection, before, token).ConfigureAwait(false);
            lock (_stateLock) _hostThinkingBefore = _hostThinkingApplied = null;
        }

        private async Task SetHostThinkingAsync(OmpConnection connection, string level, CancellationToken token)
        {
            var response = await connection.SendCommandAsync(OmpCommands.SetThinkingLevel(level), TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
            if (!response.Success)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(response.Error)
                    ? PompLanguage.Pick("추론 모드를 바꾸지 못했어요.", "Could not change the reasoning mode.") : StripTerminalEscapes(response.Error!));
            // omp has the level now. The next run reads it here and must not wait for get_state to echo it: a queued
            // Persistent message would see the level of the run before and leave the engine on the restored one.
            SessionInfoPayload? info = null;
            lock (_stateLock)
                if (ReferenceEquals(connection, _epochConnection))
                {
                    _configuredThinkingLevel = level;
                    // These are only selections: the next get_state reports what omp resolved them to.
                    if (level is not ("auto" or "inherit") && _info.ThinkingLevel != level)
                    {
                        info = CloneInfo(_info);
                        info.ThinkingLevel = level;
                        _info = info;
                        _infoJson = PompJson.Serialize(info);
                    }
                }
            if (info != null)
            {
                PostSessionInfo(info);
                // The echo no longer differs, so it cannot tell the setup page.
                Task.Run(() => _providerSetup.SessionInfoChanged(false)).Forget(_logger, "provider session refresh");
            }
            RequestInfoRefresh();
        }

        // ---- one run -------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Before a native prompt goes out: the extension gets the conversation's mode again, and a Persistent or Ultra run starts. The
        /// prompt is not sent when that fails, so a mode is never shown that the engine does not follow.
        /// </summary>
        private async Task BeginHostRunAsync(TurnState turn, OmpConnection connection, CancellationToken token)
        {
            // Only when the end of the last run could not.
            await RestoreHostThinkingAsync(connection, token).ConfigureAwait(false);
            string? level = null;
            SessionInfoPayload? info = null;
            lock (_stateLock)
            {
                // A turn that ended meanwhile (Stop, a lost connection) would never end its run.
                if (_hostMode == null || !ReferenceEquals(connection, _epochConnection) || !_turns.ContainsKey(turn.PromptId)) return;
                if (_hostMode.Mode != "normal")
                {
                    EndHostRunLocked();
                    // The limits in force now, not those of the selection: the timer, the extension and the page all follow this one.
                    var mode = _hostMode = HostModeViewLocked();
                    var persistent = mode.HasPersistent;
                    if (persistent) CheckHostThinkingLocked(mode.PersistentThinking);
                    var start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var run = _hostRun = new HostRun(turn, connection, start, persistent ? start + mode.DurationMinutes!.Value * 60000L : (long?)null);
                    if (run.Deadline != null) ArmHostDeadlineLocked(run);
                    _hostSent = null;
                    if (persistent) level = ReplaceThinkingLocked(NativePersistentLocked(mode.PersistentThinking) ? "persistent" : mode.PersistentThinking);
                    info = SetModeLocked(HostModeViewLocked());
                }
            }
            if (info != null) PostSessionInfo(info);
            // First the extension, which notes the conversation's level in case this process does not live to restore it.
            await SyncHostModeAsync(connection, token, starting: info != null).ConfigureAwait(false);
            if (level != null) await SetHostThinkingAsync(connection, level, token).ConfigureAwait(false);
        }

        private void EndHostRunLocked()
        {
            if (_hostRun is not { } run) return;
            run.Timer?.Dispose();
            run.Phase = run.Outcome;
            if (_hostMode != null) _hostMode = HostModeViewLocked();
            _hostRun = null;
        }

        /// <summary>No turn is open and the engine has settled (or the turn failed): the run is over.</summary>
        private void SettleHostRun()
        {
            SessionInfoPayload? info;
            bool finish;
            lock (_stateLock)
            {
                if (_hostRun == null || _turns.Count != 0) return;
                EndHostRunLocked();
                if (_hostRestore != null)
                {
                    _hostMode = AcpMode(from: _hostRestore);
                    _hostRestore = null;
                    _oneShotRestore = null;
                }
                info = PublishHostModeLocked();
                finish = _hostThinkingBefore != null || _hostModeSent != null;
            }
            if (info != null) PostSessionInfo(info);
            // On the command queue, ahead of the next queued message.
            if (finish) _commands.Enqueue(FinishHostRunAsync);
        }

        private async Task FinishHostRunAsync()
        {
            OmpConnection? connection;
            CancellationToken epoch;
            lock (_stateLock)
            {
                if (_hostRun != null) return;
                connection = _epochConnection;
                epoch = _epoch.Token;
            }
            if (connection == null || connection.IsClosed) return;
            try { await RestoreHostThinkingAsync(connection, epoch).ConfigureAwait(false); }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { _logger.Warn("Could not restore the thinking level: " + ex.Message); }
            await SyncIdleHostModeAsync().ConfigureAwait(false);
        }

        private void ObserveHostMainTokens(OmpConnection? origin, long tokens)
        {
            HostRun run;
            lock (_stateLock)
            {
                if (tokens <= 0 || _hostRun is not { } active || origin != null && !ReferenceEquals(origin, active.Connection)) return;
                run = active;
                run.MainTokens += tokens;
            }
            ObserveHostRunTokens(run, publishNow: true);
        }

        /// <summary>omp's own subagents report their tokens through the background list, which has its own lock.</summary>
        private void ObserveHostEngineTokens()
        {
            HostRun run;
            HashSet<string> own;
            lock (_stateLock)
            {
                if (_hostRun is not { } active) return;
                run = active;
                own = new HashSet<string>(run.Turn.Jobs.Keys, StringComparer.Ordinal);
            }
            long total = 0;
            if (_backgroundAgents.View()["jobs"] is JArray jobs)
                foreach (var job in jobs)
                    if (job.GetString("promptId") == run.Turn.PromptId && job.GetString("id") is string id && !own.Contains(id) &&
                        job.GetObject("progress").GetLong("tokens") is long tokens && tokens > 0) total += tokens;
            lock (_stateLock)
            {
                if (run != _hostRun || total <= run.EngineTokens) return;
                run.EngineTokens = total;
            }
            ObserveHostRunTokens(run, publishNow: true);
        }

        private void ObserveHostRunTokens(HostRun run, bool publishNow)
        {
            SessionInfoPayload? info = null;
            bool limited;
            lock (_stateLock)
            {
                if (run != _hostRun || run.Limit != null) return;
                limited = _hostMode is { HasPersistent: true, TokenLimit: > 0 } mode && RunTokensLocked(run) >= mode.TokenLimit;
                var now = Stopwatch.GetTimestamp();
                if (!limited && (publishNow || now - run.LastPublishTick >= Stopwatch.Frequency))
                {
                    run.LastPublishTick = now;
                    info = PublishHostModeLocked();
                }
            }
            if (limited) StopHostRun(run, "limited");
            else if (info != null) PostSessionInfo(info);
        }

        private void ArmHostDeadlineLocked(HostRun run)
        {
            run.Timer?.Dispose();
            var remaining = Math.Max(0, run.Deadline!.Value - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            run.Timer = new Timer(_ => OnHostDeadline(run), null, Math.Min(remaining, AcpDeadlineMaxStepMs), Timeout.Infinite);
        }

        private void OnHostDeadline(HostRun run)
        {
            lock (_stateLock)
            {
                if (run != _hostRun || run.Limit != null) return;
                if (run.Deadline > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) { ArmHostDeadlineLocked(run); return; }
            }
            StopHostRun(run, "expired");
        }

        /// <summary>The time or token budget is used up: stop the engine and every worker of the run.</summary>
        private void StopHostRun(HostRun run, string reason)
        {
            SessionInfoPayload? info;
            lock (_stateLock)
            {
                if (run != _hostRun || run.Limit != null) return;
                run.Limit = reason;
                run.Timer?.Dispose();
                foreach (var turn in _turns.Values)
                {
                    turn.StopRequested = true;
                    RequestJobsStopLocked(turn);
                }
                RequestJobsStopLocked(run.Turn);
                info = PublishHostModeLocked();
            }
            if (info != null) PostSessionInfo(info);
            _logger.Info("Stopping the managed run: " + reason + ".");
            CancelPendingOmpRequests();
            AbortHostRunAsync(run).Forget(_logger, "stop the managed run");
        }

        private static readonly TimeSpan HostAbortRetry = TimeSpan.FromSeconds(5);

        private async Task AbortHostRunAsync(HostRun run)
        {
            // The budget stays used up: keep files protected between attempts as well.
            FinishWriteStop(run.Connection, _writeHolds.Begin(run.Connection));
            while (!await AbortEngineAsync(run.Connection, _disposeCts.Token).ConfigureAwait(false))
            {
                await Task.Delay(HostAbortRetry, _disposeCts.Token).ConfigureAwait(false);
                lock (_stateLock) if (run != _hostRun || run.Connection.IsClosed) return;
            }
        }

        private const string SentNotice = "pomp-mode-sent:";

        /// <summary>The extension's notices about the mode: resting in a sleep, and what a request to the model really carried.</summary>
        private bool HandleHostRestingNotification(string? message, OmpConnection? origin)
        {
            if (message?.StartsWith(SentNotice, StringComparison.Ordinal) == true)
            {
                try { ObserveHostRequest(JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(message.Substring(SentNotice.Length)))), origin); }
                catch (Exception ex) when (ex is FormatException or JsonException) { _logger.Debug("Ignored a malformed request notice: " + ex.Message); }
                return true;
            }
            if (message is not ("pomp-mode-resting:1" or "pomp-mode-resting:0")) return false;
            SessionInfoPayload? info = null;
            lock (_stateLock)
                if (_hostRun is { Limit: null } run && ReferenceEquals(origin, run.Connection) && _hostMode?.HasPersistent == true)
                {
                    run.Phase = message == "pomp-mode-resting:1" ? "resting" : "running";
                    info = PublishHostModeLocked();
                }
            if (info != null) PostSessionInfo(info);
            return true;
        }

        private void ObserveHostRequest(JObject request, OmpConnection? origin)
        {
            var mode = request.GetString("mode");
            if (mode is not ("normal" or "persistent")) return;
            SessionInfoPayload? info;
            lock (_stateLock)
            {
                if (!ReferenceEquals(origin, _epochConnection) || _info.Model == null ||
                    request.GetString("provider") != _info.Model.Provider || request.GetString("model") != _info.Model.Id) return;
                var tier = request.GetString("tier");
                var fast = tier is "priority" or "ultrafast";
                var selected = _info.FastMode?.Enabled == true;
                _hostSent = (mode, tier, request.GetString("effort"), fast == selected ? null : "Fast selection differs from the outgoing service tier.");
                info = PublishHostModeLocked();
            }
            if (info != null) PostSessionInfo(info);
        }

        // ---- /pomp-mode ----------------------------------------------------------------------------------------------------

        private JObject HostModeCommandLocked(PompModePayload mode)
        {
            var payload = new JObject
            {
                ["mode"] = mode.Mode, ["provider"] = _info.Model!.Provider, ["model"] = _info.Model.Id, ["inherit"] = ModePolicy.Inherit,
            };
            if (mode.HasPersistent)
            {
                payload["clock"] = "pomp";
                if (_hostRun?.Deadline is long deadline) payload["deadline"] = deadline;
                if (_hostRun != null && _hostThinkingBefore != null)
                {
                    payload["thinking"] = _hostThinkingApplied;
                    payload["thinkingBefore"] = _hostThinkingBefore;
                }
            }
            if (mode.HasUltra && mode.UltraWorkers is { } workers)
            {
                if (mode.UltraWorker != null) payload["ultraWorker"] = mode.UltraWorker;
                payload["ultraWorkers"] = new JArray(workers.Select(worker =>
                {
                    var row = new JObject();
                    if (worker.Worker != null) row["worker"] = worker.Worker;
                    if (worker.Thinking != null) row["thinking"] = worker.Thinking;
                    return row;
                }));
            }
            return payload;
        }

        /// <summary>
        /// Tells the extension a mode (default: the current selection), and throws when it did not take it. Callers run on the command
        /// queue, so the last one sent is the newest.
        /// </summary>
        /// <param name="starting">Send it even when unchanged: nothing tells the host that the extension dropped it (/clear does).</param>
        private async Task SyncHostModeAsync(OmpConnection connection, CancellationToken token, PompModePayload? selection = null, bool starting = false)
        {
            bool normal;
            string json;
            List<UltraWorkerEntry>? slots;
            lock (_stateLock)
            {
                if (!ReferenceEquals(connection, _epochConnection) || _hostMode == null || _info.Model == null) return;
                var mode = selection ?? HostModeViewLocked();
                normal = mode.Mode == "normal";
                slots = mode.HasUltra ? mode.UltraWorkers : null;
                json = HostModeCommandLocked(mode).ToString(Formatting.None);
                // Without the extension there is nothing that could still follow another mode.
                if (normal ? _hostModeSent == null || !HasEngineCommandLocked(ModeCommand) : !starting && _hostModeSent == json) return;
            }
            if (!normal)
            {
                // The host's own list may not be read yet, right after a start.
                var commands = await connection.SendCommandAsync(new JObject { ["type"] = OmpCommandTypes.GetAvailableCommands },
                    _options.Bridge.DefaultCommandTimeout, token).ConfigureAwait(false);
                if (!HasExtensionCommand(commands, ModeCommand)) throw new InvalidOperationException(ModeUnavailableMessage);
            }
            if (slots != null) await DescribeWorkerSlotsAsync(connection, slots, token).ConfigureAwait(false);
            // Until the answer nobody knows which mode the extension follows.
            lock (_stateLock) if (ReferenceEquals(connection, _epochConnection)) _hostModeSent = "";
            var response = await connection.SendCommandAsync(OmpCommands.Prompt("/" + ModeCommand + " " + Convert.ToBase64String(Encoding.UTF8.GetBytes(json))),
                _options.PromptTimeout, token).ConfigureAwait(false);
            if (!response.Success)
                throw new InvalidOperationException(PompLanguage.Pick("추론 모드를 바꾸지 못했어요.", "Could not change the reasoning mode.") +
                    (string.IsNullOrWhiteSpace(response.Error) ? "" : " " + StripTerminalEscapes(response.Error!)));
            lock (_stateLock) if (ReferenceEquals(connection, _epochConnection)) _hostModeSent = normal ? null : json;
        }

        /// <summary>Re-sends the host's tools so that delegate_task names the slots in force; omp keeps which of them are switched on.</summary>
        private async Task DescribeWorkerSlotsAsync(OmpConnection connection, IReadOnlyList<UltraWorkerEntry> slots, CancellationToken token)
        {
            var list = HostControlTools.SlotList(slots);
            if (_describedSlots is { } described && ReferenceEquals(described.Connection, connection) && described.List == list) return;
            var tools = _registry.GetDefinitions().Concat(HostControlTools.NativeDefinitions(_environment is IDesktopControl, slots)).ToList();
            var response = await connection.SendCommandAsync(OmpCommands.SetHostTools(tools), _options.Bridge.DefaultCommandTimeout, token).ConfigureAwait(false);
            if (!response.Success)
                throw new InvalidOperationException(PompLanguage.Pick("추론 모드를 바꾸지 못했어요.", "Could not change the reasoning mode.") +
                    (string.IsNullOrWhiteSpace(response.Error) ? "" : " " + StripTerminalEscapes(response.Error!)));
            _describedSlots = (connection, list);
        }

        /// <summary>Between messages a failure is only logged: the next message sends the mode again, and is refused when that fails too.</summary>
        private async Task SyncIdleHostModeAsync()
        {
            OmpConnection? connection;
            CancellationToken epoch;
            lock (_stateLock)
            {
                // A recovery still switches to the conversation, which would drop the mode again.
                if (_recoveryStatus != "ready") return;
                connection = _epochConnection;
                epoch = _epoch.Token;
            }
            if (connection == null || connection.IsClosed) return;
            try { await SyncHostModeAsync(connection, epoch).ConfigureAwait(false); }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { _logger.Warn("Could not set the POMP mode in the engine: " + ex.Message); }
        }

        private void EnqueueHostModeSync()
        {
            SessionInfoPayload? info;
            bool known;
            lock (_stateLock)
            {
                info = PublishUltraAvailabilityLocked();
                known = HasEngineCommandLocked(ModeCommand);
            }
            if (info != null) PostSessionInfo(info);
            if (known) _commands.Enqueue(SyncIdleHostModeAsync);
        }
    }
}
