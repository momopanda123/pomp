import { useEffect, useId, useRef, useState } from 'react';
import { useT } from '../../i18n';
import type { SavedWorkflow } from '../../protocol';
import type { useAgentHookRules } from '../AgentHooksPanel';
import { Icon } from '../Icon';
import { revealControls } from '../RevealControls';
import { SectionRefresh, ViewSection } from '../ViewSection';
import { Actions, Cell, DataTable, Field, Form, FormActions, IconButton, Pager, Row, SearchBox, Toolbar, byName, matches, refocus, usePaged } from '../ui';

type Rules = ReturnType<typeof useAgentHookRules>;
const MAX_TASKS = 50;
const MAX_WORKFLOWS = 50;
const MAX_NAME = 80;
const invalidText = /[\u0000-\u001f\u007f-\u009f]/;
// eslint-disable-next-line no-control-regex
const invalidRuns = /[\u0000-\u001f\u007f-\u009f]+/g;

/** A conversation workflow saved from the Work tab (작업 저장): its conversation's title and its tasks in plan order. */
export interface WorkflowDraft { key: string; name: string; tasks: string[] }
/** What a new workflow's editor starts with; `trimmed` when the plan had more tasks than a workflow holds. */
interface Initial { name: string; tasks: string[]; trimmed: boolean }

function WorkflowEditor({ original, initial, rules, disabled, close }: {
  original?: SavedWorkflow; initial?: Initial; rules: Rules; disabled: boolean; close: (saved: boolean) => void;
}) {
  const t = useT();
  const prefix = useId();
  const [name, setName] = useState(original?.name ?? initial?.name ?? '');
  const [tasks, setTasks] = useState(original?.tasks ?? initial?.tasks ?? ['']);
  const [error, setError] = useState('');
  const update = (next: string[], focus?: number) => {
    setTasks(next); setError('');
    if (focus !== undefined) refocus(`workflow-task-${focus}`);
  };
  const move = (from: number, to: number) => {
    if (to < 0 || to >= tasks.length) return;
    const next = tasks.slice();
    next.splice(to, 0, next.splice(from, 1)[0]!);
    update(next, to);
  };
  const add = (index: number) => {
    if (tasks.length >= MAX_TASKS) return;
    const next = tasks.slice(); next.splice(index, 0, ''); update(next, index);
  };
  function save() {
    const workflow = { name: name.trim(), tasks: tasks.map(text => text.trim()) };
    if (!workflow.name || invalidText.test(workflow.name)) return setError(t('workflow.invalidName'));
    if (rules.workflows.some(w => w.id !== original?.id && w.name.toLowerCase() === workflow.name.toLowerCase())) return setError(t('workflow.duplicate'));
    const invalid = workflow.tasks.findIndex(task => !task || task.length > 600 || invalidText.test(task));
    if (invalid >= 0) { refocus(`workflow-task-${invalid}`); return setError(t('workflow.invalidStep')); }
    if (workflow.tasks.reduce((total, task) => total + task.length, 0) > 12000) return setError(t('workflow.tooLong'));
    rules.run({ action: 'saveWorkflow', workflow, ...(original && { id: original.id, revision: original.revision }) }, () => close(true));
  }
  return <Form testId="workflow-editor" onKeyDown={event => {
    if (event.key !== 'Escape' || event.nativeEvent.isComposing || event.keyCode === 229 || rules.pending) return;
    event.preventDefault(); event.stopPropagation(); close(false);
  }}>
    <fieldset disabled={disabled} className="automation-fieldset">
      <Field label={t('workflow.name')}>{id => <input id={id} data-testid="workflow-name" value={name} autoFocus maxLength={80}
        onChange={event => { setName(event.target.value); setError(''); }} />}</Field>
      <div className="workflow-steps" role="group" aria-label={t('work.plan.task')}>
        {tasks.map((text, index) => <div className="workflow-step" key={index}>
          <label htmlFor={`${prefix}-${index}`}>{index + 1}.</label>
          <textarea className="ui-input" id={`${prefix}-${index}`} data-testid={`workflow-task-${index}`} rows={1} aria-label={t('workflow.step', { number: index + 1 })}
            value={text} onChange={event => update(tasks.with(index, event.target.value))} onKeyDown={event => {
              if (event.nativeEvent.isComposing || event.keyCode === 229) return;
              if (event.key === 'Enter') { event.preventDefault(); if (!event.repeat) add(index + 1); }
              else if (event.altKey && ['ArrowUp', 'ArrowDown'].includes(event.key)) {
                event.preventDefault(); move(index, index + (event.key === 'ArrowUp' ? -1 : 1));
              }
            }} />
          <span className="ui-actions">
            <IconButton icon="arrowUp" label={t('agents.moveUp')} testId={`workflow-up-${index}`} disabled={!index} onClick={() => move(index, index - 1)} />
            <IconButton icon="arrowDown" label={t('agents.moveDown')} testId={`workflow-down-${index}`} disabled={index === tasks.length - 1} onClick={() => move(index, index + 1)} />
            <IconButton icon="trash" label={t('work.plan.delete')} tone="danger" testId={`workflow-remove-task-${index}`} disabled={tasks.length === 1}
              onClick={() => update(tasks.filter((_, i) => i !== index), Math.min(index, tasks.length - 2))} />
          </span>
        </div>)}
        <button type="button" className="btn small" data-testid="workflow-add-task" disabled={tasks.length >= MAX_TASKS} onClick={() => add(tasks.length)}>
          <Icon name="plus" size={12} />{t('work.plan.add')}
        </button>
      </div>
    </fieldset>
    {initial?.trimmed && <p className="ui-note" role="status" data-testid="workflow-trimmed">{t('workflow.trimmed')}</p>}
    {error && <div className="ui-field-error" role="alert">{error}</div>}
    <FormActions>
      <button type="button" className="btn" disabled={rules.pending} onClick={() => close(false)}>{t('ui.cancel')}</button>
      <button type="button" className="btn primary" data-testid="workflow-save" disabled={disabled} onClick={save}>{t('ui.save')}</button>
    </FormActions>
  </Form>;
}

export function SavedWorkflows({ rules, disabled, onOpenConversation, draft, onDraftTaken }: {
  rules: Rules; disabled: boolean; onOpenConversation: (sessionId: string) => void;
  draft?: WorkflowDraft; onDraftTaken?: () => void;
}) {
  const t = useT();
  const [editing, setEditing] = useState<SavedWorkflow | 'new'>();
  const [initial, setInitial] = useState<Initial>();
  const [draftError, setDraftError] = useState('');
  const [deleting, setDeleting] = useState<SavedWorkflow>();
  const [query, setQuery] = useState('');
  const visible = rules.workflows.filter(w => !query || matches(query, w.name, ...w.tasks)).sort((a, b) => byName(a.name, b.name));
  const page = usePaged(visible, query);
  const locked = disabled || rules.pending || !rules.loaded;
  const close = (saved: boolean) => {
    if (saved) { setQuery(''); page.setPage(0); }
    refocus(editing && editing !== 'new' ? `workflow-edit-${editing.id}` : 'workflow-create');
    setEditing(undefined); setInitial(undefined);
  };
  // A conversation workflow to save: a new workflow's editor opens with it, named after the conversation (made unique).
  // An editor already open keeps its unsaved changes.
  const taken = useRef<string | undefined>(undefined);
  useEffect(() => {
    if (!draft || taken.current === draft.key) return;
    taken.current = draft.key; onDraftTaken?.();
    if (editing) { setDraftError(t('workflow.editingOpen')); return; }
    if (rules.workflows.length >= MAX_WORKFLOWS) { setDraftError(t('workflow.full')); return; }
    const base = draft.name.replace(invalidRuns, ' ').trim().slice(0, MAX_NAME).trim() || t('work.plan.title');
    const names = new Set(rules.workflows.map(w => w.name.toLowerCase()));
    let name = base;
    for (let n = 2; names.has(name.toLowerCase()); n++) { const suffix = ` (${n})`; name = base.slice(0, MAX_NAME - suffix.length).trimEnd() + suffix; }
    setDraftError(''); setDeleting(undefined); setQuery('');
    setInitial({ name, tasks: draft.tasks.slice(0, MAX_TASKS), trimmed: draft.tasks.length > MAX_TASKS });
    setEditing('new');
  }, [draft, editing, onDraftTaken, rules.workflows, t]);
  const cancelDelete = () => { if (deleting) refocus(`workflow-delete-${deleting.id}`); setDeleting(undefined); };
  // An open editor keeps the card open: a saved conversation workflow lands in it even when the card was collapsed.
  return <ViewSection sectionKey="saved-workflows" className="ui-page-section" headingLevel="h2" title={t('workflow.title')} status={rules.workflows.length} bodyClassName="ui-flush"
    expanded={editing ? true : undefined}
    actions={<>
      <button type="button" className="btn small" data-testid="workflow-create" disabled={locked || !!editing || !!deleting || rules.workflows.length >= MAX_WORKFLOWS}
        onClick={() => { setDraftError(''); setEditing('new'); }}><Icon name="plus" size={12} />{t('workflow.new')}</button>
      <SectionRefresh testId="workflow-refresh" disabled={disabled || rules.pending} onClick={() => rules.run({ action: 'refresh' })} />
    </>}>
    {draftError && <p className="ui-note" role="alert" data-testid="workflow-draft-error">{draftError}</p>}
    {editing ? <WorkflowEditor original={editing === 'new' ? undefined : editing} initial={editing === 'new' ? initial : undefined} rules={rules} disabled={locked} close={close} /> : <>
      {(query || page.pages > 1) && <Toolbar><SearchBox testId="workflow-search" value={query} onChange={setQuery} disabled={!!deleting} /></Toolbar>}
      <DataTable columns="minmax(0, 1fr) auto" label={t('workflow.title')} empty={!page.total} emptyRows={1} testId="workflow-table">
        {page.slice.map(w => {
          const linked = rules.rules.filter(rule => rule.workflowId === w.id).map(rule => rule.name);
          const run = rules.runs.find(item => item.ruleId === `workflow:${w.id}`);
          const inUse = linked.length ? t('workflow.inUse', { rules: linked.join(', ') }) : '';
          const blocked = locked || !!deleting;
          const running = run && ['starting', 'delivered', 'waiting', 'working', 'approval'].includes(run.status);
          return <Row key={w.id} selected={deleting?.id === w.id} testId={`workflow-row-${w.id}`}>
            <Cell title={w.name}>
              <strong className="workflow-name">{revealControls(w.name)}</strong>
              <span className="ui-sub">{t('section.jobs', { count: w.tasks.length })}{run && ` · ${t(`automation.status.${run.status}`)}`}</span>
              {inUse && <span className="ui-sub" title={inUse}>{revealControls(inUse)}</span>}
              {run?.status === 'failed' && run.detail && <span role="alert" className="ui-field-error">{revealControls(run.detail)}</span>}
            </Cell>
            <Actions>
              {run?.sessionId && <IconButton icon="external" label={t('automation.open')} disabled={blocked} onClick={() => onOpenConversation(run.sessionId!)} />}
              <IconButton icon="play" label={t('workflow.run')} testId={`workflow-run-${w.id}`} disabled={blocked || running}
                onClick={() => rules.run({ action: 'runWorkflow', id: w.id, revision: w.revision })} />
              <IconButton icon="edit" label={t('ui.edit')} testId={`workflow-edit-${w.id}`} disabled={blocked} onClick={() => setEditing(w)} />
              <IconButton icon="trash" label={inUse || t('ui.delete')} tone="danger" testId={`workflow-delete-${w.id}`} disabled={blocked || !!inUse} onClick={() => setDeleting(w)} />
            </Actions>
          </Row>;
        })}
      </DataTable>
      <Pager paged={page} testId="workflow-pager" />
      {deleting && <div className="ui-card-foot automation-confirm" role="group" onKeyDown={event => {
        if (event.key === 'Escape' && !rules.pending) { event.stopPropagation(); cancelDelete(); }
      }}>
        <span className="ui-grow">{t('workflow.delete', { name: deleting.name })}</span>
        <button type="button" className="btn small" autoFocus disabled={rules.pending} onClick={cancelDelete}>{t('ui.cancel')}</button>
        <button type="button" className="btn small danger" data-testid="workflow-delete-confirm" disabled={locked}
          onClick={() => rules.run({ action: 'deleteWorkflow', id: deleting.id, revision: deleting.revision }, () => { setDeleting(undefined); refocus('workflow-create'); })}>{t('ui.delete')}</button>
      </div>}
    </>}
    {rules.workflowError && <p className="ui-note" role="alert" data-testid="workflow-error">{revealControls(rules.workflowError)}</p>}
  </ViewSection>;
}
