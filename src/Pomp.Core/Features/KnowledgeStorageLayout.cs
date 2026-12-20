using System;
using System.IO;
using Pomp.Hosting;

namespace Pomp.Features
{
    /// <summary>Canonical knowledge storage paths (<c>.pomp/knowledge/*.md</c> and <c>~/.pomp/knowledge/*.md</c>). Constructing the layout does not prepare, backup, or move files.</summary>
    internal static class KnowledgeStorageLayout
    {
        internal const string FolderName = "knowledge";
        internal const string FileName = "knowledge.json";
        internal const string BackupFileName = "knowledge.backup.json";
        internal const string LockFileName = "knowledge.lock";

        internal static Slot Project(string data, string root) => new Slot(
            data,
            root,
            "project",
            ProjectData.ProjectFolder(root),
            KnowledgeStore.Shape,
            backup: Path.Combine(ProjectData.LocalFolder(root), BackupFileName));

        internal static Slot User(string? home)
        {
            var directory = ProjectData.ProjectFolder(ToolResourceFiles.Home(home));
            return new Slot(
                null,
                null,
                "user",
                directory,
                KnowledgeStore.UserShape,
                backup: Path.Combine(directory, BackupFileName));
        }

        internal static Slot Sessions(string data, string root) => Local(data, root, KnowledgeSelection.Shape);
        internal static Slot Order(string data, string root) => Local(data, root, KnowledgeDisplayOrder.Shape);

        private static Slot Local(string data, string root, WorkspaceJsonFile.Shape shape)
        {
            var local = ProjectData.LocalFolder(root);
            return new Slot(
                data,
                root,
                shape.Folder,
                local,
                shape.Folder + ".json",
                shape,
                backup: null);
        }

        internal sealed class Slot
        {
            internal readonly string? DataDirectory;
            internal readonly string? Root;
            internal readonly string Kind;
            internal readonly string? Backup;
            internal readonly WorkspaceJsonFile.Shape Shape;
            internal readonly WorkspaceJsonFile? CurrentFile;
            internal readonly KnowledgeDirectory? Directory;
            internal readonly string? LegacyJsonPath;
            internal bool Body => Kind is "project" or "user";
            internal string Target => Body ? Directory!.DirectoryPath : CurrentFile!.FilePath;
            internal WorkspaceJsonFile Current => CurrentFile ?? throw new InvalidOperationException("Body knowledge slots are Markdown directories.");

            /// <summary>Directory-backed body slot (<c>.pomp/knowledge/</c> or <c>~/.pomp/knowledge/</c>).</summary>
            internal Slot(
                string? dataDirectory,
                string? root,
                string kind,
                string pompFolder,
                WorkspaceJsonFile.Shape shape,
                string? backup)
            {
                DataDirectory = dataDirectory;
                Root = root;
                Kind = kind;
                Backup = backup;
                Shape = shape;
                LegacyJsonPath = Path.Combine(pompFolder, FileName);
                var local = root == null ? pompFolder : ProjectData.LocalFolder(root);
                Directory = new KnowledgeDirectory(
                    kind,
                    Path.Combine(pompFolder, FolderName),
                    Path.Combine(local, LockFileName),
                    CheckWrite,
                    shape.Busy,
                    shape.Full,
                    shape.Unreadable);
            }

            /// <summary>JSON-file-backed local workspace slot (<c>knowledge-sessions.json</c>, <c>knowledge-order.json</c>).</summary>
            internal Slot(
                string? dataDirectory,
                string? root,
                string kind,
                string folder,
                string name,
                WorkspaceJsonFile.Shape shape,
                string? backup)
            {
                DataDirectory = dataDirectory;
                Root = root;
                Kind = kind;
                Backup = backup;
                Shape = shape;
                var local = root == null ? folder : ProjectData.LocalFolder(root);
                CurrentFile = WorkspaceJsonFile.At(Path.Combine(folder, name), shape, Path.Combine(local, name + ".lock"), CheckWrite);
            }

            internal static bool Exists(string path)
            {
                ProjectData.CheckDirectPath(path);
                if (System.IO.Directory.Exists(path)) throw new IOException("Expected a knowledge file, not a directory.");
                return File.Exists(path);
            }

            internal bool TargetExists() => Body ? Directory!.Exists() : Exists(Target);

            internal void RequireReady()
            {
                if (KnowledgeMigrationService.HasPendingSource(this))
                    throw new InvalidOperationException(PompLanguage.Pick("이 범위의 지식을 먼저 업데이트해 주세요.", "Update knowledge in this scope first."));
                if (Body)
                {
                    if (Directory!.Exists()) Directory.ReadLocked();
                }
                else if (Exists(Target))
                {
                    CurrentFile!.ReadLocked();
                }
            }

            private void CheckWrite()
            {
                RequireReady();
                if (Root != null) ProjectData.Prepare(Root);
            }
        }
    }
}
