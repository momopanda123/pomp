using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;
using Pomp.Ui;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Pomp.Features
{
    internal sealed class SkillCatalog
    {
        private readonly string root, home;
        private static readonly Regex Name = new Regex(@"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}\z", RegexOptions.CultureInvariant);
        /// <summary>Names from the engine (its skill command catalog): namespaces use one '/', plugin rows may hold a ':'.</summary>
        private static readonly Regex EngineName = new Regex(@"\A[a-zA-Z0-9][a-zA-Z0-9._:~/-]{0,127}\z", RegexOptions.CultureInvariant);
        private static readonly Regex NewName = new Regex(@"\A[a-z0-9][a-z0-9-]{1,39}\z", RegexOptions.CultureInvariant);
        internal const int MaxBytes = 32768;
        private const int MaxFormBodyLength = 24000;
        /// <summary>Directory entries inspected per scope: a guard against a runaway tree (thousands of skills fit far below it), not a list limit.</summary>
        private const int MaxEntries = 200000;
        internal SkillCatalog(string root, string? home) { this.root = Path.GetFullPath(root); this.home = ToolResourceFiles.Home(home); }
        internal string DirectoryFor(string scope) => Path.Combine(ToolResourceFiles.Scope(scope, root, home), ".pomp", "skills");
        /// <summary>The SKILL.md files of one scope in walk order, and whether the entry guard cut the walk short.</summary>
        private sealed class Scan
        {
            internal readonly List<(string File, string Folder, int Depth)> Files = new List<(string File, string Folder, int Depth)>();
            internal bool Truncated;
        }
        private Scan ScanScope(string scope, Action<string> diagnostic, bool directOnly = false)
        {
            var scan = new Scan(); var visited = 0;
            void Walk(string folder, int depth)
            {
                if (depth > (directOnly ? 1 : 3) || scan.Truncated) return;
                string[] entries;
                try
                {
                    // The scope folder is checked in full; a deeper folder was checked as an entry of its parent just before.
                    if (depth == 0) ProjectData.CheckDirectPath(folder);
                    if (!Directory.Exists(folder)) return;
                    entries = Directory.EnumerateFileSystemEntries(folder).Take(MaxEntries + 1).OrderBy(p => p, StringComparer.Ordinal).ToArray();
                }
                catch (Exception ex) { diagnostic(scope + ": " + ex.Message); return; }
                foreach (var entry in entries)
                {
                    if (++visited > MaxEntries) { scan.Truncated = true; return; }
                    try
                    {
                        ToolResourceFiles.CheckNotLinked(entry);
                        if (Directory.Exists(entry)) { Walk(entry, depth + 1); continue; }
                        if (!string.Equals(Path.GetFileName(entry), "SKILL.md", PathComparison)) continue;
                        scan.Files.Add((entry, folder, depth));
                    }
                    catch (Exception ex) { diagnostic(Path.GetFileName(entry) + ": " + ex.Message); }
                    if (scan.Truncated) return;
                }
            }

            Walk(DirectoryFor(scope), 0);
            return scan;
        }
        /// <summary>The SKILL.md files of both scopes with size and write time: changes when a skill is added, edited or removed. Never empty.</summary>
        internal string Fingerprint()
        {
            var text = new StringBuilder("skills");
            foreach (var scope in new[] { "project", "user" })
                foreach (var found in ScanScope(scope, _ => { }).Files)
                {
                    text.Append('\n').Append(found.File);
                    try
                    {
                        var info = new FileInfo(found.File);
                        text.Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks);
                        if (info.Length <= MaxBytes) text.Append('|').Append(ToolResourceFiles.HashFile(found.File, MaxBytes));
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { text.Append("|unreadable"); }
                }
            return text.ToString();
        }
        /// <summary>
        /// The scope of the skills in omp's own folders, by name. The engine's command catalog carries no paths, so the folders it reads are looked up here:
        /// <c>.omp/skills</c> of the workspace and its parents up to the repository (closest first), then the agent folder. A skill from anywhere else has no entry.
        /// </summary>
        private Dictionary<string, string> OmpScopes(string? agentDirectory)
        {
            var scopes = new Dictionary<string, string>(StringComparer.Ordinal);
            void Add(string folder, string scope)
            {
                string[] entries;
                try { entries = Directory.Exists(folder) ? Directory.GetDirectories(folder) : Array.Empty<string>(); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return; }
                foreach (var entry in entries)
                {
                    try
                    {
                        var file = Path.Combine(entry, "SKILL.md");
                        if (!File.Exists(file)) continue;
                        var probe = ToolResourceFiles.Examine(file, MaxBytes);
                        var name = !probe.Unreadable && TrySkillIdentity(probe.Text, out var declared, out _) ? declared : Path.GetFileName(entry);
                        if (!scopes.ContainsKey(name)) scopes.Add(name, scope);
                    }
                    // An unreadable entry only leaves its row without a scope.
                    catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is UnauthorizedAccessException || ex is InvalidOperationException) { }
                }
            }

            var stop = home.TrimEnd(Path.DirectorySeparatorChar);
            for (var folder = new DirectoryInfo(root); folder != null; folder = folder.Parent)
            {
                // The home folder's .omp is the user's configuration, never a project.
                if (string.Equals(folder.FullName.TrimEnd(Path.DirectorySeparatorChar), stop, PathComparison)) break;
                Add(Path.Combine(folder.FullName, ".omp", "skills"), "project");
                var git = Path.Combine(folder.FullName, ".git");
                if (Directory.Exists(git) || File.Exists(git)) break;
            }
            if (agentDirectory != null)
            {
                Add(Path.Combine(agentDirectory, "skills"), "user");
                Add(Path.Combine(agentDirectory, "managed-skills"), "user");
            }
            return scopes;
        }
        internal SkillsStatePayload View(JArray commands, IEnumerable<SkillInfoPayload>? installed = null, IReadOnlyList<PompCatalog.BuiltinSkill>? builtins = null, ISet<string>? switchedOff = null, ISet<string>? configDisabled = null, bool forAcp = false, string? ompAgentDirectory = null)
        {
            lock (ToolResourceFiles.Gate)
            {
                var result = new SkillsStatePayload(); var engine = commands.OfType<JObject>().Where(c => ((string?)c["name"])?.StartsWith("skill:", StringComparison.Ordinal) == true)
                    .ToDictionary(c => ((string)c["name"]!).Substring(6), StringComparer.Ordinal);
                bool Off(string name) => switchedOff?.Contains(name) == true || configDisabled?.Contains(name) == true;
                bool Matches(string name, string file, string description)
                {
                    if (!engine.TryGetValue(name, out var cmd)) return false;
                    if ((string?)cmd["path"] is string path) return string.Equals(LocalSkillPath(path), file, PathComparison);
                    // Older RPC catalogs carry no path. Reject files whose metadata contradicts the command.
                    var reported = (string?)cmd["description"];
                    return reported is null or "" || string.Equals(reported.Trim(), description.Trim(), StringComparison.Ordinal);
                }
                var loaded = new HashSet<string>(StringComparer.Ordinal); var named = new HashSet<string>(StringComparer.Ordinal);
                var unlisted = new List<SkillInfoPayload>();
                var scans = new[] { "project", "user" }.Select(which => (Scope: which, Scan: ScanScope(which, Diagnostic, directOnly: forAcp))).ToArray();
                foreach (var (scope, scan) in scans)
                {
                    if (scan.Truncated) Diagnostic(PompLanguage.Pick(ToolResourceFiles.ScopeName(scope) + " 스킬 폴더 항목이 너무 많아요.", "The " + ToolResourceFiles.ScopeName(scope) + " skills folder has too many entries."));
                }

                foreach (var (scope, scan) in scans)
                    foreach (var found in scan.Files.OrderBy(f => f.Depth == 1 ? 0 : 1))
                    {
                        var folderName = Path.GetFileName(found.Folder);
                        try
                        {
                            var probe = ToolResourceFiles.Examine(found.File, MaxBytes);
                            if (probe.Unreadable) { unlisted.Add(Unlisted(scope, folderName, found.File, probe.Hash, probe.Problem!)); continue; }
                            ParsedSkill parsed;
                            try { parsed = Parse(probe.Text, folderName); }
                            catch (ArgumentException ex)
                            {
                                // Not a skill the catalog can edit (it may still be one the engine loads): open or delete it, never silently hidden.
                                unlisted.Add(Unlisted(scope, folderName, found.File, probe.Hash, ex.Message));
                                continue;
                            }

                            var name = parsed.Name; var description = parsed.Description;
                            // Rows are addressed by scope and name: a second file declaring a name that is already taken could never be opened or deleted from the page.
                            if (!named.Add(scope + "\n" + name)) { unlisted.Add(Unlisted(scope, folderName, found.File, probe.Hash, PompLanguage.Pick("같은 이름의 스킬이 이미 있어요: " + name + ".", "Another skill already has this name: " + name + "."))); continue; }
                            // ACP can read a local skill but cannot invoke an omp command or installed adapter.
                            // Resolve shadowing in discovery order, including manual-only skills.
                            var invocable = found.Depth == 1 && !folderName.StartsWith(".", StringComparison.Ordinal) && parsed.NativeEnabled
                                && description.Length > 0 && (forAcp || Matches(name, found.File, description)) && loaded.Add(name);
                            if (forAcp && (!invocable || Off(name) || parsed.ManualOnly)) continue;
                            var row = new SkillInfoPayload { Name = name, Description = description, Source = scope, File = found.File, Hash = probe.Hash, Invocable = invocable,
                                // A row that cannot be used says so on the page (no explanatory note).
                                Note = null,
                                Enabled = !Off(name) };
                            result.Skills.Add(row);
                        }
                        catch (Exception ex) { Diagnostic(folderName + ": " + ex.Message); }
                    }

                if (forAcp)
                {
                    if (builtins != null)
                        foreach (var skill in builtins)
                            if (!loaded.Contains(skill.Id) && !Off(skill.Id) && !skill.ManualOnly)
                                result.Skills.Add(new SkillInfoPayload { Name = skill.Id, Description = skill.Description, File = skill.File, Source = "pomp" });
                    return result;
                }
                // Broken or duplicate files must never reserve a real skill's declared name.
                foreach (var row in unlisted)
                {
                    row.Name = Fallback(row.Source, row.Name, Path.GetDirectoryName(row.File!)!);
                    result.Skills.Add(row);
                }
                var others = new List<SkillInfoPayload>();
                // Skills built into POMP: listed even before the engine reports them (the engine discovers them from
                // the overlay's catalog directory). Read-only: built into POMP, switched on and off only.
                if (builtins != null) foreach (var builtin in builtins)
                {
                    if (loaded.Contains(builtin.Id)) continue;
                    others.Add(new SkillInfoPayload { Name = builtin.Id, Description = builtin.Description, Source = "pomp",
                        File = builtin.File, Hash = null, Invocable = Matches(builtin.Id, builtin.File, builtin.Description) && loaded.Add(builtin.Id),
                        Enabled = !Off(builtin.Id), CatalogId = builtin.Id, DefaultEnabled = builtin.DefaultEnabled, Category = builtin.Category });
                }
                foreach (var item in engine.OrderBy(p => p.Key, StringComparer.Ordinal))
                    if (!loaded.Contains(item.Key)) others.Add(new SkillInfoPayload { Name = item.Key, Description = (string?)item.Value["description"] ?? "", File = LocalSkillPath((string?)item.Value["path"]), Source = "omp", Invocable = true, Enabled = !Off(item.Key) });
                if (installed != null) others.AddRange(installed);
                // Switched-off skills vanish from the engine's command list: keep them as rows so the page can switch them back on.
                if (switchedOff != null) foreach (var name in switchedOff.OrderBy(n => n, StringComparer.Ordinal))
                {
                    if (!EngineName.IsMatch(name) || engine.ContainsKey(name) || others.Any(s => s.Name == name) || result.Skills.Any(s => s.Name == name)) continue;
                    others.Add(new SkillInfoPayload { Name = name, Source = "omp", Invocable = false, Enabled = false });
                }
                if (others.Any(s => s.Source == "omp"))
                {
                    var scopes = OmpScopes(ompAgentDirectory);
                    foreach (var row in others)
                        if (row.Source == "omp" && scopes.TryGetValue(row.Name, out var scope)) row.Scope = scope;
                }
                // The user's own files come first, so a list too large for one message drops the engine's and the packages' rows before any of them.
                others = others.OrderBy(s => s.Name, StringComparer.Ordinal).ThenBy(s => s.Source, StringComparer.Ordinal).ToList();
                result.Skills = result.Skills.OrderBy(s => s.Name, StringComparer.Ordinal).ThenBy(s => s.Source, StringComparer.Ordinal).Concat(others).ToList();
                // No count limit: every row is sent while the message fits the UI hub (StateBudget); the rest are counted, never silently dropped.
                var left = StateBudget.Fit(result.Skills, StateBudget.Bytes(new UiMessage(UiMessageTypes.SkillsState, new SkillsStatePayload { Diagnostics = result.Diagnostics })) + 2048);
                if (left > 0) { result.Diagnostics.Insert(0, PompLanguage.Pick(left + "개 스킬은 목록이 너무 커서 표시하지 않아요.", left + " skills are not shown: the list is too large.")); if (result.Diagnostics.Count > 20) result.Diagnostics.RemoveRange(20, result.Diagnostics.Count - 20); }
                result.Skills = result.Skills.OrderBy(s => s.Name, StringComparer.Ordinal).ThenBy(s => s.Source, StringComparer.Ordinal).ToList();
                return result;
                // A row the page cannot edit is listed under its folder name; when that name is taken it gets its own path, which no declared name can equal.
                string Fallback(string scope, string folderName, string folder)
                {
                    if (named.Add(scope + "\n" + folderName)) return folderName;
                    var relative = folder.Substring(DirectoryFor(scope).Length).Trim('\\', '/').Replace('\\', '/');
                    var path = (relative.Length == 0 ? "" : relative + "/") + "SKILL.md";
                    return named.Add(scope + "\n" + path) ? path : "./" + path;
                }
                void Diagnostic(string message) { if (result.Diagnostics.Count < 20) result.Diagnostics.Add(message.Substring(0, Math.Min(500, message.Length))); }
            }
        }
        /// <summary>A SKILL.md the editor cannot load (too large, not UTF-8, not a skill the catalog reads, or a name that is already taken): listed under its folder name to open or delete.</summary>
        private static SkillInfoPayload Unlisted(string scope, string folderName, string file, string? hash, string note) =>
            new SkillInfoPayload { Name = folderName, Source = scope, File = file, Hash = hash, Invocable = false, Unreadable = true, Note = note };
        private static StringComparison PathComparison => Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // RPC paths are provenance, never page-supplied destinations. Only local, direct SKILL.md files may open in VS.
        private static string? LocalSkillPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || path!.Length > 4096 || path.Any(char.IsControl)) return null;
            try
            {
                if (Path.DirectorySeparatorChar == '\\' ? !Regex.IsMatch(path, @"\A[A-Za-z]:[\\/]") : !Path.IsPathRooted(path)) return null;
                var full = Path.GetFullPath(path);
                if (!string.Equals(Path.GetFileName(full), "SKILL.md", PathComparison)) return null;
                ProjectData.CheckDirectPath(full);
                return File.Exists(full) ? full : null;
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is UnauthorizedAccessException || ex is NotSupportedException || ex is System.Security.SecurityException) { return null; }
        }
        private sealed class ParsedSkill
        {
            internal string Name = "";
            internal string Description = "";
            internal string Body = "";
            /// <summary>False when the in-page form cannot round-trip the frontmatter or the full body.</summary>
            internal bool FormOk = true;
            internal bool NativeEnabled = true;
            internal bool ManualOnly;
        }
        private static (string, string) Metadata(string text, string fallback)
        {
            var parsed = Parse(text, fallback);
            return (parsed.Name, parsed.Description);
        }
        /// <summary>The frontmatter name and description of a SKILL.md text; false when it does not parse as a skill (built-in rows keep their catalog id only on a match).</summary>
        internal static bool TrySkillIdentity(string text, out string name, out string description) =>
            TrySkillIdentity(text, out name, out description, out _);

        internal static bool TrySkillIdentity(string text, out string name, out string description, out bool manualOnly)
        {
            try
            {
                var parsed = Parse(text, "");
                name = parsed.Name;
                description = parsed.Description;
                manualOnly = !parsed.NativeEnabled || parsed.ManualOnly;
                return true;
            }
            catch (ArgumentException) { name = ""; description = ""; manualOnly = true; return false; }
        }
        private static ParsedSkill Parse(string text, string fallback)
        {
            if (text.IndexOf('\0') >= 0) throw new ArgumentException(PompLanguage.Pick("올바른 Markdown 파일이 아니에요.", "Not an ordinary Markdown file."));
            var normalized = text.Replace("\r\n", "\n");
            var match = Regex.Match(normalized, @"\A---\n([\s\S]*?)\n---(?:\n|$)");
            if (text.StartsWith("---", StringComparison.Ordinal) && !match.Success) throw new ArgumentException(PompLanguage.Pick("프런트매터가 닫히지 않았어요.", "Unclosed frontmatter."));
            var rawBody = match.Success ? normalized.Substring(match.Length) : normalized;
            var result = new ParsedSkill { Body = rawBody.Trim(), FormOk = rawBody.Trim('\n') == rawBody.Trim() };
            if (result.Body.Length == 0) throw new ArgumentException(PompLanguage.Pick("스킬 본문이 올바르지 않아요.", "The skill body is invalid."));
            // The form's character limit must not hide a valid engine skill or change its default switch.
            if (result.Body.Length > MaxFormBodyLength) result.FormOk = false;
            // Without frontmatter the form would invent one: text only.
            if (!match.Success) { result.FormOk = false; result.Name = fallback; RequireValid(result); return result; }
            // Rich metadata is readable but never reconstructed by the form.
            var header = match.Groups[1].Value;
            result.FormOk &= Regex.IsMatch(header, @"\Aname: [^\n#]+\ndescription: [^\n#]+\z");
            try
            {
                var metadata = ResourceYaml.Mapping(header);
                if (metadata.TryGetValue("name", out var rawName))
                {
                    if (rawName is not Scalar) throw new YamlException("Expected a scalar name.");
                    result.Name = ResourceYaml.StringValue(rawName)?.Trim() ?? "";
                }
                if (metadata.TryGetValue("description", out var rawDescription)) result.Description = ResourceYaml.StringValue(rawDescription)?.Trim() ?? "";
                if (metadata.TryGetValue("enabled", out var enabled) && enabled is Scalar setting)
                    result.NativeEnabled = !(ResourceYaml.StringValue(setting) == null && setting.Value is "false" or "False" or "FALSE");
                if (metadata.TryGetValue("disable-model-invocation", out var manual) && manual is Scalar flag)
                    result.ManualOnly = flag.Value is "true" or "True" or "TRUE";
            }
            catch (YamlException) { throw new ArgumentException(PompLanguage.Pick("스킬 메타데이터를 읽지 못했어요.", "The skill metadata could not be read.")); }
            if (result.Description.Length > 500 || result.Description.Any(char.IsControl)) result.FormOk = false;
            if (result.Name.Length == 0) result.Name = fallback;
            RequireValid(result);
            return result;
        }
        private static void RequireValid(ParsedSkill result)
        {
            if (!Name.IsMatch(result.Name) || result.Description.Any(c => char.IsControl(c) && c != '\n' && c != '\t')) throw new ArgumentException(PompLanguage.Pick("스킬 이름이나 설명이 올바르지 않아요.", "Invalid skill name or description."));
        }
        internal static void ValidateCreate(string name, string description)
        {
            var invalid = PompLanguage.Pick("이름이나 설명이 올바르지 않아요.", "The name or description is invalid.");
            if (!NewName.IsMatch(name) || string.IsNullOrWhiteSpace(description) || description.Length > 500 || description.Any(char.IsControl)) throw new ArgumentException(invalid);
            ToolResourceFiles.ValidateFileName(name, "", invalid);
        }
        internal string Create(string scope, string name, string description, string? body = null)
        {
            ValidateCreate(name, description);
            return WriteNewSkill(scope, name, Encoded(Compose(name, description, body)));
        }
        /// <summary>Frontmatter exactly as <see cref="Create"/> writes it; an empty body gets the starter text. Refuses what <see cref="Parse"/> would refuse in the file.</summary>
        internal static string Compose(string name, string description, string? body)
        {
            body = (body ?? "").Trim();
            if (body.Length == 0) body = "# " + name + "\n\nDescribe the steps and expected result here. This skill does not grant tool permissions.";
            if (body.Length > MaxFormBodyLength) throw new ArgumentException(PompLanguage.Pick("스킬 본문이 올바르지 않아요.", "The skill body is invalid."));
            // The reader refuses a NUL anywhere in the file; a skill that could be written but never read again must not be written.
            if (body.IndexOf('\0') >= 0 || description.IndexOf('\0') >= 0 || name.IndexOf('\0') >= 0) throw new ArgumentException(PompLanguage.Pick("올바른 Markdown 파일이 아니에요.", "Not an ordinary Markdown file."));
            return "---\nname: " + JsonConvert.SerializeObject(name) + "\ndescription: " + JsonConvert.SerializeObject(description) + "\n---\n\n" + body + "\n";
        }
        /// <summary>Strict UTF-8 of at most <see cref="MaxBytes"/> bytes (the limit the listing and the editor read with), else refused with both sizes.</summary>
        private static byte[] Encoded(string text) => ToolResourceFiles.Encode(text, MaxBytes, "스킬 파일", "skill file");
        /// <summary>Folder imports: a guard against picking a SKILL.md that sits in a big unrelated folder, not a quota on real skills.</summary>
        internal const int MaxImportFiles = 500;
        internal const long MaxImportBytes = 32L * 1024 * 1024;
        private const int MaxImportDepth = 6;
        /// <summary>What importing one chosen file copies: a <c>SKILL.md</c> brings its folder (references, scripts), any other Markdown file only itself.</summary>
        internal sealed class ImportPlan
        {
            internal string File = "";
            internal string Name = "";
            internal string Description = "";
            internal byte[] Skill = Array.Empty<byte>();
            /// <summary>Other files of a SKILL.md folder, relative to it; empty for a single Markdown file.</summary>
            internal readonly List<(string Relative, long Size, string? Hash)> Others = new List<(string Relative, long Size, string? Hash)>();
            internal readonly List<string> Folders = new List<string>();
            internal long Bytes;
            internal int Files => Others.Count + 1;
        }
        /// <summary>
        /// Reads a chosen file for import. The name is the frontmatter name, else the folder name (SKILL.md) or the file name.
        /// Rich frontmatter stays intact and is edited as text. The preview pins every file's bytes, including companion resources.
        /// </summary>
        internal static ImportPlan PlanImport(string file) => ReadImport(file, true);
        private static ImportPlan ReadImport(string file, bool hashResources)
        {
            file = Path.GetFullPath(file);
            ProjectData.CheckDirectPath(file);
            var whole = string.Equals(Path.GetFileName(file), "SKILL.md", StringComparison.OrdinalIgnoreCase);
            if (!whole && !string.Equals(Path.GetExtension(file), ".md", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException(PompLanguage.Pick("SKILL.md나 Markdown(.md) 파일을 골라 주세요.", "Choose a SKILL.md or Markdown (.md) file."));
            var probe = ToolResourceFiles.Examine(file, MaxBytes);
            if (probe.Unreadable) throw new ArgumentException(probe.Problem);
            var folder = Path.GetDirectoryName(file)!;
            var fallback = whole ? Path.GetFileName(folder) : Path.GetFileNameWithoutExtension(file);
            var plan = new ImportPlan { File = file, Skill = probe.Bytes!, Bytes = probe.Bytes!.Length };
            (plan.Name, plan.Description) = Metadata(probe.Text, fallback);
            if (plan.Description.Length == 0) throw new ArgumentException(PompLanguage.Pick("프런트매터에 description이 없어요. 모델이 언제 쓸지 알 수 있게 description을 넣어 주세요.", "The frontmatter has no description. Add one so the model knows when to use the skill."));
            ToolResourceFiles.ValidateFileName(plan.Name, "", InvalidFolder());
            if (plan.Name.EndsWith(".", StringComparison.Ordinal)) throw new ArgumentException(InvalidFolder());
            if (!whole) return plan;

            void Walk(string current, int depth)
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(current))
                {
                    if (string.Equals(Path.GetFileName(entry), ".git", StringComparison.OrdinalIgnoreCase)) continue;
                    ProjectData.CheckDirectPath(entry);
                    var relative = entry.Substring(folder.Length).TrimStart('\\', '/');
                    if (Directory.Exists(entry))
                    {
                        if (plan.Folders.Count >= MaxImportFiles) throw ImportTooLarge();
                        plan.Folders.Add(relative);
                        if (depth >= MaxImportDepth) throw new ArgumentException(PompLanguage.Pick("스킬 폴더가 너무 깊어요.", "The skill folder is nested too deeply."));
                        Walk(entry, depth + 1); continue;
                    }
                    if (string.Equals(entry, file, PathComparison)) continue;
                    using var input = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.Read);
                    var size = input.Length;
                    if (plan.Files >= MaxImportFiles || size > MaxImportBytes - plan.Bytes) throw ImportTooLarge();
                    var hash = hashResources ? ToolResourceFiles.HashOpen(input, size) ?? throw ImportChanged() : null;
                    plan.Others.Add((relative, size, hash));
                    plan.Bytes += size;
                }
            }
            Walk(folder, 1);
            plan.Folders.Sort(StringComparer.Ordinal);
            plan.Others.Sort((a, b) => string.CompareOrdinal(a.Relative, b.Relative));
            return plan;
        }
        private static ArgumentException ImportTooLarge() => new ArgumentException(PompLanguage.Pick("스킬 폴더가 너무 커요.", "The skill folder is too large."));
        private static InvalidOperationException ImportChanged() => new InvalidOperationException(PompLanguage.Pick("파일이 바뀌었어요. 다시 골라 주세요.", "The skill files changed. Choose the file again."));
        private static string InvalidFolder() => PompLanguage.Pick("스킬 폴더 이름이 올바르지 않아요.", "Invalid skill folder name.");
        /// <summary>Copies a planned import into <c>&lt;scope&gt;/.pomp/skills/&lt;name&gt;/</c>: a new folder moved into place whole, never over an existing skill.</summary>
        internal string Import(string scope, ImportPlan plan)
        {
            lock (ToolResourceFiles.Gate)
            {
                var skills = DirectoryFor(scope);
                var target = RequireNewFolder(scope, plan.Name);
                var current = ReadImport(plan.File, false);
                if (!plan.Skill.SequenceEqual(current.Skill) || !plan.Folders.SequenceEqual(current.Folders)
                    || plan.Others.Count != current.Others.Count || plan.Others.Where((item, i) => item.Relative != current.Others[i].Relative || item.Size != current.Others[i].Size).Any()) throw ImportChanged();
                Directory.CreateDirectory(skills);
                var staging = Path.Combine(skills, ".import-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(staging);
                    File.WriteAllBytes(Path.Combine(staging, "SKILL.md"), plan.Skill);
                    foreach (var folder in plan.Folders)
                    {
                        var destination = Path.Combine(staging, folder);
                        ProjectData.CheckDirectPath(destination);
                        Directory.CreateDirectory(destination);
                    }
                    foreach (var (relative, size, hash) in plan.Others)
                    {
                        var full = Path.Combine(Path.GetDirectoryName(plan.File)!, relative);
                        ProjectData.CheckDirectPath(full);
                        using var input = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
                        // Same open handle from hash to copy (no writers on Windows). Never copy enlarged resources.
                        if (input.Length != size || ToolResourceFiles.HashOpen(input, size) != hash) throw ImportChanged();
                        input.Position = 0;
                        var destination = Path.Combine(staging, relative);
                        ProjectData.CheckDirectPath(destination);
                        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        input.CopyTo(output);
                    }
                    ProjectData.CheckDirectPath(target);
                    Directory.Move(staging, target);
                }
                finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
                return Path.Combine(target, "SKILL.md");
            }
        }
        private string WriteNewSkill(string scope, string name, byte[] bytes)
        {
            lock (ToolResourceFiles.Gate)
            {
                var file = Path.Combine(RequireNewFolder(scope, name), "SKILL.md");
                ToolResourceFiles.WriteNew(file, bytes);
                return file;
            }
        }
        /// <summary>A new skill must show up in the list: refuse when the walk cannot see all of the scope.</summary>
        private string RequireNewFolder(string scope, string name)
        {
            var target = ToolResourceFiles.ExistingFile(DirectoryFor(scope), name, "", InvalidFolder());
            var duplicate = PompLanguage.Pick("이미 같은 이름의 스킬이나 폴더가 있어요: " + name + ".", "A skill or folder with this name already exists: " + name + ".");
            if (Directory.Exists(target) || File.Exists(target)) throw new InvalidOperationException(duplicate);
            var scan = ScanScope(scope, _ => { });
            if (scan.Truncated)
                throw new InvalidOperationException(PompLanguage.Pick(ToolResourceFiles.ScopeName(scope) + " 스킬 폴더 항목이 너무 많아요.", "The " + ToolResourceFiles.ScopeName(scope) + " skills folder has too many entries."));
            foreach (var found in scan.Files)
            {
                // A skill may declare a different name than its directory. Never hide it or create an unreachable duplicate.
                if (new FileInfo(found.File).Length > MaxBytes) continue;
                var probe = ToolResourceFiles.Examine(found.File, MaxBytes);
                if (!probe.Unreadable && TrySkillIdentity(probe.Text, out var declared, out _) && string.Equals(name, declared, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException(duplicate);
            }
            return target;
        }
        /// <summary>
        /// The one listed project/user row with this name: resolved from the catalog (a folder may differ from its
        /// declared name), never from a page-supplied path.
        /// </summary>
        private SkillInfoPayload RowOf(string scope, string name)
        {
            RequireWritableScope(scope);
            var rows = View(new JArray()).Skills.Where(s => s.Source == scope && s.Name == name && s.File != null).ToArray();
            if (rows.Length != 1) throw new InvalidOperationException(PompLanguage.Pick("스킬이 바뀌었거나 모호해요.", "Skill changed or is ambiguous."));
            ProjectData.CheckDirectPath(rows[0].File!);
            return rows[0];
        }
        /// <summary>The SKILL.md of the one listed project/user row with this name (also a row the editor cannot load: it can still be opened).</summary>
        internal string FileOf(string scope, string name) => RowOf(scope, name).File!;
        /// <summary>One listed project/user row as <see cref="ResourceDocumentPayload"/>; form only when the frontmatter round-trips.</summary>
        internal ResourceDocumentPayload Document(string scope, string name)
        {
            var row = RowOf(scope, name);
            if (row.Unreadable) throw new InvalidOperationException(row.Note);
            return DocumentOf(row.File!, name);
        }
        // Installed package ids and native collision aliases need not equal a file's own frontmatter name.
        internal static ResourceDocumentPayload ReadOnlyDocument(string file)
        {
            var probe = ToolResourceFiles.Examine(file, MaxBytes);
            if (probe.Unreadable) throw new InvalidOperationException(probe.Problem);
            return new ResourceDocumentPayload { Content = probe.Text, Hash = probe.Hash! };
        }
        /// <summary>A verified skill file for the editor; its declared name must still be <paramref name="name"/>.</summary>
        internal static ResourceDocumentPayload DocumentOf(string file, string name)
        {
            var probe = ToolResourceFiles.Examine(file, MaxBytes);
            if (probe.Unreadable) throw new InvalidOperationException(probe.Problem);
            var parsed = Parse(probe.Text, Path.GetFileName(Path.GetDirectoryName(file)) ?? "");
            if (parsed.Name != name) throw new InvalidOperationException(PompLanguage.Pick("스킬 메타데이터가 목록과 맞지 않아요.", "Skill metadata no longer matches the list."));
            var document = new ResourceDocumentPayload { Content = probe.Text, Hash = probe.Hash! };
            if (parsed.FormOk) document.Form = new JObject { ["description"] = parsed.Description, ["body"] = parsed.Body };
            return document;
        }
        /// <summary>Form fields (written as <see cref="Create"/> writes them) or the whole text (validated as <see cref="Import"/>).</summary>
        internal void Update(string scope, string name, string? expectedHash, string? description, string? body, string? content)
        {
            RequireWritableScope(scope);
            var row = RowOf(scope, name);
            if (row.Unreadable) throw new InvalidOperationException(row.Note);
            byte[] bytes;
            if (content != null)
            {
                bytes = ToolResourceFiles.DecodeImport(content, MaxBytes, "스킬 파일", "skill file");
                var (declaredName, declaredDescription) = Metadata(ToolResourceFiles.Text(bytes), Path.GetFileName(Path.GetDirectoryName(row.File!))!);
                if (declaredName != name || declaredDescription.Length == 0) throw new ArgumentException(PompLanguage.Pick("프런트매터의 name이나 description이 올바르지 않아요.", "The frontmatter name or description is invalid."));
            }
            else
            {
                if (description == null || body == null) throw new ArgumentException(PompLanguage.Pick("스킬 설명이나 본문이 비어 있어요.", "The skill description or body is empty."));
                if (string.IsNullOrWhiteSpace(description) || description.Length > 500 || description.Any(char.IsControl)) throw new ArgumentException(PompLanguage.Pick("설명이 올바르지 않아요.", "The description is invalid."));
                bytes = Encoded(Compose(name, description, body));
                if (DocumentOf(row.File!, name).Form == null) throw new InvalidOperationException(PompLanguage.Pick("이 스킬은 원문으로 편집해 주세요.", "Edit this skill as text to preserve its metadata and formatting."));
            }

            ToolResourceFiles.Replace(row.File!, bytes, expectedHash, MaxBytes);
        }
        private static void RequireWritableScope(string scope)
        {
            if (scope != "project" && scope != "user") throw new ArgumentException(PompLanguage.Pick("이 스킬은 편집할 수 없어요.", "This skill cannot be edited."));
        }
        internal void Delete(string scope, string name, string? expectedHash)
        {
            lock (ToolResourceFiles.Gate)
            {
                var candidates = View(new JArray()).Skills.Where(s => s.Source == scope && s.Name == name).ToArray();
                var changed = PompLanguage.Pick("스킬이 바뀌었거나 모호해요.", "Skill changed or is ambiguous.");
                if (candidates.Length != 1 || string.IsNullOrEmpty(expectedHash) || candidates[0].Hash != expectedHash) throw new InvalidOperationException(changed);
                var file = candidates[0].File!;
                ToolResourceFiles.DeleteIfHash(file, expectedHash, changed);
                var folder = Path.GetDirectoryName(file)!;
                if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }
        }
    }
}
