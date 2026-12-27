import type { ToolResultEvent } from "@oh-my-pi/pi-coding-agent";

/** Previews a conversation leaves unresolved are bounded. */
const MAX_STAGED = 64;

function field(value: unknown, key: string): unknown {
	return value && typeof value === "object" ? Reflect.get(value, key) : undefined;
}

/**
 * The files of the edits `ast_edit` staged. omp stages one even for an exact path; the write is a later `resolve` call, which names no
 * file. Stacked previews resolve newest first (ToolChoiceQueue.peekPendingInvoker).
 */
export class StagedEdits {
	#files: string[][] = [];

	/** What the next `resolve` writes: the engine's matched files, not the glob it searched. */
	get next(): readonly string[] | undefined {
		return this.#files.at(-1);
	}

	/** Takes every `tool_result`; true when it applied or discarded a staged `ast_edit`. A failed apply has no details and leaves the preview pending. */
	observe(event: Pick<ToolResultEvent, "toolName" | "isError" | "details">): boolean {
		const matched = field(event.details, "files");
		if (event.toolName === "ast_edit" && !event.isError && field(event.details, "applied") === false
			&& Array.isArray(matched) && matched.length > 0 && Number(field(event.details, "totalReplacements")) > 0) {
			this.#files.push(matched.filter((file): file is string => typeof file === "string"));
			if (this.#files.length > MAX_STAGED) this.#files.shift();
		}
		const settled = (event.toolName === "resolve" || event.toolName === "reject") && field(event.details, "sourceToolName") === "ast_edit";
		if (settled) this.#files.pop();
		return settled;
	}

	clear(): void {
		this.#files = [];
	}
}
