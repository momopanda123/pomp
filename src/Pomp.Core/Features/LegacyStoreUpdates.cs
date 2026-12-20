using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Adapters;
using Pomp.Hosting;
using Pomp.Internal;

namespace Pomp.Features
{
    /// <summary>Bounded, strict reads and guarded writes shared by the local stores and their startup checks.</summary>
    internal static class LocalStoreJson
    {
        internal static bool IsReadFailure(Exception ex) =>
            ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException
                or ArgumentException or NotSupportedException or OverflowException or JsonException or FormatException or System.Security.SecurityException;

        internal static bool Exists(string file)
        {
            ProjectData.CheckDirectPath(file);
            if (Directory.Exists(file)) throw new IOException("Expected a file.");
            return File.Exists(file);
        }

        internal static JObject? Read(string file, int limit, bool forWrite, out string? hash)
        {
            hash = null;
            if (!Exists(file)) return null;
            var bytes = ToolResourceFiles.Read(file, limit);
            if (forWrite) hash = ToolResourceFiles.Hash(bytes);
            return Parse(ToolResourceFiles.Text(bytes));
        }

        internal static JObject Parse(string text)
        {
            using var input = new StringReader(text);
            return StoreJson.Parse(input, 8);
        }

        internal static InvalidOperationException Changed() => new InvalidOperationException(PompLanguage.Pick(
            "업데이트 대상이 바뀌었어요. 다시 확인해 주세요.", "The update target changed. Review it again."));

        internal static void RequireHash(string file, string? expected, long limit = long.MaxValue)
        {
            if (expected == null ? Exists(file) : ToolResourceFiles.HashFile(file, limit) != expected) throw Changed();
        }

        // Keep writers out from the last byte check through the rename or removal.
        internal static FileStream Pin(string file, string expected, long limit = long.MaxValue, FileShare share = FileShare.Read | FileShare.Delete)
        {
            ProjectData.CheckDirectPath(file);
            var input = new FileStream(file, FileMode.Open, FileAccess.Read, share);
            try
            {
                if (ToolResourceFiles.HashOpen(input, limit) != expected) throw Changed();
                ProjectData.CheckDirectPath(file);
                return input;
            }
            catch { input.Dispose(); throw; }
        }

        internal static void Write(string file, string payload, int limit, string? expected)
        {
            if (Encoding.UTF8.GetByteCount(payload) > limit) throw new InvalidDataException("Store exceeds its byte budget.");
            ProjectData.CheckDirectPath(file);
            AtomicFile.WriteAllText(file, payload, () => RequireHash(file, expected, limit));
        }
    }

    /// <summary>Local, deterministic startup repairs. A plan authorizes only the exact bytes inspected.</summary>
    internal static class LegacyStoreUpdates
    {
        private static readonly string[] WorkspaceJsonFolders =
        {
            "agent-history", "case-feedback", "agent-hooks", "automation-runs", "automation-schedule",
            "background-agents", "reviews", "code-summaries", "recent-sessions",
        };

        internal sealed record Item(string Category, int Count, string Key, Action Apply);

        internal static string LegacyPath(string dataDirectory, string folder, string workspaceRoot, string ext = ".json")
        {
            var root = Path.GetFullPath(workspaceRoot).TrimEnd('\\', '/');
            var key = Path.DirectorySeparatorChar == '\\' ? root.ToLowerInvariant() : root;
            return Path.Combine(dataDirectory, folder, ContentHash.Compute(key) + ext);
        }

        internal static string LegacyHashPathExactCase(string dataDirectory, string folder, string workspaceRoot, string ext = ".json") =>
            Path.Combine(dataDirectory, folder, ContentHash.Compute(workspaceRoot) + ext);

        internal static string LegacySessionFolder(string workspaceRoot, string userHome)
        {
            var root = Path.GetFullPath(workspaceRoot).TrimEnd('\\', '/');
            var home = Path.GetFullPath(userHome).TrimEnd('\\', '/');
            static string Encode(string text) => text.Replace('\\', '-').Replace('/', '-').Replace(':', '-');
            var name = root.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? "-" + Encode(root.Substring(home.Length + 1))
                : "--" + Encode(root) + "--";
            return Path.Combine(home, ".omp", "agent", "sessions", name);
        }

        internal static List<Item> Inspect(string dataDirectory, string workspaceRoot, string? userHome, Dictionary<string, string> issues)
        {
            var items = new List<Item>();
            var data = Path.GetFullPath(dataDirectory);
            var root = Path.GetFullPath(workspaceRoot);
            var home = ToolResourceFiles.Home(userHome);
            void Scan(string category, string label, Func<string, Item?> inspect)
            {
                try
                {
                    var item = inspect(category);
                    if (item != null) items.Add(item);
                }
                catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
                {
                    // Never surface parser details, paths or file contents (in particular credential material).
                    issues[category] = label + (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
                        ? PompLanguage.Pick(": 파일을 읽을 수 없습니다.", ": Could not read the file")
                        : PompLanguage.Pick(": 파일 확인·복구 필요", ": Check or restore the file"));
                }
            }

            var keys = ProviderCredentialStore.FileOf(data);
            Scan("apiKeys", PompLanguage.Pick("API 키", "API keys"), category => InspectJson(category, keys,
                ProviderCredentialStore.MaxBytes, ProviderCredentialStore.LockForFile(keys), ConvertApiKeys));
            Scan("skillSwitches", PompLanguage.Pick("스킬 설정", "Skill switches"), category => InspectJson(category,
                SkillSwitchStore.FileOf(data), SkillSwitchStore.MaxBytes, ToolResourceFiles.Gate, ConvertSkillSwitches, SkillSwitchStore.NotifyUpdated));
            Scan("projectRoles", PompLanguage.Pick("프로젝트 역할", "Project roles"), category => InspectProjectRoles(category, root));
            Scan("workspaceFiles", PompLanguage.Pick("작업 영역 파일", "Workspace files"), category => InspectWorkspaceFiles(category, data, root));
            Scan("sessions", PompLanguage.Pick("대화", "Sessions"), category => InspectSessions(category, data, root, home));
            Scan("sessionTitles", PompLanguage.Pick("대화 제목", "Session titles"), category => InspectSessionTitles(category, root));
            Scan("chatTabs", PompLanguage.Pick("대화 탭", "Chat tabs"), category => InspectJson(category,
                Path.Combine(ProjectData.LocalFolder(root), ConversationTabStore.FileName), ConversationTabStore.MaxBytes,
                ConversationTabStore.StoreGate, ConvertChatTabs));
            return items;
        }

        private static Item? InspectJson(string category, string file, int limit, object gate, Func<JObject, int> convert, Action<string>? notify = null)
        {
            if (!LocalStoreJson.Exists(file)) return null;
            var bytes = ToolResourceFiles.Read(file, limit);
            var root = LocalStoreJson.Parse(ToolResourceFiles.Text(bytes));
            var count = convert(root);
            if (count == 0) return null;
            var payload = root.ToString(Formatting.None);
            if (Encoding.UTF8.GetByteCount(payload) > limit || convert(LocalStoreJson.Parse(payload)) != 0)
                throw new InvalidDataException("Invalid converted store.");
            var hash = ToolResourceFiles.Hash(bytes);
            return new Item(category, count, category + ":" + ToolResourceFiles.Hash(file) + ":" + hash, () =>
            {
                lock (gate)
                {
                    LocalStoreJson.RequireHash(file, hash, limit);
                    var stem = Path.Combine(Path.GetDirectoryName(file)!, Path.GetFileNameWithoutExtension(file));
                    var backup = stem + ".backup.json";
                    if (LocalStoreJson.Exists(backup)) backup = stem + ".backup." + Guid.NewGuid().ToString("N") + ".json";
                    var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        using (var writer = new StreamWriter(stream, new UTF8Encoding(false, true))) writer.Write(payload);
                        ProjectData.CheckDirectPath(temp);
                        LocalStoreJson.RequireHash(backup, null);
                        // Backup and replacement are one operation. No fallback to creating a vanished source.
                        using var pin = LocalStoreJson.Pin(file, hash, limit);
                        File.Replace(temp, file, backup);
                    }
                    finally { TryDelete(temp); }
                }
                notify?.Invoke(file);
            });
        }

        // Only this one-time cleanup accepts the redundant envelope field. Its value never selects a schema.
        private static bool RemoveStamp(JObject root)
        {
            if (root["version"] is JContainer) throw new InvalidDataException();
            return root.Remove("version");
        }

        private static int ConvertApiKeys(JObject root)
        {
            var changed = RemoveStamp(root);
            if (root["keys"] is not JObject keys) throw new InvalidDataException();
            foreach (var property in keys.Properties())
            {
                if (property.Value is JObject single)
                {
                    // Detach rather than reconstructing the row: retain labels, ids and uncatalogued providers.
                    var list = new JArray();
                    property.Value = list;
                    single["id"] ??= "default";
                    list.Add(single);
                    changed = true;
                }
                if (property.Value is not JArray entries) throw new InvalidDataException();
                // A missing flag is unambiguous only for the sole key or alongside an explicit active key.
                foreach (var token in entries)
                {
                    if (token is not JObject entry) throw new InvalidDataException();
                    if (entry["active"] != null) continue;
                    entry["active"] = entries.Count == 1;
                    changed = true;
                }
            }
            ProviderCredentialStore.ValidateCurrent(root, out var count);
            return changed ? Math.Max(count, 1) : 0;
        }

        private static int ConvertSkillSwitches(JObject root)
        {
            var changed = RemoveStamp(root);
            if (root["disabled"] is JArray disabled)
            {
                if (root.Count != 1) throw new InvalidDataException();
                root.Remove("disabled");
                root["off"] = disabled;
                changed = true;
            }
            if (root["on"] == null && root["off"] == null) throw new InvalidDataException();
            if (root["on"] == null) { root["on"] = new JArray(); changed = true; }
            if (root["off"] == null) { root["off"] = new JArray(); changed = true; }
            var switches = SkillSwitchStore.ValidateCurrent(root);
            return changed ? Math.Max(switches.On.Count + switches.Off.Count, 1) : 0;
        }

        private static bool IsLegacyTabId(string? id) => id?.StartsWith("antigravity-acp:", StringComparison.Ordinal) == true;

        private static bool IsLegacyRow(JObject row) => IsLegacyTabId((string?)row["sessionId"]) || (string?)row["backend"] == "acp";

        internal static int CountLegacyChatTabs(JObject root)
        {
            if (root["conversations"] is not JArray rows) throw new InvalidDataException("Invalid chat tab store.");
            var count = 0;
            if (root["main"]?.Type == JTokenType.String && IsLegacyTabId((string?)root["main"])) count++;
            if (root["selected"]?.Type == JTokenType.String && IsLegacyTabId((string?)root["selected"])) count++;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var token in rows)
            {
                if (token is not JObject row || row["sessionId"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string?)row["sessionId"])
                    || !ids.Add((string)row["sessionId"]!) || (row["backend"] != null && (row["backend"]?.Type != JTokenType.String
                    || (string?)row["backend"] is not ("omp" or "acp")))) throw new InvalidDataException("Invalid chat tab entry.");
                if (IsLegacyRow(row)) count++;
            }
            return count;
        }

        private static int ConvertChatTabs(JObject root)
        {
            var count = CountLegacyChatTabs(root);
            if (count != 0)
            {
                RemoveStamp(root);
                var rows = (JArray)root["conversations"]!;
                var removed = new HashSet<string>(StringComparer.Ordinal);
                for (var i = rows.Count - 1; i >= 0; --i)
                {
                    var row = (JObject)rows[i]!;
                    if (!IsLegacyRow(row)) continue;
                    removed.Add((string)row["sessionId"]!);
                    rows.RemoveAt(i);
                }
                foreach (var field in new[] { "main", "selected" })
                    if (root[field]?.Type == JTokenType.String && (IsLegacyTabId((string?)root[field]) || removed.Contains((string)root[field]!)))
                        root[field] = JValue.CreateNull();
            }
            ConversationTabStore.ValidateCurrent(root);
            return count;
        }

        private sealed record Move(string Source, string Target, string Hash, bool Title = false);

        private static string Digest(string file) => ToolResourceFiles.HashFile(file, long.MaxValue) ?? throw new IOException("Could not read file.");

        private static string Key(string category, List<Move> moves, string? extra = null)
        {
            moves.Sort((a, b) => StringComparer.Ordinal.Compare(a.Source, b.Source));
            var key = new StringBuilder(extra);
            foreach (var move in moves)
                key.Append('\0').Append(move.Source).Append('\0').Append(move.Target).Append('\0').Append(move.Hash).Append(move.Title ? '+' : '-');
            return category + ":" + ToolResourceFiles.Hash(key.ToString());
        }

        private static Item? InspectProjectRoles(string category, string root)
        {
            var legacy = Path.Combine(root, ".omp", "agents");
            if (!Directory.Exists(legacy)) return null;
            var target = Path.Combine(ProjectData.ProjectFolder(root), "agents");
            ProjectData.CheckDirectPath(legacy);
            ProjectData.CheckDirectPath(target);
            var moves = new List<Move>();
            foreach (var file in Directory.EnumerateFiles(legacy, "*.md"))
            {
                var dest = Path.Combine(target, Path.GetFileName(file));
                if (!LocalStoreJson.Exists(dest)) moves.Add(new Move(file, dest, Digest(file)));
            }
            if (moves.Count == 0 && Directory.EnumerateFileSystemEntries(legacy).Any()) return null;
            return new Item(category, Math.Max(moves.Count, 1), Key(category, moves, legacy + "\0" + target), () =>
            {
                lock (ToolResourceFiles.Gate)
                {
                    VerifyFolder(legacy, target, moves.Count == 0);
                    CommitMoves(moves, root);
                    DeleteIfEmpty(legacy);
                    DeleteIfEmpty(Path.GetDirectoryName(legacy)!);
                }
            });
        }

        private static Item? InspectWorkspaceFiles(string category, string data, string root)
        {
            var local = ProjectData.LocalFolder(root);
            var moves = new List<Move>();
            void CheckCandidate(string source, string targetName)
            {
                if (!File.Exists(source)) return;
                var target = Path.Combine(local, targetName);
                if (LocalStoreJson.Exists(target)) return;
                var prior = moves.Find(m => m.Target == target);
                if (prior != null)
                {
                    if (prior.Source != source) throw new InvalidDataException("Conflicting workspace files.");
                    return;
                }
                moves.Add(new Move(source, target, Digest(source)));
            }
            foreach (var folder in WorkspaceJsonFolders)
            {
                CheckCandidate(LegacyPath(data, folder, root), folder + ".json");
                if (folder is "background-agents" or "code-summaries")
                    CheckCandidate(LegacyHashPathExactCase(data, folder, root), folder + ".json");
            }
            CheckCandidate(LegacyHashPathExactCase(data, "vectors", root, ".bin"), "vectors.bin");
            CheckCandidate(Path.Combine(data, "terminal-jobs.json"), "terminal-jobs.json");
            if (moves.Count == 0) return null;
            return new Item(category, moves.Count, Key(category, moves), () =>
            {
                lock (ToolResourceFiles.Gate) CommitMoves(moves, root, () => ProjectData.Prepare(root));
            });
        }

        private static Item? InspectSessions(string category, string data, string root, string home)
        {
            var legacy = LegacySessionFolder(root, home);
            if (!Directory.Exists(legacy)) return null;
            var local = ProjectData.LocalFolder(root);
            var target = Path.Combine(local, "sessions");
            // omp's default directory also belongs to standalone CLI sessions. A shared cwd does
            // not authorize POMP to read, move or remove those journals and their artifact trees.
            var index = Path.Combine(local, "recent-sessions.json");
            var indexSource = LocalStoreJson.Exists(index) ? index : LegacyPath(data, "recent-sessions", root);
            var references = LocalStoreJson.Read(indexSource, RecentSessionStore.MaxStoreBytes, true, out var indexHash);
            if (references == null) return null;
            var comparer = Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var moves = new List<Move>();
            var movedFiles = new HashSet<string>(comparer);
            var artifactFolders = new List<string>();
            foreach (var row in RecentSessionStore.Validate(references, root))
            {
                var path = (string)row["path"]!;
                if (!comparer.Equals(Path.GetDirectoryName(path), legacy) || !LocalStoreJson.Exists(path)) continue;
                var stem = Path.GetFileNameWithoutExtension(path);
                if (stem is "" or "." or ".." || !comparer.Equals(Path.GetFullPath(path), path))
                    throw new InvalidDataException("Invalid session path.");
                var start = moves.Count;
                var folderStart = artifactFolders.Count;
                try
                {
                    var dest = Path.Combine(target, Path.GetFileName(path));
                    if (LocalStoreJson.Exists(dest)) throw new InvalidDataException("Conflicting session files.");
                    var title = RecentSessionStore.NeedsTitleSlot(path, root, strict: true, expectedSessionId: (string)row["sessionId"]!);
                    moves.Add(new Move(path, dest, Digest(path), title));
                    var artifacts = Path.Combine(legacy, stem);
                    if (Directory.Exists(artifacts)) CollectArtifacts(artifacts, Path.Combine(target, stem), moves, artifactFolders);
                    if (!movedFiles.Add(path)) throw new InvalidDataException("Duplicate session reference.");
                }
                catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
                {
                    // Leave the entire live session (including its index entry) for the next inspection.
                    moves.RemoveRange(start, moves.Count - start);
                    artifactFolders.RemoveRange(folderStart, artifactFolders.Count - folderStart);
                }
            }
            if (moves.Count == 0) return null;
            var key = Key(category, moves, legacy + "\0" + target + "\0" + indexHash);
            return new Item(category, movedFiles.Count, key, () =>
            {
                lock (ToolResourceFiles.Gate)
                {
                    VerifyFolder(legacy, target, false);
                    LocalStoreJson.RequireHash(index, indexHash);
                    CommitMoves(moves, root, () =>
                    {
                        ProjectData.Prepare(root);
                        Directory.CreateDirectory(target);
                    }, () => new RecentSessionStore(data, root).Relocate(movedFiles, target, indexHash!));
                    for (var i = artifactFolders.Count - 1; i >= 0; --i)
                    {
                        ProjectData.CheckDirectPath(artifactFolders[i]);
                        DeleteIfEmpty(artifactFolders[i]);
                    }
                    DeleteIfEmpty(legacy);
                }
            });
        }

        private static void CollectArtifacts(string source, string target, List<Move> moves, List<string> folders)
        {
            var pending = new Stack<(string Source, string Target)>();
            pending.Push((source, target));
            while (pending.Count != 0)
            {
                var (folder, destination) = pending.Pop();
                ProjectData.CheckDirectPath(folder);
                ProjectData.CheckDirectPath(destination);
                if (File.Exists(destination)) throw new InvalidDataException("Conflicting session folder.");
                folders.Add(folder);
                foreach (var path in Directory.EnumerateFileSystemEntries(folder))
                {
                    ToolResourceFiles.CheckNotLinked(path);
                    var dest = Path.Combine(destination, Path.GetFileName(path));
                    if (Directory.Exists(path)) pending.Push((path, dest));
                    else
                    {
                        if (LocalStoreJson.Exists(dest)) throw new InvalidDataException("Conflicting session files.");
                        moves.Add(new Move(path, dest, Digest(path)));
                    }
                }
            }
        }

        private static Item? InspectSessionTitles(string category, string root)
        {
            var folder = Path.Combine(ProjectData.LocalFolder(root), "sessions");
            if (!Directory.Exists(folder)) return null;
            ProjectData.CheckDirectPath(folder);
            var pending = new List<Move>();
            foreach (var path in Directory.EnumerateFiles(folder, "*.jsonl"))
            {
                try
                {
                    if (RecentSessionStore.NeedsTitleSlot(path, root, strict: true)) pending.Add(new Move(path, path, Digest(path), true));
                }
                catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
                {
                    // The engine is appending to this journal. Other closed sessions can still be updated.
                }
            }
            if (pending.Count == 0) return null;
            return new Item(category, pending.Count, Key(category, pending), () =>
            {
                lock (ToolResourceFiles.Gate)
                {
                    foreach (var move in pending) LocalStoreJson.RequireHash(move.Source, move.Hash);
                    foreach (var move in pending)
                        if (!RecentSessionStore.PrependTitleSlot(move.Source, root, move.Hash)) throw LocalStoreJson.Changed();
                }
            });
        }

        private static void VerifyFolder(string source, string target, bool empty)
        {
            ProjectData.CheckDirectPath(source);
            ProjectData.CheckDirectPath(target);
            if (!Directory.Exists(source) || File.Exists(target) || (empty && Directory.EnumerateFileSystemEntries(source).Any()))
                throw LocalStoreJson.Changed();
        }

        private static void CommitMoves(List<Move> moves, string root, Action? prepare = null, Action? relocate = null)
        {
            // Preflight the entire group before any mkdir, copy or rename. Never enumerate a fresh set of files to move.
            foreach (var move in moves)
            {
                LocalStoreJson.RequireHash(move.Source, move.Hash);
                LocalStoreJson.RequireHash(move.Target, null);
            }
            prepare?.Invoke();
            var published = new List<(Move Move, string Hash, bool Copied)>();
            try
            {
                foreach (var move in moves)
                {
                    ProjectData.CheckDirectPath(move.Target);
                    Directory.CreateDirectory(Path.GetDirectoryName(move.Target)!);
                    ProjectData.CheckDirectPath(move.Target);
                    ProjectData.CheckDirectPath(move.Source);
                    if (!move.Title && string.Equals(Path.GetPathRoot(move.Source), Path.GetPathRoot(move.Target), StringComparison.OrdinalIgnoreCase))
                    {
                        using var pin = LocalStoreJson.Pin(move.Source, move.Hash);
                        File.Move(move.Source, move.Target);
                        published.Add((move, move.Hash, false));
                    }
                    else
                    {
                        var temp = move.Target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        try
                        {
                            File.Copy(move.Source, temp, overwrite: false);
                            if (move.Title)
                            {
                                if (!RecentSessionStore.PrependTitleSlot(temp, root, move.Hash)) throw LocalStoreJson.Changed();
                            }
                            else LocalStoreJson.RequireHash(temp, move.Hash);
                            var hash = move.Title ? Digest(temp) : move.Hash;
                            ProjectData.CheckDirectPath(move.Target);
                            File.Move(temp, move.Target);
                            published.Add((move, hash, true));
                        }
                        finally { TryDelete(temp); }
                    }
                }
                relocate?.Invoke();
            }
            catch
            {
                foreach (var (move, hash, copied) in published)
                {
                    // A concurrent edit is never rolled back or deleted.
                    if (Digest(move.Target) != hash) continue;
                    if (copied) File.Delete(move.Target);
                    else if (!LocalStoreJson.Exists(move.Source)) File.Move(move.Target, move.Source);
                }
                throw;
            }
            foreach (var (move, hash, copied) in published)
            {
                if (!copied) continue;
                using var target = LocalStoreJson.Pin(move.Target, hash);
                using var source = LocalStoreJson.Pin(move.Source, move.Hash);
                File.Delete(move.Source);
            }
        }

        private static void DeleteIfEmpty(string folder)
        {
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }

        private static void TryDelete(string file)
        {
            try { File.Delete(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
