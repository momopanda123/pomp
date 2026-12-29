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
import { createHmac, timingSafeEqual } from "node:crypto";
import * as dns from "node:dns/promises";
import * as net from "node:net";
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
	/** Connected from another PC's shared models (pinned CA via NODE_EXTRA_CA_CERTS): managed at engine launch only. */
	shared?: boolean;
}

export interface LocalModel {
	id: string;
	name: string;
	reasoning: boolean;
	/**
	 * Effort levels offered for this model: from POMP's gateway (`reasoning_efforts`), the row itself, the server's `/props`
	 * template or `/api/show` capabilities, the model omp's catalog knows by this id, or recognized reasoning model families.
	 */
	thinking?: { mode: "effort" | AnthropicThinkingMode; efforts: string[]; defaultLevel?: string; requiresEffort?: boolean; suppressWhenOff?: boolean };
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
		/** A preference inferred from the switch, not a default set by the template itself. */
		inferredDefault?: boolean;
		/** The template thinks at its own level when a request names none, so "off" has to be sent as the lowest effort. */
		requiresEffort?: boolean;
		compat?: Record<string, unknown>;
	};
}

/** omp's thinking modes for Anthropic Messages. Newer Claude models refuse a token budget and take only `anthropic-adaptive`. */
const ANTHROPIC_THINKING_MODES = ["anthropic-adaptive", "anthropic-budget-effort", "budget"] as const;
type AnthropicThinkingMode = (typeof ANTHROPIC_THINKING_MODES)[number];

type CatalogModel = {
	reasoning?: boolean;
	thinking?: { mode?: string; efforts?: readonly string[]; defaultLevel?: string; requiresEffort?: boolean; suppressWhenOff?: boolean };
};

/** What omp's own catalog knows about `provider/id`: whether it thinks, and its levels. */
export type CatalogLookup = (provider: string, id: string) => CatalogModel | undefined;

/**
 * The model omp's catalog knows by this id under any provider, as omp itself recognizes a model that another server serves
 * (`gpt-…` behind a proxy, also as `…-thinking` or with a prefix). A server that only names its models has their levels from here.
 */
export type ReferenceLookup = (id: string) => CatalogModel | undefined;

type FetchInit = { method?: string; headers: Record<string, string>; body?: string; signal: AbortSignal; keepalive?: boolean };
type Fetch = (url: string, init: FetchInit) => Promise<{ ok: boolean; status?: number; text(): Promise<string> }>;

const SERVER_ID = /^local-[a-z0-9-]{1,40}$/;
const SYNC_TOKEN_HEX = /^[a-f0-9]{64}$/;
// ProviderCredentialStore.MaxLocalLaunchChars counts UTF-16 units. Each needs at most three UTF-8 bytes.
const MAX_SYNC_JSON_CHARS = 30_000;
const MAX_SYNC_PAYLOAD_CHARS = 4 * MAX_SYNC_JSON_CHARS;
const REFRESH_REQUEST = /^([a-f0-9]{32})(?: (online|cached))?(?: sync ([a-f0-9]{64}) ([A-Za-z0-9+/=]+))?$/;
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

/** What this module uses of omp's own catalog; each part stays empty when this omp does not have it in the expected place. */
interface CatalogHelpers { getModel?: CatalogLookup; resolve?: ReferenceLookup; defaults: Readonly<Record<string, string>> }
let catalogHelpers: CatalogHelpers = { defaults: {} };
let catalogLoad: Promise<CatalogHelpers> | undefined;

/** Loads omp's catalog helpers once; never rejects. */
function loadCatalogHelpers(): Promise<CatalogHelpers> {
	return catalogLoad ??= (async () => {
		// Internal engine modules, not part of the extension API: imported at run time so a moved module cannot stop the extension from loading.
		const [models, providers, catalog] = await Promise.all([
			import("@oh-my-pi/pi-catalog/models").catch(() => undefined),
			import("@oh-my-pi/pi-catalog/provider-models").catch(() => undefined),
			import("@oh-my-pi/pi-catalog").catch(() => undefined),
		]) as unknown as [
			{ getBundledModel?: CatalogLookup } | undefined,
			{ DEFAULT_MODEL_PER_PROVIDER?: unknown } | undefined,
			{ resolveModelReference?: (id: string, index: unknown) => CatalogModel | undefined; getBundledModelReferenceIndex?: () => unknown } | undefined,
		];
		const getModel = models?.getBundledModel;
		const defaults = providers?.DEFAULT_MODEL_PER_PROVIDER;
		const resolve = catalog?.resolveModelReference, index = catalog?.getBundledModelReferenceIndex;
		return catalogHelpers = {
			getModel: typeof getModel === "function" ? getModel : undefined,
			resolve: typeof resolve === "function" && typeof index === "function" ? id => resolve(id, index()) : undefined,
			defaults: isRecord(defaults) ? defaults as Record<string, string> : {},
		};
	})();
}

/** Knows nothing until `loadCatalogHelpers` has finished (`readModelsDetailed` waits for it before it maps rows). */
const bundledCatalog: CatalogLookup = (provider, id) => {
	try { return catalogHelpers.getModel?.(provider, id) ?? undefined; } catch { return undefined; }
};

const bundledReference: ReferenceLookup = id => {
	try { return catalogHelpers.resolve?.(id) ?? undefined; } catch { return undefined; }
};

/** The servers of `POMP_LOCAL_MODELS` (or an authenticated sync payload); anything malformed is left out. */
export function parseServers(raw: string | undefined, allowShared = true): LocalServer[] {
	if (!raw) return [];
	let rows: unknown;
	try { rows = JSON.parse(raw); } catch { return []; }
	if (!Array.isArray(rows)) return [];
	return parseServerRows(rows, allowShared);
}

function parseServerRows(rows: readonly unknown[], allowShared: boolean): LocalServer[] {
	const servers: LocalServer[] = [];
	const ids = new Set<string>();
	for (const row of rows) {
		if (!row || typeof row !== "object") continue;
		const { id, name, address, key, api, shared } = row as Record<string, unknown>;
		if (typeof id !== "string" || !SERVER_ID.test(id) || ids.has(id) || typeof name !== "string" || typeof address !== "string") continue;
		// A format this module does not know would go out as the wrong one: such a server is left out, like any malformed row.
		const format = api === undefined ? LOCAL_APIS[0] : LOCAL_APIS.find(known => known === api);
		if (!format) continue;
		let url: URL;
		try { url = new URL(address); } catch { continue; }
		if (url.protocol !== "http:" && url.protocol !== "https:") continue;
		ids.add(id);
		servers.push({
			id,
			name,
			address: address.replace(/\/+$/, ""),
			...(typeof key === "string" && key ? { key } : {}),
			api: format,
			...(allowShared && shared === true ? { shared: true } : {}),
		});
	}
	return servers;
}

function verifySyncSignature(token: string, requestId: string, encoded: string, signatureHex: string): boolean {
	if (!SYNC_TOKEN_HEX.test(token) || !SYNC_TOKEN_HEX.test(signatureHex) || encoded.length > MAX_SYNC_PAYLOAD_CHARS) return false;
	const expected = createHmac("sha256", token).update(`${requestId}\n${encoded}`).digest();
	const actual = Buffer.from(signatureHex, "hex");
	return expected.length === actual.length && timingSafeEqual(expected, actual);
}

function modelMatchesServer(model: { baseUrl?: string; api?: string }, server: LocalServer): boolean {
	const api = server.api ?? LOCAL_APIS[0];
	if (model.api && model.api !== api) return false;
	if (!model.baseUrl) return true;
	const base = model.baseUrl.trim().replace(/\/+$/, "");
	return base === server.address || (!/\/v1$/i.test(server.address) && base === `${server.address}/v1`);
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
 * The efforts a chat template handles for `reasoning_effort`, in every form it names them: a list it checks against, a value it
 * compares with, a map it looks the effort up in, and a list or map it has given a name first. A template can spread its levels
 * over several of these (`== 'xhigh'` beside `in ('low', 'medium', 'high')`), so all of them count.
 * The template is a server's text of up to {@link MAX_PROBE_CHARS}: every scan here has to stay linear in its length.
 */
function templateEfforts(template: string): Set<string> {
	const found = new Set<string>();
	const take = (text: string, keys = false): void => {
		for (const literal of text.matchAll(keys ? /['"]([a-z]+)['"]\s*:/g : /['"]([a-z]+)['"]/g)) {
			if (Object.hasOwn(EFFORTS, literal[1])) found.add(literal[1]);
		}
	};
	for (const match of template.matchAll(/\breasoning_effort\s+(?:not\s+)?in\s*[(\[]([^()\[\]]+)[)\]]/g)) take(match[1]);
	for (const match of template.matchAll(/\breasoning_effort\s*[=!]=\s*(['"][a-z]+['"])|(['"][a-z]+['"])\s*[=!]=\s*reasoning_effort\b/g)) take(match[1] ?? match[2]);
	const lookedUp = String.raw`\s*(?:\[\s*reasoning_effort\s*\]|\.get\(\s*reasoning_effort\b)`;
	for (const match of template.matchAll(new RegExp(String.raw`\{([^{}]*)\}` + lookedUp, "g"))) take(match[1], true);
	const checked = new Set<string>();
	for (const match of template.matchAll(/\breasoning_effort\s+(?:not\s+)?in\s+([A-Za-z_]\w*)/g)) checked.add(match[1]);
	for (const match of template.matchAll(new RegExp(String.raw`\b([A-Za-z_]\w*)` + lookedUp, "g"))) checked.add(match[1]);
	if (checked.size === 0) return found;
	const assignment = /\bset\s+([A-Za-z_]\w*)\s*=\s*([(\[{])/g;
	for (let match = assignment.exec(template); match; match = assignment.exec(template)) {
		const start = assignment.lastIndex;
		const end = template.indexOf("%", start);
		if (end < 0) break;
		// A literal holds no `%`, so nothing before this one can start another assignment that ends later.
		assignment.lastIndex = end + 1;
		if (template[end + 1] !== "}" || !checked.has(match[1])) continue;
		let last = template[end - 1] === "-" ? end - 2 : end - 1;
		while (last >= start && /\s/.test(template[last])) last--;
		if (last >= start && ")]}".includes(template[last])) take(template.slice(start, last), match[2] === "{");
	}
	return found;
}

/** `{% if reasoning_effort is not defined %}{% set reasoning_effort = "medium" %}` (gpt-oss), however the condition says "unset". */
const CONDITIONAL_DEFAULT = new RegExp(
	String.raw`\{%[-+]?\s*if\s+(?:reasoning_effort\s+is\s+(?:not\s+defined|undefined)|not\s+(?:reasoning_effort(?:\s+is\s+defined)?|\(\s*reasoning_effort\s+is\s+defined\s*\)))`
	+ String.raw`(?:\s+or\s[^%]*|\s*[-+]?)%\}\s*\{%[-+]?\s*set\s+reasoning_effort\s*=\s*(['"])([a-z]+)\1\s*[-+]?%\}`);

function preferredEffort(efforts: string[], switchable: boolean): string | undefined {
	const first = switchable ? "high" : "medium";
	const second = switchable ? "medium" : "high";
	return efforts.includes(first) ? first : efforts.includes(second) ? second : efforts.at(-1);
}

/** The effort a template gives `reasoning_effort` when the request names none (`reasoning_effort | default('xhigh')`, {@link CONDITIONAL_DEFAULT}). */
function templateDefault(template: string): string | undefined {
	const preset = /\breasoning_effort\s*\|\s*default\(\s*['"]([a-z]+)['"]/.exec(template)?.[1] ?? CONDITIONAL_DEFAULT.exec(template)?.[2];
	return preset !== undefined && Object.hasOwn(EFFORTS, preset) ? preset : undefined;
}

/**
 * Extracts reasoning support and wire format from a llama.cpp/Strata Jinja chat template and its `chat_template_caps`.
 * The efforts are those the server found its template to accept (`reasoning_effort_levels`), else the template's own
 * `reasoning_effort` allowlist (e.g. Qwen4's `('xhigh', 'high', 'low', 'off')`), so strict templates never get a value they
 * reject. A template without an `enable_thinking` switch that falls back to an effort of its own cannot stop thinking.
 */
export function reasoningFromTemplate(template: string | undefined, preserveThinking = false, levels?: unknown): ServerModelHint["reasoning"] {
	const declared = orderedEfforts(effortsOf(levels) ?? []);
	template = typeof template === "string" ? template : "";
	const hasEnableThinking = /\benable_thinking\b/.test(template);
	const hasReasoningEffort = declared.length > 0 || /\breasoning_effort\b/.test(template);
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
	const found = declared.length > 0 ? declared : orderedEfforts(templateEfforts(template));
	let efforts = found.length > 0 ? found : ["low", "medium", "high"];
	const preset = templateDefault(template);
	// A template can use its default without ever comparing it. Only an explicit server list rules that level out.
	if (preset && !declared.length && !efforts.includes(preset)) efforts = orderedEfforts([...efforts, preset]);
	const own = preset !== undefined && efforts.includes(preset) ? preset : undefined;
	if (hasEnableThinking) {
		return {
			efforts,
			defaultLevel: own ?? preferredEffort(efforts, true),
			inferredDefault: own === undefined,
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
		defaultLevel: own ?? preferredEffort(efforts, false),
		inferredDefault: own === undefined,
		...(own !== undefined ? { requiresEffort: true } : {}),
		compat: { thinkingFormat: "openai", reasoningDisableMode: own !== undefined ? "lowest-effort" : "omit" },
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
 * plain servers get safe defaults without falsely advertising reasoning. On an Anthropic Messages server (`api`) a model omp knows
 * keeps the way it thinks there: its mode, and whether it can stop.
 */
export function modelOf(row: unknown, catalog: CatalogLookup = bundledCatalog, hint?: ServerModelHint, reference: ReferenceLookup = bundledReference, api: LocalApi = LOCAL_APIS[0]): LocalModel | null {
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
	// llama.cpp describes a row's thinking in an object: the efforts its template accepts and the one it uses by itself.
	const described = isRecord(value.reasoning) ? value.reasoning : undefined;
	// Only the gateway's own list says "does not think" by being empty; here an empty or unknown list just says nothing.
	const rowEfforts = [isRecord(value.thinking) ? value.thinking.efforts : undefined, value.supported_efforts, described?.supported_efforts]
		.map(effortsOf).find(list => list !== undefined && list.length > 0);
	// A gateway can serve a model under a provider this omp does not list: the model itself is still the one omp knows.
	const known = listed === undefined && gatewayRow ? catalog(id.slice(0, slash), id.slice(slash + 1)) ?? reference(id.slice(slash + 1)) : undefined;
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
	let alwaysThinks = false;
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
		thinks = true;
		efforts = orderedEfforts(rowEfforts);
		compat = hint?.reasoning?.compat ?? reasoningFromFamily(id)?.compat;
		alwaysThinks = hint?.reasoning?.requiresEffort === true;
	} else if (hint?.reasoning && hint.reasoning.efforts.length > 0) {
		thinks = true;
		efforts = hint.reasoning.efforts;
		compat = hint.reasoning.compat;
		alwaysThinks = hint.reasoning.requiresEffort === true;
	} else {
		const family = reasoningFromFamily(id);
		// A family with its own wire format says how this server takes the effort. Otherwise the levels are those of the model omp
		// knows by this id (a cloud model behind a proxy takes `xhigh` there too); low to high is only the guess for an unknown one.
		const like = family?.compat?.thinkingFormat === "qwen" ? undefined : reference(id);
		const likeEfforts = like?.reasoning === true ? orderedEfforts(effortsOf(like.thinking?.efforts) ?? []) : [];
		if (likeEfforts.length > 0) {
			thinks = true;
			efforts = likeEfforts;
			defaultLevel = like!.thinking?.defaultLevel;
			compat = { thinkingFormat: "openai", reasoningDisableMode: "omit" };
		} else if (family) {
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
	// The source of the supported levels need not be the source of the default.
	if (!gatewayRow && efforts.length) {
		const supported = (level: unknown) => typeof level === "string" && efforts.includes(level) ? level : undefined;
		const template = hint?.reasoning;
		defaultLevel = supported(described?.default_effort)
			?? (template?.inferredDefault ? undefined : supported(template?.defaultLevel))
			?? supported(defaultLevel);
		if (!defaultLevel && (rowEfforts || template)) {
			defaultLevel = supported(reference(id)?.thinking?.defaultLevel)
				?? supported(reasoningFromFamily(id)?.defaultLevel)
				?? (template ? preferredEffort(efforts, template.compat?.qwenTemplateReasoningEffort === true) : undefined);
		}
	}
	let mode: NonNullable<LocalModel["thinking"]>["mode"] = "effort";
	let suppressWhenOff = false;
	if (thinks && api === "anthropic-messages") {
		if (compat?.thinkingFormat === "openai") compat = undefined;
		const own = (known ?? reference(gatewayRow ? id.slice(slash + 1) : id))?.thinking;
		const ownMode = ANTHROPIC_THINKING_MODES.find(item => item === own?.mode);
		if (ownMode) {
			mode = ownMode;
			suppressWhenOff = own!.suppressWhenOff === true;
			alwaysThinks = own!.requiresEffort === true && !suppressWhenOff;
		}
	}
	if (defaultLevel !== undefined && !efforts.includes(defaultLevel)) defaultLevel = undefined;
	return {
		id,
		name,
		reasoning: thinks,
		...(thinks && efforts.length > 0 ? { thinking: { mode, efforts, ...(typeof defaultLevel === "string" ? { defaultLevel } : {}), ...(alwaysThinks ? { requiresEffort: true } : compat?.qwenTemplateReasoningEffort === true ? { requiresEffort: false } : {}), ...(suppressWhenOff ? { suppressWhenOff } : {}) } } : {}),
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
		const reasoning = reasoningFromTemplate(template, preserveThinking, caps?.reasoning_effort_levels);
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
export async function readModelsDetailed(server: LocalServer, fetchImpl: Fetch = fetch as unknown as Fetch, catalog: CatalogLookup = bundledCatalog, reference: ReferenceLookup = bundledReference): Promise<ReadModelsResult> {
	const roots = /\/v1$/i.test(server.address) ? [server.address] : [server.address, `${server.address}/v1`];
	let lastCode = "UNREACHABLE";
	let lastHttpStatus: number | undefined;
	let sawInvalidBody = false;
	for (const root of roots) {
		try {
			// Fresh connection so POMP's ModelShareTlsFront inspects GET /v1/models and enriches reasoning_efforts even after a chat turn.
			const response = await fetchImpl(`${root}/models`, { headers: { ...listHeaders(server), Connection: "close" }, signal: AbortSignal.timeout(FETCH_MS), keepalive: false });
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
			const { defaults } = await loadCatalogHelpers();
			const seen = new Set<string>();
			const models = rows.map(row => {
				const id = rowId(row);
				let hint: ServerModelHint | undefined;
				if (props && !isGatewayRow(row)) {
					if (rows.length === 1 || (props.alias && id && props.alias.toLowerCase() === id.toLowerCase())) hint = props.hint;
				} else if (id && ollamaHints?.has(id)) {
					hint = ollamaHints.get(id);
				}
				return modelOf(row, catalog, hint, reference, server.api);
			}).filter((model): model is LocalModel => model !== null && !seen.has(model.id) && !!seen.add(model.id));
			return { ok: true, baseUrl: root, models: defaultFirst(models, defaults) };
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
		// Always clear prior runtime provider state on replace so stale independent routes, keys or detected endpoints cannot linger.
		if (replace) pi.unregisterProvider(server.id);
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
type Route = Readonly<{ address: string; api: LocalApi }>;
type Answer = { baseUrl: string; models: LocalModel[]; route: Route };
// Reloaded import graphs (including isolated workers) share model metadata. Only the
// owning module reads credentials; its binder registers the current routes in another registry.
const catalogKey = Symbol.for("pomp.localModelCatalog");
type LiveCatalog = {
	bind?: (pi: ProviderRegistry) => Promise<void>;
	serverById: Map<string, Omit<LocalServer, "key">>;
	answers: Map<string, Answer | null>;
};
const live: LiveCatalog = (globalThis as typeof globalThis & { [catalogKey]?: LiveCatalog })[catalogKey] ??= {
	serverById: new Map(), answers: new Map(),
};
const { serverById, answers } = live;
const serverStatuses = new Map<string, LocalServerStatus>();
let servers: LocalServer[] = [];

function publishServers(next: LocalServer[]): void {
	servers = next;
	serverById.clear();
	for (const { id, name, address, api, shared } of next) {
		serverById.set(id, { id, name, address, api, ...(shared ? { shared: true } : {}) });
	}
}

/** Live local model server metadata (without API keys) for sibling extensions such as inline.ts and doctor.ts. */
export function getActiveLocalServers(): LocalServer[] {
	return Array.from(serverById.values());
}

function rememberAnswer(server: LocalServer, found: { baseUrl: string; models: LocalModel[] }): void {
	const previous = answers.get(server.id);
	const route = previous?.baseUrl === found.baseUrl ? previous.route : { address: server.address, api: server.api ?? LOCAL_APIS[0] };
	answers.set(server.id, { baseUrl: found.baseUrl, models: found.models, route });
}

/** Non-local: undefined. Missing/stale local model: null. A key, URL or API change invalidates the route identity. */
export function localModelRoute(model: { provider: string; id: string; baseUrl?: string; api?: string }): Route | null | undefined {
	if (!SERVER_ID.test(model.provider)) return undefined;
	const answer = answers.get(model.provider);
	if (!answer || model.baseUrl !== answer.baseUrl || model.api !== answer.route.api ||
		!answer.models.some(entry => entry.id === model.id)) return null;
	return answer.route;
}

/**
 * Reads every server again and replaces each answering server's model list; an unchanged server that does not answer keeps its
 * registered list while reporting `offline` (with its failure code), whereas a newly added or edited server clears any prior models.
 */
export async function refreshServers(
	pi: ProviderRegistry,
	snapshot: LocalServer[],
	warn: (message: string, data: object) => void,
	fetchImpl: Fetch = fetch as unknown as Fetch,
	catalog: CatalogLookup = bundledCatalog,
): Promise<{ servers: number; models: number; statuses: LocalServerStatus[]; failed?: boolean }> {
	let answered = 0;
	let count = 0;
	let failed = false;
	const current = servers;
	const statuses = await Promise.all(snapshot.map(async (server): Promise<LocalServerStatus> => {
		const result = await readModelsDetailed(server, fetchImpl, catalog);
		const { id, address } = server;
		let status: LocalServerStatus;
		if (current !== servers) {
			// A newer sync won while discovery was awaiting the network.
			failed = true;
			return { id, address, status: "offline", models: 0 };
		}
		if (result.ok && registerServer(pi, server, result.baseUrl, result.models, true, warn)) {
			rememberAnswer(server, result);
			answered++;
			count += result.models.length;
			status = { id, address, status: "online", models: result.models.length };
		} else if (!result.ok && (answers.has(id) || registerServer(pi, server, address, [], true, warn))) {
			if (!answers.has(id)) answers.set(id, null);
			status = { id, address, status: "offline", models: 0, code: result.code };
		} else {
			answers.delete(id);
			failed = true;
			status = { id, address, status: "offline", models: 0, code: "REGISTRATION_FAILED" };
		}
		serverStatuses.set(id, status);
		return status;
	}));
	return { servers: answered, models: count, statuses, ...(failed && { failed }) };
}

export default async function localModels(pi: ExtensionAPI): Promise<void> {
	if (!isPompHost()) return;
	const rawToken = process.env.POMP_LOCAL_MODELS_TOKEN;
	const syncToken = typeof rawToken === "string" && SYNC_TOKEN_HEX.test(rawToken) ? rawToken : undefined;
	if (rawToken !== undefined) delete process.env.POMP_LOCAL_MODELS_TOKEN;

	const warn = (message: string, data: object): void => { try { pi.logger?.warn?.(message, data); } catch { /* logging only */ } };
	if (live.bind) {
		await live.bind(pi);
	} else {
		publishServers(parseServers(process.env.POMP_LOCAL_MODELS));
		const discovered = Promise.all(servers.map(async server => {
			const { id, address } = server;
			const result = await readModelsDetailed(server);
			if (!registerServer(pi, server, result.ok ? result.baseUrl : address, result.ok ? result.models : [], false, warn)) {
				serverStatuses.set(id, { id, address, status: "offline", models: 0, code: "REGISTRATION_FAILED" });
			} else if (result.ok) {
				rememberAnswer(server, result);
				serverStatuses.set(id, { id, address, status: "online", models: result.models.length });
			} else {
				answers.set(id, null);
				serverStatuses.set(id, { id, address, status: "offline", models: 0, code: result.code });
			}
		}));
		live.bind = async registry => {
			await discovered;
			for (const server of servers) {
				const last = answers.get(server.id);
				if (last) registerServer(registry, server, last.baseUrl, last.models, false, warn);
			}
		};
		await discovered;
	}

	let probedForNextRequest = false;
	let watchdogToken = 0;
	let watchdogTimer: ReturnType<typeof setInterval> | undefined;
	let watchdogProbing = false;
	let lastStreamActivityAt = 0;

	const publishStatuses = (ctx: { agent?: { kind?: string }; ui?: { notify?: (message: string, type?: "info" | "warning" | "error") => void } }): void => {
		if (ctx.agent?.kind === "sub") return;
		const statuses = servers
			.map(server => serverStatuses.get(server.id))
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
		recordStatus = true,
	): void => {
		if (recordStatus && serverById.get(server.id) === server) {
			serverStatuses.set(server.id, { id: server.id, address: server.address, status: "offline", models: 0, code: failure.code });
		}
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

	const resolveLocalTarget = (
		model: { provider?: string; baseUrl?: string } | undefined,
	): { server: LocalServer; baseUrl: string } | null => {
		if (!model || typeof model.provider !== "string" || !SERVER_ID.test(model.provider)) return null;
		const server = serverById.get(model.provider);
		if (server) {
			const baseUrl = typeof model.baseUrl === "string" && model.baseUrl.trim() ? model.baseUrl.trim() : server.address;
			if (usesProxy(baseUrl)) return null;
			return { server, baseUrl };
		}
		return null;
	};

	const checkLiveServerConfig = async (
		model: { provider?: string; id?: string; baseUrl?: string; api?: string } | undefined,
		ctx: { agent?: { kind?: string }; ui?: { notify?: (message: string, type?: "info" | "warning" | "error") => void }; abort?: () => void },
	): Promise<boolean> => {
		if (!model || typeof model.provider !== "string" || !SERVER_ID.test(model.provider)) return true;
		const server = serverById.get(model.provider);
		if (!server) {
			reportUnreachable(
				ctx,
				{ id: model.provider, name: model.provider, address: model.baseUrl ?? "" },
				model.baseUrl ?? "",
				{ ok: false, host: "", port: 0, code: "SERVER_REMOVED", detail: "Local model server was removed." },
				false,
			);
			return false;
		}
		if (!modelMatchesServer(model, server)) {
			if (!usesProxy(server.address)) {
				const probe = await probeTcpReachable(server.address, CONNECT_PROBE_MS);
				if (!probe.ok) {
					reportUnreachable(ctx, server, server.address, probe);
					return false;
				}
			}
			reportUnreachable(
				ctx,
				server,
				server.address,
				{ ok: false, host: "", port: 0, code: "SERVER_CHANGED", detail: "Local model server settings changed." },
				false,
			);
			return false;
		}
		return true;
	};

	// Fail fast before omp's nested HTTP + auto-retry loops burn minutes on an unreachable local/LAN server.
	pi.on("before_agent_start", async (_event, ctx) => {
		probedForNextRequest = false;
		stopWatchdog();
		const model = ctx.model as { provider?: string; id?: string; baseUrl?: string; api?: string } | undefined;
		if (!(await checkLiveServerConfig(model, ctx))) return;
		const target = resolveLocalTarget(model);
		if (!target) return;
		const probe = await probeTcpReachable(target.baseUrl, CONNECT_PROBE_MS);
		if (!probe.ok) {
			reportUnreachable(ctx, target.server, target.baseUrl, probe);
			return;
		}
		probedForNextRequest = true;
	});

	pi.on("before_provider_request", async (event, ctx) => {
		const model = ctx.model as { provider?: string; id?: string; baseUrl?: string; api?: string; compat?: Record<string, unknown> } | undefined;
		if (!(await checkLiveServerConfig(model, ctx))) {
			stopWatchdog();
			return;
		}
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
		if (pi.getThinkingLevel() !== "off") return;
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

	pi.registerCommand("pomp-local-models", {
		description: "POMP: refresh model lists",
		handler: async (args, ctx) => {
			const request = REFRESH_REQUEST.exec(args.trim());
			if (!request || ctx.agent?.kind === "sub") return;
			const [, id, mode, syncSig, syncEncoded] = request;
			const reply = (result: object): void => ctx.ui.notify(REFRESH_RESULT_PREFIX + Buffer.from(JSON.stringify({ id, ...result })).toString("base64"), "info");
			let failed = false;
			if (syncSig && syncEncoded) {
				if (!syncToken || !verifySyncSignature(syncToken, id, syncEncoded, syncSig)) return;
				let decoded: unknown;
				try {
					const json = Buffer.from(syncEncoded, "base64").toString("utf8");
					if (json.length > MAX_SYNC_JSON_CHARS) return reply({ failed: true });
					decoded = JSON.parse(json);
				} catch {
					return reply({ failed: true });
				}
				if (!Array.isArray(decoded)) return reply({ failed: true });
				const incoming = parseServerRows(decoded, false);
				if (incoming.length !== decoded.length) return reply({ failed: true });
				const nextServers = [...servers.filter(server => server.shared), ...incoming];
				const nextById = new Map(nextServers.map(server => [server.id, server]));
				if (nextById.size !== nextServers.length) return reply({ failed: true });
				for (const prev of servers) {
					const next = nextById.get(prev.id);
					if (next && prev.address === next.address && prev.api === next.api && prev.key === next.key) continue;
					answers.delete(prev.id);
					serverStatuses.delete(prev.id);
					try { pi.unregisterProvider(prev.id); } catch { return reply({ failed: true }); }
				}
				publishServers(nextServers);
			}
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
			// An edit can precede discovery by several refreshes. Only rebind the still-selected exact model.
			const current = ctx.model;
			if (current && serverById.has(current.provider) && ctx.isIdle()) {
				const updated = ctx.modelRegistry.find(current.provider, current.id);
				if (updated && localModelRoute(updated) && (updated.baseUrl !== current.baseUrl || updated.api !== current.api)) {
					try { if (!await pi.setModel(updated)) failed = true; } catch { failed = true; }
				}
			}
			reply({ ...result, ...(failed && { failed }) });
		},
	});
}
