using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace Pomp.VisualStudio.Editor
{
    /// <summary>A name is for display, never a way to acquire ownership. Native markers can move with the edited text.</summary>
    internal readonly struct BookmarkClaim<TMarker> where TMarker : class
    {
        internal const string Prefix = "[POMP] ";

        internal readonly TMarker Marker;
        internal readonly string Name;
        private readonly int checkedState;

        internal BookmarkClaim(TMarker? attached, IReadOnlyList<TMarker> before, IReadOnlyList<TMarker> after,
            string path, int line, int checkedState)
        {
            // A callback can add another marker during CreateItem. Never claim one just because it's new or on this line.
            if (attached == null || Contains(before, attached) || !Contains(after, attached))
                throw new InvalidOperationException("The native bookmark item is not bound to a new marker in this document.");
            Marker = attached;
            Name = Prefix + Path.GetFileName(path) + ":" + line.ToString(CultureInfo.InvariantCulture);
            this.checkedState = checkedState;
        }

        internal bool Matches(TMarker? attached, string name, int currentState) =>
            attached != null && SameIdentity(Marker, attached) && Name == name && checkedState == currentState;

        internal static bool Contains(IReadOnlyList<TMarker> markers, TMarker candidate)
        {
            for (var i = 0; i < markers.Count; i++)
                if (SameIdentity(markers[i], candidate)) return true;
            return false;
        }

        internal static bool SameIdentity(object first, object second)
        {
            if (ReferenceEquals(first, second)) return true;
            if (!Marshal.IsComObject(first) || !Marshal.IsComObject(second)) return false;
            var firstIdentity = Marshal.GetIUnknownForObject(first);
            try
            {
                var secondIdentity = Marshal.GetIUnknownForObject(second);
                try { return firstIdentity == secondIdentity; }
                finally { Marshal.Release(secondIdentity); }
            }
            finally { Marshal.Release(firstIdentity); }
        }
    }
}
