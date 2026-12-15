/**
 * pomp Live for omp's own file tools (omp extension module, `tool_call` + `tool_result`).
 *
 * Before an engine write, hold any clean open documents (hidden confirm `pomp-disk-edit-hold`).
 * At its result send the original bytes and the resulting file hash on `pomp-disk-edit:`. The host
 * reconciles only that result and releases only that call's hold, including on failure. ast_edit
 * first previews; its actual write is the later `resolve` tool call, not the preview or its intervening turn_end.
 *
 * Main agent and subagents alike: the notice and the confirm go through the main conversation's UI channel (subagent tool events do
 * not reach the host, and a subagent's own UI does nothing). omp runs this module once per session, so that channel is kept at
 * module level, which the main session and the subagents on its thread share; subagents on a worker thread are not covered.
 * Fail-open: a `tool_call` handler that throws or runs out of time blocks the call, so every problem is
 * swallowed and the hold is waited for three seconds at most (omp pauses the handler budget during UI waits); files over 2 MiB,
 * directories and unreadable files are skipped.
 */
import fs from "node:fs";
import { createHash, randomUUID } from "node:crypto";
import path from "node:path";
import { fileURLToPath } from "node:url";
import type { ExtensionAPI } from "@oh-my-pi/pi-coding-agent";
import { validatePolicyRelativePath } from "../lib/policy-path.ts";
import { mutationTargets } from "../lib/tool-targets.ts";
import { isPompHost } from "../lib/vs-state.ts";

export const DISK_EDIT_PREFIX = "pomp-disk-edit:";
export const DISK_EDIT_HOLD_TITLE = "pomp-disk-edit-hold";
const HOLD_WAIT_MS = 3000;
const MAX_FILE_BYTES = 2 * 1024 * 1024;
const MAX_FILES = 20;
/** Calls between `tool_call` and `tool_result`; bounded so a call that never reports back cannot pile up. */
const MAX_PENDING = 64;

interface DiskEditFile { path: string; before: Buffer | null }

// The private worker runs without the chat package's guards. Never let a proposed target
// cause a read outside its project, including via a junction. Check both images separately.
function directWorkerFile(file: string): boolean {
	const root = process.env.POMP_SOLUTION_ROOT;
	if (!root || !path.isAbsolute(root)) return false;
	const relative = path.relative(root, file);
	if (path.isAbsolute(relative)) return false;
	validatePolicyRelativePath(relative);
	let current = root;
	for (const part of relative.split(path.sep)) {
		current = path.join(current, part);
		if (fs.lstatSync(current).isSymbolicLink()) return false;
	}
	return true;
}

function readImage(file: string): Buffer | null | undefined {
	try {
		if (process.env.POMP_NATIVE_WORKER === "1" && !directWorkerFile(file)) return undefined;
		const stat = fs.statSync(file);
		return stat.isFile() && stat.size <= MAX_FILE_BYTES ? fs.readFileSync(file) : undefined;
	} catch (error) {
		return field(error, "code") === "ENOENT" ? null : undefined;
	}
}

function localPath(target: string, cwd: string): string | undefined {
	if (!/^[a-z][a-z0-9+.-]*:\/\//i.test(target)) return path.resolve(cwd, target);
	return /^file:\/\//i.test(target) ? fileURLToPath(target) : undefined;
}

/** Exact local files only. AST previews supply the engine's matched files, not the glob it searched. */
function readBefore(targets: readonly string[], cwd: string): DiskEditFile[] {
	const seen = new Set<string>();
	const files: DiskEditFile[] = [];
	for (const target of targets) {
		const full = localPath(target, cwd);
		if (!full || seen.has(full.toLowerCase())) continue; // Visual Studio's Windows monikers are case-insensitive.
		seen.add(full.toLowerCase());
		const before = readImage(full);
		if (before === undefined) continue;
		files.push({ path: full, before });
		if (files.length === MAX_FILES) break;
	}
	return files;
}

/** One field of an event or context object, read through a type guard (omp's event shapes differ between versions). */
function field(value: unknown, key: string): unknown {
	if (!value || typeof value !== "object" || !(key in value)) return undefined;
	return Reflect.get(value, key);
}

/** The main conversation's UI, shared by every session of this module (a subagent session only has a UI that does nothing). */
let mainUi: ExtensionUi | undefined;

export default function liveEdits(pi: ExtensionAPI): void {
	if (!isPompHost()) return;
	const pending = new Map<string, { tool: string; hold: string; files: DiskEditFile[] }>();
	// omp stages ast_edit even for an exact path. Its real write is a later `resolve` tool call;
	// stacked previews resolve newest first (ToolChoiceQueue.peekPendingInvoker).
	const previews: string[][] = [];
	const rememberMainUi = (_event: unknown, ctx: unknown): undefined => {
		try {
			if (field(field(ctx, "agent"), "kind") !== "sub") {
				const ui = field(ctx, "ui");
				if (ui && typeof ui === "object") mainUi = ui as ExtensionUi;
			}
		} catch {
			// ignore
		}
		return undefined;
	};
	pi.on("session_start", rememberMainUi);
	pi.on("session_switch", rememberMainUi);

	pi.on("tool_call", async (event, ctx) => {
		try {
			if (field(field(ctx, "agent"), "kind") !== "sub") mainUi = ctx.ui;
			const id = field(event, "toolCallId");
			if (typeof id !== "string" || id.length > 256) return undefined;
			const targets = event.toolName === "resolve" ? previews.at(-1) : mutationTargets(event.toolName, event.input)?.files;
			if (!targets?.length) return undefined;
			const files = readBefore(targets, ctx.cwd);
			if (files.length === 0) return undefined;
			const holdId = randomUUID();
			pending.set(id, { tool: event.toolName, hold: holdId, files });
			while (pending.size > MAX_PENDING) {
				const oldest = pending.keys().next().value;
				if (oldest === undefined) break;
				const expired = pending.get(oldest)!;
				report(expired.hold, expired.files, true, mainUi ?? ctx.ui);
				pending.delete(oldest);
			}
			const existing = files.filter(file => file.before !== null).map(file => file.path);
			if (existing.length > 0) {
				const hold = (mainUi ?? ctx.ui).confirm(DISK_EDIT_HOLD_TITLE, Buffer.from(JSON.stringify({ id: holdId, paths: existing })).toString("base64"));
				await Promise.race([hold.catch(() => false), delay(HOLD_WAIT_MS)]);
			}
		} catch {
			// Live is a convenience: never block a tool call.
		}
		return undefined;
	});

	// Capture the result before returning to the engine. One file per notice bounds the frame;
	// raw bytes preserve the BOM and ANSI code page for the same decoder as the VS disk reader.
	const report = (id: string, files: DiskEditFile[], error: boolean, ui: ExtensionUi): void => {
		for (const file of files) {
			const after = error ? undefined : readImage(file.path);
			const afterHash = after && (file.before ? !after.equals(file.before) : after.length > 0)
				? createHash("sha256").update(after).digest("base64") : undefined;
			ui.notify(DISK_EDIT_PREFIX + JSON.stringify({ id, path: file.path, afterHash,
				before: afterHash ? file.before?.toString("base64") : undefined }), "info");
		}
	};

	pi.on("tool_result", (event, ctx) => {
		try {
			const id = field(event, "toolCallId");
			if (typeof id !== "string") return undefined;
			const details = field(event, "details");
			if (event.toolName === "ast_edit" && !event.isError && field(details, "applied") === false) {
				const matched = field(details, "files");
				if (Array.isArray(matched) && matched.length && Number(field(details, "totalReplacements")) > 0) {
					previews.push(matched.filter((p): p is string => typeof p === "string").slice(0, MAX_FILES));
					if (previews.length > MAX_PENDING) previews.shift();
				}
			}
			// `resolve`/`reject` results carry {action, reason, sourceToolName, label, sourceResultDetails}; a failed apply has no
			// details and leaves the preview pending.
			const resolving = event.toolName === "resolve";
			const ast = (resolving || event.toolName === "reject") && field(details, "sourceToolName") === "ast_edit";
			if (ast) previews.pop();
			const call = pending.get(id);
			if (!call || call.tool !== event.toolName) return undefined;
			pending.delete(id);
			const ui = mainUi ?? ctx.ui;
			if (resolving) {
				// A stale preview can report an error *and* files it really changed. Never
				// attribute a discarded/failed preview or a different tool's writes to AST.
				const applied = field(details, "sourceResultDetails");
				const matched = field(applied, "files");
				const paths = new Set(ast && field(applied, "applied") === true && Array.isArray(matched)
					? matched.filter((p): p is string => typeof p === "string").map(p => localPath(p, ctx.cwd)?.toLowerCase()) : []);
				const changed = call.files.filter(f => paths.has(f.path.toLowerCase()));
				const released = call.files.filter(f => !paths.has(f.path.toLowerCase()));
				if (changed.length) report(call.hold, changed, false, ui);
				if (released.length) report(call.hold, released, true, ui);
			} else report(call.hold, call.files, event.isError === true, ui);
		} catch {
			// ignore
		}
		return undefined;
	});

	// Lifecycle events run on a separate delivery queue from synchronous tool_call/tool_result hooks.
	// A late turn_end must not cancel the *next* turn's in-flight edit. Release only its denied calls.
	pi.on("turn_end", (event, ctx) => {
		for (const result of event.toolResults) {
			const call = pending.get(result.toolCallId);
			if (!result.isError || !call || call.tool !== result.toolName) continue;
			pending.delete(result.toolCallId);
			try { report(call.hold, call.files, true, mainUi ?? ctx.ui); } catch { /* host hold expires */ }
		}
	});
	const reset = (_event: unknown, ctx: { ui: ExtensionUi }): void => {
		for (const call of pending.values()) {
			try { report(call.hold, call.files, true, mainUi ?? ctx.ui); } catch { /* host hold expires */ }
		}
		pending.clear();
		previews.length = 0;
	};
	pi.on("session_switch", reset);
	pi.on("session_shutdown", reset);
}

function delay(ms: number): Promise<void> {
	const { promise, resolve } = Promise.withResolvers<void>();
	setTimeout(resolve, ms);
	return promise;
}

/** The two UI calls this module makes (the context's `ui` has more). */
interface ExtensionUi {
	notify(message: string, type?: "info" | "warning" | "error"): void;
	confirm(title: string, message: string): Promise<boolean>;
}
