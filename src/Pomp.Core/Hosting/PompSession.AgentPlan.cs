using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Internal;
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.Hosting
{
    // The user's edit of the agent's current plan (omp todo phases). omp (18.4.3 through 18.8.6) keeps a set_todos edit in memory only: the
    // next todo tool call builds on it (and records it), while a restart, session switch or compaction re-reads the plan from
    // the conversation. The page states this; the host only guarantees that it never overwrites a plan the user has not seen
    // (the whole-plan edit names the copy it was made from, the per-row edit the revision of the plan it was made against).
    public sealed partial class PompSession
    {
        private const int MaxPlanPhases = 20;
        private const int MaxPlanTasks = 200;
        private const int MaxPlanNameChars = 200;
        private const int MaxPlanContentChars = Pomp.Features.AgentHookStore.MaxTaskChars;
        private const string PlanNoteCommand = "pomp-plan-note";

        private static readonly HashSet<string> PlanStatuses = new HashSet<string>(StringComparer.Ordinal) { "pending", "in_progress", "completed", "abandoned" };

        private async Task HandleAgentPlanAsync(JObject args, Action<UiMessage>? reply = null)
        {
            var requestId = args.GetString("requestId");
            string? error = null;
            try
            {
                var session = args.GetString("sessionId") ?? "";
                var seen = ReadPlan(args["base"], userEdit: false);
                var phases = ReadPlan(args["phases"], userEdit: true);
                var connection = RequirePlanEditable(session);
                var epoch = CurrentEpochToken();

                // Only an exact copy of the plan the page showed may be replaced: the model could have updated it since.
                var state = await ReadEditablePlanAsync(connection, epoch, session).ConfigureAwait(false);
                JArray engine;
                try { engine = PlanJson(ReadPlan(state["todoPhases"] ?? new JArray(), userEdit: false)); }
                catch (ArgumentException) { throw new InvalidOperationException(PompLanguage.Pick("현재 계획에 화면에서 그대로 편집할 수 없는 항목이 있어요.", "The current plan has entries this editor cannot keep intact.")); }
                if (!JToken.DeepEquals(engine, PlanJson(seen)))
                {
                    // The page edited a plan it no longer has: publish the engine's plan now, so the next edit starts from it.
                    if (connection != null) RequestInfoRefresh();
                    throw new InvalidOperationException(PompLanguage.Pick("그 사이 계획이 바뀌었어요.", "The plan changed meanwhile."));
                }

                await SetPlanAsync(session, connection, epoch, PlanJson(phases), PlanRevisionOf(engine)).ConfigureAwait(false);
                if (connection == null) { PostPlanResult(requestId, null, reply); return; }
                _logger.Info("Agent plan edited by the user: " + phases.Count + " phase(s), " + phases.Sum(phase => phase.Tasks.Count) + " task(s).");
                await RefreshAfterPlanSetAsync(connection, epoch).ConfigureAwait(false);
                await TellModelAboutPlanEditAsync(connection, epoch, session, "replaced the whole plan (" + phases.Count + " phase(s), " + phases.Sum(phase => phase.Tasks.Count) + " task(s))").ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested && reply == null)
            {
                return;
            }
            catch (Exception ex)
            {
                error = PlanErrorText(ex);
            }

            PostPlanResult(requestId, error, reply);
        }

        /// <summary>
        /// One change to the whole plan (workspace/agentPlanEdit): the page names the revision of the plan it showed; any other plan
        /// is refused. Then like <see cref="HandleAgentPlanAsync"/>: the engine's plan is read strictly (no count caps here), changed
        /// and set back, and the new state is applied before the answer. While the agent works only a change that leaves the task in
        /// progress alone is taken (<see cref="PlanEdit.SafeWhileWorking"/>): the model names its tasks by their text, and the one it
        /// works on must stay as it knows it.
        /// </summary>
        private async Task HandleAgentPlanEditAsync(JObject args, Action<UiMessage>? reply = null)
        {
            var requestId = args.GetString("requestId");
            string? error = null;
            try
            {
                var session = args.GetString("sessionId") ?? "";
                var edit = PlanEdit.Parse(args);
                var working = PlanEditBlock(session, null, out _) != null;
                var connection = RequirePlanEditable(session, whileWorking: true);
                var epoch = CurrentEpochToken();

                var state = await ReadEditablePlanAsync(connection, epoch, session, idle: false).ConfigureAwait(false);
                working |= PlanStateWorking(state);
                var engine = state["todoPhases"] as JArray ?? new JArray();
                var seen = args.GetString("revision");
                if (PlanRevisionOf(engine) != (string.IsNullOrEmpty(seen) ? null : seen))
                {
                    // The page asked with a plan it no longer has: publish the engine's plan now, so the plan it reads again can be edited.
                    if (connection != null) RequestInfoRefresh();
                    throw new InvalidOperationException(PompLanguage.Pick("그 사이 계획이 바뀌었어요.", "The plan changed meanwhile."));
                }
                List<AgentPlanPhasePayload> phases;
                try { phases = ReadPlan(engine, userEdit: false, capped: false); }
                catch (ArgumentException) { throw new InvalidOperationException(PompLanguage.Pick("현재 계획에 화면에서 그대로 편집할 수 없는 항목이 있어요.", "The current plan has entries this editor cannot keep intact.")); }
                if (working && !edit.SafeWhileWorking(phases))
                    throw new InvalidOperationException(PompLanguage.Pick("에이전트가 작업 중이에요. 진행 중인 작업과 그 단계는 작업이 끝난 뒤 바꿀 수 있어요.", "The agent is working. The task in progress and its phase can be changed when it stops."));
                var change = edit.Describe(phases);
                edit.Apply(phases);
                // The model may update its plan at any moment while it works: the plan is read once more just before it is replaced.
                if (working && connection != null && PlanRevisionOf((await ReadPlanStateAsync(connection, epoch, session, idle: false).ConfigureAwait(false))["todoPhases"]) != PlanRevisionOf(engine))
                {
                    RequestInfoRefresh();
                    throw new InvalidOperationException(PompLanguage.Pick("그 사이 계획이 바뀌었어요.", "The plan changed meanwhile."));
                }

                await SetPlanAsync(session, connection, epoch, PlanJson(phases), PlanRevisionOf(engine), whileWorking: working).ConfigureAwait(false);
                if (connection == null) { PostPlanResult(requestId, null, reply); return; }
                _logger.Info("Agent plan edited by the user" + (working ? " while the agent works" : "") + ": " + edit.Op + ", " + phases.Count + " phase(s), " + phases.Sum(phase => phase.Tasks.Count) + " task(s).");
                await RefreshAfterPlanSetAsync(connection, epoch).ConfigureAwait(false);
                await TellModelAboutPlanEditAsync(connection, epoch, session, change).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested && reply == null)
            {
                return;
            }
            catch (Exception ex)
            {
                error = PlanErrorText(ex);
            }

            PostPlanResult(requestId, error, reply);
        }

        private static string PlanErrorText(Exception ex) =>
            ex is OperationCanceledException ? PompLanguage.Pick("연결이 바뀌어 계획을 저장하지 못했어요.", "The connection changed; the plan was not saved.") : TextUtil.Truncate(ex.Message, 500);

        private void PostPlanResult(string? requestId, string? error, Action<UiMessage>? respond = null)
        {
            var reply = new JObject { ["requestId"] = requestId, ["ok"] = error == null };
            if (error != null) reply["error"] = error;
            if (respond != null) respond(new UiMessage(UiMessageTypes.AgentPlanResult, reply));
            else _ui.Post(UiMessageTypes.AgentPlanResult, reply, UiDelivery.State);
        }

        /// <summary>
        /// Tells the model what the user changed in its plan (the extension's <c>pomp-plan-note</c>, see plan-edits.ts): it remembers the
        /// plan it wrote and would otherwise write it back. The note reaches it with its next tool result, or before its next run.
        /// The edit itself is done; a note that cannot be sent is logged, not reported as a failed edit.
        /// </summary>
        private async Task TellModelAboutPlanEditAsync(OmpConnection connection, CancellationToken epoch, string session, string change)
        {
            try
            {
                await RequireEngineCommandsAsync(connection, epoch, PlanNoteCommand).ConfigureAwait(false);
                var note = Convert.ToBase64String(Encoding.UTF8.GetBytes(new JObject { ["sessionId"] = session, ["change"] = TextUtil.Truncate(change, 3000) }.ToString(Newtonsoft.Json.Formatting.None)));
                // An extension command runs at once, also while the main turn streams; it starts no turn of its own.
                var response = await connection.SendCommandAsync(OmpCommands.Prompt("/" + PlanNoteCommand + " " + note), TimeSpan.FromSeconds(10), epoch).ConfigureAwait(false);
                if (!response.Success) _logger.Warn("The plan edit note was not taken: " + response.Error);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && _disposeCts.IsCancellationRequested)) { _logger.Warn("The plan edit note was not sent: " + ex.Message); }
        }

        /// <summary>The engine's state for a plan edit; refused when it is another conversation and, with <paramref name="idle"/>, while the agent is working.</summary>
        private static async Task<JObject> ReadPlanStateAsync(OmpConnection connection, CancellationToken epoch, string session, bool idle = true)
        {
            var current = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(10), epoch).ConfigureAwait(false);
            if (!current.Success || current.Data is not JObject state) throw new InvalidOperationException(PompLanguage.Pick("현재 워크플로를 읽지 못했어요.", "Could not read the current workflow."));
            if (idle && PlanStateWorking(state)) throw new InvalidOperationException(PompLanguage.Pick("에이전트가 작업 중이에요.", "The agent is working."));
            if (state.GetString("sessionId") != session) throw new InvalidOperationException(PompLanguage.Pick("대화가 바뀌었어요.", "The conversation changed."));
            return state;
        }

        private static bool PlanStateWorking(JObject state) => state.GetBool("isStreaming") == true || state.GetBool("hasPendingAsyncWork") == true || state.GetBool("isSettled") == false;

        // Standalone ACP has no get_state/set_todos. An ACP model selected in a native tab
        // still uses that tab's engine, so switching models never forks the workflow.
        private Task<JObject> ReadEditablePlanAsync(OmpConnection? connection, CancellationToken epoch, string session, bool idle = true)
        {
            if (connection != null) return ReadPlanStateAsync(connection, epoch, session, idle);
            epoch.ThrowIfCancellationRequested();
            lock (_stateLock)
            {
                if (!IsAcp || session != _info.SessionId || _sessionSwitchUncertain) throw new InvalidOperationException(ModeChangedMessage);
                return Task.FromResult(new JObject
                {
                    ["todoPhases"] = _enginePlan?.Raw.DeepClone() ?? new JArray(),
                    ["messageCount"] = _acpTranscript.Count + (_acpRecording == null ? 0 : 1),
                    ["isStreaming"] = _info.IsStreaming || _turns.Count != 0,
                });
            }
        }

        private void ApplyAcpPlanLocked(SessionInfoPayload info, List<AgentPlanPhasePayload> phases, JArray raw)
        {
            var snapshot = _enginePlan = PlanSnapshot.Of(raw, _enginePlan);
            info.PlanRevision = snapshot.Revision;
            info.PlanTaskCount = snapshot.TaskCount;
            info.PlanOpenCount = snapshot.OpenCount;
            info.PlanTruncated = phases.Count > MaxPlanPhases || snapshot.TaskCount > MaxPlanTasks;
            if (info.PlanTruncated)
            {
                var remaining = MaxPlanTasks;
                phases = phases.Take(MaxPlanPhases).TakeWhile(_ => remaining > 0).Select(phase =>
                {
                    var tasks = phase.Tasks.Take(remaining).ToList();
                    remaining -= tasks.Count;
                    return new AgentPlanPhasePayload { Name = phase.Name, Tasks = tasks };
                }).ToList();
            }
            info.TodoPhases = phases;
        }

        /// <summary>set_todos with <paramref name="plan"/>, only while the plan is still editable through <paramref name="connection"/>.</summary>
        private async Task SetPlanAsync(string session, OmpConnection? connection, CancellationToken epoch, JArray plan, string? expectedRevision,
            bool whileWorking = false, bool modelEdit = false)
        {
            // The engine's RPC transport asks for one inbound command within about 1 MiB: a bigger plan is not sent at all.
            var command = OmpCommands.SetTodos(plan);
            if (Pomp.Transport.NdjsonWriter.Encode(command).Length > MaxPromptFrameBytes) throw new InvalidOperationException(PompLanguage.Pick("계획이 너무 커서 저장할 수 없어요.", "The plan is too large to save."));
            RequirePlanEditable(session, connection, whileWorking);
            if (connection == null)
            {
                var phases = ReadPlan(plan, userEdit: false, capped: false);
                SessionInfoPayload info;
                lock (_stateLock)
                {
                    epoch.ThrowIfCancellationRequested();
                    if (!IsAcp || _acpProjection == null || _sessionSwitchUncertain || session != _info.SessionId || _enginePlan?.Revision != expectedRevision)
                        throw new InvalidOperationException(PompLanguage.Pick("그 사이 계획이 바뀌었어요.", "The plan changed meanwhile."));
                    info = _info = CloneInfo(_info);
                    ApplyAcpPlanLocked(info, phases, plan);
                    _acpProjection.ManagedPlan = true;
                }
                PostSessionInfo(info);
                NotifyConversationChanged();
            }
            else
            {
                var response = await connection.SendCommandAsync(command, TimeSpan.FromSeconds(10), epoch).ConfigureAwait(false);
                if (!response.Success) throw new InvalidOperationException(PompLanguage.Pick("계획 변경이 적용되지 않았어요: ", "The plan change was not applied: ") + TextUtil.Truncate(response.Error ?? "", 300));
            }
            if (!modelEdit) _goalRunner.Stop(PompLanguage.Pick("워크플로를 직접 수정해 자동 목표 실행을 중지했어요.", "A manual change to the workflow stopped automatic goal execution."));
        }

        /// <summary>Reads the state after a set_todos (the plan the engine now holds) and applies it.</summary>
        private async Task RefreshAfterPlanSetAsync(OmpConnection connection, CancellationToken epoch)
        {
            (long Streaming, long Mode) revision; lock (_stateLock) revision = SnapshotRevisionLocked;
            var after = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(10), epoch).ConfigureAwait(false);
            // With the revision, an agent_start handled after this reply keeps its streaming state.
            if (after.Success && after.Data is JObject afterState) ApplyState(afterState, revision, currentLocked: () => ReferenceEquals(connection, _epochConnection));
            else RequestInfoRefresh();
        }

        /// <summary>The current connection when the plan may be edited now; otherwise why not.</summary>
        private OmpConnection? RequirePlanEditable(string session, OmpConnection? expected = null, bool whileWorking = false)
        {
            var reason = PlanEditBlock(session, expected, out var connection, whileWorking);
            if (reason != null) throw new InvalidOperationException(reason);
            return connection;
        }

        /// <summary>
        /// Why the plan cannot be edited now, or null (then <paramref name="connection"/> is the one to edit through). With
        /// <paramref name="whileWorking"/> only the conversation and the connection count: the agent's work does not block the edit.
        /// </summary>
        private string? PlanEditBlock(string session, OmpConnection? expected, out OmpConnection? connection, bool whileWorking = false)
        {
            connection = null;
            // Read before the state lock: the hub's lock is never taken inside it.
            if (!whileWorking && _ui.PendingRequestCount > 0) return PompLanguage.Pick("대기 중인 승인이나 질문이 있어요.", "An approval or question is pending.");
            if (!whileWorking && _dispatcher.ActiveCount > 0) return PompLanguage.Pick("도구가 실행 중이에요.", "A tool is running.");
            lock (_stateLock)
            {
                if (string.IsNullOrEmpty(session) || session != _info.SessionId || _sessionSwitchUncertain || _recoveryStatus != "ready")
                    return PompLanguage.Pick("대화가 바뀌었거나 복원 중이에요.", "The conversation changed or is recovering.");
                if (ChatBridgeState != BridgeState.Running || (!IsAcp && _epochConnection == null) ||
                    ((IsAcp || AcpSelected) && _acpClient == null) || (expected != null && !ReferenceEquals(expected, _epochConnection)))
                    return PompLanguage.Pick("POMP가 연결되지 않았어요.", "POMP is not connected.");
                if (!whileWorking && (_turns.Count > 0 || _info.IsStreaming || _info.HasPendingAsyncWork))
                    return PompLanguage.Pick("에이전트가 작업 중이에요.", "The agent is working.");
                if (!whileWorking && _chatQueue.Count > 0 && !_queuePaused)
                    return PompLanguage.Pick("대기열의 메시지가 곧 실행돼요.", "Queued messages are about to run.");
                connection = IsAcp ? null : _epochConnection;
                return null;
            }
        }

        /// <summary>
        /// Strict plan reader: the display bounds and statuses, no control characters, no unknown fields. Without
        /// <paramref name="userEdit"/> the plan is kept exactly (the engine's plan, or the copy the page showed); a user edit also
        /// needs a non-blank name and content and at least one task per phase. Without
        /// <paramref name="capped"/> there is no limit on the number of phases and tasks (the per-row edits).
        /// </summary>
        private static List<AgentPlanPhasePayload> ReadPlan(JToken? token, bool userEdit, bool capped = true)
        {
            if (token is not JArray rows || (capped && rows.Count > MaxPlanPhases)) throw new ArgumentException(PompLanguage.Pick("단계가 너무 많아요.", "Too many phases."));
            var phases = new List<AgentPlanPhasePayload>(); var total = 0;
            foreach (var row in rows)
            {
                if (row is not JObject phase || phase.Properties().Any(p => p.Name != "name" && p.Name != "tasks") || phase["name"]?.Type != JTokenType.String || phase["tasks"] is not JArray tasks)
                    throw new ArgumentException(PompLanguage.Pick("계획 단계 형식이 올바르지 않아요.", "The plan phase is invalid."));
                var name = PlanText((string)phase["name"]!, MaxPlanNameChars, required: userEdit);
                if (tasks.Count == 0 && userEdit) throw new ArgumentException(PompLanguage.Pick("단계가 비어 있어요.", "A phase is empty."));
                var shown = new AgentPlanPhasePayload { Name = name };
                foreach (var item in tasks)
                {
                    if (capped && ++total > MaxPlanTasks) throw new ArgumentException(PompLanguage.Pick("작업이 너무 많아요.", "Too many tasks."));
                    if (item is not JObject task || task.Properties().Any(p => p.Name != "content" && p.Name != "status")
                        || task["content"]?.Type != JTokenType.String || task["status"]?.Type != JTokenType.String)
                        throw new ArgumentException(PompLanguage.Pick("작업 형식이 올바르지 않아요.", "The plan task is invalid."));
                    var status = (string)task["status"]!;
                    if (!PlanStatuses.Contains(status)) throw new ArgumentException(PompLanguage.Pick("알 수 없는 작업 상태예요.", "Unknown task status."));
                    shown.Tasks.Add(new AgentPlanTaskPayload { Content = PlanText((string)task["content"]!, MaxPlanContentChars, required: userEdit), Status = status });
                }

                phases.Add(shown);
            }

            return phases;
        }

        private static string PlanText(string text, int limit, bool required)
        {
            if (text.Length > limit || text.Any(char.IsControl) || (required && text.Trim().Length == 0))
                throw new ArgumentException(PompLanguage.Pick("계획 문구가 올바르지 않아요.", "The plan text is invalid."));
            return text;
        }

        /// <summary>The engine's own shape: each task has content and status.</summary>
        private static JArray PlanJson(IEnumerable<AgentPlanPhasePayload> phases) => new JArray(phases.Select(phase => new JObject
        {
            ["name"] = phase.Name,
            ["tasks"] = new JArray(phase.Tasks.Select(task => new JObject { ["content"] = task.Content, ["status"] = task.Status })),
        }));
    }
}
