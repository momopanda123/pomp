import { useEffect, useMemo, useRef, useState } from 'react';
import { roleTitle } from '../bundledDescriptions';
import { formatDuration } from '../format';
import { useNow } from '../hooks';
import { useT } from '../i18n';
import { canDeleteBackgroundJob, type BackgroundAgentJob, type BackgroundAgentState } from '../protocol';
import { useRoster } from '../teamsCache';
import { useWorkState } from '../work/store';
import { BackgroundRunControls, isRunningJob, useBackgroundControl } from './BackgroundRunControls';
import { Icon } from './Icon';
import { TaskIdentity, TaskProgress, TaskStatus } from './LiveAgentProgress';
import { plainControls, revealControls } from './RevealControls';
import { ViewSection } from './ViewSection';
import { Cell, DataTable, IconButton, Pager, Row, SearchBox, Toolbar, matches, refocus, usePaged } from './ui';

export interface ObservedAgents {
  state?: BackgroundAgentState;
  active: BackgroundAgentJob[];
  recent: BackgroundAgentJob[];
  counts: ReadonlyMap<string, number>;
  starts: ReadonlyMap<string, number>;
}

/** Only a live snapshot of this conversation contributes to activity. Archives have no live clocks or run controls. */
export function useObservedAgents(sessionId: string | undefined, connected: boolean): ObservedAgents {
  const snapshot = useWorkState('background');
  const state = snapshot?.state === 'live' && (!sessionId || snapshot.sessionId !== sessionId) ? undefined : snapshot;
  const live = connected && state?.state === 'live';
  const observed = useMemo(() => {
    const active: BackgroundAgentJob[] = [], recent: BackgroundAgentJob[] = [];
    const counts = new Map<string, number>();
    for (const job of state?.jobs ?? []) {
      if (live && isRunningJob(job)) {
        active.push(job);
        counts.set(job.agent, (counts.get(job.agent) ?? 0) + 1);
      } else recent.push(job);
    }
    recent.sort((a, b) => (b.lastUpdate ?? 0) - (a.lastUpdate ?? 0));
    return { state, active, recent, counts };
  }, [state, live]);

  // The final duration may be from an earlier progress report. Remember start estimates even for jobs off the current page.
  const starts = useMemo(() => new Map<string, number>(), [state?.root, sessionId, live]);
  useEffect(() => {
    for (const job of observed.active) {
      const reported = job.progress?.durationMs;
      if (reported == null || job.lastUpdate == null) continue;
      const start = job.lastUpdate - reported;
      starts.set(job.id, Math.min(starts.get(job.id) ?? start, start));
    }
  }, [observed.active, starts]);
  return { ...observed, starts };
}

export function RunningCard({ observed, sessionId, role, onClearRole }: {
  observed: ObservedAgents; sessionId?: string; role?: string; onClearRole: () => void;
}) {
  const t = useT(); const { state } = observed;
  const [query, setQuery] = useState(''); const search = useRef<HTMLInputElement>(null);
  const { role: findRole, teams } = useRoster();
  const nameOf = (name: string) => roleTitle(findRole(name), t, name);
  const teamNames = useMemo(() => new Map(teams.map(team => [team.id.toLowerCase(), team.title])), [teams]);
  function filter(jobs: BackgroundAgentJob[]) {
    if (!role && !query) return jobs;
    return jobs.filter(job => (!role || job.agent === role) && matches(query, job.description, job.id, job.agent, nameOf(job.agent),
      job.team, job.team && teamNames.get(job.team.toLowerCase()), job.parentToolCallId, job.progress?.recentTools?.[0]));
  }
  const reset = `${role ?? ''}:${query}`;
  const active = usePaged(filter(observed.active), reset);
  const recent = usePaged(filter(observed.recent), reset);
  const roleName = role && nameOf(role);
  const { blocked, pending, error, run } = useBackgroundControl(state);
  const [deleting, setDeleting] = useState<{ action: 'clear' } | { action: 'delete'; id: string } | null>(null);
  const mode = state?.state;
  const count = useMemo(() => mode ? observed.recent.reduce((n, job) => n + Number(canDeleteBackgroundJob(mode, job)), 0) : 0, [mode, observed.recent]);
  const target = deleting?.action === 'delete' && mode ? recent.slice.find(job => job.id === deleting.id && canDeleteBackgroundJob(mode, job)) : undefined;
  const confirming = deleting?.action === 'clear' ? count > 0 : !!target;
  useEffect(() => { if (deleting && !confirming) setDeleting(null); }, [deleting, confirming]);
  function cancel() {
    refocus(target ? `running-delete-${target.id}` : 'running-clear');
    setDeleting(null);
  }
  function remove() {
    if (!deleting || !confirming || blocked || (mode !== 'live' && mode !== 'archived')) return;
    run({ ...deleting, state: mode });
    setDeleting(null);
    search.current?.focus();
  }

  function group(paged: typeof active, live: boolean) {
    if (!paged.total) return null;
    const label = t(live ? 'running.active' : 'running.recent');
    const prefix = live ? 'running' : 'running-recent';
    return <>
      <h3 className="agents-task-group">{label} <span data-testid={`${prefix}-count`}>{paged.total}</span></h3>
      <DataTable columns="minmax(0, 1fr)" label={label} testId={`${prefix}-table`}>
        {paged.slice.map(job => <Row key={job.id} testId={`running-row-${job.id}`}>
          <Cell wrap className="agents-name-cell">
            <TaskIdentity job={job} role={nameOf(job.agent)} team={job.team && (teamNames.get(job.team.toLowerCase()) || job.team)} />
            <span className="agents-task-details">
              <TaskStatus job={job} live={live} />
              <TaskProgress job={job} />
              <TaskTime job={job} live={live} start={observed.starts.get(job.id)} />
              {live && <span className="run-row-actions"><BackgroundRunControls state={state} job={job} sessionId={sessionId} disabled={pending} /></span>}
              {!live && mode && canDeleteBackgroundJob(mode, job) && <span className="run-row-actions">
                <IconButton icon="trash" tone="danger" label={plainControls(t('running.delete', { id: job.id }))} testId={`running-delete-${job.id}`}
                  disabled={blocked || confirming} onClick={() => setDeleting({ action: 'delete', id: job.id })} />
              </span>}
            </span>
          </Cell>
        </Row>)}
      </DataTable>
      <Pager paged={paged} testId={`${prefix}-pager`} />
    </>;
  }

  return <ViewSection sectionKey="agents-running" className="ui-page-section" headingLevel="h2" title={t('agents.view.running')} active={active.total > 0} revealOnMount={!!role} bodyClassName="ui-flush">
    {state?.message && <p className="ui-note ui-muted" role="status" data-testid="running-message">{revealControls(state.message)}</p>}
    {state?.controlMessage && <p className="ui-note ui-muted" role="status" data-testid="running-control-message">{revealControls(state.controlMessage)}</p>}
    <Toolbar>
      <SearchBox value={query} onChange={setQuery} inputRef={search} label={t('running.search')} testId="running-search" />
      {roleName && <button type="button" className="btn small subtle agents-task-filter" data-testid="running-clear-role"
        aria-label={plainControls(t('running.clearRole', { role: roleName }))} onClick={() => { onClearRole(); search.current?.focus(); }}>
        <span>{revealControls(roleName)}</span><Icon name="x" size={12} />
      </button>}
      <button type="button" className="btn small subtle" data-testid="running-clear" disabled={!count || blocked || confirming}
        onClick={() => setDeleting({ action: 'clear' })}><Icon name="trash" size={11} />{t('running.clear')}</button>
    </Toolbar>
    {pending && <p className="ui-note ui-muted" role="status">{t('running.clearing')}</p>}
    {error && <p className="ui-note" role="alert">{error}</p>}
    {confirming && <div className="ui-card-foot agents-task-confirm" role="group" aria-labelledby="running-question" data-testid="running-confirm"
      onKeyDown={event => {
        if (event.key === 'Escape' && !event.nativeEvent.isComposing) { event.preventDefault(); event.stopPropagation(); cancel(); }
      }}>
      <span id="running-question" className="ui-grow">{target ? revealControls(t('running.deleteQuestion', { name: target.description?.trim() || target.id }))
        : t(mode === 'archived' ? 'running.clearArchive' : 'running.clearQuestion', { count })}
        {!target && recent.total < observed.recent.length && <span className="ui-muted"> ({t('running.includeHidden')})</span>}
      </span>
      <div className="ui-actions">
        <button type="button" className="btn small subtle" data-testid="running-cancel" autoFocus onClick={cancel}>{t('dialog.cancel')}</button>
        <button type="button" className="btn small danger" data-testid="running-confirm-yes" disabled={blocked} onClick={remove}>{t(target ? 'ui.delete' : 'running.clear')}</button>
      </div>
    </div>}
    {group(active, true)}
    {group(recent, false)}
    {!active.total && !recent.total && <p className="ui-note ui-muted" role="status" data-testid="running-empty">{t(role || query.trim() ? 'running.noMatches' : 'running.empty')}</p>}
  </ViewSection>;
}

function TaskTime({ job, live, start }: { job: BackgroundAgentJob; live: boolean; start?: number }) {
  const t = useT(); const reported = job.progress?.durationMs; const update = job.lastUpdate;
  const now = useNow(live && reported != null && update != null, 1000);
  const duration = reported == null || update == null ? reported : live ? reported + Math.max(0, now - update) : Math.max(reported, update - (start ?? update));
  const ended = !isRunningJob(job) && update ? new Date(update) : undefined;
  if (!ended && duration == null) return null;
  const endedLabel = ended ? t('running.endedAt', { time: ended.toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }) }) : '';
  return <span className="ui-muted" data-testid={`running-time-${job.id}`} title={ended?.toLocaleString()}>{[duration != null && formatDuration(duration), endedLabel].filter(Boolean).join(' · ')}</span>;
}
