using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Pomp.Features
{
    /// <summary>Read the data in a size-bounded resource file; never construct application types or expand alias trees.</summary>
    internal static class ResourceYaml
    {
        private static readonly Regex CoreNumber = new Regex(@"\A(?:[-+]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][-+]?[0-9]+)?|0o[0-7]+|0x[0-9a-fA-F]+|[-+]?\.(?:inf|Inf|INF)|\.(?:nan|NaN|NAN))\z", RegexOptions.CultureInvariant);

        internal static string? StringValue(object? value)
        {
            if (value is not Scalar scalar) return null;
            if (!scalar.Tag.IsEmpty) return scalar.Tag.ToString() == "tag:yaml.org,2002:str" ? scalar.Value : null;
            if (scalar.Style != ScalarStyle.Plain) return scalar.Value;
            var text = scalar.Value;
            return text is "" or "~" or "null" or "Null" or "NULL" or "true" or "True" or "TRUE" or "false" or "False" or "FALSE" || CoreNumber.IsMatch(text) ? null : text;
        }

        internal static Dictionary<string, object?> Mapping(string text)
        {
            var parser = new Parser(new StringReader(text));
            var anchors = new Dictionary<AnchorName, object?>();
            object? Node(int depth)
            {
                if (depth > 64) throw new YamlException("YAML is nested too deeply.");
                if (parser.TryConsume<AnchorAlias>(out var alias))
                    return anchors.TryGetValue(alias.Value, out var target) ? target : throw new YamlException("Unresolved or recursive YAML alias.");
                var anchor = parser.Require<NodeEvent>().Anchor;
                object? value;
                if (parser.TryConsume<Scalar>(out var scalar)) value = scalar;
                else if (parser.TryConsume<SequenceStart>(out _))
                {
                    var list = new List<object?>();
                    while (!parser.TryConsume<SequenceEnd>(out _)) list.Add(Node(depth + 1));
                    value = list;
                }
                else
                {
                    parser.Consume<MappingStart>();
                    var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                    while (!parser.TryConsume<MappingEnd>(out _))
                    {
                        var key = parser.Consume<Scalar>().Value;
                        if (map.ContainsKey(key)) throw new YamlException("Duplicate YAML key.");
                        map.Add(key, Node(depth + 1));
                    }
                    value = map;
                }
                if (!anchor.IsEmpty) anchors[anchor] = value;
                return value;
            }
            parser.Consume<StreamStart>();
            if (parser.TryConsume<StreamEnd>(out _)) return new Dictionary<string, object?>();
            parser.Consume<DocumentStart>();
            var document = Node(0);
            parser.Consume<DocumentEnd>(); parser.Consume<StreamEnd>();
            return document as Dictionary<string, object?> ?? throw new YamlException("Expected a YAML mapping.");
        }
    }
}
