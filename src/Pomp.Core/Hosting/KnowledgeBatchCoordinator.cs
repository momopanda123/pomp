using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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

        // Json.NET accepts comments, bare keys, single quotes and trailing commas. Restrict the
        // wire grammar to exactly two JSON string pairs before decoding their names and values.
        private const string Space = @"[ \t\r\n]*";
        private const string Quoted = @"""(?>[^""\\\x00-\x1F]+|\\(?:[""\\/bfnrt]|u[0-9a-fA-F]{4}))*""";
        private const string Pair = Space + Quoted + Space + ":" + Space + Quoted + Space;
        private static readonly Regex FormatObject = new Regex(@"\A" + Space + @"\{" + Pair + "," + Pair + @"\}" + Space + @"\z");

        private static (string Mode, string AutoRetention) ParseFormatResult(string? raw)
        {
            if (raw == null || raw.Length > 1024 || !FormatObject.IsMatch(raw)) throw new KnowledgeBatchInputException("failed");
            using var reader = new JsonTextReader(new StringReader(raw)) { DateParseHandling = DateParseHandling.None };
            JObject obj;
            try { obj = JObject.Load(reader); }
            catch (JsonException) { throw new KnowledgeBatchInputException("failed"); }
            var mode = (string?)obj["mode"];
            var retention = (string?)obj["autoRetention"];
            if (mode is not (KnowledgeStore.ModePinned or KnowledgeStore.ModeAuto or KnowledgeStore.ModeManual) ||
                retention is not (KnowledgeStore.AutoRetentionSession or KnowledgeStore.AutoRetentionTurn))
                throw new KnowledgeBatchInputException("failed");
            return (mode, mode == KnowledgeStore.ModeAuto ? retention : KnowledgeStore.AutoRetentionSession);
        }

        private static async Task<(string Mode, string AutoRetention)> FormatAsync(
            KnowledgeBatchJob job, KnowledgeBatchJob.Target target, string model, KnowledgeStore store,
            Func<bool> ready, Dispatch send, CancellationToken token)
        {
            // Allow room for JSON escaping and base64 under the inline command's byte limit.
            var limit = 12000;
            var offset = 0;
            var mode = KnowledgeStore.ModePinned;
            var retention = KnowledgeStore.AutoRetentionSession;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var count = 0;
                (string? Provider, string? ModelId, string Text) reply;
                try
                {
                    reply = await send(model, job.ThinkingLevel, job.ServerHash, request =>
                    {
                        token.ThrowIfCancellationRequested();
                        // The host calls this both at admission and before granting disclosure.
                        // Never advance the cursor until a validated reply arrives.
                        target.ReadForSend(store, request, offset, limit);
                        count = request.Selection.Length;
                        if (!ready()) throw new OperationCanceledException();
                        token.ThrowIfCancellationRequested();
                    }, token).ConfigureAwait(false);
                }
                catch (KnowledgeBatchInputException ex) when (ex.Outcome == "large" && count > 256)
                {
                    // A smaller context or an unusually expensive encoding. Retry only the unsent
                    // range, never a previously completed segment or a different model.
                    limit = Math.Max(256, count / 2);
                    continue;
                }
                token.ThrowIfCancellationRequested();
                if (count == 0 || reply.Provider != job.Provider || reply.ModelId != job.ModelId)
                    throw new KnowledgeBatchInputException("failed");
                var part = ParseFormatResult(reply.Text);
                offset += count;

                // A narrow recommendation must not be broadened by another segment: manual
                // wins over auto, auto over pinned, and turn over session for auto knowledge.
                if (part.Mode == KnowledgeStore.ModeManual || mode == KnowledgeStore.ModePinned) mode = part.Mode;
                if (part.AutoRetention == KnowledgeStore.AutoRetentionTurn) retention = part.AutoRetention;
                if (offset == target.SourceLength)
                    return (mode, mode == KnowledgeStore.ModeAuto ? retention : KnowledgeStore.AutoRetentionSession);
            }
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
                    journal.SaveInitial(job);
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
                        var (mode, autoRetention) = await FormatAsync(job, target, model, store, ready, send, token).ConfigureAwait(false);

                        var updatedAt = target.BeginSave(mode, autoRetention);
                        journal.Save(job);
                        if (!ready()) throw new OperationCanceledException();
                        lock (gate)
                        {
                            token.ThrowIfCancellationRequested();
                            // Bind the active result and its mode to the exact approved row under the write lock.
                            changed = store.ApplyFormat(target.Id, target.Hash, target.Scope, target.Revision,
                                target.RowHash, mode, autoRetention, updatedAt);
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

        private static string StorageError() => PompLanguage.Pick("업데이트 진행 상황을 저장하지 못했어요. 파일을 확인해 주세요.", "Could not save update progress. Check the files.");
    }
}
