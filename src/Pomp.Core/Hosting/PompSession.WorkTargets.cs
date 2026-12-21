using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Tools;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        private static bool HasWorkInput(ChatSendPayload send) => send.RequestFiles?.Count > 0 || send.CapturedEditorContext != null ||
            send.ReadOnly || send.Attachments?.Count > 0 || PromptDisplay.HasInlineReferences(send.Text);

        private async Task ValidateScopedSendAsync(ChatSendPayload send, CancellationToken token, bool capture, bool steering = false)
        {
            if (send.CapturedEditorContext != null) RequireEditorSnapshotRead(send.CapturedEditorContext.Text);
            var bytes = ValidateQueuedSend(send);
            var mayChange = send.RequestFiles?.Any(file => file.Range is { SymbolId: not null } || capture && file.Range is { Fingerprint: null }) == true;
            await ValidateWorkRangesAsync(send.RequestFiles, token, capture).ConfigureAwait(false);
            if (mayChange) bytes = ValidateQueuedSend(send);
            if (!IsAcp && AcpSelected && send.AgentInstance == null && RelayTarget(send) == null)
                CheckAcpJournalBudget(bytes, steering);
        }

        /// <summary>Admission for live selections, including view-only buffers that cannot be read from disk.</summary>
        public void RequireEditorRead(string? path, string? initialRoot = null)
        {
            var root = ConversationRoot;
            // The VS menu can be used before a chat has started its engine. Only the host's
            // current workspace (never a path inferred from a selected file) can supply the initial root.
            if (root.Length == 0) root = initialRoot ?? "";
            if (root.Length == 0 || WorkspaceSwitchBlock() != null || initialRoot != null && !WorkPathComparer.Equals(root, initialRoot))
                throw new InvalidOperationException(StaleRange);
            RequireWorkspaceTrust(root);
            if (path != null) path = ResolveEditorPath(root, path);
            var denied = ProjectExecutionPolicy.CheckTool(root, path == null ? HostToolNames.GetEditorContext : HostToolNames.ReadBuffer,
                path == null ? new JObject() : new JObject { ["path"] = path }, ToolRoots());
            if (denied != null) throw new InvalidOperationException(denied);
        }

        // Accept alternate separators, but not relative paths, dot segments or directory spellings.
        private static string ResolveEditorPath(string root, string path)
        {
            if (!new PathGuard(root).TryResolve(path, out var full, out _) || full[full.Length - 1] is '\\' or '/' ||
                !WorkPathComparer.Equals(full, path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)))
                throw new InvalidOperationException(StaleRange);
            return full;
        }

        public void RequireSymbolSearch(string root, string query, int limit)
        {
            var current = ConversationRoot;
            if (root.Length == 0 || WorkspaceSwitchBlock() != null || current.Length != 0 && !WorkPathComparer.Equals(root, current))
                throw new InvalidOperationException(StaleRange);
            RequireWorkspaceTrust(root);
            var denied = ProjectExecutionPolicy.CheckTool(root, "search_codebase", new JObject { ["query"] = query, ["limit"] = limit }, ToolRoots());
            if (denied != null) throw new InvalidOperationException(denied);
        }

        public static string FormatEditorSnapshot(string? path, int line, int column, string excerpt)
        {
            var file = path ?? "(untitled)";
            return "<vs_context>\nactive_path: " + file + "\ncaret: line " + line + ", column " + column + "\n"
                + EditorContextBuilder.Neutralize(excerpt) + "\n</vs_context>";
        }

        private static bool ValidEditorSnapshot(string value)
        {
            const string open = "<vs_context>\n";
            const string close = "\n</vs_context>";
            if (value.Length < open.Length + close.Length || value.Length > 200000 ||
                !value.StartsWith(open, StringComparison.Ordinal) || !value.EndsWith(close, StringComparison.Ordinal)) return false;
            if (!value.StartsWith(open + "active_path: ", StringComparison.Ordinal))
            {
                // Legacy snapshots contained a bare filename without a language suffix.
                // An ambiguous trailing bracket must not grant access via a shorter path.
                if (!value.StartsWith(open + "active_file: ", StringComparison.Ordinal)) return false;
                var lineEnd = value.IndexOf('\n', open.Length);
                if (lineEnd < 0 || value.Substring(open.Length, lineEnd - open.Length).TrimEnd().EndsWith("]", StringComparison.Ordinal)) return false;
            }
            var body = value.Substring(open.Length, value.Length - open.Length - close.Length);
            return EditorContextBuilder.Neutralize(body) == body && PromptDisplay.EditorContext(value, null) != null;
        }

        private void RequireEditorSnapshotRead(string block, string? initialRoot = null)
        {
            var path = PromptDisplay.EditorContext(block, null)?.Path;
            // A general context may contain only the solution and error list.
            RequireEditorRead(path == "(untitled)" ? null : path, initialRoot);
        }

        internal async Task CaptureSendContextAsync(ChatSendPayload send, CancellationToken token)
        {
            var command = (send.Text ?? "").TrimStart().StartsWith("/", StringComparison.Ordinal);
            if (send.EditorSnapshot is string block)
            {
                if (!send.IncludeEditorContext || send.RequestFiles?.Count > 0 || send.ExpectedCommand != null ||
                    command || !ValidEditorSnapshot(block))
                    throw new InvalidOperationException(StaleRange);
                send.CapturedEditorContext = new EditorContextResult(block, PromptDisplay.EditorContext(block, ConversationRoot));
                send.EditorSnapshot = null;
            }
            if (!send.IncludeEditorContext || send.RequestFiles?.Count > 0 || command) return;
            if (send.CapturedEditorContext == null)
            {
                var capture = _contextBuilder.BuildAsync(token);
                capture.Observe();
                send.CapturedEditorContext = await capture.WithCancellation(token).ConfigureAwait(false);
                // A missing editor at admission is also final. Never borrow a later editor.
                if (send.CapturedEditorContext == null) send.IncludeEditorContext = false;
            }
            if (send.CapturedEditorContext != null) RequireEditorSnapshotRead(send.CapturedEditorContext.Text);
        }

        /// <summary>Read a selected document for a reference or knowledge draft under the same policy as a scoped request.</summary>
        public async Task<string> ReadWorkTargetBufferAsync(string root, string path, CancellationToken token)
        {
            var normalized = ResolveEditorPath(root, path);
            RequireWorkspaceTrust(root);
            return await ReadScopeBufferAsync(root, normalized, token, allowInitial: true).ConfigureAwait(false);
        }

        private static readonly StringComparer WorkPathComparer = Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        private static string StaleRange => PompLanguage.Pick("코드 범위가 바뀌었거나 확인할 수 없어요. 대상을 다시 선택해 주세요.",
            "The code range changed or could not be verified. Select the target again.");

        private async Task<string> ReadScopeBufferAsync(string root, string path, CancellationToken token, bool allowInitial = false)
        {
            token.ThrowIfCancellationRequested();
            var current = ConversationRoot;
            if (allowInitial && current.Length == 0)
                current = await _environment.GetWorkspaceRootAsync(token).ConfigureAwait(false) ?? "";
            if (WorkspaceSwitchBlock() != null || !WorkPathComparer.Equals(root, current)) throw new InvalidOperationException(StaleRange);
            var denied = ProjectExecutionPolicy.CheckTool(root, HostToolNames.ReadBuffer, new JObject { ["path"] = path }, ToolRoots());
            if (denied != null) throw new InvalidOperationException(denied);
            var snapshot = await AdapterGuard.RunAsync(ct => _adapters.TextBuffers.ReadAsync(path, ct), _options.AdapterTimeout,
                _logger, "request buffer", token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            current = ConversationRoot;
            if (allowInitial && current.Length == 0)
                current = await _environment.GetWorkspaceRootAsync(token).ConfigureAwait(false) ?? "";
            if (snapshot == null || !WorkPathComparer.Equals(snapshot.Path, path) || WorkspaceSwitchBlock() != null ||
                !WorkPathComparer.Equals(root, current)) throw new InvalidOperationException(StaleRange);
            return snapshot.Text;
        }

        // Inserting a reference or saving knowledge must use the very snapshot whose owner and
        // fingerprint were verified, not a second read of what happens to be in the buffer now.
        public async Task<IReadOnlyDictionary<string, string>> ReadWorkTargetRangesAsync(List<ComposerPrefillFile> files, CancellationToken token)
        {
            var buffers = new Dictionary<string, string>(WorkPathComparer);
            var targets = files.Select(f => new ChatAttachment
            {
                Path = f.FullPath, ProjectPath = f.ProjectPath, Kind = f.Kind, Range = PromptDisplay.CopyRange(f.Range),
            }).ToList();
            await ValidateWorkRangesAsync(targets, token, capture: true, buffers).ConfigureAwait(false);
            for (var i = 0; i < files.Count; i++) files[i].Range = targets[i].Range;
            return buffers;
        }

        // Check before taking an item out of the draft/queue or branching for a retry. Path and project
        // labels describe intent; neither grants access. Never fall back to disk after an adapter failure.
        internal async Task ValidateWorkRangesAsync(IReadOnlyList<ChatAttachment>? files, CancellationToken token, bool capture = false,
            Dictionary<string, string>? buffers = null)
        {
            if (files == null || !files.Any(file => file.Range != null)) return;
            string root;
            CancellationToken epoch;
            lock (_stateLock) { root = _workingDirectory; epoch = _epoch.Token; }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, epoch, _disposeCts.Token);
            token = linked.Token;
            token.ThrowIfCancellationRequested();
            var current = await AdapterGuard.RunAsync(_environment.GetWorkspaceRootAsync, _options.AdapterTimeout, _logger, "request workspace", token).ConfigureAwait(false);
            var initial = buffers != null && root.Length == 0;
            if (initial) root = current ?? "";
            if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(current) || !WorkPathComparer.Equals(NormalizePath(root), NormalizePath(current)))
                throw new InvalidOperationException(StaleRange);
            RequireWorkspaceTrust(root);
            var guard = new PathGuard(root);
            // Share one coherent snapshot per document, including disjoint ranges and linked declarations.
            // Group only for validation: the request itself stays in selection order.
            foreach (var document in files.Where(file => file.Range != null).GroupBy(file => file.Path, WorkPathComparer))
            {
                token.ThrowIfCancellationRequested();
                if (document.Key.Trim() != document.Key || !guard.TryResolve(document.Key, out var path, out _))
                    throw new InvalidOperationException(StaleRange);
                var text = await ReadScopeBufferAsync(root, path, token, initial).ConfigureAwait(false);
                if (buffers != null) buffers[document.Key] = text;
                // A fingerprint alone cannot tell two identical methods in different containing types apart.
                // Resolve against the same authorized text even when the old coordinates still match.
                foreach (var group in document.Where(f => f.Range!.SymbolId != null).GroupBy(f => f.ProjectPath, WorkPathComparer))
                {
                    if (_adapters is not IWorkSymbolResolver resolver) throw new InvalidOperationException(StaleRange);
                    var items = group.ToArray();
                    var requested = items.Select(f => new ComposerPrefillFile
                    {
                        FullPath = path, ProjectPath = f.ProjectPath, Kind = f.Kind, Range = PromptDisplay.CopyRange(f.Range),
                    }).ToArray();
                    var currentRanges = await AdapterGuard.RunAsync(ct => resolver.ResolveSymbolsAsync(root, requested, text, ct),
                        _options.AdapterTimeout, _logger, "work symbols", token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (currentRanges == null || currentRanges.Count != items.Length || WorkspaceSwitchBlock() != null ||
                        !(initial && ConversationRoot.Length == 0) && !WorkPathComparer.Equals(root, ConversationRoot)) throw new InvalidOperationException(StaleRange);
                    for (var i = 0; i < items.Length; i++)
                    {
                        var previous = items[i].Range!;
                        var resolved = currentRanges[i];
                        if (resolved == null || resolved.SymbolId != previous.SymbolId || resolved.SymbolKind != previous.SymbolKind ||
                            previous.Fingerprint == null || resolved.Fingerprint != previous.Fingerprint)
                            throw new InvalidOperationException(StaleRange);
                        items[i].Range = resolved;
                    }
                }
                foreach (var target in document)
                {
                    token.ThrowIfCancellationRequested();
                    var range = target.Range!;
                    if ((!capture && range.Fingerprint == null) || !range.TryResolve(text, out var start, out var length))
                        throw new InvalidOperationException(StaleRange);
                    // Providers without a snapshot can bind on first admission, never on queue dispatch or retry.
                    range.Fingerprint ??= WorkRange.Hash(text, start, length);
                }
            }
        }
    }
}
