/**
 * Rewrites an outgoing Chat Completions payload to truly disable thinking on models using `qwenTemplateReasoningEffort: true`.
 * omp's built-in serializer falls back to the lowest effort with `enable_thinking: true` even when thinking is `off`.
 */
export function disableQwenReasoningPayload(payload: unknown): unknown {
	if (!payload || typeof payload !== "object" || Array.isArray(payload)) return payload;
	const body: Record<string, unknown> = { ...(payload as Record<string, unknown>) };
	delete body.reasoning_effort;
	body.enable_thinking = false;
	if (body.chat_template_kwargs && typeof body.chat_template_kwargs === "object" && !Array.isArray(body.chat_template_kwargs)) {
		const kwargs: Record<string, unknown> = { ...(body.chat_template_kwargs as Record<string, unknown>) };
		delete kwargs.reasoning_effort;
		kwargs.enable_thinking = false;
		body.chat_template_kwargs = kwargs;
	} else {
		body.chat_template_kwargs = { enable_thinking: false };
	}
	return body;
}
