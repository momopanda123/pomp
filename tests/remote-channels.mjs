// node tests/remote-channels.mjs — real Edge + the production WebUI bundle: the Remote tab's messenger connections and the chat tab's messenger badge,
// in a narrow tool window. Only the WebView transport is substituted (a scripted host answering remote/command); no app imports, no DOM mutation.
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const webui = path.join(root, 'src/Pomp.WebUI');
const require = createRequire(path.join(root, '.agents/webui/tools/package.json'));
const puppeteer = require('puppeteer-core');
const { build, preview } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-remote-channels-'));
const shots = process.env.POMP_REMOTE_SCREENSHOTS || path.join(root, 'artifacts/screenshots');
const outDir = path.join(temp, 'dist');
await build({ root: webui, configLoader: 'runner', configFile: path.join(webui, 'vite.config.ts'), cacheDir: path.join(temp, 'vite'), logLevel: 'warn', build: { outDir, emptyOutDir: true } });
const server = await preview({ root: webui, configLoader: 'runner', configFile: path.join(webui, 'vite.config.ts'), logLevel: 'warn', build: { outDir }, preview: { host: '127.0.0.1', port: 0 } });
const origin = `http://127.0.0.1:${server.httpServer.address().port}`;
let browser;
try {
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true,
    userDataDir: path.join(temp, 'edge'), args: ['--no-first-run', '--no-default-browser-check'] });
  // The copy buttons use the page's clipboard helper; reading the clipboard back proves what was copied.
  await browser.defaultBrowserContext().overridePermissions(origin, ['clipboard-read', 'clipboard-write', 'clipboard-sanitized-write']);
  const page = await browser.newPage();
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  // A narrow VS tool window.
  await page.setViewport({ width: 460, height: 820 });
  await page.evaluateOnNewDocument(() => {
    const transport = new EventTarget(); const sent = []; const held = [];
    const emit = (type, payload) => transport.dispatchEvent(new MessageEvent('message', { data: { type, payload } }));
    const rootPath = 'C:\\pomp-remote-proof';
    const caps = (threads, buttons) => ({ buttons, edit: true, threads, attachments: true, approvals: false, maxMessageLength: 4096, markup: 'html' });
    const field = (key, labelKo, type, extra = {}) => ({ key, label: key, labelKo, type, required: false, default: null, placeholder: null, options: null, advanced: false, ...extra });
    // Deliberately out of order: the page lists them by `order`, in a built-in and an external group.
    const types = [
      { id: 'webhook', name: 'Webhook', nameKo: '웹훅', commandPrefix: '/', builtIn: false, order: 120, help: 'Signed webhook', helpKo: '서명한 웹훅', capabilities: caps(false, false),
        fields: [field('listenPort', '받는 포트', 'number', { required: true, default: '47700' }), field('secret', '서명 키', 'secret', { required: true }),
          field('markup', '서식', 'select', { advanced: true, options: ['plain', 'markdown'], default: 'plain' })] },
      { id: 'telegram', name: 'Telegram', nameKo: null, commandPrefix: '/', builtIn: true, order: 10, help: 'Create a bot with @BotFather.', helpKo: '@BotFather에서 봇을 만들고 토큰을 붙여 넣으세요.', capabilities: caps(true, true),
        fields: [field('token', '봇 토큰', 'secret', { required: true }), field('apiBaseUrl', 'API 주소', 'url', { advanced: true, placeholder: 'https://api.telegram.org' })] },
      { id: 'slack', name: 'Slack', nameKo: null, commandPrefix: '!', builtIn: true, order: 30, help: 'Socket Mode app', helpKo: 'Socket Mode 앱', capabilities: caps(true, true),
        fields: [field('appToken', '앱 토큰', 'secret', { required: true }), field('botToken', '봇 토큰', 'secret', { required: true })] },
      { id: 'mattermost', name: 'Mattermost', nameKo: null, commandPrefix: '!', builtIn: true, order: 40, help: 'Bot account', helpKo: '봇 계정', capabilities: caps(true, false),
        fields: [field('serverUrl', '서버 주소', 'url', { required: true }), field('token', '액세스 토큰', 'secret', { required: true })] },
    ];
    const base = (id, type, name) => ({ id, type, name, enabled: true, values: {}, secrets: {}, workspace: null, state: 'off', detail: null, identity: null,
      lease: { owner: 'this', label: 'Proof', since: '2026-12-14T09:00:00Z', takeoverPending: false }, access: 'ask', sessionPolicy: 'room', defaultTarget: { kind: 'main', id: null },
      routes: [], allowDirect: true, allowRooms: true, users: [], rooms: [], limits: { tokensPerMessage: 200000, tokensPerDay: 2000000, messagesPerHour: 30, staleMinutes: 10 },
      usage: null, pairing: null, capabilities: types.find(item => item.id === type).capabilities, inboundUrl: null });
    // ?empty: a first run, no connection and no activity.
    const empty = location.search.includes('empty');
    const connectors = empty ? [] : [
      { ...base('c-tg000001', 'telegram', '내 Telegram'), values: { apiBaseUrl: '' }, secrets: { token: true }, state: 'connected', identity: '@pomp_bot',
        usage: { day: '2026-12-14', tokens: 12345, messages: 7, lastAt: '2026-12-14T09:10:00Z' },
        routes: [{ id: 'r-1', room: '-100123', thread: null, label: '#bug-triage', target: { kind: 'agent', id: 'debugger' }, access: 'readOnly' }],
        users: [{ id: '12345', name: '홍길동', pairedAt: '2026-12-10T09:00:00Z' }], rooms: [{ id: '-100123', name: 'bug-triage', addedAt: '2026-12-10T09:00:00Z' }] },
      { ...base('c-sl000002', 'slack', '팀 Slack'), secrets: { appToken: true, botToken: true }, state: 'elsewhere',
        lease: { owner: 'other', label: 'PompTestbed', since: '2026-12-14T08:00:00Z', takeoverPending: false } },
      { ...base('c-mm000004', 'mattermost', '사내 Mattermost'), values: { serverUrl: 'https://chat.example.com' }, secrets: { token: true }, state: 'connected', identity: '@pomp' },
      { ...base('c-wh000003', 'webhook', '사내 메신저'), values: { listenPort: '47700', markup: 'plain' }, secrets: { secret: true }, state: 'error', detail: '포트가 사용 중이에요.',
        inboundUrl: 'http://127.0.0.1:47700/pomp/c-wh000003' },
    ];
    let activity = empty ? [] : [
      { id: 'act-message', at: '2026-12-14T09:10:00Z', connector: 'c-tg000001', level: 'info', kind: 'message', user: '홍길동', room: 'DM', text: '빌드 상태 알려 줘' },
      { id: 'act-state', at: '2026-12-14T09:20:00Z', connector: 'c-wh000003', level: 'error', kind: 'state', user: null, room: null, text: '포트가 사용 중이에요.' },
    ];
    const snapshot = () => structuredClone({ window: 'Proof', workspace: rootPath, types, connectors, activity,
      targets: [{ kind: 'agent', id: 'debugger', title: 'Debugger' }, { kind: 'team', id: 'dev', title: '개발팀' }] });
    const reply = (requestId, extra = {}) => {
      const deliver = () => emit('remote/state', { ...snapshot(), requestId, ok: !extra.error, error: null, message: null, createdId: null, ...extra });
      if (window.proof.hold) held.push(deliver);
      else if (extra.error) deliver(); // A synchronous failure must settle the pending control too.
      else setTimeout(deliver, 0);
    };
    const handle = command => {
      const c = connectors.find(item => item.id === command.id);
      switch (command.action) {
        case 'create': {
          const made = { ...base('c-new00001', command.type, command.name), values: command.values, secrets: Object.fromEntries(Object.keys(command.secrets).map(key => [key, true])), state: 'connecting' };
          connectors.push(made); return reply(command.requestId, { createdId: made.id });
        }
        case 'update':
          if (command.name !== undefined) c.name = command.name;
          for (const [key, value] of Object.entries(command.secrets ?? {})) { if (value === null) delete c.secrets[key]; else c.secrets[key] = true; }
          if (command.limits) c.limits = command.limits;
          return reply(command.requestId);
        case 'pair': c.pairing = { code: 'ABCD-EFGH', expiresAt: new Date(Date.now() + 120_000).toISOString() }; return reply(command.requestId);
        case 'cancelPairing': c.pairing = null; return reply(command.requestId);
        case 'setRoutes':
          if (command.routes.some(route => route.room === 'bad')) return reply(command.requestId, { error: '방을 찾을 수 없어요.' });
          c.routes = command.routes.map((route, index) => ({ ...route, id: route.id ?? `r-new-${index}` })); return reply(command.requestId);
        case 'takeLease': c.lease = { ...c.lease, takeoverPending: true }; return reply(command.requestId);
        case 'test': return reply(command.requestId, c.state === 'error' ? { error: '포트 47700을 열 수 없어요.' } : { message: '@pomp_bot 연결을 확인했어요.' });
        case 'clearActivity':
          if (!('ids' in command)) activity = [];
          else if (Array.isArray(command.ids) && command.ids.every(id => typeof id === 'string' && id.trim()))
            activity = activity.filter(row => !command.ids.includes(row.id));
          return reply(command.requestId);
        default: return reply(command.requestId);
      }
    };
    transport.postMessage = message => {
      sent.push(structuredClone(message));
      if (message.type === 'ui/ready') setTimeout(() => {
        emit('bridge/state', { state: 'running' });
        const partner = { kind: 'agent', id: 'pomp' };
        emit('conversation/tabsState', { root: rootPath, partner, sessionId: 'Main', plans: [],
          tabs: [{ sessionId: 'Main', partner }, { sessionId: 'Messenger', title: '내 Telegram · 홍길동', partner, remote: { type: 'telegram', label: '내 Telegram · 홍길동' } }] });
        emit('session/info', { sessionId: 'Main', sessionName: 'Main', workingDirectory: rootPath, isStreaming: false });
        emit('remote/state', snapshot());
      }, 0);
      if (message.type === 'remote/command') handle(message.payload);
    };
    (window.chrome ??= {}).webview = transport;
    window.proof = { sent, hold: false, release() { window.proof.hold = false; held.splice(0).forEach(deliver => deliver()); } };
  });
  await page.goto(`${origin}/?empty`, { waitUntil: 'load' });
  const id = value => `[data-testid="${value}"]`;
  const commands = action => page.evaluate(action => window.proof.sent.filter(m => m.type === 'remote/command' && m.payload.action === action).map(m => m.payload), action);
  const last = async action => (await commands(action)).at(-1);
  const text = selector => page.$eval(selector, el => el.textContent);
  const waitText = (selector, expected) => page.waitForFunction((selector, expected) => document.querySelector(selector)?.textContent.includes(expected), { timeout: 4000 }, selector, expected);
  const detailOf = connector => `[data-testid="remote-detail"][data-connector="${connector}"]`;
  const open = async connector => { await page.click(id(`remote-open-${connector}`)); await page.waitForSelector(detailOf(connector)); };
  const showTab = async tab => { await page.click(id(`remote-detail-tab-${tab}`)); await page.waitForSelector(`${id(`remote-detail-tab-${tab}`)}[aria-selected="true"]`); };
  const copied = async (button, expected) => {
    await page.click(id(button));
    await page.waitForFunction(selector => document.querySelector(selector)?.hasAttribute('data-copied'), { timeout: 3000 }, id(button));
    assert.equal(await text(id(button)), '복사됨');
    assert.equal(await page.evaluate(() => navigator.clipboard.readText()), expected);
  };
  const selectAll = async selector => { await page.focus(selector); await page.keyboard.down('Control'); await page.keyboard.press('KeyA'); await page.keyboard.up('Control'); };

  // First run: no connection and no activity. Clean empty state with no empty table and no empty activity box.
  await page.waitForSelector(id('tab-remote'));
  await page.click(id('tab-remote'));
  await page.waitForSelector(id('remote-m-empty'));
  assert.equal(await page.$(id('remote-connectors')), null);
  assert.equal(await page.$(`${id('remote-m-empty')} .hint`), null);
  assert.equal(await page.$(id('remote-activity')), null, 'empty activity section is hidden when there is no activity');
  for (const absent of ['remote-activity-filter', 'remote-activity-clear', 'remote-activity-list']) assert.equal(await page.$(id(absent)), null, `${absent} hidden without activity`);
  await page.click(id('remote-m-empty-add'));
  await page.waitForSelector(id('remote-type-telegram'));
  assert.equal(await page.$(id('remote-m-empty')), null, 'the add screen replaces the empty state');
  await mkdir(shots, { recursive: true });
  await page.screenshot({ path: path.join(shots, 'remote-channels-add.png') });
  await page.goto(`${origin}/`, { waitUntil: 'load' });

  // Chat tab badge: a compact glyph of the messenger type, its label in the tooltip; the tab keeps its title.
  const badge = '.partner-tab[data-session-id="Messenger"] .partner-tab-remote';
  await page.waitForSelector(badge, { visible: true });
  assert.equal(await text(badge), 'TG');
  assert.equal(await page.$eval(badge, el => el.getAttribute('title')), '내 Telegram · 홍길동');
  assert.equal(await page.$eval('.partner-tab[data-session-id="Messenger"] .partner-tab-text', el => el.textContent), '내 Telegram · 홍길동');
  const box = await page.$eval(badge, el => { const r = el.getBoundingClientRect(), tab = el.closest('.partner-tab').getBoundingClientRect(); return { inside: r.right <= tab.right + 0.5 && r.left >= tab.left, height: r.height, tab: tab.height }; });
  assert.ok(box.inside && box.height <= box.tab, `badge stays inside its tab: ${JSON.stringify(box)}`);

  // Opening the Remote tab asks for the state once, with a request id.
  await page.click(id('tab-remote'));
  await page.waitForSelector(id('remote-connectors'));
  const refresh = await commands('refresh');
  assert.equal(refresh.length, 1); assert.ok(typeof refresh[0].requestId === 'string' && refresh[0].requestId.length > 0);

  // Rows: state text and the type as a badge.
  assert.equal(await text(id('remote-state-c-sl000002')), '다른 창에서 연결 중 · PompTestbed');
  assert.equal(await text(id('remote-state-c-wh000003')), '오류 · 포트가 사용 중이에요.');
  assert.equal(await text(id('remote-state-c-tg000001')), '연결됨');
  assert.deepEqual(await Promise.all(['c-tg000001', 'c-sl000002', 'c-mm000004', 'c-wh000003'].map(c => text(id(`remote-type-badge-${c}`)))), ['Telegram', 'Slack', 'Mattermost', '웹훅']);
  // Nothing wider than the window.
  assert.equal(await page.$eval('.setup-body', el => el.scrollWidth <= el.clientWidth), true, 'no horizontal scroll in a 460 px window');

  // Add: types in two groups by order, the type's Korean help, then the schema fields. The secret goes only in `secrets`.
  await page.click(id('remote-m-add'));
  assert.equal(await page.$(id('remote-connectors')), null, 'the list is hidden while adding');
  assert.equal(await text('#remote-type-group-builtin'), '메신저');
  assert.equal(await text('#remote-type-group-external'), '직접 연동');
  assert.deepEqual(await page.$$eval(`${id('remote-type-group-builtin')} .remote-type`, els => els.map(el => el.dataset.testid)), ['remote-type-telegram', 'remote-type-slack', 'remote-type-mattermost']);
  assert.deepEqual(await page.$$eval(`${id('remote-type-group-external')} .remote-type`, els => els.map(el => el.dataset.testid)), ['remote-type-webhook']);
  assert.equal(await text(id('remote-type-webhook')), '웹훅', 'Korean UI shows nameKo');
  await page.click(id('remote-type-telegram'));
  assert.equal(await text(id('remote-type-help')), '@BotFather에서 봇을 만들고 토큰을 붙여 넣으세요.');
  assert.equal(await page.$eval(id('remote-new-submit'), el => el.disabled), true, 'a required secret is missing');
  assert.equal(await text(id('remote-new-missing')), '필수 항목: 봇 토큰');
  assert.equal(await page.$eval(id('remote-new-field-token'), el => el.type), 'password');
  assert.equal(await page.$(id('remote-new-field-apiBaseUrl')), null, 'advanced fields start collapsed');
  await page.type(id('remote-new-field-token'), 'tg-secret-123');
  await page.focus(id('remote-new-target')); await page.keyboard.press('ArrowDown'); await page.keyboard.press('ArrowDown');
  await page.click(id('remote-new-access-readOnly'));
  for (const absent of ['remote-new-workspace', 'remote-new-policy', 'remote-new-allowDirect']) assert.equal(await page.$(id(absent)), null, `${absent} is set after adding`);
  await page.click(id('remote-new-submit'));
  await page.waitForSelector(detailOf('c-new00001'));
  assert.equal(await page.$eval(id('remote-detail-tab-overview'), el => el.getAttribute('aria-selected')), 'true', 'a new connection opens on its overview');
  const create = await last('create');
  assert.equal(create.type, 'telegram'); assert.equal(create.name, 'Telegram');
  assert.deepEqual(create.secrets, { token: 'tg-secret-123' });
  assert.deepEqual(create.values, { apiBaseUrl: '' });
  assert.equal(create.access, 'readOnly'); assert.equal(create.sessionPolicy, 'room'); assert.deepEqual(create.defaultTarget, { kind: 'team', id: 'dev' });
  assert.deepEqual(create.limits, { tokensPerMessage: 200000, tokensPerDay: 2000000, messagesPerHour: 30, staleMinutes: 10 });
  assert.ok(typeof create.requestId === 'string' && create.requestId);

  // Overview: type badge in the header, state, connection ID (copied), no inbound URL for a non-webhook type, the actions.
  await open('c-tg000001');
  assert.equal(await text(`${detailOf('c-tg000001')} ${id('remote-detail-type')}`), 'Telegram');
  assert.equal(await text(id('remote-detail-state')), '연결됨');
  assert.equal(await page.$(id('remote-inbound-url')), null);
  assert.equal(await text(id('remote-connector-id')), 'c-tg000001');
  await copied('remote-copy-id', 'c-tg000001');
  assert.equal(await text(id('remote-test')), '연결 테스트');
  assert.equal(await page.$(id('remote-savebar')), null, 'no save bar without changes');

  // Settings: a stored secret shows only "set"; the save bar appears with a change and saves only what changed.
  await showTab('settings');
  assert.equal(await page.$(id('remote-routes')), null, 'routes live on the access tab');
  assert.equal(await page.$(id('remote-users')), null, 'allowlists live on the access tab');
  for (const present of ['remote-edit-name', 'remote-edit-target', 'remote-edit-workspace', 'remote-edit-access', 'remote-edit-policy', 'remote-edit-allowDirect', 'remote-edit-allowRooms'])
    assert.ok(await page.$(id(present)), `${present} is on the settings tab`);
  assert.equal(await page.$(id('remote-edit-limit-messagesPerHour')), null, 'limits start collapsed under Advanced');
  assert.equal(await text(id('remote-edit-field-token-set')), '설정됨');
  assert.equal(await page.$(id('remote-edit-field-token')), null, 'no input for a stored secret until "replace"');
  await selectAll(id('remote-edit-name')); await page.keyboard.type('업무 Telegram');
  await page.waitForSelector(id('remote-savebar'), { visible: true });
  assert.equal(await text(`${id('remote-savebar')} .remote-savebar-text`), '저장하지 않은 변경');
  await page.click(id('remote-edit-submit'));
  await page.waitForFunction(() => !document.querySelector('[data-testid="remote-savebar"]'));
  await page.waitForFunction(() => document.querySelector('[data-testid="remote-connector-c-tg000001"] .remote-name')?.textContent === '업무 Telegram', { timeout: 4000 });
  const rename = await last('update');
  assert.deepEqual(Object.keys(rename).sort(), ['action', 'id', 'name', 'requestId']);
  assert.equal(rename.name, '업무 Telegram');
  // Replace: only the changed secret, as a string.
  await page.click(id('remote-edit-field-token-replace'));
  await page.type(id('remote-edit-field-token'), 'tg-secret-NEW');
  await page.click(id('remote-edit-submit'));
  await page.waitForSelector(id('remote-edit-field-token-set'));
  const replace = await last('update');
  assert.deepEqual(Object.keys(replace).sort(), ['action', 'id', 'requestId', 'secrets']);
  assert.deepEqual(replace.secrets, { token: 'tg-secret-NEW' });

  // Limits under Settings › Advanced. A change keeps the save bar on screen while the page scrolls; a limit alone sends only update.
  await page.click(id('remote-edit-advanced'));
  await selectAll(id('remote-edit-limit-messagesPerHour')); await page.keyboard.type('12');
  await page.waitForSelector(id('remote-savebar'), { visible: true });
  const barVisible = () => page.evaluate(() => {
    const bar = document.querySelector('[data-testid="remote-savebar"]').getBoundingClientRect();
    const scroller = document.querySelector('.setup-body').getBoundingClientRect();
    const detail = document.querySelector('[data-testid="remote-detail"]').getBoundingClientRect();
    return { visible: bar.top >= scroller.top - 1 && bar.bottom <= scroller.bottom + 1 && bar.height > 0, detailBelow: detail.bottom > scroller.bottom + 1 };
  });
  await page.mouse.move(230, 400);
  for (const delta of [-5000, 120]) {
    await page.mouse.wheel({ deltaY: delta });
    await page.waitForFunction(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true)))));
    const where = await barVisible();
    assert.ok(where.visible && where.detailBelow, `the save bar stays in view while the detail runs below the fold: ${JSON.stringify(where)}`);
  }
  await page.click(id('remote-edit-submit'));
  await page.waitForFunction(() => !document.querySelector('[data-testid="remote-savebar"]'));
  assert.equal((await commands('setRoutes')).length, 0, 'a limit alone sends only update');
  const limits = await last('update');
  assert.deepEqual(Object.keys(limits).sort(), ['action', 'id', 'limits', 'requestId']);
  assert.deepEqual(limits.limits, { tokensPerMessage: 200000, tokensPerDay: 2000000, messagesPerHour: 12, staleMinutes: 10 });

  // Access & routes: allowlists and routes only.
  await showTab('access');
  assert.equal(await text(id('remote-detail-tab-access')), '접근·라우트');
  for (const absent of ['remote-edit-name', 'remote-edit-access', 'remote-edit-policy', 'remote-edit-limit-messagesPerHour']) assert.equal(await page.$(id(absent)), null, `${absent} is not on the access tab`);
  assert.equal(await page.$eval(id('remote-users'), el => el.textContent.includes('홍길동')), true);
  assert.equal(await page.$eval(id('remote-rooms'), el => el.textContent.includes('bug-triage')), true);

  const savedBar = () => page.waitForFunction(() => !document.querySelector('[data-testid="remote-savebar"]'));
  const count = async action => (await commands(action)).length;

  // Cancel in the bar reverts both the settings and the routes, and sends nothing.
  const before = (await page.evaluate(() => window.proof.sent.length));
  await page.click(id('remote-route-add'));
  await page.waitForSelector(id('remote-route-1'));
  assert.equal(await text(id('remote-edit-missing')), '방 ID가 필요해요.');
  assert.equal(await page.$eval(id('remote-edit-submit'), el => el.disabled), true, 'a route without a room cannot be saved');
  await showTab('settings');
  await selectAll(id('remote-edit-name')); await page.keyboard.type('임시 이름');
  await page.click(id('remote-edit-cancel'));
  await savedBar();
  assert.equal(await page.$eval(id('remote-edit-name'), el => el.value), '업무 Telegram');
  await showTab('access');
  assert.equal(await page.$(id('remote-route-1')), null);
  assert.equal(await page.evaluate(() => window.proof.sent.length), before);

  // Routes: one labelled block per route, saved from the bar as the whole list; a new route has no id; routes alone send only setRoutes.
  assert.equal(await page.$(id('remote-routes-save')), null, 'routes have no save of their own');
  await page.click(id('remote-route-add'));
  assert.deepEqual(await page.$$eval(`${id('remote-route-1')} label`, els => els.map(el => el.textContent)), ['방 ID', '스레드', '표시 이름', '대상', '권한']);
  const block = await page.$eval(id('remote-route-1'), el => { const r = el.getBoundingClientRect(); return { width: r.width, fields: [...el.querySelectorAll('input, select')].every(field => field.getBoundingClientRect().right <= r.right + 0.5) }; });
  assert.ok(block.fields, `route fields stay inside their block: ${JSON.stringify(block)}`);
  await page.type(id('remote-route-1-room'), '-100999');
  await page.type(id('remote-route-1-label'), '#plan');
  await page.focus(id('remote-route-1-target')); await page.keyboard.press('ArrowDown'); await page.keyboard.press('ArrowDown');
  const updates = await count('update');
  await page.click(id('remote-edit-submit'));
  await savedBar();
  assert.equal(await count('update'), updates, 'routes alone send only setRoutes');
  const routes = await last('setRoutes');
  assert.deepEqual(Object.keys(routes).sort(), ['action', 'id', 'requestId', 'routes']);
  assert.equal(routes.id, 'c-tg000001');
  assert.deepEqual(routes.routes, [
    { id: 'r-1', room: '-100123', thread: null, label: '#bug-triage', target: { kind: 'agent', id: 'debugger' }, access: 'readOnly' },
    { room: '-100999', thread: null, label: '#plan', target: { kind: 'team', id: 'dev' }, access: null },
  ]);

  // Both changed: one save sends update and setRoutes. A failed half keeps its draft with the error in the bar; saving again sends only that half.
  await page.click(id('remote-route-add'));
  await page.type(id('remote-route-2-room'), 'bad');
  await showTab('settings');
  await selectAll(id('remote-edit-name')); await page.keyboard.type('업무 Telegram 2');
  const [updatesBefore, routesBefore] = [await count('update'), await count('setRoutes')];
  await page.click(id('remote-edit-submit'));
  await waitText(id('remote-savebar-error'), '방을 찾을 수 없어요.');
  assert.deepEqual([await count('update'), await count('setRoutes')], [updatesBefore + 1, routesBefore + 1]);
  assert.equal((await last('update')).name, '업무 Telegram 2');
  await showTab('access');
  await selectAll(id('remote-route-2-room')); await page.keyboard.type('-100777');
  await page.click(id('remote-edit-submit'));
  await savedBar();
  assert.deepEqual([await count('update'), await count('setRoutes')], [updatesBefore + 1, routesBefore + 2]);
  assert.equal((await last('setRoutes')).routes[2].room, '-100777');

  // Pairing on the overview: the code, its copy (the /pair command), a live countdown, the instruction; cancel.
  await showTab('overview');
  await page.click(id('remote-pair'));
  await page.waitForSelector(id('remote-pair-code'));
  assert.deepEqual(Object.keys(await last('pair')).sort(), ['action', 'id', 'requestId']);
  assert.equal(await text(id('remote-pair-code')), 'ABCD-EFGH');
  assert.equal(await text(id('remote-pair-hint')), '메신저에서 봇에게 /pair ABCD-EFGH를 보내세요');
  await copied('remote-pair-copy', '/pair ABCD-EFGH');
  const firstCount = await text(id('remote-pair-remaining'));
  assert.match(firstCount, /^남은 시간 [12]:\d\d$/);
  await page.waitForFunction(before => document.querySelector('[data-testid="remote-pair-remaining"]')?.textContent !== before, { timeout: 3000 }, firstCount);
  await page.click(id('remote-pair-cancel'));
  await page.waitForFunction(() => !document.querySelector('[data-testid="remote-pairing"]'));
  assert.equal((await last('cancelPairing')).id, 'c-tg000001');

  // A command's button waits for its answer; the answer's message is shown.
  await page.evaluate(() => { window.proof.hold = true; });
  await page.click(id('remote-test'));
  assert.equal(await page.$eval(id('remote-test'), el => el.disabled), true);
  await page.evaluate(() => window.proof.release());
  await waitText('[data-testid="remote-detail"] .setup-msg.ok', '@pomp_bot 연결을 확인했어요.');
  assert.equal(await page.$eval(id('remote-test'), el => el.disabled), false);

  // Elsewhere: the other window's name and "move to this window".
  await open('c-sl000002');
  assert.equal(await text(id('remote-detail-state')), '다른 창에서 연결 중 · PompTestbed');
  assert.equal(await text(id('remote-take-lease')), '이 창으로 가져오기');
  await page.click(id('remote-take-lease'));
  await page.waitForSelector(id('remote-takeover-pending'));
  const take = await last('takeLease');
  assert.deepEqual(Object.keys(take).sort(), ['action', 'id', 'requestId']); assert.equal(take.id, 'c-sl000002');

  // Webhook: its inbound URL (copied), its test error, advanced fields collapsed, and no per-thread policy without threads.
  await open('c-wh000003');
  assert.equal(await text(`${detailOf('c-wh000003')} ${id('remote-detail-type')}`), '웹훅');
  assert.equal(await text(id('remote-inbound-url')), 'http://127.0.0.1:47700/pomp/c-wh000003');
  await copied('remote-copy-inbound', 'http://127.0.0.1:47700/pomp/c-wh000003');
  await page.click(id('remote-test'));
  await waitText('[data-testid="remote-detail"] .setup-msg.error', '포트 47700을 열 수 없어요.');
  await showTab('settings');
  assert.equal(await page.$(id('remote-edit-field-markup')), null);
  await page.click(id('remote-edit-advanced'));
  await page.waitForSelector(id('remote-edit-field-markup'));
  assert.equal(await page.$eval(id('remote-edit-policy-thread'), el => el.disabled), true);

  // Mattermost keeps "/" for itself: pairing is "!pair CODE", in the instruction and in the copy.
  await open('c-mm000004');
  await showTab('overview');
  await page.click(id('remote-pair'));
  await page.waitForSelector(id('remote-pair-code'));
  assert.equal(await text(id('remote-pair-hint')), '메신저에서 봇에게 !pair ABCD-EFGH를 보내세요');
  await copied('remote-pair-copy', '!pair ABCD-EFGH');
  await page.click(id('remote-pair-cancel'));
  await page.waitForFunction(() => !document.querySelector('[data-testid="remote-pairing"]'));

  // Unsaved changes: closing or opening another connection asks (keep editing / discard / save); nothing is lost silently.
  await showTab('settings');
  await selectAll(id('remote-edit-name')); await page.keyboard.type('MM 바뀜');
  await page.waitForSelector(id('remote-savebar'));
  const sentBefore = await page.evaluate(() => window.proof.sent.length);
  await page.click(id('remote-detail-close'));
  await page.waitForSelector(id('remote-leave-question'));
  assert.equal(await text(id('remote-leave-question')), '저장하지 않은 변경이 있어요.');
  assert.ok(await page.$(detailOf('c-mm000004')), 'the detail stays while asking');
  await page.click(id('remote-leave-stay'));
  await page.waitForFunction(() => !document.querySelector('[data-testid="remote-leave-question"]'));
  assert.equal(await page.$eval(id('remote-edit-name'), el => el.value), 'MM 바뀜', 'keep editing keeps the draft');
  await page.click(id('remote-open-c-sl000002'));
  await page.waitForSelector(id('remote-leave-question'));
  await page.click(id('remote-leave-discard'));
  await page.waitForSelector(detailOf('c-sl000002'));
  assert.equal(await page.evaluate(() => window.proof.sent.length), sentBefore, 'discard sends nothing');
  await page.waitForFunction(() => document.querySelector('[data-testid="remote-connector-c-mm000004"] .remote-name')?.textContent === '사내 Mattermost');
  await selectAll(id('remote-edit-name')); await page.keyboard.type('Slack 바뀜');
  await page.click(id('remote-open-c-mm000004'));
  await page.waitForSelector(id('remote-leave-question'));
  await page.click(id('remote-leave-save'));
  await page.waitForSelector(detailOf('c-mm000004'));
  const saved = await last('update');
  assert.deepEqual([saved.id, saved.name], ['c-sl000002', 'Slack 바뀜'], 'save sends the draft, then moves on');
  // Leaving without changes asks nothing.
  await page.click(id('remote-detail-close'));
  await page.waitForFunction(() => !document.querySelector('[data-testid="remote-detail"]'));

  // Activity: latest first.
  assert.deepEqual(await page.$$eval('[data-testid="remote-activity-row"] .remote-activity-text', els => els.map(el => el.textContent)), ['포트가 사용 중이에요.', '빌드 상태 알려 줘']);

  // Typed secrets never stay on the page and are never in a command other than the one that carried them.
  const html = await page.evaluate(() => document.documentElement.outerHTML + [...document.querySelectorAll('input, textarea')].map(el => el.value).join('\n'));
  for (const secret of ['tg-secret-123', 'tg-secret-NEW']) assert.ok(!html.includes(secret), `${secret} is not rendered`);
  const carriers = await page.evaluate(() => window.proof.sent.filter(m => JSON.stringify(m).includes('tg-secret-')).map(m => m.payload.action));
  assert.deepEqual(carriers, ['create', 'update']);
  // Every command carries a request id.
  assert.ok((await page.evaluate(() => window.proof.sent.filter(m => m.type === 'remote/command'))).every(m => typeof m.payload.requestId === 'string' && m.payload.requestId));

  // Screens: the access tab with routes and the save bar; then, on a fresh page, the list with a connection's overview and pairing code.
  await mkdir(shots, { recursive: true });
  await open('c-tg000001');
  await showTab('access');
  await page.type(id('remote-route-1-label'), ' 회의');
  await page.$eval(id('remote-routes'), el => el.scrollIntoView({ block: 'start' }));
  await page.waitForSelector(id('remote-savebar'), { visible: true });
  await page.screenshot({ path: path.join(shots, 'remote-channels-access.png') });
  await page.goto(`${origin}/`, { waitUntil: 'load' });
  await page.waitForSelector(id('tab-remote'));
  await page.click(id('tab-remote'));
  await open('c-tg000001');
  await page.click(id('remote-pair'));
  await page.waitForSelector(id('remote-pair-code'));
  await page.screenshot({ path: path.join(shots, 'remote-channels.png') });
  assert.deepEqual(errors, []);
  console.log(`PASS remote channels (empty states, badge, Korean type names and groups, create with target+access, tabs, copy, !pair, sticky save bar, dirty guard, create/update secrets, pairing, routes, takeover, errors). Screenshots: ${path.join(shots, 'remote-channels.png')}, ${path.join(shots, 'remote-channels-access.png')}`);
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
