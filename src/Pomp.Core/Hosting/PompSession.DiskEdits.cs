using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Internal;
using Pomp.Protocol;

namespace Pomp.Hosting
{
    // Hidden extension messages cover engine disk writes (including a subagent's) outside the VS buffer tools.
    // The hold precedes the write. Each file result carries its call's ID, original bytes and resulting hash.
    public sealed partial class PompSession
    {
        private const string DiskEditPrefix = "pomp-disk-edit:";
        private const string DiskEditHoldTitle = "pomp-disk-edit-hold";

        // The private native worker is not the tab's epoch connection. Its caller validates the live
        // worker and its epoch; all access to its outstanding holds runs on the shared disk-edit queue.
        private sealed class WorkerDiskEdits
        {
            internal WorkerDiskEdits(EditorSessionContext owner) { Owner = owner; }
            internal readonly EditorSessionContext Owner;
            internal readonly Dictionary<Guid, List<string>> Holds = new Dictionary<Guid, List<string>>();
        }

        private void ReleaseWorkerDiskEdits(WorkerDiskEdits worker) =>
            _diskEdits.Enqueue(async () =>
            {
                foreach (var hold in worker.Holds)
                    foreach (var path in hold.Value)
                        await ShowDiskEditAsync(hold.Key, path, null, null, worker.Owner).ConfigureAwait(false);
                worker.Holds.Clear();
            }).Forget(_logger, "releasing worker disk edits");

        private Task ShowDiskEditAsync(Guid id, string path, byte[]? before, byte[]? afterHash, EditorSessionContext owner) =>
            AdapterGuard.TryRunAsync(async token =>
            {
                using (EditorSessionScope.Enter(owner))
                    await _adapters.TextBuffers.ShowDiskEditAsync(id, path, before, afterHash, token).ConfigureAwait(false);
                return true;
            }, _options.AdapterTimeout, _logger, "Live: disk edit", _disposeCts.Token);

        private bool HandleDiskEditNotification(string? message, OmpConnection? origin, WorkerDiskEdits? worker = null)
        {
            if (message == null || !message.StartsWith(DiskEditPrefix, StringComparison.Ordinal)) return false;
            try
            {
                var note = JObject.Parse(message.Substring(DiskEditPrefix.Length));
                if (note["id"]?.Type != JTokenType.String || !Guid.TryParse((string?)note["id"], out var id)
                    || note["path"]?.Type != JTokenType.String) return true;
                var path = (string)note["path"]!;
                lock (_stateLock) if (worker == null && !ReferenceEquals(origin, _epochConnection)) return true;
                var before = note["before"]?.Type == JTokenType.String ? Convert.FromBase64String((string)note["before"]!) : null;
                var afterHash = note["afterHash"]?.Type == JTokenType.String ? Convert.FromBase64String((string)note["afterHash"]!) : null;
                var owner = worker?.Owner ?? EditorSessionContext;
                // The debounce in the editor must see commits in result order, not disk-diff completion order.
                _diskEdits.Enqueue(() =>
                {
                    if (worker != null && worker.Holds.TryGetValue(id, out var paths) && paths.Remove(path) && paths.Count == 0)
                        worker.Holds.Remove(id);
                    return ShowDiskEditAsync(id, path, before, afterHash, owner);
                }).Forget(_logger, "showing a disk edit of " + path);
            }
            catch (Exception ex) when (ex is FormatException || ex is JsonException || ex is InvalidCastException)
            { _logger.Debug("Ignored a malformed disk edit note."); }
            return true;
        }

        /// <summary>The extension's hidden confirm before a file tool writes: hold the open files, then let the call go on.</summary>
        private bool HandleDiskEditHold(ExtensionUiRequestFrame request, OmpConnection? origin, WorkerDiskEdits? worker = null)
        {
            if (request.Method != OmpUiMethods.Confirm || request.Title != DiskEditHoldTitle) return false;
            var owner = worker?.Owner ?? EditorSessionContext;
            _diskEdits.Enqueue(() => HoldDiskEditsAsync(request, origin, owner, worker)).Forget(_logger, "holding files for a disk edit");
            return true;
        }

        private async Task HoldDiskEditsAsync(ExtensionUiRequestFrame request, OmpConnection? origin, EditorSessionContext owner, WorkerDiskEdits? worker)
        {
            try
            {
                var id = Guid.Empty;
                var paths = new List<string>();
                if ((request.Message?.Length ?? 0) <= 200000)
                {
                    var note = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(request.Message ?? string.Empty)));
                    if (Guid.TryParse((string?)note["id"], out id) && note["paths"] is JArray list)
                        foreach (var path in list) if (path.Type == JTokenType.String) paths.Add((string)path!);
                }
                if (paths.Count > 0)
                {
                    if (worker != null) worker.Holds[id] = paths;
                    await AdapterGuard.TryRunAsync(async token =>
                        {
                            using (EditorSessionScope.Enter(owner))
                                await _adapters.TextBuffers.HoldDiskEditAsync(id, paths, token).ConfigureAwait(false);
                            return true;
                        },
                        _options.AdapterTimeout, _logger, "Live: hold files", _disposeCts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is FormatException || ex is JsonException || ex is InvalidCastException)
            { _logger.Debug("Ignored a malformed disk edit hold."); }
            // Always answered: the tool waits for it (the extension also stops waiting after a few seconds).
            await SendFrameQuietlyAsync(OmpCommands.ExtensionUiConfirmed(request.Id, true), origin).ConfigureAwait(false);
        }
    }
}
