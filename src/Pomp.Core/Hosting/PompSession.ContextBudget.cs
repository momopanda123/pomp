using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Features;
using Pomp.Internal;
namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        private async Task<ContextBudget?> ReadContextBudgetAsync(object? origin, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string session; OmpConnection? connection;
            lock (_stateLock)
            {
                if (_sessionSwitchUncertain || string.IsNullOrEmpty(_info.SessionId)) return null;
                // The main ACP MCP server and a native background call may share a registry.
                // Select by caller, not by whichever model the composer is currently displaying.
                if (origin != null && origin is not OmpConnection)
                    return (IsAcp || AcpSelected) && _acpRun?.Prompting == true && _acpClient != null
                        ? ContextBudget.FromAcp(_acpProjection?.Meter?.Usage(_acpClient.ContextState())) : null;
                if (IsAcp || _bridge.State != BridgeState.Running || !ReferenceEquals(origin, _epochConnection)) return null;
                session = _info.SessionId!;
                connection = _epochConnection;
            }
            try
            {
                var response = await _bridge.SendCommandAsync(new JObject { ["type"] = "get_state" }, TimeSpan.FromSeconds(3), token).WithCancellation(token).ConfigureAwait(false);
                lock (_stateLock) if (_sessionSwitchUncertain || _info.SessionId != session || !ReferenceEquals(connection, _epochConnection)) return null;
                return response.Success && response.Data is JObject state ? ContextBudget.FromState(state, session) : null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { return null; } // disclose unavailable estimate in the context result; keep bounded source access usable
        }
    }
}
