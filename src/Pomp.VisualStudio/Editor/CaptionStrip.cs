using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Pomp.VisualStudio.Editor
{
    internal static class CaptionPlacement
    {
        // Keep code captions strictly on the overlay layer (never a SpaceNegotiatingAdornmentTag)
        // so the button and summary never enter the text formatter or affect caret movement.
        internal static void Place(FrameworkElement caption, double controlsRight,
            double viewportRight, double textTop, double textHeight, out bool clipped)
        {
            double left = controlsRight + 16;
            caption.MaxWidth = double.PositiveInfinity;
            caption.MaxHeight = textHeight;
            caption.Measure(new Size(caption.MaxWidth, textHeight));
            double available = Math.Max(0, viewportRight - left);
            clipped = caption.DesiredSize.Width > available;
            if (clipped)
            {
                caption.MaxWidth = available;
                caption.Measure(new Size(caption.MaxWidth, textHeight));
            }
            Canvas.SetLeft(caption, left);
            Canvas.SetTop(caption, textTop + (textHeight - caption.DesiredSize.Height) / 2);
        }
    }

    /// <summary>One editor row. Clipped summaries pan locally on wheel and open the full reader on click.</summary>
    internal sealed class CaptionStrip : ScrollViewer
    {
        internal readonly Button Request;
        internal readonly TextBlock Sentence;
        private readonly string fullText;

        internal CaptionStrip(Button request, string text)
        {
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
            if (ScrollableWidth > 0) OpenReader();
            e.Handled = true;
        }
    }
}
