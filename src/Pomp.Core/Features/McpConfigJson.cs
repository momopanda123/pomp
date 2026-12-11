using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Pomp.Features
{
    /// <summary>Native mcp.json uses JSON.parse, not JSON5. Never repair a rejected file as a side effect of an edit,
    /// or round unknown numeric settings through a double. Only editor-owned fields need typed strings and booleans.</summary>
    internal sealed class McpConfigJson
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly Regex Number = new Regex(@"\G-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?", RegexOptions.CultureInvariant);
        private readonly string text;
        private int at;
        private McpConfigJson(byte[] bytes) { text = Utf8.GetString(bytes); }
        internal static JObject Read(byte[] bytes)
        {
            var reader = new McpConfigJson(bytes);
            if (reader.Value(0) is not JObject root || reader.Next() != '\0' || reader.at != reader.text.Length) throw Invalid();
            return root;
        }
        private static JsonException Invalid() => new JsonException("Invalid MCP configuration JSON.");
        private char Next()
        {
            while (at < text.Length && text[at] is ' ' or '\t' or '\n' or '\r') at++;
            return at == text.Length ? '\0' : text[at];
        }
        private bool Eat(char token) { if (Next() != token) return false; at++; return true; }
        private string String()
        {
            int start = ++at; StringBuilder? decoded = null;
            while (at < text.Length)
            {
                var c = text[at++];
                if (c < ' ') throw Invalid();
                if (c == '"') return decoded == null ? text.Substring(start, at - 1 - start) : decoded.Append(text, start, at - 1 - start).ToString();
                if (c != '\\') continue;
                if (at == text.Length) throw Invalid();
                (decoded ??= new StringBuilder()).Append(text, start, at - 1 - start);
                c = text[at++];
                if (c == 'u')
                {
                    if (text.Length - at < 4 || !ushort.TryParse(text.Substring(at, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code)) throw Invalid();
                    at += 4; decoded.Append((char)code);
                }
                else decoded.Append(c switch { '"' or '\\' or '/' => c, 'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t', _ => throw Invalid() });
                start = at;
            }
            throw Invalid();
        }
        private JToken Value(int depth)
        {
            if (depth > 32) throw Invalid();
            switch (Next())
            {
                case '{':
                    at++; var obj = new JObject(); if (Eat('}')) return obj;
                    do
                    {
                        if (Next() != '"') throw Invalid(); var key = String();
                        if (!Eat(':') || obj.Property(key, StringComparison.Ordinal) != null) throw Invalid();
                        obj.Add(key, Value(depth + 1));
                    } while (Eat(','));
                    return Eat('}') ? obj : throw Invalid();
                case '[':
                    at++; var items = new JArray(); if (Eat(']')) return items;
                    do { items.Add(Value(depth + 1)); } while (Eat(','));
                    return Eat(']') ? items : throw Invalid();
                case '"': return new JValue(String());
                case 't': Literal("true"); return new JValue(true);
                case 'f': Literal("false"); return new JValue(false);
                case 'n': Literal("null"); return JValue.CreateNull();
                default:
                    var number = Number.Match(text, at); if (!number.Success) throw Invalid();
                    at += number.Length; return new JRaw(number.Value);
            }
        }
        private void Literal(string literal)
        {
            if (string.CompareOrdinal(text, at, literal, 0, literal.Length) != 0) throw Invalid();
            at += literal.Length;
        }
    }
}
