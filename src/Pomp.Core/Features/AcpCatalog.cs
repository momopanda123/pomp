using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Internal;

namespace Pomp.Features
{
    /// <summary>One window's last successful CLI discovery. Persists non-secret connection state across restarts; credentials stay in agy.</summary>
    internal sealed class AcpCatalog
    {
        internal const string Provider = "antigravity-acp";
        private const int MaxBytes = 256 * 1024;
        private const int MaxModels = 256;

        // Shared servers qualify a model again: local-server/provider/id. Match whole segments, not similar model names.
        private static readonly Regex Reserved = new Regex(@"(?:^|/)\s*(?:antigravity-(?:acp|cli)|google-(?:antigravity|gemini-cli))\s*(?:/|$)",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        internal static bool IsReserved(string? providerOrSpec) => providerOrSpec != null && Reserved.IsMatch(providerOrSpec);

        internal static bool IsOrchestratorPreset(string? id) =>
            id != null && (id.Equals("gemini-pro-orchestrator", StringComparison.OrdinalIgnoreCase)
                || id.StartsWith("gemini-pro-orchestrator-", StringComparison.OrdinalIgnoreCase)
                || id.Equals("orchestrator", StringComparison.OrdinalIgnoreCase)
                || id.StartsWith("orchestrator-", StringComparison.OrdinalIgnoreCase));

        private readonly object _lock = new object();
        private JArray? _models;
        private string? _file;
        private IPompLogger _logger = NullPompLogger.Instance;
        private int _generation;
        private bool _needsVerification;
        // Models whose efforts were already asked for in this window. A refusal must not start the CLI again and again.
        private readonly HashSet<string> _asked = new HashSet<string>(StringComparer.Ordinal);

        internal event Action? Changed;

        internal void BindStore(string? dataDirectory, IPompLogger? logger = null)
        {
            if (string.IsNullOrWhiteSpace(dataDirectory)) return;
            var file = Path.Combine(Path.GetFullPath(dataDirectory!), "credentials", "acp-catalog.json");
            JArray? restored = null;
            lock (_lock)
            {
                if (logger != null) _logger = logger;
                if (string.Equals(_file, file, StringComparison.OrdinalIgnoreCase)) return;
                _file = file;
                if (_models == null)
                {
                    restored = Load(file, _logger);
                    if (restored != null)
                    {
                        _models = restored;
                        _needsVerification = true;
                    }
                }
            }
            if (restored != null) Changed?.Invoke();
        }

        /// <summary>True once for a restored catalog, and once for models whose efforts are still unknown.</summary>
        internal bool ClaimVerification(out int generation)
        {
            lock (_lock)
            {
                generation = _generation;
                if (!_needsVerification || _models == null) return false;
                _needsVerification = false;
                foreach (var model in _models) _asked.Add((string)model["id"]!);
                return true;
            }
        }

        internal void ReleaseVerification()
        {
            lock (_lock)
            {
                _asked.Clear();
                _needsVerification = _models != null;
            }
        }

        internal JArray Models
        {
            get { lock (_lock) return _models == null ? new JArray() : (JArray)_models.DeepClone(); }
        }

        internal bool Contains(string id)
        {
            lock (_lock)
            {
                if (_models != null)
                    foreach (var model in _models)
                        if ((string?)model["id"] == id) return true;
                return false;
            }
        }

        internal bool Connected
        {
            get { lock (_lock) return _models != null; }
        }

        /// <summary>Only the normalized picker rows projected by the direct client, including its default selector.</summary>
        internal void Update(JArray models) => Replace(models, expectedGeneration: null);

        internal void UpdateIfGeneration(JArray models, int expectedGeneration) => Replace(models, expectedGeneration);

        internal void Forget() => Replace(null, expectedGeneration: null);

        internal void ForgetIfGeneration(int expectedGeneration) => Replace(null, expectedGeneration);

        private void Replace(JArray? models, int? expectedGeneration)
        {
            var changed = false;
            string? file;
            IPompLogger logger;
            JArray? toSave;
            lock (_lock)
            {
                if (expectedGeneration.HasValue && _generation != expectedGeneration.Value)
                {
                    // A chat published a newer list meanwhile. Only the efforts it could not know are still news.
                    if (models == null || _models == null) return;
                    models = WithKnownLevels(_models, models);
                }
                else if (models != null) models = WithKnownLevels(models, _models);
                file = _file;
                logger = _logger;
                if (models == null) _asked.Clear();
                _needsVerification = models?.Any(model => model["thinkingLevels"] == null && !_asked.Contains((string)model["id"]!)) == true;
                if (!JToken.DeepEquals(_models, models))
                {
                    _models = models;
                    _generation++;
                    changed = true;
                }
                toSave = _models == null ? null : (JArray)_models.DeepClone();
            }

            if (file != null) Persist(file, toSave, logger);
            if (changed) Changed?.Invoke();
        }

        /// <summary>A copy of <paramref name="models"/> whose unknown efforts come from an earlier answer for the same model.</summary>
        private static JArray WithKnownLevels(JArray models, JArray? known)
        {
            var rows = (JArray)models.DeepClone();
            foreach (var row in rows)
                if (row["thinkingLevels"] == null && known?.FirstOrDefault(model => (string?)model["id"] == (string?)row["id"])?["thinkingLevels"] is { } levels)
                    row["thinkingLevels"] = levels.DeepClone();
            return rows;
        }

        private static JArray? ReadModels(string file)
        {
            var data = StoreJson.Read(file, MaxBytes, 6, FileShare.Read | FileShare.Delete);
            if (data == null) return null;
            if (data["models"] is not JArray rows || rows.Count == 0 || rows.Count > MaxModels)
                throw new InvalidDataException("Invalid ACP catalog.");
            foreach (var item in rows)
                if (item is not JObject || item["provider"]?.Type != JTokenType.String || (string?)item["provider"] != Provider
                    || item["id"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string?)item["id"])
                    || item["name"]?.Type is not (null or JTokenType.String)
                    || item["thinkingLevels"]?.Type is not (null or JTokenType.Array))
                    throw new InvalidDataException("Invalid ACP model.");
            return rows;
        }

        private static JArray? Load(string file, IPompLogger logger)
        {
            try
            {
                var raw = ReadModels(file);
                if (raw == null) return null;
                var sanitized = new JArray();
                foreach (var item in raw.Children<JObject>())
                {
                    var id = SetupSanitize.Line((string?)item["id"], 200);
                    if (id == null || IsOrchestratorPreset(id)) continue;
                    var name = SetupSanitize.Line((string?)item["name"], 200) ?? id;
                    var levels = new JArray();
                    if (item["thinkingLevels"] is JArray rawLevels)
                    {
                        foreach (var token in rawLevels)
                        {
                            var level = token.Type == JTokenType.String ? SetupSanitize.Token((string?)token) : null;
                            if (level != null && levels.Count < 16) levels.Add(level);
                        }
                    }
                    var row = new JObject
                    {
                        ["provider"] = Provider, ["id"] = id, ["name"] = name,
                    };
                    // Earlier versions saved an empty list for efforts they did not know.
                    if (levels.Count > 0) row["thinkingLevels"] = levels;
                    if (item["contextWindow"]?.Type == JTokenType.Integer && (long)item["contextWindow"]! > 0)
                        row["contextWindow"] = (long)item["contextWindow"]!;
                    sanitized.Add(row);
                }
                return sanitized.Count > 0 ? sanitized : null;
            }
            catch (Exception ex)
            {
                logger.Warn("Could not read saved Antigravity ACP state: " + ex.GetType().Name);
                return null;
            }
        }

        private static void Persist(string file, JArray? models, IPompLogger logger)
        {
            try
            {
                var saved = ReadModels(file);
                if (models == null || models.Count == 0)
                {
                    if (saved != null) File.Delete(file);
                    return;
                }
                if (JToken.DeepEquals(saved, models)) return;
                var payload = new JObject { ["models"] = models }.ToString(Formatting.None);
                if (models.Count > MaxModels || Encoding.UTF8.GetByteCount(payload) > MaxBytes)
                    throw new InvalidDataException("ACP catalog is too large.");
                AtomicFile.WriteAllText(file, payload);
            }
            catch (Exception ex)
            {
                logger.Warn("Could not save Antigravity ACP state: " + ex.GetType().Name);
            }
        }

        /// <summary>The active CLI's choices and effort levels take precedence over another tab's discovery.</summary>
        internal void AppendTo(JArray providers, JArray? models, JArray? activeModels)
        {
            lock (_lock)
            {
                var choices = activeModels == null ? _models : WithKnownLevels(activeModels, _models);
                providers.Add(new JObject
                {
                    ["id"] = Provider, ["name"] = "Antigravity ACP", ["kind"] = "signIn",
                    ["authenticated"] = choices != null, ["available"] = true,
                });
                if (models != null && choices != null)
                    foreach (var model in choices)
                        if (!IsOrchestratorPreset((string?)model["id"])) models.Add(model);
            }
        }
    }
}
