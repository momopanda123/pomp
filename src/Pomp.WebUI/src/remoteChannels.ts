import { useCallback, useEffect, useRef, useState } from 'react';
import { newId } from './format';
import { onMessage, send } from './protocol';

/** Messenger remote control: the `remote/state` / `remote/command` channel of the Remote tab (docs/remote-channels.md "UI 프로토콜"). */

export type RemoteMarkup = 'plain' | 'markdown' | 'html' | 'slack';
export interface RemoteCapabilities { buttons: boolean; edit: boolean; threads: boolean; attachments: boolean; approvals: boolean; maxMessageLength: number; markup: RemoteMarkup }
export type RemoteFieldType = 'text' | 'secret' | 'url' | 'number' | 'bool' | 'select' | 'textarea' | 'secretTextarea';
export interface RemoteField {
  key: string; label: string; labelKo: string; type: RemoteFieldType; required: boolean;
  default: string | null; placeholder: string | null; options: string[] | null; advanced: boolean;
}
/**
 * `builtIn`: a messenger POMP talks to itself; false for an external adapter runtime (stdio, WebSocket, webhook). `nameKo`: the Korean
 * display name (null = `name`). `commandPrefix`: how commands are typed in that messenger (`!` where `/` belongs to the app: Slack, Mattermost).
 */
export interface RemoteType {
  id: string; name: string; nameKo: string | null; builtIn: boolean; order: number; commandPrefix: '/' | '!';
  help: string | null; helpKo: string | null; capabilities: RemoteCapabilities; fields: RemoteField[];
}
export type RemoteTargetKind = 'main' | 'agent' | 'team';
export interface RemoteTargetRef { kind: RemoteTargetKind; id: string | null }
export interface RemoteTargetOption { kind: RemoteTargetKind; id: string; title: string }
export type RemoteConnectorState = 'off' | 'connecting' | 'connected' | 'reconnecting' | 'error' | 'elsewhere' | 'waiting';
export type RemoteAccess = 'ask' | 'readOnly' | 'mode';
export type RemoteSessionPolicy = 'room' | 'thread' | 'shared';
/** `id` is absent on a route the page adds; the host gives it one on `setRoutes`. `access` null = the connector's access. */
export interface RemoteRoute { id?: string; room: string; thread: string | null; label: string | null; target: RemoteTargetRef; access: RemoteAccess | null }
export interface RemoteLease { owner: 'this' | 'other' | 'none'; label: string | null; since: string | null; takeoverPending: boolean }
export interface RemoteLimits { tokensPerMessage: number; tokensPerDay: number; messagesPerHour: number; staleMinutes: number }
export interface RemoteUser { id: string; name: string | null; pairedAt: string | null }
export interface RemoteRoom { id: string; name: string | null; addedAt: string | null }
export interface RemoteUsage { day: string | null; tokens: number; messages: number; lastAt: string | null }
export interface RemotePairing { code: string; expiresAt: string }
export interface RemoteConnector {
  id: string; type: string; name: string; enabled: boolean;
  /** Non-secret settings; a secret's value never reaches the page, only whether one is stored (`secrets`). */
  values: Record<string, string>; secrets: Record<string, boolean>;
  workspace: string | null; state: RemoteConnectorState; detail: string | null; identity: string | null; lease: RemoteLease;
  access: RemoteAccess; sessionPolicy: RemoteSessionPolicy; defaultTarget: RemoteTargetRef; routes: RemoteRoute[];
  allowDirect: boolean; allowRooms: boolean; users: RemoteUser[]; rooms: RemoteRoom[]; limits: RemoteLimits; usage: RemoteUsage | null;
  pairing: RemotePairing | null; capabilities: RemoteCapabilities;
  /** The webhook's local address the adapter posts to (`http://127.0.0.1:<port>/pomp/<id>`); null for other types. */
  inboundUrl: string | null;
}
export interface RemoteActivity { id?: string; at: string; connector: string; level: string; kind: string; user: string | null; room: string | null; text: string }
export interface RemoteState { window: string | null; workspace: string | null; types: RemoteType[]; targets: RemoteTargetOption[]; connectors: RemoteConnector[]; activity: RemoteActivity[] }
/** `remote/state`: the whole state, plus the answer fields when it replies to a `remote/command`. */
export interface RemoteStatePayload extends Partial<RemoteState> { requestId?: string | null; ok?: boolean; error?: string | null; message?: string | null; createdId?: string | null }

/** The policy fields shared by `create` and `update`. */
export interface RemotePolicy { workspace: string | null; access: RemoteAccess; sessionPolicy: RemoteSessionPolicy; defaultTarget: RemoteTargetRef; allowDirect: boolean; allowRooms: boolean; limits: RemoteLimits }
export type RemoteCommandBody =
  | { action: 'refresh' }
  | { action: 'clearActivity'; ids?: string[] }
  | ({ action: 'create'; type: string; name: string; values: Record<string, string>; secrets: Record<string, string> } & RemotePolicy)
  /** Only what changes; a secret set to a string is replaced, `null` clears it, a missing key stays. */
  | ({ action: 'update'; id: string; name?: string; values?: Record<string, string>; secrets?: Record<string, string | null> } & Partial<RemotePolicy>)
  | { action: 'delete' | 'pair' | 'cancelPairing' | 'takeLease' | 'test'; id: string }
  | { action: 'setEnabled'; id: string; enabled: boolean }
  | { action: 'removeUser'; id: string; user: string }
  | { action: 'removeRoom'; id: string; room: string }
  | { action: 'setRoutes'; id: string; routes: RemoteRoute[] };
export type RemoteCommand = RemoteCommandBody & { requestId: string };
export interface RemoteHostToUi { 'remote/state': RemoteStatePayload }
export interface RemoteUiToHost { 'remote/command': RemoteCommand }

export const DEFAULT_LIMITS: RemoteLimits = { tokensPerMessage: 200000, tokensPerDay: 2000000, messagesPerHour: 30, staleMinutes: 10 };
export const LIMIT_KEYS = ['tokensPerMessage', 'tokensPerDay', 'messagesPerHour', 'staleMinutes'] as const;
const NO_CAPABILITIES: RemoteCapabilities = { buttons: false, edit: false, threads: false, attachments: false, approvals: false, maxMessageLength: 0, markup: 'plain' };
const STATES: readonly RemoteConnectorState[] = ['off', 'connecting', 'connected', 'reconnecting', 'error', 'elsewhere', 'waiting'];
const FIELD_TYPES: readonly RemoteFieldType[] = ['text', 'secret', 'url', 'number', 'bool', 'select', 'textarea', 'secretTextarea'];
const ACCESS: readonly RemoteAccess[] = ['ask', 'readOnly', 'mode'];
const POLICIES: readonly RemoteSessionPolicy[] = ['room', 'thread', 'shared'];
const KINDS: readonly RemoteTargetKind[] = ['main', 'agent', 'team'];
const MARKUPS: readonly RemoteMarkup[] = ['plain', 'markdown', 'html', 'slack'];

export const isSecretField = (field: Pick<RemoteField, 'type'>): boolean => field.type === 'secret' || field.type === 'secretTextarea';

// ---- Defensive copy of the host's payload: only documented fields, each of its documented type ----

type Json = Record<string, unknown>;
const obj = (value: unknown): Json => typeof value === 'object' && value !== null && !Array.isArray(value) ? value as Json : {};
const list = (value: unknown): unknown[] => Array.isArray(value) ? value : [];
const str = (value: unknown, fallback = ''): string => typeof value === 'string' ? value : typeof value === 'number' || typeof value === 'boolean' ? String(value) : fallback;
const strOrNull = (value: unknown): string | null => typeof value === 'string' && value !== '' ? value : null;
const num = (value: unknown, fallback = 0): number => typeof value === 'number' && Number.isFinite(value) ? value : fallback;
const bool = (value: unknown, fallback = false): boolean => typeof value === 'boolean' ? value : fallback;
const oneOf = <T extends string>(value: unknown, allowed: readonly T[], fallback: T): T => allowed.includes(value as T) ? value as T : fallback;

function capabilities(value: unknown): RemoteCapabilities {
  const c = obj(value);
  return { buttons: bool(c.buttons), edit: bool(c.edit), threads: bool(c.threads), attachments: bool(c.attachments), approvals: bool(c.approvals),
    maxMessageLength: num(c.maxMessageLength), markup: oneOf(c.markup, MARKUPS, 'plain') };
}
function target(value: unknown): RemoteTargetRef {
  const t = obj(value); const kind = oneOf(t.kind, KINDS, 'main');
  return { kind, id: kind === 'main' ? null : strOrNull(t.id) };
}
function field(value: unknown): RemoteField | null {
  const f = obj(value); const key = str(f.key);
  if (!key) return null;
  return { key, label: str(f.label, key), labelKo: str(f.labelKo), type: oneOf(f.type, FIELD_TYPES, 'text'), required: bool(f.required),
    default: strOrNull(f.default), placeholder: strOrNull(f.placeholder),
    options: Array.isArray(f.options) ? f.options.map(option => str(option)).filter(Boolean) : null, advanced: bool(f.advanced) };
}
function stringMap(value: unknown): Record<string, string> {
  const out: Record<string, string> = {};
  for (const [key, item] of Object.entries(obj(value))) if (item !== null && item !== undefined) out[key] = str(item);
  return out;
}
function flagMap(value: unknown): Record<string, boolean> {
  const out: Record<string, boolean> = {};
  for (const [key, item] of Object.entries(obj(value))) out[key] = item === true;
  return out;
}
function connector(value: unknown): RemoteConnector | null {
  const c = obj(value); const id = str(c.id);
  if (!id) return null;
  const lease = obj(c.lease); const limits = obj(c.limits); const usage = c.usage ? obj(c.usage) : null; const pairing = c.pairing ? obj(c.pairing) : null;
  return {
    id, type: str(c.type), name: str(c.name, id), enabled: bool(c.enabled), values: stringMap(c.values), secrets: flagMap(c.secrets),
    workspace: strOrNull(c.workspace), state: oneOf(c.state, STATES, 'off'), detail: strOrNull(c.detail), identity: strOrNull(c.identity),
    lease: { owner: oneOf(lease.owner, ['this', 'other', 'none'] as const, 'none'), label: strOrNull(lease.label), since: strOrNull(lease.since), takeoverPending: bool(lease.takeoverPending) },
    access: oneOf(c.access, ACCESS, 'ask'), sessionPolicy: oneOf(c.sessionPolicy, POLICIES, 'room'), defaultTarget: target(c.defaultTarget),
    routes: list(c.routes).map(item => {
      const r = obj(item);
      return { id: strOrNull(r.id) ?? undefined, room: str(r.room), thread: strOrNull(r.thread), label: strOrNull(r.label), target: target(r.target),
        access: r.access === null || r.access === undefined ? null : oneOf(r.access, ACCESS, 'ask') };
    }),
    allowDirect: bool(c.allowDirect, true), allowRooms: bool(c.allowRooms, true),
    users: list(c.users).map(item => { const u = obj(item); return { id: str(u.id), name: strOrNull(u.name), pairedAt: strOrNull(u.pairedAt) }; }).filter(u => u.id),
    rooms: list(c.rooms).map(item => { const r = obj(item); return { id: str(r.id), name: strOrNull(r.name), addedAt: strOrNull(r.addedAt) }; }).filter(r => r.id),
    limits: { tokensPerMessage: num(limits.tokensPerMessage, DEFAULT_LIMITS.tokensPerMessage), tokensPerDay: num(limits.tokensPerDay, DEFAULT_LIMITS.tokensPerDay),
      messagesPerHour: num(limits.messagesPerHour, DEFAULT_LIMITS.messagesPerHour), staleMinutes: num(limits.staleMinutes, DEFAULT_LIMITS.staleMinutes) },
    usage: usage && { day: strOrNull(usage.day), tokens: num(usage.tokens), messages: num(usage.messages), lastAt: strOrNull(usage.lastAt) },
    pairing: pairing && str(pairing.code) ? { code: str(pairing.code), expiresAt: str(pairing.expiresAt) } : null,
    capabilities: c.capabilities ? capabilities(c.capabilities) : NO_CAPABILITIES,
    inboundUrl: strOrNull(c.inboundUrl),
  };
}

/** The page's copy of a `remote/state` payload, without the answer fields. Types come in `order`. */
export function normalizeRemoteState(payload: unknown): RemoteState {
  const p = obj(payload);
  const types = list(p.types).map(item => {
    const t = obj(item); const id = str(t.id); const order = num(t.order, 1000);
    return id ? { id, name: str(t.name, id), nameKo: strOrNull(t.nameKo), builtIn: bool(t.builtIn, order < 100), order, commandPrefix: t.commandPrefix === '!' ? '!' as const : '/' as const,
      help: strOrNull(t.help), helpKo: strOrNull(t.helpKo),
      capabilities: capabilities(t.capabilities), fields: list(t.fields).map(field).filter((f): f is RemoteField => f !== null) } : null;
  }).filter((t): t is RemoteType => t !== null).sort((a, b) => a.order - b.order || a.name.localeCompare(b.name));
  return {
    window: strOrNull(p.window), workspace: strOrNull(p.workspace), types,
    targets: list(p.targets).map(item => { const t = obj(item); const kind = oneOf(t.kind, KINDS, 'main'); return { kind, id: str(t.id), title: str(t.title, str(t.id)) }; })
      .filter(t => t.kind !== 'main' && t.id),
    connectors: list(p.connectors).map(connector).filter((c): c is RemoteConnector => c !== null),
    activity: list(p.activity).map(item => {
      const a = obj(item);
      const id = typeof a.id === 'string' && a.id.trim() ? a.id : undefined;
      return { id, at: str(a.at), connector: str(a.connector), level: str(a.level, 'info'), kind: str(a.kind), user: strOrNull(a.user), room: strOrNull(a.room), text: str(a.text) };
    }),
  };
}

// ---- Form helpers ----

/** A target as one select value: `main`, `agent:<id>`, `team:<id>`. */
export const targetKey = (target: RemoteTargetRef): string => target.kind === 'main' || !target.id ? 'main' : `${target.kind}:${target.id}`;
export function parseTargetKey(key: string): RemoteTargetRef {
  const at = key.indexOf(':');
  if (at < 0) return { kind: 'main', id: null };
  const kind = key.slice(0, at);
  return kind === 'agent' || kind === 'team' ? { kind, id: key.slice(at + 1) } : { kind: 'main', id: null };
}
export const sameTarget = (a: RemoteTargetRef, b: RemoteTargetRef): boolean => targetKey(a) === targetKey(b);
export const sameLimits = (a: RemoteLimits, b: RemoteLimits): boolean => LIMIT_KEYS.every(key => a[key] === b[key]);

/** What the settings form edits. `secrets`: only the secrets the user typed or cleared (undefined key = unchanged). */
export interface ConnectorDraft extends RemotePolicy { name: string; values: Record<string, string>; secrets: Record<string, string | null> }

export function draftOf(connector: RemoteConnector): ConnectorDraft {
  return { name: connector.name, values: { ...connector.values }, secrets: {}, workspace: connector.workspace, access: connector.access,
    sessionPolicy: connector.sessionPolicy, defaultTarget: connector.defaultTarget, allowDirect: connector.allowDirect, allowRooms: connector.allowRooms,
    limits: { ...connector.limits } };
}
export function newDraft(type: RemoteType, name: string): ConnectorDraft {
  const values: Record<string, string> = {};
  for (const f of type.fields) if (!isSecretField(f)) values[f.key] = f.default ?? '';
  return { name, values, secrets: {}, workspace: null, access: 'ask', sessionPolicy: 'room', defaultTarget: { kind: 'main', id: null },
    allowDirect: true, allowRooms: true, limits: { ...DEFAULT_LIMITS } };
}

/** The `create` command: every secret the user typed goes in `secrets` (never in `values`); empty ones are left out. */
export function createCommand(type: RemoteType, draft: ConnectorDraft): Extract<RemoteCommandBody, { action: 'create' }> {
  const secrets: Record<string, string> = {}; const values: Record<string, string> = {};
  for (const f of type.fields) {
    if (isSecretField(f)) { const typed = draft.secrets[f.key]; if (typeof typed === 'string' && typed !== '') secrets[f.key] = typed; }
    else values[f.key] = draft.values[f.key] ?? '';
  }
  return { action: 'create', type: type.id, name: draft.name.trim(), values, secrets, workspace: draft.workspace, access: draft.access,
    sessionPolicy: draft.sessionPolicy, defaultTarget: draft.defaultTarget, allowDirect: draft.allowDirect, allowRooms: draft.allowRooms, limits: draft.limits };
}

/** The `update` command with only what changed, or null when nothing did. Secrets: a typed string replaces, `null` clears. */
export function updateCommand(connector: RemoteConnector, type: RemoteType | undefined, draft: ConnectorDraft): Extract<RemoteCommandBody, { action: 'update' }> | null {
  const command: Extract<RemoteCommandBody, { action: 'update' }> = { action: 'update', id: connector.id };
  if (draft.name.trim() !== connector.name) command.name = draft.name.trim();
  const keys = type ? type.fields.filter(f => !isSecretField(f)).map(f => f.key) : Object.keys(draft.values);
  if (keys.some(key => (draft.values[key] ?? '') !== (connector.values[key] ?? ''))) {
    const values: Record<string, string> = {};
    for (const key of keys) values[key] = draft.values[key] ?? '';
    command.values = values;
  }
  const secrets: Record<string, string | null> = {};
  for (const [key, value] of Object.entries(draft.secrets)) {
    if (value === null) { if (connector.secrets[key]) secrets[key] = null; }
    else if (value !== '') secrets[key] = value;
  }
  if (Object.keys(secrets).length) command.secrets = secrets;
  if (draft.workspace !== connector.workspace) command.workspace = draft.workspace;
  if (draft.access !== connector.access) command.access = draft.access;
  if (draft.sessionPolicy !== connector.sessionPolicy) command.sessionPolicy = draft.sessionPolicy;
  if (!sameTarget(draft.defaultTarget, connector.defaultTarget)) command.defaultTarget = draft.defaultTarget;
  if (draft.allowDirect !== connector.allowDirect) command.allowDirect = draft.allowDirect;
  if (draft.allowRooms !== connector.allowRooms) command.allowRooms = draft.allowRooms;
  if (!sameLimits(draft.limits, connector.limits)) command.limits = draft.limits;
  return Object.keys(command).length > 2 ? command : null;
}

/** Required fields still empty (a stored secret counts as filled unless the draft clears it). */
export function missingRequired(type: RemoteType, draft: ConnectorDraft, stored: Record<string, boolean> = {}): RemoteField[] {
  return type.fields.filter(f => {
    if (!f.required) return false;
    if (isSecretField(f)) { const typed = draft.secrets[f.key]; return typed === null || ((typed === undefined || typed === '') && !stored[f.key]); }
    return !(draft.values[f.key] ?? '').trim() && !f.default;
  });
}

/** A type's name in the page's language. */
export const typeName = (type: Pick<RemoteType, 'name' | 'nameKo'>, ko: boolean): string => (ko && type.nameKo) || type.name;

/** The next name for a new connection named after its type: "Telegram", "Telegram 2", … */
export function suggestName(base: string, connectors: readonly RemoteConnector[]): string {
  const names = new Set(connectors.map(c => c.name));
  if (!names.has(base)) return base;
  let n = 2; while (names.has(`${base} ${n}`)) n++;
  return `${base} ${n}`;
}

/** Time left as m:ss. */
export function remainingText(ms: number): string {
  const seconds = Math.max(0, Math.ceil(ms / 1000));
  return `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}`;
}

/** A short glyph per messenger type for the chat tab badge; unknown (in-house) types get a generic one. */
export function messengerGlyph(type: string): string {
  switch (type) {
    case 'telegram': return 'TG';
    case 'discord': return 'DC';
    case 'slack': return 'SL';
    case 'mattermost': return 'MM';
    case 'matrix': return 'MX';
    default: return '⇄';
  }
}

// ---- Commands and their answers ----

/** A command whose answer never comes (host busy or gone) must not leave a control disabled for ever. */
export const REMOTE_REPLY_TIMEOUT_MS = 30_000;

/** The answer to the last command of one slot (a control): `pending` until the `remote/state` with its `requestId` arrives. */
export interface RemoteReply { requestId: string; pending: boolean; error?: string; message?: string; createdId?: string }
export interface RemoteChannels {
  /** Latest `remote/state`; null until the first one arrives. */
  state: RemoteState | null;
  /** Posts a command for `slot` (the control it belongs to) and returns its request id, or null when nothing could be posted. */
  run: (slot: string, command: RemoteCommandBody) => string | null;
  reply: (slot: string) => RemoteReply | undefined;
  clear: (slot: string) => void;
}

/**
 * Mounted in `App` so the state the host pushes on `ui/ready` and on every change is kept while the Remote tab is closed.
 * `noReply`/`failed` are the localized errors for a command without an answer and one that failed without a reason.
 */
export function useRemoteChannels(noReply: string, failed: string): RemoteChannels {
  const [state, setState] = useState<RemoteState | null>(null);
  const [replies, setReplies] = useState<Record<string, RemoteReply>>({});
  const slots = useRef(new Map<string, { slot: string; timer: number }>());
  const texts = useRef({ noReply, failed }); texts.current = { noReply, failed };

  const settle = useCallback((requestId: string, answer: Omit<RemoteReply, 'requestId' | 'pending'>) => {
    const entry = slots.current.get(requestId);
    if (!entry) return;
    slots.current.delete(requestId); window.clearTimeout(entry.timer);
    setReplies(previous => previous[entry.slot]?.requestId === requestId ? { ...previous, [entry.slot]: { requestId, pending: false, ...answer } } : previous);
  }, []);

  useEffect(() => onMessage(message => {
    if (message.type !== 'remote/state') return;
    const payload = message.payload;
    setState(normalizeRemoteState(payload));
    const requestId = typeof payload.requestId === 'string' ? payload.requestId : '';
    if (!requestId) return;
    const error = typeof payload.error === 'string' && payload.error ? payload.error : payload.ok === false ? texts.current.failed : undefined;
    settle(requestId, {
      ...(error ? { error } : {}),
      ...(typeof payload.message === 'string' && payload.message ? { message: payload.message } : {}),
      ...(typeof payload.createdId === 'string' && payload.createdId ? { createdId: payload.createdId } : {}),
    });
  }), [settle]);

  useEffect(() => () => { for (const entry of slots.current.values()) window.clearTimeout(entry.timer); slots.current.clear(); }, []);

  const run = useCallback((slot: string, command: RemoteCommandBody): string | null => {
    const requestId = newId();
    for (const [id, entry] of slots.current) if (entry.slot === slot) { window.clearTimeout(entry.timer); slots.current.delete(id); }
    // A host can deliver remote/state synchronously inside send.
    const timer = window.setTimeout(() => settle(requestId, { error: texts.current.noReply }), REMOTE_REPLY_TIMEOUT_MS);
    slots.current.set(requestId, { slot, timer });
    setReplies(previous => ({ ...previous, [slot]: { requestId, pending: true } }));
    // JSON would drop an explicit undefined scope, turning it into the Messenger tab's full clear.
    const invalidScope = command.action === 'clearActivity' && 'ids' in command && !Array.isArray(command.ids);
    if (invalidScope || !send('remote/command', { ...command, requestId } as RemoteCommand)) {
      settle(requestId, { error: texts.current.failed });
      return null;
    }
    return requestId;
  }, [settle]);
  const reply = useCallback((slot: string) => replies[slot], [replies]);
  const clear = useCallback((slot: string) => setReplies(previous => {
    if (!previous[slot] || previous[slot].pending) return previous;
    const next = { ...previous }; delete next[slot]; return next;
  }), []);
  return { state, run, reply, clear };
}
