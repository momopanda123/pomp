import type { ConversationRule, KnowledgeAnchor, KnowledgeAnchorStatus, KnowledgeAutoRetention, KnowledgeItem, KnowledgeLocation, KnowledgeMode, KnowledgeProposal, KnowledgeState } from './protocol';

export const KNOWLEDGE_BYTES = 4 * 1024 * 1024;

/** The rotation of default colors for a new knowledge (eight distinct hues); the user can pick any color. */
export const KNOWLEDGE_COLORS = ['#4f8ff7', '#34b27b', '#f0a43a', '#e5584f', '#a06be0', '#2cb5c0', '#e0699f', '#8fbf3a'] as const;
/** The colors the form offers as swatches: the rotation, then eight darker ones. */
export const KNOWLEDGE_SWATCHES = [...KNOWLEDGE_COLORS, '#1f5fc4', '#1d8257', '#b9741a', '#b3332b', '#7444b3', '#1b8792', '#b04476', '#64748b'] as const;
const NEUTRAL_COLOR = '#808080';
const COLOR = /^#[0-9a-f]{6}$/i;

export const isKnowledgeColor = (value: unknown): value is string => typeof value === 'string' && COLOR.test(value);

/** The update model's identity must fit in full and resolve to one literal provider/model, never a role. */
export function isKnowledgeModel(provider: string, id: string): boolean {
  return !!provider && !!id && provider.length + 1 + id.length <= 200
    && !/^[\s@]|[\s/]/u.test(provider) && !/^@|\s/u.test(id);
}

/** The first color of the rotation no knowledge uses yet; once all are used, the rotation starts over. */
export function defaultKnowledgeColor(items: readonly Pick<KnowledgeItem, 'color'>[]): string {
  const used = new Set(items.map(item => item.color.toLowerCase()));
  return KNOWLEDGE_COLORS.find(color => !used.has(color)) ?? KNOWLEDGE_COLORS[items.length % KNOWLEDGE_COLORS.length]!;
}

/** Two workspace paths are the same folder: case, slash direction and a trailing slash do not tell them apart (Windows paths). */
export function sameRoot(a: string | undefined | null, b: string | undefined | null): boolean {
  const key = (path: string) => path.replaceAll('/', '\\').replace(/\\+$/, '').toLowerCase();
  return typeof a === 'string' && typeof b === 'string' && key(a) === key(b);
}

export const anchorLabel = (anchor: KnowledgeLocation): string => `${anchor.path} ${anchor.startLine}–${anchor.endLine}`;

/** The final filename segment of a Windows or POSIX path. */
export const fileBaseName = (path?: string): string => path ? path.split(/[\\/]/).filter(Boolean).pop() ?? path : '';

/** The name of a new rule, which is also its `.mdc` file name (RuleCatalog.NewName). */
export const RULE_NAME = /^[a-z0-9가-힣-]{2,40}$/;

/** Suggests a valid rule name from a knowledge title, or empty when the title has nothing to make one of. */
export function slugifyRuleName(name: string): string {
  const slug = name.normalize().toLowerCase().replace(/[^a-z0-9가-힣]+/g, '-').replace(/^-+|-+$/g, '').slice(0, 40).replace(/-+$/g, '');
  return slug.length >= 2 && !/^(?:con|prn|aux|nul|com[1-9]|lpt[1-9])$/i.test(slug) ? slug : '';
}

/** Strips YAML frontmatter (`--- ... ---`) from a Markdown/MDC file when converting raw content to a knowledge body. */
export function stripFrontmatter(content: string): string {
  const normalized = content.replace(/\r\n?/g, '\n');
  const match = /^---\n[\s\S]*?\n---(?:\n|$)/.exec(normalized);
  return (match ? normalized.slice(match[0].length) : normalized).trim();
}

/** The knowledge a person can choose for a conversation, a role or a team: a knowledge made only of proposals has nothing to use yet. */
export const usableKnowledge = (items: readonly KnowledgeItem[]): KnowledgeItem[] => items.filter(item => !item.candidate);

/** One Tools/Knowledge badge key per unseen proposal, deferred/failed update, job needing attention, or background error. */
export function knowledgeBadgeKeys(input: {
  ready: boolean;
  items: readonly KnowledgeItem[];
  migration?: KnowledgeState['migration'];
  summaryJob?: KnowledgeState['summaryJob'];
  notice?: string;
}): string[] {
  if (!input.ready) return [];
  const keys: string[] = [];
  for (const item of input.items) {
    for (const proposal of item.proposals) keys.push(`candidate:${item.id}:${proposal.id}`);
  }
  const { migration, summaryJob, notice } = input;
  if (migration?.planId && migration.deferred) keys.push(`migration:${migration.planId}`);
  if (migration?.error) keys.push(`migration-error:${migration.planId ?? 'scope'}:${migration.error}`);
  if (summaryJob && summaryJob.status !== 'running') {
    const processed = summaryJob.completed + summaryJob.failed + summaryJob.skipped;
    if (summaryJob.failed > 0 || processed < summaryJob.total || !!summaryJob.error) {
      keys.push(`summaryJob:${summaryJob.jobId}:${summaryJob.status}:${summaryJob.failed}:${summaryJob.error ?? ''}`);
    }
  }
  if (notice && notice !== migration?.error) keys.push(`notice:${notice}`);
  return keys;
}

/** A snapshot of the host's knowledge state in the shape the page uses. */
/** `hidden`: knowledge the host left out of its message (too large to send it all). */
export interface KnowledgeSnapshot extends Pick<KnowledgeState, 'autoContext' | 'migration' | 'summaryPlanId' | 'summaryJob'> {
  items: KnowledgeItem[]; selected: string[]; rules: ConversationRule[]; hidden?: number;
}

const ANCHOR_STATUS = new Set<KnowledgeAnchorStatus>(['current', 'moved', 'changed', 'missing']);
const text = (value: unknown, max: number): string | undefined => typeof value === 'string' ? value.slice(0, max) : undefined;
const words = (value: unknown): string[] => Array.isArray(value) ? [...new Set(value.filter((word): word is string => typeof word === 'string' && word.length > 0 && word.length <= 120))] : [];
const lineNumber = (value: unknown): number | undefined => typeof value === 'number' && Number.isInteger(value) && value >= 1 ? value : undefined;

function normalizeAnchor(raw: unknown): KnowledgeAnchor | undefined {
  if (!raw || typeof raw !== 'object') return;
  const anchor = raw as Record<string, unknown>;
  const path = text(anchor.path, 1024); const startLine = lineNumber(anchor.startLine); const endLine = lineNumber(anchor.endLine);
  if (!path || !startLine || !endLine || endLine < startLine) return;
  const status = anchor.status as KnowledgeAnchorStatus;
  return { path, startLine, endLine, status: ANCHOR_STATUS.has(status) ? status : 'changed' };
}

function normalizeItem(raw: unknown): KnowledgeItem | null {
  if (!raw || typeof raw !== 'object') return null;
  const item = raw as Record<string, unknown>;
  const id = text(item.id, 80); const name = text(item.name, 120);
  if (!id || name === undefined || typeof item.rowHash !== 'string' || !item.rowHash || item.rowHash.length > 64) return null;
  if (typeof item.body !== 'string' || !Array.isArray(item.anchors) || !Array.isArray(item.proposals)) return null;
  const anchors: KnowledgeItem['anchors'] = [];
  for (const entry of item.anchors) {
    const anchor = normalizeAnchor(entry);
    const id = text(entry?.id, 80);
    if (anchor && id) anchors.push({ ...anchor, id });
  }
  const proposals: KnowledgeProposal[] = [];
  for (const entry of item.proposals) {
    const id = text(entry?.id, 80);
    if (!id || typeof entry.text !== 'string' || entry.text.length > 8000) continue;
    const anchor = normalizeAnchor(entry.anchor);
    proposals.push({ id, text: entry.text, ...(anchor ? { anchor } : {}) });
  }
  const mode: KnowledgeMode = item.mode === 'pinned' || item.mode === 'auto' || item.mode === 'manual'
    ? item.mode
    : item.default === true ? 'pinned' : 'manual';
  const autoRetention: KnowledgeAutoRetention = item.autoRetention === 'turn' ? 'turn' : 'session';
  const file = text(item.file, 4096);
  return {
    id, name, rowHash: item.rowHash, color: isKnowledgeColor(item.color) ? item.color.toLowerCase() : NEUTRAL_COLOR, scope: item.scope === 'user' ? 'user' : 'project',
    ...(file ? { file } : {}),
    default: mode === 'pinned', mode, autoRetention,
    revision: typeof item.revision === 'number' ? item.revision : 1, createdAt: text(item.createdAt, 40) ?? '', updatedAt: text(item.updatedAt, 40) ?? '',
    roles: words(item.roles), teams: words(item.teams), candidate: item.candidate === true, body: item.body, anchors, proposals,
  };
}

const count = (value: unknown): value is number => typeof value === 'number' && Number.isSafeInteger(value) && value >= 0;

function migrationState(raw: KnowledgeState['migration']): KnowledgeState['migration'] {
  if (!raw || !Array.isArray(raw.blocked)) return;
  const categories = Array.isArray(raw.categories)
    ? raw.categories.filter(c => c && typeof c.id === 'string' && c.id && count(c.count)).map(c => ({ id: c.id, count: c.count }))
    : undefined;
  const p = raw.progress;
  const progress = p && [p.completed, p.total, p.failed, p.skipped].every(count)
    ? { completed: p.completed, total: p.total, failed: p.failed, skipped: p.skipped, current: text(p.current, 120) }
    : undefined;
  return {
    blocked: raw.blocked.filter(scope => scope === 'project' || scope === 'user'),
    project: count(raw.project) ? raw.project : undefined, user: count(raw.user) ? raw.user : undefined,
    planId: typeof raw.planId === 'string' && raw.planId ? raw.planId : undefined,
    share: raw.share === true, deferred: raw.deferred === true, running: raw.running === true,
    needsModel: typeof raw.needsModel === 'boolean' ? raw.needsModel : undefined,
    ...(categories && categories.length ? { categories } : {}),
    ...(progress ? { progress } : {}),
    localPending: raw.localPending === true, error: text(raw.error, 4000),
  };
}

function summaryState(raw: KnowledgeState['summaryJob']): KnowledgeState['summaryJob'] {
  if (!raw || !['running', 'paused', 'cancelled', 'completed'].includes(raw.status)
    || ![raw.jobId, raw.provider, raw.modelId].every(value => typeof value === 'string' && value)
    || ![raw.total, raw.completed, raw.failed, raw.skipped].every(count)) return;
  return { ...raw, fileSteps: count(raw.fileSteps) ? raw.fileSteps : 0,
    thinkingLevel: text(raw.thinkingLevel, 32), current: text(raw.current, 120), error: text(raw.error, 4000) };
}

/** Preserve the complete selection, even when the host's message budget hides some rows. */
export function normalizeKnowledge(state: KnowledgeState): KnowledgeSnapshot | null {
  if (!Array.isArray(state.items)) return null;
  const items = state.items.map(normalizeItem).filter((item): item is KnowledgeItem => item !== null);
  const selected = words(state.selected);
  const rules = (Array.isArray(state.rules) ? state.rules : []).filter(rule => typeof rule?.id === 'string' && typeof rule.name === 'string')
    .map(({ id, name, selected }) => ({ id, name, selected: selected !== false }));
  const { hidden, autoContext, summaryPlanId } = state;
  return { items, selected, rules, migration: migrationState(state.migration), summaryJob: summaryState(state.summaryJob),
    ...(typeof summaryPlanId === 'string' && summaryPlanId ? { summaryPlanId } : {}),
    ...(autoContext && [autoContext.total, autoContext.enabled, autoContext.included, autoContext.estimatedTokens].every(n => Number.isSafeInteger(n) && n >= 0)
      && autoContext.included <= autoContext.enabled && autoContext.enabled <= autoContext.total ? { autoContext } : {}),
    ...(typeof hidden === 'number' && Number.isSafeInteger(hidden) && hidden > 0 ? { hidden } : {}) };
}
