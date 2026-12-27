import { useMemo } from 'react';
import { roleTitle } from '../bundledDescriptions';
import type { AgentHistoryEntry, BackgroundSession, ConversationTab } from '../conversationProtocol';
import { formatDuration } from '../format';
import { useT, type MessageKey } from '../i18n';
import { canDeleteBackgroundJob, type AdvisorNote, type BackgroundAgentJob, type BackgroundAgentState, type ProjectHookState, type SessionEntry } from '../protocol';
import type { RemoteState } from '../remoteChannels';
import { sessionLabel } from '../sessionHistory';
import { isCurrentJob } from './BackgroundRunControls';
import { stateLabel } from '../stateLabels';
import { useRoster } from '../teamsCache';
import { RULE_EVENTS, type AgentHookRules, type RuleEvent } from './AgentHooksPanel';
import type { BadgeTone } from './ui';

export const categories = ['all', 'session', 'agent', 'team', 'advisor', 'workflow', 'automation', 'remote'] as const;
export type Category = typeof categories[number];
export const categoryLabel: Record<Category, MessageKey> = {
  all: 'problems.all', session: 'history.sessions', agent: 'tab.agents', team: 'agents.view.teams', advisor: 'agents.view.advisors',
  workflow: 'hooks.kind.workflow', automation: 'work.view.automation', remote: 'tab.remote',
};
export const statusLabels = {
  active: 'agents.status.running', waiting: 'agents.status.pending', done: 'agents.status.completed', failed: 'agents.status.failed',
  stopped: 'agents.status.aborted', warning: 'state.warning', info: 'history.info',
} satisfies Record<string, MessageKey>;
type Status = keyof typeof statusLabels;
export const tones: Record<Status, BadgeTone> = {
  active: 'info', waiting: 'warn', done: 'ok', failed: 'error', stopped: 'warn', warning: 'warn', info: 'neutral',
};
export interface HistoryRow {
  key: string; category: Exclude<Category, 'all'>; at: number;
  kind: 'session' | 'job' | 'request' | 'run' | 'event' | 'hook' | 'note' | 'remote';
  /** Only a stable, host-issued ID of a removable record. Never a display index. */
  removeId?: string;
  /** Conversation session ID tied to this record, openable only when still live or saved. */
  sessionId?: string;
  /** Fallback session ID (e.g. sender tab of a relayed request when the target channel session is gone). */
  fallbackSessionId?: string;
  /** Turn/message anchor metadata for scrolling to the matching turn after opening its session. */
  promptId?: string;
  jumpText?: string;
  jumpAt?: number;
  advisorName?: string;
  title: string; source: string; detail?: string; label: string; status: Status;
  session?: SessionEntry; job?: BackgroundAgentJob; request?: AgentHistoryEntry;
}

function outcome(value: string): Status {
  switch (value.split(':', 1)[0].trim().toLowerCase()) {
    case 'starting': case 'delivered': case 'running': case 'inprogress': case 'in_progress': case 'working': case 'terminal job active': return 'active';
    case 'waiting': case 'queued': case 'pending': case 'approval': case 'awaiting approval': case 'awaitingapproval': return 'waiting';
    case 'done': case 'completed': case 'succeeded': case 'exited': case 'notified': case 'forwarded': return 'done';
    case 'error': case 'failed': case 'blocked or failed': case 'denied': case 'refused': case 'timedout': case 'blocker': return 'failed';
    case 'aborted': case 'cancelled': case 'stopped': return 'stopped';
    case 'skipped': case 'suppressed': case 'blocked': case 'warning': case 'warn': case 'concern': return 'warning';
    default: return 'info';
  }
}

// Missing timestamps sort last. Do not invent an occurrence time when replaying an older snapshot.
const timestamp = (value?: string) => value ? Date.parse(value) : NaN;
const sortTime = (row: HistoryRow) => Number.isFinite(row.at) ? row.at : -Infinity;

const finishedRequests = new Set(['completed', 'aborted', 'error']);
const finishedRuns = new Set(['done', 'failed', 'notified', 'skipped', 'stopped']);
const finishedHooks = new Set(['denied', 'exited', 'failed', 'cancelled', 'timedOut', 'blocked or failed', 'result unavailable', 'cancellation requested']);

export function useHistoryRows(locale: string, rules: AgentHookRules, hooks: ProjectHookState | undefined,
  background: BackgroundAgentState | undefined, connected: boolean, requests: AgentHistoryEntry[], notes: AdvisorNote[], remote: RemoteState | null,
  sessions: readonly SessionEntry[] = [], activeSessionId?: string, tabs: readonly ConversationTab[] = [], backgroundSessions: readonly BackgroundSession[] = []) {
  const t = useT(); const roster = useRoster();
  return useMemo(() => {
    const rows: HistoryRow[] = [];
    function displayName(kind: 'agent' | 'team', id: string) {
      return kind === 'agent' ? roleTitle(roster.role(id), t, id) : roster.team(id)?.title || id;
    }
    const openTabs = new Map(tabs.map(tab => [tab.sessionId, tab] as const));
    const bgById = new Map(backgroundSessions.map(item => [item.sessionId, item] as const));
    for (const entry of sessions) {
      const current = activeSessionId !== undefined ? entry.sessionId === activeSessionId : entry.current === true;
      const tab = entry.sessionId ? openTabs.get(entry.sessionId) : undefined;
      const bg = entry.sessionId ? bgById.get(entry.sessionId) : undefined;
      const partner = entry.partner ?? tab?.partner ?? bg?.partner;
      const partnerLabel = !partner || partner.kind === 'main' ? 'POMP' : displayName(partner.kind, partner.id ?? '');
      const waiting = bg?.waiting === true || tab?.waiting === true;
      const running = bg?.isRunning === true || tab?.isRunning === true;
      const status: Status = waiting ? 'waiting' : running || current ? 'active' : bg?.completedUnseen ? 'done' : 'info';
      const label = waiting ? t('session.bg.waiting') : running ? t('session.bg.running') : current ? t('history.current') : bg?.completedUnseen ? t('session.bg.done') : t('history.saved');
      const emptyCurrent = current && entry.messageCount === 0 && !entry.name?.trim();
      const source = [partnerLabel, entry.messageCount !== undefined && t('session.messages', { count: entry.messageCount })].filter(Boolean).join(' · ');
      rows.push({
        key: `session:${entry.id}`, kind: 'session', category: 'session', at: timestamp(entry.activityUtc ?? entry.modifiedUtc),
        removeId: !emptyCurrent && entry.sessionId ? entry.id : undefined,
        sessionId: entry.sessionId ?? entry.id, session: entry,
        title: sessionLabel(t, entry.sessionId ?? entry.id, entry.name || entry.title),
        source, detail: entry.sessionId || undefined, status, label,
      });
    }
    // The job's last update belongs in the log, but its originating request anchors the chat turn.
    const owners = new Map<string, AgentHistoryEntry>();
    if (background?.jobs.length) for (const request of requests) {
      if (request.sessionId !== background.sessionId) continue;
      for (const member of request.members) if (!owners.has(member.jobId)) owners.set(member.jobId, request);
    }
    for (const job of background?.jobs ?? []) {
      const member = owners.get(job.id);
      const owner = job.promptId && member?.promptId && job.promptId !== member.promptId ? undefined : member;
      const status = outcome(job.status);
      const at = job.lastUpdate != null && job.lastUpdate > 0 && job.lastUpdate <= 8.64e15 ? job.lastUpdate : NaN;
      rows.push({ key: `job:${job.id}`, kind: 'job', category: job.team ? 'team' : 'agent', at, job,
        sessionId: background?.sessionId || undefined,
        promptId: job.promptId || owner?.promptId || undefined,
        jumpText: owner?.text, jumpAt: owner ? timestamp(owner.startedAt) : undefined,
        removeId: background && canDeleteBackgroundJob(background.state, job) ? job.id : undefined,
        title: job.description?.trim() || t('running.task', { id: job.id }),
        source: [job.team && displayName('team', job.team), displayName('agent', job.agent), job.id].filter(Boolean).join(' · '), detail: job.result ?? undefined,
        status: !(connected && isCurrentJob(background, job)) && (status === 'active' || status === 'waiting') ? 'info' : status, label: stateLabel(job.status, locale) });
    }
    for (const request of requests) {
      const { target, status } = request;
      const source = target.kind === 'team' ? (roster.team(target.id)?.title || target.title || target.id)
        : target.kind === 'agent' ? (roster.role(target.id) ? displayName('agent', target.id) : target.title || target.id)
        : target.title || target.id;
      const primarySessionId = request.targetSessionId || request.sessionId || undefined;
      const fallbackSessionId = request.targetSessionId && request.sessionId && request.targetSessionId !== request.sessionId
        ? request.sessionId : undefined;
      rows.push({ key: `request:${request.id}`, kind: 'request', category: target.kind === 'team' ? 'team' : 'agent', at: timestamp(request.startedAt),
        sessionId: primarySessionId,
        fallbackSessionId,
        promptId: request.promptId || undefined,
        jumpText: request.text || undefined,
        removeId: !request.pinned && finishedRequests.has(status) ? request.id : undefined,
        title: request.label || request.text, source, request,
        status: outcome(status), label: status === 'aborted' ? t('agents.status.aborted') : stateLabel(status, locale) });
    }
    const linked = new Set(rules.rules.filter(rule => rule.action === 'workflow').map(rule => rule.id));
    for (const run of rules.runs) {
      const workflow = run.workflowId || run.ruleId.startsWith('workflow:') || linked.has(run.ruleId);
      const scheduled = timestamp(run.scheduledFor);
      rows.push({ key: `run:${run.id}`, kind: 'run', category: workflow ? 'workflow' : 'automation', at: timestamp(run.at), title: run.rule,
        sessionId: run.sessionId || undefined,
        removeId: finishedRuns.has(run.status) ? run.id : undefined,
        source: t(`automation.trigger.${run.trigger}`) + (Number.isFinite(scheduled) ? ` · ${new Date(scheduled).toLocaleString(locale)}` : ''),
        detail: [run.detail, run.tokens != null && t('automation.tokens', { count: run.tokens.toLocaleString(locale) })].filter(Boolean).join(' · '),
        status: outcome(run.status), label: t(`automation.status.${run.status}`) });
    }
    rules.log.forEach((event, index) => {
      const source = event.source.startsWith('team ') ? displayName('team', event.source.slice(5)) : event.source.startsWith('agent ') ? displayName('agent', event.source.slice(6)) : event.source;
      const signal = RULE_EVENTS.includes(event.event as RuleEvent) ? t(`agentHooks.event.${event.event as RuleEvent}`) : t('state.unknown');
      rows.push({ key: `event:${event.id || index}`, kind: 'event', removeId: event.id, category: 'automation', at: timestamp(event.at), title: event.rule, source: signal,
        detail: source, status: outcome(event.outcome), label: stateLabel(event.outcome, locale, 'outcome') });
    });
    hooks?.history.forEach((hook, index) => rows.push({ key: `hook:${hook.id || index}`, kind: 'hook', category: 'automation',
      removeId: finishedHooks.has(hook.status) ? hook.id : undefined,
      at: timestamp(hook.createdUtc), title: hook.name, source: stateLabel(hook.event, locale), detail: [hook.path, hook.error].filter(Boolean).join('\n'),
      status: hook.error ? 'failed' : outcome(hook.status), label: stateLabel(hook.status, locale) }));
    notes.forEach((note, index) => {
      const severity = note.severity;
      const label = severity === 'blocker' || severity === 'concern' || severity === 'nit' ? t(`advisors.severity.${severity}`) : severity || t('history.info');
      rows.push({ key: `note:${note.historyId || index}`, kind: 'note', removeId: note.historyId, category: 'advisor', at: timestamp(note.at), title: note.note,
        sessionId: activeSessionId || undefined,
        jumpText: note.note || undefined, advisorName: note.advisor || undefined,
        source: note.advisor, status: outcome(severity ?? ''), label });
    });
    if (remote) {
      const names = new Map(remote.connectors.map(connector => [connector.id, connector.name]));
      remote.activity.forEach((event, index) => {
        const status = outcome(event.level);
        rows.push({ key: `remote:${event.id || index}`, kind: 'remote', removeId: event.id, category: 'remote', at: timestamp(event.at), title: event.text,
          source: [names.get(event.connector) || event.connector, event.user, event.room].filter(Boolean).join(' · '),
          status, label: status === 'failed' ? t('state.error') : t(statusLabels[status]), detail: event.kind });
      });
    }
    // The recent-session picker can reorder equal timestamps on a visit. The log must not.
    return rows.sort((a, b) => sortTime(b) - sortTime(a) ||
      (a.session && b.session ? a.key.localeCompare(b.key) : Number(!!b.session) - Number(!!a.session)));
  }, [t, locale, roster, sessions, activeSessionId, tabs, backgroundSessions, background, connected, requests, rules.rules, rules.runs, rules.log, hooks, notes, remote]);
}

export function memberDetails(request: AgentHistoryEntry) {
  return request.members.map(member => [member.agent, member.jobId, member.durationMs != null && formatDuration(member.durationMs), member.result]
    .filter(Boolean).join(' · ')).join('\n');
}
