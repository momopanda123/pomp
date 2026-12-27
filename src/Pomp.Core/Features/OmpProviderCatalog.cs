using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Internal;

namespace Pomp.Features
{
    /// <summary>
    /// What omp's sign-in entries are, as far as its RPC does not say: <c>get_login_providers</c> answers id, name, available and
    /// authenticated only. The embedded OmpProviderDefaults.json holds the entries known when POMP was built; they stand until the installed
    /// omp reports its own, which replace them (<see cref="ApplyRuntimeCatalog"/>): an entry it dropped, or signs in to another way now, is
    /// not kept. Both have the same shape, and every reader sees one whole snapshot.
    /// </summary>
    internal static class OmpProviderCatalog
    {
        private const string DefaultsResource = "Pomp.Features.OmpProviderDefaults.json";
        private const int MaxNameLength = 200;
        /// <summary>The catalog is lists of rows of strings; deeper JSON is refused before it can exhaust the stack.</summary>
        private const int MaxJsonDepth = 16;
        /// <summary>A variable POMP may put into an omp launch: never one of its own.</summary>
        private static readonly Regex VariableName = new Regex("\\A(?!POMP_)[A-Z][A-Z0-9_]{1,63}\\z", RegexOptions.CultureInvariant);
        private static readonly Snapshot Defaults = LoadDefaults();
        private static volatile Snapshot _current = Defaults;
        private static readonly string[] Lists = { "storedUnder", "apiKeys", "selfHosted", "keyVariables" };

        /// <summary>The whole catalog as it is now, for a reader that needs more than one of its lists.</summary>
        public static Snapshot Current => _current;

        /// <summary>Sign-in entries whose credential omp stores under another provider (<c>openai-codex-device</c> as <c>openai-codex</c>).</summary>
        public static IReadOnlyDictionary<string, string> StoredUnder => _current.StoredUnder;

        /// <summary>
        /// The entries a key alone connects, in the order of their ids. The model servers the user runs (vLLM, Ollama, LM Studio, ...)
        /// are not among them: omp reaches such a server at a fixed local address, and the local model server form takes the address.
        /// </summary>
        public static IReadOnlyList<ApiKeyEntry> ApiKeys => _current.ApiKeys;

        /// <summary>Whether omp signs in to the entry with a pasted key instead of a sign-in: a hosted service, or a server the user runs.</summary>
        public static bool IsApiKey(string id) => _current.PastedKeyIds.Contains(id);

        /// <summary>
        /// Makes the installed omp's own entries (<c>storedUnder</c> [id, stored as], <c>apiKeys</c> [id, name, variable], <c>selfHosted</c>
        /// [id, name], <c>keyVariables</c> [id, variable]) the whole catalog. A row that is not usable is skipped.
        /// </summary>
        /// <returns>False when the format is not known (<see cref="Read"/>): the catalog stays as it was.</returns>
        public static bool ApplyRuntimeCatalog(JObject? data)
        {
            if (data == null || Read(data) is not { } catalog) return false;
            _current = catalog;
            return true;
        }

        /// <summary>The extension command that reports the catalog, and what its answer (a notification) starts with.</summary>
        public const string Command = "pomp-provider-meta";
        private const string AnswerPrefix = Command + ":";
        private const int MaxAnswerLength = 1024 * 1024;

        public static bool IsAnswer(string? message) => message != null && message.StartsWith(AnswerPrefix, StringComparison.Ordinal);

        /// <summary>The payload of an answer (<see cref="IsAnswer"/>); null when it is malformed.</summary>
        public static JObject? ParseAnswer(string message)
        {
            if (!IsAnswer(message) || message.Length > MaxAnswerLength) return null;
            try { return ReadObject(new StringReader(Encoding.UTF8.GetString(Convert.FromBase64String(message.Substring(AnswerPrefix.Length))))); }
            catch (Exception ex) when (ex is FormatException || ex is JsonException) { return null; }
        }

        private const int MaxCacheBytes = 1024 * 1024;
        private static string CacheFile(string dataDirectory) => Path.Combine(Path.GetFullPath(dataDirectory), "omp", "provider-catalog.json");
        private static bool IsLink(FileSystemInfo entry) => entry.Exists && (entry.Attributes & FileAttributes.ReparsePoint) != 0;

        /// <summary>Applies the runtime catalog the last engine reported, so it holds before this process's engine reports again.</summary>
        public static void LoadCached(string dataDirectory, IPompLogger logger)
        {
            // A catalog applied in this process is at least as new as the file.
            if (!ReferenceEquals(_current, Defaults)) return;
            try
            {
                var file = new FileInfo(CacheFile(dataDirectory));
                if (!file.Exists || IsLink(file) || IsLink(file.Directory!) || file.Length > MaxCacheBytes) return;
                // An engine may have answered while the file was read.
#pragma warning disable CS0420 // Interlocked is as strong as the volatile access it replaces.
                if (Read(ReadObject(new StreamReader(file.FullName, Encoding.UTF8))) is { } saved) Interlocked.CompareExchange(ref _current, saved, Defaults);
#pragma warning restore CS0420
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException || ex is JsonException)
            {
                logger.Debug("Could not read the saved provider catalog: " + ex.Message);
            }
        }

        /// <summary>Keeps the lists of an applied runtime catalog for the next start.</summary>
        public static void SaveCached(string dataDirectory, JObject payload, IPompLogger logger)
        {
            try
            {
                var file = new FileInfo(CacheFile(dataDirectory));
                if (IsLink(file) || IsLink(file.Directory!)) return;
                var lists = new JObject();
                foreach (var name in Lists)
                    if (payload[name] is JArray rows) lists[name] = rows;
                var text = lists.ToString(Formatting.None);
                if (Encoding.UTF8.GetByteCount(text) <= MaxCacheBytes) AtomicFile.WriteAllText(file.FullName, text);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                logger.Debug("Could not save the provider catalog: " + ex.Message);
            }
        }

        /// <summary>Back to the embedded entries (tests).</summary>
        internal static void ResetToDefaults() => _current = Defaults;

        private static Snapshot LoadDefaults()
        {
            using (var stream = typeof(OmpProviderCatalog).Assembly.GetManifestResourceStream(DefaultsResource)!)
                return Read(ReadObject(new StreamReader(stream, Encoding.UTF8))) ?? throw new InvalidDataException(DefaultsResource);
        }

        /// <summary>The one object <paramref name="text"/> holds; closes it.</summary>
        /// <exception cref="JsonException">Not an object, nested too deeply, or followed by other text.</exception>
        private static JObject ReadObject(TextReader text)
        {
            using (var reader = new JsonTextReader(text) { MaxDepth = MaxJsonDepth, DateParseHandling = DateParseHandling.None })
            {
                var data = JObject.Load(reader);
                while (reader.Read()) { }
                return data;
            }
        }

        /// <summary>
        /// The usable rows of <paramref name="data"/>; null when it is not a catalog. One without API-key entries counts only when it is
        /// complete: every list is there, the one of the API keys is empty and no other holds nothing but unusable rows.
        /// </summary>
        private static Snapshot? Read(JObject data)
        {
            var storedUnder = new Dictionary<string, string>(StringComparer.Ordinal);
            var apiKeys = new SortedDictionary<string, ApiKeyEntry>(StringComparer.Ordinal);
            var pastedKeyIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in Rows(data, "storedUnder", 2))
            {
                // An entry stored under itself would never count as an account (ProviderSetup).
                if (!SetupSanitize.IsProviderId(row[1]) || row[0] == row[1]) continue;
                storedUnder[row[0]] = row[1];
            }

            foreach (var row in Rows(data, "apiKeys", 3))
            {
                if (SetupSanitize.Line(row[1], MaxNameLength) is not { } name || !VariableName.IsMatch(row[2])) continue;
                apiKeys[row[0]] = new ApiKeyEntry(row[0], name, row[2]);
                pastedKeyIds.Add(row[0]);
            }

            foreach (var row in Rows(data, "selfHosted", 2))
            {
                if (SetupSanitize.Line(row[1], MaxNameLength) == null) continue;
                apiKeys.Remove(row[0]);
                pastedKeyIds.Add(row[0]);
            }

            var keyVariables = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in Rows(data, "keyVariables", 2))
                if (VariableName.IsMatch(row[1])) keyVariables[row[0]] = row[1];

            bool Understood(string list, int usable) => data[list] is JArray rows && (rows.Count == 0 || usable > 0);
            if (apiKeys.Count == 0 && !(Understood("apiKeys", 0) && Understood("storedUnder", storedUnder.Count) &&
                Understood("selfHosted", pastedKeyIds.Count) && Understood("keyVariables", keyVariables.Count))) return null;
            return new Snapshot(storedUnder, apiKeys.Values.ToArray(), pastedKeyIds, Understood("keyVariables", keyVariables.Count) ? keyVariables : null);
        }

        /// <summary>The rows of one list that are <paramref name="columns"/> strings and start with a provider id.</summary>
        private static IEnumerable<string[]> Rows(JObject data, string list, int columns)
        {
            if (data[list] is not JArray rows) yield break;
            foreach (var row in rows.OfType<JArray>())
            {
                if (row.Count != columns || row.Any(cell => cell.Type != JTokenType.String)) continue;
                var values = row.Select(cell => (string)cell!).ToArray();
                if (SetupSanitize.IsProviderId(values[0])) yield return values;
            }
        }

        /// <summary>One state of the catalog; never changed once published.</summary>
        internal sealed class Snapshot
        {
            public Snapshot(IReadOnlyDictionary<string, string> storedUnder, IReadOnlyList<ApiKeyEntry> apiKeys, HashSet<string> pastedKeyIds,
                IReadOnlyDictionary<string, string>? keyVariables)
            {
                KeyVariables = keyVariables;
                StoredUnder = storedUnder;
                ApiKeys = apiKeys;
                PastedKeyIds = pastedKeyIds;
            }

            public IReadOnlyDictionary<string, string> StoredUnder { get; }
            public IReadOnlyList<ApiKeyEntry> ApiKeys { get; }
            public HashSet<string> PastedKeyIds { get; }
            /// <summary>
            /// The variable omp reads a key from, for each of its providers that has one, however omp signs in to it. Null when the
            /// catalog does not say (the embedded one, or one saved by an older POMP).
            /// </summary>
            public IReadOnlyDictionary<string, string>? KeyVariables { get; }

            public bool Matches(Snapshot other) =>
                Same(StoredUnder, other.StoredUnder) && Same(KeyVariables, other.KeyVariables) && PastedKeyIds.SetEquals(other.PastedKeyIds) &&
                ApiKeys.Select(key => (key.Id, key.Name, key.EnvironmentVariable)).SequenceEqual(other.ApiKeys.Select(key => (key.Id, key.Name, key.EnvironmentVariable)));

            private static bool Same(IReadOnlyDictionary<string, string>? left, IReadOnlyDictionary<string, string>? right) =>
                left == null || right == null ? left == right : left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var value) && value == pair.Value);
        }

        internal sealed class ApiKeyEntry
        {
            public ApiKeyEntry(string id, string name, string environmentVariable) { Id = id; Name = name; EnvironmentVariable = environmentVariable; }
            public string Id { get; }
            /// <summary>omp's own name of the entry ("Gemini API key", "MiniMax Token Plan (China)").</summary>
            public string Name { get; }
            /// <summary>The variable omp reads this provider's key from.</summary>
            public string EnvironmentVariable { get; }
        }
    }
}
