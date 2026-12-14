using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Windows.Threading;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Formatting;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;
using Pomp.VisualStudio.Interop;

namespace Pomp.VisualStudio.Editor
{
    [Export(typeof(IViewTaggerProvider)), ContentType("text"), TextViewRole(PredefinedTextViewRoles.Editable), TagType(typeof(SpaceNegotiatingAdornmentTag))]
    internal sealed class CaptionExtentProvider : IViewTaggerProvider
    {
        public ITagger<T>? CreateTagger<T>(ITextView view, ITextBuffer buffer) where T : ITag =>
            view is IWpfTextView wpf && buffer == view.TextBuffer ? CaptionExtentTagger.Get(wpf) as ITagger<T> : null;
    }

    // The formatter, not the overlay canvas, supplies the editor's horizontal scrollbar range.
    // Publish a zero-length, width-only slot at EOL. Never supply slots when lines can wrap.
    internal sealed class CaptionExtentTagger : ITagger<SpaceNegotiatingAdornmentTag>
    {
        private readonly IWpfTextView view;
        private readonly Dictionary<int, TagSpan<SpaceNegotiatingAdornmentTag>> slots = new Dictionary<int, TagSpan<SpaceNegotiatingAdornmentTag>>();
        private ITextSnapshot snapshot;
        private int first = int.MaxValue, last;
        internal static CaptionExtentTagger Get(IWpfTextView view) => view.Properties.GetOrCreateSingletonProperty(() => new CaptionExtentTagger(view));
        private CaptionExtentTagger(IWpfTextView view) { this.view = view; snapshot = view.TextSnapshot; }
        internal bool Wraps => (view.Options.GetOptionValue(DefaultTextViewOptions.WordWrapStyleId) & WordWrapStyles.WordWrap) != 0;
        public event EventHandler<SnapshotSpanEventArgs>? TagsChanged;

        internal static double SourceRight(ITextViewLine line)
        {
            foreach (var id in line.GetAdornmentTags(typeof(CaptionPlacement)))
            {
                var bounds = line.GetAdornmentBounds(id);
                if (bounds.HasValue) return bounds.Value.Left;
            }
            return line.TextRight;
        }

        internal void Clear()
        {
            if (slots.Count != 0)
            {
                // After an edit the formatter may have tracked our old slots to different positions.
                Invalidate(0, view.TextSnapshot.Length);
                slots.Clear();
            }
            snapshot = view.TextSnapshot;
        }

        internal void Reserve(SnapshotPoint end, double width)
        {
            if (snapshot != end.Snapshot) Clear();
            // A slot only grows until the next Clear. Changing it makes the formatter lay its line out again, which takes the Live mark
            // of that line away until Live redraws it; the caption is measured both before and after that redraw, so on such a line its
            // width alternates between two values. A slot that followed both would have the line laid out again without end.
            if (slots.TryGetValue(end.Position, out var slot) && slot.Tag.Width >= width) return;
            var tag = CaptionPlacement.CreateSlot(width);
            slots[end.Position] = new TagSpan<SpaceNegotiatingAdornmentTag>(new SnapshotSpan(end, 0), tag);
            var line = end.GetContainingLine();
            Invalidate(line.Start.Position, line.EndIncludingLineBreak.Position);
        }

        private void Invalidate(int start, int end)
        {
            // Render is also called inside LayoutChanged. Reformat only after that layout completes,
            // and coalesce all the row changes (including a simultaneous live-badge redraw).
            bool queued = first != int.MaxValue;
            first = Math.Min(first, start); last = Math.Max(last, end);
            if (!queued) UiDispatch.Defer(DispatcherPriority.Normal, "Updating code caption extents", PublishChanges);
        }

        private void PublishChanges()
        {
            if (view.IsClosed) return;
            var current = view.TextSnapshot;
            int a = Math.Min(first, current.Length), b = Math.Min(last, current.Length);
            first = int.MaxValue; last = 0;
            TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(current, Span.FromBounds(a, b))));
        }

        public IEnumerable<ITagSpan<SpaceNegotiatingAdornmentTag>> GetTags(NormalizedSnapshotSpanCollection spans)
        {
            if (spans.Count == 0 || spans[0].Snapshot != snapshot || slots.Count == 0 || Wraps) yield break;
            foreach (var span in spans)
            {
                var line = span.Start.GetContainingLine();
                while (line.End <= span.End)
                {
                    if (slots.TryGetValue(line.End.Position, out var slot) && span.IntersectsWith(slot.Span)) yield return slot;
                    if (line.LineBreakLength == 0) break;
                    line = snapshot.GetLineFromLineNumber(line.LineNumber + 1);
                }
            }
        }
    }
}
