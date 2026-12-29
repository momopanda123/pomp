using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;
using Pomp.Permissions;
using Pomp.Protocol;
using Pomp.Tools;
using Pomp.Ui;

namespace Pomp.Features
{
    /// <summary>
    /// <c>pomp_settings</c>: read-only facts about POMP itself for the model — the keyboard shortcuts of the chat window and of the
    /// Visual Studio commands as they are set right now, the main settings and where each one is changed. A question about POMP's
    /// own keys or settings is then answered from the live values instead of "there is nothing". Never changes anything.
    /// </summary>
    internal sealed class PompSettingsTool : IHostTool
    {
        private const string OptionsPage = "Tools > Options > Pomp";
        private const string ShortcutsPage = OptionsPage + " > Shortcuts";
        private readonly IPompSettings settings;
        private readonly IPompHostEnvironment environment;

        public PompSettingsTool(IPompSettings settings, IPompHostEnvironment environment)
        {
            this.settings = settings;
            this.environment = environment;
        }

        public HostToolDefinition Definition { get; } = new HostToolDefinition
        {
            Name = "pomp_settings",
            Label = "POMP settings",
            Description = "Read POMP's own current configuration: the keyboard shortcuts of the chat window and of the Visual Studio editor commands "
                + "(all set in Tools > Options > Pomp > Shortcuts), the main settings (approval mode, model, thinking level, language, editor context "
                + "default, extension and network options) and where each one is changed. Use it whenever the user asks how to do something in POMP, "
                + "which key does what, or where a POMP setting lives. Read-only; it changes nothing.",
            Parameters = new JObject { ["type"] = "object", ["properties"] = new JObject(), ["additionalProperties"] = false },
        };

        public PermissionKind ResolvePermission(HostToolInvocation invocation) => PermissionKind.None;

        public Task<PermissionRequest?> DescribePermissionAsync(HostToolInvocation invocation, CancellationToken cancellationToken) => Task.FromResult<PermissionRequest?>(null);

        public Task<HostToolResult> ExecuteAsync(HostToolInvocation invocation, CancellationToken cancellationToken) =>
            Task.FromResult(HostToolResult.Text(Snapshot().ToString(Formatting.None)));

        /// <summary>The facts as the model receives them.</summary>
        public JObject Snapshot()
        {
            var chat = (settings as IUiShortcutSettings)?.Shortcuts ?? new UiShortcutsPayload();
            var editor = (settings as IEditorShortcutSettings)?.EditorShortcuts ?? new EditorShortcutsPayload();
            return new JObject
            {
                ["pompVersion"] = environment.HostVersion,
                ["shortcuts"] = new JObject
                {
                    ["where"] = ShortcutsPage + " (every key below; the Visual Studio command keys are applied to the IDE's key bindings when the options are applied)",
                    ["chatWindow"] = new JObject
                    {
                        ["send"] = chat.Send + (chat.Send == "Ctrl+Enter" ? " (Enter inserts a line break)" : " (Shift+Enter inserts a line break, Ctrl+Enter steers the running task)"),
                        ["pickSendTarget"] = Key(chat.SendTargetPicker),
                        ["previousSendTarget"] = Key(chat.PreviousTarget),
                        ["nextSendTarget"] = Key(chat.NextTarget),
                        ["previousChatTab"] = Key(chat.PreviousChatTab) + " (also while typing; wraps around)",
                        ["nextChatTab"] = Key(chat.NextChatTab) + " (also while typing; wraps around)",
                        ["contextBasket"] = Key(chat.ContextBasket) + " (arrow keys move between its files, Space checks one)",
                        ["includeEditorContext"] = Key(chat.EditorContext),
                        ["liveFollow"] = Key(chat.LiveFollow) + " (host-only; no model call)",
                        ["liveBookmarks"] = Key(chat.LiveBookmarks) + " (host-only; no model call)",
                        ["permissionModePicker"] = Key(chat.PermissionMode),
                        ["allowRequest"] = Key(chat.Allow),
                        ["denyRequest"] = Key(chat.Deny),
                        ["toggleEditorChatFocus"] = Key(editor.ToggleFocus),
                    },
                    ["visualStudio"] = new JObject
                    {
                        ["explainThisCode"] = Key(editor.ExplainCode) + " (text editor)",
                        ["reviewThisCode"] = Key(editor.ReviewCode) + " (text editor)",
                        ["fixThisCode"] = Key(editor.FixCode) + " (text editor)",
                        ["writeTests"] = Key(editor.WriteTests) + " (text editor)",
                        ["addFileToChatContext"] = Key(editor.AddFileToContext) + " (text editor)",
                        ["inlineEdit"] = Key(editor.InlineEdit) + " (text editor)",
                        ["addToKnowledge"] = Key(editor.KnowledgeTag) + " (text editor)",
                        ["openPomp"] = Key(editor.OpenPomp) + " (global)",
                        ["newConversation"] = Key(editor.NewConversation) + " (global)",
                        ["toggleEditorChatFocus"] = Key(editor.ToggleFocus) + " (global)",
                        ["liveFollow"] = Key(editor.LiveFollow) + " (global; no model call)",
                        ["liveBookmarks"] = Key(editor.LiveBookmarks) + " (global; no model call)",
                    },
                    ["mouse"] = "The editor commands are in the editor's right-click POMP menu; Live and bookmarks are icons above the chat input; View > Other Windows > POMP opens the chat window.",
                },
                ["settings"] = new JObject
                {
                    ["where"] = OptionsPage,
                    ["approvalMode"] = settings.ApprovalMode.ToCliValue() + " (also the first chip of the chat composer bar)",
                    ["model"] = settings.Model ?? "default (the model chip in the composer bar)",
                    ["helperModel"] = ((settings as IInlineModelSettings)?.InlineModel is string helper && helper.Length > 0) ? helper : "auto (@smol)",
                    ["modelRoles"] = ModelRolesSnapshot((settings as IModelRoleSettings)?.ModelRoles),
                    ["extendedContext"] = (settings as IModelContextSettings)?.ExtendedContext ?? false,
                    ["thinkingLevel"] = settings.ThinkingLevel ?? "default (the level chip in the composer bar)",
                    ["includeEditorContextByDefault"] = settings.IncludeEditorContextByDefault,
                    ["editorContext"] = EditorContext((settings as IEditorContextSettings)?.EditorContextLimits ?? EditorContextLimits.Default),
                    ["composerPredictions"] = settings.ComposerPredictions,
                    ["wordCompletion"] = settings.WordCompletion,
                    ["showTurnBenchmarks"] = settings.ShowTurnBenchmarks,
                    ["autoExpandThinking"] = settings.AutoExpandThinking,
                    ["showRemainingQuota"] = settings.ShowRemainingQuota,
                    ["voiceInput"] = VoiceInput((settings as IDictationSettings)?.Dictation ?? DictationOptions.Default),
                    ["loadPompExtensions"] = settings.LoadOmpExtensions,
                    ["loadDiscoveredExtensions"] = settings.LoadDiscoveredOmpExtensions,
                    ["blockNetworkTools"] = settings.BlockOmpNetworkTools,
                    ["verifyAfterEdits"] = settings.VerifyAfterEdits,
                    ["agentExecutablePath"] = settings.OmpExecutablePath ?? "auto (the omp installed on this PC)",
                },
                ["inTheChatWindow"] = new JObject
                {
                    ["accounts"] = "Accounts tab: sign in, API keys, model selection (helper model and agent/engine role models: smol, slow, task, plan, commit, vision)",
                    ["questions"] = "Chat composer: Q&A on/off decides whether the user picks an edit plan before file changes; tool approvals follow the permission mode, never this switch",
                    ["permissions"] = "Chat composer: permission mode. Manage always-allowed entries in " + OptionsPage + " > Permissions. The project policy is .pomp/permissions.json.",
                    ["computerUse"] = "Chat composer: the screen & input control button after Live (" +
                        ((settings as IComputerUseSettings)?.ComputerUse.Multiple == true ? "several conversations at the same time" : "one conversation on the PC at a time") + ")",
                    ["voiceInput"] = "Chat composer: the microphone button left of Send dictates into the draft (transcribed on this PC; nothing is sent until the user sends)",
                    ["rulesSkillsHooksMcp"] = "Tools tab",
                    ["agentsAndTeams"] = "Agents tab",
                },
                ["note"] = "These are the live values; the user may have changed them, so quote them rather than defaults. A chord is Ctrl/Alt/Shift plus one key; 'none' means no key is assigned.",
            };
        }

        private static JObject ModelRolesSnapshot(System.Collections.Generic.IReadOnlyDictionary<string, string>? roles)
        {
            var result = new JObject();
            foreach (var role in ModelRoleSettings.SupportedRoles)
            {
                var value = roles != null && roles.TryGetValue(role, out var raw) ? ModelRoleSettings.NormalizeValue(raw) : string.Empty;
                result[role] = value.Length > 0 ? value : "auto";
            }
            return result;
        }

        private static string Key(string? chord) => string.IsNullOrEmpty(chord) ? "none" : chord!;

        /// <summary>The speech model and spoken language of the composer's microphone button (Chat page of the options).</summary>
        private static JObject VoiceInput(DictationOptions options) => new JObject
        {
            ["model"] = Dictation.EngineModel(options.Model).Substring("local/".Length),
            ["language"] = options.Language ?? "POMP display language",
        };

        /// <summary>What the editor context of a message carries (Chat page of the options).</summary>
        private static JObject EditorContext(EditorContextLimits limits) => new JObject
        {
            ["linesAroundCaret"] = limits.WindowLines,
            ["largeFileLines"] = limits.LargeFileThreshold,
            ["linesAroundCaretInLargeFile"] = limits.LargeFileWindowLines,
            ["selectedTextMaxChars"] = limits.SelectedChars,
            ["lineMaxChars"] = limits.LineChars,
            ["codeMaxChars"] = limits.WindowChars,
            ["maxErrors"] = limits.Errors,
            ["visualStudioWaitSeconds"] = (int)limits.Timeout.TotalSeconds,
        };
    }
}
