import { insertMention, removeDraftRanges, type PendingReference, type ReferenceDraft } from './referenceDraft';
import type { DraftRequestFile, RequestFile, WorkspaceFile, WorkspaceFilesPayload } from './protocol';
import type { PartnerMention } from './inlineFileReferences';

export const MENTION_LIMIT = 30;

export interface MentionRange {
  start: number;
  end: number;
  query: string;
}

export interface MentionState extends MentionRange {
  requestId?: string;
  pending: boolean;
  files: WorkspaceFile[];
  selected: number;
  truncated: boolean;
  error?: string;
}

export interface ComposerState extends ReferenceDraft {
  /** Editor and clipboard inserts wait for this draft's editable textarea (and for an active IME to commit). */
  pendingReferences?: readonly PendingReference[];
  /** A rejected send returns after the native edit finishes, without replacing its preedit or selection. */
  pendingRecovery?: readonly string[];
  attachments: (WorkspaceFile & { inlineOnly?: true })[];
  requestFiles?: DraftRequestFile[];
  fileError?: string;
  pickerRequestId?: string;
  composing: boolean;
  mention: MentionState | null;
  dismissedMention?: string;
}

export const emptyComposer: ComposerState = {
  text: '',
  attachments: [],
  composing: false,
  mention: null,
};

/** A collapsed caret after an @ at a word boundary, never an email address or an already quoted token. */
export function mentionAt(text: string, caret: number, selectionEnd = caret): MentionRange | null {
  if (caret !== selectionEnd || caret < 0 || caret > text.length) return null;
  const match = /(?:^|[\s([{])@([^\s@"\]]*)$/u.exec(text.slice(0, caret));
  if (!match) return null;
  const query = match[1]!;
  return { start: caret - query.length - 1, end: caret, query };
}

const signature = (mention: MentionRange): string => `${mention.start}:${mention.end}:${mention.query}`;

/** Escape dismisses the whole token, not just the prefix before the caret: arrow keys alone must not reopen it. */
function dismissalSignature(text: string, mention: MentionRange): string {
  const rest = /^[^\s@"\]]*/u.exec(text.slice(mention.end))?.[0] ?? '';
  const end = mention.end + rest.length;
  return `${mention.start}:${end}:${text.slice(mention.start, end)}`;
}

/** Windows file identities are case-insensitive; slashes returned by different IDE APIs can vary. */
export const fileIdentity = (path: string): string => path.replaceAll('/', '\\').toLowerCase();

export function validFiles(files: readonly WorkspaceFile[]): WorkspaceFile[] {
  return files.filter((file) => file && typeof file.path === 'string' && typeof file.fullPath === 'string' && file.fullPath.length > 0);
}

export function addAttachments(state: ComposerState, incoming: readonly WorkspaceFile[]): ComposerState {
  const attachments = state.attachments.slice();
  const seen = new Map(attachments.map((file, index) => [fileIdentity(file.fullPath), index]));
  for (const file of validFiles(incoming)) {
    const id = fileIdentity(file.fullPath);
    const at = seen.get(id);
    if (at !== undefined) {
      if (attachments[at]?.inlineOnly) attachments[at] = file; // Also explicitly added to the basket.
      continue;
    }
    seen.set(id, attachments.length);
    attachments.push(file);
  }
  return { ...state, attachments };
}

/** Basket-only files survive editing. Files introduced by an inline paste leave with their last occurrence. */
export function applyReferenceEdit(state: ComposerState, edit: ReferenceDraft): ComposerState {
  const next = { ...state, text: edit.text, references: edit.references };
  const before = state.references, after = edit.references;
  // Ordinary typing only shifts spans. Don't rebuild a basket of thousands of paths on each keystroke.
  if (before === after || before && after && before.length === after.length && before.every((span, i) => {
    const other = after[i]!;
    return 'file' in span ? 'file' in other && span.file === other.file : !('file' in other);
  }) || !before?.some(span => 'file' in span) && !after?.some(span => 'file' in span)) return next;
  const needed = new Map<string, WorkspaceFile>();
  for (const span of edit.references ?? []) if ('file' in span) needed.set(fileIdentity(span.file.fullPath), span.file);
  const attachments = state.attachments.filter(file => {
    const used = needed.delete(fileIdentity(file.fullPath));
    return used || !file.inlineOnly;
  });
  for (const file of needed.values()) attachments.push({ ...file, inlineOnly: true });
  if (attachments.length !== state.attachments.length || attachments.some((file, i) => file !== state.attachments[i])) next.attachments = attachments;
  return next;
}

/** A descriptor and the logical project or solution it describes are distinct targets. */
export function requestFileIdentity(file: DraftRequestFile): string {
  return `${file.kind ?? ''}:${fileIdentity(file.fullPath)}`;
}

export function requestFileFromPayload(file: RequestFile): DraftRequestFile {
  return { ...file, fullPath: file.path };
}

/** A refused send returns its targets without dropping a newer draft's scope. */
export function restoreRequestFiles(state: ComposerState, incoming?: readonly DraftRequestFile[]): ComposerState {
  if (!incoming?.length) return state;
  if (!state.requestFiles?.length) return { ...state, requestFiles: [...incoming] };
  const requestFiles = [...state.requestFiles];
  const seen = new Set(requestFiles.map(requestFileIdentity));
  for (const file of incoming) {
    const id = requestFileIdentity(file);
    if (!seen.has(id)) { seen.add(id); requestFiles.push(file); }
  }
  return { ...state, requestFiles };
}

/** Re-evaluate the active token without discarding results when only the selection event was repeated. */
export function updateMention(state: ComposerState, caret: number, selectionEnd: number, connected: boolean): ComposerState {
  const range = connected && !state.composing ? mentionAt(state.text, caret, selectionEnd) : null;
  if (!range || dismissalSignature(state.text, range) === state.dismissedMention) return state.mention ? { ...state, mention: null } : state;
  if (state.mention && signature(state.mention) === signature(range)) return state;
  return { ...state, dismissedMention: undefined, mention: { ...range, pending: true, files: [], selected: 0, truncated: false } };
}

export function dismissMention(state: ComposerState): ComposerState {
  return { ...state, dismissedMention: state.mention ? dismissalSignature(state.text, state.mention) : state.dismissedMention, mention: null };
}

/** Latest lookup and picker IDs are separate: an unrelated picker answer must not replace a mention list. */
export function receiveFiles(state: ComposerState, payload: WorkspaceFilesPayload): ComposerState {
  if (payload.requestId && payload.requestId === state.pickerRequestId) {
    const next = addAttachments(state, Array.isArray(payload.files) ? payload.files : []);
    return { ...next, pickerRequestId: undefined, fileError: payload.error };
  }
  if (!state.mention?.requestId || payload.requestId !== state.mention.requestId) return state;
  const all = validFiles(Array.isArray(payload.files) ? payload.files : []);
  return {
    ...state,
    mention: {
      ...state.mention,
      pending: false,
      files: all.slice(0, MENTION_LIMIT),
      selected: 0,
      truncated: payload.truncated === true || all.length > MENTION_LIMIT,
      error: payload.error,
    },
  };
}

/** Only file mentions join the basket. Partner mentions belong to the sentence, not the recipient picker. */
export function selectMention(state: ComposerState, item: WorkspaceFile | PartnerMention): ComposerState {
  const range = state.mention;
  if (!range) return state;
  const chip = 'path' in item ? { file: item, mention: mentionSelectionToken(item) } : { partner: item };
  return {
    ...applyReferenceEdit(state, insertMention(state, range, chip)),
    mention: null,
    dismissedMention: undefined,
    fileError: 'path' in item ? undefined : state.fileError,
  };
}

export function mentionSelectionToken(file: WorkspaceFile): string {
  return mentionToken(file.path) + ((file.kind === 'symbol' || file.kind === 'code') && file.line && Number.isSafeInteger(file.line) && file.line > 0 ? `#L${file.line}` : '');
}

/** The composer after files left the basket: remove their @mentions but preserve other inline references between them. */
export function withoutMentions(state: ComposerState, removed: readonly WorkspaceFile[]): ComposerState {
  const ids = new Set(removed.map(file => fileIdentity(file.fullPath)));
  let next: ReferenceDraft = removeDraftRanges(state, state.references?.filter(span => 'file' in span && ids.has(fileIdentity(span.file.fullPath))) ?? []);
  for (const file of removed) {
    const token = mentionToken(file.path).replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    const matches = next.text.matchAll(new RegExp(`(^|\\s)${token}(?:#L\\d+)?(?=\\s|$) ?`, 'gu'));
    next = removeDraftRanges(next, Array.from(matches, m => ({ start: m.index + m[1]!.length, end: m.index + m[0].length })));
  }
  return next === state ? state : { ...state, ...next, mention: null };
}

export function mentionToken(path: string): string {
  return /\s/u.test(path) ? `@${JSON.stringify(path)}` : `@${path}`;
}

export function fileFromAttachment(path: string): WorkspaceFile {
  return { path, fullPath: path };
}
