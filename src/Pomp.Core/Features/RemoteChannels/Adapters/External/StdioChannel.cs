using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features.RemoteChannels.Adapters.External;
using Pomp.Hosting;

namespace Pomp.Features.RemoteChannels.Adapters
{
    /// <summary>External adapter as a child process speaking protocol v1 as NDJSON on stdin/stdout (docs/remote-channels.md §8.3).</summary>
    public sealed class StdioChannelFactory : IRemoteChannelFactory
    {
        public ChannelTypeInfo Info { get; } = new ChannelTypeInfo
        {
            Id = "stdio",
            Name = "External program (stdio)",
            NameKo = "외부 프로그램 (stdio)",
            Order = 100,
            Help = "Connects a messenger POMP has no built-in adapter for (an in-house messenger, Microsoft Teams, LINE, JANDI, Dooray!, an n8n workflow) "
                + "through a program you provide. POMP starts it and exchanges one JSON message per line on stdin/stdout, like an MCP stdio server. "
                + "Protocol v1: docs/remote-channels.md §8 (sample: docs/remote-channels-sample-adapter.mjs).",
            HelpKo = "내장되지 않은 메신저(사내 메신저, Teams, LINE, 잔디, 두레이, n8n 워크플로)를 직접 만든 어댑터 프로그램으로 연결합니다. "
                + "POMP가 프로그램을 띄우고 MCP stdio처럼 표준 입출력으로 한 줄에 JSON 하나씩 주고받습니다. "
                + "프로토콜 v1은 docs/remote-channels.md §8을 보세요(예제: docs/remote-channels-sample-adapter.mjs).",
            Capabilities = ExternalPeer.DefaultCapabilities(),
            Fields = new[]
            {
                new ChannelConfigField
                {
                    Key = "command", Label = "Command", LabelKo = "명령", Type = ChannelFieldType.Text, Required = true, Placeholder = "node",
                },
                new ChannelConfigField
                {
                    Key = "args", Label = "Arguments (one per line)", LabelKo = "인수 (한 줄에 하나)", Type = ChannelFieldType.Textarea, Placeholder = "C:\\bots\\adapter.mjs\n--verbose",
                },
                new ChannelConfigField
                {
                    Key = "workingDirectory", Label = "Working folder", LabelKo = "작업 폴더", Type = ChannelFieldType.Text, Advanced = true,
                },
                new ChannelConfigField
                {
                    Key = "env", Label = "Environment variables", LabelKo = "환경 변수", Type = ChannelFieldType.SecretTextarea, Placeholder = "MESSENGER_TOKEN=…\nMESSENGER_URL=https://…",
                },
                ExternalPeer.PrivateFileHostsField(),
            },
        };

        public IRemoteChannelAdapter Create(RemoteChannelContext context) => new StdioChannelAdapter(context);
    }
}

namespace Pomp.Features.RemoteChannels.Adapters.External
{
    /// <summary>Starts the adapter process, restarts it with backoff when it exits on its own, and stops it with shutdown + 1.5 s + tree kill.</summary>
    internal sealed class StdioChannelAdapter : ExternalLinkAdapter
    {
        public StdioChannelAdapter(RemoteChannelContext context)
            : this(context, ParseEnvironment(context.Values.TryGetValue("env", out var env) ? env : null, out var invalidLines), invalidLines)
        {
        }

        private StdioChannelAdapter(RemoteChannelContext context, List<KeyValuePair<string, string>> environment, int invalidLines)
            : base(context, new ExternalPeer(context, environment.Select(pair => pair.Value), localPaths: true))
        {
            Variables = environment;
            if (invalidLines > 0) Peer.Log(PompLogLevel.Warning, invalidLines + " environment line(s) without KEY=VALUE were ignored.");
        }

        /// <summary>The env field's variables, added to the process environment.</summary>
        internal List<KeyValuePair<string, string>> Variables { get; }

        /// <summary>The running adapter process id, or 0.</summary>
        internal int ProcessId { get; private set; }

        /// <summary>The hub stops an adapter within about 2 s and then disposes it (which kills the tree at once).</summary>
        protected override TimeSpan CloseGrace => TimeSpan.FromSeconds(1.5);

        /// <summary>Tie the process tree to a kill-on-close job (off only to exercise the taskkill fallback in tests).</summary>
        internal bool UseJobObject { get; set; } = true;

        protected override Task<IExternalLink> OpenAsync(CancellationToken cancellationToken)
        {
            var command = Context.Value("command");
            if (command.Length == 0)
                throw new RemoteChannelException(PompLanguage.Pick("실행할 명령을 입력하세요.", "Enter the command to run."));

            var workingDirectory = Context.Value("workingDirectory");
            if (workingDirectory.Length > 0)
            {
                workingDirectory = System.Environment.ExpandEnvironmentVariables(workingDirectory);
                if (!Directory.Exists(workingDirectory))
                    throw new RemoteChannelException(PompLanguage.Pick("작업 폴더가 없어요: " + workingDirectory, "The working folder does not exist: " + workingDirectory));
            }
            else if (Directory.Exists(Context.StateDirectory))
            {
                workingDirectory = Context.StateDirectory;
            }

            var pathOverride = Variables.LastOrDefault(pair => string.Equals(pair.Key, "PATH", StringComparison.OrdinalIgnoreCase)).Value;
            var executable = ResolveCommand(command, pathOverride ?? System.Environment.GetEnvironmentVariable("PATH"), workingDirectory)
                ?? throw new RemoteChannelException(PompLanguage.Pick(
                    "'" + command + "' 명령을 찾을 수 없어요. 전체 경로를 쓰거나 그 폴더를 PATH에 넣으세요.",
                    "Could not find the command '" + command + "'. Use a full path or add its folder to PATH."));

            var arguments = Lines(Context.Values.TryGetValue("args", out var args) ? args : null);
            string fileName;
            string argumentLine;
            try
            {
                if (WindowsCommandLine.IsBatchFile(executable))
                {
                    var comSpec = System.Environment.GetEnvironmentVariable("ComSpec");
                    fileName = string.IsNullOrWhiteSpace(comSpec) ? "cmd.exe" : comSpec!;
                    argumentLine = WindowsCommandLine.BuildCmdArguments(executable, arguments);
                }
                else
                {
                    fileName = executable;
                    argumentLine = WindowsCommandLine.Join(arguments);
                }
            }
            catch (ArgumentException)
            {
                throw new RemoteChannelException(PompLanguage.Pick("인수에 쓸 수 없는 문자가 있어요.", "An argument contains a character that cannot be passed."));
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = argumentLine,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
            };
            if (workingDirectory.Length > 0) startInfo.WorkingDirectory = workingDirectory;
            foreach (var pair in Variables) startInfo.EnvironmentVariables[pair.Key] = pair.Value;

            var link = ExternalStdioLink.Start(startInfo, Peer, command, UseJobObject);
            ProcessId = link.ProcessId;
            Peer.Log(PompLogLevel.Info, "started " + Path.GetFileName(executable) + " (pid " + link.ProcessId + ").");
            return Task.FromResult<IExternalLink>(link);
        }

        /// <summary>
        /// The executable for <paramref name="command"/>: a path (absolute, or relative to the working folder) or a name looked up
        /// on <paramref name="path"/>, trying the PATHEXT extensions on Windows. The working folder itself is not searched for bare names.
        /// </summary>
        internal static string? ResolveCommand(string command, string? path, string? workingDirectory)
        {
            command = System.Environment.ExpandEnvironmentVariables(command.Trim().Trim('"'));
            var windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            var extensions = windows
                ? (System.Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                : Array.Empty<string>();

            if (command.IndexOfAny(new[] { '\\', '/' }) >= 0 || Path.IsPathRooted(command))
            {
                var baseDirectory = string.IsNullOrEmpty(workingDirectory) ? System.Environment.CurrentDirectory : workingDirectory!;
                string full;
                try
                {
                    full = Path.GetFullPath(Path.Combine(baseDirectory, command));
                }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
                {
                    return null;
                }
                return Probe(full, extensions);
            }

            foreach (var directory in (path ?? "").Split(Path.PathSeparator))
            {
                var folder = directory.Trim().Trim('"');
                if (folder.Length == 0) continue;
                string candidate;
                try
                {
                    candidate = Path.Combine(folder, command);
                }
                catch (ArgumentException)
                {
                    continue;
                }
                var found = Probe(candidate, extensions);
                if (found != null) return found;
            }
            return null;
        }

        private static string? Probe(string candidate, string[] extensions)
        {
            if (Path.HasExtension(candidate) && File.Exists(candidate)) return candidate;
            foreach (var extension in extensions)
            {
                var withExtension = candidate + extension.Trim().ToLowerInvariant();
                if (File.Exists(withExtension)) return withExtension;
            }
            return extensions.Length == 0 && File.Exists(candidate) ? candidate : null;
        }

        /// <summary>KEY=VALUE lines; blank lines and # comments are skipped, lines without a key count as invalid, and one pair of matching quotes around a value is removed.</summary>
        internal static List<KeyValuePair<string, string>> ParseEnvironment(string? text, out int invalidLines)
        {
            invalidLines = 0;
            var result = new List<KeyValuePair<string, string>>();
            foreach (var raw in (text ?? "").Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                var equals = line.IndexOf('=');
                var key = equals > 0 ? line.Substring(0, equals).Trim() : "";
                if (key.Length == 0 || key.Any(char.IsWhiteSpace))
                {
                    invalidLines++;
                    continue;
                }
                var value = line.Substring(equals + 1).Trim();
                // .env style quoting: one matching pair of quotes around the whole value is not part of it.
                if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[value.Length - 1] == value[0]) value = value.Substring(1, value.Length - 2);
                result.Add(new KeyValuePair<string, string>(key, value));
            }
            return result;
        }

        private static List<string> Lines(string? text) =>
            (text ?? "").Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
    }

    /// <summary>A started adapter process: NDJSON on stdout, stderr to the debug log, kill-on-close job for the whole tree.</summary>
    internal sealed class ExternalStdioLink : IExternalLink
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private readonly Process _process;
        private readonly WindowsJobObject? _job;
        private readonly bool _jobAssigned;
        private readonly TaskCompletionSource<bool> _exited;
        private readonly ExternalPeer _peer;
        private readonly Stream _stdin;
        private readonly Stream _stdout;
        private readonly Stream _stderr;
        private readonly SemaphoreSlim _write = new SemaphoreSlim(1, 1);
        private int _killed;
        private int _disposed;

        private ExternalStdioLink(Process process, WindowsJobObject? job, bool jobAssigned, TaskCompletionSource<bool> exited, ExternalPeer peer)
        {
            _process = process;
            _job = job;
            _jobAssigned = jobAssigned;
            _exited = exited;
            _peer = peer;
            ProcessId = process.Id;
            // Raw streams: the redirected writer's encoding is the console's and could add a BOM; the protocol is UTF-8 without one.
            _stdin = process.StandardInput.BaseStream;
            _stdout = process.StandardOutput.BaseStream;
            _stderr = process.StandardError.BaseStream;
        }

        public int ProcessId { get; }

        public static ExternalStdioLink Start(ProcessStartInfo startInfo, ExternalPeer peer, string command, bool useJob = true)
        {
            var job = useJob ? WindowsJobObject.TryCreate(peer.Logger) : null;
            var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            process.Exited += (sender, args) => exited.TrySetResult(true);
            try
            {
                process.Start();
            }
            catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException || ex is IOException)
            {
                job?.Dispose();
                process.Dispose();
                throw new RemoteChannelException(PompLanguage.Pick("'" + command + "'을(를) 시작하지 못했어요: ", "Could not start '" + command + "': ") + peer.Clean(ex.Message, 200));
            }
            var assigned = false;
            if (job != null)
            {
                assigned = job.TryAssign(process, out var error);
                if (!assigned) peer.Log(PompLogLevel.Debug, "could not add the adapter process to a job object (error " + error + ").");
            }
            return new ExternalStdioLink(process, job, assigned, exited, peer);
        }

        public void Start(Action<string> received, Action<string> closed)
        {
            _ = Task.Run(() => PumpErrorsAsync());
            _ = Task.Run(() => PumpAsync(received, closed));
        }

        public async Task SendAsync(string json, CancellationToken cancellationToken)
        {
            var bytes = Utf8.GetBytes(json + "\n");
            await _write.WaitAsync(cancellationToken).ConfigureAwait(false);
            // The pipe is a synchronous stream on .NET Framework: a write to an adapter that stopped reading blocks and ignores
            // tokens. It runs on its own task that keeps the lock until it ends (the process dies), so the caller's deadline still fires.
            var write = Task.Run(() =>
            {
                _stdin.Write(bytes, 0, bytes.Length);
                _stdin.Flush();
            });
            _ = write.ContinueWith(task =>
            {
                _ = task.Exception;
                _write.Release();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            try
            {
                await ExternalLinks.WithCancellation(write, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException || ex is NotSupportedException)
            {
                throw new IOException(PompLanguage.Pick("외부 어댑터 프로세스가 실행 중이 아니에요.", "The external adapter process is not running."));
            }
        }

        public async Task CloseAsync(TimeSpan grace)
        {
            // End of input is a second hint for adapters that only read stdin.
            try
            {
                if (await _write.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false))
                {
                    try
                    {
                        _stdin.Dispose();
                    }
                    finally
                    {
                        _write.Release();
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException)
            {
            }
            await Task.WhenAny(_exited.Task, Task.Delay(grace)).ConfigureAwait(false);
            Kill();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            Kill();
            try
            {
                _job?.Dispose();
                _process.Dispose();
            }
            catch (Exception ex)
            {
                _peer.Log(PompLogLevel.Debug, "disposing the process failed: " + ex.Message);
            }
        }

        private async Task PumpAsync(Action<string> received, Action<string> closed)
        {
            var reader = new ExternalLineReader(_stdout, ExternalPeer.MaxMessageBytes, () => _peer.Log(PompLogLevel.Warning, "ignored a message larger than 1 MB."));
            try
            {
                while (true)
                {
                    var line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line == null) break;
                    received(line);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException)
            {
                // The pipe closed.
            }
            await Task.WhenAny(_exited.Task, Task.Delay(2000)).ConfigureAwait(false);
            closed(ExitReason());
        }

        private async Task PumpErrorsAsync()
        {
            var reader = new ExternalLineReader(_stderr, 16 * 1024, () => _peer.Log(PompLogLevel.Debug, "stderr: (a long line was skipped)"));
            try
            {
                while (true)
                {
                    var line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line == null) return;
                    _peer.Log(PompLogLevel.Debug, "stderr: " + _peer.Clean(line, 500));
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException)
            {
            }
        }

        private string ExitReason()
        {
            try
            {
                if (_process.HasExited)
                {
                    var code = _process.ExitCode;
                    return PompLanguage.Pick("어댑터 프로세스가 끝났어요(종료 코드 " + code + ").", "The adapter process exited (exit code " + code + ").");
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is Win32Exception)
            {
            }
            return PompLanguage.Pick("어댑터 프로세스가 표준 출력을 닫았어요.", "The adapter process closed its output.");
        }

        private void Kill()
        {
            if (Interlocked.Exchange(ref _killed, 1) == 1) return;
            try
            {
                // Terminating the job ends the adapter and everything it started.
                if (_jobAssigned && _job!.Terminate()) return;
            }
            catch (Exception ex)
            {
                _peer.Log(PompLogLevel.Debug, "TerminateJobObject failed: " + ex.Message);
            }
            try
            {
                if (_process.HasExited) return;
            }
            catch (InvalidOperationException)
            {
                return;
            }
            // No job: taskkill walks the tree while the root still runs, then the root goes. Synchronous on purpose: our Process
            // object holds the root's handle until Dispose, so its id cannot be recycled for another process meanwhile.
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                try
                {
                    // An absolute path (no PATH lookup); output not redirected, as an unread pipe could stall it.
                    var taskkill = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.System), "taskkill.exe");
                    using var tree = Process.Start(new ProcessStartInfo(taskkill, "/PID " + ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + " /T /F")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    });
                    tree?.WaitForExit(3000);
                }
                catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException || ex is IOException)
                {
                    _peer.Log(PompLogLevel.Debug, "taskkill failed: " + ex.Message);
                }
            }
            try
            {
                _process.Kill();
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is Win32Exception)
            {
                // Already exited.
            }
        }
    }
}
