// Windows: dotnet run --project tests/ChatImeRouting. By default, no browser, focus changes or injected keys.
// Optional -- --webview runs the native focus return test on a Korean desktop after the WebUI build.
// Pass -- --require-hangul to require an already-loaded layout mapping a physical modifier to the Hangul switch.
// Use -p:WebViewSdkDir=<absolute folder> to check a particular IDE's WPF/Core wrapper pair instead of the shipped SDK.
using System;
using System.Runtime.InteropServices;
using System.Windows.Input;
using Microsoft.Web.WebView2.Wpf;
using Pomp.VisualStudio.Interop;
using Pomp.VisualStudio.ToolWindow;
using Owner = Pomp.VisualStudio.ToolWindow.ChatWebViewKeys.KeyOwner;

internal static class Program
{
    [DllImport("user32.dll")]
    private static extern int GetKeyboardLayoutList(int count, [Out] IntPtr[]? layouts);

    private static void Check(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
    }

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length == 1 && (args[0] == "--webview" || args[0] == "--popup"))
        {
            try { FocusReturn.Run(args[0] == "--popup"); }
            catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
            return;
        }
        // Instantiate the actual WPF wrapper without creating an HWND or a runtime. The handler must bind on the
        // same instance that owns the controller; otherwise RemoveHandler would leave the lossy original in place.
        using (var view = new WebView2())
        {
            var member = ChatWebViewKeys.ControllerMember(view, 1) ?? throw new Exception("No SDK controller property");
            var forwarder = ChatWebViewKeys.WpfForwarder(member.Owner);
            Check(forwarder != null && ReferenceEquals(forwarder.Target, member.Owner), "SDK accelerator bridge not found");
            Console.WriteLine($"WPF {typeof(WebView2).Assembly.GetName().Version}: {member.Owner.GetType().Name}.{forwarder!.Method.Name}");
        }

        const ModifierKeys none = ModifierKeys.None, ctrl = ModifierKeys.Control, shift = ModifierKeys.Shift,
            ctrlShift = ctrl | shift, alt = ModifierKeys.Alt, win = ModifierKeys.Windows;
        void Keys(Owner owner, ModifierKeys modifiers, params uint[] keys)
        {
            foreach (uint vk in keys)
                Check(ChatWebViewKeys.OwnerOf(vk, modifiers) == owner, $"Expected {owner} for {modifiers}+VK_{vk:X}");
        }

        foreach (var modifiers in new[] { none, ctrl, shift, ctrlShift, alt, ctrl | alt, win })
        {
            Keys(Owner.WebView, modifiers, 0x15, 0x16, 0x19, 0x1a, 0x1c, 0x1d, 0x1e, 0x1f, 0xe5);
            Keys(Owner.KeyboardLayout, modifiers, 0x11, 0xa3, 0x12, 0xa5);
            Keys(Owner.Wpf, modifiers, 0xa2, 0xa4, 0x74, 0x1b, 0x0d, 'B', 'K'); // LeftCtrl/Alt, F5, Esc, Enter, build/chord prefix
        }
        foreach (var modifiers in new[] { none, shift, ctrl, ctrlShift })
            Keys(Owner.WebView, modifiers, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28); // End, Home and all four arrows
        foreach (var modifiers in new[] { none, shift })
        {
            Keys(Owner.WebView, modifiers, 0x21, 0x22, 0x2e, 0x08); // page up/down, delete, backspace
            Keys(Owner.Wpf, modifiers, 'A', 'C', 'X', 'V', 'Z', 'Y');
        }
        Keys(Owner.WebView, ctrl, 'A', 'C', 'X', 'V', 'Z', 'Y', 0x2d, 0x2e, 0x08);
        Keys(Owner.WebView, ctrlShift, 'V', 'Z');
        Keys(Owner.WebView, shift, 0x2d, 0x79); // Shift+Insert and Shift+F10
        Keys(Owner.WebView, none, 0x5d); // context menu
        Keys(Owner.Wpf, ctrl, 0x21, 0x22, 0x09); // IDE tab switching
        Keys(Owner.Wpf, none, 0x2d, 0x79, 0x20);
        Keys(Owner.Wpf, ctrlShift, 'A', 'C', 'X', 'Y', 0x2d, 0x2e, 0x08, 0x21, 0x22);
        foreach (var modifiers in new[] { alt, alt | shift, ctrl | alt, ctrlShift | alt, win, win | ctrl, win | shift })
            Keys(Owner.Wpf, modifiers, 'A', 'V', 'Z', 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2d, 0x2e, 0x79);

        var memory = new ChatIme();
        var ko = (IntPtr)0x04120412;
        memory.Remember(ko, true);
        Check(memory.CanResume(ko), "A Korean composition lost its Hangul input mode on application return.");
        Check(!memory.CanResume(IntPtr.Zero) && !memory.CanResume((IntPtr)0x04090409) && !memory.CanResume((IntPtr)0x04130412),
            "A pending Hangul restore could escape to another layout or an unfocused window.");
        memory.Observe("latin", IntPtr.Zero);
        Check(!memory.CanResume(ko), "Typing English before leaving must supersede the earlier composition.");
        memory.Remember(ko, true);
        memory.Remember(ko, false);
        Check(!memory.CanResume(ko), "An explicit 한/영 switch was undone.");
        memory.Observe("hangul", IntPtr.Zero);
        Check(memory.CanResume(ko), "A composition delivered just after foreground loss forgot the composer's layout.");
        memory.Remember((IntPtr)0x04110411, true);
        Check(!memory.CanResume((IntPtr)0x04110411), "Non-Korean input was changed.");

        memory.Remember(ko, true);
        memory.Observe("halfwidth", IntPtr.Zero);
        Check(memory.CanResume(ko), "Half-width recovery without focus must not forget the composer's Korean layout.");
        Check(ChatWebViewKeys.SuppressFullShapeToggle(0xbb, alt, ko), "Korean Alt+= must be suppressed to avoid accidental full-width mode.");
        Check(ChatWebViewKeys.SuppressFullShapeToggle(0xbb, alt | shift, ko), "Korean Alt+Shift+= must be suppressed.");
        Check(!ChatWebViewKeys.SuppressFullShapeToggle(0xbb, ctrl | alt, ko), "Ctrl+Alt+= must not be treated as full-width toggle.");
        Check(!ChatWebViewKeys.SuppressFullShapeToggle(0xbb, alt, (IntPtr)0x04090409), "English layout Alt+= must not be suppressed.");
        Check(!ChatWebViewKeys.SuppressFullShapeToggle(0xbb, alt, (IntPtr)0x04110411), "Japanese layout Alt+= must not be suppressed.");
        Check(!ChatWebViewKeys.SuppressFullShapeToggle('A', alt, ko), "Unrelated Alt shortcut must not be suppressed.");

        const int extendedAlt = 0x01380001, extendedControl = 0x011d0001, leftAlt = 0x00380001;
        Check(!ChatWebViewKeys.IsImeScanCode(extendedAlt, IntPtr.Zero), "Unknown layout claimed Right Alt");
        var layouts = new IntPtr[GetKeyboardLayoutList(0, null)];
        int count = GetKeyboardLayoutList(layouts.Length, layouts);
        Check(count > 0, "No active Windows keyboard layouts to test");
        bool sawHangul = false;
        for (int i = 0; i < count; i++)
        {
            var layout = layouts[i];
            Check(!ChatWebViewKeys.IsImeScanCode(0, layout), "Missing scan code claimed a modifier");
            void Physical(int keyData, uint scan)
            {
                // Translate the independently specified full E0 scan with the actual installed Windows layout.
                uint mapped = NativeMethods.VirtualKeyFromScanCode(scan, layout);
                bool isIme = mapped is (>= 0x15 and <= 0x1a) or (>= 0x1c and <= 0x1f) or 0xe5;
                Check(ChatWebViewKeys.IsImeScanCode(keyData, layout) == isIme, $"Wrong key-down route: HKL={layout:X}, scan={scan:X}, VK={mapped:X}");
                Check(ChatWebViewKeys.IsImeScanCode(keyData | unchecked((int)0xc0000000), layout) == isIme, "Key-up changed owner");
                Console.WriteLine($"HKL={layout.ToInt64():X} scan={scan:X} -> VK={mapped:X} ({(isIme ? "WebView" : "WPF")})");
                sawHangul |= mapped == 0x15;
            }
            Physical(extendedAlt, 0xe038);
            Physical(extendedControl, 0xe01d);
            Physical(leftAlt, 0x38);
        }
        if (Array.IndexOf(args, "--require-hangul") >= 0) Check(sawHangul, "No loaded layout maps the tested physical keys to VK_HANGUL");
        Console.WriteLine("PASS: SDK bridge binding, editing/shortcut ownership and active native scan mappings. Physical IME composition not exercised.");
    }
}
