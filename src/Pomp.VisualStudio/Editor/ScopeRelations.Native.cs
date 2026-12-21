using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.LanguageServices;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
using Pomp.Hosting;
using Pomp.Ui;
using Pomp.VisualStudio.Adapters;
using Pomp.VisualStudio.Composition;
using Task = System.Threading.Tasks.Task;

namespace Pomp.VisualStudio.Editor
{
    internal static partial class ScopeRelations
    {
        internal static bool CanSearchText(ScopeItem item) => (item.NameRange ?? item.Target.Range) is { } name &&
            name.StartLine == name.EndLine && name.EndColumn - name.StartColumn is > 0 and <= 512;

        internal static bool Supports(ScopeItem item, ScopeRelation relation, IComponentModel components)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (relation == ScopeRelation.Tests) return true;
            if (relation == ScopeRelation.Text) return CanSearchText(item);
            if (item.SemanticRelations is { } known) return known.Supports(relation);
            if (relation == ScopeRelation.References && (item.CodeElementKind != null || item.IsEstimated))
                return ScopePeekProvider.HasAnchor(item) && HasPeek(item.Target.FullPath, relation, components, item.Target.ProjectPath);
            if (item.CodeElementKind is EnvDTE.vsCMElement kind)
                return relation switch
                {
                    ScopeRelation.Definition => true,
                    ScopeRelation.Implementation => kind == EnvDTE.vsCMElement.vsCMElementInterface,
                    ScopeRelation.Bases => kind is EnvDTE.vsCMElement.vsCMElementClass or EnvDTE.vsCMElement.vsCMElementStruct or EnvDTE.vsCMElement.vsCMElementInterface,
                    ScopeRelation.Derived => kind is EnvDTE.vsCMElement.vsCMElementClass or EnvDTE.vsCMElement.vsCMElementInterface,
                    _ => false
                };

            var symbol = item.Target.Range?.SymbolKind;
            if (item.IsEstimated)
                return relation == ScopeRelation.Definition && item.NameRange != null && HasPeek(item.Target.FullPath, relation, components, item.Target.ProjectPath);
            if (symbol != null && symbol.StartsWith("roslyn.", StringComparison.Ordinal) &&
                !ScopeCapabilities.FromKind(symbol).Supports(relation)) return false;
            if (relation is ScopeRelation.Dependencies or ScopeRelation.Dependents or ScopeRelation.Impact) return false;
            var workspace = components.GetService<VisualStudioWorkspace>();
            if (workspace != null && ScopeDeclarations.RoslynDocument(workspace, item.Target.FullPath, item.Target.ProjectPath)?.SupportsSemanticModel == true)
                return true;
            return ScopePeekProvider.HasAnchor(item) && HasPeek(item.Target.FullPath, relation, components, item.Target.ProjectPath);
        }

        // The menu combines this native capability with a separately bound caret symbol.
        internal static bool Supports(string path, ScopeRelation relation, IComponentModel components)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return HasPeek(path, relation, components, null);
        }

        private static bool HasPeek(string path, ScopeRelation relation, IComponentModel components, string? expectedProject)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (relation is not (ScopeRelation.Definition or ScopeRelation.References) || PompServices.Current is not PompServices services) return false;
            var context = new VsAdapterContext(services.Package, services.JoinableTaskFactory, services.Logger);
            var view = View(context, path);
            if (view == null || !components.DefaultExportProvider.GetExports<IPeekBroker>().Any()) return false;
            var project = OpenProject(context, path);
            return (expectedProject == null || VsAdapterContext.SamePath(expectedProject, project)) &&
                PeekProviders(components, view.TextBuffer, relation, project == null).Any();
        }

        // A solution search for a project item may pick an arbitrary link. Only the open
        // hierarchy identifies the context in which a buffer provider will run.
        private static string? OpenProject(VsAdapterContext context, string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var rdt = context.Rdt;
            if (!rdt.IsMonikerValid(path)) return null;
            rdt.GetDocumentHierarchyItem(rdt.GetDocumentCookie(path), out var hierarchy, out var id);
            if (hierarchy == null || !VsAdapterContext.SamePath(path, HierarchyHelper.GetMkDocument(hierarchy, id)) ||
                SolutionAdapter.IsExcluded(hierarchy, id)) return null;
            var project = HierarchyHelper.GetMkDocument(hierarchy, VSConstants.VSITEMID_ROOT);
            if (VsAdapterContext.IsFilePath(project)) return project;
            project = ScopeDeclarations.ProjectItem(context, path, null, openOnly: true)?.ContainingProject?.FullName;
            return VsAdapterContext.IsFilePath(project) ? project : null;
        }

        private static IWpfTextView? View(VsAdapterContext context, string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (ErrorHandler.Failed(context.TextManager.GetActiveView(0, null, out var native)) || native == null) return null;
            var view = context.EditorAdapters.GetWpfTextView(native);
            return view != null && !view.IsClosed && context.TextDocuments.TryGetTextDocument(view.TextBuffer, out var document)
                && VsAdapterContext.SamePath(path, document.FilePath) ? view : null;
        }

        private static IEnumerable<(string Relationship, Lazy<IPeekableItemSourceProvider, IDictionary<string, object>> Provider)> PeekProviders(
            IComponentModel components, ITextBuffer buffer, ScopeRelation relation, bool standalone)
        {
            foreach (var export in components.DefaultExportProvider.GetExports<IPeekableItemSourceProvider, IDictionary<string, object>>())
            {
                var metadata = export.Metadata;
                if (!metadata.TryGetValue(nameof(IContentTypeMetadata.ContentTypes), out var types) ||
                    !Includes(types, buffer.ContentType.IsOfType)) continue;
                if (standalone && (!metadata.TryGetValue(nameof(SupportsStandaloneFilesAttribute.SupportsStandaloneFiles), out var supported) ||
                    supported is not true)) continue;
                metadata.TryGetValue(nameof(SupportsPeekRelationshipAttribute.SupportedRelationships), out var advertised);
                if (ScopePeekProvider.Relationship(relation, advertised, PredefinedPeekRelationships.Definitions.Name) is { } relationship)
                    yield return (relationship, export);
            }

            static bool Includes(object metadata, Func<string, bool> match) =>
                metadata is string single ? match(single) : metadata is IEnumerable<string> values && values.Any(match);
        }

        private static bool SameName(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

        internal static bool Unavailable(Exception ex) => ex is NotImplementedException or NotSupportedException ||
            ex is COMException com && com.ErrorCode == VSConstants.E_NOTIMPL;

        private sealed partial class Query
        {
            private async Task NativeAsync(ScopeItem item, string path, ScopeRelation relation, SourceText? source = null)
            {
                token.ThrowIfCancellationRequested();
                if (relation is not (ScopeRelation.Definition or ScopeRelation.References or ScopeRelation.Bases or ScopeRelation.Derived or ScopeRelation.Implementation)) throw Unsupported();
                source ??= await ReadAsync(path).ConfigureAwait(false);
                var span = Span(source, item.Target.Range);
                var name = item.NameRange != null ? Span(source, item.NameRange) : span;
                if (!span.Contains(name)) throw Reselect();
                var context = new VsAdapterContext(services.Package, services.JoinableTaskFactory, services.Logger);
                if ((relation == ScopeRelation.References || relation == ScopeRelation.Definition && item.CodeElementKind == null) &&
                    ScopePeekProvider.HasAnchor(item))
                {
                    try { if (await PeekAsync(context, item, path, source, relation).ConfigureAwait(false)) return; }
                    catch (Exception ex) when (Unavailable(ex)) { token.ThrowIfCancellationRequested(); }
                }
                if (relation == ScopeRelation.References) throw Unsupported();

                await context.Jtf.SwitchToMainThreadAsync(token);
                try
                {
                    var projectItem = ScopeDeclarations.ProjectItem(context, path, item.Target.ProjectPath);
                    var children = projectItem?.FileCodeModel?.CodeElements ?? throw Unsupported();
                    var element = await FindElementAsync(children, item.Target, source, name) ?? throw Unsupported();
                    var related = new List<EnvDTE.CodeElement>();
                    var complete = true;
                    if (relation == ScopeRelation.Definition)
                    {
                        related.Add(element);
                        try
                        {
                            var parts = element switch
                            {
                                EnvDTE80.CodeClass2 c => c.Parts,
                                EnvDTE80.CodeStruct2 s => s.Parts,
                                EnvDTE80.CodeInterface2 i => i.Parts,
                                _ => null
                            };
                            if (parts != null) complete = Collect(parts, related);
                        }
                        catch (Exception ex) when (ScopeDeclarations.ProviderError(ex))
                        {
                            token.ThrowIfCancellationRequested();
                            if (!Unavailable(ex)) incomplete = true;
                            complete = false;
                        }
                    }
                    else if (element is EnvDTE.CodeType type)
                    {
                        if (relation == ScopeRelation.Bases)
                        {
                            // Some providers expose only one of the two independent base lists.
                            var bases = Collect(type, relation, related);
                            var interfaces = element is EnvDTE.CodeClass or EnvDTE.CodeStruct
                                ? Collect(type, relation, related, interfaces: true) : bases;
                            if (!bases && !interfaces) throw Unsupported();
                            if (!bases || !interfaces) incomplete = true;
                        }
                        else if (relation == ScopeRelation.Derived || element is EnvDTE.CodeInterface)
                        {
                            if (!Collect(type, relation, related)) throw Unsupported();
                        }
                        else throw Unsupported();
                    }
                    else throw Unsupported();

                    var declarations = complete && relation == ScopeRelation.Definition && related.Count > 1 ? new List<ScopeItem>() : null;
                    foreach (var member in related)
                    {
                        await context.Jtf.SwitchToMainThreadAsync(token);
                        ScopeItem? result;
                        try
                        {
                            var owner = member.ProjectItem;
                            if (owner == null) { declarations = null; incomplete = true; continue; }
                            var file = owner.FileNames[1];
                            var project = owner.ContainingProject?.FullName;
                            await TaskScheduler.Default;
                            if (!Accessible(file, project, out var safe)) { declarations = null; continue; }
                            var text = Same(path, safe) ? source : await ReadAsync(safe).ConfigureAwait(false);
                            var target = FileTarget(safe, project);
                            await context.Jtf.SwitchToMainThreadAsync(token);
                            result = ScopeDeclarations.FromElement(member, target, text);
                        }
                        catch (Exception ex) when (ScopeDeclarations.ProviderError(ex) || ex is UnauthorizedAccessException)
                        {
                            token.ThrowIfCancellationRequested();
                            incomplete = true;
                            declarations = null;
                            continue;
                        }
                        if (result == null) { declarations = null; incomplete = true; continue; }
                        Add(result);
                        if (declarations != null && !declarations.Any(part => part.Key == result.Key)) declarations.Add(result);
                    }
                    AddParts(declarations);
                }
                catch (Exception ex) when (Unavailable(ex))
                {
                    token.ThrowIfCancellationRequested();
                    if (relation == ScopeRelation.Definition && item.CodeElementKind != null && item.NameRange != null &&
                        await PeekAsync(context, item, path, source, relation).ConfigureAwait(false)) return;
                    throw Unsupported();
                }
                finally { await TaskScheduler.Default; }
            }

            // False means unavailable, distinct from a provider that successfully returned zero items.
            private bool Collect(EnvDTE.CodeType type, ScopeRelation relation, List<EnvDTE.CodeElement> related, bool interfaces = false)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                token.ThrowIfCancellationRequested();
                try
                {
                    var elements = interfaces
                        ? type is EnvDTE.CodeClass c ? c.ImplementedInterfaces : ((EnvDTE.CodeStruct)type).ImplementedInterfaces
                        : relation == ScopeRelation.Bases ? type.Bases : type.DerivedTypes;
                    if (elements == null) return false;
                    Collect(elements, related, implementations: relation == ScopeRelation.Implementation);
                }
                catch (Exception ex) when (Unavailable(ex)) { token.ThrowIfCancellationRequested(); return false; }
                catch (Exception ex) when (ScopeDeclarations.ProviderError(ex)) { token.ThrowIfCancellationRequested(); incomplete = true; }
                return true;
            }

            private bool Collect(EnvDTE.CodeElements elements, List<EnvDTE.CodeElement> related, bool implementations = false)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var count = elements.Count;
                var complete = true;
                for (int i = 1; i <= count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var member = elements.Item(i);
                        if (member == null) { incomplete = true; complete = false; continue; }
                        if (!implementations || member is EnvDTE.CodeClass or EnvDTE.CodeStruct) related.Add(member);
                    }
                    catch (Exception ex) when (!Unavailable(ex) && ScopeDeclarations.ProviderError(ex)) { incomplete = true; complete = false; }
                }
                return complete;
            }

            // A declaration name (or an exact declaration range) can identify a CodeModel element.
            // A word *inside* a declaration is not evidence that the declaration defines it.
            private async Task<EnvDTE.CodeElement?> FindElementAsync(EnvDTE.CodeElements elements, ComposerPrefillFile file, SourceText source, TextSpan name)
            {
                await services.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                var line = source.Lines.GetLineFromPosition(name.Start).LineNumber + 1;
                var key = ScopeItem.Identity(file);
                var pending = new Stack<EnvDTE.CodeElements>();
                pending.Push(elements);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                while (pending.Count != 0)
                {
                    var children = pending.Pop();
                    int count;
                    try { count = children.Count; }
                    catch (Exception ex) when (ScopeDeclarations.ProviderError(ex)) { incomplete = true; continue; }
                    for (int i = 1; i <= count; i++)
                    {
                        if (i % 64 == 0) await Task.Yield();
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            var element = children.Item(i);
                            if (element == null) { incomplete = true; continue; }
                            if (element.ProjectItem is EnvDTE.ProjectItem owner && !Same(owner.FileNames[1], file.FullPath)) continue;
                            if (element.StartPoint.Line > line || element.EndPoint.Line < line) continue;
                            var candidate = ScopeDeclarations.FromElement(element, file, source);
                            if (candidate == null) { incomplete = true; continue; }
                            if (!seen.Add(candidate.Key)) continue;
                            if (candidate.Key == key || (file.Range?.SymbolId == null &&
                                ((candidate.NameRange != null && Span(source, candidate.NameRange) == name) ||
                                 (file.Kind == "symbol" && Span(source, candidate.Target.Range) == name)))) return element;
                            if (element.Children is EnvDTE.CodeElements nested) pending.Push(nested);
                        }
                        catch (Exception ex) when (ScopeDeclarations.ProviderError(ex)) { incomplete = true; }
                    }
                }
                return null;
            }

            // Use a non-started session only as the provider's positioning context. Never call Start, Trigger or Navigate.
            private async Task<bool> PeekAsync(VsAdapterContext context, ScopeItem item, string path, SourceText sourceText, ScopeRelation relation)
            {
                await context.Jtf.SwitchToMainThreadAsync(token);
                var view = View(context, path);
                if (view == null) return false;
                var project = OpenProject(context, path);
                if (item.Target.ProjectPath != null && !VsAdapterContext.SamePath(project, item.Target.ProjectPath)) return false;
                var snapshot = view.TextSnapshot;
                await TaskScheduler.Default;
                if (!ScopeDeclarations.SameText(snapshot, sourceText.ToString(), token) ||
                    !ScopeSpan.TryLocate(snapshot, item.NameRange ?? item.Target.Range!, out var name)) throw Reselect();
                await context.Jtf.SwitchToMainThreadAsync(token);
                VerifyPeekOrigin(context, path, project, view, snapshot);
                if (item.NameRange == null)
                {
                    var navigator = context.ComponentModel.GetService<ITextStructureNavigatorSelectorService>().GetTextStructureNavigator(view.TextBuffer);
                    var word = navigator.GetExtentOfWord(name.Start);
                    if (!word.IsSignificant || word.Span != name) return false;
                }
                var broker = context.ComponentModel.GetService<IPeekBroker>();
                if (broker == null || broker.IsPeekSessionActive(view)) return false;
                var sessions = new Dictionary<string, IPeekSession>(StringComparer.OrdinalIgnoreCase);
                var sources = new List<IPeekableItemSource>();
                var batches = new List<PeekResults>();
                try
                {
                    var queries = new List<(string Relationship, IPeekResultSource Source)>();
                    Exception? failure = null;
                    foreach (var (relationship, export) in PeekProviders(context.ComponentModel, view.TextBuffer, relation, project == null))
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            if (!sessions.TryGetValue(relationship, out var session))
                            {
                                session = broker.CreatePeekSession(view, snapshot.CreateTrackingPoint(name.Start.Position, PointTrackingMode.Positive), relationship);
                                if (session == null) continue;
                                sessions.Add(relationship, session);
                            }
                            var source = export.Value.TryCreatePeekableItemSource(view.TextBuffer);
                            if (source == null) continue;
                            sources.Add(source);
                            var items = new List<IPeekableItem>();
                            source.AugmentPeekSession(session, items);
                            foreach (var candidate in items)
                            {
                                token.ThrowIfCancellationRequested();
                                var supported = candidate.Relationships.FirstOrDefault(r => SameName(r.Name, relationship));
                                if (supported != null && candidate.GetOrCreateResultSource(supported.Name) is { } query)
                                    queries.Add((supported.Name, query));
                            }
                        }
                        catch (Exception ex) when (Unavailable(ex)) { token.ThrowIfCancellationRequested(); }
                        catch (Exception ex) when (ScopeDeclarations.ProviderError(ex)) { token.ThrowIfCancellationRequested(); failure = ex; }
                    }
                    await TaskScheduler.Default;
                    var found = new List<IDocumentPeekResult>();
                    bool completed = false;
                    foreach (var (relationship, query) in queries)
                    {
                        token.ThrowIfCancellationRequested();
                        var batch = new PeekResults(token);
                        batches.Add(batch);
                        try
                        {
                            query.FindResults(relationship, batch, token, batch);
                            if (batch.Count == 0) completed = true;
                        }
                        catch (Exception ex) when (Unavailable(ex) && batch.Count == 0) { token.ThrowIfCancellationRequested(); continue; }
                        catch (Exception ex) when (ScopeDeclarations.ProviderError(ex)) { token.ThrowIfCancellationRequested(); failure = ex; }
                        var before = found.Count;
                        found.AddRange(batch.OfType<IDocumentPeekResult>());
                        if (found.Count - before != batch.Count) incomplete = true;
                    }
                    // An actual empty result is authoritative. No applicable request
                    // or only non-document results means there is no usable location provider.
                    token.ThrowIfCancellationRequested();
                    if (!completed && found.Count == 0)
                    {
                        if (failure != null) throw failure;
                        return false;
                    }
                    if (failure != null) incomplete = true;
                    if (relation == ScopeRelation.References)
                    {
                        await PeekReferencesAsync(context, found, item, path, project, sourceText).ConfigureAwait(false);
                        await context.Jtf.SwitchToMainThreadAsync(token);
                        VerifyPeekOrigin(context, path, project, view, snapshot);
                        return true;
                    }
                    var outlines = new Dictionary<string, IReadOnlyList<ScopeItem>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var result in found)
                    {
                        await context.Jtf.SwitchToMainThreadAsync(token);
                        var file = result.FilePath;
                        var definition = Coordinates(result.Span);
                        var identifier = Coordinates(result.IdentifyingSpan);
                        var label = result.DisplayInfo.Label;
                        await TaskScheduler.Default;
                        if (!guard.TryResolve(file, out var safe, out _) || (definition ?? identifier) is not WorkRange range)
                        {
                            incomplete = true;
                            continue;
                        }
                        var text = await TryReadAsync(safe).ConfigureAwait(false);
                        if (text == null) continue;
                        var extent = Span(text, range);
                        var nameSpan = identifier == null ? default : Span(text, identifier);
                        if (identifier != null && !extent.Contains(nameSpan)) throw Reselect();
                        var owner = Same(path, safe) ? item.Target.ProjectPath : null;
                        if (owner == null && solution?.GetDocumentIdsWithFilePath(safe).Length > 1) { incomplete = true; continue; }
                        if (!outlines.TryGetValue(safe, out var outline))
                        {
                            var fileTarget = FileTarget(safe, owner);
                            await context.Jtf.SwitchToMainThreadAsync(token);
                            if (!chat.IsSelected(services)) throw new OperationCanceledException();
                            outline = await ScopeDeclarations.FileAsync(fileTarget, context.ComponentModel, context.Jtf, token, chat).ConfigureAwait(false);
                            await TaskScheduler.Default;
                            outlines.Add(safe, outline);
                        }
                        var category = PompLanguage.Pick("정의", "Definition");
                        var declaration = PeekDeclaration(outline, definition, identifier);
                        if (declaration != null)
                        {
                            Span(text, declaration.Target.Range);
                            Add(new ScopeItem(declaration.Target, declaration.Label, category)
                            {
                                NameRange = declaration.NameRange, Detail = declaration.Detail,
                                SemanticRelations = declaration.SemanticRelations, CodeElementKind = declaration.CodeElementKind
                            });
                            continue;
                        }
                        var scope = LocationItem(safe, owner, text, extent, label, category, declaration: definition != null && nameSpan != extent);
                        if (identifier != null)
                        {
                            scope.NameRange = Range(text, nameSpan, label);
                            if (scope.Target.Kind == "symbol" && identifier.StartLine == identifier.EndLine)
                            {
                                var target = scope.Target.Range!;
                                target.NameLine = identifier.StartLine;
                                target.NameColumn = identifier.StartColumn;
                                target.NameLength = nameSpan.Length;
                            }
                        }
                        Add(scope);
                    }
                    await context.Jtf.SwitchToMainThreadAsync(token);
                    VerifyPeekOrigin(context, path, project, view, snapshot);
                    return true;
                }
                finally
                {
                    await context.Jtf.SwitchToMainThreadAsync();
                    foreach (var batch in batches)
                        foreach (var result in batch) result.Dispose();
                    foreach (var source in sources) source.Dispose();
                    foreach (var session in sessions.Values) session.Dismiss();
                    await TaskScheduler.Default;
                }

            }

            private void VerifyPeekOrigin(VsAdapterContext context, string path, string? project, IWpfTextView view, ITextSnapshot snapshot)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                token.ThrowIfCancellationRequested();
                if (!chat.IsSelected(services)) throw new OperationCanceledException();
                if (!context.IsCurrentWorkspaceRoot(guard.Root) || view.IsClosed || view.TextSnapshot != snapshot ||
                    view.TextBuffer.CurrentSnapshot != snapshot || View(context, path) != view || !Same(OpenProject(context, path), project))
                    throw Reselect();
            }

            private async Task PeekReferencesAsync(VsAdapterContext context, List<IDocumentPeekResult> hits, ScopeItem origin,
                string path, string? project, SourceText source)
            {
                if (hits.Count == 0) return;
                var category = PompLanguage.Pick("참조", "Reference");
                await context.Jtf.SwitchToMainThreadAsync(token);
                var files = new Dictionary<string, List<IDocumentPeekResult>>(StringComparer.OrdinalIgnoreCase);
                var observed = new List<(string Path, ITextSnapshot? Snapshot, DateTime? Modified)>();
                foreach (var hit in hits)
                {
                    token.ThrowIfCancellationRequested();
                    var file = hit.FilePath;
                    if (!VsAdapterContext.IsFilePath(file)) { incomplete = true; continue; }
                    if (!files.TryGetValue(file, out var group)) files.Add(file, group = new List<IDocumentPeekResult>());
                    group.Add(hit);
                }
                await TaskScheduler.Default;
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    if (!guard.TryResolve(file.Key, out var safe, out _)) { incomplete = true; continue; }
                    var self = Same(path, safe);
                    var owner = self ? origin.Target.ProjectPath ?? project : null;
                    if (owner == null && solution != null)
                    {
                        var documents = solution.GetDocumentIdsWithFilePath(safe);
                        // A result names a document, not a project. Never pick one of several links.
                        if (documents.Length > 1) { incomplete = true; continue; }
                        if (documents.Length == 1) owner = solution.GetDocument(documents[0])?.Project.FilePath;
                    }
                    if (owner != null && ProjectPath(owner) == null) { incomplete = true; continue; }
                    await context.Jtf.SwitchToMainThreadAsync(token);
                    var snapshot = DocumentTable.TryGetTextBuffer(context, safe)?.CurrentSnapshot;
                    var usages = new List<(WorkRange Token, string Label)>(file.Value.Count);
                    foreach (var hit in file.Value)
                    {
                        token.ThrowIfCancellationRequested();
                        var span = hit.Span;
                        var identifier = hit.IdentifyingSpan;
                        if (identifier == null || !VsAdapterContext.SamePath(identifier.FilePath, safe) ||
                            identifier.Document is { } document && document.TextBuffer.CurrentSnapshot != snapshot ||
                            span != null && !VsAdapterContext.SamePath(span.FilePath, safe))
                        {
                            incomplete = true;
                            continue;
                        }
                        var location = Coordinates(span);
                        var name = Coordinates(identifier);
                        if (self && origin.Target.Kind == "symbol" && Equal(origin.NameRange, name)) continue;
                        if (span != null && location == null || ScopePeekProvider.Usage(location, name) is not { } usage)
                        {
                            incomplete = true;
                            continue;
                        }
                        usages.Add((usage, hit.DisplayInfo.Label));
                    }
                    await TaskScheduler.Default;
                    if (usages.Count == 0) continue;
                    DateTime? modified = null;
                    if (!self && snapshot == null)
                    {
                        try { modified = File.GetLastWriteTimeUtc(safe); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { incomplete = true; continue; }
                    }
                    var text = self ? source : await TryReadAsync(safe).ConfigureAwait(false);
                    if (text == null) continue;
                    if (!self)
                    {
                        if (snapshot != null && !ScopeDeclarations.SameText(snapshot, text.ToString(), token)) throw Reselect();
                        observed.Add((safe, snapshot, modified));
                    }
                    foreach (var usage in usages)
                    {
                        token.ThrowIfCancellationRequested();
                        Add(LocationItem(safe, owner, text, Span(text, usage.Token), usage.Label, category));
                    }
                }
                // A later provider file may take time to read. Check the entire batch before publishing it.
                foreach (var file in observed)
                {
                    token.ThrowIfCancellationRequested();
                    if (file.Modified.HasValue && File.GetLastWriteTimeUtc(file.Path) != file.Modified.Value) throw Reselect();
                }
                await context.Jtf.SwitchToMainThreadAsync(token);
                foreach (var file in observed)
                {
                    token.ThrowIfCancellationRequested();
                    if (DocumentTable.TryGetTextBuffer(context, file.Path)?.CurrentSnapshot != file.Snapshot) throw Reselect();
                }
            }

            private ScopeItem? PeekDeclaration(IReadOnlyList<ScopeItem> outline, WorkRange? extent, WorkRange? name)
            {
                ScopeItem? match = null;
                Visit(outline);
                return match;

                void Visit(IReadOnlyList<ScopeItem> entries)
                {
                    foreach (var entry in entries)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!entry.IsEstimated && entry.Target.Kind == "symbol" &&
                            (Equal(entry.NameRange, name) || Equal(entry.Target.Range, extent)))
                        {
                            if (match != null && match.Key != entry.Key) throw Reselect();
                            match = entry;
                        }
                        if (entry.Children.Count != 0) Visit(entry.Children);
                    }
                }
            }

            private static bool Equal(WorkRange? left, WorkRange? right) => left != null && right != null &&
                left.StartLine == right.StartLine && left.StartColumn == right.StartColumn &&
                left.EndLine == right.EndLine && left.EndColumn == right.EndColumn;

            private static WorkRange? Coordinates(IPersistentSpan? span)
            {
                if (span == null || !span.TryGetStartLineIndex(out var first, out var start) || !span.TryGetEndLineIndex(out var last, out var end)
                    || first == last && start == end) return null;
                return new WorkRange { StartLine = first, StartColumn = start, EndLine = last, EndColumn = end };
            }

            private sealed class PeekResults : List<IPeekResult>, IPeekResultCollection, IFindPeekResultsCallback
            {
                private readonly CancellationToken token;
                internal PeekResults(CancellationToken token) { this.token = token; }
                public void ReportProgress(int percentProgress) => token.ThrowIfCancellationRequested();
                public void ReportFailure(Exception failure) => throw new InvalidOperationException(PompLanguage.Pick(
                    "관련 코드 제공자 오류: ", "Related code provider failed: ") + failure.Message, failure);
                public void Move(int oldIndex, int newIndex)
                {
                    var result = this[oldIndex];
                    RemoveAt(oldIndex);
                    Insert(newIndex, result);
                }
            }
        }
    }
}
