/**
 * pomp Live for omp's own file tools (omp extension module, `tool_call` + `tool_result`).
 *
 * Before an engine write, hold any clean open documents (hidden confirm `pomp-disk-edit-hold`).
 * At its result send the original bytes and the resulting file hash on `pomp-disk-edit:`. The host
 * reconciles only that result and releases only that call's hold, including on failure. ast_edit
 * first previews; its actual write is the later `resolve` tool call, not the preview or its intervening turn_end.
 *
 * Main agent and subagents alike: the notice and the confirm go through the main conversation's UI channel (subagent tool events do
 * not reach the host); subagents on a worker thread are not covered.
 * Fail-open: a `tool_call` handler that throws or runs out of time blocks the call, so every problem is
 * swallowed and the hold is waited for three seconds at most (omp pauses the handler budget during UI waits); files over 2 MiB,
 * directories and unreadable files are skipped.
 */
import fs from "node:fs";
import { createHash, randomUUID } from "node:crypto";
import path from "node:path";
import type { ExtensionAPI, ExtensionContext } from "@oh-my-pi/pi-coding-agent";
import { hostUi, type HostUi } from "../lib/host-ui.ts";
import { validatePolicyRelativePath } from "../lib/policy-path.ts";
import { StagedEdits } from "../lib/staged-edits.ts";
import { localPath, mutationTargets } from "../lib/tool-targets.ts";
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

export default function liveEdits(pi: ExtensionAPI): void {
	if (!isPompHost()) return;
	const pending = new Map<string, { tool: string; hold: string; files: DiskEditFile[] }>();
	const staged = new StagedEdits();
	pi.on("session_start", (_event, ctx) => { hostUi(ctx); });

	pi.on("tool_call", async (event, ctx) => {
		try {
			const ui = hostUi(ctx);
			const id = field(event, "toolCallId");
			if (typeof id !== "string" || id.length > 256) return undefined;
			const targets = event.toolName === "resolve" ? staged.next : mutationTargets(event.toolName, event.input)?.files;
			if (!targets?.length) return undefined;
			const files = readBefore(targets, ctx.cwd);
			if (files.length === 0) return undefined;
			const holdId = randomUUID();
			pending.set(id, { tool: event.toolName, hold: holdId, files });
			while (pending.size > MAX_PENDING) {
				const oldest = pending.keys().next().value;
				if (oldest === undefined) break;
				const expired = pending.get(oldest)!;
				report(expired.hold, expired.files, true, ui);
				pending.delete(oldest);
			}
			const existing = files.filter(file => file.before !== null).map(file => file.path);
			if (existing.length > 0) {
				const hold = ui.confirm(DISK_EDIT_HOLD_TITLE, Buffer.from(JSON.stringify({ id: holdId, paths: existing })).toString("base64"));
				const { promise: silence, resolve } = Promise.withResolvers<void>();
				const timer = setTimeout(resolve, HOLD_WAIT_MS);
				timer.unref?.();
				try { await Promise.race([hold.catch(() => false), silence]); }
				finally { clearTimeout(timer); }
			}
		} catch {
			// Live is a convenience: never block a tool call.
		}
		return undefined;
	});

	// Capture the result before returning to the engine. One file per notice bounds the frame;
	// raw bytes preserve the BOM and ANSI code page for the same decoder as the VS disk reader.
	const report = (id: string, files: DiskEditFile[], error: boolean, ui: HostUi): void => {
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
			const ast = staged.observe(event);
			const call = pending.get(id);
			if (!call || call.tool !== event.toolName) return undefined;
			pending.delete(id);
			const ui = hostUi(ctx);
			if (event.toolName === "resolve") {
				// A stale preview can report an error *and* files it really changed. Never
				// attribute a discarded/failed preview or a different tool's writes to AST.
				const applied = field(field(event, "details"), "sourceResultDetails");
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
			try { report(call.hold, call.files, true, hostUi(ctx)); } catch { /* host hold expires */ }
		}
	});
	const reset = (_event: unknown, ctx: ExtensionContext): void => {
		for (const call of pending.values()) {
			try { report(call.hold, call.files, true, hostUi(ctx)); } catch { /* host hold expires */ }
		}
		pending.clear();
		staged.clear();
	};
	pi.on("session_switch", reset);
	pi.on("session_shutdown", reset);
}

