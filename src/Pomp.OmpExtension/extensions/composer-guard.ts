import type { ExtensionAPI } from '@oh-my-pi/pi-coding-agent';
import { EDIT_PLAN_TOOL, WORKFLOW_EDIT_PLAN_REASON } from '../lib/tool-targets.ts';
import { isPompHost, offeredHostTools, workflowScope, type Env } from '../lib/vs-state.ts';
/** Cooperative engine dispatch guard, not an OS sandbox. The host opts in only with this module installed. */
export function composerGuardDecision(toolName: string, input: unknown, cwd: string, env: Env = process.env, event?: object): string | undefined {
  // The state machine tool is the recovery/status channel; it performs its own checks.
  if (toolName === 'composer_workflow') return;
  switch (workflowScope(cwd, env, event)) {
    case 'off': case 'inactive': return;
    case 'unavailable': return 'POMP Workflow guard state is unavailable. Restore the connection; no tool is admitted while its workflow policy is unknown.';
    case 'other-root': return 'POMP Workflow belongs to another workspace; refresh the host workflow before continuing.';
    case 'paused': return 'POMP Workflow is paused. Resume or cancel in the workflow panel; already running tools may finish.';
  }
  // Host admission enforces its phase and permission kind again, including after approval.
  if (offeredHostTools(env).has(toolName)) return;
  if (['read', 'grep', 'glob', 'find', 'ls', 'todo'].includes(toolName)) return;
  const action = input && typeof input === 'object' && 'action' in input ? input.action : undefined;
  if (toolName === 'lsp' && typeof action === 'string' && ['diagnostics', 'definition', 'references', 'symbols', 'hover'].includes(action)) return;
  if (toolName === EDIT_PLAN_TOOL) return WORKFLOW_EDIT_PLAN_REASON;
  return 'During POMP Workflow, direct writes, shell execution, child spawning and unknown extension tools are blocked. Use the advertised VS source tools and propose_workspace_edits; use separately approved VS execution only in Verification. This tool filter is not OS isolation.';
}
export default function composerGuard(pi: ExtensionAPI): void {
  if (!isPompHost()) return;
  pi.registerCommand('pomp-feedback-guard', {
    description: 'Report the case-feedback caller guard version (no task execution).',
    handler: async (_args, ctx) => { ctx.ui.notify('POMP case-feedback caller guard v1', 'info'); },
  });
  pi.on('tool_call', (event, ctx) => {
    if (event.toolName === 'present_case_feedback' && ctx.agent?.kind !== 'main') {
      return { block: true, reason: 'Present case feedback from the main conversation only. Subagents must return their cases to the parent; unknown caller identity is refused.' };
    }
    // The goal card asks the user to spend model usage: only the conversation the user is in may ask.
    if (event.toolName === 'request_goal_run' && ctx.agent?.kind !== 'main') {
      return { block: true, reason: 'Ask for a goal run from the main conversation only. Subagents report to the parent; unknown caller identity is refused.' };
    }
    const reason = composerGuardDecision(event.toolName, event.input, ctx.cwd, process.env, event);
    if (reason) return { block: true, reason };
  });
}
