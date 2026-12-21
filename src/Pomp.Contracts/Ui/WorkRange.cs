using System;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace Pomp.Ui
{
    /// <summary>Zero-based UTF-16 coordinates, end exclusive. No source text travels with a request target.</summary>
    public sealed class WorkRange
    {
        [JsonProperty(Required = Required.Always)] public int StartLine { get; set; }
        [JsonProperty(Required = Required.Always)] public int StartColumn { get; set; }
        [JsonProperty(Required = Required.Always)] public int EndLine { get; set; }
        [JsonProperty(Required = Required.Always)] public int EndColumn { get; set; }
        [JsonProperty(Required = Required.Always)] public string Label { get; set; } = string.Empty;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore, Required = Required.DisallowNull)]
        public string? Fingerprint { get; set; }

        /// <summary>Opaque provider identity, independent of offsets. Never substitutes for the selected text fingerprint.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore, Required = Required.DisallowNull)]
        public string? SymbolId { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore, Required = Required.DisallowNull)]
        public string? SymbolKind { get; set; }

        /// <summary>Optional single-line name inside the declaration, also in zero-based UTF-16 units.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore, Required = Required.DisallowNull)]
        public int? NameLine { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore, Required = Required.DisallowNull)]
        public int? NameColumn { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore, Required = Required.DisallowNull)]
        public int? NameLength { get; set; }

        /// <summary>Unlike a buffer edit hash, a selection fingerprint includes the exact line endings.</summary>
        public static string Hash(string text) => Hash(text, 0, text.Length);

        public static string Hash(string text, int start, int length)
        {
            // Stream long declarations without copying the selected string or encoding a whole document at once.
            const int chunk = 4096;
            var bytes = new byte[Encoding.UTF8.GetMaxByteCount(Math.Min(length, chunk))];
            using var sha = SHA256.Create();
            while (length > chunk)
            {
                var count = char.IsHighSurrogate(text[start + chunk - 1]) ? chunk - 1 : chunk;
                var written = Encoding.UTF8.GetBytes(text, start, count, bytes, 0);
                sha.TransformBlock(bytes, 0, written, bytes, 0);
                start += count;
                length -= count;
            }
            var last = Encoding.UTF8.GetBytes(text, start, length, bytes, 0);
            sha.TransformBlock(bytes, 0, last, bytes, 0);
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            const string digits = "0123456789abcdef";
            var result = new StringBuilder(64);
            foreach (var b in sha.Hash!) result.Append(digits[b >> 4]).Append(digits[b & 15]);
            return result.ToString();
        }

        /// <summary>Never clamps or relocates a stale selection, even if the same text appears elsewhere.</summary>
        public bool TryResolve(string text, out int start, out int length)
        {
            start = length = 0;
            if (StartLine < 0 || StartColumn < 0 || EndLine < StartLine || EndColumn < 0 ||
                (StartLine == EndLine && EndColumn <= StartColumn)) return false;
            var line = 0;
            var index = 0;
            bool Position(int targetLine, int column)
            {
                while (line < targetLine)
                {
                    if (index == text.Length) return false;
                    var ch = text[index++];
                    if (!LineBreak(ch)) continue;
                    if (ch == '\r' && index < text.Length && text[index] == '\n') index++;
                    line++;
                }
                if (column < 0 || column > text.Length - index) return false;
                for (var i = 0; i < column; i++) if (LineBreak(text[index++])) return false;
                return index == 0 || index == text.Length || !char.IsSurrogatePair(text, index - 1);
            }
            if (!Position(StartLine, StartColumn)) return false;
            var first = index;
            var previousColumn = StartColumn;
            if (NameLine != null || NameColumn != null || NameLength != null)
            {
                if (NameLine is not int row || NameColumn is not int col || NameLength is not int size ||
                    row < StartLine || row > EndLine || col < 0 || size <= 0 || col > text.Length - size ||
                    !Position(row, row == StartLine ? col - previousColumn : col) || !Position(row, size)) return false;
                previousColumn = col + size;
            }
            if (!Position(EndLine, EndLine == line ? EndColumn - previousColumn : EndColumn)) return false;
            if (Fingerprint != null && Fingerprint != Hash(text, first, index - first)) return false;
            start = first;
            length = index - first;
            return true;
        }

        private static bool LineBreak(char ch) => ch is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029';
    }
}
