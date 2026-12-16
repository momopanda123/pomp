using System;
using System.IO;
using System.Security;
using Pomp.Tools;

namespace Pomp.AgentClients
{
    internal static class AcpExecutable
    {
        public static string? Find(PathGuard? workspace = null) => Find(workspace,
            Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetEnvironmentVariable("PATH"));

        // Prefer the official Windows installer location. Never let CreateProcess, PATHEXT, a shell,
        // the current directory or a project-supplied executable decide which program authenticates.
        internal static string? Find(PathGuard? workspace, string? localAppData, string? path)
        {
            var current = Directory.GetCurrentDirectory();
            if (!string.IsNullOrEmpty(localAppData))
            {
                var installed = Probe(localAppData!, installed: true);
                if (installed != null) return installed;
            }

            if (path != null)
            {
                foreach (var entry in path.Split(Path.PathSeparator))
                {
                    var executable = Probe(entry.Trim().Trim('"'), installed: false);
                    if (executable != null) return executable;
                }
            }
            return null;

            string? Probe(string directory, bool installed)
            {
                try
                {
                    var volume = Path.GetPathRoot(directory);
                    if (string.IsNullOrEmpty(volume)) return null;
                    // Path.IsPathRooted alone also admits drive-relative and current-drive paths.
                    if (Path.DirectorySeparatorChar == '\\' && (volume!.Length != 3 || volume[1] != ':')) return null;
                    var file = installed ? Path.Combine(directory, "agy", "bin", "agy.exe") : Path.Combine(directory, "agy.exe");
                    var candidate = Path.GetFullPath(file);
                    if (workspace?.IsInsideRoot(candidate) == true ||
                        string.Equals(Path.GetDirectoryName(candidate), current, StringComparison.OrdinalIgnoreCase) ||
                        !File.Exists(candidate)) return null;
                    // A junction in an otherwise trusted PATH entry must not redirect us into the project.
                    return new PathGuard(volume!).TryResolve(file, out var full, out _) ? full : null;
                }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is IOException || ex is SecurityException)
                {
                    return null; // Ignore a malformed PATH entry and keep searching.
                }
            }
        }
    }
}
