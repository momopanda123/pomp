using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Ui;

namespace Pomp.Hosting
{
    // Automation runs (docs/screen-guide.md 자동화): schedule slots this window's timer finds due, Run now, and event rules whose action
    // opens a new conversation. A prompt or workflow run opens a new conversation tab in the background (the visible tab stays) and sends
    // its message there as an ordinary message, through the same delivery as a message to another tab; the run history follows its
    // states. Each window has one scheduler; a slot is claimed in the workspace's schedule state, so two windows never both run it.
    public sealed partial class PompConversationHost : IAutomationHost
    {
        /// <summary>The source of an automation run's delivery: no conversation sent it.</summary>
        internal const string AutomationSource = "automation";
        private static readonly TimeSpan AutomationTick = TimeSpan.FromSeconds(30);
        /// <summary>The first check waits for the window to settle; a missed slot is caught up then.</summary>
        private static readonly TimeSpan AutomationFirstTick = TimeSpan.FromSeconds(15);
        private const int RunExcerptChars = 300;
        /// <summary>A run that waits this long for an approval or an answer stops: nobody is there to give one.</summary>
        internal static readonly TimeSpan ApprovalWaitLimit = TimeSpan.FromMinutes(30);
        /// <summary>IDE saves and builds this soon after a run that may change files ended are still its own.</summary>
        internal static readonly TimeSpan IdeEventHold = TimeSpan.FromSeconds(60);
        /// <summary>A rule whose runs failed this many times in a row is switched off.</summary>
        internal const int FailuresBeforeSwitchOff = 3;

        private Timer? _automationTimer;
        private int _automationTicking;
        private bool _automationAnnounced;

        /// <summary>A run this window started that has not ended.</summary>
        private sealed class ActiveRun
        {
            public string Rule = "", Name = "", Root = "", Notify = "failure";
            /// <summary>readOnly, review or mode; notify runs never get here.</summary>
            public string Access = "readOnly";
            /// <summary>The conversation the run opened, once it is open.</summary>
            public PompSession? Session;
            /// <summary>Since when the run waits for an approval or an answer; null while it does not.</summary>
            public DateTimeOffset? WaitingSince;
            public bool WaitNoticed;
        }

        /// <summary>Runs this window started that have not ended, by run id (one run per rule at a time for schedules).</summary>
        private readonly Dictionary<string, ActiveRun> _automationActive = new Dictionary<string, ActiveRun>(StringComparer.Ordinal);
        /// <summary>When the last run that may change files ended (its saves and builds arrive a moment later).</summary>
        private DateTimeOffset _automationChangesEnded = DateTimeOffset.MinValue;

        /// <summary>Replaceable in tests.</summary>
        internal Func<DateTimeOffset> AutomationClock { get; set; } = () => DateTimeOffset.UtcNow;
        internal TimeZoneInfo AutomationZone { get; set; } = TimeZoneInfo.Local;

        private void StartAutomationTimer()
        {
            lock (_gate)
            {
                if (_disposed || _automationTimer != null) return;
                _automationTimer = new Timer(_ => TickAutomation(), null, AutomationFirstTick, AutomationTick);
            }
        }

        /// <summary>One scheduler pass (tests call it directly): stops runs that waited too long, then claims the due slots of this window's workspace and acts on them. Never throws.</summary>
        internal void TickAutomation()
        {
            if (Interlocked.Exchange(ref _automationTicking, 1) == 1) return;
            try
            {
                string root;
                lock (_gate) { if (_disposed || !_startRequested || _root.Length == 0 || _workspaceEpoch.IsCancellationRequested) return; root = _root; }
                var now = AutomationClock();
                StopLongWaits(now);
                // The page counts runs that need the user (the Work badge) without opening Automation.
                if (!_automationAnnounced) _automationAnnounced = PublishAutomation();
                var rules = new AgentHookStore(_environment.DataDirectory, root).List();
                if (!rules.Any(rule => rule.Event == "schedule")) return;
                foreach (var due in new AutomationScheduleState(_environment.DataDirectory, root).Claim(rules, now, AutomationZone)) StartScheduled(root, due);
            }
            catch (Exception ex) { _logger.Warn("The automation schedule check failed: " + ex.Message); }
            finally { Volatile.Write(ref _automationTicking, 0); }
        }

        private void StopLongWaits(DateTimeOffset now)
        {
            List<PompSession> stale;
            lock (_gate)
                stale = _automationActive.Values.Where(run => run.Session != null && run.WaitingSince is DateTimeOffset since && now - since >= ApprovalWaitLimit).Select(run => run.Session!).ToList();
            var minutes = (int)ApprovalWaitLimit.TotalMinutes;
            foreach (var session in stale)
                session.StopAutomationRun(PompLanguage.Pick("승인이나 답을 " + minutes + "분 동안 기다려 실행을 멈췄어요.", "Stopped: waited " + minutes + " minutes for an approval or an answer."));
        }

        private void StartScheduled(string root, AutomationScheduleState.Due due)
        {
            var trigger = due.CatchUp ? "catchup" : "schedule";
            if (due.TooOld)
            {
                Record(root, NewRun(due.Rule, trigger, "skipped", due.Slot, PompLanguage.Pick("7일보다 오래된 일정이라 실행하지 않았어요.", "Not run: the slot is more than 7 days old.")));
                PublishAutomation();
                return;
            }
            bool busy;
            lock (_gate) busy = _automationActive.Values.Any(run => run.Rule == due.Rule.Id);
            if (busy)
            {
                Record(root, NewRun(due.Rule, trigger, "skipped", due.Slot, PompLanguage.Pick("이전 실행이 아직 진행 중이라 건너뛰었어요.", "Skipped: the previous run is still going.")));
                PublishAutomation();
                return;
            }
            var missed = due.Missed > 0 ? PompLanguage.Pick($"놓친 실행 {due.Missed + 1}회 중 마지막 1회만 실행했어요.", $"Ran the last of {due.Missed + 1} missed runs.") : null;
            Launch(root, due.Rule, trigger, due.Slot, missed, null);
        }

        void IAutomationHost.StartRun(string root, AgentHookStore.Rule rule, string trigger, string? eventContext) => Launch(root, rule, trigger, null, null, eventContext);

        JArray IAutomationHost.Runs(string root)
        {
            try { return new AutomationRunStore(_environment.DataDirectory, root).List(); }
            catch (Exception ex) { _logger.Warn("The automation run history could not be read: " + ex.Message); return new JArray(); }
        }

        void IAutomationHost.ClearRuns(string root)
        {
            new AutomationRunStore(_environment.DataDirectory, root).ClearFinished();
        }

        bool IAutomationHost.HoldsIdeEvents(string root)
        {
            var now = AutomationClock();
            lock (_gate) return now - _automationChangesEnded < IdeEventHold || _automationActive.Values.Any(run => run.Access == "mode" && SameRoot(run.Root, root));
        }

        private void Launch(string root, AgentHookStore.Rule rule, string trigger, DateTimeOffset? slot, string? detail, string? eventContext)
        {
            if (rule.Action == "notify")
            {
                if (Record(root, NewRun(rule, trigger, "notified", slot, detail))) ActiveSession.PostAutomationNotice("⏰ " + rule.Name);
                PublishAutomation();
                return;
            }
            var refusal = RunAllowance(root, rule, trigger, out var budget);
            if (refusal != null)
            {
                Record(root, NewRun(rule, trigger, "skipped", slot, refusal));
                PublishAutomation();
                return;
            }
            var access = AgentHookStore.AccessOf(rule);
            var run = NewRun(rule, trigger, "starting", slot, detail);
            run["access"] = access;
            var runId = (string)run["id"]!;
            lock (_gate) _automationActive[runId] = new ActiveRun { Rule = rule.Id, Name = rule.Name, Root = root, Access = access, Notify = rule.Notify ?? "failure" };
            if (!Record(root, run)) { lock (_gate) _automationActive.Remove(runId); return; }
            PublishAutomation();
            // With the tab commands: tabs open one at a time, never in the middle of another tab change.
            _tabCommands.Enqueue(() => RunAutomationAsync(root, rule, runId, trigger, slot, eventContext, budget)).Forget(_logger, "automation run");
        }

        /// <summary>
        /// The token budget of a new run of <paramref name="rule"/> (null = none), or why it may not start: the rule's runs per hour or its tokens
        /// for today are used up. Run now is held only to the per-run budget. An unreadable history refuses a limited rule (fail closed).
        /// </summary>
        private string? RunAllowance(string root, AgentHookStore.Rule rule, string trigger, out long? budget)
        {
            budget = rule.TokensPerRun;
            if (trigger == "manual" || (rule.RunsPerHour == null && rule.TokensPerDay == null)) return null;
            var now = AutomationClock();
            List<JObject> rows;
            try { rows = new AutomationRunStore(_environment.DataDirectory, root).List().OfType<JObject>().Where(row => (string?)row["ruleId"] == rule.Id).ToList(); }
            catch (Exception ex)
            {
                _logger.Warn("The automation run history could not be read: " + ex.Message);
                return PompLanguage.Pick("실행 기록을 읽지 못해 한도를 확인할 수 없어 건너뛰었어요.", "Skipped: the run history could not be read to check the limits.");
            }
            if (rule.RunsPerHour is int perHour)
            {
                var started = rows.Count(row => (string?)row["trigger"] != "manual" && (string?)row["status"] is not ("skipped" or "notified")
                    && RunTime(row["at"]) is DateTimeOffset at && now - at < TimeSpan.FromHours(1));
                if (started >= perHour) return PompLanguage.Pick("시간당 실행 한도(" + perHour + "회)에 닿아 건너뛰었어요.", "Skipped: the hourly limit (" + perHour + " runs) was reached.");
            }
            if (rule.TokensPerDay is long perDay)
            {
                var local = TimeZoneInfo.ConvertTime(now, AutomationZone);
                var midnight = new DateTimeOffset(local.Date, AutomationZone.GetUtcOffset(local.Date));
                var used = rows.Where(row => RunTime(row["at"]) is DateTimeOffset at && at >= midnight).Sum(row => row["tokens"]?.Type == JTokenType.Integer ? (long)row["tokens"]! : 0);
                // Runs still going have not recorded their tokens yet.
                List<PompSession> going;
                lock (_gate) going = _automationActive.Values.Where(run => run.Rule == rule.Id && run.Session != null).Select(run => run.Session!).ToList();
                used += going.Sum(session => session.AutomationRunTokens());
                if (used >= perDay)
                {
                    var text = perDay.ToString("N0", CultureInfo.InvariantCulture);
                    return PompLanguage.Pick("오늘 토큰 한도(" + text + ")를 다 써서 건너뛰었어요.", "Skipped: today's token limit (" + text + ") is used up.");
                }
                budget = budget is long perRun ? Math.Min(perRun, perDay - used) : perDay - used;
            }
            return null;
        }

        private static DateTimeOffset? RunTime(JToken? value) =>
            DateTimeOffset.TryParse((string?)value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) ? at : (DateTimeOffset?)null;

        private JObject NewRun(AgentHookStore.Rule rule, string trigger, string status, DateTimeOffset? slot, string? detail)
        {
            var at = AutomationScheduleState.Stamp(AutomationClock());
            var run = new JObject { ["id"] = Guid.NewGuid().ToString("N"), ["ruleId"] = rule.Id, ["rule"] = rule.Name, ["trigger"] = trigger, ["status"] = status, ["at"] = at };
            if (slot is DateTimeOffset scheduled) run["scheduledFor"] = AutomationScheduleState.Stamp(scheduled);
            if (status is "skipped" or "notified") run["endedAt"] = at;
            if (detail != null) run["detail"] = detail;
            return run;
        }

        private async Task RunAutomationAsync(string root, AgentHookStore.Rule rule, string runId, string trigger, DateTimeOffset? slot, string? eventContext, long? budget)
        {
            PompSession? opened = null;
            try
            {
                CancellationToken epoch;
                lock (_gate)
                {
                    if (_disposed) throw new ObjectDisposedException(nameof(PompConversationHost));
                    if (!SameRoot(root, _root) || _workspaceEpoch.IsCancellationRequested) throw new OperationCanceledException();
                    epoch = _workspaceEpoch.Token;
                }
                var partner = rule.Action == "prompt" && (rule.TargetKind == "agent" || rule.TargetKind == "team")
                    ? new ConversationPartnerPayload { Kind = rule.TargetKind!, Id = rule.TargetId } : null;
                if (partner != null) ActiveSession.CheckConversationPartner(partner);
                WorkflowInfoPayload? workflow = null;
                if (rule.Action == "workflow")
                {
                    var (scope, name) = AgentHookStore.WorkflowParts(rule.Workflow);
                    workflow = new WorkflowCatalog(root, _options.UserHome).Get(scope, name);
                    if (workflow.Note != null || string.IsNullOrWhiteSpace(workflow.Task))
                        throw new InvalidOperationException(workflow.Note ?? PompLanguage.Pick("워크플로의 작업 내용이 비어 있어요.", "The workflow has no task."));
                }
                RetireAutomationTab(root, rule.Id, runId);
                var slotId = Guid.NewGuid().ToString("N");
                var (target, created) = await OpenChildAsync(root, null, partner, null, false, epoch, slotId, unattended: true).ConfigureAwait(false);
                if (created) opened = target;
                var sessionId = target.ConversationId ?? throw new InvalidOperationException(PompLanguage.Pick("새 대화를 시작하지 못했어요.", "The new conversation did not start."));
                // Before anything runs in it: what the run may do and spend there.
                target.BeginAutomationRun(AgentHookStore.AccessOf(rule), budget);
                lock (_gate) if (_automationActive.TryGetValue(runId, out var active)) active.Session = target;
                _tabs.Observe(root, sessionId, partner, slotId);
                opened = null; // An open tab: it stays until the user closes it or the rule's next run replaces it.
                PublishTabs();
                UpdateRun(root, runId, row => row["sessionId"] = sessionId);
                PublishAutomation();
                await target.NameConversationAsync(PompLanguage.Pick("자동화 · ", "Automation · ") + rule.Name, epoch).ConfigureAwait(false);
                PublishTabs();
                if (workflow != null) await target.StartAutomationWorkflowAsync(workflow.Task!, workflow.Steps ?? new List<string>(), epoch).ConfigureAwait(false);
                var relay = new PartnerRelay
                {
                    Id = Guid.NewGuid().ToString("N"), Target = partner ?? new ConversationPartnerPayload(), FromHook = true,
                    SourceSession = AutomationSource, Root = root, RunId = runId,
                    Send = new ChatSendPayload
                    {
                        ClientMessageId = PompSession.HookMessagePrefix + Guid.NewGuid().ToString("N"), IncludeEditorContext = false,
                        Text = AutomationMessage(rule, trigger, slot, eventContext, workflow),
                    },
                };
                var delivery = new RelayDelivery(relay) { Target = target };
                lock (_gate)
                {
                    if (_disposed) throw new ObjectDisposedException(nameof(PompConversationHost));
                    if (!_channels.ContainsKey(target)) throw new InvalidOperationException(PompLanguage.Pick("자동화 탭이 닫혔어요.", "The automation tab was closed."));
                    _relays[relay.Id] = delivery;
                }
                ForwardRelay(delivery, new RelayUpdate { RelayId = relay.Id, Status = "delivered", SessionId = sessionId });
                target.AcceptRelay(relay);
            }
            catch (Exception ex)
            {
                if (opened != null) RemoveChild(opened);
                var reason = ex is OperationCanceledException || ex is ObjectDisposedException ? PompLanguage.Pick("작업 영역이 바뀌었거나 창이 닫혔어요.", "The workspace changed or the window closed.") : ex.Message;
                _logger.Warn("An automation run did not start: " + reason);
                FinishRun(root, runId, "failed", reason);
            }
        }

        /// <summary>
        /// The message of a run: what started it and when (the model can tell a late catch-up from an on-time run), the event that started it,
        /// the workflow's continue instruction with its task and steps, and the rule's own text.
        /// </summary>
        private string AutomationMessage(AgentHookStore.Rule rule, string trigger, DateTimeOffset? slot, string? eventContext, WorkflowInfoPayload? workflow)
        {
            string Local(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, AutomationZone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            var why = trigger switch
            {
                "schedule" => "a scheduled run",
                "catchup" => "a catch-up run of a schedule missed while Visual Studio was closed",
                "manual" => "a run the user started with Run now",
                _ => "a run started by an event",
            };
            var parts = new List<string>
            {
                "POMP automation \"" + rule.Name + "\": " + why + (slot is DateTimeOffset at ? ", scheduled for " + Local(at) : "") + ", started " + Local(AutomationClock())
                    + " local time. This is a new conversation for this run.",
            };
            // The run's access is enforced by the host; saying it up front spares the model refused calls.
            switch (AgentHookStore.AccessOf(rule))
            {
                case "readOnly": parts.Add("Permission for this run: read-only. Do not change files or run commands; tools that do are refused. Report what you found."); break;
                case "review": parts.Add("Permission for this run: proposals only. Do not edit files directly or run commands; stage every change with propose_workspace_edits so the user can review it."); break;
            }
            if (eventContext != null) parts.Add(eventContext);
            if (workflow != null)
            {
                parts.Add(PompLanguage.Pick("현재 작업 계획을 확인하고 미완료 단계부터 이어서 진행해 주세요. 기존 변경과 검증 결과를 먼저 확인하고, 완료하지 않은 작업을 완료했다고 보고하지 마세요.",
                    "Review the current work plan and continue from the unfinished step. Check existing changes and verification evidence first; do not report unverified work as complete."));
                parts.Add(workflow.Task + (workflow.Steps?.Count > 0 ? "\n" + string.Join("\n", workflow.Steps) : ""));
            }
            if (rule.Message.Length > 0) parts.Add(rule.Message);
            return string.Join("\n\n", parts);
        }

        /// <summary>
        /// The tab of the rule's previous run closes before its next run opens one, when nobody is looking at it and it has nothing left
        /// to do, so repeated runs do not pile up tabs. Its conversation stays in the list and in the run history.
        /// </summary>
        private void RetireAutomationTab(string root, string ruleId, string runId)
        {
            string? previous;
            try
            {
                previous = new AutomationRunStore(_environment.DataDirectory, root).List().OfType<JObject>()
                    .Where(row => (string?)row["ruleId"] == ruleId && (string?)row["id"] != runId && !string.IsNullOrEmpty((string?)row["sessionId"]))
                    .Select(row => (string?)row["sessionId"]).FirstOrDefault();
            }
            catch (Exception ex) { _logger.Warn("The automation run history could not be read: " + ex.Message); return; }
            if (previous == null) return;
            var session = Find(root, previous);
            if (session == null || ReferenceEquals(session, ActiveSession) || session.HasWorkAtRisk) return;
            RemoveChild(session);
            _tabs.Close(root, previous);
            PublishTabs();
        }

        /// <summary>A state of a run's delivery (ForwardRelay): the history row follows it.</summary>
        private void OnAutomationRelay(PartnerRelay relay, RelayUpdate update)
        {
            if (relay.RunId is not string runId) return;
            if (update.Terminal)
            {
                FinishRun(relay.Root, runId, update.Status, update.Status == "done" ? Excerpt(update.Text) : update.Error);
                return;
            }
            var status = update.Status == "sending" ? "starting" : update.Status;
            if (!AutomationRunStore.Statuses.Contains(status)) return;
            // The status says it waits for an approval or an answer; the row keeps its own note (the missed slots of a catch-up).
            UpdateRun(relay.Root, runId, row =>
            {
                row["status"] = status;
                if (update.SessionId != null) row["sessionId"] = update.SessionId;
            });
            // A wait for the user (an approval, a question, a held queue): said once in the chat they look at, and stopped after the limit (TickAutomation).
            string? waiting = null;
            lock (_gate)
            {
                if (_automationActive.TryGetValue(runId, out var active))
                {
                    if (status is not ("approval" or "waiting")) active.WaitingSince = null;
                    else
                    {
                        active.WaitingSince ??= AutomationClock();
                        if (!active.WaitNoticed) { active.WaitNoticed = true; waiting = active.Name; }
                    }
                }
            }
            var minutes = (int)ApprovalWaitLimit.TotalMinutes;
            if (waiting != null) RunNotice(waiting, PompLanguage.Pick("승인이나 답을 기다려요. " + minutes + "분 안에 답이 없으면 멈춰요.", "Waiting for an approval or an answer; it stops after " + minutes + " minutes."), "warning");
            PublishAutomation();
        }

        private static string? Excerpt(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var line = string.Join(" ", text!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return line.Length <= RunExcerptChars ? line : line.Substring(0, RunExcerptChars - 1) + "…";
        }

        private bool Record(string root, JObject run)
        {
            try { new AutomationRunStore(_environment.DataDirectory, root).Add(run); return true; }
            catch (Exception ex) { _logger.Warn("The automation run could not be recorded: " + ex.Message); return false; }
        }

        private void UpdateRun(string root, string runId, Action<JObject> change)
        {
            try { new AutomationRunStore(_environment.DataDirectory, root).Update(runId, change); }
            catch (Exception ex) { _logger.Warn("The automation run history could not be updated: " + ex.Message); }
        }

        /// <summary>
        /// The run's end: its status, and its outcome (the answer's start, the error, why its limits stopped it) after the note it started with;
        /// the tokens it used; a review run that left proposals ends as review. The chat hears of it as the rule asks (failures always), and a
        /// rule that failed <see cref="FailuresBeforeSwitchOff"/> times in a row is switched off.
        /// </summary>
        private void FinishRun(string root, string runId, string status, string? outcome)
        {
            ActiveRun? run;
            lock (_gate)
            {
                if (_automationActive.TryGetValue(runId, out run)) _automationActive.Remove(runId);
                if (run?.Access == "mode") _automationChangesEnded = AutomationClock();
            }
            var session = run?.Session;
            var tokens = session?.AutomationRunTokens() ?? 0;
            if (status == "stopped" && session?.AutomationStopReason is string why) outcome = why;
            if (status == "done" && run?.Access == "review" && session?.HasProposalAwaitingReview == true)
            {
                status = "review";
                outcome = PompLanguage.Pick("검토할 제안이 있어요.", "Proposals are waiting for your review.") + (string.IsNullOrEmpty(outcome) ? "" : " " + outcome);
            }
            var ended = AutomationScheduleState.Stamp(AutomationClock());
            UpdateRun(root, runId, row =>
            {
                var note = (string?)row["detail"];
                row["status"] = status; row["endedAt"] = ended;
                row["detail"] = string.IsNullOrEmpty(note) ? outcome : string.IsNullOrEmpty(outcome) ? note : note + " · " + outcome;
                if (tokens > 0) row["tokens"] = tokens;
            });
            var switchedOff = status == "failed" && run != null && SwitchOffAfterFailures(root, run.Rule);
            if (switchedOff)
                UpdateRun(root, runId, row => row["detail"] = (string?)row["detail"] + " · " + PompLanguage.Pick(FailuresBeforeSwitchOff + "번 연속 실패해서 규칙을 껐어요.", "The rule was switched off after " + FailuresBeforeSwitchOff + " failures in a row."));
            if (run != null)
            {
                var reason = Excerpt(outcome) is string text ? " " + text : "";
                if (switchedOff) RunNotice(run.Name, PompLanguage.Pick(FailuresBeforeSwitchOff + "번 연속 실패해서 규칙을 껐어요.", "Switched off after " + FailuresBeforeSwitchOff + " failures in a row.") + reason, "warning");
                else if (status == "failed") RunNotice(run.Name, PompLanguage.Pick("실패했어요.", "Failed.") + reason, "warning");
                else if (status == "stopped") RunNotice(run.Name, PompLanguage.Pick("멈췄어요.", "Stopped.") + reason, "warning");
                else if (status == "review") RunNotice(run.Name, PompLanguage.Pick("검토할 제안이 있어요.", "Proposals are waiting for your review."), "info");
                else if (run.Notify == "always") RunNotice(run.Name, PompLanguage.Pick("끝났어요.", "Finished.") + reason, "info");
            }
            PublishAutomation();
        }

        /// <summary>Switches the rule off when its last <see cref="FailuresBeforeSwitchOff"/> finished runs all failed; true when it did.</summary>
        private bool SwitchOffAfterFailures(string root, string ruleId)
        {
            try
            {
                var last = new AutomationRunStore(_environment.DataDirectory, root).List().OfType<JObject>()
                    .Where(row => (string?)row["ruleId"] == ruleId && (string?)row["status"] is not ("skipped" or "notified") && !AutomationRunStore.Active.Contains((string?)row["status"] ?? ""))
                    .Take(FailuresBeforeSwitchOff).ToList();
                return last.Count == FailuresBeforeSwitchOff && last.All(row => (string?)row["status"] == "failed")
                    && new AgentHookStore(_environment.DataDirectory, root).SwitchOff(ruleId);
            }
            catch (Exception ex) { _logger.Warn("A failing automation rule could not be switched off: " + ex.Message); return false; }
        }

        /// <summary>A run's notice in the chat the user looks at.</summary>
        private void RunNotice(string rule, string text, string level) =>
            ActiveSession.PostAutomationNotice(PompLanguage.Pick("자동화 · ", "Automation · ") + rule + ": " + text, level);

        /// <summary>Runs still going when the window closes end as stopped: nothing in this window follows them any more.</summary>
        private void StopAutomationRuns()
        {
            KeyValuePair<string, ActiveRun>[] runs;
            lock (_gate) { runs = _automationActive.ToArray(); _automationActive.Clear(); }
            var ended = AutomationScheduleState.Stamp(AutomationClock());
            foreach (var run in runs)
                UpdateRun(run.Value.Root, run.Key, row => { row["status"] = "stopped"; row["endedAt"] = ended; row["detail"] = PompLanguage.Pick("VS 창이 닫혀 실행을 멈췄어요.", "Stopped: the VS window closed."); });
        }

        /// <summary>The page sees the history with the rules of the conversation it shows; false when there is no page yet.</summary>
        private bool PublishAutomation()
        {
            PompSession active;
            lock (_gate) { if (_disposed || _page == null) return false; active = _active; }
            active.RepublishAgentHooks();
            return true;
        }
    }
}
