using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Ui;
using Pomp.VisualStudio.Adapters;
using Pomp.VisualStudio.Composition;
using Pomp.VisualStudio.Editor;
using Pomp.VisualStudio.Interop;
using Pomp.VisualStudio.ToolWindow;
using Task = System.Threading.Tasks.Task;

namespace Pomp.VisualStudio.Commands
{
    /// <summary>What the Pomp commands do; used by the menu commands and by the chat page's Alt+J shortcut.</summary>
    internal sealed partial class PompCommandActions
    {
        private readonly PompPackage package;
        private readonly PompServices services;
        private DTE2? fileCommandDte;
        private IVsTextManager? fileCommandTextManager;
        private IComponentModel? fileCommandComponents;
        private readonly ConditionalWeakTable<PompSession, ScopeAssignments> assignments = new ConditionalWeakTable<PompSession, ScopeAssignments>();
        private sealed class ScopeAssignments { internal long Latest; }

        private EditorChatSelection SelectedChat() => new EditorChatSelection(services.ActiveSession);

        internal async Task InitializeFileSelectionAsync()
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            fileCommandDte = await package.GetServiceAsync(typeof(SDTE)) as DTE2;
            fileCommandTextManager = await package.GetServiceAsync(typeof(SVsTextManager)) as IVsTextManager;
            fileCommandComponents = await package.GetServiceAsync(typeof(SComponentModel)) as IComponentModel;
        }

        internal bool CanRequestSelection(FileCommandOrigin origin)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (origin == FileCommandOrigin.ActiveWindow)
            {
                var window = fileCommandDte?.ActiveWindow;
                origin = FileCommandSelection.ResolveOrigin(origin,
                    string.Equals(window?.ObjectKind, EnvDTE.Constants.vsWindowKindSolutionExplorer, StringComparison.OrdinalIgnoreCase),
                    window?.Type == vsWindowType.vsWindowTypeDocument);
            }
            if (origin == FileCommandOrigin.SolutionExplorerMenu)
                return fileCommandDte != null && ScopeExplorer.HasSelection(fileCommandDte, false);
            return origin == FileCommandOrigin.EditorMenu && EditorDocument(false) != null;
        }

        internal bool CanAddExplorerFiles()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return fileCommandDte != null && ScopeExplorer.HasSelection(fileCommandDte, false);
        }

        internal async Task UseCodeReferenceAsync(bool copy)
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var chat = SelectedChat();
            var active = EditorDocument(requireFocus: false);
            if (active == null)
            {
                await SetStatusAsync(PompLanguage.Pick("POMP: 파일의 텍스트 편집기를 활성화하세요.", "POMP: activate a file's text editor."));
                return;
            }

            try
            {
                // Freeze the immutable span immediately, but don't read its text until the exact source is authorized.
                var span = EditorCodeReference.CaptureSpan(active.Value.View);
                var path = active.Value.Path;
                var project = ProjectFor(path);
                var root = await services.Environment.GetWorkspaceRootAsync(package.DisposalToken);
                await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                if (!chat.IsSelected(services)) { await ReportChatChangedAsync(); return; }
                chat.Session.RequireEditorRead(path, root ?? "");
                var reference = EditorCodeReference.Capture(span, WorkspacePath(path, FormatWorkspacePrefix(root)));
                reference.ProjectPath = project;
                if (reference.Path.Length > CodeReference.MaxPathLength || project?.Length > CodeReference.MaxPathLength)
                    throw new InvalidOperationException(PompLanguage.Pick("코드 참조 경로가 너무 길어요.", "The code reference path is too long."));

                if (!copy)
                {
                    await PrefillChatAsync(chat, new ComposerPrefillPayload { CodeReference = reference },
                        () => chat.Session.RequireEditorRead(path, root ?? ""));
                }
                else
                {
                    EditorCodeReference.Copy(reference);
                    await SetStatusAsync(PompLanguage.Pick("POMP: 코드 참조를 복사했어요.", "POMP: code reference copied."));
                }
            }
            catch (InvalidOperationException ex) { await SetStatusAsync("POMP: " + FirstLine(ex.Message)); }
            catch (System.Runtime.InteropServices.ExternalException ex) when (copy)
            {
                services.Logger.Warn("Writing the code reference to the clipboard failed: " + ex.Message);
                await SetStatusAsync(PompLanguage.Pick("POMP: 클립보드에 복사하지 못했어요. 다시 시도하세요.", "POMP: could not write to the clipboard. Try again."));
            }
        }

        /// <summary>Capture the chat and selection before opening any window. Only an explicit Ask in the dialog sends.</summary>
        internal async Task RequestFilesAsync(FileCommandOrigin origin, bool pickTarget = false, ComposerPrefillTarget? target = null, bool ask = false)
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var chat = SelectedChat();
            var targets = SelectedTargets(origin);
            if (targets.Count == 0)
            {
                await SetStatusAsync(PompLanguage.Pick(
                    "POMP: 저장된 솔루션·프로젝트·파일 또는 실제 폴더를 선택하세요.",
                    "POMP: select a saved solution, project, file or physical folder."));
                return;
            }
            if (ask)
            {
                var items = targets.ConvertAll(ScopeItem.From);
                var fallbackRoot = PromptWorkspaceRoot();
                var catalog = await Task.Run(() => BuildPromptCatalog(fallbackRoot), package.DisposalToken);
                await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                if (!chat.IsSelected(services)) { await ReportChatChangedAsync(); return; }
                var result = InlineEditPrompt.AskExplorer(catalog, items);
                if (result == null || await ResolvePromptChatAsync(chat, result) is not { } targetChat) return;
                await AskInChatAsync(targetChat, result.Text, result.Action == PromptAction.Ask, result.Items);
                return;
            }
            await PrefillChatAsync(chat, new ComposerPrefillPayload { RequestFiles = targets, PickTarget = pickTarget, Target = target });
        }

        internal async Task UseExplorerReferenceAsync(bool copy)
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var targets = SelectedTargets(FileCommandOrigin.SolutionExplorerMenu);
            if (targets.Count == 0)
            {
                await SetStatusAsync(PompLanguage.Pick("POMP: 참조할 항목을 선택하세요.", "POMP: select an item to reference."));
                return;
            }
            var paths = new string[targets.Count];
            for (var i = 0; i < targets.Count; i++) paths[i] = targets[i].FullPath;
            if (!copy)
            {
                await PrefillChatAsync(SelectedChat(), new ComposerPrefillPayload { InlinePaths = paths });
                return;
            }
            try
            {
                EditorCodeReference.CopyPaths(paths);
                await SetStatusAsync(PompLanguage.Pick("POMP: 경로 참조를 복사했어요.", "POMP: path references copied."));
            }
            catch (System.Runtime.InteropServices.ExternalException ex)
            {
                services.Logger.Warn("Writing paths to the clipboard failed: " + ex.Message);
                await SetStatusAsync(PompLanguage.Pick("POMP: 클립보드에 복사하지 못했어요.", "POMP: could not write to the clipboard."));
            }
        }

        internal async Task AddExplorerFilesToContextAsync()
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var chat = SelectedChat();
            var targets = SelectedTargets(FileCommandOrigin.SolutionExplorerMenu);
            if (targets.Count == 0)
            {
                await SetStatusAsync(PompLanguage.Pick("POMP: 추가할 항목을 선택하세요.", "POMP: select an item to add."));
                return;
            }
            try
            {
                await PrefillChatAsync(chat, new ComposerPrefillPayload { RequestFiles = targets, AppendRequestFiles = true });
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                await SetStatusAsync("POMP: " + FirstLine(ex.Message));
            }
        }

        private async Task SetDisplayPathsAsync(List<ComposerPrefillFile> targets)
        {
            var prefix = await WorkspacePrefixAsync();
            foreach (var target in targets) target.Path = WorkspacePath(target.FullPath, prefix);
        }

        private async Task<string?> WorkspacePrefixAsync() =>
            FormatWorkspacePrefix(await services.Environment.GetWorkspaceRootAsync(package.DisposalToken));

        private static string? FormatWorkspacePrefix(string? root) =>
            string.IsNullOrEmpty(root) ? null : Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;

        private static string WorkspacePath(string path, string? prefix) =>
            prefix != null && path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? path.Substring(prefix.Length).Replace('\\', '/') : path;

        private (IWpfTextView View, string Path)? EditorDocument(bool requireFocus)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (fileCommandTextManager == null || fileCommandComponents == null
                || Microsoft.VisualStudio.ErrorHandler.Failed(fileCommandTextManager.GetActiveView(requireFocus ? 1 : 0, null, out var native)) || native == null) return null;
            var view = fileCommandComponents.GetService<IVsEditorAdaptersFactoryService>().GetWpfTextView(native);
            if (view == null || view.IsClosed || !fileCommandComponents.GetService<ITextDocumentFactoryService>().TryGetTextDocument(view.TextBuffer, out var document)
                || !VsAdapterContext.IsFilePath(document.FilePath)) return null;
            // A drive-relative or virtual moniker must not acquire an identity from VS's working directory.
            return VsAdapterContext.NormalizePath(document.FilePath) is { } path &&
                string.Equals(document.FilePath.Replace('/', '\\'), path, StringComparison.OrdinalIgnoreCase) ? (view, path) : null;
        }


        private List<ComposerPrefillFile> SelectedTargets(FileCommandOrigin origin)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                // Menu-specific commands know their origin even if the popup changes DTE.ActiveWindow.
                // The keyboard command has no such privilege: a different tool window must never use a stale editor.
                var requireEditorFocus = origin == FileCommandOrigin.ActiveWindow;
                if (origin == FileCommandOrigin.ActiveWindow)
                {
                    var window = fileCommandDte?.ActiveWindow;
                    origin = FileCommandSelection.ResolveOrigin(origin,
                        string.Equals(window?.ObjectKind, EnvDTE.Constants.vsWindowKindSolutionExplorer, StringComparison.OrdinalIgnoreCase),
                        window?.Type == vsWindowType.vsWindowTypeDocument);
                }
                if (origin == FileCommandOrigin.SolutionExplorerMenu)
                {
                    return fileCommandDte == null ? new List<ComposerPrefillFile>() : ScopeExplorer.Selected(fileCommandDte,
                        ex => services.Logger.Debug("Reading a selected Solution Explorer target failed: " + ex.Message));
                }
                if (origin == FileCommandOrigin.EditorMenu && EditorDocument(requireEditorFocus) is { } active)
                {
                    var files = FileCommandSelection.Collect(new[] { active.Path }, entry => ((string)entry, null));
                    if (files.Count != 0) files[0].ProjectPath = ProjectFor(active.Path);
                    return files;
                }
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is ArgumentException || ex is InvalidCastException)
            {
                services.Logger.Debug("Reading the file command selection failed: " + ex.Message);
            }
            return new List<ComposerPrefillFile>();
        }

        public PompCommandActions(PompPackage package, PompServices services)
        {
            this.package = package;
            this.services = services;
        }

        /// <summary>Shows (creating if needed) the chat tool window and optionally moves focus into it.</summary>
        public async Task ShowChatAsync(bool focus)
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);

            var window = await package.ShowToolWindowAsync(typeof(PompChatToolWindow), 0, true, package.DisposalToken);
            if (window == null)
            {
                throw new InvalidOperationException("The POMP tool window could not be created.");
            }

            if (window.Frame is IVsWindowFrame frame)
            {
                frame.Show();
            }

            if (focus && window is PompChatToolWindow chat)
            {
                chat.Control.FocusChat();
            }
        }

        /// <summary>Editor to chat when the editor (or anything else) has focus; chat to editor when the chat has it.</summary>
        public async Task ToggleFocusAsync()
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);

            var existing = await package.FindToolWindowAsync(typeof(PompChatToolWindow), 0, false, package.DisposalToken);
            if (existing is PompChatToolWindow chat && await chat.Control.IsChatFocusedAsync())
            {
                await FocusEditorAsync();
                return;
            }

            await ShowChatAsync(focus: true);
        }

        /// <summary>Starts a fresh omp session by sending <c>session/new</c> to the session as if the page had.</summary>
        public async Task NewSessionAsync()
        {
            await ShowChatAsync(focus: false);
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);

            if (await package.FindToolWindowAsync(typeof(PompChatToolWindow), 0, false, package.DisposalToken) is PompChatToolWindow chat)
            {
                chat.Control.RequestNewSession();
            }
        }

        /// <summary>
        /// Ask in chat or move the question to the chat input. Without a selection the question's code is selected first (<see cref="CodeScopeSelection"/>).
        /// Without an editor to show it in the chat opens with the editor context switched on, for the user's own question.
        /// </summary>
        public async Task ShowInlineEditAsync()
        {
            var chat = SelectedChat();
            // The active editor (the one the menu or key was used in), never an earlier one: an editor without a POMP prompt of its
            // own (plain text) must not send the question to a code file that had the focus before.
            var view = await ActiveViewAsync();
            if (view != null)
            {
                await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                var automatic = IsAutomatic(view);
                var broker = view.GetMultiSelectionBroker();
                var original = broker.PrimarySelection;
                var snapshot = view.TextSnapshot;
                var selectionChanged = false;
                void Changed(object sender, EventArgs args) => selectionChanged = true;
                PromptTargetCatalog catalog;
                var fallbackRoot = PromptWorkspaceRoot();
                broker.MultiSelectionSessionChanged += Changed;
                try
                {
                    catalog = await Task.Run(() => BuildPromptCatalog(fallbackRoot), package.DisposalToken);
                }
                finally
                {
                    await services.JoinableTaskFactory.SwitchToMainThreadAsync();
                    broker.MultiSelectionSessionChanged -= Changed;
                }
                // Never bind the prompt to a different selection made while reading conversation history.
                if (selectionChanged || view.IsClosed || view.TextSnapshot != snapshot) return;
                if (await PrepareSelectionAsync(view, chat, automatic) is not { } items) return;
                PromptResult? question;
                try
                {
                    Func<System.Threading.CancellationToken, Task<string>>? captureSnapshot = items.Count == 0
                        ? token => CaptureEditorSnapshotAsync(view, chat, token) : null;
                    if (InlineEditorFeature.TryShowInlinePrompt(view, chat, catalog, items, captureSnapshot)) return;
                    question = InlineEditPrompt.AskExplorer(catalog, items, captureSnapshot);
                }
                finally
                {
                    // Restore the original selection as soon as the modal closes, even on cancellation.
                    if (automatic && !view.IsClosed && !view.Selection.IsEmpty)
                    {
                        var restored = TranslateSelection(original, view.TextSnapshot);
                        broker.SetSelectionRange(new[] { restored }, restored);
                    }
                }
                if (question != null) await RunPromptQuestionAsync(chat, question, view);
                return;
            }

            await PrefillChatAsync(chat, new ComposerPrefillPayload { IncludeEditorContext = true });
        }

        // ---- the code editor's POMP menu ----------------------------------------------------------------------------------

        public Task SendToTargetAsync(string kind, string id) => AddressSelectionAsync(new ComposerPrefillTarget { Kind = kind, Id = id });

        public Task PickTargetAsync() => AddressSelectionAsync(null);

        /// <summary>Adds the active selection, symbol, or file to the chat's work scope.</summary>
        public async Task AddFileToContextAsync()
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var chat = SelectedChat();
            if (EditorDocument(false) is { } active)
            {
                try
                {
                    var items = await CaptureScopeSelectionAsync(active.View, chat);
                    if (items == null) return;
                    List<ComposerPrefillFile> targets;
                    if (items.Count > 0)
                    {
                        targets = ScopeSpan.Expand(items);
                    }
                    else
                    {
                        targets = FileCommandSelection.Collect(new[] { active.Path }, entry => ((string)entry, null));
                        if (targets.Count == 0)
                        {
                            await SetStatusAsync(PompLanguage.Pick("POMP: 저장된 파일이 없어요.", "POMP: no saved file."));
                            return;
                        }
                        targets[0].ProjectPath = ProjectFor(active.Path);
                    }
                    await PrefillChatAsync(chat, new ComposerPrefillPayload { RequestFiles = targets, AppendRequestFiles = true });
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    await SetStatusAsync("POMP: " + FirstLine(ex.Message));
                }
                return;
            }

            var file = await ActiveFileAsync();
            if (file == null)
            {
                await SetStatusAsync(PompLanguage.Pick("POMP: 저장된 파일이 없어요.", "POMP: no saved file."));
                return;
            }
            file.ProjectPath = ProjectFor(file.FullPath);
            try
            {
                await PrefillChatAsync(chat, new ComposerPrefillPayload { RequestFiles = new List<ComposerPrefillFile> { file }, AppendRequestFiles = true });
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                await SetStatusAsync("POMP: " + FirstLine(ex.Message));
            }
        }

        /// <summary>
        /// The editor menu's "add to knowledge": the chat window with Tools › Knowledge's add form open and the selected lines (the caret line
        /// when nothing is selected) as the piece; there the person picks the knowledge by name or names a new one.
        /// </summary>
        public async Task AddToKnowledgeAsync()
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var chat = SelectedChat();
            if (EditorDocument(false) is not { } active)
            {
                await SetStatusAsync(PompLanguage.Pick("POMP: 저장된 파일이 열린 편집기가 없어요.", "POMP: no editor with a saved file is active."));
                return;
            }
            try
            {
                var snapshot = active.View.TextSnapshot;
                var readLines = KnowledgeLineFeature.CaptureLines(active.View, active.Path);
                var root = await services.Environment.GetWorkspaceRootAsync(package.DisposalToken);
                await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                if (!chat.IsSelected(services) || active.View.IsClosed || active.View.TextSnapshot != snapshot ||
                    !string.Equals(ViewPath(active.View), active.Path, StringComparison.OrdinalIgnoreCase)) { await MissingScopeAsync(); return; }
                chat.Session.RequireEditorRead(active.Path, root ?? "");
                await OpenKnowledgeAsync(chat, readLines());
            }
            catch (InvalidOperationException ex) { await SetStatusAsync("POMP: " + FirstLine(ex.Message)); }
        }

        private async Task OpenKnowledgeAsync(EditorChatSelection chat, KnowledgeDraft lines)
        {
            await ShowChatAsync(focus: true);
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            try
            {
                if (!chat.IsSelected(services)) { await ReportChatChangedAsync(); return; }
                chat.Session.OpenKnowledgeDraft(lines);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
            {
                // The knowledge refused these lines (a blank line, too many lines, a file outside the workspace, an engine still
                // starting): said in the status bar like this command's other reasons, not only in the log.
                await SetStatusAsync("POMP: " + FirstLine(ex.Message));
            }
        }

        /// <summary>The last active text editor (the one the editor menu was opened in), or null (on the UI thread).</summary>
        private async Task<Microsoft.VisualStudio.Text.Editor.IWpfTextView?> ActiveViewAsync()
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            if (fileCommandTextManager == null || fileCommandComponents == null) return null;
            // fMustHaveFocus = 0: the last active text view is the editor the menu was opened in.
            if (Microsoft.VisualStudio.ErrorHandler.Failed(fileCommandTextManager.GetActiveView(0, null, out var native)) || native == null) return null;
            var view = fileCommandComponents.GetService<IVsEditorAdaptersFactoryService>().GetWpfTextView(native);
            return view == null || view.IsClosed ? null : view;
        }

        private static string FirstLine(string message)
        {
            var end = message.IndexOfAny(new[] { '\r', '\n' });
            return end >= 0 ? message.Substring(0, end) : message;
        }

        public async Task ToggleInlineCompletionsAsync()
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var on = !services.Settings.InlineCompletionsEnabled;
            services.Settings.SetEditorFeatures(inlineCompletions: on);
            await SetStatusAsync(on
                ? PompLanguage.Pick("POMP: 인라인 자동완성을 켰어요.", "POMP: inline completions are on.")
                : PompLanguage.Pick("POMP: 인라인 자동완성을 껐어요.", "POMP: inline completions are off."));
        }

        public async Task ToggleCodeCaptionsAsync()
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var on = !services.Settings.CodeCaptionsEnabled;
            services.Settings.SetEditorFeatures(codeCaptions: on);
            await SetStatusAsync(on
                ? PompLanguage.Pick("POMP: 코드 캡션을 켰어요.", "POMP: code captions are on.")
                : PompLanguage.Pick("POMP: 코드 캡션을 껐어요.", "POMP: code captions are off."));
        }

        public async Task ToggleLiveFollowAsync()
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var on = !services.Settings.AppliedLiveFollowEnabled;
            services.Settings.SetLiveEditorFeatures(live: on);
            await SetStatusAsync(on
                ? PompLanguage.Pick("POMP: Live 변경 따라가기를 켰어요.", "POMP: Live edit following is on.")
                : PompLanguage.Pick("POMP: Live 변경 따라가기를 껐어요.", "POMP: Live edit following is off."));
        }

        public async Task ToggleLiveBookmarksAsync()
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var on = !services.Settings.AppliedLiveBookmarksEnabled;
            services.Settings.SetLiveEditorFeatures(bookmarks: on);
            await SetStatusAsync(on
                ? PompLanguage.Pick("POMP: 변경 북마크를 켰어요.", "POMP: edit bookmarks are on.")
                : PompLanguage.Pick("POMP: 변경 북마크를 껐어요.", "POMP: edit bookmarks are off."));
        }

        /// <summary>Hides or shows the Live change display; hiding never clears change traces.</summary>
        public async Task ToggleLiveChangesAsync()
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var on = !services.Settings.AppliedLiveChangesVisible;
            services.Settings.SetLiveEditorFeatures(changesVisible: on);
            await SetStatusAsync(on
                ? PompLanguage.Pick("POMP: Live 변경 내용을 표시해요.", "POMP: Live changes are shown.")
                : PompLanguage.Pick("POMP: Live 변경 내용을 숨겼어요. 변경 기록은 그대로예요.", "POMP: Live changes are hidden; the change record is kept."));
        }

        /// <summary>Drops this conversation's Live change marks in every file (the code stays as it is) and reports how many.</summary>
        public async Task ClearLiveChangesAsync()
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var cleared = services.EditorFollow.ClearChanges();
            await SetStatusAsync(PompLanguage.Pick("POMP: 변경 내용 표시 " + cleared + "개를 지웠어요. 코드는 그대로예요.", "POMP: cleared " + cleared + " Live change mark(s); the code is unchanged."));
        }

        /// <summary>Removes POMP's bookmarks (the user's own are kept) and reports the count or the failure in the status bar.</summary>
        public async Task CleanupPompBookmarksAsync()
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            string message;
            try
            {
                var removed = services.EditorFollow.CleanupPompBookmarks();
                message = PompLanguage.Pick("POMP: 책갈피 " + removed + "개를 정리했어요.", "POMP: removed " + removed + " POMP bookmark(s).");
            }
            catch (Exception ex)
            {
                services.Logger.Error("Cleaning up POMP bookmarks failed.", ex);
                message = PompLanguage.Pick("POMP: 책갈피 정리 실패 - " + ex.Message, "POMP: bookmark cleanup failed - " + ex.Message);
            }
            await SetStatusAsync(message);
        }

        /// <summary>Shows the chat and fills its input (the page gets it now, or with its ready snapshot when the window was just opened).</summary>
        private async Task PrefillChatAsync(EditorChatSelection chat, ComposerPrefillPayload prefill, Action? authorize = null)
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            if (!chat.IsSelected(services)) { await ReportChatChangedAsync(); return; }
            // Order assignments before workspace lookup and window activation. Reference insertions and
            // independent immediate questions do not compete with a draft's scope.
            var scope = !prefill.Send && !prefill.AppendRequestFiles && (prefill.RequestFiles != null || prefill.IncludeEditorContext)
                ? assignments.GetValue(chat.Session, _ => new ScopeAssignments()) : null;
            var version = scope == null ? 0 : ++scope.Latest;
            if (prefill.RequestFiles != null)
            {
                await SetDisplayPathsAsync(prefill.RequestFiles);
                await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                if (scope != null && version != scope.Latest) return;
            }
            // Only a plain basket attachment is addressed by physical path alone.
            if (prefill.Files != null && prefill.ReferenceOrder == null)
                foreach (var file in prefill.Files) file.ProjectPath = null;
            prefill.SessionId = chat.Id;
            // A first invocation can create the window and start the engine. Park the request on its still-unbound child
            // before showing it, rather than confusing the first confirmed identity with a switch to a different conversation.
            if (chat.Id.Length != 0)
            {
                if (!chat.IsSelected(services)) { await ReportChatChangedAsync(); return; }
                await ShowChatAsync(focus: true);
                await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                if (scope != null && version != scope.Latest) return;
            }
            authorize?.Invoke();
            if (!chat.IsSelected(services) || !chat.Session.PrefillComposer(prefill)) { await ReportChatChangedAsync(); return; }
            if (chat.Id.Length == 0) await ShowChatAsync(focus: true);
        }

        private Task ReportChatChangedAsync() => SetStatusAsync(PompLanguage.Pick(
            "POMP: 대화가 바뀌어 요청을 적용하지 않았어요.", "POMP: the conversation changed; the request was not applied."));

        /// <summary>Snapshots the clipboard on the paste event's UI thread, before any asynchronous workspace lookup.</summary>
        public async Task<List<ComposerPrefillFile>> ReadClipboardFilesAsync()
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var paths = new List<string>();
            byte[]? png = null;
            if (System.Windows.Clipboard.ContainsFileDropList())
            {
                foreach (var path in System.Windows.Clipboard.GetFileDropList()) if (!string.IsNullOrEmpty(path)) paths.Add(path!);
            }
            else if (System.Windows.Clipboard.GetData("PNG") is MemoryStream data)
            {
                png = data.ToArray(); // the image as the source program encoded it (transparency kept)
            }
            else if (System.Windows.Clipboard.ContainsImage() && System.Windows.Clipboard.GetImage() is System.Windows.Media.Imaging.BitmapSource image)
            {
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
                using var stream = new MemoryStream();
                encoder.Save(stream);
                png = stream.ToArray();
            }
            return await ComposerFiles.ResolveAsync(services.Environment, paths, png, package.DisposalToken).ConfigureAwait(false);
        }

        /// <summary>
        /// The files of a drag onto the chat page. No paths means a Solution Explorer drag (the page cannot read Visual Studio's
        /// project-item formats): the dragged items are Solution Explorer's selection, taken only while Solution Explorer is the active
        /// window, where the drag started. Everything Visual Studio is asked happens before the first wait: each return to a busy UI thread
        /// delays the chip the user is waiting for, so only the disk check leaves it.
        /// </summary>
        public async Task<List<ComposerPrefillFile>> DroppedFilesAsync(IReadOnlyList<string> paths)
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var explorer = paths.Count == 0;
            if (explorer) paths = SolutionExplorerSelection();
            var selected = watch.ElapsedMilliseconds;
            if (paths.Count == 0) return new List<ComposerPrefillFile>();
            var root = ScopeExplorer.Location()?.RootDirectory ?? VsAdapterContext.FallbackWorkspaceDirectory;
            var files = await Task.Run(() => ComposerFiles.Resolve(root, paths), package.DisposalToken);
            services.Logger.Info("Files dropped on the chat page: " + files.Count + (explorer ? " from Solution Explorer (selection read in " + selected + " ms)" : "")
                + ", ready in " + watch.ElapsedMilliseconds + " ms.");
            return files;
        }

        /// <summary>Files dragged onto the chat page, outside the message input, go into the context basket.</summary>
        public async Task DropIntoBasketAsync(IReadOnlyList<string> paths)
        {
            var chat = SelectedChat();
            var files = await DroppedFilesAsync(paths);
            if (files.Count > 0) chat.Session.PrefillComposer(new ComposerPrefillPayload { SessionId = chat.Id, Files = files });
        }

        private IReadOnlyList<string> SolutionExplorerSelection()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                if (!string.Equals(fileCommandDte?.ActiveWindow?.ObjectKind, EnvDTE.Constants.vsWindowKindSolutionExplorer, StringComparison.OrdinalIgnoreCase))
                    return Array.Empty<string>();
            }
            catch (System.Runtime.InteropServices.COMException) { return Array.Empty<string>(); }
            if (ScopeExplorer.SelectedFiles(package) is { } files) return files;
            // Dropping items into the basket still adds reference files, never a task scope.
            var targets = SelectedTargets(FileCommandOrigin.SolutionExplorerMenu);
            targets.RemoveAll(target => target.Kind != null);
            return targets.ConvertAll(target => target.FullPath);
        }

        /// <summary>The active document as a context-basket file (workspace-relative path with forward slashes when inside the workspace).</summary>
        private async Task<ComposerPrefillFile?> ActiveFileAsync()
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var dte = await package.GetServiceAsync(typeof(SDTE)) as DTE2;
            string? path;
            try { path = dte?.ActiveDocument?.FullName; }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is ArgumentException) { path = null; }
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            var full = Path.GetFullPath(path);
            return new ComposerPrefillFile { Path = WorkspacePath(full, await WorkspacePrefixAsync()), FullPath = full };
        }

        private async Task SetStatusAsync(string text)
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            if (await package.GetServiceAsync(typeof(SVsStatusbar)) is IVsStatusbar statusbar) statusbar.SetText(text);
        }

        private async Task FocusEditorAsync()
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);

            var dte = await package.GetServiceAsync(typeof(SDTE)) as DTE2;
            if (dte == null)
            {
                return;
            }

            try
            {
                var document = dte.ActiveDocument;
                if (document != null)
                {
                    document.Activate();
                    return;
                }

                // No document is open: hand focus back to the main window instead of leaving it in the chat.
                dte.MainWindow.Activate();
            }
            catch (Exception ex)
            {
                services.Logger.Warn("Returning focus to the editor failed.", ex);
            }
        }
    }
}
