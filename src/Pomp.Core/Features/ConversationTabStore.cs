using System;
using System.Collections.Generic;
using System.Globalization;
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
        internal static object StoreGate => Gate;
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
            internal string? SourceHash { get; set; }
            public string? StoredMain { get; set; }
            public string? Main => StoredMain;
            public bool MainOpen { get; set; } = true;
            // Only a visible tab selection moves this pointer, never a background engine starting a turn.
            public string? Selected { get; set; }
            public List<Entry> Conversations { get; } = new List<Entry>();
        }

        public Snapshot Read(string root) { lock (Gate) return Restore(FileFor(root), forWrite: false) ?? new Snapshot(); }

        private Snapshot? Restore(string file, bool forWrite)
        {
            try { return Load(file, forWrite); }
            catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
            {
                // Startup must reach the file-update check even if ownership could not be restored.
                logger.Warn("Could not restore chat tabs: " + ex.Message);
                return null;
            }
        }

        /// <summary>Adopt pre-roster conversations without renaming journals or stealing an already selected agent's tab.</summary>
        internal Snapshot PrepareWorkspace(string root, ConversationPartnerPayload? initial, Func<ConversationPartnerPayload, bool> available)
        {
            lock (Gate)
            {
                var file = FileFor(root);
                var data = Restore(file, forWrite: true);
                if (data == null) return new Snapshot();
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
            ConversationPartnerPayload? unlisted = null, bool replaceSlot = false)
        {
            Check(sessionId);
            lock (Gate)
            {
                var file = FileFor(root); var data = Load(file);
                // A running partner often reports the conversation already open in exactly this slot.
                // Its owner, order and selected marker have not changed: do not rewrite the manifest.
                var entry = data.Conversations.FirstOrDefault(e => e.SessionId == sessionId);
                if (entry == null && assign == null) assign = unlisted;
                var slotMatches = replaceSlot ? entry?.Slot == slot : (slot == null || slot == entry?.Slot);
                if (entry?.Open == true && data.Main != sessionId && slotMatches
                    && (assign == null || assign.Kind == "main" || Same(assign, entry.Partner))) return Copy(entry.Partner);
                if ((assign != null && assign.Kind != "main" && (entry == null || !Same(entry.Partner, assign)))
                    || (replaceSlot ? entry?.Slot != slot : (slot != null && entry?.Slot != slot)))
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

        /// <summary>Records ownership for a hidden background session without opening a tab or changing the active selection.</summary>
        public ConversationPartnerPayload ObserveBackground(string root, string sessionId, ConversationPartnerPayload? partner)
        {
            Check(sessionId);
            lock (Gate)
            {
                var file = FileFor(root); var data = Load(file);
                var entry = data.Conversations.FirstOrDefault(e => e.SessionId == sessionId);
                if (entry != null) return Copy(entry.Partner);
                if (partner == null || partner.Kind == "main") return new ConversationPartnerPayload();
                entry = new Entry { SessionId = sessionId, Partner = Copy(partner), Open = false };
                data.Conversations.Add(entry);
                Write(file, data);
                return Copy(entry.Partner);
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
        private static bool ValidId(string? id) => !string.IsNullOrWhiteSpace(id) && id!.Length <= 256 && !id.Any(char.IsControl);
        private static void Check(string sessionId)
        {
            if (!ValidId(sessionId)) throw new ArgumentException("Invalid native conversation id.");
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
            var obj = new JObject { ["main"] = data.StoredMain, ["selected"] = data.Selected, ["conversations"] = rows };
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
            LocalStoreJson.Write(file, json, MaxBytes, data.SourceHash);
        }
        private static Snapshot Load(string file, bool forWrite = true)
        {
            ProjectData.CheckDirectPath(file);
            string? hash = null;
            var root = forWrite ? LocalStoreJson.Read(file, MaxBytes, true, out hash) : StoreJson.Read(file, MaxBytes, 8);
            if (root == null) return new Snapshot();
            if (LegacyStoreUpdates.CountLegacyChatTabs(root) > 0)
                throw new InvalidOperationException(PompLanguage.Pick("대화 탭 파일 형식을 먼저 업데이트해 주세요.", "Update the chat tab file format first."));
            var data = ValidateCurrent(root);
            data.SourceHash = hash;
            return data;
        }

        internal static Snapshot ValidateCurrent(JObject obj)
        {
            if (obj["conversations"] is not JArray rows || obj["mainOpen"]?.Type is not (null or JTokenType.Boolean)
                || obj["main"]?.Type is not (null or JTokenType.Null or JTokenType.String)
                || obj["selected"]?.Type is not (null or JTokenType.Null or JTokenType.String))
                throw new InvalidDataException("Invalid chat tab store.");
            var data = new Snapshot { StoredMain = (string?)obj["main"], MainOpen = (bool?)obj["mainOpen"] ?? true };
            var selected = (string?)obj["selected"];
            if (data.StoredMain != null && !ValidId(data.StoredMain) || selected != null && !ValidId(selected))
                throw new InvalidDataException("Invalid chat tab id.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (row is not JObject || row["sessionId"] is not JValue { Value: string id } || !ValidId(id)
                    || row["open"]?.Type != JTokenType.Boolean || row["partner"] is not JObject partner
                    || partner["kind"] is not JValue { Value: string kind } || partner["id"]?.Type is not (null or JTokenType.Null or JTokenType.String)
                    || row["slot"]?.Type is not (null or JTokenType.String))
                    throw new InvalidDataException("Invalid chat tab entry.");
                var target = (string?)partner["id"];
                var slot = (string?)row["slot"];
                if (slot != null && !Guid.TryParseExact(slot, "N", out _)
                    || !(kind == "main" && slot != null && target == null || (kind == "agent" || kind == "team") && AgentRoster.IsValidName(target ?? "")))
                    throw new InvalidDataException("Invalid chat tab partner.");
                if (!seen.Add(id)) throw new InvalidDataException("Duplicate chat tab entry.");
                var open = (bool)row["open"]!;
                if (open && id == selected) data.Selected = id;
                data.Conversations.Add(new Entry { SessionId = id, Partner = new ConversationPartnerPayload { Kind = kind, Id = target }, Slot = slot, Open = open });
            }
            if (!data.Conversations.Any(e => e.Open)) data.MainOpen = true;
            else if (data.Main == null && obj["mainOpen"] == null) data.MainOpen = false;
            return data;
        }

        internal sealed class AcpMeta
        {
            internal string? SourceHash { get; set; }
            public Dictionary<string, string> Titles { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
            public HashSet<string> Hidden { get; } = new HashSet<string>(StringComparer.Ordinal);
            public Dictionary<string, DateTime> ActivityUtc { get; } = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            /// <summary>What a list needs without the CLI, for the sessions it reported or that were opened here.</summary>
            public Dictionary<string, AcpSessionRow> Sessions { get; } = new Dictionary<string, AcpSessionRow>(StringComparer.Ordinal);
            /// <summary>The CLI has reported its sessions: a closed conversation missing from <see cref="Sessions"/> is gone there.</summary>
            internal bool Listed { get; set; }

            /// <summary>The user's name, else the first question, else the CLI's own title (made from POMP's instructions).</summary>
            public string? TitleOf(string id)
            {
                if (Titles.TryGetValue(id, out var title)) return title;
                return Sessions.TryGetValue(id, out var row) ? row.Question ?? row.Title : null;
            }
        }

        internal sealed class AcpSessionRow
        {
            public string? Title { get; set; }
            public string? Question { get; set; }
            public DateTime? UpdatedUtc { get; set; }
            /// <summary>Reported by the CLI; kept with the other message times (<see cref="AcpMeta.ActivityUtc"/>).</summary>
            public DateTime? LastMessageUtc { get; set; }
        }

        /// <summary>Replaces the CLI's part of the known sessions; first questions stay.</summary>
        internal void RememberAcpSessions(string root, IReadOnlyDictionary<string, AcpSessionRow> listed)
        {
            lock (Gate)
            {
                var file = AcpMetaFile(root);
                var meta = LoadAcpMeta(file, forWrite: true);
                var changed = !meta.Listed;
                meta.Listed = true;
                // A CLI may not report a session that has only just begun.
                var open = new HashSet<string>(Read(root).Conversations.Where(e => e.Open).Select(e => e.SessionId), StringComparer.Ordinal);
                foreach (var gone in meta.Sessions.Keys.Where(id => !listed.ContainsKey(id) && !open.Contains(id)).ToList()) changed |= meta.Sessions.Remove(gone);
                foreach (var pair in listed)
                {
                    if (!ValidId(pair.Key) || meta.Hidden.Contains(pair.Key)) continue;
                    if (pair.Value.LastMessageUtc is DateTime message && !(meta.ActivityUtc.TryGetValue(pair.Key, out var saved) && saved >= message))
                    {
                        meta.ActivityUtc[pair.Key] = message;
                        changed = true;
                    }
                    if (!meta.Sessions.TryGetValue(pair.Key, out var row)) { meta.Sessions[pair.Key] = row = new AcpSessionRow(); changed = true; }
                    changed |= row.Title != pair.Value.Title || row.UpdatedUtc != pair.Value.UpdatedUtc;
                    row.Title = pair.Value.Title;
                    row.UpdatedUtc = pair.Value.UpdatedUtc;
                }
                if (changed) WriteAcpMeta(file, meta);
            }
        }

        /// <summary>
        /// The rows of the ACP conversations known here, the same whichever conversation asks. <paramref name="active"/> is listed even
        /// before the CLI reports it.
        /// </summary>
        internal List<JObject> ListAcpSessions(string root, string? active)
        {
            var meta = ReadAcpMeta(root);
            var saved = Read(root).Conversations;
            var ids = new HashSet<string>(meta.Sessions.Keys, StringComparer.Ordinal);
            ids.UnionWith(saved.Where(e => PompSession.IsAcpId(e.SessionId) && (e.Open || !meta.Listed)).Select(e => e.SessionId));
            if (PompSession.IsAcpId(active)) ids.Add(active!);
            var rows = new List<JObject>();
            foreach (var id in ids)
            {
                if (meta.Hidden.Contains(id) && id != active) continue;
                meta.Sessions.TryGetValue(id, out var known);
                var activity = meta.ActivityUtc.TryGetValue(id, out var at) ? at : (DateTime?)null;
                var row = new JObject { ["id"] = id, ["sessionId"] = id, ["title"] = meta.TitleOf(id), ["current"] = id == active };
                if (meta.Titles.TryGetValue(id, out var name)) row["name"] = name;
                if ((known?.UpdatedUtc ?? activity) is DateTime modified) row["modifiedUtc"] = modified.ToString("O", CultureInfo.InvariantCulture);
                if (activity is DateTime last) row["activityUtc"] = last.ToString("O", CultureInfo.InvariantCulture);
                rows.Add(row);
            }
            return rows;
        }

        private string AcpMetaFile(string root) => ProjectData.File(string.IsNullOrWhiteSpace(root) ? Path.Combine(dataDirectory, "workspace") : root, "acp-sessions.json");

        internal AcpMeta ReadAcpMeta(string root) { lock (Gate) return RestoreAcpMeta(AcpMetaFile(root)); }

        internal string? GetAcpTitle(string root, string? sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId)) return null;
            lock (Gate) return RestoreAcpMeta(AcpMetaFile(root)).Titles.TryGetValue(sessionId!, out var title) ? title : null;
        }

        private AcpMeta RestoreAcpMeta(string file)
        {
            try { return LoadAcpMeta(file, forWrite: false); }
            catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
            {
                logger.Warn("Could not restore ACP session metadata: " + ex.Message);
                return new AcpMeta();
            }
        }

        // Older clients replay undated messages. Seed those once from the pre-load listing;
        // after that, only a timestamp from a chat bubble can advance the saved time.
        internal void RememberAcpActivity(string root, string sessionId, DateTime? messageUtc, DateTime? fallbackUtc, string? question = null)
        {
            var reported = messageUtc ?? fallbackUtc;
            if (reported == null && string.IsNullOrEmpty(question)) return;
            try
            {
                lock (Gate)
                {
                    var file = AcpMetaFile(root);
                    var meta = LoadAcpMeta(file, forWrite: true);
                    if (meta.Hidden.Contains(sessionId)) return;
                    var changed = false;
                    if (reported is DateTime time && !(meta.ActivityUtc.TryGetValue(sessionId, out var previous) && (!messageUtc.HasValue || previous >= time)))
                    {
                        meta.ActivityUtc[sessionId] = time;
                        changed = true;
                    }
                    if (!meta.Sessions.TryGetValue(sessionId, out var row)) { meta.Sessions[sessionId] = row = new AcpSessionRow(); changed = true; }
                    if (!string.IsNullOrEmpty(question) && row.Question != question) { row.Question = question; changed = true; }
                    if (changed) WriteAcpMeta(file, meta);
                }
            }
            catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
            {
                logger.Warn("Could not remember ACP conversation activity: " + ex.Message);
            }
        }

        internal void SetAcpTitle(string root, string sessionId, string title)
        {
            if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 256 || sessionId.Any(char.IsControl))
                throw new ArgumentException("Invalid ACP session id.");
            lock (Gate)
            {
                var file = AcpMetaFile(root);
                var meta = LoadAcpMeta(file, forWrite: true);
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
                var meta = LoadAcpMeta(file, forWrite: true);
                meta.Hidden.Add(sessionId);
                meta.Titles.Remove(sessionId);
                meta.ActivityUtc.Remove(sessionId);
                meta.Sessions.Remove(sessionId);
                WriteAcpMeta(file, meta);
            }
        }

        private static AcpMeta LoadAcpMeta(string file, bool forWrite = false)
        {
            ProjectData.CheckDirectPath(file);
            string? hash = null;
            var obj = forWrite ? LocalStoreJson.Read(file, MaxBytes, true, out hash) : StoreJson.Read(file, MaxBytes, 8);
            var meta = new AcpMeta { SourceHash = hash };
            if (obj == null) return meta;
            if (obj["titles"] is not JObject titles || obj["hidden"] is not JArray hidden)
                throw new InvalidDataException("Invalid ACP session metadata.");
            foreach (var p in titles.Properties())
            {
                if (!ValidId(p.Name) || p.Value is not JValue { Value: string title })
                    throw new InvalidDataException("Invalid ACP session title.");
                meta.Titles.Add(p.Name, title);
            }
            foreach (var item in hidden)
                if (item is not JValue { Value: string id } || !ValidId(id) || !meta.Hidden.Add(id) || meta.Titles.ContainsKey(id))
                    throw new InvalidDataException("Invalid hidden ACP session.");
            if (obj["activityUtc"] is JObject activity)
                foreach (var p in activity.Properties())
                    if (ValidId(p.Name) && RecentSessionStore.TimestampUtc(p.Value) is DateTime stamp)
                        meta.ActivityUtc[p.Name] = stamp;
            meta.Listed = obj.GetBool("listed") == true;
            if (obj["sessions"] is JObject sessions)
                foreach (var p in sessions.Properties())
                    if (ValidId(p.Name) && p.Value is JObject row)
                        meta.Sessions[p.Name] = new AcpSessionRow
                        {
                            Title = row.GetString("title"), Question = row.GetString("question"), UpdatedUtc = RecentSessionStore.TimestampUtc(row["updatedUtc"]),
                        };
            return meta;
        }

        private static void WriteAcpMeta(string file, AcpMeta meta)
        {
            var titles = new JObject();
            foreach (var pair in meta.Titles) titles[pair.Key] = pair.Value;
            var obj = new JObject
            {
                ["titles"] = titles,
                ["hidden"] = new JArray(meta.Hidden.OrderBy(x => x, StringComparer.Ordinal)),
            };
            if (meta.ActivityUtc.Count != 0)
            {
                var activity = new JObject();
                foreach (var pair in meta.ActivityUtc) activity[pair.Key] = new DateTimeOffset(pair.Value).ToUnixTimeMilliseconds();
                obj["activityUtc"] = activity;
            }
            if (meta.Listed) obj["listed"] = true;
            if (meta.Sessions.Count != 0)
            {
                var sessions = new JObject();
                foreach (var pair in meta.Sessions)
                {
                    var row = new JObject();
                    if (pair.Value.Title != null) row["title"] = pair.Value.Title;
                    if (pair.Value.Question != null) row["question"] = pair.Value.Question;
                    if (pair.Value.UpdatedUtc is DateTime updated) row["updatedUtc"] = new DateTimeOffset(updated).ToUnixTimeMilliseconds();
                    sessions[pair.Key] = row;
                }
                obj["sessions"] = sessions;
            }
            var text = obj.ToString(Formatting.None);
            // Cached data may never crowd a title or a hidden session out of the bounded store.
            foreach (var cached in new[] { "activityUtc", "sessions" })
                if (Encoding.UTF8.GetByteCount(text) > MaxBytes && obj.Remove(cached))
                {
                    if (cached == "sessions") obj.Remove("listed");
                    text = obj.ToString(Formatting.None);
                }
            LocalStoreJson.Write(file, text, MaxBytes, meta.SourceHash);
        }
    }
}
