using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Features;

namespace Pomp.Hosting
{
    // Shared by the tabs of one conversation host. Only the worker mutates the job; readers get a
    // detached projection, and cancellation is serialized with the final conditional store write.
    internal sealed class KnowledgeBatchCoordinator
    {
        internal delegate Task<(string? Provider, string? ModelId, string Text)> Dispatch(string model, string? thinkingLevel, string? serverHash, Action<InlineRequest> load, CancellationToken token);

        private readonly object gate = new object();
        private string? root;
        private object? owner;
        private JObject? snapshot;
        private CancellationTokenSource? stop;
        private bool cancelled;

        internal JObject? State(KnowledgeBatchJournal journal)
        {
            lock (gate)
                if (string.Equals(root, journal.Root, StringComparison.OrdinalIgnoreCase) && snapshot != null)
                    return (JObject)snapshot.DeepClone();
            return journal.Read()?.View();
        }

        internal void Cancel(string workspace, string jobId)
        {
            lock (gate)
            {
                if (stop == null || !string.Equals(root, workspace, StringComparison.OrdinalIgnoreCase) || (string?)snapshot?["jobId"] != jobId)
                    throw KnowledgeBatchJournal.Stale();
                cancelled = true;
                stop.Cancel();
            }
        }

        internal void Stop(object session)
        {
            lock (gate) if (ReferenceEquals(session, owner)) stop?.Cancel();
        }

        internal void StopWorkspace(string workspace)
        {
            lock (gate) if (string.Equals(workspace, root, StringComparison.OrdinalIgnoreCase)) stop?.Cancel();
        }

        internal static void RequireModel(string provider, string id, bool available)
        {
            if (!available || string.IsNullOrEmpty(provider) || string.IsNullOrEmpty(id) || provider[0] == '@' || id[0] == '@' ||
                provider.Contains('/') || provider.Any(char.IsWhiteSpace) || id.Any(char.IsWhiteSpace) ||
                provider.Length + id.Length + 1 > 200 || AcpCatalog.IsReserved(provider) || AcpCatalog.IsReserved(id))
                throw new InvalidOperationException(PompLanguage.Pick("선택한 모델을 사용할 수 없어요.", "The selected model is unavailable."));
        }

        internal static string? NormalizeThinkingLevel(string? level)
        {
            if (string.IsNullOrWhiteSpace(level)) return null;
            var normalized = level!.Trim().ToLowerInvariant();
            if (normalized is not ("off" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max"))
                throw new ArgumentException(PompLanguage.Pick("추론 수준이 올바르지 않아요.", "The thinking level is invalid."));
            return normalized;
        }

        internal static (string Mode, string AutoRetention, string Formatted) ParseFormatResult(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) throw new KnowledgeBatchInputException("failed");
            var text = raw!.Trim();
            if (text.StartsWith("```", StringComparison.Ordinal))
            {
                var nl = text.IndexOf('\n');
                if (nl >= 0) text = text.Substring(nl + 1);
                var close = text.LastIndexOf("```", StringComparison.Ordinal);
                if (close >= 0) text = text.Substring(0, close);
                text = text.Trim();
            }
            JObject? obj = null;
            try { obj = JToken.Parse(text) as JObject; }
            catch (JsonException)
            {
                var start = text.IndexOf('{');
                var end = text.LastIndexOf('}');
                if (start >= 0 && end > start)
                {
                    try { obj = JToken.Parse(text.Substring(start, end - start + 1)) as JObject; }
                    catch (JsonException) { }
                }
            }
            if (obj == null) throw new KnowledgeBatchInputException("failed");
            var mode = (string?)obj["mode"];
            if (mode is not (KnowledgeStore.ModePinned or KnowledgeStore.ModeAuto or KnowledgeStore.ModeManual))
                throw new KnowledgeBatchInputException("failed");
            var retention = (string?)obj["autoRetention"];
            if (string.IsNullOrEmpty(retention)) retention = KnowledgeStore.AutoRetentionSession;
            else if (retention is not (KnowledgeStore.AutoRetentionSession or KnowledgeStore.AutoRetentionTurn))
                throw new KnowledgeBatchInputException("failed");
            if (mode != KnowledgeStore.ModeAuto) retention = KnowledgeStore.AutoRetentionSession;
            var rawFormatted = obj["formatted"]?.Type == JTokenType.String ? (string?)obj["formatted"]
                : obj["summary"]?.Type == JTokenType.String ? (string?)obj["summary"] : null;
            if (rawFormatted == null || rawFormatted.IndexOf('\0') >= 0)
                throw new KnowledgeBatchInputException("failed");
            var formatted = KnowledgeText.Normalize(rawFormatted);
            if (formatted.Length == 0 || formatted.Length > KnowledgeStore.MaxOptimizedChars)
                throw new KnowledgeBatchInputException("failed");
            return (mode, retention, formatted);
        }

        // Admission and the first checkpoint finish before the command is acknowledged. No provider
        // or inline-slot wait runs on the UI command queue.
        internal Task Start(KnowledgeBatchJournal journal, KnowledgeStore store, object session, CancellationToken epoch,
            Func<KnowledgeBatchJob> prepare, ProviderCredentialStore credentials, Func<string, string, bool> available, Dispatch send, Action<bool> publish)
        {
            lock (gate)
            {
                if (stop != null) throw KnowledgeBatchJournal.Busy();
                var lease = journal.Claim();
                try
                {
                    var job = prepare();
                    bool Ready()
                    {
                        KnowledgeBatchJob.RequireServer(credentials, job.Provider, job.ServerHash);
                        return available(job.Provider, job.ModelId);
                    }
                    RequireModel(job.Provider, job.ModelId, Ready());
                    epoch.ThrowIfCancellationRequested();
                    journal.Save(job);
                    root = journal.Root;
                    owner = session;
                    cancelled = false;
                    snapshot = job.View();
                    stop = CancellationTokenSource.CreateLinkedTokenSource(epoch, CancellationToken.None);
                    var token = stop.Token;
                    return Task.Run(() => RunAsync(job, journal, lease, store, Ready, send, publish, token));
                }
                catch
                {
                    lease.Dispose();
                    throw;
                }
            }
        }

        private async Task RunAsync(KnowledgeBatchJob job, KnowledgeBatchJournal journal, Mutex lease, KnowledgeStore store,
            Func<bool> ready, Dispatch send, Action<bool> publish, CancellationToken token)
        {
            string? error = null;
            var changed = false;
            var model = job.Provider + "/" + job.ModelId;
            try
            {
                foreach (var target in job.Targets)
                {
                    if (target.Outcome != "pending") continue;
                    token.ThrowIfCancellationRequested();
                    lock (gate) snapshot = job.View(target.Name);
                    publish(changed);
                    changed = false;
                    try
                    {
                        var reply = await send(model, job.ThinkingLevel, job.ServerHash, request =>
                        {
                            token.ThrowIfCancellationRequested();
                            target.ReadForSend(store, request);
                            if (!ready()) throw new OperationCanceledException();
                            token.ThrowIfCancellationRequested();
                        }, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        if (reply.Provider != job.Provider || reply.ModelId != job.ModelId)
                            throw new KnowledgeBatchInputException("failed");
                        var (mode, autoRetention, result) = ParseFormatResult(reply.Text);

                        var optimizedAt = target.BeginSave(result, mode, autoRetention);
                        journal.Save(job);
                        if (!ready()) throw new OperationCanceledException();
                        lock (gate)
                        {
                            token.ThrowIfCancellationRequested();
                            // SetOptimized checks the scope, revision AND saved-source hash inside the write lock.
                            changed = store.SetOptimized(target.Id, result, target.Hash, model,
                                expectedScope: target.Scope, expectedRevision: target.Revision, optimizedAt: optimizedAt,
                                mode: mode, autoRetention: autoRetention);
                            target.Outcome = changed ? "done" : "changed";
                            target.SaveHash = null;
                        }
                    }
                    catch (KnowledgeBatchInputException ex) { target.Outcome = ex.Outcome; }
                    journal.Save(job);
                }
                job.Status = "completed";
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or OmpBridgeException or InvalidOperationException)
            {
                lock (gate) job.Status = cancelled ? "cancelled" : "paused";
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                job.Status = "paused";
                error = StorageError();
            }
            finally
            {
                try
                {
                    if (job.Status == "running") job.Status = "paused";
                    try { journal.Save(job); }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or JsonException)
                    {
                        job.Status = "paused";
                        error = StorageError();
                    }
                }
                finally
                {
                    lock (gate)
                    {
                        lease.Dispose();
                        stop!.Dispose();
                        stop = null;
                        owner = null;
                        // Normal terminal state is read from the authenticated checkpoint so a different
                        // window can take over. Surface a failed write without trusting the previous file.
                        snapshot = error == null ? null : job.View(error: error);
                    }
                    publish(changed);
                }
            }
        }

        private static string StorageError() => PompLanguage.Pick("요약 작업을 저장하지 못했어요. 파일을 확인해 주세요.", "Could not save the summary job. Check the files.");
    }
}
