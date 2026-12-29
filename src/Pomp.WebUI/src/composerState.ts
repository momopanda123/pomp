import { insertMention, removeDraftRanges, type PendingReference, type ReferenceDraft } from './referenceDraft';
import { validRequestFile, type DraftRequestFile, type RequestFile, type SendTarget, type WorkspaceFile, type WorkspaceFilesPayload } from './protocol';
import { mentionHints, mentionSelectionToken, validInlineFile, validMentionFile, type MentionHints, type PartnerMention } from './inlineFileReferences';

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
  hints?: MentionHints;
  selected: number;
  truncated: boolean;
  error?: string;
}

export interface ComposerState extends ReferenceDraft {
  /** Editor and clipboard inserts wait for this draft's editable textarea (and for an active IME to commit). */
  pendingReferences?: readonly PendingReference[];
  /** Explain and review retain their policy until this input is sent or cleared. */
  readOnly?: boolean;
  attachments: (WorkspaceFile & { inlineOnly?: true })[];
  requestFiles?: DraftRequestFile[];
  /** Captured by an editor command; never substitute the active document for this draft. */
  editorSnapshot?: string;
  /** A request that went out with a scope came back: it stays without editor context, also when its scope is removed. Later messages follow the switch. */
  noEditorContext?: boolean;
  /** The next message's recipient belongs to the same conversation as its text and targets. */
  selectedTarget?: SendTarget;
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

export function hasDraftInput(draft: ComposerState): boolean {
  return !!(draft.text || draft.attachments.length || draft.requestFiles?.length || draft.editorSnapshot ||
    draft.selectedTarget || draft.pendingReferences?.length || draft.composing || draft.pickerRequestId);
}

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
  return files.filter(validInlineFile);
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

/**
 * Every file chip of the input has a basket row, however it got there (@, paste, drop, Solution Explorer). The row leaves with the last
 * chip of its file; a file also added to the basket by itself stays.
 */
export function applyReferenceEdit(state: ComposerState, edit: ReferenceDraft, composing = state.composing): ComposerState {
  const next = { ...state, text: edit.text, references: edit.references, composing };
  if (!composing && state.text && !edit.text) next.editorSnapshot = next.noEditorContext = undefined;
  // The policy belongs to the request, not its targets. An IME can temporarily empty the
  // field, and a copied message can be waiting for that same IME to release the caret.
  if (!composing && state.readOnly && !/\S/u.test(edit.text) &&
      !state.pendingReferences?.some(ref => 'fragment' in ref && ref.fragment.text)) next.readOnly = undefined;
  const before = state.references, after = edit.references;
  // Ordinary typing only shifts spans. Don't rebuild a basket of thousands of paths on each keystroke.
  if (before === after || before && after && before.length === after.length && before.every((span, i) => {
    const other = after[i]!;
    return 'file' in span ? 'file' in other && span.file === other.file : !('file' in other);
  }) || !before?.some(span => 'file' in span) && !after?.some(span => 'file' in span)) return next;
  const needed = new Map<string, WorkspaceFile>();
  for (const span of after ?? []) if ('file' in span) needed.set(fileIdentity(span.file.fullPath), span.file);
  const attachments = state.attachments.filter(file => {
    const used = needed.delete(fileIdentity(file.fullPath));
    return used || !file.inlineOnly;
  });
  for (const file of needed.values()) attachments.push({ ...file, inlineOnly: true });
  if (attachments.length !== state.attachments.length || attachments.some((file, i) => file !== state.attachments[i])) next.attachments = attachments;
  return next;
}

/** Match the host's selection identity, never the short path, signature or snapshot contents. */
export function requestFileIdentity(file: RequestFile | DraftRequestFile): string {
  const path = fileIdentity('fullPath' in file ? file.fullPath : file.path);
  const project = file.projectPath ? fileIdentity(file.projectPath) : '';
  const r = file.range;
  return `${file.kind ?? ''}\n${path}\n${project}` + (r ? `\n${r.startLine}:${r.startColumn}-${r.endLine}:${r.endColumn}` +
    `\n${r.symbolId ?? ''}\n${r.nameLine ?? ''}:${r.nameColumn ?? ''}:${r.nameLength ?? ''}` : '');
}

/** Never ask an older host to count or send a scope it could mistake for a whole file. */
export function requestScopeError(files: readonly DraftRequestFile[] | undefined, workTargets?: boolean): 'composer.invalidPrefill' | 'composer.unsupportedScope' | undefined {
  if (!files?.length) return;
  for (const file of files) {
    if (!validRequestFile(file, true)) return 'composer.invalidPrefill';
    if (workTargets !== true && (file.range || file.projectPath || file.strict)) return 'composer.unsupportedScope';
  }
  return undefined;
}

export function requestFileFromPayload(file: RequestFile): DraftRequestFile {
  return { ...file, fullPath: file.path, strict: file.strict === true ? true : undefined };
}

/** Identical coordinates from two document versions cannot share a single validation fingerprint. */
export function conflictingRanges(current?: readonly DraftRequestFile[], incoming?: readonly DraftRequestFile[]): boolean {
  if (!current?.length || !incoming?.length) return false;
  const ranges = new Map<string, string | undefined>();
  for (const file of current) if (file.range) ranges.set(requestFileIdentity(file), file.range.fingerprint);
  if (!ranges.size) return false;
  return incoming.some(file => {
    if (!file.range) return false;
    const key = requestFileIdentity(file);
    return ranges.has(key) && ranges.get(key) !== file.range.fingerprint;
  });
}

/** Add the explicitly pasted targets in selection order, skipping only identical targets. */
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
  const all = Array.isArray(payload.files) ? payload.files.filter(validMentionFile) : [];
  const files = all.length > MENTION_LIMIT ? all.slice(0, MENTION_LIMIT) : all;
  return {
    ...state,
    mention: {
      ...state.mention,
      pending: false,
      files,
      hints: mentionHints(files, file => file),
      selected: 0,
      truncated: payload.truncated === true || all.length > MENTION_LIMIT,
      error: payload.error,
    },
  };
}

/** Partner mentions belong to the sentence, not to the basket or the recipient picker. */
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

/** Takes a file out of the basket together with its chips, not with text the user typed with the same spelling. */
export function removeAttachment(state: ComposerState, fullPath: string): ComposerState {
  const id = fileIdentity(fullPath);
  state = { ...state, attachments: state.attachments.filter(file => fileIdentity(file.fullPath) !== id) };
  const next = removeDraftRanges(state, state.references?.filter(span => 'file' in span && fileIdentity(span.file.fullPath) === id) ?? []);
  return next === state ? state : { ...applyReferenceEdit(state, next), mention: null };
}

export function fileFromAttachment(path: string): WorkspaceFile {
  return { path, fullPath: path };
}
