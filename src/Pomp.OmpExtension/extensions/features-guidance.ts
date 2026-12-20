/**
 * pomp feature guidance (omp extension module, `before_agent_start`; docs/screen-guide.md, "채팅 명령").
 *
 * Adds one section to the MAIN agent's system prompt: what POMP's own chat commands do (/plan, /goal) and Work >
 * Progress offers, and when to suggest them, so that a user who just asks in words ("plan this first", "keep working on this on your
 * own") gets the right feature; and where a skill the user asks for must be written so that Tools > Skills lists it.
 * The text is a pure function of the tools this session can call, so it does not disturb prompt caching while they stay the same.
 * It names command and knowledge tools only when the session can call
 * them (an agent conversation has its role's tools only), and never tells the model to continue on its own beyond what the user asked:
 * continuation is POMP's job and starts only from the user's confirmation.
 */
import type { ExtensionAPI } from "@oh-my-pi/pi-coding-agent";
import { enabledTools, isPompHost } from "../lib/vs-state.ts";

export const FEATURES_MARKER = "## POMP chat commands (pomp)";

/** The section for a session that can call `tools` (undefined: unknown, every tool is named). */
export function featuresText(tools: ReadonlySet<string> | undefined): string {
	const has = (name: string): boolean => tools === undefined || tools.has(name);
	return [
		FEATURES_MARKER,
		"The user starts these from the chat box. Suggest the one that fits when it would help; they cost model usage or change the course of the work, so the user decides.",
		"- /plan <task>: a plan-only turn. You may read, search, use the web and keep the todo list; nothing is edited and no command runs. The todo list appears as Workflow in Work > Progress, where the user edits it and runs it." +
			(has("enter_plan_only")
				? " If the user only asks for a plan (\"just plan it\", \"don't change anything yet\"), call `enter_plan_only` first, on its own, so the guard holds for this turn, then plan with the todo tool and stop."
				: ""),
		"- /goal <goal>: after the user confirms in a card, POMP starts work in this chat with the usual questions and permissions. Fresh todo progress with tasks left can trigger up to six follow-up runs, optionally within a token budget. " +
			(has("request_goal_run")
				? "When the user asks you to keep working on a larger goal on its own, call `request_goal_run` with the goal (and the budget if they named one), then end your reply; do not begin the goal's work yourself."
				: "When the user asks you to keep working on a larger goal on its own, suggest /goal; do not begin the goal's work yourself."),
		"- Work > Progress shows the Workflow for each connected conversation. Users can edit tasks and explicitly continue or stop the selected conversation; continuing during a run queues the request.",
		"",
		"POMP skills and MCP servers: natural-language requests from this chat can manage the same resources as Tools > Skills and Tools > MCP. Use the project scope unless the user explicitly wants all projects. Never edit the config/overlay directly or use a shell to bypass an unavailable tool, approval or trust decision.",
		has("manage_skills")
			? "- `manage_skills`: list skills, read, create, import a local skill with its companion files, edit, delete or change its switch. Get current metadata before changing an existing skill. Use the host's approval flow. After a change the command list catches up when the turn ends."
			: "- This role cannot manage skills directly. Use Tools > Skills.",
		has("manage_mcp")
			? "- `manage_mcp`: inspect, add, edit, enable, disable, delete or test a named MCP server and apply saved changes. Get the row and current hash first. Never ask the user to paste tokens or passwords in chat; use environment references or let the user enter secrets privately in Tools > MCP. Saving is not connecting. Report a queued test or restart as pending, not successful."
			: "- This role cannot manage MCP servers directly. Use Tools > MCP.",
		"",
		"POMP knowledge (Tools > Knowledge): selected knowledge arrives as reference material in `<pomp_knowledge>`. Never create, edit, move or delete any current or previous knowledge file directly, including `.pomp/knowledge/*.md`, `.pomp/knowledge.json`, versioned files, local selections and order, in the workspace or user home. Never bypass this with a shell or migrate old files yourself." +
			(has("manage_knowledge") ? " For user-requested changes use `manage_knowledge` with its approval flow. Read the full Markdown body before replacing it; if it changed, read it again. If names conflict, ask the user to choose the scope in Tools > Knowledge." : " For changes, direct the user to Tools > Knowledge.") +
			(has("propose_knowledge") ? " For a suggestion the user did not ask you to save, use `propose_knowledge`; the user decides whether to accept it." : ""),
	].join("\n");
}

export default function featuresGuidance(pi: ExtensionAPI): void {
	if (!isPompHost()) return;
	pi.on("before_agent_start", (event, ctx) => {
		try {
			if (ctx?.agent?.kind === "sub") return undefined;
			if (event.systemPrompt.some(part => typeof part === "string" && part.startsWith(FEATURES_MARKER))) return undefined;
			return { systemPrompt: [...event.systemPrompt, featuresText(enabledTools(pi))] };
		} catch {
			return undefined;
		}
	});
}
