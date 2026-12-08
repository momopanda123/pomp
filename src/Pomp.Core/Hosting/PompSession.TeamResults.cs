using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;
using Pomp.Internal;
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        // A lifecycle end has no result and progress.recentOutput is just a rolling tail. The report that actually
        // reached the lead is a task/wait tool result or an owner-routed async-result (wait supersedes the push).
        // Use that delivery both live and on the active native branch. Never read a role tab or the mutable latest .md.
        private void ObserveTeamResults(OmpFrame frame, JObject message)
        {
            var origin = _bridge.OriginOf(frame);
            PeerDispatch dispatch;
            List<ChatTeamMessagePayload>? reports = null;
            lock (_stateLock)
            {
                if (_peerDispatch is not PeerDispatch owner || !PeerOwnerLocked(owner, origin)) return;
                dispatch = owner;
                _turns.TryGetValue(owner.Prompt, out var turn);
                foreach (var report in TeamResults(message, owner.Team, owner.Roles, owner.Members, owner.LastResults, PeerTurnActiveLocked(owner)))
                {
                    turn?.RecordTeamReply(report);
                    (reports ??= new List<ChatTeamMessagePayload>()).Add(report);
                }
            }
            if (reports != null) foreach (var report in reports) PostTeamMessage(dispatch, report);
        }

        private static bool IsResultDelivery(JObject message) => message.GetString("role") == "toolResult"
            ? message.GetString("toolName") is "task" or "wait"
            : message.GetString("role") == "custom" && message.GetString("customType") == "async-result";

        // For old sessions the actual roster is in the saved coordination brief (not today's team definition).
        // The roster alone proves no nicknames: only the native task result's progress/results can enroll an ID.
        private static void ReadTeamRoles(string? request, string team, HashSet<string> roles)
        {
            roles.Clear();
            if (request == null || !request.StartsWith("<!-- pomp-team:" + team + " -->", StringComparison.Ordinal)) return;
            const string header = "\n## Team Members";
            var start = request.IndexOf(header, StringComparison.Ordinal);
            var end = request.IndexOf("<!-- /pomp-team -->", StringComparison.Ordinal);
            if (start < 0 || end <= start) return;
            start += header.Length;
            var next = request.IndexOf("\n## ", start, StringComparison.Ordinal);
            if (next >= 0 && next < end) end = next;
            foreach (var line in request.Substring(start, end - start).Split('\n'))
            {
                if (!line.StartsWith("- ", StringComparison.Ordinal)) continue;
                var stop = line.IndexOf(" (", 2, StringComparison.Ordinal);
                if (stop > 2) roles.Add(line.Substring(2, stop - 2));
            }
        }

        private static IEnumerable<ChatTeamMessagePayload> TeamResults(JObject message, string team, HashSet<string> roles,
            Dictionary<string, string> members, Dictionary<string, long> lastResults, bool enroll)
        {
            if (roles.Count == 0 || message.GetObject("details") is not JObject details) yield break;
            var pushed = message.GetString("role") == "custom";
            if (pushed && (message.GetBool("display") != true || message.GetString("attribution") != "agent")) yield break;
            var task = !pushed && message.GetString("toolName") == "task";
            if (task && enroll)
            {
                void Enroll(JArray? jobs)
                {
                    if (jobs == null) return;
                    foreach (var row in jobs)
                    {
                        if (row is not JObject job || job.GetString("id") is not string id || job.GetString("agent") is not string role
                            || id == "Main" || !AgentInstanceId.IsMatch(id) || char.IsControl(id[id.Length - 1]) || !roles.Contains(role)) continue;
                        var dot = id.LastIndexOf('.');
                        if (dot < 0 || members.ContainsKey(id.Substring(0, dot))) members[id] = role;
                    }
                }
                Enroll(details.GetArray("progress")); Enroll(details.GetArray("results"));
            }
            var records = details.GetArray(task ? "results" : "jobs");
            if (records == null || records.Count == 0) yield break;
            var stamp = MessageTimestamp(message);
            string? notice = null;
            for (var i = 0; i < records.Count; i++)
            {
                if (records[i] is not JObject job) continue;
                var jobId = job.GetString(pushed ? "jobId" : "id");
                var id = job.GetString(pushed ? "agentId" : "agentUrlId") ?? jobId;
                if (jobId == null || id == null || !members.TryGetValue(id, out var role) || !roles.Contains(role)) continue;
                string? text; long? at;
                if (task)
                {
                    if (job.GetLong("exitCode") != 0 || job.GetBool("aborted") == true || job.GetString("agent") != role || job.GetString("error") != null) continue;
                    text = job.GetString("output"); at = stamp;
                }
                else
                {
                    if (job.GetString("type") != "task" || job.GetString("status") != "completed") continue;
                    at = PositiveInteger(job["settledAtMs"]) ?? stamp;
                    text = pushed ? PushedTeamResult(notice ??= message.GetString("content") ?? JsonExtensions.ExtractText(message), records, i) : job.GetString("resultText");
                    if (text != null) text = MemberReportText(text, id, role);
                }
                if (string.IsNullOrWhiteSpace(text) || !at.HasValue || lastResults.TryGetValue(jobId, out var previous) && at.Value <= previous) continue;
                // A wake can settle without an answer. Never show a native status notice as the member's prose.
                if (text!.StartsWith("Wake turn ", StringComparison.Ordinal) &&
                    (text == "Wake turn produced no output. See history://" + id + " for details." ||
                     text == "Wake turn completed; " + id + " sent a message during this turn. See history://" + id + " for details.")) continue;
                lastResults[jobId] = at.Value;
                yield return new ChatTeamMessagePayload { Id = "result:" + id + ":" + jobId + ":" + at.Value.ToString(CultureInfo.InvariantCulture),
                    TeamId = team, From = id, FromRole = role, To = "Main", MessageKind = "result",
                    Text = TextUtil.Truncate(text, RestoredTextLimit), Timestamp = at };
            }
        }

        // The pinned engine puts the body in content, not details, for automatic deliveries. Use the native
        // jobs array for authorship and segment only at its exact batch headers. Refuse an ambiguous boundary.
        private static string? PushedTeamResult(string notice, JArray jobs, int index)
        {
            const string close = "\n</system-notice>";
            if (!notice.StartsWith("<system-notice>\n", StringComparison.Ordinal) || !notice.EndsWith(close, StringComparison.Ordinal)) return null;
            var end = notice.Length - close.Length;
            int start;
            if (jobs.Count == 1)
            {
                var jobId = jobs[0].GetString("jobId");
                var header = "<system-notice>\nBackground job " + jobId + " has completed.";
                if (!notice.StartsWith(header, StringComparison.Ordinal)) return null;
                start = header.Length;
                const string prefix = "Resume your work using the result below.\n";
                if (start >= end || notice[start] != ' ' && notice[start] != '\n') return null;
                start++;
                if (notice.IndexOf(prefix, start, StringComparison.Ordinal) != start) return null;
                start += prefix.Length;
            }
            else
            {
                int Header(int k, out int after)
                {
                    var id = (jobs[k] as JObject).GetString("jobId");
                    var header = "\n── Job " + id + " ";
                    var pos = notice.IndexOf(header, StringComparison.Ordinal);
                    after = pos;
                    if (pos < 0 || pos != notice.LastIndexOf(header, StringComparison.Ordinal)) return -1;
                    var line = notice.IndexOf('\n', pos + header.Length);
                    if (line < 0 || string.CompareOrdinal(notice, line - 3, " ──", 0, 3) != 0) return -1;
                    after = line + 1;
                    return pos;
                }
                if (Header(index, out start) < 0) return null;
                if (index + 1 < jobs.Count) end = Header(index + 1, out _);
            }
            if (end <= start) return null;
            // Job and instance IDs can differ on a wake. Its advertised handle is metadata, not the member's answer.
            var agent = jobs[index].GetString("agentId");
            if (agent != null && agent != jobs[index].GetString("jobId"))
            {
                var tail = "\n\nAgent: agent://" + agent + ", history://" + agent;
                if (end - start >= tail.Length && string.CompareOrdinal(notice, end - tail.Length, tail, 0, tail.Length) == 0) end -= tail.Length;
                else
                {
                    tail = "\n\nAgent: history://" + agent;
                    if (end - start >= tail.Length && string.CompareOrdinal(notice, end - tail.Length, tail, 0, tail.Length) == 0) end -= tail.Length;
                }
            }
            return notice.Substring(start, end - start);
        }

        private static string? MemberReportText(string body, string id, string role)
        {
            if (!body.StartsWith("<task-result ", StringComparison.Ordinal)) return body;
            if (!body.StartsWith("<task-result id=\"" + id + "\" agent=\"" + role + "\" status=\"completed\" ", StringComparison.Ordinal)) return null;
            // Keep a native preview explicitly incomplete; do not substitute a later turn's mutable agent:// output.
            var start = body.IndexOf("\n<output>\n", StringComparison.Ordinal);
            var preview = start < 0;
            var open = preview ? "\n<preview full-output=\"agent://" + id + "\">\n" : "\n<output>\n";
            if (preview) start = body.IndexOf(open, StringComparison.Ordinal);
            var end = body.LastIndexOf(preview ? "\n</preview>" : "\n</output>", StringComparison.Ordinal);
            if (start < 0) return null;
            start += open.Length;
            if (end < start) return null;
            var text = body.Substring(start, end - start);
            return preview ? text + "\n…" : text;
        }
    }
}
