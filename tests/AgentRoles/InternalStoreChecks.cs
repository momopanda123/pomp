using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Adapters;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Features.ModelShare;
using Pomp.Features.RemoteChannels;
using Pomp.Ui;

internal static class InternalStoreChecks
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void Protected(string path, string content, Action change)
    {
        File.WriteAllText(path, content);
        try { change(); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or JsonException or ProviderSetupException)
        {
            Check(File.ReadAllText(path) == content, "Failed edit changed " + path);
            return;
        }
        throw new InvalidOperationException("Accepted an edit to a damaged store: " + path);
    }

    internal static void Run(string root)
    {
        var workspace = Path.Combine(root, "internal-stores");
        var data = Path.Combine(root, "internal-profile");
        var credentials = Directory.CreateDirectory(Path.Combine(data, "credentials")).FullName;
        var local = ProjectData.Prepare(workspace);
        var log = NullPompLogger.Instance;
        var tabs = new ConversationTabStore(data, log);
        var file = Path.Combine(local, ConversationTabStore.FileName);
        var partner = new ConversationPartnerPayload { Kind = "agent", Id = "alpha" };
        const string saved = "{\"version\":43,\"conversations\":[{\"sessionId\":\"a\",\"partner\":{\"kind\":\"agent\",\"id\":\"alpha\"},\"open\":true}]}";
        File.WriteAllText(file, saved);
        Check(tabs.OpenSession(workspace, partner) == "a" && File.ReadAllText(file) == saved, "An obsolete tab stamp changed ownership or triggered a rewrite.");
        tabs.Select(workspace, "a", requireOpenRow: true);
        Check(JObject.Parse(File.ReadAllText(file))["version"] == null && tabs.Read(workspace).Selected == "a", "Tab selection did not survive a versionless save.");
        Protected(file, "{\"conversations\":[],\"conversations\":[]}", () => tabs.Observe(workspace, "b", partner));
        Protected(file, "{\"conversations\":[{\"sessionId\":\"a\",\"open\":true}]}", () => tabs.ObserveBackground(workspace, "b", partner));
        var acpMeta = Path.Combine(local, "acp-sessions.json");
        File.WriteAllText(acpMeta, "{\"titles\":{},\"hidden\":[1]}");
        Check(tabs.ReadAcpMeta(workspace).Titles.Count == 0 && tabs.GetAcpTitle(workspace, "acp:1") == null,
            "Damaged acp-sessions.json must fail soft on read without blocking ACP.");
        Protected(acpMeta, "{\"titles\":{},\"hidden\":[1]}", () => tabs.SetAcpTitle(workspace, "b", "Latest"));

        var userTeams = Path.Combine(data, "teams");
        Directory.CreateDirectory(userTeams);
        var userAvatars = Path.Combine(data, "avatars.json");
        AgentAvatars.Write(userAvatars, "developer", new JObject { ["shape"] = "circle", ["image"] = "data:image/png;base64,YQ==" });
        file = Path.Combine(local, "avatars.json");
        const string pictures = "{\"version\":\"obsolete\",\"roles\":{\"alpha\":{\"shape\":\"square\",\"image\":\"data:image/png;base64,YQ==\",\"rev\":17}}}";
        File.WriteAllText(file, pictures);
        Check((long?)AgentAvatars.Read(file)["alpha"]?["rev"] == 17 && File.ReadAllText(file) == pictures, "Reading a picture rewrote its revision.");
        AgentAvatars.Write(file, "alpha", new JObject { ["shape"] = "circle" });
        var avatar = AgentAvatars.Read(file)["alpha"]!;
        Check((long)avatar["rev"]! > 17 && (string?)avatar["image"] == "data:image/png;base64,YQ==" && JObject.Parse(File.ReadAllText(file))["version"] == null,
            "Changing a shape lost the stored picture or failed to advance its revision.");
        Protected(file, "{\"roles\":{\"alpha\":{\"shape\":\"missing\",\"rev\":1}}}", () => AgentAvatars.Write(file, "beta", new JObject()));
        var roster = new AgentRoster(workspace, data, userTeams);
        var images = roster.AvatarImages(new[] { ("project", "alpha"), ("user", "developer") }, 100000);
        Check((string?)images["user:developer"] == "data:image/png;base64,YQ==" && images["project:alpha"] == null,
            "Corrupt project avatars.json must not block healthy user avatars.");

        var keyFile = ProviderCredentialStore.FileOf(data);
        const string stampedKeys = "{\"version\":1,\"keys\":{\"openai\":[{\"id\":\"k-1\",\"active\":true,\"savedUtc\":\"2025-05-01T00:00:00Z\",\"data\":\"AQID\"}]}}";
        File.WriteAllText(keyFile, stampedKeys);
        var keyStore = new ProviderCredentialStore(data, log);
        Check(keyStore.SavedKeys().Count == 1, "Stamped current-shape provider-keys.json must remain readable.");
        Protected(keyFile, stampedKeys, () => keyStore.Save("openai", "sk-new-key-123456"));

        var skillFile = SkillSwitchStore.FileOf(data);
        const string stampedSkills = "{\"version\":1,\"on\":[\"a\"],\"off\":[\"b\"]}";
        File.WriteAllText(skillFile, stampedSkills);
        var skillStore = new SkillSwitchStore(data);
        Check(skillStore.Load().On.Contains("a") && skillStore.Load().Off.Contains("b"), "Stamped current-shape disabled-skills.json must remain readable.");
        Protected(skillFile, stampedSkills, () => skillStore.Set("c", false));

        var runs = new AgentRunHistory(data, workspace, log);
        var target = new AgentRunTargetPayload { Kind = "agent", Id = "alpha" };
        var runId = runs.Begin("s", target, "task");
        runs.End(runId, "completed");
        file = Path.Combine(local, "agent-history.json");
        Check(runs.View().Entries.Single().Status == "completed" && JObject.Parse(File.ReadAllText(file))["version"] == null, "New run history did not round-trip.");
        // A Visual Studio that is gone cannot end its run; one that is still open keeps it.
        runs.Begin("s", target, "open");
        string StatusFor(string? owner)
        {
            var saved = JObject.Parse(File.ReadAllText(file));
            var open = saved["entries"]!.Single(e => (string?)e["text"] == "open");
            if (owner == null) ((JObject)open).Remove("owner"); else open["owner"] = owner;
            File.WriteAllText(file, saved.ToString());
            return new AgentRunHistory(data, workspace, log).View().Entries.Single(e => e.Text == "open").Status;
        }
        using (var self = System.Diagnostics.Process.GetCurrentProcess())
        using (var other = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ping", "-n 60 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!)
        {
            var otherOwner = other.Id + ":" + other.StartTime.ToUniversalTime().Ticks;
            Check(StatusFor(self.Id + ":" + self.StartTime.ToUniversalTime().Ticks) == "running", "This process's open run was closed.");
            Check(StatusFor(otherOwner) == "running", "Another open Visual Studio's run was closed.");
            Check(StatusFor(self.Id + ":1") == "aborted", "A reused process id keeps an old run open.");
            other.Kill(); other.WaitForExit();
            Check(StatusFor(otherOwner) == "aborted", "A run stays \"running\" after its Visual Studio is gone.");
            Check(StatusFor(null) == "aborted", "A run an older build left open stays \"running\".");
        }
        Protected(file, "{\"entries\":[null]}", () => runs.Begin("s", target, "task"));

        file = Path.Combine(local, "recent-sessions.json");
        var journal = Path.Combine(local, "s.jsonl");
        File.WriteAllText(journal, "{\"type\":\"session\",\"id\":\"s\"}\n");
        var recent = new RecentSessionStore(data, workspace);
        const string foreign = "{\"root\":\"another workspace\",\"entries\":[]}";
        File.WriteAllText(file, foreign);
        Check(!recent.Remember("s", journal, "First") && File.ReadAllText(file) == foreign, "Automatic session startup replaced a foreign index.");
        var hash = ToolResourceFiles.HashFile(journal);
        Protected(journal, "{\"type\":\"session\",\"id\":\"changed\"}\n", () => RecentSessionStore.PrependTitleSlot(journal, workspace, hash));

        var servers = new ProviderCredentialStore(data, log);
        servers.SaveLocalServer(null, "local", "http://127.0.0.1:1234", null);
        file = Path.Combine(credentials, "local-models.json");
        Check(servers.LocalServersLaunchValue() != null && JObject.Parse(File.ReadAllText(file))["version"] == null, "A new local server was not readable.");
        Protected(file, "{\"servers\":[{}]}", () => servers.SaveLocalServer(null, "other", "http://127.0.0.1:4321", null));
        Protected(file, "{\"servers\":[{}]}", () => servers.NonSharedLocalServersSyncValue());
        file = Path.Combine(data, "share.json");
        Protected(file, "{\"enabled\":true,\"port\":47611,\"clients\":[{}]}", () => ModelShareSettings.Read(file, log).WithEnabled(false).Write(file));
        var channels = new RemoteChannelStore(data, log);
        const string badConnector = "{\"connectors\":[{\"id\":\"bad\",\"type\":\"chat\",\"secrets\":{\"token\":false}}]}";
        File.WriteAllText(channels.FilePath, badConnector);
        Check(channels.Mutate(rows => { rows.Clear(); return null; }, out _) != null && File.ReadAllText(channels.FilePath) == badConnector,
            "A connector edit dropped an unreadable secret.");

        RemoteMappings(RemoteSessionMap.PathFor(data, "chat", workspace));
        VectorCache(workspace, data, Path.Combine(local, "vectors.bin"));
    }

    private static void RemoteMappings(string path)
    {
        const string key = "room:one";
        var initial = RemoteSessionMap.LoadForEdit(path);
        initial.Entries[key] = new RemoteSessionEntry { SessionId = "first" };
        initial.Save();
        var edit = RemoteSessionMap.LoadForEdit(path);
        edit.Entries[key].SessionId = "saved";
        edit.Save();
        Check(RemoteSessionMap.Load(path)[key].SessionId == "saved", "An uncontested remote mapping did not persist.");

        // Stand in for the interval between selecting a conversation and the host returning its actual id.
        var pending = RemoteSessionMap.LoadForEdit(path);
        pending.Entries[key].SessionId = "delivered";
        var other = File.ReadAllText(path).Replace("saved", "other");
        Protected(path, other, pending.Save);
        const string damaged = "{\"room:one\":";
        Protected(path, damaged, pending.Save);
        Protected(path, damaged, () => RemoteSessionMap.LoadForEdit(path).Save());

        File.Delete(path);
        try { pending.Save(); }
        catch (FileNotFoundException) { }
        Check(!File.Exists(path), "A pending delivery recreated a deleted mapping.");

        var absent = RemoteSessionMap.LoadForEdit(path);
        absent.Entries[key] = new RemoteSessionEntry { SessionId = "delivered" };
        File.WriteAllText(path, other);
        try { absent.Save(); }
        catch (IOException) { }
        Check(File.ReadAllText(path) == other, "A pending delivery replaced a newly created mapping.");
    }

    private static void VectorCache(string workspace, string data, string path)
    {
        const string endpoint = "http://127.0.0.1:1234/";
        var signature = ContentHash.Compute(endpoint + "\nlocal");
        var empty = new CodeIndexSnapshot("empty", Array.Empty<CodeChunk>(), Array.Empty<string>());
        using (var output = new BinaryWriter(File.Create(path)))
        {
            output.Write(0x504F4D50); output.Write(43); output.Write(signature); output.Write(0);
        }
        var original = File.ReadAllBytes(path);
        using var index = new LocalVectorIndex(data);
        index.Ensure(workspace, empty, endpoint, "local");
        index.WaitAsync().GetAwaiter().GetResult();
        Check(index.State == "ready" && original.SequenceEqual(File.ReadAllBytes(path)), "A usable vector cache was rewritten while loading.");
        index.Ensure(workspace, empty, endpoint, "local", rebuild: true);
        index.WaitAsync().GetAwaiter().GetResult();
        using var input = new BinaryReader(File.OpenRead(path));
        Check(index.State == "ready" && input.ReadInt32() == 0x504F4D50 && input.ReadString() == signature && input.ReadInt32() == 0,
            "The vector cache did not start with its signature after the magic.");
        input.Dispose();
        File.WriteAllText(path, "corrupt");
        index.Ensure(workspace, empty, endpoint, "local", rebuild: true);
        index.WaitAsync().GetAwaiter().GetResult();
        Check(index.State == "ready", "Explicit rebuild must recover from a corrupt vector cache.");
    }
}
