using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Pomp.Ui;

namespace Pomp.VisualStudio.Editor
{
    internal enum ScopePage { Current, Outline, Solution, Related }
    internal enum ScopeChange { Caret, Edit, Document, Navigation, Session, Closed }
    internal enum ScopeRelation { Definition, References, Implementation, Callers, Callees, Bases, Derived, Tests, Dependencies, Dependents, Text, Impact }
    internal enum ScopeAction { Set, Reference, Ask, Explain, Review, Fix, Tests, Knowledge, Recipient, Navigate, Impact, Pin }

    internal readonly record struct ScopeCapabilities(bool Implementation, bool Callers, bool Callees, bool Bases, bool Derived)
    {
        // A restored target carries the semantic kind but not a live provider object or its modifiers.
        internal static ScopeCapabilities FromKind(string kind)
        {
            bool type = kind is "roslyn.Class" or "roslyn.Interface";
            bool member = kind is "roslyn.Ordinary" or "roslyn.UserDefinedOperator" or "roslyn.Conversion" or "roslyn.Property" or "roslyn.Event"
                or "roslyn.PropertyGet" or "roslyn.PropertySet" or "roslyn.EventAdd" or "roslyn.EventRemove" or "roslyn.EventRaise";
            bool callable = member || kind is "roslyn.Constructor" or "roslyn.StaticConstructor" or "roslyn.Destructor" or "roslyn.LocalFunction";
            return new ScopeCapabilities(type || member, callable, callable || kind is "roslyn.Local" or "roslyn.Field" or "roslyn.AnonymousFunction",
                type || kind == "roslyn.Struct", type);
        }

        internal bool Supports(ScopeRelation relation) => relation switch
        {
            ScopeRelation.Implementation => Implementation,
            ScopeRelation.Callers => Callers,
            ScopeRelation.Callees => Callees,
            ScopeRelation.Bases => Bases,
            ScopeRelation.Derived => Derived,
            ScopeRelation.Definition or ScopeRelation.References or ScopeRelation.Tests or ScopeRelation.Text => true,
            _ => false
        };
    }

    // The resolved origins belong to this lookup only. A late provider must not mutate another request's basis.
    internal readonly record struct ScopeLoad(IReadOnlyList<ScopeItem> Items, string? Notice = null, IReadOnlyList<ScopeItem>? Origins = null);

    /// <summary>One visible candidate. Children are presentation only: never expand a checked declaration into all its children.</summary>
    internal sealed class ScopeItem
    {
        internal ScopeItem(ComposerPrefillFile target, string label, string category = "")
        {
            Target = target;
            Label = label;
            Category = category;
        }

        internal ComposerPrefillFile Target { get; }
        internal string Label { get; }
        internal string Category { get; }
        internal List<ScopeItem> Children { get; } = new List<ScopeItem>();
        internal bool IsCurrent { get; set; }
        internal bool AutomaticallySelected { get; set; }
        internal bool IsEstimated { get; set; }
        internal string? Detail { get; set; }
        internal WorkRange? NameRange { get; set; }
        internal EnvDTE.vsCMElement? CodeElementKind { get; set; }
        internal ScopeCapabilities? SemanticRelations { get; set; }
        internal IReadOnlyList<ComposerPrefillFile>? AllDeclarations { get; set; }
        internal string Key => (AllDeclarations == null ? "" : "all:") + Identity(Target);

        internal static string Identity(ComposerPrefillFile target)
        {
            var range = target.Range;
            var path = target.Kind == "solution" ? target.FullPath.TrimEnd('\\', '/') : target.FullPath;
            return string.Concat(path.ToUpperInvariant(), "\n", target.ProjectPath?.ToUpperInvariant(), "\n", target.Kind,
                range == null ? "" : $"\n{range.StartLine}:{range.StartColumn}-{range.EndLine}:{range.EndColumn}\n{range.SymbolId}");
        }

        // Traversal follows the symbol, not a particular occurrence, extent or partial declaration.
        internal string? ResolvedSymbol { get; set; }
        internal string RelationKey
        {
            get
            {
                if (ResolvedSymbol != null) return ResolvedSymbol;
                if (Target.Range?.SymbolId is string id) return SymbolKey(Target.ProjectPath, id);
                if ((NameRange ?? Target.Range) is not WorkRange name) return Key;
                return string.Concat(Target.FullPath.ToUpperInvariant(), "\n", Target.ProjectPath?.ToUpperInvariant(),
                    $"\n{name.StartLine}:{name.StartColumn}-{name.EndLine}:{name.EndColumn}");
            }
        }

        internal static string SymbolKey(string? project, string id) => string.Concat("symbol\n", project?.ToUpperInvariant(), "\n", id);

        internal ScopeItem Resolved(string key, ScopeCapabilities capabilities)
        {
            if (ResolvedSymbol == key && SemanticRelations == capabilities) return this;
            var copy = (ScopeItem)MemberwiseClone();
            copy.ResolvedSymbol = key;
            copy.SemanticRelations = capabilities;
            return copy;
        }

        internal static ScopeItem From(ComposerPrefillFile target)
        {
            var item = new ScopeItem(target, target.Range?.Label ?? (Path.GetFileName(target.FullPath) is { Length: > 0 } name ? name : target.FullPath));
            if (target.Range is not WorkRange range) return item;
            var kind = range.SymbolKind;
            item.IsEstimated = kind?.StartsWith("scanner.", StringComparison.Ordinal) == true;
            const string prefix = "codeModel.";
            if (kind != null && kind.StartsWith(prefix, StringComparison.Ordinal) &&
                Enum.TryParse("vsCMElement" + kind.Substring(prefix.Length), out EnvDTE.vsCMElement element)) item.CodeElementKind = element;
            if (range.NameLine is int line && range.NameColumn is int column && range.NameLength is int length &&
                length > 0 && column >= 0 && column <= int.MaxValue - length && line >= range.StartLine && line <= range.EndLine &&
                (line != range.StartLine || column >= range.StartColumn) && (line != range.EndLine || column + length <= range.EndColumn))
                item.NameRange = new WorkRange { StartLine = line, EndLine = line, StartColumn = column, EndColumn = column + length, Label = range.Label };
            return item;
        }
    }

    internal sealed class ScopeChoice
    {
        internal ScopeChoice(ScopeAction action, List<ScopeItem> items) { Action = action; Items = items; }
        internal ScopeAction Action { get; }
        internal List<ScopeItem> Items { get; }
    }

    /// <summary>UI-thread entry points. The owner binds these to the document and conversation captured at invocation.</summary>
    internal interface IScopeBrowser
    {
        IReadOnlyList<ScopeItem> Initial { get; set; }
        IReadOnlyList<ScopeRelation> RelationsFor(IReadOnlyList<ScopeItem> basis);
        Task<ScopeLoad> LoadAsync(ScopePage page, string search, ScopeRelation relation, IReadOnlyList<ScopeItem> basis, CancellationToken token);
        void Preview(ScopeItem? item);
        Task<string?> CaptureEditorSnapshotAsync(CancellationToken token);
        Task<ComposerPrefillPayload> CaptureReferencesAsync(List<ComposerPrefillFile> files, CancellationToken token);
        Task ExecuteAsync(ScopeChoice choice);
        event Action<ScopeChange>? Changed;
    }
}
