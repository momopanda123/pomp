using System;
using System.Collections.Generic;
using Pomp.Ui;

namespace Pomp.VisualStudio.Editor
{
    internal static class ScopePeekProvider
    {
        // VS defines a default definition relationship, but no default reference relationship.
        // Use the provider's non-localized ID verbatim, never its caption or a substring match.
        internal static string? Relationship(ScopeRelation relation, object? advertised, string definitions)
        {
            if (advertised == null) return relation == ScopeRelation.Definition ? definitions : null;
            if (advertised is string single) return Matches(single) ? single : null;
            if (advertised is IEnumerable<string> names)
                foreach (var name in names)
                    if (Matches(name)) return name;
            return null;

            bool Matches(string name) => relation switch
            {
                ScopeRelation.Definition => string.Equals(name, definitions, StringComparison.OrdinalIgnoreCase),
                ScopeRelation.References => string.Equals(name, "References", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "IsReferencedBy", StringComparison.OrdinalIgnoreCase),
                _ => false
            };
        }

        // Only plain ranges can be narrowed to a verified editor word. A declaration body
        // or an estimate without an identifying token is not a provider trigger point.
        internal static bool HasAnchor(ScopeItem item) => item.NameRange != null ||
            item.Target.Kind == "range" && !item.IsEstimated && item.CodeElementKind == null && item.Target.Range != null;

        // A Peek location may be the whole enclosing member. Only its identifying token is
        // a usage. A missing identifying span is not permission to take the entire body.
        internal static WorkRange? Usage(WorkRange? location, WorkRange? token)
        {
            if (token == null || token.StartLine < 0 || token.StartLine != token.EndLine ||
                token.StartColumn < 0 || token.StartColumn >= token.EndColumn) return null;
            if (location != null && (location.StartLine > token.StartLine || location.EndLine < token.EndLine ||
                location.StartLine == token.StartLine && location.StartColumn > token.StartColumn ||
                location.EndLine == token.EndLine && location.EndColumn < token.EndColumn)) return null;
            return token;
        }
    }
}
