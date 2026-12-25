using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;

namespace Pomp.Features
{
    internal sealed partial class AgentHookStore
    {
        // One user-owned file per workspace. References and definitions share a lease: deleting a workflow and
        // saving a rule for it in different VS windows cannot leave a dangling reference.
        private readonly WorkspaceJsonFile workflows;
        private const int MaxWorkflows = 50, MaxWorkflowName = 80, MaxWorkflowTasks = 50, MaxWorkflowChars = 12000;
        internal const int MaxTaskChars = 600;
        internal const string DirectRunPrefix = "workflow:";
        private static readonly Regex WorkflowIdPattern = new Regex(@"\A[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
        private static bool ValidWorkflowId(string? id) => id != null && WorkflowIdPattern.IsMatch(id);

        private static readonly WorkspaceJsonFile.Shape WorkflowShape = new WorkspaceJsonFile.Shape
        {
            Folder = "workflows", Rows = "entries", MaxBytes = 4 * 1024 * 1024, MaxRows = int.MaxValue,
            Fields = RuleFields("tasks"), CheckRow = CheckWorkflowEntry,
            Busy = ("다른 창에서 워크플로를 쓰고 있어요.", "Workflows are being changed in another window."),
            Full = ("워크플로 파일이 가득 찼어요.", "The workflow file is full."),
            Unreadable = ("워크플로 파일을 읽지 못했어요: ", "The workflow file could not be read: "),
        };

        private static void CheckWorkflowEntry(JObject row)
        {
            if (row["action"] != null)
            {
                if (row["tasks"] != null) throw new InvalidDataException("Invalid workflow rule.");
                CheckRow(row, userOwned: true);
                return;
            }
            if (row.Properties().Any(p => p.Name is not ("id" or "revision" or "name" or "tasks")) ||
                row["revision"]?.Type != JTokenType.Integer || (int)row["revision"]! < 1)
                throw new InvalidDataException("Invalid workflow entry.");
            CheckWorkflow(row, normalize: false);
        }

        private static void CheckWorkflow(JObject row, bool normalize)
        {
            var rawName = row["name"]?.Type == JTokenType.String ? (string)row["name"]! : "";
            var name = rawName.Trim();
            if (name.Length is 0 or > MaxWorkflowName || (!normalize && name != rawName) || rawName.Any(char.IsControl))
                throw new ArgumentException(PompLanguage.Pick("워크플로 이름은 1~80자로 입력하세요.", "Enter a workflow name of 1 to 80 characters."));
            if (name != rawName) row["name"] = name;
            if (row["tasks"] is not JArray tasks || tasks.Count is 0 or > MaxWorkflowTasks)
                throw new ArgumentException(PompLanguage.Pick("작업은 1~50개로 입력하세요.", "Enter 1 to 50 tasks."));
            var total = 0;
            for (var i = 0; i < tasks.Count; i++)
            {
                var raw = tasks[i].Type == JTokenType.String ? (string)tasks[i]! : "";
                var text = raw.Trim();
                if (text.Length is 0 or > MaxTaskChars || (!normalize && text != raw) || raw.Any(char.IsControl))
                    throw new ArgumentException(PompLanguage.Pick("각 작업은 한 줄에 1~600자로 입력하세요.", "Enter each task on one line of 1 to 600 characters."));
                if (text != raw) tasks[i] = text;
                total += text.Length;
            }
            if (total > MaxWorkflowChars)
                throw new ArgumentException(PompLanguage.Pick("작업 전체는 12,000자까지 입력할 수 있어요.", "The tasks can contain at most 12,000 characters in total."));
        }

        private static void CheckWorkflowEntries(JArray rows)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                if (row["action"] != null) continue;
                if (!names.Add((string)row["name"]!))
                    throw new InvalidOperationException(PompLanguage.Pick("같은 이름의 워크플로가 있어요.", "A workflow with that name already exists."));
                if (names.Count > MaxWorkflows)
                    throw new InvalidOperationException(PompLanguage.Pick("작업 영역마다 워크플로를 50개까지 저장할 수 있어요.", "Save up to 50 workflows per workspace."));
            }
        }

        private JArray ReadWorkflowEntries()
        {
            var rows = workflows.Read();
            CheckWorkflowEntries(rows);
            return rows;
        }

        private static JObject FindWorkflow(JArray rows, string id, int? revision) =>
            rows.OfType<JObject>().FirstOrDefault(r => r["action"] == null && (string?)r["id"] == id && (revision == null || (int)r["revision"]! == revision))
            ?? throw new InvalidOperationException(PompLanguage.Pick("워크플로가 바뀌었거나 지워졌어요.", "The workflow changed or was deleted."));

        internal string SaveWorkflow(JObject draft, string? id, int? revision)
        {
            if (draft.Properties().Any(p => p.Name is not ("name" or "tasks")) || (id == null) != (revision == null) ||
                (id != null && (!ValidWorkflowId(id) || revision < 1)))
                throw new ArgumentException(PompLanguage.Pick("워크플로 형식이 올바르지 않아요.", "The workflow is invalid."));
            CheckWorkflow(draft, normalize: true);
            return workflows.Mutate(rows =>
            {
                CheckWorkflowEntries(rows);
                var previous = id == null ? null : FindWorkflow(rows, id, revision);
                var key = id ?? Guid.NewGuid().ToString("N");
                var row = new JObject { ["id"] = key, ["revision"] = checked((revision ?? 0) + 1), ["name"] = draft["name"], ["tasks"] = draft["tasks"] };
                if (previous == null) rows.Add(row); else previous.Replace(row);
                CheckWorkflowEntries(rows);
                return key;
            });
        }

        internal void DeleteWorkflow(string id, int revision) => workflows.Mutate(rows =>
        {
            CheckWorkflowEntries(rows);
            var row = FindWorkflow(rows, id, revision);
            var rule = rows.FirstOrDefault(r => (string?)r["workflowId"] == id);
            if (rule != null)
                throw new InvalidOperationException(PompLanguage.Pick(
                    "‘{0}’ 규칙에서 사용 중인 워크플로예요. 규칙을 먼저 바꾸거나 삭제하세요.",
                    "The rule ‘{0}’ uses this workflow. Change or delete the rule first.",
                    rule["name"]));
            row.Remove();
            return id;
        });

        internal Rule DirectWorkflowRun(string id, int revision)
        {
            var workflow = FindWorkflow(ReadWorkflowEntries(), id, revision);
            return new Rule { Id = DirectRunPrefix + id, Revision = revision, Name = (string)workflow["name"]!, Action = "workflow",
                WorkflowId = id, Event = "manual", TargetKind = "main", Access = "mode" };
        }

        // Check again after waiting for a new engine. Direct runs are pinned to the copy the user selected;
        // a saved rule follows the latest workflow but cannot run with stale permissions after a rule edit.
        internal JObject ResolveWorkflow(Rule rule)
        {
            var rows = ReadWorkflowEntries();
            var direct = rule.Id == DirectRunPrefix + rule.WorkflowId;
            if (!direct) RuleIndex(rows, rule.Id, rule.Revision, userOwned: true);
            return FindWorkflow(rows, rule.WorkflowId!, direct ? rule.Revision : (int?)null);
        }
    }
}
