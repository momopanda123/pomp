using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Shell.Interop;
using Pomp.Diagnostics;
using Pomp.Adapters;
using Pomp.Tools;
using Pomp.VisualStudio.Interop;
using Task = System.Threading.Tasks.Task;

namespace Pomp.VisualStudio.Adapters
{
    /// <summary>
    /// Solution/project graph (design: SolutionAdapter). Reads go through <see cref="IVsHierarchy"/> (fast, works for legacy
    /// and SDK-style projects alike). New files are created without overwrite and registered through the project system.
    /// </summary>
    internal sealed partial class SolutionAdapter : ISolutionAdapter, IProjectFilePreparationAdapter, IDisposable
    {
        private static readonly Guid SolutionFolderTypeGuid = new Guid("66A26720-8FB5-11D2-AA7E-00C04F688DDE");
        private static readonly Guid SolutionFolderProjectGuid = new Guid("2150E333-8FDC-42A3-9474-1A3956D46DE8");

        // Automation kind, solution project type and the type its own hierarchy reports (a virtual folder) identify the same logical container.
        internal static bool IsSolutionFolderType(Guid? type) =>
            type == SolutionFolderTypeGuid || type == SolutionFolderProjectGuid || type == VSConstants.GUID_ItemType_VirtualFolder;

        private const int MaxVisitedNodes = 50000;

        private readonly VsAdapterContext context;
        private SolutionEventSink? sink;
        private uint eventsCookie;
        private long solutionGeneration;
        private volatile bool disposed;

        public SolutionAdapter(VsAdapterContext context)
        {
            this.context = context;
        }

        /// <inheritdoc />
        public event EventHandler? SolutionChanged;

        /// <summary>Starts listening for solution/folder open and close (keeps the sink referenced for the COM connection).</summary>
        public async Task InitializeAsync(CancellationToken cancellationToken)
        {
            await context.Jtf.SwitchToMainThreadAsync(cancellationToken);

            sink = new SolutionEventSink(this);
            ErrorHandler.ThrowOnFailure(context.Solution.AdviseSolutionEvents(sink, out eventsCookie));
        }

        public void Dispose()
        {
            disposed = true;
            Interlocked.Increment(ref solutionGeneration);
            var cookie = eventsCookie;
            eventsCookie = 0;
            sink = null;
            if (cookie == 0)
            {
                return;
            }

            _ = context.Jtf.RunAsync(() => UnadviseAsync(cookie));
        }

        private async Task UnadviseAsync(uint cookie)
        {
            try
            {
                await context.Jtf.SwitchToMainThreadAsync();
                context.Solution.UnadviseSolutionEvents(cookie);
            }
            catch (Exception)
            {
                // Shutting down.
            }
        }

        /// <summary>
        /// Name, solution file and root only: one <c>IVsSolution.GetSolutionInfo</c> call on the UI thread and string handling,
        /// no project enumeration, no property reads and no file-system access. Cheap enough for the 2-second state poll.
        /// </summary>
        public async Task<SolutionInfo?> GetSolutionLocationAsync(CancellationToken cancellationToken)
        {
            await context.Jtf.SwitchToMainThreadAsync(cancellationToken);

            var location = SolutionLocation.Resolve(context.Solution);
            return location == null ? null : CreateInfo(location);
        }

        public async Task<SolutionInfo?> GetSolutionInfoAsync(CancellationToken cancellationToken)
        {
            await context.Jtf.SwitchToMainThreadAsync(cancellationToken);

            var location = SolutionLocation.Resolve(context.Solution);
            if (location == null)
            {
                return null;
            }

            var info = CreateInfo(location);

            foreach (var entry in EnumerateProjects(cancellationToken))
            {
                info.Projects.Add(new ProjectInfo
                {
                    Name = entry.Name,
                    Path = entry.Path,
                    Kind = entry.Kind,
                    TargetFrameworks = entry.IsSolutionFolder ? null : ReadTargetFrameworks(entry.Hierarchy),
                });
            }

            return info;
        }

        private static SolutionInfo CreateInfo(SolutionLocation location)
        {
            return new SolutionInfo
            {
                Name = location.Name,
                SolutionPath = location.SolutionFile,
                RootDirectory = location.RootDirectory,
            };
        }

        public async Task<IReadOnlyList<SolutionNode>> QueryAsync(SolutionQuery query, CancellationToken cancellationToken)
        {
            query ??= new SolutionQuery();
            await context.Jtf.SwitchToMainThreadAsync(cancellationToken);

            var location = SolutionLocation.Resolve(context.Solution);
            if (location == null)
            {
                return Array.Empty<SolutionNode>();
            }

            var depth = Math.Max(1, query.Depth);
            var matcher = NameMatcher.Create(query.Pattern);

            var root = new SolutionNode
            {
                Name = location.Name,
                Kind = "solution",
                Path = location.SolutionFile ?? WorkspaceMoniker(location.RootDirectory),
                Children = new List<SolutionNode>(),
            };

            var walk = new TreeWalk(root);
            if (location.IsFolderWorkspace)
            {
                // The root identifies the workspace, not a physical folder selection.
                await TaskScheduler.Default;
                AddDirectoryChildren(location.RootDirectory, root, depth, walk, cancellationToken);
            }
            else
            {
                await BuildSolutionTreeAsync(walk, depth, query.ProjectPaths, cancellationToken);
                await TaskScheduler.Default;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (matcher != null)
            {
                Prune(root, matcher);
            }

            var remaining = Math.Max(1, query.MaxResults);
            if (Limit(root, ref remaining)) root.IsPartial = true;
            return new[] { root };
        }

        public async Task<ProjectItemResult> AddFileAsync(string projectName, string relativePath, string? initialContent, CancellationToken cancellationToken)
        {
            using var prepared = await PrepareAddFileAsync(projectName, relativePath, initialContent, cancellationToken).ConfigureAwait(false);
            return await prepared.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<IPreparedProjectFile> PrepareAddFileAsync(string projectName, string relativePath, string? initialContent, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(projectName))
            {
                throw new ArgumentException("A target project name or full project path is required.");
            }

            await context.Jtf.SwitchToMainThreadAsync(cancellationToken);
            if (disposed || eventsCookie == 0)
            {
                throw new InvalidOperationException("Solution change tracking is not available; project additions are disabled.");
            }

            var location = SolutionLocation.Resolve(context.Solution);
            if (location == null || location.IsFolderWorkspace)
            {
                throw new ArgumentException("Open a solution with a loaded C# or VB project; folder workspaces are not supported for project additions.");
            }

            var entry = FindAddProject(projectName, cancellationToken);
            RequireAddProject(entry);
            ErrorHandler.ThrowOnFailure(context.Solution.GetGuidOfProject(entry.Hierarchy, out var projectGuid));
            if (projectGuid == Guid.Empty)
            {
                throw new ArgumentException("The project system did not provide a stable project identity.");
            }

            var projectPath = VsAdapterContext.NormalizePath(entry.Path)!;
            var root = VsAdapterContext.NormalizePath(location.RootDirectory)!;
            var generation = Interlocked.Read(ref solutionGeneration);
            var hierarchyIdentity = GetHierarchyIdentity(entry.Hierarchy);
            var content = initialContent ?? string.Empty;

            await TaskScheduler.Default;
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = ProjectFileCreation.Encode(content);
            var target = ProjectFileCreation.Validate(root, projectPath, relativePath, requireMissing: true);
            var plan = new PreparedProjectFile(this, entry.Name, projectPath, relativePath, target, content, bytes,
                root, location.SolutionFile!, generation, projectGuid, hierarchyIdentity, entry.Hierarchy);
            try
            {
                await context.Jtf.SwitchToMainThreadAsync(cancellationToken);
                var project = ValidateAddProject(plan, entry.Hierarchy, cancellationToken);
                if (IsProjectMember(entry.Hierarchy, project, target))
                {
                    throw new ArgumentException("The target is already included in the project, even though its disk file is missing: '" + target + "'.");
                }

                return plan;
            }
            catch
            {
                plan.Dispose();
                throw;
            }
        }

        private ProjectEntry FindAddProject(string selector, CancellationToken cancellationToken)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var projects = EnumerateProjects(cancellationToken);
            var matches = projects.Where(p => !p.IsSolutionFolder
                && (string.Equals(p.Name, selector, StringComparison.OrdinalIgnoreCase)
                    || (p.Path != null && (VsAdapterContext.SamePath(p.Path, selector)
                        || string.Equals(Path.GetFileNameWithoutExtension(p.Path), selector, StringComparison.OrdinalIgnoreCase)))))
                .ToList();
            if (matches.Count == 0)
            {
                throw new ArgumentException("No loaded project matches '" + selector + "'.");
            }

            if (matches.Count > 1)
            {
                throw new ArgumentException("The project name '" + selector + "' is ambiguous; use the full project file path from query_solution.");
            }

            return matches[0];
        }

        private static void RequireAddProject(ProjectEntry entry)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var extension = Path.GetExtension(entry.Path ?? string.Empty);
            if (entry.IsSolutionFolder
                || !VsAdapterContext.IsFilePath(entry.Path)
                || (!string.Equals(extension, ".csproj", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(extension, ".vbproj", StringComparison.OrdinalIgnoreCase))
                || !(entry.Hierarchy is IVsProject)
                || !(entry.Hierarchy is IVsBuildPropertyStorage))
            {
                throw new ArgumentException("This project type does not support safe file additions in this build; only loaded C# and VB MSBuild projects are supported.");
            }
        }

        private IVsProject ValidateAddProject(PreparedProjectFile plan, IVsHierarchy hierarchy, CancellationToken cancellationToken)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            cancellationToken.ThrowIfCancellationRequested();

            var location = SolutionLocation.Resolve(context.Solution);
            if (disposed || eventsCookie == 0 || Interlocked.Read(ref solutionGeneration) != plan.Generation
                || location == null || location.IsFolderWorkspace
                || !VsAdapterContext.SamePath(location.RootDirectory, plan.WorkspaceRoot)
                || !VsAdapterContext.SamePath(location.SolutionFile, plan.SolutionPath))
            {
                throw new ArgumentException("The solution changed after preparation; request approval again. Nothing further was changed.");
            }

            var entry = FindAddProject(plan.ProjectPath, cancellationToken);
            RequireAddProject(entry);
            ErrorHandler.ThrowOnFailure(context.Solution.GetGuidOfProject(entry.Hierarchy, out var projectGuid));
            if (projectGuid != plan.ProjectGuid || GetHierarchyIdentity(entry.Hierarchy) != plan.HierarchyIdentity
                || GetHierarchyIdentity(hierarchy) != plan.HierarchyIdentity
                || !VsAdapterContext.SamePath(entry.Path, plan.ProjectPath)
                || !string.Equals(entry.Name, plan.ProjectName, StringComparison.Ordinal))
            {
                throw new ArgumentException("The approved project was unloaded, replaced, renamed or moved; request approval again. Nothing further was changed.");
            }

            return (IVsProject)entry.Hierarchy;
        }

        private void ValidateAddGeneration(PreparedProjectFile plan)
        {
            if (disposed || Interlocked.Read(ref solutionGeneration) != plan.Generation)
            {
                throw new ArgumentException("The solution or project changed after approval; no further disk mutations were made. Request approval again.");
            }
        }

        private static IntPtr GetHierarchyIdentity(IVsHierarchy hierarchy)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var identity = Marshal.GetIUnknownForObject(hierarchy);
            try
            {
                return identity;
            }
            finally
            {
                // The plan retains the RCW, not this temporary unmanaged reference.
                Marshal.Release(identity);
            }
        }

        private static bool IsProjectMember(IVsHierarchy hierarchy, IVsProject project, string target)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var priority = new VSDOCUMENTPRIORITY[1];
            ErrorHandler.ThrowOnFailure(project.IsDocumentInProject(target, out var found, priority, out var item));
            return found != 0 && item != VSConstants.VSITEMID_NIL && item != VSConstants.VSITEMID_ROOT
                && VsAdapterContext.SamePath(HierarchyHelper.GetMkDocument(hierarchy, item), target)
                && priority[0] != VSDOCUMENTPRIORITY.DP_NonMember
                && !(HierarchyHelper.GetProperty(hierarchy, item, __VSHPROPID.VSHPROPID_IsNonMemberItem) is bool nonMember && nonMember);
        }

        private async Task<ProjectItemResult> CommitAddFileAsync(PreparedProjectFile plan, IVsHierarchy hierarchy, CancellationToken cancellationToken)
        {
            var state = new ProjectFileCreation.CreationState();
            try
            {
                await context.Jtf.SwitchToMainThreadAsync(cancellationToken);
                var project = ValidateAddProject(plan, hierarchy, cancellationToken);
                if (IsProjectMember(hierarchy, project, plan.Path))
                {
                    throw new ArgumentException("The target is already included in the project; nothing was created.");
                }

                await TaskScheduler.Default;
                ProjectFileCreation.Validate(plan.WorkspaceRoot, plan.ProjectPath, plan.RelativePath, requireMissing: true);
                await context.Jtf.SwitchToMainThreadAsync(cancellationToken);
                ValidateAddProject(plan, hierarchy, cancellationToken);
                await TaskScheduler.Default;
                await ProjectFileCreation.CreateAsync(plan.WorkspaceRoot, plan.ProjectPath, plan.RelativePath,
                    plan.Path, plan.Bytes, state, () => ValidateAddGeneration(plan), cancellationToken).ConfigureAwait(false);

                await context.Jtf.SwitchToMainThreadAsync(cancellationToken);
                project = ValidateAddProject(plan, hierarchy, cancellationToken);
                // CPS may have already included the file via its globs; AddItem otherwise handles explicit includes.
                if (!IsProjectMember(hierarchy, project, plan.Path))
                {
                    var added = new[] { VSADDRESULT.ADDRESULT_Failure };
                    // Link the already-created path: OPENFILE may copy a subfolder file into the project root.
                    var hr = project.AddItem(VSConstants.VSITEMID_ROOT, VSADDITEMOPERATION.VSADDITEMOP_LINKTOFILE,
                        plan.RelativePath, 1, new[] { plan.Path }, IntPtr.Zero, added);
                    ErrorHandler.ThrowOnFailure(hr);
                    if (added[0] != VSADDRESULT.ADDRESULT_Success)
                    {
                        throw new InvalidOperationException(added[0] == VSADDRESULT.ADDRESULT_Cancel
                            ? "The project system cancelled file registration."
                            : "The project system rejected file registration.");
                    }
                }

                ValidateAddProject(plan, hierarchy, cancellationToken);
                if (!IsProjectMember(hierarchy, project, plan.Path))
                {
                    throw new InvalidOperationException("The project system did not confirm the new file at its approved path.");
                }

                await TaskScheduler.Default;
                ProjectFileCreation.Validate(plan.WorkspaceRoot, plan.ProjectPath, plan.RelativePath, requireMissing: false);
                await context.Jtf.SwitchToMainThreadAsync(cancellationToken);
                project = ValidateAddProject(plan, hierarchy, cancellationToken);

                // Checked again after the last await: the success reported must still be true when it is reported.
                if (!IsProjectMember(hierarchy, project, plan.Path))
                {
                    throw new InvalidOperationException("The new file left the project while its registration was being confirmed.");
                }

                // A VS tool creates this file directly, not via an engine disk tool or a buffer edit.
                // Record only the confirmed project member, and never make Live part of tool success.
                if (plan.Content.Length != 0 && Pomp.Hosting.EditorSessionScope.Current.HasValue &&
                    Composition.PompServices.Current?.Adapters.TextBuffers is { TracksDiskEdits: true } buffers)
                    buffers.ShowTextDiskEditAsync(Guid.NewGuid(), plan.Path, null, plan.Content, cancellationToken)
                        .Forget(context.Log, "Showing a new project file in Live");
                return new ProjectItemResult { Succeeded = true, Path = plan.Path };
            }
            catch (Exception ex)
            {
                if (!(ex is ArgumentException) && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
                {
                    context.LogUnexpected("SolutionAdapter.AddFileAsync", ex);
                }

                var reason = ex is OperationCanceledException ? "File addition was cancelled."
                    : "File addition failed: " + ex.Message;
                return new ProjectItemResult { Succeeded = false, Path = plan.Path, Error = reason + state.DescribeLeftovers(plan.Path) };
            }
            finally
            {
                await TaskScheduler.Default;
                try
                {
                    state.Dispose();
                }
                catch (Exception ex)
                {
                    context.LogUnexpected("SolutionAdapter.AddFileAsync.Close", ex);
                }
            }
        }

        private sealed class PreparedProjectFile : IPreparedProjectFile
        {
            private readonly object gate = new object();
            private SolutionAdapter? owner;
            private IVsHierarchy? hierarchy;
            private bool committed;

            public PreparedProjectFile(SolutionAdapter owner, string projectName, string projectPath, string relativePath,
                string path, string content, byte[] bytes, string workspaceRoot, string solutionPath,
                long generation, Guid projectGuid, IntPtr hierarchyIdentity, IVsHierarchy hierarchy)
            {
                this.owner = owner;
                this.hierarchy = hierarchy;
                ProjectName = projectName;
                ProjectPath = projectPath;
                RelativePath = relativePath;
                Path = path;
                Content = content;
                Bytes = bytes;
                WorkspaceRoot = workspaceRoot;
                SolutionPath = solutionPath;
                Generation = generation;
                ProjectGuid = projectGuid;
                HierarchyIdentity = hierarchyIdentity;
            }

            public string ProjectName { get; }
            public string ProjectPath { get; }
            public string Path { get; }
            public string Content { get; }
            public string RelativePath { get; }
            public byte[] Bytes { get; }
            public string WorkspaceRoot { get; }
            public string SolutionPath { get; }
            public long Generation { get; }
            public Guid ProjectGuid { get; }
            public IntPtr HierarchyIdentity { get; }

            public Task<ProjectItemResult> CommitAsync(CancellationToken cancellationToken)
            {
                lock (gate)
                {
                    if (owner == null || hierarchy == null || committed)
                    {
                        return Task.FromResult(new ProjectItemResult { Succeeded = false, Path = Path,
                            Error = "The prepared file addition is disposed or was already executed; request new approval." });
                    }

                    committed = true;
                    return owner.CommitAddFileAsync(this, hierarchy, cancellationToken);
                }
            }

            public void Dispose()
            {
                lock (gate)
                {
                    owner = null;
                    hierarchy = null;
                }
            }
        }

        // RemoveFileAsync/RenameFileAsync: SolutionAdapter.ProjectItems.cs. ListPackagesAsync: SolutionAdapter.Packages.cs.

        /// <remarks>
        /// Values are what the project system reports through IVsBuildPropertyStorage (evaluated for MSBuild based projects); missing
        /// properties map to null. An unknown or ambiguous project, or one without MSBuild properties, is an <see cref="ArgumentException"/>.
        /// </remarks>
        public async Task<IReadOnlyDictionary<string, string?>> GetMsBuildPropertiesAsync(string projectName, IReadOnlyList<string> propertyNames, CancellationToken cancellationToken)
        {
            await context.Jtf.SwitchToMainThreadAsync(cancellationToken);

            var entry = FindUniqueProject(projectName, cancellationToken);
            if (!(entry.Hierarchy is IVsBuildPropertyStorage))
            {
                throw new ArgumentException("Project '" + entry.Name + "' does not expose MSBuild properties.");
            }

            var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in propertyNames ?? Array.Empty<string>())
            {
                result[name] = ReadProperty(entry.Hierarchy, name);
            }

            return result;
        }

        /// <summary>
        /// The one loaded project (not a solution folder) whose name, file name or full path is <paramref name="selector"/>; none or
        /// several matches are an <see cref="ArgumentException"/> (duplicate names need the full project path from query_solution).
        /// </summary>
        private ProjectEntry FindUniqueProject(string selector, CancellationToken cancellationToken)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var matches = EnumerateProjects(cancellationToken)
                .Where(p => !p.IsSolutionFolder
                    && (string.Equals(p.Name, selector, StringComparison.OrdinalIgnoreCase)
                        || (p.Path != null && (VsAdapterContext.SamePath(p.Path, selector)
                            || string.Equals(Path.GetFileNameWithoutExtension(p.Path), selector, StringComparison.OrdinalIgnoreCase)))))
                .ToList();
            if (matches.Count == 0)
            {
                throw new ArgumentException("No loaded project matches '" + selector + "'.");
            }

            if (matches.Count > 1)
            {
                throw new ArgumentException("The project name '" + selector + "' is ambiguous; use the full project file path from query_solution.");
            }

            return matches[0];
        }

        // ---- solution enumeration --------------------------------------------------------------------

        internal static string WorkspaceMoniker(string directory) =>
            directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        internal static bool IsExcluded(IVsHierarchy hierarchy, uint item)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return IsExcluded(hierarchy, item, null, null);
        }

        private static bool IsExcluded(IVsHierarchy hierarchy, uint item, string? path, TreeWalk? walk)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var value = HierarchyHelper.GetProperty(hierarchy, item, __VSHPROPID.VSHPROPID_IsNonMemberItem);
            if (value is bool excluded) return excluded;
            if (value is int flag) return flag != 0;
            // Some project systems expose only document priority, not the optional hierarchy property.
            if (path == null || walk == null || hierarchy is not IVsProject project) return false;
            var priority = walk.Priority ??= new VSDOCUMENTPRIORITY[1];
            return ErrorHandler.Succeeded(project.IsDocumentInProject(path, out var found, priority, out var id))
                && found != 0 && id == item && priority[0] == VSDOCUMENTPRIORITY.DP_NonMember;
        }

        // Show All Files can provide a real ProjectItem and ContainingProject even for an excluded path.
        internal static bool IsExcluded(EnvDTE.ProjectItem item, string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var owner = item.ContainingProject;
            if (owner == null || Package.GetGlobalService(typeof(SVsSolution)) is not IVsSolution solution
                || ErrorHandler.Failed(solution.GetProjectOfUniqueName(owner.UniqueName, out var hierarchy)) || hierarchy == null)
                return false;
            if (hierarchy is IVsProject project)
            {
                var priority = new VSDOCUMENTPRIORITY[1];
                if (ErrorHandler.Succeeded(project.IsDocumentInProject(path, out var found, priority, out var id)) && found != 0)
                    return priority[0] == VSDOCUMENTPRIORITY.DP_NonMember || IsExcluded(hierarchy, id);
            }
            // A folder need not be a document. Resolve its actual node rather than guessing from its path.
            return ErrorHandler.Succeeded(hierarchy.ParseCanonicalName(path, out var folder))
                && folder != VSConstants.VSITEMID_NIL && IsExcluded(hierarchy, folder);
        }

        internal static bool IsFileItem(string kind) =>
            string.Equals(kind, EnvDTE.Constants.vsProjectItemKindPhysicalFile, StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, EnvDTE.Constants.vsProjectItemKindSolutionItems, StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, EnvDTE.Constants.vsProjectItemKindMisc, StringComparison.OrdinalIgnoreCase);

        internal static string? ItemPath(EnvDTE.ProjectItem node)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                if (node.FileCount > 0 && node.FileNames[1] is { Length: > 0 } path) return path;
            }
            catch (Exception ex) when (HierarchyUnavailable(ex)) { }
            // Some physical folders expose FullPath but not FileNames.
            try { return node.Properties?.Item("FullPath")?.Value as string; }
            catch (Exception ex) when (HierarchyUnavailable(ex)) { return null; }
        }

        internal static bool IsReferenceItem(EnvDTE.ProjectItem node)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                if (node.Properties?.Item("ItemType")?.Value is string type &&
                    type.EndsWith("Reference", StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch (Exception ex) when (HierarchyUnavailable(ex)) { }
            try { return node.Object is VSLangProj.Reference or VSLangProj.References; }
            catch (Exception ex) when (HierarchyUnavailable(ex)) { return false; }
        }

        private sealed class TreeWalk
        {
            internal TreeWalk(SolutionNode root) { Root = root; }
            internal SolutionNode Root { get; }
            internal int Visited;
            internal VSDOCUMENTPRIORITY[]? Priority;
        }

        private static bool HierarchyUnavailable(Exception ex) => ex is COMException or InvalidComObjectException
            or InvalidCastException or NotSupportedException or NotImplementedException or ArgumentException or InvalidOperationException
            or UnauthorizedAccessException or IOException;

        private List<ProjectEntry> EnumerateProjects(CancellationToken cancellationToken, SolutionNode? root = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var entries = new List<ProjectEntry>();
            var none = Guid.Empty;
            if (ErrorHandler.Failed(context.Solution.GetProjectEnum((uint)__VSENUMPROJFLAGS.EPF_LOADEDINSOLUTION, ref none, out var enumeration))
                || enumeration == null)
            {
                if (root != null) root.IsPartial = true;
                return entries;
            }

            var buffer = new IVsHierarchy[1];
            int hr;
            while ((hr = enumeration.Next(1, buffer, out var fetched)) == VSConstants.S_OK && fetched == 1)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var hierarchy = buffer[0];
                    var name = hierarchy == null ? null : HierarchyHelper.GetString(hierarchy, VSConstants.VSITEMID_ROOT, __VSHPROPID.VSHPROPID_Name);
                    if (hierarchy == null || string.IsNullOrEmpty(name))
                    {
                        if (root != null) root.IsPartial = true;
                        continue;
                    }

                    var typeGuid = HierarchyHelper.GetGuid(hierarchy, VSConstants.VSITEMID_ROOT, __VSHPROPID.VSHPROPID_TypeGuid);
                    var isFolder = IsSolutionFolderType(typeGuid);
                    var path = isFolder ? null : HierarchyHelper.GetMkDocument(hierarchy, VSConstants.VSITEMID_ROOT);
                    entries.Add(new ProjectEntry(hierarchy, name!, path, isFolder ? "Solution Folder" : DescribeKind(path, typeGuid), isFolder));
                }
                catch (Exception ex) when (root != null && HierarchyUnavailable(ex))
                {
                    root!.IsPartial = true;
                    context.LogUnexpected("Reading a solution project", ex);
                }
            }
            if (root != null && ErrorHandler.Failed(hr)) root.IsPartial = true;

            return entries;
        }

        private async Task BuildSolutionTreeAsync(TreeWalk walk, int depth, ISet<string>? projectPaths, CancellationToken cancellationToken)
        {
            await context.Jtf.SwitchToMainThreadAsync(cancellationToken);

            var root = walk.Root;
            var entries = EnumerateProjects(cancellationToken, root);
            if (projectPaths != null)
                entries.RemoveAll(entry => !entry.IsSolutionFolder && (entry.Path == null || !projectPaths.Contains(entry.Path)));
            var nodes = new Dictionary<IVsHierarchy, SolutionNode>(ReferenceComparer<IVsHierarchy>.Instance);

            foreach (var entry in entries)
            {
                nodes[entry.Hierarchy] = new SolutionNode
                {
                    Name = entry.Name,
                    Kind = entry.IsSolutionFolder ? "folder" : "project",
                    Path = entry.Path,
                    ProjectName = entry.IsSolutionFolder ? null : entry.Name,
                    Children = new List<SolutionNode>(),
                };
            }

            // Link solution folders and their nested projects (parent hierarchy), everything else hangs off the solution.
            foreach (var entry in entries)
            {
                var node = nodes[entry.Hierarchy];
                IVsHierarchy? parent = null;
                try { parent = HierarchyHelper.GetProperty(entry.Hierarchy, VSConstants.VSITEMID_ROOT, __VSHPROPID.VSHPROPID_ParentHierarchy) as IVsHierarchy; }
                catch (Exception ex) when (HierarchyUnavailable(ex))
                {
                    root.IsPartial = true;
                    context.LogUnexpected("Reading a parent hierarchy", ex);
                }
                if (parent != null && nodes.TryGetValue(parent, out var parentNode))
                {
                    parentNode.Children!.Add(node);
                }
                else
                {
                    root.Children!.Add(node);
                }
            }

            // Project contents, honoring the depth below the solution node (1 = projects only).
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.IsSolutionFolder && projectPaths != null) continue;
                if (walk.Visited >= MaxVisitedNodes) { root.IsPartial = true; break; }
                try
                {
                    var remainingDepth = depth - NestingLevel(entry.Hierarchy, nodes);
                    if (remainingDepth <= 0) { root.IsPartial = true; continue; }
                    var node = nodes[entry.Hierarchy];
                    // Solution folders own loose files as well as projects. The latter were already
                    // linked above, and must never be reported again as physical project files.
                    if (entry.IsSolutionFolder && HierarchyHelper.GetProperty(entry.Hierarchy, VSConstants.VSITEMID_ROOT,
                        __VSHPROPID.VSHPROPID_ExtObject) is EnvDTE.Project folder && folder.ProjectItems is { } members)
                        await AddSolutionItemsAsync(members, node, remainingDepth, walk, cancellationToken);
                    else
                        await AddItemsAsync(entry, VSConstants.VSITEMID_ROOT, node, remainingDepth, walk, cancellationToken);
                }
                catch (Exception ex) when (HierarchyUnavailable(ex))
                {
                    root.IsPartial = true;
                    context.LogUnexpected("Reading project items", ex);
                }
            }

            TrimDepth(root, depth);
        }

        /// <summary>Depth of a project below the solution node: 1 for a top-level project, +1 per enclosing solution folder.</summary>
        private static int NestingLevel(IVsHierarchy hierarchy, Dictionary<IVsHierarchy, SolutionNode> nodes)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var level = 1;
            var current = hierarchy;
            for (var guard = 0; guard < 32; guard++)
            {
                var parent = HierarchyHelper.GetProperty(current, VSConstants.VSITEMID_ROOT, __VSHPROPID.VSHPROPID_ParentHierarchy) as IVsHierarchy;
                if (parent == null || !nodes.ContainsKey(parent))
                {
                    break;
                }

                level++;
                current = parent;
            }

            return level;
        }

        private static void TrimDepth(SolutionNode node, int depthLeft)
        {
            if (node.Children == null)
            {
                return;
            }

            if (depthLeft <= 1)
            {
                // Children of this node would be at depth + 1.
                foreach (var child in node.Children)
                {
                    child.Children = null;
                }

                return;
            }

            foreach (var child in node.Children)
            {
                TrimDepth(child, depthLeft - 1);
            }
        }

        private async Task AddSolutionItemsAsync(EnvDTE.ProjectItems members, SolutionNode parent, int depthLeft,
            TreeWalk walk, CancellationToken token)
        {
            await context.Jtf.SwitchToMainThreadAsync(token);
            foreach (EnvDTE.ProjectItem member in members)
            {
                token.ThrowIfCancellationRequested();
                if (depthLeft <= 0 || ++walk.Visited > MaxVisitedNodes) { walk.Root.IsPartial = true; return; }
                if ((walk.Visited & 0x7F) == 0)
                {
                    await TaskScheduler.Default;
                    await context.Jtf.SwitchToMainThreadAsync(token);
                }
                try
                {
                    var kind = member.Kind;
                    var group = string.Equals(kind, EnvDTE.Constants.vsProjectItemKindVirtualFolder, StringComparison.OrdinalIgnoreCase);
                    var folder = group || string.Equals(kind, EnvDTE.Constants.vsProjectItemKindPhysicalFolder, StringComparison.OrdinalIgnoreCase);
                    if (folder ? IsReferenceItem(member) : !IsFileItem(kind)) continue;
                    var path = group ? null : ItemPath(member);
                    if (!group && !VsAdapterContext.IsFilePath(path)) { walk.Root.IsPartial = true; continue; }

                    var node = new SolutionNode { Kind = folder ? "folder" : "file", Name = member.Name, Path = path };
                    if (!group) parent.Children!.Add(node);
                    if (member.ProjectItems is { } children)
                    {
                        node.Children = new List<SolutionNode>();
                        await AddSolutionItemsAsync(children, node, depthLeft - 1, walk, token);
                        if (group && node.Children.Count > 0) parent.Children!.Add(node);
                    }
                }
                catch (Exception ex) when (HierarchyUnavailable(ex))
                {
                    walk.Root.IsPartial = true;
                    context.LogUnexpected("Reading a solution item", ex);
                }
            }
        }

        private async Task AddItemsAsync(ProjectEntry project, uint parentItemId, SolutionNode parentNode, int depthLeft,
            TreeWalk walk, CancellationToken cancellationToken)
        {
            await context.Jtf.SwitchToMainThreadAsync(cancellationToken);
            var hierarchy = project.Hierarchy;
            // Dependent files can be present only in the logical chain even if the visible
            // chain also has children. Use the matching sibling property for the whole chain.
            var logical = parentNode.Kind == "file" || parentNode.Path == null;
            var first = HierarchyHelper.GetItemId(hierarchy, parentItemId,
                logical ? __VSHPROPID.VSHPROPID_FirstChild : __VSHPROPID.VSHPROPID_FirstVisibleChild);
            if (first == VSConstants.VSITEMID_NIL)
            {
                logical = !logical;
                first = HierarchyHelper.GetItemId(hierarchy, parentItemId,
                    logical ? __VSHPROPID.VSHPROPID_FirstChild : __VSHPROPID.VSHPROPID_FirstVisibleChild);
            }
            var next = logical ? __VSHPROPID.VSHPROPID_NextSibling : __VSHPROPID.VSHPROPID_NextVisibleSibling;
            for (var item = first; item != VSConstants.VSITEMID_NIL; item = HierarchyHelper.GetItemId(hierarchy, item, next))
            {
                if (depthLeft <= 0 || ++walk.Visited > MaxVisitedNodes)
                {
                    walk.Root.IsPartial = true;
                    return;
                }
                if ((walk.Visited & 0x7F) == 0)
                {
                    await TaskScheduler.Default;
                    await context.Jtf.SwitchToMainThreadAsync(cancellationToken);
                }
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var type = HierarchyHelper.GetGuid(hierarchy, item, __VSHPROPID.VSHPROPID_TypeGuid);
                    // A virtual group has no filesystem identity in any project system. Only keep
                    // groups with actual members, not reference nodes and their dependency trees.
                    var group = type == VSConstants.GUID_ItemType_VirtualFolder;
                    var kind = type == VSConstants.GUID_ItemType_PhysicalFile ? "file"
                        : type == VSConstants.GUID_ItemType_PhysicalFolder || group ? "folder" : null;
                    if (kind == null) continue;
                    if (kind == "folder" || project.IsSolutionFolder)
                    {
                        var automation = HierarchyHelper.GetProperty(hierarchy, item, __VSHPROPID.VSHPROPID_ExtObject);
                        if (automation is VSLangProj.Reference or VSLangProj.References or EnvDTE.Project ||
                            automation is EnvDTE.ProjectItem member && IsReferenceItem(member)) continue;
                    }
                    var path = group ? null : HierarchyHelper.GetMkDocument(hierarchy, item);
                    if (!group && !VsAdapterContext.IsFilePath(path)
                        && ErrorHandler.Succeeded(hierarchy.GetCanonicalName(item, out var canonical))
                        && VsAdapterContext.IsFilePath(canonical)) path = canonical;
                    if (IsExcluded(hierarchy, item, kind == "file" ? path : null, walk)) continue;
                    if (!group && !VsAdapterContext.IsFilePath(path)) { walk.Root.IsPartial = true; continue; }
                    var name = HierarchyHelper.GetString(hierarchy, item, __VSHPROPID.VSHPROPID_Name);
                    if (string.IsNullOrEmpty(name))
                    {
                        walk.Root.IsPartial = true;
                        continue;
                    }

                    var node = new SolutionNode
                    {
                        Name = name!,
                        Kind = kind,
                        Path = path,
                        ProjectName = project.IsSolutionFolder ? null : project.Name,
                        Children = new List<SolutionNode>(),
                    };
                    if (!group) parentNode.Children!.Add(node);
                    await AddItemsAsync(project, item, node, depthLeft - 1, walk, cancellationToken);
                    if (group && node.Children.Count > 0) parentNode.Children!.Add(node);
                }
                catch (Exception ex) when (HierarchyUnavailable(ex))
                {
                    walk.Root.IsPartial = true;
                    context.LogUnexpected("Reading a project item", ex);
                }
            }
        }

        private static string DescribeKind(string? path, Guid? typeGuid)
        {
            var extension = string.IsNullOrEmpty(path) ? string.Empty : Path.GetExtension(path).ToLowerInvariant();
            switch (extension)
            {
                case ".csproj":
                    return "C#";
                case ".vbproj":
                    return "VB";
                case ".fsproj":
                    return "F#";
                case ".vcxproj":
                case ".vcproj":
                    return "C++";
                case ".shproj":
                    return "Shared Project";
                case ".wapproj":
                    return "Packaging";
                case ".sqlproj":
                    return "SQL";
                case ".esproj":
                case ".njsproj":
                case ".jsproj":
                    return "JavaScript";
                case ".pyproj":
                    return "Python";
                case ".dcproj":
                    return "Docker Compose";
                default:
                    return extension.Length > 1 ? extension.Substring(1) : (typeGuid?.ToString("B") ?? "Project");
            }
        }

        // ---- folder workspaces -----------------------------------------------------------------------

        private static readonly HashSet<string> IgnoredDirectoryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", ".vs", ".idea", "node_modules", "bin", "obj", ".agents", ".agent",
        };

        internal static SolutionNode QueryPhysicalFolders(PathGuard guard, ISet<string> folders, int depth, CancellationToken token)
        {
            var root = new SolutionNode { Kind = "solution", Children = new List<SolutionNode>() };
            var walk = new TreeWalk(root);
            foreach (var folder in folders)
            {
                token.ThrowIfCancellationRequested();
                if (walk.Visited >= MaxVisitedNodes) { root.IsPartial = true; break; }
                if (!guard.TryResolve(folder, out var path, out _)) { root.IsPartial = true; continue; }
                var node = new SolutionNode { Name = Path.GetFileName(path), Kind = "folder", Path = path, Children = new List<SolutionNode>() };
                root.Children.Add(node);
                AddDirectoryChildren(path, node, depth, walk, token, guard, folders);
            }
            return root;
        }

        private static void AddDirectoryChildren(string directory, SolutionNode parent, int depthLeft, TreeWalk walk,
            CancellationToken cancellationToken, PathGuard? guard = null, ISet<string>? selectedFolders = null)
        {
            var entries = new List<(string Path, bool Directory)>();
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (depthLeft <= 0 || ++walk.Visited > MaxVisitedNodes)
                    {
                        walk.Root.IsPartial = true;
                        break;
                    }
                    // Each explicitly selected nested folder has its own branch and traversal budget is shared.
                    if (selectedFolders?.Contains(entry) == true) continue;
                    if (guard != null && !guard.TryResolve(entry, out _, out _)) { walk.Root.IsPartial = true; continue; }
                    entries.Add((entry, Directory.Exists(entry)));
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
            {
                walk.Root.IsPartial = true;
            }
            entries.Sort((a, b) => a.Directory != b.Directory ? b.Directory.CompareTo(a.Directory)
                : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));
            foreach (var (entry, isDirectory) in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(entry);
                // .pomp/local is POMP's own data (conversations, work trees), not part of the project.
                if (isDirectory && (IgnoredDirectoryNames.Contains(name) || (string.Equals(name, "local", StringComparison.OrdinalIgnoreCase) && string.Equals(Path.GetFileName(directory), ".pomp", StringComparison.OrdinalIgnoreCase))))
                {
                    continue;
                }

                var node = new SolutionNode
                {
                    Name = name,
                    Kind = isDirectory ? "folder" : "file",
                    Path = entry,
                    Children = new List<SolutionNode>(),
                };
                parent.Children!.Add(node);

                // Show the link itself, but never walk through junctions/symlinks. They may
                // escape the workspace or form a cycle even when the requested depth is bounded.
                if (!isDirectory) continue;
                if (walk.Visited >= MaxVisitedNodes || !WorkspaceDirectoryPolicy.CanTraverse(entry))
                    walk.Root.IsPartial = true;
                else AddDirectoryChildren(entry, node, depthLeft - 1, walk, cancellationToken, guard, selectedFolders);
            }
        }

        // ---- pattern filtering and limiting ----------------------------------------------------------

        private static bool Prune(SolutionNode node, NameMatcher matcher)
        {
            var selfMatches = node.Kind != "solution" && matcher.IsMatch(node.Name, node.Path);
            var keptChildren = new List<SolutionNode>();
            if (node.Children != null)
            {
                foreach (var child in node.Children)
                {
                    if (Prune(child, matcher))
                    {
                        keptChildren.Add(child);
                    }
                }
            }

            node.Children = node.Children == null ? null : keptChildren;
            return selfMatches || keptChildren.Count > 0 || node.Kind == "solution";
        }

        /// <summary>Keeps at most <paramref name="remaining"/> nodes below the root (pre-order); the root itself is free.</summary>
        private static bool Limit(SolutionNode node, ref int remaining)
        {
            if (node.Children == null) return false;
            var truncated = false;
            for (var i = 0; i < node.Children.Count; i++)
            {
                if (remaining <= 0)
                {
                    node.Children.RemoveRange(i, node.Children.Count - i);
                    return true;
                }

                remaining--;
                if (Limit(node.Children[i], ref remaining)) truncated = true;
            }
            return truncated;
        }

        // ---- properties ------------------------------------------------------------------------------

        private ProjectEntry? FindProject(string? projectName, CancellationToken cancellationToken)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var projects = EnumerateProjects(cancellationToken).Where(p => !p.IsSolutionFolder).ToList();
            if (string.IsNullOrWhiteSpace(projectName))
            {
                return projects.FirstOrDefault();
            }

            return projects.FirstOrDefault(p => string.Equals(p.Name, projectName, StringComparison.OrdinalIgnoreCase))
                   ?? projects.FirstOrDefault(p => p.Path != null && string.Equals(Path.GetFileNameWithoutExtension(p.Path), projectName, StringComparison.OrdinalIgnoreCase))
                   ?? projects.FirstOrDefault(p => p.Path != null && VsAdapterContext.SamePath(p.Path, projectName));
        }

        private static string? ReadProperty(IVsHierarchy hierarchy, string name)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            if (hierarchy is IVsBuildPropertyStorage storage
                && ErrorHandler.Succeeded(storage.GetPropertyValue(name, null, (uint)_PersistStorageType.PST_PROJECT_FILE, out var value))
                && !string.IsNullOrEmpty(value))
            {
                return value;
            }

            return null;
        }

        private static string? ReadTargetFrameworks(IVsHierarchy hierarchy)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            return ReadProperty(hierarchy, "TargetFrameworks")
                   ?? ReadProperty(hierarchy, "TargetFramework")
                   ?? ReadProperty(hierarchy, "TargetFrameworkVersion");
        }

        // ---- events ----------------------------------------------------------------------------------

        private void RaiseSolutionChanged()
        {
            Interlocked.Increment(ref solutionGeneration);
            var handlers = SolutionChanged;
            if (handlers == null)
            {
                return;
            }

            foreach (var handler in handlers.GetInvocationList())
            {
                try
                {
                    ((EventHandler)handler)(this, EventArgs.Empty);
                }
                catch (Exception ex)
                {
                    context.Log.Warn("A SolutionChanged handler failed.", ex);
                }
            }
        }

        private sealed class SolutionEventSink : IVsSolutionEvents, IVsSolutionEvents7
        {
            private readonly SolutionAdapter owner;

            public SolutionEventSink(SolutionAdapter owner)
            {
                this.owner = owner;
            }

            public int OnAfterOpenSolution(object pUnkReserved, int fNewSolution)
            {
                owner.RaiseSolutionChanged();
                return VSConstants.S_OK;
            }

            public int OnAfterCloseSolution(object pUnkReserved)
            {
                owner.RaiseSolutionChanged();
                return VSConstants.S_OK;
            }

            public void OnAfterOpenFolder(string folderPath) => owner.RaiseSolutionChanged();

            public void OnAfterCloseFolder(string folderPath) => owner.RaiseSolutionChanged();

            public int OnAfterOpenProject(IVsHierarchy pHierarchy, int fAdded) => VSConstants.S_OK;

            public int OnQueryCloseProject(IVsHierarchy pHierarchy, int fRemoving, ref int pfCancel) => VSConstants.S_OK;

            public int OnBeforeCloseProject(IVsHierarchy pHierarchy, int fRemoved)
            {
                Interlocked.Increment(ref owner.solutionGeneration);
                return VSConstants.S_OK;
            }

            public int OnAfterLoadProject(IVsHierarchy pStubHierarchy, IVsHierarchy pRealHierarchy) => VSConstants.S_OK;

            public int OnQueryUnloadProject(IVsHierarchy pRealHierarchy, ref int pfCancel) => VSConstants.S_OK;

            public int OnBeforeUnloadProject(IVsHierarchy pRealHierarchy, IVsHierarchy pStubHierarchy)
            {
                Interlocked.Increment(ref owner.solutionGeneration);
                return VSConstants.S_OK;
            }

            public int OnQueryCloseSolution(object pUnkReserved, ref int pfCancel) => VSConstants.S_OK;

            public int OnBeforeCloseSolution(object pUnkReserved)
            {
                Interlocked.Increment(ref owner.solutionGeneration);
                return VSConstants.S_OK;
            }

            public void OnQueryCloseFolder(string folderPath, ref int pfCancel)
            {
            }

            public void OnBeforeCloseFolder(string folderPath)
            {
            }

            public void OnAfterLoadAllDeferredProjects()
            {
            }
        }

        private sealed class ProjectEntry
        {
            public ProjectEntry(IVsHierarchy hierarchy, string name, string? path, string kind, bool isSolutionFolder)
            {
                Hierarchy = hierarchy;
                Name = name;
                Path = path;
                Kind = kind;
                IsSolutionFolder = isSolutionFolder;
            }

            public IVsHierarchy Hierarchy { get; }

            public string Name { get; }

            public string? Path { get; }

            public string Kind { get; }

            public bool IsSolutionFolder { get; }
        }

        private sealed class ReferenceComparer<T> : IEqualityComparer<T>
            where T : class
        {
            public static readonly ReferenceComparer<T> Instance = new ReferenceComparer<T>();

            // This comparer tracks COM hierarchy instances, never Roslyn ISymbol semantic equality.
#pragma warning disable RS1024
            public bool Equals(T? x, T? y) => ReferenceEquals(x, y);

            public int GetHashCode(T obj) => RuntimeHelpers.GetHashCode(obj);
#pragma warning restore RS1024
        }

        /// <summary>Case-insensitive substring or glob (<c>*</c>, <c>?</c>) matcher over names and paths.</summary>
        private sealed class NameMatcher
        {
            private readonly string? substring;
            private readonly Regex? regex;

            private NameMatcher(string? substring, Regex? regex)
            {
                this.substring = substring;
                this.regex = regex;
            }

            public static NameMatcher? Create(string? pattern)
            {
                if (string.IsNullOrWhiteSpace(pattern))
                {
                    return null;
                }

                var normalized = pattern!.Trim().Replace('\\', '/');
                if (normalized.IndexOfAny(new[] { '*', '?' }) < 0)
                {
                    return new NameMatcher(normalized, null);
                }

                var expression = new StringBuilder("^");
                foreach (var ch in normalized)
                {
                    switch (ch)
                    {
                        case '*':
                            expression.Append(".*");
                            break;
                        case '?':
                            expression.Append('.');
                            break;
                        default:
                            expression.Append(Regex.Escape(ch.ToString()));
                            break;
                    }
                }

                expression.Append('$');
                return new NameMatcher(null, new Regex(expression.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)));
            }

            public bool IsMatch(string? name, string? path)
            {
                var normalizedPath = path?.Replace('\\', '/');
                if (regex != null)
                {
                    return (name != null && regex.IsMatch(name)) || (normalizedPath != null && regex.IsMatch(normalizedPath));
                }

                return (name != null && name.IndexOf(substring!, StringComparison.OrdinalIgnoreCase) >= 0)
                       || (normalizedPath != null && normalizedPath.IndexOf(substring!, StringComparison.OrdinalIgnoreCase) >= 0);
            }
        }
    }
}
