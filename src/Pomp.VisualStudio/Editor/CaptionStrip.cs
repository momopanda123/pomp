using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Pomp.VisualStudio.Editor
{
    /// <summary>One editor row. The button scrolls with the text so even a button-width viewport can show the tail.</summary>
    internal sealed class CaptionStrip : ScrollViewer
    {
        internal readonly Button Request;
        internal readonly TextBlock Sentence;

        internal CaptionStrip(Button request, string text)
        {
            Request = request;
            Sentence = new TextBlock { Text = text, TextWrapping = TextWrapping.NoWrap, FontSize = 10, FontStyle = FontStyles.Italic,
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

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            // Don't call ScrollViewer's vertical wheel handler: a caption that fits should leave the wheel to the editor.
            if (ScrollableWidth <= 0 || (Keyboard.Modifiers & ModifierKeys.Control) != 0) return;
            double step = Math.Min(48, ViewportWidth * .8);
            ScrollToHorizontalOffset(HorizontalOffset - step * e.Delta / 120.0);
            e.Handled = true;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            // Clicks on the sentence aren't editor clicks; the request button handles its own clicks.
            e.Handled = true;
        }
    }
}
