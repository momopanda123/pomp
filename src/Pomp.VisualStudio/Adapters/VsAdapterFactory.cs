using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Pomp.Adapters;
using Pomp.Features;
using Pomp.Diagnostics;
using Pomp.VisualStudio.Editor;
using Task = System.Threading.Tasks.Task;

namespace Pomp.VisualStudio.Adapters
{
    /// <summary>Single access point to all Visual Studio adapters (design: adapter factory).</summary>
    internal sealed class VsAdapterFactory : IVsAdapterFactory, ICodeIndexAdapters, ICodeReviewAdapters, IEditorCaptionAdapters, IProjectEventAdapters, IIsolatedExecutionAdapters, IInstalledSkillAdapters, IDisposable
    {
        private readonly SolutionAdapter solution;
        private readonly ProjectEventSource projectEvents;

        private VsAdapterFactory(VsAdapterContext context)
        {
            projectEvents = new ProjectEventSource(context);
            InstalledSkills = new InstalledSkillSource(context);
            Editor = new EditorAdapter(context);
            TextBuffers = new TextBufferAdapter(context);
            CodeSource = new RoslynCodeWorkspaceSource(context);
            EditorCaptions = new EditorCaptionSource(context);
            solution = new SolutionAdapter(context);
            Debugger = new DebuggerAdapter(context);
            NativeBookmarks = new LiveBookmarkManager(context);
            Bookmarks = new BookmarkAdapter(context, NativeBookmarks);
            var errorList = new ErrorListAdapter(context);
            ErrorList = errorList;
            CodeReview = new RoslynCodeReviewSource(context, errorList, TextBuffers, Editor, solution);
            Build = new BuildAdapter(context, errorList);
            Output = new OutputWindowAdapter(context);
            Git = new GitAdapter(context);
            Tests = new TestAdapter(context);
        }

        public IInstalledSkillSource InstalledSkills { get; }

        public IIsolatedProcessRunner IsolatedRunner { get; } = new Pomp.VisualStudio.Isolation.AppContainerRunner();

        public ICodeWorkspaceSource CodeSource { get; }

        public ICodeReviewSource CodeReview { get; }

        public IEditorCaptionSource EditorCaptions { get; }

        public IProjectEventSource ProjectEvents => projectEvents;

        public IEditorAdapter Editor { get; }

        public TextBufferAdapter TextBuffers { get; }

        ITextBufferAdapter IVsAdapterFactory.TextBuffers => TextBuffers;

        public ISolutionAdapter Solution => solution;

        public IDebuggerAdapter Debugger { get; }

        internal LiveBookmarkManager NativeBookmarks { get; }

        public IBookmarkAdapter Bookmarks { get; }

        public IErrorListAdapter ErrorList { get; }

        public IBuildAdapter Build { get; }

        public IOutputWindowAdapter Output { get; }

        public IGitAdapter Git { get; }

        public ITestAdapter Tests { get; }

        /// <summary>Creates the adapters and connects the ones that listen to Visual Studio events (solution changes).</summary>
        public static async Task<VsAdapterFactory> CreateAsync(
            AsyncPackage package,
            JoinableTaskFactory joinableTaskFactory,
            IPompLogger logger,
            CancellationToken cancellationToken)
        {
            var context = new VsAdapterContext(package, joinableTaskFactory, logger);
            var factory = new VsAdapterFactory(context);
            await factory.solution.InitializeAsync(cancellationToken);
            await factory.projectEvents.InitializeAsync(cancellationToken);
            await ((ErrorListAdapter)factory.ErrorList).InitializeAsync(cancellationToken);
            return factory;
        }

        public void Dispose()
        {
            solution.Dispose();
            projectEvents.Dispose();
            (ErrorList as IDisposable)?.Dispose();
            (CodeSource as IDisposable)?.Dispose();
        }
    }
}
