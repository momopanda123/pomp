using System;
using System.Collections.Concurrent;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Protocol;

namespace Pomp.Hosting
{
    // Saved model servers (local ones and other PCs' shares) list their models when the engine starts. Before a model list is read the
    // host asks the POMP extension to read the servers again (extensions/local-models.ts, /pomp-local-models): a model another PC no
    // longer shares (it signed out of that provider) goes, a new one comes, without a restart.
    public sealed partial class PompSession
    {
        private const string LocalModelsCommand = "pomp-local-models";
        private const string LocalModelsResultPrefix = "pomp-local-models-result:";
        private static readonly TimeSpan LocalModelsTimeout = TimeSpan.FromSeconds(10);
        private readonly ConcurrentDictionary<string, LocalModelsTicket> _localModelTickets = new ConcurrentDictionary<string, LocalModelsTicket>(StringComparer.Ordinal);

        /// <summary>
        /// Ordinary listings poll only saved servers. A sign-in or another tab's refresh also replays the account catalog.
        /// Only the user's refresh bypasses omp's discovery cache; do not report a cached list as a successful live refresh.
        /// </summary>
        private async Task RefreshModelSourcesAsync(ModelListRefresh refresh, CancellationToken token)
        {
            if (refresh == ModelListRefresh.SavedServers && _providerCredentials.LocalServersLaunchValue() == null) return;
            var online = refresh == ModelListRefresh.Online;
            if (!_settings.LoadOmpExtensions)
            {
                if (online) throw new ProviderSetupException(SetupText.Get("모델 목록을 새로 고치려면 POMP 확장을 켜 주세요.", "Enable POMP extensions to refresh the model list."));
                return;
            }
            OmpConnection? connection;
            lock (_stateLock)
            {
                connection = _info.IsStreaming || _sessionSwitchUncertain ? null : _epochConnection;
            }
            if (connection == null)
            {
                if (online) throw new ProviderSetupException(SetupText.Get("대화가 준비되면 모델 목록을 다시 새로 고쳐 주세요.", "Refresh the model list once the conversation is idle."));
                return;
            }
            var option = online ? " online" : refresh == ModelListRefresh.Reconcile ? " cached" : "";
            var id = Guid.NewGuid().ToString("N");
            var ticket = new LocalModelsTicket(connection);
            _localModelTickets[id] = ticket;
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    timeout.CancelAfter(LocalModelsTimeout);
                    await RequireEngineCommandsAsync(connection, timeout.Token, LocalModelsCommand).ConfigureAwait(false);
                    var response = await connection.SendCommandAsync(OmpCommands.Prompt("/" + LocalModelsCommand + " " + id + option), LocalModelsTimeout, timeout.Token).ConfigureAwait(false);
                    if (!response.Success) throw new InvalidOperationException("The engine rejected the model list refresh.");
                    await ticket.Completion.Task.WithCancellation(timeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested && (ex is OperationCanceledException || ex is InvalidOperationException || ex is OmpBridgeException || ex is TimeoutException))
            {
                _logger.Debug("The model list was not refreshed: " + ex.GetType().Name);
                if (online) throw new ProviderSetupException(SetupText.Get("모델 목록을 새로 고치지 못했습니다.", "The model list could not be refreshed."));
            }
            finally { _localModelTickets.TryRemove(id, out _); }
        }

        /// <summary>The extension's answer to <see cref="RefreshModelSourcesAsync"/>; never shown in the chat.</summary>
        private bool HandleLocalModelsNotification(string? message, OmpConnection? origin)
        {
            if (message == null || !message.StartsWith(LocalModelsResultPrefix, StringComparison.Ordinal)) return false;
            if (message.Length > 4096) return true;
            try
            {
                var payload = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(message.Substring(LocalModelsResultPrefix.Length))));
                var id = (string?)payload["id"];
                if (id != null && _localModelTickets.TryGetValue(id, out var ticket) && ReferenceEquals(ticket.Origin, origin))
                {
                    if ((bool?)payload["failed"] == true) ticket.Completion.TrySetException(new InvalidOperationException("Model discovery failed."));
                    else ticket.Completion.TrySetResult(true);
                }
            }
            catch (Exception ex) when (ex is FormatException || ex is JsonException || ex is InvalidCastException) { _logger.Debug("Ignored a malformed model server refresh result."); }
            return true;
        }

        private sealed class LocalModelsTicket
        {
            public LocalModelsTicket(OmpConnection origin) { Origin = origin; }
            public OmpConnection Origin { get; }
            public TaskCompletionSource<bool> Completion { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
