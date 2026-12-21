using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Pomp.Hosting;

namespace Pomp.VisualStudio.Editor
{
    /// <summary>Only a single stream selection can be captured as one reference or knowledge piece.</summary>
    internal static class ContinuousSelection
    {
        internal static string Required => PompLanguage.Pick("연속된 영역 하나를 선택하세요.", "Select one continuous range.");

        // An empty stream means the caret line. Even an empty box or extra caret must not fall back to that line.
        internal static bool TryGet(ITextView view, out SnapshotSpan? selection)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            selection = null;
            if (view.IsClosed || view.Selection.Mode == TextSelectionMode.Box) return false;
            var broker = view.GetMultiSelectionBroker();
            if (broker.IsBoxSelection || broker.HasMultipleSelections) return false;
            if (!view.Selection.IsEmpty) selection = view.Selection.StreamSelectionSpan.SnapshotSpan;
            return true;
        }
    }
}
