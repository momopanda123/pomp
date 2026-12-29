/**
 * pomp delegation guidance (omp extension module, `before_agent_start`; docs/architecture.md §8.2 "팀 없이 일 나누기").
 *
 * Keep the main agent's delegation instructions stable within each mode. Ultra runs through the host's own
 * worker tools, which are callable only in Ultra and outside team turns. They apply the user's worker slots, so while
 * they are callable omp's own ways to give an agent work are blocked, except for an agent the user's message names.
 */
import type { ExtensionAPI, ExtensionContext } from "@oh-my-pi/pi-coding-agent";
import { enabledTools, isPompHost, readVsState } from "../lib/vs-state.ts";
import { hasUltra, matchesMode, syncHostTools, watchMode, type PompMode } from "../lib/mode-tools.ts";
import { planCardNeeded } from "./questions.ts";
import { namesAgent, typedText } from "./teams.ts";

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

function ultraGuidance(mode: PompMode): string {
	const slots = mode.ultraWorkers?.length ? mode.ultraWorkers : [{ worker: mode.ultraWorker, thinking: undefined }];
	return [
		DELEGATION_MARKER,
		"- Ultra: split independent substantive work across POMP workers with `delegate_task({ tasks: [\"assignment 1\", \"assignment 2\"] })`, without waiting for the user to propose a split. Follow user restrictions, plan-only and edit approval rules first. Do trivial or tightly coupled work yourself and never delegate forbidden work.",
		"- Use `delegate_task`, not the `task` tool: `task`, eval `agent()`/`workpool()` and messages to agents are blocked. Only for an agent or team the user names in their message (`@…`) use `task`, with exactly those agents.",
		"- The user's worker slots. Tasks take them in this order and start over after the last. They alone decide the agent, model and thinking level; you cannot choose one:",
		...slots.map(({ worker, thinking }, index) => {
			const target = worker?.startsWith("agent:") ? `role \`${worker.slice("agent:".length)}\``
				: worker?.startsWith("model:") ? `model \`${worker.slice("model:".length)}\``
				: "automatic";
			return `  ${index + 1}. ${target}${thinking ? `, thinking ${thinking}` : ""}`;
		}),
		"- Each assignment is self-contained (a worker does not see this conversation): the area and files it may change, the files it must leave alone, the exact error text or failing test names, what must be true when it is done, and the shape of its report (cause, changes, evidence). No two workers edit the same files.",
		"- `delegate_task` returns task IDs, not results. Keep the critical path yourself and continue useful local work, then collect every report with `task_status({ taskId })` before you answer; call it again while a worker is still running. Stop a worker that is no longer needed with `task_cancel({ taskId })`.",
		"- Never claim a worker ran on a refusal. Read every report and look at the changes yourself, then run the solution build and the tests once after integrating.",
		"- Workers cannot ask the user anything or show cards; bring their open questions to the user yourself.",
	].join("\n");
}

const SLOTS_ONLY = "Ultra delegates only through the user's worker slots: use delegate_task.";
/** A `write` that gives another agent work, however the URL is spelled; `agent://<id>/model` and `/effort` only change settings. */
const AGENT_MESSAGE = /^\s*@?\s*agent:\/\/([^/?]+)\/*\s*(?:\?|$)/i;

export default function delegation(pi: ExtensionAPI): void {
	if (!isPompHost()) return;
	let ultra: PompMode | undefined;
	let teamRound = false;
	// The host's workers are callable. Kept after the run ends: a turn omp starts itself runs no `before_agent_start`.
	let hostDelegation = false;
	// The user's own words in the request in progress; the first message after a run ended or the conversation changed starts over.
	let request = "";
	let settled = true;
	// The last message `input` added to it: omp reports a message there first, and one that starts a turn again in `before_agent_start`.
	let added: string | undefined;
	const named = (agent: unknown, ctx: ExtensionContext): boolean => typeof agent === "string" &&
		namesAgent(request, agent.trim().toLowerCase(), readVsState()?.solutionRoot ?? process.env.POMP_SOLUTION_ROOT ?? ctx.cwd);
	const unsubscribeTeam = pi.events.on("pomp:team-round", () => { teamRound = true; });
	const unsubscribeTeamFailed = pi.events.on("pomp:team-round-failed", () => { teamRound = false; });
	watchMode(pi, mode => {
		const next = hasUltra(mode) ? mode : undefined;
		if (!next) hostDelegation = false;
		if (!next || next.provider !== ultra?.provider || next.model !== ultra?.model) teamRound = false;
		ultra = next;
	});
	// Not in `watchMode`: a mode change during a run keeps the request.
	for (const name of ["session_switch", "session_clear", "session_branch", "session_shutdown"] as const) pi.on(name, () => {
		request = "";
		settled = true;
	});
	// A turn omp starts itself: what the user steers into it belongs to the request it continues.
	pi.on("agent_start", (_event, ctx) => { if (ctx.agent.kind === "main") settled = false; });
	// A steered message starts no turn of its own, so only this event shows it. The host's own commands are not the user's words.
	pi.on("input", (event, ctx) => {
		if (ctx.agent.kind !== "main" || settled || /^\s*\/pomp-/.test(event.text)) return;
		added = typedText(event.text);
		request = `${request}\n${added}`;
	});
	pi.on("before_agent_start", async (event, ctx) => {
		if (ctx.agent.kind !== "main") return;
		// Each message on its own: POMP's attachment list is recognized only at the start of one.
		const typed = typedText(event.prompt);
		if (settled) request = typed;
		else if (typed !== added) request = `${request}\n${typed}`;
		added = undefined;
		settled = false;
		// The host's workers replace `task`: with it switched off, or not listed by the conversation's role, they stay off too.
		const active = enabledTools(pi);
		const ultraOn = !teamRound && !!ultra && matchesMode(ultra, ctx) && (!active || active.has("task"));
		const hosted = await syncHostTools(pi, ULTRA_HOST_TOOLS, ultraOn, planCardNeeded());
		hostDelegation = hosted && ultraOn;
		const sections = event.systemPrompt.filter(part => !part.startsWith(DELEGATION_MARKER));
		if (hosted && ultraOn) return { systemPrompt: [...sections, ultraGuidance(ultra!)] };
		if (active?.has("task")) return { systemPrompt: [...sections, DELEGATION_GUIDANCE] };
	});
	pi.on("tool_call", (event, ctx) => {
		if (ctx.agent.kind !== "main" || !hostDelegation || teamRound) return;
		const input = event.input as { agent?: unknown; tasks?: unknown; path?: unknown };
		if (event.toolName === "task") {
			const items = (Array.isArray(input.tasks) ? input.tasks : [input]) as ({ agent?: unknown } | null)[];
			if (items.length > 0 && items.every(item => named(item?.agent, ctx))) return;
		} else {
			const target = event.toolName === "write" && typeof input.path === "string" ? AGENT_MESSAGE.exec(input.path)?.[1] : undefined;
			if (!target || named(target, ctx)) return;
		}
		return { block: true, reason: SLOTS_ONLY };
	});
	pi.on("before_subagent_spawn", (event, ctx) => {
		if (hostDelegation && !teamRound && !named(event.agent, ctx)) return { block: true, reason: SLOTS_ONLY };
	});
	pi.on("agent_end", (event, ctx) => {
		if (ctx.agent.kind !== "main" || event.willContinue) return;
		teamRound = false;
		settled = true;
	});
	pi.on("session_shutdown", () => { unsubscribeTeam(); unsubscribeTeamFailed(); });
}
