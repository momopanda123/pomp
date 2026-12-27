/**
 * pomp role guard (omp extension module, `before_subagent_spawn`; docs/architecture.md §8.1): the roles omp's own subagents must not run.
 *
 * omp knows neither the switch that turns a built-in role off in POMP nor POMP's Antigravity models. The host loads this module in
 * every chat, also with the rest of the package switched off (OmpExtensionArguments.ChatPolicies).
 */
import type { ExtensionAPI } from '@oh-my-pi/pi-coding-agent';
import { antigravitySelector, builtinRoleOff, resolveRole } from '../lib/agent-roles.ts';
import { isPompHost, readVsState } from '../lib/vs-state.ts';

export default function roleGuard(pi: ExtensionAPI): void {
  if (!isPompHost()) return;
  pi.on('before_subagent_spawn', (event, ctx) => {
    const agent = event.agent.toLowerCase();
    const role = resolveRole(agent, readVsState()?.solutionRoot ?? process.env.POMP_SOLUTION_ROOT ?? ctx.cwd);
    // No role file replaces the built-in one the user turned off.
    if (!role && builtinRoleOff(agent))
      return { block: true, reason: `Role "${event.agent}" is turned off in POMP. Use another role.` };
    // omp has no Antigravity provider and would silently run the role on another model. task and eval can override the
    // role's model: check both the role on disk and the expanded selectors.
    if ((role && antigravitySelector(role.model)) || event.patterns?.some(antigravitySelector))
      return { block: true, reason: `Role "${event.agent}" uses an Antigravity model, which the engine's own subagents cannot run. Use another role.` };
  });
}
