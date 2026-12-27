// Offline: dotnet run --project tests/AgentRoles -- --external-omp.
// The user's own omp/bun: resolution, automatic install (a fake launcher and download; no official script ever runs), its version output, the config
// overlay, the runtime provider catalog, the model list POMP completes for model sharing and empty usage windows.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Adapters;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Features.ModelShare;
using Pomp.Hosting;
using Pomp.Protocol;
using Pomp.Tools;
using Pomp.Ui;

internal static class ExternalOmpChecks
{
    private const string ProcessOmp = @"C:\onpath\omp.exe";
    private const string RegistryOmp = @"C:\registry\omp.exe";
    private const string LocalOmp = @"C:\local\omp\omp.exe";
    private const string BunGlobalOmp = @"C:\user\.bun\bin\omp.exe";
    private const string NpmOmp = @"C:\roaming\npm\omp.cmd";
    private const string HomeBun = @"C:\user\.bun\bin\bun.exe";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync()
    {
        Resolution();
        BunResolution();
        RegisteredVariables();
        UnusualConfiguredPaths();
        LockableFiles();
        await InstallerLeavesExistingAndBrokenPathsAloneAsync();
        await ConcurrentInstallsRunOnceAsync();
        await InstallerFallsBackToBunAsync();
        await FailedInstallCoolsDownAsync();
        await ChangedScriptsNeverRunAsync();
        await DownloadFailuresFallBackAsync();
        await CancelledInstallsStopAsync();
        await PowerShellRunsOnlyThePinnedBytesAsync();
        VersionOutput();
        Overlay();
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "pomp-external-omp-" + Guid.NewGuid().ToString("N"))).FullName;
        BundledEngineFolderIsIgnored(root);
        DisposedWriteHoldsLetGo(root);
        CancelledConsoleLoginEndsItsChildren(root);
        await CancelledSignInKeepsItsTokenAsync(root);
        UserRoleNameReplacesTheBuiltin(root);
        UnusableUserRolesFolderIsSkipped(root);
        FailedShareSaveChangesNothing(root);
        SavedCatalogReachesTheFirstLaunch(root);
        BrokenConfiguredPathIsRefused(root);
        // Not in a finally: a file still in use after a failed check would hide which check failed.
        Directory.Delete(root, true);
        ProviderCatalog();
        ProviderListFollowsTheCatalog();
        await EffortsComeFromOmpAsync();
        await OwnModelListRunsOnceAsync();
        ModelShareEfforts();
        EmptyUsageWindows();
        Console.WriteLine("PASS: external omp resolution, broken configured paths, the child's PATH, a cancelled console sign-in, built-in role names, model share settings, automatic install, version output, overlay tool commands, provider catalog and its saved copy, shared model efforts and usage windows.");
    }

    /// <summary>The files and environment of a PC; the registered PATH is re-read on every lookup, as the registry is.</summary>
    private sealed class Machine
    {
        private readonly ConcurrentDictionary<string, bool> files = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        public string ProcessPath = @"C:\onpath";
        public string RegistryPath = @"C:\registry";
        public readonly Dictionary<string, string> Registered = new Dictionary<string, string>();

        public Machine(params string[] present) { foreach (var file in present) Add(file); }
        public void Add(string file) => files[file] = true;
        public void Remove(string file) => files.TryRemove(file, out _);

        public OmpExecutableResolver Resolver() => new OmpExecutableResolver(
            files.ContainsKey,
            name => name switch
            {
                "PATH" => ProcessPath,
                "LOCALAPPDATA" => @"C:\local",
                "USERPROFILE" => @"C:\user",
                "APPDATA" => @"C:\roaming",
                _ => null,
            },
            name => name == "PATH" ? RegistryPath : Registered.TryGetValue(name, out var value) ? value : null);
    }

    private static void Resolution()
    {
        const string configured = @"C:\chosen\omp.exe";
        var machine = new Machine(configured, ProcessOmp, RegistryOmp, LocalOmp, BunGlobalOmp, NpmOmp);
        var resolver = machine.Resolver();
        void Expect(OmpExecutableResolution actual, string path, string source) =>
            Check(actual.Path == path && actual.Source == source, $"Expected {path} from {source}, got {actual.Path} from {actual.Source}.");

        var chosen = resolver.Resolve(configured, includeRegistryPath: true);
        Expect(chosen, configured, "settings");
        Check(chosen.ConfiguredPathProblem == null, "A working configured path reported a problem.");
        // npm puts a shell script "omp" next to "omp.cmd"; Windows cannot start it.
        machine.Add(NpmOmp);
        machine.Add(@"C:\roaming\npm\omp");
        Expect(resolver.Resolve(@"C:\roaming\npm\omp", includeRegistryPath: true), NpmOmp, "settings");
        machine.Remove(NpmOmp);
        Check(resolver.Resolve(@"C:\roaming\npm\omp", includeRegistryPath: true).ConfiguredPathProblem != null, "A shell script was taken for omp.");
        machine.Add(NpmOmp);
        machine.Remove(configured);
        var broken = resolver.Resolve(configured, includeRegistryPath: true);
        Expect(broken, ProcessOmp, "PATH");
        Check(broken.ConfiguredPathProblem != null, "A missing configured path went unreported.");
        machine.Remove(ProcessOmp);
        Expect(resolver.Resolve(null, includeRegistryPath: true), RegistryOmp, "PATH");
        Expect(resolver.Resolve(null, includeRegistryPath: false), LocalOmp, "well-known");
        machine.Remove(RegistryOmp);
        Expect(resolver.Resolve(null, includeRegistryPath: true), LocalOmp, "well-known");
        machine.Remove(LocalOmp);
        Expect(resolver.Resolve(null, includeRegistryPath: true), BunGlobalOmp, "well-known");
        machine.Remove(BunGlobalOmp);
        Expect(resolver.Resolve(null, includeRegistryPath: true), NpmOmp, "well-known");
        machine.Remove(NpmOmp);
        Check(!resolver.Resolve(null, includeRegistryPath: true).Found, "omp was found on a PC without one.");

        // An installer only changes the registered PATH; the running process keeps its old one.
        machine.RegistryPath = @"C:\registry;C:\just-installed";
        machine.Add(@"C:\just-installed\omp.exe");
        Expect(resolver.Resolve(null, includeRegistryPath: true), @"C:\just-installed\omp.exe", "PATH");
    }

    private static void BunResolution()
    {
        const string onPath = @"C:\onpath\bun.exe";
        const string registered = @"C:\registry\bun.exe";
        var machine = new Machine(onPath, registered, HomeBun);
        var resolver = machine.Resolver();
        Check(resolver.ResolveBun(includeRegistryPath: true) == onPath, "bun on PATH was not preferred.");
        machine.Remove(onPath);
        Check(resolver.ResolveBun(includeRegistryPath: true) == registered, "bun on the registered PATH was not found.");
        Check(resolver.ResolveBun(includeRegistryPath: false) == HomeBun, "The registered PATH was read although not asked for.");
        machine.Remove(registered);
        Check(resolver.ResolveBun(includeRegistryPath: true) == HomeBun, "bun in the user profile was not found.");
        machine.Remove(HomeBun);
        Check(resolver.ResolveBun(includeRegistryPath: true) == null, "bun was found on a PC without one.");
    }

    /// <summary>Variables registered after this process started: in PATH entries, as bun's folder, and in the PATH a child gets.</summary>
    private static void RegisteredVariables()
    {
        var machine = new Machine(@"D:\tools\omp\omp.exe") { RegistryPath = @"%TOOLS%\omp;%UNKNOWN%\bin;C:\onpath\;C:\Program Files\nodejs" };
        machine.Registered["TOOLS"] = @"D:\tools";
        machine.Registered["BUN_INSTALL"] = @"D:\bun";
        var resolver = machine.Resolver();
        Check(resolver.Resolve(null, includeRegistryPath: true).Path == @"D:\tools\omp\omp.exe", "A variable in the registered PATH was not expanded.");
        Check(resolver.ChildPath(@"C:\onpath", NpmOmp) == @"C:\onpath;D:\tools\omp;%UNKNOWN%\bin;C:\Program Files\nodejs;C:\roaming\npm",
            "The npm omp.cmd would not find node: " + resolver.ChildPath(@"C:\onpath", NpmOmp));

        machine.Remove(@"D:\tools\omp\omp.exe");
        foreach (var file in new[] { @"D:\bun\bin\omp.exe", @"D:\bun\bin\bun.exe", BunGlobalOmp, HomeBun }) machine.Add(file);
        Check(resolver.Resolve(null, includeRegistryPath: true).Path == @"D:\bun\bin\omp.exe" && resolver.ResolveBun(includeRegistryPath: true) == @"D:\bun\bin\bun.exe",
            "BUN_INSTALL was ignored.");
        machine.Registered["BUN_INSTALL"] = @"""%TOOLS%\bun""";
        machine.Add(@"D:\tools\bun\bin\bun.exe");
        Check(resolver.ResolveBun(includeRegistryPath: true) == @"D:\tools\bun\bin\bun.exe", "A quoted BUN_INSTALL with a variable was ignored.");
        // The relative results exist here, so an accepted value would be returned.
        foreach (var file in new[] { @"bin\bun.exe", @"bun\bin\bun.exe", @"C:bun\bin\bun.exe", @"\bun\bin\bun.exe" }) machine.Add(file);
        foreach (var unusable in new[] { "\"\"", "\" \"", "bun", "C:bun", @"\bun", "C:\\bad|name" })
        {
            machine.Registered["BUN_INSTALL"] = unusable;
            Check(resolver.ResolveBun(includeRegistryPath: true) == HomeBun, "BUN_INSTALL=" + unusable + " gave " + resolver.ResolveBun(includeRegistryPath: true));
        }

        machine.RegistryPath = @"C:\registry";
        foreach (var folder in new[] { @"C:\a;b\omp", @"C:\%TOOLS%\omp" })
            Check(resolver.ChildPath(@"C:\onpath", folder + @"\omp.cmd") == @"C:\onpath;C:\registry;" + folder,
                "The executable's folder was changed: " + resolver.ChildPath(@"C:\onpath", folder + @"\omp.cmd"));
    }

    private static void UnusualConfiguredPaths()
    {
        var relative = Path.GetFullPath(@"tools\omp.exe");
        var machine = new Machine(ProcessOmp, @"D:\tools\omp\omp.exe", relative);
        machine.Registered["TOOLS"] = @"D:\tools";
        var resolver = machine.Resolver();
        // .NET Framework throws for these characters.
        foreach (var invalid in new[] { "C:\\bad|name\\omp.exe", "C:\\bad<name", "C:\\bad\"name\\omp.cmd", "C:\\a:b\\omp.exe", @"C:\" + new string('x', 40000) + @"\omp.exe" })
        {
            var refused = resolver.Resolve(invalid, includeRegistryPath: true);
            Check(refused.ConfiguredPathProblem != null && refused.Path == ProcessOmp, "An invalid configured path was not reported: " + refused.Path);
            WindowsCommandLine.IsBatchFile(invalid);
        }
        Check(resolver.Resolve(@"%TOOLS%\omp\omp.exe").Path == @"D:\tools\omp\omp.exe", "A registered variable in the configured path was not expanded.");
        Check(resolver.Resolve(@"other\..\tools\omp").Path == relative, "A relative configured path was not made absolute.");
        machine.ProcessPath = "C:\\bad|folder;C:\\x\\..\\onpath";
        Check(resolver.Resolve(null).Path == ProcessOmp, "A PATH entry was not normalized, or an invalid one ended the search.");
    }

    /// <summary>What a stop may lock: files on this PC and in the workspace, never another server's.</summary>
    private static void LockableFiles()
    {
        const string local = @"C:\work", share = @"\\server\share\work";
        void Expect(string workspace, string path, string? expected)
        {
            var actual = PompSession.LockablePath(path, workspace);
            Check(actual == expected, $"{path} in {workspace}: expected {expected ?? "nothing"}, got {actual ?? "nothing"}.");
        }
        Expect(local, "C:/work/a.txt", @"C:\work\a.txt");
        Expect(local, @"C:\work\notes.zip:a.txt", @"C:\work\notes.zip");
        Expect(local, @"\\?\C:\work\a.txt", @"\\?\C:\work\a.txt");
        Expect(local, "//?/C:/work/notes.zip:a.txt", @"\\?\C:\work\notes.zip");
        foreach (var evil in new[] { @"\\evil\share\f", "//evil/share/f", @"\/evil/share/f", @"/\evil\share\f", @" \\evil\share\f", @"\\?\UNC\evil\share\f",
            "//?/unc/evil/share/f", @"\\.\UNC\evil\share\f", @"\??\UNC\evil\share\f", @"\\?\GLOBALROOT\Device\Mup\evil\share\f" })
        {
            Expect(local, evil, null);
            Expect(share, evil, null);
        }
        // Relative to the folder or the drive of Visual Studio's process, not to the workspace.
        foreach (var relative in new[] { "foo/bar.txt", "a", "C:foo", "C:", @"\foo", "/", "/foo/bar.txt", @"..\a.txt", "1:/a.txt", @"\\?\1:\a.txt", @"\\?\C:a.txt" })
        {
            Expect(local, relative, null);
            Expect(share, relative, null);
        }
        Expect(share, "c:/a.txt", @"c:\a.txt");
        Expect(share, "//SERVER/share/work/a.txt", @"\\SERVER\share\work\a.txt");
        Expect(share, @"\\?\UNC\server\share\work\a.txt", @"\\?\UNC\server\share\work\a.txt");
        Expect(share.Replace('\\', '/') + "/", share + @"\a.txt", share + @"\a.txt");
        Expect(share, share + @"\..\other\a.txt", null);
        Expect(share, share + @"2\a.txt", null);
    }

    private static void DisposedWriteHoldsLetGo(string root)
    {
        var file = Path.Combine(root, "held.txt");
        File.WriteAllText(file, "old");
        var engine = new object();
        var holds = new EngineWriteHolds();
        Check(holds.TryAdd(engine, "1", "Main", true, new[] { file }), "A call was refused although nothing was stopped.");
        var stop = holds.Begin(engine);
        var locked = false;
        try { File.WriteAllText(file, "new"); }
        catch (IOException) { locked = true; }
        Check(locked, "The stop did not lock the file.");
        holds.Dispose();
        File.WriteAllText(file, "new");
        Check(!holds.TryAdd(engine, "2", "Main", true, new[] { file }), "A closed conversation took another call.");
        stop.Dispose();
        holds.Dispose();
    }

    /// <summary>The npm omp.cmd is a cmd.exe with the sign-in as its child: both hold the output file, so it can go only when both ended.</summary>
    private static void CancelledConsoleLoginEndsItsChildren(string root)
    {
        var output = Path.Combine(root, "login.txt");
        var login = SystemProviderLoginProcess.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/d /c ping -n 60 127.0.0.1 > \"" + output + "\"")
            { UseShellExecute = false, CreateNoWindow = true });
        Check(SpinWait.SpinUntil(() => File.Exists(output) && new FileInfo(output).Length > 0, Patience), "The child did not start.");
        login.Kill();
        Check(SpinWait.SpinUntil(() =>
        {
            try { File.Delete(output); return true; }
            catch (IOException) { return false; }
        }, TimeSpan.FromSeconds(10)), "A cancelled console sign-in left its child running.");
        login.Kill();
        login.Dispose();
        login.Kill();
    }

    /// <summary>A sign-in that is cancelled or shut down while it works may still link to its token: .NET Framework throws there once the source is disposed.</summary>
    private static async Task CancelledSignInKeepsItsTokenAsync(string root)
    {
        var host = new OfflineKnowledgeHost(Directory.CreateDirectory(Path.Combine(root, "login-work")).FullName, Path.Combine(root, "login-data"));
        foreach (var shutDown in new[] { false, true })
        {
            var window = new Window();
            using var ui = new UiHub(NullPompLogger.Instance);
            using var setup = new ProviderSetup(new ProviderCredentialStore(host.DataDirectory, NullPompLogger.Instance), window, host, new Machine().Resolver(), window,
                new PompSessionOptions { UserHome = Path.Combine(root, "login-home") }, ui, () => BridgeState.Stopped, (_, _) => Task.FromResult(new ResponseFrame { Success = true }),
                () => null, () => null, () => { }, () => Task.CompletedTask, new CredentialEpoch(), () => false, (_, _) => Task.CompletedTask, NullPompLogger.Instance, CancellationToken.None);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var outcome = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            setup.ConnectAcp = async token =>
            {
                entered.TrySetResult(true);
                await release.Task;
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
                    outcome.TrySetResult(linked.IsCancellationRequested ? "cancelled" : "running");
                }
                catch (Exception ex) { outcome.TrySetResult(ex.GetType().Name); }
            };
            JObject Command(string action) => new JObject { ["requestId"] = action, ["action"] = action, ["provider"] = AcpCatalog.Provider };
            await setup.HandleAsync(Command("login"));
            await InTime(entered.Task, "The sign-in");
            if (shutDown) setup.Dispose();
            else await setup.HandleAsync(Command("cancelLogin"));
            release.SetResult(true);
            var result = await InTime(outcome.Task, "The cancelled sign-in");
            Check(result == "cancelled", (shutDown ? "After a shutdown" : "After a cancel") + " the sign-in's token was " + result + ".");
        }
    }

    private static bool MakeLink(string arguments)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/d /c mklink " + arguments)
            { UseShellExecute = false, CreateNoWindow = true })!;
        process.WaitForExit();
        return process.ExitCode == 0;
    }

    /// <summary>A linked or unreadable folder of user roles must not cost the engine the project's and the built-in roles.</summary>
    private static void UnusableUserRolesFolderIsSkipped(string root)
    {
        var sandbox = Path.Combine(root, "unusable-roles");
        var home = Path.Combine(sandbox, "home");
        var extension = Path.Combine(sandbox, "extension");
        var builtins = Directory.CreateDirectory(Path.Combine(extension, "omp-extension", "builtin-roles")).FullName;
        File.WriteAllText(Path.Combine(extension, "omp-extension", "package.json"), "{}");
        foreach (var name in new[] { "pomp", "developer" }) File.WriteAllText(Path.Combine(builtins, name + ".md"), "---\nname: " + name + "\n---\nBuilt in\n");
        var work = Path.Combine(sandbox, "work");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(work, ".pomp", "agents")).FullName, "local.md"), "---\nname: local\ndescription: Local\n---\nLocal\n");
        var roster = new AgentRoster(work, home, Path.Combine(sandbox, "teams"));
        string agents = "";
        void ExpectAll(string what)
        {
            agents = Path.Combine(roster.SyncEngineAgents(extension)!, "agents");
            var copies = string.Join(" ", Directory.EnumerateFiles(agents).Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal));
            Check(copies == "developer.md local.md pomp.md", what + ": the engine got " + copies);
        }

        var target = Directory.CreateDirectory(Path.Combine(sandbox, "elsewhere")).FullName;
        File.WriteAllText(Path.Combine(target, "developer.md"), "---\nname: developer\n---\nLinked\n");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(target, ".disabled")).FullName, "pomp.off"), "");
        var user = roster.UserRolesDirectory;
        Directory.CreateDirectory(Path.GetDirectoryName(user)!);
        Check(MakeLink($"/J \"{user}\" \"{target}\""), "The junction could not be created.");
        ExpectAll("A linked folder of user roles");
        Directory.Delete(user);

        Directory.CreateDirectory(user);
        Check(MakeLink($"/J \"{Path.Combine(user, ".disabled")}\" \"{Path.Combine(target, ".disabled")}\""), "The junction could not be created.");
        ExpectAll("A linked folder of markers");
        Directory.Delete(Path.Combine(user, ".disabled"));

        var deny = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
        var access = Directory.GetAccessControl(user);
        access.AddAccessRule(deny);
        Directory.SetAccessControl(user, access);
        try
        {
            var refused = false;
            try { Directory.GetFiles(user); }
            catch (UnauthorizedAccessException) { refused = true; }
            Check(refused, "The folder of user roles stayed readable.");
            ExpectAll("An unreadable folder of user roles");
        }
        finally
        {
            access.RemoveAccessRule(deny);
            Directory.SetAccessControl(user, access);
        }

        var copy = Path.Combine(agents, "pomp.md");
        File.Delete(copy);
        // File links need Developer Mode or an elevated process.
        if (!MakeLink($"\"{copy}\" \"{Path.Combine(sandbox, "gone.md")}\"")) { Console.WriteLine("SKIP: a dangling role copy (file links are not allowed here)."); return; }
        ExpectAll("A dangling role copy");
        Check((File.GetAttributes(copy) & FileAttributes.ReparsePoint) == 0 && !File.Exists(Path.Combine(sandbox, "gone.md")), "The dangling link was kept or written through.");
    }

    private static void UserRoleNameReplacesTheBuiltin(string root)
    {
        var sandbox = Path.Combine(root, "roles");
        var home = Path.Combine(sandbox, "home");
        var package = Path.Combine(sandbox, "extension", "omp-extension");
        var builtins = Directory.CreateDirectory(Path.Combine(package, "builtin-roles")).FullName;
        File.WriteAllText(Path.Combine(package, "package.json"), "{}");
        foreach (var name in new[] { "pomp", "developer" }) File.WriteAllText(Path.Combine(builtins, name + ".md"), "---\nname: " + name + "\n---\nBuilt in\n");
        var user = Directory.CreateDirectory(Path.Combine(home, ".omp", "agent", "agents")).FullName;
        File.WriteAllText(Path.Combine(user, "mine.md"), "---\nname: developer\ndescription: Mine\n---\nMine\n");
        File.WriteAllText(Path.Combine(user, "pomp.md"), "---\nname: other\ndescription: Other\n---\nOther\n");
        var roster = new AgentRoster(Directory.CreateDirectory(Path.Combine(sandbox, "work")).FullName, home, Path.Combine(sandbox, "teams"));
        Parallel.For(0, 8, _ => roster.SyncEngineAgents(Path.Combine(sandbox, "extension")));
        var copies = Directory.EnumerateFiles(Path.Combine(roster.SyncEngineAgents()!, "agents")).Select(Path.GetFileName).ToArray();
        Check(copies.SequenceEqual(new[] { "pomp.md" }), "Built-in roles must give way to the names of the user's roles, not to their files: " + string.Join(", ", copies));
    }

    private static void FailedShareSaveChangesNothing(string root)
    {
        var data = Path.Combine(root, "share-data");
        var host = new OfflineKnowledgeHost(Directory.CreateDirectory(Path.Combine(root, "share-work")).FullName, data);
        var window = new Window();
        using (var service = new ModelShareService(host, window, window, new Certificates(), NullPompLogger.Instance))
        {
            service.ConfigureAsync("127.0.0.1", 20001, CancellationToken.None).GetAwaiter().GetResult();
            var clients = Path.Combine(data, "model-share", "gateway-clients.json");
            File.Delete(clients);
            Directory.CreateDirectory(clients);
            var refused = false;
            try { service.ConfigureAsync("127.0.0.1", 20002, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (ProviderSetupException) { refused = true; }
            Check(refused && (int)service.State()["port"]! == 20001, "A failed save was adopted: " + service.State());
        }
        using var restarted = new ModelShareService(host, window, window, new Certificates(), NullPompLogger.Instance);
        Check((int)restarted.State()["port"]! == 20001, "A refused change came back after a restart: " + restarted.State());
    }

    private sealed class ScriptProcess : IOmpProcess
    {
        private volatile bool exited;
        private int code;
        public int Id => 1;
        private readonly MemoryStream input = new MemoryStream();
        public Stream StandardInput => input;
        public byte[] Received => input.ToArray();
        public Stream StandardOutput { get; } = new MemoryStream();
        public Stream StandardError { get; } = new MemoryStream();
        public bool HasExited => exited;
        public int? ExitCode => exited ? code : (int?)null;
        public bool Killed { get; private set; }
        public event EventHandler? Exited;
        public void Finish(int exitCode)
        {
            code = exitCode;
            exited = true;
            Exited?.Invoke(this, EventArgs.Empty);
        }
        public void Kill() { Killed = true; Finish(1); }
        public void Dispose() { }
    }

    /// <summary>Stands in for powershell and bun: records which install step was asked for and lets the test play its effect.</summary>
    private sealed class InstallLauncher : IOmpProcessLauncher
    {
        private readonly List<string> steps = new List<string>();
        /// <summary>Exit code of a step; null leaves the process running.</summary>
        public Func<string, int?> Run = _ => 0;
        public readonly List<ScriptProcess> Processes = new List<ScriptProcess>();
        public OmpLaunchOptions? Last { get; private set; }
        public string Steps { get { lock (steps) return string.Join(" ", steps); } }

        public IOmpProcess Start(OmpLaunchOptions options)
        {
            var step = Step(options);
            lock (steps) { steps.Add(step); Last = options; }
            var process = new ScriptProcess();
            lock (Processes) Processes.Add(process);
            if (Run(step) is int exitCode) process.Finish(exitCode);
            return process;
        }

        private static string Step(OmpLaunchOptions options)
        {
            if (Path.GetFileName(options.ExecutablePath).Equals("bun.exe", StringComparison.OrdinalIgnoreCase) &&
                options.Arguments.SequenceEqual(new[] { "install", "-g", "@oh-my-pi/pi-coding-agent" })) return "bun-install";
            if (Path.GetFileName(options.ExecutablePath).Equals("powershell.exe", StringComparison.OrdinalIgnoreCase) && options.Arguments.Count > 0)
            {
                // A script step carries the hash its process must check.
                var command = options.Arguments[options.Arguments.Count - 1];
                if (command.Contains(Sha256(OmpScript))) return "omp.sh";
                if (command.Contains(Sha256(BunScript))) return "bun.sh";
            }

            return "unexpected:" + options.ExecutablePath + " " + string.Join(" ", options.Arguments);
        }
    }

    private const string OmpUrl = "https://omp.test/install.ps1", BunUrl = "https://bun.test/install.ps1";
    private static readonly byte[] OmpScript = Encoding.UTF8.GetBytes("Write-Output 'omp — 설치'\n");
    private static readonly byte[] BunScript = Encoding.UTF8.GetBytes("Write-Output 'bun'\n");

    private static string Sha256(byte[] bytes)
    {
        using var sha = SHA256.Create();
        return string.Concat(sha.ComputeHash(bytes).Select(b => b.ToString("x2")));
    }

    private static Task<byte[]> Serve(string url, CancellationToken cancellationToken) =>
        Task.FromResult(url == OmpUrl ? OmpScript : url == BunUrl ? BunScript : throw new InvalidOperationException("Unexpected download: " + url));

    private static OmpInstaller Installer(Machine machine, IOmpProcessLauncher launcher, SemaphoreSlim gate,
        TimeSpan? timeout = null, TimeSpan? cooldown = null, Func<DateTime>? clock = null,
        Func<string, CancellationToken, Task<byte[]>>? download = null, byte[]? ompScript = null) =>
        new OmpInstaller(machine.Resolver(), launcher, NullPompLogger.Instance, timeout, cooldown, clock, gate, download ?? Serve,
            new OmpInstaller.InstallScript(OmpUrl, Sha256(ompScript ?? OmpScript)), new OmpInstaller.InstallScript(BunUrl, Sha256(BunScript)));

    private static async Task<T> InTime<T>(Task<T> task, string what)
    {
        Check(await Task.WhenAny(task, Task.Delay(Patience)) == task, what + " did not finish.");
        return await task;
    }

    private static async Task<OmpBridgeException> Fails(Task<OmpExecutableResolution> task, string what)
    {
        try { await InTime(task, what); }
        catch (OmpBridgeException ex) { return ex; }
        throw new InvalidOperationException(what + " succeeded.");
    }

    private static async Task InstallerLeavesExistingAndBrokenPathsAloneAsync()
    {
        var machine = new Machine(ProcessOmp);
        var launcher = new InstallLauncher();
        using var gate = new SemaphoreSlim(1, 1);
        var installer = Installer(machine, launcher, gate);
        Check((await InTime(installer.EnsureInstalledAsync(null, CancellationToken.None), "Using the installed omp")).Path == ProcessOmp,
            "The installed omp was not used.");
        // A broken explicit choice is the user's to fix, whether or not another omp exists.
        await Fails(installer.EnsureInstalledAsync(@"C:\nowhere\omp.exe", CancellationToken.None), "A broken configured path with another omp present");
        machine.Remove(ProcessOmp);
        var refused = await Fails(installer.EnsureInstalledAsync(@"C:\nowhere\omp.exe", CancellationToken.None), "A broken configured path on an empty PC");
        Check(refused.Message.Contains(@"C:\nowhere\omp.exe"), "The refusal did not name the configured path: " + refused.Message);
        Check(launcher.Steps == "", "Something was installed although nothing should have been: " + launcher.Steps);
    }

    private static async Task ConcurrentInstallsRunOnceAsync()
    {
        var machine = new Machine { RegistryPath = "" };
        var launcher = new InstallLauncher { Run = _ => null };
        using var gate = new SemaphoreSlim(1, 1);
        // The chat, the setup page and model sharing each hold their own installer on the shared gate.
        var installers = new[] { Installer(machine, launcher, gate), Installer(machine, launcher, gate) };
        var calls = Enumerable.Range(0, 4).Select(i => installers[i % 2].EnsureInstalledAsync(null, CancellationToken.None)).ToArray();
        Check(launcher.Steps == "omp.sh" && calls.All(c => !c.IsCompleted), "Concurrent callers did not wait for one install: " + launcher.Steps);
        machine.RegistryPath = @"C:\registry";
        machine.Add(RegistryOmp);
        launcher.Processes[0].Finish(0);
        var results = await InTime(Task.WhenAll(calls), "The shared install");
        Check(results.All(r => r.Path == RegistryOmp), "A caller did not get the newly registered omp.");
        Check(launcher.Steps == "omp.sh", "The install ran more than once: " + launcher.Steps);

        // Waiting callers share a failure too.
        var empty = new Machine();
        var failing = new InstallLauncher { Run = _ => null };
        using var failGate = new SemaphoreSlim(1, 1);
        var failed = Enumerable.Range(0, 3).Select(_ => Installer(empty, failing, failGate).EnsureInstalledAsync(null, CancellationToken.None)).ToArray();
        failing.Run = _ => 1;
        failing.Processes[0].Finish(1);
        foreach (var call in failed) await Fails(call, "A queued install after a failure");
        Check(failing.Steps == "omp.sh bun.sh", "Queued callers repeated a failed install: " + failing.Steps);
    }

    private static async Task InstallerFallsBackToBunAsync()
    {
        // The standalone script fails and there is no bun: install bun, then omp through it.
        var machine = new Machine();
        var launcher = new InstallLauncher();
        launcher.Run = step =>
        {
            if (step == "bun.sh") machine.Add(HomeBun);
            if (step == "bun-install") machine.Add(BunGlobalOmp);
            return step == "omp.sh" ? 1 : 0;
        };
        using var gate = new SemaphoreSlim(1, 1);
        var found = await InTime(Installer(machine, launcher, gate).EnsureInstalledAsync(null, CancellationToken.None), "The bun fallback");
        Check(found.Path == BunGlobalOmp && launcher.Steps == "omp.sh bun.sh bun-install", "Wrong bun fallback: " + launcher.Steps);
        byte[] Given(int process) => Convert.FromBase64String(Encoding.ASCII.GetString(launcher.Processes[process].Received));
        Check(Given(0).SequenceEqual(OmpScript) && Given(1).SequenceEqual(BunScript), "PowerShell did not get the downloaded bytes.");
        Check(launcher.Processes[2].Received.Length == 0, "bun was given input.");
        Check(launcher.Last!.ExecutablePath == HomeBun, "omp was not installed by the bun just found.");

        // With bun already there its installer is not run; a hung script is killed at the time limit and the next step follows.
        var withBun = new Machine(@"C:\onpath\bun.exe");
        var hanging = new InstallLauncher();
        hanging.Run = step =>
        {
            if (step != "bun-install") return null;
            withBun.Add(BunGlobalOmp);
            return 0;
        };
        using var secondGate = new SemaphoreSlim(1, 1);
        var installed = await InTime(Installer(withBun, hanging, secondGate, timeout: TimeSpan.FromMilliseconds(200))
            .EnsureInstalledAsync(null, CancellationToken.None), "The fallback after a hung script");
        Check(installed.Path == BunGlobalOmp && hanging.Steps == "omp.sh bun-install", "bun.sh ran although bun exists: " + hanging.Steps);
        Check(hanging.Processes[0].Killed, "The hung installer was left running.");

        // The well-known folder is rescanned after the standalone installer; its exit code does not decide.
        var clean = new Machine();
        var standalone = new InstallLauncher();
        standalone.Run = _ => { clean.Add(LocalOmp); return 1; };
        using var thirdGate = new SemaphoreSlim(1, 1);
        var local = await InTime(Installer(clean, standalone, thirdGate).EnsureInstalledAsync(null, CancellationToken.None), "The standalone install");
        Check(local.Path == LocalOmp && standalone.Steps == "omp.sh", "The standalone install was not picked up: " + standalone.Steps);
    }

    private static async Task FailedInstallCoolsDownAsync()
    {
        var machine = new Machine();
        var launcher = new InstallLauncher { Run = _ => throw new IOException("blocked") };
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        using var gate = new SemaphoreSlim(1, 1);
        OmpInstaller New() => Installer(machine, launcher, gate, cooldown: TimeSpan.FromSeconds(60), clock: () => now);

        var first = await Fails(New().EnsureInstalledAsync(null, CancellationToken.None), "An install that cannot start");
        Check(launcher.Steps == "omp.sh bun.sh", "A script that cannot start ended the fallback: " + launcher.Steps);
        now += TimeSpan.FromSeconds(59);
        var repeated = await Fails(New().EnsureInstalledAsync(null, CancellationToken.None), "A retry within the cooldown");
        Check(launcher.Steps == "omp.sh bun.sh" && repeated.Message == first.Message, "The install was retried within the cooldown: " + launcher.Steps);
        now += TimeSpan.FromSeconds(2);
        await Fails(New().EnsureInstalledAsync(null, CancellationToken.None), "A retry after the cooldown");
        Check(launcher.Steps == "omp.sh bun.sh omp.sh bun.sh", "No retry after the cooldown: " + launcher.Steps);
        // An omp the user installs meanwhile is used at once, cooldown or not.
        machine.Add(RegistryOmp);
        Check((await InTime(New().EnsureInstalledAsync(null, CancellationToken.None), "Using a manual install")).Path == RegistryOmp,
            "A manual install was hidden by the cooldown.");
    }

    /// <summary>Other bytes than the pinned ones start nothing, and end the install instead of moving on to the next source.</summary>
    private static async Task ChangedScriptsNeverRunAsync()
    {
        var flipped = (byte[])OmpScript.Clone();
        flipped[flipped.Length - 1] ^= 1;
        foreach (var changed in new[] { flipped, OmpScript.Take(OmpScript.Length - 1).ToArray(), Array.Empty<byte>(), BunScript })
        {
            var launcher = new InstallLauncher();
            var downloads = 0;
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var served = changed;
            var machine = new Machine();
            using var gate = new SemaphoreSlim(1, 1);
            OmpInstaller New() => Installer(machine, launcher, gate, cooldown: TimeSpan.FromSeconds(60), clock: () => now,
                download: (url, token) => { downloads++; return url == OmpUrl ? Task.FromResult(served) : Serve(url, token); });
            await Fails(New().EnsureInstalledAsync(null, CancellationToken.None), "An install with a changed omp script");
            Check(launcher.Steps == "" && downloads == 1, $"A changed omp script led to {downloads} downloads and ran: {launcher.Steps}");
            await Fails(New().EnsureInstalledAsync(null, CancellationToken.None), "A retry after a changed script");
            Check(downloads == 1, "A changed script was fetched again within the cooldown.");
            // The refusal is not remembered beyond the cooldown.
            now += TimeSpan.FromSeconds(61);
            served = OmpScript;
            launcher.Run = _ => { machine.Add(LocalOmp); return 0; };
            Check((await InTime(New().EnsureInstalledAsync(null, CancellationToken.None), "An install with the script restored")).Path == LocalOmp &&
                launcher.Steps == "omp.sh", "The restored script did not install omp: " + launcher.Steps);
        }

        var failing = new InstallLauncher { Run = _ => 1 };
        using var bunGate = new SemaphoreSlim(1, 1);
        await Fails(Installer(new Machine(), failing, bunGate, download: (url, token) => url == BunUrl ? Task.FromResult(OmpScript) : Serve(url, token))
            .EnsureInstalledAsync(null, CancellationToken.None), "An install with a changed bun script");
        Check(failing.Steps == "omp.sh", "A changed bun script ran: " + failing.Steps);
    }

    private static async Task DownloadFailuresFallBackAsync()
    {
        foreach (var (what, failing) in new (string, Func<CancellationToken, Task<byte[]>>)[]
        {
            ("An unreachable omp script", _ => Task.FromException<byte[]>(new WebException("offline"))),
            ("A download that throws at once", _ => throw new IOException("blocked")),
            // HttpClient reports its own time limit as a cancellation.
            ("A download that timed out", _ => Task.FromException<byte[]>(new TaskCanceledException())),
            ("A download that never ends", _ => new TaskCompletionSource<byte[]>().Task),
        })
        {
            var machine = new Machine(HomeBun);
            var launcher = new InstallLauncher { Run = _ => { machine.Add(BunGlobalOmp); return 0; } };
            using var gate = new SemaphoreSlim(1, 1);
            var found = await InTime(Installer(machine, launcher, gate, timeout: TimeSpan.FromMilliseconds(200),
                download: (_, token) => failing(token)).EnsureInstalledAsync(null, CancellationToken.None), what);
            Check(found.Path == BunGlobalOmp && launcher.Steps == "bun-install", what + " did not fall back to bun: " + launcher.Steps);
        }
    }

    private static async Task CancelledInstallsStopAsync()
    {
        async Task Cancels(Task<OmpExecutableResolution> task, string what)
        {
            try { await InTime(task, what); }
            catch (OperationCanceledException) { return; }
            throw new InvalidOperationException(what + " was not cancelled.");
        }

        var machine = new Machine();
        var launcher = new InstallLauncher();
        using var gate = new SemaphoreSlim(1, 1);
        using (var stop = new CancellationTokenSource())
        {
            var pending = Installer(machine, launcher, gate, download: (_, __) => new TaskCompletionSource<byte[]>().Task).EnsureInstalledAsync(null, stop.Token);
            stop.Cancel();
            await Cancels(pending, "A download");
            Check(launcher.Steps == "", "A cancelled download still ran: " + launcher.Steps);
        }

        using (var stop = new CancellationTokenSource())
        {
            launcher.Run = _ => null;
            var running = Installer(machine, launcher, gate).EnsureInstalledAsync(null, stop.Token);
            Check(SpinWait.SpinUntil(() => launcher.Steps == "omp.sh", Patience), "The script did not start.");
            stop.Cancel();
            await Cancels(running, "A running script");
            Check(launcher.Steps == "omp.sh" && launcher.Processes[0].Killed, "A cancelled script kept running or fell back: " + launcher.Steps);
        }

        // Cancelling is no failure: the next caller installs at once.
        launcher.Run = _ => { machine.Add(LocalOmp); return 0; };
        Check((await InTime(Installer(machine, launcher, gate).EnsureInstalledAsync(null, CancellationToken.None), "An install after a cancelled one")).Path == LocalOmp,
            "Cancelling started the cooldown or kept the gate.");
    }

    /// <summary>Starts the real PowerShell with what the installer passes; optionally damages the script on its way there.</summary>
    private sealed class RealLauncher : IOmpProcessLauncher
    {
        private readonly SystemOmpProcessLauncher inner = new SystemOmpProcessLauncher();
        private readonly Func<byte[], byte[]>? damage;
        public int? ExitCode { get; private set; }
        public RealLauncher(Func<byte[], byte[]>? damage) => this.damage = damage;
        public IOmpProcess Start(OmpLaunchOptions options) => new Relay(this, inner.Start(options));

        private sealed class Relay : IOmpProcess
        {
            private readonly RealLauncher owner;
            private readonly IOmpProcess process;
            public Relay(RealLauncher owner, IOmpProcess process)
            {
                this.owner = owner;
                this.process = process;
                StandardInput = owner.damage == null ? process.StandardInput : new Damaging(process.StandardInput, owner.damage);
            }
            public int Id => process.Id;
            public Stream StandardInput { get; }
            public Stream StandardOutput => process.StandardOutput;
            public Stream StandardError => process.StandardError;
            public bool HasExited => process.HasExited;
            public int? ExitCode => owner.ExitCode = process.ExitCode;
            public event EventHandler? Exited { add => process.Exited += value; remove => process.Exited -= value; }
            public void Kill() => process.Kill();
            public void Dispose() => process.Dispose();
        }

        private sealed class Damaging : MemoryStream
        {
            private readonly Stream target;
            private readonly Func<byte[], byte[]> damage;
            private bool sent;
            public Damaging(Stream target, Func<byte[], byte[]> damage) { this.target = target; this.damage = damage; }
            protected override void Dispose(bool disposing)
            {
                if (disposing && !sent)
                {
                    sent = true;
                    var bytes = damage(ToArray());
                    using (target) target.Write(bytes, 0, bytes.Length);
                }
                base.Dispose(disposing);
            }
        }
    }

    /// <summary>A harmless script of the official one's size and shape, run by the real PowerShell: it only writes one file.</summary>
    private static async Task PowerShellRunsOnlyThePinnedBytesAsync()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "pomp-install-script-" + Guid.NewGuid().ToString("N"))).FullName;
        var written = Path.Combine(root, "omp.txt");
        var script = Encoding.UTF8.GetBytes("# omp\nparam([switch]$Source)\nfunction Save($text) { [IO.File]::WriteAllText('" + written.Replace("'", "''") +
            "', $text) }\nSave '설치 — ok'\n" + string.Concat(Enumerable.Repeat("# — padding beyond the size of a pipe\n", 900)) + "exit 7\n");
        async Task<int?> Run(Func<byte[], byte[]>? damage)
        {
            var launcher = new RealLauncher(damage);
            using var gate = new SemaphoreSlim(1, 1);
            // No omp appears, and the bun script cannot be fetched: the install fails after this one script.
            await Fails(Installer(new Machine(), launcher, gate, download: (url, _) => url == OmpUrl ? Task.FromResult(script) : throw new IOException("offline"),
                ompScript: script).EnsureInstalledAsync(null, CancellationToken.None), "The PowerShell run");
            return launcher.ExitCode;
        }

        Check(await Run(null) == 7 && File.ReadAllText(written) == "설치 — ok", "PowerShell did not run the script as downloaded.");
        File.Delete(written);
        // Cut at a base64 boundary behind the command that writes the file: still valid PowerShell, but not the pinned script.
        var code = await Run(bytes => bytes.Take(bytes.Length / 8 * 4).ToArray());
        Check(code != 0 && !File.Exists(written), "PowerShell ran a script that was cut short on its way.");
        Directory.Delete(root, true);
    }

    private static void VersionOutput()
    {
        var parse = typeof(PompSession).GetMethod("ParseVersionOutput", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (var (text, expected) in new[]
        {
            ("omp/19.8.11", "19.8.11"), ("19.0.5", "19.0.5"), ("omp v20.1\n", "20.1"), ("20.1.0-beta.1", "20.1.0-beta.1"),
            ("command not found", null), ("", null), (null, null),
        })
        {
            var actual = (string?)parse.Invoke(null, new object?[] { text });
            Check(actual == expected, $"Expected version {expected ?? "none"} from '{text}', got {actual ?? "none"}.");
        }
    }

    /// <summary>omp must offer every tool under its own name: a call run as a command inside bash cannot be approved.</summary>
    private static void Overlay()
    {
        foreach (var (kind, overlay) in new[]
        {
            ("empty", OmpOverlayWriter.Build(Array.Empty<string>())),
            ("chat", OmpOverlayWriter.Build(new[] { "build_solution" }, new[] { "web_search" }, ComputerUseOptions.Default, worktreeBase: @"C:\wt", defaultMaxRetries: 3)),
            ("worker", OmpOverlayWriter.Build(Array.Empty<string>(), new[] { "browser" }, textQuestionsOnly: true, nativeWorker: true)),
        })
            Check(overlay.Contains("\ntools:\n  commands: false\n  approval:") && overlay.IndexOf("\ntools:", StringComparison.Ordinal) == overlay.LastIndexOf("\ntools:", StringComparison.Ordinal),
                "The " + kind + " overlay does not switch omp's tool commands off:\n" + overlay);
    }

    private static void BundledEngineFolderIsIgnored(string root)
    {
        var sandbox = Path.Combine(root, "bundle");
        var extension = Path.Combine(sandbox, "extension");
        var bundled = Path.Combine(Directory.CreateDirectory(Path.Combine(extension, "omp")).FullName, "omp.exe");
        File.WriteAllText(bundled, "left over from a package that shipped an engine");
        var path = "";
        var resolver = new OmpExecutableResolver(null, name => name == "PATH" ? path : Path.Combine(sandbox, name));
        var installed = Directory.CreateDirectory(Path.Combine(sandbox, "installed")).FullName;

        void Expect(string? expected)
        {
            var results = new List<OmpExecutableResolution> { resolver.Resolve(null, includeRegistryPath: true) };
            // An overload that still takes the extension folder must not look into it.
            if (typeof(OmpExecutableResolver).GetMethod("Resolve", new[] { typeof(string), typeof(string) }) is { } shim)
                results.Add((OmpExecutableResolution)shim.Invoke(resolver, new object?[] { null, extension })!);
            Check(results.All(r => r.Path == expected && !r.Searched.Contains(bundled, StringComparer.OrdinalIgnoreCase)),
                "The extension's own engine folder took part in resolution: " + string.Join(", ", results.Select(r => r.Path)));
        }

        Expect(null);
        File.WriteAllText(Path.Combine(installed, "omp.exe"), "installed");
        path = installed;
        Expect(Path.Combine(installed, "omp.exe"));
    }

    /// <summary>A key saved for an entry only the installed omp knows must be in the environment of the next process's first launch.</summary>
    private static void SavedCatalogReachesTheFirstLaunch(string root)
    {
        const string variable = "NEWCO_API_KEY", key = "newco-test-key";
        var data = Path.Combine(root, "saved-catalog");
        OmpProviderCatalog.ResetToDefaults();
        try
        {
            var answer = Rows(("apiKeys", new[] { new[] { "newco", "NewCo", variable } }));
            answer["requestId"] = "handshake";
            Check(OmpProviderCatalog.ApplyRuntimeCatalog(answer), "The runtime catalog was refused.");
            OmpProviderCatalog.SaveCached(data, answer, NullPompLogger.Instance);
            new ProviderCredentialStore(data, NullPompLogger.Instance).Save("newco", key);

            // A restart: the process knows the embedded entries only, and no engine has answered yet.
            OmpProviderCatalog.ResetToDefaults();
            Check(!new ProviderCredentialStore(Path.Combine(root, "other-data"), NullPompLogger.Instance).GetLaunchEnvironment().ContainsKey(variable) &&
                !OmpProviderCatalog.IsApiKey("newco"), "Another data folder supplied the saved entry.");
            var environment = new ProviderCredentialStore(data, NullPompLogger.Instance).GetLaunchEnvironment();
            Check(environment.TryGetValue(variable, out var launched) && launched == key, "The first launch after a restart lost the key of a runtime provider.");
            Check(OmpProviderCatalog.ApiKeys.Single() is { Id: "newco", Name: "NewCo" }, "The saved catalog is not the one the engine reported.");

            // The entry is gone in a newer omp: its key is neither offered nor launched, but still there should the entry come back.
            var without = Rows(("apiKeys", new[] { new[] { "other", "Other", "OTHER_API_KEY" } }));
            Check(OmpProviderCatalog.ApplyRuntimeCatalog(without), "The newer catalog was refused.");
            var store = new ProviderCredentialStore(data, NullPompLogger.Instance);
            store.Save("other", "other-test-key");
            Check(!store.GetLaunchEnvironment().ContainsKey(variable) && store.SavedKeys().All(row => (string?)row["provider"] != "newco"),
                "The key of a dropped provider is still in use.");
            Check(OmpProviderCatalog.ApplyRuntimeCatalog(answer) && store.GetLaunchEnvironment()[variable] == key, "Saving another key lost the dropped provider's key.");

            // The same for POMP's own entries, once omp says which providers it reads a key for.
            store.Save("mistral", "mistral-test-key");
            var noMistral = Rows(("apiKeys", new[] { new[] { "other", "Other", "OTHER_API_KEY" } }), ("keyVariables", new[] { new[] { "groq", "GROQ_API_KEY" } }));
            Check(OmpProviderCatalog.ApplyRuntimeCatalog(noMistral) && !store.GetLaunchEnvironment().ContainsKey("MISTRAL_API_KEY") &&
                store.SavedKeys().All(row => (string?)row["provider"] != "mistral"), "The key of an own entry omp dropped is still in use.");
            Check(OmpProviderCatalog.ApplyRuntimeCatalog(answer) && store.GetLaunchEnvironment()["MISTRAL_API_KEY"] == "mistral-test-key",
                "The key of an own entry did not come back with the provider.");

            // An omp without any key entry is a state of its own: it holds after a restart too, and no key is lost.
            var none = Rows(("storedUnder", new string[0][]), ("apiKeys", new string[0][]), ("selfHosted", new string[0][]), ("keyVariables", new string[0][]));
            Check(OmpProviderCatalog.ApplyRuntimeCatalog(none), "A valid empty catalog was refused.");
            OmpProviderCatalog.SaveCached(data, none, NullPompLogger.Instance);
            OmpProviderCatalog.ResetToDefaults();
            store = new ProviderCredentialStore(data, NullPompLogger.Instance);
            Check(OmpProviderCatalog.ApiKeys.Count == 0 && ProviderCredentialStore.ApiKeyProviders().Count == 0 && store.GetLaunchEnvironment().Count == 0 && store.SavedKeys().Count == 0,
                "The saved empty catalog did not hold after a restart.");
            Check(OmpProviderCatalog.ApplyRuntimeCatalog(answer) && store.GetLaunchEnvironment()[variable] == key, "An empty catalog lost a saved key.");
        }
        finally { OmpProviderCatalog.ResetToDefaults(); }
    }

    /// <summary>The page, the settings and the process launcher of a window; no process is ever started.</summary>
    private sealed class Window : IPompSettings, IUiChannel, IOmpProcessLauncher
    {
        private readonly BlockingCollection<JObject> states = new BlockingCollection<JObject>();
        public readonly ConcurrentQueue<string> Launches = new ConcurrentQueue<string>();
        public string? OmpExecutablePath { get; set; }
        public OmpApprovalMode ApprovalMode => OmpApprovalMode.AlwaysAsk;
        public string? Model => null;
        public string? ThinkingLevel => null;
        public string? ExtraArguments => null;
        public bool LoadOmpExtensions => true;
        public bool LoadDiscoveredOmpExtensions => false;
        public bool BlockOmpNetworkTools => true;
        public bool VerifyAfterEdits => false;
        public bool IncludeEditorContextByDefault => false;
        public bool ComposerPredictions => false;
        public bool WordCompletion => false;
        public bool ShowTurnBenchmarks => false;
        public bool AutoExpandThinking => false;
        public bool ShowRemainingQuota => false;
        public IReadOnlyCollection<string> AlwaysAllowedPolicyKeys => Array.Empty<string>();
        public void AddAlwaysAllowed(string key) { }
        public void RemoveAlwaysAllowed(string key) { }
        public event EventHandler? Changed { add { } remove { } }

        public bool IsReady => true;
        public event EventHandler<UiMessage>? MessageReceived;
        public Task PostAsync(UiMessage message, CancellationToken cancellationToken = default)
        {
            if (message.Type == UiMessageTypes.SetupState && message.Payload?["requestId"] != null) states.Add(message.Payload);
            return Task.CompletedTask;
        }

        /// <summary>The error of one command of the accounts page, or null.</summary>
        public string? Setup(string action)
        {
            var id = Guid.NewGuid().ToString("N");
            MessageReceived?.Invoke(this, new UiMessage(UiMessageTypes.SetupCommand, new JObject { ["requestId"] = id, ["action"] = action, ["provider"] = "anthropic" }));
            while (states.TryTake(out var state, Patience))
                if ((string?)state["requestId"] == id) return (string?)state["error"];
            throw new TimeoutException("No answer to " + action + ".");
        }

        public IOmpProcess Start(OmpLaunchOptions options)
        {
            Launches.Enqueue(options.ExecutablePath);
            throw new IOException("No process runs in this test.");
        }
    }

    private sealed class ClosedLogin : IProviderLoginProcess
    {
        public Task<int> Completion => Task.FromResult(1);
        public void Kill() { }
        public void Dispose() { }
    }

    private sealed class Certificates : IModelShareCertificateFactory
    {
        public byte[] CreatePfx(string commonName, IReadOnlyList<string> dnsNames, IReadOnlyList<IPAddress> ipAddresses, TimeSpan validity, string password)
        {
            using var key = RSA.Create(2048);
            using var created = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.Add(validity));
            return created.Export(X509ContentType.Pfx, password);
        }
    }

    /// <summary>The omp the user named is gone while another one is on PATH: neither the accounts page nor model sharing may start that one.</summary>
    private static void BrokenConfiguredPathIsRefused(string root)
    {
        var sandbox = Path.Combine(root, "broken-path");
        var workspace = Directory.CreateDirectory(Path.Combine(sandbox, "work")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(sandbox, "home")).FullName;
        var binaries = Directory.CreateDirectory(Path.Combine(sandbox, "bin")).FullName;
        var other = Path.Combine(binaries, "omp.exe");
        File.WriteAllText(other, "");
        var chosen = Path.Combine(sandbox, "chosen", "omp.exe");
        var host = new OfflineKnowledgeHost(workspace, Path.Combine(sandbox, "data"));

        void Refused(string what, string? error) =>
            Check(error != null && error.Contains(chosen), what + " did not refuse the broken configured path: " + (error ?? "no error"));

        var window = new Window { OmpExecutablePath = chosen };
        var logins = new ConcurrentQueue<string>();
        var options = new PompSessionOptions
        {
            UserHome = home, UserTeamsDirectory = Path.Combine(home, "teams"), AntigravityCliLocator = () => null,
            Resolver = new OmpExecutableResolver(file => file == other, name => name == "PATH" ? binaries : null),
            StartProviderLogin = info => { logins.Enqueue(info.FileName + " " + info.Arguments); return new ClosedLogin(); },
        };
        using (var session = new PompSession(window, host, host, new CustomToolRegistry(), NullPompLogger.Instance, window, options))
        {
            session.AttachUi(window);
            foreach (var action in new[] { "loginConsole", "listProviders", "logout" }) Refused(action, window.Setup(action));
            Check(logins.IsEmpty && window.Launches.IsEmpty, "The accounts page started another omp: " + string.Join(", ", logins.Concat(window.Launches)));
            // Without the broken choice that other omp is the one to use.
            window.OmpExecutablePath = null;
            Check(window.Setup("loginConsole") == null && logins.Count == 1 && logins.Single().Contains(other), "The omp on PATH was not usable: " + string.Join(", ", logins));
        }

        // Model sharing resolves with the environment of the process.
        var path = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", binaries + ";" + path);
        try
        {
            var sharing = new Window { OmpExecutablePath = chosen };
            using var service = new ModelShareService(host, sharing, sharing, new Certificates(), NullPompLogger.Instance);
            string? Start()
            {
                service.SetEnabledAsync(true, CancellationToken.None).GetAwaiter().GetResult();
                Check(SpinWait.SpinUntil(() => (string?)service.State()["state"] == "failed", Patience), "Sharing without an engine did not fail: " + service.State());
                return (string?)service.State()["error"];
            }
            service.ConfigureAsync("127.0.0.1", FreePort(), CancellationToken.None).GetAwaiter().GetResult();
            Refused("Model sharing", Start());
            Check(sharing.Launches.IsEmpty, "Model sharing started another omp: " + string.Join(", ", sharing.Launches));
            sharing.OmpExecutablePath = null;
            Start();
            Check(!sharing.Launches.IsEmpty && sharing.Launches.All(file => file == other), "The omp on PATH was not usable for sharing: " + string.Join(", ", sharing.Launches));
        }
        finally { Environment.SetEnvironmentVariable("PATH", path); }

        // A failed start says so before it has let go of the folder, which another Visual Studio may then manage.
        var lease = Path.Combine(host.DataDirectory, "model-share", "host.lock");
        Check(SpinWait.SpinUntil(() =>
        {
            try { using (new FileStream(lease, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return true; }
            catch (IOException) { return false; }
        }, Patience), "Sharing that failed to start kept its folder locked.");
    }

    private static JObject Rows(params (string List, string[][] Rows)[] lists) =>
        new JObject(lists.Select(l => new JProperty(l.List, new JArray(l.Rows.Select(row => new JArray(row))))));

    private static void ProviderCatalog()
    {
        OmpProviderCatalog.ApiKeyEntry? Key(string id) => OmpProviderCatalog.ApiKeys.SingleOrDefault(e => e.Id == id);
        OmpProviderCatalog.ResetToDefaults();
        try
        {
            var defaults = OmpProviderCatalog.ApiKeys.Select(e => e.Id).ToArray();
            Check(OmpProviderCatalog.StoredUnder["openai-codex-device"] == "openai-codex", "The embedded storedUnder rows were not loaded.");
            Check(Key("google") is { Name: "Gemini API key", EnvironmentVariable: "GEMINI_API_KEY" } && OmpProviderCatalog.IsApiKey("google"),
                "The embedded API key rows were not loaded.");
            Check(defaults.SequenceEqual(defaults.OrderBy(id => id, StringComparer.Ordinal)), "The API keys are not in id order.");
            Check(OmpProviderCatalog.IsApiKey("ollama") && Key("ollama") == null, "A self-hosted server must take a key without being a hosted entry.");
            Check(!OmpProviderCatalog.IsApiKey("openai-codex-device") && !OmpProviderCatalog.IsApiKey("newco"), "An entry without a key claimed one.");

            Check(OmpProviderCatalog.ApplyRuntimeCatalog(Rows(
                ("storedUnder", new[] { new[] { "newco-device", "newco" }, new[] { "loop", "loop" } }),
                ("apiKeys", new[]
                {
                    new[] { "newco", "NewCo", "NEWCO_API_KEY" },
                    new[] { "Bad Id", "Bad", "BAD_API_KEY" },
                    new[] { "sneaky", "Sneaky", "POMP_SNEAKY" },
                    new[] { "lower", "Lower", "lower_key" },
                    new[] { "two-cells", "Short" },
                }),
                ("selfHosted", new[] { new[] { "deepseek", "DeepSeek (local)" } }))), "Usable runtime rows were refused.");
            Check(Key("newco") is { Name: "NewCo", EnvironmentVariable: "NEWCO_API_KEY" } && OmpProviderCatalog.IsApiKey("newco"),
                "A new runtime provider is missing.");
            Check(OmpProviderCatalog.StoredUnder["newco-device"] == "newco" && !OmpProviderCatalog.StoredUnder.ContainsKey("loop"), "Wrong runtime storedUnder.");
            Check(Key("deepseek") == null && OmpProviderCatalog.IsApiKey("deepseek"), "A provider now self-hosted kept its hosted entry.");
            // Not among the running omp's entries: dropped, or signed in to another way now.
            Check(Key("cerebras") == null && !OmpProviderCatalog.IsApiKey("cerebras") && !OmpProviderCatalog.IsApiKey("ollama") &&
                !OmpProviderCatalog.StoredUnder.ContainsKey("openai-codex-device"), "An embedded entry outlived the running omp's catalog.");
            var offered = ProviderCredentialStore.ApiKeyProviders().Select(row => (string)row["id"]!).ToArray();
            string MetaVariable() => (string)ProviderCredentialStore.ApiKeyProviders().Single(row => (string?)row["id"] == "meta")["envVar"]!;
            Check(MetaVariable() == "MODEL_API_KEY", "Without an entry of omp's the Meta key has the wrong variable: " + MetaVariable());
            Check(offered.Contains("newco") && !offered.Contains("cerebras"), "The key form does not follow the catalog: " + string.Join(", ", offered));
            Check(new[] { "anthropic", "openai", "google", "openrouter", "groq" }.All(offered.Contains), "POMP's own key entries were lost: " + string.Join(", ", offered));
            Check(new[] { "Bad Id", "sneaky", "lower", "two-cells" }.All(id => Key(id) == null && !OmpProviderCatalog.IsApiKey(id)), "An invalid row was accepted.");

            Check(!OmpProviderCatalog.ApplyRuntimeCatalog(null) && !OmpProviderCatalog.ApplyRuntimeCatalog(new JObject()) &&
                !OmpProviderCatalog.ApplyRuntimeCatalog(Rows(("apiKeys", new[] { new[] { "sneaky", "Sneaky", "POMP_SNEAKY" } }))) &&
                !OmpProviderCatalog.ApplyRuntimeCatalog(Rows(("storedUnder", new[] { new[] { "a-device", "a" } }))) &&
                Key("newco") != null && !OmpProviderCatalog.StoredUnder.ContainsKey("a-device"), "A catalog without a usable API key row changed the current one.");
            Check(OmpProviderCatalog.ApplyRuntimeCatalog(Rows(("apiKeys", new[] { new[] { "other", "Other", "OTHER_API_KEY" } }))) &&
                Key("newco") == null && !OmpProviderCatalog.IsApiKey("deepseek") && Key("other") != null, "Runtime catalogs accumulated.");
            Check(OmpProviderCatalog.ApplyRuntimeCatalog(Rows(("apiKeys", new[] { new[] { "meta", "Meta", "META_API_KEY" } }))) && MetaVariable() == "META_API_KEY",
                "A key of POMP's own entries does not follow the variable the running omp reads: " + MetaVariable());

            // omp says which providers it reads a key for: POMP's own entries follow, also the ones omp signs in to another way.
            string Offered() => string.Join(" ", ProviderCredentialStore.ApiKeyProviders().Select(row => row["id"] + "=" + row["envVar"]));
            Check(OmpProviderCatalog.ApplyRuntimeCatalog(Rows(
                    ("apiKeys", new[] { new[] { "other", "Other", "OTHER_API_KEY" } }),
                    ("keyVariables", new[] { new[] { "anthropic", "CLAUDE_KEY" }, new[] { "cursor", "CURSOR_ACCESS_TOKEN" }, new[] { "groq", "POMP_GROQ" } }))) &&
                Offered() == "anthropic=CLAUDE_KEY other=OTHER_API_KEY", "The key form offers what the running omp does not read: " + Offered());

            // Empty and complete is an answer; empty and incomplete, or with rows nobody can read, is a format POMP does not know.
            JObject Empty() => Rows(("storedUnder", new string[0][]), ("apiKeys", new string[0][]), ("selfHosted", new string[0][]), ("keyVariables", new string[0][]));
            foreach (var list in new[] { "storedUnder", "apiKeys", "selfHosted", "keyVariables" })
            {
                var missing = Empty();
                missing.Remove(list);
                var unreadable = Empty();
                unreadable[list] = new JArray(new JObject { ["id"] = "x" });
                Check(!OmpProviderCatalog.ApplyRuntimeCatalog(missing) && !OmpProviderCatalog.ApplyRuntimeCatalog(unreadable) && Key("other") != null,
                    "An unknown format was taken for an empty catalog: " + list);
            }
            Check(OmpProviderCatalog.ApplyRuntimeCatalog(Empty()) && Offered().Length == 0 && !OmpProviderCatalog.IsApiKey("other"), "A valid empty catalog left entries behind: " + Offered());

            OmpProviderCatalog.ResetToDefaults();
            Check(OmpProviderCatalog.ApiKeys.Select(e => e.Id).SequenceEqual(defaults) && !OmpProviderCatalog.IsApiKey("other"), "Reset did not restore the defaults.");
        }
        finally { OmpProviderCatalog.ResetToDefaults(); }
    }

    /// <summary>A provider list read before the engine reported its catalog is published by that catalog, in both directions.</summary>
    private static void ProviderListFollowsTheCatalog()
    {
        JObject Published(JArray list, string id)
        {
            var copy = (JArray)list.DeepClone();
            ProviderSetup.ApplyProviderCatalog(copy);
            return copy.Cast<JObject>().Single(row => (string?)row["id"] == id);
        }

        OmpProviderCatalog.ResetToDefaults();
        try
        {
            var expanded = ProviderSetup.ParseProviders(new JArray(Enumerable.Range(1, 300)
                .Select(i => new JObject { ["id"] = "service-" + i })));
            Check(expanded?.Any(p => (string?)p["id"] == "service-300") == true, "A new provider was lost at the old row limit.");
            var list = ProviderSetup.ParseProviders(new JObject
            {
                ["providers"] = new JArray(new[] { "cerebras", "zai-coding-plan", "newco-device", "my-extension" }
                    .Select(id => new JObject { ["id"] = id, ["name"] = id, ["available"] = true, ["authenticated"] = true })),
            })!;
            Check((string?)Published(list, "cerebras")["kind"] == "apiKey" && (bool?)Published(list, "zai-coding-plan")["authenticated"] == false,
                "The embedded entries do not describe the list.");

            Check(OmpProviderCatalog.ApplyRuntimeCatalog(Rows(
                ("storedUnder", new[] { new[] { "newco-device", "newco" } }),
                ("apiKeys", new[] { new[] { "newco", "NewCo", "NEWCO_API_KEY" } }))), "The runtime catalog was refused.");
            Check((string?)Published(list, "cerebras")["kind"] == "signIn", "A provider that moved to a sign-in lost its tile.");
            Check((bool?)Published(list, "zai-coding-plan")["authenticated"] == true, "An entry with its own account now still reads as signed out.");
            Check((bool?)Published(list, "newco-device")["authenticated"] == false, "A second way to sign in was listed as an account.");
            Check(Published(list, "my-extension") is var own && (string?)own["kind"] == "signIn" && (bool?)own["authenticated"] == true,
                "A provider omp's rules do not know was changed.");
        }
        finally { OmpProviderCatalog.ResetToDefaults(); }
    }

    private static string ModelList(params JObject[] models) => new JObject { ["models"] = new JArray(models.Cast<object>().ToArray()) }.ToString();

    private static JObject ModelRow(string id, bool? reasoning, JToken? thinking, string? kind = null)
    {
        var row = new JObject { ["provider"] = "p", ["id"] = id };
        if (kind != null) row["kind"] = kind;
        if (reasoning != null) row["reasoning"] = reasoning;
        if (thinking != null) row["thinking"] = thinking;
        return row;
    }

    private static async Task EffortsComeFromOmpAsync()
    {
        JObject Ladder(params string[] efforts) => new JObject { ["mode"] = "effort", ["efforts"] = new JArray(efforts) };
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var gateway = ModelList(
            ModelRow("verified", true, Ladder("low", "high")),
            ModelRow("plain", false, null),
            // omp leaves both fields out for a model whose thinking it has not reviewed.
            ModelRow("provisional", null, null),
            ModelRow("unlisted", null, null),
            ModelRow("levelless", true, null),
            ModelRow("picture", null, null, "image"));
        string? own = null;
        var ownReads = 0;
        var efforts = new ModelShareEfforts(() => Task.FromResult<string?>(gateway),
            () => { Interlocked.Increment(ref ownReads); return Task.FromResult(own); }, NullPompLogger.Instance, () => now);
        string? Of(string id) => efforts.LookupAsync("p/" + id).GetAwaiter().GetResult() is { } levels ? string.Join(",", levels) : null;

        // The CLI fails first: nothing is made up, and the gateway's own answers stand.
        await efforts.ReadAsync();
        Check(ownReads == 1 && Of("verified") == "low,high" && Of("plain") == "" && Of("provisional") == null, "A failed own list changed the gateway's efforts.");

        own = ModelList(
            // `thinking` is the plain list here, and null for a model without levels.
            ModelRow("provisional", true, new JArray("minimal", "low", "medium", "high", "xhigh", "max")),
            ModelRow("verified", true, new JArray("max")),
            ModelRow("levelless", true, JValue.CreateNull()),
            ModelRow("local-only", true, new JArray("low")),
            ModelRow("silent", false, JValue.CreateNull()));
        now += TimeSpan.FromSeconds(11);
        Check(Of("provisional") == null, "A failed own list was read again at once.");
        now += TimeSpan.FromMinutes(1);
        Check(SpinWait.SpinUntil(() => Of("provisional") != null, Patience) && Of("provisional") == "minimal,low,medium,high,xhigh,max",
            "The levels omp offers its own user did not reach the shared model: " + Of("provisional"));
        Check(ownReads == 2 && Of("verified") == "low,high", "The gateway's reviewed levels were replaced.");
        Check(Of("levelless") == null, "A reasoning model without levels was sent as one that does not think.");
        Check(Of("unlisted") == null && Of("local-only") == null && Of("picture") == null && Of("nowhere") == null, "Levels were invented.");

        // The same open models cost no further omp start; a new one does.
        now += TimeSpan.FromMinutes(5);
        await efforts.ReadAsync();
        Check(ownReads == 2, "omp was started again for models it was already asked about.");
        gateway = ModelList(ModelRow("provisional", null, null), ModelRow("silent", null, null));
        await efforts.ReadAsync();
        Check(ownReads == 3 && Of("silent") == "" && Of("verified") == null, "A newly shared model was not looked up.");

        // An unreadable gateway answer keeps what is known.
        gateway = "not json";
        await efforts.ReadAsync();
        Check(Of("provisional") == "minimal,low,medium,high,xhigh,max", "A failed read dropped the known efforts.");
        var reviewed = new ModelShareEfforts(() => Task.FromResult<string?>(ModelList(ModelRow("verified", true, Ladder("low")))),
            () => throw new InvalidOperationException("omp was started although the gateway said everything."), NullPompLogger.Instance);
        await reviewed.ReadAsync();
        Check((await reviewed.LookupAsync("p/verified"))!.Single() == "low", "The gateway's efforts are missing.");
    }

    /// <summary>One <c>omp models</c> process with a fixed answer.</summary>
    private sealed class ModelsLauncher : IOmpProcessLauncher
    {
        public string Output = "";
        public int ExitCode;
        public int Starts;
        public IOmpProcess Start(OmpLaunchOptions options)
        {
            Starts++;
            var process = new ScriptProcess();
            var bytes = Encoding.UTF8.GetBytes(Output);
            process.StandardOutput.Write(bytes, 0, bytes.Length);
            process.StandardOutput.Position = 0;
            process.Finish(ExitCode);
            return process;
        }
    }

    private static async Task OwnModelListRunsOnceAsync()
    {
        var launcher = new ModelsLauncher { Output = ModelList(ModelRow("a", true, new JArray("low"))) };
        Task<string?> Run() => InTime(ModelShareCommand.ModelsAsync(launcher, new OmpLaunchOptions { ExecutablePath = LocalOmp, WorkingDirectory = @"C:\" },
            Array.Empty<string>(), NullPompLogger.Instance, CancellationToken.None), "omp models");
        Check(await Run() == launcher.Output, "The model list did not arrive as printed.");
        launcher.ExitCode = 1;
        Check(await Run() == null, "The output of a failed omp models was used.");
        launcher.Starts = 0;
        var cancelled = false;
        try
        {
            await ModelShareCommand.ModelsAsync(launcher, new OmpLaunchOptions { ExecutablePath = LocalOmp, WorkingDirectory = @"C:\" },
                Array.Empty<string>(), NullPompLogger.Instance, new CancellationToken(true));
        }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled && launcher.Starts == 0, "A cancelled model list still started omp.");
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try { return ((IPEndPoint)probe.LocalEndpoint).Port; }
        finally { probe.Stop(); }
    }

    private static string Http(string status, string body, string headers = "") =>
        "HTTP/1.1 " + status + "\r\nContent-Type: application/json\r\nContent-Length: " + Encoding.UTF8.GetByteCount(body) + "\r\n" + headers +
        "Connection: close\r\n\r\n" + body;

    /// <summary>One request per connection: its head and Content-Length body are recorded, then the scripted answer goes out.</summary>
    private static async Task GatewayAsync(TcpListener listener, ConcurrentQueue<string> requests, Func<string, string> answer)
    {
        while (true)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is SocketException || ex is ObjectDisposedException || ex is InvalidOperationException) { return; }
            using (client)
            {
                var stream = client.GetStream();
                var buffer = new byte[4096];
                var text = "";
                int end;
                while ((end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal)) < 0 || text.Length < end + 4 + BodyLength(text.Substring(0, end)))
                {
                    var read = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                    if (read == 0) break;
                    text += Encoding.ASCII.GetString(buffer, 0, read);
                }

                if (end < 0) continue;
                requests.Enqueue(text);
                var reply = Encoding.UTF8.GetBytes(answer(text.Split(' ')[1]));
                await stream.WriteAsync(reply, 0, reply.Length).ConfigureAwait(false);
            }
        }

        static int BodyLength(string head) => head.Split(new[] { "\r\n" }, StringSplitOptions.None)
            .Where(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            .Select(line => int.Parse(line.Substring(15).Trim())).FirstOrDefault();
    }

    private static string Exchange(int port, X509Certificate2 certificate, string request)
    {
        using var tcp = new TcpClient();
        tcp.Connect(IPAddress.Loopback, port);
        var network = tcp.GetStream();
        network.ReadTimeout = network.WriteTimeout = (int)Patience.TotalMilliseconds;
        using var tls = new SslStream(network, false, (_, presented, _, _) => presented?.GetCertHashString() == certificate.GetCertHashString());
        tls.AuthenticateAsClient("localhost", null, SslProtocols.Tls12, false);
        var bytes = Encoding.ASCII.GetBytes(request);
        tls.Write(bytes, 0, bytes.Length);
        tls.Flush();
        using var received = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = tls.Read(buffer, 0, buffer.Length)) > 0) received.Write(buffer, 0, read);
        return Encoding.UTF8.GetString(received.ToArray());
    }

    private static void ModelShareEfforts()
    {
        const string password = "pomp-test";
        using var key = RSA.Create(2048);
        using var created = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Schannel needs the private key in a user key set, as ModelShareService loads it.
        using var certificate = new X509Certificate2(created.Export(X509ContentType.Pfx, password), password, X509KeyStorageFlags.UserKeySet);

        var models = new JObject
        {
            ["object"] = "list",
            ["data"] = new JArray(
                new JObject { ["id"] = "bare", ["owned_by"] = "gateway" },
                new JObject { ["id"] = "listed", ["reasoning_efforts"] = new JArray("minimal") },
                new JObject { ["id"] = "fixed" },
                new JObject { ["id"] = "unknown" }),
        }.ToString(Newtonsoft.Json.Formatting.None);
        var half = models.Length / 2;
        var chunked = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n" +
            half.ToString("x") + "\r\n" + models.Substring(0, half) + "\r\n" +
            (models.Length - half).ToString("x") + "\r\n" + models.Substring(half) + "\r\n0\r\n\r\n";
        var denied = Http("401 Unauthorized", "{\"error\":\"denied\"}", "X-Gateway: kept\r\n");
        var other = Http("200 OK", "{\"data\":[{\"id\":\"bare\"}]}", "X-Gateway: kept\r\n");

        var requests = new ConcurrentQueue<string>();
        var gateway = new TcpListener(IPAddress.Loopback, 0);
        gateway.Start();
        var serving = GatewayAsync(gateway, requests, target => target switch
        {
            "/v1/models" => Http("200 OK", models),
            "/v1/models?chunked" => chunked,
            "/v1/models?denied" => denied,
            _ => other,
        });
        try
        {
            var port = FreePort();
            using var front = ModelShareTlsFront.Bind(IPAddress.Loopback, port, certificate,
                (_, _) => new ModelShareRegistrationReply(403, new JObject()), message => Console.Error.WriteLine(message), NullPompLogger.Instance,
                id => Task.FromResult<IReadOnlyList<string>?>(id switch
                {
                    "bare" => new[] { "low", "high" },
                    "listed" => new[] { "max" },
                    "fixed" => Array.Empty<string>(),
                    _ => null,
                }));
            front.Start(((IPEndPoint)gateway.LocalEndpoint).Port);
            string Get(string target) => Exchange(port, certificate, "GET " + target + " HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bearer test-token\r\n\r\n");

            foreach (var target in new[] { "/v1/models", "/v1/models?chunked" })
            {
                var reply = Get(target);
                var split = reply.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                Check(reply.StartsWith("HTTP/1.1 200 ", StringComparison.Ordinal) && split > 0, "No model list: " + reply);
                var body = reply.Substring(split + 4);
                Check(reply.Contains("Content-Length: " + Encoding.UTF8.GetByteCount(body) + "\r\n"), "Wrong length of the completed list: " + reply);
                var rows = ((JArray)JObject.Parse(body)["data"]!).Cast<JObject>().ToDictionary(row => (string)row["id"]!);
                string? Efforts(string id) => rows[id]["reasoning_efforts"]?.ToString(Newtonsoft.Json.Formatting.None);
                Check(rows.Count == 4 && (string?)rows["bare"]["owned_by"] == "gateway", "The list lost rows or fields: " + body);
                Check(Efforts("bare") == "[\"low\",\"high\"]", "A missing effort list was not completed: " + body);
                Check(Efforts("listed") == "[\"minimal\"]", "The gateway's own efforts were replaced: " + body);
                Check(Efforts("fixed") == "[]" && Efforts("unknown") == null, "A model without thinking and an unknown one were mixed up: " + body);
            }

            var refused = Get("/v1/models?denied");
            Check(refused == denied, "An error answer to the model list changed: " + refused);
            var body2 = "{\"model\":\"bare\"}";
            var post = "POST /v1/chat/completions HTTP/1.1\r\nHost: localhost\r\nContent-Length: " + body2.Length + "\r\n\r\n" + body2;
            while (requests.TryDequeue(out _)) { }
            var passed = Exchange(port, certificate, post);
            Check(passed == other, "Another path was not passed through unchanged: " + passed);
            Check(requests.TryDequeue(out var forwarded) && forwarded == post, "The gateway did not get the request byte for byte: " + forwarded);
        }
        finally
        {
            gateway.Stop();
            Check(serving.Wait(Patience), "The fake gateway did not stop.");
        }
    }

    private static void EmptyUsageWindows()
    {
        JObject Limit(string label, long? durationMs)
        {
            var window = new JObject { ["id"] = label };
            if (durationMs != null) window["durationMs"] = durationMs;
            return new JObject { ["label"] = label, ["window"] = window, ["amount"] = new JObject { ["usedFraction"] = 0.25 } };
        }

        var text = new JObject
        {
            ["reports"] = new JArray(
                new JObject { ["provider"] = "anthropic", ["limits"] = new JArray(Limit("empty", 0), Limit("five hours", 18000000), Limit("calendar", null)) },
                new JObject { ["provider"] = "openai-codex", ["limits"] = new JArray(Limit("empty", 0)) }),
        }.ToString();
        var usage = OmpUsageReader.Parse(text, DateTimeOffset.UtcNow);
        var report = (JObject)((JArray)usage["reports"]!).Single();
        Check((string?)report["provider"] == "anthropic" && report["limits"]!.Select(l => (string)l["label"]!).SequenceEqual(new[] { "five hours", "calendar" }),
            "A zero-length window was not dropped, or a real one was: " + usage);
        Check(usage["unreportedProviders"]!.Select(p => (string)p!).SequenceEqual(new[] { "openai-codex" }),
            "An account with only empty windows was not listed as unreported: " + usage);
    }
}
