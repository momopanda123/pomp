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
        private readonly HashSet<string> running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal void Defer(string id) { lock (deferred) deferred.Add(id); }
        internal void Begin(string root)
        {
            lock (deferred)
                if (!running.Add(root)) throw new InvalidOperationException(PompLanguage.Pick("지식 업데이트 중이에요.", "Knowledge update in progress."));
        }
        internal void End(string root) { lock (deferred) running.Remove(root); }
        internal JObject? State(string root, KnowledgeMigrationService.Plan plan)
        {
            lock (deferred) return plan.View(plan.Id != null && deferred.Contains(plan.Id), running.Contains(root));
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
            string? error = null;
            try { Migration(root).PrepareLocal(); }
            catch (Exception ex)
            {
                _logger.Warn("Local knowledge update failed: " + ex.GetType().Name);
                error = PompLanguage.Pick("로컬 지식 설정을 복구해 주세요.", "Check the local knowledge settings.");
            }
            RestoreKnowledgeSelection(root);
            if (_ui.IsReady) _ui.Post(UiMessageTypes.KnowledgeState, KnowledgeView(null, error, persistAnchorMoves: false), UiDelivery.State);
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

        private void UpdateKnowledgeFiles(string root, JObject args, bool defer)
        {
            var service = Migration(root);
            var planId = args.GetString("planId");
            if (string.IsNullOrEmpty(planId) || args.Properties().Any(p => p.Name is not ("action" or "requestId" or "root" or "planId" or "provider" or "modelId" or "thinkingLevel" or "server")))
                throw new ArgumentException(PompLanguage.Pick("업데이트 요청이 올바르지 않아요.", "Invalid knowledge update request."));
            if (defer)
            {
                if (service.Inspect().Id == planId) _options.KnowledgeUpdates.Defer(planId!);
                return;
            }
            var model = ConfirmKnowledgeModel(args);
            IReadOnlyList<KnowledgeStore.Knowledge> published;
            _options.KnowledgeUpdates.Begin(root);
            try
            {
                _ui.Post(UiMessageTypes.KnowledgeState, KnowledgeView(null, persistAnchorMoves: false), UiDelivery.State);
                if (KnowledgeRoot != root || WorkspaceSwitchBlock() != null || _disposeCts.IsCancellationRequested)
                    throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 바뀌었어요.", "The workspace changed."));
                published = service.Migrate(planId!);
            }
            finally
            {
                _options.KnowledgeUpdates.End(root);
                // A different volume may have failed after another file became authoritative. Restore even on a partial commit.
                if (KnowledgeRoot == root)
                {
                    lock (_knowledgeLock) _knowledgeTurnAuto = Array.Empty<string>();
                    RestoreKnowledgeSelection(root);
                    WriteKnowledgeContext();
                    PublishKnowledgeChanged();
                    OnKnowledgeStoreMutated();
                }
            }
            if (published.Any(k => !k.IsCandidate) && KnowledgeRoot == root)
            {
                lock (_knowledgeLock)
                    if (_knowledgeChoice == KnowledgeSelection.Choice.Unavailable)
                        throw new InvalidOperationException(PompLanguage.Pick("대화별 지식 선택을 먼저 복구해 주세요.", "Restore knowledge selections first."));
                BeginKnowledgeBatch(root, (_, _) => KnowledgeBatchJob.Create(model.Provider, model.ModelId, published, model.ServerHash, model.ThinkingLevel));
            }
        }
    }
}
