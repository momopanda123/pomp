import { useEffect, useRef, useState, type CSSProperties } from 'react';
import { toolsTranslate } from '../../i18n/toolsStrings';
import { KNOWLEDGE_BYTES, RULE_NAME, defaultKnowledgeColor, fileBaseName, stripFrontmatter } from '../../knowledge';
import { useKnowledge } from '../../knowledgeState';
import type { KnowledgeMode, KnowledgeScope } from '../../protocol';
import { RULE_BYTES, composeRule } from '../../resourceBytes';
import type { MoveTarget, ResourceDocument, ResourceForm, ResourceScope, RuleInfo, RuleMode } from '../../toolsProtocol';
import type { ToolsController } from '../../toolsState';
import { Icon } from '../Icon';
import { revealControls } from '../RevealControls';
import { SectionRefresh, ViewSection } from '../ViewSection';
import { Actions, Badge, Cell, DataTable, Field, FormActions, IconButton, matches, Pager, Row, SearchBox, Segmented, Toolbar, usePaged } from '../ui';
import { ApplyMode, bytesOver, ChoiceField, ConfirmDelete, InPageDialog, ScopeChoice } from './InPageDialog';

interface Draft extends ResourceForm { action: 'create' | 'import'; name: string; scope: ResourceScope; mode: RuleMode; content: string }
interface Editor extends ResourceForm { rule: RuleInfo; document: ResourceDocument; mode: RuleMode; content: string }
interface KnowledgeTransfer { rule: RuleInfo; name: string; scope: KnowledgeScope; mode: KnowledgeMode; text: string; transfer: 'copy' | 'move'; created?: MoveTarget }
const blank = (action: Draft['action']): Draft => ({ action, name: '', scope: 'project', mode: 'auto', description: '', body: '', content: '' });
// eslint-disable-next-line no-control-regex
const control = /[\x00-\x1f\x7f]/;

/** Create never overwrites; changing mode, saving and deleting name the file hash the page last saw. */
export function RulesView({ controller, locale, disabled, onSwitchToKnowledge }: { controller: ToolsController; locale: string; disabled: boolean; onSwitchToKnowledge?: () => void }) {
  const t = toolsTranslate(locale);
  const knowledge = useKnowledge();
  const [draft, setDraft] = useState<Draft>(); const [editor, setEditor] = useState<Editor>(); const [editorError, setEditorError] = useState('');
  const [toKnowledge, setToKnowledge] = useState<KnowledgeTransfer>(); const [transferError, setTransferError] = useState(''); const [transferring, setTransferring] = useState(false);
  const [deleting, setDeleting] = useState<RuleInfo>(); const [validation, setValidation] = useState(''); const [query, setQuery] = useState('');
  const pending = controller.pending('rules'); const locked = disabled || pending || transferring;
  const blockedKnowledge = knowledge.migration?.blocked;
  const modeFocus = useRef<HTMLSelectElement | null>(null);
  useEffect(() => {
    if (pending || !modeFocus.current) return;
    if (document.activeElement === document.body && !disabled) modeFocus.current.focus();
    modeFocus.current = null;
  }, [pending, disabled]);
  function setMode(rule: RuleInfo, mode: RuleMode) {
    modeFocus.current = document.activeElement instanceof HTMLSelectElement ? document.activeElement : null;
    void controller.command('rules', { action: 'setMode', scope: rule.scope, name: rule.name, mode, expectedHash: rule.hash });
  }
  const update = (patch: Partial<Draft>) => setDraft(previous => previous ? { ...previous, ...patch } : previous);
  const patchEditor = (patch: Partial<Editor>) => setEditor(previous => previous ? { ...previous, ...patch } : undefined);
  const editForm = editor?.document.form;
  async function save() {
    if (!draft || locked) return;
    const name = draft.name.trim().normalize();
    if (!RULE_NAME.test(name)) { setValidation(t('rules.nameInvalid')); return; }
    const valid = draft.action === 'import'
      ? draft.content.trim().length > 0
      : draft.description.length <= 500 && !control.test(draft.description);
    if (!valid) { setValidation(t('rules.invalid')); return; }
    const description = draft.description.trim();
    const createText = draft.action === 'import' ? draft.content : composeRule(name, description, draft.body);
    const over = bytesOver(t, createText, RULE_BYTES);
    if (over) { setValidation(over); return; }
    setValidation('');
    const reply = await controller.command('rules', draft.action === 'import'
      ? { action: 'import', scope: draft.scope, name, mode: draft.mode, content: draft.content }
      : { action: 'create', scope: draft.scope, name, mode: draft.mode, description, ...(draft.body ? { body: draft.body } : {}) });
    if (reply.ok) { setDraft(undefined); setQuery(''); } // The pasted content leaves the page with the dialog.
  }
  async function edit(rule: RuleInfo) {
    if (locked) return;
    setEditorError('');
    const reply = await controller.command('rules', { action: 'read', scope: rule.scope, name: rule.name });
    if (!reply.ok || !reply.document) { setEditorError(reply.error ?? t('tools.failed')); return; }
    const document = reply.document;
    const { form } = document;
    setDraft(undefined);
    setEditor({ rule, document, mode: rule.mode, description: form?.description ?? '', body: form?.body ?? '', content: document.content });
  }
  async function saveEdit() {
    if (!editor || locked) return;
    if (editForm) {
      if (editor.description.length > 500 || control.test(editor.description) || !editor.body.trim()) { setEditorError(t('rules.invalid')); return; }
    } else if (!editor.content.trim()) { setEditorError(t('rules.invalid')); return; }
    const description = editor.description.trim();
    const editText = editForm ? composeRule(editor.rule.name, description, editor.body) : editor.content;
    const over = bytesOver(t, editText, RULE_BYTES);
    if (over) { setEditorError(over); return; }
    setEditorError('');
    const reply = await controller.command('rules', { action: 'update', scope: editor.rule.scope, name: editor.rule.name, expectedHash: editor.document.hash,
      ...(editor.mode !== editor.rule.mode ? { mode: editor.mode } : {}),
      ...(editForm ? { description, body: editor.body } : { content: editor.content }) });
    if (reply.ok) setEditor(undefined); else setEditorError(reply.error ?? t('tools.failed'));
  }
  async function remove() {
    if (locked || !deleting) return;
    const reply = await controller.command('rules', { action: 'delete', scope: deleting.scope, name: deleting.name, expectedHash: deleting.hash });
    if (reply.ok) setDeleting(undefined);
  }
  function openKnowledgeTransfer({ rule, document, mode, body, content }: Editor) {
    const desc = (document.form?.description ?? rule.description).trim();
    const suggestedName = desc.length >= 1 && desc.length <= 40 && !control.test(desc) ? desc : rule.name;
    const defaultScope: KnowledgeScope = !blockedKnowledge?.includes(rule.scope) ? rule.scope
      : !blockedKnowledge?.includes('project') ? 'project' : 'user';
    setDraft(undefined);
    setEditor(undefined);
    setDeleting(undefined);
    setTransferError('');
    setToKnowledge({
      // The list may be older than the document the user actually read.
      rule: { ...rule, hash: document.hash },
      name: suggestedName,
      scope: defaultScope,
      mode: mode === 'pinned' ? 'pinned' : 'auto',
      text: document.form ? body.trim() : stripFrontmatter(content),
      transfer: 'copy',
    });
  }
  async function submitToKnowledge() {
    if (!toKnowledge || locked || !knowledge.ready) return;
    const name = toKnowledge.name.trim();
    const text = toKnowledge.text;
    if (name.length < 1 || name.length > 40 || control.test(name)) { setTransferError(t('knowledge.nameInvalid')); return; }
    if (!text.trim()) { setTransferError(t('knowledge.textInvalid')); return; }
    const over = bytesOver(t, text, KNOWLEDGE_BYTES);
    if (over) { setTransferError(over); return; }
    if (blockedKnowledge?.includes(toKnowledge.scope)) { setTransferError(t('tools.failed')); return; }
    setTransferError('');
    setTransferring(true);
    let created = toKnowledge.created;
    if (!created) {
      const reply = await knowledge.command({
        action: 'create',
        ...(toKnowledge.transfer === 'move' ? { forMove: true } : {}),
        knowledge: { name, color: defaultKnowledgeColor(knowledge.items), scope: toKnowledge.scope, mode: toKnowledge.mode, body: text },
      });
      if (!reply.ok) {
        setTransferring(false);
        setTransferError(reply.error || t('tools.failed'));
        return;
      }
      created = reply.created;
    }
    if (toKnowledge.transfer === 'move') {
      const del = created && await controller.command('rules', { action: 'delete', scope: toKnowledge.rule.scope,
        name: toKnowledge.rule.name, expectedHash: toKnowledge.rule.hash, forKnowledge: created });
      if (!del?.ok) {
        setTransferring(false);
        setToKnowledge({ ...toKnowledge, created });
        setTransferError(t('rules.movePartialFailed', { error: del?.error || t('tools.failed') }));
        return;
      }
    }
    setTransferring(false);
    setToKnowledge(undefined);
    onSwitchToKnowledge?.();
  }
  const rules = controller.rules.rules.filter(rule => matches(query, rule.name, rule.description))
    .toSorted((left, right) => left.scope.localeCompare(right.scope) || left.name.localeCompare(right.name, 'en', { numeric: true }));
  const paged = usePaged(rules, query);
  const scopeBadge = (scope: ResourceScope) => <Badge tone={scope === 'project' ? 'accent' : 'neutral'}>{t(scope === 'project' ? 'skills.kind.project' : 'skills.kind.user')}</Badge>;
  return <div className="tools-scroll-body" data-testid="rules-view">
    <ViewSection sectionKey="tools-rules-files" className="ui-page-section" title={t('tools.rules')} status={controller.rules.rules.length} bodyClassName="ui-flush"
      actions={<>
        <button type="button" className="btn small subtle" data-testid="rules-import" disabled={locked} onClick={() => { setValidation(''); setEditor(undefined); setDraft(blank('import')); }}><Icon name="download" size={12} />{t('tools.import')}</button>
        <button type="button" className="btn small" data-testid="rules-create" data-tools-dialog-fallback disabled={locked} onClick={() => { setValidation(''); setEditor(undefined); setDraft(blank('create')); }}><Icon name="plus" size={12} />{t('rules.create')}</button>
        <SectionRefresh onClick={() => { void controller.command('rules', { action: 'refresh' }); }} disabled={disabled || pending} testId="rules-refresh" />
      </>}>
      {draft && <InPageDialog title={t(draft.action === 'import' ? 'rules.editorImport' : 'rules.editorCreate')} testId="rules-editor" onClose={() => setDraft(undefined)} pending={pending}>
        <form className="ui-form tools-form" noValidate onSubmit={event => { event.preventDefault(); void save(); }}><fieldset disabled={locked}>
          <div className="ui-field-row">
            <Field label={t('rules.name')}>{id => <input id={id} value={draft.name} spellCheck={false} data-testid="rules-name" maxLength={40} onChange={event => update({ name: event.target.value })} />}</Field>
            <ChoiceField label={t('skills.scope')}><ScopeChoice t={t} label={t('skills.scope')} testId="rules-scope" value={draft.scope} onChange={scope => update({ scope })} /></ChoiceField>
          </div>
          <ApplyMode rule t={t} testId="rules-mode" value={draft.mode} onChange={mode => update({ mode })} />
          {draft.action === 'create' ? <>
            <Field label={t('rules.description')}>{id => <input id={id} value={draft.description} data-testid="rules-description" maxLength={500} onChange={event => update({ description: event.target.value })} />}</Field>
            <Field label={t('rules.body')}>{id => <textarea id={id} className="tools-mono" value={draft.body} data-testid="rules-body" rows={8} spellCheck={false} onChange={event => update({ body: event.target.value })} />}</Field>
          </> : <Field label={t('rules.content')}>{id => <textarea id={id} className="tools-mono" value={draft.content} data-testid="rules-content" rows={12} spellCheck={false} maxLength={32768} onChange={event => update({ content: event.target.value })} />}</Field>}
        </fieldset>
          {validation && <p role="alert" className="ui-err" data-testid="rules-validation">{validation}</p>}
          <FormActions><button type="button" className="btn" disabled={pending} onClick={() => setDraft(undefined)}>{t('tools.cancel')}</button>
            <button type="submit" className="btn primary" data-testid="rules-save" disabled={locked}>{t(draft.action === 'import' ? 'rules.importSubmit' : 'rules.save')}</button></FormActions>
        </form>
      </InPageDialog>}
      {editor && <InPageDialog title={`${t('rules.editorEdit')} · ${editor.rule.name}`} testId="rules-edit-form" onClose={() => setEditor(undefined)} pending={pending}>
        <form className="ui-form tools-form" noValidate onSubmit={event => { event.preventDefault(); void saveEdit(); }}><fieldset disabled={locked}>
          {editor.rule.file && <div className="tools-file-bar" data-testid="rules-edit-file">
            <Icon name="file" size={12} />
            <code title={editor.rule.file}>{revealControls(fileBaseName(editor.rule.file))}</code>
            <button type="button" className="btn small subtle" data-testid="rules-edit-open-file" disabled={locked}
              onClick={() => { void controller.command('rules', { action: 'open', scope: editor.rule.scope, name: editor.rule.name }); }}>
              <Icon name="external" size={12} />{t('rules.open')}</button>
            {knowledge.ready && <button type="button" className="btn small subtle" data-testid="rules-edit-to-knowledge" disabled={locked}
              onClick={() => openKnowledgeTransfer(editor)}>
              <Icon name="book" size={12} />{t('rules.toKnowledge')}</button>}
          </div>}
          <ApplyMode rule t={t} testId="rules-edit-mode" value={editor.mode} onChange={mode => patchEditor({ mode })} />
          {editForm ? <>
            <Field label={t('rules.description')}>{id => <input id={id} value={editor.description} data-testid="rules-edit-description" maxLength={500} onChange={event => patchEditor({ description: event.target.value })} />}</Field>
            <Field label={t('rules.body')}>{id => <textarea id={id} value={editor.body} data-testid="rules-edit-body" rows={12} spellCheck={false} className="tools-mono" maxLength={32768} onChange={event => patchEditor({ body: event.target.value })} />}</Field>
          </> : <Field label={t('rules.content')}>{id => <textarea id={id} className="tools-mono" value={editor.content} data-testid="rules-edit-content" rows={14} spellCheck={false} onChange={event => patchEditor({ content: event.target.value })} />}</Field>}
        </fieldset>
          {editorError && <p role="alert" className="ui-err" data-testid="rules-edit-validation">{editorError}</p>}
          <FormActions><button type="button" className="btn" disabled={pending} onClick={() => setEditor(undefined)}>{t('tools.cancel')}</button>
            <button type="submit" className="btn primary" data-testid="rules-edit-save" disabled={locked}>{t('tools.save')}</button></FormActions>
        </form>
      </InPageDialog>}
      {toKnowledge && <InPageDialog title={t('rules.toKnowledgeTitle')} testId="rules-to-knowledge-dialog" onClose={() => setToKnowledge(undefined)} pending={transferring}>
        <form className="ui-form tools-form" noValidate onSubmit={event => { event.preventDefault(); void submitToKnowledge(); }}><fieldset disabled={locked || !!toKnowledge.created}>
          <div className="ui-field-row">
            <Field label={t('knowledge.name')}>{id => <input id={id} value={toKnowledge.name} data-testid="rules-to-knowledge-name" maxLength={40}
              onChange={event => setToKnowledge({ ...toKnowledge, name: event.target.value })} />}</Field>
            <ChoiceField label={t('skills.scope')}><ScopeChoice t={t} label={t('skills.scope')} testId="rules-to-knowledge-scope" value={toKnowledge.scope} blocked={blockedKnowledge}
              onChange={scope => setToKnowledge({ ...toKnowledge, scope })} /></ChoiceField>
          </div>
          <ApplyMode t={t} testId="rules-to-knowledge-mode" value={toKnowledge.mode} onChange={mode => setToKnowledge({ ...toKnowledge, mode })} />
          <Field label={t('knowledge.text')}>{id => <textarea id={id} className="tools-mono" value={toKnowledge.text} data-testid="rules-to-knowledge-text" rows={8} spellCheck={false}
            onChange={event => setToKnowledge({ ...toKnowledge, text: event.target.value })} />}</Field>
          <ChoiceField label={t('rules.transferMode')}>
            <Segmented label={t('rules.transferMode')} value={toKnowledge.transfer} testId="rules-to-knowledge-transfer"
              options={[{ id: 'copy', label: t('rules.transfer.copy') }, { id: 'move', label: t('rules.transfer.move') }]}
              onChange={transfer => setToKnowledge({ ...toKnowledge, transfer })} />
          </ChoiceField>
        </fieldset>
          {transferError && <p role="alert" className="ui-err" data-testid="rules-to-knowledge-error">{transferError}</p>}
          <FormActions><button type="button" className="btn" disabled={transferring} onClick={() => setToKnowledge(undefined)}>{t('tools.cancel')}</button>
            <button type="submit" className="btn primary" data-testid="rules-to-knowledge-submit" disabled={locked || blockedKnowledge?.includes(toKnowledge.scope)}>{t('tools.save')}</button></FormActions>
        </form>
      </InPageDialog>}
      {deleting && <ConfirmDelete t={t} testId="rules-delete-confirm" yesTestId="rules-delete-yes" question={t('rules.deleteQuestion', { name: deleting.name })} locked={locked} pending={pending} onCancel={() => setDeleting(undefined)} onConfirm={() => { void remove(); }} />}
      <Toolbar><SearchBox value={query} onChange={setQuery} testId="rules-search" /></Toolbar>
      {editorError && !editor && <p className="ui-note" role="alert" data-testid="rules-edit-error">{editorError}</p>}
      {controller.errors('rules').map((error, index) => <p className="ui-note" role="alert" key={index}>{error}</p>)}
      {controller.rules.diagnostics.map((message, index) => <p className="ui-note ui-muted" key={'d' + index}>{message}</p>)}
      <div className="tools-narrow" style={{ '--ui-cols-narrow': 'minmax(0, 1fr) max-content auto' } as CSSProperties}>
        <DataTable columns="minmax(0, 1fr) max-content auto" label={t('tools.rules')} testId="rules-table" empty={!rules.length} emptyRows={3}
          head={[t('tcol.name'), <span key="mode" className="tools-mode">{t('knowledge.mode')}</span>, '']}>
          {paged.slice.map(rule => <Row key={`${rule.scope}:${rule.name}`} testId={`rules-row-${rule.scope}-${rule.name}`}>
            <Cell><span className="tools-name-line"><strong>{rule.name}</strong>{scopeBadge(rule.scope)}</span>
              {rule.description && <span className="ui-sub" title={rule.description}>{rule.description}</span>}
              {(rule.note || rule.unreadable) && <span role="note" className="ui-sub ui-warn" title={rule.note || t('tools.unreadable')}>{rule.note || t('tools.unreadable')}</span>}</Cell>
            <Cell className="tools-mode">
              <ApplyMode rule t={t} value={rule.mode} disabled={locked || !rule.hash}
                rowLabel={t('knowledge.modeLabel', { name: `${t(rule.scope === 'project' ? 'skills.kind.project' : 'skills.kind.user')} ${rule.name}` })}
                testId={`rules-mode-${rule.scope}-${rule.name}`} onChange={mode => setMode(rule, mode)} />
            </Cell>
            <Actions>
              {!rule.unreadable && <IconButton icon="edit" label={t('rules.edit')} testId={`rules-edit-${rule.scope}-${rule.name}`} disabled={locked} onClick={() => { void edit(rule); }} />}
              <IconButton icon="trash" tone="danger" label={t('tools.delete')} testId={`rules-delete-${rule.scope}-${rule.name}`} disabled={locked} onClick={() => { setEditor(undefined); setDraft(undefined); setToKnowledge(undefined); setDeleting(rule); }} />
            </Actions>
          </Row>)}
        </DataTable>
      </div>
      <Pager paged={paged} testId="rules-pager" />
    </ViewSection>
  </div>;
}
