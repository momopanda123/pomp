using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.VisualStudio.Text;
using Pomp.Hosting;
using Pomp.Ui;

namespace Pomp.VisualStudio.Editor
{
    internal static class ScopeSpan
    {
        internal static ComposerPrefillFile Capture(SnapshotSpan span, string path, string label, string kind = "range", string? projectPath = null)
        {
            var first = span.Start.GetContainingLine();
            var last = span.End.GetContainingLine();
            return new ComposerPrefillFile
            {
                FullPath = path, Path = Path.GetFileName(path), Kind = kind, ProjectPath = projectPath,
                Range = new WorkRange
                {
                    StartLine = first.LineNumber, StartColumn = span.Start.Position - first.Start.Position,
                    EndLine = last.LineNumber, EndColumn = span.End.Position - last.Start.Position,
                    Label = label, Fingerprint = WorkRange.Hash(span.GetText()),
                },
            };
        }

        internal static bool TryLocate(ITextSnapshot snapshot, WorkRange range, out SnapshotSpan span)
        {
            span = default;
            if ((uint)range.StartLine >= snapshot.LineCount || (uint)range.EndLine >= snapshot.LineCount) return false;
            var first = snapshot.GetLineFromLineNumber(range.StartLine);
            var last = snapshot.GetLineFromLineNumber(range.EndLine);
            if ((uint)range.StartColumn > first.Length || (uint)range.EndColumn > last.Length) return false;
            var start = first.Start + range.StartColumn;
            var end = last.Start + range.EndColumn;
            if (end <= start || !IsBoundary(snapshot, start.Position) || !IsBoundary(snapshot, end.Position)) return false;
            span = new SnapshotSpan(start, end);
            return range.Fingerprint == null || string.Equals(range.Fingerprint, WorkRange.Hash(span.GetText()), StringComparison.Ordinal);
        }

        internal static bool SplitsPair(char left, char right) =>
            (left == '\r' && right == '\n') || char.IsSurrogatePair(left, right);

        internal static bool IsBoundary(ITextSnapshot snapshot, int position) =>
            position == 0 || position == snapshot.Length || !SplitsPair(snapshot[position - 1], snapshot[position]);

        // Only the context edges can move. Never widen or shorten the requested replacement.
        internal static string Before(ITextSnapshot snapshot, int end, int limit)
        {
            var start = Math.Max(0, end - limit);
            if (!IsBoundary(snapshot, start)) start++;
            return snapshot.GetText(start, end - start);
        }

        internal static string After(ITextSnapshot snapshot, int start, int limit)
        {
            var end = start + Math.Min(limit, snapshot.Length - start);
            if (!IsBoundary(snapshot, end)) end--;
            return snapshot.GetText(start, end - start);
        }

        internal static int LastLine(WorkRange range) => range.EndLine + (range.EndColumn == 0 ? 0 : 1);

        internal static string Describe(IReadOnlyList<ScopeItem> items)
        {
            if (items.Count == 0) return PompLanguage.Pick("현재 위치", "Current position");
            var first = items[0];
            if (items.Count > 1)
            {
                var collision = items.Skip(1).FirstOrDefault(item => item.Label == first.Label);
                var name = collision == null ? first.Label : DistinctLabel(first) + ", " + DistinctLabel(collision);
                var more = items.Count - (collision == null ? 1 : 2);
                return more == 0 ? name : name + PompLanguage.Pick($" 외 {more}개", $" and {more} more");
            }
            if (first.Target.Range is not WorkRange range) return first.Label;
            var start = range.StartLine + 1;
            var last = LastLine(range);
            var lines = start == last ? start.ToString() : $"{start}–{last}";
            return Signature(first) + "   " + PompLanguage.Pick(lines + "행", "L" + lines);
        }

        private static string Signature(ScopeItem item) =>
            item.Target.Kind == "symbol" && item.AllDeclarations == null && item.Detail is { Length: > 0 } detail &&
            detail.IndexOf('\n') < 0 && detail.IndexOf('\r') < 0 ? detail : item.Label;

        internal static string DistinctLabel(ScopeItem item)
        {
            var target = item.Target;
            var name = Signature(item);
            var location = target.Range is { } range ? $":{range.StartLine + 1}:{range.StartColumn + 1}" : "";
            var path = target.FullPath;
            var project = target.ProjectPath == null ? "" : " · " + Path.GetFileName(target.ProjectPath);
            return name + " · " + path + location + project;
        }

        internal static string ToolTip(IReadOnlyList<ScopeItem> items, List<string> references)
        {
            var text = new StringBuilder();
            if (items.Count == 0) text.Append(Describe(items));
            foreach (var item in items)
            {
                if (text.Length > 0) text.AppendLine();
                text.Append(Signature(item));
                if (item.AllDeclarations is { } parts) foreach (var part in parts) Append(part);
                else Append(item.Target);
            }
            foreach (var reference in references) text.AppendLine().Append(reference);
            return text.ToString();

            void Append(ComposerPrefillFile target)
            {
                text.AppendLine().Append(target.FullPath);
                if (target.Range is { } range) text.Append($":{range.StartLine + 1}:{range.StartColumn + 1}–{LastLine(range)}");
                if (target.ProjectPath != null) text.Append(" · ").Append(target.ProjectPath);
            }
        }

        // Checks are keyed independently by ScopeTree. Keep discovered rows at their natural depth;
        // only targets outside this lookup need an extra row.
        internal static IReadOnlyList<ScopeItem> MergeCurrent(IReadOnlyList<ScopeItem> initial, IReadOnlyList<ScopeItem> candidates,
            Func<ComposerPrefillFile, bool> valid)
        {
            var seen = new HashSet<string>(candidates.Select(item => item.Key), StringComparer.Ordinal);
            List<ScopeItem>? extra = null;
            foreach (var item in initial)
            {
                if (!seen.Add(item.Key) || !(item.AllDeclarations?.All(valid) ?? valid(item.Target))) continue;
                (extra ??= new List<ScopeItem>()).Add(item);
            }
            if (extra == null) return candidates;
            if (extra.Count == 1 && extra[0].AutomaticallySelected && extra[0].Target.Range is { } member)
            {
                // A partial provider can miss the inferred declaration on the second lookup.
                var merged = new List<ScopeItem>(candidates);
                var index = merged.FindIndex(item => item.Target.Range is not { } range ||
                    (range.StartLine, range.StartColumn).CompareTo((member.StartLine, member.StartColumn)) <= 0 &&
                    (range.EndLine, range.EndColumn).CompareTo((member.EndLine, member.EndColumn)) >= 0);
                merged.Insert(index < 0 ? merged.Count : index, extra[0]);
                return merged;
            }
            extra.AddRange(candidates);
            return extra;
        }

        internal static List<ComposerPrefillFile> Expand(IReadOnlyList<ScopeItem> items, bool detached = false)
        {
            var result = new List<ComposerPrefillFile>(items.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void Add(ComposerPrefillFile target)
            {
                if (!seen.Add(ScopeItem.Identity(target))) return;
                // Resolving a reference may replace its range. It must not retarget a checked row
                // shared with the primary question or an earlier step in the related-code trail.
                result.Add(detached ? new ComposerPrefillFile
                {
                    FullPath = target.FullPath, Path = target.Path, ProjectPath = target.ProjectPath,
                    Kind = target.Kind, Range = target.Range,
                } : target);
            }
            foreach (var item in items)
            {
                if (item.AllDeclarations is { } parts) foreach (var part in parts) Add(part);
                else Add(item.Target);
            }
            return result;
        }

        internal static string? ReferenceOrder(List<ComposerPrefillFile> items)
        {
            if (!items.Exists(item => item.Kind == null) || !items.Exists(item => item.Kind != null)) return null;
            var order = new char[items.Count];
            for (var i = 0; i < items.Count; i++) order[i] = items[i].Kind == null ? 'f' : 'c';
            return new string(order);
        }

        // Each visit to the chooser contributes a new batch. Do not mutate the original
        // references until the combined question passes validation.
        internal static ComposerPrefillPayload CombineReferences(ComposerPrefillPayload earlier, ComposerPrefillPayload next)
        {
            if (earlier.Files == null && earlier.CodeReferences == null) return next;
            var files = Combine(earlier.Files, next.Files);
            var code = Combine(earlier.CodeReferences, next.CodeReferences);
            return new ComposerPrefillPayload
            {
                Files = files, CodeReferences = code,
                ReferenceOrder = files != null && code != null ? Order(earlier) + Order(next) : null,
            };

            static string Order(ComposerPrefillPayload batch) => batch.ReferenceOrder ??
                (batch.Files != null ? new string('f', batch.Files.Count) : new string('c', batch.CodeReferences!.Count));

            static List<T>? Combine<T>(List<T>? first, List<T>? second)
            {
                if (first == null || second == null) return first ?? second;
                var combined = new List<T>(first.Count + second.Count);
                combined.AddRange(first);
                combined.AddRange(second);
                return combined;
            }
        }

        // Allocate short selections in full first, then share the rest among longer spans.
        // Sorting the lengths must not reorder the selections themselves.
        internal static (int Limit, int Extra) SelectionQuota(int[] lengths, int budget)
        {
            Array.Sort(lengths);
            for (var i = 0; i < lengths.Length; i++)
            {
                var count = lengths.Length - i;
                var share = budget / count;
                if (lengths[i] > share) return (share, budget % count);
                budget -= lengths[i];
            }
            return (int.MaxValue, 0);
        }

        internal static IReadOnlyList<ComposerPrefillFile> OutlineFiles(IReadOnlyList<ScopeItem> targets)
        {
            if (targets.Count == 0) return Array.Empty<ComposerPrefillFile>();
            var files = new List<ComposerPrefillFile>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in targets)
            {
                if (item.AllDeclarations is { } parts) foreach (var part in parts) Add(part);
                else Add(item.Target);
            }
            return files;

            void Add(ComposerPrefillFile source)
            {
                if (source.Kind is "project" or "solution" or "folder" || !seen.Add(source.FullPath + "\n" + source.ProjectPath)) return;
                // Never let the first selected symbol shadow its own child in the file tree.
                files.Add(source.Range == null ? source : new ComposerPrefillFile
                {
                    FullPath = source.FullPath, Path = source.Path, ProjectPath = source.ProjectPath,
                });
            }
        }

        internal static bool SameDocument(string path, string target) =>
            Path.IsPathRooted(path) && Path.IsPathRooted(target) &&
            string.Equals(Path.GetFullPath(path), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase);

        // Never cover intervening text by merging disjoint selections, or apply two replacements to the same characters.
        internal static SnapshotSpan[]? EditableRanges(IReadOnlyList<ScopeItem> items, ITextSnapshot snapshot, string path)
        {
            if (path.Length == 0 || snapshot.Length > 500000 || snapshot.TextBuffer.CurrentSnapshot != snapshot) return null;
            var files = Expand(items);
            if (files.Count is 0 or > 5) return null;
            var spans = new SnapshotSpan[files.Count];
            for (var i = 0; i < files.Count; i++)
            {
                var file = files[i];
                if (file.Kind is not ("symbol" or "range") || file.Range?.Fingerprint == null ||
                    !SameDocument(path, file.FullPath) ||
                    !TryLocate(snapshot, file.Range, out spans[i])) return null;
            }
            Array.Sort(spans, (a, b) => a.Start.CompareTo(b.Start));
            return CanReplace(snapshot, spans) ? spans : null;
        }

        internal static bool CanReplace(ITextSnapshot snapshot, SnapshotSpan[] spans)
        {
            if (snapshot.Length > 500000 || spans.Length is 0 or > 5 || snapshot.TextBuffer.CurrentSnapshot != snapshot ||
                !snapshot.TextBuffer.CheckEditAccess()) return false;
            for (var i = 0; i < spans.Length; i++)
            {
                var span = spans[i];
                if (span.Snapshot != snapshot || span.Length > 24000 ||
                    !IsBoundary(snapshot, span.Start.Position) || !IsBoundary(snapshot, span.End.Position) ||
                    (span.IsEmpty ? spans.Length != 1 || snapshot.TextBuffer.IsReadOnly(span.Start.Position) : snapshot.TextBuffer.IsReadOnly(span.Span)) ||
                    (i > 0 && span.Start < spans[i - 1].End)) return false;
            }
            return true;
        }
    }
}
