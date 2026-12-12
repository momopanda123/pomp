using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Threading;
using Pomp.Adapters;
using Task = System.Threading.Tasks.Task;

namespace Pomp.VisualStudio.Adapters
{
    /// <summary>Explicit bookmarks and Live share one native owner; no command is routed through the active editor.</summary>
    internal sealed class BookmarkAdapter : IBookmarkAdapter
    {
        private readonly VsAdapterContext context;
        private readonly Editor.LiveBookmarkManager native;

        public BookmarkAdapter(VsAdapterContext context, Editor.LiveBookmarkManager native)
        {
            this.context = context;
            this.native = native;
        }

        public async Task<IReadOnlyList<BookmarkInfo>> ListAsync(CancellationToken cancellationToken)
        {
            await context.Jtf.SwitchToMainThreadAsync(cancellationToken);

            var bookmarks = new List<BookmarkInfo>();
            foreach (var document in DocumentTable.EnumerateOpen(context))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var lines = DocumentTable.TryGetTextLines(document.DocData);
                if (lines == null)
                {
                    continue;
                }

                try
                {
                    native.List(lines, document.Path, bookmarks);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    context.LogUnexpected("Reading the bookmarks of '" + document.Path + "'", ex);
                }
            }

            bookmarks.Sort((a, b) =>
            {
                var byFile = string.Compare(a.File, b.File, StringComparison.OrdinalIgnoreCase);
                return byFile != 0 ? byFile : a.Line.CompareTo(b.Line);
            });
            return bookmarks;
        }

        public async Task<bool> NavigateAsync(BookmarkInfo bookmark, CancellationToken cancellationToken)
        {
            if (bookmark == null)
            {
                throw new ArgumentNullException(nameof(bookmark));
            }

            var file = VsAdapterContext.NormalizePath(bookmark.File);
            var line = bookmark.Line;
            if (file == null || line < 1 || !await EditorAdapter.OpenDocumentAsync(context, file, null, cancellationToken))
            {
                return false;
            }

            await context.Jtf.SwitchToMainThreadAsync(cancellationToken);
            var frame = DocumentTable.FindFrame(context, file);
            var view = frame == null ? null : VsShellUtilities.GetTextView(frame);
            if (view == null || !LineExists(view, line))
            {
                return false;
            }

            MoveCaret(view, line);
            return true;
        }

        public async Task<BookmarkAddResult> AddAsync(string file, int line, CancellationToken cancellationToken)
        {
            var fullPath = VsAdapterContext.NormalizePath(file);
            if (fullPath == null || line < 1)
            {
                return BookmarkAddResult.Unavailable;
            }

            var owner = Pomp.Hosting.EditorSessionScope.Current;
            await context.Jtf.SwitchToMainThreadAsync(cancellationToken);
            var focus = Editor.EditorFollowService.KeepKeyboardFocus(context);
            try
            {
                if (!await EditorAdapter.OpenDocumentAsync(context, fullPath, null, cancellationToken))
                    return BookmarkAddResult.Unavailable;

                await context.Jtf.SwitchToMainThreadAsync(cancellationToken);
                var frame = DocumentTable.FindFrame(context, fullPath);
                var view = frame == null ? null : VsShellUtilities.GetTextView(frame);
                if (view == null || !LineExists(view, line)) return BookmarkAddResult.Unavailable;

                MoveCaret(view, line);
                ErrorHandler.ThrowOnFailure(view.GetBuffer(out var lines));
                if (lines == null) return BookmarkAddResult.Unavailable;
                cancellationToken.ThrowIfCancellationRequested();
                return native.Add(fullPath, lines, line, owner);
            }
            finally
            {
                // Visual Studio moves the keyboard into the shown document in later UI turns: give it back once the UI thread is idle.
                await TaskScheduler.Default;
                await context.Jtf.WithPriority(VsTaskRunContext.UIThreadIdlePriority).SwitchToMainThreadAsync();
                focus.Dispose();
            }
        }

        private static bool LineExists(IVsTextView view, int line)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ErrorHandler.ThrowOnFailure(view.GetBuffer(out var lines));
            if (lines == null)
            {
                return false;
            }

            ErrorHandler.ThrowOnFailure(lines.GetLineCount(out var count));
            return line <= count;
        }

        private static void MoveCaret(IVsTextView view, int line)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var zeroBasedLine = line - 1;
            ErrorHandler.ThrowOnFailure(view.SetSelection(zeroBasedLine, 0, zeroBasedLine, 0));
            ErrorHandler.ThrowOnFailure(view.SetCaretPos(zeroBasedLine, 0));
            ErrorHandler.ThrowOnFailure(view.CenterLines(zeroBasedLine, 1));
        }
    }
}
