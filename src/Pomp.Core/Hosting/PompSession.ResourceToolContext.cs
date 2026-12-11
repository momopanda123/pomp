using System;
using System.Linq;
using System.Threading;
using Pomp.Bridge;
using Pomp.Tools;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        private sealed record ResourceToolContext(string Root, string SessionId, OmpConnection Origin, string PromptId, long StopGeneration);
        private string? _lastCompletedResourceTurn;

        private ResourceToolContext CaptureResourceToolContext(HostToolInvocation invocation)
        {
            lock (_stateLock)
            {
                if (invocation.Origin is not OmpConnection origin)
                    throw new InvalidOperationException("A live conversation is required to manage POMP resources.");
                if (_turns.Count != 1) throw new InvalidOperationException("Request the resource action in one active chat turn.");
                var context = new ResourceToolContext(_workingDirectory, _info.SessionId ?? "", origin, _turns.Values.First().PromptId, _chatStopGeneration);
                CheckResourceToolContext(context);
                return context;
            }
        }

        // An approval belongs to exactly one engine, conversation and workspace. In particular, a restarted
        // engine or a changed workspace cannot consume a confirmation that is still visible in an old chat.
        private void CheckResourceToolContext(ResourceToolContext context, bool afterTurn = false)
        {
            lock (_stateLock)
            {
                if (_disposeCts.IsCancellationRequested || _sessionSwitchUncertain || Volatile.Read(ref _workspaceSwitching) != 0 ||
                    _recoveryStatus != "ready" || _bridge.State != BridgeState.Running || context.Origin.IsClosed ||
                    !ReferenceEquals(context.Origin, _epochConnection) || context.Root.Length == 0 || context.Root != _workingDirectory ||
                    context.SessionId.Length == 0 || context.SessionId != _info.SessionId || context.StopGeneration != _chatStopGeneration ||
                    (afterTurn ? _turns.Count != 0 || _lastCompletedResourceTurn != context.PromptId :
                        _turns.Count != 1 || !_turns.TryGetValue(context.PromptId, out var turn) || turn.StopRequested))
                    throw new InvalidOperationException("The conversation or workspace changed or is not ready. Request the resource action again in the active chat.");
            }
        }
    }
}
