using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Internal;
using Pomp.Protocol;

namespace Pomp.Hosting
{
    // The hidden messages of extensions/stop-guard.ts: which files a tool of omp is about to change, and that it is done.
    public sealed partial class PompSession
    {
        private const string WriteHoldTitle = "pomp-write-hold";
        private const string WriteDonePrefix = "pomp-write-done:";
        private const string WriteDetachPrefix = "pomp-write-detach:";
        private const int MaxWriteHoldMessage = 256 * 1024;
        private const int MaxWriteHoldPaths = 256;

        private readonly EngineWriteHolds _writeHolds = new EngineWriteHolds();
        private IDisposable? _stoppedWrites;

        // An abort reply (including a refusal) is not proof the engine has finished its writes.
        // Keep the original locks across retries: a second stop cannot reopen a reserved new file.
        private void FinishWriteStop(OmpConnection? owner, IDisposable held)
        {
            lock (_stateLock)
            {
                if (owner != null && ReferenceEquals(owner, _epochConnection) && !_epoch.IsCancellationRequested &&
                    !owner.IsClosed && !IsAcp && _stoppedWrites == null && ChatRunBusyLocked() &&
                    (_turns.Count == 0 || _turns.Values.Any(t => t.StopRequested)))
                {
                    _stoppedWrites = held;
                    SettleStoppedTurnsAsync(held, _epoch.Token).Forget(_logger, "stop settle");
                    return;
                }
            }
            held.Dispose();
        }

        // Called at turn removal and when the engine reports settlement, before another turn can start.
        private void ReleaseStoppedWritesIfIdleLocked()
        {
            if (_stoppedWrites == null || _turns.Count != 0 || !_chatEngineSettled) return;
            _stoppedWrites.Dispose();
            _stoppedWrites = null;
        }

        // A parked prompt may get no prompt_result. Only a settled engine may stand in for that result;
        // a quiet stream, an elapsed timeout or an unanswered state request is not enough.
        private async Task SettleStoppedTurnsAsync(IDisposable held, CancellationToken epoch)
        {
            string[] prompts;
            while (true)
            {
                RequestInfoRefresh();
                await Task.Delay(_options.StopSettleDelay, epoch).ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (!ReferenceEquals(held, _stoppedWrites)) return;
                    if (!_chatEngineSettled || _info.IsStreaming) continue;
                    prompts = _turns.Keys.ToArray();
                    break;
                }
            }
            foreach (var id in prompts) EndTurn(id, "aborted", null);
        }

        /// <summary>Always answered at once: the tool waits for it. Declined while its reply is being stopped.</summary>
        private bool HandleWriteHold(ExtensionUiRequestFrame request, OmpConnection? origin)
        {
            if (request.Method != OmpUiMethods.Confirm || request.Title != WriteHoldTitle) return false;
            var allowed = false;
            try
            {
                var message = request.Message ?? string.Empty;
                if (message.Length > MaxWriteHoldMessage) _logger.Warn("Refused a write hold of " + message.Length + " characters.");
                else
                {
                    var note = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(message)));
                    if (note["paths"] is JArray { Count: > MaxWriteHoldPaths } many) _logger.Warn("Refused a write hold of " + many.Count + " files.");
                    else if (origin != null && note.GetString("id") is { Length: > 0 } id && note.GetString("agent") is { Length: > 0 } agent &&
                        note.GetBool("reply") is bool reply && note["paths"] is JArray { Count: > 0 } paths && paths.All(p => p.Type == JTokenType.String))
                    {
                        string root;
                        lock (_stateLock) root = _workingDirectory;
                        allowed = _writeHolds.TryAdd(origin, id, agent, reply, paths.Values<string>().Select(path => LockablePath(path, root)).OfType<string>().ToList());
                    }
                }
            }
            catch (Exception ex) when (ex is FormatException || ex is JsonException || ex is InvalidCastException)
            { _logger.Debug("Ignored a malformed write hold."); }
            SendFrameQuietlyAsync(OmpCommands.ExtensionUiConfirmed(request.Id, allowed), origin).Forget(_logger, "extension_ui_response");
            return true;
        }

        private bool HandleWriteDone(string? message)
        {
            if (message == null) return false;
            if (message.StartsWith(WriteDonePrefix, StringComparison.Ordinal)) _writeHolds.Remove(message.Substring(WriteDonePrefix.Length));
            else if (message.StartsWith(WriteDetachPrefix, StringComparison.Ordinal)) _writeHolds.Detach(message.Substring(WriteDetachPrefix.Length));
            else return false;
            return true;
        }

        /// <summary>
        /// The file on disk, without the member of an archive or the table of a database (<c>notes.zip:a.txt</c>). Null for a network path
        /// outside the workspace: the call may still wait for its approval, and Windows would sign in there to lock it. Null too for a path
        /// that is not absolute: it would name a file in the current folder of Visual Studio's process, not the tool's.
        /// </summary>
        internal static string? LockablePath(string? path, string workspace)
        {
            // .NET Framework skips spaces before a rooted path.
            path = path?.TrimStart(' ').Replace('/', '\\');
            if (string.IsNullOrEmpty(path)) return null;
            // After the drive's own colon.
            var member = path!.IndexOf(':', Math.Min(HasDevicePrefix(path) ? 6 : 2, path.Length));
            if (member > 0) path = path.Substring(0, member);
            if (WithoutDevicePrefix(path) is not { } plain) return null;
            // Only the \\?\ form reaches a path beyond 260 characters.
            var lockable = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : plain;
            if (!plain.StartsWith(@"\\", StringComparison.Ordinal)) return IsDrivePath(plain) ? lockable : null;

            var root = WithoutDevicePrefix(workspace.Replace('/', '\\'))?.TrimEnd('\\');
            if (string.IsNullOrEmpty(root)) return null;
            bool Inside(string file) => file.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
            // The text first: GetFullPath may look up a short name (~1) on the server, which only the workspace's own may see.
            if (!Inside(plain)) return null;
            try { return Inside(Path.GetFullPath(plain)) ? lockable : null; }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is IOException) { return null; }
        }

        /// <summary><c>C:\</c> and anything below it; not <c>C:a</c>, <c>\a</c> or <c>a</c>.</summary>
        private static bool IsDrivePath(string path) => path.Length >= 3 && IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';

        private static bool IsAsciiLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');

        private static bool HasDevicePrefix(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\.\", StringComparison.Ordinal) || path.StartsWith(@"\??\", StringComparison.Ordinal);

        /// <summary><c>\\?\C:\a</c> → <c>C:\a</c>, <c>\\?\UNC\server\a</c> → <c>\\server\a</c>; null for any other device, which may lead to the network too.</summary>
        private static string? WithoutDevicePrefix(string path)
        {
            if (!HasDevicePrefix(path)) return path;
            var rest = path.Substring(4);
            if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + rest.Substring(4);
            return IsDrivePath(rest) ? rest : null;
        }
    }
}
