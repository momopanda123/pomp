using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;

namespace Pomp.Features
{
    /// <summary>
    /// The rules a conversation leaves out (<c>.pomp/local/rule-sessions.json</c>), by <see cref="RuleCatalog.PromptRule.Id"/>. Every other
    /// enabled rule applies, so only conversations that left one out have a row; the newest 200 are kept. It is not a field of the
    /// knowledge selection, because an older POMP refuses to read that file with a field it does not know.
    /// </summary>
    internal sealed class RuleSelection
    {
        private const int MaxRows = 200;
        internal static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        internal static readonly HashSet<string> None = new HashSet<string>(Names);

        private static readonly WorkspaceJsonFile.Shape Shape = new WorkspaceJsonFile.Shape
        {
            Folder = "rule-sessions", Rows = "selections", MaxBytes = 1024 * 1024, MaxRows = MaxRows,
            Fields = new HashSet<string>(StringComparer.Ordinal) { "id", "sessionId", "excluded" },
            CheckRow = row =>
            {
                if (row["sessionId"]?.Type != JTokenType.String || (string?)row["id"] != KnowledgeSelection.RowId((string)row["sessionId"]!) ||
                    row["excluded"] is not JArray excluded || excluded.Any(rule => rule.Type != JTokenType.String))
                    throw new InvalidDataException("Invalid rule selection.");
            },
            Busy = ("다른 창에서 규칙 선택을 쓰고 있어요.", "The rule selection is busy in another window."),
            Full = ("규칙 선택이 가득 찼어요.", "The rule selection is full."),
            Unreadable = ("규칙 선택을 읽지 못했어요: ", "The rule selection could not be read: "),
        };

        private readonly WorkspaceJsonFile file;

        internal RuleSelection(string dataDirectory, string workspaceRoot) =>
            file = WorkspaceJsonFile.At(WorkspaceJsonFile.PathFor(dataDirectory, Shape.Folder, workspaceRoot), Shape, checkWrite: () => ProjectData.Prepare(workspaceRoot));

        internal HashSet<string> Get(string sessionId) => Excluded(Row(file.Read(), sessionId));

        /// <summary>Leaves one rule out of the conversation, or takes it back in; returns what it leaves out now.</summary>
        internal HashSet<string> Set(string sessionId, string rule, bool on) => file.Mutate(rows =>
        {
            var row = Row(rows, sessionId);
            var excluded = Excluded(row);
            if (on) excluded.Remove(rule); else excluded.Add(rule);
            Replace(rows, row, sessionId, excluded);
            return excluded;
        });

        /// <summary>A retried or branched conversation goes on without the rules its source left out.</summary>
        internal void Copy(string from, string to)
        {
            if (Get(from).Count == 0) return;
            file.Mutate(rows =>
            {
                Replace(rows, Row(rows, to), to, Excluded(Row(rows, from)));
                return true;
            });
        }

        internal void Remove(string sessionId)
        {
            if (Get(sessionId).Count == 0) return;
            file.Mutate(rows => { Row(rows, sessionId)?.Remove(); return true; });
        }

        private static JObject? Row(JArray rows, string sessionId) => rows.OfType<JObject>().FirstOrDefault(row => (string?)row["sessionId"] == sessionId);

        private static HashSet<string> Excluded(JObject? row) =>
            new HashSet<string>((row?["excluded"] as JArray ?? new JArray()).Select(rule => (string)rule!), Names);

        private static void Replace(JArray rows, JObject? row, string sessionId, HashSet<string> excluded)
        {
            row?.Remove();
            if (excluded.Count == 0) return;
            rows.Add(new JObject { ["id"] = KnowledgeSelection.RowId(sessionId), ["sessionId"] = sessionId, ["excluded"] = new JArray(excluded) });
            while (rows.Count > MaxRows) rows.RemoveAt(0);
        }
    }
}
