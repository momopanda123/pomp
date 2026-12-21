import { mentionHints, referenceName, referenceTitle, validInlineFile, type InlineFile, type MentionHints, type PartnerMention } from '../inlineFileReferences';
import { localeFromHost, makeTranslate } from '../i18n';
import { editTextareaDraft, resolveFilePaste, type ReferenceDraft, type SelectionRange } from '../referenceDraft';
import { plainControls } from './RevealControls';
import { rememberCopiedDraft } from '../copiedMessage';

type Span = NonNullable<ReferenceDraft['references']>[number];
type Attachment = Exclude<Span, { reference: unknown }>;
type Paste = Extract<Attachment, { pasteId: string }>;
type Point = [Node, number];
type Direction = HTMLTextAreaElement['selectionDirection'];
const atom = '\uFFFC';
const chipSelector = '[data-attachment-key]';
const codeHighlight = 'pomp-draft-code';
const lf = (text: string) => text.replace(/\r\n?/gu, '\n');
const isAttachment = (span: Span): span is Attachment => !('reference' in span);
const isBlock = (node: Node | null) => node?.nodeName === 'DIV' || node?.nodeName === 'P';
const translations = { ko: makeTranslate('ko'), en: makeTranslate('en') };

/** A single index for value, DOM selection and Range geometry. Chromium may split text into
 * several nodes, create a div for Enter, and end an empty visual line with a placeholder br. */
class EditorText {
  readonly value: string;
  readonly chips: { start: number; element: HTMLElement }[] = [];
  private readonly offsets = new WeakMap<Node, number | number[]>();
  private readonly crlfs = new WeakMap<Node, number[]>();
  private readonly pieces: { start: number; end: number; from: Point; to: Point }[] = [];
  private readonly root: HTMLElement;

  constructor(root: HTMLElement) {
    this.root = root;
    const chunks: string[] = [];
    let length = 0;
    const add = (text: string, from: Point, to: Point) => {
      if (!text.length) return;
      this.pieces.push({ start: length, end: length + text.length, from, to });
      chunks.push(text); length += text.length;
    };
    const visit = (parent: Node) => {
      const bounds = [length];
      this.offsets.set(parent, bounds);
      let i = 0;
      for (let n = parent.firstChild; n; n = n.nextSibling, i++) {
        const prev = n.previousSibling;
        if (prev && (isBlock(prev) || isBlock(n))) {
          // The two sides of an implicit LF must be distinct selectable DOM positions.
          add('\n', isBlock(prev) ? [prev, prev.childNodes.length] : [parent, i], isBlock(n) ? [n, 0] : [parent, i]);
          if (!isBlock(n)) bounds[i] = length;
        }
        if (n.nodeType === Node.TEXT_NODE) {
          this.offsets.set(n, length);
          const text = (n as Text).data;
          if (text.includes('\r')) {
            this.crlfs.set(n, Array.from(text.matchAll(/\r\n/gu), m => m.index + 1));
            add(lf(text), [n, 0], [n, text.length]);
          } else add(text, [n, 0], [n, text.length]);
        } else if (n instanceof HTMLElement && n.matches(chipSelector)) {
          this.chips.push({ start: length, element: n });
          add(atom, [parent, i], [parent, i + 1]);
        } else if (n.nodeName === 'BR') {
          this.offsets.set(n, length);
          if (n.nextSibling) add('\n', [parent, i], [parent, i + 1]);
        } else if (n.nodeType === Node.ELEMENT_NODE) visit(n);
        bounds.push(length);
      }
    };
    visit(root);
    this.value = chunks.join('');
  }

  offset(node: Node, index: number, includeChip = false): number {
    const offsets = this.offsets.get(node);
    if (typeof offsets === 'number') {
      let at = offsets + index;
      for (const removed of this.crlfs.get(node) ?? []) { if (removed >= index) break; at--; }
      return at;
    }
    if (offsets) return offsets[Math.min(index, offsets.length - 1)]!;
    // In a noneditable child (e.g. keyboard focus on its button), there is no interior caret.
    const element = node.nodeType === Node.ELEMENT_NODE ? node as Element : node.parentElement;
    const chip = element?.closest(chipSelector);
    const atom = this.chips.find(item => item.element === chip);
    return atom ? atom.start + Number(includeChip) : 0;
  }

  point(index: number): Point {
    const at = Math.max(0, Math.min(this.value.length, index));
    let low = 0, high = this.pieces.length;
    while (low < high) {
      const mid = (low + high) >>> 1;
      if (this.pieces[mid]!.end < at) low = mid + 1; else high = mid;
    }
    const piece = this.pieces[low];
    if (!piece) return [this.root, 0];
    if (at === piece.end) return piece.to;
    if (piece.from[0].nodeType === Node.TEXT_NODE) {
      let raw = at - piece.start;
      for (const removed of this.crlfs.get(piece.from[0]) ?? []) { if (removed > raw) break; raw++; }
      return [piece.from[0], raw];
    }
    return piece.from;
  }

  range(start: number, end: number): Range {
    const result = this.root.ownerDocument.createRange();
    result.setStart(...this.point(start)); result.setEnd(...this.point(end));
    return result;
  }
}

function sameAttachment(a: Attachment, b: Attachment): boolean {
  return 'file' in a ? 'file' in b && a.mention === b.mention && (a.file === b.file ||
    a.file.path === b.file.path && a.file.fullPath === b.file.fullPath && a.file.projectPath === b.file.projectPath &&
    a.file.symbol === b.file.symbol && a.file.column === b.file.column && a.file.line === b.file.line && a.file.kind === b.file.kind)
    : 'partner' in a ? 'partner' in b && a.partner.kind === b.partner.kind && a.partner.id === b.partner.id
    : 'pasteId' in b && a.pasteId === b.pasteId;
}

function icon(doc: Document, image: boolean): SVGSVGElement {
  const ns = 'http://www.w3.org/2000/svg';
  const svg = doc.createElementNS(ns, 'svg');
  svg.setAttribute('viewBox', '0 0 24 24'); svg.setAttribute('aria-hidden', 'true');
  const path = doc.createElementNS(ns, 'path');
  path.setAttribute('d', image ? 'M4 3h16q1 0 1 1v16q0 1-1 1H4q-1 0-1-1V4q0-1 1-1z M3 18l6-6 4 4 3-3 5 5 M9 8a1 1 0 1 0-2 0 1 1 0 0 0 2 0z'
    : 'M14 3H6a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V9z M14 3v6h6');
  svg.append(path); return svg;
}

// Node-side consumers can import composer modules without manufacturing a fake browser DOM.
const BrowserElement = typeof HTMLElement === 'undefined' ? null! : HTMLElement;
export class AttachmentInputElement extends BrowserElement {
  // Keys survive Chromium native undo, which can reinsert a clone rather than the original node.
  // Only our renderer creates them; plain-text paste and blocked native drops cannot import HTML.
  private readonly attachments = new Map<string, Attachment>();
  private readonly keys = new WeakMap<object, string>();
  private cachedText?: EditorText;
  private readonly mutations = new MutationObserver(() => { this.cachedText = undefined; });
  private selection: SelectionRange & { direction: Direction } = { start: 0, end: 0, direction: 'none' };
  private restoreOnFocus = false;
  private composing = false;
  private renderedSpans?: ReferenceDraft['references'];
  private hints?: MentionHints;
  private insertingFragment = false;
  private moveOrHistory = false;
  private cancelDrag?: () => void;
  private readonly highlighted: Range[] = [];
  private hintAt = 0;
  private hintResize?: ResizeObserver;

  constructor() {
    super();
    this.addEventListener('compositionstart', () => { this.cancelDrag?.(); this.composing = true; });
    this.addEventListener('compositionend', () => { this.composing = false; });
    this.addEventListener('blur', () => { this.cancelDrag?.(); this.composing = false; this.rememberSelection(); });
    this.addEventListener('focus', () => {
      if (this.restoreOnFocus) this.setSelectionRange(this.selection.start, this.selection.end, this.selection.direction);
    });
    // Snapshot before the browser changes the selection on mousedown. A click that ends a
    // block selection places a caret; only a click from an existing caret selects a chip.
    let press: { x: number; y: number; chip: Element | null; hadRange: boolean; dragged: boolean } | undefined;
    this.addEventListener('pointerdown', event => {
      press = undefined;
      if (event.button !== 0 || !(event.target instanceof Element)) return;
      const chip = event.target.closest(chipSelector), sel = this.ownerDocument.getSelection();
      const hadRange = !!sel?.rangeCount && !sel.isCollapsed && this.contains(sel.getRangeAt(0).commonAncestorContainer);
      if (!chip && !hadRange) return;
      press = { x: event.clientX, y: event.clientY, chip, hadRange, dragged: false };
      if (chip instanceof HTMLElement && chip.hasAttribute('data-movable') && !event.target.closest('button') &&
          event.isPrimary && !event.shiftKey && !event.ctrlKey && !event.metaKey && !event.altKey &&
          !this.disabled && !this.readOnly && !this.composing) {
        // Don't start Chromium's text/HTML drag. Only this editor can move its own file.
        event.preventDefault();
        this.focus({ preventScroll: true });
        this.trackFile(event, chip, press);
      }
    });
    this.addEventListener('pointermove', event => {
      if (press && event.buttons === 1 && (Math.abs(event.clientX - press.x) > 3 || Math.abs(event.clientY - press.y) > 3)) press.dragged = true;
    });
    this.addEventListener('pointercancel', () => { press = undefined; this.cancelDrag?.(); });
    this.addEventListener('mousedown', event => {
      // An explicit remove action should retain the editor's focus (and native undo owner).
      if (event.button === 0 && event.target instanceof Element && event.target.closest(`${chipSelector} button`)) event.preventDefault();
    });
    this.addEventListener('click', event => {
      const down = press;
      press = undefined;
      if (!(event.target instanceof Element) || this.disabled || event.button !== 0 || event.shiftKey || event.ctrlKey || event.metaKey || event.altKey) return;
      const chip = event.target.closest<HTMLElement>(chipSelector);
      if (down?.dragged) return;
      if (event.detail === 1 && down?.hadRange && !event.target.closest('button')) {
        this.placeCaretAt(event, chip);
        return;
      }
      if (!chip || (event.detail && down?.chip !== chip)) return;
      this.focus({ preventScroll: true });
      const range = this.ownerDocument.createRange(); range.selectNode(chip);
      const sel = this.ownerDocument.getSelection();
      sel?.removeAllRanges(); sel?.addRange(range);
      if (event.target.closest('button') && !this.readOnly) this.ownerDocument.execCommand('delete');
    });
    // A button's Enter/Space activates it, not the composer's Send shortcut.
    this.addEventListener('keydown', event => {
      if (event.key === 'Escape' && this.cancelDrag) {
        event.preventDefault(); event.stopPropagation(); this.cancelDrag(); return;
      }
      if (event.target instanceof HTMLButtonElement && (event.key === 'Enter' || event.key === ' ')) event.stopPropagation();
      if (event.target !== this || this.composing || event.isComposing || event.keyCode === 229 || this.readOnly || this.disabled || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
      if (event.key !== 'Backspace' && event.key !== 'Delete') return;
      const start = this.selectionStart;
      if (start !== this.selectionEnd) return;
      const neighbor = event.key === 'Backspace' ? start - 1 : start;
      // Some Chromium caret positions first select a noneditable sibling instead of erasing it.
      // Give the browser the exact node range and let its normal deletion/undo transaction run.
      const chip = this.index.chips.find(item => item.start === neighbor);
      if (chip) {
        const range = this.ownerDocument.createRange(); range.selectNode(chip.element);
        const sel = this.ownerDocument.getSelection(); sel?.removeAllRanges(); sel?.addRange(range);
      }
    });
    this.addEventListener('input', event => {
      // A reducer-owned insertion already has its draft. Do not dispatch a second, native edit.
      if (this.insertingFragment) { event.stopPropagation(); return; }
      const type = (event as InputEvent).inputType;
      this.moveOrHistory = type === 'insertFromDrop' || type === 'historyUndo' || type === 'historyRedo';
      if (type !== 'historyUndo' && type !== 'historyRedo') return;
      // Chromium may replay a reservation from the initial paste. Apply a completed result;
      // an outstanding read must retain its request ID so it can finish after Redo.
      const sel = this.ownerDocument.getSelection();
      const redoCaret = type === 'historyRedo' && sel?.isCollapsed ? this.selectionStart : -1;
      let after: HTMLElement | undefined;
      for (const { element, start } of this.index.chips) {
        const old = this.attachments.get(element.dataset.attachmentKey!);
        if (!old || this.renderedSpans?.some(s => s.start === start && isAttachment(s) && sameAttachment(s, old))) continue;
        if (redoCaret === start) after = element; // Blink can restore the insertion caret *before* its noneditable node.
        if ('pasteId' in old && old.files !== undefined) this.settlePaste(element, old);
      }
      if (after && sel) {
        const range = this.ownerDocument.createRange(); range.setStartAfter(after); range.collapse(true);
        sel.removeAllRanges(); sel.addRange(range);
      }
    });
    this.addEventListener('copy', this.copySelection);
    this.addEventListener('cut', this.copySelection);
    this.addEventListener('drop', event => { event.preventDefault(); }); // The app owns file drops. Never import a dragged DOM fragment.
    this.addEventListener('beforeinput', event => {
      // Blink resolves IME offsets through a noneditable chip's label. Remove a selected atom
      // with the native editing command first, so preedit starts in the editable parent.
      if (event.inputType === 'insertCompositionText' && this.composing && !this.readOnly) {
        const sel = this.ownerDocument.getSelection();
        if (sel?.rangeCount && !sel.isCollapsed) {
          const range = sel.getRangeAt(0);
          if (this.index.chips.some(chip => range.intersectsNode(chip.element))) this.ownerDocument.execCommand('delete');
        }
      }
      if (event.inputType.startsWith('format') || event.inputType === 'insertOrderedList' || event.inputType === 'insertUnorderedList') event.preventDefault();
    });
  }

  private caretAt(event: { clientX: number; clientY: number }, chip: Element | null) {
    const doc = this.ownerDocument;
    const hit = chip ? doc.createRange() : doc.caretRangeFromPoint(event.clientX, event.clientY);
    if (!hit) return;
    const node = hit.startContainer;
    const atom = chip ?? (node instanceof Element ? node : node.parentElement)?.closest(chipSelector);
    if (atom && this.contains(atom)) {
      // Attachment labels aren't editable. Pick the nearer insertion boundary, not the label.
      const box = atom.getBoundingClientRect();
      const after = (event.clientX >= box.left + box.width / 2) !== (getComputedStyle(atom).direction === 'rtl');
      if (after) hit.setStartAfter(atom); else hit.setStartBefore(atom);
    } else if (!this.contains(node)) return;
    return hit;
  }

  placeCaretAt(event: { clientX: number; clientY: number }, chip: Element | null = null) {
    const hit = this.caretAt(event, chip);
    if (!hit) return;
    this.focus({ preventScroll: true });
    this.ownerDocument.getSelection()?.collapse(hit.startContainer, hit.startOffset);
  }

  private trackFile(down: PointerEvent, chip: HTMLElement, press: { dragged: boolean }) {
    const id = down.pointerId;
    const target = (event: PointerEvent) => {
      const el = this.ownerDocument.elementFromPoint(event.clientX, event.clientY);
      if (!el || !this.contains(el)) return;
      const hit = this.caretAt(event, el.closest(chipSelector));
      if (!hit) return;
      const at = this.index.offset(hit.startContainer, hit.startOffset);
      // A highlighted code snapshot, like a chip, must stay intact.
      const label = this.renderedSpans?.find(s => 'reference' in s && s.start < at && at < s.end);
      return label ? (at - label.start < label.end - at ? label.start : label.end) : at;
    };
    let scrollFrame = 0;
    const preview = (event: PointerEvent) => {
      if (event.pointerId !== id || !press.dragged) return;
      cancelAnimationFrame(scrollFrame);
      const at = target(event);
      if (at === undefined) { delete this.dataset.dropCaret; return; }
      const box = this.getBoundingClientRect();
      const dy = event.clientY < box.top + 10 ? -5 : event.clientY > box.bottom - 10 ? 5 : 0;
      if (dy && (dy < 0 ? this.scrollTop > 0 : this.scrollTop + this.clientHeight < this.scrollHeight)) {
        scrollFrame = requestAnimationFrame(() => { this.scrollTop += dy; preview(event); });
      }
      const { left, top, height } = this.caretBox(at);
      this.style.setProperty('--drop-left', `${left}px`);
      this.style.setProperty('--drop-top', `${top}px`);
      this.style.setProperty('--drop-height', `${height}px`);
      this.dataset.dropCaret = '';
    };
    const finish = () => {
      cancelAnimationFrame(scrollFrame);
      delete this.dataset.dropCaret;
      this.cancelDrag = undefined;
      this.removeEventListener('pointermove', preview);
      this.removeEventListener('pointerup', drop);
      this.removeEventListener('lostpointercapture', finish);
      if (chip.hasPointerCapture(id)) chip.releasePointerCapture(id);
    };
    const drop = (event: PointerEvent) => {
      if (event.pointerId !== id) return;
      finish();
      if (!press.dragged || this.disabled || this.readOnly || this.composing) return;
      const at = target(event);
      if (at !== undefined) this.moveFile(chip, at);
    };
    chip.setPointerCapture(id);
    this.cancelDrag = finish;
    this.addEventListener('pointermove', preview);
    this.addEventListener('pointerup', drop);
    this.addEventListener('lostpointercapture', finish);
  }

  private moveFile(chip: HTMLElement, at: number) {
    const source = this.index.chips.find(item => item.element === chip);
    const file = this.attachments.get(chip.dataset.attachmentKey!);
    if (!source || !file || !('file' in file)) return;
    const from = source.start;
    if (at === from || at === from + 1) { this.setSelectionRange(at, at); return; }
    // Replace just the traversed interval in one native edit, so Ctrl+Z cannot leave
    // a duplicate or a missing file. Neither the clipboard nor the host is involved.
    const forward = from < at;
    const middle = this.fragment(this.value, this.renderedSpans!, forward ? from + 1 : at, forward ? at : from);
    if (forward) middle.append(this.makeChip(file)); else middle.prepend(this.makeChip(file));
    this.setSelectionRange(Math.min(from, at), Math.max(from + 1, at));
    if (!this.insertFragment(middle)) return;
    const caret = forward ? at : at + 1;
    this.setSelectionRange(caret, caret);
    this.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'insertFromDrop' }));
  }

  private insertFragment(fragment: DocumentFragment): boolean {
    const container = this.ownerDocument.createElement('div');
    container.append(fragment);
    this.insertingFragment = true;
    try { return this.ownerDocument.execCommand('insertHTML', false, container.innerHTML); }
    finally { this.insertingFragment = false; }
  }

  connectedCallback() {
    this.cachedText = undefined;
    this.mutations.observe(this, { childList: true, subtree: true, characterData: true });
    this.ownerDocument.addEventListener('selectionchange', this.rememberSelection);
  }

  disconnectedCallback() {
    this.cancelDrag?.();
    this.ownerDocument.removeEventListener('selectionchange', this.rememberSelection);
    this.mutations.disconnect(); this.hintResize?.disconnect(); this.hintResize = undefined;
    this.clearHighlights();
  }

  get readOnly(): boolean { return this.getAttribute('aria-readonly') === 'true'; }
  get disabled(): boolean { return this.getAttribute('aria-disabled') === 'true'; }
  private get index(): EditorText {
    if (this.mutations.takeRecords().length) this.cachedText = undefined;
    return this.cachedText ??= new EditorText(this);
  }
  get value(): string { return this.index.value; }

  private rememberSelection = () => {
    const sel = this.ownerDocument.getSelection();
    if (this.restoreOnFocus || !sel?.rangeCount) return;
    const r = sel.getRangeAt(0);
    if (!this.contains(r.commonAncestorContainer)) return;
    this.selection = {
      start: this.index.offset(r.startContainer, r.startOffset), end: this.index.offset(r.endContainer, r.endOffset, !sel.isCollapsed),
      direction: sel.isCollapsed ? 'none' : sel.anchorNode === r.endContainer && sel.anchorOffset === r.endOffset ? 'backward' : 'forward',
    };
  };
  get selectionStart(): number { this.rememberSelection(); return this.selection.start; }
  get selectionEnd(): number { this.rememberSelection(); return this.selection.end; }
  get selectionDirection(): Direction { this.rememberSelection(); return this.selection.direction; }
  setSelectionRange(start: number, end: number, direction: Direction = 'none') {
    const max = this.value.length;
    end = Math.max(0, Math.min(max, end)); start = Math.max(0, Math.min(end, start));
    this.selection = { start, end, direction };
    this.restoreOnFocus = this.ownerDocument.activeElement !== this;
    if (this.restoreOnFocus) return;
    const a = this.index.point(start), b = this.index.point(end);
    if (direction === 'backward') this.ownerDocument.getSelection()?.setBaseAndExtent(...b, ...a);
    else this.ownerDocument.getSelection()?.setBaseAndExtent(...a, ...b);
  }

  private copySelection = (event: ClipboardEvent) => {
    const selection = this.ownerDocument.getSelection();
    if (!selection?.rangeCount || selection.isCollapsed || !this.contains(selection.getRangeAt(0).commonAncestorContainer)) return;
    const start = this.selectionStart, end = this.selectionEnd;
    if (start === end || !event.clipboardData) return;
    const { chips, value } = this.index;
    const chunks: string[] = [];
    let at = start;
    for (const { start: i, element } of chips) {
      if (i < start) continue;
      if (i >= end) break;
      const span = this.attachments.get(element.dataset.attachmentKey!);
      chunks.push(value.slice(at, i), span && 'partner' in span ? `@${span.partner.id}` : span && 'file' in span ? span.mention ?? span.file.path : ''); at = i + 1;
    }
    chunks.push(value.slice(at, end));
    const plain = chunks.join('');
    event.preventDefault(); event.clipboardData.setData('text/plain', plain);
    rememberCopiedDraft(event.clipboardData, plain, { text: value, references: this.renderedSpans }, start, end);
    if (event.type === 'cut' && !this.disabled && !this.readOnly) {
      // A drag ending on a label can expose an interior DOM endpoint. Delete the same
      // whole atoms we put on the clipboard, not a portion of a noneditable label.
      const range = selection.getRangeAt(0);
      if (chips.some(({ element }) => element.contains(range.startContainer) || element.contains(range.endContainer))) {
        this.setSelectionRange(start, end, this.selectionDirection);
      }
      this.ownerDocument.execCommand('delete');
    }
  };

  private fragment(text: string, files: readonly Span[], start = 0, end = text.length): DocumentFragment {
    const fragment = this.ownerDocument.createDocumentFragment();
    let at = start;
    for (const file of files) {
      if (file.start < start || !isAttachment(file)) continue;
      if (file.start >= end) break;
      if (at < file.start) fragment.append(lf(text.slice(at, file.start)));
      fragment.append(this.makeChip(file)); at = file.end;
    }
    if (at < end) fragment.append(lf(text.slice(at, end)));
    return fragment;
  }

  /** While a paste is undone its chip only exists in Chromium's undo history, not in the
   * reducer's draft. Keep its one reply without putting the file back into the user's text. */
  rememberPasteResult(requestId: string, files: readonly InlineFile[]) {
    for (const [key, span] of this.attachments) {
      if ('pasteId' in span && span.pasteId === requestId && span.files === undefined) {
        this.attachments.set(key, { ...span, files: Array.isArray(files) ? files.filter(validInlineFile) : [] });
        return;
      }
    }
  }

  private settlePaste(node: HTMLElement, span: Paste) {
    if (span.files?.length === 1) {
      this.makeChip({ file: span.files[0]!, start: span.start, end: span.end }, node);
      return;
    }
    // Keep the inserted node itself in the native history: undo removes the whole paste,
    // including a multi-file reply. Its individual children are still independently editable.
    const replacement = span.files ? resolveFilePaste({ text: atom }, { ...span, start: 0, end: 1, files: span.files }) : span.original;
    for (const name of node.getAttributeNames()) node.removeAttribute(name);
    node.replaceChildren(this.fragment(replacement.text, replacement.references ?? []));
  }

  private makeChip(span: Attachment, node = this.ownerDocument.createElement('span')): HTMLElement {
    const doc = this.ownerDocument;
    node.contentEditable = 'false';
    node.toggleAttribute('data-movable', 'file' in span);
    node.dataset.testid = 'partner' in span ? 'draft-mention-chip' : 'draft-file-chip';
    node.className = `draft-chip ${node.dataset.testid}`;
    const identity = 'file' in span ? span.file : 'partner' in span ? span.partner : span.original;
    const key = this.keys.get(identity) ?? String(this.attachments.size + 1);
    this.keys.set(identity, key);
    node.dataset.attachmentKey = key; this.attachments.set(key, span);
    const t = translations[localeFromHost(doc.documentElement.lang)];
    const remove = doc.createElement('button'); remove.type = 'button'; remove.textContent = '×';
    remove.disabled = this.disabled || this.readOnly;
    if ('partner' in span) {
      node.title = `@${span.partner.id}`;
      remove.setAttribute('aria-label', t('composer.removeMention', { name: node.title }));
      const label = doc.createElement('span'); label.className = 'partner-mention-label';
      node.replaceChildren(label, remove);
      return node;
    }
    const name = 'file' in span ? plainControls(this.hints?.get(span.file)?.name ?? referenceName(span.file)) : t('composer.filesLoading');
    node.title = 'file' in span ? plainControls(referenceTitle(span.file)) : name;
    const label = doc.createElement('span'); label.className = 'editor-context-name'; label.textContent = name;
    remove.setAttribute('aria-label', t('composer.removeFile', { name: node.title }));
    node.replaceChildren(icon(doc, /\.(?:avif|bmp|gif|heic|ico|jpe?g|png|svg|tiff?|webp)$/iu.test(name)), label, remove);
    return node;
  }

  static get observedAttributes(): string[] { return ['aria-readonly', 'aria-disabled']; }
  attributeChangedCallback() {
    if (this.disabled || this.readOnly) this.cancelDrag?.();
    for (const button of this.querySelectorAll<HTMLButtonElement>('.draft-chip > button')) button.disabled = this.disabled || this.readOnly;
  }

  /** The browser owns the atomic wrapper and its undo history. React owns only the avatar and title inside. */
  mentionSlots(): { node: Element; partner: PartnerMention }[] {
    const slots: { node: Element; partner: PartnerMention }[] = [];
    for (const { element } of this.index.chips) {
      const span = this.attachments.get(element.dataset.attachmentKey!);
      if (span && 'partner' in span) slots.push({ node: element.firstElementChild!, partner: span.partner });
    }
    return slots;
  }

  /** Keep the reducer's code spans; DOM atoms, not identical marker characters, identify files.
   * In particular historyUndo can reinsert an attachment which is absent from the baseline. */
  readDraft(base: ReferenceDraft, caret: number, selection?: SelectionRange): ReferenceDraft {
    const baseline = editTextareaDraft(base, this.value, caret, selection);
    const previous = baseline.references ?? [];
    const files = previous.filter(isAttachment);
    let changed = false;
    const actual: Attachment[] = [];
    for (const { element, start } of this.index.chips) {
      const span = this.attachments.get(element.dataset.attachmentKey!);
      if (!span) continue;
      const prior = files[actual.length];
      if (prior && prior.start === start && sameAttachment(prior, span)) actual.push(prior);
      else { changed = true; actual.push({ ...span, start, end: start + 1 }); }
    }
    if (!changed && files.length === actual.length) return baseline;
    let code = previous.filter(s => !isAttachment(s));
    // The ordinary text diff treats a move as a replacement. Prove that only one
    // atom crossed the intervening text before carrying its code snapshots along.
    if (this.moveOrHistory && this.renderedSpans?.some(s => 'reference' in s)) {
      const old = lf(base.text), next = this.value;
      if (old.length === next.length && old !== next) {
        let a = 0, b = old.length;
        while (old[a] === next[a]) a++;
        while (old[b - 1] === next[b - 1]) b--;
        const delta = old[a] === atom && next[b - 1] === atom && old.slice(a + 1, b) === next.slice(a, b - 1) ? -1
          : next[a] === atom && old[b - 1] === atom && next.slice(a + 1, b) === old.slice(a, b - 1) ? 1 : 0;
        if (delta) code = this.renderedSpans.filter(s => 'reference' in s).map(s =>
          a <= s.start && s.end <= b ? { ...s, start: s.start + delta, end: s.end + delta } : s);
      }
    }
    const references = [...code, ...actual].sort((a, b) => a.start - b.start);
    return { ...baseline, references: references.length ? references : undefined };
  }

  syncDraft(draft: ReferenceDraft) {
    if (this.composing) return;
    const text = lf(draft.text);
    let spans = draft.references ?? [];
    if (text.length !== draft.text.length) {
      const crlfs = draft.text.matchAll(/\r\n/gu);
      let next = crlfs.next(), removed = 0;
      const position = (at: number) => {
        while (!next.done && next.value.index + 1 < at) { removed++; next = crlfs.next(); }
        return at - removed;
      };
      spans = spans.map(s => ({ ...s, start: position(s.start), end: position(s.end) }));
    }
    const desired = spans.filter(isAttachment);
    const previousHints = this.hints, previous = this.renderedSpans;
    if (!previous || previous.length !== spans.length || previous !== spans && spans.some((span, i) => {
      const old = previous[i]!;
      return 'mention' in span ? !('mention' in old) || span.file !== old.file : 'mention' in old;
    })) this.hints = mentionHints(desired, span => 'mention' in span ? span.file : undefined);
    if (this.renderedSpans?.some(s => 'pasteId' in s)) {
      for (const { element } of this.index.chips) {
        const old = this.attachments.get(element.dataset.attachmentKey!);
        if (old && 'pasteId' in old && old.files && !desired.some(s => 'pasteId' in s && s.pasteId === old.pasteId)) this.settlePaste(element, old);
      }
    }
    if (this.ownerDocument.activeElement === this && desired.some(s =>
      'pasteId' in s && !this.renderedSpans?.some(old => 'pasteId' in old && old.pasteId === s.pasteId) &&
      !this.index.chips.some(({ element }) => { const old = this.attachments.get(element.dataset.attachmentKey!); return old && 'pasteId' in old && old.pasteId === s.pasteId; }))) {
      const before = this.value, start = this.selectionStart, end = this.selectionEnd;
      const after = text.length - (before.length - end);
      if (after > start && text.startsWith(before.slice(0, start)) && text.endsWith(before.slice(end))) {
        // Only our generated fragment is serialized, never clipboard HTML. A native insertion
        // keeps the replaced text, the selected range and surrounding edit history undoable.
        this.insertFragment(this.fragment(text, desired, start, after));
      }
    }
    this.renderedSpans = spans;
    const { chips } = this.index;
    if (this.value !== text || desired.length !== chips.length || desired.some((s, i) => s.start !== chips[i]!.start)) {
      // Preserve the native range for caret-based inserts. Composer moves it after a committed editor append.
      const start = this.selectionStart, end = this.selectionEnd, direction = this.selectionDirection;
      this.replaceChildren(this.fragment(text, desired)); this.cachedText = undefined;
      this.setSelectionRange(start, end, direction);
    } else {
      // A paste reservation can resolve without changing even one UTF-16 unit. Update the
      // noneditable atom without replacing the browser's surrounding text/selection/undo nodes.
      for (let i = 0; i < chips.length; i++) {
        const node = chips[i]!.element, s = desired[i]!, key = node.dataset.attachmentKey!;
        const old = this.attachments.get(key);
        if (old && sameAttachment(old, s) && !('file' in old && 'file' in s && previousHints?.get(old.file)?.name !== this.hints?.get(s.file)?.name)) {
          if (!('pasteId' in old && old.files !== undefined && 'pasteId' in s && s.files === undefined)) this.attachments.set(key, s);
          continue;
        }
        this.makeChip(s, node);
      }
    }
    this.clearHighlights();
    if (typeof Highlight !== 'undefined' && typeof CSS !== 'undefined' && CSS.highlights) {
      for (const s of spans) if ('reference' in s) this.highlighted.push(this.index.range(s.start, s.end));
      if (this.highlighted.length) {
        let marks = CSS.highlights.get(codeHighlight);
        if (!marks) { marks = new Highlight(); CSS.highlights.set(codeHighlight, marks); }
        for (const range of this.highlighted) marks.add(range);
      }
    }
  }

  private clearHighlights() {
    if (!this.highlighted.length) return;
    const marks = CSS.highlights.get(codeHighlight);
    for (const range of this.highlighted) marks?.delete(range);
    this.highlighted.length = 0;
    if (!marks?.size) CSS.highlights.delete(codeHighlight);
  }

  /** Paint a CSS-only suggestion. No ghost DOM enters native selection, text, or the clipboard. */
  showHint(text: string, at: number) {
    this.hintAt = at;
    if (!text) {
      delete this.dataset.completionHint; this.hintResize?.disconnect(); this.hintResize = undefined; return;
    }
    this.dataset.completionHint = text; this.positionHint();
    if (!this.hintResize) { this.hintResize = new ResizeObserver(() => this.positionHint()); this.hintResize.observe(this); }
  }

  private caretBox(at: number) {
    const index = this.index;
    const range = index.range(at, at);
    let rect = range.getClientRects()[0], x = rect?.left;
    if (!rect && (at || index.value.length)) {
      const adjacentChip = index.chips.find(c => c.start === (at ? at - 1 : 0));
      if (adjacentChip) rect = adjacentChip.element.getBoundingClientRect();
      else {
        const char = index.range(at ? at - 1 : 0, at ? at : 1).getClientRects();
        rect = char[at ? char.length - 1 : 0];
      }
      x = at ? rect?.right : rect?.left;
      if (at && index.value[at - 1] === '\n' && range.startContainer instanceof HTMLElement) {
        rect = range.startContainer.getBoundingClientRect(); x = rect.left;
      }
    }
    const box = this.getBoundingClientRect();
    return {
      left: x === undefined ? 8 : x - box.left - this.clientLeft + this.scrollLeft,
      top: rect ? rect.top - box.top - this.clientTop + this.scrollTop : 4,
      height: rect?.height || parseFloat(getComputedStyle(this).lineHeight),
    };
  }

  private positionHint() {
    const { left, top } = this.caretBox(Math.min(this.value.length, Math.max(0, this.hintAt)));
    this.style.setProperty('--hint-left', `${left}px`);
    this.style.setProperty('--hint-top', `${top}px`);
    this.style.setProperty('--hint-height', `${Math.max(0, this.clientHeight + this.scrollTop - top)}px`);
  }
}

export type ComposerInputElement = HTMLTextAreaElement | AttachmentInputElement;
if (typeof customElements !== 'undefined' && !customElements.get('pomp-attachment-input')) {
  customElements.define('pomp-attachment-input', AttachmentInputElement);
}
