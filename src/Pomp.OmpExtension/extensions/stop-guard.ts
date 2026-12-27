/**
 * pomp stop guard (omp extension module, `tool_call` + `tool_result`; docs/architecture.md §4 "중지와 파일 변경").
 *
 * omp notices a stop before a file tool starts and between two files, but not between reading a file and writing or deleting it (with a
 * language server formatting in between, that takes seconds). So the host is told every file before its tool may start (hidden confirm
 * `pomp-write-hold`) and when the tool is done (`pomp-write-done:`). On a stop the host locks the files of the calls still running
 * before it asks omp to abort, and refuses the calls that come after (EngineWriteHolds).
 *
 * The host loads this module in every chat, also with the rest of the package switched off (OmpExtensionArguments.ChatPolicies). A
 * private worker needs none of it: its process ends with the stop.
 */
import { randomUUID } from "node:crypto";
import type { ExtensionAPI, ExtensionContext } from "@oh-my-pi/pi-coding-agent";
import { hostUi } from "../lib/host-ui.ts";
import { StagedEdits } from "../lib/staged-edits.ts";
import { localPath, mutationTargets } from "../lib/tool-targets.ts";
import { isPompHost } from "../lib/vs-state.ts";

export const WRITE_HOLD_TITLE = "pomp-write-hold";
export const WRITE_DONE_PREFIX = "pomp-write-done:";
/** The host answers from its reader thread; a host that does not cannot stop this conversation either. */
const ANSWER_MS = 10_000;

// task can return a job id before its child even starts. Inherit the reply at session creation, not from whichever
// task/eval/wait happens to be running when a child writes. A nested worker inherits its parent's original reply.
interface Reply {
	active: boolean;
	stopped: boolean;
	childHolds: Set<string>;
}
const repliesKey = Symbol.for("pomp.stopGuard.replies");
const replies: Map<string, Reply> = ((globalThis as typeof globalThis & { [repliesKey]?: Map<string, Reply> })[repliesKey] ??= new Map());
const stopped = { block: true, reason: "The reply was stopped. No file was changed." };

export default function stopGuard(pi: ExtensionAPI): void {
	if (!isPompHost() || process.env.POMP_NATIVE_WORKER === "1") return;
	const staged = new StagedEdits();
	let reply: Reply | undefined;
	/** Calls between `tool_call` and their result, with the hold the host knows them by. */
	const running = new Map<string, { hold: string; parent?: string }>();

	function files(toolName: string, input: unknown, cwd: string): string[] {
		// ast_edit only stages; its scopes are no files.
		const targets = toolName === "resolve" ? staged.next : toolName === "ast_edit" ? undefined : mutationTargets(toolName, input);
		if (!targets) return [];
		const named = "files" in targets ? [...targets.files, ...targets.scopes] : targets;
		return [...new Set(named.map(target => localPath(target, cwd)).filter(file => file !== undefined))];
	}

	/** The call is over: the call itself, and what it dispatched and omp refused before it ran. */
	function done(id: string, ctx: ExtensionContext): void {
		for (const [call, { hold, parent }] of running) {
			if (call !== id && parent !== id) continue;
			running.delete(call);
			reply?.childHolds.delete(hold);
			hostUi(ctx).notify(WRITE_DONE_PREFIX + hold, "info");
		}
	}

	pi.on("session_start", (_event, ctx) => {
		hostUi(ctx);
		if (ctx.agent?.kind === "sub" && ctx.agent.parentId) {
			reply = replies.get(ctx.agent.parentId);
			if (reply) replies.set(ctx.agent.id, reply);
		}
	});
	pi.on("agent_start", (_event, ctx) => {
		if (ctx.agent?.kind !== "main" || reply) return;
		reply = { active: true, stopped: false, childHolds: new Set() };
		replies.set(ctx.agent.id, reply);
	});
	pi.on("agent_end", (event, ctx) => {
		if (ctx.agent?.kind !== "main" || !reply || event.willContinue) return;
		const last = event.messages.findLast(message => message.role === "assistant");
		reply.stopped = reply.stopped || (last?.role === "assistant" && last.stopReason === "aborted");
		reply.active = false;
		// After a normal end the workers can continue independently. A later stop must not lock their in-flight calls.
		if (!reply.stopped) for (const id of reply.childHolds) hostUi(ctx).notify("pomp-write-detach:" + id, "info");
		reply.childHolds.clear();
		// A stopped reply stays until the next one starts: a worker that starts late must inherit the stop.
		if (!reply.stopped) replies.delete(ctx.agent.id);
		reply = undefined;
	});

	pi.on("tool_call", async (event, ctx) => {
		let paths: string[];
		// permissions.ts refuses a call whose targets cannot be read.
		try { paths = files(event.toolName, event.input, ctx.cwd); } catch { return undefined; }
		if (paths.length === 0) return undefined;
		const owner = reply;
		if (owner?.stopped) return stopped;
		const ui = hostUi(ctx);
		const hold = randomUUID();
		running.set(event.toolCallId, { hold, parent: event.parentToolCallId });
		if (ctx.agent?.kind === "sub" && owner?.active) owner.childHolds.add(hold);
		const note = { id: hold, agent: ctx.agent?.id, reply: ctx.agent?.kind === "main" || owner?.active === true, paths };
		const { promise: silence, resolve } = Promise.withResolvers<undefined>();
		const timer = setTimeout(resolve, ANSWER_MS);
		const answer = await Promise.race([
			ui.confirm(WRITE_HOLD_TITLE, Buffer.from(JSON.stringify(note)).toString("base64")).catch(() => undefined),
			silence,
		]);
		clearTimeout(timer);
		if (answer === true && !owner?.stopped && running.get(event.toolCallId)?.hold === hold) return undefined;
		// The host refuses a main call only for a stop, which may end the reply without an aborted message.
		if (ctx.agent?.kind === "main" && answer === false && owner) owner.stopped = true;
		owner?.childHolds.delete(hold);
		running.delete(event.toolCallId);
		// A lost reply can leave a registration on the host. Never let a timeout grant a write without a hold.
		if (answer !== false) ui.notify(WRITE_DONE_PREFIX + hold, "info");
		return answer === undefined ? { block: true, reason: "POMP did not confirm file protection. No file was changed." } : stopped;
	});

	pi.on("tool_result", (event, ctx) => {
		staged.observe(event);
		done(event.toolCallId, ctx);
	});
	// A call that was refused or aborted before it ran has no tool_result. This event can arrive during the next turn: only its own calls end.
	pi.on("turn_end", (event, ctx) => {
		for (const result of event.toolResults) done(result.toolCallId, ctx);
	});
	const reset = (_event: unknown, ctx: ExtensionContext): void => {
		for (const id of [...running.keys()]) done(id, ctx);
		if (ctx.agent?.kind === "main") {
			if (reply) reply.stopped = true;
			// Also the stopped reply that `agent_end` left for late workers: the next session must not inherit it.
			replies.delete(ctx.agent.id);
		} else if (reply && ctx.agent && replies.get(ctx.agent.id) === reply) replies.delete(ctx.agent.id);
		reply = undefined;
		staged.clear();
	};
	pi.on("session_switch", reset);
	pi.on("session_clear", reset);
	pi.on("session_branch", reset);
	pi.on("session_shutdown", reset);
}
