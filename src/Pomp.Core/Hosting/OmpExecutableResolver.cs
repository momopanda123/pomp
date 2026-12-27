using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Pomp.Hosting
{
    /// <summary>Outcome of <see cref="OmpExecutableResolver"/>.</summary>
    public sealed class OmpExecutableResolution
    {
        public OmpExecutableResolution(string? path, string? source, IReadOnlyList<string> searched, string? configuredPathProblem)
        {
            Path = path;
            Source = source;
            Searched = searched;
            ConfiguredPathProblem = configuredPathProblem;
        }

        /// <summary>Full path of the omp executable, or null when none was found.</summary>
        public string? Path { get; }

        /// <summary>Where it came from: <c>settings</c>, <c>PATH</c> or <c>well-known</c>.</summary>
        public string? Source { get; }

        /// <summary>Every location that was checked, in order.</summary>
        public IReadOnlyList<string> Searched { get; }

        /// <summary>Set when a path was configured in the options but does not exist (resolution then continued with the other sources).</summary>
        public string? ConfiguredPathProblem { get; }

        public bool Found => Path != null;
    }

    /// <summary>
    /// Locates the user's own omp (and bun) installation. omp: the path from the options page, then PATH (<c>omp.exe</c>,
    /// <c>omp.cmd</c>, <c>omp.bat</c>), then optionally the registered user and machine PATH (an install made after Visual Studio
    /// started), then well-known install locations (<c>%LOCALAPPDATA%\omp\omp.exe</c>, <c>%BUN_INSTALL%\bin\omp.exe</c>,
    /// <c>%USERPROFILE%\.bun\bin\omp.exe</c>, <c>%APPDATA%\npm\omp.cmd</c>).
    /// </summary>
    public sealed class OmpExecutableResolver
    {
        private static readonly string[] ExecutableNames = { "omp.exe", "omp.cmd", "omp.bat" };
        private static readonly string[] BunNames = { "bun.exe" };
        private static readonly Regex VariableReference = new Regex("%([^%;]+)%", RegexOptions.CultureInvariant);

        private readonly Func<string, bool> _fileExists;
        private readonly Func<string, string?> _getEnvironmentVariable;
        private readonly Func<string, string?>? _getRegisteredVariable;

        public OmpExecutableResolver()
            : this(null, null)
        {
        }

        /// <param name="fileExists">File existence probe (tests inject one).</param>
        /// <param name="getEnvironmentVariable">Environment lookup (tests inject one).</param>
        public OmpExecutableResolver(Func<string, bool>? fileExists, Func<string, string?>? getEnvironmentVariable)
            : this(fileExists, getEnvironmentVariable, null)
        {
        }

        /// <param name="fileExists">File existence probe (tests inject one).</param>
        /// <param name="getEnvironmentVariable">Environment lookup (tests inject one).</param>
        /// <param name="getRegisteredVariable">
        /// A variable as registered for the user and the machine now. When null it is read from there, unless
        /// <paramref name="getEnvironmentVariable"/> replaces the environment (then nothing is registered).
        /// </param>
        public OmpExecutableResolver(Func<string, bool>? fileExists, Func<string, string?>? getEnvironmentVariable, Func<string, string?>? getRegisteredVariable)
        {
            _fileExists = fileExists ?? File.Exists;
            _getEnvironmentVariable = getEnvironmentVariable ?? (name => Environment.GetEnvironmentVariable(name));
            _getRegisteredVariable = getRegisteredVariable ?? (getEnvironmentVariable == null ? ReadRegistered : (Func<string, string?>?)null);
        }

        /// <param name="configuredPath">The explicit path from the options page (may be null/empty).</param>
        /// <param name="includeRegistryPath">Also search the registered user and machine PATH.</param>
        public OmpExecutableResolution Resolve(string? configuredPath, bool includeRegistryPath = false)
        {
            var searched = new List<string>();
            string? problem = null;

            var configured = Normalize(configuredPath);
            if (configured.Length > 0)
            {
                var found = ProbeConfigured(configured, searched);
                if (found != null)
                {
                    return new OmpExecutableResolution(found, "settings", searched, null);
                }

                problem = PompLanguage.Pick("지정한 실행 파일 경로가 없어요: {0}", "The configured executable path does not exist: {0}", configured);
            }

            var onPath = SearchPath(ExecutableNames, includeRegistryPath, searched);
            if (onPath != null)
            {
                return new OmpExecutableResolution(onPath, "PATH", searched, problem);
            }

            foreach (var candidate in WellKnownLocations())
            {
                searched.Add(candidate);
                if (_fileExists(candidate))
                {
                    return new OmpExecutableResolution(candidate, "well-known", searched, problem);
                }
            }

            return new OmpExecutableResolution(null, null, searched, problem);
        }

        /// <summary>
        /// The PATH an executable found here needs: <paramref name="processPath"/>, then the registered folders it lacks, then the
        /// executable's own. The npm <c>omp.cmd</c> looks for node and bun's <c>omp.exe</c> for bun on it, and both may have been
        /// installed after Visual Studio started.
        /// </summary>
        public string ChildPath(string? processPath, string executablePath)
        {
            var known = PathFolders(processPath);
            var result = new StringBuilder(processPath);
            // The executable's folder is a real one, not a PATH entry: a ';' or '%' in it is part of its name.
            var folders = (_getRegisteredVariable?.Invoke("PATH") ?? string.Empty).Split(';').Select(entry => Expand(Normalize(entry)))
                .Concat(new[] { Guarded(Path.GetDirectoryName, executablePath) ?? string.Empty });
            foreach (var directory in folders)
            {
                if (directory.Length == 0 || !known.Add(directory.TrimEnd('\\')))
                {
                    continue;
                }

                if (result.Length > 0 && result[result.Length - 1] != ';')
                {
                    result.Append(';');
                }

                result.Append(directory);
            }

            return result.ToString();
        }

        /// <summary>Full path of <c>bun.exe</c> (PATH, optionally the registered PATH, then bun's own install folder), or null.</summary>
        public string? ResolveBun(bool includeRegistryPath = false)
        {
            var onPath = SearchPath(BunNames, includeRegistryPath, new List<string>());
            if (onPath != null)
            {
                return onPath;
            }

            return BunFolderFiles("bun.exe").FirstOrDefault(_fileExists);
        }

        /// <summary>The message shown when nothing was found.</summary>
        public static string DescribeNotFound(OmpExecutableResolution resolution)
        {
            var message = PompLanguage.Pick("POMP 에이전트 실행 파일을 찾지 못했어요.", "The POMP agent executable was not found.");
            if (resolution.ConfiguredPathProblem != null)
            {
                message = resolution.ConfiguredPathProblem + " " + message;
            }

            return message;
        }

        private string? ProbeConfigured(string configured, List<string> searched)
        {
            var expanded = Expand(configured);

            // A file, a folder, or a name without extension. A file really named without one is not a Windows program: npm puts
            // its shell script "omp" next to "omp.cmd".
            var candidates = new List<string>();
            if (string.IsNullOrEmpty(Guarded(Path.GetExtension, expanded)))
            {
                foreach (var extension in new[] { ".exe", ".cmd", ".bat" })
                {
                    candidates.Add(expanded + extension);
                }
            }
            else
            {
                candidates.Add(expanded);
            }

            foreach (var name in ExecutableNames)
            {
                var inFolder = SafeCombine(expanded, name);
                if (inFolder != null)
                {
                    candidates.Add(inFolder);
                }
            }

            foreach (var candidate in candidates)
            {
                var full = Guarded(Path.GetFullPath, candidate);
                searched.Add(full ?? candidate);
                if (full != null && _fileExists(full))
                {
                    return full;
                }
            }

            return null;
        }

        /// <summary>The process PATH first; the registered PATH is read only when that has no match.</summary>
        private string? SearchPath(string[] names, bool includeRegistryPath, List<string> searched)
        {
            var processPath = _getEnvironmentVariable("PATH");
            var found = SearchDirectories(processPath, names, searched, null);
            if (found != null || !includeRegistryPath || _getRegisteredVariable == null)
            {
                return found;
            }

            return SearchDirectories(_getRegisteredVariable("PATH"), names, searched, PathFolders(processPath));
        }

        private HashSet<string> PathFolders(string? pathVariable) =>
            new HashSet<string>((pathVariable ?? string.Empty).Split(';').Select(entry => Expand(Normalize(entry)).TrimEnd('\\')), StringComparer.OrdinalIgnoreCase);

        private string? SearchDirectories(string? pathVariable, string[] names, List<string> searched, HashSet<string>? probed)
        {
            if (string.IsNullOrEmpty(pathVariable))
            {
                return null;
            }

            foreach (var rawDirectory in pathVariable!.Split(';'))
            {
                var directory = Expand(Normalize(rawDirectory));
                if (directory.Length == 0 || (probed != null && !probed.Add(directory.TrimEnd('\\'))))
                {
                    continue;
                }

                foreach (var name in names)
                {
                    var combined = SafeCombine(directory, name);
                    var candidate = combined == null ? null : Guarded(Path.GetFullPath, combined);
                    if (candidate == null)
                    {
                        continue;
                    }

                    searched.Add(candidate);
                    if (_fileExists(candidate))
                    {
                        return candidate;
                    }
                }
            }

            return null;
        }

        private IEnumerable<string> WellKnownLocations()
        {
            var localAppData = _getEnvironmentVariable("LOCALAPPDATA");
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                var path = SafeCombine(localAppData!, "omp", "omp.exe");
                if (path != null)
                {
                    yield return path;
                }
            }

            foreach (var path in BunFolderFiles("omp.exe"))
            {
                yield return path;
            }

            var appData = _getEnvironmentVariable("APPDATA");
            if (!string.IsNullOrWhiteSpace(appData))
            {
                var path = SafeCombine(appData!, "npm", "omp.cmd");
                if (path != null)
                {
                    yield return path;
                }
            }
        }

        /// <summary>Where bun keeps itself and its global programs: <c>%BUN_INSTALL%\bin</c>, then <c>%USERPROFILE%\.bun\bin</c>.</summary>
        private IEnumerable<string> BunFolderFiles(string name)
        {
            var install = Expand(Normalize(Variable("BUN_INSTALL")));
            // "C:\" or "\\server\share" at least: an empty, relative or drive-relative value would be looked up in the current folder.
            if (Guarded(Path.GetPathRoot, install)?.Length >= 3)
            {
                var path = SafeCombine(install, "bin", name);
                if (path != null)
                {
                    yield return path;
                }
            }

            var userProfile = _getEnvironmentVariable("USERPROFILE");
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                var path = SafeCombine(userProfile!, ".bun", "bin", name);
                if (path != null)
                {
                    yield return path;
                }
            }
        }

        /// <summary>The variable of this process, else the registered one (set after this process started).</summary>
        private string? Variable(string name)
        {
            var value = _getEnvironmentVariable(name);
            return string.IsNullOrEmpty(value) ? _getRegisteredVariable?.Invoke(name) : value;
        }

        /// <summary>Replaces <c>%NAME%</c> in a PATH entry; an unknown name stays as it is.</summary>
        private string Expand(string text) =>
            text.IndexOf('%') < 0 ? text : VariableReference.Replace(text, match => Variable(match.Groups[1].Value) ?? match.Value);

        /// <summary>PATH is the user's entries followed by the machine's; of any other variable the user's value wins.</summary>
        private static string? ReadRegistered(string name)
        {
            var user = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);
            if (name == "PATH")
            {
                return user + ";" + Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine);
            }

            return string.IsNullOrEmpty(user) ? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine) : user;
        }

        private static string Normalize(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            var trimmed = path!.Trim();
            if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[trimmed.Length - 1] == '"')
            {
                trimmed = trimmed.Substring(1, trimmed.Length - 2).Trim();
            }

            return trimmed;
        }

        /// <summary>A <see cref="Path"/> function, or null for a path .NET Framework refuses (invalid characters, too long).</summary>
        private static string? Guarded(Func<string, string?> function, string path)
        {
            try
            {
                return function(path);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                return null;
            }
        }

        private static string? SafeCombine(params string[] parts)
        {
            try
            {
                return Path.Combine(parts);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }
    }
}
