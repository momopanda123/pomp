using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Adapters;
using Pomp.Features;
using Pomp.Internal;

namespace Pomp.Hosting
{
    // Only these fields are checkpointed. In particular neither the display name nor the request,
    // response, diagnostics or any credential belongs in a workspace file.
    internal sealed class KnowledgeBatchJob
    {
        [JsonProperty("jobId")] public string Id = Guid.NewGuid().ToString("N");
        [JsonProperty("provider")] public string Provider = "";
        [JsonProperty("modelId")] public string ModelId = "";
        [JsonProperty("thinkingLevel", NullValueHandling = NullValueHandling.Ignore)] public string? ThinkingLevel;
        [JsonProperty("serverHash", NullValueHandling = NullValueHandling.Ignore)] public string? ServerHash;
        [JsonProperty("status")] public string Status = "running";
        // Preserve the already published part of an update through cancellation, reload and retry.
        [JsonProperty("fileSteps", DefaultValueHandling = DefaultValueHandling.Ignore)] public int FileSteps;
        [JsonProperty("targets")] public Target[] Targets = Array.Empty<Target>();

        // Only a fresh, verified library plan can grant this. Never restore it from a checkpoint.
        [JsonIgnore] internal bool ConfirmedLibrary { get; private set; }

        internal sealed class Target
        {
            [JsonProperty("id")] public string Id = "";
            [JsonProperty("scope")] public string Scope = "";
            [JsonProperty("revision")] public int Revision;
            [JsonProperty("hash")] public string Hash = "";
            [JsonProperty("outcome")] public string Outcome = "pending";
            [JsonProperty("saveHash", NullValueHandling = NullValueHandling.Ignore)] public string? SaveHash;
            [JsonIgnore] internal string? Name;
            [JsonIgnore] internal string RowHash = "";
            [JsonIgnore] internal int SourceLength;
            private string? previousUpdate;

            internal static Target Capture(KnowledgeStore.Knowledge item)
            {
                var source = item.Body;
                return new Target
                {
                    Id = item.Id, Scope = item.Scope, Revision = item.Revision, Name = item.Name, RowHash = item.RowHash,
                    previousUpdate = item.UpdatedAt, SourceLength = source.Length,
                    Hash = KnowledgeText.Hash(source), Outcome = source.Length == 0 ? "empty" : "pending"
                };
            }

            // The model can set application metadata only. Bind crash recovery to this exact
            // metadata commit and the unchanged saved material, not just a matching mode.
            internal DateTimeOffset BeginSave(string mode, string autoRetention)
            {
                var at = DateTimeOffset.UtcNow;
                if (at.ToString("O") == previousUpdate) at = at.AddTicks(1);
                SaveHash = ContentHash.Compute(at.ToString("O") + "\0" + mode + "\0" + autoRetention);
                Outcome = "saving";
                return at;
            }

            internal bool Saved(KnowledgeStore.Knowledge item) =>
                Outcome == "saving" && SaveHash != null && item.Revision == Revision + 1 &&
                SaveHash == ContentHash.Compute(item.UpdatedAt + "\0" + item.Mode + "\0" + item.AutoRetention) &&
                    KnowledgeText.Hash(item.Body) == Hash;

            // Called inside inline admission, not before a possibly long wait behind another request.
            internal void ReadForSend(KnowledgeStore store, InlineRequest request, int offset, int segmentLimit)
            {
                KnowledgeStore.Knowledge item;
                try { item = store.Get(Id, Revision, RowHash); }
                catch (InvalidOperationException) { throw new KnowledgeBatchInputException("changed"); }
                if (item.Scope != Scope || item.Name != Name)
                    throw new KnowledgeBatchInputException("changed");
                var source = item.Body;
                if (source.Length != SourceLength || KnowledgeText.Hash(source) != Hash) throw new KnowledgeBatchInputException("changed");
                if (source.Length == 0) throw new KnowledgeBatchInputException("empty");
                var end = SegmentEnd(source, offset, segmentLimit);
                var meta = new JObject { ["scope"] = item.Scope, ["currentMode"] = item.Mode };
                if (offset != 0 || end != source.Length)
                {
                    meta["offset"] = offset;
                    meta["sourceLength"] = source.Length;
                }
                request.Prefix = meta.ToString(Formatting.None);
                request.Selection = source.Substring(offset, end - offset);
                request.Instruction = item.Name;
                request.Language = "Markdown";
            }

            // Prefer a piece/paragraph boundary, then a line break. Keep the separators in the
            // selection: concatenating the requests must recover the exact source, even for code.
            private static int SegmentEnd(string source, int offset, int limit)
            {
                if (source.Length - offset <= limit) return source.Length;
                var end = offset + limit;
                if (char.IsHighSurrogate(source[end - 1])) end--;
                var line = -1;
                for (var i = end - 1; i >= offset + limit / 2; i--)
                {
                    if (source[i] != '\n') continue;
                    if (source[i - 1] == '\n') return i + 1;
                    if (line < 0) line = i + 1;
                }
                return line < 0 ? end : line;
            }
        }

        // Hash the whole eligible list, including rows omitted by the UI byte budget. Length-prefixed
        // fields keep names and multi-line sources unambiguous without building a second copy of the library.
        internal static string PlanId(string root, IReadOnlyList<KnowledgeStore.Knowledge> items)
        {
            using var sha = SHA256.Create();
            using (var writer = new BinaryWriter(new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write), Encoding.UTF8))
            {
                writer.Write(KnowledgeStorageLayout.FolderName);
                writer.Write(root);
                foreach (var item in items)
                {
                    if (item.IsCandidate) continue;
                    writer.Write(item.Scope);
                    writer.Write(item.Id);
                    writer.Write(item.Revision);
                    writer.Write(item.Name);
                    writer.Write(item.RowHash);
                    writer.Write(item.Body);
                }
            }
            return BitConverter.ToString(sha.Hash!).Replace("-", "").ToLowerInvariant();
        }

        internal static KnowledgeBatchJob ForLibrary(string root, string? planId, KnowledgeStore store, string provider, string modelId, string? serverHash, string? thinkingLevel = null)
        {
            var items = store.List();
            if (string.IsNullOrEmpty(planId) || PlanId(root, items) != planId)
                throw new InvalidOperationException(PompLanguage.Pick("업데이트할 지식이 바뀌었어요. 다시 확인해 주세요.", "Knowledge changed. Confirm the update again."));
            var job = Create(provider, modelId, items, serverHash, thinkingLevel);
            job.ConfirmedLibrary = true;
            return job;
        }

        internal static KnowledgeBatchJob Create(string provider, string modelId, IReadOnlyList<KnowledgeStore.Knowledge> items, string? serverHash = null, string? thinkingLevel = null)
        {
            var targets = items.Where(k => !k.IsCandidate).Select(Target.Capture).ToArray();
            if (targets.Length == 0) throw new InvalidOperationException(PompLanguage.Pick("업데이트할 지식이 없어요.", "There is no knowledge to update."));
            return new KnowledgeBatchJob { Provider = provider, ModelId = modelId, ThinkingLevel = thinkingLevel, ServerHash = serverHash, Targets = targets };
        }

        internal static void RequireServer(ProviderCredentialStore credentials, string provider, string? expected)
        {
            if (credentials.KnowledgeServerHash(provider) != expected)
                throw new InvalidOperationException(PompLanguage.Pick("모델 서버가 바뀌었어요. 서버를 확인하고 다시 업데이트해 주세요.",
                    "The model server changed. Review it and start a new update."));
        }

        internal void Retry(KnowledgeStore store)
        {
            if (!Targets.Any(t => t.Outcome is "pending" or "failed" or "changed" or "saving" or "large")) throw KnowledgeBatchJournal.Stale();
            var current = store.List().ToDictionary(item => item.Id, StringComparer.Ordinal);
            for (var i = 0; i < Targets.Length; i++)
            {
                var target = Targets[i];
                if (target.Outcome is "done" or "empty") continue;
                if (!current.TryGetValue(target.Id, out var item) || item.Scope != target.Scope || item.IsCandidate)
                {
                    target.Outcome = "changed";
                    continue;
                }
                // A crash between ApplyFormat and its checkpoint must not send an already saved result again.
                if (target.Saved(item))
                {
                    target.Outcome = "done";
                    continue;
                }
                // Only an explicit retry can authorize a new revision, never another scope or another ID.
                Targets[i] = Target.Capture(item);
            }
            Status = "running";
        }

        internal JObject View(string? current = null, string? error = null)
        {
            int completed = 0, failed = 0, empty = 0, large = 0, changed = 0;
            foreach (var item in Targets)
                switch (item.Outcome)
                {
                    case "done": completed++; break;
                    case "empty": empty++; break;
                    case "large": large++; break;
                    case "changed": changed++; break;
                    case "failed": failed++; break;
                }
            var state = new JObject
            {
                ["jobId"] = Id, ["provider"] = Provider, ["modelId"] = ModelId, ["status"] = Status,
                ["total"] = Targets.Length, ["completed"] = completed, ["failed"] = failed + changed + large, ["skipped"] = empty
            };
            if (FileSteps != 0) state["fileSteps"] = FileSteps;
            if (!string.IsNullOrEmpty(ThinkingLevel)) state["thinkingLevel"] = ThinkingLevel;
            if (large != 0) state["large"] = large;
            if (current != null) state["current"] = current;
            var reasons = new List<string>();
            if (error != null) reasons.Add(error);
            else if (Status == "paused") reasons.Add(PompLanguage.Pick("모델 연결과 계정을 확인한 뒤 다시 시도해 주세요.", "Check the model connection and account, then retry."));
            if (changed != 0) reasons.Add(PompLanguage.Pick($"지식 변경 {changed}개", $"Knowledge changed: {changed}"));
            if (failed != 0) reasons.Add(PompLanguage.Pick($"잘못된 응답 {failed}개", $"Invalid response: {failed}"));
            if (large != 0) reasons.Add(PompLanguage.Pick($"입력 한도 초과 {large}개", $"Input too large: {large}"));
            if (empty != 0 && reasons.Count > 0) reasons.Add(PompLanguage.Pick($"저장한 자료 없음 {empty}개", $"No saved sources: {empty}"));
            if (reasons.Count != 0) state["error"] = string.Join(" · ", reasons);
            return state;
        }
    }

    internal sealed class KnowledgeBatchInputException : InvalidOperationException
    {
        internal KnowledgeBatchInputException(string outcome) { Outcome = outcome; }
        internal string Outcome { get; }
    }

    // A repository can supply arbitrary files under .pomp/local. Protect the digest with current-user
    // DPAPI and bind it to the exact workspace, user store and schema before accepting even a retry.
    internal sealed class KnowledgeBatchJournal
    {
        internal const string FileName = "knowledge-summary.json";
        private const int MaxBytes = KnowledgeStore.MaxBytes * 4;
        internal readonly string Root;
        private readonly string file;
        private readonly string purpose;

        internal KnowledgeBatchJournal(string root, string? home)
        {
            Root = Path.GetFullPath(root).TrimEnd('\\', '/');
            file = Path.Combine(ProjectData.LocalFolder(root), FileName);
            purpose = "POMP knowledge summary\n" + KnowledgeStorageLayout.FolderName + "\n" + Root.ToUpperInvariant() + "\n" + ToolResourceFiles.Home(home).ToUpperInvariant();
        }

        internal Mutex Claim()
        {
            // Only the object's lifetime is used: no thread-affine ownership across awaits and no
            // file locks while the model runs. Process termination releases the last handle.
            var handle = new Mutex(false, @"Local\Pomp.KnowledgeSummary." + KnowledgeText.Hash(Root.ToUpperInvariant()), out var created);
            if (created) return handle;
            handle.Dispose();
            throw Busy();
        }

        internal static InvalidOperationException Busy() => new InvalidOperationException(PompLanguage.Pick("이미 지식을 업데이트하고 있어요.", "A knowledge update is already running."));
        internal static InvalidOperationException Stale() => new InvalidOperationException(PompLanguage.Pick("이 업데이트를 다시 시작할 수 없어요.", "This update cannot be resumed."));

        internal KnowledgeBatchJob? Read()
        {
            try
            {
                ProjectData.CheckDirectPath(file);
                if (!File.Exists(file)) return null;
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (stream.Length > MaxBytes) return null;
                using var text = new StreamReader(stream, Encoding.UTF8);
                using var reader = new JsonTextReader(text) { MaxDepth = 1, DateParseHandling = DateParseHandling.None };
                if (!reader.Read() || reader.TokenType != JsonToken.StartArray || !reader.Read() ||
                    reader.Value is not string proof || proof.Length is 0 or > 4096 ||
                    !reader.Read() || reader.Value is not string body || !reader.Read() ||
                    reader.TokenType != JsonToken.EndArray || reader.Read()) return null;
                using var sha = SHA256.Create();
                var digest = Dpapi.Transform(Convert.FromBase64String(proof), true, purpose);
                if (!digest.SequenceEqual(sha.ComputeHash(Encoding.UTF8.GetBytes(body)))) return null;
                var job = JsonConvert.DeserializeObject<KnowledgeBatchJob>(body);
                if (job?.Status == "running") job.Status = "paused";
                return job;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException or JsonException)
            {
                // A broken, copied or unauthenticated checkpoint confers no authority to send anything.
                return null;
            }
        }

        internal KnowledgeBatchJob Resume(string jobId, KnowledgeStore store)
        {
            var job = Read();
            if (job == null || job.Id != jobId) throw Stale();
            job.Retry(store);
            return job;
        }

        internal void Save(KnowledgeBatchJob job) => Write(job, () =>
        {
            if (File.Exists(file) && Read() == null) throw Stale();
        });

        internal void SaveInitial(KnowledgeBatchJob job)
        {
            if (job.ConfirmedLibrary) WriteConfirmed(job, null, out _);
            else Save(job);
        }

        // A new confirmation authorizes its own targets, never a prior job. A checkpoint
        // from another storage layout or Windows account is opaque: preserve it, don't resume it.
        private byte[] WriteConfirmed(KnowledgeBatchJob job, Action? check, out byte[]? previous)
        {
            ProjectData.CheckDirectPath(file);
            previous = File.Exists(file) ? ToolResourceFiles.Read(file, MaxBytes) : null;
            var expected = previous == null ? null : ToolResourceFiles.Hash(previous);
            string? backup = null;
            if (previous != null && Read() == null)
            {
                backup = Path.Combine(ProjectData.LocalFolder(Root), "knowledge-backups", expected + ".bak");
                if (!File.Exists(backup)) ToolResourceFiles.WriteNew(backup, previous);
            }
            return Write(job, () =>
            {
                check?.Invoke();
                if (backup != null && ToolResourceFiles.HashFile(backup, MaxBytes) != expected)
                    throw new InvalidOperationException(PompLanguage.Pick("이전 업데이트 기록을 백업할 수 없어요.", "Could not back up the previous update record."));
                if (expected == null ? File.Exists(file) : !File.Exists(file) || ToolResourceFiles.HashFile(file, MaxBytes) != expected)
                    throw new InvalidOperationException(PompLanguage.Pick("업데이트 기록이 바뀌었어요. 다시 확인해 주세요.", "The update record changed. Review the update again."));
            });
        }

        // Called under Claim(). Keep the previous envelope byte-for-byte until the first
        // publication. Never undo another writer's checkpoint or a user's edit.
        internal Action PauseForPublication(KnowledgeBatchJob job, Action? check = null)
        {
            job.Status = "paused";
            var written = WriteConfirmed(job, check, out var previous);
            return () =>
            {
                var hash = ToolResourceFiles.Hash(written);
                ProjectData.CheckDirectPath(file);
                if (previous == null) ToolResourceFiles.DeleteIfHash(file, hash, Stale().Message);
                else AtomicFile.WriteAllBytes(file, previous, () =>
                {
                    if (ToolResourceFiles.HashFile(file, MaxBytes) != hash) throw Stale();
                });
            };
        }

        private byte[] Write(KnowledgeBatchJob job, Action beforeReplace)
        {
            ProjectData.CheckDirectPath(file);
            ProjectData.Prepare(Root);
            var json = JsonConvert.SerializeObject(job);
            using var sha = SHA256.Create();
            var signature = Dpapi.Transform(sha.ComputeHash(Encoding.UTF8.GetBytes(json)), false, purpose);
            var body = JsonConvert.SerializeObject(new[] { Convert.ToBase64String(signature), json });
            if (Encoding.UTF8.GetByteCount(body) > MaxBytes) throw new InvalidDataException();
            ProjectData.CheckDirectPath(file);
            var bytes = Encoding.UTF8.GetBytes(body);
            AtomicFile.WriteAllBytes(file, bytes, () =>
            {
                ProjectData.CheckDirectPath(file);
                beforeReplace();
            });
            return bytes;
        }
    }
}
