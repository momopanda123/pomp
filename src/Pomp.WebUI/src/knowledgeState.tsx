import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { newId } from './format';
import { useT } from './i18n';
import { normalizeKnowledge, sameRoot, type KnowledgeSnapshot } from './knowledge';
import { onMessage, send, type ConversationRule, type KnowledgeCommand, type KnowledgeItem } from './protocol';
import type { MoveTarget } from './toolsProtocol';

/** The host answers a command within this time or the request ends with the "no reply" error (its late answer still updates the list). */
const REPLY_TIMEOUT_MS = 15000;

/** How a command ended. `error` is the host's text, or the page's when no host answered. */
export interface KnowledgeReply extends Pick<KnowledgeSnapshot, 'migration' | 'summaryJob'> { ok: boolean; error?: string; created?: MoveTarget }

type SelectionChange = (selected: readonly string[]) => Extract<KnowledgeCommand, { action: 'select' }>;

export interface KnowledgeController extends Pick<KnowledgeSnapshot, 'migration' | 'summaryPlanId' | 'summaryJob'> {
  /** The trusted host has supplied a snapshot for this workspace, even if no model is connected. */
  ready: boolean;
  /** Every knowledge of the workspace, candidates included (`usableKnowledge` leaves those out). */
  items: readonly KnowledgeItem[];
  /** Ids selected for the current conversation. */
  selected: readonly string[];
  /** The workspace's enabled rules and whether this conversation uses each. */
  rules: readonly ConversationRule[];
  /** Knowledge the host left out of its message (too large to send it all); 0 when none. */
  hidden: number;
  /** Global default usage as estimated by the host; absent until reported. */
  autoContext?: KnowledgeSnapshot['autoContext'];
  /** A command waits for its answer or for the one before it. */
  pending: boolean;
  /** An unsolicited host error; empty once a later state has none. */
  notice: string;
  /** Commands go one at a time, in order. A change of the selection is a function: it gets the ids selected once the commands before it have ended. */
  command: (command: KnowledgeCommand | SelectionChange) => Promise<KnowledgeReply>;
  refresh: () => void;
}

interface Request {
  action: KnowledgeCommand['action'];
  planId?: string;
  timer: number;
  resolve: (reply: KnowledgeReply) => void;
}

const inert: KnowledgeController = {
  ready: false, items: [], selected: [], rules: [], hidden: 0, pending: false, notice: '',
  command: () => Promise.resolve({ ok: false, error: '' }), refresh: () => {},
};
const KnowledgeContext = createContext<KnowledgeController>(inert);

/** The workspace's knowledge, the conversation's selection and the commands that change them. Without a provider the list is empty and every command fails quietly. */
export const useKnowledge = (): KnowledgeController => useContext(KnowledgeContext);

/**
 * One owner of the `knowledge/state` snapshot for the whole page: the Tools list, the context basket and the role and team editors all read it.
 * - A state for another workspace, or for another conversation than the page shows, is ignored; a change of either drops the snapshot and every
 *   request, then asks again.
 * - Commands carry the workspace and a request id; the state with that id answers it. A state without an id is a push (another place changed
 *   the list) and only updates the snapshot.
 */
export function useKnowledgeController({ root, sessionId, connected }: { root: string; sessionId?: string; connected: boolean }): KnowledgeController {
  const t = useT();
  const [snapshot, setSnapshot] = useState<KnowledgeSnapshot | null>(null);
  const [notice, setNotice] = useState('');
  const [waiting, setWaiting] = useState(0);
  const requests = useRef(new Map<string, Request>());
  const tail = useRef<Promise<unknown>>(Promise.resolve());
  const refreshing = useRef<Promise<KnowledgeReply> | null>(null);
  const generation = useRef(0);
  const selected = useRef<readonly string[]>([]);
  const latest = useRef({ root, sessionId, connected, t }); latest.current = { root, sessionId, connected, t };

  const settle = useCallback((requestId: string, reply: KnowledgeReply) => {
    const request = requests.current.get(requestId);
    if (!request) return;
    window.clearTimeout(request.timer); requests.current.delete(requestId);
    request.resolve(reply);
  }, []);
  /** Ends every request, sent or still queued, without waiting for the host (a change of workspace or conversation, or the end of the page). */
  const dropRequests = useCallback(() => {
    generation.current++; tail.current = Promise.resolve(); refreshing.current = null;
    for (const requestId of requests.current.keys()) settle(requestId, { ok: false, error: latest.current.t('error.hostUnavailable') });
  }, [settle]);

  useEffect(() => onMessage(message => {
    if (message.type !== 'knowledge/state') return;
    const payload = message.payload; const current = latest.current;
    if (!current.connected || !current.root) return;
    const error = typeof payload.error === 'string' ? payload.error : '';
    const requestId = typeof payload.requestId === 'string' && payload.requestId ? payload.requestId : undefined;
    if (!sameRoot(payload.root, current.root) || (typeof payload.sessionId === 'string' && current.sessionId && payload.sessionId !== current.sessionId)) {
      // Loss of trust can clear the host's root before it replies. Settle the command, never accept the foreign snapshot.
      if (requestId && error) settle(requestId, { ok: false, error });
      return;
    }
    const next = normalizeKnowledge(payload);
    if (next) { selected.current = next.selected; setSnapshot(next); }
    const reply: KnowledgeReply = { ok: !error, error: error || undefined, created: payload.created, migration: next?.migration, summaryJob: next?.summaryJob };
    const request = requestId ? requests.current.get(requestId) : undefined;
    if (requestId && request) settle(requestId, reply);
    // A changed plan or published conversion closes its dialog before the command error can be shown there.
    const closed = request?.action === 'migrate' ? request.planId !== next?.migration?.planId
      : request?.action === 'reoptimize' && request.planId !== next?.summaryPlanId;
    setNotice(!request || closed || request.action === 'deferMigration' ? error : '');
  }), [settle]);

  const command = useCallback((next: KnowledgeCommand | SelectionChange): Promise<KnowledgeReply> => {
    const unavailable = () => Promise.resolve<KnowledgeReply>({ ok: false, error: latest.current.t('error.hostUnavailable') });
    if (!latest.current.root || !latest.current.connected) return unavailable();
    const refreshes = typeof next !== 'function' && next.action === 'refresh';
    if (refreshes && refreshing.current) return refreshing.current;
    const queued = generation.current;
    const run = () => new Promise<KnowledgeReply>(resolve => {
      const { root: scope, connected: online, t: translate } = latest.current;
      if (queued !== generation.current || !scope || !online) { resolve({ ok: false, error: translate('error.hostUnavailable') }); return; }
      const payload = typeof next === 'function' ? next(selected.current) : next;
      const requestId = newId();
      requests.current.set(requestId, { action: payload.action, resolve,
        planId: 'planId' in payload ? payload.planId : undefined,
        timer: window.setTimeout(() => settle(requestId, { ok: false, error: latest.current.t('setup.noReply') }), REPLY_TIMEOUT_MS) });
      if (!send('knowledge/command', { ...payload, requestId, root: scope })) settle(requestId, { ok: false, error: translate('error.hostUnavailable') });
    });
    setWaiting(count => count + 1);
    const result = tail.current.then(run);
    tail.current = result;
    void result.then(() => setWaiting(count => count - 1));
    if (refreshes) {
      refreshing.current = result;
      void result.then(() => { if (refreshing.current === result) refreshing.current = null; });
    }
    return result;
  }, [settle]);
  const refresh = useCallback(() => { void command({ action: 'refresh' }); }, [command]);

  const scope = useRef({ root, sessionId, connected });
  const changed = scope.current.root !== root || scope.current.sessionId !== sessionId || scope.current.connected !== connected;
  useEffect(() => {
    if (changed) {
      scope.current = { root, sessionId, connected };
      dropRequests(); setSnapshot(null); setNotice('');
    }
    if (connected && root) refresh();
  }, [root, sessionId, connected, dropRequests, refresh]);
  useEffect(() => dropRequests, [dropRequests]);

  // Never expose the old scope during the render before its requests are dropped.
  const current = changed || !connected ? null : snapshot;
  return useMemo<KnowledgeController>(() => ({
    ready: !!current, items: current?.items ?? inert.items, selected: current?.selected ?? inert.selected, rules: current?.rules ?? inert.rules, hidden: current?.hidden ?? 0,
    autoContext: current?.autoContext, migration: current?.migration, summaryPlanId: current?.summaryPlanId, summaryJob: current?.summaryJob,
    pending: waiting > 0, notice: changed ? '' : notice, command, refresh,
  }), [current, changed, waiting, notice, command, refresh]);
}

/** Provides the page's knowledge to every component below it. */
export function KnowledgeProvider({ root, sessionId, connected, children }: { root: string; sessionId?: string; connected: boolean; children: ReactNode }) {
  const controller = useKnowledgeController({ root, sessionId, connected });
  return <KnowledgeContext value={controller}>{children}</KnowledgeContext>;
}
