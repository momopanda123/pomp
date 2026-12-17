using System;
using System.Collections.Generic;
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
        private readonly string? _pipelineDirectory;
        private string? _baseline;
        private int _disposed;

        private const string PipelinePathspec = " -- . \":(glob,icase,exclude)**/.pomp/local\" \":(glob,icase,exclude)**/.pomp/local/**\"";

        private readonly string _workingDirectory;
        public string WorkingDirectory
        {
            get
            {
                if (_pipelineDirectory != null)
                {
                    ProjectData.CheckDirectPath(_workingDirectory);
                    if (!Directory.Exists(_workingDirectory))
                        throw new InvalidOperationException(PompLanguage.Pick("파이프라인 작업 폴더가 없어졌어요.", "The pipeline working directory no longer exists."));
                }
                return _workingDirectory;
            }
        }

        private AcpWorktree(string gitRoot, string worktreeRoot, string workingDirectory, string workspaceRoot, string? pipelineDirectory = null)
        {
            _gitRoot = gitRoot;
            _worktreeRoot = worktreeRoot;
            _workingDirectory = workingDirectory;
            _workspaceRoot = workspaceRoot;
            _pipelineDirectory = pipelineDirectory;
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

        /// <summary>Starts a pipeline from the original on-disk Git files, not just HEAD or the original index.</summary>
        public static async Task<AcpWorktree> CreatePipelineAsync(string workspaceRoot, CancellationToken token)
        {
            var workspace = Path.GetFullPath(workspaceRoot);
            var gitRoot = PompSession.FindGitRoot(workspace)
                ?? throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 Git 저장소가 아니에요.", "The workspace is not a Git repository."));
            var head = await RequireGitAsync(gitRoot, "rev-parse --verify HEAD", token).ConfigureAwait(false);
            head = head.Trim();
            var baseDir = ProjectData.Folder(workspace, "wt");
            ProjectData.CheckDirectPath(baseDir);
            var directory = Path.Combine(baseDir, "pipeline-" + Guid.NewGuid().ToString("N"));
            var tree = Path.Combine(directory, "m");
            var gitSubfolder = workspace.Substring(gitRoot.TrimEnd('\\', '/').Length).TrimStart('\\', '/');
            var workingDirectory = Path.Combine(tree, gitSubfolder);
            var worktree = new AcpWorktree(gitRoot, tree, workingDirectory, workspace, directory);
            try
            {
                Directory.CreateDirectory(directory);
                await RequireGitAsync(gitRoot, "worktree add --detach --quiet --no-checkout " + Quote(tree) + " " + head, token).ConfigureAwait(false);
                // An index deletion does not imply that the file was deleted on disk (and it may now be ignored).
                var indexedTask = RequireGitAsync(gitRoot, "ls-files -z --cached --others --exclude-standard" + PipelinePathspec, token);
                var removedTask = RequireGitAsync(gitRoot, "diff --cached --name-only --no-renames --diff-filter=D -z " + head + PipelinePathspec, token);
                await Task.WhenAll(indexedTask, removedTask).ConfigureAwait(false);
                var copied = new HashSet<string>(Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                var direct = new HashSet<string>(StringComparer.Ordinal) { gitRoot };
                foreach (var listing in new[] { await indexedTask.ConfigureAwait(false), await removedTask.ConfigureAwait(false) })
                foreach (var entry in listing.Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    token.ThrowIfCancellationRequested();
                    var relative = entry.TrimEnd('/');
                    if (!copied.Add(relative)) continue;
                    if (relative.IndexOf('\\') >= 0 || HasGitComponent(relative))
                        throw new IOException(PompLanguage.Pick("Git 파일 경로를 격리 작업 트리로 복사할 수 없어요.", "A Git file path cannot be copied into the isolated work tree."));
                    var path = PortableRelativePath.Validate(relative, 32767).Replace('/', Path.DirectorySeparatorChar);
                    var source = Path.Combine(gitRoot, path);
                    var destination = Path.Combine(tree, path);
                    try
                    {
                        if ((SnapshotAttributes(source, direct) & FileAttributes.Directory) != 0)
                        {
                            // Git lists a gitlink as one entry, never the nested repository's files.
                            Directory.CreateDirectory(destination);
                            continue;
                        }
                    }
                    catch (FileNotFoundException) { continue; }
                    catch (DirectoryNotFoundException) { continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Copy(source, destination);
                }
                Directory.CreateDirectory(workingDirectory);
                await RequireGitAsync(tree, "-c core.sparseCheckout=false read-tree " + head, token).ConfigureAwait(false);
                worktree._baseline = await worktree.SnapshotPipelineTreeAsync(token, initial: true).ConfigureAwait(false);
                return worktree;
            }
            catch
            {
                worktree.Dispose();
                throw;
            }
        }

        private static FileAttributes SnapshotAttributes(string path, HashSet<string> directories)
        {
            var parent = Path.GetDirectoryName(path)!;
            if (!directories.Contains(parent) && (SnapshotAttributes(parent, directories) & FileAttributes.Directory) != 0)
                directories.Add(parent);
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException(PompLanguage.Pick("격리 작업 트리로 복사할 경로에 심볼릭 링크나 정션이 있어요.", "A path in the isolated work tree snapshot contains a symbolic link or junction."));
            return attributes;
        }

        private static bool HasGitComponent(string path) =>
            path.Equals(".git", StringComparison.OrdinalIgnoreCase) || path.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith("/.git", StringComparison.OrdinalIgnoreCase) || path.IndexOf("/.git/", StringComparison.OrdinalIgnoreCase) >= 0;

        private async Task<string> SnapshotPipelineTreeAsync(CancellationToken token, bool initial = false)
        {
            // At creation the copy contains only the files selected from the original, including any staged ignored files.
            ProjectData.CheckDirectPath(_worktreeRoot);
            await RequireGitAsync(_worktreeRoot, "-c core.sparseCheckout=false add -A" + (initial ? " -f" : "") + PipelinePathspec, token).ConfigureAwait(false);
            return (await RequireGitAsync(_worktreeRoot, "write-tree", token).ConfigureAwait(false)).Trim();
        }

        private static async Task<string> RequireGitAsync(string cwd, string args, CancellationToken token)
        {
            var result = await RunGitAsync(cwd, args, token).ConfigureAwait(false);
            if (result.ExitCode != 0)
                throw new InvalidOperationException(PompLanguage.Pick("파이프라인 격리 작업 트리를 준비하지 못했어요: ", "The isolated pipeline work tree operation failed: ") + TrimError(result.StdErr, result.StdOut));
            return result.StdOut;
        }

        /// <summary>Captures tracked and newly created files as a unified diff patch file under <c>.pomp/local/isolation</c>. Returns null if empty.</summary>
        public async Task<string?> CapturePatchAsync(string jobId, CancellationToken token)
        {
            const string excludes = " -- . \":(exclude).pomp/local\" \":(exclude).pomp/local/**\"";
            (int ExitCode, string StdOut, string StdErr) diff;
            if (_baseline != null)
            {
                // Compare the initial disk snapshot with the final one, even if a stage moved HEAD or wrote untracked files.
                var final = await SnapshotPipelineTreeAsync(token).ConfigureAwait(false);
                diff = await RunGitAsync(_worktreeRoot, "-c core.quotepath=false diff --no-color --no-renames --no-ext-diff --no-textconv --src-prefix=a/ --dst-prefix=b/ " + _baseline + " " + final + PipelinePathspec, token).ConfigureAwait(false);
            }
            else
            {
                await RunGitAsync(_worktreeRoot, "add -N" + excludes, token).ConfigureAwait(false);
                diff = await RunGitAsync(_worktreeRoot, "-c core.quotepath=false diff --no-renames --no-ext-diff HEAD" + excludes, token).ConfigureAwait(false);
            }
            if (diff.ExitCode != 0)
                throw new InvalidOperationException(PompLanguage.Pick("격리 변경 패치를 만들지 못했어요: ", "Failed to capture isolated diff patch: ") + TrimError(diff.StdErr, diff.StdOut));
            if (string.IsNullOrWhiteSpace(diff.StdOut)) return null;

            var patchDir = ProjectData.Folder(_workspaceRoot, "isolation");
            if (_pipelineDirectory != null) ProjectData.CheckDirectPath(patchDir);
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
            TryDeleteDirectory(_pipelineDirectory ?? _worktreeRoot);
            if (_pipelineDirectory == null)
            {
                try { RunGitSync(_gitRoot, "worktree prune", 5000); } catch { }
            }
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
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) == 0)
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(path))
                    {
                        var childAttributes = File.GetAttributes(entry);
                        if ((childAttributes & FileAttributes.Directory) != 0) TryDeleteDirectory(entry);
                        else
                        {
                            if ((childAttributes & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) == FileAttributes.ReadOnly)
                                File.SetAttributes(entry, childAttributes & ~FileAttributes.ReadOnly);
                            File.Delete(entry);
                        }
                    }
                }
                Directory.Delete(path);
            }
            catch { }
        }

        private static async Task<(int ExitCode, string StdOut, string StdErr)> RunGitAsync(string cwd, string args, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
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
            // A cancelled subprocess must actually exit before its owner can delete the working directory.
            await Task.Run(() => process.WaitForExit()).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return (process.ExitCode, stdout, stderr);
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
