import type { ExtensionContext } from "@oh-my-pi/pi-coding-agent";

/** The UI calls that carry POMP's hidden messages to the host. */
export type HostUi = Pick<ExtensionContext["ui"], "notify" | "confirm">;

const key = Symbol.for("pomp.hostUi");
const shared: { main?: HostUi } = ((globalThis as typeof globalThis & { [key]?: { main?: HostUi } })[key] ??= {});

/**
 * The main conversation's UI, for a subagent's events too: its own UI does nothing. omp runs an extension once per session, so the
 * channel is kept on `globalThis`, which the main session and the subagents on its thread share.
 */
export function hostUi(ctx: Pick<ExtensionContext, "agent" | "ui">): HostUi {
	if (ctx.agent?.kind !== "sub") shared.main = ctx.ui;
	return shared.main ?? ctx.ui;
}
