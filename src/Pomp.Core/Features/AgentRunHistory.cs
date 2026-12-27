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
using Pomp.Json;
using Pomp.Ui;

namespace Pomp.Features
{
    /// <summary>Bounded user requests and job metrics. Automatic editor excerpts never enter this file.</summary>
    internal sealed class AgentRunHistory
    {
        /// <summary>No count limit: the history keeps its newest entries (pinned ones last to go) while the file fits one UI message.</summary>
        internal const int MaxBytes = StateBudget.Limit;
        /// <summary>Older builds wrote up to 2 MiB. A targeted clear must not trim their hidden entries to the view budget.</summary>
        private const int MaxFileBytes = 2 * 1024 * 1024;
        private static readonly object Gate = new object();
        private static readonly string ThisProcess = OwnerOfThisProcess();
        private readonly string dataDirectory;
        private readonly string workspaceRoot;
        private readonly string file;
        private readonly IPompLogger logger;
        private readonly Dictionary<string, EditorContextResult> snapshots = new Dictionary<string, EditorContextResult>();
        private readonly Dictionary<string, string?> resolvedRelayTargets = new Dictionary<string, string?>(StringComparer.Ordinal);
        public AgentRunHistory(string dataDirectory, string workspaceRoot, IPompLogger logger)
        {
            this.dataDirectory = dataDirectory;
            this.workspaceRoot = workspaceRoot;
            file = WorkspaceJsonFile.PathFor(dataDirectory, "agent-history", workspaceRoot);
            this.logger = logger;
        }
        public AgentsHistoryStatePayload View()
        {
            lock (Gate)
            {
                var state = Read(forDisplay: true);
                ResolveLegacyRelayTargets(state);
                // The envelope has a lower delivery budget than the on-disk file. Never fault chat delivery for a large history.
                while (state.Entries.Count > 0 && Encoding.UTF8.GetByteCount(PompJson.Serialize(state)) > 1800 * 1024) { var drop = state.Entries.FindLastIndex(e => !e.Pinned); state.Entries.RemoveAt(drop < 0 ? state.Entries.Count - 1 : drop); state.Truncated = true; }
                return state;
            }
        }
        /// <summary>The run targets, newest run first (repeats included); no view budget, so cheaper than <see cref="View"/>.</summary>
        public List<AgentRunTargetPayload> Targets()
        {
            lock (Gate) return Read(forDisplay: true).Entries.Select(e => e.Target).ToList();
        }
        public string Begin(string sessionId, AgentRunTargetPayload target, string text, string? promptId = null,
            IReadOnlyList<ChatAttachment>? requestFiles = null, IReadOnlyList<ChatAttachment>? attachments = null, bool readOnly = false,
            EditorContextResult? editorContext = null) =>
            Add(sessionId, target, text, promptId, requestFiles, attachments, readOnly, editorContext, completed: false);

        // Admission is the terminal event for this delivery. The child's independent work does not end a parent turn.
        internal void RecordAcceptedDirect(string sessionId, string promptId, ChatSendPayload send)
        {
            var id = send.AgentInstance!;
            Add(sessionId, new AgentRunTargetPayload { Kind = "dm", Id = id, Title = id },
                send.Text, promptId, send.RequestFiles, send.Attachments, send.ReadOnly, send.CapturedEditorContext, completed: true);
        }

        private string Add(string sessionId, AgentRunTargetPayload target, string text, string? promptId,
            IReadOnlyList<ChatAttachment>? requestFiles, IReadOnlyList<ChatAttachment>? attachments, bool readOnly, EditorContextResult? editorContext, bool completed)
        {
            lock (Gate)
            {
                var state = Read(); var id = Guid.NewGuid().ToString("N");
                var now = DateTimeOffset.UtcNow.ToString("O");
                // A rerun is a new send, not a preview. Never cut through an embedded code reference.
                state.Entries.Insert(0, new AgentRunEntryPayload
                {
                    Id = id, SessionId = Bound(sessionId, 256), PromptId = SafeId(promptId),
                    Target = new AgentRunTargetPayload { Kind = target.Kind, Id = Bound(target.Id, 128), Title = Bound(target.Title, 40) },
                    Text = text, ReadOnly = readOnly, Attachments = PromptDisplay.CopyAttachments(attachments), RequestFiles = PromptDisplay.CopyRequestFiles(requestFiles),
                    HasEditorContext = editorContext != null, CapturedEditorContext = editorContext,
                    StartedAt = now, EndedAt = completed ? now : null, Status = completed ? "completed" : "running",
                    Owner = completed ? null : ThisProcess,
                });
                Save(state); return id;
            }
        }
        public bool SetTargetSession(string id, string? targetSessionId)
        {
            var target = SafeSessionId(targetSessionId);
            if (target == null) return false;
            lock (Gate)
            {
                var state = Read(); var entry = state.Entries.FirstOrDefault(e => e.Id == id);
                if (entry == null || entry.TargetSessionId == target) return false;
                entry.TargetSessionId = target;
                Save(state);
                return true;
            }
        }
        public void End(string id, string status, string? targetSessionId = null)
        {
            lock (Gate)
            {
                var state = Read(); var entry = state.Entries.FirstOrDefault(e => e.Id == id); if (entry == null) return;
                entry.Status = status; entry.EndedAt = DateTimeOffset.UtcNow.ToString("O"); entry.Owner = null;
                if (SafeSessionId(targetSessionId) is string target) entry.TargetSessionId = target;
                Save(state);
            }
        }
        public bool Observe(string sessionId, string? runId, JObject job, bool newlyStarted)
        {
            lock (Gate)
            {
                var state = Read(); var changed = false; var id = (string?)job["id"] ?? "";
                if (id.Length == 0 || id.Length > 128 || id.Any(char.IsControl)) return false;
                var prompt = SafeId((string?)job["promptId"]);
                foreach (var entry in state.Entries.Where(e => e.SessionId == sessionId && (job["promptId"] == null || (job["promptId"]!.Type == JTokenType.Null && e.PromptId == null) || (prompt != null && e.PromptId == prompt))))
                {
                    var member = entry.Members.FirstOrDefault(m => m.JobId == id);
                    if (member == null && newlyStarted && entry.Id == runId)
                    {
                        member = new AgentRunMemberPayload { JobId = id, Agent = Bound((string?)job["agent"] ?? "", 120) }; entry.Members.Add(member); changed = true;
                    }
                    if (member == null) continue;
                    var status = Bound((string?)job["status"] ?? member.Status, 40); var p = job["progress"] as JObject;
                    if (member.Status != "running" && status == "running") status = member.Status;
                    var tools = Math.Max(member.ToolCount, Metric(p?["toolCount"], member.ToolCount)); var tokens = OptionalMetric(p?["tokens"], member.Tokens); var duration = OptionalMetric(p?["durationMs"], member.DurationMs);
                    var result = job["result"]?.Type == JTokenType.String ? Bound((string)job["result"]!, 8000) : member.Result;
                    if (member.Status == status && member.ToolCount == tools && member.Tokens == tokens && member.DurationMs == duration && member.Result == result) continue;
                    member.Status = status; member.ToolCount = tools; member.Tokens = tokens; member.DurationMs = duration; member.Result = result; changed = true;
                }
                if (changed) Save(state); return changed;
            }
        }
        /// <summary>
        /// The History view's target filter, applied identically here so "clear filtered" removes exactly the entries the view shows:
        /// the trimmed text, case-insensitively contained in the target's id or title; empty matches everything.
        /// </summary>
        internal static bool TargetMatches(string? query, AgentRunTargetPayload target)
        {
            var text = query?.Trim();
            if (string.IsNullOrEmpty(text)) return true;
            var needle = text!.ToLowerInvariant();
            return (target.Id ?? string.Empty).ToLowerInvariant().Contains(needle) || (target.Title ?? string.Empty).ToLowerInvariant().Contains(needle);
        }
        public AgentRunEntryPayload Command(AgentsHistoryCommandPayload command)
        {
            lock (Gate)
            {
                var state = Read();
                if (command.Action == "clear")
                {
                    var f = command.Filter;
                    HashSet<string>? selection = null;
                    if (command.Ids is { } ids)
                    {
                        if (ids.Count == 0 || ids.Any(id => !Guid.TryParseExact(id, "N", out _)))
                            throw new ArgumentException(PompLanguage.Pick("기록 명령 형식이 올바르지 않아요.", "The history command is invalid."));
                        selection = new HashSet<string>(ids, StringComparer.Ordinal);
                    }
                    var removed = state.Entries.RemoveAll(e =>
                        (selection == null ? !e.Pinned || f?.IncludePinned == true
                            : !e.Pinned && e.Status is ("completed" or "error" or "aborted") && selection.Contains(e.Id))
                        && (f?.Kind == null || f.Kind == e.Target.Kind) && TargetMatches(f?.Id, e.Target) && (f?.Status == null || f.Status == e.Status));
                    if (removed > 0) Save(state, preserveUnselected: selection != null);
                    return new AgentRunEntryPayload();
                }
                var entry = state.Entries.FirstOrDefault(e => e.Id == command.Id);
                if (entry == null) throw new InvalidOperationException(PompLanguage.Pick("실행 기록을 찾을 수 없어요.", "Run history entry was not found."));
                switch (command.Action)
                {
                    case "delete": state.Entries.Remove(entry); break;
                    case "pin": entry.Pinned = true; break;
                    case "unpin": entry.Pinned = false; break;
                    case "label":
                        if (command.Label != null && (command.Label.Length > 80 || command.Label.Any(char.IsControl))) throw new ArgumentException(PompLanguage.Pick("메모가 올바르지 않아요.", "The label is invalid."));
                        entry.Label = string.IsNullOrWhiteSpace(command.Label) ? null : command.Label!.Trim(); break;
                    case "rerun":
                        if (entry.HasEditorContext && entry.CapturedEditorContext == null)
                            throw new InvalidOperationException(PompLanguage.Pick("원래 편집기 문맥을 다시 선택해 주세요.", "Select the original editor context again."));
                        return entry;
                    default: throw new ArgumentException(PompLanguage.Pick("알 수 없는 실행 기록 명령이에요.", "Unknown run-history command."));
                }
                Save(state); return entry;
            }
        }
        public void RemoveSession(string sessionId)
        {
            lock (Gate)
            {
                var state = Read();
                if (state.Entries.RemoveAll(entry => entry.SessionId == sessionId) > 0) Save(state);
            }
        }
        private void Save(AgentsHistoryStatePayload state, bool preserveUnselected = false)
        {
            var encoded = PompJson.Serialize(state);
            if (preserveUnselected && Encoding.UTF8.GetByteCount(encoded) > MaxFileBytes)
                throw new InvalidDataException(PompLanguage.Pick("실행 기록이 너무 커요.", "Run history is too large."));
            while (!preserveUnselected && Encoding.UTF8.GetByteCount(encoded) > MaxBytes && state.Entries.Count > 0)
            {
                var drop = state.Entries.FindLastIndex(e => !e.Pinned); if (drop < 0) drop = state.Entries.Count - 1;
                state.Entries.RemoveAt(drop); state.Truncated = true; encoded = PompJson.Serialize(state);
            }
            ProjectData.CheckDirectPath(file); AtomicFile.WriteAllText(file, encoded);
            // Mirror only retained entries, newest first. A cold start, another session
            // or eviction must never turn this into a request about the current editor.
            snapshots.Clear();
            var remaining = MaxBytes / sizeof(char);
            foreach (var entry in state.Entries)
                if (entry.CapturedEditorContext is { } snapshot && snapshot.Text.Length <= remaining)
                {
                    snapshots.Add(entry.Id, snapshot);
                    remaining -= snapshot.Text.Length;
                }
        }
        private AgentsHistoryStatePayload Read(bool forDisplay = false)
        {
            try
            {
                ProjectData.CheckDirectPath(file);
                var raw = StoreJson.Read(file, MaxFileBytes, 12);
                if (raw == null) return new AgentsHistoryStatePayload();
                if (raw["entries"] is not JArray || raw["truncated"]?.Type is not (null or JTokenType.Boolean))
                    throw new InvalidDataException("Invalid run history.");
                foreach (var entry in raw["entries"]!.OfType<JObject>()) PromptDisplay.CheckRequestShape(entry["requestFiles"]);
                var state = PompJson.ToObject<AgentsHistoryStatePayload>(raw) ?? throw new InvalidDataException("Invalid run history.");
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var e in state.Entries)
                {
                    if (e == null || !Guid.TryParseExact(e.Id, "N", out _) || !seen.Add(e.Id) || e.Target == null || !ValidTarget(e.Target) || e.Target.Title.Length > 40 || e.SessionId.Length > 256 || (e.TargetSessionId != null && (e.TargetSessionId.Length > 256 || e.TargetSessionId.Any(char.IsControl))) || (e.PromptId != null && SafeId(e.PromptId) != e.PromptId) || e.Text.Length > PompSession.MaxPromptFrameBytes || e.Label?.Length > 80 || !DateTimeOffset.TryParse(e.StartedAt, out _) || (e.EndedAt != null && !DateTimeOffset.TryParse(e.EndedAt, out _)) || (e.Status != "running" && e.Status != "completed" && e.Status != "error" && e.Status != "aborted") || e.Members == null) throw new InvalidDataException("Invalid run entry.");
                    if (e.Attachments?.Any(a => a == null || a.Kind != null || a.Range != null || a.ProjectPath != null ||
                        string.IsNullOrWhiteSpace(a.Path) || a.Path.Length > 4096 || a.Path.Any(char.IsControl)) == true)
                        throw new InvalidDataException("Invalid run attachment.");
                    PromptDisplay.ValidateRequestFiles(e.RequestFiles, requireExisting: false);
                    if (e.HasEditorContext && !forDisplay && snapshots.TryGetValue(e.Id, out var saved)) e.CapturedEditorContext = saved;
                    foreach (var m in e.Members) if (m == null || m.JobId.Length > 128 || m.Agent.Length > 120 || m.Status.Length > 40 || m.ToolCount < 0 || m.Tokens < 0 || (m.DurationMs < 0) || m.Result?.Length > 8000) throw new InvalidDataException("Invalid run member.");
                    // Its Visual Studio is gone (a crash, or a build that did not close its entries): nothing will end this run any more.
                    if (e.Status == "running" && !OwnerRuns(e.Owner))
                    {
                        e.Status = "aborted"; e.Owner = null;
                        foreach (var m in e.Members) if (m.Status == "running") m.Status = "aborted";
                    }
                }
                return state;
            }
            catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
            {
                logger.Warn("Could not read agent run history: " + ex.Message);
                if (forDisplay) return new AgentsHistoryStatePayload();
                throw new InvalidOperationException("Could not read agent run history.", ex);
            }
        }
        private static string OwnerOfThisProcess()
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            return process.Id + ":" + (ComputerOwnerLock.StartTicks(process.Id) ?? 0);
        }
        private static bool OwnerRuns(string? owner)
        {
            if (owner == ThisProcess) return true;
            var parts = owner?.Split(':');
            return parts?.Length == 2 && int.TryParse(parts[0], out var pid) && long.TryParse(parts[1], out var start) && ComputerOwnerLock.IsLive(pid, start);
        }
        private void ResolveLegacyRelayTargets(AgentsHistoryStatePayload state)
        {
            Dictionary<string, List<AgentRunEntryPayload>>? pending = null;
            foreach (var entry in state.Entries)
            {
                if (!string.IsNullOrEmpty(entry.TargetSessionId) || string.IsNullOrEmpty(entry.SessionId)
                    || entry.PromptId == null || !entry.PromptId.StartsWith("relay-", StringComparison.Ordinal)) continue;
                var cacheKey = entry.SessionId + "\n" + entry.PromptId;
                if (resolvedRelayTargets.TryGetValue(cacheKey, out var cached))
                {
                    if (!string.IsNullOrEmpty(cached)) entry.TargetSessionId = cached;
                    continue;
                }
                pending ??= new Dictionary<string, List<AgentRunEntryPayload>>(StringComparer.Ordinal);
                if (!pending.TryGetValue(entry.SessionId, out var list))
                {
                    if (pending.Count >= 12) continue;
                    pending[entry.SessionId] = list = new List<AgentRunEntryPayload>();
                }
                list.Add(entry);
            }
            if (pending == null) return;
            var store = new RecentSessionStore(dataDirectory, workspaceRoot);
            foreach (var pair in pending)
            {
                var targets = ReadRelayResultSessions(store, pair.Key);
                foreach (var entry in pair.Value)
                {
                    var cacheKey = pair.Key + "\n" + entry.PromptId;
                    if (targets.TryGetValue(entry.PromptId!, out var targetSession))
                    {
                        entry.TargetSessionId = targetSession;
                        resolvedRelayTargets[cacheKey] = targetSession;
                    }
                    else if (entry.Status != "running")
                    {
                        resolvedRelayTargets[cacheKey] = null;
                    }
                }
            }
        }
        private Dictionary<string, string> ReadRelayResultSessions(RecentSessionStore store, string sourceSessionId)
        {
            var found = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                var path = store.FindConversationFile(sourceSessionId);
                if (string.IsNullOrEmpty(path)) return found;
                ProjectData.CheckDirectPath(path!);
                var info = new FileInfo(path!);
                if (!info.Exists || info.Length > 32 * 1024 * 1024) return found;
                using var stream = new FileStream(path!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                string? line;
                var lines = 0;
                while ((line = reader.ReadLine()) != null && lines++ < 50000)
                {
                    if (line.IndexOf("\"pomp-relay\"", StringComparison.Ordinal) < 0 || line.IndexOf("\"result\"", StringComparison.Ordinal) < 0) continue;
                    try
                    {
                        var obj = JObject.Parse(line);
                        if ((string?)obj["type"] != "custom_message" || (string?)obj["customType"] != "pomp-relay") continue;
                        if (obj["details"] is not JObject details || (string?)details["kind"] != "result") continue;
                        var relayId = SafeId((string?)details["relayId"]);
                        var targetSession = SafeSessionId((string?)details["sessionId"]);
                        if (relayId != null && targetSession != null) found[relayId] = targetSession;
                    }
                    catch (JsonException) { }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
            {
                logger.Debug("Could not resolve legacy relay target sessions for " + sourceSessionId + ": " + ex.Message);
            }
            return found;
        }
        private static bool ValidTarget(AgentRunTargetPayload target) => target.Kind == "main"
            ? target.Id == ""
            : (target.Kind == "agent" || target.Kind == "team" || target.Kind == "dm") && target.Id.Length > 0 && target.Id.Length <= 128;
        private static string? SafeId(string? value) => string.IsNullOrWhiteSpace(value) || value!.Length > 128 || value.Any(char.IsControl) ? null : value;
        private static string? SafeSessionId(string? value) => string.IsNullOrWhiteSpace(value) || value!.Length > 256 || value.Any(char.IsControl) ? null : value;
        private static string Bound(string value, int cap) => value.Length > cap ? value.Substring(0, cap) : value;
        private static long? OptionalMetric(JToken? token, long? fallback) => long.TryParse(token?.ToString(), out var value) && value >= 0 ? Math.Max(value, fallback ?? 0) : fallback;
        private static long Metric(JToken? token, long fallback) => long.TryParse(token?.ToString(), out var value) && value >= 0 ? value : fallback;
    }
}
