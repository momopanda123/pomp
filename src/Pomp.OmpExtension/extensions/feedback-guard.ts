import type { ExtensionAPI } from '@oh-my-pi/pi-coding-agent';
import { isPompHost } from '../lib/vs-state.ts';

export default function feedbackGuard(pi: ExtensionAPI): void {
  if (!isPompHost()) return;
  pi.registerCommand('pomp-feedback-guard', {
    description: 'Report the case-feedback caller guard version (no task execution).',
    handler: async (_args, ctx) => { ctx.ui.notify('POMP case-feedback caller guard v1', 'info'); },
  });
  pi.on('tool_call', (event, ctx) => {
    if (event.toolName === 'present_case_feedback' && ctx.agent?.kind !== 'main') {
      return { block: true, reason: 'Present case feedback from the main conversation only. Subagents must return their cases to the parent; unknown caller identity is refused.' };
    }
    if (event.toolName === 'chat_sessions' && event.input?.action === 'send' && ctx.agent?.kind !== 'main') {
      return { block: true, reason: 'Send to another chat session from the main conversation only. Subagents report to the parent; unknown caller identity is refused.' };
    }
    // The goal card asks the user to spend model usage: only the conversation the user is in may ask.
    if (event.toolName === 'request_goal_run' && ctx.agent?.kind !== 'main') {
      return { block: true, reason: 'Ask for a goal run from the main conversation only. Subagents report to the parent; unknown caller identity is refused.' };
    }
  });
}
