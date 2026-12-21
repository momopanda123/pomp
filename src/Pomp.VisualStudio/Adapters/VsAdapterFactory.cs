using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Pomp.Adapters;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Tools;
using Pomp.Ui;
using Pomp.VisualStudio.Commands;
using Pomp.Diagnostics;
using Pomp.VisualStudio.Editor;
using Task = System.Threading.Tasks.Task;

namespace Pomp.VisualStudio.Adapters
{
    /// <summary>Single access point to all Visual Studio adapters (design: adapter factory).</summary>
    internal sealed class VsAdapterFactory : IVsAdapterFactory, ICodeIndexAdapters, ICodeReviewAdapters, IEditorCaptionAdapters, IProjectEventAdapters, IIsolatedExecutionAdapters, IInstalledSkillAdapters, IWorkspaceSymbolSearch, IWorkSymbolResolver, IDisposable
    {
        private readonly VsAdapterContext context;
        private readonly SolutionAdapter solution;
        private readonly ProjectEventSource projectEvents;

        private VsAdapterFactory(VsAdapterContext context)
        {
            this.context = context;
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

        public async Task<IReadOnlyList<WorkRange>?> ResolveSymbolsAsync(string root, IReadOnlyList<ComposerPrefillFile> targets, string text, CancellationToken token)
        {
            await context.Jtf.SwitchToMainThreadAsync(token);
            if (!context.IsCurrentWorkspaceRoot(root)) return null;
            return await ScopeDeclarations.ResolveSymbolsAsync(root, targets, text, context.ComponentModel, context.Jtf, token).ConfigureAwait(false);
        }

        public async Task<List<WorkspaceFileEntry>?> FindSymbolsAsync(string root, string query, int limit, Func<Task> populateIndex, CancellationToken token)
        {
            await context.Jtf.SwitchToMainThreadAsync(token);
            if (!context.IsCurrentWorkspaceRoot(root)) throw new OperationCanceledException();
            var matches = await ScopeExplorer.SymbolsAsync(context.Dte, context.ComponentModel, context.Jtf, query, populateIndex, token);
            if (matches == null) return null;
            await TaskScheduler.Default;
            var guard = new PathGuard(root);
            var entries = new List<WorkspaceFileEntry>();
            foreach (var item in matches)
            {
                token.ThrowIfCancellationRequested();
                if (item.Target.Range is not WorkRange range || !guard.TryResolve(item.Target.FullPath, out var path, out _)) continue;
                var name = item.NameRange ?? range;
                entries.Add(new WorkspaceFileEntry
                {
                    FullPath = path, Path = guard.ToDisplayPath(path), Kind = "symbol",
                    Symbol = range.Label, Line = name.StartLine + 1, Column = name.StartColumn + 1,
                    ProjectPath = item.Target.ProjectPath,
                });
                if (entries.Count == limit) break;
            }
            return entries;
        }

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
