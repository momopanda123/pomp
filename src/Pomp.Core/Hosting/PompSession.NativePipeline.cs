using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.AgentClients;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Json;
using Pomp.Tools;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        private const string PipelineWorkspaceOperation = "pomp_pipeline_workspace";
        private const string PipelineTeamCommand = "pomp-team-pipeline";
        private const string PipelineTaskPrefix = "pomp-pipeline-";
        private bool _pipelineWorkspaceEnabled;

        private static string PipelineUnavailable => PompLanguage.Pick(
            "격리 파이프라인에는 이 POMP와 호환되는 번들 엔진 및 팀 확장이 필요해요.",
            "An isolated pipeline requires this POMP version's compatible bundled engine and team extension.");
        private static string PipelineTaskChanged => PompLanguage.Pick(
            "현재 격리 파이프라인의 작업이 아니거나 이미 처리된 작업이에요.",
            "This task does not belong to the current isolated pipeline or has already been handled.");

        // Set only by ApplyTarget on the explicitly admitted native chat turn. Session identity alone
        // is not sufficient: successive turns can share an engine, team, first member and session.
        private sealed class NativePipeline
        {
            internal readonly TurnState Turn;
            internal readonly OmpConnection Connection;
            internal readonly CancellationToken Epoch;
            internal readonly string Session;
            internal readonly string Root;
            internal readonly string Team, Title;
            internal readonly bool MembersOnly;
            internal readonly string Id = Guid.NewGuid().ToString("N");
            internal readonly (string Name, string? AcpModel)[] Members;
            internal readonly HashSet<string> Calls = new HashSet<string>(StringComparer.Ordinal);
            internal readonly CancellationTokenSource Stop = new CancellationTokenSource();

            // Transitions use the session lock. Busy reserves the tree across host awaits;
            // a native child between open and finish retains the tree until finish or turn end.
            internal AcpWorktree? Worktree;
            internal int Stage;
            internal string? CallId;
            internal bool Busy, WorkerStarted, WorkerSucceeded, Succeeded, Closed, CleanupQueued;
            internal Task? Cancellation;

            internal NativePipeline(TurnState turn, OmpConnection connection, CancellationToken epoch, string session, string root,
                AgentTeam team, (string Name, string? AcpModel)[] members)
            {
                Turn = turn;
                Connection = connection;
                Epoch = epoch;
                Session = session;
                Root = root;
                Team = team.Id;
                Title = team.Title;
                MembersOnly = team.MembersOnly;
                Members = members;
            }

            internal bool OwnsCall(string callId)
            {
                var prefixLength = PipelineTaskPrefix.Length + Id.Length + 1;
                return callId != null && callId.Length == prefixLength + 36 &&
                    callId.StartsWith(PipelineTaskPrefix, StringComparison.Ordinal) &&
                    string.CompareOrdinal(callId, PipelineTaskPrefix.Length, Id, 0, Id.Length) == 0 &&
                    callId[prefixLength - 1] == '-' && Guid.TryParseExact(callId.Substring(prefixLength), "D", out _);
            }
        }

        private string AdmitNativePipeline(TurnState turn, AgentTeam team, IReadOnlyList<string> names, IReadOnlyList<AgentRole> roles)
        {
            var members = names.Select(name => (name, AcpRole(roles.FirstOrDefault(role => role.Name == name && !role.Shadowed && string.IsNullOrEmpty(role.Error)))?.Model)).ToArray();
            lock (_stateLock)
            {
                if (!_pipelineWorkspaceEnabled || _engineInfo?.Verified != true) throw new InvalidOperationException(PipelineUnavailable);
                if (_turns.Count != 1 || !_turns.TryGetValue(turn.PromptId, out var active) || !ReferenceEquals(turn, active) ||
                    turn.StopRequested || _lastChatStop != null || turn.Acp || turn.NativePipeline != null || _epoch.IsCancellationRequested ||
                    turn.Connection is not OmpConnection origin || !ReferenceEquals(origin, _epochConnection) || origin.IsClosed ||
                    _sessionSwitchUncertain || _recoveryStatus != "ready" || string.IsNullOrEmpty(_info.SessionId) || WorkspaceSwitchBlock() != null)
                    throw new InvalidOperationException(PipelineTaskChanged);
                var round = new NativePipeline(turn, origin, _epoch.Token, _info.SessionId!, _workingDirectory, team, members);
                turn.NativePipeline = round;
                return " --pipeline " + round.Id + ":" + string.Join(",", names);
            }
        }

        private bool NativePipelineCurrentLocked(NativePipeline round) =>
            !round.Closed && !round.Turn.StopRequested && !_disposeCts.IsCancellationRequested && !_epoch.IsCancellationRequested &&
            round.Epoch == _epoch.Token && ReferenceEquals(round.Connection, _epochConnection) && !round.Connection.IsClosed &&
            _info.SessionId == round.Session && _workingDirectory == round.Root && round.Turn.Team == round.Team &&
            _bridgeState.State == BridgeState.Running && _recoveryStatus == "ready" && !_sessionSwitchUncertain && WorkspaceSwitchBlock() == null &&
            _turns.Count == 1 && _turns.TryGetValue(round.Turn.PromptId, out var registered) && ReferenceEquals(registered, round.Turn);

        private void RequestNativePipelineStopLocked(NativePipeline round) => round.Cancellation ??= Task.Run(() => Cancel(round.Stop));

        private void CloseNativePipelineLocked(NativePipeline round)
        {
            round.Closed = true;
            RequestNativePipelineStopLocked(round);
            CleanupNativePipelineLocked(round);
        }

        private void CleanupNativePipelineLocked(NativePipeline round)
        {
            if (!round.Closed || round.Busy || round.CleanupQueued) return;
            round.CleanupQueued = true;
            Task.Run(async () =>
            {
                await round.Cancellation!.ConfigureAwait(false);
                round.Stop.Dispose();
                round.Worktree?.Dispose();
            }).Forget(_logger, "pipeline work tree cleanup");
        }

        private async Task<HostToolResult> DispatchNativePipelineAsync(HostToolInvocation invocation, CancellationToken token)
        {
            var args = invocation.Arguments;
            var action = args.GetString("action");
            var success = args["success"]?.Type == JTokenType.Boolean ? (bool?)args["success"] : null;
            if (action != "open" && (action != "finish" || success == null)) return HostToolResult.Error(PipelineTaskChanged);

            NativePipeline round;
            lock (_stateLock)
            {
                var candidate = _turns.Count == 1 ? _turns.Values.First().NativePipeline : null;
                if (candidate == null || !NativePipelineCurrentLocked(candidate) || !ReferenceEquals(invocation.Origin, candidate.Connection) ||
                    args.GetString("sessionId") != candidate.Session || args.GetString("agent") != candidate.Members[candidate.Stage].Name ||
                    !candidate.OwnsCall(invocation.ToolCallId) || token.IsCancellationRequested)
                    return HostToolResult.Error(PipelineTaskChanged);
                round = candidate;
                if (action == "open")
                {
                    if (round.Busy || round.CallId != null || !round.Calls.Add(invocation.ToolCallId)) return HostToolResult.Error(PipelineTaskChanged);
                    round.CallId = invocation.ToolCallId;
                }
                else
                {
                    if (round.CallId != invocation.ToolCallId) return HostToolResult.Error(PipelineTaskChanged);
                    if (success == false)
                    {
                        // A cancelled open may still be allocating. Mark it closed now; release the tree after allocation exits.
                        CloseNativePipelineLocked(round);
                        return HostToolResult.Text("");
                    }
                    if (round.Busy || round.Worktree == null || (round.Members[round.Stage].AcpModel != null && !round.WorkerSucceeded))
                        return HostToolResult.Error(PipelineTaskChanged);
                }
                round.Busy = true;
            }

            string? unpublishedPatch = null;
            var keepOpen = false;
            try
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, round.Stop.Token, round.Epoch);
                var stop = lifetime.Token;
                stop.ThrowIfCancellationRequested();
                ProjectExecutionPolicy.ThrowIfIsolationRequired(round.Root);
                if (action == "open")
                {
                    if (round.Worktree == null)
                    {
                        var tree = await AcpWorktree.CreatePipelineAsync(round.Root, stop).ConfigureAwait(false);
                        lock (_stateLock) round.Worktree = tree;
                    }
                    var workingDirectory = round.Worktree!.WorkingDirectory;
                    lock (_stateLock)
                    {
                        if (!NativePipelineCurrentLocked(round) || stop.IsCancellationRequested) return HostToolResult.Error(PipelineTaskChanged);
                        keepOpen = true;
                        return HostToolResult.Text(workingDirectory);
                    }
                }

                var last = round.Stage + 1 == round.Members.Length;
                var job = round.Team + "-" + round.Turn.PromptId;
                if (last) unpublishedPatch = await round.Worktree!.CapturePatchAsync(job, stop).ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (!NativePipelineCurrentLocked(round) || stop.IsCancellationRequested) return HostToolResult.Error(PipelineTaskChanged);
                    if (last)
                    {
                        // The engine still has to finish its task and acknowledge the prompt.
                        // A stop or disconnect before that point must not publish this patch.
                        if (unpublishedPatch != null)
                            round.Turn.TeamPatch = new PendingTeamPatch(unpublishedPatch, round.Title, job, round.Root, round.Session);
                        unpublishedPatch = null;
                        round.Succeeded = true;
                    }
                    else
                    {
                        round.Stage++;
                        round.CallId = null;
                        round.WorkerStarted = round.WorkerSucceeded = false;
                        keepOpen = true;
                    }
                }
                return HostToolResult.Text("");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return HostToolResult.Error(PipelineTaskChanged);
            }
            catch (InvalidOperationException ex)
            {
                return HostToolResult.Error(ex.Message);
            }
            finally
            {
                lock (_stateLock)
                {
                    round.Busy = false;
                    if (keepOpen) CleanupNativePipelineLocked(round);
                    else CloseNativePipelineLocked(round);
                }
                if (unpublishedPatch != null) DiscardTeamPatch(unpublishedPatch);
            }
        }

        private async Task<HostToolResult> DispatchPipelineAcpWorkerAsync(NativePipeline round, HostToolInvocation invocation,
            AgentRole role, string selector, string? thinking, string task, CancellationToken token)
        {
            AcpWorktree worktree;
            lock (_stateLock)
            {
                if (!NativePipelineCurrentLocked(round) || !ReferenceEquals(invocation.Origin, round.Connection) ||
                    round.CallId == null || round.CallId != invocation.ToolCallId || round.Busy || round.WorkerStarted || round.Worktree == null ||
                    round.Members[round.Stage] != (role.Name, selector) || token.IsCancellationRequested)
                    return HostToolResult.Error(PipelineTaskChanged);
                worktree = round.Worktree;
                round.Busy = round.WorkerStarted = true;
            }
            try
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, round.Stop.Token, round.Epoch);
                ProjectExecutionPolicy.ThrowIfIsolationRequired(round.Root);
                var result = await RunAcpWorkerAsync(round.Root, role, selector.Substring(AcpRolePrefix.Length), thinking, task,
                    progress => invocation.Progress?.Report(progress), lifetime.Token, blockSubagents: round.MembersOnly, workRoot: worktree.WorkingDirectory).ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (!NativePipelineCurrentLocked(round) || lifetime.IsCancellationRequested) return HostToolResult.Error(PipelineTaskChanged);
                    if (string.IsNullOrWhiteSpace(result)) return HostToolResult.Error(PompLanguage.Pick("팀원이 보고를 반환하지 않았어요.", "The team member returned no report."));
                    round.WorkerSucceeded = true;
                }
                return HostToolResult.Text(result);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return HostToolResult.Error(PipelineTaskChanged);
            }
            finally
            {
                lock (_stateLock)
                {
                    round.Busy = false;
                    CleanupNativePipelineLocked(round);
                }
            }
        }
    }
}
