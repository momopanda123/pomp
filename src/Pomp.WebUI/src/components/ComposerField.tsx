import { createElement, useCallback, useLayoutEffect, useRef, useState, type ClipboardEvent, type HTMLAttributes, type RefObject } from 'react';
import { createPortal } from 'react-dom';
import { editTextareaDraft, hasInlineChips, type ReferenceDraft, type SelectionRange } from '../referenceDraft';
import { PartnerMentionLabel } from './ChatNames';
import { AttachmentInputElement, type ComposerInputElement } from './AttachmentInputElement';
import { ComposerGhost } from './ComposerGhost';

/** Native undo can restore a removed DOM chip. Its identity comes from the editor, never by matching its filename. */
export function fieldInput(el: ComposerInputElement, base: ReferenceDraft, previous?: SelectionRange) {
  const text = el.value, caret = el.selectionStart, selectionEnd = el.selectionEnd;
  const richDraft = el instanceof AttachmentInputElement ? el.readDraft(editTextareaDraft(base, text, caret, previous)) : undefined;
  return { text, caret, selectionEnd, previous, richDraft };
}

interface Props extends HTMLAttributes<ComposerInputElement> {
  inputRef: RefObject<ComposerInputElement | null>;
  draft: ReferenceDraft;
  editorKey?: number;
  rich?: boolean;
  composing?: boolean;
  hint?: { text: string; at: number; testId?: string };
  disabled?: boolean;
  readOnly?: boolean;
  rows?: number;
  placeholder?: string;
}

/** Plain drafts start in a textarea. Keep its text and directed selection when the first paste promotes it. */
export function ComposerField({ inputRef, draft, editorKey, rich = hasInlineChips(draft), composing = false, hint, disabled, readOnly, rows = 1, placeholder, onPaste, ...attrs }: Props) {
  const [slots, setSlots] = useState<ReturnType<AttachmentInputElement['mentionSlots']>>([]);
  const handover = useRef<(SelectionRange & { direction: HTMLTextAreaElement['selectionDirection']; element: ComposerInputElement; focused: boolean; editorKey?: number }) | null>(null);
  const bind = useCallback((next: ComposerInputElement | null) => {
    const old = inputRef.current;
    if (!next && old) handover.current = { element: old, start: old.selectionStart, end: old.selectionEnd, direction: old.selectionDirection, focused: document.activeElement === old, editorKey };
    else if (next && handover.current?.element === next) handover.current = null;
    inputRef.current = next;
  }, [inputRef, editorKey]);
  useLayoutEffect(() => {
    const el = inputRef.current;
    if (!el) return;
    const previous = handover.current;
    handover.current = null;
    const sameDraft = previous && previous.editorKey === editorKey;
    const promotion = sameDraft && previous.element instanceof HTMLTextAreaElement && el instanceof AttachmentInputElement;
    if (promotion) {
      // Seed the unmodified draft first. Inserting the first chip is then a real undoable
      // replacement, just like subsequent pastes into this native editing host.
      el.textContent = previous.element.value;
      if (previous.focused && !el.disabled) el.focus({ preventScroll: true });
      el.setSelectionRange(previous.start, previous.end, previous.direction);
    }
    if (!composing) {
      if (el instanceof AttachmentInputElement) {
        el.syncDraft(draft);
        if (slots.length || draft.references?.some(span => 'partner' in span)) {
          const next = el.mentionSlots();
          if (next.length !== slots.length || next.some((slot, i) => slot.node !== slots[i]?.node)) setSlots(next);
        }
      } else {
        if (slots.length) setSlots([]);
        if (el.value !== draft.text) {
          const value = draft.text.includes('\r') ? draft.text.replace(/\r\n?/gu, '\n') : draft.text;
          if (el.value !== value) el.value = value;
        }
      }
    }
    if (previous && !promotion) {
      if (previous.focused && !el.disabled) el.focus({ preventScroll: true });
      if (sameDraft) el.setSelectionRange(previous.start, previous.end, previous.direction);
    }
    if (el instanceof AttachmentInputElement) el.showHint(hint?.text ?? '', hint?.at ?? 0);
  }, [inputRef, editorKey, rich, draft, composing, hint?.text, hint?.at]);

  if (rich) return <>{createElement('pomp-attachment-input', {
    ...attrs, key: editorKey, 'data-pomp-composing': composing ? '' : undefined, className: attrs.className ?? 'composer-input', ref: bind, role: attrs.role ?? 'textbox', 'aria-multiline': 'true',
    'aria-expanded': attrs['aria-expanded']?.toString(), 'aria-invalid': attrs['aria-invalid']?.toString(),
    'aria-disabled': disabled ? 'true' : undefined, 'aria-readonly': readOnly ? 'true' : undefined, 'data-placeholder': placeholder,
    contentEditable: !disabled && !readOnly, tabIndex: disabled ? -1 : 0,
    onPaste: (event: ClipboardEvent<AttachmentInputElement>) => {
      onPaste?.(event);
      if (event.defaultPrevented || disabled || readOnly) return;
      // A real plain-text paste already has a native undo boundary. Intervene only when the
      // clipboard can import markup/objects, or a synthetic paste has no browser default.
      if (event.nativeEvent.isTrusted && event.clipboardData.types.length === 1 && event.clipboardData.types[0] === 'text/plain') return;
      event.preventDefault();
      const plain = event.clipboardData.getData('text/plain');
      if (plain) event.currentTarget.ownerDocument.execCommand('insertText', false, plain);
    },
  })}{slots.map(({ node, partner }, index) => createPortal(<PartnerMentionLabel partner={partner} />, node, String(index)))}</>;
  // A controlled value lets React write back an older render between the native preedit and its input event.
  return <><textarea key={editorKey} {...attrs} ref={bind} data-pomp-composing={composing ? '' : undefined} rows={rows} autoComplete="off" disabled={disabled} readOnly={readOnly} placeholder={placeholder} onPaste={onPaste} />
    {(hint?.text || draft.references?.length) ? <ComposerGhost inputRef={inputRef} text={hint ? draft.text.slice(0, hint.at) : draft.text}
      references={draft.references} prediction={hint?.text ?? ''} testId={hint?.testId} /> : null}</>;
}
