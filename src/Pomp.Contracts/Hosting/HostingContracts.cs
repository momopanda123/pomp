using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Pomp.Bridge;
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.Hosting
{
    /// <summary>User settings (VS options page). Implementations raise <see cref="Changed"/> after a save.</summary>
    public interface IPompSettings
    {
        /// <summary>Explicit omp executable; highest priority in path resolution (settings → bundled → PATH).</summary>
        string? OmpExecutablePath { get; }

        OmpApprovalMode ApprovalMode { get; }

        /// <summary>Value for omp <c>--model</c> (id or role); null keeps omp's default.</summary>
        string? Model { get; }

        /// <summary>Value for omp <c>--thinking</c>; null keeps omp's default.</summary>
        string? ThinkingLevel { get; }

        /// <summary>Extra raw command-line arguments appended to the omp launch.</summary>
        string? ExtraArguments { get; }

        /// <summary>Load pomp's omp-side extension/hook/skill package.</summary>
        bool LoadOmpExtensions { get; }

        /// <summary>
        /// Let omp also load the extensions and hooks it discovers itself: the user's omp profile, installed omp plugins and the
        /// workspace's <c>.omp</c> folder. When false, omp starts with <c>--no-extensions</c> (pomp's own package still loads
        /// through <c>-e</c>): discovered extensions run unsandboxed inside omp, so a cloned repository could otherwise run code
        /// as soon as the chat window opens.
        /// </summary>
        bool LoadDiscoveredOmpExtensions { get; }

        /// <summary>
        /// Block omp's network tools (web search, URL reads, GitHub, browser): denied in the config overlay and blocked by pomp's
        /// omp extension. Off by default (the design: network access allowed, every such call logged). Not a sandbox: bash, eval,
        /// MCP servers and the model provider still reach the network.
        /// </summary>
        bool BlockOmpNetworkTools { get; }

        /// <summary>
        /// After source edits, the omp extension's verification gate continues the turn once with a nudge to build or run the
        /// relevant tests and report the result. On by default; the static "evidence before completion" guidance applies either way.
        /// </summary>
        bool VerifyAfterEdits { get; }

        bool IncludeEditorContextByDefault { get; }

        bool ComposerPredictions { get; }

        /// <summary>Word completion in the chat input (local, from this workspace's words): a grey rest of the word Tab inserts.</summary>
        bool WordCompletion { get; }

        /// <summary>Show elapsed time and output token throughput after each chat turn.</summary>
        bool ShowTurnBenchmarks { get; }

        /// <summary>Automatically expand newly created thinking blocks in chat.</summary>
        bool AutoExpandThinking { get; }

        /// <summary>Display remaining quota rather than consumed quota in usage meters.</summary>
        bool ShowRemainingQuota { get; }

        /// <summary>Persisted "always allow" policy keys (see <see cref="Permissions.PermissionRequest.PolicyKey"/>).</summary>
        IReadOnlyCollection<string> AlwaysAllowedPolicyKeys { get; }

        void AddAlwaysAllowed(string policyKey);

        void RemoveAlwaysAllowed(string policyKey);

        event EventHandler? Changed;
    }

    /// <summary>Opt in to the model's extended window (and any long-context pricing) in omp.</summary>
    public interface IModelContextSettings
    {
        bool ExtendedContext { get; }
    }

    /// <summary>Configures which agent (or team, prefixed with <c>team:</c>) starts the workspace's initial chat tab; null/blank selects the starter role if installed, or another available agent.</summary>
    public interface IDefaultAgentSettings
    {
        string? DefaultAgent { get; }
    }

    /// <summary>Applied options for explicit, per-conversation reasoning mode changes.</summary>
    public interface IPompModeSettings
    {
        PompModePolicy ModePolicy { get; }
    }

    /// <summary>Applied options for hidden background chat sessions kept running when switching conversations.</summary>
    public interface IBackgroundSessionSettings
    {
        BackgroundSessionPolicy BackgroundSessions { get; }
    }

    /// <summary>Idle cleanup delay and concurrency cap for hidden background chat sessions. Immutable and clamped.</summary>
    public sealed class BackgroundSessionPolicy
    {
        public const int DefaultIdleTimeoutSeconds = 60;
        public const int MinIdleTimeoutSeconds = 0;
        public const int MaxIdleTimeoutSeconds = 3600;
        public const int DefaultMaxConcurrent = 5;
        public const int MinMaxConcurrent = 1;
        public const int MaxMaxConcurrent = 20;

        public static readonly BackgroundSessionPolicy Default = new BackgroundSessionPolicy();

        public BackgroundSessionPolicy(int idleTimeoutSeconds = DefaultIdleTimeoutSeconds, int maxConcurrent = DefaultMaxConcurrent)
        {
            IdleTimeoutSeconds = Clamp(idleTimeoutSeconds, MinIdleTimeoutSeconds, MaxIdleTimeoutSeconds);
            MaxConcurrent = Clamp(maxConcurrent, MinMaxConcurrent, MaxMaxConcurrent);
        }

        /// <summary>Seconds to keep an idle hidden background session's engine alive before disposing it (0 = dispose immediately on idle).</summary>
        public int IdleTimeoutSeconds { get; }

        /// <summary>Maximum simultaneous hidden background sessions kept alive per workspace.</summary>
        public int MaxConcurrent { get; }

        private static int Clamp(int value, int min, int max) => value < min ? min : value > max ? max : value;
    }

    public sealed class PompModePolicy
    {
        public const int DefaultMaxDurationMinutes = 24 * 60;
        public const int MaxDurationMinutes = 30 * 24 * 60;
        public const int DefaultMaxUltraWorkers = 4;
        public const int MinMaxUltraWorkers = 1;
        public const int MaxUltraWorkersLimit = 16;
        public static readonly PompModePolicy Default = new PompModePolicy();

        public PompModePolicy(bool defaultPersistent = false, int maxMinutes = DefaultMaxDurationMinutes, int tokenLimit = 0,
            bool confirm = true, bool inherit = false, int maxUltraWorkers = DefaultMaxUltraWorkers)
        {
            DefaultPersistent = defaultPersistent;
            MaxMinutes = Math.Max(1, Math.Min(MaxDurationMinutes, maxMinutes));
            TokenLimit = Math.Max(0, tokenLimit);
            Confirm = confirm;
            Inherit = inherit;
            MaxUltraWorkers = Math.Max(MinMaxUltraWorkers, Math.Min(MaxUltraWorkersLimit, maxUltraWorkers));
        }

        public bool DefaultPersistent { get; }
        public int MaxMinutes { get; }
        public int TokenLimit { get; }
        public bool Confirm { get; }
        public bool Inherit { get; }
        public int MaxUltraWorkers { get; }
    }

    /// <summary>Settings that carry the chat page's keyboard shortcuts (Tools > Options > Pomp > Shortcuts); a host without them gets the defaults.</summary>
    public interface IUiShortcutSettings
    {
        /// <summary>Normalized: every chord valid or replaced by its default.</summary>
        UiShortcutsPayload Shortcuts { get; }
    }

    /// <summary>Default strictness for newly added request-scope targets (Tools &gt; Options &gt; Pomp &gt; General); defaults to false (allow related reads).</summary>
    public interface IWorkScopeSettings
    {
        bool DefaultStrictWorkScope { get; }
    }

    /// <summary>Settings that size the editor context a message carries (Tools > Options > Pomp > Chat); a host without them gets <see cref="EditorContextLimits.Default"/>.</summary>
    public interface IEditorContextSettings
    {
        EditorContextLimits EditorContextLimits { get; }
    }

    /// <summary>
    /// How much of the editor the <c>&lt;vs_context&gt;</c> block carries. Immutable; every value is clamped to its range here, so any source
    /// (the options page, a hand-edited registry value) gives a usable block.
    /// </summary>
    public sealed class EditorContextLimits
    {
        public const int MinLines = 0, MaxLines = 1000;
        public const int MinLargeFileThreshold = 100, MaxLargeFileThreshold = 10000000;
        public const int MinSelectedChars = 0, MaxSelectedChars = 20000; // the editor adapter reads at most 20000 selected characters
        public const int MinLineChars = 20, MaxLineChars = 10000;
        public const int MinWindowChars = 0, MaxWindowChars = 100000;
        public const int MinErrors = 0, MaxErrors = 100;
        public const int MinTimeoutSeconds = 1, MaxTimeoutSeconds = 10;

        public static readonly EditorContextLimits Default = new EditorContextLimits();

        public EditorContextLimits(int windowLines = 30, int largeFileWindowLines = 100, int largeFileThreshold = 10000, int selectedChars = 2000,
            int lineChars = 300, int windowChars = 8000, int errors = 10, int timeoutSeconds = 2)
        {
            WindowLines = Clamp(windowLines, MinLines, MaxLines);
            LargeFileWindowLines = Clamp(largeFileWindowLines, MinLines, MaxLines);
            LargeFileThreshold = Clamp(largeFileThreshold, MinLargeFileThreshold, MaxLargeFileThreshold);
            SelectedChars = Clamp(selectedChars, MinSelectedChars, MaxSelectedChars);
            LineChars = Clamp(lineChars, MinLineChars, MaxLineChars);
            WindowChars = Clamp(windowChars, MinWindowChars, MaxWindowChars);
            Errors = Clamp(errors, MinErrors, MaxErrors);
            Timeout = TimeSpan.FromSeconds(Clamp(timeoutSeconds, MinTimeoutSeconds, MaxTimeoutSeconds));
        }

        /// <summary>Lines shown on each side of the caret.</summary>
        public int WindowLines { get; }

        /// <summary>Lines on each side of the caret in a file of at least <see cref="LargeFileThreshold"/> lines.</summary>
        public int LargeFileWindowLines { get; }

        public int LargeFileThreshold { get; }

        /// <summary>Characters of the selected text (0 = the selected text is left out; its range is still named).</summary>
        public int SelectedChars { get; }

        /// <summary>Characters of one line around the caret; a longer line is cut.</summary>
        public int LineChars { get; }

        /// <summary>Characters of all the lines around the caret together (0 = no lines).</summary>
        public int WindowChars { get; }

        /// <summary>Error List errors (0 = none).</summary>
        public int Errors { get; }

        /// <summary>How long each Visual Studio query of the block may take before it is left out.</summary>
        public TimeSpan Timeout { get; }

        private static int Clamp(int value, int min, int max) => value < min ? min : value > max ? max : value;
    }

    /// <summary>
    /// Settings that carry the keyboard shortcuts of POMP's Visual Studio commands (Tools > Options > Pomp > Shortcuts); the VSIX applies
    /// them to the IDE's key bindings, so the options page is the one place the keys live.
    /// </summary>
    public interface IEditorShortcutSettings
    {
        /// <summary>Normalized: every chord valid (Ctrl or Alt, or an F key) or replaced by its default; empty = no key.</summary>
        EditorShortcutsPayload EditorShortcuts { get; }
    }

    /// <summary>
    /// Settings whose approval mode the chat page may change (the composer's permission-mode chip): the one setting is applied and
    /// saved at once and <see cref="IPompSettings.Changed"/> is raised. Every conversation uses it for its next approval.
    /// </summary>
    public interface IApprovalModeWriter
    {
        Task SetApprovalModeAsync(OmpApprovalMode mode, CancellationToken cancellationToken);
    }

    /// <summary>Facts about the hosting IDE and the installed extension, provided by the VSIX.</summary>
    public interface IPompHostEnvironment
    {
        /// <summary>pomp version (extension version).</summary>
        string HostVersion { get; }

        /// <summary>Visual Studio version, e.g. "17.14.5" or "16.11.40".</summary>
        string VsVersion { get; }

        /// <summary>Install folder of the extension (contains WebUI/, omp-extension/ and optionally omp/omp.exe).</summary>
        string ExtensionDirectory { get; }

        /// <summary>Per-user writable folder, %LOCALAPPDATA%\Pomp (logs, omp overlay/state files, WebView2 data).</summary>
        string DataDirectory { get; }

        /// <summary>Solution/folder root used as omp's working directory; a fallback folder when nothing is open.</summary>
        Task<string> GetWorkspaceRootAsync(CancellationToken cancellationToken);

        /// <summary>Opens the pomp log (output pane or file).</summary>
        void ShowLog();

        /// <summary>Opens the options page.</summary>
        void ShowSettings();
    }

    /// <summary>Optional host capability: recycle local files and folders, never fall back to permanent deletion.</summary>
    public interface IPompRecycleBin
    {
        Task RecycleAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken);
    }

    /// <summary>Optional capability of an <see cref="IPompHostEnvironment"/>: a native open-file dialog (the chat UI's attach button, the Skills tab's import).</summary>
    public interface IPompFilePicker
    {
        /// <summary>
        /// Shows an open-file dialog with <paramref name="title"/>; <paramref name="filter"/> is a dialog filter string
        /// (<c>"Label|*.md"</c>) or null for all files. Full paths, or an empty list when the user closed it.
        /// </summary>
        Task<IReadOnlyList<string>> PickFilesAsync(string? initialDirectory, string title, string? filter, bool multiselect, CancellationToken cancellationToken);
    }

    /// <summary>The lifecycle and UI binding of a POMP chat session.</summary>
    public interface IPompSession : IDisposable
    {
        /// <summary>Binds the chat UI (a tool window's WebView). Replaces any previously attached channel.</summary>
        void AttachUi(IUiChannel channel);

        void DetachUi(IUiChannel channel);

        /// <summary>Starts the conversation's engine if it is not running yet.</summary>
        Task EnsureStartedAsync(CancellationToken cancellationToken);

        /// <summary>Restarts the engine while preserving the conversation identity.</summary>
        Task RestartAsync(CancellationToken cancellationToken);
    }
}
