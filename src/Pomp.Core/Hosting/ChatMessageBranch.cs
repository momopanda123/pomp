using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using Pomp.Internal;

namespace Pomp.Hosting
{
    // get_entries is append order (including abandoned branches). Only leaf → parent links identify this conversation.
    internal sealed class ChatMessageBranch
    {
        private readonly Dictionary<string, JObject> _requests = new Dictionary<string, JObject>(StringComparer.Ordinal);
        private readonly Dictionary<(string?, long?), List<JObject>> _byStamp = new Dictionary<(string?, long?), List<JObject>>();
        public readonly Dictionary<string, JObject> Entries = new Dictionary<string, JObject>(StringComparer.Ordinal);
        public readonly List<JObject> Path = new List<JObject>();
        public string? Leaf { get; }

        public ChatMessageBranch(JObject data, string? since = null)
        {
            if (!(data["entries"] is JArray entries) || data.Property("leafId") == null) throw InvalidTree();
            var all = new Dictionary<string, JObject>(StringComparer.Ordinal);
            foreach (var item in entries)
            {
                if (!(item is JObject row) || !(row.GetString("id") is string id) || id.Length == 0 || all.ContainsKey(id)) throw InvalidTree();
                all.Add(id, row);
            }
            Leaf = data.GetString("leafId");
            for (var id = Leaf; id != since;)
            {
                if (id == null || !all.TryGetValue(id, out var row) || Entries.ContainsKey(id) || row.Property("parentId") == null) throw InvalidTree();
                Path.Add(row); Entries.Add(id, row); id = row.GetString("parentId");
            }
            Path.Reverse();
            JObject? user = null;
            foreach (var row in Path)
            {
                if (row.GetString("type") != "message" || !(row["message"] is JObject message)) continue;
                var role = message.GetString("role");
                if (role == "user" && !IsUserRequest(message)) continue;
                if (role == "user") user = row;
                if (role != "user" && role != "assistant") continue;
                if (user != null) _requests.Add(row.GetString("id")!, user);
                var stamp = message.GetLong("timestamp");
                if (!stamp.HasValue) continue;
                var key = (role, stamp);
                if (!_byStamp.TryGetValue(key, out var rows)) _byStamp.Add(key, rows = new List<JObject>());
                rows.Add(row);
            }
        }

        private static InvalidOperationException InvalidTree() => new InvalidOperationException("Cannot establish the active conversation branch.");
        public JObject? RequestFor(string entryId) => _requests.TryGetValue(entryId, out var request) ? request : null;

        // Stream ids (msg-N) are ephemeral. Require the engine timestamp AND complete content, including tool arguments;
        // siblings, duplicate text and provider retries are never resolved by a displayed index or a best match.
        public JObject? Match(JObject message)
        {
            if (!_byStamp.TryGetValue((message.GetString("role"), message.GetLong("timestamp")), out var rows)) return null;
            JObject? match = null;
            foreach (var row in rows)
            {
                var candidate = (JObject)row["message"]!;
                if (!JToken.DeepEquals(message["content"], candidate["content"]) || message.GetString("model") != candidate.GetString("model")
                    || message.GetString("provider") != candidate.GetString("provider") || message.GetString("responseId") != candidate.GetString("responseId")
                    || message.GetString("stopReason") != candidate.GetString("stopReason") || message.GetString("attribution") != candidate.GetString("attribution")
                    || message.GetString("errorMessage") != candidate.GetString("errorMessage")) continue;
                if (match != null) return null;
                match = row;
            }
            return match;
        }

        public IEnumerable<JObject> Messages(bool includeTeamResults = false)
        {
            foreach (var row in Path)
            {
                if (row.GetString("type") == "message" && row["message"] is JObject message) yield return message;
                else if (row.GetString("type") == "custom" && row.GetString("customType") == "tool_execution_start")
                    yield return row; // A process can exit after the tool starts but before the assistant message is persisted.
                else if (includeTeamResults && row.GetString("type") == "custom_message" && row.GetString("customType") == "async-result")
                {
                    var stamp = row.GetString("timestamp");
                    yield return new JObject { ["role"] = "custom", ["customType"] = "async-result", ["content"] = row["content"],
                        ["details"] = row["details"], ["display"] = row["display"], ["attribution"] = row["attribution"],
                        ["timestamp"] = DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
                            ? at.ToUnixTimeMilliseconds() : row["timestamp"] };
                }
                else if (row.GetString("type") == "custom_message" && (row.GetString("customType") == "advisor" || row.GetString("customType") == "pomp-relay"))
                    yield return new JObject { ["role"] = "custom", ["customType"] = row["customType"], ["details"] = row["details"], ["display"] = row["display"], ["timestamp"] = row["timestamp"] };
            }
        }

        // A branch hook can intervene. Confirm the conversation the engine actually loaded before resubmitting anything.
        public bool HasCut(ChatMessageBranch source, JObject target, bool includeTarget)
        {
            static bool IsBubble(JObject row) => row.GetString("type") == "message" && (row["message"].GetString("role") == "user" || row["message"].GetString("role") == "assistant");
            using var actual = Path.Where(IsBubble).GetEnumerator();
            foreach (var row in source.Path)
            {
                if (ReferenceEquals(row, target) && !includeTarget) return !actual.MoveNext();
                if (IsBubble(row) && (!actual.MoveNext() || actual.Current.GetString("id") != row.GetString("id"))) return false;
                if (ReferenceEquals(row, target)) return !actual.MoveNext();
            }
            return false;
        }

        internal static bool IsUserRequest(JObject message) => message.GetString("role") == "user" && message.GetBool("synthetic") != true && message.GetString("attribution") != "agent" && message["parentIrc"] == null;

        public static string? RequestText(JObject? message)
        {
            if (message == null || !IsUserRequest(message)) return null;
            if (message["content"]?.Type == JTokenType.String) return (string?)message["content"];
            if (!(message["content"] is JArray blocks) || blocks.Any(block => !(block is JObject b) || (b.GetString("type") != "text" && b.GetString("type") != "image")
                || (b.GetString("type") == "image" && (string.IsNullOrEmpty(b.GetString("data")) || string.IsNullOrEmpty(b.GetString("mimeType"))))
                || (b.GetString("type") == "text" && b["text"]?.Type != JTokenType.String))) return null;
            return string.Concat(blocks.OfType<JObject>().Where(block => block.GetString("type") == "text").Select(block => (string?)block["text"]));
        }

        public static bool CanRetry(JObject? request)
        {
            var raw = RequestText(request?["message"] as JObject);
            // Never reinterpret an archived literal as an executable slash command.
            return raw != null && !raw.TrimStart().StartsWith("/", StringComparison.Ordinal) && (raw.Length != 0 || request?["message"]?["content"] is JArray parts && parts.Any(block => block is JObject b && b.GetString("type") == "image"));
        }

        public static JArray? Images(JObject? message)
        {
            if (!(message?["content"] is JArray blocks)) return null;
            JArray? images = null;
            foreach (var block in blocks.OfType<JObject>()) if (block.GetString("type") == "image") (images ??= new JArray()).Add(block);
            return images;
        }
    }
}
