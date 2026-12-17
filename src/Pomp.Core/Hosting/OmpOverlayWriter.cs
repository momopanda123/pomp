using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Pomp.Features;
using Pomp.Internal;

namespace Pomp.Hosting
{
    /// <summary>
    /// Writes the omp config overlay (<c>--config</c>) that pre-approves the host tools: omp treats tools without an approval
    /// declaration as "exec" and would prompt for every call under <c>--approval-mode always-ask</c>, but the pomp host
    /// gates its own tools (<c>PermissionGate</c>), so double prompts are avoided.
    /// </summary>
    internal static class OmpOverlayWriter
    {
        /// <summary>Default outer auto-retry cap when the user has not configured <c>retry.maxRetries</c> (omp's built-in 10 stalls for ~10 minutes on connection loss).</summary>
        internal const int DefaultMaxRetries = 3;

        private static readonly Regex PlainKey = new Regex("^[A-Za-z_][A-Za-z0-9_.\\-]*$", RegexOptions.CultureInvariant);

        /// <summary>
        /// omp's <c>skills.*</c> switches for the folders of other programs, all written false: <c>~/.agents</c> and
        /// <c>&lt;project&gt;/.agents</c> (also <c>.agent</c>), <c>~/.claude</c> and <c>&lt;project&gt;/.claude</c>, and <c>~/.codex</c>.
        /// omp's own folders (<c>enablePiUser</c>/<c>enablePiProject</c>: <c>~/.omp/agent/skills</c> and <c>&lt;project&gt;/.omp/skills</c>)
        /// stay on, as do the custom directories below.
        /// </summary>
        private static readonly string[] OtherProgramSkillSources =
        {
            "enableAgentsUser", "enableAgentsProject", "enableClaudeUser", "enableClaudeProject", "enableCodexUser",
        };

        private static readonly HashSet<string> ReservedWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "true", "false", "null", "yes", "no", "on", "off", "y", "n", "~",
        };

        /// <summary>
        /// The overlay text: <c>tools.approval.&lt;name&gt;: allow</c> for every host tool, and <c>deny</c> for
        /// <paramref name="deniedTools"/> (omp built-ins the user turned off; a user <c>deny</c> wins in every approval mode).
        /// A name in both lists stays allowed: host tools are gated by the host itself.
        /// With <paramref name="computer"/> (docs/architecture.md §8.5): omp's computer helpers start off (a conversation switches them on
        /// with <c>/computer on</c>), browser control follows the option but never runs with the network tools denied, and the computer
        /// helpers get <see cref="ComputerUse.ApprovalPolicy"/>.
        /// With <paramref name="worktreeBase"/> (docs/architecture.md §8.11): task isolation is available, and an isolated task's changes
        /// stay a patch under that folder (never applied by omp) until the user accepts the isolated result.
        /// With <paramref name="dictation"/> (docs/architecture.md "음성 입력"): omp's speech-to-text is on (its RPC dictation commands refuse
        /// otherwise), with the spoken language and the on-device model of the options as omp's <c>dictation</c> model role.
        /// With <paramref name="modelRoles"/>: writes the configured omp chat model roles (<c>smol</c>, <c>slow</c>, <c>task</c>,
        /// <c>plan</c>, <c>commit</c>, <c>vision</c>) into the same <c>modelRoles</c> mapping. Only configured roles are written:
        /// omp merges <c>modelRoles</c> by key, so unconfigured roles fall back to the user's omp config or built-in defaults.
        /// Always: <c>tools.commands: false</c> (every enabled tool is a top-level tool call under its own name; omp's default runs rarely
        /// used tools as commands inside <c>bash</c>, where a call that needs approval returns at once as a background job and the host
        /// cannot answer it), and the other programs' skill folders are off (<see cref="OtherProgramSkillSources"/>).
        /// <c>task.maxRecursionDepth</c> permits only the main agent to delegate. A <paramref name="nativeWorker"/> is already
        /// a child even though it owns its RPC connection: it gets neither task nor eval's agent(), and may not switch models.
        /// <paramref name="skillDirectories"/> and <paramref name="disabledExtensions"/> are the merged arrays: omp replaces arrays
        /// wholesale at each layer, so the overlay repeats the user's and the workspace's own values together with POMP's.
        /// </summary>
        public static string Build(IEnumerable<string> toolNames, IEnumerable<string>? deniedTools = null, ComputerUseOptions? computer = null, IEnumerable<string>? skillDirectories = null, string? worktreeBase = null, IEnumerable<string>? disabledExtensions = null, DictationOptions? dictation = null, bool textQuestionsOnly = false, bool extendedContext = false, IReadOnlyDictionary<string, string>? modelRoles = null, IEnumerable<string>? disabledProviders = null, bool nativeWorker = false, int? defaultMaxRetries = null)
        {
            var text = new StringBuilder();
            text.Append("# Generated by pomp on every start. Do not edit: changes are overwritten.\n");
            text.Append(extendedContext ? "extendedContext: true\n" : "extendedContext: false\n");
            // Never auto-select an old Google OAuth credential, including for an agent or a restored journal.
            text.Append("disabledProviders:\n  - antigravity-cli\n  - google-antigravity\n  - google-gemini-cli\n  - antigravity-acp\n");
            if (disabledProviders != null)
                foreach (var provider in disabledProviders)
                    if (!AcpCatalog.IsReserved(provider)) text.Append("  - ").Append(QuoteKey(provider)).Append('\n');
            var denied = new List<string>(deniedTools ?? Array.Empty<string>());
            if (textQuestionsOnly) text.Append("ask:\n  enabled: false\n");
            if (computer != null)
            {
                text.Append("computer:\n  enabled: false\n");
                text.Append("browser:\n  enabled: ").Append(computer.Browser && !denied.Contains("browser") ? "true" : "false").Append('\n');
            }

            if (dictation != null)
            {
                text.Append("stt:\n  enabled: true\n  language: ").Append(DoubleQuote(Dictation.EngineLanguage(dictation))).Append('\n');
            }

            var hasModelRoles = false;
            void AddModelRole(string role, string value)
            {
                if (!hasModelRoles)
                {
                    text.Append("modelRoles:\n");
                    hasModelRoles = true;
                }
                text.Append("  ").Append(QuoteKey(role)).Append(": ").Append(QuoteKey(value)).Append('\n');
            }

            if (dictation != null)
            {
                AddModelRole("dictation", Dictation.EngineModel(dictation.Model));
            }

            if (modelRoles != null)
            {
                foreach (var role in ModelRoleSettings.SupportedRoles)
                {
                    if (modelRoles.TryGetValue(role, out var raw))
                    {
                        var normalized = ModelRoleSettings.NormalizeValue(raw);
                        if (normalized.Length > 0) AddModelRole(role, normalized);
                    }
                }
            }

            text.Append(nativeWorker ? "task:\n  maxRecursionDepth: 0\n" : "task:\n  maxRecursionDepth: 1\n");
            if (worktreeBase != null)
            {
                text.Append("  isolation:\n    enabled: true\n    merge: patch\n    apply: false\n");
                text.Append("worktree:\n  base: ").Append(QuoteKey(worktreeBase)).Append('\n');
            }
            if (nativeWorker || defaultMaxRetries.HasValue)
            {
                text.Append("retry:\n");
                if (nativeWorker) text.Append("  modelFallback: false\n  usageAwareFallback: false\n");
                if (defaultMaxRetries.HasValue) text.Append("  maxRetries: ").Append(defaultMaxRetries.Value.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }
            if (nativeWorker)
            {
                text.Append("contextPromotion:\n  enabled: false\n");
                text.Append("providers:\n  anthropic:\n    serverSideFallback: false\n");
                text.Append("autolearn:\n  enabled: false\n");
            }

            text.Append("skills:\n");
            foreach (var key in OtherProgramSkillSources) text.Append("  ").Append(key).Append(": false\n");
            if (skillDirectories != null)
            {
                text.Append("  customDirectories:\n");
                foreach (var directory in skillDirectories) text.Append("    - ").Append(QuoteKey(directory)).Append('\n');
            }

            if (disabledExtensions != null)
            {
                text.Append("disabledExtensions:");
                var start = text.Length;
                foreach (var entry in disabledExtensions) text.Append("\n  - ").Append(QuoteKey(entry));
                if (text.Length == start) text.Append(" []");
                text.Append('\n');
            }

            // Only this key of `tools` is written besides `approval`: omp merges mappings by key, so the user's other tool settings stay.
            text.Append("tools:\n  commands: false\n");
            var any = false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void Add(string name, string policy)
            {
                if (string.IsNullOrEmpty(name) || !seen.Add(name))
                {
                    return;
                }

                if (!any)
                {
                    text.Append("  approval:\n");
                    any = true;
                }

                text.Append("    ").Append(QuoteKey(name)).Append(": ").Append(policy).Append('\n');
            }

            if (textQuestionsOnly) Add("ask", "deny");
            if (nativeWorker) Add("task", "deny");
            foreach (var name in toolNames)
            {
                Add(name, "allow");
            }

            foreach (var name in denied)
            {
                Add(name, "deny");
            }

            var computerPolicy = computer == null ? null : ComputerUse.ApprovalPolicy(computer);
            if (computerPolicy != null) Add("computer", computerPolicy);
            // Browser is exec-tier under the fixed always-ask engine. Leave explicit denies in lower config
            // layers intact; the computer guard refuses a configuration that would bypass confirmation.

            if (!any)
            {
                // omp requires a mapping at the root; keep the file valid even without tools.
                text.Append("  approval: {}\n");
            }

            return text.ToString();
        }

        public static void Write(string path, IEnumerable<string> toolNames, IEnumerable<string>? deniedTools = null, ComputerUseOptions? computer = null, IEnumerable<string>? skillDirectories = null, string? worktreeBase = null, IEnumerable<string>? disabledExtensions = null, DictationOptions? dictation = null, bool textQuestionsOnly = false, bool extendedContext = false, IReadOnlyDictionary<string, string>? modelRoles = null, IEnumerable<string>? disabledProviders = null, int? defaultMaxRetries = null) =>
            AtomicFile.WriteAllText(path, Build(toolNames, deniedTools, computer, skillDirectories, worktreeBase, disabledExtensions, dictation, textQuestionsOnly, extendedContext, modelRoles, disabledProviders, defaultMaxRetries: defaultMaxRetries));

        internal static string QuoteKey(string key)
        {
            if (PlainKey.IsMatch(key) && !ReservedWords.Contains(key))
            {
                return key;
            }

            var quoted = new StringBuilder("'");
            foreach (var c in key)
            {
                if (c == '\'')
                {
                    quoted.Append("''");
                }
                else if (c < ' ')
                {
                    // Control characters cannot appear in a single-quoted scalar; escape via a double-quoted form instead.
                    return DoubleQuote(key);
                }
                else
                {
                    quoted.Append(c);
                }
            }

            quoted.Append('\'');
            return quoted.ToString();
        }

        private static string DoubleQuote(string key)
        {
            var quoted = new StringBuilder("\"");
            foreach (var c in key)
            {
                switch (c)
                {
                    case '"':
                        quoted.Append("\\\"");
                        break;
                    case '\\':
                        quoted.Append("\\\\");
                        break;
                    case '\n':
                        quoted.Append("\\n");
                        break;
                    case '\r':
                        quoted.Append("\\r");
                        break;
                    case '\t':
                        quoted.Append("\\t");
                        break;
                    default:
                        if (c < ' ')
                        {
                            quoted.Append("\\u").Append(((int)c).ToString("x4"));
                        }
                        else
                        {
                            quoted.Append(c);
                        }

                        break;
                }
            }

            quoted.Append('"');
            return quoted.ToString();
        }
    }
}
