using System;
using System.Text;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Pomp.Tools;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Features;
using Pomp.Permissions;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        private const string WorkerPlanPrefix = "pomp-worker-plan:";

        private bool HandleWorkerPlan(string? message, OmpConnection? origin)
        {
            if (message == null || !message.StartsWith(WorkerPlanPrefix, StringComparison.Ordinal)) return false;
            if (message.Length > 20000) return true;
            try
            {
                var note = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(message.Substring(WorkerPlanPrefix.Length))));
                if (note["plan"] is not JValue { Value: string plan } || string.IsNullOrWhiteSpace(plan) || plan.Length > 2000 ||
                    note["toolCallId"] is not JValue { Value: string id } || id.Length is 0 or > 256) return true;
                lock (_stateLock)
                {
                    if (ActiveNativeTurnLocked(origin) is not { } turn || note["sessionId"] is not JValue { Value: string session } ||
                        session != _info.SessionId || !QuestionsEnabled || turn.ReadOnly) return true;
                    var plans = turn.WorkerPlans ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    if (plans.Count < 64) plans[id] = plan;
                }
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
            return true;
        }

        // The engine allows the RPC, not the work. Ask once for the resolved assignments, then recheck the turn and policy.
        // Null once approved, else why not. The blocks hold in every approval mode; the mode only decides who answers the request.
        private async Task<string?> ApproveHostAssignmentsAsync(HostToolInvocation call, TurnState turn,
            IReadOnlyList<string> names, IReadOnlyList<string> tasks, CancellationToken token)
        {
            const string refused = "The assignments were not approved.";
            string? plan = null;
            var team = call.ToolName == HostControlTools.RunTeam;
            // requireReviewedEdits forbids changes, not a team that only reads (CheckTool below still applies the rest of the policy).
            var readOnly = team && PromptDisplay.IsReadOnlyRequest(turn.HostTeam?.UserBody);
            string? Block() => readOnly ? WorkspaceSwitchBlock() ?? AutomationApprovalBlock(teamDispatch: true) : ApprovalBlock(PermissionKind.Other, team);
            if (Block() is string blocked) return blocked;
            CancellationTokenSource lifetime;
            bool Valid() => ReferenceEquals(ActiveNativeTurnLocked(call.Origin), turn) && !turn.FinishingWorkers;
            lock (_stateLock)
            {
                if (!Valid()) return refused;
                if (QuestionsEnabled && !(readOnly || turn.ReadOnly))
                {
                    if (turn.WorkerPlans == null || !turn.WorkerPlans.TryGetValue(call.ToolCallId, out plan)) return refused;
                    turn.WorkerPlans.Remove(call.ToolCallId);
                }
                lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, TurnJobsTokenLocked(turn));
            }
            using var owned = lifetime;
            var assignments = new List<PermissionTask>(names.Count);
            for (var i = 0; i < names.Count; i++)
                assignments.Add(new PermissionTask { Agent = names[i], Task = plan == null ? tasks[i] : plan + "\n\n" + tasks[i] });
            var response = await _gate.RequestAsync(new PermissionRequest
            {
                Source = PermissionSource.OmpApproval, ToolName = "task", CanRemember = false,
                Title = "Allow tool: task", Tasks = assignments,
                Message = "Allow tool: task\nAgent: " + names[0] + "\nTask:\n" + LimitPlanText(assignments[0].Task, 500),
            }, lifetime.Token).ConfigureAwait(false);
            if (!response.IsAllowed || lifetime.IsCancellationRequested) return refused;
            if ((Block() ?? ProjectExecutionPolicy.CheckTool(_workingDirectory, call.ToolName, call.Arguments)) is string changed) return changed;
            lock (_stateLock)
            {
                if (!Valid() || (QuestionsEnabled && !(readOnly || turn.ReadOnly)) != (plan != null)) return refused;
                turn.WorkerPlan = plan;
                return null;
            }
        }

        private const string TaskDetailsPrefix = "pomp-task-details:";
        private readonly TaskApprovalDetails _taskApprovalDetails = new TaskApprovalDetails();

        private bool HandleTaskDetailsNotification(string? message, OmpConnection? origin)
        {
            if (message == null || !message.StartsWith(TaskDetailsPrefix, StringComparison.Ordinal)) return false;
            if (message.Length > 1500000) return true;
            try
            {
                var payload = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(message.Substring(TaskDetailsPrefix.Length))));
                lock (_stateLock)
                {
                    if (origin == null || !ReferenceEquals(origin, _epochConnection) || _sessionSwitchUncertain ||
                        payload["sessionId"]?.Type != JTokenType.String || (string?)payload["sessionId"] != _info.SessionId ||
                        payload["toolCallId"]?.Type != JTokenType.String) return true;
                    var id = (string)payload["toolCallId"]!;
                    if (payload["ended"]?.Type == JTokenType.Boolean && (bool)payload["ended"]!) { _taskApprovalDetails.End(id); return true; }
                    if (!(payload["tasks"] is JArray tasks)) return true;
                    var items = new System.Collections.Generic.List<PermissionTask>();
                    foreach (var item in tasks)
                    {
                        if (!(item is JObject task) || task["agent"]?.Type != JTokenType.String || task["task"]?.Type != JTokenType.String) return true;
                        items.Add(new PermissionTask { Agent = (string)task["agent"]!, Task = (string)task["task"]! });
                    }
                    _taskApprovalDetails.Add(_info.SessionId!, id, items);
                }
            }
            catch (Exception error) when (error is FormatException || error is JsonException || error is InvalidCastException) { }
            return true;
        }
    }
}
