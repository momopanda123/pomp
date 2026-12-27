using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using Pomp.Adapters;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Tools;

// dotnet run --project tests/AgentRoles -- --work-cleanup
internal static class WorkCleanupChecks
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("WorkCleanupChecks failed: " + message);
    }

    internal static void Run(string root)
    {
        CutOffUsage();
        WorkerFolders(root);
        PartialPackageList(root);
        BreakpointLine(root);
        HostControlPlaneChecks.CloseWhileReplying(root);
    }

    private static void CutOffUsage()
    {
        JObject Message(string stop, long output, string text) => new JObject
        {
            ["stopReason"] = stop, ["usage"] = new JObject { ["output"] = output },
            ["content"] = new JArray(new JObject { ["type"] = "thinking", ["thinking"] = new string('t', 400) }, new JObject { ["type"] = "text", ["text"] = text }),
        };
        var text = new string('x', 3600);
        Check(MessageUsage.UnreportedOutput(Message("aborted", 2, text)) == 998, "a stopped reply must count what it wrote");
        Check(MessageUsage.UnreportedOutput(Message("error", 0, text)) == 1000, "a failed reply must count what it wrote");
        Check(MessageUsage.UnreportedOutput(Message("aborted", 700, text)) == 0, "a plausible report must win over the estimate");
        Check(MessageUsage.UnreportedOutput(Message("stop", 2, text)) == 0, "a finished reply keeps the provider's count");
        Check(MessageUsage.UnreportedOutput(JObject.Parse("{stopReason:'aborted',content:[]}")) == 0 && MessageUsage.UnreportedOutput(null) == 0, "nothing written, nothing counted");
        Console.WriteLine("PASS: a cut-off reply counts the text it streamed when the provider did not.");
    }

    private static void WorkerFolders(string root)
    {
        var data = Path.Combine(root, "worker-folders");
        string Folder(string path, bool configured = false, bool old = false)
        {
            var db = Path.Combine(Directory.CreateDirectory(Path.Combine(path, "daemon")).FullName, "daemon.db");
            File.WriteAllText(db, "");
            if (configured) File.WriteAllText(Path.Combine(path, "config.yml"), "");
            if (old) Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
            return path;
        }
        var held = Folder(WorkerDirectories.New(data, 1, "held"));
        System.Threading.Tasks.Task deletion;
        using (new FileStream(Path.Combine(held, "daemon", "daemon.db"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            deletion = WorkerDirectories.DeleteAsync(held, NullPompLogger.Instance);
            Thread.Sleep(400);
            Check(Directory.Exists(held) && !deletion.IsCompleted, "the clean-up gave up at an open database");
        }
        Check(deletion.Wait(5000) && !Directory.Exists(held), "the folder stayed after its database was closed");

        var omp = Path.Combine(data, "omp");
        var gone = new[] { Folder(WorkerDirectories.New(data, 2, "dead"), configured: true), Folder(Path.Combine(omp, "worker-0a0b"), old: true) };
        var kept = new[]
        {
            Folder(WorkerDirectories.New(data, 1, "own"), old: true), Folder(WorkerDirectories.New(data, 3, "other-window"), old: true),
            Folder(Path.Combine(omp, "worker-0c0d"), configured: true, old: true), Folder(Path.Combine(omp, "worker-0e0f")),
        };
        WorkerDirectories.DeleteStale(data, 1, pid => pid == 3, NullPompLogger.Instance);
        Check(!gone.Any(Directory.Exists), "a leftover folder stayed");
        Check(kept.All(Directory.Exists), "a folder that may be in use was deleted");
        Console.WriteLine("PASS: worker folders go once omp lets go of them, and leftovers go without touching another window's workers.");
    }

    private sealed class Breakpoints : IDebuggerAdapter
    {
        public System.Threading.Tasks.Task<BreakpointInfo> AddBreakpointAsync(BreakpointSpec spec, CancellationToken token) =>
            System.Threading.Tasks.Task.FromResult(new BreakpointInfo { File = spec.File, Line = spec.Line, Enabled = true, BindingState = "pending" });
        public System.Threading.Tasks.Task<IReadOnlyList<BreakpointInfo>> ListBreakpointsAsync(BreakpointFilter? filter, CancellationToken token) => throw new NotSupportedException();
        public System.Threading.Tasks.Task<bool> RemoveBreakpointAsync(string file, int line, CancellationToken token) => throw new NotSupportedException();
        public System.Threading.Tasks.Task<bool> SetBreakpointEnabledAsync(string file, int line, bool enabled, CancellationToken token) => throw new NotSupportedException();
        public System.Threading.Tasks.Task<DebugState> GetDebugStateAsync(int maxFrames, bool includeLocals, CancellationToken token) => throw new NotSupportedException();
        public System.Threading.Tasks.Task<DebugState> ControlAsync(DebugAction action, CancellationToken token) => throw new NotSupportedException();
    }

    private static void BreakpointLine(string root)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(root, "breakpoints")).FullName;
        var file = Path.Combine(workspace, "a.cs");
        var host = new OfflineKnowledgeHost(workspace, Path.Combine(root, "breakpoints-data")) { DebuggerAdapter = new Breakpoints() };
        var tool = HostToolCatalog.CreateDefault(host, host).Single(t => t.Definition.Name == "manage_breakpoints");
        string Add(int line) => tool.ExecuteAsync(new HostToolInvocation("host", "tool", "manage_breakpoints",
            new JObject { ["action"] = "add", ["file"] = "a.cs", ["line"] = line }), default).GetAwaiter().GetResult().Content.Single().Text!;
        File.WriteAllText(file, "saved");
        host.LiveBuffers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [file] = "void Main()\r\n{\r\n    Run();\r\n}" };
        Check(Add(2).Contains("\nLine text: {\n") && Add(3).Contains("\nLine text: Run();\n"), "a breakpoint must show the line it stands on: " + Add(3));
        Check(!Add(9).Contains("Line text") && Add(9).StartsWith("Added breakpoint"), "a line past the end only leaves the text out");
        Console.WriteLine("PASS: adding a breakpoint tells which line text it stands on.");
    }

    private static void PartialPackageList(string root)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var host = new OfflineKnowledgeHost(workspace, Path.Combine(root, "packages-data"))
        {
            Packages = new[]
            {
                new PackageInfo { Project = "App", Id = "Newtonsoft.Json", Version = "13.0.3" },
                new PackageInfo { Project = "Broken", Error = "No name.\r\nParameter: fullName" },
            },
        };
        var tool = HostToolCatalog.CreateDefault(host, host).Single(t => t.Definition.Name == "manage_nuget");
        string List(JObject args) => tool.ExecuteAsync(new HostToolInvocation("host", "tool", "manage_nuget", args), default).GetAwaiter().GetResult().Content.Single().Text!;
        var all = List(new JObject { ["action"] = "list" });
        Check(all.Contains("1 in 1 project") && all.Contains("Newtonsoft.Json 13.0.3") && all.Contains("[not read: Broken - No name. Parameter: fullName]"), all);
        var none = List(new JObject { ["action"] = "list", ["packageId"] = "missing" });
        Check(none.StartsWith("No NuGet packages found") && none.Contains("[not read: Broken"), none);
        Console.WriteLine("PASS: a project NuGet cannot read is named beside the packages of the others.");
    }
}
