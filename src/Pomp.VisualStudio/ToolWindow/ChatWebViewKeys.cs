using System;
using System.Reflection;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Pomp.VisualStudio.Interop;

namespace Pomp.VisualStudio.ToolWindow
{
    /// <summary>Keep native editing keys out of the docking shell, without swallowing them in the browser.</summary>
    internal static class ChatWebViewKeys
    {
        private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        internal static Action? Attach(WebView2 view, out string? warning)
        {
            warning = null;
            var member = ControllerMember(view, 1);
            if (member == null || !(member.Value.Property.GetValue(member.Value.Owner) is CoreWebView2Controller controller))
            {
                warning = "The WebView2 controller was not found: editing keys follow normal Visual Studio routing.";
                return null;
            }

            // The WPF SDK's accelerator handler creates KeyEventArgs from the VK *alone*, raises a routed event,
            // then sets native Handled. Once set, Chromium can resume immediately; resetting it in a later handler
            // cannot undo a VS menu/focus change. Filter before this bridge, not after it. No event backing fields,
            // other subscribers, thread hooks, message dispatch or IME state are touched.
            var forward = WpfForwarder(member.Value.Owner);
            if (forward == null)
            {
                // A later subscriber cannot undo a handled preview event. Leave an unfamiliar SDK intact.
                warning = "Unknown WebView2 keyboard bridge: editing keys follow normal Visual Studio routing.";
                return null;
            }

            EventHandler<CoreWebView2AcceleratorKeyPressedEventArgs> route = (sender, e) =>
            {
                var modifiers = CurrentModifiers();
                if (e.VirtualKey == 0xbb && (modifiers & ModifierKeys.Alt) != 0 &&
                    SuppressFullShapeToggle(e.VirtualKey, modifiers, NativeMethods.FocusedKeyboardLayout(view.Handle)))
                {
                    e.Handled = true;
                    return;
                }
                switch (OwnerOf(e.VirtualKey, modifiers))
                {
                    case KeyOwner.WebView:
                    case KeyOwner.KeyboardLayout when IsImeScanCode(e.KeyEventLParam, NativeMethods.FocusedKeyboardLayout(view.Handle)):
                        return;
                }
                forward(sender, e);
            };
            controller.AcceleratorKeyPressed += route;
            controller.AcceleratorKeyPressed -= forward;
            return () =>
            {
                controller.AcceleratorKeyPressed += forward;
                controller.AcceleratorKeyPressed -= route;
            };
        }

        // 1.0.1245 / 1.0.1901 attach this method on WebView2; newer IDE SDKs attach it on WebView2Base.
        internal static EventHandler<CoreWebView2AcceleratorKeyPressedEventArgs>? WpfForwarder(object owner) =>
            Delegate.CreateDelegate(typeof(EventHandler<CoreWebView2AcceleratorKeyPressedEventArgs>), owner,
                "CoreWebView2Controller_AcceleratorKeyPressed", ignoreCase: false, throwOnBindFailure: false)
                as EventHandler<CoreWebView2AcceleratorKeyPressedEventArgs>;

        internal static (object Owner, PropertyInfo Property)? ControllerMember(object owner, int depth)
        {
            foreach (var property in owner.GetType().GetProperties(Members))
                if (property.PropertyType == typeof(CoreWebView2Controller) && property.GetIndexParameters().Length == 0)
                    return (owner, property);
            if (depth > 0)
                foreach (var field in owner.GetType().GetFields(Members))
                    if (field.FieldType.Assembly == typeof(WebView2).Assembly && field.GetValue(owner) is object inner &&
                        ControllerMember(inner, depth - 1) is { } found) return found;
            return null;
        }

        // VK_KANA/HANGUL through VK_IME_OFF; VK_CONVERT through VK_MODECHANGE; VK_PROCESSKEY.
        private static bool IsImeKey(uint key) => key is (>= 0x15 and <= 0x1a) or (>= 0x1c and <= 0x1f) or 0xe5;

        // Only a modifier *key event* can be an IME alias, and only if the focused layout maps its scan to IME.
        internal enum KeyOwner { Wpf, WebView, KeyboardLayout }

        private static ModifierKeys CurrentModifiers()
        {
            // Use the message queue's keyboard state, not GetAsyncKeyState (which can be ahead of the event).
            // WPF Keyboard.Modifiers reports Ctrl/Shift/Alt but not the Windows keys.
            var modifiers = Keyboard.Modifiers;
            return Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin) ? modifiers | ModifierKeys.Windows : modifiers;
        }

        internal static KeyOwner OwnerOf(uint key, ModifierKeys modifiers)
        {
            if (IsImeKey(key)) return KeyOwner.WebView;
            if (key is 0x12 or 0xa5 or 0x11 or 0xa3) return KeyOwner.KeyboardLayout; // MENU/RMENU, CONTROL/RCONTROL
            if ((modifiers & (ModifierKeys.Alt | ModifierKeys.Windows)) != 0) return KeyOwner.Wpf;

            // Only this controller's focused WebView gets these accelerators. Leaving them unhandled lets its
            // DOM keydown (including configured shortcuts) and then Chromium's native editing run exactly once.
            const ModifierKeys ctrl = ModifierKeys.Control, shift = ModifierKeys.Shift;
            bool editing = KeyInterop.KeyFromVirtualKey((int)key) switch
            {
                Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End => true, // caret, word, range, document
                Key.PageUp or Key.PageDown => modifiers is ModifierKeys.None or shift, // Ctrl+PageUp/Down switches tabs
                Key.Delete or Key.Back => modifiers is ModifierKeys.None or ctrl or shift,
                Key.Insert => modifiers is ctrl or shift, // copy / paste
                Key.A or Key.C or Key.X or Key.Y => modifiers == ctrl,
                Key.V or Key.Z => modifiers == ctrl || modifiers == (ctrl | shift), // plain paste / redo
                Key.Apps => modifiers == ModifierKeys.None,
                Key.F10 => modifiers == shift, // editing context menu, not VS Step Over
                _ => false,
            };
            return editing ? KeyOwner.WebView : KeyOwner.Wpf;
        }

        // Alt+= (VK_OEM_PLUS) toggles Microsoft Korean IME full-width (전각) mode, turning spaces and ASCII into U+3000 / U+FF01..U+FF5E.
        internal static bool SuppressFullShapeToggle(uint key, ModifierKeys modifiers, IntPtr layout) =>
            key == 0xbb &&
            (modifiers & (ModifierKeys.Alt | ModifierKeys.Control | ModifierKeys.Windows)) == ModifierKeys.Alt &&
            NativeMethods.IsKorean(layout);

        internal static bool IsImeScanCode(int keyData, IntPtr layout)
        {
            uint scan = ((uint)keyData >> 16) & 0xff;
            if (layout == IntPtr.Zero || scan == 0) return false;
            if ((keyData & (1 << 24)) != 0) scan |= 0xe000;
            return IsImeKey(NativeMethods.VirtualKeyFromScanCode(scan, layout));
        }
    }
}
