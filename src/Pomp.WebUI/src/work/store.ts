import { useLayoutEffect, useSyncExternalStore } from 'react';
import { normalizeProblems } from '../problems';
import { onMessage, type AutomationRun, type BackgroundAgentState, type CodeReviewState, type HostMessage, type InteractiveTerminalState, type IsolationResult, type ProjectHookState, type TerminalState, type WorkspaceProblemsState } from '../protocol';

export interface WorkState {
  /** Isolated member results of the current workspace and conversation. */
  isolation: IsolationResult[];
  /** Results the host left out of its message (too large to send them all). */
  isolationHidden: number;
  codeReview: CodeReviewState;
  problems: WorkspaceProblemsState;
  terminal: TerminalState;
  interactive: InteractiveTerminalState;
  background?: BackgroundAgentState;
  hooks?: ProjectHookState;
  /** The workspace's automation runs, read passively from every `agentHooks/state` (the host also posts one shortly after the window starts). */
  automationRuns: AutomationRun[];
}

const emptyState = (): WorkState => ({
  isolation: [],
  automationRuns: [],
  isolationHidden: 0,
  problems: { root: '', items: [], truncated: false, updatedUtc: '' },
  codeReview: { id: '', root: '', status: 'empty', autoReview: false, message: '', findings: [], notices: [], history: [], viewedId: '', prior: null },
  terminal: { jobs: [], paused: false },
  interactive: { root: '', sessionId: '', enabled: false, supported: false, connected: false, state: 'empty' },
});
let state = emptyState();
let scope: { root: string; sessionId?: string } | undefined;
const listeners = new Set<() => void>();
let release: (() => void) | undefined;
const rootKey = (root: string) => root.replaceAll('\\', '/').replace(/\/+$/, '').toLowerCase();
const notify = () => listeners.forEach(listener => listener());

/**
 * In-memory only. Another workspace invalidates every panel snapshot. Another conversation in the same workspace keeps what belongs to
 * the workspace (problems, code review, command jobs, automation runs): the host publishes those only when the page
 * starts, not again for each conversation.
 */
export function setWorkScope(root: string, sessionId?: string): void {
  const sameRoot = !!scope && rootKey(scope.root) === rootKey(root);
  if (sameRoot && scope?.sessionId === sessionId) { scope = { root, sessionId }; return; }
  scope = { root, sessionId };
  const previous = state;
  state = emptyState();
  if (sameRoot) state = { ...state, problems: previous.problems, codeReview: previous.codeReview, terminal: previous.terminal, automationRuns: previous.automationRuns };
  notify();
}

export function useWorkScope(root: string, sessionId?: string): void {
  useLayoutEffect(() => setWorkScope(root, sessionId), [root, sessionId]);
}

export function matchesWorkScope(root: string, sessionId?: string): boolean {
  return (!scope?.root || rootKey(root) === rootKey(scope.root)) && (!scope?.sessionId || !sessionId || sessionId === scope.sessionId);
}

function receive(message: HostMessage): void {
  switch (message.type) {
    case 'session/info':
      setWorkScope(message.payload.workingDirectory ?? '', message.payload.sessionId);
      return;
    case 'workspace/isolationState': {
      const items = message.payload.items;
      if (!Array.isArray(items)) return;
      const hidden = message.payload.hidden;
      state = { ...state, isolationHidden: Number.isSafeInteger(hidden) && (hidden as number) > 0 ? hidden as number : 0,
        isolation: items.filter(item => typeof item?.id === 'string' && typeof item.root === 'string' && Array.isArray(item.files) && matchesWorkScope(item.root)) };
      break;
    }
    case 'workspace/problemsState': {
      const data = normalizeProblems(message.payload);
      if (!data || !matchesWorkScope(data.root)) return;
      state = { ...state, problems: data };
      break;
    }
    case 'workspace/codeReviewState':
      if (!Array.isArray(message.payload.findings) || !matchesWorkScope(message.payload.root)) return;
      state = { ...state, codeReview: message.payload };
      break;
    case 'workspace/terminalState':
      if (!Array.isArray(message.payload.jobs)) return;
      state = {
        ...state,
        terminal: {
          ...message.payload,
          jobs: message.payload.jobs.filter(job => !job?.root || matchesWorkScope(job.root)),
        },
      };
      break;
    case 'workspace/interactiveState':
      if (!matchesWorkScope(message.payload.root, message.payload.sessionId)) return;
      state = { ...state, interactive: message.payload };
      break;
    case 'workspace/backgroundState':
      if (!matchesWorkScope(message.payload.root, message.payload.state === 'live' ? message.payload.sessionId : undefined)) return;
      state = { ...state, background: message.payload };
      break;
    case 'workspace/hooksState':
      if ((scope?.root && rootKey(message.payload.root) !== rootKey(scope.root)) || !matchesWorkScope(message.payload.root, message.payload.sessionId)) return;
      state = { ...state, hooks: message.payload };
      break;
    case 'agentHooks/state':
      // The run history belongs to the workspace; a reply without runs (an error) leaves the last one.
      if (!Array.isArray(message.payload.runs) || !matchesWorkScope(message.payload.root, message.payload.sessionId ?? undefined)) return;
      state = { ...state, automationRuns: message.payload.runs.filter(run => typeof run?.id === 'string' && typeof run.status === 'string') };
      break;
    default: return;
  }
  notify();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  if (!release) release = onMessage(receive);
  return () => {
    listeners.delete(listener);
    if (!listeners.size) { release?.(); release = undefined; scope = undefined; state = emptyState(); }
  };
}
const snapshot = () => state;

/** Panels and badges subscribe to the very same validated, ephemeral host snapshots. No host commands are sent here. */
export function useWorkState<K extends keyof WorkState>(key: K): WorkState[K] {
  return useSyncExternalStore(subscribe, snapshot, snapshot)[key];
}
export function useWorkSnapshot(): WorkState {
  return useSyncExternalStore(subscribe, snapshot, snapshot);
}
