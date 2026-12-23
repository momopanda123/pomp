using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Pomp.Features
{
    // A history selection is a snapshot, never a wildcard. An empty array selects nothing.
    internal static class HistorySelection
    {
        internal static HashSet<string>? Read(JToken? value)
        {
            if (value is not JArray list) return null;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in list)
            {
                if (item is not JValue { Value: string id } || string.IsNullOrWhiteSpace(id) || id.Length > 256 || id.Any(char.IsControl))
                    return null;
                ids.Add(id);
            }
            return ids;
        }
    }

    /// <summary>
    /// The workspace's automation run history (<c>.pomp/local/automation-runs.json</c>, newest first): every scheduled, catch-up, manual and
    /// event run, with where it stands and the conversation it runs in. Shared by every conversation and window of the workspace.
    /// </summary>
    internal sealed class AutomationRunStore
    {
        internal const int MaxRuns = 100;
        internal const int MaxDetailChars = 500;
        internal static readonly string[] Triggers = { "schedule", "catchup", "manual", "event" };
        internal static readonly string[] Statuses = { "starting", "delivered", "waiting", "working", "approval", "done", "failed", "stopped", "skipped", "notified" };

        private static readonly WorkspaceJsonFile.Shape Shape = new WorkspaceJsonFile.Shape
        {
            Folder = "automation-runs", Rows = "runs", MaxBytes = 512 * 1024, MaxRows = MaxRuns,
            Fields = new HashSet<string>(StringComparer.Ordinal) { "id", "ruleId", "rule", "workflowId", "trigger", "status", "at", "scheduledFor", "endedAt", "detail", "sessionId", "access", "tokens" },
            CheckRow = CheckRow,
            Busy = ("다른 창에서 자동화 실행 기록을 쓰고 있어요.", "Another window is writing the automation run history."),
            Full = ("자동화 실행 기록 파일이 가득 찼어요.", "The automation run history file is full."),
            Unreadable = ("자동화 실행 기록을 읽지 못했어요: ", "The automation run history could not be read: "),
        };

        private readonly WorkspaceJsonFile store;

        internal AutomationRunStore(string dataDirectory, string workspaceRoot) => store = new WorkspaceJsonFile(dataDirectory, workspaceRoot, Shape);

        internal JArray List() => store.Read();

        /// <summary>Retired runs stay on disk and still count toward limits, but cannot prompt the user for action.</summary>
        internal JArray View()
        {
            var rows = List();
            for (var i = rows.Count - 1; i >= 0; i--)
                if ((string?)rows[i]["access"] == "review" || (string?)rows[i]["status"] == "review") rows.RemoveAt(i);
            return rows;
        }

        /// <summary>A new row on top; the oldest rows give way.</summary>
        internal void Add(JObject run) => store.Mutate(rows =>
        {
            rows.Insert(0, Clean(run));
            while (rows.Count > MaxRuns) rows.RemoveAt(rows.Count - 1);
            return true;
        });

        /// <summary>Changes the row <paramref name="id"/>; false when it is gone (the history moved on).</summary>
        internal bool Update(string id, Action<JObject> change) => store.Mutate(rows =>
        {
            if (!(rows.OfType<JObject>().FirstOrDefault(row => (string?)row["id"] == id) is JObject row)) return false;
            change(row);
            var clean = Clean(row);
            row.RemoveAll();
            foreach (var property in clean.Properties()) row.Add(property.Name, property.Value);
            return true;
        });

        /// <summary>Runs still going: clearing the history keeps them, so their rows can still follow them.</summary>
        internal static readonly string[] Active = { "starting", "delivered", "waiting", "working", "approval" };

        internal int ClearFinished(ISet<string> ids) => store.Mutate(rows =>
        {
            var removed = 0;
            for (var i = rows.Count - 1; i >= 0; i--)
            {
                var row = rows[i];
                if (!ids.Contains((string)row["id"]!) || (string?)row["access"] == "review" ||
                    (string?)row["status"] is not ("done" or "failed" or "notified" or "skipped" or "stopped")) continue;
                rows.RemoveAt(i);
                removed++;
            }
            return removed;
        });

        /// <summary>Without empty optional fields, with the detail bounded.</summary>
        private static JObject Clean(JObject run)
        {
            var copy = new JObject();
            foreach (var property in run.Properties())
            {
                if (property.Value == null || property.Value.Type == JTokenType.Null || (property.Value.Type == JTokenType.String && (string?)property.Value == "" && property.Name != "rule")) continue;
                copy[property.Name] = property.Name == "detail" ? Bounded((string?)property.Value ?? "") : property.Value.DeepClone();
            }
            return copy;
        }

        private static string Bounded(string text)
        {
            var single = new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
            return single.Length <= MaxDetailChars ? single : single.Substring(0, MaxDetailChars - 1) + "…";
        }

        private static void CheckRow(JObject row)
        {
            foreach (var field in new[] { "ruleId", "rule", "trigger", "status", "at" })
                if (row[field]?.Type != JTokenType.String) throw new InvalidDataException("Invalid run entry.");
            foreach (var field in new[] { "workflowId", "scheduledFor", "endedAt", "detail", "sessionId", "access" })
                if (row[field] != null && row[field]!.Type != JTokenType.String) throw new InvalidDataException("Invalid run entry.");
            if (row["tokens"] != null && (row["tokens"]!.Type != JTokenType.Integer || (long)row["tokens"]! < 0)) throw new InvalidDataException("Invalid run entry.");
            var status = (string)row["status"]!;
            if (!Triggers.Contains((string)row["trigger"]!) || (status != "review" && !Statuses.Contains(status))) throw new InvalidDataException("Invalid run entry.");
        }
    }

    /// <summary>
    /// Which schedule slot each rule last handled (<c>.pomp/local/automation-schedule.json</c>). Claiming a slot under the store's
    /// cross-process lease is what keeps two windows of one folder from both running it.
    /// </summary>
    internal sealed class AutomationScheduleState
    {
        /// <summary>A slot found this soon after its time is on time; later it is a catch-up.</summary>
        internal static readonly TimeSpan OnTime = TimeSpan.FromMinutes(5);
        /// <summary>Only a missed slot this recent is caught up; an older one is recorded as skipped.</summary>
        internal static readonly TimeSpan CatchUpWindow = TimeSpan.FromDays(7);
        private const int MaxMissedCount = 1000;

        private static readonly WorkspaceJsonFile.Shape Shape = new WorkspaceJsonFile.Shape
        {
            Folder = "automation-schedule", Rows = "rules", MaxBytes = 256 * 1024, MaxRows = int.MaxValue,
            Fields = new HashSet<string>(StringComparer.Ordinal) { "id", "revision", "last" },
            CheckRow = row =>
            {
                if (row["revision"]?.Type != JTokenType.Integer || row["last"]?.Type != JTokenType.String || !TryTime((string?)row["last"], out _))
                    throw new InvalidDataException("Invalid schedule entry.");
            },
            Busy = ("다른 창에서 자동화 일정을 확인하고 있어요.", "Another window is checking the automation schedule."),
            Full = ("자동화 일정 파일이 가득 찼어요.", "The automation schedule file is full."),
            Unreadable = ("자동화 일정 상태를 읽지 못했어요: ", "The automation schedule state could not be read: "),
        };

        /// <summary>One slot to act on now.</summary>
        internal sealed class Due
        {
            public AgentHookStore.Rule Rule { get; set; } = new AgentHookStore.Rule();
            public DateTimeOffset Slot { get; set; }
            /// <summary>Earlier slots since the last handled one that did not run.</summary>
            public int Missed { get; set; }
            public bool CatchUp { get; set; }
            public bool TooOld { get; set; }
        }

        private readonly WorkspaceJsonFile store;

        internal AutomationScheduleState(string dataDirectory, string workspaceRoot) => store = new WorkspaceJsonFile(dataDirectory, workspaceRoot, Shape);

        /// <summary>
        /// Claims the slots due at <paramref name="now"/> and returns them. Slots before a rule was first seen, edited or switched on (each
        /// saves a new revision) never run: those rules start counting from now. Rules that no longer exist are forgotten. The file is
        /// written only when that changes something. Throws when another window holds the state (the next tick tries again).
        /// </summary>
        internal List<Due> Claim(IEnumerable<AgentHookStore.Rule> rules, DateTimeOffset now, TimeZoneInfo zone)
        {
            var list = rules.ToList();
            var current = store.Read();
            var preview = (JArray)current.DeepClone();
            Advance(preview, list, now, zone);
            return JToken.DeepEquals(current, preview) ? new List<Due>() : store.Mutate(rows => Advance(rows, list, now, zone));
        }

        /// <summary>The claiming step itself, on the state rows (for tests too).</summary>
        internal static List<Due> Advance(JArray rows, IEnumerable<AgentHookStore.Rule> rules, DateTimeOffset now, TimeZoneInfo zone)
        {
            var due = new List<Due>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var stamp = Stamp(now);
            foreach (var rule in rules.Where(r => r.Event == "schedule"))
            {
                if (!seen.Add(rule.Id)) continue;
                var row = rows.OfType<JObject>().FirstOrDefault(r => (string?)r["id"] == rule.Id);
                if (row == null) { rows.Add(new JObject { ["id"] = rule.Id, ["revision"] = rule.Revision, ["last"] = stamp }); continue; }
                if ((int)row["revision"]! != rule.Revision || !TryTime((string?)row["last"], out var last))
                {
                    row["revision"] = rule.Revision; row["last"] = stamp;
                    continue;
                }
                // A rule that is off keeps its place; switching it on saves a new revision, which starts it from that moment.
                // After its end date it never runs again: no catch-up either.
                if (!rule.Enabled || AgentHookStore.Ended(rule, now, zone)) continue;
                AutomationSchedule schedule;
                try { schedule = AutomationSchedule.Parse(rule.Schedule, zone); }
                catch (ArgumentException) { continue; }
                if (!(schedule.Latest(last, now) is DateTimeOffset slot)) continue;
                row["last"] = Stamp(slot);
                var late = now - slot;
                due.Add(new Due { Rule = rule, Slot = slot, Missed = schedule.CountBetween(last, slot, MaxMissedCount), CatchUp = late > OnTime, TooOld = late > CatchUpWindow });
            }
            for (var i = rows.Count - 1; i >= 0; i--)
                if (!seen.Contains((string?)rows[i]["id"] ?? "")) rows.RemoveAt(i);
            return due;
        }

        internal static string Stamp(DateTimeOffset value) => value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        private static bool TryTime(string? text, out DateTimeOffset value) =>
            DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
    }
}
