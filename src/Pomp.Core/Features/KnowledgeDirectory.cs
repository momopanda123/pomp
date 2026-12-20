using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;
using Pomp.Internal;

namespace Pomp.Features
{
    /// <summary>
    /// Directory-backed knowledge store (<c>&lt;workspace&gt;/.pomp/knowledge/*.md</c> and <c>~/.pomp/knowledge/*.md</c>).
    /// Preserves the exact locking, bounds, fail-closed read, and destination-first move guarantees of <see cref="WorkspaceJsonFile"/>,
    /// while storing each knowledge item as a readable, Git-friendly Markdown file that users can open and edit in Visual Studio.
    /// </summary>
    internal sealed class KnowledgeDirectory
    {
        private static readonly ConcurrentDictionary<string, object> Gates = new ConcurrentDictionary<string, object>(StringComparer.Ordinal);
        private static readonly StringComparer PathComparer = Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private readonly string scope;
        private readonly string directory;
        private readonly string lockFile;
        private readonly object gate;
        private readonly Action? checkWrite;
        private readonly (string Ko, string En) busy;
        private readonly (string Ko, string En) full;
        private readonly (string Ko, string En) unreadable;

        internal sealed record Snapshot(JArray Rows, Dictionary<string, string> FilesById)
        {
            // Hash the original bytes, including the BOM and line endings, even for a recovery parser.
            internal Dictionary<string, string> HashesById { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
            internal Dictionary<string, int> SizesById { get; } = new Dictionary<string, int>(StringComparer.Ordinal);
        }

        internal KnowledgeDirectory(
            string scope,
            string directory,
            string lockFile,
            Action? checkWrite,
            (string Ko, string En) busy,
            (string Ko, string En) full,
            (string Ko, string En) unreadable)
        {
            this.scope = scope;
            this.directory = Path.GetFullPath(directory);
            this.lockFile = Path.GetFullPath(lockFile);
            this.checkWrite = checkWrite;
            this.busy = busy;
            this.full = full;
            this.unreadable = unreadable;
            gate = Gates.GetOrAdd("knowledge-dir:" + scope, _ => new object());
        }

        internal string DirectoryPath => directory;
        internal string Scope => scope;

        internal bool Exists()
        {
            ProjectData.CheckDirectPath(directory);
            if (File.Exists(directory)) throw new IOException("Expected a knowledge directory, not a file.");
            return Directory.Exists(directory);
        }

        internal Snapshot Read()
        {
            lock (gate) return ReadLocked();
        }

        private IEnumerable<string> MarkdownFiles() => Directory.EnumerateFiles(directory)
            .Where(f => string.Equals(Path.GetExtension(f), ".md", StringComparison.OrdinalIgnoreCase));

        internal Snapshot ReadLocked() => ReadLocked((text, file, stamp) => KnowledgeMarkdownCodec.Parse(text, file, scope, stamp));

        internal Snapshot ReadLocked(Func<string, string, string, JObject> parse)
        {
            var snapshot = new Snapshot(new JArray(), new Dictionary<string, string>(StringComparer.Ordinal));
            try
            {
                if (!Exists()) return snapshot;
                long totalBytes = 0;
                foreach (var file in MarkdownFiles().OrderBy(f => f, PathComparer))
                {
                    var bytes = ToolResourceFiles.Read(file, KnowledgeMarkdownCodec.MaxFileBytes);
                    totalBytes += bytes.Length;
                    if (totalBytes > KnowledgeStore.MaxBytes)
                        throw new InvalidDataException("Knowledge directory exceeds maximum size.");

                    var row = parse(ToolResourceFiles.Text(bytes), file, File.GetLastWriteTimeUtc(file).ToString("O"));
                    var id = (string)row["id"]!;
                    if (snapshot.FilesById.ContainsKey(id))
                        throw new InvalidDataException("Duplicate knowledge id in " + Path.GetFileName(file) + ".");
                    snapshot.FilesById.Add(id, file);
                    snapshot.HashesById.Add(id, ToolResourceFiles.Hash(bytes));
                    snapshot.SizesById.Add(id, bytes.Length);
                    snapshot.Rows.Add(row);
                }

                return snapshot;
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                throw new InvalidOperationException(PompLanguage.Pick(unreadable.Ko, unreadable.En) + ex.Message, ex);
            }
        }

        internal T MutateWith<T>(KnowledgeDirectory other,
            Func<(T Result, Snapshot? Before, JArray? Rows, Snapshot? OtherBefore, JArray? OtherRows, bool OtherFirst)> change,
            Action<string>? onCreated = null)
        {
            lock (gate)
                using (Lease())
                lock (other.gate)
                    using (other.Lease())
                    {
                        var (result, before, next, otherBefore, nextOther, otherFirst) = change();
                        var planA = next == null ? null : Stage(next, before);
                        var planB = nextOther == null ? null : other.Stage(nextOther, otherBefore);
                        if (planA != null) checkWrite?.Invoke();
                        if (planB != null) other.checkWrite?.Invoke();
                        if (otherFirst && planB != null) other.Apply(planB);
                        if (planA != null) Apply(planA);
                        if (!otherFirst && planB != null) other.Apply(planB);
                        // A single-item create writes exactly one file. Bind its receipt to those bytes,
                        // not a later read that could already include an external edit.
                        onCreated?.Invoke(ToolResourceFiles.Hash((planA ?? planB)!.Writes.Single().Content));
                        return result;
                    }
        }

        internal FileStream Lease()
        {
            ProjectData.CheckDirectPath(lockFile);
            Directory.CreateDirectory(Path.GetDirectoryName(lockFile)!);
            try { return new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new InvalidOperationException(PompLanguage.Pick(busy.Ko, busy.En), ex);
            }
        }

        internal sealed class WritePlan
        {
            internal readonly Dictionary<string, string> Originals = new Dictionary<string, string>(PathComparer);
            internal readonly List<(string Path, byte[] Content)> Writes = new List<(string Path, byte[] Content)>();
            internal readonly List<string> Deletes = new List<string>();
        }

        /// <summary>
        /// Validates and stages every Markdown file before any disk mutation occurs. Existing items keep their filename
        /// in place (so open VS editor tabs stay linked), while new/moved items receive a clean slug filename.
        /// </summary>
        internal WritePlan Stage(JArray nextRows, Snapshot? existing, ISet<string>? forceWrite = null)
        {
            var plan = new WritePlan();
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var previous = existing?.Rows.Cast<JObject>().ToDictionary(row => (string)row["id"]!, StringComparer.Ordinal);
            long totalBytes = 0;
            if (existing != null)
            {
                foreach (var pair in existing.FilesById)
                {
                    plan.Originals.Add(pair.Value, existing.HashesById[pair.Key]);
                    usedNames.Add(Path.GetFileName(pair.Value));
                }
            }

            foreach (var token in nextRows)
            {
                if (token is not JObject row || (string?)row["scope"] != scope)
                    throw new InvalidDataException("Invalid knowledge scope for directory.");
                var id = (string)row["id"]!;
                if (!ids.Add(id)) throw new InvalidDataException("Duplicate knowledge id.");
                // A valid user-authored Markdown file need not look like the serializer's output.
                if (previous != null && previous.TryGetValue(id, out var original) &&
                    forceWrite?.Contains(id) != true && JToken.DeepEquals(original, row))
                {
                    totalBytes += existing!.SizesById[id];
                    if (totalBytes > KnowledgeStore.MaxBytes) throw new InvalidOperationException(PompLanguage.Pick(full.Ko, full.En));
                    continue;
                }

                KnowledgeStore.CheckRow(row);
                var canonical = (JObject)row.DeepClone();
                canonical["name"] = KnowledgeStore.CheckName((string)canonical["name"]!);
                canonical["color"] = ((string)canonical["color"]!).ToUpperInvariant();
                if ((string?)canonical["autoRetention"] == KnowledgeStore.AutoRetentionSession)
                    canonical.Remove("autoRetention");

                string targetPath;
                if (existing != null && existing.FilesById.TryGetValue(id, out var current)) targetPath = current;
                else
                {
                    var reserved = usedNames.Count;
                    var fileName = KnowledgeMarkdownCodec.UniqueFileName((string)canonical["name"]!, id, usedNames);
                    if (usedNames.Count == reserved) throw new InvalidDataException("Duplicate knowledge filename.");
                    targetPath = Path.Combine(directory, fileName);
                }
                var text = KnowledgeMarkdownCodec.Serialize(canonical);
                var bytes = ToolResourceFiles.Encode(text, KnowledgeMarkdownCodec.MaxFileBytes, "지식 파일", "knowledge file");
                totalBytes += bytes.Length;
                if (totalBytes > KnowledgeStore.MaxBytes)
                    throw new InvalidOperationException(PompLanguage.Pick(full.Ko, full.En));

                // Verify lossless round-trip before writing anything to disk.
                var roundTrip = KnowledgeMarkdownCodec.Parse(text, targetPath, scope);
                if (!JToken.DeepEquals(canonical, roundTrip))
                    throw new InvalidDataException("Knowledge Markdown verification failed.");

                plan.Writes.Add((targetPath, bytes));
            }

            if (existing != null)
                foreach (var pair in existing.FilesById)
                    if (!ids.Contains(pair.Key)) plan.Deletes.Add(pair.Value);

            return plan;
        }

        private static string Changed => PompLanguage.Pick("지식이 바뀌었거나 지워졌어요.", "The knowledge changed or was deleted.");

        private static void CheckOriginal(string path, string hash)
        {
            if (ToolResourceFiles.HashFile(path, KnowledgeMarkdownCodec.MaxFileBytes) != hash)
                throw new InvalidOperationException(Changed);
        }

        // External editors don't take our lease. Check membership as well as the exact bytes,
        // including unchanged files that won't be replaced by this plan.
        internal void VerifySnapshot(WritePlan plan)
        {
            var count = 0;
            if (Exists())
            {
                foreach (var file in MarkdownFiles())
                {
                    if (!plan.Originals.TryGetValue(file, out var hash)) throw new InvalidOperationException(Changed);
                    CheckOriginal(file, hash);
                    count++;
                }
            }
            if (count != plan.Originals.Count) throw new InvalidOperationException(Changed);
        }

        internal void Apply(WritePlan plan, Action? checkPublication = null, Action? published = null)
        {
            VerifySnapshot(plan);
            foreach (var (path, content) in plan.Writes)
            {
                if (plan.Originals.TryGetValue(path, out var hash))
                {
                    ProjectData.CheckDirectPath(path);
                    AtomicFile.WriteAllBytes(path, content, () =>
                    {
                        CheckOriginal(path, hash);
                        checkPublication?.Invoke();
                    });
                }
                else ToolResourceFiles.WriteNew(path, content, checkPublication == null ? null : _ => checkPublication());
                published?.Invoke();
            }
            foreach (var path in plan.Deletes)
            {
                checkPublication?.Invoke();
                ToolResourceFiles.DeleteIfHash(path, plan.Originals[path], Changed);
                published?.Invoke();
            }
        }
    }
}
