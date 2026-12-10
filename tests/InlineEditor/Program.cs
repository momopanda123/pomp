// Windows: dotnet run --project tests/InlineEditor/InlineEditor.csproj. No VS, window or model needed.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.VisualStudio.Text;
using Pomp.VisualStudio.Editor;

internal static class Program
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    private static void LetDispatcherSettle()
    {
        var frame = new DispatcherFrame();
        var stop = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(500) };
        stop.Tick += (s, e) => { stop.Stop(); frame.Continue = false; };
        stop.Start(); Dispatcher.PushFrame(frame);
    }

    [STAThread]
    private static void Main()
    {
        var requests = new List<CancellationToken>();
        InlineCompletionInput input = null!;
        input = new InlineCompletionInput(Dispatcher.CurrentDispatcher, () => requests.Add(input.BeginRequest()));
        input.Restart(); input.Cancel(); LetDispatcherSettle();
        Check(requests.Count == 0, "Dismissal during debounce still issued a request");
        input.Restart(); input.Restart(); input.Restart(); LetDispatcherSettle();
        Check(requests.Count == 1 && !requests[0].IsCancellationRequested, "A burst must produce one live request");
        input.Restart();
        Check(requests[0].IsCancellationRequested, "Typing did not cancel an outstanding reply");
        LetDispatcherSettle(); input.Cancel();
        Check(requests.Count == 2 && requests[1].IsCancellationRequested, "Dismissal after dispatch did not cancel the second request");

        // Apply the actual Ctrl+Right/Tab split at a caret in the middle of a real WPF text buffer.
        const string source = "call();\r\nNEXT", suggestion = "  first +\r\n  second";
        var editor = new TextBox { Text = source, CaretIndex = 5, AcceptsReturn = true };
        var prefix = InlineCompletionInput.Take(suggestion, false, out var remainder);
        Check(editor.Text == source && prefix == "  first", "Preparing a preview or one word changed the document");
        editor.SelectedText = prefix; editor.Select(5 + prefix.Length, 0);
        Check(editor.Text == "call(  first);\r\nNEXT" && remainder == " +\r\n  second", "Partial accept lost the suffix or remainder");
        editor.SelectedText = InlineCompletionInput.Take(remainder, true, out var empty);
        Check(editor.Text == "call(" + suggestion + ");\r\nNEXT" && empty == "", "Accepting the remainder changed existing source");
        Check(InlineCompletionInput.Take("\r\n  ", false, out empty) == "\r\n  " && empty == "", "Whitespace-only remainder stalled");
        Check(InlineCompletionInput.Take("  \U0001F600!", false, out remainder) == "  \U0001F600" && remainder == "!", "Split a surrogate pair");

        const string preview = "alpha\r\n  longer second line";
        foreach (double em in new[] { 12d, 21d })
        {
            var face = new Typeface("Consolas");
            var one = new TextBlock { Text = "M", FontFamily = face.FontFamily, FontSize = em };
            one.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double line = one.DesiredSize.Height;
            var tag = InlineCompletionGhost.CreateTag(preview, face, em, Brushes.Gray, .75 * line, line, PositionAffinity.Predecessor);
            var ghost = (TextBlock)tag.Adornment;
            Check(tag.TextHeight == line && tag.BottomSpace > 0 && tag.TextHeight + tag.BottomSpace >= ghost.DesiredSize.Height,
                "Multiline ghost does not reserve its height below an ordinary caret");
            var row = new TextBlock { FontFamily = face.FontFamily, FontSize = em };
            var suffix = new Run("SOURCE_SUFFIX" ); var next = new Run("NEXT_SOURCE");
            row.Inlines.Add(new Run("prefix ")); row.Inlines.Add(new InlineUIContainer(ghost)); row.Inlines.Add(suffix);
            row.Inlines.Add(new LineBreak()); row.Inlines.Add(next);
            row.Measure(new Size(1200, 800)); row.Arrange(new Rect(row.DesiredSize)); row.UpdateLayout();
            var origin = ghost.TranslatePoint(new Point(), row);
            var tail = suffix.ContentStart.GetCharacterRect(LogicalDirection.Forward);
            var below = next.ContentStart.GetCharacterRect(LogicalDirection.Forward);
            Check(ghost.Text == preview && ghost.ActualWidth > 0 && tail.Left >= origin.X + ghost.ActualWidth - 1 && below.Top >= origin.Y + ghost.ActualHeight - 1,
                "The actual WPF preview overlapped the source suffix or next line");
        }
        Console.WriteLine("PASS: one-shot debounce, stale request cancellation, partial/remainder insertion and offscreen multiline layout at two font sizes.");
    }
}
