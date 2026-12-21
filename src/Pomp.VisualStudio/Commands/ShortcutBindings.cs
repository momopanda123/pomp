using System;
using System.Collections.Generic;
using System.Linq;

namespace Pomp.VisualStudio.Commands
{
    /// <summary>Replace only the binding installed by POMP. All other entries belong to Environment › Keyboard.</summary>
    internal readonly struct ShortcutBindings
    {
        // A plain value is our last installed binding (empty for disabled). A prefixed value records the option
        // without claiming a key: a VS override, including removing a key, must survive restarts and unrelated applies.
        private const char Unowned = '!';
        internal string State { get; }
        internal object[]? Replacement { get; }
        internal bool AssignsKey => Replacement != null && State.Length > 0 && State[0] != Unowned;

        internal int OwnedIndex { get; }

        private ShortcutBindings(string state, object[]? replacement = null, int ownedIndex = -1)
        {
            State = state;
            Replacement = replacement;
            OwnedIndex = ownedIndex;
        }

        // Environment > Keyboard relocalizes bindings when VS changes language. Translate
        // persisted ownership (including an explicit removal), never a user's live bindings.
        internal static string? Localize(string? state, string scope)
        {
            if (string.IsNullOrEmpty(state)) return state;
            var start = state![0] == Unowned ? 1 : 0;
            var separator = state.IndexOf("::", start, StringComparison.Ordinal);
            if (separator <= start) return state;
            var old = state.Substring(start, separator - start);
            if (old == scope) return state;
            if ((old is "Global" or "전역" && scope is "Global" or "전역") ||
                (old is "Text Editor" or "텍스트 편집기" && scope is "Text Editor" or "텍스트 편집기"))
                return (start == 0 ? string.Empty : "!") + scope + state.Substring(separator);
            return state;
        }

        internal static ShortcutBindings Plan(object[] current, string? previous, string? wanted)
        {
            wanted ??= string.Empty;
            var exists = IndexOf(current, wanted) >= 0;
            if (previous == null && current.Length > 0)
            {
                // Upgrade from a version without ownership records: only the configured shortcut can be ours.
                return new ShortcutBindings(exists || wanted.Length == 0 ? wanted : Unowned + wanted);
            }
            if (previous != null && previous.Length > 0 && previous[0] == Unowned &&
                previous.Length == wanted.Length + 1 && string.CompareOrdinal(previous, 1, wanted, 0, wanted.Length) == 0)
                return new ShortcutBindings(previous);
            if (previous == wanted)
                return new ShortcutBindings(exists || wanted.Length == 0 ? wanted : Unowned + wanted);

            var old = IndexOf(current, previous);
            if (wanted.Length == 0 || exists)
            {
                // Changing the option to a secondary VS shortcut must not turn it into a removable POMP shortcut.
                var state = exists ? Unowned + wanted : wanted;
                if (old < 0) return new ShortcutBindings(state);
                return new ShortcutBindings(state, Without(current, old));
            }

            var next = new object[old < 0 ? current.Length + 1 : current.Length];
            Array.Copy(current, next, current.Length);
            next[old < 0 ? current.Length : old] = wanted;
            return new ShortcutBindings(wanted, next, old);
        }

        internal static object[] Without(object[] current, int index)
        {
            var remaining = new object[current.Length - 1];
            Array.Copy(current, remaining, index);
            Array.Copy(current, index + 1, remaining, index, remaining.Length - index);
            return remaining;
        }

        private static int IndexOf(object[] current, string? binding)
        {
            if (!string.IsNullOrEmpty(binding))
                for (var i = 0; i < current.Length; i++)
                    if (string.Equals(current[i] as string, binding, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }
    }

    /// <summary>POMP uses Global and Text Editor. They overlap each other; global keys also overlap other VS scopes.</summary>
    internal sealed class ShortcutConflicts
    {
        private readonly string global, editor;
        private readonly Dictionary<string, bool> requested = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private readonly List<Move> moves = new List<Move>();
        internal HashSet<string> Blocked { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal ShortcutConflicts(string global, string editor)
        {
            this.global = global + "::";
            this.editor = editor + "::";
        }

        private static string Key(string binding) => binding.Substring(binding.IndexOf("::", StringComparison.Ordinal) + 2);

        internal string Request(string binding)
        {
            var key = Key(binding);
            if (requested.ContainsKey(key)) Blocked.Add(key);
            else requested.Add(key, binding.StartsWith(global, StringComparison.OrdinalIgnoreCase));
            return key;
        }

        private sealed class Move
        {
            internal Move(int id, string key, object[] current, ShortcutBindings plan)
            {
                Id = id;
                Wanted = key;
                Current = current;
                Plan = plan;
                if (plan.OwnedIndex >= 0) Releasing = Key((string)current[plan.OwnedIndex]);
            }

            internal readonly int Id;
            internal readonly string Wanted;
            internal readonly string? Releasing;
            internal readonly object[] Current;
            internal readonly ShortcutBindings Plan;
            internal bool Holds(string key) => string.Equals(key, Releasing, StringComparison.OrdinalIgnoreCase);
        }

        internal void Stage(int id, object[] current, ShortcutBindings plan) =>
            moves.Add(new Move(id, Request(plan.State), current, plan));

        // The shell scan handles other commands. Re-read staged commands together after its
        // final yield. Only the single owned entry being replaced may vacate a key.
        internal void Apply(Func<int, object[]> read, Func<int, object[], bool> write, Action<int, string> save)
        {
            foreach (var move in moves)
            {
                var now = read(move.Id);
                var unchanged = move.Current.SequenceEqual(now);
                if (!unchanged) Blocked.Add(move.Wanted);
                for (var i = 0; i < now.Length; i++)
                    if ((!unchanged || i != move.Plan.OwnedIndex) && now[i] is string binding) Observe(binding);
            }

            while (moves.Count != 0)
            {
                // Resolve chains from their free end. A refused or conflicting owner keeps
                // its key, so the requester must not take it on the following iteration.
                var index = moves.FindIndex(m => Blocked.Contains(m.Wanted) || !moves.Exists(owner => owner.Holds(m.Wanted)));
                if (index < 0)
                {
                    Exchange(write, save);
                    continue;
                }
                var move = moves[index];
                moves.RemoveAt(index);
                if (!Blocked.Contains(move.Wanted) && write(move.Id, move.Plan.Replacement!))
                    save(move.Id, move.Plan.State);
                else if (move.Releasing != null) Observe((string)move.Current[move.Plan.OwnedIndex]);
            }
        }

        private void Exchange(Func<int, object[], bool> write, Action<int, string> save)
        {
            // Every remaining request is unique and has an owner in the set; these are
            // disjoint cycles. Clear only this cycle's owned keys before assigning them.
            var cycle = new List<(Move Move, object[] Remaining)>();
            var first = moves[0];
            var current = first;
            do
            {
                moves.Remove(current);
                cycle.Add((current, ShortcutBindings.Without(current.Current, current.Plan.OwnedIndex)));
                if (first.Holds(current.Wanted)) break;
                current = moves.Find(owner => owner.Holds(current.Wanted))!;
            } while (true);

            var released = 0;
            while (released < cycle.Count && write(cycle[released].Move.Id, cycle[released].Remaining)) released++;
            var assigned = 0;
            if (released == cycle.Count)
                while (assigned < cycle.Count && write(cycle[assigned].Move.Id, cycle[assigned].Move.Plan.Replacement!)) assigned++;
            if (assigned == cycle.Count)
            {
                foreach (var item in cycle) save(item.Move.Id, item.Move.Plan.State);
                return;
            }

            // A rejected binding must not strand the rest of an exchange without their keys.
            for (var i = 0; i < assigned; i++) write(cycle[i].Move.Id, cycle[i].Remaining);
            for (var i = 0; i < released; i++) write(cycle[i].Move.Id, cycle[i].Move.Current);
        }

        internal void Observe(string binding)
        {
            var separator = binding.IndexOf("::", StringComparison.Ordinal);
            if (separator < 1) return;
            var start = separator + 2;
            // A single-stroke shortcut also steals the prefix of a two-stroke chord.
            var comma = binding.IndexOf(',', start);
            var length = (comma < 0 ? binding.Length : comma) - start;
            foreach (var pair in requested)
            {
                if (pair.Key.Length != length || string.Compare(binding, start, pair.Key, 0, length, StringComparison.OrdinalIgnoreCase) != 0) continue;
                if (pair.Value || binding.StartsWith(global, StringComparison.OrdinalIgnoreCase) || binding.StartsWith(editor, StringComparison.OrdinalIgnoreCase))
                    Blocked.Add(pair.Key);
                return;
            }
        }
    }
}
