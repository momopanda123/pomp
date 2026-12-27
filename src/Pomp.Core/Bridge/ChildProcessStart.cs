using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Pomp.Bridge
{
    /// <summary>
    /// Starts a child with redirected stdio whose stdin holds only what the host writes. <see cref="Process"/> on .NET Framework opens
    /// that pipe with <see cref="Console.InputEncoding"/> and writes its preamble at once: with UTF-8 (<c>chcp 65001</c>, or Windows set
    /// to UTF-8 for every program) the child would read a byte order mark before the first command, and <see cref="ProcessStartInfo"/>
    /// has no encoding for stdin there. So the pipes are created here, and nothing of the host's console is read or changed.
    /// </summary>
    internal static class ChildProcessStart
    {
        private const uint CreateSuspended = 0x00000004;
        private const uint CreateUnicodeEnvironment = 0x00000400;
        private const uint ExtendedStartupInfoPresent = 0x00080000;
        private const uint CreateNoWindow = 0x08000000;
        private const int UseStdHandles = 0x00000100;
        private static readonly IntPtr HandleListAttribute = new IntPtr(0x00020002);

        /// <summary>
        /// The lock <see cref="Process.Start()"/> holds while the handles it passes on are inheritable. Holding it too keeps a process
        /// that another part of the host starts meanwhile from inheriting a child's pipes, which would delay their end of input.
        /// </summary>
        private static readonly object Gate =
            typeof(Process).GetField("s_CreateProcessLock", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) ?? new object();

        /// <summary>
        /// Uses the file name, arguments, working directory, environment and window setting of <paramref name="startInfo"/>;
        /// all three standard streams are always pipes. <paramref name="exited"/> is subscribed before the child runs.
        /// </summary>
        /// <exception cref="Win32Exception">The child could not be started.</exception>
        internal static ChildProcess Start(ProcessStartInfo startInfo, EventHandler exited)
        {
            SafeFileHandle? input = null, output = null, error = null;
            FileStream? inputStream = null, outputStream = null, errorStream = null;
            Process? process = null;
            var native = new ProcessInformation();
            try
            {
                lock (Gate)
                {
                    SafeFileHandle? childInput = null, childOutput = null, childError = null;
                    try
                    {
                        CreateStdPipe(out childInput, out input, childReads: true);
                        CreateStdPipe(out output, out childOutput, childReads: false);
                        CreateStdPipe(out error, out childError, childReads: false);
                        native = CreateSuspendedProcess(startInfo, childInput, childOutput, childError);
                    }
                    finally
                    {
                        childInput?.Dispose();
                        childOutput?.Dispose();
                        childError?.Dispose();
                    }
                }

                inputStream = new FileStream(input!, FileAccess.Write, 4096, isAsync: false);
                outputStream = new FileStream(output!, FileAccess.Read, 4096, isAsync: false);
                errorStream = new FileStream(error!, FileAccess.Read, 4096, isAsync: false);
                // Looked up while it cannot have ended yet; the handle then keeps its exit code available.
                process = Process.GetProcessById((int)native.ProcessId);
                _ = process.Handle;
                process.Exited += exited;
                process.EnableRaisingEvents = true;
                if (ResumeThread(native.Thread) == uint.MaxValue)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                return new ChildProcess(process, inputStream, outputStream, errorStream);
            }
            catch
            {
                if (native.Process != IntPtr.Zero)
                {
                    TerminateProcess(native.Process, 1);
                }

                process?.Dispose();
                inputStream?.Dispose();
                outputStream?.Dispose();
                errorStream?.Dispose();
                input?.Dispose();
                output?.Dispose();
                error?.Dispose();
                throw;
            }
            finally
            {
                if (native.Thread != IntPtr.Zero) CloseHandle(native.Thread);
                if (native.Process != IntPtr.Zero) CloseHandle(native.Process);
            }
        }

        /// <summary>A pipe of which only the child's end can be inherited.</summary>
        private static void CreateStdPipe(out SafeFileHandle read, out SafeFileHandle write, bool childReads)
        {
            if (!CreatePipe(out read, out write, IntPtr.Zero, 0) || !SetHandleInformation(childReads ? read : write, 1, 1))
            {
                var code = Marshal.GetLastWin32Error();
                read.Dispose();
                write.Dispose();
                throw new Win32Exception(code);
            }
        }

        private static ProcessInformation CreateSuspendedProcess(ProcessStartInfo startInfo, SafeFileHandle input, SafeFileHandle output, SafeFileHandle error)
        {
            // Quoted and searched for as Process.Start does it.
            var fileName = startInfo.FileName.Trim();
            var quoted = fileName.StartsWith("\"", StringComparison.Ordinal) && fileName.EndsWith("\"", StringComparison.Ordinal);
            var command = new StringBuilder(quoted ? fileName : "\"" + fileName + "\"");
            if (!string.IsNullOrEmpty(startInfo.Arguments))
            {
                command.Append(' ').Append(startInfo.Arguments);
            }

            var variables = string.Join("\0", startInfo.Environment
                .Where(pair => pair.Value != null)
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => pair.Key + "=" + pair.Value)) + "\0\0";

            var attributes = IntPtr.Zero;
            var handles = IntPtr.Zero;
            var environment = IntPtr.Zero;
            var listInitialized = false;
            try
            {
                var size = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
                attributes = Marshal.AllocHGlobal(size);
                if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                listInitialized = true;
                // The child inherits its three standard handles and nothing else of the host.
                handles = Marshal.AllocHGlobal(IntPtr.Size * 3);
                Marshal.WriteIntPtr(handles, 0, input.DangerousGetHandle());
                Marshal.WriteIntPtr(handles, IntPtr.Size, output.DangerousGetHandle());
                Marshal.WriteIntPtr(handles, IntPtr.Size * 2, error.DangerousGetHandle());
                if (!UpdateProcThreadAttribute(attributes, 0, HandleListAttribute, handles, new IntPtr(IntPtr.Size * 3), IntPtr.Zero, IntPtr.Zero))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                var startup = new StartupInformationEx
                {
                    Startup = new StartupInformation
                    {
                        Size = Marshal.SizeOf(typeof(StartupInformationEx)),
                        Flags = UseStdHandles,
                        Input = input.DangerousGetHandle(),
                        Output = output.DangerousGetHandle(),
                        Error = error.DangerousGetHandle(),
                    },
                    AttributeList = attributes,
                };
                environment = Marshal.StringToHGlobalUni(variables);
                var flags = CreateSuspended | CreateUnicodeEnvironment | ExtendedStartupInfoPresent | (startInfo.CreateNoWindow ? CreateNoWindow : 0);
                var directory = string.IsNullOrEmpty(startInfo.WorkingDirectory) ? null : startInfo.WorkingDirectory;
                if (!CreateProcess(null, command, IntPtr.Zero, IntPtr.Zero, true, flags, environment, directory, ref startup, out var native))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                return native;
            }
            finally
            {
                if (environment != IntPtr.Zero) Marshal.FreeHGlobal(environment);
                if (handles != IntPtr.Zero) Marshal.FreeHGlobal(handles);
                if (listInitialized) DeleteProcThreadAttributeList(attributes);
                if (attributes != IntPtr.Zero) Marshal.FreeHGlobal(attributes);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInformation
        {
            public int Size;
            public IntPtr Reserved;
            public IntPtr Desktop;
            public IntPtr Title;
            public int X;
            public int Y;
            public int XSize;
            public int YSize;
            public int XCountChars;
            public int YCountChars;
            public int FillAttribute;
            public int Flags;
            public short ShowWindow;
            public short ReservedSize;
            public IntPtr ReservedPointer;
            public IntPtr Input;
            public IntPtr Output;
            public IntPtr Error;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInformationEx
        {
            public StartupInformation Startup;
            public IntPtr AttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr Process;
            public IntPtr Thread;
            public uint ProcessId;
            public uint ThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreatePipe(out SafeFileHandle readPipe, out SafeFileHandle writePipe, IntPtr attributes, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetHandleInformation(SafeFileHandle handle, int mask, int flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previousValue, IntPtr returnSize);

        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(IntPtr list);

        [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcess(string? applicationName, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory,
            ref StartupInformationEx startupInformation, out ProcessInformation processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint ResumeThread(IntPtr thread);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateProcess(IntPtr process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
    }

    /// <summary>A started child and the host's ends of its standard streams, all of them synchronous pipes.</summary>
    internal sealed class ChildProcess : IDisposable
    {
        internal ChildProcess(Process process, Stream input, Stream output, Stream error)
        {
            Process = process;
            Input = input;
            Output = output;
            Error = error;
        }

        public Process Process { get; }

        public Stream Input { get; }

        public Stream Output { get; }

        public Stream Error { get; }

        /// <summary>Closes the pipes and the process handle. It does not end the child.</summary>
        public void Dispose()
        {
            try
            {
                Input.Dispose();
            }
            catch (IOException)
            {
                // Unflushed input of a child that is gone; the handle is closed nevertheless.
            }

            Output.Dispose();
            Error.Dispose();
            Process.Dispose();
        }
    }
}
