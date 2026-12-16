import type { ExtensionAPI } from "@oh-my-pi/pi-coding-agent";
import networkGuard from "./network.ts";

/** Loaded explicitly in a private rpc-ui process, never in the chat package manifest. */
export default function nativeWorker(pi: ExtensionAPI): void {
	if (process.env.POMP_NATIVE_WORKER !== "1") return;
	networkGuard(pi);
	let admitted = false;
	let allowed: Set<string> | undefined;
	// Selection controls presentation. Recheck on execution too: the engine can add tools
	// after startup (e.g. an MCP server connecting, or a tool the engine pins itself).
	pi.on("tool_call", event => {
		if (!admitted || event.toolName === "task" || (allowed && !allowed.has(event.toolName)))
			return { block: true, reason: "This tool is not available to this POMP worker." };
	});
	pi.registerCommand("pomp-native-worker", {
		description: "Apply the POMP worker's tool selection before its first prompt",
		handler: async (args, ctx) => {
			if (admitted || !ctx.isIdle()) return;
			const request = JSON.parse(Buffer.from(args.trim(), "base64").toString("utf8"));
			if (!/^[a-f0-9]{32}$/.test(request.id)) return;
			if (request.alias) {
				const model = ctx.models.resolve(request.alias);
				if (!model || model.provider !== ctx.model?.provider || model.id !== ctx.model?.id) return;
			}
			if (request.tools !== undefined) {
				if (!Array.isArray(request.tools) || request.tools.some((t: unknown) => typeof t !== "string")) return;
				const known = new Set(pi.getAllTools().map(t => t.name));
				allowed = new Set<string>(request.tools.filter((name: string) => name !== "task" && known.has(name)));
				await pi.setActiveTools([...allowed]);
			}
			admitted = true;
			ctx.ui.notify("pomp-native-worker:" + request.id, "info");
		},
	});
}
