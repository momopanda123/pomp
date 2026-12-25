/**
 * Dev-only mock of the Visual Studio host, installed by main.tsx when the page runs in a plain browser
 * (no `window.chrome.webview`). It is imported dynamically behind `import.meta.env.DEV`, so it is not part of
 * production bundles.
 *
 * Query parameters (all optional):
 *   scenario = idle (default) | chat | permission | diff | queue | dialog | form | error | long | full | reconnect | failed | setup
 *              (form: the engine's `ask` tool, one dialog/request with method "form"; its answer is shown as a notice)
 *              (setup: omp has no model provider yet, so the page shows the engine setup panel; every scenario answers setup/command)
 *   theme    = dark (default) | light
 *   locale   = ko (default) | en
 *   autosend = 0      do not type the scenario's first prompt automatically
 *   speed    = 1      time multiplier (2 = twice as fast)
 *   until    = <ms>   freeze the timeline at this point (deterministic screenshots)
 *   newsession = completed (default) | failed | cancelled   how the host answers "New session"
 *   replay = 1 | truncated   start with a replay fixture (or call window.pompMockHost.replay later)
 *   teamTranscript = 1   opening the feature-dev team tab delivers a three-member exchange; revisiting the tab replays it
 *   accounts  = comma separated provider ids that are signed in at the start (default openai-codex,anthropic; none in "setup")
 *   providers = ok (default) | error | slow   how the host answers listProviders (error: providersError, slow: 3 s)
 *   models    = ok (default) | error | slow   how the host answers listModels
 *   usage     = ok (default) | error | slow   how the host answers listUsage (slow: 6 s, error: usage.error)
 *   logout    = ok (default) | error | slow | env   how the host answers a sign-out (slow: 6 s, error: an error answer, env: the
 *               provider stays authenticated afterwards, as with an API key or an environment variable)
 *   permissionMode = ok (default) | error   how the host answers a permission-mode change (error: a failed correlated reply)
 *   commands  = ok (default) | empty   engine slash-command list (empty also while the bridge is stopped)
 *   sessions  = ok (default) | error | slow | empty   session list/operations (slow: 3 s, error: a correlated reply)
 *   background = ok (default) | error   task history deletion
 *   preview   = ok (default) | error | slow   preview any listed entry without switching
 *   rename    = ok (default) | error | slow   rename the current session/header
 *   compact   = ok (default) | error | slow   compression (1.2 s normally; 3 s when slow)
 *   switch    = ok (default) | error | slow   switch session and replay a short transcript
 *   messages  = ok (default) | error | slow   40-message pages with nextCursor
 *   knowledge = empty | many | duplicate | migrate (both scopes) | project | user (one pending scope)
 *   knowledgeDraft = 1   the editor's "Add to Knowledge > New" arrives at the start (knowledge/draft), as window.pompMockHost.knowledge.draft() sends it later
 *
 * Whatever the scenario, typing a message in the composer starts a turn of the scenario's kind.
 * In Ultra mode the first one or two configured workers also run a task each, streamed as ultra/worker* messages.
 *
 * Sign-in (login command) follows the provider: openai-codex opens a browser link and finishes by itself, anthropic asks for an
 * authorization code (answerPrompt; "wrong-code" is refused once), github-copilot shows a device code and terminal-sso needs
 * a terminal. The official Antigravity CLI handles its own sign-in without a prompt in the WebView.
 * Other providers finish like openai-codex. Alternate sign-in methods connect the account named in STORED_UNDER.
 */
import type { ComposerInputElement } from '../components/AttachmentInputElement';
import { canDeleteBackgroundJob, DEFAULT_SHORTCUTS, LOCAL_SERVER_APIS, MODEL_ROLES } from '../protocol';
import { resolveRoles } from '../agentRoster';
import { ACP_PROVIDER } from '../setup';
import type {
  AgentsCommand,
  ApprovalMode,
  AgentHookRule,
  SavedWorkflow,
  AutomationRun,
  AutomationSchedule,
  BtwRecord,
  BtwStatus,
  CommandInfo,
  ContextUsage,
  ComputerSetCommand,
  ComputerStatePayload,
  DictationSetCommand,
  DictationStatePayload,
  HostMessage,
  HostMessageType,
  HostToUi,
  ModelRoleKey,
  PermissionRequestPayload,
  Role,
  RoleAvatar,
  SessionEntry,
  SessionHistoryCommand,
  SessionHistoryMessage,
  SessionHistoryState,
  SessionInfoPayload,
  SessionMode,
  SetupCommand,
  SetupModel,
  SetupModelRole,
  SetupProvider,
  SetupProviderAccount,
  SetupSavedKey,
  SetupLocalServer,
  SetupModelShare,
  SetupStatePayload,
  SetupUsagePayload,
  Team,
  ToolPreset,
  UiToHost,
  UsageReport,
  WorkspaceFile,
} from '../protocol';
import { createMockToolsHandler } from './mockTools';
import { createMockConversations } from './mockConversations';
import type { BackgroundSession, ConversationPartner } from '../conversationProtocol';
import { isKnowledgeModel } from '../knowledge';
import { createMockKnowledge, type MockKnowledgeControls } from './mockKnowledge';
import { createMockAdvisors } from './mockAdvisors';
import { createMockWork } from './mockWork';
import { createMockRemote } from './mockRemote';

declare global {
  interface Window {
    /** Dev-only control surface; production excludes this entire module. */
    pompMockHost?: {
      emit: (message: HostMessage) => void;
      replay: (truncated?: boolean, messages?: HostMessage[]) => void;
      sent: unknown[];
      /** Editor drafts, agent proposals, concurrent changes and model response controls. */
      knowledge: MockKnowledgeControls;
      /** The automation run history: change `runs` in place, then `push` posts agentHooks/state as the host does after a run changes. */
      automation: { runs: AutomationRun[]; push: () => void };
    };
  }
}

type Listener = (event: { data: unknown }) => void;
type Scenario = 'idle' | 'chat' | 'permission' | 'diff' | 'queue' | 'dialog' | 'form' | 'error' | 'long' | 'full' | 'reconnect' | 'failed' | 'setup';

const SCENARIOS: readonly Scenario[] = ['idle', 'chat', 'permission', 'diff', 'queue', 'dialog', 'form', 'error', 'long', 'full', 'reconnect', 'failed', 'setup'];

// ---- Themes (VS 2022 look-alikes; every variable of docs/ui-protocol.md) -------------------------

const DARK: Record<string, string> = {
  '--pomp-bg': '#1f1f1f',
  '--pomp-fg': '#f1f1f1',
  '--pomp-muted-fg': '#a0a0a0',
  '--pomp-border': '#3f3f46',
  '--pomp-panel-bg': '#252526',
  '--pomp-input-bg': '#333337',
  '--pomp-input-fg': '#f1f1f1',
  '--pomp-input-border': '#434346',
  '--pomp-focus-border': '#007acc',
  '--pomp-button-bg': '#0e70c0',
  '--pomp-button-fg': '#ffffff',
  '--pomp-button-hover-bg': '#1c97ea',
  '--pomp-button-secondary-bg': '#3f3f46',
  '--pomp-button-secondary-fg': '#f1f1f1',
  '--pomp-link': '#3794ff',
  '--pomp-accent': '#4fa8e8',
  '--pomp-error': '#f48771',
  '--pomp-warning': '#e0b341',
  '--pomp-success': '#6ac48a',
  '--pomp-code-bg': '#181818',
  '--pomp-selection-bg': '#264f78',
  '--pomp-scrollbar': 'rgba(146, 146, 146, 0.4)',
  '--pomp-diff-add-bg': 'rgba(155, 185, 85, 0.2)',
  '--pomp-diff-del-bg': 'rgba(255, 0, 0, 0.2)',
};

const LIGHT: Record<string, string> = {
  '--pomp-bg': '#f5f5f5',
  '--pomp-fg': '#1e1e1e',
  '--pomp-muted-fg': '#717171',
  '--pomp-border': '#cccedb',
  '--pomp-panel-bg': '#eeeef2',
  '--pomp-input-bg': '#ffffff',
  '--pomp-input-fg': '#1e1e1e',
  '--pomp-input-border': '#cccedb',
  '--pomp-focus-border': '#007acc',
  '--pomp-button-bg': '#0e70c0',
  '--pomp-button-fg': '#ffffff',
  '--pomp-button-hover-bg': '#1c97ea',
  '--pomp-button-secondary-bg': '#dcdce4',
  '--pomp-button-secondary-fg': '#1e1e1e',
  '--pomp-link': '#0066b8',
  '--pomp-accent': '#0e70c0',
  '--pomp-error': '#c72e2e',
  '--pomp-warning': '#9a6700',
  '--pomp-success': '#1a7f37',
  '--pomp-code-bg': '#e8e9ef',
  '--pomp-selection-bg': '#add6ff',
  '--pomp-scrollbar': 'rgba(100, 100, 100, 0.4)',
  '--pomp-diff-add-bg': 'rgba(46, 160, 67, 0.22)',
  '--pomp-diff-del-bg': 'rgba(248, 81, 73, 0.22)',
};

// ---- Sample content ------------------------------------------------------------------------------

const PROMPT = '이 솔루션의 빌드 오류를 확인하고 고쳐줘';

const THINKING =
  '빌드 오류 목록부터 확인해야 한다. read_error_list VS 도구로 현재 오류를 가져오고, 문제가 되는 파일을 열어 ' +
  '원인을 파악하자. 저장하지 않은 버퍼가 있을 수 있으니 디스크 파일이 아니라 VS 버퍼를 기준으로 읽어야 한다. ' +
  '원인이 확실해지면 hashline 편집으로 최소한만 고치고, 마지막에 다시 빌드해서 확인한다.';

const ANSWER = `## 빌드 오류 원인

\`Program.cs\` 12번째 줄에서 **세미콜론이 누락**되어 있었습니다. 함께 보고된 오류는 다음과 같습니다.

1. \`CS1002\` — \`;\` 필요 (\`Program.cs:12\`)
2. \`CS0103\` — 현재 컨텍스트에 \`config\` 이름이 없습니다
3. \`CS8600\` — null 리터럴을 non-nullable 형식으로 변환 (*경고*)

수정한 코드는 다음과 같습니다.

\`\`\`csharp
internal static class Program
{
    private static int Main(string[] args)
    {
        var config = Load(args[0]);   // 세미콜론 추가
        var message = $"Building {config.Name} for configuration {config.Configuration} on platform {config.Platform} (warnings as errors: off)";
        Console.WriteLine(message);
        return 0;
    }
}
\`\`\`

| 항목 | 수정 전 | 수정 후 |
|---|---:|---:|
| 오류 | 3 | 0 |
| 경고 | 2 | 2 |

> 저장하지 않은 버퍼까지 분석했기 때문에 디스크의 파일과 줄 번호가 다를 수 있습니다.

자세한 내용은 [컴파일러 메시지 문서](https://learn.microsoft.com/dotnet/csharp/language-reference/compiler-messages/)를 참고하세요.
셸에서는 다음과 같이 다시 확인할 수 있습니다.

\`\`\`bash
dotnet build Pomp.sln -c Release
\`\`\`

- [x] 오류 목록 확인
- [x] \`Program.cs\` 수정
- [ ] 단위 테스트 실행
`;

const SHORT_ANSWER = '요청하신 작업을 마쳤습니다. 변경한 내용은 위의 도구 호출 기록에서 확인할 수 있습니다.';

/** What the Ultra workers of a turn do, one task per configured row. */
const ULTRA_TASKS = [
  {
    assignment: 'src/Pomp.Sample/Program.cs의 빌드 오류 원인을 찾아 주세요.\n파일은 수정하지 말고 근거가 되는 줄 번호를 함께 보고해 주세요.',
    thinking: '컴파일러가 가리킨 줄부터 확인한다. CS0103은 바로 앞줄의 구문 오류 때문에 따라 나온 것일 수 있다.',
    tool: { name: 'read', args: { path: 'src/Pomp.Sample/Program.cs' }, progress: '파일 읽는 중: src/Pomp.Sample/Program.cs', tokens: 620,
      output: '7:        private static int Main(string[] args)\n8:        {\n9:            var config = Load(args[0])\n10:            Console.WriteLine(config.Name);' },
    answer: '### 원인\n\n- `Program.cs` 9번째 줄 끝에 **세미콜론이 없습니다** (CS1002).\n- CS0103은 이 구문 오류에서 이어진 오류라 따로 고칠 필요가 없습니다.\n\n파일은 수정하지 않았습니다.',
  },
  {
    assignment: 'Load 메서드를 호출하는 곳을 모두 찾아 null 반환을 처리하는지 확인해 주세요.',
    thinking: 'Load의 호출부를 검색한 다음 반환값을 바로 역참조하는 곳을 추린다. 테스트 코드도 범위에 넣어야 한다.',
    tool: { name: 'grep', args: { pattern: 'Load\\(', path: 'src' }, progress: '검색 중: Load\\(', tokens: 410,
      output: 'src/Pomp.Sample/Program.cs:9: var config = Load(args[0])\nsrc/Pomp.Sample/Program.cs:18: private static Config? Load(string path)' },
    answer: '### 호출부 점검\n\n| 위치 | null 처리 |\n|---|---|\n| `Program.cs:9` | 없음 |\n\n`Load`는 파일이 없으면 `null`을 반환하므로 `config.Name`을 읽기 전에 확인해야 합니다. 다른 호출부는 없습니다.',
  },
];

const DIFF = `--- a/src/Pomp.Sample/Program.cs
+++ b/src/Pomp.Sample/Program.cs
@@ -9,8 +9,9 @@ namespace Pomp.Sample
     internal static class Program
     {
         private static int Main(string[] args)
         {
-            var config = Load(args[0])
+            var config = Load(args[0]);
+            ArgumentNullException.ThrowIfNull(config);
             Console.WriteLine(config.Name);
             return 0;
         }
@@ -24,5 +25,5 @@ namespace Pomp.Sample
         private static Config Load(string path)
         {
-            return JsonConvert.DeserializeObject<Config>(File.ReadAllText(path));
+            return JsonConvert.DeserializeObject<Config>(File.ReadAllText(path)) ?? new Config();
         }
     }
`;

const LONG_MARKDOWN = `### 요약

이 저장소는 **VS 확장(VSIX)** 과 **WebView2 채팅 UI**, 그리고 에이전트 프로세스 브리지로 구성됩니다.

- \`Pomp.Contracts\` — 프로토콜과 인터페이스
- \`Pomp.Core\` — VS 비의존 구현 (세션 컨트롤러, 툴 디스패치)
  - \`AgentProcessBridge\` — NDJSON 브리지
  - \`PermissionGate\` — 승인 게이트
- \`Pomp.WebUI\` — 이 채팅 화면

\`\`\`json
{ "type": "chat/send", "payload": { "clientMessageId": "c1", "text": "안녕", "includeEditorContext": true } }
\`\`\`

1. 먼저 \`ui/ready\` 를 보냅니다.
2. VS가 \`host/hello\` 로 응답합니다.
`;

const WORKSPACE_FILES: WorkspaceFile[] = [
  'src/Pomp.Sample/Program.cs', 'src/Pomp.Core/PompSession.cs', 'src/Pomp.Contracts/Ui/UiProtocol.cs',
  'src/Pomp.WebUI/src/App.tsx', 'src/Pomp.WebUI/src/components/Composer.tsx', 'docs/ui-protocol.md',
  'src/한글/설정.cs', 'docs/Design Notes.md',
  ...Array.from({ length: 40 }, (_, index) => `src/Pomp.Sample/Services/Service${index + 1}.cs`),
].map((path) => ({ path, fullPath: `C:\\repo\\Pomp\\${path.replaceAll('/', '\\')}` }));
const MENTION_FILES = [...WORKSPACE_FILES].sort((a, b) => {
  const left = a.path.toUpperCase(), right = b.path.toUpperCase();
  const leftName = left.slice(left.lastIndexOf('/') + 1), rightName = right.slice(right.lastIndexOf('/') + 1);
  return leftName < rightName ? -1 : leftName > rightName ? 1 : left < right ? -1 : left > right ? 1 : 0;
});

const REPLAY_FIXTURE: HostMessage[] = [
  { type: 'chat/turnStarted', payload: { promptId: 'replay-prompt', clientMessageId: 'replay-user', timestamp: 1767225600000, text: 'Program.cs를 확인해 줘', attachments: [{ path: WORKSPACE_FILES[0]!.fullPath }] } },
  { type: 'chat/toolStart', payload: { toolCallId: 'replay-tool', toolName: 'read_buffer', isHostTool: true, args: { path: 'src/Pomp.Sample/Program.cs' } } },
  { type: 'chat/toolEnd', payload: { toolCallId: 'replay-tool', toolName: 'read_buffer', isError: false, resultText: '파일 내용을 확인했습니다.', durationMs: 18 } },
  { type: 'chat/assistantStart', payload: { messageId: 'replay-assistant', timestamp: 1767225601050 } },
  { type: 'chat/assistantDelta', payload: { messageId: 'replay-assistant', kind: 'text', delta: '이 메시지는 저장된 이전 대화를 재생한 것입니다.' } },
  { type: 'chat/assistantEnd', payload: { messageId: 'replay-assistant', stopReason: 'stop', outputTokens: 24, generationDurationMs: 1500 } },
  { type: 'chat/turnEnd', payload: { promptId: 'replay-prompt', status: 'completed' } },
];

const REVIEWER_TRANSCRIPT_FIXTURE: HostMessage[] = [
  { type: 'chat/turnStarted', payload: { promptId: 'fixture-review-turn', text: 'Review CalculateTotal in OrderService.cs. Do not change any files.', timestamp: 1767225500000 } },
  { type: 'chat/toolStart', payload: { toolCallId: 'fixture-order-read', toolName: 'read', isHostTool: false, args: { path: 'OrderService.cs' } } },
  { type: 'chat/toolEnd', payload: { toolCallId: 'fixture-order-read', toolName: 'read', isError: false, resultText: 'if (subtotal > MemberThreshold)' } },
  { type: 'chat/assistantStart', payload: { messageId: 'fixture-review-answer', timestamp: 1767225505000 } },
  { type: 'chat/assistantDelta', payload: { messageId: 'fixture-review-answer', kind: 'text', delta: '### Conclusion\n\n- The member discount excludes an order at the exact threshold.' } },
  { type: 'chat/assistantEnd', payload: { messageId: 'fixture-review-answer', stopReason: 'stop' } },
  { type: 'chat/turnEnd', payload: { promptId: 'fixture-review-turn', status: 'completed' } },
];
const TEAM_MEMBER_RESULT = '### Review result\n\n- The legacy reader accepts the fallback.';
const TEAM_TRANSCRIPT_FIXTURE: HostMessage[] = [
  { type: 'chat/turnStarted', payload: { promptId: 'fixture-team-turn', text: 'Review the contract.' } },
  { type: 'chat/assistantStart', payload: { messageId: 'fixture-routing' } },
  { type: 'chat/assistantDelta', payload: { messageId: 'fixture-routing', kind: 'thinking', delta: 'Coordinator-only routing notes.' } },
  { type: 'chat/assistantEnd', payload: { messageId: 'fixture-routing', stopReason: 'toolUse' } },
  { type: 'chat/teamMessage', payload: { id: 'peer-1', teamId: 'feature-dev', from: 'Schema', fromRole: 'architect', to: 'TeamImplementer9abc0021N2', toRole: 'implementer', text: 'Check <contract>.\nKeep the fallback.', timestamp: 1767225602000 } },
  { type: 'chat/toolStart', payload: { toolCallId: 'fixture-read', toolName: 'read', isHostTool: false, args: { path: 'Contract.cs' } } },
  { type: 'chat/toolEnd', payload: { toolCallId: 'fixture-read', toolName: 'read', isError: false, resultText: 'Contract' } },
  { type: 'chat/teamMessage', payload: { id: 'peer-2', teamId: 'feature-dev', from: 'TeamImplementer9abc0021N2', fromRole: 'implementer', to: 'Audit', toRole: 'reviewer-strict', text: 'Can you review the fallback?' } },
  { type: 'chat/teamMessage', payload: { id: 'peer-3', teamId: 'feature-dev', from: 'Schema', fromRole: 'architect', to: 'TeamImplementer9abc0021N2', toRole: 'implementer', text: 'Check <contract>.\nKeep the fallback.' } },
  { type: 'chat/teamMessage', payload: { id: 'peer-4', teamId: 'feature-dev', from: 'Audit', fromRole: 'reviewer-strict', to: 'Schema', toRole: 'architect', text: 'The fallback is covered, TeamImplementer9abc0021N2.' } },
  { type: 'chat/teamMessage', payload: { id: 'audit-result', teamId: 'feature-dev', messageKind: 'result', from: 'Audit', fromRole: 'reviewer-strict', to: 'Main', text: TEAM_MEMBER_RESULT, timestamp: 1767225608000 } },
  { type: 'chat/assistantStart', payload: { messageId: 'fixture-coordinator', timestamp: 1767225610000 } },
  { type: 'chat/assistantDelta', payload: { messageId: 'fixture-coordinator', kind: 'text', delta: 'Coordinator-only conclusion.' } },
  { type: 'chat/assistantEnd', payload: { messageId: 'fixture-coordinator', stopReason: 'stop' } },
  { type: 'chat/turnEnd', payload: { promptId: 'fixture-team-turn', status: 'completed', benchmark: { durationMs: 10000, outputTokens: 51 } } },
];

const SETUP_STDERR = [
  'omp: No models available.',
  'Run `omp login` to sign in with a subscription, or set an API key environment variable (for example OPENAI_API_KEY).',
  ...Array.from({ length: 18 }, (_, index) => `    at Object.<anonymous> (C:\\Users\\dev\\AppData\\Local\\omp\\cli\\main.js:${100 + index}:13)`),
].join('\n');

const ACP_MODELS: SetupModel[] = [
  { provider: ACP_PROVIDER, id: 'gemini-pro', name: 'Gemini Pro', thinkingLevels: ['low', 'high'] },
  { provider: ACP_PROVIDER, id: 'gemini-flash', name: 'Gemini Flash', thinkingLevels: ['low', 'high'] },
  { provider: ACP_PROVIDER, id: 'claude-opus-5-5', name: 'Claude Opus 5.5', thinkingLevels: ['high'] },
];

const PROVIDER_NAMES: [string, string][] = [
  ['openai-codex', 'ChatGPT Plus/Pro (Codex Subscription)'],
  ['openai-codex-device', 'ChatGPT Plus/Pro (Codex, headless/device)'],
  ['anthropic', 'Anthropic (Claude Pro/Max)'],
  ['anthropic-long-lived', 'Anthropic (Claude Pro/Max, 1-year token)'],
  ['muse-code', 'Muse Code (Subscription)'],
  ['github-copilot', 'GitHub Copilot'],
  ['google-ai-ultra', 'Sign in with Google (AI Ultra)'],
  ['terminal-sso', 'Terminal SSO'],
  ['openai', 'OpenAI'],
  ['google', 'Google Gemini'],
  ['xai', 'xAI Grok'],
  ['groq', 'Groq'],
  ['cerebras', 'Cerebras'],
  ['openrouter', 'OpenRouter'],
  ['mistral', 'Mistral'],
  ['deepseek', 'DeepSeek'],
  ['zai', 'Z.AI'],
  ['zai-coding-plan', 'Z.AI (GLM Coding Plan · Sign in)'],
  ['kimi-code', 'Kimi Code'],
  ['minimax', 'MiniMax'],
  ['cursor', 'Cursor'],
  ['opencode', 'OpenCode Zen'],
  ['amazon-bedrock', 'Amazon Bedrock'],
  ['azure-openai', 'Azure OpenAI'],
  ['together', 'Together AI'],
  ['fireworks', 'Fireworks AI'],
  ['huggingface', 'Hugging Face'],
  ['nvidia', 'NVIDIA NIM'],
  ['ollama', 'Ollama (local)'],
  ['lm-studio', 'LM Studio (local)'],
  ['vllm', 'vLLM (local)'],
  ['perplexity', 'Perplexity'],
  ['cloudflare-ai-gateway', 'Cloudflare AI Gateway'],
  ['qwen-portal', 'Qwen Portal'],
];

/** The mock's entries omp signs in to with nothing but a pasted API key (the host tells them from sign-ins by the engine's rules). */
const API_KEY_ENTRIES = new Set(['google', 'xai', 'cerebras', 'deepseek', 'zai', 'together', 'fireworks', 'huggingface', 'nvidia', 'ollama', 'lm-studio', 'vllm', 'qwen-portal']);

const PROVIDERS: SetupProvider[] = [
  ...PROVIDER_NAMES.map(([id, name]) => ({ id, name, kind: API_KEY_ENTRIES.has(id) ? 'apiKey' as const : 'signIn' as const, authenticated: false, available: true })),
  ...Array.from({ length: 50 }, (_, index) => ({
    id: `extra-provider-${String(index + 1).padStart(2, '0')}`,
    name: `Extra provider ${String(index + 1).padStart(2, '0')}${index % 7 === 0 ? ' with a rather long display name that has to wrap in a narrow pane' : ''}`,
    kind: 'signIn' as const,
    authenticated: false,
    available: index !== 3,
  })),
];

/** Sign-in methods that store their credentials under another provider (omp 18.8 storeCredentialsAs). The host lists them but never reports them as authenticated. */
const STORED_UNDER: Readonly<Record<string, string>> = {
  'openai-codex-device': 'openai-codex', 'anthropic-long-lived': 'anthropic', 'zai-coding-plan': 'zai',
};

/** POMP's own key providers first, then every API-key entry of the engine, as the host lists them. */
const KEY_PROVIDERS = [
  { id: 'anthropic', label: 'Anthropic', envVar: 'ANTHROPIC_API_KEY' },
  { id: 'openai', label: 'OpenAI', envVar: 'OPENAI_API_KEY' },
  { id: 'openrouter', label: 'OpenRouter', envVar: 'OPENROUTER_API_KEY' },
  ...PROVIDER_NAMES.filter(([id]) => API_KEY_ENTRIES.has(id)).map(([id, name]) => ({ id, label: name, envVar: `${id.toUpperCase().replace(/[^A-Z0-9]/g, '_')}_API_KEY` })),
];

/** Every model the mock knows; the host lists only those of a provider that is signed in (or has a saved key). */
const MODEL_LIST: SetupModel[] = [
  { provider: 'openai-codex', id: 'gpt-6-sol', name: 'GPT-6.1 Sol' },
  { provider: 'openai-codex', id: 'gpt-6-luna', name: 'GPT-6 Luna' },
  { provider: 'openai-codex', id: 'gpt-6-astra', name: 'GPT-6 Astra' },
  { provider: 'anthropic', id: 'claude-opus-5-5', name: 'Claude Opus 5.5' },
  { provider: 'anthropic', id: 'claude-sonnet-5-5', name: 'Claude Sonnet 5.5' },
  { provider: 'anthropic', id: 'claude-haiku-4-5', name: 'Claude Haiku 4.5' },
  { provider: 'github-copilot', id: 'gpt-5', name: 'GPT-5' },
  { provider: 'github-copilot', id: 'claude-sonnet-4-5', name: 'Claude Sonnet 4.5' },
  { provider: 'github-copilot', id: 'gemini-2.5-pro', name: 'Gemini 2.5 Pro' },
  { provider: 'google-ai-ultra', id: 'gemini-3-pro', name: 'Gemini 3 Pro' },
  { provider: 'google-ai-ultra', id: 'gemini-3-flash', name: 'Gemini 3 Flash' },
  { provider: 'openai', id: 'gpt-6-luna' },
  { provider: 'openai', id: 'gpt-4.1-mini', name: 'GPT-4.1 mini' },
  { provider: 'ollama', id: 'llama3.2', name: 'Llama 3.2' },
  { provider: 'openrouter', id: 'meta/llama-4-maverick', name: 'Llama 4 Maverick' },
  { provider: 'openrouter', id: 'qwen/qwen3-coder-480b-a35b-instruct-extremely-long-model-identifier', name: 'Qwen3 Coder 480B A35B Instruct (a very long display name that must be cut off with an ellipsis)' },
  ...Array.from({ length: 24 }, (_, index) => ({ provider: 'openrouter', id: `vendor/model-${index + 1}`, name: `Vendor model ${index + 1}` })),
];

/** Models that do not reason offer no thinking level but "off"; every other model offers these. */
const THINKING_LEVELS = ['off', 'minimal', 'low', 'medium', 'high', 'xhigh'];
const modelLevels = (model: { provider: string; id: string }): string[] =>
  model.provider === ACP_PROVIDER ? ACP_MODELS.find(item => item.id === model.id)?.thinkingLevels ?? [] :
  model.id === 'gpt-4.1-mini' || model.id.startsWith('vendor/') ? ['off'] : model.id === 'claude-haiku-4-5' ? ['off', 'low', 'medium', 'high'] : THINKING_LEVELS;

const ENGINE_COMMANDS: CommandInfo[] = [
  { name: 'context', source: 'builtin', description: '컨텍스트 사용량 표시' },
  { name: 'effort', source: 'builtin', description: '추론 수준 설정', hint: '[level]' },
  { name: 'fast', source: 'builtin', description: '빠른 모드 전환', hint: '[on | off | status]', subcommands: [{ name: 'on' }, { name: 'off' }, { name: 'status' }] },
  { name: 'tools', source: 'builtin', description: '사용 가능한 도구 표시' },
  { name: 'mcp', source: 'builtin', description: 'MCP 서버 관리', hint: '<subcommand>', subcommands: [{ name: 'list' }, { name: 'add' }, { name: 'remove' }] },
  { name: 'export', source: 'builtin', description: '대화 내보내기' },
  { name: 'security', source: 'builtin', description: '프로젝트 보안 계획, 검사 및 상태', hint: 'plan | scan | status', subcommands: [
    { name: 'plan', description: '보안 검토 계획 만들기' },
    { name: 'scan', description: '현재 변경 내용 검사' },
    { name: 'status', description: '검사 결과와 진행 상태' },
  ] },
  { name: 'skill:review', source: 'skill', description: '코드 리뷰 스킬 실행', hint: '[검토할 파일 또는 변경 내용]' },
  { name: 'compact-notes', source: 'file', description: '최근 결정 사항을 작업 노트로 정리', hint: '[노트 제목]' },
  { name: 'pomp-doctor', source: 'extension', description: '환경·지침 진단 및 프롬프트 감사' },
  { name: 'git', source: 'extension', description: '저장소 읽기 전용 도우미', subcommands: [
    { name: 'status', description: '현재 변경 사항 요약' },
    { name: 'diff', description: '선택한 파일의 변경 비교' },
  ] },
  { name: 'explain', source: 'file', description: '선택한 코드 또는 파일 설명', hint: '[파일 경로]' },
  { name: 'tests', source: 'file', description: '테스트 계획과 결과 요약', hint: '[프로젝트]' },
  { name: 'prompt:release-notes', source: 'mcp_prompt', description: '릴리스 노트 프롬프트', hint: '[버전]' },
];

const MOCK_ROOT = 'C:\\repo\\Pomp';
const SESSION_TITLES_KO = [
  'Pomp 개발 세션', '빌드 오류를 확인하고 최소 수정으로 고쳐 주세요', '채팅 탭 접근성 검토',
  '이 솔루션의 프로젝트 구조를 설명해 줘', '모델 선택 UI 개선', '실패한 테스트 원인 확인',
  '세션 목록 검색과 빠른 전환 설계', '문서의 프로토콜 예제를 검토해 줘', 'WebView2 재연결 문제 조사',
  '변경 내용에서 잠재적인 null 참조를 찾아 줘', '한국어 UI 문구 정리', '터미널 작업 결과를 요약해 줘',
];
const SESSION_TITLES_EN = [
  'Pomp development', 'Check the build errors and fix them with the smallest change', 'Chat tab accessibility review',
  'Explain the project structure of this solution', 'Model picker improvements', 'Find why the test fails',
  'Conversation list search and quick switching', 'Review the protocol examples in the docs', 'WebView2 reconnect investigation',
  'Find possible null references in the changes', 'Tidy the UI wording', 'Summarize the terminal job results',
];

/** Named and unnamed sessions, all with first-message titles, newest first, in the page's language (`?locale=`). */
/** ?sessions=N lists N conversations (scale check of the paged list; there is no count limit). */
function buildSessions(): SessionEntry[] {
  const now = Date.now();
  const count = Math.max(1, Math.min(20000, Number(new URLSearchParams(window.location.search).get('sessions')) || 25));
  const titles = (new URLSearchParams(window.location.search).get('locale') ?? 'ko').startsWith('ko') ? SESSION_TITLES_KO : SESSION_TITLES_EN;
  return Array.from({ length: count }, (_, index) => {
    const title = titles[index % titles.length]!;
    const named = index === 0 || index % 3 === 2;
    const modifiedUtc = new Date(now - index * index * 35 * 60_000).toISOString();
    return {
      id: `mock-entry-${index + 1}`,
      sessionId: index === 0 ? 'mock-session' : `mock-session-${index + 1}`,
      title: index >= titles.length ? `${title} (${index + 1})` : title,
      ...(named ? { name: index >= titles.length ? `${title} (${index + 1})` : title } : {}),
      modifiedUtc,
      visitedUtc: new Date(now - index * index * 35 * 60_000 - index * 5 * 60_000).toISOString(),
      messageCount: index === 0 ? 86 : 4 + ((index * 7) % 31) * 2,
      current: index === 0,
    };
  });
}

const CHUNK_MS = 24;

// ---- Timeline helpers ------------------------------------------------------------------------------

class Aborted extends Error {}

type Mode = 'ok' | 'error' | 'slow';

function pick(): {
  scenario: Scenario;
  speed: number;
  until: number;
  theme: 'dark' | 'light';
  locale: string;
  autosend: boolean;
  newSession: 'completed' | 'failed' | 'cancelled';
  accounts: string[] | undefined;
  providers: Mode;
  models: Mode;
  usage: Mode;
  logout: Mode | 'env';
  commands: 'ok' | 'empty';
  sessions: Mode | 'empty';
  preview: Mode;
  rename: Mode;
  compact: Mode;
  switchSession: Mode;
  messages: Mode;
  engine: 'bundled' | 'settings' | 'installed' | 'none';
} {
  const q = new URLSearchParams(window.location.search);
  const requested = q.get('scenario') as Scenario | null;
  const speed = Number(q.get('speed'));
  const until = q.get('until');
  const newSession = q.get('newsession');
  const accounts = q.get('accounts');
  const mode = (name: string): Mode => (q.get(name) === 'error' ? 'error' : q.get(name) === 'slow' ? 'slow' : 'ok');
  return {
    scenario: requested && SCENARIOS.includes(requested) ? requested : 'idle',
    speed: speed > 0 ? speed : 1,
    until: until !== null && Number.isFinite(Number(until)) ? Number(until) : Infinity,
    theme: q.get('theme') === 'light' ? 'light' : 'dark',
    locale: q.get('locale') === 'en' ? 'en-US' : q.get('locale') ?? 'ko-KR',
    autosend: q.get('autosend') !== '0',
    newSession: newSession === 'failed' || newSession === 'cancelled' ? newSession : 'completed',
    accounts: accounts === null ? undefined : accounts.split(',').map((id) => id.trim()).filter((id) => id && id !== 'none'),
    providers: mode('providers'),
    models: mode('models'),
    usage: mode('usage'),
    logout: q.get('logout') === 'env' ? 'env' : mode('logout'),
    commands: q.get('commands') === 'empty' ? 'empty' : 'ok',
    sessions: q.get('sessions') === 'empty' ? 'empty' : mode('sessions'),
    preview: mode('preview'),
    rename: mode('rename'),
    compact: mode('compact'),
    switchSession: mode('switch'),
    messages: mode('messages'),
    engine: (['settings', 'installed', 'none'] as const).find((value) => value === q.get('engine')) ?? 'bundled',
  };
}

/** Deterministic pseudo-random chunking so streamed text looks like tokens and screenshots are reproducible. */
function chunks(text: string, seed = 11): string[] {
  const out: string[] = [];
  let state = seed;
  for (let i = 0; i < text.length; ) {
    state = (state * 1103515245 + 12345) & 0x7fffffff;
    const size = 3 + (state % 7);
    out.push(text.slice(i, i + size));
    i += size;
  }
  return out;
}

export function installMockHost(): void {
  const opts = pick();
  const listeners = new Set<Listener>();
  const backlog: unknown[] = [];
  let ready = false;

  // ---- Virtual clock: `until` freezes the timeline by never resolving sleeps past that point ----
  let virtualNow = 0;
  const wait = (ms: number): Promise<void> => {
    virtualNow += ms;
    if (virtualNow > opts.until) return new Promise<void>(() => {});
    // Accelerated streams should not pay a clamped browser timer for every sub-millisecond delta.
    const delay = ms / opts.speed;
    return delay < 1 ? Promise.resolve() : new Promise((resolve) => window.setTimeout(resolve, delay));
  };

  // ---- Host -> UI ----
  const deliver = (data: unknown): void => {
    window.setTimeout(() => listeners.forEach((listener) => listener({ data })), 0);
  };
  let stoppedTurn: { sessionId: string; promptId: string } | undefined;
  const post = <K extends HostMessageType>(type: K, payload: HostToUi[K]): void => {
    if (type === 'chat/turnStarted') stoppedTurn = undefined;
    if (type === 'chat/turnEnd') {
      const end = payload as HostToUi['chat/turnEnd'];
      stoppedTurn = end.status === 'aborted' ? { sessionId, promptId: end.promptId } : undefined;
    }
    const message = { type, payload };
    if (ready) deliver(message);
    else backlog.push(message);
  };
  // Work tab data (?work=1 | active); session/info is reposted when the plan changes.
  const work = createMockWork(post, MOCK_ROOT, () => sessionId, () => postSession(streaming), () => conversations.tabs.sessions());

  // ---- Accounts that are signed in and the models they offer (shared by the session and the setup scripts below) ----
  const authenticated = new Set<string>(opts.accounts ?? (opts.scenario === 'setup' ? [] : ['openai-codex', 'anthropic']));
  let nextCredentialId = 1;
  const storedAccounts = new Map<string, SetupProviderAccount[]>();
  const seedAccount = (providerId: string, label: string): void => {
    if (providerId === ACP_PROVIDER) return;
    const list = storedAccounts.get(providerId) ?? [];
    list.push({ credentialId: nextCredentialId++, label, type: 'oauth', active: list.length === 0 });
    storedAccounts.set(providerId, list);
  };
  for (const id of authenticated) {
    if (id === 'openai-codex') seedAccount(id, 'dev.user@example.com');
    else if (id === 'anthropic') seedAccount(id, 'dev.user@anthropic-example.com');
    else if (id !== ACP_PROVIDER) seedAccount(id, `user@${id}.example.com`);
  }
  let keys: SetupSavedKey[] = [];
  let nextKeyId = 1;
  // ?localServers=N seeds N saved local model servers.
  let localServers: SetupLocalServer[] = Array.from({ length: Math.max(0, Math.min(1000, Number(new URLSearchParams(window.location.search).get('localServers')) || 0)) },
    (_, index) => ({ id: `local-box-${index + 1}`, name: `Box ${index + 1}`, address: `http://10.0.0.${(index % 250) + 1}:8000/v1`, api: LOCAL_SERVER_APIS[index % 5 === 4 ? 2 : 0], hasKey: index % 2 === 0, savedUtc: new Date(Date.UTC(2026, 9, 1)).toISOString() }));
  const availableModels = (): SetupModel[] => {
    const catalog = MODEL_LIST.filter(item => authenticated.has(item.provider) || keys.some(key => key.provider === item.provider));
    // A seeded server included in ?accounts=... offers a model independently of the cloud providers.
    for (const server of localServers) if (authenticated.has(server.id)) catalog.push({ provider: server.id, id: 'llama3.2', name: 'Llama 3.2' });
    return catalog;
  };
  const chatModels = (): SetupModel[] => {
    if (isAcp()) return ACP_MODELS;
    const catalog = availableModels();
    if (authenticated.has(ACP_PROVIDER)) catalog.push(...ACP_MODELS);
    return catalog;
  };

  // ---- Model sharing (?modelShare=0 hides it, like a host that does not offer it) ----
  const shareOffered = new URLSearchParams(window.location.search).get('modelShare') !== '0';
  let modelShare: SetupModelShare = {
    state: 'off', error: null, address: '192.168.0.71', port: 47611,
    addresses: [{ address: '192.168.0.71', name: 'Ethernet' }, { address: '10.20.0.5', name: 'Wi-Fi' }, { address: '127.0.0.1', name: 'Loopback Pseudo-Interface 1' }],
    models: null, code: null, clients: [],
  };
  let shareTimer: number | undefined;
  const BASE32 = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
  /** A grouped 24-character code (the mock's secret and pin are both random) valid for 10 minutes. */
  const newShareCode = (): SetupModelShare['code'] => {
    const bytes = crypto.getRandomValues(new Uint8Array(24));
    const text = Array.from(bytes, (byte) => BASE32[byte % 32]).join('');
    return { code: text.match(/.{4}/g)!.join('-'), expiresUtc: new Date(Date.now() + 10 * 60_000).toISOString() };
  };
  /** Starts sharing: "starting", then "on" with 55 models and (no client yet) a code; `done` answers the command that asked. */
  const startSharing = (done: () => void): void => {
    window.clearTimeout(shareTimer);
    modelShare = { ...modelShare, state: 'starting', error: null, models: null, code: null };
    postSetup();
    shareTimer = later(1_500, () => {
      modelShare = { ...modelShare, state: 'on', models: 55, code: modelShare.clients.length === 0 ? newShareCode() : null };
      done();
    });
  };

  // ---- Session header, history and context usage ----
  let sessions = buildSessions();
  let currentEntry = sessions[0]!;
  let sessionId = currentEntry.sessionId!;
  let sessionName = currentEntry.name;
  let tokens = 12_840;
  let streaming = false;
  const mockPresets: ToolPreset[] = [];
  let presetRevision = 0;
  const mockTools = createMockToolsHandler(message => post(message.type, message.payload as never), {
    root: MOCK_ROOT, sessionId, busy: () => streaming, knowledgeMatches: (target): boolean => knowledge.matches(target),
    preset: (command, known): string | undefined => {
      const { name } = command;
      if (!name) return 'Unknown preset.';
      const key = name.toLowerCase();
      const index = mockPresets.findIndex(item => item.name.toLowerCase() === key); const stored = mockPresets[index];
      if (stored && !command.expectedHash) return opts.locale.startsWith('ko') ? '같은 이름의 프리셋이 이미 있어요.' : 'A preset with this name already exists.';
      if (stored?.hash !== command.expectedHash || (!stored && command.action === 'deletePreset')) return 'The preset changed. Review it again.';
      if (command.action === 'deletePreset') {
        mockPresets.splice(index, 1);
        for (const role of mockRoles) if (role.toolsPreset?.toLowerCase() === key) role.toolsPreset = undefined;
      } else {
        const kept = stored?.tools.filter(tool => !known.includes(tool)) ?? [];
        mockPresets.splice(stored ? index : mockPresets.length, stored ? 1 : 0, { name, tools: [...command.active ?? [], ...kept].sort(), hash: `preset-${++presetRevision}` });
      }
      postAgents();
      return undefined;
    },
  });
  const untitled = (partner: { id?: string }) => partner.id || (opts.locale.startsWith('ko') ? '새 대화' : 'New conversation');
  const bgIdleMs = Math.max(0, Number(new URLSearchParams(window.location.search).get('bgIdleMs') ?? '60000') || 0);
  const maxBgSessions = Math.max(1, Math.min(20, Number(new URLSearchParams(window.location.search).get('maxBg') ?? '5') || 5));
  const bgSessions = new Map<string, { partner: ConversationPartner; title?: string; isLive: boolean; completedUnseen: boolean; manuallyStopped?: boolean; idleSince?: number; idleTimer?: number }>();
  const clearBgTimer = (id: string) => {
    const item = bgSessions.get(id);
    if (item?.idleTimer !== undefined) { window.clearTimeout(item.idleTimer); item.idleTimer = undefined; }
  };
  const scheduleBgReap = (id: string) => {
    const item = bgSessions.get(id);
    if (!item || !item.isLive) return;
    clearBgTimer(id);
    item.idleSince = Date.now();
    item.idleTimer = window.setTimeout(() => {
      const latest = bgSessions.get(id);
      if (!latest || runs.has(id) || id === sessionId) return;
      latest.idleTimer = undefined;
      latest.isLive = false;
      if (!latest.completedUnseen) bgSessions.delete(id);
      conversations.tabs.publish();
    }, bgIdleMs);
  };
  const ensureBgCapacity = (swappingId?: string): string | undefined => {
    const liveEntries = [...bgSessions.entries()].filter(([id, item]) => item.isLive && id !== swappingId);
    if (liveEntries.length < maxBgSessions) return undefined;
    const idleEntries = liveEntries
      .filter(([id]) => !runs.has(id) && !work.isPlanRunning(id))
      .sort((a, b) => (a[1].idleSince ?? 0) - (b[1].idleSince ?? 0));
    const needed = liveEntries.length - maxBgSessions + 1;
    if (idleEntries.length < needed) {
      return opts.locale.startsWith('ko')
        ? `동시 백그라운드 세션 상한(${maxBgSessions}개)에 도달했어요. 진행 중인 백그라운드 대화가 끝나거나 중단한 뒤 다시 시도해 주세요.`
        : `Background session limit (${maxBgSessions}) reached. Wait for or stop an active background conversation before starting another.`;
    }
    for (let i = 0; i < needed; i++) {
      const [evictId, evict] = idleEntries[i]!;
      clearBgTimer(evictId);
      evict.isLive = false;
      if (!evict.completedUnseen) bgSessions.delete(evictId);
    }
    return undefined;
  };
  const demoteCurrentToBg = (prevId: string, partner: ConversationPartner, title?: string) => {
    const active = runs.has(prevId) || work.isPlanRunning(prevId);
    bgSessions.set(prevId, { partner, title, isLive: true, completedUnseen: false });
    if (!active) scheduleBgReap(prevId);
  };
  const takeFromBg = (id: string) => {
    clearBgTimer(id);
    bgSessions.delete(id);
  };
  const snapshotBackground = (): BackgroundSession[] => {
    const openSet = new Set(conversations?.tabs.openIds() ?? []);
    const list: BackgroundSession[] = [];
    for (const [id, item] of bgSessions) {
      if (id === sessionId || openSet.has(id)) continue;
      const run = runs.get(id);
      const isRunning = !!run || work.isPlanRunning(id);
      const waiting = !!run?.waiting.size;
      const entry = sessions.find(s => s.sessionId === id);
      list.push({
        sessionId: id,
        partner: item.partner,
        title: entry?.name || entry?.title || item.title,
        isRunning,
        waiting,
        completedUnseen: item.completedUnseen && !isRunning && !waiting,
        isLive: item.isLive,
      });
    }
    return list;
  };

  const conversations = createMockConversations(post, {
    root: MOCK_ROOT, sessionId: () => sessionId, busy: () => streaming,
    // Like the host: a plan carries only the engine's session name, so an unnamed conversation's plan is "새 대화" (or its partner's id).
    plan: (id, partner) => ({
      sessionId: id, partner, title: (id === sessionId ? sessionName : sessions.find(entry => entry.sessionId === id)?.name) || untitled(partner),
      ready: bridgeRunning, isStreaming: runs.has(id) || work.isPlanRunning(id), hasPendingAsyncWork: false, ...work.sessionInfo(id),
    }),
    tabTitle: (id, partner) => sessions.find(entry => entry.sessionId === id)?.title ?? untitled(partner),
    background: snapshotBackground,
    start: input => startTurn(input, opts.scenario, true), steer: input => steerTurn(input),
    // A tab mapped to a messenger (its badge). Off under browser automation unless asked for (?remoteTab=1): scripted checks count the tabs.
    messengerTab: new URLSearchParams(window.location.search).get('remoteTab') === '1' || (!navigator.webdriver && new URLSearchParams(window.location.search).get('remoteTab') !== '0'),
  });
  const remote = createMockRemote(post, { root: MOCK_ROOT, window: 'Pomp' });
  for (const entry of sessions) {
    entry.partner = entry.id === currentEntry.id ? { kind: 'agent', id: 'pomp' } : entry.messageCount! % 3 === 0 ? { kind: 'team', id: 'feature-dev' } : { kind: 'agent', id: 'architect' };
    if (entry.sessionId) conversations.tabs.seed(entry.sessionId, entry.partner);
  }
  let sessionChanging = false;
  const transcripts = new Map<string, SessionHistoryMessage[]>();
  const originalInputs = new WeakMap<SessionHistoryMessage, UiToHost['chat/send']>();
  const messageTargets = new Map<string, { target: HostToUi['chat/messageTarget']; message: SessionHistoryMessage }>();
  const forgetTargets = (id: string | undefined) => {
    for (const [bubbleId, { target }] of messageTargets) if (target.sessionId === id) messageTargets.delete(bubbleId);
  };
  const targetMessage = (message: SessionHistoryMessage, index: number, bubbleId: string, promptId: string, entry = currentEntry) => {
    const messages = transcripts.get(entry.id) ?? [];
    let userIndex = index;
    while (userIndex >= 0 && messages[userIndex]?.role !== 'user') userIndex--;
    const target = {
      sessionId: entry.sessionId!,
      role: message.role,
      bubbleId,
      promptId,
      entryId: `${entry.id}:${index}`,
      ...(userIndex >= 0 ? { retryEntryId: `${entry.id}:${userIndex}` } : {}),
      canRetry: true,
    };
    messageTargets.set(bubbleId, { target, message });
    return target;
  };
  const recordMessage = (message: SessionHistoryMessage, bubbleId: string, promptId: string, run?: Run) => {
    const entry = run?.entry ?? currentEntry;
    const messages = transcripts.get(entry.id)!;
    const index = messages.push(message) - 1;
    entry.messageCount = messages.length;
    if (!index && !entry.name) entry.title = message.text.slice(0, 120);
    const target = targetMessage(message, index, bubbleId, promptId, entry);
    if (run) run.post('chat/messageTarget', target); else post('chat/messageTarget', target);
  };
  const contextTokens = new Map<string, number>([[sessionId, tokens]]);
  for (const entry of sessions) {
    const count = entry.messageCount ?? 0;
    transcripts.set(entry.id, Array.from({ length: count }, (_, index): SessionHistoryMessage => ({
      role: index % 2 === 0 ? 'user' : 'assistant',
      text: index === 0 ? entry.title : index % 2 === 0
        ? `${entry.title}\n후속 질문 ${Math.floor(index / 2) + 1}: 관련 파일과 다음 확인 항목을 알려 주세요.`
        : `확인한 내용을 정리했습니다 (${Math.floor(index / 2) + 1}). 최소 변경으로 문제를 해결하고 빌드 결과를 검토했습니다.`,
      ...(index === 39 ? { truncated: true } : {}),
    })));
  }
  const initialModel = availableModels().find((item) => item.id === 'claude-sonnet-5-5') ?? availableModels()[0] ?? MODEL_LIST[4]!;
  let model: NonNullable<SessionInfoPayload['model']> = { provider: initialModel.provider, id: initialModel.id, name: initialModel.name };
  let thinkingLevel = 'high';
  const isAcp = () => sessionId.startsWith('acp:');
  const selections = new Map<string, { model: typeof model; thinkingLevel: string }>();
  const modes = new Map<string, SessionMode>();
  const normalMode: SessionMode = { mode: 'normal', ultraAvailable: true, ultraManaged: true, persistentAvailable: true, persistentManaged: true, maxMinutes: 30, tokenLimit: 100000, confirm: true };
  const restoreAfterTurn = new WeakMap<SessionMode, SessionMode>();
  const finishMode = (id: string, status: string) => {
    const mode = modes.get(id);
    if (mode?.phase !== 'running') return;
    const previous = restoreAfterTurn.get(mode);
    if (previous) modes.set(id, previous);
    else mode.phase = status === 'aborted' ? 'cancelled' : status === 'error' ? 'error' : 'completed';
  };
  let nativeSelection = { model, thinkingLevel };
  const selectSession = (id: string, chosen?: SetupModel) => {
    selections.set(sessionId, { model, thinkingLevel });
    if (model.provider !== ACP_PROVIDER) nativeSelection = { model, thinkingLevel };
    sessionId = id;
    ({ model, thinkingLevel } = chosen ? { model: chosen, thinkingLevel: 'high' } : selections.get(id) ?? nativeSelection);
    if (thinkingLevels) thinkingLevels = modelLevels(model);
    postCommands();
    postSetup();
  };
  const sessionInfo = (isStreaming: boolean): SessionInfoPayload => ({
    model,
    thinkingLevel,
    mode: { ...(modes.get(sessionId) ?? normalMode) },
    sessionId,
    ...(sessionName ? { sessionName } : {}),
    contextUsage: mockUsage(),
    isStreaming: isStreaming || work.isPlanRunning(sessionId),
    hasPendingAsyncWork: false,
    workingDirectory: MOCK_ROOT,
    ...work.sessionInfo(),
  });
  /** Fixed parts first, the conversation takes the rest. ACP includes its prompt even in a new chat. */
  const mockUsage = (): ContextUsage => {
    const acp = model.provider === ACP_PROVIDER;
    const contextWindow = acp ? 256_000 : 200_000;
    const autoCompactBuffer = acp ? 0 : 40_800;
    const fixed = 2_471 + 3_410 + 115 + 72;
    const messages = Math.max(0, tokens - fixed);
    const selected = acp ? knowledge.selectedTokens() : 0;
    const used = acp ? fixed + messages + selected : tokens;
    return {
      tokens: used, contextWindow, percent: (used / contextWindow) * 100, estimated: acp,
      breakdown: {
        systemPrompt: 2_471, systemTools: 3_410, hostTools: 1_600, mcpTools: 420, systemContext: 115 + selected, skills: 72,
        messages, messagesEstimated: acp, autoCompactBuffer, free: Math.max(0, contextWindow - used - autoCompactBuffer),
        contextWindow, measuredAt: new Date().toISOString(),
      },
    };
  };
  const postSession = (isStreaming: boolean): void => {
    streaming = isStreaming;
    contextTokens.set(sessionId, tokens);
    post('session/info', sessionInfo(isStreaming));
    advisors.snapshot();
    conversations.tabs.publish();
  };
  const historyState = (requestId?: string, error?: string): SessionHistoryState => ({
    ...(requestId ? { requestId } : {}),
    ...(error ? { error } : {}),
    root: MOCK_ROOT,
    current: { sessionId, ...(sessionName ? { name: sessionName } : {}) },
    entries: opts.sessions === 'empty' ? [] : sessions.filter(entry => !!entry.sessionId?.startsWith('acp:') === isAcp()).map((entry) => ({ ...entry, current: entry.id === currentEntry.id })),
  });
  const postHistory = (requestId?: string, error?: string): void => post('session/historyState', historyState(requestId, error));
  const touchSession = (): void => {
    currentEntry.modifiedUtc = new Date().toISOString();
    sessions = [currentEntry, ...sessions.filter((entry) => entry.id !== currentEntry.id)];
  };

  // ---- Pending questions (answered by the UI) ----
  const permissionWaiters = new Map<string, (answer: { decision: string; note?: string }) => void>();
  const dialogWaiters = new Map<string, (answer: UiToHost['dialog/respond']) => void>();
  let counter = 0;
  const nextId = (prefix: string): string => `${prefix}-${++counter}`;

  interface Run {
    entry: SessionEntry;
    frames: HostMessage[];
    post: typeof post;
    waiting: Set<string>;
    aborted: boolean;
    promptId: string;
    cancels: Set<() => void>;
    answer?: SessionHistoryMessage;
  }
  const runs = new Map<string, Run>();
  let current: Run | null = null;

  /** Stops a run: pending sleeps and questions reject, which unwinds the turn script. */
  const abortRun = (run: Run | null): void => {
    if (!run || run.aborted) return;
    run.aborted = true;
    const cancels = [...run.cancels];
    run.cancels.clear();
    cancels.forEach((cancel) => cancel());
    finishMode(run.entry.sessionId!, 'aborted');
  };

  // A sleep that rejects when the run is aborted (Stop / bridge crash).
  const runWait = (run: Run, ms: number): Promise<void> => {
    if (run.aborted) return Promise.reject(new Aborted());
    return new Promise<void>((resolve, reject) => {
      const cancel = (): void => reject(new Aborted());
      run.cancels.add(cancel);
      void wait(ms).then(() => {
        run.cancels.delete(cancel);
        if (run.aborted) reject(new Aborted());
        else resolve();
      });
    });
  };

  const askPermission = (run: Run, request: PermissionRequestPayload): Promise<{ decision: string; note?: string }> =>
    new Promise((resolve, reject) => {
      run.waiting.add(request.requestId); conversations.tabs.mark(run.entry.sessionId!, 'waiting');
      run.post('permission/request', request);
      const finish = (answer: { decision: string; note?: string }): void => {
        permissionWaiters.delete(request.requestId);
        run.waiting.delete(request.requestId); conversations.tabs.mark(run.entry.sessionId!, run.waiting.size ? 'waiting' : undefined);
        run.cancels.delete(cancel);
        resolve(answer);
      };
      const cancel = (): void => {
        permissionWaiters.delete(request.requestId);
        run.post('permission/dismiss', { requestId: request.requestId, reason: 'cancelled' });
        reject(new Aborted());
      };
      permissionWaiters.set(request.requestId, finish);
      run.cancels.add(cancel);
      // Host-side timeout: resolve as a denial and tell the UI to close the dialog.
      if (request.timeoutMs && virtualNow + request.timeoutMs <= opts.until) {
        window.setTimeout(() => {
          if (!permissionWaiters.has(request.requestId)) return;
          run.post('permission/dismiss', { requestId: request.requestId, reason: 'timeout' });
          finish({ decision: 'deny', note: 'timeout' });
        }, request.timeoutMs / opts.speed);
      }
    });

  const askDialog = (run: Run, request: HostToUi['dialog/request']): Promise<UiToHost['dialog/respond']> =>
    new Promise((resolve, reject) => {
      run.waiting.add(request.requestId); conversations.tabs.mark(run.entry.sessionId!, 'waiting');
      run.post('dialog/request', request);
      const finish = (answer: UiToHost['dialog/respond']): void => {
        dialogWaiters.delete(request.requestId);
        run.waiting.delete(request.requestId); conversations.tabs.mark(run.entry.sessionId!, run.waiting.size ? 'waiting' : undefined);
        run.cancels.delete(cancel);
        resolve(answer);
      };
      const cancel = (): void => {
        dialogWaiters.delete(request.requestId);
        run.post('dialog/dismiss', { requestId: request.requestId, reason: 'cancelled' });
        reject(new Aborted());
      };
      dialogWaiters.set(request.requestId, finish);
      run.cancels.add(cancel);
    });

  // ---- Turn building blocks ----
  const streamText = async (run: Run, messageId: string, kind: 'text' | 'thinking', text: string): Promise<void> => {
    for (const delta of chunks(text, kind === 'text' ? 11 : 5)) {
      if (run.aborted) throw new Aborted();
      if (kind === 'text' && run.answer) run.answer.text += delta;
      run.post('chat/assistantDelta', { messageId, kind, delta });
      await runWait(run, CHUNK_MS);
    }
  };

  /** A tool call with live progress, ending after `steps` progress updates. */
  const runTool = async (
    run: Run,
    tool: { id: string; name: string; args?: Record<string, unknown>; host: boolean },
    progress: string[],
    result: { text: string; isError?: boolean; durationMs: number },
  ): Promise<void> => {
    const post = run.post;
    post('chat/toolStart', { toolCallId: tool.id, toolName: tool.name, args: tool.args, isHostTool: tool.host });
    for (const text of progress) {
      await runWait(run, 450);
      post('chat/toolUpdate', { toolCallId: tool.id, text });
    }
    await runWait(run, 450);
    post('chat/toolEnd', {
      toolCallId: tool.id,
      toolName: tool.name,
      isError: result.isError === true,
      resultText: result.text,
      durationMs: result.durationMs,
    });
  };

  /** The turn's Ultra workers. They take turns on one timer of the run, so stopping it ends them all at once. */
  const runUltraWorkers = async (run: Run, mode: SessionMode): Promise<void> => {
    const rows = mode.ultraWorkers?.length ? mode.ultraWorkers : [{ worker: mode.ultraWorker }];
    const mainTokens = mode.tokens ?? 0;
    const workers = ULTRA_TASKS.slice(0, rows.length).map((task, workerIndex) => {
      const ids = { sessionId: run.entry.sessionId!, promptId: run.promptId, taskId: nextId('ultra-task'), workerIndex };
      const label = rows[workerIndex]!.worker?.replace(/^(agent|model):/, '') ?? `${model.provider}/${model.id}`;
      const usage = { tokens: 0 };
      const update = (kind: HostToUi['ultra/workerUpdate']['kind'], extra: Partial<HostToUi['ultra/workerUpdate']>): void =>
        run.post('ultra/workerUpdate', { ...ids, kind, ...extra });
      const end = (status: 'completed' | 'cancelled', text: string): void =>
        update('end', { workerLabel: label, status, text, progressText: text.replace(/\s+/g, ' ').slice(0, 160), tokens: usage.tokens || undefined, timestamp: Date.now() });
      function* stream(messageId: string, deltaKind: 'text' | 'thinking', text: string): Generator<undefined, void> {
        let shown = '';
        for (const delta of chunks(text, 7 + workerIndex)) {
          shown += delta;
          usage.tokens += delta.length;
          run.post('ultra/workerDelta', { ...ids, messageId, deltaKind, delta, tokens: usage.tokens,
            progressText: shown.trimEnd().split('\n').at(-1)!.slice(0, 140) || undefined });
          yield;
        }
      }
      function* script(): Generator<undefined, void> {
        update('start', { workerLabel: label, status: 'running', assignment: task.assignment, progressText: task.assignment.replace(/\s+/g, ' ').slice(0, 160), timestamp: Date.now() });
        yield;
        yield* stream(nextId('ultra-msg'), 'thinking', task.thinking);
        const { tool } = task;
        const toolCallId = nextId('ultra-tool');
        update('toolStart', { toolCallId, toolName: tool.name, toolArgs: JSON.stringify(tool.args), progressText: tool.progress });
        for (let ms = 0; ms < 450; ms += CHUNK_MS) yield;
        usage.tokens += tool.tokens;
        update('toolEnd', { toolCallId, toolName: tool.name, text: tool.output, isError: false, tokens: usage.tokens });
        yield* stream(nextId('ultra-msg'), 'text', task.answer);
        end('completed', task.answer);
      }
      return { usage, end, steps: script() };
    });
    const active = new Set(workers);
    const cancel = (): void => active.forEach((worker) => worker.end('cancelled', '작업을 취소했습니다.'));
    run.cancels.add(cancel);
    for (let round = 1; active.size; round++) {
      const before = active.size;
      for (const worker of active) if (worker.steps.next().done) active.delete(worker);
      mode.tokens = mainTokens + workers.reduce((sum, worker) => sum + worker.usage.tokens, 0);
      // Like the host, the live count moves about twice a second. A conversation in the background keeps it for its return.
      if (run.entry === currentEntry && (active.size < before || round % 20 === 0)) post('session/info', sessionInfo(true));
      await runWait(run, CHUNK_MS);
    }
    run.cancels.delete(cancel);
  };

  const bashApproval = (): PermissionRequestPayload => ({
    requestId: nextId('perm'),
    source: 'ompApproval',
    kind: 'processExec',
    toolName: 'bash',
    title: '셸 명령 실행',
    message: 'Allow tool: bash\ndotnet build src/Pomp.Sample -c Release --no-restore',
    target: 'C:\\repo\\Pomp\\src\\Pomp.Sample',
    timeoutMs: 60_000,
  });

  const editApproval = (): PermissionRequestPayload => ({
    requestId: nextId('perm'),
    source: 'hostTool',
    kind: 'fileWrite',
    toolName: 'edit_buffer_hashline',
    title: '파일 수정',
    message: 'Program.cs 의 저장되지 않은 버퍼 1곳을 수정합니다.',
    target: 'src/Pomp.Sample/Program.cs',
    diff: DIFF,
    timeoutMs: 120_000,
  });

  const approved = (answer: { decision: string }): boolean => answer.decision !== 'deny';

  // ---- Turn scripts ----
  const runTurn = async (run: Run, kind: Scenario, input: UiToHost['chat/send']): Promise<void> => {
    const post = run.post;
    const finish = (status: string) => {
      const finishedId = run.entry.sessionId!;
      runs.delete(finishedId);
      finishMode(finishedId, status);
      if (run.entry === currentEntry) { postSession(false); conversations.finish(run.promptId, status); }
      else {
        const bg = bgSessions.get(finishedId);
        if (bg) {
          if (!bg.manuallyStopped) bg.completedUnseen = true;
          scheduleBgReap(finishedId);
        }
        conversations.record(run.promptId, status); conversations.tabs.publish();
      }
    };
    const promptId = run.promptId;
    if (input.text.startsWith('/')) {
      // omp command_output is bridged as a notice; no fake model inference or tools are needed.
      post('chat/turnStarted', { promptId, clientMessageId: input.clientMessageId, text: input.text, team: input.team, agent: input.agent, agentInstance: input.agentInstance, main: !input.team && !input.agent && !input.agentInstance ? true : undefined });
      postSession(true);
      await runWait(run, 180);
      const command = input.text.slice(1).split(/\s+/, 1)[0] ?? '';
      const known = ENGINE_COMMANDS.some((item) => item.name === command);
      post('chat/notice', {
        level: known ? 'info' : 'warning',
        message: known
          ? `command_output (mock): ${input.text.slice(0, 2000)}\n명령을 실행했습니다. 실제 확장·스킬·프롬프트 실행은 Visual Studio에서 처리합니다.`
          : `command_output (mock): 알 수 없는 명령 /${command.slice(0, 128)}. /help에서 사용 가능한 명령을 확인하세요.`,
      });
      post('chat/turnEnd', { promptId, status: 'completed' });
      finish('completed');
      return;
    }
    const mode = modes.get(sessionId);
    if (mode?.mode === 'persistent') {
      mode.phase = 'running';
      mode.startedAt = Date.now();
      mode.deadline = mode.startedAt + (mode.durationMinutes ?? mode.maxMinutes) * 60000;
    }
    const ultra = mode?.mode === 'ultra' ? mode : undefined;
    if (ultra) Object.assign(ultra, { phase: 'running', startedAt: Date.now(), tokens: 1_900 });
    tokens += 1_900;
    post('chat/turnStarted', { promptId, clientMessageId: input.clientMessageId, text: input.text, attachments: input.attachments, requestFiles: input.requestFiles, editorContext: input.includeEditorContext ? { path: 'src/Pomp.Sample/Program.cs', startLine: 20, endLine: 45, caretLine: 22 } : undefined, team: input.team, agent: input.agent, agentInstance: input.agentInstance, main: !input.team && !input.agent && !input.agentInstance ? true : undefined });
    const targetKind = input.team ? 'team' : input.agent ? 'agent' : undefined;
    const brief = targetKind ? `<!-- pomp-${targetKind}:${input.team ?? input.agent} -->\nMock target: ${input.team ?? input.agent}\n<!-- /pomp-${targetKind} -->\n\n` : '';
    const user = { role: 'user' as const, text: brief + input.text, requestFiles: input.requestFiles };
    originalInputs.set(user, input);
    recordMessage(user, promptId, promptId, run);
    const startAnswer = (): string => {
      const id = nextId('msg');
      run.answer = { role: 'assistant', text: '' };
      post('chat/assistantStart', { messageId: id, timestamp: Date.now() });
      recordMessage(run.answer, id, promptId, run);
      return id;
    };
    postSession(true);
    postBackground();
    await runWait(run, 300);

    // 1) thinking + a short lead-in
    const lead = startAnswer();
    await streamText(run, lead, 'thinking', THINKING);
    await streamText(run, lead, 'text', '먼저 현재 빌드 오류 목록을 확인해 보겠습니다.');
    post('chat/assistantEnd', { messageId: lead, stopReason: 'toolUse' });
    if (ultra) await runUltraWorkers(run, ultra);

    if (kind === 'error') {
      await runWait(run, 400);
      const partial = startAnswer();
      await streamText(run, partial, 'text', '오류 목록을 분석하는 중에');
      post('chat/assistantEnd', { messageId: partial, stopReason: 'error', errorMessage: 'HTTP 529: overloaded_error' });
      post('chat/turnEnd', {
        promptId,
        status: 'error',
        error: {
          code: 'provider_overloaded',
          message: '모델 제공자가 일시적으로 과부하 상태입니다 (HTTP 529). 잠시 후 다시 시도해 주세요.',
          retryable: true,
        },
      });
      finish('error');
      return;
    }

    if (kind === 'queue') {
      // Three approvals arrive at once: the UI queues them and shows a counter.
      const requests: PermissionRequestPayload[] = [
        bashApproval(),
        {
          requestId: nextId('perm'),
          source: 'hostTool',
          kind: 'projectChange',
          toolName: 'add_project_file',
          title: '프로젝트에 파일 추가',
          message: 'Pomp.Core.csproj 에 Services\\SessionController.cs 를 추가합니다.',
          target: 'src/Pomp.Core/Pomp.Core.csproj',
        },
        {
          requestId: nextId('perm'),
          source: 'hostTool',
          kind: 'packageChange',
          toolName: 'manage_nuget',
          title: 'NuGet 패키지 설치',
          message: 'Newtonsoft.Json 13.0.3 을 Pomp.Core 에 설치합니다.',
          target: 'src/Pomp.Core/Pomp.Core.csproj',
          timeoutMs: 90_000,
        },
      ];
      const answers = await Promise.all(requests.map((request) => askPermission(run, request)));
      const denied = answers.filter((a) => !approved(a)).length;
      const closing = startAnswer();
      await streamText(run, closing, 'text', `승인 결과를 반영했습니다. 거부된 요청: ${denied}건.`);
      post('chat/assistantEnd', { messageId: closing, stopReason: 'stop' });
      post('chat/turnEnd', { promptId, status: 'completed' });
      finish('completed');
      return;
    }

    // 2) host tool with live progress
    await runWait(run, 250);
    await runTool(
      run,
      { id: nextId('tool'), name: 'read_error_list', args: { severity: 'error', maxItems: 50 }, host: true },
      ['오류 목록을 읽는 중', '3개 항목을 찾았습니다 (오류 2, 경고 1)'],
      {
        text: 'CS1002  ; 필요  Program.cs(12,34)\nCS0103  현재 컨텍스트에 이름이 없습니다  Program.cs(13,25)\nCS8600  null 리터럴 변환 (경고)  Program.cs(18,22)',
        durationMs: 214,
      },
    );

    // 3) omp built-in tool
    await runTool(
      run,
      { id: nextId('tool'), name: 'read', args: { path: 'src/Pomp.Sample/Program.cs', startLine: 1, endLine: 40 }, host: false },
      [],
      { text: '1:using System;\n2:\n3:namespace Pomp.Sample\n4:{\n5:    internal static class Program\n6:    {\n7:        private static int Main(string[] args)\n8:        {\n9:            var config = Load(args[0])\n10:            Console.WriteLine(config.Name);\n11:            return 0;\n12:        }', durationMs: 38 },
    );

    if (kind === 'permission' || kind === 'full') {
      const id = nextId('tool');
      post('chat/toolStart', { toolCallId: id, toolName: 'bash', args: { command: 'dotnet build src/Pomp.Sample -c Release --no-restore' }, isHostTool: false });
      const answer = await askPermission(run, bashApproval());
      if (approved(answer)) {
        post('chat/toolUpdate', { toolCallId: id, text: 'Restore complete (0.4s)\nBuilding Pomp.Sample' });
        await runWait(run, 900);
        post('chat/toolEnd', {
          toolCallId: id,
          toolName: 'bash',
          isError: false,
          resultText: 'Build succeeded.\n    0 Warning(s)\n    0 Error(s)\nTime Elapsed 00:00:03.42',
          durationMs: 3_420,
        });
      } else {
        post('chat/toolEnd', {
          toolCallId: id,
          toolName: 'bash',
          isError: true,
          resultText: `사용자가 실행을 거부했습니다.${answer.note ? ` 사유: ${answer.note}` : ''}`,
          durationMs: 12,
        });
      }
    }

    if (kind === 'diff' || kind === 'full') {
      const id = nextId('tool');
      post('chat/toolStart', {
        toolCallId: id,
        toolName: 'edit_buffer_hashline',
        args: { path: 'src/Pomp.Sample/Program.cs', edits: [{ line: 9, tag: 'A1F3' }] },
        isHostTool: true,
      });
      const answer = await askPermission(run, editApproval());
      post('chat/toolEnd', {
        toolCallId: id,
        toolName: 'edit_buffer_hashline',
        isError: !approved(answer),
        resultText: approved(answer) ? '1곳을 수정했습니다 (Undo 가능).' : `사용자가 수정을 거부했습니다.${answer.note ? ` 사유: ${answer.note}` : ''}`,
        durationMs: 96,
      });
    }

    if (kind === 'dialog' || kind === 'full') {
      const answer = await askDialog(run, {
        requestId: nextId('dlg'),
        method: 'select',
        title: '빌드 구성을 선택하세요',
        message: '확장이 어떤 구성으로 다시 빌드할지 묻고 있습니다.',
        options: ['Debug', 'Release', 'Release (x64)'],
        defaultValue: 'Debug',
        timeoutMs: 45_000,
      });
      post('chat/notice', {
        level: 'info',
        message: answer.cancelled ? '빌드 구성 선택이 취소되었습니다.' : `빌드 구성: ${answer.value ?? ''}`,
      });
    }

    if (kind === 'form') {
      const answer = await askDialog(run, {
        requestId: nextId('dlg'),
        method: 'form',
        html: `<form>
  <p>세션이 메모리에만 있어 다시 시작하면 사라집니다. <strong>저장소</strong>를 정해 주세요.</p>
  <fieldset>
    <legend>세션 저장소</legend>
    <label><input type="radio" name="store" value="sqlite" checked> SQLite: 파일 하나, 새 서비스 없음</label>
    <label><input type="radio" name="store" value="redis"> Redis: 인스턴스 간 공유, 운영 필요</label>
  </fieldset>
  <p>함께 적용할 항목</p>
  <label><input type="checkbox" name="extras" value="ttl" checked> 만료 시간</label>
  <label><input type="checkbox" name="extras" value="encrypt"> 저장 시 암호화</label>
  <label>세션 수명(일) <input type="number" name="ttl_days" value="30" min="1" max="365" required></label>
  <label>알림 받을 주소 <input type="email" name="notify" placeholder="you@example.com"></label>
  <label>지역 <select name="region"><option value="kr">서울</option><option value="jp" selected>도쿄</option></select></label>
  <label>메모 <textarea name="note" rows="3" maxlength="200"></textarea></label>
  <input type="hidden" name="ticket" value="POMP-19">
</form>`,
        timeoutMs: 120_000,
      });
      post('chat/notice', { level: 'info', message: answer.cancelled || !answer.data ? '질문이 취소되었습니다.' : `답변: ${JSON.stringify(answer.data)}`, format: 'pre' });
    }

    if (kind === 'full') {
      post('chat/notice', { level: 'warning', message: '컨텍스트 사용량이 높아 자동 압축이 예약되었습니다 (128K → 42K 토큰).' });
    }

    // 4) final answer
    await runWait(run, 350);
    const finalId = startAnswer();
    if (kind === 'long') {
      for (let i = 0; i < 6; i++) await streamText(run, finalId, 'text', `${LONG_MARKDOWN}\n`);
    } else {
      await streamText(run, finalId, 'text', kind === 'permission' || kind === 'diff' || kind === 'dialog' || kind === 'form' ? SHORT_ANSWER : ANSWER);
    }
    post('chat/assistantEnd', { messageId: finalId, stopReason: 'stop', outputTokens: 899, generationDurationMs: 8_000 });
    if (ultra) ultra.tokens = (ultra.tokens ?? 0) + 3_200;
    if (run.entry === currentEntry) tokens += 3_200;
    else contextTokens.set(run.entry.sessionId!, (contextTokens.get(run.entry.sessionId!) ?? 0) + 3_200);
    post('chat/turnEnd', { promptId, status: 'completed' });
    finish('completed');
  };

  // ---- A message to another agent or team runs in that partner's tab; this chat follows its status and gets the answer back ----
  const relayFrames = new Map<string, HostMessage[]>();
  const relayMode = new URLSearchParams(window.location.search).get('relay');
  const relayApprovals = new Map<string, { source: string; tab: string; relayId: string; request: PermissionRequestPayload;
    answer: (decision: UiToHost['permission/respond']['decision']) => void }>();
  const relayPost = <K extends 'chat/relaySent' | 'chat/relayStatus' | 'chat/relayResult'>(source: string, type: K, payload: HostToUi[K]): void => {
    relayFrames.set(source, [...(relayFrames.get(source) ?? []), { type, payload } as HostMessage]);
    if (source === sessionId) post(type, payload);
  };
  /** True when the send was a relay (shown, refused or run); false for an ordinary message of this conversation. */
  const relaySend = (payload: UiToHost['chat/send']): boolean => {
    const target = payload.team ? { kind: 'team' as const, id: payload.team } : payload.agent ? { kind: 'agent' as const, id: payload.agent } : undefined;
    const own = conversations.tabs.current();
    if (!target || (own?.kind === target.kind && own.id === target.id)) return false;
    const ko = opts.locale.startsWith('ko');
    const refuse = (message: string): true => { post('error', { code: 'queue_rejected', message, retryable: false, clientMessageId: payload.clientMessageId }); return true; };
    const command = payload.text.trimStart().startsWith('/') ? payload.text.trimStart().slice(1).split(/\s+/, 1)[0] : undefined;
    if (command && ENGINE_COMMANDS.some(item => item.name === command))
      return refuse(ko ? `/${command} 명령은 그 탭에서 직접 실행해 주세요.` : `Run /${command} in that tab itself.`);
    if (/^(missing|unknown)/.test(target.id)) return refuse(ko ? `사용할 수 없는 대상이에요: ${target.id}` : `Target is not available: ${target.id}`);
    const source = sessionId; const relayId = nextId('relay');
    const tab = conversations.tabs.ensure(target);
    const receiver = target;
    let destination = sessions.find(entry => entry.sessionId === tab);
    if (!destination) {
      destination = { id: tab, sessionId: tab, partner: receiver, title: payload.text, modifiedUtc: new Date().toISOString(), messageCount: 0 };
      sessions.push(destination);
    }
    const transcript = transcripts.get(destination.id) ?? [];
    transcript.push({ role: 'user', text: payload.text, requestFiles: payload.requestFiles });
    transcripts.set(destination.id, transcript);
    destination.messageCount = transcript.length;
    conversations.start(payload, relayId);
    relayPost(source, 'chat/relaySent', { relayId, clientMessageId: payload.clientMessageId, text: payload.text, attachments: payload.attachments, requestFiles: payload.requestFiles, target: receiver, status: 'sending' });
    const later = (ms: number, step: () => void): void => { window.setTimeout(step, ms); };
    later(250, () => relayPost(source, 'chat/relayStatus', { relayId, status: 'delivered', sessionId: tab }));
    later(600, () => { conversations.tabs.mark(tab, 'running'); relayPost(source, 'chat/relayStatus', { relayId, status: 'working', sessionId: tab }); });
    if (relayMode === 'waiting') {

      const ask = (followUp: boolean): void => {
        const approvalId = nextId('relay-review'), requestId = nextId('tool-request');
        const request: PermissionRequestPayload = target.kind === 'team' && urlParams.get('relayDiff') === '1'
          ? { requestId, source: 'hostTool', kind: 'fileWrite', toolName: 'edit_buffer_hashline', title: 'Edit OrderService.cs?',
            target: 'src/OrderService.cs', diff: '@@ -0,0 +1,1502 @@\n' + Array.from({ length: 1502 }, (_, i) => `+// line ${i + 1}`).join('\n'), canRemember: true }
          : { requestId, source: 'ompApproval', kind: 'other', toolName: 'bash', title: 'Allow tool: bash',
            message: followUp ? 'dotnet test' : 'git diff -- src/OrderService.cs', canRemember: false };
        const frame: HostMessage = { type: 'permission/request', payload: request };
        relayFrames.set(tab, [...(relayFrames.get(tab) ?? []), frame]);
        conversations.tabs.mark(tab, 'waiting');
        relayPost(source, 'chat/relayStatus', { relayId, approvalId, status: 'approval', detail: request.toolName, sessionId: tab });
        if (sessionId === tab) deliver(frame);
        const answer = (decision: UiToHost['permission/respond']['decision']): void => {
          if (!relayApprovals.delete(approvalId)) return;
          permissionWaiters.delete(request.requestId);
          const kept = (relayFrames.get(tab) ?? []).filter(other => other !== frame);
          relayFrames.set(tab, kept);
          if (!followUp && decision === 'allow' && urlParams.get('relayFollowup') === '1') { ask(true); return; }
          conversations.tabs.mark(tab, kept.some(other => other.type === 'permission/request') ? 'waiting' : undefined);
          const denied = decision === 'deny';
          conversations.record(relayId, denied ? 'failed' : 'completed');
          relayPost(source, 'chat/relayResult', { relayId, target: receiver, sessionId: tab, status: denied ? 'failed' : 'done',
            ...(denied ? { error: ko ? '권한 요청이 거부됐어요.' : 'Permission denied.' } : { text: SHORT_ANSWER }) });
        };
        relayApprovals.set(approvalId, { source, tab, relayId, request, answer });
        permissionWaiters.set(requestId, ({ decision }) => {
          if (sessionId === tab && (decision === 'allow' || decision === 'deny' || decision === 'alwaysAllow' || decision === 'allowForSession')) answer(decision);
        });
      };
      later(1100, () => ask(false));
      return true;
    }
    later(1600, () => {
      conversations.tabs.mark(tab, undefined);
      const failed = relayMode === 'failed';
      conversations.record(relayId, failed ? 'failed' : 'completed');
      const text = target.kind !== 'team' ? SHORT_ANSWER : target.id === fixtureTeamId ? `reviewer-strict:\n${TEAM_MEMBER_RESULT}` : undefined;
      relayPost(source, 'chat/relayResult', failed
        ? { relayId, target: receiver, status: 'failed', error: ko ? '모델 제공자가 일시적으로 과부하 상태입니다.' : 'The model provider is temporarily overloaded.', sessionId: tab }
        : { relayId, target: receiver, status: 'done', text, sessionId: tab });
    });
    return true;
  };

  const startTurn = (payload: UiToHost['chat/send'], kind: Scenario, draining = false): void => {
    if (relaySend(payload)) return;
    if (sessionChanging) {
      const promptId = nextId('prompt');
      post('chat/turnStarted', { promptId, clientMessageId: payload.clientMessageId, text: payload.text, team: payload.team, agent: payload.agent, agentInstance: payload.agentInstance });
      post('chat/turnEnd', { promptId, status: 'error', error: { code: 'busy', message: 'A session operation is still running.', retryable: true } });
      return;
    }
    if (payload.agentInstance) {
      const messageId = nextId('subagent');
      if (payload.agentInstance === 'job-mock-2') {
        post('chat/subagentAccepted', { messageId, clientMessageId: payload.clientMessageId, text: payload.text,
          agentInstance: payload.agentInstance, attachments: payload.attachments, requestFiles: payload.requestFiles });
      } else {
        post('chat/turnStarted', { promptId: messageId, clientMessageId: payload.clientMessageId, text: payload.text,
          agentInstance: payload.agentInstance, attachments: payload.attachments, requestFiles: payload.requestFiles });
        post('chat/turnEnd', { promptId: messageId, status: 'error',
          error: { code: 'subagent_rejected', message: 'The agent is no longer running.', retryable: false } });
      }
      return;
    }
    if (!draining && conversations.tryQueue(payload)) return;
    payload = conversations.route(payload);
    abortRun(current);
    const run: Run = { entry: currentEntry, frames: [], waiting: new Set(), aborted: false, promptId: nextId('prompt'), cancels: new Set(),
      post(type, payload) {
        run.frames.push({ type, payload } as HostMessage);
        if (run.entry === currentEntry) post(type, payload);
      } };
    runs.set(sessionId, run);
    current = run;
    conversations.start(payload, run.promptId);
    const entry = currentEntry;
    const turnKind: Scenario = kind === 'idle' || kind === 'reconnect' || kind === 'failed' || kind === 'setup' ? 'full' : kind;
    void runTurn(run, turnKind, payload).then(() => {
      if (run.aborted || entry !== currentEntry || payload.text.startsWith('/')) return;
      touchSession();
      postHistory();
    }).catch((error: unknown) => {
      if (!(error instanceof Aborted)) console.error('[mock host]', error);
    }).finally(() => {
      if (current === run) current = null;
    });
  };

  const stopTurn = (): void => {
    const run = current;
    if (!run || run.aborted) return;
    // The mock agent never reads a steer before its run ends: Stop takes every one back, like the host's abort_and_restore_queue.
    const steers = runSteers.get(run);
    if (steers?.length) { post('chat/steerWithdrawn', { steerIds: steers }); runSteers.delete(run); }
    abortRun(run); // unwinds the script (and dismisses open questions), then close the turn like the real host
    runs.delete(run.entry.sessionId!); conversations.tabs.mark(run.entry.sessionId!, undefined);
    post('chat/turnEnd', { promptId: run.promptId, status: 'aborted' });
    postSession(false);
    conversations.finish(run.promptId, 'aborted');
    touchSession();
    postHistory();
  };

  const runSteers = new WeakMap<Run, string[]>();
  /** chat/steer and the queue's "send now": a steered bubble in the running turn, or a turn of its own when nothing runs (like the host). */
  const steerTurn = (payload: UiToHost['chat/send']): void => {
    if (!current || current.aborted) { startTurn(payload, opts.scenario, true); return; }
    const steerId = nextId('steer');
    runSteers.set(current, [...(runSteers.get(current) ?? []), steerId]);
    post('chat/steered', { steerId, clientMessageId: payload.clientMessageId, text: payload.text, attachments: payload.attachments, requestFiles: payload.requestFiles });
  };

  // ---- Engine setup (accounts / login / API keys / model / usage); nobody is signed in at the start of the "setup" scenario ----
  const hasProvider = (): boolean => authenticated.size > (authenticated.has(ACP_PROVIDER) ? 1 : 0) || keys.length > 0 || localServers.some((server) => server.shared);
  let bridgeRunning = false;
  const postCommands = (): void => post('commands/state', {
    commands: bridgeRunning && !isAcp() && opts.commands !== 'empty' ? ENGINE_COMMANDS : [],
  });
  let login: SetupStatePayload['login'] = { state: 'idle' };
  let providersLoaded = false;
  let models: SetupModel[] | undefined;
  let modelsError: string | undefined;
  let editorModel: NonNullable<SetupStatePayload['editorModel']> = { choice: 'auto' };
  let modelRoles: Record<ModelRoleKey, SetupModelRole> = {
    smol: { choice: 'auto' },
    slow: { choice: 'auto' },
    task: { choice: 'auto' },
    plan: { choice: 'auto' },
    commit: { choice: 'auto' },
    vision: { choice: 'auto' },
  };
  let editorModelRevision = 0;
  let thinkingLevels: string[] | undefined;
  let usage: SetupUsagePayload | undefined;
  let usageLoading = false;
  let restartRecommended = false;
  let loginTimers: number[] = [];
  let promptCounter = 0;

  const later =(ms: number, action: () => void): number => window.setTimeout(action, ms / opts.speed);
  const clearLoginTimers = (): void => {
    loginTimers.forEach((timer) => window.clearTimeout(timer));
    loginTimers = [];
  };

  // ---- Side questions (/btw): one at a time per session, answered beside the running turn, never in the transcript ----
  const btwRecords = new Map<string, BtwRecord>();
  let btwActive: string | undefined;
  let btwTimer: number | undefined;
  const settleBtw = (status: BtwStatus): void => {
    const record = btwActive ? btwRecords.get(btwActive) : undefined;
    btwActive = undefined; window.clearTimeout(btwTimer);
    if (!record) return;
    const latest = record.followUps?.at(-1) ?? record;
    latest.status = status; latest.updatedAt = Date.now();
    post('btw/record', { record: structuredClone(record) });
  };
  const askBtw = ({ requestId, question, recordId }: UiToHost['btw/ask']): void => {
    const ko = opts.locale.startsWith('ko');
    if (btwActive) { post('btw/reply', { requestId, ok: false, error: ko ? '다른 질문에 아직 답하는 중이에요.' : 'Another side question is still running.' }); return; }
    const topic = recordId ? btwRecords.get(recordId) : undefined;
    if (recordId && !topic) { post('btw/reply', { requestId, ok: false, error: ko ? '알 수 없는 질문 주제예요.' : 'Unknown side question topic.' }); return; }
    const now = Date.now();
    const turn = { question, answer: '', status: 'running' as const, createdAt: now, updatedAt: now };
    const record: BtwRecord = topic ? { ...topic, followUps: [...(topic.followUps ?? []), turn] } : { id: nextId('btw'), leafId: null, ...turn };
    btwRecords.set(record.id, record); btwActive = record.id;
    post('btw/record', { record: structuredClone(record) });
    post('btw/reply', { requestId, ok: true, record: structuredClone(record) });
    const words = (ko ? '지금은 계획의 두 번째 단계를 진행 중이에요. 테스트를 고친 뒤 빌드를 다시 확인할 예정이에요.' : 'The agent is on the second step of the plan: it fixes the tests, then checks the build again.').split(' ');
    let index = 0;
    const step = (): void => {
      if (btwActive !== record.id) return;
      if (index >= words.length) { settleBtw('complete'); return; }
      const delta = (index === 0 ? '' : ' ') + words[index++];
      const latest = record.followUps?.at(-1) ?? record;
      latest.answer += delta;
      post('btw/delta', { recordId: record.id, delta });
      btwTimer = later(70, step);
    };
    btwTimer = later(250, step);
  };

  const postSetup = (requestId?: string, error?: string): void =>
    post('setup/state', {
      ...(requestId ? { requestId } : {}),
      ...(error ? { error } : {}),
      providers: [
        { id: ACP_PROVIDER, name: 'Antigravity ACP', kind: 'signIn', authenticated: authenticated.has(ACP_PROVIDER), available: true },
        ...(providersLoaded && opts.providers !== 'error'
          ? PROVIDERS.map((item) => {
              const isAuth = !(item.id in STORED_UNDER) && authenticated.has(item.id);
              const accounts = isAuth ? storedAccounts.get(item.id) : undefined;
              return { ...item, authenticated: isAuth, ...(accounts ? { accounts: accounts.map((a) => ({ ...a })) } : {}) };
            }) : []),
      ],
      ...(providersLoaded && opts.providers === 'error' ? { providersError: 'The sign-in helper could not be started (mock failure).' } : {}),
      login,
      apiKeyProviders: KEY_PROVIDERS,
      keys,
      localServers,
      ...(isAcp() ? { models: ACP_MODELS } : models ? { models } : {}),
      ...(!isAcp() && modelsError ? { modelsError } : {}),
      editorModel,
      modelRoles,
      ...(bridgeRunning ? { currentModel: { provider: model.provider, id: model.id }, currentThinking: thinkingLevel } : {}),
      ...(model.provider === ACP_PROVIDER ? { thinkingLevels: modelLevels(model) } : bridgeRunning && thinkingLevels ? { thinkingLevels } : {}),
      ...(usage ? { usage } : {}),
      ...(usageLoading ? { usageLoading } : {}),
      ...(restartRecommended ? { restartRecommended } : {}),
      ...(shareOffered ? { modelShare } : {}),
    });

  const resolveEditorModel = (requestId: string): void => {
    const revision = ++editorModelRevision;
    editorModel = { ...editorModel, resolving: true, error: undefined };
    for (const role of MODEL_ROLES) modelRoles[role] = { ...modelRoles[role], resolving: true, error: undefined };
    postSetup();
    later(450, () => {
      if (revision !== editorModelRevision) { postSetup(requestId); return; }
      if (!bridgeRunning) {
        editorModel = { ...editorModel, resolving: false, effective: undefined };
        for (const role of MODEL_ROLES) modelRoles[role] = { ...modelRoles[role], resolving: false, effective: undefined };
        postSetup(requestId, 'Not connected.');
        return;
      }
      const catalog = availableModels();
      const nativeModel = model.provider === ACP_PROVIDER ? nativeSelection.model : model;
      const findModel = (ref?: { provider: string; id: string }) =>
        ref ? catalog.find((item) => item.provider === ref.provider && item.id === ref.id) : undefined;
      const defaultSmol = findModel({ provider: 'openai-codex', id: 'gpt-6-luna' }) ?? findModel({ provider: 'anthropic', id: 'claude-haiku-4-5' }) ?? catalog[0];
      const defaultSlow = { provider: 'anthropic', id: 'claude-opus-4-6', name: 'Claude Opus 4.6' };
      for (const role of MODEL_ROLES) {
        const entry = modelRoles[role];
        const chosen = entry.choice === 'model'
          ? findModel(entry.model)
          : role === 'smol' ? defaultSmol : role === 'slow' ? defaultSlow : nativeModel;
        modelRoles[role] = {
          ...entry,
          resolving: false,
          effective: chosen,
          error: chosen ? undefined : 'The selected role model is not available (mock failure).',
        };
      }
      const chosen = editorModel.choice === 'auto' ? (modelRoles.smol.effective ?? defaultSmol)
        : editorModel.choice === 'chat' ? nativeModel
        : findModel(editorModel.model);
      editorModel = { ...editorModel, resolving: false, effective: chosen, error: chosen ? undefined : 'The selected editor model is not available (mock failure).' };
      postSetup(requestId);
    });
  };

  const usageSoonAt = Date.now() + 20_000;
  /** Usage of every signed-in provider: a mix of statuses and reset times (a few hours, tomorrow, days away). */
  const buildUsage = (): SetupUsagePayload => {
    const inMinutes = (minutes: number): string => new Date(Date.now() + minutes * 60_000).toISOString();
    const reports: UsageReport[] = [];
    if (authenticated.has(ACP_PROVIDER)) {
      reports.push({ provider: ACP_PROVIDER, limits: [
        { label: 'weekly', window: 'weekly', tier: 'acp-gemini', usedFraction: 0.63, resetsAt: inMinutes(2880), status: 'unknown' },
        { label: '5h', window: '5h', tier: 'acp-gemini', usedFraction: 0.02, resetsAt: inMinutes(90), status: 'unknown' },
        { label: 'weekly', window: 'weekly', tier: 'acp-3p', usedFraction: 0.50, resetsAt: inMinutes(3180), status: 'unknown' },
        { label: '5h', window: '5h', tier: 'acp-3p', usedFraction: 0.004, resetsAt: inMinutes(120), status: 'unknown' },
      ] });
    }
    if (authenticated.has('openai-codex')) {
      const codexAccounts = storedAccounts.get('openai-codex') ?? [];
      if (codexAccounts.length === 0) {
        reports.push({
          provider: 'openai-codex',
          account: 'dev.user@example.com',
          limits: [
            new URLSearchParams(window.location.search).get('usageReset') === '1'
              ? { label: 'Codex', window: '5 Hour', resetsAt: inMinutes(-10), usedFraction: 1, status: 'exhausted' }
              : new URLSearchParams(window.location.search).get('usageReset') === 'soon'
                ? Date.now() < usageSoonAt
                  ? { label: 'Codex', window: '5 Hour', resetsAt: new Date(usageSoonAt).toISOString(), usedFraction: 1, status: 'exhausted' }
                  : { label: 'Codex', window: '5 Hour', resetsAt: new Date(usageSoonAt + 5 * 3_600_000).toISOString(), usedFraction: 0.02, status: 'ok' }
                : { label: 'Codex', window: '5 Hour', resetsAt: inMinutes(95), usedFraction: 0.32, status: 'ok' },
            { label: 'Codex', window: '7 Day', resetsAt: inMinutes(60 * 24 * 3 + 40), usedFraction: 0.61, status: 'ok' },
          ],
        });
      } else {
        for (const [index, acct] of codexAccounts.entries()) {
          reports.push({
            provider: 'openai-codex',
            account: acct.label,
            credentialId: acct.credentialId,
            limits: index === 0 ? [
              new URLSearchParams(window.location.search).get('usageReset') === '1'
                ? { label: 'Codex', window: '5 Hour', resetsAt: inMinutes(-10), usedFraction: 1, status: 'exhausted' }
                : new URLSearchParams(window.location.search).get('usageReset') === 'soon'
                  ? Date.now() < usageSoonAt
                    ? { label: 'Codex', window: '5 Hour', resetsAt: new Date(usageSoonAt).toISOString(), usedFraction: 1, status: 'exhausted' }
                    : { label: 'Codex', window: '5 Hour', resetsAt: new Date(usageSoonAt + 5 * 3_600_000).toISOString(), usedFraction: 0.02, status: 'ok' }
                  : { label: 'Codex', window: '5 Hour', resetsAt: inMinutes(95), usedFraction: 0.32, status: 'ok' },
              { label: 'Codex', window: '7 Day', resetsAt: inMinutes(60 * 24 * 3 + 40), usedFraction: 0.61, status: 'ok' },
            ] : [
              { label: 'Codex', window: '5 Hour', resetsAt: inMinutes(180), usedFraction: 0.14, status: 'ok' },
              { label: 'Codex', window: '7 Day', resetsAt: inMinutes(60 * 24 * 5), usedFraction: 0.28, status: 'ok' },
            ],
          });
        }
      }
    }
    if (authenticated.has('anthropic')) {
      const anthropicAccounts = storedAccounts.get('anthropic') ?? [];
      if (anthropicAccounts.length === 0) {
        reports.push({
          provider: 'anthropic',
          account: 'dev.user@anthropic-example.com',
          limits: [
            new URLSearchParams(window.location.search).get('usageReset') === 'soon'
              ? Date.now() < usageSoonAt
                ? { label: 'Session', window: '5 Hour', resetsAt: new Date(usageSoonAt).toISOString(), usedFraction: 1, status: 'exhausted' }
                : { label: 'Session', window: '5 Hour', resetsAt: new Date(usageSoonAt + 5 * 3_600_000).toISOString(), usedFraction: 0.03, status: 'ok' }
              : { label: 'Session', window: '5 Hour', resetsAt: inMinutes(48), usedFraction: 0.86, status: 'warning' },
            { label: 'Weekly (all models)', window: '7 Day', resetsAt: inMinutes(60 * 30), usedFraction: 1, status: 'exhausted' },
          ],
        });
      } else {
        for (const [index, acct] of anthropicAccounts.entries()) {
          reports.push({
            provider: 'anthropic',
            account: acct.label,
            credentialId: acct.credentialId,
            limits: index === 0 ? [
              new URLSearchParams(window.location.search).get('usageReset') === 'soon'
                ? Date.now() < usageSoonAt
                  ? { label: 'Session', window: '5 Hour', resetsAt: new Date(usageSoonAt).toISOString(), usedFraction: 1, status: 'exhausted' }
                  : { label: 'Session', window: '5 Hour', resetsAt: new Date(usageSoonAt + 5 * 3_600_000).toISOString(), usedFraction: 0.03, status: 'ok' }
                : { label: 'Session', window: '5 Hour', resetsAt: inMinutes(48), usedFraction: 0.86, status: 'warning' },
              { label: 'Weekly (all models)', window: '7 Day', resetsAt: inMinutes(60 * 30), usedFraction: 1, status: 'exhausted' },
            ] : [
              { label: 'Session', window: '5 Hour', resetsAt: inMinutes(210), usedFraction: 0.21, status: 'ok' },
              { label: 'Weekly (all models)', window: '7 Day', resetsAt: inMinutes(60 * 24 * 4), usedFraction: 0.35, status: 'ok' },
            ],
          });
        }
      }
    }
    if (authenticated.has('github-copilot')) {
      reports.push({
        provider: 'github-copilot',
        limits: [{ label: 'Premium requests', window: '1 Month', resetsAt: inMinutes(60 * 24 * 20), used: 120, limit: 300, unit: 'requests', status: 'ok' }],
      });
    }
    return { fetchedAt: new Date().toISOString(), reports };
  };

  /** Keeps the session on a model that is still offered, and its thinking level on one that model has. */
  const ensureModelAndLevel = (): void => {
    const offered = chatModels();
    if (offered.length > 0 && !offered.some((item) => item.provider === model.provider && item.id === model.id)) {
      model = { provider: offered[0]!.provider, id: offered[0]!.id, name: offered[0]!.name };
    }
    const levels = modelLevels(model);
    if (!levels.includes(thinkingLevel)) thinkingLevel = levels.includes('high') ? 'high' : levels[levels.length - 1] ?? '';
    if (thinkingLevels) thinkingLevels = levels;
  };

  const mockAvatarImages = new Map<string, string>();
  const mockRoles: Role[] = [
    { name: 'pomp', title: 'POMP', job: 'General-purpose coding assistant', description: 'Help with software development, questions, and delegated work in this workspace.',
      instructions: 'Help with software development, questions, and delegated work in this workspace.', tools: 'all', scope: 'bundled', editable: false },
    {
      name: 'architect',
      title: '설계자',
      job: '기능 아키텍처 및 인터페이스 설계',
      description: '요구사항을 분석하고 모듈 구조와 계약 인터페이스를 설계한다.',
      instructions: '기존 아키텍처와 코딩 컨벤션을 준수하고 모듈 경계를 명확히 정의하세요.',
      model: 'openai-codex/gpt-6-sol',
      thinkingLevel: 'high',
      tools: 'readOnly',
      scope: 'project',
      editable: true,
      file: 'C:\\workspace\\.pomp\\agents\\architect.md',
      hash: new URLSearchParams(window.location.search).has('agentsConflict') ? 'conflict-hash' : 'hash-role-1',
    },
    {
      name: 'implementer',
      title: '구현자',
      job: '코드 작성 및 리팩토링',
      description: '설계된 사양에 따라 깔끔하고 안전한 코드를 작성한다.',
      instructions: '단일 책임 원칙을 준수하고 오류 처리를 철저히 하세요.',
      tools: 'all',
      scope: 'project',
      editable: true,
      file: 'C:\\workspace\\.pomp\\agents\\implementer.md',
      hash: 'hash-role-2',
    },
    {
      name: 'reviewer-strict',
      title: '꼼꼼한 리뷰어',
      job: '변경 코드 리뷰',
      description: '변경된 코드의 버그·예외 처리·보안 문제를 근거와 함께 찾는다. 코드는 바꾸지 않는다.',
      instructions: '코드를 직접 변경하지 말고 위치와 구체적인 개선안을 제시하세요.',
      model: '@smol',
      thinkingLevel: 'max',
      tools: 'readOnly',
      scope: 'user',
      editable: true,
      file: 'C:\\Users\\dev\\.omp\\agent\\agents\\reviewer-strict.md',
      hash: 'hash-role-3',
    },
    {
      name: 'scout',
      title: 'Scout',
      model: '@smol',
      job: '코드베이스 조사',
      description: '코드베이스의 구조와 참조 관계를 빠르게 파악한다.',
      instructions: '읽기 전용 도구만 사용하고 결과를 요약 보고하세요.',
      tools: 'readOnly',
      scope: 'bundled',
      editable: false,
    },
    { name: 'architect', title: '개인 설계자', job: '개인 설계', description: '같은 이름의 프로젝트 설계자보다 개인 항목이 우선한다.', instructions: '개인 설계 지침', tools: 'readOnly', scope: 'user', editable: true, hash: 'hash-hidden-architect', file: 'C:\\Users\\dev\\.omp\\agent\\agents\\architect.md' },
    { name: 'tester', title: '테스터', job: '테스트 작성 및 검증', description: '경계 조건과 회귀 테스트를 검증한다.', instructions: '재현 가능한 검증 결과를 보고하세요.', tools: 'all', scope: 'user', editable: true, hash: 'hash-tester', file: 'C:\\Users\\dev\\.omp\\agent\\agents\\tester.md' },
    { name: 'yaml-reader', title: '외부 읽기 역할', job: '조사', description: '여러 줄 YAML로 정의된 정상 역할', instructions: '읽기만 하세요.', tools: 'custom', scope: 'user', editable: false, note: '여러 줄 YAML을 안전하게 다시 쓸 수 없어 POMP에서는 읽기 전용입니다.', hash: 'hash-yaml', file: 'C:\\Users\\dev\\.omp\\agent\\agents\\yaml-reader.md' },
    { name: 'broken-role', title: '오류 역할', job: '', description: '', instructions: '', tools: 'all', scope: 'project', editable: false, error: 'YAML 앞머리 구문 오류 (line 3).', file: 'C:\\workspace\\.omp\\agents\\broken-role.md' },
  ];
  // ?roles=N adds N project roles (scale checks of the role table and the team member picker).
  for (let index = 1, count = Math.max(0, Math.min(10000, Number(new URLSearchParams(window.location.search).get('roles')) || 0)); index <= count; index++) {
    const name = `role-${String(index).padStart(4, '0')}`;
    mockRoles.push({ name, title: `역할 ${index}`, job: '대량 확인용', description: '대량 확인용 역할', instructions: '확인용', tools: 'readOnly', scope: 'project', editable: true, hash: `hash-${name}`, file: `C:\\workspace\\.pomp\\agents\\${name}.md` });
  }

  const mockTeams: Team[] = [
    {
      id: 'feature-dev',
      title: '기능 개발팀',
      goal: '요청한 기능을 설계·구현·검토·테스트까지 완성',
      members: ['architect', 'implementer', 'reviewer-strict'],
      mode: 'lead',
      instructions: '공통 아키텍처 규칙과 코딩 컨벤션을 준수하세요.',
      membersOnly: true,
      scope: 'project',
      file: 'C:\\workspace\\.pomp\\teams\\feature-dev.json',
      hash: 'hash-team-1',
      missing: [],
    },
    { id: 'feature-dev', title: '개인 기능팀 (가려짐)', goal: '프로젝트 팀이 우선하며 개인 항목은 편집·삭제할 수 있다.', members: ['architect', 'tester'], mode: 'parallel', instructions: '', membersOnly: true, scope: 'user', file: 'C:\\Users\\dev\\AppData\\Roaming\\Pomp\\teams\\feature-dev.json', hash: 'hash-hidden-feature', missing: [], shadowed: true },
    { id: 'quick-review', title: '신속 검토팀', goal: '읽기 역할로 순서대로 검토', members: ['scout', 'yaml-reader'], mode: 'pipeline', instructions: '조사 결과를 다음 구성원에게 넘기세요.', membersOnly: true, scope: 'user', file: 'C:\\Users\\dev\\AppData\\Roaming\\Pomp\\teams\\quick-review.json', hash: 'hash-team-2', missing: [] },
    { id: 'missing-team', title: '누락 구성원 팀', goal: '', members: ['architect', 'ghost-role'], mode: 'parallel', instructions: '', membersOnly: true, scope: 'user', file: 'C:\\Users\\dev\\AppData\\Roaming\\Pomp\\teams\\missing-team.json', hash: 'hash-team-3', missing: ['ghost-role'] },
  ];

  const urlParams = new URLSearchParams(window.location.search);
  const computerQuery = urlParams.get('computer');
  const permissionModeQuery = urlParams.get('permissionMode');
  const computerState: ComputerStatePayload = {
    policy: computerQuery === 'off' ? 'off' : 'perConversation',
    browser: false,
    confirmReads: false,
    desktop: false,
    pending: false,
    available: computerQuery !== 'unavailable',
    message: computerQuery === 'unavailable' ? '컴퓨터 제어를 사용할 수 없는 환경입니다 (mock).' : undefined,
  };

  // The base chat's picture and APPEND_SYSTEM.md files are independent of every agent.
  const mockMain: { avatar: RoleAvatar | null; files: Record<'project' | 'user', { text: string; rev: number }>; restartRequired: boolean } = {
    avatar: null, files: { project: { text: '', rev: 0 }, user: { text: '', rev: 0 } }, restartRequired: false };
  const mainScope = () => mockMain.files.project.text ? 'project' : mockMain.files.user.text ? 'user' : null;
  const mainFile = (scope: 'project' | 'user') => { const file = mockMain.files[scope]; return file.text ? { exists: true, text: file.text, hash: `main-${scope}-${file.rev}` } : { exists: false, text: '' }; };
  const postAgents = () => {
    const active = resolveRoles(mockRoles, true);
    const roles = new Map<string, Role>();
    for (const role of active.values()) roles.set(role.name, { ...role });
    for (const file of mockRoles) {
      if (active.get(file.name) === file || (file.scope !== 'project' && file.scope !== 'user')) continue;
      const winner = roles.get(file.name);
      if (winner) (winner.otherScopes ??= []).push({ ...file, shadowed: true });
    }
    for (const team of mockTeams) team.shadowed = team.scope === 'user' && mockTeams.some(other => other.scope === 'project' && other.id.toLowerCase() === team.id.toLowerCase());
    // Copies, as the real host sends fresh JSON: the page keeps memos keyed by the arrays.
    post('agents/state', { root: MOCK_ROOT, roles: [...roles.values()], teams: mockTeams.map(team => ({ ...team })), toolPresets: mockPresets.map(preset => ({ ...preset })), diagnostics: [],
      main: { avatar: mockMain.avatar, scope: mainScope(), restartRequired: mockMain.restartRequired } });
  };

  // ---- Knowledge (in-memory only; nothing here is persisted beyond the page) ----
  const knowledge = createMockKnowledge({ post, root: MOCK_ROOT, sessionId: () => sessionId,
    ruleMatches: mockTools.ruleMatches, enabledRules: mockTools.enabledRules,
    serverFor: provider => localServers.find(server => server.id === provider),
    available: (provider, modelId) => bridgeRunning && !restartRecommended && !isAcp() && isKnowledgeModel(provider, modelId)
      && availableModels().some(item => item.provider === provider && item.id === modelId) });
  const advisors = createMockAdvisors({ post, root: MOCK_ROOT, sessionId: () => sessionId, model: () => {
    const native = model.provider === ACP_PROVIDER ? nativeSelection.model : model;
    return `${native.provider}/${native.id}`;
  } });
  // ---- Automation rules preview (in-memory only; nothing here is persisted beyond the page) ----
  const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString();
  /** The next weekday 09:00 local time, as the host would plan `0 9 * * 1-5`. */
  const nextWeekdayNine = () => {
    const next = new Date(); next.setSeconds(0, 0);
    if (next.getHours() >= 9) next.setDate(next.getDate() + 1);
    next.setHours(9, 0);
    while (next.getDay() === 0 || next.getDay() === 6) next.setDate(next.getDate() + 1);
    return next.toISOString();
  };
  const localDay = (date: Date) => `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, '0')}-${String(date.getDate()).padStart(2, '0')}`;
  const daysAgo = (days: number) => { const date = new Date(); date.setDate(date.getDate() - days); return localDay(date); };
  let mockHooks: AgentHookRule[] = [
    { id: 'hook-1', name: '실패 알림', enabled: true, event: 'agent.failed', sourceKind: 'any', action: 'notify', message: '', revision: 1, until: daysAgo(10) },
    { id: 'hook-2', name: '팀 완료 전달', enabled: true, event: 'team.completed', sourceKind: 'team', sourceId: 'feature-dev', action: 'forward', targetKind: 'main', message: '팀이 끝났어요.', revision: 1 },
    { id: 'hook-3', name: '아침 코드 점검', enabled: true, event: 'schedule', sourceKind: 'any', schedule: '0 9 * * 1-5', action: 'prompt', targetKind: 'main', message: '어제 바뀐 코드를 점검하고 요약해 주세요.', revision: 1 },
    { id: 'hook-4', name: '릴리스 메모 초안', enabled: true, event: 'manual', sourceKind: 'any', action: 'prompt', targetKind: 'main', message: '최근 변경으로 릴리스 메모 초안을 써 주세요.', revision: 1 },
    { id: 'hook-5', name: '주간 정리', enabled: true, event: 'schedule', sourceKind: 'any', schedule: '0 */2 * * 1-5', action: 'prompt', targetKind: 'main', message: '이번 주 작업을 요약해 주세요.', revision: 1 },
    { id: 'hook-6', name: '빌드 실패 고치기', enabled: true, event: 'ide.build.failed', sourceKind: 'any', action: 'prompt', targetKind: 'main', message: '빌드 오류를 고칠 수정을 제안해 주세요.', revision: 1,
      access: 'readOnly', tokensPerRun: 300000, tokensPerDay: 1000000, runsPerHour: 2, notify: 'always' },
  ];
  const mockWorkflows: SavedWorkflow[] = [];
  let mockHookAutoForward = true;
  let mockHookLog = [
    { id: 'event-1', at: '2026-10-05T00:00:00Z', rule: '실패 알림', event: 'agent.failed', source: 'agent architect', outcome: 'notified' },
  ];
  const mockRuns: AutomationRun[] = [
    { id: 'run-4', ruleId: 'hook-2', rule: '팀 완료 전달', trigger: 'event', status: 'approval', at: minutesAgo(20), sessionId: 'mock-run-event' },
    { id: 'run-3', ruleId: 'hook-3', rule: '아침 코드 점검', trigger: 'catchup', status: 'done', at: minutesAgo(90), scheduledFor: minutesAgo(24 * 60), endedAt: minutesAgo(80), detail: '놓친 실행 3회 중 마지막 1회', sessionId: 'mock-run-catchup', tokens: 48210, access: 'readOnly' },
    { id: 'run-2', ruleId: 'hook-5', rule: '주간 정리', trigger: 'schedule', status: 'skipped', at: minutesAgo(180), scheduledFor: minutesAgo(180), detail: '이전 실행이 아직 끝나지 않았어요.' },
    { id: 'run-5', ruleId: 'hook-6', rule: '빌드 실패 고치기', trigger: 'event', status: 'done', at: minutesAgo(200), endedAt: minutesAgo(190), sessionId: 'mock-run-build', tokens: 12345, access: 'readOnly' },
    { id: 'run-6', ruleId: 'hook-3', rule: '아침 코드 점검', trigger: 'schedule', status: 'stopped', at: minutesAgo(25 * 60), endedAt: minutesAgo(25 * 60 - 30), detail: '승인을 30분 동안 기다려서 멈췄어요.', sessionId: 'mock-run-stopped' },
    { id: 'run-1', ruleId: 'hook-4', rule: '릴리스 메모 초안', trigger: 'manual', status: 'failed', at: minutesAgo(26 * 60), endedAt: minutesAgo(26 * 60 - 2), detail: '모델 연결이 끊겼어요.', sessionId: 'mock-run-failed' },
  ];
  const mockSchedules = (): AutomationSchedule[] => mockHooks.filter(rule => rule.event === 'schedule' && rule.enabled)
    .map(rule => rule.id === 'hook-3' ? { id: rule.id, next: nextWeekdayNine() } : rule.schedule?.startsWith('once') ? { id: rule.id } : { id: rule.id, next: new Date(Date.now() + 2 * 3600_000).toISOString() });
  const postHooks = (requestId?: string | null, error?: string) => post('agentHooks/state', { requestId: requestId ?? null, root: MOCK_ROOT, sessionId, autoForward: mockHookAutoForward, forwards: 3, maxForwards: 10, log: mockHookLog, rules: mockHooks.map(rule => ({ ...rule })),
    runs: mockRuns.map(run => ({ ...run })), schedules: mockSchedules(), workflows: structuredClone(mockWorkflows), ...(error ? { error } : {}) });
  const slugOk = (value: unknown): value is string => typeof value === 'string' && /^[a-z0-9-]{2,40}$/.test(value);
  const scheduleOk = (value: unknown) => typeof value === 'string' && (/^once \d{4}-\d{2}-\d{2}T\d{2}:\d{2}$/.test(value)
    || (value.split(' ').length === 5 && value.split(' ').every(field => /^(\*|\d{1,2}(-\d{1,2})?)(\/\d{1,2})?(,(\*|\d{1,2}(-\d{1,2})?)(\/\d{1,2})?)*$/.test(field))));
  let mockRunSeq = 0;
  const handleHooks = (payload: UiToHost['agentHooks/command']) => {
    const { requestId, action, id, revision, rule, enabled } = payload;
    const fail = (error: string) => postHooks(requestId, `${error} (mock)`);
    if (payload.root !== MOCK_ROOT || payload.sessionId !== sessionId) { fail('대화나 작업 영역이 바뀌었어요. 새로 고친 뒤 다시 시도해 주세요.'); return; }
    if (action === 'refresh') { postHooks(requestId); return; }
    if (action === 'autoForward') {
      if (typeof enabled !== 'boolean') { fail('켜기/끄기 값이 필요해요.'); return; }
      mockHookAutoForward = enabled;
      postHooks(requestId);
      return;
    }
    if (action === 'clearRuns') {
      if (!Array.isArray(payload.ids) || !Array.isArray(payload.eventIds)) return fail('잘못된 기록 선택');
      const runs = new Set(payload.ids), events = new Set(payload.eventIds);
      if (events.size) mockHookLog = mockHookLog.filter(event => !events.has(event.id));
      for (let index = mockRuns.length - 1; index >= 0; index--)
        if (runs.has(mockRuns[index]!.id) && !['starting', 'delivered', 'waiting', 'working', 'approval'].includes(mockRuns[index]!.status)) mockRuns.splice(index, 1);
      postHooks(requestId);
      return;
    }
    if (action === 'saveWorkflow' || action === 'deleteWorkflow') {
      const index = mockWorkflows.findIndex(row => row.id === id && row.revision === revision);
      if (id && index < 0) return fail('워크플로가 변경됐어요.');
      if (action === 'deleteWorkflow') {
        if (index < 0 || mockHooks.some(row => row.workflowId === id)) return fail('연결된 규칙을 확인하세요.');
        mockWorkflows.splice(index, 1);
      } else {
        const draft = payload.workflow;
        if (!draft?.name.trim() || !draft.tasks.length || mockWorkflows.some(w => w.id !== id && w.name.toLowerCase() === draft.name.toLowerCase())) return fail('워크플로를 확인하세요.');
        const updated = { ...draft, id: id ?? crypto.randomUUID(), revision: (revision ?? 0) + 1 };
        if (index < 0) mockWorkflows.push(updated);
        else mockWorkflows[index] = updated;
      }
      return postHooks(requestId);
    }
    if (action === 'runNow' || action === 'runWorkflow') {
      const workflow = action === 'runWorkflow' && mockWorkflows.find(item => item.id === id);
      const row = workflow ? { id: `workflow:${workflow.id}`, workflowId: workflow.id, name: workflow.name, revision: workflow.revision, action: 'workflow' }
        : action === 'runNow' ? mockHooks.find(item => item.id === id) : undefined;
      if (!row || row.revision !== revision) { fail('규칙이 바뀌었거나 지워졌어요. 새로 고친 뒤 다시 시도해 주세요.'); return; }
      if (row.action === 'forward') { fail('채팅 전달 규칙은 지금 실행할 수 없어요.'); return; }
      const run: AutomationRun = { id: `run-now-${++mockRunSeq}`, ruleId: row.id, rule: row.name, trigger: 'manual', status: row.action === 'notify' ? 'notified' : 'starting', at: new Date().toISOString(),
        ...(row.action === 'workflow' ? { workflowId: row.workflowId } : {}),
        ...(row.action === 'notify' ? { endedAt: new Date().toISOString() } : { sessionId: `mock-run-now-${mockRunSeq}` }) };
      mockRuns.unshift(run);
      postHooks(requestId);
      if (row.action !== 'notify') {
        window.setTimeout(() => { run.status = 'working'; postHooks(); }, 1200);
        window.setTimeout(() => { run.status = 'done'; run.endedAt = new Date().toISOString(); postHooks(); }, 3000);
      }
      return;
    }
    if (action === 'save' && rule) {
      const name = (rule.name ?? '').trim();
      const message = (rule.message ?? '').trim();
      const events = ['agent.completed', 'agent.failed', 'team.completed', 'team.failed', 'feedback.waiting', 'ide.saved', 'ide.build.succeeded', 'ide.build.failed', 'schedule', 'manual'];
      const timeEvent = rule.event === 'schedule' || rule.event === 'manual';
      const teamEvent = typeof rule.event === 'string' && rule.event.startsWith('team.');
      let ok = name.length > 0 && name.length <= 60 && !/[\r\n]/.test(rule.name ?? '') && events.includes(rule.event as string);
      ok &&= rule.event === 'schedule' ? scheduleOk(rule.schedule) : rule.schedule == null;
      if (timeEvent) ok &&= rule.sourceKind === 'any' && rule.sourceId == null && rule.glob == null && rule.action !== 'forward';
      else if (rule.sourceKind === 'any') ok &&= rule.sourceId == null;
      else if (rule.sourceKind === 'agent' && !teamEvent && rule.event !== 'feedback.waiting') ok &&= slugOk(rule.sourceId);
      else if (rule.sourceKind === 'team' && teamEvent) ok &&= slugOk(rule.sourceId);
      else ok = false;
      if (rule.action === 'notify') ok &&= rule.targetKind == null && rule.targetId == null;
      else if (rule.action === 'forward' || rule.action === 'prompt' || rule.action === 'workflow') {
        if (rule.targetKind === 'main') ok &&= rule.targetId == null;
        else if (rule.targetKind === 'agent' || rule.targetKind === 'team') ok &&= slugOk(rule.targetId);
        else ok = false;
        ok &&= rule.action === 'workflow' ? mockWorkflows.some(w => w.id === rule.workflowId) : message.length > 0;
        if (rule.action === 'forward' && teamEvent && rule.targetKind === 'team' && rule.targetId === rule.sourceId) { fail('팀 실행 결과를 같은 팀에 다시 보내는 규칙은 만들 수 없어요.'); return; }
      }
      else ok = false;
      ok &&= message.length <= 2000;
      // Access, limits and notifications apply to new conversations and workflows.
      const safety = [rule.access, rule.tokensPerRun, rule.tokensPerDay, rule.runsPerHour, rule.notify];
      const wholeIn = (value: unknown, min: number, max: number) => value === undefined || (Number.isInteger(value) && (value as number) >= min && (value as number) <= max);
      if (rule.action === 'prompt' || rule.action === 'workflow')
        ok &&= (rule.access === undefined || ['readOnly', 'mode'].includes(rule.access)) && (rule.notify === undefined || ['failure', 'always'].includes(rule.notify))
          && wholeIn(rule.tokensPerRun, 10_000, 50_000_000) && wholeIn(rule.tokensPerDay, 10_000, 50_000_000) && wholeIn(rule.runsPerHour, 1, 60);
      else ok &&= safety.every(value => value === undefined);
      // A real calendar day: `2026-02-30` reads back as another day.
      if (rule.until !== undefined) ok &&= rule.event !== 'manual' && typeof rule.until === 'string' && /^\d{4}-\d{2}-\d{2}$/.test(rule.until) && localDay(new Date(`${rule.until}T00:00`)) === rule.until;
      if (!ok) { fail('이벤트·출처·동작·대상 조합이 올바르지 않아요.'); return; }
      const fields = { name, enabled: rule.enabled !== false, event: rule.event!, sourceKind: rule.sourceKind!, sourceId: rule.sourceKind === 'any' ? undefined : rule.sourceId, glob: rule.glob, schedule: rule.schedule,
        action: rule.action!, targetKind: rule.targetKind, targetId: rule.targetId, workflowId: rule.workflowId, message,
        access: rule.access, tokensPerRun: rule.tokensPerRun, tokensPerDay: rule.tokensPerDay, runsPerHour: rule.runsPerHour, until: rule.until, notify: rule.notify };
      if (!id) {
        if (mockHooks.length >= 30) { fail('이벤트 규칙은 30개까지예요.'); return; }
        mockHooks.push({ id: `hook-${Date.now()}`, ...fields, revision: 1 });
        postHooks(requestId);
        return;
      }
      const row = mockHooks.find((item) => item.id === id);
      if (!row || row.revision !== revision) { fail('규칙이 바뀌었거나 지워졌어요. 새로 고친 뒤 다시 시도해 주세요.'); return; }
      Object.assign(row, { ...fields, revision: row.revision + 1 });
      postHooks(requestId);
      return;
    }
    if (action === 'delete') {
      const index = mockHooks.findIndex((item) => item.id === id && item.revision === revision);
      if (index < 0) { fail('규칙이 바뀌었거나 지워졌어요. 새로 고친 뒤 다시 시도해 주세요.'); return; }
      mockHooks.splice(index, 1);
      postHooks(requestId);
      return;
    }
    fail('알 수 없는 자동화 규칙 동작이에요.');
  };
  // The PC-wide owner (PompSession.Computer): the conversation that switched it on keeps it while another tab is shown (on there,
  // off elsewhere) until it is switched off or its tab closes. ?computer=owned: another POMP on this PC holds it.
  let computerOwner: { sessionId: string; label: string } | null = null;
  const postComputer = () => {
    const scope = model.provider === ACP_PROVIDER ? `acp:${sessionId}` : null;
    if (computerOwner?.sessionId === sessionId && computerState.acpScope !== scope) computerOwner = null;
    computerState.acpScope = scope;
    computerState.desktop = computerOwner?.sessionId === sessionId;
    computerState.ownerElsewhere = computerOwner ? (computerOwner.sessionId === sessionId ? null : computerOwner.label)
      : computerQuery === 'owned' ? 'Reviewer · OtherProject' : null;
    post('computer/state', computerState);
  };
  // Voice input (PompSession.Dictation): a start records after a moment (?dictation=slow: the first use downloads the model), then the
  // capture's whole text grows word by word until it is stopped. ?dictation=nomic fails the start like a PC without a microphone.
  const dictationQuery = urlParams.get('dictation');
  const dictationState: DictationStatePayload = { state: 'idle', captureId: null, text: '', error: null };
  let dictationTimer: number | undefined;
  const postDictation = () => post('dictation/state', { ...dictationState });
  const startDictation = (captureId: string) => {
    Object.assign(dictationState, { state: 'starting', captureId, text: '', error: null });
    postDictation();
    window.setTimeout(() => {
      if (dictationState.captureId !== captureId || dictationState.state !== 'starting') return;
      if (dictationQuery === 'nomic') {
        Object.assign(dictationState, { state: 'idle', error: '마이크를 찾을 수 없어요. 마이크 연결과 Windows의 마이크 접근 권한을 확인해 주세요.' });
        postDictation();
        return;
      }
      dictationState.state = 'recording';
      postDictation();
      const words = '솔루션을 빌드하고 실패한 테스트를 고쳐 주세요.'.split(' ');
      let spoken = 0;
      dictationTimer = window.setInterval(() => {
        if (spoken >= words.length) { window.clearInterval(dictationTimer); return; }
        dictationState.text = words.slice(0, ++spoken).join(' ');
        postDictation();
      }, 450);
    }, dictationQuery === 'slow' ? 4000 : 600);
  };
  type Background = HostToUi['workspace/backgroundState'];
  const backgroundBySession = new Map<string, Background>();
  const backgroundError = new URLSearchParams(window.location.search).get('background') === 'error';
  const background = (): Background => backgroundBySession.get(sessionId) ?? ({
      root: MOCK_ROOT,
      sessionId,
      state: 'live',
      message: '',
      jobs: [
        {
          id: 'job-mock-1',
          agent: 'architect',
          description: '기능 아키텍처 분석 및 인터페이스 설계',
          status: 'completed',
          result: '인터페이스 설계를 완료했습니다.',
          parentToolCallId: 'team-call-101',
          team: 'feature-dev',
          progress: {
            toolCount: 5,
            tokens: 2800,
            durationMs: 3500,
            recentTools: ['read', 'grep', 'glob'],
            resolvedModel: 'openai-codex/gpt-6-sol',
            thinkingLevel: 'high',
          },
        },
        {
          id: 'job-mock-2',
          promptId: current?.promptId,
          agent: 'implementer',
          description: '핵심 모듈 구현 코드 작성',
          status: 'running',
          parentToolCallId: 'team-call-101',
          team: 'feature-dev',
          progress: {
            toolCount: 12,
            tokens: 8500,
            durationMs: 11200,
            recentTools: ['write', 'edit'],
            resolvedModel: 'openai-codex/gpt-6-sol',
          },
        },
      ],
    });
  const postBackground = () => post('workspace/backgroundState', background());
  const handleBackground = (command: UiToHost['workspace/background']) => {
    if (command.action === 'refresh') { postBackground(); return; }
    if (command.action !== 'delete' && command.action !== 'clear') return;
    const snapshot = background();
    const scoped = command.root === snapshot.root && command.sessionId === snapshot.sessionId && command.state === snapshot.state;
    const selected = new Set(command.action === 'delete' ? [command.id] : command.ids);
    const jobs = scoped && !backgroundError ? snapshot.jobs.filter(job =>
      !selected.has(job.id) || !canDeleteBackgroundJob(snapshot.state, job)) : snapshot.jobs;
    const failed = jobs.length === snapshot.jobs.length;
    const reply = { ...snapshot, jobs, controlRequestId: command.requestId, controlPending: false,
      controlMessage: failed ? (opts.locale.startsWith('ko') ? '작업기록을 삭제하지 못했어요.' : 'Could not delete task records.') : '' };
    if (!failed) backgroundBySession.set(sessionId, { ...snapshot, jobs });
    post('workspace/backgroundState', reply);
  };

  // ---- Bridge state scripts ----
  const bridgeStart = async (): Promise<void> => {
    bridgeRunning = false;
    postCommands();
    post('bridge/state', { state: 'starting' });
    await wait(350);
    if (!hasProvider() && authenticated.has(ACP_PROVIDER)) {
      // No native engine: the current agent keeps its tab when connecting directly to the CLI.
      if (!isAcp()) {
        const id = 'acp:' + nextId('mock');
        currentEntry.sessionId = id;
        selectSession(id, ACP_MODELS[0]);
        conversations.changedSession(currentEntry.partner);
      }
    } else if (!hasProvider()) {
      // Like the real host: omp exits with "No models available" and the bridge fails at once, flagged for the setup panel.
      post('bridge/state', { state: 'failed', reason: 'setupRequired', message: SETUP_STDERR });
      postSetup();
      return;
    }
    post('bridge/state', { state: 'handshaking' });
    await wait(350);
    post('bridge/state', { state: 'running' });
    bridgeRunning = true;
    postCommands();
    restartRecommended = false;
    models = undefined; // a restarted engine lists its models again
    thinkingLevels = undefined;
    ensureModelAndLevel();
    postSession(false);
    postComputer();
    postBackground(); // Session scope is established before the scoped job snapshot arrives.
    postSetup();
  };

  /**
   * New credentials: a stopped omp starts by itself. A running one lists the new provider's models at once after a sign-in (live,
   * no restart), but only gets the recommendation to restart after a saved key or a sign-out (it adopts those only when it restarts).
   */
  const credentialsChanged = (kind: 'login' | 'key' | 'logout'): void => {
    if (!bridgeRunning) {
      void bridgeStart();
      return;
    }
    if (kind === 'key' || kind === 'logout') {
      restartRecommended = true;
      return;
    }
    if (models || authenticated.has(ACP_PROVIDER)) models = chatModels();
  };

  /** A sign-in ends: the provider is signed in (or not) and everyone is told. */
  const finishLogin = (provider: string | undefined, error?: string): void => {
    clearLoginTimers();
    if (error) {
      login = { state: 'failed', ...(provider ? { provider } : {}), message: error };
    } else {
      if (provider) {
        const target = STORED_UNDER[provider] ?? provider;
        authenticated.add(target);
        if (target !== ACP_PROVIDER) {
          const existing = storedAccounts.get(target) ?? [];
          const nextNum = existing.length + 1;
          seedAccount(target, nextNum === 1 ? `dev.user@${target}.example.com` : `dev.user+${nextNum}@${target}.example.com`);
        }
      }
      login = { state: 'succeeded', ...(provider ? { provider } : {}), message: 'Login completed.' };
      credentialsChanged('login');
    }
    postSetup();
  };

  /** What a sign-in of `provider` looks like to the page (see the header comment). */
  const startLogin = (provider: string): void => {
    const url = `https://auth.example.com/oauth/authorize?client_id=pomp-mock&provider=${encodeURIComponent(provider)}&state=mock-state`;
    switch (provider) {
      case ACP_PROVIDER:
        login = { state: 'running', provider };
        loginTimers.push(later(3_000, () => finishLogin(provider)));
        break;
      case 'anthropic':
        login = { state: 'running', provider, url, instructions: 'Sign in in the browser, then copy the authorization code it shows and paste it below.' };
        loginTimers.push(
          later(700, () => {
            login = { ...login, progress: 'Waiting for the authorization code', prompt: { id: `prompt-${++promptCounter}`, message: 'Paste the authorization code', placeholder: 'code#state' } };
            postSetup();
          }),
        );
        break;
      case 'github-copilot':
        login = { state: 'running', provider, url: 'https://github.com/login/device', instructions: 'Enter the device code ABCD-1234 on the page that opened.', progress: 'Waiting for authorization' };
        loginTimers.push(later(4_000, () => finishLogin(provider)));
        break;
      case 'terminal-sso':
        login = { state: 'running', provider, progress: 'Starting the sign-in' };
        loginTimers.push(later(1_200, () => finishLogin(provider, 'This provider needs a terminal: the secret must be typed in a console window (stdin is not available here).')));
        break;
      default:
        login = { state: 'running', provider, url, progress: 'Waiting for the browser' };
        loginTimers.push(later(3_000, () => finishLogin(provider)));
    }
  };

  const handleSetup = (command: SetupCommand): void => {
    const { requestId } = command;
    if ('provider' in command && command.provider === ACP_PROVIDER && command.action !== 'setModel' && command.action !== 'login' && command.action !== 'logout') {
      postSetup(requestId, 'Antigravity ACP is managed by agy.'); return;
    }
    switch (command.action) {
      case 'refresh':
        postSetup(requestId);
        break;
      case 'listProviders':
        if (opts.providers === 'slow') {
          later(3_000, () => {
            providersLoaded = true;
            postSetup(requestId);
          });
        } else {
          later(500, () => {
            providersLoaded = true;
            postSetup(requestId);
          });
        }
        break;
      case 'login': {
        if (login.state === 'running') {
          postSetup(requestId, 'Another login is already running.');
          break;
        }
        startLogin(command.provider);
        postSetup(requestId);
        break;
      }
      case 'loginConsole': {
        if (login.state === 'running') {
          postSetup(requestId, 'Another login is already running.');
          break;
        }
        const provider = command.provider;
        login = { state: 'running', ...(provider ? { provider } : {}) };
        postSetup(requestId);
        loginTimers.push(later(3_000, () => finishLogin(provider ?? 'openai')));
        break;
      }
      case 'answerPrompt': {
        const prompt = login.prompt;
        if (login.state !== 'running' || !prompt || prompt.id !== command.promptId) {
          postSetup(requestId, 'There is no such question to answer.');
          break;
        }
        if (command.value === undefined) {
          finishLogin(login.provider, 'The sign-in was cancelled.');
          postSetup(requestId);
          break;
        }
        if (command.value === 'wrong-code') {
          // Refused once: the same question comes back with a new id and a progress text.
          login = { ...login, progress: 'The code was not accepted. Paste it again.', prompt: { ...prompt, id: `prompt-${++promptCounter}` } };
          postSetup(requestId);
          break;
        }
        login = { ...login, progress: 'Checking the code', prompt: undefined };
        delete login.prompt;
        postSetup(requestId);
        loginTimers.push(later(800, () => finishLogin(login.provider)));
        break;
      }
      case 'cancelLogin':
        clearLoginTimers();
        if (login.state === 'running') login = { state: 'idle' };
        postSetup(requestId);
        break;
      case 'saveKey': {
        const provider = KEY_PROVIDERS.find((item) => item.id === command.provider);
        if (!provider) {
          postSetup(requestId, 'This provider does not accept an API key.');
          break;
        }
        const label = typeof command.label === 'string' ? command.label.trim() : undefined;
        if (label !== undefined && label.length > 40) {
          postSetup(requestId, 'The API key label is invalid.');
          break;
        }
        if (command.id) {
          const target = keys.find((item) => item.provider === provider.id && item.id === command.id);
          if (!target) {
            postSetup(requestId, 'That saved API key was not found.');
            break;
          }
          if (command.key && !/^[\x21-\x7e]{8,1024}$/.test(command.key)) {
            postSetup(requestId, 'The key must be 8 to 1024 printable characters without spaces.');
            break;
          }
          keys = keys.map((item) => {
            if (item !== target) return item;
            const next: SetupSavedKey = {
              ...item,
              ...(command.key ? { savedUtc: new Date().toISOString() } : {}),
            };
            if (label !== undefined) {
              if (label) next.label = label;
              else delete next.label;
            }
            return next;
          });
          if (command.key && target.active) credentialsChanged('key');
          postSetup(requestId);
          break;
        }
        if (!command.key || !/^[\x21-\x7e]{8,1024}$/.test(command.key)) {
          postSetup(requestId, 'The key must be 8 to 1024 printable characters without spaces.');
          break;
        }
        const firstForProvider = !keys.some((item) => item.provider === provider.id);
        const id = `k-${nextKeyId++}`;
        keys = [...keys, {
          id,
          provider: provider.id,
          envVar: provider.envVar,
          savedUtc: new Date().toISOString(),
          ...(label ? { label } : {}),
          active: firstForProvider,
        }];
        if (firstForProvider) credentialsChanged('key');
        postSetup(requestId);
        break;
      }
      case 'activateKey': {
        const providerKeys = keys.filter((item) => item.provider === command.provider);
        const target = providerKeys.find((item) => item.id === command.id);
        if (!target) {
          postSetup(requestId, 'That saved API key was not found.');
          break;
        }
        if (!target.active) {
          keys = keys.map((item) => (item.provider === command.provider ? { ...item, active: item.id === command.id } : item));
          credentialsChanged('key');
        }
        postSetup(requestId);
        break;
      }
      case 'saveLocalServer': {
        const name = command.name.trim();
        if (!name || name.length > 40 || localServers.some((item) => item.id !== command.id && item.name.toLowerCase() === name.toLowerCase())) {
          postSetup(requestId, '로컬 서버 이름이 올바르지 않습니다.');
          break;
        }
        const existing = command.id ? localServers.find((item) => item.id === command.id) : undefined;
        if (command.id && !existing) { postSetup(requestId, '그 로컬 서버를 찾을 수 없습니다.'); break; }
        const slug = name.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '') || 'server';
        let id = existing?.id ?? `local-${slug}`;
        for (let n = 2; !existing && localServers.some((item) => item.id === id); n++) id = `local-${slug}-${n}`;
        const row: SetupLocalServer = {
          id, name, address: command.address, api: command.api ?? existing?.api ?? LOCAL_SERVER_APIS[0],
          hasKey: !!command.key || !!existing?.hasKey, savedUtc: new Date().toISOString(),
          ...(existing?.shared ? { shared: true } : { status: 'online' }),
        };
        localServers = existing ? localServers.map((item) => (item.id === id ? row : item)) : [...localServers, row];
        if (existing?.shared) credentialsChanged('key');
        postSetup(requestId);
        break;
      }
      case 'removeLocalServer': {
        const removed = localServers.find((item) => item.id === command.id);
        localServers = localServers.filter((item) => item.id !== command.id);
        if (removed?.shared) credentialsChanged('key');
        postSetup(requestId);
        break;
      }
      case 'shareEnable':
        if (command.enabled) {
          if (modelShare.state === 'on' || modelShare.state === 'starting') { postSetup(requestId); break; }
          startSharing(() => postSetup(requestId));
          break;
        }
        window.clearTimeout(shareTimer);
        modelShare = { ...modelShare, state: 'off', error: null, models: null, code: null };
        postSetup(requestId);
        break;
      case 'shareConfigure': {
        const ko = opts.locale.startsWith('ko');
        if (!modelShare.addresses.some((item) => item.address === command.address)) {
          postSetup(requestId, ko ? '이 PC에 없는 주소예요.' : 'This PC has no such address.');
          break;
        }
        if (!Number.isInteger(command.port) || command.port < 1024 || command.port > 65535) {
          postSetup(requestId, ko ? '포트가 올바르지 않아요.' : 'The port is invalid.');
          break;
        }
        const moved = command.address !== modelShare.address;
        modelShare = { ...modelShare, address: command.address, port: command.port };
        if (modelShare.state === 'on' || modelShare.state === 'starting') {
          // A new address gets a new certificate: the connected PCs must connect again with a new code.
          if (moved) modelShare = { ...modelShare, clients: [] };
          startSharing(() => postSetup(requestId));
        } else postSetup(requestId);
        break;
      }
      case 'shareNewCode':
        if (modelShare.state !== 'on') {
          postSetup(requestId, opts.locale.startsWith('ko') ? '모델 공유가 켜져 있지 않아요.' : 'Model sharing is not on.');
          break;
        }
        modelShare = { ...modelShare, code: newShareCode() };
        postSetup(requestId);
        break;
      case 'shareRevoke':
        if (!modelShare.clients.some((client) => client.name === command.name)) {
          postSetup(requestId, opts.locale.startsWith('ko') ? '그 PC는 연결되어 있지 않아요.' : 'That PC is not connected.');
          break;
        }
        modelShare = { ...modelShare, clients: modelShare.clients.filter((client) => client.name !== command.name) };
        postSetup(requestId);
        break;
      case 'connectSharedModels': {
        const ko = opts.locale.startsWith('ko');
        const match = /^([a-z0-9.-]{1,253}):(\d{1,5})$/.exec(command.address);
        if (!match || Number(match[2]) < 1 || Number(match[2]) > 65535) {
          postSetup(requestId, ko ? '공유 PC 주소가 올바르지 않아요.' : 'The sharing PC address is invalid.');
          break;
        }
        if (!/^[A-Z2-7]{24}$/.test(command.code)) {
          postSetup(requestId, ko ? '연결 코드 형식이 올바르지 않아요.' : 'The connection code is malformed.');
          break;
        }
        const code = command.code;
        later(900, () => {
          // A code starting with AAAA stands for a wrong or used one; this PC's own current code connects it to itself.
          if (code.startsWith('AAAA')) {
            postSetup(requestId, ko ? '연결 코드가 맞지 않거나 이미 사용됐어요. 공유 PC에서 새 코드를 만드세요.' : 'The connection code is wrong or was already used. Create a new code on the sharing PC.');
            return;
          }
          const own = modelShare.code?.code.replace(/-/g, '') === code;
          if (own) modelShare = { ...modelShare, code: null, clients: [...modelShare.clients, { name: `PROJECT-PC${modelShare.clients.length ? `-${modelShare.clients.length + 1}` : ''}`, createdUtc: new Date().toISOString() }] };
          const address = `https://${match[1]}:${match[2]}/v1`;
          const existing = localServers.find((item) => item.address.toLowerCase() === address);
          const savedUtc = new Date().toISOString();
          if (existing) {
            localServers = localServers.map((item) => (item.id === existing.id ? { ...item, hasKey: true, shared: true, savedUtc } : item));
          } else {
            let name = 'SHARE-PC';
            for (let n = 2; localServers.some((item) => item.name.toLowerCase() === name.toLowerCase()); n++) name = `SHARE-PC-${n}`;
            localServers = [...localServers, { id: `local-${name.toLowerCase()}`, name, address, api: LOCAL_SERVER_APIS[0], hasKey: true, savedUtc, shared: true }];
          }
          credentialsChanged('key');
          postSetup(requestId);
        });
        break;
      }
      case 'removeKey': {
        const providerKeys = keys.filter((item) => item.provider === command.provider);
        if (providerKeys.length === 0) {
          postSetup(requestId, 'No saved key for this provider.');
          break;
        }
        if (!command.id && providerKeys.length > 1) {
          postSetup(requestId, 'No API key was specified to remove.');
          break;
        }
        const target = command.id ? providerKeys.find((item) => item.id === command.id) : providerKeys[0];
        if (!target) {
          postSetup(requestId, 'That saved API key was not found.');
          break;
        }
        keys = keys.filter((item) => !(item.provider === command.provider && item.id === target.id));
        if (target.active) {
          const next = keys.find((item) => item.provider === command.provider);
          if (next) keys = keys.map((item) => (item === next ? { ...item, active: true } : item));
          credentialsChanged('key');
        }
        postSetup(requestId);
        break;
      }
      case 'logout': {
        const provider = command.provider;
        const credentialId = command.credentialId;
        if (!/^[a-z0-9][a-z0-9.-]{0,63}$/.test(provider)) {
          postSetup(requestId, 'Login provider must contain 1–64 lowercase letters, digits, hyphens or dots, starting with a letter or digit.');
          break;
        }
        if (login.state === 'running') {
          postSetup(requestId, 'A provider login is running, so signing out has to wait. Finish or cancel it first.');
          break;
        }
        later(opts.logout === 'slow' ? 6_000 : 700, () => {
          if (opts.logout === 'error') {
            postSetup(requestId, 'Signing out exited with code 1 (mock failure).');
            return;
          }
          if (credentialId !== undefined && provider !== ACP_PROVIDER) {
            const list = storedAccounts.get(provider) ?? [];
            const next = list.filter((item) => item.credentialId !== credentialId);
            if (next.length === list.length) {
              postSetup(requestId, 'That account is already signed out or could not be found.');
              return;
            }
            if (next.length > 0) {
              if (!next.some((item) => item.active)) next[0] = { ...next[0]!, active: true };
              storedAccounts.set(provider, next);
            }
            else {
              storedAccounts.delete(provider);
              if (opts.logout !== 'env') authenticated.delete(provider);
            }
            if (usage) {
              const nextReports: UsageReport[] = [];
              for (const report of usage.reports) {
                if (report.provider !== provider) { nextReports.push(report); continue; }
                if (next.length === 0 && opts.logout !== 'env') continue;
                if (report.credentialIds?.length) {
                  const remainingIds = report.credentialIds.filter((id) => id !== credentialId);
                  if (remainingIds.length === 0) continue;
                  nextReports.push({
                    ...report,
                    credentialIds: remainingIds,
                    ...(report.credentialId === credentialId ? { credentialId: remainingIds[0] } : {}),
                  });
                  continue;
                }
                if (report.credentialId === credentialId) continue;
                nextReports.push(report);
              }
              usage = { ...usage, reports: nextReports };
            }
          } else {
            storedAccounts.delete(provider);
            // Every stored sign-in of the provider goes; one that has an API key or an environment variable stays authenticated ("env").
            if (opts.logout !== 'env') authenticated.delete(provider);
            if (usage) usage = { ...usage, reports: usage.reports.filter((report) => report.provider !== provider) };
          }
          if (provider === ACP_PROVIDER) {
            if (model.provider === ACP_PROVIDER) {
              model = nativeSelection.model;
              thinkingLevel = nativeSelection.thinkingLevel;
              postSession(streaming);
              postComputer();
            }
            if (models) models = chatModels();
            postSetup(requestId);
            return;
          }
          models = undefined;
          credentialsChanged('logout');
          postSetup(requestId);
        });
        break;
      }
      case 'listModels':
      case 'refreshModels':
        if (isAcp()) { postSetup(requestId); break; }
        if (!bridgeRunning) {
          postSetup(requestId, 'Not connected.');
          break;
        }
        later(opts.models === 'slow' ? 3_000 : 600, () => {
          if (opts.models === 'error') {
            modelsError = 'get_available_models timed out (mock failure).';
            postSetup(requestId, modelsError);
            return;
          }
          modelsError = undefined;
          models = chatModels().map(item => ({ ...item, thinkingLevels: modelLevels(item) }));
          postSetup(requestId);
        });
        break;
      case 'setEditorModel': {
        const chosen = command.choice === 'model' ? availableModels().find((item) => item.provider === command.provider && item.id === command.modelId) : undefined;
        if (command.choice === 'model' && (!bridgeRunning || !chosen)) {
          postSetup(requestId, bridgeRunning ? 'The selected editor model is not available (mock failure).' : 'Not connected.');
          break;
        }
        ++editorModelRevision;
        editorModel = command.choice === 'model' ? { choice: 'model', model: { provider: command.provider, id: command.modelId } } : { choice: command.choice };
        later(250, () => postSetup(requestId));
        break;
      }
      case 'setModelRole': {
        const chosen = command.choice === 'model' ? availableModels().find((item) => item.provider === command.provider && item.id === command.modelId) : undefined;
        if (command.choice === 'model' && (!bridgeRunning || !chosen)) {
          postSetup(requestId, bridgeRunning ? 'The selected role model is not available (mock failure).' : 'Not connected.');
          break;
        }
        ++editorModelRevision;
        modelRoles = {
          ...modelRoles,
          [command.role]: command.choice === 'model'
            ? { choice: 'model', model: { provider: command.provider, id: command.modelId } }
            : { choice: 'auto' },
        };
        resolveEditorModel(requestId);
        break;
      }
      case 'resolveEditorModel':
        resolveEditorModel(requestId);
        break;
      case 'setModel': {
        const chosen = chatModels().find((item) => item.provider === command.provider && item.id === command.modelId);
        if (!bridgeRunning || !chosen) {
          postSetup(requestId, bridgeRunning ? `Model not found: ${command.provider}/${command.modelId}` : 'Not connected.');
          break;
        }
        if (model.provider !== ACP_PROVIDER) nativeSelection = { model, thinkingLevel };
        model = { provider: chosen.provider, id: chosen.id, name: chosen.name };
        if (modes.get(sessionId)?.mode !== 'ultra') modes.delete(sessionId);
        ensureModelAndLevel();
        // The host answers first (still with the previous session values for a moment); session/info follows.
        postSetup(requestId);
        later(250, () => { postSession(false); postComputer(); });
        break;
      }
      case 'listThinking':
        if (!bridgeRunning) {
          postSetup(requestId, 'Not connected.');
          break;
        }
        later(250, () => {
          thinkingLevels = modelLevels(model);
          postSetup(requestId);
        });
        break;
      case 'setThinking': {
        if (!bridgeRunning || !modelLevels(model).includes(command.level)) {
          postSetup(requestId, bridgeRunning ? `Thinking level not available for this model: ${command.level}` : 'Not connected.');
          break;
        }
        thinkingLevel = command.level;
        postSetup(requestId);
        later(250, () => postSession(false));
        break;
      }
      case 'listUsage':
        usageLoading = true;
        postSetup(requestId); // answered at once; the report follows when `omp usage` is done
        later(opts.usage === 'slow' ? 6_000 : 1_200, () => {
          usageLoading = false;
          usage = opts.usage === 'error' ? { fetchedAt: new Date().toISOString(), reports: [], error: 'Usage could not be checked (mock failure).' } : buildUsage();
          postSetup();
        });
        break;
    }
  };

  const bridgeFailure = async (): Promise<void> => {
    bridgeRunning = false;
    postCommands();
    post('bridge/state', { state: 'starting' });
    await wait(300);
    post('bridge/state', { state: 'handshaking' });
    await wait(300);
    for (const [attempt, retry] of [[1, 2_000], [2, 4_000], [3, 8_000]] as const) {
      post('bridge/state', { state: 'reconnecting', attempt, nextRetryMs: retry, message: 'POMP가 예기치 않게 종료되었습니다 (코드 1)' });
      await wait(retry / 2);
    }
    post('bridge/state', { state: 'failed', message: 'POMP가 연속 3회 실패했습니다.' });
  };

  const bridgeCrashAndRecover = async (): Promise<void> => {
    await wait(3_000);
    // The omp process died mid-turn: the run just stops, the UI must cope on its own.
    abortRun(current);
    bridgeRunning = false;
    postCommands();
    post('bridge/state', { state: 'reconnecting', attempt: 1, nextRetryMs: 5_000, message: 'POMP가 종료되었습니다' });
    await wait(5_000);
    post('bridge/state', { state: 'starting' });
    await wait(500);
    post('bridge/state', { state: 'handshaking' });
    await wait(500);
    post('bridge/state', { state: 'running' });
    bridgeRunning = true;
    postCommands();
    postSession(false);
  };

  // ---- Auto-typing the scenario's first prompt (through the real composer) ----
  const autoSend = async (text: string): Promise<void> => {
    for (let attempt = 0; attempt < 100; attempt++) {
      const input = document.querySelector<ComposerInputElement>('[data-testid="composer-input"]');
      if (input && !input.disabled) {
        input.focus();
        input.setSelectionRange(0, input.value.length);
        document.execCommand('insertText', false, text);
        await new Promise((resolve) => window.setTimeout(resolve, 60));
        document.querySelector<HTMLButtonElement>('[data-testid="send"]')?.click();
        return;
      }
      await new Promise((resolve) => window.setTimeout(resolve, 100));
    }
  };

  const replay = (truncated = false, messages: HostMessage[] = REPLAY_FIXTURE): void => {
    post('chat/replayBegin', { truncated });
    if (messages === REPLAY_FIXTURE || messages === TEAM_TRANSCRIPT_FIXTURE || messages === REVIEWER_TRANSCRIPT_FIXTURE) {
      // These fixtures represent saved turns: only their user and lead entries are message-action targets.
      forgetTargets(currentEntry.sessionId);
      transcripts.set(currentEntry.id, []);
      let promptId = '';
      let answer: SessionHistoryMessage | undefined;
      for (const frame of messages) {
        deliver(frame);
        if (frame.type === 'chat/turnStarted') {
          const input = frame.payload;
          promptId = input.promptId;
          const user = { role: 'user' as const, text: input.text ?? '' };
          originalInputs.set(user, { text: user.text, includeEditorContext: false, attachments: input.attachments, clientMessageId: promptId });
          recordMessage(user, promptId, promptId);
        } else if (frame.type === 'chat/assistantStart') {
          answer = { role: 'assistant', text: '' };
          recordMessage(answer, frame.payload.messageId, promptId);
        } else if (frame.type === 'chat/assistantDelta' && answer && frame.payload.kind === 'text') answer.text += frame.payload.delta;
      }
    } else messages.forEach(deliver);
    post('chat/replayEnd', {});
  };
  const fixtureTeamId = urlParams.get('teamTranscript') === '1' ? 'feature-dev' : null;
  const fixtureEntries = new Map<string, HostMessage[]>();
  const replaySession = (entry: SessionEntry, limit = 4): void => {
    const fixture = fixtureEntries.get(entry.id);
    if (fixture) return replay(false, fixture);
    forgetTargets(entry.sessionId);
    const messages = transcripts.get(entry.id) ?? [];
    post('chat/replayBegin', { truncated: messages.length > limit });
    let promptId = '';
    for (let i = 0; i < Math.min(limit, messages.length); i++) {
      const message = messages[i]!;
      if (message.role === 'user') {
        if (promptId) post('chat/turnEnd', { promptId, status: 'completed' });
        promptId = nextId('replay-prompt');
        const input = originalInputs.get(message);
        post('chat/turnStarted', { promptId, text: message.text, attachments: input?.attachments, requestFiles: message.requestFiles });
        post('chat/messageTarget', targetMessage(message, i, promptId, promptId));
      } else {
        const messageId = nextId('replay-message');
        post('chat/assistantStart', { messageId });
        post('chat/messageTarget', targetMessage(message, i, messageId, promptId));
        post('chat/assistantDelta', { messageId, kind: 'text', delta: message.text });
        post('chat/assistantEnd', { messageId, stopReason: 'stop' });
      }
    }
    if (promptId) post('chat/turnEnd', { promptId, status: 'completed' });
    for (const frame of relayFrames.get(entry.sessionId ?? '') ?? []) deliver(frame);
    post('chat/replayEnd', {});
  };

  /** session/new, or a tab's new conversation for `partner` (conversation/tab). Answers with exactly one session/newResult. */
  const newConversation = (requestId: string | undefined, partner?: ConversationPartner, acp?: SetupModel): void => {
    if (sessionChanging) {
      post('session/newResult', { requestId, status: 'failed', message: 'A session operation is still running.' });
      return;
    }
    if (opts.newSession !== 'completed') {
      // The real host answers exactly once; on failure / veto nothing changes on the omp side.
      post('session/newResult', { requestId, status: opts.newSession, message: opts.newSession === 'failed' ? 'Could not start a new session: mock failure' : 'An extension cancelled the new session.' });
      return;
    }
    const prevId = sessionId;
    const prevPartner = partner ?? conversations.tabs.current() ?? { kind: 'agent' as const, id: 'pomp' };
    const prevTitle = sessionName || currentEntry.name || currentEntry.title;
    const sibling = streaming || !!current?.waiting.size || work.isPlanRunning(sessionId);
    const samePartner = prevPartner.kind === (conversations.tabs.current()?.kind ?? 'agent') && prevPartner.id === conversations.tabs.current()?.id;
    if (sibling && samePartner) {
      const capError = ensureBgCapacity();
      if (capError) {
        post('session/newResult', { requestId, status: 'failed', message: capError });
        return;
      }
      demoteCurrentToBg(prevId, prevPartner, prevTitle);
    }
    current = null;
    const acpId = acp ? 'acp:' + nextId('mock') : undefined;
    currentEntry = { id: acpId ?? nextId('mock-entry-new'), sessionId: acpId ?? nextId('mock-session-new'), title: '', modifiedUtc: new Date().toISOString(), visitedUtc: new Date().toISOString(), messageCount: 0, current: true, partner: partner ?? conversations.tabs.current() };
    selectSession(currentEntry.sessionId!, acp);
    mockTools.resetConversation(sessionId); postComputer();
    conversations.changedSession(partner, sibling);
    sessionName = undefined;
    transcripts.set(currentEntry.id, []);
    touchSession();
    tokens = 0;
    postSession(false);
    knowledge.snapshot();
    post('session/newResult', { requestId, status: 'completed' });
    const fixture = !fixtureTeamId ? undefined : partner?.kind === 'team' && partner.id === fixtureTeamId ? TEAM_TRANSCRIPT_FIXTURE
      : partner?.kind === 'agent' && partner.id === 'reviewer-strict' ? REVIEWER_TRANSCRIPT_FIXTURE : undefined;
    if (fixture && !Array.from(fixtureEntries.values()).includes(fixture)) {
      fixtureEntries.set(currentEntry.id, fixture);
      replay(false, fixture);
    }
    postHistory();
  };

  const handleMessageAction = (command: UiToHost['chat/messageAction']): void => {
    const fail = () => post('chat/messageActionResult', { requestId: command.requestId, ok: false,
      error: opts.locale.startsWith('ko') ? '현재 세션에서 이 작업을 할 수 없어요.' : 'This action is not available in the current session.' });
    if (command.action === 'continue') {
      if (!bridgeRunning || sessionChanging || streaming || command.sessionId !== sessionId || stoppedTurn?.sessionId !== sessionId
        || command.promptId !== stoppedTurn.promptId) return fail();
      startTurn({ clientMessageId: nextId('continue'), text: opts.locale.startsWith('ko') ? '중단한 작업을 이어서 진행해 주세요.' : 'Continue the interrupted task.', includeEditorContext: false }, opts.scenario, true);
      post('chat/messageActionResult', { requestId: command.requestId, ok: true });
      return;
    }
    const selected = messageTargets.get(command.bubbleId);
    if (!bridgeRunning || sessionChanging || !selected || command.role !== selected.target.role
      || command.sessionId !== sessionId || selected.target.sessionId !== sessionId) return fail();
    if (command.action === 'cancel') {
      if (!streaming || !current || current.aborted || !command.promptId || command.promptId !== current.promptId
        || command.promptId !== selected.target.promptId) return fail();
      stopTurn();
    } else {
      const messages = transcripts.get(currentEntry.id)!;
      const index = messages.indexOf(selected.message);
      if (streaming || index < 0 || command.entryId !== selected.target.entryId || opts.newSession !== 'completed') return fail();
      let userIndex = index;
      while (userIndex >= 0 && messages[userIndex]?.role !== 'user') userIndex--;
      const rewind = command.action === 'rewind';
      const retry = command.action === 'retry';
      const branch = rewind || retry;
      if (branch && userIndex < 0) return fail();
      const prefix = messages.slice(0, branch ? userIndex : index + 1);
      newConversation(undefined, currentEntry.partner);
      transcripts.set(currentEntry.id, prefix);
      currentEntry.messageCount = prefix.length;
      currentEntry.title = prefix[0]?.text.slice(0, 120) ?? '';
      replaySession(currentEntry, prefix.length);
      postHistory();
      if (retry) {
        const user = messages[userIndex]!;
        startTurn({ ...(originalInputs.get(user) ?? { text: user.text, requestFiles: user.requestFiles, includeEditorContext: false }),
          clientMessageId: nextId('retry') }, opts.scenario, true);
      }
      const original = rewind ? messages[userIndex] : undefined;
      post('chat/messageActionResult', { requestId: command.requestId, ok: true, ...(original ? {
        rewindText: original.text, rewindRequestFiles: original.requestFiles, rewindAttachments: originalInputs.get(original)?.attachments,
      } : {}) });
      return;
    }
    post('chat/messageActionResult', { requestId: command.requestId, ok: true });
  };

  const handleHistory = async (command: SessionHistoryCommand): Promise<void> => {
    const { requestId } = command;
    const mutating = command.action === 'switch' || command.action === 'rename' || command.action === 'compact' || command.action === 'delete';
    const ko = opts.locale.startsWith('ko');
    // Like the real host (PompSession.History): /compact is told in the chat when it starts, ends and fails; a failed rename too.
    const refuse = (message: string): void => {
      if (command.action === 'switch') post('session/newResult', { requestId, status: 'failed', message });
      postHistory(requestId, message);
      if (command.action === 'compact') post('chat/notice', { level: 'warning', message: (ko ? '컨텍스트를 압축하지 못했어요: ' : 'The context could not be compacted: ') + message });
      if (command.action === 'rename' && !command.id) post('chat/notice', { level: 'warning', message: (ko ? '대화 이름을 바꾸지 못했어요: ' : 'The conversation could not be renamed: ') + message });
    };
    if (mutating && (!bridgeRunning || sessionChanging || (command.action !== 'switch' && (streaming || !!current?.waiting.size)))) {
      refuse(!bridgeRunning ? 'Not connected.' : 'Finish the current response, approval or session operation before changing sessions.');
      return;
    }
    const mode = command.action === 'switch' ? opts.switchSession : command.action === 'refresh' || command.action === 'delete' ? 'ok' : opts[command.action];
    if (mutating) sessionChanging = true;
    try {
      if (command.action === 'compact') post('chat/notice', { level: 'info', message: ko ? '컨텍스트 압축 중' : 'Compacting context' });
      await wait(opts.sessions === 'slow' || mode === 'slow' ? 3_000 : command.action === 'compact' ? 1_200 : 180);
      if (opts.sessions === 'error' || mode === 'error') {
        refuse(`Session ${command.action} failed (mock failure).`);
        return;
      }
      switch (command.action) {
        case 'refresh':
          postHistory(requestId);
          break;
        case 'preview': {
          const entry = sessions.find((item) => item.id === command.id);
          if (!entry) {
            postHistory(requestId, 'The session entry was not found. Refresh the list and try again.');
            break;
          }
          const messages = transcripts.get(entry.id) ?? [];
          post('session/historyState', {
            ...historyState(requestId),
            preview: { id: entry.id, messages: messages.slice(0, 6).map((message) => ({ ...message })), truncated: messages.length > 6 },
          });
          break;
        }
        case 'messages': {
          if (command.sessionId !== sessionId) {
            postHistory(requestId, 'The current session changed. Refresh before reading its history.');
            break;
          }
          const messages = transcripts.get(currentEntry.id) ?? [];
          const offset = command.cursor === undefined ? 0 : /^\d{1,8}$/.test(command.cursor) ? Number(command.cursor) : -1;
          if (offset < 0 || offset > messages.length) {
            postHistory(requestId, 'The message cursor is invalid. Start again from the first page.');
            break;
          }
          const end = Math.min(offset + 40, messages.length);
          post('session/historyState', {
            ...historyState(requestId), sessionId, messages: messages.slice(offset, end).map((message) => ({ ...message })),
            ...(end < messages.length ? { nextCursor: String(end) } : {}), totalMessages: messages.length,
          });
          break;
        }
        case 'delete': {
          const entry = sessions.find(item => item.id === command.id);
          if (command.root !== MOCK_ROOT || !entry || entry.sessionId !== command.sessionId) { postHistory(requestId, opts.locale.startsWith('ko') ? '선택한 대화가 바뀌었어요.' : 'The selected conversation changed.'); break; }
          if (entry.id === currentEntry.id) {
            if (entry.messageCount === 0 && !entry.name?.trim()) { postHistory(requestId); break; }
            currentEntry = { id: nextId('mock-entry-new'), sessionId: nextId('mock-session-new'), title: '', modifiedUtc: new Date().toISOString(), messageCount: 0, current: true, partner: entry.partner };
            sessionId = currentEntry.sessionId!;
            mockTools.resetConversation(sessionId); postComputer(); conversations.changedSession(entry.partner); sessionName = undefined;
            transcripts.set(currentEntry.id, []); tokens = 0; touchSession(); postSession(false); knowledge.snapshot();
          }
          sessions = sessions.filter(item => item.id !== entry.id); transcripts.delete(entry.id); if (entry.sessionId) { takeFromBg(entry.sessionId); conversations.tabs.forget(entry.sessionId); }
          postHistory(requestId); break;
        }
        case 'rename': {
          const name = command.name.trim();
          if (!name || command.name.length > 120 || /[\x00-\x1f\x7f]/.test(command.name)) {
            refuse('The session name must be 1 to 120 characters without control characters.');
            break;
          }
          if (command.id) {
            const entry = sessions.find(item => item.id === command.id);
            if (command.root !== MOCK_ROOT || !entry || entry.sessionId !== command.sessionId) {
              postHistory(requestId, ko ? '선택한 대화가 바뀌었어요.' : 'The selected conversation changed.');
              break;
            }
            entry.name = name;
            entry.title = name;
            entry.modifiedUtc = new Date().toISOString();
            if (entry.id === currentEntry.id) {
              sessionName = name;
              touchSession();
              postSession(false);
            }
            postHistory(requestId);
            break;
          }
          sessionName = name;
          currentEntry.name = name;
          currentEntry.title = name;
          touchSession();
          postSession(false);
          postHistory(requestId);
          break;
        }
        case 'compact': {
          if (command.instructions !== undefined && command.instructions.length > 2000) {
            refuse('Compaction instructions must be at most 2000 characters.');
            break;
          }
          const before = tokens;
          tokens = Math.floor(tokens * 0.35);
          touchSession();
          postSession(false);
          postHistory(requestId);
          post('chat/notice', { level: 'info', message: ko ? `컨텍스트를 압축했어요: ${before.toLocaleString('en-US')} → ${tokens.toLocaleString('en-US')} 토큰` : `Context compacted: ${before.toLocaleString('en-US')} → ${tokens.toLocaleString('en-US')} tokens` });
          break;
        }
        case 'switch': {
          const entry = sessions.find((item) => item.id === command.id || item.sessionId === command.id);
          if (command.root !== MOCK_ROOT || !entry?.sessionId) {
            refuse('The session entry is no longer available in this workspace.');
            break;
          }
          const prevId = sessionId;
          const prevPartner = conversations.tabs.current() ?? { kind: 'agent' as const, id: 'pomp' };
          const prevTitle = sessionName || currentEntry.name || currentEntry.title;
          const targetPartner = entry.partner ?? prevPartner;
          const samePartner = prevPartner.kind === targetPartner.kind && prevPartner.id === targetPartner.id;
          const sibling = streaming || !!current?.waiting.size || work.isPlanRunning(prevId);
          const swappingLiveBg = bgSessions.get(entry.sessionId)?.isLive === true;
          if (sibling && samePartner && prevId !== entry.sessionId) {
            if (!swappingLiveBg) {
              const capError = ensureBgCapacity();
              if (capError) { refuse(capError); break; }
            }
            demoteCurrentToBg(prevId, prevPartner, prevTitle);
          }
          takeFromBg(entry.sessionId);
          current = runs.get(entry.sessionId) ?? null;
          currentEntry = entry;
          selectSession(entry.sessionId);
          // Like the real host (PompSession.History): a completed switch also answers the page's pending new-session request.
          post('session/newResult', { requestId, status: 'completed' });
          mockTools.resetConversation(sessionId); postComputer();
          conversations.changedSession(targetPartner, sibling);
          sessionName = entry.name;
          tokens = contextTokens.get(sessionId) ?? (entry.messageCount ?? 0) * 145;
          entry.visitedUtc = new Date().toISOString();
          postSession(current !== null);
          knowledge.snapshot();
          if (current) {
            post('chat/replayBegin', { truncated: false });
            for (const frame of current.frames) {
              if ((frame.type === 'dialog/request' || frame.type === 'permission/request') && !current.waiting.has(frame.payload.requestId)) continue;
              deliver(frame);
            }
            post('chat/replayEnd', {});
          } else replaySession(entry);
          postHistory(requestId);
          break;
        }
      }
    } finally {
      if (mutating) sessionChanging = false;
    }
  };

  let problemItems: HostToUi['workspace/problemsState']['items'] = new URLSearchParams(window.location.search).get('problems') === '1' ? [
    { id: 'mock-agent', source: 'agent', severity: 'warning', code: 'REVIEW', message: 'Null access after cancellation', path: MOCK_ROOT + '/src/Worker.cs', line: 42 },
    { id: 'mock-error', source: 'compiler', severity: 'error', code: 'CS0103', message: "The name 'result' does not exist", path: MOCK_ROOT + '/src/Worker.cs', line: 17 },
    { id: 'mock-warning', source: 'compiler', severity: 'warning', code: 'CS8602', message: 'Possible null reference', path: MOCK_ROOT + '/src/Service.cs', line: 9 },
  ] : [];
  const postProblems = () => post('workspace/problemsState', { root: MOCK_ROOT, items: problemItems, truncated: false, updatedUtc: new Date().toISOString() });
  // This conversation's hook runtime (workspace/hooksState): the listening switch and the run history of the hook scripts.
  let projectHooksEnabled = true;
  let projectHookRuns = [{ id: 'hook-run-1', name: 'format-on-save', event: 'onFileSave', path: 'src/Program.cs', status: 'exited', createdUtc: '2026-10-11T05:02:00Z' }, { id: 'hook-run-2', name: 'verify-build', event: 'onBuild', path: '', status: 'failed', createdUtc: '2026-10-11T04:47:00Z', error: 'exit code 1' }];
  const postProjectHooks = () => post('workspace/hooksState', { root: MOCK_ROOT, sessionId, enabled: projectHooksEnabled, running: false, attempts: 2, skipped: 0, message: '', history: projectHookRuns });
  let interactive: HostToUi['workspace/interactiveState'] = { root: MOCK_ROOT, sessionId, enabled: new URLSearchParams(window.location.search).get('interactive') === '1', supported: new URLSearchParams(window.location.search).get('interactiveSupported') === '1', connected: true, state: 'empty' };
  const postInteractive = (requestId?: string) => {
    if (interactive.sessionId !== sessionId) interactive = { ...interactive, sessionId, state: 'empty', terminalId: undefined, generation: undefined, command: undefined, shell: undefined, exitCode: undefined, output: '', totalCharacters: 0, outputStart: 0, sequence: 0 };
    post('workspace/interactiveState', { ...interactive, requestId });
  };
  const handleInteractive = (command: UiToHost['workspace/interactive']) => {
    if (command.root !== MOCK_ROOT || command.sessionId !== sessionId || !interactive.enabled || !interactive.supported) return;
    if (interactive.sessionId !== sessionId) postInteractive();
    if (command.action === 'start' && !['starting', 'running', 'closing'].includes(interactive.state)) {
      const output = 'PS> ' + String.fromCharCode(13, 10);
      interactive = { ...interactive, state: 'running', terminalId: nextId('terminal'), generation: nextId('generation'), exitCode: undefined, shell: 'pwsh', command: command.command ?? '', output, outputStart: 0, totalCharacters: output.length, sequence: (interactive.sequence ?? 0) + 1 };
    } else if (command.action !== 'status') {
      if (command.terminalId !== interactive.terminalId || command.generation !== interactive.generation) return;
      if (command.action === 'stop') interactive = { ...interactive, state: 'exited', exitCode: 0, sequence: (interactive.sequence ?? 0) + 1 };
      else if (command.action === 'input' && interactive.state === 'running') {
        const data = command.data ?? ''; if (data.length > 4096 || data.includes(String.fromCharCode(0))) return;
        const totalCharacters = (interactive.totalCharacters ?? 0) + data.length;
        const output = ((interactive.output ?? '') + data).slice(-32768);
        interactive = { ...interactive, output, outputStart: totalCharacters - output.length, totalCharacters, sequence: (interactive.sequence ?? 0) + 1 };
      }
    }
    postInteractive(command.requestId);
  };
  let approvalMode: ApprovalMode = 'alwaysAsk';
  let questionsEnabled = true;
  let editorFollow: HostToUi['host/editorFollow'] = { live: false, bookmarks: false };
  const postHello = (): void => {
    post('host/hello', { version: '0.3.0-mock', vsVersion: '17.12 (mock)', locale: opts.locale, includeEditorContextByDefault: true, workTargets: true, composerPredictions: new URLSearchParams(window.location.search).get('composerPredictions') === '1', wordCompletion: new URLSearchParams(window.location.search).get('wordCompletion') !== '0', autoExpandThinking: new URLSearchParams(window.location.search).get('autoExpandThinking') === '1', approvalMode, questionsEnabled, shortcuts: { ...DEFAULT_SHORTCUTS } });
  };

  const sent: unknown[] = [];
  window.pompMockHost = { emit: message => {
    if (message.type === 'bridge/state') bridgeRunning = message.payload.state === 'running';
    // Refreshes and history edits operate on the same snapshot as externally scripted job updates.
    if (message.type === 'workspace/backgroundState' && message.payload.root === MOCK_ROOT &&
        (message.payload.state !== 'live' || message.payload.sessionId === sessionId)) backgroundBySession.set(sessionId, message.payload);
    deliver(message);
  }, replay, sent, knowledge, automation: { runs: mockRuns, push: () => postHooks() } };

  const onReady = (): void => {
    if (ready) return;
    ready = true;
    // The real host replays everything queued before ui/ready, starting with host/hello.
    postHello();
    post('host/editorFollow', editorFollow);
    post('theme/changed', {
      kind: opts.theme,
      colors: opts.theme === 'light' ? LIGHT : DARK,
      fontFamily: 'Segoe UI',
      fontSizePx: 12,
    });
    backlog.splice(0).forEach(deliver);
    mockTools.snapshot();
    conversations.snapshot();
    postSetup(); // the real host posts the setup state after ui/ready as well
    remote.snapshot(); // and the messenger connections
    postCommands();
    postAgents();
    knowledge.snapshot();
    advisors.snapshot();
    postComputer();
    postDictation();
    postBackground();
    postProblems();
    postProjectHooks();
    work.snapshot();
    postInteractive();
    // The real host sends engine/info at every engine start and in the ui/ready snapshot.
    if (opts.engine === 'bundled') post('engine/info', { source: 'bundled', version: '18.20.0', verified: true, expectedVersion: '18.20.0' });
    else if (opts.engine === 'settings') post('engine/info', { source: 'settings', version: '18.9.0', verified: false, expectedVersion: '18.20.0', path: 'D:\\tools\\omp-next\\omp.exe' });
    else if (opts.engine === 'installed') post('engine/info', { source: 'installed', version: '18.4.1', verified: false, path: 'C:\\Users\\dev\\AppData\\Local\\omp\\omp.exe' });
    postHistory(undefined, opts.sessions === 'error' ? 'The session list could not be read (mock failure).' : undefined);
    if (new URLSearchParams(window.location.search).get('taskApproval') === '1') post('permission/request', {
      requestId: nextId('task-approval'), source: 'ompApproval', kind: 'other', toolName: 'task', title: 'Allow tool: task',
      message: 'Allow tool: task\nBatch agents: task, scout\nTask:\nUpdate the composer\n+1 more task',
      tasks: [{ agent: 'task', task: 'Update the composer and add regression coverage.' }, { agent: 'scout', task: 'Inspect the composer and report wrapping and scrolling behavior.' }],
    });
    if (new URLSearchParams(window.location.search).get('knowledgeDraft') === '1') knowledge.draft();
    // ?attachments=N puts N files in the basket to check its table with thousands of rows.
    const seededFiles = Math.max(0, Math.min(10000, Number(new URLSearchParams(window.location.search).get('attachments')) || 0));
    if (seededFiles) post('composer/prefill', { files: Array.from({ length: seededFiles }, (_, i) => { const path = `src/Module${String(i % 50).padStart(2, '0')}/File${String(i + 1).padStart(5, '0')}.cs`; return { path, fullPath: MOCK_ROOT + '\\' + path.replaceAll('/', '\\') }; }) });
    // ?requestFiles=1 stages a whole-file request without sending; existing attachment fixtures stay separate.
    if (new URLSearchParams(window.location.search).get('requestFiles') === '1')
      post('composer/prefill', { requestFiles: WORKSPACE_FILES.slice(0, 3).map(({ path, fullPath }) => ({ path, fullPath })), send: true });

    const { scenario } = opts;
    if (scenario === 'failed') {
      void bridgeFailure();
      return;
    }
    void (async () => {
      await bridgeStart();
      // The host posts the automation state once shortly after the window starts (about 15 s there), so the Work badge counts the runs
      // that need the user before Automation is ever shown.
      window.setTimeout(() => postHooks(), 300);
      const replayOption = new URLSearchParams(window.location.search).get('replay');
      replay(replayOption === 'truncated', replayOption ? REPLAY_FIXTURE : relayFrames.get(sessionId) ?? []);
      if (scenario === 'reconnect') void bridgeCrashAndRecover();
      if (scenario !== 'idle' && scenario !== 'setup' && opts.autosend) {
        await wait(300);
        await autoSend(PROMPT);
      }
    })();
  };

  const bridge = {
    postMessage(message: unknown): void {
      sent.push(message);
      const { type, payload } = (message ?? {}) as { type?: string; payload?: Record<string, unknown> };
      if (type && !(type === 'workspace/problems' && payload?.action === 'solve') &&
        (work.handle(type, payload) || mockTools({ type, payload }) || conversations.handle(type, payload))) return;
      switch (type) {
        case 'ui/ready':
          onReady();
          break;
        case 'ui/editorFollow': {
          const command = payload as unknown as UiToHost['ui/editorFollow'];
          editorFollow = { ...editorFollow, live: command.live ?? editorFollow.live, bookmarks: command.bookmarks ?? editorFollow.bookmarks };
          post('host/editorFollow', { ...editorFollow, requestId: command.requestId });
          break;
        }
        case 'workspace/trust': {
          const { requestId, action, root, path, fingerprint } = payload as unknown as UiToHost['workspace/trust'];
          const config = 'mock-mcp-config-1';
          const files = [{ path: '.mcp.json', kind: 'mcp' }];
          let error: string | undefined;
          if (action !== 'refresh' && root !== MOCK_ROOT) error = 'The workspace changed.';
          else if (action === 'trust' && fingerprint !== config) error = 'The configuration changed.';
          else if (action === 'open') error = files.some(file => file.path === path) ? 'Opening this file requires Visual Studio.' : 'The file is not listed.';
          const trusted = action === 'trust' && !error;
          post('workspace/trustState', { requestId, root: MOCK_ROOT, required: true, trusted, files, fingerprint: config, error });
          if (trusted && !bridgeRunning) void bridgeStart();
          break;
        }
        case 'workspace/hooks': {
          const command = payload as unknown as UiToHost['workspace/hooks'];
          if (command.action === 'enable') projectHooksEnabled = command.enabled === true;
          if (command.action === 'clear' && command.root === MOCK_ROOT && command.sessionId === sessionId)
            projectHookRuns = projectHookRuns.filter(row => !command.ids?.includes(row.id));
          postProjectHooks(); break;
        }
        case 'workspace/problems': {
          const command = payload as unknown as UiToHost['workspace/problems'];
          if (command.action === 'solve') {
            const chosen = chatModels().find(item => item.provider === command.provider && item.id === command.modelId);
            if (!chosen || command.root !== MOCK_ROOT || command.sessionId !== sessionId || !resolveRoles(mockRoles).has(command.agent) ||
                command.thinkingLevel && !modelLevels(chosen).includes(command.thinkingLevel)) {
              post('workspace/problemsReply', { requestId: command.requestId, ok: false, error: opts.locale.startsWith('ko') ? '에이전트 요청에 실패했어요.' : 'The agent request failed.' });
              break;
            }
            const id = nextId(chosen.provider === ACP_PROVIDER ? 'acp:problem' : 'mock-problem');
            const partner = { kind: 'agent' as const, id: command.agent };
            sessions.unshift({ id, sessionId: id, partner, title: command.text.split('\n')[0], modifiedUtc: new Date().toISOString(), messageCount: 1 });
            selections.set(id, { model: chosen, thinkingLevel: command.thinkingLevel ?? modelLevels(chosen)[0] ?? 'off' });
            transcripts.set(id, [{ role: 'user', text: command.text, truncated: false }]);
            conversations.tabs.add(id, partner);
            post('workspace/problemsReply', { requestId: command.requestId, ok: true, sessionId: id });
            break;
          }
          const item = problemItems.find(item => item.id === command.id);
          const ok = command.action === 'refresh' || !!item && (command.action === 'open' || item.source === 'agent');
          if (ok && command.action === 'dismiss') problemItems = problemItems.filter(item => item.id !== command.id);
          post('workspace/problemsReply', { requestId: command.requestId, ok, ...(!ok ? { error: opts.locale.startsWith('ko') ? '문제를 찾지 못했어요.' : 'Problem not found.' } : {}) });
          postProblems(); break;
        }
        case 'workspace/background':
          handleBackground(payload as unknown as UiToHost['workspace/background']);
          break;
        case 'workspace/interactive':
          handleInteractive(payload as unknown as UiToHost['workspace/interactive']);
          break;
        case 'composer/predict': {
          const { requestId } = payload as unknown as UiToHost['composer/predict'];
          window.setTimeout(() => post('composer/prediction', { requestId, text: opts.locale.startsWith('ko') ? ' 구현해 줘.' : ' and add a regression test.' }), 60);
          break;
        }
        case 'chat/messageAction':
          handleMessageAction(payload as unknown as UiToHost['chat/messageAction']);
          break;
        case 'chat/send':
          startTurn(payload as unknown as UiToHost['chat/send'], opts.scenario);
          break;
        case 'chat/steer':
          steerTurn(payload as unknown as UiToHost['chat/steer']);
          break;
        case 'btw/ask':
          askBtw(payload as unknown as UiToHost['btw/ask']);
          break;
        case 'btw/cancel': {
          const { recordId } = payload as unknown as UiToHost['btw/cancel'];
          if (btwActive && (!recordId || recordId === btwActive)) settleBtw('cancelled');
          break;
        }
        case 'chat/stop':
          stopTurn();
          break;
        case 'workspace/findFiles': {
          const { requestId, query, limit = 30 } = payload as unknown as UiToHost['workspace/findFiles'];
          const matches = MENTION_FILES.filter((file) => file.path.toLowerCase().includes(query.toLowerCase()));
          window.setTimeout(() => post('workspace/files', { requestId, files: matches.slice(0, limit), truncated: matches.length > limit }), 60);
          break;
        }
        case 'workspace/countDraftTokens': {
          const request = payload as unknown as UiToHost['workspace/countDraftTokens'];
          const tokens = knowledge.selectedTokens() + Math.ceil(request.text.length / 3) + 40 * ((request.attachments?.length ?? 0) + (request.requestFiles?.length ?? 0));
          window.setTimeout(() => post('workspace/tokenCount', { requestId: request.requestId, root: request.root, modelId: request.modelId, provider: request.provider, tokens, method: tokens ? 'byte-estimate' : 'empty', estimated: tokens > 0 }), 60);
          return;
        }
        case 'workspace/countBasketTokens': {
          const { requestId, includeEditorContext, attachments = [], requestFiles = [] } = payload as unknown as UiToHost['workspace/countBasketTokens'];
          const editorContext = includeEditorContext ? 650 : 0;
          const files = 180 * attachments.length;
          window.setTimeout(() => post('workspace/basketTokens', { requestId, ok: true, tokens: files + editorContext + 40 * requestFiles.length, editorContext, attachments: files }), 60);
          break;
        }
        case 'workspace/pickFiles': {
          const { requestId } = payload as unknown as UiToHost['workspace/pickFiles'];
          window.setTimeout(() => post('workspace/files', { requestId, files: WORKSPACE_FILES.slice(0, 2), truncated: false }), 120);
          break;
        }
        case 'chat/relayApproval': {
          const command = payload as unknown as UiToHost['chat/relayApproval'];
          const { requestId, relayId, approvalId, sourceSessionId, sessionId: tab, root } = command;
          const response = { requestId, relayId, approvalId, sourceSessionId, sessionId: tab };
          const live = relayApprovals.get(approvalId);
          if (!live || root !== MOCK_ROOT || sourceSessionId !== sessionId || live.source !== sessionId || live.tab !== tab || live.relayId !== relayId) {
            post('chat/relayApprovalReply', { ...response, ok: false, error: 'stale' });
          } else if (command.action === 'inspect') {
            post('chat/relayApprovalReply', { ...response, ok: true, permission: { ...live.request, requestId: approvalId } });
          } else if (command.action === 'respond' && (command.decision === 'allow' || command.decision === 'deny' ||
              (live.request.canRemember !== false && (command.decision === 'allowForSession' || command.decision === 'alwaysAllow')))) {
            live.answer(command.decision);
            post('chat/relayApprovalReply', { ...response, ok: true });
          } else post('chat/relayApprovalReply', { ...response, ok: false, error: 'Invalid decision.' });
          break;
        }
        case 'permission/respond': {
          const { requestId, decision, note } = payload as unknown as UiToHost['permission/respond'];
          permissionWaiters.get(requestId)?.({ decision, note });
          break;
        }
        case 'dialog/respond': {
          const response = payload as unknown as UiToHost['dialog/respond'];
          dialogWaiters.get(response.requestId)?.(response);
          break;
        }
        case 'session/history':
          void handleHistory(payload as unknown as SessionHistoryCommand).catch((error: unknown) => console.error('[mock host] history', error));
          break;
        case 'session/mode': {
          const cmd = payload as unknown as UiToHost['session/mode'];
          if (!bridgeRunning || cmd.sessionId !== sessionId || streaming) {
            post('session/modeResult', { requestId: cmd.requestId, ok: false, error: 'This session cannot change reasoning mode.' });
            break;
          }
          const mode: SessionMode = { ...normalMode, mode: cmd.mode };
          if (cmd.mode === 'ultra') {
            mode.ultraWorker = cmd.ultraWorker;
            mode.ultraThinking = cmd.ultraThinking;
            mode.ultraWorkers = cmd.ultraWorkers;
          } else if (cmd.mode === 'persistent') {
            mode.persistentThinking = cmd.persistentThinking;
            mode.durationMinutes = cmd.maxMinutes;
            mode.phase = 'ready';
            if (cmd.restoreMode) restoreAfterTurn.set(mode, modes.get(sessionId) ?? normalMode);
          }
          modes.set(sessionId, mode);
          post('session/modeResult', { requestId: cmd.requestId, ok: true });
          postSession(false);
          break;
        }
        case 'session/new':
          newConversation(((payload ?? {}) as Partial<UiToHost['session/new']>).requestId, conversations.tabs.current(), isAcp() ? model : undefined);
          break;
        case 'conversation/tab': {
          const command = payload as unknown as UiToHost['conversation/tab'];
          if (command.action === 'reorder') {
            if (command.sessionId && command.targetSessionId) {
              conversations.tabs.reorder(command.sessionId, command.targetSessionId, command.after === true);
              post('conversation/tabReply', { requestId: command.requestId, ok: true });
            } else {
              post('conversation/tabReply', { requestId: command.requestId, ok: false, error: 'Invalid tab target.' });
            }
            break;
          }
          if (command.action === 'stop') {
            const targetId = command.sessionId;
            const bg = targetId ? bgSessions.get(targetId) : undefined;
            if (bg) { bg.manuallyStopped = true; bg.completedUnseen = false; }
            const run = targetId ? runs.get(targetId) : undefined;
            if (run && targetId) {
              abortRun(run);
              runs.delete(targetId);
              if (bg) scheduleBgReap(targetId);
            }
            conversations.tabs.publish();
            post('conversation/tabReply', { requestId: command.requestId, ok: true });
            break;
          }
          if (command.action === 'close') {
          const targetId = command.sessionId;
          const isActive = targetId === sessionId;
          const openIds = conversations.tabs.openIds();
          if (!targetId || !openIds.includes(targetId) || openIds.length === 1) {
              if (command.switching) post('session/newResult', { requestId: command.requestId, status: 'failed', message: 'The last tab cannot be closed.' });
              else post('conversation/tabReply', { requestId: command.requestId, ok: false, error: 'The last tab cannot be closed.' });
              break;
            }
            const closingEntry = sessions.find(item => item.sessionId === targetId);
            const closingPartner = closingEntry?.partner;
            if (closingPartner) {
              for (const [bgId, bg] of [...bgSessions.entries()]) {
                if (bg.partner.kind === closingPartner.kind && bg.partner.id === closingPartner.id) {
                  const bgRun = runs.get(bgId);
                  if (bgRun) { abortRun(bgRun); runs.delete(bgId); }
                  takeFromBg(bgId);
                }
              }
            }
            if (!isActive) {
              const closed = targetId ? runs.get(targetId) : undefined;
              if (closed && targetId) { abortRun(closed); runs.delete(targetId); }
            conversations.tabs.close(targetId);
              if (targetId && computerOwner?.sessionId === targetId) { computerOwner = null; postComputer(); }
              post('conversation/tabReply', { requestId: command.requestId, ok: true });
              break;
            }
            if (sessionChanging) {
              post('session/newResult', { requestId: command.requestId, status: 'failed', message: 'A session operation is still running.' });
              break;
            }
            if (current) stopTurn();
          const idx = openIds.indexOf(targetId);
          const nextTarget = openIds[idx > 0 ? idx - 1 : 1];
          conversations.tabs.close(targetId);
            if (targetId && computerOwner?.sessionId === targetId) computerOwner = null;
            const entry = nextTarget ? sessions.find(item => item.sessionId === nextTarget) : undefined;
            if (entry) void handleHistory({ action: 'switch', requestId: command.requestId, root: MOCK_ROOT, id: entry.id }).catch((error: unknown) => console.error('[mock host] tab', error));
            else newConversation(command.requestId, undefined);
            if (!command.switching) post('conversation/tabReply', { requestId: command.requestId, ok: true });
            break;
          }
          if (sessionChanging) {
            post('session/newResult', { requestId: command.requestId, status: 'failed', message: 'A session operation is still running.' });
            break;
          }
        const target = command.action === 'open' ? conversations.tabs.openSession(command.partner!) : command.sessionId;
          const entry = target ? sessions.find(item => item.sessionId === target) : undefined;
          if (entry) void handleHistory({ action: 'switch', requestId: command.requestId, root: MOCK_ROOT, id: entry.id }).catch((error: unknown) => console.error('[mock host] tab', error));
          else if (command.action === 'open' && command.partner) newConversation(command.requestId, command.partner);
        else post('session/newResult', { requestId: command.requestId, status: 'failed', message: 'No such tab.' });
          break;
        }
        case 'bridge/restart':
          if (mockMain.restartRequired) { mockMain.restartRequired = false; postAgents(); }
          knowledge.clearDeferred();
          void bridgeStart();
          break;
        case 'setup/command':
          handleSetup(payload as unknown as SetupCommand);
          break;
        case 'remote/command':
          remote.handle(payload as unknown as UiToHost['remote/command']);
          break;
        case 'advisors/command':
          advisors.handle(payload as unknown as UiToHost['advisors/command']);
          break;
        case 'agents/command': {
          const cmd = payload as unknown as AgentsCommand;
          const { requestId, action } = cmd;
          if (action === 'refresh') {
            postAgents();
          } else if (action === 'saveRole') {
            if (cmd.expectedHash === 'conflict-hash') {
              post('agents/reply', { requestId, ok: false, conflict: true, error: '다른 곳에서 파일이 변경되었습니다 (해시 불일치).' });
            } else if (cmd.role) {
              const idx = mockRoles.findIndex((r) => r.name === cmd.role?.name && r.scope === cmd.scope);
              if (idx >= 0) {
                mockRoles[idx] = { ...mockRoles[idx]!, ...cmd.role, hash: `hash-${Date.now()}` } as Role;
              } else {
                mockRoles.push({
                  ...cmd.role,
                  scope: cmd.scope === 'user' ? 'user' : 'project',
                  editable: true,
                  file: `C:\\workspace\\.omp\\agents\\${cmd.role?.name}.md`,
                  hash: `hash-${Date.now()}`,
                } as Role);
              }
              post('agents/reply', { requestId, ok: true, name: cmd.role.name });
              postAgents();
            }
          } else if (action === 'deleteRole') {
            const idx = mockRoles.findIndex((r) => r.name === cmd.name && r.scope === cmd.scope);
            if (idx >= 0) mockRoles.splice(idx, 1);
            if (cmd.name && !resolveRoles(mockRoles, true).has(cmd.name)) conversations.tabs.removeRole(cmd.name);
            post('agents/reply', { requestId, ok: true, name: cmd.name });
            postAgents();
          } else if (action === 'saveTeam') {
            if (cmd.expectedHash === 'conflict-hash') {
              post('agents/reply', { requestId, ok: false, conflict: true, error: '다른 곳에서 팀 파일이 변경되었습니다 (해시 불일치).' });
            } else if (cmd.team) {
              const idx = mockTeams.findIndex((t) => t.id === cmd.team?.id && t.scope === cmd.scope);
              if (idx >= 0) {
                mockTeams[idx] = { ...mockTeams[idx]!, ...cmd.team, hash: `hash-${Date.now()}` } as Team;
              } else {
                mockTeams.push({
                  ...cmd.team,
                  scope: cmd.scope === 'user' ? 'user' : 'project',
                  file: `C:\\workspace\\.pomp\\teams\\${cmd.team?.id}.json`,
                  hash: `hash-${Date.now()}`,
                  missing: [],
                } as Team);
              }
              post('agents/reply', { requestId, ok: true, name: cmd.team.id });
              postAgents();
            }
          } else if (action === 'deleteTeam') {
            const idx = mockTeams.findIndex((t) => t.id === cmd.name && t.scope === cmd.scope);
            if (idx >= 0) mockTeams.splice(idx, 1);
            post('agents/reply', { requestId, ok: true, name: cmd.name });
            postAgents();
          } else if (action === 'openRole') {
            post('agents/reply', { requestId, ok: true, name: cmd.name });
          } else if (action === 'mainRole') {
            post('agents/reply', { requestId, ok: true, main: { scope: mainScope(), project: mainFile('project'), user: mainFile('user') } });
          } else if (action === 'saveMain') {
            const scope = cmd.scope === 'user' ? 'user' : 'project'; const current = mainFile(scope);
            if ((current.hash ?? undefined) !== (cmd.expectedHash ?? undefined)) post('agents/reply', { requestId, ok: false, conflict: true, error: '파일이 다른 프로세스에 의해 변경되었어요 (해시 불일치).' });
            else {
              mockMain.files[scope] = { text: (cmd.instructions ?? '').trim(), rev: mockMain.files[scope].rev + 1 }; mockMain.restartRequired = true;
              post('agents/reply', { requestId, ok: true }); postAgents();
            }
          } else if (action === 'setAvatar' && cmd.name === 'main') {
            const image = cmd.avatar && 'image' in cmd.avatar ? cmd.avatar.image ?? null : mockAvatarImages.get('bundled:main') ?? null;
            if (image) mockAvatarImages.set('bundled:main', image); else mockAvatarImages.delete('bundled:main');
            mockMain.avatar = cmd.avatar ? { shape: cmd.avatar.shape, ...(cmd.avatar.color ? { color: cmd.avatar.color } : {}), ...(image ? { imageRev: (mockMain.avatar?.imageRev ?? 0) + 1 } : {}) } : null;
            post('agents/reply', { requestId, ok: true, name: cmd.name }); postAgents();
          } else if (action === 'setAvatar') {
            for (const role of mockRoles.filter(item => item.name === cmd.name && (cmd.scope === 'project' ? item.scope === 'project' : item.scope !== 'project'))) {
              const image = cmd.avatar && 'image' in cmd.avatar ? cmd.avatar.image ?? null : mockAvatarImages.get(`${role.scope}:${role.name}`) ?? null;
              if (image) mockAvatarImages.set(`${role.scope}:${role.name}`, image); else mockAvatarImages.delete(`${role.scope}:${role.name}`);
              role.avatar = cmd.avatar ? { shape: cmd.avatar.shape, ...(cmd.avatar.color ? { color: cmd.avatar.color } : {}), ...(image ? { imageRev: (role.avatar?.imageRev ?? 0) + 1 } : {}) } : null;
            }
            post('agents/reply', { requestId, ok: true, name: cmd.name });
            postAgents();
          } else if (action === 'avatarImages') {
            post('agents/reply', { requestId, ok: true, images: Object.fromEntries((cmd.roles ?? []).flatMap(role => { const image = mockAvatarImages.get(`${role.scope}:${role.name}`); return image ? [[`${role.scope}:${role.name}`, image]] : []; })) });
          } else if (action === 'builtinRole') {
            const role = mockRoles.find(item => item.scope === 'bundled' && item.name === cmd.name);
            post('agents/reply', role ? { requestId, ok: true, role: { description: role.description, instructions: role.instructions, model: role.model, thinkingLevel: role.thinkingLevel, tools: role.tools } } : { requestId, ok: false, error: '역할을 찾을 수 없어요.' });
          } else if (action === 'previewTeamImport') {
            post('agents/reply', { requestId, ok: true, preview: { hash: 'preview-hash', team: { id: 'imported-team', title: '가져온 팀', mode: 'pipeline', members: ['architect', 'tester'], status: 'new' }, roles: [{ name: 'architect', title: '설계자', status: 'existing' }, { name: 'tester', title: '테스터', status: 'new' }], problems: [] } });
          } else if (action === 'importTeam') {
            mockTeams.push({ id: 'imported-team', title: '가져온 팀', goal: '', members: ['architect', 'tester'], mode: 'pipeline', instructions: '', membersOnly: true, scope: cmd.scope === 'user' ? 'user' : 'project', file: 'C:\workspace\.pomp\teams\imported-team.json', hash: `hash-${Date.now()}`, missing: [] });
            post('agents/reply', { requestId, ok: true, name: 'imported-team' });
            postAgents();
          } else if (action === 'transcript') {
            post('agents/reply', {
              requestId,
              ok: true,
              transcript: {
                agent: cmd.subagentId || 'architect',
                messages: [
                  { role: 'user', text: '기능 아키텍처 및 인터페이스 설계를 진행해 주세요.' },
                  { role: 'assistant', text: '인터페이스 계약과 모듈 분리 설계를 완료했습니다.' },
                ],
                truncated: false,
              },
            });
          }
          break;
        }
        case 'knowledge/command': {
          const before = model.provider === ACP_PROVIDER ? knowledge.selectedTokens() : undefined;
          knowledge.handle(payload as unknown as UiToHost['knowledge/command']);
          if (before !== undefined && before !== knowledge.selectedTokens()) postSession(streaming);
          break;
        }
        case 'agentHooks/command': {
          handleHooks(payload as unknown as UiToHost['agentHooks/command']);
          break;
        }
        case 'chat/questions': {
          const { requestId, root, sessionId, enabled } = payload as unknown as UiToHost['chat/questions'];
          questionsEnabled = enabled;
          post('chat/questionsResult', { requestId, root, sessionId, enabled, ok: true });
          postHello();
          break;
        }
        case 'permission/mode': {
          const { requestId, mode } = payload as unknown as { requestId: string; mode: ApprovalMode };
          if (permissionModeQuery === 'error') {
            post('permission/modeResult', { requestId, ok: false, mode: approvalMode, error: '권한 모드를 바꾸지 못했어요 (mock).' });
            break;
          }
          approvalMode = mode;
          post('permission/modeResult', { requestId, ok: true, mode });
          postHello();
          break;
        }
        case 'computer/set': {
          const { requestId, desktop } = payload as unknown as ComputerSetCommand;
          computerState.pending = true;
          postComputer();
          window.setTimeout(() => {
            computerState.pending = false;
            if (computerQuery === 'error' || computerState.policy === 'off' || !computerState.available) {
              post('computer/reply', { requestId, ok: false, error: '컴퓨터 사용을 변경하지 못했습니다 (mock).' });
            } else if (desktop && computerState.ownerElsewhere) {
              post('computer/reply', { requestId, ok: false, error: `다른 대화에서 사용 중이에요: ${computerState.ownerElsewhere}` });
            } else {
              computerOwner = desktop ? { sessionId, label: sessionName ?? '새 대화' } : null;
              post('computer/reply', { requestId, ok: true });
            }
            postComputer();
          }, 350);
          break;
        }
        case 'dictation/set': {
          const { requestId, on } = payload as unknown as DictationSetCommand;
          if (on && dictationState.state !== 'idle') {
            post('dictation/reply', { requestId, ok: false, error: '이미 음성 입력 중이에요.' });
          } else if (on) {
            startDictation(requestId);
            post('dictation/reply', { requestId, ok: true });
          } else {
            window.clearInterval(dictationTimer);
            const recording = dictationState.state === 'recording';
            if (recording) { dictationState.state = 'transcribing'; postDictation(); }
            window.setTimeout(() => {
              if (dictationState.state !== 'idle') { dictationState.state = 'idle'; postDictation(); }
              post('dictation/reply', { requestId, ok: true });
            }, recording ? 500 : 0);
          }
          break;
        }
        case 'ui/composerIme': break;
        case 'ui/vsKey':
        case 'ui/log':
        case 'log/open':
        case 'settings/open':
          console.info('[mock host]', type, payload ?? '');
          break;
        default:
          console.info('[mock host] unhandled', type);
      }
    },
    addEventListener(_type: 'message', listener: Listener): void {
      listeners.add(listener);
    },
    removeEventListener(_type: 'message', listener: Listener): void {
      listeners.delete(listener);
    },
  };

  window.chrome = { ...(window.chrome ?? {}), webview: bridge };
}
