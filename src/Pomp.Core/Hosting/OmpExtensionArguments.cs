using System.Linq;
using System;
using System.Collections.Generic;
using System.IO;

namespace Pomp.Hosting
{
    /// <summary>
    /// The omp command-line arguments that load pomp's omp-side package (pomp-context extension, pre-edit guard, vs-project skill).
    /// Kept in one small class on purpose: it is the single place that knows how omp is told about the package.
    /// </summary>
    /// <remarks>
    /// The package is loaded as a directory: <c>-e &lt;absolute path of omp-extension&gt;</c> (two argv elements). omp reads the
    /// <c>omp.extensions</c> manifest of its <c>package.json</c> and discovers <c>skills/</c> only from a directory root.
    /// When the optional package is off, load just the question policy and the <see cref="Guards"/> as individual modules. Ordering rule
    /// (see <see cref="OmpLaunchArguments"/>): omp's argument parser can glue following non-flag tokens onto a <c>-e</c> value that has
    /// no <c>.ts</c>/<c>.js</c> suffix, so the element after the directory must be a flag (<c>--...</c>) or the directory must be last.
    /// </remarks>
    public static class OmpExtensionArguments
    {
        /// <summary>Name of the package folder inside the extension's install directory.</summary>
        public const string PackageDirectoryName = "omp-extension";

        /// <summary>
        /// <c>["-e", "&lt;extension root&gt;\omp-extension"]</c> when that folder holds a <c>package.json</c>; empty otherwise.
        /// </summary>
        /// <param name="extensionRoot">The install folder of the extension (<see cref="Pomp.Hosting.IPompHostEnvironment.ExtensionDirectory"/>);
        /// the <c>omp-extension</c> folder itself is accepted too.</param>
        public static IReadOnlyList<string> Build(string extensionRoot) =>
            ChatPolicies(FindPackageDirectory(extensionRoot), loadPackage: true, questions: true);

        /// <summary>What must hold in every chat: file permissions, the roles omp may start, and that a stopped reply changes no more files.</summary>
        private static readonly string[] Guards = { "permissions.ts", "role-guard.ts", "stop-guard.ts" };

        // Keep explicit files in the same loader as the package. Trusted mode cannot be
        // combined with -e and would also override the separate extension-discovery option.
        internal static IReadOnlyList<string> ChatPolicies(string? package, bool loadPackage, bool questions)
        {
            var arguments = new List<string>();
            if (!questions)
            {
                arguments.Add("--append-system-prompt");
                arguments.Add(Features.ChatQuestionPreference.TextOnlyInstruction);
            }
            if (package == null) return arguments;
            if (loadPackage)
            {
                arguments.Add("-e");
                arguments.Add(package);
            }
            else
            {
                foreach (var module in questions ? Guards.Prepend("questions.ts") : Guards)
                {
                    arguments.Add("-e");
                    arguments.Add(Path.Combine(package, "extensions", module));
                }
            }
            return arguments;
        }

        /// <summary>Require the shipped module in the installed package manifest, not merely a nonempty -e argument.</summary>
        internal static bool ContainsModule(string? extensionRoot, string relative)
        {
            try
            {
                var directory = FindPackageDirectory(extensionRoot); if (directory == null) return false;
                var file = Path.Combine(directory, "package.json");
                Pomp.Features.ProjectData.CheckDirectPath(file);
                if (new FileInfo(file).Length > 65536) return false;
                var manifest = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(file));
                if (!(manifest["omp"]?["extensions"] is Newtonsoft.Json.Linq.JArray modules) || !modules.Any(m => m.Type == Newtonsoft.Json.Linq.JTokenType.String && (string?)m == relative)) return false;
                var target = Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar));
                Pomp.Features.ProjectData.CheckDirectPath(target);
                return File.Exists(target);
            }
            catch { return false; }
        }

        /// <summary>Absolute path of the omp-side package folder (the one with <c>package.json</c>), or null when it is not installed.</summary>
        public static string? FindPackageDirectory(string? extensionRoot)
        {
            if (string.IsNullOrWhiteSpace(extensionRoot))
            {
                return null;
            }

            try
            {
                var root = Path.GetFullPath(extensionRoot!);
                var nested = Path.Combine(root, PackageDirectoryName);
                if (File.Exists(Path.Combine(nested, "package.json")))
                {
                    return nested;
                }

                if (File.Exists(Path.Combine(root, "package.json"))
                    && string.Equals(Path.GetFileName(root.TrimEnd('\\', '/')), PackageDirectoryName, StringComparison.OrdinalIgnoreCase))
                {
                    return root.TrimEnd('\\', '/');
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is System.Security.SecurityException)
            {
                // An unusable path simply means "not installed".
            }

            return null;
        }
    }

    /// <summary>Assembles the omp command line (architecture.md §4).</summary>
    internal static class OmpLaunchArguments
    {
        /// <summary>omp flag that turns off its own extension/hook discovery; explicit <c>-e</c> paths still load.</summary>
        public const string NoExtensionDiscovery = "--no-extensions";

        /// <summary>
        /// <c>--mode rpc-ui --cwd &lt;root&gt; --approval-mode always-ask --config &lt;overlay&gt; [--session-dir &lt;dir&gt;] [--plugin-dir &lt;dir&gt;] [--no-extensions] [extension args] [--model m] [--thinking t] [extra...]</c>.
        /// Every element is its own argv entry (quoting is the launcher's job). The extension arguments keep their place unless the
        /// element following them would not be a flag; then they move to the very end, so a <c>-e</c> directory value is never followed
        /// by a bare token that omp's parser could glue onto it.
        /// </summary>
        /// <param name="loadDiscoveredExtensions">False adds <see cref="NoExtensionDiscovery"/>: omp then loads no extensions or hooks
        /// from the user profile, installed plugins or the workspace's <c>.omp</c> folder (they run unsandboxed), only pomp's own package.</param>
        /// <param name="sessionDirectory">Where omp keeps and looks up the conversation files (the workspace's <c>.pomp/local/sessions</c>).</param>
        /// <param name="pluginDirectory">The copy of the project's roles omp reads as a plugin folder (<c>.pomp/local/engine-plugin</c>).</param>
        public static List<string> Build(
            string workingDirectory,
            string overlayPath,
            bool loadDiscoveredExtensions,
            IReadOnlyList<string> extensionArguments,
            string? model,
            string? thinkingLevel,
            IReadOnlyList<string> extraArguments,
            string? sessionDirectory = null,
            string? pluginDirectory = null)
        {
            var arguments = new List<string>
            {
                "--mode", "rpc-ui",
                "--cwd", workingDirectory,
                // A permissive launch could approve a later call inside omp after the user tightened the mode.
                // Keep native reads and explicit omp policies; let POMP decide each mode-based select.
                "--approval-mode", "always-ask",
                "--config", overlayPath,
            };

            if (!string.IsNullOrEmpty(sessionDirectory))
            {
                arguments.Add("--session-dir");
                arguments.Add(sessionDirectory!);
            }

            if (!string.IsNullOrEmpty(pluginDirectory))
            {
                arguments.Add("--plugin-dir");
                arguments.Add(pluginDirectory!);
            }

            if (!loadDiscoveredExtensions)
            {
                arguments.Add(NoExtensionDiscovery);
            }

            var tail = new List<string>();
            if (!string.IsNullOrWhiteSpace(model))
            {
                tail.Add("--model");
                tail.Add(model!.Trim());
            }

            if (!string.IsNullOrWhiteSpace(thinkingLevel))
            {
                tail.Add("--thinking");
                tail.Add(thinkingLevel!.Trim());
            }

            foreach (var argument in extraArguments)
            {
                if (argument == "--cwd" || argument.StartsWith("--cwd=", StringComparison.Ordinal))
                    throw new ArgumentException(PompLanguage.Pick(
                        "추가 인수에서 --cwd를 제거하세요. POMP는 열린 작업 영역의 스킬과 MCP 설정을 사용해요.",
                        "Remove --cwd from Extra arguments. POMP uses the open workspace for skills and MCP configuration."));
                // omp parses --flag=value for boolean flags too; --auto-approve takes precedence even over
                // an explicit --approval-mode. Fail visibly rather than starting with a bypassed gate.
                if (argument is "--approval-mode" or "--auto-approve" or "--yolo" ||
                    argument.StartsWith("--approval-mode=", StringComparison.Ordinal) ||
                    argument.StartsWith("--auto-approve=", StringComparison.Ordinal) ||
                    argument.StartsWith("--yolo=", StringComparison.Ordinal))
                    throw new ArgumentException(PompLanguage.Pick(
                        "추가 인수의 승인 옵션을 제거하고 POMP의 승인 모드를 사용해 주세요.",
                        "Remove approval flags from Extra arguments and use POMP's approval mode instead."));
                tail.Add(argument);
            }

            var extensionFirst = tail.Count == 0 || tail[0].StartsWith("--", StringComparison.Ordinal);
            if (extensionFirst)
            {
                arguments.AddRange(extensionArguments);
                arguments.AddRange(tail);
            }
            else
            {
                arguments.AddRange(tail);
                arguments.AddRange(extensionArguments);
            }

            return arguments;
        }
    }
}
