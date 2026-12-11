import { encodeCodeReference, splitCodeReferences, type CodeReference } from './codeReferences';
import { encodeInlineFile, splitInlineFiles, type InlineFile } from './inlineFileReferences';

export interface SelectionRange { start: number; end: number }
// `mention`: a file chosen from the `@` list. It is the same chip, but it is sent as that `@` token, which the engine reads itself.
type ReferenceSpan = SelectionRange & ({ reference: CodeReference } | { file: InlineFile; mention?: string } |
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
// its file/span metadata, never the character or display name, determines what is sent.
const FILE_ATOM = '\uFFFC';

export function hasFileChips(draft: ReferenceDraft): boolean {
  return draft.references?.some(span => 'file' in span || 'pasteId' in span) ?? false;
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
      insert += FILE_ATOM;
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

/** One file chip in place of `range` (the `@query` the file was chosen for), followed by the plain text `after`. */
export function insertMention(draft: ReferenceDraft, range: SelectionRange, file: InlineFile, mention: string, after = ''): ReferenceDraft {
  const text = draft.text.slice(0, range.start) + FILE_ATOM + after + draft.text.slice(range.end);
  return replace(draft, text, range.start, range.end, [{ start: range.start, end: range.start + 1, file, mention }]);
}

export function resolveFilePaste(draft: ReferenceDraft, span: Extract<ReferenceSpan, { pasteId: string }> & { files: readonly InlineFile[] }): ReferenceDraft {
  let insert = '';
  const spans: ReferenceSpan[] = [];
  for (const file of span.files) {
    const start = span.start + insert.length;
    insert += FILE_ATOM;
    spans.push({ start, end: span.start + insert.length, file });
  }
  if (!span.files.length) {
    insert = span.original.text;
    for (const ref of span.original.references ?? []) spans.push({ ...ref, start: span.start + ref.start, end: span.start + ref.end });
  }
  return replace(draft, draft.text.slice(0, span.start) + insert + draft.text.slice(span.end), span.start, span.end, spans);
}

export function expandReferenceDraft(draft: ReferenceDraft): string {
  if (!draft.references?.length) return draft.text;
  const parts: string[] = [];
  let end = 0;
  for (const span of draft.references) {
    parts.push(draft.text.slice(end, span.start), 'file' in span ? span.mention ?? encodeInlineFile(span.file) : 'reference' in span ? encodeCodeReference(span.reference) : '');
    end = span.end;
  }
  parts.push(draft.text.slice(end));
  return parts.join('');
}

/** Only wire messages (history, queue/recovery) are decoded, never text typed or normally pasted by the user. */
export function restoreReferenceDraft(wire: string, preceding?: ReferenceDraft): ReferenceDraft {
  let text = preceding?.text ? preceding.text + '\n\n' : '';
  const references = preceding?.references?.slice() ?? [];
  for (const part of splitCodeReferences(wire)) {
    if (typeof part === 'string') {
      for (const item of splitInlineFiles(part)) {
        if (typeof item === 'string') text += item;
        else {
          const start = text.length;
          text += FILE_ATOM;
          references.push({ start, end: text.length, file: item });
        }
      }
    }
    else {
      const start = text.length;
      text += label(part);
      references.push({ start, end: text.length, reference: part });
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
