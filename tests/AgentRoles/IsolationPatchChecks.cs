using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Adapters;
using Pomp.AgentClients;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Permissions;

internal static class IsolationPatchChecks
{
    private sealed class Editor : ITextBufferAdapter, IPermissionGate
    {
        internal string? Dirty;
        internal PermissionRequest? Request;
        internal PermissionDecision Decision = PermissionDecision.Deny;
        internal Action? DuringApproval;

        public Task<BufferSnapshot?> ReadAsync(string path, CancellationToken token) =>
            Task.FromResult<BufferSnapshot?>(path == Dirty ? new BufferSnapshot { Path = path, IsDirty = true, IsOpenInEditor = true } : null);
        public Task<PermissionResponse> RequestAsync(PermissionRequest request, CancellationToken token)
        {
            Request = request;
            DuringApproval?.Invoke();
            return Task.FromResult(new PermissionResponse(Decision));
        }
        public void ResetSession() => throw new NotSupportedException();
        public Task<BufferEditResult> ApplyEditsAsync(BufferEditRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task HoldDiskEditAsync(Guid id, IReadOnlyList<string> paths, CancellationToken token) => throw new NotSupportedException();
        public Task ShowDiskEditAsync(Guid id, string path, byte[]? before, byte[]? after, CancellationToken token) => throw new NotSupportedException();
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static void Run(string root)
    {
        Check(GitPatch.Parse("diff --git a/run b/run\nold mode 100644\nnew mode 100755\n").Count == 0, "Mode-only change became a file edit.");
        var quoted = GitPatch.Parse("diff --git \"a/\\303\\251 file\" \"b/\\303\\251 file\"\nnew file mode 100644\nindex 0000000..e69de29\n").Single();
        Check(quoted.Path == "é file" && quoted.Kind == GitPatch.ChangeKind.Create, "Quoted Git path was not decoded.");
        foreach (var paths in new[] { "a/one b/two", "a/../x b/../x", "a/x:stream b/x:stream", "a/x b/x\t", "a/CON b/CON" })
        {
            try { GitPatch.Parse("diff --git " + paths + "\ndeleted file mode 100644\nindex e69de29..0000000\n"); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("Accepted invalid empty-file paths: " + paths);
        }

        var repo = Directory.CreateDirectory(Path.Combine(root, "patch-review")).FullName;
        var language = PompLanguage.Choice;
        try
        {
            var host = new OfflineKnowledgeHost(repo, Path.Combine(root, "patch-data"));
            Git(repo, "init -q");
            Git(repo, "config core.autocrlf false");
            const string emptyOld = "삭제 대상.txt", emptyNew = "새 파일.txt", bom = "\uFEFF";
            var before = new Dictionary<string, string>
            {
                [emptyOld] = "", ["first.txt"] = bom + "old\ntail\n", ["remove.txt"] = bom + "deleted",
                ["plain.txt"] = "plain\n", ["strip.txt"] = bom + "same\n", ["prefix.txt"] = "same\n",
            };
            var after = new Dictionary<string, string>
            {
                [emptyNew] = "", ["first.txt"] = bom + "new\ntail\n", ["created.txt"] = bom + "created",
                ["plain.txt"] = "edited\n", ["strip.txt"] = "same\n", ["prefix.txt"] = bom + "same\n",
            };
            void Write(string dir, string name, string value) => File.WriteAllBytes(Path.Combine(dir, name), Encoding.UTF8.GetBytes(value));
            bool Matches(string name, string value) => File.ReadAllBytes(Path.Combine(repo, name)).SequenceEqual(Encoding.UTF8.GetBytes(value));
            Write(repo, ".gitignore", "!*.txt\n");
            foreach (var file in before) Write(repo, file.Key, file.Value);
            Git(repo, "add -f -- *.txt");
            Git(repo, "-c user.email=test@example.com -c user.name=Test commit --no-gpg-sign -qm initial");
            string patch;
            using (var tree = AcpWorktree.CreatePipelineAsync(repo, CancellationToken.None).GetAwaiter().GetResult())
            {
                foreach (var name in before.Keys.Except(after.Keys)) File.Delete(Path.Combine(tree.WorkingDirectory, name));
                foreach (var file in after) Write(tree.WorkingDirectory, file.Key, file.Value);
                patch = tree.CapturePatchAsync("review", CancellationToken.None).GetAwaiter().GetResult() ?? throw new InvalidOperationException("Missing patch.");
            }

            var text = File.ReadAllText(patch);
            var editor = new Editor();
            using var ui = new UiHub(NullPompLogger.Instance);
            using var ready = new ManualResetEventSlim();
            using var results = new IsolationResults(editor, host, editor, ui, NullPompLogger.Instance, (_, _) => ready.Set(), _ => throw new NotSupportedException());
            JToken Item() => results.View()["items"]!.Single();
            void Apply(string status)
            {
                editor.Request = null;
                results.HandleAsync(new JObject { ["action"] = "apply", ["root"] = repo, ["id"] = (string?)Item()["id"] }).GetAwaiter().GetResult();
                Check((string?)Item()["status"] == status, "Unexpected patch status: " + Item());
            }

            results.SetContext(repo, "member");
            results.ObservePatch(patch, "reviewer", "job", repo, "member");
            Check(ready.Wait(30000), "Member patch intake timed out.");
            PompLanguage.Choice = PompUiLanguage.English;
            Apply("pending");
            Check(editor.Request?.Title.Contains("member reviewer") == true, "Individual approval lost the member label.");
            ready.Reset();
            results.SetContext(repo, "team");
            results.ObserveTeamPatch(patch, "Build Crew", "job", repo, "team");
            Check(ready.Wait(30000), "Team patch intake timed out.");
            var files = Item()["files"]!.ToDictionary(f => (string)f["path"]!, f => (string)f["kind"]!);
            Check(files[emptyOld] == "delete" && files[emptyNew] == "create" && files.Count == 8, "Review omitted or misclassified files.");
            editor.Dirty = Path.Combine(repo, "plain.txt");
            Apply("pending");
            Check(editor.Request == null && Matches("plain.txt", before["plain.txt"]), "Unsaved edits reached approval.");
            editor.Dirty = null;
            Write(repo, "first.txt", "old\ntail\n");
            Apply("pending");
            Check(editor.Request == null, "A missing BOM matched a BOM-prefixed preimage.");
            Write(repo, "first.txt", before["first.txt"]);
            PompLanguage.Choice = PompUiLanguage.Korean;
            Apply("pending");
            Check(editor.Request?.Title.Contains("팀 Build Crew") == true && editor.Request.Diff == text && !File.Exists(Path.Combine(repo, emptyNew)),
                "Denied Korean team review changed files or showed the wrong subject or patch.");
            PompLanguage.Choice = PompUiLanguage.English;
            editor.Decision = PermissionDecision.Allow;
            editor.DuringApproval = () => Write(repo, emptyOld, bom);
            Apply("pending");
            Check(editor.Request?.Title.Contains("team Build Crew") == true && Matches(emptyOld, bom) && Matches("first.txt", before["first.txt"]),
                "Team review did not protect a formerly empty file modified during approval.");
            Write(repo, emptyOld, "");
            editor.DuringApproval = null;
            Apply("applied");
            Check(editor.Request?.RequiresUserDecision == true && editor.Request.Diff == text && File.ReadAllText(patch) == text,
                "Approval did not retain the original Git patch.");
            foreach (var file in after) Check(Matches(file.Key, file.Value), "Incorrect bytes after approval: " + file.Key);
            foreach (var name in before.Keys.Except(after.Keys)) Check(!File.Exists(Path.Combine(repo, name)), "File was not deleted: " + name);
        }
        finally
        {
            PompLanguage.Choice = language;
            foreach (var file in Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(repo, recursive: true);
        }
    }

    private static void Git(string repo, string args)
    {
        using var process = Process.Start(new ProcessStartInfo("git", args)
        {
            WorkingDirectory = repo, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
        })!;
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(10000)) { process.Kill(); throw new TimeoutException("git " + args); }
        if (process.ExitCode != 0) throw new InvalidOperationException("git " + args + ": " + error.Result);
    }
}
