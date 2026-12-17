using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;
using Pomp.Adapters;
using Pomp.Hosting;
using Slot = Pomp.Features.KnowledgeStorageLayout.Slot;

namespace Pomp.Features
{
    /// <summary>The only legacy importer. A plan is a snapshot, never authority to overwrite or send a file.</summary>
    internal sealed class KnowledgeMigrationService
    {
        private readonly string root;
        private readonly Slot[] slots;

        internal KnowledgeMigrationService(string data, string root, string? home)
        {
            this.root = Path.GetFullPath(root);
            // Same lease order as KnowledgeStore.MutateWith. Publish local exclusions before any new body.
            slots = new[] { KnowledgeStorageLayout.Project(data, root), KnowledgeStorageLayout.User(home),
                KnowledgeStorageLayout.Sessions(data, root), KnowledgeStorageLayout.Order(data, root) };
            KnowledgeStore.CheckSeparate(slots[0].Current, slots[1].Current);
        }

        internal sealed record Pending(Slot Slot, string Source, string Hash, bool Share, JArray Rows);

        internal sealed class Plan
        {
            internal readonly List<Pending> Files = new List<Pending>();
            internal readonly Dictionary<string, string> Issues = new Dictionary<string, string>();
            internal readonly Dictionary<string, JArray> Current = new Dictionary<string, JArray>();
            internal readonly List<Slot> Finish = new List<Slot>();
            internal string? Id;
            internal bool LocalOnly => Id == null && Files.Count != 0 && !Issues.ContainsKey("project") && !Issues.ContainsKey("user");
            internal bool SelectionPending => Issues.ContainsKey(KnowledgeSelection.Shape.Folder) || Files.Any(p => p.Slot.Kind == KnowledgeSelection.Shape.Folder);

            // Do not include parser messages: they may quote names, text or other fields of an unconfirmed file.
            internal JObject? View(bool deferred, bool running)
            {
                if (Files.Count == 0 && Issues.Count == 0 && !running) return null;
                var blocked = new JArray();
                var view = new JObject { ["blocked"] = blocked, ["deferred"] = deferred, ["running"] = running };
                if (Id != null) view["planId"] = Id;
                foreach (var file in Files)
                {
                    if (!file.Slot.Body) { view["localPending"] = true; continue; }
                    blocked.Add(file.Slot.Kind);
                    view[file.Slot.Kind] = file.Rows.Count;
                    if (file.Share) view["share"] = true;
                }
                foreach (var kind in Issues.Keys)
                    if (kind is "project" or "user") blocked.Add(kind); else view["localPending"] = true;
                if (Issues.Count > 0) view["error"] = string.Join(" · ", Issues.Values.Distinct());
                return view;
            }
        }

        // A normal writer may initialize a scope whose most recent source is valid and empty. Do not relay
        // parser errors from an unconfirmed source to a page or a proposing agent.
        internal static bool IsEmpty(string path, WorkspaceJsonFile.Shape shape)
        {
            try { return WorkspaceJsonFile.At(path, shape).ReadLocked().Count == 0; }
            catch (InvalidOperationException) { return false; }
        }

        /// <summary>Pure inspection, including when only a legacy local selection or display order remains.</summary>
        internal Plan Inspect()
        {
            var result = new Plan();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var slot in slots)
            {
                try
                {
                    if (Slot.Exists(slot.Target))
                    {
                        var rows = slot.Current.ReadLocked();
                        result.Current[slot.Kind] = rows;
                        if (slot.Body)
                            foreach (var row in rows)
                                if (!ids.Add((string)row["id"]!))
                                    result.Issues["project"] = result.Issues["user"] = KnowledgeStore.DuplicateIdProblem;
                        if (Slot.Exists(slot.Marker) && Encoding.UTF8.GetString(ToolResourceFiles.Read(slot.Marker, 256)).StartsWith("creating:", StringComparison.Ordinal))
                            result.Finish.Add(slot);
                        continue;
                    }
                    if (slot.Source() is not { } source) continue;
                    var snapshot = ToolResourceFiles.Examine(source.Path, source.Shape.MaxBytes);
                    if (snapshot.Unreadable) throw new InvalidDataException(snapshot.Problem);
                    var previous = WorkspaceJsonFile.Parse(snapshot.Text, source.Shape);
                    if (slot.Body && previous.Count == 0) continue; // Empty is final: do not try an earlier generation.
                    var converted = source.Shape == KnowledgeStore.V1Shape ? FromEntries(previous) : previous;
                    if (slot.Body)
                        foreach (var row in converted.OfType<JObject>())
                        {
                            row["mode"] ??= (bool?)row["default"] == true ? KnowledgeStore.ModePinned : KnowledgeStore.ModeManual;
                            row.Remove("default");
                            row["scope"] = slot.Kind;
                        }
                    result.Files.Add(new Pending(slot, source.Path, snapshot.Hash!, source.Share, converted));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException
                    or ArgumentException or NotSupportedException or OverflowException or Newtonsoft.Json.JsonException or FormatException)
                {
                    result.Issues[slot.Kind] = ScopeLabel(slot.Kind) + ": " + (ex is NotSupportedException
                        ? PompLanguage.Pick("POMP 업데이트 필요", "Update POMP") : PompLanguage.Pick("파일 확인·복구 필요", "Check or restore the file"));
                }
            }
            foreach (var file in result.Files.Where(f => f.Slot.Body).ToArray())
            {
                if (!file.Rows.Any(row => ids.Contains((string)row["id"]!)))
                {
                    foreach (var row in file.Rows) ids.Add((string)row["id"]!);
                    continue;
                }
                result.Files.Remove(file);
                result.Issues[file.Slot.Kind] = ScopeLabel(file.Slot.Kind) + PompLanguage.Pick(": 지식 ID 중복", ": Duplicate knowledge ID");
            }
            result.Finish.RemoveAll(slot => result.Issues.ContainsKey(slot.Kind));
            if (result.Files.Any(p => p.Slot.Body)) result.Id = Fingerprint(result);
            return result;
        }

        private static string ScopeLabel(string kind) => kind switch
        {
            "project" => PompLanguage.Pick("이 프로젝트", "Project"),
            "user" => PompLanguage.Pick("내 모든 프로젝트", "All my projects"),
            "knowledge-sessions" => PompLanguage.Pick("대화별 선택", "Conversation selection"),
            _ => PompLanguage.Pick("표시 순서", "Display order"),
        };

        private string Fingerprint(Plan plan)
        {
            var key = new StringBuilder().Append(KnowledgeStorageLayout.Generation).Append('\0').Append(root);
            foreach (var file in plan.Files)
                key.Append('\0').Append(file.Slot.Kind).Append('\0').Append(file.Slot.Target).Append('\0').Append(file.Source).Append('\0').Append(file.Hash);
            return ContentHash.Compute(key.ToString());
        }

        private static InvalidOperationException Changed() => new InvalidOperationException(PompLanguage.Pick(
            "업데이트 대상이 바뀌었어요. 다시 확인해 주세요.", "The knowledge update changed. Review it again."));

        /// <summary>After trusted inspection, finish a journal interrupted after publication, or copy local-only state.</summary>
        internal bool PrepareLocal()
        {
            var plan = Inspect();
            foreach (var slot in plan.Finish)
            {
                using var lease = slot.Current.Lease();
                if (!Slot.Exists(slot.Target)) throw Changed();
                slot.Current.ReadLocked();
                slot.Record("complete");
            }
            if (!plan.LocalOnly) return plan.Finish.Count != 0;
            Commit(plan, localOnly: true);
            return true;
        }

        /// <summary>Only rows published by this call may be offered to a freshly consented summary job.</summary>
        internal IReadOnlyList<KnowledgeStore.Knowledge> Migrate(string id)
        {
            var plan = Inspect();
            if (plan.Id == null && plan.Files.Count == 0 && plan.Issues.Count == 0) return Array.Empty<KnowledgeStore.Knowledge>();
            if (plan.Id == null || plan.Id != id) throw Changed();
            return Commit(plan, localOnly: false);
        }

        private IReadOnlyList<KnowledgeStore.Knowledge> Commit(Plan plan, bool localOnly)
        {
            var held = new Stack<FileStream>();
            try
            {
                ProjectData.CheckDirectPath(ProjectData.LocalFolder(root));
                ProjectData.Prepare(root);
                // The existing body must stay stable during the cross-scope ID check, including user
                // knowledge being changed from a different workspace.
                foreach (var slot in slots)
                    if (slot.Body ? !localOnly : plan.Files.Any(f => f.Slot == slot)) held.Push(Acquire(slot));
                // Pin the exact source bytes against replacement by older versions until the last publish.
                foreach (var file in plan.Files)
                {
                    ProjectData.CheckDirectPath(file.Source);
                    held.Push(new FileStream(file.Source, FileMode.Open, FileAccess.Read, FileShare.Read));
                }
                var fresh = Inspect();
                if (fresh.Files.Count == 0 && fresh.Issues.Count == 0 && plan.Files.All(f => fresh.Current.ContainsKey(f.Slot.Kind)))
                    return Array.Empty<KnowledgeStore.Knowledge>(); // Another window won. Never send its content to our model.
                if (localOnly)
                {
                    if (!fresh.LocalOnly || !fresh.Files.Select(f => f.Slot.Kind).SequenceEqual(plan.Files.Select(f => f.Slot.Kind)) ||
                        fresh.Files.Any(f => !plan.Files.Any(p => p.Source == f.Source))) throw Changed();
                }
                else if (fresh.Id != plan.Id) throw Changed();

                // Validate all conversions and bounds before any publication, even across volumes.
                var staged = fresh.Files.OrderBy(f => f.Slot.Body).Select(f => (File: f, Bytes: Encoding.UTF8.GetBytes(f.Slot.Current.Serialize(f.Rows)))).ToArray();
                var published = new List<KnowledgeStore.Knowledge>();
                foreach (var (file, bytes) in staged)
                {
                    var slot = file.Slot;
                    slot.Record("creating:" + file.Hash);
                    try
                    {
                        ToolResourceFiles.WriteNew(slot.Target, bytes, temp =>
                        {
                            var readBack = WorkspaceJsonFile.At(temp, slot.Shape).ReadLocked();
                            if (!JToken.DeepEquals(file.Rows, readBack)) throw new InvalidDataException("Knowledge verification failed.");
                        });
                        if (slot.Body) published.AddRange(file.Rows.OfType<JObject>().Select(KnowledgeStore.ToKnowledge));
                    }
                    catch (IOException) when (Slot.Exists(slot.Target))
                    {
                        slot.Current.ReadLocked(); // External creator: verify, don't replace or authorize it.
                    }
                    slot.Record("complete");
                }
                return published;
            }
            finally { while (held.Count != 0) held.Pop().Dispose(); }
        }

        private static FileStream Acquire(Slot slot)
        {
            // Another VS may be inside the same short transaction. Only wait on a real sharing violation.
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            for (;;)
            {
                try { return slot.Current.Lease(); }
                catch (InvalidOperationException ex) when (ex.InnerException is IOException io && (io.HResult & 0xffff) is 32 or 33 && elapsed.ElapsedMilliseconds < 3000)
                { Thread.Sleep(25); }
            }
        }

        private static JArray FromEntries(JArray entries)
        {
            var result = new JArray();
            foreach (var entry in entries.OfType<JObject>())
            {
                var id = (string)entry["id"]!;
                var title = (string)entry["title"]!;
                var nameLength = Math.Min(title.Length, KnowledgeStore.MaxNameChars);
                if (char.IsHighSurrogate(title[nameLength - 1])) nameLength--;
                // V1 has one body per entry. Bind its new pieces deterministically to the original id, never the title.
                JObject Piece(string kind, string text) => new JObject
                {
                    ["id"] = ContentHash.Compute("knowledge-v1:" + id + ":" + kind).Substring(0, 32), ["text"] = KnowledgeStore.CheckText(text),
                    ["source"] = entry["source"], ["status"] = entry["status"], ["createdAt"] = entry["createdAt"],
                };
                var pieces = new JArray();
                if (nameLength < title.Length) pieces.Add(Piece("title", title));
                pieces.Add(Piece("body", (string)entry["body"]!));
                result.Add(new JObject
                {
                    ["id"] = id, ["name"] = KnowledgeStore.CheckName(title.Substring(0, nameLength)),
                    ["color"] = KnowledgeStore.ColorRotation[result.Count % KnowledgeStore.ColorRotation.Length],
                    ["scope"] = "project", ["use"] = "original", ["mode"] = KnowledgeStore.ModeManual, ["pieces"] = pieces,
                    ["roles"] = entry["role"] is JToken role ? new JArray(role) : new JArray(),
                    ["teams"] = entry["team"] is JToken team ? new JArray(team) : new JArray(),
                    ["createdAt"] = entry["createdAt"], ["updatedAt"] = entry["updatedAt"], ["revision"] = entry["revision"],
                });
            }
            return result;
        }
    }
}
