using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Threading;

namespace Pomp.VisualStudio.Editor
{
    // One typing burst, one request. The same dismissal works before and after the dispatcher tick.
    internal sealed class InlineCompletionInput
    {
        internal const int DefaultDebounceMs = 450;
        private readonly DispatcherTimer timer;
        private CancellationTokenSource? pending;
        internal Dispatcher Dispatcher => timer.Dispatcher;

        internal InlineCompletionInput(Dispatcher dispatcher, Action elapsed, int debounceMs = DefaultDebounceMs)
        {
            timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(debounceMs) };
            timer.Tick += (sender, args) => { timer.Stop(); elapsed(); };
        }

        internal void Restart() { Cancel(); timer.Start(); }
        internal CancellationToken BeginRequest() => (pending = new CancellationTokenSource()).Token;
        internal void Cancel()
        {
            timer.Stop();
            var previous = pending; pending = null;
            if (previous != null) { try { previous.Cancel(); } finally { previous.Dispose(); } }
        }

        /// <summary>
        /// True when non-delimiter text already follows the cursor on the same line, so inline completion must not trigger
        /// or overlap existing code (only empty/whitespace EOL or auto-closed delimiters like ")", ");", "]", "}" are allowed).
        /// </summary>
        internal static bool ShouldSuppressForSuffix(string lineSuffix)
        {
            foreach (var c in lineSuffix)
                if (!IsSuffixCharacter(c)) return true;
            return false;
        }

        private static bool IsSuffixCharacter(char c) =>
            char.IsWhiteSpace(c) || c is ')' or ']' or '}' or ';' or ',' or '>' or '"' or '\'';

        /// <summary>
        /// Normalizes a raw model completion against the surrounding buffer text so it never duplicates the current line's
        /// prefix/suffix or existing lines right below the cursor, and stays single-line when editing mid-line or config files.
        /// </summary>
        internal static string FitSuggestion(string raw, string linePrefix, string lineSuffix, IReadOnlyList<string> nextLines, string eol, bool singleLineOnly)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;
            var normalized = raw.Replace("\r\n", "\n").Replace('\r', '\n');

            if (linePrefix.Length != 0)
            {
                var prefix = linePrefix.TrimStart();
                // A lone operator may be the start of //, ++, ==, etc., not an echoed prefix.
                if (prefix.Length != 1 || char.IsLetterOrDigit(prefix[0]))
                {
                    if (normalized.StartsWith(linePrefix, StringComparison.Ordinal))
                        normalized = normalized.Substring(linePrefix.Length);
                    else if (prefix.Length >= 2 && normalized.StartsWith(prefix, StringComparison.Ordinal))
                        normalized = normalized.Substring(prefix.Length);
                }
            }

            var newline = normalized.IndexOf('\n');
            if (singleLineOnly || lineSuffix.Length != 0)
            {
                if (newline >= 0) normalized = normalized.Substring(0, newline);
                if (lineSuffix.Length != 0) normalized = TrimRepeatedSuffix(normalized, lineSuffix);
            }
            else if (newline >= 0)
            {
                normalized = TrimRepeatedLines(normalized, nextLines, eol);
            }
            return string.IsNullOrWhiteSpace(normalized) ? string.Empty : normalized;
        }

        private static string TrimRepeatedSuffix(string text, string suffix)
        {
            // Match the longest trailing run against the start of the buffer suffix. Its original
            // spacing stays in the buffer, even if the model wrote ");" where the editor has " ) ;".
            if (string.IsNullOrWhiteSpace(suffix)) return text.TrimEnd();
            var start = text.Length;
            while (start > 0 && IsSuffixCharacter(text[start - 1])) start--;
            for (var cut = start; cut < text.Length; cut++)
            {
                if (char.IsWhiteSpace(text[cut])) continue;
                int i = cut, j = 0;
                for (; i < text.Length; i++)
                {
                    if (char.IsWhiteSpace(text[i])) continue;
                    while (j < suffix.Length && char.IsWhiteSpace(suffix[j])) j++;
                    if (j == suffix.Length || text[i] != suffix[j++]) break;
                }
                if (i != text.Length) continue;
                var end = PreservePairs(text, cut);
                if (char.IsWhiteSpace(suffix[0]))
                    while (end > 0 && char.IsWhiteSpace(text[end - 1])) end--;
                return text.Substring(0, end);
            }
            return text;
        }

        private static string TrimRepeatedLines(string text, IReadOnlyList<string> nextLines, string eol)
        {
            var lines = text.Split('\n');
            var count = lines.Length;
            while (count > 1 && string.IsNullOrWhiteSpace(lines[count - 1])) count--;
            var next = 0;
            while (next < nextLines.Count && string.IsNullOrWhiteSpace(nextLines[next])) next++;
            // Only a complete suffix of the proposal can overlap the beginning of the following
            // code. A matching line in the middle says nothing about the statements after it.
            for (int n = Math.Min(count - 1, nextLines.Count - next); n > 0; n--)
            {
                int first = count - n, matched = 0;
                while (matched < n && string.Equals(lines[first + matched].Trim(), nextLines[next + matched].Trim(), StringComparison.Ordinal))
                    matched++;
                if (matched != n) continue;
                var cut = lines[0].Length;
                for (var i = 1; i < first; i++) cut += lines[i].Length + 1;
                if (PreservePairs(text, cut) != cut) continue;
                count = first;
                while (count > 1 && string.IsNullOrWhiteSpace(lines[count - 1])) count--;
                break;
            }
            return count == 1 ? lines[0] : string.Join(eol, lines, 0, count);
        }

        // A closing token belongs to the insertion if its opener is in the retained text.
        // E.g. before ");", keep both characters of "()" in "bar()", but not the extra ");".
        private static int PreservePairs(string text, int cut)
        {
            Stack<(char Close, int Start)>? pairs = null;
            var end = cut;
            for (var i = 0; i < text.Length && (i < cut || pairs?.Count > 0); i++)
            {
                var c = text[i];
                // An unmatched '<' in e.g. check(a<b) is a comparison, not a generic argument.
                if (c is ')' or ']' or '}')
                    while (pairs?.Count > 0 && pairs.Peek().Close == '>') pairs.Pop();
                if (pairs?.Count > 0)
                {
                    var pair = pairs.Peek();
                    if (c == pair.Close)
                    {
                        pairs.Pop();
                        if (pair.Start < cut && i >= cut) end = i + 1;
                        continue;
                    }
                    if (pair.Close is '"' or '\'' or '`')
                    {
                        if (c == '\\') i++;
                        continue;
                    }
                }
                if (c == '/' && i + 1 < text.Length && text[i + 1] is '/' or '*')
                {
                    var block = text[i + 1] == '*';
                    i = block ? text.IndexOf("*/", i + 2, StringComparison.Ordinal) : text.IndexOf('\n', i + 2);
                    if (i < 0) break;
                    if (block) i++;
                    continue;
                }
                var close = c switch
                {
                    '(' => ')', '[' => ']', '{' => '}', '"' or '\'' or '`' => c,
                    '<' when i > 0 && !char.IsWhiteSpace(text[i - 1]) => '>',
                    _ => '\0',
                };
                if (close != '\0') (pairs ??= new Stack<(char, int)>()).Push((close, i));
            }
            return end;
        }

        internal static bool IsImeComposition(string? text, string? controlText, string? systemText, string? compositionText) =>
            !string.IsNullOrEmpty(compositionText) ||
            (string.IsNullOrEmpty(text) && string.IsNullOrEmpty(controlText) && string.IsNullOrEmpty(systemText));

        internal static string ExpandTabs(string text, int startColumn, int tabSize)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('\t') < 0) return text;
            var size = Math.Max(1, tabSize);
            var sb = new StringBuilder(text.Length + 8);
            var col = Math.Max(0, startColumn);
            foreach (var c in text)
            {
                if (c == '\t')
                {
                    var spaces = size - (col % size);
                    sb.Append(' ', spaces);
                    col += spaces;
                }
                else
                {
                    sb.Append(c);
                    col++;
                }
            }
            return sb.ToString();
        }

        internal static string Take(string suggestion, bool all, out string remainder)
        {
            if (all) { remainder = string.Empty; return suggestion; }
            var word = Regex.Match(suggestion, @"^\s*[\p{L}\p{M}\p{N}_]+");
            var end = word.Length;
            if (!word.Success)
            {
                while (end < suggestion.Length && char.IsWhiteSpace(suggestion[end])) end++;
                if (end < suggestion.Length) end += StringInfo.GetNextTextElement(suggestion, end).Length;
            }
            remainder = suggestion.Substring(end);
            return end == suggestion.Length ? suggestion : suggestion.Substring(0, end);
        }
    }
}
