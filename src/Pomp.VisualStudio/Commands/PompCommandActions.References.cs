using Microsoft.VisualStudio.Shell;
using Pomp.VisualStudio.Editor;

namespace Pomp.VisualStudio.Commands
{
    internal sealed partial class PompCommandActions
    {
        internal bool CanUseCodeReference()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return EditorDocument(requireFocus: false) is { } active && EditorCodeReference.CanCapture(active.View);
        }

        internal bool CanAddKnowledge()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return services.KnowledgeEditor != null && EditorDocument(requireFocus: false) is { } active &&
                ContinuousSelection.TryGet(active.View, out _);
        }
    }
}
