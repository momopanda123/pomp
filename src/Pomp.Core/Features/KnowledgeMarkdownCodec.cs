using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Adapters;
using Pomp.Internal;

namespace Pomp.Features
{
    /// <summary>
    /// Lossless Markdown + YAML frontmatter codec for individual knowledge files (<c>.pomp/knowledge/&lt;slug&gt;.md</c> and
    /// <c>~/.pomp/knowledge/&lt;slug&gt;.md</c>). The Markdown document is the saved content. Links and pending proposals
    /// live in frontmatter, never as additional sections of the document.
    /// </summary>
    internal static class KnowledgeMarkdownCodec
    {
        internal const int MaxFileBytes = KnowledgeStore.MaxBytes;
        private const int MaxSlugChars = 48;

        private static readonly Regex IdRegex = new Regex(@"\A[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
        private static readonly Regex FrontmatterRegex = new Regex(@"\A---\n([\s\S]*?)\n---(?:\n|\z)", RegexOptions.CultureInvariant);
        private static readonly Regex BlockItemRegex = new Regex(@"\A( +)- (.*)\z", RegexOptions.CultureInvariant);
        private static readonly Regex PieceHeaderRegex = new Regex(@"\A<!-- pomp:piece (\{.*\}) -->\z", RegexOptions.CultureInvariant);
        private static readonly Regex SummaryHeaderRegex = new Regex(@"\A<!-- pomp:summary (\{.*\}) -->\z", RegexOptions.CultureInvariant);
        private static readonly Regex StuffMarkerRegex = new Regex(@"^<!-- (!*)pomp:", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        private static readonly Regex UnstuffMarkerRegex = new Regex(@"^<!-- !(!*)pomp:", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        // Json.NET accepts comments (including commented-out approval fields), bare keys, single
        // quotes and trailing commas. Restrict the tokens here; the reader handles structure and depth.
        private static readonly Regex MetadataTokens = new Regex(
            @"\A(?>""(?>[^""\\\x00-\x1F]+|\\[""\\/bfnrtu])*""|[ \t{}\[\]:]+|,(?![ \t]*[}\]])|[1-9][0-9]*|0(?![0-9])|null|true|false)*\z",
            RegexOptions.CultureInvariant);
        private static readonly JsonSerializerSettings MetadataSettings = new JsonSerializerSettings { StringEscapeHandling = StringEscapeHandling.EscapeHtml };
        private static readonly Regex RawControls = new Regex(@"[\u007F-\u009F]", RegexOptions.CultureInvariant);
        private static readonly Regex WindowsDeviceName = new Regex(@"\A(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly HashSet<string> FrontmatterKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "id", "name", "color", "scope", "mode", "autoRetention", "use", "roles", "teams", "createdAt", "updatedAt", "revision", "anchors", "proposals"
        };

        /// <summary>Produces a filesystem-safe, readable <c>.md</c> base name from a knowledge title and id.</summary>
        internal static string SlugForName(string name, string id)
        {
            var sb = new StringBuilder();
            var prevDash = false;
            foreach (var c in (name ?? "").Trim())
            {
                if (char.IsLetterOrDigit(c) || c == '_')
                {
                    sb.Append(char.ToLowerInvariant(c));
                    prevDash = false;
                }
                else if (c == '-' || char.IsWhiteSpace(c) || c == '/' || c == '\\' || c == '.')
                {
                    if (sb.Length > 0 && !prevDash)
                    {
                        sb.Append('-');
                        prevDash = true;
                    }
                }
                else
                {
                    if (sb.Length > 0 && !prevDash)
                    {
                        sb.Append('-');
                        prevDash = true;
                    }
                }
            }

            var slug = sb.ToString().Trim('-', '.');
            if (slug.Length > MaxSlugChars)
            {
                var cut = MaxSlugChars;
                if (char.IsHighSurrogate(slug[cut - 1])) cut--;
                slug = slug.Substring(0, cut).TrimEnd('-', '.');
            }

            if (slug.Length == 0 || slug[0] == '.' || WindowsDeviceName.IsMatch(slug))
            {
                var suffix = !string.IsNullOrEmpty(id) && id.Length >= 8 ? id.Substring(0, 8) : Guid.NewGuid().ToString("N").Substring(0, 8);
                slug = "knowledge-" + suffix;
            }

            return slug;
        }

        /// <summary>Allocates a unique <c>.md</c> filename inside a directory (case-insensitive collision check).</summary>
        internal static string UniqueFileName(string name, string id, ISet<string> usedLowerNames)
        {
            var baseSlug = SlugForName(name, id);
            var candidate = baseSlug + ".md";
            if (usedLowerNames.Add(candidate.ToLowerInvariant())) return candidate;

            for (var n = 2; n <= 999; n++)
            {
                var numbered = baseSlug + "-" + n.ToString(CultureInfo.InvariantCulture) + ".md";
                if (usedLowerNames.Add(numbered.ToLowerInvariant())) return numbered;
            }

            var shortId = !string.IsNullOrEmpty(id) && id.Length >= 8 ? id.Substring(0, 8) : Guid.NewGuid().ToString("N").Substring(0, 8);
            var fallback = baseSlug + "-" + shortId + ".md";
            usedLowerNames.Add(fallback.ToLowerInvariant());
            return fallback;
        }

        // Json.NET escapes line breaks, but leaves some control characters forbidden by frontmatter unquoted.
        private static string MetadataJson(JToken value) =>
            RawControls.Replace(JsonConvert.SerializeObject(value, Formatting.None, MetadataSettings),
                match => "\\u" + ((int)match.Value[0]).ToString("x4", CultureInfo.InvariantCulture));

        /// <summary>Serializes a validated knowledge row to human-readable Markdown with YAML frontmatter.</summary>
        internal static string Serialize(JObject row)
        {
            var sb = new StringBuilder();
            sb.Append("---\n");
            sb.Append("id: ").Append(MetadataJson(row["id"]!)).Append('\n');
            sb.Append("name: ").Append(MetadataJson(row["name"]!)).Append('\n');
            sb.Append("color: ").Append(MetadataJson(row["color"]!)).Append('\n');
            sb.Append("mode: ").Append((string)row["mode"]!).Append('\n');
            var autoRetention = (string?)row["autoRetention"];
            if (autoRetention == KnowledgeStore.AutoRetentionTurn)
                sb.Append("autoRetention: ").Append(autoRetention).Append('\n');
            if (row["roles"] is JArray roles && roles.Count > 0)
                sb.Append("roles: ").Append(MetadataJson(roles)).Append('\n');
            if (row["teams"] is JArray teams && teams.Count > 0)
                sb.Append("teams: ").Append(MetadataJson(teams)).Append('\n');
            sb.Append("createdAt: ").Append(MetadataJson(row["createdAt"]!)).Append('\n');
            sb.Append("updatedAt: ").Append(MetadataJson(row["updatedAt"]!)).Append('\n');
            sb.Append("revision: ").Append((int)row["revision"]!).Append('\n');
            if (row["anchors"] is JArray anchors && anchors.Count > 0)
                sb.Append("anchors: ").Append(MetadataJson(anchors)).Append('\n');
            if (row["proposals"] is JArray proposals && proposals.Count > 0)
                sb.Append("proposals: ").Append(MetadataJson(proposals)).Append('\n');
            sb.Append("---\n\n");

            // Keep literal legacy marker lines reversible, including ones that are already escaped.
            var body = ((string)row["body"]!).Replace("\r\n", "\n").Replace('\r', '\n');
            if (body.IndexOf("<!-- ", StringComparison.Ordinal) >= 0)
                body = StuffMarkerRegex.Replace(body, "<!-- !$1pomp:");
            return sb.Append(body).Append('\n').ToString();
        }

        // Only used by the update preview. Retain identity, assignments and piece/approval boundaries.
        // A missing boundary must never turn private metadata or a proposal into a saved note.
        internal static JObject Recover(string text, string file, string scope, string stamp)
        {
            text = text.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
            var header = FrontmatterRegex.Match(text);
            var hasSummary = text.IndexOf("<!-- pomp:summary ", StringComparison.Ordinal) >= 0;
            if (!header.Success)
            {
                if (text.StartsWith("---\n", StringComparison.Ordinal) || !hasSummary)
                    throw new InvalidDataException("No safe Markdown content boundary.");
                return ParseCore(text, file, scope, stamp, repair: true);
            }
            var lines = header.Groups[1].Value.Split('\n');
            if (hasSummary || lines.Any(line => line.StartsWith("use:", StringComparison.Ordinal)))
            {
                // A valid legacy file needs no metadata repair. Preserve even an empty item's mode and retention.
                try { return ParseCore(text, file, scope, stamp, repair: true); }
                catch (Exception ex) when (KnowledgeImport.Recoverable(ex)) { /* Repair malformed frontmatter below. */ }
            }
            var fields = new List<string>();
            var list = false;
            foreach (var line in lines)
            {
                if (list && BlockItemRegex.IsMatch(line)) { fields.Add(line); continue; }
                var colon = line.IndexOf(':');
                var key = colon < 1 ? "" : line.Substring(0, colon);
                list = key is "roles" or "teams";
                if (!FrontmatterKeys.Contains(key) || key is "mode" or "autoRetention" or "scope" or "use") continue;
                if (key == "color" && !Regex.IsMatch(line.Substring(colon + 1).Trim().Trim('"', '\''), @"\A#[\da-fA-F]{6}\z")) continue;
                if (key == "revision" && (!int.TryParse(line.Substring(colon + 1), out var rev) || rev < 1)) continue;
                fields.Add(line);
            }
            fields.Add("mode: manual");
            var recovered = ParseCore("---\n" + string.Join("\n", fields) + "\n---\n" + text.Substring(header.Length), file, scope, stamp, repair: true);
            if (string.IsNullOrWhiteSpace((string?)recovered["body"]) && ((JArray)recovered["proposals"]!).Count == 0)
                throw new InvalidDataException("No recoverable knowledge content.");
            return recovered;
        }

        /// <summary>
        /// Parses a <c>.md</c> file into a canonical <see cref="KnowledgeStore"/> row and validates it via <see cref="KnowledgeStore.CheckRow(JObject)"/>.
        /// Accepts hand-authored Markdown without frontmatter and reads earlier comment-delimited files in place.
        /// </summary>
        internal static JObject Parse(string rawText, string filePath, string scope, string? fallbackTimestampUtc = null) =>
            ParseCore(rawText, filePath, scope, fallbackTimestampUtc, repair: false);

        private static JObject ParseCore(string rawText, string filePath, string scope, string? fallbackTimestampUtc, bool repair)
        {
            if (rawText == null) throw new InvalidDataException("Empty knowledge file.");
            if (rawText.IndexOf('\0') >= 0) throw new InvalidDataException("Not an ordinary Markdown file.");

            var text = rawText.Length > 0 && rawText[0] == '\uFEFF' ? rawText.Substring(1) : rawText;
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');

            var fileName = Path.GetFileName(filePath);
            var stem = Path.GetFileNameWithoutExtension(filePath);
            if (string.IsNullOrWhiteSpace(stem)) throw new InvalidDataException("Knowledge file name is empty.");

            var meta = new Dictionary<string, object?>(StringComparer.Ordinal);
            var bodyStart = 0;
            if (text.StartsWith("---\n", StringComparison.Ordinal))
            {
                var match = FrontmatterRegex.Match(text);
                if (!match.Success) throw new InvalidDataException("Unclosed frontmatter.");
                ParseFrontmatter(match.Groups[1].Value, meta);
                bodyStart = match.Length;
                if (bodyStart < text.Length && text[bodyStart] == '\n') bodyStart++;
            }
            else if (text == "---")
            {
                throw new InvalidDataException("Unclosed frontmatter.");
            }

            // Directory is authoritative for scope; reject an explicit mismatch if written.
            if (meta.TryGetValue("scope", out var declaredScopeObj))
            {
                var declaredScope = declaredScopeObj as string;
                if (declaredScope != scope) throw new InvalidDataException("Knowledge file scope mismatch.");
            }

            var id = meta.TryGetValue("id", out var idObj) && idObj is string idStr
                ? idStr
                : ContentHash.Compute("knowledge-file:" + scope + ":" + fileName.ToLowerInvariant()).Substring(0, 32);
            if (!IdRegex.IsMatch(id)) throw new InvalidDataException("Invalid knowledge id.");

            string name;
            if (meta.TryGetValue("name", out var nameObj))
            {
                if (nameObj is not string nameStr) throw new InvalidDataException("Invalid knowledge name.");
                name = KnowledgeStore.CheckName(nameStr);
            }
            else
            {
                var candidate = stem.Trim();
                if (candidate.Length > KnowledgeStore.MaxNameChars)
                {
                    var cut = KnowledgeStore.MaxNameChars;
                    if (char.IsHighSurrogate(candidate[cut - 1])) cut--;
                    candidate = candidate.Substring(0, cut).Trim();
                }
                name = KnowledgeStore.CheckName(candidate);
            }

            string color;
            if (meta.TryGetValue("color", out var colorObj))
            {
                if (colorObj is not string colorStr) throw new InvalidDataException("Invalid knowledge color.");
                color = colorStr.ToUpperInvariant();
            }
            else
            {
                var colorIdx = Math.Abs(id[0] + id[1] * 31) % KnowledgeStore.ColorRotation.Length;
                color = KnowledgeStore.ColorRotation[colorIdx];
            }

            var mode = meta.TryGetValue("mode", out var modeObj)
                ? (modeObj as string ?? throw new InvalidDataException("Invalid knowledge mode."))
                : KnowledgeStore.ModeAuto;

            string? autoRetention = null;
            if (meta.TryGetValue("autoRetention", out var retObj))
            {
                if (retObj is not string retStr) throw new InvalidDataException("Invalid knowledge autoRetention.");
                autoRetention = retStr;
            }

            if (!repair && meta.ContainsKey("use")) throw new InvalidDataException("Legacy knowledge requires an update.");

            var roles = ReadStringList(meta, "roles");
            var teams = ReadStringList(meta, "teams");

            var defaultStamp = !string.IsNullOrEmpty(fallbackTimestampUtc) ? fallbackTimestampUtc! : DateTimeOffset.UtcNow.ToString("O");
            var createdAt = meta.TryGetValue("createdAt", out var createdObj)
                ? (createdObj as string ?? throw new InvalidDataException("Invalid createdAt."))
                : defaultStamp;
            var updatedAt = meta.TryGetValue("updatedAt", out var updatedObj)
                ? (updatedObj as string ?? throw new InvalidDataException("Invalid updatedAt."))
                : createdAt;

            var revision = 1;
            if (meta.TryGetValue("revision", out var revObj))
            {
                if (revObj is not int revInt || revInt < 1) throw new InvalidDataException("Invalid knowledge revision.");
                revision = revInt;
            }

            var row = new JObject
            {
                ["id"] = id,
                ["name"] = name,
                ["color"] = color,
                ["scope"] = scope,
                ["mode"] = mode,
                ["roles"] = new JArray(roles),
                ["teams"] = new JArray(teams),
                ["createdAt"] = createdAt,
                ["updatedAt"] = updatedAt,
                ["revision"] = revision,
            };
            if (autoRetention == KnowledgeStore.AutoRetentionTurn)
                row["autoRetention"] = autoRetention;
            else if (autoRetention != null && autoRetention != KnowledgeStore.AutoRetentionSession)
                row["autoRetention"] = autoRetention; // Let CheckRow reject invalid values uniformly.

            // Remove only the separator above and one terminal newline. Blank lines, indentation
            // and Markdown hard breaks within the body are significant.
            var bodyEnd = text.Length;
            if (bodyEnd > bodyStart && text[bodyEnd - 1] == '\n') bodyEnd--;
            var body = text.Substring(bodyStart, bodyEnd - bodyStart);
            if (body.StartsWith("<!-- pomp:", StringComparison.Ordinal) || body.IndexOf("\n<!-- pomp:", StringComparison.Ordinal) >= 0)
            {
                if (meta.ContainsKey("anchors") || meta.ContainsKey("proposals"))
                    throw new InvalidDataException("Mixed knowledge document and legacy block metadata.");
                KnowledgeStore.ImportPieces(row, ParseLegacyPieces(body, id, createdAt, repair));
            }
            else
            {
                row["body"] = UnstuffLines(body);
                row["anchors"] = meta.TryGetValue("anchors", out var anchors) ? (JArray)anchors! : new JArray();
                row["proposals"] = meta.TryGetValue("proposals", out var proposals) ? (JArray)proposals! : new JArray();
            }
            KnowledgeStore.CheckRow(row);
            KnowledgeStore.PruneAnchors(row);
            return row;
        }

        private static JArray ParseLegacyPieces(string bodyText, string knowledgeId, string defaultCreatedAt, bool repair)
        {
            var pieces = new JArray();
            var usedPieceIds = new HashSet<string>(StringComparer.Ordinal);
            var implicitIndex = 0;
            var section = new List<string>();
            JObject? piece = null, summary = null;
            string? summaryText = null;
            var inSummary = false;

            void AddPlain(string text, string createdAt) => pieces.Add(new JObject
            {
                ["id"] = DeterministicPieceId(knowledgeId, "body", implicitIndex++, usedPieceIds),
                ["text"] = text, ["source"] = "user", ["status"] = "saved", ["createdAt"] = createdAt,
            });

            void Flush()
            {
                if (section.Count == 0) return;
                var text = KnowledgeText.Normalize(UnstuffLines(string.Join("\n", section)));
                section.Clear();
                if (text.Length == 0) return;
                if (inSummary) summaryText = text;
                else if (piece == null) AddPlain(text, defaultCreatedAt);
                else pieces.Add(BuildPieceRow(piece, text, knowledgeId, defaultCreatedAt, ref implicitIndex, usedPieceIds));
            }

            foreach (var line in bodyText.Split('\n'))
            {
                if (!line.StartsWith("<!-- pomp:", StringComparison.Ordinal))
                {
                    if (!inSummary || piece == null && pieces.Count == 0) section.Add(line);
                    continue;
                }

                Flush();
                var pieceMatch = PieceHeaderRegex.Match(line);
                if (pieceMatch.Success)
                {
                    piece = ParseHeaderJson(pieceMatch.Groups[1].Value);
                    inSummary = false;
                    continue;
                }

                var summaryMatch = SummaryHeaderRegex.Match(line);
                if (!summaryMatch.Success) throw new InvalidDataException("Malformed knowledge block marker.");
                if (!repair) throw new InvalidDataException("Legacy knowledge requires an update.");
                if (summary != null) throw new InvalidDataException("Duplicate knowledge summary block.");
                summary = ParseHeaderJson(summaryMatch.Groups[1].Value);
                inSummary = true;
            }

            Flush();
            // Never promote a summary when any piece marker exists, even an empty or unapproved one.
            if (piece == null && pieces.Count == 0 && summary != null && summaryText != null)
            {
                if (summary.Properties().Any(p => p.Name is not ("sourceHash" or "createdAt" or "model")) ||
                    summary["createdAt"] != null && summary["createdAt"]!.Type != JTokenType.String)
                    throw new InvalidDataException("Invalid knowledge summary metadata.");
                AddPlain(summaryText, (string?)summary["createdAt"] ?? defaultCreatedAt);
            }
            return pieces;
        }

        private static JToken ParseMetadataJson(string json)
        {
            if (!MetadataTokens.IsMatch(json)) throw new InvalidDataException("Invalid knowledge metadata.");
            try
            {
                using var reader = new JsonTextReader(new StringReader(json)) { MaxDepth = 5, DateParseHandling = DateParseHandling.None };
                var token = JToken.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                if (reader.Read()) throw new InvalidDataException("Invalid knowledge metadata.");
                return token;
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("Invalid knowledge metadata.", ex);
            }
        }

        private static JObject ParseHeaderJson(string json) =>
            ParseMetadataJson(json) as JObject ?? throw new InvalidDataException("Invalid knowledge block metadata.");

        private static JObject BuildPieceRow(JObject meta, string text, string knowledgeId, string defaultCreatedAt, ref int implicitIndex, HashSet<string> usedPieceIds)
        {
            if (meta.Properties().Any(p => p.Name is not ("id" or "source" or "status" or "createdAt" or "anchor")))
                throw new InvalidDataException("Unknown knowledge piece metadata field.");

            string pieceId;
            if (meta["id"] != null)
            {
                if (meta["id"]!.Type != JTokenType.String || !IdRegex.IsMatch((string)meta["id"]!))
                    throw new InvalidDataException("Invalid piece id.");
                pieceId = (string)meta["id"]!;
                if (!usedPieceIds.Add(pieceId)) throw new InvalidDataException("Duplicate piece id.");
            }
            else
            {
                pieceId = DeterministicPieceId(knowledgeId, "piece", implicitIndex++, usedPieceIds);
            }

            var source = meta["source"] != null ? (meta["source"]!.Type == JTokenType.String ? (string)meta["source"]! : throw new InvalidDataException("Invalid piece source.")) : "user";
            var status = meta["status"] != null ? (meta["status"]!.Type == JTokenType.String ? (string)meta["status"]! : throw new InvalidDataException("Invalid piece status.")) : "saved";
            var createdAt = meta["createdAt"] != null ? (meta["createdAt"]!.Type == JTokenType.String ? (string)meta["createdAt"]! : throw new InvalidDataException("Invalid piece createdAt.")) : defaultCreatedAt;

            var row = new JObject
            {
                ["id"] = pieceId,
                ["text"] = text,
                ["source"] = source,
                ["status"] = status,
                ["createdAt"] = createdAt,
            };

            if (meta["anchor"] is JObject anchor)
            {
                if (anchor.Properties().Any(p => p.Name is not ("path" or "startLine" or "endLine" or "hash"))
                    || anchor["path"]?.Type != JTokenType.String
                    || anchor["startLine"]?.Type != JTokenType.Integer
                    || anchor["endLine"]?.Type != JTokenType.Integer)
                    throw new InvalidDataException("Invalid piece anchor metadata.");
                // Recompute hash from normalized piece text so hand-editing anchored snippet text in VS stays valid.
                row["anchor"] = new JObject
                {
                    ["path"] = (string)anchor["path"]!,
                    ["startLine"] = (int)anchor["startLine"]!,
                    ["endLine"] = (int)anchor["endLine"]!,
                    ["hash"] = KnowledgeText.Hash(text),
                };
            }
            else if (meta["anchor"] != null)
            {
                throw new InvalidDataException("Invalid piece anchor metadata.");
            }

            return row;
        }

        private static string DeterministicPieceId(string knowledgeId, string kind, int index, HashSet<string> used)
        {
            for (var n = index; ; n++)
            {
                var candidate = ContentHash.Compute("knowledge-md:" + knowledgeId + ":" + kind + ":" + n.ToString(CultureInfo.InvariantCulture)).Substring(0, 32);
                if (used.Add(candidate)) return candidate;
            }
        }

        private static string UnstuffLines(string text) => text.IndexOf("<!-- !", StringComparison.Ordinal) < 0
            ? text : UnstuffMarkerRegex.Replace(text, "<!-- $1pomp:");

        private static List<string> ReadStringList(Dictionary<string, object?> meta, string key)
        {
            if (!meta.TryGetValue(key, out var raw)) return new List<string>();
            if (raw is not List<string> list) throw new InvalidDataException("Invalid knowledge " + key + ".");
            return list;
        }

        private static void ParseFrontmatter(string content, Dictionary<string, object?> meta)
        {
            if (content.Any(c => c != '\n' && char.IsControl(c)))
                throw new InvalidDataException("Invalid control character in frontmatter.");

            var lines = content.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.Trim().Length == 0 || line.TrimStart().StartsWith("#", StringComparison.Ordinal)) continue;
                if (line[0] == ' ') throw new InvalidDataException("Unexpected indentation in knowledge frontmatter.");
                var colon = line.IndexOf(':');
                if (colon < 1) throw new InvalidDataException("Invalid frontmatter line.");
                var key = line.Substring(0, colon);
                if (!FrontmatterKeys.Contains(key)) throw new InvalidDataException("Unknown knowledge frontmatter key: " + key);
                if (meta.ContainsKey(key)) throw new InvalidDataException("Duplicate knowledge frontmatter key: " + key);

                var rest = line.Substring(colon + 1);
                if (rest.Length > 0 && rest[0] != ' ') throw new InvalidDataException("Invalid frontmatter syntax.");
                var value = rest.Trim();

                if (key is "roles" or "teams")
                {
                    var items = new List<string>();
                    if (value.Length == 0)
                    {
                        var indent = -1;
                        while (i + 1 < lines.Length)
                        {
                            var match = BlockItemRegex.Match(lines[i + 1]);
                            if (!match.Success || (indent >= 0 && match.Groups[1].Length != indent)) break;
                            indent = match.Groups[1].Length;
                            i++;
                            items.Add(ParseScalar(match.Groups[2].Value.Trim()));
                        }
                    }
                    else if (value[0] == '[')
                    {
                        ParseFlowList(value, items);
                    }
                    else
                    {
                        throw new InvalidDataException("Invalid list value for " + key + ".");
                    }
                    meta[key] = items;
                }
                else if (key is "anchors" or "proposals")
                {
                    meta[key] = ParseMetadataJson(value) as JArray ?? throw new InvalidDataException("Invalid knowledge " + key + ".");
                }
                else if (key == "revision")
                {
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRev))
                        throw new InvalidDataException("Invalid revision.");
                    meta[key] = parsedRev;
                }
                else
                {
                    meta[key] = ParseScalar(value);
                }
            }
        }

        private static string ParseScalar(string value)
        {
            if (value.Length == 0) return "";
            if (value[0] == '"')
            {
                try
                {
                    using var reader = new JsonTextReader(new StringReader(value)) { DateParseHandling = DateParseHandling.None };
                    if (reader.Read() && reader.TokenType == JsonToken.String && reader.Value is string s && !reader.Read())
                        return s;
                }
                catch (JsonException ex)
                {
                    throw new InvalidDataException("Invalid quoted frontmatter value.", ex);
                }
                throw new InvalidDataException("Invalid quoted frontmatter value.");
            }
            if (value[0] == '\'')
            {
                if (value.Length < 2 || value[value.Length - 1] != '\'')
                    throw new InvalidDataException("Unclosed single-quoted frontmatter value.");
                return value.Substring(1, value.Length - 2).Replace("''", "'");
            }
            return value;
        }

        private static void ParseFlowList(string value, List<string> items)
        {
            try
            {
                using var reader = new JsonTextReader(new StringReader(value)) { MaxDepth = 2, DateParseHandling = DateParseHandling.None };
                var token = JToken.Load(reader);
                if (reader.Read() || token is not JArray arr) throw new InvalidDataException("Invalid flow list.");
                foreach (var item in arr)
                {
                    if (item.Type != JTokenType.String) throw new InvalidDataException("Flow list item must be a string.");
                    items.Add((string)item!);
                }
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("Invalid flow list.", ex);
            }
        }
    }
}
