using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Pomp.Hosting;
using Pomp.Ui;

namespace Pomp.Features
{
    /// <summary>Resolves native paste/drop data to files without changing any conversation's draft or basket.</summary>
    public static class ComposerFiles
    {
        public static async Task<List<ComposerPrefillFile>> ResolveAsync(IPompHostEnvironment environment, IReadOnlyList<string> paths, byte[]? png, CancellationToken token)
        {
            var hasImage = png != null && png.Length > 0;
            var files = new List<ComposerPrefillFile>(paths.Count + (hasImage ? 1 : 0));
            if (paths.Count == 0 && !hasImage) return files;

            var root = await environment.GetWorkspaceRootAsync(token).ConfigureAwait(false);
            AddExisting(files, root, paths);
            if (png != null && png.Length > 0)
            {
                var folder = ProjectData.Folder(string.IsNullOrEmpty(root) ? Path.Combine(environment.DataDirectory, "workspace") : root!, "clipboard");
                Directory.CreateDirectory(folder);
                var file = Path.Combine(folder, "clipboard-" + Guid.NewGuid().ToString("N") + ".png");
                using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None)) stream.Write(png, 0, png.Length);
                files.Add(Describe(file, Prefix(root)));
            }
            return files;
        }

        /// <summary>The existing files among <paramref name="paths"/>, shown relative to <paramref name="root"/>. Reads the disk: not for the UI thread.</summary>
        public static List<ComposerPrefillFile> Resolve(string? root, IReadOnlyList<string> paths)
        {
            var files = new List<ComposerPrefillFile>(paths.Count);
            AddExisting(files, root, paths);
            return files;
        }

        private static void AddExisting(List<ComposerPrefillFile> files, string? root, IReadOnlyList<string> paths)
        {
            var prefix = Prefix(root);
            foreach (var path in paths)
            {
                try
                {
                    var full = Path.GetFullPath(path);
                    if (full.Length <= 1024 && File.Exists(full)) files.Add(Describe(full, prefix));
                }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is System.Security.SecurityException) { }
            }
        }

        private static string? Prefix(string? root) =>
            string.IsNullOrEmpty(root) ? null : Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        private static ComposerPrefillFile Describe(string full, string? prefix) => new ComposerPrefillFile
        {
            Path = prefix != null && full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full.Substring(prefix.Length).Replace('\\', '/') : full,
            FullPath = full,
        };
    }
}
