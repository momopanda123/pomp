/**
 * pomp Google AI Ultra quota (omp extension module, for `omp usage` only; ProviderSetup.NewUsageLaunch loads it, never the chat package).
 *
 * omp's own reader asks once per account but reports a refused sign-in like an outage, does not say that every model of the account
 * uses the one monthly allowance, and answers a cancelled query with "no usage". This wraps that reader and adds the three. When an
 * omp no longer has these modules the extension does not load and omp's own reader answers.
 */
import type { ExtensionAPI } from "@oh-my-pi/pi-coding-agent";
import { ProviderHttpError } from "@oh-my-pi/pi-ai/error";
import { googleAiUltraUsageProvider as reader } from "@oh-my-pi/pi-ai/usage/google-ai-ultra";

export default function googleAiUltraUsage(pi: ExtensionAPI): void {
	pi.registerProvider(reader.id, {
		usage: {
			...reader,
			// Part of omp's cache key: a report of omp's own reader is not taken for one of these.
			cacheVersion: 1000 + (reader.cacheVersion ?? 0),
			async fetchUsage(params, ctx) {
				let status = 0;
				const report = await reader.fetchUsage(params, {
					...ctx,
					fetch: async (input, init) => {
						const response = await ctx.fetch(input, init);
						status = response.status;
						return response;
					},
				});
				params.signal?.throwIfAborted();
				if (!report && (status === 401 || status === 403)) throw new ProviderHttpError(`Google AI Ultra usage endpoint returned ${status}`, status);
				return report && Array.isArray(report.limits)
					? { ...report, limits: report.limits.map(limit => ({ ...limit, scope: { ...limit.scope, shared: true } })) }
					: report;
			},
		},
	});
}
