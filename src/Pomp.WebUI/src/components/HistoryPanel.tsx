import { createContext, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { useAdvisorsController, type AdvisorsController } from '../advisors';
import { useConversationCommands } from '../conversationCommands';
import type { AgentHistoryState, BackgroundSession, CommandReply, ConversationTab } from '../conversationProtocol';
import { newId } from '../format';
import { useT } from '../i18n';
import { sameRoot } from '../knowledge';
import { onMessage, send, type AdvisorNote, type SessionEntry } from '../protocol';
import type { RemoteChannels } from '../remoteChannels';
import type { SessionHistoryController } from '../sessionHistory';
import { isAcpSession } from '../setup';
import { useRoleTitle } from '../teamsCache';
import { useRefreshOnShow } from '../useRefreshOnShow';
import { useAgentHookRules, type AgentHookRules } from './AgentHooksPanel';
import { useObservedAgents, type ObservedAgents } from './AgentsRunning';
import { useBackgroundControl } from './BackgroundRunControls';
import { HistoryLog, type HistoryAnchor, type RowOpenAction } from './HistoryLog';
import { categories, categoryLabel, statusLabels, useHistoryRows, type Category, type HistoryRow } from './historyRows';
import { Icon } from './Icon';
import { useProjectHooks, type ProjectHooks } from './ProjectHooks';
import { plainControls, revealControls } from './RevealControls';
import type { TranscriptJumpRequest } from './Transcript';
import { ViewChips } from './tools/ViewChips';
import { IconButton, matches, refocus, SearchBox, Toolbar } from './ui';
import '../styles/history.css';

/** The Tasks shortcut restricts All to this conversation's jobs, including team members. */
export type HistoryView = Category | 'tasks';
type OpenHistory = (view: HistoryView, role?: string) => void;
const Sources = createContext<{
  rules: AgentHookRules; runtime: ProjectHooks; observed: ObservedAgents; advisors: AdvisorsController; openHistory: OpenHistory;
} | null>(null);

export function HistoryProvider({ workspaceKey, sessionId, connected, ready, work, automation, openHistory, children }: {
  workspaceKey: string; sessionId?: string; connected: boolean; ready: boolean; work: boolean; automation: boolean; openHistory: OpenHistory; children: ReactNode;
}) {
  const native = connected && !isAcpSession({ sessionId });
  const rules = useAgentHookRules({ workspaceKey, sessionId, connected: ready, inert: !work && !automation });
  const runtime = useProjectHooks({ workspaceKey, sessionId, disabled: !ready, inert: !automation });
  const observed = useObservedAgents(sessionId, native);
  const advisors = useAdvisorsController({ root: workspaceKey, sessionId, connected: native });
  return <Sources value={{ rules, runtime, observed, advisors, openHistory }}>{children}</Sources>;
}

export function useHistorySources() {
  const sources = useContext(Sources);
  if (!sources) throw new Error('Missing HistoryProvider');
  return sources;
}

export interface HistoryPosition {
  query: string; filters: boolean; status: string; from: string; to: string;
  anchor: HistoryAnchor;
}

interface HistoryProps {
  view: HistoryView; role?: string; onChange: (view: Category) => void; locale: string; sessionId?: string;
  connected: boolean; requests: AgentHistoryState;
  root: string; replies: CommandReply[]; remote: RemoteChannels;
  sessionHistory: SessionHistoryController;
  tabs?: readonly ConversationTab[];
  backgroundSessions?: readonly BackgroundSession[];
  switchDisabled?: boolean;
  sessionDeleteDisabled?: boolean;
  restore?: HistoryPosition;
  onOpenChat: (sessionId: string, position: HistoryPosition, jump?: TranscriptJumpRequest) => void;
  onActivateTab: (sessionId: string) => boolean;
}

interface Removal {
  filter: string;
  keys: Set<string>;
  single?: HistoryRow;
}

/** Mounted for one workspace/conversation only. Background snapshots can independently switch to an archive. */
export function HistoryPanel(props: HistoryProps) {
  const { advisors } = useHistorySources();
  const [notes, setNotes] = useState<AdvisorNote[]>([]);
  const [error, setError] = useState('');
  const native = !isAcpSession({ sessionId: props.sessionId });
  useRefreshOnShow(props.connected, () => {
    props.sessionHistory.command('refresh');
    if (native) {
      send('workspace/background', { action: 'refresh' });
      send('agents/history', { requestId: newId(), action: 'refresh' });
    }
  });
  // The host returns every advisor's notes when no name is specified. Follow new notes without polling.
  const [revision, setRevision] = useState(0);
  useEffect(() => onMessage(message => {
    if (message.type === 'chat/advisorNotes') setRevision(value => value + 1);
  }), []);
  const lastRead = useRef(-1);
  const supported = props.connected && native && advisors.state?.supported !== false;
  useEffect(() => {
    if (!supported) { lastRead.current = -1; return; }
    if (advisors.pending || lastRead.current === revision) return;
    lastRead.current = revision;
    void advisors.command({ action: 'history', sessionId: props.sessionId }).then(reply => {
      if (lastRead.current !== revision) return;
      if (reply.ok) setNotes(reply.notes ?? []);
      setError(reply.ok ? '' : reply.error ?? '');
    });
  }, [supported, advisors.pending, advisors.command, revision, props.sessionId]);
  const clearNotes = async (ids: string[]) => {
    const reply = await advisors.command({ action: 'clearNotes', sessionId: props.sessionId, ids });
    if (reply.ok) setNotes(reply.notes ?? []);
    setError(reply.ok ? '' : reply.error ?? '');
  };
  return <HistoryContent {...props} notes={notes} error={error} clearNotes={clearNotes} />;
}

function HistoryContent({ view, role, onChange, locale, root, sessionId, connected, requests, replies, remote, sessionHistory, tabs = [], backgroundSessions = [],
  switchDisabled = false, sessionDeleteDisabled = false, restore, onOpenChat, onActivateTab, notes, error, clearNotes }: HistoryProps & {
  notes: AdvisorNote[]; error: string; clearNotes: (ids: string[]) => Promise<void>;
}) {
  const t = useT(); const { observed, rules, runtime, advisors } = useHistorySources();
  const history = useConversationCommands(replies, root);
  const activity = remote.reply('clearActivity');
  const native = !isAcpSession({ sessionId });
  const state = native ? observed.state : undefined;
  const live = connected && state?.state === 'live';
  const controls = useBackgroundControl(state);
  const roleName = useRoleTitle(role ?? '');
  const [query, setQuery] = useState(restore?.query ?? '');
  const [filters, setFilters] = useState(restore?.filters ?? false);
  const [status, setStatus] = useState(restore?.status ?? '');
  const [from, setFrom] = useState(restore?.from ?? ''); const [to, setTo] = useState(restore?.to ?? '');
  const [confirm, setConfirm] = useState<Removal>();
  const sessionsMatchingRoot = useMemo(() => (sameRoot(sessionHistory.state.root, root) ? sessionHistory.state.entries : []), [sessionHistory.state.root, sessionHistory.state.entries, root]);
  const all = useHistoryRows(locale, rules, runtime.state, state, connected, requests.entries, notes, remote.state, sessionsMatchingRoot, sessionId, tabs, backgroundSessions);
  const category = view === 'tasks' ? 'all' : view;
  const tasks = view === 'tasks' || view === 'agent' || view === 'team';
  const automation = view === 'automation' || view === 'workflow';
  const filtered = !!(from || to || status);
  // Native datetime-local values are wall-clock minutes. Include the entire selected final minute.
  const start = from ? Date.parse(from) : -Infinity;
  const end = to ? Date.parse(to) + 60000 : Infinity;
  const invalid = start >= end;
  const rows = useMemo(() => all.filter(row => {
    if (category !== 'all' && row.category !== category) return false;
    if (view === 'tasks' && (!row.job || (role && row.job.agent !== role))) return false;
    if ((status && row.status !== status) || ((from || to) && !(row.at >= start && row.at < end))) return false;
    return !query || matches(query, row.title, row.source, row.detail, row.label, row.sessionId, row.job?.agent, row.job?.team, row.job?.parentToolCallId,
      row.job?.progress?.recentTools?.[0], row.request?.target.id, row.request?.text, t(categoryLabel[row.category]));
  }), [all, category, view, role, status, from, to, start, end, query, t]);
  const filter = JSON.stringify([view, role, query, status, from, to]);
  const label = t(categoryLabel[category]);
  const scope = view !== 'tasks' ? label : state?.state === 'archived' ? t('history.archive') : t('agents.view.running');
  const busy = controls.pending || state?.controlPending || history.pending || rules.pending || activity?.pending || advisors.pending || sessionHistory.pending;
  const blocked = !!busy;
  const navigationBlocked = switchDisabled || sessionHistory.busyFor('switch');
  const listComplete = sameRoot(sessionHistory.state.root, root) && !sessionHistory.pending && !sessionHistory.error && !sessionHistory.state.hidden;
  const openTabIds = useMemo(() => new Set([...tabs.map(tab => tab.sessionId), ...backgroundSessions.map(bg => bg.sessionId)]), [tabs, backgroundSessions]);
  const savedBySessionId = useMemo(() => new Map(sessionsMatchingRoot.filter(entry => entry.sessionId).map(entry => [entry.sessionId!, entry] as const)), [sessionsMatchingRoot]);
  const confirmationScope = JSON.stringify([filter, state?.root, state?.sessionId, state?.state]);
  // Freeze membership, not the live list: arrivals during confirmation must never join the deletion.
  const eligible = (row: HistoryRow) => !!row.removeId && (row.kind === 'remote'
    || (row.kind === 'session' ? !sessionDeleteDisabled && !!row.session?.sessionId && sameRoot(sessionHistory.state.root, root)
      : row.kind === 'job' ? live || state?.state === 'archived' : connected && !!sessionId));
  // Saved conversations are never swept up by bulk remove; remove them individually with confirmation.
  const bulkEligible = (row: HistoryRow) => row.kind !== 'session' && eligible(row);
  const ask = (single?: HistoryRow) => {
    const keys = new Set<string>();
    if (single) keys.add(single.key);
    else for (const row of rows) if (bulkEligible(row)) keys.add(row.key);
    setConfirm({ filter: confirmationScope, keys, single });
  };
  const selected = confirm?.filter === confirmationScope ? rows.filter(row => confirm.keys.has(row.key) && (confirm.single ? eligible(row) : bulkEligible(row))) : undefined;
  const confirming = !!selected?.length;
  useEffect(() => { if (confirm && !confirming) setConfirm(undefined); }, [confirm, confirming]);
  const close = () => {
    const single = confirm?.single;
    setConfirm(undefined);
    refocus(!single ? 'history-clear' : single.job ? `running-delete-${single.job.id}` : `history-delete-${single.key}`);
  };
  const remove = () => {
    if (blocked || !selected?.length) return;
    if (confirm?.single?.kind === 'session' && confirm.single.session?.sessionId) {
      sessionHistory.command('delete', confirm.single.session.id, { root: sessionHistory.state.root, sessionId: confirm.single.session.sessionId });
      setConfirm(undefined);
      return;
    }
    const ids: Record<Exclude<HistoryRow['kind'], 'session'>, string[]> = { job: [], request: [], run: [], event: [], hook: [], note: [], remote: [] };
    for (const row of selected) if (row.kind !== 'session') ids[row.kind].push(row.removeId!);
    if (ids.job.length && (state?.state === 'live' || state?.state === 'archived')) {
      controls.run(confirm?.single ? { action: 'delete', id: ids.job[0], state: state.state } : { action: 'clear', ids: ids.job, state: state.state });
    }
    if (ids.request.length) history.post('agents/history', { action: 'clear', root, sessionId, ids: ids.request });
    if (ids.run.length || ids.event.length) rules.run({ action: 'clearRuns', ids: ids.run, eventIds: ids.event });
    if (ids.hook.length) runtime.command({ action: 'clear', ids: ids.hook });
    if (ids.note.length) void clearNotes(ids.note);
    if (ids.remote.length) remote.run('clearActivity', { action: 'clearActivity', ids: ids.remote });
    setConfirm(undefined);
  };
  const openAction = (row: HistoryRow): RowOpenAction | undefined => {
    const resolveTarget = (candidate?: string, sessionEntry?: SessionEntry) => {
      if (!candidate && !sessionEntry) return undefined;
      const isCurrent = !!candidate && candidate === sessionId;
      const isOpenTab = !!candidate && openTabIds.has(candidate);
      const savedEntry = sessionEntry ?? (candidate ? savedBySessionId.get(candidate) : undefined);
      if (!isCurrent && !isOpenTab && !savedEntry) return undefined;
      return { isCurrent, isOpenTab, savedEntry, resolvedSessionId: savedEntry?.sessionId ?? candidate };
    };
    const primary = resolveTarget(row.session?.sessionId ?? row.sessionId, row.session);
    // Missing from an incomplete list does not mean the receiver was deleted.
    const resolved = primary ?? (listComplete && row.fallbackSessionId ? resolveTarget(row.fallbackSessionId) : undefined);
    if (!resolved?.resolvedSessionId) return undefined;
    const targetId = resolved.resolvedSessionId;
    const usedTargetChannel = !!primary && !!row.fallbackSessionId;
    const timestamp = row.jumpAt ?? row.at;
    const jump: TranscriptJumpRequest | undefined = row.kind !== 'session'
      ? {
          sessionId: targetId,
          ...(!usedTargetChannel && row.promptId ? { promptId: row.promptId } : {}),
          ...(row.jumpText ? { text: row.jumpText } : {}),
          ...(row.advisorName ? { advisor: row.advisorName } : {}),
          ...(Number.isFinite(timestamp) ? { timestamp } : {}),
        }
      : undefined;
    return {
      disabled: confirming || navigationBlocked,
      run: anchor => {
        if (resolved.isCurrent || (resolved.isOpenTab ? onActivateTab(targetId)
          : resolved.savedEntry && sessionHistory.command('switch', resolved.savedEntry.id))) {
          onOpenChat(targetId, { query, filters, status, from, to, anchor }, jump);
        }
      },
    };
  };
  const switchView = (next: Category) => { setConfirm(undefined); onChange(next); };
  return <div className="agents-panel history-panel" data-testid="history-panel">
    <ViewChips<Category> prefix="history" label={t('tab.history')} active={category} onChange={switchView}
      views={categories.map(id => ({ id, label: t(categoryLabel[id]) }))} />
    <Toolbar>
      <SearchBox value={query} onChange={setQuery} testId="history-search" />
      <button type="button" className="btn small" data-testid="history-filter" aria-expanded={filters} aria-controls="history-filters"
        onClick={() => setFilters(!filters)}>{t('history.filter')}{filtered && <span className="tab-badge">{Number(!!status) + Number(!!from) + Number(!!to)}</span>}<Icon name={filters ? 'chevronDown' : 'chevron'} size={12} /></button>
      <button type="button" className="btn small subtle" data-testid="history-clear" disabled={blocked || confirming || !rows.some(bulkEligible)}
        onClick={() => ask()}><Icon name="trash" size={12} />{t('history.remove')}</button>
      {(view === 'all' || view === 'automation') && runtime.state?.running && <IconButton icon="stop" label={t('hooks.stop')} testId="project-hooks-cancel" disabled={!connected} onClick={() => runtime.command('cancel')} />}
      {view === 'tasks' && <button type="button" className="btn small subtle agents-task-filter" data-testid="running-clear-role"
        aria-label={plainControls(t('running.clearRole', { role: role ? roleName : t('agents.view.running') }))} onClick={() => switchView('all')}>
        <span>{role ? revealControls(roleName) : t('agents.view.running')}</span><Icon name="x" size={12} />
      </button>}
    </Toolbar>
    <div id="history-filters" className="history-filters" hidden={!filters}>
      <label>{t('history.from')}<input type="datetime-local" data-testid="history-from" value={from} onChange={e => setFrom(e.target.value)} /></label>
      <label>{t('history.to')}<input type="datetime-local" data-testid="history-to" value={to} onChange={e => setTo(e.target.value)} /></label>
      <label>{t('history.status')}<select data-testid="history-status" value={status} onChange={e => setStatus(e.target.value)}>
        <option value="">{t('problems.all')}</option>
        {Object.entries(statusLabels).map(([value, key]) => <option key={value} value={value}>{t(key)}</option>)}
      </select></label>
      <button className="btn small subtle" type="button" data-testid="history-reset" disabled={!filtered} onClick={() => { setStatus(''); setFrom(''); setTo(''); }}>{t('history.reset')}</button>
    </div>
    {invalid && <div role="alert" className="ui-note ui-err" data-testid="history-range-error">{t('history.rangeError')}</div>}
    {(view === 'all' || tasks) && state?.message && <div className="ui-note ui-muted" role="status" data-testid="running-message">{revealControls(state.message)}</div>}
    {state?.controlMessage && <div className="ui-note" role="status" data-testid="running-control-message">{revealControls(state.controlMessage)}</div>}
    {controls.pending && <div className="ui-note" role="status">{t('running.clearing')}</div>}
    {(automation || view === 'all') && runtime.state?.message && <div className="ui-note" role="status">{revealControls(runtime.state.message)}</div>}
    {[controls.error, history.error, sessionHistory.error, activity?.error, (automation || view === 'all') && (rules.error || (runtime.transportError && t('error.hostUnavailable'))), (view === 'advisor' || view === 'all') && error]
      .map((message, index) => message && <div key={index} role="alert" className="ui-note ui-err">{revealControls(message)}</div>)}
    {confirming && confirm && <div className="ui-card-foot agents-task-confirm" role="group" aria-labelledby="history-question" data-testid="history-confirm"
      onKeyDown={e => { if (e.key === 'Escape' && !e.nativeEvent.isComposing) { e.preventDefault(); e.stopPropagation(); close(); } }}>
      <span id="history-question" className="ui-grow">{confirm.single ? revealControls(confirm.single.title || confirm.single.source)
        : `${scope} · ${t('history.removeCount', { count: selected.length })}`}</span>
      <div className="ui-actions"><button type="button" className="btn small subtle" data-testid="history-cancel" autoFocus onClick={close}>{t('dialog.cancel')}</button>
        <button type="button" className="btn small danger" data-testid="history-confirm-yes" disabled={blocked} onClick={remove}>{t('ui.delete')}</button></div>
    </div>}
    <HistoryLog key={filter} category={category} label={label} rows={rows} state={state} restore={restore?.anchor}
      sessionId={sessionId} connected={connected} starts={observed.starts} pending={controls.pending} blocked={blocked || confirming} eligible={eligible}
      truncated={requests.truncated && (view === 'all' || view === 'agent' || view === 'team')} onDelete={ask} openAction={openAction} />
  </div>;
}
