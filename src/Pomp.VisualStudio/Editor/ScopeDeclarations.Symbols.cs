using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using Pomp.Tools;
using Pomp.Ui;
using static Pomp.Hosting.PompLanguage;
#if !VS2017 && !VS2019 && !VS2022
using SymbolCompare = Microsoft.CodeAnalysis.SymbolEqualityComparer;
#endif

namespace Pomp.VisualStudio.Editor
{
    internal static partial class ScopeDeclarations
    {
        // Keep offsets until projection. A structure tag supplies a range, not a declaration.
        internal sealed class Entry
        {
            internal Entry(TextSpan span, string label, string category, bool member = false, bool? automatic = null)
            {
                Span = span; Label = label; Category = category; Member = member; Automatic = automatic ?? member;
            }
            internal readonly TextSpan Span;
            internal readonly string Label;
            internal readonly string Category;
            internal readonly bool Member;
            internal bool Automatic;
            internal TextSpan Name;
            internal string? Detail;
            internal bool Estimated;
            internal bool Range;
            internal bool Structure;
            internal bool Incomplete;
            internal string? Identity;
            internal string? BodyHash;
            internal string? Kind;
            internal ISymbol? Symbol { get; set; }
            internal SemanticModel? Model { get; set; }
            internal EnvDTE.vsCMElement? CodeElementKind { get; set; }
        }

        internal static Entry? Innermost(SourceText source, IEnumerable<Entry> entries, int position, bool membersOnly = false)
        {
            Entry? best = null;
            bool Block(Entry e) => e.Range && !e.Structure && e.Symbol == null;
            foreach (var entry in entries)
            {
                if ((membersOnly && !entry.Automatic) || !Around(source, entry.Span, position)) continue;
                if (best == null || (Block(best) && !Block(entry)) || (Block(entry) == Block(best) &&
                    (entry.Span.Length < best.Span.Length || (entry.Span == best.Span && !entry.Range && best.Range)))) best = entry;
            }
            return best;
        }

        internal static bool IsOnHeader(SourceText source, TextSpan span, TextSpan name, int position)
        {
            if (position < 0 || position > source.Length || !Around(source, span, position)) return false;
            var caretLine = source.Lines.GetLineFromPosition(position).LineNumber;
            var startLine = source.Lines.GetLineFromPosition(span.Start).LineNumber;
            if (!name.IsEmpty && span.Contains(name))
            {
                var nameEndLine = source.Lines.GetLineFromPosition(name.End).LineNumber;
                return caretLine >= startLine && caretLine <= nameEndLine;
            }
            return caretLine == startLine;
        }

        internal static Entry? AutomaticRoslyn(SyntaxNode root, SemanticModel model, SourceText source, int position, CancellationToken token)
        {
            var point = TokenAt(root, position);
            var nodes = point.Parent?.AncestorsAndSelf();
            if (nodes == null) return null;
            foreach (var node in nodes)
            {
                token.ThrowIfCancellationRequested();
                if (node.Span.IsEmpty || !Around(source, node.Span, position)) continue;
                var symbol = Declared(model, node, token);
                if (node.Language == LanguageNames.CSharp && symbol is ILocalSymbol &&
                    model.GetOperation(node, token) is IForEachLoopOperation loop)
                {
                    foreach (var local in loop.Locals)
                    {
                        if (local.IsImplicitlyDeclared || Category(local) is not string localCategory) continue;
                        var variable = Declaration(local, node, localCategory, identifierOnly: true, automatic: true);
                        if (!variable.Span.IsEmpty && Around(source, variable.Span, position)) return variable;
                    }
                    continue;
                }
                if (symbol == null)
                {
                    if (model.GetOperation(node, token) is IVariableDeclarationGroupOperation group &&
                        group.Declarations.Length == 1 && group.Declarations[0].Declarators.Length == 1)
                    {
                        var local = group.Declarations[0].Declarators[0].Symbol;
                        if (!local.IsImplicitlyDeclared && Category(local) is string localCategory)
                            return Declaration(local, node, localCategory, automatic: true);
                    }
                    if (SingleFieldOrEvent(model, node, token) is ISymbol field && !field.IsImplicitlyDeclared &&
                        Category(field) is string fieldCategory)
                        return Declaration(field, node, fieldCategory, automatic: true);
                    continue;
                }
                if (symbol.IsImplicitlyDeclared || Category(symbol) is not string category) continue;
                if (AutomaticMember(symbol))
                    return Declaration(symbol, WholeDeclaration(model, node, symbol, token), category, automatic: true);
                if (symbol is INamedTypeSymbol or INamespaceSymbol)
                {
                    var entry = Declaration(symbol, WholeDeclaration(model, node, symbol, token), category);
                    if (IsOnHeader(source, entry.Span, entry.Name, position))
                    {
                        entry.Automatic = true;
                        return entry;
                    }
                }
            }
            return null;
        }

        private static SyntaxToken TokenAt(SyntaxNode root, int position)
        {
            var token = root.FindToken(position);
            if (position > 0 && (token.Span.IsEmpty || token.SpanStart >= position))
            {
                var previous = root.FindToken(position - 1);
                if (!previous.Span.IsEmpty && previous.Span.End == position &&
                    (token.Span.IsEmpty || token.SpanStart > position || (!char.IsLetterOrDigit(token.Text[0]) && token.Text[0] != '_' &&
                        (char.IsLetterOrDigit(previous.Text[previous.Text.Length - 1]) || previous.Text[previous.Text.Length - 1] == '_')))) return previous;
            }
            return token;
        }

        private static bool AutomaticMember(ISymbol symbol) => !symbol.IsImplicitlyDeclared && (
            symbol is ILocalSymbol or IFieldSymbol or IParameterSymbol or ITypeParameterSymbol
                or IPropertySymbol or IEventSymbol
                or IMethodSymbol { MethodKind: not MethodKind.AnonymousFunction });

        private static ISymbol? SingleFieldOrEvent(SemanticModel model, SyntaxNode node, CancellationToken token)
        {
            if (node.Parent == null || Declared(model, node.Parent, token) is not INamedTypeSymbol) return null;
            ISymbol? found = null;
            foreach (var child in node.ChildNodes())
            {
                if (Declared(model, child, token) != null) return null;
                foreach (var declarator in child.ChildNodes())
                {
                    var declared = Declared(model, declarator, token);
                    if (declared == null) continue;
                    if (declared is not (IFieldSymbol or IEventSymbol)) return null;
                    if (found != null) return null;
                    found = declared;
                }
            }
            return found;
        }

        // Some services return both the opening statement and its enclosing declaration block (notably VB).
        internal static SyntaxNode WholeDeclaration(SemanticModel model, SyntaxNode node, ISymbol symbol, CancellationToken token)
        {
            while (node.Parent != null && node.Parent.Parent != null && Declared(model, node.Parent, token) is ISymbol parentSymbol && SymbolCompare.Default.Equals(symbol, parentSymbol)) node = node.Parent;
            // A one-variable declaration owns its type and initializer. Never include a sibling declarator.
            if (symbol is ILocalSymbol && model.GetOperation(node, token) is IVariableDeclaratorOperation declarator &&
                declarator.Parent is IVariableDeclarationOperation declaration && declaration.Declarators.Length == 1)
            {
                node = declaration.Syntax;
                if (declaration.Parent is IVariableDeclarationGroupOperation group && group.Declarations.Length == 1) node = group.Syntax;
            }
            else if (symbol is IFieldSymbol or IEventSymbol && node.Parent is SyntaxNode parent && Declared(model, parent, token) == null &&
                parent.Parent is SyntaxNode container && Declared(model, container, token) == null &&
                SingleFieldOrEvent(model, container, token) is ISymbol single && SymbolCompare.Default.Equals(single, symbol))
            {
                node = container;
            }
            return node;
        }

        private static Entry Declaration(ISymbol symbol, SyntaxNode node, string category, bool identifierOnly = false, bool? automatic = null)
        {
            var name = symbol.Locations.FirstOrDefault(l => l.SourceTree == node.SyntaxTree && node.Span.Contains(l.SourceSpan));
            var span = identifierOnly ? name?.SourceSpan ?? default : node.Span;
            return new Entry(span, Display(symbol), category, AutomaticMember(symbol), automatic)
            {
                Symbol = symbol, Name = name?.SourceSpan ?? default, Detail = Qualified(symbol),
            };
        }

        internal static string? Category(ISymbol symbol) => symbol switch
        {
            INamespaceSymbol n when !n.IsGlobalNamespace => Pick("네임스페이스", "Namespace"),
            INamedTypeSymbol t when t.IsAnonymousType => null,
#if !VS2017
            INamedTypeSymbol t when t.IsRecord => Pick("레코드", "Record"),
#endif
            INamedTypeSymbol t => t.TypeKind switch
            {
                TypeKind.Delegate => Pick("대리자", "Delegate"),
                TypeKind.Class when t.IsAbstract && !t.IsStatic => Pick("추상 클래스", "Abstract class"),
                TypeKind.Class => Pick("클래스", "Class"),
                TypeKind.Struct => Pick("구조체", "Struct"),
                TypeKind.Interface => Pick("인터페이스", "Interface"),
                TypeKind.Module => Pick("모듈", "Module"),
                TypeKind.Enum => Pick("열거형", "Enum"),
                _ => Pick("형식", "Type"),
            },
            IMethodSymbol m => m.MethodKind switch
            {
                MethodKind.Constructor or MethodKind.StaticConstructor => Pick("생성자", "Constructor"),
                MethodKind.Destructor => Pick("소멸자", "Destructor"),
                MethodKind.Conversion or MethodKind.UserDefinedOperator => Pick("연산자", "Operator"),
                MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove or MethodKind.EventRaise => Pick("접근자", "Accessor"),
                MethodKind.LocalFunction => Pick("지역 함수", "Local function"),
                MethodKind.AnonymousFunction => Pick("람다", "Lambda"),
                _ => Pick("메서드", "Method"),
            },
            IPropertySymbol p => p.IsIndexer ? Pick("인덱서", "Indexer") : Pick("속성", "Property"),
            IEventSymbol => Pick("이벤트", "Event"),
            IFieldSymbol f => f.IsConst ? Pick("상수", "Constant") : Pick("필드", "Field"),
            ILocalSymbol l => l.IsConst ? Pick("상수", "Constant") : Pick("지역 변수", "Local"),
            IParameterSymbol => Pick("매개변수", "Parameter"),
            ITypeParameterSymbol => Pick("형식 매개변수", "Type parameter"),
            _ => null,
        };

        private static bool Around(SourceText source, TextSpan span, int position)
        {
            if (span.IsEmpty || position > span.End) return false;
            if (position >= span.Start) return true;
            var line = source.Lines.GetLineFromPosition(span.Start);
            if (position < line.Start) return false;
            for (var i = line.Start; i < span.Start; i++) if (!char.IsWhiteSpace(source[i])) return false;
            return true;
        }

        // Supplement only failed collections. Children.Count == 0 is authoritative even when
        // another branch failed. Structure ranges take precedence over lexical declarations.
        internal static void Supplement(List<Entry> entries, bool root, IReadOnlyList<SourceDeclaration> tags,
            IReadOnlyList<SourceDeclaration>? declarations, SourceText source, string text, int? position, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (tags.Count == 0 && (declarations == null || declarations.Count == 0)) return;
            var providers = entries.OrderBy(e => e.Span.Start).ThenByDescending(e => e.Span.Length).ToArray();
            var starts = new Dictionary<(bool Member, int Start), Entry>();
            var ends = new Dictionary<(bool Member, int End), Entry>();
            void Remember(Entry entry)
            {
                starts[(entry.Member, entry.Span.Start)] = entry;
                ends[(entry.Member, entry.Span.End)] = entry;
            }
            foreach (var provider in providers) Remember(provider);

            void Merge(IReadOnlyList<SourceDeclaration> candidates, bool structure)
            {
                var owners = new Stack<Entry>();
                var lexical = new Stack<Entry>();
                var index = 0;
                foreach (var candidate in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    var span = new TextSpan(candidate.Start, candidate.Length);
                    if (position.HasValue && !Around(source, span, position.Value)) continue;
                    while (index < providers.Length && providers[index].Span.Start <= span.Start)
                    {
                        var next = providers[index++];
                        if (next.Span.Start == span.Start && next.Span.Length < span.Length) { index--; break; }
                        while (owners.Count != 0 && !owners.Peek().Span.Contains(next.Span)) owners.Pop();
                        owners.Push(next);
                    }
                    while (owners.Count != 0 && !owners.Peek().Span.Contains(span)) owners.Pop();
                    var owner = owners.Count == 0 ? null : owners.Peek();
                    var member = !candidate.IsType;
                    var nameSpan = !structure && candidate.NameLength > 0 ? new TextSpan(candidate.NameStart, candidate.NameLength) : default;
                    var automatic = member || (position.HasValue && IsOnHeader(source, span, nameSpan, position.Value));
                    var entry = new Entry(span, candidate.Name, member ? Pick("멤버", "Member") : Pick("형식", "Type"), member, automatic)
                    {
                        Estimated = true, Range = structure, Structure = structure,
                    };
                    if (!structure)
                    {
                        while (lexical.Count != 0 && !lexical.Peek().Span.Contains(span)) lexical.Pop();
                        var parent = lexical.Count == 0 ? owner : lexical.Peek();
                        if (!nameSpan.IsEmpty) entry.Name = nameSpan;
                        entry.Kind = member ? "scanner.Member" : "scanner.Type";
                        entry.Identity = WorkRange.Hash(entry.Kind + "\0" + OwnerIdentity(parent, source, span) + "\0" +
                            WorkRange.Hash(text, candidate.Start, candidate.HeaderLength));
                        entry.Detail = parent == null ? candidate.Name : parent.Label + " · " + candidate.Name;
                        lexical.Push(entry);
                    }
                    if (!(owner?.Incomplete ?? root)) continue;
                    // Nested indented declarations may end together. A tag already matched to
                    // the outer name is not another match for its last nested declaration.
                    if (starts.TryGetValue((member, span.Start), out var prior) ||
                        (ends.TryGetValue((member, span.End), out prior) &&
                         (owner == null || owner.Span.End != span.End || owner.Span.Start >= span.Start) &&
                         (!prior.Structure || entry.Name.IsEmpty || (prior.Span.Contains(entry.Name) && (prior.Name.IsEmpty || prior.Name == entry.Name)))))
                    {
                        // Position Peek and search at an independently identified name; keep the IDE range and kind.
                        if (prior.Structure && prior.Name.IsEmpty && !entry.Name.IsEmpty && prior.Span.Contains(entry.Name))
                        {
                            prior.Name = entry.Name;
                            if (!prior.Automatic && position.HasValue && IsOnHeader(source, prior.Span, prior.Name, position.Value))
                                prior.Automatic = true;
                        }
                        continue;
                    }
                    entries.Add(entry);
                }
            }
            if (tags.Count != 0)
            {
                Merge(tags, true);
                for (var i = providers.Length; i < entries.Count; i++) Remember(entries[i]);
            }
            if (declarations != null) Merge(declarations, false);
        }

        // CodeModel and lexical providers need not expose intervening statement blocks. A relative
        // offset is safe only within an unchanged executable owner, never as a document identity.
        private static string? OwnerIdentity(Entry? parent, SourceText source, TextSpan span)
        {
            if (parent == null || !parent.Member) return parent?.Identity;
            parent.BodyHash ??= WorkRange.Hash(source.ToString(), parent.Span.Start, parent.Span.Length);
            return $"{parent.Identity}\0{parent.BodyHash}\0{span.Start - parent.Span.Start}";
        }

        private static readonly SymbolDisplayFormat Signature = SymbolDisplayFormat.MinimallyQualifiedFormat
            .AddMemberOptions(SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeExplicitInterface)
            .AddParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeParamsRefOut)
            .AddLocalOptions(SymbolDisplayLocalOptions.IncludeType)
            .RemoveParameterOptions(SymbolDisplayParameterOptions.IncludeDefaultValue)
            .RemoveMemberOptions(SymbolDisplayMemberOptions.IncludeConstantValue)
            .RemoveLocalOptions(SymbolDisplayLocalOptions.IncludeConstantValue);
        private static readonly SymbolDisplayFormat FullSignature = new SymbolDisplayFormat(
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
            genericsOptions: Signature.GenericsOptions, memberOptions: Signature.MemberOptions | SymbolDisplayMemberOptions.IncludeContainingType,
            parameterOptions: Signature.ParameterOptions, localOptions: Signature.LocalOptions, miscellaneousOptions: Signature.MiscellaneousOptions);
        internal static string Display(ISymbol symbol) => symbol.ToDisplayString(Signature);
        internal static string Qualified(ISymbol symbol) => symbol.ToDisplayString(FullSignature);

        private static string RoslynKind(ISymbol symbol) => "roslyn." + (symbol switch
        {
            INamedTypeSymbol type => type.TypeKind.ToString(),
            IMethodSymbol method => method.MethodKind.ToString(),
            _ => symbol.Kind.ToString(),
        });

        // One index per discovery or relation query, shared by declarations in the same executable body.
        internal sealed class SymbolIds
        {
            private readonly Dictionary<SyntaxNode, Dictionary<TextSpan, string>> branches = new Dictionary<SyntaxNode, Dictionary<TextSpan, string>>();
            private SyntaxTree? tree;
            private string? source;

            internal string Get(ISymbol symbol, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                var key = new StringBuilder(symbol.Language);
                ISymbol? local = null;
                for (ISymbol? part = symbol.OriginalDefinition; part != null && !(part is INamespaceSymbol { IsGlobalNamespace: true })
                    && !(part is IModuleSymbol) && !(part is IAssemblySymbol); part = part.ContainingSymbol)
                {
                    key.Append('\0').Append(RoslynKind(part)).Append('\0').Append(Qualified(part));
                    if (part is ILocalSymbol or IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction })
                        local ??= part;
                    else if (part is INamespaceSymbol or INamedTypeSymbol or IMethodSymbol)
                    {
                        var id = part.GetDocumentationCommentId();
                        if (id != null) { key.Append('\0').Append(id); break; }
                    }
                }
                if (local != null) AppendScope(key, local, token);
                return WorkRange.Hash(key.ToString());
            }

            private void AppendScope(StringBuilder key, ISymbol local, CancellationToken token)
            {
                var syntax = local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token);
                if (syntax == null && local.Locations.FirstOrDefault(l => l.IsInSource) is Location location)
                    syntax = location.SourceTree!.GetRoot(token).FindNode(location.SourceSpan, getInnermostNodeForTie: true);
                if (syntax == null || syntax.Span.IsEmpty) return;
                var owner = local.ContainingSymbol;
                while (owner is IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction }) owner = owner.ContainingSymbol;
                var boundary = owner?.DeclaringSyntaxReferences.FirstOrDefault(r => r.SyntaxTree == syntax.SyntaxTree);
                // Index the branch below the member body, not the entire method: other statements can
                // move or change independently. Some services reference only the member's opening header.
                var branch = syntax;
                while (branch.Parent is SyntaxNode parent && parent.Parent != null)
                {
                    if (boundary != null && (parent.Span.Contains(boundary.Span) || parent.Parent.Span == boundary.Span)) break;
                    branch = parent;
                }
                if (branch.Parent == null) return;
                if (!branches.TryGetValue(branch.Parent, out var siblings))
                {
                    siblings = Index(branch.Parent, token);
                    branches.Add(branch.Parent, siblings);
                }
                // Relative offsets distinguish identical lambdas inside one already fingerprinted expression.
                key.Append('\0').Append(siblings[branch.Span]).Append(':').Append(syntax.SpanStart - branch.SpanStart);
            }

            private Dictionary<TextSpan, string> Index(SyntaxNode body, CancellationToken token)
            {
                if (tree != body.SyntaxTree)
                {
                    tree = body.SyntaxTree;
                    source = tree.GetText(token).ToString();
                }
                var index = new Dictionary<TextSpan, string>();
                var groups = new Dictionary<string, List<TextSpan>>();
                foreach (var child in body.ChildNodes())
                {
                    token.ThrowIfCancellationRequested();
                    if (child.Span.IsEmpty) continue;
                    var hash = WorkRange.Hash(source!, child.SpanStart, child.Span.Length);
                    if (!groups.TryGetValue(hash, out var spans)) groups.Add(hash, spans = new List<TextSpan>());
                    spans.Add(child.Span);
                }
                // A rank alone silently transfers a deleted first twin's identity to the survivor.
                // If the multiplicity changes no former twin can be safely restored.
                foreach (var pair in groups)
                    for (var i = 0; i < pair.Value.Count; i++) index[pair.Value[i]] = $"{pair.Key}:{pair.Value.Count}:{i}";
                return index;
            }
        }
    }
}
