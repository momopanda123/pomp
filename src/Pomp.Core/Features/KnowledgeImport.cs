using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Adapters;
using Slot = Pomp.Features.KnowledgeStorageLayout.Slot;

namespace Pomp.Features
{
    // Old names are discovery locations, never a choice of runtime reader or writer. Only recognized
    // knowledge fields are imported; credentials, unknown metadata and unapproved pieces are not model input.
    internal static class KnowledgeImport
    {
        private static readonly Regex Id = new Regex(@"\A[a-f0-9]{32}\z", RegexOptions.CultureInvariant);

        internal static string PriorFile(Slot slot) => Path.Combine(Path.GetDirectoryName(slot.LegacyJsonPath ?? slot.Target)!,
            (slot.Body ? "knowledge" : slot.Kind) + ".v3.json");

        internal static string? OldLocation(Slot slot)
        {
            if (slot.DataDirectory == null || slot.Root == null) return null;
            if (!slot.Body)
            {
                var path = LegacyStoreUpdates.LegacyPath(slot.DataDirectory, slot.Kind, slot.Root);
                return Slot.Exists(path) ? path : null;
            }
            var local = Path.Combine(ProjectData.LocalFolder(slot.Root), KnowledgeStorageLayout.FileName);
            if (Slot.Exists(local)) return local;
            foreach (var folder in new[] { "knowledge-v2", "knowledge" })
            {
                var path = LegacyStoreUpdates.LegacyPath(slot.DataDirectory, folder, slot.Root);
                if (Slot.Exists(path)) return path;
            }
            return null;
        }

        internal static bool Recoverable(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or ArgumentException or NotSupportedException or OverflowException or JsonException or FormatException or InvalidCastException;

        private static JToken Decode(string text)
        {
            using var reader = new JsonTextReader(new StringReader(text)) { MaxDepth = 12, DateParseHandling = DateParseHandling.None };
            var root = JToken.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (reader.Read()) throw new InvalidDataException("Trailing content.");
            return root;
        }

        internal static JArray Local(string text, Slot slot, string stamp)
        {
            var json = Decode(text);
            var rows = json as JArray ?? (json as JObject)?[slot.Shape.Rows] as JArray ?? throw new InvalidDataException();
            for (var i = 0; i < rows.Count; i++)
            {
                if (slot.Kind == "knowledge-order" && rows[i].Type == JTokenType.String)
                    rows[i] = new JObject { ["id"] = (string?)rows[i] };
                if (slot.Kind == "knowledge-sessions" && rows[i] is JObject row && row["sessionId"]?.Type == JTokenType.String)
                {
                    row["id"] ??= KnowledgeSelection.RowId((string)row["sessionId"]!);
                    row["updatedAt"] ??= stamp;
                }
            }
            return WorkspaceJsonFile.Parse(slot.Current.Serialize(rows), slot.Shape);
        }

        private static JToken? Present(JToken? token) => token == null || token.Type == JTokenType.Null ? null : token;

        internal static JArray Body(string text, string scope, string stamp)
        {
            var json = Decode(text);
            var obj = json as JObject;
            if (Present(obj?["knowledge"]) != null && Present(obj?["entries"]) != null) throw new InvalidDataException();
            var rows = json as JArray ?? (Present(obj?["knowledge"]) ?? Present(obj?["entries"])) as JArray;
            if (rows == null && obj != null && (Present(obj["pieces"]) != null || Present(obj["body"]) != null || Present(obj["optimized"]) != null))
                rows = new JArray(obj);
            if (rows == null) throw new InvalidDataException();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i] is not JObject row) throw new InvalidDataException();
                var id = Identifier(row, scope + ":" + i.ToString(CultureInfo.InvariantCulture));
                if (!seen.Add(id)) throw new InvalidDataException("Duplicate knowledge id.");
                var name = RequiredText(Present(row["name"]) ?? Present(row["title"])).Trim();
                var created = (string?)Present(row["createdAt"]) ?? stamp;
                var rawPieces = Present(row["pieces"]);
                var rawBody = Present(row["body"]);
                var rawText = Present(row["text"]);
                var pieces = rawPieces as JArray;
                if (rawPieces != null && pieces == null) throw new InvalidDataException("Invalid knowledge pieces.");
                if (rawBody != null || rawText != null)
                {
                    if (pieces != null || rawBody != null && rawText != null) throw new InvalidDataException("Ambiguous knowledge body.");
                    pieces = new JArray(new JObject { ["text"] = RequiredText(rawBody ?? rawText) });
                }
                // A legacy summary can be the only surviving text, but must never stand in for a proposal.
                if ((pieces == null || pieces.Count == 0) && Present(row["optimized"]) is JToken legacy)
                {
                    if (legacy is not JObject summary) throw new InvalidDataException("Invalid legacy knowledge text.");
                    pieces = new JArray(new JObject
                    {
                        ["text"] = RequiredText(summary["text"]), ["createdAt"] = Present(summary["createdAt"]) ?? created,
                        ["source"] = Present(summary["source"]), ["status"] = Present(summary["status"]),
                    });
                }
                if (pieces == null) throw new InvalidDataException("Missing knowledge pieces.");
                var cleanedPieces = new JArray();
                var rowSource = Present(row["source"]);
                var rowStatus = Present(row["status"]);
                for (var n = 0; n < pieces.Count; n++)
                {
                    if (pieces[n] is not JObject piece) throw new InvalidDataException();
                    var pieceId = Identifier(piece, id + ":" + n.ToString(CultureInfo.InvariantCulture));
                    var normalized = KnowledgeText.Normalize(RequiredText(Present(piece["text"])));
                    if (normalized.IndexOf('\0') >= 0) throw new InvalidDataException();
                    var pieceSource = Present(piece["source"]) ?? rowSource ?? new JValue("user");
                    // Missing approval on an agent proposal is never interpreted as consent.
                    var pieceStatus = Present(piece["status"]) ?? rowStatus ?? new JValue((string?)pieceSource == "agent" ? "candidate" : "saved");
                    var cleanPiece = new JObject
                    {
                        ["id"] = pieceId,
                        ["text"] = normalized,
                        ["createdAt"] = Present(piece["createdAt"]) ?? created,
                        ["source"] = pieceSource.DeepClone(),
                        ["status"] = pieceStatus.DeepClone(),
                    };
                    var rawAnchor = Present(piece["anchor"]);
                    if (rawAnchor is JObject anchor)
                    {
                        cleanPiece["anchor"] = new JObject
                        {
                            ["path"] = anchor["path"]?.DeepClone(),
                            ["startLine"] = anchor["startLine"]?.DeepClone(),
                            ["endLine"] = anchor["endLine"]?.DeepClone(),
                            ["hash"] = KnowledgeText.Hash(normalized),
                        };
                    }
                    else if (rawAnchor != null) throw new InvalidDataException("Invalid piece anchor.");
                    cleanedPieces.Add(cleanPiece);
                }
                var length = Math.Min(name.Length, KnowledgeStore.MaxNameChars);
                if (char.IsHighSurrogate(name[length - 1])) --length;
                if (name.Length > KnowledgeStore.MaxNameChars)
                {
                    var first = cleanedPieces.First as JObject;
                    cleanedPieces.Insert(0, new JObject
                    {
                        ["id"] = ContentHash.Compute(id + ":title").Substring(0, 32), ["text"] = KnowledgeText.Normalize(name),
                        ["createdAt"] = created,
                        ["source"] = first?["source"]?.DeepClone() ?? rowSource?.DeepClone() ?? new JValue("user"),
                        ["status"] = first?["status"]?.DeepClone() ?? rowStatus?.DeepClone() ?? new JValue((string?)rowSource == "agent" ? "candidate" : "saved"),
                    });
                }
                var mode = (string?)Present(row["mode"]);
                var color = (string?)Present(row["color"]);
                var roles = Present(row["roles"]) ?? (Present(row["role"]) is JToken role ? new JArray(role.DeepClone()) : new JArray());
                var teams = Present(row["teams"]) ?? (Present(row["team"]) is JToken team ? new JArray(team.DeepClone()) : new JArray());
                var result = new JObject
                {
                    ["id"] = id,
                    ["name"] = KnowledgeStore.CheckName(name.Substring(0, length)),
                    ["scope"] = scope,
                    ["color"] = color != null && Regex.IsMatch(color, @"\A#[0-9a-fA-F]{6}\z") ? color.ToUpperInvariant()
                        : KnowledgeStore.ColorRotation[i % KnowledgeStore.ColorRotation.Length],
                    ["mode"] = mode is "pinned" or "auto" or "manual" ? mode : Present(row["default"])?.Type == JTokenType.Boolean && (bool)row["default"]! ? "pinned" : "manual",
                    ["roles"] = roles.DeepClone(),
                    ["teams"] = teams.DeepClone(),
                    ["createdAt"] = created, ["updatedAt"] = (string?)Present(row["updatedAt"]) ?? created,
                    ["revision"] = Present(row["revision"])?.DeepClone() ?? new JValue(1),
                };
                if ((string?)Present(row["autoRetention"]) == "turn") result["autoRetention"] = "turn";
                KnowledgeStore.ImportPieces(result, cleanedPieces);
                KnowledgeStore.CheckRow(result);
                rows[i] = result;
            }
            return rows;
        }

        private static string RequiredText(JToken? token) => token?.Type == JTokenType.String && !string.IsNullOrWhiteSpace((string?)token)
            ? (string)token! : throw new InvalidDataException("Missing knowledge text.");

        private static string Identifier(JObject row, string key)
        {
            var token = Present(row["id"]);
            if (token == null) return ContentHash.Compute(key + "\0" + row.ToString(Formatting.None)).Substring(0, 32);
            var value = RequiredText(token);
            return Id.IsMatch(value) ? value : throw new InvalidDataException("Invalid knowledge id.");
        }
    }
}
