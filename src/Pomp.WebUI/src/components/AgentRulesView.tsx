import { useEffect, useMemo, useState } from 'react';
import type { AgentHookRule, AgentsStatePayload, AutomationRun } from '../protocol';
import type { HookInfo } from '../toolsProtocol';
import { useT } from '../i18n';
import { hookDefinitionDomains, useToolsState } from '../toolsState';
import { stateLabel } from '../stateLabels';
import { emptyRuleDraft, isTimeEvent, ruleDraftOf, ruleEnded, ruleInput, RuleFields, RULE_EVENTS, RULE_NAME_LIMIT, scheduleSummary, useAgentHookRules, useRuleNames, useSavedWorkflows, validateRule, type RuleDraft, type RuleEvent } from './AgentHooksPanel';
import { useProjectHooks } from './ProjectHooks';
import { emptyHookDraft, hookDraftOf, HookFields, saveHook, type HookDraftFields } from './tools/HookDefinitions';
import { Icon, type IconName } from './Icon';
import { revealControls } from './RevealControls';
import { SectionRefresh, ViewSection } from './ViewSection';
import { Actions, Badge, Cell, DataTable, Field, Form, FormActions, IconButton, Pager, Row, SearchBox, Segmented, Switch, Toolbar, byName, matches, refocus, usePaged, type BadgeTone } from './ui';
import './tools/tools.css';
import '../styles/automation.css';

export interface AgentRulesViewProps {
  locale: string; workspaceKey?: string; sessionId?: string; agents: AgentsStatePayload | null; connected: boolean;
  /** A reply is running / a new conversation is starting: the hook files refuse writes, as in the Tools tab. */
  busy: boolean; newSessionPending: boolean;
  /** The Work tab is not the shown tab / this Automation view is the selected view of the Work tab. */
  inert: boolean; selected: boolean;
  /** The project policy is missing or invalid, so scripts do not run: opens Tools › Permissions. */
  onShowPermissions: () => void; onCount?: (count: number | undefined) => void;
  /** Opens a run's conversation (a background tab a schedule, Run now or an event rule started). */
  onOpenConversation: (sessionId: string) => void;
}

/** What an automation item does: notify, chat, new conversation and workflow are rules (agentHooks), a script is a hook file (.pomp/hooks). */
type RuleKind = AgentHookRule['action'];
type Kind = RuleKind | 'script';
const RULE_KINDS: readonly RuleKind[] = ['notify', 'forward', 'prompt', 'workflow'];
type Item = { type: 'rule'; key: string; name: string; rule: AgentHookRule } | { type: 'hook'; key: string; name: string; hook: HookInfo };
interface Editing { kind: Kind; name: string; enabled: boolean; rule: RuleDraft; hook: HookDraftFields; originalRule?: AgentHookRule; originalHook?: HookInfo }

const ruleSignalIcon = (event: RuleEvent): IconName => event.startsWith('team.') ? 'users' : event.startsWith('agent.') ? 'bot' : event === 'feedback.waiting' ? 'message' : event === 'ide.saved' ? 'file' : 'zap';
const runTones: Record<AutomationRun['status'], BadgeTone> = {
  done: 'ok', notified: 'ok', failed: 'error', starting: 'info', delivered: 'info', working: 'info', waiting: 'warn', approval: 'warn', review: 'warn', skipped: 'neutral', stopped: 'warn',
};
/** Runs still going: clearing the history keeps them, their rows still follow them. */
const ACTIVE_RUN = new Set<string>(['starting', 'delivered', 'waiting', 'working', 'approval']);
const outcomeTone = (value: string): BadgeTone => {
  const code = value.toLowerCase().split(':')[0].trim();
  if (['notified', 'forwarded', 'completed', 'done', 'succeeded', 'exited'].includes(code)) return 'ok';
  if (['failed', 'error', 'timedout', 'denied', 'refused'].includes(code)) return 'error';
  if (['running', 'inprogress', 'in_progress', 'queued', 'pending'].includes(code)) return 'info';
  if (['skipped', 'suppressed', 'blocked', 'cancelled'].includes(code)) return 'warn';
  return 'neutral';
};
/** Today's runs show the time only; older ones the date too (24-hour clock keeps the column narrow). */
const when = (value: string, locale: string) => {
  const date = new Date(value); if (Number.isNaN(date.getTime())) return '';
  const today = date.toDateString() === new Date().toDateString();
  return date.toLocaleString(locale, { ...(today ? {} : { month: 'numeric', day: 'numeric' }), hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
};

/** Work › Automation: one list of everything that runs on a schedule, on demand or on an event — rules (notify, chat, new conversation,
 * workflow) and PowerShell hooks (script) — and one run history. */
export function AgentRulesView({ locale, workspaceKey, sessionId, agents, connected, busy, newSessionPending, inert, selected, onShowPermissions, onCount, onOpenConversation }: AgentRulesViewProps) {
  const t = useT();
  const shown = !inert && selected;
  const [editing, setEditing] = useState<Editing | null>(null);
  const [validation, setValidation] = useState('');
  const [deleting, setDeleting] = useState<Item | null>(null);
  const [clearing, setClearing] = useState(false);
  const [query, setQuery] = useState('');
  // The hooks domain is this instance's alone: the Tools tab's controller ignores `hooks` messages, so nothing is tracked or refreshed twice.
  // The lists are read whenever the Work tab shows (not only this view), so the Automation chip's count is right on every view.
  const controller = useToolsState({ locale, workspaceKey: workspaceKey ?? '', sessionId, connected, busy, active: !inert, disabled: inert || newSessionPending, view: 'hooks', domains: hookDefinitionDomains });
  const rules = useAgentHookRules({ workspaceKey, sessionId, connected, inert, onSaved: () => { setEditing(null); setValidation(''); } });
  const runtime = useProjectHooks({ sessionId, workspaceKey: workspaceKey ?? '', disabled: !connected || newSessionPending, inert: !shown });
  const names = useRuleNames(agents);
  const workflows = useSavedWorkflows({ workspaceKey, sessionId, connected, active: shown });
  const hooks = controller.hooks.hooks;
  useEffect(() => { onCount?.(rules.loaded ? rules.rules.length + hooks.length : undefined); }, [rules.loaded, rules.rules.length, hooks.length, onCount]);
  useEffect(() => { setEditing(null); setDeleting(null); setClearing(false); setValidation(''); setQuery(''); }, [workspaceKey, sessionId]);

  const hooksPending = controller.pending('hooks');
  const rulesLocked = !connected || !shown || rules.pending || !sessionId;
  const hooksLocked = !connected || !shown || newSessionPending || busy || hooksPending;
  const items = useMemo<Item[]>(() => [
    ...rules.rules.map(rule => ({ type: 'rule' as const, key: `rule:${rule.id}`, name: rule.name, rule })),
    ...hooks.map(hook => ({ type: 'hook' as const, key: `hook:${hook.id}`, name: hook.name, hook })),
  ], [rules.rules, hooks]);
  const visible = items.filter(item => matches(query, item.name, item.type === 'hook' ? item.hook.description : item.rule.message)).sort((a, b) => byName(a.name, b.name));
  const paged = usePaged(visible, `${workspaceKey}:${sessionId}:${query}`);

  // One switch for this conversation: event rules may send chat messages, open conversations or start workflows, and hook scripts listen to
  // saves and builds. Schedules and Run now do not need it.
  const runtimeOn = runtime.state ? runtime.state.enabled : true;
  const using = rules.autoForward && runtimeOn;
  const setUsing = (next: boolean) => { if (rules.run({ action: 'autoForward', enabled: next })) runtime.command('enable', next); };

  const kindLabel = (kind: Kind) => t(`hooks.kind.${kind}`);
  const kindIcon = (kind: Kind): IconName => kind === 'notify' ? 'bell' : kind === 'forward' ? 'send' : kind === 'prompt' ? 'chat' : kind === 'workflow' ? 'work' : 'terminal';
  const kindTone = (kind: Kind): BadgeTone => kind === 'notify' ? 'warn' : kind === 'forward' ? 'info' : kind === 'prompt' ? 'ok' : 'accent';
  const workflowLabel = (value: string) => {
    const scope = value.slice(0, value.indexOf(':'));
    return `${value.slice(value.indexOf(':') + 1)} · ${t(scope === 'project' ? 'ui.scope.project' : 'ui.scope.user')}`;
  };
  const actionBadge = (item: Item) => {
    const kind: Kind = item.type === 'hook' ? 'script' : item.rule.action;
    const rule = item.type === 'rule' ? item.rule : undefined;
    const title = rule?.action === 'forward' || rule?.action === 'prompt' ? names.label(rule.targetKind ?? 'main', rule.targetId ?? '') : rule?.action === 'workflow' && rule.workflow ? workflowLabel(rule.workflow) : undefined;
    return <Badge tone={kindTone(kind)} icon={kindIcon(kind)} title={title}>{kindLabel(kind)}</Badge>;
  };
  const signalBadge = (item: Item) => {
    if (item.type === 'rule') {
      const rule = item.rule;
      if (rule.event === 'schedule') return <Badge tone="info" icon="history" title={scheduleSummary(rule.schedule, locale, t) || undefined}>{t('agentHooks.event.schedule')}</Badge>;
      if (rule.event === 'manual') return <Badge icon="play">{t('automation.manualBadge')}</Badge>;
      const source = rule.event.startsWith('ide.') ? (rule.event === 'ide.saved' ? rule.glob ?? '**' : '') : rule.sourceKind === 'any' ? '' : names.label(rule.sourceKind, rule.sourceId ?? '');
      return <Badge tone={rule.event.endsWith('.failed') ? 'error' : 'neutral'} icon={ruleSignalIcon(rule.event)} title={source || undefined}>{t(`agentHooks.event.${rule.event}`)}</Badge>;
    }
    const hook = item.hook;
    if (hook.note || hook.unreadable || !hook.event) return <Badge tone="warn" icon="warning" title={hook.note}>{t('hooks.fileError')}</Badge>;
    return <Badge icon={hook.event === 'onBuild' ? 'zap' : 'file'} title={hook.event === 'onFileSave' ? hook.glob : undefined}>{hook.event === 'onBuild' ? t('hooks.eventBuild') : t('hooks.eventSave')}</Badge>;
  };
  /** A schedule rule's next run (the host plans one per enabled schedule rule). */
  const nextRun = (rule: AgentHookRule) => {
    const next = rules.schedules.find(entry => entry.id === rule.id)?.next;
    return next ? t('automation.next', { when: when(next, locale) }) : t('automation.noNext');
  };

  function openNew() { setValidation(''); setDeleting(null); setEditing({ kind: 'notify', name: '', enabled: true, rule: emptyRuleDraft(), hook: emptyHookDraft() }); }
  function openEdit(item: Item) {
    setValidation(''); setDeleting(null);
    if (item.type === 'rule') setEditing({ kind: item.rule.action, name: item.rule.name, enabled: item.rule.enabled, rule: ruleDraftOf(item.rule), hook: emptyHookDraft(), originalRule: item.rule });
    else {
      // A hook file keeps its name (that field is locked), so the focus starts in the first field that can change.
      setEditing({ kind: 'script', name: item.hook.name, enabled: item.hook.enabled, rule: emptyRuleDraft(), hook: hookDraftOf(item.hook), originalHook: item.hook });
      refocus('pshooks-description');
    }
  }
  async function save() {
    if (!editing) return;
    setValidation('');
    if (editing.kind === 'script') {
      if (hooksLocked) return;
      const result = await saveHook(controller, locale, editing.name, editing.enabled, editing.hook, editing.originalHook);
      if (typeof result === 'string') setValidation(result);
      else if (result.ok) setEditing(null);
      return;
    }
    if (rulesLocked) return;
    const problem = validateRule(editing.name, editing.kind, editing.rule, t);
    if (problem) { setValidation(problem); return; }
    // A new rule is saved switched off: the list switch turns it on once Run now showed what it does.
    const rule = ruleInput(editing.name, editing.originalRule ? editing.enabled : false, editing.kind, editing.rule);
    rules.run(editing.originalRule ? { action: 'save', id: editing.originalRule.id, revision: editing.originalRule.revision, rule } : { action: 'save', rule }, 'save');
  }
  function toggle(item: Item) {
    if (item.type === 'rule') {
      const { id, revision, ...rule } = item.rule;
      rules.run({ action: 'save', id, revision, rule: { ...rule, enabled: !rule.enabled } });
    } else if (item.hook.hash) void controller.command('hooks', { action: 'setEnabled', id: item.hook.id, expectedHash: item.hook.hash, enabled: !item.hook.enabled });
  }
  async function remove() {
    if (!deleting) return;
    if (deleting.type === 'rule') { if (rules.run({ action: 'delete', id: deleting.rule.id, revision: deleting.rule.revision })) setDeleting(null); return; }
    const reply = await controller.command('hooks', { action: 'delete', id: deleting.hook.id, expectedHash: deleting.hook.hash });
    if (reply.ok) setDeleting(null);
  }
  // Cancel and Escape close the editor without saving; the focus goes back to the control that opened it.
  const cancelEdit = () => {
    const opener = editing?.originalRule ? `hooks-open-${editing.originalRule.id}` : editing?.originalHook ? `pshooks-edit-${editing.originalHook.id}` : 'hooks-create';
    setEditing(null); setValidation(''); refocus(opener);
  };
  const keepItem = () => { if (deleting) refocus(deleting.type === 'rule' ? `hooks-remove-${deleting.rule.id}` : `pshooks-delete-${deleting.hook.id}`); setDeleting(null); };
  const refresh = () => { rules.run({ action: 'refresh' }); void controller.command('hooks', { action: 'refresh' }); runtime.command('refresh'); };

  // One history: the workspace's automation runs (schedules, catch-ups, Run now, event-started conversations), this conversation's rule
  // firings and the hook scripts' runs, newest first.
  const runs = useMemo(() => [
    ...rules.runs.map(run => ({ key: `a:${run.id}`, at: run.at, name: run.rule, signal: t(`automation.trigger.${run.trigger}`) + (run.scheduledFor ? ` ${when(run.scheduledFor, locale)}` : ''),
      detail: [run.detail, typeof run.tokens === 'number' ? t('automation.tokens', { count: run.tokens.toLocaleString(locale) }) : ''].filter(Boolean).join(' · '),
      outcome: run.status, label: t(`automation.status.${run.status}`), tone: runTones[run.status], error: '', sessionId: run.sessionId })),
    ...rules.log.map((row, index) => ({ key: `r${index}:${row.at}`, at: row.at, name: row.rule, signal: (RULE_EVENTS as string[]).includes(row.event) ? t(`agentHooks.event.${row.event as RuleEvent}`) : t('state.unknown'), detail: row.source.startsWith('team ') ? names.label('team', row.source.slice(5)) : row.source.startsWith('agent ') ? names.label('agent', row.source.slice(6)) : row.source, outcome: row.outcome, label: stateLabel(row.outcome, locale, 'outcome'), tone: outcomeTone(row.outcome), error: '', sessionId: undefined })),
    ...(runtime.state?.history ?? []).map((row, index) => ({ key: `h${index}:${row.createdUtc}`, at: row.createdUtc, name: row.name, signal: stateLabel(row.event, locale), detail: row.path, outcome: row.status, label: stateLabel(row.status, locale), tone: outcomeTone(row.status), error: row.error ?? '', sessionId: undefined })),
  ].sort((a, b) => (Date.parse(b.at) || 0) - (Date.parse(a.at) || 0)), [rules.runs, rules.log, runtime.state?.history, locale, t, names]);
  const pagedRuns = usePaged(runs, `${workspaceKey}:${sessionId}`);
  const clearable = runs.some(run => !run.key.startsWith('a:') || !ACTIVE_RUN.has(run.outcome));
  const closeClear = () => { setClearing(false); refocus('automation-runs-clear'); };
  const clearRuns = () => { if (rules.run({ action: 'clearRuns' })) { runtime.command('clear'); setClearing(false); } };

  const isScript = editing?.kind === 'script';
  const formLocked = isScript ? hooksLocked : rulesLocked;
  // Changing what an existing item does would leave the old one behind: a rule switches only among the rule kinds, a hook file stays a script.
  const kinds: Kind[] = editing?.originalHook ? ['script'] : editing?.originalRule ? [...RULE_KINDS] : [...RULE_KINDS, 'script'];
  const kindLocked = kinds.every(kind => kind === 'script' ? hooksLocked : rulesLocked);
  const policyWarning = hooks.length > 0 && controller.hooks.policy !== 'valid';
  return <div className="automation" data-testid="automation-view">
    <ViewSection sectionKey="agents-automation" title={t('hooks.rulesTitle')} status={items.length} bodyClassName="ui-flush"
      actions={<>
        {using && rules.maxForwards > 0 && rules.forwards >= rules.maxForwards && <Badge tone="warn" testId="hooks-forwards" title={`${rules.forwards}/${rules.maxForwards}`}>{t('hooks.forwardLimit')}</Badge>}
        <Switch label={t('hooks.useInConversation')} title={t('automation.useTitle')} testId="automation-use" checked={using} disabled={rulesLocked || newSessionPending} onChange={setUsing} />
        <button type="button" className="btn small" data-testid="hooks-create" disabled={!connected || !shown || !!editing || !sessionId} onClick={openNew}><Icon name="plus" size={12} />{t('hooks.newRule')}</button>
        <SectionRefresh onClick={refresh} disabled={!connected || !shown || rules.pending} testId="hooks-refresh" />
      </>}>
      {editing ? <Form testId={isScript ? 'pshooks-editor' : 'hooks-editor'} className="automation-form" onKeyDown={event => {
        if (event.key === 'Escape' && !event.defaultPrevented && !event.nativeEvent.isComposing && event.keyCode !== 229) { event.preventDefault(); event.stopPropagation(); cancelEdit(); }
      }}>
        <fieldset disabled={formLocked} className="automation-fieldset">
          <Field label={t('hooks.name')}>{id => <input id={id} data-testid={isScript ? 'pshooks-name' : 'hooks-name'} autoFocus value={editing.name} maxLength={isScript ? 40 : RULE_NAME_LIMIT}
            disabled={!!editing.originalHook} className={isScript ? 'ui-mono' : undefined} spellCheck={!isScript} onChange={event => setEditing({ ...editing, name: event.target.value })} />}</Field>
        </fieldset>
        <Field label={t('hooks.action')}>{() => <Segmented<Kind> label={t('hooks.action')} testId="automation-kind" value={editing.kind} onChange={kind => {
          setValidation('');
          // Chat forwarding answers events only: a schedule or Run now trigger goes back to the first event.
          setEditing({ ...editing, kind, rule: kind === 'forward' && isTimeEvent(editing.rule.event) ? { ...editing.rule, event: 'agent.completed' } : editing.rule });
        }} options={kinds.map(kind => ({ id: kind, label: kindLabel(kind), icon: kindIcon(kind), testId: `automation-kind-${kind}` }))}
          disabled={kindLocked} />}</Field>
        <fieldset disabled={formLocked} className="automation-fieldset">
          {editing.kind === 'script' ? <HookFields draft={editing.hook} locale={locale} onChange={patch => setEditing({ ...editing, hook: { ...editing.hook, ...patch } })} />
            : <RuleFields draft={editing.rule} action={editing.kind} agents={agents} workflows={workflows} locale={locale} onChange={patch => setEditing({ ...editing, rule: { ...editing.rule, ...patch } })} />}
          {isScript || editing.originalRule
            ? <Switch label={t('hooks.enabled')} testId={isScript ? 'pshooks-enabled' : 'hooks-enabled'} checked={editing.enabled} onChange={enabled => setEditing({ ...editing, enabled })} />
            : <p className="automation-hint" data-testid="hooks-new-off">{t('automation.newRuleOff')}</p>}
        </fieldset>
        {validation && <span className="ui-field-error" role="alert" data-testid={isScript ? 'pshooks-validation' : 'hooks-validation'}>{validation}</span>}
        {(isScript ? controller.errors('hooks') : rules.error ? [rules.error] : []).map((error, index) => <span key={index} className="ui-field-error" role="alert">{revealControls(error)}</span>)}
        <FormActions>
          <button type="button" className="btn" data-testid="automation-cancel" onClick={cancelEdit}>{t('ui.cancel')}</button>
          <button type="button" className="btn primary" data-testid={isScript ? 'pshooks-save' : 'hooks-save'} disabled={formLocked} onClick={() => { void save(); }}>{t('ui.save')}</button>
        </FormActions>
      </Form> : <>
        {policyWarning && <div className="automation-policy" data-testid="pshooks-policy-note"><Icon name="warning" size={13} className="ui-warn" /><span className="ui-grow" role="status">{t('hooks.policyNote')}</span>
          <button type="button" className="btn small subtle" data-testid="pshooks-show-permissions" disabled={!connected} onClick={onShowPermissions}><Icon name="shield" size={12} />{t('hooks.goPermissions')}</button></div>}
        <Toolbar><SearchBox value={query} onChange={setQuery} testId="automation-search" /></Toolbar>
        <div className="automation-list-wrap"><DataTable className="automation-list" testId="automation-table" label={t('hooks.rulesTitle')} columns="minmax(0, 1fr) 96px 84px 34px 88px" empty={!visible.length}
          head={[t('hooks.name'), <span className="automation-col">{t('hooks.signal')}</span>, <span className="automation-col">{t('hooks.action')}</span>, t('hooks.col.on'), '']}>
          {paged.slice.map(item => {
            const broken = item.type === 'hook' && (!!item.hook.note || !!item.hook.unreadable);
            const id = item.type === 'rule' ? item.rule.id : item.hook.id;
            const enabled = item.type === 'rule' ? item.rule.enabled : item.hook.enabled;
            const locked = item.type === 'rule' ? rulesLocked : hooksLocked;
            return <Row key={item.key} testId={item.type === 'rule' ? `hooks-rule-${id}` : `pshooks-row-${id}`} selected={deleting?.key === item.key}>
              <Cell title={item.type === 'hook' ? item.hook.description || item.hook.note : undefined}>
                <strong>{revealControls(item.name)}</strong>
                <span className="automation-badges">{signalBadge(item)}{actionBadge(item)}</span>
                {item.type === 'rule' && ruleEnded(item.rule) && <span className="automation-ended"><Badge testId={`hooks-ended-${id}`} title={item.rule.until}>{t('automation.ended')}</Badge></span>}
                {item.type === 'rule' && item.rule.event === 'schedule' && <span className="ui-sub" data-testid={`hooks-next-${id}`}>{nextRun(item.rule)}</span>}
                {broken && item.type === 'hook' && <span role="note" className="ui-sub ui-warn" title={item.hook.note || t('tools.unreadable')}>{revealControls(item.hook.note || t('tools.unreadable'))}</span>}
              </Cell>
              <Cell className="automation-col">{signalBadge(item)}</Cell>
              <Cell className="automation-col">{actionBadge(item)}</Cell>
              <Cell>{!broken && <Switch label={t('hooks.toggle', { name: item.name })} showLabel={false} checked={enabled} disabled={locked || (item.type === 'hook' && !item.hook.hash)}
                testId={item.type === 'rule' ? `hooks-toggle-${id}` : `pshooks-toggle-${id}`} onChange={() => toggle(item)} />}</Cell>
              <Actions>
                {item.type === 'rule' && item.rule.action !== 'forward' && <IconButton icon="play" label={t('automation.runNow')} disabled={rulesLocked || !!editing} testId={`hooks-run-${id}`}
                  onClick={() => { rules.run({ action: 'runNow', id, revision: item.rule.revision }); }} />}
                {!broken && <IconButton icon="edit" label={t('hooks.edit')} disabled={locked || !!editing || (item.type === 'hook' && !item.hook.hash)} testId={item.type === 'rule' ? `hooks-open-${id}` : `pshooks-edit-${id}`} onClick={() => openEdit(item)} />}
                {item.type === 'hook' && <IconButton icon="external" label={t('hooks.open')} disabled={hooksLocked} testId={`pshooks-open-${id}`} onClick={() => { void controller.command('hooks', { action: 'open', id }); }} />}
                <IconButton icon="trash" tone="danger" label={t('ui.delete')} disabled={locked} testId={item.type === 'rule' ? `hooks-remove-${id}` : `pshooks-delete-${id}`} onClick={() => setDeleting(item)} />
              </Actions>
            </Row>;
          })}
        </DataTable></div>
        <Pager paged={paged} testId="automation-pager" />
        {deleting && <div className="ui-card-foot automation-confirm" role="group" data-testid={deleting.type === 'rule' ? 'hooks-delete-confirm' : 'pshooks-delete-confirm'} onKeyDown={event => { if (event.key === 'Escape') { event.stopPropagation(); keepItem(); } }}>
          <span className="ui-grow">{deleting.type === 'rule' ? t('agentHooks.deleteBody', { title: deleting.name }) : t('hooks.deleteQuestion', { name: deleting.name })}</span>
          <button type="button" className="btn small" autoFocus onClick={keepItem}>{t('ui.cancel')}</button>
          <button type="button" className="btn small danger" data-testid={deleting.type === 'rule' ? 'hooks-delete-yes' : 'pshooks-delete-yes'} disabled={deleting.type === 'rule' ? rulesLocked : hooksLocked} onClick={() => { void remove(); }}>{t('ui.delete')}</button>
        </div>}
        {rules.error && <p className="ui-note" role="alert" data-testid="hooks-error">{revealControls(rules.error)}</p>}
        {controller.errors('hooks').map((error, index) => <p className="ui-note" role="alert" key={index}>{revealControls(error)}</p>)}
        {controller.hooks.diagnostics.map((message, index) => <p className="ui-note ui-muted" key={'d' + index}>{revealControls(message)}</p>)}
      </>}
    </ViewSection>
    <ViewSection sectionKey="agents-automation-runs" title={t('hooks.runsTitle')} status={runs.length} bodyClassName="ui-flush" active={runtime.state?.running}
      actions={<>
        {runtime.state?.running && <button type="button" className="btn small" data-testid="project-hooks-cancel" disabled={!connected || !shown} onClick={() => runtime.command('cancel')}><Icon name="stop" size={11} />{t('hooks.stop')}</button>}
        <button type="button" className="btn small subtle" data-testid="automation-runs-clear" disabled={!connected || !shown || rules.pending || !clearable || clearing} onClick={() => setClearing(true)}><Icon name="trash" size={11} />{t('automation.clearRuns')}</button>
      </>}>
      {runtime.state?.message && <p className="ui-note ui-muted" role="status">{revealControls(runtime.state.message)}</p>}
      {runtime.transportError && <p className="ui-note" role="alert">{t('error.hostUnavailable')}</p>}
      <div className="automation-list-wrap"><DataTable className="automation-log" testId="hooks-log" label={t('hooks.runsTitle')} columns="96px minmax(0, 1fr) 84px 30px" empty={!runs.length}
        head={[<span className="automation-col">{t('ui.col.time')}</span>, t('hooks.col.rule'), t('hooks.col.result'), '']}>
        {pagedRuns.slice.map((run, index) => <Row key={run.key} testId={`hooks-firing-${index}`}>
          <Cell className="ui-muted automation-col">{when(run.at, locale)}</Cell>
          <Cell title={run.error || run.detail}>{revealControls(run.name)}<span className="ui-sub"><span className="automation-when">{when(run.at, locale)} · </span>{run.signal}{run.detail ? <> · {revealControls(run.detail)}</> : null}</span></Cell>
          <Cell><Badge tone={run.tone} title={run.error || run.outcome}>{revealControls(run.label)}</Badge></Cell>
          <Actions>{run.sessionId && <IconButton icon="external" label={t('automation.open')} disabled={!connected} testId={`automation-run-open-${index}`} onClick={() => onOpenConversation(run.sessionId!)} />}</Actions>
        </Row>)}
      </DataTable></div>
      <Pager paged={pagedRuns} testId="hooks-log-pager" />
      {clearing && <div className="ui-card-foot automation-confirm" role="group" data-testid="automation-runs-clear-confirm" onKeyDown={event => { if (event.key === 'Escape') { event.stopPropagation(); closeClear(); } }}>
        <span className="ui-grow">{t('automation.clearRunsQuestion')}</span>
        <button type="button" className="btn small" autoFocus onClick={closeClear}>{t('ui.cancel')}</button>
        <button type="button" className="btn small danger" data-testid="automation-runs-clear-yes" disabled={!connected || rules.pending} onClick={clearRuns}>{t('automation.clearRunsConfirm')}</button>
      </div>}
    </ViewSection>
  </div>;
}
