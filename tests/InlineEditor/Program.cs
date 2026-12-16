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
        input = new InlineCompletionInput(Dispatcher.CurrentDispatcher, () => requests.Add(input.BeginRequest()), debounceMs: 200);
        input.Restart(); input.Cancel(); LetDispatcherSettle();
        Check(requests.Count == 0, "Dismissal during debounce still issued a request");
        input.Restart(); input.Restart(); input.Restart(); LetDispatcherSettle();
        Check(requests.Count == 1 && !requests[0].IsCancellationRequested, "A burst must produce one live request");
        input.Restart();
        Check(requests[0].IsCancellationRequested, "Typing did not cancel an outstanding reply");
        LetDispatcherSettle(); input.Cancel();
        Check(requests.Count == 2 && requests[1].IsCancellationRequested, "Dismissal after dispatch did not cancel the second request");

        // Trailing-text suppression: never auto-complete when real trailing text already exists on the same line.
        Check(InlineCompletionInput.ShouldSuppressForSuffix("5"), "Editing before a digit must suppress completion");
        Check(InlineCompletionInput.ShouldSuppressForSuffix(" 15"), "Editing before spaced value must suppress completion");
        Check(InlineCompletionInput.ShouldSuppressForSuffix("bar)"), "Editing before an identifier must suppress completion");
        Check(InlineCompletionInput.ShouldSuppressForSuffix(".5"), "Editing before a decimal point must suppress completion");
        Check(InlineCompletionInput.ShouldSuppressForSuffix(" ; comment"), "Editing before a trailing comment must suppress completion");
        Check(InlineCompletionInput.ShouldSuppressForSuffix(" + 1;"), "Editing before an expression tail must suppress completion");
        Check(!InlineCompletionInput.ShouldSuppressForSuffix(""), "EOL must allow completion");
        Check(!InlineCompletionInput.ShouldSuppressForSuffix(")"), "Before closing paren must allow completion");
        Check(!InlineCompletionInput.ShouldSuppressForSuffix(");"), "Before closing paren+semicolon must allow completion");
        Check(!InlineCompletionInput.ShouldSuppressForSuffix("\"),"), "Before auto-closed string+paren+comma must allow completion");
        Check(!InlineCompletionInput.ShouldSuppressForSuffix("   "), "Before trailing whitespace must allow completion");
        Check(!InlineCompletionInput.ShouldSuppressForSuffix(" ) ; "), "Spaces between auto-closed delimiters are not code");

        // Overlap trimming for INI / config files and code: strip repeated prefix, suffix, and existing next lines.
        Check(InlineCompletionInput.FitSuggestion("ksize=15\r\nwidth=2.0\r\noffset=1.0", "ksize=1", "", new[] { "width=2.0", "offset=1.0" }, "\r\n", singleLineOnly: true) == "5",
            "INI completion must stay single-line and strip echoed prefix");
        Check(InlineCompletionInput.FitSuggestion("5\nwidth=2.0\noffset=1.0", "ksize=1", "", new[] { "width=2.0", "offset=1.0" }, "\r\n", singleLineOnly: false) == "5",
            "Multiline completion must drop lines that duplicate existing following lines");
        Check(InlineCompletionInput.FitSuggestion("    int x = 1;", "    ", "", Array.Empty<string>(), "\r\n", singleLineOnly: false) == "int x = 1;",
            "Repeated leading indentation on blank lines must be stripped");
        Check(InlineCompletionInput.FitSuggestion("x);\nnext();", "foo(", ");", Array.Empty<string>(), "\r\n", singleLineOnly: false) == "x",
            "Mid-line completion must stay single-line and strip overlapping same-line suffix");
        Check(InlineCompletionInput.FitSuggestion("\nwidth=2.0", "ksize=15", "", new[] { "width=2.0" }, "\r\n", singleLineOnly: false) == "",
            "Redundant next-line-only suggestion must be dropped");
        static string Insert(string prefix, string proposal, string suffix, params string[] following) =>
            prefix + InlineCompletionInput.FitSuggestion(proposal, prefix, suffix, following, "\r\n", false) + suffix;
        Check(Insert("foo(", "bar()", ");") == "foo(bar());", "Nested call lost its own closing parenthesis");
        Check(Insert("foo(", "bar()", ")") == "foo(bar())", "The existing close belongs to the outer call");
        Check(Insert("foo(", "check(a<b)", ");") == "foo(check(a<b));", "A comparison hid the nested call's close");
        Check(Insert("foo(", "check(/* ) */ x)", ");") == "foo(check(/* ) */ x));", "A comment changed the nesting");
        Check(Insert("foo(", "bar());", ");") == "foo(bar());", "Remove the echoed outer close only");
        Check(Insert("foo(", "bar();", ");") == "foo(bar());", "A repeated semicolon must not consume the inner close");
        Check(Insert("foo(", "x);", " ) ; ") == "foo(x ) ; ", "Preserve the editor's spaces between closing delimiters");
        Check(Insert("foo(", "bar(\")\")", ")") == "foo(bar(\")\"))", "A quoted parenthesis changed the nesting");
        Check(Insert("a[", "map[key]", "];") == "a[map[key]];", "Nested index lost its bracket");
        Check(Insert("List<", "List<int>", ">") == "List<int>", "A complete echoed generic type must not be repeated");
        Check(Insert("Map<", "List<int>", ">") == "Map<List<int>>", "A nested type lost its own close");
        Check(Insert("call(\"", "value\");", "\");") == "call(\"value\");", "A repeated auto-close quote and parenthesis were duplicated");
        Check(Insert("/", "/ hello", "") == "// hello" && Insert("+", "+n", "") == "++n", "Dropped part of a comment or operator");
        Check(Insert("x = ", "42;\ny = 1;", "  ") == "x = 42;  ", "Trailing whitespace moved onto the next line");

        const string nested = "if (x) {\r\n  log();\r\n}";
        Check(Insert("", nested, "", "}") == nested, "An existing outer brace consumed the new inner brace");
        Check(Insert("", nested + "\nfinish();\n}", "", "}") == nested + "\r\nfinish();", "An inner brace truncated the rest of the insertion");
        Check(Insert("", "a();\nb();\nc();", "", "b();", "other();") == "a();\r\nb();\r\nc();", "An internal matching statement truncated a distinct tail");
        Check(Insert("", "a();\n\nb();\nc();\n", "", "", "  b();", "c();") == "a();", "A repeated multiline tail or its blank separator remained");
        Check(InlineCompletionInput.ExpandTabs("\tfoo\tbar", 0, 4) == "    foo bar", "Tab expansion must align to tab stops");
        Check(!InlineCompletionInput.IsImeComposition("a", "", "", ""), "Plain ASCII PreviewTextInputStart must not be treated as IME composition");
        Check(!InlineCompletionInput.IsImeComposition("", "\b", "", ""), "Control text input must not be treated as IME composition");
        Check(InlineCompletionInput.IsImeComposition("", "", "", "ㄱ"), "Active Hangul composition text must be treated as IME composition");
        Check(InlineCompletionInput.IsImeComposition("", "", "", ""), "Empty composition start without final text must be treated as IME composition");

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

        const string preview = "alpha\r\n  longer second line\r\n  third line";
        var (firstLine, extraLines) = InlineCompletionGhost.SplitLines(preview);
        Check(firstLine == "alpha" && extraLines.Length == 2 && extraLines[0] == "  longer second line" && extraLines[1] == "  third line",
            "Multiline ghost must split first line from overlay extra lines");
        foreach (double em in new[] { 12d, 21d })
        {
            var face = new Typeface("Consolas");
            var one = new TextBlock { Text = "M", FontFamily = face.FontFamily, FontSize = em };
            one.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double line = one.DesiredSize.Height;
            double rowHeight = line + 2;
            var tag = InlineCompletionGhost.CreateTag(firstLine, extraLines.Length, face, em, Brushes.Gray, .75 * line, line, rowHeight, PositionAffinity.Successor);
            var ghost = (TextBlock)tag.Adornment;
            Check(tag.Affinity == PositionAffinity.Successor, "Ghost tag must use Successor affinity so the caret stays before the ghost");
            Check(tag.TextHeight == line && Math.Abs(tag.BottomSpace!.Value - extraLines.Length * rowHeight) < 0.01,
                "Multiline ghost must reserve exact bottomSpace for extra overlay lines using rowHeight");
            Check(ghost.Text == firstLine && ghost.FontStyle == FontStyles.Italic && Math.Abs(ghost.Opacity - InlineCompletionGhost.GhostOpacity) < 0.01,
                "Inline ghost must render only line 1 with distinct italic low-opacity styling");
            // Leading-newline suggestion must reserve zero horizontal width on line 1 while reserving bottomSpace.
            var leadingNewlineTag = InlineCompletionGhost.CreateTag("", 2, face, em, Brushes.Gray, .75 * line, line, rowHeight, PositionAffinity.Successor);
            Check(((FrameworkElement)leadingNewlineTag.Adornment).Width == 0 && Math.Abs(leadingNewlineTag.BottomSpace!.Value - 2 * rowHeight) < 0.01,
                "Leading-newline ghost must not push line-1 text horizontally");
        }

        // Code captions stay strictly on the overlay layer (never focusable, clamped when wider than viewport).
        var reqButton = new Button { Content = "AI 설명", FontSize = 10, Focusable = false, IsTabStop = false };
        var strip = new CaptionStrip(reqButton, "이 메서드는 입력 문자열을 검증하고 정규화합니다.");
        Check(!strip.Focusable && !strip.IsTabStop, "CaptionStrip must never accept keyboard focus or Tab stop");
        CaptionPlacement.Place(strip, controlsRight: 100, viewportRight: 900, textTop: 20, textHeight: 18, out var clippedWide);
        Check(!clippedWide && double.IsPositiveInfinity(strip.MaxWidth) && Canvas.GetLeft(strip) == 116,
            "Caption that fits in viewport should not be clipped");
        CaptionPlacement.Place(strip, controlsRight: 100, viewportRight: 200, textTop: 20, textHeight: 18, out var clippedNarrow);
        Check(clippedNarrow && Math.Abs(strip.MaxWidth - 84) < 0.01 && Canvas.GetLeft(strip) == 116,
            "Caption wider than viewport must clamp to remaining viewport width");
        CaptionPlacement.Place(strip, controlsRight: 250, viewportRight: 200, textTop: 20, textHeight: 18, out var clippedOffscreen);
        Check(clippedOffscreen && strip.MaxWidth == 0,
            "Offscreen caption must clamp MaxWidth to 0 so overlay is skipped while Quick Info remains available");

        Console.WriteLine("PASS: one-shot debounce, stale request cancellation, partial/remainder insertion, offscreen multiline layout, and overlay-only code caption placement.");
    }
}
