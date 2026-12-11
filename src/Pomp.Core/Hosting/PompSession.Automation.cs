using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Permissions;
using Pomp.Protocol;

namespace Pomp.Hosting
{
    /// <summary>The conversation host's part of automation (docs/screen-guide.md 자동화): runs in a new background tab and their history.</summary>
    internal interface IAutomationHost
    {
        /// <summary>
        /// Starts one run of <paramref name="rule"/> and returns at once: a notice for notify, else a new conversation tab in the background.
        /// <paramref name="trigger"/> is "manual" (Run now) or "event"; <paramref name="eventContext"/> is the event part of the message.
        /// </summary>
        void StartRun(string root, AgentHookStore.Rule rule, string trigger, string? eventContext);

        /// <summary>The workspace's run history, newest first (empty when it cannot be read).</summary>
        JArray Runs(string root);

        /// <summary>Clears the finished runs of the workspace's history (runs still going stay); throws when the history cannot be written.</summary>
        void ClearRuns(string root);

        /// <summary>Whether IDE saves and builds may not start rules now: a run that may change files is going, or ended a moment ago (its saves and builds).</summary>
        bool HoldsIdeEvents(string root);
    }

    public sealed partial class PompSession
    {
        /// <summary>Set by the conversation host for each of its conversations; without one, rules cannot start runs of their own.</summary>
        internal IAutomationHost? AutomationHost { get; set; }

        /// <summary>
        /// What an automation run may do and spend in the conversation it opened (docs/screen-guide.md 자동화 · 실행 안전). The limits hold
        /// for that conversation until the user writes in it: then it is theirs, under the chat's permission mode.
        /// </summary>
        private sealed class AutomationRunLimits
        {
            public string Conversation = "";
            public string Access = "readOnly";
            public long? Budget;
            /// <summary>The conversation's tokens when the run started (a new conversation: none).</summary>
            public long Base;
            public bool TakenOver;
            public string? StopReason;
        }

        private AutomationRunLimits? _automationRun;

        /// <summary>Limits this conversation to the run's access (readOnly, review or mode) and token budget (null = none).</summary>
        internal void BeginAutomationRun(string access, long? budget)
        {
            lock (_stateLock) _automationRun = new AutomationRunLimits { Conversation = _info.SessionId ?? "", Access = access, Budget = budget, Base = ConversationTokens() };
        }

        /// <summary>The model tokens the run's conversation used since the run started.</summary>
        internal long AutomationRunTokens()
        {
            lock (_stateLock) return _automationRun == null ? 0 : Math.Max(0, ConversationTokens() - _automationRun.Base);
        }

        /// <summary>Why the run was stopped by its own limits (its token budget, a long wait), or null.</summary>
        internal string? AutomationStopReason { get { lock (_stateLock) return _automationRun?.StopReason; } }

        /// <summary>Whether the run left proposals for the user to review.</summary>
        internal bool HasProposalAwaitingReview => _workspaceReview?.AwaitsReview == true;

        /// <summary>Stops the run like the stop button, once, and keeps why for its history row; not once the user took the conversation over.</summary>
        internal void StopAutomationRun(string reason)
        {
            lock (_stateLock)
            {
                if (!(AutomationLimitsLocked() is AutomationRunLimits run) || run.StopReason != null) return;
                run.StopReason = reason;
            }
            PostNotice("warning", reason);
            QueueChatStop();
        }

        /// <summary>The run's limits while they hold: still its conversation, not taken over by the user.</summary>
        private AutomationRunLimits? AutomationLimitsLocked() =>
            _automationRun is { TakenOver: false } run && run.Conversation == (_info.SessionId ?? "") ? run : null;

        /// <summary>The user wrote in this conversation: from now on the chat's permission mode applies, without the run's budget.</summary>
        private void TakeOverAutomationRun()
        {
            lock (_stateLock) if (_automationRun != null) _automationRun.TakenOver = true;
        }

        private const string ReadOnlyRun = "This automation run is read-only: tools that change files or run commands are refused. Report what you found instead.";
        private const string ReviewRun = "This automation run may only propose edits: stage them with propose_workspace_edits for the user's review. Tools that change files directly or run commands are refused.";

        /// <summary>omp approvals and the terminal: a read-only or review run gets none (each would change something or run a command).</summary>
        private string? AutomationApprovalBlock()
        {
            string? access;
            lock (_stateLock) access = AutomationLimitsLocked()?.Access;
            return access == "readOnly" ? ReadOnlyRun : access == "review" ? ReviewRun : null;
        }

        /// <summary>VS tools: a read-only run may call only those that change nothing (not even a proposal); a review run also stages proposals.</summary>
        private string? AutomationToolBlock(string tool, PermissionKind kind)
        {
            string? access;
            lock (_stateLock) access = AutomationLimitsLocked()?.Access;
            if (access == "readOnly" && (kind != PermissionKind.None || tool == WorkspaceReviewController.ToolName)) return ReadOnlyRun;
            if (access == "review" && kind != PermissionKind.None) return ReviewRun;
            return null;
        }

        /// <summary>After each finished assistant message: a run past its token budget stops.</summary>
        private void CheckAutomationBudget()
        {
            long budget;
            lock (_stateLock)
            {
                if (!(AutomationLimitsLocked() is { Budget: long limit } run) || run.StopReason != null || ConversationTokens() - run.Base < limit) return;
                budget = limit;
            }
            var text = budget.ToString("N0", CultureInfo.InvariantCulture);
            StopAutomationRun(PompLanguage.Pick("토큰 한도(" + text + ")에 닿아 실행을 멈췄어요.", "Stopped: the token limit (" + text + ") was reached."));
        }

        /// <summary>The next planned run of each enabled schedule rule, for the page: none once it would fall after the rule's end date.</summary>
        private static JArray ScheduleView(IEnumerable<AgentHookStore.Rule> rules, DateTimeOffset now)
        {
            var view = new JArray();
            foreach (var rule in rules.Where(r => r.Enabled && r.Event == "schedule"))
            {
                DateTimeOffset? next = null;
                try { next = AutomationSchedule.Parse(rule.Schedule).Next(now); }
                catch (ArgumentException) { }
                var row = new JObject { ["id"] = rule.Id };
                if (next is DateTimeOffset at && !AgentHookStore.Ended(rule, at, TimeZoneInfo.Local)) row["next"] = AutomationScheduleState.Stamp(at);
                view.Add(row);
            }
            return view;
        }

        /// <summary>The run history changed: the page sees it with the rules when this conversation is shown.</summary>
        internal void RepublishAgentHooks() => PublishAgentHooks();

        /// <summary>An automation notice in this conversation's chat (a notify rule, a run that needs the user or ended).</summary>
        internal void PostAutomationNotice(string text, string level = "info") => PostNotice(level, text);

        /// <summary>Starts a saved workflow in this tab's own journal before an automation run's message continues it.</summary>
        internal Task StartAutomationWorkflowAsync(string task, IReadOnlyList<string> steps, CancellationToken token) =>
            _composerWorkflow?.StartForAutomationAsync(task, steps, token)
            ?? throw new InvalidOperationException(PompLanguage.Pick("이 대화에서는 워크플로를 쓸 수 없어요.", "Workflows are not available in this conversation."));

        /// <summary>Names this conversation (an automation run's tab shows the rule). A failure only leaves the default title.</summary>
        internal async Task NameConversationAsync(string name, CancellationToken token)
        {
            OmpConnection? connection;
            lock (_stateLock) connection = _epochConnection;
            if (connection == null || connection.IsClosed) return;
            try
            {
                var response = await connection.SendCommandAsync(new JObject { ["type"] = "set_session_name", ["name"] = name }, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                if (!response.Success) { _logger.Warn("Could not name the automation conversation: " + response.Error); return; }
                long revision; lock (_stateLock) revision = _streamingRevision;
                var current = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
                if (current.Success && current.Data is JObject state) ApplyState(state, revision, currentLocked: () => ReferenceEquals(connection, _epochConnection));
            }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { _logger.Warn("Could not name the automation conversation: " + ex.Message); }
        }
    }
}
