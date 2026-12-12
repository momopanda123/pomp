// Opt-in: run after building the WebUI, on an interactive Windows desktop with the Korean keyboard active.
// Uses its own WebView2 and a separate short-lived foreground process. No input is injected into other apps.
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Web.Script.Serialization;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Pomp.VisualStudio.Interop;
using Pomp.VisualStudio.ToolWindow;

internal static class FocusReturn
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("imm32.dll")] static extern IntPtr ImmGetDefaultIMEWnd(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr SendMessageW(IntPtr window, int message, IntPtr p, IntPtr data);
    private static async Task Until(Func<bool> ready, string failure)
    {
        var clock = Stopwatch.StartNew();
        while (!ready())
        {
            if (clock.ElapsedMilliseconds > 6000) throw new InvalidOperationException(failure);
            await Task.Delay(25);
        }
    }
    private sealed class Frame
    {
        public string type { get; set; } = "";
        public Payload payload { get; set; } = new Payload();
    }
    private sealed class Payload { public string action { get; set; } = ""; }

    internal static void Run(bool popup)
    {
        var app = new Application();
        var window = new Window { Width = 425, Height = 320, Title = popup ? "IME focus switch" : "POMP · IME test" };
        async Task ActivateAsync()
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            if (GetForegroundWindow() == hwnd) return;
            // WPF can report IsActive while Windows still has the terminal in front.
            await Task.Run(() => System.Windows.Automation.AutomationElement.FromHandle(hwnd).SetFocus());
            await Until(() => GetForegroundWindow() == hwnd, "The test window could not get foreground focus.");
        }
        if (popup)
        {
            window.Loaded += async (_, __) =>
            {
                try { await ActivateAsync(); await Task.Delay(500); }
                finally { window.Close(); }
            };
            app.Run(window); return;
        }
        var view = new WebView2(); window.Content = view;
        var profile = Path.Combine(Path.GetTempPath(), "pomp-ime-" + Guid.NewGuid().ToString("N"));
        Exception? failed = null;
        window.Loaded += async (_, __) =>
        {
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(null, profile);
                await view.EnsureCoreWebView2Async(env);
                var core = view.CoreWebView2;
                var memory = new ChatIme(); var last = ""; var resumes = 0;
                var json = new JavaScriptSerializer();
                var ready = new TaskCompletionSource<bool>();
                core.WebMessageReceived += (sender, args) =>
                {
                    var frame = json.Deserialize<Frame>(args.WebMessageAsJson);
                    if (frame.type == "ui/ready") ready.TrySetResult(true);
                    if (frame.type != "ui/composerIme") return;
                    var action = frame.payload.action;
                    memory.Observe(action, view.Handle);
                    if (action == "resume") resumes++;
                    last = action;
                };
                var dist = Path.GetFullPath("src/Pomp.WebUI/dist");
                if (!File.Exists(Path.Combine(dist, "index.html"))) throw new InvalidOperationException("Build WebUI first and run from the repo root.");
                core.SetVirtualHostNameToFolderMapping("pomp.example", dist, CoreWebView2HostResourceAccessKind.DenyCors);
                core.NavigationCompleted += (_, navigation) =>
                {
                    if (!navigation.IsSuccess) ready.TrySetException(new InvalidOperationException(navigation.WebErrorStatus.ToString()));
                };
                core.Navigate("https://pomp.example/index.html");
                if (await Task.WhenAny(ready.Task, Task.Delay(TimeSpan.FromSeconds(20))) != ready.Task)
                    throw new InvalidOperationException("WebView startup timed out: " + await core.ExecuteScriptAsync("[location.href, document.readyState, document.body?.innerText.slice(0,200)]"));
                await ready.Task;
                core.PostWebMessageAsJson("{\"type\":\"bridge/state\",\"payload\":{\"state\":\"running\"}}");
                core.PostWebMessageAsJson("{\"type\":\"session/info\",\"payload\":{\"sessionId\":\"test\",\"workingDirectory\":\"C:/ime\"}}");
                await ActivateAsync(); view.Focus();
                await core.ExecuteScriptAsync("const focusReady=()=>{const el=document.querySelector('[data-pomp-composer]:not(:disabled)'); if(el)el.focus(); else requestAnimationFrame(focusReady)}; focusReady()");
                await Until(() => NativeMethods.IsFocusWithin(view.Handle), "The test WebView did not get foreground focus.");
                var layout = NativeMethods.FocusedKeyboardLayout(view.Handle);
                Console.WriteLine($"WebView HKL={layout.ToInt64():X}");
                if (!NativeMethods.IsKorean(layout)) throw new InvalidOperationException("Select the Korean keyboard before running the native focus test.");
                await Until(() => last == "sample", "No initial composer focus.");
                var ime = ImmGetDefaultIMEWnd(NativeMethods.FocusWithin(view.Handle));
                if (ime == IntPtr.Zero) throw new InvalidOperationException("The test window has no default IME.");
                int Control(int code, int data = 0) => SendMessageW(ime, 0x283, (IntPtr)code, (IntPtr)data).ToInt32();
                var originalOpen = Control(5); var originalMode = Control(1);
                try
                {
                    async Task SwitchAsync(bool expectHangul)
                    {
                        var before = resumes;
                        // Simulate an IME reset only on our WebView, never with a system-wide key.
                        Control(2, Control(1) & ~1); Control(6, 0);
                        await Until(() => !NativeMethods.HangulEnabled(view.Handle, layout), "Could not simulate the mode reset.");
                        using (var other = Process.Start(new ProcessStartInfo(typeof(FocusReturn).Assembly.Location, "--popup") { UseShellExecute = false, CreateNoWindow = true }))
                        {
                            await Until(() => !NativeMethods.IsFocusWithin(view.Handle), "Other application did not take focus.");
                            await Until(() => other.HasExited, "Other application did not close.");
                        }
                        await ActivateAsync(); view.Focus();
                        await Until(() => resumes > before && NativeMethods.IsFocusWithin(view.Handle), "The composer did not resume.");
                        if (NativeMethods.HangulEnabled(view.Handle, layout) != expectHangul)
                            throw new InvalidOperationException($"Wrong IME state after application return (expected Hangul={expectHangul}).");
                    }

                    NativeMethods.RestoreHangul(view.Handle, layout);
                    await Until(() => NativeMethods.HangulEnabled(view.Handle, layout), "Korean IME did not open for the WebView.");
                    memory.Observe("sample", view.Handle);
                    await SwitchAsync(true);
                    await core.CallDevToolsProtocolMethodAsync("Input.imeSetComposition", "{\"text\":\"한\",\"selectionStart\":1,\"selectionEnd\":1}");
                    await Until(() => last == "hangul", "No Hangul preedit.");
                    await SwitchAsync(true);
                    await core.CallDevToolsProtocolMethodAsync("Input.insertText", "{\"text\":\"a\"}");
                    await Until(() => last == "latin", "No English input.");
                    await SwitchAsync(false);
                    Console.WriteLine("PASS: WebView2 Hangul before typing, Hangul during composition and intentional Latin input survived external process focus changes.");
                }
                finally
                {
                    if (NativeMethods.IsFocusWithin(view.Handle)) { Control(2, originalMode); Control(6, originalOpen); }
                }
            }
            catch (Exception error) { failed = error; }
            finally { view.Dispose(); window.Close(); }
        };
        app.Run(window);
        for (var i = 0; i < 25 && Directory.Exists(profile); i++)
        {
            try { Directory.Delete(profile, true); }
            catch (IOException) { System.Threading.Thread.Sleep(100); }
            catch (UnauthorizedAccessException) { System.Threading.Thread.Sleep(100); }
        }
        if (failed != null) throw new InvalidOperationException("WebView2 focus test failed.", failed);
    }
}
