using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Pomp.Features.RemoteChannels.Adapters
{
    /// <summary>
    /// The Markdown the hub writes as Matrix <c>org.matrix.custom.html</c>: fenced code, headings, inline code, bold, italic,
    /// http(s)/mailto links and line breaks; everything else stays text (escaped).
    /// </summary>
    internal static class MatrixMarkdown
    {
        private static readonly Regex Heading = new Regex(@"^(#{1,6})[ \t]+(.+?)[ \t]*#*[ \t]*$", RegexOptions.CultureInvariant);
        private static readonly Regex Link = new Regex(@"\[([^\]\n]+)\]\(((?:https?://|mailto:)[^\s)]+)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // Emphasis never spans a tag ([^<>]), so the elements it makes always nest properly.
        private static readonly Regex Bold = new Regex(@"(\*\*|__)(?=[^\s<>])([^<>]+?)(?<=[^\s<>])\1", RegexOptions.CultureInvariant);
        private static readonly Regex StarItalic = new Regex(@"(?<![\w*])\*(?=[^\s*<>])([^<>]+?)(?<=[^\s*<>])\*(?![\w*])", RegexOptions.CultureInvariant);
        private static readonly Regex UnderscoreItalic = new Regex(@"(?<![\w_])_(?=[^\s_<>])([^<>]+?)(?<=[^\s_<>])_(?![\w_])", RegexOptions.CultureInvariant);
        // Links wait as placeholders while emphasis runs; the input never contains the marker characters (Clean removes them).
        private const char PlaceholderStart = '\u0001';
        private const char PlaceholderEnd = '\u0002';
        private static readonly Regex Placeholder = new Regex("\u0001(\\d{1,9})\u0002", RegexOptions.CultureInvariant);
        private static readonly Regex Language = new Regex(@"^[A-Za-z0-9_+#.-]{1,30}$", RegexOptions.CultureInvariant);

        public static string ToHtml(string markdown)
        {
            var lines = Clean(markdown).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var html = new StringBuilder(markdown.Length + 32);
            string? fence = null;
            var firstCodeLine = false;
            var lineBreak = false;
            foreach (var line in lines)
            {
                var trimmed = line.TrimStart();
                if (fence != null)
                {
                    if (trimmed.StartsWith(fence, System.StringComparison.Ordinal) && trimmed.Trim().Trim(fence[0]).Length == 0)
                    {
                        html.Append("</code></pre>");
                        fence = null;
                        continue;
                    }
                    if (!firstCodeLine) html.Append('\n');
                    html.Append(Escape(line));
                    firstCodeLine = false;
                    continue;
                }
                if (trimmed.StartsWith("```", System.StringComparison.Ordinal) || trimmed.StartsWith("~~~", System.StringComparison.Ordinal))
                {
                    fence = trimmed.Substring(0, 3);
                    var language = trimmed.Substring(3).Trim();
                    html.Append(Language.IsMatch(language) ? "<pre><code class=\"language-" + Escape(language) + "\">" : "<pre><code>");
                    firstCodeLine = true;
                    lineBreak = false;
                    continue;
                }
                var heading = Heading.Match(line);
                if (heading.Success)
                {
                    var level = heading.Groups[1].Length.ToString(CultureInfo.InvariantCulture);
                    html.Append("<h").Append(level).Append('>').Append(Inline(heading.Groups[2].Value)).Append("</h").Append(level).Append('>');
                    lineBreak = false;
                    continue;
                }
                if (lineBreak) html.Append("<br/>");
                html.Append(Inline(line));
                lineBreak = true;
            }
            if (fence != null) html.Append("</code></pre>");
            return html.ToString();
        }

        /// <summary>
        /// The text without C0 control characters other than tab and line breaks: they have no meaning in HTML, are not allowed in
        /// XHTML, and include the placeholder markers.
        /// </summary>
        private static string Clean(string text)
        {
            var clean = true;
            foreach (var c in text)
            {
                if (c < ' ' && c != '\t' && c != '\n' && c != '\r')
                {
                    clean = false;
                    break;
                }
            }
            if (clean) return text;
            var output = new StringBuilder(text.Length);
            foreach (var c in text)
                if (c >= ' ' || c == '\t' || c == '\n' || c == '\r') output.Append(c);
            return output.ToString();
        }

        /// <summary>One line: code spans verbatim (escaped), formatting elsewhere.</summary>
        private static string Inline(string line)
        {
            var output = new StringBuilder(line.Length + 16);
            var start = 0;
            var i = 0;
            while (i < line.Length)
            {
                if (line[i] != '`')
                {
                    i++;
                    continue;
                }
                var run = 0;
                while (i + run < line.Length && line[i + run] == '`') run++;
                var marker = new string('`', run);
                var close = line.IndexOf(marker, i + run, System.StringComparison.Ordinal);
                while (close >= 0 && close + run < line.Length && line[close + run] == '`')
                    close = line.IndexOf(marker, close + run + 1, System.StringComparison.Ordinal);
                if (close < 0)
                {
                    i += run;
                    continue;
                }
                output.Append(Format(line.Substring(start, i - start)));
                var code = line.Substring(i + run, close - i - run);
                if (code.Length > 1 && code[0] == ' ' && code[code.Length - 1] == ' ') code = code.Substring(1, code.Length - 2);
                output.Append("<code>").Append(Escape(code)).Append("</code>");
                i = close + run;
                start = i;
            }
            output.Append(Format(line.Substring(start)));
            return output.ToString();
        }

        private static string Format(string text)
        {
            if (text.Length == 0) return text;
            var links = new List<string>();
            var escaped = Link.Replace(Escape(text), match =>
            {
                links.Add("<a href=\"" + match.Groups[2].Value + "\">" + Emphasis(match.Groups[1].Value) + "</a>");
                return PlaceholderStart + (links.Count - 1).ToString(CultureInfo.InvariantCulture) + PlaceholderEnd;
            });
            var formatted = Emphasis(escaped);
            if (links.Count == 0) return formatted;
            // A token that names no link (cannot happen after Clean) renders as its digits.
            return Placeholder.Replace(formatted, match =>
                int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < links.Count
                    ? links[index]
                    : match.Groups[1].Value);
        }

        private static string Emphasis(string escaped)
        {
            var text = Bold.Replace(escaped, "<strong>$2</strong>");
            text = StarItalic.Replace(text, "<em>$1</em>");
            return UnderscoreItalic.Replace(text, "<em>$1</em>");
        }

        private static string Escape(string text) =>
            text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
    }
}
