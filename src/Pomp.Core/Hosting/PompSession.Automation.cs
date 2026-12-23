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
using Pomp.Features.RemoteChannels;
using Pomp.Internal;
using Pomp.Protocol;
using Pomp.Ui;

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

        /// <summary>Removes only the selected, finished runs. Throws when the history cannot be written.</summary>
        void ClearRuns(string root, ISet<string> ids);

        /// <summary>Whether IDE saves and builds may not start rules now: a run that may change files is going, or ended a moment ago (its saves and builds).</summary>
        bool HoldsIdeEvents(string root);
    }

    public sealed partial class PompSession
    {
        /// <summary>Set by the conversation host for each of its conversations; without one, rules cannot start runs of their own.</summary>
        internal IAutomationHost? AutomationHost { get; set; }

        /// <summary>
        /// What an automation run may do and spend in the conversation it opened (docs/screen-guide.md 자동화 · 실행 안전), or a remote
        /// message in its turn (docs/remote-channels.md "권한"). The limits hold for that conversation until the user writes in it: then it is
        /// theirs, under the chat's permission mode. A remote message's limits also end with its turn.
        /// </summary>
        private sealed class AutomationRunLimits
        {
            public string Conversation = "";
            /// <summary>readOnly or mode; a remote message also ask (every approval is asked, <see cref="Pomp.Permissions.PermissionGate.AskEveryTime"/>).</summary>
            public string Access = "readOnly";
            public long? Budget;
            /// <summary>The conversation's tokens when the run started (a new conversation: none).</summary>
            public long Base;
            public bool TakenOver;
            public string? StopReason;
            /// <summary>A remote message's relay id; null for an automation run.</summary>
            public string? Relay;
            /// <summary>The remote message's turn ended.</summary>
            public bool Ended;
        }

        private AutomationRunLimits? _automationRun;

        /// <summary>Limits this conversation to the run's access (readOnly or mode) and token budget (null = none).</summary>
        internal void BeginAutomationRun(string access, long? budget)
        {
            lock (_stateLock) _automationRun = new AutomationRunLimits { Conversation = _info.SessionId ?? "", Access = access, Budget = budget, Base = ConversationTokens() };
        }

        // Only a new, empty engine can receive a workflow. A non-array plan is not evidence of an empty plan.
        internal static JArray WorkflowPlan(JObject state, JObject workflow)
        {
            if (state.GetLong("messageCount") != 0 || (state["todoPhases"] != null && state["todoPhases"] is not JArray { Count: 0 }))
                throw new InvalidOperationException(PompLanguage.Pick("새 대화에 이미 메시지나 계획이 있어 워크플로를 시작하지 않았어요.", "The new conversation already has messages or a plan. The workflow was not started."));
            return new JArray(new JObject
            {
                ["name"] = (string)workflow["name"]!,
                ["tasks"] = new JArray(((JArray)workflow["tasks"]!).Select(t => new JObject { ["content"] = (string)t!, ["status"] = "pending" })),
            });
        }

        // Serialize with plan edits and chat admission. The host must learn about failures (SerialQueue logs and
        // consumes exceptions), and must not deliver a continuation until the engine confirms every task.
        internal Task InstallWorkflowAsync(string session, JObject workflow, CancellationToken token)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _commands.Enqueue(async () =>
            {
                try
                {
                    var connection = RequirePlanEditable(session);
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, CurrentEpochToken());
                    var before = await ReadEditablePlanAsync(connection, linked.Token, session).ConfigureAwait(false);
                    var plan = WorkflowPlan(before, workflow);
                    if (connection == null)
                    {
                        lock (_stateLock) if (AutomationLimitsLocked() == null) throw new InvalidOperationException(ModeChangedMessage);
                        await SetPlanAsync(session, null, linked.Token, plan, null).ConfigureAwait(false);
                        completion.TrySetResult(true);
                        return;
                    }
                    await SetPlanAsync(session, connection, linked.Token, plan, null).ConfigureAwait(false);
                    (long Streaming, long Mode) revision; lock (_stateLock) revision = SnapshotRevisionLocked;
                    var after = await ReadPlanStateAsync(connection, linked.Token, session).ConfigureAwait(false);
                    if (!JToken.DeepEquals(plan, after["todoPhases"]) ||
                        !ApplyState(after, revision, currentLocked: () => ReferenceEquals(connection, _epochConnection) && AutomationLimitsLocked() != null))
                        throw new InvalidOperationException(PompLanguage.Pick("워크플로가 계획에 적용되지 않았어요.", "The workflow was not applied to the conversation plan."));
                    completion.TrySetResult(true);
                }
                catch (Exception ex) { completion.TrySetException(ex); }
            });
            return completion.Task.WithCancellation(token);
        }

        /// <summary>The model tokens the run's conversation used since the run started.</summary>
        internal long AutomationRunTokens()
        {
            lock (_stateLock) return _automationRun == null ? 0 : Math.Max(0, ConversationTokens() - _automationRun.Base);
        }

        /// <summary>A remote message's turn starts: its access and budget hold from now until the turn ends or the user takes over.</summary>
        private void BeginRelayRunLocked(InboundRelay relay)
        {
            if (relay.RunAccess == null) return;
            _automationRun = new AutomationRunLimits
            {
                Conversation = _info.SessionId ?? "", Access = relay.RunAccess, Budget = relay.RunBudget, Base = ConversationTokens(), Relay = relay.Id,
            };
        }

        /// <summary>The turn of a remote message ended: its tokens are fixed now, whatever the next message's turn does to the limits.</summary>
        private void EndRelayRunLocked(string relayId)
        {
            if (_automationRun == null || _automationRun.Relay != relayId || _automationRun.Ended) return;
            _automationRun.Ended = true;
            _endedRelayRun = (relayId, Math.Max(0, ConversationTokens() - _automationRun.Base), _automationRun.StopReason);
        }

        /// <summary>The last remote message whose turn ended, with what it used and why its limits stopped it.</summary>
        private (string Relay, long Tokens, string? StopReason)? _endedRelayRun;

        /// <summary>The model tokens a remote message's turn used so far (0 before it started), or in all once it ended.</summary>
        internal long RelayRunTokens(string relayId)
        {
            lock (_stateLock)
            {
                if (_endedRelayRun is { } ended && ended.Relay == relayId) return ended.Tokens;
                return _automationRun?.Relay == relayId ? Math.Max(0, ConversationTokens() - _automationRun!.Base) : 0;
            }
        }

        /// <summary>Why a remote message's turn was stopped by its own limits (its token budget), or null.</summary>
        internal string? RelayRunStopReason(string relayId)
        {
            lock (_stateLock)
            {
                if (_endedRelayRun is { } ended && ended.Relay == relayId) return ended.StopReason;
                return _automationRun?.Relay == relayId ? _automationRun!.StopReason : null;
            }
        }

        private static string RunLimitedSteerRefusal => PompLanguage.Pick(
            "메신저에서 온 메시지는 지금 보낼 수 없어요. 차례가 되면 그 메시지의 권한으로 실행돼요.",
            "A message from a messenger cannot be sent now: it runs with its own permissions when its turn comes.");

        /// <summary>A remote message with access "ask" runs: every approval is asked, whatever the chat's permission mode.</summary>
        private bool RunAsksEveryApproval()
        {
            lock (_stateLock) return AutomationLimitsLocked() is { Access: RemoteAccess.Ask };
        }

        /// <summary>Why the run was stopped by its own limits (its token budget, a long wait), or null.</summary>
        internal string? AutomationStopReason { get { lock (_stateLock) return _automationRun?.StopReason; } }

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

        /// <summary>The run's limits while they hold: still its conversation, not taken over by the user, a remote message's turn not ended.</summary>
        private AutomationRunLimits? AutomationLimitsLocked() =>
            _automationRun is { TakenOver: false, Ended: false } run && run.Conversation == (_info.SessionId ?? "") ? run : null;

        /// <summary>The user wrote in this conversation: from now on the chat's permission mode applies, without the run's budget.</summary>
        private void TakeOverAutomationRun()
        {
            lock (_stateLock) if (_automationRun != null) _automationRun.TakenOver = true;
        }

        private const string ReadOnlyRun = "This automation run is read-only: tools that change files or run commands are refused. Report what you found instead.";
        private const string ReadOnlyRemote = "This message came from a messenger with read-only access: tools that change files or run commands are refused. Report what you found instead.";

        /// <summary>Only runs following the chat's permission mode (or asking for every approval) can change files or execute commands.</summary>
        private string? AutomationApprovalBlock(bool teamDispatch = false)
        {
            lock (_stateLock)
            {
                if (AutomationLimitsLocked() is { Access: not ("mode" or RemoteAccess.Ask) } run)
                    return run.Relay != null ? ReadOnlyRemote : ReadOnlyRun;
                foreach (var turn in _turns.Values)
                    if (turn.ReadOnly && !(teamDispatch && turn.Team != null))
                        return "This explanation or review is read-only. Report findings without changing files or running commands.";
                return null;
            }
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

        /// <summary>Names this conversation (an automation run's tab shows the rule). A failure only leaves the default title.</summary>
        internal async Task NameConversationAsync(string name, CancellationToken token)
        {
            if (IsAcp)
            {
                var trimmed = name?.Trim() ?? "";
                if (trimmed.Length == 0 || trimmed.Length > 120 || trimmed.Any(char.IsControl)) return;
                SessionInfoPayload info;
                string root;
                string? id;
                lock (_stateLock)
                {
                    root = _workingDirectory;
                    id = _info.SessionId;
                    if (string.IsNullOrEmpty(id)) return;
                    info = _info = CloneInfo(_info);
                    info.SessionName = trimmed;
                }
                try { _tabs.SetAcpTitle(root, id!, trimmed); }
                catch (Exception ex) { _logger.Warn("Could not save ACP conversation title: " + ex.Message); }
                PostSessionInfo(info);
                NotifyConversationChanged();
                return;
            }
            OmpConnection? connection;
            lock (_stateLock) connection = _epochConnection;
            if (connection == null || connection.IsClosed) return;
            try
            {
                var response = await connection.SendCommandAsync(new JObject { ["type"] = "set_session_name", ["name"] = name }, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                if (!response.Success) { _logger.Warn("Could not name the automation conversation: " + response.Error); return; }
                (long Streaming, long Mode) revision; lock (_stateLock) revision = SnapshotRevisionLocked;
                var current = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
                if (current.Success && current.Data is JObject state) ApplyState(state, revision, currentLocked: () => ReferenceEquals(connection, _epochConnection));
            }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { _logger.Warn("Could not name the automation conversation: " + ex.Message); }
        }
    }
}
