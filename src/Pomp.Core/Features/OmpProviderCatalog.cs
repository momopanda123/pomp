using System;
using System.Collections.Generic;
using System.Linq;

namespace Pomp.Features
{
    /// <summary>
    /// What the sign-in entries of the bundled omp are, as far as its RPC does not say: <c>get_login_providers</c> answers id, name,
    /// available and authenticated only. The rows are OmpProviderCatalog.g.cs, which the engine build (build/omp-providers.mjs) writes
    /// from the compiled auth and provider rules of the pinned source: they change with the engine, never by hand.
    /// </summary>
    internal static partial class OmpProviderCatalog
    {
        private static readonly HashSet<string> PastedKeyIds;

        // In the constructor, not in initializers: the rows are in the other part of the class, and initializers of two parts run in no set order.
        static OmpProviderCatalog()
        {
            StoredUnder = StoredUnderRows.ToDictionary(row => row[0], row => row[1], StringComparer.Ordinal);
            ApiKeys = ApiKeyRows.Select(row => new ApiKeyEntry(row[0], row[1], row[2])).ToArray();
            PastedKeyIds = new HashSet<string>(ApiKeyRows.Concat(SelfHostedRows).Select(row => row[0]), StringComparer.Ordinal);
        }

        /// <summary>Sign-in entries whose credential omp stores under another provider (<c>openai-codex-device</c> as <c>openai-codex</c>).</summary>
        public static IReadOnlyDictionary<string, string> StoredUnder { get; }

        /// <summary>
        /// The entries a key alone connects, in the order of their ids. The model servers the user runs (vLLM, Ollama, LM Studio, ...)
        /// are not among them: omp reaches such a server at a fixed local address, and the local model server form takes the address.
        /// </summary>
        public static IReadOnlyList<ApiKeyEntry> ApiKeys { get; }

        /// <summary>Whether omp signs in to the entry with a pasted key instead of a sign-in: a hosted service, or a server the user runs.</summary>
        public static bool IsApiKey(string id) => PastedKeyIds.Contains(id);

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
