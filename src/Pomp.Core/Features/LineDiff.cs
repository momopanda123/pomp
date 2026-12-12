using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Pomp.Adapters;

namespace Pomp.Features
{
    /// <summary>One line replacement, insertion or deletion in original text coordinates.</summary>
    public sealed class DiffHunk
    {
        internal DiffHunk(int start, string before, string after)
        { Start = start; Before = before; After = after; }
        public int Start { get; }
        public int Length => Before.Length;
        public string Before { get; }
        public string After { get; }
    }

    /// <summary>Line changes used to mirror disk edits into the live editor.</summary>
    public sealed class LineDiff
    {
        private LineDiff(IReadOnlyList<DiffHunk> hunks) { Hunks = hunks; }
        public IReadOnlyList<DiffHunk> Hunks { get; }

        /// <summary>Myers shortest edit script with bounded trace memory/work and cancellation.</summary>
        public static LineDiff Create(string before, string after, CancellationToken cancellationToken = default)
        {
            if (before == null || after == null) throw new ArgumentNullException(before == null ? nameof(before) : nameof(after));
            cancellationToken.ThrowIfCancellationRequested();
            if (before == after) return new LineDiff(Array.Empty<DiffHunk>());
            if (before.Length > 2_000_000 || after.Length > 2_000_000) return Coarse(before, after);
            var a = Lines(before); var b = Lines(after);
            var max = a.Count + b.Count;
            if (max > 40000) return Coarse(before, after);
            var offset = max + 1;
            var width = 2 * max + 3;
            var v = new int[width];
            var trace = new List<int[]>();
            v[offset + 1] = 0;
            long work = 0;
            for (var d = 0; d <= max; d++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((long)(d + 1) * width > 4_000_000 || work > 4_000_000) return Coarse(before, after);
                trace.Add((int[])v.Clone());
                for (var k = -d; k <= d; k += 2)
                {
                    work++;
                    var x = k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1])
                        ? v[offset + k + 1] : v[offset + k - 1] + 1;
                    var y = x - k;
                    while (x < a.Count && y < b.Count && a[x] == b[y]) { x++; y++; work++; }
                    v[offset + k] = x;
                    if (x >= a.Count && y >= b.Count)
                        return new LineDiff(BuildHunks(a, b, Backtrack(trace, offset, a.Count, b.Count)).AsReadOnly());
                }
            }
            return Coarse(before, after);
        }

        private static LineDiff Coarse(string before, string after) =>
            new LineDiff(Array.AsReadOnly(new[] { new DiffHunk(0, before, after) }));

        private static List<char> Backtrack(List<int[]> trace, int offset, int x, int y)
        {
            var result = new List<char>();
            for (var d = trace.Count - 1; d >= 0; d--)
            {
                var v = trace[d]; var k = x - y;
                var previousK = k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1]) ? k + 1 : k - 1;
                var previousX = v[offset + previousK]; var previousY = previousX - previousK;
                while (x > previousX && y > previousY) { result.Add('='); x--; y--; }
                if (d == 0) break;
                if (x == previousX) { result.Add('+'); y--; } else { result.Add('-'); x--; }
            }
            result.Reverse();
            return result;
        }

        private static List<DiffHunk> BuildHunks(List<string> a, List<string> b, List<char> edits)
        {
            var result = new List<DiffHunk>();
            var oldLine = 0; var newLine = 0; var position = 0; var index = 0;
            while (index < edits.Count)
            {
                if (edits[index] == '=') { position += a[oldLine++].Length; newLine++; index++; continue; }
                var oldStart = oldLine; var newStart = newLine;
                while (index < edits.Count && edits[index] != '=')
                { if (edits[index++] == '-') oldLine++; else newLine++; }
                var oldCount = oldLine - oldStart; var newCount = newLine - newStart;
                // Keep a missing EOF newline with its adjacent replacement so Live tracks the boundary as one edit.
                if (oldCount > 0 && newCount > 0 && oldCount != newCount &&
                    (!EndsInBreak(a[oldLine - 1]) || !EndsInBreak(b[newLine - 1])))
                {
                    var oldText = string.Concat(a.Skip(oldStart).Take(oldCount));
                    var newText = string.Concat(b.Skip(newStart).Take(newCount));
                    result.Add(new DiffHunk(position, oldText, newText));
                    position += oldText.Length;
                    continue;
                }
                var count = Math.Max(oldCount, newCount);
                for (var i = 0; i < count; i++)
                {
                    var oldText = oldStart + i < oldLine ? a[oldStart + i] : string.Empty;
                    var newText = newStart + i < newLine ? b[newStart + i] : string.Empty;
                    result.Add(new DiffHunk(position, oldText, newText));
                    position += oldText.Length;
                }
            }
            return result;
        }

        private static bool EndsInBreak(string line) => line.Length > 0 && TextLineBreaks.IsBreak(line[line.Length - 1]);

        private static List<string> Lines(string text)
        {
            var result = new List<string>(); var start = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (!TextLineBreaks.IsBreak(text[i])) continue;
                if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                result.Add(text.Substring(start, i + 1 - start)); start = i + 1;
            }
            if (start < text.Length) result.Add(text.Substring(start));
            return result;
        }
    }
}
