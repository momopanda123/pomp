using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;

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

    internal static void Run(string root)
    {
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
        string Add(string name, string text, string scope = "project") => store.Create(name, null, scope, new KnowledgeStore.PieceInput { Text = text });
        void AddPiece(string id, string text, bool candidate = false) => store.AddPiece(id, Get(id).Revision, new KnowledgeStore.PieceInput { Text = text },
            candidate ? "agent" : "user", candidate ? "candidate" : "saved");
        void Edit(string id, string text)
        {
            var item = Get(id);
            store.UpdatePiece(id, item.Revision, item.Pieces[0].Id, text);
        }
        static string FormatJson(string text, string mode = KnowledgeStore.ModeAuto, string retention = KnowledgeStore.AutoRetentionSession) =>
            new JObject { ["mode"] = mode, ["autoRetention"] = retention, ["formatted"] = text }.ToString(Newtonsoft.Json.Formatting.None);
        static Task<(string? Provider, string? ModelId, string Text)> Reply(string text, string provider = Provider, string model = Model) =>
            Task.FromResult<(string?, string?, string)>((provider, model, text));
        static Task<(string? Provider, string? ModelId, string Text)> Formatted(string text, string mode = KnowledgeStore.ModeAuto, string retention = KnowledgeStore.AutoRetentionSession, string provider = Provider, string model = Model) =>
            Reply(FormatJson(text, mode, retention), provider, model);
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
            return Formatted("fresh summary", KnowledgeStore.ModeAuto, KnowledgeStore.AutoRetentionTurn);
        }

        var first = Add("Never journal this name", "original private text");
        AddPiece(first, "unapproved piece", candidate: true);
        var confirmed = KnowledgeBatchJob.PlanId(workspace, store.List());
        KnowledgeBatchJob Full(string? plan) => KnowledgeBatchJob.ForLibrary(workspace, plan, store, Provider, Model, null);
        var outside = Add("Not part of this migration", "outside consent", "user");
        Refuses(() => Start(() => Full(confirmed), Success), "An addition after confirmation joined the full-library request.");
        var afterAdd = KnowledgeBatchJob.PlanId(workspace, store.List());
        Edit(outside, "replaced with equally private material");
        Refuses(() => Start(() => Full(afterAdd), Success), "A same-count edit after confirmation was disclosed.");
        Refuses(() => Start(() => Full(null), Success), "The library was disclosed without a plan.");
        var accepted = KnowledgeBatchJob.PlanId(workspace, store.List());
        Check(Full(accepted).Targets.Any(t => t.Id == outside && t.Scope == "user" && t.Hash == KnowledgeStore.OriginalHash(Get(outside))),
            "Renewed consent did not include the edited personal source.");
        var changed = store.List();
        changed.Single(k => k.Id == first).Pieces[0].Text = "external edit without a revision bump";
        Refuses(() => Full(KnowledgeBatchJob.PlanId(workspace, changed)), "An unversioned edit was not part of the consent fingerprint.");
        var next = Add("Second", "second private text");
        var pending = store.Create("Only candidates", null, "project", null);
        AddPiece(pending, "unapproved proposal", candidate: true);
        var empty = store.Create("No content", null, "user", null);
        Refuses(() => Start(() => New(pending), Success), "A candidate-only batch should not start.");
        var large = Add("Too big", new string('x', KnowledgeStore.MaxPieceChars));
        AddPiece(large, new string('y', KnowledgeStore.MaxPieceChars));
        AddPiece(large, new string('z', KnowledgeStore.MaxPieceChars));
        store.SetOptimized(first, "existing summary", KnowledgeStore.OriginalHash(Get(first)), "earlier/model", useOptimized: true);
        store.SetOptimized(next, "keep this until success", KnowledgeStore.OriginalHash(Get(next)), "earlier/model");
        Refuses(() => Start(() => KnowledgeBatchJob.Create("@chat", Model, new[] { Get(first) }), Success), "A chat role was accepted as the batch provider.");
        available = false;
        Refuses(() => Start(() => New(first), Success), "A model absent from the native catalog was accepted.");
        available = true;
        Check(!File.Exists(path) && sent.Count == 0, "Rejected models must never start a job.");

        string? seenThinking = null;
        Start(() => New(first, pending, empty, large, next), (spec, thinkingLevel, _, load, token) =>
        {
            seenThinking = thinkingLevel;
            Record(spec, load);
            if (sent.Count == 2) throw new TimeoutException("Sensitive provider diagnostic");
            return Formatted("fresh summary", KnowledgeStore.ModeAuto, KnowledgeStore.AutoRetentionTurn);
        }).GetAwaiter().GetResult();
        var jobId = JobId();
        Check(seenThinking == "high" && (string?)State()["thinkingLevel"] == "high", "Batch job must preserve and dispatch the chosen thinking level.");
        Check(sent.SequenceEqual(new[] { "original private text", "second private text" }), "Sent old summaries, truncated data, candidates or unapproved knowledge.");
        Check((int?)State()["total"] == 4 && journal.Read()!.Targets.All(t => t.Id != pending),
            "An unapproved candidate was counted as an empty saved item.");
        Check((string?)State()["status"] == "paused" && (int?)State()["completed"] == 1 && (int?)State()["skipped"] == 2 &&
            !string.IsNullOrEmpty((string?)State()["error"]), "Disconnect or skipped-source accounting was lost.");
        Check(commits == 1 && Get(first) is { Use: "optimized", Mode: KnowledgeStore.ModeAuto, AutoRetention: KnowledgeStore.AutoRetentionTurn, Optimized.Text: "fresh summary", Optimized.Model: Provider + "/" + Model } &&
            Get(next) is { Use: "original", Optimized.Text: "keep this until success" } && Get(outside).Optimized == null,
            "Partial success changed the use setting, untouched results or a different scope.");

        var record = File.ReadAllText(path);
        foreach (var secret in new[] { "private text", "Never journal", "unapproved", "fresh summary", "provider diagnostic", outside })
            Check(!record.Contains(secret), "A job checkpoint retained knowledge content, diagnostics or an unauthorized item.");
        var copy = Path.Combine(root, "batch-copy");
        Directory.CreateDirectory(ProjectData.LocalFolder(copy));
        File.Copy(path, Path.Combine(ProjectData.LocalFolder(copy), KnowledgeBatchJournal.FileName));
        Check(new KnowledgeBatchJournal(copy, home).Read() == null && new KnowledgeBatchJournal(workspace, copy).Read() == null,
            "An authenticated job was transferable to a different workspace or user store.");
        File.WriteAllText(path, record.Replace(next, outside));
        Refuses(() => Start(() => journal.Resume(jobId, store), Success), "A repository-edited job reauthorized a different target.");
        Check(sent.Count == 2 && coordinator.State(journal) == null, "Untrusted recovery dispatched a request or offered a forged job.");
        File.WriteAllText(path, record);
        var interrupted = journal.Read()!;
        interrupted.Status = "running";
        journal.Save(interrupted);
        coordinator = new KnowledgeBatchCoordinator();
        Check((string?)State()["status"] == "paused" && sent.Count == 2, "Recovery must wait for explicit confirmation.");
        Refuses(() => Start(() => journal.Resume(Guid.NewGuid().ToString("N"), store), Success), "A stale UI job ID could resume a different batch.");
        Start(() => journal.Resume(jobId, store), Success).GetAwaiter().GetResult();
        Check(sent.Count == 3 && sent.Last() == "second private text" && (int?)State()["completed"] == 2 && (int?)State()["skipped"] == 2 &&
            Get(next) is { Use: "original", Optimized.Text: "fresh summary" }, "Retry resent completed/skipped work, or changed the original/summary preference.");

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
                store.Update(moved, item.Revision, item.Name, item.Color, "user", item.Use);
            }
            Record(spec, load);
            Edit(delayed, "edited after send");
            return Formatted("stale reply");
        }).GetAwaiter().GetResult();
        Check(sent.Count == 4 && sent.Last() == "before reply" && Get(delayed).Pieces[0].Text == "edited after send" &&
            Get(delayed).Optimized == null && Get(queued).Optimized == null && Get(moved).Optimized == null && (int?)State()["failed"] == 3,
            "A changed source was sent or a stale result was saved.");
        jobId = JobId();
        Start(() => journal.Resume(jobId, store), Success).GetAwaiter().GetResult();
        Check(sent.Skip(4).SequenceEqual(new[] { "edited while waiting", "edited after send" }) && (int?)State()["failed"] == 1,
            "Retry did not revalidate the edited sources, or followed an ID into a different scope.");

        var before = Get(first);
        foreach (var bad in new[] { (Provider, Model, "  \r\n"), (Provider, Model, "not json"), (Provider, Model, "{\"mode\":\"bogus\",\"formatted\":\"ok\"}"),
            ("substitute", Model, FormatJson("wrong provider")), (Provider, "different", FormatJson("wrong model")),
            (Provider, Model, FormatJson(new string('a', KnowledgeStore.MaxOptimizedChars + 1))) })
        {
            Start(() => New(first), (spec, _, _, load, token) => { Record(spec, load); return Reply(bad.Item3, bad.Item1, bad.Item2); }).GetAwaiter().GetResult();
            Check((int?)State()["failed"] == 1 && Get(first).Revision == before.Revision && Get(first).Optimized?.Text == before.Optimized?.Text,
                "An empty, invalid JSON, overlong or wrong-model result replaced a previous summary.");
        }

        Start(() => New(first), (spec, _, _, load, token) =>
        {
            Record(spec, load);
            store.SetMode(first, before.Revision, KnowledgeStore.ModeManual);
            return Formatted("older than the user's edit", KnowledgeStore.ModePinned);
        }).GetAwaiter().GetResult();
        Check(Get(first) is { Mode: KnowledgeStore.ModeManual, Optimized.Text: "fresh summary" } &&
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
            return (Provider, Model, FormatJson("late after cancellation"));
        });
        try
        {
            Check(started.Task.Wait(TimeSpan.FromSeconds(5)), "The batch did not reach the provider.");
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
            return Formatted("old workspace result");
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
            return Formatted("unapproved");
        }).GetAwaiter().GetResult();
        Check(sent.Count == originalCount && (int?)State()["failed"] == 1 && Get(next).Optimized?.Text == "fresh summary",
            "Content changed between admission and provider dispatch was sent or stored.");

        // A previous summary with the right source/model must not masquerade as this job's write.
        var recoveryId = Add("Recovery", "prior text");
        store.SetOptimized(recoveryId, "unchanged result", KnowledgeStore.OriginalHash(Get(recoveryId)), Provider + "/" + Model);
        var saving = New(recoveryId);
        saving.Targets.Single().BeginSave("unchanged result", KnowledgeStore.ModeAuto, KnowledgeStore.AutoRetentionSession);
        journal.Save(saving);
        store.SetMode(recoveryId, Get(recoveryId).Revision, KnowledgeStore.ModeManual);
        Start(() => journal.Resume(saving.Id, store), Success).GetAwaiter().GetResult();
        Check(sent.Count == originalCount + 1 && Get(recoveryId).Optimized?.Text == "fresh summary",
            "An intervening metadata edit substituted a pre-existing summary for the interrupted save.");
        saving = New(recoveryId);
        saving.Targets.Single().BeginSave("result not written", KnowledgeStore.ModeAuto, KnowledgeStore.AutoRetentionSession);
        journal.Save(saving);
        Edit(recoveryId, "edited during interruption");
        Start(() => journal.Resume(saving.Id, store), Success).GetAwaiter().GetResult();
        Check(sent.Count == originalCount + 2 && sent.Last() == "edited during interruption", "Recovery claimed completion for a stale original.");
        saving = New(recoveryId);
        var target = saving.Targets.Single();
        var stamp = target.BeginSave("committed before crash", KnowledgeStore.ModePinned, KnowledgeStore.AutoRetentionSession);
        journal.Save(saving);
        store.SetOptimized(recoveryId, "committed before crash", target.Hash, Provider + "/" + Model, optimizedAt: stamp, mode: KnowledgeStore.ModePinned, autoRetention: KnowledgeStore.AutoRetentionSession);
        Start(() => journal.Resume(saving.Id, store), Success).GetAwaiter().GetResult();
        Check(sent.Count == originalCount + 2 && (int?)State()["completed"] == 1 && Get(recoveryId).Optimized?.Text == "committed before crash" && Get(recoveryId).Mode == KnowledgeStore.ModePinned,
            "A crash after the actual store commit re-sent the original.");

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
                return Formatted("server-bound result", KnowledgeStore.ModePinned, KnowledgeStore.AutoRetentionSession, local);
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
        Check(attempts == 1 && Get(next).Optimized?.Text == "server-bound result" && Get(next).Mode == KnowledgeStore.ModePinned, "Restoring the approved endpoint did not permit retry.");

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
        var settingsFile = Path.Combine(Directory.CreateDirectory(Path.Combine(workspace, ".omp")).FullName, "settings.json");
        var revoked = false;
        options.KnowledgeBatches.Start(journal, store, owner, default, () => New(visible), credentials, (_, _) => true,
            (spec, _, _, load, token) =>
            {
                load(new InlineRequest());
                File.WriteAllText(settingsFile, "{}");
                profile.Command(viewer, "refresh");
                revoked = token.IsCancellationRequested;
                return Formatted("late response after trust changed");
            }, _ => { }).GetAwaiter().GetResult();
        Check(revoked && viewer.KnowledgeRoot == "" && viewer.ListKnowledge().Count == 0 && !Context().Contains("workspace-specific rule") &&
            Get(visible).Optimized == null && journal.Read()?.Status == "paused", "Revoking trust did not clear context and stop the shared job.");
        File.Delete(settingsFile);
        profile.Command(viewer, "refresh");
        Check(Context().Contains("workspace-specific rule"), "Restoring trust did not restore the conversation's knowledge.");
        Console.WriteLine("PASS: summary consent, server binding, candidate counts, pre-send validation, interruption recovery and workspace trust.");
    }
}
