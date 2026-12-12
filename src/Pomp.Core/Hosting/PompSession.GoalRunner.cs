using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        private bool GoalContinuationReady()
        {
            // The UI ready handler takes the state lock inside the hub's lock, not the other way around.
            if (_ui.PendingRequestCount != 0) return false;
            bool settled;
            lock (_stateLock)
            {
                if (_disposeCts.IsCancellationRequested || _bridge.State != BridgeState.Running || _sessionSwitchUncertain ||
                    _info.IsStreaming || _info.HasPendingAsyncWork || _turns.Count != 0 || _chatQueue.Count != 0 ||
                    _dispatcher.ActiveCount != 0 || _terminalJobs.HasUnfinishedWork || _interactiveTerminal.HasUnfinishedWork) return false;
                settled = _chatEngineSettled;
            }
            if (!settled) RequestInfoRefresh();
            return settled;
        }

        private Task<GoalContinuationOutcome> QueueGoalContinuationAsync(GoalContinuation goal, CancellationToken token)
        {
            var completion = new TaskCompletionSource<GoalContinuationOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            _commands.Enqueue(async () =>
            {
                try { completion.TrySetResult(await ContinueGoalAsync(goal, token).ConfigureAwait(false)); }
                catch (Exception ex) { completion.TrySetException(ex); }
            });
            return completion.Task.WithCancellation(token);
        }

        private async Task<GoalContinuationOutcome> ContinueGoalAsync(GoalContinuation goal, CancellationToken token)
        {
            if (!_goalRunner.IsCurrent(goal) || !GoalContinuationReady()) return GoalContinuationOutcome.Deferred;
            OmpConnection? connection;
            long generation;
            lock (_stateLock)
            {
                if (_info.SessionId != goal.SessionId || _info.Mode?.Mode == "persistent") return GoalContinuationOutcome.Failed;
                connection = _epochConnection;
                generation = _chatStopGeneration;
            }
            if (connection == null) return GoalContinuationOutcome.Failed;

            // A prompt_result can precede the next session/info. Compare the live plan, not its last UI snapshot.
            var state = await ReadPlanStateAsync(connection, token, goal.SessionId).ConfigureAwait(false);
            if (!(state["todoPhases"] is JArray phases) || phases.Count == 0) return GoalContinuationOutcome.Finished;
            PlanSnapshot? previous;
            lock (_stateLock) previous = _enginePlan;
            var plan = PlanSnapshot.Of(phases, previous);
            if (plan.OpenCount == 0) return GoalContinuationOutcome.Finished;
            if (plan.Revision == goal.Revision) return GoalContinuationOutcome.Unchanged;

            using (var check = CancellationTokenSource.CreateLinkedTokenSource(token, _disposeCts.Token))
            {
                check.CancelAfter(TimeSpan.FromSeconds(3));
                var rootTask = _environment.GetWorkspaceRootAsync(check.Token);
                rootTask.Observe();
                var root = await rootTask.WithCancellation(check.Token).ConfigureAwait(false);
                if (!string.Equals(root, goal.Root, StringComparison.OrdinalIgnoreCase)) return GoalContinuationOutcome.Failed;
            }
            if (!_goalRunner.IsCurrent(goal) || !GoalContinuationReady()) return GoalContinuationOutcome.Deferred;
            var text = PompLanguage.Pick("워크플로에서 이 목표의 미완료 항목을 이어서 진행해 주세요.", "Continue the unfinished workflow tasks for this goal.");
            var prompt = "[POMP goal follow-up confirmed by the user]\nContinue only the unfinished todo tasks for the goal below. Check existing work, update the plan as you progress, and verify results. Respect permissions and stop if blocked. Never ask to start this goal again.\n\n" + goal.Task;
            var accepted = await HandleChatSendAsync(new ChatSendPayload
                { Text = text, ClientMessageId = "goal-follow-up-" + Guid.NewGuid().ToString("N"), IncludeEditorContext = false },
                generation, token, goal.SessionId, bypassQueue: true, capturedPartner: new ConversationPartnerPayload(), engineText: prompt).ConfigureAwait(false);
            if (!accepted) return GoalContinuationOutcome.Failed;
            goal.Revision = plan.Revision;
            return GoalContinuationOutcome.Accepted;
        }
    }
}
