import type { ExtensionAPI } from "@oh-my-pi/pi-coding-agent";
import networkGuard from "./network.ts";

/** Apply or discard the edit `ast_edit` staged. omp switches them on next to it, so a role does not list them. */
const AST_EDIT_FOLLOW_UPS = ["resolve", "reject"];
const WRITE_TOOLS = ["edit", "write", "ast_edit"];
/** The only `lsp` actions a worker without a write tool may run: everything else can change files (plan-guard.ts). */
const LSP_READ_ACTIONS = new Set(["diagnostics", "definition", "references", "symbols", "hover", "type_definition", "implementation"]);

/** How omp starts the name of every tool of an MCP server (the host's twin: PompSession.McpServerOf). */
function mcpPrefix(server: string): string {
	return `mcp__${server.toLowerCase().replace(/[^a-z0-9_]+/g, "_").replace(/_+/g, "_").replace(/^_|_$/g, "") || "server"}_`;
}

/** Loaded explicitly in a private rpc-ui process, never in the chat package manifest. */
export default function nativeWorker(pi: ExtensionAPI): void {
	if (process.env.POMP_NATIVE_WORKER !== "1") return;
	networkGuard(pi);
	let admitted = false;
	let allowed: Set<string> | undefined;
	let offServers: string[] = [];
	/** A tool of an MCP server the conversation switched off. The tool names its server; only without that does its own name decide. */
	function ofOffServer(tool: string): boolean {
		if (offServers.length === 0 || !tool.startsWith("mcp__")) return false;
		const server = pi.getAllTools().find(t => t.name === tool)?.mcpServerName;
		return server === undefined
			? offServers.some(off => tool.startsWith(mcpPrefix(off)))
			: offServers.some(off => off.toLowerCase() === server.toLowerCase());
	}
	// Selection controls presentation. Recheck on execution too: the engine can add tools
	// after startup (e.g. an MCP server connecting, or a tool the engine pins itself).
	pi.on("tool_call", event => {
		if (!admitted || event.toolName === "task" || (allowed && !allowed.has(event.toolName)) || ofOffServer(event.toolName))
			return { block: true, reason: "This tool is not available to this POMP worker." };
		const input: unknown = event.input;
		if (event.toolName === "lsp" && allowed && !WRITE_TOOLS.some(name => allowed!.has(name))) {
			const action = input && typeof input === "object" && "action" in input ? input.action : undefined;
			if (typeof action !== "string" || !LSP_READ_ACTIONS.has(action))
				return { block: true, reason: "This POMP worker is read-only: this `lsp` action can change files." };
		}
	});
	// eval's `agent()` and `workpool()` start subagents without a `task` call.
	pi.on("before_subagent_spawn", () => ({ block: true, reason: "A POMP worker does not delegate: do the assignment yourself." }));
	pi.registerCommand("pomp-native-worker", {
		description: "Apply the POMP worker's tool selection before its first prompt",
		handler: async (args, ctx) => {
			if (admitted || !ctx.isIdle()) return;
			let request;
			try { request = JSON.parse(Buffer.from(args.trim(), "base64").toString("utf8")); }
			catch { return; }
			if (!/^[a-f0-9]{32}$/.test(request?.id)) return;
			if (request.alias) {
				const model = ctx.models.resolve(request.alias);
				if (!model || model.provider !== ctx.model?.provider || model.id !== ctx.model?.id) return;
			}
			for (const list of [request.tools, request.offServers])
				if (list !== undefined && (!Array.isArray(list) || list.some((t: unknown) => typeof t !== "string"))) return;
			offServers = request.offServers ?? [];
			if (request.tools !== undefined) {
				const known = new Set(pi.getAllTools().map(t => t.name));
				// MCP discovery can finish after admission. Select only registered tools now, but keep the role's exact
				// MCP names for the execution check when omp registers them. An off server still wins in ofOffServer.
				allowed = new Set<string>(request.tools.filter((name: string) => name !== "task" && !AST_EDIT_FOLLOW_UPS.includes(name)
					&& (known.has(name) || name.startsWith("mcp__"))));
				await pi.setActiveTools([...allowed].filter(name => known.has(name)));
				if (allowed.has("ast_edit")) for (const name of AST_EDIT_FOLLOW_UPS) allowed.add(name);
			}
			admitted = true;
			ctx.ui.notify("pomp-native-worker:" + request.id, "info");
		},
	});
}
