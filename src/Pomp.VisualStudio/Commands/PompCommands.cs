using System;
using System.Collections.Generic;
using System.ComponentModel.Design;
using System.Linq;
using System.Threading;
using Microsoft.VisualStudio.Shell;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Ui;
using Pomp.VisualStudio.Composition;
using Task = System.Threading.Tasks.Task;

namespace Pomp.VisualStudio.Commands
{
    /// <summary>Registers the Pomp menu commands (see Pomp.vsct) with Visual Studio.</summary>
    internal static class PompCommands
    {
        public static async Task InitializeAsync(PompPackage package, PompServices services, CancellationToken cancellationToken)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

            if (!(await package.GetServiceAsync(typeof(IMenuCommandService)) is OleMenuCommandService commandService))
            {
                services.Logger.Error("IMenuCommandService is not available; Pomp commands are not registered.");
                return;
            }

            var actions = services.Commands;
            await actions.InitializeFileSelectionAsync();
            Register(commandService, services, PompCommandIds.ShowChatView, "Show chat", () => actions.ShowChatAsync(focus: true));
            Register(commandService, services, PompCommandIds.OpenPomp, "Show chat", () => actions.ShowChatAsync(focus: true), ("POMP 열기", "Open POMP"));
            Register(commandService, services, PompCommandIds.NewSession, "New session", () => actions.NewSessionAsync(), ("새 대화", "New Conversation"));
            Register(commandService, services, PompCommandIds.InlineEdit, "Ask POMP", () => actions.ShowInlineEditAsync(), ("POMP에게 질문", "Ask POMP"));
            Register(commandService, services, PompCommandIds.CopyCodeReference, "Copy code reference", () => actions.UseCodeReferenceAsync(copy: true),
                CodeReferenceMenu.CopyLabel);
            Register(commandService, services, PompCommandIds.InsertCodeReference, "Insert code reference", () => actions.UseCodeReferenceAsync(copy: false),
                CodeReferenceMenu.InsertLabel);
            CodeReferenceMenu.Install();
            Register(commandService, services, PompCommandIds.ToggleFocus, "Toggle focus", () => actions.ToggleFocusAsync(), ("에디터 ↔ 채팅 포커스 전환", "Toggle Editor ↔ Chat Focus"));
            Register(commandService, services, PompCommandIds.ExplainCode, "Explain code", () => actions.ExplainCodeAsync(), ("이 코드 설명", "Explain This Code"));
            Register(commandService, services, PompCommandIds.ReviewCode, "Review code", () => actions.ReviewCodeAsync(), ("이 코드 리뷰", "Review This Code"));
            Register(commandService, services, PompCommandIds.FixCode, "Fix code", () => actions.FixCodeAsync(), ("이 코드 고치기", "Fix This Code"));
            Register(commandService, services, PompCommandIds.WriteTests, "Write tests", () => actions.WriteTestsAsync(), ("테스트 작성", "Write Tests"));
            Register(commandService, services, PompCommandIds.AddFileToContext, "Add file to context", () => actions.AddFileToContextAsync(), ("컨텍스트 바구니에 추가", "Add to Context Basket"));
            Register(commandService, services, PompCommandIds.RequestFiles, "Set request scope",
                () => actions.RequestFilesAsync(FileCommandOrigin.ActiveWindow), ("요청 범위 지정", "Set Request Scope"),
                isEnabled: () => actions.CanRequestSelection(FileCommandOrigin.ActiveWindow));
            Register(commandService, services, PompCommandIds.RequestEditorFiles, "Request whole editor file",
                () => actions.RequestFilesAsync(FileCommandOrigin.EditorMenu), ("파일 전체에 요청", "Request Whole Files"),
                isEnabled: () => actions.CanRequestSelection(FileCommandOrigin.EditorMenu));
            RegisterExplorerCommands(commandService, services, actions);
            // The selected lines open the chat window's knowledge form, where the knowledge is picked by name or named.
            Register(commandService, services, PompCommandIds.KnowledgeTag, "Add to knowledge", () => actions.AddToKnowledgeAsync(),
                ("지식에 추가", "Add to Knowledge"), isEnabled: () => services.KnowledgeEditor != null);
            Register(commandService, services, PompCommandIds.ToggleInlineCompletions, "Toggle inline completions", () => actions.ToggleInlineCompletionsAsync(),
                ("인라인 자동완성", "Inline Completions"), () => services.Settings.InlineCompletionsEnabled);
            Register(commandService, services, PompCommandIds.ToggleCodeCaptions, "Toggle code captions", () => actions.ToggleCodeCaptionsAsync(),
                ("코드 캡션", "Code Captions"), () => services.Settings.CodeCaptionsEnabled);
            Register(commandService, services, PompCommandIds.ToggleLiveFollow, "Toggle Live edit following", () => actions.ToggleLiveFollowAsync(),
                ("Live 변경 따라가기", "Follow Live Edits"), () => services.Settings.AppliedLiveFollowEnabled);
            Register(commandService, services, PompCommandIds.ToggleLiveBookmarks, "Toggle POMP bookmarks", () => actions.ToggleLiveBookmarksAsync(),
                ("POMP 변경 북마크", "Bookmark POMP Edits"), () => services.Settings.AppliedLiveBookmarksEnabled);
            Register(commandService, services, PompCommandIds.ToggleLiveChanges, "Toggle Live changes", () => actions.ToggleLiveChangesAsync(),
                ("변경 내용 표시", "Show Changes"), () => services.Settings.AppliedLiveChangesVisible);
            Register(commandService, services, PompCommandIds.ClearLiveChanges, "Clear Live changes", () => actions.ClearLiveChangesAsync(),
                ("변경 내용 지우기", "Clear Changes"));
            Register(commandService, services, PompCommandIds.CleanupPompBookmarks, "Clean up POMP bookmarks", () => actions.CleanupPompBookmarksAsync(),
                ("POMP 책갈피 정리", "Clean up POMP bookmarks"));
            // The command keys come from Tools > Options > Pomp > Shortcuts (applied now and after every options apply).
            VsKeyBindings.Install(package, services);
            RegisterSendToTargets(commandService, services, actions, FileCommandOrigin.EditorMenu);
            RegisterSendToTargets(commandService, services, actions, FileCommandOrigin.SolutionExplorerMenu);
        }

        private static void RegisterExplorerCommands(OleMenuCommandService commands, PompServices services, PompCommandActions actions)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            const FileCommandOrigin origin = FileCommandOrigin.SolutionExplorerMenu;
            // Menu status may be requested repeatedly within one shell dispatch. Never reuse paths on invocation.
            bool? available = null;
            bool HasSelection()
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (!available.HasValue)
                {
                    available = actions.CanRequestSelection(origin);
                    _ = System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeAsync(() => { available = null; },
                        System.Windows.Threading.DispatcherPriority.Background);
                }
                return available.Value;
            }
            var menu = new OleMenuCommand((sender, args) => { }, new CommandID(PompGuids.CommandSet, PompCommandIds.ExplorerMenu));
            menu.BeforeQueryStatus += (sender, args) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                menu.Visible = HasSelection();
            };
            commands.AddCommand(menu);

            Register(commands, services, PompCommandIds.AskExplorer, "Ask POMP about Explorer selection",
                () => actions.RequestFilesAsync(origin, ask: true), ("POMP에게 질문", "Ask POMP"), isVisible: HasSelection);
            Register(commands, services, PompCommandIds.CopyExplorerPaths, "Copy Explorer paths",
                () => actions.UseExplorerReferenceAsync(copy: true), CodeReferenceMenu.CopyPathsLabel, isVisible: HasSelection);
            Register(commands, services, PompCommandIds.InsertExplorerPaths, "Insert Explorer paths",
                () => actions.UseExplorerReferenceAsync(copy: false), CodeReferenceMenu.InsertPathsLabel, isVisible: HasSelection);

            void Preset(int id, string korean, string english, string koPrompt, string enPrompt) =>
                Register(commands, services, id, english, () => actions.RequestFilesAsync(origin, PompLanguage.Pick(koPrompt, enPrompt)), (korean, english));

            Preset(PompCommandIds.ExplainExplorerSelection, "이 코드 설명", "Explain This Code",
                "선택한 대상의 역할과 주요 동작을 설명해 줘. 코드는 변경하지 마.",
                "Explain the purpose and main behavior of the selection. Do not change the code.");
            Preset(PompCommandIds.ReviewExplorerSelection, "이 코드 리뷰", "Review This Code",
                "선택한 대상의 버그·보안·성능 문제를 근거와 함께 리뷰해 줘. 코드는 변경하지 마.",
                "Review the selection for bugs, security and performance issues. Cite evidence and do not change the code.");
            Preset(PompCommandIds.FixExplorerSelection, "이 코드 고치기", "Fix This Code",
                "선택한 대상에서 문제의 원인을 찾아 고치고 검증해 줘.",
                "Find the cause of the problem in the selection, fix it and verify the change.");
            Preset(PompCommandIds.WriteExplorerTests, "테스트 작성", "Write Tests",
                "기존 테스트 방식에 맞춰 선택한 대상의 정상·경계·오류 사례를 검증하는 테스트를 작성해 줘.",
                "Write tests for normal, edge and error cases in the selection using the existing test conventions.");
            Register(commands, services, PompCommandIds.AddExplorerFilesToContext, "Add selected files to context",
                actions.AddExplorerFilesToContextAsync, ("컨텍스트 바구니에 추가", "Add to Context Basket"),
                isVisible: actions.CanAddExplorerFiles);
        }

        /// <summary>
        /// POMP > To Agent or Team in the code editor. A small roster (up to <see cref="MenuItems"/>) is listed whole; a larger one lists
        /// only the agents and teams sent to recently in this workspace and ends in "Find agent or team", which opens the chat's
        /// send-target picker (searchable). The roster is read each time the submenu opens; choosing an entry fills the chat input with that
        /// send target and the editor context. "(none)" when the workspace has neither.
        /// </summary>
        private static void RegisterSendToTargets(OleMenuCommandService commandService, PompServices services, PompCommandActions actions, FileCommandOrigin origin)
        {
            var explorer = origin == FileCommandOrigin.SolutionExplorerMenu;
            var start = explorer ? PompCommandIds.ExplorerTargetStart : PompCommandIds.SendToTargetStart;
            var menuId = explorer ? PompCommandIds.ExplorerTargetMenu : PompCommandIds.SendToTargetMenu;
            var menu = new OleMenuCommand((sender, args) => { }, new CommandID(PompGuids.CommandSet, menuId));
            menu.BeforeQueryStatus += (sender, args) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                menu.Text = PompLanguage.Pick("에이전트·팀에게", "To Agent or Team");
            };
            commandService.AddCommand(menu);

            var targets = new System.Collections.Generic.List<EditorSendTarget>();
            DynamicItemCommand? command = null;
            int Index() => command!.MatchedCommandId == 0 ? 0 : command.MatchedCommandId - start;
            // A large roster: the recent entries, then the "find" entry last (always, so the whole roster is one step away).
            var large = false;
            int Shown() => large ? targets.Count + 1 : Math.Max(1, targets.Count);
            bool ShowAll(int index) => large && index == targets.Count;
            command = new DynamicItemCommand(start, Shown, (sender, args) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var index = Index();
                command!.MatchedCommandId = 0;
                var showAll = ShowAll(index);
                var target = !showAll && index < targets.Count ? targets[index] : null;
                if (target == null && !showAll) return;
                _ = services.JoinableTaskFactory.RunAsync(async () =>
                {
                    try
                    {
                        if (explorer)
                            await actions.RequestFilesAsync(origin, pickTarget: showAll, target: target == null ? null :
                                new ComposerPrefillTarget { Kind = target.Kind, Id = target.Id });
                        else if (showAll) await actions.PickTargetAsync();
                        else await actions.SendToTargetAsync(target!.Kind, target.Id);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { services.Logger.Error("The 'Send to agent or team' command failed.", ex); }
                });
            });
            command.BeforeQueryStatus += (sender, args) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var index = Index();
                if (index == 0)
                {
                    targets.Clear(); large = false;
                    try
                    {
                        var all = services.ActiveSession.ListEditorSendTargets(MenuItems - 1);
                        large = all.Count > MenuItems;
                        targets.AddRange(large ? all.Where(target => target.Recent) : all);
                    }
                    catch (Exception ex) { services.Logger.Debug("Reading the agent roster for the editor menu failed: " + ex.Message); }
                }
                var showAll = ShowAll(index);
                var target = !showAll && index < targets.Count ? targets[index] : null;
                command!.Visible = index == 0 || target != null || showAll;
                command.Enabled = target != null || showAll;
                command.Text = showAll ? PompLanguage.Pick("에이전트·팀 찾기", "Find Agent or Team") : MenuText(target != null ? target.Title : PompLanguage.Pick("(없음)", "(none)"));
                command.MatchedCommandId = 0;
            };
            commandService.AddCommand(command);
        }

        /// <summary>
        /// A roster up to this size is listed whole in the editor's target submenu; a larger one lists at most this many minus one recent
        /// entries plus "Find agent or team" (the chat's searchable picker), so the submenu stays short whatever the roster's size.
        /// </summary>
        private const int MenuItems = 8;

        /// <summary>A roster title as menu text: control characters become spaces and '&amp;' is doubled so VS does not read it as a mnemonic.</summary>
        private static string MenuText(string title)
        {
            var chars = new char[title.Length * 2];
            var n = 0;
            foreach (var c in title)
            {
                if (c == '&') { chars[n++] = '&'; chars[n++] = '&'; }
                else chars[n++] = char.IsControl(c) ? ' ' : c;
            }
            return new string(chars, 0, n);
        }

        /// <summary>
        /// A DynamicItemStart command answers only for its own roster and remembers which item VS requested.
        /// </summary>
        private sealed class DynamicItemCommand : OleMenuCommand
        {
            private readonly int start;
            private readonly Func<int> count;

            public DynamicItemCommand(int start, Func<int> count, EventHandler invoke) : base(invoke, new CommandID(PompGuids.CommandSet, start))
            {
                this.start = start;
                this.count = count;
            }

            public override bool DynamicItemMatch(int cmdId)
            {
                // The first id always answers: its status reads the roster, which sets how many follow.
                if (cmdId < start || (cmdId > start && cmdId - start >= count())) return false;
                MatchedCommandId = cmdId;
                return true;
            }
        }

        /// <param name="text">The menu text in Korean and English (POMP language option); null keeps the .vsct text.</param>
        /// <param name="isChecked">For an on/off command: whether it is on (shown as a check mark).</param>
        /// <param name="isEnabled">For a command that cannot always run: whether it can now (grayed out otherwise).</param>
        /// <param name="isVisible">For commands with DynamicVisibility: whether this selection supports the action.</param>
        private static void Register(OleMenuCommandService commandService, PompServices services, int commandId, string name, Func<Task> action,
            (string Korean, string English)? text = null, Func<bool>? isChecked = null, Func<bool>? isEnabled = null, Func<bool>? isVisible = null)
        {
            var id = new CommandID(PompGuids.CommandSet, commandId);
            var command = new OleMenuCommand(
                (sender, args) =>
                {
                    _ = services.JoinableTaskFactory.RunAsync(async () =>
                    {
                        try
                        {
                            await action();
                        }
                        catch (OperationCanceledException)
                        {
                            // Package disposed while the command ran.
                        }
                        catch (Exception ex)
                        {
                            services.Logger.Error("The '" + name + "' command failed.", ex);
                        }
                    });
                },
                id);
            if (text != null || isChecked != null || isEnabled != null || isVisible != null)
            {
                command.BeforeQueryStatus += (sender, args) =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    if (text != null) command.Text = PompLanguage.Pick(text.Value.Korean, text.Value.English);
                    if (isChecked != null) command.Checked = isChecked();
                    if (isEnabled != null) command.Enabled = isEnabled();
                    if (isVisible != null) command.Visible = isVisible();
                };
            }

            commandService.AddCommand(command);
        }
    }
}
