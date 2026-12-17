using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.AgentClients;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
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
        internal string Old(string scope) => Path.Combine(scope == "project" ? Project : User, "knowledge.json");
        internal string Current(string scope) => Path.Combine(scope == "project" ? Project : User, "knowledge.v3.json");
        internal string Sessions => Path.Combine(Local, "knowledge-sessions.v3.json");
        internal string Order => Path.Combine(Local, "knowledge-order.v3.json");
        internal IReadOnlyList<KnowledgeStore.Knowledge> Convert() => Service.Migrate(Service.Inspect().Id ?? throw new Exception("Missing update plan."));
    }

    private static string Id(int number) => number.ToString("x32");
    private static JObject Item(int n, string name, string scope = "project") => new JObject
    {
        ["id"] = Id(n), ["name"] = name, ["color"] = "#123456", ["scope"] = scope, ["use"] = "original", ["revision"] = 9,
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
        File.WriteAllText(file, new JObject { ["version"] = 1, [key] = new JArray(rows) }.ToString(Formatting.None), new UTF8Encoding(true));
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
        HalfDeferred(root, "user", "project");
        HalfDeferred(root, "project", "user");
        ConflictingCurrentIds(root);
        DamagedScope(root, "project", "user");
        DamagedScope(root, "user", "project");
        ScopedAssignments(root);
        LocalOnly(root);
        OlderStores(root);
        FailedAndConcurrent(root);
        Console.WriteLine("PASS: V3 consent, isolation, recovery, scoped selections, duplicate IDs/names, local-only and concurrent updates.");
    }

    private static void OfflineHost(string parent)
    {
        var f = new Files(parent, "offline-host");
        var shared = Item(8, "team rules"); shared["default"] = true;
        var chosen = Item(9, "my choice");
        Save(f.Old("project"), "knowledge", shared, chosen);
        Save(Path.Combine(f.Local, "knowledge-sessions.json"), "selections", Choice("one", Id(9), Id(8), Id(44)));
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
        Check(!File.Exists(f.Current("project")), "Wrong-root migration accepted.");
        profile.Command(first, "migrate", plan.Id);
        Check(!File.Exists(f.Current("project")), "Migration without a confirmed model must be rejected.");
        f.Service.Migrate(plan.Id!);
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
        Check(f.Store.Get(Id(9), 10).Pieces.Last().Anchor?.StartLine == 7 && f.Store.Get(Id(8), 9).Pieces.Count == 1,
            "Editor added lines to another identity.");
    }

    private static void DeferredAndRestored(string parent)
    {
        var f = new Files(parent, "old-only");
        var pinned = Item(1, "private pinned"); pinned["default"] = true;
        var turn = Item(2, "explicit"); turn["default"] = true; turn["mode"] = "auto"; turn["autoRetention"] = "turn";
        var manual = Item(3, "manual"); manual["default"] = false; manual["use"] = "optimized";
        manual["optimized"] = new JObject { ["text"] = "keep summary", ["sourceHash"] = KnowledgeText.Hash("an earlier version"), ["createdAt"] = "2024", ["model"] = "old/model" };
        var candidate = Item(4, "candidate"); candidate["pieces"]![0]!["status"] = "candidate"; candidate["mode"] = "pinned";
        var sticky = Item(5, "auto", "user"); sticky["mode"] = "auto";
        Save(f.Old("project"), "knowledge", pinned, turn, manual, candidate);
        Save(f.Old("user"), "knowledge", sticky);
        var oldSelection = Path.Combine(f.Local, "knowledge-sessions.json");
        Save(oldSelection, "selections", Choice("one", Id(3), Id(1), Id(5)), Choice("two", Id(4), Id(2), Id(2)));
        var before = new[] { oldSelection, f.Old("project"), f.Old("user") }.ToDictionary(path => path, File.ReadAllBytes);
        var prompts = new KnowledgeUpdatePrompts();
        var plan = f.Service.Inspect();
        var notice = prompts.State(f.Root, plan)!;
        Check((int?)notice["project"] == 4 && (int?)notice["user"] == 1 && notice["share"] == null && !notice.ToString().Contains("private"), "Plan disclosed previous content or lost counts.");
        prompts.Defer(plan.Id!);
        Check((bool?)prompts.State(f.Root, f.Service.Inspect())!["deferred"] == true && (bool?)new KnowledgeUpdatePrompts().State(f.Root, plan)!["deferred"] == false, "Later must last for this host only.");
        Check(!f.Service.PrepareLocal() && !File.Exists(f.Sessions) && f.Store.List().Count == 0, "Deferred items leaked or were copied automatically.");
        foreach (var session in new[] { "one", "two", "one" }) Refuses(() => f.Selection.Get(session), "Unresolved exclusions silently became empty.");
        Refuses(() => KnowledgeStore.OpenForAgent(f.Data, f.Root, f.Home, "auto", null, 0, null, out _), "Legacy data disclosed to agent.");
        Refuses(() => f.Store.Propose("new", "agent text"), "Proposal created a pending project store.");
        Check(!File.Exists(f.Current("project")) && !File.Exists(f.Current("user")), "A denied write shadowed the source.");
        var published = f.Service.Migrate(plan.Id!);
        var items = f.Store.List();
        Check(published.Count == 5 && items.Single(k => k.Id == Id(1)).Default && items.Single(k => k.Id == Id(2)) is { Mode: "auto", AutoRetention: "turn" }, "Explicit mode must beat the legacy default.");
        var m = items.Single(k => k.Id == Id(3));
        Check(m is { Mode: "manual", Revision: 9, Use: "optimized", UpdatedAt: "2025-05-05" } && m.Optimized?.Model == "old/model" && m.Optimized.Text == "keep summary" &&
            m.Roles.Single() == "developer" && m.Teams.Single() == "team-one" && m.Pieces.Single().Id == Id(503) && m.Pieces[0].Anchor?.Hash == KnowledgeText.Hash("private line 3"), "Lost original metadata.");
        Check(PompSession.EffectiveSelection(items, f.Selection.Get("one")).SequenceEqual(new[] { Id(3), Id(5) }) &&
            PompSession.EffectiveSelection(items, f.Selection.Get("two")).SequenceEqual(new[] { Id(1) }) &&
            !PompSession.EffectiveSelection(items, KnowledgeSelection.Choice.Unavailable).Any(), "Candidate, exclusion or transient selection leaked into context.");
        Check(KnowledgeStore.RoleKnowledge(items, 20, 24000)["developer"].All(row => row.Title != "candidate"), "Candidate leaked into role context.");
        Check(before.All(pair => File.ReadAllBytes(pair.Key).SequenceEqual(pair.Value)), "Migration modified a previous-generation file.");
        var version = File.ReadAllBytes(f.Current("project"));
        File.WriteAllText(f.Old("project"), "not valid anymore");
        Check(f.Service.Inspect().Id == null && version.SequenceEqual(File.ReadAllBytes(f.Current("project"))), "An old writer triggered reimport.");
        foreach (var k in items) f.Store.Delete(k.Id, k.Revision);
        Check(f.Store.List().Count == 0 && f.Service.Inspect().Files.Count == 0 && File.ReadAllText(f.Old("project")) == "not valid anymore", "Deletion resurrected old data or wrote to the old generation.");
        File.Delete(f.Current("project"));
        Save(f.Old("project"), "knowledge", pinned);
        Check(f.Service.Inspect().Issues.ContainsKey("project") && f.Service.Inspect().Id == null, "Missing completed target must require recovery.");
        Refuses(() => f.Store.Create("shadow", null, "project", null), "Missing completed file recreated.");
    }

    private static void HalfDeferred(string parent, string pending, string active)
    {
        var f = new Files(parent, "pending-" + pending);
        var store = f.Store;
        var a = store.Create("DB rules", null, active, new KnowledgeStore.PieceInput { Text = "existing" });
        var b = store.Create("second", null, active, null);
        var c = store.Create("third", null, active, null);
        var p = Item(11, "db RULES", pending);
        var q = Item(12, "pinned", pending); q["mode"] = "pinned";
        var r = Item(13, "sticky", pending); r["mode"] = "auto";
        Save(f.Old(pending), "knowledge", p, q, r);
        var snapshot = File.ReadAllBytes(f.Old(pending));
        Save(f.Sessions, "selections", Choice("s", Id(11), Id(12), Id(13)));
        Save(f.Order, "items", new[] { a, Id(11), b, Id(12), c, Id(13) }.Select(id => new JObject { ["id"] = id }).ToArray());
        Refuses(() => store.Create("new", null, pending, null), "Created into deferred scope.");
        Refuses(() => store.Update(a, 1, "DB rules", "#FFFFFF", pending, "original"), "Moved into deferred scope.");
        Refuses(() => KnowledgeStore.OpenForAgent(f.Data, f.Root, f.Home, "new", null, 0, pending, out _), "Agent prepared a deferred creation.");
        Check(store.Get(a, 1).Scope == active && !File.Exists(f.Current(pending)), "A failed move altered the source or destination.");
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
        Refuses(() => store.Create("Db Rules", null, active, new KnowledgeStore.PieceInput { Text = "wrong" }), "Ambiguous create guessed a row.");
        Refuses(() => KnowledgeStore.OpenForAgent(f.Data, f.Root, f.Home, "db rules", null, 0, null, out _), "Ambiguous tool read disclosed a row.");
        var selected = KnowledgeStore.OpenForAgent(f.Data, f.Root, f.Home, "db rules", Id(11), 9, null, out var target);
        var add = new KnowledgeStore.PieceInput { Text = "selected" };
        selected.AddPiece(target!.Id, target.Revision, add, "agent", "saved");
        Refuses(() => store.AddPiece(target.Id, target.Revision, add, "editor", "saved", pending), "Stale revision accepted.");
        Refuses(() => store.AddPiece(target.Id, 10, add, "editor", "saved", active), "Changed scope accepted.");
        Check(store.Get(a, 1).Pieces.Single().Text == "existing" && store.Get(target.Id, 10).Pieces.Last().Text == "selected" && snapshot.SequenceEqual(File.ReadAllBytes(f.Old(pending))), "Named duplicate or legacy file mutated.");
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
        Save(f.Current("project"), "knowledge", shared, CurrentItem(8, "safe", "project"));
        var approved = KnowledgeStore.OpenForAgent(f.Data, f.Root, f.Home, "safe", Id(8), 9, null, out _);
        Save(f.Current("user"), "knowledge", personal); // An interrupted move or checkout after preparation.
        var before = new[] { f.Current("project"), f.Current("user") }.ToDictionary(path => path, File.ReadAllBytes);
        var plan = f.Service.Inspect();
        var view = plan.View(false, false)!;
        Check(plan.Issues.ContainsKey("project") && plan.Issues.ContainsKey("user") && view["blocked"]!.Count() == 2 &&
            ((string)view["error"]!).Contains(KnowledgeStorageLayout.FileName) && !view.ToString().Contains("private copy"),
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
        Save(f.Current(active), "knowledge", CurrentItem(8, "usable", active, "manual"));
        Save(f.Old(broken), "knowledge", CurrentItem(9, "hidden", broken));
        f.Convert();
        var choice = Choice("one", Id(8), Id(9), Id(10));
        ((JArray)choice["ids"]!).Add(Id(11));
        Save(f.Sessions, "selections", choice);
        var choices = File.ReadAllBytes(f.Sessions);
        var prepared = KnowledgeStore.OpenForAgent(f.Data, f.Root, f.Home, "usable", Id(8), 9, null, out _);
        var damaged = f.Current(broken);
        File.WriteAllText(damaged, "{broken private contents");
        var original = File.ReadAllBytes(damaged);
        var store = f.Store;
        var plan = f.Service.Inspect();
        Check(plan.Issues.Keys.Single() == broken && plan.Id == null && store.List().Single().Scope == active,
            "A broken file masked the working scope or fell back to the old generation.");
        Refuses(() => prepared.Delete(Id(8), 9), "A stale approval survived damage to the other file.");
        Refuses(() => KnowledgeStore.OpenForAgent(f.Data, f.Root, f.Home, "usable", null, 0, null, out _), "Agent lookup accepted a partial catalog.");
        Refuses(() => store.Propose("hidden", "suggestion"), "A partial name search created a proposal.");
        Refuses(() => store.Update(Id(8), 9, "usable", "#FFFFFF", broken, "original"), "Move into a corrupt scope removed its source.");
        Refuses(() => store.Create("replacement", null, broken, null), "Creation overwrote a corrupt file.");

        var host = new OfflineKnowledgeHost(f.Root, f.Data);
        using var session = host.Session(new PompSessionOptions { UserHome = f.Home, UserTeamsDirectory = Path.Combine(f.Home, "teams") });
        var directory = host.Open(session, "one");
        var tag = session.ListKnowledge().Single();
        var lines = new KnowledgeDraft { FullPath = Path.Combine(f.Root, "source.cs"), StartLine = 7, EndLine = 7, Text = "selected();" };
        session.AddKnowledgeLinesAsync(tag, lines, default).GetAwaiter().GetResult();
        var chat = JObject.Parse(File.ReadAllText(Path.Combine(directory, "session-knowledge.json")));
        var roles = JObject.Parse(File.ReadAllText(Path.Combine(directory, "role-memory.json")));
        Check(store.Get(Id(8), 10).Pieces.Last().Text == lines.Text && ((string)chat["items"]!.Single()!["body"]!).Contains(lines.Text) &&
            (string?)roles["roles"]!["developer"]!.Single()!["title"] == "usable" && AcpPrompt(session).Contains(lines.Text),
            "The healthy scope was not editable or did not reach chat, role and ACP context.");
        Check(File.ReadAllBytes(damaged).SequenceEqual(original) && File.ReadAllBytes(f.Sessions).SequenceEqual(choices),
            "Editing a healthy scope replaced a damaged file or pruned its conversation choices.");

        File.Delete(damaged);
        Check(f.Service.Inspect().Issues.Keys.Single() == broken, "A missing completed target was no longer a recovery issue.");
        Refuses(() => store.Update(Id(8), 10, "usable", "#FFFFFF", broken, "original"), "A move recreated a missing completed file.");
        store.SetMode(Id(8), 10, "auto");
        Check(store.Get(Id(8), 11).Mode == "auto" && !File.Exists(damaged) && File.ReadAllBytes(f.Sessions).SequenceEqual(choices),
            "The remaining scope could not be edited independently after a completed file went missing.");
    }

    // Exercise the actual conversation prompt without launching an ACP process. The role has no notes of its own.
    private static string AcpPrompt(PompSession session)
    {
        using var client = new AcpClient(new SystemOmpProcessLauncher(), NullPompLogger.Instance, null);
        var brief = Activator.CreateInstance(typeof(PompSession).GetNestedType("AcpBrief", BindingFlags.NonPublic)!, nonPublic: true);
        var prompt = typeof(PompSession).GetMethod("AcpMainPrompt", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (string)prompt.Invoke(session, new object?[] { client, new AgentRole { Name = "reviewer" }, null, "one",
            new PompModePayload(), false, brief, null, null })!;
    }

    private static void ScopedAssignments(string parent)
    {
        var f = new Files(parent, "scoped-assignments");
        var added = CurrentItem(3, "newly selected", "project");
        added["roles"] = new JArray();
        added["teams"] = new JArray();
        Save(f.Current("project"), "knowledge", CurrentItem(1, "cleared", "project"), CurrentItem(2, "hidden", "project"), added);
        Save(f.Current("user"), "knowledge", CurrentItem(4, "also hidden", "user"));
        var user = File.ReadAllBytes(f.Current("user"));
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
            hidden.Roles.Single() == "developer" && hidden.Teams.Single() == "team-one" && user.SequenceEqual(File.ReadAllBytes(f.Current("user"))),
            "Role or team assignments outside the displayed checklist were changed.");
    }

    private static void LocalOnly(string parent)
    {
        var f = new Files(parent, "local-only");
        var received = Item(7, "from Git"); received["mode"] = "pinned";
        Save(f.Current("project"), "knowledge", received);
        var legacy = Path.Combine(f.Local, "knowledge-sessions.json");
        Save(legacy, "selections", Choice("s", Id(10), Id(7), Id(11)));
        Save(Path.Combine(f.Local, "knowledge-order.json"), "items", new JObject { ["id"] = Id(7) });
        var before = File.ReadAllBytes(legacy);
        var plan = f.Service.Inspect();
        Check(plan.LocalOnly && plan.Id == null && !File.Exists(f.Order) && !File.Exists(f.Sessions), "Inspection wrote files or requested 0-item consent.");
        Check(f.Service.PrepareLocal() && !File.Exists(f.Current("user")) && f.Selection.Get("s").Excluded.Single() == Id(7) && File.Exists(f.Order) && before.SequenceEqual(File.ReadAllBytes(legacy)), "Local-only restoration failed.");
        File.WriteAllText(f.Order, "!");
        Check(f.Service.Inspect().Issues.ContainsKey("knowledge-order") && !f.Service.PrepareLocal() && File.ReadAllText(f.Order) == "!", "Corrupt order silently restored.");
        var partial = new Files(parent, "local-partial");
        Save(partial.Order, "items");
        var empty = File.ReadAllBytes(partial.Order);
        Save(Path.Combine(partial.Local, "knowledge-order.json"), "items", new JObject { ["id"] = Id(7) });
        Save(WorkspaceJsonFile.OldPath(partial.Data, "knowledge-sessions", partial.Root), "selections", Choice("s", Id(3), Id(7), Id(11)));
        Check(partial.Service.PrepareLocal() && File.ReadAllBytes(partial.Order).SequenceEqual(empty) && partial.Selection.Get("s").Picked.Single() == Id(3) && !File.Exists(partial.Current("project")), "An empty V3 was not authoritative.");
    }

    private static void OlderStores(string parent)
    {
        var f = new Files(parent, "oldest");
        var source = WorkspaceJsonFile.OldPath(f.Data, "knowledge", f.Root);
        var entry = new JObject { ["id"] = Id(23), ["title"] = new string('X', 100), ["body"] = new string('Y', 8000), ["source"] = "agent", ["kind"] = "note", ["scope"] = "role", ["role"] = "developer", ["status"] = "candidate", ["createdAt"] = "1", ["updatedAt"] = "2", ["revision"] = 8 };
        Save(source, "entries", entry);
        var plan = f.Service.Inspect();
        Check((bool?)plan.View(false, false)!["share"] == true && !Directory.Exists(f.Local), "Old local data lacked sharing consent, or inspecting it wrote to the project.");
        var k = f.Convert().Single();
        Check(k.Id == Id(23) && k.IsCandidate && k.Roles.Single() == "developer" && k.Pieces.Last().Text.Length == 8000 && k.Pieces.First().Text.Length == 100 && File.Exists(source) &&
            k.Pieces.Last().Id == (string?)plan.Files.Single().Rows[0]!["pieces"]![1]!["id"], "V1 conversion lost text, role, identity or approval state.");
        var newer = new Files(parent, "priority");
        Save(WorkspaceJsonFile.OldPath(newer.Data, "knowledge-v2", newer.Root), "knowledge", Item(1, "earlier"));
        Save(Path.Combine(newer.Local, "knowledge.json"), "knowledge", Item(2, "local"));
        Check(newer.Service.Inspect().Files.Single().Share && newer.Convert().Single().Id == Id(2), "Older generations were merged or local sharing was hidden.");
    }

    private static void FailedAndConcurrent(string parent)
    {
        var f = new Files(parent, "failure");
        var old = f.Old("project");
        File.WriteAllText(old, "{bad private text");
        Check(f.Service.Inspect().Issues.ContainsKey("project") && !f.Service.Inspect().View(false, false)!.ToString().Contains("private"), "Corrupt source accepted or disclosed.");
        File.WriteAllText(old, new string('X', KnowledgeStore.MaxBytes + 1));
        Check(f.Service.Inspect().Issues.ContainsKey("project") && !File.Exists(f.Current("project")), "Oversized source became empty.");
        var malformed = Item(1, "bad"); malformed["mode"] = "other";
        Save(old, "knowledge", malformed);
        Check(f.Service.Inspect().Issues.ContainsKey("project"), "Unknown mode was coerced.");
        var newer = Path.Combine(f.Project, "knowledge.v4.json");
        File.Delete(old); Save(newer, "knowledge");
        Check(f.Service.Inspect().Issues.ContainsKey("project"), "Future generation treated as empty.");
        Refuses(() => f.Store.Create("new", null, "project", null), "Future generation allowed an empty shadow.");
        File.Delete(newer);
        Save(old, "knowledge", Item(1, "one"));
        var stale = f.Service.Inspect().Id!;
        File.AppendAllText(old, "\n");
        Refuses(() => f.Service.Migrate(stale), "Plan ignored a byte-level change.");
        Check(!File.Exists(f.Current("project")), "Stale consent published a file.");
        var id = f.Service.Inspect().Id!;
        var attempts = new[] { Task.Run(() => f.Service.Migrate(id)), Task.Run(() => f.Service.Migrate(id)) };
        Task.WaitAll(attempts);
        Check(attempts.Sum(t => t.Result.Count) == 1 && f.Store.List().Single().Name == "one", "Concurrent conversion published or authorized a duplicate.");
        var current = File.ReadAllBytes(f.Current("project"));
        var project = KnowledgeStorageLayout.Project(f.Data, f.Root);
        project.Record("creating:" + new string('1', 64)); // Power loss between publishing the project and marking it complete.
        Save(f.Old("user"), "knowledge", Item(2, "two", "user"));
        var personal = KnowledgeStorageLayout.User(f.Home);
        personal.Record("creating:" + new string('2', 64));
        Check(f.Service.PrepareLocal() && f.Convert().Single().Scope == "user" && File.ReadAllBytes(f.Current("project")).SequenceEqual(current), "Restart replaced a completed file or missed the unfinished scope.");
        File.WriteAllText(f.Current("user"), "broken");
        Check(f.Service.Inspect().Issues.ContainsKey("user") && f.Service.Inspect().Id == null, "Corrupt V3 fell back.");
        Refuses(() => f.Store.Create("discard", null, "user", null), "Corrupt V3 overwritten.");
        Check(File.ReadAllText(f.Current("user")) == "broken", "Unrecoverable file was changed.");
    }
}
