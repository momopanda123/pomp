using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Ui;

internal static class KnowledgeBatchChecks
{
    private const string Provider = "chosen-provider", Model = "catalog/model-v1";

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Refuses(Action action, string message)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new Exception(message);
    }

    private static void MigrationApproval(string parent)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        foreach (var change in new[] { "session", "revision", "epoch", "readiness", "offline" })
        {
            var root = Directory.CreateDirectory(Path.Combine(parent, "migration-approval-" + change)).FullName;
            var home = Directory.CreateDirectory(root + "-home").FullName;
            var data = root + "-data";
            var profile = new OfflineKnowledgeHost(root, data);
            var options = new PompSessionOptions { UserHome = home, UserTeamsDirectory = Path.Combine(home, "teams") };
            using var session = profile.Session(options);
            profile.Open(session, "approved");
            var directory = Directory.CreateDirectory(Path.Combine(ProjectData.ProjectFolder(root), KnowledgeStorageLayout.FolderName));
            var note = Path.Combine(directory.FullName, "repair.md");
            const string damaged = "---\nmode: invalid-mode\n---\nExisting private knowledge\n";
            File.WriteAllText(note, damaged);
            var offline = change == "offline";
            var order = Path.Combine(Directory.CreateDirectory(ProjectData.LocalFolder(root)).FullName, "knowledge-order.json");
            var id = Guid.NewGuid().ToString("N");
            if (offline) File.WriteAllText(order, new JArray(id).ToString());
            var info = (SessionInfoPayload)typeof(PompSession).GetField("_info", instance)!.GetValue(session)!;
            info.SessionId = offline ? null : "approved";
            var setup = (ProviderSetup)typeof(PompSession).GetField("_providerSetup", instance)!.GetValue(session)!;
            typeof(ProviderSetup).GetField("_models", instance)!.SetValue(setup, new JArray(new JObject { ["provider"] = Provider, ["id"] = Model }));
            var switched = false;
            // Use the live catalog recheck on the background worker, after consent but before publication.
            setup.HasNativeEngine = () =>
            {
                if (!switched && options.KnowledgeUpdates.IsRunning(root))
                {
                    switched = true;
                    switch (change)
                    {
                        case "session": info.SessionId = "different-session-same-root"; break;
                        case "revision": typeof(PompSession).GetMethod("InvalidateInlineSessionLocked", instance)!.Invoke(session, null); break;
                        case "epoch": ((CancellationTokenSource)typeof(PompSession).GetField("_epoch", instance)!.GetValue(session)!).Cancel(); break;
                        case "readiness": typeof(PompSession).GetField("_recoveryStatus", instance)!.SetValue(session, "restoring"); break;
                    }
                }
                return !offline;
            };
            var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.KnowledgeStoreMutated += _ => finished.TrySetResult(true);
            var plan = new KnowledgeMigrationService(data, root, home).Inspect();
            profile.Command(session, "migrate", plan.Id, fields: offline ? null : new JObject { ["provider"] = Provider, ["modelId"] = Model });
            Check(finished.Task.Wait(TimeSpan.FromSeconds(30)) && switched == !offline && File.ReadAllText(note) == damaged &&
                !File.Exists(Path.Combine(ProjectData.LocalFolder(root), KnowledgeBatchJournal.FileName)),
                "Migration crossed an approval boundary or left an unauthorized batch: " + change);
            if (offline)
                Check((string?)JObject.Parse(File.ReadAllText(order))["items"]![0]!["id"] == id,
                    "A deterministic update was blocked by the missing model session.");
        }
    }

    internal static void Run(string root)
    {
        MigrationApproval(root);
        var workspace = Path.Combine(root, "batch");
        var home = Path.Combine(root, "batch-home");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(home);
        var data = Path.Combine(root, "batch-profile");
        var store = new KnowledgeStore(data, workspace, home);
        var credentials = new ProviderCredentialStore(data, NullPompLogger.Instance);
        var journal = new KnowledgeBatchJournal(workspace, home);
        var coordinator = new KnowledgeBatchCoordinator();
        var owner = new object();
        var sent = new List<string>();
        var commits = 0;
        var available = true;
        var path = Path.Combine(ProjectData.LocalFolder(workspace), KnowledgeBatchJournal.FileName);
        Check(coordinator.State(journal) == null && !Directory.Exists(ProjectData.LocalFolder(workspace)), "Inspecting a job must not create workspace data.");
        KnowledgeStore.Knowledge Get(string id) => store.List().Single(k => k.Id == id);
        string Add(string name, string text, string scope = "project") => store.Create(name, null, scope, text);
        void Edit(string id, string text)
        {
            var item = Get(id);
            store.Update(id, item.Revision, item.Name, item.Color, item.Scope, expectedHash: item.RowHash, body: text);
        }
        static string FormatJson(string mode = KnowledgeStore.ModeAuto, string retention = KnowledgeStore.AutoRetentionSession) =>
            new JObject { ["mode"] = mode, ["autoRetention"] = retention }.ToString(Newtonsoft.Json.Formatting.None);
        static Task<(string? Provider, string? ModelId, string Text)> Reply(string text, string provider = Provider, string model = Model) =>
            Task.FromResult<(string?, string?, string)>((provider, model, text));
        static Task<(string? Provider, string? ModelId, string Text)> Formatted(string mode = KnowledgeStore.ModeAuto, string retention = KnowledgeStore.AutoRetentionSession, string provider = Provider) =>
            Reply(FormatJson(mode, retention), provider);
        void Record(string spec, Action<InlineRequest> load)
        {
            Check(spec == Provider + "/" + Model, "The job followed a different model.");
            var request = new InlineRequest();
            load(request);
            Check(request.Prefix.Contains("\"scope\""), "Batch format request must include knowledge metadata in prefix.");
            sent.Add(request.Selection);
        }
        Task Start(Func<KnowledgeBatchJob> prepare, KnowledgeBatchCoordinator.Dispatch dispatch, CancellationToken epoch = default) =>
            coordinator.Start(journal, store, owner, epoch, prepare, credentials, (p, m) => available && p == Provider && m == Model,
                dispatch, written => { if (written) commits++; });
        KnowledgeBatchJob New(params string[] ids) => KnowledgeBatchJob.Create(Provider, Model, ids.Select(Get).ToArray(), thinkingLevel: "high");
        JObject State() => coordinator.State(journal) ?? throw new Exception("Missing job state.");
        string JobId() => (string)State()["jobId"]!;
        Task<(string? Provider, string? ModelId, string Text)> Success(string spec, string? thinkingLevel, string? serverHash, Action<InlineRequest> load, CancellationToken token)
        {
            Record(spec, load);
            return Formatted(KnowledgeStore.ModeAuto, KnowledgeStore.AutoRetentionTurn);
        }

        var first = Add("Never journal this name", "original private text");
        store.Propose(Get(first).Name, "unapproved piece");
        var confirmed = KnowledgeBatchJob.PlanId(workspace, store.List());
        KnowledgeBatchJob Full(string? plan) => KnowledgeBatchJob.ForLibrary(workspace, plan, store, Provider, Model, null);
        var outside = Add("Not part of this migration", "outside consent", "user");
        Refuses(() => Start(() => Full(confirmed), Success), "An addition after confirmation joined the full-library request.");
        var afterAdd = KnowledgeBatchJob.PlanId(workspace, store.List());
        Edit(outside, "replaced with equally private material");
        Refuses(() => Start(() => Full(afterAdd), Success), "A same-count edit after confirmation was disclosed.");
        Refuses(() => Start(() => Full(null), Success), "The library was disclosed without a plan.");
        var accepted = KnowledgeBatchJob.PlanId(workspace, store.List());
        Check(Full(accepted).Targets.Any(t => t.Id == outside && t.Scope == "user" && t.Hash == KnowledgeText.Hash(Get(outside).Body)),
            "Renewed consent did not include the edited personal source.");
        var changed = store.List();
        changed.Single(k => k.Id == first).Body = "external edit without a revision bump";
        Refuses(() => Full(KnowledgeBatchJob.PlanId(workspace, changed)), "An unversioned edit was not part of the consent fingerprint.");
        var next = Add("Second", "second private text");
        var pending = store.Create("Only candidates", null, "project", null);
        store.Propose(Get(pending).Name, "unapproved proposal");
        var empty = store.Create("No content", null, "user", null);
        Refuses(() => Start(() => New(pending), Success), "A candidate-only batch should not start.");
        var nextBefore = Get(next);
        var outsideBefore = Get(outside);
        Refuses(() => Start(() => KnowledgeBatchJob.Create("@chat", Model, new[] { Get(first) }), Success), "A chat role was accepted as the batch provider.");
        available = false;
        Refuses(() => Start(() => New(first), Success), "A model absent from the native catalog was accepted.");
        available = true;
        Check(!File.Exists(path) && sent.Count == 0, "Rejected models must never start a job.");

        string? seenThinking = null;
        Start(() => New(first, pending, empty, next), (spec, thinkingLevel, _, load, token) =>
        {
            seenThinking = thinkingLevel;
            Record(spec, load);
            if (sent.Count == 2) throw new TimeoutException("Sensitive provider diagnostic");
            return Formatted(KnowledgeStore.ModeAuto, KnowledgeStore.AutoRetentionTurn);
        }).GetAwaiter().GetResult();
        var jobId = JobId();
        Check(seenThinking == "high" && (string?)State()["thinkingLevel"] == "high", "Batch job must preserve and dispatch the chosen thinking level.");
        Check(sent.SequenceEqual(new[] { "original private text", "second private text" }), "Sent truncated data, candidates or unapproved knowledge.");
        Check((int?)State()["total"] == 3 && journal.Read()!.Targets.All(t => t.Id != pending),
            "An unapproved candidate was counted as an empty saved item.");
        Check((string?)State()["status"] == "paused" && (int?)State()["completed"] == 1 && (int?)State()["skipped"] == 1 &&
            !string.IsNullOrEmpty((string?)State()["error"]), "Disconnect or skipped-source accounting was lost.");
        Check(commits == 1 && Get(first) is { Mode: KnowledgeStore.ModeAuto, AutoRetention: KnowledgeStore.AutoRetentionTurn } &&
            Get(first).Body == "original private text" && Get(first).Proposals.Any(p => p.Text == "unapproved piece") &&
            Get(next).RowHash == nextBefore.RowHash && Get(outside).RowHash == outsideBefore.RowHash,
            "Partial success changed the material, an unprocessed item or a different scope.");

        var record = File.ReadAllText(path);
        foreach (var secret in new[] { "private text", "Never journal", "unapproved", "provider diagnostic", outside })
            Check(!record.Contains(secret), "A job checkpoint retained knowledge content, diagnostics or an unauthorized item.");
        var copy = Path.Combine(root, "batch-copy");
        Directory.CreateDirectory(ProjectData.LocalFolder(copy));
        File.Copy(path, Path.Combine(ProjectData.LocalFolder(copy), KnowledgeBatchJournal.FileName));
        Check(new KnowledgeBatchJournal(copy, home).Read() == null && new KnowledgeBatchJournal(workspace, copy).Read() == null,
            "An authenticated job was transferable to a different workspace or user store.");
        var forged = record.Replace(next, outside);
        File.WriteAllText(path, forged);
        Refuses(() => Start(() => journal.Resume(jobId, store), Success), "A repository-edited job reauthorized a different target.");
        Refuses(() => Start(() => New(next), Success), "A new run overwrote an unreadable checkpoint.");
        Check(sent.Count == 2 && coordinator.State(journal) == null && File.ReadAllText(path) == forged,
            "Untrusted recovery dispatched a request or modified the forged checkpoint.");
        File.WriteAllText(path, record);
        var interrupted = journal.Read()!;
        interrupted.Status = "running";
        journal.Save(interrupted);
        coordinator = new KnowledgeBatchCoordinator();
        Check((string?)State()["status"] == "paused" && sent.Count == 2, "Recovery must wait for explicit confirmation.");
        Refuses(() => Start(() => journal.Resume(Guid.NewGuid().ToString("N"), store), Success), "A stale UI job ID could resume a different batch.");
        Start(() => journal.Resume(jobId, store), Success).GetAwaiter().GetResult();
        Check(sent.Count == 3 && sent.Last() == "second private text" && (int?)State()["completed"] == 2 && (int?)State()["skipped"] == 1 &&
            (int?)State()["failed"] == 0 && State()["error"] == null &&
            Get(next) is { Mode: KnowledgeStore.ModeAuto, AutoRetention: KnowledgeStore.AutoRetentionTurn } &&
            Get(next).Body == "second private text",
            "Retry resent completed/skipped work, altered the body, raised a false error for empty sources, or lost the new settings.");
        Refuses(() => journal.Resume(jobId, store), "Empty knowledge made a completed job retryable.");

        var queued = Add("Queued", "before inline slot");
        var delayed = Add("Delayed", "before reply");
        var moved = Add("Moved", "same ID other scope");
        var runs = 0;
        Start(() => New(queued, delayed, moved), (spec, _, _, load, token) =>
        {
            runs++;
            if (runs == 1) Edit(queued, "edited while waiting");
            if (runs == 3)
            {
                var item = Get(moved);
                store.Update(moved, item.Revision, item.Name, item.Color, "user");
            }
            Record(spec, load);
            Edit(delayed, "edited after send");
            return Formatted(KnowledgeStore.ModeManual);
        }).GetAwaiter().GetResult();
        Check(sent.Count == 4 && sent.Last() == "before reply" && Get(delayed).Body == "edited after send" &&
            Get(delayed).Mode == KnowledgeStore.ModeAuto && Get(queued).Mode == KnowledgeStore.ModeAuto && Get(moved).Mode == KnowledgeStore.ModeAuto && (int?)State()["failed"] == 3,
            "A changed source was sent or a stale result was saved.");
        jobId = JobId();
        Start(() => journal.Resume(jobId, store), Success).GetAwaiter().GetResult();
        Check(sent.Skip(4).SequenceEqual(new[] { "edited while waiting", "edited after send" }) && (int?)State()["failed"] == 1,
            "Retry did not revalidate the edited sources, or followed an ID into a different scope.");

        var before = Get(first);
        foreach (var bad in new[] { (Provider, Model, "  \r\n"), (Provider, Model, "not json"), (Provider, Model, FormatJson("bogus")),
            (Provider, Model, FormatJson(retention: "unknown")), (Provider, Model, FormatJson("a\0b")),
            (Provider, Model, "prefix " + FormatJson()), (Provider, Model, FormatJson().Replace("}", ",}")),
            (Provider, Model, "{\"mode\":\"pinned\",\"mode\":\"manual\"}"),
            (Provider, Model, "{\"mode\":\"auto\",\"formatted\":\"no retention\"}"),
            (Provider, Model, "{\"mode\":\"auto\",\"autoRetention\":\"turn\",\"formatted\":\"replace body\"}"),
            (Provider, Model, "{\"mode\":\"auto\",\"autoRetention\":\"turn\",\"summary\":\"wrong field\"}"),
            (Provider, Model, "{\"mode\":{},\"autoRetention\":\"turn\"}"),
            ("substitute", Model, FormatJson()), (Provider, "different", FormatJson()),
            (Provider, Model, new string(' ', 1025) + FormatJson()) })
        {
            Start(() => New(first), (spec, _, _, load, token) => { Record(spec, load); return Reply(bad.Item3, bad.Item1, bad.Item2); }).GetAwaiter().GetResult();
            Check((int?)State()["failed"] == 1 && Get(first).RowHash == before.RowHash,
                "An invalid or wrong-model result changed the file.");
        }

        Start(() => New(first), (spec, _, _, load, token) =>
        {
            Record(spec, load);
            store.SetMode(first, before.Revision, KnowledgeStore.ModeManual);
            return Formatted(KnowledgeStore.ModePinned);
        }).GetAwaiter().GetResult();
        Check(Get(first).Mode == KnowledgeStore.ModeManual && Get(first).Body == "original private text" &&
            Get(first).Revision == before.Revision + 1 && (int?)State()["failed"] == 1,
            "A result overwrote an intervening edit that left the source hash unchanged.");
        before = Get(first);

        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = false;
        var active = Start(() => New(first, next), async (spec, _, _, load, token) =>
        {
            Record(spec, load);
            using var signal = token.Register(() => cancelled = true);
            started.SetResult(true);
            await release.Task.ConfigureAwait(false);
            return (Provider, Model, FormatJson());
        });
        try
        {
            Check(started.Task.Wait(TimeSpan.FromSeconds(30)), "The batch did not reach the provider.");
            jobId = JobId();
            var count = sent.Count;
            coordinator.Stop(new object());
            Refuses(() => coordinator.Cancel(workspace, "wrong"), "A stale cancel interrupted the current run.");
            Refuses(() => Start(() => New(next), Success), "A second tab could start a simultaneous batch.");
            Refuses(() => { using var lease = new KnowledgeBatchJournal(workspace, home).Claim(); }, "Another window could claim a running batch.");
            Check(!cancelled, "Closing another tab cancelled the owner.");
            coordinator.Cancel(workspace, jobId);
            Check(cancelled, "Cancelling the job did not reach the provider token.");
            release.SetResult(true);
            active.GetAwaiter().GetResult();
            Check((string?)State()["status"] == "cancelled" && sent.Count == count && Get(first).Revision == before.Revision,
                "The cancelled run stored a delayed result or sent the next item.");
        }
        finally { release.TrySetResult(true); }
        Start(() => journal.Resume(jobId, store), Success).GetAwaiter().GetResult();
        Check((int?)State()["completed"] == 2 && (string?)State()["status"] == "completed", "Cancelled work could not be resumed.");

        using var epoch = new CancellationTokenSource();
        before = Get(first);
        Start(() => New(first), (spec, _, _, load, token) =>
        {
            Record(spec, load);
            epoch.Cancel();
            return Formatted(KnowledgeStore.ModeManual);
        }, epoch.Token).GetAwaiter().GetResult();
        Check((string?)State()["status"] == "paused" && Get(first).Revision == before.Revision, "A reply crossed the workspace epoch.");

        // API-key resolution and token counting may have yielded after the host admitted the RPC.
        var originalCount = sent.Count;
        Start(() => New(next), (spec, _, _, load, token) =>
        {
            var request = new InlineRequest();
            load(request);
            Edit(next, "changed during credential lookup");
            load(request);
            sent.Add(request.Selection);
            return Formatted(KnowledgeStore.ModeManual);
        }).GetAwaiter().GetResult();
        Check(sent.Count == originalCount && (int?)State()["failed"] == 1 && Get(next).Body == "changed during credential lookup",
            "Content changed between admission and provider dispatch was sent or stored.");

        // Even an intervening edit to exactly the requested mode is not the batch's own commit.
        var recoveryId = Add("Recovery", "prior text");
        var saving = New(recoveryId);
        saving.Targets.Single().BeginSave(KnowledgeStore.ModeManual, KnowledgeStore.AutoRetentionSession);
        journal.Save(saving);
        store.SetMode(recoveryId, Get(recoveryId).Revision, KnowledgeStore.ModeManual);
        Start(() => journal.Resume(saving.Id, store), Success).GetAwaiter().GetResult();
        Check(sent.Count == originalCount + 1 && Get(recoveryId).AutoRetention == KnowledgeStore.AutoRetentionTurn,
            "An intervening metadata edit substituted for the interrupted save.");
        saving = New(recoveryId);
        saving.Targets.Single().BeginSave(KnowledgeStore.ModeAuto, KnowledgeStore.AutoRetentionSession);
        journal.Save(saving);
        Edit(recoveryId, "edited during interruption");
        Start(() => journal.Resume(saving.Id, store), Success).GetAwaiter().GetResult();
        Check(sent.Count == originalCount + 2 && sent.Last() == "edited during interruption", "Recovery claimed completion for a stale original.");
        saving = New(recoveryId);
        var target = saving.Targets.Single();
        var stamp = target.BeginSave(KnowledgeStore.ModePinned, KnowledgeStore.AutoRetentionSession);
        journal.Save(saving);
        Check(store.ApplyFormat(recoveryId, target.Hash, target.Scope, target.Revision, target.RowHash,
            KnowledgeStore.ModePinned, KnowledgeStore.AutoRetentionSession, stamp), "The authorized update did not commit.");
        Start(() => journal.Resume(saving.Id, store), Success).GetAwaiter().GetResult();
        Check(sent.Count == originalCount + 2 && (int?)State()["completed"] == 1 && Get(recoveryId).Body == "edited during interruption" && Get(recoveryId).Mode == KnowledgeStore.ModePinned,
            "A crash after the actual store commit re-sent the original.");

        // A previously skipped item must be recoverable without adding any new targets.
        var original = new string('x', 4000) + "\U00020000" + new string('a', 3998) + "\n\n" + new string('y', 8000) + "\n\n" + new string('z', 8000);
        var large = Add("Long reference", original);
        store.Propose(Get(large).Name, "pending private note");
        var prior = Get(large);
        var skipped = New(large, empty);
        skipped.Targets.Single(t => t.Id == large).Outcome = "large";
        skipped.Status = "completed";
        journal.Save(skipped);
        Check((int?)State()["failed"] == 1 && (int?)State()["large"] == 1 && (int?)State()["skipped"] == 1, "A past input limit was still counted as a permanent skip or missed the large count.");
        KnowledgeBatchJob RetryLarge() => journal.Resume(skipped.Id, store);
        var parts = 0;
        Start(RetryLarge, (spec, _, _, load, token) =>
        {
            Record(spec, load);
            return ++parts == 1 ? Formatted(KnowledgeStore.ModePinned) : Reply("{");
        }).GetAwaiter().GetResult();
        Check(parts == 2 && (int?)State()["failed"] == 1 && Get(large).RowHash == prior.RowHash &&
            Get(large).Body == original && !File.ReadAllText(path).Contains("pending private note"),
            "A malformed later segment committed or checkpointed partial output.");

        parts = 0;
        Start(RetryLarge, (spec, _, _, load, token) =>
        {
            Record(spec, load);
            if (++parts == 2) throw new TimeoutException("sensitive diagnostic");
            return Formatted(KnowledgeStore.ModePinned);
        }).GetAwaiter().GetResult();
        Check(parts == 2 && (string?)State()["status"] == "paused" && Get(large).Revision == prior.Revision,
            "An interrupted segment changed the previous result or made the job non-resumable.");

        // A direct Markdown metadata edit need not bump the revision or alter the saved source.
        var newColor = prior.Color == "#102030" ? "#112233" : "#102030";
        parts = 0;
        Start(RetryLarge, (spec, _, _, load, token) =>
        {
            Record(spec, load);
            parts++;
            File.WriteAllText(prior.File, File.ReadAllText(prior.File).Replace(prior.Color, newColor));
            return Formatted(KnowledgeStore.ModePinned);
        }).GetAwaiter().GetResult();
        Check(parts == 1 && journal.Read()!.Targets.Single(t => t.Id == large).Outcome == "changed" &&
            Get(large).Revision == prior.Revision && Get(large).Color == newColor && Get(large).Body == original,
            "A later segment was disclosed after the approved file changed.");

        var selections = new List<string>();
        var rejected = false;
        Start(RetryLarge, (spec, thinkingLevel, _, load, token) =>
        {
            var request = new InlineRequest();
            load(request);
            var selection = request.Selection;
            load(request);
            Check(spec == Provider + "/" + Model && thinkingLevel == "high" && request.Selection == selection &&
                selection.Length is > 0 and <= 24000 && !char.IsLowSurrogate(selection[0]) && !char.IsHighSurrogate(selection[selection.Length - 1]),
                "A segment changed at disclosure, split a Unicode character or lost its model settings.");
            if (!rejected)
            {
                rejected = true;
                throw new KnowledgeBatchInputException("large");
            }
            selections.Add(selection);
            return selections.Count == 1 ? Formatted(KnowledgeStore.ModeAuto, KnowledgeStore.AutoRetentionTurn)
                : Formatted(KnowledgeStore.ModePinned);
        }).GetAwaiter().GetResult();
        var applied = Get(large);
        Check(selections.Count > 1 && string.Concat(selections) == original && applied.Body == original &&
            applied.Proposals.Any(p => p.Text == "pending private note") &&
            applied is { Mode: KnowledgeStore.ModeAuto, AutoRetention: KnowledgeStore.AutoRetentionTurn } &&
            applied.Revision == prior.Revision + 1 && (int?)State()["completed"] == 1 && (int?)State()["skipped"] == 1,
            "Chunking changed, duplicated or disclosed data, lost settings or committed more than once.");

        // A new job must process large input too, with a final row guard after the last disclosure.
        var remaining = original.Length;
        Start(() => New(large), (spec, _, _, load, token) =>
        {
            Record(spec, load);
            remaining -= sent.Last().Length;
            if (remaining == 0) File.WriteAllText(applied.File, File.ReadAllText(applied.File).Replace(newColor, prior.Color));
            return Formatted(KnowledgeStore.ModeManual);
        }).GetAwaiter().GetResult();
        Check(remaining == 0 && (int?)State()["failed"] == 1 && Get(large).Color == prior.Color &&
            Get(large).Mode == applied.Mode && Get(large).Body == original,
            "A fresh job skipped a large source or replaced a direct edit made while its last segment was in flight.");

        const string address = "http://127.0.0.1:10021/v1";
        var local = credentials.SaveLocalServer(null, "My server", address + "/", null);
        var binding = ProviderCredentialStore.ServerHash(address, "openai-completions");
        var paused = KnowledgeBatchJob.Create(local, Model, new[] { Get(next) }, binding, "low");
        journal.Save(paused);
        Check(!File.ReadAllText(path).Contains(address), "The endpoint was written to a workspace file.");
        var attempts = 0;
        Task ResumeLocal() => coordinator.Start(journal, store, owner, default, () => journal.Resume(paused.Id, store), credentials,
            (p, m) => p == local && m == Model, (spec, thinkingLevel, hash, load, token) =>
            {
                Check(spec == local + "/" + Model && hash == binding && thinkingLevel == "low", "The authenticated endpoint or thinking level was lost before dispatch.");
                load(new InlineRequest());
                attempts++;
                return Formatted(KnowledgeStore.ModePinned, provider: local);
            }, _ => { });
        credentials.SaveLocalServer(local, "My server", "https://different.invalid/v1", null);
        Refuses(() => ResumeLocal(), "The retry accepted a different server with the same provider/model.");
        credentials.SaveLocalServer(local, "My server", address, null, "openai-responses");
        Refuses(() => ResumeLocal(), "The retry accepted a different API at the same address.");
        credentials.RemoveLocalServer(local);
        Refuses(() => ResumeLocal(), "The retry fell back to a different provider after server removal.");
        Check(attempts == 0 && journal.Read()?.Id == paused.Id, "A refused retry contacted a model or discarded recoverable work.");
        credentials.SaveLocalServer(null, "My server", address, null);
        ResumeLocal().GetAwaiter().GetResult();
        Check(attempts == 1 && Get(next).Mode == KnowledgeStore.ModePinned && Get(next).Body == "changed during credential lookup", "Restoring the approved endpoint did not permit retry.");

        // The trust prompt can be triggered by a different tab from the one that owns the job.
        var profile = new OfflineKnowledgeHost(workspace, data);
        var options = new PompSessionOptions { UserHome = home, UserTeamsDirectory = Path.Combine(home, "teams") };
        using var viewer = profile.Session(options);
        var engine = profile.Open(viewer, "trust");
        var visible = Add("Pinned while trusted", "workspace-specific rule");
        store.SetMode(visible, Get(visible).Revision, KnowledgeStore.ModePinned);
        viewer.RefreshSharedKnowledge();
        string Context() => File.ReadAllText(Path.Combine(engine, PompSession.SessionKnowledgeFileName));
        Check(Context().Contains("workspace-specific rule"), "Trusted context was not materialized.");
        var row = Get(visible);
        var edit = new JObject
        {
            ["id"] = visible, ["revision"] = row.Revision, ["expectedHash"] = row.RowHash,
            ["knowledge"] = new JObject
            {
                ["name"] = row.Name, ["color"] = row.Color, ["scope"] = row.Scope, ["mode"] = row.Mode,
                ["body"] = "edited project rule",
            },
        };
        var reply = profile.KnowledgeCommand(viewer, "update", edit);
        Check(reply["error"] == null && Get(visible).Body == "edited project rule" &&
            (string?)reply["items"]!.Single(k => (string?)k["id"] == visible)["body"] == "edited project rule" &&
            Context().Contains("edited project rule") && !Context().Contains("workspace-specific rule"),
            "The edit dialog did not update the saved body and the conversation together.");
        var saved = Get(visible);
        Check(profile.KnowledgeCommand(viewer, "update", edit)["error"] != null && Get(visible).RowHash == saved.RowHash,
            "An outdated dialog overwrote a more recent save.");
        var settingsFile = Path.Combine(Directory.CreateDirectory(Path.Combine(workspace, ".omp")).FullName, "settings.json");
        var revoked = false;
        options.KnowledgeBatches.Start(journal, store, owner, default, () => New(visible), credentials, (_, _) => true,
            (spec, _, _, load, token) =>
            {
                load(new InlineRequest());
                File.WriteAllText(settingsFile, "{}");
                profile.Command(viewer, "refresh");
                revoked = token.IsCancellationRequested;
                return Formatted(KnowledgeStore.ModeManual);
            }, _ => { }).GetAwaiter().GetResult();
        Check(revoked && viewer.KnowledgeRoot == "" && viewer.ListKnowledge().Count == 0 && !Context().Contains("edited project rule") &&
            Get(visible).RowHash == saved.RowHash && journal.Read()?.Status == "paused", "Revoking trust did not clear context and stop the shared job.");
        File.Delete(settingsFile);
        profile.Command(viewer, "refresh");
        Check(Context().Contains("edited project rule"), "Restoring trust did not restore the conversation's knowledge.");
        // Only a newly confirmed full-library update can supersede a broken record.
        var invalidRecord = Encoding.UTF8.GetBytes("broken checkpoint");
        File.WriteAllBytes(path, invalidRecord);
        var freshPlan = KnowledgeBatchJob.PlanId(workspace, store.List());
        var countBefore = sent.Count;
        Refuses(() => Start(() => Full(confirmed), Success), "A stale library plan replaced a broken checkpoint.");
        Check(sent.Count == countBefore && File.ReadAllBytes(path).SequenceEqual(invalidRecord), "An unconfirmed plan changed the checkpoint.");
        Start(() => Full(freshPlan), Success).GetAwaiter().GetResult();
        var preserved = Path.Combine(ProjectData.LocalFolder(workspace), "knowledge-backups", ToolResourceFiles.Hash(invalidRecord) + ".bak");
        Check(sent.Count > countBefore && File.ReadAllBytes(preserved).SequenceEqual(invalidRecord) &&
            journal.Read() is { Status: "completed", ConfirmedLibrary: false } && (int?)State()["failed"] == 0,
            "A confirmed library update was blocked by an unrelated checkpoint or persisted authority to replace another one.");
        Console.WriteLine("PASS: knowledge edits and updates, server binding, candidate counts, pre-send validation, interruption recovery and workspace trust.");
    }
}
