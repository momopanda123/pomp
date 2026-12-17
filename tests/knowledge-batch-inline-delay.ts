// Loaded only by knowledge-batch-inline.mjs. Run the real handler and tokenizer against a
// per-request copy of the loopback model, without changing the engine's shared registry.
import type { ExtensionAPI } from "@oh-my-pi/pi-coding-agent";
import inlineAssistant from "../src/Pomp.OmpExtension/extensions/inline.ts";

export default function delayedInline(pi: ExtensionAPI): void {
  let advance: (() => void) | undefined;
  pi.registerCommand("pomp-inline-advance", {
    description: "Release the held lookup or replace the model during authorization",
    handler: async () => {
      if (!advance) throw new Error("No inline request to advance");
      advance();
      advance = undefined;
    },
  });
  inlineAssistant({
    ...pi, on: pi.on.bind(pi),
    registerCommand: (_, command) => pi.registerCommand("pomp-inline-delayed", {
      ...command,
      handler: async (args, ctx) => {
        const request = JSON.parse(Buffer.from(args, "base64").toString("utf8"));
        if (request.mode !== "knowledge-batch") return command.handler(args, ctx);
        const registered = ctx.models.resolve(request.model);
        if (!registered) throw new Error("Loopback model not registered");
        let model = { ...registered };
        const getApiKey = async () => {
          const key = await ctx.modelRegistry.getApiKey(registered);
          if (request.instruction === "credentials" || request.instruction === "notes") {
            const held = Promise.withResolvers<void>();
            advance = () => {
              if (request.instruction === "credentials") model.baseUrl += "/changed";
              held.resolve();
            };
            ctx.ui.notify("pomp-held-key:" + request.id, "info");
            await held.promise;
          } else if (request.instruction === "count") {
            // Force the local count path. Change API at its first await, not during key lookup.
            Object.defineProperty(model, "contextWindow", { get() {
              queueMicrotask(() => { model.api = "openai-responses"; });
              return 4096;
            } });
          } else if (request.instruction === "refresh") {
            advance = () => { model = { ...model, baseUrl: `${model.baseUrl}/replaced` }; };
          }
          return key;
        };
        return command.handler(args, Object.create(ctx, {
          models: { value: { resolve: () => model } }, modelRegistry: { value: { getApiKey } },
        }));
      },
    }),
  });
}
