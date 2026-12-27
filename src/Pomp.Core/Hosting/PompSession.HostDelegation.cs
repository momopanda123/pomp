using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Tools;
using Pomp.Ui;

namespace Pomp.Hosting
{
    // Workers POMP runs itself: Ultra tasks and team members of a native chat (delegate_task, task_status, task_cancel) and, through the
    // same job, stream and report code, of an ACP chat (PompSession.AcpDelegation.cs).
    public sealed partial class PompSession
    {
        /// <summary>The model, role and effort one worker runs with.</summary>
        private sealed class WorkerAssignment
        {
            internal AgentRole? Role;
            internal string Model = "";
            internal string? Thinking;
            /// <summary>The user chose this level for this model. Any other level is fitted to what the worker's model supports.</summary>
            internal bool ExactThinking;
            internal string Name => Role?.Name ?? Model;
        }

        private sealed class WorkerTask
        {
            internal readonly string Id;
            internal readonly TaskCompletionSource<HostToolResult> Completion = new TaskCompletionSource<HostToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly CancellationTokenSource Stop;
            /// <summary>The Ultra worker row that runs this task; -1 for a team member.</summary>
            internal readonly int WorkerIndex;
            /// <summary>Adds what the worker used to its turn and returns its tokens so far; set by its creator.</summary>
            internal Func<long?, (long Work, long Budget), long, bool, long> Observe = null!;
            /// <summary>A native chat's worker shows among the background tasks with a stop button, under its team if it has one.</summary>
            internal bool Listed;
            internal string? Team;
            internal string? ApprovedPlan;
            /// <summary>Written by the worker connection's reader only.</summary>
            internal int ToolCalls;
            // Under _stateLock. CountedTokens is the part already added to the conversation's usage.
            private long? _reported, _budget;
            private long _estimated, _counted;
            internal long EffectiveTokens => _reported ?? _estimated;
            // Native usage includes cache reads in the run budget, not in the work shown for this member.
            internal long BudgetTokens => _budget ?? EffectiveTokens;

            internal WorkerTask(CancellationToken owner, int workerIndex = -1, string? id = null)
            {
                Id = id ?? NewWorkerId();
                Stop = CancellationTokenSource.CreateLinkedTokenSource(owner);
                WorkerIndex = workerIndex;
            }

            /// <summary>Records reported or estimated tokens; returns how many of them are new to the conversation's total.</summary>
            internal long AddTokens(long? reportedTotal, (long Work, long Budget) reportedDelta, long estimatedDelta)
            {
                if (reportedTotal > 0) _reported = Math.Max(_reported ?? 0, reportedTotal.Value);
                if (reportedDelta.Budget > 0)
                {
                    _reported = (_reported ?? 0) + reportedDelta.Work;
                    _budget = (_budget ?? 0) + reportedDelta.Budget;
                }
                if (estimatedDelta > 0) _estimated += estimatedDelta;
                // The first report can be lower than the estimate already counted. Do not count that part again as it grows.
                var added = Math.Max(0, EffectiveTokens - _counted);
                _counted += added;
                return added;
            }
        }

        private static string NewWorkerId() => "pomp-" + Guid.NewGuid().ToString("N");

        /// <summary>The last non-empty line of streamed text, with its whitespace collapsed.</summary>
        internal static string LatestLineSnippet(string text, int max = 140)
        {
            var end = text.Length;
            while (end > 0 && char.IsWhiteSpace(text[end - 1])) end--;
            var start = end;
            while (start > 0 && text[start - 1] is not ('\r' or '\n')) start--;
            var line = new StringBuilder();
            var space = false;
            for (var i = start; i < end && line.Length < max; i++)
            {
                if (char.IsWhiteSpace(text[i])) { space = line.Length > 0; continue; }
                if (space) line.Append(' ');
                space = false;
                line.Append(text[i]);
            }
            if (line.Length > max) line.Length = max;
            return line.ToString();
        }

        /// <summary>What a worker is doing, from an ACP tool kind or an omp tool name.</summary>
        private static string WorkerToolLabel(string? kind) => kind switch
        {
            "read" => PompLanguage.Pick("파일 읽는 중", "Reading files"),
            "edit" or "move" or "delete" or "write" or "ast_edit" => PompLanguage.Pick("파일 변경 중", "Changing files"),
            "search" or "grep" or "glob" or "find" => PompLanguage.Pick("검색 중", "Searching"),
            "execute" or "bash" => PompLanguage.Pick("명령 실행 중", "Running a command"),
            _ => PompLanguage.Pick("도구 사용 중", "Using a tool"),
        };

        private static string WorkerToolProgress(string? kind, string? detail, JObject? args)
        {
            if (string.IsNullOrWhiteSpace(detail))
                detail = args.GetString("path") ?? args.GetString("file_path") ?? args.GetString("command") ?? args.GetString("pattern") ?? args.GetString("query");
            var label = WorkerToolLabel(kind);
            return string.IsNullOrWhiteSpace(detail) ? label : LimitPlanText(label + ": " + OneLine(detail!), 160);
        }

        // One delegated job's stream. Its tokens (reports and streamed-text estimates) always reach the job's turn. An Ultra worker's
        // text and tool calls also show as its own sub-chat (never the main transcript or the coordinator's context); a team member's do not.
        // Text and tool calls arrive from the worker connection's reader, one at a time.
        private sealed class WorkerStream
        {
            private const int TailChars = 2048;
            private readonly PompSession _owner;
            private readonly WorkerTask _job;
            private readonly string _promptId, _session, _label;
            private readonly CancellationToken _stop;
            // Orders posts against the end, which a cancelled worker sends while its reader may still be busy.
            private readonly object _sync = new object();
            private readonly StringBuilder _tail = new StringBuilder();
            private readonly Dictionary<string, long> _toolTicks = new Dictionary<string, long>(StringComparer.Ordinal);
            private string? _tailMessage, _tailKind;
            private long _units, _tokens, _postedTokens, _postedTick;
            private bool _ended;
            internal bool Visible => _job.WorkerIndex >= 0;

            internal WorkerStream(PompSession owner, WorkerTask job, string promptId, string label, string session)
            {
                _owner = owner; _job = job; _promptId = promptId; _label = label; _session = session;
                _stop = job.Stop.Token;
            }

            private UltraWorkerUpdatePayload Update(string kind) => new UltraWorkerUpdatePayload
            {
                SessionId = _session, PromptId = _promptId, TaskId = _job.Id, WorkerIndex = _job.WorkerIndex, Kind = kind,
            };

            private void Post(string type, object payload, bool end = false)
            {
                lock (_sync)
                {
                    // A cancelled worker still has to end.
                    if (!Visible || _ended || (!end && _stop.IsCancellationRequested)) return;
                    _ended = end;
                    // Logged with the turn, so a page that reloads or returns to this tab gets the sub-chat back.
                    _owner._ui.Post(type, payload, UiDelivery.Transcript);
                }
            }

            internal void OnStart(string assignment)
            {
                var update = Update("start");
                update.Status = "running";
                update.WorkerLabel = _label;
                update.Assignment = LimitPlanText(assignment, 8000);
                update.ProgressText = LimitPlanText(OneLine(assignment), 160);
                update.Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Post(UiMessageTypes.UltraWorkerUpdate, update);
            }

            /// <summary>Streamed model text: counts its estimated tokens and posts it with a one-line progress snippet.</summary>
            internal void OnText(string messageId, string deltaKind, string text)
            {
                if (text.Length == 0 || _stop.IsCancellationRequested) return;
                // Same estimate as EstimateTokens, rounded once per task, not once per streamed fragment.
                var previous = (_units + 3) / 4;
                foreach (var c in text) _units += c < 128 ? 1 : 4;
                var estimated = (_units + 3) / 4 - previous;
                if (estimated > 0) OnTokens(estimatedDelta: estimated);
                if (!Visible) return;

                if (_tailMessage != messageId || _tailKind != deltaKind) { _tailMessage = messageId; _tailKind = deltaKind; _tail.Clear(); }
                _tail.Append(text);
                if (_tail.Length > 2 * TailChars) _tail.Remove(0, _tail.Length - TailChars);
                var progress = LatestLineSnippet(_tail.ToString());
                OnDelta(messageId, deltaKind, text, progress.Length == 0 ? null : progress, _tokens > 0 ? _tokens : (long?)null);
            }

            internal void OnDelta(string messageId, string deltaKind, string delta, string? progressText, long? tokens) =>
                Post(UiMessageTypes.UltraWorkerDelta, new UltraWorkerDeltaPayload
                {
                    SessionId = _session, PromptId = _promptId, TaskId = _job.Id, WorkerIndex = _job.WorkerIndex,
                    MessageId = messageId, DeltaKind = deltaKind, Delta = delta, ProgressText = progressText, Tokens = tokens,
                });

            /// <summary>Also for a worker without a sub-chat (a team member).</summary>
            internal void CountTool() => Interlocked.Increment(ref _job.ToolCalls);

            internal void OnToolStart(string toolCallId, string toolName, string? toolArgs, string progressText)
            {
                var update = Update("toolStart");
                update.ToolCallId = toolCallId;
                update.ToolName = toolName;
                update.ToolArgs = toolArgs == null ? null : LimitPlanText(toolArgs, 1000);
                update.ProgressText = progressText;
                Post(UiMessageTypes.UltraWorkerUpdate, update);
            }

            internal void OnToolUpdate(string toolCallId, string text, string? progressText)
            {
                // Each update replaces the last and the end carries the result. A chatty command must not fill the page's queue.
                var now = Stopwatch.GetTimestamp();
                if (_toolTicks.TryGetValue(toolCallId, out var last) && now - last < Stopwatch.Frequency / 5) return;
                _toolTicks[toolCallId] = now;
                var update = Update("toolUpdate");
                update.ToolCallId = toolCallId;
                update.Text = LimitPlanText(text, 4000);
                update.ProgressText = progressText;
                Post(UiMessageTypes.UltraWorkerUpdate, update);
            }

            internal void OnToolEnd(string toolCallId, string toolName, string? text, bool isError, string? progressText)
            {
                _toolTicks.Remove(toolCallId);
                var update = Update("toolEnd");
                update.ToolCallId = toolCallId;
                update.ToolName = toolName;
                update.Text = string.IsNullOrEmpty(text) ? null : LimitPlanText(text!, 4000);
                update.IsError = isError;
                update.ProgressText = progressText;
                Post(UiMessageTypes.UltraWorkerUpdate, update);
            }

            internal void OnTokens(long? reportedTotal = null, (long Work, long Budget) reportedDelta = default, long estimatedDelta = 0, bool forcePublish = false)
            {
                if (_stop.IsCancellationRequested) return;
                // Outside _sync: reaching a budget here can cancel this worker.
                _tokens = _job.Observe(reportedTotal, reportedDelta, estimatedDelta, forcePublish);
                var now = Stopwatch.GetTimestamp();
                if (!Visible || _tokens == _postedTokens || !(forcePublish || reportedTotal.HasValue || reportedDelta.Budget > 0 ||
                    now - _postedTick >= Stopwatch.Frequency / 2)) return;
                _postedTokens = _tokens;
                _postedTick = now;
                var update = Update("status");
                update.Status = "running";
                update.Tokens = _tokens;
                Post(UiMessageTypes.UltraWorkerUpdate, update);
            }

            internal void OnEnd(string status, string output)
            {
                var tokens = _job.Observe(null, default, 0, true);
                var update = Update("end");
                update.Status = status;
                update.WorkerLabel = _label;
                update.Text = LimitPlanText(output, 16000);
                update.ProgressText = LimitPlanText(OneLine(output), 160);
                update.Tokens = tokens > 0 ? tokens : (long?)null;
                update.Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Post(UiMessageTypes.UltraWorkerUpdate, update, end: true);
            }
        }

        /// <summary>Runs one delegated job to its report, shown as a tool card, in the run history and (Ultra) as a sub-chat.</summary>
        private async Task ExecuteWorkerTaskAsync(WorkerTask job, TurnState turn, string? plan, WorkerAssignment worker, string body,
            bool isolated = false, bool blockSubagents = false, string? pipelineRoot = null, HostTeamSeat? seat = null, bool readOnly = false)
        {
            const string tool = "task";
            var watch = Stopwatch.StartNew();
            var stop = job.Stop.Token;
            var session = _info.SessionId!;
            var entry = new JObject { ["id"] = job.Id, ["agent"] = worker.Name, ["promptId"] = turn.PromptId, ["status"] = "running" };
            var stream = new WorkerStream(this, job, turn.PromptId, worker.Name, session);
            void List(string? assignment)
            {
                if (!job.Listed) return;
                var shown = (JObject)entry.DeepClone();
                if (assignment != null) shown["assignment"] = LimitPlanText(assignment, 500);
                if (job.Team != null) shown["team"] = job.Team;
                _backgroundAgents.SetHostJob(session, shown);
            }
            HostToolResult result;
            string output;
            try
            {
                stop.ThrowIfCancellationRequested();
                var root = ConversationRoot;
                RequireAcpWorkspace(root);
                if (!readOnly) RefuseInReviewOnlyWorkspace();
                _ui.Post(UiMessageTypes.ChatToolStart, new ChatToolStartPayload
                {
                    ToolName = tool, ToolCallId = job.Id, IsHostTool = true,
                    Args = new JObject { ["agent"] = worker.Name, ["task"] = LimitPlanText(body, 1500), ["model"] = worker.Model },
                });
                ObserveRunJob(session, entry, true);
                List(body);
                stream.OnStart(body); // The task as written, before POMP's own instructions are added.
                void Progress(string text)
                {
                    if (!stop.IsCancellationRequested) _ui.Post(UiMessageTypes.ChatToolUpdate, new ChatToolUpdatePayload { ToolCallId = job.Id, Text = LimitPlanText(text, 1500) });
                }
                body = "POMP worker: perform only this assignment. Do not delegate. Return evidence, changes, checks and limitations.\n" +
                    (pipelineRoot != null ? "Work only in the shared pipeline work tree (your working directory). It contains earlier stages' changes. Leave your changes there for later stages and the team's final review patch; do not edit the original workspace.\n"
                        : isolated ? "Work in your isolated work tree; your changes return as a review patch.\n" : "") +
                    (plan == null ? "" : "User-approved scope (do not exceed):\n" + plan + "\n") + body;
                using var worktree = isolated && pipelineRoot == null ? await AgentClients.AcpWorktree.CreateAsync(root, stop).ConfigureAwait(false) : null;
                var workRoot = pipelineRoot ?? worktree?.WorkingDirectory;
                output = AgentRoster.IsAcpWorkerModel(worker.Model)
                    ? await RunAcpWorkerAsync(root, worker.Role, worker.Model.Substring(AcpRolePrefix.Length), worker.Thinking, body, Progress, stop, blockSubagents: blockSubagents, workRoot: workRoot, exactThinking: worker.ExactThinking, stream: stream, readOnly: readOnly).ConfigureAwait(false)
                    : await RunNativeWorkerAsync(root, worker.Role, worker.Model, worker.Thinking, body, Progress, stop, workRoot: workRoot, stream: stream, seat: seat, readOnly: readOnly, exactThinking: worker.ExactThinking).ConfigureAwait(false);
                if (worktree != null)
                {
                    var patchPath = await worktree.CapturePatchAsync(job.Id, stop).ConfigureAwait(false);
                    if (patchPath != null) _isolationResults?.ObservePatch(patchPath, worker.Name, job.Id, root, session);
                }
                stop.ThrowIfCancellationRequested();
                if (pipelineRoot != null && string.IsNullOrWhiteSpace(output))
                    throw new InvalidOperationException("The pipeline member did not return a final report.");
                entry["status"] = "completed";
                result = HostToolResult.Text(LimitPlanText(output, 32000));
            }
            catch (Exception ex)
            {
                var cancelled = ex is OperationCanceledException || stop.IsCancellationRequested;
                entry["status"] = cancelled ? "cancelled" : "error";
                output = cancelled ? PompLanguage.Pick("작업을 취소했습니다.", "Task cancelled.") : ex.Message;
                result = HostToolResult.Error(output);
            }
            try
            {
                entry["result"] = LimitPlanText(output, 8000);
                long tokens;
                lock (_stateLock) tokens = job.EffectiveTokens;
                var toolCalls = Volatile.Read(ref job.ToolCalls);
                if (tokens > 0 || toolCalls > 0)
                    entry["progress"] = new JObject { ["toolCount"] = toolCalls, ["tokens"] = tokens > 0 ? tokens : (long?)null, ["durationMs"] = watch.ElapsedMilliseconds };
                ObserveRunJob(session, entry, false);
                List(null);
                stream.OnEnd((string)entry["status"]!, output);
                _ui.Post(UiMessageTypes.ChatToolEnd, new ChatToolEndPayload { ToolCallId = job.Id, ToolName = tool,
                    ResultText = LimitPlanText(output, 3000), DurationMs = watch.ElapsedMilliseconds, IsError = result.IsError });
            }
            finally { job.Completion.TrySetResult(result); }
        }

        private static List<string>? ReadDelegatedTasks(JObject args, int maxParallel, bool withRoles = false)
        {
            if (args.Count != (withRoles ? 2 : 1) || args["tasks"] is not JArray tasks || tasks.Count < 1 || tasks.Count > maxParallel ||
                tasks.Any(t => t.Type != JTokenType.String || string.IsNullOrWhiteSpace((string?)t) || ((string)t!).Length > HostControlTools.TaskChars) ||
                tasks.Values<string>().Distinct(StringComparer.Ordinal).Count() != tasks.Count) return null;
            return tasks.Select(t => (string)t!).ToList();
        }

        private static (int Parallel, int Total) DelegationLimits(PompModePolicy policy)
        {
            var parallel = Math.Max(PompModePolicy.MinMaxUltraWorkers, policy.MaxUltraWorkers);
            return (parallel, Math.Max(16, parallel * 4));
        }

        private static HostToolResult DelegationArgumentError(int maxParallel) =>
            HostToolResult.Error($"Supply tasks: 1 to {maxParallel} distinct non-empty assignment strings up to 16000 characters each.");

        private static HostToolResult DelegationCapacityError((int Parallel, int Total) limits) =>
            HostToolResult.Error($"At most {limits.Parallel} workers at once and {limits.Total} tasks per request. Collect existing reports first.");

        private static HostToolResult DelegationStarted(IEnumerable<WorkerTask> jobs) =>
            HostToolResult.Text(new JObject { ["taskIds"] = new JArray(jobs.Select(j => j.Id)) }.ToString(Newtonsoft.Json.Formatting.None));

        /// <summary>task_status (and task_cancel): the report, or "still running" after one slice within a tool call's patience.</summary>
        private async Task<HostToolResult> WaitWorkerAsync(WorkerTask job, bool cancel, CancellationToken token)
        {
            if (cancel) Cancel(job.Stop);
            var result = job.Completion.Task;
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            var first = await Task.WhenAny(result, Task.Delay(TimeSpan.FromSeconds(25), wait.Token)).ConfigureAwait(false);
            wait.Cancel();
            token.ThrowIfCancellationRequested();
            return first == result ? await result.ConfigureAwait(false) : HostToolResult.Text("Still running. Call task_status again to collect the report.");
        }

        private static async Task DrainWorkersAsync(IReadOnlyList<WorkerTask> jobs)
        {
            foreach (var job in jobs)
            {
                await job.Completion.Task.ConfigureAwait(false);
                job.Stop.Dispose();
            }
        }

        // ---- a native chat's control tools -----------------------------------------------------------------------------------

        private readonly ConcurrentDictionary<string, CancellationTokenSource> _hostTeamJobs = new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);

        private Task<HostToolResult> HandleHostControlAsync(HostToolInvocation call, CancellationToken token)
        {
            if (WorkspaceSwitchBlock() is string block) return Task.FromResult(HostToolResult.Error(block));
            // These calls bypass the dispatcher's admission check, so the project policy is applied here.
            if (ProjectExecutionPolicy.CheckTool(_workingDirectory, call.ToolName, call.Arguments) is string denied)
            {
                _logger.Warn("Host tool policy denied " + call.ToolName + ": " + denied);
                return Task.FromResult(HostToolResult.Error(denied));
            }
            return call.ToolName switch
            {
                HostControlTools.RunTeam => HandleNativeTeamAsync(call, token),
                HostControlTools.Computer => HandleNativeComputerAsync(call, token),
                _ => HandleNativeDelegationAsync(call, token),
            };
        }

        /// <summary>The one native turn whose omp (<paramref name="origin"/>) may use a control tool now.</summary>
        private TurnState? ActiveNativeTurnLocked(object? origin)
        {
            if (origin is not OmpConnection connection || !ReferenceEquals(connection, _epochConnection) || connection.IsClosed || _epoch.IsCancellationRequested ||
                _sessionSwitchUncertain || _recoveryStatus != "ready" || _turns.Count != 1) return null;
            var turn = _turns.Values.First();
            return turn.Acp || turn.StopRequested || !ReferenceEquals(turn.Connection, connection) ? null : turn;
        }

        private TurnState? UltraTurnLocked(object? origin) =>
            _hostMode?.Mode == "ultra" && CanUseHostUltraLocked() && ActiveNativeTurnLocked(origin) is { Team: null } turn ? turn : null;

        private async Task<HostToolResult> HandleNativeDelegationAsync(HostToolInvocation call, CancellationToken token)
        {
            const string unavailable = "Delegation requires an active Ultra request of this conversation (team requests use run_team).";
            var args = call.Arguments;
            if (call.ToolName != HostControlTools.DelegateTask)
            {
                WorkerTask? selected = null;
                lock (_stateLock)
                {
                    if (UltraTurnLocked(call.Origin) is not { } active) return HostToolResult.Error(unavailable);
                    if (args.Count != 1 || args.GetString("taskId") is not string id || !active.Jobs.TryGetValue(id, out selected))
                        return HostToolResult.Error("Unknown task for this request.");
                }
                return await WaitWorkerAsync(selected, call.ToolName == HostControlTools.TaskCancel, token).ConfigureAwait(false);
            }

            var requested = args["roles"] as JArray;
            const int maxBatch = PompModePolicy.MaxUltraWorkersLimit;
            if (ReadDelegatedTasks(args, maxBatch, requested != null) is not { } tasks) return DelegationArgumentError(maxBatch);
            if (requested != null && (requested.Count != tasks.Count ||
                requested.Any(r => r.Type != JTokenType.String || !AgentRoster.IsValidName((string)r!))))
                return HostToolResult.Error("Supply one registered role name per assignment.");
            RefuseInReviewOnlyWorkspace();
            TurnState turn;
            SemaphoreSlim admission;
            CancellationToken stop;
            CancellationTokenSource pending;
            lock (_stateLock)
            {
                if (UltraTurnLocked(call.Origin) is not { FinishingWorkers: false } active) return HostToolResult.Error(unavailable);
                turn = active;
                admission = turn.WorkerAdmission ??= new SemaphoreSlim(1, 1);
                stop = TurnJobsTokenLocked(turn);
                pending = CancellationTokenSource.CreateLinkedTokenSource(stop, token);
            }
            using var owned = pending;
            // A second concurrent batch must see the same row rotation the person saw when approving the first.
            await admission.WaitAsync(pending.Token).ConfigureAwait(false);
            try
            {
                var limits = DelegationLimits(ModePolicy);
                List<UltraWorkerEntry> slots;
                int start;
                lock (_stateLock)
                {
                    if (UltraTurnLocked(call.Origin) != turn || turn.FinishingWorkers) return HostToolResult.Error(unavailable);
                    start = turn.Jobs.Count;
                    if (start + tasks.Count > limits.Total) return DelegationCapacityError(limits);
                    slots = UltraWorkersOrDefault(_hostMode!.UltraWorkers, _hostMode.UltraWorker, _hostMode.UltraThinking, limits.Parallel);
                }
                var roles = GetAgentRoster().ListRoles();
                var workers = new WorkerAssignment[tasks.Count];
                for (var i = 0; i < tasks.Count; i++)
                {
                    var slot = slots[(start + i) % slots.Count];
                    var selected = requested == null ? "pomp" : (string)requested[i]!;
                    workers[i] = ResolveHostWorker(slot.Worker, slot.Thinking, roles, selected);
                }
                if (await ApproveHostAssignmentsAsync(call, turn, workers.Select(w => w.Name).ToArray(), tasks, pending.Token).ConfigureAwait(false) is string refusal)
                    return HostToolResult.Error(refusal);

                var jobs = new List<WorkerTask>(tasks.Count);
                lock (_stateLock)
                {
                    if (pending.IsCancellationRequested || UltraTurnLocked(call.Origin) != turn || turn.FinishingWorkers) return HostToolResult.Error(unavailable);
                    turn.WorkerSlots ??= new SemaphoreSlim(limits.Parallel, limits.Parallel);
                    for (var i = 0; i < tasks.Count; i++) jobs.Add(AddHostJobLocked(turn, stop, (start + i) % slots.Count));
                }
                for (var i = 0; i < jobs.Count; i++)
                    RunHostJobAsync(turn, jobs[i], workers[i], tasks[i]).Forget(_logger, "delegation");
                return DelegationStarted(jobs);
            }
            finally { admission.Release(); }
        }

        /// <summary>A worker row, or a team member as "agent:&lt;name&gt;": "agent:&lt;role&gt;", "model:&lt;provider/id&gt;" or the main model.</summary>
        private (AgentRole? Role, string? Model) ReadWorkerSelector(string? selector, IReadOnlyList<AgentRole>? roles)
        {
            if (selector == null) return (null, null);
            if (selector.StartsWith("agent:", StringComparison.Ordinal))
            {
                var name = selector.Substring("agent:".Length);
                var role = (roles ?? GetAgentRoster().ListRoles()).FirstOrDefault(r => r.Name == name && !r.Shadowed && string.IsNullOrEmpty(r.Error))
                    ?? throw new InvalidOperationException(RoleChanged);
                return (role, role.Model);
            }
            if (selector.StartsWith("model:", StringComparison.Ordinal))
            {
                var model = selector.Substring("model:".Length);
                if (model.IndexOf('/') <= 0 || model.EndsWith("/", StringComparison.Ordinal) || model.StartsWith("-", StringComparison.Ordinal)
                    || model.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is ',' or ':' or '@' or '*' or '?' or '[' or ']'))
                    throw new ArgumentException(ModeChangedMessage);
                return (null, model);
            }
            throw new ArgumentException(ModeChangedMessage);
        }

        private static string? RoleLevel(AgentRole? role) =>
            role?.ThinkingLevel is null or "" or "inherit" or "default" or "auto" ? null : role.ThinkingLevel;

        private WorkerAssignment ResolveHostWorker(string? selector, string? thinking, IReadOnlyList<AgentRole> roles, string? automaticRole = null)
        {
            var (role, model) = ReadWorkerSelector(selector, roles);
            if (role == null && automaticRole != null)
            {
                if (!roles.Any(r => r.Name == automaticRole && !r.Shadowed && string.IsNullOrEmpty(r.Error)))
                    throw new InvalidOperationException("Unknown role '" + automaticRole + "': no usable role with this name is registered.");
                var selected = ReadWorkerSelector("agent:" + automaticRole, roles);
                role = selected.Role!;
                if (model == null) model = selected.Model;
                else
                {
                    // A model pin replaces the role's model selector, never its instructions or tool policy.
                    role = role.Copy();
                    role.Model = model;
                }
            }
            var exact = thinking != null && selector?.StartsWith("model:", StringComparison.Ordinal) == true;
            thinking ??= RoleLevel(role);
            if (model is null or "" or "inherit")
            {
                lock (_stateLock)
                {
                    var main = _info.Model ?? throw new InvalidOperationException(ModeChangedMessage);
                    model = main.Provider + "/" + main.Id;
                    if (thinking == null && _info.ThinkingLevel is { } level && ProviderSetup.IsExplicitThinkingLevel(level)) thinking = level;
                }
            }
            if (AgentRoster.IsAntigravitySelector(model) && !AgentRoster.IsAcpWorkerModel(model)) throw new InvalidOperationException(RoleChanged);
            return new WorkerAssignment { Model = SelectWorkerModel(model!), Role = role, Thinking = thinking, ExactThinking = exact };
        }

        /// <summary>
        /// The model a worker starts with from a role's fallback list: "@role" entries follow the user's pins, and the first one the
        /// engine lists wins (the first usable one before a list was read). A single selector is returned as written.
        /// </summary>
        private string SelectWorkerModel(string model)
        {
            var selectors = AgentRoster.ModelSelectors(model);
            if (selectors.Count == 1 && selectors[0] == model) return model;
            var pins = ModelRolesForOverlay();
            var known = _providerSetup.KnownModels();
            string? first = null;
            foreach (var selector in selectors)
            {
                var candidate = PinnedModel(selector, pins);
                if (!IsNativeWorkerModel(candidate)) continue;
                // An unpinned "@role" is resolved by omp itself, so it cannot be looked up.
                if (known == null || candidate[0] == '@' || known.Contains(candidate)) return candidate;
                first ??= candidate;
            }
            return first ?? throw new InvalidOperationException(NativeWorkerUnavailable);
        }

        private static string PinnedModel(string selector, IReadOnlyDictionary<string, string> pins) =>
            selector.StartsWith("@", StringComparison.Ordinal) && pins.TryGetValue(selector.Substring(1), out var pin) && !string.IsNullOrWhiteSpace(pin)
                ? pin.Trim() : selector;

        /// <summary>One "provider/id" or "@role" alias; never an Antigravity model, an option or a pattern.</summary>
        private static bool IsNativeWorkerModel(string model)
        {
            if (model.Length == 0 || model[0] == '-' || AgentRoster.IsAntigravitySelector(model) ||
                model.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is ',' or '[' or ']' or '*' or '?')) return false;
            var slash = model.IndexOf('/');
            return model[0] == '@' ? model.Length > 1 && slash < 0 : slash > 0 && slash < model.Length - 1;
        }

        // The source is disposed once the turn is closed (CloseTurnJobsAsync): link to this token under the same lock, not after it.
        private CancellationToken TurnJobsTokenLocked(TurnState turn) =>
            (turn.JobsStop ??= CancellationTokenSource.CreateLinkedTokenSource(_epoch.Token, _disposeCts.Token)).Token;

        // Cancellation callbacks reach workers and approvals: never run them under the state lock.
        private void RequestJobsStopLocked(TurnState turn)
        {
            if (turn.JobsStop is { } stop) turn.JobsCancellation ??= Task.Run(() => Cancel(stop));
        }

        private async Task FinishWorkersAsync(TurnState turn, Task<HostToolResult>[] reports)
        {
            await Task.WhenAll(reports).ConfigureAwait(false);
            EndTurn(turn.PromptId, "completed", null);
            RequestInfoRefresh();
        }

        /// <summary>The turn ended: nothing of it may keep running or ask for approval.</summary>
        private async Task CloseTurnJobsAsync(TurnState turn)
        {
            Task cancellation;
            CancellationTokenSource stop;
            lock (_stateLock)
            {
                if (turn.JobsStop is not { } source) return;
                stop = source;
                RequestJobsStopLocked(turn);
                cancellation = turn.JobsCancellation!;
            }
            await cancellation.ConfigureAwait(false);
            // Only now: a team member could still be added until its stop was requested.
            WorkerTask[] jobs;
            lock (_stateLock) jobs = turn.Jobs.Values.ToArray();
            await DrainWorkersAsync(jobs).ConfigureAwait(false);
            stop.Dispose();
        }

        private WorkerTask AddHostJobLocked(TurnState turn, CancellationToken stop, int workerIndex, string? team = null, string? id = null)
        {
            var job = new WorkerTask(stop, workerIndex, id) { Listed = true, Team = team, ApprovedPlan = turn.WorkerPlan };
            job.Observe = (total, delta, estimate, force) => ObserveHostWorkerTokens(turn, job, total, delta, estimate, force);
            turn.Jobs.Add(job.Id, job);
            _hostTeamJobs[job.Id] = job.Stop;
            return job;
        }

        private async Task RunHostJobAsync(TurnState turn, WorkerTask job, WorkerAssignment worker, string body,
            bool isolated = false, bool blockSubagents = false, string? pipelineRoot = null, HostTeamSeat? seat = null, bool readOnly = false)
        {
            var slots = turn.WorkerSlots;
            var acquired = false;
            try
            {
                if (slots != null)
                {
                    try { await slots.WaitAsync(job.Stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException)
                    {
                        job.Completion.TrySetResult(HostToolResult.Error(PompLanguage.Pick("작업을 취소했습니다.", "Task cancelled.")));
                        return;
                    }
                    acquired = true;
                }
                await ExecuteWorkerTaskAsync(job, turn, job.ApprovedPlan, worker, body, isolated, blockSubagents, pipelineRoot, seat, readOnly).ConfigureAwait(false);
            }
            finally
            {
                if (acquired) slots!.Release();
                _hostTeamJobs.TryRemove(job.Id, out _);
            }
        }

        private long ObserveHostWorkerTokens(TurnState turn, WorkerTask job, long? reportedTotal, (long Work, long Budget) reportedDelta, long estimatedDelta, bool forcePublish)
        {
            long added, tokens;
            HostRun? run;
            lock (_stateLock)
            {
                added = job.AddTokens(reportedTotal, reportedDelta, estimatedDelta);
                tokens = job.EffectiveTokens;
                run = _hostRun?.Turn == turn ? _hostRun : null;
            }
            if (added > 0)
            {
                Interlocked.Add(ref _usageTokens, added);
                CheckAutomationBudget();
            }
            if (run != null) ObserveHostRunTokens(run, forcePublish || reportedTotal.HasValue || reportedDelta.Budget > 0);
            return tokens;
        }
    }
}
