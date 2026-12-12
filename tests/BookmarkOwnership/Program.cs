using System;
using Pomp.VisualStudio.Editor;

internal static class Program
{
    private static void Check(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
    }

    // Equal-valued native bookmarks are not interchangeable. A line number is deliberately mutable.
    private sealed class Marker
    {
        internal int Line = 7;
        public override bool Equals(object? obj) => obj is Marker other && other.Line == Line;
        public override int GetHashCode() => Line;
    }

    private static void Main()
    {
        var existing = new Marker();
        var created = new Marker();
        var concurrent = new Marker();
        var before = new[] { existing };
        var after = new[] { concurrent, created, existing };
        var claim = new BookmarkClaim<Marker>(created, before, after, "src/편집.cs", 7, 1);
        const string label = "[POMP] 편집.cs:7";
        Check(claim.Name == label, "The native name should identify POMP and the original location.");
        Check(!claim.Matches(existing, label, 1), "A matching user label and line must not grant ownership.");
        Check(!claim.Matches(concurrent, label, 1), "A second marker created by a callback is not ours.");
        Check(!claim.Matches(null, label, 1), "A detached item no longer authorizes cleanup.");
        Check(!claim.Matches(created, "[POMP] user note", 1), "A renamed bookmark should be kept.");
        Check(!claim.Matches(created, label, 0), "A user-disabled bookmark should be kept.");
        created.Line = 8;
        Check(claim.Matches(created, label, 1), "Text edits can move a marker without replacing it.");
        var replacement = new Marker { Line = 8 };
        Check(!BookmarkClaim<Marker>.Contains(new[] { replacement }, created), "A replacement must not stand in for the removed marker.");
        Check(!claim.Matches(replacement, label, 1), "A replacement with the original label is a user bookmark.");

        void RejectBinding(Marker? attached, Marker[] previous, Marker[] live, string reason)
        {
            try { _ = new BookmarkClaim<Marker>(attached, previous, live, "편집.cs", 7, 1); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException(reason);
        }

        RejectBinding(existing, before, after, "An existing marker cannot be claimed or renamed by CreateItem.");
        RejectBinding(created, after, after, "A new session must not reclaim a prior session's marker.");
        RejectBinding(null, before, after, "A marker delta without the item's own binding is not proof.");
        RejectBinding(replacement, before, after, "The bound marker must be present in the requested document.");
        Console.WriteLine("Bookmark ownership cases passed.");
    }
}
