using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Internal;

namespace Pomp.AgentClients
{
    /// <summary>
    /// Isolated Git work tree for a single ACP or host-orchestrated team worker.
    /// Captures a unified diff patch compatible with <see cref="IsolationResults"/> and removes the work tree on dispose.
    /// </summary>
    internal sealed class AcpWorktree : IDisposable
    {
        private readonly string _gitRoot;
        private readonly string _worktreeRoot;
        private readonly string _workspaceRoot;
        private int _disposed;

        public string WorkingDirectory { get; }

        private AcpWorktree(string gitRoot, string worktreeRoot, string workingDirectory, string workspaceRoot)
        {
            _gitRoot = gitRoot;
            _worktreeRoot = worktreeRoot;
            WorkingDirectory = workingDirectory;
            _workspaceRoot = workspaceRoot;
        }

        public static async Task<AcpWorktree> CreateAsync(string workspaceRoot, CancellationToken token)
        {
            var fullWorkspace = Path.GetFullPath(workspaceRoot).TrimEnd('\\', '/');
            var gitRoot = PompSession.FindGitRoot(fullWorkspace)
                ?? throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 Git 저장소가 아니에요.", "The workspace is not a Git repository."));
            var fullGit = Path.GetFullPath(gitRoot).TrimEnd('\\', '/');

            var head = await RunGitAsync(fullGit, "rev-parse --verify HEAD", token).ConfigureAwait(false);
            if (head.ExitCode != 0)
                throw new InvalidOperationException(PompLanguage.Pick("Git 커밋이 없어 격리 작업 트리를 만들 수 없어요.", "Cannot create an isolated work tree without a Git commit."));

            var baseDir = ProjectData.Folder(fullWorkspace, "wt");
            Directory.CreateDirectory(baseDir);
            var wtRoot = Path.Combine(baseDir, "acp-" + Guid.NewGuid().ToString("N"));
            var add = await RunGitAsync(fullGit, "worktree add --detach --quiet " + Quote(wtRoot) + " HEAD", token).ConfigureAwait(false);
            if (add.ExitCode != 0)
            {
                TryDeleteDirectory(wtRoot);
                throw new InvalidOperationException(PompLanguage.Pick("격리 작업 트리를 만들지 못했어요: ", "Failed to create isolated work tree: ") + TrimError(add.StdErr, add.StdOut));
            }

            string workDir = wtRoot;
            if (!string.Equals(fullWorkspace, fullGit, StringComparison.OrdinalIgnoreCase))
            {
                var prefix = fullGit + Path.DirectorySeparatorChar;
                if (fullWorkspace.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    var rel = fullWorkspace.Substring(prefix.Length);
                    var sub = Path.Combine(wtRoot, rel);
                    if (Directory.Exists(sub)) workDir = sub;
                }
            }

            return new AcpWorktree(fullGit, wtRoot, workDir, fullWorkspace);
        }

        /// <summary>Captures tracked and newly created files as a unified diff patch file under <c>.pomp/local/isolation</c>. Returns null if empty.</summary>
        public async Task<string?> CapturePatchAsync(string jobId, CancellationToken token)
        {
            const string excludes = " -- . \":(exclude).pomp/local\" \":(exclude).pomp/local/**\"";
            await RunGitAsync(_worktreeRoot, "add -N" + excludes, token).ConfigureAwait(false);
            var diff = await RunGitAsync(_worktreeRoot, "-c core.quotepath=false diff --no-renames --no-ext-diff HEAD" + excludes, token).ConfigureAwait(false);
            if (diff.ExitCode != 0)
                throw new InvalidOperationException(PompLanguage.Pick("격리 변경 패치를 만들지 못했어요: ", "Failed to capture isolated diff patch: ") + TrimError(diff.StdErr, diff.StdOut));
            if (string.IsNullOrWhiteSpace(diff.StdOut)) return null;

            var patchDir = ProjectData.Folder(_workspaceRoot, "isolation");
            Directory.CreateDirectory(patchDir);
            var safeName = SanitizeFileName(jobId) + "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".patch";
            var patchPath = Path.Combine(patchDir, safeName);
            AtomicFile.WriteAllText(patchPath, diff.StdOut, false);
            return patchPath;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { RunGitSync(_gitRoot, "worktree remove --force " + Quote(_worktreeRoot), 10000); } catch { }
            TryDeleteDirectory(_worktreeRoot);
            try { RunGitSync(_gitRoot, "worktree prune", 5000); } catch { }
        }

        private static string SanitizeFileName(string value)
        {
            var sb = new StringBuilder(Math.Min(value.Length, 48));
            foreach (var ch in value)
            {
                if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch is '-' or '_')
                    sb.Append(ch);
                if (sb.Length >= 48) break;
            }
            return sb.Length > 0 ? sb.ToString() : "acp";
        }

        private static string Quote(string value) => "\"" + value.Replace("\\\"", "\\\\\"").Replace("\"", "\\\"") + "\"";

        private static string TrimError(string err, string stdout)
        {
            var text = string.IsNullOrWhiteSpace(err) ? stdout : err;
            text = text.Trim();
            return text.Length > 240 ? text.Substring(0, 240) : text;
        }

        private static void TryDeleteDirectory(string path)
        {
            if (!Directory.Exists(path)) return;
            try
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
                }
                Directory.Delete(path, recursive: true);
            }
            catch { }
        }

        private static async Task<(int ExitCode, string StdOut, string StdErr)> RunGitAsync(string cwd, string args, CancellationToken token)
        {
            var start = new ProcessStartInfo("git", args)
            {
                WorkingDirectory = cwd,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            using var process = Process.Start(start)
                ?? throw new InvalidOperationException(PompLanguage.Pick("git 프로세스를 시작하지 못했어요.", "Failed to start git."));
            using var reg = token.Register(() => { try { if (!process.HasExited) process.Kill(); } catch { } });
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            await Task.Run(() => process.WaitForExit(), token).ConfigureAwait(false);
            return (process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
        }

        private static void RunGitSync(string cwd, string args, int timeoutMs)
        {
            var start = new ProcessStartInfo("git", args)
            {
                WorkingDirectory = cwd,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(start);
            if (process == null) return;
            if (!process.WaitForExit(timeoutMs)) { try { process.Kill(); } catch { } }
        }
    }
}
