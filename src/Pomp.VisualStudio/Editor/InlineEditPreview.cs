using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Pomp.Adapters;
using Pomp.Features;
using Pomp.VisualStudio.Adapters;

namespace Pomp.VisualStudio.Editor
{
    internal static class InlineEditPreview
    {
        // Diff only the affected complete lines, in original document coordinates. Two edits
        // on one line must have one after-image; a gap between selections is never an edit.
        internal static string Create(IReadOnlyList<PlannedChange> plan, Func<int, (int Number, int Start, int End)> lineAt,
            Func<int, int, string> read, CancellationToken token)
        {
            var preview = new StringBuilder();
            var lineDelta = 0;
            for (var i = 0; i < plan.Count;)
            {
                token.ThrowIfCancellationRequested();
                var first = i;
                var row = lineAt(plan[first].Start);
                var end = row.End;
                var ranges = new StringBuilder();
                do
                {
                    var change = plan[i++];
                    var start = i == first + 1 ? row : lineAt(change.Start);
                    var limit = change.Start + change.Length;
                    var last = lineAt(limit);
                    // The end is exclusive. Do not include the untouched next line unless a removed
                    // break joins it to the replacement. Hunk section text retains exact UTF-16 columns.
                    end = limit == last.Start && change.Length > 0 && EndsInBreak(change.NewText) ? limit : last.End;
                    ranges.Append(" [").Append(start.Number + 1).Append(':').Append(change.Start - start.Start + 1)
                        .Append(',').Append(last.Number + 1).Append(':').Append(limit - last.Start + 1).Append(')');
                } while (i < plan.Count && plan[i].Start < end);

                var before = read(row.Start, end - row.Start);
                var after = new StringBuilder(before.Length);
                var cursor = row.Start;
                for (var j = first; j < i; j++)
                {
                    var change = plan[j];
                    after.Append(before, cursor - row.Start, change.Start - cursor).Append(change.NewText);
                    cursor = change.Start + change.Length;
                }
                after.Append(before, cursor - row.Start, end - cursor);
                AppendHunks(preview, before, after.ToString(), row.Number, ref lineDelta, ranges.ToString(), token);
            }
            return preview.ToString();
        }

        private static void AppendHunks(StringBuilder preview, string before, string after, int line, ref int lineDelta,
            string ranges, CancellationToken token)
        {
            var edits = LineDiff.Create(before, after, token).Hunks;
            var oldEnd = 0;
            var newEnd = 0;
            for (var i = 0; i < edits.Count;)
            {
                var oldStart = edits[i].Start;
                var newStart = newEnd + oldStart - oldEnd;
                line += Count(before, oldEnd, oldStart);
                oldEnd = oldStart;
                newEnd = newStart;
                do
                {
                    var edit = edits[i++];
                    oldEnd += edit.Length;
                    newEnd += edit.After.Length;
                } while (i < edits.Count && edits[i].Start == oldEnd);

                var removed = Count(before, oldStart, oldEnd);
                var added = Count(after, newStart, newEnd);
                preview.Append("@@ -").Append(removed == 0 ? line : line + 1).Append(',').Append(removed)
                    .Append(" +").Append(line + lineDelta + (added == 0 ? 0 : 1)).Append(',').Append(added)
                    .Append(" @@").Append(ranges).Append('\n');
                AppendLines(preview, '-', before, oldStart, oldEnd);
                AppendLines(preview, '+', after, newStart, newEnd);
                line += removed;
                lineDelta += added - removed;
            }
        }

        private static bool EndsInBreak(string text) => text.Length != 0 && TextLineBreaks.IsBreak(text[text.Length - 1]);

        private static int Count(string text, int start, int end)
        {
            var count = end > start && !TextLineBreaks.IsBreak(text[end - 1]) ? 1 : 0;
            for (var i = start; i < end; i++)
            {
                if (!TextLineBreaks.IsBreak(text[i])) continue;
                count++;
                if (text[i] == '\r' && i + 1 < end && text[i + 1] == '\n') i++;
            }
            return count;
        }

        private static void AppendLines(StringBuilder preview, char sign, string text, int start, int end)
        {
            for (var i = start; i < end; i++)
            {
                if (!TextLineBreaks.IsBreak(text[i])) continue;
                preview.Append(sign).Append(text, start, i - start).Append('\n');
                if (text[i] == '\r' && i + 1 < end && text[i + 1] == '\n') i++;
                start = i + 1;
            }
            if (start < end) preview.Append(sign).Append(text, start, end - start).Append("\n\\ No newline at end of file\n");
        }
    }
}
