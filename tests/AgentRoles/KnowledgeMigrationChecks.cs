using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.AgentClients;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Tools;
using Pomp.Ui;

internal static class KnowledgeMigrationChecks
{
    private static void Check(bool value, string why)
    {
        if (!value) throw new InvalidOperationException(why);
    }

    private static void Refuses(Action action, string why)
    {
        try { action(); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or NotSupportedException) { return; }
        throw new InvalidOperationException(why);
    }

    private sealed class Files
    {
        internal readonly string Root, Data, Home, Project, User, Local;
        internal Files(string parent, string label)
        {
            Root = Path.Combine(parent, label);
            Data = Root + "-data";
            Home = Root + "-home";
            Project = Directory.CreateDirectory(ProjectData.ProjectFolder(Root)).FullName;
            User = Directory.CreateDirectory(ProjectData.ProjectFolder(Home)).FullName;
            Local = ProjectData.LocalFolder(Root);
        }
        internal KnowledgeStore Store => new KnowledgeStore(Data, Root, Home);
        internal KnowledgeMigrationService Service => new KnowledgeMigrationService(Data, Root, Home);
        internal KnowledgeSelection Selection => new KnowledgeSelection(Data, Root);
        internal string Current(string scope) => Path.Combine(scope == "project" ? Project : User, "knowledge.json");
        internal string CurrentDir(string scope) => Path.Combine(scope == "project" ? Project : User, KnowledgeStorageLayout.FolderName);
        internal string Backup(string scope) => scope == "project" ? Path.Combine(Local, "knowledge.backup.json") : Path.Combine(User, "knowledge.backup.json");
        internal string V3Compat(string scope) => Path.Combine(scope == "project" ? Project : User, "knowledge.v3.json");
        internal string Sessions => Path.Combine(Local, "knowledge-sessions.json");
        internal string Order => Path.Combine(Local, "knowledge-order.json");
        internal IReadOnlyList<KnowledgeStore.Knowledge> Convert() => Service.Migrate(Service.Inspect().Id ?? throw new Exception("Missing update plan."));
    }

    private static string Id(int number) => number.ToString("x32");
    private static JObject Item(int n, string name, string scope = "project") => new JObject
    {
        ["id"] = Id(n), ["name"] = name, ["color"] = "#123456", ["scope"] = scope, ["revision"] = 9,
        ["createdAt"] = "2025-04-04", ["updatedAt"] = "2025-05-05", ["roles"] = new JArray("developer"), ["teams"] = new JArray("team-one"),
        ["pieces"] = new JArray(new JObject { ["id"] = Id(500+n), ["source"] = "editor", ["text"] = "private line " + n,
            ["status"] = "saved", ["createdAt"] = "2025-04-04", ["anchor"] = new JObject { ["path"] = "source.cs", ["startLine"] = 5,
                ["endLine"] = 5, ["hash"] = KnowledgeText.Hash("private line " + n) } }),
    };

    private static JObject CurrentItem(int n, string name, string scope, string mode = "pinned")
    {
        var row = Item(n, name, scope);
        row["mode"] = mode;
        return row;
    }

    private static void Save(string file, string key, params JObject[] rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, new JObject { [key] = new JArray(rows) }.ToString(Formatting.None), new UTF8Encoding(true));
    }

    private static JObject Document(JObject row) =>
        (JObject)KnowledgeImport.Body(new JArray(row).ToString(Formatting.None), (string)row["scope"]!, "2025")[0]!;

    private static string LegacyMarkdown(JObject row)
    {
        var output = new StringBuilder("---\n");
        foreach (var p in row.Properties().Where(p => p.Name is not ("pieces" or "scope")))
            output.Append(p.Name).Append(": ").Append(p.Value.ToString(Formatting.None)).Append('\n');
        output.Append("---\n");
        foreach (var part in row["pieces"]!.Cast<JObject>())
        {
            var fields = (JObject)part.DeepClone();
            fields.Remove("text");
            output.Append("\n<!-- pomp:piece ").Append(fields.ToString(Formatting.None)).Append(" -->\n").Append((string)part["text"]!).Append('\n');
        }
        return output.ToString();
    }

    private static void SaveMarkdown(string folder, params JObject[] rows)
    {
        Directory.CreateDirectory(folder);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var fileName = KnowledgeMarkdownCodec.UniqueFileName((string)row["name"]!, (string)row["id"]!, used);
            File.WriteAllText(Path.Combine(folder, fileName), KnowledgeMarkdownCodec.Serialize(Document(row)), new UTF8Encoding(false));
        }
    }

    private static JObject Choice(string session, string picked, string excluded, string sticky) => new JObject
    {
        ["id"] = KnowledgeSelection.RowId(session), ["sessionId"] = session, ["ids"] = new JArray(picked),
        ["excluded"] = new JArray(excluded), ["autoIds"] = new JArray(sticky), ["updatedAt"] = "2025-05-05",
    };

    internal static void Run(string root)
    {
        OfflineHost(root);
        DeferredAndRestored(root);
        MixedSingleFile(root);
        OverallProgress(root);
        PreviousFileNames(root);
        InterruptedPublication(root);
        PublicationCheckpoints(root);
        PriorUpdateRecord(root);
        HalfDeferred(root, "user", "project");
        HalfDeferred(root, "project", "user");
        ConflictingCurrentIds(root);
        DamagedScope(root, "project", "user");
        DamagedScope(root, "user", "project");
        ScopedAssignments(root);
        LocalOnly(root);
        OlderStores(root);
        FailedAndConcurrent(root);
        NonKnowledgeLegacyUpdates(root);
        SharedSessionFolder(root);
        MarkdownFormatAndHandEditChecks(root);
        LegacySavedContent(root);
        EditSavedContent(root);
        NamedDocumentTool(root);
        HandleRulesAndFileOpenChecks(root);
        OrderedTurnContext(root);
        RulesLeftOut(root);
        Console.WriteLine("PASS: unified startup updates (knowledge markdown renewal, transitional v3, api keys, skill switches, project roles, workspace files, sessions, title slots, chat tabs), backup, isolation, rules handler, file/anchor open, and progress.");
    }

    private static void OfflineHost(string parent)
    {
        var f = new Files(parent, "offline-host");
        var shared = Item(8, "team rules"); shared["default"] = true;
        var chosen = Item(9, "my choice");
        Save(f.Current("project"), "knowledge", shared, chosen);
        var before = File.ReadAllBytes(f.Current("project"));
        Save(f.Sessions, "selections", Choice("one", Id(9), Id(8), Id(44)));
        var profile = new OfflineKnowledgeHost(f.Root, f.Data);
        var options = new PompSessionOptions { UserHome = f.Home, UserTeamsDirectory = Path.Combine(f.Home, "teams") };
        using var first = profile.Session(options);
        using var other = profile.Session(options);
        first.KnowledgeStoreMutated += _ => other.RefreshSharedKnowledge();
        var firstState = profile.Open(first, "one");
        var otherState = profile.Open(other, "two");
        var plan = f.Service.Inspect();
        profile.Command(first, "deferMigration", plan.Id);
        Check(first.ListKnowledge().Count == 0 && !first.KnowledgeLines(Path.Combine(f.Root, "source.cs")).Any() &&
            (bool?)options.KnowledgeUpdates.State(f.Root, plan)!["deferred"] == true, "Offline editor disclosed data or forgot deferral.");
        profile.Command(first, "migrate", plan.Id, f.Root + "-wrong");
        Check(before.SequenceEqual(File.ReadAllBytes(f.Current("project"))), "Wrong-root migration accepted.");
        profile.Command(first, "migrate", plan.Id);
        Check(before.SequenceEqual(File.ReadAllBytes(f.Current("project"))), "Migration without a confirmed model must be rejected.");
        f.Service.Migrate(plan.Id!);
        Check(File.Exists(f.Backup("project")) && before.SequenceEqual(File.ReadAllBytes(f.Backup("project"))), "Original knowledge must be backed up before in-place update.");
        first.RefreshSharedKnowledge();
        other.RefreshSharedKnowledge();
        var context = JObject.Parse(File.ReadAllText(Path.Combine(firstState, "session-knowledge.json")));
        var second = JObject.Parse(File.ReadAllText(Path.Combine(otherState, "session-knowledge.json")));
        var roles = JObject.Parse(File.ReadAllText(Path.Combine(otherState, "role-memory.json")));
        Check((string?)context["items"]!.Single()!["title"] == "my choice" && (string?)second["items"]!.Single()!["title"] == "team rules" &&
            roles["roles"]!["developer"]!.Count() == 2 && first.ListKnowledge().Count == 2 && first.KnowledgeLines(Path.Combine(f.Root, "source.cs")).Count == 2,
            "Activation missed a session's exclusion, role memory or editor anchors.");
        var tag = first.ListKnowledge().Single(k => k.Id == Id(9));
        var lines = new KnowledgeDraft { FullPath = Path.Combine(f.Root, "source.cs"), StartLine = 7, EndLine = 7, Text = "selected();" };
        first.AddKnowledgeLinesAsync(tag, lines, default).GetAwaiter().GetResult();
        Refuses(() => other.AddKnowledgeLinesAsync(tag, lines, default).GetAwaiter().GetResult(), "Stale editor target accepted.");
        Check(f.Store.Get(Id(9), 10).Anchors.Last().StartLine == 7 && f.Store.Get(Id(8), 9).Anchors.Count == 1,
            "Editor added lines to another identity.");
    }

    private static void DeferredAndRestored(string parent)
    {
        var f = new Files(parent, "old-only");
        var pinned = Item(1, "private pinned"); pinned["default"] = true;
        var turn = Item(2, "explicit"); turn["default"] = true; turn["mode"] = "auto"; turn["autoRetention"] = "turn";
        var manual = Item(3, "manual"); manual["default"] = false; manual["use"] = "optimized";
        const string saved = "`source.cs` lines 5–5:\n```\nprivate line 3\n```";
        manual["optimized"] = new JObject { ["text"] = "old summary", ["sourceHash"] = KnowledgeText.Hash(saved), ["createdAt"] = "2024", ["model"] = "old/model" };
        var candidate = Item(4, "candidate"); candidate["pieces"]![0]!["status"] = "candidate"; candidate["default"] = true;
        candidate["optimized"] = manual["optimized"];
        var sticky = Item(5, "auto", "user"); sticky["default"] = false; sticky["mode"] = "auto";
        Save(f.Current("project"), "knowledge", pinned, turn, manual, candidate);
        Save(f.Current("user"), "knowledge", sticky);
        Save(f.Sessions, "selections", Choice("one", Id(3), Id(1), Id(5)), Choice("two", Id(4), Id(2), Id(2)));
        var beforeProject = File.ReadAllBytes(f.Current("project"));
        var beforeUser = File.ReadAllBytes(f.Current("user"));
        var prompts = new KnowledgeUpdatePrompts();
        var plan = f.Service.Inspect();
        var notice = prompts.State(f.Root, plan)!;
        Check((int?)notice["project"] == 4 && (int?)notice["user"] == 1 && notice["share"] == null && !notice.ToString().Contains("private"), "Plan disclosed previous content or lost counts.");
        prompts.Defer(plan.Id!);
        Check((bool?)prompts.State(f.Root, f.Service.Inspect())!["deferred"] == true && (bool?)new KnowledgeUpdatePrompts().State(f.Root, plan)!["deferred"] == false, "Later must last for this host only.");
        Check(f.Store.List().Count == 0, "Deferred items leaked or were converted automatically.");
        Refuses(() => KnowledgeStore.OpenForAgent(f.Data, f.Root, f.Home, "auto", null, 0, null, out _), "Legacy data disclosed to agent.");
        Refuses(() => f.Store.Propose("new", "agent text"), "Proposal overwrote a pending project store.");
        Check(beforeProject.SequenceEqual(File.ReadAllBytes(f.Current("project"))) && beforeUser.SequenceEqual(File.ReadAllBytes(f.Current("user"))), "A denied write altered a pending store.");
        var published = f.Service.Migrate(plan.Id!);
        var items = f.Store.List();
        Check(published.Count == 5 && items.Single(k => k.Id == Id(1)).Default && items.Single(k => k.Id == Id(2)) is { Mode: "auto", AutoRetention: "turn" }, "Explicit mode must beat the legacy default.");
        var m = items.Single(k => k.Id == Id(3));
        Check(m is { Mode: "manual", Revision: 9, UpdatedAt: "2025-05-05" } && m.Body == saved &&
            m.Roles.Single() == "developer" && m.Teams.Single() == "team-one" && m.Anchors.Single().Id == Id(503) && m.Anchors[0].Hash == KnowledgeText.Hash("private line 3"), "Lost saved text or metadata.");
        Check(!File.ReadAllText(m.File).Contains("old summary") && items.Single(k => k.Id == Id(4)).IsCandidate,
            "A legacy JSON summary survived alongside saved or proposed sources.");
        Check(PompSession.EffectiveSelection(items, f.Selection.Get("one")).SequenceEqual(new[] { Id(3), Id(5) }) &&
            PompSession.EffectiveSelection(items, f.Selection.Get("two")).SequenceEqual(new[] { Id(1) }) &&
            !PompSession.EffectiveSelection(items, KnowledgeSelection.Choice.Unavailable).Any(), "Candidate, exclusion or transient selection leaked into context.");
        Check(KnowledgeStore.RoleKnowledge(items, 20, 24000)["developer"].All(row => row.Title != "candidate"), "Candidate leaked into role context.");
        Check(File.Exists(f.Backup("project")) && beforeProject.SequenceEqual(File.ReadAllBytes(f.Backup("project"))) &&
            File.Exists(f.Backup("user")) && beforeUser.SequenceEqual(File.ReadAllBytes(f.Backup("user"))), "In-place migration did not back up original files.");
        Check(f.Service.Inspect().Id == null, "Updated files should require no further migration.");
        foreach (var k in items) f.Store.Delete(k.Id, k.Revision);
        Check(f.Store.List().Count == 0 && f.Service.Inspect().Files.Count == 0, "Deletion left unexpected pending files.");
    }

    private static void MixedSingleFile(string parent)
    {
        var f = new Files(parent, "mixed-single-file");
        var current = CurrentItem(1, "already current", "project", "auto");
        var legacy = Item(2, "needs update", "project"); legacy["default"] = true;
        Save(f.Current("project"), "knowledge", current, legacy);
        var plan = f.Service.Inspect();
        var view = plan.View(false, false)!;
        Check(plan.Id != null && plan.NeedsModel && (int?)view["project"] == 2, "All saved items in a non-Markdown store need consent.");
        // Deferring marks the plan deferred; restarting POMP clears deferred so the update popup shows again.
        var prompts = new KnowledgeUpdatePrompts();
        prompts.Defer(plan.Id!);
        Check((bool?)prompts.State(f.Root, plan)?["deferred"] == true, "Deferred plan must report deferred=true.");
        prompts.ClearDeferred();
        Check((bool?)prompts.State(f.Root, plan)?["deferred"] == false, "ClearDeferred on restart must reset deferred=false.");
        var published = f.Service.Migrate(plan.Id!);
        Check(published.Select(k => k.Id).SequenceEqual(new[] { Id(1), Id(2) }), "Existing application modes excluded a pending file from format conversion.");
        var list = f.Store.List();
        Check(list.Count == 2 && list.Single(k => k.Id == Id(1)).Mode == "auto" && list.Single(k => k.Id == Id(2)).Mode == "pinned", "Current row was not preserved during mixed update.");
    }

    private static void OverallProgress(string parent)
    {
        var f = new Files(parent, "overall-progress");
        var empty = Item(2, "empty");
        empty["pieces"] = new JArray();
        var proposed = Item(3, "proposed");
        proposed["pieces"]![0]!["status"] = "candidate";
        proposed["pieces"]![0]!["source"] = "agent";
        Save(f.Current("project"), "knowledge", Item(1, "saved"), empty, proposed);
        Save(f.Current("user"), "knowledge", Item(4, "personal", "user"));
        Directory.CreateDirectory(f.Local);
        File.WriteAllText(f.Order, new JArray(Id(1)).ToString());
        Directory.CreateDirectory(f.Data);
        File.WriteAllText(SkillSwitchStore.FileOf(f.Data), "{\"version\":1,\"disabled\":[\"skill-a\"]}");

        var prompts = new KnowledgeUpdatePrompts();
        var service = f.Service;
        var plan = service.Inspect();
        var first = prompts.Begin(f.Root, plan.Id!, plan.TotalSteps(true));
        var nextId = service.RemainingModelPlanId(plan);
        void Report(KnowledgeMigrationService.Progress start, KnowledgeMigrationService.Progress files)
        {
            prompts.SetProgress(f.Root, start, files);
            var p = prompts.State(f.Root, plan)!["progress"]!;
            Check((int)p["total"]! == first.Total && (int)p["completed"]! < first.Total,
                "The file stage changed the denominator or reached 100% before model work.");
        }
        service.Migrate(plan.Id!, p => Report(first, p), deterministicOnly: true);
        prompts.End(f.Root, nextId);
        plan = service.Inspect();
        var second = prompts.Begin(f.Root, plan.Id!, plan.TotalSteps(false));
        Check(first.Completed == 0 && second.Completed == 2 && second.Total == first.Total,
            "The credentials/offline handoff reset progress or did not include local order and settings.");
        KnowledgeBatchJob? job = null;
        service.Migrate(plan.Id!, p => Report(second, p), beforePublish: items =>
        {
            job = KnowledgeBatchJob.Create("provider", "model", items);
            job.FileSteps = second.Completed + plan.FileSteps(false);
        });
        prompts.End(f.Root, null);
        var journal = new KnowledgeBatchJournal(f.Root, f.Home);
        journal.Save(job!);
        var resumed = journal.Resume(job!.Id, f.Store).View();
        Check((int)resumed["fileSteps"]! + (int)resumed["total"]! == first.Total &&
            (int)resumed["skipped"]! == 1 && (int)resumed["total"]! == 3,
            "Resumed work lost its file progress or counted unapproved knowledge.");
        Save(f.Current("project"), "knowledge", Item(5, "new plan"));
        var other = service.Inspect();
        Check(prompts.Begin(f.Root, other.Id!, other.TotalSteps(false)).Completed == 0,
            "The new plan inherited an unrelated update's progress.");
    }

    private static void PreviousFileNames(string parent)
    {
        var f = new Files(parent, "adopt-v3");
        var oldLegacy = Item(1, "old pre-v3", "project"); oldLegacy["default"] = true;
        Save(f.Current("project"), "knowledge", oldLegacy);
        var oldBytes = File.ReadAllBytes(f.Current("project"));
        Save(f.V3Compat("project"), "knowledge", CurrentItem(1, "updated in 0.7.5", "project", "auto"), CurrentItem(2, "added in 0.7.5", "project", "pinned"));
        Save(f.V3Compat("user"), "knowledge", CurrentItem(3, "user in 0.7.5", "user", "manual"));
        var v3Sessions = Path.Combine(f.Local, "knowledge-sessions.v3.json");
        var v3Order = Path.Combine(f.Local, "knowledge-order.v3.json");
        var v3Marker = Path.Combine(f.Local, "knowledge.v3.complete");
        Save(f.Sessions, "selections", Choice("s", Id(1), Id(2), Id(3)));
        Save(f.Order, "items", new JObject { ["id"] = Id(1) });
        Save(v3Sessions, "selections", Choice("s", Id(2), Id(1), Id(3)));
        Save(v3Order, "items", new JObject { ["id"] = Id(2) }, new JObject { ["id"] = Id(1) });
        File.WriteAllText(v3Marker, "complete");

        var before = f.Service.Inspect();
        Check(before.Id != null && before.NeedsModel && before.Files.Count == 4 && f.Store.List().Count == 0,
            "Old file names must use the same confirmed update as any other JSON source.");
        f.Service.Migrate(before.Id!);
        Check(!File.Exists(f.V3Compat("project")) && !File.Exists(f.V3Compat("user")) && !File.Exists(v3Sessions) && !File.Exists(v3Order) && !File.Exists(v3Marker),
            "Obsolete .v3.json files and markers must be cleaned up after adoption.");
        Check(File.Exists(f.Backup("project")) && oldBytes.SequenceEqual(File.ReadAllBytes(f.Backup("project"))),
            "Old knowledge.json must be backed up before folding knowledge.v3.json.");
        var items = f.Store.List();
        Check(items.Count == 3 && items.Single(k => k.Id == Id(1)).Name == "updated in 0.7.5" && items.Single(k => k.Id == Id(3)).Scope == "user",
            "Adopted knowledge items were lost.");
        Check(f.Selection.Get("s").Picked.Single() == Id(2) && File.Exists(f.Order), "Adopted local selections/order were lost.");
        Check(f.Service.Inspect().View(false, false) == null, "After adoption, inspection must be clean.");
    }

    private static void HalfDeferred(string parent, string pending, string active)
    {
        var f = new Files(parent, "pending-" + pending);
        var store = f.Store;
        var a = store.Create("DB rules", null, active, "existing");
        var b = store.Create("second", null, active, null);
        var c = store.Create("third", null, active, null);
        var p = Item(11, "db RULES", pending);
        var q = Item(12, "pinned", pending); q["default"] = true;
        var r = Item(13, "sticky", pending); r["default"] = false; r["mode"] = "auto";
        Save(f.Current(pending), "knowledge", p, q, r);
        var snapshot = File.ReadAllBytes(f.Current(pending));
        Save(f.Sessions, "selections", Choice("s", Id(11), Id(12), Id(13)));
        Save(f.Order, "items", new[] { a, Id(11), b, Id(12), c, Id(13) }.Select(id => new JObject { ["id"] = id }).ToArray());
        Refuses(() => store.Create("new", null, pending, null), "Created into deferred scope.");
        Refuses(() => store.Update(a, 1, "DB rules", "#FFFFFF", pending), "Moved into deferred scope.");
        Refuses(() => KnowledgeStore.OpenForAgent(f.Data, f.Root, f.Home, "new", null, 0, pending, out _), "Agent prepared a deferred creation.");
        Check(store.Get(a, 1).Scope == active && snapshot.SequenceEqual(File.ReadAllBytes(f.Current(pending))), "A failed move altered the source or destination.");
        var selection = f.Selection;
        var prior = selection.Get("s");
        var activeIds = new[] { a, b, c };
        selection.Merge("s", prior, new KnowledgeSelection.Choice(new[] { a }, new[] { c }), activeIds);
        selection.Merge("s", prior, new KnowledgeSelection.Choice(prior.Picked, prior.Excluded, new[] { a, b, c }), activeIds, automatic: true);
        new KnowledgeDisplayOrder(f.Data, f.Root).Move(store, c, a, after: false);
        var migrated = f.Convert();
        Check(migrated.Count == 3 && migrated.All(k => k.Scope == pending), "Previously current knowledge included in batch consent.");
        var loaded = selection.Get("s");
        Check(loaded.Picked.SequenceEqual(new[] { Id(11), a }) && loaded.Excluded.SequenceEqual(new[] { Id(12), c }) && loaded.AutoSticky.SequenceEqual(new[] { Id(13), b }), "Hidden choices lost or stale auto response overrode a manual selection.");
        var ordered = KnowledgeDisplayOrder.Apply(f.Service.Inspect().Current["knowledge-order"], store.List());
        Check(ordered.Select(k => k.Id).SequenceEqual(new[] { c, Id(11), a, Id(12), b, Id(13) }), "A deferred slot changed position.");
        Refuses(() => store.Propose("db rules", "proposal"), "Ambiguous proposal guessed a row.");
        Refuses(() => store.Create("Db Rules", null, active, "wrong"), "Ambiguous create guessed a row.");
        Refuses(() => KnowledgeStore.OpenForAgent(f.Data, f.Root, f.Home, "db rules", null, 0, null, out _), "Ambiguous tool read disclosed a row.");
        var selected = KnowledgeStore.OpenForAgent(f.Data, f.Root, f.Home, "db rules", Id(11), 9, null, out var target);
        selected.Append(target!.Id, target.Revision, "selected", expectedHash: target.RowHash);
        Refuses(() => store.Append(target.Id, target.Revision, "selected", expectedScope: pending), "Stale revision accepted.");
        Refuses(() => store.Append(target.Id, 10, "selected", expectedScope: active), "Changed scope accepted.");
        Check(store.Get(a, 1).Body == "existing" && store.Get(target.Id, 10).Body == target.Body + "\n\nselected" && snapshot.SequenceEqual(File.ReadAllBytes(f.Backup(pending))), "Named duplicate or backup mutated.");
        var other = Path.Combine(parent, "other-" + active);
        Save(Path.Combine(ProjectData.ProjectFolder(other), "knowledge.json"), "knowledge", Item(17, "another"));
        var secondProject = new KnowledgeMigrationService(f.Data, other, f.Home).Inspect();
        Check(secondProject.Files.Single().Slot.Kind == "project", "A second project tried to reimport user knowledge.");
    }

    private static void ConflictingCurrentIds(string parent)
    {
        var f = new Files(parent, "current-id-conflict");
        var shared = CurrentItem(9, "shared copy", "project");
        var personal = CurrentItem(9, "private copy", "user");
        personal["revision"] = 10;
        SaveMarkdown(f.CurrentDir("project"), shared, CurrentItem(8, "safe", "project"));
        var approved = KnowledgeStore.OpenForAgent(f.Data, f.Root, f.Home, "safe", Id(8), 9, null, out _);
        SaveMarkdown(f.CurrentDir("user"), personal); // An interrupted move or checkout after preparation.
        var before = Directory.GetFiles(f.CurrentDir("project"), "*.md").Concat(Directory.GetFiles(f.CurrentDir("user"), "*.md"))
            .ToDictionary(path => path, File.ReadAllBytes);
        var plan = f.Service.Inspect();
        var view = plan.View(false, false)!;
        Check(plan.Issues.ContainsKey("project") && plan.Issues.ContainsKey("user") && view["blocked"]!.Count() == 2 &&
            ((string)view["error"]!).Contains(KnowledgeStorageLayout.FolderName) && !view.ToString().Contains("private copy"),
            "A current ID collision was not reported as recovery for both scopes.");
        var store = f.Store;
        Check(store.List().Single().Id == Id(8) && KnowledgeStore.List(plan.Current["project"], plan.Current["user"]).Single().Id == Id(8) &&
            store.TeamKnowledgeItems("team-one", 10, 8000).Single().Title == "safe", "A duplicate ID reached the page or team context.");
        Refuses(() => store.Get(Id(9), 9), "A colliding snapshot picked the project copy.");
        Refuses(() => approved.Delete(Id(8), 9), "An approved write ignored a new cross-scope ID collision.");
        Refuses(() => store.SetMode(Id(8), 9, "manual"), "An unrelated edit silently picked a winner for a duplicate ID.");
        Refuses(() => store.Propose("private copy", "candidate"), "A proposal used an ambiguous ID.");
        Check(before.All(pair => File.ReadAllBytes(pair.Key).SequenceEqual(pair.Value)), "An ID collision changed one of the originals.");
    }

    private static void DamagedScope(string parent, string broken, string active)
    {
        var f = new Files(parent, "damaged-" + broken);
        SaveMarkdown(f.CurrentDir(active), CurrentItem(8, "usable", active, "manual"));
        SaveMarkdown(f.CurrentDir(broken), CurrentItem(9, "hidden", broken));
        var choice = Choice("one", Id(8), Id(9), Id(10));
        ((JArray)choice["ids"]!).Add(Id(11));
        Save(f.Sessions, "selections", choice);
        var choices = File.ReadAllBytes(f.Sessions);
        var prepared = KnowledgeStore.OpenForAgent(f.Data, f.Root, f.Home, "usable", Id(8), 9, null, out _);
        var damaged = Directory.GetFiles(f.CurrentDir(broken), "*.md").Single();
        File.WriteAllText(damaged, "---\nname: broken private contents");
        var original = File.ReadAllBytes(damaged);
        var store = f.Store;
        var plan = f.Service.Inspect();
        Check(plan.Issues.Keys.Single() == broken && plan.Id == null && store.List().Single().Scope == active,
            "A broken file masked the working scope.");
        Refuses(() => prepared.Delete(Id(8), 9), "A stale approval survived damage to the other file.");
        Refuses(() => KnowledgeStore.OpenForAgent(f.Data, f.Root, f.Home, "usable", null, 0, null, out _), "Agent lookup accepted a partial catalog.");
        Refuses(() => store.Propose("hidden", "suggestion"), "A partial name search created a proposal.");
        Refuses(() => store.Update(Id(8), 9, "usable", "#FFFFFF", broken), "Move into a corrupt scope removed its source.");
        Refuses(() => store.Create("replacement", null, broken, null), "Creation overwrote a corrupt file.");

        var host = new OfflineKnowledgeHost(f.Root, f.Data);
        using var session = host.Session(new PompSessionOptions { UserHome = f.Home, UserTeamsDirectory = Path.Combine(f.Home, "teams") });
        var directory = host.Open(session, "one");
        var tag = session.ListKnowledge().Single();
        var lines = new KnowledgeDraft { FullPath = Path.Combine(f.Root, "source.cs"), StartLine = 7, EndLine = 7, Text = "selected();" };
        session.AddKnowledgeLinesAsync(tag, lines, default).GetAwaiter().GetResult();
        var chat = JObject.Parse(File.ReadAllText(Path.Combine(directory, "session-knowledge.json")));
        var roles = JObject.Parse(File.ReadAllText(Path.Combine(directory, "role-memory.json")));
        Check(store.Get(Id(8), 10).Anchors.Last().Text == lines.Text && ((string)chat["items"]!.Single()!["body"]!).Contains(lines.Text) &&
            (string?)roles["roles"]!["developer"]!.Single()!["title"] == "usable" && AcpPrompt(session).Contains(lines.Text),
            "The healthy scope was not editable or did not reach chat, role and ACP context.");
        Check(File.ReadAllBytes(damaged).SequenceEqual(original) && File.ReadAllBytes(f.Sessions).SequenceEqual(choices),
            "Editing a healthy scope replaced a damaged file or pruned its conversation choices.");
    }

    // Exercise the actual conversation prompt without launching an ACP process. The role has no notes of its own.
    private static string AcpPrompt(PompSession session)
    {
        using var client = new AcpClient(new SystemOmpProcessLauncher(), NullPompLogger.Instance, null);
        var brief = Activator.CreateInstance(typeof(PompSession).GetNestedType("AcpBrief", BindingFlags.NonPublic)!, nonPublic: true);
        var prompt = typeof(PompSession).GetMethod("AcpMainPrompt", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (string)prompt.Invoke(session, new object?[] { client, new AgentRole { Name = "reviewer" }, null, "one",
            new PompModePayload(), false, brief, null })!;
    }

    private static void ScopedAssignments(string parent)
    {
        var f = new Files(parent, "scoped-assignments");
        var added = CurrentItem(3, "newly selected", "project");
        added["roles"] = new JArray();
        added["teams"] = new JArray();
        SaveMarkdown(f.CurrentDir("project"), CurrentItem(1, "cleared", "project"), CurrentItem(2, "hidden", "project"), added);
        SaveMarkdown(f.CurrentDir("user"), CurrentItem(4, "also hidden", "user"));
        var userFile = Directory.GetFiles(f.CurrentDir("user"), "*.md").Single();
        var user = File.ReadAllBytes(userFile);
        var visible = new[] { Id(1), Id(3) };
        var store = f.Store;
        store.Assign("role", "developer", new[] { Id(3) }, visible);
        store.Assign("team", "team-one", new[] { Id(3) }, visible);
        Refuses(() => store.Assign("role", "developer", new[] { Id(2) }, visible), "A hidden assignment was accepted as visible.");
        Refuses(() => store.Assign("team", "team-one", Array.Empty<string>(), new[] { Id(3), Id(99) }), "A stale checklist partially cleared a team.");
        var cleared = store.Get(Id(1), 11);
        var selected = store.Get(Id(3), 11);
        var hidden = store.Get(Id(2), 9);
        Check(!cleared.Roles.Any() && !cleared.Teams.Any() && selected.Roles.Single() == "developer" && selected.Teams.Single() == "team-one" &&
            hidden.Roles.Single() == "developer" && hidden.Teams.Single() == "team-one" && user.SequenceEqual(File.ReadAllBytes(userFile)),
            "Role or team assignments outside the displayed checklist were changed.");
    }

    private static void LocalOnly(string parent)
    {
        var f = new Files(parent, "local-only");
        var received = CurrentItem(7, "from Git", "project");
        SaveMarkdown(f.CurrentDir("project"), received);
        var legacySessions = LegacyStoreUpdates.LegacyPath(f.Data, "knowledge-sessions", f.Root);
        var legacyOrder = LegacyStoreUpdates.LegacyPath(f.Data, "knowledge-order", f.Root);
        Save(legacySessions, "selections", Choice("s", Id(10), Id(7), Id(11)));
        Save(legacyOrder, "items", new JObject { ["id"] = Id(7) });
        var before = File.ReadAllBytes(legacySessions);
        var plan = f.Service.Inspect();
        Check(plan.LocalOnly && !plan.NeedsModel && plan.Id != null && !File.Exists(f.Order) && !File.Exists(f.Sessions), "Inspection wrote files or wrongly required a model.");
        f.Service.Migrate(plan.Id!);
        Check(!Directory.Exists(f.CurrentDir("user")) && f.Selection.Get("s").Excluded.Single() == Id(7) && File.Exists(f.Order) && before.SequenceEqual(File.ReadAllBytes(legacySessions)), "Local-only restoration failed.");
        File.WriteAllText(f.Order, "!");
        var brokenPlan = f.Service.Inspect();
        Check(brokenPlan.Issues.ContainsKey("knowledge-order") && brokenPlan.Id == null && File.ReadAllText(f.Order) == "!", "Corrupt order silently restored.");
        var partial = new Files(parent, "local-partial");
        Save(partial.Order, "items");
        var empty = File.ReadAllBytes(partial.Order);
        Save(LegacyStoreUpdates.LegacyPath(partial.Data, "knowledge-order", partial.Root), "items", new JObject { ["id"] = Id(7) });
        Save(LegacyStoreUpdates.LegacyPath(partial.Data, "knowledge-sessions", partial.Root), "selections", Choice("s", Id(3), Id(7), Id(11)));
        var partialPlan = partial.Service.Inspect();
        Check(partialPlan.Id != null && !partialPlan.NeedsModel, "Partial local plan missing.");
        partial.Service.Migrate(partialPlan.Id!);
        Check(File.ReadAllBytes(partial.Order).SequenceEqual(empty) && partial.Selection.Get("s").Picked.Single() == Id(3) && !Directory.Exists(partial.CurrentDir("project")), "An existing empty local file was not authoritative.");
    }

    private static void OlderStores(string parent)
    {
        var f = new Files(parent, "oldest");
        var source = LegacyStoreUpdates.LegacyPath(f.Data, "knowledge", f.Root);
        var entry = new JObject { ["id"] = Id(23), ["title"] = new string('X', 100), ["body"] = new string('Y', 8000), ["source"] = "agent", ["kind"] = "note", ["scope"] = "role", ["role"] = "developer", ["status"] = "candidate", ["createdAt"] = "1", ["updatedAt"] = "2", ["revision"] = 8 };
        Save(source, "entries", entry);
        var plan = f.Service.Inspect();
        Check((bool?)plan.View(false, false)!["share"] == true && !Directory.Exists(f.Local), "Old local data lacked sharing consent, or inspecting it wrote to the project.");
        var k = f.Convert().Single();
        Check(k.Id == Id(23) && k.IsCandidate && k.Roles.Single() == "developer" && k.Proposals.Last().Text.Length == 8000 && k.Proposals.First().Text.Length == 100 && File.Exists(source) &&
            k.Proposals.Last().Id == (string?)plan.Files.Single().Rows[0]!["proposals"]![1]!["id"], "Legacy entry conversion lost text, role, identity or approval state.");
        var newer = new Files(parent, "priority");
        Save(LegacyStoreUpdates.LegacyPath(newer.Data, "knowledge-v2", newer.Root), "knowledge", Item(1, "earlier"));
        Save(Path.Combine(newer.Local, "knowledge.json"), "knowledge", Item(2, "local"));
        Check(newer.Service.Inspect().Files.Single().Share && newer.Convert().Single().Id == Id(2), "Older locations were merged or local sharing was hidden.");
    }

    private static void FailedAndConcurrent(string parent)
    {
        var f = new Files(parent, "failure");
        var target = f.Current("project");
        File.WriteAllText(target, "{bad private text");
        Check(f.Service.Inspect().Issues.ContainsKey("project") && !f.Service.Inspect().View(false, false)!.ToString().Contains("private"), "Corrupt source accepted or disclosed.");
        File.WriteAllText(target, new string('X', KnowledgeStore.MaxBytes + 1));
        Check(f.Service.Inspect().Issues.ContainsKey("project") && f.Store.List().Count == 0, "Oversized source became empty.");
        var malformed = Item(1, "bad"); malformed["mode"] = "other";
        Save(target, "knowledge", malformed);
        Check(f.Service.Inspect().NeedsModel && f.Store.List().Count == 0, "An unknown mode must wait for an approved repair.");
        Save(target, "knowledge", Item(1, "one"));
        var stale = f.Service.Inspect().Id!;
        File.AppendAllText(target, "\n");
        Refuses(() => f.Service.Migrate(stale), "Plan ignored a byte-level change.");
        var id = f.Service.Inspect().Id!;
        var attempts = new[] { Task.Run(() => f.Service.Migrate(id)), Task.Run(() => f.Service.Migrate(id)) };
        Task.WaitAll(attempts);
        Check(attempts.Sum(t => t.Result.Count) == 1 && f.Store.List().Single().Name == "one", "Concurrent conversion published or authorized a duplicate.");

        // The same race, held open: window 1 has published every Markdown file and still has the legacy JSON to retire when window 2
        // confirms the plan both of them showed. Window 2 has to wait for the store lock instead of reporting a changed target.
        var shared = new Files(parent, "overlapping-windows");
        var legacy = shared.Current("project");
        var folder = shared.CurrentDir("project");
        Save(legacy, "knowledge", Item(1, "one"), Item(2, "two"));
        var confirmed = shared.Service.Inspect().Id!;
        Dictionary<string, byte[]>? published = null;
        IReadOnlyList<KnowledgeStore.Knowledge>? repeated = null;
        Exception? failure = null;
        Thread? second = null;
        bool waited = false, sent = false;
        using var reached = new ManualResetEventSlim();
        // Window 2 is waiting once its own attempt to open the lock was refused; nothing else tells that without a race.
        void Refused(object? sender, FirstChanceExceptionEventArgs e)
        {
            if (Thread.CurrentThread != second || e.Exception is not IOException refused || (refused.HResult & 0xffff) != 32 ||
                !refused.Message.Contains(KnowledgeStorageLayout.LockFileName)) return;
            waited = true;
            reached.Set();
        }
        void Overlap()
        {
            if (second != null || !Directory.Exists(folder) || Directory.GetFiles(folder, "*.md").Length != 2) return;
            Check(File.Exists(legacy) && shared.Service.Inspect().Id is string partial && partial != confirmed,
                "The overlap must start between publishing the Markdown files and retiring the legacy source.");
            published = Directory.GetFiles(folder).ToDictionary(file => file, File.ReadAllBytes);
            second = new Thread(() =>
            {
                try { repeated = shared.Service.Migrate(confirmed, beforePublish: _ => sent = true); }
                catch (Exception ex) { failure = ex; }
                finally { reached.Set(); }
            }) { IsBackground = true };
            second.Start();
            Check(reached.Wait(TimeSpan.FromSeconds(30)), "The second window neither waited nor finished.");
        }
        IReadOnlyList<KnowledgeStore.Knowledge> migrated;
        AppDomain.CurrentDomain.FirstChanceException += Refused;
        try
        {
            migrated = shared.Service.Migrate(confirmed, checkSession: Overlap);
            Check(second != null && second.Join(TimeSpan.FromSeconds(30)), "The second window did not finish after the first one.");
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= Refused; }
        Check(failure == null, "The second window failed although the first one finished its plan: " + failure);
        Check(waited, "The second window did not wait for the store lock.");
        Check(migrated.Count == 2 && repeated?.Count == 0 && !sent, "The second window published or authorized the same knowledge again.");
        Check(!File.Exists(legacy) && shared.Service.Inspect().Id == null &&
            shared.Store.List().Select(k => k.Name).OrderBy(n => n, StringComparer.Ordinal).SequenceEqual(new[] { "one", "two" }) &&
            Directory.GetFiles(folder).Length == published!.Count && published.All(file => File.ReadAllBytes(file.Key).SequenceEqual(file.Value)),
            "Overlapping windows duplicated or rewrote the published knowledge.");

        File.WriteAllText(f.Current("user"), "broken");
        Check(f.Service.Inspect().Issues.ContainsKey("user") && f.Service.Inspect().Id == null, "Corrupt file fell back.");
        Refuses(() => f.Store.Create("discard", null, "user", null), "Corrupt file overwritten.");
        Check(File.ReadAllText(f.Current("user")) == "broken", "Unrecoverable file was changed.");
    }

    private static void InterruptedPublication(string parent)
    {
        var f = new Files(parent, "interrupted-import");
        var one = CurrentItem(1, "same", "project");
        Save(f.Current("project"), "knowledge", one, Item(2, "new"));
        SaveMarkdown(f.CurrentDir("project"), one);
        var original = Directory.GetFiles(f.CurrentDir("project"), "*.md").Single();
        var bytes = File.ReadAllBytes(original);
        var plan = f.Service.Inspect();
        Check(plan.NeedsModel && plan.Files.Single().Rows.Count == 2, "An identical partial publication was treated as a conflict.");
        var source = f.Current("project");
        Refuses(() => f.Service.Migrate(plan.Id!, beforePublish: _ => File.AppendAllText(source, " ")),
            "A source change at the publication boundary was ignored.");
        Check(Directory.GetFiles(f.CurrentDir("project"), "*.md").Single() == original && File.Exists(source), "Stale consent allowed partial publication.");
        var recovered = f.Convert();
        Check(recovered.Count == 2 && f.Store.List().Count == 2 && File.ReadAllBytes(original).SequenceEqual(bytes) && !File.Exists(source),
            "Retry duplicated or rewrote an already published item.");

        var conflict = new Files(parent, "interrupted-conflict");
        Save(conflict.Current("project"), "knowledge", one);
        SaveMarkdown(conflict.CurrentDir("project"), CurrentItem(1, "different", "project"));
        Check(conflict.Service.Inspect().Issues.ContainsKey("project") && conflict.Service.Inspect().Id == null,
            "Divergent partial files were silently merged.");

        var changed = new Files(parent, "consent-scope-change");
        Save(changed.Current("project"), "knowledge", one);
        Save(changed.Current("user"), "knowledge", CurrentItem(3, "mine", "user"));
        var confirmed = changed.Service.Inspect();
        Refuses(() => changed.Service.Migrate(confirmed.Id!, _ => File.Delete(changed.Current("user"))),
            "Losing an entire scope after confirmation did not invalidate approval.");
        Check(!Directory.Exists(changed.CurrentDir("project")), "A changed plan wrote the remaining scope.");

        var local = new Files(parent, "structural-local");
        Directory.CreateDirectory(local.Local);
        File.WriteAllText(local.Order, new JArray(Id(5), Id(8)).ToString());
        var localPlan = local.Service.Inspect();
        Check(localPlan.LocalOnly, "A readable local order mismatch must not require a model.");
        local.Service.Migrate(localPlan.Id!);
        var order = JObject.Parse(File.ReadAllText(local.Order));
        Check(order["version"] == null && (string?)order["items"]![1]!["id"] == Id(8) && local.Service.Inspect().Id == null,
            "Recovered local order lost entries or required a second update.");
    }

    private static void PublicationCheckpoints(string parent)
    {
        // Change the *second* scope. Per-directory checks alone would already have published
        // the project by the time they noticed this edit, addition or deletion.
        foreach (var scenario in new[] { "edit", "add", "delete", "after-save", "no-prior" })
        {
            var f = new Files(parent, "publication-" + scenario);
            var directory = f.CurrentDir("user");
            SaveMarkdown(directory, CurrentItem(3, "unrelated", "user"));
            var note = Directory.GetFiles(directory, "*.md").Single();
            var journal = new KnowledgeBatchJournal(f.Root, f.Home);
            var path = Path.Combine(f.Local, KnowledgeBatchJournal.FileName);
            using var lease = journal.Claim();
            var previous = KnowledgeBatchJob.Create("provider", "prior", f.Store.List());
            previous.Status = "paused";
            if (scenario != "no-prior") journal.Save(previous);
            var priorBytes = File.Exists(path) ? File.ReadAllBytes(path) : null;
            Save(f.Current("project"), "knowledge", Item(1, "project"));
            Save(f.Current("user"), "knowledge", Item(2, "personal", "user"));
            var confirmed = f.Service.Inspect();
            var afterSave = scenario is "after-save" or "no-prior";
            var saved = false;
            KnowledgeBatchJob? job = null;
            void Change()
            {
                if (scenario == "delete") File.Delete(note);
                else if (scenario == "add") File.WriteAllText(Path.Combine(directory, "new.MD"), "added");
                else File.AppendAllText(note, "\nexternal edit");
            }
            Refuses(() => f.Service.Migrate(confirmed.Id!, beforePublish: items =>
            {
                job = KnowledgeBatchJob.Create("provider", "new", items);
                if (!afterSave) Change();
            }, saveCheckpoint: () =>
            {
                var undo = journal.PauseForPublication(job!);
                saved = true;
                if (afterSave) Change();
                return undo;
            }), "Concurrent Markdown change did not abort publication: " + scenario);
            Check(job != null && saved == afterSave && !Directory.Exists(f.CurrentDir("project")) &&
                File.Exists(f.Current("project")) && File.Exists(f.Current("user")) &&
                (scenario == "delete" ? !File.Exists(note) : scenario == "add" ? File.ReadAllText(Path.Combine(directory, "new.MD")) == "added" :
                    File.ReadAllText(note).EndsWith("external edit", StringComparison.Ordinal)),
                "The preflight missed a change or overwrote external Markdown: " + scenario);
            Check(priorBytes == null ? !File.Exists(path) && journal.Read() == null :
                journal.Read()?.Id == previous.Id && File.ReadAllBytes(path).SequenceEqual(priorBytes),
                "Failed publication lost a prior job or left a phantom checkpoint: " + scenario);
        }

        var partial = new Files(parent, "publication-partial");
        Save(partial.Current("project"), "knowledge", CurrentItem(1, "first", "project"), CurrentItem(2, "second", "project"));
        var active = new KnowledgeBatchJournal(partial.Root, partial.Home);
        var folder = partial.CurrentDir("project");
        KnowledgeBatchJob? prepared = null;
        using (active.Claim())
        {
            Refuses(() => partial.Service.Migrate(partial.Service.Inspect().Id!,
                beforePublish: items => prepared = KnowledgeBatchJob.Create("provider", "new", items),
                checkSession: () =>
                {
                    if (Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.md").Any())
                        throw new InvalidOperationException("Interrupted after the first file.");
                }, saveCheckpoint: () => active.PauseForPublication(prepared!)),
                "The update ignored interruption during a multi-file publication.");
        }
        var reopened = new KnowledgeBatchJournal(partial.Root, partial.Home);
        Check(Directory.GetFiles(folder, "*.md").Length == 1 && File.Exists(partial.Current("project")) &&
            reopened.Read() is { Status: "paused" } paused && paused.Id == prepared?.Id && paused.Targets.Length == 2,
            "A real partial write lost its authenticated checkpoint.");
        partial.Convert();
        Check(reopened.Resume(prepared!.Id, partial.Store).Targets.All(t => t.Outcome == "pending"),
            "A recovered publication could not resume the approved targets.");
    }

    private static void PriorUpdateRecord(string parent)
    {
        var f = new Files(parent, "prior-update-record");
        var journal = new KnowledgeBatchJournal(f.Root, f.Home);
        var path = Path.Combine(f.Local, KnowledgeBatchJournal.FileName);
        using var lease = journal.Claim();

        // A valid completed job written with a different binding is not an authorization
        // for this store. Its two targets must not interfere with a fresh four-item migration.
        var previous = KnowledgeBatchJob.Create("old-provider", "old-model", new[]
        {
            KnowledgeStore.ToKnowledge(Document(CurrentItem(11, "prior one", "project"))),
            KnowledgeStore.ToKnowledge(Document(CurrentItem(12, "prior two", "project"))),
        });
        previous.Status = "completed";
        foreach (var target in previous.Targets) target.Outcome = "done";
        new KnowledgeBatchJournal(f.Root, f.Home + "-prior").Save(previous);
        var prior = File.ReadAllBytes(path);
        Check(journal.Read() == null, "A foreign checkpoint was accepted.");
        Refuses(() => journal.Resume(previous.Id, f.Store), "An old job was allowed to authorize model calls.");
        var backup = Path.Combine(f.Local, "knowledge-backups", ToolResourceFiles.Hash(prior) + ".bak");
        Save(f.Current("project"), "knowledge", Enumerable.Range(1, 4).Select(i => Item(i, "data " + i)).ToArray());
        var service = f.Service;
        var plan = service.Inspect();
        KnowledgeBatchJob? prepared = null;
        void Prepare(IReadOnlyList<KnowledgeStore.Knowledge> items) =>
            prepared = KnowledgeBatchJob.Create("chosen-provider", "chosen-model", items);
        var interrupted = false;
        Refuses(() => service.Migrate(plan.Id!, beforePublish: Prepare, saveCheckpoint: () =>
        {
            var undo = journal.PauseForPublication(prepared!);
            interrupted = true;
            return undo;
        }, checkSession: () =>
        {
            if (interrupted) throw new InvalidOperationException("Session changed.");
        }), "A session switch published the new update.");
        Check(interrupted && File.ReadAllBytes(path).SequenceEqual(prior) && File.ReadAllBytes(backup).SequenceEqual(prior) &&
            File.Exists(f.Current("project")) && !Directory.Exists(f.CurrentDir("project")),
            "An aborted update did not preserve the opaque job and source.");

        // A hash collision with an edited backup, or a concurrent replacement, must not
        // overwrite either copy. An intact backup can be reused on the next confirmation.
        File.WriteAllText(backup, "external");
        Refuses(() => journal.PauseForPublication(prepared!), "A mismatched backup was ignored.");
        Check(File.ReadAllText(backup) == "external" && File.ReadAllBytes(path).SequenceEqual(prior), "A conflicting backup was overwritten.");
        File.WriteAllBytes(backup, prior);
        Refuses(() => journal.PauseForPublication(prepared!, () => File.WriteAllText(path, "different")),
            "A changed update record was overwritten at the publication boundary.");
        Check(File.ReadAllText(path) == "different", "The replacement was lost.");
        File.WriteAllBytes(path, prior);

        service.Migrate(plan.Id!, beforePublish: Prepare, saveCheckpoint: () => journal.PauseForPublication(prepared!));
        var current = journal.Read();
        Check(current != null && current.Id == prepared!.Id && current.Status == "paused" && current.ModelId == "chosen-model" &&
            current.Targets.Select(t => t.Id).OrderBy(id => id).SequenceEqual(Enumerable.Range(1, 4).Select(Id)) &&
            File.ReadAllBytes(backup).SequenceEqual(prior), "The confirmed update did not get its own four targets and a safe backup.");
        Refuses(() => journal.Resume(previous.Id, f.Store), "The prior job survived as an active authorization.");
        foreach (var target in prepared!.Targets)
        {
            var request = new InlineRequest();
            target.ReadForSend(f.Store, request, 0, 12000);
            Check(request.Selection.Contains("private line ") && f.Store.ApplyFormat(target.Id, target.Hash, target.Scope,
                target.Revision, target.RowHash, KnowledgeStore.ModeAuto, KnowledgeStore.AutoRetentionTurn, DateTimeOffset.UtcNow),
                "The migrated input was unavailable to the approved batch.");
        }
        Check(f.Store.List().Count(k => k.AutoRetention == KnowledgeStore.AutoRetentionTurn) == 4,
            "The update did not apply all four items.");
    }

    private static void NonKnowledgeLegacyUpdates(string parent)
    {
        var f = new Files(parent, "non-knowledge");
        Directory.CreateDirectory(f.Local);

        // 1. Legacy skill switches (single disabled array + version field).
        Directory.CreateDirectory(f.Data);
        var skillFile = SkillSwitchStore.FileOf(f.Data);
        File.WriteAllText(skillFile, new JObject { ["version"] = 1, ["disabled"] = new JArray("skill-a", "skill-b") }.ToString(Formatting.None));
        Refuses(() => new SkillSwitchStore(f.Data).Set("skill-c", false), "SkillSwitchStore must refuse overwriting legacy file.");

        // 2. Legacy project role under .omp/agents.
        var oldRoleDir = Path.Combine(f.Root, ".omp", "agents");
        Directory.CreateDirectory(oldRoleDir);
        File.WriteAllText(Path.Combine(oldRoleDir, "reviewer.md"), "---\nname: reviewer\n---\nReview code.");

        // 3. Old dataDirectory workspace files.
        var oldHistory = LegacyStoreUpdates.LegacyPath(f.Data, "agent-history", f.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(oldHistory)!);
        File.WriteAllText(oldHistory, "{\"version\":1,\"entries\":[]}");
        File.WriteAllText(Path.Combine(f.Data, "terminal-jobs.json"), "{\"jobs\":[]}");

        // 4. Legacy session folder ~/.omp/agent/sessions/<encoded> with a session lacking 256-byte title slot.
        var oldSessions = LegacyStoreUpdates.LegacySessionFolder(f.Root, f.Home);
        Directory.CreateDirectory(oldSessions);
        var sessionFile = Path.Combine(oldSessions, "s1.jsonl");
        File.WriteAllText(sessionFile, "{\"type\":\"session\",\"id\":\"s1\",\"cwd\":" + JsonConvert.SerializeObject(f.Root) + "}\n");

        var recent = new RecentSessionStore(f.Data, f.Root);
        Check(recent.Remember("s1", sessionFile, "First"), "Could not record the POMP session.");
        var oldIndex = LegacyStoreUpdates.LegacyPath(f.Data, "recent-sessions", f.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(oldIndex)!);
        File.Move(Path.Combine(f.Local, "recent-sessions.json"), oldIndex);

        // 5. Legacy chat-tabs.json containing antigravity-acp row.
        var tabFile = Path.Combine(f.Local, ConversationTabStore.FileName);
        File.WriteAllText(tabFile, new JObject
        {
            ["version"] = 1,
            ["main"] = "antigravity-acp:old-1",
            ["selected"] = "native-1",
            ["conversations"] = new JArray(
                new JObject { ["sessionId"] = "antigravity-acp:old-1", ["backend"] = "acp", ["partner"] = new JObject { ["kind"] = "main", ["id"] = null }, ["open"] = true },
                new JObject { ["sessionId"] = "native-1", ["partner"] = new JObject { ["kind"] = "team", ["id"] = "team-one" }, ["open"] = true }),
        }.ToString(Formatting.None));

        var plan = f.Service.Inspect();
        var view = plan.View(false, false)!;
        Check(plan.Id != null && !plan.NeedsModel, "Deterministic multi-store update must not require a model.");
        var cats = ((JArray)view["categories"]!).Select(c => (string)c["id"]!).ToHashSet(StringComparer.Ordinal);
        Check(cats.Contains("skillSwitches") && cats.Contains("projectRoles") && cats.Contains("workspaceFiles") && cats.Contains("sessions") && cats.Contains("chatTabs"),
            "Plan must include every detected legacy category.");

        var progressEvents = new List<KnowledgeMigrationService.Progress>();
        f.Service.Migrate(plan.Id!, p => progressEvents.Add(p));
        Check(progressEvents.Count > 0 && progressEvents.Last().Completed == progressEvents.Last().Total, "Progress must advance to total.");

        // Verify skill switches upgraded without version/disabled.
        var skillJson = JObject.Parse(File.ReadAllText(skillFile));
        Check(skillJson["version"] == null && skillJson["disabled"] == null && ((JArray)skillJson["off"]!).Count == 2,
            "Skill switches must upgrade to versionless {on, off}.");
        Check(File.Exists(Path.Combine(f.Data, "disabled-skills.backup.json")), "Skill switch backup missing.");

        // Verify project role moved and empty .omp removed.
        Check(File.Exists(Path.Combine(f.Project, "agents", "reviewer.md")) && !Directory.Exists(oldRoleDir),
            "Project role must move from .omp/agents to .pomp/agents.");

        // Verify old workspace files moved.
        Check(File.Exists(Path.Combine(f.Local, "agent-history.json")) && File.Exists(Path.Combine(f.Local, "terminal-jobs.json")),
            "Workspace files must move to .pomp/local.");

        // Verify sessions folder moved AND fixed 256-byte title slot was prepended in the same pass (no 2nd popup!).
        var movedSession = Path.Combine(f.Local, "sessions", "s1.jsonl");
        Check(File.Exists(movedSession), "Session folder must move to .pomp/local/sessions.");
        Check(!RecentSessionStore.NeedsTitleSlot(movedSession, f.Root), "Moved legacy session must get its 256-byte title slot in the same pass.");

        // Also verify merging when .pomp/local/sessions already exists AND standalone sessionTitles upgrade.
        Directory.CreateDirectory(LegacyStoreUpdates.LegacySessionFolder(f.Root, f.Home));
        File.WriteAllText(Path.Combine(LegacyStoreUpdates.LegacySessionFolder(f.Root, f.Home), "s2.jsonl"),
            new JObject { ["type"] = "session", ["id"] = "s2", ["cwd"] = f.Root, ["title"] = "Merged Legacy" }.ToString(Formatting.None) + "\n");
        Check(recent.Remember("s2", Path.Combine(oldSessions, "s2.jsonl"), "Second"), "Could not record the second POMP session.");
        var standaloneSession = Path.Combine(f.Local, "sessions", "s3.jsonl");
        File.WriteAllText(standaloneSession,
            new JObject { ["type"] = "session", ["id"] = "s3", ["cwd"] = f.Root, ["title"] = "Standalone Old" }.ToString(Formatting.None) + "\n");
        Refuses(() => new RecentSessionStore(f.Data, f.Root).RenameOffline(standaloneSession, "s3", "New"), "RenameOffline must refuse session without title slot.");
        var secondPlan = f.Service.Inspect();
        var secondCats = ((JArray)secondPlan.View(false, false)!["categories"]!).Select(c => (string)c["id"]!).ToHashSet(StringComparer.Ordinal);
        Check(secondPlan.Id != null && !secondPlan.NeedsModel && secondCats.Contains("sessions") && secondCats.Contains("sessionTitles"),
            "Existing sessions dir must still merge remaining legacy sessions and detect standalone missing title slots.");
        f.Service.Migrate(secondPlan.Id!);
        Check(File.Exists(Path.Combine(f.Local, "sessions", "s2.jsonl")) && !RecentSessionStore.NeedsTitleSlot(Path.Combine(f.Local, "sessions", "s2.jsonl"), f.Root),
            "Merged legacy session must exist with a valid title slot.");
        Check(!RecentSessionStore.NeedsTitleSlot(standaloneSession, f.Root), "Title slot upgrade must produce a valid 256-byte title slot.");

        // Verify empty v1 knowledge.json at canonical target upgrades locally without requiring an AI model.
        var emptyV1File = Path.Combine(f.Project, "knowledge.json");
        Directory.CreateDirectory(f.Project);
        File.WriteAllText(emptyV1File, new JObject { ["version"] = 1, ["entries"] = new JArray() }.ToString(Formatting.None));
        var emptyV1Plan = f.Service.Inspect();
        Check(emptyV1Plan.Id != null && !emptyV1Plan.NeedsModel, "Empty v1 knowledge.json must upgrade locally without an AI model.");
        f.Service.Migrate(emptyV1Plan.Id!);
        Check(!File.Exists(emptyV1File) && Directory.Exists(f.CurrentDir("project")), "Empty v1 knowledge.json must migrate cleanly into .pomp/knowledge directory.");

        // Verify chat-tabs cleaned with backup.
        var tabsJson = JObject.Parse(File.ReadAllText(tabFile));
        Check(tabsJson["main"]!.Type == JTokenType.Null && ((JArray)tabsJson["conversations"]!).Count == 1 && File.Exists(Path.Combine(f.Local, "chat-tabs.backup.json")),
            "Legacy chat tabs must be cleaned with backup.");

        Check(f.Service.Inspect().View(false, false) == null, "After all updates, inspection must be completely clean.");
    }

    private static void SharedSessionFolder(string parent)
    {
        var f = new Files(parent, "shared-session-folder");
        var shared = Directory.CreateDirectory(LegacyStoreUpdates.LegacySessionFolder(f.Root, f.Home)).FullName;
        var local = Path.Combine(f.Local, "sessions");
        var recent = new RecentSessionStore(f.Data, f.Root);
        string Journal(string id)
        {
            var path = Path.Combine(shared, id + ".jsonl");
            File.WriteAllText(path, new JObject { ["type"] = "session", ["id"] = id, ["cwd"] = f.Root }.ToString(Formatting.None) + "\n");
            return path;
        }

        var cli = Journal("cli");
        var cliLogs = Directory.CreateDirectory(Path.Combine(shared, "cli", "logs")).FullName;
        using var cliLock = new FileStream(cli, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Check(f.Service.Inspect().View(false, false) == null, "An untracked live CLI session triggered a POMP update.");
        var active = Journal("active");
        var idle = Journal("idle");
        var artifacts = Directory.CreateDirectory(Path.Combine(shared, "idle", "logs")).FullName;
        File.WriteAllText(Path.Combine(artifacts, "a.log"), "log");
        Check(recent.Remember("active", active, "") && recent.Remember("idle", idle, ""), "Could not record POMP sessions.");
        using (new FileStream(active, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            var plan = f.Service.Inspect();
            Check(plan.Issues.Count == 0 && plan.Other.Single().Count == 1, "A busy journal blocked an unrelated session.");
            f.Service.Migrate(plan.Id!);
            var index = File.ReadAllText(Path.Combine(f.Local, "recent-sessions.json"));
            Check(File.Exists(active) && !File.Exists(Path.Combine(local, "active.jsonl")) &&
                JObject.Parse(index)["entries"]!.Any(e => (string?)e["path"] == active), "A busy session reference was redirected.");
            Check(File.ReadAllText(Path.Combine(local, "idle", "logs", "a.log")) == "log" &&
                !Directory.Exists(Path.Combine(shared, "idle")) && Directory.Exists(cliLogs), "Moved the wrong session artifacts.");
        }
        f.Convert();
        Check(File.Exists(Path.Combine(local, "active.jsonl")) && f.Service.Inspect().View(false, false) == null,
            "Closing the writer did not restore the pending POMP session.");
        cliLock.Dispose();
        Check(File.Exists(cli) && Directory.Exists(cliLogs) && f.Service.Inspect().View(false, false) == null,
            "An unrelated closed CLI session became eligible for migration.");

        var mismatched = Journal("different");
        Check(recent.Remember("previous", mismatched, ""), "Could not set up a stale session reference.");
        var stale = f.Service.Inspect();
        Check(stale.Id == null && stale.Issues.ContainsKey("sessions") && File.Exists(mismatched),
            "An index entry authorized a different conversation.");
    }

    private static void MarkdownFormatAndHandEditChecks(string parent)
    {
        var f = new Files(parent, "markdown-format");

        // Existing application modes do not make a JSON file current Markdown.
        var korean = CurrentItem(31, "코딩 규칙", "project", "auto");
        korean["autoRetention"] = "turn";
        var reserved = CurrentItem(32, "CON", "project", "pinned");
        var dotStuff = CurrentItem(33, "Marker Test", "project", "manual");
        dotStuff["pieces"]![0]!["text"] = "Literal marker:\n<!-- pomp:piece {\"id\":\"fake\"} -->\n<!-- !pomp:summary {} -->";
        dotStuff["pieces"]![0]!["anchor"]!["hash"] = KnowledgeText.Hash((string)dotStuff["pieces"]![0]!["text"]!);
        Save(f.Current("project"), "knowledge", korean, reserved, dotStuff);
        var before = File.ReadAllBytes(f.Current("project"));

        var plan = f.Service.Inspect();
        Check(plan.Id != null && plan.NeedsModel && !plan.LocalOnly, "A JSON store with explicit modes still requires a confirmed model.");
        var publishedForAi = f.Service.Migrate(plan.Id!);
        Check(publishedForAi.Count == 3, "The model update omitted saved rows.");
        Check(!File.Exists(f.Current("project")) && File.Exists(f.Backup("project")) && before.SequenceEqual(File.ReadAllBytes(f.Backup("project"))),
            "Legacy knowledge.json must be backed up and removed after Markdown renewal.");
        Check(File.Exists(Path.Combine(f.CurrentDir("project"), "코딩-규칙.md")), "Korean knowledge name must produce readable slug filename.");
        Check(!File.Exists(Path.Combine(f.CurrentDir("project"), "con.md")), "Windows reserved device name CON must be mapped to safe fallback filename.");

        var loaded = f.Store.List();
        Check(loaded.Count == 3, "All 3 migrated Markdown knowledge items must load.");
        var markerLoaded = loaded.Single(k => k.Id == Id(33));
        Check(markerLoaded.Body.Contains("<!-- pomp:piece {\"id\":\"fake\"} -->") && markerLoaded.Body.Contains("<!-- !pomp:summary {} -->"),
            "Literal POMP markers inside code must round-trip losslessly.");

        // 2. Updating in same scope keeps the exact .md file path in place; moving scope writes destination and removes source.
        var origFile = f.Store.FileOf(Id(31));
        Check(File.Exists(origFile), "FileOf must return the exact .md path.");
        f.Store.Update(Id(31), 9, "코딩 규칙 v2", "#123456", "project", "auto", "session");
        Check(string.Equals(f.Store.FileOf(Id(31)), origFile, StringComparison.OrdinalIgnoreCase), "In-scope edit must preserve the existing .md file path.");
        f.Store.Update(Id(31), 10, "코딩 규칙 v2", "#123456", "user", "auto", "session");
        var movedFile = f.Store.FileOf(Id(31));
        Check(!File.Exists(origFile) && File.Exists(movedFile) && movedFile.StartsWith(f.CurrentDir("user"), StringComparison.OrdinalIgnoreCase),
            "Moving scope must write destination .md and remove source .md.");

        // 3. Hand-authored plain Markdown file (no frontmatter, no comments) in .pomp/knowledge/ loads cleanly.
        var handPath = Path.Combine(f.CurrentDir("project"), "hand-authored.md");
        File.WriteAllText(handPath, "# Team Notes\n\nAlways validate external inputs.\n", new UTF8Encoding(false));
        var withHand = f.Store.List().Single(k => string.Equals(k.File, handPath, StringComparison.OrdinalIgnoreCase));
        Check(withHand.Name == "hand-authored" && withHand.Mode == KnowledgeStore.ModeAuto && withHand.Body.Contains("Always validate external inputs."),
            "Hand-authored plain Markdown knowledge file must load cleanly.");

        // 4. VS changes in a linked block are reflected in both the body and editor line marks.
        var markerFile = f.Store.FileOf(Id(33));
        File.WriteAllText(markerFile, File.ReadAllText(markerFile).Replace("Literal marker:", "Edited in VS:"), new UTF8Encoding(false));
        var editedMarker = f.Store.Get(Id(33), 9);
        Check(editedMarker.Body.Contains("Edited in VS:") && editedMarker.Anchors.Single().Text.StartsWith("Edited in VS:", StringComparison.Ordinal) &&
            editedMarker.Anchors.Single().Hash == KnowledgeText.Hash(editedMarker.Anchors.Single().Text),
            "Hand-editing linked code in VS must remain valid.");

        // Invalid metadata with a clear body boundary is recoverable, but only after confirmation.
        const string damaged = "---\nmode: invalid-mode\nprivate: secret-header\n---\nBroken\n";
        File.WriteAllText(handPath, damaged, new UTF8Encoding(false));
        var intact = File.ReadAllBytes(markerFile);
        var repair = f.Service.Inspect();
        Check(repair.NeedsModel && repair.Files.Single().Rows.Count == 1 && File.ReadAllText(handPath) == damaged &&
            !repair.View(false, false)!.ToString().Contains("secret-header"), "Invalid metadata exposed data or bypassed model selection.");
        var fixedNote = f.Service.Migrate(repair.Id!).Single();
        Check(fixedNote.Body == "Broken" && File.ReadAllBytes(markerFile).SequenceEqual(intact) &&
            f.Service.Inspect().View(false, false) == null && f.Store.Get(fixedNote.Id, fixedNote.Revision).RowHash == fixedNote.RowHash,
            "Repair disclosed metadata, rewrote healthy Markdown, or changed the model target.");
        var hash = fixedNote.RowHash;
        var catalog = KnowledgeStorageLayout.Project(f.Data, f.Root).Directory!;
        var snapshot = catalog.Read();
        var edited = new JArray(snapshot.Rows);
        edited.Single(row => (string?)row["id"] == fixedNote.Id)["name"] = "stale rename";
        var staged = catalog.Stage(edited, snapshot);
        File.AppendAllText(handPath, "\n");
        var external = File.ReadAllBytes(handPath);
        Refuses(() => catalog.Apply(staged), "A file edited between staging and publication was overwritten.");
        Check(external.SequenceEqual(File.ReadAllBytes(handPath)), "The concurrent editor's exact bytes were lost.");
        Refuses(() => f.Store.Delete(fixedNote.Id, fixedNote.Revision, expectedHash: hash), "A stale delete discarded an external edit.");
        Check(File.Exists(handPath), "The edited file disappeared.");

        var longText = new string('a', 7999) + char.ConvertFromUtf32(0x20000) + new string('b', 18000);
        File.WriteAllText(handPath, longText);
        Check(f.Service.Inspect().Id == null && f.Store.List().Single(k => k.File == handPath).Body == longText &&
            File.ReadAllText(handPath) == longText, "A long Markdown file triggered an update, split a surrogate pair or changed on read.");
        const string badBoundary = "---\nmode: broken\n---\n<!-- pomp:piece {\"status\":\"candidate\"}\nprivate";
        File.WriteAllText(handPath, badBoundary);
        Check(f.Service.Inspect().Id == null && File.ReadAllText(handPath) == badBoundary,
            "A malformed candidate marker was promoted to approved source text.");
    }

    private static void LegacySavedContent(string parent)
    {
        var f = new Files(parent, "single-saved-body");
        var folder = Directory.CreateDirectory(f.CurrentDir("project")).FullName;
        var path = Path.Combine(folder, "mixed.md");
        var mixed = CurrentItem(1, "mixed", "project", "auto");
        mixed["autoRetention"] = "turn";
        ((JArray)mixed["pieces"]!).Add(new JObject { ["id"] = Id(2), ["text"] = "proposal", ["source"] = "agent", ["status"] = "candidate", ["createdAt"] = "2025" });
        const string saved = "`source.cs` lines 5–5:\n```\nprivate line 1\n```";
        var marker = "<!-- pomp:summary {\"sourceHash\":\"" + KnowledgeText.Hash(saved) + "\",\"createdAt\":\"2024\"} -->\n";
        mixed["use"] = "optimized";
        File.WriteAllText(path, LegacyMarkdown(mixed) +
            "\n" + marker + "replacement\n", new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(folder, "summary.md"), marker + "remaining text\n");
        File.WriteAllText(Path.Combine(folder, "empty.md"), "---\nuse: original\nmode: manual\n---\n");
        File.WriteAllText(Path.Combine(folder, "proposed.md"), marker + "unapproved\n<!-- pomp:piece {\"source\":\"agent\",\"status\":\"candidate\"} -->\nnot saved\n");
        var originals = Directory.GetFiles(folder, "*.md").ToDictionary(file => file, File.ReadAllBytes);
        var old = new JObject { ["text"] = "only JSON text", ["createdAt"] = "2023" };
        Save(f.Current("user"), "knowledge", new JObject { ["id"] = Id(5), ["name"] = "no array", ["optimized"] = old },
            new JObject { ["id"] = Id(6), ["name"] = "empty array", ["pieces"] = new JArray(), ["optimized"] = old });

        var plan = f.Service.Inspect();
        Check(plan.NeedsModel && plan.Files.Single(p => p.Slot.Kind == "project").Rows.Count == originals.Count &&
            f.Store.List().Count == 0 && originals.All(p => File.ReadAllBytes(p.Key).SequenceEqual(p.Value)),
            "Reading legacy Markdown disclosed or silently rewrote a dual-body file.");
        var approved = f.Service.Migrate(plan.Id!);
        var backups = Directory.GetFiles(Path.Combine(f.Local, "knowledge-backups"), "*.bak").Select(File.ReadAllBytes).ToList();
        Check(originals.Values.All(bytes => backups.Any(copy => copy.SequenceEqual(bytes))) && f.Service.Inspect().View(false, false) == null,
            "Legacy Markdown did not leave byte-exact backups or required another update.");
        var store = f.Store;
        var items = store.List();
        var item = store.Get(Id(1), 9);
        Check(item.RowHash == approved.Single(k => k.Id == item.Id).RowHash && item.Mode == "auto" && item.AutoRetention == "turn" &&
            item.Anchors.Single().Id == Id(501) && item.Proposals.Single().Id == Id(2) &&
            KnowledgeStore.BoundedItems(new[] { item }, 10, 8000).Single().Body == saved &&
            KnowledgeStore.RoleKnowledge(items, 10, 8000)["developer"].Single().Body == saved &&
            store.TeamKnowledgeItems("team-one", 10, 8000).Single().Body == saved, "A summary or proposal replaced the saved source in context.");
        Check(items.Single(k => k.Name == "proposed").IsCandidate && items.Single(k => k.Name == "empty").Body == "" &&
            items.Single(k => k.Name == "summary").Body == "remaining text" &&
            items.Count(k => k.Scope == "user" && k.Body == "only JSON text") == 2,
            "Conversion lost the only surviving text or promoted a proposal.");
        foreach (var k in items)
        {
            var markdown = File.ReadAllText(k.File);
            Check(!markdown.Contains("\nuse:") && !markdown.Contains("<!-- pomp:summary ") && !markdown.Contains("replacement"),
                "The exported Markdown still contains a second knowledge body.");
        }

        var stamp = new DateTimeOffset(2026, 2, 3, 4, 5, 6, TimeSpan.FromHours(9)).AddTicks(12345);
        var hash = KnowledgeText.Hash(saved);
        bool Apply(string source, string scope, int revision, string rowHash) =>
            store.ApplyFormat(item.Id, source, scope, revision, rowHash, "manual", "session", stamp);
        Check(!Apply(KnowledgeText.Hash("replacement"), item.Scope, 9, item.RowHash) &&
            !Apply(hash, "user", 9, item.RowHash) && !Apply(hash, item.Scope, 8, item.RowHash) &&
            !Apply(hash, item.Scope, 9, KnowledgeText.Hash("other file")) && Apply(hash, item.Scope, 9, item.RowHash),
            "Formatting accepted stale approval or failed to apply to the exact source.");
        var formatted = store.Get(item.Id, 10);
        Check(formatted.Mode == "manual" && formatted.AutoRetention == "session" && formatted.UpdatedAt == stamp.ToString("O") &&
            formatted.Body == saved && formatted.Proposals.Single().Text == "proposal" &&
            !Apply(hash, item.Scope, 9, item.RowHash), "Formatting changed the body, lost the recovery timestamp or applied twice.");
    }

    private static void EditSavedContent(string parent)
    {
        var f = new Files(parent, "edit-saved-body");
        var row = CurrentItem(1, "before", "project");
        var pieces = (JArray)row["pieces"]!;
        pieces.Add(new JObject { ["id"] = Id(2), ["text"] = "proposal", ["source"] = "agent", ["status"] = "candidate", ["createdAt"] = "2025" });
        pieces.Add(new JObject { ["id"] = Id(3), ["text"] = "second", ["source"] = "user", ["status"] = "saved", ["createdAt"] = "2025" });
        pieces.Add(new JObject { ["id"] = Id(4), ["text"] = "unchanged", ["source"] = "user", ["status"] = "saved", ["createdAt"] = "2025" });
        var path = Path.Combine(Directory.CreateDirectory(f.CurrentDir("project")).FullName, "before.md");
        var old = LegacyMarkdown(row);
        File.WriteAllText(path, old);
        var store = f.Store;
        var initial = store.Get(Id(1), 9);
        Check(initial.Body == "`source.cs` lines 5–5:\n```\nprivate line 1\n```\n\nsecond\n\nunchanged" &&
            initial.Proposals.Single().Text == "proposal" && f.Service.Inspect().Id == null && File.ReadAllText(path) == old,
            "Reading an existing multi-source Markdown note lost text, rewrote the file or required another update.");

        File.WriteAllText(initial.File, old.Replace("\nproposal\n", "\nexternal proposal\n"));
        var before = File.ReadAllBytes(initial.File);
        var current = store.Get(initial.Id, initial.Revision);
        void SaveEdits(string hash, string body) => store.Update(initial.Id, initial.Revision, "after", "#ABCDEF", "user", "auto", "turn", hash, body);
        Refuses(() => SaveEdits(initial.RowHash, "stale"), "A same-revision external edit was overwritten.");
        Refuses(() => store.ResolveProposal(initial.Id, 9, Id(501), false, current.RowHash), "A proposal action deleted a saved code link.");
        Check(File.ReadAllBytes(initial.File).SequenceEqual(before) && !Directory.Exists(f.CurrentDir("user")),
            "A rejected edit changed the name, scope or body.");
        var edited = "Start  \nsecond line\n\n`source.cs` lines 5–5:\n```\none\ntwo\n```\n\n" + new string('X', 9000) + "\n  end\n";
        SaveEdits(current.RowHash, edited.Replace("\n", "\r\n"));
        var changed = store.Get(initial.Id, 10);
        var markdown = File.ReadAllText(changed.File);
        Check(changed is { Name: "after", Color: "#ABCDEF", Scope: "user", Mode: "auto", AutoRetention: "turn" } &&
            changed.Roles.Single() == "developer" && changed.Teams.Single() == "team-one" && !File.Exists(path) &&
            changed.Anchors.Single() is { Path: "source.cs", StartLine: 5, EndLine: 5, Text: "one\ntwo" } &&
            changed.Proposals.Single() == new KnowledgeStore.Proposal(Id(2), "external proposal", null) &&
            changed.Body == edited && markdown.Contains(edited) && !markdown.Contains("<!-- pomp:piece") && !markdown.Contains("unchanged"),
            "One edit failed to preserve one continuous Markdown body, code links, assignments or unapproved suggestions.");
        store.ResolveProposal(changed.Id, 10, Id(2), true, changed.RowHash);
        var accepted = store.Get(initial.Id, 11);
        Check(accepted.Body == edited + "\nexternal proposal" && accepted.Proposals.Count == 0, "Acceptance didn't append to the saved body.");
        store.Update(accepted.Id, 11, accepted.Name, accepted.Color, accepted.Scope, expectedHash: accepted.RowHash, body: "");
        var cleared = store.Get(initial.Id, 12);
        Check(cleared.Body.Length == 0 && cleared.Anchors.Count == 0 && !File.ReadAllText(cleared.File).Contains("source.cs"),
            "Clearing the document left saved text or code links behind.");

        var proposed = store.Get(store.Propose("pending", "not approved").KnowledgeId, 1);
        store.Update(proposed.Id, 1, proposed.Name, proposed.Color, proposed.Scope, expectedHash: proposed.RowHash, body: "first saved");
        var withSaved = store.Get(proposed.Id, 2);
        Check(withSaved.Body == "first saved" && withSaved.Proposals.Single() == proposed.Proposals.Single(),
            "Adding the first saved text accepted or replaced a proposal.");
        store.ResolveProposal(withSaved.Id, 2, withSaved.Proposals.Single().Id, false, withSaved.RowHash);
        Check(store.Get(proposed.Id, 3).Body == "first saved" && !File.ReadAllText(proposed.File).Contains("not approved"),
            "Rejecting a suggestion changed the saved text or left rejected content in the file.");
    }

    private static void NamedDocumentTool(string parent)
    {
        var f = new Files(parent, "named-document");
        var host = new OfflineKnowledgeHost(f.Root, f.Data);
        var registry = new CustomToolRegistry();
        using var session = host.Session(new PompSessionOptions { UserHome = f.Home, UserTeamsDirectory = Path.Combine(f.Home, "teams") }, registry);
        host.Open(session, "doc");
        registry.TryGet("manage_knowledge", out var registered);
        var tool = (IPreparedHostTool)registered;
        IPreparedHostToolCall Prepare(JObject args) => tool.PrepareAsync(new HostToolInvocation("call", "tool", "manage_knowledge", args), default).GetAwaiter().GetResult();
        JObject Read(JObject args)
        {
            using var call = Prepare(args);
            var result = call.ExecuteAsync(default).GetAwaiter().GetResult();
            Check(!result.IsError, result.Content.Single().Text!);
            return JObject.Parse(result.Content.Single().Text!);
        }

        var body = new string('x', 11999) + char.ConvertFromUtf32(0x20000) + "\n\ntail";
        var store = f.Store;
        var id = store.Create("Named", null, "project", body);
        store.Propose("Named", "not approved");
        var first = Read(new JObject { ["action"] = "get", ["tag"] = "named" });
        var request = new JObject { ["action"] = "get", ["tag"] = "named", ["id"] = id, ["revision"] = first["revision"],
            ["rowHash"] = first["rowHash"], ["offset"] = first["nextOffset"] };
        var last = Read(request);
        Check((int?)first["nextOffset"] == 11999 && (string?)first["body"] + (string?)last["body"] == body &&
            last["nextOffset"]!.Type == JTokenType.Null && !first.ToString().Contains("not approved") && !last.ToString().Contains("not approved"),
            "A page split a Unicode scalar, missed text, or exposed an unapproved suggestion.");
        request.Remove("offset");
        request["action"] = "edit";
        request["text"] = "updated\n\n" + body;
        Read(request);
        var saved = store.Get(id, 3);
        Check(saved.Name == "Named" && saved.Body == (string)request["text"]! && saved.Proposals.Single().Text == "not approved",
            "A whole-document edit changed the tag or disclosed a pending suggestion.");
        request["action"] = "add";
        request["text"] = "appended";
        request["revision"] = saved.Revision;
        request["rowHash"] = saved.RowHash;
        using var approved = Prepare(request);
        File.AppendAllText(saved.File, "outside\n");
        Check(approved.ExecuteAsync(default).GetAwaiter().GetResult().IsError && File.ReadAllText(saved.File).EndsWith("outside\n", StringComparison.Ordinal),
            "An already prepared agent edit overwrote a same-revision VS change.");
        Refuses(() => Prepare(request).Dispose(), "A stale agent edit was offered for approval.");
    }

    private static void OrderedTurnContext(string parent)
    {
        var f = new Files(parent, "rules-before-knowledge");
        var host = new OfflineKnowledgeHost(f.Root, f.Data);
        using var session = host.Session(new PompSessionOptions { UserHome = f.Home, UserTeamsDirectory = Path.Combine(f.Home, "teams") });
        var rules = new RuleCatalog(f.Root, f.Home);
        rules.Create("project", "pinned", "", "pinned", "Pinned guidance.");
        rules.Create("project", "conditional", "", "auto", "When editing .cs files, avoid reflection.");
        rules.Create("project", "inactive", "", "disabled", "Disabled guidance.");
        var id = f.Store.Create("Example", null, "project", "Reference only.", mode: "auto", autoRetention: "turn");
        var file = Path.Combine(host.Open(session, "one"), PompSession.SessionKnowledgeFileName);
        var requests = new List<string>();
        string? atKnowledge = null;
        JObject? snapshotAtKnowledge = null;
        void Send(string prompt, Func<string, string?> respond)
        {
            requests.Clear();
            atKnowledge = null;
            snapshotAtKnowledge = null;
            OfflineKnowledgeHost.PrepareTurn(session, prompt, "Edit App.cs");
            session.SelectTurnContextAsync(f.Root, "one", prompt, (mode, json) =>
            {
                requests.Add(json);
                if (mode == "knowledge-select")
                {
                    atKnowledge = AcpPrompt(session);
                    snapshotAtKnowledge = JObject.Parse(File.ReadAllText(file));
                }
                return Task.FromResult(respond(mode));
            }, default).GetAwaiter().GetResult();
        }

        var bothIds = new JArray("rule:0", id).ToString();
        Send("first", _ => bothIds);
        Check(requests.Count == 2 && requests[0].Contains("When editing .cs files") && !requests[0].Contains("guidance.") &&
            !requests[0].Contains("Reference only.") && requests[1].Contains("Reference only.") && !requests[1].Contains("reflection"),
            "The rule and knowledge stages were reordered, mixed or included a pinned or disabled item.");
        Check(atKnowledge != null && atKnowledge.Contains("avoid reflection.") && atKnowledge.Contains("Pinned guidance.") && !atKnowledge.Contains("Reference only.") &&
            snapshotAtKnowledge?["rules"]?.Count() == 1 && snapshotAtKnowledge["items"]?.Count() == 0,
            "Rules were not finalized in both ACP and OMP background context before knowledge selection.");
        var prompt = AcpPrompt(session);
        Check(prompt.Contains("avoid reflection.") && prompt.Contains("Reference only.") && !prompt.Contains("Disabled guidance.") &&
            prompt.IndexOf("avoid reflection.", StringComparison.Ordinal) < prompt.IndexOf("Reference only.", StringComparison.Ordinal) &&
            prompt.IndexOf("Pinned guidance.", StringComparison.Ordinal) < prompt.IndexOf("Reference only.", StringComparison.Ordinal),
            "ACP did not place both rule types before reference knowledge.");
        var current = JObject.Parse(File.ReadAllText(file));
        Check(current["rules"]!.Count() == 1 && (string?)current["items"]!.Single()["body"] == "Reference only.", "OMP lost rules or knowledge.");

        Send("knowledge-timeout", mode => mode == "rule-select" ? bothIds : throw new TimeoutException());
        Check(AcpPrompt(session).Contains("avoid reflection.") && !AcpPrompt(session).Contains("Reference only.") &&
            JObject.Parse(File.ReadAllText(file))["rules"]?.Count() == 1, "A knowledge timeout discarded rules or reused old knowledge.");
        Send("rule-timeout", mode => mode == "rule-select" ? throw new TimeoutException() : bothIds);
        prompt = AcpPrompt(session);
        Check(!prompt.Contains("avoid reflection.") && prompt.Contains("Pinned guidance.") && prompt.Contains("Reference only.") &&
            JObject.Parse(File.ReadAllText(file))["rules"] == null, "A failed rule check suppressed knowledge or reused an old rule.");

        var delayed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        OfflineKnowledgeHost.PrepareTurn(session, "older", "Edit App.cs");
        var pending = session.SelectTurnContextAsync(f.Root, "one", "older", (mode, _) =>
            mode == "rule-select" ? delayed.Task : Task.FromResult<string?>(bothIds), default);
        Send("newer", _ => null);
        delayed.SetResult(bothIds);
        pending.GetAwaiter().GetResult();
        prompt = AcpPrompt(session);
        Check(!prompt.Contains("avoid reflection.") && !prompt.Contains("Reference only.") && prompt.Contains("Pinned guidance."),
            "A delayed rule selection contaminated a later request.");

        rules.SetMode("project", "conditional", rules.Document("project", "conditional").Hash, "disabled");
        Send("only-knowledge", _ => bothIds);
        Check(requests.Count == 1 && requests[0].Contains("Reference only.") && AcpPrompt(session).Contains("Pinned guidance."),
            "Pinned or disabled rules caused an unnecessary selector call.");
    }

    private static void RulesLeftOut(string parent)
    {
        var f = new Files(parent, "rules-left-out");
        var host = new OfflineKnowledgeHost(f.Root, f.Data);
        using var session = host.Session(new PompSessionOptions { UserHome = f.Home, UserTeamsDirectory = Path.Combine(f.Home, "teams") });
        var rules = new RuleCatalog(f.Root, f.Home);
        rules.Create("project", "style", "", "pinned", "Project style.");
        rules.Create("user", "style", "", "pinned", "Hidden user style.");
        rules.Create("user", "말투-규칙", "", "pinned", "User tone.");
        rules.Create("project", "topic", "", "auto", "Only for one topic.");
        rules.Create("project", "off", "", "disabled", "Disabled rule.");
        var one = Path.Combine(host.Open(session, "one"), PompSession.SessionKnowledgeFileName);
        JObject Command(string action, JObject? fields = null) => host.KnowledgeCommand(session, action, fields ?? new JObject());
        JObject Select(string id, bool on) => Command("selectRule", new JObject { ["id"] = id, ["on"] = on });
        string Shown(JObject view) => string.Join(" ", view["rules"]!.Select(r => (string)r["id"]! + ((bool)r["selected"]! ? "+" : "-")));
        string[] Excluded(string file) => JObject.Parse(File.ReadAllText(file))["excludedRules"]?.Select(r => (string)r!).ToArray() ?? Array.Empty<string>();

        var view = Command("refresh");
        Check(Shown(view) == "project:style+ project:topic+ user:말투-규칙+" && !view.ToString().Contains("Project style."),
            "The basket must list every enabled rule once, ticked: " + Shown(view));
        view = Select("project:style", false);
        Check(view["error"] == null && Shown(view) == "project:style- project:topic+ user:말투-규칙+" && Excluded(one).SequenceEqual(new[] { "project:style" }),
            "An unticked rule was not left out: " + view);
        var prompt = AcpPrompt(session);
        Check(prompt.Contains("User tone.") && !prompt.Contains("Project style.") && !prompt.Contains("Hidden user style."),
            "A rule left out reached the model, or the user's rule of the same name took its place.");

        var asked = 0;
        void Turn(string request)
        {
            asked = 0;
            OfflineKnowledgeHost.PrepareTurn(session, request, "One topic");
            session.SelectTurnContextAsync(f.Root, "one", request, (_, _) => { asked++; return Task.FromResult<string?>("{\"selected\":[\"rule:0\"]}"); }, default).GetAwaiter().GetResult();
        }
        Turn("with-topic");
        Check(asked == 1 && AcpPrompt(session).Contains("Only for one topic."), "An automatic rule was not offered.");
        Check(Select("project:topic", false)["error"] == null && !AcpPrompt(session).Contains("Only for one topic."), "A rule left out stayed for the running turn.");
        Turn("without-topic");
        Check(asked == 0 && !AcpPrompt(session).Contains("Only for one topic."), "A rule left out was still offered to the helper model.");

        // Another conversation has every rule; coming back restores the choice, also in a new host.
        var two = Path.Combine(host.Open(session, "two"), PompSession.SessionKnowledgeFileName);
        Check(Shown(Command("refresh")) == "project:style+ project:topic+ user:말투-규칙+" && Excluded(two).Length == 0, "A rule was left out of another conversation.");
        using (var later = host.Session(new PompSessionOptions { UserHome = f.Home, UserTeamsDirectory = Path.Combine(f.Home, "teams") }))
        {
            host.Open(later, "one");
            Check(Shown(host.KnowledgeCommand(later, "refresh", new JObject())) == "project:style- project:topic- user:말투-규칙+" && Excluded(one).Length == 2,
                "A reopened conversation took back its rules.");
        }

        host.Open(session, "one");
        Check(Select("project:missing", false)["error"] != null && Select("project:off", false)["error"] != null, "A missing or disabled rule was left out.");
        Check(Shown(Select("PROJECT:Style", true)) == "project:style+ project:topic- user:말투-규칙+" && AcpPrompt(session).Contains("Project style."), "A rule did not come back.");
        Select("project:topic", true);
        var stored = Path.Combine(f.Local, "rule-sessions.json");
        Check(Excluded(one).Length == 0 && !JObject.Parse(File.ReadAllText(stored))["selections"]!.Any(), "A conversation without exclusions kept a row.");
        var store = new RuleSelection(f.Data, f.Root);
        store.Set("one", "project:style", false);
        store.Copy("one", "branch");
        store.Remove("one");
        Check(store.Get("branch").Contains("project:style") && store.Get("one").Count == 0, "A branch lost the choice, or a deleted conversation kept it.");

        // A broken file never drops rules, and is never overwritten.
        File.WriteAllText(stored, "{broken");
        host.Open(session, "two");
        host.Open(session, "branch");
        var broken = Select("user:말투-규칙", false);
        Check(broken["error"] != null && Shown(broken) == "project:style+ project:topic+ user:말투-규칙+" && File.ReadAllText(stored) == "{broken",
            "An unreadable rule selection dropped a rule or was reset: " + broken);
    }

    private static void HandleRulesAndFileOpenChecks(string parent)
    {
        var f = new Files(parent, "rules-and-open");
        var host = new OfflineKnowledgeHost(f.Root, f.Data);
        var options = new PompSessionOptions { UserHome = f.Home, UserTeamsDirectory = Path.Combine(f.Home, "teams") };
        using var session = host.Session(options);
        host.Open(session, "one");

        // Rule content and application mode change independently; both must respect edits in VS.
        var created = host.RulesCommand(session, "create", new JObject
        {
            ["scope"] = "project",
            ["name"] = "api-guidelines",
            ["description"] = "API guidelines",
            ["body"] = "Validate every DTO.",
        });
        Check((bool?)created["ok"] == true, "Rules create failed: " + created);

        var read = host.RulesCommand(session, "read", new JObject { ["scope"] = "project", ["name"] = "api-guidelines" });
        Check((bool?)read["ok"] == true && read["document"]?["hash"] != null, "Rules read failed: " + read);
        var docHash = (string)read["document"]!["hash"]!;
        var catalog = new RuleCatalog(f.Root, f.Home);
        var form = (JObject)read["document"]!["form"]!;
        Check(form.Count == 2 && (string?)form["body"] == "Validate every DTO." && (string?)form["description"] == "API guidelines" &&
            catalog.View().Rules.Single().Mode == "auto" && catalog.BuildPromptRules().Length == 0, "New rule bypassed automatic selection.");
        var automatic = catalog.AutoCandidates().Single();
        const string reply = "{\"selected\":[\"rule:0\",\"rule:0\",\"rule:1\"]}";
        var selection = PompSession.RuleCandidates(new[] { automatic });
        var selected = selection.Select(reply, RuleCatalog.MaxRules).Select(rule => (rule.File, rule.Hash)).ToArray();
        Check(selected.Length == 1 && selection.Select("bad output", RuleCatalog.MaxRules).Count == 0,
            "Automatic rule selection accepted invalid or duplicate identifiers.");

        void Apply(string request) => session.SelectTurnContextAsync(f.Root, "one", request,
            (mode, _) => Task.FromResult<string?>(mode == "rule-select" ? reply : null), default).GetAwaiter().GetResult();
        var snapshot = Path.Combine(f.Data, "engine-one", PompSession.SessionKnowledgeFileName);
        JToken? Choices() => JObject.Parse(File.ReadAllText(snapshot))["rules"];
        OfflineKnowledgeHost.PrepareTurn(session, "sql", "Check the API");
        Apply("sql");
        Check((string?)Choices()?.Single()?["hash"] == docHash && (string?)Choices()?.Single()?["file"] == automatic.File &&
            AcpPrompt(session).Contains("Validate every DTO."), "Selected rule missing from OMP or ACP.");
        OfflineKnowledgeHost.PrepareTurn(session, "next", "/review");
        Apply("sql");
        Check(Choices() == null && !AcpPrompt(session).Contains("Validate every DTO."), "A late selection crossed turns.");
        Apply("next");
        OfflineKnowledgeHost.FinishTurn(session, "sql");
        Check(Choices() != null, "A late end cleared the following turn's rules.");
        OfflineKnowledgeHost.FinishTurn(session, "next");
        Check(Choices() == null && !AcpPrompt(session).Contains("Validate every DTO."), "Automatic rules persisted past the end of a turn.");
        OfflineKnowledgeHost.PrepareTurn(session, "switch", "review");
        Apply("switch");
        host.Open(session, "two");
        Apply("switch");
        Check(JObject.Parse(File.ReadAllText(Path.Combine(f.Data, "engine-two", PompSession.SessionKnowledgeFileName)))["rules"] == null,
            "A previous session's rule selection crossed conversations.");
        host.Open(session, "one");

        var updated = host.RulesCommand(session, "update", new JObject
        {
            ["scope"] = "project",
            ["name"] = "api-guidelines",
            ["expectedHash"] = docHash,
            ["description"] = "Updated API guidelines",
            ["mode"] = "pinned",
            ["body"] = "Validate every DTO strictly.",
        });
        Check((bool?)updated["ok"] == true, "Rules update failed: " + updated);

        var ruleHash = catalog.View().Rules.Single().Hash;
        bool Set(string mode, string hash) => (bool?)host.RulesCommand(session, "setMode", new JObject
            { ["scope"] = "project", ["name"] = "api-guidelines", ["mode"] = mode, ["expectedHash"] = hash })["ok"] == true;
        Check(!Set("disabled", docHash) && !Set("invalid", ruleHash) && AcpPrompt(session).Contains("Validate every DTO strictly."),
            "A stale or invalid request changed a pinned rule.");
        Check(Set("disabled", ruleHash) && catalog.AutoCandidates().Count == 0 && catalog.BuildPromptRules(selected).Length == 0,
            "Disabled rules must never reach the helper or prompt.");
        Check(Set("auto", ruleHash) && catalog.AutoCandidates().Count == 1 && catalog.BuildPromptRules(selected).Length == 0,
            "An old automatic choice applied to a revised rule.");
        Check(Set("pinned", ruleHash) && catalog.Document("project", "api-guidelines").Hash == ruleHash && Set("auto", ruleHash),
            "Mode changes modified the original Markdown.");

        host.OpenedDocuments.Clear();
        var openedRule = host.RulesCommand(session, "open", new JObject { ["scope"] = "project", ["name"] = "api-guidelines" });
        Check((bool?)openedRule["ok"] == true && host.OpenedDocuments.Count == 1 && host.OpenedDocuments[0].Path.EndsWith("api-guidelines.mdc", StringComparison.OrdinalIgnoreCase),
            "Rules open must open the .mdc file in VS editor.");

        var deleted = host.RulesCommand(session, "delete", new JObject { ["scope"] = "project", ["name"] = "api-guidelines", ["expectedHash"] = ruleHash });
        Check((bool?)deleted["ok"] == true && !Directory.EnumerateFiles(Path.Combine(catalog.DirectoryFor("project"), ".disabled")).Any(),
            "Rule deletion left a mode marker: " + deleted);

        // 2. Knowledge open and openAnchor open the .md file and anchored source file at the exact 1-based line.
        var knId = f.Store.Create("Core Architecture", null, "project", "private line 8",
            new KnowledgeStore.AnchorInput { Path = "source.cs", StartLine = 5, EndLine = 5 });
        host.OpenedDocuments.Clear();
        host.Command(session, "open", fields: new JObject { ["id"] = knId });
        Check(host.OpenedDocuments.Count == 1 && host.OpenedDocuments[0].Path.EndsWith("core-architecture.md", StringComparison.OrdinalIgnoreCase) && host.OpenedDocuments[0].Line == null,
            "Knowledge open must open the .md file in VS editor.");

        host.OpenedDocuments.Clear();
        host.Command(session, "openAnchor", fields: new JObject { ["path"] = "source.cs", ["line"] = 5 });
        Check(host.OpenedDocuments.Count == 1 && host.OpenedDocuments[0].Path.EndsWith("source.cs", StringComparison.OrdinalIgnoreCase) && host.OpenedDocuments[0].Line == 5,
            "Knowledge openAnchor must open the workspace source file at the exact 1-based line.");

        // Path traversal outside workspace must never open a document.
        host.OpenedDocuments.Clear();
        host.Command(session, "openAnchor", fields: new JObject { ["path"] = "../outside.cs", ["line"] = 1 });
        Check(host.OpenedDocuments.Count == 0, "openAnchor must refuse paths outside the workspace.");

        var original = f.Store.Get(knId, 1);
        var appended = host.KnowledgeCommand(session, "append", new JObject
        {
            ["id"] = knId, ["scope"] = "project", ["revision"] = 1, ["expectedHash"] = original.RowHash,
            ["anchor"] = new JObject { ["path"] = "source.cs", ["startLine"] = 2, ["endLine"] = 2 }, ["text"] = "selected();",
        });
        var linked = f.Store.Get(knId, 2);
        var expected = original.Body + "\n\n`source.cs` lines 7–7:\n```\nselected();\n```";
        Check(appended["error"] == null && linked.Body == expected && linked.Anchors.Last().StartLine == 7 &&
            (string?)appended["items"]!.Single(k => (string?)k["id"] == knId)["body"] == expected &&
            (string?)appended["items"]!.Single(k => (string?)k["id"] == knId)["rowHash"] == linked.RowHash &&
            File.ReadAllText(linked.File).Contains(expected), "Moving a code link changed or duplicated the saved text, or left a stale UI hash.");

        // 3. Explicit JSON null fields, untrimmed >40-char names, and unknown piece fields in KnowledgeImport.Body.
        var longName = "  " + new string('N', 45) + "  ";
        var imported = KnowledgeImport.Body(new JArray(new JObject
        {
            ["id"] = JValue.CreateNull(),
            ["name"] = longName,
            ["color"] = JValue.CreateNull(),
            ["mode"] = JValue.CreateNull(),
            ["use"] = JValue.CreateNull(),
            ["role"] = JValue.CreateNull(),
            ["team"] = JValue.CreateNull(),
            ["optimized"] = JValue.CreateNull(),
            ["createdAt"] = JValue.CreateNull(),
            ["updatedAt"] = JValue.CreateNull(),
            ["revision"] = JValue.CreateNull(),
            ["pieces"] = new JArray(new JObject
            {
                ["text"] = "Valid imported body.",
                ["source"] = JValue.CreateNull(),
                ["status"] = JValue.CreateNull(),
                ["anchor"] = JValue.CreateNull(),
                ["obsoletePieceMeta"] = "drop-me",
            }),
        }).ToString(Formatting.None), "project", "2026-01-01T00:00:00Z");
        Check(imported.Count == 1 && ((string)imported[0]!["name"]!).Length == KnowledgeStore.MaxNameChars &&
            (string?)imported[0]!["body"] == longName.Trim() + "\n\nValid imported body." && !imported.ToString().Contains("drop-me"),
            "KnowledgeImport.Body must ignore JSON nulls, trim long names, and drop unknown legacy piece fields.");

        // 4. User-scope secondary backups live under ~/.pomp/knowledge-backups, not inside ~/.pomp/knowledge.
        var userBackupRoot = new Files(parent, "user-backup-location");
        Save(userBackupRoot.Current("user"), "knowledge", CurrentItem(1, "old user", "user"));
        Save(userBackupRoot.V3Compat("user"), "knowledge", CurrentItem(1, "new user", "user"));
        var userPlan = userBackupRoot.Service.Inspect();
        Check(userPlan.Id != null, "Expected user migration plan.");
        userBackupRoot.Service.Migrate(userPlan.Id!);
        Check(Directory.Exists(Path.Combine(userBackupRoot.Home, ".pomp", "knowledge-backups")) &&
            !Directory.Exists(Path.Combine(userBackupRoot.CurrentDir("user"), "knowledge-backups")),
            "User-scope secondary backups must reside under ~/.pomp/knowledge-backups.");

        // 5. Delete(..., forRule: true) blocks candidate pieces and Assign(..., expectedHashes) blocks stale rowHash.
        f.Store.Propose(linked.Name, "proposal");
        var withCandidate = f.Store.Get(knId, 3);
        Refuses(() => f.Store.Delete(knId, withCandidate.Revision, withCandidate.RowHash, forRule: true),
            "Delete(forRule: true) must reject knowledge containing candidate pieces.");
        Refuses(() => f.Store.Assign("role", "developer", new[] { knId }, new[] { knId }, new JObject { [knId] = "stale-hash" }),
            "Assign must reject stale expectedHashes.");
    }
}
