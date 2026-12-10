using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Utilities;
using Pomp.VisualStudio.Composition;

namespace Pomp.VisualStudio.Editor
{
    [Export(typeof(IAsyncQuickInfoSourceProvider)), Name("Pomp.WrappedCodeCaption"), ContentType("text")]
    internal sealed class CaptionQuickInfoProvider : IAsyncQuickInfoSourceProvider
    {
        public IAsyncQuickInfoSource TryCreateQuickInfoSource(ITextBuffer buffer) => new Source(buffer);

        private sealed class Source : IAsyncQuickInfoSource
        {
            private readonly ITextBuffer buffer;
            internal Source(ITextBuffer buffer) { this.buffer = buffer; }
            public async Task<QuickInfoItem?> GetQuickInfoItemAsync(IAsyncQuickInfoSession session, CancellationToken cancellationToken)
            {
                if (PompServices.Current?.Settings.CodeCaptionsEnabled != true) return null;
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                return CodeCaptionFeature.WrappedQuickInfo(session, buffer);
            }
            public void Dispose() { }
        }
    }

    internal sealed class CaptionQuickInfoContent : ContentControl, IInteractiveQuickInfoContent
    {
        public bool KeepQuickInfoOpen => false;
        public bool IsMouseOverAggregated => IsMouseOver;
    }
}
