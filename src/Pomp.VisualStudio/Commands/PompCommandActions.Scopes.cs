using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Pomp.Diagnostics;
using Pomp.Hosting;
using Pomp.Ui;
using Pomp.VisualStudio.Adapters;
using Pomp.VisualStudio.Composition;
using Pomp.VisualStudio.Editor;
using Task = System.Threading.Tasks.Task;

namespace Pomp.VisualStudio.Commands
{
    internal sealed partial class PompCommandActions
    {
        private static bool IsAutomatic(IWpfTextView view)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var broker = view.GetMultiSelectionBroker();
            return view.Selection.IsEmpty && !broker.HasMultipleSelections && !broker.IsBoxSelection;
        }

        private async Task<List<ScopeItem>?> PrepareSelectionAsync(IWpfTextView view, EditorChatSelection chat, bool automatic)
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            if (view.IsClosed) return null;
            var before = view.TextSnapshot;
            var caret = view.Caret.Position.BufferPosition;
            ScopeItem? member = null;
            if (automatic && fileCommandComponents != null)
            {
                try { member = await CodeScopeSelection.SelectAsync(view, fileCommandComponents, services.JoinableTaskFactory, () => chat.IsSelected(services), package.DisposalToken); }
                catch (OperationCanceledException) { return null; }
                catch (InvalidOperationException ex) { await SetStatusAsync("POMP: " + FirstLine(ex.Message)); return null; }
                await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            }
            if (!chat.IsSelected(services)) { await ReportChatChangedAsync(); return null; }
            if (view.IsClosed || view.TextSnapshot != before || view.Caret.Position.BufferPosition != caret) return null;
            if (member == null) return CaptureSelection(view, automatic);
            member.Target.ProjectPath ??= ProjectFor(member.Target.FullPath);
            return new List<ScopeItem> { member };
        }

        private string? ViewPath(IWpfTextView view)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (fileCommandComponents == null || view.IsClosed ||
                !fileCommandComponents.GetService<ITextDocumentFactoryService>().TryGetTextDocument(view.TextBuffer, out var doc)) return null;
            return FileCommandSelection.Absolute(doc.FilePath);
        }

        private string? ProjectFor(string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                if (fileCommandComponents?.GetService<Microsoft.VisualStudio.LanguageServices.VisualStudioWorkspace>() is { } workspace &&
                    ScopeDeclarations.RoslynDocument(workspace, path, null)?.Project.FilePath is { Length: > 0 } descriptor &&
                    Path.IsPathRooted(descriptor)) return descriptor;
                var document = fileCommandDte?.ActiveDocument;
                if (document != null && VsAdapterContext.SamePath(document.FullName, path))
                {
                    var item = document.ProjectItem;
                    if (item == null || SolutionAdapter.IsExcluded(item, path)) return null;
                    var project = item.ContainingProject?.FullName;
                    if (!string.IsNullOrWhiteSpace(project) && Path.IsPathRooted(project)) return project;
                }
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException or NotImplementedException)
            {
                services.Logger.Debug("Reading editor project context: " + ex.Message);
            }
            return null;
        }

        private List<ScopeItem> CaptureSelection(IWpfTextView view, bool automatic)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var items = new List<ScopeItem>();
            var path = ViewPath(view);
            if (path == null) return items;
            var project = ProjectFor(path);
            foreach (var selected in view.GetMultiSelectionBroker().AllSelections)
            {
                var span = selected.Extent.SnapshotSpan;
                if (span.IsEmpty) continue;
                var label = automatic ? PompLanguage.Pick("현재 줄", "Current line") : PompLanguage.Pick("선택 영역", "Selection");
                var item = ScopeItem.From(ScopeSpan.Capture(span, path, label, projectPath: project));
                if (automatic) item.AutomaticallySelected = true;
                items.Add(item);
            }
            return items;
        }

        // Only used when no addressable target exists. Never reconstruct a selection from the
        // last active DTE document: it can be a different file by the time the chat is ready.
        private async Task<string> CaptureEditorSnapshotAsync(IWpfTextView view, EditorChatSelection chat, CancellationToken token)
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            var path = ViewPath(view);
            var context = new VsAdapterContext(package, services.JoinableTaskFactory, services.Logger);
            var initialRoot = await context.GetWorkspaceRootAsync(token).ConfigureAwait(false);
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            if (view.IsClosed || !chat.IsSelected(services) || !context.IsCurrentWorkspaceRoot(initialRoot) ||
                !string.Equals(path, ViewPath(view), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(PompLanguage.Pick("대상을 다시 선택하세요.", "Select the target again."));
            chat.Session.RequireEditorRead(path, initialRoot);
            var snapshot = view.TextSnapshot;
            var caret = view.Caret.Position.BufferPosition;
            var current = caret.GetContainingLine();
            var limits = (services.Settings as IEditorContextSettings)?.EditorContextLimits ?? EditorContextLimits.Default;
            var excerpt = new System.Text.StringBuilder();
            var selections = view.GetMultiSelectionBroker().AllSelections;
            var limit = limits.SelectedChars;
            var extra = 0;
            if (selections.Sum(s => (long)s.Extent.SnapshotSpan.Length) > limit && selections.Count() > 1)
                (limit, extra) = ScopeSpan.SelectionQuota(selections.Select(s => s.Extent.SnapshotSpan.Length).ToArray(), limit);
            foreach (var selection in selections)
            {
                var span = selection.Extent.SnapshotSpan;
                if (span.IsEmpty) continue;
                var start = span.Start.GetContainingLine();
                var end = span.End.GetContainingLine();
                if (excerpt.Length != 0) excerpt.Append('\n');
                excerpt.Append("selection: ").Append(start.LineNumber + 1).Append(':').Append(span.Start.Position - start.Start.Position + 1)
                    .Append('-').Append(end.LineNumber + 1).Append(':').Append(span.End.Position - end.Start.Position + 1).Append('\n');
                var take = Math.Min(span.Length, limit);
                if (extra > 0 && take < span.Length) { take++; extra--; }
                if (take > 0 && take < span.Length && !ScopeSpan.IsBoundary(snapshot, span.Start.Position + take)) { take--; extra++; }
                if (take > 0) excerpt.Append(snapshot.GetText(span.Start.Position, take));
                if (take != span.Length) excerpt.Append("\n[selection truncated]");
                if (excerpt.Length > 200000) throw new InvalidOperationException(PompLanguage.Pick("선택 범위가 너무 커요.", "The selection is too large."));
            }
            if (excerpt.Length == 0)
            {
                var radius = snapshot.LineCount >= limits.LargeFileThreshold ? limits.LargeFileWindowLines : limits.WindowLines;
                var last = Math.Min(snapshot.LineCount - 1, current.LineNumber + radius);
                for (var i = Math.Max(0, current.LineNumber - radius); i <= last && excerpt.Length < limits.WindowChars; i++)
                {
                    var row = snapshot.GetLineFromLineNumber(i);
                    var take = Math.Min(row.Length, Math.Min(limits.LineChars, limits.WindowChars - excerpt.Length));
                    if (take > 0 && take < row.Length && char.IsSurrogatePair(snapshot[row.Start.Position + take - 1], snapshot[row.Start.Position + take])) take--;
                    excerpt.Append(i + 1).Append(": ").Append(snapshot.GetText(row.Start.Position, take));
                    if (take < row.Length) excerpt.Append("...");
                    excerpt.Append('\n');
                }
            }
            return PompSession.FormatEditorSnapshot(path, current.LineNumber + 1, caret.Position - current.Start.Position + 1, excerpt.ToString());
        }

        private static Selection TranslateSelection(Selection value, ITextSnapshot now)
        {
            if (value.InsertionPoint.Position.Snapshot == now) return value;
            var insertion = value.InsertionPoint.TranslateTo(now, PointTrackingMode.Positive);
            if (value.IsEmpty) return new Selection(insertion, value.InsertionPointAffinity);
            var extent = value.Extent.TranslateTo(now, SpanTrackingMode.EdgeExclusive);
            var anchor = value.IsReversed ? extent.End : extent.Start;
            var active = value.IsReversed ? extent.Start : extent.End;
            if (value.InsertionPoint == value.ActivePoint) insertion = active;
            else if (value.InsertionPoint == value.AnchorPoint) insertion = anchor;
            return new Selection(insertion, anchor, active, value.InsertionPointAffinity);
        }

        private Task MissingScopeAsync() => SetStatusAsync(PompLanguage.Pick("POMP: 작업 대상을 다시 선택하세요.", "POMP: select the target again."));

        internal string? PromptWorkspaceRoot()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var root = services.Session.EditorSessionContext.WorkspaceRoot;
            if (!string.IsNullOrEmpty(root)) return root;
            try
            {
                var solution = fileCommandDte?.Solution?.FullName;
                if (!string.IsNullOrEmpty(solution)) return Path.GetDirectoryName(solution);
                if (EditorDocument(false) is { } active) return Path.GetDirectoryName(active.Path);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException or NotSupportedException)
            {
                services.Logger.Debug("Reading the prompt workspace: " + ex.Message);
            }
            return string.Empty;
        }

        // Called on a worker: the roster and recent conversation journals can be on a network share.
        internal PromptTargetCatalog BuildPromptCatalog(string? fallbackRoot) =>
            services.Session.GetPromptTargetCatalog(fallbackRoot);

        private async Task<EditorChatSelection?> ResolvePromptChatAsync(EditorChatSelection initial, PromptResult result)
        {
            if (string.IsNullOrEmpty(result.AgentKind) || string.IsNullOrEmpty(result.AgentId)) return initial;
            try
            {
                var target = await services.Session.SelectPromptSessionAsync(result.AgentKind!, result.AgentId!, result.SessionId,
                    result.StartNewSession, package.DisposalToken);
                await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                var chat = new EditorChatSelection(target);
                if (!result.StartNewSession && result.SessionId != null && chat.Id != result.SessionId)
                {
                    await ReportChatChangedAsync();
                    return null;
                }
                return chat;
            }
            catch (OperationCanceledException) when (package.DisposalToken.IsCancellationRequested) { return null; }
            catch (Exception ex)
            {
                await SetStatusAsync("POMP: " + FirstLine(ex.Message));
                return null;
            }
        }

        internal async Task RunPromptQuestionAsync(EditorChatSelection initial, PromptResult result, IWpfTextView view)
        {
            if (await ResolvePromptChatAsync(initial, result) is not { } targetChat) return;
            await AskInChatAsync(targetChat, result.Text, result.Action == PromptAction.Ask, result.Items, view, result.EditorSnapshot);
        }

        private async Task AskInChatAsync(EditorChatSelection chat, string text, bool send, IReadOnlyList<ScopeItem> items,
            IWpfTextView? view = null, string? editorSnapshot = null, bool? readOnly = null)
        {
            try
            {
                await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                var prefill = new ComposerPrefillPayload { Text = text, Send = send, ReadOnly = readOnly ?? false };
                if (items.Count == 0)
                {
                    if (view == null || view.IsClosed) { await MissingScopeAsync(); return; }
                    prefill.EditorSnapshot = editorSnapshot ?? await CaptureEditorSnapshotAsync(view, chat, package.DisposalToken);
                    prefill.IncludeEditorContext = true;
                }
                else prefill.RequestFiles = ScopeSpan.Expand(items);
                await PrefillChatAsync(chat, prefill);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                await SetStatusAsync("POMP: " + FirstLine(ex.Message));
            }
        }

        private async Task<List<ScopeItem>?> CaptureScopeSelectionAsync(IWpfTextView view, EditorChatSelection chat)
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            if (view.IsClosed) return null;
            if (!IsAutomatic(view)) return CaptureSelection(view, automatic: false);
            var broker = view.GetMultiSelectionBroker();
            var original = broker.PrimarySelection;
            try
            {
                return await PrepareSelectionAsync(view, chat, automatic: true);
            }
            finally
            {
                if (ThreadHelper.CheckAccess() && !view.IsClosed && !view.Selection.IsEmpty)
                {
                    var restored = TranslateSelection(original, view.TextSnapshot);
                    broker.SetSelectionRange(new[] { restored }, restored);
                }
            }
        }

        private async Task AddressSelectionAsync(ComposerPrefillTarget? recipient)
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var chat = SelectedChat();
            var view = await ActiveViewAsync();
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            if (view == null || view.IsClosed) { await MissingScopeAsync(); return; }
            try
            {
                var items = await CaptureScopeSelectionAsync(view, chat);
                if (items == null) return;
                var prefill = new ComposerPrefillPayload { Target = recipient, PickTarget = recipient == null, IncludeEditorContext = items.Count == 0 };
                if (items.Count == 0) prefill.EditorSnapshot = await CaptureEditorSnapshotAsync(view, chat, package.DisposalToken);
                else prefill.RequestFiles = ScopeSpan.Expand(items);
                await PrefillChatAsync(chat, prefill);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                await SetStatusAsync("POMP: " + FirstLine(ex.Message));
            }
        }
    }
}
