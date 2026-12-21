using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Pomp.VisualStudio.Editor
{
    internal static partial class ScopeDeclarations
    {
        internal static ISymbol? Declared(SemanticModel model, SyntaxNode node, CancellationToken token)
        {
            try { return model.GetDeclaredSymbol(node, token); }
            catch (ArgumentException) { return null; } // Some language services reject non-declaration syntax.
        }
    }

    internal static partial class ScopeRelations
    {
        private static ScopeCapabilities Capabilities(ISymbol symbol)
        {
            var type = symbol as INamedTypeSymbol;
            bool bases = type != null && !type.IsStatic && type.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Interface;
            bool derived = bases && !type!.IsSealed && type.TypeKind != TypeKind.Struct;
            bool callable = symbol is IMethodSymbol or IEventSymbol or IPropertySymbol;
            bool implementation = derived || (callable && !symbol.IsSealed && symbol.ContainingType?.IsSealed != true &&
                (symbol.ContainingType?.TypeKind == TypeKind.Interface || symbol.IsAbstract || symbol.IsVirtual || symbol.IsOverride)) ||
                symbol is IMethodSymbol method && (method.PartialDefinitionPart ?? method.PartialImplementationPart) != null;
            bool callers = callable && symbol is not IMethodSymbol { MethodKind: MethodKind.AnonymousFunction };
            bool callees = !symbol.IsAbstract && symbol.DeclaringSyntaxReferences.Length > 0 &&
                (callable || symbol is IFieldSymbol { IsConst: false } or ILocalSymbol { IsConst: false });
            return new ScopeCapabilities(implementation, callers, callees, bases, derived);
        }

        // A reference (notably nameof, a doc comment or a method group) need not be a call.
        // Use the same bound operations for both directions. Dynamic calls have no known target.
        private static ISymbol? Called(IOperation operation) => operation switch
        {
            IInvocationOperation invocation => invocation.TargetMethod,
            IObjectCreationOperation creation => creation.Constructor,
            IBinaryOperation binary => binary.OperatorMethod,
            IUnaryOperation unary => unary.OperatorMethod,
            IConversionOperation conversion => conversion.OperatorMethod,
            IIncrementOrDecrementOperation increment => increment.OperatorMethod,
            ICompoundAssignmentOperation assignment => assignment.OperatorMethod,
            IPropertyReferenceOperation property => property.Property,
            IEventAssignmentOperation { EventReference: IEventReferenceOperation reference } => reference.Event,
            IRaiseEventOperation raise => raise.EventReference.Event,
            _ => null
        };

        internal static ISymbol AssociatedMember(ISymbol symbol) =>
            symbol is IMethodSymbol { AssociatedSymbol: IPropertySymbol or IEventSymbol } accessor ? accessor.AssociatedSymbol : symbol;

        internal static ISymbol? CalledAt(SemanticModel model, SyntaxNode root, TextSpan site, MethodKind? accessor, CancellationToken token)
        {
            // Indexers can be reported as a zero-width reference at the opening bracket.
            // ArgumentSyntax can share its exact span with a property (including tuple targets).
            var syntax = site.IsEmpty ? root.FindToken(site.Start).Parent : root.FindNode(site, getInnermostNodeForTie: true);
            for (var node = syntax; node != null; node = node.Parent)
            {
                var operation = model.GetOperation(node, token);
                if (operation == null) continue;
                if (operation is IMethodReferenceOperation or INameOfOperation) return null;
                if (operation is IEventReferenceOperation && operation.Parent is IEventAssignmentOperation or IRaiseEventOperation)
                    operation = operation.Parent;
                var called = Called(operation);
                if (called == null) continue;
                for (var parent = operation.Parent; parent != null; parent = parent.Parent)
                    if (parent is INameOfOperation) return null;
                return !accessor.HasValue || InvokesAccessor(operation, accessor.Value) ? called : null;
            }
            return null;
        }

        private static bool InvokesAccessor(IOperation operation, MethodKind accessor)
        {
            if (operation is IEventAssignmentOperation assignment)
                return accessor == (assignment.Adds ? MethodKind.EventAdd : MethodKind.EventRemove);
            if (operation is IRaiseEventOperation) return accessor == MethodKind.EventRaise;
            if (operation is not IPropertyReferenceOperation property) return false;
            var getter = accessor == MethodKind.PropertyGet;
            // A write through a ref return still invokes only the getter. Never walk through
            // a receiver/index argument: in a.P.Q = value only Q is an assignment target.
            if (property.Property.ReturnsByRef || property.Property.ReturnsByRefReadonly) return getter;
            while (operation.Parent is ITupleOperation or IParenthesizedOperation) operation = operation.Parent;
            if (operation.Parent is IIncrementOrDecrementOperation) return true;
            if (operation.Parent is IAssignmentOperation write && write.Target == operation)
                return !getter || write is not (ISimpleAssignmentOperation or IDeconstructionAssignmentOperation);
            return getter;
        }

        // Shared with execution. Bind only the selected syntax, never an enclosing declaration or the
        // first identifier of a larger selection. Source lookup and identity validation belong to execution.
        private static async Task<ISymbol?> BindAsync(SemanticModel model, SyntaxNode root, TextSpan span, TextSpan name,
            bool declaration, Workspace workspace, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (name.IsEmpty || !root.FullSpan.Contains(span) || !span.Contains(name)) return null;
            var node = root.FindNode(span, getInnermostNodeForTie: true);
            ISymbol? symbol = null;
            if (node.Span == span)
            {
                symbol = ScopeDeclarations.Declared(model, node, token);
                if (symbol == null && model.GetOperation(node, token) is IOperation operation)
                    symbol = operation switch
                    {
                        IAnonymousFunctionOperation lambda => lambda.Symbol,
                        IVariableDeclarationGroupOperation group when group.Declarations.Length == 1 &&
                            group.Declarations[0].Declarators.Length == 1 => group.Declarations[0].Declarators[0].Symbol,
                        _ => Called(operation)
                    };
            }
            if (symbol == null)
            {
                var word = root.FindToken(name.Start);
                if (word.Parent == null || !word.Span.Contains(name)) return null;
                var declared = ScopeDeclarations.Declared(model, word.Parent, token);
                if (declared != null && declared.Locations.Any(l => l.SourceTree == root.SyntaxTree && l.SourceSpan.OverlapsWith(name)))
                    symbol = declared;
                else
                {
                    var info = model.GetSymbolInfo(word.Parent, token);
                    if (info.CandidateReason != CandidateReason.None) return null;
                    symbol = info.Symbol ?? await SymbolFinder.FindSymbolAtPositionAsync(model, name.Start, workspace, token).ConfigureAwait(false);
                    if (symbol == null || declaration && !symbol.Locations.Any(l => l.SourceTree == root.SyntaxTree && l.SourceSpan.OverlapsWith(name)))
                        return null;
                }
            }
            return symbol is IErrorTypeSymbol ? null : symbol;
        }

        internal static async Task<ScopeCapabilities?[]> MenuSymbolsAsync(Document document, IReadOnlyList<TextSpan> spans, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var model = await document.GetSemanticModelAsync(token).ConfigureAwait(false) ?? throw new NotSupportedException();
            var root = await model.SyntaxTree.GetRootAsync(token).ConfigureAwait(false);
            var result = new ScopeCapabilities?[spans.Count];
            for (int i = 0; i < spans.Count; i++)
            {
                var symbol = await BindAsync(model, root, spans[i], spans[i], false, document.Project.Solution.Workspace, token).ConfigureAwait(false);
                if (symbol is IAliasSymbol alias) symbol = alias.Target;
                if (symbol is IMethodSymbol method) symbol = method.ReducedFrom ?? method;
                if (symbol != null && symbol is not IErrorTypeSymbol) result[i] = Capabilities(symbol.OriginalDefinition);
            }
            token.ThrowIfCancellationRequested();
            return result;
        }

        private static readonly ScopeRelation[] EditorOrder =
        {
            ScopeRelation.Definition, ScopeRelation.References, ScopeRelation.Implementation,
            ScopeRelation.Callers, ScopeRelation.Callees, ScopeRelation.Bases, ScopeRelation.Derived,
            ScopeRelation.Tests, ScopeRelation.Text, ScopeRelation.Impact
        };

        internal static ScopeRelation[] MenuOptions(IReadOnlyList<ScopeCapabilities?> symbols, bool text,
            bool nativeDefinition = false, bool nativeReferences = false, bool testNames = false)
        {
            bool Supported(ScopeRelation relation)
            {
                if (relation == ScopeRelation.Impact) return true;
                if (relation == ScopeRelation.Text) return text;
                if (relation == ScopeRelation.Definition && nativeDefinition ||
                    relation == ScopeRelation.References && nativeReferences ||
                    relation == ScopeRelation.Tests && testNames) return true;
                for (int i = 0; i < symbols.Count; i++)
                    if (symbols[i]?.Supports(relation) != true) return false;
                return symbols.Count != 0;
            }
            return EditorOrder.Where(Supported).ToArray();
        }
    }
}
