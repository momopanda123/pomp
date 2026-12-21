using System;
using System.Collections.Generic;
using System.ComponentModel.Design;
using System.Linq;
using System.Threading;
using System.Windows.Threading;
using Microsoft.VisualStudio.Shell;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Ui;
using Pomp.VisualStudio.Composition;
using Pomp.VisualStudio.Interop;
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
            RegisterMenu(commandService, PompCommandIds.ChatMenu, ("채팅", "Chat"));
            RegisterMenu(commandService, PompCommandIds.FeaturesMenu, ("편집기 기능", "Editor Features"));
            Register(commandService, services, PompCommandIds.ShowChatView, "Show chat", () => actions.ShowChatAsync(focus: true));
            Register(commandService, services, PompCommandIds.OpenPomp, "Show chat", () => actions.ShowChatAsync(focus: true), ("POMP 열기", "Open POMP"));
            Register(commandService, services, PompCommandIds.NewSession, "New session", () => actions.NewSessionAsync(), ("새 대화", "New Conversation"));
            Register(commandService, services, PompCommandIds.InlineEdit, "Ask POMP", () => actions.ShowInlineEditAsync(), ("POMP에게 질문", "Ask POMP"));
            Register(commandService, services, PompCommandIds.CopyCodeReference, "Copy code reference", () => actions.UseCodeReferenceAsync(copy: true),
                CodeReferenceMenu.CopyLabel, isEnabled: actions.CanUseCodeReference);
            Register(commandService, services, PompCommandIds.InsertCodeReference, "Insert code reference", () => actions.UseCodeReferenceAsync(copy: false),
                CodeReferenceMenu.InsertLabel, isEnabled: actions.CanUseCodeReference);
            CodeReferenceMenu.Install();
            Register(commandService, services, PompCommandIds.ToggleFocus, "Toggle focus", () => actions.ToggleFocusAsync(), ("에디터 ↔ 채팅 포커스 전환", "Toggle Editor ↔ Chat Focus"));
            Register(commandService, services, PompCommandIds.AddFileToContext, "Add to context", () => actions.AddFileToContextAsync(),
                ("컨텍스트에 추가", "Add to Context"), isEnabled: () => actions.CanRequestSelection(FileCommandOrigin.EditorMenu));
            Register(commandService, services, PompCommandIds.RequestFiles, "Set request scope",
                () => actions.RequestFilesAsync(FileCommandOrigin.ActiveWindow), ("요청 범위 지정", "Set Request Scope"),
                isEnabled: () => actions.CanRequestSelection(FileCommandOrigin.ActiveWindow));
            RegisterExplorerCommands(commandService, services, actions);
            // The selected lines open the chat window's knowledge form, where the knowledge is picked by name or named.
            Register(commandService, services, PompCommandIds.KnowledgeTag, "Add to knowledge", () => actions.AddToKnowledgeAsync(),
                ("지식에 추가", "Add to Knowledge"), isEnabled: actions.CanAddKnowledge);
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
            var roster = new SendTargetRoster(services);
            RegisterSendToTargets(commandService, services, actions, FileCommandOrigin.EditorMenu, roster);
            RegisterSendToTargets(commandService, services, actions, FileCommandOrigin.SolutionExplorerMenu, roster);
        }

        private static OleMenuCommand RegisterMenu(OleMenuCommandService commands, int id,
            (string Korean, string English)? text = null, Func<bool>? isVisible = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var menu = new OleMenuCommand((sender, args) => { }, new CommandID(PompGuids.CommandSet, id));
            menu.BeforeQueryStatus += (sender, args) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (text != null) menu.Text = PompLanguage.Pick(text.Value.Korean, text.Value.English);
                if (isVisible != null) menu.Visible = isVisible();
            };
            commands.AddCommand(menu);
            return menu;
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
                    UiDispatch.Defer(DispatcherPriority.Background, "Expiring the Explorer selection cache", () => available = null);
                }
                return available.Value;
            }
            RegisterMenu(commands, PompCommandIds.ExplorerMenu, isVisible: HasSelection);

            Register(commands, services, PompCommandIds.AskExplorer, "Ask POMP about Explorer selection",
                () => actions.RequestFilesAsync(origin, ask: true), ("POMP에게 질문", "Ask POMP"), isVisible: HasSelection);
            Register(commands, services, PompCommandIds.CopyExplorerPaths, "Copy Explorer paths",
                () => actions.UseExplorerReferenceAsync(copy: true), CodeReferenceMenu.CopyPathsLabel, isVisible: HasSelection);
            Register(commands, services, PompCommandIds.InsertExplorerPaths, "Insert Explorer paths",
                () => actions.UseExplorerReferenceAsync(copy: false), CodeReferenceMenu.InsertPathsLabel, isVisible: HasSelection);

            Register(commands, services, PompCommandIds.AddExplorerFilesToContext, "Add selection to context",
                actions.AddExplorerFilesToContextAsync, ("컨텍스트에 추가", "Add to Context"),
                isVisible: HasSelection);
        }

        // Both submenus share one snapshot. Defer even the first access to the lazy conversation host
        // until after QueryStatus; roster files and run history are read only on a worker thread.
        private sealed class SendTargetRoster
        {
            private readonly PompServices services;
            private PompSession? owner;
            private string? workspace;
            private IReadOnlyList<EditorSendTarget>? cached;
            private bool reading;
            private DateTime refreshAfter;

            internal SendTargetRoster(PompServices services)
            {
                this.services = services;
                services.ActiveSessionChanged += (sender, args) =>
                    UiDispatch.Defer(DispatcherPriority.Background, "Refreshing send targets", Refresh);
            }

            internal IReadOnlyList<EditorSendTarget>? Snapshot
            {
                get
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    return owner != null && PompServices.Current == services && owner == services.ActiveSession
                        && owner.EditorSessionContext.WorkspaceRoot == workspace ? cached : null;
                }
            }

            internal void Refresh()
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (reading || PompServices.Current != services || (DateTime.UtcNow < refreshAfter && Snapshot != null)) return;
                reading = true;
                UiDispatch.Defer(DispatcherPriority.Background, "Reading send targets", () => Invoke(services, "Read send targets", ReadAsync));
            }

            private async Task ReadAsync()
            {
                await services.JoinableTaskFactory.SwitchToMainThreadAsync();
                try
                {
                    if (PompServices.Current != services) return;
                    var session = services.ActiveSession;
                    var root = session.EditorSessionContext.WorkspaceRoot;
                    var token = services.Package.DisposalToken;
                    var all = await Task.Run(() => session.ListEditorSendTargets(MenuItems - 1), token);
                    await services.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                    if (PompServices.Current != services || session != services.ActiveSession || root != session.EditorSessionContext.WorkspaceRoot) return;
                    owner = session;
                    workspace = root;
                    cached = all;
                    refreshAfter = DateTime.UtcNow.AddSeconds(1);
                }
                finally { reading = false; }
            }
        }

        private static void RegisterSendToTargets(OleMenuCommandService commandService, PompServices services, PompCommandActions actions,
            FileCommandOrigin origin, SendTargetRoster roster)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var explorer = origin == FileCommandOrigin.SolutionExplorerMenu;
            var start = explorer ? PompCommandIds.ExplorerTargetStart : PompCommandIds.SendToTargetStart;
            var menuId = explorer ? PompCommandIds.ExplorerTargetMenu : PompCommandIds.SendToTargetMenu;
            var menu = RegisterMenu(commandService, menuId, ("에이전트·팀에게", "To Agent or Team"));
            menu.BeforeQueryStatus += (sender, args) => roster.Refresh();

            var targets = new List<EditorSendTarget>();
            DynamicItemCommand? command = null;
            // A large roster: the recent entries, then the "find" entry last (always, so the whole roster is one step away).
            var large = false;
            int Shown() => large ? targets.Count + 1 : Math.Max(1, targets.Count);
            bool ShowAll(int index) => large && index == targets.Count;
            command = new DynamicItemCommand(start, Shown, (sender, args) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var index = command!.TakeIndex();
                var showAll = ShowAll(index);
                var target = !showAll && index < targets.Count ? targets[index] : null;
                if (target == null && !showAll) return;
                Invoke(services, "Send to agent or team", () => explorer
                    ? actions.RequestFilesAsync(origin, pickTarget: showAll, target: target == null ? null :
                        new ComposerPrefillTarget { Kind = target.Kind, Id = target.Id })
                    : showAll ? actions.PickTargetAsync() : actions.SendToTargetAsync(target!.Kind, target.Id));
            });
            command.BeforeQueryStatus += (sender, args) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var index = command!.TakeIndex();
                if (index == 0)
                {
                    // Freeze this popup's indices through invocation, even if a refresh finishes meanwhile.
                    // A cold cache can always open the searchable picker; it is not an empty roster.
                    var all = roster.Snapshot;
                    roster.Refresh();
                    targets.Clear();
                    large = all == null || all.Count > MenuItems;
                    if (all != null) targets.AddRange(large ? all.TakeWhile(target => target.Recent) : all);
                }
                var showAll = ShowAll(index);
                var target = !showAll && index < targets.Count ? targets[index] : null;
                command!.Visible = index == 0 || target != null || showAll;
                command.Enabled = target != null || showAll;
                command.Text = showAll ? PompLanguage.Pick("에이전트·팀 찾기", "Find Agent or Team") : MenuText(target != null ? target.Title : PompLanguage.Pick("(없음)", "(none)"));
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
        /// A DynamicItemStart command answers only for its own list and remembers which item VS requested.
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

            public int TakeIndex()
            {
                var id = MatchedCommandId;
                MatchedCommandId = 0;
                return id == 0 ? 0 : id - start;
            }

            public override bool DynamicItemMatch(int cmdId)
            {
                // The first id always answers: its status can determine how many items follow.
                if (cmdId < start || (cmdId > start && cmdId - start >= count())) return false;
                MatchedCommandId = cmdId;
                return true;
            }
        }

        private static void Invoke(PompServices services, string name, Func<Task> action)
        {
            _ = services.JoinableTaskFactory.RunAsync(async () =>
            {
                try { await action(); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { services.Logger.Error("The '" + name + "' command failed.", ex); }
            });
        }

        /// <param name="text">The menu text in Korean and English (POMP language option); null keeps the .vsct text.</param>
        /// <param name="isChecked">For an on/off command: whether it is on (shown as a check mark).</param>
        /// <param name="isEnabled">For a command that cannot always run: whether it can now (grayed out otherwise).</param>
        /// <param name="isVisible">For commands with DynamicVisibility: whether this selection supports the action.</param>
        private static void Register(OleMenuCommandService commandService, PompServices services, int commandId, string name, Func<Task> action,
            (string Korean, string English)? text = null, Func<bool>? isChecked = null, Func<bool>? isEnabled = null, Func<bool>? isVisible = null)
        {
            var id = new CommandID(PompGuids.CommandSet, commandId);
            var command = new OleMenuCommand((sender, args) => Invoke(services, name, action), id);
            if (text != null || isChecked != null || isEnabled != null || isVisible != null)
            {
                command.BeforeQueryStatus += (sender, args) =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    if (text != null) command.Text = PompLanguage.Pick(text.Value.Korean, text.Value.English);
                    if (isChecked != null) command.Checked = isChecked();
                    if (isVisible != null) command.Visible = command.Enabled = isVisible();
                    if (isEnabled != null) command.Enabled = isEnabled();
                };
            }

            commandService.AddCommand(command);
        }
    }
}
