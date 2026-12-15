using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Pomp.Features.RemoteChannels
{
    /// <summary>
    /// Fits answers (Markdown) to a messenger (docs/remote-channels.md "능력과 폴백"): markdown and plain go as they are; Telegram HTML
    /// escapes &amp;&lt;&gt; and turns code into &lt;pre&gt;&lt;code&gt; / &lt;code&gt; (nothing else); Slack mrkdwn escapes &amp;&lt;&gt;
    /// and turns **bold** into *bold*. Long answers are split at paragraph, then line boundaries; code fences are closed and reopened.
    /// </summary>
    internal static class RemoteChannelRenderer
    {
        private static readonly Regex SlackBold = new Regex(@"\*\*(?=\S)(.+?)(?<=\S)\*\*", RegexOptions.CultureInvariant);

        /// <summary>Text the hub wrote itself (no formatting intended), escaped for <paramref name="markup"/>.</summary>
        public static string Escape(string text, string markup) =>
            markup == ChannelMarkup.Html || markup == ChannelMarkup.Slack ? EscapeAngles(text) : text;

        public static string Render(string markdown, string markup)
        {
            var text = Normalize(markdown);
            if (markup != ChannelMarkup.Html && markup != ChannelMarkup.Slack) return text;
            var html = markup == ChannelMarkup.Html;
            var lines = text.Split('\n');
            var output = new List<string>(lines.Length);
            string? fence = null;
            var justOpened = false;
            foreach (var line in lines)
            {
                if (FenceMarker(line) is string marker && (fence == null || ClosesFence(marker, fence)))
                {
                    if (fence == null)
                    {
                        fence = marker;
                        output.Add(html ? "<pre><code>" : "```");
                        justOpened = html;
                    }
                    else
                    {
                        fence = null;
                        if (html)
                        {
                            output[output.Count - 1] += "</code></pre>";
                            justOpened = false;
                        }
                        else
                        {
                            output.Add("```");
                        }
                    }
                    continue;
                }
                if (fence != null)
                {
                    var escaped = EscapeAngles(line);
                    if (justOpened)
                    {
                        output[output.Count - 1] += escaped;
                        justOpened = false;
                    }
                    else
                    {
                        output.Add(escaped);
                    }
                    continue;
                }
                output.Add(html ? InlineHtml(line) : InlineSlack(line));
            }
            if (fence != null)
            {
                if (html) output[output.Count - 1] += "</code></pre>";
                else output.Add("```");
            }
            return string.Join("\n", output);
        }

        /// <summary>
        /// Renders <paramref name="markdown"/> as chunks of at most <paramref name="maxLength"/> characters each. Stops after
        /// <paramref name="maxChunks"/> + 1 chunks: more than <paramref name="maxChunks"/> means it did not fit.
        /// </summary>
        public static List<string> Split(string markdown, string markup, int maxLength, int maxChunks)
        {
            maxLength = Math.Max(16, maxLength);
            var chunks = new List<string>();
            var text = Normalize(markdown).Trim('\n');
            if (Render(text, markup).Length <= maxLength)
            {
                chunks.Add(Render(text, markup));
                return chunks;
            }
            var splitter = new Splitter(markup, maxLength, maxChunks + 1, chunks);
            foreach (var paragraph in Paragraphs(text.Split('\n')))
            {
                if (splitter.Full) break;
                splitter.AddParagraph(paragraph);
            }
            splitter.Flush();
            if (chunks.Count > maxChunks + 1) chunks.RemoveRange(maxChunks + 1, chunks.Count - maxChunks - 1);
            return chunks;
        }

        private static readonly Regex HtmlTag = new Regex(@"<(/?)([A-Za-z][A-Za-z0-9]*)[^<>]*>", RegexOptions.CultureInvariant);

        /// <summary>
        /// Cuts already rendered text to <paramref name="maxLength"/> with "…": never inside a surrogate pair, an entity or a tag, and
        /// closing what the cut leaves open (Telegram HTML tags, a Markdown/mrkdwn code fence), so the result stays valid.
        /// </summary>
        public static string Fit(string text, int maxLength, string markup)
        {
            if (text.Length <= maxLength) return text;
            var budget = Math.Max(0, maxLength - 1);
            while (true)
            {
                var cut = SafeCut(text, budget, markup);
                var head = text.Substring(0, cut);
                var result = head + "…" + Closing(head, markup);
                if (result.Length <= maxLength || cut == 0) return result.Length <= maxLength ? result : "…";
                budget = Math.Max(0, cut - (result.Length - maxLength));
            }
        }

        private static int SafeCut(string text, int budget, string markup)
        {
            var cut = Math.Min(budget, text.Length);
            if (cut > 0 && cut < text.Length && char.IsHighSurrogate(text[cut - 1])) cut--;
            if (markup == ChannelMarkup.Html || markup == ChannelMarkup.Slack)
            {
                var amp = cut > 0 ? text.LastIndexOf('&', cut - 1) : -1;
                if (amp >= 0 && text.IndexOf(';', amp, cut - amp) < 0) cut = amp; // Inside "&amp;".
            }
            if (markup == ChannelMarkup.Html)
            {
                var open = cut > 0 ? text.LastIndexOf('<', cut - 1) : -1;
                if (open >= 0 && text.IndexOf('>', open, cut - open) < 0) cut = open; // Inside "<code>".
            }
            return cut;
        }

        /// <summary>What closes the tags or the code fence <paramref name="head"/> leaves open.</summary>
        private static string Closing(string head, string markup)
        {
            if (markup == ChannelMarkup.Html)
            {
                var open = new List<string>();
                foreach (Match tag in HtmlTag.Matches(head))
                {
                    var name = tag.Groups[2].Value.ToLowerInvariant();
                    if (tag.Groups[1].Value.Length == 0) open.Add(name);
                    else
                    {
                        var at = open.LastIndexOf(name);
                        if (at >= 0) open.RemoveRange(at, open.Count - at);
                    }
                }
                var closing = new StringBuilder();
                for (var i = open.Count - 1; i >= 0; i--) closing.Append("</").Append(open[i]).Append('>');
                return closing.ToString();
            }
            if (markup == ChannelMarkup.Markdown || markup == ChannelMarkup.Slack)
            {
                var fences = 0;
                for (var i = head.IndexOf("```", StringComparison.Ordinal); i >= 0; i = head.IndexOf("```", i + 3, StringComparison.Ordinal)) fences++;
                return fences % 2 == 1 ? "\n```" : "";
            }
            return "";
        }

        private sealed class Splitter
        {
            private readonly string _markup;
            private readonly int _max;
            private readonly int _limit;
            private readonly List<string> _chunks;
            private readonly List<string> _current = new List<string>();
            private string? _fence; // The open fence's marker line in _current, or null.

            public Splitter(string markup, int max, int limit, List<string> chunks)
            {
                _markup = markup;
                _max = max;
                _limit = limit;
                _chunks = chunks;
            }

            public bool Full => _chunks.Count >= _limit;

            public void AddParagraph(List<string> paragraph)
            {
                var candidate = new List<string>(_current);
                if (candidate.Count > 0) candidate.Add("");
                candidate.AddRange(paragraph);
                if (Fits(candidate, null))
                {
                    _current.Clear();
                    _current.AddRange(candidate);
                    return;
                }
                Flush();
                if (Full) return;
                if (Fits(paragraph, null))
                {
                    _current.AddRange(paragraph);
                    return;
                }
                foreach (var line in paragraph)
                {
                    if (Full) return;
                    AddLine(line);
                }
            }

            private void AddLine(string line)
            {
                var fenceAfter = FenceAfter(_fence, line);
                var candidate = new List<string>(_current) { line };
                if (Fits(candidate, fenceAfter))
                {
                    _current.Add(line);
                    _fence = fenceAfter;
                    return;
                }
                if (HasContent())
                {
                    Flush();
                    if (Full) return;
                    candidate = new List<string>(_current) { line };
                    if (Fits(candidate, fenceAfter))
                    {
                        _current.Add(line);
                        _fence = fenceAfter;
                        return;
                    }
                }
                // One line longer than a message: cut it into pieces.
                var rest = line;
                while (rest.Length > 0 && !Full)
                {
                    var take = LongestPrefix(rest);
                    _current.Add(rest.Substring(0, take));
                    rest = rest.Substring(take);
                    if (rest.Length > 0) Flush();
                }
                _fence = FenceAfter(_fence, line);
            }

            public void Flush()
            {
                if (!HasContent()) return;
                var lines = new List<string>(_current);
                if (_fence != null) lines.Add(Closing(_fence));
                _chunks.Add(RemoteChannelRenderer.Render(string.Join("\n", lines), _markup));
                _current.Clear();
                if (_fence != null) _current.Add(_fence);
            }

            /// <summary>True when the chunk has more than a reopened fence.</summary>
            private bool HasContent() => _current.Count > (_fence != null ? 1 : 0);

            private int LongestPrefix(string rest)
            {
                int low = 1, high = rest.Length, best = 1;
                while (low <= high)
                {
                    var mid = (low + high) / 2;
                    var candidate = new List<string>(_current) { rest.Substring(0, mid) };
                    if (Fits(candidate, _fence)) { best = mid; low = mid + 1; }
                    else high = mid - 1;
                }
                if (best < rest.Length && char.IsHighSurrogate(rest[best - 1]) && best > 1) best--;
                return best;
            }

            private bool Fits(List<string> lines, string? openFence)
            {
                var text = string.Join("\n", lines);
                if (openFence != null) text += "\n" + Closing(openFence);
                return RemoteChannelRenderer.Render(text, _markup).Length <= _max;
            }
        }

        private static string? FenceAfter(string? fence, string line)
        {
            var marker = FenceMarker(line);
            if (marker == null) return fence;
            if (fence == null) return line.Trim();
            return ClosesFence(marker, fence) ? null : fence;
        }

        private static string Closing(string fenceLine)
        {
            var c = fenceLine.TrimStart()[0];
            var n = 0;
            foreach (var ch in fenceLine.TrimStart()) { if (ch == c) n++; else break; }
            return new string(c, n);
        }

        /// <summary>The fence characters ("```", "~~~~") when the line opens or closes a fenced code block.</summary>
        private static string? FenceMarker(string line)
        {
            var indent = 0;
            while (indent < line.Length && line[indent] == ' ') indent++;
            if (indent > 3 || indent >= line.Length) return null;
            var c = line[indent];
            if (c != '`' && c != '~') return null;
            var n = 0;
            while (indent + n < line.Length && line[indent + n] == c) n++;
            if (n < 3) return null;
            if (c == '`' && line.IndexOf('`', indent + n) >= 0) return null;
            return new string(c, n);
        }

        private static bool ClosesFence(string marker, string openFence)
        {
            var open = Closing(openFence);
            return marker[0] == open[0] && marker.Length >= open.Length;
        }

        private static IEnumerable<List<string>> Paragraphs(string[] lines)
        {
            var current = new List<string>();
            string? fence = null;
            foreach (var line in lines)
            {
                if (fence == null && line.Trim().Length == 0)
                {
                    if (current.Count > 0) yield return current;
                    current = new List<string>();
                    continue;
                }
                current.Add(line);
                fence = FenceAfter(fence, line);
            }
            if (current.Count > 0) yield return current;
        }

        private static string InlineHtml(string line)
        {
            var output = new StringBuilder(line.Length + 16);
            ForEachInline(line,
                plain => output.Append(EscapeAngles(plain)),
                code => output.Append("<code>").Append(EscapeAngles(code)).Append("</code>"));
            return output.ToString();
        }

        private static string InlineSlack(string line)
        {
            var output = new StringBuilder(line.Length + 8);
            ForEachInline(line,
                plain => output.Append(SlackBold.Replace(EscapeAngles(plain), "*$1*")),
                code => output.Append('`').Append(EscapeAngles(code)).Append('`'));
            return output.ToString();
        }

        /// <summary>Splits a line into text and inline code spans (a run of n backticks up to the next run of exactly n).</summary>
        private static void ForEachInline(string line, Action<string> plain, Action<string> code)
        {
            var start = 0;
            var i = 0;
            while (i < line.Length)
            {
                if (line[i] != '`') { i++; continue; }
                var n = 0;
                while (i + n < line.Length && line[i + n] == '`') n++;
                var close = FindRun(line, i + n, n);
                if (close < 0) { i += n; continue; }
                if (i > start) plain(line.Substring(start, i - start));
                var inner = line.Substring(i + n, close - i - n);
                if (n > 1 && inner.Length > 1 && inner[0] == ' ' && inner[inner.Length - 1] == ' ') inner = inner.Substring(1, inner.Length - 2);
                code(inner);
                i = close + n;
                start = i;
            }
            if (start < line.Length) plain(line.Substring(start));
        }

        private static int FindRun(string line, int from, int n)
        {
            var i = from;
            while (i < line.Length)
            {
                if (line[i] != '`') { i++; continue; }
                var m = 0;
                while (i + m < line.Length && line[i + m] == '`') m++;
                if (m == n) return i;
                i += m;
            }
            return -1;
        }

        private static string EscapeAngles(string text)
        {
            if (text.IndexOfAny(new[] { '&', '<', '>' }) < 0) return text;
            return text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        }

        private static string Normalize(string text) => (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
    }
}
