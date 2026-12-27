import { isCurrentJob, isRunningJob } from './components/BackgroundRunControls';
import { useWorkSnapshot, type WorkState } from './work/store';
import type { AutomationRun, SessionInfoPayload } from './protocol';
import type { ConversationPlan } from './conversationProtocol';

export interface WorkAttention {
  isolation: number; plan: number; codeReview: number; terminal: number;
  background: number; hooks: number;
}

/**
 * Counts attention/activity, not success evidence. Isolation = waiting or blocked member results. Plan = non-completed,
 * non-cancelled/non-skipped/non-abandoned tasks only while streaming or async work is pending.
 * Problems = current agent findings and compiler errors/warnings.
 * Terminal = queued/running jobs plus one connected starting/running/closing PTY.
 * Background = current registered jobs (live snapshot, or this conversation's `pomp-` workers) that are running/queued/pending/inProgress.
 * Hooks = failed/error/pending/queued/awaitingApproval, 'awaiting approval',
 * 'blocked or failed', or error-bearing history entries, with at least one while a hook runs, plus the automation runs that need the user.
 * These badges never issue host commands and keep no browser storage.
 */
export function getWorkAttention(state: WorkState, session: SessionInfoPayload | null, plans?: readonly ConversationPlan[]): WorkAttention {
  const planAttention = plans
    ? plans.reduce((sum, plan) => sum + (plan.isStreaming || plan.hasPendingAsyncWork ? plan.planOpenCount : 0), 0)
    : session?.isStreaming || session?.hasPendingAsyncWork ? session?.planOpenCount ?? 0 : 0;
  const hookEntries = state.hooks?.history.filter(entry => !!entry.error || ['failed', 'error', 'pending', 'queued', 'awaitingApproval', 'awaiting approval', 'blocked or failed'].includes(entry.status)).length ?? 0;
  return {
    isolation: state.isolation.reduce((count, item) => isolationNeedsAttention(item) ? count + 1 : count, 0),
    plan: planAttention,
    codeReview: state.problems.items.length,
    terminal: state.terminal.jobs.filter(job => ['queued', 'running'].includes(job.state)).length + (state.interactive.enabled === true && state.interactive.supported === true && state.interactive.connected && ['starting', 'running', 'closing'].includes(state.interactive.state) ? 1 : 0),
    background: state.background && (state.background.state === 'live'
      ? (!state.background.sessionId || (!!session?.sessionId && state.background.sessionId === session.sessionId))
      : (!!session?.sessionId && state.background.sessionId === session.sessionId))
      ? state.background.jobs.filter(job => isCurrentJob(state.background, job) && isRunningJob(job)).length : 0,
    hooks: Math.max(hookEntries, state.hooks?.running ? 1 : 0) + automationRunsForUser(state).length,
  };
}

export const isolationNeedsAttention = (item: WorkState['isolation'][number]) => item.status === 'pending' || item.status === 'blocked';

/** Automation runs waiting for an approval or answer, failed, or stopped. */
const RUN_NEEDS_USER: Partial<Record<AutomationRun['status'], true>> = { approval: true, waiting: true, failed: true, stopped: true };
function automationRunsForUser(state: WorkState) { return state.automationRuns.filter(run => RUN_NEEDS_USER[run.status]); }

/** Hook history entries that failed, errored, or are waiting for approval. */
const HOOK_NEEDS_USER = new Set(['failed', 'error', 'awaitingApproval', 'awaiting approval', 'blocked or failed']);

/** One Work badge key per item waiting for the user (including status so transitions like waiting -> failed count as new). */
export function workBadgeKeys(state: WorkState): string[] {
  const hookJobIds = new Set(
    (state.hooks?.history ?? [])
      .map(entry => entry.jobId)
      .filter((id): id is string => typeof id === 'string' && id.length > 0),
  );
  const keys = [
    ...state.isolation.filter(isolationNeedsAttention).map(item => `isolation:${item.id}:${item.status}`),
    ...state.problems.items.filter(item => item.source === 'agent' || item.severity === 'error').map(item => `problem:${item.id}:${item.source}:${item.severity}`),
    ...automationRunsForUser(state).map(run => `automation:${run.id}:${run.status}`),
    ...(state.hooks?.history ?? [])
      .filter(entry => !!entry.error || HOOK_NEEDS_USER.has(entry.status))
      .map(entry => `hook:${entry.jobId || `${entry.createdUtc}:${entry.name}`}:${entry.status}:${entry.error ?? ''}`),
    // Exclude hook-backed jobs (already counted above) and Chat run_terminal tool calls (shown inline in Chat).
    ...state.terminal.jobs
      .filter(job => !hookJobIds.has(job.id) && !job.origin?.toolCallId
        && (job.state === 'failed' || (job.state === 'exited' && typeof job.exitCode === 'number' && job.exitCode !== 0)))
      .map(job => `terminal:${job.id}:${job.state}:${job.exitCode ?? ''}`),
  ];
  if (state.interactive.enabled && state.interactive.supported && (state.interactive.error || state.interactive.uncertain)) {
    keys.push(`interactive:${state.interactive.terminalId || 'pty'}:${state.interactive.error || 'uncertain'}`);
  }
  return keys;
}

export function useWorkAttention(session: SessionInfoPayload | null, plans?: readonly ConversationPlan[]): WorkAttention {
  return getWorkAttention(useWorkSnapshot(), session, plans);
}
