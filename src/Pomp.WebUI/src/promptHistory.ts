// The prompts sent from the chat input, per workspace: ↑ and ↓ in an empty input bring them back. Kept in this viewer's page
// storage (a convenience, so a blocked or cleared storage only means the history starts over), and in memory for this page.

import { isRequestKind, type RequestFile } from './protocol';

const STORAGE_PREFIX = 'pomp.promptHistory:';
/** Kept by size, not by count: once the prompts pass this many characters together, the oldest go. */
const MAX_CHARS = 200_000;

/** Ordinary prompts remain plain strings. A scoped prompt needs its exact targets to be replayable. */
export type PromptEntry = string | { text: string; requestFiles: RequestFile[] };
const loaded = new Map<string, PromptEntry[]>();

function validEntry(value: unknown): value is PromptEntry {
  if (typeof value === 'string') return !!value.trim();
  return !!value && typeof value === 'object' && 'text' in value && typeof value.text === 'string' && !!value.text.trim() &&
    'requestFiles' in value && Array.isArray(value.requestFiles) && value.requestFiles.length > 0 &&
    value.requestFiles.every(file => typeof file?.path === 'string' && file.path && (file.kind === undefined || isRequestKind(file.kind)));
}

function entrySize(entry: PromptEntry): number {
  if (typeof entry === 'string') return entry.length;
  return entry.requestFiles.reduce((total, file) => total + file.path.length + (file.kind?.length ?? 0), entry.text.length);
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
export function rememberPrompt(workspace: string, text: string, requestFiles?: RequestFile[]): void {
  if (!text.trim()) return;
  const previous = promptHistory(workspace);
  const last = previous.at(-1);
  if (requestFiles?.length) {
    if (typeof last === 'object' && last.text === text && last.requestFiles.length === requestFiles.length &&
        last.requestFiles.every((file, i) => file.path === requestFiles[i].path && file.kind === requestFiles[i].kind)) return;
  } else if (last === text) return;
  const entry = requestFiles?.length ? { text, requestFiles } : text;
  let total = entrySize(entry), start = previous.length;
  while (start > 0 && (total += entrySize(previous[start - 1])) <= MAX_CHARS) start--;
  const entries = previous.slice(start);
  entries.push(entry);
  loaded.set(workspace, entries);
  try { localStorage.setItem(STORAGE_PREFIX + workspace, JSON.stringify(entries)); } catch { /* full or blocked: this page still remembers */ }
}
