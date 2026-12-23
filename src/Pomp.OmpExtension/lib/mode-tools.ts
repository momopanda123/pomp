import type { ExtensionAPI, ExtensionContext } from '@oh-my-pi/pi-coding-agent';

/** Delivered by the RPC engine on the owning session's event bus, never reconstructed from chat text. */
export interface PompMode {
 mode: 'normal' | 'persistent' | 'ultra';
 provider: string;
 model: string;
 clock?: 'server' | 'codex' | 'pomp';
 ultraWorker?: string;
 ultraWorkers?: { worker?: string; thinking?: string }[];
 deadline?: number;
 inherit?: boolean;
}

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

type WakeReason = 'input' | 'cancel' | 'deadline';

export function registerPersistentClock(pi: ExtensionAPI): void {
 let clock: PompMode | undefined;
 const sleepers = new Set<(reason: WakeReason) => void>();
 watchMode(pi, mode => {
  const previous = clock;
  clock = mode?.mode === 'persistent' && (mode.clock === 'codex' || mode.clock === 'pomp') ? mode : undefined;
  const cancelled = !clock || !previous || clock.provider !== previous.provider || clock.model !== previous.model || clock.clock !== previous.clock || clock.inherit !== previous.inherit;
  if (cancelled || clock?.deadline !== previous?.deadline) {
   for (const wake of sleepers) wake(cancelled ? 'cancel' : 'deadline');
  }
 });
 pi.on('input', event => {
  if (event.text.trim() || event.images?.length) for (const wake of sleepers) wake('input');
 });
 const applicable = (ctx: ExtensionContext) => !!clock && matchesMode(clock, ctx);
 // Await the registry mutation before inference, not in the fire-and-forget mode notification.
 pi.on('before_agent_start', async (event, ctx) => {
  const enabled = applicable(ctx);
  const active = pi.getActiveTools();
  if (!CLOCK_TOOLS.every(name => active.includes(name) === enabled)) {
   const next = active.filter(name => !CLOCK_TOOLS.includes(name));
   if (enabled) next.push(...CLOCK_TOOLS);
   await pi.setActiveTools(next);
  }
  if (enabled && clock?.clock === 'pomp') {
   const deadline = clock.deadline ? ` Deadline: ${new Date(clock.deadline).toISOString()}.` : '';
   const guidance = `Persistent (POMP): Continue the requested work through tool results until complete, blocked, or stopped.${deadline} Use current_time to check UTC and sleep(duration_ms) only when waiting for an external change is necessary. Do not wait out the budget or repeat finished work. Respect approvals and new instructions. Report results and any remaining blockers before the deadline.`;
   return { systemPrompt: [...event.systemPrompt, guidance] };
  }
 });
 function check(ctx: ExtensionContext, signal?: AbortSignal): void {
  signal?.throwIfAborted();
  if (!applicable(ctx)) throw new Error('Clock tools require an active Persistent run in this session.');
  if (clock?.deadline !== undefined && Date.now() >= clock.deadline) throw new Error('Persistent deadline reached.');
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
     if (sleepers.size === 1) pi.events.emit('pomp:resting', { resting: true });
     interrupted = await promise;
    } finally {
     clearTimeout(timer);
     signal?.removeEventListener('abort', abort);
     sleepers.delete(wake);
     if (!sleepers.size) pi.events.emit('pomp:resting', { resting: false });
    }
   }
   const elapsed = ((performance.now() - start) / 1000).toFixed(4);
   const message = interrupted ? 'Sleep interrupted by new input.' : 'Sleep completed.';
   return { content: [{ type: 'text', text: `Wall time: ${elapsed} seconds\n${message}` }], details: { interrupted } };
  },
 } as never);
}
