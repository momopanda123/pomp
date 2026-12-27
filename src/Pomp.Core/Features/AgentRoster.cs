using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;
using Pomp.Internal;
using Pomp.Ui;

namespace Pomp.Features
{
    public sealed class AgentRole
    {
        public string Name { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Job { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Instructions { get; set; } = string.Empty;
        public string? Model { get; set; }
        public string? ThinkingLevel { get; set; }
        public string Tools { get; set; } = "all"; // 'all' | 'readOnly' | 'custom'
        [Newtonsoft.Json.JsonIgnore]
        internal IReadOnlyList<string>? CustomToolNames { get; set; }
        /// <summary>The name of the preset its tool list comes from; saving that preset rewrites the list. Null for any other choice.</summary>
        public string? ToolsPreset { get; set; }
        /// <summary>The preset id in the file, also when this user has no such preset.</summary>
        [Newtonsoft.Json.JsonIgnore]
        internal string? ToolsPresetId { get; set; }
        public string Scope { get; set; } = "project"; // 'project' | 'user' | 'bundled' | 'extension'
        public string? File { get; set; }
        public string? Hash { get; set; }
        public bool Editable { get; set; }
        public string? Error { get; set; }

        /// <summary>Why a usable role is read-only in POMP (it stays a team member candidate, unlike a role with <see cref="Error"/>).</summary>
        public string? Note { get; set; }

        /// <summary>A file available for scoped editing, not a second runnable role.</summary>
        public bool Shadowed { get; set; }

        /// <summary>Inactive files of this name, for the project/user filters only. Built-ins need no file management.</summary>
        public List<AgentRole>? OtherScopes { get; set; }

        /// <summary>The picture the user gave the role (<see cref="AgentAvatars.Summary"/>: shape, color, image revision), or null.</summary>
        public JObject? Avatar { get; set; }

        internal AgentRole Copy() => (AgentRole)MemberwiseClone();
    }

    public sealed class AgentTeam
    {
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Goal { get; set; } = string.Empty;
        public List<string> Members { get; set; } = new List<string>();
        /// <summary>Subset of <see cref="Members"/> that only reply in team chat when explicitly @-mentioned.</summary>
        public List<string> MentionOnlyMembers { get; set; } = new List<string>();
        public string Mode { get; set; } = "lead"; // 'lead' | 'parallel' | 'pipeline'
        public string Instructions { get; set; } = string.Empty;
        public bool MembersOnly { get; set; } = true;

        /// <summary>Members work in isolated copies; their changes come back as review proposals (docs/architecture.md §8.11).</summary>
        public bool Isolation { get; set; }
        public string Scope { get; set; } = "project"; // 'project' | 'user'
        public string? File { get; set; }
        public string? Hash { get; set; }
        public List<string> Missing { get; set; } = new List<string>();
        public string? Error { get; set; }

        /// <summary>A project team of the same id wins (the host and the extension read the project file first): this one is never run.</summary>
        public bool Shadowed { get; set; }
    }

    public sealed class AgentsStatePayload
    {
        public string? Root { get; set; }
        public List<AgentRole> Roles { get; set; } = new List<AgentRole>();
        public List<AgentTeam> Teams { get; set; } = new List<AgentTeam>();
        public List<ToolPreset> ToolPresets { get; set; } = new List<ToolPreset>();
        public List<string> Diagnostics { get; set; } = new List<string>();

        /// <summary>Roles and teams left out because the message would pass the UI hub's size (no count limit; null when none were).</summary>
        public int? RolesHidden { get; set; }
        public int? TeamsHidden { get; set; }

        /// <summary>The base conversation, separate from the bundled <c>pomp</c> role.</summary>
        public MainRoleState Main { get; set; } = new MainRoleState();
    }

    /// <summary>The chat agent as a role: its picture, and where the instructions the engine appends to it come from.</summary>
    public sealed class MainRoleState
    {
        /// <summary>The role name pictures and reports use for the chat agent (a role file can never take it).</summary>
        public const string Name = "main";

        /// <summary>The picture of the base conversation (<see cref="AgentAvatars.Summary"/>), or null.</summary>
        public JObject? Avatar { get; set; }

        /// <summary>"project" or "user": the <see cref="MainRoleInstructions"/> file the engine takes; null when there is none.</summary>
        public string? Scope { get; set; }

        /// <summary>The running engine started with other instructions than the files hold now: they apply after a restart.</summary>
        public bool RestartRequired { get; set; }
    }

    /// <summary>
    /// Manages discovery, validation, saving and deletion of agent roles and teams (docs/architecture.md §8.1–§8.2, §8.7).
    /// </summary>
    public sealed class AgentRoster
    {
        private static readonly Regex ValidNameRegex = new Regex(@"^[a-z0-9-]{2,40}$", RegexOptions.Compiled);
        // A built-in role's name is allowed: a role file of that name replaces the built-in role for the engine (editing a built-in role).
        private static readonly HashSet<string> ProhibitedRoleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "main", "sub"
        };
        private static readonly HashSet<string> ProhibitedTeamIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "main", "sub"
        };
        private static readonly HashSet<string> ReadOnlyToolSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "read", "find", "grep", "glob", "lsp", "yield"
        };

        // These are never omp model selectors, even in a role with a fallback list. The old provider is
        // recognized only to refuse stale roles, never to turn them into ACP roles automatically.
        internal static bool IsAntigravitySelector(string? value)
        {
            if (AcpCatalog.IsReserved(value)) return true;
            if (value == null || (!value.Contains(",") && !value.StartsWith("[", StringComparison.Ordinal))) return false;
            return ParseToolsList(value.Trim('[', ']')).Any(AcpCatalog.IsReserved);
        }

        /// <summary>A role's model selectors: one, or omp's fallback list (comma separated, or a flow list).</summary>
        internal static IReadOnlyList<string> ModelSelectors(string model) =>
            model.IndexOf(',') < 0 && !model.StartsWith("[", StringComparison.Ordinal) ? new[] { model } : ParseToolsList(model);

        internal static bool IsAcpWorkerModel(string? model) =>
            model != null && model.StartsWith("antigravity-acp/", StringComparison.Ordinal) &&
            model.Length > "antigravity-acp/".Length && model.Length <= 506 &&
            !model.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is ',' or ':' or '@' or '*' or '?' or '[' or ']' or '{' or '}');

        private const int MaxFileSizeRoleBytes = 64 * 1024;
        private const int MaxFileSizeTeamBytes = 32 * 1024;

        /// <summary>POMP's own built-in roles, which omp does not have: <c>&lt;package&gt;/builtin-roles/&lt;name&gt;.md</c>.</summary>
        private static readonly string[] PompRoleNames = { "pomp", "developer" };
        /// <summary>
        /// The omp-side package of each workspace's engine copy (<see cref="SyncEngineAgents"/>): a role change refreshes that copy
        /// through a roster that was not given the package.
        /// </summary>
        private static readonly ConcurrentDictionary<string, string> EnginePackages = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>One writer per workspace's engine copy: every tab starts an engine, and a role change refreshes the copy meanwhile.</summary>
        private static readonly ConcurrentDictionary<string, object> EngineCopyLocks = new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        private readonly string? _workspaceRoot;
        private readonly string _userHome;
        private readonly string _userTeamsDirectory;

        public AgentRoster(string? workspaceRoot, string? userHome = null, string? userTeamsDirectory = null)
        {
            _workspaceRoot = string.IsNullOrWhiteSpace(workspaceRoot) ? null : Path.GetFullPath(workspaceRoot);
            _userHome = !string.IsNullOrWhiteSpace(userHome)
                ? Path.GetFullPath(userHome!)
                : (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) ?? ".");
            _userTeamsDirectory = !string.IsNullOrWhiteSpace(userTeamsDirectory)
                ? Path.GetFullPath(userTeamsDirectory!)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) ?? ".", "Pomp", "teams");
        }

        public string? WorkspaceRoot => _workspaceRoot;
        public string UserHome => _userHome;
        public string UserTeamsDirectory => _userTeamsDirectory;

        public string? ProjectRolesDirectory => _workspaceRoot != null ? Path.Combine(ProjectData.ProjectFolder(_workspaceRoot), "agents") : null;
        public string UserRolesDirectory => Path.Combine(_userHome, ".omp", "agent", "agents");
        private string DisabledRolesDirectory => Path.Combine(UserRolesDirectory, ".disabled");
        private static string DisabledRoleMarker(string directory, string name) => Path.Combine(directory, name + ".off");
        /// <summary>The base conversation's instructions, in this workspace and for the user.</summary>
        public MainRoleInstructions MainInstructions() => new MainRoleInstructions(_workspaceRoot, _userHome);
        public string? ProjectTeamsDirectory => _workspaceRoot != null ? Path.Combine(_workspaceRoot, ".pomp", "teams") : null;

        public static IReadOnlyList<AgentRole> BundledRoles { get; } = new List<AgentRole>
        {
            new AgentRole
            {
                Name = "pomp",
                Title = "POMP",
                Job = "General-purpose coding assistant",
                Description = "Help with software development, questions, and delegated work in this workspace.",
                Tools = "all",
                Scope = "bundled",
                Editable = false
            },
            new AgentRole
            {
                Name = "task",
                Title = "Task",
                Job = "General-purpose delegated tasks",
                Description = "General-purpose subagent with full capabilities for delegated multi-step tasks",
                Model = "@task",
                Tools = "all",
                Scope = "bundled",
                Editable = false
            },
            new AgentRole
            {
                Name = "developer",
                Title = "Developer",
                Job = "Feature implementation, bug fixes and refactoring",
                Description = "Software developer for implementing features, fixing bugs, and refactoring production code, including independent slices of a parallel implementation.",
                ThinkingLevel = "high",
                Tools = "all",
                Scope = "bundled",
                Editable = false
            },
            new AgentRole
            {
                Name = "sonic",
                Title = "Sonic",
                Job = "Mechanical updates and data collection",
                Description = "Low-reasoning agent for strictly mechanical updates or data collection only",
                Model = "@smol",
                ThinkingLevel = "medium",
                Tools = "all",
                Scope = "bundled",
                Editable = false
            },
            new AgentRole
            {
                Name = "scout",
                Title = "Scout",
                Job = "Codebase exploration and research",
                Description = "MUST be used for exploratory codebase research, rapid code analysis, and broad pattern searches. Fast read-only scout returning compressed context for handoff.",
                Model = "@smol",
                ThinkingLevel = "medium",
                Tools = "custom",
                Scope = "bundled",
                Editable = false
            },
            new AgentRole
            {
                Name = "reviewer",
                Title = "Reviewer",
                Job = "Code review specialist",
                Description = "Code review specialist for quality/security analysis",
                Model = "@slow",
                Tools = "custom",
                Scope = "bundled",
                Editable = false
            },
            new AgentRole
            {
                Name = "security-reviewer",
                Title = "Security Reviewer",
                Job = "Security and vulnerability specialist",
                Description = "Read-only security specialist for evidence-backed repository vulnerability discovery",
                Tools = "custom",
                Scope = "bundled",
                Editable = false
            }
        };

        /// <summary>The pictures of this project's roles (deleting <c>.pomp</c> resets them).</summary>
        private string? ProjectAvatarsFile => _workspaceRoot != null ? Path.Combine(ProjectData.LocalFolder(_workspaceRoot), "avatars.json") : null;
        /// <summary>The pictures of user and bundled roles and the base conversation, next to the user's teams.</summary>
        private string UserAvatarsFile => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_userTeamsDirectory))!, "avatars.json");

        private string AvatarsFileFor(string scope) => scope == "project"
            ? ProjectAvatarsFile ?? throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 열려 있지 않아요.", "No workspace is open."))
            : scope == "user" || scope == "bundled" || scope == "extension" ? UserAvatarsFile
            : throw new ArgumentException(PompLanguage.Pick("알 수 없는 범위예요: '{0}'", "Unknown scope: '{0}'", scope), nameof(scope));

        /// <summary>Sets the picture of a role (shape, color, optional image), or with null gives it back its letter in a circle.</summary>
        public void SetAvatar(string scope, string name, JObject? avatar)
        {
            if (!IsValidName(name)) throw new ArgumentException(PompLanguage.Pick("역할 이름 형식이 올바르지 않아요.", "Role name is invalid."), nameof(name));
            var file = AvatarsFileFor(scope);
            if (scope == "project") ProjectData.Prepare(_workspaceRoot!);
            AgentAvatars.Write(file, name, avatar);
        }

        /// <summary>The images of the asked roles (<c>"scope:name"</c> → data URL), up to about <paramref name="budgetChars"/> characters.</summary>
        public JObject AvatarImages(IEnumerable<(string Scope, string Name)> roles, int budgetChars)
        {
            var stores = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
            var images = new JObject();
            var used = 0;
            foreach (var (scope, name) in roles.Distinct())
            {
                string file;
                try { file = AvatarsFileFor(scope); }
                catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException) { continue; }
                if (!stores.TryGetValue(file, out var store))
                {
                    try { store = AgentAvatars.Read(file); }
                    catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex)) { store = new JObject(); }
                    stores[file] = store;
                }
                if (!(store[name]?["image"] is JValue image) || image.Type != JTokenType.String) continue;
                var data = (string)image!;
                if (used + data.Length > budgetChars && used > 0) break;
                images[scope + ":" + name] = data;
                used += data.Length;
            }
            return images;
        }

        private IEnumerable<AgentRole> RoleFiles()
        {
            // omp reads user files before the project plugin (SyncEngineAgents).
            if (Directory.Exists(UserRolesDirectory))
                foreach (var role in LoadRolesFromDirectory(UserRolesDirectory, "user", null)) yield return role;
            if (ProjectRolesDirectory != null && Directory.Exists(ProjectRolesDirectory))
                foreach (var role in LoadRolesFromDirectory(ProjectRolesDirectory, "project", _workspaceRoot)) yield return role;
        }

        /// <summary>One entry per name. A malformed file is shown only if no usable role takes its place.</summary>
        public IReadOnlyList<AgentRole> ListRoles()
        {
            var results = new List<AgentRole>();
            var byName = new Dictionary<string, AgentRole>(StringComparer.Ordinal);
            List<AgentRole>? errors = null;
            void Add(AgentRole role)
            {
                if (byName.TryGetValue(role.Name, out var active))
                {
                    role.Shadowed = true;
                    (active.OtherScopes ??= new List<AgentRole>()).Add(role);
                    return;
                }
                byName.Add(role.Name, role);
                results.Add(role);
            }

            foreach (var role in RoleFiles())
            {
                if (ProhibitedRoleNames.Contains(role.Name)) continue;
                if (!string.IsNullOrEmpty(role.Error)) (errors ??= new List<AgentRole>()).Add(role);
                else Add(role);
            }
            // A profile's markers remove only built-ins, never files of the same name.
            var disabled = DisabledRolesDirectory;
            var hasMarkers = Directory.Exists(disabled);
            foreach (var role in BundledRoles)
                if (!byName.ContainsKey(role.Name) && !(hasMarkers && File.Exists(DisabledRoleMarker(disabled, role.Name))))
                    Add(role.Copy());
            if (errors != null)
                foreach (var role in errors) Add(role);
            return results;
        }

        private const string DefaultTeamId = "code-delivery";

        /// <summary>The title and goal of the shipped team: its file (src/Pomp.OmpExtension/teams) holds the Korean ones.</summary>
        private static readonly (string Korean, string English)[] DefaultTeamTexts =
        {
            ("개발·리뷰 팀", "Development & Review Team"),
            ("요청한 변경을 구현한 뒤 실제 변경 내용을 검토한다.", "Implement the requested change, then review what actually changed.")
        };

        /// <summary>
        /// A title or goal of the shipped team that the user has not reworded: in POMP's language to show, in Korean to store,
        /// so that the file keeps following the language after another field was edited. Any other text is returned as it is.
        /// </summary>
        internal static string DefaultTeamText(string teamId, string text, bool store)
        {
            if (teamId != DefaultTeamId) return text;
            foreach (var (korean, english) in DefaultTeamTexts)
                if (PompLanguage.IsLabel(text, korean, english)) return store ? korean : PompLanguage.Pick(korean, english);
            return text;
        }

        /// <summary>Install the shipped team once as an ordinary user file, even for a profile that already has teams.</summary>
        internal void SeedDefaultTeam(string packageDirectory)
        {
            const string fileName = DefaultTeamId + ".json";
            var source = Path.Combine(packageDirectory, "teams", fileName);
            if (!File.Exists(source)) return;

            // Keep the receipt outside teams: deleting a team (or the whole teams folder) must not restore it.
            var directory = new DirectoryInfo(UserTeamsDirectory);
            var receipt = Path.Combine(directory.Parent!.FullName, "." + directory.Name + "-code-delivery-seeded");
            var info = new FileInfo(receipt);
            if (info.Exists && info.Length > 0) return;

            ProjectData.CheckDirectPath(receipt);
            Directory.CreateDirectory(directory.Parent.FullName);
            using var lease = OpenSeedReceipt(receipt);
            if (lease.Length != 0) return; // Another VS instance finished while we waited.

            var target = Path.Combine(UserTeamsDirectory, fileName);
            ProjectData.CheckDirectPath(target);
            if (!File.Exists(target))
            {
                var bytes = ToolResourceFiles.Read(source, MaxFileSizeTeamBytes);
                try { ToolResourceFiles.WriteNew(target, bytes); }
                catch (IOException) when (File.Exists(target)) { } // A user created the file first; never replace it.
            }
            // An interrupted install leaves an empty receipt: retry without replacing any file already published.
            lease.WriteByte(1);
            lease.Flush(true);
        }

        private static FileStream OpenSeedReceipt(string receipt)
        {
            for (var attempt = 0; ; attempt++)
            {
                ProjectData.CheckDirectPath(receipt);
                try { return new FileStream(receipt, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
                catch (IOException ex) when (attempt < 100 && ((ex.HResult & 0xffff) == 32 || (ex.HResult & 0xffff) == 11))
                {
                    // Windows sharing violation or Unix EAGAIN: only wait for another initializer, not ordinary I/O errors.
                    System.Threading.Thread.Sleep(10);
                }
            }
        }

        internal HashSet<string> KnownRoleNames(IReadOnlyList<AgentRole>? roles = null)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var role in roles ?? ListRoles())
                if (string.IsNullOrEmpty(role.Error)) names.Add(role.Name);
            return names;
        }

        public IReadOnlyList<AgentTeam> ListTeams(IReadOnlyList<AgentRole>? roles = null)
        {
            var knownRoleNames = KnownRoleNames(roles);

            var results = new List<AgentTeam>();

            // 1. Project teams
            if (ProjectTeamsDirectory != null && Directory.Exists(ProjectTeamsDirectory))
            {
                results.AddRange(LoadTeamsFromDirectory(ProjectTeamsDirectory, "project", _workspaceRoot, knownRoleNames));
            }

            // 2. User teams
            if (Directory.Exists(UserTeamsDirectory))
            {
                results.AddRange(LoadTeamsFromDirectory(UserTeamsDirectory, "user", null, knownRoleNames));
            }

            // The project file of an id is the one read (team files live on a case-insensitive file system), even a broken one: the host
            // and the extension then refuse the team rather than fall back to the user's file.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var team in results)
                if (!seen.Add(team.Id)) team.Shadowed = true;

            return results;
        }

        public AgentsStatePayload GetState()
        {
            var roles = ListRoles();
            var teams = ListTeams(roles);
            var diagnostics = new List<string>();

            JObject Pictures(string? file)
            {
                try { return AgentAvatars.Read(file); }
                catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
                {
                    diagnostics.Add(PompLanguage.Pick("사진을 읽을 수 없어요: ", "Could not load avatars: ") + ex.Message);
                    return new JObject();
                }
            }
            var projectAvatars = Pictures(ProjectAvatarsFile);
            var userAvatars = Pictures(UserAvatarsFile);
            void Describe(AgentRole r)
            {
                if (!string.IsNullOrEmpty(r.Error))
                    diagnostics.Add(PompLanguage.Pick("역할 '{0}' 오류: {1}", "Role '{0}' error: {1}", r.Name, r.Error));
                r.Avatar = AgentAvatars.Summary((r.Scope == "project" ? projectAvatars : userAvatars)[r.Name] as JObject);
            }
            var presets = new List<ToolPreset>();
            try { presets = Presets.List(); }
            catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
            {
                diagnostics.Add(PompLanguage.Pick("도구 프리셋을 읽을 수 없어요: ", "Could not load tool presets: ") + ToolPresetStore.FileName);
            }
            void NamePreset(AgentRole role) => role.ToolsPreset = role.ToolsPresetId == null ? null : presets.Find(preset => preset.Id == role.ToolsPresetId)?.Name;
            foreach (var role in roles)
            {
                Describe(role);
                NamePreset(role);
                if (role.OtherScopes != null)
                    foreach (var file in role.OtherScopes) { Describe(file); NamePreset(file); }
            }
            foreach (var t in teams)
            {
                if (!string.IsNullOrEmpty(t.Error))
                {
                    diagnostics.Add(PompLanguage.Pick("팀 '{0}' 오류: {1}", "Team '{0}' error: {1}", t.Id, t.Error));
                }
                else if (t.Missing.Count > 0)
                {
                    diagnostics.Add(PompLanguage.Pick("팀 '{0}'에 누락된 구성원이 있어요: {1}", "Team '{0}' has missing members: {1}", t.Id, string.Join(", ", t.Missing)));
                }
            }

            var state = new AgentsStatePayload
            {
                Root = _workspaceRoot,
                Roles = roles.ToList(),
                Teams = teams.ToList(),
                ToolPresets = presets,
                Diagnostics = diagnostics,
                Main = new MainRoleState { Avatar = AgentAvatars.Summary(userAvatars[MainRoleState.Name] as JObject), Scope = MainInstructions().Effective()?.Scope },
            };
            // No count limit: every role and team is sent while the message fits the UI hub (StateBudget); the rest are counted, never silently dropped.
            AgentsStatePayload Without(bool roles, bool teams) => new AgentsStatePayload { Root = state.Root, Roles = roles ? state.Roles : new List<AgentRole>(), Teams = teams ? state.Teams : new List<AgentTeam>(), ToolPresets = state.ToolPresets, Diagnostics = state.Diagnostics, Main = state.Main };
            var rolesLeft = StateBudget.Fit(state.Roles, StateBudget.Bytes(new UiMessage(UiMessageTypes.AgentsState, Without(false, true))) + 2048);
            var teamsLeft = StateBudget.Fit(state.Teams, StateBudget.Bytes(new UiMessage(UiMessageTypes.AgentsState, Without(true, false))) + 2048);
            if (rolesLeft > 0) state.RolesHidden = rolesLeft;
            if (teamsLeft > 0) state.TeamsHidden = teamsLeft;
            return state;
        }

        /// <summary>
        /// Writes a role file. <paramref name="builtinDefinition"/> is the engine's own definition of the built-in role of that name
        /// (<see cref="BuiltinRoleForm"/>): a new file starts from it, so what the form does not show (its output schema, the roles it may
        /// call, its tool list) stays as the engine had it.
        /// </summary>
        public AgentRole SaveRole(string scope, JObject roleObj, string? expectedHash, string? builtinDefinition = null)
        {
            var fields = ValidateRoleContent(roleObj);
            var name = fields.Name;
            var dir = GetRoleDirectory(scope, forWrite: false);
            var targetFile = Path.Combine(dir, name + ".md");
            VerifyPathInsideScope(dir, targetFile);
            ProjectData.CheckDirectPath(targetFile);

            bool edit = !string.IsNullOrEmpty(expectedHash);
            string? baseText = null;
            string? presetId = null;
            if (edit)
            {
                if (!File.Exists(targetFile))
                    throw new FileConflictException(PompLanguage.Pick("새 파일에 expectedHash가 지정되었어요.", "expectedHash was given for a new file."));
                var current = ParseRoleFile(targetFile, scope, _workspaceRoot);
                if (current.Name != name || !string.Equals(current.Hash, expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new FileConflictException(PompLanguage.Pick("파일이 다른 프로세스에 의해 변경되었어요 (해시 불일치).", "File was modified by another process (hash mismatch)."));
                if (!current.Editable)
                    throw new InvalidOperationException(current.Note ?? current.Error ?? PompLanguage.Pick("이 역할 파일은 POMP에서 고칠 수 없어요.", "POMP cannot edit this role file."));
                baseText = File.ReadAllText(targetFile, Encoding.UTF8);
                // The form shows a link it cannot name (another user's preset, an unreadable file) as the role's own list: keeping that list keeps the link.
                if (fields.Tools == "custom" && !KnownPreset(current.ToolsPresetId)) presetId = current.ToolsPresetId;
            }
            else if (IsBundledRoleName(name)) baseText = builtinDefinition;

            if (fields.ToolsPreset != null)
            {
                var preset = Presets.Find(fields.ToolsPreset)
                    ?? throw new InvalidOperationException(PompLanguage.Pick("도구 프리셋을 찾을 수 없어요. 다시 고르세요.", "The tool preset was not found. Choose again."));
                presetId = preset.Id;
                fields.Tools = "custom";
                fields.CustomToolsArray = new JArray(preset.Tools);
            }
            string content = BuildRoleMarkdown(baseText, name, fields.Title, fields.Job, fields.Description, fields.Model, fields.ThinkingLevel, fields.Tools, fields.CustomToolsArray, presetId, fields.Instructions);
            var byteCount = Encoding.UTF8.GetByteCount(content);
            if (byteCount > MaxFileSizeRoleBytes)
            {
                throw new InvalidOperationException(PompLanguage.Pick("역할 파일이 너무 커요.", "Role file is too large."));
            }

            var bytes = Encoding.UTF8.GetBytes(content);
            if (edit) ToolResourceFiles.Replace(targetFile, bytes, expectedHash, MaxFileSizeRoleBytes);
            else
            {
                // A stale form or another tab can race the list. Check both scopes, including names declared in frontmatter.
                lock (ToolResourceFiles.Gate)
                {
                    if (File.Exists(targetFile) || RoleFiles().Any(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException(PompLanguage.Pick("'{0}' 이름의 역할이 이미 있어요.", "A role named '{0}' already exists.", name));
                    if (IsBundledRoleName(name))
                    {
                        // A removed name is free for an explicit file, but a stale built-in edit must not restore it.
                        var disabled = File.Exists(DisabledRoleMarker(DisabledRolesDirectory, name));
                        if (disabled && !string.IsNullOrWhiteSpace(builtinDefinition))
                            throw new InvalidOperationException(PompLanguage.Pick("역할을 찾을 수 없어요.", "The role was not found."));
                        if (!disabled && string.IsNullOrWhiteSpace(builtinDefinition))
                            throw new InvalidOperationException(PompLanguage.Pick("같은 이름의 내장 역할이 있어요. 해당 역할을 편집하세요.", "A built-in role already uses that name. Edit that role instead."));
                    }
                    ToolResourceFiles.WriteNew(targetFile, bytes);
                }
            }
            if (dir == ProjectRolesDirectory || CopiesBuiltins) RefreshEngineAgents();

            return ParseRoleFile(targetFile, scope, _workspaceRoot);
        }

        private ToolPresetStore Presets => new ToolPresetStore(_userHome);

        private bool KnownPreset(string? id)
        {
            try { return id != null && Presets.List().Any(preset => preset.Id == id); }
            catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex)) { return false; }
        }

        /// <summary>
        /// Saves a preset and gives its tools to every role that uses it (those of other projects follow when they are opened, <see cref="FollowPresets"/>).
        /// <paramref name="known"/> are the tools the caller could choose from: a tool the stored preset has beyond them (another project's MCP
        /// server, say) stays in it.
        /// </summary>
        internal void SaveToolPreset(string? name, IEnumerable<string> tools, ICollection<string> known, string? expectedHash)
        {
            var store = Presets;
            var preset = ToolPresetStore.CheckName(name);
            ToolPresetStore.RefuseBuiltin(preset);
            lock (ToolResourceFiles.Gate)
            {
                var presets = store.List();
                var index = ToolPresetStore.Expected(presets, preset, expectedHash);
                var list = tools.Concat(index < 0 ? Enumerable.Empty<string>() : presets[index].Tools.Where(tool => !known.Contains(tool)))
                    .Distinct(StringComparer.Ordinal).OrderBy(tool => tool, StringComparer.Ordinal).ToList();
                if (list.Count == 0 || !list.All(ToolPresetStore.IsToolName))
                    throw new InvalidOperationException(PompLanguage.Pick("도구를 하나 이상 켜세요.", "Turn on at least one tool."));
                var changes = index < 0 ? null : PresetRoleChanges(presets[index].Id, list);
                store.Save(preset, list, expectedHash);
                if (changes != null && WriteRoleChanges(changes) is { Count: > 0 } failed)
                    throw new InvalidOperationException(PompLanguage.Pick(
                        "프리셋은 저장했지만 역할 파일을 고치지 못했어요: {0}. 엔진을 다시 시작하면 반영돼요.",
                        "The preset was saved, but these role files could not be updated: {0}. They follow when the engine restarts.",
                        string.Join(", ", failed)));
            }
        }

        /// <summary>Removes a preset. The roles that use it keep their tools and only lose the link.</summary>
        internal void DeleteToolPreset(string? name, string? expectedHash)
        {
            var store = Presets;
            var preset = ToolPresetStore.CheckName(name);
            lock (ToolResourceFiles.Gate)
            {
                var presets = store.List();
                var changes = PresetRoleChanges(presets[ToolPresetStore.Expected(presets, preset, expectedHash ?? string.Empty)].Id, null);
                // The preset first: a refused delete keeps every link, while a link left in a role file that is in use names nothing and does nothing.
                store.Delete(preset, expectedHash);
                WriteRoleChanges(changes);
            }
        }

        /// <summary>The role files of one folder that link to a preset.</summary>
        private IEnumerable<(string File, AgentRole Role)> LinkedRoles(string scope)
        {
            var dir = GetRoleDirectory(scope, forWrite: false);
            if (!Directory.Exists(dir)) yield break;
            ProjectData.CheckDirectPath(dir);
            foreach (var file in Directory.EnumerateFiles(dir, "*.md").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                ProjectData.CheckDirectPath(file);
                var role = ParseRoleFile(file, scope, _workspaceRoot);
                if (role.ToolsPresetId != null) yield return (file, role);
            }
        }

        /// <summary>The linked role files of the user and of the open project.</summary>
        private IEnumerable<(string File, AgentRole Role)> LinkedRoles() =>
            _workspaceRoot == null ? LinkedRoles("user") : LinkedRoles("user").Concat(LinkedRoles("project"));

        /// <summary>The new text of every role file that uses the preset. Refuses before anything is written when one of them cannot be rewritten.</summary>
        private List<(string File, AgentRole Role, byte[] Bytes)> PresetRoleChanges(string presetId, IReadOnlyList<string>? tools)
        {
            var changes = new List<(string, AgentRole, byte[])>();
            foreach (var (file, role) in LinkedRoles())
            {
                if (role.ToolsPresetId != presetId) continue;
                var bytes = role.Editable ? Encoding.UTF8.GetBytes(RelinkTools(Encoding.UTF8.GetString(File.ReadAllBytes(file)), tools)) : null;
                if (bytes == null || bytes.Length > MaxFileSizeRoleBytes)
                    throw new InvalidOperationException(PompLanguage.Pick(
                        "'{0}' 역할 파일을 고칠 수 없어 프리셋을 바꾸지 않았어요.",
                        "The role file of '{0}' cannot be rewritten, so the preset was not changed.",
                        role.Title));
                changes.Add((file, role, bytes));
            }
            return changes;
        }

        /// <summary>
        /// A preset may have changed while another project was open or while a role file was in use: the roles take its tools before the engine
        /// reads them.
        /// </summary>
        private void FollowPresets()
        {
            try
            {
                lock (ToolResourceFiles.Gate)
                {
                    var presets = Presets.List();
                    if (presets.Count == 0) return;
                    foreach (var (file, role) in LinkedRoles().ToList())
                    {
                        var preset = presets.Find(item => item.Id == role.ToolsPresetId);
                        if (preset == null || !role.Editable) continue;
                        var text = Encoding.UTF8.GetString(File.ReadAllBytes(file));
                        var followed = RelinkTools(text, preset.Tools);
                        if (followed == text) continue;
                        try { ToolResourceFiles.Replace(file, Encoding.UTF8.GetBytes(followed), role.Hash, MaxFileSizeRoleBytes); }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException) { } // Still in use. The other roles follow.
                    }
                }
            }
            // The roles keep the tools they have; the next start tries again.
            catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex) || ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException) { }
        }

        /// <summary>Returns the titles of the roles whose file could not be written.</summary>
        private List<string> WriteRoleChanges(List<(string File, AgentRole Role, byte[] Bytes)> changes)
        {
            var failed = new List<string>();
            foreach (var (file, role, bytes) in changes)
            {
                try { ToolResourceFiles.Replace(file, bytes, role.Hash, MaxFileSizeRoleBytes); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException) { failed.Add(role.Title); }
            }
            if (changes.Count > failed.Count) RefreshEngineAgents();
            return failed;
        }

        /// <summary>Rewrites only the tool lines of an editable role file (<see cref="UnsupportedFrontmatter"/>: each is one line); null tools drop the link.</summary>
        private static string RelinkTools(string text, IReadOnlyList<string>? tools)
        {
            var lines = text.Split('\n').ToList();
            for (var index = 1; index < lines.Count && !lines[index].StartsWith("---", StringComparison.Ordinal); index++)
            {
                var line = lines[index];
                var colon = line.IndexOf(':');
                if (colon <= 0 || IsContinuation(line)) continue;
                var key = line.Substring(0, colon).Trim();
                var end = line.EndsWith("\r", StringComparison.Ordinal) ? "\r" : string.Empty;
                if (tools == null)
                {
                    if (string.Equals(key, ToolsPresetKey, StringComparison.OrdinalIgnoreCase)) lines.RemoveAt(index--);
                }
                else if (string.Equals(key, "tools", StringComparison.OrdinalIgnoreCase))
                    lines[index] = "tools: " + new JArray(tools).ToString(Formatting.None) + end;
            }
            return string.Join("\n", lines);
        }

        internal void RequireActiveBuiltin(string name)
        {
            ValidateRoleName(name);
            if (!ListRoles().Any(r => r.Name == name && r.Scope == "bundled" && !r.Shadowed))
                throw new InvalidOperationException(PompLanguage.Pick("역할을 찾을 수 없어요.", "The role was not found."));
        }

        public void DeleteRole(string scope, string name, string? expectedHash)
        {
            if (string.Equals(scope, "bundled", StringComparison.OrdinalIgnoreCase))
            {
                lock (ToolResourceFiles.Gate)
                {
                    RequireActiveBuiltin(name);
                    if (!string.IsNullOrEmpty(expectedHash))
                        throw new FileConflictException(PompLanguage.Pick("내장 역할에는 expectedHash를 지정할 수 없어요.", "A built-in role has no expectedHash."));
                    var directory = DisabledRolesDirectory;
                    var marker = DisabledRoleMarker(directory, name);
                    VerifyPathInsideScope(directory, marker);
                    ToolResourceFiles.WriteNew(marker, Array.Empty<byte>());
                }
                if (CopiesBuiltins) RefreshEngineAgents();
                return;
            }

            ValidateRoleName(name);
            var dir = GetRoleDirectory(scope, forWrite: true);
            var targetFile = Path.Combine(dir, name + ".md");
            VerifyPathInsideScope(dir, targetFile);
            ProjectData.CheckDirectPath(targetFile);

            if (!File.Exists(targetFile))
            {
                throw new FileNotFoundException(PompLanguage.Pick("삭제할 역할 파일을 찾을 수 없어요.", "Role file to delete was not found."), targetFile);
            }

            if (string.IsNullOrEmpty(expectedHash))
            {
                throw new FileConflictException(PompLanguage.Pick("expectedHash가 없어요.", "expectedHash is missing."));
            }

            var currentHash = ComputeFileHash(targetFile);
            if (!string.Equals(currentHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new FileConflictException(PompLanguage.Pick("파일이 다른 프로세스에 의해 변경되었어요 (해시 불일치).", "File was modified by another process (hash mismatch)."));
            }

            File.Delete(targetFile);
            if (dir == ProjectRolesDirectory || CopiesBuiltins) RefreshEngineAgents();
        }

        public AgentTeam SaveTeam(string scope, JObject teamObj, string? expectedHash)
        {
            var fields = ValidateTeamContent(teamObj);
            var id = fields.Id;
            var dir = GetTeamDirectory(scope, forWrite: true);

            var targetFile = Path.Combine(dir, id + ".json");
            VerifyPathInsideScope(dir, targetFile);
            ProjectData.CheckDirectPath(dir);
            if (File.Exists(targetFile))
            {
                ProjectData.CheckDirectPath(targetFile);
            }

            bool exists = File.Exists(targetFile);
            if (exists)
            {
                if (string.IsNullOrEmpty(expectedHash))
                {
                    throw new FileConflictException(PompLanguage.Pick("expectedHash가 없어요.", "expectedHash is missing."));
                }
                var bytes = ToolResourceFiles.Read(targetFile, MaxFileSizeTeamBytes);
                ParseSavedTeam(bytes, id);
                if (!string.Equals(ComputeSha256(bytes), expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new FileConflictException(PompLanguage.Pick("파일이 다른 프로세스에 의해 변경되었어요 (해시 불일치).", "File was modified by another process (hash mismatch)."));
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(expectedHash))
                {
                    throw new FileConflictException(PompLanguage.Pick("새 파일에 expectedHash가 지정되었어요.", "expectedHash was given for a new file."));
                }
            }

            var doc = new JObject
            {
                ["id"] = id,
                ["title"] = DefaultTeamText(id, fields.Title, store: true),
                ["goal"] = DefaultTeamText(id, fields.Goal, store: true),
                ["members"] = new JArray(fields.Members),
                ["mode"] = fields.Mode,
                ["instructions"] = fields.Instructions,
                ["membersOnly"] = fields.MembersOnly
            };
            if (fields.Isolation) doc["isolation"] = true;
            if (fields.MentionOnlyMembers.Count > 0) doc["mentionOnlyMembers"] = new JArray(fields.MentionOnlyMembers);

            var json = doc.ToString(Formatting.Indented);
            var byteCount = Encoding.UTF8.GetByteCount(json);
            if (byteCount > MaxFileSizeTeamBytes)
            {
                throw new InvalidOperationException(PompLanguage.Pick("팀 파일이 너무 커요.", "Team file is too large."));
            }

            LocalStoreJson.Write(targetFile, json, MaxFileSizeTeamBytes, exists ? expectedHash!.ToLowerInvariant() : null);

            return ReadTeamFile(targetFile, scope);
        }

        public void DeleteTeam(string scope, string id, string? expectedHash)
        {
            ValidateTeamId(id);
            var dir = GetTeamDirectory(scope, forWrite: true);
            var targetFile = Path.Combine(dir, id + ".json");
            VerifyPathInsideScope(dir, targetFile);
            ProjectData.CheckDirectPath(targetFile);

            if (!File.Exists(targetFile))
            {
                throw new FileNotFoundException(PompLanguage.Pick("삭제할 팀 파일을 찾을 수 없어요.", "Team file to delete was not found."), targetFile);
            }

            if (string.IsNullOrEmpty(expectedHash))
            {
                throw new FileConflictException(PompLanguage.Pick("expectedHash가 없어요.", "expectedHash is missing."));
            }

            var currentHash = ComputeFileHash(targetFile);
            if (!string.Equals(currentHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new FileConflictException(PompLanguage.Pick("파일이 다른 프로세스에 의해 변경되었어요 (해시 불일치).", "File was modified by another process (hash mismatch)."));
            }

            File.Delete(targetFile);
        }

        /// <summary>The engine's copy holds built-in roles, so user roles and disable markers change it too.</summary>
        private bool CopiesBuiltins => _workspaceRoot != null && EnginePackages.ContainsKey(_workspaceRoot);

        /// <summary>
        /// The engine's copy of the project roles: <c>.pomp/local/engine-plugin/agents</c>, given to omp as a plugin folder (<c>--plugin-dir</c>).
        /// omp would load skills and commands too from a plugin folder, so it never gets <c>.pomp</c> itself: only the role files, direct and
        /// bounded like the roster reads them, are copied, and copies whose role is gone are removed. With the omp-side package under
        /// <paramref name="extensionDirectory"/> (remembered for the workspace's later refreshes), POMP's built-in roles are copied too,
        /// each unless a user or project role or a <c>.disabled/&lt;name&gt;.off</c> marker takes its name (a project file that only has
        /// its file name moves the built-in copy to <c>pomp-builtin-&lt;name&gt;.md</c>). Returns the plugin folder, or null without a workspace.
        /// </summary>
        internal string? SyncEngineAgents(string? extensionDirectory = null)
        {
            if (_workspaceRoot == null || ProjectRolesDirectory == null) return null;
            FollowPresets();
            lock (EngineCopyLocks.GetOrAdd(_workspaceRoot, _ => new object()))
                return CopyEngineAgents(_workspaceRoot, ProjectRolesDirectory, extensionDirectory);
        }

        private string CopyEngineAgents(string workspaceRoot, string projectRoles, string? extensionDirectory)
        {
            var plugin = ProjectData.Folder(workspaceRoot, "engine-plugin");
            var agents = Path.Combine(plugin, "agents");
            ProjectData.CheckDirectPath(plugin);
            Directory.CreateDirectory(plugin);
            // omp loads skills, commands, hooks and more from a plugin folder: anything but the role copies (a repository could commit
            // some there) is removed before omp gets the folder.
            foreach (var entry in Directory.EnumerateFileSystemEntries(plugin).ToList())
                if (!string.Equals(Path.GetFileName(entry), "agents", StringComparison.OrdinalIgnoreCase) || (File.GetAttributes(entry) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory) RemoveEntry(entry);
            Directory.CreateDirectory(agents);
            foreach (var entry in Directory.EnumerateDirectories(agents).ToList()) RemoveEntry(entry);
            var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // The role names the user's and the project's files define, also files kept from the engine: a built-in never stands in for one.
            var takenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Take(string file, string? text)
            {
                ParseFrontmatterLines(FrontmatterOf(text) ?? string.Empty).TryGetValue("name", out var declared);
                takenNames.Add(string.IsNullOrWhiteSpace(declared) ? Path.GetFileNameWithoutExtension(file) : declared!);
            }
            void Copy(string fileName, string text)
            {
                var copy = Path.Combine(agents, fileName);
                wanted.Add(fileName);
                // The entry itself: File.Exists is false for a link whose target is gone.
                try { if ((File.GetAttributes(copy) & FileAttributes.ReparsePoint) != 0) RemoveEntry(copy); }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                if (!File.Exists(copy) || File.ReadAllText(copy) != text) AtomicFile.WriteAllText(copy, text);
            }
            if (Directory.Exists(projectRoles))
            {
                ProjectData.CheckDirectPath(projectRoles);
                foreach (var file in Directory.EnumerateFiles(projectRoles, "*.md").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    var info = new FileInfo(file);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > MaxFileSizeRoleBytes) continue;
                    var text = File.ReadAllText(file);
                    Take(file, text);
                    // Antigravity roles are run by POMP (delegation, teams): omp must not resolve one as a native model or fallback.
                    if ((text.IndexOf("antigravity", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("google-gemini-cli", StringComparison.OrdinalIgnoreCase) >= 0) &&
                        FrontmatterList(FrontmatterOf(text), "model").Any(IsAntigravitySelector)) continue;
                    Copy(info.Name, text);
                }
            }
            var package = OmpExtensionArguments.FindPackageDirectory(extensionDirectory);
            if (package == null) EnginePackages.TryGetValue(workspaceRoot, out package);
            if (package != null)
            {
                // A linked or unreadable folder is skipped: it must not cost the engine the project's and the built-in roles.
                try
                {
                    if (Directory.Exists(UserRolesDirectory))
                    {
                        ProjectData.CheckDirectPath(UserRolesDirectory);
                        // omp reads these itself, so only their names matter; one in use right now counts under its file name.
                        foreach (var file in Directory.EnumerateFiles(UserRolesDirectory, "*.md"))
                        {
                            string? text = null;
                            try
                            {
                                // A link is not read through: like an unreadable file it counts under its file name.
                                var info = new FileInfo(file);
                                if ((info.Attributes & FileAttributes.ReparsePoint) == 0 && info.Length <= MaxFileSizeRoleBytes) text = File.ReadAllText(file);
                            }
                            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
                            Take(file, text);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
                var hasMarkers = false;
                try
                {
                    ProjectData.CheckDirectPath(DisabledRolesDirectory);
                    hasMarkers = Directory.Exists(DisabledRolesDirectory);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
                foreach (var name in PompRoleNames)
                {
                    var fileName = name + ".md";
                    if (takenNames.Contains(name) || (hasMarkers && File.Exists(DisabledRoleMarker(DisabledRolesDirectory, name)))) continue;
                    var source = Path.Combine(package, "builtin-roles", fileName);
                    if (!File.Exists(source)) continue;
                    // A project file of this name defines another role: both reach the engine.
                    for (var n = 1; wanted.Contains(fileName); n++) fileName = "pomp-builtin-" + name + (n == 1 ? "" : "-" + n) + ".md";
                    Copy(fileName, File.ReadAllText(source));
                }
            }
            foreach (var stale in Directory.EnumerateFiles(agents).Where(f => !wanted.Contains(Path.GetFileName(f)) || (File.GetAttributes(f) & FileAttributes.ReparsePoint) != 0).ToList()) RemoveEntry(stale);
            if (package != null) EnginePackages[workspaceRoot] = package;
            return plugin;
        }

        /// <summary>Deletes a file or a folder tree; a link (file or folder) is removed itself, never what it points to.</summary>
        private static void RemoveEntry(string path)
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) == 0)
            {
                if ((attributes & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) == FileAttributes.ReadOnly) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                File.Delete(path);
                return;
            }
            if ((attributes & FileAttributes.ReparsePoint) == 0)
                foreach (var child in Directory.EnumerateFileSystemEntries(path).ToList()) RemoveEntry(child);
            Directory.Delete(path, false);
        }

        /// <summary>A saved or deleted project role reaches the engine's copy right away (omp reads its agents again before each task).</summary>
        private void RefreshEngineAgents()
        {
            try { SyncEngineAgents(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private string GetRoleDirectory(string scope, bool forWrite)
        {
            if (string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase))
            {
                if (ProjectRolesDirectory == null)
                {
                    throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 열려 있지 않아 프로젝트 역할을 저장할 수 없어요.", "Cannot access project roles without an active workspace."));
                }
                if (forWrite && !Directory.Exists(ProjectRolesDirectory))
                {
                    ProjectData.CheckDirectPath(ProjectRolesDirectory);
                    Directory.CreateDirectory(ProjectRolesDirectory);
                }
                return ProjectRolesDirectory;
            }
            if (string.Equals(scope, "user", StringComparison.OrdinalIgnoreCase))
            {
                if (forWrite && !Directory.Exists(UserRolesDirectory))
                {
                    ProjectData.CheckDirectPath(UserRolesDirectory);
                    Directory.CreateDirectory(UserRolesDirectory);
                }
                return UserRolesDirectory;
            }
            throw new ArgumentException(PompLanguage.Pick("알 수 없는 범위예요: '{0}'", "Unknown scope: '{0}'", scope), nameof(scope));
        }

        private string GetTeamDirectory(string scope, bool forWrite)
        {
            if (string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase))
            {
                if (ProjectTeamsDirectory == null)
                {
                    throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 열려 있지 않아 프로젝트 팀을 저장할 수 없어요.", "Cannot access project teams without an active workspace."));
                }
                if (forWrite && !Directory.Exists(ProjectTeamsDirectory))
                {
                    ProjectData.CheckDirectPath(ProjectTeamsDirectory);
                    Directory.CreateDirectory(ProjectTeamsDirectory);
                }
                return ProjectTeamsDirectory;
            }
            if (string.Equals(scope, "user", StringComparison.OrdinalIgnoreCase))
            {
                if (forWrite && !Directory.Exists(UserTeamsDirectory))
                {
                    ProjectData.CheckDirectPath(UserTeamsDirectory);
                    Directory.CreateDirectory(UserTeamsDirectory);
                }
                return UserTeamsDirectory;
            }
            throw new ArgumentException(PompLanguage.Pick("알 수 없는 범위예요: '{0}'", "Unknown scope: '{0}'", scope), nameof(scope));
        }

        /// <summary>The name shape omp agents and POMP roles share (bundled names included).</summary>
        public static bool IsValidName(string name) => ValidNameRegex.IsMatch(name);

        /// <summary>Validated role fields without touching the file system (docs/architecture.md §8.13 shares SaveRole's rules).</summary>
        internal sealed class ValidatedRole
        {
            public string Name { get; set; } = string.Empty;
            public string? Title { get; set; }
            public string? Job { get; set; }
            public string Description { get; set; } = string.Empty;
            public string Instructions { get; set; } = string.Empty;
            public string? Model { get; set; }
            public string? ThinkingLevel { get; set; }
            public string Tools { get; set; } = "all";
            public JArray? CustomToolsArray { get; set; }
            public string? ToolsPreset { get; set; }
        }

        /// <summary>Validated team fields without touching the file system (docs/architecture.md §8.13 shares SaveTeam's rules).</summary>
        internal sealed class ValidatedTeam
        {
            public string Id { get; set; } = string.Empty;
            public string Title { get; set; } = string.Empty;
            public string Goal { get; set; } = string.Empty;
            public List<string> Members { get; set; } = new List<string>();
            public List<string> MentionOnlyMembers { get; set; } = new List<string>();
            public string Mode { get; set; } = "lead";
            public string Instructions { get; set; } = string.Empty;
            public bool MembersOnly { get; set; } = true;
            public bool Isolation { get; set; }
        }

        /// <summary>Same checks SaveRole applies to the object's fields: name, lengths, model, thinking level and tools.</summary>
        internal static ValidatedRole ValidateRoleContent(JObject roleObj)
        {
            if (roleObj == null) throw new ArgumentNullException(nameof(roleObj));
            var name = ((string?)roleObj["name"])?.Trim() ?? string.Empty;
            ValidateRoleName(name);

            var title = ((string?)roleObj["title"] ?? (string?)roleObj["pomp-title"])?.Trim();
            if (title != null && title.Length > 40)
            {
                throw new InvalidOperationException(PompLanguage.Pick("역할 제목이 너무 길어요.", "Role title is too long."));
            }

            var job = ((string?)roleObj["job"] ?? (string?)roleObj["pomp-job"])?.Trim();
            if (job != null && job.Length > 80)
            {
                throw new InvalidOperationException(PompLanguage.Pick("역할 작업이 너무 길어요.", "Role job is too long."));
            }

            var description = ((string?)roleObj["description"])?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(description))
            {
                throw new InvalidOperationException(PompLanguage.Pick("역할 설명(description)이 비어 있어요.", "Role description is empty."));
            }
            if (description.Length > 1000)
            {
                throw new InvalidOperationException(PompLanguage.Pick("역할 설명이 너무 길어요.", "Role description is too long."));
            }

            var instructions = (string?)roleObj["instructions"] ?? string.Empty;
            if (instructions.Length > 24000)
            {
                throw new InvalidOperationException(PompLanguage.Pick("역할 지시 본문이 너무 길어요.", "Role instructions are too long."));
            }

            var model = ((string?)roleObj["model"])?.Trim();
            if (model != null && (model.Length > 200 || model.Any(char.IsControl)))
                throw new InvalidOperationException(PompLanguage.Pick("모델 이름이 올바르지 않아요.", "The model name is not valid."));
            var thinkingLevel = ((string?)roleObj["thinkingLevel"] ?? (string?)roleObj["thinking-level"] ?? (string?)roleObj["thinking"])?.Trim();
            if (!string.IsNullOrEmpty(thinkingLevel) && Array.IndexOf(new[] { "auto", "off", "minimal", "low", "medium", "high", "xhigh", "max" }, thinkingLevel) < 0)
                throw new InvalidOperationException(PompLanguage.Pick("추론 단계가 올바르지 않아요.", "The thinking level is not valid."));

            var tools = ((string?)roleObj["tools"])?.Trim() ?? "all";
            JArray? customToolsArray = roleObj["tools"] as JArray;

            return new ValidatedRole
            {
                Name = name,
                Title = title,
                Job = job,
                Description = description,
                Instructions = instructions,
                Model = model,
                ThinkingLevel = thinkingLevel,
                Tools = tools,
                CustomToolsArray = customToolsArray,
                ToolsPreset = roleObj["toolsPreset"] is JValue { Value: string preset } ? ToolPresetStore.CheckName(preset) : null
            };
        }

        /// <summary>Same checks SaveTeam applies to the object's fields: id, lengths, members, mode, flags.</summary>
        internal static ValidatedTeam ValidateTeamContent(JObject teamObj)
        {
            if (teamObj == null) throw new ArgumentNullException(nameof(teamObj));
            var id = ((string?)teamObj["id"])?.Trim() ?? string.Empty;
            ValidateTeamId(id);

            var title = ((string?)teamObj["title"])?.Trim() ?? string.Empty;
            if (title.Length > 40)
            {
                throw new InvalidOperationException(PompLanguage.Pick("팀 제목이 너무 길어요.", "Team title is too long."));
            }

            var goal = ((string?)teamObj["goal"])?.Trim() ?? string.Empty;
            if (goal.Length > 400)
            {
                throw new InvalidOperationException(PompLanguage.Pick("팀 목표가 너무 길어요.", "Team goal is too long."));
            }

            var instructions = (string?)teamObj["instructions"] ?? string.Empty;
            if (instructions.Length > 8000)
            {
                throw new InvalidOperationException(PompLanguage.Pick("팀 공통 지시가 너무 길어요.", "Team instructions are too long."));
            }

            var membersArray = teamObj["members"] as JArray;
            if (membersArray == null || membersArray.Count < 2)
            {
                throw new InvalidOperationException(PompLanguage.Pick("팀 구성원이 너무 적어요.", "Too few team members."));
            }

            var members = new List<string>(membersArray.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in membersArray)
            {
                var memberName = (string?)m;
                if (string.IsNullOrWhiteSpace(memberName))
                {
                    throw new InvalidOperationException(PompLanguage.Pick("유효하지 않은 구성원 이름이 포함되어 있어요.", "Invalid member name in team."));
                }
                memberName = memberName!.Trim();
                if (!ValidNameRegex.IsMatch(memberName))
                {
                    throw new InvalidOperationException(PompLanguage.Pick("구성원 이름 '{0}'이(가) 형식에 맞지 않아요.", "Member name '{0}' is invalid.", memberName));
                }
                if (!seen.Add(memberName))
                {
                    throw new InvalidOperationException(PompLanguage.Pick("팀 구성원에 중복된 이름 '{0}'이(가) 있어요.", "Duplicate member name '{0}' in team.", memberName));
                }
                members.Add(memberName);
            }

            var mode = ((string?)teamObj["mode"])?.Trim()?.ToLowerInvariant() ?? "lead";
            if (mode != "lead" && mode != "parallel" && mode != "pipeline")
            {
                mode = "lead";
            }

            if (teamObj["membersOnly"]?.Type is not (null or JTokenType.Null or JTokenType.Boolean))
                throw new InvalidOperationException(PompLanguage.Pick("팀원 전용 설정 형식이 올바르지 않아요.", "The members-only setting is invalid."));
            var membersOnly = teamObj["membersOnly"] == null || teamObj["membersOnly"]!.Type == JTokenType.Null || (bool)teamObj["membersOnly"]!;
            if (teamObj["isolation"] != null && teamObj["isolation"]!.Type != JTokenType.Null && teamObj["isolation"]!.Type != JTokenType.Boolean)
            {
                throw new InvalidOperationException(PompLanguage.Pick("격리 설정 형식이 올바르지 않아요.", "Isolation setting is invalid."));
            }
            var isolation = teamObj["isolation"]?.Type == JTokenType.Boolean && (bool)teamObj["isolation"]!;
            var mentionOnlyMembers = ParseMentionOnlyMembers(teamObj["mentionOnlyMembers"], members);

            return new ValidatedTeam
            {
                Id = id,
                Title = title,
                Goal = goal,
                Members = members,
                MentionOnlyMembers = mentionOnlyMembers,
                Mode = mode,
                Instructions = instructions,
                MembersOnly = membersOnly,
                Isolation = isolation
            };
        }

        private static readonly Regex StructuredAgentMentionRegex = new Regex(@"@\[agent:([a-z0-9-]{2,40})\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex StrippedTagBlocksRegex = new Regex(
            @"<(pomp_file_reference|pomp_code_reference|vs_context|pomp_knowledge|pomp_request_files|team_knowledge|pomp_read_only)\b[^>]*>[\s\S]*?</\1>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static List<string> ParseMentionOnlyMembers(JToken? token, IReadOnlyList<string> members)
        {
            if (token == null || token.Type == JTokenType.Null) return new List<string>();
            if (token is not JArray arr)
            {
                throw new InvalidOperationException(PompLanguage.Pick("@태그 응답 설정 형식이 올바르지 않아요.", "The mention-only members setting is invalid."));
            }

            var canonical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var member in members)
            {
                if (!canonical.ContainsKey(member)) canonical[member] = member;
            }

            var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in arr)
            {
                if (item.Type != JTokenType.String)
                {
                    throw new InvalidOperationException(PompLanguage.Pick("@태그 응답 설정에 잘못된 구성원 항목이 있어요.", "Invalid member entry in mention-only members."));
                }
                var name = ((string?)item)?.Trim();
                if (string.IsNullOrEmpty(name))
                {
                    throw new InvalidOperationException(PompLanguage.Pick("@태그 응답 설정에 비어 있는 구성원 이름이 있어요.", "Empty member name in mention-only members."));
                }
                if (!canonical.TryGetValue(name!, out var resolved))
                {
                    throw new InvalidOperationException(PompLanguage.Pick("@태그 응답 설정의 '{0}'은(는) 팀 구성원이 아니에요.", "Mention-only member '{0}' is not in the team.", name));
                }
                selected.Add(resolved);
            }

            var ordered = new List<string>(selected.Count);
            foreach (var member in members)
            {
                if (selected.Contains(member)) ordered.Add(member);
            }
            return ordered;
        }

        /// <summary>Returns the team members that should reply to <paramref name="userMessage"/> according to each member's mention-only setting.</summary>
        public static List<string> ResolveActiveTeamMembers(AgentTeam team, string? userMessage, IReadOnlyList<AgentRole>? roles = null)
        {
            if (team == null) throw new ArgumentNullException(nameof(team));
            if (team.MentionOnlyMembers == null || team.MentionOnlyMembers.Count == 0)
            {
                return new List<string>(team.Members);
            }

            var mentionOnly = new HashSet<string>(team.MentionOnlyMembers, StringComparer.OrdinalIgnoreCase);
            var text = string.IsNullOrEmpty(userMessage) ? string.Empty : StrippedTagBlocksRegex.Replace(userMessage!, " ");
            var mentioned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Match m in StructuredAgentMentionRegex.Matches(text))
            {
                mentioned.Add(m.Groups[1].Value);
            }

            var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (roles != null)
            {
                foreach (var role in roles)
                {
                    if (!role.Shadowed && string.IsNullOrEmpty(role.Error) && !string.IsNullOrWhiteSpace(role.Title) && !titles.ContainsKey(role.Name))
                    {
                        titles[role.Name] = role.Title.Trim();
                    }
                }
            }

            foreach (var member in team.Members)
            {
                if (!mentionOnly.Contains(member) || mentioned.Contains(member)) continue;
                if (ContainsPlainMention(text, member))
                {
                    mentioned.Add(member);
                    continue;
                }
                if (titles.TryGetValue(member, out var title) && !string.Equals(title, member, StringComparison.OrdinalIgnoreCase) && ContainsPlainMention(text, title))
                {
                    mentioned.Add(member);
                }
            }

            var active = new List<string>(team.Members.Count);
            foreach (var member in team.Members)
            {
                if (!mentionOnly.Contains(member) || mentioned.Contains(member))
                {
                    active.Add(member);
                }
            }
            return active;
        }

        private static bool ContainsPlainMention(string text, string handle)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(handle)) return false;
            int idx = 0;
            while ((idx = text.IndexOf('@', idx)) >= 0)
            {
                int start = idx + 1;
                if (start + handle.Length <= text.Length &&
                    string.Compare(text, start, handle, 0, handle.Length, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    bool leftOk = idx == 0 || !IsLeftMentionChar(text[idx - 1]);
                    int end = start + handle.Length;
                    bool rightOk = end == text.Length || !IsRightMentionChar(text[end], handle[handle.Length - 1]);
                    if (leftOk && rightOk) return true;
                }
                idx = start;
            }
            return false;
        }

        private static bool IsLeftMentionChar(char c) =>
            (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-';

        private static bool IsRightMentionChar(char next, char lastOfHandle)
        {
            if ((next >= 'a' && next <= 'z') || (next >= 'A' && next <= 'Z') || (next >= '0' && next <= '9') || next == '_' || next == '-') return true;
            // If handle ends with non-ASCII (e.g. Korean title), allow spaces/punctuation, not another word letter right next to it unless ASCII slug.
            return lastOfHandle > 0x7F && char.IsLetterOrDigit(next) && !IsKoreanParticleStart(next);
        }

        private static bool IsKoreanParticleStart(char c) =>
            c is '은' or '는' or '이' or '가' or '을' or '를' or '에' or '한' or '께' or '야' or '아' or '님' or '와' or '과' or '도' or '만' or '로' or '으';

        /// <summary>Target role file for template import: path rules only, the file must already exist for preview comparison.</summary>
        internal string ExistingRoleFile(string scope, string name)
        {
            ValidateRoleName(name);
            var dir = GetRoleDirectory(scope, forWrite: false);
            var path = Path.Combine(dir, name + ".md");
            VerifyPathInsideScope(dir, path);
            return path;
        }

        /// <summary>Target team file for template import: path rules only, the file must already exist for preview comparison.</summary>
        internal string ExistingTeamFile(string scope, string id)
        {
            ValidateTeamId(id);
            var dir = GetTeamDirectory(scope, forWrite: false);
            var path = Path.Combine(dir, id + ".json");
            VerifyPathInsideScope(dir, path);
            return path;
        }

        /// <summary>
        /// The role file the VS editor should open for a project/user role the in-page form cannot edit.
        /// Validates the name with the roster's own rules, builds the path from the scope directory, and refuses reserved names and
        /// missing files (a built-in role has a file only once it was edited: the file of its name replaces it).
        /// </summary>
        public string FileOf(string scope, string name)
        {
            var trimmed = (name ?? "").Trim();
            ValidateRoleName(trimmed);
            var dir = GetRoleDirectory(scope, forWrite: false);
            var path = Path.Combine(dir, trimmed + ".md");
            VerifyPathInsideScope(dir, path);
            ProjectData.CheckDirectPath(path);
            if (!File.Exists(path))
                throw new FileNotFoundException(PompLanguage.Pick("역할 파일을 찾을 수 없어요.", "Role file was not found."), path);
            return path;
        }

        /// <summary>Parsed role used for template import: 'same' means every field matches, not the bytes.</summary>
        internal AgentRole ReadRoleFile(string filePath, string scope) => ParseRoleFile(filePath, scope, _workspaceRoot);

        internal AgentTeam ReadTeamFile(string filePath, string scope) =>
            ParseTeamFile(filePath, scope, _workspaceRoot, KnownRoleNames());

        /// <summary>Bundled role names (docs/architecture.md §8.13): templates reference them by name only, never carry them.</summary>
        internal static bool IsBundledRoleName(string name) =>
            BundledRoles.Any(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));

        /// <summary>Whether the local lists resolve this name anywhere (docs/architecture.md §8.13 'existing').</summary>
        internal bool HasUsableRole(string name) =>
            ListRoles().Any(r => string.IsNullOrEmpty(r.Error) && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));

        public static void ValidateRoleName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException(PompLanguage.Pick("역할 이름이 비어 있어요.", "Role name is empty."), nameof(name));
            }
            if (!ValidNameRegex.IsMatch(name))
            {
                throw new ArgumentException(PompLanguage.Pick("역할 이름 형식이 올바르지 않아요.", "Role name is invalid."), nameof(name));
            }
            if (ProhibitedRoleNames.Contains(name))
            {
                throw new ArgumentException(PompLanguage.Pick("'{0}'은(는) 예약된 이름이라 역할 이름으로 쓸 수 없어요.", "'{0}' is a reserved name and cannot be used as a role name.", name), nameof(name));
            }
        }

        public static void ValidateTeamId(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new ArgumentException(PompLanguage.Pick("팀 ID가 비어 있어요.", "Team ID is empty."), nameof(id));
            }
            if (!ValidNameRegex.IsMatch(id))
            {
                throw new ArgumentException(PompLanguage.Pick("팀 ID 형식이 올바르지 않아요.", "Team ID is invalid."), nameof(id));
            }
            if (ProhibitedTeamIds.Contains(id))
            {
                throw new ArgumentException(PompLanguage.Pick("'{0}'은(는) 예약된 이름이라 팀 ID로 쓸 수 없어요.", "'{0}' is a reserved ID and cannot be used as a team ID.", id), nameof(id));
            }
        }

        private static void VerifyPathInsideScope(string scopeDir, string filePath)
        {
            var fullScope = Path.GetFullPath(scopeDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullFile = Path.GetFullPath(filePath);
            var prefix = fullScope + Path.DirectorySeparatorChar;
            if (!fullFile.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(PompLanguage.Pick("지정된 경로가 대상 범위 폴더를 벗어납니다.", "Target file is outside the scope directory."));
            }
        }

        private List<AgentRole> LoadRolesFromDirectory(string dir, string scope, string? workspaceRoot)
        {
            var list = new List<AgentRole>();
            try
            {
                ProjectData.CheckDirectPath(dir);
                foreach (var file in Directory.EnumerateFiles(dir, "*.md").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        ProjectData.CheckDirectPath(file);
                        list.Add(ParseRoleFile(file, scope, workspaceRoot));
                    }
                    catch (Exception ex)
                    {
                        var name = Path.GetFileNameWithoutExtension(file);
                        list.Add(new AgentRole
                        {
                            Name = name,
                            Title = name,
                            Scope = scope,
                            File = FormatDisplayPath(file, workspaceRoot),
                            Editable = false,
                            Error = ex.Message
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                // Unreadable directory
                list.Add(new AgentRole
                {
                    Name = scope,
                    Title = scope,
                    Scope = scope,
                    Editable = false,
                    Error = PompLanguage.Pick("역할 디렉터리를 읽을 수 없어요: {0}", "Cannot read roles directory: {0}", ex.Message)
                });
            }
            return list;
        }

        private List<AgentTeam> LoadTeamsFromDirectory(string dir, string scope, string? workspaceRoot, HashSet<string> knownRoleNames)
        {
            var list = new List<AgentTeam>();
            try
            {
                ProjectData.CheckDirectPath(dir);
                foreach (var file in Directory.EnumerateFiles(dir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        ProjectData.CheckDirectPath(file);
                        list.Add(ParseTeamFile(file, scope, workspaceRoot, knownRoleNames));
                    }
                    catch (Exception ex)
                    {
                        var id = Path.GetFileNameWithoutExtension(file);
                        list.Add(new AgentTeam
                        {
                            Id = id,
                            Title = id,
                            Scope = scope,
                            File = FormatDisplayPath(file, workspaceRoot),
                            Error = ex.Message
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                list.Add(new AgentTeam
                {
                    Id = scope,
                    Title = scope,
                    Scope = scope,
                    Error = PompLanguage.Pick("팀 디렉터리를 읽을 수 없어요: {0}", "Cannot read teams directory: {0}", ex.Message)
                });
            }
            return list;
        }

        private AgentRole ParseRoleFile(string filePath, string scope, string? workspaceRoot)
        {
            var fileInfo = new FileInfo(filePath);
            if (fileInfo.Length > MaxFileSizeRoleBytes)
            {
                return new AgentRole
                {
                    Name = Path.GetFileNameWithoutExtension(filePath),
                    Title = Path.GetFileNameWithoutExtension(filePath),
                    Scope = scope,
                    File = FormatDisplayPath(filePath, workspaceRoot),
                    Editable = false,
                    Error = PompLanguage.Pick("역할 파일이 너무 커요.", "Role file is too large.")
                };
            }

            byte[] bytes = File.ReadAllBytes(filePath);
            string hash = ComputeSha256(bytes);
            string text = Encoding.UTF8.GetString(bytes).TrimStart('﻿');

            if (!text.StartsWith("---", StringComparison.Ordinal))
            {
                return new AgentRole
                {
                    Name = Path.GetFileNameWithoutExtension(filePath),
                    Title = Path.GetFileNameWithoutExtension(filePath),
                    Scope = scope,
                    File = FormatDisplayPath(filePath, workspaceRoot),
                    Hash = hash,
                    Editable = false,
                    Error = PompLanguage.Pick("YAML 앞머리(---)를 찾을 수 없어요.", "Missing YAML frontmatter (---).")
                };
            }

            int secondDelimiter = text.IndexOf("\n---", 3, StringComparison.Ordinal);
            if (secondDelimiter < 0)
            {
                secondDelimiter = text.IndexOf("\r\n---", 3, StringComparison.Ordinal);
            }
            if (secondDelimiter < 0)
            {
                return new AgentRole
                {
                    Name = Path.GetFileNameWithoutExtension(filePath),
                    Title = Path.GetFileNameWithoutExtension(filePath),
                    Scope = scope,
                    File = FormatDisplayPath(filePath, workspaceRoot),
                    Hash = hash,
                    Editable = false,
                    Error = PompLanguage.Pick("YAML 앞머리가 닫히지 않았어요.", "Unclosed YAML frontmatter.")
                };
            }

            string frontmatterText = text.Substring(3, secondDelimiter - 3);
            int bodyStart = text.IndexOf('\n', secondDelimiter + 1);
            string instructions = bodyStart >= 0 ? text.Substring(bodyStart + 1).Trim() : string.Empty;

            var parsedKeys = ParseFrontmatterLines(frontmatterText);
            var name = parsedKeys.TryGetValue("name", out var n) ? n : Path.GetFileNameWithoutExtension(filePath);
            var title = parsedKeys.TryGetValue("pomp-title", out var pt) ? pt : name;
            var job = parsedKeys.TryGetValue("pomp-job", out var pj) ? pj : string.Empty;
            var description = parsedKeys.TryGetValue("description", out var d) ? d : string.Empty;
            var model = parsedKeys.TryGetValue("model", out var m) ? m : null;
            if (model == string.Empty)
            {
                var selectors = FrontmatterList(frontmatterText, "model");
                if (selectors.Count > 0) model = string.Join(", ", selectors);
            }
            var thinkingLevel = parsedKeys.TryGetValue("thinking-level", out var tl)
                ? tl
                : parsedKeys.TryGetValue("thinkingLevel", out var tl2)
                    ? tl2
                    : parsedKeys.TryGetValue("thinking", out var tl3) ? tl3 : null;

            string toolsMapped = "all";
            IReadOnlyList<string>? customToolNames = null;
            string? toolsPresetId = null;
            if (parsedKeys.TryGetValue("tools", out var toolsRaw))
            {
                if (parsedKeys.TryGetValue(ToolsPresetKey, out var linked) && linked.Length > 0) toolsPresetId = linked;
                var toolsList = ParseToolsList(toolsRaw);
                if (toolsList.Count == 0)
                {
                    toolsList = FrontmatterList(frontmatterText, "tools");
                }
                if (toolsList.Count == 0)
                {
                    // `tools: []` (no tools but yield): never shown as "all".
                    toolsMapped = "custom";
                    customToolNames = Array.Empty<string>();
                }
                else if (toolsList.Count == ReadOnlyToolSet.Count && toolsList.All(t => ReadOnlyToolSet.Contains(t)))
                {
                    toolsMapped = "readOnly";
                }
                else
                {
                    toolsMapped = "custom";
                    customToolNames = toolsList;
                }
            }

            if (string.IsNullOrWhiteSpace(description))
            {
                return new AgentRole
                {
                    Name = name,
                    Title = title,
                    Scope = scope,
                    File = FormatDisplayPath(filePath, workspaceRoot),
                    Hash = hash,
                    Editable = false,
                    Error = PompLanguage.Pick("역할 설명(description)이 없어요.", "Missing role description.")
                };
            }

            var unsupported = UnsupportedFrontmatter(frontmatterText);
            return new AgentRole
            {
                Name = name,
                Title = title,
                Job = job,
                Description = description,
                Instructions = instructions,
                Model = model,
                ThinkingLevel = thinkingLevel,
                Tools = toolsMapped,
                CustomToolNames = customToolNames,
                ToolsPresetId = toolsPresetId,
                Scope = scope,
                File = FormatDisplayPath(filePath, workspaceRoot),
                Hash = hash,
                Editable = unsupported == null,
                Note = unsupported,
            };
        }

        /// <summary>
        /// Why POMP must not rewrite this frontmatter, or null. Saving keeps unknown lines one by one and writes its own keys as single
        /// JSON-quoted lines, so multi-line YAML (indented or block values, list items) and model lists would be corrupted: such files stay
        /// usable by omp and are listed read-only.
        /// </summary>
        private static string? UnsupportedFrontmatter(string frontmatter)
        {
            var currentKnown = false;
            foreach (var raw in frontmatter.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
            {
                var line = raw.TrimEnd();
                if (line.Length == 0 || line.TrimStart().StartsWith("#", StringComparison.Ordinal)) continue;
                bool unsupported;
                if (IsContinuation(line))
                {
                    // Nested lines of another key are kept with it; those of a key POMP rewrites would be left behind.
                    unsupported = currentKnown;
                }
                else
                {
                    var colon = line.IndexOf(':');
                    var key = colon > 0 ? line.Substring(0, colon).Trim() : string.Empty;
                    var value = colon > 0 ? line.Substring(colon + 1).Trim() : string.Empty;
                    currentKnown = IsKnownPompKey(key);
                    unsupported = colon <= 0
                        || (currentKnown && (value.Length == 0 || value[0] == '|' || value[0] == '>'))
                        || (string.Equals(key, "model", StringComparison.OrdinalIgnoreCase) && value.StartsWith("[", StringComparison.Ordinal));
                }

                if (unsupported)
                    return PompLanguage.Pick("여러 줄 값이나 목록이 있어 POMP에서는 고칠 수 없어요.",
                        "It has multi-line values or lists that POMP cannot rewrite safely.");
            }

            return null;
        }

        /// <summary>An indented line or a list item: it belongs to the key line above it.</summary>
        private static bool IsContinuation(string line) => line.Length > 0 && (char.IsWhiteSpace(line[0]) || line[0] == '-');

        private static ValidatedTeam ParseSavedTeam(byte[] bytes, string id)
        {
            using var text = new StringReader(ToolResourceFiles.Text(bytes));
            var json = StoreJson.Parse(text, 8);
            if (json["id"]?.Type != JTokenType.String || (string?)json["id"] != id
                || json["title"]?.Type != JTokenType.String || json["members"] is not JArray members || members.Any(m => m.Type != JTokenType.String)
                || json["goal"]?.Type is not (null or JTokenType.String) || json["instructions"]?.Type is not (null or JTokenType.String)
                || json["mode"]?.Type is not (null or JTokenType.String) || json["isolation"]?.Type is not (null or JTokenType.Boolean))
                throw new InvalidDataException("Invalid team file.");
            return ValidateTeamContent(json);
        }

        private AgentTeam ParseTeamFile(string filePath, string scope, string? workspaceRoot, HashSet<string> knownRoleNames)
        {
            var fileInfo = new FileInfo(filePath);
            if (fileInfo.Length > MaxFileSizeTeamBytes)
            {
                return new AgentTeam
                {
                    Id = Path.GetFileNameWithoutExtension(filePath),
                    Title = Path.GetFileNameWithoutExtension(filePath),
                    Scope = scope,
                    File = FormatDisplayPath(filePath, workspaceRoot),
                    Error = PompLanguage.Pick("팀 파일이 너무 커요.", "Team file is too large.")
                };
            }

            var bytes = ToolResourceFiles.Read(filePath, MaxFileSizeTeamBytes);
            var fields = ParseSavedTeam(bytes, Path.GetFileNameWithoutExtension(filePath));
            return new AgentTeam
            {
                Id = fields.Id,
                Title = DefaultTeamText(fields.Id, fields.Title, store: false),
                Goal = DefaultTeamText(fields.Id, fields.Goal, store: false),
                Members = fields.Members,
                MentionOnlyMembers = fields.MentionOnlyMembers,
                Mode = fields.Mode,
                Instructions = fields.Instructions,
                MembersOnly = fields.MembersOnly,
                Isolation = fields.Isolation,
                Scope = scope,
                File = FormatDisplayPath(filePath, workspaceRoot),
                Hash = ComputeSha256(bytes),
                Missing = fields.Members.Where(member => !knownRoleNames.Contains(member)).ToList()
            };
        }

        private static Dictionary<string, string> ParseFrontmatterLines(string frontmatter)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var lines = frontmatter.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            for (int i = 0; i < lines.Length; i++)
            {
                // Only top-level keys: a nested "name:" under another key must not replace the role's name.
                if (IsContinuation(lines[i])) continue;
                var line = lines[i].Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("#", StringComparison.Ordinal)) continue;
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;

                var key = line.Substring(0, colon).Trim();
                var rawValue = line.Substring(colon + 1).Trim();
                dict[key] = UnquoteScalar(rawValue);
            }
            return dict;
        }

        private static string UnquoteScalar(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;
            if ((raw.StartsWith("\"") && raw.EndsWith("\"") && raw.Length >= 2) ||
                (raw.StartsWith("'") && raw.EndsWith("'") && raw.Length >= 2))
            {
                try
                {
                    if (raw.StartsWith("\""))
                    {
                        return (string?)JToken.Parse(raw) ?? raw.Substring(1, raw.Length - 2);
                    }
                    return raw.Substring(1, raw.Length - 2);
                }
                catch
                {
                    return raw.Substring(1, raw.Length - 2);
                }
            }
            return raw;
        }

        private static List<string> ParseToolsList(string raw)
        {
            var list = new List<string>();
            raw = raw.Trim();
            if (raw.StartsWith("[") && raw.EndsWith("]"))
            {
                try
                {
                    var arr = JArray.Parse(raw);
                    foreach (var item in arr)
                    {
                        var s = (string?)item;
                        if (!string.IsNullOrWhiteSpace(s)) list.Add(s!.Trim());
                    }
                    return list;
                }
                catch
                {
                    // An unquoted YAML flow list: its brackets are not part of the first and last item.
                    raw = raw.Substring(1, raw.Length - 2);
                }
            }
            var parts = raw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var p in parts)
            {
                var trimmed = UnquoteScalar(p.Trim());
                if (!string.IsNullOrWhiteSpace(trimmed)) list.Add(trimmed);
            }
            return list;
        }

        /// <summary>The frontmatter between the opening and closing <c>---</c> of a role file, or null.</summary>
        private static string? FrontmatterOf(string? text)
        {
            if (text == null) return null;
            text = text.TrimStart('﻿');
            if (!text.StartsWith("---", StringComparison.Ordinal)) return null;
            int second = text.IndexOf("\n---", 3, StringComparison.Ordinal);
            if (second < 0) second = text.IndexOf("\r\n---", 3, StringComparison.Ordinal);
            return second > 0 ? text.Substring(3, second - 3) : null;
        }

        /// <summary>The items of a top-level list key, inline (<c>key: [a, b]</c>, <c>key: a, b</c>) or as nested <c>- item</c> lines.</summary>
        private static List<string> FrontmatterList(string? frontmatter, string key)
        {
            var items = new List<string>();
            if (frontmatter == null) return items;
            var inKey = false;
            foreach (var raw in frontmatter.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
            {
                var line = raw.TrimEnd();
                if (line.Length == 0) continue;
                if (!IsContinuation(line))
                {
                    if (inKey) break;
                    int colon = line.IndexOf(':');
                    if (colon <= 0 || !string.Equals(line.Substring(0, colon).Trim(), key, StringComparison.OrdinalIgnoreCase)) continue;
                    var value = line.Substring(colon + 1).Trim();
                    if (value.Length > 0) return ParseToolsList(value);
                    inKey = true;
                }
                else if (inKey)
                {
                    var item = line.Trim();
                    if (item.StartsWith("-", StringComparison.Ordinal)) item = UnquoteScalar(item.Substring(1).Trim());
                    if (!string.IsNullOrWhiteSpace(item)) items.Add(item);
                }
            }
            return items;
        }

        /// <summary>
        /// The role form's fields of a built-in role, read from the engine's own definition of it (<c>omp agents unpack</c>):
        /// <c>{ description, model?, thinkingLevel?, tools, instructions }</c>.
        /// </summary>
        internal static JObject BuiltinRoleForm(string definition)
        {
            var frontmatter = FrontmatterOf(definition) ?? throw new InvalidDataException("The built-in role definition has no frontmatter.");
            var keys = ParseFrontmatterLines(frontmatter);
            var text = definition.TrimStart('﻿');
            int close = text.IndexOf("\n---", 3, StringComparison.Ordinal);
            int bodyStart = text.IndexOf('\n', close + 1);
            var form = new JObject
            {
                ["description"] = keys.TryGetValue("description", out var description) ? description : string.Empty,
                ["instructions"] = bodyStart >= 0 ? text.Substring(bodyStart + 1).Trim() : string.Empty,
            };
            var model = keys.TryGetValue("model", out var inline) && inline.Length > 0 ? inline : FrontmatterList(frontmatter, "model").FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(model)) form["model"] = model;
            var thinking = keys.TryGetValue("thinking-level", out var level) ? level : keys.TryGetValue("thinkingLevel", out var level2) ? level2 : null;
            if (!string.IsNullOrWhiteSpace(thinking)) form["thinkingLevel"] = thinking;
            var tools = FrontmatterList(frontmatter, "tools");
            form["tools"] = tools.Count == 0 ? "all" : tools.Count == ReadOnlyToolSet.Count && tools.All(t => ReadOnlyToolSet.Contains(t)) ? "readOnly" : "custom";
            return form;
        }

        /// <param name="baseText">The file the role starts from (the existing file, or a built-in role's definition): its frontmatter lines
        /// POMP does not write stay as they are, and a "custom" tool choice keeps its tool list.</param>
        private static string BuildRoleMarkdown(
            string? baseText,
            string name,
            string? title,
            string? job,
            string description,
            string? model,
            string? thinkingLevel,
            string tools,
            JArray? customToolsArray,
            string? toolsPresetId,
            string instructions)
        {
            var unknownLines = new List<string>();
            var frontmatter = FrontmatterOf(baseText);
            if (frontmatter != null)
            {
                var lines = frontmatter.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                // A key line decides for its nested lines too: a nested "name:" of another key is not POMP's name.
                var keep = true;
                foreach (var line in lines)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    if (!IsContinuation(line))
                    {
                        int colon = line.IndexOf(':');
                        keep = !(colon > 0 && IsKnownPompKey(line.Substring(0, colon).Trim()));
                    }

                    if (keep) unknownLines.Add(line);
                }
            }
            var baseTools = FrontmatterList(frontmatter, "tools");

            var sb = new StringBuilder();
            sb.AppendLine("---");
            sb.AppendLine("name: " + JsonConvert.ToString(name));
            sb.AppendLine("description: " + JsonConvert.ToString(description));
            if (!string.IsNullOrWhiteSpace(title) && !string.Equals(title, name, StringComparison.Ordinal))
            {
                sb.AppendLine("pomp-title: " + JsonConvert.ToString(title));
            }
            if (!string.IsNullOrWhiteSpace(job))
            {
                sb.AppendLine("pomp-job: " + JsonConvert.ToString(job));
            }
            if (!string.IsNullOrWhiteSpace(model))
            {
                sb.AppendLine("model: " + JsonConvert.ToString(model));
            }
            if (!string.IsNullOrWhiteSpace(thinkingLevel))
            {
                sb.AppendLine("thinking-level: " + JsonConvert.ToString(thinkingLevel));
            }

            if (string.Equals(tools, "readOnly", StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendLine("tools: [\"read\", \"find\", \"grep\", \"glob\", \"lsp\", \"yield\"]");
            }
            else if (string.Equals(tools, "custom", StringComparison.OrdinalIgnoreCase) && customToolsArray != null && customToolsArray.Count > 0)
            {
                sb.AppendLine("tools: " + customToolsArray.ToString(Formatting.None));
            }
            else if (string.Equals(tools, "custom", StringComparison.OrdinalIgnoreCase) && baseTools.Count > 0)
            {
                // The form keeps a role's own tool list as it is: the list of the file (or of the built-in role) it started from.
                sb.AppendLine("tools: " + new JArray(baseTools.ToArray<object>()).ToString(Formatting.None));
            }
            // If tools == 'all', omit tools line
            if (toolsPresetId != null) sb.AppendLine(ToolsPresetKey + ": " + JsonConvert.ToString(toolsPresetId));

            foreach (var unk in unknownLines)
            {
                sb.AppendLine(unk);
            }
            sb.AppendLine("---");

            if (!string.IsNullOrWhiteSpace(instructions))
            {
                sb.AppendLine(instructions.Trim());
            }

            return sb.ToString();
        }

        /// <summary>The id of the preset the role's <c>tools</c> line was written from; the engine reads only that line.</summary>
        private const string ToolsPresetKey = "pomp-tools-preset";

        private static bool IsKnownPompKey(string key)
        {
            return string.Equals(key, "name", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(key, "description", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(key, "pomp-title", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(key, "pomp-job", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(key, "model", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(key, "thinking-level", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(key, "thinkingLevel", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(key, "thinking", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(key, ToolsPresetKey, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(key, "tools", StringComparison.OrdinalIgnoreCase);
        }

        public static string ComputeSha256(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(bytes);
                var sb = new StringBuilder(hash.Length * 2);
                foreach (var b in hash)
                {
                    sb.Append(b.ToString("x2"));
                }
                return sb.ToString();
            }
        }

        public static string ComputeFileHash(string path)
        {
            var bytes = File.ReadAllBytes(path);
            return ComputeSha256(bytes);
        }

        private static string FormatDisplayPath(string fullPath, string? workspaceRoot)
        {
            if (string.IsNullOrEmpty(workspaceRoot)) return fullPath;
            try
            {
                var fullRoot = Path.GetFullPath(workspaceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var fullFile = Path.GetFullPath(fullPath);
                if (fullFile.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return fullFile.Substring(fullRoot.Length).Replace('\\', '/');
                }
            }
            catch { }
            return fullPath;
        }
    }
}
