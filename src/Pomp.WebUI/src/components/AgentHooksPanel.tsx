import { roleTitle } from '../bundledDescriptions';
import { useContext, useEffect, useRef, useState } from 'react';
import { TeamsContext, effectiveRoles, effectiveTeams } from '../teamsCache';
import { onMessage, type AgentHookRule, type AgentsStatePayload, type AutomationAccess, type AutomationRun, type AutomationSchedule } from '../protocol';
import { useT, type Translate } from '../i18n';
import { newId } from '../format';
import { sendToolsCommand, type WorkflowInfo } from '../toolsProtocol';
import { useHostCommand } from '../useHostCommand';
import { useRefreshOnShow } from '../useRefreshOnShow';
import { Field, Segmented } from './ui';

export const RULE_NAME_LIMIT = 60;
const MESSAGE_LIMIT = 2000;
const SLUG_REGEX = /^[a-z0-9-]{2,40}$/;
const CONTROL_REGEX = /[\0-\b\v\f\x0e-\x1f\x7f]/;

export type RuleEvent = AgentHookRule['event'];
type SourceKind = AgentHookRule['sourceKind'];
type TargetKind = NonNullable<AgentHookRule['targetKind']>;
/** Rule fields the page sends on save; the host stamps id and revision. */
export type AgentHookRuleInput = Omit<AgentHookRule, 'id' | 'revision'>;

const GLOB_LIMIT = 200;
/** Mirrors ProjectHook.Pattern: a relative glob with only *, ** and ? wildcards. */
const globValid = (glob: string) => glob.length <= GLOB_LIMIT && !/[\0-\x1f\x7f:[\]{}(),]/.test(glob) && !/^[\\/]/.test(glob) && !glob.replace(/\\/g, '/').split('/').includes('..');

/** Time triggers first: a schedule or Run now only. */
export const RULE_EVENTS: RuleEvent[] = ['schedule', 'manual', 'agent.completed', 'agent.failed', 'team.completed', 'team.failed', 'feedback.waiting', 'ide.saved', 'ide.build.succeeded', 'ide.build.failed'];
const isIdeEvent = (event: RuleEvent) => event.startsWith('ide.');
/** A schedule or Run now triggers the rule, not an agent, team or IDE event: no source, and no chat forwarding. */
export const isTimeEvent = (event: RuleEvent) => event === 'schedule' || event === 'manual';

/** Mirrors the host's schedule check: a 5-field local-time cron (`*`, `*\/n`, `a`, `a-b`, `a-b/n` or a comma list of those) or `once YYYY-MM-DDTHH:MM`. */
const CRON_RANGES: readonly (readonly [number, number])[] = [[0, 59], [0, 23], [1, 31], [1, 12], [0, 7]];
const cronFieldValid = (field: string, [min, max]: readonly [number, number]) => field.split(',').every(part => {
  const match = /^(?:(\*)|(\d{1,2})(?:-(\d{1,2}))?)(?:\/(\d{1,2}))?$/.exec(part);
  if (!match) return false;
  if (match[4] !== undefined && (Number(match[4]) < 1 || (!match[1] && match[3] === undefined))) return false;
  if (match[1]) return true;
  const from = Number(match[2]), to = match[3] === undefined ? from : Number(match[3]);
  return from >= min && to <= max && from <= to;
});
const onceParts = (value: string) => {
  const match = /^once (\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})$/.exec(value);
  if (!match) return null;
  const [year, month, day, hour, minute] = match.slice(1).map(Number) as [number, number, number, number, number];
  const date = new Date(year, month - 1, day);
  return date.getFullYear() === year && date.getMonth() === month - 1 && date.getDate() === day && hour < 24 && minute < 60 ? { date: `${match[1]}-${match[2]}-${match[3]}`, time: `${match[4]}:${match[5]}` } : null;
};
export function scheduleValid(value: string): boolean {
  if (value.startsWith('once')) return onceParts(value) !== null;
  const fields = value.split(' ');
  return fields.length === 5 && fields.every((field, index) => cronFieldValid(field, CRON_RANGES[index]!));
}

/** The schedule part of the form: a preset (mapped to cron exactly as the host documents it), a one-shot time or a raw cron expression. */
export type ScheduleRepeat = 'hourly' | 'daily' | 'weekdays' | 'weekly' | 'once' | 'cron';
export const SCHEDULE_REPEATS: readonly ScheduleRepeat[] = ['hourly', 'daily', 'weekdays', 'weekly', 'once', 'cron'];
export interface ScheduleDraft { repeat: ScheduleRepeat; minute: string; time: string; weekday: string; date: string; cron: string }
const pad2 = (value: number) => String(value).padStart(2, '0');
const localDate = (date: Date) => `${date.getFullYear()}-${pad2(date.getMonth() + 1)}-${pad2(date.getDate())}`;
const emptySchedule = (): ScheduleDraft => ({ repeat: 'weekdays', minute: '0', time: '09:00', weekday: '1', date: localDate(new Date()), cron: '' });
const NUM = '(0|[1-9]\\d?)';
const HOURLY = new RegExp(`^${NUM} \\* \\* \\* \\*$`), DAILY = new RegExp(`^${NUM} ${NUM} \\* \\* \\*$`);
const WEEKDAYS = new RegExp(`^${NUM} ${NUM} \\* \\* 1-5$`), WEEKLY = new RegExp(`^${NUM} ${NUM} \\* \\* ([0-6])$`);
/** A stored schedule string as form fields; a string that matches no preset opens as cron. */
export function parseSchedule(value: string): ScheduleDraft {
  const draft = emptySchedule();
  if (!value) return draft;
  const once = onceParts(value);
  if (once) return { ...draft, repeat: 'once', date: once.date, time: once.time };
  const hourly = HOURLY.exec(value);
  if (hourly && Number(hourly[1]) <= 59) return { ...draft, repeat: 'hourly', minute: hourly[1]! };
  for (const [repeat, pattern] of [['daily', DAILY], ['weekdays', WEEKDAYS], ['weekly', WEEKLY]] as const) {
    const match = pattern.exec(value);
    if (match && Number(match[1]) <= 59 && Number(match[2]) <= 23) return { ...draft, repeat, time: `${pad2(Number(match[2]))}:${pad2(Number(match[1]))}`, ...(repeat === 'weekly' ? { weekday: match[3]! } : {}) };
  }
  return { ...draft, repeat: 'cron', cron: value };
}
/** The schedule string the host stores; invalid input yields a string `scheduleValid` refuses. */
export function composeSchedule(draft: ScheduleDraft): string {
  if (draft.repeat === 'cron') return draft.cron.trim().split(/\s+/).join(' ');
  if (draft.repeat === 'hourly') return `${/^\d{1,2}$/.test(draft.minute.trim()) ? Number(draft.minute.trim()) : draft.minute.trim()} * * * *`;
  if (!/^\d{2}:\d{2}$/.test(draft.time)) return '';
  if (draft.repeat === 'once') return `once ${draft.date}T${draft.time}`;
  const [hour, minute] = draft.time.split(':').map(Number) as [number, number];
  return `${minute} ${hour} * * ${draft.repeat === 'daily' ? '*' : draft.repeat === 'weekdays' ? '1-5' : draft.weekday}`;
}
const weekdayName = (day: number, locale: string, style: 'long' | 'short') => new Intl.DateTimeFormat(locale, { weekday: style }).format(new Date(2023, 0, 1 + day));
/** A readable schedule (평일 09:00); an expression that is no preset reads as itself. */
export function scheduleSummary(value: string | undefined, locale: string, t: Translate): string {
  if (!value) return '';
  const draft = parseSchedule(value);
  switch (draft.repeat) {
    case 'hourly': return t('automation.summary.hourly', { minute: pad2(Number(draft.minute)) });
    case 'daily': return t('automation.summary.daily', { time: draft.time });
    case 'weekdays': return t('automation.summary.weekdays', { time: draft.time });
    case 'weekly': return t('automation.summary.weekly', { day: weekdayName(Number(draft.weekday), locale, 'short'), time: draft.time });
    case 'once': return t('automation.summary.once', { date: new Date(`${draft.date}T${draft.time}`).toLocaleDateString(locale), time: draft.time });
    default: return `cron ${value}`;
  }
}

const WORKFLOW_NAME_LIMIT = 100;
/** Mirrors the host's workflow reference check: `project:` or `user:` and a file-safe name. */
export function workflowRefValid(value: string): boolean {
  const match = /^(project|user):(.*)$/s.exec(value);
  const name = match?.[2] ?? '';
  return !!match && name.length >= 1 && name.length <= WORKFLOW_NAME_LIMIT && !/[\0-\x1f\x7f/\\:]/.test(name) && name !== '.' && name !== '..';
}
export const workflowRef = (row: Pick<WorkflowInfo, 'scope' | 'name'>) => `${row.scope}:${row.name}`;

/** Saved workflows (Tools › 워크플로) a workflow rule can start: read on show and when the workspace or conversation changes, as the Work tab does. */
export function useSavedWorkflows({ workspaceKey, sessionId, connected, active }: { workspaceKey?: string; sessionId?: string; connected: boolean; active: boolean }) {
  const [rows, setRows] = useState<WorkflowInfo[]>([]);
  const scopeKey = `${workspaceKey ?? ''}|${sessionId ?? ''}`; const lastScope = useRef(scopeKey);
  useEffect(() => {
    setRows([]);
    if (lastScope.current !== scopeKey) { lastScope.current = scopeKey; if (connected && active && workspaceKey) sendToolsCommand('workflows', { requestId: newId(), action: 'refresh' }); }
    return onMessage(message => {
      if (message.type !== 'workflows/state') return;
      if (Array.isArray(message.payload.workflows)) setRows(message.payload.workflows);
    });
  }, [workspaceKey, sessionId]);
  useRefreshOnShow(connected && active && !!workspaceKey, () => sendToolsCommand('workflows', { requestId: newId(), action: 'refresh' }));
  return rows;
}

export interface RuleFire { at: string; rule: string; event: string; source: string; outcome: string }

/** The automation rules of this conversation (`agentHooks/*`): rules, recent firings, the workspace's run history and next runs, and the auto-forward switch. `onSaved` runs when a save is answered without error. */
export function useAgentHookRules({ workspaceKey, sessionId, connected, inert, onSaved }: { workspaceKey?: string; sessionId?: string; connected: boolean; inert: boolean; onSaved: () => void }) {
  const [rules, setRules] = useState<AgentHookRule[]>([]);
  const [log, setLog] = useState<RuleFire[]>([]);
  const [runs, setRuns] = useState<AutomationRun[]>([]);
  const [schedules, setSchedules] = useState<AutomationSchedule[]>([]);
  const [autoForward, setAutoForward] = useState(false);
  const [forwards, setForwards] = useState(0);
  const [maxForwards, setMaxForwards] = useState(10);
  // False until this workspace and conversation's rules were read: the Work tab's Automation chip shows no count and keeps the view meanwhile.
  const [loaded, setLoaded] = useState(false);
  const saved = useRef(onSaved); saved.current = onSaved;
  const { pending, error, run } = useHostCommand<'agentHooks/command', 'agentHooks/state', 'save'>('agentHooks/command', 'agentHooks/state', { root: workspaceKey, sessionId }, connected && !inert, (payload, answered) => {
    if (!Array.isArray(payload.rules) || !Array.isArray(payload.log)) return;
    setRules(payload.rules); setLog(payload.log); setLoaded(true);
    setRuns(Array.isArray(payload.runs) ? payload.runs : []); setSchedules(Array.isArray(payload.schedules) ? payload.schedules : []);
    setAutoForward(payload.autoForward === true);
    setForwards(typeof payload.forwards === 'number' ? payload.forwards : 0);
    setMaxForwards(typeof payload.maxForwards === 'number' ? payload.maxForwards : 10);
    // Error replies keep the form text (revision conflict, invalid combination); success closes the form the reply answers.
    if (answered?.tag === 'save' && !payload.error) saved.current();
  });
  // The auto-forward switch is per conversation: a new session starts switched off.
  useEffect(() => { setRules([]); setLog([]); setRuns([]); setSchedules([]); setAutoForward(false); setForwards(0); setLoaded(false); }, [workspaceKey, sessionId]);
  useRefreshOnShow(connected && !inert && !!workspaceKey && !!sessionId, () => { void run({ action: 'refresh' }); });
  // Another conversation or workspace while shown: the host does not push its rules, so they are read again.
  const scopeKey = `${workspaceKey ?? ''}|${sessionId ?? ''}`; const lastScope = useRef(scopeKey);
  useEffect(() => {
    if (lastScope.current === scopeKey) return;
    lastScope.current = scopeKey;
    if (connected && !inert && workspaceKey && sessionId) void run({ action: 'refresh' });
  }, [scopeKey]);
  return { rules, log, runs, schedules, autoForward, forwards, maxForwards, pending, error, run, loaded };
}

/** Run safety of prompt and workflow rules: what a run may do, its limits (form text; empty = no limit) and when the chat is told. */
const AUTOMATION_ACCESS: readonly AutomationAccess[] = ['readOnly', 'review', 'mode'];
type RuleNotify = NonNullable<AgentHookRule['notify']>;
const RULE_NOTIFY: readonly RuleNotify[] = ['failure', 'always'];
/** Mirrors the host's limit ranges. */
const TOKEN_LIMIT = [10_000, 50_000_000] as const, RUN_LIMIT = [1, 60] as const;
/** Prompt and workflow rules start an agent: only they carry access, limits and notify. */
const isAgentAction = (action: AgentHookRule['action']) => action === 'prompt' || action === 'workflow';
/** A rule's end date applies to schedules and events: Run now-only rules have none. */
const hasUntil = (event: RuleEvent) => event !== 'manual';
/** A stored `until` before today (local): schedules and events no longer start the rule. */
export const ruleEnded = (rule: AgentHookRule) => !!rule.until && hasUntil(rule.event) && rule.until < localDate(new Date());

/** The rule part of the automation form. */
export interface RuleDraft {
  event: RuleEvent; sourceKind: SourceKind; sourceId: string; glob: string; schedule: ScheduleDraft; targetKind: TargetKind; targetId: string; workflow: string; message: string;
  access: AutomationAccess; tokensPerRun: string; tokensPerDay: string; runsPerHour: string; notify: RuleNotify; until: string;
}
export const emptyRuleDraft = (): RuleDraft => ({ event: 'agent.completed', sourceKind: 'any', sourceId: '', glob: '', schedule: emptySchedule(), targetKind: 'main', targetId: '', workflow: '', message: '',
  access: 'readOnly', tokensPerRun: '500000', tokensPerDay: '2000000', runsPerHour: '4', notify: 'failure', until: '' });
const limitText = (value: number | undefined) => typeof value === 'number' ? String(value) : '';
export const ruleDraftOf = (rule: AgentHookRule): RuleDraft => ({ event: rule.event, sourceKind: rule.sourceKind, sourceId: rule.sourceId ?? '', glob: rule.glob ?? '', schedule: parseSchedule(rule.schedule ?? ''),
  targetKind: rule.targetKind ?? 'main', targetId: rule.targetId ?? '', workflow: rule.workflow ?? '', message: rule.message,
  access: rule.access ?? 'readOnly', tokensPerRun: limitText(rule.tokensPerRun), tokensPerDay: limitText(rule.tokensPerDay), runsPerHour: limitText(rule.runsPerHour),
  notify: rule.notify ?? 'failure', until: rule.until ?? '' });
/** Empty = no limit; otherwise a whole number inside the host's range. */
const limitValid = (text: string, [min, max]: readonly [number, number]) => !text.trim() || (/^\d+$/.test(text.trim()) && Number(text) >= min && Number(text) <= max);
const dateValid = (value: string) => {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value); if (!match) return false;
  return localDate(new Date(Number(match[1]), Number(match[2]) - 1, Number(match[3]))) === value;
};

/**
 * Mirrors AgentHookStore.Validate so invalid rules are refused before they reach the host: source must fit the event, a schedule or Run now
 * rule has no source and never forwards, a schedule needs a valid expression, notify carries no target, forward and prompt need a target and
 * a message, workflow needs a saved workflow, and a team result cannot be forwarded back to the same team. Null when valid.
 */
export function validateRule(name: string, action: AgentHookRule['action'], draft: RuleDraft, t: Translate): string | null {
  const { event, sourceKind, sourceId, glob, targetKind, targetId, workflow, message } = draft;
  const teamEvent = event.startsWith('team.');
  if (!name.trim() || name.trim().length > RULE_NAME_LIMIT || /[\r\n]/.test(name)) return t('agentHooks.nameInvalid');
  if (isTimeEvent(event)) {
    if (sourceKind !== 'any' || sourceId) return t('agentHooks.invalidCombination');
    if (action === 'forward') return t('agentHooks.forwardNeedsEvent');
    if (event === 'schedule' && !scheduleValid(composeSchedule(draft.schedule))) return t('agentHooks.scheduleInvalid');
  } else {
    if (isIdeEvent(event) && sourceKind !== 'any') return t('agentHooks.invalidCombination');
    if (event === 'ide.saved' && !globValid(glob.trim())) return t('agentHooks.globInvalid');
    if (sourceKind === 'any') { if (sourceId) return t('agentHooks.invalidCombination'); }
    else if (sourceKind === 'agent' && !teamEvent && event !== 'feedback.waiting') { if (!SLUG_REGEX.test(sourceId)) return t('agentHooks.sourceRequired'); }
    else if (sourceKind === 'team' && teamEvent) { if (!SLUG_REGEX.test(sourceId)) return t('agentHooks.sourceRequired'); }
    else return t('agentHooks.invalidCombination');
  }
  if (action === 'forward' || action === 'prompt') {
    if (targetKind === 'main') { if (targetId) return t('agentHooks.invalidCombination'); }
    else if (!SLUG_REGEX.test(targetId)) return t(action === 'forward' ? 'agentHooks.targetRequired' : 'agentHooks.promptTargetRequired');
    if (!message.trim()) return t(action === 'forward' ? 'agentHooks.messageRequired' : 'agentHooks.promptRequired');
    if (action === 'forward' && teamEvent && targetKind === 'team' && targetId === sourceId) return t('agentHooks.sameTeam');
  }
  if (action === 'workflow' && !workflowRefValid(workflow)) return t('agentHooks.workflowRequired');
  if (message.length > MESSAGE_LIMIT || CONTROL_REGEX.test(message)) return t('agentHooks.messageInvalid');
  if (isAgentAction(action)) {
    if (!limitValid(draft.tokensPerRun, TOKEN_LIMIT) || !limitValid(draft.tokensPerDay, TOKEN_LIMIT)) return t('automation.tokensInvalid');
    if (!limitValid(draft.runsPerHour, RUN_LIMIT)) return t('automation.runsInvalid');
  }
  if (hasUntil(event) && draft.until && !dateValid(draft.until)) return t('automation.untilInvalid');
  return null;
}
export function ruleInput(name: string, enabled: boolean, action: AgentHookRule['action'], draft: RuleDraft): AgentHookRuleInput {
  const time = isTimeEvent(draft.event), targeted = action === 'forward' || action === 'prompt';
  const limit = (text: string) => text.trim() ? Number(text) : undefined;
  const tokensPerRun = limit(draft.tokensPerRun), tokensPerDay = limit(draft.tokensPerDay), runsPerHour = limit(draft.runsPerHour);
  // The safety fields are left out rather than sent empty: the host refuses them on notify and forward rules, and null anywhere.
  return {
    name: name.trim(), enabled, event: draft.event, sourceKind: time ? 'any' : draft.sourceKind, sourceId: time || draft.sourceKind === 'any' ? undefined : draft.sourceId,
    glob: draft.event === 'ide.saved' ? (draft.glob.trim() || '**') : undefined,
    schedule: draft.event === 'schedule' ? composeSchedule(draft.schedule) : undefined, action,
    targetKind: targeted ? draft.targetKind : undefined, targetId: targeted && draft.targetKind !== 'main' ? draft.targetId : undefined,
    workflow: action === 'workflow' ? draft.workflow : undefined,
    message: draft.message.trim(),
    ...(isAgentAction(action) ? {
      access: draft.access, notify: draft.notify,
      ...(tokensPerRun !== undefined ? { tokensPerRun } : {}), ...(tokensPerDay !== undefined ? { tokensPerDay } : {}), ...(runsPerHour !== undefined ? { runsPerHour } : {}),
    } : {}),
    ...(hasUntil(draft.event) && draft.until ? { until: draft.until } : {}),
  };
}

/** Role/team titles for rule sources and targets. */
export function useRuleNames(agents: AgentsStatePayload | null) {
  const t = useT(); const knownTeams = useContext(TeamsContext);
  const roles = effectiveRoles(agents?.roles ?? []); const teams = effectiveTeams(agents?.teams ?? []);
  const label = (kind: string, id: string) => kind === 'team'
    ? teams.find(team => team.id.toLowerCase() === id.toLowerCase())?.title || knownTeams.find(team => team.id.toLowerCase() === id.toLowerCase())?.title || t('agentHooks.target.team')
    : kind === 'agent' ? roleTitle(roles.find(role => role.name === id), t, t('agentHooks.target.agent')) : t('agentHooks.target.main');
  return { roles, teams, label };
}

/** Trigger, source, schedule, target, workflow and message fields of a rule; the name, action and on/off live in the shared form. */
export function RuleFields({ draft, action, onChange, agents, workflows, locale }: { draft: RuleDraft; action: AgentHookRule['action']; onChange: (patch: Partial<RuleDraft>) => void; agents: AgentsStatePayload | null; workflows: readonly WorkflowInfo[]; locale: string }) {
  const t = useT(); const names = useRuleNames(agents);
  const ideEvent = isIdeEvent(draft.event);
  const timeEvent = isTimeEvent(draft.event);
  const sourceIds = draft.sourceKind === 'agent' ? names.roles.map(role => role.name) : draft.sourceKind === 'team' ? names.teams.map(team => team.id) : [];
  const targetIds = draft.targetKind === 'agent' ? names.roles.map(role => role.name) : draft.targetKind === 'team' ? names.teams.map(team => team.id) : [];
  // Chat forwarding answers an agent, team or IDE event: a schedule or Run now rule cannot forward.
  const events = action === 'forward' ? RULE_EVENTS.filter(value => !isTimeEvent(value)) : RULE_EVENTS;
  const schedule = draft.schedule;
  const setSchedule = (patch: Partial<ScheduleDraft>) => onChange({ schedule: { ...schedule, ...patch } });
  const saved = workflows.filter(row => !row.note);
  const missingWorkflow = draft.workflow && !saved.some(row => workflowRef(row) === draft.workflow) ? draft.workflow : '';
  return <>
    <div className="ui-field-row">
      <Field label={t('agentHooks.eventLabel')}>{id => <select id={id} data-testid="hooks-event" value={draft.event} onChange={event => {
        const next = event.target.value as RuleEvent; onChange({ event: next, sourceId: '', ...(isIdeEvent(next) || isTimeEvent(next) ? { sourceKind: 'any' as const } : {}) });
      }}>{events.map(value => <option key={value} value={value}>{t(`agentHooks.event.${value}`)}</option>)}</select>}</Field>
      {!timeEvent && <Field label={t('agentHooks.sourceLabel')}>{id => <select id={id} data-testid="hooks-source-kind" value={draft.sourceKind} disabled={ideEvent} onChange={event => onChange({ sourceKind: event.target.value as SourceKind, sourceId: '' })}>
        {(['any', 'agent', 'team'] as const).map(kind => <option key={kind} value={kind}>{t(`agentHooks.source.${kind}`)}</option>)}</select>}</Field>}
    </div>
    {draft.event === 'ide.saved' && <Field label={t('agentHooks.globLabel')}>{id => <input id={id} data-testid="hooks-glob" className="ui-mono" value={draft.glob} maxLength={GLOB_LIMIT} spellCheck={false} onChange={event => onChange({ glob: event.target.value })} />}</Field>}
    {!timeEvent && draft.sourceKind !== 'any' && <Field label={t('agentHooks.sourceIdLabel')}>{id => <select id={id} data-testid="hooks-source-id" value={draft.sourceId} onChange={event => onChange({ sourceId: event.target.value })}>
      <option value="">{t('agentHooks.choose')}</option>{sourceIds.map(value => <option key={value} value={value}>{names.label(draft.sourceKind, value)}</option>)}</select>}</Field>}
    {draft.event === 'schedule' && <>
      <div className="ui-field-row">
        <Field label={t('automation.repeat')}>{id => <select id={id} data-testid="hooks-repeat" value={schedule.repeat} onChange={event => {
          const repeat = event.target.value as ScheduleRepeat;
          // Advanced cron starts from what the preset meant, so it can be adjusted rather than typed from nothing.
          setSchedule({ repeat, ...(repeat === 'cron' && !schedule.cron.trim() && schedule.repeat !== 'once' ? { cron: composeSchedule(schedule) } : {}) });
        }}>{SCHEDULE_REPEATS.map(value => <option key={value} value={value}>{t(`automation.repeat.${value}`)}</option>)}</select>}</Field>
        {schedule.repeat === 'hourly' && <Field label={t('automation.minute')}>{id => <input id={id} data-testid="hooks-minute" type="number" min={0} max={59} step={1} value={schedule.minute} onChange={event => setSchedule({ minute: event.target.value })} />}</Field>}
        {schedule.repeat === 'weekly' && <Field label={t('automation.weekday')}>{id => <select id={id} data-testid="hooks-weekday" value={schedule.weekday} onChange={event => setSchedule({ weekday: event.target.value })}>
          {[1, 2, 3, 4, 5, 6, 0].map(day => <option key={day} value={String(day)}>{weekdayName(day, locale, 'long')}</option>)}</select>}</Field>}
        {schedule.repeat === 'once' && <Field label={t('automation.date')}>{id => <input id={id} data-testid="hooks-date" type="date" value={schedule.date} onChange={event => setSchedule({ date: event.target.value })} />}</Field>}
        {['daily', 'weekdays', 'weekly', 'once'].includes(schedule.repeat) && <Field label={t('automation.time')}>{id => <input id={id} data-testid="hooks-time" type="time" value={schedule.time} onChange={event => setSchedule({ time: event.target.value })} />}</Field>}
      </div>
      {schedule.repeat === 'cron' && <Field label={t('automation.cron')}>{id => <>
        <input id={id} data-testid="hooks-cron" className="ui-mono" value={schedule.cron} placeholder="0 9 * * 1-5" spellCheck={false} aria-describedby={`${id}-hint`} onChange={event => setSchedule({ cron: event.target.value })} />
        <span id={`${id}-hint`} className="automation-hint">{t('automation.cronHint')}</span>
      </>}</Field>}
      <p className="automation-hint" data-testid="hooks-schedule-note">{t('automation.scheduleNote')}</p>
    </>}
    {(action === 'forward' || action === 'prompt') && <div className="ui-field-row">
      <Field label={t(action === 'prompt' ? 'automation.promptTarget' : 'agentHooks.targetLabel')}>{id => <select id={id} data-testid="hooks-target-kind" value={draft.targetKind} onChange={event => onChange({ targetKind: event.target.value as TargetKind, targetId: '' })}>
        {(['main', 'agent', 'team'] as const).map(kind => <option key={kind} value={kind}>{t(`agentHooks.target.${kind}`)}</option>)}</select>}</Field>
      {draft.targetKind !== 'main' && <Field label={t('agentHooks.targetIdLabel')}>{id => <select id={id} data-testid="hooks-target-id" value={draft.targetId} onChange={event => onChange({ targetId: event.target.value })}>
        <option value="">{t('agentHooks.choose')}</option>{targetIds.map(value => <option key={value} value={value}>{names.label(draft.targetKind, value)}</option>)}</select>}</Field>}
    </div>}
    {action === 'workflow' && <Field label={t('automation.workflow')}>{id => <select id={id} data-testid="hooks-workflow" value={draft.workflow} onChange={event => onChange({ workflow: event.target.value })}>
      <option value="">{t('agentHooks.choose')}</option>
      {saved.map(row => <option key={workflowRef(row)} value={workflowRef(row)}>{row.name} · {t(row.scope === 'project' ? 'ui.scope.project' : 'ui.scope.user')}</option>)}
      {missingWorkflow && <option value={missingWorkflow}>{missingWorkflow.slice(missingWorkflow.indexOf(':') + 1)}</option>}
    </select>}</Field>}
    {action !== 'notify' && <Field label={t(action === 'prompt' ? 'automation.promptLabel' : action === 'workflow' ? 'automation.extraLabel' : 'agentHooks.messageLabel')}>{id =>
      <textarea id={id} data-testid="hooks-message" value={draft.message} rows={4} maxLength={MESSAGE_LIMIT} onChange={event => onChange({ message: event.target.value })} />}</Field>}
    {hasUntil(draft.event) && <Field label={t('automation.until')}>{id => <>
      <input id={id} data-testid="hooks-until" type="date" value={draft.until} aria-describedby={`${id}-hint`} onChange={event => onChange({ until: event.target.value })} />
      <span id={`${id}-hint`} className="automation-hint">{t('automation.untilHint')}</span>
    </>}</Field>}
    {isAgentAction(action) && <RuleSafetyFields draft={draft} onChange={onChange} />}
  </>;
}

/** 실행 안전: access, limits and notify of a prompt or workflow rule. */
function RuleSafetyFields({ draft, onChange }: { draft: RuleDraft; onChange: (patch: Partial<RuleDraft>) => void }) {
  const t = useT();
  const limit = (key: 'tokensPerRun' | 'tokensPerDay' | 'runsPerHour', range: readonly [number, number]) => <Field label={t(`automation.${key}`)}>{id =>
    <input id={id} data-testid={`hooks-${key}`} type="number" inputMode="numeric" min={range[0]} max={range[1]} step={1} value={draft[key]} placeholder={t('automation.noLimit')}
      aria-invalid={!limitValid(draft[key], range) || undefined} onChange={event => onChange({ [key]: event.target.value })} />}</Field>;
  return <section className="automation-safety" data-testid="hooks-safety" aria-label={t('automation.safety')}>
    <strong className="automation-section-title">{t('automation.safety')}</strong>
    <Field label={t('automation.access')}>{() => <>
      <Segmented<AutomationAccess> label={t('automation.access')} testId="hooks-access" value={draft.access} onChange={access => onChange({ access })}
        options={AUTOMATION_ACCESS.map(access => ({ id: access, label: t(`automation.access.${access}`), testId: `hooks-access-${access}` }))} />
      <span className="automation-hint" data-testid="hooks-access-hint">{t(`automation.accessHint.${draft.access}`)}</span>
    </>}</Field>
    <div className="ui-field-row">
      {limit('tokensPerRun', TOKEN_LIMIT)}{limit('tokensPerDay', TOKEN_LIMIT)}{limit('runsPerHour', RUN_LIMIT)}
    </div>
    <Field label={t('automation.notify')}>{() => <Segmented<RuleNotify> label={t('automation.notify')} testId="hooks-notify" value={draft.notify} onChange={notify => onChange({ notify })}
      options={RULE_NOTIFY.map(notify => ({ id: notify, label: t(`automation.notify.${notify}`), testId: `hooks-notify-${notify}` }))} />}</Field>
  </section>;
}
