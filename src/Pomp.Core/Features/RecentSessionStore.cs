using System;
using System.Collections.Generic;
using System.Globalization;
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
    /// <summary>Remembered omp references plus a read-only view of the active workspace's session folder (no count limit; sizes bound the store and cache).</summary>
    public sealed class RecentSessionStore
    {
        private const int ReadBudget = 64 * 1024;
        private const int TitleSlotBytes = 256;
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        /// <summary>The remembered references' file; past it the conversations visited longest ago are forgotten first.</summary>
        internal const int MaxStoreBytes = 1024 * 1024;
        /// <summary>The cached metadata of all workspaces together (characters, roughly); past it the entries cached first go first.</summary>
        private const long CacheBudget = 16L * 1024 * 1024;
        private static long cacheSize;
        private readonly string root, file;
        private static StringComparison Comparison => Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        private static StringComparer PathComparer => Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        private static readonly object CacheLock = new object();
        private static readonly object WriteGate = new object();
        private static readonly Dictionary<string, CachedSession> Cache = new Dictionary<string, CachedSession>(PathComparer);

        public RecentSessionStore(string dataDirectory, string workspaceRoot)
        {
            root = Path.GetFullPath(workspaceRoot);
            file = ProjectData.File(root, "recent-sessions.json", Path.Combine(dataDirectory, "recent-sessions", ContentHash.Compute(Path.DirectorySeparatorChar == '\\' ? root.ToLowerInvariant() : root) + ".json"));
        }

        /// <summary>Points the remembered conversations that were in <paramref name="fromFolder"/> at <paramref name="toFolder"/> (their files moved there).</summary>
        internal void Relocate(string fromFolder, string toFolder)
        {
            lock (WriteGate)
            {
                ProjectData.CheckDirectPath(file);
                if (!File.Exists(file)) return;
                ProjectData.CheckDirectPath(file + ".lock");
                using var lease = new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                // A store that cannot be used has no reference to move; the next visited conversation writes it anew.
                if (!TryRead(out var rows)) return;
                var changed = false;
                var from = Path.GetFullPath(fromFolder).TrimEnd('\\', '/');
                foreach (var row in rows.OfType<JObject>())
                {
                    var path = (string)row["path"]!;
                    if (!string.Equals(Path.GetDirectoryName(path), from, Comparison)) continue;
                    var moved = Path.Combine(Path.GetFullPath(toFolder), Path.GetFileName(path));
                    row["path"] = moved; row["id"] = ContentHash.Compute(moved); changed = true;
                }
                if (changed) AtomicFile.WriteAllText(file, new JObject { ["version"] = 1, ["root"] = root, ["entries"] = rows }.ToString(Formatting.None));
            }
        }

        public bool Remember(string sessionId, string sessionPath, string name)
        {
            if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 256 || !Path.IsPathRooted(sessionPath) || sessionPath.Length > 4096 || sessionPath.Any(char.IsControl)) throw new ArgumentException("Invalid session reference.");
            var path = Path.GetFullPath(sessionPath);
            if (!string.Equals(Path.GetExtension(path), ".jsonl", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Expected a JSONL session file.");
            ProjectData.CheckDirectPath(path);
            if (!File.Exists(path)) return false; // omp may not have persisted an empty session yet
            lock (WriteGate)
            {
                ProjectData.CheckDirectPath(file); Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                ProjectData.CheckDirectPath(file + ".lock");
                using var lease = new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                // Runs whenever an engine starts or restores a conversation: a damaged store is replaced, never a reason to fail there.
                TryRead(out var rows);
                foreach (var prior in rows.OfType<JObject>().Where(r => string.Equals((string?)r["path"], path, Comparison)).ToArray()) prior.Remove();
                rows.Insert(0, new JObject { ["id"] = ContentHash.Compute(path), ["sessionId"] = sessionId, ["path"] = path, ["name"] = name.Length > 160 ? name.Substring(0,160) : name, ["visitedUtc"] = DateTimeOffset.UtcNow.ToString("O") });
                var size = Encoding.UTF8.GetByteCount(new JObject { ["version"] = 1, ["root"] = root, ["entries"] = rows }.ToString(Formatting.None));
                while (size > MaxStoreBytes && rows.Count > 1) { size -= Encoding.UTF8.GetByteCount(rows.Last!.ToString(Formatting.None)) + 1; rows.RemoveAt(rows.Count - 1); }
                AtomicFile.WriteAllText(file, new JObject { ["version"] = 1, ["root"] = root, ["entries"] = rows }.ToString(Formatting.None));
                return true;
            }
        }

        public JObject List(string? currentSessionFile = null, string? currentSessionId = null, string? currentName = null)
        {
            var remembered = Read().OfType<JObject>().ToArray();
            var paths = new Dictionary<string, JObject?>(PathComparer);
            foreach (var row in remembered) paths[(string)row["path"]!] = row;
            foreach (var path in FolderFiles(currentSessionFile)) if (!paths.ContainsKey(path)) paths[path] = null;
            var entries = new List<JObject>();
            foreach (var pair in paths)
            {
                var metadata = ReadSession(pair.Key);
                if (metadata == null) continue;
                var row = pair.Value;
                var entry = (JObject)metadata.DeepClone();
                entry["id"] = row?["id"]?.DeepClone() ?? new JValue(ContentHash.Compute(pair.Key));
                if (row?["visitedUtc"]?.Type == JTokenType.String) entry["visitedUtc"] = row["visitedUtc"]!.DeepClone();
                var isCurrent = !string.IsNullOrEmpty(currentSessionFile) && string.Equals(pair.Key, currentSessionFile, Comparison);
                if (isCurrent || (!string.IsNullOrEmpty(currentSessionId) && (string?)entry["sessionId"] == currentSessionId))
                {
                    entry["current"] = true;
                    if (!string.IsNullOrEmpty(currentSessionId)) entry["sessionId"] = currentSessionId;
                    if (!string.IsNullOrWhiteSpace(currentName)) SetTitle(entry, currentName);
                }
                else if (entry["name"] == null && !string.IsNullOrWhiteSpace((string?)row?["name"])) SetTitle(entry, (string?)row?["name"]);
                entry.Remove("firstMessage");
                entries.Add(entry);
            }
            return new JObject { ["root"] = root, ["entries"] = new JArray(entries.OrderByDescending(e => (string?)e["modifiedUtc"], StringComparer.Ordinal)
                .ThenByDescending(e => (string?)e["visitedUtc"], StringComparer.Ordinal).ThenBy(e => (string?)e["id"], StringComparer.Ordinal)) };
        }

        /// <summary>
        /// Resolves a saved tab by native session id, not by a title, modification time or filename. The engine can write its first
        /// message after Remember checked for the file; an interrupted final record must not hide a readable identity header.
        /// </summary>
        internal string? FindConversationFile(string sessionId)
        {
            Exception? unavailable = null;
            bool Matches(string path, bool expected)
            {
                try
                {
                    var header = ReadHeader(path);
                    if (header.GetString("id") == sessionId)
                    {
                        expected = true;
                        if (header.GetString("cwd") is not string cwd || (Path.IsPathRooted(cwd) &&
                            string.Equals(Path.GetFullPath(cwd).TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), Comparison))) return true;
                    }
                    if (expected) unavailable = new InvalidDataException("The saved conversation header does not match this workspace and conversation.");
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                catch (Exception ex) when (IsFileFailure(ex) || ex is JsonException || ex is InvalidDataException)
                { if (expected) unavailable = ex; }
                return false;
            }

            try
            {
                TryRead(out var rows);
                foreach (var row in rows.OfType<JObject>())
                    if ((string?)row["sessionId"] == sessionId && Matches((string)row["path"]!, true)) return (string)row["path"]!;
            }
            catch (Exception ex) when (IsFileFailure(ex)) { unavailable = ex; }

            var folder = Path.Combine(ProjectData.LocalFolder(root), "sessions");
            ProjectData.CheckDirectPath(folder);
            var nativeSuffix = "_" + sessionId;
            try
            {
                foreach (var path in Directory.EnumerateFiles(folder, "*.jsonl", SearchOption.TopDirectoryOnly))
                    if (Matches(path, Path.GetFileNameWithoutExtension(path).EndsWith(nativeSuffix, StringComparison.Ordinal))) return path;
            }
            catch (DirectoryNotFoundException) { }
            if (unavailable != null) throw new IOException("The saved conversation could not be verified.", unavailable);
            return null;
        }

        // omp writes a fixed-width title slot followed by the session header; older versions put the header first.
        // Read only those lines, with a bound even if a damaged file contains no newline.
        private static JObject ReadHeader(string path)
        {
            ProjectData.CheckDirectPath(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            var line = new StringBuilder();
            for (var index = 0; index < 2; index++)
            {
                int c;
                while ((c = reader.Read()) != -1 && c != '\n')
                {
                    if (line.Length >= ReadBudget) throw new InvalidDataException("Session header is too large.");
                    line.Append((char)c);
                }
                var row = JObject.Parse(line.ToString());
                if (row.GetString("type") == "session") return row;
                if (row.GetString("type") != "title") break;
                line.Clear();
            }
            throw new InvalidDataException("Invalid session header.");
        }

        public string Resolve(string expectedRoot, string id, string? currentSessionFile = null)
        {
            if (!string.Equals(expectedRoot, root, Comparison)) throw new InvalidOperationException("Workspace changed.");
            // Handles are hashes issued by this host, never a path (nor an encoded path) supplied by the page.
            if (string.IsNullOrEmpty(id) || id.Length > 128 || id.Any(c => !((c >= 'a' && c <= 'f') || (c >= '0' && c <= '9'))))
                throw new InvalidOperationException("Invalid session handle.");
            var row = Read().FirstOrDefault(r => (string?)r["id"] == id);
            var path = row == null ? FolderFiles(currentSessionFile).FirstOrDefault(candidate => ContentHash.Compute(candidate) == id) : (string?)row["path"];
            if (path == null) throw new InvalidOperationException("Session is not in this workspace's session list.");
            ProjectData.CheckDirectPath(path);
            if (!File.Exists(path)) throw new FileNotFoundException("The recorded session file is unavailable.");
            return path;
        }

        internal (string Id, string Path) ResolveForOpen(string expectedRoot, string handle, string? currentFile)
        {
            var path = Resolve(expectedRoot, handle, currentFile);
            var header = ReadHeader(path);
            var id = header.GetString("id");
            if (string.IsNullOrWhiteSpace(id) || id!.Length > 256 || id.Any(char.IsControl) || id.StartsWith("antigravity-acp:", StringComparison.Ordinal)
                || (header.GetString("cwd") is string cwd && !WorkspaceOrigin.IsCurrentOrPrevious(root, cwd)))
                throw new InvalidOperationException(PompLanguage.Pick("대화가 현재 작업 영역과 일치하지 않아요.", "The conversation does not match the current workspace."));
            return (id, path);
        }

        internal SessionDeletionTarget ResolveForDeletion(string expectedRoot, string id, string expectedSessionId, string? currentSessionFile, string? currentSessionId, string? currentName)
        {
            if (string.IsNullOrEmpty(currentSessionFile)) throw new InvalidOperationException(PompLanguage.Pick("대화 폴더를 확인할 수 없어요.", "The conversation folder is unavailable."));
            if (!string.Equals(expectedRoot, root, Comparison) || string.IsNullOrWhiteSpace(expectedSessionId))
                throw new InvalidOperationException(PompLanguage.Pick("삭제할 대화가 바뀌었어요. 목록을 새로 고쳐 주세요.", "The conversation to delete changed. Refresh the list."));
            var listed = (List(currentSessionFile, currentSessionId, currentName)["entries"] as JArray)?.OfType<JObject>().FirstOrDefault(entry => (string?)entry["id"] == id);
            if (listed == null) throw new InvalidOperationException(PompLanguage.Pick("이 작업 영역의 대화 목록에 없어요.", "The conversation is not listed in this workspace."));
            if ((string?)listed["sessionId"] != expectedSessionId)
                throw new InvalidOperationException(PompLanguage.Pick("선택한 대화와 파일의 세션 ID가 달라요.", "The selected conversation and the file have different session IDs."));
            var path = Resolve(root, id, currentSessionFile);
            var folder = Path.GetDirectoryName(Path.GetFullPath(currentSessionFile))!;
            if (!string.Equals(Path.GetDirectoryName(path), folder, Comparison)) throw new InvalidOperationException(PompLanguage.Pick("대화 파일이 현재 대화 폴더 밖에 있어요.", "The conversation file is outside the active conversation folder."));
            ProjectData.CheckDirectPath(path);
            // Read the real header again; a cached title or remembered reference is not deletion authority. The engine keeps the
            // active conversation's file open for appending: read it shared, as Preview does, or the current conversation cannot be deleted.
            var header = ReadHeader(path);
            if (header.GetString("id") != (string?)listed["sessionId"] ||
                (header.GetString("cwd") is string cwd && !WorkspaceOrigin.IsCurrentOrPrevious(root, cwd)))
                throw new InvalidOperationException(PompLanguage.Pick("대화가 현재 작업 영역과 일치하지 않아요.", "The conversation does not match the current workspace."));
            var artifacts = path.Substring(0, path.Length - ".jsonl".Length);
            var target = new SessionDeletionTarget(path, expectedSessionId, artifacts,
                (int?)listed["messageCount"] == 0 && string.IsNullOrWhiteSpace((string?)listed["name"]));
            target.Validate();
            return target;
        }

        internal (string Path, string SessionId) ResolveForRename(string expectedRoot, string id, string expectedSessionId, string? currentSessionFile, string? currentSessionId, string? currentName)
        {
            if (!string.Equals(expectedRoot, root, Comparison) || string.IsNullOrWhiteSpace(expectedSessionId))
                throw new InvalidOperationException(PompLanguage.Pick("선택한 대화가 바뀌었어요. 목록을 새로 고쳐 주세요.", "The selected conversation changed. Refresh the list."));
            var listed = (List(currentSessionFile, currentSessionId, currentName)["entries"] as JArray)?.OfType<JObject>().FirstOrDefault(entry => (string?)entry["id"] == id);
            if (listed == null) throw new InvalidOperationException(PompLanguage.Pick("이 작업 영역의 대화 목록에 없어요.", "The conversation is not listed in this workspace."));
            if ((string?)listed["sessionId"] != expectedSessionId)
                throw new InvalidOperationException(PompLanguage.Pick("선택한 대화와 파일의 세션 ID가 달라요.", "The selected conversation and the file have different session IDs."));
            var path = Resolve(root, id, currentSessionFile);
            var folder = string.IsNullOrEmpty(currentSessionFile)
                ? Path.Combine(ProjectData.LocalFolder(root), "sessions")
                : Path.GetDirectoryName(Path.GetFullPath(currentSessionFile!))!;
            if (!string.Equals(Path.GetDirectoryName(path), folder, Comparison))
                throw new InvalidOperationException(PompLanguage.Pick("대화 파일이 현재 대화 폴더 밖에 있어요.", "The conversation file is outside the active conversation folder."));
            ProjectData.CheckDirectPath(path);
            var header = ReadHeader(path);
            if (header.GetString("id") != expectedSessionId ||
                (header.GetString("cwd") is string cwd && !WorkspaceOrigin.IsCurrentOrPrevious(root, cwd)))
                throw new InvalidOperationException(PompLanguage.Pick("대화가 현재 작업 영역과 일치하지 않아요.", "The conversation does not match the current workspace."));
            return (path, expectedSessionId);
        }

        /// <summary>
        /// Formats omp's fixed 256-byte line-1 title slot (<c>{"type":"title","v":1,...}\n</c>),
        /// truncating on Unicode scalar-value boundaries if the UTF-8 JSON exceeds 256 bytes.
        /// </summary>
        internal static byte[] FormatTitleSlot(string title, DateTimeOffset updatedAt, out string fittedTitle)
        {
            var clean = SingleLine(title, 120);
            if (clean.Length == 0) throw new ArgumentException(PompLanguage.Pick("세션 이름이 올바르지 않아요.", "The session name is invalid."));
            var stamp = updatedAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

            string Serialize(string value, string pad) =>
                new JObject
                {
                    ["type"] = "title",
                    ["v"] = 1,
                    ["title"] = value,
                    ["source"] = "user",
                    ["updatedAt"] = stamp,
                    ["pad"] = pad,
                }.ToString(Formatting.None) + "\n";

            var ends = new List<int>(clean.Length + 1) { 0 };
            for (var i = 0; i < clean.Length; i++)
            {
                if (char.IsHighSurrogate(clean[i]) && i + 1 < clean.Length && char.IsLowSurrogate(clean[i + 1])) i++;
                ends.Add(i + 1);
            }

            var low = 0; var high = ends.Count - 1; var best = "";
            while (low <= high)
            {
                var mid = (low + high) / 2;
                var candidate = clean.Substring(0, ends[mid]);
                if (Utf8NoBom.GetByteCount(Serialize(candidate, "")) <= TitleSlotBytes)
                {
                    best = candidate;
                    low = mid + 1;
                }
                else high = mid - 1;
            }
            best = best.TrimEnd();
            if (best.Length == 0) throw new ArgumentException(PompLanguage.Pick("세션 이름이 올바르지 않아요.", "The session name is invalid."));

            var padCount = TitleSlotBytes - Utf8NoBom.GetByteCount(Serialize(best, ""));
            if (padCount < 0) throw new InvalidOperationException("Session title slot metadata exceeds fixed slot size.");
            var bytes = Utf8NoBom.GetBytes(Serialize(best, new string(' ', padCount)));
            if (bytes.Length != TitleSlotBytes) throw new InvalidOperationException("Session title slot serialization failed to produce fixed-width output.");
            fittedTitle = best;
            return bytes;
        }

        /// <summary>
        /// Renames an inactive session file on disk (not owned by any live omp process) by updating or prepending omp's
        /// fixed 256-byte title slot, refreshing the remembered reference, and evicting cached metadata.
        /// </summary>
        internal string RenameOffline(string path, string expectedSessionId, string name)
        {
            ProjectData.CheckDirectPath(path);
            var slot = FormatTitleSlot(name, DateTimeOffset.UtcNow, out var fittedTitle);
            var rewriteBodyOffset = -1L;

            // Open exclusively so a live omp process or another writer cannot race with the title update.
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    var info = ReadOpeningLines(stream);
                    if (info.SessionHeader.GetString("id") != expectedSessionId ||
                        (info.SessionHeader.GetString("cwd") is string cwd && !WorkspaceOrigin.IsCurrentOrPrevious(root, cwd)))
                        throw new InvalidOperationException(PompLanguage.Pick("대화가 현재 작업 영역과 일치하지 않아요.", "The conversation does not match the current workspace."));

                    if (info.HasExactTitleSlot)
                    {
                        stream.Position = 0;
                        stream.Write(slot, 0, slot.Length);
                        stream.Flush();
                    }
                    else
                    {
                        rewriteBodyOffset = info.SessionLineOffset;
                    }
                }
            }
            catch (IOException ex) when (ex is not FileNotFoundException && ex is not DirectoryNotFoundException)
            {
                throw new InvalidOperationException(PompLanguage.Pick("다른 창이나 프로세스에서 사용 중인 대화예요. 닫은 뒤 다시 시도해 주세요.", "This conversation is in use by another window or process. Close it and try again."), ex);
            }

            if (rewriteBodyOffset >= 0)
            {
                // Legacy session file without a 256-byte title slot: atomically prepend the slot before the session header line.
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                    using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        output.Write(slot, 0, slot.Length);
                        input.Position = rewriteBodyOffset;
                        input.CopyTo(output);
                        output.Flush();
                    }
                    File.Replace(temp, path, null);
                }
                catch (IOException ex) when (ex is not FileNotFoundException && ex is not DirectoryNotFoundException)
                {
                    throw new InvalidOperationException(PompLanguage.Pick("다른 창이나 프로세스에서 사용 중인 대화예요. 닫은 뒤 다시 시도해 주세요.", "This conversation is in use by another window or process. Close it and try again."), ex);
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }

            InvalidateCache(path);
            UpdateRememberedName(expectedSessionId, path, fittedTitle);
            return fittedTitle;
        }

        internal static void InvalidateCache(string path)
        {
            lock (CacheLock) if (Cache.TryGetValue(path, out var cached)) { cacheSize -= cached.Size; Cache.Remove(path); }
        }

        private void UpdateRememberedName(string sessionId, string path, string name)
        {
            lock (WriteGate)
            {
                ProjectData.CheckDirectPath(file);
                if (!File.Exists(file)) return;
                ProjectData.CheckDirectPath(file + ".lock");
                using var lease = new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                if (!TryRead(out var rows)) return;
                var changed = false;
                var trimmed = name.Length > 160 ? name.Substring(0, 160) : name;
                foreach (var row in rows.OfType<JObject>())
                {
                    if ((string?)row["sessionId"] != sessionId && !string.Equals((string?)row["path"], path, Comparison)) continue;
                    if ((string?)row["name"] == trimmed) continue;
                    row["name"] = trimmed;
                    changed = true;
                }
                if (!changed) return;
                var size = Encoding.UTF8.GetByteCount(new JObject { ["version"] = 1, ["root"] = root, ["entries"] = rows }.ToString(Formatting.None));
                while (size > MaxStoreBytes && rows.Count > 1) { size -= Encoding.UTF8.GetByteCount(rows.Last!.ToString(Formatting.None)) + 1; rows.RemoveAt(rows.Count - 1); }
                AtomicFile.WriteAllText(file, new JObject { ["version"] = 1, ["root"] = root, ["entries"] = rows }.ToString(Formatting.None));
            }
        }

        private static (bool HasExactTitleSlot, long SessionLineOffset, JObject SessionHeader) ReadOpeningLines(Stream stream)
        {
            var (firstBytes, firstLf, _) = ReadRawLine(stream);
            if (firstBytes.Length == 0) throw new InvalidDataException("Invalid session header.");
            var hasBom = firstBytes.Length >= 3 && firstBytes[0] == 0xEF && firstBytes[1] == 0xBB && firstBytes[2] == 0xBF;
            var firstText = Utf8NoBom.GetString(firstBytes, hasBom ? 3 : 0, firstBytes.Length - (hasBom ? 3 : 0)).TrimEnd('\r', '\n');
            var first = JObject.Parse(firstText);
            var firstType = first.GetString("type");
            if (firstType == "session") return (false, hasBom ? 3L : 0L, first);
            if (firstType != "title") throw new InvalidDataException("Invalid session header.");

            var exactSlot = !hasBom && firstLf && firstBytes.Length == TitleSlotBytes;
            var (secondBytes, _, secondStart) = ReadRawLine(stream);
            if (secondBytes.Length == 0) throw new InvalidDataException("Invalid session header.");
            var secondText = Utf8NoBom.GetString(secondBytes).TrimEnd('\r', '\n');
            var second = JObject.Parse(secondText);
            if (second.GetString("type") != "session") throw new InvalidDataException("Invalid session header.");
            return (exactSlot, secondStart, second);
        }

        private static (byte[] Bytes, bool EndedWithLf, long StartOffset) ReadRawLine(Stream stream)
        {
            var start = stream.Position;
            var bytes = new List<byte>(TitleSlotBytes);
            int b;
            while ((b = stream.ReadByte()) != -1)
            {
                if (bytes.Count >= ReadBudget) throw new InvalidDataException("Session header is too large.");
                bytes.Add((byte)b);
                if (b == '\n') return (bytes.ToArray(), true, start);
            }
            return (bytes.ToArray(), false, start);
        }

        internal void Forget(string sessionId, string path)
        {
            lock (WriteGate)
            {
                ProjectData.CheckDirectPath(file); Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                ProjectData.CheckDirectPath(file + ".lock");
                using var lease = new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var rows = Read();
                foreach (var row in rows.OfType<JObject>().Where(r => (string?)r["sessionId"] == sessionId || string.Equals((string?)r["path"], path, Comparison)).ToArray()) row.Remove();
                AtomicFile.WriteAllText(file, new JObject { ["version"] = 1, ["root"] = root, ["entries"] = rows }.ToString(Formatting.None));
                lock (CacheLock) if (Cache.TryGetValue(path, out var cached)) { cacheSize -= cached.Size; Cache.Remove(path); }
            }
        }

        public JObject Preview(string id, string? currentSessionFile = null)
        {
            var path = Resolve(root, id, currentSessionFile);
            ProjectData.CheckDirectPath(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            var bytes = new byte[(int)Math.Min(length, 1024 * 1024)]; var read = 0;
            while (read < bytes.Length) { var size = stream.Read(bytes, read, bytes.Length - read); if (size == 0) break; read += size; }
            var truncated = read < length;
            var text = Encoding.UTF8.GetString(bytes, 0, read).TrimStart('﻿');
            if (truncated) { var end = text.LastIndexOf('\n'); text = end < 0 ? "" : text.Substring(0, end + 1); }
            var messages = new JArray();
            HashSet<string>? exchanges = null;
            bool Add(string role, string? value)
            {
                if (role == "user") value = PromptDisplay.UserPreview(value);
                if (string.IsNullOrEmpty(value)) return true;
                if (messages.Count >= 20) { truncated = true; return false; }
                var shown = new JObject { ["role"] = role, ["text"] = value!.Substring(0, Math.Min(2000, value.Length)) };
                if (value.Length > 2000) { shown["truncated"] = true; truncated = true; }
                messages.Add(shown);
                return true;
            }
            using var lines = new StringReader(text);
            string? line;
            while ((line = lines.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var json = new JsonTextReader(new StringReader(line)) { MaxDepth = 32, DateParseHandling = DateParseHandling.None };
                    var entry = JObject.Load(json);
                    if (json.Read()) continue;
                    if (ChatMessageBranch.AcpRecord(entry) is JObject record)
                    {
                        if (!(exchanges ??= new HashSet<string>(StringComparer.Ordinal)).Add(record.GetString("relayId")!)) continue;
                        if (!ChatMessageBranch.AcpMessages(record).All(item => Add(item.Role, item.Text))) break;
                        continue;
                    }
                    if (entry.GetString("type") != "message" || entry["message"] is not JObject message) continue;
                    var role = message.GetString("role");
                    if (role != "user" && role != "assistant") continue;
                    var content = message["content"];
                    var value = content?.Type == JTokenType.String ? (string?)content : string.Join("\n", (content as JArray ?? new JArray()).OfType<JObject>()
                        .Select(block => block.AnswerText()).Where(text => text != null));
                    if (!Add(role!, value)) break;
                }
                catch (JsonException) { } // A damaged line must not hide the readable messages around it.
            }
            return new JObject { ["id"] = id, ["messages"] = messages, ["truncated"] = truncated };
        }

        private IReadOnlyList<string> FolderFiles(string? currentSessionFile)
        {
            var newest = new List<FileInfo>();
            try
            {
                if (!string.IsNullOrEmpty(currentSessionFile) && (currentSessionFile!.Length > 4096 || currentSessionFile.Any(char.IsControl) || !Path.IsPathRooted(currentSessionFile))) return Array.Empty<string>();
                var folder = string.IsNullOrEmpty(currentSessionFile) ? Path.Combine(ProjectData.LocalFolder(root), "sessions") : Path.GetDirectoryName(Path.GetFullPath(currentSessionFile!));
                if (string.IsNullOrEmpty(folder)) return Array.Empty<string>();
                ProjectData.CheckDirectPath(folder!);
                if (!Directory.Exists(folder)) return Array.Empty<string>();
                foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if (!string.Equals(Path.GetExtension(path), ".jsonl", StringComparison.OrdinalIgnoreCase)) continue;
                        // No directory descent and no file links, including dangling ones.
                        ProjectData.CheckDirectPath(path);
                        var info = new FileInfo(path);
                        if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) continue;
                        newest.Add(info);
                    }
                    catch (Exception ex) when (IsFileFailure(ex)) { }
                }
            }
            catch (Exception ex) when (IsFileFailure(ex)) { }
            newest.Sort((a, b) => { var time = b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc); return time != 0 ? time : PathComparer.Compare(a.FullName, b.FullName); });
            return newest.Select(info => info.FullName).ToArray();
        }

        private static JObject? ReadSession(string path)
        {
            try
            {
                ProjectData.CheckDirectPath(path);
                var info = new FileInfo(path);
                var length = info.Length; var modified = info.LastWriteTimeUtc;
                lock (CacheLock)
                    if (Cache.TryGetValue(path, out var cached) && cached.Length == length && cached.Modified == modified) return cached.Metadata;
                JObject? metadata = null;
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var bytes = new byte[(int)Math.Min(length, ReadBudget)]; var read = 0;
                    while (read < bytes.Length) { var count = stream.Read(bytes, read, bytes.Length - read); if (count == 0) break; read += count; }
                    var complete = read == length;
                    var text = Encoding.UTF8.GetString(bytes, 0, read).TrimStart('﻿');
                    if (!complete) { var end = text.LastIndexOf('\n'); text = end < 0 ? "" : text.Substring(0, end + 1); }
                    metadata = ParseSession(text, complete, modified);
                }
                catch (JsonException) { }
                lock (CacheLock)
                {
                    if (Cache.TryGetValue(path, out var replaced)) { cacheSize -= replaced.Size; Cache.Remove(path); }
                    var added = new CachedSession(length, modified, metadata, path);
                    while (Cache.Count > 0 && cacheSize + added.Size > CacheBudget) { var first = Cache.First(); cacheSize -= first.Value.Size; Cache.Remove(first.Key); }
                    Cache[path] = added; cacheSize += added.Size;
                }
                return metadata;
            }
            catch (Exception ex) when (IsFileFailure(ex)) { return null; }
        }

        /// <remarks>
        /// omp 18 session files start with a fixed-width title line rewritten in place (<c>{"type":"title","v":1,"title":…}</c>),
        /// then the <c>{"type":"session",…}</c> header; renames also append <c>{"type":"title_change","title":…}</c>.
        /// </remarks>
        private static JObject? ParseSession(string text, bool complete, DateTime modified)
        {
            JObject? result = null; var count = 0; string? slotTitle = null; string? headerName = null; string? changeName = null; var titleLineSeen = false;
            HashSet<string>? exchanges = null;
            using var lines = new StringReader(text);
            string? line;
            while ((line = lines.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var json = new JsonTextReader(new StringReader(line)) { MaxDepth = 32, DateParseHandling = DateParseHandling.None };
                var entry = JObject.Load(json);
                if (json.Read()) throw new JsonReaderException("Unexpected trailing session data.");
                var type = entry.GetString("type");
                if (result == null)
                {
                    if (type == "title" && !titleLineSeen)
                    {
                        titleLineSeen = true;
                        slotTitle = entry.GetString("title");
                        continue;
                    }

                    var id = entry.GetString("id");
                    if (type != "session" || string.IsNullOrWhiteSpace(id) || id!.Length > 256 || id.Any(char.IsControl)) return null;
                    result = new JObject { ["sessionId"] = id, ["modifiedUtc"] = modified.ToString("O", CultureInfo.InvariantCulture) };
                    if (!titleLineSeen) headerName = entry.GetString("title") ?? entry.GetString("name");
                }
                else if (type == "title_change" || type == "session_info") changeName = entry.GetString(type == "title_change" ? "title" : "name") ?? changeName;
                else if (ChatMessageBranch.AcpRecord(entry) is JObject record)
                {
                    // A journal of only custom ACP records is not an empty, silently deletable session.
                    if (!(exchanges ??= new HashSet<string>(StringComparer.Ordinal)).Add(record.GetString("relayId")!)) continue;
                    foreach (var item in ChatMessageBranch.AcpMessages(record))
                    {
                        count++;
                        if (result["firstMessage"] != null || item.Role != "user") continue;
                        var title = SingleLine(PromptDisplay.UserPreview(item.Text), 120);
                        if (title.Length > 0) result["firstMessage"] = title;
                    }
                }
                else if (type == "message" && entry["message"] is JObject message)
                {
                    count++;
                    if (result["firstMessage"] == null && message.GetString("role") == "user")
                    {
                        var content = message["content"];
                        var first = content?.Type == JTokenType.String ? (string?)content : string.Join(" ", (content as JArray ?? new JArray()).OfType<JObject>()
                            .Where(block => block.GetString("type") == "text").Select(block => block.GetString("text") ?? ""));
                        var title = SingleLine(PromptDisplay.UserPreview(first), 120);
                        if (title.Length > 0) result["firstMessage"] = title;
                    }
                }
            }
            if (result == null) return null;
            if (complete) result["messageCount"] = count;
            var name = titleLineSeen
                ? (!string.IsNullOrEmpty(slotTitle)
                    ? (complete && !string.IsNullOrEmpty(changeName) && changeName!.StartsWith(slotTitle!, StringComparison.Ordinal) ? changeName : slotTitle)
                    : changeName)
                : (changeName ?? headerName);
            SetTitle(result, name);
            return result;
        }

        private static void SetTitle(JObject entry, string? name)
        {
            var clean = SingleLine(name, 120);
            if (clean.Length > 0) entry["name"] = clean; else entry.Remove("name");
            entry["title"] = clean.Length > 0 ? clean : (string?)entry["firstMessage"] ?? "";
        }

        private static string SingleLine(string? value, int limit)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var result = new StringBuilder(limit); var space = false;
            foreach (var c in value!)
            {
                if (char.IsControl(c) || char.IsWhiteSpace(c)) { space = result.Length > 0; continue; }
                if (space && result.Length < limit) result.Append(' ');
                space = false;
                if (result.Length >= limit) break;
                result.Append(c);
            }
            return result.ToString().TrimEnd();
        }

        private static bool IsFileFailure(Exception ex) => ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException || ex is System.Security.SecurityException;
        private sealed class CachedSession
        {
            public CachedSession(long length, DateTime modified, JObject? metadata, string path) { Length = length; Modified = modified; Metadata = metadata; Size = path.Length + 64 + (metadata?.ToString(Formatting.None).Length ?? 0); }
            public long Size { get; }
            public long Length { get; }
            public DateTime Modified { get; }
            public JObject? Metadata { get; }
        }

        /// <summary>
        /// The store's rows for the writers that run while an engine starts (<see cref="Remember"/>, <see cref="Relocate"/>): false when
        /// the file's content cannot be used (damaged, too large, or stamped with another folder). A file that cannot be opened still
        /// throws: it may be whole, and must not be overwritten.
        /// </summary>
        private bool TryRead(out JArray rows)
        {
            try { rows = Read(); return true; }
            catch (InvalidOperationException) { rows = new JArray(); return false; }
        }

        /// <summary>The remembered rows. Content that cannot be used is always an <see cref="InvalidOperationException"/>; the user's own actions (list, switch, delete) report it.</summary>
        private JArray Read()
        {
            ProjectData.CheckDirectPath(file);
            if (!File.Exists(file)) return new JArray();
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxStoreBytes) throw new InvalidOperationException("The session-reference store is too large.");
            using var text = new StreamReader(stream, Encoding.UTF8, true);
            using var reader = new JsonTextReader(text) { MaxDepth = 6, DateParseHandling = DateParseHandling.None };
            JObject data;
            try { data = JObject.Load(reader); }
            catch (JsonException) { throw new InvalidOperationException("Malformed session-reference store."); }
            if (!JToken.DeepEquals(data["version"], new JValue(1)) || data["root"]?.Type != JTokenType.String || !string.Equals((string?)data["root"], root, Comparison) || !(data["entries"] is JArray rows)) throw new InvalidOperationException("Malformed session-reference store.");
            foreach (var row in rows)
            {
                if (!(row is JObject) || row["path"]?.Type != JTokenType.String || row["id"]?.Type != JTokenType.String) throw new InvalidOperationException("Malformed session reference.");
                var path = (string?)row["path"]; var id = (string?)row["id"];
                if (path == null || path.Length > 4096 || path.Any(char.IsControl) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.IsPathRooted(path) || id != ContentHash.Compute(path) || !string.Equals(Path.GetExtension(path), ".jsonl", StringComparison.OrdinalIgnoreCase) || row["sessionId"]?.Type != JTokenType.String || ((string)row["sessionId"]!).Length > 256 || row["name"]?.Type != JTokenType.String || ((string)row["name"]!).Length > 160) throw new InvalidOperationException("Malformed session reference.");
            }
            return rows;
        }
    }
}
