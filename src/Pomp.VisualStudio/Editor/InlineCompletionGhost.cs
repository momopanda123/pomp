using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Formatting;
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
        internal const string LayerName = "Pomp.InlineCompletionGhost";

        [Export(typeof(AdornmentLayerDefinition))]
        [Name(LayerName)]
        [Order(After = PredefinedAdornmentLayers.Text)]
        public AdornmentLayerDefinition Layer = null!;

        public ITagger<T>? CreateTagger<T>(ITextView view, ITextBuffer buffer) where T : ITag =>
            view is IWpfTextView wpf && buffer == view.TextBuffer ? InlineCompletionGhost.For(wpf) as ITagger<T> : null;
    }

    // Line 1 occupies inline space via a zero-length IntraTextAdornmentTag (PositionAffinity.Successor so the caret
    // stays before the ghost) and reserves exact bottomSpace for lines 2..N. Lines 2..N render on a dedicated overlay
    // layer aligned to column 0 (line.Left) inside that reserved space so they never shift or overlap existing text.
    internal sealed class InlineCompletionGhost : ITagger<IntraTextAdornmentTag>
    {
        internal const double GhostOpacity = 0.45;
        private readonly IWpfTextView view;
        private readonly IAdornmentLayer layer;
        private TagSpan<IntraTextAdornmentTag>? current;
        private SnapshotPoint? anchor;
        private string[] extraLines = Array.Empty<string>();
        private double extraLineHeight;
        private bool overlayVisible;

        internal bool HasCompletePreview => extraLines.Length == 0 || overlayVisible;

        private InlineCompletionGhost(IWpfTextView view)
        {
            this.view = view;
            layer = view.GetAdornmentLayer(InlineCompletionGhostProvider.LayerName);
            view.LayoutChanged += OnLayoutChanged;
            view.Closed += OnClosed;
        }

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

        internal static (string FirstLine, string[] ExtraLines) SplitLines(string suggestion)
        {
            var normalized = (suggestion ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
            var firstBreak = normalized.IndexOf('\n');
            if (firstBreak < 0) return (normalized, Array.Empty<string>());
            var first = normalized.Substring(0, firstBreak);
            var rest = normalized.Substring(firstBreak + 1).Split('\n');
            return (first, rest);
        }

        internal void Show(SnapshotPoint point, string suggestion)
        {
            var source = view.FormattedLineSource;
            var props = source.DefaultTextProperties;
            var tabSize = view.Options.GetOptionValue(DefaultOptions.TabSizeOptionId);
            var (firstLine, rest) = SplitLines(suggestion);
            if (firstLine.IndexOf('\t') >= 0)
            {
                var start = point.GetContainingLine().Start.Position;
                var prefix = point.Snapshot.GetText(start, point.Position - start);
                var column = InlineCompletionInput.ExpandTabs(prefix, 0, tabSize).Length;
                firstLine = InlineCompletionInput.ExpandTabs(firstLine, column, tabSize);
            }
            for (var i = 0; i < rest.Length; i++)
                rest[i] = InlineCompletionInput.ExpandTabs(rest[i], 0, tabSize);

            var textHeight = source.TextHeightAboveBaseline + source.TextHeightBelowBaseline;
            var rowHeight = Math.Max(view.LineHeight, textHeight);
            var tag = CreateTag(firstLine, rest.Length, props.Typeface, props.FontRenderingEmSize, props.ForegroundBrush,
                source.TextHeightAboveBaseline, textHeight, rowHeight, PositionAffinity.Successor);

            current = new TagSpan<IntraTextAdornmentTag>(new SnapshotSpan(point, 0), tag);
            anchor = point;
            extraLines = rest;
            extraLineHeight = rowHeight;
            overlayVisible = false;
            layer.RemoveAllAdornments();
            Invalidate(point);
        }

        internal static IntraTextAdornmentTag CreateTag(string firstLine, int extraLineCount, Typeface face, double size,
            Brush foreground, double baseline, double textHeight, double rowHeight, PositionAffinity affinity)
        {
            FrameworkElement visual;
            if (firstLine.Length > 0)
            {
                var block = CreateGhostTextBlock(firstLine, face, size, foreground, null);
                block.Padding = new Thickness(0, 0, 2, 0);
                visual = block;
                visual.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            }
            else
            {
                visual = new FrameworkElement { Width = 0, Height = textHeight, IsHitTestVisible = false };
            }
            var bottomSpace = Math.Max(0, extraLineCount) * Math.Max(rowHeight, textHeight);
            return new IntraTextAdornmentTag(visual, null, 0, baseline, textHeight, bottomSpace, affinity);
        }

        private static TextBlock CreateGhostTextBlock(string text, Typeface face, double size, Brush foreground, double? rowHeight)
        {
            var block = new TextBlock
            {
                Text = text,
                IsHitTestVisible = false,
                Opacity = GhostOpacity,
                Foreground = foreground,
                FontFamily = face.FontFamily,
                FontSize = size,
                FontStyle = FontStyles.Italic,
                FontWeight = face.Weight,
                FontStretch = face.Stretch,
            };
            if (rowHeight.HasValue && rowHeight.Value > 0)
            {
                block.Height = rowHeight.Value;
                block.LineHeight = rowHeight.Value;
                block.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            }
            return block;
        }

        private void OnLayoutChanged(object sender, TextViewLayoutChangedEventArgs e) => RenderExtraLines();

        private void RenderExtraLines()
        {
            if (view.IsClosed) return;
            overlayVisible = false;
            layer.RemoveAllAdornments();
            if (extraLines.Length == 0 || anchor == null || view.TextViewLines == null) return;
            var point = anchor.Value;
            if (point.Snapshot != view.TextSnapshot) return;
            var viewLine = view.TextViewLines.GetTextViewLineContainingBufferPosition(point);
            if (viewLine == null || viewLine.VisibilityState == VisibilityState.Unattached) return;

            var props = view.FormattedLineSource.DefaultTextProperties;
            var rowHeight = extraLineHeight > 0 ? extraLineHeight : view.LineHeight;
            var needed = extraLines.Length * rowHeight;
            // Allow formatter rounding, but clip even a fractional shortfall before the next code row.
            var available = viewLine.Bottom - viewLine.TextBottom;
            if (available <= 0 || available + 1.0 < needed) return;
            var panel = new StackPanel { Orientation = Orientation.Vertical, Height = Math.Min(needed, available), ClipToBounds = true, IsHitTestVisible = false };
            foreach (var line in extraLines)
                panel.Children.Add(CreateGhostTextBlock(line, props.Typeface, props.FontRenderingEmSize, props.ForegroundBrush, rowHeight));

            var startVisual = view.TextViewLines.GetTextViewLineContainingBufferPosition(point.GetContainingLine().Start);
            var left = startVisual != null && startVisual.VisibilityState != VisibilityState.Unattached ? startVisual.Left : viewLine.Left;
            Canvas.SetLeft(panel, left);
            Canvas.SetTop(panel, viewLine.TextBottom);
            overlayVisible = layer.AddAdornment(AdornmentPositioningBehavior.TextRelative, new SnapshotSpan(point, 0), this, panel, null);
        }

        internal void Clear()
        {
            var old = current;
            current = null;
            anchor = null;
            extraLines = Array.Empty<string>();
            if (!view.IsClosed) layer.RemoveAllAdornments();
            if (old != null && !view.IsClosed) Invalidate(old.Span.Start.TranslateTo(view.TextBuffer.CurrentSnapshot, PointTrackingMode.Negative));
        }

        private void OnClosed(object sender, EventArgs e)
        {
            view.LayoutChanged -= OnLayoutChanged;
            view.Closed -= OnClosed;
            current = null;
            anchor = null;
            extraLines = Array.Empty<string>();
            layer.RemoveAllAdornments();
        }

        private void Invalidate(SnapshotPoint point) => TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(point.GetContainingLine().ExtentIncludingLineBreak));
    }
}
