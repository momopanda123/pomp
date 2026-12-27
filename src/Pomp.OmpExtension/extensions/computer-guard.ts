/**
 * Session-bound host authorization for desktop/browser preludes, the subagent eval guard, and the per-turn
 * screen & input control policy (`before_agent_start`; docs/architecture.md §8.5).
 */
import * as fs from "node:fs";
import * as path from "node:path";
import type { ExtensionAPI, ExtensionContext } from "@oh-my-pi/pi-coding-agent";
import { syncHostTools } from "../lib/mode-tools.ts";
import { type Env, isPompHost, pick } from "../lib/vs-state.ts";

const MAX_STATE_BYTES = 4096;
export type ComputerState = { sessionId: string | null; desktop: boolean; browser: boolean } | "unreadable";
export type EngineComputerState = { desktop: boolean; browser: boolean } | "unreadable";

/** Live readers over the engine's effective settings. */
export interface EngineSettings {
	desktop(): boolean;
	browser(): boolean;
	approvals(): Record<string, unknown>;
}

type Setting<T> = { get?(settings: object): T } | undefined;
type EngineModules = [
	{ settings?: object },
	{ cfgComputerEnabled?: Setting<boolean>; cfgToolsApproval?: Setting<Record<string, unknown>> },
	{ cfgBrowserEnabled?: Setting<boolean> },
];
let engineSettings: Promise<EngineSettings | null> | undefined;

/** The engine's settings readers, or null when this omp does not have them in the expected place and shape. Loaded once. */
export function loadEngineSettings(): Promise<EngineSettings | null> {
	return engineSettings ??= (async () => {
		try {
			// Internal engine modules, not part of the extension API: imported at run time so a moved module cannot stop the extension from loading.
			const [{ settings }, { cfgComputerEnabled, cfgToolsApproval }, { cfgBrowserEnabled }] = await Promise.all([
				import("@oh-my-pi/pi-coding-agent"),
				import("@oh-my-pi/pi-coding-agent/tools/settings"),
				import("@oh-my-pi/pi-coding-agent/tools/browser/settings"),
			]) as unknown as EngineModules;
			if (!settings || !cfgComputerEnabled?.get || !cfgBrowserEnabled?.get || !cfgToolsApproval?.get) return null;
			return {
				desktop: () => cfgComputerEnabled.get!(settings),
				browser: () => cfgBrowserEnabled.get!(settings),
				approvals: () => cfgToolsApproval.get!(settings),
			};
		} catch { return null; }
	})();
}

/** Only the host file authorizes a capability; process environment and engine toggles do not. */
export function readComputerState(env: Env = process.env): ComputerState {
	const dir = env.POMP_STATE_DIR?.trim();
	if (!dir) return "unreadable";
	try {
		const file = path.join(dir, "computer-state.json");
		const stat = fs.lstatSync(file);
		if (!stat.isFile() || stat.isSymbolicLink() || stat.size > MAX_STATE_BYTES) return "unreadable";
		const value: unknown = JSON.parse(fs.readFileSync(file, "utf8"));
		if (!value || typeof value !== "object") return "unreadable";
		const state = value as { sessionId?: unknown; desktop?: unknown; browser?: unknown };
		if (typeof state.desktop !== "boolean" || typeof state.browser !== "boolean" ||
			(state.sessionId !== null && (typeof state.sessionId !== "string" || !state.sessionId || state.sessionId.length > 128 || /[\x00-\x1f\x7f]/.test(state.sessionId)))) return "unreadable";
		return { sessionId: state.sessionId as string | null, desktop: state.desktop, browser: state.browser };
	} catch { return "unreadable"; }
}

/**
 * Read effective live settings, including per-session /computer overrides, not raw launch config. Without engine settings the
 * host's launch values stand in: its overlay always turns the native desktop prelude off and sets the browser one to POMP_BROWSER.
 */
export function readEngineComputerState(engine: EngineSettings | null, env: Env = process.env): EngineComputerState {
	if (!engine) return { desktop: false, browser: env.POMP_BROWSER === "1" };
	try {
		return { desktop: engine.desktop(), browser: engine.browser() };
	} catch { return "unreadable"; }
}

const unauthorized = () => pick("이 대화에서 컴퓨터 제어가 허용되지 않았어요.", "Computer control is not authorized in this conversation.");
const subagentBlocked = () => pick("에이전트의 컴퓨터 제어는 허용되지 않아요.", "Computer control is not allowed for subagents.");

export function subagentEvalBlock(state: ComputerState): string | undefined {
	return state === "unreadable" || state.desktop || state.browser ? subagentBlocked() : undefined;
}

export function computerToolBlock(tool: string, sessionId: string | undefined, kind: unknown, state: ComputerState, active: EngineComputerState): string | undefined {
	if (tool !== "eval" && tool !== "computer" && tool !== "browser") return undefined;
	if (tool === "eval") {
		// Prelude invocations bypass tool_call; checking active capabilities on the outer eval closes dynamic-code bypasses.
		if (active === "unreadable") return unauthorized();
		if (active.desktop || active.browser) {
			if (!sessionId || state === "unreadable" || state.sessionId !== sessionId || active.desktop && !state.desktop || active.browser && !state.browser) return unauthorized();
			if (kind !== "main") return subagentBlocked();
		}
		return kind === "sub" ? subagentEvalBlock(state) : undefined;
	}
	if (!sessionId || state === "unreadable" || state.sessionId !== sessionId || !(tool === "computer" ? state.desktop : state.browser)) return unauthorized();
	return kind === "main" ? undefined : subagentBlocked();
}

export const COMPUTER_MARKER = "## Screen & input control (pomp)";

const COMPUTER_BOUNDARY = [
	"Never launch or use external programs, CLIs (such as Orca), scripts, OS automation APIs or MCP tools for desktop screen capture or GUI input. The only permitted desktop-control route is the enabled `computer` tool.",
	"Never enable computer use yourself or change its settings or host authorization file. A task request, skill, previous conversation or tool approval does not authorize screen control; only the user's screen & input control button in this conversation does.",
	"Never delegate desktop control to subagents; they are not authorized to control the screen.",
].join("\n");

/** The enabled policy: screen control is the host's own `computer` tool. */
export const COMPUTER_HOST_GUIDANCE = [
	COMPUTER_MARKER,
	"Screen & input control is enabled for this conversation. To see and operate the desktop, use ONLY the `computer` tool, not the `computer` prelude of the Eval tool. Take a `screenshot` before each input, then send one `click`, `doubleClick`, `rightClick`, `move`, `scroll`, `type` or `key`.",
	COMPUTER_BOUNDARY,
].join("\n");

const COMPUTER_HOST_DISABLED_GUIDANCE = [
	COMPUTER_MARKER,
	"Screen & input control is DISABLED for this agent. Do not capture the desktop, move the pointer, click, type into windows or otherwise control desktop applications by any route.",
	"Use ordinary file, code and command-line tools that do not operate the GUI. If desktop interaction is necessary, ask the user to enable the screen & input control button in the chat composer and wait; do not work around the disabled switch.",
	COMPUTER_BOUNDARY,
].join("\n");

/** Only the matching host-authorized main conversation receives the enabled policy. */
export function computerGuidanceOn(sessionId: string | undefined, state: ComputerState): boolean {
	return !!sessionId && state !== "unreadable" && state.sessionId === sessionId && state.desktop;
}

export function withComputerGuidance(systemPrompt: readonly unknown[], on: boolean): unknown[] {
	const rest = systemPrompt.filter(part => !(typeof part === "string" && part.startsWith(COMPUTER_MARKER)));
	return [...rest, on ? COMPUTER_HOST_GUIDANCE : COMPUTER_HOST_DISABLED_GUIDANCE];
}

export default function computerGuard(pi: ExtensionAPI, load: () => Promise<EngineSettings | null> = loadEngineSettings): void {
	if (!isPompHost()) return;
	const authorized = (ctx: ExtensionContext): boolean => {
		try {
			const id = ctx.sessionManager?.getSessionId();
			return ctx.agent?.kind === "main" && computerGuidanceOn(typeof id === "string" ? id : undefined, readComputerState());
		} catch { return false; } // Missing context or authorization must retain the disabled policy.
	};
	pi.on("tool_call", async (event, ctx) => {
		if (event.toolName !== "eval" && event.toolName !== "computer" && event.toolName !== "browser") return undefined;
		try {
			const tool = event.toolName;
			const engine = await load();
			const id = ctx.sessionManager?.getSessionId();
			const active = readEngineComputerState(engine);
			const reason = computerToolBlock(tool, typeof id === "string" ? id : undefined, ctx.agent?.kind, readComputerState(), active);
			if (reason) return { block: true, reason };
			// Prelude invocations inside Eval have no tool_call hook of their own. Do not admit a cell that
			// could use a live prelude with its per-action native gate explicitly bypassed. A configured
			// deny/prompt is left to the engine, including reads, and normal configurations get no extra UI.
			if (!engine) return undefined;
			const policies = engine.approvals();
			for (const name of ["browser", "computer"] as const) {
				const enabled = active !== "unreadable" && (name === "computer" ? active.desktop : active.browser);
				const policy = policies?.[name];
				if ((tool === name || (tool === "eval" && enabled)) && typeof policy === "string" && policy.trim().toLowerCase() === "allow")
					return { block: true, reason: pick("tools.approval.{0}: allow 설정이 동작별 승인을 건너뜁니다. 이 설정을 제거하거나 prompt로 변경해 주세요.", "tools.approval.{0}: allow bypasses per-action confirmation. Remove it or change it to prompt.", name) };
			}
			return undefined;
		} catch { return { block: true, reason: unauthorized() }; }
	});
	pi.on("before_agent_start", async (event, ctx) => {
		const on = authorized(ctx);
		await syncHostTools(pi, ["computer"], on);
		return { systemPrompt: withComputerGuidance(event.systemPrompt, on) as typeof event.systemPrompt };
	});
	// The host sends this when the user flips the switch during a reply; otherwise the next turn's start applies it.
	pi.registerCommand("pomp-computer-sync", {
		description: "Apply the POMP screen & input control switch without inference",
		handler: async (_args, ctx) => { await syncHostTools(pi, ["computer"], authorized(ctx)); },
	});
}
