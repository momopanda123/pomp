using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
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
    // Which omp runs (docs/architecture.md "엔진 버전"): the official omp of this PC, installed when there is none.
    public sealed partial class PompSession
    {
        // Under _stateLock.
        private EngineInfoPayload? _engineInfo;
        // The version belongs to the executable. Providers belong to the running extension, even after a same-file restart.
        private (string Path, long Length, long Ticks) _engineStamp;
        private (string Path, long Length, long Ticks)? _probedEngineStamp;
        private bool _providerMetaRequested;
        private (string Id, long Sequence)? _providerMetaRequest;

        /// <summary>The omp to start: the one the options name, else the PC's own, installed on first use.</summary>
        private async Task<OmpExecutableResolution> ResolveEngineAsync(CancellationToken cancellationToken)
        {
            var resolution = await _installer.EnsureInstalledAsync(_settings.OmpExecutablePath, cancellationToken).ConfigureAwait(false);
            PublishEngineInfo(new EngineInfoPayload { Source = resolution.Source == "settings" ? "settings" : "installed", Path = resolution.Path }, resolution.Path!);
            return resolution;
        }

        // An in-place `omp update` keeps the path: the size and the write time tell that it is another engine.
        private static (string Path, long Length, long Ticks) EngineStamp(string path)
        {
            try
            {
                var file = new FileInfo(path);
                return (file.FullName.ToUpperInvariant(), file.Length, file.LastWriteTimeUtc.Ticks);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                return (path.ToUpperInvariant(), 0, 0);
            }
        }

        /// <summary>The version an <c>omp --version</c> run printed ("omp/18.8.6" → "18.8.6"), or null.</summary>
        private static string? ParseVersionOutput(string? output)
        {
            if (string.IsNullOrWhiteSpace(output)) return null;
            var match = Regex.Match(output, @"(?:^|[/\s v])(\d+\.\d+(?:\.\d+){0,2}(?:[-+][0-9A-Za-z.-]{1,40})?)", RegexOptions.CultureInvariant);
            return match.Success ? match.Groups[1].Value : null;
        }

        /// <summary>Publishes which omp runs; its version follows from a probe in the background when it is not known yet.</summary>
        private void PublishEngineInfo(EngineInfoPayload info, string path)
        {
            var stamp = EngineStamp(path);
            bool probe;
            lock (_stateLock)
            {
                // A restart of the same engine keeps the version found before.
                if (_engineStamp == stamp && _engineInfo?.Path == path) info.Version = _engineInfo.Version;

                _engineStamp = stamp;
                _engineInfo = info;
                probe = info.Version == null && _probedEngineStamp != stamp
                    && string.Equals(Path.GetFileNameWithoutExtension(path), "omp", StringComparison.OrdinalIgnoreCase);
                if (probe) _probedEngineStamp = stamp;
            }

            _ui.Post(UiMessageTypes.EngineInfo, info, UiDelivery.State);
            // Nothing waits for the version, so not even starting the process may hold up the chat's own engine.
            if (probe) Task.Run(() => ProbeEngineVersionAsync(path, stamp)).Forget(_logger, "omp version check");
        }

        /// <summary>Runs <c>omp --version</c> once, so the page and the log can show which version runs.</summary>
        private async Task ProbeEngineVersionAsync(string path, (string Path, long Length, long Ticks) stamp)
        {
            var launch = new OmpLaunchOptions { ExecutablePath = path, WorkingDirectory = Path.GetFullPath(_environment.DataDirectory) };
            launch.Arguments.Add("--version");
            string? version;
            try
            {
                Directory.CreateDirectory(launch.WorkingDirectory);
                var output = await OmpUsageRunner.RunAsync(_processLauncher, launch, _options.EngineStartTimeout, 64 * 1024, _logger, _disposeCts.Token).ConfigureAwait(false);
                version = ParseVersionOutput(output);
            }
            catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.Warn("Could not read the omp version of " + path + ": " + ex.Message);
                version = null;
            }

            if (version == null)
            {
                // The next start asks again.
                lock (_stateLock) if (_probedEngineStamp == stamp) _probedEngineStamp = null;
                return;
            }
            _logger.Info("omp engine " + path + " reports version " + version + ".");
            EngineInfoPayload? updated = null;
            lock (_stateLock)
            {
                if (_engineInfo != null && _engineStamp == stamp)
                {
                    updated = new EngineInfoPayload { Source = _engineInfo.Source, Version = version, Path = path };
                    _engineInfo = updated;
                }
            }

            if (updated != null) _ui.Post(UiMessageTypes.EngineInfo, updated, UiDelivery.State);
        }

        // ---- provider catalog of the running omp ---------------------------------------------------------------------------

        private void ResetProviderRequestLocked()
        {
            _providerMetaRequested = false;
            _providerMetaRequest = null;
        }

        /// <summary>Asks for the catalog on the command queue: a conversation being recovered must not get another prompt in between.</summary>
        private void RequestProviderCatalog()
        {
            lock (_stateLock)
                if (_providerMetaRequested || !HasEngineCommandLocked(OmpProviderCatalog.Command)) return;
            _commands.Enqueue(RequestProviderCatalogAsync);
        }

        /// <summary>Asks the extension once per engine for omp's sign-in entries its RPC does not describe.</summary>
        private async Task RequestProviderCatalogAsync()
        {
            OmpConnection connection;
            string request;
            CancellationToken epoch;
            lock (_stateLock)
            {
                // OnRunning queues this again behind the recovery.
                if (_recoveryStatus == "restoring") return;
                if (_bridgeState.State != BridgeState.Running || _epochConnection is not { } current || _engineInfo?.Path == null ||
                    _providerMetaRequested || !HasEngineCommandLocked(OmpProviderCatalog.Command)) return;
                connection = current;
                epoch = _epoch.Token;
                request = Guid.NewGuid().ToString("N");
                _providerMetaRequested = true;
                _providerMetaRequest = (request, ProviderSetup.BeginCatalogRequest());
            }
            var accepted = false;
            try
            {
                // An extension command runs at once; the user's next message waits behind it, so not for the whole prompt timeout.
                var response = await connection.SendCommandAsync(OmpCommands.Prompt("/" + OmpProviderCatalog.Command + " " + request), TimeSpan.FromSeconds(10), epoch).ConfigureAwait(false);
                accepted = response.Success;
                if (!accepted) _logger.Debug("omp refused the provider catalog request: " + response.Error);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { _logger.Debug("Provider catalog request failed: " + ex.Message); }
            finally
            {
                // Asked again with the next command list, also of a restarted engine.
                if (!accepted)
                    lock (_stateLock)
                    {
                        if (_providerMetaRequest?.Id == request) ResetProviderRequestLocked();
                    }
            }
        }

        private bool HandleProviderMetaNotification(string? message, OmpConnection? origin)
        {
            if (!OmpProviderCatalog.IsAnswer(message)) return false;
            // Consume malformed and late answers too: they never belong in the transcript.
            if (OmpProviderCatalog.ParseAnswer(message!) is not { } answer)
            {
                _logger.Debug("Ignored a malformed provider catalog.");
                return true;
            }
            long sequence;
            lock (_stateLock)
            {
                if (origin == null || origin.IsClosed || !ReferenceEquals(origin, _epochConnection) ||
                    _providerMetaRequest is not { } request || answer.GetString("requestId") != request.Id) return true;
                sequence = request.Sequence;
                _providerMetaRequest = null;
            }
            _providerSetup.ApplyCatalog(answer, sequence);
            return true;
        }
    }
}
