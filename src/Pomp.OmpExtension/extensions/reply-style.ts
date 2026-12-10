/**
 * pomp reply styles (omp extension module, `before_agent_start`; docs/screen-guide.md, "채팅 답변 서식" and "유창한 한국어").
 *
 * The built-in `chat-style` and `fluent-korean` skills are rules for every reply, not tasks the model would match by their
 * description, so the model rarely reads them on its own. While such a skill is on (it is in the engine's skill list in the system
 * prompt; switching it off in Tools > Skills takes it out), its instructions are appended to the MAIN agent's system prompt. A user's
 * own `.pomp/skills/<name>/SKILL.md` (project first, then home) wins over the built-in one, as it does in the skill list.
 * The text changes only when a skill is switched or edited, so it does not disturb prompt caching between turns.
 */
import type { ExtensionAPI } from "@oh-my-pi/pi-coding-agent";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { isPompHost, readVsState } from "../lib/vs-state.ts";

/** A built-in skill that is a rule for every reply: the heading its instructions go under, and when they apply. */
export interface StyleSkill {
	name: string;
	marker: string;
	when: string;
}

export const STYLE_SKILLS: readonly StyleSkill[] = [
	{ name: "chat-style", marker: "## POMP chat reply style (pomp)", when: "Follow it in every reply." },
	{ name: "fluent-korean", marker: "## Fluent Korean (pomp)", when: "Follow it whenever you write Korean." },
];
const MAX_BYTES = 32768;
const BUILTIN = path.join(path.dirname(fileURLToPath(import.meta.url)), "..", "catalog", "skills");

/** True when the engine lists the skill in the system prompt's `<skills>` block (a switched-off skill is not listed). */
export function styleSkillListed(systemPrompt: readonly string[], name: string): boolean {
	const line = new RegExp(`^- ${name}: `, "m");
	return systemPrompt.some(part => typeof part === "string" && part.includes("<skills>") && line.test(part));
}

/** The skill's instructions without the frontmatter, or "" when no readable file is found. */
export function styleInstructions(name: string, root: string, home = os.homedir()): string {
	for (const file of [path.join(root, ".pomp", "skills", name, "SKILL.md"), path.join(home, ".pomp", "skills", name, "SKILL.md"), path.join(BUILTIN, name, "SKILL.md")]) {
		try {
			const stat = fs.lstatSync(file);
			if (!stat.isFile() || stat.size > MAX_BYTES) continue;
			const text = fs.readFileSync(file, "utf8").replace(/^\uFEFF/, "").replace(/\r\n/g, "\n");
			const body = text.replace(/^---\n[\s\S]*?\n---(?:\n|$)/, "").trim();
			if (body) return body;
		} catch {
			// Missing or unreadable: try the next one.
		}
	}
	return "";
}

/** The system prompt with the instructions of every style skill that is on, each under its own heading, after everything else. */
export function withStyles(systemPrompt: readonly string[], root: string, home = os.homedir()): string[] {
	const others = systemPrompt.filter(part => !(typeof part === "string" && STYLE_SKILLS.some(skill => part.startsWith(skill.marker))));
	const next = [...others];
	for (const skill of STYLE_SKILLS) {
		const body = styleSkillListed(others, skill.name) ? styleInstructions(skill.name, root, home) : "";
		if (body) next.push(`${skill.marker}\nThe user switched this style on in Tools > Skills (\`${skill.name}\`). ${skill.when}\n\n${body}`);
	}
	return next;
}

export default function replyStyle(pi: ExtensionAPI): void {
	if (!isPompHost()) return;
	pi.on("before_agent_start", (event, ctx) => {
		try {
			if (ctx?.agent?.kind === "sub") return undefined;
			const next = withStyles(event.systemPrompt, readVsState()?.solutionRoot ?? ctx.cwd);
			if (next.length === event.systemPrompt.length && next.every((part, index) => part === event.systemPrompt[index])) return undefined;
			return { systemPrompt: next };
		} catch {
			return undefined;
		}
	});
}
