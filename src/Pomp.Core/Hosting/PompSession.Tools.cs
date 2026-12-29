using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.AgentClients;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        private const string ToolsResultPrefix = "pomp-tools-result:";
        private readonly InstalledSkills? _installedSkills;
        private readonly HashSet<string> _acpDisabledTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private ToolsStatePayload _toolsView = new ToolsStatePayload();
        private SkillsStatePayload _skillsView = new SkillsStatePayload();
        private RulesStatePayload _rulesView = new RulesStatePayload();
        private McpStatePayload _mcpView = new McpStatePayload();
        private CatalogStatePayload _catalogView = new CatalogStatePayload();
        private JArray _engineSkills = new JArray();
        /// <summary>The file the Skills tab's import dialog chose last (the page refers to it by ticket only).</summary>
        private (string Ticket, string Root, SkillCatalog.ImportPlan Plan)? _skillImport;
        private long _skillPickGeneration;
        /// <summary>A skills change came in while the engine was busy: rediscover once the reply ends.</summary>
        private bool _skillReloadPending;
        /// <summary>The SKILL.md files (path, size, time) seen at the last list refresh: a reply that wrote one makes the engine rediscover.</summary>
        private string _skillFingerprint = "";
        /// <summary>A skill reload sent by POMP itself is running: its command output is not a chat notice.</summary>
        private int _skillReloadsRunning;
        private bool _mcpRestartRequired;
        private string? _toolsSession;
        private ToolsTicket? _toolsTicket;
        private OutputTicket? _mcpOutput;
        private bool _toolsCommandSeen;
        // Publishers on the frame, command and bridge threads read the current view inside this lock, so a stale snapshot is
        // never posted after a newer one. Lock order: this lock, then _stateLock (released), then the hub lock.
        private readonly object _resourcePublishLock = new object();
        private sealed class ToolsTicket
        {
            internal string Id = "", Session = ""; internal OmpConnection? Origin;
            /// <summary>User set/reset only: background catalog refreshes never lock the page.</summary>
            internal bool Visible;
            internal TaskCompletionSource<JObject> Completion = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        private sealed class OutputTicket { internal OmpConnection? Origin; internal string Server = ""; internal string? Text, Error; }
        private NativeMcpConfig? _runningMcpFiles;
        private bool _mcpEditedDuringLaunch;
        private void NoteMcpChangeLocked()
        {
            if (_bridgeState.State == BridgeState.Running) _mcpRestartRequired = true;
            else if (_bridgeState.State is BridgeState.Starting or BridgeState.Handshaking) _mcpEditedDuringLaunch = true;
        }
        private ToolsStatePayload ToolsView() { lock (_stateLock) return _toolsView; }
        private SkillsStatePayload SkillsView() { lock (_stateLock) return _skillsView; }
        private McpStatePayload McpView() { lock (_stateLock) return _mcpView; }
        private CatalogStatePayload CatalogView() { lock (_stateLock) return _catalogView; }
        private RulesStatePayload RulesView() { lock (_stateLock) return _rulesView; }
        private void PublishRules() { lock (_resourcePublishLock) _ui.Post(UiMessageTypes.RulesState, RulesView(), UiDelivery.State); }
        private RuleCatalog RuleFiles() { lock (_stateLock) return new RuleCatalog(_workingDirectory.Length == 0 ? Path.Combine(_environment.DataDirectory, "workspace") : _workingDirectory, _options.UserHome); }
        private void PublishTools() { lock (_resourcePublishLock) _ui.Post(UiMessageTypes.ToolsState, ToolsView(), UiDelivery.State); }
        private void PublishSkills() { lock (_resourcePublishLock) _ui.Post(UiMessageTypes.SkillsState, SkillsView(), UiDelivery.State); }
        private void PublishMcp() { lock (_resourcePublishLock) _ui.Post(UiMessageTypes.McpState, McpView(), UiDelivery.State); }
        private void PublishCatalog() { lock (_resourcePublishLock) _ui.Post(UiMessageTypes.CatalogState, CatalogView(), UiDelivery.State); }
        private string WorkingRoot()
        {
            lock (_stateLock)
            {
                // The real workspace is known even when startup stopped at its trust card.
                var launching = Volatile.Read(ref _launchTrustRoot);
                return launching.Length != 0 ? launching : _workingDirectory.Length != 0 ? _workingDirectory : _recoveryRoot.Length != 0 ? _recoveryRoot : Path.Combine(_environment.DataDirectory, "workspace");
            }
        }
        private PompCatalog CatalogFiles() => new PompCatalog(WorkingRoot(), _options.UserHome, OmpExtensionArguments.FindPackageDirectory(_environment.ExtensionDirectory), _logger);
        private SkillSwitchStore SkillSwitches() => new SkillSwitchStore(_environment.DataDirectory, this);
        /// <summary>
        /// The skill switches and the MCP files are shared by every conversation, each with its own engine: a change made through another
        /// conversation is applied to this one's engine as well. Called once by the constructor; Dispose calls
        /// <see cref="UnsubscribeSharedResources"/>.
        /// </summary>
        private void SubscribeSharedResources()
        {
            SkillSwitchStore.Changed += OnSharedSkillSwitchesChanged;
            NativeMcpConfig.Saved += OnSharedMcpSaved;
            ChatQuestionPreference.Changed += OnChatQuestionPreferenceChanged;
        }
        private void UnsubscribeSharedResources()
        {
            SkillSwitchStore.Changed -= OnSharedSkillSwitchesChanged;
            NativeMcpConfig.Saved -= OnSharedMcpSaved;
            ChatQuestionPreference.Changed -= OnChatQuestionPreferenceChanged;
        }
        // Both handlers run on the changing conversation's thread: they only hand over to the pool, so nothing of this session runs under
        // that conversation's locks (or this one's _stateLock) and nothing is thrown back at it.
        private void OnSharedSkillSwitchesChanged(string file, object? origin)
        {
            try
            {
                if (ReferenceEquals(origin, this) || Volatile.Read(ref _disposed) == 1) return;
                if (!string.Equals(file, SkillSwitchStore.FileOf(_environment.DataDirectory), StringComparison.OrdinalIgnoreCase)) return;
                Task.Run(() => ApplySharedSkillSwitches()).Forget(_logger, "shared skill switches");
            }
            catch (Exception ex) { _logger.Debug("Could not follow another conversation's skill change: " + ex.Message); }
        }
        private void ApplySharedSkillSwitches()
        {
            try
            {
                // A stopped engine reads the switches when it starts; only a running one needs its overlay rewritten and its list sent again.
                if (Volatile.Read(ref _disposed) == 1) return;
                if (IsAcp) { RefreshAcpBrief(); return; }
                if (_bridge.State != BridgeState.Running) return;
                RewriteLiveOverlay();
                if (Volatile.Read(ref _disposed) == 1)
                {
                    // Dispose removed the overlay while this wrote it again.
                    File.Delete(LiveOverlayPath());
                    return;
                }
                _commands.Enqueue(RefreshSkillsAsync);
            }
            catch (Exception ex) { _logger.Debug("Could not follow another conversation's skill change: " + ex.Message); }
        }
        private void OnSharedMcpSaved(IReadOnlyList<string> files, object? origin)
        {
            try
            {
                if (ReferenceEquals(origin, this) || Volatile.Read(ref _disposed) == 1) return;
                Task.Run(() => ApplySharedMcpChange(files)).Forget(_logger, "shared MCP change");
            }
            catch (Exception ex) { _logger.Debug("Could not follow another conversation's MCP change: " + ex.Message); }
        }
        private void ApplySharedMcpChange(IReadOnlyList<string> files)
        {
            try
            {
                if (Volatile.Read(ref _disposed) == 1) return;
                // Another workspace's project file is not this engine's; the user file is every engine's.
                if (!McpFiles().Reads(files)) return;
                lock (_stateLock)
                {
                    // A stopped engine loads the files when it starts; a running one keeps the servers it started with until it restarts.
                    NoteMcpChangeLocked();
                }
                if (Volatile.Read(ref _disposed) == 0) { RefreshMcp(); RefreshCatalog(); }
            }
            catch (Exception ex) { _logger.Debug("Could not follow another conversation's MCP change: " + ex.Message); }
        }
        /// <summary>The engine profile the extra arguments or the environment select (null = the default one); shared with the MCP file paths.</summary>
        private string? OmpProfile() => LaunchProfile(ArgumentSplitter.Split(_settings.ExtraArguments));
        private string? LaunchProfile(IReadOnlyList<string> args) => McpProfile(args,
            Environment.GetEnvironmentVariable("OMP_PROFILE") ?? Environment.GetEnvironmentVariable("PI_PROFILE"), _options.UserHome, Path.Combine(_environment.DataDirectory, "workspace"));
        internal static string? McpProfile(IReadOnlyList<string> args, string? inherited, string? home = null, string? launchDirectory = null)
        {
            // omp's profile-bootstrap: last global --profile wins; --alias names an alias, not a profile.
            string? profile = null, resume = null;
            for (var index = 0; index < args.Count; index++)
            {
                var arg = args[index];
                if (arg == "--") break;
                if (arg == "--profile" || arg.StartsWith("--profile=", StringComparison.Ordinal))
                {
                    if (arg == "--profile") profile = ++index < args.Count && !args[index].StartsWith("-", StringComparison.Ordinal) ? args[index] : null;
                    else profile = arg.Substring(10);
                    if (string.IsNullOrEmpty(profile)) throw new ArgumentException(PompLanguage.Pick("프로필 인수가 비어 있어요.", "The profile argument is empty."));
                }
                else if (arg is "--resume" or "--restore" or "--session" or "-r")
                {
                    if (index + 1 < args.Count && !string.IsNullOrEmpty(args[index + 1]) && !args[index + 1].StartsWith("-", StringComparison.Ordinal)) resume = args[++index];
                    else if (arg != "--restore") resume = null;
                }
                else if (arg.StartsWith("--resume=", StringComparison.Ordinal) || arg.StartsWith("--restore=", StringComparison.Ordinal) || arg.StartsWith("--session=", StringComparison.Ordinal))
                {
                    var value = arg.Substring(arg.IndexOf('=') + 1);
                    if (value.Length > 0) resume = value;
                }
                // These pinned launch flags consume even a flag-looking value. Optional and extension flags do not.
                else if (arg is "--alias" or "--cwd" or "--fork" or "--provider" or "--model" or "--smol" or "--slow" or "--preset" or "--prewalk-into" or "--plan-yolo-into" or "--api-key" or "--system-prompt" or "--system-prompt-template" or "--append-system-prompt" or "--agent-name" or "--provider-session-id" or "--prompt-cache-key" or "--session-dir" or "--session-id" or "--export" or "--config" or "--add-dir" or "--hook" or "--skill" or "--extension" or "-e" or "--trusted-extension" or "--plugin-dir" or "--mode" or "--goal" or "--max-time" or "--warn-cost" or "--max-cost" or "--service-tier" or "--spinner-interval" or "--max-fps" or "--motion" or "--prepaint" or "--models" or "--tools" or "--thinking" or "--skills" or "--only-mcp" or "--approval-mode") index++;
            }
            if (resume != null && launchDirectory != null && (resume.IndexOfAny(new[] { '/', '\\' }) >= 0 || resume.EndsWith(".jsonl", StringComparison.Ordinal)))
            {
                var profiles = Path.Combine(NativeMcpConfig.ConfigRoot(home), "profiles") + Path.DirectorySeparatorChar;
                var session = Path.GetFullPath(Path.Combine(launchDirectory, resume));
                if (session.StartsWith(profiles, StringComparison.OrdinalIgnoreCase))
                {
                    var last = session.IndexOf(Path.DirectorySeparatorChar, profiles.Length);
                    string? owner = null;
                    if (last > profiles.Length)
                    {
                        try { owner = NativeMcpConfig.NormalizeProfile(session.Substring(profiles.Length, last - profiles.Length)); }
                        catch (ArgumentException) { } // the engine does not infer a profile from an invalid folder name
                    }
                    if (owner != null)
                    {
                        if (profile != null && NativeMcpConfig.NormalizeProfile(profile) != owner)
                            throw new ArgumentException(PompLanguage.Pick("세션 파일과 요청한 프로필이 일치하지 않아요.", "The session file belongs to a different profile."));
                        return owner;
                    }
                }
            }
            return NativeMcpConfig.NormalizeProfile(profile ?? inherited);
        }
        /// <summary>The skill names the user's or the workspace's own omp config disables (<c>skill:&lt;name&gt;</c> entries).</summary>
        private HashSet<string> ConfigDisabledSkills(bool requireComplete = false)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var root = WorkingRoot();
                foreach (var layer in new[] { OmpConfigLayers.UserConfigPath(_options.UserHome, OmpProfile(), Path.Combine(_environment.DataDirectory, "workspace")), OmpConfigLayers.ProjectConfigPath(root) })
                    foreach (var entry in OmpConfigLayers.Read(layer, _logger, requireComplete).DisabledExtensions)
                        if (entry.StartsWith("skill:", StringComparison.Ordinal) && entry.Length > 6) names.Add(entry.Substring(6));
            }
            catch (Exception ex) when (!requireComplete && (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is System.Security.SecurityException)) { _logger.Warn("Could not read the omp skill configuration: " + ex.Message); }
            return names;
        }
        /// <summary>
        /// The skill names POMP itself switches off: catalog skills whose default is off (minus explicit ons)
        /// plus explicit offs. Built-ins and user skills default to on.
        /// </summary>
        private HashSet<string> EffectiveOffSkills(SkillSwitchStore.Overrides? overrides = null, IReadOnlyList<PompCatalog.BuiltinSkill>? builtins = null)
        {
            var off = new HashSet<string>(StringComparer.Ordinal);
            var current = overrides ?? SkillSwitches().Load();
            try
            {
                foreach (var skill in builtins ?? CatalogFiles().BuiltinSkills())
                    if (!skill.DefaultEnabled && !current.On.Contains(skill.Id)) off.Add(skill.Id);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is System.Security.SecurityException)
            {
                _logger.Warn("Could not read the bundled skills: " + ex.Message);
            }

            foreach (var name in current.Off) off.Add(name);
            off.ExceptWith(current.On);
            return off;
        }
        /// <summary>
        /// Writes the <c>--config</c> overlay: POMP's two skill folders followed by the user's and the workspace's own
        /// <c>skills.customDirectories</c> and the bundled catalog skills last, and POMP's effective off-set merged with
        /// the lower layers' <c>disabledExtensions</c> (an overlay array replaces the lower layers, so both must be merged
        /// or the user's own values would be wiped). A user's own copy of a catalog skill wins by directory order.
        /// Atomic, and safe to rewrite while the engine runs: omp watches the file and applies both keys without a restart.
        /// </summary>
        private void WriteOverlay(string overlayPath, string root, IReadOnlyList<string> hostTools, IReadOnlyList<string>? deniedTools, ComputerUseOptions? computer, string? worktreeBase)
        {
            var home = ToolResourceFiles.Home(_options.UserHome);
            var directories = new List<string> { Path.Combine(root, ".pomp", "skills"), Path.Combine(home, ".pomp", "skills") };
            var disabled = new List<string>();
            var seenDisabled = new HashSet<string>(StringComparer.Ordinal);
            var disabledProviders = new HashSet<string>(StringComparer.Ordinal);
            var hasRetryMaxRetries = false;
            foreach (var name in EffectiveOffSkills().OrderBy(n => n, StringComparer.Ordinal))
            {
                var entry = "skill:" + name;
                if (seenDisabled.Add(entry)) disabled.Add(entry);
            }

            foreach (var layer in new[] { OmpConfigLayers.UserConfigPath(_options.UserHome, OmpProfile(), Path.Combine(_environment.DataDirectory, "workspace")), OmpConfigLayers.ProjectConfigPath(root) })
            {
                var values = OmpConfigLayers.Read(layer, _logger, requireComplete: true);
                foreach (var directory in values.CustomDirectories) if (!directories.Contains(directory)) directories.Add(directory);
                foreach (var entry in values.DisabledExtensions) if (seenDisabled.Add(entry)) disabled.Add(entry);
                disabledProviders.UnionWith(values.DisabledProviders);
                hasRetryMaxRetries |= values.HasRetryMaxRetries;
            }

            try
            {
                var catalog = CatalogFiles().SkillsDirectory();
                if (catalog.Length > 0 && Directory.Exists(catalog) && !directories.Contains(catalog)) directories.Add(catalog);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is System.Security.SecurityException)
            {
                _logger.Warn("Could not add the bundled skills to the overlay: " + ex.Message);
            }

            var extendedContext = ExtendedContextSetting;
            var modelRoles = ModelRolesForOverlay();
            var toolNames = _packageLoaded ? hostTools.Concat(HostControlTools.PreApproved).ToList() : hostTools;
            OmpOverlayWriter.Write(overlayPath, toolNames, deniedTools, computer, directories, worktreeBase, disabled, DictationOptionsForOverlay(), textQuestionsOnly: !_questionPolicyInstalled, extendedContext: extendedContext, modelRoles: modelRoles, disabledProviders: disabledProviders, defaultMaxRetries: hasRetryMaxRetries ? (int?)null : OmpOverlayWriter.DefaultMaxRetries);
            if (_writtenExtendedContext.HasValue && _writtenExtendedContext.Value != extendedContext && _bridge.State == BridgeState.Running)
                RefreshContextPolicyAsync(_disposeCts.Token).Forget(_logger, "refresh model context window");
            _writtenExtendedContext = extendedContext;
            _writtenModelRoles = ModelRoleSettings.Fingerprint(modelRoles);
        }
        /// <summary>Switches one skill off or on (any source, including engine rows): stored, then the live overlay is rewritten.</summary>
        private void SetSkillEnabled(string name, bool enabled)
        {
            if (StoreSkillSwitch(name, enabled)) RewriteLiveOverlay();
        }
        /// <summary>Validate and persist the requested switch only. A caller holding a context lock must rewrite the overlay after releasing it.</summary>
        private bool StoreSkillSwitch(string name, bool? enabled, ISet<string>? expectedNames = null)
        {
            lock (_stateLock)
                if (!_skillsView.Skills.Any(s => s.Name == name && s.Source != "installed" && !s.Unreadable))
                    throw new InvalidOperationException(PompLanguage.Pick("목록에 없는 스킬이에요.", "This skill is not in the list."));
            // Validate the entire dependency chain before storing anything; config takes precedence over every switch.
            var names = enabled == true ? RequiresClosure(name) : new HashSet<string>(new[] { name }, StringComparer.Ordinal);
            if (expectedNames != null && !names.SetEquals(expectedNames))
                throw new InvalidOperationException(PompLanguage.Pick("스킬 요구 사항이 바뀌었어요. 다시 확인해 주세요.", "Skill requirements changed. Review the change again."));
            if (enabled == true)
            {
                var disabled = ConfigDisabledSkills(requireComplete: true);
                foreach (var member in names)
                    if (disabled.Contains(member))
                        throw new InvalidOperationException(PompLanguage.Pick(
                            "스킬을 켜려면 omp 설정 파일(config.yml)의 disabledExtensions에서 'skill:{0}'을 지워 주세요.",
                            "To enable this skill, remove 'skill:{0}' from disabledExtensions in the omp settings file (config.yml).",
                            member));
            }
            return enabled.HasValue ? SkillSwitches().SetMany(names, enabled.Value) : SkillSwitches().Reset(name);
        }
        /// <summary>The skill itself plus every catalog skill it requires, transitively (cycle-safe).</summary>
        private HashSet<string> RequiresClosure(string name)
        {
            var closure = new HashSet<string>(StringComparer.Ordinal) { name };
            try
            {
                var catalog = CatalogFiles().Load().Where(e => e.Kind == "skill").ToDictionary(e => e.Id, e => e.Requires, StringComparer.Ordinal);
                var queue = new Queue<string>(new[] { name });
                while (queue.Count > 0 && closure.Count <= PompCatalog.MaxEntries)
                    if (catalog.TryGetValue(queue.Dequeue(), out var requires))
                        foreach (var id in requires)
                            if (closure.Add(id)) queue.Enqueue(id);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is System.Security.SecurityException)
            {
                _logger.Warn("Could not read the catalog requirements: " + ex.Message);
            }

            return closure;
        }
        private readonly object _overlayRewriteLock = new object();
        private bool? _writtenExtendedContext; // guarded by _overlayRewriteLock for both startup and live writes
        private string? _writtenModelRoles; // guarded by _overlayRewriteLock for both startup and live writes
        private bool ExtendedContextSetting => (_settings as IModelContextSettings)?.ExtendedContext ?? false;
        private IReadOnlyDictionary<string, string> ModelRolesForOverlay() => (_settings as IModelRoleSettings)?.ModelRoles ?? ModelRoleSettings.Empty;

        private void ApplyExtendedContextSetting()
        {
            lock (_overlayRewriteLock)
            {
                if (!_writtenExtendedContext.HasValue || _writtenExtendedContext.Value == ExtendedContextSetting || _bridge.State != BridgeState.Running) return;
                try { RewriteLiveOverlay(); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _logger.Warn("Could not update the model context setting: " + ex.Message); }
            }
        }

        private void ApplyModelRoleSettings()
        {
            lock (_overlayRewriteLock)
            {
                var current = ModelRoleSettings.Fingerprint(ModelRolesForOverlay());
                if (_writtenModelRoles == null || _writtenModelRoles == current || _bridge.State != BridgeState.Running) return;
                try { RewriteLiveOverlay(); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _logger.Warn("Could not update the model role settings: " + ex.Message); }
            }
        }

        private async Task RefreshContextPolicyAsync(CancellationToken token)
        {
            // omp debounces overlay changes (200 ms). A same-model window change does not emit model_changed.
            // Ask for the engine's actual capacity even in an idle tab; later turns refresh it as usual.
            await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            RequestInfoRefresh();
        }
        private string LiveOverlayPath() => Path.Combine(Path.GetFullPath(_environment.DataDirectory), "omp", "pomp-overlay-" + _engineKey + ".yml");
        private void RewriteLiveOverlay()
        {
            // One rewrite at a time (the command queue, a settings change and another conversation's change can all ask): each reads the
            // switches and options inside the lock, so the last file written never holds older values than an earlier one.
            lock (_overlayRewriteLock)
            {
                var root = WorkingRoot();
                var hostTools = _registry.GetDefinitions().Select(definition => definition.Name).ToList();
                var blockNetwork = _settings.BlockOmpNetworkTools;
                ComputerUseOptions computer;
                lock (_computerLock) computer = _computerOptions;
                var extensionArguments = _settings.LoadOmpExtensions ? OmpExtensionArguments.Build(_environment.ExtensionDirectory ?? string.Empty) : Array.Empty<string>();
                var worktreeBase = extensionArguments.Count > 0 && OmpExtensionArguments.ContainsModule(_environment.ExtensionDirectory, "./extensions/teams.ts") ? ProjectData.Folder(root, "wt") : null;
                WriteOverlay(LiveOverlayPath(), root, hostTools, blockNetwork ? OmpNetworkTools.Names : null, computer, worktreeBase);
            }
        }
        // ui/ready holds the hub lock while taking the session snapshot: never take the hub lock under _stateLock.
        private bool ResourcesBusy() { var pending = _ui.PendingRequestCount > 0; lock (_stateLock) return pending || ResourcesBusyLocked(); }
        private bool ResourcesBusyLocked() => _turns.Count > 0 || _info.IsStreaming || _sessionSwitchUncertain || inlineSlot.CurrentCount == 0;
        private static string ResourceBusyMessage() => PompLanguage.Pick("응답이나 승인 요청이 진행 중이에요.", "A reply or approval request is in progress.");
        // These files supply future prompts. A write still needs an unambiguous session.
        private void RequireResourceScope()
        {
            lock (_stateLock) if (_sessionSwitchUncertain) throw new InvalidOperationException(ResourceBusyMessage());
        }
        private SkillCatalog SkillFiles() => new SkillCatalog(WorkingRoot(), _options.UserHome);
        private NativeMcpConfig McpFiles()
        {
            return new NativeMcpConfig(WorkingRoot(), _options.UserHome, OmpProfile(), Path.Combine(_environment.DataDirectory, "workspace"));
        }
        private void QueueResourceCommand(UiMessage message, string reply, Func<JObject, Task> handler)
        {
            var payload = message.Payload ?? new JObject();
            // Reading a list or one file for the editor stays allowed while a reply runs; changes wait.
            var reject = ResourcesBusy() && (reply == UiMessageTypes.ToolsReply || payload.GetString("action") is not ("refresh" or "read" or "get"));
            if (reject) _ui.Post(reply, new UiCommandReplyPayload { RequestId = payload.GetString("requestId") ?? "", Ok = false, Error = ResourceBusyMessage() }, UiDelivery.State);
            else _commands.Enqueue(() => handler(payload));
        }
        private async Task HandleToolsAsync(JObject payload)
        {
            var requestId = payload.GetString("requestId") ?? ""; string? error = null; var preset = false;
            try
            {
                var command = new UiMessage("", payload).PayloadAs<ToolsCommandPayload>() ?? throw new ArgumentException();
                preset = command.Action is "savePreset" or "deletePreset";
                if (!preset && command.Action is not ("refresh" or "set" or "reset")) throw new ArgumentException(PompLanguage.Pick("알 수 없는 도구 동작이에요.", "Unknown tools action."));
                if (ResourcesBusy()) throw new InvalidOperationException(ResourceBusyMessage());
                if (preset) ChangeToolPreset(command);
                else await SendToolsAsync(command.Action, command.Active).ConfigureAwait(false);
            }
            catch (Exception ex) { error = ResourceError(ex); }
            // Also after a refusal: the page then shows the preset and the roles as the files hold them now.
            if (preset) PublishChangedRoster();
            _ui.Post(UiMessageTypes.ToolsReply, new UiCommandReplyPayload { RequestId = requestId, Ok = error == null, Error = error }, UiDelivery.State);
            // The defaults of this conversation come from its role's file, which the preset may have changed.
            if (preset && error == null)
                try { await SendToolsAsync("refresh").ConfigureAwait(false); }
                catch (Exception ex) { _logger.Debug("Could not refresh the tool defaults: " + ResourceError(ex)); }
        }
        private void ChangeToolPreset(ToolsCommandPayload command)
        {
            // An ACP conversation lists that client's own tool names, which no role file can hold.
            if (IsAcp) throw new InvalidOperationException(PompLanguage.Pick("Antigravity 대화에서는 프리셋을 저장할 수 없어요.", "Presets cannot be saved from an Antigravity conversation."));
            var roster = GetAgentRoster();
            if (command.Action == "deletePreset") { roster.DeleteToolPreset(command.Name, command.ExpectedHash); return; }
            HashSet<string> known;
            lock (_stateLock)
            {
                if (!_toolsView.Available || _toolsView.SessionId != _info.SessionId) throw new InvalidOperationException(PompLanguage.Pick("도구 선택을 사용할 수 없어요.", "Tool selection is unavailable."));
                known = new HashSet<string>(_toolsView.Tools.Select(tool => tool.Name), StringComparer.Ordinal);
            }
            if (command.Active == null || command.Active.Any(name => name == null || !known.Contains(name))) throw new ArgumentException(PompLanguage.Pick("도구 선택이 올바르지 않아요.", "The tool selection is invalid."));
            roster.SaveToolPreset(command.Name, command.Active, known, command.ExpectedHash);
        }
        private async Task SendToolsAsync(string action, IReadOnlyList<string>? active = null)
        {
            if (IsAcp)
            {
                HandleAcpTools(action, active);
                return;
            }
            ToolsTicket ticket;
            lock (_stateLock)
            {
                if (_bridgeState.State != BridgeState.Running || _epochConnection == null) throw new InvalidOperationException(PompLanguage.Pick("연결되어 있지 않아요.", "Not connected."));
                ticket = new ToolsTicket { Id = Guid.NewGuid().ToString("N"), Session = _info.SessionId ?? "", Origin = _epochConnection, Visible = action != "refresh" };
            }
            try { await RequireEngineCommandsAsync(ticket.Origin, _disposeCts.Token, "pomp-tools").ConfigureAwait(false); }
            catch
            {
                lock (_stateLock) _toolsView = new ToolsStatePayload { SessionId = _info.SessionId, Message = PompLanguage.Pick("도구 선택을 사용할 수 없어요.", "Tool selection is unavailable.") };
                PublishTools(); throw;
            }
            if (ResourcesBusy()) throw new InvalidOperationException(ResourceBusyMessage());
            lock (_stateLock)
            {
                if (ResourcesBusyLocked() || ticket.Session != _info.SessionId || !ReferenceEquals(ticket.Origin, _epochConnection)) throw new InvalidOperationException(ResourceBusyMessage());
                if (action == "set" && (active == null || active.Any(n => n == null || !_toolsView.Tools.Any(t => t.Name == n)))) throw new ArgumentException(PompLanguage.Pick("도구 선택이 올바르지 않아요.", "The tool selection is invalid."));
                _toolsTicket = ticket;
                if (ticket.Visible) _toolsView = new ToolsStatePayload { SessionId = _info.SessionId, Tools = _toolsView.Tools, Available = _toolsView.Available, Pending = true, Message = _toolsView.Message };
            }
            if (ticket.Visible) PublishTools();
            try
            {
                var input = action == "set" ? "set " + new JArray(active!).ToString(Formatting.None) : action == "reset" ? "reset" : "list";
                var response = await ticket.Origin!.SendCommandAsync(OmpCommands.Prompt("/pomp-tools " + input + " --request " + ticket.Id), TimeSpan.FromSeconds(10), _disposeCts.Token).ConfigureAwait(false);
                if (!response.Success) throw new InvalidOperationException(PompLanguage.Pick("도구 선택을 적용하지 못했어요.", "Tool selection could not be applied."));
                // The engine acknowledges the command before it has necessarily run it: on a busy PC the result comes seconds later.
                if (!await AsyncUtil.WaitForAsync(ticket.Completion.Task, TimeSpan.FromSeconds(15)).WithCancellation(_disposeCts.Token).ConfigureAwait(false)) throw new TimeoutException(PompLanguage.Pick("도구 선택 결과가 오지 않았어요.", "Tool selection did not return a result."));
                var result = await ticket.Completion.Task.ConfigureAwait(false);
                if (result.GetString("error") is string engineError) throw new InvalidOperationException(Bound(engineError, 500));
                if (result.GetBool("available") != true) throw new InvalidOperationException(PompLanguage.Pick("도구 선택을 사용할 수 없어요.", "Tool selection is unavailable."));
            }
            finally
            {
                lock (_stateLock)
                {
                    if (_toolsTicket == ticket) _toolsTicket = null;
                    _toolsView = new ToolsStatePayload { SessionId = _toolsView.SessionId, Tools = _toolsView.Tools, Available = _toolsView.Available, Pending = false, Message = _toolsView.Message };
                }
                PublishTools();
            }
        }
        private ISet<string>? AcpDisabledToolsSnapshot()
        {
            lock (_stateLock)
            {
                if (IsAcp)
                    return _acpDisabledTools.Count == 0 ? null : new HashSet<string>(_acpDisabledTools, StringComparer.OrdinalIgnoreCase);
                if (_toolsView.Available && _toolsView.SessionId != null && _toolsView.SessionId == _info.SessionId)
                {
                    var disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var tool in _toolsView.Tools)
                        if (!tool.Active) disabled.Add(tool.Name);
                    foreach (var group in _toolsView.Tools.Where(t => t.Group == "mcp" && !string.IsNullOrEmpty(t.Server))
                        .GroupBy(t => t.Server!, StringComparer.OrdinalIgnoreCase))
                        if (group.All(t => !t.Active)) disabled.Add(McpToggle + group.Key);
                    return disabled.Count == 0 ? null : disabled;
                }
                return null;
            }
        }

        /// <summary>A whole MCP server in the tool selection: this and its name.</summary>
        private const string McpToggle = "mcp:";

        /// <summary>What the conversation's tool selection leaves out, by omp's tool names; a whole MCP server as "mcp:&lt;name&gt;".</summary>
        private HashSet<string> WorkerDisabledTools()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (AcpDisabledToolsSnapshot() is not { } disabled) return names;
            names.UnionWith(disabled);
            if (!IsAcp) return names;
            // One row of an Antigravity conversation's list stands for several omp tools.
            foreach (var name in disabled)
                names.UnionWith(name switch
                {
                    "read" => new[] { "find", "grep", "glob", "ls", "lsp", "search", "code_search", "ast_grep", "ast_grep_search" },
                    "edit" => new[] { "apply_patch", "ast_edit", "notebook" },
                    "bash" => new[] { "exec", "eval", "python", "terminal", "debug" },
                    "web_search" => new[] { "fetch", "web_fetch" },
                    "todo" => new[] { "todo_write" },
                    _ => Array.Empty<string>(),
                });
            return names;
        }

        private bool WorkerToolDisabled(string tool)
        {
            var disabled = WorkerDisabledTools();
            if (disabled.Contains(tool)) return true;
            if (disabled.Count == 0 || !tool.StartsWith("mcp__", StringComparison.Ordinal)) return false;
            string[] servers;
            lock (_stateLock) servers = _mcpView.Servers.Select(server => server.Name).ToArray();
            return McpServerOf(tool, servers) is string owner && disabled.Contains(McpToggle + owner);
        }

        private static readonly (string Name, string Group, string Description, string ProbeAgy)[] AcpBuiltinTools =
        {
            ("read", "files", "Read files and search the workspace", "read_file"),
            ("write", "edit", "Create or overwrite files", "write_file"),
            ("edit", "edit", "Modify existing files", "edit_file"),
            ("bash", "exec", "Run shell commands", "run_command"),
            ("web_search", "web", "Search the web", "search_web"),
            ("subagent", "agents", "Delegate work to subagents", "invoke_subagent"),
            ("ask", "agents", "Ask clarifying questions", "ask_question"),
            ("todo", "planning", "Track task progress", "update_steps"),
        };

        private void HandleAcpTools(string action, IReadOnlyList<string>? active)
        {
            AcpClient? client;
            string? sessionId;
            lock (_stateLock)
            {
                if (ChatBridgeState != BridgeState.Running || _acpClient == null)
                    throw new InvalidOperationException(PompLanguage.Pick("연결되어 있지 않아요.", "Not connected."));
                client = _acpClient;
                sessionId = _info.SessionId;
            }
            var policy = AcpCurrentRolePolicy(client);
            var readOnlyRun = AutomationApprovalBlock() != null;
            var emptyArgs = new JObject();
            var candidates = new List<ToolSelectionPayload>();
            foreach (var item in AcpBuiltinTools)
            {
                if (policy.CheckRoleAndToggles(item.ProbeAgy, null, emptyArgs, readOnlyRun, null) != null) continue;
                candidates.Add(new ToolSelectionPayload { Name = item.Name, Group = item.Group, Description = item.Description, DefaultActive = true });
            }
            foreach (var def in _registry.GetDefinitions())
            {
                if (def.Hidden == true || def.Name == Pomp.Tools.HostToolNames.RemoveProjectFile) continue;
                if (!Pomp.Tools.HostToolNames.All.Contains(def.Name) && def.Name is not ("search_codebase" or "build_codebase_context") && !AcpMcpServer.IsChatOnlyHostTool(def.Name)) continue;
                if (!policy.AllowsHostTool(def.Name, readOnlyRun, null)) continue;
                candidates.Add(new ToolSelectionPayload
                {
                    Name = def.Name,
                    Group = def.Name == "request_goal_run" ? "planning" : "host",
                    Description = Bound(new string((def.Description ?? "").Where(c => !char.IsControl(c)).ToArray()), 200),
                    DefaultActive = true,
                });
            }
            List<McpServerPayload> mcpServers;
            lock (_stateLock) mcpServers = _mcpView.Servers.ToList();
            foreach (var server in mcpServers.Where(s => s.Enabled && string.IsNullOrEmpty(s.Error) &&
                !string.Equals(s.Name, Pomp.AgentClients.AcpMcpServer.Name, StringComparison.OrdinalIgnoreCase))
                .GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
            {
                var probe = new JObject { ["server"] = server.Name, ["tool"] = "tool" };
                if (policy.CheckRoleAndToggles("call_mcp_tool", null, probe, readOnlyRun, null) != null) continue;
                candidates.Add(new ToolSelectionPayload
                {
                    Name = McpToggle + server.Name,
                    Group = "mcp",
                    Server = server.Name,
                    Description = Bound(server.Command ?? server.Url ?? server.Name, 200),
                    DefaultActive = true,
                });
            }
            var known = new HashSet<string>(candidates.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
            lock (_stateLock)
            {
                if (action == "reset")
                {
                    _acpDisabledTools.Clear();
                }
                else if (action == "set")
                {
                    if (active == null || active.Any(n => n == null || !known.Contains(n)))
                        throw new ArgumentException(PompLanguage.Pick("도구 선택이 올바르지 않아요.", "The tool selection is invalid."));
                    var selected = new HashSet<string>(active, StringComparer.OrdinalIgnoreCase);
                    _acpDisabledTools.Clear();
                    foreach (var name in known)
                        if (!selected.Contains(name)) _acpDisabledTools.Add(name);
                }
                foreach (var row in candidates) row.Active = !_acpDisabledTools.Contains(row.Name);
                var ordered = candidates.OrderBy(t => t.Group, StringComparer.Ordinal).ThenBy(t => t.Server, StringComparer.Ordinal).ThenBy(t => t.Name, StringComparer.Ordinal).ToList();
                _toolsSession = sessionId;
                _toolsView = new ToolsStatePayload { SessionId = sessionId, Tools = ordered, Available = true, Pending = false };
            }
            PublishTools();
            if (action != "refresh") RefreshAcpBrief();
        }

        private bool HandleToolsNotification(string? message, OmpConnection? origin)
        {
            if (message == null || !message.StartsWith(ToolsResultPrefix, StringComparison.Ordinal)) return false;
            // Consume malformed and late notifications too: management data never belongs in the transcript.
            // No tool count limit; the notification only has to fit the engine bridge's line (8 MiB).
            if (message.Length > 6 * 1024 * 1024) return true;
            try
            {
                SessionInfoPayload? ultra;
                var result = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(message.Substring(ToolsResultPrefix.Length))));
                lock (_stateLock)
                {
                    if (origin == null || origin.IsClosed || !ReferenceEquals(origin, _epochConnection)) return true;
                    var session = result.GetString("sessionId"); if (session != null && _info.SessionId != null && session != _info.SessionId) return true;
                    var id = result.GetString("id");
                    if (!string.IsNullOrEmpty(id) && (_toolsTicket == null || _toolsTicket.Id != id || !ReferenceEquals(_toolsTicket.Origin, origin))) return true;
                    var active = ToolNames(result["active"]); var defaults = ToolNames(result["defaults"]); var startup = result["startup"] is JArray ? ToolNames(result["startup"]) : defaults;
                    var host = new HashSet<string>(_registry.GetDefinitions().Concat(HostControlTools.NativeDefinitions(_environment is IDesktopControl)).Select(t => t.Name), StringComparer.Ordinal);
                    var servers = _mcpView.Servers.Select(s => s.Name).Distinct().OrderByDescending(s => s.Length).ToArray();
                    var rows = (result["all"] as JArray ?? throw new JsonException()).OfType<JObject>().Where(t => PlainToolName(t.GetString("name"))).GroupBy(t => t.GetString("name")!, StringComparer.Ordinal).Select(group =>
                    {
                        var tool = group.First(); var name = tool.GetString("name")!; var server = McpServerOf(name, servers);
                        var kind = host.Contains(name) ? (name == "request_goal_run" ? "planning" : "host")
                            : tool.GetString("source") == "mcp" || name.StartsWith("mcp__", StringComparison.Ordinal) ? "mcp"
                            : BuiltinToolGroup(name);
                        return new ToolSelectionPayload { Name = name, Group = kind, Server = kind == "mcp" ? server : null, Description = Bound(new string((tool.GetString("description") ?? "").Where(c => !char.IsControl(c)).ToArray()), 200), Active = active.Contains(name), DefaultActive = defaults.Contains(name), StartupActive = startup.Contains(name) == defaults.Contains(name) ? null : startup.Contains(name) };
                    }).OrderBy(t => t.Group, StringComparer.Ordinal).ThenBy(t => t.Server, StringComparer.Ordinal).ThenBy(t => t.Name, StringComparer.Ordinal).ToList();
                    _toolsSession = session ?? _info.SessionId;
                    // The page already explains the per-conversation defaults; Message is kept for exceptional states only.
                    _toolsView = new ToolsStatePayload { SessionId = _toolsSession, Tools = rows, Available = result.GetBool("available") == true, Pending = _toolsTicket?.Visible == true };
                    // No count limit: every tool stays (Apply sends the names of all of them). A message that would pass the UI hub's size leaves out the
                    // descriptions of the last tools instead.
                    long toolsBytes = StateBudget.Bytes(new UiMessage(UiMessageTypes.ToolsState, _toolsView));
                    for (var index = rows.Count - 1; index >= 0 && toolsBytes > StateBudget.Limit; index--)
                    {
                        toolsBytes -= System.Text.Encoding.UTF8.GetByteCount(rows[index].Description ?? "");
                        rows[index].Description = null;
                    }
                    ultra = PublishUltraAvailabilityLocked();
                    if (!string.IsNullOrEmpty(id)) _toolsTicket?.Completion.TrySetResult(result);
                }
                PublishTools();
                if (ultra != null) PostSessionInfo(ultra);
                // An Antigravity model on this conversation follows the same selection: its Ultra and its brief depend on it.
                if (AcpSelected) RefreshAcpBrief();
            }
            catch (Exception ex) when (ex is FormatException or JsonException or InvalidCastException or ArgumentException) { _logger.Debug("Ignored malformed tool-selection result."); }
            return true;
        }
        /// <summary>
        /// Whether the current conversation can call <c>read_buffer</c>, so a composed prompt names it only then: the engine's tool snapshot of
        /// this conversation (its enabled tools; an agent conversation has its role's tools only, docs/architecture.md §8.8), or,
        /// before a snapshot of this conversation arrived, whether the host offers the tool.
        /// </summary>
        private bool CanReadBuffer()
        {
            lock (_stateLock)
            {
                if (_toolsView.Available && _toolsView.SessionId != null && _toolsView.SessionId == _info.SessionId)
                    return _toolsView.Tools.Any(t => t.Name == Pomp.Tools.HostToolNames.ReadBuffer && t.Active);
            }
            return _registry.TryGet(Pomp.Tools.HostToolNames.ReadBuffer, out _);
        }
        private static bool PlainToolName(string? name) => name != null && name.Length is > 0 and <= 256 && !name.Any(char.IsControl);
        private static HashSet<string> ToolNames(JToken? value) => value is JArray array ? new HashSet<string>(array.Where(t => t.Type == JTokenType.String).Select(t => (string)t!).Where(PlainToolName), StringComparer.Ordinal) : throw new JsonException();
        internal static string? McpServerOf(string name, IEnumerable<string> servers)
        {
            foreach (var server in servers.OrderByDescending(s => s.Length))
            {
                var normalized = System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(server.ToLowerInvariant(), "[^a-z0-9_]+", "_"), "_+", "_").Trim('_');
                if (normalized.Length == 0) normalized = "server";
                if (name.StartsWith("mcp__" + normalized + "_", StringComparison.Ordinal)) return server;
            }
            if (!name.StartsWith("mcp__", StringComparison.Ordinal)) return null;
            var remainder = name.Substring(5); var alias = remainder.IndexOf("__", StringComparison.Ordinal); var separator = alias >= 0 ? alias : remainder.IndexOf('_');
            return separator > 0 ? remainder.Substring(0, separator) : null;
        }
        internal static string BuiltinToolGroup(string name) => name switch
        {
            "read" or "find" or "grep" or "ls" or "glob" or "search" or "code_search" or "lsp" or "ast_grep" or "ast_grep_search" => "files",
            "edit" or "write" or "apply_patch" or "notebook" or "ast_edit" => "edit",
            "bash" or "exec" or "eval" or "python" or "terminal" or "debug" => "exec",
            "web_search" or "fetch" or "web_fetch" or "browser" => "web",
            "task" or "agent" or "subagent" or "send_message" or "agent_message" or "wait" or "ask" => "agents",
            "goal" or "todo" or "todo_write" or "enter_plan_only" => "planning",
            "init_experiment" or "run_experiment" or "log_experiment" or "update_notes" => "autoresearch",
            _ => "other"
        };
        private async Task RefreshSkillsAsync()
        {
            var installed = new SkillsStatePayload();
            if (_installedSkills != null) try { installed = await _installedSkills.ViewAsync(_disposeCts.Token).ConfigureAwait(false); } catch (Exception ex) { installed.Diagnostics.Add(ResourceError(ex)); }
            JArray commands; lock (_stateLock) commands = _engineSkills;
            var overrides = SkillSwitches().Load();
            var builtins = CatalogFiles().BuiltinSkills();
            var off = EffectiveOffSkills(overrides, builtins);
            var files = SkillFiles();
            string fingerprint;
            lock (_stateLock) fingerprint = _skillFingerprint;
            if (fingerprint.Length == 0) try { fingerprint = files.Fingerprint(); } catch (Exception ex) { _logger.Debug("Could not check the skill folders: " + ex.Message); }
            string? ompAgent = null;
            try { ompAgent = NativeMcpConfig.AgentDirectory(_options.UserHome, OmpProfile(), Path.Combine(_environment.DataDirectory, "workspace")); }
            catch (ArgumentException ex) { _logger.Debug("Could not resolve the omp agent folder: " + ex.Message); }
            var catalog = files.View(commands, installed.Skills, builtins, off, ConfigDisabledSkills(), ompAgentDirectory: ompAgent);
            foreach (var row in catalog.Skills)
                row.Overridden = row.Source != "installed" && !row.Unreadable && (overrides.On.Contains(row.Name) || overrides.Off.Contains(row.Name));
            catalog.Diagnostics.AddRange(installed.Diagnostics.Take(Math.Max(0, 20 - catalog.Diagnostics.Count)));
            lock (_stateLock)
            {
                // A disconnect or newer command catalog wins over a slow installed-provider/filesystem refresh.
                if (!ReferenceEquals(commands, _engineSkills)) { _commands.Enqueue(RefreshSkillsAsync); return; }
                // The engine discovered the skills when it started: the first look is its baseline; later only a reload moves it.
                _skillsView = catalog; if (_skillFingerprint.Length == 0) _skillFingerprint = fingerprint;
            }
            PublishSkills();
            RefreshAcpBrief();
        }
        private async Task HandleSkillsAsync(JObject payload)
        {
            var id = payload.GetString("requestId") ?? ""; string? error = null; ResourceDocumentPayload? document = null;
            var engineReload = false;
            try
            {
                var command = new UiMessage("", payload).PayloadAs<SkillsCommandPayload>() ?? throw new ArgumentException(); string? open = null;
                if (command.Action != "refresh" && command.Action != "read" && ResourcesBusy()) throw new InvalidOperationException(ResourceBusyMessage());
                // The dialog is modal over VS and may stay open a while: it answers on its own, outside the command queue.
                if (command.Action == "pick") { PickSkillImportAsync(id).Forget(_logger, "skill import picker"); return; }
                // Every change and the refresh button make the engine rediscover its skills: a new file is usable at once.
                engineReload = command.Action is "refresh" or "create" or "import" or "update" or "delete";
                // Created and imported files are edited in the page now; only the explicit open action opens the VS editor.
                if (command.Action == "create") SkillFiles().Create(command.Scope ?? "", command.Name ?? "", command.Description ?? "", command.Body);
                else if (command.Action == "import") ImportPickedSkill(command.Scope ?? "", command.Ticket);
                else if (command.Action == "update") SkillFiles().Update(command.Scope ?? "", command.Name ?? "", command.ExpectedHash, command.Description, command.Body, command.Content);
                else if (command.Action == "read")
                {
                    if (command.Scope is "project" or "user") document = SkillFiles().Document(command.Scope, command.Name ?? "");
                    else
                    {
                        // A built-in or installed row (copied into the user's own skills) comes from the verified package path.
                        SkillInfoPayload[] rows;
                        lock (_stateLock) rows = _skillsView.Skills.Where(s => s.Name == command.Name && s.Source is "omp" or "installed" or "pomp" && (command.Scope == null || command.Scope == s.Source) && s.File != null).ToArray();
                        if (rows.Length != 1) throw new InvalidOperationException(PompLanguage.Pick("읽을 수 있는 스킬 파일을 찾지 못했어요.", "No unambiguous skill file is available to read."));
                        document = rows[0].Source == "pomp" ? SkillCatalog.DocumentOf(rows[0].File!, rows[0].Name) : SkillCatalog.ReadOnlyDocument(rows[0].File!);
                    }
                }
                else if (command.Action == "delete") SkillFiles().Delete(command.Scope ?? "", command.Name ?? "", command.ExpectedHash);
                else if (command.Action is "enable" or "disable") SetSkillEnabled(command.Name ?? "", command.Action == "enable");
                else if (command.Action == "open")
                {
                    await RefreshSkillsAsync().ConfigureAwait(false); SkillInfoPayload[] rows;
                    lock (_stateLock) rows = _skillsView.Skills.Where(s => s.Name == command.Name && (command.Scope == null ? s.Source is "omp" or "installed" or "pomp" : s.Source == command.Scope)).ToArray();
                    if (rows.Length != 1 || rows[0].File == null) throw new InvalidOperationException(PompLanguage.Pick("열 수 있는 스킬 파일을 찾지 못했어요.", "No unambiguous skill file is available to open.")); open = rows[0].File;
                }
                else if (command.Action != "refresh") throw new ArgumentException(PompLanguage.Pick("알 수 없는 스킬 동작이에요.", "Unknown skills action."));
                if (engineReload)
                {
                    if (command.Action == "refresh" && _bridge.State == BridgeState.Running) RewriteLiveOverlay();
                    try { await ReloadEngineSkillsAsync().ConfigureAwait(false); }
                    catch (Exception ex) when (command.Action != "refresh" && (ex is InvalidOperationException || ex is IOException || ex is TimeoutException))
                    {
                        throw new InvalidOperationException(PompLanguage.Pick("파일 변경은 저장했지만 엔진이 스킬을 다시 불러오지 못했어요. 새로 고침으로 다시 시도하세요.", "The file change was saved, but the engine could not reload skills. Refresh to try again."), ex);
                    }
                }
                if (command.Action != "read" && command.Action != "open") await RefreshSkillsAsync().ConfigureAwait(false);
                if (open != null)
                {
                    ProjectData.CheckDirectPath(open);
                    if (!File.Exists(open)) throw new FileNotFoundException(PompLanguage.Pick("스킬 파일이 더 이상 없어요.", "The skill file no longer exists."));
                    var opened = await AdapterGuard.TryRunAsync(token => _adapters.Editor.OpenDocumentAsync(open, null, token), _options.AdapterTimeout, _logger, "open skill", _disposeCts.Token).ConfigureAwait(false);
                    if (!opened.Succeeded || !opened.Value) throw new InvalidOperationException(PompLanguage.Pick("스킬 파일을 VS 편집기에서 열지 못했어요.", "Could not open the skill in the VS editor."));
                }
            }
            catch (Exception ex)
            {
                error = ResourceError(ex);
                if (engineReload) await RefreshSkillsAsync().ConfigureAwait(false);
            }
            _ui.Post(UiMessageTypes.SkillsReply, new UiCommandReplyPayload { RequestId = id, Ok = error == null, Error = error, Document = error == null ? document : null }, UiDelivery.State);
        }
        /// <summary>skills pick: the host's open-file dialog, then a preview of what import would copy (no reply field when it was closed).</summary>
        private async Task PickSkillImportAsync(string requestId)
        {
            string? error = null; SkillImportPreviewPayload? preview = null;
            var scopeRoot = WorkingRoot();
            long generation;
            lock (_stateLock) { generation = ++_skillPickGeneration; _skillImport = null; }
            try
            {
                if (!(_environment is IPompFilePicker picker)) throw new InvalidOperationException(PompLanguage.Pick("파일을 고를 수 없어요.", "Choosing a file is not available."));
                var root = await TryGetWorkspaceRootAsync().ConfigureAwait(false);
                var files = await picker.PickFilesAsync(root, PompLanguage.Pick("가져올 스킬 파일", "Skill file to import"),
                    PompLanguage.Pick("스킬 (SKILL.md, *.md)|SKILL.md;*.md", "Skills (SKILL.md, *.md)|SKILL.md;*.md"), false, _disposeCts.Token).ConfigureAwait(false);
                if (files.Count == 1)
                {
                    var plan = SkillCatalog.PlanImport(files[0]);
                    var ticket = Guid.NewGuid().ToString("N");
                    lock (_stateLock)
                    {
                        if (generation != _skillPickGeneration || scopeRoot != WorkingRoot()) throw new InvalidOperationException(PompLanguage.Pick("가져올 파일을 다시 골라 주세요.", "Choose the file to import again."));
                        _skillImport = (ticket, scopeRoot, plan);
                    }
                    preview = new SkillImportPreviewPayload { Ticket = ticket, Name = plan.Name, Description = plan.Description, File = plan.File, Files = plan.Files, Bytes = plan.Bytes };
                }
            }
            catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested) { return; }
            catch (Exception ex) { error = ResourceError(ex); }
            _ui.Post(UiMessageTypes.SkillsReply, new UiCommandReplyPayload { RequestId = requestId, Ok = error == null, Error = error, SkillImport = preview }, UiDelivery.State);
        }
        /// <summary>skills import: the picked file is read again (it may have changed since the preview) and copied into the scope.</summary>
        private void ImportPickedSkill(string scope, string? ticket)
        {
            (string Ticket, string Root, SkillCatalog.ImportPlan Plan)? picked;
            lock (_stateLock) picked = _skillImport;
            if (picked == null || string.IsNullOrEmpty(ticket) || picked.Value.Ticket != ticket || picked.Value.Root != WorkingRoot()) throw new InvalidOperationException(PompLanguage.Pick("가져올 파일을 다시 골라 주세요.", "Choose the file to import again."));
            SkillFiles().Import(scope, picked.Value.Plan);
            lock (_stateLock) if (_skillImport?.Ticket == ticket) _skillImport = null;
        }
        /// <summary>
        /// Makes the engine rediscover its skills and file commands without breaking the prompt cache or invoking a model, so a skill
        /// file written by the page, the model or by hand is usable without a restart. While a reply or request runs it waits for the reply's end.
        /// </summary>
        private async Task ReloadEngineSkillsAsync()
        {
            OmpConnection? connection;
            lock (_stateLock)
            {
                connection = _epochConnection;
                if (_bridgeState.State != BridgeState.Running || connection == null || connection.IsClosed || Volatile.Read(ref _workspaceSwitching) == 1) return;
            }
            if (ResourcesBusy()) { lock (_stateLock) _skillReloadPending = true; return; }
            // Taken before the reload: a file written while it runs still differs afterwards and is caught at the next reply's end.
            string fingerprint;
            try { fingerprint = SkillFiles().Fingerprint(); } catch (Exception ex) { fingerprint = ""; _logger.Debug("Could not check the skill folders: " + ex.Message); }
            lock (_stateLock) _skillReloadPending = true;
            Interlocked.Increment(ref _skillReloadsRunning);
            try
            {
                var response = await connection.SendCommandAsync(OmpCommands.Prompt("/reload keep"), TimeSpan.FromSeconds(30), _disposeCts.Token).ConfigureAwait(false);
                if (!response.Success) throw new InvalidOperationException(PompLanguage.Pick("엔진이 스킬을 다시 불러오지 못했어요. 새로 고침으로 다시 시도하세요.", "The engine could not reload skills. Refresh to try again."));
                lock (_stateLock) if (ReferenceEquals(connection, _epochConnection)) { _skillReloadPending = false; _skillFingerprint = fingerprint; }
            }
            finally { Interlocked.Decrement(ref _skillReloadsRunning); }
        }
        /// <summary>True when <paramref name="frame"/> is the output of POMP's own skill reload (not shown in the chat).</summary>
        private bool ObserveSkillReloadOutput(OmpFrame frame) =>
            Volatile.Read(ref _skillReloadsRunning) > 0 && frame.Json.GetString("text")?.StartsWith("Reloaded", StringComparison.Ordinal) == true;
        /// <summary>After a reply: when a SKILL.md was added, changed or removed (the model may write one) or a change waited, the list and the engine catch up.</summary>
        private async Task CatchUpSkillsAfterReplyAsync()
        {
            bool pending; string before;
            lock (_stateLock) { pending = _skillReloadPending; before = _skillFingerprint; }
            string now;
            try { now = SkillFiles().Fingerprint(); }
            catch (Exception ex) { _logger.Debug("Could not check the skill folders: " + ex.Message); return; }
            if (!pending && now == before) return;
            await RefreshSkillsAsync().ConfigureAwait(false);
            await ReloadEngineSkillsAsync().ConfigureAwait(false);
        }
        private void RefreshRules()
        {
            RulesStatePayload view;
            try { view = RuleFiles().View(); }
            catch (Exception ex) { view = new RulesStatePayload(); view.Diagnostics.Add(ResourceError(ex)); }
            lock (_stateLock) _rulesView = view;
            PublishRules();
        }
        /// <summary>Rule files only: nothing here runs a model, and a rule never grants tool permissions.</summary>
        private async Task HandleRulesAsync(JObject payload)
        {
            var id = payload.GetString("requestId") ?? ""; string? error = null; ResourceDocumentPayload? document = null;
            MoveTargetPayload? created = null;
            try
            {
                var command = new UiMessage("", payload).PayloadAs<RulesCommandPayload>() ?? throw new ArgumentException(); string? open = null;
                if (command.Action is not ("refresh" or "read")) RequireResourceScope();
                // Created and imported files are edited in the page now; only the explicit open action opens the VS editor.
                if (command.Action == "create")
                {
                    var catalog = command.MoveRoot == null ? RuleFiles() :
                        new RuleCatalog(await KnowledgeCommandRootAsync(command.MoveRoot).ConfigureAwait(false), _options.UserHome);
                    if (command.MoveRoot != null) created = new MoveTargetPayload();
                    catalog.Create(command.Scope ?? "", command.Name ?? "", command.Description ?? "", command.Mode, command.Body, created);
                }
                else if (command.Action == "import") RuleFiles().Import(command.Scope ?? "", command.Name ?? "", command.Content ?? "", command.Mode);
                else if (command.Action == "read") document = RuleFiles().Document(command.Scope ?? "", command.Name ?? "");
                else if (command.Action == "update") RuleFiles().Update(command.Scope ?? "", command.Name ?? "", command.ExpectedHash, command.Description, command.Mode, command.Body, command.Content);
                else if (command.Action == "setMode") RuleFiles().SetMode(command.Scope ?? "", command.Name ?? "", command.ExpectedHash, command.Mode ?? "");
                else if (command.Action == "delete" && payload["forKnowledge"] != null)
                {
                    var target = command.ForKnowledge ?? throw LocalStoreJson.Changed();
                    var root = await KnowledgeCommandRootAsync(target.Root).ConfigureAwait(false);
                    var store = new KnowledgeStore(_environment.DataDirectory, root, _options.UserHome);
                    var file = store.FileOf(target.Id, target.Scope);
                    using var pin = LocalStoreJson.Pin(file, target.Hash, KnowledgeMarkdownCodec.MaxFileBytes, FileShare.Read);
                    new RuleCatalog(root, _options.UserHome).Delete(command.Scope ?? "", command.Name ?? "", command.ExpectedHash);
                }
                else if (command.Action == "delete") RuleFiles().Delete(command.Scope ?? "", command.Name ?? "", command.ExpectedHash);
                else if (command.Action == "open") open = RuleFiles().FileOf(command.Scope ?? "", command.Name ?? "");
                else if (command.Action != "refresh") throw new ArgumentException(PompLanguage.Pick("알 수 없는 규칙 동작이에요.", "Unknown rules action."));
                if (command.Action is not ("refresh" or "read" or "open") && (IsAcp || AcpSelected)) RefreshAcpBrief();
                if (command.Action != "read") RefreshRules();
                // The basket lists the enabled rules too.
                if (command.Action is not ("refresh" or "read" or "open")) _ui.Post(UiMessageTypes.KnowledgeState, KnowledgeView(null), UiDelivery.State);
                if (open != null)
                    await OpenResourceAsync(open, "open rule", PompLanguage.Pick("규칙 파일을 VS 편집기에서 열지 못했어요.", "Could not open the rule in the VS editor.")).ConfigureAwait(false);
            }
            catch (Exception ex) { error = ResourceError(ex); RefreshRules(); }
            _ui.Post(UiMessageTypes.RulesReply, new UiCommandReplyPayload { RequestId = id, Ok = error == null, Error = error, Document = error == null ? document : null, Created = error == null ? created : null }, UiDelivery.State);
        }
        private static readonly System.Text.RegularExpressions.Regex NativeMcpWrite = new System.Text.RegularExpressions.Regex(
            @"\A/mcp(?:\s+|:\s*)(?i:add|enable|disable|remove|rm)(?:\s|\z)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        private static readonly System.Text.RegularExpressions.Regex AmbiguousMcpName = new System.Text.RegularExpressions.Regex(
            @"\A/mcp(?:\s+|:\s*)(?i:test|enable|disable)\s+(?:[""']|\S+\s+\S)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        private static readonly System.Text.RegularExpressions.Regex NativeMcpConnect = new System.Text.RegularExpressions.Regex(
            @"\A/mcp(?:\s+|:\s*)(?i:test|resources|prompts|reauth)(?:\s|\z)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        private void RequireMcpTrust(string root)
        {
            // These native commands open fresh connections from today's files, not the engine's startup snapshot.
            var trust = _workspaceTrust.Evaluate(root, _settings.LoadDiscoveredOmpExtensions);
            if (!trust.Required || trust.Trusted) return;
            PublishTrust(trust);
            throw new InvalidOperationException(PompLanguage.Pick("MCP 연결 전에 변경된 작업 영역 설정을 검토하고 신뢰하세요.", "Review and trust the current workspace configuration before connecting to MCP."));
        }
        private Action? TrackMcpCommand(string? text)
        {
            text = text?.Trim();
            if (text == null || !text.StartsWith("/mcp", StringComparison.Ordinal)) return null;
            // Unlike reauth, these native verbs take only the first whitespace token. Never connect to or alter
            // a different server when the user typed a full name. Quoting isn't honored by these three either.
            if (AmbiguousMcpName.IsMatch(text))
                throw new ArgumentException(PompLanguage.Pick("이 MCP 명령에는 따옴표와 공백이 없는 서버 이름 하나만 입력하세요. 이름에 공백이 있으면 도구 → MCP에서 설정을 관리하세요.",
                    "This MCP command takes one unquoted server name without spaces. Manage servers with spaces in their names from Tools → MCP."));
            if (NativeMcpConnect.IsMatch(text)) RequireMcpTrust(WorkingRoot());
            if (!NativeMcpWrite.IsMatch(text)) return null;
            try { return McpFiles().ObserveEngineWrites(); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException)
            { _logger.Debug("Cannot snapshot MCP config before command: " + ex.Message); return null; }
        }
        private void FinishMcpCommand(Action? observe)
        {
            try { observe?.Invoke(); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException)
            { _logger.Debug("Cannot read MCP config after command: " + ex.Message); }
        }

        // In 19.5.0 RPC's /mcp reload only re-emits the list of commands. Don't promise a server reconnect
        // or implicitly restart the entire chat process for the user.
        private static string NativeCommandChatText(string text)
        {
            if (text == "MCP runtime reload requested.")
                return PompLanguage.Pick("명령 목록만 새로 고쳤어요. MCP 서버는 다시 연결하지 않았어요. 설정 변경은 도구 → MCP에서 엔진을 다시 시작해 적용하세요.",
                    "The command list was refreshed; MCP servers were not reconnected. To apply configuration changes, restart the engine from Tools → MCP.");
            if (text.StartsWith("MCP server management (ACP mode)\n", StringComparison.Ordinal))
                return text.Replace("Reload MCP runtime", PompLanguage.Pick("명령 목록만 새로 고침 (서버 변경은 도구 → MCP에서 다시 시작)", "Refresh command names only (apply server changes by restarting from Tools → MCP)"));
            return text;
        }
        private void RefreshMcp()
        {
            McpStatePayload view;
            try { view = McpFiles().View(); } catch { view = new McpStatePayload { Message = PompLanguage.Pick("MCP 설정을 읽을 수 없어요.", "Cannot read the MCP configuration.") }; }
            lock (_stateLock)
            {
                view.RestartRequired = _mcpRestartRequired;
                _mcpView = view;
            }
            PublishMcp();
        }
        private async Task HandleMcpAsync(JObject payload)
        {
            var id = payload.GetString("requestId") ?? ""; string? error = null, output = null;
            try
            {
                var command = new UiMessage("", payload).PayloadAs<McpCommandPayload>() ?? throw new ArgumentException();
                if (command.Action != "refresh" && ResourcesBusy()) throw new InvalidOperationException(ResourceBusyMessage());
                if (command.Action == "restart")
                {
                    await RestartAsync(_disposeCts.Token).ConfigureAwait(false);
                    if (ChatBridgeState != BridgeState.Running) throw new InvalidOperationException(PompLanguage.Pick("다시 시작하지 못했어요.", "The restart failed."));
                }
                else if (command.Action == "test") output = await TestMcpAsync(command).ConfigureAwait(false);
                else if (command.Action != "refresh")
                {
                    var store = McpFiles();
                    ChangeMcp(store, command.Scope, () => store.Mutate(command));
                }
                // A bundled server that was deleted is offered again in the Extensions list: the catalog says where it is installed.
                RefreshMcp(); RefreshCatalog();
            }
            catch (Exception ex) { error = ResourceError(ex); RefreshMcp(); RefreshCatalog(); }
            _ui.Post(UiMessageTypes.McpReply, new McpReplyPayload { RequestId = id, Ok = error == null, Error = error, Output = output }, UiDelivery.State);
        }
        private void ChangeMcp(NativeMcpConfig store, string? scope, Action apply, bool preserveTrust = true)
        {
            // The Tools editor is a direct user edit. Model-mediated edits never advance workspace trust.
            var before = preserveTrust && scope == "project" ? _workspaceTrust.Before(store.ProjectRoot, _settings.LoadDiscoveredOmpExtensions) : null;
            try { apply(); }
            finally
            {
                if (store.Changed)
                {
                    lock (_stateLock) NoteMcpChangeLocked();
                    try
                    {
                        if (before != null && store.ProjectAfterHash != null &&
                            (before.Entries.FirstOrDefault(e => e.Path == ".omp/mcp.json")?.Hash ?? "missing") == store.ProjectBeforeHash)
                            _workspaceTrust.KeepAfterOwnWrite(before, ".omp/mcp.json", store.ProjectAfterHash);
                    }
                    finally { store.Announce(this); }
                }
            }
        }
        private async Task<string> TestMcpAsync(McpCommandPayload command, Action? checkOrigin = null, Action? checkPolicy = null)
        {
            var name = command.Name ?? "";
            OutputTicket ticket;
            lock (_stateLock)
            {
                if (_bridgeState.State != BridgeState.Running || _epochConnection == null) throw new InvalidOperationException(PompLanguage.Pick("연결되어 있지 않아요.", "Not connected."));
                checkOrigin?.Invoke();
                ticket = new OutputTicket { Origin = _epochConnection, Server = name };
            }
            var catalog = await ticket.Origin!.SendCommandAsync(new JObject { ["type"] = "get_available_commands" }, TimeSpan.FromSeconds(5), _disposeCts.Token).ConfigureAwait(false);
            var builtin = false;
            if (catalog.Success && catalog.Data?["commands"] is JArray commands)
                foreach (var candidate in commands.OfType<JObject>())
                {
                    if (candidate.GetString("name") != "mcp") continue;
                    if (candidate.GetString("source") != "builtin") { builtin = false; break; }
                    builtin = true;
                }
            if (!builtin) throw new InvalidOperationException(PompLanguage.Pick("기본 MCP 명령을 구분할 수 없어 테스트 요청을 보내지 않았어요.", "The builtin MCP command is unavailable or shadowed. No test prompt was sent."));
            var store = McpFiles();
            RequireMcpTrust(store.ProjectRoot);
            checkPolicy?.Invoke();
            store.CheckTestTarget(command);
            lock (_stateLock)
            {
                if (ResourcesBusyLocked() || !ReferenceEquals(ticket.Origin, _epochConnection)) throw new InvalidOperationException(ResourceBusyMessage());
                if (!store.SameFiles(_runningMcpFiles)) throw new InvalidOperationException(PompLanguage.Pick("프로필이 바뀌었어요. 테스트 전에 엔진을 다시 시작하세요.", "The active profile changed. Restart the engine before testing."));
                checkOrigin?.Invoke();
                _mcpOutput = ticket;
            }
            try
            {
                var result = await ticket.Origin!.SendCommandAsync(OmpCommands.Prompt("/mcp test " + name), TimeSpan.FromSeconds(45), _disposeCts.Token).ConfigureAwait(false);
                if (!result.Success) throw new InvalidOperationException(PompLanguage.Pick("MCP 테스트를 시작하지 못했어요.", "The MCP test could not be started."));
                lock (_stateLock)
                {
                    if (!ReferenceEquals(ticket.Origin, _epochConnection)) throw new OperationCanceledException();
                    if (ticket.Error != null) throw new InvalidOperationException(ticket.Error);
                    return ticket.Text ?? throw new InvalidOperationException(PompLanguage.Pick("MCP 테스트 출력이 오지 않았어요.", "The MCP test returned no command output."));
                }
            }
            finally { lock (_stateLock) if (_mcpOutput == ticket) _mcpOutput = null; }
        }
        private bool ObserveMcpOutput(OmpFrame frame)
        {
            lock (_stateLock)
            {
                if (_mcpOutput == null || !ReferenceEquals(_mcpOutput.Origin, _bridge.OriginOf(frame))) return false;
                // /mcp reauth can continue emitting unrelated command_output after its RPC acknowledgement.
                // Stock test returns exactly one frame (including its tool list), in one of these three forms.
                var text = StripTerminalEscapes(frame.Json.GetString("text") ?? "");
                var server = "\"" + _mcpOutput.Server + "\"";
                if (text.StartsWith("Server " + server + " not found.", StringComparison.Ordinal))
                {
                    _mcpOutput.Error = PompLanguage.Pick("엔진의 활성 설정에서 서버를 찾을 수 없어요. 서버 범위와 프로젝트 설정을 확인하세요.", "The engine did not find this server in its enabled configuration. Check the scope and project settings.");
                    return true;
                }
                if (text.StartsWith("Connection to " + server + " failed:", StringComparison.Ordinal))
                {
                    // Native transport errors may include expanded URLs, headers, or subprocess arguments.
                    _mcpOutput.Error = PompLanguage.Pick("MCP 서버 연결 또는 도구 조회에 실패했어요. 서버 설정과 실행 상태를 확인하세요.", "The MCP connection or tool listing failed. Check the server configuration and availability.");
                    return true;
                }
                if (!text.StartsWith("Server " + server + " connected (", StringComparison.Ordinal)) return false;
                // Limit to 8 KiB on the wire without allocating or splitting a UTF-16 surrogate pair.
                int length = 0, bytes = 0;
                while (length < text.Length)
                {
                    var ch = text[length]; var pair = char.IsSurrogatePair(text, length);
                    bytes += ch < 0x80 ? 1 : ch < 0x800 ? 2 : pair ? 4 : 3;
                    if (bytes > 8192) break;
                    length += pair ? 2 : 1;
                }
                _mcpOutput.Text = length == text.Length ? text : text.Substring(0, length); return true;
            }
        }
        private static string ResourceError(Exception ex) => ex is JsonException or InvalidCastException ? PompLanguage.Pick("요청이나 설정 형식이 올바르지 않아요.", "The request or configuration format is invalid.") : ex is OperationCanceledException ? PompLanguage.Pick("연결이나 대화가 바뀌어 요청을 취소했어요.", "Request cancelled because the connection or conversation changed.") : Bound(ex.Message, 500);
        private void ObserveSkillCommands(JArray rows)
        {
            var normalized = new JArray(rows.OfType<JObject>().Where(r => IsSkillCommand(r.GetString("name"), r.GetString("source"))).GroupBy(r => r.GetString("name"), StringComparer.Ordinal).Select(g => g.First()).Select(r => new JObject {
                ["name"] = r.GetString("name"), ["description"] = Bound(r.GetString("description") ?? "", SkillCatalog.MaxBytes), ["path"] = r.GetString("path") }));
            var toolsCommand = rows.OfType<JObject>().Any(r => r.GetString("name") == "pomp-tools");
            lock (_stateLock)
            {
                // The engine re-announces its catalog often (also after our own /pomp-tools prompts): refresh only on a real change,
                // or a refresh would send another prompt and keep the page busy in a loop.
                if (JToken.DeepEquals(_engineSkills, normalized) && toolsCommand == _toolsCommandSeen) return;
                _engineSkills = normalized; _toolsCommandSeen = toolsCommand;
            }
            _commands.Enqueue(RefreshResourcesAsync);
        }
        private void ResourceSessionObserved(string? session)
        {
            if (session == null) return;
            lock (_stateLock)
            {
                if (_toolsSession == session) return;
                _toolsSession = session; _toolsView = new ToolsStatePayload { SessionId = session, Message = PompLanguage.Pick("도구 기본값 적용됨", "Tool defaults applied") };
            }
            PublishTools(); _commands.Enqueue(RefreshResourcesAsync);
        }
        /// <summary>
        /// The MCP servers bundled with POMP are registered once in the user's mcp.json (off, inputs empty), then they are the user's like any
        /// other. The ids registered so far live in POMP's data folder, so a deleted one stays deleted and a later POMP adds only its new ones.
        /// </summary>
        private void SeedMcp()
        {
            try
            {
                var store = McpFiles(); var catalog = CatalogFiles();
                var file = Path.Combine(_environment.DataDirectory, store.SeedMarkerName);
                lock (ToolResourceFiles.Gate)
                {
                    var done = new HashSet<string>(StringComparer.Ordinal);
                    var saved = StoreJson.Read(file, 1024 * 1024, 4);
                    if (saved != null)
                    {
                        if (saved["ids"] is not JArray ids) throw new InvalidDataException("Invalid MCP registration history.");
                        foreach (var id in ids)
                            if (id is not JValue { Value: string name } || !done.Add(name)) throw new InvalidDataException("Invalid MCP registration.");
                    }
                    var before = done.Count;
                    catalog.Seed(store, done);
                    if (done.Count != before) AtomicFile.WriteAllText(file, new JObject { ["ids"] = new JArray(done.OrderBy(i => i, StringComparer.Ordinal)) }.ToString(Formatting.Indented));
                }
            }
            catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
            {
                _logger.Warn("Registering the bundled MCP servers failed: " + ex.Message);
            }
        }
        private async Task RefreshResourcesAsync()
        {
            SeedMcp(); RefreshMcp(); RefreshRules(); RefreshHooks(); RefreshCatalog(); await RefreshSkillsAsync().ConfigureAwait(false);
            if (IsAcp)
            {
                if (ChatBridgeState == BridgeState.Running && !ResourcesBusy())
                    try { HandleAcpTools("refresh", null); } catch (Exception ex) { _logger.Debug("Could not refresh ACP tool selection: " + ResourceError(ex)); }
                return;
            }
            bool available; lock (_stateLock) available = _availableCommands.OfType<JObject>().Any(c => c.GetString("name") == "pomp-tools");
            if (available && !ResourcesBusy()) try { await SendToolsAsync("refresh").ConfigureAwait(false); } catch (Exception ex) { _logger.Debug("Could not refresh tool selection: " + ResourceError(ex)); }
        }
        private void ResourceBridgeStateChanged(BridgeState state)
        {
            lock (_stateLock)
            {
                if (state == BridgeState.Running)
                {
                    _mcpRestartRequired = _mcpEditedDuringLaunch;
                }
                else
                {
                    _toolsTicket?.Completion.TrySetCanceled(); _toolsTicket = null; _toolsSession = null;
                    if (IsAcp) _acpDisabledTools.Clear();
                    _toolsView = new ToolsStatePayload { Message = PompLanguage.Pick("연결되어 있지 않아요.", "Not connected.") };
                    _engineSkills = new JArray(); _toolsCommandSeen = false;
                    _skillImport = null; _skillPickGeneration++; _skillFingerprint = ""; _skillReloadPending = false;
                    _skillsView = new SkillsStatePayload { Skills = _skillsView.Skills.Where(s => s.Source is "project" or "user" or "installed" or "pomp").Select(s => new SkillInfoPayload { Name = s.Name, Description = s.Description, Source = s.Source, File = s.File, Hash = s.Hash, Invocable = false, Unreadable = s.Unreadable, Enabled = s.Enabled, CatalogId = s.CatalogId,
                        DefaultEnabled = s.DefaultEnabled, Category = s.Category, Overridden = s.Overridden,
                        Note = s.Source == "installed" || s.Unreadable ? s.Note : null }).ToList(), Diagnostics = _skillsView.Diagnostics };
                }
            }
            PublishTools(); PublishSkills();
            if (state == BridgeState.Running) _commands.Enqueue(RefreshResourcesAsync);
        }
        /// <summary>The POMP catalog bundled with this extension (skills POMP wrote, MCP servers at pinned versions).</summary>
        private void RefreshCatalog()
        {
            CatalogStatePayload view;
            try { view = CatalogFiles().View(McpFiles()); }
            catch (Exception ex) { view = new CatalogStatePayload { Message = ResourceError(ex) }; }
            lock (_stateLock) _catalogView = view;
            PublishCatalog();
        }
        private Task HandleCatalogAsync(JObject payload)
        {
            var id = payload.GetString("requestId") ?? ""; string? error = null;
            try
            {
                var command = new UiMessage("", payload).PayloadAs<CatalogCommandPayload>() ?? throw new ArgumentException();
                if (command.Action != "refresh" && ResourcesBusy()) throw new InvalidOperationException(ResourceBusyMessage());
                if (command.Action == "install")
                {
                    var catalog = CatalogFiles();
                    var store = McpFiles();
                    ChangeMcp(store, command.Scope, () => catalog.Install(command.Id ?? "", command.Scope ?? "", command.Inputs, store));
                    RefreshMcp();
                }
                else if (command.Action != "refresh") throw new ArgumentException(PompLanguage.Pick("알 수 없는 목록 동작이에요.", "Unknown catalog action."));
                RefreshCatalog();
            }
            catch (Exception ex) { error = ResourceError(ex); RefreshMcp(); RefreshCatalog(); }
            _ui.Post(UiMessageTypes.CatalogReply, new UiCommandReplyPayload { RequestId = id, Ok = error == null, Error = error }, UiDelivery.State);
            return Task.CompletedTask;
        }
    }
}
