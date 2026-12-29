import { encodeCodeReference, type CodeReference } from './codeReferences';
import { encodeInlineFile, mentionSelectionToken, mentionText, splitUserReferences, validInlineFile, type InlineFile, type PartnerMention } from './inlineFileReferences';
import type { WorkspaceFile } from './protocol';

export interface SelectionRange { start: number; end: number }
// Only an @ selection has a mention token. Every file span has a matching basket row (applyReferenceEdit).
type ReferenceSpan = SelectionRange & ({ reference: CodeReference } | { file: WorkspaceFile; mention?: string } | { partner: PartnerMention } |
  { pasteId: string; original: ReferenceDraft; files?: readonly InlineFile[] });
export interface ReferenceDraft { text: string; references?: readonly ReferenceSpan[] }
/** `fragment`: text with its own references, inserted as it is (a message copied from the chat). */
export type PendingReference = CodeReference | { pasteId: string; files?: readonly InlineFile[] } | { fragment: ReferenceDraft };

/** Labels are only the display: two identical labels can stand for different editor snapshots. */
function label(ref: CodeReference): string {
  const file = ref.path.split(/[\\/]/u).at(-1) || ref.path;
  return `⟦${file}:L${ref.startLine}${ref.endLine === ref.startLine ? '' : `-L${ref.endLine}`}⟧`;
}

// Draft offsets are UTF-16 offsets. One object replacement character is one editable atom;
// its span metadata, never the character or display name, determines what is sent.
const ATOM = '\uFFFC';

/** A combined picker selection is one insertion. File mentions mirror the basket, while
 * snapshots keep their exact captured text. No separate sorting on send or recovery. */
export function mixedReferenceDraft(order: string, files: WorkspaceFile[], code: CodeReference[]): ReferenceDraft | undefined {
  if (!files.length || !code.length || order.length !== files.length + code.length) return;
  let text = '', f = 0, c = 0;
  const references: ReferenceSpan[] = [];
  for (const kind of order) {
    const start = text.length;
    if (kind === 'f' && f < files.length) {
      const file = files[f++]!;
      text += ATOM;
      references.push({ start, end: text.length, file, mention: mentionSelectionToken(file) });
    } else if (kind === 'c' && c < code.length) {
      const reference = code[c++]!;
      text += label(reference);
      references.push({ start, end: text.length, reference });
    } else return;
  }
  return { text, references };
}

/** Both the native insert button and clipboard paste use exactly the visible absolute paths. */
export function pathReferences(paths: string[]): PendingReference | undefined {
  if (!Array.isArray(paths) || !paths.length) return undefined;
  const references: ReferenceSpan[] = [];
  for (const path of paths) {
    const file = { path, fullPath: path };
    if (!validInlineFile(file) || !/^(?:[a-z]:[\\/]|\\\\)/iu.test(path)) return undefined;
    const start = references.length;
    references.push({ start, end: start + 1, file });
  }
  return { fragment: { text: ATOM.repeat(references.length), references } };
}

export function hasInlineChips(draft: ReferenceDraft): boolean {
  return draft.references?.some(span => !('reference' in span)) ?? false;
}

function replace(draft: ReferenceDraft, text: string, start: number, end: number, inserted: ReferenceSpan[] = []): ReferenceDraft {
  if (!draft.references?.length) return { text, references: inserted.length ? inserted : undefined };
  const before: ReferenceSpan[] = [], after: ReferenceSpan[] = [];
  const delta = text.length - draft.text.length;
  for (const span of draft.references) {
    if (span.end <= start) before.push(span);
    else if (span.start >= end) after.push(delta ? { ...span, start: span.start + delta, end: span.end + delta } : span);
    // Overwriting any part of a label makes the remaining characters ordinary text.
  }
  const references = before.concat(inserted, after);
  return { text, references: references.length ? references : undefined };
}

/** Preserve only untouched prefix/suffix spans. The actual caret and pre-input selection resolve ambiguous edits to adjacent identical labels. */
export function editReferenceDraft(draft: ReferenceDraft, text: string, caret: number, previous?: SelectionRange): ReferenceDraft {
  if (!draft.references?.length || (draft.text === text && !previous)) return { text, references: draft.references };
  const old = draft.text;
  const prefix = Math.min(old.length, text.length, caret, previous?.start ?? caret);
  let start = 0;
  while (start < prefix && old.charCodeAt(start) === text.charCodeAt(start)) start++;
  const tail = Math.min(text.length - caret, old.length - Math.max(start, previous?.end ?? start));
  let count = 0;
  while (count < tail && old.charCodeAt(old.length - count - 1) === text.charCodeAt(text.length - count - 1)) count++;
  return replace(draft, text, start, old.length - count);
}

/** A textarea reports LF even for old host/history text containing CRLF. Rebase its spans to the same coordinate system before the first native edit. */
export function editTextareaDraft(draft: ReferenceDraft, text: string, caret: number, previous?: SelectionRange): ReferenceDraft {
  if (draft.references?.length && draft.text.includes('\r')) {
    const crlfs = draft.text.matchAll(/\r\n/gu);
    let next = crlfs.next(), count = 0;
    const references = draft.references.map(span => {
      while (!next.done && next.value.index < span.start) { count++; next = crlfs.next(); }
      return count ? { ...span, start: span.start - count, end: span.end - count } : span;
    });
    draft = { text: draft.text.replace(/\r\n?/gu, '\n'), references };
  }
  return editReferenceDraft(draft, text, caret, previous);
}

/** Reserve inserts in paste order at one selection. The first reservation owns any replaced text on failure. */
export function insertReferences(draft: ReferenceDraft, range: SelectionRange, refs: readonly PendingReference[]): ReferenceDraft {
  let insert = '';
  const spans: ReferenceSpan[] = [];
  for (const reference of refs) {
    const start = range.start + insert.length;
    if ('pasteId' in reference) {
      let original: ReferenceDraft = { text: '' };
      if (!insert && range.start !== range.end) {
        const selected = draft.references?.filter(span => span.start >= range.start && span.end <= range.end);
        original = { text: draft.text.slice(range.start, range.end), references: selected?.map(span => ({ ...span, start: span.start - range.start, end: span.end - range.start })) };
        // Replacing an unresolved paste cancels it; a late reply must not resurrect its marker.
        original = removeDraftRanges(original, original.references?.filter(span => 'pasteId' in span) ?? []);
      }
      insert += ATOM;
      spans.push({ ...reference, original, start, end: start + 1 });
      continue;
    }
    if ('fragment' in reference) {
      insert += reference.fragment.text;
      for (const span of reference.fragment.references ?? []) spans.push({ ...span, start: start + span.start, end: start + span.end });
      continue;
    }
    insert += label(reference);
    spans.push({ start, end: range.start + insert.length, reference });
  }
  return replace(draft, draft.text.slice(0, range.start) + insert + draft.text.slice(range.end), range.start, range.end, spans);
}

/** Every selection in the @ list replaces only its query with one editable atom. */
export function insertMention(draft: ReferenceDraft, range: SelectionRange, chip: { file: WorkspaceFile; mention: string } | { partner: PartnerMention }): ReferenceDraft {
  const after = draft.text.startsWith(' ', range.end) ? '' : ' ';
  const text = draft.text.slice(0, range.start) + ATOM + after + draft.text.slice(range.end);
  return replace(draft, text, range.start, range.end, [{ start: range.start, end: range.start + 1, ...chip }]);
}

export function resolveFilePaste(draft: ReferenceDraft, span: Extract<ReferenceSpan, { pasteId: string }> & { files: readonly InlineFile[] }): ReferenceDraft {
  let insert = '';
  const spans: ReferenceSpan[] = [];
  for (const file of span.files) {
    const start = span.start + insert.length;
    insert += ATOM;
    spans.push({ start, end: span.start + insert.length, file });
  }
  if (!span.files.length) {
    insert = span.original.text;
    for (const ref of span.original.references ?? []) spans.push({ ...ref, start: span.start + ref.start, end: span.start + ref.end });
  }
  return replace(draft, draft.text.slice(0, span.start) + insert + draft.text.slice(span.end), span.start, span.end, spans);
}

/** What is sent. With `plainFiles` a file is its readable @mention, for text that people see as it is. */
export function expandReferenceDraft(draft: ReferenceDraft, plainFiles = false): string {
  if (!draft.references?.length) return draft.text;
  const parts: string[] = [];
  let end = 0;
  for (const span of draft.references) {
    parts.push(draft.text.slice(end, span.start), 'partner' in span ? mentionText(span.partner)
      : 'file' in span ? plainFiles ? span.mention ?? mentionSelectionToken(span.file) : encodeInlineFile(span.file, span.mention) : 'reference' in span ? encodeCodeReference(span.reference) : '');
    end = span.end;
  }
  parts.push(draft.text.slice(end));
  return parts.join('');
}

/** Only wire messages (history, queue/recovery) are decoded, never text typed or normally pasted by the user. */
export function restoreReferenceDraft(wire: string, preceding?: ReferenceDraft): ReferenceDraft {
  let text = preceding?.text ? preceding.text + '\n\n' : '';
  const references = preceding?.references?.slice() ?? [];
  for (const part of splitUserReferences(wire)) {
    if (typeof part === 'string') { text += part; continue; }
    const start = text.length;
    if ('startLine' in part) {
      text += label(part);
      references.push({ start, end: text.length, reference: part });
    } else {
      text += ATOM;
      if ('kind' in part) references.push({ start, end: text.length, partner: part });
      else if (part.mention) {
        const { mention, ...file }: WorkspaceFile & { mention?: string } = part;
        if (file.line !== undefined) file.kind = 'symbol';
        references.push({ start, end: text.length, file, mention });
      } else references.push({ start, end: text.length, file: part });
    }
  }
  return { text, references: references.length ? references : undefined };
}

/** Disjoint removals made by a single UI operation (skill tokens or @mentions), in input order. */
export function removeDraftRanges(draft: ReferenceDraft, ranges: readonly SelectionRange[]): ReferenceDraft {
  if (!ranges.length) return draft;
  const chunks: string[] = [], references: ReferenceSpan[] = [];
  let end = 0, removed = 0, index = 0;
  const keepUntil = (at: number) => {
    const spans = draft.references;
    while (spans && index < spans.length && spans[index]!.end <= at) {
      const span = spans[index++]!;
      if (span.start >= end) references.push(removed ? { ...span, start: span.start - removed, end: span.end - removed } : span);
    }
  };
  for (const range of ranges) {
    keepUntil(range.start);
    chunks.push(draft.text.slice(end, range.start));
    removed += range.end - range.start;
    end = range.end;
  }
  keepUntil(draft.text.length);
  chunks.push(draft.text.slice(end));
  return { text: chunks.join(''), references: references.length ? references : undefined };
}
