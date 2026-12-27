using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;

namespace Pomp.Features
{
    /// <summary>
    /// Which knowledge is selected in each conversation (<c>.pomp/local/knowledge-sessions.json</c>): the page's context basket,
    /// continued in every message of the conversation. A conversation keeps what it picked besides the default knowledge (<c>ids</c>)
    /// and the default knowledge it unticked (<c>excluded</c>); every other default knowledge is selected in it. The newest 200
    /// conversations are kept; a malformed file fails closed (selections fall back to empty and nothing is overwritten).
    /// </summary>
    internal sealed class KnowledgeSelection
    {
        private const int MaxRows = 200;

        internal static readonly WorkspaceJsonFile.Shape Shape = new WorkspaceJsonFile.Shape
        {
            Folder = "knowledge-sessions", Rows = "selections", MaxBytes = 1024 * 1024, MaxRows = MaxRows,
            Fields = new HashSet<string>(StringComparer.Ordinal) { "id", "sessionId", "ids", "excluded", "autoIds", "updatedAt" },
            CheckRow = CheckRow,
            Busy = ("다른 창에서 지식 선택을 쓰고 있어요.", "The knowledge selection is busy in another window."),
            Full = ("지식 선택이 가득 찼어요.", "The knowledge selection is full."),
            Unreadable = ("지식 선택을 읽지 못했어요: ", "The knowledge selection could not be read: "),
        };

        private readonly KnowledgeStorageLayout.Slot slot;

        internal KnowledgeSelection(string dataDirectory, string workspaceRoot) => slot = KnowledgeStorageLayout.Sessions(dataDirectory, workspaceRoot);

        /// <summary>The row id for a conversation: the first 32 hex digits of SHA-256 of its session id.</summary>
        internal static string RowId(string sessionId)
        {
            using var sha = SHA256.Create();
            var builder = new StringBuilder(32);
            foreach (var b in sha.ComputeHash(Encoding.UTF8.GetBytes(sessionId ?? ""))) builder.Append(b.ToString("x2"));
            return builder.ToString(0, 32);
        }

        internal sealed class Choice
        {
            internal static readonly Choice None = new Choice(Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
            // Unknown exclusions are not equivalent to the user having excluded nothing.
            internal static readonly Choice Unavailable = new Choice(Array.Empty<string>(), Array.Empty<string>());
            internal Choice(IReadOnlyList<string> picked, IReadOnlyList<string> excluded, IReadOnlyList<string>? autoSticky = null)
            {
                Picked = picked;
                Excluded = excluded;
                AutoSticky = autoSticky ?? Array.Empty<string>();
            }
            /// <summary>Knowledge picked besides the defaults.</summary>
            internal IReadOnlyList<string> Picked { get; }
            /// <summary>Pinned or auto knowledge unticked in this conversation.</summary>
            internal IReadOnlyList<string> Excluded { get; }
            /// <summary>Auto-mode (session retention) knowledge selected by the helper model in this conversation.</summary>
            internal IReadOnlyList<string> AutoSticky { get; }
        }

        internal Choice Get(string sessionId)
        {
            slot.RequireReady();
            return ReadChoice(slot.Current.Read(), sessionId);
        }

        private static Choice ReadChoice(JArray rows, string sessionId)
        {
            var id = RowId(sessionId);
            var row = rows.OfType<JObject>().FirstOrDefault(r => (string?)r["id"] == id && (string?)r["sessionId"] == sessionId);
            if (row == null) return Choice.None;
            return new Choice(
                ((JArray)row["ids"]!).Select(t => (string)t!).ToList(),
                (row["excluded"] as JArray)?.Select(t => (string)t!).ToList() ?? (IReadOnlyList<string>)Array.Empty<string>(),
                (row["autoIds"] as JArray)?.Select(t => (string)t!).ToList() ?? (IReadOnlyList<string>)Array.Empty<string>());
        }

        /// <summary>Merge only the user's changes into the latest row. A background choice never wins over a pick or exclusion.</summary>
        internal Choice Merge(string sessionId, Choice previous, Choice next, IEnumerable<string> activeIds, bool automatic = false)
        {
            var changed = new HashSet<string>(activeIds, StringComparer.Ordinal);
            static HashSet<string> Difference(IReadOnlyList<string> a, IReadOnlyList<string> b)
            {
                var difference = new HashSet<string>(a, StringComparer.Ordinal);
                difference.SymmetricExceptWith(b);
                return difference;
            }
            var delta = Difference(previous.AutoSticky, next.AutoSticky);
            if (!automatic)
            {
                delta.UnionWith(Difference(previous.Picked, next.Picked));
                delta.UnionWith(Difference(previous.Excluded, next.Excluded));
            }
            changed.IntersectWith(delta);
            if (changed.Count == 0) return Get(sessionId);

            return slot.Current.Mutate(rows =>
            {
                var latest = ReadChoice(rows, sessionId);
                if (automatic)
                {
                    changed.ExceptWith(latest.Picked);
                    changed.ExceptWith(latest.Excluded);
                }
                string[] Apply(IReadOnlyList<string> saved, IReadOnlyList<string> requested) =>
                    saved.Where(id => !changed.Contains(id)).Concat(requested.Where(changed.Contains)).ToArray();
                var picked = automatic ? latest.Picked : Apply(latest.Picked, next.Picked);
                var excluded = automatic ? latest.Excluded : Apply(latest.Excluded, next.Excluded);
                var autoSticky = Apply(latest.AutoSticky, next.AutoSticky);
                var id = RowId(sessionId);
                var row = rows.OfType<JObject>().FirstOrDefault(r => (string?)r["id"] == id);
                if (row == null)
                {
                    row = new JObject { ["id"] = id, ["sessionId"] = sessionId, ["ids"] = new JArray(), ["updatedAt"] = "" };
                    rows.Add(row);
                }

                row["sessionId"] = sessionId;
                row["ids"] = new JArray(picked);
                if (excluded.Count > 0) row["excluded"] = new JArray(excluded); else row.Remove("excluded");
                if (autoSticky.Length > 0) row["autoIds"] = new JArray(autoSticky); else row.Remove("autoIds");
                row["updatedAt"] = DateTimeOffset.UtcNow.ToString("O");
                // Newest last (eviction order); the id stays stable so a re-selected conversation keeps its row.
                rows.Remove(row);
                rows.Add(row);
                while (rows.Count > MaxRows) rows.RemoveAt(0);
                return new Choice(picked, excluded, autoSticky);
            });
        }

        /// <summary>A conversation branched from another starts with the choice that one has now.</summary>
        internal void Copy(string from, string to)
        {
            slot.RequireReady();
            static JObject? Row(JArray rows, string sessionId) => rows.OfType<JObject>().FirstOrDefault(r => (string?)r["sessionId"] == sessionId);
            if (Row(slot.Current.Read(), from) == null) return;
            slot.Current.Mutate(rows =>
            {
                if (Row(rows, from)?.DeepClone() is not JObject copy) return false;
                Row(rows, to)?.Remove();
                copy["id"] = RowId(to);
                copy["sessionId"] = to;
                copy["updatedAt"] = DateTimeOffset.UtcNow.ToString("O");
                rows.Add(copy);
                while (rows.Count > MaxRows) rows.RemoveAt(0);
                return true;
            });
        }

        internal void Remove(string sessionId)
        {
            if (!KnowledgeStorageLayout.Slot.Exists(slot.Target)) return;
            slot.Current.Mutate(rows =>
            {
                foreach (var row in rows.OfType<JObject>().Where(r => (string?)r["sessionId"] == sessionId).ToArray()) row.Remove();
                return RowId(sessionId);
            });
        }

        private static void CheckRow(JObject row)
        {
            if (row["sessionId"]?.Type != JTokenType.String || row["updatedAt"]?.Type != JTokenType.String || row["ids"] is not JArray ids
                || (row["excluded"] != null && row["excluded"] is not JArray)
                || (row["autoIds"] != null && row["autoIds"] is not JArray))
                throw new InvalidDataException("Invalid selection field type.");
            if (string.IsNullOrEmpty((string)row["sessionId"]!) || (string?)row["id"] != RowId((string)row["sessionId"]!))
                throw new InvalidDataException("Invalid selection session.");
            foreach (var list in new[] { ids, row["excluded"] as JArray ?? new JArray(), row["autoIds"] as JArray ?? new JArray() })
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var token in list)
                {
                    if (token.Type != JTokenType.String || ((string)token!).Length != 32 ||
                        ((string)token!).Any(c => !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f')) || !seen.Add((string)token!))
                        throw new InvalidDataException("Invalid selection ids.");
                }
            }
        }
    }
}
