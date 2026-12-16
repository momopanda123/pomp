using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Hosting;
using Pomp.Internal;
using Pomp.Ui;

namespace Pomp.Features
{
    /// <summary>
    /// Workspace chat ownership in <c>.pomp/local/chat-tabs.json</c>. Older manifests kept the initial chat outside the tab list.
    /// Agent/team conversations retain their partners and tab order. The OMP extension reads these entries too (lib/conversation-partner.ts).
    /// </summary>
    internal sealed class ConversationTabStore
    {
        internal const string FileName = "chat-tabs.json";
        /// <summary>The file's size (no conversation count limit); past it the closed conversations listed first are forgotten first.</summary>
        internal const int MaxBytes = 1024 * 1024;
        private static readonly object Gate = new object();
        private readonly string dataDirectory;
        private readonly IPompLogger logger;
        public ConversationTabStore(string dataDirectory, IPompLogger logger) { this.dataDirectory = dataDirectory; this.logger = logger; }

        internal sealed class Entry
        {
            public string SessionId { get; set; } = "";
            public ConversationPartnerPayload Partner { get; set; } = new ConversationPartnerPayload();
            // An additional tab has its own stable identity even across /new and branches.
            public string? Slot { get; set; }
            public bool Open { get; set; }
        }
        internal sealed class Snapshot
        {
            public string? StoredMain { get; set; }
            public string? Main => IsLegacyId(StoredMain) ? null : StoredMain;
            public bool MainOpen { get; set; } = true;
            // Only a visible tab selection moves this pointer, never a background engine starting a turn.
            public string? Selected { get; set; }
            // Keep older, non-native rows on disk without exposing them as sessions or counting them as open tabs.
            public List<JToken>? OtherRows { get; set; }
            public List<Entry> Conversations { get; } = new List<Entry>();
        }

        public Snapshot Read(string root) { lock (Gate) return Load(FileFor(root)); }

        /// <summary>Adopt pre-roster conversations without renaming journals or stealing an already selected agent's tab.</summary>
        internal Snapshot PrepareWorkspace(string root, ConversationPartnerPayload? initial, Func<ConversationPartnerPayload, bool> available)
        {
            lock (Gate)
            {
                var file = FileFor(root); var data = Load(file);
                var changed = false;
                foreach (var row in data.Conversations)
                {
                    if (row.Partner.Kind == "main" && initial != null) { row.Partner = Copy(initial); changed = true; }
                    if (row.Open && !available(row.Partner))
                    {
                        row.Open = false;
                        if (data.Selected == row.SessionId) data.Selected = null;
                        changed = true;
                    }
                }
                if (initial != null && data.Main is string id)
                {
                    var previous = data.Conversations.FirstOrDefault(e => e.SessionId == id);
                    if (previous == null)
                    {
                        var existing = data.Conversations.FirstOrDefault(e => e.Open && e.Slot == null && Same(e.Partner, initial));
                        previous = new Entry { SessionId = id, Partner = Copy(initial), Open = data.MainOpen && (existing == null || data.Selected == null) };
                        if (previous.Open && existing != null) existing.Open = false;
                        data.Conversations.Insert(0, previous);
                    }
                    if (previous.Open && data.Selected == null) data.Selected = previous.SessionId;
                    data.StoredMain = null;
                    changed = true;
                }
                if (data.Main == null && data.MainOpen && data.Conversations.Any(e => e.Open))
                {
                    data.MainOpen = false;
                    changed = true;
                }
                if (changed) Write(file, data);
                return data;
            }
        }

        /// <summary>The partner of a conversation of the workspace <paramref name="root"/>; the main conversation when it is not an agent or team conversation.</summary>
        public ConversationPartnerPayload Get(string root, string? sessionId)
        {
            var entry = Read(root).Conversations.FirstOrDefault(e => e.SessionId == sessionId);
            return entry == null ? new ConversationPartnerPayload() : Copy(entry.Partner);
        }

        /// <summary>The partners of all agent and team conversations of the workspace, by conversation id (one read for a whole list).</summary>
        public Dictionary<string, ConversationPartnerPayload> All(string root) =>
            Read(root).Conversations.ToDictionary(e => e.SessionId, e => Copy(e.Partner), StringComparer.Ordinal);

        /// <summary>The conversation of the open tab of <paramref name="partner"/>, or null.</summary>
        public string? OpenSession(string root, ConversationPartnerPayload partner) =>
            Read(root).Conversations.FirstOrDefault(e => e.Open && e.Slot == null && Same(e.Partner, partner))?.SessionId;

        /// <summary>Only an actual page selection changes this marker, never a background engine starting or finishing a turn.</summary>
        public Snapshot Select(string root, string? sessionId, bool requireOpenRow = false, string? closeSessionId = null)
        {
            lock (Gate)
            {
                var file = FileFor(root); var data = Load(file);
                var selected = data.Conversations.FirstOrDefault(e => e.Open && e.SessionId == sessionId && e.SessionId != closeSessionId)?.SessionId;
                if (requireOpenRow && selected == null)
                    throw new InvalidOperationException(PompLanguage.Pick("탭을 찾을 수 없어요.", "The tab was not found."));
                var changed = false;
                if (closeSessionId != null)
                {
                    var closed = data.Conversations.FirstOrDefault(e => e.SessionId == closeSessionId);
                    if (closed != null && closed.Open) { closed.Open = false; changed = true; }
                }
                if (data.Selected != selected)
                {
                    data.Selected = selected; changed = true;
                }
                if (changed) Write(file, data);
                return data;
            }
        }

        /// <summary>
        /// <paramref name="sessionId"/> became the current conversation. <paramref name="assign"/> (an agent or team) makes it that partner's new
        /// conversation. A listed conversation becomes its partner's tab's current conversation (the tab keeps its place; the conversation it had
        /// stays listed with its partner); any other conversation becomes the Default tab's. Returns the conversation's partner.
        /// </summary>
        public ConversationPartnerPayload Observe(string root, string sessionId, ConversationPartnerPayload? assign, string? slot = null,
            ConversationPartnerPayload? unlisted = null)
        {
            Check(sessionId);
            lock (Gate)
            {
                var file = FileFor(root); var data = Load(file);
                // A running partner often reports the conversation already open in exactly this slot.
                // Its owner, order and selected marker have not changed: do not rewrite the manifest.
                var entry = data.Conversations.FirstOrDefault(e => e.SessionId == sessionId);
                if (entry == null && assign == null) assign = unlisted;
                if (entry?.Open == true && data.Main != sessionId && (slot == null || slot == entry.Slot)
                    && (assign == null || assign.Kind == "main" || Same(assign, entry.Partner))) return Copy(entry.Partner);
                if ((assign != null && assign.Kind != "main" && (entry == null || !Same(entry.Partner, assign)))
                    || (slot != null && entry?.Slot != slot))
                {
                    if (entry != null) data.Conversations.Remove(entry);
                    entry = new Entry { SessionId = sessionId, Partner = Copy(assign ?? entry?.Partner ?? new ConversationPartnerPayload()), Slot = slot };
                }
                if (entry == null)
                {
                    if (data.Main == sessionId && data.MainOpen) return new ConversationPartnerPayload();
                    data.StoredMain = sessionId;
                    data.MainOpen = true;
                }
                else
                {
                    var wasOpen = entry.Open && data.Conversations.Contains(entry);
                    var replaced = data.Conversations.FirstOrDefault(e => e.Open && e != entry && (entry.Slot == null
                        ? e.Slot == null && Same(e.Partner, entry.Partner) : e.Slot == entry.Slot));
                    entry.Open = true;
                    if (!wasOpen)
                    {
                        // Keep the tab in place when its engine changes conversation.
                        data.Conversations.Remove(entry);
                        if (replaced != null)
                        {
                            if (data.Selected == replaced.SessionId) data.Selected = sessionId;
                            replaced.Open = false; data.Conversations.Insert(data.Conversations.IndexOf(replaced), entry);
                        }
                        else data.Conversations.Add(entry);
                    }
                    if (data.Main == sessionId) data.StoredMain = null;
                    if (data.Main == null) data.MainOpen = false;
                }
                Write(file, data);
                return entry == null ? new ConversationPartnerPayload() : Copy(entry.Partner);
            }
        }

        /// <summary>Closes the tab of <paramref name="sessionId"/>; the conversation stays in the list with its partner.</summary>
        public void Close(string root, string sessionId)
        {
            lock (Gate)
            {
                var file = FileFor(root); var data = Load(file);
                var entry = data.Conversations.FirstOrDefault(e => e.Open && e.SessionId == sessionId);
                if (entry == null || !entry.Open) return;
                if (data.Selected == sessionId) data.Selected = null;
                entry.Open = false;
                if (!data.MainOpen && !data.Conversations.Any(e => e.Open)) data.MainOpen = true;
                Write(file, data);
            }
        }

        /// <summary>Moves an open tab before or after another open tab, preserving order across restarts.</summary>
        public bool Reorder(string root, string sessionId, string targetSessionId, bool after)
        {
            if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(targetSessionId) || sessionId == targetSessionId) return false;
            lock (Gate)
            {
                var file = FileFor(root); var data = Load(file);
                var source = data.Conversations.FirstOrDefault(e => e.Open && e.SessionId == sessionId);
                var target = data.Conversations.FirstOrDefault(e => e.Open && e.SessionId == targetSessionId);
                if (source == null || target == null || ReferenceEquals(source, target)) return false;
                var oldIndex = data.Conversations.IndexOf(source);
                data.Conversations.RemoveAt(oldIndex);
                var targetIndex = data.Conversations.IndexOf(target);
                var insertAt = after ? targetIndex + 1 : targetIndex;
                data.Conversations.Insert(insertAt, source);
                if (insertAt == oldIndex) return false;
                Write(file, data);
                return true;
            }
        }

        /// <summary>Remove the ownership record of a deleted conversation.</summary>
        public void Remove(string root, string sessionId)
        {
            lock (Gate)
            {
                var file = FileFor(root); var data = Load(file);
                var removed = data.Conversations.RemoveAll(e => e.SessionId == sessionId) > 0;
                if (data.Main == sessionId) { data.StoredMain = null; removed = true; }
                if (data.Selected == sessionId) { data.Selected = null; removed = true; }
                if (!data.MainOpen && !data.Conversations.Any(e => e.Open)) { data.MainOpen = true; removed = true; }
                if (removed) Write(file, data);
            }
        }

        private static bool Same(ConversationPartnerPayload a, ConversationPartnerPayload b) => a.Kind == b.Kind && a.Id == b.Id;
        private static ConversationPartnerPayload Copy(ConversationPartnerPayload value) => new ConversationPartnerPayload { Kind = value.Kind, Id = value.Id };
        private static bool IsLegacyId(string? id) => id?.StartsWith("antigravity-acp:", StringComparison.Ordinal) == true;
        private static void Check(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 256 || sessionId.Any(char.IsControl) || IsLegacyId(sessionId)) throw new ArgumentException("Invalid native conversation id.");
        }
        private string FileFor(string root) => ProjectData.File(string.IsNullOrWhiteSpace(root) ? Path.Combine(dataDirectory, "workspace") : root, FileName);

        private static JObject Serialize(Snapshot data)
        {
            var rows = new JArray();
            foreach (var entry in data.Conversations)
            {
                var row = new JObject { ["sessionId"] = entry.SessionId, ["partner"] = new JObject { ["kind"] = entry.Partner.Kind, ["id"] = entry.Partner.Id }, ["open"] = entry.Open };
                if (entry.Slot != null) row["slot"] = entry.Slot;
                rows.Add(row);
            }
            if (data.OtherRows != null) rows.Add(data.OtherRows);
            var obj = new JObject { ["version"] = 1, ["main"] = data.StoredMain, ["selected"] = data.Selected, ["conversations"] = rows };
            if (!data.MainOpen) obj["mainOpen"] = false;
            return obj;
        }
        private static void Write(string file, Snapshot data)
        {
            var json = Serialize(data).ToString(Formatting.None);
            var length = Encoding.UTF8.GetByteCount(json);
            while (length > MaxBytes - 64 && data.Conversations.FirstOrDefault(e => !e.Open) is Entry stale)
            {
                data.Conversations.Remove(stale); json = Serialize(data).ToString(Formatting.None);
                length = Encoding.UTF8.GetByteCount(json);
            }
            if (length > MaxBytes) throw new InvalidDataException("Chat tab store exceeds its byte budget.");
            ProjectData.CheckDirectPath(file);
            AtomicFile.WriteAllText(file, json);
        }
        private Snapshot Load(string file)
        {
            var data = new Snapshot();
            try
            {
                ProjectData.CheckDirectPath(file); if (!File.Exists(file)) return data;
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length > MaxBytes) throw new InvalidDataException("Chat tab store exceeds its byte budget.");
                using var text = new StreamReader(stream, Encoding.UTF8, true);
                using var reader = new JsonTextReader(text) { MaxDepth = 8, DateParseHandling = DateParseHandling.None };
                var root = JObject.Load(reader);
                if (reader.Read() || (int?)root["version"] != 1 || root["conversations"] is not JArray rows) throw new InvalidDataException("Invalid chat tab store.");
                var main = root["main"];
                if (main != null && main.Type != JTokenType.Null)
                {
                    var id = main.Type == JTokenType.String ? (string?)main : null;
                    if (!IsLegacyId(id)) Check(id ?? "");
                    data.StoredMain = id;
                }
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var row in rows)
                {
                    var id = (string?)(row as JObject)?["sessionId"];
                    if (IsLegacyId(id) || (row["backend"]?.Type == JTokenType.String && (string?)row["backend"] != "omp"))
                    {
                        (data.OtherRows ??= new List<JToken>()).Add(row);
                        continue;
                    }
                    var kind = (string?)row["partner"]?["kind"]; var target = (string?)row["partner"]?["id"];
                    var slot = (string?)row["slot"];
                    if (id == null || row["open"]?.Type != JTokenType.Boolean
                        || (slot != null && !Guid.TryParseExact(slot, "N", out _))
                        || !(kind == "main" && slot != null && target == null || (kind == "agent" || kind == "team") && AgentRoster.IsValidName(target ?? "")))
                        throw new InvalidDataException("Invalid chat tab entry.");
                    Check(id); if (!seen.Add(id)) throw new InvalidDataException("Duplicate chat tab entry.");
                    data.Conversations.Add(new Entry { SessionId = id, Partner = new ConversationPartnerPayload { Kind = kind!, Id = target }, Slot = slot, Open = (bool)row["open"]! });
                }
                if (root["mainOpen"]?.Type == JTokenType.Boolean) data.MainOpen = (bool)root["mainOpen"]!;
                if (root["selected"]?.Type == JTokenType.String && data.Conversations.Any(e => e.Open && e.SessionId == (string?)root["selected"]))
                    data.Selected = (string?)root["selected"];
                if (!data.MainOpen && !data.Conversations.Any(e => e.Open)) data.MainOpen = true;
                return data;
            }
            catch (Exception ex) { logger.Warn("Chat tab store was reset: " + ex.Message); return new Snapshot(); }
        }

        internal sealed class AcpMeta
        {
            public Dictionary<string, string> Titles { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
            public HashSet<string> Hidden { get; } = new HashSet<string>(StringComparer.Ordinal);
        }

        private string AcpMetaFile(string root) => ProjectData.File(string.IsNullOrWhiteSpace(root) ? Path.Combine(dataDirectory, "workspace") : root, "acp-sessions.json");

        internal AcpMeta ReadAcpMeta(string root) { lock (Gate) return LoadAcpMeta(AcpMetaFile(root)); }

        internal string? GetAcpTitle(string root, string? sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId)) return null;
            lock (Gate) return LoadAcpMeta(AcpMetaFile(root)).Titles.TryGetValue(sessionId!, out var title) ? title : null;
        }

        internal void SetAcpTitle(string root, string sessionId, string title)
        {
            if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 256 || sessionId.Any(char.IsControl))
                throw new ArgumentException("Invalid ACP session id.");
            lock (Gate)
            {
                var file = AcpMetaFile(root);
                var meta = LoadAcpMeta(file);
                meta.Titles[sessionId] = title;
                meta.Hidden.Remove(sessionId);
                WriteAcpMeta(file, meta);
            }
        }

        internal void HideAcpSession(string root, string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 256 || sessionId.Any(char.IsControl))
                throw new ArgumentException("Invalid ACP session id.");
            lock (Gate)
            {
                var file = AcpMetaFile(root);
                var meta = LoadAcpMeta(file);
                meta.Hidden.Add(sessionId);
                meta.Titles.Remove(sessionId);
                WriteAcpMeta(file, meta);
            }
        }

        private AcpMeta LoadAcpMeta(string file)
        {
            var meta = new AcpMeta();
            try
            {
                ProjectData.CheckDirectPath(file);
                if (!File.Exists(file)) return meta;
                var text = File.ReadAllText(file, Encoding.UTF8);
                var obj = JObject.Parse(text);
                if (obj["titles"] is JObject titles)
                    foreach (var p in titles.Properties())
                        if (p.Value.Type == JTokenType.String && !string.IsNullOrWhiteSpace((string?)p.Value))
                            meta.Titles[p.Name] = (string)p.Value!;
                if (obj["hidden"] is JArray hidden)
                    foreach (var item in hidden)
                        if (item.Type == JTokenType.String && !string.IsNullOrWhiteSpace((string?)item))
                            meta.Hidden.Add((string)item!);
            }
            catch (Exception ex) { logger.Warn("ACP session metadata was reset: " + ex.Message); }
            return meta;
        }

        private static void WriteAcpMeta(string file, AcpMeta meta)
        {
            var titles = new JObject();
            foreach (var pair in meta.Titles) titles[pair.Key] = pair.Value;
            var obj = new JObject
            {
                ["version"] = 1,
                ["titles"] = titles,
                ["hidden"] = new JArray(meta.Hidden.OrderBy(x => x, StringComparer.Ordinal)),
            };
            ProjectData.CheckDirectPath(file);
            AtomicFile.WriteAllText(file, obj.ToString(Formatting.None));
        }
    }
}
