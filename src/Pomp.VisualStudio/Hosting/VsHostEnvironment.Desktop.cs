using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Pomp.Features;
using Pomp.VisualStudio.Interop;
using static Pomp.VisualStudio.Interop.NativeMethods;
using Keys = System.Windows.Forms.Keys;

namespace Pomp.VisualStudio.Hosting
{
    internal sealed partial class VsHostEnvironment : IDesktopControl
    {
        public DesktopSnapshot Capture(CancellationToken token) => WindowsDesktop.Capture(token);
        public void Input(DesktopSnapshot screen, DesktopInput input, CancellationToken token) => WindowsDesktop.Input(screen, input, token);
    }

    internal static class WindowsDesktop
    {
        // Do not change devenv's process awareness. The monitor rectangles, GDI source and pointer must all use physical pixels.
        private readonly struct PhysicalPixels : IDisposable
        {
            private readonly IntPtr previous;
            public PhysicalPixels()
            {
                previous = SetThreadDpiAwarenessContext((IntPtr)(-3)); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE
                if (previous == IntPtr.Zero) throw new InvalidOperationException("Cannot map the desktop to physical pixels.");
            }
            public void Dispose() => SetThreadDpiAwarenessContext(previous);
        }

        private sealed class ScreenState
        {
            public readonly List<(IntPtr Id, Rectangle Bounds, uint DpiX, uint DpiY)> Monitors = ReadMonitors();
            public readonly Rectangle Bounds;
            private readonly IntPtr window = GetForegroundWindow();
            private readonly IntPtr focus;
            private readonly uint threadId, processId;
            private readonly Rectangle windowBounds;
            private readonly List<(IntPtr Handle, Rectangle Bounds)> windows = new List<(IntPtr, Rectangle)>();

            public ScreenState()
            {
                Bounds = Monitors[0].Bounds;
                foreach (var monitor in Monitors) Bounds = Rectangle.Union(Bounds, monitor.Bounds);
                threadId = GetWindowThreadProcessId(window, out processId);
                if (threadId == 0 || !GetWindowRect(window, out var rect)) throw new InvalidOperationException("No active desktop window.");
                windowBounds = rect.Bounds;
                focus = NativeMethods.FocusWithin(window);
                // Save top-level bounds in Z order. Approval may cover the intended target or leave a dialog in front.
                if (!EnumWindows((handle, _) =>
                {
                    if (Visible(handle) && GetWindowRect(handle, out var area) && area.Bounds.IntersectsWith(Bounds))
                        windows.Add((handle, area.Bounds));
                    return true;
                }, IntPtr.Zero)) throw new InvalidOperationException("Cannot determine the desktop window layout.");
            }

            private static List<(IntPtr Id, Rectangle Bounds, uint DpiX, uint DpiY)> ReadMonitors()
            {
                var monitors = new List<(IntPtr, Rectangle, uint, uint)>();
                bool Add(IntPtr monitor, IntPtr dc, ref Rect rect, IntPtr data)
                {
                    if (GetDpiForMonitor(monitor, 0, out var x, out var y) != 0) return false;
                    monitors.Add((monitor, rect.Bounds, x, y));
                    return true;
                }
                // GetCursorPos requires this thread's desktop to be the current input desktop (not a lock or UAC screen).
                if (!GetCursorPos(out _) || !EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Add, IntPtr.Zero) || monitors.Count == 0)
                    throw new InvalidOperationException("The interactive desktop is unavailable.");
                return monitors;
            }

            public void CheckLayout()
            {
                if (!Monitors.SequenceEqual(ReadMonitors()))
                    throw new InvalidOperationException("Display layout or scaling changed. Capture the desktop again.");
            }

            private static bool Visible(IntPtr handle) => IsWindowVisible(handle) && !IsIconic(handle) &&
                DwmGetWindowAttribute(handle, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) == 0 && cloaked == 0;

            private bool SameWindow() => GetWindowThreadProcessId(window, out var pid) == threadId && pid == processId &&
                Visible(window) && IsWindowEnabled(window) && GetWindowRect(window, out var rect) && rect.Bounds == windowBounds;

            public void CheckForeground(DesktopInput? input, CancellationToken token)
            {
                bool keyboard = input?.Action is "key" or "type";
                var current = GetForegroundWindow();
                if (input?.RestoreFocus == true && current != window && SameWindow() && (!keyboard || focus != IntPtr.Zero)
                    && GetWindowThreadProcessId(current, out var pid) != 0 && pid == GetCurrentProcessId() && processId != pid)
                {
                    // Only an explicit approval in this VS can return focus to the exact captured external window.
                    // SetForegroundWindow can be asynchronous across input queues; let the target process activation first.
                    CheckButtons();
                    token.ThrowIfCancellationRequested();
                    if (GetForegroundWindow() != current || !SetForegroundWindow(window) ||
                        SendMessageTimeoutW(window, 0 /* WM_NULL */, UIntPtr.Zero, IntPtr.Zero, 3 /* BLOCK | ABORTIFHUNG */, 250, out _) == IntPtr.Zero)
                        throw new InvalidOperationException("Could not return to the captured window.");
                    CheckLayout();
                }
                if (!SameWindow() || GetForegroundWindow() != window)
                    throw new InvalidOperationException("The foreground window changed. Capture the desktop again.");
                if ((keyboard && focus == IntPtr.Zero) || ((keyboard || input == null) && NativeMethods.FocusWithin(window) != focus))
                    throw new InvalidOperationException("Keyboard focus changed. Capture the desktop again.");
            }

            public void CheckTarget(Point point)
            {
                var target = windows.FirstOrDefault(w => w.Bounds.Contains(point));
                if (target.Handle == IntPtr.Zero || GetAncestor(WindowFromPoint(point), 2 /* GA_ROOT */) != target.Handle ||
                    !IsWindowEnabled(target.Handle) || !GetWindowRect(target.Handle, out var area) || area.Bounds != target.Bounds)
                    throw new InvalidOperationException("The pointer target changed or is covered. Capture the desktop again.");
            }
        }

        public static DesktopSnapshot Capture(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var pixels = new PhysicalPixels();
            var state = new ScreenState();
            var bounds = state.Bounds;
            // Downsample in GDI, without allocating a full-resolution bitmap of every monitor in the VS process.
            double scale = Math.Min(1, Math.Min(3200.0 / Math.Max(bounds.Width, bounds.Height),
                Math.Sqrt(4_000_000.0 / bounds.Width / bounds.Height)));
            int width = Math.Max(1, (int)(bounds.Width * scale)), height = Math.Max(1, (int)(bounds.Height * scale));
            using var image = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(image))
            {
                var destination = graphics.GetHdc();
                try
                {
                    var source = GetDC(IntPtr.Zero);
                    if (source == IntPtr.Zero) throw new InvalidOperationException("Cannot read the desktop.");
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        if (SetStretchBltMode(destination, 4 /* HALFTONE */) == 0 || !SetBrushOrgEx(destination, 0, 0, IntPtr.Zero) ||
                            !StretchBlt(destination, 0, 0, width, height, source, bounds.Left, bounds.Top, bounds.Width, bounds.Height,
                                0x40CC0020 /* SRCCOPY | CAPTUREBLT */))
                            throw new InvalidOperationException("Windows could not capture the desktop.");
                    }
                    finally { ReleaseDC(IntPtr.Zero, source); }
                }
                finally { graphics.ReleaseHdc(destination); }
            }
            state.CheckLayout();
            state.CheckForeground(null, token);
            return Encode(image, state, token);
        }

        private static DesktopSnapshot Encode(Bitmap image, ScreenState state, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var stream = new MemoryStream();
            image.Save(stream, ImageFormat.Jpeg);
            token.ThrowIfCancellationRequested();
            if (stream.Length <= 2 * 1024 * 1024) return new DesktopSnapshot(stream.ToArray(), image.Width, image.Height, state);
            using var smaller = new Bitmap(image, Math.Max(1, image.Width / 2), Math.Max(1, image.Height / 2));
            return Encode(smaller, state, token);
        }

        public static void Input(DesktopSnapshot screen, DesktopInput input, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var pixels = new PhysicalPixels();
            if (!(screen.State is ScreenState state)) throw new InvalidOperationException("Capture the desktop before sending input.");
            state.CheckLayout();
            bool keyboard = input.Action is "type" or "key";
            var point = default(Point);
            var events = input.Action switch
            {
                "type" => UnicodeText(input.Text!),
                "key" => Chord(input.Text!),
                _ => Pointer(state, screen, input, out point),
            };
            state.CheckForeground(input, token);
            if (!keyboard)
            {
                if (!GetClipCursor(out var clip) || !clip.Bounds.Contains(point))
                    throw new InvalidOperationException("The pointer is confined to a different area.");
                if (input.Action != "move") state.CheckTarget(point);
            }
            CheckButtons();
            if (input.Action == "key" && Down((Keys)events[events.Length / 2 - 1].Data.Key.VirtualKey))
                throw new InvalidOperationException("Release the requested key before sending input.");

            // Submit each gesture atomically with its releases. Never repeat a partially inserted gesture, even on cancellation.
            int size = Marshal.SizeOf<InputEvent>();
            token.ThrowIfCancellationRequested();
            int sent = SendInput(events.Length, events, size);
            if (sent == events.Length) return;
            // Chords are [downs..., reversed ups...]. If insertion stopped partway through
            // the downs, skip the remaining downs AND the releases of keys never injected.
            int start = input.Action == "key" ? Math.Max(sent, events.Length - sent) : sent;
            int end = start;
            while (end < events.Length && events[end].IsRelease) end++;
            if (end > start)
            {
                Array.Copy(events, start, events, 0, end - start);
                if (SendInput(end - start, events, size) != end - start)
                    throw new InvalidOperationException("Windows interrupted input and could not release all keys or buttons.");
            }
            throw new InvalidOperationException("Windows blocked or interrupted desktop input.");
        }

        private static bool Down(Keys key) => GetAsyncKeyState((int)key) < 0;

        private static void CheckButtons()
        {
            if (NativeMethods.IsMouseButtonDown() || Down(Keys.ControlKey) || Down(Keys.ShiftKey) || Down(Keys.Menu) || Down(Keys.LWin) || Down(Keys.RWin))
                throw new InvalidOperationException("Release mouse buttons and modifier keys before sending input.");
        }

        private static InputEvent[] Pointer(ScreenState state, DesktopSnapshot screen, DesktopInput input, out Point target)
        {
            var bounds = state.Bounds;
            // Map JPEG pixel centers to physical pixels relative to the virtual origin, which can have negative coordinates.
            int x = (int)((2L * input.X + 1) * bounds.Width / (2L * screen.Width));
            int y = (int)((2L * input.Y + 1) * bounds.Height / (2L * screen.Height));
            var point = new Point(bounds.Left + x, bounds.Top + y);
            if (bounds.Width > 65536 || bounds.Height > 65536 || !state.Monitors.Any(m => m.Bounds.Contains(point)))
                throw new InvalidOperationException("The requested pixel is not reachable on the desktop.");
            target = point;

            // SendInput uses 16-bit absolute coordinates over the *whole* virtual desktop, not the primary display.
            int Absolute(int pixel, int extent) => (int)((pixel * 65536L + 32768 + (extent - 1) / 2) / extent);
            var move = Mouse(0xC001 /* ABSOLUTE | VIRTUALDESK | MOVE */, Absolute(x, bounds.Width), Absolute(y, bounds.Height));
            return input.Action switch
            {
                "move" => new[] { move },
                "click" => new[] { move, Mouse(LeftDown), Mouse(LeftUp) },
                "doubleClick" => new[] { move, Mouse(LeftDown), Mouse(LeftUp), Mouse(LeftDown), Mouse(LeftUp) },
                "rightClick" => new[] { move, Mouse(RightDown), Mouse(RightUp) },
                "scroll" => new[] { move, Mouse(0x0800 /* WHEEL */, wheel: input.Delta * 120) },
                _ => throw new ArgumentException("Unknown pointer action."),
            };
        }

        private static InputEvent[] UnicodeText(string text)
        {
            var events = new InputEvent[2 * text.Length];
            for (int i = 0; i < text.Length; i++)
            {
                // KEYEVENTF_UNICODE takes UTF-16 code units, including both halves of a surrogate pair.
                events[2 * i] = Keyboard(Keys.None, text[i], Unicode);
                events[2 * i + 1] = Keyboard(Keys.None, text[i], Unicode | KeyUp);
            }
            return events;
        }

        private static InputEvent[] Chord(string text)
        {
            var parts = text.Split('+');
            if (parts.Length > 4) throw new ArgumentException("Invalid key chord.");
            var events = new InputEvent[2 * parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                string name = parts[i].Trim().ToUpperInvariant();
                var key = i == parts.Length - 1 ? MainKey(name) : name switch
                {
                    "CTRL" => Keys.ControlKey, "ALT" => Keys.Menu, "SHIFT" => Keys.ShiftKey,
                    _ => throw new ArgumentException("Invalid key modifier."),
                };
                for (int j = 0; j < i; j++)
                    if (events[j].Data.Key.VirtualKey == (ushort)key) throw new ArgumentException("Duplicate key modifier.");
                bool extended = ((int)key >= (int)Keys.PageUp && (int)key <= (int)Keys.Down) || key is Keys.Insert or Keys.Delete;
                uint flags = extended ? 1u /* EXTENDEDKEY */ : 0;
                events[i] = Keyboard(key, 0, flags);
                events[events.Length - 1 - i] = Keyboard(key, 0, flags | KeyUp);
            }
            return events;
        }

        private static Keys MainKey(string name)
        {
            if (name.Length == 1 && name[0] is >= 'A' and <= 'Z' or >= '0' and <= '9') return (Keys)name[0];
            return name switch
            {
                "ENTER" => Keys.Enter, "ESCAPE" => Keys.Escape, "BACKSPACE" => Keys.Back, "DELETE" => Keys.Delete,
                "SPACE" => Keys.Space, "TAB" => Keys.Tab, "HOME" => Keys.Home, "END" => Keys.End,
                "PAGEUP" => Keys.PageUp, "PAGEDOWN" => Keys.PageDown, "UP" => Keys.Up, "DOWN" => Keys.Down,
                "LEFT" => Keys.Left, "RIGHT" => Keys.Right, "INSERT" => Keys.Insert,
                "F1" => Keys.F1, "F2" => Keys.F2, "F3" => Keys.F3, "F4" => Keys.F4,
                "F5" => Keys.F5, "F6" => Keys.F6, "F7" => Keys.F7, "F8" => Keys.F8,
                "F9" => Keys.F9, "F10" => Keys.F10, "F11" => Keys.F11, "F12" => Keys.F12,
                _ => throw new ArgumentException("Unsupported key."),
            };
        }

        private const uint LeftDown = 2, LeftUp = 4, RightDown = 8, RightUp = 16, KeyUp = 2, Unicode = 4;
        private static InputEvent Mouse(uint flags, int x = 0, int y = 0, int wheel = 0) => new InputEvent
        {
            Data = new Payload { Mouse = new MouseInput { X = x, Y = y, Wheel = wheel, Flags = flags } },
        };
        private static InputEvent Keyboard(Keys key, ushort scan, uint flags) => new InputEvent
        {
            Type = 1, Data = new Payload { Key = new KeyInput { VirtualKey = (ushort)key, Scan = scan, Flags = flags } },
        };

        // Keep the native union aligned to pointer size (INPUT is 28 bytes in VS 2017/2019 and 40 in x64 VS).
        [StructLayout(LayoutKind.Sequential)]
        private struct InputEvent
        {
            public int Type;
            public Payload Data;
            public bool IsRelease => Type == 1 ? (Data.Key.Flags & KeyUp) != 0 : (Data.Mouse.Flags & (LeftUp | RightUp)) != 0;
        }
        [StructLayout(LayoutKind.Explicit)]
        private struct Payload
        {
            [FieldOffset(0)] public MouseInput Mouse;
            [FieldOffset(0)] public KeyInput Key;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput { public int X, Y, Wheel; public uint Flags, Time; public IntPtr ExtraInfo; }
        [StructLayout(LayoutKind.Sequential)]
        private struct KeyInput { public ushort VirtualKey, Scan; public uint Flags, Time; public IntPtr ExtraInfo; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            public int Left, Top, Right, Bottom;
            public Rectangle Bounds => Rectangle.FromLTRB(Left, Top, Right, Bottom);
        }

        private delegate bool MonitorProc(IntPtr monitor, IntPtr dc, ref Rect rect, IntPtr data);
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorProc callback, IntPtr data);
        [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
        [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr previous);
        [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr destination, int x, int y, int width, int height,
            IntPtr source, int left, int top, int sourceWidth, int sourceHeight, uint operation);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
        [DllImport("user32.dll")] private static extern bool GetClipCursor(out Rect clip);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
        private delegate bool WindowProc(IntPtr window, IntPtr data);
        [DllImport("user32.dll")] private static extern bool EnumWindows(WindowProc callback, IntPtr data);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
        [DllImport("user32.dll", ExactSpelling = true)] private static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message,
            UIntPtr wParam, IntPtr lParam, uint flags, uint timeout, out UIntPtr result);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] private static extern int SendInput(int count, [In] InputEvent[] events, int size);
    }
}
