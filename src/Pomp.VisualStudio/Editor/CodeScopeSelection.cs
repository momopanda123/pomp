using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Threading;
using Pomp.VisualStudio.Adapters;

namespace Pomp.VisualStudio.Editor
{
    /// <summary>Automatic scope is deliberately narrower than the list of available targets.</summary>
    internal static class CodeScopeSelection
    {
        /// <returns>The recognized declaration, or null for a line-only selection.</returns>
        public static async Task<ScopeItem?> SelectAsync(IWpfTextView view, IComponentModel components, JoinableTaskFactory jtf,
            Func<bool> stillSelected, CancellationToken cancellationToken)
        {
            await jtf.SwitchToMainThreadAsync(cancellationToken);
            if (view.IsClosed || !view.Selection.IsEmpty) return null;
            var broker = view.GetMultiSelectionBroker();
            if (broker.HasMultipleSelections || broker.IsBoxSelection) return null;
            var snapshot = view.TextSnapshot;
            var caret = view.Caret.Position.BufferPosition;
            if (caret.Snapshot != snapshot) return null;
            (Span Span, ScopeItem Item)? member = null;
            if (components.GetService<ITextDocumentFactoryService>().TryGetTextDocument(view.TextBuffer, out var document) &&
                VsAdapterContext.IsFilePath(document.FilePath) && VsAdapterContext.NormalizePath(document.FilePath) is string path)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(1.5));
                try
                {
                    member = await ScopeDeclarations.MemberAsync(snapshot, path, caret.Position, components, jtf, timeout.Token)
                        .WithCancellation(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { }
                await jtf.SwitchToMainThreadAsync(cancellationToken);
                if (view.IsClosed || view.TextSnapshot != snapshot || !VsAdapterContext.SamePath(document.FilePath, path) || !view.Selection.IsEmpty ||
                    broker.HasMultipleSelections || broker.IsBoxSelection || view.Caret.Position.BufferPosition != caret) throw new OperationCanceledException();
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!stillSelected()) return null;
            var scope = member?.Span ?? TrimmedLine(caret.GetContainingLine());
            // Select without moving the caret: the picker still needs the original symbol under it.
            if (scope.Length != 0) view.Selection.Select(new SnapshotSpan(snapshot, scope), isReversed: false);
            if (member.HasValue) member.Value.Item.AutomaticallySelected = true;
            return member?.Item;
        }

        internal static Span TrimmedLine(ITextSnapshotLine line)
        {
            var snapshot = line.Snapshot;
            var start = line.Start.Position;
            var end = line.End.Position;
            while (start < end && char.IsWhiteSpace(snapshot[start])) start++;
            while (end > start && char.IsWhiteSpace(snapshot[end - 1])) end--;
            return Span.FromBounds(start, end);
        }
    }
}
