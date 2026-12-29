import { encodeCodeReference, validCodeReference } from './codeReferences';
import { finishChatUsage, receiveChatUsage, requestChatUsage, type ChatUsage } from './chatUsage';
import { editReferenceDraft, editTextareaDraft, expandReferenceDraft, insertReferences, mixedReferenceDraft, pathReferences, restoreReferenceDraft, type PendingReference, type ReferenceDraft, type SelectionRange } from './referenceDraft';
import { addAttachments, applyReferenceEdit, dismissMention, emptyComposer, fileFromAttachment, fileIdentity, hasDraftInput, receiveFiles, requestFileFromPayload, requestFileIdentity, selectMention, updateMention, removeAttachment, type ComposerState } from './composerState';
import { normalizeHostMessage, requestFilePayload, validEditorSnapshot, validRequestFile, type DraftRequestFile } from './protocol';
import { validInlineFile, validMentionFile, type PartnerMention } from './inlineFileReferences';
import { localeFromHost, makeTranslate, rememberedLocale, type Locale } from './i18n';
import { sameRoot } from './knowledge';
import { dialogTitle, permissionTitle } from './requestTitle';
import { questionToolWaiting } from './questionExchange';
import type { AgentHistoryState, CommandReply, QueueState, TabsState } from './conversationProtocol';
import { hasUltra, normalizeSetup, recordReply, type SetupReply, type SetupState } from './setup';
import type {
  AdvisorNote,
  BtwRecord,
  BtwStatus,
  BtwTurn,
  AgentsReplyPayload,
  AgentsStatePayload,
  ComposerPrefill,
  ComputerReplyPayload,
  ComputerStatePayload,
  DictationReplyPayload,
  DictationStatePayload,
  BridgeStatePayload,
  CommandsState,
  DialogRequestPayload,
  EditorFollowState,
  HostHelloPayload,
  HostMessage,
  HostToUi,
  KnowledgeDraft,
  Level,
  MessageTarget,
  BasketTokens,
  PermissionModeResult,
  PermissionRequestPayload,
  RelayStatus,
  SessionInfoPayload,
  SendTarget,
  TurnStartedPayload,
  TurnBenchmarkPayload,
  UiErrorInfo,
  UltraWorkerDeltaPayload,
  UltraWorkerStatus,
  UltraWorkerUpdatePayload,
  WorkspaceFile,
} from './protocol';

// ---- Transcript items (rendered in arrival order) ------------------------------------------

export interface UserItem {
  kind: 'user';
  key: string;
  actionTarget?: MessageTarget;
  /** Id this page put into `chat/send` (the host echoes it in `chat/turnStarted`). */
  clientMessageId: string;
  text: string;
  timestamp?: number;
  /** Page-selected or host-replayed destination badge. */
  target?: SendTarget;
  /** Only a send from this page can restore its original draft, including during a tab replay. */
  originTab?: string;
  attachments?: WorkspaceFile[];
  basket?: ComposerState['attachments'];
  requestFiles?: DraftRequestFile[];
  readOnly?: boolean;
  editorSnapshot?: string;
  /** Sent from a draft that stays without editor context (see ComposerState). */
  noEditorContext?: boolean;
  hasEditorContext?: boolean;
  /** Editor snapshot the host prepended to the composed prompt. */
  editorContext?: TurnStartedPayload['editorContext'];
  /** Set once the host reported `chat/turnStarted` for this message. */
  promptId?: string;
  /** Successful turn end with no reported pending requests or background work. */
  settled?: true;
  /** Set when the host ended this message's turn without it becoming the running turn (e.g. rejected as busy). */
  failed?: UiErrorInfo;
  /** Steered into the running agent (`chat/steered`): sent while it worked, not a turn of its own. */
  steered?: boolean;
  /** A steered message Stop took back before the agent read it (`chat/steerWithdrawn`). */
  withdrawn?: boolean;
  /** Direct RPC delivery was accepted by the existing subagent; its reply is not finished. */
  subagentAccepted?: boolean;
  /**
   * Sent to another agent or team (`chat/relaySent`). `sessionId` is the recipient's conversation once the message reached it.
   * Permission details are never kept in the bubble or its transcript snapshot.
   */
  relay?: { id: string; status: RelayStatus; detail?: string; sessionId?: string };
}

export interface AssistantItem {
  kind: 'assistant';
  key: string;
  messageId: string;
  actionTarget?: MessageTarget;
  promptId?: string;
  turnBenchmark?: TurnBenchmarkPayload;
  text: string;
  timestamp?: number;
  outputTokens?: number;
  estimated?: boolean;
  generationDurationMs?: number;
  thinking: string;
  done: boolean;
  stopReason?: string;
  errorMessage?: string;
  /** The text / thinking reached {@link MAX_ASSISTANT_CHARS}: later deltas of that kind were dropped and the bubble says so. */
  textTruncated?: boolean;
  thinkingTruncated?: boolean;
}

/** The most text (and, separately, thinking) one assistant message keeps, in UTF-16 units: a runaway reply must not grow the page without bound. The `msg.truncated` notice names this number. */
export const MAX_ASSISTANT_CHARS = 2_000_000;

export interface ToolItem {
  kind: 'tool';
  key: string;
  toolCallId: string;
  toolName: string;
  args?: Record<string, unknown>;
  isHostTool: boolean;
  progress?: string;
  resultText?: string;
  isError: boolean;
  durationMs?: number;
  state: 'running' | 'done' | 'interrupted';
}

export interface NoticeItem {
  kind: 'notice';
  key: string;
  level: Level;
  message: string;
  format?: 'pre';
}

export interface TurnErrorItem {
  kind: 'turnError';
  key: string;
  error: UiErrorInfo;
  /** The turn that failed, and the user message it belongs to (absent when this page never saw that message). */
  promptId?: string;
  clientMessageId?: string;
  /** Text of that user message: what "Retry" resends. Absent when it cannot be resolved (Retry is then disabled). */
  retryText?: string;
  /** Look up the same bubble at click time: its stored entry id can arrive after the error. */
  retryUserKey?: string;
}

export interface AbortedItem {
  kind: 'aborted';
  key: string;
  promptId: string;
  /** omp ended the turn as aborted although POMP never sent it a stop (`chat/turnEnd` error `engine_aborted`). */
  byEngine?: boolean;
}

/** How a permission request or question ended; 'handled' = the host closed it without an answer from this page. */
export type RequestOutcome = 'allow' | 'deny' | 'always' | 'session' | 'expired' | 'cancelled' | 'answered' | 'handled';

/** Compact record of a permission request or question that left the queue; local to this page (not part of a transcript replay). */
export interface RequestItem {
  kind: 'request';
  key: string;
  title: string;
  source?: 'permission' | 'dialog';
  outcome: RequestOutcome;
  at: number;
}

/** Notes advisors gave the chat agent, where they came in the conversation. */
export interface AdvisorNotesItem {
  kind: 'advisor';
  key: string;
  notes: AdvisorNote[];
}

/** How a message sent to another agent or team ended in that partner's tab: the outcome and the final answer only (`chat/relayResult`). */
export interface RelayResultItem {
  kind: 'relayResult';
  key: string;
  relayId: string;
  target: SendTarget;
  status: 'done' | 'failed' | 'stopped';
  text?: string;
  /** The answer was longer than the part that came back. */
  truncated?: boolean;
  error?: string;
  /** The recipient's conversation. */
  sessionId?: string;
}

export type TeamMessageItem = HostToUi['chat/teamMessage'] & { kind: 'teamMessage'; key: string };

/** Boundary in the transcript: omp continues in a new session, the messages above are not part of its context. */
export interface SessionResetItem {
  kind: 'sessionReset';
  key: string;
}

export type TranscriptItem =
  | UserItem
  | AssistantItem
  | ToolItem
  | NoticeItem
  | TurnErrorItem
  | AbortedItem
  | RequestItem
  | SessionResetItem
  | AdvisorNotesItem
  | TeamMessageItem
  | RelayResultItem;

// ---- State -----------------------------------------------------------------------------------

/**
 * The side-question panel (`/btw`): one topic of its conversation, outside the transcript. `topicId` is the id of the topic's
 * first record once omp started it; `pending` is the question this page sent that omp has not answered yet; `draft` is the next one's input.
 */
export interface BtwPanel {
  topicId?: string;
  record?: BtwRecord;
  /**
   * `after`: the turns the topic had when the question was sent; only a later one can be its own. `seen`: until a new topic's
   * reply, the records that may be it, by id: the same words can start more than one topic, and the reply to `requestId` tells which.
   */
  pending?: { requestId: string; question: string; after?: number; seen?: Record<string, BtwRecord> };
  error?: string;
  draft?: string;
}

export type UltraWorkerEntryItem =
  | { kind: 'assistant'; messageId: string; thinking: string; text: string }
  | { kind: 'tool'; toolCallId: string; toolName: string; toolArgs?: string; output: string; state: 'running' | 'done' | 'error' }
  | { kind: 'status'; text: string; isError?: boolean };

/** One task an Ultra worker ran in the latest turn, streamed by the host. */
export interface UltraWorkerRun {
  sessionId: string;
  promptId: string;
  taskId: string;
  workerIndex: number;
  workerLabel: string;
  status: UltraWorkerStatus;
  assignment: string;
  progressText: string;
  tokens?: number;
  startedAt: number;
  endedAt?: number;
  entries: UltraWorkerEntryItem[];
}

/**
 * Turn started from this UI. idle: none; sending: message posted, waiting for `chat/turnStarted`; running: turn in progress.
 * Agent runs that were not started by `chat/send` (omp waking up for a background job) are not turns; they show up through
 * `session.isStreaming` and are folded in by {@link isBusy}.
 */
export type TurnPhase = 'idle' | 'sending' | 'running';

export type PendingPermission = PermissionRequestPayload & { receivedAt: number };
export type PendingDialog = DialogRequestPayload & { receivedAt: number; draft?: string };
type TabTranscript = { items: TranscriptItem[]; truncated: boolean; title?: string };
type RelayApproval = { relayId: string; sessionId: string; approvalId: string; target: SendTarget };

export interface OlderHistoryState {
  sessionId: string;
  cursor: number;
  remaining: number;
  loading: boolean;
  requestId?: string;
}

export interface AppState {
  locale: Locale;
  hello: HostHelloPayload | null;
  /** Editor requests in arrival order, delivered only to the selected conversation's confirmed draft. */
  editorPrefills: EditorPrefill[];
  /** The latest `knowledge/draft` (lines of a file on their way into a new knowledge, bounded); `seq` makes every request count. */
  knowledgeDraft: { payload: KnowledgeDraft; seq: number } | null;
  /** A workspace can require new approval while its existing engine is still running. */
  trustRequired?: HostToUi['workspace/trustState'];
  bridge: BridgeStatePayload & { since: number };
  session: SessionInfoPayload | null;
  modeResult?: HostToUi['session/modeResult'];
  firstQuestionTitle?: string;
  items: TranscriptItem[];
  /** Active outgoing approvals only, so streaming in this conversation never scans the transcript for them. */
  relayApprovals: RelayApproval[];
  composer: ComposerState;
  /** The open conversation that owns the current input and context basket. */
  composerTab: string;
  /** Drafts of other open conversations in this workspace (page memory only). */
  drafts: Record<string, ComposerState & { failedSends?: UserItem[] }>;
  /** Page-only originals awaiting a definitive outcome, including temporarily detached tabs. */
  admissions: ReadonlyMap<string, UserItem>;
  /** Locally handed-off sends not yet matched to turnStarted; survives transcript replay independently of phase. */
  pendingSends: UserItem[];
  /** Deliberate busy sends stay outside the transcript until the host starts them. */
  pendingQueued: UserItem[];
  /** A rejected queue send is restored to the draft, without creating a chat bubble. */
  sendError?: string;
  replaying: boolean;
  replayTruncated: boolean;
  /** Increments at every replayEnd, even when begin/end were coalesced into one render. */
  replayRevision: number;
  /** Earlier restored items still available on the host when scrolling up. */
  olderHistory: OlderHistoryState | null;
  /** Increments only when `chat/olderLoaded` prepends older items so Transcript preserves scroll position. */
  olderPrependSeq: number;
  /** Counter for generated item keys (keeps the reducer pure). */
  seq: number;
  phase: TurnPhase;
  /**
   * The turn that owns `phase`: the first `chat/turnStarted` while no turn is open. Only its `chat/turnEnd` ends the phase and
   * finalizes in-flight items; any other prompt (rejected as busy, ...) only affects its own user message.
   */
  activePromptId: string | undefined;
  /**
   * `requestId` of the `session/new` this page sent and the host has not answered yet. The transcript is kept until the host
   * reports "completed" (omp may refuse or an extension may cancel); Send and New session stay disabled meanwhile.
   */
  pendingNewSession: string | undefined;
  /** A new/open/history/close request can acknowledge before either destination snapshot arrives. */
  switchingFrom?: string;
  /** Only existing-tab activations can be retargeted. */
  tabActivation?: { requestId: string; from?: string; posted: string; desired: string; stage: 'pending' | 'completed' | 'failed' | 'next' };
  /** Immutable presentation snapshots of open tabs; never restored into the host's live items or action targets. */
  warmTabs?: ReadonlyMap<string, TabTranscript>;
  /** `session/newResult` promised this exact session's replay; its last line is not authoritative until replayEnd. */
  warmReplaySessionId?: string;
  pendingMessageAction?: string;
  /** The pending request when it starts a new conversation (session/new: /new, New conversation), not a tab or saved-conversation switch. */
  newConversationRequest: string | undefined;
  permissions: PendingPermission[];
  dialogs: PendingDialog[];
  /** Requests answered since the queue was last empty: drives the "2 / 3" counter of queued dialogs. */
  permissionDone: number;
  dialogDone: number;
  includeEditorContext: boolean;
  /** True once the user toggled the checkbox, so a later hello does not override the choice. */
  contextChosen: boolean;
  /**
   * Latest `setup/state` (engine setup: login, API keys, model). It holds no secret, and an API key never enters this state:
   * the key lives only in the setup panel's input and in the one `setup/command` that carries it.
   */
  setup: SetupState | null;
  /** The local /usage invocation; its output belongs to the originating chat, not the current selection. */
  chatUsage?: ChatUsage;
  /** Answers to this page's `setup/command`s (newest last, bounded): the error that belongs to the command with that id. */
  setupReplies: SetupReply[];
  /** Latest bounded command catalog from omp; no secret input is stored here. */
  commands: CommandsState;
  /** Agents and teams state (roles, teams, diagnostics). */
  agents: AgentsStatePayload | null;
  /** Answers to agents/command (saved, deleted, transcript). */
  agentsReplies: AgentsReplyPayload[];
  /** Computer use state (policy, available, desktop on/off, message). */
  computer: ComputerStatePayload | null;
  /** Latest computer/reply. */
  computerReply: ComputerReplyPayload | null;
  /** Voice input of this conversation (dictation/state) and the latest dictation/reply. */
  dictation: DictationStatePayload | null;
  dictationReply: DictationReplyPayload | null;
  /** Latest permission/modeResult (the composer's permission-mode chip). */
  permissionModeReply: PermissionModeResult | null;
  editorFollow: EditorFollowState | null;
  /** Latest workspace/basketTokens (what the next message adds: editor context, attachment list; an estimate). */
  basketTokens: BasketTokens | null;
  /** The chat tabs (host `conversation/tabsState`); kept across a conversation change, which the host follows with a new one. */
  tabs: TabsState | null;
  queue: QueueState;
  agentHistory: AgentHistoryState;
  conversationReplies: CommandReply[];
  /** The open side-question panels by conversation (page memory only): each shows with its own conversation until it is closed. */
  btwPanels: ReadonlyMap<string, BtwPanel>;
  /** Worker tasks of the latest Ultra turn in start order, bounded. */
  ultraWorkerRuns: UltraWorkerRun[];
}

export const initialState: AppState = {
  locale: rememberedLocale(),
  hello: null,
  editorPrefills: [],
  knowledgeDraft: null,
  bridge: { state: 'starting', since: 0 },
  session: null,
  items: [],
  relayApprovals: [],
  composer: emptyComposer,
  composerTab: '',
  drafts: {},
  admissions: new Map(),
  pendingSends: [],
  pendingQueued: [],
  replaying: false,
  replayTruncated: false,
  replayRevision: 0,
  olderHistory: null,
  olderPrependSeq: 0,
  seq: 0,
  phase: 'idle',
  activePromptId: undefined,
  pendingNewSession: undefined,
  newConversationRequest: undefined,
  permissions: [],
  dialogs: [],
  permissionDone: 0,
  dialogDone: 0,
  includeEditorContext: true,
  contextChosen: false,
  setup: null,
  setupReplies: [],
  commands: { commands: [] },
  agents: null,
  agentsReplies: [],
  computer: null,
  computerReply: null,
  dictation: null,
  dictationReply: null,
  permissionModeReply: null,
  editorFollow: null,
  basketTokens: null,
  tabs: null,
  queue: { items: [], paused: false },
  agentHistory: { entries: [], truncated: false },
  conversationReplies: [],
  btwPanels: new Map(),
  ultraWorkerRuns: [],
};

/** A host message stamped with the local receive time (used for countdowns). */
export interface Stamped {
  msg: HostMessage;
  at: number;
}

export type Action =
  | { type: 'host'; batch: Stamped[] }
  | { type: 'messageActionRequested'; requestId: string }
  | { type: 'messageActionAborted'; requestId: string }
  | { type: 'olderHistoryRequested'; requestId: string; sessionId: string }
  | { type: 'olderHistoryFailed'; requestId: string }
  | { type: 'userSend'; id: string; at?: number; text: string; attachments?: WorkspaceFile[]; requestFiles?: DraftRequestFile[]; editorSnapshot?: string; readOnly?: boolean; clearDraft?: boolean; target?: SendTarget; preserveDraftTarget?: boolean; queued?: boolean }
  | { type: 'queueSendUnconfirmed'; id: string }
  | { type: 'recoverQueueSend'; id: string }
  | { type: 'composerEdit' | 'composerInput'; text: string; caret: number; selectionEnd: number; previous?: SelectionRange; richDraft?: ReferenceDraft }
  | { type: 'composerReplace'; draft: ReferenceDraft; caret: number }
  | { type: 'queueDraftReference'; sessionId: string; reference: PendingReference }
  | { type: 'applyDraftReferences'; sessionId: string; previous: ComposerState; draft: ReferenceDraft; keepPending?: boolean }
  | { type: 'composerCaret'; caret: number; selectionEnd: number }
  | { type: 'composerComposition'; sessionId?: string; composing: boolean }
  | { type: 'mentionRequested'; requestId: string; start: number; query: string }
  | { type: 'mentionMove'; offset: number; count?: number }
  | { type: 'mentionDismiss' }
  | { type: 'mentionSelect'; file: WorkspaceFile }
  | { type: 'mentionSelect'; partner: PartnerMention }
  | { type: 'pickerRequested'; requestId: string }
  | { type: 'workspaceFailed'; requestId: string; message: string }
  | { type: 'attachmentsAdd'; files: WorkspaceFile[] }
  | { type: 'attachmentsSet'; files: ComposerState['attachments'] }
  | { type: 'requestFilesSet'; files: DraftRequestFile[]; readOnly?: boolean }
  | { type: 'attachmentReorder'; fullPath: string; beforePath?: string }
  | { type: 'attachmentRemove'; fullPath: string }
  | { type: 'dialogDraft'; requestId: string; text: string }
  /** session/new (`fresh`), a tab switch or a saved conversation was posted: wait for the host's `session/newResult` before touching the transcript. */
  | { type: 'newSessionRequested'; requestId: string; fresh?: boolean; activate?: string }
  | { type: 'chooseTab'; requestId: string; target: string }
  | { type: 'abandonTab'; requestId: string }
  | { type: 'editTabDraft'; sessionId: string; text: string; caret: number; previous?: SelectionRange; richDraft?: ReferenceDraft }
  | { type: 'consumeEditorPrefill'; payload: EditorPrefill; sent: boolean; target?: SendTarget }
  | { type: 'confirmRecipientPrefill'; payload: EditorPrefill; target?: SendTarget }
  /** A notice created by the page itself (nothing reached the host). */
  | { type: 'localNotice'; level: Level; message: string }
  | { type: 'chatUsageRequested'; id: string; sessionId: string }
  | { type: 'chatUsageFailed'; id: string; reason: 'error.hostUnavailable' | 'slash.usageTimedOut' }
  | { type: 'permissionAnswered'; requestId: string; outcome: RequestOutcome; at: number }
  | { type: 'dialogAnswered'; requestId: string; outcome: RequestOutcome; at: number }
  | { type: 'selectTarget'; target?: SendTarget }
  | { type: 'setIncludeEditorContext'; value: boolean }
  /** `/btw`: open a side topic, optionally with an already submitted first question. */
  | { type: 'btwOpen'; pending?: BtwPanel['pending'] }
  /** A follow-up question in the panel's topic. */
  | { type: 'btwAsk'; requestId: string; question: string }
  | { type: 'btwDraft'; text: string }
  | { type: 'btwClose' };

const BTW_STATUSES: readonly BtwStatus[] = ['running', 'complete', 'cancelled', 'error', 'interrupted'];

function btwTurn(value: unknown): BtwRecord | undefined {
  const turn = value as Partial<BtwRecord> | null | undefined;
  if (!turn || typeof turn.question !== 'string' || typeof turn.answer !== 'string' || !BTW_STATUSES.includes(turn.status as BtwStatus)) return undefined;
  return { id: '', leafId: null, question: turn.question, answer: turn.answer, status: turn.status as BtwStatus, createdAt: Number(turn.createdAt) || 0, updatedAt: Number(turn.updatedAt) || 0, ...(typeof turn.error === 'string' && turn.error ? { error: turn.error } : {}) };
}

/** An omp side-question record as the panel keeps it, or undefined when it is not one. */
function btwRecord(value: unknown): BtwRecord | undefined {
  const record = value as Partial<BtwRecord> | null | undefined;
  const first = btwTurn(record);
  if (!first || typeof record?.id !== 'string' || !record.id) return undefined;
  const followUps = Array.isArray(record.followUps) ? record.followUps.map(btwTurn).filter((turn): turn is BtwRecord => turn !== undefined).map(({ id: _id, leafId: _leafId, ...turn }) => turn) : [];
  return { ...first, id: record.id, leafId: typeof record.leafId === 'string' ? record.leafId : null, ...(followUps.length ? { followUps } : {}) };
}

/** A topic's turns in order: the record's own question, then its follow-ups. */
export function btwTurns(record: BtwRecord | undefined): BtwTurn[] {
  if (!record) return [];
  const { id: _id, leafId: _leafId, followUps, ...first } = record;
  return [first, ...(followUps ?? [])];
}

/** The record with the delta in its running turn, or undefined when that turn has ended. */
function appendBtwAnswer(record: BtwRecord, delta: string): BtwRecord | undefined {
  const followUps = record.followUps ?? [];
  const last = followUps.at(-1);
  if ((last ?? record).status !== 'running') return undefined;
  return last
    ? { ...record, followUps: [...followUps.slice(0, -1), { ...last, answer: last.answer + delta }] }
    : { ...record, answer: record.answer + delta };
}

/** The side-question panel of the conversation on screen. */
export const btwPanel = (state: AppState): BtwPanel | undefined => state.btwPanels.get(state.session?.sessionId ?? '');

/** Panels kept beyond those of open and background conversations: the least recently used of the others go first. */
const MAX_BTW_PANELS = 20;

function withBtw(state: AppState, panel: BtwPanel | undefined, id = state.session?.sessionId ?? ''): AppState {
  const btwPanels = new Map(state.btwPanels);
  btwPanels.delete(id);
  if (panel) btwPanels.set(id, panel);
  if (btwPanels.size > MAX_BTW_PANELS) {
    const live = new Set([id, ...[...state.tabs?.tabs ?? [], ...state.tabs?.backgroundSessions ?? []].map(row => row.sessionId)]);
    for (const key of btwPanels.keys()) {
      if (btwPanels.size <= MAX_BTW_PANELS) break;
      if (!live.has(key)) btwPanels.delete(key);
    }
  }
  return { ...state, btwPanels };
}

/** The engine that was answering is gone: no reply or final record follows, so the panel must not wait for one. */
function interruptBtw(panel: BtwPanel, error: string): BtwPanel {
  const { record, pending } = panel;
  const end = <T extends BtwTurn>(turn: T): T => turn.status === 'running' ? { ...turn, status: 'interrupted' } : turn;
  return { ...panel, pending: undefined, error: pending ? error : panel.error,
    record: record && { ...end(record), ...(record.followUps ? { followUps: record.followUps.map(end) } : {}) } };
}

/**
 * A turn of this UI is in progress, or omp reports a running agent (a reloaded page, a background-job wake-up).
 * Derived on purpose: `session.isStreaming` is never latched into `phase`, so it can not leave the composer stuck.
 */
export const isBusy = (state: AppState): boolean => state.replaying || state.pendingSends.length > 0 || state.phase !== 'idle' || state.session?.isStreaming === true;

// ---- Helpers ---------------------------------------------------------------------------------

const MAX_ULTRA_RUNS = 32;
const MAX_ULTRA_ENTRIES = 200;
const MAX_ULTRA_TOOL_CHARS = 8_000;
const MAX_ULTRA_TEXT_CHARS = 40_000;

/** A task that has ended takes no more changes, except a new start. */
function withUltraRun(state: AppState, { sessionId, taskId }: { sessionId: string; taskId: string }, change: (run: UltraWorkerRun) => UltraWorkerRun): AppState {
  if (state.session?.sessionId && sessionId !== state.session.sessionId) return state;
  const index = state.ultraWorkerRuns.findIndex(run => run.taskId === taskId && run.sessionId === sessionId);
  const run = state.ultraWorkerRuns[index];
  return run?.status === 'running' ? { ...state, ultraWorkerRuns: state.ultraWorkerRuns.with(index, change(run)) } : state;
}

function putUltraEntry(entries: UltraWorkerEntryItem[], index: number, entry: UltraWorkerEntryItem): UltraWorkerEntryItem[] {
  return index < 0 ? [...entries, entry].slice(-MAX_ULTRA_ENTRIES) : entries.with(index, entry);
}

/** No tool call outlives its worker. */
function endUltraRun(run: UltraWorkerRun, status: UltraWorkerStatus, endedAt: number): UltraWorkerRun {
  return { ...run, status, endedAt, entries: run.entries.map(entry => entry.kind === 'tool' && entry.state === 'running'
    ? { ...entry, state: status === 'completed' ? 'done' : 'error' } : entry) };
}

function updateUltraWorker(state: AppState, payload: UltraWorkerUpdatePayload, at: number): AppState {
  const { sessionId, promptId, taskId, workerIndex, kind, toolCallId } = payload;
  if (kind === 'start') {
    if (!taskId || (state.session?.sessionId && sessionId !== state.session.sessionId)) return state;
    const run: UltraWorkerRun = { sessionId, promptId, taskId, workerIndex, workerLabel: payload.workerLabel ?? '', status: 'running',
      assignment: payload.assignment ?? '', progressText: payload.progressText ?? '', tokens: payload.tokens ?? undefined,
      startedAt: payload.timestamp ?? at, entries: [] };
    const index = state.ultraWorkerRuns.findIndex(old => old.taskId === taskId);
    return { ...state, ultraWorkerRuns: index < 0 ? [...state.ultraWorkerRuns, run].slice(-MAX_ULTRA_RUNS) : state.ultraWorkerRuns.with(index, run) };
  }
  return withUltraRun(state, payload, old => {
    const run = { ...old, progressText: payload.progressText ?? old.progressText, tokens: payload.tokens ?? old.tokens };
    const text = payload.text ?? '';
    if (kind === 'end') {
      const status = payload.status && payload.status !== 'running' ? payload.status : payload.isError ? 'error' : 'completed';
      const ended = endUltraRun(run, status, payload.timestamp ?? at);
      if (!text) return ended;
      if (status !== 'completed') return { ...ended, entries: putUltraEntry(ended.entries, -1, { kind: 'status', text, isError: status === 'error' }) };
      return ended.entries.some(entry => entry.kind === 'assistant' && entry.text) ? ended
        : { ...ended, entries: putUltraEntry(ended.entries, -1, { kind: 'assistant', messageId: `${taskId}:result`, thinking: '', text: text.slice(0, MAX_ULTRA_TEXT_CHARS) }) };
    }
    if (kind === 'status' || !toolCallId) return run;
    const index = run.entries.findLastIndex(entry => entry.kind === 'tool' && entry.toolCallId === toolCallId);
    const found = run.entries[index];
    const known = found?.kind === 'tool' ? found : undefined;
    return { ...run, entries: putUltraEntry(run.entries, index, { kind: 'tool', toolCallId,
      toolName: payload.toolName || known?.toolName || '', toolArgs: payload.toolArgs ?? known?.toolArgs,
      // Like chat/toolUpdate, a text is the whole output so far, not a piece of it.
      output: kind === 'toolStart' ? '' : payload.text != null ? text.slice(0, MAX_ULTRA_TOOL_CHARS) : known?.output ?? '',
      state: kind !== 'toolEnd' ? 'running' : payload.isError ? 'error' : 'done' }) };
  });
}

function appendUltraDelta(state: AppState, payload: UltraWorkerDeltaPayload): AppState {
  const { messageId, delta } = payload;
  return withUltraRun(state, payload, old => {
    const run = { ...old, progressText: payload.progressText ?? old.progressText, tokens: payload.tokens ?? old.tokens };
    if (!messageId || !delta) return run;
    const index = run.entries.findLastIndex(entry => entry.kind === 'assistant' && entry.messageId === messageId);
    const found = run.entries[index];
    const entry = found?.kind === 'assistant' ? found : { kind: 'assistant' as const, messageId, thinking: '', text: '' };
    const field = payload.deltaKind === 'thinking' ? 'thinking' : 'text';
    const room = MAX_ULTRA_TEXT_CHARS - entry[field].length;
    return room <= 0 ? run : { ...run, entries: putUltraEntry(run.entries, index, { ...entry, [field]: entry[field] + delta.slice(0, room) }) };
  });
}

function replaceAt(items: TranscriptItem[], index: number, item: TranscriptItem): TranscriptItem[] {
  const next = items.slice();
  next[index] = item;
  return next;
}

const RELAY_STATUSES: readonly RelayStatus[] = ['sending', 'delivered', 'working', 'waiting', 'approval', 'done', 'failed', 'stopped', 'unknown'];
const relayStatusOf = (value: unknown): RelayStatus | undefined => RELAY_STATUSES.find(status => status === value);
/** A relayed message that ended (or whose end was never recorded) changes no more. */
export const relayEnded = (status: RelayStatus): boolean => status === 'done' || status === 'failed' || status === 'stopped' || status === 'unknown';
function relayTargetOf(value: unknown): SendTarget | undefined {
  if (!value || typeof value !== 'object' || !('kind' in value)) return undefined;
  const kind = value.kind, id = 'id' in value ? value.id : undefined;
  if (kind === 'main' && (id == null || id === '')) return { kind, id: '' };
  return (kind === 'agent' || kind === 'team') && typeof id === 'string' && id ? { kind, id } : undefined;
}

function relayDetail(status: RelayStatus, detail: unknown): string | undefined {
  if (typeof detail !== 'string' || !detail) return undefined;
  // Approval detail is a tool identifier, never permission arguments, notes, or a path.
  return status !== 'approval' || /^[A-Za-z][A-Za-z0-9_-]{0,63}$/.test(detail) ? detail : undefined;
}

function updateRelayApprovals(current: RelayApproval[], relay: NonNullable<UserItem['relay']>, target?: SendTarget, approvalId?: string): RelayApproval[] {
  const index = current.findIndex(entry => entry.relayId === relay.id);
  if (relay.status !== 'approval' || !relay.sessionId || !target || typeof approvalId !== 'string' || !approvalId)
    return index < 0 ? current : current.filter(entry => entry.relayId !== relay.id);
  const previous = current[index];
  if (previous?.sessionId === relay.sessionId && previous.approvalId === approvalId && previous.target.kind === target.kind && previous.target.id === target.id) return current;
  const entry = { relayId: relay.id, sessionId: relay.sessionId, approvalId, target };
  return index < 0 ? [...current, entry] : current.map((old, i) => i === index ? entry : old);
}

/** Index of the last item matching, searching from the end (streaming targets are near the tail). */
function findLastIndex(items: TranscriptItem[], predicate: (item: TranscriptItem) => boolean): number {
  for (let i = items.length - 1; i >= 0; i--) if (predicate(items[i]!)) return i;
  return -1;
}

// Host ids may repeat across turns (or after an omp restart), so events only ever target the *open* item with that id.
const findRunningTool = (items: TranscriptItem[], toolCallId: string): number =>
  findLastIndex(items, (it) => it.kind === 'tool' && it.state === 'running' && it.toolCallId === toolCallId);

/**
 * The card a `chat/toolEnd` completes: still running, or already marked interrupted because the turn/bridge ended first
 * (omp exit: the host reports the tool end after the turn end on older hosts). Completing it in place avoids a duplicate card.
 */
const findUnfinishedTool = (items: TranscriptItem[], toolCallId: string): number =>
  findLastIndex(items, (it) => it.kind === 'tool' && it.state !== 'done' && it.toolCallId === toolCallId);

/** The newest user message the host announced as prompt `promptId`. */
const findUserByPrompt = (items: TranscriptItem[], promptId: string): number =>
  findLastIndex(items, (it) => it.kind === 'user' && it.promptId === promptId);

/** Ends streaming messages and running tools whose turn is over (or whose omp session vanished). */
function finalizeInFlight(items: TranscriptItem[]): TranscriptItem[] {
  let changed = false;
  const next = items.map((item): TranscriptItem => {
    if (item.kind === 'assistant' && !item.done) {
      changed = true;
      return { ...item, done: true };
    }
    if (item.kind === 'tool' && item.state === 'running') {
      changed = true;
      return { ...item, state: 'interrupted' };
    }
    return item;
  });
  return changed ? next : items;
}

/** Removes a request from a queue; the "done" counter restarts once the queue is empty. */
function removeRequest<T extends { requestId: string }>(
  queue: T[],
  done: number,
  requestId: string,
): { queue: T[]; done: number } {
  const next = queue.filter((request) => request.requestId !== requestId);
  if (next.length === queue.length) return { queue, done };
  return { queue: next, done: next.length === 0 ? 0 : done + 1 };
}

/** Appends a generated item (notice, banner, ...) and bumps the key counter. */
function withItem(state: AppState, build: (key: string) => TranscriptItem, items = state.items): AppState {
  return { ...state, items: [...items, build(`n:${state.seq}`)], seq: state.seq + 1 };
}

function recoverInput(draft: ComposerState, item: Pick<UserItem, 'text' | 'attachments' | 'basket' | 'requestFiles' | 'target' | 'editorSnapshot' | 'noEditorContext' | 'readOnly'>): ComposerState {
  return applyReferenceEdit({ ...draft, attachments: item.basket ?? item.attachments ?? [], requestFiles: item.requestFiles,
    selectedTarget: item.target, editorSnapshot: item.editorSnapshot, noEditorContext: item.noEditorContext || !!item.requestFiles?.length || undefined, readOnly: item.readOnly }, restoreReferenceDraft(item.text));
}

/** Whether the next message takes the editor along: a captured one always, else the switch. */
export const includesEditorContext = ({ composer, includeEditorContext }: AppState): boolean =>
  !!composer.editorSnapshot || includeEditorContext && !composer.noEditorContext;

function settleSend(state: AppState, id?: string): AppState {
  if (!id || !state.admissions.has(id)) return state;
  const admissions = new Map(state.admissions);
  admissions.delete(id);
  return { ...state, admissions };
}

/** Never combine two submissions, even for the same recipient. The queue's existing recovery
 * action keeps a refusal separate from newer input, pending references and IME composition. */
function recoverSend(state: AppState, item: UserItem, failure?: UiErrorInfo): AppState {
  state = settleSend(state, item.clientMessageId);
  const tab = item.originTab;
  if (tab && tab !== state.composerTab) {
    const saved = state.drafts[tab];
    const draft = saved ?? emptyComposer;
    const restored = failure && hasDraftInput(draft)
      ? { ...draft, failedSends: [...(saved?.failedSends ?? []), { ...item, failed: failure }] }
      : recoverInput(draft, item);
    return { ...state, drafts: { ...state.drafts, [tab]: restored } };
  }
  const pendingQueued = state.pendingQueued.filter(entry => entry.clientMessageId !== item.clientMessageId);
  if (failure && hasDraftInput(state.composer)) {
    pendingQueued.push({ ...item, failed: failure });
    return { ...state, pendingQueued };
  }
  const composer = recoverInput(state.composer, item);
  return { ...state, pendingQueued, composer };
}

function rejectSend(state: AppState, item: UserItem, failure: UiErrorInfo): AppState {
  if (item.originTab && item.originTab !== state.composerTab) return recoverSend(state, item, failure);
  const pendingSends = state.pendingSends.filter(entry => entry.clientMessageId !== item.clientMessageId);
  const active = item.promptId !== undefined && item.promptId === state.activePromptId;
  return recoverSend({ ...state, pendingSends,
    items: state.items.filter(entry => entry.kind !== 'user' || entry.clientMessageId !== item.clientMessageId),
    activePromptId: active ? undefined : state.activePromptId,
    phase: active || state.phase === 'sending' ? pendingSends.length ? 'sending' : 'idle' : state.phase,
    sendError: failure.message }, item, failure);
}

function releaseInput(draft: ComposerState): ComposerState {
  return draft.composing ? applyReferenceEdit(draft, draft, false) : draft;
}

/** The input of chat tab `key`: the draft on screen stays with its own tab, `key`'s comes back (empty the first time). */
function draftFor(state: AppState, key: string): AppState {
  if (!state.composerTab) return { ...state, composerTab: key };
  if (key === state.composerTab) return state;
  const drafts = { ...state.drafts };
  const leaving: ComposerState = { ...releaseInput(state.composer), mention: null, pickerRequestId: undefined };
  const failedSends = state.pendingQueued.filter(item => item.failed);
  if (failedSends.length) drafts[state.composerTab] = { ...leaving, failedSends };
  else if (hasDraftInput(leaving)) drafts[state.composerTab] = leaving;
  else delete drafts[state.composerTab];
  const saved = drafts[key];
  const pendingQueued = saved?.failedSends ?? [];
  const composer = saved?.failedSends ? { ...saved, failedSends: undefined } : saved ?? emptyComposer;
  delete drafts[key];
  return { ...state, composer, composerTab: key, drafts, pendingSends: [], pendingQueued, dictation: null, dictationReply: null };
}

/** Save by confirmed workspace/session (not partner or tab position). Reuse the reducer's immutable item array. */
function rememberTab(state: AppState): AppState {
  const id = state.session?.sessionId;
  if (!id || state.tabActivation || state.warmReplaySessionId || state.replaying || state.tabs?.sessionId !== id || !sameRoot(state.tabs.root, state.session?.workingDirectory)) return state;
  const warmTabs = new Map(state.warmTabs);
  warmTabs.set(id, { items: state.items, truncated: state.replayTruncated, title: state.session?.sessionName || state.firstQuestionTitle });
  return { ...state, warmTabs };
}

/** Tab metadata can precede session/info; do not put its draft in the previous conversation while that snapshot is in flight. */
function draftForTabs(state: AppState): AppState {
  const tabs = state.tabs;
  if (!tabs || (state.session?.sessionId && tabs.sessionId !== state.session.sessionId) ||
    (state.session?.workingDirectory && !sameRoot(tabs.root, state.session.workingDirectory))) return state;
  if (!tabs.sessionId) return state;
  const key = tabs.sessionId;
  const next = draftFor(state, key);
  const open = new Set([key, ...(tabs.tabs ?? []).map(tab => tab.sessionId)]);
  let drafts = next.drafts;
  let prunedTabs: Map<string, TabTranscript> | undefined;
  for (const key of Object.keys(drafts)) if (!open.has(key)) {
    if (drafts === next.drafts) drafts = { ...drafts };
    delete drafts[key];
  }
  if (next.warmTabs) for (const id of next.warmTabs.keys()) if (!open.has(id))
    (prunedTabs ??= new Map(next.warmTabs)).delete(id);
  let admissions: Map<string, UserItem> | undefined;
  for (const [id, item] of next.admissions) if (item.originTab && !open.has(item.originTab))
    (admissions ??= new Map(next.admissions)).delete(id);
  return drafts === next.drafts && !prunedTabs && !admissions ? next
    : { ...next, drafts, warmTabs: prunedTabs ?? next.warmTabs, admissions: admissions ?? next.admissions };
}


/** A result can precede the tabs and session snapshots (in either order). Do not enable actions on the departed
 * conversation or post the next activation based on its old roster. A restored tab may have a new session id. */
function settleTabActivation(state: AppState): AppState {
  const move = state.tabActivation;
  if (!move || move.stage === 'pending') return state;
  const tabs = state.tabs;
  const id = state.session?.sessionId;
  if (move.stage === 'completed') {
    if (!id || id === move.from || !tabs || tabs.sessionId !== id || !sameRoot(tabs.root, state.session?.workingDirectory)) return state;
    if (state.warmReplaySessionId ? id !== state.warmReplaySessionId : id !== move.posted && tabs.tabs.some(row => row.sessionId === move.posted)) return state;
  }
  if (state.session?.recoveryStatus === 'restoring') return state;
  const target = move.desired;
  if (target !== move.posted && tabs && target !== id && tabs.tabs.some(tab => tab.sessionId === target)) {
    return move.stage === 'next' ? state : { ...state, tabActivation: { ...move, stage: 'next' } };
  }
  return { ...state, tabActivation: undefined };
}

/** A tab in transit has its own editable preview; never apply an insertion to the intermediate session behind it. */
function shownDraftId(state: AppState): string {
  return (state.tabActivation ? state.tabActivation.desired : state.warmReplaySessionId) ?? state.composerTab;
}

function updateTabDraft(state: AppState, id: string, edit: (draft: ComposerState) => ComposerState, allowHidden = false): AppState {
  if (!allowHidden && id !== shownDraftId(state)) return state;
  const live = id === state.composerTab;
  const draft = live ? state.composer : Object.hasOwn(state.drafts, id) ? state.drafts[id]! : emptyComposer;
  const composer = edit(draft);
  return composer === draft ? state : live ? { ...state, composer } : { ...state, drafts: { ...state.drafts, [id]: composer } };
}

function queueReferences(state: AppState, id: string, references: readonly PendingReference[]): AppState {
  return updateTabDraft(state, id, draft => ({ ...draft, pendingReferences: draft.pendingReferences?.concat(references) ?? references }));
}

function confirmedDraftSession(state: AppState): string | undefined {
  const id = state.session?.sessionId, tabs = state.tabs;
  return id && id === state.composerTab && tabs?.sessionId === id && !tabs.pendingAction && sameRoot(tabs.root, state.session?.workingDirectory) ? id : undefined;
}

export function editorSession(state: AppState): string | undefined {
  if (state.pendingNewSession || state.switchingFrom !== undefined || state.tabActivation || state.warmReplaySessionId || state.pendingMessageAction || state.replaying) return undefined;
  return confirmedDraftSession(state);
}

function settleEditorSession(state: AppState): AppState {
  if (state.switchingFrom === undefined && !state.editorPrefills.length) return state;
  const id = confirmedDraftSession(state);
  if (!id || state.pendingNewSession || state.pendingMessageAction || state.tabActivation || (state.warmReplaySessionId && id !== state.warmReplaySessionId)) return state;
  if (state.switchingFrom !== undefined) {
    if (id === state.switchingFrom) return state;
    state = { ...state, switchingFrom: undefined };
  }
  if (!state.editorPrefills.length) return state;
  // Never park a stale invocation for a future visit. Bind legacy commands as soon as the selection is known.
  if (state.editorPrefills.every(payload => payload.sessionId === id)) return state;
  return { ...state, editorPrefills: state.editorPrefills.flatMap(payload =>
    payload.sessionId === id ? [payload] : payload.sessionId === undefined ? [{ ...payload, sessionId: id }] : []) };
}

/**
 * What a completed session change clears: the transcript, the turn in progress and every question that waits for an answer; for a
 * `fresh` (new) conversation also the context basket.
 * Keep the latest session/info: the host may have already published the new session before its correlated result.
 */
function clearedForNewSession(state: AppState, fresh: boolean): AppState {
  return {
    ...state,
    composer: fresh && !state.tabs ? { ...state.composer, attachments: [], fileError: undefined } : state.composer,
    items: [],
    relayApprovals: [],
    ultraWorkerRuns: [],
    firstQuestionTitle: undefined,
    pendingSends: [],
    // Session info may arrive before or after this result. draftFor transfers failures with their tab.
    pendingQueued: state.pendingQueued.filter(item => item.failed),
    sendError: undefined,
    replaying: false,
    replayTruncated: false,
    olderHistory: null,
    olderPrependSeq: 0,
    phase: 'idle',
    activePromptId: undefined,
    dictation: null,
    dictationReply: null,
    permissions: [],
    dialogs: [],
    permissionDone: 0,
    dialogDone: 0,
  };
}

/** The tabs already follow `session` and still list the conversation `before` it, as a tab or a background conversation. */
function leftOpen(tabs: TabsState | null, before: string, session: SessionInfoPayload): boolean {
  return !!tabs && tabs.sessionId === session.sessionId && sameRoot(tabs.root, session.workingDirectory)
    && (tabs.tabs.some(row => row.sessionId === before) || !!tabs.backgroundSessions?.some(row => row.sessionId === before));
}

// ---- Assistant stream ------------------------------------------------------------------------

const findOpenAssistant = (items: TranscriptItem[], messageId: string): number =>
  findLastIndex(items, (it) => it.kind === 'assistant' && !it.done && it.messageId === messageId);

const newAssistant = (key: string, messageId: string, promptId?: string): AssistantItem => ({
  kind: 'assistant',
  key,
  messageId,
  promptId,
  text: '',
  thinking: '',
  done: false,
});

function startAssistant(state: AppState, { messageId, timestamp }: HostToUi['chat/assistantStart']): AppState {
  if (!messageId || findOpenAssistant(state.items, messageId) >= 0) return state;
  return withItem(state, key => ({ ...newAssistant(key, messageId, state.activePromptId), timestamp }));
}

/** Only mutate a fresh item. Clip each piece independently: an exact fit is not a cut, even at a high surrogate. */
function appendAssistantPiece(draft: AssistantItem, kind: 'text' | 'thinking', piece: string, room = MAX_ASSISTANT_CHARS - draft[kind].length): void {
  if (piece.length > room) {
    piece = piece.slice(0, room);
    if (piece.length > 0) {
      const last = piece.charCodeAt(piece.length - 1);
      if (last >= 0xd800 && last <= 0xdbff) piece = piece.slice(0, -1);
    }
    if (kind === 'thinking') draft.thinkingTruncated = true;
    else draft.textTruncated = true;
  }
  draft[kind] += piece;
}

function narrateAssistant(state: AppState, { messageId, text }: HostToUi['chat/assistantNarration']): AppState {
  if (!messageId || typeof text !== 'string' || !text) return state;
  const index = findOpenAssistant(state.items, messageId);
  if (index < 0) return state;
  const item = state.items[index] as AssistantItem;
  // Move only the exact suffix from thinking to the answer; a capped answer keeps both unchanged.
  if (item.textTruncated || !item.thinking.endsWith(text)) return state;
  const thinking = item.thinking.slice(0, item.thinking.length - text.length).trimEnd();
  const next = { ...item, thinking };
  const answer = text.trim();
  if (answer) {
    const joined = item.text ? `\n\n${answer}` : answer;
    appendAssistantPiece(next, 'text', joined, Math.max(0, MAX_ASSISTANT_CHARS - item.text.length));
  }
  return { ...state, items: replaceAt(state.items, index, next) };
}

function endAssistant(state: AppState, payload: HostToUi['chat/assistantEnd']): AppState {
  const { messageId, stopReason, errorMessage, outputTokens, generationDurationMs, estimated } = payload;
  if (!messageId) return state;
  const index = findOpenAssistant(state.items, messageId);
  if (index < 0) {
    if (!errorMessage && outputTokens === undefined && generationDurationMs === undefined) return state;
    // Turn end / bridge state may have finalized the bubble before its final metadata arrived.
    const last = findLastIndex(state.items, it => it.kind === 'assistant' && it.messageId === messageId);
    if (last >= 0) {
      const prev = state.items[last] as AssistantItem;
      const patched: AssistantItem = {
        ...prev,
        outputTokens: outputTokens ?? prev.outputTokens,
        estimated: outputTokens === undefined ? prev.estimated : estimated,
        generationDurationMs: generationDurationMs ?? prev.generationDurationMs,
        stopReason: stopReason ?? prev.stopReason,
        errorMessage: prev.errorMessage ?? errorMessage,
      };
      return { ...state, items: replaceAt(state.items, last, patched) };
    }
    return errorMessage ? withItem(state, key => ({ ...newAssistant(key, messageId, state.activePromptId), done: true, stopReason, errorMessage, outputTokens, generationDurationMs, estimated })) : state;
  }
  const item = state.items[index] as AssistantItem;
  // A message that only carried tool calls has nothing to show: drop the empty shell.
  if (!item.text && !item.thinking && !errorMessage) {
    return { ...state, items: state.items.filter((_, i) => i !== index) };
  }
  return { ...state, items: replaceAt(state.items, index, { ...item, done: true, stopReason, errorMessage, outputTokens, generationDurationMs, estimated }) };
}

/** A draft belongs exclusively to one contiguous run. Release it before any other event can snapshot the transcript. */
function applyHostBatch(state: AppState, batch: Stamped[]): AppState {
  let draft: AssistantItem | undefined;
  return batch.reduce((current, { msg, at }) => {
    if (msg.type !== 'chat/assistantDelta') {
      draft = undefined;
      return applyHost(current, msg, at);
    }

    const { messageId, kind, delta } = msg.payload;
    if (draft && draft.messageId !== messageId) draft = undefined;
    if (!messageId || !delta || (kind !== 'text' && kind !== 'thinking')) return current;
    if (!draft) {
      const index = findOpenAssistant(current.items, messageId);
      if (index < 0) {
        // A delta without a preceding assistantStart opens the message implicitly.
        current = withItem(current, key => newAssistant(key, messageId, current.activePromptId));
        draft = current.items[current.items.length - 1] as AssistantItem;
      } else {
        const item = current.items[index] as AssistantItem;
        if (kind === 'thinking' ? item.thinkingTruncated : item.textTruncated) return current;
        draft = { ...item };
        current = { ...current, items: replaceAt(current.items, index, draft) };
      }
    } else if (kind === 'thinking' ? draft.thinkingTruncated : draft.textTruncated) {
      return current;
    }
    appendAssistantPiece(draft, kind, delta);
    return current;
  }, state);
}

// ---- Reducer ---------------------------------------------------------------------------------

function applyHost(state: AppState, msg: Exclude<HostMessage, { type: 'chat/assistantDelta' }>, at: number): AppState {
  switch (msg.type) {
    case 'chat/relayApprovalReply': // Live request bodies are consumed only by their mounted permission card.
    case 'composer/prediction': return state;
    case 'conversation/tabsState': return draftForTabs({ ...state, tabs: msg.payload });
    case 'chat/messageTarget': {
      const target = msg.payload;
      if (!target.sessionId || target.sessionId !== state.session?.sessionId || !target.bubbleId
        || (target.role !== 'user' && target.role !== 'assistant')) return state;
      const index = findLastIndex(state.items, it => it.kind === 'sessionReset' || (it.kind === target.role
        && (it.kind === 'user' ? it.promptId : it.messageId) === target.bubbleId));
      const item = state.items[index];
      if (item?.kind !== target.role || (item.kind === 'user' && item.withdrawn)) return state;
      return { ...state, items: replaceAt(state.items, index, { ...item, actionTarget: target }) };
    }
    case 'chat/messageActionResult': {
      const { requestId, ok, error, rewindText, rewindRequestFiles, rewindAttachments, rewindReadOnly } = msg.payload;
      if (!requestId || requestId !== state.pendingMessageAction) return state;
      const composer = ok && rewindText != null && !hasDraftInput(state.composer)
        ? recoverInput(state.composer, { text: rewindText, requestFiles: rewindRequestFiles?.map(requestFileFromPayload),
          readOnly: rewindReadOnly || undefined, attachments: rewindAttachments?.map(file => fileFromAttachment(file.path)) })
        : state.composer;
      const next = { ...state, pendingMessageAction: undefined, composer };
      return ok ? next : withItem(next, key => ({ kind: 'notice', key, level: 'error', message: error || makeTranslate(state.locale)('bubble.failed') }));
    }
    case 'chat/queueState': return { ...state, queue: msg.payload };
    case 'agents/historyState': return { ...state, agentHistory: msg.payload };
    case 'conversation/tabReply': {
      const conversationReplies = [...state.conversationReplies.filter(reply => reply.requestId !== msg.payload.requestId), msg.payload].slice(-40);
      if (!state.tabActivation && msg.payload.requestId && msg.payload.requestId === state.pendingNewSession) {
        const cleared = { ...state, conversationReplies, pendingNewSession: undefined, switchingFrom: undefined, editorPrefills: [], newConversationRequest: undefined };
        return msg.payload.ok ? cleared : withItem(cleared, key => ({ kind: 'notice', key, level: 'error', message: msg.payload.error || makeTranslate(state.locale)('conversation.failed') }));
      }
      return { ...state, conversationReplies };
    }
    case 'chat/queueReply':
    case 'agents/historyReply': return { ...state, conversationReplies: [...state.conversationReplies.filter(reply => reply.requestId !== msg.payload.requestId), msg.payload].slice(-40) };
    case 'chat/queued': {
      const id = msg.payload.clientMessageId;
      if (state.replaying && !state.admissions.has(id)) return state;
      state = settleSend(state, id);
      const pendingSends = state.pendingSends.filter(item => item.clientMessageId !== id);
      return { ...state, pendingSends, pendingQueued: state.pendingQueued.filter(item => item.clientMessageId !== id), items: state.items.filter(item => item.kind !== 'user' || item.clientMessageId !== id), phase: state.phase === 'sending' && !pendingSends.length ? 'idle' : state.phase };
    }
    case 'session/historyState':
      return !state.tabActivation && msg.payload.error && msg.payload.requestId != null && msg.payload.requestId === state.pendingNewSession
        ? { ...state, pendingNewSession: undefined, switchingFrom: undefined, editorPrefills: [], newConversationRequest: undefined } : state;
    case 'tools/state': case 'tools/reply': case 'skills/state': case 'skills/reply': case 'mcp/state': case 'mcp/reply': case 'catalog/state': case 'catalog/reply': case 'rules/state': case 'rules/reply':
    case 'hooks/state': case 'hooks/reply':
      return state; // ToolsTab owns these correlated snapshots.
    case 'remote/state':
      return state; // useRemoteChannels (App) owns the messenger state and its command answers.
    case 'commands/state':
      return { ...state, commands: msg.payload };
    case 'workspace/agentPlanResult':
    case 'workspace/agentPlanPageResult':
    case 'knowledge/state':
    case 'agentHooks/state':
    case 'workspace/goalState':
    case 'workspace/goalRequest':
    case 'workspace/tokenCount':
    case 'workspace/hooksState':
    case 'workspace/backgroundState':
    case 'advisors/state':
    case 'advisors/reply':
    case 'workspace/problemsState':
    case 'workspace/problemsReply':
    case 'workspace/codeReviewState':
    case 'workspace/terminalTrace':
    case 'workspace/terminalState':
    case 'workspace/interactiveState':
    case 'feedback/state':
    case 'feedback/imageResult':
    case 'workspace/isolationState':
      return state; // The corresponding panels own these snapshots.
    case 'engine/info':
      return state; // Not shown.
    case 'workspace/trustState': {
      const trust = msg.payload;
      if (!sameRoot(trust.root, state.session?.workingDirectory || state.tabs?.root)) return state;
      return { ...state, trustRequired: trust.required && !trust.trusted ? trust : undefined };
    }
    case 'composer/prefill': {
      const source = msg.payload?.sessionId;
      if (source != null && (typeof source !== 'string' || !source.trim())) return state;
      const confirmed = editorSession(state);
      if (source && confirmed && source !== confirmed) return state;
      const payload = boundedPrefill(msg.payload);
      if (!payload) return confirmed ? { ...state, composer: { ...state.composer, fileError: makeTranslate(state.locale)('composer.invalidPrefill') } } : state;
      const intended = state.tabActivation ? state.tabActivation.desired : state.warmReplaySessionId;
      const sessionId = source ?? intended ?? confirmed;
      return { ...state, editorPrefills: [...state.editorPrefills, { ...payload, sessionId }] };
    }
    case 'knowledge/draft': {
      const payload = boundedKnowledgeDraft(msg.payload);
      return payload ? { ...state, knowledgeDraft: { payload, seq: (state.knowledgeDraft?.seq ?? 0) + 1 } } : state;
    }
    case 'session/fastResult':
      return state; // The fast-mode toggle waits for its own answer; session/info carries the state.
    case 'session/modeResult':
      return { ...state, modeResult: msg.payload };
    case 'host/editorFollow':
      // VS also broadcasts these options without a request ID. Keep the acknowledgement if a broadcast
      // follows it in the same host batch, or the toolbar stays disabled until its reply timeout.
      return { ...state, editorFollow: msg.payload.requestId || !state.editorFollow?.requestId ? msg.payload :
        { ...msg.payload, requestId: state.editorFollow.requestId, error: state.editorFollow.error } };
    case 'host/hello': {
      const hello = msg.payload;
      return {
        ...state,
        hello,
        locale: localeFromHost(hello.locale),
        includeEditorContext: state.contextChosen ? state.includeEditorContext : hello.includeEditorContextByDefault !== false,
      };
    }

    case 'bridge/state': {
      const bridge = { ...msg.payload, since: at };
      // A new connection starts without any open turn (the previous one's end was reported before the process went away).
      if (bridge.state === 'running') {
        return { ...state, bridge, activePromptId: state.phase === 'idle' ? undefined : state.activePromptId };
      }
      // Any other state means the omp session is gone: drop in-flight work and unanswerable questions. `activePromptId` stays
      // so the host's turn end for the interrupted turn (it may follow this state) is still recognised as that turn's end.
      // A pending new-session request is given up too: nobody is left to answer it (late correlated results are ignored).
      // A tab that comes back reports its engine before its session/info: the conversation just left keeps its side question.
      const panel = state.warmReplaySessionId && state.warmReplaySessionId !== state.session?.sessionId ? undefined : btwPanel(state);
      if (panel) state = withBtw(state, interruptBtw(panel, makeTranslate(state.locale)('error.hostUnavailable')));
      return {
        ...state,
        bridge,
        chatUsage: state.chatUsage?.pending ? finishChatUsage(state.chatUsage, makeTranslate(state.locale)('error.hostUnavailable'), true) : state.chatUsage,
        phase: 'idle',
        relayApprovals: [],
        pendingSends: [],
        pendingQueued: state.pendingQueued.map(item => item.failed ? item : { ...item, failed: { code: 'queue_unconfirmed', message: makeTranslate(state.locale)('queue.unconfirmed'), retryable: false } }),
        composer: { ...releaseInput(state.composer), mention: null, pickerRequestId: undefined },
        pendingNewSession: undefined,
        switchingFrom: undefined, editorPrefills: [],
        tabActivation: undefined,
        warmTabs: undefined, warmReplaySessionId: undefined,
        pendingMessageAction: undefined,
        olderHistory: state.olderHistory ? { ...state.olderHistory, loading: false, requestId: undefined } : null,
        newConversationRequest: undefined,
        dictation: state.dictation ? { ...state.dictation, state: 'idle' } : null,
        dictationReply: null,
        session: state.session ? { ...state.session, isStreaming: false } : state.session,
        ultraWorkerRuns: state.ultraWorkerRuns.map(run => run.status === 'running' ? endUltraRun(run, 'cancelled', at) : run),
        // A direct send still waiting for its turn: the bubble says so, and the host's correlated rejection can still restore it.
        items: finalizeInFlight(state.pendingSends.length === 0 ? state.items : state.items.map(item => item.kind === 'user' && item.promptId === undefined && !item.failed
          && state.pendingSends.some(entry => entry.clientMessageId === item.clientMessageId)
          ? { ...item, failed: { code: 'send_unconfirmed', message: makeTranslate(state.locale)('msg.sendUnconfirmed'), retryable: false } } : item)),
        permissions: [],
        dialogs: [],
        permissionDone: 0,
        dialogDone: 0,
      };
    }

    case 'theme/changed':
      return state; // applied to the document by the message pump, not part of the reducer state

    case 'setup/state': {
      // The answer to a command is kept by its id: a later state (posted on its own, even in the same batch) must not hide it.
      const { requestId, error } = msg.payload;
      const failure = typeof error === 'string' && error ? error : undefined;
      const setupReplies = typeof requestId === 'string' && requestId ? recordReply(state.setupReplies, requestId, failure) : state.setupReplies;
      const setup = normalizeSetup(msg.payload);
      const chatUsage = state.chatUsage?.pending ? receiveChatUsage(state.chatUsage, setup, requestId, failure, state.locale, at) : state.chatUsage;
      return { ...state, setup, setupReplies, chatUsage };
    }

    case 'session/info': {
      const session = msg.payload;
      const before = state.session?.sessionId;
      const workspaceChanged = state.session?.workingDirectory !== undefined && session.workingDirectory !== undefined
        && !sameRoot(state.session.workingDirectory, session.workingDirectory);
      if (workspaceChanged) state = { ...clearedForNewSession(state, false), composer: emptyComposer, composerTab: '', drafts: {}, admissions: new Map(), pendingQueued: [], warmTabs: undefined, warmReplaySessionId: undefined, chatUsage: undefined,
        tabs: state.tabs && sameRoot(state.tabs.root, session.workingDirectory) ? state.tabs : null,
        trustRequired: undefined,
        queue: { items: [], paused: false }, agentHistory: { entries: [], truncated: false }, conversationReplies: [],
        pendingMessageAction: undefined,
        pendingNewSession: undefined, switchingFrom: undefined, newConversationRequest: undefined, tabActivation: undefined, editorPrefills: [], btwPanels: new Map(), basketTokens: null };
      const restarted = before !== undefined && session.sessionId !== undefined && before !== session.sessionId;
      // The page left `before`, still open elsewhere, for another conversation. A request given up at a disconnection has no result that
      // clears what belongs to `before`; an engine that restarts in place leaves no such tab.
      if (restarted && leftOpen(state.tabs, before, session)) state = clearedForNewSession(state, false);
      // isStreaming is read through isBusy(); it is never latched into `phase`.
      let next: AppState = { ...state, session,
        relayApprovals: before === session.sessionId ? state.relayApprovals : [],
        firstQuestionTitle: before === session.sessionId ? state.firstQuestionTitle : undefined,
        olderHistory: before === session.sessionId ? state.olderHistory : null,
        sendError: restarted ? undefined : state.sendError,
        ultraWorkerRuns: state.ultraWorkerRuns.length && (workspaceChanged || restarted || !hasUltra(session.mode?.mode)) ? [] : state.ultraWorkerRuns,
        dictation: restarted ? null : state.dictation, dictationReply: restarted ? null : state.dictationReply };
      if ((before !== session.sessionId || workspaceChanged) && session.sessionId) next = draftForTabs(draftFor(next, session.sessionId));
      // Only a conversation that stayed live goes on with its side question. Reopened by another engine, nobody answers it any more.
      const panel = before !== session.sessionId && session.sessionId !== state.warmReplaySessionId ? btwPanel(next) : undefined;
      if (panel) next = withBtw(next, interruptBtw(panel, makeTranslate(state.locale)('error.hostUnavailable')));
      // omp continues in another session (restart, `/new`): mark the boundary, what is above is not part of its context.
      if (restarted && state.items.length > 0 && state.items[state.items.length - 1]!.kind !== 'sessionReset') {
        return withItem(next, (key) => ({ kind: 'sessionReset', key }));
      }
      return next;
    }

    case 'chat/replayBegin':
      return { ...state, items: [], relayApprovals: [], ultraWorkerRuns: [], phase: 'idle', activePromptId: undefined, replaying: true, replayTruncated: msg.payload.truncated === true, olderHistory: null, olderPrependSeq: 0 };

    case 'chat/olderHistory': {
      const { sessionId, cursor, remaining } = msg.payload;
      if (!sessionId || sessionId !== state.session?.sessionId || typeof cursor !== 'number' || !Number.isInteger(cursor) || cursor <= 0) {
        return state.olderHistory ? { ...state, olderHistory: null } : state;
      }
      return {
        ...state,
        firstQuestionTitle: undefined,
        olderHistory: { sessionId, cursor, remaining: typeof remaining === 'number' && remaining >= 0 ? remaining : cursor, loading: false },
      };
    }

    case 'chat/olderLoaded': {
      const { requestId, sessionId, ok, stale, nextCursor, remaining, frames } = msg.payload;
      const current = state.olderHistory;
      if (!current || !requestId || current.requestId !== requestId) return state;
      if (!sessionId || sessionId !== state.session?.sessionId || sessionId !== current.sessionId) return { ...state, olderHistory: null };
      if (!ok) return { ...state, olderHistory: stale ? null : { ...current, loading: false, requestId: undefined } };
      const scratch: AppState = {
        ...initialState,
        locale: state.locale,
        session: state.session,
        seq: state.seq,
        replaying: true,
      };
      const stamped: Stamped[] = [];
      if (Array.isArray(frames)) {
        for (const raw of frames) {
          const normalized = normalizeHostMessage(raw);
          if (normalized && normalized.type.startsWith('chat/')
            && normalized.type !== 'chat/replayBegin' && normalized.type !== 'chat/replayEnd'
            && normalized.type !== 'chat/olderHistory' && normalized.type !== 'chat/olderLoaded') {
            stamped.push({ msg: normalized, at });
          }
        }
      }
      const reduced = applyHostBatch(scratch, stamped);
      const existingKeys = new Set(state.items.map(item => item.key));
      const prepended = reduced.items.filter(item => !existingKeys.has(item.key));
      const cursor = typeof nextCursor === 'number' && Number.isInteger(nextCursor) && nextCursor > 0 ? nextCursor : 0;
      const nextOlder: OlderHistoryState | null = cursor > 0
        ? { sessionId, cursor, remaining: typeof remaining === 'number' && remaining >= 0 ? remaining : cursor, loading: false }
        : null;
      return {
        ...state,
        items: prepended.length > 0 ? [...prepended, ...state.items] : state.items,
        seq: reduced.seq,
        olderPrependSeq: prepended.length > 0 ? state.olderPrependSeq + 1 : state.olderPrependSeq,
        olderHistory: nextOlder,
      };
    }

    case 'chat/replayEnd': {
      // The host may not have accepted a just-posted send when it took the replay snapshot. Put only still-unmatched
      // optimistic bubbles back at the tail, and keep waiting for their own turnStarted rather than an old replayed end.
      const missing = state.pendingSends.filter((send) => !state.items.some((item) => item.kind === 'user' && item.clientMessageId === send.clientMessageId));
      return {
        ...state,
        items: missing.length > 0 ? [...state.items, ...missing] : state.items,
        replaying: false,
        warmReplaySessionId: state.replaying && state.session?.sessionId === state.warmReplaySessionId ? undefined : state.warmReplaySessionId,
        replayRevision: state.replayRevision + 1,
        phase: state.activePromptId !== undefined ? 'running' : state.pendingSends.length > 0 ? 'sending' : 'idle',
      };
    }

    case 'workspace/files': {
      const composer = receiveFiles(state.composer, msg.payload);
      return composer === state.composer ? state : { ...state, composer };
    }

    case 'ui/pasteFilesResult': {
      const { requestId, sessionId, files, error } = msg.payload;
      const live = sessionId === state.composerTab;
      const owner = live ? state.composer : state.drafts[sessionId];
      if (!owner) return state;
      const slot = owner.references?.find(span => 'pasteId' in span && span.pasteId === requestId);
      const waiting = owner.pendingReferences?.find(ref => 'pasteId' in ref && ref.pasteId === requestId);
      const reservation = slot ?? waiting;
      if (!reservation || !('pasteId' in reservation) || reservation.files !== undefined) return state;
      const result = Array.isArray(files) ? files.filter(validInlineFile) : [];
      const composer = slot ? { ...owner, fileError: error, references: owner.references!.map(span => span === slot ? { ...span, files: result } : span) }
        : { ...owner, fileError: error, pendingReferences: owner.pendingReferences!.map(ref => ref === waiting ? { ...ref, files: result } : ref) };
      return live ? { ...state, composer } : { ...state, drafts: { ...state.drafts, [sessionId]: composer } };
    }

    case 'chat/turnStarted': {
      const { clientMessageId, promptId, text, attachments, requestFiles, editorContext, hasEditorContext, readOnly, team, agent, agentInstance, main } = msg.payload;
      // A restored one with no agent/team/instance went to the conversation itself.
      const target: SendTarget | undefined = team ? { kind: 'team', id: team } : agent ? { kind: 'agent', id: agent } : agentInstance ? { kind: 'instance', id: agentInstance } : main ? { kind: 'main', id: '' } : undefined;
      if (!promptId) return state;
      let next = state;
      const index = findLastIndex(state.items, (it) => it.kind === 'user' && (clientMessageId ? it.clientMessageId === clientMessageId : it.promptId === promptId));
      const item = state.items[index];
      if (item?.kind === 'user') {
        // The host may have re-resolved a moved symbol or confirmed the actual destination.
        next = { ...next, items: replaceAt(next.items, index, { ...item, timestamp: msg.payload.timestamp ?? item.timestamp,
          target: target ?? item.target, requestFiles: requestFiles?.map(requestFileFromPayload) ?? item.requestFiles,
          readOnly: readOnly || item.readOnly, hasEditorContext, editorContext, promptId, failed: undefined }) };
      } else {
        const pending = clientMessageId ? state.admissions.get(clientMessageId) : undefined;
        if (pending) next = { ...next, items: [...next.items, { ...pending, timestamp: msg.payload.timestamp ?? pending.timestamp,
          target: target ?? pending.target, requestFiles: requestFiles?.map(requestFileFromPayload) ?? pending.requestFiles,
          readOnly: readOnly || pending.readOnly, hasEditorContext, editorContext, promptId, failed: undefined }] };
        else if (typeof text === 'string' || attachments?.length) {
          next = withItem(next, (key) => ({
            kind: 'user', key, clientMessageId: clientMessageId ?? promptId, promptId, text: text ?? '', target, editorContext, hasEditorContext, readOnly,
            timestamp: msg.payload.timestamp,
            attachments: attachments?.filter((entry) => typeof entry?.path === 'string').map((entry) => fileFromAttachment(entry.path)),
            requestFiles: requestFiles?.map(requestFileFromPayload),
          }));
        }
      }
      next = { ...next, pendingQueued: next.pendingQueued.filter(entry => entry.clientMessageId !== clientMessageId) };
      const pendingSends = next.pendingSends.filter((entry) => entry.clientMessageId !== clientMessageId);
      // A busy-rejected second prompt never takes over the turn represented by the first prompt.
      if (next.activePromptId !== undefined && next.activePromptId !== promptId) return { ...next, pendingSends };
      if (!next.firstQuestionTitle && !next.replayTruncated && !next.olderHistory && next.session?.sessionId) {
        const prompt = item?.kind === 'user' ? item.text : text;
        next.firstQuestionTitle = prompt?.trim().replace(/[\s\x00-\x1f\x7f]+/g, ' ').slice(0, 120) || undefined;
      }
      // A repeated start of the running turn keeps its workers.
      return { ...next, pendingSends, phase: 'running', activePromptId: promptId, ultraWorkerRuns: next.activePromptId === promptId ? next.ultraWorkerRuns : [] };
    }

    case 'chat/subagentAccepted': {
      const { messageId, clientMessageId, text, agentInstance, attachments, requestFiles, editorContext } = msg.payload;
      if (!messageId || !agentInstance || state.items.some(item => item.kind === 'user' && item.promptId === messageId)) return state;
      const target: SendTarget = { kind: 'instance', id: agentInstance };
      const index = findLastIndex(state.items, item => item.kind === 'user' && item.clientMessageId === clientMessageId);
      const pending = clientMessageId ? state.admissions.get(clientMessageId) : undefined;
      state = settleSend(state, clientMessageId);
      const base: UserItem = index >= 0 ? state.items[index] as UserItem : pending ?? {
        kind: 'user', key: `u:${messageId}`, clientMessageId: clientMessageId ?? messageId, text,
        attachments: attachments?.filter(entry => typeof entry?.path === 'string').map(entry => fileFromAttachment(entry.path)) };
      const accepted: UserItem = { ...base, timestamp: msg.payload.timestamp ?? base.timestamp, promptId: messageId, target, editorContext,
        requestFiles: requestFiles?.map(requestFileFromPayload) ?? base.requestFiles, subagentAccepted: true, failed: undefined };
      const pendingSends = state.pendingSends.filter(item => item.clientMessageId !== clientMessageId);
      const pendingQueued = state.pendingQueued.filter(item => item.clientMessageId !== clientMessageId);
      return { ...state, items: index >= 0 ? replaceAt(state.items, index, accepted) : [...state.items, accepted],
        pendingSends, pendingQueued,
        phase: state.activePromptId !== undefined ? state.phase : pendingSends.length > 0 ? 'sending' : 'idle' };
    }

    case 'chat/teamMessage': {
      const { id, teamId, from, to, text, fromRole, toRole, messageKind, timestamp } = msg.payload;
      if (typeof id !== 'string' || !id || typeof teamId !== 'string' || !teamId ||
        typeof from !== 'string' || !from || typeof to !== 'string' || !to || typeof text !== 'string' || !text.trim()) return state;
      const key = `team:${id}`;
      if (state.items.some(item => item.key === key)) return state;
      return { ...state, items: [...state.items, { kind: 'teamMessage', key, id, teamId, from, to, text,
        messageKind: messageKind === 'result' ? 'result' : undefined, timestamp: typeof timestamp === 'number' && Number.isFinite(timestamp) ? timestamp : undefined,
        fromRole: typeof fromRole === 'string' ? fromRole : undefined, toRole: typeof toRole === 'string' ? toRole : undefined }] };
    }

    case 'chat/relaySent': {
      const { relayId, clientMessageId, text, attachments, requestFiles, detail, sessionId } = msg.payload;
      const status = relayStatusOf(msg.payload.status); const target = relayTargetOf(msg.payload.target);
      // Each delivery once: a repeated entry (a replay after a restore) changes nothing.
      if (typeof relayId !== 'string' || !relayId || typeof text !== 'string' || !status || !target || state.items.some(item => item.kind === 'user' && item.relay?.id === relayId)) return state;
      const index = clientMessageId ? findLastIndex(state.items, item => item.kind === 'user' && item.clientMessageId === clientMessageId && item.promptId === undefined) : -1;
      const pending = clientMessageId ? state.admissions.get(clientMessageId) : undefined;
      const base: UserItem = index >= 0 ? state.items[index] as UserItem : pending ?? { kind: 'user', key: `u:${relayId}`, clientMessageId: clientMessageId ?? relayId, text,
        attachments: attachments?.filter(entry => typeof entry?.path === 'string').map(entry => fileFromAttachment(entry.path)) };
      // Its own id as promptId: never dimmed as pending and never matched by a turn's end. This conversation started no turn for it.
      const relay = { id: relayId, status, detail: relayDetail(status, detail), sessionId: typeof sessionId === 'string' && sessionId ? sessionId : undefined };
      const sent: UserItem = { ...base, timestamp: msg.payload.timestamp ?? base.timestamp, promptId: relayId, target,
        requestFiles: requestFiles?.map(requestFileFromPayload) ?? base.requestFiles, readOnly: msg.payload.readOnly || base.readOnly,
        hasEditorContext: msg.payload.hasEditorContext, failed: undefined, relay };
      const pendingSends = state.pendingSends.filter(item => item.clientMessageId !== clientMessageId);
      const pendingQueued = state.pendingQueued.filter(item => item.clientMessageId !== clientMessageId);
      return { ...state, items: index >= 0 ? replaceAt(state.items, index, sent) : [...state.items, sent], pendingSends, pendingQueued,
        relayApprovals: updateRelayApprovals(state.relayApprovals, relay, target, msg.payload.approvalId),
        phase: state.activePromptId !== undefined ? state.phase : pendingSends.length > 0 ? 'sending' : 'idle' };
    }

    case 'chat/relayStatus': {
      const status = relayStatusOf(msg.payload?.status);
      const index = findLastIndex(state.items, item => item.kind === 'sessionReset' || (item.kind === 'user' && item.relay?.id === msg.payload?.relayId));
      const item = state.items[index];
      // An outcome is final: a state that arrives late never reopens it.
      if (!status || item?.kind !== 'user' || !item.relay || relayEnded(item.relay.status)) return state;
      const { detail, sessionId } = msg.payload;
      const relay = { id: item.relay.id, status, detail: relayDetail(status, detail), sessionId: typeof sessionId === 'string' && sessionId ? sessionId : item.relay.sessionId };
      return { ...state, items: replaceAt(state.items, index, { ...item, relay }), relayApprovals: updateRelayApprovals(state.relayApprovals, relay, item.target,
        typeof sessionId === 'string' && sessionId ? msg.payload.approvalId : undefined) };
    }

    case 'chat/relayResult': {
      const { relayId, text, truncated, error, sessionId } = msg.payload;
      const status = relayStatusOf(msg.payload.status); const target = relayTargetOf(msg.payload.target);
      if (typeof relayId !== 'string' || !relayId || !target || (status !== 'done' && status !== 'failed' && status !== 'stopped')) return state;
      const session = typeof sessionId === 'string' && sessionId ? sessionId : undefined;
      const index = findLastIndex(state.items, item => item.kind === 'user' && item.relay?.id === relayId);
      const bubble = index >= 0 ? state.items[index] as UserItem : undefined;
      const refused = status === 'failed' && msg.payload.rejectedClientMessageId
        ? state.admissions.get(msg.payload.rejectedClientMessageId) : undefined;
      // A restored relay record has its relay id in place of the transient sender id.
      if (refused && (!bubble || bubble.clientMessageId === relayId || bubble.clientMessageId === refused.clientMessageId)) {
        const failure = { code: 'draft_rejected', message: error || makeTranslate(state.locale)('composer.sendFailed'), retryable: false };
        if (!bubble || refused.originTab !== state.composerTab) return rejectSend(state, refused, failure);
        state = recoverSend({ ...state, sendError: failure.message },
          { ...refused, requestFiles: bubble.requestFiles ?? refused.requestFiles }, failure);
      } else state = settleSend(state, bubble?.clientMessageId);
      const relay = bubble?.relay && { id: relayId, status, sessionId: session ?? bubble.relay.sessionId };
      const next = bubble && relay ? { ...state, items: replaceAt(state.items, index, { ...bubble, relay }), relayApprovals: updateRelayApprovals(state.relayApprovals, relay) } : state;
      // One entry per delivery, where the outcome arrived.
      if (state.items.some(item => item.kind === 'relayResult' && item.relayId === relayId)) return next;
      return withItem(next, (key) => ({ kind: 'relayResult', key, relayId, target, status, ...(typeof text === 'string' && text.trim() ? { text } : {}),
        ...(truncated === true ? { truncated: true } : {}), ...(typeof error === 'string' && error ? { error } : {}), ...(session ? { sessionId: session } : {}) }));
    }

    case 'chat/steered': {
      const { steerId, clientMessageId, text, attachments, requestFiles, editorContext } = msg.payload;
      if (typeof steerId !== 'string' || !steerId || typeof text !== 'string' || state.items.some(item => item.kind === 'user' && item.promptId === steerId)) return state;
      // Its own id as promptId: never matched by the running turn's end, never dimmed as pending.
      // A tracked `/steer` (see App.steerMessage) is confirmed by this bubble.
      const pending = clientMessageId ? state.admissions.get(clientMessageId) : undefined;
      state = settleSend(state, clientMessageId);
      const steered = clientMessageId ? { ...state, pendingQueued: state.pendingQueued.filter(item => item.clientMessageId !== clientMessageId), pendingSends: state.pendingSends.filter(item => item.clientMessageId !== clientMessageId) } : state;
      return withItem(steered, (key) => ({
        kind: 'user', key, clientMessageId: clientMessageId ?? steerId, promptId: steerId, text, editorContext, steered: true, basket: pending?.basket,
        timestamp: msg.payload.timestamp ?? pending?.timestamp,
        attachments: attachments?.filter((entry) => typeof entry?.path === 'string').map((entry) => fileFromAttachment(entry.path)),
        requestFiles: requestFiles?.map(requestFileFromPayload) ?? pending?.requestFiles,
      }));
    }

    case 'chat/steerWithdrawn': {
      const ids = Array.isArray(msg.payload?.steerIds) ? new Set(msg.payload.steerIds.filter((id): id is string => typeof id === 'string')) : undefined;
      if (!ids?.size || !state.items.some(item => item.kind === 'user' && item.steered && item.promptId !== undefined && ids.has(item.promptId))) return state;
      return { ...state, items: state.items.map(item => item.kind === 'user' && item.steered && item.promptId !== undefined && ids.has(item.promptId) ? { ...item, withdrawn: true, actionTarget: undefined } : item) };
    }

    case 'btw/reply': {
      // A question the host refused because the conversation had just changed is answered while the other one shows.
      const owner = [...state.btwPanels].find(([, panel]) => panel.pending?.requestId === msg.payload.requestId);
      if (!owner) return state;
      const [id, panel] = owner;
      if (!msg.payload.ok) return withBtw(state, { ...panel, pending: undefined, error: typeof msg.payload.error === 'string' && msg.payload.error ? msg.payload.error : 'error' }, id);
      const replied = btwRecord(msg.payload.record);
      // The reply holds the record as it started; its frames may already be further. A reply without one names the only record seen.
      const seen = panel.pending!.seen ?? {};
      const candidates = Object.values(seen);
      const record = replied ? seen[replied.id] ?? replied : candidates.length === 1 ? candidates[0] : undefined;
      // Frames of a follow-up may already have arrived: the reply only fills in what they have not.
      const adopt = record && (panel.topicId === undefined || (panel.topicId === record.id && btwTurns(record).length > btwTurns(panel.record).length));
      return withBtw(state, { ...panel, pending: undefined, error: undefined, ...(adopt ? { topicId: record.id, record } : {}) }, id);
    }

    case 'btw/record': {
      const panel = btwPanel(state);
      const record = btwRecord(msg.payload?.record);
      if (!panel || !record) return state;
      // A new topic's frames come before its reply, which alone says which record is this question's.
      if (panel.topicId === undefined) {
        const { pending } = panel;
        if (!pending || record.followUps?.length || record.question.trim() !== pending.question.trim()) return state;
        return withBtw(state, { ...panel, pending: { ...pending, seen: { ...pending.seen, [record.id]: record } } });
      }
      if (record.id !== panel.topicId) return state;
      const turns = btwTurns(record);
      const answered = panel.pending !== undefined && turns.length > (panel.pending.after ?? 0) && turns.at(-1)!.question.trim() === panel.pending.question.trim();
      // A restored turn can arrive while still running. Replaying the same turn must not clear a later refusal.
      const progressed = !panel.pending && panel.error !== undefined && turns.length > btwTurns(panel.record).length;
      return withBtw(state, { ...panel, record, ...(answered || progressed ? { pending: undefined, error: undefined } : {}) });
    }

    case 'btw/delta': {
      const panel = btwPanel(state);
      const { recordId, delta } = msg.payload ?? {};
      if (!panel || typeof recordId !== 'string' || typeof delta !== 'string' || !delta) return state;
      if (panel.topicId === undefined) {
        const candidate = panel.pending?.seen?.[recordId];
        const next = candidate && appendBtwAnswer(candidate, delta);
        return next ? withBtw(state, { ...panel, pending: { ...panel.pending!, seen: { ...panel.pending!.seen, [recordId]: next } } }) : state;
      }
      const next = recordId === panel.topicId && panel.record && appendBtwAnswer(panel.record, delta);
      return next ? withBtw(state, { ...panel, record: next }) : state;
    }

    case 'ultra/workerUpdate': return updateUltraWorker(state, msg.payload, at);
    case 'ultra/workerDelta': return appendUltraDelta(state, msg.payload);

    case 'chat/assistantStart': return startAssistant(state, msg.payload);
    case 'chat/assistantNarration': return narrateAssistant(state, msg.payload);
    case 'chat/assistantEnd': return endAssistant(state, msg.payload);

    case 'chat/toolStart': {
      const { toolCallId, toolName, args, isHostTool } = msg.payload;
      if (!toolCallId) return state;
      const index = findRunningTool(state.items, toolCallId);
      const running = (key: string): ToolItem => ({
        kind: 'tool',
        key,
        toolCallId,
        toolName,
        args,
        isHostTool: isHostTool === true,
        isError: false,
        state: 'running',
      });
      // A repeated start for a call that is still running restarts its card in place.
      if (index >= 0) return { ...state, items: replaceAt(state.items, index, running(state.items[index]!.key)) };
      return withItem(state, running);
    }

    case 'chat/toolUpdate': {
      const index = msg.payload.toolCallId ? findRunningTool(state.items, msg.payload.toolCallId) : -1;
      if (index < 0) return state;
      const item = state.items[index] as ToolItem;
      return { ...state, items: replaceAt(state.items, index, { ...item, progress: msg.payload.text }) };
    }

    case 'chat/toolEnd': {
      const { toolCallId, toolName, isError, resultText, durationMs } = msg.payload;
      if (!toolCallId) return state;
      const index = findUnfinishedTool(state.items, toolCallId);
      if (index < 0) {
        // The start was missed: still show the result.
        return withItem(state, (key) => ({
          kind: 'tool',
          key,
          toolCallId,
          toolName,
          isHostTool: false,
          isError: isError === true,
          resultText,
          durationMs,
          state: 'done',
        }));
      }
      const item = state.items[index] as ToolItem;
      const done: ToolItem = {
        ...item,
        toolName: toolName || item.toolName,
        isError: isError === true,
        resultText,
        durationMs,
        progress: undefined,
        state: 'done',
      };
      return { ...state, items: replaceAt(state.items, index, done) };
    }

    case 'chat/turnEnd': {
      const { promptId, status, error, benchmark } = msg.payload;
      const owner = state.activePromptId;
      const own = findUserByPrompt(state.items, promptId);
      const user = own >= 0 ? state.items[own] as UserItem : undefined;
      const id = error?.clientMessageId ?? user?.clientMessageId;
      const original = id ? state.admissions.get(id) : undefined;
      if (original && status === 'error' && error?.code === 'draft_rejected') {
        // Keep the resolved range, but not an inferred recipient (main or this tab's team).
        const resolved = user?.clientMessageId === id ? user?.requestFiles : undefined;
        return rejectSend(state, { ...original, promptId, requestFiles: resolved ?? original.requestFiles }, error);
      }
      state = settleSend(state, id);
      // The end of the running turn. Without an owner the ending turn counts as the running one when this page never saw it
      // start (reloaded mid-turn) or a turn is in progress from this page's view; only a late end for an already finished,
      // known message (idle page) does not.
      const isActive = owner === promptId || (owner === undefined && (own < 0 || state.phase !== 'idle'));
      if (!isActive) {
        // Another prompt ended (rejected as busy, ...): the running turn and what is in flight are not affected.
        if (own < 0 || status === 'completed') return state;
        const item = state.items[own] as UserItem;
        const failed: UiErrorInfo = error ?? { code: status, message: '', retryable: false };
        return { ...state, items: replaceAt(state.items, own, { ...item, failed }) };
      }
      // A prompt the host rejected as busy never ran: what is in flight belongs to the agent run that made it answer "busy".
      const rejected = status === 'error' && error?.code === 'busy';
      const items = rejected ? state.items : finalizeInFlight(state.items);
      let ended: AppState = { ...state, items, phase: !state.replaying && state.pendingSends.length > 0 ? 'sending' : 'idle', activePromptId: undefined };
      if (status === 'completed' && owner === promptId && own >= 0 && state.session?.hasPendingAsyncWork === false && !state.permissions.length && !state.dialogs.length) {
        ended.items = replaceAt(ended.items, own, { ...(ended.items[own] as UserItem), settled: true });
      }
      if (status === 'error') {
        const info: UiErrorInfo = error ?? { code: 'error', message: '', retryable: false };
        // "Retry" resends the message of the turn that failed, not whatever the newest user message is.
        ended = withItem(
          ended,
          (key) => ({
            kind: 'turnError',
            key,
            error: info,
            promptId,
            clientMessageId: user?.clientMessageId,
            retryText: user?.text,
            retryUserKey: user?.key,
          }),
          ended.items,
        );
      }
      if (status === 'aborted') ended = withItem(ended, (key) => ({ kind: 'aborted', key, promptId, ...(error?.code === 'engine_aborted' ? { byEngine: true } : {}) }));
      if (!rejected && benchmark && Number.isFinite(benchmark.durationMs) && benchmark.durationMs >= 0) {
        const index = findLastIndex(ended.items, it => it.kind === 'assistant' && it.promptId === promptId);
        const answer = ended.items[index];
        if (answer?.kind === 'assistant') return { ...ended, items: replaceAt(ended.items, index, { ...answer, turnBenchmark: benchmark }) };
      }
      return ended;
    }

    case 'chat/notice':
      return withItem(state, (key) => ({ kind: 'notice', key, level: msg.payload.level, message: msg.payload.message, ...(msg.payload.format === 'pre' ? { format: 'pre' as const } : {}) }));

    case 'chat/advisorNotes': {
      const notes = Array.isArray(msg.payload?.notes) ? msg.payload.notes.filter(note => typeof note?.note === 'string' && note.note.trim()) : [];
      return notes.length ? withItem(state, (key) => ({ kind: 'advisor', key, notes })) : state;
    }

    case 'permission/request': {
      if (!msg.payload.requestId) return state;
      const request: PendingPermission = { ...msg.payload, receivedAt: at };
      const permissions = [...state.permissions.filter((p) => p.requestId !== request.requestId), request];
      return { ...state, permissions, permissionDone: state.permissions.length === 0 ? 0 : state.permissionDone };
    }

    case 'permission/dismiss': {
      const { requestId } = msg.payload;
      const found = state.permissions.find((p) => p.requestId === requestId);
      if (!found) return state;
      const { queue, done } = removeRequest(state.permissions, state.permissionDone, requestId);
      const next = { ...state, permissions: queue, permissionDone: done };
      return withItem(next, (key) => ({ kind: 'request', key, title: permissionTitle(found, makeTranslate(state.locale)), source: 'permission', outcome: 'handled', at }));
    }

    case 'dialog/request': {
      if (!msg.payload.requestId) return state;
      const previous = state.dialogs.find((dialog) => dialog.requestId === msg.payload.requestId);
      const request: PendingDialog = { ...msg.payload, receivedAt: at, draft: previous?.draft };
      const dialogs = [...state.dialogs.filter((d) => d.requestId !== request.requestId), request];
      return { ...state, dialogs, dialogDone: state.dialogs.length === 0 ? 0 : state.dialogDone };
    }

    case 'dialog/dismiss': {
      const { requestId } = msg.payload;
      const found = state.dialogs.find((d) => d.requestId === requestId);
      if (!found) return state;
      const { queue, done } = removeRequest(state.dialogs, state.dialogDone, requestId);
      const next = { ...state, dialogs: queue, dialogDone: done };
      return withItem(next, (key) => ({ kind: 'request', key, title: dialogTitle(found, makeTranslate(state.locale)), source: 'dialog', outcome: 'handled', at }));
    }

    case 'agents/state':
      return { ...state, agents: msg.payload };

    case 'agents/reply':
      return { ...state, agentsReplies: [...state.agentsReplies.slice(-19), msg.payload] };

    case 'computer/state':
      return { ...state, computer: msg.payload };

    case 'computer/reply':
      return { ...state, computerReply: msg.payload };

    case 'dictation/state':
      return { ...state, dictation: msg.payload };

    case 'dictation/reply':
      return { ...state, dictationReply: msg.payload };

    case 'chat/questionsResult':
      // host/hello publishes the durable preference to every connected composer.
      return state;

    case 'permission/modeResult':
      return { ...state, permissionModeReply: msg.payload };

    case 'workspace/basketTokens':
      return { ...state, basketTokens: msg.payload };

    case 'session/newResult': {
      const { requestId, status, message } = msg.payload;
      // A nonnull id must match the request still pending on this page. Foreign, duplicate and abandoned results cannot
      // clear a newer conversation or add a failure notice to it. No id (including JSON null) is the legacy/VS-command path:
      // apply the actual session change, but it cannot acknowledge a differently correlated pending request.
      if (requestId != null && requestId !== state.pendingNewSession) return state;
      const pendingNewSession = requestId != null ? undefined : state.pendingNewSession;
      if (requestId != null && state.tabActivation?.requestId === requestId)
        state = { ...state, tabActivation: { ...state.tabActivation, stage: status === 'completed' ? 'completed' : 'failed' } };
      // The matched request (or a host command with no id) replaced the session: the old transcript is no longer context.
      if (status === 'completed') {
        const fresh = requestId == null ? !state.pendingMessageAction : requestId === state.newConversationRequest;
        return { ...clearedForNewSession(state, fresh), pendingNewSession, warmReplaySessionId: msg.payload.replaySessionId || undefined,
          newConversationRequest: requestId != null ? undefined : state.newConversationRequest,
          // A live conversation sends its own switch after its replay; until then the one left must not lend it an "on".
          computer: msg.payload.replaySessionId ? null : state.computer };
      }
      // Failed / cancelled: nothing changed on the omp side, so the conversation stays as it is; tell the user why.
      const t = makeTranslate(state.locale);
      const cancelled = status === 'cancelled';
      const text = message?.trim() ? message : t(cancelled ? 'newSession.cancelled' : 'newSession.failed');
      const move = state.tabActivation;
      const editorPrefills = move && move.desired !== move.posted ? state.editorPrefills : [];
      return withItem({ ...state, pendingNewSession, switchingFrom: undefined, editorPrefills, newConversationRequest: requestId != null ? undefined : state.newConversationRequest }, (key) => ({
        kind: 'notice',
        key,
        level: cancelled ? 'warning' : 'error',
        message: text,
      }));
    }

    case 'error': {
      const { code, message } = msg.payload;
      const text = code && code !== 'error' ? `${message} (${code})` : message;
      if (code === 'queue_rejected') {
        // A replayed receipt can settle only its original page-local admission, and only once.
        const id = msg.payload.clientMessageId;
        const rejected = id != null ? state.admissions.get(id)
          : state.replaying ? undefined : state.pendingQueued.find(item => !item.failed) ?? state.pendingSends[0];
        if (rejected) return rejectSend(state, rejected, msg.payload);
        return state.replaying || id != null ? state : { ...state, sendError: message };
      }
      // An unrelated tool or replay error cannot abandon a correlated conversation change. Only a delivery failure means its
      // result may have been lost; otherwise wait for session/newResult or disconnection.
      let next: AppState = code === 'ui_delivery_failed' ? { ...state, pendingNewSession: undefined, switchingFrom: undefined, editorPrefills: [], newConversationRequest: undefined } : state;
      if (code === 'ui_delivery_failed') {
        // The host lost messages for this page: it denied every pending approval and cancelled every dialog, and turn ends may be
        // missing. Nothing shown can still be answered or completed; the snapshot that follows restores the live state (a turn
        // that is really still running shows through session/info.isStreaming).
        next = {
          ...next,
          pendingMessageAction: undefined, tabActivation: undefined, warmTabs: undefined, warmReplaySessionId: undefined,
          phase: 'idle',
          activePromptId: undefined,
          pendingSends: [],
          items: finalizeInFlight(next.items),
          ultraWorkerRuns: next.ultraWorkerRuns.map(run => run.status === 'running' ? endUltraRun(run, 'cancelled', at) : run),
          relayApprovals: [],
          permissions: [],
          dialogs: [],
          permissionDone: 0,
          dialogDone: 0,
        };
      } else if (!state.replaying && state.pendingSends.length > 0) {
        // Replay history can contain an old error; it must not fail a new live send that is still awaiting its own ID.
        const failed: UiErrorInfo = { code: code || 'error', message, retryable: false };
        const pendingIds = new Set(next.pendingSends.map((entry) => entry.clientMessageId));
        next = {
          ...next,
          phase: next.activePromptId !== undefined ? next.phase : 'idle',
          pendingSends: [],
          items: next.items.map((item) => item.kind === 'user' && pendingIds.has(item.clientMessageId) ? { ...item, failed } : item),
        };
      }
      if (!state.replaying && next.pendingQueued.length) next = { ...next, pendingQueued: next.pendingQueued.map(item => ({ ...item, failed: { code: code || 'error', message, retryable: false } })) };
      return withItem(next, (key) => ({ kind: 'notice', key, level: 'error', message: text }));
    }
  }
}

export type EditorPrefill = Omit<ComposerPrefill, 'codeReference' | 'codeReferences' | 'referenceOrder'> & {
  insertions?: readonly PendingReference[];
};

/** Reject malformed groups as a unit: dropping one item or clipping text could send a different request. */
function boundedPrefill(payload: ComposerPrefill): EditorPrefill | undefined {
  if (payload?.files != null && (!Array.isArray(payload.files) || !payload.files.every(file =>
    validMentionFile(file) && file.fullPath.length <= 1024 && file.path.length <= 1024 && file.kind == null
    && !('range' in file && file.range != null) && (file.projectPath == null || payload.referenceOrder != null)))) return undefined;
  let files = payload?.files?.map(({ path, fullPath, projectPath }) => ({ path, fullPath, projectPath }));
  const readOnly = typeof payload?.readOnly === 'boolean' ? payload.readOnly : undefined;
  const order = payload?.referenceOrder;
  if (order != null && (typeof order !== 'string' || !files?.length || !payload.codeReferences || payload.inlinePaths != null)) return;
  let codeReferences: ComposerPrefill['codeReferences'];
  let mixed: ReferenceDraft | undefined;
  let insertions: readonly PendingReference[] | undefined;
  if (payload?.codeReferences != null || payload?.codeReference != null) {
    if (payload.codeReferences != null && payload.codeReference != null) return undefined;
    const refs = payload.codeReferences ?? [payload.codeReference!];
    if (!Array.isArray(refs) || !refs.length || !refs.every(validCodeReference)) return undefined;
    codeReferences = refs.map(({ path, projectPath, startLine, endLine, text }) => ({ path, projectPath, startLine, endLine, text }));
    if (order != null) {
      mixed = mixedReferenceDraft(order, files!, codeReferences);
      if (!mixed) return;
      // The file chips themselves own the mirrored basket entries. Do not send
      // the same paths a second time ahead of the interleaved references.
      files = undefined;
      insertions = [{ fragment: mixed }];
    } else insertions = codeReferences;
    // A reference insertion alone is never a send, even if a legacy page also supplied text.
    if (payload.requestFiles == null && payload.editorSnapshot == null) return { files, insertions, readOnly };
  }
  if (payload?.inlinePaths != null) return { inlinePaths: payload.inlinePaths, readOnly };
  const text = typeof payload?.text === 'string' ? payload.text : undefined;
  let requestFiles: DraftRequestFile[] | undefined;
  if (payload?.requestFiles != null) {
    // Never turn a malformed scoped draft into a different (possibly automatic) request.
    if (!Array.isArray(payload.requestFiles) || !payload.requestFiles.length) return undefined;
    const seen = new Set<string>();
    requestFiles = [];
    for (const file of payload.requestFiles) {
      if (!validRequestFile(file, true)) return undefined;
      const key = requestFileIdentity(file);
      if (seen.has(key)) continue;
      seen.add(key);
      requestFiles.push({ ...requestFilePayload(file), path: file.path || file.fullPath, fullPath: file.fullPath });
    }
  }
  const appendRequestFiles = payload?.appendRequestFiles === true && !!requestFiles?.length;
  const editorSnapshot = payload?.editorSnapshot ?? undefined;
  if (editorSnapshot !== undefined && (requestFiles || !validEditorSnapshot(editorSnapshot))) return undefined;
  const rawTarget = payload?.target;
  const target = rawTarget && (rawTarget.kind === 'agent' || rawTarget.kind === 'team') && typeof rawTarget.id === 'string' && rawTarget.id.length > 0 && rawTarget.id.length <= 200
    ? { kind: rawTarget.kind, id: rawTarget.id } : undefined;
  if (rawTarget != null && !target) return undefined;
  const send = payload?.send === true && !payload?.appendRequestFiles && !!text?.trim() && !rawTarget && !payload.pickTarget && !(requestFiles && payload.includeEditorContext);
  // Freeze one wire message for both the initial send and any refusal, including
  // an independent question while the existing draft is composing.
  const message = send && codeReferences ? text! + (mixed ? expandReferenceDraft(mixed) : codeReferences.map(encodeCodeReference).join('')) : text;
  return { text: message || undefined, files: files?.length ? files : undefined, requestFiles, ...(appendRequestFiles ? { appendRequestFiles: true } : {}), editorSnapshot, insertions: send ? undefined : insertions,
    readOnly,
    includeEditorContext: !!editorSnapshot || payload?.includeEditorContext === true, send, target, ...(payload?.pickTarget === true && !target ? { pickTarget: true } : {}) };
}

function isRequestDirectory(file: DraftRequestFile): boolean {
  return file.kind === 'folder' || file.kind === 'solution' && (file.fullPath.endsWith('/') || file.fullPath.endsWith('\\'));
}

function requestPathKey(path: string): string {
  return fileIdentity(path).replace(/\\+$/u, '');
}

function requestFilesConflict(a: DraftRequestFile, b: DraftRequestFile): boolean {
  const aDir = isRequestDirectory(a), bDir = isRequestDirectory(b);
  if (aDir === bDir) return false;
  const dir = aDir ? a : b;
  const file = aDir ? b : a;
  const dirKey = requestPathKey(dir.fullPath);
  return requestPathKey(file.fullPath) === dirKey || (file.projectPath != null && requestPathKey(file.projectPath) === dirKey);
}

function mergeRequestFiles(existing: DraftRequestFile[], incoming: readonly DraftRequestFile[]): DraftRequestFile[] {
  let merged: DraftRequestFile[] | undefined;
  const seen = new Set(existing.map(requestFileIdentity));
  for (const file of incoming) {
    const id = requestFileIdentity(file);
    if (seen.has(id)) continue; // Keep the draft's mode, not the editor's default.
    merged ??= existing.slice();
    // Avoid mixing a file and a directory at the exact same normalized path (PromptDisplay.ValidateRequestFiles).
    let replaced = false;
    for (let i = merged.length - 1; i >= 0; i--) {
      if (!requestFilesConflict(merged[i]!, file)) continue;
      seen.delete(requestFileIdentity(merged[i]!));
      if (!replaced) {
        merged[i] = file;
        replaced = true;
      } else {
        merged.splice(i, 1);
      }
    }
    if (!replaced) merged.push(file);
    seen.add(id);
  }
  return merged ?? existing;
}

/** The editor's knowledge draft as the page uses it: a workspace path, a line range and the text of those lines, kept verbatim so the anchor stays true; null when it is not usable. */
function boundedKnowledgeDraft(payload: KnowledgeDraft): KnowledgeDraft | null {
  const line = (value: unknown): value is number => typeof value === 'number' && Number.isInteger(value) && value >= 1;
  if (typeof payload?.root !== 'string' || typeof payload.path !== 'string' || typeof payload.text !== 'string' || !payload.path || payload.path.length > 1024
    || !line(payload.startLine) || !line(payload.endLine) || payload.endLine < payload.startLine || !payload.text.trim() || payload.text.length > 100_000) return null;
  return { root: payload.root, path: payload.path, startLine: payload.startLine, endLine: payload.endLine, text: payload.text };
}

export function reducer(state: AppState, action: Action): AppState {
  switch (action.type) {
    case 'host':
      return settleEditorSession(settleTabActivation(applyHostBatch(state, action.batch)));

    case 'userSend': {
      const item: UserItem = { kind: 'user', key: `u:${action.id}`, clientMessageId: action.id, timestamp: action.at, text: action.text, target: action.target,
        originTab: state.composerTab, attachments: action.attachments, requestFiles: action.requestFiles, editorSnapshot: action.editorSnapshot,
        basket: action.clearDraft && state.composer.attachments.some(file => file.inlineOnly) ? state.composer.attachments : undefined,
        noEditorContext: action.clearDraft ? state.composer.noEditorContext : undefined, readOnly: action.readOnly };
      // A message sent from an idle page starts a new turn; one sent during a running turn (a race) must not downgrade it.
      const idle = state.phase === 'idle';
      return {
        ...state,
        admissions: new Map(state.admissions).set(action.id, item),
        items: action.queued ? state.items : [...state.items, item],
        pendingSends: action.queued ? state.pendingSends : [...state.pendingSends, item],
        pendingQueued: action.queued ? [...state.pendingQueued, item] : state.pendingQueued,
        sendError: undefined,
        composer: action.clearDraft ? emptyComposer : action.preserveDraftTarget || !state.composer.selectedTarget
          ? state.composer : { ...state.composer, selectedTarget: undefined },
        phase: idle && !action.queued ? 'sending' : state.phase,
        activePromptId: idle && !action.queued ? undefined : state.activePromptId,
      };
    }

    case 'queueSendUnconfirmed':
      return { ...state, pendingQueued: state.pendingQueued.map(item => item.clientMessageId === action.id ? { ...item, failed: { code: 'queue_unconfirmed', message: makeTranslate(state.locale)('queue.unconfirmed'), retryable: false } } : item) };
    case 'recoverQueueSend': {
      const item = state.pendingQueued.find(entry => entry.clientMessageId === action.id);
      if (!item?.failed || hasDraftInput(state.composer)) return state;
      return recoverSend(state, item);
    }
    case 'selectTarget':
      return { ...state, composer: { ...state.composer, selectedTarget: action.target } };

    case 'btwOpen': {
      const replaced = btwPanel(state);
      return withBtw(state, { pending: action.pending, draft: replaced?.draft });
    }

    case 'btwAsk': {
      const panel = btwPanel(state);
      return panel ? withBtw(state, { ...panel, error: undefined, draft: undefined, pending: { requestId: action.requestId, question: action.question, after: btwTurns(panel.record).length } }) : state;
    }

    case 'btwDraft': {
      const panel = btwPanel(state);
      return panel ? withBtw(state, { ...panel, draft: action.text }) : state;
    }

    case 'btwClose':
      return btwPanel(state) ? withBtw(state, undefined) : state;

    case 'composerEdit':
    case 'composerInput':
    case 'composerReplace': {
      const edit = action.type === 'composerReplace' ? action.draft : action.richDraft ?? (action.type === 'composerInput' ? editTextareaDraft : editReferenceDraft)(state.composer, action.text, action.caret, action.previous);
      const composer = updateMention(applyReferenceEdit(state.composer, edit), action.caret, action.type === 'composerReplace' ? action.caret : action.selectionEnd, state.bridge.state === 'running');
      return { ...state, composer, sendError: undefined };
    }

    case 'queueDraftReference':
      return queueReferences(state, action.sessionId, [action.reference]);
    case 'applyDraftReferences':
      return updateTabDraft(state, action.sessionId, draft => draft !== action.previous ? draft :
        { ...applyReferenceEdit(draft, action.draft), pendingReferences: action.keepPending ? draft.pendingReferences : undefined, mention: null, dismissedMention: undefined });

    case 'composerCaret': {
      const composer = updateMention(state.composer, action.caret, action.selectionEnd, state.bridge.state === 'running');
      return composer === state.composer ? state : { ...state, composer };
    }

    case 'composerComposition':
      return updateTabDraft(state, action.sessionId ?? state.composerTab, draft => draft.composing === action.composing ? draft :
        action.composing ? { ...draft, composing: true, mention: null } : releaseInput(draft), !action.composing);

    case 'mentionRequested': {
      const mention = state.composer.mention;
      if (!mention || mention.start !== action.start || mention.query !== action.query || state.composer.composing || state.bridge.state !== 'running') return state;
      return { ...state, composer: { ...state.composer, mention: { ...mention, requestId: action.requestId, pending: true, files: [], selected: 0, error: undefined } } };
    }

    case 'mentionMove': {
      const mention = state.composer.mention;
      const count = action.count ?? mention?.files.length ?? 0;
      if (!mention || count <= 0) return state;
      const selected = (mention.selected + action.offset + count) % count;
      return { ...state, composer: { ...state.composer, mention: { ...mention, selected } } };
    }

    case 'mentionDismiss':
      return { ...state, composer: dismissMention(state.composer) };

    case 'mentionSelect':
      return { ...state, composer: selectMention(state.composer, 'partner' in action ? action.partner : action.file) };

    case 'pickerRequested':
      return { ...state, composer: { ...state.composer, pickerRequestId: action.requestId, fileError: undefined } };

    case 'workspaceFailed':
      return { ...state, composer: receiveFiles(state.composer, { requestId: action.requestId, files: [], truncated: false, error: action.message }) };

    case 'attachmentsAdd':
      return { ...state, composer: addAttachments(state.composer, action.files) };

    case 'attachmentsSet':
      return { ...state, composer: { ...state.composer, attachments: action.files } };

    case 'requestFilesSet':
      return { ...state, composer: { ...state.composer, requestFiles: action.files.length ? action.files : undefined,
        readOnly: (action.readOnly ?? state.composer.readOnly) || undefined,
        editorSnapshot: action.files.length ? undefined : state.composer.editorSnapshot } };

    case 'attachmentReorder': {
      const current = state.composer.attachments;
      const from = current.findIndex(file => fileIdentity(file.fullPath) === fileIdentity(action.fullPath));
      if (from < 0) return state;
      if (action.beforePath !== undefined && !current.some(file => fileIdentity(file.fullPath) === fileIdentity(action.beforePath!))) return state;
      if (action.beforePath !== undefined && fileIdentity(action.beforePath) === fileIdentity(action.fullPath)) return state;
      const files = current.filter((_, index) => index !== from);
      const to = action.beforePath === undefined ? files.length : files.findIndex(file => fileIdentity(file.fullPath) === fileIdentity(action.beforePath!));
      files.splice(to, 0, current[from]!);
      return { ...state, composer: { ...state.composer, attachments: files } };
    }

    case 'attachmentRemove':
      return { ...state, composer: removeAttachment(state.composer, action.fullPath) };

    case 'dialogDraft':
      return { ...state, dialogs: state.dialogs.map((dialog) => dialog.requestId === action.requestId ? { ...dialog, draft: action.text } : dialog) };

    case 'messageActionRequested':
      return { ...state, pendingMessageAction: action.requestId };

    case 'messageActionAborted':
      return state.pendingMessageAction === action.requestId ? { ...state, pendingMessageAction: undefined } : state;

    case 'olderHistoryRequested': {
      const current = state.olderHistory;
      if (!current || current.sessionId !== action.sessionId || current.loading || current.cursor <= 0) return state;
      return { ...state, olderHistory: { ...current, loading: true, requestId: action.requestId } };
    }

    case 'olderHistoryFailed': {
      const current = state.olderHistory;
      if (!current || current.requestId !== action.requestId) return state;
      return { ...state, olderHistory: { ...current, loading: false, requestId: undefined } };
    }

    case 'newSessionRequested':
      // One request at a time (the button is disabled meanwhile, and the handler checks before posting).
      return state.pendingNewSession === undefined
        ? { ...rememberTab(state), pendingNewSession: action.requestId, newConversationRequest: action.fresh ? action.requestId : undefined,
          switchingFrom: action.activate === undefined ? state.session?.sessionId ?? '' : undefined,
          editorPrefills: state.tabActivation?.stage === 'next' ? state.editorPrefills : [],
          tabActivation: action.activate === undefined ? undefined : { requestId: action.requestId, from: state.session?.sessionId, posted: action.activate, desired: action.activate, stage: 'pending' } } : state;

    case 'chooseTab': {
      const move = state.tabActivation;
      return move && move.requestId === action.requestId && move.desired !== action.target
        ? settleTabActivation({ ...state, editorPrefills: [], tabActivation: { ...move, desired: action.target } }) : state;
    }
    case 'editTabDraft':
      return updateTabDraft(state, action.sessionId, draft => ({ ...applyReferenceEdit(draft, action.richDraft ?? editTextareaDraft(draft, action.text, action.caret, action.previous)), mention: null }));
    case 'abandonTab':
      return state.tabActivation?.requestId === action.requestId ? { ...state, tabActivation: undefined, editorPrefills: [] } : state;
    case 'confirmRecipientPrefill':
    case 'consumeEditorPrefill': {
      const { payload } = action;
      const consume = action.type === 'consumeEditorPrefill';
      if (consume && state.editorPrefills[0] !== payload) return state;
      let next: AppState = consume ? { ...state, editorPrefills: state.editorPrefills.slice(1) } : { ...state };
      if (consume && (action.sent || payload.pickTarget)) return next;
      if (!payload.sessionId || payload.sessionId !== editorSession(state)) return next;
      if (payload.send && payload.text) {
        // Nothing was posted: keep this editor command separate just like a host refusal.
        const id = `editor:${next.seq}`;
        const message = makeTranslate(state.locale)('composer.sendFailed');
        const item: UserItem = { kind: 'user', key: id, clientMessageId: id, text: payload.text, target: action.target,
          requestFiles: payload.requestFiles, attachments: payload.files, editorSnapshot: payload.editorSnapshot, readOnly: payload.readOnly };
        return recoverSend({ ...next, seq: next.seq + 1, sendError: message }, item, { code: 'draft_rejected', message, retryable: false });
      }
      if (payload.files?.length) next.composer = addAttachments(next.composer, payload.files);
      // A new instruction owns its policy. Scope/recipient-only commands keep the current one unless explicitly changed.
      const readOnly = payload.readOnly === true ? true : undefined;
      if ((payload.text || payload.readOnly != null) && next.composer.readOnly !== readOnly) next.composer = { ...next.composer, readOnly };
      if (payload.inlinePaths) {
        const reference = pathReferences(payload.inlinePaths);
        return reference ? queueReferences(next, payload.sessionId, [reference]) : next;
      }
      if (payload.requestFiles?.length) {
        const files = payload.appendRequestFiles && next.composer.requestFiles?.length
          ? mergeRequestFiles(next.composer.requestFiles, payload.requestFiles)
          : payload.requestFiles;
        next = reducer(next, { type: 'requestFilesSet', files });
      }
      else if (payload.editorSnapshot) {
        // Goes with this message only: the editor context switch keeps the user's choice.
        next.composer = { ...next.composer, requestFiles: undefined, editorSnapshot: payload.editorSnapshot };
      }
      else if (payload.includeEditorContext) {
        next = reducer(next, { type: 'setIncludeEditorContext', value: true });
        next.composer = { ...next.composer, editorSnapshot: undefined };
      }
      if (payload.target || payload.pickTarget) next.composer = { ...next.composer, selectedTarget: action.target };
      if (payload.text) {
        const draft = next.composer.text;
        const text = draft ? `${draft}${draft.endsWith('\n\n') ? '' : draft.endsWith('\n') ? '\n' : '\n\n'}${payload.text}` : payload.text;
        // Append the instruction and its references atomically. Only standalone insertions use the DOM selection.
        const appended = { text, references: next.composer.references };
        const edit = payload.insertions ? insertReferences(appended, { start: text.length, end: text.length }, payload.insertions) : appended;
        return reducer(next, { type: 'composerReplace', draft: edit, caret: edit.text.length });
      }
      return payload.insertions ? queueReferences(next, payload.sessionId, payload.insertions) : next;
    }

    case 'localNotice':
      return withItem(state, (key) => ({ kind: 'notice', key, level: action.level, message: action.message }));

    case 'chatUsageRequested':
      if (state.session?.sessionId !== action.sessionId) return state;
      return { ...state, chatUsage: requestChatUsage(state.chatUsage, action.id, action.sessionId, state.items.at(-1)?.key, state.setup, makeTranslate(state.locale)) };

    case 'chatUsageFailed':
      if (state.chatUsage?.pending?.id !== action.id) return state;
      return { ...state, chatUsage: finishChatUsage(state.chatUsage, makeTranslate(state.locale)(action.reason), true) };

    case 'permissionAnswered': {
      const found = state.permissions.find((p) => p.requestId === action.requestId);
      if (!found) return state;
      const { queue, done } = removeRequest(state.permissions, state.permissionDone, action.requestId);
      return withItem({ ...state, permissions: queue, permissionDone: done }, (key) => ({ kind: 'request', key, title: permissionTitle(found, makeTranslate(state.locale)), source: 'permission', outcome: action.outcome, at: action.at }));
    }

    case 'dialogAnswered': {
      const found = state.dialogs.find((d) => d.requestId === action.requestId);
      if (!found) return state;
      const { queue, done } = removeRequest(state.dialogs, state.dialogDone, action.requestId);
      // An ask form or edit-plan card belongs to the question card of its tool call, which shows the answer itself.
      if (questionToolWaiting(state.items)) return { ...state, dialogs: queue, dialogDone: done };
      return withItem({ ...state, dialogs: queue, dialogDone: done }, (key) => ({ kind: 'request', key, title: dialogTitle(found, makeTranslate(state.locale)), source: 'dialog', outcome: action.outcome, at: action.at }));
    }

    case 'setIncludeEditorContext':
      return { ...state, includeEditorContext: action.value, contextChosen: true,
        composer: action.value ? { ...state.composer, requestFiles: undefined, noEditorContext: undefined }
          : state.composer.editorSnapshot ? { ...state.composer, editorSnapshot: undefined } : state.composer };
  }
}
