using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;
using Pomp.Internal;
using Slot = Pomp.Features.KnowledgeStorageLayout.Slot;

namespace Pomp.Features
{
    /// <summary>
    /// The knowledge a workspace can use, from two Markdown folders listed as one: <c>project</c> knowledge in the workspace's
    /// <c>.pomp/knowledge/*.md</c> (committed, so the project's people share it) and <c>user</c> knowledge in the user's own
    /// <c>~/.pomp/knowledge/*.md</c> (this PC, every project). Each file has one Markdown body. Code links and unapproved
    /// suggestions are metadata, never a second source of saved text. An unreadable scope is unavailable, not empty.
    /// </summary>
    internal sealed partial class KnowledgeStore
    {
        internal const int MaxBytes = 4 * 1024 * 1024;
        internal const int MaxNameChars = 40;
        internal const int MaxSelectionChars = 8000;
        internal const string ModePinned = "pinned";
        internal const string ModeAuto = "auto";
        internal const string ModeManual = "manual";
        internal const string AutoRetentionSession = "session";
        internal const string AutoRetentionTurn = "turn";

        /// <summary>Distinct hues a new knowledge takes in turn (a color default, not a tag).</summary>
        internal static readonly string[] ColorRotation = new[] { "#E5484D", "#F76B15", "#FFB224", "#46A758", "#12A594", "#0090FF", "#8E4EC6", "#D6409F" };

        /// <summary>The first rotation color none of <paramref name="used"/> has (case-insensitive); the first one when all are taken.</summary>
        internal static string DefaultColor(IEnumerable<string> used)
        {
            var taken = new HashSet<string>(used.Select(color => (color ?? "").ToUpperInvariant()), StringComparer.Ordinal);
            return ColorRotation.FirstOrDefault(color => !taken.Contains(color)) ?? ColorRotation[0];
        }

        internal static readonly Regex TeamNameRegex = new Regex(@"\A[a-z0-9-]{2,40}\z", RegexOptions.CultureInvariant);
        private static readonly Regex IdRegex = new Regex(@"\A[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
        private static readonly Regex ColorRegex = new Regex(@"\A#[0-9A-Fa-f]{6}\z", RegexOptions.CultureInvariant);
        private static readonly Regex HashRegex = new Regex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
        private static readonly HashSet<string> RowFields = new HashSet<string>(StringComparer.Ordinal) { "id", "name", "color", "scope", "mode", "autoRetention", "body", "anchors", "proposals", "roles", "teams", "createdAt", "updatedAt", "revision" };

        internal static readonly WorkspaceJsonFile.Shape Shape = new WorkspaceJsonFile.Shape
        {
            Folder = "knowledge-project", Rows = "knowledge", MaxBytes = MaxBytes, MaxRows = int.MaxValue, Shared = true,
            Fields = RowFields, CheckRow = row => CheckCurrent(row, "project"),
            Busy = ("다른 창에서 지식 저장소를 쓰고 있어요.", "The knowledge store is busy in another window."),
            Full = ("지식 저장소가 가득 찼어요.", "The knowledge store is full."),
            Unreadable = ("지식 저장소 파일을 읽지 못했어요: ", "The knowledge store could not be read: "),
        };

        internal static readonly WorkspaceJsonFile.Shape UserShape = new WorkspaceJsonFile.Shape
        {
            Folder = "knowledge-user", Rows = "knowledge", MaxBytes = MaxBytes, MaxRows = int.MaxValue,
            Fields = RowFields, CheckRow = row => CheckCurrent(row, "user"),
            Busy = ("다른 창에서 PC 전체 지식을 쓰고 있어요.", "This PC's knowledge is busy in another window."),
            Full = ("PC 전체 지식 저장소가 가득 찼어요.", "This PC's knowledge store is full."),
            Unreadable = ($"전역 지식 폴더(~/.pomp/{KnowledgeStorageLayout.FolderName})를 읽지 못했어요: ", $"Global knowledge folder (~/.pomp/{KnowledgeStorageLayout.FolderName}) could not be read: "),
        };

        private readonly Slot store;
        private readonly Slot user;
        private readonly JObject? expectedRow;
        private readonly string? writeScope;

        internal KnowledgeStore(string dataDirectory, string workspaceRoot, string? userHome)
        {
            store = KnowledgeStorageLayout.Project(dataDirectory, workspaceRoot);
            user = KnowledgeStorageLayout.User(userHome);
            CheckSeparate(store.Directory!, user.Directory!);
        }

        private KnowledgeStore(Slot project, Slot user, string scope, JObject? expected)
        {
            store = project;
            this.user = user;
            writeScope = scope;
            expectedRow = expected;
        }

        /// <summary>
        /// Read-only preparation: never initialize directories, import a legacy file, or fetch a list for the model.
        /// An existing write is bound to this exact row (including scope), checked again under both directory leases.
        /// </summary>
        internal static KnowledgeStore OpenForAgent(string dataDirectory, string root, string? home, string tag,
            string? id, int revision, string? createScope, out Knowledge? target)
        {
            var project = KnowledgeStorageLayout.Project(dataDirectory, root);
            var mine = KnowledgeStorageLayout.User(home);
            CheckSeparate(project.Directory!, mine.Directory!);
            var pSnap = ReadCurrent(project) ?? throw Unavailable();
            var uSnap = ReadCurrent(mine) ?? throw Unavailable();
            var rows = Rows(pSnap.Rows, uSnap.Rows, rejectConflicts: true);
            target = null;
            if (createScope != null)
            {
                CheckScope(createScope);
                (createScope == "project" ? project : mine).RequireReady();
                return new KnowledgeStore(project, mine, createScope, null);
            }

            var matches = rows.Where(r => string.Equals((string?)r["name"], tag, StringComparison.OrdinalIgnoreCase));
            if (id != null) matches = matches.Where(r => (string?)r["id"] == id && (int)r["revision"]! == revision);
            var row = matches.SingleOrDefault() ?? throw new InvalidOperationException("The named knowledge is missing or changed.");
            var rowId = (string)row["id"]!;
            var snapshot = pSnap.FilesById.ContainsKey(rowId) ? pSnap : uSnap;
            row.Remove(); // Retain only the requested row across approval, not the store.
            target = ToKnowledge(row, snapshot.FilesById[rowId], snapshot.HashesById[rowId]);
            return new KnowledgeStore(project, mine, target.Scope, row);
        }

        internal static void CheckSeparate(KnowledgeDirectory project, KnowledgeDirectory mine)
        {
            if (string.Equals(project.DirectoryPath, mine.DirectoryPath, Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidOperationException("The project and user knowledge paths overlap.");
        }

        internal static string DuplicateIdProblem => PompLanguage.Pick(
            $"프로젝트와 전역 지식에 같은 ID가 있어요. 두 {KnowledgeStorageLayout.FolderName} 폴더의 중복 ID를 해결해 주세요.",
            $"Project and global knowledge share an ID. Resolve the duplicate in the two {KnowledgeStorageLayout.FolderName} folders.");

        private static InvalidOperationException Unavailable() => new InvalidOperationException(PompLanguage.Pick(
            $"사용할 수 없는 지식 파일(.pomp/{KnowledgeStorageLayout.FolderName})을 확인하거나 복구해 주세요.",
            $"Check or restore the unavailable knowledge folder (.pomp/{KnowledgeStorageLayout.FolderName})."));

        // Null means unavailable, never a writable empty scope. Inspect reports the problem; ordinary reads
        // need neither the legacy body nor the details of a parser error to use the other scope.
        private static KnowledgeDirectory.Snapshot? ReadCurrent(Slot slot)
        {
            try
            {
                if (KnowledgeMigrationService.HasPendingSource(slot)) return null;
                return slot.Directory!.Read();
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { return null; }
        }

        // Each directory is already validated for scope and unique IDs. A move interrupted between writes, or
        // a Git checkout, may put an ID in both scopes. Neither copy is safe to inject, authorize or rewrite.
        private static IEnumerable<JObject> Rows(JArray? project, JArray? mine, bool rejectConflicts = false)
        {
            if (project == null || project.Count == 0) return mine?.OfType<JObject>() ?? Enumerable.Empty<JObject>();
            if (mine == null || mine.Count == 0) return project.OfType<JObject>();
            var rows = project.Concat(mine).OfType<JObject>();
            var conflicts = new HashSet<string>(project.Select(row => (string)row["id"]!), StringComparer.Ordinal);
            conflicts.IntersectWith(mine.Select(row => (string)row["id"]!));
            if (conflicts.Count == 0) return rows;
            if (rejectConflicts) throw new InvalidOperationException(DuplicateIdProblem);
            return rows.Where(row => !conflicts.Contains((string)row["id"]!));
        }

        private T MutateTarget<T>(string id, int revision, string? expectedHash, Func<JArray, JObject, T> change) =>
            MutateAll((rows, hash) =>
            {
                var row = Find(rows, id, revision);
                if (expectedHash != null && hash(row) != expectedHash) throw Changed();
                return change(rows, row);
            });

        private T MutateAll<T>(Func<JArray, T> change, bool requireBoth = false) =>
            MutateAll((rows, _) => change(rows), requireBoth);

        /// <summary>Recheck both scopes under both leases. Stage only against the exact snapshots that authorized the edit.</summary>
        private T MutateAll<T>(Func<JArray, Func<JObject, string>, T> change, bool requireBoth = false, Action<string>? onCreated = null) => store.Directory!.MutateWith(user.Directory!, () =>
        {
            var project = ReadCurrent(store);
            var mine = ReadCurrent(user);
            if ((requireBoth || writeScope != null) && (project == null || mine == null)) throw Unavailable();
            var merged = new JArray(Rows(project?.Rows, mine?.Rows, rejectConflicts: true));
            string Hash(JObject row)
            {
                var snapshot = (string)row["scope"]! == "project" ? project! : mine!;
                return RowHash(row, snapshot.HashesById[(string)row["id"]!]);
            }
            if (expectedRow != null)
            {
                var current = Find(merged, (string)expectedRow["id"]!, (int)expectedRow["revision"]!);
                if (!JToken.DeepEquals(current, expectedRow))
                    throw new InvalidOperationException("The knowledge changed after preparation.");
            }
            var result = change(merged, Hash);
            JArray? Replacement(string scope, JArray? previous)
            {
                var next = merged.Where(r => (string?)r["scope"] == scope);
                if (previous == null)
                {
                    if (next.Any()) throw Unavailable(); // Create or move into an unreadable scope.
                    return null;
                }
                if (previous.SequenceEqual(next, JToken.EqualityComparer)) return null;
                if (writeScope != null && scope != writeScope) throw new InvalidOperationException("The knowledge changed scope.");
                return new JArray(next);
            }

            var nextProject = Replacement("project", project?.Rows);
            var nextMine = Replacement("user", mine?.Rows);
            // Publish the destination first. With both sides changed, only a move into user grows that directory.
            return (result, project, nextProject, mine, nextMine, nextProject != null && nextMine != null && nextMine.Count > mine!.Rows.Count);
        }, onCreated);

        internal sealed class Knowledge
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "";
            public string Color { get; set; } = "";
            public string Scope { get; set; } = "project";
            public string File { get; set; } = "";
            internal string RowHash { get; set; } = "";
            public string Body { get; set; } = "";
            internal IReadOnlyList<Anchor> Anchors { get; set; } = Array.Empty<Anchor>();
            internal IReadOnlyList<Proposal> Proposals { get; set; } = Array.Empty<Proposal>();
            internal bool IsCandidate => Body.Length == 0 && Proposals.Count != 0;
            public List<string> Roles { get; set; } = new List<string>();
            public List<string> Teams { get; set; } = new List<string>();
            public string CreatedAt { get; set; } = "";
            public string UpdatedAt { get; set; } = "";
            public int Revision { get; set; } = 1;
            /// <summary>How this knowledge enters a conversation: <c>pinned</c>, <c>auto</c>, or <c>manual</c>.</summary>
            public string Mode { get; set; } = ModeAuto;
            /// <summary>When <see cref="Mode"/> is <c>auto</c>, whether auto-selection stays for the conversation (<c>session</c>) or applies per turn (<c>turn</c>).</summary>
            public string AutoRetention { get; set; } = AutoRetentionSession;
            /// <summary>True when <see cref="Mode"/> is <c>pinned</c> (used in every conversation, agent and team without being selected).</summary>
            public bool Default => Mode == ModePinned;
        }

        internal sealed record Proposal(string Id, string Text, Anchor? Anchor);
        internal sealed record Anchor(string Id, string Path, int StartLine, int EndLine, string Text, int Offset)
        {
            internal string Hash => KnowledgeText.Hash(Text);
        }

        internal sealed class AnchorInput
        {
            public string Path { get; set; } = "";
            public int StartLine { get; set; }
            public int EndLine { get; set; }
        }

        internal sealed class ProposeOutcome
        {
            public string KnowledgeId { get; set; } = "";
            public bool NewKnowledge { get; set; }
            public bool AlreadySaved { get; set; }
        }

        /// <summary>Unambiguous current knowledge from each readable scope, newest first.</summary>
        internal IReadOnlyList<Knowledge> List() => List(out _);

        internal IReadOnlyList<Knowledge> List(out bool unavailable)
        {
            var project = ReadCurrent(store);
            var mine = ReadCurrent(user);
            unavailable = project == null || mine == null;
            return List(project, mine);
        }

        internal static IReadOnlyList<Knowledge> List(KnowledgeDirectory.Snapshot? project, KnowledgeDirectory.Snapshot? mine)
        {
            return Rows(project?.Rows, mine?.Rows)
                .OrderByDescending(row => (string)row["createdAt"]!, StringComparer.Ordinal)
                .Select(row =>
                {
                    var snapshot = (string)row["scope"]! == "project" ? project! : mine!;
                    var id = (string)row["id"]!;
                    return ToKnowledge(row, snapshot.FilesById[id], snapshot.HashesById[id]);
                }).ToList();
        }

        internal static IReadOnlyList<Knowledge> List(JArray? project, JArray? mine) =>
            Rows(project, mine).OrderByDescending(row => (string)row["createdAt"]!, StringComparer.Ordinal).Select(row => ToKnowledge(row)).ToList();

        /// <summary>The knowledge, or an error when the id is unknown or the revision is stale.</summary>
        internal Knowledge Get(string id, int revision, string? expectedHash = null)
        {
            var project = ReadCurrent(store);
            var mine = ReadCurrent(user);
            var row = Rows(project?.Rows, mine?.Rows).FirstOrDefault(r => (string?)r["id"] == id);
            if (row == null || (int)row["revision"]! != revision) throw Changed();
            var snapshot = (string)row["scope"]! == "project" ? project! : mine!;
            var knowledge = ToKnowledge(row, snapshot.FilesById[id], snapshot.HashesById[id]);
            if (expectedHash != null && knowledge.RowHash != expectedHash) throw Changed();
            return knowledge;
        }

        /// <summary>The Markdown file on disk for the named knowledge id, or an error if missing or ambiguous.</summary>
        internal string FileOf(string id, string? expectedScope = null)
        {
            if (string.IsNullOrEmpty(id) || !IdRegex.IsMatch(id))
                throw new InvalidOperationException(PompLanguage.Pick("지식이 바뀌었거나 지워졌어요.", "The knowledge changed or was deleted."));
            var project = ReadCurrent(store);
            var mine = ReadCurrent(user);
            var row = Rows(project?.Rows, mine?.Rows).FirstOrDefault(r => (string?)r["id"] == id);
            if (row == null || (expectedScope != null && (string?)row["scope"] != expectedScope)) throw Changed();
            var file = project != null && project.FilesById.TryGetValue(id, out var pf) ? pf
                : mine != null && mine.FilesById.TryGetValue(id, out var uf) ? uf : null;
            if (string.IsNullOrEmpty(file))
                throw new FileNotFoundException(PompLanguage.Pick("지식 파일이 더 이상 없어요.", "The knowledge file no longer exists."));
            return file!;
        }

        /// <summary>Sets how this knowledge enters conversations (<c>pinned</c>, <c>auto</c>, or <c>manual</c>).</summary>
        internal void SetMode(string id, int revision, string mode, string? expectedHash = null)
        {
            mode = CheckMode(mode);
            MutateTarget(id, revision, expectedHash, (_, row) =>
            {
                if ((string?)row["mode"] == mode) return id;
                row["mode"] = mode;
                Touch(row);
                return id;
            });
        }

        /// <summary>Makes the knowledge a default (pinned in every conversation's basket until unticked there) or manual.</summary>
        internal void SetDefault(string id, int revision, bool on, string? expectedHash = null) =>
            SetMode(id, revision, on ? ModePinned : ModeManual, expectedHash);

        internal static string CheckMode(string mode)
        {
            if (mode is not (ModePinned or ModeAuto or ModeManual))
                throw new ArgumentException(PompLanguage.Pick("적용 방식이 올바르지 않아요.", "The knowledge apply mode is invalid."));
            return mode;
        }

        internal static string CheckAutoRetention(string retention)
        {
            if (retention is not (AutoRetentionSession or AutoRetentionTurn))
                throw new ArgumentException(PompLanguage.Pick("자동 유지 방식이 올바르지 않아요.", "The auto retention setting is invalid."));
            return retention;
        }

        private static void WriteAutoRetention(JObject row, string retention)
        {
            if (retention == AutoRetentionTurn) row["autoRetention"] = AutoRetentionTurn; else row.Remove("autoRetention");
        }

        private static void CheckScope(string scope)
        {
            if (scope != "project" && scope != "user") throw new ArgumentException(PompLanguage.Pick("범위가 올바르지 않아요.", "The scope is invalid."));
        }

        /// <summary>Every role's knowledge, newest first, at most <paramref name="maxNotes"/> and <paramref name="maxChars"/> of title and body each.</summary>
        internal static IReadOnlyDictionary<string, List<(string Title, string Body)>> RoleKnowledge(IReadOnlyList<Knowledge> listed, int maxNotes, int maxChars)
        {
            var result = new SortedDictionary<string, List<(string Title, string Body)>>(StringComparer.Ordinal);
            var used = new Dictionary<string, int>(StringComparer.Ordinal);
            var full = new HashSet<string>(StringComparer.Ordinal);
            foreach (var knowledge in listed)
            {
                if (knowledge.Roles.Count == 0) continue;
                var body = knowledge.Body;
                if (body.Length == 0) continue;
                foreach (var role in knowledge.Roles)
                {
                    if (full.Contains(role)) continue;
                    used.TryGetValue(role, out var chars);
                    chars += knowledge.Name.Length + body.Length;
                    if (chars > maxChars) { full.Add(role); continue; }
                    if (!result.TryGetValue(role, out var notes)) result[role] = notes = new List<(string Title, string Body)>();
                    notes.Add((knowledge.Name, body));
                    used[role] = chars;
                    if (notes.Count >= maxNotes) full.Add(role);
                }
            }

            return result;
        }

        /// <summary>Saved content for one team, newest first, within <paramref name="maxChars"/> of title and body.</summary>
        internal IReadOnlyList<(string Title, string Body)> TeamKnowledgeItems(string team, int maxNotes, int maxChars)
        {
            var result = new List<(string Title, string Body)>();
            var used = 0;
            foreach (var knowledge in List().Where(k => k.Teams.Contains(team)))
            {
                var body = knowledge.Body;
                if (body.Length == 0) continue;
                used += knowledge.Name.Length + body.Length;
                if (used > maxChars || result.Count >= maxNotes) break;
                result.Add((knowledge.Name, body));
            }

            return result;
        }

        /// <summary>The nonempty prefix that fits in one knowledge block, in delivery order.</summary>
        internal static IReadOnlyList<(string Title, string Body)> BoundedItems(IEnumerable<Knowledge> ordered, int maxItems, int maxChars)
        {
            var result = new List<(string Title, string Body)>();
            var used = 0;
            foreach (var knowledge in ordered)
            {
                var body = knowledge.Body;
                if (body.Length == 0) continue;
                used += knowledge.Name.Length + body.Length;
                if (used > maxChars) break;
                result.Add((knowledge.Name, body));
                if (result.Count >= maxItems) break;
            }

            return result;
        }

        /// <summary>Creates the knowledge (a null color takes the next rotation color); a duplicate name is an error.</summary>
        internal string Create(string name, string? color, string scope, string? body, AnchorInput? anchor = null, string? mode = null, string? autoRetention = null, Action<string>? onCreated = null)
        {
            name = CheckName(name);
            color = color == null ? null : CheckColor(color);
            CheckScope(scope);
            var resolvedMode = mode == null ? ModeAuto : CheckMode(mode);
            var resolvedRetention = autoRetention == null ? AutoRetentionSession : CheckAutoRetention(autoRetention);
            return MutateAll((rows, _) =>
            {
                if (rows.OfType<JObject>().Any(r => string.Equals((string?)r["name"], name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException(PompLanguage.Pick("같은 이름의 지식이 있어요.", "A knowledge with this name already exists."));
                var now = DateTimeOffset.UtcNow.ToString("O");
                var id = Guid.NewGuid().ToString("N");
                var row = new JObject
                {
                    ["id"] = id, ["name"] = name, ["color"] = color ?? DefaultColor(rows.OfType<JObject>().Select(r => (string?)r["color"] ?? "")),
                    ["scope"] = scope, ["body"] = "", ["anchors"] = new JArray(), ["proposals"] = new JArray(),
                    ["roles"] = new JArray(), ["teams"] = new JArray(),
                    ["createdAt"] = now, ["updatedAt"] = now, ["revision"] = 1,
                };
                row["mode"] = resolvedMode;
                WriteAutoRetention(row, resolvedRetention);
                if (anchor != null) AppendText(row, body ?? "", anchor);
                else row["body"] = DocumentText(body ?? "");
                rows.Insert(0, row);
                return id;
            }, onCreated: onCreated);
        }

        internal void Update(string id, int revision, string name, string color, string scope, string? mode = null,
            string? autoRetention = null, string? expectedHash = null, string? body = null)
        {
            name = CheckName(name);
            color = CheckColor(color);
            CheckScope(scope);
            if (body != null && expectedHash == null) throw Changed();
            if (mode != null) mode = CheckMode(mode);
            if (autoRetention != null) autoRetention = CheckAutoRetention(autoRetention);
            MutateTarget(id, revision, expectedHash, (rows, row) =>
            {
                if (!string.Equals((string?)row["name"], name, StringComparison.Ordinal) &&
                    rows.OfType<JObject>().Any(r => r != row && string.Equals((string?)r["name"], name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException(PompLanguage.Pick("같은 이름의 지식이 있어요.", "A knowledge with this name already exists."));
                if (body != null)
                {
                    row["body"] = DocumentText(body);
                    PruneAnchors(row);
                }
                row["name"] = name;
                row["color"] = color;
                row["scope"] = scope;
                if (mode != null) row["mode"] = mode;
                if (autoRetention != null) WriteAutoRetention(row, autoRetention);
                Touch(row);
                return id;
            });
        }

        internal void Delete(string id, int revision, string? expectedHash = null, bool forRule = false)
        {
            MutateTarget(id, revision, expectedHash, (rows, row) =>
            {
                if (forRule && row["proposals"]!.HasValues)
                    throw Changed();
                rows.Remove(row);
                return id;
            });
        }

        internal void Append(string id, int revision, string text, AnchorInput? anchor = null, string? expectedScope = null, string? expectedHash = null)
        {
            MutateTarget(id, revision, expectedHash, (_, row) =>
            {
                if (expectedScope != null && (string?)row["scope"] != expectedScope) throw Changed();
                if (AppendText(row, text, anchor)) Touch(row);
                return id;
            });
        }

        internal void ResolveProposal(string id, int revision, string proposalId, bool accept, string expectedHash)
        {
            MutateTarget(id, revision, expectedHash, (rows, row) =>
            {
                var proposals = (JArray)row["proposals"]!;
                var proposal = proposals.OfType<JObject>().SingleOrDefault(p => (string?)p["id"] == proposalId) ?? throw Changed();
                if (accept) AppendText(row, (string)proposal["text"]!, ReadLocation(proposal["anchor"] as JObject));
                proposal.Remove();
                if (proposals.Count == 0 && (string?)row["body"] == "") rows.Remove(row);
                else Touch(row);
                return id;
            });
        }

        /// <summary>Only the application settings come from the model. Bind the result to the exact approved file and saved text.</summary>
        internal bool ApplyFormat(string id, string sourceHash, string expectedScope, int expectedRevision,
            string expectedRowHash, string mode, string autoRetention, DateTimeOffset updatedAt)
        {
            CheckScope(expectedScope);
            CheckMode(mode);
            CheckAutoRetention(autoRetention);
            if (sourceHash == null || !HashRegex.IsMatch(sourceHash))
                throw new ArgumentException(PompLanguage.Pick("변환 결과가 올바르지 않아요.", "The formatted result is invalid."));
            return MutateAll((rows, hash) =>
            {
                var row = rows.OfType<JObject>().FirstOrDefault(r => (string?)r["id"] == id);
                if (row == null || (string?)row["scope"] != expectedScope || (int?)row["revision"] != expectedRevision ||
                    hash(row) != expectedRowHash) return false;
                var content = (string)row["body"]!;
                if (content.Length == 0 || KnowledgeText.Hash(content) != sourceHash) return false;
                row["mode"] = mode;
                WriteAutoRetention(row, autoRetention);
                Touch(row, updatedAt);
                return true;
            });
        }

        /// <summary>Replace this role or team's assignments only within the checklist the user saw.</summary>
        internal void Assign(string kind, string name, IEnumerable<string> ids, IEnumerable<string> visibleIds, JObject? expectedHashes = null)
        {
            if (kind != "role" && kind != "team") throw new ArgumentException(PompLanguage.Pick("대상이 올바르지 않아요.", "The assign target is invalid."));
            if (name == null || !TeamNameRegex.IsMatch(name))
                throw new ArgumentException(PompLanguage.Pick(kind == "role" ? "역할 이름이 올바르지 않아요." : "팀 ID가 올바르지 않아요.", kind == "role" ? "The role name is invalid." : "The team id is invalid."));
            var wanted = new HashSet<string>(ids ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            if (wanted.Any(i => i == null || !IdRegex.IsMatch(i))) throw new ArgumentException(PompLanguage.Pick("지식이 바뀌었거나 지워졌어요.", "The knowledge changed or was deleted."));
            var visible = new HashSet<string>(visibleIds, StringComparer.Ordinal);
            if (!wanted.IsSubsetOf(visible)) throw new InvalidOperationException(PompLanguage.Pick("지식이 바뀌었거나 지워졌어요.", "The knowledge changed or was deleted."));
            MutateAll((rows, hash) =>
            {
                foreach (var row in rows.OfType<JObject>())
                {
                    var id = (string)row["id"]!;
                    if (!visible.Remove(id)) continue;
                    if (expectedHashes != null && (string?)expectedHashes[id] != hash(row)) throw Changed();
                    var list = (JArray)row[kind == "role" ? "roles" : "teams"]!;
                    var has = list.Any(t => (string?)t == name);
                    if (wanted.Contains(id))
                    {
                        if (has) continue;
                        list.Add(name);
                        Touch(row);
                    }
                    else if (has)
                    {
                        list.Where(t => (string?)t == name).ToList().ForEach(t => list.Remove(t));
                        Touch(row);
                    }
                }

                if (visible.Count != 0) throw new InvalidOperationException(PompLanguage.Pick("지식이 바뀌었거나 지워졌어요.", "The knowledge changed or was deleted."));
                return name;
            });
        }

        internal ProposeOutcome Propose(string tag, string text)
        {
            var name = CheckName(tag);
            text = SelectionText(text);
            return MutateAll(rows =>
            {
                var row = rows.OfType<JObject>().SingleOrDefault(r => string.Equals((string?)r["name"], name, StringComparison.OrdinalIgnoreCase));
                var isNew = row == null;
                var now = DateTimeOffset.UtcNow.ToString("O");
                if (row == null)
                {
                    row = new JObject
                    {
                        ["id"] = Guid.NewGuid().ToString("N"), ["name"] = name,
                        ["color"] = DefaultColor(rows.OfType<JObject>().Select(r => (string?)r["color"] ?? "")),
                        ["scope"] = "project", ["mode"] = ModeAuto, ["body"] = "", ["anchors"] = new JArray(), ["proposals"] = new JArray(),
                        ["roles"] = new JArray(), ["teams"] = new JArray(), ["createdAt"] = now, ["updatedAt"] = now, ["revision"] = 1,
                    };
                    rows.Insert(0, row);
                }
                var id = (string)row["id"]!;
                if (ContainsParagraph((string)row["body"]!, text)) return new ProposeOutcome { KnowledgeId = id, AlreadySaved = true };
                var proposals = (JArray)row["proposals"]!;
                if (!proposals.Any(p => (string?)p["text"] == text && p["anchor"] == null))
                {
                    proposals.Add(new JObject { ["id"] = Guid.NewGuid().ToString("N"), ["text"] = text, ["source"] = "agent", ["createdAt"] = now });
                    if (!isNew) Touch(row);
                }
                return new ProposeOutcome { KnowledgeId = id, NewKnowledge = isNew };
            }, requireBoth: true);
        }

        internal static string CheckName(string name)
        {
            name = (name ?? "").Trim();
            if (name.Length == 0 || name.Length > MaxNameChars || name.Any(char.IsControl))
                throw new ArgumentException(PompLanguage.Pick("지식 이름이 올바르지 않아요.", "The knowledge name is invalid."));
            return name;
        }

        private static string CheckColor(string color)
        {
            if (color == null || !ColorRegex.IsMatch(color)) throw new ArgumentException(PompLanguage.Pick("지식 색이 올바르지 않아요.", "The knowledge color is invalid."));
            return color.ToUpperInvariant();
        }

        private static void Touch(JObject row, DateTimeOffset? updatedAt = null)
        {
            row["revision"] = checked((int)row["revision"]! + 1);
            row["updatedAt"] = (updatedAt ?? DateTimeOffset.UtcNow).ToString("O");
        }

        private static InvalidOperationException Changed() => new InvalidOperationException(PompLanguage.Pick("지식이 바뀌었거나 지워졌어요.", "The knowledge changed or was deleted."));

        private static JObject Find(JArray rows, string id, int revision)
        {
            var row = rows.OfType<JObject>().FirstOrDefault(r => (string?)r["id"] == id);
            if (row == null || (int)row["revision"]! != revision) throw Changed();
            return row;
        }

        // Bind all bytes (including proposals and metadata) plus values inferred from the
        // directory, filename or timestamp. Before publication the staged Markdown defines those bytes.
        private static string RowHash(JObject row, string? fileHash) =>
            ToolResourceFiles.Hash((fileHash ?? ToolResourceFiles.Hash(KnowledgeMarkdownCodec.Serialize(row))) + "\0" +
                (string)row["scope"]! + "\0" + (string)row["id"]! + "\0" + (string)row["name"]! + "\0" + (string)row["createdAt"]!);

        internal static Knowledge ToKnowledge(JObject row, string file = "", string? fileHash = null) => new Knowledge
        {
            Id = (string)row["id"]!, Name = (string)row["name"]!, Color = (string)row["color"]!, Scope = (string)row["scope"]!,
            File = file, RowHash = RowHash(row, fileHash),
            Body = (string)row["body"]!,
            Anchors = ReadAnchors(row),
            Proposals = ReadProposals(row),
            Roles = ((JArray)row["roles"]!).Select(t => (string)t!).ToList(),
            Teams = ((JArray)row["teams"]!).Select(t => (string)t!).ToList(),
            CreatedAt = (string)row["createdAt"]!, UpdatedAt = (string)row["updatedAt"]!, Revision = (int)row["revision"]!,
            Mode = (string)row["mode"]!, AutoRetention = (string?)row["autoRetention"] ?? AutoRetentionSession,
        };


        private static void CheckCurrent(JObject row, string scope)
        {
            CheckRow(row);
            if ((string?)row["scope"] != scope)
                throw new InvalidDataException("Invalid knowledge format or scope.");
        }

        /// <summary>Row types and meaning: wrong types, contents or anchor hashes make the whole store unreadable (it stays as it is).</summary>
        internal static void CheckRow(JObject row)
        {
            if (new[] { "name", "color", "scope", "createdAt", "updatedAt" }.Any(f => row[f]?.Type != JTokenType.String)
                || row["revision"]?.Type != JTokenType.Integer || (int)row["revision"]! < 1
                || row["body"]?.Type != JTokenType.String || row["anchors"] is not JArray || row["proposals"] is not JArray
                || row["roles"] is not JArray || row["teams"] is not JArray)
                throw new InvalidDataException("Invalid knowledge field type.");
            CheckName((string)row["name"]!);
            CheckColor((string)row["color"]!);
            var scope = (string)row["scope"]!;
            if (scope is not ("project" or "user"))
                throw new InvalidDataException("Invalid knowledge scope.");
            if (row.Properties().Any(p => !RowFields.Contains(p.Name)) || row["id"]?.Type != JTokenType.String || !IdRegex.IsMatch((string)row["id"]!))
                throw new InvalidDataException("Invalid knowledge field or id.");
            if (row["mode"]?.Type != JTokenType.String || (string)row["mode"]! is not (ModePinned or ModeAuto or ModeManual))
                throw new InvalidDataException("Invalid knowledge mode.");
            if (row["autoRetention"] != null && (row["autoRetention"]!.Type != JTokenType.String || (string)row["autoRetention"]! is not (AutoRetentionSession or AutoRetentionTurn)))
                throw new InvalidDataException("Invalid knowledge autoRetention.");
            CheckDocument(row);

            foreach (var field in new[] { "roles", "teams" })
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var token in (JArray)row[field]!)
                {
                    if (token.Type != JTokenType.String || !TeamNameRegex.IsMatch((string)token!) || !names.Add((string)token!))
                        throw new InvalidDataException("Invalid knowledge " + field + ".");
                }
            }
        }
    }
}
