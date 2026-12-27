using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.AgentClients;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Hosting;
using Pomp.Internal;
using Pomp.Protocol;

namespace Pomp.Features
{
    // Sign-in: RPC through the auth helper (login / answerPrompt / cancelLogin) and the console fallback (loginConsole).
    internal sealed partial class ProviderSetup
    {
        /// <summary>The longest link the host passes to the browser, and how often one sign-in may open it (omp normally asks once).</summary>
        private const int MaxUrlChars = 4096;
        private const int MaxBrowserOpensPerLogin = 3;
        private const int MinScrubbedAnswerChars = 3;

        /// <summary>One sign-in through the auth helper or the CLI. Mutable fields are guarded by <c>_lock</c>.</summary>
        private sealed class LoginRun
        {
            public LoginRun(string provider)
            {
                Provider = provider;
                Cts = new CancellationTokenSource();
                Token = Cts.Token;
            }

            public string Provider { get; }
            public bool IsAcp => Provider == AcpCatalog.Provider;
            /// <summary>
            /// Only ever cancelled, never disposed: the sign-in and a prompt answer may still use <see cref="Token"/> after the run left
            /// <c>_run</c>, and a source without a timer or a wait handle holds nothing to release.
            /// </summary>
            public CancellationTokenSource Cts { get; }
            /// <summary>Usable for as long as anything holds it, also after a cancellation (registering on it would throw once <see cref="Cts"/> were disposed).</summary>
            public CancellationToken Token { get; }
            public bool Cancelled;
            public string? PromptId;
            public int BrowserOpens;

            /// <summary>What the user typed into this sign-in's prompts: removed from every text that leaves the host.</summary>
            public readonly List<string> Answers = new List<string>();
        }

        // ---- RPC sign-in ------------------------------------------------------------------------------------------------

        /// <summary>Publish the correlated running state before starting an asynchronous login, even if it fails immediately.</summary>
        private LoginRun StartLogin(JObject request)
        {
            var acp = Text(request, "provider") == AcpCatalog.Provider;
            var provider = acp ? AcpCatalog.Provider : ReadLoginProvider(request, required: true);
            lock (_lock)
            {
                if (_disposed) throw new OperationCanceledException();
                if (_login != null || _run != null) throw new ProviderSetupException(SetupText.Get("이미 로그인이 진행 중입니다.", "A provider login is already running."));
                if (acp && ConnectAcp == null) throw new ProviderSetupException(SetupText.Get("Antigravity ACP에 연결할 수 없습니다.", "Antigravity ACP is unavailable."));
                _loginState = new JObject { ["state"] = "running", ["provider"] = provider };
                return _run = new LoginRun(provider);
            }
        }

        private async Task RunLoginAsync(LoginRun run)
        {
            var succeeded = false;
            string? failure = null;
            try
            {
                run.Token.ThrowIfCancellationRequested();
                if (run.IsAcp)
                {
                    // The CLI handles authentication. It receives neither the setup payload nor any omp credentials.
                    await ConnectAcp!(run.Token).ConfigureAwait(false);
                    succeeded = true;
                }
                else
                {
                    await EnsureEngineAsync(run.Token).ConfigureAwait(false);
                    Action<JObject> handler = frame => OnHelperUiRequest(run, frame);
                    _helper.SetUiRequestHandler(handler);
                    try
                    {
                        var response = await _helper.SendAsync(new JObject { ["type"] = LoginCommand, ["providerId"] = run.Provider }, _loginTimeout, run.Token).ConfigureAwait(false);
                        if (response.Success) succeeded = true;
                        else failure = LoginFailureText(run, response.Error);
                    }
                    finally { _helper.ClearUiRequestHandler(handler); }
                }
            }
            catch (OperationCanceledException) { /* Cancelled by the user or by shutdown: whoever cancelled set the state. */ }
            catch (ProviderSetupException ex) { failure = ex.Message; }
            catch (AcpRpcException ex) { failure = AcpRpcException.FromAgent(ex.Code).Message; }
            catch (FileNotFoundException) when (run.IsAcp)
            {
                failure = SetupText.Get("Antigravity CLI(agy.exe)를 찾지 못했어요. CLI를 설치하고 Visual Studio를 다시 시작하세요.",
                    "Antigravity CLI (agy.exe) was not found. Install the CLI and restart Visual Studio.");
            }
            catch (AuthHelperStartException) { failure = HelperStartText(); }
            catch (TimeoutException)
            {
                if (!run.IsAcp) _helper.Kill("the sign-in timed out");
                failure = SetupText.Get("로그인 시간이 초과되어 취소했습니다.", "Sign-in timed out and was cancelled.");
            }
            catch (Exception ex)
            {
                _logger.Warn("A provider sign-in failed: " + ex.GetType().Name);
                if (!run.Cancelled) failure = run.IsAcp
                    ? SetupText.Get("Antigravity CLI에 연결하지 못했습니다.", "Could not connect to Antigravity CLI.")
                    : SetupText.Get("로그인이 예기치 않게 종료되었습니다.", "Sign-in ended unexpectedly.");
            }

            await FinishLoginAsync(run, succeeded, failure).ConfigureAwait(false);
        }

        private string LoginFailureText(LoginRun run, string? omp)
        {
            // omp's own words stay (the page recognizes the "requires secret input / terminal" kind and offers the console sign-in), minus anything typed in.
            var text = SetupSanitize.Block(omp, 400);
            return SetupText.Get("로그인하지 못했습니다: ", "Sign-in failed: ")
                + (text == null ? SetupText.Get("이유를 알 수 없습니다.", "No reason was given.") : Scrub(run, text));
        }

        private async Task FinishLoginAsync(LoginRun run, bool succeeded, string? failure)
        {
            bool stopHelper;
            lock (_lock)
            {
                // Cancelled or shut down meanwhile: the canceller already set the state.
                if (_disposed || !ReferenceEquals(_run, run)) return;
                _run = null;
                stopHelper = _helperStale;
                _helperStale = false;
                _loginState = succeeded
                    ? new JObject { ["state"] = "succeeded", ["provider"] = run.Provider, ["message"] = SetupText.Get("로그인했습니다.", "Login completed.") }
                    : new JObject
                    {
                        ["state"] = "failed", ["provider"] = run.Provider,
                        ["message"] = failure ?? SetupText.Get("로그인하지 못했습니다.", "Sign-in failed."),
                    };
            }

            Publish();

            // What follows changes shared state (provider list, models): it waits for the other commands.
            try { await _commands.WaitAsync(_token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            var restart = false;
            try
            {
                if (stopHelper) await _helper.StopAsync().ConfigureAwait(false);
                if (succeeded && !run.IsAcp) restart = await AfterSignInAsync(run.Provider).ConfigureAwait(false);
                else
                {
                    if (stopHelper) ScheduleProvidersRefresh();
                    if (succeeded && NativeRunning)
                    {
                        // Discovery did not change native credentials. Fill a missing list, never invalidate a loaded one.
                        bool missing;
                        lock (_lock) missing = _models == null;
                        if (missing)
                        {
                            try { await ListModelsAsync(online: false).ConfigureAwait(false); }
                            catch (ProviderSetupException) { /* Publish the CLI rows alongside modelsError. */ }
                        }
                    }
                }
                Publish();
            }
            catch (OperationCanceledException) { /* Shutdown. */ }
            finally { _commands.Release(); }

            if (restart)
            {
                // The helper must be gone before the engine starts on the same profile (unless a new sign-in already uses it).
                bool busy;
                lock (_lock) busy = _run != null;
                if (!busy)
                {
                    try { await _helper.StopAsync().ConfigureAwait(false); }
                    catch (Exception) { _logger.Warn("The sign-in helper could not be stopped before the engine restart."); }
                }

                await RestartSafelyAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A sign-in stored a credential: the provider list is read again from the helper (which has it), and the engine either restarts
        /// (it is not running: returns true) or is asked for its models — when it lists the provider's models the change is live,
        /// otherwise a restart is recommended.
        /// </summary>
        private async Task<bool> AfterSignInAsync(string provider)
        {
            bool busy;
            lock (_lock) busy = _run != null; // Another sign-in already started: the helper is its.
            if (!busy)
            {
                try { await RefreshProvidersAsync().ConfigureAwait(false); }
                catch (ProviderSetupException) { /* providersError is published. */ }
                Publish();
            }

            lock (_lock)
            {
                _models = null;
                _modelsError = null;
            }

            // A CLI-only session has no running omp to query. A native session may have selected the CLI for chat.
            if (!NativeRunning && Acp?.Invoke() != null)
            {
                _credentialEpoch.NotifyModelListsChanged(this);
                return false;
            }

            // Discover account-specific models before other tabs re-read the shared catalog.
            if (_bridgeState() != BridgeState.Running)
            {
                _credentialEpoch.NotifyModelListsChanged(this);
                return true;
            }
            JArray? models = null;
            try { models = await FetchModelsAsync(ModelListRefresh.Reconcile).ConfigureAwait(false); }
            catch (ProviderSetupException) { /* Unknown: recommend a restart below. */ }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { _logger.Debug("The engine's models could not be read after a sign-in: " + ex.GetType().Name); }

            _credentialEpoch.NotifyModelListsChanged(this);
            if (models == null && _bridgeState() != BridgeState.Running) return true;
            // A sign-in method that stores as another provider unlocks that provider's models (StoredUnder).
            var unlocked = StoredUnder.TryGetValue(provider, out var storedAs) ? storedAs : provider;
            var listed = models != null && models.Any(model =>
                string.Equals((string?)model["provider"], provider, StringComparison.OrdinalIgnoreCase)
                || string.Equals((string?)model["provider"], unlocked, StringComparison.OrdinalIgnoreCase));

            // Not live in this engine: no engine of the window started before the sign-in has it (this one shows the restart notice).
            if (!listed) _credentialEpoch.Advance();

            return false;
        }

        // ---- sign-in requests of omp (on the helper's reader thread) ------------------------------------------------------

        private void OnHelperUiRequest(LoginRun run, JObject frame)
        {
            switch (frame.GetString("method"))
            {
                case OmpUiMethods.OpenUrl: HandleOpenUrl(run, frame); break;
                case OmpUiMethods.Notify: HandleProgress(run, frame); break;
                case OmpUiMethods.Input: HandlePrompt(run, frame); break;
                case OmpUiMethods.Cancel: HandlePromptWithdrawn(run, frame); break;
                case OmpUiMethods.Select:
                case OmpUiMethods.Confirm:
                case OmpUiMethods.Editor:
                    Decline(frame.GetString("id"));
                    break;
                // setStatus, setWidget, setTitle...: nothing to show.
            }
        }

        private bool IsCurrent(LoginRun run) => !_disposed && !run.Cancelled && ReferenceEquals(_run, run);

        /// <summary>Opens the provider's sign-in link.</summary>
        private void HandleOpenUrl(LoginRun run, JObject frame)
        {
            var launchUrl = frame.GetString("launchUrl");
            var target = BrowserUrl(!string.IsNullOrEmpty(launchUrl) ? launchUrl : frame.GetString("url"));
            var instructions = SetupSanitize.Block(frame.GetString("instructions"), 500);
            var open = false;
            lock (_lock)
            {
                if (!IsCurrent(run)) return;
                if (target != null && run.BrowserOpens < MaxBrowserOpensPerLogin)
                {
                    run.BrowserOpens++;
                    open = true;
                }
            }

            string? progress = null;
            if (target == null)
                progress = SetupText.Get("http(s) 주소가 아닌 링크는 열지 않았습니다.", "A link that is not an http(s) address was not opened.");
            else if (open)
            {
                try
                {
                    _openUrl(target);
                    _logger.Info("Opened the sign-in page of " + new Uri(target).Host + ".");
                }
                catch (Exception ex)
                {
                    _logger.Warn("The browser could not be opened for the sign-in: " + ex.GetType().Name);
                    progress = SetupText.Get("브라우저를 열지 못했습니다.", "The browser could not be opened.");
                }
            }

            lock (_lock)
            {
                if (!IsCurrent(run)) return;
                if (open || (target != null && _loginState["url"] == null)) _loginState["url"] = target;
                if (instructions != null) _loginState["instructions"] = Scrub(run, instructions);
                if (progress != null) _loginState["progress"] = progress;
            }

            Publish();
        }

        private void HandleProgress(LoginRun run, JObject frame)
        {
            var message = SetupSanitize.Block(frame.GetString("message"), 400);
            if (message == null) return;
            lock (_lock)
            {
                if (!IsCurrent(run)) return;
                _loginState["progress"] = Scrub(run, message);
            }

            Publish();
        }

        /// <summary>omp waits for typed input (e.g. the authorization code); the page answers with <c>answerPrompt</c>.</summary>
        private void HandlePrompt(LoginRun run, JObject frame)
        {
            var id = frame.GetString("id");
            if (!ValidPromptId(id)) return; // Nothing to answer with.
            var message = SetupSanitize.Block(frame.GetString("title") ?? frame.GetString("message"), 500);
            var placeholder = SetupSanitize.Line(frame.GetString("placeholder"), 200);
            string? replaced = null;
            var show = false;
            lock (_lock)
            {
                if (IsCurrent(run))
                {
                    show = true;
                    replaced = run.PromptId;
                    run.PromptId = id;
                    var prompt = new JObject
                    {
                        ["id"] = id,
                        ["message"] = message ?? SetupText.Get("로그인이 입력을 기다리고 있습니다.", "The sign-in is waiting for input."),
                    };
                    if (placeholder != null) prompt["placeholder"] = placeholder;
                    _loginState["prompt"] = prompt;
                }
            }

            if (!show) { Decline(id); return; }
            if (replaced != null && replaced != id) Decline(replaced);
            Publish();
        }

        /// <summary>omp withdrew a dialog it asked for (<c>cancel</c> request).</summary>
        private void HandlePromptWithdrawn(LoginRun run, JObject frame)
        {
            var target = frame.GetString("targetId");
            lock (_lock)
            {
                if (!IsCurrent(run) || target == null || run.PromptId != target) return;
                run.PromptId = null;
                _loginState.Remove("prompt");
            }

            Publish();
        }

        private void Decline(string? id)
        {
            if (!ValidPromptId(id)) return;
            try { _helper.SendFrameAsync(OmpCommands.ExtensionUiCancelled(id!), CancellationToken.None).Forget(_logger, "decline a sign-in dialog"); }
            catch (OmpBridgeException) { /* The helper ended meanwhile. */ }
        }

        private static bool ValidPromptId(string? id) => !string.IsNullOrEmpty(id) && id!.Length <= 200 && !id.Any(char.IsControl);

        /// <summary>The address omp asks to open, normalized (escaped) for the shell — or null when it is not an absolute http(s) address.</summary>
        internal static string? BrowserUrl(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var url = text!.Trim();
            if (url.Length > MaxUrlChars) return null;
            // Anything that would have to be escaped (or could end a quoted argument) is not a sign-in link.
            foreach (var c in url)
            {
                if (char.IsControl(c) || char.IsWhiteSpace(c) || c == '"' || c == '<' || c == '>' || c == '\\' || c == '^' || c == '`' || c == '{' || c == '}' || c == '|') return null;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
            if (string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)) return null;
            var normalized = uri.AbsoluteUri;
            return normalized.Length <= MaxUrlChars ? normalized : null;
        }

        // ---- answers and cancel -----------------------------------------------------------------------------------------

        /// <summary>Deliver a typed answer or a cancellation.</summary>
        private Task AnswerPromptAsync(JObject request)
        {
            var promptId = Text(request, "promptId");
            var token = request["value"];
            if (token != null && token.Type != JTokenType.Null && token.Type != JTokenType.String)
                throw new ProviderSetupException(SetupText.Get("입력 형식이 올바르지 않습니다.", "The input is invalid."));
            var value = (string?)token;

            if (value != null)
            {
                if (value.Length > 4096) throw new ProviderSetupException(SetupText.Get("입력이 너무 깁니다.", "The input is too long."));
                value = value.Trim();
            }

            lock (_lock)
            {
                var run = _run;
                if (run == null || !IsCurrent(run) || string.IsNullOrEmpty(promptId) || promptId != run.PromptId)
                    throw new ProviderSetupException(SetupText.Get("대기 중인 입력 요청이 없습니다.", "No sign-in input is being waited for."));
                if (!string.IsNullOrEmpty(value)) RememberAnswer(run, value!);
                run.PromptId = null;
                _loginState.Remove("prompt");
                // Capture the current helper connection before a concurrent cancel/new login can replace it.
                var frame = value == null ? OmpCommands.ExtensionUiCancelled(promptId!) : OmpCommands.ExtensionUiValue(promptId!, value);
                return DeliverPromptAnswerAsync(frame, run.Token);
            }
        }

        private async Task DeliverPromptAnswerAsync(JObject frame, CancellationToken token)
        {
            try { await _helper.SendFrameAsync(frame, token).ConfigureAwait(false); }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                throw new ProviderSetupException(SetupText.Get("입력을 전달하지 못했습니다.", "The input could not be delivered."));
            }
        }

        /// <summary>Remembers an answer so it can be scrubbed from texts; a pasted redirect link also contributes its query values.</summary>
        private static void RememberAnswer(LoginRun run, string value)
        {
            lock (run.Answers)
            {
                AddAnswer(run, value);
                var query = value.IndexOfAny(new[] { '?', '#' });
                if (query < 0) return;
                foreach (var pair in value.Substring(query + 1).Split('&', '#', '?'))
                {
                    var equals = pair.IndexOf('=');
                    if (equals < 0 || pair.Length - equals - 1 < 8) continue;
                    var raw = pair.Substring(equals + 1);
                    AddAnswer(run, raw);
                    try { AddAnswer(run, Uri.UnescapeDataString(raw)); }
                    catch (UriFormatException) { /* The raw value is already scrubbed. */ }
                }
            }
        }

        private static void AddAnswer(LoginRun run, string value)
        {
            if (value.Length >= MinScrubbedAnswerChars && !run.Answers.Contains(value)) run.Answers.Add(value);
        }

        private static string Scrub(LoginRun run, string text)
        {
            string[] answers;
            lock (run.Answers) answers = run.Answers.OrderByDescending(answer => answer.Length).ToArray();
            foreach (var answer in answers) text = text.Replace(answer, "***");
            return text;
        }

        /// <summary><c>cancelLogin</c>: ends the running sign-in (the helper process is killed; a console sign-in's console is closed).</summary>
        private void CancelLogin()
        {
            LoginRun? run;
            IProviderLoginProcess? console;
            var stale = false;
            lock (_lock)
            {
                run = _run;
                console = _login;
            }

            if (run == null && console == null) return;
            if (console != null)
            {
                try { console.Kill(); }
                catch (Exception) { throw new ProviderSetupException(SetupText.Get("로그인 콘솔을 종료하지 못했습니다.", "The login console could not be stopped.")); }
            }

            lock (_lock)
            {
                if (run != null && ReferenceEquals(_run, run))
                {
                    run.Cancelled = true;
                    _run = null;
                    // The process is about to end, and the next one starts with the current keys.
                    stale = _helperStale;
                    _helperStale = false;
                }
                else run = null;

                if (console != null && ReferenceEquals(_login, console)) _login = null;
                else console = null;
                if (run == null && console == null) return;
                _loginState["state"] = "idle";
                _loginState["message"] = SetupText.Get("로그인을 취소했습니다.", "Login cancelled.");
                _loginState.Remove("url");
                _loginState.Remove("instructions");
                _loginState.Remove("progress");
                _loginState.Remove("prompt");
            }

            if (run != null)
            {
                try { run.Cts.Cancel(); }
                catch (Exception) { /* A cancellation callback failed; the run is cancelled anyway. */ }
                if (!run.IsAcp || stale) _helper.Kill("the sign-in was cancelled");
                // A key changed during the sign-in: a loaded provider list is read again from a fresh helper.
                if (stale) ScheduleProvidersRefresh();
            }

            console?.Dispose();
        }

        // ---- console sign-in (fallback) -----------------------------------------------------------------------------------

        private static string ReadLoginProvider(JObject request, bool required)
        {
            var token = request["provider"];
            if (token != null && token.Type != JTokenType.String && token.Type != JTokenType.Null)
                throw new ProviderSetupException(SetupText.Get("로그인 공급자 ID 형식이 올바르지 않습니다.", "Login provider ID is invalid."));
            var provider = Text(request, "provider") ?? string.Empty;
            if (provider.Length == 0)
            {
                if (required) throw new ProviderSetupException(SetupText.Get("로그인할 공급자를 고르지 않았습니다.", "No provider was chosen."));
                return provider;
            }

            if (!SetupSanitize.IsProviderId(provider))
                throw new ProviderSetupException(SetupText.Get("로그인 공급자 ID 형식이 올바르지 않습니다.", "Login provider ID is invalid."));
            if (!IsNativeProvider(provider))
                throw new ProviderSetupException(SetupText.Get("이 계정은 POMP에서 관리할 수 없습니다. 공식 CLI를 사용하세요.", "POMP cannot manage this account. Use the official CLI."));
            return provider;
        }

        /// <summary><c>loginConsole</c>: <c>omp login [provider]</c> in its own console window (an empty provider is omp's own picker).</summary>
        private IProviderLoginProcess StartConsoleLogin(JObject request)
        {
            var provider = ReadLoginProvider(request, required: false);
            lock (_lock)
            {
                if (_disposed) throw new OperationCanceledException();
                if (_login != null || _run != null) throw new ProviderSetupException(SetupText.Get("이미 로그인이 진행 중입니다.", "A provider login is already running."));
                var resolution = ResolveEngine();
                if (resolution.ConfiguredPathProblem != null) throw new ProviderSetupException(OmpExecutableResolver.DescribeNotFound(resolution));
                if (!resolution.Found) throw new ProviderSetupException(OmpNotFoundText());
                try
                {
                    Directory.CreateDirectory(_environment.DataDirectory);
                    var launch = new OmpLaunchOptions { ExecutablePath = resolution.Path! };
                    launch.Arguments.Add("login");
                    if (provider.Length != 0) launch.Arguments.Add(provider);
                    SystemOmpProcessLauncher.BuildCommand(launch, out var fileName, out var arguments);
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = fileName, Arguments = arguments, WorkingDirectory = _environment.DataDirectory,
                        UseShellExecute = false, CreateNoWindow = false,
                        RedirectStandardInput = false, RedirectStandardOutput = false, RedirectStandardError = false,
                    };
                    SystemOmpProcessLauncher.CompletePath(startInfo, launch.ExecutablePath);
                    _login = _startLogin(startInfo);
                    _loginState = new JObject { ["state"] = "running", ["provider"] = provider };
                    return _login;
                }
                catch (Exception)
                {
                    _loginState = new JObject { ["state"] = "failed", ["provider"] = provider, ["message"] = SetupText.Get("로그인 창을 시작하지 못했습니다.", "The login window could not be started.") };
                    throw new ProviderSetupException(SetupText.Get("로그인 창을 시작하지 못했습니다.", "The login window could not be started."));
                }
            }
        }

        private async Task ObserveConsoleLoginAsync(IProviderLoginProcess process)
        {
            int? code = null;
            try { code = await process.Completion.ConfigureAwait(false); }
            catch (Exception) { /* Fixed, credential-free message below. */ }
            var restart = false;
            try { await _commands.WaitAsync(_token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            try
            {
                lock (_lock)
                {
                    if (_disposed || !ReferenceEquals(_login, process)) return;
                    _login = null;
                    _loginState["state"] = code == 0 ? "succeeded" : "failed";
                    _loginState["message"] = code == 0 ? SetupText.Get("로그인했습니다.", "Login completed.") : code.HasValue
                        ? SetupText.Get("로그인이 코드 {0}(으)로 끝났습니다.", "Sign-in ended with code {0}.", code.Value.ToString(CultureInfo.InvariantCulture))
                        : SetupText.Get("로그인 창의 종료 상태를 알 수 없습니다.", "The login window's exit status is unknown.");
                }

                process.Dispose();
                if (code == 0)
                {
                    restart = CredentialsChanged();
                    // Another process stored the credential: the helper's view of it is stale.
                    CredentialSourcesChanged();
                }

                Publish();
            }
            finally { _commands.Release(); }
            if (restart) await RestartSafelyAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Injectable login process; unlike the RPC child, it owns an interactive console and no redirected pipes.</summary>
    internal interface IProviderLoginProcess : IDisposable
    {
        Task<int> Completion { get; }
        void Kill();
    }

    /// <remarks>
    /// Deliberately not in a kill-on-close job object (unlike the RPC child): omp login opens the user's browser, which
    /// would otherwise be part of the job and be closed with it. Cancel and shutdown end the process tree as it is then: the npm
    /// <c>omp.cmd</c> is a cmd.exe whose child is the actual sign-in.
    /// </remarks>
    internal sealed class SystemProviderLoginProcess : IProviderLoginProcess
    {
        private readonly Process _process;
        private readonly TaskCompletionSource<int> _completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        private SystemProviderLoginProcess(Process process)
        {
            _process = process;
            process.Exited += OnExited;
        }

        public static IProviderLoginProcess Start(ProcessStartInfo startInfo)
        {
            var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            var login = new SystemProviderLoginProcess(process);
            try
            {
                if (!process.Start()) throw new InvalidOperationException("The login process did not start.");
                if (process.HasExited) login.OnExited(process, EventArgs.Empty);
                return login;
            }
            catch
            {
                try { if (!process.HasExited) process.Kill(); } catch (Exception) { }
                login.Dispose();
                throw new ProviderSetupException(SetupText.Get("로그인 창을 시작하지 못했습니다.", "The login window could not be started."));
            }
        }

        public Task<int> Completion => _completion.Task;

        public void Kill()
        {
            try
            {
                if (_process.HasExited) return;
                try { SystemOmpProcessLauncher.KillTree(_process.Id); }
                catch (Exception) { /* taskkill did not run: the login process itself is still ended below. */ }
                if (!_process.WaitForExit(1000)) _process.Kill();
            }
            catch (Exception ex) when ((ex is InvalidOperationException || ex is Win32Exception) && HasEnded()) { /* It ended by itself meanwhile. */ }
        }

        private bool HasEnded()
        {
            try { return _process.WaitForExit(1000); }
            catch (InvalidOperationException) { return true; } // Already disposed, which follows its end.
        }

        private void OnExited(object? sender, EventArgs e)
        {
            try { _completion.TrySetResult(_process.ExitCode); }
            catch (Exception) { _completion.TrySetException(new ProviderSetupException(SetupText.Get("로그인 종료 상태를 알 수 없습니다.", "The login exit status is unavailable."))); }
        }

        public void Dispose()
        {
            _process.Exited -= OnExited;
            _completion.TrySetCanceled();
            _process.Dispose();
        }
    }
}
