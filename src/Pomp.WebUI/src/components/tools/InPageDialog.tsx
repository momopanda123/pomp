import { useEffect, useId, useRef, type ReactNode } from 'react';
import type { ToolsTranslate } from '../../i18n/toolsStrings';
import type { KnowledgeMode } from '../../protocol';
import { measureBytes } from '../../resourceBytes';
import type { ResourceScope, RuleMode } from '../../toolsProtocol';
import { Field, FormActions, Segmented } from '../ui';

// Where the cursor belongs when a dialog opens: text inputs and textareas, not checkboxes or buttons.
const TEXT_FIELD = 'textarea:not(:disabled), input:not(:disabled):is(:not([type]), [type="text"], [type="search"], [type="url"], [type="email"], [type="tel"], [type="number"], [type="password"])';

function focusFirst(panel: HTMLElement | null) {
  const first = (selector: string) => panel?.querySelector<HTMLElement>(selector) ?? undefined;
  const target = first('[data-autofocus]:not(:disabled)') ?? first(TEXT_FIELD) ?? first('select:not(:disabled)') ?? first('input:not(:disabled), button:not(:disabled)');
  target?.focus({ preventScroll: true });
}

/**
 * Inline editing/confirmation, never a browser dialog. Esc and dismissal return focus to the opener.
 * First focus: an explicit `[data-autofocus]` element (a confirmation dialog marks its Cancel button), else the first text field,
 * else a select, else any other enabled control. When the opener is gone (a deleted row) or disabled (nothing left to save), focus goes to the section's
 * `[data-tools-dialog-fallback]` control; `fallback` names which one when the section has several (`data-tools-dialog-fallback="<name>"`).
 */
export function InPageDialog({ title, children, onClose, pending, testId, fallback: group }: {
  title: string; children: ReactNode; onClose: () => void; pending: boolean; testId: string; fallback?: string;
}) {
  const panel = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const opener = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    const fallback = (panel.current?.closest('.view-section') ?? panel.current?.closest('.tools-scroll-body'))?.querySelector<HTMLElement>(group ? `[data-tools-dialog-fallback="${group}"]` : '[data-tools-dialog-fallback]');
    focusFirst(panel.current);
    panel.current?.scrollIntoView({ block: 'nearest' });
    return () => { if (opener?.isConnected && !opener.matches(':disabled')) opener.focus(); else if (fallback?.isConnected) fallback.focus(); };
  }, []);
  // The pressed button is disabled during its request and loses the focus. After a refusal the keyboard must still reach the dialog.
  useEffect(() => { if (!pending && document.activeElement === document.body) focusFirst(panel.current); }, [pending]);
  return <div ref={panel} className="tools-editor" role="dialog" aria-label={title} data-testid={testId} onKeyDown={event => {
    if (event.key === 'Escape' && !event.nativeEvent.isComposing) { event.preventDefault(); event.stopPropagation(); if (!pending) onClose(); }
  }}><h3>{title}</h3>{children}</div>;
}

/** The refusal for a file the host would write over its byte limit; undefined while it fits. */
export function bytesOver(t: ToolsTranslate, text: string, limit: number): string | undefined {
  return measureBytes(text, limit).over ? t('tools.bytesOver') : undefined;
}

/** A labelled group around a control that is not a single input (a segmented choice): the label sits above it like a Field's. */
export function ChoiceField({ label, children }: { label: ReactNode; children: ReactNode }) {
  const id = useId();
  return <div className="ui-field" role="group" aria-labelledby={id}><span id={id} className="tools-field-label">{label}</span>{children}</div>;
}

/** Where a new file goes: this project or every project of the user. */
export function ScopeChoice({ t, label, value, onChange, testId, disabled = false, blocked }: {
  t: ToolsTranslate; label: string; value: ResourceScope; onChange: (scope: ResourceScope) => void; testId: string; disabled?: boolean; blocked?: readonly ResourceScope[];
}) {
  return <Segmented<ResourceScope> label={label} testId={testId} value={value} onChange={onChange} disabled={disabled}
    options={[{ id: 'project', label: t('skills.source.project'), testId: `${testId}-project`, disabled: blocked?.includes('project') },
      { id: 'user', label: t('skills.source.user'), testId: `${testId}-user`, disabled: blocked?.includes('user') }]} />;
}

/** A compact Apply dropdown in a row, or a labelled field in an editor. */
export function ApplyMode(props: { t: ToolsTranslate; testId: string; rowLabel?: string; disabled?: boolean } & (
  | { rule: true; value: RuleMode; onChange: (value: RuleMode) => void }
  | { rule?: false; value: KnowledgeMode; onChange: (value: KnowledgeMode) => void }
)) {
  const { t, rowLabel, value } = props;
  const select = (id?: string) => <select id={id} aria-label={rowLabel} data-testid={props.testId}
    data-mode={rowLabel ? value : undefined} value={value} disabled={props.disabled}
    onChange={event => props.rule ? props.onChange(event.target.value as RuleMode) : props.onChange(event.target.value as KnowledgeMode)}>
    {props.rule && <option value="disabled">{t('rules.mode.disabled')}</option>}
    <option value="pinned">{t('knowledge.mode.pinned')}</option>
    <option value="auto">{t('knowledge.mode.auto')}</option>
    {!props.rule && <option value="manual">{t('knowledge.mode.manual')}</option>}
  </select>;
  return rowLabel ? select() : <Field label={t('knowledge.modeField')}>{select}</Field>;
}

/** The delete question of a list row: Cancel starts focused, the destructive button sits on the right. `children`: lines under the question (a refusal, a guard). */
export function ConfirmDelete({ t, testId, yesTestId, fallback, question, locked, pending, onCancel, onConfirm, children }: {
  t: ToolsTranslate; testId: string; yesTestId: string; fallback?: string; question: string; locked: boolean; pending: boolean; onCancel: () => void; onConfirm: () => void; children?: ReactNode;
}) {
  return <InPageDialog title={t('tools.confirmDelete')} testId={testId} fallback={fallback} onClose={onCancel} pending={pending}>
    <div className="ui-form tools-form"><p className="tools-question">{question}</p>{children}
      <FormActions><button type="button" className="btn" data-autofocus disabled={pending} onClick={onCancel}>{t('tools.cancel')}</button>
        <button type="button" className="btn danger" data-testid={yesTestId} disabled={locked} onClick={onConfirm}>{t('tools.delete')}</button></FormActions></div>
  </InPageDialog>;
}
