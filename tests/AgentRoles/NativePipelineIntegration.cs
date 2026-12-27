// From the repository root: set POMP_TEST_PIPELINE_ENGINE to an installed official omp (omp.exe, or npm's omp.cmd), then dotnet run --project tests/AgentRoles.
// Requires Git, Node and the extension's built vendor/rule-deps.mjs. Only the desktop and model endpoint are supplied by the test.
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Tools;
using Pomp.Ui;

internal static class NativePipelineIntegration
{
    private static readonly string[] Members = { "maker", "checker", "finisher" };
    private const string Team = "assembly";

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static void Run(string root)
    {
        if (Environment.GetEnvironmentVariable("POMP_TEST_PIPELINE_ENGINE") is not string engine)
        {
            Console.WriteLine("SKIP: native pipeline integration did not run. Set POMP_TEST_PIPELINE_ENGINE to an installed official omp.");
            return;
        }
        var sandbox = Directory.CreateDirectory(Path.Combine(root, "pipeline")).FullName;
        var repo = Directory.CreateDirectory(Path.Combine(sandbox, "repo")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(sandbox, "home")).FullName;
        var host = new OfflineKnowledgeHost(repo, Path.Combine(sandbox, "data"));
        engine = Path.GetFullPath(engine);
        var searchPath = Environment.GetEnvironmentVariable("PATH");
        InstallBundle(host.ExtensionDirectory, engine);

        // The production worktree implementation runs Git directly. Don't inherit another repository's
        // index, the user's hooks, signing settings, filters or global ignores, even when run from a hook.
        var gitVariables = Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var key in gitVariables.Keys) Environment.SetEnvironmentVariable(key, null);
            Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", Path.Combine(home, ".gitconfig"));
            PrepareRepo(repo);
            using var server = StartServer(repo, home);
            try
            {
                var ready = server.StandardOutput.ReadLineAsync();
                Check(ready.Wait(30000) && ready.Result != null, "The pipeline loopback server did not start.");
                var store = new ProviderCredentialStore(host.DataDirectory, NullPompLogger.Instance);
                var model = store.SaveLocalServer(null, "Proof", ready.Result, null) + "/local-test";
                Exercise(host, repo, home, model, engine);
                server.StandardInput.Close();
                Check(server.WaitForExit(5000) && server.ExitCode == 0, "The model did not observe the expected native members and file reads.");
            }
            finally
            {
                if (!server.HasExited) { server.Kill(); server.WaitForExit(5000); }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", null);
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", null);
            Environment.SetEnvironmentVariable("PATH", searchPath);
            foreach (var pair in gitVariables) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            // Windows Git leaves read-only objects; Program deletes the sandbox recursively.
            var objects = Path.Combine(repo, ".git", "objects");
            if (Directory.Exists(objects))
                foreach (var file in Directory.EnumerateFiles(objects, "*", SearchOption.AllDirectories))
                    if ((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, FileAttributes.Normal);
        }
        Console.WriteLine("PASS: real native team shared disk changes, published one approval-only patch and stopped at a failed member.");
    }

    /// <summary>
    /// Copies the POMP extension package as the VSIX lays it out, and puts <paramref name="engine"/> first on this process's PATH:
    /// the package ships no engine, so the session finds it as it finds a user's own omp.
    /// </summary>
    internal static void InstallBundle(string extension, string engine)
    {
        // The session must find this very file in its folder: it would start another omp there, or install one when it finds none.
        engine = Path.GetFullPath(engine);
        var folder = Path.GetDirectoryName(engine);
        Check(string.Equals(new OmpExecutableResolver(null, key => key == "PATH" ? folder : null).Resolve(null).Path, engine, StringComparison.OrdinalIgnoreCase),
            "Not the omp that is found in its folder: " + engine);
        Environment.SetEnvironmentVariable("PATH", folder + ";" + Environment.GetEnvironmentVariable("PATH"));
        var source = Path.Combine("src", "Pomp.OmpExtension");
        Check(File.Exists(Path.Combine(source, "vendor", "rule-deps.mjs")), "Run npm ci --ignore-scripts and npm run build:vendor in " + source);
        var package = Path.Combine(extension, OmpExtensionArguments.PackageDirectoryName);
        Directory.CreateDirectory(package);
        File.Copy(Path.Combine(source, "package.json"), Path.Combine(package, "package.json"));
        foreach (var part in new[] { "extensions", "lib", "vendor", "teams", "skills", "builtin-roles" }
            .Select(name => Path.Combine(source, name)).Where(Directory.Exists))
        foreach (var file in Directory.EnumerateFiles(part, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(package, file.Substring(source.Length + 1));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private static void PrepareRepo(string repo)
    {
        void Git(string arguments)
        {
            using var process = Process.Start(new ProcessStartInfo("git", arguments) { WorkingDirectory = repo, UseShellExecute = false, CreateNoWindow = true })!;
            if (!process.WaitForExit(30000)) { process.Kill(); throw new TimeoutException("git " + arguments); }
            Check(process.ExitCode == 0, "git " + arguments + " failed.");
        }
        var seed = Path.Combine(repo, "seed.txt");
        File.WriteAllText(seed, "committed-seed");
        Git("init -q");
        Git("add seed.txt");
        Git("-c user.name=POMP -c user.email=pomp@example.test commit -q -m baseline");
        File.WriteAllText(seed, "disk-only-seed");
    }

    private static readonly string[] Inherit = { "PATH", "SystemRoot", "ComSpec", "PATHEXT" };
    private static Process StartServer(string repo, string home)
    {
        var script = Path.GetFullPath(Path.Combine("tests", "AgentRoles", "isolated-team-host.mjs"));
        var start = new ProcessStartInfo("node", "\"" + script + "\" " + string.Join(" ", Members))
        {
            WorkingDirectory = repo, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
        };
        start.EnvironmentVariables.Clear();
        foreach (var key in Inherit) start.EnvironmentVariables[key] = Environment.GetEnvironmentVariable(key);
        start.EnvironmentVariables["HOME"] = start.EnvironmentVariables["USERPROFILE"] = home;
        return Process.Start(start)!;
    }

    internal sealed class OfflineLauncher(string home, string model) : IOmpProcessLauncher
    {
        public IOmpProcess Start(OmpLaunchOptions launch)
        {
            var env = launch.Environment;
            foreach (string key in Environment.GetEnvironmentVariables().Keys)
                if (!Inherit.Contains(key, StringComparer.OrdinalIgnoreCase) && !env.ContainsKey(key)) env[key] = string.Empty;
            env["HOME"] = env["USERPROFILE"] = env["TMP"] = env["TEMP"] = home;
            env["APPDATA"] = env["LOCALAPPDATA"] = Directory.CreateDirectory(Path.Combine(home, "app")).FullName;
            env["OMP_AGENT_DIR"] = env["PI_CODING_AGENT_DIR"] = Directory.CreateDirectory(Path.Combine(home, ".omp", "agent")).FullName;
            env["PI_NATIVE_CACHE_DIR"] = Path.Combine(home, "native");
            foreach (var key in new[] { "XDG_DATA_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME" })
                env[key] = Directory.CreateDirectory(Path.Combine(home, key)).FullName;
            env["GIT_CONFIG_NOSYSTEM"] = "1";
            env["GIT_CONFIG_GLOBAL"] = Path.Combine(home, ".gitconfig");
            env["OMP_SKIP_SETUP"] = env["PI_NO_TITLE"] = "1";
            env["PI_AUTO_QA_PUSH"] = "0";
            env["HTTP_PROXY"] = env["HTTPS_PROXY"] = env["ALL_PROXY"] = "http://127.0.0.1:1";
            env["NO_PROXY"] = "localhost,127.0.0.1";
            foreach (var arg in new[] { "--offline", "--no-prewalk", "--no-skills", "--no-rules", "--no-context-files", "--model", model })
                launch.Arguments.Add(arg);
            return new SystemOmpProcessLauncher().Start(launch);
        }
    }

    private static void Exercise(OfflineKnowledgeHost host, string repo, string home, string model, string engine)
    {
        var options = new PompSessionOptions { UserHome = home, UserTeamsDirectory = Path.Combine(host.DataDirectory, "teams"), AntigravityCliLocator = () => null };
        var roster = new AgentRoster(repo, home, options.UserTeamsDirectory);
        Directory.CreateDirectory(roster.ProjectRolesDirectory!);
        foreach (var role in Members)
            File.WriteAllText(Path.Combine(roster.ProjectRolesDirectory!, role + ".md"),
                $"---\nname: {role}\ndescription: {role} stage\ntools: read, write\nmodel: {model}\n---\nPIPELINE_ROLE_{role}\n");
        roster.SaveTeam("project", new JObject { ["id"] = Team, ["title"] = "Assembly", ["members"] = new JArray(Members), ["mode"] = "pipeline", ["isolation"] = true }, null);

        using var page = new Page();
        using var session = new PompSession(new KnowledgeGuardChecks.Approver(), host, host, new CustomToolRegistry(), page, new OfflineLauncher(home, model), options);
        session.InitializeConversation(repo, null, null, new ConversationPartnerPayload { Kind = "team", Id = Team });
        session.AttachUi(page);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // As in ProblemEngineIntegration: a new copy of the engine.
        session.EnsureStartedAsync(timeout.Token).GetAwaiter().GetResult();
        session.WaitForConversationAsync(timeout.Token).GetAwaiter().GetResult();
        Check(string.Equals((string?)page.Receive(UiMessageTypes.EngineInfo)["path"], engine, StringComparison.OrdinalIgnoreCase),
            "The host did not start the engine under test.");
        var id = (string)page.Receive(UiMessageTypes.SessionInfo, p => !string.IsNullOrEmpty((string?)p["sessionId"]))["sessionId"]!;
        void Unchanged() => Check(File.ReadAllText(Path.Combine(repo, "seed.txt")) == "disk-only-seed" &&
            Members.All(role => !File.Exists(Path.Combine(repo, role + ".txt"))), "A member changed the original before approval.");

        page.Turn(id, "complete", "completed");
        var item = page.Pending();
        Check((string?)item["agent"] == "Assembly", "The patch was not attributed to the team: " + item);
        var path = (string)item["patchPath"]!;
        var diff = File.ReadAllText(path);
        Check(item["files"]!.Select(f => (string)f["path"]!).OrderBy(x => x).SequenceEqual(Members.Select(m => m + ".txt").OrderBy(x => x)) &&
            Members.All(m => diff.Contains("+" + m + "-contribution-1")), "The pending patch did not combine all three contributions: " + diff);
        Unchanged();

        // Leave the first result pending: a failed run must neither publish a partial patch nor replace the existing one.
        page.Turn(id, "fail", "error");
        // Worktree disposal is asynchronous; don't walk a repository while Git is still removing the copy.
        var trees = ProjectData.Folder(repo, "wt");
        Check(SpinWait.SpinUntil(() => !Directory.EnumerateDirectories(trees).Any(), 30000), "Pipeline worktrees were not released.");
        page.Send(IsolationResults.CommandMessage, new { action = "refresh", requestId = "after-failure" });
        page.Receive(IsolationResults.StateMessage, p => (string?)p["requestId"] == "after-failure");
        Check((string?)page.Pending()["id"] == (string?)item["id"] && File.ReadAllText(path) == diff &&
            Directory.EnumerateFiles(repo, "*.patch", SearchOption.AllDirectories).Single() == path, "A failed turn published or replaced a patch.");
        Unchanged();
        page.Send(IsolationResults.CommandMessage, new { action = "apply", requestId = "apply", root = repo, id = (string)item["id"]! });
        var permission = page.Receive(UiMessageTypes.PermissionRequest);
        Check((string?)permission["toolName"] == IsolationResults.ApplyToolName && (string?)permission["diff"] == diff,
            "The approval did not present the complete team diff.");
        Unchanged();
        page.Allow(permission);
        var applied = page.Receive(IsolationResults.StateMessage, p => (string?)p["requestId"] == "apply");
        Check((string?)applied["items"]!.Single()["status"] == "applied" && Members.All(m => File.ReadAllText(Path.Combine(repo, m + ".txt")) == m + "-contribution-1") &&
            File.ReadAllText(Path.Combine(repo, "seed.txt")) == "disk-only-seed", "Approved patch did not apply exactly once: " + applied);
        session.Bridge.StopAsync(false, CancellationToken.None).GetAwaiter().GetResult();
    }

    private sealed class Page : IUiChannel, IPompLogger, IDisposable
    {
        private readonly BlockingCollection<UiMessage> messages = new BlockingCollection<UiMessage>();
        private readonly ConcurrentQueue<string> trail = new ConcurrentQueue<string>();
        private void Note(string text) => trail.Enqueue(DateTime.Now.ToString("HH:mm:ss.fff ") + (text.Length > 400 ? text.Substring(0, 400) : text));
        private JObject? item;
        public bool IsReady => true;
        public event EventHandler<UiMessage>? MessageReceived;
        public void Log(PompLogLevel level, string message, Exception? exception = null)
        {
            Note(level + " " + message + " " + exception?.Message);
            if (level >= PompLogLevel.Warning) Console.Error.WriteLine(message + " " + exception?.Message);
        }
        public Task PostAsync(UiMessage message, CancellationToken cancellationToken = default)
        {
            Note(message.Type + " " + message.Payload?.ToString(Newtonsoft.Json.Formatting.None));
            if (message.Type is UiMessageTypes.EngineInfo or UiMessageTypes.SessionInfo or UiMessageTypes.PermissionRequest or UiMessageTypes.DialogRequest or
                UiMessageTypes.ChatTurnStarted or UiMessageTypes.ChatTurnEnd or UiMessageTypes.Error or IsolationResults.StateMessage)
                messages.Add(message, cancellationToken);
            return Task.CompletedTask;
        }
        internal void Send(string type, object payload) => MessageReceived?.Invoke(this, new UiMessage(type, payload));
        internal void Allow(JObject p) => Send(UiMessageTypes.PermissionRespond, new { requestId = (string)p["requestId"]!, decision = "allow" });
        // A team turn starts one omp after another in an empty home. Each may take over ten seconds ("Still starting" in its output).
        private const int Patience = 180000;
        internal JObject Receive(string type, Func<JObject, bool>? match = null)
        {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < Patience && messages.TryTake(out var message, Math.Max(0, Patience - (int)clock.ElapsedMilliseconds)))
            {
                var p = message.Payload!;
                if (message.Type == UiMessageTypes.Error) throw new InvalidOperationException("Chat error: " + p);
                if (message.Type == IsolationResults.StateMessage) item = (JObject?)p["items"]!.SingleOrDefault();
                if (message.Type == type && (match == null || match(p))) return p;
                if (message.Type == UiMessageTypes.DialogRequest)
                {
                    var choice = (string?)p["options"]?[0];
                    Check(choice == "Write one contribution per member in the isolated copy", "Unexpected team question: " + p);
                    Send(UiMessageTypes.DialogRespond, new { requestId = (string)p["requestId"]!, value = choice });
                }
                if (message.Type == UiMessageTypes.PermissionRequest)
                {
                    Check((string?)p["toolName"] != IsolationResults.ApplyToolName, "The host applied a patch without a review action.");
                    Allow(p);
                }
            }
            Note("(timeout)");
            throw new TimeoutException("No matching " + type + " from the pipeline session.\n" + string.Join("\n", trail.Skip(Math.Max(0, trail.Count - 80))));
        }
        internal JObject Pending()
        {
            if (item == null) Receive(IsolationResults.StateMessage, p => p["items"]!.Any());
            Check((string?)item!["status"] == "pending", "Expected a reviewable team patch: " + item);
            return item!;
        }
        internal void Turn(string sessionId, string clientMessageId, string status)
        {
            // Startup refresh may queue this send and assign it a queue ID. Check
            // what was actually dispatched, then correlate the end by prompt ID.
            var text = "Process the next contribution: " + clientMessageId;
            Send(UiMessageTypes.ChatSend, new { sessionId, clientMessageId, text, includeEditorContext = false });
            var start = Receive(UiMessageTypes.ChatTurnStarted);
            Check((string?)start["text"] == text && (string?)start["team"] == Team, "Wrong team turn: " + start);
            var end = Receive(UiMessageTypes.ChatTurnEnd);
            Check((string?)end["promptId"] == (string?)start["promptId"] && (string?)end["status"] == status &&
                (status != "error" || !string.IsNullOrWhiteSpace((string?)end["error"]?["message"])), "Unexpected team turn outcome: " + end);
        }
        public void Dispose()
        {
            // Set to a file to see where a slow run waited.
            if (Environment.GetEnvironmentVariable("POMP_TEST_TRACE") is string file) File.WriteAllLines(file, trail);
            messages.Dispose();
        }
    }
}
