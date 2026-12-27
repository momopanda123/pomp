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
    /// <summary>Read-only inspection, then one confirmed update against the same source bytes.</summary>
    internal sealed class KnowledgeMigrationService
    {
        private readonly string data;
        private readonly string root;
        private readonly string? home;
        private readonly Slot[] slots;

        internal KnowledgeMigrationService(string data, string root, string? home)
        {
            this.data = Path.GetFullPath(data);
            this.root = Path.GetFullPath(root);
            this.home = home;
            slots = new[]
            {
                KnowledgeStorageLayout.Project(this.data, this.root), KnowledgeStorageLayout.User(home),
                KnowledgeStorageLayout.Sessions(this.data, this.root), KnowledgeStorageLayout.Order(this.data, this.root),
            };
            KnowledgeStore.CheckSeparate(slots[0].Directory!, slots[1].Directory!);
        }

        internal sealed record Source(string Path, string Hash);
        internal sealed record Pending(Slot Slot, Source? Input, Source? Previous, bool Share, JArray Rows,
            KnowledgeDirectory.Snapshot? Existing = null, HashSet<string>? Repairs = null)
        {
            private static bool HasSaved(JObject row) => (string)row["body"]! != "";
            internal bool NeedsModel => Slot.Body && Rows.OfType<JObject>().Any(HasSaved);
            // Match KnowledgeBatchJob.Create: empty rows are terminal skips, proposals alone are not targets.
            internal int BatchTargets => Slot.Body ? Rows.OfType<JObject>().Count(row => !row["proposals"]!.HasValues || HasSaved(row)) : 0;
        }

        internal sealed record Progress(int Completed, int Total, int Failed, int Skipped, string? Current)
        {
            internal JObject ToJson() => new JObject
            {
                ["completed"] = Completed, ["total"] = Total, ["failed"] = Failed,
                ["skipped"] = Skipped, ["current"] = Current,
            };
        }

        internal static bool HasPendingSource(Slot slot)
        {
            if (Slot.Exists(KnowledgeImport.PriorFile(slot))) return true;
            if (slot.Body && Slot.Exists(slot.LegacyJsonPath!)) return true;
            return !slot.TargetExists() && KnowledgeImport.OldLocation(slot) != null;
        }

        internal sealed class Plan
        {
            internal readonly List<Pending> Files = new List<Pending>();
            internal readonly List<LegacyStoreUpdates.Item> Other = new List<LegacyStoreUpdates.Item>();
            internal readonly Dictionary<string, string> Issues = new Dictionary<string, string>();
            internal readonly Dictionary<string, JArray> Current = new Dictionary<string, JArray>();
            internal readonly Dictionary<string, KnowledgeDirectory.Snapshot> CurrentSnapshots = new Dictionary<string, KnowledgeDirectory.Snapshot>();
            internal string? Id;
            internal bool NeedsModel => Files.Any(p => p.NeedsModel);
            internal bool LocalOnly => !NeedsModel && HasPendingUpdates;
            internal bool HasPendingUpdates => Files.Count != 0 || Other.Count != 0;
            internal bool SelectionPending => Issues.ContainsKey(KnowledgeSelection.Shape.Folder) || Files.Any(p => p.Slot.Kind == KnowledgeSelection.Shape.Folder);
            internal bool UpdateKeysFirst => NeedsModel && Other.Any(item => item.Category == "apiKeys");
            internal int FileSteps(bool localOnly) => Other.Count + (Files.Any(p => !localOnly || !p.NeedsModel) ? 1 : 0);

            internal int TotalSteps(bool localOnly)
            {
                var files = FileSteps(localOnly);
                if (!NeedsModel) return files;
                // A credentials/offline pass leaves the model-bound files for a separate publication after consent.
                return files + (localOnly ? 1 : 0) + Files.Sum(p => !localOnly || p.NeedsModel ? p.BatchTargets : 0);
            }

            internal JObject? View(bool deferred, bool running, Progress? progress = null)
            {
                if (!HasPendingUpdates && Issues.Count == 0 && !running) return null;
                var blocked = new JArray();
                var categories = new JArray();
                var view = new JObject
                {
                    ["blocked"] = blocked, ["deferred"] = deferred, ["running"] = running, ["needsModel"] = NeedsModel,
                };
                if (Id != null) view["planId"] = Id;
                foreach (var file in Files.Where(p => p.Slot.Body))
                {
                    var count = Math.Max(file.Rows.Count, 1);
                    blocked.Add(file.Slot.Kind);
                    view[file.Slot.Kind] = count;
                    categories.Add(new JObject { ["id"] = file.Slot.Kind == "project" ? "knowledgeProject" : "knowledgeUser", ["count"] = count });
                    if (file.Share) view["share"] = true;
                }
                var local = Files.Count(p => !p.Slot.Body);
                if (local > 0)
                {
                    view["localPending"] = true;
                    categories.Add(new JObject { ["id"] = "knowledgeLocal", ["count"] = local });
                }
                foreach (var item in Other) categories.Add(new JObject { ["id"] = item.Category, ["count"] = item.Count });
                if (categories.Count > 0) view["categories"] = categories;
                if (progress != null) view["progress"] = progress.ToJson();
                foreach (var kind in Issues.Keys)
                {
                    if (kind is "project" or "user") blocked.Add(kind);
                    else if (kind is "knowledge-sessions" or "knowledge-order") view["localPending"] = true;
                }
                if (Issues.Count > 0) view["error"] = string.Join(" · ", Issues.Values.Distinct());
                return view;
            }
        }

        internal Plan Inspect()
        {
            var result = InspectKnowledge();
            result.Other.AddRange(LegacyStoreUpdates.Inspect(data, root, home, result.Issues));
            if (result.HasPendingUpdates) result.Id = Fingerprint(result);
            return result;
        }

        private Plan InspectKnowledge()
        {
            var result = new Plan();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var slot in slots)
            {
                try
                {
                    var prior = KnowledgeImport.PriorFile(slot);
                    var path = slot.LegacyJsonPath ?? slot.Target;
                    var previous = Slot.Exists(path);
                    var input = Slot.Exists(prior) ? prior : previous ? path : slot.TargetExists() ? null : KnowledgeImport.OldLocation(slot);
                    if (!slot.Body && input == null) continue;
                    if (!slot.Body && input == slot.Target)
                    {
                        try { result.Current[slot.Kind] = slot.Current.ReadLocked(); continue; }
                        catch (InvalidOperationException) { /* Only a structurally recoverable selection/order is offered. */ }
                    }

                    var repairs = new HashSet<string>(StringComparer.Ordinal);
                    var incoming = new JArray();
                    var existing = slot.Directory?.ReadLocked((text, file, stamp) =>
                    {
                        try { return KnowledgeMarkdownCodec.Parse(text, file, slot.Kind, stamp); }
                        catch (Exception ex) when (KnowledgeImport.Recoverable(ex))
                        {
                            var repaired = KnowledgeMarkdownCodec.Recover(text, file, slot.Kind, stamp);
                            repairs.Add((string)repaired["id"]!);
                            incoming.Add(repaired);
                            return repaired;
                        }
                    });
                    Source? source = null, displaced = null;
                    if (input != null)
                    {
                        var read = Read(input, slot.Shape.MaxBytes);
                        source = new Source(input, read.Hash!);
                        var stamp = File.GetLastWriteTimeUtc(input).ToString("O");
                        if (previous && input != path) displaced = new Source(path, Read(path, slot.Shape.MaxBytes).Hash!);
                        if (!slot.Body) incoming = KnowledgeImport.Local(read.Text, slot, stamp);
                        else
                        {
                            foreach (var row in KnowledgeImport.Body(read.Text, slot.Kind, stamp).OfType<JObject>())
                                incoming.Add(row);
                        }
                    }

                    if (existing != null)
                    {
                        // After an interrupted publication only the exact rows already written may be reused.
                        var byId = existing.Rows.OfType<JObject>().ToDictionary(row => (string)row["id"]!, StringComparer.Ordinal);
                        var unique = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var row in incoming.OfType<JObject>())
                        {
                            var id = (string)row["id"]!;
                            if (!unique.Add(id) || byId.TryGetValue(id, out var saved) && !JToken.DeepEquals(saved, row))
                                throw new InvalidDataException(KnowledgeStore.DuplicateIdProblem);
                            byId[id] = row;
                        }
                        foreach (var id in byId.Keys)
                            if (!ids.Add(id)) result.Issues["project"] = result.Issues["user"] = KnowledgeStore.DuplicateIdProblem;
                        if (input == null && repairs.Count == 0)
                        {
                            result.CurrentSnapshots[slot.Kind] = existing;
                            result.Current[slot.Kind] = existing.Rows;
                            continue;
                        }
                    }
                    result.Files.Add(new Pending(slot, source, displaced, slot.Body && input != null && input != path && input != prior,
                        incoming, existing, repairs));
                }
                catch (Exception ex) when (KnowledgeImport.Recoverable(ex))
                {
                    result.Issues[slot.Kind] = ScopeLabel(slot.Kind) + ": " + PompLanguage.Pick("파일 확인·복구 필요", "Check or restore the file");
                }
            }
            result.Files.RemoveAll(file => result.Issues.ContainsKey(file.Slot.Kind));
            return result;
        }

        private static ExaminedFile Read(string path, int limit)
        {
            var read = ToolResourceFiles.Examine(path, limit);
            if (read.Unreadable) throw new InvalidDataException(read.Problem);
            return read;
        }

        private static string ScopeLabel(string kind) => kind switch
        {
            "project" => PompLanguage.Pick("프로젝트", "Project"),
            "user" => PompLanguage.Pick("전역", "Global"),
            "knowledge-sessions" => PompLanguage.Pick("대화별 선택", "Conversation selection"),
            _ => PompLanguage.Pick("표시 순서", "Display order"),
        };

        // Carry progress (never approval) only if the next scan finds exactly the expected remainder.
        internal string RemainingModelPlanId(Plan plan) => Fingerprint(plan, knowledgeOnly: true, modelOnly: true);

        private string Fingerprint(Plan plan, bool knowledgeOnly = false, bool modelOnly = false)
        {
            var key = new StringBuilder(root);
            foreach (var file in plan.Files)
            {
                if (modelOnly && !file.NeedsModel) continue;
                key.Append('\0').Append(file.Slot.Kind).Append('\0').Append(file.Slot.Target);
                foreach (var source in new[] { file.Input, file.Previous })
                    if (source != null) key.Append('\0').Append(source.Path).Append('\0').Append(source.Hash);
                if (file.Existing != null)
                    foreach (var id in file.Existing.FilesById.Keys.OrderBy(id => id, StringComparer.Ordinal))
                        key.Append('\0').Append(file.Existing.FilesById[id]).Append('\0').Append(file.Existing.HashesById[id]);
            }
            foreach (var slot in slots)
                if (plan.Issues.ContainsKey(slot.Kind)) key.Append('\0').Append(slot.Kind).Append("!");
            if (!knowledgeOnly) foreach (var item in plan.Other) key.Append('\0').Append(item.Key);
            return ContentHash.Compute(key.ToString());
        }

        private static InvalidOperationException Changed() => LocalStoreJson.Changed();

        internal IReadOnlyList<KnowledgeStore.Knowledge> Migrate(string id, Action<Progress>? onProgress = null,
            bool deterministicOnly = false, ISet<string>? appliedCategories = null,
            Action<IReadOnlyList<KnowledgeStore.Knowledge>>? beforePublish = null, Action? checkWorkspace = null,
            Func<Action>? saveCheckpoint = null, Action? checkSession = null)
        {
            var plan = Inspect();
            if (!plan.HasPendingUpdates && plan.Issues.Count == 0) return Array.Empty<KnowledgeStore.Knowledge>();
            if (plan.Id != id)
            {
                // Another window may be publishing this very plan (Markdown published before legacy source retired).
                // Wait for the store locks to release, then inspect again before rejecting.
                var held = new Stack<FileStream>();
                try
                {
                    ProjectData.Prepare(root);
                    foreach (var slot in slots.Where(s => s.Body)) held.Push(Acquire(slot));
                    plan = Inspect();
                }
                finally { while (held.Count != 0) held.Pop().Dispose(); }
                if (!plan.HasPendingUpdates && plan.Issues.Count == 0) return Array.Empty<KnowledgeStore.Knowledge>();
                if (plan.Id != id) throw Changed();
            }
            deterministicOnly |= plan.UpdateKeysFirst;
            var total = plan.FileSteps(deterministicOnly);
            var done = 0;
            void Report(string? current, int failed = 0) => onProgress?.Invoke(new Progress(done, total, failed, 0, current));
            foreach (var item in plan.Other)
            {
                Report(item.Category);
                checkWorkspace?.Invoke();
                // A multi-file category may commit some files before a later one fails.
                if (item.Category is "sessions" or "sessionTitles" or "workspaceFiles" or "projectRoles")
                    appliedCategories?.Add(item.Category);
                try { item.Apply(); }
                catch (Exception ex) when (KnowledgeImport.Recoverable(ex)) { Report(item.Category, 1); throw; }
                appliedCategories?.Add(item.Category);
                done++;
                Report(null);
            }
            if (done == total) return Array.Empty<KnowledgeStore.Knowledge>();
            var first = plan.Files.First(p => !deterministicOnly || !p.NeedsModel);
            Report(!first.Slot.Body ? "knowledgeLocal" : first.Slot.Kind == "project" ? "knowledgeProject" : "knowledgeUser");
            checkWorkspace?.Invoke();
            var result = Commit(plan, deterministicOnly, beforePublish, checkWorkspace, saveCheckpoint, checkSession);
            done++;
            Report(null);
            return result;
        }

        private IReadOnlyList<KnowledgeStore.Knowledge> Commit(Plan plan, bool localOnly,
            Action<IReadOnlyList<KnowledgeStore.Knowledge>>? beforePublish, Action? checkWorkspace, Func<Action>? saveCheckpoint,
            Action? checkSession)
        {
            var held = new Stack<FileStream>();
            try
            {
                ProjectData.Prepare(root);
                foreach (var slot in slots)
                    if (slot.Body ? plan.Files.Any(p => p.Slot.Body && (!localOnly || !p.NeedsModel)) : plan.Files.Any(p => p.Slot == slot))
                        held.Push(Acquire(slot));
                var fresh = InspectKnowledge();
                if (fresh.Files.Count == 0 && fresh.Issues.Count == 0 && plan.Files.All(f =>
                        fresh.Current.TryGetValue(f.Slot.Kind, out var rows) && f.Slot.TargetExists() &&
                        (f.Slot.Body ? f.Rows.All(item => rows.Any(row => JToken.DeepEquals(item, row))) : JToken.DeepEquals(rows, f.Rows))))
                    return Array.Empty<KnowledgeStore.Knowledge>(); // A different window finished. Never send its results.
                if (Fingerprint(plan, true) != Fingerprint(fresh, true)) throw Changed();

                var publish = new List<Action>();
                var staged = new List<(KnowledgeDirectory Directory, KnowledgeDirectory.WritePlan Plan)>();
                var targets = new List<KnowledgeStore.Knowledge>();
                Action? undoCheckpoint = null;
                void Published() => undoCheckpoint = null;
                foreach (var pending in fresh.Files.OrderBy(p => p.Slot.Body))
                {
                    if (localOnly && pending.NeedsModel) continue;
                    var slot = pending.Slot;
                    Action? published = saveCheckpoint != null && pending.NeedsModel ? Published : null;
                    if (slot.Body)
                    {
                        var snapshot = pending.Existing!;
                        var rows = new JArray(snapshot.Rows);
                        foreach (var row in pending.Rows.OfType<JObject>())
                        {
                            var id = (string)row["id"]!;
                            if (!snapshot.FilesById.ContainsKey(id)) rows.Add(row);
                            targets.Add(snapshot.FilesById.TryGetValue(id, out var file) && !pending.Repairs!.Contains(id)
                                ? KnowledgeStore.ToKnowledge(row, file, snapshot.HashesById[id]) : KnowledgeStore.ToKnowledge(row));
                        }
                        var writes = slot.Directory!.Stage(rows, snapshot, pending.Repairs);
                        staged.Add((slot.Directory, writes));
                        publish.Add(() =>
                        {
                            if (pending.Share)
                            {
                                PublishFirstDirectory(slot, writes, checkSession);
                                published?.Invoke();
                            }
                            else
                            {
                                if (rows.Count == 0) Directory.CreateDirectory(slot.Target);
                                slot.Directory.Apply(writes, checkSession, published);
                            }
                            var actual = slot.Directory.ReadLocked().Rows.OfType<JObject>().ToDictionary(r => (string)r["id"]!);
                            foreach (var row in pending.Rows.OfType<JObject>())
                                if (!actual.TryGetValue((string)row["id"]!, out var value) || !JToken.DeepEquals(row, value)) throw Changed();
                        });
                    }
                    else
                    {
                        var content = slot.Current.Serialize(pending.Rows);
                        if (!JToken.DeepEquals(pending.Rows, WorkspaceJsonFile.Parse(content, slot.Shape))) throw Changed();
                        var previous = pending.Previous ?? (pending.Input?.Path == slot.Target ? pending.Input : null);
                        publish.Add(() =>
                        {
                            var bytes = Encoding.UTF8.GetBytes(content);
                            if (previous == null) ToolResourceFiles.WriteNew(slot.Target, bytes);
                            else ToolResourceFiles.Replace(slot.Target, bytes, previous.Hash, slot.Shape.MaxBytes);
                            if (!JToken.DeepEquals(pending.Rows, slot.Current.ReadLocked())) throw Changed();
                        });
                    }
                    publish.Add(() => RetireSources(pending, published));
                }
                void VerifyBoundary()
                {
                    checkWorkspace?.Invoke();
                    foreach (var pending in fresh.Files.Where(p => !localOnly || !p.NeedsModel))
                        foreach (var source in new[] { pending.Input, pending.Previous })
                            if (source != null && ToolResourceFiles.HashFile(source.Path, pending.Slot.Shape.MaxBytes) != source.Hash)
                                throw Changed();
                    foreach (var (directory, writes) in staged) directory.VerifySnapshot(writes);
                    checkSession?.Invoke();
                }
                foreach (var pending in fresh.Files.Where(p => !localOnly || !p.NeedsModel)) Backup(pending);
                if (targets.Any(k => k.Body.Length != 0))
                {
                    beforePublish?.Invoke(targets);
                    if (saveCheckpoint != null)
                    {
                        VerifyBoundary();
                        undoCheckpoint = saveCheckpoint();
                    }
                }
                // Journal first for crash recovery. Only real model-target publication makes it
                // permanent; backups, local selections and temporary files do not count.
                try
                {
                    VerifyBoundary();
                    foreach (var apply in publish)
                    {
                        checkSession?.Invoke();
                        apply();
                    }
                    undoCheckpoint = null;
                    return targets;
                }
                finally { undoCheckpoint?.Invoke(); }
            }
            finally { while (held.Count != 0) held.Pop().Dispose(); }
        }

        // Old local sources remain in place. An empty or half-written target would hide them on
        // the next scan. Publish the complete first directory with a single no-overwrite rename.
        private void PublishFirstDirectory(Slot slot, KnowledgeDirectory.WritePlan writes, Action? checkSession)
        {
            var folder = Path.Combine(ProjectData.LocalFolder(root), "knowledge-backups", Guid.NewGuid().ToString("N"));
            ProjectData.CheckDirectPath(folder);
            Directory.CreateDirectory(folder);
            try
            {
                foreach (var (path, content) in writes.Writes)
                    ToolResourceFiles.WriteNew(Path.Combine(folder, Path.GetFileName(path)), content);
                ProjectData.CheckDirectPath(slot.Target);
                checkSession?.Invoke();
                Directory.Move(folder, slot.Target);
            }
            finally
            {
                if (Directory.Exists(folder))
                {
                    foreach (var (path, content) in writes.Writes)
                    {
                        var file = Path.Combine(folder, Path.GetFileName(path));
                        if (Slot.Exists(file)) ToolResourceFiles.DeleteIfHash(file, ToolResourceFiles.Hash(content), Changed().Message);
                    }
                    Directory.Delete(folder);
                }
            }
        }

        private static void Backup(Pending pending)
        {
            var slot = pending.Slot;
            var local = slot.Root != null ? ProjectData.LocalFolder(slot.Root) : Path.GetDirectoryName(slot.Target)!;
            void Save(Source source, string? standard = null)
            {
                var bytes = ToolResourceFiles.Read(source.Path, slot.Shape.MaxBytes);
                if (ToolResourceFiles.Hash(bytes) != source.Hash) throw Changed();
                var path = standard ?? Path.Combine(local, "knowledge-backups", source.Hash + ".bak");
                if (Slot.Exists(path))
                {
                    if (ToolResourceFiles.Hash(ToolResourceFiles.Read(path, slot.Shape.MaxBytes)) == source.Hash) return;
                    if (standard == null) throw Changed();
                    Save(source);
                    return;
                }
                ToolResourceFiles.WriteNew(path, bytes);
            }
            if (pending.Previous != null) Save(pending.Previous, slot.Backup);
            if (pending.Input != null && (slot.Body ? !pending.Share : pending.Input.Path == slot.Target || pending.Input.Path == KnowledgeImport.PriorFile(slot)))
                Save(pending.Input, pending.Previous == null ? slot.Backup : null);
            if (pending.Repairs != null && pending.Existing != null)
                foreach (var id in pending.Repairs)
                    Save(new Source(pending.Existing.FilesById[id], pending.Existing.HashesById[id]));
        }

        private static void RetireSources(Pending pending, Action? published)
        {
            var slot = pending.Slot;
            if (pending.Input == null || pending.Share || pending.Input.Path == slot.Target) return;
            var prior = pending.Input.Path == KnowledgeImport.PriorFile(slot);
            if (!prior && !slot.Body) return; // External local state is a copy, not an owned file.
            if (slot.Body && pending.Previous != null)
            {
                ToolResourceFiles.DeleteIfHash(pending.Previous.Path, pending.Previous.Hash, Changed().Message);
                published?.Invoke();
            }
            ToolResourceFiles.DeleteIfHash(pending.Input.Path, pending.Input.Hash, Changed().Message);
            // A retry can already have every Markdown row, leaving only retirement to publish it.
            published?.Invoke();
            if (prior)
            {
                var local = slot.Root == null ? Path.GetDirectoryName(pending.Input.Path)! : ProjectData.LocalFolder(slot.Root);
                var marker = Path.Combine(local, (slot.Body ? "knowledge" : slot.Kind) + ".v3.complete");
                ProjectData.CheckDirectPath(marker);
                File.Delete(marker);
            }
        }

        private static FileStream Acquire(Slot slot)
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            for (;;)
            {
                try { return slot.Body ? slot.Directory!.Lease() : slot.Current.Lease(); }
                catch (InvalidOperationException ex) when (ex.InnerException is IOException io && (io.HResult & 0xffff) is 32 or 33 && elapsed.ElapsedMilliseconds < 3000)
                { Thread.Sleep(25); }
            }
        }
    }
}
