import { useContext, useState } from 'react';
import { formatDuration } from '../format';
import { useT, type MessageKey } from '../i18n';
import { hasPart, ModeContext } from '../modeContext';
import type { BackgroundAgentJob, BackgroundAgentState } from '../protocol';
import type { TranscriptItem } from '../state';
import { useRoleTitle, useTeamTitle } from '../teamsCache';
import { useWorkState } from '../work/store';
import { Icon } from './Icon';
import { BackgroundRunControls, isCurrentJob, isRunningJob } from './BackgroundRunControls';
import { revealControls } from './RevealControls';
import { Badge, type BadgeTone } from './ui';

export function TaskIdentity({ job, role, team }: { job: BackgroundAgentJob; role: string; team?: string }) {
  const t = useT();
  const description = job.description?.trim();
  return <>
    <strong className="agents-task-title">{revealControls(description || t('running.task', { id: job.id }))}</strong>
    <span className="agents-task-meta ui-muted">
      {role && <span>{revealControls(role)}</span>}
      {team && <span data-testid={`running-team-${job.id}`}>{revealControls(team)}</span>}
      {description && <span className="ui-mono">{revealControls(job.id)}</span>}
    </span>
  </>;
}

const STATUS_TONES: Record<string, BadgeTone> = { pending: 'neutral', running: 'info', completed: 'ok', failed: 'error', error: 'error', aborted: 'warn', unknown: 'neutral' };

export function TaskStatus({ job, live }: { job: BackgroundAgentJob; live: boolean }) {
  const t = useT();
  const code = job.status === 'cancelled' || job.status === 'stopped' ? 'aborted' : job.status === 'queued' ? 'pending' : job.status === 'inProgress' ? 'running' : job.status;
  const status = Object.hasOwn(STATUS_TONES, code) ? code : 'unknown';
  const recorded = !live && isRunningJob(job);
  return <Badge tone={recorded ? 'neutral' : STATUS_TONES[status]} testId={`running-status-${job.id}`}>
    {recorded ? t('running.recorded') : t(`agents.status.${status}` as MessageKey)}
  </Badge>;
}

export function TaskProgress({ job }: { job: BackgroundAgentJob }) {
  const t = useT(); const count = job.progress?.toolCount;
  // The engine prepends each new tool to the recent list.
  const tool = job.progress?.recentTools?.[0];
  if (!tool && count == null) return null;
  return <span className="ui-muted">{tool && revealControls(tool)}{tool && count != null && ' · '}{count != null && t('running.tools', { count })}</span>;
}

export function currentTurnJobs(state: BackgroundAgentState | undefined, sessionId: string | undefined, promptId: string | undefined, items: TranscriptItem[]): BackgroundAgentJob[] {
  if (!promptId || !sessionId || state?.sessionId !== sessionId) return [];
  const start = items.findLastIndex(item => item.kind === 'user' && item.promptId === promptId);
  if (start < 0) return [];
  // Messages accepted by an existing subagent also belong beside the current turn; neither starts a main-agent turn.
  const next = items.findIndex((item, index) => index > start && item.kind === 'user' && item.promptId !== undefined && item.promptId !== promptId && !item.steered && !item.subagentAccepted);
  const toolIds = new Set(start < 0 ? [] : items.slice(start + 1, next < 0 ? undefined : next).filter(item => item.kind === 'tool').map(item => item.toolCallId));
  return state.jobs.filter(job => isCurrentJob(state, job) && isRunningJob(job) && (job.promptId ? job.promptId === promptId : !!job.parentToolCallId && toolIds.has(job.parentToolCallId)));
}
export function MemberProgress({ job, state, sessionId, disabled = false }: { job: BackgroundAgentJob; state?: BackgroundAgentState; sessionId?: string; disabled?: boolean }) {
  const role = useRoleTitle(job.agent); const team = useTeamTitle(job.team ?? '');
  return <li data-testid={`live-member-${job.id}`}>
    <TaskIdentity job={job} role={role} team={team} />
    <div className="agents-task-details">
      <TaskStatus job={job} live={isCurrentJob(state, job)} />
      <TaskProgress job={job} />
      {job.progress?.durationMs != null && <span className="ui-muted">{formatDuration(job.progress.durationMs)}</span>}
      <div className="run-row-actions"><BackgroundRunControls state={state} job={job} sessionId={sessionId} disabled={disabled} /></div>
    </div>
  </li>;
}
export function LiveAgentProgress({ sessionId, promptId, items, disabled = false }: { sessionId?: string; promptId?: string; items: TranscriptItem[]; disabled?: boolean }) {
  const t = useT(); const [open, setOpen] = useState(false); const state = useWorkState('background');
  const cards = new Set(items.filter(item => item.kind === 'tool').map(item => item.toolCallId));
  // Ultra's own rows already show its workers.
  const ultra = hasPart(useContext(ModeContext)?.info?.mode, 'ultra');
  const jobs = currentTurnJobs(state, sessionId, promptId, items).filter(job => (!ultra || !!job.team) && (!job.parentToolCallId || !cards.has(job.parentToolCallId)));
  if (!jobs.length) return null;
  return <div className="live-agent-progress" data-testid="live-agent-progress"><div className="live-progress-head"><button className="conversation-strip-toggle" type="button" data-testid="live-progress-toggle" aria-expanded={open} onClick={() => setOpen(!open)}><Icon name={open ? 'chevronDown' : 'chevron'} size={12} /><strong>{t('progress.title', { count: jobs.length })}</strong></button></div>{open && <ol className="live-members">{jobs.map(job => <MemberProgress key={job.id} job={job} state={state} sessionId={sessionId} disabled={disabled} />)}</ol>}</div>;
}
