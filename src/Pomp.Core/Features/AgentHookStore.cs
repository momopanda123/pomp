using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;

namespace Pomp.Features
{
    /// <summary>
    /// Event rules of one workspace: when an agent or team run ends, or proposed cases wait for feedback, notify the user or
    /// forward a message to the main conversation, an agent or a team. Separate from the IDE save/build hooks (.pomp/hooks).
    /// Rules are data only; whether a forward may run is decided per conversation by the host (PompSession.AgentHooks.cs).
    /// Stored in the workspace's <c>.pomp/local</c>, except rules that use a saved workflow: those live with the user's
    /// workflows outside the repository. A malformed file fails closed.
    /// </summary>
    internal sealed partial class AgentHookStore
    {
        internal const int MaxMessageChars = 2000;
        internal const int MaxGlobChars = 200;
        internal static readonly string[] Events = { "agent.completed", "agent.failed", "team.completed", "team.failed", "feedback.waiting", "ide.saved", "ide.build.succeeded", "ide.build.failed", "schedule", "manual" };
        /// <summary>Actions a run of its own can take (Run now, a schedule): every action but forward, which answers an event in its conversation.</summary>
        internal static bool Runnable(Rule rule) => rule.Action == "notify" ||
            ((rule.Action == "prompt" || (rule.Action == "workflow" && ValidWorkflowId(rule.WorkflowId))) && AccessOf(rule) is "readOnly" or "mode");
        internal const int MaxRunsPerHour = 60;

        private static readonly Regex NameRegex = new Regex(@"\A[a-z0-9-]{2,40}\z", RegexOptions.CultureInvariant);
        private static HashSet<string> RuleFields(string extra) => new HashSet<string>(StringComparer.Ordinal)
        {
            "id", "name", "enabled", "event", "sourceKind", "sourceId", "glob", "schedule", "action", "targetKind", "targetId", "workflowId", "message",
            "access", "tokensPerRun", "tokensPerDay", "runsPerHour", "until", "notify", "revision", extra
        };

        private static readonly WorkspaceJsonFile.Shape Shape = new WorkspaceJsonFile.Shape
        {
            Folder = "agent-hooks", Rows = "rules", MaxBytes = 256 * 1024, MaxRows = int.MaxValue,
            Fields = RuleFields("workflow"), // Retired name-based rules.
            CheckRow = row => CheckRow(row, userOwned: false),
            Busy = ("다른 창에서 이벤트 규칙을 쓰고 있어요.", "Event rules are being changed in another window."),
            Full = ("이벤트 규칙 파일이 가득 찼어요.", "The event rule file is full."),
            Unreadable = ("이벤트 규칙 파일을 읽지 못했어요: ", "The event rule file could not be read: "),
        };

        private readonly WorkspaceJsonFile store;

        internal AgentHookStore(string dataDirectory, string workspaceRoot)
        {
            store = new WorkspaceJsonFile(dataDirectory, workspaceRoot, Shape);
            workflows = WorkspaceJsonFile.At(WorkspaceJsonFile.UserDataPath(dataDirectory, WorkflowShape.Folder, workspaceRoot), WorkflowShape);
        }

        internal sealed class Rule
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "";
            public bool Enabled { get; set; }
            public string Event { get; set; } = "agent.completed";
            public string SourceKind { get; set; } = "any";
            public string? SourceId { get; set; }
            /// <summary>ide.saved only: workspace-relative glob, default "**" (docs/architecture.md §8.10).</summary>
            public string? Glob { get; set; }
            /// <summary>schedule only: a 5-field cron expression or "once YYYY-MM-DDTHH:MM", in local time (<see cref="AutomationSchedule"/>).</summary>
            public string? Schedule { get; set; }
            /// <summary>notify, forward or a new conversation (prompt or workflow).</summary>
            public string Action { get; set; } = "notify";
            /// <summary>forward: who gets the message; prompt or workflow: whose new conversation runs it.</summary>
            public string? TargetKind { get; set; }
            public string? TargetId { get; set; }
            public string? WorkflowId { get; set; }
            public string Message { get; set; } = "";
            /// <summary>New conversation: readOnly (the default when absent) or mode (the chat's permission mode).</summary>
            public string? Access { get; set; }
            /// <summary>The model tokens one run may use; absent = no limit.</summary>
            public long? TokensPerRun { get; set; }
            /// <summary>The model tokens the rule's runs may use per local day; absent = no limit.</summary>
            public long? TokensPerDay { get; set; }
            /// <summary>Runs schedules and events may start per hour (Run now is not limited); absent = no limit.</summary>
            public int? RunsPerHour { get; set; }
            /// <summary>Any rule but a Run now one: the last local day (yyyy-MM-dd) schedules and events start it.</summary>
            public string? Until { get; set; }
            /// <summary>New conversation: "failure" (the default when absent: a failed, stopped or waiting run) or "always".</summary>
            public string? Notify { get; set; }
            public int Revision { get; set; } = 1;
        }

        // A repository can never supply a rule that runs a user's workflow, including a retired name-based rule.
        private static bool ProjectRule(JObject row) => (string?)row["action"] != "workflow" && (string?)row["access"] != "review";

        internal IReadOnlyList<Rule> List() => List(out _);

        internal IReadOnlyList<Rule> List(out JArray saved)
        {
            saved = ReadWorkflowEntries();
            var rules = new List<Rule>();
            var owned = new HashSet<string>(StringComparer.Ordinal);
            var serializer = Pomp.Json.PompJson.Serializer;
            for (var i = saved.Count - 1; i >= 0; i--)
            {
                if (saved[i]["action"] == null) continue;
                var rule = saved[i].ToObject<Rule>(serializer)!;
                owned.Add(rule.Id);
                rules.Add(rule);
                saved.RemoveAt(i);
            }
            rules.Reverse();
            foreach (var row in store.Read().OfType<JObject>())
                if (ProjectRule(row) && !owned.Contains((string)row["id"]!)) rules.Add(row.ToObject<Rule>(serializer)!);
            return rules;
        }

        private WorkspaceJsonFile RuleStore(string id) =>
            ReadWorkflowEntries().Any(row => row["action"] != null && (string?)row["id"] == id) ? workflows : store;

        /// <summary>Creates (no id) or replaces (id + revision) a rule in its original store.</summary>
        internal string Save(Rule input, string? id, int revision)
        {
            var rule = Validate(input);
            var target = rule.Action == "workflow" ? workflows : store;
            if (target == store && id != null && RuleStore(id) != store)
                throw new InvalidOperationException(PompLanguage.Pick("워크플로 규칙은 다른 동작으로 바꿀 수 없어요. 새 규칙을 만드세요.", "Create a new rule to switch between workflow and other actions."));
            return target.Mutate(rows =>
            {
                if (target == workflows)
                {
                    CheckWorkflowEntries(rows);
                    FindWorkflow(rows, rule.WorkflowId!, null);
                }
                if (id == null && revision <= 0)
                {
                    rule.Id = Guid.NewGuid().ToString("N"); rule.Revision = 1;
                    rows.Add(Row(rule));
                    return rule.Id;
                }

                var index = RuleIndex(rows, id ?? "", revision, target == workflows);
                rule.Id = id!; rule.Revision = checked(revision + 1);
                rows[index] = Row(rule);
                return rule.Id;
            });
        }

        internal void Delete(string id, int revision)
        {
            var target = RuleStore(id);
            target.Mutate(rows => { rows.RemoveAt(RuleIndex(rows, id, revision, target == workflows)); return id; });
        }

        /// <summary>Switches the rule off as a new revision (its runs failed again and again); false when it is gone or already off.</summary>
        internal bool SwitchOff(string id)
        {
            var target = RuleStore(id);
            return target.Mutate(rows =>
            {
                var row = rows.OfType<JObject>().FirstOrDefault(r => (string?)r["id"] == id);
                if (row == null || !ActiveRule(row, target == workflows) || (bool?)row["enabled"] != true) return false;
                row["enabled"] = false;
                row["revision"] = checked((int)row["revision"]! + 1);
                return true;
            });
        }

        /// <summary>The run access of a new conversation: read only unless the rule says otherwise.</summary>
        internal static string AccessOf(Rule rule) => rule.Access ?? "readOnly";

        /// <summary>Whether the rule's end date is behind the local day of <paramref name="now"/>: schedules and events no longer start it.</summary>
        internal static bool Ended(Rule rule, DateTimeOffset now, TimeZoneInfo zone) =>
            rule.Until != null && DateTime.TryParseExact(rule.Until, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var last)
            && TimeZoneInfo.ConvertTime(now, zone).Date > last.Date;

        private static bool ActiveRule(JObject row, bool userOwned) => userOwned ? row["action"] != null : ProjectRule(row);

        private static int RuleIndex(JArray rows, string id, int revision, bool userOwned)
        {
            for (var i = 0; i < rows.Count; i++)
                if ((string?)rows[i]["id"] == id && (int)rows[i]["revision"]! == revision && ActiveRule((JObject)rows[i], userOwned)) return i;
            throw new InvalidOperationException(PompLanguage.Pick("규칙이 바뀌었거나 지워졌어요.", "The rule changed or was deleted."));
        }

        private static JObject Row(Rule rule) => JObject.FromObject(rule, JsonSerializer.Create(Pomp.Json.PompJson.Settings));

        internal static Rule Validate(Rule input)
        {
            var name = (input.Name ?? "").Trim(); var message = (input.Message ?? "").Trim();
            if (name.Length == 0 || name.Length > 60 || name.Any(char.IsControl)) throw new ArgumentException(PompLanguage.Pick("규칙 이름이 올바르지 않아요.", "The rule name is invalid."));
            if (!Events.Contains(input.Event)) throw new ArgumentException(PompLanguage.Pick("알 수 없는 이벤트예요.", "Unknown event."));
            var teamEvent = input.Event.StartsWith("team.", StringComparison.Ordinal);
            var ideEvent = input.Event.StartsWith("ide.", StringComparison.Ordinal);
            var glob = input.Glob;
            if (ideEvent)
            {
                // Routine rules (docs/architecture.md §8.10) watch the whole IDE, not one agent or team.
                if (input.SourceKind != "any" || input.SourceId != null) throw Bad();
                // A glob filters only saves; build outcomes have no path to match.
                if (input.Event == "ide.saved")
                {
                    glob = (input.Glob ?? "").Trim();
                    if (glob.Length == 0) glob = "**";
                    if (glob.Length > MaxGlobChars || glob.Any(char.IsControl)) throw new ArgumentException(PompLanguage.Pick("저장 경로가 올바르지 않아요.", "The save path is invalid."));
                    try { ProjectHook.Pattern(glob); }
                    catch (ArgumentException) { throw new ArgumentException(PompLanguage.Pick("저장 경로가 올바르지 않아요.", "The save path is invalid.")); }
                }
                else if (input.Glob != null) throw Bad();
            }
            else if (input.Glob != null) throw Bad();
            // A schedule or Run now has no event source: it watches nothing.
            var ownRun = input.Event is "schedule" or "manual";
            if (ownRun && (input.SourceKind != "any" || input.SourceId != null)) throw Bad();
            if (input.SourceKind == "any") { if (input.SourceId != null) throw Bad(); }
            else if ((input.SourceKind == "agent" && !teamEvent && input.Event != "feedback.waiting") || (input.SourceKind == "team" && teamEvent)) { if (input.SourceId == null || !NameRegex.IsMatch(input.SourceId)) throw Bad(); }
            else throw Bad();
            string? schedule = null;
            if (input.Event == "schedule") schedule = AutomationSchedule.Parse(input.Schedule).Text;
            else if (input.Schedule != null) throw Bad();
            if (input.Action != "workflow" && input.WorkflowId != null) throw Bad();
            switch (input.Action)
            {
                case "notify":
                    if (input.TargetKind != null || input.TargetId != null) throw Bad();
                    break;
                case "forward":
                    // A forward answers an event in the conversation it happened in; a schedule or Run now has none.
                    if (ownRun) throw Bad();
                    CheckTarget(input);
                    if (message.Length == 0) throw new ArgumentException(PompLanguage.Pick("보낼 메시지가 비어 있어요.", "The message to send is empty."));
                    if (teamEvent && input.TargetKind == "team" && input.TargetId == input.SourceId)
                        throw new ArgumentException(PompLanguage.Pick("전달 대상이 출발 팀과 같아요.", "The target is the same as the source team."));
                    break;
                case "workflow":
                    CheckTarget(input);
                    if (!ValidWorkflowId(input.WorkflowId)) throw Bad();
                    break;
                case "prompt":
                    CheckTarget(input);
                    if (message.Length == 0) throw new ArgumentException(PompLanguage.Pick("실행할 내용이 비어 있어요.", "The prompt to run is empty."));
                    break;
                default: throw Bad();
            }
            if (message.Length > MaxMessageChars || message.Any(c => char.IsControl(c) && c != '\n' && c != '\r' && c != '\t'))
                throw new ArgumentException(PompLanguage.Pick("메시지가 올바르지 않아요.", "The message is invalid."));
            // Run safety: what a run of its own may do and spend, for the actions that open a conversation.
            string? access = null, notify = null;
            if (input.Action is "prompt" or "workflow")
            {
                if (!Runnable(input)) throw Bad();
                access = AccessOf(input);
                notify = input.Notify ?? "failure";
                if (notify is not ("failure" or "always")) throw Bad();
                CheckTokens(input.TokensPerRun); CheckTokens(input.TokensPerDay);
                if (input.RunsPerHour is int perHour && (perHour < 1 || perHour > MaxRunsPerHour))
                    throw new ArgumentException(PompLanguage.Pick("시간당 실행 수는 1에서 " + MaxRunsPerHour + " 사이여야 해요.", "Runs per hour must be from 1 to " + MaxRunsPerHour + "."));
            }
            else if (input.Access != null || input.Notify != null || input.TokensPerRun != null || input.TokensPerDay != null || input.RunsPerHour != null) throw Bad();
            string? until = null;
            if (input.Until != null)
            {
                // Run now has no schedule or event to end.
                if (input.Event == "manual") throw Bad();
                if (!DateTime.TryParseExact(input.Until, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var last))
                    throw new ArgumentException(PompLanguage.Pick("종료일이 올바르지 않아요.", "The end date is invalid."));
                until = last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            return new Rule { Name = name, Enabled = input.Enabled, Event = input.Event, SourceKind = input.SourceKind, SourceId = input.SourceId, Glob = glob, Schedule = schedule,
                Action = input.Action, TargetKind = input.TargetKind, TargetId = input.TargetId, WorkflowId = input.WorkflowId, Message = message,
                Access = access, TokensPerRun = input.TokensPerRun, TokensPerDay = input.TokensPerDay, RunsPerHour = input.RunsPerHour, Until = until, Notify = notify, Revision = input.Revision };

            static void CheckTokens(long? tokens)
            {
                if (tokens is long value && (value < GoalRunner.MinTokenBudget || value > GoalRunner.MaxTokenBudget))
                    throw new ArgumentException(PompLanguage.Pick("토큰 한도는 " + GoalRunner.MinTokenBudget.ToString("N0", CultureInfo.InvariantCulture) + "에서 " + GoalRunner.MaxTokenBudget.ToString("N0", CultureInfo.InvariantCulture) + " 사이의 정수여야 해요.",
                        "A token limit must be a whole number from " + GoalRunner.MinTokenBudget.ToString("N0", CultureInfo.InvariantCulture) + " to " + GoalRunner.MaxTokenBudget.ToString("N0", CultureInfo.InvariantCulture) + "."));
            }

            static void CheckTarget(Rule input)
            {
                if (input.TargetKind == "main") { if (input.TargetId != null) throw Bad(); }
                else if (input.TargetKind == "agent" || input.TargetKind == "team") { if (input.TargetId == null || !NameRegex.IsMatch(input.TargetId)) throw Bad(); }
                else throw Bad();
            }
        }

        private static ArgumentException Bad() => new ArgumentException(PompLanguage.Pick("이벤트·출발·동작·대상 조합이 올바르지 않아요.", "Invalid combination of event, source, action and target."));

        /// <summary>Row types and meaning: a wrong type or an invalid combination makes the whole file unreadable (it stays as it is).</summary>
        private static void CheckRow(JObject row, bool userOwned)
        {
            if (new[] { "name", "event", "sourceKind", "action", "message" }.Any(f => row[f]?.Type != JTokenType.String)
                || row["enabled"]?.Type != JTokenType.Boolean || row["revision"]?.Type != JTokenType.Integer || (int)row["revision"]! < 1
                || new[] { "sourceId", "targetKind", "targetId", "glob", "schedule", "workflow", "workflowId", "access", "until", "notify" }.Any(f => row[f] != null && row[f]!.Type != JTokenType.String && row[f]!.Type != JTokenType.Null)
                || new[] { "tokensPerRun", "tokensPerDay", "runsPerHour" }.Any(f => row[f] != null && row[f]!.Type != JTokenType.Integer && row[f]!.Type != JTokenType.Null))
                throw new InvalidDataException("Invalid rule entry.");
            if (!userOwned && !ProjectRule(row)) return;
            if ((userOwned && (string?)row["action"] != "workflow") || (string?)row["workflow"] != null) throw Bad();
            Validate(new Rule
            {
                Name = (string)row["name"]!, Event = (string)row["event"]!, SourceKind = (string)row["sourceKind"]!, SourceId = (string?)row["sourceId"],
                Glob = (string?)row["glob"], Schedule = (string?)row["schedule"],
                Action = (string)row["action"]!, TargetKind = (string?)row["targetKind"], TargetId = (string?)row["targetId"], WorkflowId = (string?)row["workflowId"], Message = (string)row["message"]!,
                Access = (string?)row["access"], TokensPerRun = (long?)row["tokensPerRun"], TokensPerDay = (long?)row["tokensPerDay"], RunsPerHour = (int?)row["runsPerHour"],
                Until = (string?)row["until"], Notify = (string?)row["notify"],
            });
        }
    }
}
