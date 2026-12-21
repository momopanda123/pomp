using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.LanguageServices;
using Microsoft.VisualStudio.Threading;
using Pomp.Hosting;
using Pomp.Tools;
using Pomp.Ui;
using Pomp.VisualStudio.Composition;
using Task = System.Threading.Tasks.Task;

namespace Pomp.VisualStudio.Editor
{
    /// <summary>One expansion against one immutable workspace snapshot. No navigation, edits or model requests.</summary>
    internal static partial class ScopeRelations
    {
        internal static void SetCapabilities(ScopeItem item, ISymbol symbol) => item.SemanticRelations = Capabilities(symbol);

        internal static async Task<ScopeLoad> FindAsync(IReadOnlyList<ScopeItem> basis, ScopeRelation relation,
            EditorChatSelection chat, IComponentModel components, JoinableTaskFactory jtf, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var services = PompServices.Current ?? throw Unsupported();
            if (!chat.IsSelected(services)) throw new OperationCanceledException();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                await jtf.SwitchToMainThreadAsync(deadline.Token);
                var workspace = components.GetService<VisualStudioWorkspace>();
                var root = await services.Environment.GetWorkspaceRootAsync(deadline.Token).ConfigureAwait(false);
                await TaskScheduler.Default;
                var query = new Query(services, chat, workspace, new PathGuard(root), deadline.Token);
                return await query.RunAsync(basis, relation).WithCancellation(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                throw new TimeoutException(PompLanguage.Pick("조회 시간 초과", "Lookup timed out"));
            }
        }

        private static NotSupportedException Unsupported() => new NotSupportedException(PompLanguage.Pick(
            "지원 안 함", "Unsupported"));
        private static InvalidOperationException Reselect() => new InvalidOperationException(PompLanguage.Pick(
            "대상 확인 불가", "Unresolved target"));
        private static InvalidOperationException TooMany() => new InvalidOperationException(PompLanguage.Pick(
            "조회 한도 초과", "Search limit reached"));

        private sealed partial class Query
        {
            private readonly PompServices services;
            private readonly EditorChatSelection chat;
            private readonly HashSet<DocumentId> verified = new HashSet<DocumentId>();
            private readonly ScopeDeclarations.SymbolIds identities = new ScopeDeclarations.SymbolIds();
            private bool incomplete;
            private readonly Workspace? workspace;
            private readonly Solution? solution;
            private readonly PathGuard guard;
            private readonly CancellationToken token;
            private readonly List<ScopeItem> results = new List<ScopeItem>();
            private readonly Dictionary<string, int> positions = new Dictionary<string, int>(StringComparer.Ordinal);
            private readonly SymbolSet confirmed = new SymbolSet();
            private readonly Dictionary<string, string?> projectsByPath = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            internal Query(PompServices services, EditorChatSelection chat, Workspace? workspace, PathGuard guard, CancellationToken token)
            {
                this.services = services;
                this.chat = chat;
                this.workspace = workspace;
                solution = workspace?.CurrentSolution;
                this.guard = guard;
                this.token = token;
            }

            internal async Task<ScopeLoad> RunAsync(IReadOnlyList<ScopeItem> basis, ScopeRelation relation)
            {
                ScopeItem[]? origins = null;
                for (var index = 0; index < basis.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var item = basis[index];
                    var target = item.Target;
                    if (!guard.TryResolve(target.FullPath, out var path, out _) ||
                        target.ProjectPath != null && !guard.TryResolve(target.ProjectPath, out _, out _)) throw Reselect();
                    if (relation == ScopeRelation.Text)
                    {
                        await TextAsync(item, path).ConfigureAwait(false);
                        continue;
                    }
                    var document = workspace == null || target.Range == null ? null : ScopeDeclarations.RoslynDocument(workspace, path, target.ProjectPath);
                    if (document == null && target.Range != null && solution?.GetDocumentIdsWithFilePath(path).Length > 0) throw Reselect();
                    if (document?.SupportsSemanticModel != true || item.CodeElementKind != null || (item.IsEstimated && item.SemanticRelations == null))
                    {
                        if (relation == ScopeRelation.Tests) await TestsAsync(item, null).ConfigureAwait(false);
                        else await NativeAsync(item, path, relation).ConfigureAwait(false);
                        continue;
                    }
                    if (document.Project.Solution != solution) throw Reselect();
                    var text = await DocumentTextAsync(document, path, required: true).ConfigureAwait(false) ?? throw Reselect();
                    ISymbol selected;
                    try { selected = await ResolveAsync(document, item, text).ConfigureAwait(false); }
                    catch (Exception ex) when (Unavailable(ex) && relation is ScopeRelation.Definition or ScopeRelation.References or ScopeRelation.Tests)
                    {
                        // Only unavailability admits a different provider. An empty result, failed
                        // identity check, timeout or cancellation must not launch another lookup.
                        token.ThrowIfCancellationRequested();
                        if (relation == ScopeRelation.Tests) await TestsAsync(item, null).ConfigureAwait(false);
                        else await NativeAsync(item, path, relation, text).ConfigureAwait(false);
                        continue;
                    }
                    var capabilities = Capabilities(selected);
                    var origin = item.Resolved(SymbolKey(selected, target.ProjectPath), capabilities);
                    if (origin != item) (origins ??= basis.ToArray())[index] = origin;
                    if (!capabilities.Supports(relation))
                    {
                        if (basis.Count == 1) return new ScopeLoad(Array.Empty<ScopeItem>(), Unsupported().Message, origins ?? basis);
                        incomplete = true;
                        continue;
                    }
                    switch (relation)
                    {
                        case ScopeRelation.Definition: await DeclarationsAsync(selected, groupParts: true).ConfigureAwait(false); break;
                        case ScopeRelation.References: await ReferencesAsync(selected, false, item, text).ConfigureAwait(false); break;
                        case ScopeRelation.Implementation: await ImplementationsAsync(selected).ConfigureAwait(false); break;
                        case ScopeRelation.Callers: await CallersAsync(selected).ConfigureAwait(false); break;
                        case ScopeRelation.Callees: await CalleesAsync(selected).ConfigureAwait(false); break;
                        case ScopeRelation.Bases:
                        case ScopeRelation.Derived:
                            await HierarchyAsync((INamedTypeSymbol)selected, relation).ConfigureAwait(false);
                            break;
                        case ScopeRelation.Tests: await TestsAsync(item, selected).ConfigureAwait(false); break;
                        default: throw Unsupported();
                    }
                }
                token.ThrowIfCancellationRequested();
                if (workspace?.CurrentSolution != solution || !chat.IsSelected(services)) throw Reselect();
                return new ScopeLoad(results, incomplete ? PompLanguage.Pick("일부 결과", "Partial results") : null, origins);
            }

            private string SymbolKey(ISymbol symbol, string? project, string? id = null)
            {
                if (symbol is IMethodSymbol { PartialDefinitionPart: { } definition })
                {
                    symbol = definition;
                    id = null;
                }
                var reference = symbol.DeclaringSyntaxReferences.FirstOrDefault();
                if (reference != null) project = solution!.GetDocument(reference.SyntaxTree)?.Project.FilePath ?? project;
                id ??= identities.Get(symbol, token);
                return ScopeItem.SymbolKey(ProjectPath(project), id);
            }

            private bool Accessible(string? file, string? project, out string path)
            {
                token.ThrowIfCancellationRequested();
                if (guard.TryResolve(file, out path, out _) && (string.IsNullOrEmpty(project) || !Path.IsPathRooted(project) || ProjectPath(project) != null)) return true;
                incomplete = true;
                return false;
            }

            private bool Accessible(Document? document, out string path) => Accessible(document?.FilePath, document?.Project.FilePath, out path);

            private async Task<SourceText?> DocumentTextAsync(Document document, string path, bool required = false)
            {
                // Never drop the selected document or rebind a stale snapshot. An inaccessible
                // secondary location, however, must not erase the other verified results.
                if (verified.Contains(document.Id)) return await document.GetTextAsync(token).ConfigureAwait(false);
                var source = required ? await ReadAsync(path).ConfigureAwait(false) : await TryReadAsync(path).ConfigureAwait(false);
                if (source == null) return null;
                var text = await document.GetTextAsync(token).ConfigureAwait(false);
                if (!text.ContentEquals(source)) throw Reselect();
                verified.Add(document.Id);
                return text;
            }

            private static ISymbol Original(ISymbol symbol)
            {
                if (symbol is IAliasSymbol alias) symbol = alias.Target;
                if (symbol is IMethodSymbol method) symbol = method.ReducedFrom ?? method;
                return symbol.OriginalDefinition;
            }

            private static TextSpan Span(SourceText text, WorkRange? range)
            {
                if (range == null || range.StartLine < 0 || range.EndLine < range.StartLine || range.EndLine >= text.Lines.Count
                    || range.StartColumn < 0 || range.EndColumn < 0 || range.StartColumn > text.Lines[range.StartLine].Span.Length
                    || range.EndColumn > text.Lines[range.EndLine].Span.Length) throw Reselect();
                var start = text.Lines[range.StartLine].Start + range.StartColumn;
                var end = text.Lines[range.EndLine].Start + range.EndColumn;
                if (end <= start || (start > 0 && char.IsSurrogatePair(text[start - 1], text[start]))
                    || (end < text.Length && char.IsSurrogatePair(text[end - 1], text[end]))) throw Reselect();
                var span = TextSpan.FromBounds(start, end);
                if (range.Fingerprint != null && range.Fingerprint != WorkRange.Hash(text.ToString(span))) throw Reselect();
                return span;
            }

            private async Task<ISymbol> ResolveAsync(Document document, ScopeItem item, SourceText text)
            {
                var span = Span(text, item.Target.Range);
                var name = item.NameRange == null ? span : Span(text, item.NameRange);
                if (!span.Contains(name)) throw Reselect();
                var model = await document.GetSemanticModelAsync(token).ConfigureAwait(false) ?? throw Unsupported();
                var root = await model.SyntaxTree.GetRootAsync(token).ConfigureAwait(false);
                var symbol = await BindAsync(model, root, span, name, item.Target.Kind == "symbol", solution!.Workspace, token).ConfigureAwait(false)
                    ?? throw Reselect();
                if (item.Target.Range is { SymbolId: string id, SymbolKind: string kind } && kind.StartsWith("roslyn.", StringComparison.Ordinal) &&
                    (!string.Equals(id, identities.Get(symbol, token), StringComparison.Ordinal) ||
                     item.NameRange != null && !symbol.Locations.Any(l => l.SourceTree == root.SyntaxTree && l.SourceSpan == name))) throw Reselect();
                return await SourceAsync(symbol).ConfigureAwait(false);
            }

            private async Task<ISymbol> SourceAsync(ISymbol symbol)
            {
                token.ThrowIfCancellationRequested();
                symbol = Original(symbol);
                if (symbol.DeclaringSyntaxReferences.Length == 0 && symbol.Locations.Any(l => l.IsInMetadata))
                    symbol = await SymbolFinder.FindSourceDefinitionAsync(symbol, solution!, token).ConfigureAwait(false) ?? symbol;
                return symbol;
            }

            private static IEnumerable<ISymbol> Parts(ISymbol symbol, bool implementationOnly = false)
            {
                yield return symbol;
                if (!implementationOnly && symbol is IMethodSymbol method && (method.PartialDefinitionPart ?? method.PartialImplementationPart) is IMethodSymbol other)
                    yield return other;
            }

            private async Task<SyntaxNode> DeclarationAsync(Document document, SyntaxReference reference, ISymbol part)
            {
                var node = await reference.GetSyntaxAsync(token).ConfigureAwait(false);
                // Some providers (notably VB) return a syntax reference to the declaration header.
                if (node.Language != LanguageNames.VisualBasic && part is not ILocalSymbol) return node;
                var model = await document.GetSemanticModelAsync(token).ConfigureAwait(false) ?? throw Unsupported();
                return ScopeDeclarations.WholeDeclaration(model, node, part, token);
            }

            private async Task DeclarationsAsync(ISymbol symbol, bool groupParts = false, bool estimated = false, string? category = null, bool implementationOnly = false)
            {
                symbol = await SourceAsync(symbol).ConfigureAwait(false);
                if (estimated ? confirmed.Contains(symbol) : !confirmed.Add(symbol)) return;
                List<ScopeItem>? parts = groupParts ? new List<ScopeItem>() : null;
                foreach (var part in Parts(symbol, implementationOnly))
                foreach (var reference in part.DeclaringSyntaxReferences)
                {
                    token.ThrowIfCancellationRequested();
                    var document = solution!.GetDocument(reference.SyntaxTree);
                    if (!Accessible(document, out var path) || document == null) { parts = null; continue; }
                    var text = await DocumentTextAsync(document, path).ConfigureAwait(false);
                    if (text == null) { parts = null; continue; }
                    var node = await DeclarationAsync(document, reference, part).ConfigureAwait(false);
                    if (node.Span.IsEmpty) { incomplete = true; parts = null; continue; }
                    var name = part.Locations.FirstOrDefault(l => l.SourceTree == node.SyntaxTree && node.Span.Contains(l.SourceSpan) && !l.SourceSpan.IsEmpty);
                    var item = LocationItem(path, document.Project.FilePath, text, node.Span, ScopeDeclarations.Display(part),
                        category ?? ScopeDeclarations.Category(part) ?? PompLanguage.Pick("선언", "Declaration"), true, estimated);
                    item.Detail = ScopeDeclarations.Qualified(part);
                    if (name != null) item.NameRange = Range(text, name.SourceSpan, part.Name);
                    ScopeDeclarations.SetSymbol(item, part, identities.Get(part, token));
                    if (part is ILocalSymbol or IMethodSymbol)
                        item.ResolvedSymbol = SymbolKey(part, item.Target.ProjectPath, item.Target.Range!.SymbolId);
                    Add(item);
                    parts?.Add(item);
                }
                AddParts(parts);
            }

            private void AddParts(List<ScopeItem>? parts)
            {
                if (parts == null || parts.Count < 2) return;
                var first = parts[0];
                Add(new ScopeItem(first.Target, PompLanguage.Pick("모든 선언 · ", "All declarations · ") + first.Label, first.Category)
                {
                    NameRange = first.NameRange, AllDeclarations = parts.Select(p => p.Target).ToList(),
                    CodeElementKind = first.CodeElementKind, SemanticRelations = first.SemanticRelations, ResolvedSymbol = first.ResolvedSymbol,
                    Detail = string.Join(Environment.NewLine, parts.Select(p => p.Target.Path))
                });
            }

            private async Task ReferencesAsync(ISymbol selected, bool testsOnly, ScopeItem? origin = null, SourceText? source = null)
            {
                IEnumerable<ReferencedSymbol> references;
                try { references = await SymbolFinder.FindReferencesAsync(selected, solution!, token).ConfigureAwait(false); }
                catch (Exception ex) when (origin != null && Unavailable(ex))
                {
                    // Only a declined request permits another provider, never zero hits or a failed result read.
                    token.ThrowIfCancellationRequested();
                    await NativeAsync(origin, origin.Target.FullPath, ScopeRelation.References, source).ConfigureAwait(false);
                    return;
                }
                foreach (var group in references)
                {
                    // Roslyn also cascades to declarations in other projects linking the same physical file.
                    if (OtherProject(selected, group.Definition)) continue;
                    var label = ScopeDeclarations.Qualified(group.Definition);
                    foreach (var hit in group.Locations)
                    {
                        token.ThrowIfCancellationRequested();
                        if (hit.IsCandidateLocation) continue;
                        if (!hit.Location.IsInSource || hit.Location.SourceSpan.IsEmpty) { incomplete = true; continue; }
                        var document = hit.Document;
                        if (!Accessible(document, out var path)) continue;
                        var text = await DocumentTextAsync(document, path).ConfigureAwait(false);
                        if (text == null) continue;
                        if (testsOnly)
                        {
                            var model = await document.GetSemanticModelAsync(token).ConfigureAwait(false);
                            if (model == null) { incomplete = true; continue; }
                            for (var owner = model.GetEnclosingSymbol(hit.Location.SourceSpan.Start, token); owner != null; owner = owner.ContainingSymbol)
                            {
                                if (owner is not IMethodSymbol method || !IsTestMethod(method)) continue;
                                await DeclarationsAsync(method, category: PompLanguage.Pick("테스트 참조", "Test reference")).ConfigureAwait(false);
                                break;
                            }
                        }
                        else
                        {
                            var result = LocationItem(path, document.Project.FilePath, text, hit.Location.SourceSpan, label, PompLanguage.Pick("참조", "Reference"));
                            SetCapabilities(result, group.Definition);
                            Add(result);
                        }
                    }
                }
            }

            private bool OtherProject(ISymbol selected, ISymbol candidate) =>
                !SymbolCompare.Default.Equals(selected, candidate) && selected.Locations.Any(left => left.IsInSource && candidate.Locations.Any(right =>
                    right.IsInSource && left.SourceTree != right.SourceTree && Same(left.SourceTree!.FilePath, right.SourceTree!.FilePath)
                    && left.SourceSpan == right.SourceSpan && solution!.GetDocument(left.SourceTree)?.Project.Id != solution.GetDocument(right.SourceTree)?.Project.Id));

            private async Task ImplementationsAsync(ISymbol selected)
            {
                if (selected is IMethodSymbol method && (method.PartialImplementationPart ?? (method.PartialDefinitionPart != null ? method : null)) is IMethodSymbol implementation)
                {
                    await DeclarationsAsync(implementation, implementationOnly: true).ConfigureAwait(false);
                    return;
                }
                IEnumerable<ISymbol> implementations;
                if (selected is INamedTypeSymbol { TypeKind: TypeKind.Interface } || selected.ContainingType?.TypeKind == TypeKind.Interface)
                    implementations = await SymbolFinder.FindImplementationsAsync(selected, solution!, null, token).ConfigureAwait(false);
                else if (selected is INamedTypeSymbol { TypeKind: TypeKind.Class } type)
                    implementations = await SymbolFinder.FindDerivedClassesAsync(type, solution!, null, token).ConfigureAwait(false);
                else if (selected.IsVirtual || selected.IsAbstract || selected.IsOverride)
                    implementations = await SymbolFinder.FindOverridesAsync(selected, solution!, null, token).ConfigureAwait(false);
                else throw Unsupported();
                foreach (var implementationSymbol in implementations)
                    if (!implementationSymbol.IsAbstract) await DeclarationsAsync(implementationSymbol).ConfigureAwait(false);
            }

            private async Task HierarchyAsync(INamedTypeSymbol type, ScopeRelation relation)
            {
                if (relation == ScopeRelation.Bases)
                {
                    if (type.BaseType != null) await DeclarationsAsync(type.BaseType).ConfigureAwait(false);
                    foreach (var contract in type.Interfaces) await DeclarationsAsync(contract).ConfigureAwait(false);
                    return;
                }
#if VS2017
                // Roslyn 2.10 has no one-level hierarchy API. Verify direct base edges at the provider's reference sites.
                var groups = await SymbolFinder.FindReferencesAsync(type, solution!, token).ConfigureAwait(false);
                foreach (var hit in groups.SelectMany(g => g.Locations))
                {
                    token.ThrowIfCancellationRequested();
                    if (hit.IsCandidateLocation) continue;
                    if (!hit.Location.IsInSource || hit.Location.SourceSpan.IsEmpty) { incomplete = true; continue; }
                    if (!Accessible(hit.Document, out var path)) continue;
                    if (await DocumentTextAsync(hit.Document, path).ConfigureAwait(false) == null) continue;
                    var model = await hit.Document.GetSemanticModelAsync(token).ConfigureAwait(false);
                    if (model == null) { incomplete = true; continue; }
                    var root = await model.SyntaxTree.GetRootAsync(token).ConfigureAwait(false);
                    var derived = root.FindNode(hit.Location.SourceSpan).AncestorsAndSelf().Select(n => ScopeDeclarations.Declared(model, n, token)).OfType<INamedTypeSymbol>().FirstOrDefault();
                    if (derived == null) continue;
                    var bases = SymbolFinder.FindSimilarSymbols(type, model.Compilation, token).ToList();
                    if (bases.Any(b => SymbolCompare.Equals(b, derived.BaseType?.OriginalDefinition) || derived.Interfaces.Any(i => SymbolCompare.Equals(b, i.OriginalDefinition))))
                        await DeclarationsAsync(derived).ConfigureAwait(false);
                }
#else
                if (type.TypeKind == TypeKind.Interface)
                {
                    foreach (var child in await SymbolFinder.FindDerivedInterfacesAsync(type, solution!, false, null, token).ConfigureAwait(false))
                        await DeclarationsAsync(child).ConfigureAwait(false);
                    foreach (var child in await SymbolFinder.FindImplementationsAsync(type, solution!, false, null, token).ConfigureAwait(false))
                        await DeclarationsAsync(child).ConfigureAwait(false);
                }
                else if (type.TypeKind == TypeKind.Class)
                {
                    foreach (var child in await SymbolFinder.FindDerivedClassesAsync(type, solution!, false, null, token).ConfigureAwait(false))
                        await DeclarationsAsync(child).ConfigureAwait(false);
                }
#endif
            }

            private static WorkRange Range(SourceText text, TextSpan span, string label)
            {
                label = ScopeDeclarations.SingleLine(label);
                return ScopeDeclarations.Coordinates(text, span, label.Length == 0 ? $"L{text.Lines.GetLineFromPosition(span.Start).LineNumber + 1}" : label);
            }

            private ComposerPrefillFile FileTarget(string path, string? project) => new ComposerPrefillFile
            {
                FullPath = path, Path = path.Substring(guard.Root.Length).TrimStart('\\', '/').Replace('\\', '/'),
                ProjectPath = ProjectPath(project)
            };

            private string? ProjectPath(string? path)
            {
                if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path)) return null;
                if (!projectsByPath.TryGetValue(path!, out var result))
                    projectsByPath.Add(path!, result = guard.TryResolve(path, out var descriptor, out _) ? descriptor : null);
                return result;
            }

            private ScopeItem LocationItem(string path, string? project, SourceText text, TextSpan span, string label, string category,
                bool declaration = false, bool estimated = false)
            {
                var file = FileTarget(path, project);
                file.Kind = declaration ? "symbol" : "range";
                file.Range = Range(text, span, label);
                return new ScopeItem(file, file.Range.Label, category)
                {
                    IsEstimated = estimated, Detail = $"{file.Path}:{file.Range.StartLine + 1}:{file.Range.StartColumn + 1}" +
                        (file.ProjectPath == null ? "" : " · " + Path.GetFileName(file.ProjectPath))
                };
            }

            private void Add(ScopeItem item)
            {
                token.ThrowIfCancellationRequested();
                var key = item.Key;
                if (positions.TryGetValue(key, out var index))
                {
                    if (results[index].IsEstimated && !item.IsEstimated) results[index] = item;
                    return;
                }
                if (results.Count >= 5000) throw TooMany();
                positions.Add(key, results.Count);
                results.Add(item);
            }
        }
    }
}
