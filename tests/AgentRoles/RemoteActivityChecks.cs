using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Features.RemoteChannels;

internal static class RemoteActivityChecks
{
    internal static void Run(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "remote-activity")).FullName;
        var path = Path.Combine(folder, "activity.jsonl");
        RemoteChannelActivity Open() => new RemoteChannelActivity(folder, NullPompLogger.Instance);
        static string Id(RemoteActivityEntry row) => (string?)row.ToJson()["id"] ?? "";
        const string legacy = "{\"at\":\"2026-01-01T00:00:00Z\",\"connector\":\"one\",\"text\":\"same\"}";
        const string older = "{\"id\":\"older\",\"at\":\"2025-01-01T00:00:00Z\",\"text\":\"off screen\"}";
        File.WriteAllLines(path, new[] { older }.Concat(Enumerable.Repeat(legacy, RemoteChannelActivity.MemoryLimit)));
        var activity = Open();
        var ids = activity.Latest().Select(Id).ToArray();
        if (ids.Any(string.IsNullOrWhiteSpace) || ids.Distinct().Count() != RemoteChannelActivity.MemoryLimit || !Open().Latest().Select(Id).SequenceEqual(ids))
            throw new InvalidOperationException("Identical legacy activities must have distinct IDs stable across restarts.");

        foreach (var invalid in new JToken[] { JValue.CreateNull(), new JArray(), ids[0], new JArray(ids[0], 3), new JArray("older") })
        {
            activity.Clear(invalid);
            if (!activity.Latest().Select(Id).SequenceEqual(ids) || File.ReadLines(path).First() != older)
                throw new InvalidOperationException("Empty, malformed and off-screen selections must not remove activity.");
        }

        var added = new RemoteActivityEntry { At = DateTimeOffset.UtcNow, Connector = "two", Text = "new" };
        activity.Add(added);
        var other = new RemoteActivityEntry { At = added.At, Connector = "three", Text = "other window" };
        Open().Add(other);
        // The oldest selected row has aged out of the live list since confirmation opened.
        activity.Clear(new JArray(ids[0], ids[2], ids.Last(), "older"));
        var retained = ids.Where((_, i) => i != 0 && i != 2).ToArray();
        if (!activity.Latest().Select(Id).SequenceEqual(new[] { Id(added) }.Concat(retained.Take(retained.Length - 1))))
            throw new InvalidOperationException("Scoped clear removed a new or unselected in-memory activity.");
        if (File.ReadLines(path).First() != older || !Open().Latest().Select(Id).SequenceEqual(new[] { Id(other), Id(added) }.Concat(retained)))
            throw new InvalidOperationException("Scoped clear lost older, concurrent or unselected activity, or deleted rows returned after restart.");

        activity.Clear();
        if (activity.Latest().Count != 0 || Open().Latest().Count != 0)
            throw new InvalidOperationException("Omitting IDs must still clear all messenger activity.");

        // A stale duplicate on disk must not make a visible ID authorize an unrelated deletion.
        File.WriteAllLines(path, new[] { older }.Concat(Enumerable.Repeat(legacy, RemoteChannelActivity.MemoryLimit - 1)).Concat(new[] { older }));
        var duplicates = Open();
        duplicates.Clear(new JArray(Id(duplicates.Latest().First())));
        if (File.ReadLines(path).First() != older || File.ReadLines(path).Count() != RemoteChannelActivity.MemoryLimit)
            throw new InvalidOperationException("Selecting a row with a duplicate ID must preserve the older off-screen row.");

        File.WriteAllLines(path, new[] { legacy });
        var busy = Open();
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            busy.Latest();
        if (busy.Latest().SingleOrDefault()?.Text != "same" || !busy.Latest().Select(Id).SequenceEqual(Open().Latest().Select(Id)))
            throw new InvalidOperationException("A busy file must not permanently hide activity or publish transient IDs.");
    }
}
