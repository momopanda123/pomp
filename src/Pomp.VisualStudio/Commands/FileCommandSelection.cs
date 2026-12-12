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
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string>? scopes = null;
            foreach (var item in items)
            {
                // A disconnected hierarchy item must not hide the remaining selected targets.
                try
                {
                    if (readTarget(item) is not { } target) continue;
                    var path = target.Path;
                    if (string.IsNullOrEmpty(path) || HasControl(path) || !Path.IsPathRooted(path)) continue;
                    path = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
                    // Windows also considers "\file" and "C:file" rooted; neither identifies a unique target.
                    var root = Path.GetPathRoot(path);
                    if (root == null || root.Length < 3) continue;
                    var full = Path.GetFullPath(path);
                    if (target.Kind == "folder")
                    {
                        if (!Directory.Exists(full)) continue;
                        if (full.Length > root.Length) full = full.TrimEnd(Path.DirectorySeparatorChar);
                    }
                    else if (!File.Exists(full)) continue;
                    var seen = target.Kind == null ? files : (scopes ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    if (seen.Add(full)) targets.Add(new ComposerPrefillFile { FullPath = full, Kind = target.Kind });
                }
                catch (Exception ex) when (ex is COMException || ex is ArgumentException || ex is InvalidCastException
                    || ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException)
                {
                    failed?.Invoke(ex);
                }
            }
            return targets;
        }

        private static bool HasControl(string path)
        {
            foreach (var c in path) if (char.IsControl(c)) return true;
            return false;
        }
    }
}
