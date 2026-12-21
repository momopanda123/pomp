using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Ui;

namespace Pomp.Features
{
    internal sealed partial class ProviderSetup
    {
        // The same bounded native catalog shown to the user. Never resolve a helper alias, ACP
        // preset, remembered chat model or user-supplied model string to authorize disclosure.
        internal bool OffersKnowledgeModel(string provider, string modelId)
        {
            if (!NativeRunning || _engineCredentialsStale()) return false;
            lock (_lock) return !_disposed && _modelsError == null &&
                !(_localServerStatuses != null && _localServerStatuses.TryGetValue(provider, out var status) && status.Status == "offline") &&
                _models?.Any(row => (string?)row["provider"] == provider && (string?)row["id"] == modelId) == true;
        }
    }
}

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        private JObject? KnowledgeBatchState(string root) => string.IsNullOrWhiteSpace(root) ? null :
            _options.KnowledgeBatches.State(new KnowledgeBatchJournal(root, _options.UserHome));

        // Validate the live model and endpoint before committing any knowledge files.
        private (string Provider, string ModelId, string? ThinkingLevel, string? ServerHash) ConfirmKnowledgeModel(JObject args)
        {
            var provider = args.GetString("provider") ?? "";
            var modelId = args.GetString("modelId") ?? "";
            var thinkingLevel = KnowledgeBatchCoordinator.NormalizeThinkingLevel(args.GetString("thinkingLevel"));
            KnowledgeBatchCoordinator.RequireModel(provider, modelId, _settings.LoadOmpExtensions && _providerSetup.OffersKnowledgeModel(provider, modelId));
            string? hash = null;
            if (args["server"] != null)
            {
                if (args["server"] is not JObject server || server.GetString("address") is not string address ||
                    server.GetString("api") is not string api || server.Count != 2)
                    throw new ArgumentException(PompLanguage.Pick("모델 서버를 다시 선택해 주세요.", "Select the model server again."));
                hash = ProviderCredentialStore.ServerHash(address, api);
            }
            KnowledgeBatchJob.RequireServer(_providerCredentials, provider, hash);
            return (provider, modelId, thinkingLevel, hash);
        }

        private void UpdateKnowledgeLibrary(string root, JObject args)
        {
            var approval = CaptureKnowledgeBatchSession(root);
            var model = ConfirmKnowledgeModel(args);
            var planId = args.GetString("planId");
            BeginKnowledgeBatch(root, approval, (_, store) => KnowledgeBatchJob.ForLibrary(root, planId, store, model.Provider, model.ModelId, model.ServerHash, model.ThinkingLevel));
        }

        private void ControlKnowledgeBatch(string root, string jobId, bool retry, JObject args)
        {
            if (!retry)
            {
                _options.KnowledgeBatches.Cancel(NormalizePath(root), jobId);
                return;
            }
            var approval = CaptureKnowledgeBatchSession(root);
            if (args["provider"] == null && args["modelId"] == null)
            {
                BeginKnowledgeBatch(root, approval, (journal, store) => journal.Resume(jobId, store), resume: true);
                return;
            }
            var model = ConfirmKnowledgeModel(args);
            BeginKnowledgeBatch(root, approval, (journal, store) =>
            {
                // First recover any result written by the previous model before its last checkpoint.
                var job = journal.Resume(jobId, store);
                job.Provider = model.Provider;
                job.ModelId = model.ModelId;
                job.ServerHash = model.ServerHash;
                job.ThinkingLevel = model.ThinkingLevel;
                return job;
            });
        }

        private void StopKnowledgeBatch() => _options.KnowledgeBatches.Stop(this);

        private async Task RequireKnowledgeWorkspaceAsync(string root, CancellationToken token)
        {
            var current = await _environment.GetWorkspaceRootAsync(token).WithCancellation(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(current)) current = Path.Combine(_environment.DataDirectory, "workspace");
            if (!string.Equals(NormalizePath(current), NormalizePath(root), StringComparison.OrdinalIgnoreCase) ||
                KnowledgeRoot != root || WorkspaceSwitchBlock() != null || !Directory.Exists(root)) throw new OperationCanceledException();
            RequireWorkspaceTrust(root);
        }

        private readonly record struct KnowledgeBatchSession(string? Id, CancellationToken Epoch, long Revision);

        private KnowledgeBatchSession CaptureKnowledgeBatchSession(string root)
        {
            lock (_stateLock)
            {
                if (KnowledgeRoot != root || IsAcp || Volatile.Read(ref _disposed) != 0 || _sessionSwitchUncertain ||
                    _recoveryStatus != "ready" || WorkspaceSwitchBlock() != null || string.IsNullOrEmpty(_info.SessionId) ||
                    _epoch.IsCancellationRequested || !string.Equals(NormalizePath(_workingDirectory), NormalizePath(root), StringComparison.OrdinalIgnoreCase))
                    return default;
                return new KnowledgeBatchSession(_info.SessionId, _epoch.Token, _inlineSessionRevision);
            }
        }

        private bool KnowledgeBatchSessionCurrent(string root, KnowledgeBatchSession approval) =>
            approval.Id != null && CaptureKnowledgeBatchSession(root) == approval;

        private void RequireKnowledgeBatchSessionReady(string root, KnowledgeBatchSession approval)
        {
            if (!KnowledgeBatchSessionCurrent(root, approval))
                throw new InvalidOperationException(PompLanguage.Pick("대화 연결이 준비된 뒤 다시 시도해 주세요.", "Try again once the conversation is ready."));
        }

        private void BeginKnowledgeBatch(string root, KnowledgeBatchSession approval,
            Func<KnowledgeBatchJournal, KnowledgeStore, KnowledgeBatchJob> prepare, bool resume = false)
        {
            RequireKnowledgeBatchSessionReady(root, approval);
            var journal = new KnowledgeBatchJournal(root, _options.UserHome);
            var store = new KnowledgeStore(_environment.DataDirectory, root, _options.UserHome);

            bool Available(string provider, string modelId) =>
                _settings.LoadOmpExtensions && (resume
                    ? _bridge.State == BridgeState.Running && !EngineCredentialsStale
                    : _providerSetup.OffersKnowledgeModel(provider, modelId)) && KnowledgeBatchSessionCurrent(root, approval);

            // A retry after restart may precede opening any model picker. Verify the authenticated
            // pair against this engine's live catalog without changing the user's setup or chat model.
            var checkCatalog = resume;
            async Task<(string? Provider, string? ModelId, string Text)> Dispatch(string model, string? thinkingLevel, string? serverHash, Action<InlineRequest> load, CancellationToken token)
            {
                var request = new InlineRequest();
                try
                {
                    var reply = await SendInlineAsync("knowledge-batch", request, model, TimeSpan.FromSeconds(70),
                        waitForSlot: true, token, expectedSession: approval.Id, beforeSend: async admitted =>
                        {
                            if (checkCatalog)
                            {
                                var models = await AvailableModelsAsync(admitted).ConfigureAwait(false);
                                if (!models.Contains(model, StringComparer.Ordinal)) throw new OperationCanceledException();
                                checkCatalog = false;
                            }
                            await RequireKnowledgeWorkspaceAsync(root, admitted).ConfigureAwait(false);
                            load(request);
                        }, knowledgeServerHash: serverHash, thinkingLevel: thinkingLevel).ConfigureAwait(false);
                    await RequireKnowledgeWorkspaceAsync(root, token).ConfigureAwait(false);
                    return ((string?)reply?.Model?["provider"], (string?)reply?.Model?["id"], reply?.Text ?? "");
                }
                catch (InlineErrorException ex) when (ex.Code is "invalid-result" or "input-too-large")
                {
                    throw new KnowledgeBatchInputException(ex.Code == "input-too-large" ? "large" : "failed");
                }
            }

            void Publish(bool changed)
            {
                if (KnowledgeRoot != root || Volatile.Read(ref _disposed) != 0 || WorkspaceSwitchBlock() != null ||
                    !string.Equals(NormalizePath(ConversationRoot), journal.Root, StringComparison.OrdinalIgnoreCase)) return;
                if (changed)
                {
                    WriteKnowledgeContext();
                    PublishKnowledgeChanged();
                }
                // The visible page may now belong to a sibling tab. Refresh it even on a pause or stop.
                OnKnowledgeStoreMutated();
                if (_ui.IsReady) _ui.Post(UiMessageTypes.KnowledgeState, KnowledgeView(null), UiDelivery.State);
            }

            _options.KnowledgeBatches.Start(journal, store, this, approval.Epoch, () => prepare(journal, store), _providerCredentials, Available, Dispatch, Publish)
                .Forget(_logger, "knowledge update batch");
        }
    }
}
