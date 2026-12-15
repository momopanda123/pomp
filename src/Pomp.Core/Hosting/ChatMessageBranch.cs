using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Internal;
using Pomp.Json;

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
            BuildPath(all, since);
        }

        internal ChatMessageBranch(IEnumerable<JObject> entries, string? leafId, string? since = null)
        {
            var all = new Dictionary<string, JObject>(StringComparer.Ordinal);
            foreach (var row in entries)
            {
                if (row == null || !(row.GetString("id") is string id) || id.Length == 0 || all.ContainsKey(id)) throw InvalidTree();
                all.Add(id, row);
            }
            Leaf = leafId;
            BuildPath(all, since);
        }

        private void BuildPath(Dictionary<string, JObject> all, string? since)
        {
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

        internal sealed class DiskEntries
        {
            public readonly List<JObject> Entries = new List<JObject>();
            public readonly Dictionary<string, int> Index = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly List<string> RecentIds = new List<string>();
            public string? LastActiveLeaf;
        }

        /// <summary>
        /// Streams a session JSONL file from disk, compacting bulky non-display fields (tool outputs, thinking signatures,
        /// compaction/usage records) while preserving every user prompt, active-branch link, and the verbatim tail.
        /// Used when a large conversation would exceed omp's RPC transport ceiling.
        /// </summary>
        internal static DiskEntries ReadDiskEntries(string sessionFile, int keepVerbatimTail = 64, int maxToolResultChars = 4000, int maxToolArgChars = 1500)
        {
            var result = new DiskEntries();
            var verbatim = new Queue<JObject>(keepVerbatimTail + 1);
            var recent = new Queue<string>(16);
            using var stream = new FileStream(sessionFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                JObject row;
                // A prompt can be an ISO date; its text must survive exactly as it does over RPC.
                try { row = PompJson.ParseObject(line); }
                catch (JsonException) { continue; }
                var type = row.GetString("type");
                if (type == "session" || type == "title") continue;
                var id = row.GetString("id");
                if (string.IsNullOrEmpty(id) || row.Property("parentId") == null) continue;
                result.LastActiveLeaf = row.GetString("activeLeafId") ?? id;
                if (result.Index.TryGetValue(id!, out var existing))
                    result.Entries[existing] = row;
                else
                {
                    result.Index.Add(id!, result.Entries.Count);
                    result.Entries.Add(row);
                }
                if (recent.Count == 16) recent.Dequeue();
                recent.Enqueue(id!);
                verbatim.Enqueue(row);
                if (verbatim.Count > keepVerbatimTail)
                    CompactDiskEntry(verbatim.Dequeue(), maxToolResultChars, maxToolArgChars);
            }
            result.RecentIds.AddRange(recent);
            return result;
        }

        private static void CompactDiskEntry(JObject row, int maxToolResultChars, int maxToolArgChars)
        {
            var type = row.GetString("type");
            if (type == "message" && row["message"] is JObject msg)
            {
                var role = msg.GetString("role");
                if (role == "user") return; // Keep user prompts verbatim (retry, images, request files, attachments).
                if (role == "toolResult")
                {
                    var toolName = msg.GetString("toolName");
                    var keepDetails = toolName == "yield" || toolName == "task" || toolName == "wait";
                    if (!keepDetails)
                    {
                        var text = JsonExtensions.ExtractText(msg);
                        var compact = new JObject
                        {
                            ["role"] = "toolResult",
                            ["toolCallId"] = msg["toolCallId"],
                            ["toolName"] = msg["toolName"],
                            ["isError"] = msg["isError"],
                            ["timestamp"] = msg["timestamp"],
                            ["content"] = text.Length == 0
                                ? new JArray()
                                : new JArray(new JObject { ["type"] = "text", ["text"] = TextUtil.Truncate(text, maxToolResultChars) }),
                        };
                        row["message"] = compact;
                    }
                    return;
                }
                if (role == "assistant")
                {
                    var compact = new JObject { ["role"] = "assistant" };
                    CopyProperty(msg, compact, "timestamp");
                    CopyProperty(msg, compact, "stopReason");
                    CopyProperty(msg, compact, "errorMessage");
                    CopyProperty(msg, compact, "duration");
                    CopyProperty(msg, compact, "model");
                    CopyProperty(msg, compact, "provider");
                    CopyProperty(msg, compact, "responseId");
                    CopyProperty(msg, compact, "attribution");
                    if (msg.GetObject("usage") is JObject usage && usage["output"] != null)
                        compact["usage"] = new JObject { ["output"] = usage["output"]!.DeepClone() };
                    if (msg["content"] is JValue str && str.Type == JTokenType.String)
                        compact["content"] = str.DeepClone();
                    else if (msg["content"] is JArray blocks)
                    {
                        var kept = new JArray();
                        foreach (var block in blocks.OfType<JObject>())
                        {
                            var blockType = block.GetString("type");
                            if (blockType == "text")
                            {
                                var text = block.GetString("text");
                                if (!string.IsNullOrEmpty(text)) kept.Add(new JObject { ["type"] = "text", ["text"] = text });
                            }
                            else if (block.IsNarration())
                            {
                                var text = block.GetString("thinking") ?? block.GetString("text");
                                if (!string.IsNullOrEmpty(text)) kept.Add(new JObject { ["type"] = "thinking", ["narration"] = true, ["thinking"] = text });
                            }
                            else if (blockType == "toolCall")
                            {
                                var call = new JObject { ["type"] = "toolCall" };
                                CopyProperty(block, call, "id");
                                CopyProperty(block, call, "name");
                                if (block["arguments"] is JObject args) call["arguments"] = JsonExtensions.Compact(args, maxToolArgChars);
                                kept.Add(call);
                            }
                        }
                        compact["content"] = kept;
                    }
                    row["message"] = compact;
                    return;
                }
                if (role == "custom" && msg.GetString("customType") is "advisor" or "pomp-relay" or "async-result") return;
                msg.Remove("content");
                msg.Remove("details");
                return;
            }
            if (type == "custom" && row.GetString("customType") == "tool_execution_start") return;
            if (type == "custom_message" && row.GetString("customType") is "async-result" or "advisor" or "pomp-relay") return;
            // Metadata / compaction / usage entries only participate in parentId walking.
            var keep = new HashSet<string>(StringComparer.Ordinal) { "id", "parentId", "type", "activeLeafId" };
            foreach (var prop in row.Properties().ToList())
                if (!keep.Contains(prop.Name)) prop.Remove();
        }

        private static void CopyProperty(JObject source, JObject target, string name)
        {
            if (source[name] is JToken value && value.Type != JTokenType.Null) target[name] = value.DeepClone();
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

        internal static JObject? AcpRecord(JObject row)
        {
            var message = row.GetString("type") == "message" ? row.GetObject("message") : row;
            if (row.GetString("type") != "custom_message" && message.GetString("role") != "custom") return null;
            var details = message.GetString("customType") == PompSession.RelayCustomType ? message.GetObject("details") : null;
            return details.GetString("kind") == "acp" && details.GetString("relayId") != null ? details : null;
        }

        // Both journal shapes also occur as role=custom in get_messages_page. Older records have
        // only the displayed question and final answer; newer ones retain a part per visible bubble.
        internal static IEnumerable<(string Role, string Text, JObject? Part)> AcpMessages(JObject record)
        {
            if (record["parts"] is JArray parts && parts.Count > 0 && parts[0] is JObject first && first.GetString("role") == "user" &&
                parts.All(p => p is JObject part && part.GetString("role") is "user" or "assistant" && part.GetString("text") != null))
            {
                foreach (var part in parts.OfType<JObject>()) yield return (part.GetString("role")!, part.GetString("text")!, part);
                yield break;
            }
            yield return ("user", record.GetString("text") ?? "", null);
            if (record.GetString("answer") is string answer) yield return ("assistant", answer, null);
        }

        // A branch hook can intervene. Confirm the conversation the engine actually loaded before resubmitting anything.
        public bool HasCut(ChatMessageBranch source, JObject target, bool includeTarget, JObject? appended = null)
        {
            static bool IsBubble(JObject row) => (row.GetString("type") == "message" && row["message"].GetString("role") is "user" or "assistant") || AcpRecord(row) != null;
            using var actual = Path.Where(IsBubble).GetEnumerator();
            foreach (var row in source.Path)
            {
                if (ReferenceEquals(row, target) && !includeTarget)
                {
                    if (appended != null && (!actual.MoveNext() || AcpRecord(actual.Current) is not JObject saved ||
                        saved.GetString("relayId") != appended.GetString("relayId") || saved.GetString("answer") != appended.GetString("answer") ||
                        !AcpMessages(saved).Select(m => (m.Role, m.Text)).SequenceEqual(AcpMessages(appended).Select(m => (m.Role, m.Text))))) return false;
                    return !actual.MoveNext();
                }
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
