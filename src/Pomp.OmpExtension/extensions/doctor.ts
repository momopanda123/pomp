import type { ExtensionAPI } from "@oh-my-pi/pi-coding-agent";
import { buildPromptAuditMessage, formatDoctorReport, parseDoctorArgs, scanDoctor } from "../lib/doctor.ts";
import { catalogResources, parseResource } from "../lib/project-resources.ts";
import { callableHostTools, isPompHost, offeredHostTools, pick, readVsState } from "../lib/vs-state.ts";
import { getActiveLocalServers } from "./local-models.ts";

export default function doctor(pi: ExtensionAPI): void {
	if (!isPompHost()) return;

	pi.registerCommand("pomp-doctor", {
		description: "Diagnose POMP setup, rules, skills, teams, and knowledge, or run prompt-audit [path]",
		handler: async (args, ctx) => {
			const parsed = parseDoctorArgs(args);
			if (parsed.mode === "usage") {
				ctx.ui.notify(
					pick(
						"사용법: /doctor 또는 /doctor prompt-audit [경로]",
						"Usage: /doctor or /doctor prompt-audit [path]",
					),
					"warning",
				);
				return;
			}

			const vsState = readVsState();
			const workspace = vsState?.solutionRoot ?? ctx.cwd;
			const model = ctx.model as { provider?: string; id?: string } | undefined;
			const modelSummary = model?.provider && model?.id ? `${model.provider}/${model.id}` : undefined;
			const callable = callableHostTools(pi);
			const offered = offeredHostTools();

			const activeLocalServers = getActiveLocalServers();
			const report = scanDoctor({
				workspace,
				vsState,
				modelSummary,
				localServersRaw: activeLocalServers.length > 0 ? JSON.stringify(activeLocalServers) : undefined,
				hostTools: { callable: callable.size, offered: offered.size },
				parsers: { catalogResources, parseResource },
				...(parsed.mode === "prompt-audit" && parsed.target ? { targetPath: parsed.target } : {}),
			});

			if (parsed.mode === "checkup") {
				const formatted = formatDoctorReport(report);
				ctx.ui.notify(formatted.text, formatted.level);
				return;
			}

			if (parsed.target && !report.targetScope) {
				const message = report.diagnostics[0]?.message ?? pick("대상 경로를 확인할 수 없어요.", "Could not resolve the target path.");
				ctx.ui.notify(message, "warning");
				return;
			}

			const hasAnything =
				report.files.length > 0
				|| report.teams.some(team => team.hasInstructions)
				|| report.knowledge.some(k => k.total > 0 || k.legacyPending);
			if (!hasAnything) {
				ctx.ui.notify(
					parsed.target
						? pick(`지정한 경로(${parsed.target})에서 감사할 지침 파일을 찾지 못했어요.`, `No auditable instruction files were found in ${parsed.target}.`)
						: pick("감사할 지침·규칙·스킬·지식 파일이 없어요.", "No instruction, rule, skill, or knowledge files were found to audit."),
					"warning",
				);
				return;
			}

			try {
				await pi.sendUserMessage(buildPromptAuditMessage(report, callable));
			} catch (error) {
				ctx.ui.notify(error instanceof Error ? error.message : String(error), "warning");
			}
		},
	});
}
