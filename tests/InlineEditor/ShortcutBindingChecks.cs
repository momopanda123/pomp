using System;
using System.Linq;
using Pomp.VisualStudio.Commands;

internal static class ShortcutBindingChecks
{
    internal static void Run()
    {
        const string original = "Text Editor::Alt+M", next = "Text Editor::Ctrl+Alt+M";
        const string custom = "Global::Ctrl+K, Ctrl+M", extra = "Text Editor::F8";
        var none = Array.Empty<object>();
        var manual = new object[] { custom, extra };

        // Both a pre-existing remap and a deliberately cleared binding survive a restart with the same POMP settings.
        var upgrade = ShortcutBindings.Plan(manual, null, original);
        Check(upgrade.Replacement == null && ShortcutBindings.Plan(none, upgrade.State, original).Replacement == null,
            "An upgrade must not put the default back over a custom mapping");
        var install = ShortcutBindings.Plan(none, null, original);
        Check(install.AssignsKey && install.Replacement!.SequenceEqual(new[] { original }), "A new install needs its default key");
        var cleared = ShortcutBindings.Plan(none, install.State, original);
        Check(cleared.Replacement == null && ShortcutBindings.Plan(none, cleared.State, original).Replacement == null,
            "An explicit removal in Environment > Keyboard was reversed");
        var remap = ShortcutBindings.Plan(manual, install.State, next);
        Check(remap.AssignsKey && remap.Replacement!.SequenceEqual(new[] { custom, extra, next }),
            "Changing a POMP option discarded an independently remapped VS shortcut");

        var legacy = new object[] { custom, original, extra };
        var tracked = ShortcutBindings.Plan(legacy, null, original);
        var change = ShortcutBindings.Plan(legacy, tracked.State, next);
        Check(change.AssignsKey && change.Replacement!.SequenceEqual(new[] { custom, next, extra }),
            "Changing the middle binding disturbed an additional shortcut or chord");
        var disable = ShortcutBindings.Plan(change.Replacement!, change.State, null);
        Check(!disable.AssignsKey && disable.Replacement!.SequenceEqual(manual), "Disabling a POMP key removed other shortcuts");
        var alreadyBound = ShortcutBindings.Plan(legacy, tracked.State, extra);
        Check(!alreadyBound.AssignsKey && alreadyBound.Replacement!.SequenceEqual(manual) &&
            ShortcutBindings.Plan(manual, alreadyBound.State, null).Replacement == null,
            "Selecting an existing secondary key must neither duplicate it nor take ownership");

        var conflicts = new ShortcutConflicts("전역", "텍스트 편집기");
        conflicts.Request("텍스트 편집기::Ctrl+K");
        conflicts.Request("전역::Alt+J");
        conflicts.Request("텍스트 편집기::Alt+M");
        conflicts.Request("텍스트 편집기::Shift+Alt+E");
        conflicts.Request("전역::Shift+Alt+E");
        conflicts.Observe("전역::Ctrl+K, Ctrl+C");
        conflicts.Observe("텍스트 편집기::alt+j");
        conflicts.Observe("솔루션 탐색기::Alt+M");
        conflicts.Observe("텍스트 편집기::Ctrl+P, Alt+M");
        Check(conflicts.Blocked.SetEquals(new[] { "Ctrl+K", "Alt+J", "Shift+Alt+E" }),
            "Conflict detection lost a chord prefix, overlapping scope, or duplicate, or blocked an unrelated context");

        var localized = ShortcutBindings.Localize(cleared.State, "텍스트 편집기");
        Check(ShortcutBindings.Plan(none, localized, "텍스트 편집기::Alt+M").Replacement == null &&
            ShortcutBindings.Plan(new object[] { "텍스트 편집기::Alt+M", custom },
                ShortcutBindings.Localize(install.State, "텍스트 편집기"), null).Replacement!.SequenceEqual(new[] { custom }),
            "Changing the IDE language restored a removed key or lost ownership of an installed one");
        Check(ShortcutBindings.Localize("Solution Explorer::Alt+M", "Text Editor") == "Solution Explorer::Alt+M",
            "A remapped keyboard scope was mistaken for another localization of Text Editor");
        ExchangeChecks();
    }

    private static void ExchangeChecks()
    {
        const string first = "Text Editor::Alt+M", second = "Text Editor::Alt+E", third = "Text Editor::Alt+F";
        const string user = "Global::Ctrl+K, Ctrl+M";
        var before = new[] { new object[] { user, first }, new object[] { second }, new object[] { third } };
        var live = before.ToArray();
        var saved = new string?[3];

        ShortcutConflicts Moves(string a, string b, string c)
        {
            var changes = new ShortcutConflicts("Global", "Text Editor");
            var wanted = new[] { a, b, c };
            for (var i = 0; i < before.Length; i++)
            {
                var plan = ShortcutBindings.Plan(before[i], (string)before[i].Last(), wanted[i]);
                if (plan.AssignsKey) changes.Stage(i, before[i], plan);
            }
            return changes;
        }

        bool Assign(int index, object[] keys)
        {
            if (live.Where((_, i) => i != index).Any(other => other.Intersect(keys).Any())) return false;
            live[index] = keys;
            return true;
        }

        Moves(second, first, third).Apply(i => live[i], Assign, (i, state) => saved[i] = state);
        Check(live[0].SequenceEqual(new[] { user, second }) && live[1].SequenceEqual(new[] { first })
            && saved[0] == second && saved[1] == first, "An owned exchange was blocked or displaced a secondary user chord");

        live = before.ToArray();
        var blocked = Moves(second, third, "Text Editor::Ctrl+K");
        blocked.Apply(i => live[i], Assign, (i, state) => throw new Exception("A blocked chain claimed a new binding"));
        Check(live.SelectMany(keys => keys).SequenceEqual(new[] { user, first, second, third }),
            "A move took a key from an owner blocked by a user chord");

        var edited = Moves(second, first, third);
        live[1] = new object[] { second, "Global::F9" };
        edited.Apply(i => live[i], Assign, (i, state) => throw new Exception("A changed command took part in an exchange"));
        Check(live[0].SequenceEqual(before[0]) && live[1].SequenceEqual(new[] { second, "Global::F9" }),
            "A keyboard edit during the shell scan was overwritten");

        live = before.ToArray();
        Moves(second, third, first).Apply(i => live[i], (i, keys) => !(i == 1 && keys.Contains(third)) && Assign(i, keys),
            (i, state) => throw new Exception("A failed exchange was saved"));
        Check(live.SelectMany(keys => keys).SequenceEqual(new[] { user, first, second, third }),
            "Refusing one binding in a three-way exchange lost the original shortcuts");
    }

    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
}
