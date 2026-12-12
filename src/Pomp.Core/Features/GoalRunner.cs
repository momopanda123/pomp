using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;
using Pomp.Internal;

namespace Pomp.Features
{
    internal enum GoalContinuationOutcome { Deferred, Accepted, Finished, Unchanged, Failed }

    /// <summary>In-memory authorization for one confirmed goal in one conversation.</summary>
    internal sealed class GoalContinuation
    {
        public GoalContinuation(string root, string sessionId, string task, long? budget, long baseline)
        {
            Root = root; SessionId = sessionId; Task = task; Budget = budget; TokenBase = baseline;
        }
        public string Root { get; }
        public string SessionId { get; }
        public string Task { get; }
        public long? Budget { get; }
        public long TokenBase { get; }
        public int Remaining = 6;
        // Accessed only on the session command queue. Never adopt an unrelated plan that predates confirmation.
        public string? Revision;
    }

    internal sealed class GoalRunner : IDisposable
    {
        public const long MinTokenBudget = 10000, MaxTokenBudget = 50000000;
        private readonly Func<bool> ready;
        private readonly Func<GoalContinuation, CancellationToken, Task<GoalContinuationOutcome>> send;
        private readonly Func<long> usage;
        private readonly Action<string, string> notice;
        private readonly object gate = new object();
        private readonly Timer? timer;
        private CancellationTokenSource? cancellation;
        private GoalContinuation? current;
        private bool sent, dispatching, disposed;
        internal bool IsExecuting { get { lock (gate) return current != null || dispatching; } }

        public GoalRunner(Func<bool> ready, Func<GoalContinuation, CancellationToken, Task<GoalContinuationOutcome>> send,
            Func<long> usage, Action<string, string> notice, bool startTimer = true)
        {
            this.ready = ready; this.send = send; this.usage = usage; this.notice = notice;
            if (startTimer) timer = new Timer(_ => TickAsync().Observe(), null, Timeout.Infinite, Timeout.Infinite);
        }

        internal static long? ReadTokenBudget(JToken? value)
        {
            if (value == null || value.Type == JTokenType.Null) return null;
            if (value.Type == JTokenType.String && string.IsNullOrWhiteSpace((string?)value)) return null;
            long budget;
            try
            {
                if (value.Type == JTokenType.Integer) budget = checked((long)value);
                else if (value.Type == JTokenType.String && long.TryParse(((string)value!).Replace(",", "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) budget = parsed;
                else budget = -1;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is OverflowException || ex is InvalidCastException) { budget = -1; }
            if (budget < MinTokenBudget || budget > MaxTokenBudget) throw new ArgumentException(PompLanguage.Pick(
                "토큰 예산은 10,000에서 50,000,000 사이의 정수여야 해요.", "The token budget must be a whole number from 10,000 to 50,000,000."));
            return budget;
        }

        public GoalContinuation BeginGoal(string root, string sessionId, string task, long? budget)
        {
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException(nameof(GoalRunner));
                if (current != null || dispatching) throw new InvalidOperationException(PompLanguage.Pick("목표를 이미 실행 중이에요.", "A goal run is already in progress."));
                cancellation = new CancellationTokenSource();
                return current = new GoalContinuation(root, sessionId, task, budget, usage());
            }
        }

        public void GoalSent(GoalContinuation goal)
        {
            lock (gate)
            {
                if (current != goal) return;
                sent = true;
                timer?.Change(1000, 1000);
            }
            notice("info", PompLanguage.Pick("목표 실행을 시작했어요. 워크플로가 진행되면 최대 6회 이어서 실행해요.",
                "Goal execution started. Up to six follow-ups can run as the workflow progresses."));
        }

        private bool OverBudget(GoalContinuation goal) => goal.Budget is long limit && usage() - goal.TokenBase >= limit;
        public bool IsCurrent(GoalContinuation goal) { lock (gate) return current == goal && !OverBudget(goal); }

        private void EndLocked()
        {
            current = null;
            sent = false;
            timer?.Change(Timeout.Infinite, Timeout.Infinite);
            cancellation?.Cancel();
            cancellation?.Dispose();
            cancellation = null;
        }

        public void Stop(string reason)
        {
            lock (gate)
            {
                if (current == null) return;
                EndLocked();
            }
            notice("info", reason);
        }

        internal async Task TickAsync()
        {
            GoalContinuation goal;
            CancellationToken token;
            lock (gate)
            {
                if (!sent || current == null || dispatching) return;
                goal = current;
                token = cancellation!.Token;
                dispatching = true;
            }
            // Never hold the runner lock while entering the UI hub, session or command queue.
            var outcome = GoalContinuationOutcome.Deferred;
            try
            {
                if (!OverBudget(goal) && ready()) outcome = await send(goal, token).ConfigureAwait(false);
            }
            catch (Exception) { outcome = GoalContinuationOutcome.Failed; }

            string reason;
            lock (gate)
            {
                dispatching = false;
                if (current != goal) return;
                if (OverBudget(goal)) reason = PompLanguage.Pick("토큰 예산을 모두 써서 목표 실행을 중지했어요.", "Goal execution stopped: token budget used up.");
                else if (outcome == GoalContinuationOutcome.Finished) reason = PompLanguage.Pick("워크플로에 남은 항목이 없어 목표 실행을 마쳤어요.", "Goal execution ended: no open tasks remain in the workflow.");
                else if (outcome == GoalContinuationOutcome.Unchanged) reason = PompLanguage.Pick("워크플로에 진척이 없어 자동으로 이어가지 않아요.", "No new progress in the workflow. Automatic continuation stopped.");
                else if (outcome == GoalContinuationOutcome.Failed) reason = PompLanguage.Pick("목표 실행을 확인하지 못해 중지했어요. 자동으로 다시 시도하지 않아요.", "Goal execution could not be confirmed. It will not be retried automatically.");
                else if (outcome == GoalContinuationOutcome.Accepted && --goal.Remaining == 0) reason = PompLanguage.Pick("후속 실행 6회를 모두 써서 목표 실행을 중지했어요.", "Goal execution stopped after six follow-up runs.");
                else return;
                EndLocked();
            }
            notice(outcome == GoalContinuationOutcome.Failed ? "warning" : "info", reason);
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                EndLocked();
                timer?.Dispose();
            }
        }
    }
}
