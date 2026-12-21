using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Text.Tagging;
using Pomp.Hosting;
using Pomp.Tools;

namespace Pomp.VisualStudio.Editor
{
    /// <summary>
    /// VS structure is evidence for a range, not a definition. Captions and automatic selection use only type/member tags.
    /// The picker also requests namespace and statement ranges, never imports, regions or comments.
    /// </summary>
    internal static class EditorStructureDeclarations
    {
        private const int MaxNameCharacters = 120;

        /// <summary>The type and member blocks of <paramref name="snapshot"/>, enclosing ones before those inside them.</summary>
        public static IReadOnlyList<SourceDeclaration> Find(IBufferTagAggregatorFactoryService factory, ITextSnapshot snapshot, CancellationToken token,
            List<(Span Span, string Category)>? blocks = null, Action? incomplete = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var result = new List<SourceDeclaration>();
            try
            {
                using var aggregator = factory.CreateTagAggregator<IStructureTag>(snapshot.TextBuffer);
                foreach (var tag in aggregator.GetTags(new SnapshotSpan(snapshot, 0, snapshot.Length)))
                {
                    token.ThrowIfCancellationRequested();
                    var type = tag.Tag.Type;
                    var isType = type == PredefinedStructureTagTypes.Type;
                    var isMember = type == PredefinedStructureTagTypes.Member;
                    string? category = null;
                    if (!isType && !isMember)
                    {
                        if (blocks == null) continue;
                        if (type == PredefinedStructureTagTypes.Namespace) category = PompLanguage.Pick("네임스페이스", "Namespace");
                        else if (type == PredefinedStructureTagTypes.Conditional) category = PompLanguage.Pick("조건", "Conditional");
                        else if (type == PredefinedStructureTagTypes.Loop) category = PompLanguage.Pick("반복", "Loop");
                        else if (type == PredefinedStructureTagTypes.Statement) category = PompLanguage.Pick("블록", "Block");
                        else continue;
                    }
                    // Don't bridge separate pieces of a projection or translate an obsolete tag over edited text.
                    if (tag.Tag.Snapshot != null && tag.Tag.Snapshot != snapshot) continue;
                    var spans = tag.Span.GetSpans(snapshot);
                    if (spans.Count != 1) continue;
                    var start = spans[0].Start.Position;
                    var end = spans[0].End.Position;
                    Include(tag.Tag.Snapshot, tag.Tag.HeaderSpan, snapshot, ref start, ref end);
                    Include(tag.Tag.Snapshot, tag.Tag.OutliningSpan, snapshot, ref start, ref end);
                    while (start < end && char.IsWhiteSpace(snapshot[start])) start++;
                    while (end > start && char.IsWhiteSpace(snapshot[end - 1])) end--;
                    if (end <= start) continue;
                    if (category != null)
                    {
                        blocks!.Add((Span.FromBounds(start, end), category));
                        continue;
                    }
                    var line = snapshot.GetLineFromPosition(start);
                    var headerEnd = tag.Tag.HeaderSpan?.End ?? line.End.Position;
                    var length = Math.Min(end, headerEnd > start ? headerEnd : line.End.Position) - start;
                    result.Add(new SourceDeclaration(isType, line.LineNumber + 1, start, end - start, Name(snapshot.GetText(start, Math.Min(length, 512)))));
                }
            }
            catch (Exception ex) when (ScopeDeclarations.ProviderError(ex))
            {
                token.ThrowIfCancellationRequested();
                incomplete?.Invoke();
            }
            result.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.Length.CompareTo(a.Length));
            result.RemoveAll(declaration => declaration.Name.Length == 0);
            for (var i = result.Count - 1; i > 0; i--)
            {
                if (result[i].Start == result[i - 1].Start && result[i].Length == result[i - 1].Length) result.RemoveAt(i);
            }

            return result;
        }

        private static void Include(ITextSnapshot? source, Span? span, ITextSnapshot snapshot, ref int start, ref int end)
        {
            if (span == null || span.Value.End > snapshot.Length || (source != null && source != snapshot)) return;
            start = Math.Min(start, span.Value.Start);
            end = Math.Max(end, span.Value.End);
        }

        /// <summary>Some services tag only multiline declarations. Preserve their ranges and fill in untagged declarations.</summary>
        internal static IReadOnlyList<SourceDeclaration> Supplement(IReadOnlyList<SourceDeclaration> structure, string path, string text, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var lexical = SourceDeclarations.Find(path, text);
            token.ThrowIfCancellationRequested();
            if (lexical == null || lexical.Count == 0) return structure;
            if (structure.Count == 0) return lexical;

            var result = new List<SourceDeclaration>(structure);
            var starts = new HashSet<(bool, int)>();
            var ends = new HashSet<(bool, int)>();
            foreach (var tag in structure)
            {
                starts.Add((tag.IsType, tag.Start));
                ends.Add((tag.IsType, tag.Start + tag.Length));
            }
            foreach (var item in lexical)
                if (!starts.Contains((item.IsType, item.Start)) && !ends.Contains((item.IsType, item.Start + item.Length))) result.Add(item);
            result.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.Length.CompareTo(a.Length));
            return result;
        }

        /// <summary>The header line as written, whitespace collapsed, at most 120 characters.</summary>
        private static string Name(string header)
        {
            var name = new StringBuilder();
            var space = false;
            foreach (var c in header)
            {
                if (name.Length == MaxNameCharacters) break;
                if (char.IsWhiteSpace(c)) { space = name.Length > 0; continue; }
                if (space) { name.Append(' '); space = false; }
                name.Append(c);
            }

            return name.ToString(0, Math.Min(name.Length, MaxNameCharacters));
        }
    }
}
