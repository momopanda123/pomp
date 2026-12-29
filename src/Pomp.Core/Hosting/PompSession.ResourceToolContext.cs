using System;
using System.Linq;
using System.Threading;
using Pomp.AgentClients;
using Pomp.Bridge;
using Pomp.Tools;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        private sealed record ResourceToolContext(string Root, string SessionId, OmpConnection? NativeOrigin, AcpClient? AcpClient, object Origin, string PromptId, long StopGeneration);
        private string? _lastCompletedResourceTurn;

        private bool IsCurrentAcpChatOriginLocked(object? origin) =>
            (IsAcp || AcpSelected) && _acpClient != null && _acpMcp != null && _acpMcp.HasControls && _acpMcp.OwnsOrigin(origin);

        /// <summary>The sole active main-chat turn for either the live omp engine or the live ACP chat MCP server.</summary>
        private TurnState? ActiveMainTurnLocked(object? origin, out OmpConnection? nativeConnection, out AcpClient? acpClient)
        {
            nativeConnection = null;
            acpClient = null;
            if (origin is OmpConnection connection)
            {
                var turn = ActiveNativeTurnLocked(connection);
                if (turn != null) nativeConnection = connection;
                return turn;
            }
            if (!IsCurrentAcpChatOriginLocked(origin) || _disposeCts.IsCancellationRequested || _sessionSwitchUncertain ||
                Volatile.Read(ref _workspaceSwitching) != 0 || _recoveryStatus != "ready" || ChatBridgeState != BridgeState.Running ||
                _acpRun is not { Prompting: true } run || run.Turn.StopRequested || _turns.Count != 1 ||
                !_turns.TryGetValue(run.Turn.PromptId, out var active) || !ReferenceEquals(active, run.Turn))
                return null;
            acpClient = _acpClient;
            return active;
        }

        private ResourceToolContext CaptureResourceToolContext(HostToolInvocation invocation)
        {
            lock (_stateLock)
            {
                var turn = ActiveMainTurnLocked(invocation.Origin, out var native, out var acp);
                if (turn == null)
                {
                    if (invocation.Origin is not OmpConnection && !IsCurrentAcpChatOriginLocked(invocation.Origin))
                        throw new InvalidOperationException("A live conversation is required to manage POMP resources.");
                    throw new InvalidOperationException("Request the resource action in one active chat turn.");
                }
                var context = new ResourceToolContext(_workingDirectory, _info.SessionId ?? "", native, acp, invocation.Origin!, turn.PromptId, _chatStopGeneration);
                CheckResourceToolContext(context);
                return context;
            }
        }

        // An approval belongs to exactly one engine/client, conversation and workspace. In particular, a restarted
        // engine or a changed workspace cannot consume a confirmation that is still visible in an old chat.
        private void CheckResourceToolContext(ResourceToolContext context, bool afterTurn = false, bool waitingToSettle = false)
        {
            lock (_stateLock)
            {
                var validOrigin = context.NativeOrigin != null
                    ? _bridge.State == BridgeState.Running && !context.NativeOrigin.IsClosed && ReferenceEquals(context.NativeOrigin, _epochConnection)
                    : ChatBridgeState == BridgeState.Running && (IsAcp || AcpSelected) && context.AcpClient != null &&
                      ReferenceEquals(context.AcpClient, _acpClient) && _acpMcp != null && _acpMcp.OwnsOrigin(context.Origin);
                if (_disposeCts.IsCancellationRequested || _sessionSwitchUncertain || Volatile.Read(ref _workspaceSwitching) != 0 ||
                    _recoveryStatus != "ready" || !validOrigin || context.Root.Length == 0 || context.Root != _workingDirectory ||
                    context.SessionId.Length == 0 || context.SessionId != _info.SessionId || context.StopGeneration != _chatStopGeneration ||
                    (afterTurn ? _turns.Count != 0 || _lastCompletedResourceTurn != context.PromptId :
                        _turns.Count != 1 || !_turns.TryGetValue(context.PromptId, out var turn) || turn.StopRequested ||
                        (context.AcpClient != null && (!turn.Acp || ((!waitingToSettle || _acpRun != null) && !ReferenceEquals(_acpRun?.Turn, turn))))))
                    throw new InvalidOperationException("The conversation or workspace changed or is not ready. Request the resource action again in the active chat.");
            }
        }
    }
}
