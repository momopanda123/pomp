using System;
using Pomp.VisualStudio.Interop;

namespace Pomp.VisualStudio.ToolWindow
{
    // Keep the input mode, never the preedit text. WebView2 owns an HWND on another thread;
    // the WPF InputMethod on devenv's UI thread isn't the keyboard context that types into it.
    internal sealed class ChatIme
    {
        private IntPtr layout;
        private bool hangul;

        internal void Observe(string action, IntPtr browser)
        {
            if (action == "latin") { hangul = false; return; }
            if (action != "sample" && action != "hangul" && action != "resume" && action != "halfwidth") return;
            var current = NativeMethods.FocusedKeyboardLayout(browser);
            // The application can lose foreground between a composition event and delivery
            // of the page message. Retain the layout sampled on entry, not the other app's.
            if (current == IntPtr.Zero && action == "hangul") current = layout;
            if (action == "resume")
            {
                if (CanResume(current)) NativeMethods.RestoreHangul(browser, current);
                else
                {
                    NativeMethods.ClearFullShape(browser, current);
                    Remember(current, NativeMethods.HangulEnabled(browser, current));
                }
                return;
            }
            NativeMethods.ClearFullShape(browser, current);
            if (action == "halfwidth")
            {
                if (current != IntPtr.Zero) Remember(current, NativeMethods.HangulEnabled(browser, current));
                return;
            }
            Remember(current, action == "hangul" || NativeMethods.HangulEnabled(browser, current));
        }

        // Composition is positive evidence even if the IME does not expose its conversion bits
        // during preedit. Never activate a layout or carry a decision across keyboard changes.
        internal void Remember(IntPtr current, bool native)
        {
            layout = current;
            hangul = native && NativeMethods.IsKorean(current);
        }

        internal bool CanResume(IntPtr current) => hangul && current == layout;
    }
}
