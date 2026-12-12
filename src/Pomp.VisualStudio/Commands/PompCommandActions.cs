using System;
using System.Collections.Generic;
using System.IO;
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
    internal sealed class PompCommandActions
    {
        private readonly PompPackage package;
        private readonly PompServices services;
        private DTE2? fileCommandDte;
        private IVsTextManager? fileCommandTextManager;
        private IComponentModel? fileCommandComponents;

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
            return SelectedTargets(origin).Count > 0;
        }

        internal bool CanAddExplorerFiles()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var targets = SelectedTargets(FileCommandOrigin.SolutionExplorerMenu);
            return targets.Count > 0 && targets.TrueForAll(target => target.Kind == null);
        }

        internal async Task UseCodeReferenceAsync(bool copy)
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var chat = copy ? (EditorChatSelection?)null : SelectedChat();
            var active = EditorDocument(requireFocus: false);
            if (active == null)
            {
                await SetStatusAsync(PompLanguage.Pick("POMP: 파일의 텍스트 편집기를 활성화하세요.", "POMP: activate a file's text editor."));
                return;
            }

            try
            {
                // Capture before looking up the workspace or showing a window: neither focus nor subsequent edits can change this text.
                var reference = EditorCodeReference.Capture(active.Value.View, active.Value.Path);
                reference.Path = WorkspacePath(reference.Path, await WorkspacePrefixAsync());
                if (reference.Path.Length > CodeReference.MaxPathLength)
                    throw new InvalidOperationException(PompLanguage.Pick("코드 참조 경로가 너무 길어요.", "The code reference path is too long."));

                if (chat is EditorChatSelection selected)
                {
                    await PrefillChatAsync(selected, new ComposerPrefillPayload { CodeReference = reference });
                }
                else
                {
                    await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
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
        internal async Task RequestFilesAsync(FileCommandOrigin origin, string? text = null, bool pickTarget = false, ComposerPrefillTarget? target = null, bool ask = false)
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
            var prefill = new ComposerPrefillPayload { RequestFiles = targets, Text = text, PickTarget = pickTarget, Target = target };
            if (ask)
            {
                var result = InlineEditPrompt.AskExplorer();
                if (result == null) return;
                prefill.Text = result.Text;
                prefill.Send = result.Action == PromptAction.Ask;
            }
            await SetDisplayPathsAsync(targets);
            await PrefillChatAsync(chat, prefill);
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
            var files = SelectedTargets(FileCommandOrigin.SolutionExplorerMenu);
            if (files.Count == 0 || files.Exists(file => file.Kind != null))
            {
                await SetStatusAsync(PompLanguage.Pick("POMP: 참고할 파일만 선택하세요.", "POMP: select only files to attach as references."));
                return;
            }
            await SetDisplayPathsAsync(files);
            await PrefillChatAsync(chat, new ComposerPrefillPayload { Files = files });
        }

        private async Task SetDisplayPathsAsync(List<ComposerPrefillFile> targets)
        {
            var prefix = await WorkspacePrefixAsync();
            foreach (var target in targets) target.Path = WorkspacePath(target.FullPath, prefix);
        }

        private async Task<string?> WorkspacePrefixAsync()
        {
            var root = await services.Environment.GetWorkspaceRootAsync(package.DisposalToken);
            return string.IsNullOrEmpty(root) ? null : Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        }

        private static string WorkspacePath(string path, string? prefix) =>
            prefix != null && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? path.Substring(prefix.Length).Replace('\\', '/') : path;

        private (IWpfTextView View, string Path)? EditorDocument(bool requireFocus)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (fileCommandTextManager == null || fileCommandComponents == null
                || Microsoft.VisualStudio.ErrorHandler.Failed(fileCommandTextManager.GetActiveView(requireFocus ? 1 : 0, null, out var native)) || native == null) return null;
            var view = fileCommandComponents.GetService<IVsEditorAdaptersFactoryService>().GetWpfTextView(native);
            if (view == null || view.IsClosed || !fileCommandComponents.GetService<ITextDocumentFactoryService>().TryGetTextDocument(view.TextBuffer, out var document)
                || string.IsNullOrWhiteSpace(document.FilePath)) return null;
            return (view, document.FilePath);
        }

        private static (string Path, string? Kind)? ExplorerTarget(object entry)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(entry is UIHierarchyItem item)) return null;
            switch (item.Object)
            {
                case EnvDTE.Solution solution:
                    return (solution.FullName, "solution");
                case Project project:
                    if (Guid.TryParse(project.Kind, out var projectKind) && projectKind == SolutionAdapter.SolutionFolderTypeGuid) return null;
                    return (project.FullName, "project");
                case ProjectItem node:
                    var kind = node.Kind;
                    var folder = string.Equals(kind, EnvDTE.Constants.vsProjectItemKindPhysicalFolder, StringComparison.OrdinalIgnoreCase);
                    if (!folder && !string.Equals(kind, EnvDTE.Constants.vsProjectItemKindPhysicalFile, StringComparison.OrdinalIgnoreCase)) return null;
                    // Some project systems expose folders through FullPath but not FileNames.
                    var path = node.FileCount > 0 ? node.FileNames[1] : node.Properties?.Item("FullPath")?.Value as string;
                    return path == null ? null : (path, folder ? "folder" : null);
                default:
                    return null;
            }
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
                    var items = fileCommandDte?.ToolWindows.SolutionExplorer.SelectedItems as Array;
                    return items == null ? new List<ComposerPrefillFile>() : FileCommandSelection.Collect(items, ExplorerTarget,
                        ex => services.Logger.Debug("Reading a selected Solution Explorer target failed: " + ex.Message));
                }
                if (origin == FileCommandOrigin.EditorMenu && EditorDocument(requireEditorFocus) is { } active)
                    return FileCommandSelection.Collect(new[] { active.Path }, entry => ((string)entry, null));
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
        /// The POMP prompt at the selection with "ask in chat" as its main action (its other action previews an edit, unavailable where
        /// the code cannot be edited). Without a selection the question's code is selected first (<see cref="CodeScopeSelection"/>).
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
                await SelectQuestionScopeAsync(view);
                await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                if (!chat.IsSelected(services)) { await ReportChatChangedAsync(); return; }
                if (!view.IsClosed && InlineEditorFeature.TryShowInlinePrompt(view, chat, PromptAction.Ask)) return;
            }

            await PrefillChatAsync(chat, new ComposerPrefillPayload { IncludeEditorContext = true });
        }

        // ---- the code editor's POMP menu ----------------------------------------------------------------------------------

        /// <summary>Asks the chat to explain the selected code; the message is sent at once with the editor context.</summary>
        public Task ExplainCodeAsync() => SendCodeRequestAsync(
            "에디터에서 선택한 코드를 설명해 줘. 무엇을 하는지, 입력과 결과, 주의할 점을 짧게 정리해 줘.",
            "Explain the code selected in the editor: what it does, its inputs and results, and anything to watch out for.");

        /// <summary>Asks the chat to review the selected code without changing it; sent at once with the editor context.</summary>
        public Task ReviewCodeAsync() => SendCodeRequestAsync(
            "에디터에서 선택한 코드를 리뷰해 줘. 버그, 예외 처리, 보안, 성능 문제를 근거와 함께 알려 주고, 코드는 직접 바꾸지 마.",
            "Review the code selected in the editor: point out bugs, error handling, security and performance problems with reasons. Do not change the code.");

        /// <summary>Asks the chat to fix the selected code; sent at once with the editor context.</summary>
        public Task FixCodeAsync() => SendCodeRequestAsync(
            "에디터에서 선택한 코드의 문제를 찾아 원인을 먼저 짧게 설명하고 고쳐 줘.",
            "Find and fix the problem in the code selected in the editor. Briefly explain the cause first.");

        /// <summary>Asks the chat to write unit tests for the selected code; sent at once with the editor context.</summary>
        public Task WriteTestsAsync() => SendCodeRequestAsync(
            "에디터에서 선택한 코드의 단위 테스트를 작성해 줘. 이 솔루션의 테스트 프레임워크와 기존 테스트 위치·스타일을 따르고, 정상·경계·오류 경우를 다뤄 줘.",
            "Write unit tests for the code selected in the editor. Follow this solution's test framework and the existing test locations and style, and cover normal, edge and error cases.");

        /// <summary>One of the code requests: the question's code is selected when nothing is, then the request is sent with the editor context.</summary>
        private async Task SendCodeRequestAsync(string korean, string english)
        {
            var chat = SelectedChat();
            var view = await ActiveViewAsync();
            await SelectQuestionScopeAsync(view);
            // Nothing could be selected (a blank line between members, no editor): the request names the code at the caret instead of
            // a selection that does not exist.
            var text = PompLanguage.Pick(korean, english);
            if (view == null || view.IsClosed || view.Selection.IsEmpty)
                text = text.Replace("에디터에서 선택한 코드", "에디터 커서 위치의 코드").Replace("the code selected in the editor", "the code at the editor's caret");
            await PrefillChatAsync(chat, new ComposerPrefillPayload { Text = text, IncludeEditorContext = true, Send = true });
        }

        /// <summary>Selects the code a question is about when the editor has no selection (<see cref="CodeScopeSelection"/>); never fails the command.</summary>
        private async Task SelectQuestionScopeAsync(Microsoft.VisualStudio.Text.Editor.IWpfTextView? view)
        {
            if (view == null) return;
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            if (!(await package.GetServiceAsync(typeof(SComponentModel)) is IComponentModel components)) return;
            try { await CodeScopeSelection.SelectAsync(view, components, services.JoinableTaskFactory, package.DisposalToken); }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { services.Logger.Debug("Selecting the question's code failed: " + ex.Message); }
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
        }

        /// <summary>A question from the POMP prompt: into the chat input with the editor context on, sent at once when <paramref name="send"/>.</summary>
        public Task AskInChatAsync(EditorChatSelection chat, string text, bool send) => PrefillChatAsync(chat, new ComposerPrefillPayload { Text = text, IncludeEditorContext = true, Send = send });

        /// <summary>The editor menu's "to agent or team": the chat input with that one-message send target and the editor context on.</summary>
        public Task SendToTargetAsync(string kind, string id) => PrefillChatAsync(SelectedChat(), new ComposerPrefillPayload { IncludeEditorContext = true, Target = new ComposerPrefillTarget { Kind = kind, Id = id } });

        /// <summary>The editor menu's "show all": the chat's send-target picker, with the editor context on.</summary>
        public Task PickTargetAsync() => PrefillChatAsync(SelectedChat(), new ComposerPrefillPayload { IncludeEditorContext = true, PickTarget = true });

        /// <summary>Adds the active file to the chat's context basket.</summary>
        public async Task AddFileToContextAsync()
        {
            var chat = SelectedChat();
            var file = await ActiveFileAsync();
            if (file == null)
            {
                await SetStatusAsync(PompLanguage.Pick("POMP: 저장된 파일이 열린 편집기가 없어요.", "POMP: no editor with a saved file is active."));
                return;
            }

            await PrefillChatAsync(chat, new ComposerPrefillPayload { Files = new List<ComposerPrefillFile> { file } });
        }

        /// <summary>
        /// The editor menu's "add to knowledge": the chat window with Tools › Knowledge's add form open and the selected lines (the caret line
        /// when nothing is selected) as the piece; there the person picks the knowledge by name or names a new one.
        /// </summary>
        public async Task AddToKnowledgeAsync()
        {
            var chat = SelectedChat();
            var lines = await ReadKnowledgeLinesAsync();
            if (lines == null) return;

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

        /// <summary>The lines for a knowledge piece (see <see cref="ActiveLinesAsync"/>); null when there are none, with the reason in the status bar.</summary>
        private async Task<KnowledgeDraft?> ReadKnowledgeLinesAsync()
        {
            try
            {
                var lines = await ActiveLinesAsync();
                if (lines == null) await SetStatusAsync(PompLanguage.Pick("POMP: 저장된 파일이 열린 편집기가 없어요.", "POMP: no editor with a saved file is active."));
                return lines;
            }
            catch (InvalidOperationException ex)
            {
                await SetStatusAsync("POMP: " + FirstLine(ex.Message));
                return null;
            }
        }

        /// <summary>
        /// The selected lines of the active text editor, or its caret line when nothing is selected, with their text and the document's full
        /// path (a selection that ends at column 1 leaves that line out, as the chat's editor context does). Null without an editor of a file.
        /// </summary>
        private async Task<KnowledgeDraft?> ActiveLinesAsync()
        {
            var active = await ActiveFileViewAndPathAsync();
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            return active == null ? null : KnowledgeLineFeature.ReadLines(active.Value.View, active.Value.Path);
        }

        /// <summary>The active text editor and the full path of its file; null without an editor of a file (on the UI thread).</summary>
        private async Task<(Microsoft.VisualStudio.Text.Editor.IWpfTextView View, string Path)?> ActiveFileViewAndPathAsync()
        {
            var view = await ActiveViewAsync();
            if (view == null || !(await package.GetServiceAsync(typeof(SComponentModel)) is IComponentModel components)
                || !components.GetService<ITextDocumentFactoryService>().TryGetTextDocument(view.TextBuffer, out var document)) return null;
            var path = VsAdapterContext.IsFilePath(document.FilePath) ? VsAdapterContext.NormalizePath(document.FilePath) : null;
            if (path == null) return null;
            return (view, path);
        }

        /// <summary>The last active text editor (the one the editor menu was opened in), or null (on the UI thread).</summary>
        private async Task<Microsoft.VisualStudio.Text.Editor.IWpfTextView?> ActiveViewAsync()
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            if (!(await package.GetServiceAsync(typeof(SVsTextManager)) is IVsTextManager textManager)
                || !(await package.GetServiceAsync(typeof(SComponentModel)) is IComponentModel components)) return null;
            // fMustHaveFocus = 0: the last active text view is the editor the menu was opened in.
            if (Microsoft.VisualStudio.ErrorHandler.Failed(textManager.GetActiveView(0, null, out var native)) || native == null) return null;
            var view = components.GetService<IVsEditorAdaptersFactoryService>().GetWpfTextView(native);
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
        private async Task PrefillChatAsync(EditorChatSelection chat, ComposerPrefillPayload prefill)
        {
            prefill.SessionId = chat.Id;
            // A first invocation can create the window and start the engine. Park the request on its still-unbound child
            // before showing it, rather than confusing the first confirmed identity with a switch to a different conversation.
            if (chat.Id.Length != 0)
            {
                if (!chat.IsSelected(services)) { await ReportChatChangedAsync(); return; }
                await ShowChatAsync(focus: true);
            }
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
        /// window, where the drag started.
        /// </summary>
        public async Task<List<ComposerPrefillFile>> DroppedFilesAsync(IReadOnlyList<string> paths)
        {
            if (paths.Count == 0) paths = await SolutionExplorerSelectionAsync();
            return paths.Count == 0 ? new List<ComposerPrefillFile>() : await ComposerFiles.ResolveAsync(services.Environment, paths, null, package.DisposalToken);
        }

        /// <summary>Files dragged onto the chat page, outside the message input, go into the context basket.</summary>
        public async Task DropIntoBasketAsync(IReadOnlyList<string> paths)
        {
            var chat = SelectedChat();
            var files = await DroppedFilesAsync(paths);
            if (files.Count > 0) chat.Session.PrefillComposer(new ComposerPrefillPayload { SessionId = chat.Id, Files = files });
        }

        private async Task<IReadOnlyList<string>> SolutionExplorerSelectionAsync()
        {
            await services.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            try
            {
                if (!string.Equals(fileCommandDte?.ActiveWindow?.ObjectKind, EnvDTE.Constants.vsWindowKindSolutionExplorer, StringComparison.OrdinalIgnoreCase))
                    return Array.Empty<string>();
            }
            catch (System.Runtime.InteropServices.COMException) { return Array.Empty<string>(); }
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
