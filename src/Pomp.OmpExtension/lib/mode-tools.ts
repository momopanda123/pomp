import type { ExtensionAPI, ExtensionContext } from '@oh-my-pi/pi-coding-agent';
import { changesProjectFiles, EDIT_PLAN_TOOL, WORKER_HOST_TOOLS } from './tool-targets.ts';

/** Delivered by the RPC engine on the owning session's event bus, never reconstructed from chat text. */
export interface PompMode {
 mode: 'normal' | 'persistent' | 'ultra' | 'persistent-ultra';
 provider: string;
 model: string;
 clock?: 'server' | 'codex' | 'pomp';
 ultraWorker?: string;
 ultraWorkers?: { worker?: string; thinking?: string }[];
 deadline?: number;
 inherit?: boolean;
 /** A running Persistent's own level, and the conversation's level it replaces. */
 thinking?: string;
 thinkingBefore?: string;
}

/** Persistent and Ultra are independent: one selection can hold both. */
export const hasPersistent = (mode?: PompMode): boolean => mode?.mode === 'persistent' || mode?.mode === 'persistent-ultra';
export const hasUltra = (mode?: PompMode): boolean => mode?.mode === 'ultra' || mode?.mode === 'persistent-ultra';

export function matchesMode(mode: PompMode, ctx: ExtensionContext): boolean {
 return ctx.model?.provider === mode.provider && ctx.model.id === mode.model &&
  (ctx.agent.kind === 'main' || mode.inherit === true);
}

export function watchMode(pi: ExtensionAPI, change: (mode?: PompMode) => void): void {
 const dispose = pi.events.on('pomp:mode', data => change(data as PompMode));
 for (const event of ['session_switch', 'session_clear', 'session_branch'] as const) pi.on(event, () => change());
 pi.on('session_shutdown', () => { dispose(); change(); });
}

// Codex maps these to its clock namespace. Managed runs use ordinary function tools.
export const CLOCK_TOOLS: readonly string[] = ['current_time', 'sleep'];
const MAX_SLEEP_MS = 12 * 60 * 60 * 1000;

/**
 * Tools the POMP host registers over RPC to run Ultra workers, teams and screen control itself. The conversation's mode, team turn or
 * screen control switch decides when they are callable: they are never part of a tool selection.
 */
export const HOST_CONTROL_TOOLS: readonly string[] = ['delegate_task', 'task_status', 'task_cancel', 'run_team', 'computer'];

/** Makes `tools` active exactly while `on`; `adjust` may change the resulting set before it is applied. */
async function syncActiveTools(pi: ExtensionAPI, tools: readonly string[], on: boolean, adjust?: (next: string[]) => string[]): Promise<void> {
 const active = pi.getActiveTools();
 let next = active.filter(name => !tools.includes(name));
 if (on) next.push(...tools);
 if (adjust) next = adjust(next);
 if (next.length !== active.length || next.some(name => !active.includes(name))) await pi.setActiveTools(next);
}

/**
 * Makes the host's `tools` active exactly while `on`; false when the host did not register them (the first one stands for all).
 * The callers for worker tools say whether starting one needs an edit plan (`planCard`, see questions.ts): the plan card then comes and
 * goes with those tools. A conversation that can edit files itself keeps its card.
 */
export async function syncHostTools(pi: ExtensionAPI, tools: readonly string[], on: boolean, planCard?: boolean): Promise<boolean> {
 const known = new Set(pi.getAllTools().map(tool => tool.name));
 if (!known.has(tools[0]!)) return false;
 await syncActiveTools(pi, tools.filter(name => known.has(name)), on, planCard === undefined ? undefined : next => {
  if (next.some(name => changesProjectFiles(name))) return next;
  const others = next.filter(name => name !== EDIT_PLAN_TOOL);
  return planCard && known.has(EDIT_PLAN_TOOL) && others.some(name => WORKER_HOST_TOOLS.has(name)) ? [...others, EDIT_PLAN_TOOL] : others;
 });
 return true;
}

const MAX_MODE_REQUEST = 32 * 1024;
const MAX_MODE_TEXT = 512;
/** The host's PompModePolicy.MaxUltraWorkersLimit. */
const MAX_ULTRA_WORKERS = 16;

/** The host's base64 JSON mode state; throws unless every field it uses is well formed. A null field counts as left out. */
function parseMode(args: string): PompMode {
 const invalid = () => new Error('Invalid POMP mode state.');
 const record = (field: unknown): Record<string, unknown> => {
  if (!field || typeof field !== 'object' || Array.isArray(field)) throw invalid();
  return field as Record<string, unknown>;
 };
 const text = (field: unknown): string => {
  if (typeof field !== 'string' || field.length > MAX_MODE_TEXT || /[\x00-\x1f\x7f]/.test(field)) throw invalid();
  return field;
 };
 const encoded = args.trim();
 if (encoded.length > MAX_MODE_REQUEST || !/^[A-Za-z0-9+/]+={0,2}$/.test(encoded)) throw invalid();
 const value = record(JSON.parse(Buffer.from(encoded, 'base64').toString('utf8')));
 const { mode, clock, ultraWorker, ultraWorkers, deadline, inherit, thinking, thinkingBefore } = value;
 if (mode !== 'normal' && mode !== 'persistent' && mode !== 'ultra' && mode !== 'persistent-ultra') throw invalid();
 const result: PompMode = { mode, provider: text(value.provider), model: text(value.model) };
 if (clock != null) {
  if (clock !== 'server' && clock !== 'codex' && clock !== 'pomp') throw invalid();
  result.clock = clock;
 }
 if (ultraWorker != null) result.ultraWorker = text(ultraWorker);
 if (ultraWorkers != null) {
  if (!Array.isArray(ultraWorkers) || ultraWorkers.length > MAX_ULTRA_WORKERS) throw invalid();
  result.ultraWorkers = ultraWorkers.map(row => {
   const { worker, thinking } = record(row);
   return { ...(worker != null && { worker: text(worker) }), ...(thinking != null && { thinking: text(thinking) }) };
  });
 }
 if (deadline != null) {
  if (typeof deadline !== 'number' || !Number.isFinite(deadline) || deadline <= 0) throw invalid();
  result.deadline = deadline;
 }
 if (inherit != null) {
  if (typeof inherit !== 'boolean') throw invalid();
  result.inherit = inherit;
 }
 if (thinking != null) result.thinking = text(thinking);
 if (thinkingBefore != null) result.thinkingBefore = text(thinkingBefore);
 return result;
}

const THINKING_ENTRY = 'pomp-mode-thinking';

/**
 * omp journals a run's level like any other, so a conversation whose run never ended (a crash, a closed window) reopens with it.
 * This entry, written before the level changes, names the one to put back; an entry without one closes it.
 */
function keepThinking(pi: ExtensionAPI, ctx: ExtensionContext, { thinking, thinkingBefore }: PompMode): void {
 const branch = ctx.sessionManager.getBranch();
 let level: string | null | undefined;
 let kept: { thinking?: string; before?: string } | undefined;
 for (let i = branch.length - 1; i >= 0 && !kept; i--) {
  const entry = branch[i]!;
  if (entry.type === 'thinking_level_change') level ??= entry.configured ?? entry.thinkingLevel;
  else if (entry.type === 'custom' && entry.customType === THINKING_ENTRY) kept = entry.data as typeof kept ?? {};
 }
 if (thinking && thinkingBefore) {
  // The same state sent again during the run: its entry has to stay ahead of the level change.
  if (kept?.thinking !== thinking || kept.before !== thinkingBefore) pi.appendEntry(THINKING_ENTRY, { thinking, before: thinkingBefore });
 } else if (kept?.before) {
  // Any other level was set after the run's.
  try {
   if (level === kept.thinking) pi.setThinkingLevel(kept.before as Parameters<ExtensionAPI['setThinkingLevel']>[0]);
   pi.appendEntry(THINKING_ENTRY, {});
  } catch { /* the entry stays open, so a later mode state restores the level */ }
 }
}

// omp gives every subagent its own event bus, but runs them all in this process: this state is shared through `globalThis`.
interface SharedModes { inherited?: PompMode; subagents: Set<(mode?: PompMode) => void> }
const modesKey = Symbol.for('pomp.modeTools');
const modes: SharedModes = (globalThis as typeof globalThis & { [modesKey]?: SharedModes })[modesKey] ??= { subagents: new Set() };

/** Offers the main agent's live Persistent run to its subagents, or takes it back. */
function shareMode(mode?: PompMode): void {
 modes.inherited = mode && hasPersistent(mode) && mode.inherit && mode.deadline !== undefined ? mode : undefined;
 for (const change of modes.subagents) change(modes.inherited);
}

/** How the host sets the mode on an omp without POMP's own mode RPC. It may arrive mid-run, to cancel a sleep or move its deadline. */
export function registerModeCommand(pi: ExtensionAPI): void {
 pi.registerCommand('pomp-mode', {
  description: 'Apply POMP host reasoning mode state without inference',
  handler: async (args, ctx) => {
   if (ctx.agent?.kind !== 'main') return;
   let mode: PompMode;
   try { mode = parseMode(args); }
   catch { ctx.ui.notify('Invalid POMP mode state. The mode was not changed.', 'warning'); return; }
   keepThinking(pi, ctx, mode);
   pi.events.emit('pomp:mode', mode);
   shareMode(mode);
  },
 });
}

/**
 * Tells the host the service tier and effort of the conversation's real OpenAI and Codex requests, read from the payload omp is about
 * to send. Nothing else is reported: other wire formats and the raw response are not observed.
 */
function reportRequests(pi: ExtensionAPI): void {
 let reported: string | undefined, envelope: string | undefined, effort: string | undefined;
 pi.on('before_agent_start', () => { reported = undefined; });
 pi.on('before_provider_request', (event, ctx) => {
  const { model } = ctx;
  if (ctx.agent.kind !== 'main' || !model || ctx.isIdle() ||
   !(model.provider === 'openai-codex' ? model.api === 'openai-codex-responses' : model.provider === 'openai' && model.api === 'openai-responses')) return;
  // Display only: an unreadable payload or a failed delivery must not fail the request.
  try {
   if (!event.payload || typeof event.payload !== 'object') return;
   const body = event.payload as {
    service_tier?: string; previous_response_id?: string; reasoning?: { effort?: string };
    input?: { type?: string; reasoning?: { effort?: string } }[];
   };
   const base = body.reasoning?.effort;
   const update = Array.isArray(body.input) ? body.input.findLast(item => item?.type === 'configuration_update')?.reasoning?.effort : undefined;
   // A chained frame carries only what is new: without an update, the effort of the request before it still holds.
   if (update) effort = update;
   else if (!body.previous_response_id || base !== envelope) effort = base;
   envelope = base;
   // omp's native Persistent goes out as the effort "disabled"; reasoning switched off is "none".
   const sent = JSON.stringify({ provider: model.provider, model: model.id, mode: effort === 'disabled' ? 'persistent' : 'normal', effort, tier: body.service_tier });
   if (sent === reported) return;
   reported = sent;
   ctx.ui.notify(`pomp-mode-sent:${Buffer.from(sent).toString('base64')}`, 'info');
  } catch { /* the request is not shown */ }
 });
}

type WakeReason = 'input' | 'cancel' | 'deadline';

export function registerPersistentClock(pi: ExtensionAPI): void {
 registerModeCommand(pi);
 reportRequests(pi);
 let clock: PompMode | undefined;
 const sleepers = new Set<(reason: WakeReason) => void>();
 const change = (mode?: PompMode): void => {
  const previous = clock;
  clock = mode && hasPersistent(mode) && (mode.clock === 'codex' || mode.clock === 'pomp') ? mode : undefined;
  const cancelled = !clock || !previous || clock.provider !== previous.provider || clock.model !== previous.model || clock.clock !== previous.clock || clock.inherit !== previous.inherit;
  if (cancelled || clock?.deadline !== previous?.deadline) {
   for (const wake of sleepers) wake(cancelled ? 'cancel' : 'deadline');
  }
 };
 watchMode(pi, change);
 pi.on('session_start', (_event, ctx) => {
  if (ctx.agent.kind !== 'sub') return;
  modes.subagents.add(change);
  change(modes.inherited);
  if (clock?.thinking && matchesMode(clock, ctx)) pi.setThinkingLevel(clock.thinking as Parameters<ExtensionAPI['setThinkingLevel']>[0]);
 });
 for (const event of ['session_switch', 'session_clear', 'session_branch', 'session_shutdown'] as const) pi.on(event, (_event, ctx) => {
  if (ctx.agent.kind === 'main') shareMode();
  else if (event === 'session_shutdown') modes.subagents.delete(change);
 });
 pi.on('input', event => {
  if (event.text.trim() || event.images?.length) for (const wake of sleepers) wake('input');
 });
 const applicable = (ctx: ExtensionContext) => !!clock && matchesMode(clock, ctx);
 // Await the registry mutation before inference, not in the fire-and-forget mode notification.
 pi.on('before_agent_start', async (event, ctx) => {
  const enabled = applicable(ctx);
  await syncActiveTools(pi, CLOCK_TOOLS, enabled);
  if (enabled && clock?.clock === 'pomp') {
   const deadline = clock.deadline ? ` Deadline: ${new Date(clock.deadline).toISOString()}. A later task deadline does not extend it.` : '';
   const guidance = `Persistent (POMP): Continue the requested work through tool results until complete, blocked, or stopped.${deadline} Use current_time to check UTC and sleep(duration_ms) only when waiting for an external change is necessary. Do not wait out the budget or repeat finished work. Respect approvals and new instructions. Report results and any remaining blockers before the deadline.`;
   return { systemPrompt: [...event.systemPrompt.filter(part => !part.startsWith('Persistent (POMP):')), guidance] };
  }
 });
 function check(ctx: ExtensionContext, signal?: AbortSignal): void {
  signal?.throwIfAborted();
  if (!applicable(ctx)) throw new Error('Clock tools require an active Persistent run in this session.');
  if (clock?.deadline !== undefined && Date.now() >= clock.deadline) throw new Error('Persistent deadline reached.');
 }
 function rest(ctx: ExtensionContext, resting: boolean): void {
  if (ctx.agent.kind !== 'main') return;
  // The host shows the phase from this notice. It is display only: a failed delivery must not fail the sleep.
  try { ctx.ui.notify(`pomp-mode-resting:${resting ? 1 : 0}`, 'info'); } catch { /* the phase is not shown */ }
 }
 const options = { defaultInactive: true, loadMode: 'essential', approval: 'read', strict: false };
 pi.registerTool({
  ...options, name: 'current_time', label: 'Current time', description: 'Return the current time in UTC.',
  parameters: { type: 'object', properties: {}, additionalProperties: false },
  async execute(_id: string, _params: unknown, signal: AbortSignal | undefined, _update: unknown, ctx: ExtensionContext) {
   check(ctx, signal);
   const now = new Date().toISOString().slice(0, 19).replace('T', ' ') + ' UTC';
   return { content: [{ type: 'text', text: `It is ${now}.` }], details: { current_time: now } };
  },
 } as never);
 pi.registerTool({
  ...options, name: 'sleep', label: 'Sleep',
  description: 'Pause execution for a specified duration. The sleep ends early when new input arrives for the active turn. Returns the elapsed wall-clock time.',
  parameters: { type: 'object', properties: { duration_ms: { type: 'number', description: `How long to sleep in milliseconds. Must be between 1 and ${MAX_SLEEP_MS}.` } }, required: ['duration_ms'], additionalProperties: false },
  async execute(_id: string, params: { duration_ms: number }, signal: AbortSignal | undefined, _update: unknown, ctx: ExtensionContext) {
   check(ctx, signal);
   const duration = params.duration_ms;
   if (!Number.isInteger(duration) || duration < 1 || duration > MAX_SLEEP_MS)
    throw new Error(`duration_ms must be between 1 and ${MAX_SLEEP_MS} (whole milliseconds).`);
   const start = performance.now();
   let interrupted = ctx.hasPendingMessages();
   if (!interrupted) {
    const { promise, resolve, reject } = Promise.withResolvers<boolean>();
    let timer: NodeJS.Timeout | undefined;
    const abort = () => wake('cancel');
    function wake(reason?: WakeReason): void {
     clearTimeout(timer);
     const remaining = clock?.deadline === undefined ? Infinity : clock.deadline - Date.now();
     const delay = Math.ceil(duration - (performance.now() - start));
     if (reason === 'cancel') reject(signal?.reason ?? new Error('Persistent sleep cancelled.'));
     else if (remaining <= 0) reject(new Error('Persistent deadline reached.'));
     else if (reason === 'input' || delay <= 0) resolve(reason === 'input');
     else timer = setTimeout(wake, Math.min(remaining, delay));
    }
    sleepers.add(wake);
    signal?.addEventListener('abort', abort, { once: true });
    try {
     wake('deadline');
     if (sleepers.size === 1) rest(ctx, true);
     interrupted = await promise;
    } finally {
     clearTimeout(timer);
     signal?.removeEventListener('abort', abort);
     sleepers.delete(wake);
     if (!sleepers.size) rest(ctx, false);
    }
   }
   const elapsed = ((performance.now() - start) / 1000).toFixed(4);
   const message = interrupted ? 'Sleep interrupted by new input.' : 'Sleep completed.';
   return { content: [{ type: 'text', text: `Wall time: ${elapsed} seconds\n${message}` }], details: { interrupted } };
  },
 } as never);
}
