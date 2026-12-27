import type { ExtensionAPI, ExtensionContext } from '@oh-my-pi/pi-coding-agent';
import { readFileSync, statSync } from 'node:fs';
import { changesProjectFiles, EDIT_PLAN_TOOL, WORKER_HOST_TOOLS } from '../lib/tool-targets.ts';
import { pick } from '../lib/vs-state.ts';
import { isReviewTurnActive } from './permissions.ts';

// Tool use is not a Q&A topic: the enabled tools and the permission mode decide it, and the host asks when an approval is due.
const toolUse = 'Never ask whether to use a tool, run a command or control the screen, neither through ask nor as a question in the reply: the enabled tools and the permission mode already decide that. Call the tool when the step serves the request; the host asks the user when an approval is required.';
// How a plan reads in the card: a title line, then short detail lines (the card shows `code` and **bold**).
const PLAN_CHARS = 1200;
const PLAN_LINES = 7;
const PLAN_TITLE_CHARS = 120;
const PLAN_FORMAT = `Write each plan as a short title line (up to ${PLAN_TITLE_CHARS} characters), then up to ${PLAN_LINES - 1} lines starting with "- " that name the files or symbols in \`backticks\`, what changes, and how it differs from the other plans.`;
const interactive = `Q&A is ON. It covers how to change code, not tool use. Before changing files on each user request, inspect what is needed, then call ${EDIT_PLAN_TOOL} alone. Supply concrete implementation plans in the user's language: say what each changes and why the alternatives differ. ${PLAN_FORMAT} Wait for the user's answer in the chat card, then in a later tool batch implement only the plan they selected, or the plan they typed there instead of yours. Never change files by other means (shell, scripts, eval or delegation) before the user answers. No edit card is needed for requests that do not change files, but delegate_task and run_team start only after a plan is selected, except in a read-only request. Call ask only when the task itself is ambiguous, and wait for the answer. ${toolUse}`;
const textOnly = `Interactive questions are off. If the task itself is ambiguous, ask in ordinary chat text and end the turn; do not choose for the user. ${toolUse}`;
const needsPlan = `Before changing files or starting workers, call ${EDIT_PLAN_TOOL} alone with concrete implementation plans and wait for the user's choice. Do not change files via shell, scripts, eval or delegation instead.`;
const stopped = 'No edit plan was selected. Do not ask again or change files, including via shell, scripts, eval or delegation.';
// The card's free-text row: how often an empty or cancelled text returns to the plans, and how much typed text is kept.
const OWN_PLAN_ROUNDS = 8;
const OWN_PLAN_CHARS = 2000;

// The host atomically replaces this file. A round trip OFF → ON, even between tool calls,
// must not make an old selection (or an outstanding card) effective again.
function policyStamp(file: string): string | undefined {
  try {
    const stat = statSync(file, { bigint: true });
    if (stat.size === 4n && readFileSync(file, 'utf8') === 'true') return `${stat.ino}:${stat.ctimeNs}:${stat.mtimeNs}`;
  } catch { /* missing/invalid preference means OFF */ }
  return undefined;
}

/** Whether starting host workers needs a selected plan now: Q&A is ON and the turn is not a read-only request. */
export function planCardNeeded(): boolean {
  const file = process.env.POMP_QUESTIONS_FILE;
  return !!file && policyStamp(file) !== undefined && !isReviewTurnActive();
}

interface EditTurn {
  ui?: ExtensionContext['ui'];
  stamp?: string;
  pending?: AbortController;
  selected?: { plan: string; batch: object };
  stopped?: boolean;
}

// The engine reloads extensions for native tasks. A module-local variable would
// leave those copies without a UI. One engine hosts one top-level conversation.
const key = Symbol.for('pomp.editSession');
type EditSession = { turn?: EditTurn };
const editSession: EditSession = (globalThis as typeof globalThis & { [key]?: EditSession })[key] ??= {};

export default function questions(pi: ExtensionAPI): void {
  const file = process.env.POMP_QUESTIONS_FILE;
  if (process.env.POMP_HOST !== '1' || !file) return;
  let childTurn: EditTurn | undefined;
  let batch = {};
  const current = (ctx: ExtensionContext) => ctx.agent?.kind !== 'sub' || childTurn === editSession.turn ? editSession.turn : undefined;
  const reset = (ctx?: ExtensionContext) => {
    editSession.turn?.pending?.abort();
    editSession.turn = ctx ? { ui: ctx.hasUI ? ctx.ui : undefined, stamp: policyStamp(file) } : undefined;
  };
  const refresh = (turn?: EditTurn) => {
    const stamp = policyStamp(file);
    if (turn && stamp !== turn.stamp) {
      turn.stamp = stamp;
      turn.selected = undefined;
      turn.stopped = false;
    }
    return stamp;
  };
  pi.on('before_agent_start', async (event, ctx) => {
    if (ctx.agent?.kind === 'sub') childTurn = editSession.turn;
    else if (!editSession.turn) reset(ctx);
    const on = refresh(current(ctx));
    // Standalone policy and restricted native agent roles do not run the POMP tool picker. Host worker tools bring the card themselves (syncHostTools).
    if (on && typeof pi.getActiveTools === 'function' && typeof pi.setActiveTools === 'function') {
      const active = pi.getActiveTools();
      if (!active.includes(EDIT_PLAN_TOOL) && active.some(name => changesProjectFiles(name)) && pi.getAllTools().some(t => t.name === EDIT_PLAN_TOOL))
        await pi.setActiveTools([...active, EDIT_PLAN_TOOL]);
    }
    return { systemPrompt: [...event.systemPrompt.filter(part => part !== interactive && part !== textOnly), on ? interactive : textOnly] };
  });
  pi.on('message_start', ({ message }, ctx) => {
    if (ctx.agent?.kind === 'sub') return;
    if (message.role === 'user' && !message.synthetic && message.attribution !== 'agent' ||
        message.role === 'custom' && message.attribution === 'user' && (message.customType === 'skill-prompt' || message.customType === 'collab-prompt')) reset(ctx);
  });
  pi.on('turn_start', () => { batch = {}; }); // model/tool iteration, not another user request
  pi.on('agent_end', (event, ctx) => {
    if (ctx.agent?.kind !== 'sub' && !event.willContinue) reset();
  });
  for (const name of ['session_start', 'session_switch', 'session_clear', 'session_branch', 'session_tree', 'session_shutdown'] as const)
    pi.on(name, (_event, ctx) => { if (ctx.agent?.kind !== 'sub') reset(); });

  pi.on('tool_call', (event, ctx) => {
    const turn = current(ctx);
    const name = event.toolName;
    // In a read-only turn permissions.ts decides which workers may start, and those cannot change files.
    const startsWorkers = WORKER_HOST_TOOLS.has(name) && !isReviewTurnActive();
    if (name !== 'ask' && name !== EDIT_PLAN_TOOL && !startsWorkers && !changesProjectFiles(name, event.input ?? {})) return;
    if (!refresh(turn)) {
      if (name === 'ask' || name === EDIT_PLAN_TOOL) return { block: true, reason: textOnly };
      return;
    }
    if (name === 'ask') return;
    if (name === EDIT_PLAN_TOOL) return turn?.stopped ? { block: true, reason: stopped } : undefined;
    if (turn?.selected && turn.selected.batch !== batch) {
      // Bind the card's answer to this exact host call. Never take an approved scope from model arguments.
      if (startsWorkers) {
        const sessionId = ctx.sessionManager?.getSessionId();
        const toolCallId = event.toolCallId;
        if (!sessionId || !toolCallId || !turn.ui) return { block: true, reason: needsPlan };
        const note = JSON.stringify({ sessionId, toolCallId, plan: turn.selected.plan });
        turn.ui.notify('pomp-worker-plan:' + Buffer.from(note).toString('base64'), 'info');
      }
      return;
    }
    return { block: true, reason: turn?.stopped ? stopped : needsPlan };
  });

  pi.registerTool({
    name: EDIT_PLAN_TOOL,
    label: pick('수정 방안 선택', 'Choose an edit plan'),
    description: `Present one to four concrete implementation plans in the chat and wait for a person to pick one. Include distinct alternatives when meaningful. ${PLAN_FORMAT} A free-text row for the person's own plan and a no-change choice are added automatically. Call alone before edits, never for general clarification.`,
    parameters: { type: 'object', properties: { plans: { type: 'array', minItems: 1, maxItems: 4, uniqueItems: true,
      items: { type: 'string', minLength: 1, maxLength: PLAN_CHARS } } }, required: ['plans'], additionalProperties: false },
    approval: 'read', loadMode: 'essential',
    async execute(_id: string, params: { plans?: unknown }, signal: AbortSignal | undefined, _update: unknown, ctx: ExtensionContext) {
      const result = (text: string) => ({ content: [{ type: 'text', text }], details: {} });
      const turn = current(ctx);
      const stamp = refresh(turn);
      if (!stamp) return result(textOnly);
      if (!turn?.ui) return result('There is no active parent request with a UI for this edit plan. Do not change files.');
      if (turn.stopped || signal?.aborted) return result(stopped);
      if (turn.pending) return result('An edit plan card is already waiting for the user.');
      if (turn.selected) return result(`Use the plan already selected: ${turn.selected.plan}`);
      const decline = pick('변경하지 않기', 'Make no changes');
      const own = pick('직접 입력', 'Other: type your own');
      const plans = params?.plans;
      // Line breaks separate the title from its details; any other control character (a tab, a carriage return) is refused.
      const valid = (p: unknown): boolean => {
        if (typeof p !== 'string' || !p.trim() || p !== p.trim() || p.length > PLAN_CHARS || /[\x00-\x09\x0b-\x1f\x7f]/.test(p) || p === decline || p === own) return false;
        const lines = p.split('\n');
        return lines.length <= PLAN_LINES && lines[0]!.trim().length > 0 && lines[0]!.length <= PLAN_TITLE_CHARS;
      };
      if (!Array.isArray(plans) || plans.length < 1 || plans.length > 4 || !plans.every(valid) || new Set(plans).size !== plans.length)
        return result(`Supply one to four distinct implementation plans: a title line of up to ${PLAN_TITLE_CHARS} characters, then at most ${PLAN_LINES - 1} detail lines, up to ${PLAN_CHARS} characters in all, without tabs or other control characters.`);
      const controller = new AbortController();
      turn.pending = controller;
      const abort = () => controller.abort();
      signal?.addEventListener('abort', abort, { once: true });
      const superseded = () => current(ctx) !== turn || refresh(turn) !== stamp
        ? 'The turn or Q&A preference changed; this card cannot authorize edits.'
        : undefined;
      try {
        // The free-text row opens a text card; leaving that empty or cancelling it returns to the plans.
        for (let round = 0; round < OWN_PLAN_ROUNDS; round++) {
          const choice = await turn.ui.select(pick('어떤 방안으로 수정할까요?', 'Which edit plan should I implement?'), [...plans, own, decline], { signal: controller.signal });
          let reason = superseded();
          if (reason) return result(reason);
          if (controller.signal.aborted || choice === undefined) break;
          if (plans.includes(choice)) {
            turn.selected = { plan: choice, batch };
            return result(`User-selected edit plan: ${choice}`);
          }
          if (choice !== own) break;
          const typed = (await turn.ui.input(pick('원하는 수정 방안을 입력하세요', 'Type the edit plan you want'), undefined, { signal: controller.signal }))?.trim();
          reason = superseded();
          if (reason) return result(reason);
          if (controller.signal.aborted) break;
          if (!typed) continue;
          const plan = typed.slice(0, OWN_PLAN_CHARS);
          turn.selected = { plan, batch };
          return result(`The user typed their own plan instead of the proposed ones${plan.length < typed.length ? ` (cut to ${OWN_PLAN_CHARS} characters)` : ''}. Follow it: ${plan}`);
        }
      } finally {
        signal?.removeEventListener('abort', abort);
        turn.pending = undefined;
        if (editSession.turn === turn && turn.stamp === stamp && !turn.selected) turn.stopped = true;
      }
      // The host ends a team turn without an error when the user themself chose no changes.
      return controller.signal.aborted ? result(stopped) : { ...result(stopped), details: { declined: true } };
    },
  } as never);
  pi.registerCommand('pomp-question-policy', {
    description: 'Show the effective interactive question policy',
    handler: async (_args, ctx) => ctx.ui.notify(policyStamp(file) ? 'Q&A ON' : 'Q&A OFF', 'info'),
  });
}
