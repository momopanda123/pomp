using System;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;
using Pomp.Internal;
namespace Pomp.Features
{
    /// <summary>
    /// The token count of one model call, defined exactly as the engine defines the tokens of an agent run (the "tokens" the Agents tab
    /// shows for a member): input + output + cache writes. Cache reads are left out on purpose: with prompt caching every call reads the
    /// whole cached context again, so summing them says nothing about work done. When a provider reports only a total (none of the three),
    /// that total is used.
    /// </summary>
    internal static class MessageUsage
    {
        private const double Limit = 1e12;
        private static double Field(JObject usage, params string[] names)
        {
            foreach (var name in names)
            {
                var value = usage[name];
                if (value == null || (value.Type != JTokenType.Integer && value.Type != JTokenType.Float)) continue;
                var number = (double)value;
                if (double.IsNaN(number) || double.IsInfinity(number) || number <= 0) return 0;
                return Math.Min(number, Limit);
            }
            return 0;
        }
        /// <summary>
        /// The estimated output tokens a cut-off message streamed beyond what its <c>usage</c> says; 0 for any other message. A provider
        /// sends the final count with the end of its stream: a stopped or failed call keeps only the few tokens reported at its start.
        /// </summary>
        public static long UnreportedOutput(JObject? message)
        {
            if (message.GetString("stopReason") is not ("aborted" or "error") || message!["content"] is not { } content) return 0;
            var written = content.Type == JTokenType.String ? PompSession.EstimateTokens((string?)content)
                : (content as JArray ?? new JArray()).OfType<JObject>().Sum(block => PompSession.EstimateTokens(block.GetString("type") switch
                {
                    "text" => block.GetString("text"),
                    "thinking" => block.GetString("thinking"),
                    "toolCall" => block["arguments"]?.ToString(Formatting.None),
                    _ => null,
                }));
            var reported = message["usage"] is JObject usage ? (long)Field(usage, "output", "output_tokens", "outputTokens") : 0;
            // The estimate can be well above a real count (Korean, code): a report of the same order is the better number.
            return reported >= written / 3 ? 0 : written - reported;
        }
        /// <summary>The tokens of the <c>usage</c> object of an assistant message; 0 when it is missing or has no usable numbers.</summary>
        public static long Tokens(JToken? usage)
        {
            if (usage is not JObject fields) return 0;
            var counted = Field(fields, "input", "input_tokens", "inputTokens") + Field(fields, "output", "output_tokens", "outputTokens") + Field(fields, "cacheWrite", "cache_write", "cacheWriteTokens");
            if (counted <= 0) counted = Field(fields, "totalTokens", "total_tokens");
            return (long)Math.Min(counted, Limit);
        }
        /// <summary>
        /// What the message uses of a Persistent token limit: the provider's total, else every part it reports. Unlike
        /// <see cref="Tokens"/> this counts cache reads: a long tool loop spends most of its tokens there.
        /// </summary>
        public static long BudgetTokens(JToken? usage)
        {
            if (usage is not JObject fields) return 0;
            var counted = Field(fields, "totalTokens", "total_tokens");
            if (counted <= 0)
                counted = Field(fields, "input", "input_tokens", "inputTokens") + Field(fields, "output", "output_tokens", "outputTokens") +
                    Field(fields, "cacheRead", "cache_read", "cacheReadTokens") + Field(fields, "cacheWrite", "cache_write", "cacheWriteTokens");
            return (long)Math.Min(counted, Limit);
        }
    }
}
