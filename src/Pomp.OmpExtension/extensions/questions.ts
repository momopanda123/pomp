import type { ExtensionAPI } from '@oh-my-pi/pi-coding-agent';
import { readFileSync, statSync } from 'node:fs';
import { xdMountedTool } from '../lib/tool-targets.ts';

const interactive = "When a decision genuinely belongs to the user, call ask and wait for the user's answer before doing any dependent work. If ask is unavailable, ask in ordinary chat text and end the turn. Do not list choices and then proceed or infer permission; do not ask unnecessary questions.";
const textOnly = "Interactive questions are off. If you need the user's decision, ask in ordinary chat text and end the turn. Do not choose for the user or infer permission.";

function enabled(file: string): boolean {
  try { return statSync(file).size === 4 && readFileSync(file, 'utf8') === 'true'; }
  catch { return false; }
}

/** This small bridge policy also loads standalone when optional extensions are off. It never changes another tool's approval. */
export default function questions(pi: ExtensionAPI): void {
  const file = process.env.POMP_QUESTIONS_FILE;
  if (process.env.POMP_HOST !== '1' || !file) return;
  pi.on('before_agent_start', event => {
    const guidance = enabled(file) ? interactive : textOnly;
    return { systemPrompt: [...event.systemPrompt.filter(part => part !== interactive && part !== textOnly), guidance] };
  });
  // Check at dispatch, not when the tool list was built: role/session switches, tools reset, follow-ups and mounted calls
  // cannot re-enable ask. An ask that has already passed this check simply continues to await its answer.
  pi.on('tool_call', event => {
    if ((event.toolName === 'ask' || xdMountedTool(event.toolName, event.input)?.toLowerCase() === 'ask') && !enabled(file))
      return { block: true, reason: textOnly };
  });
  // Registered last: seeing this capability in this process's handshake means both hooks were installed.
  pi.registerCommand('pomp-question-policy', {
    description: 'Show the effective interactive question policy',
    handler: async (_args, ctx) => ctx.ui.notify(enabled(file) ? 'Q&A ON' : 'Q&A OFF', 'info'),
  });
}
