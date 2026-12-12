using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.TextManager.Interop;
using Pomp.Adapters;
using Pomp.Hosting;
using Pomp.VisualStudio.Adapters;
using Pomp.VisualStudio.Interop;
using Claim = Pomp.VisualStudio.Editor.BookmarkClaim<Microsoft.VisualStudio.TextManager.Interop.IVsTextLineMarker>;

namespace Pomp.VisualStudio.Editor
{
    /// <summary>Owns native Bookmarks-window entries, never editor commands or anonymous glyphs.</summary>
    internal sealed class LiveBookmarkManager : IDisposable
    {
        private readonly VsAdapterContext context;
        private readonly List<OwnedBookmark> owned = new List<OwnedBookmark>();
        private readonly Dictionary<string, OwnedFolder> folders = new Dictionary<string, OwnedFolder>(StringComparer.Ordinal);
        private INativeBookmarkManager? manager;
        private bool disposed;

        public LiveBookmarkManager(VsAdapterContext context)
        {
            this.context = context ?? throw new ArgumentNullException(nameof(context));
        }

        /// <summary>
        /// Adds one POMP bookmark per (request, file) inside the conversation's POMP folder. Never removes anything:
        /// POMP bookmarks stay until the user deletes them or runs <see cref="Cleanup"/>.
        /// </summary>
        public void Mark(string path, ITextBuffer buffer, int oneBasedLine, string conversation, string taskId, string title)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (disposed) throw new ObjectDisposedException(nameof(LiveBookmarkManager));
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (string.IsNullOrEmpty(conversation)) throw new ArgumentException("A native bookmark requires a conversation.", nameof(conversation));
            if (string.IsNullOrWhiteSpace(taskId)) throw new ArgumentException("A native bookmark requires an authoritative task identity.", nameof(taskId));
            var fullPath = VsAdapterContext.NormalizePath(path);
            if (fullPath == null) throw new ArgumentException("A native bookmark requires an absolute document path.", nameof(path));
            if (oneBasedLine < 1 || oneBasedLine > buffer.CurrentSnapshot.LineCount)
                throw new ArgumentOutOfRangeException(nameof(oneBasedLine));

            var lines = context.EditorAdapters.GetBufferAdapter(buffer) as IVsTextLines;
            if (lines == null) throw new NotSupportedException("This editor has no native text buffer for Bookmarks.");
            Create(fullPath, lines, oneBasedLine, conversation, taskId, title);
        }

        /// <summary>Explicit requests are independent of Live's switch and may mark several lines in one file.</summary>
        internal BookmarkAddResult Add(string path, IVsTextLines lines, int line, EditorSessionContext? owner)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (disposed) throw new ObjectDisposedException(nameof(LiveBookmarkManager));
            var conversation = EditorFollowService.ConversationKey(owner?.WorkspaceRoot, owner?.SessionId);
            var title = conversation.Length == 0 ? PompLanguage.Pick("책갈피", "Bookmarks") : owner!.Value.SessionTitle;
            return Create(path, lines, line, conversation, null, title);
        }

        internal void List(IVsTextLines lines, string path, List<BookmarkInfo> into)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var span = new TextSpan[1];
            foreach (var marker in Enumerate(lines))
            {
                ErrorHandler.ThrowOnFailure(marker.GetCurrentSpan(span));
                var info = new BookmarkInfo { File = path, Line = span[0].iStartLine + 1 };
                into.Add(info);
                // The public marker has no name. Read the actual label only where we also have its native item.
                foreach (var entry in owned)
                {
                    if (!Claim.SameIdentity(marker, entry.Marker) || !Attached(entry.Item, marker)) continue;
                    ErrorHandler.ThrowOnFailure(entry.Item.GetText(out var name));
                    info.Name = name;
                    break;
                }
            }
        }

        private BookmarkAddResult Create(string fullPath, IVsTextLines lines, int oneBasedLine, string conversation, string? taskId, string title)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var nativeManager = GetManager();
            var automation = context.GetService<EnvDTE.IVsExtensibility>(typeof(EnvDTE.IVsExtensibility));
            var rdt = (IVsRunningDocumentTable)context.Rdt;
            var cookie = context.Rdt.GetDocumentCookie(fullPath);
            if (cookie == VSConstants.VSCOOKIE_NIL)
                throw new InvalidOperationException("The bookmark document is not registered in the running document table.");
            var registeredLines = DocumentTable.TryGetTextLines((object)context.Rdt.GetDocumentData(cookie));
            if (registeredLines == null || !Claim.SameIdentity(registeredLines, lines))
                throw new InvalidOperationException("The bookmark buffer does not match the registered document data.");
            // A read lock retains docdata, not a visible editor window or an edit lock. Thus closing/reopening
            // a view cannot replace the marker identity we own; normal save-on-last-edit-lock behavior remains.
            // https://learn.microsoft.com/visualstudio/extensibility/internals/running-document-table
            ErrorHandler.ThrowOnFailure(rdt.LockDocument((uint)_VSRDTFLAGS.RDT_ReadLock, cookie));
            // Native folder creation otherwise starts label editing when the Bookmarks pane exists.
            // Its implementation explicitly honors this public automation scope; never activate the pane.
            var automationEntered = false;
            var keepLock = false;
            try
            {
                automation.EnterAutomationFunction();
                automationEntered = true;
                // No folder or name changes on an occupied line, even for another conversation or a look-alike user label.
                var existing = Enumerate(lines);
                var span = new TextSpan[1];
                foreach (var marker in existing)
                {
                    ErrorHandler.ThrowOnFailure(marker.GetCurrentSpan(span));
                    if (span[0].iStartLine == oneBasedLine - 1) return BookmarkAddResult.AlreadyPresent;
                }
                if (taskId != null)
                {
                    foreach (var entry in owned)
                        if (entry.Folder.Conversation == conversation && entry.TaskId == taskId && Claim.Contains(existing, entry.Marker))
                            return BookmarkAddResult.AlreadyPresent;
                }

                ErrorHandler.ThrowOnFailure(nativeManager.CreateItem(oneBasedLine - 1, lines, fullPath, -1, out var item));
                if (item == null) throw new InvalidOperationException("The native bookmark manager returned no item.");
                ErrorHandler.ThrowOnFailure(item.GetChecked(out var state));
                var claim = new Claim(MarkerOf(item), existing, Enumerate(lines), fullPath, oneBasedLine, state);
                ErrorHandler.ThrowOnFailure(item.GetText(out var initialName));
                try
                {
                    ErrorHandler.ThrowOnFailure(claim.Marker.GetCurrentSpan(span));
                    if (span[0].iStartLine != oneBasedLine - 1)
                        throw new InvalidOperationException("Visual Studio did not bookmark the requested line.");
                    ErrorHandler.ThrowOnFailure(item.SetText(claim.Name));
                    var folder = GetFolder(nativeManager, conversation, title, item);
                    ErrorHandler.ThrowOnFailure(nativeManager.MoveItem(item, folder.Item, 1));
                    var entry = new OwnedBookmark(lines, claim, item, folder, cookie, taskId);
                    if (!Unchanged(entry))
                        throw new InvalidOperationException("The native bookmark changed during creation.");
                    // Native insertion can already have put the new item in this folder, making MoveItem a no-op.
                    RefreshLabel(item, claim.Name);
                    owned.Add(entry);
                }
                catch
                {
                    // Roll back an incomplete creation only while the new item and its unchanged marker still agree.
                    if (Claim.Contains(Enumerate(lines), claim.Marker) && Attached(item, claim.Marker))
                    {
                        ErrorHandler.ThrowOnFailure(item.GetText(out var current));
                        ErrorHandler.ThrowOnFailure(item.GetChecked(out var currentState));
                        if (state == currentState && (current == initialName || current == claim.Name))
                            ErrorHandler.ThrowOnFailure(nativeManager.RemoveItem(claim.Marker));
                    }
                    throw;
                }
                keepLock = true;
                return BookmarkAddResult.Added;
            }
            finally
            {
                try { if (automationEntered) automation.ExitAutomationFunction(); }
                finally
                {
                    if (!keepLock) ErrorHandler.ThrowOnFailure(rdt.UnlockDocument((uint)_VSRDTFLAGS.RDT_ReadLock, cookie));
                }
            }
        }

        /// <summary>Folder label: the conversation title, or the folder's creation time while the conversation has none.</summary>
        private static string FolderText(string title, DateTime created)
        {
            var text = (title ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (text.Length > 60) text = text.Substring(0, 59) + "…";
            if (text.Length == 0)
                text = PompLanguage.Pick("대화 ", "Conversation ") + created.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
            return Claim.Prefix + text;
        }

        private OwnedFolder GetFolder(INativeBookmarkManager nativeManager, string conversation, string title, INativeBookmarkItem pending)
        {
            if (folders.TryGetValue(conversation, out var existing) && CanReuse(existing, pending))
            {
                Relabel(existing, FolderText(title, existing.Created));
                return existing;
            }
            // CBookmarkManager::CreateItem / CBookmarkItem::InitItem: null buffer means a real folder
            // (type 1), not a document item. -1 requests an unused native ID, never a user's existing ID.
            ErrorHandler.ThrowOnFailure(nativeManager.CreateItem(0, null, null, -1, out var item));
            if (item == null) throw new InvalidOperationException("Visual Studio returned no native bookmark folder.");
            ErrorHandler.ThrowOnFailure(item.GetItemType(out var type));
            if (type != 1) throw new InvalidOperationException("Visual Studio did not create a native bookmark folder.");
            var folder = new OwnedFolder(item, DateTime.Now, conversation);
            folder.Text = FolderText(title, folder.Created);
            ErrorHandler.ThrowOnFailure(item.SetText(folder.Text));
            // CreateItem follows the current native item; explicitly keep conversation folders at the root.
            ErrorHandler.ThrowOnFailure(nativeManager.MoveItem(item, null, 0));
            RefreshLabel(item, folder.Text);
            folders[conversation] = folder;
            return folder;
        }

        /// <summary>Relabels the conversation's POMP folder when the conversation gets or changes its title.</summary>
        public void Retitle(string conversation, string title)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (disposed || !folders.TryGetValue(conversation, out var folder)) return;
            var text = FolderText(title, folder.Created);
            if (folder.Text == text || !CanReuse(folder)) return;
            var automation = context.GetService<EnvDTE.IVsExtensibility>(typeof(EnvDTE.IVsExtensibility));
            automation.EnterAutomationFunction();
            try { Relabel(folder, text); }
            finally { automation.ExitAutomationFunction(); }
        }

        private static void Relabel(OwnedFolder folder, string text)
        {
            if (folder.Text == text) return;
            ErrorHandler.ThrowOnFailure(folder.Item.SetText(text));
            folder.Text = text;
            RefreshLabel(folder.Item, text);
        }

        private static void RefreshLabel(INativeBookmarkItem item, string text)
        {
            // put_Text changes the model; the Bookmarks tree keeps its own copy. Update in place, without selecting.
            ErrorHandler.ThrowOnFailure(item.GetItemHandle(out var handle));
            var tree = NativeMethods.FindTreeViewContaining(handle);
            if (tree != IntPtr.Zero && IsNativeRow(item, NativeMethods.TreeItemData(tree, handle)))
                NativeMethods.SetTreeItemText(tree, handle, text);
        }

        // GetMarker, GetObjList and GetNext return borrowed pointers. A COM out interface would release a reference we don't own.
        private static IVsTextLineMarker? MarkerOf(INativeBookmarkItem item)
        {
            ErrorHandler.ThrowOnFailure(item.GetMarker(out var pointer));
            return pointer == IntPtr.Zero ? null : (IVsTextLineMarker)Marshal.GetObjectForIUnknown(pointer);
        }

        private static bool Attached(INativeBookmarkItem item, IVsTextLineMarker marker) =>
            MarkerOf(item) is IVsTextLineMarker current && Claim.SameIdentity(current, marker);

        private static IEnumerable<INativeBookmarkItem> Children(OwnedFolder folder)
        {
            ErrorHandler.ThrowOnFailure(folder.Item.GetObjList(out var pointer));
            while (pointer != IntPtr.Zero)
            {
                var child = (INativeBookmarkItem)Marshal.GetObjectForIUnknown(pointer);
                yield return child;
                ErrorHandler.ThrowOnFailure(child.GetNext(out pointer));
            }
        }

        private static bool OriginalFolder(OwnedFolder folder)
        {
            ErrorHandler.ThrowOnFailure(folder.Item.GetText(out var label));
            if (label != folder.Text) return false;
            ErrorHandler.ThrowOnFailure(folder.Item.GetItemHandle(out var handle));
            if (handle == IntPtr.Zero) return true; // Bookmarks window not created yet
            var tree = NativeMethods.FindTreeViewContaining(handle);
            if (tree != IntPtr.Zero && NativeMethods.IsEditingTreeLabel(tree))
                throw new InvalidOperationException("Finish editing the bookmark label before modifying bookmarks.");
            return tree != IntPtr.Zero && NativeMethods.IsTreeRoot(tree, handle);
        }

        private static bool Unchanged(OwnedBookmark entry)
        {
            ErrorHandler.ThrowOnFailure(entry.Item.GetText(out var name));
            ErrorHandler.ThrowOnFailure(entry.Item.GetChecked(out var state));
            return entry.Claim.Matches(MarkerOf(entry.Item), name, state);
        }

        private bool CanReuse(OwnedFolder folder, INativeBookmarkItem? pending = null)
        {
            // Never rename or populate a folder the user renamed, moved, emptied or populated with their own items.
            if (!OriginalFolder(folder)) return false;
            var found = false;
            foreach (var child in Children(folder))
            {
                // Native insertion may have put the just-created bookmark in this folder already.
                if (pending != null && Claim.SameIdentity(child, pending)) continue;
                OwnedBookmark? entry = null;
                foreach (var candidate in owned)
                    if (candidate.Folder == folder && Claim.SameIdentity(candidate.Item, child)) { entry = candidate; break; }
                if (entry == null || !Unchanged(entry)) return false;
                if (!found) found = Claim.Contains(Enumerate(entry.Lines), entry.Marker);
            }
            return found;
        }

        private static bool CanRemove(OwnedBookmark entry)
        {
            if (!Claim.Contains(Enumerate(entry.Lines), entry.Marker) || !OriginalFolder(entry.Folder)) return false;
            foreach (var child in Children(entry.Folder))
                if (Claim.SameIdentity(entry.Item, child)) return Unchanged(entry);
            return false;
        }

        /// <summary>
        /// Removes the bookmarks POMP added in this Visual Studio session, identified by marker COM identity (never by line,
        /// name or ID), then deletes those of its folders that are now empty. Returns how many bookmarks were removed.
        /// User bookmarks, user folders and anything the user put into a POMP folder stay.
        /// </summary>
        public int Cleanup()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (disposed) throw new ObjectDisposedException(nameof(LiveBookmarkManager));
            List<Exception>? failures = null;
            var removed = 0;
            var cleaned = new HashSet<OwnedFolder>();
            for (var index = owned.Count - 1; index >= 0; index--)
            {
                var entry = owned[index];
                try
                {
                    // If a user removed/replaced our entry, its replacement is not ours even at the same line.
                    if (!entry.Removed && CanRemove(entry))
                    {
                        ErrorHandler.ThrowOnFailure(GetManager().RemoveItem(entry.Marker));
                        if (Claim.Contains(Enumerate(entry.Lines), entry.Marker))
                            throw new InvalidOperationException("The native bookmark manager did not remove the owned marker.");
                        cleaned.Add(entry.Folder);
                        removed++;
                    }
                    entry.Removed = true;
                    ErrorHandler.ThrowOnFailure(((IVsRunningDocumentTable)context.Rdt).UnlockDocument((uint)_VSRDTFLAGS.RDT_ReadLock, entry.Cookie));
                    owned.RemoveAt(index);
                }
                catch (Exception ex)
                {
                    context.LogUnexpected("Removing a POMP native bookmark", ex);
                    (failures ??= new List<Exception>()).Add(ex);
                }
            }
            // Never select a stale tree handle from a folder whose children disappeared outside this cleanup.
            folders.Clear();
            try { DeleteEmptyFolders(cleaned); }
            catch (Exception ex)
            {
                context.LogUnexpected("Deleting empty POMP bookmark folders", ex);
                (failures ??= new List<Exception>()).Add(ex);
            }
            if (failures != null)
                throw new AggregateException(removed + " POMP bookmarks were removed; some could not be and remain owned for retry.", failures);
            return removed;
        }

        // Bookmarks tool window (persistence slot) and its "Delete" command (stdidcmd.h: VSStd2K cmdidDeleteBookmark).
        // The bookmark manager interface has no folder removal; the window's own Delete command is the supported path.
        private static readonly Guid BookmarkWindow = new Guid("A0C5197D-0AC7-4B63-97CD-8872A789D233");
        private const uint DeleteBookmarkCommand = 561;

        /// <summary>
        /// Deletes owned folders that have no items left, through the Bookmarks window's Delete command. The folder is selected
        /// in the tree first and the command only runs when the selection is exactly that folder, so nothing else can be
        /// deleted; the previous selection is restored. A Bookmarks window that was not on screen is hidden again and keyboard
        /// focus goes back to the window that had it (creating the window shows and activates it).
        /// </summary>
        private void DeleteEmptyFolders(HashSet<OwnedFolder> cleaned)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (cleaned.Count == 0) return;
            var shell = context.GetService<IVsUIShell>(typeof(SVsUIShell));
            var slot = BookmarkWindow;
            var hadFrame = shell.FindToolWindow((uint)__VSFINDTOOLWIN.FTW_fFindFirst, ref slot, out var frame) == VSConstants.S_OK && frame != null;
            var wasVisible = hadFrame && frame!.IsVisible() == VSConstants.S_OK;
            var focus = NativeMethods.GetFocusedWindow();
            try
            {
                // The tree (and the folder items in it) exists only once the window is created.
                if (!hadFrame) ErrorHandler.ThrowOnFailure(shell.FindToolWindow((uint)__VSFINDTOOLWIN.FTW_fForceCreate, ref slot, out frame));
                if (frame == null) throw new InvalidOperationException("Visual Studio has no Bookmarks window.");
                DeleteEmptyFolders(frame, cleaned);
            }
            finally
            {
                if (!wasVisible && frame != null && frame.IsVisible() == VSConstants.S_OK) ErrorHandler.ThrowOnFailure(frame.Hide());
                NativeMethods.RestoreFocus(focus);
            }
        }

        // A deleted item's HTREEITEM can be reused. Never dereference arbitrary row data: compare it with the
        // actual native object's interfaces. If the host does not expose such a row, leave it alone.
        private static bool IsNativeRow(INativeBookmarkItem item, IntPtr data)
        {
            if (data == IntPtr.Zero) return false;
            var unknown = Marshal.GetIUnknownForObject(item);
            try
            {
                return data == unknown || IsInterface(unknown, typeof(INativeBookmarkItem).GUID, data)
                    || IsInterface(unknown, typeof(IVsTextMarkerClient).GUID, data);
            }
            finally { Marshal.Release(unknown); }
        }

        private static bool IsInterface(IntPtr unknown, Guid iid, IntPtr data)
        {
            if (Marshal.QueryInterface(unknown, ref iid, out var pointer) != VSConstants.S_OK) return false;
            try { return pointer == data; }
            finally { Marshal.Release(pointer); }
        }

        private static void DeleteEmptyFolders(IVsWindowFrame frame, HashSet<OwnedFolder> cleaned)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ErrorHandler.ThrowOnFailure(frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out var view));
            var target = view as Microsoft.VisualStudio.OLE.Interop.IOleCommandTarget
                ?? throw new NotSupportedException("The Bookmarks window does not accept commands.");
            foreach (var candidate in cleaned)
            {
                if (!OriginalFolder(candidate)) continue;
                var folder = candidate.Item;
                ErrorHandler.ThrowOnFailure(folder.GetObjList(out var child));
                if (child != IntPtr.Zero) continue; // the user's own items keep the folder
                ErrorHandler.ThrowOnFailure(folder.GetItemHandle(out var handle));
                var tree = NativeMethods.FindTreeViewContaining(handle);
                if (tree == IntPtr.Zero) continue;
                var row = NativeMethods.TreeItemData(tree, handle);
                if (!IsNativeRow(folder, row)) continue;
                var previous = NativeMethods.GetTreeSelection(tree);
                try
                {
                    NativeMethods.SelectTreeItem(tree, handle);
                    // Selection notifications can cause other extensions to change the folder or the selection.
                    ErrorHandler.ThrowOnFailure(folder.GetObjList(out child));
                    ErrorHandler.ThrowOnFailure(folder.GetItemHandle(out var current));
                    if (child != IntPtr.Zero || current != handle || !OriginalFolder(candidate)
                        || !NativeMethods.IsOnlyTreeSelection(tree, handle, row)) continue;
                    var group = VSConstants.VSStd2K;
                    ErrorHandler.ThrowOnFailure(target.Exec(ref group, DeleteBookmarkCommand, 0, IntPtr.Zero, IntPtr.Zero));
                    if (NativeMethods.TreeContains(tree, handle))
                        throw new InvalidOperationException("The Bookmarks window did not delete the empty POMP folder.");
                }
                finally
                {
                    if (previous != IntPtr.Zero && previous != handle && NativeMethods.TreeContains(tree, previous))
                        NativeMethods.SelectTreeItem(tree, previous);
                }
            }
        }

        /// <summary>Releases document locks and COM references only; the bookmarks themselves stay in Visual Studio.</summary>
        public void Dispose()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (disposed) return;
            foreach (var entry in owned)
            {
                try
                {
                    ErrorHandler.ThrowOnFailure(((IVsRunningDocumentTable)context.Rdt).UnlockDocument((uint)_VSRDTFLAGS.RDT_ReadLock, entry.Cookie));
                }
                catch (Exception ex)
                {
                    context.LogUnexpected("Releasing a POMP bookmark document lock during shutdown", ex);
                }
            }
            owned.Clear();
            folders.Clear();
            manager = null;
            disposed = true;
        }

        private INativeBookmarkManager GetManager()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (manager != null) return manager;
            // Internal COM integration is deliberately bounded. These IIDs and vtable prefixes are present in
            // installed VS 15.9, 16.11 and 18 editor implementations. The same interface identity is required
            // on VS 17; newer hosts must be inspected before extending this bound. No command fallback.
            if (!Version.TryParse(context.Dte.Version, out var version) || version.Major < 15 || version.Major > 18)
                throw new NotSupportedException("Native POMP bookmarks require Visual Studio 2017 through 2026.");
            var textManager = context.TextManager as INativePrivateTextManager;
            if (textManager == null)
                throw new NotSupportedException("This Visual Studio host does not expose the native Bookmarks manager interface.");
            ErrorHandler.ThrowOnFailure(textManager.GetBookmarkManager(out var result));
            manager = result ?? throw new InvalidOperationException("Visual Studio returned no native Bookmarks manager.");
            return manager;
        }

        private static List<IVsTextLineMarker> Enumerate(IVsTextLines lines)
        {
            const uint flags = (uint)(ENUMMARKERFLAGS.EM_ENTIREBUFFER | ENUMMARKERFLAGS.EM_INCLUDEINVISIBLE);
            ErrorHandler.ThrowOnFailure(lines.EnumMarkers(0, 0, 0, 0, (int)MARKERTYPE.MARKER_BOOKMARK, flags, out var enumerator));
            if (enumerator == null) throw new InvalidOperationException("Visual Studio returned no native bookmark enumeration.");
            ErrorHandler.ThrowOnFailure(enumerator.GetCount(out var count));
            var markers = new List<IVsTextLineMarker>(count);
            for (var index = 0; index < count; index++)
            {
                ErrorHandler.ThrowOnFailure(enumerator.Next(out var marker));
                if (marker == null) throw new InvalidOperationException("Visual Studio returned an incomplete bookmark enumeration.");
                markers.Add(marker);
            }
            return markers;
        }

        private sealed class OwnedBookmark
        {
            public OwnedBookmark(IVsTextLines lines, Claim claim, INativeBookmarkItem item, OwnedFolder folder, uint cookie, string? taskId)
            {
                Lines = lines;
                Claim = claim;
                Folder = folder;
                Item = item;
                Cookie = cookie;
                TaskId = taskId;
            }
            public IVsTextLines Lines { get; }
            public Claim Claim { get; }
            public IVsTextLineMarker Marker => Claim.Marker;
            public OwnedFolder Folder { get; }
            public INativeBookmarkItem Item { get; }
            public uint Cookie { get; }
            public string? TaskId { get; }
            public bool Removed { get; set; }
        }

        private sealed class OwnedFolder
        {
            public OwnedFolder(INativeBookmarkItem item, DateTime created, string conversation)
            {
                Item = item;
                Created = created;
                Conversation = conversation;
            }
            public string Conversation { get; }
            public INativeBookmarkItem Item { get; }
            public DateTime Created { get; }
            public string Text { get; set; } = string.Empty;
        }

        // IUnknown prefixes inspected in VS 15.9, 16.11 and 18 Editor.Implementation metadata.
        // Native msenv public symbols/disassembly additionally establish folder creation and borrowed
        // GetMarker/GetObjList/GetNext outputs; the managed editor metadata incorrectly declares those by-value.
        [ComImport, Guid("F584B25E-AC79-48AC-933F-CF285F8882A4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface INativePrivateTextManager
        {
            [PreserveSig] int GetBookmarkManager([MarshalAs(UnmanagedType.Interface)] out INativeBookmarkManager manager);
        }

        [ComImport, Guid("D9F127B8-5D54-418c-9399-E3A2D850D983"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface INativeBookmarkManager
        {
            [PreserveSig] int CreateItem(int zeroBasedLine, [MarshalAs(UnmanagedType.Interface)] IVsTextLines? buffer,
                [MarshalAs(UnmanagedType.LPWStr)] string? moniker, int bookmarkId,
                [MarshalAs(UnmanagedType.Interface)] out INativeBookmarkItem item);
            [PreserveSig] int RemoveItem([MarshalAs(UnmanagedType.Interface)] IVsTextLineMarker marker);
            [PreserveSig] int ResetCurBookmark();
            [PreserveSig] int WriteUserOptions([MarshalAs(UnmanagedType.Interface)] Microsoft.VisualStudio.OLE.Interop.IStream stream);
            [PreserveSig] int ReadUserOptions([MarshalAs(UnmanagedType.Interface)] Microsoft.VisualStudio.OLE.Interop.IStream stream);
            [PreserveSig] int MoveItem([MarshalAs(UnmanagedType.Interface)] INativeBookmarkItem item,
                [MarshalAs(UnmanagedType.Interface)] INativeBookmarkItem? after, int intoFolder);
        }

        [ComImport, Guid("5B854029-17C5-4fb9-897A-16B40055EF51"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface INativeBookmarkItem
        {
            [PreserveSig] int SetItemHandle(IntPtr handle);
            [PreserveSig] int GetItemHandle(out IntPtr handle);
            [PreserveSig] int NavigateTo();
            [PreserveSig] int GetItemType(out int type);
            [PreserveSig] int GetMarker(out IntPtr borrowedMarker);
            [PreserveSig] int GetID(out int id);
            [PreserveSig] int GetObjList(out IntPtr borrowedItem);
            [PreserveSig] int GetNext(out IntPtr borrowedItem);
            [PreserveSig] int GetChecked(out int value);
            [PreserveSig] int GetText([MarshalAs(UnmanagedType.BStr)] out string name);
            [PreserveSig] int SetText([MarshalAs(UnmanagedType.BStr)] string name);
        }
    }
}
