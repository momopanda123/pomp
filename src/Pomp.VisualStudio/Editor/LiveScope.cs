using System;
using System.Collections.Generic;
using System.IO;

namespace Pomp.VisualStudio.Editor
{
    /// <summary>
    /// Which edited files Live follows: the project's own files. Agent and tool folders (a folder whose name starts with a dot, such as
    /// .agents, .pomp, .claude, .git or .vs) and agent instruction files (AGENTS.md, CLAUDE.md, ...) are not part of what the project
    /// builds or runs. An edit there is still made; Live just neither opens, marks, follows nor bookmarks it, and Visual Studio treats
    /// the file's change like any change made outside it.
    /// </summary>
    internal static class LiveScope
    {
        private static readonly HashSet<string> AgentFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AGENTS.md", "AGENT.md", "CLAUDE.md", "CLAUDE.local.md", "GEMINI.md", ".cursorrules", ".windsurfrules", ".clinerules",
        };

        private static readonly char[] Separators = { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };

        /// <summary>Whether Live follows <paramref name="path"/> in the workspace at <paramref name="root"/>; false outside it.</summary>
        internal static bool Tracks(string? root, string? path)
        {
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(path)) return false;
            string top, file;
            try
            {
                top = Path.GetFullPath(root).TrimEnd(Separators);
                file = Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is System.Security.SecurityException)
            {
                return false;
            }

            if (file.Length <= top.Length + 1 || !file.StartsWith(top, StringComparison.OrdinalIgnoreCase)
                || Array.IndexOf(Separators, file[top.Length]) < 0) return false;
            var segments = file.Substring(top.Length + 1).Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) return false;
            for (var index = 0; index < segments.Length - 1; index++)
                if (segments[index].StartsWith(".", StringComparison.Ordinal)) return false;
            return !AgentFiles.Contains(segments[segments.Length - 1]);
        }
    }
}
