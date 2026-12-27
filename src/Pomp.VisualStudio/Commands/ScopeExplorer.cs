using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using EnvDTE;
using Constants = EnvDTE.Constants;
using DTE2 = EnvDTE80.DTE2;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Pomp.Hosting;
using Pomp.Ui;
using Pomp.VisualStudio.Adapters;
using Pomp.VisualStudio.Editor;
using Pomp.VisualStudio.Interop;

namespace Pomp.VisualStudio.Commands
{
    internal static partial class ScopeExplorer
    {
        // QueryStatus may run many times per popup. Inspect the selected node types only, not
        // their children, the file system, package manager or project dependency graph.
        internal static bool HasSelection(DTE2 dte, bool filesOnly)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return HasSelection(dte, filesOnly, projectsOnly: false);
        }

        internal static bool HasProjectSelection(DTE2 dte)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return HasSelection(dte, filesOnly: false, projectsOnly: true);
        }

        private static bool HasSelection(DTE2 dte, bool filesOnly, bool projectsOnly)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                if (dte.ToolWindows.SolutionExplorer.SelectedItems is not Array items || items.Length == 0) return false;
                var workspace = projectsOnly ? WorkspaceRoot() : null;
                foreach (var entry in items)
                {
                    if (entry is not UIHierarchyItem item) return false;
                    var value = item.Object;
                    if (projectsOnly)
                    {
                        var project = value is ProjectItem child && Is(child.Kind, Constants.vsProjectItemKindSubProject)
                            ? child.SubProject : value as Project;
                        if (ProjectPath(project, workspace) == null) return false;
                        continue;
                    }
                    if (value is ProjectItem node)
                    {
                        var kind = node.Kind;
                        if (SolutionAdapter.IsFileItem(kind)) continue;
                        if (filesOnly) return false;
                        if (IsReference(node)) continue;
                        if (SolutionAdapter.IsReferenceItem(node)) return false;
                        if (Is(kind, Constants.vsProjectItemKindPhysicalFolder) || Is(kind, Constants.vsProjectItemKindVirtualFolder)
                            || Is(kind, Constants.vsProjectItemKindSubProject)) continue;
                    }
                    else if (!filesOnly && (value is Solution || value is Project || value is VSLangProj.Reference { SourceProject: not null })) continue;
                    return false;
                }
                return true;
            }
            catch (Exception ex) when (Unavailable(ex)) { return false; }
        }

        /// <summary>
        /// The paths of Solution Explorer's selection when every selected item is a plain file of a project; null for anything else (folders,
        /// filters, projects, references), which <see cref="Selected"/> resolves. Reads the hierarchy directly, without the automation model.
        /// </summary>
        internal static List<string>? SelectedFiles(IServiceProvider services)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var window = VsShellUtilities.GetUIHierarchyWindow(services, VSConstants.StandardToolWindows.SolutionExplorer);
            if (window == null || ErrorHandler.Failed(window.GetCurrentSelection(out var pointer, out var id, out var several))) return null;
            IVsHierarchy? single = null;
            if (pointer != IntPtr.Zero)
            {
                try { single = Marshal.GetObjectForIUnknown(pointer) as IVsHierarchy; }
                finally { Marshal.Release(pointer); }
            }
            VSITEMSELECTION[] items;
            if (id == VSConstants.VSITEMID_SELECTION)
            {
                if (several == null || ErrorHandler.Failed(several.GetSelectionInfo(out var count, out _)) || count == 0) return null;
                items = new VSITEMSELECTION[count];
                if (ErrorHandler.Failed(several.GetSelectedItems(0, count, items))) return null;
            }
            else items = new[] { new VSITEMSELECTION { pHier = single, itemid = id } };
            var paths = new List<string>(items.Length);
            foreach (var item in items)
            {
                if (item.pHier == null || item.itemid == VSConstants.VSITEMID_ROOT || item.itemid == VSConstants.VSITEMID_NIL
                    || HierarchyHelper.GetGuid(item.pHier, item.itemid, __VSHPROPID.VSHPROPID_TypeGuid) != VSConstants.GUID_ItemType_PhysicalFile
                    || FileCommandSelection.Absolute(HierarchyHelper.GetMkDocument(item.pHier, item.itemid)) is not { } path) return null;
                if (!paths.Exists(other => Is(other, path))) paths.Add(path); // One file can belong to several projects.
            }
            return paths;
        }

        internal static List<ComposerPrefillFile> Selected(DTE2 dte, Action<Exception> failed)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var result = new List<ComposerPrefillFile>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var resolved = 0;
            string? workspace = null;
            try
            {
                if (dte.ToolWindows.SolutionExplorer.SelectedItems is not Array items) return result;
                workspace = WorkspaceRoot();
                foreach (var entry in items)
                {
                    // An unresolvable explicit target must not turn a mixed request into a
                    // request against a different subset without the user's knowledge.
                    if (entry is not UIHierarchyItem item || !Add(item.Object, 0))
                        throw new InvalidOperationException(PompLanguage.Pick("선택한 항목을 확인할 수 없어요.", "Cannot resolve the selected item."));
                }
            }
            catch (Exception ex) when (Unavailable(ex))
            {
                result.Clear();
                failed(ex);
            }
            return result;

            bool Include(ComposerPrefillFile? file)
            {
                if (file == null) return false;
                resolved++;
                if (seen.Add(ScopeItem.Identity(file))) result.Add(file);
                return true;
            }

            bool IncludeWorkspace()
            {
                return workspace != null && Include(FileCommandSelection.Create(SolutionAdapter.WorkspaceMoniker(workspace), "solution"));
            }

            bool Members(ProjectItems? members, int depth)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (members == null || depth >= 64) return false;
                var before = resolved;
                foreach (ProjectItem child in members)
                    if (!Add(child, depth + 1)) return false;
                // An empty nested filter does not invalidate its siblings. A directly
                // selected group must resolve to at least one member, even if duplicated.
                return depth > 0 || resolved > before;
            }

            bool Add(object value, int depth)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                switch (value)
                {
                    case Solution solution:
                        if (workspace != null) return IncludeWorkspace();
                        return Include(FileCommandSelection.Create(solution.FullName, "solution"));
                    case Project project:
                        if (workspace != null && Is(FileCommandSelection.Absolute(project.FullName, folder: true), workspace))
                            return IncludeWorkspace();
                        if (IsSolutionFolder(project)) return Members(project.ProjectItems, depth);
                        return Include(FileCommandSelection.Create(project.FullName, "project"));
                    case ProjectItem node:
                        var kind = node.Kind;
                        if (Is(kind, Constants.vsProjectItemKindSubProject))
                            return node.SubProject is Project subproject && Add(subproject, depth);
                        var folder = Is(kind, Constants.vsProjectItemKindPhysicalFolder);
                        var group = Is(kind, Constants.vsProjectItemKindVirtualFolder);
                        if (!SolutionAdapter.IsFileItem(kind) && ((!folder && !group) || SolutionAdapter.IsReferenceItem(node)))
                            return Include(ReferenceTarget(node));
                        if (group) return Members(node.ProjectItems, depth);
                        // FileNames is the source moniker for a link, not its virtual Link path.
                        var path = FileCommandSelection.Absolute(SolutionAdapter.ItemPath(node), folder);
                        if (path == null) return false;
                        if (depth == 0 && folder && Is(workspace, path)) return IncludeWorkspace();
                        var owner = ProjectPath(node.ContainingProject, workspace);
                        if (owner != null && !File.Exists(owner))
                        {
                            // A directory-backed workspace has no descriptor; a missing descriptor
                            // must not silently turn an explicitly linked file into an unowned file.
                            if (!Directory.Exists(owner)) return false;
                            owner = null;
                        }
                        if (owner != null && SolutionAdapter.IsExcluded(node, path))
                        {
                            // Directly selected excluded items are physical targets only. A group
                            // expansion, in contrast, must contain actual members exclusively.
                            if (depth != 0) return true;
                            owner = null;
                        }
                        // A group contains the project's actual members, including dependent
                        // files under a file. A direct file selection still means that file alone.
                        if (depth > 0 && folder) return Members(node.ProjectItems, depth);
                        if (!Include(FileCommandSelection.Create(path, folder ? "folder" : null, owner))) return false;
                        return depth == 0 || node.ProjectItems is not { } children || Members(children, depth);
                    case VSLangProj.Reference reference:
                        return Include(ProjectReference(reference));
                    default:
                        return false;
                }
            }
        }

        private static bool Is(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static bool IsSolutionFolder(Project project)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return Guid.TryParse(project.Kind, out var kind) && SolutionAdapter.IsSolutionFolderType(kind);
        }

        private static string? ProjectPath(Project? project, string? workspace = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (project == null || IsSolutionFolder(project)) return null;
            var path = FileCommandSelection.Absolute(project.FullName, folder: workspace != null);
            return Is(path, workspace) ? null : path;
        }

        private static string? WorkspaceRoot()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return Location() is { IsFolderWorkspace: true } location
                ? FileCommandSelection.Absolute(location.RootDirectory, folder: true) : null;
        }

        internal static SolutionLocation? Location()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return Package.GetGlobalService(typeof(SVsSolution)) is IVsSolution solution ? SolutionLocation.Resolve(solution) : null;
        }

        private static string? Property(ProjectItem item, string name)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try { return item.Properties?.Item(name)?.Value as string; }
            catch (Exception ex) when (Unavailable(ex)) { return null; }
        }

        private static bool Unavailable(Exception ex) => ex is COMException || ex is InvalidComObjectException
            || ex is ArgumentException || ex is InvalidCastException || ex is IOException || ex is UnauthorizedAccessException
            || ex is InvalidOperationException || ex is NotImplementedException || ex is NotSupportedException;
    }
}
