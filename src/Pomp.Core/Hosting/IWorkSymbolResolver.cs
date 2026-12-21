using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Pomp.Ui;

namespace Pomp.Hosting
{
    /// <summary>Rebind declarations in one document and project against the caller's authorized text.
    /// Returns fresh coordinates in request order, or null if any declaration is missing, changed or ambiguous.</summary>
    public interface IWorkSymbolResolver
    {
        Task<IReadOnlyList<WorkRange>?> ResolveSymbolsAsync(string root, IReadOnlyList<ComposerPrefillFile> targets, string text, CancellationToken token);
    }
}
