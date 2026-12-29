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
using Pomp.Features;
using Pomp.Internal;
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        // The native conversation owns its journal and jobs. Only its displayed model and the recipient of
        // ordinary chat input change; native get_state, model recovery and worker selection stay truthful.
        private string? _acpBoundSession;
        private (string? Owner, string? Id, string? Model, ContextUsagePayload? Usage) _acpResume;
        // The last exchange a CLI session was sent. What this conversation holds after it is news to that session.
        private (string? Client, string? Exchange) _acpKnown;
        private ModelInfoPayload? _acpDisplayModel;
        private ContextUsagePayload? _acpDisplayUsage;
        private string? _acpDisplayThinking;
        // Counts sign-outs, also those of other tabs. A CLI opened before one must not become this conversation's model after it.
        private long _acpSignOuts;
        // A native tab keeps showing its ACP selection until DisconnectAcp finishes releasing it.
        // Input received during that interval still belongs to the old sign-in.
        private long _acpBoundSignOuts;
        // A model choice that waits on the command queue: input submitted meanwhile is meant for the chosen model.
        private int _pendingModelSwitches;
        private bool _pendingModelAntigravity;

        /// <summary>
        /// The model an input was submitted for. Taken when the user (or an automation) asks, never when the input is dispatched:
        /// every send requires it, so nothing can pick up whichever model is selected by then.
        /// </summary>
        private readonly struct Recipient
        {
            public Recipient(bool antigravity, long signIn = 0, bool switching = false) { Antigravity = antigravity; SignIn = signIn; Switching = switching; }
            public readonly bool Antigravity;
            public readonly long SignIn;
            /// <summary>Submitted while the choice of this model was still waiting to be applied.</summary>
            public readonly bool Switching;
            public Recipient Settled => new Recipient(Antigravity, SignIn);
        }

        private Recipient RecipientLocked() => !IsAcp && _pendingModelSwitches > 0
            ? new Recipient(_pendingModelAntigravity, _acpSignOuts, switching: true)
            : CurrentRecipientLocked();

        /// <summary>The model selected now, whatever choice is still waiting: an event rule names no model of its own.</summary>
        private Recipient CurrentRecipientLocked() => IsAcp ? new Recipient(true, _acpSignOuts)
            : AcpSelected ? new Recipient(true, _acpBoundSignOuts) : default;

        /// <summary>Why an input can no longer go to the model it was submitted for, or null.</summary>
        private string? LostRecipientLocked(Recipient recipient)
        {
            if (recipient.Antigravity)
                return recipient.SignIn != _acpSignOuts ? AcpSignedOut : IsAcp || AcpSelected ? null : ModeChangedMessage;
            return IsAcp || AcpSelected ? ModeChangedMessage : null;
        }
        // Cancelled by the next sign-out, which ends the workers of a native tab: its epoch belongs to omp and goes on. Replaced under
        // _stateLock, so an earlier sign-in's work is out of date at once. Never disposed: that work can still link to it.
        private CancellationTokenSource _acpSignedIn = new CancellationTokenSource();
        private static string AcpSignedOut => PompLanguage.Pick(
            "Antigravity 연결이 끊어졌어요. 사용할 모델을 다시 선택해 주세요.", "Antigravity disconnected. Select a model again.");
        private bool AcpSelected { get { lock (_stateLock) return _acpBoundSession != null && _acpBoundSession == _info.SessionId && _acpDisplayModel != null; } }

        private SessionInfoPayload DisplayInfoLocked(SessionInfoPayload native)
        {
            if (!IsAcp && (_acpDisplayModel == null || native.SessionId != _acpBoundSession)) return native;
            var display = CloneInfo(native);
            display.Mode = _acpMode;
            display.FastMode = null;
            if (!IsAcp)
            {
                display.Model = _acpDisplayModel;
                display.ThinkingLevel = _acpDisplayThinking;
                display.ContextUsage = _acpDisplayUsage;
            }
            return display;
        }

        private AgentRole SelectedAcpPartner()
        {
            string? name;
            lock (_stateLock)
            {
                if (_partner.Kind != "agent") throw new ProviderSetupException(PompLanguage.Pick(
                    "팀에서는 에이전트별로 모델을 지정해 주세요.", "Choose a model for each agent in the team."));
                name = _partner.Id;
            }
            return SelectedAcpPartner(name);
        }

        private AgentRole SelectedAcpPartner(string? name)
        {
            var role = GetAgentRoster().ListRoles().FirstOrDefault(r => !r.Shadowed && r.Name == name && string.IsNullOrEmpty(r.Error));
            if (role == null) throw new ProviderSetupException(RoleChanged);
            return role;
        }

        private async Task ConnectAcpAsync(CancellationToken token)
        {
            string root; bool standalone; long signOuts;
            lock (_stateLock)
            {
                signOuts = _acpSignOuts;
                root = _workingDirectory.Length > 0 ? _workingDirectory : _recoveryRoot;
                standalone = !IsAcp && _bridgeState.Reason == BridgeFailureReasons.SetupRequired && string.IsNullOrEmpty(_info.SessionId);
                if (_unattended || root.Length == 0) throw new ProviderSetupException(AcpLocalOnly);
            }
            RequireAcpWorkspace(root);
            if (standalone || (IsAcp && _acpClient == null))
            {
                // No native model has ever opened this conversation. Reuse the same unstarted host instead
                // of opening another tab or starting an omp login helper with Antigravity credentials.
                IsAcp = true;
                await StartAcpAsync(true, token, login: true).ConfigureAwait(false);
                if (_acpClient == null) throw new ProviderSetupException(CurrentBridgeState().Message ?? AcpLocalOnly);
                return;
            }

            // Discovery alone must not select a model, start a turn, expose tools or retain a CLI process.
            using var client = new AcpClient(_options.AcpLauncher ?? _processLauncher, _logger, _options.AntigravityCliLocator);
            using var mcp = new AcpMcpServer(_registry, _dispatcher, _logger, _ => false, () => new CancellationToken(true));
            await client.OpenAsync(root, null, true, mcp, token).ConfigureAwait(false);
            var models = await client.ReadAllThinkingLevelsAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (ConversationRoot != root || WorkspaceSwitchBlock() != null) throw new ProviderSetupException(ModeChangedMessage);
            lock (_stateLock) if (signOuts != _acpSignOuts) throw new ProviderSetupException(AcpSignedOut);
            _options.AcpCatalog.Update(models);
        }

        private async Task SelectAcpModelAsync(string modelId, CancellationToken token)
        {
            await _acpStart.WaitAsync(token).ConfigureAwait(false);
            try
            {
                OmpConnection connection;
                string session, root; (string? Owner, string? Id, string? Model, ContextUsagePayload? Usage) resume; CancellationToken epoch;
                long revision, signOuts;
                PompModePayload selection;
                lock (_stateLock)
                {
                    if (IsAcp || _unattended || _epochConnection == null || string.IsNullOrEmpty(_info.SessionId))
                        throw new ProviderSetupException(AcpLocalOnly);
                    if (ModelSwitchBusyLocked() || _modeRequestPending) throw new ProviderSetupException(ModeBusyMessage);
                    if (_info.Mode?.HasPersistent == true) throw new ProviderSetupException(PompLanguage.Pick("Persistent 사용 중", "Persistent active"));
                    revision = _modeRevision;
                    signOuts = _acpSignOuts;
                    selection = AcpModeForModel(AcpSelected ? _acpMode : _info.Mode);
                    connection = _epochConnection;
                    session = _info.SessionId!; root = _workingDirectory; epoch = _epoch.Token;
                    resume = _acpResume.Owner == session ? _acpResume : default;
                }
                if (_partner.Kind == "team") AcpTeam(_partner.Id!);
                else SelectedAcpPartner();
                RequireAcpWorkspace(root);
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, epoch, _disposeCts.Token);
                var client = new AcpClient(_options.AcpLauncher ?? _processLauncher, _logger, _options.AntigravityCliLocator);
                var projection = new AcpProjection(this, client, replaying: false);
                client.Update += projection.Update;
                client.Permission = projection.RequestPermissionAsync;
                var mcp = AcpChatTools(client, root);
                try
                {
                    // Replay goes to the CLI only: POMP already has this conversation's bubbles.
                    await client.OpenAsync(root, resume.Id, false, mcp, lifetime.Token, resumeIfAvailable: true, extraMcpServers: AcpExternalMcpServers).ConfigureAwait(false);
                    await ConfigureAcpModelAsync(client, null, modelId, lifetime.Token).ConfigureAwait(false);
                    var resumed = resume.Id != null && client.SessionId == resume.Id;
                    if (resumed) client.ResumeContext(resume.Model, resume.Usage);
                    ValidateAcpUltraWorkers(client, selection.UltraWorkers);
                    var meter = new AcpMeter(client, mcp, PreviewAcpBrief(client, session, selection), replayed: false, resumed: resumed && resume.Usage != null);
                    lifetime.Token.ThrowIfCancellationRequested();
                    var history = await ReadAcpHistoryAsync(connection, session, lifetime.Token).ConfigureAwait(false);
                    await RevokeComputerForAcpAsync().ConfigureAwait(false);
                    lock (_stateLock)
                    {
                        lifetime.Token.ThrowIfCancellationRequested();
                        if (signOuts != _acpSignOuts) throw new ProviderSetupException(AcpSignedOut);
                        if (session != _info.SessionId || _acpClient != null || ModelSwitchBusyLocked() || _modeRequestPending ||
                            revision != _modeRevision || _info.Mode?.HasPersistent == true) throw new ProviderSetupException(ModeChangedMessage);
                        // Before the context is set: the first exchange binds the bubbles to this conversation, which clears it otherwise.
                        SetBubbleScopeLocked(session);
                        // The history also holds a fork's not-yet-sent prefix. Only the next question carries this; nothing is sent here.
                        var known = resumed && _acpKnown.Client == client.SessionId ? _acpKnown.Exchange : null;
                        _acpContext = (session, client.SessionId, AcpHistoryPrompt(AcpNewsLocked(history, session, known)));
                        ForgetUntoldAcpLocked();
                        _acpBoundSession = session;
                        _acpBoundSignOuts = signOuts;
                        _acpResume = default;
                        ResetAcpModeLocked(client, selection);
                        _acpClient = client;
                        _acpProjection = projection;
                        _acpMcp = mcp;
                        _acpDisplayModel = client.Model;
                        meter.SetPrefix(AcpBranchPrompt(client, ""));
                        projection.Meter = meter;
                        _acpDisplayUsage = meter.Usage(client.ContextState());
                        _offerPersistent = false;
                    }
                }
                catch
                {
                    mcp.Dispose(); client.Dispose();
                    throw;
                }
                _isolationResults?.SetContext(root, session);
                PublishAcpInfo();
                MonitorAcpAsync(client).Forget(_logger, "Antigravity chat connection");
            }
            finally { _acpStart.Release(); }
        }

        /// <summary>
        /// The conversation, oldest first: omp's journal rows, or its messages when the journal cannot be read. Refused when neither can,
        /// unless there is nothing to lose: Antigravity must not answer as if nothing had been said.
        /// </summary>
        private async Task<IReadOnlyList<JObject>> ReadAcpHistoryAsync(OmpConnection connection, string session, CancellationToken token)
        {
            static bool Unreadable(Exception ex) => ex is InvalidOperationException or TimeoutException or IOException or UnauthorizedAccessException;
            await FlushRelayRecordsAsync(connection, token).ConfigureAwait(false);
            try { return (await ReadMessageBranchAsync(connection, token).ConfigureAwait(false)).Path; }
            catch (Exception ex) when (Unreadable(ex))
            {
                _logger.Warn("The conversation's journal could not be read for Antigravity; falling back to get_messages: " + ex.Message);
            }
            var problem = "omp named no messages.";
            try
            {
                var response = await connection.SendCommandAsync(new JObject { ["type"] = "get_messages" }, TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
                if (response.Success && response.Data?["messages"] is JArray { Count: > 0 } messages) return messages.OfType<JObject>().ToList();
                problem = response.Error ?? problem;
            }
            catch (Exception ex) when (Unreadable(ex)) { problem = ex.Message; }
            // A conversation without a file that never showed a request is new. An empty answer for any other one is not believed.
            string? file;
            bool begun;
            lock (_stateLock)
            {
                file = _sessionFile;
                begun = _bubbleSession == session && (_bubbleEntries.Count != 0 || _acpTranscript.Count != 0);
            }
            if (!begun && !File.Exists(file) && _ui.FirstPromptTitle() == null) return Array.Empty<JObject>();
            _logger.Warn("The conversation could not be read for Antigravity: " + problem);
            throw new ProviderSetupException(PompLanguage.Pick("이전 대화를 확인하지 못했어요. 기록은 유지했습니다.",
                "Could not confirm the previous conversation. Its displayed history was kept."));
        }

        /// <summary>
        /// What a CLI session does not know of this conversation, newest first: everything after the exchange <paramref name="known"/>,
        /// or all of it. An outcome that still waits in <see cref="_acpRelays"/> goes out with the next request instead. An outcome of a
        /// message sent before <paramref name="known"/> brings that message along: the session was not told it without its outcome.
        /// </summary>
        private IEnumerable<(string Role, string Text)> AcpNewsLocked(IReadOnlyList<JObject> history, string session, string? known)
        {
            var waiting = new HashSet<string>(_acpRelays.Where(relay => !relay.Told && relay.IsResult).Select(relay => relay.Id), StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var unasked = new HashSet<string>(StringComparer.Ordinal);
            IEnumerable<(string Role, string Text)> Relayed(JObject details)
            {
                var id = details.GetString("relayId") ?? "";
                // A record written twice (an unconfirmed write, sent again) is one entry.
                if (!seen.Add(details.GetString("kind") + ":" + id)) yield break;
                if (details.GetString("kind") == "acp")
                {
                    foreach (var (role, text, _) in ChatMessageBranch.AcpMessages(details).Reverse())
                        yield return (role, role == "user" ? PromptDisplay.UserText(text) : text);
                }
                else if (!waiting.Contains(id) && AcpRelayNote(details) is string note)
                {
                    if (details.GetString("kind") == "result") unasked.Add(id); else unasked.Remove(id);
                    yield return ("relay", note);
                }
            }

            var reached = false;
            IEnumerable<(string Role, string Text)> News(JObject details)
            {
                if (known != null && details.GetString("kind") == "acp" && details.GetString("relayId") == known) reached = true;
                return !reached || details.GetString("kind") == "sent" && unasked.Contains(details.GetString("relayId") ?? "")
                    ? Relayed(details) : Enumerable.Empty<(string Role, string Text)>();
            }

            // Records the engine has not taken yet are the newest.
            for (var i = _relayRecords.Count - 1; i >= 0 && (!reached || unasked.Count != 0); i--)
                if (_relayRecords[i].Session == session)
                    foreach (var item in News(_relayRecords[i].Details)) yield return item;
            for (var i = history.Count - 1; i >= 0 && (!reached || unasked.Count != 0); i--)
            {
                var row = history[i];
                var message = row.GetString("type") == "message" ? row.GetObject("message") : row;
                if (message.GetString("customType") == RelayCustomType && message.GetObject("details") is JObject details)
                {
                    foreach (var item in News(details)) yield return item;
                    continue;
                }
                if (reached) continue;
                var role = message.GetString("role");
                // Only omp's message list has these: they stand for what it no longer holds. The journal has the messages themselves.
                if (role is "compactionSummary" or "branchSummary" && message.GetString("summary") is { Length: > 0 } summary)
                    yield return ("relay", "[POMP] Summary of the conversation before this point:\n" + summary);
                if (role == "assistant") yield return (role, MessageText(message!["content"]));
                else if (role == "user" && ChatMessageBranch.IsUserRequest(message!)) yield return (role, PromptDisplay.UserText(MessageText(message!["content"])));
            }
        }

        /// <summary>
        /// omp opened the branch of an Antigravity chat, which ended the source's selection, but the branch got no CLI. The selection moves
        /// along without one, as after a lost connection: messages are refused, and never go to omp's model, until the user chooses a model.
        /// </summary>
        private void KeepAcpSelectionInBranch(string source, ModelInfoPayload model, string? thinking, PompModePayload mode)
        {
            SessionInfoPayload info;
            lock (_stateLock)
            {
                if (string.IsNullOrEmpty(_info.SessionId) || _info.SessionId == source || _acpClient != null) return;
                _acpBoundSession = _info.SessionId;
                _acpDisplayModel = model;
                _acpDisplayThinking = thinking;
                _acpDisplayUsage = null;
                ResetAcpModeLocked(null, mode);
                _offerPersistent = false;
                info = _info = CloneInfo(_info);
            }
            PostSessionInfo(info);
            PublishAcpInfo();
            _providerSetup.Publish();
        }

        private void ReleaseAcpSelection(string? failure = null)
        {
            lock (_stateLock) if (_acpBoundSession == null) return;
            CloseAcp(failure, release: failure == null);
            PostHelloIfChanged();
            PublishComputerState();
            _providerSetup.Publish();
        }

        private async Task<bool> DeselectAcpAsync(string provider, string model)
        {
            OmpConnection connection;
            CancellationToken epoch;
            (long Streaming, long Mode) snapshot;
            PompModePayload? selection;
            string? session;
            lock (_stateLock)
            {
                if (!AcpSelected) return false;
                if (ModelSwitchBusyLocked() || _modeRequestPending) throw new ProviderSetupException(ModeBusyMessage);
                connection = _epochConnection ?? throw new ProviderSetupException(ModeChangedMessage);
                epoch = _epoch.Token;
                snapshot = SnapshotRevisionLocked;
                session = _info.SessionId;
                selection = _acpMode;
            }

            bool CurrentLocked() => !epoch.IsCancellationRequested && ReferenceEquals(connection, _epochConnection) &&
                AcpSelected && session == _info.SessionId && selection == _acpMode;
            void CheckTargetLocked()
            {
                if (!CurrentLocked() || _info.Model is not { } native || native.Provider != provider || native.Id != model)
                    throw new ProviderSetupException(ModeChangedMessage);
                if (ModelSwitchBusyLocked() || _modeRequestPending) throw new ProviderSetupException(ModeBusyMessage);
            }

            // Bind SetModeAsync to the confirmed new model, not the previous native snapshot.
            var response = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(15), epoch).ConfigureAwait(false);
            if (!response.Success || response.Data is not JObject state || state.GetString("sessionId") != session ||
                state.GetObject("model") is not JObject target || target.GetString("provider") != provider || target.GetString("id") != model ||
                !ApplyState(state, snapshot, currentLocked: CurrentLocked)) throw new ProviderSetupException(ModeChangedMessage);

            long revision;
            bool clearUltra;
            lock (_stateLock)
            {
                CheckTargetLocked();
                revision = _modeRevision;
                clearUltra = _info.Mode?.HasUltra == true && selection?.HasUltra != true;
            }

            // set_model preserves the native engine's previous Ultra selection. Keep the ACP
            // recipient in place until the engine confirms the current rows (or their removal).
            if (selection?.HasUltra == true || clearUltra)
            {
                var request = new SessionModePayload
                {
                    SessionId = session, Mode = clearUltra ? "normal" : "ultra",
                    UltraWorkers = selection?.UltraWorkers, UltraWorker = selection?.UltraWorker, UltraThinking = selection?.UltraThinking,
                };
                if (!NormalizeUltraWorkers(request, acp: false, ModePolicy.MaxUltraWorkers)) throw new ProviderSetupException(ModeChangedMessage);
                await SetModeAsync(request, connection, revision, epoch).ConfigureAwait(false);
            }

            lock (_stateLock)
            {
                CheckTargetLocked();
                if (_acpClient is { CanResume: true } client)
                    _acpResume = (_acpBoundSession, client.SessionId, client.Model.Id, _acpDisplayUsage);
            }
            ReleaseAcpSelection();
            SessionInfoPayload info;
            lock (_stateLock) info = _info = CloneInfo(_info);
            PostSessionInfo(info);
            return true;
        }

        internal void DisconnectAcp()
        {
            CancellationTokenSource signedIn;
            bool pauseQueue, stopGoal;
            lock (_stateLock)
            {
                stopGoal = _goalRecipient.Antigravity;
                _acpSignOuts++;
                _acpResume = default;
                signedIn = _acpSignedIn;
                _acpSignedIn = new CancellationTokenSource();
                // Messages queued for Antigravity must not fall through to omp's model after a sign-out.
                pauseQueue = (IsAcp || AcpSelected) && _chatQueue.Count > 0;
                if (pauseQueue) { _queuePaused = true; _queueReason = AcpSignedOut; }
            }
            Cancel(signedIn);
            if (stopGoal) _goalRunner?.Stop(AcpSignedOut);
            if (pauseQueue) PublishChatQueue();
            if (IsAcp)
            {
                CloseAcp(reason: AcpSignedOut);
                AcpState(BridgeState.Stopped);
                return;
            }
            if (AcpSelected)
            {
                ReleaseAcpSelection();
                SessionInfoPayload info;
                lock (_stateLock) info = _info = CloneInfo(_info);
                PostSessionInfo(info);
            }
        }

        /// <summary>Checks a restored sign-in and reads each model's efforts, on a separate CLI session: a chat cannot switch models to ask.</summary>
        private void VerifyAcpCatalog()
        {
            if (_options.AcpCatalog.ClaimVerification(out var generation))
                Task.Run(() => VerifyAcpCatalogAsync(generation, _disposeCts.Token)).Forget(_logger, "verify Antigravity ACP models");
        }

        private async Task VerifyAcpCatalogAsync(int generation, CancellationToken token)
        {
            try
            {
                var workspace = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetFullPath(_environment.DataDirectory), "workspace")).FullName;
                using var client = new AcpClient(_options.AcpLauncher ?? _processLauncher, _logger, _options.AntigravityCliLocator);
                using var mcp = new AcpMcpServer(_registry, _dispatcher, _logger, _ => false, () => new CancellationToken(true));
                await client.OpenAsync(workspace, null, allowLogin: false, mcp, token).ConfigureAwait(false);
                _options.AcpCatalog.UpdateIfGeneration(await client.ReadAllThinkingLevelsAsync(token).ConfigureAwait(false), generation);
            }
            catch (AcpRpcException ex) when (ex.Code == -32000)
            {
                _logger.Info("Saved Antigravity ACP sign-in is no longer active; clearing cached state.");
                _options.AcpCatalog.ForgetIfGeneration(generation);
            }
            // This tab was closed first. Another tab may ask.
            catch (OperationCanceledException) { _options.AcpCatalog.ReleaseVerification(); }
            catch (Exception ex)
            {
                _logger.Debug("Could not verify saved Antigravity ACP sign-in: " + ex.GetType().Name);
            }
        }

        private void SaveAcpExchange(TurnState turn, string status) => CompleteAcpExchange(turn.PromptId, status);
    }
}
