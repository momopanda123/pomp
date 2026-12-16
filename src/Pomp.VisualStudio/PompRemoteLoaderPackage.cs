using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Pomp.Hosting;
using Pomp.VisualStudio.Hosting;
using Task = System.Threading.Tasks.Task;

namespace Pomp.VisualStudio
{
    /// <summary>The value of this service is <see cref="Composition.PompServices"/>; asking for it loads <see cref="PompPackage"/> in the background.</summary>
    [Guid(PompGuids.ServicesServiceGuidString)]
    internal interface SPompServices
    {
    }

    /// <summary>
    /// Messenger remote control (docs/remote-channels.md) must take messages without the chat window. <see cref="PompPackage"/> has no
    /// auto-load, so this small package loads in the background whenever a solution is open, reads whether the user has an enabled
    /// messenger connection and only then loads POMP, whose services start the conversation host. Without a connection it does nothing else.
    /// </summary>
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [ProvideAutoLoad(VSConstants.UICONTEXT.SolutionExists_string, PackageAutoLoadFlags.BackgroundLoad)]
    [Guid(PompGuids.RemoteLoaderPackageGuidString)]
    public sealed class PompRemoteLoaderPackage : AsyncPackage
    {
        /// <inheritdoc />
        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await base.InitializeAsync(cancellationToken, progress);
            // A background load runs here off the UI thread: the file read never blocks Visual Studio.
            if (!PompConversationHost.HasEnabledRemoteConnectors(VsHostEnvironment.ResolveDataDirectory())) return;
            // Visual Studio is shutting down (or the load was abandoned): do not load POMP now.
            if (cancellationToken.IsCancellationRequested) return;
            // POMP's services start the host themselves when they see the connection (PompServices.StartRemoteChannelsIfConfigured).
            await GetServiceAsync(typeof(SPompServices));
        }
    }
}
