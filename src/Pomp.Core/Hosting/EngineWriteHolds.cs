using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Pomp.Hosting
{
    /// <summary>
    /// The files omp's own tools are about to change (extensions/stop-guard.ts). omp does not look for a stop again between reading a
    /// file and writing or deleting it, and the installed omp is not POMP's to change. So a stop first locks the files of the running
    /// calls here, for as long as omp needs to end them: Windows then refuses the write, and each file stays complete.
    /// </summary>
    internal sealed class EngineWriteHolds : IDisposable
    {
        private sealed class Hold
        {
            internal Hold(string agent, bool reply, IReadOnlyList<string> paths) { Agent = agent; Reply = reply; Paths = paths; }
            internal readonly string Agent;
            /// <summary>The current reply owns this call until its worker continues independently.</summary>
            internal bool Reply;
            internal readonly IReadOnlyList<string> Paths;
        }

        private sealed class Stop : IDisposable
        {
            private readonly EngineWriteHolds _owner;
            private readonly object? _engine;
            private readonly string? _agent;
            private readonly List<FileStream> _locks = new List<FileStream>();
            // Under _locks: files may still be getting locked on another thread when the stop ends.
            private bool _ended;

            internal Stop(EngineWriteHolds owner, object? engine, string? agent) { _owner = owner; _engine = engine; _agent = agent; }

            /// <summary>Whether it ends the calls of this agent of the current engine.</summary>
            internal bool Covers(string agent, bool reply) => ReferenceEquals(_engine, _owner._engine) && (_agent == null ? reply : _agent == agent);

            internal void Lock(string path)
            {
                lock (_locks) if (_ended) return;
                try
                {
                    // Fails when the tool, or another program, has the file open for writing: that write is no longer ahead of the stop.
                    if (File.Exists(path)) { Keep(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1)); return; }
                    if (Directory.Exists(path)) return;
                    // A file to be created: something else holds its name, or that of the first folder it lacks, and goes with the lock.
                    while (Path.GetDirectoryName(path) is { Length: > 0 } parent && !Directory.Exists(parent)) path = parent;
                    Keep(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose));
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException) { }
            }

            private void Keep(FileStream file)
            {
                lock (_locks) if (!_ended) { _locks.Add(file); return; }
                file.Dispose();
            }

            public void Dispose()
            {
                lock (_owner._gate) _owner._stops.Remove(this);
                lock (_locks)
                {
                    if (_ended) return;
                    _ended = true;
                }
                foreach (var file in _locks) file.Dispose();
            }
        }

        private readonly object _gate = new object();
        private readonly Dictionary<string, Hold> _holds = new Dictionary<string, Hold>(StringComparer.Ordinal);
        private readonly List<Stop> _stops = new List<Stop>();
        private object? _engine;
        private bool _disposed;

        /// <summary>Called before a tool may start. False: its agent is being stopped, the tool must not run.</summary>
        internal bool TryAdd(object engine, string id, string agent, bool reply, IReadOnlyList<string> paths)
        {
            lock (_gate)
            {
                if (_disposed) return false;
                // The calls of an engine that ended never report back.
                if (!ReferenceEquals(_engine, engine)) { _holds.Clear(); _engine = engine; }
                if (_stops.Any(stop => stop.Covers(agent, reply))) return false;
                _holds[id] = new Hold(agent, reply, paths);
                return true;
            }
        }

        internal void Detach(string id)
        {
            lock (_gate) if (_holds.TryGetValue(id, out var hold)) hold.Reply = false;
        }

        internal void Remove(string id)
        {
            lock (_gate) _holds.Remove(id);
        }

        private Stop Register(object? engine, string? agent, out string[] paths)
        {
            var stop = new Stop(this, engine, agent);
            lock (_gate)
            {
                _stops.Add(stop);
                paths = _holds.Values.Where(hold => stop.Covers(hold.Agent, hold.Reply)).SelectMany(hold => hold.Paths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }
            return stop;
        }

        private static IDisposable LockFiles(Stop stop, string[] paths)
        {
            foreach (var path in paths) stop.Lock(path);
            return stop;
        }

        internal IDisposable Begin(object? engine, string? agent = null)
        {
            var stop = Register(engine, agent, out var paths);
            return LockFiles(stop, paths);
        }

        /// <summary>Reject new tools immediately. Start locking existing targets off the UI thread, ahead of the command queue.</summary>
        internal Task<IDisposable> BeginQueued(object? engine)
        {
            var stop = Register(engine, null, out var paths);
            return paths.Length == 0 ? Task.FromResult<IDisposable>(stop) : Task.Run(() => LockFiles(stop, paths));
        }

        /// <summary>The conversation ends: refuses every further call and lets go of all files, also those of a stop still under way.</summary>
        public void Dispose()
        {
            Stop[] stops;
            lock (_gate)
            {
                _disposed = true;
                _holds.Clear();
                stops = _stops.ToArray();
            }
            foreach (var stop in stops) stop.Dispose();
        }
    }
}
