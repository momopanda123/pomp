using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Tools;
using Pomp.Ui;

namespace Pomp.Hosting
{
    /// <summary>Native declaration hits for @# mentions, without turning them into a request scope.</summary>
    public interface IWorkspaceSymbolSearch
    {
        /// <summary>Call populateIndex only for a cold snapshot. Null means no native candidates; an empty list is a completed lookup.</summary>
        Task<List<WorkspaceFileEntry>?> FindSymbolsAsync(string root, string query, int limit, Func<Task> populateIndex, CancellationToken token);
    }

    internal static class WorkspaceSymbolSearch
    {
        internal static async Task<WorkspaceFilesPayload> FindAsync(IWorkspaceSymbolSearch? source, string root,
            string query, int limit, Func<Task<HostToolResult>> searchCode, CancellationToken token)
        {
            // A cold index search also produces ranked code hits. Reuse them only if the
            // IDE had no candidate document; never replace a completed declaration query.
            Task<HostToolResult>? index = null;
            Task PopulateIndex()
            {
                token.ThrowIfCancellationRequested();
                return index ??= searchCode();
            }

            token.ThrowIfCancellationRequested();
            if (source != null)
            {
                var symbols = await source.FindSymbolsAsync(root, query, limit + 1, PopulateIndex, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (symbols != null)
                {
                    var truncated = symbols.Count > limit;
                    if (truncated) symbols.RemoveRange(limit, symbols.Count - limit);
                    return new WorkspaceFilesPayload { Files = symbols, Truncated = truncated };
                }
            }

            var result = await (index ?? searchCode()).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (result.IsError) return new WorkspaceFilesPayload { Error = string.Join(" ", result.Content.Select(c => c.Text)) };
            var hits = result.Details?["hits"] as JArray ?? new JArray();
            return new WorkspaceFilesPayload
            {
                Error = (string?)result.Details?["embeddingQueryNotice"],
                Files = hits.OfType<JObject>().Select(hit =>
                {
                    var path = (string?)hit["path"] ?? "";
                    var symbol = (string?)hit["symbol"];
                    return new WorkspaceFileEntry
                    {
                        FullPath = path, Path = WorkspaceFileSearch.Relative(root, path),
                        Kind = string.IsNullOrWhiteSpace(symbol) ? "code" : "symbol", Symbol = symbol, Line = (int?)hit["startLine"],
                    };
                }).ToList(),
                Truncated = hits.Count >= limit || (bool?)result.Details?["outputLimited"] == true,
            };
        }
    }
}
