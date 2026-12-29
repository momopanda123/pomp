using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Pomp.Features
{
    /// <summary>
    /// The one mouse, keyboard and screen that several conversations of this PC can share (docs/architecture.md §8.5): one action at a time
    /// across all Visual Studios, a count of the inputs, so that a capture from before another input is known to be old, and which
    /// processes have a conversation that waits for the user.
    /// </summary>
    internal sealed class DesktopTurn
    {
        private static readonly ConcurrentDictionary<string, DesktopTurn> Turns = new ConcurrentDictionary<string, DesktopTurn>(StringComparer.Ordinal);

        // Shared memory: the input count (8 bytes), then per process its id (4), its waiting conversations (4) and its start (8).
        private const int Slots = 256;
        private const int SlotBytes = 16;

        private readonly Mutex _mutex;
        // The view does not keep the section's name alive: once this handle is finalized, the next process creates a section of its own.
        private readonly MemoryMappedFile _file;
        private readonly MemoryMappedViewAccessor _shared;
        private readonly HashSet<object> _waiting = new HashSet<object>();
        private readonly int _slot;

        private DesktopTurn(string name, int processId, long processStart)
        {
            _mutex = new Mutex(false, name);
            // Lives as long as a process that uses it: no capture and no question outlives its process either.
            _file = MemoryMappedFile.CreateOrOpen(name + ".Shared", sizeof(long) + Slots * SlotBytes);
            _shared = _file.CreateViewAccessor();
            // Not the turn itself: an action of another process may hold that for seconds.
            using (var table = new Mutex(false, name + ".Slots"))
            {
                try { table.WaitOne(); }
                catch (AbandonedMutexException) { /* Its owner ended; the table is ours. */ }
                try
                {
                    _slot = Enumerable.Range(0, Slots).Select(Slot).First(slot => !IsLive(slot));
                    _shared.Write(_slot + 4, 0);
                    _shared.Write(_slot + 8, processStart);
                    _shared.Write(_slot, processId);
                }
                finally { table.ReleaseMutex(); }
            }
        }

        /// <summary>The turn of the POMPs that keep their state in <paramref name="stateRoot"/>, one for this process.</summary>
        internal static DesktopTurn For(string stateRoot) => Turns.GetOrAdd(Name(stateRoot), name =>
        {
            using (var process = Process.GetCurrentProcess()) return new DesktopTurn(name, process.Id, ComputerOwnerLock.StartTicks(process.Id) ?? 0);
        });

        /// <summary>A further participant beside the one of this process, as another process has it.</summary>
        internal static DesktopTurn Join(string stateRoot, int processId, long processStart) => new DesktopTurn(Name(stateRoot), processId, processStart);

        private static string Name(string stateRoot)
        {
            using (var sha = SHA256.Create())
                return @"Local\Pomp.Desktop." + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(stateRoot.ToUpperInvariant())), 0, 16).Replace("-", "");
        }

        private static int Slot(int index) => sizeof(long) + index * SlotBytes;

        private bool IsLive(int slot)
        {
            var process = _shared.ReadInt32(slot);
            return process != 0 && ComputerOwnerLock.IsLive(process, _shared.ReadInt64(slot + 8));
        }

        /// <summary>The number of inputs so far; only inside <see cref="Run{T}"/>.</summary>
        internal long Inputs
        {
            get => _shared.ReadInt64(0);
            set => _shared.Write(0, value);
        }

        internal T Run<T>(Func<T> action, CancellationToken token)
        {
            try
            {
                if (WaitHandle.WaitAny(new[] { _mutex, token.WaitHandle }) != 0) throw new OperationCanceledException(token);
            }
            catch (AbandonedMutexException) { /* Its owner ended; the turn is ours. */ }
            try { return action(); }
            finally { _mutex.ReleaseMutex(); }
        }

        /// <summary>A conversation of this process waits for the user's answer, or no longer does.</summary>
        internal void SetWaiting(object conversation, bool waiting) => UpdateWaiting(conversation, () => waiting);

        /// <summary>
        /// As <see cref="SetWaiting"/>, with <paramref name="waiting"/> read under the lock: of two concurrent changes the later one always
        /// sees the current state, so an outdated "waits" is never left behind.
        /// </summary>
        internal void UpdateWaiting(object conversation, Func<bool> waiting)
        {
            lock (_waiting)
            {
                if (waiting() ? _waiting.Add(conversation) : _waiting.Remove(conversation)) _shared.Write(_slot + 4, _waiting.Count);
            }
        }

        /// <summary>
        /// Another conversation, in this or another Visual Studio, waits for the user: <paramref name="conversation"/> could give the
        /// answer with its mouse or keyboard.
        /// </summary>
        internal bool OtherIsWaiting(object conversation)
        {
            lock (_waiting) if (_waiting.Any(waiting => waiting != conversation)) return true;
            return Enumerable.Range(0, Slots).Select(Slot).Any(slot => slot != _slot && _shared.ReadInt32(slot + 4) != 0 && IsLive(slot));
        }
    }
}
