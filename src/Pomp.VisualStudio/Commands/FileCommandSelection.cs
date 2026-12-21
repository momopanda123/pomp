using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Pomp.Ui;

namespace Pomp.VisualStudio.Commands
{
    internal enum FileCommandOrigin { ActiveWindow, EditorMenu, SolutionExplorerMenu, None }

    /// <summary>File commands never fall back from an empty Explorer selection to an earlier editor.</summary>
    internal static class FileCommandSelection
    {
        internal static FileCommandOrigin ResolveOrigin(FileCommandOrigin origin, bool explorerActive, bool editorActive)
            => origin != FileCommandOrigin.ActiveWindow ? origin
                : explorerActive ? FileCommandOrigin.SolutionExplorerMenu
                : editorActive ? FileCommandOrigin.EditorMenu : FileCommandOrigin.None;

        internal static List<ComposerPrefillFile> Collect(IEnumerable items, Func<object, (string Path, string? Kind)?> readTarget,
            Action<Exception>? failed = null)
        {
            var targets = new List<ComposerPrefillFile>();
            // A descriptor selected as a file and its project node name different scopes.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                // A disconnected hierarchy item must not hide the remaining selected targets.
                try
                {
                    if (readTarget(item) is not { } target) continue;
                    var file = Create(target.Path, target.Kind);
                    if (file != null && seen.Add(file.Kind == null ? file.FullPath : file.Kind + "\n" + file.FullPath))
                        targets.Add(file);
                }
                catch (Exception ex) when (ex is COMException || ex is ArgumentException || ex is InvalidCastException
                    || ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException)
                {
                    failed?.Invoke(ex);
                }
            }
            return targets;
        }

        internal static ComposerPrefillFile? Create(string? path, string? kind, string? projectPath = null)
        {
            var full = Absolute(path, kind == "folder");
            if (full == null) return null;
            // Open Folder is a logical solution with a directory moniker, not a project
            // descriptor or a physical folder selection. Keep its trailing separator.
            var workspace = kind == "solution" && full[full.Length - 1] == Path.DirectorySeparatorChar;
            if (!(workspace || kind == "folder" ? Directory.Exists(full) : File.Exists(full))) return null;
            return new ComposerPrefillFile { FullPath = full, Path = full, Kind = kind, ProjectPath = workspace ? null : projectPath };
        }

        // Hierarchy monikers may also be virtual, drive-relative or rooted on the current drive.
        // Do not ask the process working directory to supply any missing identity.
        internal static string? Absolute(string? path, bool folder = false)
        {
            if (string.IsNullOrEmpty(path) || HasControl(path!) || !Path.IsPathRooted(path)) return null;
            path = path!.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            var root = Path.GetPathRoot(path);
            if (root == null || root.Length < 3) return null;
            var full = Path.GetFullPath(path);
            return folder && full.Length > root.Length ? full.TrimEnd(Path.DirectorySeparatorChar) : full;
        }

        private static bool HasControl(string path)
        {
            foreach (var c in path) if (char.IsControl(c)) return true;
            return false;
        }
    }
}
