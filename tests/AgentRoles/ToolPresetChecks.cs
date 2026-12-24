using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Tools;
using Pomp.Ui;

/// <summary>Tool presets: every role that links to a saved preset follows it, nothing else changes, and a refusal writes nothing.</summary>
internal static class ToolPresetChecks
{
    internal static void Run(string sandbox)
    {
        var home = Directory.CreateDirectory(Path.Combine(sandbox, "home")).FullName;
        var workspace = Directory.CreateDirectory(Path.Combine(sandbox, "workspace")).FullName;
        var roster = new AgentRoster(workspace, home, Path.Combine(sandbox, "teams"));
        var known = new[] { "read", "grep", "edit", "bash" };
        void That(bool ok, string what) { if (!ok) throw new InvalidOperationException("Tool presets: " + what); }
        void Refused(Action act, string what)
        {
            try { act(); } catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("Tool presets: not refused: " + what);
        }
        ToolPreset Preset(string name) => roster.GetState().ToolPresets.Single(p => p.Name == name);
        AgentRole Role(string name) => roster.GetState().Roles.Single(r => r.Name == name);
        JObject Form(string name, string? preset, string tools = "custom") => new JObject
            { ["name"] = name, ["title"] = name, ["description"] = "Fixture", ["instructions"] = "Body", ["tools"] = tools, ["toolsPreset"] = preset };
        string ProjectFile(string name) => Path.Combine(workspace, ".pomp", "agents", name + ".md");
        string UserFile(string name) => Path.Combine(home, ".omp", "agent", "agents", name + ".md");
        string EngineCopy(string name) => File.ReadAllText(Path.Combine(workspace, ".pomp", "local", "engine-plugin", "agents", name + ".md"));

        roster.SaveToolPreset(" 검토용 ", new[] { "read", "grep" }, known, null);
        Refused(() => roster.SaveToolPreset("검토용", new[] { "read" }, known, null), "a second preset of one name");
        Refused(() => roster.SaveToolPreset("빈 프리셋", Array.Empty<string>(), known, null), "a preset without tools");
        Refused(() => roster.SaveToolPreset(new string('a', 41), known, known, null), "a long name");
        foreach (var builtin in new[] { "기본", "읽기 도구", "default", "Read tools" })
            Refused(() => roster.SaveToolPreset(builtin, known, known, null), "the name of a built-in preset");
        That(!File.Exists(Path.Combine(workspace, ".pomp", "tool-presets.json")), "a preset was written into the project");

        roster.SaveRole("project", Form("linked", "검토용"), null);
        roster.SaveRole("project", Form("other", null, "all"), null);
        roster.SaveRole("user", Form("personal", "검토용"), null);
        Refused(() => roster.SaveRole("project", Form("stray", "없는 프리셋"), null), "an unknown preset");
        That(!File.Exists(ProjectFile("stray")), "a refused role left a file");
        That(new[] { ProjectFile("linked"), UserFile("personal") }.All(file => File.ReadAllText(file).Contains("tools: [\"grep\",\"read\"]")), "a role did not take the preset's tools");
        That(Role("linked").ToolsPreset == "검토용" && Role("personal").ToolsPreset == "검토용" && Role("other").ToolsPreset == null, "the links in the state");

        // A role saved with the read tools before presets existed is on the built-in read preset without a rewrite.
        File.WriteAllText(ProjectFile("old-reader"), "---\nname: old-reader\ndescription: Fixture\ntools: [\"read\", \"find\", \"grep\", \"glob\", \"lsp\", \"yield\"]\n---\nBody\n");
        That(Role("old-reader").Tools == "readOnly" && Role("old-reader").ToolsPreset == null, "an old read-only role left the read preset");

        // Keys POMP does not know, their nested lines, the body and the line endings stay byte for byte.
        var text = File.ReadAllText(ProjectFile("linked")).Replace("\r\n", "\n")
            .Replace("\n---\nBody", "\noutput:\n  tools: nested\nspawns: \"*\"\n---\nBody\ntools: in the body");
        File.WriteAllText(ProjectFile("linked"), text);
        var otherBefore = File.ReadAllText(ProjectFile("other"));
        roster.SaveToolPreset("검토용", new[] { "read", "edit" }, known, Preset("검토용").Hash);
        That(File.ReadAllText(ProjectFile("linked")) == text.Replace("[\"grep\",\"read\"]", "[\"edit\",\"read\"]"), "more than the tools line changed");
        That(EngineCopy("linked").Contains("tools: [\"edit\",\"read\"]"), "the engine's copy is stale");
        That(File.ReadAllText(UserFile("personal")).Contains("tools: [\"edit\",\"read\"]"), "a role of all projects did not follow");
        That(File.ReadAllText(ProjectFile("other")) == otherBefore, "an unlinked role changed");
        Refused(() => roster.SaveToolPreset("검토용", new[] { "read" }, known, "stale"), "a stale save");
        Refused(() => roster.DeleteToolPreset("검토용", null), "a delete without the shown preset");

        // Changed while another project was open: this project's role follows when its engine starts.
        var elsewhere = new AgentRoster(Directory.CreateDirectory(Path.Combine(sandbox, "elsewhere")).FullName, home, Path.Combine(sandbox, "teams"));
        elsewhere.SaveToolPreset("검토용", new[] { "bash" }, known, Preset("검토용").Hash);
        That(File.ReadAllText(ProjectFile("linked")).Contains("tools: [\"edit\",\"read\"]"), "a project that is not open was changed");
        roster.SyncEngineAgents();
        That(File.ReadAllText(ProjectFile("linked")) == text.Replace("[\"grep\",\"read\"]", "[\"bash\"]") && EngineCopy("linked").Contains("tools: [\"bash\"]"), "a role did not catch up");

        // Another user of the project has a preset of the same name: it is not the one the role links to, and an edit there keeps the link.
        var colleague = new AgentRoster(workspace, Directory.CreateDirectory(Path.Combine(sandbox, "colleague")).FullName, Path.Combine(sandbox, "teams2"));
        colleague.SaveToolPreset("검토용", new[] { "edit" }, known, null);
        colleague.SyncEngineAgents();
        var seen = colleague.GetState();
        colleague.SaveToolPreset("검토용", new[] { "grep" }, known, seen.ToolPresets.Single().Hash);
        var shared = seen.Roles.Single(r => r.Name == "linked");
        That(shared.ToolsPreset == null && shared.Tools == "custom" && File.ReadAllText(ProjectFile("linked")).Contains("tools: [\"bash\"]"), "another user's preset took over the role");
        colleague.SaveRole("project", Form("linked", null), shared.Hash);
        That(Role("linked").ToolsPreset == "검토용" && File.ReadAllText(ProjectFile("linked")).Contains("tools: [\"bash\"]"), "an edit by another user dropped the link");

        // A tool this conversation does not offer cannot be switched off here, so it stays.
        roster.SaveToolPreset("검토용", new[] { "read", "mcp__docs_search" }, known.Append("mcp__docs_search").ToArray(), Preset("검토용").Hash);
        roster.SaveToolPreset("검토용", new[] { "grep" }, known, Preset("검토용").Hash);
        That(Preset("검토용").Tools.SequenceEqual(new[] { "grep", "mcp__docs_search" }), "a tool not offered here was dropped");

        // One role that cannot be rewritten: neither the preset nor any role changes.
        var link = File.ReadLines(ProjectFile("linked")).Single(line => line.StartsWith("pomp-tools-preset:", StringComparison.Ordinal));
        var locked = "---\nname: locked\ndescription: Fixture\n" + link + "\ntools:\n  - grep\n---\nBody\n";
        File.WriteAllText(ProjectFile("locked"), locked);
        var linkedBefore = File.ReadAllText(ProjectFile("linked"));
        Refused(() => roster.SaveToolPreset("검토용", new[] { "bash" }, known, Preset("검토용").Hash), "a role file POMP cannot rewrite");
        That(File.ReadAllText(ProjectFile("linked")) == linkedBefore && File.ReadAllText(ProjectFile("locked")) == locked
            && Preset("검토용").Tools.Contains("grep"), "a refused save changed something");
        File.Delete(ProjectFile("locked"));

        // Another choice in the form drops the link; "custom" keeps the list.
        roster.SaveRole("project", Form("linked", null), Role("linked").Hash);
        That(Role("linked").ToolsPreset == null && File.ReadAllText(ProjectFile("linked")).Contains("mcp__docs_search")
            && !File.ReadAllText(ProjectFile("linked")).Contains("pomp-tools-preset"), "the link was not dropped");
        roster.SaveRole("project", Form("linked", "검토용"), Role("linked").Hash);

        // A role of all projects whose file is in use when the preset changes takes the tools with the next engine start.
        using (File.Open(UserFile("personal"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Refused(() => roster.SaveToolPreset("검토용", new[] { "read" }, known, Preset("검토용").Hash), "a role file in use");
            That(File.ReadAllText(ProjectFile("linked")).Contains("tools: [\"mcp__docs_search\",\"read\"]") && File.ReadAllText(UserFile("personal")).Contains("[\"grep\""), "a file in use stopped the other roles");
        }
        roster.SyncEngineAgents();
        That(File.ReadAllText(UserFile("personal")).Contains("tools: [\"mcp__docs_search\",\"read\"]"), "a role of all projects did not catch up");
        roster.SaveToolPreset("검토용", new[] { "grep" }, known, Preset("검토용").Hash);

        // A preset can go while a role file that uses it is in use: the link left there names nothing.
        roster.SaveToolPreset("사용 중", new[] { "read" }, known, null);
        roster.SaveRole("project", Form("held", "사용 중"), null);
        using (File.Open(ProjectFile("held"), FileMode.Open, FileAccess.Read, FileShare.Read))
            roster.DeleteToolPreset("사용 중", Preset("사용 중").Hash);
        That(roster.GetState().ToolPresets.All(p => p.Name != "사용 중") && Role("held").ToolsPreset == null && File.ReadAllText(ProjectFile("held")).Contains("tools: [\"read\"]"), "deleting a preset in use lost it halfway");
        File.Delete(ProjectFile("held"));

        roster.DeleteToolPreset("검토용", Preset("검토용").Hash);
        That(new[] { ProjectFile("linked"), UserFile("personal") }.Select(File.ReadAllText).All(role => role.Contains("tools: [\"grep\",\"mcp__docs_search\"]") && !role.Contains("pomp-tools-preset")),
            "deleting a preset must keep the roles' tools");

        // Removed outside POMP: the role shows its own list, and a new preset of that name does not take it over.
        roster.SaveToolPreset("임시", new[] { "read" }, known, null);
        roster.SaveRole("project", Form("linked", "임시"), Role("linked").Hash);
        var store = Path.Combine(home, ".pomp", "tool-presets.json");
        File.Delete(store);
        That(Role("linked").ToolsPreset == null, "a dangling link was shown");
        roster.SaveToolPreset("임시", new[] { "bash" }, known, null);
        roster.SyncEngineAgents();
        That(File.ReadAllText(ProjectFile("linked")).Contains("tools: [\"read\"]") && Role("linked").ToolsPreset == null, "a new preset took over a role");

        // An unreadable file is reported and never overwritten; an edit of the role keeps the link, and the engine still gets its roles.
        roster.SaveRole("project", Form("linked", "임시"), Role("linked").Hash);
        var saved = File.ReadAllText(store);
        File.WriteAllText(store, "{ broken");
        That(roster.GetState().Diagnostics.Any(d => d.Contains("tool-presets.json")), "an unreadable preset file was not reported");
        try { roster.SaveToolPreset("새 프리셋", new[] { "read" }, known, null); That(false, "an unreadable file was overwritten"); }
        catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex) && File.ReadAllText(store) == "{ broken") { }
        roster.SaveRole("project", Form("linked", null), Role("linked").Hash);
        That(roster.SyncEngineAgents() != null, "an unreadable preset file stopped the engine's roles");
        File.WriteAllText(store, saved);
        That(Role("linked").ToolsPreset == "임시", "an edit with an unreadable preset file dropped the link");
        PageCommands(Path.Combine(sandbox, "page"));
        Console.WriteLine("PASS: tool presets for every role, linked role files, other projects and users, stale and unwritable refusals, delete, dangling links, unreadable files and the page's commands.");
    }

    /// <summary>The page's own commands through the real conversation host: a preset is stored and published before the reply.</summary>
    private static void PageCommands(string root)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
        var env = new OfflineKnowledgeHost(workspace, Path.Combine(root, "profile"));
        var page = new Page();
        var options = new PompSessionOptions { UserHome = root, UserTeamsDirectory = Path.Combine(root, "teams"),
            Resolver = new OmpExecutableResolver(path => path == Path.Combine(root, "omp.exe"), key => key == "PATH" ? root : null) };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = new PompConversationHost(new KnowledgeGuardChecks.Approver(), env, env, NullPompLogger.Instance, () => new CustomToolRegistry(), page, options);
        host.AttachUi(page);
        page.Send(UiMessageTypes.UiReady);
        host.EnsureStartedAsync(timeout.Token).GetAwaiter().GetResult();
        host.ActiveSession.WaitForConversationAsync(timeout.Token).GetAwaiter().GetResult();

        // The reply and the newest state of that type the page had when it arrived.
        (JObject Reply, JObject? State) Command(string stateType, object command)
        {
            var payload = JObject.FromObject(command);
            payload["requestId"] = Guid.NewGuid().ToString("N");
            page.Send(UiMessageTypes.ToolsCommand, payload);
            JObject? state = null;
            while (page.Messages.TryTake(out var message, 30000))
            {
                if (message.Type == stateType) state = message.Payload;
                else if (message.Type == UiMessageTypes.ToolsReply && (string?)message.Payload!["requestId"] == (string?)payload["requestId"]) return (message.Payload!, state);
            }
            throw new TimeoutException("No reply to " + payload);
        }
        JObject[] Presets(object command, bool accepted, string what)
        {
            var (reply, state) = Command(UiMessageTypes.AgentsState, command);
            if ((bool?)reply["ok"] != accepted || !accepted && string.IsNullOrWhiteSpace((string?)reply["error"]) || state?["toolPresets"] is not JArray presets)
                throw new InvalidOperationException("Tool presets: " + what + ": " + reply + state);
            return presets.Cast<JObject>().ToArray();
        }

        var listed = Command(UiMessageTypes.ToolsState, new { action = "refresh" }).State?["tools"] as JArray ?? throw new InvalidOperationException("Tool presets: no tools were listed.");
        var startup = listed.ToDictionary(tool => (string)tool["name"]!, tool => (bool?)tool["startupActive"]);
        if (startup["read"] != null || startup["bash"] != true || startup["eval"] != null)
            throw new InvalidOperationException("Tool presets: a restricted conversation must tell which tools are on without the restriction: " + listed);

        var created = Presets(new { action = "savePreset", name = "검토용", active = new[] { "read" } }, true, "a new preset").Single();
        if ((string?)created["name"] != "검토용" || created["tools"]!.Values<string>().Single() != "read" || !File.Exists(Path.Combine(root, ".pomp", ToolPresetStore.FileName)))
            throw new InvalidOperationException("Tool presets: the new preset was not stored: " + created);
        Presets(new { action = "savePreset", name = "검토용", active = new[] { "bash" } }, false, "a second preset of one name");
        Presets(new { action = "savePreset", name = "다른 것", active = new[] { "unknown" } }, false, "a tool this conversation does not have");
        var changed = Presets(new { action = "savePreset", name = "검토용", active = new[] { "read", "bash" }, expectedHash = (string)created["hash"]! }, true, "a change").Single();
        if (!changed["tools"]!.Values<string>().SequenceEqual(new[] { "bash", "read" })) throw new InvalidOperationException("Tool presets: the change was not stored: " + changed);
        if (Presets(new { action = "deletePreset", name = "검토용", expectedHash = (string)changed["hash"]! }, true, "a delete").Length != 0)
            throw new InvalidOperationException("Tool presets: the deleted preset is still listed.");
    }

    /// <summary>The page, and an engine whose conversation is restricted to `read` out of the startup tools `read` and `bash`.</summary>
    private sealed class Page : IUiChannel, IOmpProcessLauncher
    {
        internal readonly BlockingCollection<UiMessage> Messages = new BlockingCollection<UiMessage>();
        public bool IsReady => true;
        public event EventHandler<UiMessage>? MessageReceived;
        public Task PostAsync(UiMessage message, CancellationToken cancellationToken = default)
        {
            Messages.Add(new UiMessage(message.Type, message.Payload?.DeepClone(), message.Id), CancellationToken.None);
            return Task.CompletedTask;
        }
        internal void Send(string type, object? payload = null) => MessageReceived?.Invoke(this, new UiMessage(type, payload));

        public IOmpProcess Start(OmpLaunchOptions options)
        {
            if (!options.Arguments.Contains("rpc-ui")) throw new InvalidOperationException("Only the chat engine is available.");
            AcpUltraChecks.Peer? peer = null;
            peer = new AcpUltraChecks.Peer(command =>
            {
                JToken? data = null;
                switch ((string?)command["type"])
                {
                    case "get_available_commands":
                        data = JObject.Parse("{commands:[{name:'pomp-partner',source:'extension'},{name:'pomp-permissions',source:'extension'},{name:'pomp-tools',source:'extension'}]}"); break;
                    case "get_state":
                        data = new JObject { ["sessionId"] = "chat", ["isSettled"] = true }; break;
                    case "prompt":
                        var text = (string)command["message"]!;
                        if (text.StartsWith("/pomp-tools ", StringComparison.Ordinal))
                        {
                            var tools = JObject.Parse("{sessionId:'chat',available:true,all:[{name:'read'},{name:'bash'},{name:'eval'}],active:['read'],defaults:['read'],startup:['read','bash']}");
                            tools["id"] = text.Split(' ').Last();
                            peer!.Reply(new JObject { ["type"] = "extension_ui_request", ["method"] = "notify", ["id"] = Guid.NewGuid().ToString("N"),
                                ["message"] = "pomp-tools-result:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(tools.ToString())) });
                        }
                        data = new JObject { ["agentInvoked"] = false }; break;
                }
                return new JObject { ["type"] = "response", ["id"] = command["id"], ["command"] = command["type"], ["data"] = data, ["success"] = true };
            });
            peer.Reply(new JObject { ["type"] = "ready" });
            return peer;
        }
    }
}
