using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;
using Pomp.Internal;
using Pomp.Ui;

namespace Pomp.Features
{
    /// <summary>Edits only native project/active-profile configuration; imported third-party configurations stay read-only.</summary>
    internal sealed class NativeMcpConfig
    {
        internal const string Mask = "••••";
        private const int MaximumBytes = 1024 * 1024;
        private readonly string project, user;
        internal bool Changed { get; private set; }
        internal string? ProjectBeforeHash { get; private set; }
        internal string? ProjectAfterHash { get; private set; }
        private readonly List<string> written = new List<string>();
        /// <summary>
        /// Raised by <see cref="Announce"/> after a change made through one conversation was written: the files written and who announced
        /// them. Every conversation's engine loaded the same files, so the others need a restart as well. Raised on the announcing thread;
        /// a handler must neither block nor throw.
        /// </summary>
        internal static event Action<IReadOnlyList<string>, object?>? Saved;
        /// <summary>Tells the other conversations which files this store wrote since the last call (nothing when it wrote none).</summary>
        internal void Announce(object? origin)
        {
            string[] files;
            lock (ToolResourceFiles.Gate) { files = written.ToArray(); written.Clear(); }
            if (files.Length > 0) Saved?.Invoke(files, origin);
        }
        /// <summary>Bracket a native /mcp config command. omp may write either scope (or both for an override).
        /// Failed commands also return RPC success; only changed files require a restart.</summary>
        internal Action ObserveEngineWrites()
        {
            string? Digest(string path) => File.Exists(path) ? ToolResourceFiles.HashFile(path, MaximumBytes) : "missing";
            var beforeProject = Digest(project);
            var beforeUser = Digest(user);
            return () =>
            {
                var changedProject = beforeProject != Digest(project);
                var changedUser = beforeUser != Digest(user);
                if (changedProject || changedUser)
                    Saved?.Invoke(changedProject && changedUser ? new[] { project, user } : new[] { changedProject ? project : user }, null);
            };
        }
        /// <summary>True when this store's project or user file is one of <paramref name="files"/>.</summary>
        internal bool Reads(IEnumerable<string> files) => files.Any(f => string.Equals(f, project, StringComparison.OrdinalIgnoreCase) || string.Equals(f, user, StringComparison.OrdinalIgnoreCase));
        /// <summary>The workspace whose <c>.omp/mcp.json</c> this edits.</summary>
        internal string ProjectRoot { get; }
        /// <summary>The profile this edits (null = the default one); the catalog installs MCP entries into the same scope files.</summary>
        internal string? Profile { get; }
        internal string SeedMarkerName { get; }
        internal bool SameFiles(NativeMcpConfig? other) => other != null && string.Equals(project, other.project, StringComparison.OrdinalIgnoreCase) && string.Equals(user, other.user, StringComparison.OrdinalIgnoreCase);
        /// <summary>Pin the complete pair (including empty scopes and name-wide overrides) for a deferred engine restart.</summary>
        internal string SnapshotHash()
        {
            string Digest(string file)
            {
                ProjectData.CheckDirectPath(file);
                return File.Exists(file) ? ToolResourceFiles.HashFile(file, MaximumBytes) ?? throw new IOException("Cannot fingerprint the MCP settings.") : "missing";
            }
            lock (ToolResourceFiles.Gate) return ToolResourceFiles.Hash(Digest(project) + "\n" + Digest(user));
        }
        private sealed class FileState { internal string Path = "", Hash = "missing"; internal JObject Json = new JObject(); }
        internal NativeMcpConfig(string root, string? home, string? profile = null, string? launchDirectory = null)
        {
            Profile = NormalizeProfile(profile);
            ProjectRoot = Path.GetFullPath(root);
            project = Path.Combine(ProjectRoot, ".omp", "mcp.json");
            user = Path.Combine(AgentDirectory(home, Profile, launchDirectory), "mcp.json");
            // Preserve deletion history at the original default path; other user files get independent histories.
            var usual = Path.Combine(ToolResourceFiles.Home(home), ".omp", "agent", "mcp.json");
            SeedMarkerName = string.Equals(user, usual, StringComparison.OrdinalIgnoreCase) ? "seeded-mcp.json" : "seeded-mcp-" + ToolResourceFiles.Hash(user.ToUpperInvariant()) + ".json";
        }
        internal static string? NormalizeProfile(string? profile)
        {
            var value = profile?.Trim();
            if (value is null or "" or "default") return null;
            if (!Regex.IsMatch(value, @"\A[a-z0-9][a-z0-9._-]{0,63}\z") || value.EndsWith(".", StringComparison.Ordinal) ||
                Regex.IsMatch(value, @"\A(?:con|prn|aux|nul|com[0-9]|lpt[0-9])(?:\.|\z)"))
                throw new ArgumentException(PompLanguage.Pick("프로필 이름이 올바르지 않아요.", "Invalid profile name."));
            return value;
        }
        internal static string ConfigRoot(string? home)
        {
            var config = home == null ? Environment.GetEnvironmentVariable("PI_CONFIG_DIR") : null;
            if (!string.IsNullOrEmpty(config) && Path.IsPathRooted(config))
                throw new ArgumentException(PompLanguage.Pick("PI_CONFIG_DIR는 홈 기준 상대 경로여야 해요.", "PI_CONFIG_DIR must be relative to the home directory."));
            return Path.GetFullPath(Path.Combine(ToolResourceFiles.Home(home), string.IsNullOrEmpty(config) ? ".omp" : config));
        }
        internal static string AgentDirectory(string? home, string? profile, string? launchDirectory = null)
        {
            profile = NormalizeProfile(profile);
            var root = ConfigRoot(home);
            if (profile != null) return Path.Combine(root, "profiles", profile, "agent");
            // Explicit home is an isolated host/test profile, never inherit the real account's override.
            var dir = home == null ? Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR") : null;
            if (!string.IsNullOrEmpty(dir))
            {
                string? inherited;
                try { inherited = NormalizeProfile(Environment.GetEnvironmentVariable("PI_PROFILE")); } catch (ArgumentException) { inherited = null; }
                if (inherited == null || !string.Equals(dir, Path.Combine(root, "profiles", inherited, "agent"), StringComparison.OrdinalIgnoreCase))
                {
                    if (!Path.IsPathRooted(dir) && launchDirectory == null) throw new ArgumentException(PompLanguage.Pick("상대 PI_CODING_AGENT_DIR를 해석할 엔진 폴더가 없어요.", "The engine launch directory is needed for a relative PI_CODING_AGENT_DIR."));
                    return Path.GetFullPath(launchDirectory == null ? dir : Path.Combine(launchDirectory, dir));
                }
            }
            return Path.Combine(root, "agent");
        }
        private static FileState Read(string path)
        {
            ProjectData.CheckDirectPath(path); var state = new FileState { Path = path };
            if (!File.Exists(path)) return state;
            var bytes = ToolResourceFiles.Read(path, MaximumBytes); state.Hash = ToolResourceFiles.Hash(bytes);
            state.Json = McpConfigJson.Read(bytes);
            if (state.Json["mcpServers"] != null && state.Json["mcpServers"] is not JObject) throw new JsonException("mcpServers is not an object.");
            foreach (var key in new[] { "enabledServers", "disabledServers" }) if (state.Json[key] != null && (state.Json[key] is not JArray values || values.Any(v => v.Type != JTokenType.String))) throw new JsonException(key + " is not a string array.");
            return state;
        }
        // Opaque row hashes pin both full native files for project edits, because stock toggles also clean user overrides.
        // Create-only saves re-read under Gate and merge one entry, so adding to an existing empty file needs no snapshot hash.
        private static string RowHash(FileState file, FileState overrides, string name) => ToolResourceFiles.Hash(file.Path + "\n" + file.Hash + "\n" + overrides.Path + "\n" + overrides.Hash + "\n" + name);
        /// <summary>The raw project file (for the catalog's installed checks); null when it cannot be read.</summary>
        internal JObject? ProjectMcp()
        {
            lock (ToolResourceFiles.Gate)
            {
                try { return Read(project).Json; }
                catch { return null; }
            }
        }
        /// <summary>The raw user (active-profile) file (for the catalog's installed checks); null when it cannot be read.</summary>
        internal JObject? UserMcp()
        {
            lock (ToolResourceFiles.Gate)
            {
                try { return Read(user).Json; }
                catch { return null; }
            }
        }
        // POMP is a Windows host. Like native discovery, ignore malformed/unknown platform arrays.
        private static bool ExcludesWindows(JObject server) => server["platforms"] is JArray list &&
            list.All(p => p.Type == JTokenType.String && (string?)p is "aix" or "android" or "cygwin" or "darwin" or "freebsd" or "haiku" or "linux" or "netbsd" or "openbsd" or "sunos" or "win32") &&
            !list.Any(p => (string?)p == "win32");
        private static bool Enabled(JObject? overrides, string name, JObject server) =>
            !Contains(overrides, "disabledServers", name) && (Contains(overrides, "enabledServers", name) || ((bool?)server["enabled"] != false && !ExcludesWindows(server)));
        private static string Transport(JObject server) => (string?)server["type"] ?? (server["url"] == null ? "stdio" : "http");
        internal bool EnabledOnCreate(string name, JObject server)
        {
            lock (ToolResourceFiles.Gate) return Enabled(Read(user).Json, name, server);
        }

        /// <summary>
        /// Builds ACP v1 <c>mcpServers</c> descriptors for all enabled POMP-configured MCP servers
        /// (project overrides user by name; skips <c>pomp-vs</c>, invalid entries, and unsupported transports).
        /// </summary>
        internal IReadOnlyList<JObject> AcpDescriptors(bool allowHttp, bool allowSse)
        {
            lock (ToolResourceFiles.Gate)
            {
                var descriptors = new List<JObject>();
                FileState? userFile = null;
                FileState? projectFile = null;
                try { userFile = Read(user); } catch { }
                try { projectFile = Read(project); } catch { }
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var projectServers = projectFile?.Json["mcpServers"] as JObject;
                foreach (var pair in new[] { (Scope: "project", File: projectFile), (Scope: "user", File: userFile) })
                {
                    if (pair.File?.Json["mcpServers"] is not JObject servers) continue;
                    foreach (var prop in servers.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        var name = prop.Name;
                        if (string.Equals(name, "pomp-vs", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!seen.Add(name)) continue;
                        if (prop.Value is not JObject server) continue;
                        try
                        {
                            ValidateName(name);
                            Validate(server);
                        }
                        catch { continue; }
                        var overrides = pair.Scope == "user" && projectServers?[name] != null ? null : userFile?.Json;
                        if (!Enabled(overrides, name, server)) continue;
                        var type = Transport(server);
                        if (type == "stdio")
                        {
                            var env = new JArray();
                            if (server["env"] is JObject envObj)
                                foreach (var e in envObj.Properties())
                                    env.Add(new JObject { ["name"] = e.Name, ["value"] = (string?)e.Value ?? "" });
                            descriptors.Add(new JObject
                            {
                                ["name"] = name,
                                ["command"] = (string)server["command"]!,
                                ["args"] = server["args"] is JArray args ? args.DeepClone() : new JArray(),
                                ["env"] = env,
                            });
                        }
                        else if ((type == "http" && allowHttp) || (type == "sse" && allowSse))
                        {
                            var headers = new JArray();
                            if (server["headers"] is JObject headerObj)
                                foreach (var h in headerObj.Properties())
                                    headers.Add(new JObject { ["name"] = h.Name, ["value"] = (string?)h.Value ?? "" });
                            descriptors.Add(new JObject
                            {
                                ["type"] = type,
                                ["name"] = name,
                                ["url"] = (string)server["url"]!,
                                ["headers"] = headers,
                            });
                        }
                    }
                }
                return descriptors;
            }
        }
        internal void CheckTestTarget(McpCommandPayload command)
        {
            var name = command.Name ?? ""; ValidateName(name);
            if (name.Contains(' ')) throw new ArgumentException(PompLanguage.Pick("서버 이름에 공백이 있어요.", "The server name contains spaces."));
            lock (ToolResourceFiles.Gate)
            {
                var projectFile = Read(project); var userFile = Read(user);
                var file = command.Scope == "project" ? projectFile : command.Scope == "user" ? userFile : throw new ArgumentException(PompLanguage.Pick("범위를 고르지 않았어요.", "No scope was chosen."));
                if (file.Json["mcpServers"]?[name] is not JObject entry || RowHash(file, userFile, name) != command.ExpectedHash) throw ChangedSinceLoaded();
                Validate(entry);
                // Native /mcp test accepts only a name and project config can be opted out. A scope would be a guess.
                if (projectFile.Json["mcpServers"]?[name] != null && userFile.Json["mcpServers"]?[name] != null)
                    throw new InvalidOperationException(PompLanguage.Pick("두 범위에 같은 이름이 있어 이 서버만 테스트할 수 없어요.", "Both scopes have this name; the engine cannot test a specific scope."));
                if (!Enabled(userFile.Json, name, entry))
                    throw new InvalidOperationException(PompLanguage.Pick("꺼진 서버는 테스트할 수 없어요.", "Enable this server before testing it."));
            }
        }
        private static InvalidOperationException ChangedSinceLoaded() => new InvalidOperationException(PompLanguage.Pick("설정이 불러온 뒤 바뀌었어요.", "Configuration changed since loaded."));
        internal McpStatePayload View()
        {
            lock (ToolResourceFiles.Gate)
            {
                var result = new McpStatePayload(); FileState? overrides = null; JObject? projectServers = null;
                try { overrides = Read(user); } catch { result.Message = PompLanguage.Pick("사용자 MCP 설정을 읽을 수 없어요.", "Cannot read the user MCP configuration."); }
                foreach (var scope in new[] { "project", "user" })
                {
                    try
                    {
                        var file = scope == "user" ? overrides ?? throw new IOException() : Read(project);
                        var servers = file.Json["mcpServers"] as JObject;
                        if (scope == "project") projectServers = servers;
                        if (servers == null) continue;
                        foreach (var property in servers.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
                        {
                            try { ValidateName(property.Name); } catch { result.Message = PompLanguage.Pick("이름이 올바르지 않은 MCP 항목은 생략했어요.", "MCP entries with invalid names were omitted."); continue; }
                            // A type that is not text is this row's own error (Validate refuses it below), never the whole scope's.
                            var server = property.Value as JObject; var rawType = server?["type"] is JValue { Type: JTokenType.String } typeText ? (string?)typeText : null; var type = rawType ?? (server?["url"] == null ? "stdio" : "http");
                            var row = new McpServerPayload { Name = property.Name, Scope = scope, Type = type is "http" or "sse" ? type : "stdio", Hash = overrides == null ? null : RowHash(file, overrides, property.Name) };
                            try
                            {
                                ValidateName(property.Name); if (server == null) throw new ArgumentException(); Validate(server);
                                row.Command = (string?)server["command"]; row.Url = (string?)server["url"]; row.Args = (server["args"] as JArray)?.Select(v => (string)v!).ToList();
                                row.Env = (server["env"] as JObject)?.Properties().ToDictionary(p => p.Name, _ => Mask, StringComparer.Ordinal);
                                row.Headers = (server["headers"] as JObject)?.Properties().ToDictionary(p => p.Name, _ => Mask, StringComparer.Ordinal);
                                row.CatalogId = (string?)server["pompCatalog"];
                                row.Enabled = Enabled(scope == "user" && projectServers?[property.Name] != null ? null : overrides?.Json, property.Name, server);
                            }
                            catch { row.Error = PompLanguage.Pick("MCP 서버 설정이 올바르지 않아요.", "Invalid MCP server configuration."); }
                            result.Servers.Add(row);
                        }
                    }
                    catch { result.Message = PompLanguage.Pick("MCP 설정을 읽을 수 없어요.", "Cannot read the MCP configuration."); }
                }
                // No count limit: every server is sent while the message fits the UI hub (StateBudget); the rest are counted.
                var left = StateBudget.Fit(result.Servers, StateBudget.Bytes(new UiMessage(UiMessageTypes.McpState, new McpStatePayload { Message = result.Message, RestartRequired = result.RestartRequired })) + 2048);
                if (left > 0) result.Message = PompLanguage.Pick(left + "개 MCP 서버는 목록이 너무 커서 표시하지 않아요.", left + " MCP servers are not shown: the list is too large.");
                return result;
            }
        }
        internal static void ValidateName(string name)
        {
            if (name.Length is < 1 or > 100 || !Regex.IsMatch(name, @"\A[a-zA-Z0-9_.:-]+(?: [a-zA-Z0-9_.:-]+)*\z")) throw new ArgumentException(PompLanguage.Pick("MCP 서버 이름이 올바르지 않아요.", "The MCP server name is invalid."));
        }
        internal static void Validate(JObject server)
        {
            string? String(string key, int max) { if (server[key] == null) return null; if (server[key]!.Type != JTokenType.String) throw new ArgumentException(); var value = (string)server[key]!; if (value.Length > max || value.IndexOf('\0') >= 0) throw new ArgumentException(); return value; }
            var type = String("type", 10) ?? (server["url"] == null ? "stdio" : "http"); var command = String("command", 4096); var url = String("url", 4096);
            if (type == "stdio") { if (string.IsNullOrWhiteSpace(command) || command!.Any(char.IsControl) || url != null) throw new ArgumentException(); }
            else if (type is "http" or "sse") { if (command != null || url == null || url.Any(char.IsControl) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https") || uri.UserInfo.Length > 0) throw new ArgumentException(); }
            else throw new ArgumentException();
            if (server["enabled"] != null && server["enabled"]!.Type != JTokenType.Boolean) throw new ArgumentException();
            if (server["args"] != null && (server["args"] is not JArray args || args.Count > 200 || args.Any(v => v.Type != JTokenType.String || ((string)v!).Length > 4096 || ((string)v!).Contains('\0')))) throw new ArgumentException();
            if (server["env"] != null)
            {
                if (server["env"] is not JObject env || env.Count > 100) throw new ArgumentException();
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in env.Properties()) if (!names.Add(pair.Name) || !Regex.IsMatch(pair.Name, @"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z") || pair.Value.Type != JTokenType.String || ((string)pair.Value!).Length > 8192 || ((string)pair.Value!).Contains('\0')) throw new ArgumentException();
            }
            if (server["headers"] != null)
            {
                if (type == "stdio" || server["headers"] is not JObject headers || headers.Count > 100) throw new ArgumentException();
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in headers.Properties()) if (!names.Add(pair.Name) || !Regex.IsMatch(pair.Name, @"\A[!#$%&'*+\-.^_`|~A-Za-z0-9]{1,128}\z") || pair.Value.Type != JTokenType.String || ((string)pair.Value!).Length > 8192 || ((string)pair.Value!).Any(c => c < ' ' && c != '\t' || c == 0x7F)) throw new ArgumentException();
            }
            if (server["pompCatalog"] != null && (server["pompCatalog"]!.Type != JTokenType.String || !Regex.IsMatch((string)server["pompCatalog"]!, @"\A[a-z0-9-]{2,64}\z"))) throw new ArgumentException();
        }
        private static bool Contains(JObject? config, string key, string name) => (config?[key] as JArray)?.Any(v => (string?)v == name) == true;
        private static bool RemoveOverride(JObject config, string key, string name)
        {
            if (config[key] is not JArray list) return false;
            var removed = false;
            for (var i = list.Count - 1; i >= 0; i--) if ((string?)list[i] == name) { list.RemoveAt(i); removed = true; }
            if (removed && list.Count == 0) config.Remove(key);
            return removed;
        }
        private void Write(FileState file)
        {
            // Only a file POMP creates gets the schema hint; existing files keep exactly their own keys.
            if (file.Hash == "missing" && file.Json["$schema"] == null) file.Json["$schema"] ="https://raw.githubusercontent.com/can1357/oh-my-pi/main/packages/coding-agent/src/config/mcp-schema.json";
            var text = file.Json.ToString(Formatting.Indented) + "\n";
            var bytes = new UTF8Encoding(false, true).GetBytes(text);
            if (bytes.Length > MaximumBytes) throw new IOException(PompLanguage.Pick("MCP 설정이 너무 커요.", "The MCP configuration is too large."));
            ProjectData.CheckDirectPath(file.Path);
            if (file.Hash == "missing") ToolResourceFiles.WriteNew(file.Path, bytes);
            else AtomicFile.WriteAllText(file.Path, text, () =>
            {
                if (!File.Exists(file.Path) || ToolResourceFiles.HashFile(file.Path, MaximumBytes) != file.Hash) throw ChangedSinceLoaded();
            });
            Changed = true; written.Add(file.Path);
            if (file.Path == project) { ProjectBeforeHash = file.Hash; ProjectAfterHash = ToolResourceFiles.Hash(bytes); }
        }
        internal void Mutate(McpCommandPayload command, string? catalogId = null)
        {
            ValidateName(command.Name ?? ""); var name = command.Name!;
            lock (ToolResourceFiles.Gate)
            {
                var overrides = Read(user); var file = command.Scope == "user" ? overrides : command.Scope == "project" ? Read(project) : throw new ArgumentException(PompLanguage.Pick("범위를 고르지 않았어요.", "No scope was chosen."));
                var servers = file.Json["mcpServers"] as JObject ?? new JObject(); var existing = servers[name];
                if (command.Action == "save" && command.ExpectedHash == null)
                {
                    if (existing != null) throw new InvalidOperationException(PompLanguage.Pick("이 범위에 같은 서버 이름이 이미 있어요.", "This server name already exists in this scope."));
                }
                else if (existing == null || command.ExpectedHash == null || command.ExpectedHash != RowHash(file, overrides, name)) throw ChangedSinceLoaded();
                bool? switchTo = null;
                // An explicit edit of a shadowed user entry edits its local state. Its name-wide
                // overrides also apply to the project's winning entry, so leave them alone.
                var controlsOverrides = command.Scope == "project" || existing == null || command.Action == "delete" ||
                    (!Contains(overrides.Json, "disabledServers", name) && !Contains(overrides.Json, "enabledServers", name) && (existing is not JObject obj || !ExcludesWindows(obj))) ||
                    (ProjectMcp() is JObject projectConfig && projectConfig["mcpServers"]?[name] == null);
                if (command.Action == "save")
                {
                    var input = command.Server ?? throw new ArgumentException(PompLanguage.Pick("서버 설정이 비어 있어요.", "The server configuration is empty."));
                    if (existing != null && existing is not JObject) throw new ArgumentException(PompLanguage.Pick("잘못된 항목을 삭제한 뒤 다시 추가하세요.", "Delete the invalid entry before adding it again."));
                    var original = existing as JObject;
                    if (original != null) Validate(original);
                    var updated = original == null ? new JObject() : (JObject)original.DeepClone();
                    if (input.Properties().Any(p => p.Name is not ("type" or "command" or "args" or "env" or "headers" or "url" or "enabled" or "scope" or "name")))
                        throw new ArgumentException(PompLanguage.Pick("편집기에서 저장할 수 없는 서버 필드가 있어요.", "The server includes fields this editor cannot save."));
                    if (catalogId != null) updated["pompCatalog"] = catalogId;
                    foreach (var key in new[] { "type", "command", "args", "env", "headers", "url" })
                    {
                        if (input[key] != null) updated[key] = input[key]!.DeepClone(); else if (key is "command" or "url" or "args" or "env" or "headers") updated.Remove(key);
                    }
                    // HTTP/SSE have no subprocess args or env. Preserve old inert fields on unrelated edits; don't
                    // create them or let a caller silently configure an environment the transport cannot receive.
                    var remote = updated["type"]?.Type == JTokenType.String ? (string?)updated["type"] is "http" or "sse" : updated["url"] != null;
                    var wasRemote = original != null && Transport(original) != "stdio";
                    if (remote && wasRemote)
                        foreach (var key in new[] { "args", "env" }) if (input[key] == null && original![key] != null) updated[key] = original[key]!.DeepClone();
                    if (original != null && (Transport(original) == "stdio") != (Transport(updated) == "stdio") &&
                        original.Properties().Any(p => p.Name is not ("type" or "command" or "url" or "env" or "args" or "headers" or "enabled" or "pompCatalog" or "timeout" or "requestIdFormat" or "instructions" or "platforms")))
                        throw new ArgumentException(PompLanguage.Pick("추가 네이티브 설정이 있어 전송 방식은 mcp.json에서 변경하세요.", "This entry has additional native settings. Change its transport in mcp.json."));
                    var changedOrigin = original != null && Uri.TryCreate((string?)original["url"], UriKind.Absolute, out var oldUrl) &&
                        updated["url"] is JValue { Type: JTokenType.String } urlValue && Uri.TryCreate((string?)urlValue, UriKind.Absolute, out var newUrl) &&
                        !string.Equals(oldUrl.GetLeftPart(UriPartial.Authority), newUrl.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
                    if (changedOrigin && (original!["auth"] != null || original["oauth"] != null))
                        throw new ArgumentException(PompLanguage.Pick("기존 인증 설정이 있어 다른 호스트로 변경하려면 mcp.json에서 인증을 검토하세요.", "Review the native authentication settings in mcp.json before changing the endpoint origin."));
                    if (updated["env"] is JObject env) foreach (var pair in env.Properties()) if (pair.Value.Type == JTokenType.String && (string?)pair.Value == Mask)
                    {
                        var oldValue = (existing as JObject)?["env"]?[pair.Name]; if (oldValue == null || oldValue.Type != JTokenType.String) throw new ArgumentException(PompLanguage.Pick("환경 변수 값이 올바르지 않아요.", "The environment variable value is invalid.")); pair.Value = oldValue.DeepClone();
                    }
                    if (updated["headers"] is JObject headers) foreach (var pair in headers.Properties()) if (pair.Value.Type == JTokenType.String && (string?)pair.Value == Mask)
                    {
                        if (changedOrigin) throw new ArgumentException(PompLanguage.Pick("다른 서버 주소에는 저장된 헤더를 보낼 수 없어요. 새 주소에 쓸 헤더 값을 다시 입력하거나 삭제하세요.", "Remove or re-enter the stored headers before sending them to a different endpoint origin."));
                        var oldValue = (original?["headers"] as JObject)?.GetValue(pair.Name, StringComparison.OrdinalIgnoreCase); if (oldValue == null || oldValue.Type != JTokenType.String) throw new ArgumentException(PompLanguage.Pick("헤더 값이 올바르지 않아요.", "The header value is invalid.")); pair.Value = oldValue.DeepClone();
                    }
                    if (remote)
                        foreach (var key in new[] { "args", "env" })
                            if (updated[key] is JContainer field && field.HasValues && (!wasRemote || !JToken.DeepEquals(field, original![key])))
                                throw new ArgumentException(PompLanguage.Pick("HTTP/SSE 서버에는 프로세스 인수나 환경 변수를 설정할 수 없어요.", "HTTP/SSE servers do not take process arguments or environment variables."));
                    if (input["enabled"] != null)
                    {
                        if (input["enabled"]!.Type != JTokenType.Boolean) throw new ArgumentException(PompLanguage.Pick("켜기/끄기 값이 올바르지 않아요.", "Invalid enabled flag."));
                        var enabled = (bool)input["enabled"]!;
                        // The page displays the effective switch. An edit to a URL or args is not a request to
                        // rewrite the raw switch or the user's shared deny/allow lists.
                        if (original == null)
                        {
                            if (!enabled && Contains(overrides.Json, "enabledServers", name) && !Contains(overrides.Json, "disabledServers", name))
                                throw new InvalidOperationException(PompLanguage.Pick("사용자 설정에서 이 이름을 강제로 켰으므로 꺼진 항목을 추가할 수 없어요.", "A user override force-enables this name. A disabled entry cannot be added."));
                            updated["enabled"] = enabled;
                        }
                        else if (enabled != Enabled(controlsOverrides ? overrides.Json : null, name, original)) { updated["enabled"] = enabled; switchTo = enabled; }
                    }
                    try { Validate(updated); } catch { throw new ArgumentException(PompLanguage.Pick("MCP 서버 설정이 올바르지 않아요.", "Invalid MCP server configuration.")); }
                    if (original != null && JToken.DeepEquals(original, updated) && switchTo == null) return;
                    servers[name] = updated;
                }
                // Native remove deletes only the scoped definition. Name-wide policy still governs any fallback.
                else if (command.Action == "delete") servers.Remove(name);
                else if (command.Action is "enable" or "disable")
                {
                    if (existing is not JObject server) throw new ArgumentException(PompLanguage.Pick("서버 설정이 올바르지 않아요.", "The server configuration is invalid."));
                    Validate(server);
                    switchTo = command.Action == "enable";
                    server["enabled"] = switchTo.Value;
                }
                else throw new ArgumentException(PompLanguage.Pick("알 수 없는 MCP 동작이에요.", "Unknown MCP action."));
                file.Json["mcpServers"] = servers;
                // Each file is atomic, not both files together. Changed records a partial write so the host still requires restart/retry.
                var changedLists = false;
                if (switchTo.HasValue && controlsOverrides)
                {
                    if (switchTo.Value) changedLists = RemoveOverride(overrides.Json, "disabledServers", name);
                    if (switchTo.Value && ExcludesWindows((JObject)servers[name]!))
                    {
                        if (!Contains(overrides.Json, "enabledServers", name))
                        {
                            if (overrides.Json["enabledServers"] is not JArray) overrides.Json["enabledServers"] = new JArray();
                            ((JArray)overrides.Json["enabledServers"]!).Add(name); changedLists = true;
                        }
                    }
                    else changedLists |= RemoveOverride(overrides.Json, "enabledServers", name);
                }
                Write(file);
                if (changedLists && !ReferenceEquals(file, overrides)) Write(overrides);
            }
        }
    }
}
