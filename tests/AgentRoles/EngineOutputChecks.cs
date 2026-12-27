using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Pomp.Bridge;

// dotnet run --project tests/AgentRoles -- --engine-output. Real child processes, started by the launcher that starts the engines.
internal static class EngineOutputChecks
{
    internal static void Run()
    {
        ThreadPool.GetMinThreads(out var ready, out _);
        ThreadPool.GetMaxThreads(out var most, out _);
        ThreadPool.GetAvailableThreads(out var free, out _);
        var children = new List<IOmpProcess>();
        try
        {
            // sort.exe writes nothing until its input ends, like the engine of a conversation that waits for its user.
            var launch = new OmpLaunchOptions { ExecutablePath = Path.Combine(Environment.SystemDirectory, "sort.exe") };
            var output = new List<(byte[] Buffer, Task<int> Read)>();
            for (var i = 0; i <= Math.Max(ready, most - free); i++)
            {
                var child = new SystemOmpProcessLauncher().Start(launch);
                children.Add(child);
                foreach (var stream in new[] { child.StandardOutput, child.StandardError })
                {
                    var buffer = new byte[256];
                    output.Add((buffer, stream.ReadAsync(buffer, 0, buffer.Length)));
                }
            }

            var clock = Stopwatch.StartNew();
            using (var ran = new ManualResetEventSlim())
            {
                ThreadPool.QueueUserWorkItem(_ => ran.Set());
                if (!ran.Wait(2000))
                    throw new InvalidOperationException($"{children.Count} idle engines keep the host's other work waiting ({ready} pool threads).");
            }
            var waited = clock.ElapsedMilliseconds;

            // The pending reads still deliver what the child writes, then its end.
            var first = children[0];
            Sorts(first, output[0].Buffer, output[0].Read);

            // Ending an engine ends the reads that wait for it.
            foreach (var child in children) child.Kill();
            if (output.Skip(1).Any(pending => Finish(pending.Read) != 0)) throw new InvalidOperationException("An ended child still had output.");
            foreach (var child in children) child.Dispose();
            try
            {
                Finish(first.StandardOutput.ReadAsync(new byte[1], 0, 1));
                throw new InvalidOperationException("A closed child can still be read.");
            }
            catch (ObjectDisposedException) { }
            Console.WriteLine($"PASS: {children.Count} idle engines leave the host's thread pool free ({waited} ms), and their output, end and disposal still arrive.");
        }
        finally { foreach (var child in children) child.Dispose(); }
        ConsoleEncodings();
        ChildBasics();
    }

    /// <summary>
    /// Whatever the console's input encoding (UTF-8 with <c>chcp 65001</c>, or none on a Windows set to UTF-8), an engine reads exactly
    /// the bytes the host writes, engines started at the same time do not hold each other's input open, and the host's console state is
    /// not touched even for the moment of a start.
    /// </summary>
    private static void ConsoleEncodings()
    {
        // The field, not the setter: that would also change the code page of the console these checks run in.
        var field = typeof(Console).GetField("_inputEncoding", BindingFlags.NonPublic | BindingFlags.Static)!;
        var before = Console.InputEncoding;
        // Copies stdin to stdout byte by byte.
        var echo = new OmpLaunchOptions { ExecutablePath = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe") };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", "[Console]::OpenStandardInput().CopyTo([Console]::OpenStandardOutput())" })
            echo.Arguments.Add(argument);
        var input = new UTF8Encoding(false).GetBytes("{\"id\":\"1\",\"text\":\"\uD55C\"}\n");
        try
        {
            foreach (var encoding in new[] { Encoding.UTF8, Encoding.Unicode, Encoding.UTF32 })
            {
                field.SetValue(null, encoding);
                var children = new IOmpProcess[4];
                var changed = false;
                var stop = false;
                var watcher = new Thread(() =>
                {
                    while (!Volatile.Read(ref stop))
                        if (!ReferenceEquals(field.GetValue(null), encoding)) changed = true;
                });
                watcher.Start();
                try
                {
                    try { Task.WaitAll(Enumerable.Range(0, children.Length).Select(i => Task.Run(() => { children[i] = new SystemOmpProcessLauncher().Start(echo); })).ToArray()); }
                    finally
                    {
                        Volatile.Write(ref stop, true);
                        watcher.Join();
                    }
                    if (changed || !ReferenceEquals(field.GetValue(null), encoding))
                        throw new InvalidOperationException("Starting an engine changed the host's console encoding.");

                    // One after the other while the rest still run: a child holding another's pipe would keep its input open.
                    foreach (var child in children)
                    {
                        child.StandardInput.Write(input, 0, input.Length);
                        child.StandardInput.Dispose();
                        var received = ReadToEnd(child);
                        if (!received.SequenceEqual(input))
                            throw new InvalidOperationException($"With {encoding.WebName} the engine read {BitConverter.ToString(received)}.");
                    }
                }
                finally { foreach (var child in children) child?.Dispose(); }
            }
        }
        finally { field.SetValue(null, before); }
        Console.WriteLine("PASS: engines started together read only what the host writes, and the console's encoding stays as it is.");
    }

    /// <summary>Arguments, environment, working directory, exit code, the exit notice and a failed start.</summary>
    private static void ChildBasics()
    {
        var command = new OmpLaunchOptions { ExecutablePath = Path.Combine(Environment.SystemDirectory, "cmd.exe"), WorkingDirectory = Environment.SystemDirectory };
        foreach (var argument in new[] { "/d", "/c", "echo %POMP_CHECK%& cd& exit 7" }) command.Arguments.Add(argument);
        command.Environment["POMP_CHECK"] = "given";
        using (var child = new SystemOmpProcessLauncher().Start(command))
        {
            var text = Encoding.ASCII.GetString(ReadToEnd(child));
            if (!text.Equals("given\r\n" + Environment.SystemDirectory + "\r\n", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The child ran with '" + text + "'.");
            if (!SpinWait.SpinUntil(() => child.HasExited, 30000) || child.ExitCode != 7)
                throw new InvalidOperationException("The child's exit code arrived as " + child.ExitCode + ".");
        }

        using (var exited = new ManualResetEventSlim())
        using (var child = new SystemOmpProcessLauncher().Start(new OmpLaunchOptions { ExecutablePath = Path.Combine(Environment.SystemDirectory, "sort.exe") }))
        {
            child.Exited += (_, _) => exited.Set();
            child.StandardInput.Dispose();
            if (!exited.Wait(30000)) throw new TimeoutException("The end of a child was not reported.");
        }

        try
        {
            new SystemOmpProcessLauncher().Start(new OmpLaunchOptions { ExecutablePath = Path.Combine(Environment.SystemDirectory, "no-such-engine.exe") }).Dispose();
            throw new InvalidOperationException("A missing executable started.");
        }
        catch (System.ComponentModel.Win32Exception) { }
        Console.WriteLine("PASS: a child gets its arguments, environment and folder, and its end, exit code and a failed start are reported.");
    }

    private static byte[] ReadToEnd(IOmpProcess child)
    {
        var all = new MemoryStream();
        var buffer = new byte[256];
        for (var read = child.StandardOutput.ReadAsync(buffer, 0, buffer.Length); Finish(read) is var count && count > 0; read = child.StandardOutput.ReadAsync(buffer, 0, buffer.Length))
            all.Write(buffer, 0, count);
        return all.ToArray();
    }

    private static void Sorts(IOmpProcess sort, byte[] buffer, Task<int> read)
    {
        var input = Encoding.ASCII.GetBytes("b\r\na\r\n");
        sort.StandardInput.Write(input, 0, input.Length);
        sort.StandardInput.Dispose();
        var text = new StringBuilder();
        for (; Finish(read) is var count && count > 0; read = sort.StandardOutput.ReadAsync(buffer, 0, buffer.Length))
            text.Append(Encoding.ASCII.GetString(buffer, 0, count));
        if (text.ToString() != "a\r\nb\r\n") throw new InvalidOperationException("The child's output arrived as '" + text + "'.");
    }

    private static int Finish(Task<int> read)
    {
        if (!read.Wait(30000)) throw new TimeoutException("A read of a child's output did not finish.");
        return read.Result;
    }
}
