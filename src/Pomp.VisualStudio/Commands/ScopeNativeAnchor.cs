using System;
using System.Collections.Generic;
using System.Threading;
using Pomp.Ui;
using Pomp.VisualStudio.Editor;

namespace Pomp.VisualStudio.Commands
{
    /// <summary>Class View and Object Browser return a name point or a whole extent, never a substitute for a declaration.</summary>
    internal sealed class ScopeNativeAnchor
    {
        internal readonly ComposerPrefillFile File;
        private readonly int line, column, endLine, endColumn;

        internal ScopeNativeAnchor(ComposerPrefillFile file, int line, int column, int endLine = -1, int endColumn = -1)
        {
            File = file;
            this.line = line;
            this.column = column;
            this.endLine = endLine;
            this.endColumn = endColumn;
        }

        internal ScopeItem? Resolve(IReadOnlyList<ScopeItem> outline, CancellationToken token)
        {
            ScopeItem? match = null;
            return line >= 0 && column >= 0 && Find(outline, ref match, token) ? match : null;
        }

        private bool Find(IReadOnlyList<ScopeItem> items, ref ScopeItem? match, CancellationToken token)
        {
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                var target = item.Target;
                var range = endLine == -1 ? item.NameRange : target.Range;
                if (!item.IsEstimated && target.Kind == "symbol" && target.Range != null && range != null &&
                    range.StartLine == line && range.StartColumn == column &&
                    (endLine == -1 ? endColumn == -1 : range.EndLine == endLine && range.EndColumn == endColumn) &&
                    string.Equals(target.FullPath, File.FullPath, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(target.ProjectPath, File.ProjectPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (match != null && match.Key != item.Key) return false;
                    match = item;
                }
                if (item.Children.Count != 0 && !Find(item.Children, ref match, token)) return false;
            }
            return true;
        }
    }
}
