using System;
using System.IO;
using Pomp.Adapters;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;

namespace Pomp.Hosting
{
    // Isolated team runs (docs/architecture.md §8.11): collect one patch per sequential run or per independent member.
    // IsolationResults only writes approved patches to the original workspace.
    public sealed partial class PompSession
    {
        private readonly IsolationResults? _isolationResults;

        // A worker can finish before its parent reports an error, is stopped, or
        // disconnects. Transfer ownership to the turn until it reaches EndTurn.
        private sealed class PendingTeamPatch
        {
            internal readonly string Path, Title, Job, Root, Session;
            internal PendingTeamPatch(string path, string title, string job, string root, string session)
            {
                Path = path;
                Title = title;
                Job = job;
                Root = root;
                Session = session;
            }
        }

        private void DiscardTeamPatch(string path)
        {
            try
            {
                ProjectData.CheckDirectPath(path);
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            {
                _logger.Warn("Could not remove an unpublished pipeline patch: " + ex.Message);
            }
        }

        private IsolationResults CreateIsolationResults(IVsAdapterFactory adapters, IPompHostEnvironment environment) =>
            new IsolationResults(adapters.TextBuffers, environment, _gate, _ui, _logger, (level, message) => PostNotice(level, message),
                async path =>
                {
                    var opened = await AdapterGuard.TryRunAsync(token => adapters.Editor.OpenDocumentAsync(path, null, token), _options.AdapterTimeout, _logger, "open isolation patch", _disposeCts.Token).ConfigureAwait(false);
                    if (!opened.Succeeded || !opened.Value) throw new InvalidOperationException(PompLanguage.Pick("편집기에서 패치를 열지 못했어요: " + path, "Could not open the patch in the editor: " + path));
                });

        /// <summary>The folder holding <c>.git</c> (a directory, or a file for worktrees and submodules) at or above <paramref name="start"/>.</summary>
        internal static string? FindGitRoot(string start)
        {
            if (string.IsNullOrWhiteSpace(start)) return null;
            try
            {
                for (var current = Path.GetFullPath(start); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
                {
                    var marker = Path.Combine(current, ".git");
                    if (Directory.Exists(marker) || File.Exists(marker)) return current;
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException) { }
            return null;
        }
    }
}
