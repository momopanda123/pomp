using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Pomp.Diagnostics;
using Pomp.Hosting;

namespace Pomp.Bridge
{
    /// <summary>
    /// Starts the real omp process with <see cref="System.Diagnostics.Process"/>: redirected stdio, no window, given working
    /// directory and environment, correct Windows argument quoting, batch files (<c>omp.cmd</c>) run through
    /// <c>cmd.exe /d /e:on /v:off /s /c</c>, and the process placed in a kill-on-close Job Object so it cannot outlive Visual Studio.
    /// </summary>
    public sealed class SystemOmpProcessLauncher : IOmpProcessLauncher
    {
        private readonly IPompLogger _logger;

        public SystemOmpProcessLauncher(IPompLogger? logger = null)
        {
            _logger = logger ?? NullPompLogger.Instance;
        }

        /// <inheritdoc />
        public IOmpProcess Start(OmpLaunchOptions options)
        {
            if (options == null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            if (string.IsNullOrWhiteSpace(options.ExecutablePath))
            {
                throw new ArgumentException("OmpLaunchOptions.ExecutablePath is empty.", nameof(options));
            }

            BuildCommand(options, out var fileName, out var arguments);

            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                CreateNoWindow = true,
            };
            if (!string.IsNullOrEmpty(options.WorkingDirectory))
            {
                startInfo.WorkingDirectory = options.WorkingDirectory;
            }

            foreach (var pair in options.Environment)
            {
                startInfo.EnvironmentVariables[pair.Key] = pair.Value;
            }

            CompletePath(startInfo, options.ExecutablePath);

            var job = WindowsJobObject.TryCreate(_logger);
            var wrapper = new SystemOmpProcess(job, _logger);
            try
            {
                wrapper.Start(startInfo);
                // User-supplied extra arguments may carry secrets (--api-key ...): the log gets a redacted command line.
                _logger.Info("Started omp: " + options.ExecutablePath + " " + WindowsCommandLine.Join(RedactSecrets(options.Arguments)) + " (pid " + wrapper.Id + ")");
                return wrapper;
            }
            catch
            {
                wrapper.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Copy of <paramref name="arguments"/> for logging: the value of any <c>--flag</c> whose name mentions a key, token, secret
        /// or password (<c>--api-key X</c> or <c>--api-key=X</c>) is replaced by <c>***</c>.
        /// </summary>
        internal static List<string> RedactSecrets(IList<string> arguments)
        {
            var shown = new List<string>(arguments.Count);
            for (var i = 0; i < arguments.Count; i++)
            {
                var argument = arguments[i] ?? string.Empty;
                var equals = argument.IndexOf('=');
                var name = equals > 0 ? argument.Substring(0, equals) : argument;
                if (!name.StartsWith("-", StringComparison.Ordinal) || !IsSecretName(name))
                {
                    shown.Add(argument);
                    continue;
                }

                if (equals > 0)
                {
                    shown.Add(name + "=***");
                    continue;
                }

                shown.Add(argument);
                if (i + 1 < arguments.Count)
                {
                    shown.Add("***");
                    i++;
                }
            }

            return shown;
        }

        private static bool IsSecretName(string flag)
        {
            foreach (var word in new[] { "key", "token", "secret", "password", "passwd", "credential", "auth" })
            {
                if (flag.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Adds the folders <paramref name="executablePath"/> may need to the child's PATH (<see cref="OmpExecutableResolver.ChildPath"/>).</summary>
        internal static void CompletePath(ProcessStartInfo startInfo, string executablePath) =>
            startInfo.EnvironmentVariables["PATH"] = new OmpExecutableResolver().ChildPath(startInfo.EnvironmentVariables["PATH"], executablePath);

        /// <summary>Ends a process and everything it started, for a process that is in no job object.</summary>
        internal static void KillTree(int processId)
        {
            if (processId <= 0 || Environment.OSVersion.Platform != PlatformID.Win32NT)
            {
                return;
            }

            var taskkillPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "taskkill.exe");
            // Its output is not redirected: a large tree would fill an unread pipe and block taskkill before it is done.
            var startInfo = new ProcessStartInfo(File.Exists(taskkillPath) ? taskkillPath : "taskkill", "/PID " + processId + " /T /F")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using (var taskkill = Process.Start(startInfo))
            {
                taskkill?.WaitForExit(5000);
            }
        }

        /// <summary>Resolves the file name and argument string for a launch (batch files go through cmd.exe).</summary>
        internal static void BuildCommand(OmpLaunchOptions options, out string fileName, out string arguments)
        {
            if (WindowsCommandLine.IsBatchFile(options.ExecutablePath))
            {
                var comSpec = Environment.GetEnvironmentVariable("ComSpec");
                fileName = string.IsNullOrWhiteSpace(comSpec) ? "cmd.exe" : comSpec;
                arguments = WindowsCommandLine.BuildCmdArguments(options.ExecutablePath, options.Arguments);
                return;
            }

            fileName = options.ExecutablePath;
            arguments = WindowsCommandLine.Join(options.Arguments);
        }

        private sealed class SystemOmpProcess : IOmpProcess
        {
            private readonly WindowsJobObject? _job;
            private readonly IPompLogger _logger;
            private ChildProcess? _child;
            private OutputPipe? _output;
            private OutputPipe? _errors;
            private int _disposed;
            private int _killed;
            private bool _jobAssigned;

            public SystemOmpProcess(WindowsJobObject? job, IPompLogger logger)
            {
                _job = job;
                _logger = logger;
            }

            public int Id { get; private set; }

            public Stream StandardInput => _child?.Input ?? throw new InvalidOperationException("The process was not started.");

            public Stream StandardOutput => _output ?? throw new InvalidOperationException("The process was not started.");

            public Stream StandardError => _errors ?? throw new InvalidOperationException("The process was not started.");

            public bool HasExited
            {
                get
                {
                    try
                    {
                        return _child?.Process.HasExited ?? true;
                    }
                    catch (InvalidOperationException)
                    {
                        return true;
                    }
                }
            }

            public int? ExitCode
            {
                get
                {
                    try
                    {
                        return _child != null && _child.Process.HasExited ? _child.Process.ExitCode : (int?)null;
                    }
                    catch (InvalidOperationException)
                    {
                        return null;
                    }
                }
            }

            public event EventHandler? Exited;

            /// <summary>Starts the process, records the id, takes the output pipes and ties the process to the job.</summary>
            public void Start(ProcessStartInfo startInfo)
            {
                _child = ChildProcessStart.Start(startInfo, OnProcessExited);
                Id = _child.Process.Id;
                _output = new OutputPipe(_child.Output, "omp stdout " + Id);
                _errors = new OutputPipe(_child.Error, "omp stderr " + Id);
                if (_job != null)
                {
                    _jobAssigned = _job.TryAssign(_child.Process, out var error);
                    if (!_jobAssigned)
                    {
                        _logger.Warn("Could not add omp (pid " + Id + ") to the kill-on-close job object (error " + error + "); it may outlive Visual Studio if VS crashes.");
                    }
                }
            }

            public void Kill()
            {
                if (Interlocked.Exchange(ref _killed, 1) == 1 || HasExited)
                {
                    return;
                }

                var terminated = false;
                try
                {
                    // TerminateJobObject kills omp and every process it started.
                    terminated = _jobAssigned && _job != null && _job.Terminate();
                }
                catch (Exception ex)
                {
                    _logger.Debug("TerminateJobObject failed: " + ex.Message);
                }

                if (terminated)
                {
                    return;
                }

                // No job (unsupported platform, assignment failed): kill the tree the slow way.
                try
                {
                    KillTree(Id);
                }
                catch (Exception ex)
                {
                    _logger.Debug("taskkill failed: " + ex.Message);
                }

                try
                {
                    var process = _child!.Process;
                    if (!process.HasExited)
                    {
                        process.Kill();
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is Win32Exception)
                {
                    // Already exited.
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 1)
                {
                    return;
                }

                try
                {
                    Kill();
                }
                catch
                {
                    // Best effort.
                }

                if (_child != null)
                {
                    _child.Process.Exited -= OnProcessExited;
                }

                try
                {
                    _job?.Dispose();
                }
                catch
                {
                    // Best effort.
                }

                // The output pipes close their streams themselves: a thread of theirs may still wait in a read.
                _output?.Dispose();
                _errors?.Dispose();
                try
                {
                    _child?.Input.Dispose();
                    _child?.Process.Dispose();
                }
                catch
                {
                    // Best effort.
                }
            }

            private void OnProcessExited(object? sender, EventArgs e)
            {
                try
                {
                    Exited?.Invoke(this, EventArgs.Empty);
                }
                catch (Exception ex)
                {
                    _logger.Warn("Exited handler failed: " + ex.Message);
                }
            }
        }

        /// <summary>
        /// The host's end of a child's stdout or stderr, for one reader. These pipes are opened without overlapped I/O:
        /// a pending <c>ReadAsync</c> on them holds a thread-pool thread until the child writes again. Two per running engine use up the
        /// pool after a few conversations, and everything else in the host then waits until .NET adds threads, for seconds while the CPU
        /// is busy. Here a background thread of the pipe's own does that waiting.
        /// </summary>
        private sealed class OutputPipe : Stream
        {
            private readonly Stream _pipe;
            private readonly string _name;
            private readonly object _gate = new object();
            private TaskCompletionSource<int>? _pending;
            private byte[] _buffer = Array.Empty<byte>();
            private int _offset;
            private int _count;
            private bool _pumping;
            private bool _closed;

            public OutputPipe(Stream pipe, string name)
            {
                _pipe = pipe;
                _name = name;
            }

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            /// <summary>As with the pipe itself, a read that waits already is not cancelled: it ends with the child.</summary>
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return Task.FromCanceled<int>(cancellationToken);
                }

                var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_gate)
                {
                    if (_closed)
                    {
                        throw new ObjectDisposedException(_name);
                    }

                    if (_pending != null)
                    {
                        throw new InvalidOperationException("Another read of " + _name + " is pending.");
                    }

                    _pending = pending;
                    _buffer = buffer;
                    _offset = offset;
                    _count = count;
                    if (_pumping)
                    {
                        Monitor.Pulse(_gate);
                    }
                    else
                    {
                        _pumping = true;
                        new Thread(Pump) { IsBackground = true, Name = _name }.Start();
                    }
                }

                return pending.Task;
            }

            public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                lock (_gate)
                {
                    if (_closed)
                    {
                        return;
                    }

                    _closed = true;
                    if (_pumping)
                    {
                        // The thread closes the pipe: at once, or when the read it waits in ends with the child.
                        Monitor.Pulse(_gate);
                        return;
                    }
                }

                _pipe.Dispose();
            }

            private void Pump()
            {
                while (true)
                {
                    TaskCompletionSource<int> pending;
                    lock (_gate)
                    {
                        while (_pending == null && !_closed)
                        {
                            Monitor.Wait(_gate);
                        }

                        if (_pending == null)
                        {
                            break;
                        }

                        pending = _pending;
                    }

                    var read = 0;
                    Exception? error = null;
                    try
                    {
                        read = _pipe.Read(_buffer, _offset, _count);
                    }
                    catch (Exception ex)
                    {
                        error = ex;
                    }

                    // Before the reader continues: it asks for the next bytes from there.
                    lock (_gate)
                    {
                        _pending = null;
                    }

                    if (error == null)
                    {
                        pending.SetResult(read);
                    }
                    else
                    {
                        pending.SetException(error);
                    }
                }

                _pipe.Dispose();
            }
        }
    }
}
