/**
 * pomp provider metadata (omp extension module).
 *
 * `/pomp-provider-meta <request id>` tells the host what omp's own sign-in list does not (`get_login_providers` answers id, name,
 * available and authenticated only), read from the compiled catalog rules of the omp that is running:
 *
 *   storedUnder   sign-in entries whose credential is stored under another provider: [id, provider]
 *   apiKeys       entries that only take a pasted API key, with the variable omp reads it from: [id, name, variable]
 *   selfHosted    API-key entries that are a model server the user runs: [id, name]
 *   keyVariables  every provider omp reads a key for from the environment, however it signs in: [id, variable]
 *
 * The rows are everything the host offers a key for: one it does not find here is gone or signs in another way. So an entry omp has
 * turned off (its service shut down) is not among the API keys.
 *
 * The answer is a `pomp-provider-meta:` notification (base64 JSON), never a transcript entry. The rules are internal to omp: when
 * they are missing or changed shape the answer is `{ requestId, unavailable: true }` and the host keeps what it knows. Lists without
 * any API key are an answer only when every rule they come from was recognized.
 *
 * The host's sign-in helper loads only this module and sets POMP_SETUP_BASE_URL: omp starts its RPC mode only with a usable model, which
 * nobody has before the first sign-in, so a placeholder model at that (closed) address is registered there. It is never prompted.
 */
import type { ExtensionAPI } from "@oh-my-pi/pi-coding-agent";
import { isPompHost } from "../lib/vs-state.ts";

export const RESULT_PREFIX = "pomp-provider-meta:";
const REQUEST_ID = /^[a-f0-9]{32}$/;
// The host's own rules for what it passes on: a provider id of `login`, and a variable name it may put into an omp launch.
const PROVIDER_ID = /^[a-z0-9][a-z0-9.-]{0,63}$/;
const VARIABLE_NAME = /^(?!POMP_)[A-Z][A-Z0-9_]{1,63}$/;
/** The kinds of sign-in that take no key. Another kind may be a new one, or the API keys' under a new name. */
const ACCOUNT_LOGINS: readonly unknown[] = ["oauth-code", "device-code", "custom"];

export interface ProviderMeta {
	storedUnder: [id: string, storeAs: string][];
	apiKeys: [id: string, name: string, envVar: string][];
	selfHosted: [id: string, name: string][];
	keyVariables: [id: string, envVar: string][];
}

/** The part of omp's compiled catalog rules read here. Every value is checked before it is used. */
interface CatalogRules { auth?: { providers?: unknown }; providers?: unknown; endpointTypes?: unknown }
type AuthEntry = {
	id?: unknown; name?: unknown; storeAs?: unknown; login?: { kind?: unknown }; env?: { vars?: unknown[]; hook?: unknown };
	/** Why omp turned the provider off, and from when (Unix ms; absent: always). */
	disabled?: unknown; disabledFrom?: unknown;
} | null;
type ProviderEntry = { id?: unknown; envVars?: unknown[]; seed?: unknown; discovery?: unknown } | null;

/** omp's compiled catalog rules, or null when this omp does not offer them. */
export async function loadRules(): Promise<unknown> {
	// Internal engine modules, not part of the extension API: imported at run time so a moved module cannot stop the extension from loading.
	try {
		const module = await import("@oh-my-pi/pi-catalog/compat/rules.json") as CatalogRules & { default?: CatalogRules };
		const rules = module.default ?? module;
		if (rules.auth && rules.providers) return rules;
	} catch { /* The packaged omp serves only the typed accessors below. */ }
	try {
		const [catalog, auth] = await Promise.all([
			import("@oh-my-pi/pi-catalog/compat/providers"),
			import("@oh-my-pi/pi-catalog/compat/auth"),
		]) as unknown as [{ providerEntries(): unknown; endpointTypes(): unknown }, { authProviders(): unknown }];
		return { auth: { providers: auth.authProviders() }, providers: catalog.providerEntries(), endpointTypes: catalog.endpointTypes() };
	} catch { return null; }
}

const matches = (value: unknown, pattern: RegExp): value is string => typeof value === "string" && pattern.test(value);
/** omp neither lists nor uses such a provider (its own rule, `providerDisabledReason`). */
const isTurnedOff = (entry: NonNullable<AuthEntry>): boolean =>
	Boolean(entry.disabled) && !(typeof entry.disabledFrom === "number" && entry.disabledFrom > Date.now());
const isName = (value: unknown): value is string => typeof value === "string" && !!value.trim() && value.length <= 200 && !/[\r\n]/.test(value);

/** The rows the host uses; an entry it could not use is left out. Null when the rules do not have the expected shape. */
export function extractProviderMeta(rules: unknown): ProviderMeta | null {
	const { auth, providers, endpointTypes } = (rules ?? {}) as CatalogRules;
	const declared = auth?.providers;
	if (!Array.isArray(declared) || !providers || typeof providers !== "object" || !endpointTypes || typeof endpointTypes !== "object") return null;
	const providerOf = new Map((Object.values(providers) as ProviderEntry[]).map(provider => [provider?.id, provider]));
	const readsVariables = [...providerOf.values()].some(provider => typeof provider?.envVars?.[0] === "string");
	// omp reads variables for nearly all of its providers: none means they are declared in another way now.
	if (providerOf.size > 0 && !readsVariables) return null;
	// Nor does every provider lack a sign-in: then it is declared in another way too.
	if (!(declared as AuthEntry[]).some(entry => entry?.login?.kind === "api-key" || ACCOUNT_LOGINS.includes(entry?.login?.kind))) return null;
	const meta: ProviderMeta = { storedUnder: [], apiKeys: [], selfHosted: [], keyVariables: [] };
	const entries = (declared as AuthEntry[])
		.filter((entry): entry is NonNullable<AuthEntry> & { id: string } => matches(entry?.id, PROVIDER_ID))
		.sort((a, b) => (a.id < b.id ? -1 : a.id > b.id ? 1 : 0));
	for (const entry of entries) {
		if (isTurnedOff(entry)) continue;
		const { id } = entry;
		if (matches(entry.storeAs, PROVIDER_ID)) meta.storedUnder.push([id, entry.storeAs]);
		const provider = providerOf.get(id);
		const envVar = provider?.envVars?.[0] ?? entry.env?.vars?.[0];
		const usable = matches(envVar, VARIABLE_NAME);
		if (usable) meta.keyVariables.push([id, envVar]);
		const name = entry.name ?? id;
		if (!isName(name)) continue;
		// omp has no sign-in for some providers: a key is all they need when omp knows their models and finds no credentials in its own
		// way (Azure needs an address, Bedrock a region).
		const keyOnly = entry.login === undefined && !entry.env?.hook && Boolean(provider?.seed || provider?.discovery);
		if (entry.login?.kind !== "api-key" && !keyOnly) continue;
		if (Object.hasOwn(endpointTypes, id)) { meta.selfHosted.push([id, name]); continue; }
		// Without a usable variable the host cannot hand the key to omp: the entry stays a sign-in tile with omp's own prompt.
		if (usable) meta.apiKeys.push([id, name, envVar]);
	}
	const declaredIds = new Set(declared.map((entry: AuthEntry) => entry?.id));
	for (const [id, provider] of providerOf) {
		const envVar = provider?.envVars?.[0];
		if (!declaredIds.has(id) && matches(id, PROVIDER_ID) && matches(envVar, VARIABLE_NAME)) meta.keyVariables.push([id, envVar]);
	}
	meta.keyVariables.sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0));
	if (meta.apiKeys.length > 0) return meta;
	// The host stops using every key it saved: only for rules that say so, not for rules this module cannot read.
	const recognized = readsVariables && declared.length > 0 && (declared as AuthEntry[]).every(entry =>
		matches(entry?.id, PROVIDER_ID) && (entry.login === undefined || ACCOUNT_LOGINS.includes(entry.login?.kind) ||
			(entry.login?.kind === "api-key" && (isTurnedOff(entry) || Object.hasOwn(endpointTypes, entry.id)))));
	return recognized ? meta : null;
}

export default function providerMeta(pi: ExtensionAPI, load: () => Promise<unknown> = loadRules): void {
	if (!isPompHost()) return;
	const setupUrl = process.env.POMP_SETUP_BASE_URL;
	if (setupUrl) {
		pi.registerProvider("pomp-setup", {
			baseUrl: setupUrl,
			api: "openai-completions",
			apiKey: "pomp-setup-placeholder",
			models: [{
				id: "setup", name: "POMP setup", reasoning: false, input: ["text"],
				cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0 }, contextWindow: 8192, maxTokens: 1024,
			}],
		});
	}
	pi.registerCommand("pomp-provider-meta", {
		description: "POMP: read sign-in provider metadata",
		handler: async (args, ctx) => {
			const requestId = args.trim();
			if (!REQUEST_ID.test(requestId) || ctx.agent?.kind === "sub") return;
			let meta: ProviderMeta | null = null;
			try { meta = extractProviderMeta(await load()); } catch { /* unknown rules shape */ }
			const payload = meta ? { requestId, ...meta } : { requestId, unavailable: true };
			ctx.ui.notify(RESULT_PREFIX + Buffer.from(JSON.stringify(payload)).toString("base64"), "info");
		},
	});
}
