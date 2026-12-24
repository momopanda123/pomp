/**
 * pomp-context (resident omp extension).
 *
 * Active only under the pomp Visual Studio host (`POMP_HOST=1`); otherwise it registers nothing.
 *  1. Appends a short "Visual Studio host" section to the main agent's system prompt. The text depends only on the guard
 *     mode and on the host tools this session can call (offered in `POMP_HOST_TOOLS` and enabled in the session), never
 *     names another, and is identical for identical tool sets (keeps the provider prompt-cache prefix stable).
 *  2. Announces the open solution to the model once per session, and again whenever the
 *     solution in `${POMP_STATE_DIR}/vs-state.json` changes (checked on each new prompt).
 *     The announcement is a hidden custom message; whether it was already sent is derived
 *     from the session history, so the handler stays stateless and safe to re-run.
 *  3. Places this request's project and user rules before reference knowledge in the main
 *     system prompt. Rule text is never appended to conversation history.
 *
 * Volatile data (active file, selection, dirty flags) is deliberately NOT injected here: the
 * host puts the editor summary into the prompt itself, and `get_editor_context` covers the rest.
 */
import path from "node:path";
import { acceptsNoArguments } from "../lib/status-command.ts";
import { loadRules, scanRules, RULE_MARKER } from "../lib/project-rules.ts";
import type { ExtensionAPI } from "@oh-my-pi/pi-coding-agent";
import {
	buildDirtyIndex,
	callableHostTools,
	isPompHost,
	offeredHostTools,
	pick,
	preEditMode,
	readVsState,
	type PreEditMode,
	type VsState,
} from "../lib/vs-state.ts";

/** Marker heading; also used to keep the system-prompt edit idempotent. */
export const GUIDANCE_MARKER = "## Visual Studio host (pomp)";

/**
 * Guidance text. A pure function of the guard mode and of the *set* of host tools the session can call (the order does not
 * matter), so the provider prompt-cache prefix stays valid. A tool is only named when it is in the set; with none (`POMP_HOST_TOOLS`
 * absent, or an agent conversation whose role lists no host tool) the text names none.
 */
export function guidance(mode: PreEditMode = "block", tools: ReadonlySet<string> = offeredHostTools()): string {
	const has = (name: string): boolean => tools.has(name);
	const bufferRead = has("read_buffer");
	const bufferEdit = bufferRead && has("edit_buffer_hashline");

	const unsaved = "- For ordinary changes to saved files, use the normal disk tools even if the file is open in Visual Studio. " +
		(bufferRead ? "If unsure about an open file, check it with `read_buffer`. " : "") +
		"Use `read` for a disk edit's anchors; editor-buffer tags are not disk tags. " +
		(mode === "block" ? "Disk edits to files with unsaved VS changes are blocked. " : "Never edit files with unsaved VS changes on disk. ") +
		(bufferEdit
			? "If VS reports unsaved changes on the target, use `read_buffer` and `edit_buffer_hashline` to preserve them; this edits the buffer without saving it. If that fails, ask the user to save that file."
			: "If the target has unsaved changes, ask the user to save that file before editing it. Never bypass this with shell commands.");

	const facts: string[] = [];
	if (has("run_terminal") && has("terminal_status")) facts.push("`run_terminal`: queue a noninteractive PowerShell process after explicit approval; prefer dedicated IDE tools for builds/tests. `terminal_status`: poll its bounded output and exit code. Queued/running is not completion; zero shell exit is not proof the requested task succeeded. Commands are not OS-sandboxed.");
	if (has("build_codebase_context")) facts.push("`build_codebase_context`: bounded folder/file/symbol outline and selected source excerpts for broad tasks. State omissions; character budget is not exact tokens. Read the target file before editing.");
	if (has("search_codebase")) facts.push("`search_codebase`: local symbol/BM25 search of live loaded source, including unsaved buffers. Cite returned path and line ranges; disclose coverage notices. Read the target file before editing.");
	if (has("get_editor_context")) facts.push("`get_editor_context`: active file, selection, open documents.");
	if (has("query_solution")) facts.push("`query_solution`: projects, files, references.");
	if (has("rename_project_file")) facts.push("`rename_project_file`: rename a project item with host approval; do not rename it on disk behind the project system.");
	if (has("remove_project_file")) facts.push("`remove_project_file`: remove a project item through the host approval flow; never substitute a permanent disk delete.");
	if (has("get_msbuild_properties")) facts.push("`get_msbuild_properties`: query evaluated project properties.");
	if (has("read_output_window")) facts.push("`read_output_window`: read Visual Studio Output panes.");
	if (has("manage_tests")) facts.push("`manage_tests`: discover or run tests through the host; both require approval because discovery can execute project code.");
	if (has("manage_git")) facts.push("`manage_git`: inspect repository state and request approved commit/push operations.");
	if (has("manage_breakpoints")) facts.push("`manage_breakpoints`: approved breakpoint changes, conditions (when true) and tracepoints.");
	if (has("control_debugger")) facts.push("`control_debugger`: approved debugger commands.");
	if (has("add_bookmark")) facts.push("`add_bookmark`: with approval, add a [POMP] bookmark only if the workspace line has no bookmark. Never change an existing bookmark.");
	if (has("read_error_list")) facts.push("`read_error_list`: current diagnostics.");
	if (has("build_solution")) facts.push("`build_solution`: build and verify after edits (prefer it to `dotnet build`/`msbuild` in bash).");
	const state = ["list_breakpoints", "get_debug_state", "list_bookmarks"].filter(has);
	if (state.length > 0) facts.push(`${state.map(name => `\`${name}\``).join(", ")}: debugger and bookmark state.`);

	const addFiles = has("add_project_file")
		? "Add files to projects with `add_project_file`"
		: "SDK-style projects pick up new source files automatically (just create the file), legacy projects list every file in the .csproj";
	const packages = has("manage_nuget")
		? "manage packages with `manage_nuget`"
		: "for package changes prefer `dotnet add package` (asks for approval) over hand-editing the project file";
	const projects = `- ${addFiles}; ${packages}; hand-edit .csproj/.sln/.slnx only when nothing else fits, in small edits. Skill \`vs-project\` covers project, MSBuild, NuGet, solution and VSIX details.`;

	const lines = [GUIDANCE_MARKER, "You run inside Visual Studio; editor state is live and can differ from disk.", unsaved];
	if (facts.length > 0) lines.push(`- ${facts.join(" ")}`);
	lines.push(projects);
	return lines.join("\n");
}

export const GUIDANCE = guidance("block");

/** customType of the hidden solution announcement (also the key used to detect what was already announced). */
export const SOLUTION_MESSAGE_TYPE = "pomp-solution";

interface SolutionDetails {
	solutionPath: string | null;
	solutionRoot: string | null;
}

function sameSolution(a: string | null, b: string | null): boolean {
	const key = (value: string | null): string | null => (value === null ? null : value.replace(/\//g, "\\").toLowerCase());
	return key(a) === key(b);
}

/** Newest solution announcement recorded on the current session branch, if any. */
function lastAnnouncement(branch: readonly unknown[]): SolutionDetails | undefined {
	for (let i = branch.length - 1; i >= 0; i--) {
		const entry = branch[i] as { type?: unknown; customType?: unknown; details?: unknown } | undefined;
		if (entry?.type !== "custom_message" || entry.customType !== SOLUTION_MESSAGE_TYPE) continue;
		const details = entry.details as Partial<SolutionDetails> | undefined;
		if (details && (typeof details.solutionPath === "string" || details.solutionPath === null)) {
			return { solutionPath: details.solutionPath, solutionRoot: details.solutionRoot ?? null };
		}
		return undefined; // malformed entry: announce again
	}
	return undefined;
}

export function solutionText(state: VsState, previous: SolutionDetails | undefined): string {
	const root = state.solutionRoot ? ` (root ${state.solutionRoot})` : "";
	if (state.solutionPath === null) {
		return previous
			? "Visual Studio closed its solution. Solution tools may fail until one is opened."
			: "Visual Studio has no solution open.";
	}
	if (!previous) return `Visual Studio solution: ${state.solutionPath}${root}.`;
	const was = previous.solutionPath ? `; was ${previous.solutionPath}` : "";
	return `Visual Studio solution changed: now ${state.solutionPath}${root}${was}. Earlier paths and solution query results may be stale.`;
}

/** What a typed /rules shows: the rule names this conversation uses and file diagnostics, never the instructions. */
export function rulesText(state: VsState | undefined, cwd: string, sessionId?: string): string {
	const selected = scanRules(state?.solutionRoot ?? cwd, undefined, sessionId);
	const lines = selected.enabled.map(({ file, mode }) =>
		`- ${path.parse(file).name} (${mode === "pinned" ? pick("고정", "pinned") : pick("자동", "auto")})`);
	const head = lines.length > 0 ? pick(`켜진 규칙 ${lines.length}개:`, `Enabled rules (${lines.length}):`) : pick("켜진 규칙이 없어요.", "No rules enabled.");
	return [head, ...lines, ...selected.diagnostics.map(diagnostic => `! ${diagnostic}`)].join("\n");
}

export default function pompContext(pi: ExtensionAPI): void {
	if (!isPompHost()) return;
	// Old conversations can still contain rule announcements. Never replay them as user messages.
	pi.on("context", event => {
		if (!event.messages.some(m => m.role === "custom" && m.customType === "pomp-rules")) return;
		return { messages: event.messages.filter(m => m.role !== "custom" || m.customType !== "pomp-rules") };
	});

	pi.on("before_agent_start", (event, ctx) => {
		const previous = event.systemPrompt;
		const systemPrompt = previous.filter(part => typeof part !== "string" || !part.startsWith(RULE_MARKER));
		const cleared = systemPrompt.length !== previous.length ? { systemPrompt } : undefined;
		if (ctx.agent?.kind === "sub") return cleared;
		try {
			const result: {
				systemPrompt?: string[];
				message?: { customType: string; content: string; display: boolean; details: unknown; attribution: "agent" };
			} = {};

			const state = readVsState();
			const rules = loadRules(state?.solutionRoot ?? ctx.cwd, undefined, ctx.sessionManager.getSessionId?.());
			for (const diagnostic of rules.diagnostics) pi.logger?.warn?.("pomp-rules", { diagnostic });
			if (!systemPrompt.some(part => typeof part === "string" && part.includes(GUIDANCE_MARKER))) {
				systemPrompt.push(guidance(preEditMode(), callableHostTools(pi)));
			}
			if (rules.text) {
				// role-memory normally appends knowledge after this hook. Also handle reversed hook order.
				const knowledge = systemPrompt.findIndex(part => typeof part === "string" && part.startsWith("<pomp_knowledge>"));
				systemPrompt.splice(knowledge < 0 ? systemPrompt.length : knowledge, 0, rules.text);
			}
			if (systemPrompt.length !== previous.length || systemPrompt.some((part, i) => part !== previous[i])) result.systemPrompt = systemPrompt;
			const branch = ctx.sessionManager.getBranch();
			if (state) {
				const previous = lastAnnouncement(branch);
				const unchanged = previous !== undefined && sameSolution(previous.solutionPath, state.solutionPath);
				const nothingToSay = previous === undefined && state.solutionPath === null;
				if (!unchanged && !nothingToSay) {
					result.message = {
						customType: SOLUTION_MESSAGE_TYPE,
						content: solutionText(state, previous),
						display: false,
						details: { solutionPath: state.solutionPath, solutionRoot: state.solutionRoot },
						attribution: "agent",
					};
				}
			}
			return result.systemPrompt || result.message ? result : undefined;
		} catch (error) {
			try {
				pi.logger?.warn?.("pomp-context: before_agent_start failed", { error: String(error) });
			} catch {
				// ignore
			}
			return cleared;
		}
	});

	pi.registerCommand("pomp-rules", {
		description: "Show current project and user rules and their diagnostics",
		handler: async (args, ctx) => { if (acceptsNoArguments("rules", args, ctx)) ctx.ui.notify(rulesText(readVsState(), ctx.cwd, ctx.sessionManager?.getSessionId?.()), "info"); },
	});

	pi.registerCommand("pomp-context", {
		description: "Show pomp Visual Studio context status (host, solution, unsaved files)",
		handler: async (args, ctx) => {
			if (!acceptsNoArguments("vs-status", args, ctx)) return;
			const state = readVsState();
			const dirty = buildDirtyIndex(state, ctx.cwd).docs.length;
			const vs = process.env.POMP_VS_VERSION?.trim();
			const open = state?.openDocuments.length ?? 0;
			const offered = offeredHostTools().size;
			const callable = callableHostTools(pi).size;
			ctx.ui.notify(
				state
					? pick(
							`Visual Studio${vs ? ` ${vs}` : ""} 연결: 솔루션 ${state.solutionPath ?? "없음"}, 열린 문서 ${open}개, 저장 안 한 파일 ${dirty}개, 이 대화에서 쓸 수 있는 VS 도구 ${callable}/${offered}개`,
							`Visual Studio${vs ? ` ${vs}` : ""} connection: solution ${state.solutionPath ?? "none"}, ${open} open documents, ${dirty} unsaved files, ${callable} of ${offered} VS tools callable in this conversation`,
						)
					: pick("Visual Studio 상태를 읽지 못했어요.", "The Visual Studio state could not be read."),
				state ? "info" : "warning",
			);
		},
	});
}
