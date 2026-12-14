using System;
using System.Windows.Threading;
using Microsoft.VisualStudio.Shell;
using Pomp.Diagnostics;
using Pomp.VisualStudio.Composition;
using Task = System.Threading.Tasks.Task;

namespace Pomp.VisualStudio.Interop
{
    internal static class UiDispatch
    {
        // Menu generation and editor layout already run on the UI thread. Finish this pass
        // before the callback, without losing its position relative to layout and input.
        internal static void Defer(DispatcherPriority priority, string operation, Action callback)
        {
            var services = PompServices.Current;
            InvokeAsync().Forget((IPompLogger?)services?.Logger ?? NullPompLogger.Instance, operation);

            async Task InvokeAsync()
            {
                await (services?.JoinableTaskFactory ?? ThreadHelper.JoinableTaskFactory).SwitchToMainThreadAsync();
                await Dispatcher.Yield(priority);
                callback();
            }
        }
    }
}
