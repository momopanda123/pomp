// Windows: dotnet run --project tests/AgentRoles. Real files under a disposable workspace and user profile.
using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using Pomp.Features;
using Pomp.Hosting;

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
        var userFile = WorkspaceJsonFile.OldPath(data, "workflows", workspace);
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

        // 2. Team per-agent @mention-only persistence, template export/import, and runtime resolution.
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

        // Template export & preview comparison preserves mentionOnlyMembers.
        var templates = new TeamTemplate(roster);
        var exported = templates.Export("project", "review-squad");
        Check(exported.Contains("mentionOnlyMembers") && exported.Contains("beta"), "Exported template dropped mentionOnlyMembers.");
        var samePreview = templates.Preview(exported, "project");
        Check((string?)samePreview["team"]?["status"] == "same", "Identical team with mentionOnlyMembers did not match as same.");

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

    private static void Main()
    {
        var root = Path.Combine(Path.GetTempPath(), "pomp-roster-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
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
            AcpPermissions.Verify(root);
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAILED: " + ex.GetType().FullName + ": " + ex.Message);
            Console.WriteLine(ex.StackTrace);
            Environment.ExitCode = 1;
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
