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
            var prefix = string.IsNullOrEmpty(root) ? null : Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            void Add(string full)
            {
                files.Add(new ComposerPrefillFile
                {
                    Path = prefix != null && full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full.Substring(prefix.Length).Replace('\\', '/') : full,
                    FullPath = full,
                });
            }
            foreach (var path in paths)
            {
                try
                {
                    var full = Path.GetFullPath(path);
                    if (full.Length <= 1024 && File.Exists(full)) Add(full);
                }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is System.Security.SecurityException) { }
            }
            if (png != null && png.Length > 0)
            {
                var folder = ProjectData.Folder(string.IsNullOrEmpty(root) ? Path.Combine(environment.DataDirectory, "workspace") : root!, "clipboard");
                Directory.CreateDirectory(folder);
                var file = Path.Combine(folder, "clipboard-" + Guid.NewGuid().ToString("N") + ".png");
                using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None)) stream.Write(png, 0, png.Length);
                Add(file);
            }
            return files;
        }
    }
}
