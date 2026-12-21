using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE80;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.LanguageServices;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Threading;
using Pomp.Adapters;
using Pomp.Diagnostics;
using Pomp.Hosting;
using Pomp.Tools;
using Pomp.Ui;
using Pomp.VisualStudio.Adapters;
using Pomp.VisualStudio.Composition;
using Pomp.VisualStudio.Editor;
using Pomp.VisualStudio.Interop;

namespace Pomp.VisualStudio.Commands
{
    internal static partial class ScopeExplorer
    {
        internal static string PartialResults => PompLanguage.Pick("일부 결과", "Partial results");

        // FileAsync validates the document it just read. Keep those exact versions through
        // the rest of a multi-file query, including the first result while the last provider runs.
        internal sealed class DocumentVersions
        {
            private readonly Dictionary<string, (ITextSnapshot? Snapshot, DateTime? Modified)> documents =
                new Dictionary<string, (ITextSnapshot?, DateTime?)>(StringComparer.OrdinalIgnoreCase);

            internal void Remember(string path, ITextSnapshot? snapshot, DateTime? modified)
            {
                if (documents.TryGetValue(path, out var earlier) && (earlier.Snapshot != snapshot || earlier.Modified != modified))
                    throw new OperationCanceledException();
                documents[path] = (snapshot, modified);
            }

            internal async Task ValidateAsync(VsAdapterContext context, CancellationToken token, Action<ITextSnapshot>? watch = null)
            {
                if (documents.Count == 0) return;
                await TaskScheduler.Default;
                foreach (var pair in documents)
                {
                    token.ThrowIfCancellationRequested();
                    if (pair.Value.Modified is DateTime stamp && File.GetLastWriteTimeUtc(pair.Key) != stamp)
                        throw new OperationCanceledException();
                }
                await context.Jtf.SwitchToMainThreadAsync(token);
                foreach (var pair in documents)
                {
                    token.ThrowIfCancellationRequested();
                    var current = DocumentTable.TryGetTextBuffer(context, pair.Key)?.CurrentSnapshot;
                    if (current != pair.Value.Snapshot) throw new OperationCanceledException();
                    if (current != null) watch?.Invoke(current);
                }
            }
        }

        internal static async Task<IReadOnlyList<ScopeItem>> SearchAsync(DTE2 dte, IComponentModel components,
            JoinableTaskFactory jtf, IReadOnlyList<ScopeItem> basis, string search, CancellationToken token,
            Action<string> notice, Action<ITextSnapshot> watch) =>
            (await SearchAsync(dte, components, jtf, basis, search.Trim(), null, token, notice, watch).ConfigureAwait(false))!;

        internal static Task<IReadOnlyList<ScopeItem>?> SymbolsAsync(DTE2 dte, IComponentModel components,
            JoinableTaskFactory jtf, string search, Func<Task> populateIndex, CancellationToken token) =>
            SearchAsync(dte, components, jtf, Array.Empty<ScopeItem>(), search.Trim(), populateIndex, token, null, null);

        private static async Task<IReadOnlyList<ScopeItem>?> SearchAsync(DTE2 dte, IComponentModel components,
            JoinableTaskFactory jtf, IReadOnlyList<ScopeItem> basis, string query, Func<Task>? populateIndex, CancellationToken token,
            Action<string>? notice, Action<ITextSnapshot>? watch)
        {
            token.ThrowIfCancellationRequested();
            if (populateIndex != null && query.Length == 0) return Array.Empty<ScopeItem>();
            await jtf.SwitchToMainThreadAsync(token);
            var location = Location();
            var services = PompServices.Current;
            if (location == null || services == null || (!location.IsFolderWorkspace && !dte.Solution.IsOpen))
            {
                if (basis.Count > 0) notice?.Invoke(PartialResults);
                return query.Length == 0 ? basis : Array.Empty<ScopeItem>();
            }

            var chat = new EditorChatSelection(services.ActiveSession);
            var guard = new PathGuard(location.RootDirectory);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            IReadOnlyList<ScopeItem>? result;
            var incomplete = false;
            var versions = new DocumentVersions();
            if (populateIndex != null)
            {
                var roslyn = components.GetService<VisualStudioWorkspace>();
                if (roslyn == null || services.Adapters.CodeSource is not RoslynCodeWorkspaceSource source) return null;
                var solution = roslyn.CurrentSolution;
                var snapshot = source.TrySnapshot(guard.Root, solution);
                if (snapshot == null)
                {
                    // Only the host's authorized code search builds the index. Do not
                    // resolve against another solution or session if that work raced an edit.
                    await populateIndex().ConfigureAwait(false);
                    await jtf.SwitchToMainThreadAsync(token);
                    if (!chat.IsSelected(services) || roslyn.CurrentSolution != solution) throw new OperationCanceledException();
                    snapshot = source.TrySnapshot(guard.Root, solution);
                    if (snapshot == null) return null;
                }
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    result = await MentionsAsync(solution, snapshot, guard, components, jtf, chat, query, versions, timeout.Token)
                        .WithCancellation(timeout.Token).ConfigureAwait(false);
                    if (roslyn.CurrentSolution != solution) throw new OperationCanceledException();
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
                {
                    throw new TimeoutException(PompLanguage.Pick("검색 시간 초과", "Search timed out"));
                }
            }
            else
            {
                if (query.Length != 0) chat.Session.RequireSymbolSearch(guard.Root, query, 50000);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                (result, incomplete) = await SearchCoreAsync(services, chat, location, guard, components, jtf, basis, query,
                    versions, token, timeout.Token).WithCancellation(token).ConfigureAwait(false);
            }
            await versions.ValidateAsync(new VsAdapterContext(services.Package, jtf, services.Logger), token, watch);
            await jtf.SwitchToMainThreadAsync(token);
            token.ThrowIfCancellationRequested();
            if (!chat.IsSelected(services) || Location() is not { } current
                || !Is(location.SolutionFile, current.SolutionFile) || !Is(location.RootDirectory, current.RootDirectory))
                throw new OperationCanceledException();
            if (incomplete) notice?.Invoke(PartialResults);
            return result;
        }

        private static async Task<(IReadOnlyList<ScopeItem> Items, bool Incomplete)> SearchCoreAsync(PompServices services,
            EditorChatSelection chat, SolutionLocation location, PathGuard guard, IComponentModel components,
            JoinableTaskFactory jtf, IReadOnlyList<ScopeItem> basis, string query, DocumentVersions versions, CancellationToken caller, CancellationToken token)
        {
            var results = new List<ScopeItem>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var roots = new Dictionary<string, List<ScopeItem>>(StringComparer.Ordinal);
            var projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string>? physicalFolders = null;
            var includeSolution = basis.Count == 0;
            var pathQuery = query.Replace('\\', '/');
            var incomplete = false;
            var files = new List<ComposerPrefillFile>();
            var selectedFiles = new List<(ComposerPrefillFile File, List<ScopeItem> Destination)>();

            // Reserve every explicit target in selection order before asking for descendants.
            // A partial hierarchy cannot remove a checked root or reparent a selected link.
            foreach (var item in basis)
            {
                caller.ThrowIfCancellationRequested();
                var key = item.Key;
                if (!seen.Add(key)) continue;
                var file = item.Target;
                var match = Matches(item.Label, query) || Matches(guard.ToDisplayPath(file.FullPath), pathQuery);
                if (file.Range != null)
                {
                    if (match) results.Add(item.Children.Count == 0 ? item : Labelled(item, item.Label));
                    continue;
                }

                var destination = results;
                if (match)
                {
                    var label = file.Kind == "solution" && location.IsFolderWorkspace ? location.Name : item.Label;
                    var current = new ScopeItem(file, label, Category(file.Kind, location.IsFolderWorkspace));
                    results.Add(current);
                    destination = current.Children;
                }
                if (file.Kind is "project" or "solution" or "folder")
                {
                    roots.Add(key, destination);
                    if (file.Kind == "solution") includeSolution = true;
                    else if (file.Kind == "project") projects.Add(file.FullPath);
                    else if (file.ProjectPath != null) projects.Add(file.ProjectPath);
                    else if (!location.IsFolderWorkspace)
                        (physicalFolders ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(file.FullPath);
                }
                else if (query.Length != 0 || basis.Count == 1) selectedFiles.Add((file, destination));
            }

            try
            {
                foreach (var selected in selectedFiles)
                    await DeclarationsAsync(selected.File, selected.Destination).ConfigureAwait(false);

                // Loose and excluded folders have no project hierarchy. Visit them first so a
                // mixed selection retains each explicit physical root and its own destination.
                if (physicalFolders != null)
                {
                    await TaskScheduler.Default;
                    var tree = SolutionAdapter.QueryPhysicalFolders(guard, physicalFolders, 64, token);
                    if (tree.IsPartial) incomplete = true;
                    foreach (var folder in tree.Children!) Visit(folder, null, false, results, null);
                }

                if (includeSolution || projects.Count > 0 || (location.IsFolderWorkspace && roots.Count > 0))
                {
                    IReadOnlyList<SolutionNode> hierarchy = Array.Empty<SolutionNode>();
                    try
                    {
                        hierarchy = await services.Adapters.Solution.QueryAsync(new SolutionQuery
                        {
                            Depth = 64, MaxResults = 50000, ProjectPaths = includeSolution ? null : projects
                        }, token).WithCancellation(token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (Unavailable(ex) || ex is TimeoutException)
                    {
                        incomplete = true;
                        services.Logger.Debug("Reading solution hierarchy: " + ex.Message);
                    }
                    if (hierarchy.Count == 0) incomplete = true;
                    await TaskScheduler.Default;
                    foreach (var root in hierarchy)
                    {
                        if (root.IsPartial) incomplete = true;
                        Visit(root, null, basis.Count == 0, results, null);
                    }
                }
                if (roots.Count != 0) incomplete = true;

                if (files.Count > 0)
                {
                    await jtf.SwitchToMainThreadAsync(token);
                    var workspace = components.GetService<VisualStudioWorkspace>()?.CurrentSolution;
                    var context = new VsAdapterContext(services.Package, jtf, services.Logger);
                    await TaskScheduler.Default;
                    // The @ index is bounded and stores overlapping windows, not exhaustive
                    // declarations. Prioritize hits but never use a missed window as a veto.
                    var snapshot = workspace == null ? null :
                        (services.Adapters.CodeSource as RoslynCodeWorkspaceSource)?.TrySnapshot(guard.Root, workspace);
                    HashSet<string>? hits = null;
                    if (snapshot != null)
                    {
                        foreach (var chunk in snapshot.Chunks)
                        {
                            token.ThrowIfCancellationRequested();
                            if (Matches(chunk.Symbol, query) || Matches(chunk.Text, query))
                                (hits ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(chunk.Path);
                        }
                    }
                    if (hits != null)
                    {
                        foreach (var file in files)
                        {
                            token.ThrowIfCancellationRequested();
                            if (hits.Contains(file.FullPath)) await DeclarationsAsync(file, results).ConfigureAwait(false);
                        }
                    }
                    foreach (var file in files)
                    {
                        token.ThrowIfCancellationRequested();
                        var path = file.FullPath;
                        if (hits?.Contains(path) == true) continue;
                        // An extension only describes the scanner, never the IDE's language support.
                        if (!SourceDeclarations.SupportsPath(path) && Path.HasExtension(path)
                            && (workspace == null || workspace.GetDocumentIdsWithFilePath(path).Length == 0))
                        {
                            if (!guard.TryResolve(path, out _, out _)) { incomplete = true; continue; }
                            await jtf.SwitchToMainThreadAsync(token);
                            var provided = DocumentTable.TryGetTextBuffer(context, path) != null ||
                                ScopeDeclarations.HasCodeModel(context, path, file.ProjectPath);
                            await TaskScheduler.Default;
                            if (!provided) continue;
                        }
                        await DeclarationsAsync(file, results).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (!caller.IsCancellationRequested && token.IsCancellationRequested)
            {
                // The internal budget may expire after valid matches. Only a caller cancel
                // (new query, conversation change, picker closed) discards those results.
                incomplete = true;
            }

            await TaskScheduler.Default;
            Disambiguate(results, caller);
            return (results, incomplete);

            async Task DeclarationsAsync(ComposerPrefillFile file, List<ScopeItem> destination)
            {
                token.ThrowIfCancellationRequested();
                if (!chat.IsSelected(services)) throw new OperationCanceledException();
                try
                {
                    await SearchDeclarationsAsync(file, components, jtf, chat, query, destination, seen, versions,
                        () => incomplete = true, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (Unavailable(ex) || ex is TimeoutException)
                {
                    incomplete = true;
                    services.Logger.Debug("Reading file declarations: " + ex.Message);
                }
            }

            void Visit(SolutionNode node, string? project, bool within, List<ScopeItem> parent, string? group)
            {
                token.ThrowIfCancellationRequested();
                var kind = node.Kind == "file" ? null : node.Kind;
                var workspaceRoot = kind == "solution" && location.IsFolderWorkspace;
                string? full;
                try { full = FileCommandSelection.Absolute(node.Path, kind == "folder" || workspaceRoot); }
                catch (Exception ex) when (Unavailable(ex)) { incomplete = true; full = null; }
                // A solution folder or VC filter has children but no physical identity.
                // Never compose a path from its caption or the project directory.
                if (full == null)
                {
                    if (kind != "folder") { incomplete = true; return; }
                    if (Matches(node.Name, query)) group = node.Name;
                }
                else
                {
                    if (workspaceRoot) full = SolutionAdapter.WorkspaceMoniker(full);
                    var target = new ComposerPrefillFile
                    {
                        FullPath = full, Path = guard.ToDisplayPath(full), Kind = kind,
                        ProjectPath = kind is "project" or "solution" ? null : project
                    };
                    if (kind == "project")
                    {
                        if (!File.Exists(full)) { incomplete = true; return; }
                        project = full;
                    }
                    var key = ScopeItem.Identity(target);
                    if (roots.TryGetValue(key, out var branch))
                    {
                        roots.Remove(key);
                        parent = branch;
                        within = true;
                    }
                    else if (within && seen.Add(key))
                    {
                        if (group != null || Matches(node.Name, query) || Matches(target.Path, pathQuery))
                        {
                            if (kind == "project" || (kind == "folder" || workspaceRoot ? Directory.Exists(full) : File.Exists(full)))
                            {
                                var match = new ScopeItem(target, node.Name, Category(kind, workspaceRoot)) { Detail = group };
                                parent.Add(match);
                                parent = match.Children;
                            }
                            else incomplete = true;
                        }
                        if (kind == null && query.Length > 0)
                        {
                            if (guard.IsInsideRoot(full)) files.Add(target);
                            else incomplete = true;
                        }
                    }
                    group = null;
                }
                if (node.Children == null) return;
                foreach (var child in node.Children) Visit(child, project, within, parent, group);
            }
        }

        private static async Task SearchDeclarationsAsync(ComposerPrefillFile file, IComponentModel components, JoinableTaskFactory jtf,
            EditorChatSelection chat, string query, List<ScopeItem> destination, HashSet<string> seen, DocumentVersions versions,
            Action? incomplete, CancellationToken token, int limit = int.MaxValue)
        {
            ITextSnapshot? buffer = null;
            DateTime? stamp = null;
            var declarations = await ScopeDeclarations.FileAsync(file, components, jtf, token, chat, incomplete,
                (snapshot, modified) => { buffer = snapshot; stamp = modified; }).WithCancellation(token).ConfigureAwait(false);
            var before = destination.Count;
            try { SelectDeclarations(declarations, query, destination, seen, token, limit); }
            finally
            {
                // A timed-out partial query may retain matches selected before cancellation.
                if (destination.Count != before) versions.Remember(file.FullPath, buffer, stamp);
            }
        }

        // @# is a bounded completion query, not a request to enumerate projects.
        private static async Task<IReadOnlyList<ScopeItem>?> MentionsAsync(Microsoft.CodeAnalysis.Solution solution,
            Pomp.Features.CodeIndexSnapshot snapshot, PathGuard guard, IComponentModel components, JoinableTaskFactory jtf,
            EditorChatSelection chat, string query, DocumentVersions versions, CancellationToken token)
        {
            const int limit = 21; // twenty visible suggestions plus a truncation probe
            await TaskScheduler.Default;
            var results = new List<ScopeItem>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var documents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // The index keeps only one project per path. A conditional declaration in
            // another owner may occur only in a text window. Probe those links after
            // symbol hits; a text match alone can never become a declaration.
            await VisitAsync(linksOnly: false).ConfigureAwait(false);
            if (results.Count < limit && documents.Count < limit)
                await VisitAsync(linksOnly: true).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return documents.Count == 0 ? null : results;

            async Task VisitAsync(bool linksOnly)
            {
                var probes = 0;
                foreach (var chunk in snapshot.Chunks)
                {
                    token.ThrowIfCancellationRequested();
                    if (results.Count == limit || documents.Count == limit || probes == limit) break;
                    if (paths.Contains(chunk.Path) || !Matches(linksOnly ? chunk.Text : chunk.Symbol, query)) continue;
                    paths.Add(chunk.Path);
                    var ids = solution.GetDocumentIdsWithFilePath(chunk.Path);
                    if (linksOnly && ids.Length < 2) { probes++; continue; }
                    foreach (var id in ids)
                    {
                        token.ThrowIfCancellationRequested();
                        if (results.Count == limit || documents.Count == limit) break;
                        var project = solution.GetProject(id.ProjectId)?.FilePath;
                        if (project == null || !documents.Add(project + "\n" + chunk.Path)) continue;
                        var file = new ComposerPrefillFile
                        {
                            FullPath = chunk.Path, Path = guard.ToDisplayPath(chunk.Path), ProjectPath = project
                        };
                        await SearchDeclarationsAsync(file, components, jtf, chat, query, results, seen, versions, null, token, limit).ConfigureAwait(false);
                    }
                }
            }
        }

        private static void Disambiguate(List<ScopeItem> siblings, CancellationToken token)
        {
            Dictionary<string, int>? names = null;
            for (var i = 0; i < siblings.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = siblings[i];
                if (item.Children.Count > 0) Disambiguate(item.Children, token);
                if (siblings.Count == 1) continue;
                names ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var label = item.Label;
                if (item.Target.Range is { } range)
                    label += "\\n" + Path.GetFileName(item.Target.FullPath) + ":" + range.StartLine + ":" + range.EndLine;
                if (names.TryGetValue(label, out var first))
                {
                    if (first >= 0) siblings[first] = WithContext(siblings[first]);
                    names[label] = -1;
                    siblings[i] = WithContext(item);
                }
                else names.Add(label, i);
            }

            static ScopeItem WithContext(ScopeItem item)
            {
                var target = item.Target;
                var project = Path.GetFileNameWithoutExtension(target.ProjectPath);
                var folder = Path.GetFileName(Path.GetDirectoryName(target.FullPath));
                var hint = string.IsNullOrEmpty(project) ? folder : string.IsNullOrEmpty(folder) || Is(folder, project)
                    ? project : project + " / " + folder;
                if (string.IsNullOrEmpty(hint)) return item;
                var copy = Labelled(item, item.Label + " · " + hint);
                copy.Children.AddRange(item.Children);
                return copy;
            }
        }

        private static ScopeItem Labelled(ScopeItem item, string label) => new ScopeItem(item.Target, label, item.Category)
        {
            Detail = item.Detail, IsCurrent = item.IsCurrent, IsEstimated = item.IsEstimated,
            CodeElementKind = item.CodeElementKind, NameRange = item.NameRange, AllDeclarations = item.AllDeclarations,
            SemanticRelations = item.SemanticRelations
        };

        private static void SelectDeclarations(IReadOnlyList<ScopeItem> source, string query, List<ScopeItem> destination,
            HashSet<string> seen, CancellationToken token, int limit = int.MaxValue)
        {
            foreach (var declaration in source)
            {
                token.ThrowIfCancellationRequested();
                if (destination.Count >= limit) return;
                var children = destination;
                // Scanner declarations are estimated symbols. Folding regions and blocks
                // can enclose a declaration but are not themselves searchable symbols.
                if (declaration.Target.Kind == "symbol" && Matches(declaration.Label, query) && seen.Add(declaration.Key))
                {
                    var match = declaration.Children.Count == 0 ? declaration : Labelled(declaration, declaration.Label);
                    destination.Add(match);
                    if (query.Length == 0) children = match.Children;
                }
                if (declaration.Children.Count != 0) SelectDeclarations(declaration.Children, query, children, seen, token, limit);
            }
        }

        private static bool Matches(string value, string query) => value.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;

        private static string Category(string? kind, bool workspace) => kind switch
        {
            "solution" when workspace => PompLanguage.Pick("작업 영역", "Workspace"),
            "solution" => PompLanguage.Pick("솔루션", "Solution"),
            "project" => PompLanguage.Pick("프로젝트", "Project"),
            "folder" => PompLanguage.Pick("폴더", "Folder"),
            _ => PompLanguage.Pick("파일", "File")
        };
    }
}
