using System;
using System.Collections.Generic;
using System.IO;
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
    // Shared by a host's conversation tabs only. Closing VS deliberately forgets 'Later'.
    internal sealed class KnowledgeUpdatePrompts
    {
        private readonly HashSet<string> deferred = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, KnowledgeMigrationService.Progress> progress = new Dictionary<string, KnowledgeMigrationService.Progress>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string PlanId, int Completed)> continuation = new(StringComparer.OrdinalIgnoreCase);

        internal void Defer(string id) { lock (deferred) deferred.Add(id); }
        internal void ClearDeferred() { lock (deferred) deferred.Clear(); }
        internal bool IsRunning(string root) { lock (deferred) return progress.ContainsKey(root); }
        internal KnowledgeMigrationService.Progress Begin(string root, string planId, int total)
        {
            lock (deferred)
            {
                if (progress.ContainsKey(root)) throw new InvalidOperationException(PompLanguage.Pick("업데이트 중이에요.", "Update in progress."));
                var prior = continuation.TryGetValue(root, out var previous) && previous.PlanId == planId ? previous.Completed : 0;
                continuation.Remove(root);
                return progress[root] = new KnowledgeMigrationService.Progress(prior, prior + total, 0, 0, null);
            }
        }
        internal void SetProgress(string root, KnowledgeMigrationService.Progress start, KnowledgeMigrationService.Progress files)
        {
            lock (deferred) progress[root] = files with { Completed = start.Completed + files.Completed, Total = start.Total };
        }
        internal void End(string root, string? nextPlanId)
        {
            lock (deferred)
            {
                if (nextPlanId != null) continuation[root] = (nextPlanId, progress[root].Completed);
                progress.Remove(root);
            }
        }
        internal JObject? State(string root, KnowledgeMigrationService.Plan plan)
        {
            lock (deferred)
            {
                progress.TryGetValue(root, out var current);
                return plan.View(plan.Id != null && deferred.Contains(plan.Id), current != null, current);
            }
        }
    }

    public sealed partial class PompSession
    {
        // A trusted workspace can be available before there is an engine, account or conversation id.
        private string _trustedKnowledgeRoot = "";
        internal string KnowledgeRoot => Volatile.Read(ref _trustedKnowledgeRoot);
        private KnowledgeMigrationService Migration(string root) => new KnowledgeMigrationService(_environment.DataDirectory, root, _options.UserHome);

        private void InitializeKnowledge(string root)
        {
            var previous = Interlocked.Exchange(ref _trustedKnowledgeRoot, root);
            if (previous.Length != 0 && previous != root) StopKnowledgeBatch();
            RestoreKnowledgeSelection(root);
            if (_ui.IsReady) _ui.Post(UiMessageTypes.KnowledgeState, KnowledgeView(null), UiDelivery.State);
        }

        private async Task<string> KnowledgeCommandRootAsync(string? requested)
        {
            if (WorkspaceSwitchBlock() is string problem) throw new InvalidOperationException(problem);
            string root;
            lock (_stateLock) root = _managedWorkspace && _recoveryRoot.Length != 0 ? _recoveryRoot : _workingDirectory;
            if (root.Length == 0 || root != KnowledgeRoot)
                root = await ResolveWorkspaceRootAsync(Path.GetFullPath(_environment.DataDirectory), _disposeCts.Token).ConfigureAwait(false);
            if (root.Length == 0 || requested != root || !Directory.Exists(root) || WorkspaceSwitchBlock() != null)
                throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 바뀌었어요.", "The workspace changed."));
            lock (_stateLock)
                if (_managedWorkspace && _recoveryRoot != root) throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 바뀌었어요.", "The workspace changed."));
            RequireKnowledgeTrust(root);
            if (KnowledgeRoot != root) InitializeKnowledge(root);
            return root;
        }

        private void RequireKnowledgeTrust(string root)
        {
            var trust = _workspaceTrust.Evaluate(root, _settings.LoadDiscoveredOmpExtensions);
            if (!trust.Required || trust.Trusted) return;
            PublishTrust(trust);
            throw new InvalidOperationException(PompLanguage.Pick("작업 영역을 먼저 신뢰해 주세요.", "Trust the workspace first."));
        }

        private void RestoreKnowledgeSelection(string root)
        {
            lock (_knowledgeLock)
            {
                if (root.Length == 0 || root != KnowledgeRoot) return;
                try
                {
                    _knowledgeChoice = new KnowledgeSelection(_environment.DataDirectory, root).Get(_knowledgeSession);
                }
                catch (Exception ex)
                {
                    _knowledgeChoice = KnowledgeSelection.Choice.Unavailable;
                    _logger.Warn("Knowledge selection unavailable: " + ex.GetType().Name);
                }
                _knowledgeSelectedKnown = true;
            }
        }

        private void UpdateKnowledgeFiles(string root, JObject args, bool defer, string? requestId = null)
        {
            var service = Migration(root);
            var planId = args.GetString("planId");
            if (string.IsNullOrEmpty(planId) || args.Properties().Any(p => p.Name is not ("action" or "requestId" or "root" or "planId" or "provider" or "modelId" or "thinkingLevel" or "server")))
                throw new ArgumentException(PompLanguage.Pick("업데이트 요청이 올바르지 않아요.", "Invalid update request."));
            if (defer)
            {
                if (_options.KnowledgeUpdates.IsRunning(root))
                    throw new InvalidOperationException(PompLanguage.Pick("업데이트 중에는 닫을 수 없어요.", "Cannot defer while an update is running."));
                if (service.Inspect().Id == planId) _options.KnowledgeUpdates.Defer(planId!);
                return;
            }

            // Pin the approving conversation before inspection or catalog lookup can yield to a switch.
            // A local-only update still works offline, without a conversation or an engine.
            var approval = args["provider"] != null ? CaptureKnowledgeBatchSession(root) : default;
            var plan = service.Inspect();
            if (plan.Id == null || plan.Id != planId)
                throw new InvalidOperationException(PompLanguage.Pick("업데이트 대상이 바뀌었어요. 다시 확인해 주세요.", "The update target changed. Review it again."));

            // Installing credentials invalidates the very catalog that authorized the model.
            // Complete local work first; the remaining plan requires its own live selection.
            var deterministicOnly = plan.UpdateKeysFirst || plan.NeedsModel && plan.FileSteps(true) > 0 &&
                args.GetString("provider") == null && args.GetString("modelId") == null;
            (string Provider, string ModelId, string? ThinkingLevel, string? ServerHash)? model =
                plan.NeedsModel && !deterministicOnly ? ConfirmKnowledgeModel(args) : null;
            if (model.HasValue) RequireKnowledgeBatchSessionReady(root, approval);

            var nextPlanId = deterministicOnly ? service.RemainingModelPlanId(plan) : null;
            var start = _options.KnowledgeUpdates.Begin(root, planId!, plan.TotalSteps(deterministicOnly));
            // Acknowledge the command with running=true before starting the background task so a late ack never clears its error.
            _ui.Post(UiMessageTypes.KnowledgeState, KnowledgeView(requestId), UiDelivery.State);

            Task.Run(() =>
            {
                var appliedCategories = new HashSet<string>(StringComparer.Ordinal);
                string? error = null;
                KnowledgeBatchJob? prepared = null;

                void CheckSession() => RequireKnowledgeBatchSessionReady(root, approval);

                void CheckWorkspace()
                {
                    if (KnowledgeRoot != root || WorkspaceSwitchBlock() != null || _disposeCts.IsCancellationRequested)
                        throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 바뀌었어요.", "The workspace changed."));
                    RequireKnowledgeTrust(root);
                    if (model.HasValue) CheckSession();
                }

                try
                {
                    CheckWorkspace();
                    var journal = new KnowledgeBatchJournal(root, _options.UserHome);
                    using (model.HasValue ? journal.Claim() : null)
                    {
                        service.Migrate(planId!, progress =>
                        {
                            _options.KnowledgeUpdates.SetProgress(root, start, progress);
                            if (_ui.IsReady && KnowledgeRoot == root)
                                _ui.Post(UiMessageTypes.KnowledgeState, KnowledgeView(null), UiDelivery.State);
                        }, deterministicOnly, appliedCategories, items =>
                        {
                            CheckWorkspace();
                            if (model == null || model.Value != ConfirmKnowledgeModel(args)) throw KnowledgeBatchJournal.Stale();
                            var chosen = model.Value;
                            prepared = KnowledgeBatchJob.Create(chosen.Provider, chosen.ModelId, items, chosen.ServerHash, chosen.ThinkingLevel);
                            prepared.FileSteps = start.Completed + plan.FileSteps(false);
                        }, CheckWorkspace, saveCheckpoint: model.HasValue ? () => journal.PauseForPublication(prepared!, CheckSession) : null,
                            checkSession: model.HasValue ? CheckSession : null);
                    }
                    if (prepared != null)
                    {
                        CheckWorkspace();
                        BeginKnowledgeBatch(root, approval, (active, _) =>
                        {
                            if (active.Read()?.Id != prepared.Id) throw KnowledgeBatchJournal.Stale();
                            prepared.Status = "running";
                            return prepared;
                        });
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    _logger.Warn("Startup update failed: " + ex.GetType().Name);
                }
                finally
                {
                    _options.KnowledgeUpdates.End(root, error == null ? nextPlanId : null);
                    if (KnowledgeRoot == root && !_disposeCts.IsCancellationRequested)
                    {
                        RefreshAfterLegacyUpdates(root, appliedCategories);
                        lock (_knowledgeLock) _knowledgeTurnAuto = Array.Empty<string>();
                        RestoreKnowledgeSelection(root);
                        WriteKnowledgeContext();
                        PublishKnowledgeChanged();
                        OnKnowledgeStoreMutated();
                        if (_ui.IsReady)
                            _ui.Post(UiMessageTypes.KnowledgeState, KnowledgeView(null, error), UiDelivery.State);
                    }
                }
            }).Forget(_logger, "startup update");
        }

        private void RefreshAfterLegacyUpdates(string root, ISet<string> appliedCategories)
        {
            if (appliedCategories.Contains("apiKeys"))
            {
                try { _providerSetup.NotifyApiKeysUpgraded(); }
                catch (Exception ex) { _logger.Warn("API key refresh after update failed: " + ex.Message); }
            }
            if (appliedCategories.Contains("skillSwitches"))
            {
                try { RewriteLiveOverlay(); PublishSkills(); PublishTools(); }
                catch (Exception ex) { _logger.Warn("Skill switch refresh after update failed: " + ex.Message); }
            }
            if (appliedCategories.Contains("projectRoles"))
            {
                try
                {
                    new AgentRoster(root, _options.UserHome, _options.UserTeamsDirectory) { AcpWorkers = AcpWorkersEnabled }.SyncEngineAgents();
                    PublishAgentsState();
                }
                catch (Exception ex) { _logger.Warn("Agent roster refresh after update failed: " + ex.Message); }
            }
            if (appliedCategories.Contains("chatTabs") || appliedCategories.Contains("sessions") || appliedCategories.Contains("sessionTitles"))
            {
                try { PublishTabs(); }
                catch (Exception ex) { _logger.Warn("Tabs refresh after update failed: " + ex.Message); }
            }
        }
    }
}
