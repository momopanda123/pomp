using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Pomp.VisualStudio.Interop
{
    /// <summary>Small Win32 surface used for focus detection, loader diagnostics and the native Bookmarks tree.</summary>
    internal static class NativeMethods
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GuiThreadInfo
        {
            public int Size;
            public int Flags;
            public IntPtr Active;
            public IntPtr Focus;
            public IntPtr Capture;
            public IntPtr MenuOwner;
            public IntPtr MoveSize;
            public IntPtr CaretWindow;
            public Rect Caret;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsChild(IntPtr parent, IntPtr window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindow(IntPtr window, int command);

        private const int SwHide = 0;
        private const int SwShowNoActivate = 8;

        /// <summary>Hides or shows a native child window without activating it (no-op for a null handle).</summary>
        internal static void SetChildWindowVisible(IntPtr window, bool visible)
        {
            if (window != IntPtr.Zero)
            {
                ShowWindow(window, visible ? SwShowNoActivate : SwHide);
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandleW(string moduleName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetModuleFileNameW(IntPtr module, StringBuilder fileName, uint size);

        [DllImport("user32.dll")]
        private static extern IntPtr GetKeyboardLayout(uint threadId);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKeyExW(uint code, uint mapType, IntPtr layout);

        internal static uint VirtualKeyFromScanCode(uint scanCode, IntPtr layout) =>
            MapVirtualKeyExW(scanCode, 3 /* MAPVK_VSC_TO_VK_EX */, layout);

        /// <summary>
        /// True when the window that currently has keyboard focus (in whichever process owns it, WebView2 renders in a
        /// separate browser process) is <paramref name="container"/> or one of its descendants.
        /// </summary>
        public static bool IsFocusWithin(IntPtr container) => FocusWithin(container) != IntPtr.Zero;

        // The focused Chromium HWND can belong to another thread with a different active keyboard layout from devenv.
        internal static IntPtr FocusedKeyboardLayout(IntPtr container)
        {
            var focus = FocusWithin(container);
            if (focus == IntPtr.Zero) return IntPtr.Zero;
            var thread = GetWindowThreadProcessId(focus, out _);
            return thread != 0 ? GetKeyboardLayout(thread) : IntPtr.Zero;
        }

        [DllImport("imm32.dll")]
        private static extern IntPtr ImmGetDefaultIMEWnd(IntPtr window);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam,
            uint flags, uint timeout, out UIntPtr result);

        private const uint WmImeControl = 0x0283, GetConversion = 1, SetConversion = 2, GetOpen = 5, SetOpen = 6;
        private const int NativeConversion = 1; // IME_CMODE_NATIVE: Hangul on a Korean layout.
        private const int FullShapeConversion = 8; // IME_CMODE_FULLSHAPE: full-width characters (전각).
        internal static bool IsKorean(IntPtr layout) => (layout.ToInt64() & 0xffff) == 0x0412;

        // ImmGetContext cannot address Chromium's cross-thread input context. Use its default
        // IME window, with a bounded send and a fresh foreground check before every operation.
        private static bool ImeControl(IntPtr container, IntPtr layout, uint action, int value, out int answer)
        {
            answer = 0;
            if (!IsKorean(layout)) return false;
            var focus = FocusWithin(container);
            if (focus == IntPtr.Zero) return false;
            var thread = GetWindowThreadProcessId(focus, out _);
            if (thread == 0 || layout != GetKeyboardLayout(thread)) return false;
            var ime = ImmGetDefaultIMEWnd(focus);
            if (ime == IntPtr.Zero || FocusWithin(container) != focus ||
                SendMessageTimeoutW(ime, WmImeControl, (UIntPtr)action, (IntPtr)value,
                    0x0003 /* SMTO_BLOCK | SMTO_ABORTIFHUNG */, 40, out var result) == IntPtr.Zero) return false;
            answer = unchecked((int)result.ToUInt64());
            return answer >= 0;
        }

        internal static bool HangulEnabled(IntPtr container, IntPtr layout) =>
            ImeControl(container, layout, GetOpen, 0, out var open) && open == 1 &&
            ImeControl(container, layout, GetConversion, 0, out var mode) && (mode & NativeConversion) != 0;

        /// <summary>Clears IME_CMODE_FULLSHAPE on a Korean layout without altering Hangul/Latin mode.</summary>
        internal static void ClearFullShape(IntPtr container, IntPtr layout)
        {
            if (ImeControl(container, layout, GetConversion, 0, out var mode) && (mode & FullShapeConversion) != 0)
                ImeControl(container, layout, SetConversion, mode & ~FullShapeConversion, out _);
        }

        internal static void RestoreHangul(IntPtr container, IntPtr layout)
        {
            if (!ImeControl(container, layout, GetOpen, 0, out var open)) return;
            if (open == 0 && !ImeControl(container, layout, SetOpen, 1, out _)) return;
            if (ImeControl(container, layout, GetConversion, 0, out var mode) &&
                ((mode & NativeConversion) == 0 || (mode & FullShapeConversion) != 0))
                ImeControl(container, layout, SetConversion, (mode | NativeConversion) & ~FullShapeConversion, out _);
        }

        internal static IntPtr FocusWithin(IntPtr container)
        {
            if (container == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            var info = new GuiThreadInfo { Size = Marshal.SizeOf(typeof(GuiThreadInfo)) };

            // Thread id 0 = the foreground thread (the one that owns the focus window).
            if (!GetGUIThreadInfo(0, ref info) || info.Focus == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            return info.Focus == container || IsChild(container, info.Focus) ? info.Focus : IntPtr.Zero;
        }

        /// <summary>Full path of a module already loaded in this process, or null.</summary>
        public static string? GetLoadedModulePath(string moduleName)
        {
            var handle = GetModuleHandleW(moduleName);
            if (handle == IntPtr.Zero)
            {
                return null;
            }

            var buffer = new StringBuilder(1024);
            return GetModuleFileNameW(handle, buffer, (uint)buffer.Capacity) > 0 ? buffer.ToString() : moduleName;
        }

        // ---- Bookmarks window tree (a native SysTreeView32 owned by the UI thread) ----------------------------------

        private delegate bool EnumWindowsProc(IntPtr window, IntPtr param);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumThreadWindows(uint threadId, EnumWindowsProc callback, IntPtr param);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr param);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr window, StringBuilder name, int count);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageW(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageW(IntPtr window, int message, IntPtr wParam, ref TreeViewItem item);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW", ExactSpelling = true)]
        private static extern IntPtr GetTreeItem(IntPtr window, int message, IntPtr wParam, [In, Out] ref TreeViewItem item);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct TreeViewItem
        {
            public uint Mask;
            public IntPtr Item;
            public uint State;
            public uint StateMask;
            [MarshalAs(UnmanagedType.LPWStr)] public string? Text;
            public int TextMax;
            public int Image;
            public int SelectedImage;
            public int Children;
            public IntPtr Param;
        }

        private const int TvmGetNextItem = 0x110A, TvmSelectItem = 0x110B, TvmSetItemW = 0x113F;
        private const int TvmGetItemW = 0x113E, TvmGetEditControl = 0x110F;
        private const int TvgnRoot = 0, TvgnNext = 1, TvgnParent = 3, TvgnChild = 4, TvgnCaret = 9;
        private const uint TvifText = 1, TvifParam = 4, TvifState = 8, TvisSelected = 2;

        /// <summary>
        /// The tree view of this (UI) thread that holds <paramref name="item"/>, or zero. Items are matched by walking each tree
        /// with its own handles, so a handle from another tree is never passed to a tree that does not own it.
        /// </summary>
        internal static IntPtr FindTreeViewContaining(IntPtr item)
        {
            if (item == IntPtr.Zero) return IntPtr.Zero;
            var found = IntPtr.Zero;
            var name = new StringBuilder(32);
            bool Visit(IntPtr window, IntPtr param)
            {
                name.Clear();
                if (GetClassNameW(window, name, name.Capacity) > 0 && name.ToString() == "SysTreeView32" && TreeContains(window, item)) found = window;
                return found == IntPtr.Zero;
            }
            EnumThreadWindows(GetCurrentThreadId(), (top, param) =>
            {
                Visit(top, param);
                if (found == IntPtr.Zero) EnumChildWindows(top, Visit, IntPtr.Zero);
                return found == IntPtr.Zero;
            }, IntPtr.Zero);
            return found;
        }

        internal static bool TreeContains(IntPtr tree, IntPtr item)
        {
            foreach (var node in TreeItems(tree))
                if (node == item) return true;
            return false;
        }

        internal static bool IsTreeRoot(IntPtr tree, IntPtr item) =>
            SendMessageW(tree, TvmGetNextItem, (IntPtr)TvgnParent, item) == IntPtr.Zero;

        internal static bool IsEditingTreeLabel(IntPtr tree) =>
            SendMessageW(tree, TvmGetEditControl, IntPtr.Zero, IntPtr.Zero) != IntPtr.Zero;

        /// <summary>A caret alone does not prove an exclusive selection; other rows can also be selected.</summary>
        internal static bool IsOnlyTreeSelection(IntPtr tree, IntPtr item, IntPtr itemData)
        {
            if (GetTreeSelection(tree) != item || IsEditingTreeLabel(tree)) return false;
            var found = false;
            foreach (var node in TreeItems(tree))
            {
                var data = new TreeViewItem { Mask = TvifState | TvifParam, StateMask = TvisSelected, Item = node };
                if (GetTreeItem(tree, TvmGetItemW, IntPtr.Zero, ref data) == IntPtr.Zero) return false;
                if ((data.State & TvisSelected) == 0) continue;
                if (node != item || data.Param != itemData) return false;
                found = true;
            }
            return found;
        }

        internal static IntPtr TreeItemData(IntPtr tree, IntPtr item)
        {
            var data = new TreeViewItem { Mask = TvifParam, Item = item };
            return GetTreeItem(tree, TvmGetItemW, IntPtr.Zero, ref data) == IntPtr.Zero ? IntPtr.Zero : data.Param;
        }

        private static IEnumerable<IntPtr> TreeItems(IntPtr tree)
        {
            var pending = new Stack<IntPtr>();
            for (var node = SendMessageW(tree, TvmGetNextItem, (IntPtr)TvgnRoot, IntPtr.Zero); node != IntPtr.Zero; node = SendMessageW(tree, TvmGetNextItem, (IntPtr)TvgnNext, node))
                pending.Push(node);
            while (pending.Count > 0)
            {
                var node = pending.Pop();
                yield return node;
                for (var child = SendMessageW(tree, TvmGetNextItem, (IntPtr)TvgnChild, node); child != IntPtr.Zero; child = SendMessageW(tree, TvmGetNextItem, (IntPtr)TvgnNext, child))
                    pending.Push(child);
            }
        }

        internal static IntPtr GetTreeSelection(IntPtr tree) => SendMessageW(tree, TvmGetNextItem, (IntPtr)TvgnCaret, IntPtr.Zero);

        /// <summary>Selects a tree item (selection only: the tree does not take keyboard focus).</summary>
        internal static void SelectTreeItem(IntPtr tree, IntPtr item) => SendMessageW(tree, TvmSelectItem, (IntPtr)TvgnCaret, item);

        internal static void SetTreeItemText(IntPtr tree, IntPtr item, string text)
        {
            var data = new TreeViewItem { Mask = TvifText, Item = item, Text = text };
            SendMessageW(tree, TvmSetItemW, IntPtr.Zero, ref data);
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetFocus();

        [DllImport("user32.dll")]
        private static extern IntPtr SetFocus(IntPtr window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindow(IntPtr window);

        /// <summary>The window with keyboard focus in this thread's input state (zero when none).</summary>
        internal static IntPtr GetFocusedWindow() => GetFocus();

        /// <summary>Gives keyboard focus back to <paramref name="window"/> when it still exists and lost it.</summary>
        internal static void RestoreFocus(IntPtr window)
        {
            if (window != IntPtr.Zero && GetFocus() != window && IsWindow(window)) SetFocus(window);
        }

        [DllImport("user32.dll")]
        internal static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        internal static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool IsWindowEnabled(IntPtr window);

        [DllImport("user32.dll")]
        internal static extern short GetAsyncKeyState(int virtualKey);

        [DllImport("kernel32.dll")]
        internal static extern uint GetCurrentProcessId();

        /// <summary>
        /// True when this process owns the foreground window and <paramref name="mainWindow"/> takes input: Visual Studio is the
        /// active application and no modal dialog is open over it.
        /// </summary>
        internal static bool IsActiveAndModeless(IntPtr mainWindow)
        {
            var foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero || mainWindow == IntPtr.Zero) return false;
            GetWindowThreadProcessId(foreground, out var processId);
            return processId == GetCurrentProcessId() && IsWindowEnabled(mainWindow);
        }

        // VK_LBUTTON, VK_RBUTTON, VK_MBUTTON, VK_XBUTTON1, VK_XBUTTON2.
        private static readonly int[] MouseButtons = { 0x01, 0x02, 0x04, 0x05, 0x06 };

        /// <summary>True while a mouse button is physically held (a window activated now was clicked).</summary>
        internal static bool IsMouseButtonDown()
        {
            foreach (var key in MouseButtons)
            {
                if ((GetAsyncKeyState(key) & 0x8000) != 0) return true;
            }

            return false;
        }

        /// <summary>True while Ctrl is physically held (Ctrl+Tab, Ctrl+Alt+L and similar window switches).</summary>
        internal static bool IsCtrlDown() => (GetAsyncKeyState(0x11) & 0x8000) != 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct CursorPoint { public int X; public int Y; }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out CursorPoint point);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(CursorPoint point);

        [DllImport("user32.dll")]
        internal static extern IntPtr GetAncestor(IntPtr window, uint flags);

        /// <summary>
        /// True when the mouse pointer is over <paramref name="topLevel"/> itself (its root window), not over another top-level window
        /// such as a dialog in front of it: a click there was on Visual Studio's own windows.
        /// </summary>
        internal static bool IsCursorOver(IntPtr topLevel)
        {
            if (topLevel == IntPtr.Zero || !GetCursorPos(out var point)) return false;
            var window = WindowFromPoint(point);
            return window != IntPtr.Zero && GetAncestor(window, 2) == topLevel; // GA_ROOT
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LastInputInfo { public uint Size; public uint Time; }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetLastInputInfo(ref LastInputInfo info);

        /// <summary>How long ago the user last pressed a key or used the mouse, in any application (long when it cannot be read).</summary>
        internal static TimeSpan SinceLastInput()
        {
            var info = new LastInputInfo { Size = (uint)Marshal.SizeOf(typeof(LastInputInfo)) };
            if (!GetLastInputInfo(ref info)) return TimeSpan.MaxValue;
            return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time));
        }
    }
}
