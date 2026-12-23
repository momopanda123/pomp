/**
 * pomp delegation guidance (omp extension module, `before_agent_start`; docs/architecture.md §8.2 "팀 없이 일 나누기").
 *
 * Keep the main agent's delegation instructions stable within each mode. In Ultra, attribute only actual
 * task launches to the current run. Team membership, isolation and approval rules still apply.
 */
import type { ExtensionAPI } from "@oh-my-pi/pi-coding-agent";
import { enabledTools, isPompHost, readVsState } from "../lib/vs-state.ts";
import { antigravitySelector, resolveRole } from "../lib/agent-roles.ts";
import { matchesMode, watchMode, type PompMode } from "../lib/mode-tools.ts";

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

const ULTRA_GUIDANCE = `${DELEGATION_GUIDANCE}
- Ultra: automatically delegate useful independent work with the real \`task\` tool, without waiting for the user to propose a split. Follow user restrictions, team assignments, plan-only and edit approval rules first. Do not delegate trivial, tightly coupled or forbidden work.
- Use only roles advertised by \`task\` and respect their permissions. Use one parallel tasks batch where supported, otherwise issue separate calls together.
- Keep the critical path yourself. Continue useful local work while agents run, then use \`wait\` for outstanding results. Never claim an agent ran on a refusal or treat a launch as a completed result.`;

export default function delegation(pi: ExtensionAPI): void {
	if (!isPompHost()) return;
	let ultra: PompMode | undefined;
	const pending = new Set<string>();
	let delegated = false;
	let teamRound = false;
	const reset = () => {
		pending.clear();
		delegated = false;
		teamRound = false;
	};
	const unsubscribeTeam = pi.events.on("pomp:team-round", () => { teamRound = true; });
	watchMode(pi, mode => {
		if (mode?.mode !== "ultra" || mode.provider !== ultra?.provider || mode.model !== ultra?.model) reset();
		ultra = mode?.mode === "ultra" ? mode : undefined;
	});
	pi.on("before_agent_start", (event, ctx) => {
		if (ctx.agent.kind !== "main") return;
		const active = enabledTools(pi);
		if (!active?.has("task")) return;
		const enabled = !teamRound && ultra && matchesMode(ultra, ctx) && active.has("wait");
		const worker = enabled ? ultra?.ultraWorker : undefined;
		let guidance = enabled ? ULTRA_GUIDANCE : DELEGATION_GUIDANCE;
		if (enabled && ultra?.ultraWorkers && ultra.ultraWorkers.length > 1) {
			const routes = ultra.ultraWorkers.map(entry => entry.worker ?? "auto");
			guidance += `\n- POMP assigns Ultra workers in order, cycling through ${JSON.stringify(routes)}. Omit per-call model overrides. For agent slots use the specified role. Model slots keep the chosen role's permissions but use the selected model. For Antigravity ACP choose an unrestricted role and wait for its report.`;
		} else if (worker?.startsWith("agent:")) {
			guidance += `\n- The user requires agent "${worker.slice(6)}" for every delegated task. Set that agent explicitly. Omit per-call model overrides. Keep work outside its permissions with the parent.`;
		} else if (worker?.startsWith("model:antigravity-acp/")) {
			guidance += `\n- POMP routes every task to the user-selected Antigravity ACP model ${worker.slice(6)}. Choose an unrestricted role instead of a restricted scout or reviewer. Omit per-call model overrides. Each task is a complete, independent CLI job. Use \`wait\` for its report; workers cannot receive follow-up messages.`;
		} else if (worker?.startsWith("model:")) {
			guidance += `\n- POMP routes every task to the user-selected model ${worker.slice(6)}. Choose suitable roles but omit the per-call model. Do not substitute other models.`;
		}
		const sections = event.systemPrompt.filter(part => !part.startsWith(DELEGATION_MARKER));
		return { systemPrompt: [...sections, guidance] };
	});

	// A tool call can be denied, and even a returned background job may fail preflight.
	// Correlate the parent session's native task dispatch with the executor's actual start.
	pi.on("before_subagent_spawn", (event, ctx) => {
		if (!ultra || ctx.agent.kind !== "main" || !matchesMode(ultra, ctx) || event.invocationKind !== "task") return;
		const model = ultra.ultraWorker?.startsWith("model:") ? ultra.ultraWorker.slice(6) : undefined;
		if (model && antigravitySelector(model)) {
			if (process.env.POMP_ACP_WORKERS !== "1" || !model.startsWith("antigravity-acp/"))
				return { block: true, reason: "Select a supported Antigravity ACP worker in a local POMP session." };
			if (!teamRound) {
				const role = resolveRole(event.agent, readVsState()?.solutionRoot ?? process.env.POMP_SOLUTION_ROOT ?? ctx.cwd);
				if (!role)
					return { block: true, reason: `Unknown role "${event.agent}".` };
			}
		}
		if (teamRound) return;
		if (ultra.ultraWorker?.startsWith("agent:")) {
			const required = ultra.ultraWorker.slice(6);
			if (event.agent !== required) return { block: true, reason: `Ultra requires agent "${required}" for every task.` };
		}
		if (!delegated && event.parentToolCallId) pending.add(event.parentToolCallId);
	});
	const unsubscribe = pi.events.on("task:subagent:lifecycle", data => {
		const frame = data as { status?: string; parentToolCallId?: string } | undefined;
		if (frame?.status !== "started" || !frame.parentToolCallId || !pending.has(frame.parentToolCallId)) return;
		delegated = true;
		pending.clear();
		pi.events.emit("pomp:delegated", {});
	});
	pi.on("agent_end", (event, ctx) => {
		if (ctx.agent.kind === "main" && !event.willContinue) reset();
	});
	pi.on("session_shutdown", () => { unsubscribe(); unsubscribeTeam(); });
}
