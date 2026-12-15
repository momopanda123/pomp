using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Threading;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Tools;
using Pomp.VisualStudio.Editor;
using Pomp.VisualStudio.Interop;
using Task = System.Threading.Tasks.Task;

namespace Pomp.VisualStudio.Adapters
{
    // Live for disk tools: they write the file on disk, and the editor shows the difference to the text right before the call
    // like a host edit. Before the write the open document is held (Visual Studio ignores its file changes, so it neither reloads it nor
    // asks about the outside change). After it, when the held buffer still holds the text before, the difference is applied to it as a
    // POMP edit (earlier marks move with the text, Undo and Revert work). Mark the mirrored document clean; never save this async
    // snapshot back over a later tool write. When the editor already loaded the new text, record the difference there.
    internal sealed partial class TextBufferAdapter
    {
        /// <summary>A held document: its file change control, until the tool's result arrives or two minutes pass.</summary>
        private sealed class DiskEditHold
        {
            public DiskEditHold(IVsDocDataFileChangeControl control) { Control = control; }
            public readonly IVsDocDataFileChangeControl Control;
            public readonly HashSet<Guid> Owners = new HashSet<Guid>();
        }

        private static readonly TimeSpan MaxHold = TimeSpan.FromMinutes(2);
        private readonly Dictionary<string, DiskEditHold> holds = new Dictionary<string, DiskEditHold>(StringComparer.OrdinalIgnoreCase);

        public bool TracksDiskEdits => Composition.PompServices.Current?.Settings is { } settings &&
            (settings.AppliedLiveFollowEnabled || settings.AppliedLiveBookmarksEnabled);

        public async Task HoldDiskEditAsync(Guid editId, IReadOnlyList<string> paths, CancellationToken cancellationToken)
        {
            if (!TracksDiskEdits) return;
            var root = Pomp.Hosting.EditorSessionScope.Current?.WorkspaceRoot ?? await context.GetWorkspaceRootAsync(cancellationToken);
            await context.Jtf.SwitchToMainThreadAsync(cancellationToken);
            // Without Live and bookmarks the editor reacts to the tool's write as to any outside change.
            if (!TracksDiskEdits || !context.IsCurrentWorkspaceRoot(root)) return;
            foreach (var path in paths)
            {
                var fullPath = VsAdapterContext.NormalizePath(path);
                // Agent and tool files are not Live's: Visual Studio handles their change like any outside change.
                if (fullPath == null || !Editor.LiveScope.Tracks(root, fullPath)) continue;
                if (!holds.TryGetValue(fullPath, out var hold))
                {
                    // A document with unsaved changes is never held: Visual Studio must ask about an outside write.
                    if (!context.Rdt.IsMonikerValid(fullPath) || TryCaptureOpenBuffer(fullPath)?.IsDirty == true) continue;
                    var cookie = context.Rdt.GetDocumentCookie(fullPath);
                    if (cookie == VSConstants.VSCOOKIE_NIL || !(context.Rdt.GetDocumentData(cookie) is IVsDocDataFileChangeControl control)) continue;
                    if (ErrorHandler.Failed(control.IgnoreFileChanges(1))) continue;
                    holds[fullPath] = hold = new DiskEditHold(control);
                }
                if (hold.Owners.Add(editId)) ReleaseLaterAsync(fullPath, editId).Forget(context.Log, "ending a disk edit hold");
            }
        }

        /// <summary>A hold whose tool never reported back (denied, blocked, the process ended) ends on its own.</summary>
        private async Task ReleaseLaterAsync(string fullPath, Guid editId)
        {
            await Task.Delay(MaxHold).ConfigureAwait(false);
            await context.Jtf.SwitchToMainThreadAsync();
            Release(fullPath, editId);
        }

        public Task ShowDiskEditAsync(Guid editId, string path, byte[]? before, byte[]? afterHash, CancellationToken cancellationToken) =>
            CompleteDiskEditAsync(editId, path, before, afterHash, null, null, cancellationToken);

        public Task ShowTextDiskEditAsync(Guid editId, string path, string? before, string? after, CancellationToken cancellationToken) =>
            CompleteDiskEditAsync(editId, path, null, null, before, after, cancellationToken);

        private async Task CompleteDiskEditAsync(Guid editId, string path, byte[]? before, byte[]? afterHash,
            string? oldText, string? newText, CancellationToken cancellationToken)
        {
            var fullPath = VsAdapterContext.NormalizePath(path);
            if (fullPath == null) return;
            try
            {
                // Inside the try: a switch cancelled by the caller's time limit (a busy UI thread) must still end the hold below.
                await context.Jtf.SwitchToMainThreadAsync(cancellationToken);
                if (afterHash != null || newText != null)
                    await ShowAsync(editId, fullPath, before, afterHash, oldText, newText, cancellationToken);
            }
            finally
            {
                await context.Jtf.SwitchToMainThreadAsync();
                Release(fullPath, editId);
            }
        }

        private async Task ShowAsync(Guid editId, string fullPath, byte[]? before, byte[]? afterHash,
            string? oldText, string? newText, CancellationToken cancellationToken)
        {
            var services = Composition.PompServices.Current;
            if (services == null || !TracksDiskEdits) return;
            var root = Pomp.Hosting.EditorSessionScope.Current?.WorkspaceRoot;
            if (root == null) root = await context.GetWorkspaceRootAsync(cancellationToken);
            else if (!context.IsCurrentWorkspaceRoot(root)) return;

            // File I/O and the diff stay off the UI thread.
            await TaskScheduler.Default;
            if (!Editor.LiveScope.Tracks(root, fullPath) || !new PathGuard(root).TryResolve(fullPath, out var file, out _) || !File.Exists(file)) return;
            var bytes = ReadDiskBytes(file, out var count);
            if (afterHash != null)
            {
                using var sha = SHA256.Create();
                if (!sha.ComputeHash(bytes, 0, count).SequenceEqual(afterHash)) return;
            }
            var after = DecodeText(bytes, count);
            // ACP reports the entire file as text. A partial diff or an intervening write must not be
            // recorded. Compare in the editor's encoding rather than guessing the file's byte order mark.
            if (newText != null && after != WithoutBom(newText)) return;
            var old = oldText != null ? WithoutBom(oldText) : before == null ? string.Empty : DecodeText(before, before.Length);
            if (old == after) return;
            var diff = LineDiff.Create(old, after, cancellationToken);

            await context.Jtf.SwitchToMainThreadAsync(cancellationToken);
            // Settings may have changed while disk I/O and diffing ran. Do not open or modify a buffer after
            // both features were switched off; CompleteDiskEditAsync still releases any existing hold.
            if ((!services.Settings.AppliedLiveFollowEnabled && !services.Settings.AppliedLiveBookmarksEnabled)
                || !context.IsCurrentWorkspaceRoot(root)) return;
            try
            {
                var buffer = DocumentTable.TryGetTextBuffer(context, file);
                if (buffer == null)
                {
                    OpenEditTarget(file);
                    buffer = DocumentTable.TryGetTextBuffer(context, file);
                    if (buffer == null) return;
                }
                // A dirty buffer can coincidentally contain the same text as the CLI's result.
                // Neither replace it nor claim those unsaved changes for the agent.
                var open = TryCaptureOpenBuffer(file);
                if (open == null || open.IsDirty) return;
                var snapshot = open.Snapshot;
                var text = snapshot.GetText();
                if (text == old)
                {
                    ApplyDiskEdit(file, buffer, snapshot, diff);
                    return;
                }
                // Two overlapping holds can leave the buffer at an earlier baseline. Only reload
                // our own clean, held document, then verify its text before recording the latest diff.
                if (text != after && holds.TryGetValue(file, out var hold) && hold.Owners.Contains(editId)
                    && hold.Control is IVsPersistDocData persist)
                {
                    ErrorHandler.ThrowOnFailure(persist.ReloadDocData(0));
                    snapshot = buffer.CurrentSnapshot;
                    text = snapshot.GetText();
                }
                if (text == after)
                {
                    var selected = services.RefreshEditorSession();
                    services.EditorFollow.RecordLoaded(file, buffer, Loaded(diff, snapshot), Pomp.Hosting.EditorSessionScope.Current ?? selected);
                    return;
                }
                context.Log.Debug("Live: " + file + " holds neither the text before nor after the tool's edit; its change is not shown.");
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                context.LogUnexpected("Showing the disk edit of '" + file + "'", ex);
            }
        }

        private static string WithoutBom(string text) => text.Length > 0 && text[0] == '\uFEFF' ? text.Substring(1) : text;

        /// <summary>
        /// Ends a hold: the file change service forgets the tool's write and the document reacts to file changes again. A clean buffer
        /// that still differs from the disk (the change was not brought in) is reloaded, so the editor never keeps the old text.
        /// </summary>
        private void Release(string fullPath, Guid editId)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!holds.TryGetValue(fullPath, out var hold) || !hold.Owners.Remove(editId) || hold.Owners.Count != 0) return;
            holds.Remove(fullPath);
            try
            {
                // A buffer that got unsaved changes while it was held keeps the pending file change: once the document reacts to file
                // changes again Visual Studio asks about the tool's write, instead of the next save silently overwriting it.
                bool dirty;
                try
                {
                    dirty = TryCaptureOpenBuffer(fullPath)?.IsDirty == true;
                    if (!dirty) context.GetService<IVsFileChangeEx>(typeof(SVsFileChangeEx)).SyncFile(fullPath);
                }
                finally { ErrorHandler.ThrowOnFailure(hold.Control.IgnoreFileChanges(0)); }
                var buffer = DocumentTable.TryGetTextBuffer(context, fullPath);
                if (!dirty && buffer != null && hold.Control is IVsPersistDocData persist
                    && File.Exists(fullPath) && buffer.CurrentSnapshot.GetText() != ReadDiskText(fullPath))
                    ErrorHandler.ThrowOnFailure(persist.ReloadDocData(0));
            }
            catch (Exception ex) { context.LogUnexpected("Ending the disk edit hold of '" + fullPath + "'", ex); }
        }

        /// <summary>Brings the already-persisted change into the buffer as one undoable POMP edit, without writing to disk again.</summary>
        private void ApplyDiskEdit(string file, ITextBuffer buffer, ITextSnapshot before, LineDiff diff)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var hasDocument = context.TextDocuments.TryGetTextDocument(buffer, out var document);
            IVsPersistDocData2? persist = null;
            if (!hasDocument)
            {
                var cookie = context.Rdt.GetDocumentCookie(file);
                if (cookie == VSConstants.VSCOOKIE_NIL || !(context.Rdt.GetDocumentData(cookie) is IVsPersistDocData2 data)) return;
                persist = data;
            }
            ITextSnapshot mirrored;
            var history = context.UndoManagers.GetTextBufferUndoManager(buffer).TextBufferUndoHistory;
            using (var undo = history.CreateTransaction("Pomp edit"))
            {
                // Minimal change keeps the line markers (bookmarks, breakpoints) of lines a hunk replaces but does not change.
                using (var edit = buffer.CreateEdit(EditOptions.DefaultMinimalChange, null, PompEditTag))
                {
                    foreach (var hunk in diff.Hunks)
                        if (!edit.Replace(hunk.Start, hunk.Length, hunk.After)) { edit.Cancel(); return; }
                    if (edit.HasFailedChanges) { edit.Cancel(); return; }
                    mirrored = edit.Apply();
                }
                undo.Complete();
            }
            // An editor callback can have made an independent edit in Apply/Complete. Never clear its dirty flag.
            if (ReferenceEquals(mirrored, before) || !ReferenceEquals(mirrored, buffer.CurrentSnapshot)) return;
            if (hasDocument) document.UpdateDirtyState(false, document.LastContentModifiedTime);
            else ErrorHandler.ThrowOnFailure(persist!.SetDocDataDirty(0));
            NotifyApplied(file, buffer, before, Replaced(diff));
        }

        /// <summary>The spans the diff's hunks replace, in the coordinates of the text before.</summary>
        private static IReadOnlyList<Span> Replaced(LineDiff diff) => diff.Hunks.Select(hunk => new Span(hunk.Start, hunk.Length)).ToList();

        /// <summary>The diff's hunks as Live changes in the coordinates of <paramref name="snapshot"/>, the text after the edit.</summary>
        private static IReadOnlyList<LiveChange> Loaded(LineDiff diff, ITextSnapshot snapshot)
        {
            var changes = new List<LiveChange>(diff.Hunks.Count);
            var shift = 0;
            foreach (var hunk in diff.Hunks)
            {
                var change = new LiveChange { Start = hunk.Start + shift, Length = hunk.After.Length, Before = hunk.Before, After = hunk.After };
                change.CaptureContext(snapshot);
                changes.Add(change);
                shift += hunk.After.Length - hunk.Length;
            }
            return changes;
        }
    }
}
