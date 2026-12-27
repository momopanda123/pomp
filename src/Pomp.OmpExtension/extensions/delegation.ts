/**
 * pomp delegation guidance (omp extension module, `before_agent_start`; docs/architecture.md §8.2 "팀 없이 일 나누기").
 *
 * Keep the main agent's delegation instructions stable within each mode. Ultra runs through the host's own
 * worker tools, which are callable only in Ultra and outside team turns.
 */
import type { ExtensionAPI } from "@oh-my-pi/pi-coding-agent";
import { enabledTools, isPompHost } from "../lib/vs-state.ts";
import { matchesMode, syncHostTools, watchMode, type PompMode } from "../lib/mode-tools.ts";
import { planCardNeeded } from "./questions.ts";

export const DELEGATION_MARKER = "## Splitting work across subagents (pomp)";

export const DELEGATION_GUIDANCE = [
	DELEGATION_MARKER,
	"Applies when you split work yourself with the `task` tool; a team run started by the user follows its team rules instead.",
	"- Split only problems that are independent: each can be understood alone, fixing one would not change what another shows, and they do not edit the same files. Problems that may share a cause are investigated together first.",
	"- Start the workers in the same reply so they run side by side; keep it to about two to four, because each worker's tool calls can ask the user for approval.",
	"- Each brief is self-contained (a worker does not see this conversation): the area and files it may change, the files it must leave alone, the exact error text or failing test names, what must be true when it is done, and the shape of its report (cause, changes, evidence).",
	"- Workers edit and reason; you run the solution build and the tests once after integrating (one build or test run at a time in Visual Studio). Files with unsaved editor changes are poor candidates for a worker's edits.",
	"- When the results arrive, read every report, check that no two workers changed the same code, look at the changes yourself rather than trusting the summaries, then build and test before you report one combined result to the user.",
	"- Workers cannot ask the user anything or show cards; bring their open questions to the user yourself.",
].join("\n");

const ULTRA_HOST_TOOLS = ["delegate_task", "task_status", "task_cancel"];

const ULTRA_HOST_GUIDANCE = [
	DELEGATION_MARKER,
	"- Ultra: split independent substantive work across POMP workers with `delegate_task({ tasks: [\"assignment 1\", \"assignment 2\"] })`, without waiting for the user to propose a split. Follow user restrictions, plan-only and edit approval rules first. Do trivial or tightly coupled work yourself and never delegate forbidden work.",
	"- Use `delegate_task`, not the `task` tool. Supply `roles` in task order for specialized assignments (e.g. reviewer for review, developer for implementation). A user-pinned role takes precedence. A model pin preserves the role's permissions.",
	"- Each assignment is self-contained (a worker does not see this conversation): the area and files it may change, the files it must leave alone, the exact error text or failing test names, what must be true when it is done, and the shape of its report (cause, changes, evidence). No two workers edit the same files.",
	"- `delegate_task` returns task IDs, not results. Keep the critical path yourself and continue useful local work, then collect every report with `task_status({ taskId })` before you answer; call it again while a worker is still running. Stop a worker that is no longer needed with `task_cancel({ taskId })`.",
	"- Never claim a worker ran on a refusal. Read every report and look at the changes yourself, then run the solution build and the tests once after integrating.",
	"- Workers cannot ask the user anything or show cards; bring their open questions to the user yourself.",
].join("\n");

export default function delegation(pi: ExtensionAPI): void {
	if (!isPompHost()) return;
	let ultra: PompMode | undefined;
	let teamRound = false;
	let hostDelegation = false;
	const unsubscribeTeam = pi.events.on("pomp:team-round", () => { teamRound = true; });
	const unsubscribeTeamFailed = pi.events.on("pomp:team-round-failed", () => { teamRound = false; });
	watchMode(pi, mode => {
		if (mode?.mode !== "ultra") hostDelegation = false;
		if (mode?.mode !== "ultra" || mode.provider !== ultra?.provider || mode.model !== ultra?.model) teamRound = false;
		ultra = mode?.mode === "ultra" ? mode : undefined;
	});
	pi.on("before_agent_start", async (event, ctx) => {
		if (ctx.agent.kind !== "main") return;
		// The host's workers replace `task`: with it switched off, or not listed by the conversation's role, they stay off too.
		const active = enabledTools(pi);
		const ultraOn = !teamRound && !!ultra && matchesMode(ultra, ctx) && (!active || active.has("task"));
		const hosted = await syncHostTools(pi, ULTRA_HOST_TOOLS, ultraOn, planCardNeeded());
		hostDelegation = hosted && ultraOn;
		const sections = event.systemPrompt.filter(part => !part.startsWith(DELEGATION_MARKER));
		if (hosted && ultraOn) return { systemPrompt: [...sections, ULTRA_HOST_GUIDANCE] };
		if (active?.has("task")) return { systemPrompt: [...sections, DELEGATION_GUIDANCE] };
	});
	pi.on("tool_call", (event, ctx) => {
		if (ctx.agent.kind === "main" && event.toolName === "task" && hostDelegation && !teamRound)
			return { block: true, reason: "Use delegate_task for Ultra assignments." };
	});
	pi.on("before_subagent_spawn", () => {
		if (hostDelegation && !teamRound) return { block: true, reason: "Use delegate_task for Ultra assignments." };
	});
	pi.on("agent_end", (event, ctx) => {
		if (ctx.agent.kind === "main" && !event.willContinue) teamRound = hostDelegation = false;
	});
	pi.on("session_shutdown", () => { unsubscribeTeam(); unsubscribeTeamFailed(); });
}
