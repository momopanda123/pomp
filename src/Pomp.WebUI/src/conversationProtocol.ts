import type { RequestFile } from './protocol';

export interface ConversationPartner { kind: 'main' | 'agent' | 'team'; id?: string }
/** The messenger a conversation is mapped to (docs/remote-channels.md "탭 배지"): its type (telegram, discord, …) and the badge's label. */
export interface RemoteTabMark { type: string; label: string }
/** An open conversation other than the Default tab, identified by sessionId even when several tabs share a partner. */
export interface ConversationTab { sessionId: string; partner: ConversationPartner; title?: string; isRunning?: boolean; waiting?: boolean; remote?: RemoteTabMark | null }
/** A conversation kept running or recently completed in the background for its agent or team tab. */
export interface BackgroundSession {
  sessionId: string;
  partner: ConversationPartner;
  title?: string;
  isRunning?: boolean;
  waiting?: boolean;
  completedUnseen?: boolean;
  isLive?: boolean;
}
/** Live plan metadata; task pages remain on the engine that owns this conversation. */
export interface ConversationPlan {
  sessionId: string; title: string; partner: ConversationPartner; ready: boolean;
  isStreaming: boolean; hasPendingAsyncWork: boolean;
  planTaskCount: number; planOpenCount: number; planRevision?: string;
}
/** All open conversations, including the initial agent, use the same tab records. */
export interface TabsState { root: string; plans: ConversationPlan[]; sessionId?: string | null; partner: ConversationPartner; title?: string; message?: string; tabs: ConversationTab[];
  backgroundSessions?: BackgroundSession[];
  pendingAction?: 'open' | 'activate' | 'close' | 'new'; pendingRequestId?: string; pendingPartner?: ConversationPartner; pendingSessionId?: string }
export interface CommandReply { requestId: string; ok: boolean; error?: string }
export interface QueueItem {
  id: string; text: string; attachments?: { path: string }[]; includeEditorContext: boolean;
  requestFiles?: RequestFile[];
  team?: string; agent?: string; agentInstance?: string; createdAt: string;
  /** Message text for this conversation (including a /steer or /stear wrapper), not a targeted message or engine command. */
  canSteer?: boolean;
}
export interface QueueState { sessionId?: string | null; items: QueueItem[]; paused: boolean; reason?: string }
export interface HistoryFilter { kind?: 'main' | 'team' | 'agent' | 'dm'; id?: string; status?: string; includePinned: boolean }
export interface AgentHistoryMember { agent: string; jobId: string; status: string; toolCount: number; tokens: number | null; durationMs: number | null; result?: string | null }
export interface AgentHistoryEntry {
  attachments?: { path: string }[];
  hasEditorContext?: boolean;
  readOnly?: boolean;
  id: string; sessionId: string; targetSessionId?: string; promptId?: string; target: { kind: 'main' | 'team' | 'agent' | 'dm'; id: string; title: string };
  text: string; startedAt: string; endedAt?: string; status: string; pinned: boolean; label?: string; members: AgentHistoryMember[];
  requestFiles?: RequestFile[];
}
export interface AgentHistoryState { entries: AgentHistoryEntry[]; truncated: boolean }
export interface ConversationHostToUi {
  'conversation/tabsState': TabsState;
  'conversation/tabReply': CommandReply;
  'chat/queued': { clientMessageId: string; itemId: string };
  'chat/queueState': QueueState;
  'chat/queueReply': CommandReply;
  'agents/historyState': AgentHistoryState;
  'agents/historyReply': CommandReply;
}
export interface ConversationUiToHost {
  /** Open a partner, or activate/close/stop/reorder the tab or background session identified by its session id. */
  'conversation/tab': { requestId: string; action: 'open' | 'activate' | 'close' | 'stop' | 'reorder'; partner?: ConversationPartner; sessionId?: string; targetSessionId?: string; after?: boolean; switching?: boolean };
  /** steer: the item leaves the queue and goes to the running agent now (with nothing running it is sent normally). */
  'chat/queue': { requestId: string; sessionId?: string; action: 'edit' | 'remove' | 'move' | 'clear' | 'pause' | 'resume' | 'steer'; id?: string; text?: string; index?: number };
  /** With ids, clear only selected finished, unpinned records in the workspace; root and sessionId bind the requesting view. */
  'agents/history': { requestId: string; action: 'refresh' | 'delete' | 'clear' | 'pin' | 'unpin' | 'label' | 'rerun'; id?: string; label?: string; filter?: HistoryFilter; ids?: string[]; root?: string; sessionId?: string };
}
