// The prompts sent from the chat input, per workspace: ↑ and ↓ in an empty input bring them back. Kept in this viewer's page
// storage (a convenience, so a blocked or cleared storage only means the history starts over), and in memory for this page.

import { fileIdentity, requestFileIdentity, type ComposerState } from './composerState';
import { splitInlineFiles, validInlineFile } from './inlineFileReferences';
import { validRequestFile, type RequestFile } from './protocol';

const STORAGE_PREFIX = 'pomp.promptHistory:';
/** Kept by size, not by count: once the prompts pass this many characters together, the oldest go. */
const MAX_CHARS = 200_000;

/** Legacy and ordinary prompts stay strings. Store only the replayable request, never an editor snapshot or recipient. */
export type PromptEntry = string | {
  text: string;
  requestFiles?: RequestFile[];
  attachments?: ComposerState['attachments'];
  readOnly?: true;
};
const loaded = new Map<string, PromptEntry[]>();

function validEntry(value: unknown): value is PromptEntry {
  if (typeof value === 'string') return !!value.trim();
  if (!value || typeof value !== 'object') return false;
  const { text, requestFiles, attachments, readOnly } = value as Exclude<PromptEntry, string>;
  if (typeof text !== 'string' || (readOnly !== undefined && readOnly !== true)) return false;
  if (requestFiles !== undefined && (!Array.isArray(requestFiles) || !requestFiles.length || !requestFiles.every(file => validRequestFile(file)))) return false;
  if (attachments !== undefined) {
    if (!Array.isArray(attachments) || !attachments.length || !attachments.every((file: ComposerState['attachments'][number]) => validInlineFile(file) &&
      (file.inlineOnly === true ? Object.keys(file).length === 3 : validRequestFile(file, true) && Object.keys(file).length === 2))) return false;
    // A mirrored row is only an ordering hint. It cannot supply a missing reference or become an attachment.
    if (attachments.some(file => file.inlineOnly)) {
      const chips = new Set<string>();
      for (const part of splitInlineFiles(text)) if (typeof part !== 'string') chips.add(fileIdentity(part.fullPath));
      if (attachments.some(file => file.inlineOnly && !chips.has(fileIdentity(file.fullPath)))) return false;
    }
  }
  return !!(text.trim() || attachments?.length) && !!(requestFiles || attachments || readOnly);
}

function entrySize(entry: PromptEntry): number {
  if (typeof entry === 'string') return entry.length;
  let size = entry.text.length;
  for (const file of entry.attachments ?? []) size += file.path.length + file.fullPath.length;
  for (const file of entry.requestFiles ?? []) size += file.path.length + (file.kind?.length ?? 0)
    + (file.projectPath?.length ?? 0) + (file.range ? file.range.label.length + (file.range.fingerprint?.length ?? 0)
      + (file.range.symbolId?.length ?? 0) + (file.range.symbolKind?.length ?? 0) + (file.range.nameLine == null ? 40 : 70) : 0);
  return size;
}

/** The prompts sent in this workspace, oldest first. */
export function promptHistory(workspace: string): readonly PromptEntry[] {
  let entries = loaded.get(workspace);
  if (!entries) {
    entries = [];
    try {
      const value: unknown = JSON.parse(localStorage.getItem(STORAGE_PREFIX + workspace) || '[]');
      if (Array.isArray(value)) entries = value.filter(validEntry);
    } catch { /* unreadable storage: start over */ }
    loaded.set(workspace, entries);
  }
  return entries;
}

/** Adds a sent prompt (not again when it repeats the last one) and drops the oldest past the size budget. */
export function rememberPrompt(workspace: string, text: string, requestFiles?: RequestFile[], attachments?: ComposerState['attachments'], readOnly?: boolean): void {
  if (!text.trim() && !attachments?.length) return;
  const previous = promptHistory(workspace);
  const last = previous.at(-1);
  let entry: PromptEntry = text;
  if (requestFiles?.length || attachments?.length || readOnly) {
    if (typeof last === 'object' && last.text === text && !!last.readOnly === !!readOnly &&
        (last.attachments?.length ?? 0) === (attachments?.length ?? 0) && !last.attachments?.some((file, i) => {
          const other = attachments![i]!;
          return file.path !== other.path || file.fullPath !== other.fullPath || file.inlineOnly !== other.inlineOnly;
        }) && (last.requestFiles?.length ?? 0) === (requestFiles?.length ?? 0) && !last.requestFiles?.some((file, i) => {
          const other = requestFiles![i]!;
          return requestFileIdentity(file) !== requestFileIdentity(other)
            || !!file.strict !== !!other.strict
            || file.range?.label !== other.range?.label || file.range?.fingerprint !== other.range?.fingerprint
            || file.range?.symbolKind !== other.range?.symbolKind;
        })) return;
    entry = { text, requestFiles: requestFiles?.length ? requestFiles : undefined, readOnly: readOnly || undefined,
      attachments: attachments?.length ? attachments.map(({ path, fullPath, inlineOnly }) => ({ path, fullPath, inlineOnly })) : undefined };
  } else if (last === text) return;
  let total = entrySize(entry), start = previous.length;
  while (start > 0 && (total += entrySize(previous[start - 1])) <= MAX_CHARS) start--;
  const entries = previous.slice(start);
  entries.push(entry);
  loaded.set(workspace, entries);
  try { localStorage.setItem(STORAGE_PREFIX + workspace, JSON.stringify(entries)); } catch { /* full or blocked: this page still remembers */ }
}
