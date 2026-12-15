using System;
using System.Globalization;
using Newtonsoft.Json.Linq;
using Pomp.Internal;
using Pomp.Ui;

namespace Pomp.AgentClients
{
    // ACP usage_update is a snapshot of the session window. PromptResult.usage is billed
    // across model calls; its input/total counts are not the current context occupancy.
    internal static class AcpUsage
    {
        private static long? Count(JToken? token)
        {
            if (token?.Type != JTokenType.Integer) return null;
            try
            {
                var count = (long)token;
                return count is >= 0 and <= 9007199254740991L ? count : null;
            }
            catch (OverflowException) { return null; }
        }

        private static JObject? Vendor(JObject? frame) => frame.GetObject("_meta").GetObject("antigravity");

        internal static long? Window(JObject? model)
        {
            static long? Size(JObject? data) => Count(data?["contextWindow"]) ?? Count(data?["contextLength"])
                ?? Count(data?["contextWindowSize"]) ?? Count(data?["maxContextTokens"]);
            var size = Size(model) ?? Size(Vendor(model)) ?? Size(model.GetObject("_meta"));
            return size > 0 ? size : null;
        }

        internal static ContextUsagePayload? Context(JObject frame)
        {
            // Only an explicitly named context may use the tokens/contextWindow form.
            // usage.inputTokens and _meta.antigravity.turnUsage include earlier model calls.
            static ContextUsagePayload? Read(JObject? data, bool context = false)
            {
                if (data == null) return null;
                var used = Count(data["used"]) ?? (context ? Count(data["tokens"]) : null);
                var size = Count(data["size"]) ?? Window(data);
                if (used.HasValue) return Snapshot(used.Value, size ?? 0, false);
                // A limit on its own is useful; a malformed counter is not a capacity announcement.
                return data["used"] == null && data["tokens"] == null && size > 0 &&
                    (context || data.GetString("sessionUpdate") == "usage_update") ? Snapshot(0, size.Value, false) : null;
            }
            return Read(frame) ?? Read(frame.GetObject("contextUsage"), context: true)
                ?? Read(Vendor(frame).GetObject("contextUsage"), context: true) ?? Read(frame.GetObject("usage"));
        }

        internal static ContextUsagePayload Snapshot(long tokens, long size, bool estimated) => new ContextUsagePayload
        {
            Tokens = tokens, ContextWindow = size, Percent = size > 0 ? 100.0 * tokens / size : 0,
            Estimated = estimated ? true : null,
        };

        internal static long? TurnTokens(JObject frame)
        {
            var usage = Vendor(frame).GetObject("turnUsage") ?? frame.GetObject("usage");
            return Count(usage?["totalTokens"]) ?? (Count(usage?["inputTokens"]) + Count(usage?["outputTokens"]))
                ?? Count(usage?["outputTokens"]);
        }

        internal static long? Output(JObject frame)
        {
            var output = MessageOutput(frame) ?? Count(Vendor(frame).GetObject("turnUsage")?["outputTokens"]);
            return output > 0 ? output : null;
        }

        internal static long? MessageOutput(JObject frame)
        {
            var output = Count(frame.GetObject("usage")?["outputTokens"]);
            return output > 0 ? output : null;
        }

        internal static double? Duration(JObject frame)
        {
            var duration = frame.GetDouble("generationDurationMs") ?? Vendor(frame).GetDouble("generationDurationMs");
            return duration > 0 && !double.IsInfinity(duration.Value) ? duration : null;
        }

        internal static long? Timestamp(JObject update)
        {
            var token = update["timestamp"] ?? update["createdAt"] ?? update.GetObject("_meta")?["timestamp"] ?? Vendor(update)?["timestamp"];
            if (token?.Type == JTokenType.String && (string?)token is { Length: >= 19 and <= 40 } value && value[4] == '-' && value[7] == '-' &&
                DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var stamp))
                return stamp.ToUnixTimeMilliseconds();
            var milliseconds = Count(token);
            return milliseconds is > 0 and <= 8640000000000000L ? milliseconds : null;
        }
    }
}
