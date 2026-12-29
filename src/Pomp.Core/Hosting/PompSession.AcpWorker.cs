using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.AgentClients;
using Pomp.Bridge;
using Pomp.Features;
using Pomp.Internal;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        // A delegation owns a fresh CLI session, its MCP capability and its approvals. It never borrows
        // the conversation's ACP connection, turn or model, even when several jobs run side by side.
        private async Task<string> RunAcpWorkerAsync(string root, AgentRole? role, string modelId, string? thinking,
            string body, Action<string>? progress, CancellationToken token, bool blockSubagents = false, string? workRoot = null, bool exactThinking = false,
            WorkerStream? stream = null, bool readOnly = false)
        {
            token.ThrowIfCancellationRequested();

            string? session;
            CancellationToken epoch, signedIn;
            lock (_stateLock)
            {
                session = _info.SessionId;
                epoch = _epoch.Token;
                signedIn = _acpSignedIn.Token;
                if (!string.Equals(NormalizePath(root), NormalizePath(_workingDirectory), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 바뀌었어요.", "The workspace changed."));
                root = _workingDirectory;
            }
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, epoch, signedIn, _disposeCts.Token);
            var stop = lifetime.Token;
            bool Current()
            {
                lock (_stateLock)
                    return !stop.IsCancellationRequested && _epoch.Token == epoch && _acpSignedIn.Token == signedIn && !string.IsNullOrEmpty(session) &&
                        _info.SessionId == session && _workingDirectory == root && _bridgeState.State == BridgeState.Running &&
                        _recoveryStatus == "ready" && !_sessionSwitchUncertain && WorkspaceSwitchBlock() == null;
            }
            void RequireCurrent()
            {
                if (!Current()) throw new OperationCanceledException(stop);
                RequireAcpWorkspace(root);
                if (!readOnly) RefuseInReviewOnlyWorkspace();
            }

            RequireCurrent();
            // A delegated session uses the pinned rules this conversation keeps, not the main turn's automatic choices.
            var workerRules = AcpRules(session!, automatic: false);
            var workerControls = workerRules.Length == 0 ? AcpNoDesktop : AcpNoDesktop + "\n" + workerRules;
            var knowledge = WorkerKnowledge(session, out var defaults);
            if (defaults.Length != 0) workerControls += "\n" + defaults;
            if (workRoot != null)
                workerControls += "\nUse native file tools only in your isolated working directory. Visual Studio tools refer to the original solution and are unavailable.";
            var content = AcpContent(role == null
                ? AcpEnvelope("worker", workerControls) + body
                : AcpRolePrompt(role, body, workerControls, knowledge: knowledge));
            var prompting = false;
            var runRoot = workRoot ?? root;
            var rolePolicy = AcpToolPolicy.FromRole(role);
            // tools/list is available during setup. Only session/prompt can actually invoke the VS tools.
            using var client = new AcpClient(_options.AcpLauncher ?? _processLauncher, _logger, _options.AntigravityCliLocator);
            using var mcp = new AcpMcpServer(_registry, _dispatcher, _logger,
                _ => Current(),
                () => Volatile.Read(ref prompting) && Current() ? stop : new CancellationToken(true),
                onToolCall: (name, toolCallId) => { if (name == "report_review_findings") _codeReview?.NoteReporter(toolCallId, role?.Name ?? CurrentReviewReporter()); },
                approvals: (root, () => AcpApprovalMode(client)), roots: ToolRoots(workRoot),
                blockSubagents: blockSubagents ? () => true : null,
                toolPolicy: () => rolePolicy,
                readOnlyRun: () => readOnly || AutomationApprovalBlock() != null,
                disabledTools: AcpDisabledToolsSnapshot);
            await client.OpenAsync(runRoot, null, false, mcp, stop, extraMcpServers: workRoot != null || rolePolicy.IsReadOnly || readOnly || AutomationApprovalBlock() != null ? null : AcpExternalMcpServers).ConfigureAwait(false);
            if (AcpCatalog.IsOrchestratorPreset(modelId)) modelId = "default";
            if (modelId == "default" && AcpCatalog.IsOrchestratorPreset(client.Model.Id))
                modelId = client.Models.OfType<JObject>().Select(m => m.GetString("id")).FirstOrDefault(id => !string.IsNullOrEmpty(id) && id != "default") ?? "default";
            if (modelId != "default" && client.Model.Id != modelId)
                await client.SetModelAsync(modelId, stop).ConfigureAwait(false);
            var level = thinking ?? (AgentRoster.IsAcpWorkerModel(role?.Model) ? role!.ThinkingLevel : null);
            var selectLevel = !string.IsNullOrEmpty(level) && level is not ("inherit" or "default" or "auto");
            // A role or an automatic row does not know its model's efforts. Only an explicit choice must be applied as is.
            if (selectLevel && !exactThinking)
            {
                level = FitAcpEffort(level!, client.ThinkingLevels);
                selectLevel = level != null;
            }
            if (selectLevel && !string.Equals(client.Thinking, level, StringComparison.OrdinalIgnoreCase))
                await client.SetThinkingAsync(level!, stop).ConfigureAwait(false);
            if ((modelId != "default" && client.Model.Id != modelId) ||
                (selectLevel && !string.Equals(client.Thinking, level, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(PompLanguage.Pick("Antigravity가 요청한 모델이나 사고 수준을 적용하지 않았어요.",
                    "Antigravity did not apply the requested model or thinking level."));

            RequireCurrent();
            var projection = new AcpProjection(this, client, false, isolatedWorker: workRoot != null);
            var model = string.IsNullOrEmpty(client.Model.Id) ? modelId : client.Model.Id;
            var worker = role == null ? model : role.Name + " (" + model + ")";
            client.Permission = (args, request) => projection.RequestPermissionAsync(args, request, stop, Current, worker, mcp.EditGate!);
            client.Update += update =>
            {
                if (Volatile.Read(ref prompting) && Current()) projection.WorkerUpdate(update, progress, stop, stream);
            };
            Volatile.Write(ref prompting, true);
            try
            {
                var result = await client.PromptAsync(content, stop).ConfigureAwait(false);
                if ((AcpUsage.TurnTokens(result) ?? AcpUsage.Output(result)) is long total) stream?.OnTokens(reportedTotal: total, forcePublish: true);
                if (!Current()) throw new OperationCanceledException(stop);
                var reason = result.GetString("stopReason");
                if (reason == "cancelled") throw new OperationCanceledException(stop);
                if (reason != "end_turn") throw new InvalidOperationException(PompLanguage.Pick("Antigravity가 작업을 완료하지 못했어요.",
                    "Antigravity stopped before completing the task."));
                return projection.WorkerReply();
            }
            finally
            {
                Volatile.Write(ref prompting, false);
                projection.ReleaseEdits();
                Cancel(lifetime);
            }
        }
    }
}
