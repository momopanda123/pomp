using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Internal;

namespace Pomp.Features
{
    /// <summary>
    /// The editor model (docs/architecture.md "편집기 모델"): the model of completions, inline edits and code captions, chosen apart from
    /// the chat model. It is the options value <see cref="IInlineModelSettings.InlineModel"/>: empty = automatic (omp's fast model,
    /// <c>@smol</c>), <c>@chat</c> = the chat model, anything else a model string omp resolves (normally <c>provider/id</c>).
    /// </summary>
    internal static class EditorModelSetting
    {
        public const string Chat = "@chat";
        public const string Fast = "@smol";

        /// <summary>The model string sent to the engine for this options value; null = the chat model.</summary>
        public static string? EngineSpec(string? setting)
        {
            var value = (setting ?? string.Empty).Trim();
            if (value.Length == 0 || AcpCatalog.IsReserved(value)) return Fast;
            if (string.Equals(value, Chat, StringComparison.OrdinalIgnoreCase)) return null;
            return value.Length <= 512 ? value : value.Substring(0, 512);
        }

        /// <summary><c>{ choice, model? }</c> of <c>setup/state.editorModel</c>. A value typed in the options without a provider has an empty provider.</summary>
        public static JObject Describe(string? setting)
        {
            var value = (setting ?? string.Empty).Trim();
            if (value.Length == 0 || AcpCatalog.IsReserved(value)) return new JObject { ["choice"] = "auto" };
            if (string.Equals(value, Chat, StringComparison.OrdinalIgnoreCase)) return new JObject { ["choice"] = "chat" };
            return DescribeExplicit(value);
        }

        /// <summary><c>{ choice, model? }</c> of one entry in <c>setup/state.modelRoles</c>.</summary>
        public static JObject DescribeRole(string? setting)
        {
            var value = ModelRoleSettings.NormalizeValue(setting);
            return value.Length == 0 ? new JObject { ["choice"] = "auto" } : DescribeExplicit(value);
        }

        private static JObject DescribeExplicit(string value)
        {
            var slash = value.IndexOf('/');
            var provider = slash > 0 ? value.Substring(0, slash) : string.Empty;
            var id = slash > 0 ? value.Substring(slash + 1) : value;
            return new JObject { ["choice"] = "model", ["model"] = new JObject { ["provider"] = Bound(provider, 200), ["id"] = Bound(id, 200) } };
        }

        private static string Bound(string text, int max) => text.Length <= max ? text : text.Substring(0, max);
    }

    internal sealed partial class ProviderSetup
    {
        private static readonly TimeSpan OverlayReloadWait = TimeSpan.FromMilliseconds(350);
        private static readonly TimeSpan OverlayReloadRetryWait = TimeSpan.FromMilliseconds(450);

        private JObject? _editorEffective;
        private readonly Dictionary<string, JObject?> _roleEffective = new Dictionary<string, JObject?>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _roleErrors = new Dictionary<string, string>(StringComparer.Ordinal);
        private bool _editorResolving;
        private string? _editorError;
        private int _editorGeneration;
        private bool _editorBusy;
        private bool _editorRetrying;
        private int _settingModelSelection;
        private string _lastModelSelectionFingerprint = string.Empty;

        /// <summary>Asks the running engine which model an engine spec means now (<c>{ provider, id, name? }</c>); set by the session.</summary>
        public Func<string?, CancellationToken, Task<JObject?>>? ResolveEditorModel { get; set; }

        /// <summary>Batch-resolves the helper model and omp model role specs in one round-trip; set by the session.</summary>
        public Func<IReadOnlyDictionary<string, string?>, CancellationToken, Task<IReadOnlyDictionary<string, JObject?>>>? ResolveModels { get; set; }

        private string? EditorSetting => (_settings as IInlineModelSettings)?.InlineModel;
        private IReadOnlyDictionary<string, string> RoleSettings => (_settings as IModelRoleSettings)?.ModelRoles ?? ModelRoleSettings.Empty;

        private string CurrentModelSelectionFingerprint() =>
            (EditorSetting ?? string.Empty).Trim() + "\n---\n" + ModelRoleSettings.Fingerprint(RoleSettings);

        private JObject EditorModelState()
        {
            var state = EditorModelSetting.Describe(EditorSetting);
            if (_editorEffective != null) state["effective"] = _editorEffective.DeepClone();
            if (_editorResolving) state["resolving"] = true;
            if (_editorError != null) state["error"] = _editorError;
            return state;
        }

        private JObject ModelRolesState()
        {
            var configured = RoleSettings;
            var result = new JObject();
            foreach (var role in ModelRoleSettings.SupportedRoles)
            {
                configured.TryGetValue(role, out var raw);
                var entry = EditorModelSetting.DescribeRole(raw);
                if (_roleEffective.TryGetValue(role, out var effective) && effective != null)
                    entry["effective"] = effective.DeepClone();
                if (_editorResolving) entry["resolving"] = true;
                if (_roleErrors.TryGetValue(role, out var roleError) && !string.IsNullOrEmpty(roleError))
                    entry["error"] = roleError;
                result[role] = entry;
            }
            return result;
        }

        /// <summary>The chat model or the engine changed: what "same as chat", "automatic", or role models mean may have changed too.</summary>
        private void ForgetEditorModel()
        {
            _editorEffective = null;
            _roleEffective.Clear();
            _roleErrors.Clear();
            _editorError = null;
            _editorBusy = false;
            // A resolution still running belongs to the old generation and will not report back: its spinner goes now.
            _editorResolving = false;
            _editorGeneration++;
        }

        /// <summary>Model selection settings changed outside this tab's setup command (another tab or Tools &gt; Options).</summary>
        public void NotifySettingsChanged()
        {
            bool hadEffective;
            lock (_lock)
            {
                if (_disposed || _settingModelSelection > 0) return;
                var fingerprint = CurrentModelSelectionFingerprint();
                if (string.Equals(fingerprint, _lastModelSelectionFingerprint, StringComparison.Ordinal)) return;
                _lastModelSelectionFingerprint = fingerprint;
                hadEffective = _editorEffective != null || _roleEffective.Count > 0;
                ForgetEditorModel();
            }

            Publish();
            if (hadEffective && _bridgeState() == BridgeState.Running)
            {
                Task.Run(async () =>
                {
                    await Task.Delay(OverlayReloadWait, _token).ConfigureAwait(false);
                    await ResolveEditorModelAsync().ConfigureAwait(false);
                    Publish();
                }).Forget(_logger, "model selection refresh");
            }
        }

        private async Task SetEditorModelAsync(JObject request)
        {
            if (!(_settings is IInlineModelSettingsWriter writer)) throw new ProviderSetupException(SetupText.Get("보조 모델을 바꿀 수 없습니다.", "The helper model cannot be changed."));
            string value;
            switch (Text(request, "choice"))
            {
                case "auto": value = string.Empty; break;
                case "chat": value = EditorModelSetting.Chat; break;
                case "model":
                    var provider = Text(request, "provider");
                    var id = Text(request, "modelId");
                    if (!ValidNativeModelPart(provider) || !ValidNativeModelPart(id)) throw new ProviderSetupException(SetupText.Get("모델 공급자나 ID 형식이 올바르지 않습니다.", "Model provider or ID is invalid."));
                    value = provider + "/" + id;
                    break;
                default: throw new ProviderSetupException(SetupText.Get("보조 모델 선택이 올바르지 않습니다.", "Invalid helper model choice."));
            }

            lock (_lock) _settingModelSelection++;
            try
            {
                await writer.SetInlineModelAsync(value, _token).ConfigureAwait(false);
                lock (_lock)
                {
                    _lastModelSelectionFingerprint = CurrentModelSelectionFingerprint();
                    ForgetEditorModel();
                }
            }
            finally
            {
                lock (_lock) _settingModelSelection--;
            }

            await ResolveEditorModelAsync().ConfigureAwait(false);
        }

        private async Task SetModelRoleAsync(JObject request)
        {
            if (!(_settings is IModelRoleSettingsWriter writer))
                throw new ProviderSetupException(SetupText.Get("역할 모델을 바꿀 수 없습니다.", "Role models cannot be changed."));
            var role = Text(request, "role");
            if (!ModelRoleSettings.IsSupported(role))
                throw new ProviderSetupException(SetupText.Get("알 수 없는 모델 역할입니다.", "Unknown model role."));

            string value;
            var choice = Text(request, "choice");
            switch (choice)
            {
                case "auto":
                    value = string.Empty;
                    break;
                case "model":
                    var provider = Text(request, "provider");
                    var id = Text(request, "modelId");
                    if (!ValidNativeModelPart(provider) || !ValidNativeModelPart(id))
                        throw new ProviderSetupException(SetupText.Get("모델 공급자나 ID 형식이 올바르지 않습니다.", "Model provider or ID is invalid."));
                    value = provider + "/" + id;
                    break;
                default:
                    throw new ProviderSetupException(SetupText.Get("역할 모델 선택이 올바르지 않습니다.", "Invalid model role choice."));
            }

            RoleSettings.TryGetValue(role!, out var previousRaw);
            var previousPinned = ModelRoleSettings.NormalizeValue(previousRaw);

            lock (_lock) _settingModelSelection++;
            try
            {
                await writer.SetModelRoleAsync(role!, value, _token).ConfigureAwait(false);
                lock (_lock)
                {
                    _lastModelSelectionFingerprint = CurrentModelSelectionFingerprint();
                    ForgetEditorModel();
                }
            }
            finally
            {
                lock (_lock) _settingModelSelection--;
            }

            if (!NativeRunning && Acp?.Invoke() != null) return;
            if (_bridgeState() == BridgeState.Running)
            {
                // Writing the setting updates pomp-overlay-*.yml immediately; give omp's 200 ms watcher debounce time to reload modelRoles.
                await Task.Delay(OverlayReloadWait, _token).ConfigureAwait(false);
            }

            await ResolveEditorModelAsync().ConfigureAwait(false);

            if (_bridgeState() == BridgeState.Running && NeedsOverlayReloadRetry(role!, choice == "auto", previousPinned))
            {
                await Task.Delay(OverlayReloadRetryWait, _token).ConfigureAwait(false);
                await ResolveEditorModelAsync().ConfigureAwait(false);
            }
        }

        private bool NeedsOverlayReloadRetry(string role, bool switchedToAuto, string previousPinned)
        {
            lock (_lock)
            {
                if (_editorBusy) return false;
                // When smol changed while helper model is "auto" (@smol), check that omp reloaded @smol for the helper too.
                if (role == "smol" && EditorModelSetting.EngineSpec(EditorSetting) == EditorModelSetting.Fast)
                {
                    _roleEffective.TryGetValue("smol", out var smolEffective);
                    if (!SameResolvedModel(_editorEffective, smolEffective)) return true;
                }
                // When switching a pinned role back to auto, retry once if the live engine still reports the old pinned model.
                if (switchedToAuto && previousPinned.Length > 0 && _roleEffective.TryGetValue(role, out var current))
                {
                    var key = ModelKeyOf(current);
                    if (string.Equals(key, previousPinned, StringComparison.OrdinalIgnoreCase)) return true;
                }
                return false;
            }
        }

        private static string? ModelKeyOf(JObject? model)
        {
            var provider = model?["provider"]?.Type == JTokenType.String ? (string)model["provider"]! : null;
            var id = model?["id"]?.Type == JTokenType.String ? (string)model["id"]! : null;
            return !string.IsNullOrEmpty(provider) && !string.IsNullOrEmpty(id) ? provider + "/" + id : null;
        }

        private static bool SameResolvedModel(JObject? left, JObject? right) =>
            string.Equals(ModelKeyOf(left), ModelKeyOf(right), StringComparison.OrdinalIgnoreCase);

        /// <summary>Asks the engine which models the current helper and role choices mean (no model is called). Failures are shown, not thrown.</summary>
        private async Task ResolveEditorModelAsync()
        {
            if (!NativeRunning && Acp?.Invoke() != null) return;
            var resolveModels = ResolveModels;
            var resolveEditor = ResolveEditorModel;
            if (resolveModels == null && resolveEditor == null) return;
            int generation;
            string? editorSpec;
            var roleSpecs = new Dictionary<string, string?>(StringComparer.Ordinal);
            var rolePinned = new Dictionary<string, bool>(StringComparer.Ordinal);
            lock (_lock)
            {
                if (_bridgeState() != BridgeState.Running)
                {
                    _editorResolving = false;
                    _editorBusy = false;
                    var disconnected = SetupText.Get("연결되어 있지 않아 어떤 모델인지 확인할 수 없어요.", "Not connected, so the model cannot be checked.");
                    _editorError = disconnected;
                    _roleErrors.Clear();
                    return;
                }

                _editorResolving = true;
                _editorError = null;
                _roleErrors.Clear();
                generation = ++_editorGeneration;
                editorSpec = EditorModelSetting.EngineSpec(EditorSetting);
                var configuredRoles = RoleSettings;
                roleSpecs["editor"] = editorSpec;
                foreach (var role in ModelRoleSettings.SupportedRoles)
                {
                    configuredRoles.TryGetValue(role, out var raw);
                    var normalized = ModelRoleSettings.NormalizeValue(raw);
                    rolePinned[role] = normalized.Length > 0;
                    roleSpecs[role] = normalized.Length > 0 ? normalized : "@" + role;
                }
            }

            Publish();
            JObject? model = null;
            var resolvedRoles = new Dictionary<string, JObject?>(StringComparer.Ordinal);
            var roleErrors = new Dictionary<string, string>(StringComparer.Ordinal);
            string? error = null;
            var busy = false;
            try
            {
                if (resolveModels != null)
                {
                    var batch = await resolveModels(roleSpecs, _token).ConfigureAwait(false);
                    batch.TryGetValue("editor", out model);
                    if (IsReservedModel(model)) model = null;
                    if (model == null) error = SetupText.Get("이 모델을 찾지 못했어요.", "This model was not found.");
                    foreach (var role in ModelRoleSettings.SupportedRoles)
                    {
                        batch.TryGetValue(role, out var roleModel);
                        if (IsReservedModel(roleModel)) roleModel = null;
                        resolvedRoles[role] = roleModel;
                        if (roleModel == null)
                        {
                            roleErrors[role] = !rolePinned[role] && role == "vision"
                                ? SetupText.Get("이미지 지원 모델이 없어요.", "No vision-capable model available.")
                                : SetupText.Get("이 모델을 찾지 못했어요.", "This model was not found.");
                        }
                    }
                }
                else
                {
                    model = await resolveEditor!(editorSpec, _token).ConfigureAwait(false);
                    if (IsReservedModel(model)) model = null;
                    if (model == null) error = SetupText.Get("이 모델을 찾지 못했어요.", "This model was not found.");
                }
            }
            catch (OperationCanceledException) when (_token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.Debug("Model selections could not be resolved: " + ex.Message);
                busy = ex is InvalidOperationException;
                error = ex is InvalidOperationException
                    ? SetupText.Get("지금은 확인할 수 없어요.", "Not available right now.")
                    : SetupText.Get("모델을 확인하지 못했어요.", "Models could not be checked.");
            }
            finally
            {
                lock (_lock)
                {
                    if (generation == _editorGeneration)
                    {
                        _editorResolving = false;
                        _editorEffective = model;
                        _editorError = error;
                        _editorBusy = busy;
                        _roleEffective.Clear();
                        _roleErrors.Clear();
                        foreach (var entry in resolvedRoles) _roleEffective[entry.Key] = entry.Value;
                        foreach (var entry in roleErrors) _roleErrors[entry.Key] = entry.Value;
                    }
                }
            }

            if (busy) RetryEditorModelLater();
        }

        /// <summary>
        /// A resolution refused because the chat was busy (a reply or an approval) is tried again every 5 seconds for up to 2 minutes,
        /// so the page shows the model once the chat is idle without being opened again.
        /// </summary>
        private void RetryEditorModelLater()
        {
            lock (_lock)
            {
                if (_editorRetrying) return;
                _editorRetrying = true;
            }

            Task.Run(async () =>
            {
                try
                {
                    for (var attempt = 0; attempt < 24; attempt++)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(5), _token).ConfigureAwait(false);
                        lock (_lock) if (!_editorBusy || _disposed) return;
                        await ResolveEditorModelAsync().ConfigureAwait(false);
                        Publish();
                        lock (_lock) if (!_editorBusy) return;
                    }
                }
                finally
                {
                    lock (_lock) _editorRetrying = false;
                }
            }).Forget(_logger, "helper model retry");
        }
    }
}
