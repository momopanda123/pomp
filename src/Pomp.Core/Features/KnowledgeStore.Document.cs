using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;
using Pomp.Internal;

namespace Pomp.Features
{
    internal sealed partial class KnowledgeStore
    {
        // Only normalize line endings. Markdown indentation, hard breaks and blank lines are content.
        internal static string DocumentText(string text)
        {
            if (text.IndexOf('\0') >= 0 || text.Length > MaxBytes) throw new ArgumentException(PompLanguage.Pick("지식 내용이 올바르지 않아요.", "Invalid knowledge content."));
            return text.IndexOf('\r') < 0 ? text : text.Replace("\r\n", "\n").Replace('\r', '\n');
        }

        private static string SelectionText(string text)
        {
            text = KnowledgeText.Normalize(text);
            if (text.Length == 0 || text.Length > MaxSelectionChars || text.IndexOf('\0') >= 0)
                throw new ArgumentException(PompLanguage.Pick("내용이 올바르지 않아요.", "The text is invalid."));
            return text;
        }

        private static bool ContainsParagraph(string body, string text)
        {
            for (var at = body.IndexOf(text, StringComparison.Ordinal); at >= 0; at = body.IndexOf(text, at + 1, StringComparison.Ordinal))
            {
                var end = at + text.Length;
                if ((at == 0 || at >= 2 && body[at - 1] == '\n' && body[at - 2] == '\n') &&
                    (end == body.Length || body[end] == '\n' && (end + 1 == body.Length || body[end + 1] == '\n'))) return true;
            }
            return false;
        }

        private static bool AppendText(JObject row, string text, AnchorInput? anchor)
        {
            var body = (string)row["body"]!;
            if (anchor != null)
            {
                text = SelectionText(text);
                var path = PortableRelativePath.Validate(anchor.Path);
                if (ReadAnchors(row).Any(a => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase) && a.Text == text)) return false;
                var link = new JObject { ["id"] = Guid.NewGuid().ToString("N"), ["path"] = path, ["startLine"] = anchor.StartLine, ["endLine"] = anchor.EndLine };
                CheckLocation(link);
                ((JArray)row["anchors"]!).Add(link);
                text = CodeBlock(link, text);
            }
            else
            {
                text = DocumentText(text);
                if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException(PompLanguage.Pick("추가할 내용이 없어요.", "There is no text to append."));
                if (ContainsParagraph(body, text)) return false;
            }
            var separator = body.Length == 0 || body.EndsWith("\n\n", StringComparison.Ordinal) ? "" : body[body.Length - 1] == '\n' ? "\n" : "\n\n";
            row["body"] = body + separator + text;
            return true;
        }

        // Compatibility is confined to reading. Neither the store nor the page edits legacy fragments.
        internal static void ImportPieces(JObject row, JArray pieces)
        {
            var body = new StringBuilder();
            var anchors = new JArray();
            var proposals = new JArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var token in pieces)
            {
                if (token is not JObject part || part.Properties().Any(p => p.Name is not ("id" or "text" or "status" or "source" or "createdAt" or "anchor")) ||
                    part["status"]?.Type != JTokenType.String || (string?)part["status"] is not ("saved" or "candidate"))
                    throw new InvalidDataException("Invalid legacy knowledge content.");
                CheckId(part, seen);
                CheckSuggestionFields(part);
                if ((string?)part["status"] == "candidate")
                {
                    var proposal = (JObject)part.DeepClone();
                    proposal.Remove("status");
                    proposals.Add(proposal);
                    continue;
                }
                var text = (string)part["text"]!;
                if (body.Length != 0) body.Append("\n\n");
                if (part["anchor"] is JObject anchor)
                {
                    var link = new JObject { ["id"] = (string)part["id"]!, ["path"] = (string)anchor["path"]!,
                        ["startLine"] = (int)anchor["startLine"]!, ["endLine"] = (int)anchor["endLine"]! };
                    anchors.Add(link);
                    body.Append(CodeBlock(link, text));
                }
                else body.Append(text);
            }
            row["body"] = body.ToString();
            row["anchors"] = anchors;
            row["proposals"] = proposals;
        }

        private static void CheckDocument(JObject row)
        {
            var text = (string)row["body"]!;
            if (text.IndexOf('\0') >= 0 || text.IndexOf('\r') >= 0) throw new InvalidDataException("Invalid knowledge text.");
            if (!row["anchors"]!.HasValues && !row["proposals"]!.HasValues) return;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var token in row["anchors"]!)
            {
                if (token is not JObject link || link.Properties().Any(p => p.Name is not ("id" or "path" or "startLine" or "endLine")))
                    throw new InvalidDataException("Invalid code link.");
                CheckId(link, seen);
                CheckLocation(link);
            }
            foreach (var token in row["proposals"]!)
            {
                if (token is not JObject proposal || proposal.Properties().Any(p => p.Name is not ("id" or "text" or "createdAt" or "source" or "anchor")))
                    throw new InvalidDataException("Invalid proposal.");
                CheckId(proposal, seen);
                CheckSuggestionFields(proposal);
            }
        }

        private static void CheckId(JObject item, HashSet<string> seen)
        {
            if (item["id"]?.Type != JTokenType.String || !IdRegex.IsMatch((string)item["id"]!) || !seen.Add((string)item["id"]!))
                throw new InvalidDataException("Invalid or duplicate knowledge metadata id.");
        }

        private static void CheckSuggestionFields(JObject item)
        {
            if (item["text"]?.Type != JTokenType.String || item["createdAt"]?.Type != JTokenType.String ||
                item["source"]?.Type != JTokenType.String || (string?)item["source"] is not ("user" or "editor" or "agent"))
                throw new InvalidDataException("Invalid knowledge metadata.");
            var text = (string)item["text"]!;
            if (text.Length == 0 || text.IndexOf('\0') >= 0 || text != KnowledgeText.Normalize(text)) throw new InvalidDataException("Invalid knowledge text.");
            if (item["anchor"] == null) return;
            if (item["anchor"] is not JObject anchor || anchor.Properties().Any(p => p.Name is not ("path" or "startLine" or "endLine" or "hash")) ||
                text.Length > MaxSelectionChars || anchor["hash"]?.Type != JTokenType.String || (string?)anchor["hash"] != KnowledgeText.Hash(text))
                throw new InvalidDataException("Invalid knowledge code reference.");
            CheckLocation(anchor);
        }

        private static void CheckLocation(JObject link)
        {
            if (link["path"]?.Type != JTokenType.String || link["startLine"]?.Type != JTokenType.Integer || link["endLine"]?.Type != JTokenType.Integer)
                throw new InvalidDataException("Invalid code location.");
            PortableRelativePath.Validate((string)link["path"]!);
            var start = (int)link["startLine"]!;
            var end = (int)link["endLine"]!;
            if (start < 1 || end < start || end - start > 199) throw new InvalidDataException("Invalid line range.");
        }

        private static AnchorInput? ReadLocation(JObject? link) => link == null ? null : new AnchorInput
        {
            Path = (string)link["path"]!, StartLine = (int)link["startLine"]!, EndLine = (int)link["endLine"]!,
        };

        private static IReadOnlyList<Proposal> ReadProposals(JObject row)
        {
            if (!row["proposals"]!.HasValues) return Array.Empty<Proposal>();
            return row["proposals"]!.Select(p =>
            {
                var id = (string)p["id"]!;
                var text = (string)p["text"]!;
                var link = ReadLocation(p["anchor"] as JObject);
                return new Proposal(id, text, link == null ? null : new Anchor(id, link.Path, link.StartLine, link.EndLine, text, -1));
            }).ToList();
        }

        private static string Header(JObject link) => $"`{(string)link["path"]!}` lines {(int)link["startLine"]!}–{(int)link["endLine"]!}:";

        private static string CodeBlock(JObject link, string text)
        {
            var length = 3;
            var run = 0;
            foreach (var c in text)
            {
                run = c == '`' ? run + 1 : 0;
                if (run >= length) length = run + 1;
            }
            var fence = new string('`', length);
            return Header(link) + "\n" + fence + "\n" + text + "\n" + fence;
        }

        // Only explicitly linked blocks are navigable. Ordinary Markdown isn't interpreted as metadata.
        private static IReadOnlyList<Anchor> ReadAnchors(JObject row)
        {
            if (!row["anchors"]!.HasValues) return Array.Empty<Anchor>();
            var body = (string)row["body"]!;
            var links = row["anchors"]!.Cast<JObject>().GroupBy(Header).ToDictionary(g => g.Key, g => new Queue<JObject>(g), StringComparer.Ordinal);
            var result = new List<Anchor>();
            for (var at = 0; at < body.Length && links.Count != 0;)
            {
                var lineEnd = body.IndexOf('\n', at);
                if (lineEnd < 0) break;
                var start = at;
                at = lineEnd + 1;
                if (body[start] != '`' || lineEnd <= start || body[lineEnd - 1] != ':') continue;
                var header = body.Substring(start, lineEnd - start);
                if (!links.TryGetValue(header, out var matches)) continue;
                var end = at;
                while (end < body.Length && body[end] == '`') end++;
                if (end - at < 3 || end == body.Length || body[end] != '\n') continue;
                var close = "\n" + body.Substring(at, end - at);
                var from = end + 1;
                var until = body.IndexOf(close, from, Math.Min(body.Length - from, MaxSelectionChars + close.Length), StringComparison.Ordinal);
                if (until < 0 || until + close.Length < body.Length && body[until + close.Length] != '\n') continue;
                var text = KnowledgeText.Normalize(body.Substring(from, until - from));
                if (text.Length == 0) continue;
                var link = matches.Dequeue();
                if (matches.Count == 0) links.Remove(header);
                result.Add(new Anchor((string)link["id"]!, (string)link["path"]!, (int)link["startLine"]!, (int)link["endLine"]!, text, start));
                at = until + close.Length + 1;
            }
            return result;
        }

        // An outside edit may remove or rewrite a code block. Never restore deleted text from metadata.
        internal static void PruneAnchors(JObject row)
        {
            var links = (JArray)row["anchors"]!;
            if (links.Count == 0) return;
            var current = ReadAnchors(row);
            if (current.Count == links.Count) return;
            var kept = new HashSet<string>(current.Select(a => a.Id), StringComparer.Ordinal);
            for (var i = links.Count - 1; i >= 0; --i) if (!kept.Contains((string)links[i]["id"]!)) links.RemoveAt(i);
        }

        internal void Reanchor(Knowledge knowledge, IReadOnlyList<(Anchor Link, int Start, int End)> moves) =>
            MutateTarget(knowledge.Id, knowledge.Revision, knowledge.RowHash, (_, row) =>
            {
                var links = row["anchors"]!.Cast<JObject>().ToDictionary(a => (string)a["id"]!, StringComparer.Ordinal);
                var body = new StringBuilder(knowledge.Body.Length);
                var from = 0;
                foreach (var (link, start, end) in moves) // ReadAnchors returns links in document order.
                {
                    var metadata = links[link.Id];
                    body.Append(knowledge.Body, from, link.Offset - from);
                    from = link.Offset + Header(metadata).Length;
                    metadata["startLine"] = start;
                    metadata["endLine"] = end;
                    body.Append(Header(metadata));
                }
                row["body"] = body.Append(knowledge.Body, from, knowledge.Body.Length - from).ToString();
                return knowledge.Id;
            });
    }
}
