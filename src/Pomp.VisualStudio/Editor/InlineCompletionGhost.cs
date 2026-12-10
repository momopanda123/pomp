using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;

namespace Pomp.VisualStudio.Editor
{
    [Export(typeof(IViewTaggerProvider))]
    [ContentType("code")]
    [TextViewRole(PredefinedTextViewRoles.Editable)]
    [TagType(typeof(IntraTextAdornmentTag))]
    internal sealed class InlineCompletionGhostProvider : IViewTaggerProvider
    {
        public ITagger<T>? CreateTagger<T>(ITextView view, ITextBuffer buffer) where T : ITag =>
            view is IWpfTextView wpf && buffer == view.TextBuffer ? InlineCompletionGhost.For(wpf) as ITagger<T> : null;
    }

    // A zero-length tag occupies display space but never replaces buffer characters. In particular the
    // suffix is laid out beside the preview, and the next source line below it, even with word wrap on.
    internal sealed class InlineCompletionGhost : ITagger<IntraTextAdornmentTag>
    {
        private readonly IWpfTextView view;
        private TagSpan<IntraTextAdornmentTag>? current;
        private InlineCompletionGhost(IWpfTextView view) { this.view = view; }
        internal static InlineCompletionGhost For(IWpfTextView view) =>
            view.Properties.GetOrCreateSingletonProperty(() => new InlineCompletionGhost(view));
        public event EventHandler<SnapshotSpanEventArgs>? TagsChanged;

        public IEnumerable<ITagSpan<IntraTextAdornmentTag>> GetTags(NormalizedSnapshotSpanCollection spans)
        {
            var tag = current;
            if (tag == null) yield break;
            foreach (var span in spans)
                if (span.Snapshot == tag.Span.Snapshot && span.Start <= tag.Span.Start && tag.Span.End <= span.End)
                { yield return tag; yield break; }
        }

        internal void Show(SnapshotPoint point, string suggestion)
        {
            var source = view.FormattedLineSource;
            var props = source.DefaultTextProperties;
            var tag = CreateTag(suggestion, props.Typeface, props.FontRenderingEmSize, props.ForegroundBrush, source.TextHeightAboveBaseline,
                source.TextHeightAboveBaseline + source.TextHeightBelowBaseline, point == point.GetContainingLine().Start ? PositionAffinity.Successor : PositionAffinity.Predecessor);
            current = new TagSpan<IntraTextAdornmentTag>(new SnapshotSpan(point, 0), tag);
            Invalidate(point);
        }

        internal static IntraTextAdornmentTag CreateTag(string suggestion, Typeface face, double size, Brush foreground,
            double baseline, double lineHeight, PositionAffinity affinity)
        {
            var text = new TextBlock { Text = suggestion, IsHitTestVisible = false, Opacity = .6,
                Foreground = foreground, FontFamily = face.FontFamily, FontSize = size, FontStyle = face.Style,
                FontWeight = face.Weight, FontStretch = face.Stretch };
            text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            // Only the first row contributes to the caret's height; subsequent ghost rows reserve bottom space.
            return new IntraTextAdornmentTag(text, null, 0, baseline, lineHeight, Math.Max(0, text.DesiredSize.Height - lineHeight), affinity);
        }

        internal void Clear()
        {
            var old = current;
            current = null;
            if (old != null && !view.IsClosed) Invalidate(old.Span.Start.TranslateTo(view.TextBuffer.CurrentSnapshot, PointTrackingMode.Negative));
        }

        private void Invalidate(SnapshotPoint point) => TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(point.GetContainingLine().ExtentIncludingLineBreak));
    }
}
