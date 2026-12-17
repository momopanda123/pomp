using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Pomp.Hosting;
using Pomp.Internal;

namespace Pomp.Features
{
    /// <summary>Knowledge generations never share a writer. Constructing the layout does not prepare or move files.</summary>
    internal static class KnowledgeStorageLayout
    {
        internal const int Generation = 3;
        private const string Suffix = ".v3.json";
        internal const string FileName = "knowledge" + Suffix;
        internal const string LegacyName = "knowledge.json";

        internal static Slot Project(string data, string root) => new Slot(root, "project", ProjectData.ProjectFolder(root),
            FileName, KnowledgeStore.Shape, () => new[]
            {
                Path.Combine(ProjectData.ProjectFolder(root), LegacyName),
                Path.Combine(ProjectData.LocalFolder(root), LegacyName),
                WorkspaceJsonFile.OldPath(data, "knowledge-v2", root),
                WorkspaceJsonFile.OldPath(data, KnowledgeStore.V1Shape.Folder, root),
            });

        internal static Slot User(string? home)
        {
            var directory = ProjectData.ProjectFolder(ToolResourceFiles.Home(home));
            return new Slot(null, "user", directory, FileName, KnowledgeStore.UserShape, () => new[] { Path.Combine(directory, LegacyName) });
        }

        internal static Slot Sessions(string data, string root) => Local(data, root, KnowledgeSelection.Shape);
        internal static Slot Order(string data, string root) => Local(data, root, KnowledgeDisplayOrder.Shape);

        private static Slot Local(string data, string root, WorkspaceJsonFile.Shape shape) => new Slot(root, shape.Folder,
            ProjectData.LocalFolder(root), shape.Folder + Suffix, shape, () => new[]
            {
                Path.Combine(ProjectData.LocalFolder(root), shape.Folder + ".json"),
                WorkspaceJsonFile.OldPath(data, shape.Folder, root),
            });

        internal sealed class Slot
        {
            private readonly string? root;
            private readonly Func<string[]> sources;
            internal readonly string Kind, Marker;
            internal readonly WorkspaceJsonFile.Shape Shape;
            internal readonly WorkspaceJsonFile Current;
            internal bool Body => Kind is "project" or "user";
            internal string Target => Current.FilePath;

            internal Slot(string? root, string kind, string folder, string name, WorkspaceJsonFile.Shape shape, Func<string[]> sources)
            {
                this.root = root;
                this.sources = sources;
                Kind = kind;
                Shape = shape;
                var local = root == null ? folder : ProjectData.LocalFolder(root);
                Marker = Path.Combine(local, Path.ChangeExtension(name, ".complete"));
                Current = WorkspaceJsonFile.At(Path.Combine(folder, name), shape, Path.Combine(local, name + ".lock"), CheckWrite);
            }

            internal static bool Exists(string path)
            {
                ProjectData.CheckDirectPath(path);
                if (Directory.Exists(path)) throw new IOException("Expected a knowledge file, not a directory.");
                return File.Exists(path);
            }

            // Only consulted for a missing target. A completed generation must never fall back, even to a newer legacy edit.
            internal (string Path, WorkspaceJsonFile.Shape Shape, bool Share)? Source()
            {
                var started = Exists(Marker);
                if (started && !Encoding.UTF8.GetString(ToolResourceFiles.Read(Marker, 256)).StartsWith("creating:", StringComparison.Ordinal))
                    throw new InvalidDataException(PompLanguage.Pick("완료된 지식 파일이 없어요. 복구해 주세요.", "A completed knowledge file is missing. Restore it first."));
                var folder = Path.GetDirectoryName(Target)!;
                var stem = Body ? "knowledge" : Kind;
                if (Directory.Exists(folder))
                    foreach (var path in Directory.EnumerateFiles(folder, stem + ".v*.json"))
                    {
                        var version = Regex.Match(Path.GetFileName(path), @"\.v(\d+)\.json\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                        if (version.Success && (!int.TryParse(version.Groups[1].Value, out var number) || number > Generation))
                            throw new NotSupportedException(PompLanguage.Pick("더 새로운 지식 규격이에요. POMP를 업데이트해 주세요.", "Newer knowledge format. Update POMP first."));
                    }
                var files = sources();
                for (var index = 0; index < files.Length; index++)
                {
                    if (!Exists(files[index])) continue;
                    var shape = !Body ? Shape : Kind == "project" && index == files.Length - 1 ? KnowledgeStore.V1Shape : KnowledgeStore.LegacyShape;
                    return (files[index], shape, Kind == "project" && index != 0);
                }
                if (started) throw new InvalidDataException("Missing source of an interrupted knowledge update.");
                return null;
            }

            internal void RequireReady()
            {
                if (!Exists(Target) && Source() is { } old && (!Body || !KnowledgeMigrationService.IsEmpty(old.Path, old.Shape)))
                    throw new InvalidOperationException(PompLanguage.Pick("이 범위의 지식을 먼저 업데이트해 주세요.", "Update knowledge in this scope first."));
            }

            private void CheckWrite()
            {
                RequireReady();
                if (root != null) ProjectData.Prepare(root);
            }

            internal void Record(string state)
            {
                ProjectData.CheckDirectPath(Marker);
                AtomicFile.WriteAllText(Marker, state);
            }
        }
    }
}
