using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Adapters;
using Pomp.Diagnostics;
using Pomp.Internal;
using Pomp.Tools;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        // ACP notifications do not pause the CLI. A pre-write hold is best effort; the authoritative
        // images are the completed tool's full diff, not an early read that could race the write.
        private sealed class AcpDiskEdit
        {
            private readonly PompSession _session;
            private readonly ITextDiskEditAdapter _adapter;
            private readonly EditorSessionContext _owner;
            private readonly CancellationToken _epoch;
            private readonly Guid _id = Guid.NewGuid();
            private readonly string? _name;
            private string? _file; // Only accessed on the conversation's ordered disk-edit queue.

            private AcpDiskEdit(PompSession session, ITextDiskEditAdapter adapter, EditorSessionContext owner, string? name)
            {
                _session = session;
                _adapter = adapter;
                _owner = owner;
                _epoch = session.CurrentEpochToken();
                _name = name;
            }

            internal static AcpDiskEdit? Start(PompSession session, JObject call)
            {
                // agy names its native tools; ACP itself only requires the kind. Explicit MCP calls
                // belong to their own adapters, even when the CLI labels them as edits.
                var name = call.GetString("name");
                if (name is not (null or "edit_file" or "write_file") ||
                    session._adapters.TextBuffers is not ITextDiskEditAdapter { TracksDiskEdits: true } adapter) return null;
                var args = call.GetObject("rawInput") ?? call.GetObject("args");
                var path = args.GetString("Path") ?? args.GetString("path") ?? (call.GetArray("locations")?.First as JObject).GetString("path");
                if (string.IsNullOrWhiteSpace(path)) return null;
                var owner = session.EditorSessionContext;
                if (owner.SessionId.Length == 0 || owner.TaskId.Length == 0 || owner.WorkspaceRoot.Length == 0) return null;
                var edit = new AcpDiskEdit(session, adapter, owner, name);
                edit.Queue(async token =>
                {
                    if (token.IsCancellationRequested || !adapter.TracksDiskEdits || !edit.Resolve(path!, out var file)) return;
                    edit._file = file;
                    await adapter.HoldDiskEditAsync(edit._id, new[] { file }, token).ConfigureAwait(false);
                });
                return edit;
            }

            // agy on Windows sends C:\dir\file in rawInput.Path, but /C:/dir/file in diff.path.
            private bool Resolve(string path, out string file)
            {
                if (Path.DirectorySeparatorChar == '\\' && path.Length > 3 && path[0] == '/' && path[2] == ':' && path[3] == '/')
                    path = path.Substring(1);
                return new PathGuard(_owner.WorkspaceRoot).TryResolve(path, out file, out _);
            }

            internal void End(JObject? completed)
            {
                // Don't retain the whole frame (including raw input and rendered output) on the queue.
                string? path = null, before = null, after = null;
                if (completed?.GetArray("content") is JArray content && completed.GetBool("isError") != true &&
                    completed.GetObject("rawOutput").GetBool("isError") != true && completed.GetString("kind") is null or "edit" &&
                    (completed.GetString("name") is not string name || name == _name))
                {
                    foreach (var block in content)
                    {
                        if (block is not JObject diff || diff.GetString("type") != "diff") continue;
                        path = diff.GetString("path");
                        before = diff.GetString("oldText");
                        after = diff.GetString("newText");
                        break;
                    }
                }
                Queue(token =>
                {
                    if (_file == null) return Task.CompletedTask;
                    var show = !token.IsCancellationRequested && _adapter.TracksDiskEdits &&
                        after != null && after != (before ?? string.Empty) && (before != null || _name == "write_file") &&
                        path != null && Resolve(path, out var result) && string.Equals(_file, result, StringComparison.OrdinalIgnoreCase);
                    return _adapter.ShowTextDiskEditAsync(_id, _file, show ? before : null, show ? after : null, token);
                });
            }

            private void Queue(Func<CancellationToken, Task> action) =>
                _session._diskEdits.Enqueue(() => AdapterGuard.TryRunAsync(async token =>
                {
                    using (EditorSessionScope.Enter(_owner)) await action(token).ConfigureAwait(false);
                    return true;
                }, _session._options.AdapterTimeout, _session._logger, "Live: ACP disk edit", _epoch))
                    .Forget(_session._logger, "tracking an ACP disk edit");
        }
    }
}
