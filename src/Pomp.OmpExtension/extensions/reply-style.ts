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
import { isPompHost } from "../lib/vs-state.ts";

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

/** True when the engine lists the skill in the system prompt's `<skills>` block (a switched-off skill is not listed). */
export function styleSkillListed(systemPrompt: readonly string[], name: string): boolean {
	return systemPrompt.some(part => {
		for (const block of part.matchAll(/^<skills>\r?$\n([\s\S]*?)^<\/skills>\r?$/gm)) {
			if (block[1].split(/\r?\n/).some(line => line.startsWith(`- ${name}: `) || line === `<skill name="${name}">`)) return true;
		}
		return false;
	});
}

/** The skill's instructions without the frontmatter, or "" when no readable file is found. */
function styleInstructions(file: string): string {
	try {
		const stat = fs.lstatSync(file);
		if (!stat.isFile() || stat.size > MAX_BYTES) return "";
		return fs.readFileSync(file, "utf8").replace(/^\uFEFF/, "").replace(/\r\n/g, "\n").replace(/^---\n[\s\S]*?\n---(?:\n|$)/, "").trim();
	} catch {
		return "";
	}
}

/** The system prompt with the instructions of every style skill that is on, each under its own heading, after everything else. */
function withStyles(systemPrompt: readonly string[], pi: ExtensionAPI, subagent: boolean): string[] {
	const base = systemPrompt.filter(part => !STYLE_SKILLS.some(skill => part.startsWith(skill.marker + "\n")));
	if (subagent) return base;
	const next = [...base];
	const commands = pi.getCommands();
	for (const skill of STYLE_SKILLS) {
		if (!styleSkillListed(base, skill.name)) continue;
		const command = commands.find(c => c.source === "skill" && c.name === `skill:${skill.name}`);
		// Slash commands can be disabled independently. Never substitute a guessed file for the engine's winner.
		const body = command?.path ? styleInstructions(command.path) : "";
		next.push(`${skill.marker}\n${skill.when}\n\n${body || `Read skill://${skill.name} for its instructions.`}`);
	}
	return next;
}

export default function replyStyle(pi: ExtensionAPI): void {
	if (!isPompHost()) return;
	pi.on("before_agent_start", (event, ctx) => {
		try {
			const next = withStyles(event.systemPrompt, pi, ctx.agent?.kind === "sub");
			if (next.length === event.systemPrompt.length && next.every((part, index) => part === event.systemPrompt[index])) return undefined;
			return { systemPrompt: next };
		} catch {
			return undefined;
		}
	});
}
