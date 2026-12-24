using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
            var input = Encoding.ASCII.GetBytes("b\r\na\r\n");
            first.StandardInput.Write(input, 0, input.Length);
            first.StandardInput.Dispose();
            var text = new StringBuilder();
            for (var (buffer, read) = output[0]; Finish(read) is var count && count > 0; read = first.StandardOutput.ReadAsync(buffer, 0, buffer.Length))
                text.Append(Encoding.ASCII.GetString(buffer, 0, count));
            if (text.ToString() != "a\r\nb\r\n") throw new InvalidOperationException("The child's output arrived as '" + text + "'.");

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
    }

    private static int Finish(Task<int> read)
    {
        if (!read.Wait(30000)) throw new TimeoutException("A read of a child's output did not finish.");
        return read.Result;
    }
}
