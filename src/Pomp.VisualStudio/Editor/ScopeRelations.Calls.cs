using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;

namespace Pomp.VisualStudio.Editor
{
    internal static partial class ScopeRelations
    {
        private sealed partial class Query
        {
            private async Task CallersAsync(ISymbol selected)
            {
                // Roslyn indexes uses against the property/event, not necessarily its accessor.
                var search = AssociatedMember(selected);
                var accessor = ReferenceEquals(search, selected) ? (MethodKind?)null : ((IMethodSymbol)selected).MethodKind;
                foreach (var caller in await SymbolFinder.FindCallersAsync(search, solution!, token).ConfigureAwait(false))
                {
                    token.ThrowIfCancellationRequested();
                    var target = Original(AssociatedMember(caller.CalledSymbol));
                    if ((!caller.IsDirect && !SymbolCompare.Default.Equals(target, search)) || OtherProject(search, target)) continue;
                    foreach (var site in caller.Locations)
                    {
                        token.ThrowIfCancellationRequested();
                        if (site.SourceTree == null || site.SourceSpan.IsEmpty && target is not IPropertySymbol { IsIndexer: true })
                        { incomplete = true; continue; }
                        var document = solution!.GetDocument(site.SourceTree);
                        if (!Accessible(document, out var path) || document == null) continue;
                        if (await DocumentTextAsync(document, path).ConfigureAwait(false) == null) continue;
                        var model = await document.GetSemanticModelAsync(token).ConfigureAwait(false);
                        if (model == null) { incomplete = true; continue; }
                        var root = await site.SourceTree.GetRootAsync(token).ConfigureAwait(false);
                        var called = CalledAt(model, root, site.SourceSpan, accessor, token);
                        if (called == null) continue;
                        var bound = Original(called);
                        if (!SymbolCompare.Default.Equals(target, bound) &&
                            !SymbolFinder.FindSimilarSymbols(target, model.Compilation, token).Any(s => SymbolCompare.Default.Equals(s, bound))) continue;
                        // Prefer the innermost executable owner (including local functions and lambdas).
                        var owner = model.GetEnclosingSymbol(site.SourceSpan.Start, token);
                        if (owner is not (IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol)) owner = caller.CallingSymbol;
                        if (!SymbolCompare.Default.Equals(Original(owner), accessor.HasValue ? selected : bound)) await DeclarationsAsync(owner).ConfigureAwait(false);
                    }
                }
            }

            private async Task CalleesAsync(ISymbol selected)
            {
                var walker = new Calls(selected, token);
                foreach (var part in Parts(selected))
                foreach (var reference in part.DeclaringSyntaxReferences)
                {
                    var document = solution!.GetDocument(reference.SyntaxTree);
                    if (!Accessible(document, out var path) || document == null) continue;
                    if (await DocumentTextAsync(document, path).ConfigureAwait(false) == null) continue;
                    var model = await document.GetSemanticModelAsync(token).ConfigureAwait(false);
                    if (model == null) { incomplete = true; continue; }
                    var declaration = await DeclarationAsync(document, reference, part).ConfigureAwait(false);
                    walker.VisitDeclaration(model, declaration);
                }
                foreach (var target in walker.Targets) await DeclarationsAsync(target).ConfigureAwait(false);
            }

            private sealed class Calls : OperationWalker
            {
                private readonly ISymbol selected;
                private readonly CancellationToken token;
                private readonly SymbolSet seen = new SymbolSet();
                internal readonly List<ISymbol> Targets = new List<ISymbol>();

                internal Calls(ISymbol selected, CancellationToken token)
                {
                    this.selected = selected;
                    this.token = token;
                }

                internal void VisitDeclaration(SemanticModel model, SyntaxNode node)
                {
                    token.ThrowIfCancellationRequested();
                    if (node.GetType().Name == "AttributeListSyntax") return;
                    // On older Roslyn versions only individual bodies/initializers have an operation root.
                    var operation = model.GetOperation(node, token);
                    if (operation != null) Visit(operation);
                    else foreach (var child in node.ChildNodes()) VisitDeclaration(model, child);
                }

                public override void Visit(IOperation? operation)
                {
                    token.ThrowIfCancellationRequested();
                    if (operation == null || operation is INameOfOperation
                        || (operation is IAnonymousFunctionOperation lambda && !SymbolCompare.Default.Equals(lambda.Symbol, selected))
                        || (operation is ILocalFunctionOperation local && !SymbolCompare.Default.Equals(local.Symbol, selected))) return;
                    if (Called(operation) is ISymbol called)
                    {
                        var target = Original(called);
                        if (!SymbolCompare.Default.Equals(target, selected) && seen.Add(target)) Targets.Add(target);
                    }
                    base.Visit(operation);
                }
            }
        }
    }
}
