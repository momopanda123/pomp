/**
 * UI protocol between this page and the Visual Studio host.
 * Mirrors docs/ui-protocol.md and src/Pomp.Contracts/Ui/UiProtocol.cs (camelCase JSON, enums as camelCase strings).
 * The page only ever talks to `window.chrome.webview`; it never reaches omp or Visual Studio directly.
 */

import type { CodeReference } from './codeReferences';
import type { ConversationHostToUi, ConversationPartner, ConversationUiToHost } from './conversationProtocol';
import type { MoveTarget, ToolsHostToUi, ToolsUiToHost } from './toolsProtocol';
import type { RemoteHostToUi, RemoteUiToHost } from './remoteChannels';

// ---- Shared enumerations -------------------------------------------------------------------

export type BridgeStateName =
  | 'stopped'
  | 'starting'
  | 'handshaking'
  | 'running'
  | 'reconnecting'
  | 'failed'
  | 'stopping';
export type ThemeKind = 'dark' | 'light';
export type Level = 'info' | 'warning' | 'error';
export type LogLevel = 'debug' | 'info' | 'warning' | 'error';
export type TurnStatus = 'completed' | 'aborted' | 'error';
export type PermissionSource = 'hostTool' | 'ompApproval';
export type PermissionKind =
  | 'fileWrite'
  | 'projectChange'
  | 'processExec'
  | 'debuggerControl'
  | 'breakpointChange'
  | 'bookmarkChange'
  | 'packageChange'
  | 'vcsWrite'
  | 'testRun'
  | 'other';
export type PermissionDecision = 'allow' | 'allowForSession' | 'alwaysAllow' | 'deny';
export type DialogMethod = 'select' | 'confirm' | 'input' | 'editor' | 'form';
/** A submitted form (`dialog/respond.data`): values by control name. */
export type DialogFormData = Record<string, string | number | boolean | string[]>;

/** Undefined continues the current tab; main marks a local-only retry in a team conversation. */
export type SendTarget = { kind: 'team' | 'agent' | 'instance' | 'main'; id: string };

// ---- Host -> UI payloads -------------------------------------------------------------------

export interface HostHelloPayload {
  version: string;
  vsVersion?: string;
  /** UI culture, e.g. "ko-KR". */
  locale?: string;
  includeEditorContextByDefault: boolean;
  /** Older hosts can silently ignore a linked file's project ownership. */
  workTargets?: boolean;
  defaultStrictWorkScope?: boolean;
  composerPredictions: boolean;
  /** Word completion in the chat input (Tools > Options > Pomp > Chat); absent on an older host (= on). */
  wordCompletion?: boolean;
  /** Show completed-turn performance in chat; on unless disabled in the host's Chat options. */
  showTurnBenchmarks?: boolean;
  /** Automatically expand newly mounted thinking blocks in chat (Tools > Options > Pomp > Chat). */
  autoExpandThinking?: boolean;
  /** Account quota bars show remaining capacity when true. Older hosts show usage. */
  showRemainingQuota?: boolean;
  /** Applied approval mode; absent on an older host (= alwaysAsk). Changed with `permission/mode`. */
  approvalMode?: ApprovalMode;
  questionsEnabled?: boolean;
  /** The page's shortcuts (Tools > Options > Pomp > Shortcuts); absent keys keep {@link DEFAULT_SHORTCUTS}. */
  shortcuts?: Partial<PageShortcuts>;
}

/** The host's approval policy for subsequent tool calls. */
export type ApprovalMode = 'alwaysAsk' | 'write' | 'yolo';
export const APPROVAL_MODES: readonly ApprovalMode[] = ['alwaysAsk', 'write', 'yolo'];

/**
 * Keyboard shortcuts of the page as chord strings ("Ctrl+Alt+T": optional Ctrl/Alt/Shift and one key; '' = none), see shortcuts.ts.
 * `send` is 'Enter' (Shift+Enter inserts a line break, Ctrl+Enter steers) or 'Ctrl+Enter' (Enter inserts a line break).
 */
export interface PageShortcuts {
  send: 'Enter' | 'Ctrl+Enter';
  /** Opens the composer's one-message send-target picker. */
  sendTargetPicker: string;
  /** The previous / next agent or team of that list becomes the target (past either end: the chat's partner again). */
  previousTarget: string;
  nextTarget: string;
  /** Activates the previous / next chat tab (wrapping around), also while typing in the message input. */
  previousChatTab: string;
  nextChatTab: string;
  /** Opens or closes the composer's context basket (arrow keys move between its files, Space checks one). */
  contextBasket: string;
  /** Turns "include editor context" on or off. */
  editorContext: string;
  /** Host-only toggles; neither submits a prompt. */
  liveFollow: string;
  liveBookmarks: string;
  /** Opens the composer's permission-mode picker. */
  permissionMode: string;
  /** Answers the pending request card: allow once / confirm. */
  allow: string;
  /** Answers the pending request card: deny / cancel. */
  deny: string;
  /** Moves the focus back to the editor; the page sends `ui/toggleFocus` itself (keys inside the WebView never reach Visual Studio). */
  toggleFocus: string;
}
export const DEFAULT_SHORTCUTS: PageShortcuts = { send: 'Enter', sendTargetPicker: 'Ctrl+Alt+T', previousTarget: 'Alt+,', nextTarget: 'Alt+.', previousChatTab: 'Ctrl+PageUp', nextChatTab: 'Ctrl+PageDown', contextBasket: 'Alt+;', editorContext: "Alt+'", liveFollow: 'Alt+L', liveBookmarks: 'Alt+K', permissionMode: 'Alt+Q', allow: 'Alt+A', deny: 'Alt+D', toggleFocus: 'Alt+J' };

/** `bridge/state.reason` of a failed bridge whose cause is a missing model provider: the page shows the engine setup panel. */
export const SETUP_REQUIRED = 'setupRequired';

export interface BridgeStatePayload {
  state: BridgeStateName;
  message?: string;
  attempt?: number;
  nextRetryMs?: number;
  /** Why the bridge failed, when the page should react specifically; kept as string so unknown future reasons still render. */
  reason?: string;
}

// ---- Engine setup (accounts / login / API keys / model / usage), docs/ui-protocol.md "Engine setup" ----

export type SetupLoginStateName = 'idle' | 'running' | 'succeeded' | 'failed';

/** The running sign-in waits for this input (e.g. an authorization code to paste). Its answer is a secret. */
export interface SetupLoginPrompt {
  id: string;
  message: string;
  placeholder?: string;
}

export interface SetupLogin {
  state: SetupLoginStateName;
  provider?: string;
  message?: string;
  /** The `open_url` of the running sign-in; the host already opened it in the browser. */
  url?: string;
  instructions?: string;
  /** Latest progress text (omp `notify`). */
  progress?: string;
  prompt?: SetupLoginPrompt;
}

/** One stored sign-in credential of a provider, from omp's `get_logout_accounts`. */
export interface SetupProviderAccount {
  credentialId: number;
  label: string;
  detail?: string;
  type: 'oauth' | 'api_key';
  active?: boolean;
}

/** An entry omp can sign in to (about 100), from the host's auth helper (`listProviders`). */
export interface SetupProvider {
  id: string;
  name: string;
  /** How omp signs in to it: with nothing but a pasted API key (offered with the API keys, not as a sign-in tile), or a sign-in. */
  kind: 'apiKey' | 'signIn';
  authenticated: boolean;
  available: boolean;
  /** Stored credentials for this provider (OAuth accounts or login-entered API keys); absent when unavailable (older engine / ACP). */
  accounts?: SetupProviderAccount[];
}

/** A provider the host lets a key be saved for, with the environment variable omp reads it from. */
export interface SetupApiKeyProvider {
  id: string;
  label: string;
  envVar: string;
}

/** A saved key. The key itself never leaves the host. */
export interface SetupSavedKey {
  id: string;
  provider: string;
  envVar: string;
  savedUtc: string;
  /** Optional user-friendly label (e.g. "Personal", "Work"). */
  label?: string;
  /** True for the key passed in the provider's env var when starting omp. */
  active: boolean;
}

/** The API formats a local model server can speak, as omp's own ids; a server saved without one speaks the first. */
export const LOCAL_SERVER_APIS = ['openai-completions', 'openai-responses', 'anthropic-messages'] as const;
export type LocalServerApi = (typeof LOCAL_SERVER_APIS)[number];

/** Live reachability reported by the running engine for a saved model server. */
export const LOCAL_SERVER_STATUSES = ['online', 'offline', 'restartRequired'] as const;
export type LocalServerStatus = (typeof LOCAL_SERVER_STATUSES)[number];

/** A model server the user runs, saved in the key form; its models appear under provider `id`. */
export interface SetupLocalServer {
  id: string;
  name: string;
  address: string;
  /** The format requests to it go out in. */
  api: LocalServerApi;
  /** A key is saved for it (the key itself never leaves the host). */
  hasKey: boolean;
  savedUtc: string;
  /** Connected from another PC's shared models (`connectSharedModels`); it carries that PC's pinned certificate. */
  shared?: boolean;
  /** Live reachability in the running engine; absent before the engine probes it. */
  status?: LocalServerStatus;
  /** Short localized reason when `status` is `offline` (e.g. "Connection timed out"). */
  statusDetail?: string;
}

export type ModelShareStateName = 'off' | 'starting' | 'on' | 'failed';

/** An up IPv4 address of this PC the shared models can be offered on. */
export interface ModelShareAddress {
  address: string;
  name: string;
}

/** The one active connection code (never a token): grouped text `ABCD-EFGH-…` and when it stops working. */
export interface ModelShareCodeInfo {
  code: string;
  expiresUtc: string;
}

/** A PC connected to this PC's shared models. */
export interface ModelShareClient {
  name: string;
  createdUtc: string;
}

/** This PC's model sharing ("share my models with another PC"); absent when the host does not offer it. */
export interface SetupModelShare {
  state: ModelShareStateName;
  error: string | null;
  address: string | null;
  port: number;
  addresses: ModelShareAddress[];
  models: number | null;
  code: ModelShareCodeInfo | null;
  clients: ModelShareClient[];
}

export interface SetupModel {
  provider: string;
  id: string;
  name?: string;
  /** Explicit worker levels for this model, not the current chat. */
  thinkingLevels?: string[];
}

export type EditorModelChoice = 'auto' | 'chat' | 'model';

/** Model used by editor features, independently of the chat session. Auto resolves to omp's fast @smol model. */
export interface SetupEditorModel {
  choice: EditorModelChoice;
  model?: { provider: string; id: string };
  effective?: SetupModel;
  resolving?: boolean;
  error?: string;
}

/** omp model roles configurable in POMP (written into the live omp overlay). */
export const MODEL_ROLES = ['smol', 'slow', 'task', 'plan', 'commit', 'vision'] as const;
export type ModelRoleKey = (typeof MODEL_ROLES)[number];
export type ModelRoleChoice = 'auto' | 'model';

export interface SetupModelRole {
  choice: ModelRoleChoice;
  model?: { provider: string; id: string };
  effective?: SetupModel;
  resolving?: boolean;
  error?: string;
}

export type SetupModelRoles = Partial<Record<ModelRoleKey, SetupModelRole>>;

export type UsageStatus = 'ok' | 'warning' | 'exhausted' | 'unknown';

/** One rate limit of an account (a 5 hour window, a weekly cap, ...). */
export interface UsageLimit {
  label: string;
  /** For example "5 Hour", "7 Day". */
  window?: string;
  /** ISO 8601 (UTC). */
  resetsAt?: string;
  /** A tick, regeneration or expiry is not a full quota reset. */
  resetLabel?: string;
  /** 0..1 when known. */
  usedFraction?: number;
  used?: number;
  limit?: number;
  remaining?: number;
  unlimited?: boolean;
  /** A refusal/cooldown, not a measured fraction of a quota. */
  retryAfter?: boolean;
  unit?: string;
  status: UsageStatus;
  /** omp scope: counted for every model of the account. */
  shared?: boolean;
  /** omp scope: the one model family it counts (opus, sonnet, fable, spark...). */
  tier?: string;
  /** omp scope: the one model id it counts. */
  modelId?: string;
}

export interface UsageReport {
  /** Native observation time; a deadline already past at observation does not invalidate a reported value. */
  fetchedAt?: string;
  /** The subscription plan when the provider names it (e.g. Codex "prolite", "plus", "pro"). */
  plan?: string;
  provider: string;
  /** Email / account id label, when omp reports one. */
  account?: string;
  /** Organization / workspace name or id when distinct from `account`. */
  org?: string;
  /** Account id when distinct from `account`. */
  accountId?: string;
  /** Stored omp credential row id that produced this report, when known. */
  credentialId?: number;
  /** Contributing credential row ids when omp merged duplicate reports for one account. */
  credentialIds?: number[];
  limits: UsageLimit[];
}

export interface SetupUsagePayload {
  /** Host-local completion number. Acknowledgements and unrelated setup snapshots keep the previous number. */
  revision?: number;
  /** When the host fetched it (ISO 8601 text, or a number of milliseconds since the epoch). */
  fetchedAt?: string | number;
  reports: UsageReport[];
  unreportedProviders?: string[];
  /** OAuth providers that rejected a usage request with HTTP 401/403. */
  reauthProviders?: string[];
  error?: string;
}

/** `setup/state` (host -> page): everything the account panel and the composer pickers show. Carries no secret. */
export interface SetupStatePayload {
  /** Echo of the `setup/command` this state answers; absent for states the host posts on its own. */
  requestId?: string;
  /** Why that command failed. */
  error?: string;
  /** From the auth helper; absent until `listProviders` was answered. */
  providers?: SetupProvider[];
  providersError?: string;
  login: SetupLogin;
  apiKeyProviders: SetupApiKeyProvider[];
  keys: SetupSavedKey[];
  localServers: SetupLocalServer[];
  /** Saved local server edits not yet acknowledged by this engine, including removal of the last server. */
  localServerSyncPending?: boolean;
  models?: SetupModel[];
  modelsError?: string;
  currentModel?: { provider: string; id: string };
  editorModel?: SetupEditorModel;
  modelRoles?: SetupModelRoles;
  /** Levels the current model offers (get_available_thinking_levels) and the session's level. */
  thinkingLevels?: string[];
  currentThinking?: string;
  usage?: SetupUsagePayload;
  usageLoading?: boolean;
  /** Credentials changed while omp was running: it must restart to use them. */
  restartRecommended?: boolean;
  /** Model sharing of this PC; absent when the host does not offer it. */
  modelShare?: SetupModelShare;
}

/**
 * `setup/command` (page -> host). `key` is only ever part of `saveKey` and `value` of `answerPrompt`: both are secrets, kept
 * only in the input that produced them and never stored or logged by the page.
 */
export type SetupCommand = { requestId: string } & (
  | { action: 'refresh' | 'listProviders' | 'cancelLogin' | 'listModels' | 'refreshModels' | 'listThinking' | 'listUsage' | 'resolveEditorModel' }
  | { action: 'login'; provider: string }
  | { action: 'loginConsole'; provider?: string }
  | { action: 'answerPrompt'; promptId: string; value?: string }
  | { action: 'saveKey'; provider: string; key?: string; id?: string; label?: string }
  | { action: 'activateKey'; provider: string; id: string }
  | { action: 'removeKey'; provider: string; id?: string }
  /** Adds a local model server, or replaces the one with `id`; an empty `key` keeps its saved key, a missing `api` its format. */
  | { action: 'saveLocalServer'; id?: string; name: string; address: string; key?: string; api?: LocalServerApi }
  | { action: 'removeLocalServer'; id: string }
  /** Turns sharing this PC's models on or off. */
  | { action: 'shareEnable'; enabled: boolean }
  /** The address and port the shared models are offered on (restarts sharing when on). */
  | { action: 'shareConfigure'; address: string; port: number }
  /** Replaces the connection code with a new one. */
  | { action: 'shareNewCode' }
  /** Disconnects a connected PC. */
  | { action: 'shareRevoke'; name: string }
  /** Connects to another PC's shared models: `address` is `host[:port]`, `code` the normalized one-time code (a secret). */
  | { action: 'connectSharedModels'; address: string; code: string }
  /** Signs out of one stored account (`credentialId`), or every login omp stored for the provider when omitted; POMP-saved API keys stay. */
  | { action: 'logout'; provider: string; credentialId?: number }
  | { action: 'setModel'; provider: string; modelId: string }
  | { action: 'setEditorModel'; choice: 'auto' | 'chat' }
  | { action: 'setEditorModel'; choice: 'model'; provider: string; modelId: string }
  | { action: 'setModelRole'; role: ModelRoleKey; choice: 'auto' }
  | { action: 'setModelRole'; role: ModelRoleKey; choice: 'model'; provider: string; modelId: string }
  | { action: 'setThinking'; level: string }
);

export interface ThemePayload {
  kind: ThemeKind;
  /** CSS custom properties, e.g. { "--pomp-bg": "#1e1e1e" }. */
  colors: Record<string, string>;
  fontFamily?: string;
  fontSizePx?: number;
}

export interface ModelInfo {
  contextWindow?: number;
  provider: string;
  id: string;
  name?: string;
}

export interface ContextUsage {
  tokens: number;
  estimated?: boolean;
  contextWindow: number;
  percent: number;
  /** By source (the engine's /context breakdown, refreshed after each turn); absent until the host measured it. */
  breakdown?: ContextBreakdown;
}

/**
 * Tokens of the context window by source: system prompt, tool definitions (`systemTools` in total; `hostTools` and `mcpTools` are the
 * host's estimates of the VS and MCP shares inside it), context files (rules, AGENTS.md), the skills list and the messages.
 * `free` and `autoCompactBuffer` are the engine's figures for the rest of the window.
 */
export interface ContextBreakdown {
  systemPrompt: number;
  systemTools: number;
  hostTools: number;
  mcpTools: number;
  systemContext: number;
  skills: number;
  messages: number;
  /** The engine printed no "Messages" row: `messages` is the host's estimate (usage total minus the printed rows). */
  messagesEstimated?: boolean;
  autoCompactBuffer: number;
  free: number;
  contextWindow: number;
  measuredAt: string;
}

/** Host → UI answer to `workspace/countBasketTokens`: a characters-based estimate (not the model's tokenizer). */
export interface BasketTokens { requestId: string; ok: boolean; tokens: number; editorContext: number; attachments: number; error?: string }

/**
 * workspace/trustState (docs/ui-protocol.md "작업 영역 신뢰"): what omp would load from the workspace that runs code, starts processes,
 * changes approvals or pulls outside files into the conversation. `required && !trusted`: omp is not started (bridge reason
 * `workspaceTrustRequired`) until the user trusts exactly this set (`fingerprint`).
 */
export interface WorkspaceTrustState {
  requestId?: string; root: string; required: boolean; trusted: boolean; fingerprint: string; truncated?: boolean; error?: string;
  files: { path: string; kind: 'settings' | 'mcp' | 'tools' | 'lsp' | 'plugins' | 'extensions' | 'include' | string; detail?: string }[];
}
export const WORKSPACE_TRUST_REQUIRED = 'workspaceTrustRequired';

/** `project`: shared with the workspace; `user`: every project of this user. */
export type KnowledgeScope = 'project' | 'user';
/** `pinned`: included in every conversation; `auto`: helper model selects when relevant; `manual`: only when ticked in the basket. */
export type KnowledgeMode = 'pinned' | 'auto' | 'manual';
/** For `auto` knowledge: `session` stays active in the conversation once selected; `turn` is re-evaluated on every turn. */
export type KnowledgeAutoRetention = 'session' | 'turn';
/** Where the selected lines are now, as the host found them in the file on disk. */
export type KnowledgeAnchorStatus = 'current' | 'moved' | 'changed' | 'missing';
export interface KnowledgeLocation { path: string; startLine: number; endLine: number }
export interface KnowledgeAnchor extends KnowledgeLocation { status: KnowledgeAnchorStatus }
export interface KnowledgeProposal { id: string; text: string; anchor?: KnowledgeAnchor }
/** One Markdown document. Proposals are not part of its body until accepted. */
export interface KnowledgeItem {
  id: string; name: string; color: string; scope: KnowledgeScope; revision: number; createdAt: string; updatedAt: string;
  /** Opaque digest of the entire stored row, including edits outside the page that do not bump revision. */
  rowHash: string;
  /** Full path of the knowledge Markdown file on disk (`<root>/.pomp/knowledge/<slug>.md` or `~/.pomp/knowledge/<slug>.md`). */
  file?: string;
  /** Names of the roles and ids of the teams that always get this knowledge. */
  roles: string[]; teams: string[];
  /** An agent proposed this name and the user has not accepted anything yet. */
  candidate: boolean;
  /** Preselected in each conversation unless unticked in that conversation's basket (`mode === 'pinned'`). */
  default: boolean;
  /** How this knowledge enters a conversation: pinned, auto-selected by the helper model, or manual. */
  mode: KnowledgeMode;
  /** Retention when `mode === 'auto'`: stays in the conversation or applies per turn. */
  autoRetention: KnowledgeAutoRetention;
  body: string;
  anchors: Array<KnowledgeAnchor & { id: string }>;
  proposals: KnowledgeProposal[];
}
/** A host-issued startup update plan contains category IDs, counts, and live progress — never private contents or paths. */
export interface KnowledgeUpdateCategory { id: string; count: number }
export interface KnowledgeUpdateProgress { completed: number; total: number; failed: number; skipped: number; current?: string }
export interface KnowledgeMigration {
  planId?: string; project?: number; user?: number; share?: boolean; deferred?: boolean; running?: boolean;
  needsModel?: boolean; categories?: KnowledgeUpdateCategory[]; progress?: KnowledgeUpdateProgress;
  blocked: KnowledgeScope[]; localPending?: boolean; error?: string;
}
export interface KnowledgeSummaryJob {
  jobId: string; status: 'running' | 'paused' | 'cancelled' | 'completed';
  provider: string; modelId: string; thinkingLevel?: string; total: number; completed: number; failed: number; skipped: number;
  /** Already committed update steps, outside the per-knowledge outcome counters. */
  fileSteps?: number;
  large?: number; current?: string; error?: string;
}
/** An enabled rule and whether the current conversation uses it. */
export interface ConversationRule { id: string; name: string; selected: boolean }
/** The full knowledge list of a workspace and the conversation's selection; the answer to every `knowledge/command`. */
export interface KnowledgeState {
  requestId?: string | null; root: string; sessionId?: string | null;
  created?: MoveTarget;
  /** Ids of the knowledge selected for the current conversation. */
  selected: string[];
  /** The rules that are pinned or automatic in Tools › Rules. */
  rules?: ConversationRule[];
  /** Global auto-inclusion across both scopes, before basket overrides and independent of the items that fit in this message. */
  autoContext?: { total: number; enabled: number; included: number; estimatedTokens: number };
  hidden?: number;
  migration?: KnowledgeMigration;
  /** Opaque approval token for all eligible current knowledge, including rows omitted from `items`. */
  summaryPlanId?: string;
  summaryJob?: KnowledgeSummaryJob;
  items: KnowledgeItem[]; error?: string;
}
/** The editor's "Add to Knowledge ▸ New": selected lines to save with their location. */
export interface KnowledgeDraft extends KnowledgeLocation { root: string; text: string }
export interface KnowledgeFields { name: string; color: string; scope: KnowledgeScope; mode?: KnowledgeMode; autoRetention?: KnowledgeAutoRetention }
interface KnowledgeTarget { id: string; revision: number; expectedHash: string }
/** What the page asks of the knowledge store; the host answers each with a full `knowledge/state` carrying the same `requestId`. */
export type KnowledgeCommand =
  | { action: 'refresh' }
  | { action: 'migrate'; planId: string; provider?: string; modelId?: string; thinkingLevel?: string; server?: Pick<SetupLocalServer, 'address' | 'api'> }
  | { action: 'reoptimize'; planId: string; provider: string; modelId: string; thinkingLevel?: string; server?: Pick<SetupLocalServer, 'address' | 'api'> }
  | { action: 'deferMigration'; planId: string }
  | { action: 'cancelReoptimize'; jobId: string }
  | { action: 'retryReoptimize'; jobId: string; provider?: string; modelId?: string; thinkingLevel?: string; server?: Pick<SetupLocalServer, 'address' | 'api'> }
  | { action: 'create'; knowledge: KnowledgeFields & { body?: string }; anchor?: KnowledgeLocation; forMove?: boolean }
  | { action: 'move'; id: string; targetId: string; after: boolean }
  | (KnowledgeTarget & (
    | { action: 'update'; knowledge: Required<KnowledgeFields> & { body?: string } }
    | { action: 'delete'; forRule?: MoveTarget }
    | { action: 'setDefault'; on: boolean }
    | { action: 'setMode'; mode: KnowledgeMode }
    | { action: 'append'; scope: KnowledgeScope; text: string; anchor?: KnowledgeLocation }
    | { action: 'acceptProposal' | 'rejectProposal'; proposalId: string }
  ))
  | { action: 'assign'; kind: 'role' | 'team'; name: string; visibleIds: string[]; ids: string[]; expectedHashes: Record<string, string> }
  | { action: 'select'; ids: string[] }
  | { action: 'selectRule'; id: string; on: boolean }
  | { action: 'open'; id: string }
  | { action: 'openAnchor'; path: string; line: number };
/** An ordered, reusable workspace workflow. Each run gets its own conversation plan and task statuses. */
export interface SavedWorkflow { id: string; revision: number; name: string; tasks: string[] }
/** An automation rule (AgentHookStore): an event, a schedule or Run now only triggers it. Event-driven actions that send messages need the per-conversation switch. */
export interface AgentHookRule {
  id: string; name: string; enabled: boolean;
  event: 'agent.completed' | 'agent.failed' | 'team.completed' | 'team.failed' | 'feedback.waiting' | 'ide.saved' | 'ide.build.succeeded' | 'ide.build.failed' | 'schedule' | 'manual';
  sourceKind: 'any' | 'agent' | 'team'; sourceId?: string;
  /** ide.saved only: workspace-relative glob, default `**` (docs/architecture.md §8.10). */
  glob?: string;
  /** event `schedule` only: a 5-field local-time cron (`m h dom mon dow`) or `once YYYY-MM-DDTHH:MM`. */
  schedule?: string;
  action: 'notify' | 'forward' | 'prompt' | 'workflow';
  /** Saved definition, never the running conversation's plan. */
  workflowId?: string;
  /** All actions except notify. */
  targetKind?: 'main' | 'agent' | 'team'; targetId?: string;
  message: string; revision: number;
  /** New conversation and workflow: what the run may do. Absent = `readOnly`. */
  access?: AutomationAccess;
  /** New conversation and workflow, whole numbers: tokens one run / the rule's runs since local midnight may use (10,000–50,000,000), runs an hour
   * a schedule or an event may start (1–60; Run now is exempt). Absent = no limit. */
  tokensPerRun?: number; tokensPerDay?: number; runsPerHour?: number;
  /** Any rule but event `manual`: `YYYY-MM-DD` local date, inclusive; later, schedules and events no longer start it (Run now still does). */
  until?: string;
  /** New conversation and workflow: when the chat gets a notice. Absent = `failure`. */
  notify?: 'failure' | 'always';
}
export type AutomationAccess = 'readOnly' | 'mode';
/** One row of the workspace's automation run history (newest first, at most 100). */
export interface AutomationRun {
  id: string; ruleId: string; rule: string; workflowId?: string;
  trigger: 'schedule' | 'catchup' | 'manual' | 'event';
  status: 'starting' | 'delivered' | 'waiting' | 'working' | 'approval' | 'done' | 'failed' | 'stopped' | 'skipped' | 'notified';
  at: string; scheduledFor?: string; endedAt?: string;
  /** Host text in the UI language: skip reason, error, folded catch-up misses. */
  detail?: string;
  /** The run's conversation; the page can open it. */
  sessionId?: string;
  /** Tokens the run used. */
  tokens?: number;
  access?: AutomationAccess;
}
/** The next planned run of an enabled schedule rule; `next` absent = none planned. */
export interface AutomationSchedule { id: string; next?: string }
export interface AgentHooksState {
  requestId?: string | null; root: string; sessionId?: string | null; autoForward: boolean; forwards: number; maxForwards: number;
  log: { id: string; at: string; rule: string; event: string; source: string; outcome: string }[]; rules: AgentHookRule[]; error?: string;
  runs?: AutomationRun[]; schedules?: AutomationSchedule[]; workflows?: SavedWorkflow[];
}
/** Supported statuses: pending, in_progress, completed, abandoned. */
export interface AgentPlanTask { content: string; status: string }
export interface AgentPlanPhase { name: string; tasks: AgentPlanTask[] }
/** One page of the whole plan; phase/task are indexes into the whole plan. */
export interface AgentPlanPage {
  requestId: string; ok: boolean; error?: string; revision?: string; editable?: boolean;
  /** While the agent works, tasks not in progress may be added, changed, deleted or reordered. */
  editableWhileWorking?: boolean; page: number; size: number; total: number;
  /** Completed tasks of the whole plan (not only the matching ones): what clearCompleted removes. */
  completedCount?: number;
  phases: { index: number; name: string; taskCount: number }[];
  rows: { phase: number; task: number; content: string; status: string }[];
}
export type AgentPlanEdit = { requestId: string; root: string; sessionId: string; revision: string } & (
  | { op: 'addTask'; phase: number; content: string; status?: string }
  | { op: 'updateTask'; phase: number; task: number; content?: string; status?: string }
  | { op: 'deleteTask'; phase: number; task: number }
  | { op: 'addPhase'; name: string; content: string; status?: string }
  /** Removes every completed task of the whole plan, and a phase it leaves empty. */
  | { op: 'clearCompleted' }
  /** Moves the task to index `toTask` of phase `toPhase` (counted once it has left its place); a phase it leaves empty is removed. */
  | { op: 'moveTask'; phase: number; task: number; toPhase: number; toTask: number }
  /** Makes the task the one in progress (any other goes back to pending); refused while the agent works. */
  | { op: 'startTask'; phase: number; task: number });

/** Host-only editor settings; receiving this payload advertises support (independent of engine readiness). */
export interface EditorFollowState {
  live: boolean;
  bookmarks: boolean;
  requestId?: string;
  error?: string;
}


export interface SessionInfoPayload {
  recoveryStatus?: 'ready' | 'restoring' | 'failed';
  recoveryMessage?: string;
  todoPhases?: AgentPlanPhase[];
  planTruncated?: boolean;
  /** Every task of the plan (todoPhases holds at most the first 200), the open ones, and the hash a page or edit names. */
  planTaskCount?: number; planOpenCount?: number; planRevision?: string;
  hasPendingAsyncWork?: boolean;
  model?: ModelInfo;
  thinkingLevel?: string;
  sessionId?: string;
  sessionName?: string;
  contextUsage?: ContextUsage;
  threeTurnCompaction?: boolean;
  isStreaming: boolean;
  workingDirectory?: string;
  /** omp's fast mode (priority service tier); absent before the first engine state. */
  fastMode?: FastMode;
  mode?: SessionMode;
}

export type PersistentThinking = 'auto' | 'off' | 'minimal' | 'low' | 'medium' | 'high' | 'xhigh' | 'max';

export interface UltraWorkerEntry {
  worker?: string;
  thinking?: string;
}

export interface SessionMode {
  mode: 'normal' | 'persistent' | 'ultra';
  persistentAvailable: boolean;
  persistentManaged?: boolean;
  /** Absent for legacy selections: adaptive on native, chat effort on managed. */
  persistentThinking?: PersistentThinking;
  ultraAvailable: boolean;
  /** POMP workers with the ordinary thinking level instead of a native effort override. */
  ultraManaged?: boolean;
  /** agent:<role> or model:<provider>/<id>; absent for automatic worker selection. */
  ultraWorker?: string;
  /** Omitted to use each worker's ordinary effort selection. */
  ultraThinking?: string;
  /** Ordered Ultra workers. The legacy fields mirror the first entry. */
  ultraWorkers?: UltraWorkerEntry[];
  /** VS option: maximum Ultra subagents to configure and run concurrently. */
  maxUltraWorkers?: number;
  defaultPersistent?: boolean;
  confirm?: boolean;
  /** VS option: default and ceiling for a Persistent selection. */
  maxMinutes: number;
  /** Active selection, not the elapsed time or the engine's live deadline. */
  durationMinutes?: number;
  tokenLimit?: number;
  phase?: 'ready' | 'requesting' | 'running' | 'resting' | 'completed' | 'cancelled' | 'expired' | 'error' | 'limited';
  startedAt?: number;
  deadline?: number;
  tokens?: number;
  sentMode?: string;
  sentTier?: string;
  responseTier?: string;
  effort?: string;
  warning?: string;
}

export interface FastMode {
  /** The current model's provider has a priority tier to switch. */
  available: boolean;
  /** Requested for the model's family. */
  enabled: boolean;
  /** In effect for the next request. */
  active: boolean;
}

/** Zero-based UTF-16 coordinates, exclusive end. A work target never carries document contents. */
export interface WorkRange {
  startLine: number; startColumn: number;
  endLine: number; endColumn: number;
  label: string; fingerprint?: string;
  symbolId?: string; symbolKind?: string;
  nameLine?: number; nameColumn?: number; nameLength?: number;
}

/** No kind means the physical file, even for a project/solution descriptor. */
export type RequestFile = { path: string; projectPath?: string; strict?: boolean } & (
  | { kind?: 'solution' | 'project' | 'folder'; range?: never }
  | { kind: 'range' | 'symbol'; range: WorkRange }
);
/** In the composer, `path` is the display name and `fullPath` is the wire path. */
export type DraftRequestFile = RequestFile & { fullPath: string };

export function validRequestPath(value: unknown): value is string {
  return typeof value === 'string' && value.length <= 4096 && /^(?:[a-z]:[\\/]|[\\/]{2}[^\\/]+[\\/][^\\/]+(?:[\\/]|$)|\/(?!\/))/iu.test(value)
    && !/[\p{Cc}\u061c\u200e\u200f\u2028-\u202e\u2066-\u2069]/u.test(value);
}

function coordinate(value: unknown): value is number {
  return typeof value === 'number' && Number.isInteger(value) && value >= 0 && value <= 2_147_483_647;
}

/** Validate a target as a unit. Dropping a bad range, kind or project can change what will be edited. */
export function validRequestFile(value: unknown, draft = false): value is RequestFile {
  const file = protocolRecord(value);
  if (typeof file.path !== 'string' || !validRequestPath(draft ? file.fullPath : file.path)
    || (file.strict != null && typeof file.strict !== 'boolean')
    || (file.projectPath != null && !validRequestPath(file.projectPath))) return false;
  if (file.kind !== 'range' && file.kind !== 'symbol') {
    return file.range == null && (file.kind == null || file.kind === 'solution' || file.kind === 'project' || file.kind === 'folder');
  }
  const { startLine, startColumn, endLine, endColumn, label, fingerprint, symbolId, symbolKind, nameLine, nameColumn, nameLength } = protocolRecord(file.range);
  return coordinate(startLine) && coordinate(startColumn) && coordinate(endLine) && coordinate(endColumn)
    && (endLine > startLine || endLine === startLine && endColumn > startColumn)
    && typeof label === 'string' && !!label.trim() && label.length <= 512 && !/[\p{Cc}\u2028\u2029]/u.test(label)
    && (symbolId === undefined || file.kind === 'symbol' && typeof symbolId === 'string' && /^[0-9a-f]{64}$/u.test(symbolId))
    && (symbolKind === undefined || typeof symbolKind === 'string' && !!symbolKind.trim() && symbolKind.length <= 128 && !/[\p{Cc}\u2028\u2029]/u.test(symbolKind))
    && (nameLine === undefined && nameColumn === undefined && nameLength === undefined ||
      coordinate(nameLine) && coordinate(nameColumn) && coordinate(nameLength) && nameLength > 0 && coordinate(nameColumn + nameLength)
      && (nameLine > startLine || nameLine === startLine && nameColumn >= startColumn)
      && (nameLine < endLine || nameLine === endLine && nameColumn + nameLength <= endColumn))
    && (fingerprint == null || typeof fingerprint === 'string' && /^[0-9a-f]{64}$/u.test(fingerprint));
}

export function requestFilePayload({ fullPath, kind, projectPath, range, strict }: DraftRequestFile): RequestFile {
  const file = { path: fullPath, ...(projectPath ? { projectPath } : {}), ...(strict ? { strict: true } : {}) };
  if (kind !== 'range' && kind !== 'symbol') return kind ? { ...file, kind } : file;
  const { startLine, startColumn, endLine, endColumn, label, fingerprint, symbolId, symbolKind, nameLine, nameColumn, nameLength } = range;
  return { ...file, kind, range: { startLine, startColumn, endLine, endColumn, label, ...(fingerprint ? { fingerprint } : {}),
    ...(symbolId ? { symbolId } : {}), ...(symbolKind ? { symbolKind } : {}), ...(nameLine !== undefined ? { nameLine, nameColumn, nameLength } : {}) } };
}

export function validEditorSnapshot(value: unknown): value is string {
  const open = '<vs_context>\n', close = '\n</vs_context>';
  return typeof value === 'string' && value.length > open.length + close.length && value.length <= 200_000
    && value.startsWith(open) && value.endsWith(close)
    && !/<\s*\/?\s*vs_context/iu.test(value.slice(open.length, -close.length));
}

/**
 * Host → UI: the editor menu addresses the selected chat. Files go into its basket; text without `send` is appended to its draft.
 * A request to send is a separate message, leaving any typed draft alone. If the chat cannot accept it, the text stays in that draft.
 */
export interface ComposerPrefill {
  /** New instructions default to writable. Without text, omission keeps the draft's policy. */
  readOnly?: boolean;
  /** Origin conversation at editor invocation, not a one-message recipient. Older hosts may omit it. */
  sessionId?: string;
  text?: string;
  /** Editor snapshot inserted at the active draft's selection, never sent automatically. */
  codeReference?: CodeReference;
  /** One atomic insertion, in selection order. Never a replacement for the draft's work targets. */
  codeReferences?: CodeReference[];
  /** Mixed selection: consume the next file ('f') or code snapshot ('c') in the given order. */
  referenceOrder?: string;
  /** Solution Explorer references inserted at the caret, not task scope. */
  inlinePaths?: string[];
  files?: WorkspaceFile[];
  /** Explicit targets for a confirmed Explorer question or the draft, distinct from reference attachments. */
  requestFiles?: DraftRequestFile[];
  /** When true, appends `requestFiles` to the draft's current work targets instead of replacing them. */
  appendRequestFiles?: boolean;
  includeEditorContext?: boolean;
  editorSnapshot?: string;
  send?: boolean;
  /** Selects a one-message recipient in the originating chat (the editor menu's "to agent or team"). */
  target?: { kind: 'agent' | 'team'; id: string };
  /** Opens the send-target picker in that chat (the editor menu's "show all"). */
  pickTarget?: boolean;
}

/** Which omp engine runs: the one the POMP package ships and pins (verified), or another one (options path, installed omp). */
export interface EngineInfo {
  source: 'bundled' | 'settings' | 'installed';
  /** Known for the bundled engine (its manifest) and, after `omp --version`, for others. */
  version?: string;
  /** Exactly the engine this POMP release was tested with (size and SHA-256 checked). */
  verified: boolean;
  /** The omp version this POMP release ships; absent in a development package without an engine. */
  expectedVersion?: string;
  /** Path of an engine that is not the bundled one. */
  path?: string;
}

/** The one answer to a `session/fast`; `session/info` follows with the new state. */
export interface SessionFastResult {
  requestId?: string;
  ok: boolean;
  error?: string;
  enabled: boolean;
  active: boolean;
}

export interface TurnStartedPayload {
  readOnly?: boolean;
  hasEditorContext?: boolean;
  promptId: string;
  timestamp?: number;
  clientMessageId?: string;
  /** Original user input, without injected editor context; used when rebuilding a replayed bubble. */
  text?: string;
  attachments?: { path: string }[];
  requestFiles?: RequestFile[];
  /** Active editor reference actually included in this turn's prompt, also restored on replay. */
  editorContext?: { path: string; startLine?: number; endLine?: number; caretLine?: number };
  team?: string | null;
  agent?: string | null;
  agentInstance?: string | null;
  /** The conversation answered itself (no team, agent or instance): a retry keeps that destination. */
  main?: boolean | null;
}

/** Host-issued identity for this visible bubble in this conversation. Never resolve an entry from its displayed text. */
export interface MessageTarget {
  sessionId: string;
  role: 'user' | 'assistant';
  bubbleId: string;
  promptId?: string;
  entryId?: string;
  /** Original request shared by replies, not the entry at which a fork would cut. */
  retryEntryId?: string;
  canRetry?: boolean;
}
export type MessageAction = 'cancel' | 'rewind' | 'retry' | 'fork';

/** A message the user steered into the running agent (`chat/steered`): shown as a user bubble inside the running turn. */
export interface SteeredPayload {
  steerId: string;
  timestamp?: number;
  clientMessageId?: string;
  text: string;
  attachments?: { path: string }[];
  requestFiles?: RequestFile[];
  editorContext?: TurnStartedPayload['editorContext'];
}
/** The subagent accepted a direct message; its reply continues in the agent's conversation, not this chat turn. */
export interface SubagentAcceptedPayload {
  messageId: string;
  timestamp?: number;
  clientMessageId?: string;
  text: string;
  agentInstance: string;
  attachments?: { path: string }[];
  requestFiles?: RequestFile[];
  editorContext?: TurnStartedPayload['editorContext'];
}
/** Where a message sent to another agent or team stands in that partner's tab; `unknown`: restored without a recorded outcome. */
export type RelayStatus = 'sending' | 'delivered' | 'working' | 'waiting' | 'approval' | 'done' | 'failed' | 'stopped' | 'unknown';
/** A message the user sent to another agent or team: it runs in that partner's own conversation tab, never in this conversation. */
export interface RelaySentPayload {
  hasEditorContext?: boolean;
  readOnly?: boolean;
  relayId: string;
  timestamp?: number;
  clientMessageId?: string;
  text: string;
  attachments?: { path: string }[];
  requestFiles?: RequestFile[];
  target: { kind: 'agent' | 'team'; id: string } | { kind: 'main'; id?: string | null };
  status: RelayStatus;
  detail?: string;
  /** The recipient's conversation, once the message reached it. */
  sessionId?: string;
  /** Opaque registration of the currently pending permission; never the recipient's native request ID. */
  approvalId?: string;
}
export interface RelayStatusPayload { relayId: string; status: RelayStatus; detail?: string; sessionId?: string; approvalId?: string }
interface RelayApprovalRoute { sourceSessionId: string; sessionId: string; relayId: string; approvalId: string }
export type RelayApprovalAction = { action: 'inspect' } | { action: 'respond'; decision: PermissionDecision; note?: string };
/** How the message ended there: the outcome and that turn's final answer only. */
export interface RelayResultPayload {
  rejectedClientMessageId?: string;
  relayId: string;
  target: RelaySentPayload['target'];
  status: 'done' | 'failed' | 'stopped';
  text?: string;
  truncated?: boolean;
  error?: string;
  sessionId?: string;
}


/** omp's side question (`/btw`) lifecycle; `interrupted`: the process ended while it ran. */
export type BtwStatus = 'running' | 'complete' | 'cancelled' | 'error' | 'interrupted';
export interface BtwTurn { question: string; answer: string; status: BtwStatus; createdAt: number; updatedAt: number; error?: string }
/** A side-question topic: its first turn, then its follow-ups; the latest turn is the last follow-up, else the record itself. */
export interface BtwRecord extends BtwTurn { id: string; leafId: string | null; followUps?: BtwTurn[] }

// ---- Ultra workers: live streams of the submodels a turn delegates to ------------------------------

export type UltraWorkerStatus = 'running' | 'completed' | 'error' | 'cancelled';

export interface UltraWorkerUpdatePayload {
  sessionId: string;
  promptId: string;
  taskId: string;
  /** The `ultraWorkers` row that runs the task. */
  workerIndex: number;
  kind: 'start' | 'status' | 'toolStart' | 'toolUpdate' | 'toolEnd' | 'end';
  workerLabel?: string;
  status?: UltraWorkerStatus;
  assignment?: string;
  progressText?: string;
  toolCallId?: string;
  toolName?: string;
  toolArgs?: string;
  /** Tool output so far (toolUpdate, toolEnd), or the final answer or failure (end). */
  text?: string;
  isError?: boolean;
  tokens?: number;
  timestamp?: number;
}

export interface UltraWorkerDeltaPayload {
  sessionId: string;
  promptId: string;
  taskId: string;
  workerIndex: number;
  messageId: string;
  deltaKind: 'text' | 'thinking';
  delta: string;
  progressText?: string;
  tokens?: number;
}

export interface WorkspaceFile {
  kind?: string; symbol?: string;
  /** One-based line and UTF-16 column of the selected declaration. */
  line?: number; column?: number;
  /** Reference context only; never an additional path to attach. */
  projectPath?: string;
  /** Workspace-relative display path, or the full path for a file outside the workspace. */
  path: string;
  fullPath: string;
}

export interface WorkspaceFilesPayload {
  requestId: string;
  files: WorkspaceFile[];
  truncated: boolean;
  error?: string;
}

export interface AssistantStartPayload {
  messageId: string;
  timestamp?: number;
}

export interface AssistantDeltaPayload {
  messageId: string;
  kind: 'text' | 'thinking';
  delta: string;
}

/** The thinking just streamed for `messageId` was narration (prose addressed to the user, omp 18.12+): `text`, the end of that thinking, moves to the answer text. */
export interface AssistantNarrationPayload {
  messageId: string;
  text: string;
}

export interface AssistantEndPayload {
  messageId: string;
  outputTokens?: number;
  estimated?: boolean;
  generationDurationMs?: number;
  stopReason?: string;
  errorMessage?: string;
}

export interface ToolStartPayload {
  toolCallId: string;
  toolName: string;
  args?: Record<string, unknown>;
  isHostTool: boolean;
}

export interface ToolUpdatePayload {
  toolCallId: string;
  /** Progress text; replaces the previous one. */
  text: string;
}

export interface ToolEndPayload {
  toolCallId: string;
  toolName: string;
  isError: boolean;
  /** Already truncated by the host. */
  resultText?: string;
  durationMs?: number;
}

export interface UiErrorInfo {
  code: string;
  message: string;
  retryable: boolean;
  clientMessageId?: string;
}

export interface TurnBenchmarkPayload {
  /** Whole admitted turn, including tools and waits. */
  durationMs: number;
  /** Reported output tokens across all model calls; absent when coverage is incomplete. */
  outputTokens?: number | null;
  /** Summed model-call time, excluding tool execution; absent when unavailable. */
  generationDurationMs?: number | null;
}

export interface TurnEndPayload {
  promptId: string;
  status: TurnStatus;
  error?: UiErrorInfo;
  benchmark?: TurnBenchmarkPayload | null;
}

export interface NoticePayload {
  level: Level;
  message: string;
  /** 'pre': command output laid out in columns, shown as a monospace block. */
  format?: 'pre';
}

export interface PermissionRequestPayload {
  requestId: string;
  source: PermissionSource;
  /** One of {@link PermissionKind}; kept as string so unknown future kinds still render. */
  kind: string;
  toolName: string;
  title: string;
  message?: string;
  /** Complete assignments for a task-tool approval; the engine message may contain only a preview. */
  tasks?: { agent: string; task: string }[];
  target?: string;
  /** Unified diff preview. */
  diff?: string;
  timeoutMs?: number;
  /**
   * False when the host will not remember an answer (omp's forced safety prompts): the dialog then offers only
   * "allow once" and "deny". Absent means true.
   */
  canRemember?: boolean;
}

/** Host → UI answer to `permission/mode`. */
export interface PermissionModeResult { requestId: string; ok: boolean; mode: ApprovalMode; error?: string }

export interface DismissPayload {
  requestId: string;
  reason?: string;
}

export type SessionNewStatus = 'completed' | 'failed' | 'cancelled';

/** The one answer to a `session/new`. The page clears its transcript only on "completed". */
export interface SessionNewResultPayload {
  /** Echo of the pending page request; absent/null for a legacy host or a Visual Studio command. Unmatched ids are ignored. */
  requestId?: string | null;
  status: SessionNewStatus;
  /** A warm tab: an ordered replay (even an empty one) follows for this exact conversation. */
  replaySessionId?: string;
  /** Why it did not complete (failed / cancelled); shown to the user as is. */
  message?: string;
}

export interface DialogRequestPayload {
  requestId: string;
  method: DialogMethod;
  title?: string;
  message?: string;
  options?: string[];
  placeholder?: string;
  defaultValue?: string;
  /** form: one HTML `<form>`; the page parses it into its own controls and never inserts it as markup. */
  html?: string;
  timeoutMs?: number;
}


export interface CodeReviewFinding { id: string; origin: string; severity: string; code: string; message: string; path: string; line: number; sourceHash: string; evidence: string; acknowledged: boolean }
export interface CodeReviewHistoryEntry { id: string; root: string; createdUtc: string; findings: number; available: boolean }
export interface CodeReviewPriorRun { id: string; root: string; createdUtc: string; findings: CodeReviewFinding[]; notices: string[] }
export interface WorkspaceProblem {
  id: string; source: 'agent' | 'compiler'; severity: 'error' | 'warning'; code: string;
  message: string; path: string; line: number; column?: number; project?: string;
  /** An agent finding's quoted source. */
  evidence?: string;
  /** Who reported an agent finding: "main" (the chat's POMP) or a member's role name. */
  reporter?: string;
}
export interface WorkspaceProblemsState { root: string; items: WorkspaceProblem[]; truncated: boolean; updatedUtc: string }
export interface CodeReviewState { id: string; root: string; status: string; message: string; pageError?: string; autoReview: boolean; findings: CodeReviewFinding[]; notices: string[]; history: CodeReviewHistoryEntry[]; viewedId: string; prior: CodeReviewPriorRun | null }

export interface TerminalState {
  selectedId?: string; paused: boolean; warning?: string;
  jobs: { id: string; origin: { sessionId: string; toolCallId?: string }; root: string; command: string; state: string; background: boolean; output: string; truncated: boolean; error?: string; exitCode?: number | null; createdUtc?: string; startedUtc?: string }[];
}

/** Results of isolated team members (docs/architecture.md §8.11): files change only when one is applied after approval. */
export interface IsolationResult {
  id: string; root: string; agent: string; job: string;
  status: 'pending' | 'blocked' | 'applying' | 'applied' | 'failed';
  message: string; createdAt: string; patchPath: string;
  files: { path: string; kind: 'create' | 'modify' | 'delete'; added: number; removed: number }[];
}
/** `hidden`: results left out because the message would pass the UI hub's size limit (the newest are sent). */
export interface IsolationResultsState { requestId?: string | null; items: IsolationResult[]; hidden?: number }

// ---- Slash commands and workspace sessions -------------------------------------------------

export interface CommandInfo {
  name: string;
  /** Native builtin spellings reserved by RPC (not extra palette entries). */
  aliases?: string[];
  /** Where the engine got it from: builtin, extension, skill, file, custom or mcp_prompt. */
  source?: string;
  description?: string;
  hint?: string;
  subcommands?: { name: string; description?: string }[];
}

/** Compatibility name used by the command picker. Names do not include the leading slash. */
export type SlashCommand = CommandInfo;
/** `hidden`: commands the host left out because the message would pass its size (no count limit). */
export interface CommandsState { commands: SlashCommand[]; hidden?: number }

export interface SessionEntry {
  /** Opaque host handle, not a file path supplied by the page. */
  id: string;
  sessionId?: string;
  title: string;
  name?: string;
  /** Last conversation activity, independent of opening or updating the file. */
  activityUtc?: string;
  modifiedUtc?: string;
  visitedUtc?: string;
  messageCount?: number;
  current?: boolean;
  partner?: ConversationPartner;
}

export interface SessionHistoryMessage { role: 'user' | 'assistant'; text: string; truncated?: boolean; requestFiles?: RequestFile[] }

export interface SessionHistoryState {
  requestId?: string;
  error?: string;
  root: string;
  current?: { sessionId: string; name?: string };
  entries: SessionEntry[];
  /** Conversations the host left out because the message would pass its size (no count limit). */
  hidden?: number;
  messages?: SessionHistoryMessage[];
  preview?: { id: string; messages: SessionHistoryMessage[]; truncated: boolean };
  nextCursor?: string;
  totalMessages?: number;
  /** Session whose message preview this response contains; it need not be the current session. */
  sessionId?: string;
}

export type SessionHistoryCommand = { requestId: string } & (
  | { action: 'refresh' }
  | { action: 'switch'; root: string; id: string }
  | { action: 'messages'; sessionId: string; cursor?: string }
  | { action: 'preview'; id: string }
  | { action: 'delete'; root: string; id: string; sessionId: string }
  | { action: 'rename'; name: string; root?: string; id?: string; sessionId?: string }
  | { action: 'compact'; instructions?: string }
);

function protocolRecord(value: unknown): Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value) ? value as Record<string, unknown> : {};
}

/** IDs are never shortened: a shortened handle could refer to a different session or request. */
function protocolId(value: unknown, limit = 4096): string | undefined {
  return typeof value === 'string' && value.trim().length > 0 && value.length <= limit && !/[\x00-\x1f\x7f]/.test(value) ? value : undefined;
}

function protocolText(value: unknown, limit: number): string | undefined {
  return typeof value === 'string' && value.trim().length > 0 ? value.slice(0, limit) : undefined;
}

function protocolCount(value: unknown): number | undefined {
  return typeof value === 'number' && Number.isSafeInteger(value) && value >= 0 ? value : undefined;
}

/** Bounds and copies command data field by field; malformed or duplicate command names are ignored. */
export function normalizeCommandsState(payload: unknown): CommandsState {
  const raw = protocolRecord(payload);
  const commands: SlashCommand[] = [];
  const seen = new Set<string>();
  const commandName = (value: unknown): string | undefined => {
    const name = protocolId(value, typeof value === 'string' && value.startsWith('skill:') ? 134 : 128);
    return name && !name.startsWith('/') && !/\s/.test(name) ? name : undefined;
  };
  if (Array.isArray(raw.commands)) {
    for (const value of raw.commands) {
      const row = protocolRecord(value);
      const name = commandName(row.name);
      if (!name || seen.has(name)) continue;
      seen.add(name);
      const command: SlashCommand = { name };
      if (typeof row.source === 'string' && /^[a-z_]{1,20}$/.test(row.source)) command.source = row.source;
      if (command.source === 'builtin' && Array.isArray(row.aliases)) {
        const aliases = row.aliases.map(commandName).filter((alias): alias is string => alias !== undefined);
        if (aliases.length) command.aliases = aliases;
      }
      const description = protocolText(row.description, 1000);
      const hint = protocolText(row.hint, 1000);
      if (description !== undefined) command.description = description;
      if (hint !== undefined) command.hint = hint;
      if (Array.isArray(row.subcommands)) {
        command.subcommands = [];
        const subSeen = new Set<string>();
        for (const value of row.subcommands) {
          const sub = protocolRecord(value);
          const subName = commandName(sub.name);
          if (!subName || subSeen.has(subName)) continue;
          subSeen.add(subName);
          const subDescription = protocolText(sub.description, 1000);
          command.subcommands.push({ name: subName, ...(subDescription !== undefined ? { description: subDescription } : {}) });
        }
      }
      commands.push(command);
    }
  }
  const hidden = typeof raw.hidden === 'number' && Number.isSafeInteger(raw.hidden) && raw.hidden > 0 ? raw.hidden : undefined;
  return { commands, ...(hidden ? { hidden } : {}) };
}

function normalizeHistoryMessages(value: unknown): SessionHistoryMessage[] {
  const messages: SessionHistoryMessage[] = [];
  if (!Array.isArray(value)) return messages;
  for (const item of value.slice(0, 40)) {
    const row = protocolRecord(item);
    if ((row.role !== 'user' && row.role !== 'assistant') || typeof row.text !== 'string') continue;
    const message: SessionHistoryMessage = { role: row.role, text: row.text.slice(0, 16_000) };
    if (Array.isArray(row.requestFiles) && row.requestFiles.length && row.requestFiles.every(file => validRequestFile(file))) {
      message.requestFiles = row.requestFiles;
    }
    if (typeof row.truncated === 'boolean') message.truncated = row.truncated;
    if (row.text.length > 16_000) message.truncated = true;
    messages.push(message);
  }
  return messages;
}

/** Accepts the legacy recent-session rows too, deriving a title when the host did not send one. */
export function normalizeSessionHistory(payload: unknown): SessionHistoryState {
  const raw = protocolRecord(payload);
  const state: SessionHistoryState = { root: protocolId(raw.root) ?? '', entries: [] };
  const requestId = protocolId(raw.requestId, 256);
  const error = protocolText(raw.error, 4000);
  const sessionId = protocolId(raw.sessionId);
  const nextCursor = protocolId(raw.nextCursor);
  const totalMessages = protocolCount(raw.totalMessages);
  if (requestId !== undefined) state.requestId = requestId;
  if (error !== undefined) state.error = error;
  if (sessionId !== undefined) state.sessionId = sessionId;
  if (nextCursor !== undefined) state.nextCursor = nextCursor;
  if (totalMessages !== undefined) state.totalMessages = totalMessages;
  const hidden = protocolCount(raw.hidden);
  if (hidden) state.hidden = hidden;
  const current = protocolRecord(raw.current);
  const currentId = protocolId(current.sessionId);
  if (currentId !== undefined) {
    const name = protocolText(current.name, 120);
    state.current = { sessionId: currentId, ...(name !== undefined ? { name } : {}) };
  }
  const seen = new Set<string>();
  if (Array.isArray(raw.entries)) {
    for (const value of raw.entries) {
      const row = protocolRecord(value);
      const id = protocolId(row.id);
      if (!id || seen.has(id)) continue;
      seen.add(id);
      const name = protocolText(row.name, 120);
      const activityUtc = protocolId(row.activityUtc, 64);
      const modifiedUtc = protocolId(row.modifiedUtc, 64);
      const visitedUtc = protocolId(row.visitedUtc, 64);
      const entrySessionId = protocolId(row.sessionId);
      const entry: SessionEntry = {
        id,
        title: name ?? protocolText(row.title, 120) ?? (entrySessionId ? '' : (modifiedUtc ?? visitedUtc)?.slice(0, 10) ?? id.slice(0, 120)),
      };
      const messageCount = protocolCount(row.messageCount);
      if (entrySessionId !== undefined) entry.sessionId = entrySessionId;
      if (name !== undefined) entry.name = name;
      if (activityUtc !== undefined) entry.activityUtc = activityUtc;
      if (modifiedUtc !== undefined) entry.modifiedUtc = modifiedUtc;
      if (visitedUtc !== undefined) entry.visitedUtc = visitedUtc;
      if (messageCount !== undefined) entry.messageCount = messageCount;
      if (typeof row.current === 'boolean') entry.current = row.current;
      const partner = protocolRecord(row.partner);
      if (partner.kind === 'main' || partner.kind === 'agent' || partner.kind === 'team') {
        const partnerId = protocolId(partner.id, 256);
        entry.partner = { kind: partner.kind, ...(partnerId ? { id: partnerId } : {}) };
      }
      state.entries.push(entry);
    }
  }
  if (Array.isArray(raw.messages)) state.messages = normalizeHistoryMessages(raw.messages);
  const preview = protocolRecord(raw.preview);
  const previewId = protocolId(preview.id);
  if (previewId !== undefined && Array.isArray(preview.messages)) {
    state.preview = {
      id: previewId,
      messages: normalizeHistoryMessages(preview.messages),
      truncated: preview.truncated === true || preview.messages.length > 40,
    };
  }
  return state;
}
export interface BackgroundAgentJobProgress {
  toolCount?: number;
  tokens?: number | null;
  cost?: number | null;
  durationMs?: number | null;
  recentTools?: string[];
  resolvedModel?: string;
  thinkingLevel?: string;
}

export interface BackgroundAgentJob {
  id: string;
  agent: string;
  description: string;
  status: string;
  result?: string | null;
  lastUpdate?: number;
  control?: { generation: string; state: 'running' | 'pauseRequested'; cooperative: boolean };
  parentToolCallId?: string;
  promptId?: string;
  team?: string;
  progress?: BackgroundAgentJobProgress;
}

export interface BackgroundAgentState { root: string; sessionId: string; state: string; message: string;
  controlVersion?: number; controlPending?: boolean; controlRequestId?: string; controlMessage?: string;
  /** The engine offers POMP's stop-one-member command (docs/architecture.md §8.12). */
  stopAvailable?: boolean;
  jobs: BackgroundAgentJob[]; }

const ENDED_JOB_STATES: Record<string, true> = { completed: true, failed: true, aborted: true, cancelled: true, error: true, stopped: true };
export function canDeleteBackgroundJob(state: string, job: BackgroundAgentJob): boolean {
  return state === 'archived' || (state === 'live' && Object.hasOwn(ENDED_JOB_STATES, job.status));
}

// ---- Agents & Teams (docs/architecture.md §8) ----------------------------------------------------

export type RoleScope = 'project' | 'user' | 'bundled' | 'extension';
export type RoleTools = 'all' | 'readOnly' | 'custom';
/** A named tool selection any role can use. `hash` is of the tool list, named by a save or delete of the preset. */
export interface ToolPreset { name: string; tools: string[]; hash: string }

export interface Role {
  otherScopes?: Role[];
  name: string;
  title: string;
  job: string;
  description: string;
  instructions: string;
  model?: string;
  thinkingLevel?: string;
  tools: RoleTools;
  /** The preset its tool list comes from. saveRole with it takes that preset's tools. */
  toolsPreset?: string;
  scope: RoleScope;
  file?: string;
  hash?: string;
  editable: boolean;
  error?: string;
  /** Usable by the engine, but a file format POMP cannot safely rewrite. */
  note?: string;
  /** Authoritative when present; older hosts infer precedence from usable roles. */
  shadowed?: boolean;
  /** The picture the user gave the role; absent = its first letter in a circle of its own color. */
  avatar?: RoleAvatar | null;
}

export type AvatarShape = 'circle' | 'rounded' | 'square' | 'hexagon';
/** A role's picture as the agents state carries it; the image itself comes on demand (`avatarImages`), by revision. */
export interface RoleAvatar {
  shape: AvatarShape;
  /** #rrggbb; absent = the role's own color. */
  color?: string;
  /** Set when the picture has an image: changes with every change of the picture. */
  imageRev?: number;
}

export type TeamScope = 'project' | 'user';
export type TeamMode = 'lead' | 'parallel' | 'pipeline';

export interface Team {
  id: string;
  title: string;
  goal: string;
  members: string[];
  /** Subset of members that only reply in team chat when explicitly @-mentioned. */
  mentionOnlyMembers?: string[];
  mode: TeamMode;
  instructions: string;
  membersOnly: boolean;
  /** Members work in isolated copies; their results can be applied after approval. */
  isolation?: boolean;
  scope: TeamScope;
  file: string;
  hash: string;
  missing: string[];
  error?: string;
  /** Hidden by the project team with the same case-insensitive ID. */
  shadowed?: boolean;
}

export interface AgentsStatePayload {
  root: string;
  roles: Role[];
  teams: Team[];
  toolPresets?: ToolPreset[];
  diagnostics: string[];
  /** Roles and teams the host left out of the message (too large to send them all). */
  rolesHidden?: number;
  teamsHidden?: number;
  /** POMP's own role, the chat agent itself (older hosts send none). */
  main?: MainRole;
}

/** The chat agent as a role: its picture, and which APPEND_SYSTEM.md the engine appends to it (`scope`; null = none). */
export interface MainRole {
  avatar?: RoleAvatar | null;
  scope?: 'project' | 'user' | null;
  /** The running engine started with other instructions than the files hold now: they apply after a restart. */
  restartRequired?: boolean;
}

/** One APPEND_SYSTEM.md as `mainRole` reads it: `hash` is what `saveMain` names as `expectedHash`. */
export interface MainInstructionsFile { exists: boolean; text: string; hash?: string }

export interface AgentsCommand {
  requestId: string;
  /** openRole: open a project/user role file (scope + name) in the VS editor, for a role the form cannot edit.
   *  builtinRole: the form fields of the built-in role `name` as the engine defines it (reply `role`).
   *  setAvatar: the picture of role `name` in `scope` (`avatar`; null = back to its letter in a circle).
   *  avatarImages: the images of `roles` (reply `images`, keyed "scope:name").
   *  mainRole: base chat instructions, the project's and the user's (reply `main`).
   *  saveMain: writes `instructions` to the APPEND_SYSTEM.md of `scope` (blank removes it), refused when its hash is not `expectedHash`. */
  action: 'refresh' | 'saveRole' | 'deleteRole' | 'saveTeam' | 'deleteTeam' | 'transcript' | 'previewTeamImport' | 'importTeam' | 'openRole' | 'builtinRole' | 'setAvatar' | 'avatarImages' | 'mainRole' | 'saveMain';
  /** `bundled` is only valid for deleting a built-in role. */
  scope?: 'project' | 'user' | 'bundled';
  /** saveRole with `builtin: true`: an edited built-in role; its new file starts from the engine's definition of it. */
  role?: Partial<Role> & { builtin?: boolean };
  team?: Partial<Team>;
  name?: string;
  expectedHash?: string;
  subagentId?: string;
  /** transcript: refused when the conversation changed since the page asked. */
  sessionId?: string;
  /** Team template text for previewTeamImport / importTeam. */
  text?: string;
  /** The preview's hash: importTeam is refused when the files changed since. */
  previewHash?: string;
  /** setAvatar: no `image` keeps the stored image, `image: null` removes it. */
  avatar?: { shape: AvatarShape; color?: string; image?: string | null } | null;
  roles?: { scope: string; name: string }[];
  /** saveMain: the instructions text. */
  instructions?: string;
}

/** How a team template would land in the chosen scope (docs/architecture.md §8.13). */
export interface TeamImportPreview {
  hash: string;
  team: { id: string; title: string; mode: TeamMode; members: string[]; status: 'new' | 'same' | 'conflict' };
  roles: { name: string; title: string; status: 'new' | 'same' | 'conflict' | 'bundled' | 'existing' }[];
  problems: string[];
}

export interface AgentsReplyPayload {
  requestId: string;
  ok: boolean;
  error?: string;
  /** The file changed since it was read. */
  conflict?: boolean;
  name?: string;
  transcript?: {
    agent: string;
    messages: { role: string; text: string }[];
    truncated: boolean;
  };
  preview?: TeamImportPreview;
  /** builtinRole: the built-in role's form fields. */
  role?: { description: string; instructions: string; model?: string; thinkingLevel?: string; tools: RoleTools };
  /** mainRole: the instructions files (no `project` without a workspace) and the scope the engine takes. */
  main?: { scope?: 'project' | 'user' | null; project?: MainInstructionsFile; user: MainInstructionsFile };
  /** avatarImages: data URLs keyed "scope:name"; a role without an image is left out. */
  images?: Record<string, string>;
}

// ---- Advisors -----------------------------------------------------------------------------

export type AdvisorScope = 'project' | 'user';
export type AdvisorStatus = 'off' | 'no-model' | 'active' | 'paused' | 'unknown';
export interface AdvisorEntry {
  name: string;
  enabled?: boolean;
  scope?: 'main' | 'subagent' | 'all';
  includeReasoning?: boolean;
  model?: string;
  reviewMode?: 'turn' | 'agent-end';
  reviewInterval?: number;
  syncBacklog?: 'off' | '1' | '3' | '5' | 'strict';
  /** Absent = default tools; an empty list = none. */
  tools?: string[];
  instructions?: string;
  maxNotesPerUpdate?: number;
}
export interface AdvisorDocument { instructions?: string; maxNotesPerUpdate?: number; advisors: AdvisorEntry[] }
export interface AdvisorsCommand {
  requestId: string;
  /** select: turns advisor `name` on or off (`on`) in this conversation only; history: the notes (and `name`'s transcript);
   *  openHistory: `name`'s transcript in an editor tab. */
  action: 'load' | 'save' | 'enable' | 'disable' | 'status' | 'history' | 'open' | 'select' | 'openHistory' | 'clearNotes';
  sessionId?: string; ids?: string[];
  scope?: AdvisorScope;
  name?: string;
  on?: boolean;
  document?: AdvisorDocument;
  baseHash?: string;
  /** open: an exact path from the latest discovered files snapshot. */
  path?: string;
}
export interface AdvisorsReplyPayload {
  requestId: string; ok: boolean; error?: string; /** The file changed since it was read. */ conflict?: boolean; scope?: AdvisorScope; path?: string; exists?: boolean; hash?: string;
  document?: AdvisorDocument; warnings?: string[]; applied?: boolean; active?: number;
  /** history: the compact transcript of this conversation's advisors (null while none runs), its newest part when truncated. */
  history?: string | null; truncated?: boolean;
  /** history: every note the advisors gave in this conversation, oldest first. */
  notes?: AdvisorNote[];
}
/** A note an advisor gave the chat agent; `severity` is the engine's "nit", "concern" or "blocker". */
export interface AdvisorNote { advisor: string; severity?: string; note: string; at?: string; historyId?: string }
export interface AdvisorsStatePayload {
  supported: boolean; sessionId?: string; enabled: boolean; status: AdvisorStatus;
  /** contextTokens, contextWindow and cost (US dollars): the figures the engine's advisor status reports. */
  advisors: { name: string; model?: string; status: string; contextTokens?: number | null; contextWindow?: number | null; cost?: number | null }[];
  files: { scope: AdvisorScope; path: string }[];
  roster: ({ name: string; enabled: boolean; model?: string } & (
    { scope: AdvisorScope } | { scope: 'bundled'; definition: AdvisorEntry }
  ))[];
  /** Roster rows the host left out because the message would pass its size (no count limit). */
  rosterHidden?: number;
  updatedUtc: string;
}

// ---- Computer use (docs/architecture.md §8.5, §8.7) -----------------------------------------------

export interface ComputerStatePayload {
  acpScope?: string | null;
  policy: 'off' | 'perConversation';
  browser: boolean;
  confirmReads: boolean;
  desktop: boolean;
  pending: boolean;
  available: boolean;
  message?: string;
  /** Another conversation holds computer use (another tab, or another POMP on this PC): its name; this one cannot switch it on. */
  ownerElsewhere?: string | null;
}

export interface ComputerSetCommand {
  requestId: string;
  desktop: boolean;
  acpScope?: string;
}

export interface ComputerReplyPayload {
  requestId: string;
  ok: boolean;
  error?: string;
}

// ---- Voice input (docs/architecture.md "음성 입력") -------------------------------------------------

export type DictationPhase = 'idle' | 'starting' | 'recording' | 'transcribing';

export interface DictationStatePayload {
  state: DictationPhase;
  /** The running capture, or the one that ended last; null before the first. */
  captureId: string | null;
  /** The capture's whole text so far; its final text once idle. */
  text: string;
  /** Why the capture failed, once idle. */
  error?: string | null;
}

export interface DictationSetCommand {
  /** A fresh ID for every request; on start it is also the captureId in dictation/state. */
  requestId: string;
  on: boolean;
}

export interface DictationReplyPayload {
  requestId: string;
  ok: boolean;
  error?: string | null;
}
export interface ProjectHookState { root: string; sessionId: string; enabled: boolean; running: boolean; attempts: number; skipped: number; message: string; history: { id: string; name: string; event: string; path: string; status: string; createdUtc: string; jobId?: string; error?: string }[] }
export interface InteractiveTerminalState {
  root: string; sessionId: string; enabled: boolean; supported: boolean; connected: boolean; uncertain?: boolean; warning?: string; requestId?: string;
  state: string; terminalId?: string; generation?: string; shell?: string; command?: string; output?: string;
  outputStart?: number; totalCharacters?: number; sequence?: number; truncated?: boolean; exitCode?: number; error?: string;
}
/** Answer to `workspace/goal` (docs/ui-protocol.md "Goal runs"): `started` once the engine took the goal's first message, `refused` with the reason in `error`. */
export interface GoalState { requestId: string; ok: boolean; stage: 'started' | 'cancelled' | 'refused'; error?: string | null }
/** The model asked for a goal run (`request_goal_run`): the page shows the same confirmation card as a typed /goal. */
export interface GoalRequest { requestId: string; root: string; sessionId: string; text: string; tokenBudget?: number }
export interface CaseFeedbackSelection { caseId: string; selected: boolean; comment: string; extra: string }
export interface CaseFeedbackSummary {
  proposalId: string; sessionId: string; target: { kind: string; id: string; title: string };
  revision: number; caseCount: number; status: 'draft' | 'submitted' | 'dispatching' | 'accepted'; createdAt: string;
}
export interface CaseFeedbackProposal extends CaseFeedbackSummary {
  /** `image`: a workspace-relative image path (fetched with feedback/image); `diagram`: Mermaid source. */
  cases: { caseId: string; title: string; bodyMarkdown: string; image?: string; diagram?: string }[];
  draft: CaseFeedbackSelection[]; draftRevision: number;
}
export interface CaseFeedbackState {
  requestId?: string; root: string; sessionId: string; entries: CaseFeedbackSummary[];
  proposal?: CaseFeedbackProposal | null; error?: string; notice?: string;
}
export interface HostToUi extends ConversationHostToUi, ToolsHostToUi, RemoteHostToUi {
  'feedback/state': CaseFeedbackState;
  'feedback/imageResult': { requestId: string; proposalId: string; caseId: string; dataUrl?: string; error?: string };
  'workspace/goalState': GoalState;
  'workspace/goalRequest': GoalRequest;
  'workspace/interactiveState': InteractiveTerminalState;
  'workspace/hooksState': ProjectHookState;
  'workspace/backgroundState': BackgroundAgentState;
  'commands/state': CommandsState;
  'session/historyState': SessionHistoryState;
  'workspace/isolationState': IsolationResultsState;
  'workspace/terminalState': TerminalState;
  'workspace/terminalTrace': { requestId: string; id: string; root?: string; state?: string; truncated?: boolean; error?: string; frames: { atMs: number; text: string }[] };
  'workspace/problemsState': WorkspaceProblemsState;
  'workspace/problemsReply': { requestId: string; ok: boolean; error?: string; sessionId?: string };
  'workspace/codeReviewState': CodeReviewState;
  'host/hello': HostHelloPayload;
  'host/editorFollow': EditorFollowState;
  'bridge/state': BridgeStatePayload;
  'setup/state': SetupStatePayload;
  'theme/changed': ThemePayload;
  'session/info': SessionInfoPayload;
  'permission/modeResult': PermissionModeResult;
  'chat/questionsResult': { requestId: string; root: string; sessionId: string; ok: boolean; enabled: boolean; error?: string };
  'workspace/basketTokens': BasketTokens;
  'workspace/trustState': WorkspaceTrustState;
  'session/newResult': SessionNewResultPayload;
  'session/fastResult': SessionFastResult;
  'session/modeResult': { requestId: string; ok: boolean; error?: string };
  'engine/info': EngineInfo;
  'composer/prefill': ComposerPrefill;
  'ui/pasteFilesResult': { requestId: string; sessionId: string; files: WorkspaceFile[]; error?: string };
  'composer/prediction': { requestId: string; text?: string; error?: string };
  'chat/turnStarted': TurnStartedPayload;
  'chat/teamMessage': { id: string; teamId: string; from: string; to: string; text: string; fromRole?: string; toRole?: string; messageKind?: 'result'; timestamp?: number };
  'chat/messageTarget': MessageTarget;
  'chat/messageActionResult': { requestId: string; ok: boolean; error?: string; rewindText?: string; rewindReadOnly?: boolean; rewindRequestFiles?: RequestFile[]; rewindAttachments?: { path: string }[] };
  'chat/assistantStart': AssistantStartPayload;
  'chat/assistantDelta': AssistantDeltaPayload;
  'chat/assistantNarration': AssistantNarrationPayload;
  'chat/assistantEnd': AssistantEndPayload;
  'chat/toolStart': ToolStartPayload;
  'chat/toolUpdate': ToolUpdatePayload;
  'chat/toolEnd': ToolEndPayload;
  'chat/turnEnd': TurnEndPayload;
  'chat/notice': NoticePayload;
  'chat/advisorNotes': { notes: AdvisorNote[] };
  'chat/replayBegin': { truncated: boolean };
  'chat/replayEnd': Record<string, never>;
  'chat/olderHistory': { sessionId?: string; cursor: number; remaining?: number };
  'chat/olderLoaded': { requestId: string; sessionId?: string; ok: boolean; stale?: boolean; before?: number; nextCursor?: number; remaining?: number; frames?: unknown[] };
  'chat/steered': SteeredPayload;
  'chat/subagentAccepted': SubagentAcceptedPayload;
  'chat/relaySent': RelaySentPayload;
  'chat/relayStatus': RelayStatusPayload;
  'chat/relayApprovalReply': RelayApprovalRoute & { requestId: string; ok: boolean; permission?: PermissionRequestPayload; error?: string };
  'chat/relayResult': RelayResultPayload;
  /** Stop took these steered messages back before the agent read them: their bubbles show "not delivered". */
  'chat/steerWithdrawn': { steerIds: string[] };
  'btw/record': { record: BtwRecord };
  'btw/delta': { recordId: string; delta: string };
  'btw/reply': { requestId: string; ok: boolean; error?: string; record?: BtwRecord };
  'ultra/workerUpdate': UltraWorkerUpdatePayload;
  'ultra/workerDelta': UltraWorkerDeltaPayload;
  'workspace/files': WorkspaceFilesPayload;
  'workspace/agentPlanResult': { requestId: string; ok: boolean; error?: string };
  'workspace/agentPlanPageResult': AgentPlanPage;
  'knowledge/state': KnowledgeState;
  'knowledge/draft': KnowledgeDraft;
  'agentHooks/state': AgentHooksState;
  'workspace/tokenCount': { requestId: string; root?: string; modelId?: string; provider?: string; tokens?: number; estimated?: boolean; method?: 'catalog-native' | 'fallback-native' | 'byte-upperbound' | 'byte-estimate' | 'empty'; encoding?: string | null; error?: string };
  'agents/state': AgentsStatePayload;
  'agents/reply': AgentsReplyPayload;
  'advisors/state': AdvisorsStatePayload;
  'advisors/reply': AdvisorsReplyPayload;
  'computer/state': ComputerStatePayload;
  'computer/reply': ComputerReplyPayload;
  'dictation/state': DictationStatePayload;
  'dictation/reply': DictationReplyPayload;
  'permission/request': PermissionRequestPayload;
  'permission/dismiss': DismissPayload;
  'dialog/request': DialogRequestPayload;
  'dialog/dismiss': DismissPayload;
  error: UiErrorInfo;
}

export type HostMessageType = keyof HostToUi;

/** A message from the host; `type` discriminates the payload. */
export type HostMessage = {
  [K in HostMessageType]: { type: K; id?: string; payload: HostToUi[K] };
}[HostMessageType];

// ---- UI -> Host payloads -------------------------------------------------------------------

type Empty = Record<string, never>;

/** UI -> Host message types with their payloads. */
export interface UiToHost extends ConversationUiToHost, ToolsUiToHost, RemoteUiToHost {
  'composer/predict': { requestId: string; sessionId: string; text: string };
  'feedback/image': { requestId: string; root: string; sessionId: string; proposalId: string; caseId: string };
  'feedback/command': { action: 'refresh' | 'open' | 'draft' | 'submit' | 'delete'; requestId: string; root: string; sessionId?: string; proposalId?: string; revision?: number; draftRevision?: number; selections?: CaseFeedbackSelection[] };
  /** solve: scope the request to the source conversation; the reply identifies the newly created agent tab. */
  'workspace/problems': { requestId: string; action: 'refresh' | 'open' | 'dismiss'; id?: string }
    | { requestId: string; action: 'solve'; root: string; sessionId: string; text: string; agent: string; provider: string; modelId: string; thinkingLevel?: string };
  /** deleteRun: remove one previous run (runId) from the history; never the run being shown as latest. */
  'workspace/codeReview': { action: 'refresh' | 'scan' | 'cancel' | 'auto' | 'open' | 'acknowledge' | 'openRun' | 'deleteRun'; reviewId?: string; findingId?: string; runId?: string; enabled?: boolean; value?: boolean };
  /** start: the user confirmed a bounded goal run; cancel: it was declined. `fromRequest`: the `workspace/goalRequest` the card came from. */
  'workspace/goal': { requestId: string; action: 'start' | 'cancel'; root?: string; sessionId?: string; text?: string; tokenBudget?: number; fromRequest?: string };
  'workspace/interactive': { action: 'status' | 'start' | 'input' | 'resize' | 'stop'; requestId?: string; root?: string; sessionId?: string; terminalId?: string; generation?: string; command?: string; data?: string; cols?: number; rows?: number; timeoutSeconds?: number };
  /** clear: drop finished jobs from the list; cancelAll: cancel every unfinished job. */
  'workspace/terminal': { action: 'refresh' | 'pause' | 'resume' | 'select' | 'cancel' | 'trace' | 'clear' | 'cancelAll'; id?: string; requestId?: string };
  'workspace/hooks': { action: 'refresh' | 'enable' | 'cancel' | 'clear'; root?: string; sessionId?: string; enabled?: boolean; ids?: string[] };
  /** Open a workspace .svg/.html file in the script-free preview document tab (docs/ui-protocol.md, preview). Errors arrive as a chat notice. */
  'preview/open': { path: string };
  'workspace/background': { action: 'refresh' | 'pause' | 'resume' | 'cancel' | 'stop' | 'delete' | 'clear'; requestId?: string; root?: string; sessionId?: string; state?: 'live' | 'archived'; id?: string; ids?: string[]; generation?: string };
  'session/history': SessionHistoryCommand;
  'workspace/isolation': { action: 'refresh' | 'apply' | 'discard' | 'openPatch'; requestId: string; root?: string; id?: string };
  'ui/ready': Empty;
  'ui/editorFollow': { requestId: string; action: 'set'; live?: boolean; bookmarks?: boolean };
  'ui/log': { level: LogLevel; message: string };
  'agents/command': AgentsCommand;
  'advisors/command': AdvisorsCommand;
  'computer/set': ComputerSetCommand;
  'dictation/set': DictationSetCommand;
  'chat/send': {
    clientMessageId: string;
    readOnly?: boolean;
    /** Return to the previous mode after a one-shot /persistent task. */
    restoreMode?: 'normal' | 'ultra';
    sessionId?: string;
    text: string;
    expectedCommand?: string;
    includeEditorContext: boolean;
    editorSnapshot?: string;
    attachments?: { path: string }[];
    requestFiles?: RequestFile[];
    team?: string;
    agent?: string;
    agentInstance?: string;
    /** The conversation answers itself, without a team conversation's team routing; never combined with the targets above. */
    main?: true;
  };
  'chat/stop': { sessionId?: string };
  'chat/relayApproval': RelayApprovalRoute & { root: string; requestId: string } & RelayApprovalAction;
  /** Same shape as `chat/send`: to the running agent now (omp `steer`); with nothing running it is sent like `chat/send`. */
  'chat/steer': UiToHost['chat/send'];
  /** A side question about this conversation; `recordId` follows up that topic. Answered by `btw/reply`, then `btw/record`/`btw/delta`. */
  'btw/ask': { requestId: string; question: string; recordId?: string };
  /** Cancels the running side question (of that topic only, when given). */
  'btw/cancel': { recordId?: string };
  'workspace/agentPlan': { requestId: string; root: string; sessionId: string; base: AgentPlanPhase[]; phases: AgentPlanPhase[] };
  'workspace/agentPlanPage': { requestId: string; root: string; sessionId: string; page: number; size: number; query?: string };
  'workspace/agentPlanEdit': AgentPlanEdit;
  'workspace/agentPlanAction': { requestId: string; root: string; sessionId: string; action: 'continue' | 'run' | 'stop'; task?: string; marked?: boolean };
  'knowledge/command': { requestId: string; root: string } & KnowledgeCommand;
  'agentHooks/command': {
    requestId: string; root: string; sessionId: string;
    action: 'refresh' | 'save' | 'delete' | 'autoForward' | 'runNow' | 'clearRuns' | 'saveWorkflow' | 'deleteWorkflow' | 'runWorkflow';
    id?: string; revision?: number; rule?: Omit<AgentHookRule, 'id' | 'revision'>; enabled?: boolean;
    ids?: string[]; eventIds?: string[];
    workflow?: Pick<SavedWorkflow, 'name' | 'tasks'>;
  };
  /** The basket's token count: the draft, the attachment list as a send writes it and the conversation's knowledge; answered by `workspace/tokenCount`. */
  'workspace/countDraftTokens': { requestId: string; root: string; sessionId: string; modelId: string; provider: string; text: string; attachments?: { path: string }[]; requestFiles?: RequestFile[]; readOnly?: boolean };
  'workspace/findFiles': { requestId: string; query: string; limit?: number };
  /** What the next message adds beyond its text (the editor context when on, the attachment list); answered by `workspace/basketTokens`. */
  'workspace/countBasketTokens': { requestId: string; root: string; sessionId?: string; includeEditorContext: boolean; editorSnapshot?: string; readOnly?: boolean; attachments?: { path: string }[]; requestFiles?: RequestFile[] };
  /** Host-chrome: move the focus from the page to the editor (the VS host handles it; never reaches the session). */
  'ui/toggleFocus': Record<string, never>;
  /** Host-chrome: a Visual Studio key the page does not use (F5, Ctrl+Shift+B); the VS host runs the command bound to it (never reaches the session). */
  'ui/vsKey': { chord: string };
  /** Native IME mode only, never the user's text. Scoped to the message field and its current WebView. */
  'ui/composerIme': { action: 'sample' | 'hangul' | 'latin' | 'resume' | 'halfwidth' };
  /** Host-chrome: a short notice (a control action that failed, a draft warning) shown in the VS status bar, not inside the page. */
  'ui/status': { text: string; level: 'error' | 'warning' | 'info' };
  /** Resolve the files/image for one inline paste, addressed to its original draft and caret slot. */
  'ui/pasteFiles': { requestId: string; sessionId: string };
  /**
   * Files dropped on the page: sent with `postMessageWithAdditionalObjects`, the files as additional objects (only VS reads their paths).
   * `paths`: the files of a `text/uri-list` drag (Solution Explorer in VS 2017). `projectItems`: a Visual Studio drag the page
   * cannot read (Solution Explorer in later versions); the host takes Solution Explorer's selection.
   * The host adds the files to the basket. With `requestId` and `sessionId` (dropped on the message input, which reserved a place for
   * them) it answers with `ui/pasteFilesResult` instead, also when there is no file.
   */
  'ui/dropFiles': { paths?: string[]; projectItems?: true; requestId?: string; sessionId?: string };
  'workspace/pickFiles': { requestId: string };
  'permission/respond': { requestId: string; decision: PermissionDecision; note?: string };
  /** Answered by `permission/modeResult`; `host/hello` publishes the live setting to all pages. */
  'permission/mode': { requestId: string; mode: ApprovalMode };
  'chat/questions': { requestId: string; root: string; sessionId: string; enabled: boolean };
  'dialog/respond': { requestId: string; value?: string; confirmed?: boolean; cancelled?: boolean; data?: DialogFormData };
  'chat/messageAction': { requestId: string; action: MessageAction; sessionId: string; role: MessageTarget['role']; bubbleId: string; promptId?: string; entryId?: string }
    | { requestId: string; action: 'continue'; sessionId: string; promptId: string };
  'chat/loadOlder': { requestId: string; sessionId: string; before: number };
  /** `requestId` comes back in `session/newResult`. */
  'session/new': { requestId: string };
  'session/recover': Record<string, never>;
  /** refresh (re-scan) | trust (the fingerprint shown; omp then starts) | open (a listed file in VS); answered by workspace/trustState. */
  'workspace/trust': { requestId: string; action: 'refresh' | 'trust' | 'open'; root?: string; fingerprint?: string; path?: string };
  /** Turn omp's fast mode on or off; `requestId` comes back in `session/fastResult`. */
  'session/fast': { requestId: string; enabled: boolean };
  'session/mode': { requestId: string; mode: SessionMode['mode']; sessionId?: string; restoreMode?: 'normal' | 'ultra'; ultraWorker?: string; ultraThinking?: string; ultraWorkers?: UltraWorkerEntry[]; maxMinutes?: number; persistentThinking?: PersistentThinking };
  'bridge/restart': Empty;
  'log/open': Empty;
  'settings/open': Empty;
  'setup/command': SetupCommand;
}

export type UiMessageType = keyof UiToHost;

// ---- Typed bridge to WebView2 --------------------------------------------------------------

interface WebViewHost {
  postMessage(message: unknown): void;
  /** WebView2 Runtime 113+: hands DOM objects (a dropped `FileList`) to the host along with the message. */
  postMessageWithAdditionalObjects?(message: unknown, additionalObjects: ArrayLike<unknown>): void;
  addEventListener(type: 'message', listener: (event: { data: unknown }) => void): void;
  removeEventListener(type: 'message', listener: (event: { data: unknown }) => void): void;
}

declare global {
  interface Window {
    chrome?: { webview?: WebViewHost };
  }
}

/** Every known host message type; anything else is ignored (forward compatibility). */
const HOST_TYPES: Record<HostMessageType, true> = {
  'tools/state': true, 'tools/reply': true,
  'skills/state': true, 'skills/reply': true,
  'mcp/state': true, 'mcp/reply': true,
  'catalog/state': true, 'catalog/reply': true,
  'rules/state': true, 'rules/reply': true,
  'hooks/state': true, 'hooks/reply': true,
  'conversation/tabsState': true,
  'conversation/tabReply': true,
  'remote/state': true,
  'chat/queued': true,
  'chat/queueState': true,
  'chat/queueReply': true,
  'agents/historyState': true,
  'agents/historyReply': true,
  'workspace/isolationState': true,
  'workspace/hooksState': true,
  'workspace/backgroundState': true,
  'commands/state': true,
  'session/historyState': true,
  'workspace/terminalState': true,
  'workspace/interactiveState': true,
  'workspace/goalState': true,
  'workspace/goalRequest': true,
  'feedback/state': true,
  'feedback/imageResult': true,
  'workspace/terminalTrace': true,
  'workspace/problemsState': true,
  'workspace/problemsReply': true,
  'workspace/codeReviewState': true,
  'host/hello': true,
  'host/editorFollow': true,
  'bridge/state': true,
  'setup/state': true,
  'theme/changed': true,
  'session/info': true,
  'permission/modeResult': true,
  'chat/questionsResult': true,
  'workspace/basketTokens': true,
  'workspace/trustState': true,
  'session/newResult': true,
  'session/fastResult': true,
  'session/modeResult': true,
  'engine/info': true,
  'composer/prefill': true,
  'ui/pasteFilesResult': true,
  'composer/prediction': true,
  'chat/turnStarted': true,
  'chat/teamMessage': true,
  'chat/messageTarget': true,
  'chat/messageActionResult': true,
  'chat/assistantStart': true,
  'chat/assistantDelta': true,
  'chat/assistantNarration': true,
  'chat/assistantEnd': true,
  'chat/toolStart': true,
  'chat/toolUpdate': true,
  'chat/toolEnd': true,
  'chat/turnEnd': true,
  'chat/notice': true,
  'chat/advisorNotes': true,
  'agents/state': true,
  'agents/reply': true,
  'advisors/state': true,
  'advisors/reply': true,
  'computer/state': true,
  'computer/reply': true,
  'dictation/state': true,
  'dictation/reply': true,
  'chat/replayBegin': true,
  'chat/replayEnd': true,
  'chat/olderHistory': true,
  'chat/olderLoaded': true,
  'chat/steered': true,
  'chat/subagentAccepted': true,
  'chat/relaySent': true,
  'chat/relayStatus': true,
  'chat/relayApprovalReply': true,
  'chat/relayResult': true,
  'chat/steerWithdrawn': true,
  'btw/record': true,
  'btw/delta': true,
  'btw/reply': true,
  'ultra/workerUpdate': true,
  'ultra/workerDelta': true,
  'workspace/files': true,
  'workspace/agentPlanResult': true,
  'workspace/agentPlanPageResult': true,
  'knowledge/state': true,
  'knowledge/draft': true,
  'agentHooks/state': true,
  'workspace/tokenCount': true,
  'permission/request': true,
  'permission/dismiss': true,
  'dialog/request': true,
  'dialog/dismiss': true,
  error: true,
};

/** True when running inside WebView2 (or when the dev mock host has installed itself). */
export function hasHost(): boolean {
  return window.chrome?.webview !== undefined;
}

/** Turns a raw WebView2 message into a {@link HostMessage}, or null when it is malformed or of an unknown type. */
export function normalizeHostMessage(data: unknown): HostMessage | null {
  let value = data;
  if (typeof value === 'string') {
    try {
      value = JSON.parse(value) as unknown;
    } catch {
      return null;
    }
  }
  if (typeof value !== 'object' || value === null) return null;
  const { type, id, payload } = value as { type?: unknown; id?: unknown; payload?: unknown };
  if (typeof type !== 'string' || !Object.hasOwn(HOST_TYPES, type)) return null;
  if (type === 'commands/state') return { type, id: protocolId(id, 256), payload: normalizeCommandsState(payload) };
  if (type === 'session/historyState') return { type, id: protocolId(id, 256), payload: normalizeSessionHistory(payload) };
  return {
    type,
    id: typeof id === 'string' ? id : undefined,
    payload: typeof payload === 'object' && payload !== null ? payload : {},
  } as HostMessage;
}

// WebView2 delivers the same event to every subscriber. Decode large session lists only once per delivery.
const decodedEvents = new WeakMap<object, HostMessage | null>();

/** Subscribes to host messages; returns the unsubscribe function. Unknown message types are dropped. */
export function onMessage(handler: (message: HostMessage) => void): () => void {
  const webview = window.chrome?.webview;
  if (!webview) return () => {};
  const listener = (event: { data: unknown }): void => {
    let message = decodedEvents.get(event);
    if (message === undefined) {
      message = normalizeHostMessage(event.data);
      decodedEvents.set(event, message);
    }
    if (message) handler(message);
  };
  webview.addEventListener('message', listener);
  return () => webview.removeEventListener('message', listener);
}

/**
 * Posts a message to the host. Returns false when nothing was handed over: no host (plain browser without the dev mock) or
 * `postMessage` threw. Callers that change local state on the assumption that the host got the message check it.
 */
export function send<K extends UiMessageType>(type: K, payload?: UiToHost[K]): boolean {
  const webview = window.chrome?.webview;
  if (!webview) return false;
  try {
    webview.postMessage({ type, payload: payload ?? {} });
    return true;
  } catch (error) {
    console.error('[pomp] postMessage failed', type, error);
    return false;
  }
}

/** Page-side diagnostics into the host log (`ui/log`). */
export function logToHost(level: UiToHost['ui/log']['level'], message: string): void {
  send('ui/log', { level, message: message.length > 4000 ? message.slice(0, 4000) : message });
}
