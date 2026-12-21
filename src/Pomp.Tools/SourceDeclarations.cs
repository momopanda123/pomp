using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Pomp.Tools
{
    /// <summary>A type or member declaration found lexically in source text (<see cref="SourceDeclarations"/>).</summary>
    public sealed class SourceDeclaration
    {
        public SourceDeclaration(bool isType, int line, int start, int length, string name)
        {
            IsType = isType; Line = line; Start = start; Length = length; Name = name;
        }

        /// <summary>A class, struct, interface, enum, record, trait, impl, module, delegate or type alias; otherwise a member (function, method, constructor, operator, property, event, SQL procedure / function / view / trigger).</summary>
        public bool IsType { get; }
        /// <summary>1-based line of <see cref="Start"/>.</summary>
        public int Line { get; }
        /// <summary>Offset of the declaration's first token (attributes, annotations and decorators excluded, a C++ template header included).</summary>
        public int Start { get; }
        /// <summary>Through the body's closing brace or <c>end</c> keyword, the terminating ';', the last line of an indented body, or the end of the statement.</summary>
        public int Length { get; }
        /// <summary>Exact signature extent for scanner declarations, before display truncation. Zero for structure tags.</summary>
        public int HeaderLength { get; internal set; }
        /// <summary>Exact identifier in the original text. A zero length means the scanner did not identify a name.</summary>
        public int NameStart { get; internal set; }
        public int NameLength { get; internal set; }
        /// <summary>The signature as written, whitespace collapsed, at most 120 characters.</summary>
        public string Name { get; }
    }

    /// <summary>
    /// Declarations of a source file for editors without a language service model: the lexical scanners of the symbol outline, not a
    /// compiler. C/C++, TypeScript/JavaScript and C# outside Roslyn through the brace scanner; Python, Java, Kotlin, Go, Rust, PHP, Ruby,
    /// Swift, Scala, Dart, Lua, PowerShell, shell scripts, F#, SQL, R, Objective-C, Perl and Groovy through the declaration scanner.
    /// Lines break as in the Visual Studio editor (CR LF, CR, LF, U+0085, U+2028, U+2029), so <see cref="SourceDeclaration.Line"/> is the
    /// editor's line number.
    /// </summary>
    public static class SourceDeclarations
    {
        private const int MaxNameCharacters = 120;

        /// <summary>Whether the path alone identifies a scanner. Extensionless scripts may also be recognized from their shebang.</summary>
        public static bool SupportsPath(string path) => SymbolOutline.SupportsDeclarations(path);

        /// <summary>Declarations in source order; null when the file type is not scanned this way (Visual Basic, other extensions).</summary>
        public static IReadOnlyList<SourceDeclaration>? Find(string path, string text)
        {
            if (!SupportsPath(path) && (Path.HasExtension(path) || !text.StartsWith("#!", System.StringComparison.Ordinal))) return null;
            var lines = new List<string>();
            var starts = new List<int>();
            var lineStart = 0;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c != '\r' && c != '\n' && c != '\u0085' && c != '\u2028' && c != '\u2029') continue;
                lines.Add(text.Substring(lineStart, i - lineStart));
                starts.Add(lineStart);
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                lineStart = i + 1;
            }

            lines.Add(text.Substring(lineStart));
            starts.Add(lineStart);
            var found = SymbolOutline.FindDeclarations(path, lines);
            if (found == null) return null;
            var result = new List<SourceDeclaration>(found.Count);
            foreach (var declaration in found)
            {
                var start = starts[declaration.Line - 1] + declaration.Column;
                var end = starts[declaration.EndLine - 1] + declaration.EndColumn;
                if (declaration.TrimEnd) while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
                var head = starts[declaration.HeadLine - 1] + declaration.HeadColumn;
                if (end <= start || head < start || head > end) continue;
                var item = new SourceDeclaration(declaration.IsType, declaration.Line, start, end - start, Name(text, start, head)) { HeaderLength = head - start };
                if (declaration.NameLength > 0)
                {
                    var offset = starts[declaration.NameLine - 1] + declaration.NameColumn;
                    if (offset >= start && offset + declaration.NameLength <= head)
                    {
                        item.NameStart = offset;
                        item.NameLength = declaration.NameLength;
                    }
                }
                result.Add(item);
            }

            return result;
        }

        private static string Name(string text, int start, int end)
        {
            var name = new StringBuilder();
            var space = false;
            for (var i = start; i < end && name.Length < MaxNameCharacters; i++)
            {
                if (char.IsWhiteSpace(text[i])) { space = name.Length > 0; continue; }
                if (space) { name.Append(' '); space = false; }
                name.Append(text[i]);
            }

            return name.Length <= MaxNameCharacters ? name.ToString() : name.ToString(0, MaxNameCharacters);
        }
    }
}
