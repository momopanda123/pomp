using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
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
using Pomp.Ui;

namespace Pomp.Hosting
{
    // Saved model servers (local ones and other PCs' shares) list their models when the engine starts. Before a model list is read the
    // host asks the POMP extension to read the servers again (extensions/local-models.ts, /pomp-local-models): a model another PC no
    // longer shares (it signed out of that provider) goes, a new one comes, without a restart.
    public sealed partial class PompSession
    {
        private const string LocalModelsCommand = "pomp-local-models";
        private const string LocalModelsResultPrefix = "pomp-local-models-result:";
        private const string LocalModelsStatusPrefix = "pomp-local-models-status:";
        private const string LocalModelsUnreachablePrefix = "pomp-local-models-unreachable:";
        // A status reply repeats the saved addresses (up to 3 UTF-8 bytes per UTF-16 unit), plus per-row status and Base64.
        private const int MaxLocalModelsPayloadChars = 256 * 1024;
        private static readonly TimeSpan LocalModelsTimeout = TimeSpan.FromSeconds(10);
        private readonly ConcurrentDictionary<string, LocalModelsTicket> _localModelTickets = new ConcurrentDictionary<string, LocalModelsTicket>(StringComparer.Ordinal);

        /// <summary>
        /// Ordinary listings poll only saved servers. A sign-in or another tab's refresh also replays the account catalog.
        /// Only the user's refresh bypasses omp's discovery cache; do not report a cached list as a successful live refresh.
        /// </summary>
        private async Task RefreshModelSourcesAsync(ModelListRefresh refresh, CancellationToken token)
        {
            var pendingLocalSync = LocalServersSyncPending || refresh == ModelListRefresh.SyncLocalServers;
            if (refresh == ModelListRefresh.SavedServers && !pendingLocalSync && _providerCredentials.LocalServersLaunchValue() == null) return;
            var online = refresh == ModelListRefresh.Online;
            if (!_settings.LoadOmpExtensions)
            {
                if (online || pendingLocalSync) throw new ProviderSetupException(SetupText.Get("모델 목록을 새로 고치려면 POMP 확장을 켜 주세요.", "Enable POMP extensions to refresh the model list."));
                return;
            }
            OmpConnection? connection;
            string? syncToken;
            lock (_stateLock)
            {
                connection = _info.IsStreaming || _sessionSwitchUncertain ? null : _epochConnection;
                syncToken = _localModelsToken;
            }
            if (connection == null)
            {
                if (online || pendingLocalSync) throw new ProviderSetupException(SetupText.Get("대화가 준비되면 모델 목록을 다시 새로 고쳐 주세요.", "Refresh the model list once the conversation is idle."));
                return;
            }
            var option = online ? " online" : refresh == ModelListRefresh.Reconcile ? " cached" : "";
            var id = Guid.NewGuid().ToString("N");
            var syncArg = "";
            var targetGeneration = 0;
            if (pendingLocalSync)
            {
                // Capture generation before reading the store: any concurrent edit advances it further and stays pending.
                targetGeneration = _credentialEpoch.LocalServersGeneration;
                var syncJson = _providerCredentials.NonSharedLocalServersSyncValue();
                if (string.IsNullOrEmpty(syncToken) || syncJson == null)
                    throw new ProviderSetupException(SetupText.Get("로컬 서버 변경 사항을 적용할 수 없습니다.", "Local server changes could not be applied."));
                var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(syncJson));
                var signature = SignLocalModelsSync(syncToken!, id, encoded);
                syncArg = " sync " + signature + " " + encoded;
            }
            var ticket = new LocalModelsTicket(connection);
            _localModelTickets[id] = ticket;
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    timeout.CancelAfter(LocalModelsTimeout);
                    await RequireEngineCommandsAsync(connection, timeout.Token, LocalModelsCommand).ConfigureAwait(false);
                    var response = await connection.SendCommandAsync(OmpCommands.Prompt("/" + LocalModelsCommand + " " + id + option + syncArg), LocalModelsTimeout, timeout.Token).ConfigureAwait(false);
                    if (!response.Success) throw new InvalidOperationException("The engine rejected the model list refresh.");
                    await ticket.Completion.Task.WithCancellation(timeout.Token).ConfigureAwait(false);
                    if (pendingLocalSync)
                    {
                        lock (_stateLock)
                        {
                            if (ReferenceEquals(_epochConnection, connection) && targetGeneration > _syncedLocalServersGeneration)
                                Volatile.Write(ref _syncedLocalServersGeneration, targetGeneration);
                        }
                    }
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested && (ex is OperationCanceledException || ex is InvalidOperationException || ex is OmpBridgeException || ex is TimeoutException))
            {
                _logger.Debug("The model list was not refreshed: " + ex.GetType().Name);
                if (online || pendingLocalSync) throw new ProviderSetupException(SetupText.Get("모델 목록을 새로 고치지 못했습니다.", "The model list could not be refreshed."));
            }
            finally { _localModelTickets.TryRemove(id, out _); }
        }

        internal static string CreateLocalModelsToken()
        {
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return HexLower(bytes);
        }

        internal static string SignLocalModelsSync(string token, string requestId, string encodedPayload)
        {
            var key = Encoding.UTF8.GetBytes(token);
            var data = Encoding.UTF8.GetBytes(requestId + "\n" + encodedPayload);
            try
            {
                using (var hmac = new HMACSHA256(key)) return HexLower(hmac.ComputeHash(data));
            }
            finally
            {
                Array.Clear(key, 0, key.Length);
                Array.Clear(data, 0, data.Length);
            }
        }

        private static string HexLower(byte[] bytes)
        {
            var chars = new char[bytes.Length * 2];
            const string hex = "0123456789abcdef";
            for (var i = 0; i < bytes.Length; i++)
            {
                chars[i * 2] = hex[bytes[i] >> 4];
                chars[i * 2 + 1] = hex[bytes[i] & 0x0F];
            }
            return new string(chars);
        }

        /// <summary>The extension's answer to <see cref="RefreshModelSourcesAsync"/>, startup server status, or a fast local-server disconnect report; raw payloads are never shown in chat.</summary>
        private bool HandleLocalModelsNotification(string? message, OmpConnection? origin)
        {
            if (message == null) return false;
            if (message.StartsWith(LocalModelsUnreachablePrefix, StringComparison.Ordinal))
            {
                HandleLocalModelUnreachable(message.Substring(LocalModelsUnreachablePrefix.Length), origin);
                return true;
            }
            if (message.StartsWith(LocalModelsStatusPrefix, StringComparison.Ordinal))
            {
                HandleLocalModelStatuses(message.Substring(LocalModelsStatusPrefix.Length), origin);
                return true;
            }
            if (!message.StartsWith(LocalModelsResultPrefix, StringComparison.Ordinal)) return false;
            if (message.Length > MaxLocalModelsPayloadChars) return true;
            try
            {
                var payload = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(message.Substring(LocalModelsResultPrefix.Length))));
                var id = (string?)payload["id"];
                if (id != null && _localModelTickets.TryGetValue(id, out var ticket) && ReferenceEquals(ticket.Origin, origin))
                {
                    if (payload["statuses"] is JArray statusArray)
                        _providerSetup.UpdateLocalServerStatuses(ParseLocalServerStatuses(statusArray), publish: false);
                    if ((bool?)payload["failed"] == true) ticket.Completion.TrySetException(new InvalidOperationException("Model discovery failed."));
                    else ticket.Completion.TrySetResult(true);
                }
            }
            catch (Exception ex) when (ex is FormatException || ex is JsonException || ex is InvalidCastException) { _logger.Debug("Ignored a malformed model server refresh result."); }
            return true;
        }

        private void HandleLocalModelStatuses(string encoded, OmpConnection? origin)
        {
            if (encoded.Length > MaxLocalModelsPayloadChars) return;
            lock (_stateLock)
            {
                if (origin != null && (origin.IsClosed || !ReferenceEquals(origin, _epochConnection))) return;
            }
            try
            {
                var payload = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(encoded)));
                if (payload["statuses"] is JArray statusArray)
                    _providerSetup.UpdateLocalServerStatuses(ParseLocalServerStatuses(statusArray), publish: true);
            }
            catch (Exception ex) when (ex is FormatException || ex is JsonException || ex is InvalidCastException)
            {
                _logger.Debug("Ignored a malformed local model status snapshot.");
            }
        }

        private void HandleLocalModelUnreachable(string encoded, OmpConnection? origin)
        {
            if (encoded.Length > 8192) return;
            string text;
            string? provider;
            string? code;
            try
            {
                var payload = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(encoded)));
                provider = (string?)payload["provider"];
                code = (string?)payload["code"];
                text = FormatUnreachableServerMessage(
                    (string?)payload["name"],
                    (string?)payload["address"],
                    (string?)payload["host"],
                    (int?)payload["port"] ?? 0,
                    code,
                    (string?)payload["detail"]);
            }
            catch (Exception ex) when (ex is FormatException || ex is JsonException || ex is InvalidCastException)
            {
                _logger.Debug("Ignored a malformed local model disconnect report.");
                return;
            }

            var normalizedCode = (code ?? string.Empty).Trim().ToUpperInvariant();
            var configGone = normalizedCode == "SERVER_REMOVED" || normalizedCode == "SERVER_CHANGED";
            var error = new UiErrorInfo { Code = "connection_failed", Message = text, Retryable = !configGone };
            var attached = false;
            lock (_stateLock)
            {
                if (origin != null && (origin.IsClosed || !ReferenceEquals(origin, _epochConnection))) return;
                var turn = _turns.Values.FirstOrDefault(t => origin == null || t.Connection == null || ReferenceEquals(t.Connection, origin));
                if (turn != null)
                {
                    turn.DisconnectError = error;
                    attached = true;
                }
            }

            if (!configGone && !string.IsNullOrWhiteSpace(provider))
                _providerSetup.MarkLocalServerOffline(provider!, code);
            _logger.Warn("Local model server unreachable: " + text);
            if (!attached) PostNotice("error", text);
        }

        internal static IReadOnlyList<LocalServerStatusEntry> ParseLocalServerStatuses(JArray? array)
        {
            var list = new List<LocalServerStatusEntry>();
            if (array == null) return list;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var token in array)
            {
                if (list.Count >= 500) break;
                if (!(token is JObject row)) continue;
                var id = (string?)row["id"];
                var address = (string?)row["address"];
                var status = (string?)row["status"];
                if (string.IsNullOrWhiteSpace(id) || id!.Length > 64 || !id.StartsWith("local-", StringComparison.Ordinal) || !seen.Add(id)) continue;
                if (string.IsNullOrWhiteSpace(address) || address!.Length > 2048 || address.Any(char.IsControl)) continue;
                if (status != "online" && status != "offline") continue;
                var models = (int?)row["models"] ?? 0;
                if (models < 0) models = 0;
                var code = (string?)row["code"];
                if (code != null)
                {
                    code = code.Trim();
                    if (code.Length == 0 || code.Length > 40 || code.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))) code = null;
                }
                list.Add(new LocalServerStatusEntry(id, address, status, models, code));
            }
            return list;
        }

        internal static string FormatLocalServerStatusDetail(string? code)
        {
            var normalized = (code ?? string.Empty).Trim().ToUpperInvariant();
            if (normalized.StartsWith("HTTP_", StringComparison.Ordinal) && int.TryParse(normalized.Substring(5), NumberStyles.None, CultureInfo.InvariantCulture, out var httpStatus) && httpStatus >= 100 && httpStatus <= 599)
            {
                if (httpStatus == 401 || httpStatus == 403)
                    return PompLanguage.Pick($"인증 실패 (HTTP {httpStatus})", $"Authentication failed (HTTP {httpStatus})");
                if (httpStatus == 404)
                    return PompLanguage.Pick("모델 목록 경로 없음 (HTTP 404)", "Models endpoint not found (HTTP 404)");
                if (httpStatus >= 500)
                    return PompLanguage.Pick($"서버 오류 (HTTP {httpStatus})", $"Server error (HTTP {httpStatus})");
                return $"HTTP {httpStatus}";
            }
            switch (normalized)
            {
                case "TIMEOUT":
                case "ETIMEDOUT":
                    return PompLanguage.Pick("연결 시간 초과", "Connection timed out");
                case "ECONNREFUSED":
                    return PompLanguage.Pick("연결 거부됨", "Connection refused");
                case "ENOTFOUND":
                case "EAI_AGAIN":
                    return PompLanguage.Pick("주소를 찾을 수 없음", "Host not found");
                case "EHOSTUNREACH":
                case "ENETUNREACH":
                case "EHOSTDOWN":
                case "ENETDOWN":
                    return PompLanguage.Pick("네트워크 연결 끊김", "Network unreachable");
                case "ECONNRESET":
                case "EPIPE":
                    return PompLanguage.Pick("연결 끊김", "Connection closed");
                case "TLS_ERROR":
                    return PompLanguage.Pick("인증서 오류", "Certificate error");
                case "INVALID_RESPONSE":
                    return PompLanguage.Pick("올바르지 않은 응답", "Invalid response");
                case "REGISTRATION_FAILED":
                    return PompLanguage.Pick("모델 서버 등록 실패", "Model server registration failed");
                default:
                    return PompLanguage.Pick("연결할 수 없음", "Cannot connect");
            }
        }

        internal static string FormatUnreachableServerMessage(string? name, string? address, string? host, int port, string? code, string? detail)
        {
            var endpoint = !string.IsNullOrWhiteSpace(host) && port > 0
                ? host!.Trim() + ":" + port.ToString(CultureInfo.InvariantCulture)
                : address?.Trim();
            var label = !string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(endpoint)
                ? name!.Trim() + " (" + endpoint + ")"
                : !string.IsNullOrWhiteSpace(name) ? name!.Trim()
                : !string.IsNullOrWhiteSpace(endpoint) ? endpoint!
                : PompLanguage.Pick("모델 서버", "Model server");
            var normalized = (code ?? string.Empty).Trim().ToUpperInvariant();
            switch (normalized)
            {
                case "ECONNREFUSED":
                    return PompLanguage.Pick(
                        label + " 서버에 연결할 수 없어요 (연결 거부됨). 서버가 실행 중인지 확인해 주세요.",
                        "Cannot connect to " + label + " (connection refused). Check that the server is running.");
                case "TIMEOUT":
                case "ETIMEDOUT":
                    return PompLanguage.Pick(
                        label + " 서버에서 응답이 없어요 (연결 시간 초과).",
                        "No response from " + label + " (connection timed out).");
                case "ENOTFOUND":
                case "EAI_AGAIN":
                    return PompLanguage.Pick(
                        label + " 서버 주소를 찾을 수 없어요.",
                        "Could not resolve host for " + label + ".");
                case "EHOSTUNREACH":
                case "ENETUNREACH":
                case "EHOSTDOWN":
                case "ENETDOWN":
                    return PompLanguage.Pick(
                        label + " 서버에 도달할 수 없어요 (네트워크 연결 끊김).",
                        "Cannot reach " + label + " (network unreachable).");
                case "ECONNRESET":
                case "EPIPE":
                    return PompLanguage.Pick(
                        label + " 서버와의 연결이 끊겼어요.",
                        "Connection to " + label + " was closed unexpectedly.");
                case "SERVER_REMOVED":
                    return PompLanguage.Pick(
                        label + " 로컬 모델 서버가 삭제되었어요. 다른 모델을 선택해 주세요.",
                        label + " local model server was removed. Select another model.");
                case "SERVER_CHANGED":
                    return PompLanguage.Pick(
                        label + " 로컬 모델 서버 설정이 바뀌었어요. 모델을 다시 선택해 주세요.",
                        label + " local model server settings changed. Select a model again.");
                default:
                    var reason = !string.IsNullOrWhiteSpace(code) ? code!.Trim() : CleanProviderErrorMessage(detail);
                    return string.IsNullOrWhiteSpace(reason)
                        ? PompLanguage.Pick(label + " 서버에 연결할 수 없어요.", "Cannot connect to " + label + ".")
                        : PompLanguage.Pick(label + " 서버에 연결할 수 없어요 (" + reason + ").", "Cannot connect to " + label + " (" + reason + ").");
            }
        }

        private sealed class LocalModelsTicket
        {
            public LocalModelsTicket(OmpConnection origin) { Origin = origin; }
            public OmpConnection Origin { get; }
            public TaskCompletionSource<bool> Completion { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
