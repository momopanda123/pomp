import { useSyncExternalStore } from 'react';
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
/** Whether the engine runs, and the current jobs that arrived ahead of its `running`. */
let connected = true;
let early: BackgroundAgentState | undefined;
const CURRENT = ['live', 'loading', 'unavailable'];
const listeners = new Set<() => void>();
let release: (() => void) | undefined;
const rootKey = (root: string) => root.replaceAll('\\', '/').replace(/\/+$/, '').toLowerCase();
const notify = () => listeners.forEach(listener => listener());

/**
 * In-memory only. Another workspace invalidates every panel snapshot. Another conversation in the same workspace keeps what belongs to
 * the workspace (problems, code review, command jobs, automation runs): the host publishes those only when the page
 * starts, not again for each conversation. Only `session/info` moves the scope: React can commit a conversation the host already left.
 */
function setWorkScope(root: string, sessionId?: string): void {
  const sameRoot = !!scope && rootKey(scope.root) === rootKey(root);
  if (sameRoot && scope?.sessionId === sessionId) { scope = { root, sessionId }; return; }
  scope = { root, sessionId };
  early = undefined;
  const previous = state;
  state = emptyState();
  if (sameRoot) state = { ...state, problems: previous.problems, codeReview: previous.codeReview, terminal: previous.terminal, automationRuns: previous.automationRuns };
  notify();
}

export function matchesWorkScope(root: string, sessionId?: string): boolean {
  return (!scope?.root || rootKey(root) === rootKey(scope.root)) && (!scope?.sessionId || !sessionId || sessionId === scope.sessionId);
}

function receive(message: HostMessage): void {
  switch (message.type) {
    case 'session/info':
      setWorkScope(message.payload.workingDirectory ?? '', message.payload.sessionId);
      return;
    case 'bridge/state': {
      connected = message.payload.state === 'running';
      const { background } = state;
      if (connected && early) state = { ...state, background: early };
      // The jobs went away with their engine: until the next snapshot they are a record, also once a new engine runs.
      else if (!connected && background && CURRENT.includes(background.state))
        state = { ...state, background: { ...background, state: 'disconnected', stopAvailable: false, controlPending: false } };
      else { early = undefined; return; }
      early = undefined;
      break;
    }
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
    case 'workspace/backgroundState': {
      // An archive can belong to an earlier conversation; every other snapshot with jobs is this conversation's own.
      const bound = CURRENT.includes(message.payload.state);
      if (!matchesWorkScope(message.payload.root, bound ? message.payload.sessionId : undefined)) return;
      early = bound && !connected ? message.payload : undefined;
      if (early) return;
      state = { ...state, background: message.payload };
      break;
    }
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
    if (!listeners.size) { release?.(); release = undefined; scope = undefined; connected = true; early = undefined; state = emptyState(); }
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
