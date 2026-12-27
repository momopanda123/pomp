using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Internal;
using Pomp.Protocol;
using Pomp.Ui;

internal static class MultiAccountChecks
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Refuses(Action action, string message)
    {
        try { action(); }
        catch (ProviderSetupException) { return; }
        throw new InvalidOperationException(message);
    }

    public static void Run(string root)
    {
        CredentialStoreUpgradeAndMultiKey(root);
        CheckLocalRepairs(root);
        UsageReaderMultiAccountFields();
        ProviderSetupMultiAccountRpc(root);
        UsageWithoutBroker(root);
        CatalogAnswersStayInOrder(root);
        CatalogReachesEveryConversation(root);
        LocalServerLiveSyncContract(root);
        Console.WriteLine("PASS: multi-account credential store (legacy upgrade via startup updater, versionless format, labels, active switching, safe removal), usage metadata, per-account RPC logout, and local server live sync.");
    }

    private static void CredentialStoreUpgradeAndMultiKey(string root)
    {
        var data = Path.Combine(root, "multi-keys-data");
        var ws = Path.Combine(root, "multi-keys-ws");
        var home = Path.Combine(root, "multi-keys-home");
        Directory.CreateDirectory(ws);
        Directory.CreateDirectory(home);
        var credsDir = Path.Combine(data, "credentials");
        Directory.CreateDirectory(credsDir);
        var keyFile = Path.Combine(credsDir, "provider-keys.json");

        // Single-key objects can coexist with current rows. Never depend on a stamp or the local provider catalog.
        const string legacyPurpose = "POMP provider key v1";
        string Encrypt(string secret) => Convert.ToBase64String(Dpapi.Transform(Encoding.UTF8.GetBytes(secret), false, legacyPurpose));
        var now = DateTimeOffset.UtcNow.ToString("O");
        var existing = new JArray(new JObject { ["id"] = "standalone", ["data"] = Encrypt("sk-existing-2222"), ["savedUtc"] = now, ["active"] = true });
        var future = Encrypt("sk-future-9999");
        var original = new JObject
        {
            ["keys"] = new JObject
            {
                ["openai"] = new JObject { ["data"] = Encrypt("sk-openai-legacy-1111"), ["savedUtc"] = now },
                ["future-provider"] = new JObject { ["data"] = future, ["savedUtc"] = now, ["label"] = "future-label" },
                ["other-provider"] = existing,
            },
        }.ToString(Formatting.None);
        File.WriteAllText(keyFile, original);

        var store = new ProviderCredentialStore(data, NullPompLogger.Instance);
        Check(store.SavedKeys().Count == 0 && store.GetLaunchEnvironment().Count == 0,
            "Runtime store must not partially read unconverted credentials.");
        Refuses(() => store.Save("openai", "sk-new-key-123456"), "Runtime Save must refuse overwriting un-updated provider-keys.json.");
        Check(File.ReadAllText(keyFile) == original, "Refused write must leave legacy provider-keys.json untouched.");

        var updater = new KnowledgeMigrationService(data, ws, home);
        var plan = updater.Inspect();
        var summary = plan.View(false, false)!.ToString(Formatting.None);
        Check(plan.Id != null && !plan.NeedsModel && !summary.Contains(future) && !summary.Contains("future-label"),
            "Credential cleanup must be local and keep credentials and labels out of the update view.");
        var backup = Path.Combine(credsDir, "provider-keys.backup.json");
        File.WriteAllText(keyFile, original + " ");
        var stale = plan.Other.Single(item => item.Category == "apiKeys");
        Check(updater.Inspect().Id != plan.Id, "Credential fingerprint ignored a byte-level change.");
        RejectUpdate(stale.Apply);
        Check(!File.Exists(backup) && File.ReadAllText(keyFile) == original + " ", "Stale update touched credentials or created a backup.");
        File.WriteAllText(keyFile, original);
        updater.Migrate(plan.Id!);
        Check(File.ReadAllText(backup) == original, "API key upgrade must preserve the exact original.");
        var upgraded = JObject.Parse(File.ReadAllText(keyFile));
        Check(upgraded["version"] == null && upgraded["keys"]?["openai"] is JArray,
            "Upgraded provider-keys.json must be versionless with key arrays.");

        var saved = store.SavedKeys();
        Check(saved.Count == 1, "Upgraded store must expose only known provider key.");
        Check((string?)saved[0]["provider"] == "openai" && (string?)saved[0]["id"] == "default" && (bool?)saved[0]["active"] == true,
            "Upgraded legacy entry must keep active id=default.");
        Check(store.GetLaunchEnvironment()["OPENAI_API_KEY"] == "sk-openai-legacy-1111", "Upgraded secret must decrypt identically.");

        // Add a second key for openai: first stays active, launchChanged=false.
        var secondId = store.Save("openai", "sk-openai-work-2222", null, "  Work  ", out var secondLaunchChanged);
        Check(!secondLaunchChanged, "Adding a standby key must not mark the running launch environment stale.");
        Check(!File.ReadAllText(keyFile).Contains("\"version\""), "Writing provider-keys.json must not emit a version field.");
        Check(store.GetLaunchEnvironment()["OPENAI_API_KEY"] == "sk-openai-legacy-1111", "Adding a standby key must keep active key.");
        saved = store.SavedKeys();
        Check(saved.Count == 2 && (string?)saved[1]["id"] == secondId && (string?)saved[1]["label"] == "Work" && (bool?)saved[1]["active"] == false,
            "Second key must be stored as standby with trimmed label.");

        // Removing without id when multiple keys exist must refuse rather than wiping all keys.
        Refuses(() => store.Remove("openai"), "Removing without id must fail when multiple keys exist.");
        Check(store.SavedKeys().Count == 2, "Refused remove must leave both keys intact.");

        // Label-only edit keeps the existing secret and does not mark launch stale.
        store.Save("openai", "", secondId, "Company", out var renameLaunchChanged);
        Check(!renameLaunchChanged, "Label-only edit must not mark launch stale.");
        Check((string?)store.SavedKeys().First(k => (string?)k["id"] == secondId)["label"] == "Company", "Label edit must persist.");

        // Activate second key -> launch env switches.
        Check(store.SetActiveKey("openai", secondId), "Activating standby key must return true.");
        Check(!store.SetActiveKey("openai", secondId), "Re-activating already active key must return false.");
        Check(store.GetLaunchEnvironment()["OPENAI_API_KEY"] == "sk-openai-work-2222", "Launch env must emit newly activated key.");

        // Updating active key's secret marks launch stale and clears label when empty string is passed.
        store.Save("openai", "sk-openai-work-3333", secondId, "", out var secretEditLaunchChanged);
        Check(secretEditLaunchChanged, "Updating active key secret must mark launch stale.");
        Check(store.GetLaunchEnvironment()["OPENAI_API_KEY"] == "sk-openai-work-3333", "Updated secret must decrypt.");
        Check(store.SavedKeys().First(k => (string?)k["id"] == secondId)["label"] == null, "Empty label must clear saved label.");

        // Unknown future provider entry must still be preserved in the canonical file.
        var raw = LocalStoreJson.Parse(File.ReadAllText(keyFile));
        Check(raw["keys"]?["future-provider"] is JArray futureArr && futureArr.Count == 1 && (string?)futureArr[0]!["data"] == future
            && (string?)futureArr[0]!["label"] == "future-label" && JToken.DeepEquals(raw["keys"]!["other-provider"], existing),
            "Unknown provider data, labels and existing arrays must survive cleanup and subsequent edits.");
        Check(updater.Inspect().Id == null, "Current multi-key data must not keep requesting cleanup.");

        // Removing the active key promotes the remaining standby key and marks launch stale.
        store.Remove("openai", secondId, out var removeActiveChanged);
        Check(removeActiveChanged, "Removing active key must mark launch stale.");
        var remaining = store.SavedKeys();
        Check(remaining.Count == 1 && (string?)remaining[0]["id"] == "default" && (bool?)remaining[0]["active"] == true,
            "Removing active key must promote next remaining key.");
        Check(store.GetLaunchEnvironment()["OPENAI_API_KEY"] == "sk-openai-legacy-1111", "Launch env must revert to promoted key.");

        // Single remaining key can still be removed with null id.
        store.Remove("openai", null, out var removeLastChanged);
        Check(removeLastChanged && store.SavedKeys().Count == 0, "Removing sole key without id must succeed.");

        // A credential change invalidates running model choices. Only commit local work on the first consent.
        File.WriteAllText(keyFile, original);
        var project = Directory.CreateDirectory(ProjectData.ProjectFolder(ws)).FullName;
        var knowledge = Path.Combine(project, "knowledge.json");
        var source = Encoding.UTF8.GetBytes("{\"knowledge\":[{\"name\":\"Build\",\"body\":\"Keep the project build steps.\"}]}\r\n");
        File.WriteAllBytes(knowledge, source);
        var mixed = updater.Inspect();
        Check(mixed.Id != null && mixed.NeedsModel && mixed.UpdateKeysFirst, "A mixed plan must refresh credentials before model work.");
        var applied = new HashSet<string>();
        Check(updater.Migrate(mixed.Id!, appliedCategories: applied).Count == 0 && applied.SetEquals(new[] { "apiKeys" })
            && store.GetLaunchEnvironment()["OPENAI_API_KEY"] == "sk-openai-legacy-1111",
            "First consent must apply the key without publishing knowledge.");
        Check(File.ReadAllBytes(knowledge).SequenceEqual(source) && !Directory.Exists(Path.Combine(project, KnowledgeStorageLayout.FolderName)),
            "Local-first cleanup changed the pending knowledge source.");
        var refreshed = updater.Inspect();
        Check(refreshed.Id != null && refreshed.Id != mixed.Id && refreshed.NeedsModel && refreshed.Other.Count == 0 && !refreshed.UpdateKeysFirst,
            "After key cleanup, model work must have a fresh knowledge-only plan.");
        RejectUpdate(() => updater.Migrate(mixed.Id!));
        Check(File.ReadAllBytes(knowledge).SequenceEqual(source), "Stale mixed consent consumed the pending knowledge file.");
    }

    private static void RejectUpdate(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException) { return; }
        throw new InvalidOperationException("A stale or skipped file update was reported as successful.");
    }

    private static void CheckLocalRepairs(string root)
    {
        var data = Path.Combine(root, "local-repairs");
        var ws = Path.Combine(root, "local-repairs-ws");
        var home = Path.Combine(root, "local-repairs-home");
        var file = ProviderCredentialStore.FileOf(data);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        Directory.CreateDirectory(ProjectData.LocalFolder(ws));
        Directory.CreateDirectory(home);
        var updater = new KnowledgeMigrationService(data, ws, home);
        var store = new ProviderCredentialStore(data, NullPompLogger.Instance);
        const string row = """{"id":"a","active":true,"savedUtc":"2025-05-01T00:00:00Z","data":"AQID"}""";
        var current = "{\"keys\":{\"openai\":[" + row + "]}}";
        var stamped = "{\"version\":\"unrelated\"," + current.Substring(1);
        File.WriteAllText(file, stamped);
        var plan = updater.Inspect();
        Check(plan.Id != null && !plan.NeedsModel && File.ReadAllText(file) == stamped, "A redundant stamp must not select or silently change the key schema.");
        updater.Migrate(plan.Id!);
        Check(JToken.DeepEquals(JObject.Parse(File.ReadAllText(file)), JObject.Parse(current)) && updater.Inspect().Id == null,
            "Cleanup changed a current array or did not finish.");
        foreach (var invalid in new[]
        {
            "{\"keys\":{\"openai\":[" + row + ",false]}}",
            "{\"keys\":{\"openai\":[" + row + "," + row + "]}}",
            "{\"keys\":{\"openai\":[" + row + "],\"other\":{\"data\":\"private-marker\"}}}",
            "{\"keys\":{\"openai\":[" + row + "]},\"keys\":{}}",
            "{\"keys\":null}",
        })
        {
            File.WriteAllText(file, invalid);
            var blocked = updater.Inspect();
            Check(blocked.Id == null && blocked.Issues.ContainsKey("apiKeys") && !blocked.Issues["apiKeys"].Contains("private-marker"),
                "Malformed unmarked key data must be blocked without leaking its contents.");
            Refuses(() => store.Save("openai", "sk-new-key-123456"), "A bad row allowed a partial credential rewrite.");
            Check(File.ReadAllText(file) == invalid, "An invalid credential file was overwritten.");
        }

        // Exactly below the byte limit, a label edit can grow a valid store past its own reader's limit.
        var entries = new JArray();
        for (var i = 0; i < 32; i++) entries.Add(new JObject
        {
            ["id"] = "k-" + i, ["active"] = i == 0, ["savedUtc"] = "2025-05-01T00:00:00Z", ["data"] = new string('A', 32768),
        });
        var large = new JObject { ["keys"] = new JObject { ["openai"] = entries } };
        var excess = large.ToString(Formatting.None).Length - ProviderCredentialStore.MaxBytes;
        entries.Last!["data"] = new string('A', 32768 - (excess + 3) / 4 * 4);
        var full = large.ToString(Formatting.None);
        File.WriteAllText(file, full);
        Check(store.SavedKeys().Count == 32, "A near-limit file must remain readable.");
        Refuses(() => store.Save("openai", "", "k-0", "new label"), "Label edit wrote an unreadable oversized key file.");
        Check(File.ReadAllText(file) == full, "Failed oversized save lost the original keys.");
        File.Delete(file);

        var switches = SkillSwitchStore.FileOf(data);
        File.WriteAllText(switches, "{\"disabled\":[\"one\"]}");
        var notifications = 0;
        void Changed(string path, object? owner)
        {
            if (path != switches) return;
            Check(owner == null && !Monitor.IsEntered(ToolResourceFiles.Gate) && new SkillSwitchStore(data).Load().Off.Contains("two"),
                "Shared engines must observe committed switches outside the file lock.");
            notifications++;
        }
        SkillSwitchStore.Changed += Changed;
        try
        {
            var pending = updater.Inspect().Other.Single(item => item.Category == "skillSwitches");
            File.WriteAllText(switches, "{\"disabled\":[\"two\"]}");
            RejectUpdate(pending.Apply);
            Check(notifications == 0 && !File.Exists(Path.Combine(data, "disabled-skills.backup.json")), "A stale skill plan notified engines or backed up a different file.");
            updater.Migrate(updater.Inspect().Id!);
            Check(notifications == 1 && updater.Inspect().Id == null, "Switch cleanup must notify all engines once.");
        }
        finally { SkillSwitchStore.Changed -= Changed; }

        const string badSwitches = "{\"on\":[\"ok\"],\"off\":[null]}";
        File.WriteAllText(switches, badSwitches);
        Check(updater.Inspect().Issues.ContainsKey("skillSwitches"), "Bad switch item was missed without a stamp.");
        RejectUpdate(() => new SkillSwitchStore(data).Set("keep", true));
        Check(File.ReadAllText(switches) == badSwitches, "An invalid switch file was overwritten.");
        File.Delete(switches);

        var tabFile = Path.Combine(ProjectData.LocalFolder(ws), ConversationTabStore.FileName);
        const string brokenTabs = "{\"main\":\"antigravity-acp:old\",\"conversations\":[1]}";
        File.WriteAllText(tabFile, brokenTabs);
        Check(updater.Inspect().Issues.ContainsKey("chatTabs") && File.ReadAllText(tabFile) == brokenTabs, "Tab cleanup discarded a malformed row.");

        var old = LegacyStoreUpdates.LegacyPath(data, "agent-history", ws);
        Directory.CreateDirectory(Path.GetDirectoryName(old)!);
        File.WriteAllText(old, "{\"entries\":[]}");
        var step = updater.Inspect().Other.Single(item => item.Category == "workspaceFiles");
        File.WriteAllText(old, "{\"entries\":[]}\n");
        RejectUpdate(step.Apply);
        var target = Path.Combine(ProjectData.LocalFolder(ws), "agent-history.json");
        Check(File.Exists(old) && !File.Exists(target), "A workspace move ignored a changed source.");
        step = updater.Inspect().Other.Single(item => item.Category == "workspaceFiles");
        File.WriteAllText(target, "new file");
        RejectUpdate(step.Apply);
        Check(File.Exists(old) && File.ReadAllText(target) == "new file", "A colliding workspace file was overwritten.");
    }

    private static void UsageReaderMultiAccountFields()
    {
        var now = DateTimeOffset.UtcNow;
        var json = new JObject
        {
            ["generatedAt"] = now.ToUnixTimeMilliseconds(),
            ["reports"] = new JArray(
                new JObject
                {
                    ["provider"] = "anthropic",
                    ["metadata"] = new JObject
                    {
                        ["email"] = "dev@example.com",
                        ["orgName"] = "Personal",
                        ["accountId"] = "acct-1",
                        ["credentialId"] = 11,
                    },
                    ["limits"] = new JArray(new JObject
                    {
                        ["id"] = "5h",
                        ["label"] = "Session",
                        ["window"] = new JObject { ["id"] = "5h", ["label"] = "5 Hour", ["durationMs"] = 18000000 },
                        ["amount"] = new JObject { ["usedFraction"] = 0.25 },
                        ["status"] = "ok",
                    }),
                },
                new JObject
                {
                    ["provider"] = "anthropic",
                    ["metadata"] = new JObject
                    {
                        ["email"] = "dev@example.com",
                        ["orgName"] = "Acme",
                        ["credentialIds"] = new JArray(22, 23),
                    },
                    ["limits"] = new JArray(new JObject
                    {
                        ["id"] = "5h",
                        ["label"] = "Session",
                        ["window"] = new JObject { ["id"] = "5h", ["label"] = "5 Hour", ["durationMs"] = 18000000 },
                        ["amount"] = new JObject { ["usedFraction"] = 0.75 },
                        ["status"] = "warning",
                    }),
                }
            ),
        }.ToString(Formatting.None);

        var parsed = OmpUsageReader.Parse(json, now);
        var reports = (JArray)parsed["reports"]!;
        Check(reports.Count == 2, "Expected 2 reports for multi-org accounts.");
        Check((string?)reports[0]["account"] == "dev@example.com" && (string?)reports[0]["org"] == "Personal"
            && (string?)reports[0]["accountId"] == "acct-1" && (long?)reports[0]["credentialId"] == 11,
            "First report must preserve org, accountId, and credentialId.");
        Check((string?)reports[1]["org"] == "Acme" && reports[1]["credentialIds"]!.Values<long>().SequenceEqual(new long[] { 22, 23 }),
            "Second report must preserve org and credentialIds.");

        var accounts = ProviderSetup.ParseLogoutAccounts(new JObject
        {
            ["accounts"] = new JArray(
                new JObject { ["credentialId"] = 11, ["label"] = "dev@example.com (Personal)", ["detail"] = "oauth #11", ["type"] = "oauth", ["active"] = true },
                new JObject { ["credentialId"] = 11, ["label"] = "duplicate", ["type"] = "oauth", ["active"] = false },
                new JObject { ["credentialId"] = -5, ["label"] = "bad", ["type"] = "oauth" },
                new JObject { ["credentialId"] = 22, ["label"] = "dev@example.com (Acme)", ["type"] = "oauth", ["active"] = false }
            ),
        })!;
        Check(accounts.Count == 2 && accounts.Select(a => (long)a["credentialId"]!).SequenceEqual(new long[] { 11, 22 }),
            "ParseLogoutAccounts must deduplicate and reject invalid credential IDs.");

        // Huge integer (BigInteger in Newtonsoft.Json) must safely return null instead of OverflowException,
        // and blank orgName must fall back to orgId.
        var hugeJson = """
        {"generatedAt":1700000000000,"reports":[{"provider":"anthropic","metadata":{"email":"u@e.com","orgName":"   ","orgId":"org-fallback","credentialId":99999999999999999999999999999999},"limits":[{"id":"5h","label":"Session","window":{"id":"5h","label":"5 Hour","durationMs":18000000},"amount":{"usedFraction":0.1},"status":"ok"}]}]}
        """;
        var parsedHuge = OmpUsageReader.Parse(hugeJson, now);
        var hugeReport = (JObject)((JArray)parsedHuge["reports"]!)[0]!;
        Check(hugeReport["credentialId"] == null && (string?)hugeReport["org"] == "org-fallback",
            "BigInteger credentialId must not throw and blank orgName must fall back to orgId.");

        // Corrupt existing provider-keys.json must refuse overwrite on Save instead of wiping keys.
        var corruptDir = Path.Combine(Path.GetTempPath(), "pomp-corrupt-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            var corruptFile = ProviderCredentialStore.FileOf(corruptDir);
            Directory.CreateDirectory(Path.GetDirectoryName(corruptFile)!);
            File.WriteAllText(corruptFile, "{not-valid-json");
            var corruptStore = new ProviderCredentialStore(corruptDir, NullPompLogger.Instance);
            Refuses(() => corruptStore.Save("openai", "sk-test-12345678"), "Save must refuse to overwrite corrupt existing provider-keys.json.");
            Check(File.ReadAllText(corruptFile) == "{not-valid-json", "Refused Save must leave corrupt provider-keys.json untouched.");
        }
        finally { try { Directory.Delete(corruptDir, true); } catch { } }
    }

    /// <summary>omp uses an auth broker that does not answer: it reports nothing, not even Google AI Ultra, whose accounts stay on this PC.</summary>
    private static void UsageWithoutBroker(string root)
    {
        var data = Path.Combine(root, "usage-broker");
        var home = Path.Combine(data, "home");
        Directory.CreateDirectory(Path.Combine(home, ".omp", "agent"));
        var config = Path.Combine(home, ".omp", "agent", "config.yml");
        var exe = Path.Combine(data, "fake-omp.exe");
        File.WriteAllText(exe, "placeholder");
        JObject Report(string provider, double used) => new JObject
        {
            ["provider"] = provider, ["metadata"] = new JObject { ["email"] = provider + "@example.com" },
            ["limits"] = new JArray(new JObject { ["id"] = "monthly", ["label"] = "Monthly", ["scope"] = new JObject { ["shared"] = true }, ["amount"] = new JObject { ["usedFraction"] = used }, ["status"] = "ok" }),
        };
        string Usage(JArray reports, params JObject[] without) => new JObject
            { ["generatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["reports"] = reports, ["accountsWithoutUsage"] = new JArray(without) }.ToString(Formatting.None);
        var brokerAnswers = true;
        string? local = null;
        var launches = new List<OmpLaunchOptions>();
        var states = new BlockingCollection<JObject>();
        using var ui = new UiHub(NullPompLogger.Instance);
        ui.Attach(new RecordingChannel(states));
        using var setup = new ProviderSetup(new ProviderCredentialStore(data, NullPompLogger.Instance), new FakeSettings(exe), new FakeHostEnv(data), new OmpExecutableResolver(),
            new FakeAuthHelperLauncher(), new PompSessionOptions
            {
                UserHome = home,
                RunUsage = (launch, ct) =>
                {
                    launches.Add(launch);
                    if (launch.Environment.TryGetValue("OMP_AUTH_BROKER_URL", out var url))
                    {
                        var document = JObject.Parse(Uri.UnescapeDataString(url.Substring("data:application/json,".Length).TrimEnd('#')));
                        Check(url.EndsWith("#", StringComparison.Ordinal) && ((JArray)document["credentials"]!).Count == 0 && ((JArray)document["reports"]!).Count == 0 &&
                            launch.Environment["OMP_AUTH_BROKER_SNAPSHOT_TTL_MS"] == "0", "The second run could change what omp saved of its broker: " + url);
                        return local != null ? Task.FromResult(local) : throw new ProviderSetupException("local run failed");
                    }
                    return brokerAnswers ? Task.FromResult(Usage(new JArray(Report("openai-codex", 0.2), Report("google-ai-ultra", 0.1)))) : throw new ProviderSetupException("exit code 1");
                },
            }, ui, () => BridgeState.Running, (_, __) => Task.FromResult(new ResponseFrame { Success = true }), () => null, () => null, () => { }, () => Task.CompletedTask,
            new CredentialEpoch(), () => false, (_, __) => Task.CompletedTask, NullPompLogger.Instance, CancellationToken.None);
        var revision = 0;
        JObject List()
        {
            setup.HandleAsync(new JObject { ["requestId"] = Guid.NewGuid().ToString("N"), ["action"] = "listUsage" }).GetAwaiter().GetResult();
            revision++;
            while (states.TryTake(out var state, TimeSpan.FromSeconds(10)))
                if (state["usage"] is JObject usage && (int?)usage["revision"] == revision) return usage;
            throw new TimeoutException("No usage arrived.");
        }
        string Used(JObject usage) => string.Join(" ", ((JArray)usage["reports"]!).OrderBy(report => (string?)report["provider"], StringComparer.Ordinal)
            .Select(report => report["provider"] + "=" + ((double)report["limits"]![0]!["usedFraction"]!).ToString(System.Globalization.CultureInfo.InvariantCulture)));

        var usage = List();
        Check(usage["error"] == null && Used(usage) == "google-ai-ultra=0.1 openai-codex=0.2", "Usage: " + usage);
        brokerAnswers = false;
        local = Usage(new JArray(Report("google-ai-ultra", 0.7)));
        launches.Clear();
        usage = List();
        Check((string?)usage["error"] == "exit code 1" && launches.Count == 1 && Used(usage) == "google-ai-ultra=0.1 openai-codex=0.2", "Without a broker a failed run was repeated: " + usage);

        File.WriteAllText(config, "auth:\n  broker:\n    url: https://broker.invalid\n");
        launches.Clear();
        usage = List();
        Check(launches.Count == 2 && (string?)usage["error"] == "exit code 1" && Used(usage) == "google-ai-ultra=0.7 openai-codex=0.2",
            "The accounts of this PC were lost with the broker: " + usage);
        local = Usage(new JArray(), new JObject { ["provider"] = "google-ai-ultra", ["type"] = "oauth", ["usageAuthRejected"] = 403 });
        usage = List();
        Check(Used(usage) == "openai-codex=0.2" && usage["reauthProviders"]!.Values<string>().SequenceEqual(new[] { "google-ai-ultra" }), "A refused sign-in kept its old quota: " + usage);
        local = null;
        var before = Used(usage);
        usage = List();
        Check((string?)usage["error"] == "exit code 1" && Used(usage) == before, "Two failed runs changed the known usage: " + usage);
        Console.WriteLine("PASS: when omp's auth broker does not answer, the accounts of this PC still report their usage.");
    }

    private static void ProviderSetupMultiAccountRpc(string root)
    {
        var data = Path.Combine(root, "setup-multi-rpc");
        Directory.CreateDirectory(data);
        var dummyExe = Path.Combine(data, "fake-omp.exe");
        File.WriteAllText(dummyExe, "placeholder");

        var settings = new FakeSettings(dummyExe);
        var env = new FakeHostEnv(data);
        var resolver = new OmpExecutableResolver();
        var launcher = new FakeAuthHelperLauncher();
        var creds = new ProviderCredentialStore(data, NullPompLogger.Instance);
        var states = new BlockingCollection<JObject>();
        var ui = new UiHub(NullPompLogger.Instance);
        ui.Attach(new RecordingChannel(states));
        using var cts = new CancellationTokenSource();
        var options = new PompSessionOptions
        {
            AuthHelperStartTimeout = TimeSpan.FromSeconds(5),
            AuthHelperProvidersTimeout = TimeSpan.FromSeconds(5),
            AuthHelperIdleTimeout = TimeSpan.FromMinutes(2),
            UsageTimeout = TimeSpan.FromSeconds(5),
            RunUsage = (launch, ct) => Task.FromResult(new JObject
            {
                ["generatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["reports"] = new JArray(
                    new JObject
                    {
                        ["provider"] = "openai-codex",
                        ["metadata"] = new JObject { ["email"] = "one@example.com", ["credentialId"] = 1 },
                        ["limits"] = new JArray(new JObject
                        {
                            ["id"] = "7d", ["label"] = "Weekly",
                            ["window"] = new JObject { ["id"] = "7d", ["label"] = "7 Day", ["durationMs"] = 604800000 },
                            ["amount"] = new JObject { ["usedFraction"] = 0.2 }, ["status"] = "ok",
                        }),
                    },
                    new JObject
                    {
                        ["provider"] = "openai-codex",
                        ["metadata"] = new JObject { ["email"] = "two@example.com", ["credentialId"] = 2 },
                        ["limits"] = new JArray(new JObject
                        {
                            ["id"] = "7d", ["label"] = "Weekly",
                            ["window"] = new JObject { ["id"] = "7d", ["label"] = "7 Day", ["durationMs"] = 604800000 },
                            ["amount"] = new JObject { ["usedFraction"] = 0.6 }, ["status"] = "ok",
                        }),
                    }
                ),
            }.ToString(Formatting.None)),
        };

        var epoch = new CredentialEpoch();
        using var setup = new ProviderSetup(creds, settings, env, resolver, launcher, options, ui,
            () => BridgeState.Running, (_, __) => Task.FromResult(new ResponseFrame { Success = true }),
            () => null, () => null, () => { }, () => Task.CompletedTask, epoch, () => false,
            (_, __) => Task.CompletedTask, NullPompLogger.Instance, cts.Token);

        JObject WaitReply(string requestId)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (states.TryTake(out var payload, TimeSpan.FromMilliseconds(100)) && (string?)payload["requestId"] == requestId)
                    return payload;
            }
            throw new TimeoutException("Timed out waiting for setup/state reply " + requestId);
        }

        // 1. listProviders fetches stored accounts for authenticated native providers.
        setup.HandleAsync(new JObject { ["requestId"] = "r1", ["action"] = "listProviders" }).GetAwaiter().GetResult();
        var s1 = WaitReply("r1");
        Check(s1["error"] == null, "listProviders failed: " + s1["error"]);
        var codex = s1["providers"]!.OfType<JObject>().Single(p => (string?)p["id"] == "openai-codex");
        var codexAccounts = (JArray)codex["accounts"]!;
        Check(codexAccounts.Count == 2 && (long)codexAccounts[0]["credentialId"]! == 1 && (long)codexAccounts[1]["credentialId"]! == 2,
            "listProviders must include both stored accounts for openai-codex.");

        // 2. Load usage for both accounts.
        setup.HandleAsync(new JObject { ["requestId"] = "r2", ["action"] = "listUsage" }).GetAwaiter().GetResult();
        var usageDeadline = DateTime.UtcNow.AddSeconds(5);
        JObject? usageState = null;
        while (DateTime.UtcNow < usageDeadline)
        {
            if (states.TryTake(out var payload, TimeSpan.FromMilliseconds(100)) && payload["usage"]?["reports"] is JArray r && r.Count == 2)
            {
                usageState = payload;
                break;
            }
        }
        Check(usageState != null, "Expected usage snapshot with 2 reports.");

        // 3. Per-account logout removes only credential #1 and keeps credential #2 and its usage report.
        setup.HandleAsync(new JObject { ["requestId"] = "r3", ["action"] = "logout", ["provider"] = "openai-codex", ["credentialId"] = 1 }).GetAwaiter().GetResult();
        var s3 = WaitReply("r3");
        Check(s3["error"] == null, "Per-account logout failed: " + s3["error"]);
        Check(launcher.AuthBrokerLogoutCalls == 0, "Per-account logout must use RPC helper, not auth-broker CLI.");
        var codexAfter = s3["providers"]!.OfType<JObject>().Single(p => (string?)p["id"] == "openai-codex");
        var remainingAccounts = (JArray)codexAfter["accounts"]!;
        Check(remainingAccounts.Count == 1 && (long)remainingAccounts[0]["credentialId"]! == 2,
            "Per-account logout must keep sibling account #2.");
        var remainingReports = (JArray)s3["usage"]!["reports"]!;
        Check(remainingReports.Count == 1 && (long)remainingReports[0]["credentialId"]! == 2,
            "Per-account logout must drop only account #1 usage report.");

        // 4. Logout of the last account removes provider usage and marks provider unauthenticated.
        setup.HandleAsync(new JObject { ["requestId"] = "r4", ["action"] = "logout", ["provider"] = "openai-codex", ["credentialId"] = 2 }).GetAwaiter().GetResult();
        var s4 = WaitReply("r4");
        Check(s4["error"] == null, "Last account logout failed: " + s4["error"]);
        var codexGone = s4["providers"]!.OfType<JObject>().Single(p => (string?)p["id"] == "openai-codex");
        Check((bool?)codexGone["authenticated"] == false && ((JArray)s4["usage"]!["reports"]!).Count == 0,
            "Logging out the last account must clear authenticated flag and usage.");
    }

    /// <summary>A catalog answer counts only while its own request waits for it: whatever comes later must not replace a newer catalog.</summary>
    private static void CatalogAnswersStayInOrder(string root)
    {
        // The entry of the catalog in use; every test catalog has exactly one.
        static string Current() => OmpProviderCatalog.ApiKeys is { Count: 1 } keys ? keys[0].Id : "defaults";

        void Scenario(string name, TimeSpan timeout, Action<ProviderSetup, FakeAuthHelperLauncher, CancellationTokenSource> run)
        {
            var data = Path.Combine(root, "catalog-" + name);
            var package = Directory.CreateDirectory(Path.Combine(data, OmpExtensionArguments.PackageDirectoryName)).FullName;
            File.WriteAllText(Path.Combine(package, "package.json"), "{}");
            var exe = Path.Combine(data, "fake-omp.exe");
            File.WriteAllText(exe, "placeholder");
            OmpProviderCatalog.ResetToDefaults();
            using var cts = new CancellationTokenSource();
            using var ui = new UiHub(NullPompLogger.Instance);
            var launcher = new FakeAuthHelperLauncher();
            using var setup = new ProviderSetup(new ProviderCredentialStore(data, NullPompLogger.Instance), new FakeSettings(exe), new FakeHostEnv(data),
                new OmpExecutableResolver(), launcher, new PompSessionOptions { UserHome = data, AuthHelperProvidersTimeout = timeout }, ui,
                () => BridgeState.Running, (_, __) => Task.FromResult(new ResponseFrame { Success = true }), () => null, () => null, () => { },
                () => Task.CompletedTask, new CredentialEpoch(), () => false, (_, __) => Task.CompletedTask, NullPompLogger.Instance, cts.Token);
            run(setup, launcher, cts);
        }

        static Task Refresh(ProviderSetup setup) =>
            setup.HandleAsync(new JObject { ["requestId"] = Guid.NewGuid().ToString("N"), ["action"] = "listProviders" });

        static void Finish(Task task, string what)
        {
            if (!task.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException(what + " did not end.");
        }

        // The next dialog's response is a barrier for the helper's ordered frame reader.
        static void SendLate(FakeHelperProcess process, string id, string entry)
        {
            process.AnswerCatalog(id, entry);
            process.WaitUntilRead();
        }

        var patient = TimeSpan.FromSeconds(30);
        try
        {
            Scenario("answered", patient, (setup, launcher, _) =>
            {
                FakeHelperProcess? helper = null;
                string? request = null, atAccounts = null;
                launcher.CatalogRequested = (process, id, respond) =>
                {
                    helper = process; request = id;
                    // omp confirms the command first here: the accounts still have to wait for the catalog.
                    respond(true);
                    process.AnswerCatalog(id, "current");
                };
                launcher.AccountsRequested = () => atAccounts = Current();
                Finish(Refresh(setup), "The refresh");
                Check(atAccounts == "current", "The accounts were read before the catalog was applied: " + atAccounts);
                SendLate(helper!, request!, "duplicate");
                Check(Current() == "current", "A second answer to one request replaced its catalog: " + Current());
            });

            Scenario("refused", patient, (setup, launcher, _) =>
            {
                FakeHelperProcess? helper = null;
                string? request = null;
                launcher.CatalogRequested = (process, id, respond) =>
                {
                    helper = process; request = id;
                    process.AnswerCatalog(id, "early");
                    respond(false);
                };
                Finish(Refresh(setup), "The refresh");
                Check(Current() == "defaults", "The answer to a failed request was applied: " + Current());
                SendLate(helper!, request!, "late");
                Check(Current() == "defaults", "A late answer to a failed request was applied: " + Current());
            });

            // The deadline itself is the subject: the only case that waits for it.
            Scenario("expired", TimeSpan.FromSeconds(2), (setup, launcher, _) =>
            {
                FakeHelperProcess? helper = null;
                string? request = null;
                var reads = 0;
                launcher.CatalogRequested = (process, id, respond) => { helper = process; request = id; respond(true); };
                launcher.AccountsRequested = () => reads++;
                Finish(Refresh(setup), "The refresh");
                Check(request != null && reads == 1, "A catalog that never came kept the accounts from being read.");
                SendLate(helper!, request!, "late");
                Check(Current() == "defaults", "An answer after the deadline was applied: " + Current());
            });

            Scenario("canceled", patient, (setup, launcher, cts) =>
            {
                FakeHelperProcess? helper = null;
                string? request = null;
                using var asked = new ManualResetEventSlim();
                launcher.CatalogRequested = (process, id, respond) => { helper = process; request = id; respond(true); asked.Set(); };
                var refresh = Refresh(setup);
                Check(asked.Wait(patient), "The catalog was not requested.");
                cts.Cancel();
                Finish(refresh, "The canceled refresh");
                SendLate(helper!, request!, "late");
                Check(Current() == "defaults", "An answer after the cancellation was applied: " + Current());
            });

            // Two refreshes at once, again and again; every request is overtaken by answers to the one before it.
            Scenario("overlapping", patient, (setup, launcher, _) =>
            {
                string? previous = null, wrong = null;
                var requests = 0;
                var reads = 0;
                launcher.ProvidersRequested = process => { if (previous != null) process.AnswerCatalog(previous, "stale"); };
                launcher.CatalogRequested = (process, id, respond) =>
                {
                    if (previous != null) process.AnswerCatalog(previous, "stale");
                    process.AnswerCatalog(id, "answer-" + ++requests);
                    previous = id;
                    respond(true);
                };
                launcher.AccountsRequested = () =>
                {
                    reads++;
                    if (Current() != "answer-" + requests) wrong ??= Current() + " instead of answer-" + requests;
                };
                for (var round = 0; round < 25; round++)
                    Finish(Task.WhenAll(Task.Run(() => Refresh(setup)), Task.Run(() => Refresh(setup))), "Overlapping refreshes");
                Check(wrong == null, "The accounts were read with an older catalog: " + wrong);
                Check(requests == 50 && reads == 50 && Current() == "answer-50", $"Wrong catalog after {requests} requests and {reads} account reads: " + Current());
            });
        }
        finally { OmpProviderCatalog.ResetToDefaults(); }
        Console.WriteLine("PASS: a provider catalog is applied once, before the accounts are read; answers to ended requests never replace it.");
    }

    /// <summary>Open conversations share one catalog and its saved copy; an answer that is none leaves both, and the loaded list, alone.</summary>
    private static void CatalogReachesEveryConversation(string root)
    {
        var data = Path.Combine(root, "catalog-shared");
        var package = Directory.CreateDirectory(Path.Combine(data, OmpExtensionArguments.PackageDirectoryName)).FullName;
        File.WriteAllText(Path.Combine(package, "package.json"), "{}");
        var exe = Path.Combine(data, "fake-omp.exe");
        File.WriteAllText(exe, "placeholder");
        OmpProviderCatalog.ResetToDefaults();
        using var cts = new CancellationTokenSource();

        (ProviderSetup Setup, FakeAuthHelperLauncher Launcher, BlockingCollection<JObject> States, UiHub Ui) Open()
        {
            var states = new BlockingCollection<JObject>();
            var ui = new UiHub(NullPompLogger.Instance);
            ui.Attach(new RecordingChannel(states));
            var launcher = new FakeAuthHelperLauncher();
            var setup = new ProviderSetup(new ProviderCredentialStore(data, NullPompLogger.Instance), new FakeSettings(exe), new FakeHostEnv(data),
                new OmpExecutableResolver(), launcher, new PompSessionOptions { UserHome = data }, ui,
                () => BridgeState.Running, (_, __) => Task.FromResult(new ResponseFrame { Success = true }), () => null, () => null, () => { },
                () => Task.CompletedTask, new CredentialEpoch(), () => false, (_, __) => Task.CompletedTask, NullPompLogger.Instance, cts.Token);
            return (setup, launcher, states, ui);
        }

        static JObject WaitFor(BlockingCollection<JObject> states, Func<JObject, bool> wanted, string what)
        {
            var limit = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < limit)
                if (states.TryTake(out var state, TimeSpan.FromMilliseconds(100)) && wanted(state)) return state;
            throw new TimeoutException("Not published: " + what);
        }

        static JObject Refresh(ProviderSetup setup, BlockingCollection<JObject> states)
        {
            var id = Guid.NewGuid().ToString("N");
            setup.HandleAsync(new JObject { ["requestId"] = id, ["action"] = "listProviders" }).GetAwaiter().GetResult();
            return WaitFor(states, state => (string?)state["requestId"] == id, "the answer to listProviders");
        }

        static bool Offers(JObject state, string id) => state["apiKeyProviders"]!.Any(row => (string?)row["id"] == id);

        var first = Open();
        var second = Open();
        try
        {
            first.Launcher.CatalogRequested = (process, id, respond) => { process.AnswerCatalog(id, "shared-entry"); respond(true); };
            Check(Offers(Refresh(first.Setup, first.States), "shared-entry"), "The conversation that asked does not offer the new entry.");
            WaitFor(second.States, state => Offers(state, "shared-entry"), "the new entry in the other conversation");

            // No answer, or one POMP cannot read: what is known stays, in memory and on disk.
            var file = Path.Combine(data, "omp", "provider-catalog.json");
            var saved = File.ReadAllText(file);
            foreach (var payload in new[]
            {
                new JObject { ["unavailable"] = true },
                new JObject { ["apiKeys"] = new JArray() },
                new JObject { ["apiKeys"] = new JArray(new JObject { ["id"] = "x" }), ["storedUnder"] = new JArray(), ["selfHosted"] = new JArray(), ["keyVariables"] = new JArray() },
            })
            {
                first.Launcher.CatalogRequested = (process, id, respond) => { payload["requestId"] = id; process.SendCatalog(payload); respond(true); };
                Check(Offers(Refresh(first.Setup, first.States), "shared-entry") && File.ReadAllText(file) == saved, "An answer without a catalog changed the known one: " + payload);
            }

            // The provider list: rows nobody can read are a failure, no rows are an omp without providers.
            first.Launcher.CatalogRequested = (_, __, respond) => respond(false);
            first.Launcher.Providers = new JArray(new JObject { ["key"] = "renamed" });
            var failed = Refresh(first.Setup, first.States);
            Check(failed["providersError"] != null && failed["providers"]!.Any(row => (string?)row["id"] == "openai-codex"), "An unreadable provider list replaced the loaded one: " + failed["providers"]);
            first.Launcher.Providers = new JArray();
            var empty = Refresh(first.Setup, first.States);
            Check(empty["providersError"] == null && empty["providers"]!.Select(row => (string?)row["id"]).SequenceEqual(new[] { AcpCatalog.Provider }),
                "An empty provider list must leave exactly the row that is not omp's: " + empty["providers"]);
        }
        finally
        {
            first.Setup.Dispose();
            second.Setup.Dispose();
            first.Ui.Dispose();
            second.Ui.Dispose();
            OmpProviderCatalog.ResetToDefaults();
        }
        Console.WriteLine("PASS: a new provider catalog reaches every open conversation; an unreadable answer leaves the known catalog and provider list alone.");
    }

    private static void LocalServerLiveSyncContract(string parent)
    {
        var data = Path.Combine(parent, "local-sync");
        Directory.CreateDirectory(data);
        var fakeOmp = Path.Combine(data, "fake-omp.exe");
        File.WriteAllText(fakeOmp, "");

        var creds = new ProviderCredentialStore(data, NullPompLogger.Instance);
        var settings = new FakeSettings(fakeOmp) { ExtensionsEnabled = true };
        var env = new FakeHostEnv(data);
        var resolver = new OmpExecutableResolver();
        var launcher = new FakeAuthHelperLauncher();
        var options = new PompSessionOptions { UserHome = data };
        var states = new BlockingCollection<JObject>();
        var ui = new UiHub(NullPompLogger.Instance);
        ui.Attach(new RecordingChannel(states));
        using var cts = new CancellationTokenSource();

        var epoch = new CredentialEpoch();
        var syncCalls = new List<ModelListRefresh>();
        var localChangedEvents = 0;
        var syncedGeneration = 0;
        var refuseSync = false;
        var restartCalls = 0;
        var refreshInfoCalls = 0;
        epoch.LocalServersChanged += (_, __) => localChangedEvents++;

        using var setup = new ProviderSetup(creds, settings, env, resolver, launcher, options, ui,
            () => BridgeState.Running,
            (cmd, _) => Task.FromResult((string?)cmd["type"] == "get_available_models"
                ? new ResponseFrame { Success = true, Data = new JObject { ["models"] = new JArray() } }
                : new ResponseFrame { Success = true }),
            () => null, () => null, () => refreshInfoCalls++, () => { restartCalls++; return Task.CompletedTask; },
            epoch, () => epoch.Current != 0,
            (refresh, _) =>
            {
                syncCalls.Add(refresh);
                if (refuseSync) throw new TimeoutException("private server information");
                syncedGeneration = epoch.LocalServersGeneration;
                return Task.CompletedTask;
            },
            NullPompLogger.Instance, cts.Token)
        {
            LocalServersPending = () => syncedGeneration != epoch.LocalServersGeneration,
        };

        JObject WaitReply(string requestId)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (states.TryTake(out var payload, TimeSpan.FromMilliseconds(100)) && (string?)payload["requestId"] == requestId)
                    return payload;
            }
            throw new TimeoutException("Timed out waiting for setup/state reply " + requestId);
        }

        // 1. Adding a non-shared local server hot-syncs without advancing restart epoch.
        setup.HandleAsync(new JObject
        {
            ["requestId"] = "ls-add", ["action"] = "saveLocalServer",
            ["name"] = "Box A", ["address"] = "http://127.0.0.1:8080/v1", ["api"] = "openai-completions",
        }).GetAwaiter().GetResult();
        var sAdd = WaitReply("ls-add");
        Check(sAdd["error"] == null, "saveLocalServer add failed: " + sAdd["error"]);
        Check((bool?)sAdd["restartRecommended"] == false && epoch.Current == 0, "Adding a non-shared local server must not require restart.");
        Check(epoch.LocalServersGeneration == 1 && localChangedEvents == 1 && syncCalls.Count == 1 && syncCalls[0] == ModelListRefresh.SyncLocalServers && refreshInfoCalls == 1 && restartCalls == 0,
            "Adding a non-shared local server must immediately trigger SyncLocalServers without engine restart.");
        var boxId = (string)creds.LocalServers().OfType<JObject>().Single()["id"]!;

        // 2. Editing a non-shared local server hot-syncs without advancing restart epoch.
        setup.HandleAsync(new JObject
        {
            ["requestId"] = "ls-edit", ["action"] = "saveLocalServer",
            ["id"] = boxId, ["name"] = "Box A", ["address"] = "http://127.0.0.1:9090/v1", ["api"] = "openai-responses",
        }).GetAwaiter().GetResult();
        var sEdit = WaitReply("ls-edit");
        Check(sEdit["error"] == null && (bool?)sEdit["restartRecommended"] == false && epoch.Current == 0 && epoch.LocalServersGeneration == 2 && syncCalls.Count == 2,
            "Editing a non-shared local server must hot-sync without requiring restart.");

        // 3. Removing a non-shared local server hot-syncs and emits empty sync payload [].
        setup.HandleAsync(new JObject { ["requestId"] = "ls-rm", ["action"] = "removeLocalServer", ["id"] = boxId }).GetAwaiter().GetResult();
        var sRm = WaitReply("ls-rm");
        Check(sRm["error"] == null && (bool?)sRm["restartRecommended"] == false && epoch.Current == 0 && epoch.LocalServersGeneration == 3 && syncCalls.Count == 3,
            "Removing a non-shared local server must hot-sync without requiring restart.");
        Check(creds.NonSharedLocalServersSyncValue() == "[]", "Sync payload must be [] after removing the last non-shared server.");

        refuseSync = true;
        setup.HandleAsync(new JObject { ["requestId"] = "pending-save", ["action"] = "saveLocalServer",
            ["name"] = "Pending", ["address"] = "http://127.0.0.1:8080/v1" }).GetAwaiter().GetResult();
        var pending = WaitReply("pending-save");
        Check(pending["error"] == null && (bool?)pending["localServerSyncPending"] == true && pending["modelsError"] != null &&
            !pending.ToString().Contains("private server information"), "A saved but unapplied edit needs a safe retry notice, not a failed write.");
        var pendingId = (string)creds.LocalServers().OfType<JObject>().Single()["id"]!;
        setup.HandleAsync(new JObject { ["requestId"] = "pending-remove", ["action"] = "removeLocalServer", ["id"] = pendingId }).GetAwaiter().GetResult();
        var removed = WaitReply("pending-remove");
        Check((bool?)removed["localServerSyncPending"] == true && !removed["localServers"]!.Any() && removed["models"] == null,
            "An unapplied deletion must not present the old model list or hide the retry notice.");
        refuseSync = false;
        setup.HandleAsync(new JObject { ["requestId"] = "retry", ["action"] = "refreshModels" }).GetAwaiter().GetResult();
        var applied = WaitReply("retry");
        Check(applied["error"] == null && applied["localServerSyncPending"] == null && applied["modelsError"] == null && applied["models"] is JArray,
            "Refreshing after an acknowledged retry must clear the warning and restore the catalog.");

        // 4. Shared server edits and removals MUST still advance the restart epoch (NODE_EXTRA_CA_CERTS).
        var validCert = "-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----\n";
        creds.SaveSharedServer("RemotePC", "https://10.0.0.5:9443/v1", "shared-token-123456", validCert);
        var sharedId = (string)creds.LocalServers().OfType<JObject>().Single(s => (bool?)s["shared"] == true)["id"]!;
        Check(creds.NonSharedLocalServersSyncValue() == "[]", "NonSharedLocalServersSyncValue must exclude shared servers.");
        var launchJson = JArray.Parse(creds.LocalServersLaunchValue()!);
        Check((bool?)launchJson[0]["shared"] == true, "Launch payload must tag shared servers.");

        setup.HandleAsync(new JObject
        {
            ["requestId"] = "ls-shared-edit", ["action"] = "saveLocalServer",
            ["id"] = sharedId, ["name"] = "RemotePC Renamed", ["address"] = "https://10.0.0.5:9443/v1",
        }).GetAwaiter().GetResult();
        var sSharedEdit = WaitReply("ls-shared-edit");
        Check(sSharedEdit["error"] == null && (bool?)sSharedEdit["restartRecommended"] == true && epoch.Current == 1,
            "Editing a shared server must still require restart.");

        setup.HandleAsync(new JObject { ["requestId"] = "ls-shared-rm", ["action"] = "removeLocalServer", ["id"] = sharedId }).GetAwaiter().GetResult();
        var sSharedRm = WaitReply("ls-shared-rm");
        Check(sSharedRm["error"] == null && (bool?)sSharedRm["restartRecommended"] == true && epoch.Current == 2,
            "Removing a shared server must still require restart to drop its CA certificate.");

        // 5. Sync HMAC token and signature format.
        var tok = PompSession.CreateLocalModelsToken();
        Check(tok.Length == 64 && tok.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')), "Sync token must be 64 lowercase hex chars.");
        var sig1 = PompSession.SignLocalModelsSync(tok, "0123456789abcdef0123456789abcdef", "W10=");
        var sig2 = PompSession.SignLocalModelsSync(tok, "0123456789abcdef0123456789abcdef", "W10=");
        var sigOther = PompSession.SignLocalModelsSync(tok, "ffffffffffffffffffffffffffffffff", "W10=");
        Check(sig1.Length == 64 && sig1 == sig2 && sig1 != sigOther, "Sync HMAC signature must bind request id and payload.");
    }

    private sealed class FakeSettings : IPompSettings
    {
        public FakeSettings(string ompPath) { OmpExecutablePath = ompPath; }
        public string? OmpExecutablePath { get; }
        public OmpApprovalMode ApprovalMode => OmpApprovalMode.AlwaysAsk;
        public string? Model => null;
        public string? ThinkingLevel => null;
        public string? ExtraArguments => null;
        public bool ExtensionsEnabled { get; set; }
        public bool LoadOmpExtensions => ExtensionsEnabled;
        public bool LoadDiscoveredOmpExtensions => false;
        public bool BlockOmpNetworkTools => false;
        public bool VerifyAfterEdits => false;
        public bool IncludeEditorContextByDefault => false;
        public bool ComposerPredictions => false;
        public bool WordCompletion => false;
        public bool ShowTurnBenchmarks => false;
        public bool AutoExpandThinking => false;
        public bool ShowRemainingQuota => false;
        public IReadOnlyCollection<string> AlwaysAllowedPolicyKeys => Array.Empty<string>();
        public void AddAlwaysAllowed(string policyKey) { }
        public void RemoveAlwaysAllowed(string policyKey) { }
        public event EventHandler? Changed { add { } remove { } }
    }

    private sealed class FakeHostEnv : IPompHostEnvironment
    {
        public FakeHostEnv(string dataDir)
        {
            DataDirectory = dataDir;
            ExtensionDirectory = dataDir;
        }
        public string HostVersion => "test";
        public string VsVersion => "17.0";
        public string ExtensionDirectory { get; }
        public string DataDirectory { get; }
        public Task<string> GetWorkspaceRootAsync(CancellationToken token) => Task.FromResult(DataDirectory);
        public void ShowLog() { }
        public void ShowSettings() { }
    }

    private sealed class RecordingChannel : IUiChannel
    {
        private readonly BlockingCollection<JObject> _states;
        public RecordingChannel(BlockingCollection<JObject> states) { _states = states; }
        public bool IsReady => true;
        public event EventHandler<UiMessage>? MessageReceived { add { } remove { } }
        public Task PostAsync(UiMessage message, CancellationToken cancellationToken = default)
        {
            if (message.Type == UiMessageTypes.SetupState && message.Payload is JObject obj) _states.Add((JObject)obj.DeepClone());
            return Task.CompletedTask;
        }
    }

    private sealed class FakeAuthHelperLauncher : IOmpProcessLauncher
    {
        private readonly object _stateLock = new object();
        private readonly List<(long Id, string Label)> _accounts = new List<(long, string)>
        {
            (1, "one@example.com"),
            (2, "two@example.com"),
        };
        public int AuthBrokerLogoutCalls;
        // Called while the helper handles the command, before it answers it; a catalog request is answered by its handler.
        public Action<FakeHelperProcess>? ProvidersRequested;
        public Action<FakeHelperProcess, string, Action<bool>>? CatalogRequested;
        public Action? AccountsRequested;
        /// <summary>The rows of get_login_providers; null: one signed-in OpenAI Codex.</summary>
        public JArray? Providers;

        public IOmpProcess Start(OmpLaunchOptions options)
        {
            if (options.Arguments.Contains("auth-broker")) Interlocked.Increment(ref AuthBrokerLogoutCalls);
            return new FakeHelperProcess(this, _stateLock, _accounts);
        }
    }

    private sealed class FakeHelperProcess : IOmpProcess
    {
        private const string CatalogCommand = "/" + OmpProviderCatalog.Command + " ";
        private readonly FakeAuthHelperLauncher _owner;
        private readonly object _stateLock;
        private readonly List<(long Id, string Label)> _accounts;
        private readonly SemaphoreSlim _dialogAnswered = new SemaphoreSlim(0);
        private readonly DuplexPipeStream _stdout = new DuplexPipeStream();
        private readonly MemoryStream _stderr = new MemoryStream();
        private readonly CommandInputStream _stdin;
        private bool _exited;

        public FakeHelperProcess(FakeAuthHelperLauncher owner, object stateLock, List<(long Id, string Label)> accounts)
        {
            _owner = owner;
            _stateLock = stateLock;
            _accounts = accounts;
            _stdin = new CommandInputStream(HandleCommand);
            // Emit ready frame immediately so WaitReadyAsync completes.
            Emit(new JObject { ["type"] = OmpFrameTypes.Ready, ["version"] = "19.7.1" });
        }

        public int Id => 4242;
        public Stream StandardInput => _stdin;
        public Stream StandardOutput => _stdout;
        public Stream StandardError => _stderr;
        public bool HasExited => _exited;
        public int? ExitCode => _exited ? 0 : (int?)null;
        public event EventHandler? Exited;

        /// <summary>Reports a catalog whose only entry is <paramref name="entry"/>.</summary>
        public void AnswerCatalog(string requestId, string entry) => SendCatalog(new JObject
        {
            ["requestId"] = requestId, ["apiKeys"] = new JArray { new JArray(entry, entry, "CATALOG_TEST_API_KEY") },
        });

        public void SendCatalog(JObject payload) => Emit(new JObject
        {
            ["type"] = OmpFrameTypes.ExtensionUiRequest, ["id"] = Guid.NewGuid().ToString("N"), ["method"] = OmpUiMethods.Notify,
            ["message"] = OmpProviderCatalog.Command + ":" + Convert.ToBase64String(Encoding.UTF8.GetBytes(payload.ToString(Formatting.None))),
        });

        /// <summary>The host reads frames in order and declines a dialog nobody handles: then it has read everything before it.</summary>
        public void WaitUntilRead()
        {
            Emit(new JObject { ["type"] = OmpFrameTypes.ExtensionUiRequest, ["id"] = Guid.NewGuid().ToString("N"), ["method"] = OmpUiMethods.Confirm });
            if (!_dialogAnswered.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("The host did not read the helper's output.");
        }

        private void HandleCommand(JObject cmd)
        {
            var id = (string?)cmd["id"];
            var type = (string?)cmd["type"];
            lock (_stateLock)
            {
                if (type == "extension_ui_response") _dialogAnswered.Release();
                else if (type == "prompt" && ((string?)cmd["message"])?.StartsWith(CatalogCommand, StringComparison.Ordinal) == true)
                {
                    _owner.CatalogRequested?.Invoke(this, ((string)cmd["message"]!).Substring(CatalogCommand.Length),
                        success => Emit(new JObject { ["type"] = "response", ["id"] = id, ["command"] = type, ["success"] = success }));
                }
                else if (type == "get_login_providers")
                {
                    _owner.ProvidersRequested?.Invoke(this);
                    Emit(new JObject
                    {
                        ["type"] = "response", ["id"] = id, ["command"] = type, ["success"] = true,
                        ["data"] = new JObject
                        {
                            ["providers"] = _owner.Providers?.DeepClone() ?? new JArray(new JObject
                            {
                                ["id"] = "openai-codex", ["name"] = "OpenAI Codex",
                                ["available"] = true, ["authenticated"] = _accounts.Count > 0,
                            }),
                        },
                    });
                }
                else if (type == "get_logout_accounts")
                {
                    _owner.AccountsRequested?.Invoke();
                    Emit(new JObject
                    {
                        ["type"] = "response", ["id"] = id, ["command"] = type, ["success"] = true,
                        ["data"] = new JObject
                        {
                            ["accounts"] = new JArray(_accounts.Select((a, idx) => new JObject
                            {
                                ["credentialId"] = a.Id, ["label"] = a.Label,
                                ["detail"] = "oauth #" + a.Id, ["type"] = "oauth", ["active"] = idx == 0,
                            })),
                        },
                    });
                }
                else if (type == "logout")
                {
                    var credId = (long?)cmd["credentialId"];
                    var removed = _accounts.RemoveAll(a => a.Id == credId) > 0;
                    var data = new JObject();
                    if (_accounts.Count > 0) data["remainingSource"] = "oauth";
                    Emit(new JObject
                    {
                        ["type"] = "response", ["id"] = id, ["command"] = type, ["success"] = removed,
                        ["data"] = removed ? data : null,
                        ["error"] = removed ? null : $"Credential {credId} is not stored for openai-codex",
                    });
                }
            }
        }

        private void Emit(JObject frame)
        {
            var bytes = Encoding.UTF8.GetBytes(frame.ToString(Formatting.None) + "\n");
            _stdout.WriteData(bytes);
        }

        public void Kill()
        {
            if (_exited) return;
            _exited = true;
            _stdout.Complete();
            Exited?.Invoke(this, EventArgs.Empty);
        }

        public void Dispose() => Kill();
    }

    internal sealed class CommandInputStream : Stream
    {
        private readonly Action<JObject> _onCommand;
        private readonly MemoryStream _buffer = new MemoryStream();
        public CommandInputStream(Action<JObject> onCommand) { _onCommand = onCommand; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            for (var i = 0; i < count; i++)
            {
                var b = buffer[offset + i];
                if (b == (byte)'\n')
                {
                    var line = Encoding.UTF8.GetString(_buffer.ToArray()).Trim();
                    _buffer.SetLength(0);
                    if (line.Length > 0) _onCommand(JObject.Parse(line));
                }
                else _buffer.WriteByte(b);
            }
        }
    }

    internal sealed class DuplexPipeStream : Stream
    {
        private readonly BlockingCollection<byte[]> _chunks = new BlockingCollection<byte[]>();
        private byte[]? _current;
        private int _pos;

        public void WriteData(byte[] bytes)
        {
            // A delayed reply may meet the end of the process: there is nobody left to read it.
            try { _chunks.Add(bytes); }
            catch (InvalidOperationException) { }
        }

        public void Complete() => _chunks.CompleteAdding();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            while (_current == null || _pos >= _current.Length)
            {
                if (!_chunks.TryTake(out _current, Timeout.Infinite)) return 0;
                _pos = 0;
            }
            var n = Math.Min(count, _current.Length - _pos);
            Buffer.BlockCopy(_current, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.Run(() => Read(buffer, offset, count), cancellationToken);
    }
}
