using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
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
    /// <summary>API keys of the providers omp takes a key for, encrypted with Windows DPAPI for the current user.</summary>
    internal sealed partial class ProviderCredentialStore
    {
        private static readonly ConcurrentDictionary<string, object> FileLocks = new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        /// <summary>The DPAPI purpose of the saved API keys and local server keys (changing it would orphan every saved key).</summary>
        private const string KeyPurpose = "POMP provider key v1";
        private static readonly Regex ProviderId = new Regex("\\A[a-z0-9][a-z0-9.-]{0,63}\\z", RegexOptions.CultureInvariant);
        private static readonly Regex KeyEntryId = new Regex("\\A[a-z0-9][a-z0-9-]{0,31}\\z", RegexOptions.CultureInvariant);
        private const int MaxKeyLabelLength = 40;
        /// <summary>More entries than any catalog has: a file beyond it is not one this store wrote.</summary>
        private const int MaxSavedKeys = 512;
        internal const int MaxBytes = 1024 * 1024;
        /// <summary>
        /// POMP's own entries: the large providers, several of which omp signs in to another way (Anthropic, OpenRouter, Mistral) or not at
        /// all (OpenAI, Groq) and reads a key for from the environment. Their names stay as they were; the variable is the one the installed
        /// omp reads, and an entry it reads no key for is not offered. The variables here hold until omp has told.
        /// </summary>
        private static readonly Provider[] OwnProviders =
        {
            new Provider("anthropic", "Anthropic (Claude)", "ANTHROPIC_API_KEY"),
            new Provider("openai", "OpenAI", "OPENAI_API_KEY"),
            new Provider("google", "Google Gemini", "GEMINI_API_KEY"),
            new Provider("openrouter", "OpenRouter", "OPENROUTER_API_KEY"),
            new Provider("xai", "xAI (Grok)", "XAI_API_KEY"),
            new Provider("mistral", "Mistral", "MISTRAL_API_KEY"),
            new Provider("groq", "Groq", "GROQ_API_KEY"),
            new Provider("zai", "z.ai (GLM)", "ZAI_API_KEY"),
            // Muse Spark on pay-as-you-go terms: a Muse Code subscription only serves the Muse Code client (403 client_attestation_denied).
            new Provider("meta", "Meta Model API (Muse Spark)", "MODEL_API_KEY"),
        };
        /// <summary>The last <see cref="CurrentProviders"/> and the catalog it was built from.</summary>
        private static volatile Tuple<OmpProviderCatalog.Snapshot, Provider[]>? _providers;
        private readonly string _file;
        private readonly object _lock;
        private readonly IPompLogger _logger;

        public ProviderCredentialStore(string dataDirectory, IPompLogger logger)
        {
            _file = FileOf(dataDirectory);
            _lock = LockForFile(_file);
            _logger = logger;
            // Keys saved for entries only the installed omp knows must be in the first launch environment.
            OmpProviderCatalog.LoadCached(dataDirectory, logger);
        }

        internal static string FileOf(string dataDirectory) =>
            Path.Combine(Path.GetFullPath(dataDirectory), "credentials", "provider-keys.json");

        internal static object LockForFile(string file) =>
            FileLocks.GetOrAdd(Path.GetFullPath(file), _ => new object());

        public static JArray ApiKeyProviders() => new JArray(CurrentProviders().Select(p => new JObject { ["id"] = p.Id, ["label"] = p.Label, ["envVar"] = p.EnvVar }));

        /// <summary>
        /// Every provider a key can be saved for: POMP's own entries, then each entry omp signs in to with nothing but a pasted API key
        /// (<see cref="OmpProviderCatalog"/>), under the variable omp reads that key from. Rebuilt once the installed omp's entries
        /// replace the catalog's. A key saved for an entry omp dropped stays in the file, unused, and is back with the entry.
        /// </summary>
        private static Provider[] CurrentProviders()
        {
            var catalog = OmpProviderCatalog.Current;
            var cached = _providers;
            if (cached != null && ReferenceEquals(cached.Item1, catalog)) return cached.Item2;
            var entries = catalog.ApiKeys;
            string? VariableOf(Provider own)
            {
                if (entries.FirstOrDefault(entry => entry.Id == own.Id) is { } listed) return listed.EnvironmentVariable;
                if (catalog.KeyVariables == null) return own.EnvVar;
                return catalog.KeyVariables.TryGetValue(own.Id, out var variable) ? variable : null;
            }
            var providers = OwnProviders
                .Select(own => VariableOf(own) is { } variable ? new Provider(own.Id, own.Label, variable) : null)
                .OfType<Provider>()
                .Concat(entries.Where(entry => OwnProviders.All(own => own.Id != entry.Id)).Select(entry => new Provider(entry.Id, entry.Name, entry.EnvironmentVariable)))
                .Where(provider => !AcpCatalog.IsReserved(provider.Id))
                .ToArray();
            _providers = Tuple.Create(catalog, providers);
            return providers;
        }

        /// <summary>
        /// Adds an API key for <paramref name="provider"/>, or updates the saved key with <paramref name="id"/>.
        /// When updating, an empty <paramref name="key"/> keeps the saved secret and a null <paramref name="label"/> keeps the saved label
        /// (an empty string clears it).
        /// </summary>
        public string Save(string? provider, string? key, string? id = null, string? label = null) =>
            Save(provider, key, id, label, out _);

        internal string Save(string? provider, string? key, string? id, string? label, out bool launchChanged)
        {
            launchChanged = false;
            RequireProvider(provider);
            var updating = !string.IsNullOrEmpty(id);
            if (updating && !KeyEntryId.IsMatch(id!))
                throw new ProviderSetupException(SetupText.Get("API 키 ID 형식이 올바르지 않습니다.", "The API key ID is invalid."));
            var normalizedLabel = label == null ? null : ValidateLabel(label);
            if (!updating || !string.IsNullOrEmpty(key)) ValidateKey(key);
            lock (_lock)
            {
                try
                {
                    var keys = ReadKeys(forWrite: true, out var hash);
                    var entries = keys[provider!] as JArray;
                    if (updating)
                    {
                        var existing = entries?.OfType<JObject>().FirstOrDefault(e => (string?)e["id"] == id);
                        if (existing == null)
                            throw new ProviderSetupException(SetupText.Get("저장된 API 키를 찾을 수 없습니다.", "That saved API key was not found."));
                        if (!string.IsNullOrEmpty(key))
                        {
                            existing["data"] = EncryptKey(key!);
                            existing["savedUtc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                            launchChanged = existing["active"]?.Type == JTokenType.Boolean && (bool)existing["active"]!;
                        }
                        if (label != null)
                        {
                            if (normalizedLabel == null) existing.Remove("label");
                            else existing["label"] = normalizedLabel;
                        }
                        WriteKeys(keys, hash);
                        return id!;
                    }

                    if (TotalEntries(keys) >= MaxSavedKeys)
                        throw new ProviderSetupException(SetupText.Get("저장할 수 있는 API 키 개수를 초과했습니다.", "The maximum number of saved API keys has been reached."));
                    if (entries == null)
                    {
                        entries = new JArray();
                        keys[provider!] = entries;
                    }
                    var newId = NewKeyId(entries);
                    var active = entries.Count == 0;
                    var entry = new JObject
                    {
                        ["id"] = newId,
                        ["data"] = EncryptKey(key!),
                        ["savedUtc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                        ["active"] = active,
                    };
                    if (normalizedLabel != null) entry["label"] = normalizedLabel;
                    entries.Add(entry);
                    WriteKeys(keys, hash);
                    launchChanged = active;
                    return newId;
                }
                catch (ProviderSetupException) { throw; }
                catch (Exception)
                {
                    // Never retain an exception whose text could contain credential material.
                    throw new ProviderSetupException(SetupText.Get("API 키를 암호화하거나 저장하지 못했습니다.", "The API key could not be encrypted or saved."));
                }
            }
        }

        /// <summary>Marks <paramref name="id"/> as the active key passed to omp for <paramref name="provider"/>. Returns false if it was already active.</summary>
        public bool SetActiveKey(string? provider, string? id)
        {
            RequireProvider(provider);
            if (string.IsNullOrEmpty(id) || !KeyEntryId.IsMatch(id!))
                throw new ProviderSetupException(SetupText.Get("API 키 ID 형식이 올바르지 않습니다.", "The API key ID is invalid."));
            lock (_lock)
            {
                try
                {
                    var keys = ReadKeys(forWrite: true, out var hash);
                    var entries = keys[provider!] as JArray;
                    var target = entries?.OfType<JObject>().FirstOrDefault(e => (string?)e["id"] == id);
                    if (target == null)
                        throw new ProviderSetupException(SetupText.Get("저장된 API 키를 찾을 수 없습니다.", "That saved API key was not found."));
                    if (target["active"]?.Type == JTokenType.Boolean && (bool)target["active"]!) return false;
                    foreach (var entry in entries!.OfType<JObject>())
                        entry["active"] = ReferenceEquals(entry, target);
                    WriteKeys(keys, hash);
                    return true;
                }
                catch (ProviderSetupException) { throw; }
                catch (Exception)
                {
                    throw new ProviderSetupException(SetupText.Get("사용할 API 키를 변경하지 못했습니다.", "The active API key could not be changed."));
                }
            }
        }

        public void Remove(string? provider, string? id = null) => Remove(provider, id, out _);

        internal void Remove(string? provider, string? id, out bool launchChanged)
        {
            launchChanged = false;
            RequireProvider(provider);
            if (!string.IsNullOrEmpty(id) && !KeyEntryId.IsMatch(id!))
                throw new ProviderSetupException(SetupText.Get("API 키 ID 형식이 올바르지 않습니다.", "The API key ID is invalid."));
            lock (_lock)
            {
                try
                {
                    var keys = ReadKeys(forWrite: true, out var hash);
                    if (!(keys[provider!] is JArray entries) || entries.Count == 0) return;
                    JObject? target;
                    if (string.IsNullOrEmpty(id))
                    {
                        if (entries.Count > 1)
                            throw new ProviderSetupException(SetupText.Get("삭제할 API 키를 지정하지 않았습니다.", "No API key was specified to remove."));
                        target = entries[0] as JObject;
                    }
                    else
                    {
                        target = entries.OfType<JObject>().FirstOrDefault(e => (string?)e["id"] == id);
                        if (target == null)
                            throw new ProviderSetupException(SetupText.Get("저장된 API 키를 찾을 수 없습니다.", "That saved API key was not found."));
                    }
                    if (target == null) return;
                    var wasActive = target["active"]?.Type == JTokenType.Boolean && (bool)target["active"]!;
                    entries.Remove(target);
                    if (entries.Count == 0)
                    {
                        keys.Remove(provider!);
                    }
                    else if (wasActive || !entries.OfType<JObject>().Any(e => e["active"]?.Type == JTokenType.Boolean && (bool)e["active"]!))
                    {
                        foreach (var entry in entries.OfType<JObject>()) entry["active"] = false;
                        entries[0]!["active"] = true;
                    }
                    WriteKeys(keys, hash);
                    launchChanged = wasActive;
                }
                catch (ProviderSetupException) { throw; }
                catch (Exception)
                {
                    throw new ProviderSetupException(SetupText.Get("저장된 API 키를 삭제하지 못했습니다.", "The saved API key could not be removed."));
                }
            }
        }

        public JArray SavedKeys()
        {
            lock (_lock)
            {
                var keys = ReadKeys();
                var result = new JArray();
                foreach (var provider in CurrentProviders())
                {
                    if (!(keys[provider.Id] is JArray entries)) continue;
                    foreach (var entry in entries.OfType<JObject>())
                    {
                        var row = new JObject
                        {
                            ["id"] = entry["id"]!.DeepClone(),
                            ["provider"] = provider.Id,
                            ["envVar"] = provider.EnvVar,
                            ["savedUtc"] = entry["savedUtc"]!.DeepClone(),
                            ["active"] = entry["active"]?.Type == JTokenType.Boolean && (bool)entry["active"]!,
                        };
                        if (entry["label"]?.Type == JTokenType.String && !string.IsNullOrEmpty((string?)entry["label"]))
                            row["label"] = entry["label"]!.DeepClone();
                        result.Add(row);
                    }
                }
                return result;
            }
        }

        /// <summary>Only the environment-variable names of the provider list can reach an omp launch (the active key per provider).</summary>
        public IReadOnlyDictionary<string, string> GetLaunchEnvironment()
        {
            lock (_lock)
            {
                var result = new Dictionary<string, string>(StringComparer.Ordinal);
                var keys = ReadKeys();
                foreach (var provider in CurrentProviders())
                {
                    if (!(keys[provider.Id] is JArray entries) || entries.Count == 0) continue;
                    var entry = entries.OfType<JObject>().First(e => (bool)e["active"]!);
                    try
                    {
                        var bytes = Dpapi.Transform(Convert.FromBase64String((string)entry["data"]!), true, KeyPurpose);
                        try
                        {
                            var key = new UTF8Encoding(false, true).GetString(bytes);
                            ValidateKey(key);
                            // Two entries of omp can read one variable (OpenCode Go and OpenCode Console): the first in the list keeps it.
                            if (!result.ContainsKey(provider.EnvVar)) result.Add(provider.EnvVar, key);
                        }
                        finally { Array.Clear(bytes, 0, bytes.Length); }
                    }
                    catch (Exception)
                    {
                        _logger.Warn("A saved provider API key could not be decrypted; it was omitted from the omp launch environment.");
                    }
                }
                return result;
            }
        }

        private static string EncryptKey(string key)
        {
            var bytes = Encoding.UTF8.GetBytes(key);
            byte[] encrypted;
            try { encrypted = Dpapi.Transform(bytes, false, KeyPurpose); }
            finally { Array.Clear(bytes, 0, bytes.Length); }
            return Convert.ToBase64String(encrypted);
        }

        private static string? ValidateLabel(string label)
        {
            var trimmed = label.Trim();
            if (trimmed.Length == 0) return null;
            if (trimmed.Length > MaxKeyLabelLength || trimmed.Any(char.IsControl))
                throw new ProviderSetupException(SetupText.Get("API 키 이름이 올바르지 않습니다.", "The API key label is invalid."));
            return trimmed;
        }

        private static string NewKeyId(JArray existing)
        {
            var taken = new HashSet<string>(existing.OfType<JObject>().Select(e => (string?)e["id"] ?? string.Empty), StringComparer.Ordinal);
            string id;
            do { id = "k-" + Guid.NewGuid().ToString("N").Substring(0, 12); }
            while (taken.Contains(id));
            return id;
        }

        private static int TotalEntries(JObject keys) =>
            keys.Properties().Sum(p => p.Value is JArray arr ? arr.Count : 0);

        internal static void ValidateKey(string? key)
        {
            if (key == null || key.Length < 8 || key.Length > 1024 || key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || char.IsSurrogate(c)
                || char.GetUnicodeCategory(c) == UnicodeCategory.Format || char.GetUnicodeCategory(c) == UnicodeCategory.OtherNotAssigned))
                throw new ProviderSetupException(SetupText.Get("API 키 형식이 올바르지 않습니다.", "The API key is invalid."));
        }

        private static void RequireProvider(string? id)
        {
            if (!CurrentProviders().Any(p => p.Id == id)) throw new ProviderSetupException(SetupText.Get("API 키 공급자 목록에 없는 공급자입니다.", "The provider is not in the API-key provider list."));
        }

        // Validate the entire document, including uncatalogued providers. The catalog only controls
        // which credentials can be changed or launched, never which records survive another save.
        internal static JObject ValidateCurrent(JObject root, out int count, bool allowVersionStamp = false)
        {
            var extra = allowVersionStamp && root["version"] != null && root["version"] is not JContainer ? 1 : 0;
            if (root.Count != 1 + extra || root["keys"] is not JObject keys) throw new InvalidDataException();
            count = 0;
            foreach (var property in keys.Properties())
            {
                if (!ProviderId.IsMatch(property.Name) || property.Value is not JArray entries) throw new InvalidDataException();
                var ids = new HashSet<string>(StringComparer.Ordinal);
                var active = 0;
                foreach (var token in entries)
                {
                    if (++count > MaxSavedKeys || token is not JObject entry
                        || entry["id"]?.Type != JTokenType.String || !KeyEntryId.IsMatch((string)entry["id"]!) || !ids.Add((string)entry["id"]!)
                        || entry["data"]?.Type != JTokenType.String || ((string)entry["data"]!).Length > 32768
                        || entry["savedUtc"]?.Type != JTokenType.String || !DateTimeOffset.TryParse((string)entry["savedUtc"]!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _)
                        || entry["active"]?.Type != JTokenType.Boolean)
                        throw new InvalidDataException();
                    if (Convert.FromBase64String((string)entry["data"]!).Length == 0) throw new InvalidDataException();
                    if (entry["label"] != null && (entry["label"]!.Type != JTokenType.String || ((string)entry["label"]!).Length > MaxKeyLabelLength || ((string)entry["label"]!).Any(char.IsControl)))
                        throw new InvalidDataException();
                    if ((bool)entry["active"]!) active++;
                }
                if (entries.Count > 0 && active != 1) throw new InvalidDataException();
            }
            return keys;
        }

        private JObject ReadKeys() => ReadKeys(forWrite: false, out _);

        private JObject ReadKeys(bool forWrite, out string? hash)
        {
            try
            {
                var root = LocalStoreJson.Read(_file, MaxBytes, forWrite, out hash);
                return root == null ? new JObject() : ValidateCurrent(root, out _, allowVersionStamp: !forWrite);
            }
            catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
            {
                if (forWrite)
                {
                    _logger.Warn("The provider credential file could not be read or was corrupt; refusing to overwrite existing keys.");
                    throw new ProviderSetupException(SetupText.Get(
                        "기존 API 키 파일을 읽을 수 없어 저장을 중단했습니다. 파일이 사용 중이거나 손상되었는지 확인해 주세요.",
                        "Could not read the existing API key file, so saving was aborted. Check whether the file is in use or corrupt."));
                }
                _logger.Warn("The provider credential file could not be read or was corrupt; treating it as empty.");
                hash = null;
                return new JObject();
            }
        }

        private void WriteKeys(JObject keys, string? hash)
        {
            var payload = new JObject { ["keys"] = keys }.ToString(Formatting.None);
            LocalStoreJson.Write(_file, payload, MaxBytes, hash);
        }

        private sealed class Provider
        {
            public Provider(string id, string label, string envVar) { Id = id; Label = label; EnvVar = envVar; }
            public string Id { get; }
            public string Label { get; }
            public string EnvVar { get; }
        }
    }

    /// <summary>A fixed, credential-free explanation safe to publish to the setup UI.</summary>
    internal sealed class ProviderSetupException : Exception
    {
        public ProviderSetupException(string message) : base(message) { }
    }
}
