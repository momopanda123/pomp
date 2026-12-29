/**
 * Engine setup (accounts / login / API keys / model / usage): pure helpers shared by the reducer, the account panel and the
 * composer pickers. Nothing here ever holds a secret: an API key or a sign-in code lives only in the input that produced it and
 * in the one `setup/command` that carries it.
 */
import type { MessageKey, Translate } from './i18n';
import {
  LOCAL_SERVER_APIS,
  LOCAL_SERVER_STATUSES,
  MODEL_ROLES,
  SETUP_REQUIRED,
  type LocalServerApi,
  type BridgeStatePayload,
  type ModelRoleKey,
  type ModelShareStateName,
  type PersistentThinking,
  type SessionMode,
  type SetupEditorModel,
  type SetupLocalServer,
  type SetupLogin,
  type SetupLoginStateName,
  type SetupModel,
  type SetupModelRole,
  type SetupModelRoles,
  type SetupProvider,
  type SetupProviderAccount,
  type SetupModelShare,
  type SetupStatePayload,
  type UsageLimit,
  type UsageReport,
  type UsageStatus,
} from './protocol';

/** What the page keeps of the host's usage report: `fetchedAt` is normalised to milliseconds since the epoch. */
export interface SetupUsage {
  fetchedAt?: number;
  revision?: number;
  reports: UsageReport[];
  unreportedProviders?: string[];
  reauthProviders?: string[];
  error?: string;
}

/** What the page keeps of a `setup/state`: the payload without the answer-to-a-command fields (those go to {@link SetupReply}). */
export type SetupState = Omit<SetupStatePayload, 'requestId' | 'error' | 'usage'> & { usage?: SetupUsage };

export const needsAccountRestart = (setup: SetupState | null): boolean =>
  setup?.restartRecommended === true || setup?.localServers.some(server => server.status === 'restartRequired') === true;

export const ACP_PROVIDER = 'antigravity-acp';
export const isAcpOrchestratorPreset = (id: string): boolean => /^(?:gemini-pro-orchestrator|orchestrator)(?:-|$)/i.test(id);
/** Only standalone CLI conversations lack a POMP parent. A model switch does not change session ownership. */
export const isAcpSession = (session?: { sessionId?: string } | null): boolean => session?.sessionId?.startsWith('acp:') === true;
export const isAcpRole = (model?: string): boolean => model?.trim().toLowerCase().startsWith(ACP_PROVIDER + '/') === true;

/** A shared server can prefix a reserved model with its own provider. Only a direct CLI route is selectable. */
export const reservedModel = /(?:^|\/)\s*(?:antigravity-(?:acp|cli)|google-(?:antigravity|gemini-cli))\s*(?:\/|$)/iu;

export const fixedLevels: Exclude<PersistentThinking, 'auto'>[] = ['off', 'minimal', 'low', 'medium', 'high', 'xhigh', 'max'];

/**
 * The host puts its own ACP row in every list: alone it means that omp's sign-in entries were not read (yet, or because that failed),
 * or that omp answered with none. An empty list is a loaded one.
 */
export const nativeProvidersMissing = (providers: readonly SetupProvider[] | undefined): boolean =>
  !providers || (providers.length === 1 && providers[0]!.id === ACP_PROVIDER);

/** Direct agent sessions cannot serve as model endpoints for omp. */
export function ompModels(models?: SetupModel[]): SetupModel[] | undefined {
  return models?.some(model => model.provider === ACP_PROVIDER) ? models.filter(model => model.provider !== ACP_PROVIDER) : models;
}

/** The provider id of a model server saved in POMP. */
const LOCAL_SERVER_ID = /^local-[a-z0-9-]{1,40}$/;

/**
 * The models a role can be given: those of connected providers. The engine only lists providers it can use, so one without a sign-in
 * entry (set up in omp's own files or environment, or omp's list could not be read) counts as connected. A list read before an account,
 * key or server was removed may still name it: those are left out. A sign-in that is unavailable does not disable the provider's saved key.
 */
export function connectedModels({ models = [], providers = [], keys, localServers, apiKeyProviders, restartRecommended }: SetupState): SetupModel[] {
  const listed = new Map(providers.map((provider) => [provider.id, provider]));
  const keyed = new Set(keys.map((key) => key.provider));
  const servers = new Set(localServers.map((server) => server.id));
  // The engine still runs with the credentials of its start: a key provider without a saved key may be one whose key was just removed.
  const unsure = new Set(restartRecommended ? apiKeyProviders.map((provider) => provider.id) : []);
  return models.filter(({ provider: id }) => {
    if (LOCAL_SERVER_ID.test(id)) return servers.has(id);
    const provider = listed.get(id);
    if (keyed.has(id)) return provider?.kind !== 'apiKey' || provider.available;
    return provider ? provider.available && provider.authenticated : !unsure.has(id);
  });
}

/** The answer to one of this page's `setup/command`s: `error` is why it failed (absent = it worked). */
export interface SetupReply {
  requestId: string;
  error?: string;
}

/** Replies kept for matching: only the commands the user just issued matter, so the list stays tiny. */
export const MAX_SETUP_REPLIES = 16;

/** The host's key rule (docs/ui-protocol.md `saveKey`): 8..1024 printable characters without spaces. */
export const MIN_API_KEY_CHARS = 8;
export const MAX_API_KEY_CHARS = 1024;

/** The host's limit for the answer to a sign-in prompt (`answerPrompt`). */
export const MAX_PROMPT_ANSWER_CHARS = 4096;

/** Usage older than this is asked for again when the account panel opens (docs/ui-protocol.md `listUsage`). */
export const USAGE_MAX_AGE_MS = 60_000;

/** Defensive caps for lists from the host (a runaway list must not freeze the page). */
const MAX_PROVIDERS = 500;
const MAX_REPORTS = 100;
const MAX_LIMITS = 50;
const MAX_LEVELS = 32;

const LOGIN_STATES: readonly SetupLoginStateName[] = ['idle', 'running', 'succeeded', 'failed'];
const USAGE_STATUSES: readonly UsageStatus[] = ['ok', 'warning', 'exhausted', 'unknown'];

const isRecord = (value: unknown): value is Record<string, unknown> => typeof value === 'object' && value !== null;
const text = (value: unknown): string | undefined => (typeof value === 'string' ? value : undefined);
const finite = (value: unknown): number | undefined => (typeof value === 'number' && Number.isFinite(value) ? value : undefined);

/** Rows of a host list that have all the fields the panel renders; anything else is skipped instead of crashing the page. */
function rows<T>(value: unknown, pick: (row: Record<string, unknown>) => T | null, max = Number.POSITIVE_INFINITY): T[] {
  if (!Array.isArray(value)) return [];
  const out: T[] = [];
  for (const row of value) {
    if (out.length >= max) break;
    const picked = isRecord(row) ? pick(row) : null;
    if (picked) out.push(picked);
  }
  return out;
}

function normalizeThinkingLevels(source: unknown[]): string[] {
  const levels: string[] = [];
  for (const level of source) {
    if (typeof level === 'string' && level && level.length <= 64 && !levels.includes(level)) levels.push(level);
    if (levels.length === MAX_LEVELS) break;
  }
  return levels;
}

/** `fetchedAt` as milliseconds since the epoch: ISO text, or a number (seconds are told apart from milliseconds by magnitude). */
export function parseFetchedAt(value: unknown): number | undefined {
  if (typeof value === 'number' && Number.isFinite(value) && value > 0) return value < 1e11 ? value * 1000 : value;
  if (typeof value === 'string' && value) {
    const parsed = Date.parse(value);
    return Number.isNaN(parsed) ? undefined : parsed;
  }
  return undefined;
}

function normalizeLogin(value: unknown): SetupLogin {
  const raw = isRecord(value) ? value : {};
  const login: SetupLogin = { state: LOGIN_STATES.find((state) => state === raw.state) ?? 'idle' };
  const provider = text(raw.provider);
  if (provider !== undefined) login.provider = provider;
  for (const key of ['message', 'url', 'instructions', 'progress'] as const) {
    const field = text(raw[key]);
    if (field && !(provider === ACP_PROVIDER && key === 'url')) login[key] = field;
  }
  const prompt = provider !== ACP_PROVIDER && isRecord(raw.prompt) ? raw.prompt : undefined;
  if (prompt && typeof prompt.id === 'string' && prompt.id) {
    const placeholder = text(prompt.placeholder);
    login.prompt = { id: prompt.id, message: text(prompt.message) ?? '' };
    if (placeholder) login.prompt.placeholder = placeholder;
  }
  return login;
}

function normalizeLimit(row: Record<string, unknown>): UsageLimit {
  const limit: UsageLimit = {
    label: text(row.label) ?? '',
    status: USAGE_STATUSES.find((status) => status === row.status) ?? 'unknown',
  };
  const window = text(row.window);
  if (window) limit.window = window;
  const resetsAt = text(row.resetsAt);
  if (resetsAt) limit.resetsAt = resetsAt;
  const resetLabel = text(row.resetLabel);
  if (resetLabel && resetLabel.length <= 40) limit.resetLabel = resetLabel;
  const usedFraction = finite(row.usedFraction);
  if (usedFraction !== undefined) limit.usedFraction = usedFraction;
  const used = finite(row.used);
  if (used !== undefined) limit.used = used;
  const max = finite(row.limit);
  if (max !== undefined) limit.limit = max;
  const remaining = finite(row.remaining);
  if (remaining !== undefined && (remaining >= 0 || row.unit === 'usd' || row.unit === 'credits')) limit.remaining = remaining;
  if (row.unlimited === true) limit.unlimited = true;
  if (row.retryAfter === true) limit.retryAfter = true;
  const unit = text(row.unit);
  if (unit) limit.unit = unit;
  if (typeof row.shared === 'boolean') limit.shared = row.shared;
  const tier = text(row.tier);
  if (tier && /^[a-z][a-z0-9_-]{0,31}$/.test(tier)) limit.tier = tier;
  const modelId = text(row.modelId);
  if (modelId) limit.modelId = modelId;
  return limit;
}

function normalizeUsage(value: unknown): SetupUsage | undefined {
  if (!isRecord(value)) return undefined;
  const usage: SetupUsage = {
    reports: rows(
      value.reports,
      (row): UsageReport | null => {
        if (typeof row.provider !== 'string' || !row.provider) return null;
        const report: UsageReport = { provider: row.provider, limits: rows(row.limits, normalizeLimit, MAX_LIMITS) };
        if (typeof row.fetchedAt === 'string' && Number.isFinite(Date.parse(row.fetchedAt))) report.fetchedAt = row.fetchedAt;
        const account = text(row.account);
        if (account) report.account = account;
        const org = text(row.org);
        if (org) report.org = org;
        const accountId = text(row.accountId);
        if (accountId) report.accountId = accountId;
        if (typeof row.credentialId === 'number' && Number.isSafeInteger(row.credentialId) && row.credentialId >= 1) {
          report.credentialId = row.credentialId;
        }
        if (Array.isArray(row.credentialIds)) {
          const ids = row.credentialIds.filter((item): item is number => typeof item === 'number' && Number.isSafeInteger(item) && item >= 1);
          if (ids.length) report.credentialIds = [...new Set(ids)].slice(0, 16);
        }
        const plan = text(row.plan);
        if (plan && /^[A-Za-z0-9][A-Za-z0-9 _.-]{0,39}$/.test(plan)) report.plan = plan;
        return report;
      },
      MAX_REPORTS,
    ),
  };
  if (typeof value.revision === 'number' && Number.isSafeInteger(value.revision) && value.revision > 0) usage.revision = value.revision;
  if (Array.isArray(value.unreportedProviders)) {
    const ids = new Set<string>();
    for (const id of value.unreportedProviders) {
      if (typeof id === 'string' && isProviderId(id)) ids.add(id);
      if (ids.size === MAX_PROVIDERS) break;
    }
    if (ids.size) usage.unreportedProviders = [...ids];
    if (Array.isArray(value.reauthProviders)) {
      const rejected = new Set<string>();
      for (const id of value.reauthProviders) {
        if (typeof id === 'string' && ids.has(id)) rejected.add(id);
        if (rejected.size === ids.size) break;
      }
      if (rejected.size) usage.reauthProviders = [...rejected];
    }
  }
  const fetchedAt = parseFetchedAt(value.fetchedAt);
  if (fetchedAt !== undefined) usage.fetchedAt = fetchedAt;
  const error = text(value.error);
  if (error) usage.error = error;
  return usage;
}

function normalizeModelIdentity(value: unknown): { provider: string; id: string } | undefined {
  if (!isRecord(value) || Array.isArray(value)) return undefined;
  const valid = (field: unknown, max: number): field is string => typeof field === 'string' && field.trim().length > 0 && field.length <= max && !/[\u0000-\u001f\u007f]/u.test(field);
  return valid(value.provider, 128) && valid(value.id, 512) ? { provider: value.provider, id: value.id } : undefined;
}

/** Model identities are never truncated: a shortened id could select a different model. Display text is bounded. */
function normalizeEditorModel(value: unknown): SetupEditorModel {
  const raw = isRecord(value) && !Array.isArray(value) ? value : {};
  const editor: SetupEditorModel = { choice: raw.choice === 'chat' || raw.choice === 'model' ? raw.choice : 'auto' };
  const model = normalizeModelIdentity(raw.model);
  if (editor.choice === 'model' && model) editor.model = model;
  const effective = normalizeModelIdentity(raw.effective);
  if (effective) {
    const name = isRecord(raw.effective) ? text(raw.effective.name)?.slice(0, 512) : undefined;
    editor.effective = name ? { ...effective, name } : effective;
  }
  if (raw.resolving === true) editor.resolving = true;
  const error = text(raw.error)?.slice(0, 4000);
  if (error) editor.error = error;
  return editor;
}

function normalizeModelRole(value: unknown): SetupModelRole {
  const raw = isRecord(value) && !Array.isArray(value) ? value : {};
  const role: SetupModelRole = { choice: raw.choice === 'model' ? 'model' : 'auto' };
  const model = normalizeModelIdentity(raw.model);
  if (role.choice === 'model' && model) role.model = model;
  else if (role.choice === 'model') role.choice = 'auto';
  const effective = normalizeModelIdentity(raw.effective);
  if (effective) {
    const name = isRecord(raw.effective) ? text(raw.effective.name)?.slice(0, 512) : undefined;
    role.effective = name ? { ...effective, name } : effective;
  }
  if (raw.resolving === true) role.resolving = true;
  const error = text(raw.error)?.slice(0, 4000);
  if (error) role.error = error;
  return role;
}

function normalizeModelRoles(value: unknown): SetupModelRoles {
  const raw = isRecord(value) && !Array.isArray(value) ? value : {};
  const out: Partial<Record<ModelRoleKey, SetupModelRole>> = {};
  for (const role of MODEL_ROLES) {
    out[role] = normalizeModelRole(raw[role]);
  }
  return out;
}

const SHARE_STATES: readonly ModelShareStateName[] = ['off', 'starting', 'on', 'failed'];
const MAX_SHARE_ADDRESSES = 64;
const MAX_SHARE_CLIENTS = 200;

/** The sharing state as the panel renders it; undefined (the host does not offer sharing) for anything that is not an object. */
function normalizeModelShare(value: unknown): SetupModelShare | undefined {
  if (!isRecord(value) || Array.isArray(value)) return undefined;
  const short = (field: unknown, max: number): string | undefined => {
    const found = text(field);
    return found && found.length <= max && !/[\u0000-\u001f\u007f]/u.test(found) ? found : undefined;
  };
  const port = finite(value.port);
  const models = finite(value.models);
  const rawCode = isRecord(value.code) ? value.code : undefined;
  const code = rawCode ? short(rawCode.code, 64) : undefined;
  const seen = new Set<string>();
  return {
    state: SHARE_STATES.find((state) => state === value.state) ?? 'off',
    error: text(value.error)?.slice(0, 4000) || null,
    address: short(value.address, 255) ?? null,
    port: port !== undefined && Number.isInteger(port) && port >= 1 && port <= 65535 ? port : DEFAULT_SHARE_PORT,
    addresses: rows(value.addresses, (row) => {
      const address = short(row.address, 255);
      if (!address || seen.has(address)) return null;
      seen.add(address);
      return { address, name: short(row.name, 256) ?? '' };
    }, MAX_SHARE_ADDRESSES),
    models: models !== undefined && Number.isInteger(models) && models >= 0 ? models : null,
    code: rawCode && code ? { code, expiresUtc: text(rawCode.expiresUtc) ?? '' } : null,
    clients: rows(value.clients, (row) => {
      const name = short(row.name, 128);
      return name ? { name, createdUtc: text(row.createdUtc) ?? '' } : null;
    }, MAX_SHARE_CLIENTS),
  };
}

/** The port the host shares models on when none is configured, and the one `connectSharedModels` assumes when omitted. */
export const DEFAULT_SHARE_PORT = 47611;

/** A connection code as the host takes it: uppercase, without '-' and white space (the grouped text is tolerated as typed). */
export const normalizeShareCode = (code: string): string => code.replace(/[\s-]+/gu, '').toUpperCase();

/** Whether a normalized connection code has the shape of one (24 RFC 4648 base32 characters). */
export const shareCodeValid = (normalized: string): boolean => /^[A-Z2-7]{24}$/.test(normalized);

/** The sharing PC's address as typed (`host` or `host:port`, host = IPv4 or DNS name), or null when the host would refuse it. */
export function parseShareAddress(input: string): { host: string; port: number } | null {
  const value = input.trim();
  const match = /^([A-Za-z0-9.-]{1,253})(?::(\d{1,5}))?$/.exec(value);
  if (!match) return null;
  const host = match[1];
  const port = match[2] === undefined ? DEFAULT_SHARE_PORT : Number(match[2]);
  if (port < 1 || port > 65535) return null;
  if (/^[\d.]+$/.test(host)) {
    const parts = host.split('.');
    return parts.length === 4 && parts.every((part) => /^\d{1,3}$/.test(part) && Number(part) <= 255) ? { host, port } : null;
  }
  const labels = host.split('.');
  return labels.every((label) => /^[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?$/.test(label)) ? { host, port } : null;
}

/**
 * A defensive copy of a `setup/state` payload. Only the documented fields are copied (so a field the host should not have sent
 * is dropped, never kept), missing lists become empty, an unknown login state reads as idle. Absent optional fields stay absent:
 * `providers`, `models`, `thinkingLevels` and `usage` mean "not loaded", an empty list means "loaded, nothing in it".
 */
export function normalizeSetup(payload: SetupStatePayload): SetupState {
  const source: Record<string, unknown> = isRecord(payload) ? payload : {};

  const next: SetupState = {
    login: normalizeLogin(source.login),
    editorModel: normalizeEditorModel(source.editorModel),
    modelRoles: normalizeModelRoles(source.modelRoles),
    apiKeyProviders: rows(source.apiKeyProviders, (row) =>
      typeof row.id === 'string' && row.id && !reservedModel.test(row.id) ? { id: row.id, label: text(row.label) || row.id, envVar: text(row.envVar) ?? '' } : null,
    ),
    keys: (() => {
      const seen = new Set<string>();
      const parsed = rows(source.keys, (row) => {
        if (typeof row.provider !== 'string' || !row.provider) return null;
        const id = text(row.id) || 'default';
        const dedupeKey = `${row.provider}\0${id}`;
        if (seen.has(dedupeKey)) return null;
        seen.add(dedupeKey);
        const label = text(row.label)?.trim().slice(0, 40);
        return {
          id,
          provider: row.provider,
          envVar: text(row.envVar) ?? '',
          savedUtc: text(row.savedUtc) ?? '',
          ...(label ? { label } : {}),
          active: row.active !== false,
        };
      });
      // Guarantee at most one active key per provider (promoting the first when none is marked active).
      const hasActive = new Set<string>();
      for (const entry of parsed) {
        if (entry.active) {
          if (hasActive.has(entry.provider)) entry.active = false;
          else hasActive.add(entry.provider);
        }
      }
      for (const entry of parsed) {
        if (!hasActive.has(entry.provider)) {
          entry.active = true;
          hasActive.add(entry.provider);
        }
      }
      return parsed;
    })(),
    localServers: rows(source.localServers, (row) => {
      if (typeof row.id !== 'string' || !LOCAL_SERVER_ID.test(row.id) || typeof row.name !== 'string' || typeof row.address !== 'string') return null;
      const status = LOCAL_SERVER_STATUSES.find((item) => item === row.status);
      const statusDetail = status === 'offline' ? text(row.statusDetail)?.trim().slice(0, 200) : undefined;
      return {
        id: row.id,
        name: row.name,
        address: row.address,
        api: LOCAL_SERVER_APIS.find((api) => api === row.api) ?? LOCAL_SERVER_APIS[0],
        hasKey: row.hasKey === true,
        savedUtc: text(row.savedUtc) ?? '',
        ...(row.shared === true ? { shared: true } : {}),
        ...(status ? { status } : {}),
        ...(statusDetail ? { statusDetail } : {}),
      };
    }),
  };
  localServerNames.clear();
  for (const server of next.localServers) localServerNames.set(server.id, server.name);

  if (Array.isArray(source.providers)) {
    const seen = new Set<string>();
    next.providers = rows(
      source.providers,
      (row): SetupProvider | null => {
        if (typeof row.id !== 'string' || !row.id || row.id.length > 128 || seen.has(row.id) || (row.id !== ACP_PROVIDER && reservedModel.test(row.id))) return null;
        seen.add(row.id);
        const provider: SetupProvider = { id: row.id, name: text(row.name) || row.id, kind: row.kind === 'apiKey' ? 'apiKey' : 'signIn', authenticated: row.authenticated === true, available: row.available !== false };
        if (Array.isArray(row.accounts)) {
          const seenCreds = new Set<number>();
          provider.accounts = rows(
            row.accounts,
            (item): SetupProviderAccount | null => {
              const credentialId = item.credentialId;
              if (typeof credentialId !== 'number' || !Number.isSafeInteger(credentialId) || credentialId < 1 || seenCreds.has(credentialId)) return null;
              seenCreds.add(credentialId);
              const detail = text(item.detail)?.slice(0, 200);
              return {
                credentialId,
                label: text(item.label)?.slice(0, 200) || `#${credentialId}`,
                ...(detail ? { detail } : {}),
                type: item.type === 'api_key' ? 'api_key' : 'oauth',
                active: item.active === true,
              };
            },
            64,
          );
        }
        return provider;
      },
    );
  }
  const providersError = text(source.providersError);
  if (providersError) next.providersError = providersError;

  if (Array.isArray(source.models)) {
    // The host bounds the catalog by message size and reports truncation via modelsError.
    next.models = rows(
      source.models,
      (row): SetupModel | null => {
        if (typeof row.provider !== 'string' || typeof row.id !== 'string' || !row.id) return null;
        if (row.provider === ACP_PROVIDER && isAcpOrchestratorPreset(row.id)) return null;
        if (row.provider !== ACP_PROVIDER && (reservedModel.test(row.provider) || reservedModel.test(row.id))) return null;
        const model: SetupModel = { provider: row.provider, id: row.id };
        const name = text(row.name);
        if (name) model.name = name;
        if (Array.isArray(row.thinkingLevels)) model.thinkingLevels = normalizeThinkingLevels(row.thinkingLevels);
        return model;
      },
    );
  }
  const modelsError = text(source.modelsError);
  if (modelsError) next.modelsError = modelsError;
  const current = isRecord(source.currentModel) ? source.currentModel : undefined;
  if (current && typeof current.provider === 'string' && typeof current.id === 'string' && current.id) {
    next.currentModel = { provider: current.provider, id: current.id };
  }

  if (Array.isArray(source.thinkingLevels)) next.thinkingLevels = normalizeThinkingLevels(source.thinkingLevels);
  const currentThinking = text(source.currentThinking);
  if (currentThinking) next.currentThinking = currentThinking;

  const usage = normalizeUsage(source.usage);
  if (usage) next.usage = usage;
  if (source.usageLoading === true) next.usageLoading = true;
  if (source.localServerSyncPending === true) next.localServerSyncPending = true;
  if (source.restartRecommended === true) next.restartRecommended = true;
  const modelShare = normalizeModelShare(source.modelShare);
  if (modelShare) next.modelShare = modelShare;
  return next;
}

/** Appends the answer of a command (newest last); the oldest answers fall off. */
export function recordReply(replies: SetupReply[], requestId: string, error: string | undefined): SetupReply[] {
  const next: SetupReply = error ? { requestId, error } : { requestId };
  return [...replies.filter((reply) => reply.requestId !== requestId), next].slice(-MAX_SETUP_REPLIES);
}

/** omp failed to start because it has no model provider: the page shows the setup panel instead of the failure banner. */
export const isSetupRequired = (bridge: Pick<BridgeStatePayload, 'state' | 'reason'>): boolean =>
  bridge.state === 'failed' && bridge.reason === SETUP_REQUIRED;

export type ApiKeyProblem = 'short' | 'long' | 'chars';

/** Why `key` (already trimmed) cannot be sent, or null when the host would accept its shape (no whitespace or control characters). */
export function apiKeyProblem(key: string): ApiKeyProblem | null {
  if (/[\s\u0000-\u001f\u007f]/u.test(key)) return 'chars';
  if (key.length > MAX_API_KEY_CHARS) return 'long';
  if (key.length < MIN_API_KEY_CHARS) return 'short';
  return null;
}

/** A saved-on date for the key list; the raw text when it is not a date, empty when there is nothing to show. */
export function formatSavedDate(savedUtc: string, locale: string): string {
  if (!savedUtc) return '';
  const date = new Date(savedUtc);
  if (Number.isNaN(date.getTime())) return savedUtc;
  return date.toLocaleDateString(locale, { year: 'numeric', month: '2-digit', day: '2-digit' });
}

/** Stable string for a model, used as a list key (provider and id can both contain any character). */
export const modelKey = (model: { provider: string; id: string }): string => JSON.stringify([model.provider, model.id]);

/** Inverse of {@link modelKey}; null for anything that is not a key made by it. */
export function parseModelKey(value: string): { provider: string; id: string } | null {
  try {
    const parsed: unknown = JSON.parse(value);
    if (Array.isArray(parsed) && parsed.length === 2 && typeof parsed[0] === 'string' && typeof parsed[1] === 'string') {
      return { provider: parsed[0], id: parsed[1] };
    }
  } catch {
    // not a model key
  }
  return null;
}

// ---- Providers -----------------------------------------------------------------------------------------------------------

/** Shown first and as big buttons on the first run, when the host lists them (docs: popular providers first). */
export const POPULAR_PROVIDERS: readonly string[] = ['openai-codex', 'anthropic', 'muse-code', ACP_PROVIDER];

/** The host's rule for the `provider` of `login` (docs/ui-protocol.md): anything else is refused there, so it is not offered here. */
export const isProviderId = (id: string): boolean => /^[a-z0-9][a-z0-9.-]{0,63}$/.test(id);

/** The popular providers that the host lists, in {@link POPULAR_PROVIDERS} order. */
export function popularProviders(providers: readonly SetupProvider[]): SetupProvider[] {
  const out: SetupProvider[] = [];
  for (const id of POPULAR_PROVIDERS) {
    const found = providers.find((provider) => provider.id === id);
    if (found) out.push(found);
  }
  return out;
}

const collator = new Intl.Collator(undefined, { sensitivity: 'base', numeric: true });

/** Providers sorted by display name, narrowed by a search over name and id (every word must match, case-insensitive). */
export function filterProviders(providers: readonly SetupProvider[], query: string): SetupProvider[] {
  const words = query.toLowerCase().split(/\s+/).filter(Boolean);
  const matched = words.length === 0 ? [...providers] : providers.filter((provider) => {
    const haystack = `${provider.name} ${provider.id}`.toLowerCase();
    return words.every((word) => haystack.includes(word));
  });
  return matched.sort((a, b) => collator.compare(a.name, b.name) || collator.compare(a.id, b.id));
}

/** The display name of a provider: the host's name when the list is loaded and knows it, else the id. */
export function localizedProviderName(name: string, t: Translate): string {
  return name.replace(/Subscription/gi, t('setup.provider.subscription')).replace(/Sign in/gi, t('setup.provider.signIn'));
}

/** A listed provider's display name (providerLabel: company or service, no plan, no model list); the id when the list does not have it. */
/** The engine's own provider name (the chat tab's model picker keeps it as it was). */
export function hostProviderName(providers: readonly SetupProvider[] | undefined, id: string): string {
  return providers?.find((provider) => provider.id === id)?.name || localServerNames.get(id) || id;
}

/** The names of the saved local model servers by provider id, from the latest setup state: model lists show a server by its name. */
const localServerNames = new Map<string, string>();

/** A local server address as the host takes it: absolute http(s), no user information, no spaces. */
export function localAddressProblem(address: string): boolean {
  if (!address || address.length > 2048 || /[\s\u0000-\u001f\u007f]/u.test(address)) return true;
  try {
    const url = new URL(address);
    return (url.protocol !== 'http:' && url.protocol !== 'https:') || !!url.username || !!url.password || !url.hostname;
  } catch { return true; }
}

/** The API formats ({@link LOCAL_SERVER_APIS}) under the names their vendors give them; these are not translated. */
export const LOCAL_SERVER_API_LABELS: Readonly<Record<LocalServerApi, string>> = {
  'openai-completions': 'OpenAI Chat Completions',
  'openai-responses': 'OpenAI Responses',
  'anthropic-messages': 'Anthropic Messages',
};

export function providerName(providers: readonly SetupProvider[] | undefined, id: string): string {
  const found = providers?.find((provider) => provider.id === id);
  return found ? providerLabel(id, found.name) : localServerNames.get(id) ?? id;
}

/** How an account is connected: an engine sign-in (a subscription) or an API key (saved here or in the environment). */
export type AccountKind = 'subscription' | 'apiKey';

/** Short service names, with a method name only where needed to distinguish sign-in options. */
const PROVIDER_LABELS: Readonly<Record<string, string>> = {
  'openai-codex': 'OpenAI', 'openai-codex-device': 'OpenAI (Codex Device)', openai: 'OpenAI', 'azure-openai': 'Azure OpenAI',
  anthropic: 'Anthropic', 'anthropic-long-lived': 'Anthropic (Long Lived)',
  'muse-code': 'Muse Code', 'github-copilot': 'GitHub Copilot',
  // omp names this one "Sign in with Google (AI Ultra)", which the clean-up below would cut to "with Google"; here the plan
  // is what tells the sign-in from the Gemini API key entry.
  google: 'Google Gemini', 'google-ai-ultra': 'Google AI Ultra',
  xai: 'xAI', zai: 'Z.AI', 'zai-coding-plan': 'Z.AI', 'kimi-code': 'Kimi Code', 'qwen-portal': 'Qwen',
};

const PLAN = '(?:plus|pro|max|team|business|enterprise)';

/** A host name without what is not the provider: parenthesised details, plan names, "Subscription", "Sign in". */
export function cleanProviderName(name: string): string {
  const cleaned = name
    .replace(/\s*[([][^)\]]*[)\]]/g, ' ')
    .replace(new RegExp(`\\b${PLAN}(?:\\s*/\\s*${PLAN})+\\b`, 'gi'), ' ')
    .replace(/\b(?:subscription|sign[ -]?in)\b/gi, ' ')
    .replace(new RegExp(`\\s+${PLAN}\\s*$`, 'i'), '')
    .replace(/[\s·:|/–—-]+$/u, '')
    .replace(/\s{2,}/g, ' ')
    .trim();
  return cleaned || name.trim();
}

/** The one name the account tab shows for a provider (connected accounts, add-account tiles, API keys). */
export function providerLabel(id: string, hostName?: string): string {
  return PROVIDER_LABELS[id] ?? localServerNames.get(id) ?? cleanProviderName(hostName && hostName.trim() ? hostName : id);
}

/** {@link providerLabel} by provider id; entries that would read the same get omp's own name, or the id when that is no help either. */
export function distinctProviderLabels(providers: readonly SetupProvider[]): Map<string, string> {
  const count = (names: string[]) => names.reduce((counts, name) => counts.set(name, (counts.get(name) ?? 0) + 1), new Map<string, number>());
  const short = count(providers.map((provider) => providerLabel(provider.id, provider.name)));
  const full = count(providers.map((provider) => provider.name));
  return new Map(providers.map(({ id, name }) => {
    const label = providerLabel(id, name);
    return [id, short.get(label) === 1 ? label : full.get(name) === 1 ? name : `${label} (${id})`];
  }));
}

/** The sign-in URL as a normalised http(s) URL, or undefined for anything else (it must never become a link or be opened). */
export function safeHttpUrl(value: string | undefined): string | undefined {
  if (!value || value.length > 8192) return undefined;
  try {
    const url = new URL(value);
    return url.protocol === 'https:' || url.protocol === 'http:' ? url.href : undefined;
  } catch {
    return undefined;
  }
}

/** A failure that says the provider needs a terminal (a secret typed in a console): the console sign-in is offered. */
export const loginNeedsTerminal = (message: string | undefined): boolean =>
  message !== undefined && /terminal|console|tty|interactive|stdin|secret|password|터미널|콘솔|비밀/i.test(message);

// ---- Models --------------------------------------------------------------------------------------------------------------

export type UnavailableLocalServerKind = 'offline' | 'restartRequired' | 'empty';

export interface UnavailableLocalServer {
  server: SetupLocalServer;
  kind: UnavailableLocalServerKind;
}

export interface ModelGroup {
  provider: string;
  label: string;
  models: SetupModel[];
  /** Set when a saved local server is offline, waiting for engine restart, or online with 0 models. */
  unavailable?: UnavailableLocalServer;
}

/** Concise `host[:port]` extracted from a saved local server URL for display beside its status. */
export function localServerEndpoint(address: string): string {
  try {
    const url = new URL(address);
    return url.host || address;
  } catch {
    return address;
  }
}

export function unavailableLocalServerCopy(
  entry: UnavailableLocalServer,
  t: Translate,
): { badge: string; tone: 'error' | 'warn' | 'neutral'; label: string; hint: string; title: string } {
  const { server, kind } = entry;
  const hint = localServerEndpoint(server.address);
  if (kind === 'offline') {
    const badge = t('picker.serverOffline');
    const detail = server.statusDetail?.trim();
    const label = detail || t('picker.serverUnreachable');
    const title = `${server.name} · ${badge}${detail ? ` (${detail})` : ''}\n${server.address}`;
    return { badge, tone: 'error', label, hint, title };
  }
  if (kind === 'restartRequired') {
    const badge = t('picker.serverRestartRequired');
    const label = t('picker.serverRestartDetail');
    const title = `${server.name} · ${badge}\n${server.address}`;
    return { badge, tone: 'warn', label, hint, title };
  }
  const badge = t('picker.serverNoModels');
  const label = t('picker.serverNoModelsDetail');
  const title = `${server.name} · ${badge}\n${server.address}`;
  return { badge, tone: 'neutral', label, hint, title };
}

function unavailableKindOf(server: SetupLocalServer, models: readonly SetupModel[]): UnavailableLocalServerKind | undefined {
  if (server.status === 'offline') return 'offline';
  if (server.status === 'restartRequired') return 'restartRequired';
  if (server.status === 'online' && !models.some((model) => model.provider === server.id)) return 'empty';
  return undefined;
}

/** True when at least one saved local server needs a status group in model pickers. */
export function hasUnavailableLocalServers(models: readonly SetupModel[] | undefined, localServers: readonly SetupLocalServer[] | undefined): boolean {
  if (!models || !localServers?.length) return false;
  return localServers.some((server) => unavailableKindOf(server, models) !== undefined);
}

/**
 * Models grouped by provider, plus saved local servers that are offline, awaiting restart, or serving 0 models,
 * so disconnected servers stay visible with their live status instead of vanishing from model pickers.
 */
export function groupModelsWithServers(
  models: readonly SetupModel[],
  localServers: readonly SetupLocalServer[] | undefined,
  query: string,
  label: (provider: string) => string,
  t: Translate,
): ModelGroup[] {
  const hiddenProviders = new Set<string>();
  for (const server of localServers ?? []) {
    if (server.status === 'offline' || server.status === 'restartRequired') hiddenProviders.add(server.id);
  }
  const activeModels = hiddenProviders.size ? models.filter((model) => !hiddenProviders.has(model.provider)) : models;
  const groups = groupModels(filterModels(activeModels, query, label), label);
  if (!localServers?.length) return groups;

  const words = query.toLowerCase().split(/[\s-]+/).filter(Boolean);
  for (const server of localServers) {
    const kind = unavailableKindOf(server, models);
    if (!kind) continue;
    const resolved = label(server.id);
    const groupLabel = resolved === server.id && server.name ? server.name : resolved;
    const copy = unavailableLocalServerCopy({ server, kind }, t);
    if (words.length > 0) {
      const haystack = `${groupLabel} ${server.name} ${server.id} ${server.address} ${copy.hint} ${copy.badge} ${copy.label}`.toLowerCase();
      if (!words.every((word) => haystack.includes(word))) continue;
    }
    groups.push({ provider: server.id, label: groupLabel, models: [], unavailable: { server, kind } });
  }
  return groups.sort(
    (a, b) => Number(!!a.unavailable) - Number(!!b.unavailable)
      || modelCollator.compare(a.label, b.label)
      || modelCollator.compare(a.provider, b.provider),
  );
}

/** Models grouped by provider, in the order the host lists them. `label` turns a provider id into what is shown. */
export function groupModels(models: readonly SetupModel[], label: (provider: string) => string = (provider) => provider): ModelGroup[] {
  const byProvider = new Map<string, ModelGroup>();
  for (const model of models) {
    const group = byProvider.get(model.provider);
    if (group) group.models.push(model);
    else byProvider.set(model.provider, { provider: model.provider, label: label(model.provider), models: [model] });
  }
  // Providers by name, and the models of each by name (numbers by value: "GPT-5.6" before "GPT-6").
  for (const group of byProvider.values()) group.models.sort((a, b) => modelCollator.compare(a.name || a.id, b.name || b.id) || modelCollator.compare(a.id, b.id));
  return [...byProvider.values()].sort((a, b) => modelCollator.compare(a.label, b.label) || modelCollator.compare(a.provider, b.provider));
}
const modelCollator = new Intl.Collator(undefined, { numeric: true, sensitivity: 'base' });

/** Match words in any order across name, id and provider. Hyphens separate words; decimal versions stay intact. */
export function filterModels(models: readonly SetupModel[], query: string, label: (provider: string) => string = (provider) => provider): SetupModel[] {
  const words = query.toLowerCase().split(/[\s-]+/).filter(Boolean);
  if (words.length === 0) return [...models];
  return models.filter((model) => {
    const haystack = `${model.name ?? ''} ${model.id} ${model.provider} ${label(model.provider)}`.toLowerCase();
    return words.every((word) => haystack.includes(word));
  });
}

// ---- Thinking levels -------------------------------------------------------------------------------------------------------

const THINKING_KEYS: Readonly<Record<string, MessageKey>> = {
  off: 'thinking.off',
  minimal: 'thinking.minimal',
  low: 'thinking.low',
  medium: 'thinking.medium',
  high: 'thinking.high',
  xhigh: 'thinking.xhigh',
  max: 'thinking.max',
  auto: 'thinking.auto',
};

export const hasPersistent = (mode?: SessionMode['mode']): boolean => mode === 'persistent' || mode === 'persistent-ultra';
export const hasUltra = (mode?: SessionMode['mode']): boolean => mode === 'ultra' || mode === 'persistent-ultra';

/** A thinking level in the user's language; a level this page does not know is shown as the host wrote it. */
export function thinkingLabel(t: Translate, level: string): string {
  const key = Object.hasOwn(THINKING_KEYS, level) ? THINKING_KEYS[level] : undefined;
  return key ? t(key) : level;
}
