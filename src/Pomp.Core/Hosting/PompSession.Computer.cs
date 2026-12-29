using System;
using System.IO;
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
    // Computer use for this conversation (docs/architecture.md §8.5). The composer's button grants the host's own computer tool
    // (PompSession.HostComputer.cs); omp's computer prelude stays off (the overlay). The extension's guard keeps subagents (they run
    // unasked) away from Eval while it is on, so the guard's state file is written before the grant and after revoking it. Everything
    // starts off: each omp process and a reconnect. One conversation on the PC holds it (ComputerOwnerLock), or several with
    // ComputerUseOptions.Multiple: taken when it is switched
    // on and kept while that conversation's engine is open, even if another tab is selected and its run continues. Other engines
    // cannot take the lock until it is switched off, its tab closes, its engine restarts, or POMP closes.
    public sealed partial class PompSession
    {
        private const string ComputerSyncCommand = "pomp-computer-sync";
        private readonly object _computerLock = new object();
        private ComputerUseOptions _computerOptions = ComputerUseOptions.Default; // what the running omp was started with
        private string? _computerStateDirectory;
        private bool _computerGuard;
        private bool _computerDesktop;
        private string? _computerMessage;
        private string? _computerSessionId;
        private ComputerOwnerLock? _computerOwner;
        private string? _computerOwnerTab; // the tab that took the record: main, agent:<name> or team:<id>

        private ComputerUseOptions ComputerOptions => (_settings as IComputerUseSettings)?.ComputerUse ?? ComputerUseOptions.Default;

        // The computer prelude belongs to native Eval. Selecting ACP keeps that engine alive, so revoke
        // its grant on the command queue before binding the guest. Never restore it on a switch back.
        private async Task RevokeComputerForAcpAsync()
        {
            lock (_computerLock) if (!_computerDesktop) return;
            var error = await SetComputerDesktopAsync(false, reason: null).ConfigureAwait(false);
            if (error != null) throw new ProviderSetupException(error);
        }

        /// <summary>At each omp start: the options it runs with (nothing without the extension's guard), a cleared state file, and no owner.</summary>
        private ComputerUseOptions PrepareComputerUse(string stateDirectory, bool guardInstalled, bool blockNetwork)
        {
            var options = ComputerOptions;
            var effective = guardInstalled
                ? new ComputerUseOptions(options.Policy, options.Browser && !blockNetwork, options.ConfirmReads)
                : new ComputerUseOptions(ComputerUsePolicy.Off, browser: false, options.ConfirmReads);
            RevokeNativeDesktop();
            lock (_computerLock)
            {
                _computerOptions = effective;
                _computerStateDirectory = stateDirectory;
                _computerGuard = guardInstalled;
                _computerDesktop = false;
                _computerSessionId = null;
                _computerOwnerTab = null;
                _computerMessage = guardInstalled || options.Policy == ComputerUsePolicy.Off ? null
                    : PompLanguage.Pick("확장이 꺼져 있어 컴퓨터 사용을 켤 수 없어요.", "Computer use cannot be switched on because extensions are off.");
            }

            EnsureComputerOwner()?.Release();
            TryWriteComputerState(null, desktop: false);
            PublishComputerState();
            return effective;
        }

        private string ComputerStateRoot => Path.Combine(Path.GetFullPath(_environment.DataDirectory), "state");

        // Native and ACP conversations compete for the same PC-wide record, not an engine-local file.
        private ComputerOwnerLock? EnsureComputerOwner()
        {
            lock (_computerLock)
            {
                if (_computerOwner != null || _disposeCts.IsCancellationRequested) return _computerOwner;
                try
                {
                    var owner = new ComputerOwnerLock(ComputerStateRoot, _hostProcessId, _logger);
                    owner.Changed += (_, __) => PublishComputerState();
                    _ui.PendingRequestsChanged += NoteUserIsAsked;
                    _computerOwner = owner;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is WaitHandleCannotBeOpenedException)
                {
                    _logger.Warn("Could not prepare the computer use owner lock: " + ex.Message);
                }
                return _computerOwner;
            }
        }

        private string? TakeComputerOwner(ComputerOwnerLock owner, string sessionId, string? replaces = null)
        {
            string root;
            lock (_stateLock) root = _workingDirectory;
            var tab = ComputerTabOf(sessionId);
            var holder = owner.TryTake(sessionId, ComputerConversationLabel(), Path.GetFileName(root.TrimEnd('\\', '/')), replaces, ComputerOptions.Multiple);
            if (holder != null)
                return holder.SessionId.Length == 0
                    ? PompLanguage.Pick("다른 대화와 동시에 바꿀 수 없어요. 다시 해 주세요.", "Another conversation is changing it. Try again.")
                    : ComputerInUse(holder);
            lock (_computerLock) _computerOwnerTab = tab;
            return null;
        }

        private static string ComputerInUse(ComputerOwner holder) =>
            PompLanguage.Pick("다른 대화에서 사용 중이에요: ", "In use by another conversation: ") + ComputerOwnerName(holder);

        private UiMessage ComputerStateMessage()
        {
            ComputerOwnerLock? ownerLock;
            lock (_computerLock) ownerLock = _computerOwner;
            var owner = ownerLock?.Current();
            string? current, scope; bool acp;
            lock (_stateLock)
            {
                current = _info.SessionId;
                acp = IsAcp || AcpSelected;
                scope = acp && AcpDesktopReadyLocked() ? _acpMcp?.DesktopScope : null;
            }
            var options = ComputerOptions;
            // The owner's own tab (also while it shows a new conversation the engine is about to be switched on in) is not "elsewhere".
            var here = owner != null && owner.Mine && (owner.SessionId == current || (current != null && OwnerTabIs(ComputerTabOf(current))));
            lock (_computerLock)
            {
                return new UiMessage(UiMessageTypes.ComputerState, new JObject
                {
                    ["policy"] = options.Policy == ComputerUsePolicy.Off ? "off" : "perConversation",
                    ["browser"] = !acp && _computerOptions.Browser,
                    ["confirmReads"] = options.ConfirmReads,
                    ["acpScope"] = scope,
                    ["desktop"] = acp ? scope != null && _acpDesktop?.Session == current && here : _computerDesktop,
                    ["pending"] = false,
                    ["available"] = acp ? scope != null && ownerLock != null && options.Policy != ComputerUsePolicy.Off
                        : _environment is IDesktopControl && _computerGuard && options.Policy != ComputerUsePolicy.Off &&
                            _computerOptions.Policy != ComputerUsePolicy.Off && _bridge.State == BridgeState.Running,
                    ["message"] = acp ? null : _computerMessage,
                    // Another conversation (another tab here, or another POMP on this PC) holds it: this one cannot switch it on.
                    ["ownerElsewhere"] = owner == null || here || (options.Multiple && !owner.Mine) ? null : ComputerOwnerName(owner),
                });
            }
        }

        /// <summary>
        /// The options changed while the engine runs. "Off" ends the native and the ACP grant and gives the PC-wide record back at once, and
        /// so does no longer allowing several conversations where another one had it first; <c>ConfirmReads</c> is read again for every
        /// action, so a grant survives it.
        /// </summary>
        private void ComputerOptionsChanged()
        {
            YieldComputer();
            PublishComputerState();
        }

        /// <summary>Gives up what the options no longer allow; null when nothing had to go. Also right after a grant: the option can change while it is taken.</summary>
        private string? YieldComputer()
        {
            var options = ComputerOptions;
            bool held;
            ComputerOwnerLock? ownerLock;
            lock (_computerLock) { held = _acpDesktop != null || _computerDesktop || _computerOwnerTab != null; ownerLock = _computerOwner; }
            var earlier = held && !options.Multiple ? ownerLock?.Earlier() : null;
            if (!held || (options.Policy != ComputerUsePolicy.Off && earlier == null)) return null;
            var reason = earlier == null ? null : ComputerInUse(earlier);
            if (RevokeAcpDesktop()) RefreshAcpBrief();
            else if (SetComputerDesktop(false, reason, keepOwner: false, replaces: null) is string error)
                _logger.Warn("Switching computer use off failed: " + error);
            return reason ?? ModeChangedMessage;
        }

        private void PublishComputerState()
        {
            var message = ComputerStateMessage();
            _ui.Post(message.Type, message.Payload, UiDelivery.State);
        }

        /// <summary>The holder as a chat names it: its conversation, and the workspace when it is another POMP's.</summary>
        private static string ComputerOwnerName(ComputerOwner owner)
        {
            var label = owner.Label.Length > 0 ? owner.Label : PompLanguage.Pick("다른 POMP", "Another POMP");
            return owner.Mine || owner.Workspace.Length == 0 ? label : label + " · " + owner.Workspace;
        }

        /// <summary>This conversation's name in the owner record: its title, else its agent or team, else a POMP conversation.</summary>
        private string ComputerConversationLabel()
        {
            string? name; bool main;
            lock (_stateLock) { name = _info.SessionName; main = _partner.Kind == "main"; }
            var label = !string.IsNullOrWhiteSpace(name) ? name!.Trim()
                : !main ? TabsView().Title ?? PompLanguage.Pick("에이전트 대화", "Agent conversation")
                : PompLanguage.Pick("POMP 대화", "POMP conversation");
            return label.Length > 80 ? label.Substring(0, 80) : label;
        }

        // A mode change never grants computer use. Only the engine/session that completed the user's toggle can use it.
        private bool HasComputerConsent(OmpConnection? origin)
        {
            string? sessionId;
            lock (_stateLock)
            {
                if (IsAcp || AcpSelected || _sessionSwitchUncertain || _epoch.IsCancellationRequested || origin == null || origin.IsClosed || !ReferenceEquals(origin, _epochConnection)) return false;
                sessionId = _info.SessionId;
            }
            lock (_computerLock)
                return !string.IsNullOrEmpty(sessionId) && _computerGuard && _computerDesktop && _nativeDesktop?.Session == sessionId
                    && ComputerOptions.Policy != ComputerUsePolicy.Off;
        }

        /// <summary>
        /// computer/set from the page (queued with the chat commands): answers with one computer/reply. Both directions take effect at
        /// once, also while a reply runs: the agent that is working gets the screen as soon as the user allows it.
        /// </summary>
        private async Task HandleComputerSetAsync(JObject payload)
        {
            var requestId = payload.GetString("requestId") ?? string.Empty;
            var on = payload.GetBool("desktop") == true;
            string? error;
            try
            {
                var scope = payload.GetString("acpScope");
                if (scope != null || IsAcp || AcpSelected)
                {
                    error = SetAcpDesktop(on, scope);
                    PublishComputerState();
                    if (error == null) RefreshAcpBrief();
                }
                else error = await SetComputerDesktopAsync(on, reason: null).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested) { return; }
            catch (Exception ex) { _logger.Warn("Switching computer use failed: " + ex.Message); error = ex.Message; }
            _ui.Post(UiMessageTypes.ComputerReply, new JObject { ["requestId"] = requestId, ["ok"] = error == null, ["error"] = error }, UiDelivery.State);
        }

        /// <summary>
        /// Switches computer use for this conversation; null when done, else why not. Switching on takes the PC-wide owner record first;
        /// switching off releases it unless <paramref name="keepOwner"/> (another tab is shown and the owner's tab stays open).
        /// </summary>
        private Task<string?> SetComputerDesktopAsync(bool on, string? reason, bool keepOwner = false, string? replaces = null) =>
            Task.FromResult(SetComputerDesktop(on, reason, keepOwner, replaces));

        private string? SetComputerDesktop(bool on, string? reason, bool keepOwner, string? replaces)
        {
            string? sessionId;
            lock (_stateLock)
            {
                if (on && (IsAcp || AcpSelected)) return ModeChangedMessage;
                sessionId = _info.SessionId;
            }

            ComputerOwnerLock? ownerLock;
            bool settled;
            lock (_computerLock)
            {
                if (on && !(_environment is IDesktopControl))
                    return PompLanguage.Pick("컴퓨터 사용을 쓸 수 없어요.", "Computer use is unavailable.");
                if (on && ComputerOptions.Policy == ComputerUsePolicy.Off)
                    return PompLanguage.Pick("컴퓨터 사용이 설정에서 '사용 안 함'이에요.", "Computer use is turned off in the settings.");
                if (on && (!_computerGuard || _computerOptions.Policy == ComputerUsePolicy.Off))
                    return _computerMessage ?? PompLanguage.Pick("컴퓨터 사용이 꺼진 채로 시작됐어요.", "Started with computer use off.");
                settled = on ? _computerDesktop && _nativeDesktop?.Session == sessionId : !_computerDesktop;
                if (settled)
                {
                    if (reason != null) _computerMessage = reason;
                    if (!on && !keepOwner) _computerOwnerTab = null;
                }
                ownerLock = _computerOwner;
            }
            if (settled)
            {
                // Outside the lock: a release publishes the state, which takes the state lock first.
                if (!on && !keepOwner) ownerLock?.Release();
                return null;
            }

            if (!on)
            {
                // No further action at once; the owner stays until the guard's file says so too.
                RevokeNativeDesktop();
                if (!TryWriteComputerState(sessionId, desktop: false))
                {
                    PublishComputerState();
                    return PompLanguage.Pick("화면 입력 제어 권한을 해제하지 못했어요. 다시 꺼 주세요.", "Could not revoke screen & input control. Try switching it off again.");
                }
                lock (_computerLock)
                {
                    _computerDesktop = false;
                    _computerSessionId = sessionId;
                    _computerMessage = reason;
                    if (!keepOwner) _computerOwnerTab = null;
                }
                if (!keepOwner) ownerLock?.Release();
                PublishComputerState();
                SyncComputerTool();
                return null;
            }

            if (_bridge.State != BridgeState.Running) return PompLanguage.Pick("연결되어 있지 않아요.", "Not connected.");
            if (ownerLock == null) return PompLanguage.Pick("컴퓨터 사용 잠금을 사용할 수 없어요.", "The computer use owner lock is unavailable.");
            if (TakeComputerOwner(ownerLock, sessionId ?? "", replaces) is string error) return error;
            RevokeNativeDesktop();
            // Subagents are kept away first: the guard must know before the model can use the tool.
            string? failure = null;
            if (!TryWriteComputerState(sessionId, desktop: true))
                failure = PompLanguage.Pick("상태 파일을 쓸 수 없어 켜지 않았어요.", "The state file could not be written, so it stays off.");
            else
            {
                lock (_stateLock)
                lock (_computerLock)
                {
                    if (IsAcp || AcpSelected || _info.SessionId != sessionId || string.IsNullOrEmpty(sessionId) || _computerOwner != ownerLock ||
                        ComputerOptions.Policy == ComputerUsePolicy.Off) failure = ModeChangedMessage;
                    else
                    {
                        _nativeDesktop = new NativeDesktopGrant(sessionId!);
                        _computerDesktop = true;
                        _computerSessionId = sessionId;
                        _computerMessage = reason;
                    }
                }
                if (failure != null) TryWriteComputerState(sessionId, desktop: false);
            }
            if (failure != null)
            {
                ownerLock.Release();
                lock (_computerLock) { _computerDesktop = false; _computerOwnerTab = null; }
            }
            else failure = YieldComputer();
            PublishComputerState();
            if (failure == null) SyncComputerTool();
            return failure;
        }

        /// <summary>Has the extension add or remove the `computer` tool now, so a reply that is running sees the switch; best effort.</summary>
        private void SyncComputerTool()
        {
            OmpConnection connection;
            lock (_stateLock)
            {
                if (_epochConnection is not { IsClosed: false } current || !HasEngineCommandLocked(ComputerSyncCommand)) return;
                connection = current;
            }
            SendAsync().Forget(_logger, "computer tool sync");

            async Task SendAsync()
            {
                try
                {
                    var response = await connection.SendCommandAsync(OmpCommands.Prompt("/" + ComputerSyncCommand), _options.PromptTimeout, _disposeCts.Token).ConfigureAwait(false);
                    if (!response.Success) _logger.Debug("omp refused the computer tool sync: " + response.Error);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException)) { _logger.Debug("Computer tool sync failed: " + ex.Message); }
            }
        }

        /// <summary>
        /// Another conversation (new or switched): computer use does not carry over to it. The record belongs to the tab that switched it on
        /// (the Default tab, or an agent's or team's tab). Showing another tab keeps the record; coming back to that tab switches it on again,
        /// in the same conversation or, when the tab had to start a new one (an empty conversation is never saved), in that new one. Another
        /// conversation in the owner's tab itself (new conversation, the list, deleting it) switches it off and releases it.
        /// </summary>
        private void ComputerSessionObserved(string? sessionId)
        {
            string? left;
            bool desktop;
            lock (_computerLock)
            {
                if (string.IsNullOrEmpty(sessionId) || _acpDesktop != null || sessionId == _computerSessionId) return;
                desktop = _computerDesktop;
                left = _computerSessionId;
                if (!desktop) { if (TryWriteComputerState(sessionId, desktop: false)) _computerSessionId = sessionId; }
                else if (left == null) { _computerSessionId = sessionId; return; }
            }

            var inOwnerTab = OwnerTabIs(ComputerTabOf(sessionId!));
            if (!desktop)
            {
                ComputerOwnerLock? ownerLock;
                lock (_computerLock) ownerLock = _computerOwner;
                var owner = ownerLock?.Current();
                if (owner != null && owner.Mine && (owner.SessionId == sessionId || inOwnerTab))
                {
                    // A new conversation inside the holder's own tab does not inherit computer use.
                    // Returning from another tab does (left then names that other tab).
                    if (owner.SessionId != sessionId && left == owner.SessionId)
                    {
                        ownerLock!.Release(owner.SessionId);
                        lock (_computerLock) _computerOwnerTab = null;
                    }
                    else
                    {
                        var replaces = owner.SessionId == sessionId ? null : owner.SessionId;
                        lock (_stateLock) _commands.Enqueue(() => ResumeComputerAsync(replaces));
                    }
                }
                else ReleaseClosedComputerOwner();
                PublishComputerState();
                return;
            }

            // Leaving the owner's conversation: for another tab the record stays (while the owner's tab is open); within its own tab it goes.
            var keep = !inOwnerTab && ComputerOwnerTabOpen();
            var reason = keep ? null : PompLanguage.Pick("대화가 바뀌어 화면 입력 제어를 껐어요.", "Screen & input control was switched off because the conversation changed.");
            lock (_stateLock) _commands.Enqueue(() => SetComputerDesktopAsync(false, reason, keepOwner: keep));
        }

        /// <summary>
        /// Back in the tab that holds it: on again (<paramref name="replaces"/>: the record's conversation, when the tab now shows a new one).
        /// A refusal releases it and says why on the button.
        /// </summary>
        private async Task ResumeComputerAsync(string? replaces)
        {
            var error = await SetComputerDesktopAsync(true, reason: null, replaces: replaces).ConfigureAwait(false);
            if (error == null) return;
            ComputerOwnerLock? ownerLock;
            lock (_computerLock) { _computerMessage = error; ownerLock = _computerOwner; _computerOwnerTab = null; }
            ownerLock?.Release();
            PublishComputerState();
        }

        /// <summary>
        /// The tab a conversation belongs to: <c>main</c> (the Default tab), <c>agent:&lt;name&gt;</c> or <c>team:&lt;id&gt;</c>. A conversation
        /// the engine has just reported for a tab that is starting a new one is that tab's (it is listed once the tab store observed it).
        /// </summary>
        private string ComputerTabOf(string sessionId)
        {
            if (ConversationSlot is string slot) return "tab:" + slot;
            ConversationPartnerPayload? partner;
            string root;
            lock (_stateLock)
            {
                root = _workingDirectory;
                partner = _partnerSession == sessionId ? CopyPartner(_partner) : _newConversationPartner == null ? null : CopyPartner(_newConversationPartner);
            }

            if (partner == null)
            {
                try { partner = _tabs.Get(root, sessionId); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is ArgumentException) { partner = new ConversationPartnerPayload(); }
            }

            return ComputerTabKey(partner);
        }

        private static string ComputerTabKey(ConversationPartnerPayload partner) => partner.Kind == "agent" || partner.Kind == "team" ? partner.Kind + ":" + partner.Id : "main";

        private bool OwnerTabIs(string tab)
        {
            lock (_computerLock) return _computerOwnerTab == tab;
        }

        /// <summary>The tab that holds it is open: the Default tab always is; an agent's or team's tab while it is not closed.</summary>
        private bool ComputerOwnerTabOpen()
        {
            string? owner;
            lock (_computerLock) owner = _computerOwnerTab;
            if (owner == null) return false;
            if (owner == "main") return true;
            string root;
            lock (_stateLock) root = _workingDirectory;
            // A tab that was closed before its engine switch must not be counted open just because it is still current.
            try { return _tabs.Read(root).Conversations.Any(e => e.Open && (e.Slot == null ? ComputerTabKey(e.Partner) : "tab:" + e.Slot) == owner); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is ArgumentException) { return false; }
        }

        /// <summary>After the tabs changed: this POMP's record goes when the tab that holds it is no longer open (closed, or its conversation deleted).</summary>
        private void ReleaseClosedComputerOwner()
        {
            ComputerOwnerLock? ownerLock;
            lock (_computerLock) ownerLock = _computerOwner;
            var owner = ownerLock?.Current();
            if (owner == null || !owner.Mine || ComputerOwnerTabOpen()) return;
            ownerLock!.Release(owner.SessionId);
            lock (_computerLock) _computerOwnerTab = null;
        }

        /// <summary>omp stopped or restarts: its replacement starts with computer use off (the overlay), and nothing is held.</summary>
        private void ComputerBridgeStateChanged(BridgeState state)
        {
            if (state != BridgeState.Running)
            {
                RevokeAcpDesktop();
                RevokeNativeDesktop();
                bool wasOn;
                ComputerOwnerLock? ownerLock;
                lock (_computerLock)
                {
                    wasOn = _computerDesktop;
                    _computerDesktop = false;
                    _computerSessionId = null;
                    _computerOwnerTab = null;
                    if (wasOn) _computerMessage = PompLanguage.Pick("다시 시작돼 컴퓨터 사용이 꺼졌어요.", "Restarted, so computer use is off.");
                    ownerLock = _computerOwner;
                }

                ownerLock?.Release();
                if (wasOn) TryWriteComputerState(null, desktop: false);
            }

            PublishComputerState();
        }

        /// <summary>POMP closes: the record goes with it (another chat may switch it on at once).</summary>
        private void DisposeComputerOwner()
        {
            RevokeNativeDesktop();
            ComputerOwnerLock? ownerLock;
            lock (_computerLock) { ownerLock = _computerOwner; _computerOwner = null; }
            if (ownerLock == null) return;
            _ui.PendingRequestsChanged -= NoteUserIsAsked;
            try { SharedDesktop.SetWaiting(this, false); }
            catch (Exception ex) { _logger.Warn("Could not leave the shared desktop: " + ex.Message); }
            finally { ownerLock.Dispose(); }
        }

        /// <summary>Throws for a typed <c>/computer</c> command: the toggle is the page's (computer/set).</summary>
        private static void RefuseComputerCommand(string text)
        {
            if (ComputerUse.IsComputerCommand(text))
                throw new InvalidOperationException(PompLanguage.Pick("/computer 명령은 채팅에 입력해서 쓸 수 없어요.", "The /computer command cannot be typed in the chat."));
        }

        private bool TryWriteComputerState(string? sessionId, bool desktop)
        {
            string? directory;
            bool browser;
            lock (_computerLock)
            {
                directory = _computerStateDirectory;
                browser = _computerOptions.Browser;
            }

            if (directory == null) return !desktop;
            try
            {
                ComputerUse.WriteState(directory, sessionId, desktop, browser);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _logger.Warn("Could not write " + ComputerUse.StateFileName + ": " + ex.Message);
                return false;
            }
        }
    }
}
