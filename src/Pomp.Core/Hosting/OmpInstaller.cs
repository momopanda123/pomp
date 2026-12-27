using System;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;

namespace Pomp.Hosting
{
    /// <summary>
    /// Installs the official omp when the PC has none: first the standalone installer (<c>omp.sh/install.ps1</c>), then, when omp
    /// is still missing, bun (<c>bun.sh/install.ps1</c>) and <c>bun install -g</c>. One install runs at a time per process, and a
    /// failed one is not repeated before the cooldown has passed. An explicitly configured path that is broken is never replaced.
    /// Only the reviewed bytes of a script run: a download with another SHA-256 ends the install without the next step.
    /// </summary>
    internal sealed class OmpInstaller
    {
        // omp.sh and bun.sh serve these repository files from a moving branch; a commit's file never changes, so the hash stays valid.
        // To move to a newer script: review it, then change commit and SHA-256 (of the raw bytes) together.
        internal static readonly InstallScript OfficialOmpScript = new InstallScript(
            "https://raw.githubusercontent.com/can1357/oh-my-pi/5ce928e04655d6f912bb479c0a612fe44bcd773a/scripts/install.ps1",
            "281b867223c71e2a572c3be40965f3d7f73a4f880bb5ea1ea33897bb70d89bd6");
        internal static readonly InstallScript OfficialBunScript = new InstallScript(
            "https://raw.githubusercontent.com/oven-sh/bun/9510e74152073d850a18758ca41114d8f214ffa6/src/runtime/cli/install.ps1",
            "11195a540a5e7ce6c6992e044b8c0dde17dbb254448098a24d21dd878c796daa");
        private const int MaxScriptBytes = 1024 * 1024;
        private const string OmpPackage = "@oh-my-pi/pi-coding-agent";
        private const int MaxOutputBytes = 64 * 1024;
        private const int MaxLoggedChars = 2000;

        private static readonly SemaphoreSlim SharedInstallGate = new SemaphoreSlim(1, 1);

        // The last failure belongs to the gate, not to one installer: every caller of the shared gate honours the same cooldown.
        private static readonly ConditionalWeakTable<SemaphoreSlim, Failure> Failures = new ConditionalWeakTable<SemaphoreSlim, Failure>();

        private readonly OmpExecutableResolver _resolver;
        private readonly IOmpProcessLauncher _launcher;
        private readonly IPompLogger _logger;
        private readonly TimeSpan _timeout;
        private readonly TimeSpan _failureCooldown;
        private readonly Func<DateTime> _utcNow;
        private readonly SemaphoreSlim _gate;
        private readonly Func<string, CancellationToken, Task<byte[]>> _download;
        private readonly InstallScript _ompScript;
        private readonly InstallScript _bunScript;

        /// <param name="timeout">
        /// Limit of each script download and each install process. Default 15 min, what the official script allows for the download:
        /// omp.exe is about 370 MB, which takes minutes on a slow line.
        /// </param>
        /// <param name="failureCooldown">How long a failure is repeated without running anything (default 60 s).</param>
        /// <param name="utcNow">Clock of the cooldown (tests inject one).</param>
        /// <param name="gate">Serializes installs and owns the cooldown; default is process-wide (tests isolate with their own).</param>
        /// <param name="download">Reads the raw bytes behind a URL (tests stay offline).</param>
        /// <param name="ompScript">The standalone installer; default <see cref="OfficialOmpScript"/>.</param>
        /// <param name="bunScript">bun's installer; default <see cref="OfficialBunScript"/>.</param>
        public OmpInstaller(
            OmpExecutableResolver resolver,
            IOmpProcessLauncher launcher,
            IPompLogger logger,
            TimeSpan? timeout = null,
            TimeSpan? failureCooldown = null,
            Func<DateTime>? utcNow = null,
            SemaphoreSlim? gate = null,
            Func<string, CancellationToken, Task<byte[]>>? download = null,
            InstallScript? ompScript = null,
            InstallScript? bunScript = null)
        {
            _resolver = resolver;
            _launcher = launcher;
            _logger = logger;
            _timeout = timeout ?? TimeSpan.FromMinutes(15);
            _failureCooldown = failureCooldown ?? TimeSpan.FromSeconds(60);
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
            _gate = gate ?? SharedInstallGate;
            _download = download ?? DownloadAsync;
            _ompScript = ompScript ?? OfficialOmpScript;
            _bunScript = bunScript ?? OfficialBunScript;
        }

        /// <returns>A resolution that found omp.</returns>
        /// <exception cref="OmpBridgeException">The configured path is broken, or omp could not be installed.</exception>
        public async Task<OmpExecutableResolution> EnsureInstalledAsync(string? configuredPath, CancellationToken cancellationToken)
        {
            var resolution = _resolver.Resolve(configuredPath, includeRegistryPath: true);
            if (resolution.Found && resolution.ConfiguredPathProblem == null)
            {
                return resolution;
            }

            if (!string.IsNullOrWhiteSpace(configuredPath) && resolution.ConfiguredPathProblem != null)
            {
                throw new OmpBridgeException(OmpExecutableResolver.DescribeNotFound(resolution));
            }

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                resolution = _resolver.Resolve(configuredPath, includeRegistryPath: true);
                if (resolution.Found)
                {
                    return resolution;
                }

                var failure = Failures.GetOrCreateValue(_gate);
                if (failure.Message != null && _utcNow() - failure.At < _failureCooldown)
                {
                    throw new OmpBridgeException(failure.Message);
                }

                try { resolution = await InstallAsync(cancellationToken).ConfigureAwait(false); }
                catch (ScriptMismatchException ex) { _logger.Error(ex.Message); }
                if (resolution.Found)
                {
                    failure.Message = null;
                    _logger.Info("omp installed: " + resolution.Path);
                    return resolution;
                }

                failure.At = _utcNow();
                failure.Message = PompLanguage.Pick(
                    "POMP 에이전트(omp)를 자동으로 설치하지 못했어요. https://omp.sh 안내대로 설치하거나 옵션에서 실행 파일 경로를 지정해 주세요.",
                    "The POMP agent (omp) could not be installed automatically. Install it from https://omp.sh or set the executable path in the options.");
                _logger.Error("Automatic omp install failed. Searched: " + string.Join("; ", resolution.Searched));
                throw new OmpBridgeException(failure.Message);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Each step is judged by whether omp can be found afterwards, not by the exit code of its script.</summary>
        private async Task<OmpExecutableResolution> InstallAsync(CancellationToken cancellationToken)
        {
            await RunScriptAsync("omp installer", _ompScript, cancellationToken).ConfigureAwait(false);
            var resolution = _resolver.Resolve(null, includeRegistryPath: true);
            if (resolution.Found)
            {
                return resolution;
            }

            var bun = _resolver.ResolveBun(includeRegistryPath: true);
            if (bun == null)
            {
                await RunScriptAsync("bun installer", _bunScript, cancellationToken).ConfigureAwait(false);
                bun = _resolver.ResolveBun(includeRegistryPath: true);
                if (bun == null)
                {
                    return resolution;
                }
            }

            var install = Launch(bun);
            install.Arguments.Add("install");
            install.Arguments.Add("-g");
            install.Arguments.Add(OmpPackage);
            await RunAsync("bun install -g", install, null, cancellationToken).ConfigureAwait(false);
            return _resolver.Resolve(null, includeRegistryPath: true);
        }

        /// <summary>Downloads a script and runs those very bytes. A failed download is only logged, like a failed run.</summary>
        private async Task RunScriptAsync(string step, InstallScript script, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] content;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                limit.CancelAfter(_timeout);
                Task<byte[]>? download = null;
                try
                {
                    download = _download(script.Url, limit.Token);
                    content = await download.WithCancellation(limit.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is System.Net.WebException ||
                    ex is IOException || ex is OperationCanceledException || ex is TimeoutException)
                {
                    download?.Observe();
                    cancellationToken.ThrowIfCancellationRequested();
                    _logger.Warn(step + " could not be downloaded.", ex);
                    return;
                }
            }

            var actual = Sha256(content);
            if (actual != script.Sha256)
            {
                throw new ScriptMismatchException(step + " was not run: " + script.Url + " has SHA-256 " + actual + ", expected " + script.Sha256 + ".");
            }

            await RunAsync(step, PowerShellScript(script), content, cancellationToken).ConfigureAwait(false);
        }

        private static string Sha256(byte[] content)
        {
            using (var sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(content)).Replace("-", "").ToLowerInvariant();
            }
        }

        private static async Task<byte[]> DownloadAsync(string url, CancellationToken cancellationToken)
        {
            // Older Windows defaults to TLS 1.0, which the servers refuse.
            using (var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, SslProtocols = SslProtocols.Tls12 })
            using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(1), MaxResponseContentBufferSize = MaxScriptBytes })
            using (var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// PowerShell that runs the script it gets on stdin. No file is written that could be swapped, and base64 keeps the bytes
        /// intact whatever the console code page is. It checks the hash again, as a write cut short would leave a runnable part.
        /// </summary>
        private static OmpLaunchOptions PowerShellScript(InstallScript script)
        {
            var launch = Launch(PowerShellPath());
            launch.Arguments.Add("-NoProfile");
            launch.Arguments.Add("-NonInteractive");
            launch.Arguments.Add("-Command");
            // Windows PowerShell 5.1 downloads many times slower while it draws the progress bar, past the time limit for omp's binary.
            // Older Windows defaults to TLS 1.0, which the servers refuse. Its output is read as UTF-8; an unset encoding must not stop the install.
            launch.Arguments.Add("$input | & { $ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'; " +
                "[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12; " +
                "try { [Console]::OutputEncoding = [Text.Encoding]::UTF8; } catch { }; " +
                "$pompScript = [Convert]::FromBase64String(-join $input); " +
                "$pompHash = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($pompScript)).Replace('-', ''); " +
                "if ($pompHash -ne '" + script.Sha256 + "') { throw 'The install script arrived damaged.' }; " +
                "& ([ScriptBlock]::Create([Text.Encoding]::UTF8.GetString($pompScript))) }");
            return launch;
        }

        /// <summary>The 64-bit PowerShell also from a 32-bit Visual Studio (2017, 2019), whose System32 is redirected to the 32-bit one.</summary>
        private static string PowerShellPath()
        {
            const string relative = @"WindowsPowerShell\v1.0\powershell.exe";
            if (Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess)
            {
                var native = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Sysnative", relative);
                if (File.Exists(native)) return native;
            }

            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), relative);
        }

        // Not the solution folder: bun would pick up its bunfig.toml / .npmrc.
        private static OmpLaunchOptions Launch(string executable) => new OmpLaunchOptions
        {
            ExecutablePath = executable,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };

        /// <summary>Writes the script, if any, and ends stdin.</summary>
        private static void Feed(Stream stdin, byte[]? script)
        {
            try
            {
                using (stdin)
                {
                    if (script == null) return;
                    var text = Encoding.ASCII.GetBytes(Convert.ToBase64String(script));
                    stdin.Write(text, 0, text.Length);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException)
            {
                // The process may have exited while reading. The child also checks for incomplete input.
            }
        }

        /// <summary>Runs one install process to its end, the time limit or cancellation; failures are only logged.</summary>
        private async Task RunAsync(string step, OmpLaunchOptions launch, byte[]? script, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _logger.Info("Installing omp: running " + step + ".");
            IOmpProcess process;
            try { process = _launcher.Start(launch); }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _logger.Warn(step + " could not be started.", ex);
                return;
            }

            using (process)
            {
                var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                EventHandler onExited = (sender, e) => exited.TrySetResult(true);
                process.Exited += onExited;
                try
                {
                    if (process.HasExited) exited.TrySetResult(true);
                    // On its own thread: the script is larger than the pipe, so writing waits until the process reads or is killed.
                    var stdin = Task.Run(() => Feed(process.StandardInput, script));
                    var stdout = OmpUsageRunner.ReadBoundedAsync(process.StandardOutput, MaxOutputBytes, null);
                    var stderr = OmpUsageRunner.ReadBoundedAsync(process.StandardError, MaxOutputBytes, null);
                    var all = Task.WhenAll(stdin, stdout, stderr, exited.Task);
                    using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    {
                        limit.CancelAfter(_timeout);
                        try { await all.WithCancellation(limit.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException)
                        {
                            try { process.Kill(); }
                            catch (Exception ex) { _logger.Debug("Killing " + step + " failed: " + ex.GetType().Name); }
                            all.Observe();
                            cancellationToken.ThrowIfCancellationRequested();
                            _logger.Warn(step + " timed out.");
                            return;
                        }
                    }

                    var code = process.ExitCode;
                    if (code.HasValue && code.Value != 0)
                    {
                        var output = stderr.Result.Length > 0 ? stderr.Result : stdout.Result;
                        var text = Encoding.UTF8.GetString(output).Trim();
                        if (text.Length > MaxLoggedChars) text = text.Substring(text.Length - MaxLoggedChars);
                        _logger.Warn(step + " exited with code " + code.Value + ": " + text);
                    }
                }
                finally { process.Exited -= onExited; }
            }
        }

        /// <summary>An install script pinned to its reviewed content.</summary>
        internal sealed class InstallScript
        {
            /// <param name="sha256">Lower-case hex SHA-256 of the raw bytes.</param>
            public InstallScript(string url, string sha256)
            {
                Url = url;
                Sha256 = sha256;
            }

            public string Url { get; }
            public string Sha256 { get; }
        }

        /// <summary>A downloaded script is not the pinned one; no further install step may follow.</summary>
        private sealed class ScriptMismatchException : Exception
        {
            public ScriptMismatchException(string message) : base(message) { }
        }

        private sealed class Failure
        {
            public DateTime At;
            public string? Message;
        }
    }
}
