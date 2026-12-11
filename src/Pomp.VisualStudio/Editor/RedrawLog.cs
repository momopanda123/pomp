using System;
using System.Diagnostics;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Pomp.Diagnostics;
using Pomp.VisualStudio.Composition;

namespace Pomp.VisualStudio.Editor
{
    /// <summary>
    /// What redrawing one editor's POMP adornments costs, for the POMP log. A feature that redraws on every layout of its view can keep
    /// the UI thread busy (a layout that keeps coming back, a redraw that takes long), and a frozen Visual Studio leaves no other trace
    /// of it. Nothing is written while redrawing is cheap.
    /// </summary>
    internal sealed class RedrawLog
    {
        private static readonly long Window = Stopwatch.Frequency * 5;
        private readonly string feature;
        private long windowStart = Stopwatch.GetTimestamp(), spent, slowest;
        private int count;

        public RedrawLog(string feature) { this.feature = feature; }

        /// <summary>
        /// One redraw that began at <paramref name="started"/> (a <see cref="Stopwatch"/> timestamp), with the number of items the
        /// feature keeps for the view and the number of elements it made for them.
        /// </summary>
        public void Note(IWpfTextView view, long started, int tracked, int drawn)
        {
            var now = Stopwatch.GetTimestamp();
            var took = now - started;
            count++; spent += took;
            if (took > slowest) slowest = took;
            if (now - windowStart < Window) return;
            // Worth a line: a fifth of the time went into redrawing, one redraw took long enough to feel, or there were more redraws
            // than scrolling causes.
            if (spent * 5 >= Window || slowest * 5 >= Stopwatch.Frequency || count >= 1500)
            {
                var path = view.TextBuffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document) ? document.FilePath : "(no file)";
                PompServices.Current?.Logger.Warn(feature + " redrew an editor " + count + " times in " + Seconds(now - windowStart) + " s and spent " + Milliseconds(spent)
                    + " ms on it (slowest " + Milliseconds(slowest) + " ms). Last redraw: " + tracked + " tracked, " + drawn + " drawn. Managed memory "
                    + (GC.GetTotalMemory(false) >> 20) + " MB. File: " + path);
            }

            windowStart = now; spent = slowest = 0; count = 0;
        }

        private static long Milliseconds(long ticks) => ticks * 1000 / Stopwatch.Frequency;
        private static long Seconds(long ticks) => ticks / Stopwatch.Frequency;
    }
}
