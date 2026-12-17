/**
 * pomp local model servers (omp extension module).
 *
 * The account tab saves model servers the user runs (a name, its address, an optional key, the API format it speaks) and the
 * servers another PC shares (omp's auth gateway); the host starts omp with them in `POMP_LOCAL_MODELS`
 * (`[{ id, name, address, key?, api? }]`). Each becomes a provider under its saved id (`local-...`) whose models are the server's
 * model list, read when omp starts and again on `/pomp-local-models <request id>` (the host asks before it lists models), which
 * replaces the list with what the server lists now: a model the server dropped (another PC signed out of its provider) goes, a new
 * one comes. No omp model cache is involved.
 * `api` is one of omp's own format ids ({@link LOCAL_APIS}): OpenAI Chat Completions when absent, OpenAI Responses, or Anthropic
 * Messages. Requests go out in that format; which engine serves a Chat Completions server (vLLM, llama.cpp, ...) omp finds out itself.
 * An address given without `/v1` is tried as `<address>/models` and then `<address>/v1/models`. A server that does not answer keeps
 * the list it had (a first one is registered without models), so a later refresh can find them. omp runs this module again for
 * every subagent: those runs reuse what the server answered last and never ask it again.
 */
import * as dns from "node:dns/promises";
import * as net from "node:net";
import { getBundledModel } from "@oh-my-pi/pi-catalog/models";
import { DEFAULT_MODEL_PER_PROVIDER } from "@oh-my-pi/pi-catalog/provider-models";
import type { ExtensionAPI } from "@oh-my-pi/pi-coding-agent";
import { isPompHost } from "../lib/vs-state.ts";
import { disableQwenReasoningPayload } from "../lib/local-reasoning.ts";
export { disableQwenReasoningPayload };

/** The API formats a saved server can speak, as omp's `api` ids. The first is what a server saved without one speaks. */
export const LOCAL_APIS = ["openai-completions", "openai-responses", "anthropic-messages"] as const;
export type LocalApi = (typeof LOCAL_APIS)[number];

export interface LocalServer {
	id: string;
	name: string;
	address: string;
	key?: string;
	/** Absent: {@link LOCAL_APIS}' first. */
	api?: LocalApi;
}

export interface LocalModel {
	id: string;
	name: string;
	reasoning: boolean;
	/**
	 * Effort levels offered for this model: from POMP's gateway (`reasoning_efforts`), omp's catalog, the server's `/props`
	 * template or `/api/show` capabilities, or recognized reasoning model families.
	 */
	thinking?: { mode: "effort"; efforts: string[]; defaultLevel?: string };
	compat?: Record<string, unknown>;
	input: ("text" | "image")[];
	cost: { input: number; output: number; cacheRead: number; cacheWrite: number };
	contextWindow: number;
	maxTokens: number;
}

/** Optional metadata discovered from server endpoints (llama.cpp `/props`, Ollama `/api/show`) for a model row. */
export interface ServerModelHint {
	contextWindow?: number;
	vision?: boolean;
	reasoning?: {
		efforts: string[];
		defaultLevel?: string;
		compat?: Record<string, unknown>;
	};
}

/** What omp's own catalog knows about `provider/id`: whether it thinks, and its levels. */
export type CatalogLookup = (provider: string, id: string) => { reasoning?: boolean; thinking?: { efforts?: readonly string[]; defaultLevel?: string } } | undefined;

type FetchInit = { method?: string; headers: Record<string, string>; body?: string; signal: AbortSignal };
type Fetch = (url: string, init: FetchInit) => Promise<{ ok: boolean; status?: number; text(): Promise<string> }>;

const SERVER_ID = /^local-[a-z0-9-]{1,40}$/;
const REFRESH_REQUEST = /^([a-f0-9]{32})(?: (online|cached))?$/;
const FETCH_MS = 3000;
const PROBE_MS = 1500;
const CONNECT_PROBE_MS = 4000;
const WATCHDOG_INTERVAL_MS = 10_000;
const WATCHDOG_SILENCE_MS = 8_000;
const MAX_LIST_CHARS = 4_000_000;
const MAX_PROBE_CHARS = 2_000_000;
const MAX_OLLAMA_PROBES = 24;
const DEFAULT_CONTEXT = 128_000;
const DEFAULT_OUTPUT = 32_768;
const EFFORT_ORDER = ["minimal", "low", "medium", "high", "xhigh", "max"] as const;
/** The values the gateway's chat route takes as `reasoning_effort`. */
const EFFORTS: Record<string, true> = { minimal: true, low: true, medium: true, high: true, xhigh: true, max: true };
const NON_REASONING_ID = /(?:^|[-_/:.])(?:instruct|coder|embed|embedding|rerank|reranker|whisper|tts|stt|ocr|base|pt)(?:$|[-_/:.])/i;
/** omp needs a key for a provider with models; a server without one gets this placeholder (local servers ignore it). */
export const KEYLESS = "pomp-local-no-key";
/** The host reads the refresh answer from a notification with this prefix (PompSession.LocalModels.cs). */
export const REFRESH_RESULT_PREFIX = "pomp-local-models-result:";
/** The host reads startup/session local-server reachability from a notification with this prefix (PompSession.LocalModels.cs). */
export const STATUS_PREFIX = "pomp-local-models-status:";
/** The host turns an unreachable local server abort into a retryable connection_failed turn error (PompSession.LocalModels.cs). */
export const UNREACHABLE_PREFIX = "pomp-local-models-unreachable:";

export type LocalServerHealth = "online" | "offline";

export interface LocalServerStatus {
	id: string;
	address: string;
	status: LocalServerHealth;
	models: number;
	code?: string;
}

export type ReadModelsResult =
	| { ok: true; baseUrl: string; models: LocalModel[] }
	| { ok: false; code: string };

export type TcpProbeResult =
	| { ok: true; host: string; port: number }
	| { ok: false; host: string; port: number; code: string; detail: string };

/** True when an HTTP(S)/ALL proxy environment variable routes `address` through a proxy (not bypassed by NO_PROXY). */
export function usesProxy(address: string, env: Record<string, string | undefined> = process.env): boolean {
	let url: URL;
	try { url = new URL(address); } catch { return false; }
	const proxy = url.protocol === "https:"
		? (env.HTTPS_PROXY || env.https_proxy || env.ALL_PROXY || env.all_proxy)
		: url.protocol === "http:"
			? (env.HTTP_PROXY || env.http_proxy || env.ALL_PROXY || env.all_proxy)
			: undefined;
	if (!proxy || !proxy.trim()) return false;
	const noProxy = env.NO_PROXY || env.no_proxy || "";
	if (!noProxy.trim()) return true;
	const host = url.hostname.replace(/^\[|\]$/g, "").toLowerCase();
	const port = url.port || (url.protocol === "https:" ? "443" : "80");
	for (const rawEntry of noProxy.split(",")) {
		const entry = rawEntry.trim().toLowerCase();
		if (!entry) continue;
		if (entry === "*") return false;
		let entryHost = entry;
		let entryPort: string | undefined;
		if (entry.startsWith("[")) {
			const match = /^\[([^\]]+)\](?::(\d+))?$/.exec(entry);
			if (!match) continue;
			entryHost = match[1];
			entryPort = match[2];
		} else {
			const firstColon = entry.indexOf(":");
			if (firstColon >= 0 && firstColon === entry.lastIndexOf(":")) {
				entryHost = entry.slice(0, firstColon);
				entryPort = entry.slice(firstColon + 1);
			}
		}
		if (entryPort && entryPort !== port) continue;
		const bare = entryHost.replace(/^\./, "");
		if (!bare) continue;
		if (host === bare || host.endsWith(`.${bare}`)) return false;
	}
	return true;
}

/**
 * Fast non-intrusive TCP reachability probe for a direct model server URL.
 * Resolves all IPv4/IPv6 addresses for hostnames (so `localhost` listening on IPv4-only succeeds on Windows)
 * and immediately closes the socket on `connect` without sending HTTP bytes or claiming a server slot.
 */
export async function probeTcpReachable(address: string, timeoutMs = CONNECT_PROBE_MS): Promise<TcpProbeResult> {
	let url: URL;
	try { url = new URL(address); } catch {
		return { ok: false, host: "", port: 0, code: "ERR_INVALID_URL", detail: "Invalid server URL" };
	}
	const host = url.hostname.replace(/^\[|\]$/g, "");
	const port = url.port ? Number(url.port) : (url.protocol === "https:" ? 443 : 80);
	if (!host || !Number.isInteger(port) || port <= 0 || port > 65535) {
		return { ok: false, host, port: Number.isFinite(port) ? port : 0, code: "ERR_INVALID_URL", detail: "Invalid server address" };
	}

	const deadline = Date.now() + Math.max(250, timeoutMs);
	let targets: { address: string; family: number }[];
	const ipFamily = net.isIP(host);
	if (ipFamily !== 0) {
		targets = [{ address: host, family: ipFamily }];
	} else {
		let dnsTimer: ReturnType<typeof setTimeout> | undefined;
		try {
			const looked = await Promise.race([
				dns.lookup(host, { all: true }),
				new Promise<never>((_, reject) => {
					dnsTimer = setTimeout(() => reject(Object.assign(new Error("DNS lookup timed out"), { code: "TIMEOUT" })), Math.max(250, deadline - Date.now()));
					dnsTimer.unref?.();
				}),
			]);
			const seen = new Set<string>();
			targets = [];
			for (const entry of looked) {
				if (entry.address && !seen.has(entry.address)) {
					seen.add(entry.address);
					targets.push({ address: entry.address, family: entry.family });
					if (targets.length >= 6) break;
				}
			}
			if (targets.length === 0) {
				return { ok: false, host, port, code: "ENOTFOUND", detail: `Host not found: ${host}` };
			}
		} catch (error) {
			const err = error as NodeJS.ErrnoException;
			return { ok: false, host, port, code: err?.code || "ENOTFOUND", detail: err?.message || String(error) };
		} finally {
			if (dnsTimer) clearTimeout(dnsTimer);
		}
	}

	const remainingMs = Math.max(250, deadline - Date.now());
	return await new Promise<TcpProbeResult>(resolve => {
		let settled = false;
		let remaining = targets.length;
		let failureCode = "";
		let failureDetail = "";
		const sockets: net.Socket[] = [];

		const finish = (result: TcpProbeResult): void => {
			if (settled) return;
			settled = true;
			clearTimeout(timer);
			for (const sock of sockets) {
				sock.removeAllListeners();
				sock.destroy();
			}
			resolve(result);
		};

		const timer = setTimeout(() => {
			finish({ ok: false, host, port, code: failureCode || "TIMEOUT", detail: failureDetail || "Connection timed out" });
		}, remainingMs);
		timer.unref?.();

		for (const target of targets) {
			let sock: net.Socket;
			try {
				sock = net.createConnection({ host: target.address, port, family: target.family });
			} catch (error) {
				const err = error as NodeJS.ErrnoException;
				if (!failureCode) { failureCode = err?.code || "ECONNREFUSED"; failureDetail = err?.message || String(error); }
				if (--remaining === 0) finish({ ok: false, host, port, code: failureCode, detail: failureDetail });
				continue;
			}
			sockets.push(sock);
			sock.once("connect", () => finish({ ok: true, host, port }));
			sock.once("error", error => {
				const err = error as NodeJS.ErrnoException;
				const code = err?.code || "ECONNFAILED";
				// Prefer concrete transport errors over secondary failures when multiple families fail.
				if (!failureCode || (failureCode === "ECONNFAILED" && code !== "ECONNFAILED")) {
					failureCode = code;
					failureDetail = err?.message || String(error);
				}
				sock.destroy();
				if (--remaining === 0) finish({ ok: false, host, port, code: failureCode, detail: failureDetail });
			});
		}
	});
}

const bundledCatalog: CatalogLookup = (provider, id) => {
	try { return getBundledModel(provider, id) ?? undefined; } catch { return undefined; }
};

/** The servers of `POMP_LOCAL_MODELS`; anything malformed is left out. */
export function parseServers(raw: string | undefined): LocalServer[] {
	if (!raw) return [];
	let rows: unknown;
	try { rows = JSON.parse(raw); } catch { return []; }
	if (!Array.isArray(rows)) return [];
	const servers: LocalServer[] = [];
	const ids = new Set<string>();
	for (const row of rows) {
		if (!row || typeof row !== "object") continue;
		const { id, name, address, key, api } = row as Record<string, unknown>;
		if (typeof id !== "string" || !SERVER_ID.test(id) || ids.has(id) || typeof name !== "string" || typeof address !== "string") continue;
		// A format this module does not know would go out as the wrong one: such a server is left out, like any malformed row.
		const format = api === undefined ? LOCAL_APIS[0] : LOCAL_APIS.find(known => known === api);
		if (!format) continue;
		let url: URL;
		try { url = new URL(address); } catch { continue; }
		if (url.protocol !== "http:" && url.protocol !== "https:") continue;
		ids.add(id);
		servers.push({ id, name, address: address.replace(/\/+$/, ""), ...(typeof key === "string" && key ? { key } : {}), api: format });
	}
	return servers;
}

const isRecord = (value: unknown): value is Record<string, unknown> => !!value && typeof value === "object" && !Array.isArray(value);

const positive = (value: unknown): number | undefined => typeof value === "number" && Number.isSafeInteger(value) && value > 0 ? value : undefined;

const hasImageModality = (value: unknown): boolean => Array.isArray(value) && value.some(item => item === "image" || item === "vision");

/** The plain efforts of a list (other values and repeats left out), or undefined when it is not a list. */
const effortsOf = (value: unknown): string[] | undefined =>
	Array.isArray(value) ? [...new Set(value.filter((effort): effort is string => typeof effort === "string" && Object.hasOwn(EFFORTS, effort)))] : undefined;

const orderedEfforts = (values: Iterable<string>): string[] => {
	const set = new Set(values);
	return EFFORT_ORDER.filter(effort => set.has(effort));
};

/**
 * Extracts reasoning support and wire format from a llama.cpp/Strata Jinja chat template and its `chat_template_caps`.
 * Detects exact `reasoning_effort` allowlists (e.g. Qwen4's `('xhigh', 'high', 'low', 'off')`) as well as boolean `enable_thinking`
 * toggles so unsupported effort values are never sent to strict templates.
 */
export function reasoningFromTemplate(template: string | undefined, preserveThinking = false): ServerModelHint["reasoning"] {
	if (typeof template !== "string" || !template) {
		if (!preserveThinking) return undefined;
		return {
			efforts: ["low", "medium", "high"],
			defaultLevel: "medium",
			compat: { thinkingFormat: "openai", reasoningDisableMode: "omit" },
		};
	}
	const hasEnableThinking = /\benable_thinking\b/.test(template);
	const hasReasoningEffort = /\breasoning_effort\b/.test(template);
	if (!hasEnableThinking && !hasReasoningEffort) {
		if (!preserveThinking) return undefined;
		return {
			efforts: ["low", "medium", "high"],
			defaultLevel: "medium",
			compat: { thinkingFormat: "openai", reasoningDisableMode: "omit" },
		};
	}
	if (hasEnableThinking && !hasReasoningEffort) {
		return {
			efforts: ["high"],
			defaultLevel: "high",
			compat: {
				thinkingFormat: "qwen",
				qwenTemplateReasoningEffort: false,
				reasoningDisableMode: "qwen-enable-thinking-false",
				...(preserveThinking ? { qwenPreserveThinking: true } : {}),
			},
		};
	}
	const found = new Set<string>();
	for (const match of template.matchAll(/\breasoning_effort\s+(?:not\s+)?in\s*[(\[]([^)\]]+)[)\]]/g)) {
		for (const literal of match[1].matchAll(/['"]([a-z]+)['"]/g)) {
			if (Object.hasOwn(EFFORTS, literal[1])) found.add(literal[1]);
		}
	}
	if (found.size === 0) {
		for (const match of template.matchAll(/\breasoning_effort\s*==\s*['"]([a-z]+)['"]|['"]([a-z]+)['"]\s*==\s*reasoning_effort\b/g)) {
			const effort = match[1] ?? match[2];
			if (effort && Object.hasOwn(EFFORTS, effort)) found.add(effort);
		}
	}
	const efforts = found.size > 0 ? orderedEfforts(found) : ["low", "medium", "high"];
	if (hasEnableThinking) {
		return {
			efforts,
			defaultLevel: efforts.includes("high") ? "high" : efforts[efforts.length - 1],
			compat: {
				thinkingFormat: "qwen",
				qwenTemplateReasoningEffort: true,
				reasoningDisableMode: "qwen-enable-thinking-false",
				...(preserveThinking ? { qwenPreserveThinking: true } : {}),
			},
		};
	}
	return {
		efforts,
		defaultLevel: efforts.includes("medium") ? "medium" : efforts.includes("high") ? "high" : efforts[efforts.length - 1],
		compat: { thinkingFormat: "openai", reasoningDisableMode: "omit" },
	};
}

/** Fallback reasoning profile for well-known open-weight reasoning families when a server exposes no `/props` or explicit efforts. */
function reasoningFromFamily(id: string): ServerModelHint["reasoning"] {
	if (NON_REASONING_ID.test(id)) return undefined;
	if (/(?:^|[-_/:])qwen4(?:$|[-_/:.])/i.test(id)) {
		return {
			efforts: ["low", "high", "xhigh"],
			defaultLevel: "high",
			compat: {
				thinkingFormat: "qwen",
				qwenTemplateReasoningEffort: true,
				reasoningDisableMode: "qwen-enable-thinking-false",
				qwenPreserveThinking: true,
			},
		};
	}
	if (/(?:^|[-_/:])qwen3(?:\.[0-9]+)?(?:$|[-_/:])/i.test(id)) {
		return {
			efforts: ["high"],
			defaultLevel: "high",
			compat: {
				thinkingFormat: "qwen",
				qwenTemplateReasoningEffort: false,
				reasoningDisableMode: "qwen-enable-thinking-false",
			},
		};
	}
	if (/(?:^|[-_/:])(?:gpt-oss|deepseek-r1|qwq|kimi-k2\.5|minimax-m2|glm-4\.[5-9]|glm-5|thinking|reasoner)(?:$|[-_/:.])/i.test(id)) {
		return {
			efforts: ["low", "medium", "high"],
			defaultLevel: "medium",
			compat: { thinkingFormat: "openai", reasoningDisableMode: "omit" },
		};
	}
	return undefined;
}

/**
 * One row of an OpenAI-style `/models` list (`data[]`), or of a `models[]` list, as an omp model. Rows that describe themselves
 * (omp's auth gateway, Strata/llama.cpp, OpenRouter, Ollama) keep their context, output limit, vision and reasoning capabilities;
 * plain servers get safe defaults without falsely advertising reasoning.
 */
export function modelOf(row: unknown, catalog: CatalogLookup = bundledCatalog, hint?: ServerModelHint): LocalModel | null {
	if (!isRecord(row)) return null;
	const value = row;
	const id = [value.id, value.model, value.name].find((item): item is string => typeof item === "string" && item.trim().length > 0)?.trim();
	if (!id || id.length > 200) return null;
	const slash = id.indexOf("/");
	const gatewayRow = slash > 0 && value.owned_by === id.slice(0, slash);
	// The gateway lists all model kinds, but serves non-chat kinds on separate endpoints.
	if (gatewayRow && typeof value.kind === "string" && value.kind !== "chat") return null;
	const limit = isRecord(value.limit) ? value.limit : undefined;
	const meta = isRecord(value.meta) ? value.meta : undefined;
	const llamaswap = isRecord(meta?.llamaswap) ? meta.llamaswap : undefined;
	const arch = isRecord(value.architecture) ? value.architecture : undefined;
	const modalities = isRecord(value.modalities) ? value.modalities : undefined;
	const caps = value.capabilities;
	const capsObj = isRecord(caps) ? caps : undefined;
	const context =
		positive(value.max_model_len)
		?? positive(value.context_length)
		?? positive(value.context_window)
		?? positive(value.max_context_length)
		?? positive(limit?.context)
		?? positive(meta?.n_ctx)
		?? positive(hint?.contextWindow)
		?? DEFAULT_CONTEXT;
	const display = typeof value.display_name === "string" ? value.display_name.trim() : "";
	const name = display.length > 0 && display.length <= 200 ? display : id;
	const image =
		hasImageModality(value.input_modalities)
		|| hasImageModality(arch?.input_modalities)
		|| hasImageModality(modalities?.input)
		|| modalities?.vision === true
		|| capsObj?.vision === true
		|| (Array.isArray(caps) && caps.includes("vision"))
		|| value.vision === true
		|| value.supports_vision === true
		|| hint?.vision === true;
	const output =
		positive(value.max_output_tokens)
		?? positive(value.max_completion_tokens)
		?? positive(limit?.output)
		?? positive(llamaswap?.max_output_tokens)
		?? positive(value.max_tokens);
	const listed = effortsOf(value.reasoning_efforts);
	const rowEfforts = listed ?? effortsOf(isRecord(value.thinking) ? value.thinking.efforts : undefined) ?? effortsOf(value.supported_efforts);
	const known = listed === undefined && gatewayRow ? catalog(id.slice(0, slash), id.slice(slash + 1)) : undefined;
	const rowFlag =
		value.reasoning === true
		|| capsObj?.reasoning === true
		|| capsObj?.thinking === true
		|| (Array.isArray(caps) && (caps.includes("reasoning") || caps.includes("thinking")))
		|| (Array.isArray(value.supported_parameters) && value.supported_parameters.some(p => p === "reasoning" || p === "reasoning_effort" || p === "include_reasoning"));
	let thinks = false;
	let efforts: string[] = [];
	let defaultLevel: string | undefined;
	let compat: Record<string, unknown> | undefined;
	if (listed !== undefined) {
		thinks = listed.length > 0;
		efforts = listed;
	} else if (value.reasoning === false) {
		thinks = false;
	} else if (gatewayRow) {
		thinks = known?.reasoning === true || rowFlag;
		efforts = effortsOf(known?.thinking?.efforts) ?? [];
		defaultLevel = known?.thinking?.defaultLevel;
	} else if (rowEfforts !== undefined) {
		thinks = rowEfforts.length > 0;
		efforts = rowEfforts;
		compat = hint?.reasoning?.compat ?? reasoningFromFamily(id)?.compat;
		defaultLevel = hint?.reasoning?.defaultLevel;
	} else if (hint?.reasoning && hint.reasoning.efforts.length > 0) {
		thinks = true;
		efforts = hint.reasoning.efforts;
		defaultLevel = hint.reasoning.defaultLevel;
		compat = hint.reasoning.compat;
	} else {
		const family = reasoningFromFamily(id);
		if (family) {
			thinks = true;
			efforts = family.efforts;
			defaultLevel = family.defaultLevel;
			compat = family.compat;
		} else if (rowFlag) {
			thinks = true;
			efforts = ["low", "medium", "high"];
			defaultLevel = "medium";
			compat = { thinkingFormat: "openai", reasoningDisableMode: "omit" };
		}
	}
	return {
		id,
		name,
		reasoning: thinks,
		...(thinks && efforts.length > 0 ? { thinking: { mode: "effort" as const, efforts, ...(typeof defaultLevel === "string" ? { defaultLevel } : {}) } } : {}),
		...(compat ? { compat } : {}),
		input: image ? ["text", "image"] : ["text"],
		cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0 },
		contextWindow: context,
		maxTokens: Math.min(output ?? DEFAULT_OUTPUT, context),
	};
}

/** A model-list request's headers: the key as omp sends it to a custom endpoint, and the version an Anthropic-style server asks for. */
const listHeaders = (server: LocalServer): Record<string, string> => ({
	...(server.key ? { Authorization: `Bearer ${server.key}` } : {}),
	...(server.api === "anthropic-messages" ? { "anthropic-version": "2023-06-01" } : {}),
});

const rowId = (row: unknown): string | undefined => {
	if (!isRecord(row)) return undefined;
	return [row.id, row.model, row.name].find((item): item is string => typeof item === "string" && item.trim().length > 0)?.trim();
};

const isGatewayRow = (row: unknown): boolean => {
	if (!isRecord(row)) return false;
	const id = rowId(row);
	if (!id) return false;
	const slash = id.indexOf("/");
	return slash > 0 && row.owned_by === id.slice(0, slash);
};

async function readLlamaProps(server: LocalServer, base: string, fetchImpl: Fetch): Promise<{ alias?: string; hint: ServerModelHint } | null> {
	try {
		const response = await fetchImpl(`${base}/props`, { headers: listHeaders(server), signal: AbortSignal.timeout(PROBE_MS) });
		if (!response.ok) return null;
		const text = await response.text();
		if (text.length > MAX_PROBE_CHARS) return null;
		const props = JSON.parse(text);
		if (!isRecord(props)) return null;
		const gen = isRecord(props.default_generation_settings) ? props.default_generation_settings : undefined;
		const modalities = isRecord(props.modalities) ? props.modalities : undefined;
		const caps = isRecord(props.chat_template_caps) ? props.chat_template_caps : undefined;
		const template = typeof props.chat_template === "string" ? props.chat_template : undefined;
		const preserveThinking = caps?.supports_preserve_reasoning === true;
		const reasoning = reasoningFromTemplate(template, preserveThinking);
		const hint: ServerModelHint = {
			...(positive(gen?.n_ctx) ? { contextWindow: positive(gen?.n_ctx) } : {}),
			...(modalities?.vision === true ? { vision: true } : {}),
			...(reasoning ? { reasoning } : {}),
		};
		const alias = typeof props.model_alias === "string" && props.model_alias.trim() ? props.model_alias.trim() : undefined;
		return { alias, hint };
	} catch {
		return null;
	}
}

async function readOllamaHints(server: LocalServer, base: string, rows: unknown[], fetchImpl: Fetch): Promise<Map<string, ServerModelHint>> {
	const hints = new Map<string, ServerModelHint>();
	const ids = rows
		.filter((row): row is Record<string, unknown> => isRecord(row) && row.owned_by === "library")
		.map(row => rowId(row))
		.filter((id): id is string => !!id)
		.slice(0, MAX_OLLAMA_PROBES);
	if (ids.length === 0) return hints;
	const headers = { ...listHeaders(server), "Content-Type": "application/json" };
	await Promise.all(ids.map(async id => {
		try {
			const response = await fetchImpl(`${base}/api/show`, {
				method: "POST",
				headers,
				body: JSON.stringify({ name: id }),
				signal: AbortSignal.timeout(PROBE_MS),
			});
			if (!response.ok) return;
			const text = await response.text();
			if (text.length > MAX_PROBE_CHARS) return;
			const body = JSON.parse(text);
			if (!isRecord(body)) return;
			const caps = Array.isArray(body.capabilities) ? body.capabilities : [];
			const info = isRecord(body.model_info) ? body.model_info : undefined;
			let contextWindow: number | undefined;
			if (info) {
				for (const [key, val] of Object.entries(info)) {
					if (key.endsWith(".context_length") && positive(val)) { contextWindow = positive(val); break; }
				}
			}
			const thinks = caps.includes("thinking");
			const vision = caps.includes("vision");
			const template = typeof body.template === "string" ? body.template : undefined;
			const reasoning = thinks
				? (reasoningFromTemplate(template, false) ?? reasoningFromFamily(id) ?? {
					efforts: ["low", "medium", "high"],
					defaultLevel: "medium",
					compat: { thinkingFormat: "openai", reasoningDisableMode: "omit" },
				})
				: undefined;
			if (contextWindow || vision || reasoning) {
				hints.set(id, { ...(contextWindow ? { contextWindow } : {}), ...(vision ? { vision } : {}), ...(reasoning ? { reasoning } : {}) });
			}
		} catch {
			// Best-effort metadata probe only.
		}
	}));
	return hints;
}

function classifyFetchError(error: unknown): { code: string; transport: boolean } {
	const err = error as { name?: unknown; code?: unknown; message?: unknown; cause?: { name?: unknown; code?: unknown; message?: unknown } } | undefined;
	const name = typeof err?.name === "string" ? err.name : typeof err?.cause?.name === "string" ? err.cause.name : "";
	if (name === "TimeoutError" || name === "AbortError") return { code: "TIMEOUT", transport: true };
	const rawCode = typeof err?.cause?.code === "string" ? err.cause.code : typeof err?.code === "string" ? err.code : "";
	switch (rawCode) {
		case "ECONNREFUSED":
		case "ConnectionRefused":
			return { code: "ECONNREFUSED", transport: true };
		case "ETIMEDOUT":
		case "TIMEOUT":
		case "UND_ERR_CONNECT_TIMEOUT":
		case "UND_ERR_HEADERS_TIMEOUT":
		case "UND_ERR_BODY_TIMEOUT":
			return { code: "TIMEOUT", transport: true };
		case "ENOTFOUND":
		case "EAI_AGAIN":
			return { code: "ENOTFOUND", transport: true };
		case "EHOSTUNREACH":
		case "ENETUNREACH":
		case "EHOSTDOWN":
		case "ENETDOWN":
			return { code: "EHOSTUNREACH", transport: true };
		case "ECONNRESET":
		case "ConnectionReset":
		case "EPIPE":
		case "UND_ERR_SOCKET":
			return { code: "ECONNRESET", transport: true };
		case "DEPTH_ZERO_SELF_SIGNED_CERT":
		case "SELF_SIGNED_CERT_IN_CHAIN":
		case "UNABLE_TO_VERIFY_LEAF_SIGNATURE":
		case "UNABLE_TO_GET_ISSUER_CERT_LOCALLY":
		case "CERT_HAS_EXPIRED":
		case "ERR_TLS_CERT_ALTNAME_INVALID":
			return { code: "TLS_ERROR", transport: true };
	}
	if (rawCode.startsWith("ERR_TLS_") || rawCode.startsWith("ERR_SSL_")) return { code: "TLS_ERROR", transport: true };
	const message = `${typeof err?.cause?.message === "string" ? err.cause.message : ""} ${typeof err?.message === "string" ? err.message : ""}`.trim();
	if (/timed?\s*out|aborted/i.test(message)) return { code: "TIMEOUT", transport: true };
	if (/econnrefused|connection refused|unable to connect/i.test(message)) return { code: "ECONNREFUSED", transport: true };
	if (/enotfound|eai_again|getaddrinfo|could not resolve|failed to resolve/i.test(message)) return { code: "ENOTFOUND", transport: true };
	if (/ehostunreach|enetunreach|ehostdown|enetdown|host unreachable|network.*unreachable/i.test(message)) return { code: "EHOSTUNREACH", transport: true };
	if (/econnreset|connection reset|socket.*closed|connection.*closed/i.test(message)) return { code: "ECONNRESET", transport: true };
	if (/certificate|self[- ]signed|tls|ssl/i.test(message)) return { code: "TLS_ERROR", transport: true };
	return { code: "UNREACHABLE", transport: false };
}

/**
 * Probes `<address>/models` and (when `<address>` has no `/v1`) `<address>/v1/models`, returning either the models or a short
 * offline failure code. Transport failures on direct connections short-circuit instead of burning a second timeout on `/v1/models`.
 */
export async function readModelsDetailed(server: LocalServer, fetchImpl: Fetch = fetch as unknown as Fetch, catalog: CatalogLookup = bundledCatalog): Promise<ReadModelsResult> {
	const roots = /\/v1$/i.test(server.address) ? [server.address] : [server.address, `${server.address}/v1`];
	let lastCode = "UNREACHABLE";
	let lastHttpStatus: number | undefined;
	let sawInvalidBody = false;
	for (const root of roots) {
		try {
			const response = await fetchImpl(`${root}/models`, { headers: listHeaders(server), signal: AbortSignal.timeout(FETCH_MS) });
			if (!response.ok) {
				if (typeof response.status === "number" && Number.isInteger(response.status) && response.status >= 100 && response.status <= 599) {
					lastHttpStatus = response.status;
				}
				continue;
			}
			const text = await response.text();
			if (text.length > MAX_LIST_CHARS) { sawInvalidBody = true; continue; }
			const body = JSON.parse(text) as { data?: unknown; models?: unknown };
			const rows = Array.isArray(body?.data) ? body.data : Array.isArray(body?.models) ? body.models : null;
			if (!rows) { sawInvalidBody = true; continue; }
			const shouldProbe = (server.api === undefined || server.api === "openai-completions") && rows.some(row => !isGatewayRow(row));
			const serverBase = root.replace(/\/v1$/i, "");
			const props = shouldProbe ? await readLlamaProps(server, serverBase, fetchImpl) : null;
			const ollamaHints = shouldProbe && !props ? await readOllamaHints(server, serverBase, rows, fetchImpl) : null;
			const seen = new Set<string>();
			const models = rows.map(row => {
				const id = rowId(row);
				let hint: ServerModelHint | undefined;
				if (props && !isGatewayRow(row)) {
					if (rows.length === 1 || (props.alias && id && props.alias.toLowerCase() === id.toLowerCase())) hint = props.hint;
				} else if (id && ollamaHints?.has(id)) {
					hint = ollamaHints.get(id);
				}
				return modelOf(row, catalog, hint);
			}).filter((model): model is LocalModel => model !== null && !seen.has(model.id) && !!seen.add(model.id));
			return { ok: true, baseUrl: root, models: defaultFirst(models, DEFAULT_MODEL_PER_PROVIDER) };
		} catch (error) {
			if (error instanceof SyntaxError) {
				sawInvalidBody = true;
				continue;
			}
			const classified = classifyFetchError(error);
			lastCode = classified.code;
			if (classified.transport && !usesProxy(server.address)) {
				return { ok: false, code: classified.code };
			}
		}
	}
	if (lastHttpStatus !== undefined) return { ok: false, code: `HTTP_${lastHttpStatus}` };
	if (sawInvalidBody) return { ok: false, code: "INVALID_RESPONSE" };
	return { ok: false, code: lastCode };
}

/**
 * The server's root and its models, or null when neither `<address>/models` nor `<address>/v1/models` answers. Every format lists
 * its models there: OpenAI's list, and Anthropic's, whose rows carry `id` and `display_name` as well. The root keeps its `/v1`
 * for all of them (omp's Anthropic transport takes it off itself before it adds `/v1/messages`).
 */
export async function readModels(server: LocalServer, fetchImpl: Fetch = fetch as unknown as Fetch, catalog: CatalogLookup = bundledCatalog): Promise<{ baseUrl: string; models: LocalModel[] } | null> {
	const result = await readModelsDetailed(server, fetchImpl, catalog);
	return result.ok ? { baseUrl: result.baseUrl, models: result.models } : null;
}

/**
 * Another PC's model sharing (omp's auth gateway) lists `provider/id` rows in catalog order, which can start with a model the provider
 * no longer serves; omp starts an engine without a chosen model on the first listed one. So the first row that is omp's own default
 * for its provider moves to the front. Lists without such a row keep their order.
 */
export function defaultFirst(models: LocalModel[], table: Readonly<Record<string, string>>): LocalModel[] {
	const index = models.findIndex(model => {
		const slash = model.id.indexOf("/");
		return slash > 0 && table[model.id.slice(0, slash)] === model.id.slice(slash + 1);
	});
	return index <= 0 ? models : [models[index], ...models.slice(0, index), ...models.slice(index + 1)];
}

/** The part of ExtensionAPI this module uses (tests pass a recorder). */
export type ProviderRegistry = Pick<ExtensionAPI, "registerProvider" | "unregisterProvider">;

/**
 * Registers one server as a provider with exactly `models` (omp keeps a provider's last list when the new one is empty, so an empty
 * list replaces it only after the provider is dropped). Returns false when omp refused it (logged).
 */
export function registerServer(pi: ProviderRegistry, server: LocalServer, baseUrl: string, models: LocalModel[], replace: boolean, warn: (message: string, data: object) => void): boolean {
	try {
		if (replace && models.length === 0) pi.unregisterProvider(server.id);
		pi.registerProvider(server.id, { baseUrl, api: server.api ?? LOCAL_APIS[0], apiKey: server.key ?? KEYLESS, models });
		return true;
	} catch (error) {
		warn("pomp local models: a server could not be registered", { id: server.id, error: String(error) });
		return false;
	}
}

/**
 * What each saved server answered last (null: registered, never answered), for the whole engine process. omp runs this module again
 * for every subagent, and the providers are shared with the main conversation: asking the server again there would delay every
 * subagent, and a server that happens not to answer would put its bare address over the working one.
 */
const answers = new Map<string, { baseUrl: string; models: LocalModel[] } | null>();
const serverStatuses = new Map<string, LocalServerStatus>();
const answerKey = (server: LocalServer): string => `${server.id}\n${server.address}\n${server.key ?? ""}\n${server.api ?? LOCAL_APIS[0]}`;

/**
 * Reads every server again and replaces each answering server's model list; one that does not answer keeps its registered list
 * while reporting `offline` (with its failure code) so the host and UI can show its live status.
 */
export async function refreshServers(pi: ProviderRegistry, servers: LocalServer[], warn: (message: string, data: object) => void, fetchImpl: Fetch = fetch as unknown as Fetch, catalog: CatalogLookup = bundledCatalog): Promise<{ servers: number; models: number; statuses: LocalServerStatus[] }> {
	let answered = 0;
	let count = 0;
	const statuses = await Promise.all(servers.map(async (server): Promise<LocalServerStatus> => {
		const key = answerKey(server);
		const result = await readModelsDetailed(server, fetchImpl, catalog);
		if (!result.ok) {
			const status: LocalServerStatus = { id: server.id, address: server.address, status: "offline", models: 0, code: result.code };
			serverStatuses.set(key, status);
			return status;
		}
		const found = { baseUrl: result.baseUrl, models: result.models };
		answers.set(key, found);
		if (registerServer(pi, server, found.baseUrl, found.models, true, warn)) { answered++; count += found.models.length; }
		const status: LocalServerStatus = { id: server.id, address: server.address, status: "online", models: found.models.length };
		serverStatuses.set(key, status);
		return status;
	}));
	return { servers: answered, models: count, statuses };
}

export default async function localModels(pi: ExtensionAPI): Promise<void> {
	if (!isPompHost()) return;
	const servers = parseServers(process.env.POMP_LOCAL_MODELS);
	const warn = (message: string, data: object): void => { try { pi.logger?.warn?.(message, data); } catch { /* logging only */ } };
	await Promise.all(servers.map(async server => {
		const key = answerKey(server);
		const last = answers.get(key);
		if (last !== undefined) {
			// A later run of this module: the provider exists already. One that never answered is left as it is.
			if (last) registerServer(pi, server, last.baseUrl, last.models, false, warn);
			return;
		}
		const result = await readModelsDetailed(server);
		if (result.ok) {
			const found = { baseUrl: result.baseUrl, models: result.models };
			answers.set(key, found);
			serverStatuses.set(key, { id: server.id, address: server.address, status: "online", models: found.models.length });
			registerServer(pi, server, found.baseUrl, found.models, false, warn);
		} else {
			answers.set(key, null);
			serverStatuses.set(key, { id: server.id, address: server.address, status: "offline", models: 0, code: result.code });
			registerServer(pi, server, server.address, [], false, warn);
		}
	}));
	if (servers.length > 0) {
		const serverById = new Map(servers.map(server => [server.id, server]));
		let pompMode: string | undefined;
		let probedForNextRequest = false;
		let watchdogToken = 0;
		let watchdogTimer: ReturnType<typeof setInterval> | undefined;
		let watchdogProbing = false;
		let lastStreamActivityAt = 0;

		const publishStatuses = (ctx: { agent?: { kind?: string }; ui?: { notify?: (message: string, type?: "info" | "warning" | "error") => void } }): void => {
			if (ctx.agent?.kind === "sub") return;
			const statuses = servers
				.map(server => serverStatuses.get(answerKey(server)))
				.filter((status): status is LocalServerStatus => status !== undefined);
			if (statuses.length === 0) return;
			try {
				ctx.ui?.notify?.(STATUS_PREFIX + Buffer.from(JSON.stringify({ statuses })).toString("base64"), "info");
			} catch {
				// Best-effort host status notification only.
			}
		};

		pi.on("session_start", (_event, ctx) => {
			publishStatuses(ctx as { agent?: { kind?: string }; ui?: { notify?: (message: string, type?: "info" | "warning" | "error") => void } });
		});

		const stopWatchdog = (): void => {
			watchdogToken++;
			watchdogProbing = false;
			if (watchdogTimer !== undefined) {
				clearInterval(watchdogTimer);
				watchdogTimer = undefined;
			}
		};

		const reportUnreachable = (
			ctx: { agent?: { kind?: string }; ui?: { notify?: (message: string, type?: "info" | "warning" | "error") => void }; abort?: () => void },
			server: LocalServer,
			baseUrl: string,
			failure: Extract<TcpProbeResult, { ok: false }>,
		): void => {
			serverStatuses.set(answerKey(server), { id: server.id, address: server.address, status: "offline", models: 0, code: failure.code });
			if (ctx.agent?.kind !== "sub") {
				try {
					const payload = {
						provider: server.id,
						name: server.name,
						address: baseUrl,
						host: failure.host,
						port: failure.port,
						code: failure.code,
						detail: failure.detail,
					};
					ctx.ui?.notify?.(UNREACHABLE_PREFIX + Buffer.from(JSON.stringify(payload)).toString("base64"), "error");
				} catch {
					// Best-effort host notification only.
				}
			}
			try { ctx.abort?.(); } catch { /* abort best-effort */ }
		};

		const armWatchdog = (
			ctx: { agent?: { kind?: string }; ui?: { notify?: (message: string, type?: "info" | "warning" | "error") => void }; abort?: () => void },
			server: LocalServer,
			baseUrl: string,
		): void => {
			stopWatchdog();
			const token = watchdogToken;
			lastStreamActivityAt = Date.now();
			watchdogTimer = setInterval(() => {
				if (token !== watchdogToken || watchdogProbing) return;
				if (Date.now() - lastStreamActivityAt < WATCHDOG_SILENCE_MS) return;
				watchdogProbing = true;
				void probeTcpReachable(baseUrl, CONNECT_PROBE_MS).then(result => {
					watchdogProbing = false;
					if (token !== watchdogToken || result.ok) return;
					stopWatchdog();
					reportUnreachable(ctx, server, baseUrl, result);
				}, () => {
					watchdogProbing = false;
				});
			}, WATCHDOG_INTERVAL_MS);
			watchdogTimer.unref?.();
		};

		const resolveLocalTarget = (model: { provider?: string; baseUrl?: string } | undefined): { server: LocalServer; baseUrl: string } | null => {
			if (!model || typeof model.provider !== "string") return null;
			const server = serverById.get(model.provider);
			if (!server) return null;
			const baseUrl = typeof model.baseUrl === "string" && model.baseUrl.trim() ? model.baseUrl.trim() : server.address;
			if (usesProxy(baseUrl)) return null;
			return { server, baseUrl };
		};

		pi.events.on("pomp:mode", (data: unknown) => {
			if (isRecord(data) && typeof data.mode === "string") pompMode = data.mode;
		});

		// Fail fast before omp's nested HTTP + auto-retry loops burn minutes on an unreachable local/LAN server.
		pi.on("before_agent_start", async (_event, ctx) => {
			probedForNextRequest = false;
			stopWatchdog();
			const target = resolveLocalTarget(ctx.model as { provider?: string; baseUrl?: string } | undefined);
			if (!target) return;
			const probe = await probeTcpReachable(target.baseUrl, CONNECT_PROBE_MS);
			if (!probe.ok) {
				reportUnreachable(ctx, target.server, target.baseUrl, probe);
				return;
			}
			probedForNextRequest = true;
		});

		pi.on("before_provider_request", async (event, ctx) => {
			const model = ctx.model as { provider?: string; id?: string; baseUrl?: string; compat?: Record<string, unknown> } | undefined;
			const target = resolveLocalTarget(model);
			if (target) {
				if (probedForNextRequest) {
					probedForNextRequest = false;
				} else {
					const probe = await probeTcpReachable(target.baseUrl, CONNECT_PROBE_MS);
					if (!probe.ok) {
						stopWatchdog();
						reportUnreachable(ctx, target.server, target.baseUrl, probe);
						return;
					}
				}
				armWatchdog(ctx, target.server, target.baseUrl);
			} else {
				stopWatchdog();
			}
			if (!model || typeof model.provider !== "string" || !SERVER_ID.test(model.provider) || model.compat?.qwenTemplateReasoningEffort !== true) return;
			// Persistent mode can override the session's base `off` level per turn; leave its outgoing effort untouched.
			if (pompMode === "persistent" || pi.getThinkingLevel() !== "off") return;
			if (!isRecord(event.payload)) return;
			if (typeof event.payload.model === "string" && event.payload.model !== model.id) return;
			return disableQwenReasoningPayload(event.payload);
		});

		pi.on("message_update" as never, (event: unknown) => {
			if (isRecord(event) && isRecord(event.message) && event.message.role === "assistant") {
				lastStreamActivityAt = Date.now();
			}
		});
		pi.on("message_end", event => {
			if (isRecord(event) && isRecord(event.message) && event.message.role === "assistant") {
				stopWatchdog();
			}
		});
		pi.on("tool_call", () => { stopWatchdog(); });
		pi.on("turn_end", () => { stopWatchdog(); });
		pi.on("agent_end", () => { probedForNextRequest = false; stopWatchdog(); });
		for (const lifecycle of ["session_switch", "session_clear", "session_branch", "session_shutdown"] as const) {
			pi.on(lifecycle, () => { probedForNextRequest = false; stopWatchdog(); });
		}
	}
	pi.registerCommand("pomp-local-models", {
		description: "POMP: refresh model lists",
		handler: async (args, ctx) => {
			const request = REFRESH_REQUEST.exec(args.trim());
			if (!request) return;
			const [, id, mode] = request;
			let failed = false;
			if (mode) {
				// get_available_models alone only waits for startup. A logged-in provider can add models mid-session.
				try {
					await ctx.modelRegistry.awaitBackgroundRefresh();
					await ctx.modelRegistry.refresh(mode === "online" ? "online" : "online-if-uncached", { keepSuppressedSelectors: true });
				} catch {
					failed = true;
				}
			}
			const result = await refreshServers(pi, servers, warn);
			ctx.ui.notify(REFRESH_RESULT_PREFIX + Buffer.from(JSON.stringify({ id, ...result, ...(failed && { failed }) })).toString("base64"), "info");
		},
	});
}
