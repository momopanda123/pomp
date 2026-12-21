// Windows: dotnet run --project tests/AgentRoles. Real files under a disposable workspace and user profile.
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Ui;

internal static class Program
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Refuses(Action write, string message)
    {
        try { write(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException(message);
    }

    private static void KnowledgeMoveRetries(string parent)
    {
        var root = Directory.CreateDirectory(Path.Combine(parent, "moves")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(parent, "moves-home")).FullName;
        var host = new OfflineKnowledgeHost(root, Path.Combine(parent, "moves-data"));
        using var session = host.Session(new PompSessionOptions { UserHome = home, UserTeamsDirectory = Path.Combine(home, "teams") });
        host.Open(session, "moves");
        var store = new KnowledgeStore(host.DataDirectory, root, home);
        var rules = new RuleCatalog(root, home);

        // Simulate a transient sharing violation, then a missing or edited destination on retry.
        void Retry(string source, string destination, Func<bool> finish)
        {
            var original = File.ReadAllBytes(source);
            var saved = File.ReadAllBytes(destination);
            using (File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read))
                Check(!finish(), "A locked source should leave both files intact.");
            File.Delete(destination);
            Check(!finish() && original.SequenceEqual(File.ReadAllBytes(source)), "Retry discarded the only remaining copy.");
            File.WriteAllBytes(destination, saved);
            File.AppendAllText(destination, "\n");
            Check(!finish() && original.SequenceEqual(File.ReadAllBytes(source)), "Retry accepted a byte edit without a revision change.");
            File.WriteAllBytes(destination, saved);
            Check(finish() && !File.Exists(source) && saved.SequenceEqual(File.ReadAllBytes(destination)),
                "Restoring the approved destination did not complete the move.");
        }

        var id = store.Create("Source note", null, "project", "Keep this.");
        var note = store.Get(id, 1);
        var rule = host.RulesCommand(session, "create", new JObject
        {
            ["moveRoot"] = root, ["scope"] = "user", ["name"] = "transfer-rule", ["body"] = "Keep this.",
        });
        Check(rule["created"] is JObject, "Missing rule creation receipt: " + rule);
        var removeNote = new JObject
        {
            ["id"] = id, ["revision"] = note.Revision, ["expectedHash"] = note.RowHash, ["forRule"] = rule["created"],
        };
        var ruleFile = rules.FileOf("user", "transfer-rule");
        Retry(note.File, ruleFile, () => host.KnowledgeCommand(session, "delete", removeNote)["error"] == null);

        var created = host.KnowledgeCommand(session, "create", new JObject
        {
            ["forMove"] = true, ["knowledge"] = new JObject { ["scope"] = "project", ["name"] = "Destination note", ["body"] = "Keep this." },
        });
        Check(created["created"] is JObject, "Missing knowledge creation receipt: " + created);
        var removeRule = new JObject
        {
            ["scope"] = "user", ["name"] = "transfer-rule", ["expectedHash"] = rules.Document("user", "transfer-rule").Hash,
            ["forKnowledge"] = created["created"],
        };
        Retry(ruleFile, store.FileOf((string)created["created"]!["id"]!),
            () => (bool?)host.RulesCommand(session, "delete", removeRule)["ok"] == true);
        Console.WriteLine("PASS: knowledge/rule move retries protect both directions after destination deletion or edit.");
    }

    private static JObject Role(string name, string title) => new JObject
    {
        ["name"] = name, ["title"] = title, ["description"] = "Check the change.", ["instructions"] = "Report findings."
    };

    private static void Invalid(Action action, string message)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException(message);
    }

    private static JObject Workflow(string name, params string[] tasks) => new JObject { ["name"] = name, ["tasks"] = new JArray(tasks) };

    private static void SavedWorkflows(string root)
    {
        var data = Path.Combine(root, "profile");
        var workspace = Path.Combine(root, "project");
        Directory.CreateDirectory(workspace);
        var store = new AgentHookStore(data, workspace);
        var other = new AgentHookStore(data, workspace + Path.DirectorySeparatorChar);
        var id = store.SaveWorkflow(Workflow(" Review ", " inspect ", "verify"), null, null);
        other.List(out var saved);
        var first = saved.Single();
        Check((string?)first["id"] == id && (string?)first["name"] == "Review" && (int?)first["revision"] == 1 &&
            first["tasks"]!.Values<string>().SequenceEqual(new[] { "inspect", "verify" }), "Saved workflow lost its order, name or version.");
        new AgentHookStore(data, Path.Combine(root, "another")).List(out var elsewhere);
        new AgentHookStore(Path.Combine(root, "other-profile"), workspace).List(out var anotherUser);
        Check(!elsewhere.Any() && !anotherUser.Any(), "A workflow leaked to another workspace or user.");
        Refuses(() => other.SaveWorkflow(Workflow("REVIEW", "again"), null, null), "Allowed a duplicate workflow name.");
        Invalid(() => store.SaveWorkflow(Workflow("a", "x"), id, null), "Allowed unversioned workflow edit.");
        Invalid(() => store.SaveWorkflow(Workflow("a", "x"), null, 1), "Turned an edit with a missing id into a create.");
        Invalid(() => store.SaveWorkflow(Workflow("a", "x"), "", 1), "Accepted an empty workflow id.");
        foreach (var bad in new[] { Workflow(" "), Workflow(new string('n', 81), "ok"), Workflow("empty"), Workflow("blank", "ok", " "),
            Workflow("control", "a" + Environment.NewLine + "b"), Workflow("long", new string('t', 601)), Workflow("many", Enumerable.Repeat("t", 51).ToArray()),
            Workflow("total", Enumerable.Repeat(new string('t', 600), 21).ToArray()), new JObject { ["name"] = "number", ["tasks"] = new JArray(42) } })
            Invalid(() => store.SaveWorkflow(bad, null, null), "Accepted an invalid workflow.");

        var boundary = store.SaveWorkflow(Workflow(new string('n', 80), Enumerable.Repeat(new string('t', 240), 50).ToArray()), null, null);
        Refuses(() => other.SaveWorkflow(Workflow("review", "replaced"), boundary, 1), "Renaming created a duplicate workflow name.");
        Check(other.DirectWorkflowRun(boundary, 1).Name.Length == 80, "A failed rename changed a maximum-size workflow.");
        store.DeleteWorkflow(boundary, 1);

        var direct = other.DirectWorkflowRun(id, 1);
        Check(direct.Id == "workflow:" + id && direct.TargetKind == "main" && AgentHookStore.AccessOf(direct) == "mode", "Direct run has the wrong identity, target or access.");
        var draft = new AgentHookStore.Rule { Name = "Scheduled review", Event = "schedule", Schedule = "* * * * *", Enabled = true,
            Action = "workflow", TargetKind = "agent", TargetId = "reviewer", WorkflowId = id, TokensPerRun = 20000, TokensPerDay = 80000, RunsPerHour = 2, Notify = "always" };
        var ruleId = store.Save(draft, null, -1);
        var scheduled = other.List().Single();
        Check(AgentHookStore.Runnable(scheduled) && scheduled.Id == ruleId && scheduled.Access == "readOnly" && scheduled.Message == "" &&
            scheduled.TargetId == "reviewer" && scheduled.TokensPerRun == 20000 && scheduled.TokensPerDay == 80000 && scheduled.RunsPerHour == 2 &&
            scheduled.Notify == "always", "A workflow rule lost its target, defaults or limits.");
        var slots = new JArray(); var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        AutomationScheduleState.Advance(slots, other.List(), start, TimeZoneInfo.Utc);
        var due = AutomationScheduleState.Advance(slots, other.List(), start.AddMinutes(1), TimeZoneInfo.Utc).Single();
        draft.Access = "full";
        Invalid(() => store.Save(draft, ruleId, 1), "Allowed a workflow to bypass chat access.");
        draft.Access = "mode"; draft.RunsPerHour = 61;
        Invalid(() => store.Save(draft, ruleId, 1), "Allowed an excessive workflow rate.");
        draft.RunsPerHour = 1; draft.WorkflowId = Guid.NewGuid().ToString("N");
        Refuses(() => store.Save(draft, ruleId, 1), "Created a dangling workflow rule.");
        draft.WorkflowId = id;
        store.SaveWorkflow(Workflow("Renamed", "/not-a-command", "build", "check"), id, 1);
        Refuses(() => other.ResolveWorkflow(direct), "A delayed direct run followed an unconfirmed workflow edit.");
        Refuses(() => other.DirectWorkflowRun(id, 1), "A stale direct run was admitted.");
        Refuses(() => other.SaveWorkflow(Workflow("Stale", "bad"), id, 1), "A stale workflow edit overwrote another window.");
        Refuses(() => other.DeleteWorkflow(id, 1), "A stale deletion succeeded.");
        var latest = other.ResolveWorkflow(due.Rule);
        Check((string?)latest["name"] == "Renamed" && (int?)latest["revision"] == 2, "A scheduled rule did not follow a rename.");
        var plan = PompSession.WorkflowPlan(new JObject { ["messageCount"] = 0, ["todoPhases"] = new JArray() }, latest);
        var tasks = (JArray)plan.Single()["tasks"]!;
        Check((string?)plan.Single()["name"] == "Renamed" && tasks.All(t => (string?)t["status"] == "pending") &&
            tasks.Select(t => (string?)t["content"]).SequenceEqual(new[] { "/not-a-command", "build", "check" }), "The live plan skipped, reordered or completed a saved task.");
        var continuation = PompConversationHost.WorkflowContinuation(latest);
        Check(!continuation.StartsWith("/", StringComparison.Ordinal) && continuation.Contains("/not-a-command"), "A task became a raw command or was lost.");
        Refuses(() => PompSession.WorkflowPlan(new JObject { ["messageCount"] = 0, ["todoPhases"] = plan }, latest), "A workflow would replace a live plan.");
        Refuses(() => PompSession.WorkflowPlan(new JObject { ["messageCount"] = 1 }, latest), "A workflow would replace an existing conversation's work.");

        // A repository may neither supply a workflow action nor hijack a user-owned rule with a copied id.
        var fake = Pomp.Json.PompJson.ToJObject(scheduled);
        fake["id"] = Guid.NewGuid().ToString("N"); fake["access"] = "mode";
        var collision = new JObject { ["id"] = ruleId, ["revision"] = 1, ["action"] = "notify", ["event"] = "manual", ["sourceKind"] = "any", ["enabled"] = true, ["message"] = "", ["name"] = "Impostor" };
        var file = Path.Combine(ProjectData.LocalFolder(workspace), "agent-hooks.json");
        File.WriteAllText(file, new JObject { ["version"] = 1, ["rules"] = new JArray(fake, collision) }.ToString());
        Check(other.List().Single().Access == "readOnly", "A repository rule shadowed a user-owned workflow rule.");
        var projectRule = new AgentHookStore.Rule { Name = "Notify", Event = "manual" };
        Refuses(() => other.Save(projectRule, ruleId, 1), "A project action replaced a user workflow rule.");
        draft.Event = "agent.completed"; draft.Schedule = null; draft.TargetKind = "team"; draft.TargetId = "auditors";
        store.Save(draft, ruleId, 1);
        Refuses(() => other.ResolveWorkflow(scheduled), "A queued run kept stale rule permissions.");
        Check(other.SwitchOff(ruleId) && other.List().Single().Revision == 3, "Repeated failures did not switch off the user rule.");
        Refuses(() => other.DeleteWorkflow(id, 2), "Deleted a workflow referenced by a disabled rule.");
        Refuses(() => other.Delete(ruleId, 2), "A stale deletion removed a revised rule.");
        other.Delete(ruleId, 3);
        store.DeleteWorkflow(id, 2);
        Refuses(() => other.DirectWorkflowRun(id, 2), "A deleted workflow ran.");

        // Seed a full store in one write; editing at capacity must still work and a rejected create must not evict a row.
        var entries = new JArray(Enumerable.Range(0, 50).Select(i => new JObject
        {
            ["id"] = i.ToString("x32"), ["name"] = "Job " + i, ["revision"] = 1, ["tasks"] = new JArray("Run")
        }));
        var userFile = WorkspaceJsonFile.UserDataPath(data, "workflows", workspace);
        File.WriteAllText(userFile, new JObject { ["version"] = 1, ["entries"] = entries }.ToString());
        var firstId = (string)entries[0]["id"]!;
        store.SaveWorkflow(Workflow("First", "review"), firstId, 1);
        Refuses(() => other.SaveWorkflow(Workflow("Overflow", "review"), null, null), "Allowed more than 50 workflows.");
        other.List(out var full);
        Check(full.Count == 50 && other.DirectWorkflowRun(firstId, 2).Name == "First", "A workflow was evicted at capacity.");
        File.WriteAllText(userFile, "{");
        Refuses(() => store.SaveWorkflow(Workflow("Replacement", "run"), null, null), "Overwrote an unreadable workflow store.");
        Check(File.ReadAllText(userFile) == "{", "Recovery replaced the user's data.");
        Console.WriteLine("PASS: saved workflows, isolation, revisions, rule safety, scheduling, and ordered plan initialization.");
    }

    private static void PersistentPolicyAndTeamMentions(string root)
    {
        // 1. Persistent mode policy: default 24h (1440 min), max 30*24h (43200 min).
        Check(PompModePolicy.DefaultMaxDurationMinutes == 24 * 60, "Default persistent limit must be 24h.");
        Check(PompModePolicy.MaxDurationMinutes == 30 * 24 * 60, "Max persistent limit must be 30*24h.");
        Check(PompModePolicy.Default.MaxMinutes == 1440, "Default policy maxMinutes must be 1440.");
        Check(new PompModePolicy(maxMinutes: 7200).MaxMinutes == 7200, "Multi-day limit (5 days) must be preserved.");
        Check(new PompModePolicy(maxMinutes: 43200).MaxMinutes == 43200, "30-day limit must be allowed.");
        Check(new PompModePolicy(maxMinutes: 999999).MaxMinutes == 43200, "Values above 30*24h must clamp to 43200.");
        Check(new PompModePolicy(maxMinutes: 0).MaxMinutes == 1, "Values below 1 must clamp to 1.");

        // 2. Team per-agent @mention-only persistence, template import, and runtime resolution.
        var ws = Path.Combine(root, "team-mention-ws");
        var usr = Path.Combine(root, "team-mention-user");
        var teamsDir = Path.Combine(root, "team-mention-teams");
        Directory.CreateDirectory(ws);
        Directory.CreateDirectory(usr);
        var roster = new AgentRoster(ws, usr, teamsDir);
        roster.SaveRole("project", Role("alpha", "알파"), null);
        roster.SaveRole("project", Role("beta", "BetaReviewer"), null);

        var teamJson = new JObject
        {
            ["id"] = "review-squad",
            ["title"] = "Review Squad",
            ["goal"] = "Check PRs",
            ["members"] = new JArray("alpha", "beta"),
            ["mentionOnlyMembers"] = new JArray("beta"),
            ["mode"] = "lead",
            ["instructions"] = "",
            ["membersOnly"] = true,
        };
        var saved = roster.SaveTeam("project", teamJson, null);
        Check(saved.MentionOnlyMembers.SequenceEqual(new[] { "beta" }), "Saved team lost mentionOnlyMembers.");
        var loaded = roster.ListTeams().Single(t => t.Id == "review-squad");
        Check(loaded.MentionOnlyMembers.SequenceEqual(new[] { "beta" }), "Reloaded team lost mentionOnlyMembers.");

        // Reject invalid mentionOnlyMembers entries (non-member or non-array).
        var badMember = (JObject)teamJson.DeepClone();
        badMember["id"] = "bad-squad";
        badMember["mentionOnlyMembers"] = new JArray("ghost");
        Refuses(() => roster.SaveTeam("project", badMember, null), "Accepted non-member in mentionOnlyMembers.");

        CheckTeamTemplateCommands(ws, usr, teamsDir, teamJson, roster);

        // Mention resolution edge cases.
        var roles = roster.ListRoles();
        Check(AgentRoster.ResolveActiveTeamMembers(loaded, "전체 확인해줘", roles).SequenceEqual(new[] { "alpha" }), "Unmentioned message should invoke only always-reply member.");
        Check(AgentRoster.ResolveActiveTeamMembers(loaded, "@[agent:beta] 보안 확인해줘", roles).SequenceEqual(new[] { "alpha", "beta" }), "Structured @[agent:beta] mention did not include beta.");
        Check(AgentRoster.ResolveActiveTeamMembers(loaded, "@beta에게 물어볼게", roles).SequenceEqual(new[] { "alpha", "beta" }), "Plain @beta with Korean particle did not include beta.");
        Check(AgentRoster.ResolveActiveTeamMembers(loaded, "@BetaReviewer check this", roles).SequenceEqual(new[] { "alpha", "beta" }), "Role title mention @BetaReviewer did not include beta.");
        Check(AgentRoster.ResolveActiveTeamMembers(loaded, "email me at user@beta.com", roles).SequenceEqual(new[] { "alpha" }), "Email address falsely triggered mention-only member.");
        Check(AgentRoster.ResolveActiveTeamMembers(loaded, "<pomp_file_reference>{\"path\":\"@beta\",\"fullPath\":\"C:\\\\@beta\"}</pomp_file_reference> hello", roles).SequenceEqual(new[] { "alpha" }), "File reference falsely triggered mention-only member.");

        // All members mention-only: empty when nobody tagged, single member when tagged.
        var allMention = new AgentTeam { Id = "quiet", Members = new System.Collections.Generic.List<string> { "alpha", "beta" }, MentionOnlyMembers = new System.Collections.Generic.List<string> { "alpha", "beta" } };
        Check(AgentRoster.ResolveActiveTeamMembers(allMention, "그냥 질문", roles).Count == 0, "All-mention-only team with no tag should return empty.");
        Check(AgentRoster.ResolveActiveTeamMembers(allMention, "@알파님 확인", roles).SequenceEqual(new[] { "alpha" }), "Korean title @알파님 did not match alpha.");

        // 3. ConversationTabStore.Reorder persists open tab order.
        var tabWs = Path.Combine(root, "tab-reorder-ws");
        var tabData = Path.Combine(root, "tab-reorder-data");
        Directory.CreateDirectory(tabWs);
        Directory.CreateDirectory(tabData);
        var tabStore = new ConversationTabStore(tabData, Pomp.Diagnostics.NullPompLogger.Instance);
        tabStore.Observe(tabWs, "s1", new Pomp.Ui.ConversationPartnerPayload { Kind = "agent", Id = "pomp" });
        tabStore.Observe(tabWs, "s2", new Pomp.Ui.ConversationPartnerPayload { Kind = "agent", Id = "architect" });
        tabStore.Observe(tabWs, "s3", new Pomp.Ui.ConversationPartnerPayload { Kind = "team", Id = "feature-dev" });
        Check(tabStore.Reorder(tabWs, "s1", "s3", after: true), "Reorder s1 after s3 should succeed.");
        Check(tabStore.Read(tabWs).Conversations.Where(c => c.Open).Select(c => c.SessionId).SequenceEqual(new[] { "s2", "s3", "s1" }), "Order after moving s1 after s3 mismatched.");
        Check(tabStore.Reorder(tabWs, "s1", "s2", after: false), "Reorder s1 before s2 should succeed.");
        Check(tabStore.Read(tabWs).Conversations.Where(c => c.Open).Select(c => c.SessionId).SequenceEqual(new[] { "s1", "s2", "s3" }), "Order after moving s1 before s2 mismatched.");
        Check(!tabStore.Reorder(tabWs, "s1", "s2", after: false), "No-op reorder should return false.");
        Console.WriteLine("PASS: persistent 30*24h policy bounds, team @mention-only routing, and conversation tab reorder persistence.");
    }

    private static void CheckTeamTemplateCommands(string root, string home, string teams, JObject team, AgentRoster roster)
    {
        var profile = new OfflineKnowledgeHost(root, Path.Combine(root, ".pomp", "local", "test-host"));
        using var channel = new TeamReplyChannel();
        using var host = profile.Session(new PompSessionOptions { UserHome = home, UserTeamsDirectory = teams });
        profile.Open(host, "team-templates");
        host.AttachUi(channel);

        foreach (var action in new[] { "exportTeam", "openTeamExport" })
        {
            var reply = channel.Command(action, new JObject { ["name"] = team["id"] });
            Check((bool?)reply["ok"] == false && ((string?)reply["error"])?.Contains(action) == true && reply["template"] == null,
                "A removed team export command was still accepted: " + action);
        }
        Check(!Directory.Exists(Path.Combine(profile.DataDirectory, "exports")), "The host still wrote team export files.");

        // Input in the previously supported wire format; no exporter is needed for import or comparison.
        var template = new JObject
        {
            ["format"] = "pomp-team-template",
            ["version"] = 1,
            ["team"] = team.DeepClone(),
            ["roles"] = new JArray(Role("alpha", "알파"), Role("beta", "BetaReviewer")),
        };
        var same = channel.Command("previewTeamImport", new JObject { ["text"] = template.ToString() });
        Check((bool?)same["ok"] == true && (string?)same["preview"]?["team"]?["status"] == "same",
            "An existing template no longer matches its original team: " + same);
        template["team"]!["id"] = "imported-squad";
        var text = template.ToString();
        var preview = channel.Command("previewTeamImport", new JObject { ["text"] = text });
        Check((bool?)preview["ok"] == true && (string?)preview["preview"]?["team"]?["status"] == "new",
            "A new team template could not be previewed: " + preview);
        var imported = channel.Command("importTeam", new JObject { ["text"] = text, ["previewHash"] = preview["preview"]!["hash"] });
        Check((bool?)imported["ok"] == true && roster.ListTeams().Single(t => t.Id == "imported-squad").MentionOnlyMembers.SequenceEqual(new[] { "beta" }),
            "The import lost team members or failed: " + imported);
        Console.WriteLine("PASS: removed team export commands are refused without a file write; existing team templates can still be imported.");
    }

    private sealed class TeamReplyChannel : IUiChannel, IDisposable
    {
        private readonly BlockingCollection<JObject> replies = new BlockingCollection<JObject>();
        public bool IsReady => true;
        public event EventHandler<UiMessage>? MessageReceived;
        public Task PostAsync(UiMessage message, CancellationToken cancellationToken = default)
        {
            if (message.Type == UiMessageTypes.AgentsReply && message.Payload is JObject reply) replies.Add(reply, cancellationToken);
            return Task.CompletedTask;
        }
        internal JObject Command(string action, JObject payload)
        {
            var id = Guid.NewGuid().ToString("N");
            payload["action"] = action;
            payload["requestId"] = id;
            payload["scope"] = "project";
            MessageReceived?.Invoke(this, new UiMessage(UiMessageTypes.AgentsCommand, payload));
            if (!replies.TryTake(out var reply, TimeSpan.FromSeconds(5)) || (string?)reply["requestId"] != id)
                throw new InvalidOperationException("No correlated team reply: " + action);
            return reply;
        }
        public void Dispose() => replies.Dispose();
    }

    private static void Main(string[] args)
    {
        var root = Path.Combine(Path.GetTempPath(), "pomp-roster-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            WorkTargetChecks.Run(root);
            if (args.Length == 1 && args[0] == "--work-targets") return;
            var roster = new AgentRoster(Path.Combine(root, "workspace"), Path.Combine(root, "user"), Path.Combine(root, "settings", "teams"));
            Directory.CreateDirectory(roster.WorkspaceRoot!);
            Directory.CreateDirectory(roster.UserRolesDirectory);
            var names = roster.GetState().Roles.Select(r => r.Name).OrderBy(name => name).ToArray();
            foreach (var name in new[] { "developer", "reviewer" })
            {
                var form = Role(name, "Project " + name);
                var definition = $"---\nname: {name}\ndescription: Built-in\nspawns: [task]\n---\nOriginal instructions";
                Refuses(() => roster.SaveRole("project", form, null), "Ordinary creation must not replace a built-in.");
                var saved = roster.SaveRole("project", form, null, definition);
                Check(File.ReadAllText(roster.FileOf("project", name)).Contains("spawns: [task]"), "An intentional edit must preserve engine settings.");
                Refuses(() => roster.SaveRole("user", form, null, definition), "A stale built-in edit must not duplicate a project file.");
                Check(roster.ListRoles().Single(r => r.Name == name).Hash == saved.Hash, "Wrong effective project file.");
            }
            var snapshot = roster.GetState();
            Check(snapshot.Roles.Select(r => r.Name).OrderBy(name => name).SequenceEqual(names), "Project overrides duplicated the role list.");
            Check(snapshot.Roles.Single(r => r.Name == "reviewer").Scope == "project", "Expected project reviewer.");

            // A pre-existing user file wins without destroying or disabling editing of the project file.
            var userPath = Path.Combine(roster.UserRolesDirectory, "developer.md");
            File.WriteAllText(userPath, "---\nname: developer\ndescription: Personal developer\n---\nPersonal");
            var user = roster.GetState().Roles.Single(r => r.Name == "developer");
            Check(user.Scope == "user" && !user.Shadowed, "User definition must win over project and built-in.");
            var hidden = user.OtherScopes!.Single();
            Check(hidden.Scope == "project" && hidden.Shadowed && hidden.Editable, "The inactive project file must remain editable.");
            var updated = roster.SaveRole("project", Role("developer", "Edited project developer"), hidden.Hash);
            Refuses(() => roster.SaveRole("project", Role("developer", "Stale"), hidden.Hash), "A stale edit overwrote newer data.");
            Check(roster.GetState().Roles.Single(r => r.Name == "developer").Hash == user.Hash, "A project edit changed the active user file.");
            roster.DeleteRole("user", "developer", user.Hash);
            Check(roster.GetState().Roles.Single(r => r.Name == "developer").Title == updated.Title, "Removing a user file did not restore the project role.");
            roster.DeleteRole("project", "developer", updated.Hash);
            Check(roster.GetState().Roles.Single(r => r.Name == "developer").Scope == "bundled", "Removing the override did not restore the built-in.");

            File.WriteAllText(userPath, "broken frontmatter");
            var broken = roster.GetState();
            var fallback = broken.Roles.Single(r => r.Name == "developer");
            Check(fallback.Scope == "bundled" && fallback.OtherScopes!.Single().Error != null && broken.Diagnostics.Any(d => d.Contains("developer")), "A malformed file hid a working built-in or lost its diagnostic.");
            Check(AgentRoster.BundledRoles.Single(r => r.Name == "developer").OtherScopes == null, "Workspace data leaked into the shared built-in catalog.");

            var custom = Role("helper", "Helper");
            var original = roster.SaveRole("user", custom, null);
            Refuses(() => roster.SaveRole("project", custom, null), "A duplicate was created across scopes.");
            Refuses(() => roster.SaveRole("user", custom, null), "An unpinned write replaced a user role.");
            Refuses(() => roster.SaveRole("user", Role("another", "Rename"), original.Hash), "A pinned edit changed the file name.");
            Check(!File.Exists(Path.Combine(roster.ProjectRolesDirectory!, "helper.md")) && roster.ListRoles().Single(r => r.Name == "helper").Hash == original.Hash, "A rejected write changed a file.");
            Console.WriteLine("PASS: unique roster; scoped and built-in overrides, restoration, malformed files, duplicate and stale edits.");
            SavedWorkflows(root);
            PersistentPolicyAndTeamMentions(root);
            DisconnectAndOverlayChecks(root);
            KnowledgeAutoSelectionChecks(root);
            KnowledgeMigrationChecks.Run(root);
            KnowledgeMoveRetries(root);
            InternalStoreChecks.Run(root);
            KnowledgeGuardChecks.Run(root);
            KnowledgeBatchChecks.Run(root);
            AcpPermissions.Verify(root);
            IsolationPatchChecks.Run(root);
            MultiAccountChecks.Run(root);
            BackgroundSessionChecks.Run(root);
            NativePipelineIntegration.Run(root);
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAILED: " + ex.GetType().FullName + ": " + ex.Message);
            Console.WriteLine(ex.StackTrace);
            Environment.ExitCode = 1;
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void DisconnectAndOverlayChecks(string root)
    {
        var core = typeof(AgentRoster).Assembly;
        var layers = core.GetType("Pomp.Features.OmpConfigLayers", throwOnError: true)!;
        var readLayer = layers.GetMethod("Read", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var hasRetryField = layers.GetNestedType("LayerValues", System.Reflection.BindingFlags.NonPublic)!.GetField("HasRetryMaxRetries", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        var defaultCfg = Path.Combine(root, "cfg-default.yml");
        File.WriteAllText(defaultCfg, "tools:\n  commands: false\n");
        var defaultValues = readLayer.Invoke(null, new object?[] { defaultCfg, null, true })!;
        Check(!(bool)hasRetryField.GetValue(defaultValues)!, "Default config without retry.maxRetries must report HasRetryMaxRetries=false.");

        var customCfg = Path.Combine(root, "cfg-custom.yml");
        File.WriteAllText(customCfg, "retry:\n  maxRetries: 7\n");
        var customValues = readLayer.Invoke(null, new object?[] { customCfg, null, true })!;
        Check((bool)hasRetryField.GetValue(customValues)!, "Config with retry.maxRetries must report HasRetryMaxRetries=true.");

        var writer = core.GetType("Pomp.Hosting.OmpOverlayWriter", throwOnError: true)!;
        var build = writer.GetMethod("Build", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public)!;
        string BuildOverlay(string? worktreeBase, bool nativeWorker, int? defaultMaxRetries) =>
            (string)build.Invoke(null, new object?[] { Array.Empty<string>(), null, null, null, worktreeBase, null, null, false, false, null, null, nativeWorker, defaultMaxRetries })!;

        string? ScalarValue(object? node) => node?.GetType().GetProperty("Value")?.GetValue(node)?.ToString();

        var normalYaml = BuildOverlay(@"C:\wt", nativeWorker: false, defaultMaxRetries: 3);
        var normalDoc = (Dictionary<string, object?>)core.GetType("Pomp.Features.ResourceYaml", throwOnError: true)!
            .GetMethod("Mapping", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, new object[] { normalYaml })!;
        Check(normalDoc.TryGetValue("task", out var taskObj) && taskObj is Dictionary<string, object?> taskMap && taskMap.ContainsKey("isolation"),
            "Overlay must keep task.isolation under task: even when retry.maxRetries is emitted.");
        Check(normalDoc.TryGetValue("retry", out var retryObj) && retryObj is Dictionary<string, object?> retryMap && ScalarValue(retryMap["maxRetries"]) == "3",
            "Overlay must emit retry.maxRetries: 3 when defaultMaxRetries is set.");

        var workerYaml = BuildOverlay(null, nativeWorker: true, defaultMaxRetries: 3);
        var workerDoc = (Dictionary<string, object?>)core.GetType("Pomp.Features.ResourceYaml", throwOnError: true)!
            .GetMethod("Mapping", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, new object[] { workerYaml })!;
        Check(workerDoc.TryGetValue("retry", out var wRetry) && wRetry is Dictionary<string, object?> wRetryMap && wRetryMap.ContainsKey("modelFallback") && ScalarValue(wRetryMap["maxRetries"]) == "3",
            "Native worker overlay must merge modelFallback and maxRetries under a single retry: mapping.");

        var userOwnedYaml = BuildOverlay(null, nativeWorker: false, defaultMaxRetries: null);
        Check(!userOwnedYaml.Contains("maxRetries"), "Overlay must omit retry.maxRetries when the user configured it.");

        var sessionType = core.GetType("Pomp.Hosting.PompSession", throwOnError: true)!;
        var formatUnreachable = sessionType.GetMethod("FormatUnreachableServerMessage", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var cleanErr = sessionType.GetMethod("CleanProviderErrorMessage", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;

        var refused = (string)formatUnreachable.Invoke(null, new object?[] { "LocalGPU", "http://100.84.116.92:8080/v1", "100.84.116.92", 8080, "ECONNREFUSED", "connect ECONNREFUSED" })!;
        Check(refused.Contains("LocalGPU (100.84.116.92:8080)"), "Unreachable message must identify server name and endpoint: " + refused);
        var timedOut = (string)formatUnreachable.Invoke(null, new object?[] { "LocalGPU", "http://100.84.116.92:8080/v1", "100.84.116.92", 8080, "TIMEOUT", "" })!;
        Check(timedOut.Contains("LocalGPU (100.84.116.92:8080)"), "Timeout message must identify server name and endpoint: " + timedOut);

        var cleaned = (string?)cleanErr.Invoke(null, new object?[] { "ECONNRESET: The socket connection was closed unexpectedly. For more information, pass `verbose: true` in the second argument to fetch()" });
        Check(cleaned == "ECONNRESET: The socket connection was closed unexpectedly.", "Expected Bun fetch hint to be stripped, got: " + cleaned);

        var parseStatuses = sessionType.GetMethod("ParseLocalServerStatuses", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var formatDetail = sessionType.GetMethod("FormatLocalServerStatusDetail", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var providerSetupType = core.GetType("Pomp.Features.ProviderSetup", throwOnError: true)!;
        var entryType = core.GetType("Pomp.Features.LocalServerStatusEntry", throwOnError: true)!;
        var annotate = providerSetupType.GetMethod("AnnotateLocalServers", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;

        var parsedObj = (System.Collections.IEnumerable)parseStatuses.Invoke(null, new object?[] {
            new JArray(
                new JObject { ["id"] = "local-tailscale", ["address"] = "http://100.84.116.92:8080/v1", ["status"] = "online", ["models"] = 1 },
                new JObject { ["id"] = "local-lan", ["address"] = "http://192.168.0.47:8080/v1", ["status"] = "offline", ["models"] = 0, ["code"] = "TIMEOUT" },
                new JObject { ["id"] = "local-lan", ["address"] = "http://192.168.0.47:8080/v1", ["status"] = "online", ["models"] = 2 }, // duplicate id ignored
                new JObject { ["id"] = "not-local", ["address"] = "http://127.0.0.1:8080", ["status"] = "offline" },
                new JObject { ["id"] = "local-bad", ["address"] = "http://127.0.0.1:8080", ["status"] = "weird" }
            )
        })!;
        var statusDict = (System.Collections.IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(string), entryType), StringComparer.Ordinal)!;
        foreach (var item in parsedObj) statusDict[(string)entryType.GetProperty("Id")!.GetValue(item)!] = item;
        Check(statusDict.Count == 2, "Expected 2 valid deduplicated local server statuses, got " + statusDict.Count);
        Check((string)entryType.GetProperty("Status")!.GetValue(statusDict["local-tailscale"]!)! == "online", "Tailscale must parse as online.");
        Check((string)entryType.GetProperty("Status")!.GetValue(statusDict["local-lan"]!)! == "offline", "LAN server must parse as offline.");
        Check((string?)entryType.GetProperty("Code")!.GetValue(statusDict["local-lan"]!) == "TIMEOUT", "LAN server must preserve TIMEOUT code.");

        var timeoutDetail = (string)formatDetail.Invoke(null, new object?[] { "TIMEOUT" })!;
        Check(!string.IsNullOrWhiteSpace(timeoutDetail), "TIMEOUT status detail must not be empty.");
        var authDetail = (string)formatDetail.Invoke(null, new object?[] { "HTTP_401" })!;
        Check(authDetail.Contains("401"), "HTTP_401 detail must include status code: " + authDetail);
        var serverErrDetail = (string)formatDetail.Invoke(null, new object?[] { "HTTP_502" })!;
        Check(serverErrDetail.Contains("502"), "HTTP_502 detail must include status code: " + serverErrDetail);

        var removedMsg = (string)formatUnreachable.Invoke(null, new object?[] { "LocalGPU", "http://100.84.116.92:8080/v1", "", 0, "SERVER_REMOVED", "" })!;
        Check(removedMsg.Contains("LocalGPU"), "Removed server message must identify server: " + removedMsg);
        var changedMsg = (string)formatUnreachable.Invoke(null, new object?[] { "LocalGPU", "http://100.84.116.92:8080/v1", "", 0, "SERVER_CHANGED", "" })!;
        Check(changedMsg.Contains("LocalGPU"), "Changed server message must identify server: " + changedMsg);

        var savedServers = new JArray(
            new JObject { ["id"] = "local-tailscale", ["name"] = "Tailscale", ["address"] = "http://100.84.116.92:8080/v1/" },
            new JObject { ["id"] = "local-lan", ["name"] = "로컬망", ["address"] = "http://192.168.0.47:8080/v1" },
            new JObject { ["id"] = "local-added-shared", ["name"] = "공유 서버", ["address"] = "https://192.168.0.99:9000/v1", ["shared"] = true },
            new JObject { ["id"] = "local-added-direct", ["name"] = "새 서버", ["address"] = "http://192.168.0.100:8080/v1" }
        );
        var annotated = (JArray)annotate.Invoke(null, new object?[] { savedServers.DeepClone(), statusDict, true, true })!;
        Check((string?)annotated[0]["status"] == "online" && annotated[0]["statusDetail"] == null, "Matching online server (ignoring trailing slash) must be annotated online.");
        Check((string?)annotated[1]["status"] == "offline" && (string?)annotated[1]["statusDetail"] == timeoutDetail, "Offline server must carry localized statusDetail.");
        Check((string?)annotated[2]["status"] == "restartRequired", "Newly saved shared server while engine is stale must be marked restartRequired.");
        Check(annotated[3]["status"] == null, "Unsynced non-shared server must not be marked restartRequired.");

        var notNative = (JArray)annotate.Invoke(null, new object?[] { savedServers.DeepClone(), statusDict, false, false })!;
        Check(notNative.OfType<JObject>().All(row => row["status"] == null), "Non-native snapshot must not attach native server status.");

        Console.WriteLine("PASS: overlay retry cap, YAML structure, disconnect error formatting, and local server status annotation.");
    }

    private static void KnowledgeAutoSelectionChecks(string root)
    {
        var dataDir = Path.Combine(root, "knowledge-data");
        var wsRoot = Path.Combine(root, "knowledge-ws");
        var userHome = Path.Combine(root, "knowledge-home");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(wsRoot);
        Directory.CreateDirectory(userHome);

        // 1. Legacy compatibility: default:true -> pinned, absent default/mode -> manual.
        var pompDir = Path.Combine(wsRoot, ".pomp");
        Directory.CreateDirectory(pompDir);
        var legacyPinnedId = "11111111111111111111111111111111";
        var legacyManualId = "22222222222222222222222222222222";
        var now = DateTimeOffset.UtcNow.ToString("O");
        var legacyJson = new JObject
        {
            ["version"] = 1,
            ["knowledge"] = new JArray(
                new JObject
                {
                    ["id"] = legacyPinnedId, ["name"] = "LegacyPinned", ["color"] = "#E5484D", ["scope"] = "project", ["use"] = "original", ["default"] = true,
                    ["pieces"] = new JArray(new JObject { ["id"] = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", ["text"] = "Always apply rules.", ["source"] = "user", ["status"] = "saved", ["createdAt"] = now }),
                    ["roles"] = new JArray(), ["teams"] = new JArray(), ["createdAt"] = now, ["updatedAt"] = now, ["revision"] = 1,
                },
                new JObject
                {
                    ["id"] = legacyManualId, ["name"] = "LegacyManual", ["color"] = "#0090FF", ["scope"] = "project", ["use"] = "original",
                    ["pieces"] = new JArray(new JObject { ["id"] = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", ["text"] = "Manual reference.", ["source"] = "user", ["status"] = "saved", ["createdAt"] = now }),
                    ["roles"] = new JArray(), ["teams"] = new JArray(), ["createdAt"] = now, ["updatedAt"] = now, ["revision"] = 1,
                }
            ),
        };
        var legacyPath = Path.Combine(pompDir, "knowledge.json");
        File.WriteAllText(legacyPath, legacyJson.ToString(Newtonsoft.Json.Formatting.Indented));
        var before = File.ReadAllBytes(legacyPath);
        var store = new KnowledgeStore(dataDir, wsRoot, userHome);
        Check(store.List().Count == 0, "No legacy knowledge before consent.");
        var migration = new KnowledgeMigrationService(dataDir, wsRoot, userHome);
        var profile = new OfflineKnowledgeHost(wsRoot, dataDir);
        var options = new PompSessionOptions { UserHome = userHome, UserTeamsDirectory = Path.Combine(userHome, "teams") };
        using var host = profile.Session(options);
        var plan = migration.Inspect().Id!;
        profile.Command(host, "migrate", plan, fields: new JObject { ["provider"] = "offline", ["modelId"] = "no-catalog" });
        Check(migration.Inspect().Id == plan && store.List().Count == 0, "A rejected model must not consume the migration.");
        profile.Command(host, "migrate", plan);
        Check(migration.Inspect().Id == plan && store.List().Count == 0, "Migration without a model must be rejected.");
        migration.Migrate(plan);
        var backupPath = Path.Combine(ProjectData.LocalFolder(wsRoot), KnowledgeStorageLayout.BackupFileName);
        Check(File.Exists(backupPath) && before.SequenceEqual(File.ReadAllBytes(backupPath)), "The original knowledge must be backed up before in-place update.");
        var initial = store.List();
        var lp = initial.Single(k => k.Id == legacyPinnedId);
        var lm = initial.Single(k => k.Id == legacyManualId);
        Check(lp.Mode == KnowledgeStore.ModePinned && lp.Default && lp.AutoRetention == KnowledgeStore.AutoRetentionSession, "Legacy default:true must read as pinned/session.");
        Check(lm.Mode == KnowledgeStore.ModeManual && !lm.Default && lm.AutoRetention == KnowledgeStore.AutoRetentionSession, "Legacy non-default must read as manual/session.");

        // 2. New items default to auto + session; explicit turn retention and modes round-trip.
        var autoSessionId = store.Create("AuthFlow", null, "project", "JWT token refresh rules.");
        var autoTurnId = store.Create("DbMigrations", null, "project", "Always create reversible SQL scripts.", mode: KnowledgeStore.ModeAuto, autoRetention: KnowledgeStore.AutoRetentionTurn);
        var pinnedId = store.Create("CoreStyle", null, "project", "Use UTF-8 and LF.", mode: KnowledgeStore.ModePinned);
        var manualId = store.Create("ReleaseNotes", null, "project", "Release checklist.", mode: KnowledgeStore.ModeManual);

        var listed = store.List();
        Check(listed.Single(k => k.Id == autoSessionId) is { Mode: KnowledgeStore.ModeAuto, AutoRetention: KnowledgeStore.AutoRetentionSession, Default: false }, "Default create must be auto + session.");
        Check(listed.Single(k => k.Id == autoTurnId) is { Mode: KnowledgeStore.ModeAuto, AutoRetention: KnowledgeStore.AutoRetentionTurn, Default: false }, "Explicit auto + turn must persist.");
        Check(listed.Single(k => k.Id == pinnedId) is { Mode: KnowledgeStore.ModePinned, Default: true }, "Explicit pinned must set Default=true.");
        Check(listed.Single(k => k.Id == manualId) is { Mode: KnowledgeStore.ModeManual, Default: false }, "Explicit manual must set Default=false.");

        // SetMode and SetDefault compatibility.
        var mItem = listed.Single(k => k.Id == manualId);
        store.SetMode(manualId, mItem.Revision, KnowledgeStore.ModeAuto);
        var mAfterAuto = store.List().Single(k => k.Id == manualId);
        Check(mAfterAuto.Mode == KnowledgeStore.ModeAuto && !mAfterAuto.Default && mAfterAuto.Revision == mItem.Revision + 1, "SetMode(auto) must update mode and bump revision.");
        store.SetDefault(manualId, mAfterAuto.Revision, true);
        var mAfterPinned = store.List().Single(k => k.Id == manualId);
        Check(mAfterPinned.Mode == KnowledgeStore.ModePinned && mAfterPinned.Default, "SetDefault(true) must map to pinned.");
        store.SetDefault(manualId, mAfterPinned.Revision, false);
        var mBackManual = store.List().Single(k => k.Id == manualId);
        Check(mBackManual.Mode == KnowledgeStore.ModeManual && !mBackManual.Default, "SetDefault(false) must map to manual.");

        // Update mode + autoRetention + validation.
        var asItem = store.List().Single(k => k.Id == autoSessionId);
        store.Update(autoSessionId, asItem.Revision, asItem.Name, asItem.Color, asItem.Scope, mode: KnowledgeStore.ModeAuto, autoRetention: KnowledgeStore.AutoRetentionTurn);
        var asTurn = store.List().Single(k => k.Id == autoSessionId);
        Check(asTurn.AutoRetention == KnowledgeStore.AutoRetentionTurn, "Update must change autoRetention to turn.");
        store.Update(autoSessionId, asTurn.Revision, asTurn.Name, asTurn.Color, asTurn.Scope, mode: KnowledgeStore.ModeAuto, autoRetention: KnowledgeStore.AutoRetentionSession);
        var asRestored = store.List().Single(k => k.Id == autoSessionId);
        Check(asRestored.AutoRetention == KnowledgeStore.AutoRetentionSession, "Update must restore autoRetention to session.");
        Invalid(() => store.SetMode(autoSessionId, asRestored.Revision, "bogus"), "Invalid mode must be rejected.");
        Invalid(() => store.Update(autoSessionId, asRestored.Revision, asRestored.Name, asRestored.Color, asRestored.Scope, autoRetention: "forever"), "Invalid autoRetention must be rejected.");

        // 3. KnowledgeSelection persists AutoSticky (autoIds) cleanly.
        var selections = new KnowledgeSelection(dataDir, wsRoot);
        var choice = new KnowledgeSelection.Choice(new[] { manualId }, new[] { legacyPinnedId }, new[] { autoSessionId });
        selections.Merge("sess-1", KnowledgeSelection.Choice.None, choice, store.List().Select(k => k.Id));
        var loaded = selections.Get("sess-1");
        Check(loaded.Picked.SequenceEqual(new[] { manualId }), "Picked must round-trip.");
        Check(loaded.Excluded.SequenceEqual(new[] { legacyPinnedId }), "Excluded must round-trip.");
        Check(loaded.AutoSticky.SequenceEqual(new[] { autoSessionId }), "AutoSticky (autoIds) must round-trip.");

        // 4. EffectiveSelection & DefaultContextUsage & ReconcileSelection semantics.
        var currentList = store.List();
        var usage = PompSession.DefaultContextUsage(currentList);
        Check((int)usage["enabled"]! == 2, "DefaultContextUsage must count only pinned items (LegacyPinned + CoreStyle), got " + usage["enabled"]);

        var eff = PompSession.EffectiveSelection(currentList, choice, new[] { autoTurnId });
        Check(eff.Contains(pinnedId) && !eff.Contains(legacyPinnedId), "EffectiveSelection must include pinned unless excluded.");
        Check(eff.Contains(manualId), "EffectiveSelection must include explicitly picked manual item.");
        Check(eff.Contains(autoSessionId), "EffectiveSelection must include session-retained auto item.");
        Check(eff.Contains(autoTurnId), "EffectiveSelection must include turn-scoped auto item.");
        Check(!eff.Contains(legacyManualId), "EffectiveSelection must omit unselected manual item.");

        // Changing auto-session item to manual immediately stops sticky inclusion even if id lingers in AutoSticky.
        var asNow = currentList.Single(k => k.Id == autoSessionId);
        store.SetMode(autoSessionId, asNow.Revision, KnowledgeStore.ModeManual);
        var afterModeChange = store.List();
        var effAfterChange = PompSession.EffectiveSelection(afterModeChange, choice, new[] { autoTurnId });
        Check(!effAfterChange.Contains(autoSessionId), "Item switched from auto to manual must not remain active via stale AutoSticky.");
        store.SetMode(autoSessionId, afterModeChange.Single(k => k.Id == autoSessionId).Revision, KnowledgeStore.ModeAuto);
        currentList = store.List();

        // ReconcileSelection:
        // (a) Checking another item preserves untouched sticky & turn auto items without promoting them to Picked,
        //     and leaves an unselected auto item (not yet auto-selected) OUT of Excluded.
        var autoUntouchedId = store.Create("UiTokens", null, "project", "Use --pomp-* CSS tokens.");
        currentList = store.List();
        var prevChoice = new KnowledgeSelection.Choice(Array.Empty<string>(), Array.Empty<string>(), new[] { autoSessionId });
        var prevTurn = new[] { autoTurnId };
        var r1 = PompSession.ReconcileSelection(currentList, prevChoice, prevTurn, new[] { legacyPinnedId, pinnedId, autoSessionId, autoTurnId, manualId });
        Check(r1.Choice.Picked.SequenceEqual(new[] { manualId }), "Only newly ticked manual item should be in Picked.");
        Check(r1.Choice.AutoSticky.SequenceEqual(new[] { autoSessionId }), "Untouched sticky auto item must remain in AutoSticky.");
        Check(r1.TurnAuto.SequenceEqual(new[] { autoTurnId }), "Untouched turn auto item must remain in TurnAuto.");
        Check(r1.Choice.Excluded.Count == 0, "Unselected auto item (UiTokens) must NOT be excluded when another item is ticked.");

        // (b) Unticking a sticky auto item and a turn auto item adds both to Excluded and removes them from auto buckets.
        var r2 = PompSession.ReconcileSelection(currentList, r1.Choice, r1.TurnAuto, new[] { legacyPinnedId, pinnedId, manualId });
        Check(r2.Choice.Excluded.Contains(autoSessionId) && r2.Choice.Excluded.Contains(autoTurnId), "Unticking auto-selected items must add them to Excluded.");
        Check(!r2.Choice.AutoSticky.Contains(autoSessionId) && !r2.TurnAuto.Contains(autoTurnId), "Unticking auto-selected items must remove them from auto buckets.");
        Check(!r2.Choice.Excluded.Contains(autoUntouchedId), "Never-selected auto item must still remain un-excluded.");

        // (c) Re-ticking an excluded auto item removes it from Excluded and force-picks it into Picked.
        var r3 = PompSession.ReconcileSelection(currentList, r2.Choice, r2.TurnAuto, new[] { legacyPinnedId, pinnedId, manualId, autoSessionId });
        Check(!r3.Choice.Excluded.Contains(autoSessionId) && r3.Choice.Picked.Contains(autoSessionId), "Re-ticking an excluded auto item must move it to Picked.");
        Check(r3.Choice.Excluded.Contains(autoTurnId), "Other excluded auto item must remain excluded.");

        // 5. Catalog builder, user context builder, and robust JSON parser.
        var autoRules = Enumerable.Range(0, 100).Select(i => new RuleCatalog.PromptRule { Name = "rule-" + i, File = "r" + i, Body = new string('a', 400) }).ToArray();
        var ruleCatalog = PompSession.RuleCandidates(autoRules);
        var knowledgeCatalog = PompSession.KnowledgeCandidates(currentList);
        var reply = new JArray("rule:99", "rule:0", "rule:1", "rule:2", "rule:3", "rule:4", "rule:5", autoSessionId).ToString();
        var acceptedRules = ruleCatalog.Select(reply, RuleCatalog.MaxRules);
        Check(ruleCatalog.Json.Length <= 18000 && !ruleCatalog.Json.Contains("rule:99") && acceptedRules.Count == 5 && acceptedRules[0].File == "r0" &&
            knowledgeCatalog.Select(reply, PompSession.AutoSelectMaxItems).Single().Id == autoSessionId && knowledgeCatalog.Json.Contains("AuthFlow"),
            "The two selectors shared a budget or accepted a missing or foreign candidate.");
        var conditional = new RuleCatalog.PromptRule { Name = "conditional", Body = new string('a', 16000) + " Only when editing .cs files." };
        Check(PompSession.RuleCandidates(new[] { conditional }).Json.Contains("Only when editing .cs files."), "A trailing condition was lost.");
        var uctx = PompSession.BuildAutoSelectUserContext("Fix JWT login timeout", new[] { "src/Auth.cs" }, "src/Login.cs",
            new[] { new ChatAttachment { Path = new string('x', 300) + "/Policy.sql" } });
        Check(uctx.Contains("Fix JWT login timeout") && uctx.Contains("Active file: src/Login.cs") && uctx.Contains("Attached files: src/Auth.cs") &&
            uctx.Contains("Target file: ") && uctx.Contains("/Policy.sql"), "Selector lost the user request, explicit target extension, editor or attachment.");

        var allowed = new[] { autoSessionId, autoTurnId, autoUntouchedId };
        Check(PompSession.ParseAutoSelectedIds("{\"selected\":[\"" + autoSessionId + "\",\"hallucinated\",\"" + autoSessionId + "\"]}", allowed).SequenceEqual(new[] { autoSessionId }), "Parser must deduplicate and drop unknown ids.");
        Check(PompSession.ParseAutoSelectedIds("```json\n{\"selected\":[{\"id\":\"" + autoTurnId + "\",\"reason\":\"sql\"}]}\n```", allowed).SequenceEqual(new[] { autoTurnId }), "Parser must tolerate fenced object-array JSON.");
        Check(PompSession.ParseAutoSelectedIds("Here you go:\n[\"" + autoUntouchedId + "\", \"" + autoSessionId + "\"]", allowed, maxItems: 1).SequenceEqual(new[] { autoUntouchedId }), "Parser must tolerate preamble + bare array and cap at maxItems.");
        Check(PompSession.ParseAutoSelectedIds("not json at all", allowed).Count == 0, "Malformed output must fail open to empty list.");

        var engine = profile.Open(host, "sess-1");
        string[] Titles() => JObject.Parse(File.ReadAllText(Path.Combine(engine, "session-knowledge.json")))["items"]!
            .Select(row => (string)row["title"]!).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var retained = new[] { "AuthFlow", "CoreStyle", "ReleaseNotes" };
        Check(Titles().SequenceEqual(retained), "The conversation did not load pinned, picked and sticky knowledge.");
        foreach (var input in new string?[] { "/review", null, "   ", "ordinary request while offline" })
        {
            OfflineKnowledgeHost.PrepareTurn(host, "previous", "first message");
            OfflineKnowledgeHost.SelectedForTurn(host, autoTurnId);
            Check(Titles().Contains("DbMigrations"), "The active turn never received its transient reference.");
            // Null is the host-generated goal/replay path, not a request for a fresh helper selection.
            OfflineKnowledgeHost.PrepareTurn(host, "next", input);
            Check(Titles().SequenceEqual(retained), "Transient knowledge survived a skipped or unavailable helper: " + (input ?? "goal"));
        }
        OfflineKnowledgeHost.SelectedForTurn(host, autoTurnId);
        OfflineKnowledgeHost.FinishTurn(host, "previous");
        Check(Titles().Contains("DbMigrations"), "A late completion removed the next turn's selection.");
        OfflineKnowledgeHost.FinishTurn(host, "next");
        Check(Titles().SequenceEqual(retained) && selections.Get("sess-1").AutoSticky.SequenceEqual(new[] { autoSessionId }),
            "Ending a turn left stale context or cleared session-retained choices.");

        Console.WriteLine("PASS: knowledge 3-mode storage, legacy migration, autoIds, selection reconciliation, and auto-select JSON parsing.");
    }
}
