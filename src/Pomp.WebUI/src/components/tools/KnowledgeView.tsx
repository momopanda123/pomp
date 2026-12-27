import { roleTitle as bundledRoleTitle } from '../../bundledDescriptions';
import { useLocale, useT, type Translate } from '../../i18n';
import { useEffect, useId, useRef, useState, type CSSProperties, type DragEvent, type KeyboardEvent, type ReactNode } from 'react';
import { KNOWLEDGE_BYTES, KNOWLEDGE_SWATCHES, RULE_NAME, anchorLabel, defaultKnowledgeColor, fileBaseName, isKnowledgeColor, sameRoot, slugifyRuleName, usableKnowledge } from '../../knowledge';
import { useKnowledge } from '../../knowledgeState';
import { newId } from '../../format';
import type { KnowledgeAutoRetention, KnowledgeDraft, KnowledgeItem, KnowledgeLocation, KnowledgeMode, KnowledgeProposal, KnowledgeScope } from '../../protocol';
import { RULE_BYTES, composeRule } from '../../resourceBytes';
import { useRoster } from '../../teamsCache';
import type { MoveTarget, ResourceForm, ResourceScope, RuleMode, ToolsReply } from '../../toolsProtocol';
import { useRefreshOnShow } from '../../useRefreshOnShow';
import { Icon } from '../Icon';
import { KnowledgeDot } from '../KnowledgeChecklist';
import { plainControls, revealControls } from '../RevealControls';
import { SectionRefresh, ViewSection } from '../ViewSection';
import { Actions, Badge, Cell, DataTable, Field, FormActions, IconButton, Pager, Row, Segmented, Toolbar, matches, usePaged } from '../ui';
import { ApplyMode, bytesOver, ChoiceField, ConfirmDelete, InPageDialog, ScopeChoice } from './InPageDialog';
import { useKnowledgeUpdate } from './KnowledgeUpdateDialog';
import './knowledge.css';

/** How many knowledge the add form offers for the name typed so far. */
const NAME_MATCHES = 8;
/** The longest text the chat input takes from a knowledge. */
const INSERT_LIMIT = 24000;
// eslint-disable-next-line no-control-regex
const control = /[\x00-\x1f\x7f]/;
const COLUMNS = 'minmax(0, 1fr) max-content auto';
const DRAG_TYPE = 'application/x-pomp-knowledge-order';
interface DropTarget { id: string; after: boolean; page?: number }

/**
 * The new-knowledge and edit form. `color` stays unset until the person picks one: the default follows the list as it loads. `adding`: lines from the
 * code editor, which go to the knowledge the person picks by name (a new one when no knowledge has that name).
 */
interface Editor {
  item?: KnowledgeItem; name: string; color?: string; scope: KnowledgeScope; mode: KnowledgeMode;
  autoRetention: KnowledgeAutoRetention; text: string; anchor?: KnowledgeLocation; adding?: boolean; draftSeq?: number;
  /** A name match selected for appending, distinct from editing a knowledge's own fields. */
  target?: { item: KnowledgeItem; explicit: boolean };
}
const editTarget = ({ id, revision, rowHash }: KnowledgeItem) => ({ id, revision, expectedHash: rowHash });
/** Knowledge -> Rule conversion dialog state. */
interface RuleTransfer extends ResourceForm {
  item: KnowledgeItem;
  name: string;
  scope: ResourceScope;
  mode: RuleMode;
  transfer: 'copy' | 'move';
  created?: MoveTarget;
}

const nameOk = (name: string) => name.length >= 1 && name.length <= 40 && !control.test(name);

export interface KnowledgeViewProps {
  locale: string;
  /** The workspace of the page; a draft for another workspace is ignored. */
  workspaceKey: string;
  /** This view is the one shown: the list is refreshed once per show (once the host can be used). */
  active: boolean;
  /** The host cannot be used now (tab not shown, disconnected, or a new conversation starting). */
  disabled: boolean;
  /** The editor's "Add to Knowledge ▸ New": opens the new-knowledge form with the selected lines (each request once). */
  draft?: { payload: KnowledgeDraft; seq: number } | null;
  /**
   * The `seq` of the last draft that is done with (its form was saved, cancelled or replaced, or it was for another workspace). The Tools tab
   * owns it: this view is rebuilt for every conversation, and a draft that is done must not open its form again.
   */
  draftDone?: { current: number };
  /** Puts the text into the chat input and opens Chat. */
  onInsertText?: (text: string) => void;
  /** Creates a rule file from a knowledge item (Tools › Rules interop). */
  onCreateRule?: (rule: ResourceForm & { scope: ResourceScope; name: string; mode: RuleMode; moveRoot?: string }) => Promise<ToolsReply>;
  /** Switches the Tools sub-tab to Rules after a conversion succeeds. */
  onSwitchToRules?: () => void;
}

/** Markdown is edited as plain text; an agent proposal is listed under its knowledge, outside the text, until accepted. */
export function KnowledgeView({ workspaceKey, active, disabled, draft, draftDone, onInsertText, onCreateRule, onSwitchToRules }: KnowledgeViewProps) {
  const t = useT();
  const locale = useLocale();
  const knowledge = useKnowledge();
  const updates = useKnowledgeUpdate();
  const roster = useRoster();
  const [queryInput, setQueryInput] = useState('');
  const [query, setQuery] = useState('');
  const searchInput = useRef<HTMLInputElement>(null);
  const [editor, setEditor] = useState<Editor>(); const [deleting, setDeleting] = useState<KnowledgeItem>();
  const [toRule, setToRule] = useState<RuleTransfer>();
  const [validation, setValidation] = useState(''); const [formError, setFormError] = useState(''); const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState('');
  const items = knowledge.items;
  const usage = knowledge.autoContext;
  const locked = disabled || knowledge.pending;
  const migration = knowledge.migration;
  const blocked = migration?.blocked;
  const planId = migration?.planId;
  const canUpdateScope = (scope: KnowledgeScope) => !!planId && !!migration?.[scope];
  // A pending update is a selectable destination in a new draft, not permission to write there.
  const firstScope = !blocked?.includes('project') ? 'project' : !blocked.includes('user') ? 'user'
    : canUpdateScope('project') ? 'project' : canUpdateScope('user') ? 'user' : undefined;
  const scopeChoicesBlocked = editor?.item || !planId ? blocked : blocked?.filter(scope => !canUpdateScope(scope));
  const orderLocked = locked || knowledge.migration?.localPending === true;
  const view = useRef<HTMLDivElement>(null);
  const drag = useRef<{ id: string; nonce: string; root: string } | null>(null);
  const [marker, setMarker] = useState<DropTarget>();
  function endDrag() { drag.current = null; setMarker(undefined); }
  useEffect(endDrag, [workspaceKey, active, orderLocked]);
  /** Explicit refresh opens the update dialog for pending updates or unfinished jobs. */
  async function refresh(checkUpdate = false) {
    setError('');
    const reply = await knowledge.command({ action: 'refresh' });
    if (!reply.ok) setError(reply.error || t('tools.failed'));
    const nextPlanId = reply.migration?.planId;
    const job = reply.summaryJob;
    const jobNeedsAttention = !!job && job.status !== 'running' && (job.failed > 0 || job.completed + job.failed + job.skipped < job.total || !!job.error);
    if (checkUpdate && !reply.migration?.running) {
      const trigger = view.current?.querySelector<HTMLElement>('[data-testid="knowledge-refresh"]') ?? null;
      if (nextPlanId) updates?.open(trigger, nextPlanId);
      else if (reply.migration?.error || jobNeedsAttention) updates?.open(trigger);
    }
  }
  useRefreshOnShow(active && !disabled, () => { void refresh(false); });
  function applySearch() {
    setQuery(queryInput);
    searchInput.current?.focus();
  }

  // A draft for another workspace is not ours.
  // A draft is done with once its form is saved, cancelled or replaced. A form still open comes back when the view is rebuilt.
  const ownDone = useRef(0); const done = draftDone ?? ownDone;
  const opened = useRef(0);
  const nameField = useRef<HTMLInputElement>(null);
  const [nameFocus, setNameFocus] = useState(0);
  useEffect(() => {
    if (!draft || !knowledge.ready || draft.seq <= done.current || opened.current === draft.seq) return;
    const { root, path, startLine, endLine, text } = draft.payload;
    if (workspaceKey && !sameRoot(root, workspaceKey)) { done.current = draft.seq; return; }
    opened.current = draft.seq;
    setValidation(''); setFormError(''); setDeleting(undefined);
    setEditor({ name: '', scope: firstScope ?? 'project', mode: 'auto', autoRetention: 'session', text, anchor: { path, startLine, endLine }, adding: true, draftSeq: draft.seq });
    setNameFocus(count => count + 1);
  }, [draft, workspaceKey, done, knowledge.ready, firstScope]);
  /** Opens, replaces or closes the knowledge form. A draft's form that goes away is done with: it never opens by itself again. */
  function showEditor(next?: Editor) {
    if (editor?.draftSeq !== undefined && next?.draftSeq !== editor.draftSeq) done.current = Math.max(done.current, editor.draftSeq);
    setEditor(next);
  }
  // Each draft puts the caret in the name, also when the form was open already. Visual Studio brings the chat window forward at the same
  // time and moves the focus about while it does (the page's first button, the chat input of the tab it hides): for a moment the name
  // takes the focus back whenever it lands on nothing in particular, so typing goes on from the keyboard.
  useEffect(() => {
    if (!nameFocus) return;
    const take = (): boolean => {
      const field = nameField.current;
      if (!field || !field.getClientRects().length || field.closest('[inert], [hidden]')) return false;
      if (document.activeElement !== field) field.focus({ preventScroll: false });
      return true;
    };
    let frame = window.requestAnimationFrame(function retry() { if (!take()) frame = window.requestAnimationFrame(retry); });
    const stray = (target: EventTarget | null): boolean => !(target instanceof Element) || target === document.body || target.matches('[role="tab"], [data-pomp-composer]');
    const onFocusIn = (event: FocusEvent): void => { if (stray(event.target)) take(); };
    const onWindowFocus = (): void => { window.requestAnimationFrame(() => { if (stray(document.activeElement)) take(); }); };
    const onFocusOut = (event: FocusEvent): void => { if (event.target === nameField.current && !event.relatedTarget) window.requestAnimationFrame(() => { if (stray(document.activeElement)) take(); }); };
    document.addEventListener('focusin', onFocusIn, true); document.addEventListener('focusout', onFocusOut, true); window.addEventListener('focus', onWindowFocus);
    // After two seconds the name stops asking for the focus: the listeners go, and so does the retry (the form may be on a view that is not shown).
    const stop = window.setTimeout(() => { window.cancelAnimationFrame(frame); document.removeEventListener('focusin', onFocusIn, true); document.removeEventListener('focusout', onFocusOut, true); window.removeEventListener('focus', onWindowFocus); }, 2000);
    return () => { window.cancelAnimationFrame(frame); window.clearTimeout(stop); document.removeEventListener('focusin', onFocusIn, true); document.removeEventListener('focusout', onFocusOut, true); window.removeEventListener('focus', onWindowFocus); };
  }, [nameFocus]);

  const closeForms = () => { setValidation(''); setFormError(''); setDeleting(undefined); setToRule(undefined); };
  const usable = usableKnowledge(items);
  // A knowledge that is only proposed comes first: it cannot be ordered, and a new one shows on the first page.
  const listed = [...items.filter(item => item.candidate), ...usable].filter(item => matches(query, item.name, item.body, ...item.proposals.map(proposal => proposal.text)));
  const paged = usePaged(listed, `${workspaceKey}:${query}`);
  const color = editor?.color ?? defaultKnowledgeColor(items);
  // Resolve names only on user input. Never rebind a selection to a newer revision or another item in a later snapshot.
  function enterName(form: Editor, name: string, choice?: KnowledgeItem) {
    const explicit = !!choice;
    if (!form.item && !choice) {
      const key = name.trim().toLowerCase();
      const matching = usable.filter(item => item.name.toLowerCase() === key);
      if (matching.length === 1 && !knowledge.hidden) choice = matching[0];
    }
    const target = choice && { item: choice, explicit };
    setEditor({ ...form, name, target });
    setFormError(''); setValidation('');
  }
  const typed = editor && !editor.item ? editor.name.trim().toLowerCase() : '';
  const exact = typed ? usable.filter(item => item.name.toLowerCase() === typed) : [];
  const target = editor?.target;
  const existing = target && (target.explicit || (exact.length === 1 && !knowledge.hidden))
    ? exact.find(item => item.id === target.item.id && item.revision === target.item.revision && item.rowHash === target.item.rowHash && item.scope === target.item.scope && !blocked?.includes(item.scope)) : undefined;
  const needChoice = !existing && (!!target || exact.length > 0);
  const nameMatches = !editor || editor.item || existing ? [] : exact.length ? exact : (typed
    ? usable.filter(item => item.name.toLowerCase().includes(typed))
    : [...usable].sort((a, b) => b.updatedAt.localeCompare(a.updatedAt))).slice(0, NAME_MATCHES);
  const scopeBlocked = editor && blocked?.includes(editor.scope);
  const saveLocked = submitting || locked || needChoice || (existing
    ? !editor?.text.trim()
    : !editor || scopeBlocked || (!!editor.item && !items.some(item => item.id === editor.item?.id)));

  async function act(command: Parameters<typeof knowledge.command>[0]) {
    if (locked) return;
    setError('');
    const reply = await knowledge.command(command);
    if (!reply.ok) setError(reply.error || t('tools.failed'));
    return reply.ok;
  }

  function startDrag(event: DragEvent) {
    const id = (event.target as HTMLElement).closest<HTMLElement>('[data-knowledge-handle]')?.dataset.knowledgeHandle;
    if (!id || orderLocked) return;
    const nonce = newId();
    drag.current = { id, nonce, root: workspaceKey };
    event.dataTransfer.effectAllowed = 'move';
    event.dataTransfer.setData(DRAG_TYPE, nonce);
  }
  function dropTarget(event: DragEvent): DropTarget | undefined {
    const el = event.target as Element;
    const row = el.closest<HTMLElement>('.knowledge-row, .knowledge-proposal');
    const id = row?.closest<HTMLElement>('[data-knowledge-id]')?.dataset.knowledgeId;
    if (row && id && id !== drag.current?.id) {
      const bounds = row.getBoundingClientRect();
      return { id, after: row.matches('.knowledge-proposal') || event.clientY >= bounds.top + bounds.height / 2 };
    }
    const arrow = el.closest<HTMLButtonElement>('.ui-pager button:enabled');
    if (!arrow) return;
    const next = arrow.value === 'next';
    const neighbour = listed[next ? paged.to : paged.from - 2];
    // Removing the source shifts the page boundary. Land first on the next page, or last on the previous one.
    return neighbour && !neighbour.candidate ? { id: neighbour.id, after: next, page: paged.page + (next ? 1 : -1) } : undefined;
  }
  async function move(id: string, to: DropTarget, focus = false) {
    if (!await act({ action: 'move', id, targetId: to.id, after: to.after })) return;
    if (to.page !== undefined && to.page !== paged.page) paged.setPage(to.page);
    if (focus) requestAnimationFrame(() => view.current?.querySelector<HTMLElement>(`[data-knowledge-handle="${CSS.escape(id)}"]`)?.focus());
  }
  function handleDrag(event: DragEvent, drop: boolean) {
    const source = drag.current;
    if (!source || orderLocked || source.root !== workspaceKey || !event.dataTransfer.types.includes(DRAG_TYPE)) return;
    const target = dropTarget(event);
    if (target) { event.preventDefault(); event.dataTransfer.dropEffect = 'move'; }
    if (!drop) {
      if (target?.id !== marker?.id || target?.after !== marker?.after) setMarker(target);
      return;
    }
    endDrag();
    if (target && source.nonce === event.dataTransfer.getData(DRAG_TYPE)) void move(source.id, target);
  }
  function step(event: KeyboardEvent) {
    if (orderLocked || !event.altKey || (event.key !== 'ArrowUp' && event.key !== 'ArrowDown')) return;
    const id = (event.target as HTMLElement).dataset.knowledgeHandle;
    if (!id) return;
    event.preventDefault();
    const index = listed.findIndex(item => item.id === id);
    const down = event.key === 'ArrowDown';
    const to = index + (down ? 1 : -1);
    if (index >= 0 && listed[to] && !listed[to].candidate) void move(id, { id: listed[to].id, after: down, page: Math.floor(to / paged.size) }, true);
  }
  async function save() {
    if (!editor || saveLocked) return;
    const name = editor.name.trim(); const { text, anchor } = editor;
    if (!nameOk(name)) { setValidation(t('knowledge.nameInvalid')); return; }
    if (!existing && !isKnowledgeColor(color)) { setValidation(t('knowledge.colorInvalid')); return; }
    if (anchor && (!text.trim() || text.length > 8000)) { setValidation(t('knowledge.textInvalid')); return; }
    const changed = text !== (editor.item?.body ?? '');
    const over = changed && bytesOver(t, text, KNOWLEDGE_BYTES);
    if (over) { setValidation(over); return; }
    setValidation(''); setFormError(''); setSubmitting(true);
    const fields = { name, color, scope: editor.scope, mode: editor.mode, autoRetention: editor.autoRetention, ...(changed ? { body: text } : {}) };
    const reply = await knowledge.command(editor.item
      ? { action: 'update', ...editTarget(editor.item), knowledge: fields }
      : existing ? { action: 'append', ...editTarget(existing), scope: existing.scope, text, ...(anchor ? { anchor } : {}) }
      : { action: 'create', knowledge: fields, ...(anchor ? { anchor } : {}) });
    setSubmitting(false);
    if (reply.ok) { showEditor(); return; }
    setFormError(reply.error || t('tools.failed'));
  }
  async function remove() {
    if (!deleting || locked) return;
    setSubmitting(true); setFormError('');
    const reply = await knowledge.command({ action: 'delete', ...editTarget(deleting) });
    setSubmitting(false);
    if (reply.ok) setDeleting(undefined); else setFormError(reply.error || t('tools.failed'));
  }
  function openToRule(item: KnowledgeItem, body: string, mode: KnowledgeMode) {
    if (!onCreateRule || item.candidate) return;
    closeForms();
    showEditor();
    setToRule({
      item,
      name: slugifyRuleName(item.name),
      scope: item.scope,
      mode: mode === 'pinned' ? 'pinned' : 'auto',
      description: item.name,
      body,
      transfer: 'copy',
    });
  }
  async function submitToRule() {
    if (!toRule || !onCreateRule || submitting || locked) return;
    // A rule contains saved material only. Moving a mixed row would discard its pending proposals.
    if (toRule.transfer === 'move' && toRule.item.proposals.length) {
      setValidation(`${t('knowledge.candidates')} · ${t('tools.failed')}`);
      return;
    }
    const name = toRule.name.trim().normalize();
    const description = toRule.description.trim();
    const body = toRule.body.trim();
    if (!RULE_NAME.test(name)) { setValidation(t('rules.nameInvalid')); return; }
    const valid = description.length <= 500 && !control.test(description) && body.length > 0;
    if (!valid) { setValidation(t('rules.invalid')); return; }
    const composed = composeRule(name, description, body);
    const over = bytesOver(t, composed, RULE_BYTES);
    if (over) { setValidation(over); return; }
    setValidation(''); setFormError(''); setSubmitting(true);
    let created = toRule.created;
    if (!created) {
      const reply = await onCreateRule({ scope: toRule.scope, name, mode: toRule.mode, description, body,
        ...(toRule.transfer === 'move' ? { moveRoot: workspaceKey } : {}) });
      if (!reply.ok) {
        setSubmitting(false);
        setFormError(reply.error || t('tools.failed'));
        return;
      }
      created = reply.created;
    }
    if (toRule.transfer === 'move') {
      const del = created && await knowledge.command({ action: 'delete', ...editTarget(toRule.item), forRule: created });
      if (!del?.ok) {
        setSubmitting(false);
        setToRule({ ...toRule, created });
        setFormError(t('knowledge.movePartialFailed', { error: del?.error || t('tools.failed') }));
        return;
      }
    }
    setSubmitting(false);
    setToRule(undefined);
    onSwitchToRules?.();
  }
  const roleTitle = (name: string) => bundledRoleTitle(roster.role(name), t, name);
  const teamTitle = (id: string) => roster.team(id)?.title || id;

  const message = error || knowledge.notice || migration?.error;
  const formAlert = (testId: string) => (validation || formError) ? <p className="ui-err" role="alert" data-testid={testId}>{revealControls(validation || formError)}</p> : null;

  return <div ref={view} className="tools-scroll-body knowledge-view" data-testid="knowledge-view"
    onDragStart={startDrag} onDragEnd={endDrag} onDragEnter={event => handleDrag(event, false)} onDragOver={event => handleDrag(event, false)} onDrop={event => handleDrag(event, true)}
    onDragLeave={event => { if (marker && (!(event.relatedTarget instanceof Node) || !event.currentTarget.contains(event.relatedTarget))) setMarker(undefined); }}
    onKeyDown={step} data-drop-page={marker?.page === undefined ? undefined : marker.page > paged.page ? 'next' : 'previous'}>
    <ViewSection sectionKey="tools-knowledge" className="ui-page-section" title={t('tools.knowledge')} bodyClassName="ui-flush"
      status={usage && <><span>{t('knowledge.total', { count: usage.total.toLocaleString(locale) })}</span>
        <span className="knowledge-stat" data-testid="knowledge-selected-count">{t('knowledge.selectedCount', { count: usage.enabled.toLocaleString(locale) })}</span>
        <span className="knowledge-stat" role="status" data-testid="knowledge-auto-usage" title={t('knowledge.autoUsageHint', { enabled: usage.enabled, included: usage.included })}>
          {t('tokens.estimate', { count: usage.estimatedTokens.toLocaleString(locale) })}
        </span></>}
      actions={<><button type="button" className="btn small knowledge-create" title={t('knowledge.create')} aria-label={t('knowledge.create')} data-testid="knowledge-create" data-tools-dialog-fallback disabled={locked || !firstScope}
        onClick={() => { if (firstScope) { closeForms(); showEditor({ name: '', scope: firstScope, mode: 'auto', autoRetention: 'session', text: '' }); } }}><Icon name="plus" size={12} /><span>{t('knowledge.create')}</span></button>
        <SectionRefresh onClick={() => { void refresh(true); }} disabled={disabled || knowledge.pending} testId="knowledge-refresh" /></>}>
      <Toolbar>
        <form className="knowledge-search-bar" role="search" onSubmit={event => { event.preventDefault(); applySearch(); }}>
          <input ref={searchInput} type="search" className="knowledge-search-input" value={queryInput}
            placeholder={t('knowledge.search')} aria-label={t('knowledge.search')} data-testid="knowledge-search"
            spellCheck={false} onChange={event => { const next = event.target.value; setQueryInput(next); setQuery(next); }} />
          <button type="submit" className="icon-btn ui-icon-btn knowledge-search-btn" title={t('knowledge.search')}
            aria-label={t('knowledge.search')} data-testid="knowledge-search-submit">
            <Icon name="search" size={14} />
          </button>
        </form>
      </Toolbar>
      {message && <p className="ui-note" role="alert" data-testid="knowledge-error">{revealControls(message)}</p>}
      {knowledge.hidden > 0 && <p className="ui-note ui-muted" role="status" data-testid="knowledge-hidden">{t('knowledge.hidden', { count: knowledge.hidden })}</p>}
      {editor && <InPageDialog title={t(editor.item ? 'knowledge.editTitle' : editor.adding ? 'knowledge.addTitle' : 'knowledge.createTitle')} testId="knowledge-editor" onClose={() => showEditor()} pending={submitting}>
        <form noValidate className="ui-form knowledge-form" onSubmit={event => { event.preventDefault(); void save(); }}><fieldset disabled={submitting}>
          {editor.item?.file && <div className="knowledge-file-bar" data-testid="knowledge-editor-file">
            <Icon name="file" size={12} />
            <code title={editor.item.file}>{revealControls(fileBaseName(editor.item.file))}</code>
            <button type="button" className="btn small subtle" data-testid="knowledge-editor-open-file" disabled={locked}
              onClick={() => { void act({ action: 'open', id: editor.item!.id }); }}>
              <Icon name="external" size={12} />{t('knowledge.open')}</button>
            {onCreateRule && !editor.item.candidate && <button type="button" className="btn small subtle" data-testid="knowledge-editor-to-rule" disabled={locked || !editor.text.trim()}
              onClick={() => openToRule(editor.item!, editor.text, editor.mode)}><Icon name="file" size={12} />{t('knowledge.toRule')}</button>}
          </div>}
          <Field label={t('knowledge.name')}>{id => <input id={id} ref={nameField} value={editor.name} data-testid="knowledge-name" maxLength={40} autoComplete="off" onChange={event => enterName(editor, event.target.value)} />}</Field>
          {needChoice && <span className="ui-muted" role="status">{t(target ? 'knowledge.chooseAgain' : 'knowledge.chooseTarget')}</span>}
          {nameMatches.length > 0 && <ul className="knowledge-matches" aria-label={t('tools.knowledge')} data-testid="knowledge-name-matches">{nameMatches.map(item => <li key={item.id}>
            <button type="button" data-testid={`knowledge-name-match-${item.id}`} disabled={blocked?.includes(item.scope)} onClick={() => enterName(editor, item.name, item)}><KnowledgeDot color={item.color} /><span>{revealControls(item.name)}</span>
              <Badge>{t(`knowledge.scope.${item.scope}`)}</Badge></button>
          </li>)}</ul>}
          {existing
            ? <p className="knowledge-existing" data-testid="knowledge-existing"><KnowledgeDot color={existing.color} /><strong>{revealControls(existing.name)}</strong><Badge>{t(`knowledge.scope.${existing.scope}`)}</Badge></p>
            : !needChoice && <>
              <ColorField t={t} value={color} onChange={value => setEditor({ ...editor, color: value })} />
              <ChoiceField label={t('skills.scope')}>
                <ScopeChoice t={t} label={t('skills.scope')} testId="knowledge-scope" value={editor.scope} blocked={scopeChoicesBlocked} onChange={scope => setEditor({ ...editor, scope })} />
                {!editor.item && scopeBlocked && planId && canUpdateScope(editor.scope) &&
                  <button type="button" className="btn small knowledge-scope-update" data-testid="knowledge-scope-update"
                    disabled={locked || migration?.running || !updates}
                    onClick={event => updates?.open(event.currentTarget, planId)}>{t('knowledge.update')}</button>}
              </ChoiceField>
              <ApplyMode t={t} testId="knowledge-mode" value={editor.mode} onChange={mode => setEditor({ ...editor, mode })} />
              {editor.mode === 'auto' && <Field label={t('knowledge.autoRetention')}>{id => <select id={id} data-testid="knowledge-auto-retention" value={editor.autoRetention} onChange={event => setEditor({ ...editor, autoRetention: event.target.value as KnowledgeAutoRetention })}>
                <option value="session">{t('knowledge.autoRetention.session')}</option>
                <option value="turn">{t('knowledge.autoRetention.turn')}</option></select>}</Field>}
            </>}
          {editor.anchor && <p className="knowledge-anchor" data-testid="knowledge-anchor"><Icon name="file" size={12} /><code>{revealControls(anchorLabel(editor.anchor))}</code></p>}
          <Field label={t('knowledge.text')}>{id => <textarea id={id} value={editor.text} data-testid="knowledge-text" rows={6} spellCheck={false} readOnly={!!editor.anchor} onChange={event => setEditor({ ...editor, text: event.target.value })} />}</Field>
          {editor.item?.anchors.map(anchor => <span key={anchor.id} className="knowledge-anchor">
            <button type="button" className="knowledge-anchor-link" data-testid={`knowledge-anchor-open-${anchor.id}`}
              title={`${t('knowledge.openAnchor')} · ${anchorLabel(anchor)}`} disabled={locked || anchor.status === 'missing'}
              onClick={() => { void act({ action: 'openAnchor', path: anchor.path, line: anchor.startLine }); }}>
              <Icon name="file" size={12} /><code>{revealControls(anchorLabel(anchor))}</code>
            </button>
            <Badge tone={anchor.status === 'current' ? 'ok' : anchor.status === 'missing' ? 'error' : 'warn'}>{t(`knowledge.anchor.${anchor.status}`)}</Badge>
          </span>)}
        </fieldset>{formAlert('knowledge-editor-error')}
        <FormActions><button type="button" className="btn" data-testid="knowledge-cancel" disabled={submitting} onClick={() => showEditor()}>{t('tools.cancel')}</button>
          <button type="submit" className="btn primary" data-testid="knowledge-save" disabled={saveLocked}>{t('tools.save')}</button></FormActions></form>
      </InPageDialog>}
      {toRule && <InPageDialog title={t('knowledge.toRuleTitle')} testId="knowledge-to-rule-dialog" onClose={() => setToRule(undefined)} pending={submitting}>
        <form noValidate className="ui-form knowledge-form" onSubmit={event => { event.preventDefault(); void submitToRule(); }}><fieldset disabled={submitting || !!toRule.created}>
          <div className="ui-field-row">
            <Field label={t('rules.name')}>{id => <input id={id} value={toRule.name} spellCheck={false} data-testid="knowledge-to-rule-name" maxLength={40}
              placeholder={t('knowledge.ruleNameHint')} onChange={event => setToRule({ ...toRule, name: event.target.value })} />}</Field>
            <ChoiceField label={t('skills.scope')}><ScopeChoice t={t} label={t('skills.scope')} testId="knowledge-to-rule-scope" value={toRule.scope} onChange={scope => setToRule({ ...toRule, scope })} /></ChoiceField>
          </div>
          <ApplyMode rule t={t} testId="knowledge-to-rule-mode" value={toRule.mode} onChange={mode => setToRule({ ...toRule, mode })} />
          <Field label={t('rules.description')}>{id => <input id={id} value={toRule.description} data-testid="knowledge-to-rule-description" maxLength={500}
            onChange={event => setToRule({ ...toRule, description: event.target.value })} />}</Field>
          <Field label={t('rules.body')}>{id => <textarea id={id} className="tools-mono" value={toRule.body} data-testid="knowledge-to-rule-body" rows={7} spellCheck={false}
            onChange={event => setToRule({ ...toRule, body: event.target.value })} />}</Field>
          <ChoiceField label={t('knowledge.transferMode')}>
            <Segmented label={t('knowledge.transferMode')} value={toRule.transfer} testId="knowledge-to-rule-transfer"
              options={[{ id: 'copy', label: t('knowledge.transfer.copy') }, { id: 'move', label: t('knowledge.transfer.move') }]}
              onChange={transfer => setToRule({ ...toRule, transfer })} />
          </ChoiceField>
        </fieldset>{formAlert('knowledge-to-rule-error')}
        <FormActions><button type="button" className="btn" disabled={submitting} onClick={() => setToRule(undefined)}>{t('tools.cancel')}</button>
          <button type="submit" className="btn primary" data-testid="knowledge-to-rule-submit" disabled={submitting || locked || !onCreateRule}>{t('rules.save')}</button></FormActions></form>
      </InPageDialog>}
      <div className="tools-narrow" style={{ '--ui-cols-narrow': COLUMNS } as CSSProperties}>
      <DataTable columns={COLUMNS} label={t('tools.knowledge')} testId="knowledge-list" empty={!listed.length}
        head={[t('knowledge.name'), <span key="mode" className="tools-mode">{t('knowledge.mode')}</span>, '']}>
        {paged.slice.map(item => <KnowledgeRow key={item.id} item={item} t={t}
          dropSide={marker?.id === item.id ? (marker.after ? 'after' : 'before') : undefined}
          locked={locked} orderLocked={orderLocked} roleTitle={roleTitle} teamTitle={teamTitle} canInsert={!!onInsertText}
          onInsert={() => onInsertText?.(item.body)}
          onMode={mode => { void act({ action: 'setMode', ...editTarget(item), mode }); }}
          onProposal={(proposal, accept) => { void act({ action: accept ? 'acceptProposal' : 'rejectProposal', ...editTarget(item), proposalId: proposal.id }); }}
          onAnchor={anchor => { void act({ action: 'openAnchor', path: anchor.path, line: anchor.startLine }); }}
          onEdit={() => { closeForms(); showEditor({ item, name: item.name, color: item.color, scope: item.scope, mode: item.mode, autoRetention: item.autoRetention, text: item.body }); }}
          onDelete={() => { closeForms(); showEditor(); setDeleting(item); }}
          confirm={deleting?.id === item.id && <ConfirmDelete t={t} testId="knowledge-delete-confirm" yesTestId="knowledge-delete-yes" question={t('knowledge.deleteQuestion', { name: deleting.name })}
            locked={locked || submitting} pending={submitting} onCancel={() => setDeleting(undefined)} onConfirm={() => { void remove(); }}>
            {formError && <p className="ui-err" role="alert" data-testid="knowledge-delete-error">{revealControls(formError)}</p>}
          </ConfirmDelete>} />)}
      </DataTable>
      </div>
      <Pager paged={paged} testId="knowledge-pager" />
    </ViewSection>
  </div>;
}

/**
 * The color of a knowledge: 16 swatches drawn in the page (no system color dialog, whose clicks land off target inside Visual Studio), then the
 * custom color when one is chosen, then "+" which opens a #RRGGBB field for any other color.
 */
function ColorField({ t, value, onChange }: { t: Translate; value: string; onChange: (value: string) => void }) {
  const current = value.toLowerCase();
  const preset = (KNOWLEDGE_SWATCHES as readonly string[]).includes(current);
  const [custom, setCustom] = useState(!preset && !!value);
  const [code, setCode] = useState(preset ? '' : value);
  const codeId = useId();
  const swatch = (color: string, testId: string, label: string) => <button type="button" role="radio" key={testId} className="knowledge-swatch" aria-checked={current === color.toLowerCase()} aria-label={label} title={label}
    data-testid={testId} onClick={() => { onChange(color); }}><span style={{ '--knowledge-color': color } as CSSProperties} /></button>;
  return <div className="ui-field knowledge-color-field" role="group" aria-labelledby={`${codeId}-label`}>
    <span id={`${codeId}-label`} className="knowledge-color-label">{t('knowledge.color')}</span>
    <div className="knowledge-swatches" role="radiogroup" aria-label={t('knowledge.color')}>
      {KNOWLEDGE_SWATCHES.map(color => swatch(color, `knowledge-swatch-${color.slice(1)}`, color))}
      {!preset && isKnowledgeColor(value) && swatch(value, 'knowledge-swatch-custom', value)}
      <button type="button" className="knowledge-swatch knowledge-swatch-add" aria-expanded={custom} aria-controls={codeId} aria-label={t('knowledge.customColor')} title={t('knowledge.customColor')}
        data-testid="knowledge-swatch-add" onClick={() => setCustom(open => !open)}><Icon name="plus" size={13} /></button>
    </div>
    {custom && <div className="knowledge-color-code" id={codeId}>
      <KnowledgeDot color={isKnowledgeColor(code) ? code : 'transparent'} />
      <input value={code} maxLength={7} spellCheck={false} placeholder={t('knowledge.colorCode')} aria-label={t('knowledge.colorCode')} data-testid="knowledge-color" className="ui-mono"
        onChange={event => { const next = event.target.value.trim(); setCode(next); if (isKnowledgeColor(next)) onChange(next); }} />
    </div>}
  </div>;
}

interface RowProps {
  item: KnowledgeItem; t: Translate; locked: boolean; orderLocked: boolean; canInsert: boolean;
  dropSide?: 'before' | 'after';
  roleTitle: (name: string) => string; teamTitle: (id: string) => string;
  onInsert: () => void; onMode: (mode: KnowledgeMode) => void; onEdit: () => void; onDelete: () => void; confirm: ReactNode;
  onProposal: (proposal: KnowledgeProposal, accept: boolean) => void; onAnchor: (anchor: KnowledgeLocation) => void;
}

/** One knowledge with its pending proposals. A knowledge that is only proposed has no text yet: it can be accepted or rejected, not ordered, applied or edited. */
function KnowledgeRow({ item, t, locked, orderLocked, canInsert, roleTitle, teamTitle, onInsert, onMode, onEdit, onDelete, onProposal, onAnchor, confirm, dropSide }: RowProps) {
  const movable = !orderLocked && !item.candidate;
  return <div role="rowgroup" className="knowledge-group" data-pager-item data-knowledge-id={item.candidate ? undefined : item.id} data-drop-side={dropSide} data-testid={`knowledge-row-${item.id}`}>
    <Row className="knowledge-row">
      <Cell className="knowledge-line">
        <span className="knowledge-tag" style={{ '--knowledge-color': item.color } as CSSProperties}
          data-knowledge-handle={item.candidate ? undefined : item.id} draggable={movable} tabIndex={movable ? 0 : undefined}
          aria-keyshortcuts={movable ? 'Alt+ArrowUp Alt+ArrowDown' : undefined} title={movable ? t('knowledge.reorder') : undefined}>
          <KnowledgeDot color={item.color} /><span>{revealControls(item.name)}</span>
        </span>
        <span className="knowledge-badges">
          <Badge tone={item.scope === 'project' ? 'accent' : 'neutral'} testId={`knowledge-scope-${item.id}`}>{t(`knowledge.scope.${item.scope}`)}</Badge>
          {item.proposals.length > 0 && <Badge tone="info" testId={`knowledge-proposed-${item.id}`}>{t('knowledge.col.proposal')}</Badge>}
          {item.roles.map(name => <Badge key={`role:${name}`} icon="user">{roleTitle(name)}</Badge>)}
          {item.teams.map(id => <Badge key={`team:${id}`} icon="users">{teamTitle(id)}</Badge>)}
        </span>
      </Cell>
      <Cell className="tools-mode">
        {!item.candidate && <ApplyMode t={t} value={item.mode} disabled={locked} rowLabel={t('knowledge.modeLabel', { name: plainControls(item.name) })}
          testId={`knowledge-mode-${item.id}`} onChange={onMode} />}
      </Cell>
      <Actions>{!item.candidate && <>
        <IconButton icon="send" label={t('knowledge.insert')} testId={`knowledge-insert-${item.id}`} disabled={!canInsert || item.body.length > INSERT_LIMIT || !item.body.trim()} onClick={onInsert} />
        <IconButton icon="edit" label={t('knowledge.edit')} testId={`knowledge-edit-${item.id}`} disabled={locked} onClick={onEdit} />
        <IconButton icon="trash" tone="danger" label={t('knowledge.delete')} testId={`knowledge-delete-${item.id}`} disabled={locked} onClick={onDelete} />
      </>}</Actions>
    </Row>
    {item.proposals.map(proposal => {
      const { anchor } = proposal;
      return <Row key={proposal.id} className="knowledge-proposal" testId={`knowledge-candidate-${proposal.id}`}>
        <Cell wrap colSpan={2}>
          {anchor && <button type="button" className="knowledge-anchor-link knowledge-anchor-inline" data-testid={`knowledge-candidate-anchor-${proposal.id}`}
            title={t('knowledge.openAnchor')} disabled={locked || anchor.status === 'missing'} onClick={() => onAnchor(anchor)}>
            <Icon name="file" size={11} /><code>{revealControls(anchorLabel(anchor))}</code></button>}
          <pre className="knowledge-text">{revealControls(proposal.text)}</pre></Cell>
        <Actions>
          <IconButton icon="check" label={t('knowledge.accept')} disabled={locked} testId={`knowledge-accept-${proposal.id}`} onClick={() => onProposal(proposal, true)} />
          <IconButton icon="x" tone="danger" label={t('knowledge.reject')} disabled={locked} testId={`knowledge-reject-${proposal.id}`} onClick={() => onProposal(proposal, false)} />
        </Actions>
      </Row>;
    })}
    {confirm}
  </div>;
}
