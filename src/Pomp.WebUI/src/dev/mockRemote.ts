import { newId } from '../format';
import type { HostMessageType, HostToUi } from '../protocol';
import type { RemoteActivity, RemoteCapabilities, RemoteCommand, RemoteConnector, RemoteField, RemoteState, RemoteType } from '../remoteChannels';

/**
 * Browser-only messenger connections of the Remote tab (docs/remote-channels.md "UI 프로토콜"): a Telegram connection connected here,
 * a Slack one connected in another window, a webhook in error, pairing and activity. No messenger is contacted; secrets typed in the
 * page are only recorded as "stored".
 */
export function createMockRemote(post: <K extends HostMessageType>(type: K, payload: HostToUi[K]) => void, options: { root: string; window: string }) {
  let counter = 0;
  const caps = (buttons: boolean, threads: boolean, maxMessageLength: number, markup: RemoteCapabilities['markup']): RemoteCapabilities =>
    ({ buttons, edit: true, threads, attachments: true, approvals: false, maxMessageLength, markup });
  const field = (key: string, label: string, labelKo: string, type: RemoteField['type'], extra: Partial<RemoteField> = {}): RemoteField =>
    ({ key, label, labelKo, type, required: false, default: null, placeholder: null, options: null, advanced: false, ...extra });
  const apiBase = (url: string) => field('apiBaseUrl', 'API base URL', 'API 주소', 'url', { advanced: true, placeholder: url });
  const types: RemoteType[] = [
    { id: 'telegram', name: 'Telegram', nameKo: null, commandPrefix: '/', builtIn: true, order: 10, capabilities: caps(true, true, 4096, 'html'),
      help: '1. Open @BotFather in Telegram and send /newbot.\n2. Paste the bot token below and add.\n3. Press Pair and send /pair CODE to the bot.',
      helpKo: '1. Telegram에서 @BotFather를 열고 /newbot을 보냅니다.\n2. 받은 봇 토큰을 아래에 붙여 넣고 추가합니다.\n3. 페어링을 누르고 봇에게 /pair 코드를 보냅니다.',
      fields: [field('token', 'Bot token', '봇 토큰', 'secret', { required: true, placeholder: '123456:ABC…' }), apiBase('https://api.telegram.org')] },
    { id: 'discord', name: 'Discord', nameKo: null, commandPrefix: '/', builtIn: true, order: 20, capabilities: caps(true, false, 2000, 'markdown'),
      help: 'Create an application in the Discord Developer Portal, add a bot, enable Message Content intent and paste its token.',
      helpKo: 'Discord Developer Portal에서 애플리케이션과 봇을 만들고 Message Content intent를 켠 뒤 토큰을 붙여 넣습니다.',
      fields: [field('token', 'Bot token', '봇 토큰', 'secret', { required: true }), apiBase('https://discord.com/api/v10')] },
    { id: 'slack', name: 'Slack', nameKo: null, commandPrefix: '!', builtIn: true, order: 30, capabilities: caps(true, true, 3000, 'slack'),
      help: 'Create a Slack app with Socket Mode, add the bot scopes, install it and paste the app-level and bot tokens.',
      helpKo: 'Socket Mode를 켠 Slack 앱을 만들고 봇 권한을 넣어 설치한 뒤 앱 토큰과 봇 토큰을 붙여 넣습니다. 명령은 !help 처럼 !로 씁니다.',
      fields: [field('appToken', 'App-level token', '앱 토큰', 'secret', { required: true, placeholder: 'xapp-…' }), field('botToken', 'Bot token', '봇 토큰', 'secret', { required: true, placeholder: 'xoxb-…' }), apiBase('https://slack.com/api')] },
    { id: 'mattermost', name: 'Mattermost', nameKo: null, commandPrefix: '!', builtIn: true, order: 40, capabilities: caps(false, true, 4000, 'markdown'),
      help: 'Create a bot account and paste the server URL and its access token.', helpKo: '봇 계정을 만들고 서버 주소와 액세스 토큰을 넣습니다.',
      fields: [field('serverUrl', 'Server URL', '서버 주소', 'url', { required: true, placeholder: 'https://chat.example.com' }), field('token', 'Access token', '액세스 토큰', 'secret', { required: true })] },
    { id: 'matrix', name: 'Matrix', nameKo: null, commandPrefix: '/', builtIn: true, order: 50, capabilities: caps(false, true, 8000, 'markdown'),
      help: 'Use a bot account on your homeserver; encrypted rooms are not read.', helpKo: '홈서버의 봇 계정을 씁니다. 암호화된 방은 읽지 못합니다.',
      fields: [field('homeserver', 'Homeserver', '홈서버', 'url', { required: true, placeholder: 'https://matrix.example.org' }), field('accessToken', 'Access token', '액세스 토큰', 'secret', { required: true }),
        field('autoJoin', 'Join invited rooms', '초대받은 방 들어가기', 'bool', { default: 'true' })] },
    { id: 'stdio', name: 'stdio', nameKo: '외부 프로그램 (stdio)', commandPrefix: '/', builtIn: false, order: 100, capabilities: caps(false, false, 4000, 'plain'),
      help: 'POMP starts the adapter process and talks NDJSON over stdin/stdout (protocol v1).', helpKo: 'POMP가 어댑터 프로세스를 띄워 표준 입출력으로 NDJSON(프로토콜 v1)을 주고받습니다.',
      fields: [field('command', 'Command', '실행 파일', 'text', { required: true, placeholder: 'node' }), field('args', 'Arguments (one per line)', '인수(한 줄에 하나)', 'textarea'),
        field('workingDirectory', 'Working directory', '작업 폴더', 'text', { advanced: true }), field('env', 'Environment (KEY=VALUE lines)', '환경 변수(KEY=VALUE 줄)', 'secretTextarea')] },
    { id: 'websocket', name: 'WebSocket', nameKo: 'WebSocket 중계', commandPrefix: '/', builtIn: false, order: 110, capabilities: caps(false, false, 4000, 'plain'),
      help: 'POMP connects to your relay server.', helpKo: 'POMP가 중계 서버에 WebSocket으로 접속합니다.',
      fields: [field('url', 'URL', '주소', 'url', { required: true, placeholder: 'wss://relay.example.com/pomp' }), field('token', 'Token', '토큰', 'secret')] },
    { id: 'webhook', name: 'Webhook', nameKo: '웹훅', commandPrefix: '/', builtIn: false, order: 120, capabilities: caps(false, false, 4000, 'plain'),
      help: 'POMP listens on 127.0.0.1 and POSTs to your URL, both signed with HMAC-SHA256.', helpKo: 'POMP가 127.0.0.1 포트로 받고 지정한 주소로 POST합니다. 양방향 모두 HMAC-SHA256으로 서명합니다.',
      fields: [field('listenPort', 'Listen port', '받는 포트', 'number', { required: true, default: '47700' }), field('outboundUrl', 'Outbound URL', '보내는 주소', 'url', { required: true }),
        field('secret', 'Signing secret', '서명 키', 'secret', { required: true }),
        field('buttons', 'Buttons', '버튼', 'bool', { advanced: true, default: 'false' }), field('edit', 'Edit messages', '메시지 수정', 'bool', { advanced: true, default: 'false' }),
        field('maxMessageLength', 'Max message length', '최대 길이', 'number', { advanced: true, default: '4000' }), field('markup', 'Markup', '서식', 'select', { advanced: true, options: ['plain', 'markdown'], default: 'plain' }),
        field('privateFileHosts', 'Private file hosts (one per line)', '내부 파일 호스트(한 줄에 하나)', 'textarea', { advanced: true })] },
  ];
  const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString();
  const base = (id: string, type: string, name: string): RemoteConnector => ({
    id, type, name, enabled: true, values: {}, secrets: {}, workspace: null, state: 'off', detail: null, identity: null,
    lease: { owner: 'none', label: null, since: null, takeoverPending: false }, access: 'ask', sessionPolicy: 'room', defaultTarget: { kind: 'main', id: null },
    routes: [], allowDirect: true, allowRooms: true, users: [], rooms: [], limits: { tokensPerMessage: 200000, tokensPerDay: 2000000, messagesPerHour: 30, staleMinutes: 10 },
    usage: null, pairing: null, capabilities: types.find(item => item.id === type)!.capabilities,
    inboundUrl: type === 'webhook' ? `http://127.0.0.1:47700/pomp/${id}` : null,
  });
  const connectors: RemoteConnector[] = [
    { ...base('c-tg000001', 'telegram', '내 Telegram'), values: { apiBaseUrl: '' }, secrets: { token: true }, state: 'connected', identity: '@pomp_bot',
      lease: { owner: 'this', label: options.window, since: minutesAgo(40), takeoverPending: false },
      routes: [{ id: 'r-1', room: '-100123', thread: null, label: '#bug-triage', target: { kind: 'agent', id: 'architect' }, access: 'readOnly' }],
      users: [{ id: '12345', name: '홍길동', pairedAt: minutesAgo(60 * 24 * 3) }], rooms: [{ id: '-100123', name: 'bug-triage', addedAt: minutesAgo(60 * 24 * 2) }],
      usage: { day: new Date().toISOString().slice(0, 10), tokens: 12345, messages: 7, lastAt: minutesAgo(3) } },
    { ...base('c-sl000002', 'slack', '팀 Slack'), secrets: { appToken: true, botToken: true }, state: 'elsewhere', identity: 'pomp',
      lease: { owner: 'other', label: 'PompTestbed', since: minutesAgo(15), takeoverPending: false }, sessionPolicy: 'thread' },
    { ...base('c-mm000004', 'mattermost', '사내 Mattermost'), values: { serverUrl: 'https://chat.example.com' }, secrets: { token: true }, state: 'connected', identity: '@pomp',
      lease: { owner: 'this', label: options.window, since: minutesAgo(30), takeoverPending: false },
      users: [{ id: 'u8d2k', name: '김개발', pairedAt: minutesAgo(60 * 24) }] },
    { ...base('c-wh000003', 'webhook', '사내 메신저'), values: { listenPort: '47700', outboundUrl: 'http://127.0.0.1:9000/pomp', markup: 'plain' }, secrets: { secret: true },
      state: 'error', detail: '포트 47700을 이미 다른 프로그램이 쓰고 있어요.' },
  ];
  let activity: RemoteActivity[] = [
    { id: newId(), at: minutesAgo(3), connector: 'c-tg000001', level: 'info', kind: 'message', user: '홍길동', room: 'DM', text: '빌드가 왜 실패했는지 봐 줘' },
    { id: newId(), at: minutesAgo(8), connector: 'c-tg000001', level: 'info', kind: 'command', user: '홍길동', room: 'DM', text: '/status' },
    { id: newId(), at: minutesAgo(20), connector: 'c-wh000003', level: 'error', kind: 'state', user: null, room: null, text: '포트 47700을 이미 다른 프로그램이 쓰고 있어요.' },
    { id: newId(), at: minutesAgo(65), connector: 'c-tg000001', level: 'warn', kind: 'denied', user: 'unknown_user', room: 'DM', text: '페어링되지 않은 사용자' },
  ];
  const log = (connector: string, kind: string, text: string, level = 'info') => { activity = [{ id: newId(), at: new Date().toISOString(), connector, level, kind, user: null, room: null, text }, ...activity].slice(0, 100); };
  const state = (): RemoteState => ({ window: options.window, workspace: options.root, types, connectors: structuredClone(connectors),
    targets: [{ kind: 'agent', id: 'architect', title: '설계자' }, { kind: 'agent', id: 'reviewer-strict', title: '꼼꼼한 리뷰어' }, { kind: 'team', id: 'feature-dev', title: '기능 개발팀' }],
    activity: structuredClone(activity) });
  const publish = (reply?: { requestId: string; error?: string; message?: string; createdId?: string }) =>
    post('remote/state', { ...state(), ...(reply ? { requestId: reply.requestId, ok: !reply.error, error: reply.error ?? null, message: reply.message ?? null, createdId: reply.createdId ?? null } : {}) });
  const code = () => {
    const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
    const pick = () => Array.from({ length: 4 }, () => alphabet[Math.floor(Math.random() * alphabet.length)]).join('');
    return `${pick()}-${pick()}`;
  };
  const secretsOf = (input: Record<string, string | null> | undefined, current: Record<string, boolean>) => {
    const next = { ...current };
    for (const [key, value] of Object.entries(input ?? {})) { if (value === null) delete next[key]; else next[key] = true; }
    return next;
  };

  function handle(command: RemoteCommand): void {
    const { requestId } = command;
    const found = 'id' in command ? connectors.find(item => item.id === command.id) : undefined;
    if ('id' in command && !found) { publish({ requestId, error: '연결을 찾을 수 없어요.' }); return; }
    const c = found!;
    switch (command.action) {
      case 'refresh': break;
      case 'create': {
        const id = `c-${(++counter).toString().padStart(8, '0')}`;
        connectors.push({ ...base(id, command.type, command.name), values: { ...command.values }, secrets: secretsOf(command.secrets, {}), workspace: command.workspace,
          access: command.access, sessionPolicy: command.sessionPolicy, defaultTarget: command.defaultTarget, allowDirect: command.allowDirect, allowRooms: command.allowRooms,
          limits: command.limits, state: 'connecting', lease: { owner: 'this', label: options.window, since: new Date().toISOString(), takeoverPending: false } });
        log(id, 'state', '연결 중');
        publish({ requestId, createdId: id });
        window.setTimeout(() => { const made = connectors.find(item => item.id === id); if (made) { made.state = 'connected'; made.identity = '@new_bot'; publish(); } }, 800);
        return;
      }
      case 'update':
        if (command.name !== undefined) c.name = command.name;
        if (command.values) c.values = { ...command.values };
        if (command.secrets) c.secrets = secretsOf(command.secrets, c.secrets);
        if (command.workspace !== undefined) c.workspace = command.workspace;
        if (command.access) c.access = command.access;
        if (command.sessionPolicy) c.sessionPolicy = command.sessionPolicy;
        if (command.defaultTarget) c.defaultTarget = command.defaultTarget;
        if (command.allowDirect !== undefined) c.allowDirect = command.allowDirect;
        if (command.allowRooms !== undefined) c.allowRooms = command.allowRooms;
        if (command.limits) c.limits = command.limits;
        break;
      case 'delete': connectors.splice(connectors.indexOf(c), 1); break;
      case 'setEnabled':
        c.enabled = command.enabled;
        if (c.lease.owner === 'this') c.state = command.enabled ? 'connected' : 'off';
        log(c.id, 'state', command.enabled ? '켜짐' : '꺼짐');
        break;
      case 'pair':
        c.pairing = { code: code(), expiresAt: new Date(Date.now() + 10 * 60_000).toISOString() };
        log(c.id, 'pair', '페어링 코드를 만들었어요.');
        break;
      case 'cancelPairing': c.pairing = null; break;
      case 'removeUser': c.users = c.users.filter(user => user.id !== command.user); break;
      case 'removeRoom': c.rooms = c.rooms.filter(room => room.id !== command.room); break;
      case 'setRoutes': c.routes = command.routes.map(route => ({ ...route, id: route.id ?? `r-${++counter}` })); break;
      case 'takeLease':
        c.lease = { ...c.lease, takeoverPending: true };
        publish({ requestId });
        window.setTimeout(() => { c.lease = { owner: 'this', label: options.window, since: new Date().toISOString(), takeoverPending: false }; c.state = 'connected'; log(c.id, 'state', '이 창으로 가져왔어요.'); publish(); }, 1200);
        return;
      case 'test':
        publish(c.state === 'error' ? { requestId, error: c.detail ?? '연결하지 못했어요.' } : { requestId, message: `${c.identity ?? c.name} 연결을 확인했어요.` });
        return;
      case 'clearActivity': {
        if (!('ids' in command)) activity = [];
        else if (Array.isArray(command.ids) && command.ids.length && command.ids.every(id => typeof id === 'string' && id.trim())) {
          const ids = new Set(command.ids);
          activity = activity.filter(row => !row.id || !ids.has(row.id));
        }
        break;
      }
    }
    publish({ requestId });
  }

  return { handle, snapshot: () => publish() };
}
