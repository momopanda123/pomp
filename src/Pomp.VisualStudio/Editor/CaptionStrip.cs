using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Tagging;

namespace Pomp.VisualStudio.Editor
{
    internal static class CaptionPlacement
    {
        internal static SpaceNegotiatingAdornmentTag CreateSlot(double width)
        {
            return new SpaceNegotiatingAdornmentTag(width, 0, 0, 0, 0, PositionAffinity.Predecessor, new object(), typeof(CaptionPlacement));
        }

        // Measure in document coordinates even when the caption starts outside the viewport.
        // Returning zero in wrap mode is important: even a button-wide EOL slot could add a visual row.
        internal static double Place(FrameworkElement caption, double sourceRight, double controlsRight,
            double viewportRight, bool wraps, double textTop, double textHeight, out bool clipped)
        {
            double left = controlsRight + 16;
            caption.MaxWidth = double.PositiveInfinity;
            caption.MaxHeight = textHeight;
            caption.Measure(new Size(caption.MaxWidth, textHeight));
            clipped = wraps && caption.DesiredSize.Width > viewportRight - left;
            if (clipped)
            {
                caption.MaxWidth = Math.Max(0, viewportRight - left);
                caption.Measure(new Size(caption.MaxWidth, textHeight));
            }
            Canvas.SetLeft(caption, left);
            Canvas.SetTop(caption, textTop + (textHeight - caption.DesiredSize.Height) / 2);
            return wraps ? 0 : Math.Ceiling(left - sourceRight + caption.DesiredSize.Width);
        }
    }

    /// <summary>One editor row. Only wrapped views pan locally; ordinary views pan the editor.</summary>
    internal sealed class CaptionStrip : ScrollViewer
    {
        internal readonly Button Request;
        internal readonly TextBlock Sentence;
        private readonly Func<CaptionStrip, int, bool> panEditor;
        private readonly string fullText;

        internal CaptionStrip(Button request, string text, Func<CaptionStrip, int, bool> panEditor)
        {
            this.panEditor = panEditor;
            fullText = text;
            Request = request;
            Sentence = new TextBlock { Text = text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' '), TextWrapping = TextWrapping.NoWrap, FontSize = 10, FontStyle = FontStyles.Italic,
                Opacity = .65, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 2, 0) };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(request);
            row.Children.Add(Sentence);
            Content = row;
            Background = Brushes.Transparent;
            Cursor = Cursors.Arrow;
            Focusable = false;
            IsTabStop = false;
            Padding = new Thickness(0);
            BorderThickness = new Thickness(0);
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            CanContentScroll = false;
        }

        internal ScrollViewer Reader()
        {
            return new ScrollViewer {
                MaxWidth = Math.Min(500, SystemParameters.WorkArea.Width * .8),
                MaxHeight = Math.Min(320, SystemParameters.WorkArea.Height * .6),
                Padding = new Thickness(8), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = SystemColors.InfoBrush,
                Content = new TextBlock { Text = fullText, Foreground = SystemColors.InfoTextBrush, TextWrapping = TextWrapping.Wrap }
            };
        }

        internal void OpenReader()
        {
            var popup = new Popup { PlacementTarget = this, Placement = PlacementMode.Bottom, StaysOpen = false, Child = Reader() };
            RoutedEventHandler close = (s, e) => popup.IsOpen = false;
            Unloaded += close;
            popup.Closed += (s, e) => Unloaded -= close;
            popup.IsOpen = true;
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            // Don't call ScrollViewer's vertical wheel handler: a caption that fits should leave the wheel to the editor.
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) return;
            if (double.IsPositiveInfinity(MaxWidth)) { e.Handled = panEditor(this, e.Delta); return; }
            if (ScrollableWidth <= 0) return;
            double step = Math.Min(48, ViewportWidth * .8);
            ScrollToHorizontalOffset(HorizontalOffset - step * e.Delta / 120.0);
            e.Handled = true;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            // Clicks on the sentence aren't editor clicks; the request button handles its own clicks.
            e.Handled = true;
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            // A constrained sentence has a click path as well as wheel panning. Its button still refreshes it.
            if (!double.IsPositiveInfinity(MaxWidth)) OpenReader();
            e.Handled = true;
        }
    }
}
