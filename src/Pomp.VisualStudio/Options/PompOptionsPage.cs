using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.VisualStudio.Shell;
using Pomp.Hosting;
using Pomp.Features;
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.VisualStudio.Options
{
    /// <summary>How long Live change marks stay before they are dropped (the editor menu's Clear Changes drops them at any time).</summary>
    public enum LiveChangeRetention { LastRequest, UntilSaved, Conversation }

    /// <summary>Where the Live +/− marks go: after the end of the code line, or in a column left of the code.</summary>
    public enum LiveChangeMarkPosition { Right, Left }

    /// <summary>How the Live comparison shows before and after: one above the other, or side by side.</summary>
    public enum LiveCompareLayout { Vertical, Horizontal }

    public enum QuotaGraphBasis { Used, Remaining }

    /// <summary>Initial mode for newly added request-scope targets (default: allow reading related files; strict: restrict reads, searches and edits to the target).</summary>
    public enum WorkScopeDefaultMode { Default, Strict }

    internal sealed class PompDisplayNameAttribute : DisplayNameAttribute
    {
        private readonly string korean, english;
        public PompDisplayNameAttribute(string korean, string english) { this.korean = korean; this.english = english; }
        public override string DisplayName => PompLanguage.Pick(korean, english);
    }
    internal sealed class PompDescriptionAttribute : DescriptionAttribute
    {
        private readonly string korean, english;
        public PompDescriptionAttribute(string korean, string english) { this.korean = korean; this.english = english; }
        public override string Description => PompLanguage.Pick(korean, english);
    }
    internal sealed class PompCategoryAttribute : CategoryAttribute
    {
        private readonly string korean, english;
        public PompCategoryAttribute(string korean, string english) : base(english) { this.korean = korean; this.english = english; }
        internal string LocalizedName => PompLanguage.Pick(korean, english);
        protected override string GetLocalizedString(string value) => LocalizedName;
    }

    // CategoryAttribute caches its first translation. Property descriptors read the POMP attributes afresh after a language change.
    internal sealed class PompOptionsDescriptionProvider : TypeDescriptionProvider
    {
        public PompOptionsDescriptionProvider(TypeDescriptionProvider parent) : base(parent) { }
        public override ICustomTypeDescriptor GetTypeDescriptor(Type objectType, object? instance) => new Descriptor(base.GetTypeDescriptor(objectType, instance));
        private sealed class Descriptor : CustomTypeDescriptor
        {
            public Descriptor(ICustomTypeDescriptor? parent) : base(parent) { }
            public override PropertyDescriptorCollection GetProperties() => Wrap(base.GetProperties());
            public override PropertyDescriptorCollection GetProperties(Attribute[]? attributes) => Wrap(base.GetProperties(attributes));
            private static PropertyDescriptorCollection Wrap(PropertyDescriptorCollection properties) => new PropertyDescriptorCollection(properties.Cast<PropertyDescriptor>().Select(p => (PropertyDescriptor)new Property(p)).ToArray(), true);
        }
        private sealed class Property : PropertyDescriptor
        {
            private readonly PropertyDescriptor inner;
            public Property(PropertyDescriptor inner) : base(inner) { this.inner = inner; }
            public override string Category => (Attributes[typeof(PompCategoryAttribute)] as PompCategoryAttribute)?.LocalizedName ?? inner.Category;
            public override string DisplayName => (Attributes[typeof(PompDisplayNameAttribute)] as PompDisplayNameAttribute)?.DisplayName ?? inner.DisplayName;
            public override string Description => (Attributes[typeof(PompDescriptionAttribute)] as PompDescriptionAttribute)?.Description ?? inner.Description;
            public override Type ComponentType => inner.ComponentType;
            public override Type PropertyType => inner.PropertyType;
            public override bool IsReadOnly => inner.IsReadOnly;
            public override bool CanResetValue(object component) => inner.CanResetValue(component);
            public override object? GetValue(object? component) => inner.GetValue(component);
            public override void ResetValue(object component) => inner.ResetValue(component);
            public override void SetValue(object? component, object? value) => inner.SetValue(component, value);
            public override bool ShouldSerializeValue(object component) => inner.ShouldSerializeValue(component);
        }
    }

    /// <summary>
    /// Tools &gt; Options &gt; Pomp &gt; General. Visual Studio hands out one page instance per package, and it serves as the
    /// session's <see cref="IPompSettings"/>. The page's own properties are what the Options dialog edits, so they can hold
    /// drafts the user has not applied yet (or will cancel). <see cref="IPompSettings"/> therefore reads an immutable snapshot
    /// of the applied values, taken only when the settings are loaded from or saved to storage.
    /// </summary>
    [Guid(PompGuids.OptionsPageGuidString)]
    [ComVisible(true)]
    public class PompOptionsPage : DialogPage, IPompSettings, IDefaultAgentSettings, IModelContextSettings, IPompModeSettings, IBackgroundSessionSettings, IInlineModelSettings, IInlineModelSettingsWriter, IModelRoleSettings, IModelRoleSettingsWriter, IApprovalModeWriter, IUiShortcutSettings, IEditorShortcutSettings, ILocalEmbeddingSettings, IIsolatedExecutionSettings, IInteractiveTerminalSettings, IComputerUseSettings, IDictationSettings, IKnowledgeSettings, IEditorContextSettings, IWorkScopeSettings
    {
        static PompOptionsPage() => TypeDescriptor.AddProvider(new PompOptionsDescriptionProvider(TypeDescriptor.GetProvider(typeof(PompOptionsPage))), typeof(PompOptionsPage));

        private static readonly char[] KeySeparators = { ';', ',', '\r', '\n', '\t', ' ' };

        private readonly object gate = new object();
        private string alwaysAllowedPolicyKeysText = string.Empty;
        private AppliedSettings applied;

        public PompOptionsPage()
        {
            // The defaults are in effect until LoadSettingsFromStorage runs.
            applied = AppliedSettings.Capture(this);
        }

        [PompCategory("규칙", "Rules")]
        [PompDisplayName("규칙 파일 열기", "Open rule file in VS editor")]
        [Description("")]
        [Editor(typeof(RuleFileEditor), typeof(System.Drawing.Design.UITypeEditor))]
        public string RuleFileToEdit { get; set; } = string.Empty;

        // ---- Agent process ---------------------------------------------------------------------------

        [PompCategory("고급", "Advanced")]
        [PompDisplayName("에이전트 실행 파일 경로", "Agent executable path")]
        [Description("")]
        public string OmpExecutablePath { get; set; } = string.Empty;

        [PompCategory("에이전트", "Agent")]
        [PompDisplayName("기본 에이전트", "Default agent")]
        [PompDescription("처음 열 에이전트 또는 팀입니다. 삭제된 경우 사용 가능한 에이전트로 시작합니다.", "Agent or team to open initially. If it was deleted, an available agent is used.")]
        [TypeConverter(typeof(DefaultAgentConverter))]
        public string DefaultAgent { get; set; } = "pomp";

        string? IDefaultAgentSettings.DefaultAgent => Applied.DefaultAgent;

        [PompCategory("에이전트", "Agent")]
        [PompDisplayName("승인 모드", "Approval mode")]
        [Description("")]
        [TypeConverter(typeof(ApprovalModeConverter))]
        public OmpApprovalMode ApprovalMode { get; set; } = OmpApprovalMode.AlwaysAsk;

        [PompCategory("에이전트", "Agent")]
        [PompDisplayName("모델", "Model")]
        [Description("")]
        public string Model { get; set; } = string.Empty;

        [PompCategory("에이전트", "Agent")]
        [PompDisplayName("빠른 모델 (smol)", "Fast model (smol)")]
        [PompDescription("빠른 탐색·간단한 하위 작업과 보조 모델 기본값에 사용하는 모델입니다. 비워 두면 엔진 기본값을 사용합니다.", "Model used for fast scouting, lightweight subtasks, and the default helper model. Leave blank for engine default.")]
        public string ModelRoleSmol { get; set; } = string.Empty;

        [PompCategory("에이전트", "Agent")]
        [PompDisplayName("추론 모델 (slow)", "Reasoning model (slow)")]
        [PompDescription("심층 분석·코드 리뷰·복잡한 추론 하위 작업에 사용하는 모델입니다. 비워 두면 엔진 기본값을 사용합니다.", "Model used for deep analysis, code review, and complex reasoning subtasks. Leave blank for engine default.")]
        public string ModelRoleSlow { get; set; } = string.Empty;

        [PompCategory("에이전트", "Agent")]
        [PompDisplayName("하위 작업 모델 (task)", "Subtask model (task)")]
        [PompDescription("일반 task 하위 에이전트에 사용하는 모델입니다. 비워 두면 엔진 기본값을 사용합니다.", "Model used for general task subagents. Leave blank for engine default.")]
        public string ModelRoleTask { get; set; } = string.Empty;

        [PompCategory("에이전트", "Agent")]
        [PompDisplayName("설계 모델 (plan)", "Planning model (plan)")]
        [PompDescription("계획 수립과 설계 작업에 사용하는 모델입니다. 비워 두면 엔진 기본값을 사용합니다.", "Model used for planning and architecture design. Leave blank for engine default.")]
        public string ModelRolePlan { get; set; } = string.Empty;

        [PompCategory("에이전트", "Agent")]
        [PompDisplayName("커밋 모델 (commit)", "Commit model (commit)")]
        [PompDescription("커밋 메시지 생성과 변경 요약에 사용하는 모델입니다. 비워 두면 엔진 기본값을 사용합니다.", "Model used for commit messages and change summaries. Leave blank for engine default.")]
        public string ModelRoleCommit { get; set; } = string.Empty;

        [PompCategory("에이전트", "Agent")]
        [PompDisplayName("비전 모델 (vision)", "Vision model (vision)")]
        [PompDescription("이미지·스크린샷 분석에 사용하는 모델입니다. 비워 두면 엔진 기본값을 사용합니다.", "Model used for image and screenshot analysis. Leave blank for engine default.")]
        public string ModelRoleVision { get; set; } = string.Empty;

        IReadOnlyDictionary<string, string> IModelRoleSettings.ModelRoles => Applied.ModelRoles;

        [PompCategory("에이전트", "Agent")]
        [PompDisplayName("확장 컨텍스트 사용", "Use extended context")]
        [PompDescription("지원하는 모델에서 더 긴 컨텍스트를 사용합니다. 긴 입력에는 추가 요금이 적용될 수 있습니다.", "Use a larger context window on supported models. Long inputs may incur higher charges.")]
        public bool ExtendedContext { get; set; }

        [PompCategory("에이전트", "Agent")]
        [PompDisplayName("추론 수준", "Thinking level")]
        [Description("")]
        public string ThinkingLevel { get; set; } = string.Empty;

        [PompCategory("추론 모드", "Reasoning modes")]
        [PompDisplayName("새 대화에서 Persistent 사용", "Start new conversations in Persistent")]
        [PompDescription("지원하는 모델의 새 대화에만 적용합니다. 기존 대화는 자동으로 전환하지 않습니다.", "Only for new conversations with supported models. Existing conversations do not switch automatically.")]
        public bool DefaultPersistent { get; set; }

        [PompCategory("추론 모드", "Reasoning modes")]
        [PompDisplayName("Persistent 최대 시간(분)", "Persistent time limit (minutes)")]
        [PompDescription("기본값 및 상한(1~43200분, 최대 30×24시간)입니다. 기본 설정은 1440분(24시간)이며 대화에서 더 짧게 설정할 수 있습니다. 자동 연장하지 않습니다.", "Default and upper limit (1–43200 minutes, up to 30×24 hours). Defaults to 1440 minutes (24 hours); choose a shorter limit in chat. Never extends automatically.")]
        public int PersistentMaxMinutes { get; set; } = PompModePolicy.DefaultMaxDurationMinutes;

        [PompCategory("추론 모드", "Reasoning modes")]
        [PompDisplayName("Persistent 토큰 한도", "Persistent token limit")]
        [PompDescription("다음 Persistent 활성화부터 적용합니다. 0이면 추가 한도를 적용하지 않습니다.", "Applies on the next Persistent activation. Zero means no additional token limit.")]
        public int ModeTokenLimit { get; set; }

        [PompCategory("추론 모드", "Reasoning modes")]
        [PompDisplayName("활성화 전 확인", "Confirm before activation")]
        [PompDescription("Persistent 또는 Ultra를 켜기 전에 확인합니다.", "Ask before enabling Persistent or Ultra.")]
        public bool ConfirmReasoningMode { get; set; } = true;

        [PompCategory("추론 모드", "Reasoning modes")]
        [PompDisplayName("하위 에이전트에 Persistent 상속", "Allow subagents to inherit Persistent")]
        [PompDescription("다음 활성화부터 같은 모델을 사용하는 지원 대상 하위 에이전트에만 적용합니다. Ultra는 상속하지 않습니다. 사용량과 비용이 늘 수 있습니다.", "Applies on the next activation to supported subagents using the same model. Ultra is not inherited. May increase usage and cost.")]
        public bool InheritReasoningMode { get; set; }

        [PompCategory("추론 모드", "Reasoning modes")]
        [PompDisplayName("Ultra 최대 서브 에이전트 수", "Ultra max subagents")]
        [PompDescription("Ultra 모드에서 추가·동시 실행할 수 있는 최대 서브 에이전트 수(1~16)입니다. 기본값은 4입니다.", "Maximum subagents to configure and run concurrently in Ultra mode (1–16). Defaults to 4.")]
        public int MaxUltraWorkers { get; set; } = PompModePolicy.DefaultMaxUltraWorkers;

        [PompCategory("고급", "Advanced")]
        [PompDisplayName("추가 실행 인자", "Extra launch arguments")]
        [Description("")]
        public string ExtraArguments { get; set; } = string.Empty;

        [PompCategory("고급", "Advanced")]
        [PompDisplayName("POMP 확장 불러오기", "Load POMP extensions")]
        [Description("")]
        public bool LoadOmpExtensions { get; set; } = true;

        [PompCategory("고급", "Advanced")]
        [PompDisplayName("발견된 확장 불러오기", "Load discovered extensions")]
        [Description("")]
        public bool LoadDiscoveredOmpExtensions { get; set; } = false;

        [PompCategory("에이전트", "Agent")]
        [PompDisplayName("네트워크 도구 차단", "Block network tools")]
        [Description("")]
        public bool BlockOmpNetworkTools { get; set; } = false;

        [PompCategory("에이전트", "Agent")]
        [PompDisplayName("편집 뒤 확인", "Verify after edits")]
        [Description("")]
        public bool VerifyAfterEdits { get; set; } = true;

        [PompCategory("편집기", "Editor")]
        [PompDisplayName("자동 인라인 완성 켜기", "Enable automatic inline completions")]
        [Description("")]
        public bool EnableInlineCompletions { get; set; } = false;

        [Browsable(false)]
        public bool InlineCompletionsEnabled => Applied.EnableInlineCompletions;

        [PompCategory("편집기", "Editor")]
        [PompDisplayName("자동완성 제한 시간(초)", "Inline completion time limit (seconds)")]
        [Description("")]
        public int InlineCompletionTimeoutSeconds { get; set; } = InlineCompletionLimits.DefaultSeconds;

        int IInlineModelSettings.InlineCompletionTimeoutSeconds => Applied.InlineCompletionTimeoutSeconds;

        [PompCategory("편집기", "Editor")]
        [PompDisplayName("Live 수정 따라가기", "Follow Live edits")]
        [Description("")]
        public bool LiveFollowEnabled { get; set; } = false;

        [PompCategory("편집기", "Editor")]
        [PompDisplayName("Live 변경 북마크", "Bookmark Live edits")]
        [Description("")]
        public bool LiveBookmarksEnabled { get; set; } = false;

        // How a Live change is drawn: each part on its own; the editor menu's Show Changes (LiveChangesVisible) shows or hides them all.
        [PompCategory("편집기", "Editor")]
        [PompDisplayName("Live 변경 줄 배경색", "Live change line background")]
        [Description("")]
        public bool LiveChangeBackground { get; set; } = true;

        [PompCategory("편집기", "Editor")]
        [PompDisplayName("Live 변경 +/− 표시", "Live change +/− marks")]
        [Description("")]
        public bool LiveChangeSymbols { get; set; } = true;

        [PompCategory("편집기", "Editor")]
        [PompDisplayName("Live 변경 +/− 표시 위치", "Live change +/− mark position")]
        [Description("")]
        [TypeConverter(typeof(LiveChangeMarkPositionConverter))]
        public LiveChangeMarkPosition LiveChangeMarkPosition { get; set; } = LiveChangeMarkPosition.Right;

        [PompCategory("편집기", "Editor")]
        [PompDisplayName("Live 변경 비교 창 배치", "Live comparison layout")]
        [Description("")]
        [TypeConverter(typeof(LiveCompareLayoutConverter))]
        public LiveCompareLayout LiveCompareLayout { get; set; } = LiveCompareLayout.Vertical;

        [PompCategory("편집기", "Editor")]
        [PompDisplayName("Live 변경 내용 표시", "Show Live changes")]
        [Description("")]
        public bool LiveChangesVisible { get; set; } = true;

        [PompCategory("편집기", "Editor")]
        [PompDisplayName("Live 변경 내용 유지", "Keep Live changes")]
        [Description("")]
        [TypeConverter(typeof(LiveChangeRetentionConverter))]
        public LiveChangeRetention LiveChangeRetention { get; set; } = LiveChangeRetention.LastRequest;

        /// <summary>Allowed range of <see cref="LiveHistoryLimit"/>; values outside it are clamped when applied.</summary>
        internal const int MinLiveHistoryLimit = 10, MaxLiveHistoryLimit = 100000;

        [PompCategory("편집기", "Editor")]
        [PompDisplayName("Live 변경 기록 수(파일당)", "Live change history per file")]
        [Description("")]
        public int LiveHistoryLimit { get; set; } = 1000;

        [Browsable(false)]
        public bool AppliedLiveFollowEnabled => Applied.LiveFollowEnabled;
        [Browsable(false)]
        public bool AppliedLiveBookmarksEnabled => Applied.LiveBookmarksEnabled;
        [Browsable(false)]
        public bool AppliedLiveChangeBackground => Applied.LiveChangeBackground;
        [Browsable(false)]
        public bool AppliedLiveChangeSymbols => Applied.LiveChangeSymbols;
        [Browsable(false)]
        public LiveChangeMarkPosition AppliedLiveChangeMarkPosition => Applied.LiveChangeMarkPosition;
        [Browsable(false)]
        public LiveCompareLayout AppliedLiveCompareLayout => Applied.LiveCompareLayout;
        [Browsable(false)]
        public bool AppliedLiveChangesVisible => Applied.LiveChangesVisible;
        [Browsable(false)]
        public LiveChangeRetention AppliedLiveChangeRetention => Applied.LiveChangeRetention;
        [Browsable(false)]
        public int AppliedLiveHistoryLimit => Applied.LiveHistoryLimit;

        public void SetLiveEditorFeatures(bool? live = null, bool? bookmarks = null, bool? changesVisible = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (live is bool follow)
                ApplyOneSetting(nameof(LiveFollowEnabled), () => LiveFollowEnabled = follow, current => current.WithLive(follow: follow));
            if (bookmarks is bool marks)
                ApplyOneSetting(nameof(LiveBookmarksEnabled), () => LiveBookmarksEnabled = marks, current => current.WithLive(bookmarks: marks));
            if (changesVisible is bool visible)
                ApplyOneSetting(nameof(LiveChangesVisible), () => LiveChangesVisible = visible, current => current.WithLive(changesVisible: visible));
            Changed?.Invoke(this, EventArgs.Empty);
        }

        [PompCategory("편집기", "Editor")]
        [PompDisplayName("보조 모델", "Helper model")]
        [Description("")]
        public string InlineAssistantModel { get; set; } = string.Empty;

        string? IInlineModelSettings.InlineModel => Applied.InlineAssistantModel;

        /// <summary>The on/off editor features switched from the editor's POMP menu: applied and saved at once (see <see cref="ApplyOneSetting"/>).</summary>
        public void SetEditorFeatures(bool? inlineCompletions = null, bool? codeCaptions = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (inlineCompletions is bool completions)
                ApplyOneSetting(nameof(EnableInlineCompletions), () => EnableInlineCompletions = completions, current => current.WithEditor(inlineCompletions: completions));
            if (codeCaptions is bool captions)
                ApplyOneSetting(nameof(EnableCodeCaptions), () => EnableCodeCaptions = captions, current => current.WithEditor(codeCaptions: captions));
            Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>The editor model chosen in the chat window: applied and saved at once (see <see cref="ApplyOneSetting"/>).</summary>
        async System.Threading.Tasks.Task IInlineModelSettingsWriter.SetInlineModelAsync(string value, CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var model = value ?? string.Empty;
            ApplyOneSetting(nameof(InlineAssistantModel), () => InlineAssistantModel = model, current => current.WithEditor(inlineModel: model));
            Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>One omp model role chosen in the chat window: applied, saved, and broadcast to every running engine.</summary>
        async System.Threading.Tasks.Task IModelRoleSettingsWriter.SetModelRoleAsync(string role, string value, CancellationToken cancellationToken)
        {
            if (!ModelRoleSettings.IsSupported(role)) throw new ArgumentOutOfRangeException(nameof(role));
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var model = ModelRoleSettings.NormalizeValue(value);
            switch (role)
            {
                case "smol":
                    ApplyOneSetting(nameof(ModelRoleSmol), () => ModelRoleSmol = model, current => current.WithModelRole(role, model));
                    break;
                case "slow":
                    ApplyOneSetting(nameof(ModelRoleSlow), () => ModelRoleSlow = model, current => current.WithModelRole(role, model));
                    break;
                case "task":
                    ApplyOneSetting(nameof(ModelRoleTask), () => ModelRoleTask = model, current => current.WithModelRole(role, model));
                    break;
                case "plan":
                    ApplyOneSetting(nameof(ModelRolePlan), () => ModelRolePlan = model, current => current.WithModelRole(role, model));
                    break;
                case "commit":
                    ApplyOneSetting(nameof(ModelRoleCommit), () => ModelRoleCommit = model, current => current.WithModelRole(role, model));
                    break;
                case "vision":
                    ApplyOneSetting(nameof(ModelRoleVision), () => ModelRoleVision = model, current => current.WithModelRole(role, model));
                    break;
            }
            Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// The approval mode chosen in the chat window: applied and saved at once (see <see cref="ApplyOneSetting"/>), then
        /// <see cref="Changed"/> is raised so each conversation publishes the new mode.
        /// </summary>
        async System.Threading.Tasks.Task IApprovalModeWriter.SetApprovalModeAsync(OmpApprovalMode mode, CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            ApplyOneSetting(nameof(ApprovalMode), () => ApprovalMode = mode, current => current.WithApprovalMode(mode));
            Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Applies and stores one setting changed outside the Options dialog, and nothing else: the dialog may be open with unapplied edits
        /// of other settings, which must neither be saved (<see cref="DialogPage.SaveSettingsToStorage"/> would save them all) nor be
        /// lost. The dialog's copy shows the new value.
        /// </summary>
        private void ApplyOneSetting(string propertyName, Action setDraft, Func<AppliedSettings, AppliedSettings> apply)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var property = TypeDescriptor.GetProperties(AutomationObject)[propertyName];
            lock (gate)
            {
                Volatile.Write(ref applied, apply(applied));
                setDraft();
                if (property != null) SaveSetting(property);
            }
        }

        [PompCategory("편집기", "Editor")]
        [PompDisplayName("POMP 코드 캡션 표시", "Show POMP code captions")]
        [Description("")]
        public bool EnableCodeCaptions { get; set; } = false;

        [Browsable(false)]
        public bool CodeCaptionsEnabled => Applied.EnableCodeCaptions;

#if VS2017
        // VS 2017 has no CodeLens details presenter: the option is kept (settings round-trip) but not shown, and never takes effect.
        [Browsable(false)]
#else
        [PompCategory("편집기", "Editor")]
        [PompDisplayName("캡션에 기본 CodeLens 사용", "Use native CodeLens for POMP captions")]
        [Description("")]
#endif
        public bool UseNativeCodeLensCaptions { get; set; } = false;

        [Browsable(false)]
#if VS2017
        public bool NativeCodeLensCaptionsEnabled => false;
#else
        public bool NativeCodeLensCaptionsEnabled => Applied.EnableCodeCaptions && Applied.UseNativeCodeLensCaptions;
#endif


        [PompCategory("코드 검색", "Code search")]
        [PompDisplayName("로컬 임베딩 켜기", "Enable local embeddings")]
        [Description("")]
        public bool EnableLocalEmbeddings { get; set; } = false;

        [PompCategory("코드 검색", "Code search")]
        [PompDisplayName("로컬 임베딩 주소", "Local embedding endpoint")]
        [Description("")]
        public string LocalEmbeddingEndpoint { get; set; } = "http://127.0.0.1:11434/v1/embeddings";

        [PompCategory("코드 검색", "Code search")]
        [PompDisplayName("로컬 임베딩 모델", "Local embedding model")]
        [Description("")]
        public string LocalEmbeddingModel { get; set; } = string.Empty;

        LocalEmbeddingConfiguration ILocalEmbeddingSettings.EmbeddingConfiguration
        {
            get { var values = Applied; return new LocalEmbeddingConfiguration(values.EnableLocalEmbeddings, values.LocalEmbeddingEndpoint, values.LocalEmbeddingModel); }
        }

        [PompCategory("권한", "Permissions")]
        [PompDisplayName("실험적 AppContainer 실행기 켜기", "Enable experimental AppContainer runner")]
        [Description("")]
        public bool EnableExperimentalIsolation { get; set; } = false;

        bool IIsolatedExecutionSettings.EnableExperimentalIsolation => Applied.EnableExperimentalIsolation;

        [PompCategory("권한", "Permissions")]
        [PompDisplayName("대화형 터미널 켜기", "Enable interactive terminal")]
        [Description("")]
        public bool EnableInteractiveTerminal { get; set; } = false;
        bool IInteractiveTerminalSettings.EnableInteractiveTerminal => Applied.EnableInteractiveTerminal;

        // ---- Computer use (docs/architecture.md §8.5) ---------------------------------------------------

        [PompCategory("컴퓨터 사용", "Computer use")]
        [PompDisplayName("컴퓨터 사용", "Computer use")]
        [Description("")]
        [TypeConverter(typeof(ComputerUsePolicyConverter))]
        public ComputerUsePolicy ComputerUseMode { get; set; } = ComputerUsePolicy.PerConversation;

        [PompCategory("컴퓨터 사용", "Computer use")]
        [PompDisplayName("브라우저 제어", "Browser control")]
        [Description("")]
        public bool BrowserControl { get; set; } = false;

        [PompCategory("컴퓨터 사용", "Computer use")]
        [PompDisplayName("화면 보기도 매번 확인", "Ask before screenshots too")]
        [Description("")]
        public bool ComputerConfirmReads { get; set; } = false;

        [PompCategory("컴퓨터 사용", "Computer use")]
        [PompDisplayName("여러 대화에서 동시에 화면 제어", "Screen control in several conversations at once")]
        [Description("")]
        public bool ComputerMultipleConversations { get; set; } = false;

        ComputerUseOptions IComputerUseSettings.ComputerUse
        {
            get { var values = Applied; return new ComputerUseOptions(values.ComputerUseMode, values.BrowserControl, values.ComputerConfirmReads, values.ComputerMultipleConversations); }
        }

        // ---- Knowledge (Tools > Knowledge in the chat window) ----------------------------------------

        [PompCategory("지식", "Knowledge")]
        [PompDisplayName("지식 줄 색", "Knowledge line colors")]
        [Description("")]
        public bool KnowledgeLineColors { get; set; } = true;

        bool IKnowledgeSettings.KnowledgeLineColors => Applied.KnowledgeLineColors;

        // ---- Chat ------------------------------------------------------------------------------------

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("언어", "Language")]
        [Description("")]
        [TypeConverter(typeof(LanguageConverter))]
        public PompUiLanguage Language { get; set; } = PompUiLanguage.Auto;

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("사용량 그래프 표시 기준", "Quota graph display")]
        [PompDescription("사용량 그래프에 사용한 양 또는 남은 양을 표시해요.", "Show used or remaining quota in usage graphs.")]
        [TypeConverter(typeof(QuotaGraphBasisConverter))]
        public QuotaGraphBasis UsageGraphBasis { get; set; } = QuotaGraphBasis.Used;

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("요청 범위 기본 모드", "Default request scope mode")]
        [PompDescription("요청 범위에 새 항목을 추가할 때의 초기 모드입니다. 기본은 관련 참조 읽기를 허용하고, 엄격은 지정 범위 안에서만 탐색·수정합니다.", "Initial mode for newly added request scope targets. Default allows reading related files; Strict restricts reading, searching and editing to the target.")]
        [TypeConverter(typeof(WorkScopeDefaultModeConverter))]
        public WorkScopeDefaultMode DefaultWorkScopeMode { get; set; } = WorkScopeDefaultMode.Default;

        bool IWorkScopeSettings.DefaultStrictWorkScope => Applied.DefaultStrictWorkScope;

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("편집기 문맥 기본 포함", "Include editor context by default")]
        [Description("")]
        public bool IncludeEditorContextByDefault { get; set; } = true;

        // What the editor context carries (EditorContextLimits clamps every value to its range when the options are applied).

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("편집기 문맥 커서 위아래 줄 수", "Editor context lines around caret")]
        [Description("")]
        public int EditorContextLines { get; set; } = 30;

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("편집기 문맥 큰 파일 기준 줄 수", "Editor context large file (lines)")]
        [Description("")]
        public int EditorContextLargeFileThreshold { get; set; } = 10000;

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("편집기 문맥 큰 파일 커서 위아래 줄 수", "Editor context lines around caret in a large file")]
        [Description("")]
        public int EditorContextLargeFileLines { get; set; } = 100;

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("편집기 문맥 선택 글 최대 글자 수", "Editor context selected text max characters")]
        [Description("")]
        public int EditorContextSelectedChars { get; set; } = 2000;

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("편집기 문맥 한 줄 최대 글자 수", "Editor context line max characters")]
        [Description("")]
        public int EditorContextLineChars { get; set; } = 300;

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("편집기 문맥 주변 코드 최대 글자 수", "Editor context code max characters")]
        [Description("")]
        public int EditorContextWindowChars { get; set; } = 8000;

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("편집기 문맥 오류 최대 개수", "Editor context max errors")]
        [Description("")]
        public int EditorContextErrors { get; set; } = 10;

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("편집기 문맥 VS 응답 대기(초)", "Editor context VS wait (seconds)")]
        [Description("")]
        public int EditorContextTimeoutSeconds { get; set; } = 2;

        EditorContextLimits IEditorContextSettings.EditorContextLimits => Applied.EditorContextLimits;

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("입력 예측 문장", "Composer predictions")]
        [Description("")]
        public bool ComposerPredictions { get; set; } = false;

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("입력 단어 완성", "Word completion")]
        [Description("")]
        public bool WordCompletion { get; set; } = true;

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("턴 벤치마크 표시", "Show turn benchmarks")]
        [PompDescription("답변 말풍선에 생성 시간, 초당 출력 토큰 수와 출력 토큰 수를 표시합니다.",
            "Show generation time, output tokens per second, and output token count in the reply footer.")]
        public bool ShowTurnBenchmarks { get; set; } = true;

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("생각 과정 자동 펼치기", "Auto-expand thinking")]
        [PompDescription("새 생각 과정 블록을 자동으로 펼칩니다.",
            "Automatically expand new thinking blocks.")]
        public bool AutoExpandThinking { get; set; } = false;

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("백그라운드 세션 유휴 정리 시간(초)", "Background session idle cleanup (seconds)")]
        [PompDescription("작업이 끝난 백그라운드 대화의 엔진을 자동 종료하기까지 유지하는 시간(0~3600초, 기본 60초)입니다. 0이면 작업이 끝나자마자 정리합니다. 대화 기록은 유지됩니다.",
            "Seconds to keep an idle background conversation's engine before stopping it (0–3600, default 60). 0 stops it as soon as work finishes. Conversation history is kept.")]
        public int BackgroundSessionIdleSeconds { get; set; } = BackgroundSessionPolicy.DefaultIdleTimeoutSeconds;

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("동시 백그라운드 세션 상한", "Maximum background sessions")]
        [PompDescription("같은 작업 영역에서 백그라운드로 동시에 유지할 수 있는 최대 대화 수(1~20, 기본 5)입니다.",
            "Maximum background conversations kept alive simultaneously per workspace (1–20, default 5).")]
        public int MaxBackgroundSessions { get; set; } = BackgroundSessionPolicy.DefaultMaxConcurrent;

        BackgroundSessionPolicy IBackgroundSessionSettings.BackgroundSessions => Applied.BackgroundSessions;

        // Voice input (docs/settings.md "음성 입력"): the composer's microphone button dictates into the draft with a model that runs on this PC.

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("음성 입력 모델", "Voice input model")]
        [Description("")]
        [TypeConverter(typeof(DictationModelConverter))]
        public DictationModel DictationModel { get; set; } = DictationModel.Balanced;

        [PompCategory("채팅", "Chat")]
        [PompDisplayName("음성 입력 언어", "Voice input language")]
        [Description("")]
        public string? DictationLanguage { get; set; }

        DictationOptions IDictationSettings.Dictation
        {
            get { var values = Applied; return new DictationOptions(values.DictationModel, values.DictationLanguage); }
        }

        // ---- Permissions -----------------------------------------------------------------------------

        // ---- Shortcuts (docs/settings.md "단축키") -------------------------------------------------------

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("보내기", "Send")]
        [Description("")]
        public string ShortcutSend { get; set; } = "Enter";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("보낼 대상 고르기", "Pick send target")]
        [Description("")]
        public string ShortcutSendTargetPicker { get; set; } = "Ctrl+Alt+T";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("이전 보낼 대상", "Previous send target")]
        [Description("")]
        public string ShortcutPreviousTarget { get; set; } = "Alt+,";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("다음 보낼 대상", "Next send target")]
        [Description("")]
        public string ShortcutNextTarget { get; set; } = "Alt+.";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("이전 채팅 탭", "Previous chat tab")]
        [Description("")]
        public string ShortcutPreviousChatTab { get; set; } = "Ctrl+PageUp";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("다음 채팅 탭", "Next chat tab")]
        [Description("")]
        public string ShortcutNextChatTab { get; set; } = "Ctrl+PageDown";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("컨텍스트 바구니", "Context basket")]
        [Description("")]
        public string ShortcutContextBasket { get; set; } = "Alt+;";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("편집기 컨텍스트 포함", "Include editor context")]
        [Description("")]
        public string ShortcutEditorContext { get; set; } = "Alt+'";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("Live 변경 따라가기 전환", "Toggle Live edit following")]
        [Description("")]
        public string ShortcutLiveFollow { get; set; } = "Alt+L";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("POMP 북마크 전환", "Toggle POMP bookmarks")]
        [Description("")]
        public string ShortcutLiveBookmarks { get; set; } = "Alt+K";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("권한 모드", "Permission mode")]
        [Description("")]
        public string ShortcutPermissionMode { get; set; } = "Alt+Q";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("허용", "Allow")]
        [Description("")]
        public string ShortcutAllow { get; set; } = "Alt+A";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("거부", "Deny")]
        [Description("")]
        public string ShortcutDeny { get; set; } = "Alt+D";

        // Visual Studio commands (applied to the IDE key bindings by VsKeyBindings; VS orders modifiers Ctrl, Shift, Alt).
        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("POMP 열기", "Open POMP")]
        [Description("")]
        public string ShortcutOpenPomp { get; set; } = "Shift+Alt+Q";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("새 대화", "New conversation")]
        [Description("")]
        public string ShortcutNewConversation { get; set; } = "Shift+Alt+N";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("이 코드 설명", "Explain this code")]
        [Description("")]
        public string ShortcutExplainCode { get; set; } = "Shift+Alt+E";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("이 코드 리뷰", "Review this code")]
        [Description("")]
        public string ShortcutReviewCode { get; set; } = "Shift+Alt+R";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("이 코드 고치기", "Fix this code")]
        [Description("")]
        public string ShortcutFixCode { get; set; } = "Shift+Alt+F";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("테스트 작성", "Write tests")]
        [Description("")]
        public string ShortcutWriteTests { get; set; } = "Shift+Alt+U";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("컨텍스트 바구니에 추가", "Add to context basket")]
        [Description("")]
        public string ShortcutAddFileToContext { get; set; } = "Shift+Alt+I";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("요청 범위 지정", "Set request scope")]
        [PompDescription("편집기 파일 전체 또는 솔루션 탐색기의 솔루션·프로젝트·폴더·파일을 채팅 초안에 지정해요. 비워 두면 단축키를 사용하지 않아요.",
            "Target the whole editor file or a Solution Explorer selection in the chat draft. Leave blank to disable.")]
        public string ShortcutRequestFiles { get; set; } = "Shift+Alt+L";

        // A new name, so a value saved for the former Alt+K default does not keep the key off its new default.
        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("POMP에게 질문", "Ask POMP")]
        [Description("")]
        public string ShortcutInlinePrompt { get; set; } = "Alt+M";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("지식에 추가", "Add to knowledge")]
        [Description("")]
        public string ShortcutKnowledgeTag { get; set; } = "Alt+/";

        [PompCategory("단축키", "Shortcuts")]
        [PompDisplayName("편집기·채팅 포커스 전환", "Toggle editor and chat focus")]
        [Description("")]
        public string ShortcutToggleFocus { get; set; } = "Alt+J";

        UiShortcutsPayload IUiShortcutSettings.Shortcuts
        {
            get
            {
                var values = Applied;
                return UiShortcutChords.NormalizePayload(values.ShortcutSend, values.ShortcutSendTargetPicker, values.ShortcutPermissionMode, values.ShortcutAllow, values.ShortcutDeny, values.ShortcutToggleFocus,
                    values.ShortcutPreviousTarget, values.ShortcutNextTarget, values.ShortcutContextBasket, values.ShortcutEditorContext, values.ShortcutLiveFollow, values.ShortcutLiveBookmarks,
                    values.ShortcutPreviousChatTab, values.ShortcutNextChatTab);
            }
        }

        EditorShortcutsPayload IEditorShortcutSettings.EditorShortcuts
        {
            get
            {
                var values = Applied;
                return UiShortcutChords.NormalizeEditorPayload(values.ShortcutOpenPomp, values.ShortcutNewConversation, values.ShortcutExplainCode, values.ShortcutReviewCode, values.ShortcutFixCode,
                    values.ShortcutWriteTests, values.ShortcutAddFileToContext, values.ShortcutInlinePrompt, values.ShortcutToggleFocus, values.ShortcutKnowledgeTag, values.ShortcutLiveFollow, values.ShortcutLiveBookmarks, values.ShortcutRequestFiles);
            }
        }

        [PompCategory("권한", "Permissions")]
        [PompDisplayName("항상 허용된 권한", "Always-allowed permissions")]
        [Description("")]
        public string AlwaysAllowedPolicyKeys
        {
            get
            {
                lock (gate)
                {
                    return alwaysAllowedPolicyKeysText;
                }
            }

            set
            {
                lock (gate)
                {
                    alwaysAllowedPolicyKeysText = value ?? string.Empty;
                }
            }
        }

        // ---- IPompSettings ---------------------------------------------------------------------------

        /// <inheritdoc />
        /// <remarks>Raised on the UI thread after the options dialog applied (saved) new values.</remarks>
        public event EventHandler? Changed;

        private AppliedSettings Applied => Volatile.Read(ref applied);

        string? IPompSettings.OmpExecutablePath => Applied.OmpExecutablePath;

        OmpApprovalMode IPompSettings.ApprovalMode => Applied.ApprovalMode;

        string? IPompSettings.Model => Applied.Model;

        bool IModelContextSettings.ExtendedContext => Applied.ExtendedContext;

        PompModePolicy IPompModeSettings.ModePolicy => Applied.ModePolicy;

        string? IPompSettings.ThinkingLevel => Applied.ThinkingLevel;

        string? IPompSettings.ExtraArguments => Applied.ExtraArguments;

        bool IPompSettings.LoadOmpExtensions => Applied.LoadOmpExtensions;

        bool IPompSettings.LoadDiscoveredOmpExtensions => Applied.LoadDiscoveredOmpExtensions;

        bool IPompSettings.BlockOmpNetworkTools => Applied.BlockOmpNetworkTools;

        bool IPompSettings.VerifyAfterEdits => Applied.VerifyAfterEdits;

        bool IPompSettings.IncludeEditorContextByDefault => Applied.IncludeEditorContextByDefault;

        bool IPompSettings.ComposerPredictions => Applied.ComposerPredictions;

        bool IPompSettings.WordCompletion => Applied.WordCompletion;

        bool IPompSettings.ShowTurnBenchmarks => Applied.ShowTurnBenchmarks;

        bool IPompSettings.AutoExpandThinking => Applied.AutoExpandThinking;

        bool IPompSettings.ShowRemainingQuota => Applied.ShowRemainingQuota;

        IReadOnlyCollection<string> IPompSettings.AlwaysAllowedPolicyKeys => Applied.AlwaysAllowedPolicyKeys;

        /// <summary>
        /// Adds a key to the applied rules and persists that one setting. Does not raise <see cref="Changed"/> (the caller is the
        /// permission gate itself).
        /// </summary>
        void IPompSettings.AddAlwaysAllowed(string policyKey)
        {
            var key = policyKey?.Trim();
            if (key == null || key.Length == 0)
            {
                return;
            }

            lock (gate)
            {
                var current = applied;
                if (current.AlwaysAllowedPolicyKeys.Contains(key, StringComparer.Ordinal))
                {
                    return;
                }

                Volatile.Write(ref applied, current.WithKeys(current.AlwaysAllowedPolicyKeys.Concat(new[] { key }).ToList()));

                // The dialog's copy gets the key too, so applying an open Options dialog afterwards keeps the new rule.
                var draft = ParseKeys(alwaysAllowedPolicyKeysText);
                if (!draft.Contains(key, StringComparer.Ordinal))
                {
                    draft.Add(key);
                    alwaysAllowedPolicyKeysText = FormatKeys(draft);
                }
            }

            PersistPolicyKeysInBackground();
        }

        void IPompSettings.RemoveAlwaysAllowed(string policyKey)
        {
            var key = policyKey?.Trim();
            if (key == null || key.Length == 0)
            {
                return;
            }

            lock (gate)
            {
                var current = applied;
                if (!current.AlwaysAllowedPolicyKeys.Contains(key, StringComparer.Ordinal))
                {
                    return;
                }

                Volatile.Write(ref applied, current.WithKeys(current.AlwaysAllowedPolicyKeys.Where(k => !string.Equals(k, key, StringComparison.Ordinal)).ToList()));

                var draft = ParseKeys(alwaysAllowedPolicyKeysText);
                if (draft.RemoveAll(k => string.Equals(k, key, StringComparison.Ordinal)) > 0)
                {
                    alwaysAllowedPolicyKeysText = FormatKeys(draft);
                }
            }

            PersistPolicyKeysInBackground();
        }

        /// <inheritdoc />
        public override void LoadSettingsFromStorage()
        {
            base.LoadSettingsFromStorage();
            TakeAppliedSnapshot();
        }

        /// <inheritdoc />
        public override void SaveSettingsToStorage()
        {
            base.SaveSettingsToStorage();
            TakeAppliedSnapshot();
        }

        /// <inheritdoc />
        protected override void OnApply(PageApplyEventArgs e)
        {
            base.OnApply(e);

            if (e.ApplyBehavior == ApplyKind.Apply)
            {
                // What the dialog shows now is what was applied (the base class saved it).
                TakeAppliedSnapshot();
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }

        private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value!.Trim();

        private static List<string> ParseKeys(string? text) =>
            (text ?? string.Empty)
                .Split(KeySeparators, StringSplitOptions.RemoveEmptyEntries)
                .Select(k => k.Trim())
                .Where(k => k.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();

        private static string FormatKeys(IEnumerable<string> keys) => string.Join(";", keys);

        private void TakeAppliedSnapshot()
        {
            AppliedSettings snapshot;
            lock (gate)
            {
                snapshot = AppliedSettings.Capture(this);
                Volatile.Write(ref applied, snapshot);
            }

            PompLanguage.Choice = snapshot.Language;
        }

        /// <summary>
        /// Stores the applied always-allow rules, and nothing else: the Options dialog may be open with unapplied edits of this and
        /// every other setting, which must neither be saved (<see cref="DialogPage.SaveSettingsToStorage"/> would save them all)
        /// nor be lost.
        /// </summary>
        private void PersistPolicyKeysInBackground()
        {
            _ = ThreadHelper.JoinableTaskContext.Factory.RunAsync(async () =>
            {
                try
                {
                    await ThreadHelper.JoinableTaskContext.Factory.SwitchToMainThreadAsync();
                    var property = TypeDescriptor.GetProperties(AutomationObject)[nameof(AlwaysAllowedPolicyKeys)];
                    if (property == null)
                    {
                        return;
                    }

                    lock (gate)
                    {
                        var draft = alwaysAllowedPolicyKeysText;
                        alwaysAllowedPolicyKeysText = FormatKeys(applied.AlwaysAllowedPolicyKeys);
                        try
                        {
                            SaveSetting(property);
                        }
                        finally
                        {
                            alwaysAllowedPolicyKeysText = draft;
                        }
                    }
                }
                catch (Exception)
                {
                    // Best effort: the applied value stays authoritative for this VS session.
                }
            });
        }

        public sealed class LanguageConverter : EnumConverter
        {
            public LanguageConverter() : base(typeof(PompUiLanguage)) { }

            public override object? ConvertTo(ITypeDescriptorContext? context, CultureInfo? culture, object? value, Type destinationType)
            {
                if (destinationType == typeof(string) && value is PompUiLanguage language)
                {
                    if (!Enum.IsDefined(typeof(PompUiLanguage), language)) language = PompUiLanguage.Auto;
                    // DialogPage persists through invariant conversion, not the friendly property-grid labels.
                    if (culture == null || culture.Equals(CultureInfo.InvariantCulture)) return language.ToString();
                    return language == PompUiLanguage.Auto ? PompLanguage.Pick("자동", "Automatic") : PompLanguage.All.First(info => info.Choice == language).NativeName;
                }

                return base.ConvertTo(context, culture, value, destinationType);
            }

            public override object ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value)
            {
                if (value is string text)
                {
                    text = text.Trim();
                    if (string.Equals(text, nameof(PompUiLanguage.Auto), StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(text, "Automatic (Visual Studio language)", StringComparison.OrdinalIgnoreCase) || PompLanguage.IsLabel(text, "자동", "Automatic")) return PompUiLanguage.Auto;
                    // The names earlier versions showed: "한국어 (Korean)", "영어".
                    if (text == "한국어 (Korean)") return PompUiLanguage.Korean;
                    if (text == "영어") return PompUiLanguage.English;
                    foreach (var info in PompLanguage.All)
                    {
                        if (text == info.NativeName || string.Equals(text, info.Choice.ToString(), StringComparison.OrdinalIgnoreCase)) return info.Choice;
                    }
                    // A numeric value (an older store that kept the enum as a number) maps to its member.
                    if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && Enum.IsDefined(typeof(PompUiLanguage), number)) return (PompUiLanguage)number;
                }

                return PompUiLanguage.Auto;
            }

            public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context) =>
                new StandardValuesCollection(new[] { PompUiLanguage.Auto }.Concat(PompLanguage.All.Select(info => info.Choice)).ToArray());
        }

        /// <summary>Shows the approval modes with the chat chip's labels; the stored value stays the member name.</summary>
        public sealed class ApprovalModeConverter : EnumConverter
        {
            private static readonly (OmpApprovalMode Mode, string Korean, string English)[] Labels =
            {
                (OmpApprovalMode.AlwaysAsk, "항상 확인", "Always ask"),
                (OmpApprovalMode.Write, "쓰기 자동 승인", "Auto-write"),
                (OmpApprovalMode.Yolo, "모두 자동 승인", "Auto-all"),
            };

            public ApprovalModeConverter() : base(typeof(OmpApprovalMode)) { }

            public override object? ConvertTo(ITypeDescriptorContext? context, CultureInfo? culture, object? value, Type destinationType)
            {
                if (destinationType == typeof(string) && value is OmpApprovalMode mode)
                {
                    if (!Enum.IsDefined(typeof(OmpApprovalMode), mode)) mode = OmpApprovalMode.AlwaysAsk;
                    // DialogPage persists through invariant conversion, not the friendly property-grid labels.
                    if (culture == null || culture.Equals(CultureInfo.InvariantCulture)) return mode.ToString();
                    foreach (var entry in Labels)
                    {
                        if (entry.Mode == mode) return PompLanguage.Pick(entry.Korean, entry.English);
                    }
                }

                return base.ConvertTo(context, culture, value, destinationType);
            }

            public override object ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value)
            {
                if (value is string text)
                {
                    text = text.Trim();
                    foreach (var entry in Labels)
                    {
                        if (string.Equals(text, entry.Mode.ToString(), StringComparison.OrdinalIgnoreCase) ||
                            PompLanguage.IsLabel(text, entry.Korean, entry.English)) return entry.Mode;
                    }

                    if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && Enum.IsDefined(typeof(OmpApprovalMode), number)) return (OmpApprovalMode)number;
                }

                return OmpApprovalMode.AlwaysAsk;
            }

            public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context) =>
                new StandardValuesCollection(new[] { OmpApprovalMode.AlwaysAsk, OmpApprovalMode.Write, OmpApprovalMode.Yolo });
        }

        public sealed class QuotaGraphBasisConverter : EnumConverter
        {
            public QuotaGraphBasisConverter() : base(typeof(QuotaGraphBasis)) { }

            public override object? ConvertTo(ITypeDescriptorContext? context, CultureInfo? culture, object? value, Type destinationType)
            {
                if (destinationType == typeof(string) && value is QuotaGraphBasis basis && culture != null && !culture.Equals(CultureInfo.InvariantCulture))
                    return basis == QuotaGraphBasis.Remaining ? PompLanguage.Pick("잔여량", "Remaining") : PompLanguage.Pick("사용량", "Used");
                return base.ConvertTo(context, culture, value, destinationType);
            }

            public override object? ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value)
            {
                if (value is string text)
                {
                    if (PompLanguage.IsLabel(text, "잔여량", "Remaining")) return QuotaGraphBasis.Remaining;
                    if (PompLanguage.IsLabel(text, "사용량", "Used")) return QuotaGraphBasis.Used;
                }
                return base.ConvertFrom(context, culture, value);
            }
        }

        public sealed class WorkScopeDefaultModeConverter : EnumConverter
        {
            public WorkScopeDefaultModeConverter() : base(typeof(WorkScopeDefaultMode)) { }

            public override object? ConvertTo(ITypeDescriptorContext? context, CultureInfo? culture, object? value, Type destinationType)
            {
                if (destinationType == typeof(string) && value is WorkScopeDefaultMode mode && culture != null && !culture.Equals(CultureInfo.InvariantCulture))
                    return mode == WorkScopeDefaultMode.Strict ? PompLanguage.Pick("엄격", "Strict") : PompLanguage.Pick("기본", "Default");
                return base.ConvertTo(context, culture, value, destinationType);
            }

            public override object? ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value)
            {
                if (value is string text)
                {
                    if (PompLanguage.IsLabel(text, "엄격", "Strict")) return WorkScopeDefaultMode.Strict;
                    if (PompLanguage.IsLabel(text, "기본", "Default")) return WorkScopeDefaultMode.Default;
                }
                return base.ConvertFrom(context, culture, value);
            }
        }

        /// <summary>Shows the comparison layouts in the POMP language; the stored value stays the member name.</summary>
        public sealed class LiveCompareLayoutConverter : EnumConverter
        {
            public LiveCompareLayoutConverter() : base(typeof(LiveCompareLayout)) { }

            public override object? ConvertTo(ITypeDescriptorContext? context, CultureInfo? culture, object? value, Type destinationType)
            {
                if (destinationType == typeof(string) && value is LiveCompareLayout layout)
                {
                    if (culture == null || culture.Equals(CultureInfo.InvariantCulture)) return layout == LiveCompareLayout.Horizontal ? "Horizontal" : "Vertical";
                    return layout == LiveCompareLayout.Horizontal ? PompLanguage.Pick("가로 (좌우로 나란히)", "Side by side") : PompLanguage.Pick("세로 (위아래로)", "Stacked");
                }
                return base.ConvertTo(context, culture, value, destinationType);
            }

            public override object ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value)
            {
                if (value is string text)
                {
                    text = text.Trim();
                    if (PompLanguage.IsLabel(text, "가로 (좌우로 나란히)", "Side by side") || string.Equals(text, "Horizontal", StringComparison.OrdinalIgnoreCase)) return LiveCompareLayout.Horizontal;
                }
                return LiveCompareLayout.Vertical;
            }

            public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context) =>
                new StandardValuesCollection(new[] { LiveCompareLayout.Vertical, LiveCompareLayout.Horizontal });
        }

        /// <summary>Shows the Live mark positions in the POMP language; the stored value stays the member name.</summary>
        public sealed class LiveChangeMarkPositionConverter : EnumConverter
        {
            public LiveChangeMarkPositionConverter() : base(typeof(LiveChangeMarkPosition)) { }

            public override object? ConvertTo(ITypeDescriptorContext? context, CultureInfo? culture, object? value, Type destinationType)
            {
                if (destinationType == typeof(string) && value is LiveChangeMarkPosition position)
                {
                    if (culture == null || culture.Equals(CultureInfo.InvariantCulture)) return position == LiveChangeMarkPosition.Left ? "Left" : "Right";
                    return position == LiveChangeMarkPosition.Left ? PompLanguage.Pick("코드 왼쪽", "Left of the code") : PompLanguage.Pick("코드 오른쪽", "Right of the code");
                }
                return base.ConvertTo(context, culture, value, destinationType);
            }

            public override object ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value)
            {
                if (value is string text)
                {
                    text = text.Trim();
                    if (PompLanguage.IsLabel(text, "코드 왼쪽", "Left of the code") || string.Equals(text, "Left", StringComparison.OrdinalIgnoreCase)) return LiveChangeMarkPosition.Left;
                }
                return LiveChangeMarkPosition.Right;
            }

            public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context) =>
                new StandardValuesCollection(new[] { LiveChangeMarkPosition.Right, LiveChangeMarkPosition.Left });
        }

        /// <summary>Shows the Live change retention choices in the POMP language; the stored value stays the member name.</summary>
        public sealed class LiveChangeRetentionConverter : EnumConverter
        {
            private static readonly (LiveChangeRetention Value, string Korean, string English)[] Labels =
            {
                (LiveChangeRetention.LastRequest, "마지막 수정 요청만", "Last editing request only"),
                (LiveChangeRetention.UntilSaved, "파일을 저장할 때까지", "Until the file is saved"),
                (LiveChangeRetention.Conversation, "대화 동안 모두", "Whole conversation"),
            };

            public LiveChangeRetentionConverter() : base(typeof(LiveChangeRetention)) { }

            public override object? ConvertTo(ITypeDescriptorContext? context, CultureInfo? culture, object? value, Type destinationType)
            {
                if (destinationType == typeof(string) && value is LiveChangeRetention retention)
                {
                    if (!Enum.IsDefined(typeof(LiveChangeRetention), retention)) retention = LiveChangeRetention.LastRequest;
                    if (culture == null || culture.Equals(CultureInfo.InvariantCulture)) return retention.ToString();
                    foreach (var entry in Labels)
                        if (entry.Value == retention) return PompLanguage.Pick(entry.Korean, entry.English);
                }
                return base.ConvertTo(context, culture, value, destinationType);
            }

            public override object ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value)
            {
                if (value is string text)
                {
                    text = text.Trim();
                    foreach (var entry in Labels)
                        if (string.Equals(text, entry.Value.ToString(), StringComparison.OrdinalIgnoreCase)
                            || PompLanguage.IsLabel(text, entry.Korean, entry.English)) return entry.Value;
                }
                return LiveChangeRetention.LastRequest;
            }

            public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context) =>
                new StandardValuesCollection(new[] { LiveChangeRetention.LastRequest, LiveChangeRetention.UntilSaved, LiveChangeRetention.Conversation });
        }

        /// <summary>Shows the voice input models in the POMP language, smallest first; the stored value stays the member name.</summary>
        public sealed class DictationModelConverter : EnumConverter
        {
            private static readonly (DictationModel Value, string Korean, string English)[] Labels =
            {
                (DictationModel.Fast, "빠름 (Whisper base, 약 60 MB)", "Fast (Whisper base, about 60 MB)"),
                (DictationModel.Balanced, "균형 (Whisper small, 약 190 MB)", "Balanced (Whisper small, about 190 MB)"),
                (DictationModel.Accurate, "정확 (Whisper large-v3-turbo, 약 600 MB)", "Accurate (Whisper large-v3-turbo, about 600 MB)"),
            };

            public DictationModelConverter() : base(typeof(DictationModel)) { }

            public override object? ConvertTo(ITypeDescriptorContext? context, CultureInfo? culture, object? value, Type destinationType)
            {
                if (destinationType == typeof(string) && value is DictationModel model)
                {
                    if (!Enum.IsDefined(typeof(DictationModel), model)) model = DictationModel.Balanced;
                    if (culture == null || culture.Equals(CultureInfo.InvariantCulture)) return model.ToString();
                    foreach (var entry in Labels)
                        if (entry.Value == model) return PompLanguage.Pick(entry.Korean, entry.English);
                }
                return base.ConvertTo(context, culture, value, destinationType);
            }

            public override object ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value)
            {
                if (value is string text)
                {
                    text = text.Trim();
                    foreach (var entry in Labels)
                        if (string.Equals(text, entry.Value.ToString(), StringComparison.OrdinalIgnoreCase)
                            || PompLanguage.IsLabel(text, entry.Korean, entry.English)) return entry.Value;
                }
                return DictationModel.Balanced;
            }

            public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context) =>
                new StandardValuesCollection(new[] { DictationModel.Fast, DictationModel.Balanced, DictationModel.Accurate });
        }

        /// <summary>The settings in effect. Immutable; replaced as a whole.</summary>
        public sealed class ComputerUsePolicyConverter : EnumConverter
        {
            public ComputerUsePolicyConverter() : base(typeof(ComputerUsePolicy)) { }

            public override object? ConvertTo(ITypeDescriptorContext? context, CultureInfo? culture, object? value, Type destinationType)
            {
                if (destinationType == typeof(string) && value is ComputerUsePolicy policy)
                {
                    if (culture == null || culture.Equals(CultureInfo.InvariantCulture)) return policy.ToString();
                    return policy == ComputerUsePolicy.Off ? PompLanguage.Pick("사용 안 함", "Off") : PompLanguage.Pick("대화별", "Per conversation");
                }
                return base.ConvertTo(context, culture, value, destinationType);
            }

            public override object? ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value)
            {
                if (value is string text)
                {
                    text = text.Trim();
                    if (PompLanguage.IsLabel(text, "사용 안 함", "Off")) return ComputerUsePolicy.Off;
                    if (PompLanguage.IsLabel(text, "대화별", "Per conversation") || string.Equals(text, "PerConversation", StringComparison.OrdinalIgnoreCase)) return ComputerUsePolicy.PerConversation;
                }
                return base.ConvertFrom(context, culture, value);
            }
        }

        /// <summary>Only installed roles and teams are selectable.</summary>
        public sealed class DefaultAgentConverter : StringConverter
        {
            public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => true;

            public override bool GetStandardValuesExclusive(ITypeDescriptorContext? context) => false;

            public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context)
            {
                var values = new List<string>();
                try
                {
                    var root = Pomp.VisualStudio.Composition.PompServices.Current?.ActiveSession?.EditorSessionContext.WorkspaceRoot;
                    var roster = new AgentRoster(root);
                    foreach (var role in roster.ListRoles().Where(r => !r.Shadowed && string.IsNullOrEmpty(r.Error)).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        if (!values.Contains(role.Name, StringComparer.OrdinalIgnoreCase)) values.Add(role.Name);
                    }
                    foreach (var team in roster.ListTeams().Where(t => !t.Shadowed && string.IsNullOrEmpty(t.Error)).OrderBy(t => t.Id, StringComparer.OrdinalIgnoreCase))
                    {
                        var key = "team:" + team.Id;
                        if (!values.Contains(key, StringComparer.OrdinalIgnoreCase)) values.Add(key);
                    }
                }
                catch
                {
                    // Do not offer a deleted role when the roster is not available yet.
                }
                return new StandardValuesCollection(values);
            }
        }

        private sealed class AppliedSettings
        {
            private AppliedSettings(PompOptionsPage page)
            {
                OmpExecutablePath = NullIfBlank(page.OmpExecutablePath);
                DefaultAgent = NormalizeDefaultAgent(page.DefaultAgent);
                ApprovalMode = page.ApprovalMode;
                ShortcutSend = page.ShortcutSend;
                ShortcutSendTargetPicker = page.ShortcutSendTargetPicker;
                ShortcutPreviousTarget = page.ShortcutPreviousTarget;
                ShortcutNextTarget = page.ShortcutNextTarget;
                ShortcutPreviousChatTab = page.ShortcutPreviousChatTab;
                ShortcutNextChatTab = page.ShortcutNextChatTab;
                ShortcutContextBasket = page.ShortcutContextBasket;
                ShortcutEditorContext = page.ShortcutEditorContext;
                ShortcutLiveFollow = page.ShortcutLiveFollow;
                ShortcutLiveBookmarks = page.ShortcutLiveBookmarks;
                ShortcutPermissionMode = page.ShortcutPermissionMode;
                ShortcutAllow = page.ShortcutAllow;
                ShortcutDeny = page.ShortcutDeny;
                ShortcutOpenPomp = page.ShortcutOpenPomp;
                ShortcutNewConversation = page.ShortcutNewConversation;
                ShortcutExplainCode = page.ShortcutExplainCode;
                ShortcutReviewCode = page.ShortcutReviewCode;
                ShortcutFixCode = page.ShortcutFixCode;
                ShortcutWriteTests = page.ShortcutWriteTests;
                ShortcutAddFileToContext = page.ShortcutAddFileToContext;
                ShortcutRequestFiles = page.ShortcutRequestFiles;
                ShortcutInlinePrompt = page.ShortcutInlinePrompt;
                ShortcutKnowledgeTag = page.ShortcutKnowledgeTag;
                ShortcutToggleFocus = page.ShortcutToggleFocus;
                Model = NullIfBlank(page.Model);
                ExtendedContext = page.ExtendedContext;
                ModePolicy = new PompModePolicy(page.DefaultPersistent, page.PersistentMaxMinutes, page.ModeTokenLimit,
                    page.ConfirmReasoningMode, page.InheritReasoningMode, page.MaxUltraWorkers);
                BackgroundSessions = new BackgroundSessionPolicy(page.BackgroundSessionIdleSeconds, page.MaxBackgroundSessions);
                ThinkingLevel = NullIfBlank(page.ThinkingLevel);
                ExtraArguments = NullIfBlank(page.ExtraArguments);
                LoadOmpExtensions = page.LoadOmpExtensions;
                LoadDiscoveredOmpExtensions = page.LoadDiscoveredOmpExtensions;
                BlockOmpNetworkTools = page.BlockOmpNetworkTools;
                VerifyAfterEdits = page.VerifyAfterEdits;
                Language = page.Language;
                DefaultStrictWorkScope = page.DefaultWorkScopeMode == WorkScopeDefaultMode.Strict;
                IncludeEditorContextByDefault = page.IncludeEditorContextByDefault;
                EditorContextLimits = new EditorContextLimits(page.EditorContextLines, page.EditorContextLargeFileLines, page.EditorContextLargeFileThreshold,
                    page.EditorContextSelectedChars, page.EditorContextLineChars, page.EditorContextWindowChars, page.EditorContextErrors, page.EditorContextTimeoutSeconds);
                ComposerPredictions = page.ComposerPredictions;
                WordCompletion = page.WordCompletion;
                ShowTurnBenchmarks = page.ShowTurnBenchmarks;
                AutoExpandThinking = page.AutoExpandThinking;
                ShowRemainingQuota = page.UsageGraphBasis == QuotaGraphBasis.Remaining;
                DictationModel = Enum.IsDefined(typeof(DictationModel), page.DictationModel) ? page.DictationModel : DictationModel.Balanced;
                DictationLanguage = Dictation.NormalizeLanguage(page.DictationLanguage);
                EnableCodeCaptions = page.EnableCodeCaptions;
                LiveFollowEnabled = page.LiveFollowEnabled;
                LiveBookmarksEnabled = page.LiveBookmarksEnabled;
                LiveChangeBackground = page.LiveChangeBackground;
                LiveChangeSymbols = page.LiveChangeSymbols;
                LiveChangeMarkPosition = page.LiveChangeMarkPosition == LiveChangeMarkPosition.Left ? LiveChangeMarkPosition.Left : LiveChangeMarkPosition.Right;
                LiveCompareLayout = page.LiveCompareLayout == LiveCompareLayout.Horizontal ? LiveCompareLayout.Horizontal : LiveCompareLayout.Vertical;
                LiveChangeRetention = Enum.IsDefined(typeof(LiveChangeRetention), page.LiveChangeRetention) ? page.LiveChangeRetention : LiveChangeRetention.LastRequest;
                LiveChangesVisible = page.LiveChangesVisible;
                LiveHistoryLimit = Math.Max(MinLiveHistoryLimit, Math.Min(MaxLiveHistoryLimit, page.LiveHistoryLimit));
                UseNativeCodeLensCaptions = page.UseNativeCodeLensCaptions;
                EnableExperimentalIsolation = page.EnableExperimentalIsolation;
                EnableInteractiveTerminal = page.EnableInteractiveTerminal;
                EnableLocalEmbeddings = page.EnableLocalEmbeddings;
                LocalEmbeddingEndpoint = page.LocalEmbeddingEndpoint?.Trim() ?? "";
                LocalEmbeddingModel = page.LocalEmbeddingModel?.Trim() ?? "";
                EnableInlineCompletions = page.EnableInlineCompletions;
                InlineCompletionTimeoutSeconds = Math.Max(InlineCompletionLimits.MinSeconds, Math.Min(InlineCompletionLimits.MaxSeconds, page.InlineCompletionTimeoutSeconds));
                InlineAssistantModel = NullIfBlank(page.InlineAssistantModel);
                ModelRoles = BuildModelRoles(page.ModelRoleSmol, page.ModelRoleSlow, page.ModelRoleTask, page.ModelRolePlan, page.ModelRoleCommit, page.ModelRoleVision);
                ComputerUseMode = page.ComputerUseMode;
                BrowserControl = page.BrowserControl;
                ComputerConfirmReads = page.ComputerConfirmReads;
                ComputerMultipleConversations = page.ComputerMultipleConversations;
                KnowledgeLineColors = page.KnowledgeLineColors;
                AlwaysAllowedPolicyKeys = ParseKeys(page.AlwaysAllowedPolicyKeys).AsReadOnly();
            }

            private AppliedSettings(AppliedSettings source, IReadOnlyCollection<string> keys)
            {
                OmpExecutablePath = source.OmpExecutablePath;
                DefaultAgent = source.DefaultAgent;
                ApprovalMode = source.ApprovalMode;
                ShortcutSend = source.ShortcutSend;
                ShortcutSendTargetPicker = source.ShortcutSendTargetPicker;
                ShortcutPreviousTarget = source.ShortcutPreviousTarget;
                ShortcutNextTarget = source.ShortcutNextTarget;
                ShortcutPreviousChatTab = source.ShortcutPreviousChatTab;
                ShortcutNextChatTab = source.ShortcutNextChatTab;
                ShortcutContextBasket = source.ShortcutContextBasket;
                ShortcutEditorContext = source.ShortcutEditorContext;
                ShortcutLiveFollow = source.ShortcutLiveFollow;
                ShortcutLiveBookmarks = source.ShortcutLiveBookmarks;
                ShortcutPermissionMode = source.ShortcutPermissionMode;
                ShortcutAllow = source.ShortcutAllow;
                ShortcutDeny = source.ShortcutDeny;
                ShortcutOpenPomp = source.ShortcutOpenPomp;
                ShortcutNewConversation = source.ShortcutNewConversation;
                ShortcutExplainCode = source.ShortcutExplainCode;
                ShortcutReviewCode = source.ShortcutReviewCode;
                ShortcutFixCode = source.ShortcutFixCode;
                ShortcutWriteTests = source.ShortcutWriteTests;
                ShortcutAddFileToContext = source.ShortcutAddFileToContext;
                ShortcutRequestFiles = source.ShortcutRequestFiles;
                ShortcutInlinePrompt = source.ShortcutInlinePrompt;
                ShortcutKnowledgeTag = source.ShortcutKnowledgeTag;
                ShortcutToggleFocus = source.ShortcutToggleFocus;
                Model = source.Model;
                ExtendedContext = source.ExtendedContext;
                ModePolicy = source.ModePolicy;
                BackgroundSessions = source.BackgroundSessions;
                ThinkingLevel = source.ThinkingLevel;
                ExtraArguments = source.ExtraArguments;
                LoadOmpExtensions = source.LoadOmpExtensions;
                LoadDiscoveredOmpExtensions = source.LoadDiscoveredOmpExtensions;
                BlockOmpNetworkTools = source.BlockOmpNetworkTools;
                VerifyAfterEdits = source.VerifyAfterEdits;
                Language = source.Language;
                DefaultStrictWorkScope = source.DefaultStrictWorkScope;
                IncludeEditorContextByDefault = source.IncludeEditorContextByDefault;
                EditorContextLimits = source.EditorContextLimits;
                ComposerPredictions = source.ComposerPredictions;
                WordCompletion = source.WordCompletion;
                ShowTurnBenchmarks = source.ShowTurnBenchmarks;
                AutoExpandThinking = source.AutoExpandThinking;
                ShowRemainingQuota = source.ShowRemainingQuota;
                DictationModel = source.DictationModel;
                DictationLanguage = source.DictationLanguage;
                EnableCodeCaptions = source.EnableCodeCaptions;
                LiveFollowEnabled = source.LiveFollowEnabled;
                LiveBookmarksEnabled = source.LiveBookmarksEnabled;
                LiveChangeBackground = source.LiveChangeBackground;
                LiveChangeSymbols = source.LiveChangeSymbols;
                LiveChangeMarkPosition = source.LiveChangeMarkPosition;
                LiveCompareLayout = source.LiveCompareLayout;
                LiveChangeRetention = source.LiveChangeRetention;
                LiveChangesVisible = source.LiveChangesVisible;
                LiveHistoryLimit = source.LiveHistoryLimit;
                UseNativeCodeLensCaptions = source.UseNativeCodeLensCaptions;
                EnableExperimentalIsolation = source.EnableExperimentalIsolation;
                EnableInteractiveTerminal = source.EnableInteractiveTerminal;
                EnableLocalEmbeddings = source.EnableLocalEmbeddings;
                LocalEmbeddingEndpoint = source.LocalEmbeddingEndpoint;
                LocalEmbeddingModel = source.LocalEmbeddingModel;
                EnableInlineCompletions = source.EnableInlineCompletions;
                InlineCompletionTimeoutSeconds = source.InlineCompletionTimeoutSeconds;
                InlineAssistantModel = source.InlineAssistantModel;
                ModelRoles = source.ModelRoles;
                ComputerUseMode = source.ComputerUseMode;
                BrowserControl = source.BrowserControl;
                ComputerConfirmReads = source.ComputerConfirmReads;
                ComputerMultipleConversations = source.ComputerMultipleConversations;
                KnowledgeLineColors = source.KnowledgeLineColors;
                AlwaysAllowedPolicyKeys = keys;
            }

            public string? OmpExecutablePath { get; }

            public string? DefaultAgent { get; }

            public OmpApprovalMode ApprovalMode { get; private set; }

            // Raw chord texts; UiShortcutChords normalizes them when the host reads them.
            public string? ShortcutSend { get; }
            public string? ShortcutSendTargetPicker { get; }
            public string? ShortcutPreviousTarget { get; }
            public string? ShortcutNextTarget { get; }
            public string? ShortcutPreviousChatTab { get; }
            public string? ShortcutNextChatTab { get; }
            public string? ShortcutContextBasket { get; }
            public string? ShortcutEditorContext { get; }
            public string? ShortcutLiveFollow { get; }
            public string? ShortcutLiveBookmarks { get; }
            public string? ShortcutPermissionMode { get; }
            public string? ShortcutAllow { get; }
            public string? ShortcutDeny { get; }
            public string? ShortcutOpenPomp { get; }
            public string? ShortcutNewConversation { get; }
            public string? ShortcutExplainCode { get; }
            public string? ShortcutReviewCode { get; }
            public string? ShortcutFixCode { get; }
            public string? ShortcutWriteTests { get; }
            public string? ShortcutAddFileToContext { get; }
            public string? ShortcutRequestFiles { get; }
            public string? ShortcutInlinePrompt { get; }
            public string? ShortcutKnowledgeTag { get; }
            public string? ShortcutToggleFocus { get; }

            public string? Model { get; }

            public bool ExtendedContext { get; }
            public PompModePolicy ModePolicy { get; }

            public BackgroundSessionPolicy BackgroundSessions { get; }

            public string? ThinkingLevel { get; }

            public string? ExtraArguments { get; }

            public bool LoadOmpExtensions { get; }

            public bool LoadDiscoveredOmpExtensions { get; }

            public bool BlockOmpNetworkTools { get; }

            public bool VerifyAfterEdits { get; }

            public PompUiLanguage Language { get; }

            public bool DefaultStrictWorkScope { get; }

            public bool IncludeEditorContextByDefault { get; }

            public EditorContextLimits EditorContextLimits { get; }

            public bool ComposerPredictions { get; }

            public bool WordCompletion { get; }

            public bool ShowTurnBenchmarks { get; }
            public bool AutoExpandThinking { get; }
            public bool ShowRemainingQuota { get; }

            public DictationModel DictationModel { get; }

            public string? DictationLanguage { get; }

            public bool EnableCodeCaptions { get; private set; }
            public bool LiveFollowEnabled { get; private set; }
            public bool LiveBookmarksEnabled { get; private set; }
            public bool LiveChangeBackground { get; }
            public bool LiveChangeSymbols { get; }
            public LiveChangeMarkPosition LiveChangeMarkPosition { get; }
            public LiveCompareLayout LiveCompareLayout { get; }
            public LiveChangeRetention LiveChangeRetention { get; }
            public bool LiveChangesVisible { get; private set; }
            public int LiveHistoryLimit { get; }
            public bool UseNativeCodeLensCaptions { get; }
            public bool EnableExperimentalIsolation { get; }
            public bool EnableInteractiveTerminal { get; }
            public bool EnableLocalEmbeddings { get; }
            public string LocalEmbeddingEndpoint { get; }
            public string LocalEmbeddingModel { get; }

            public bool EnableInlineCompletions { get; private set; }

            public int InlineCompletionTimeoutSeconds { get; }

            public string? InlineAssistantModel { get; private set; }

            public IReadOnlyDictionary<string, string> ModelRoles { get; private set; }

            public ComputerUsePolicy ComputerUseMode { get; }
            public bool BrowserControl { get; }
            public bool ComputerConfirmReads { get; }
            public bool ComputerMultipleConversations { get; }

            public bool KnowledgeLineColors { get; }

            public IReadOnlyCollection<string> AlwaysAllowedPolicyKeys { get; }

            public static AppliedSettings Capture(PompOptionsPage page) => new AppliedSettings(page);

            public AppliedSettings WithKeys(List<string> keys) => new AppliedSettings(this, keys.AsReadOnly());

            /// <summary>This snapshot with the approval mode changed outside the Options dialog.</summary>
            public AppliedSettings WithApprovalMode(OmpApprovalMode mode)
            {
                var copy = (AppliedSettings)MemberwiseClone();
                copy.ApprovalMode = mode;
                return copy;
            }

            public AppliedSettings WithLive(bool? follow = null, bool? bookmarks = null, bool? changesVisible = null)
            {
                var copy = (AppliedSettings)MemberwiseClone();
                if (follow.HasValue) copy.LiveFollowEnabled = follow.Value;
                if (bookmarks.HasValue) copy.LiveBookmarksEnabled = bookmarks.Value;
                if (changesVisible.HasValue) copy.LiveChangesVisible = changesVisible.Value;
                return copy;
            }

            /// <summary>This snapshot with editor settings changed outside the Options dialog.</summary>
            public AppliedSettings WithEditor(bool? inlineCompletions = null, bool? codeCaptions = null, string? inlineModel = null)
            {
                var copy = (AppliedSettings)MemberwiseClone();
                if (inlineCompletions != null) copy.EnableInlineCompletions = inlineCompletions.Value;
                if (codeCaptions != null) copy.EnableCodeCaptions = codeCaptions.Value;
                if (inlineModel != null) copy.InlineAssistantModel = NullIfBlank(inlineModel);
                return copy;
            }

            public AppliedSettings WithModelRole(string role, string value)
            {
                var copy = (AppliedSettings)MemberwiseClone();
                var next = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var entry in ModelRoles) next[entry.Key] = entry.Value;
                var normalized = ModelRoleSettings.NormalizeValue(value);
                if (normalized.Length > 0) next[role] = normalized;
                else next.Remove(role);
                copy.ModelRoles = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(next);
                return copy;
            }

            private static string? NormalizeDefaultAgent(string? raw)
            {
                var trimmed = raw?.Trim();
                return string.IsNullOrEmpty(trimmed) ? null : trimmed;
            }

            private static IReadOnlyDictionary<string, string> BuildModelRoles(string? smol, string? slow, string? task, string? plan, string? commit, string? vision)
            {
                var roles = new Dictionary<string, string>(StringComparer.Ordinal);
                void Put(string role, string? raw)
                {
                    var normalized = ModelRoleSettings.NormalizeValue(raw);
                    if (normalized.Length > 0) roles[role] = normalized;
                }
                Put("smol", smol);
                Put("slow", slow);
                Put("task", task);
                Put("plan", plan);
                Put("commit", commit);
                Put("vision", vision);
                return new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(roles);
            }
        }
    }
}
