// Real React chat header, history dropdown, partner tabs, and top badges in disposable Edge.
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const webui = path.join(root, 'src/Pomp.WebUI');
const puppeteer = createRequire(path.join(root, '.agents/webui/tools/package.json'))('puppeteer-core');
const { createServer } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-bg-sessions-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0, hmr: false } });
const shotDir = process.env.SHOT_DIR || '';
let browser;

try {
  await server.listen();
  browser = await puppeteer.launch({
    executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
    headless: true,
    userDataDir: path.join(temp, 'edge'),
    args: ['--no-first-run', '--disable-background-networking'],
  });
  const page = await browser.newPage();
  await page.setRequestInterception(true);
  page.on('request', r => {
    const u = new URL(r.url());
    void (u.hostname === '127.0.0.1' || ['data:', 'blob:'].includes(u.protocol) ? r.continue() : r.abort());
  });
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  const id = key => `[data-testid="${key}"]`;
  const visible = (sel, timeout = 8000) => page.waitForSelector(sel, { visible: true, timeout });
  const gone = (sel, timeout = 8000) => page.waitForSelector(sel, { hidden: true, timeout });
  const click = async key => (await visible(`${id(key)}:enabled`)).click();
  const shot = async name => {
    if (!shotDir) return;
    await mkdir(shotDir, { recursive: true });
    await page.screenshot({ path: path.join(shotDir, `${name}.png`) });
  };
  const load = async (query, width = 320) => {
    await page.setViewport({ width, height: 760 });
    await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&autosend=0&remoteTab=0&${query}`);
    await visible(`${id('composer-input')}:enabled`, 20000);
    await visible(id('partner-tab-agent:pomp'));
  };
  const sendMessage = async text => {
    const input = await visible(`${id('composer-input')}:enabled`);
    await input.focus();
    await page.keyboard.sendCharacter(text);
    await page.keyboard.press('Enter');
    await visible(id('stop'));
  };

  // 1. Single-tab background switch, running dot, unseen completion dot surviving idle auto-reap, and clearing on reopen.
  await load('locale=ko&speed=1&bgIdleMs=350&maxBg=5', 320);
  const firstId = await page.$eval(id('partner-tab-agent:pomp'), el => el.dataset.sessionId);
  await sendMessage('백그라운드 테스트 첫 작업');

  // Switch to a new session while busy: single POMP tab remains (no duplicate tab), previous session keeps running in background.
  await click('new-session');
  await page.waitForFunction(prev => document.querySelector('[data-testid="partner-tab-agent:pomp"]')?.dataset.sessionId !== prev, { timeout: 8000 }, firstId);
  const tabCount = await page.$$eval('.partner-tab', els => els.length);
  assert.equal(tabCount, 1, 'Same-agent new session while busy must keep a single tab, not spawn POMP (2)');
  await visible(`${id('session-quick-dot')}[data-state="running"]`);

  // Open conversation dropdown: pinned background list shows running session with spinner + stop button, no duplicate in regular list.
  await click('session-quick');
  await visible(id('session-bg-list'));
  await visible(`${id(`session-bg-row-${firstId}`)}[data-state="running"]`);
  await visible(id(`session-bg-spinner-${firstId}`));
  await visible(id(`session-bg-stop-${firstId}`));
  const bgRowText = await page.$eval(id(`session-bg-row-${firstId}`), el => el.innerText);
  assert.match(bgRowText, /실행 중/);
  await shot('bg-running-dropdown-320');
  await page.keyboard.press('Escape');
  await gone(id('sessions-panel'));

  // Switch away to Work tab so we verify top Chat tab red badge fires when background session completes.
  await click('tab-work');
  await visible(`${id('tab-chat')} .tab-count`, 15000);
  const chatBadge = await page.$eval(`${id('tab-chat')} .tab-count`, el => el.textContent.trim());
  assert.ok(Number(chatBadge) >= 1, `Chat tab badge must count unseen completed background session, got: ${chatBadge}`);

  // Return to Chat tab: session-quick shows unseen completion red dot even after bgIdleMs auto-reaps the idle engine.
  await click('tab-chat');
  await visible(`${id('session-quick-dot')}[data-state="done"]`, 10000);
  await new Promise(r => setTimeout(r, 550)); // Let bgIdleMs (350ms) auto-reap the idle background engine.
  await visible(`${id('session-quick-dot')}[data-state="done"]`);

  // Open dropdown: unseen completed row still shown with '완료' badge, unseen dot (no spinner), and no stop button.
  await click('session-quick');
  await visible(`${id(`session-bg-row-${firstId}`)}[data-state="done"]`);
  assert.equal(await page.$(id(`session-bg-spinner-${firstId}`)), null, 'Completed background session must replace spinner with done dot');
  assert.equal(await page.$(id(`session-bg-stop-${firstId}`)), null, 'Completed background session must not show stop button');
  const doneRowText = await page.$eval(id(`session-bg-row-${firstId}`), el => el.innerText);
  assert.match(doneRowText, /완료/);
  await shot('bg-done-unseen-320');

  // Clicking the completed background row switches back to it and clears the unseen completion dot.
  await click(`session-bg-open-${firstId}`);
  await page.waitForFunction(expected => document.querySelector('[data-testid="partner-tab-agent:pomp"]')?.dataset.sessionId === expected, { timeout: 8000 }, firstId);
  await gone(id('session-quick-dot'));

  // 2. Inactive agent tab shows running -> unseen done dot when its hidden background session finishes.
  await load('locale=ko&speed=2&bgIdleMs=5000&maxBg=5', 320);
  const bgRunId = await page.$eval(id('partner-tab-agent:pomp'), el => el.dataset.sessionId);
  await sendMessage('다른 탭에서 볼 백그라운드 작업');
  await click('new-session');
  await page.waitForFunction(prev => document.querySelector('[data-testid="partner-tab-agent:pomp"]')?.dataset.sessionId !== prev, { timeout: 8000 }, bgRunId);
  // Open Architect tab so POMP tab becomes inactive.
  await click('partner-chip');
  const archOption = await visible('[data-testid="partner-popover"] [role="option"]');
  const archButtons = await page.$$('[data-testid="partner-popover"] [role="option"]');
  for (const btn of archButtons) {
    const label = await btn.evaluate(el => el.innerText);
    if (label.includes('설계자')) { await btn.click(); break; }
  }
  void archOption;
  await visible(`${id('partner-tab-agent:architect')}.active`);
  await visible(`${id('partner-tab-dot-agent:pomp')}[data-mark="done"]`, 15000);
  await shot('bg-partner-tab-done-320');

  // 3. Manual stop from SessionHistory stops the background session WITHOUT lighting up an unseen completion dot.
  await load('locale=ko&speed=1&bgIdleMs=1000&maxBg=5', 320);
  const stoppedId = await page.$eval(id('partner-tab-agent:pomp'), el => el.dataset.sessionId);
  await sendMessage('수동 중단 테스트');
  await click('new-session');
  await page.waitForFunction(prev => document.querySelector('[data-testid="partner-tab-agent:pomp"]')?.dataset.sessionId !== prev, { timeout: 8000 }, stoppedId);
  await click('session-quick');
  await click(`session-bg-stop-${stoppedId}`);
  await page.keyboard.press('Escape');
  await gone(id('session-quick-dot'));

  // 4. Waiting approval background session shows red count badge on session-quick and warning close confirmation on partner tab.
  await load('locale=ko&speed=1&bgIdleMs=60000&maxBg=5', 320);
  await page.evaluate(() => {
    const emit = (type, payload) => window.pompMockHost.emit({ type, payload });
    const root = 'C:\\repo\\Pomp';
    const currentId = document.querySelector('[data-testid="partner-tab-agent:pomp"]')?.dataset.sessionId;
    emit('conversation/tabsState', {
      root,
      sessionId: currentId,
      partner: { kind: 'agent', id: 'pomp' },
      plans: [],
      tabs: [
        { sessionId: currentId, partner: { kind: 'agent', id: 'pomp' }, title: 'POMP', isRunning: false },
        { sessionId: 'other-arch', partner: { kind: 'agent', id: 'architect' }, title: '설계자', isRunning: false },
      ],
      backgroundSessions: [
        { sessionId: 'bg-wait-1', partner: { kind: 'agent', id: 'pomp' }, title: '권한 요청 대기 작업', isRunning: true, waiting: true, completedUnseen: false, isLive: true },
        { sessionId: 'bg-done-1', partner: { kind: 'agent', id: 'pomp' }, title: '이미 끝난 작업', isRunning: false, waiting: false, completedUnseen: true, isLive: false },
      ],
    });
  });
  await visible(id('session-quick-badge'));
  assert.equal(await page.$eval(id('session-quick-badge'), el => el.textContent.trim()), '2', 'Quick badge must sum waiting + unseen completed');
  await click('session-quick');
  const bgOrder = await page.$$eval('[data-testid^="session-bg-row-"]', els => els.map(el => [el.dataset.testid, el.dataset.state]));
  assert.deepEqual(bgOrder, [['session-bg-row-bg-wait-1', 'waiting'], ['session-bg-row-bg-done-1', 'done']], 'Waiting session must sort ahead of completed session');
  await shot('bg-waiting-and-done-320');
  await page.keyboard.press('Escape');

  // Closing POMP tab while a background session is active asks for confirmation mentioning background conversations.
  await click('partner-close-agent:pomp');
  const confirmText = await (await visible(id('partner-close-confirm'))).evaluate(el => el.innerText);
  assert.match(confirmText, /백그라운드 대화 1개/);
  await click('partner-close-cancel');
  await gone(id('partner-close-confirm'));

  // 5. Concurrency cap (?maxBg=1): starting a second busy background session refuses with localized limit notice.
  await load('locale=ko&speed=1&bgIdleMs=60000&maxBg=1', 360);
  const cap1 = await page.$eval(id('partner-tab-agent:pomp'), el => el.dataset.sessionId);
  await sendMessage('상한 테스트 1');
  await click('new-session');
  await page.waitForFunction(prev => document.querySelector('[data-testid="partner-tab-agent:pomp"]')?.dataset.sessionId !== prev, { timeout: 8000 }, cap1);
  const cap2 = await page.$eval(id('partner-tab-agent:pomp'), el => el.dataset.sessionId);
  await sendMessage('상한 테스트 2');
  await click('new-session');
  await page.waitForFunction(() => document.body.innerText.includes('상한(1개)'), { timeout: 8000 });
  assert.equal(await page.$eval(id('partner-tab-agent:pomp'), el => el.dataset.sessionId), cap2, 'Refused new-session at cap must keep current session intact');

  // 6. One conversation's state never survives into another one, nor past a lost connection.
  const ROOT = 'C:\\repo\\Pomp';
  const emit = (...messages) => page.evaluate(list => {
    for (const [type, payload] of list) window.pompMockHost.emit({ type, payload });
  }, messages);
  const info = sessionId => ['session/info', { sessionId, workingDirectory: ROOT, isStreaming: false, hasPendingAsyncWork: false }];
  const tabsState = (current, others = []) => ['conversation/tabsState', { root: ROOT, sessionId: current, partner: { kind: 'agent', id: 'pomp' }, plans: [], backgroundSessions: [],
    tabs: [current, ...others].map((sessionId, index) => ({ sessionId, partner: { kind: 'agent', id: index ? 'architect' : 'pomp' }, title: sessionId, isRunning: false })) }];
  const worker = (id, status = 'running') => ({ id, agent: 'reviewer', description: `Task ${id}`, status, team: 'feature-dev', lastUpdate: Date.now(), progress: { durationMs: 1000 } });
  const jobs = (sessionId, state, list, message = '') => ['workspace/backgroundState', { root: ROOT, sessionId, state, message, controlVersion: 0, stopAvailable: true,
    controlPending: false, controlMessage: '', controlRequestId: '', jobs: list }];
  const label = key => page.$eval(id(key), el => el.innerText.trim());

  await load('locale=en&speed=1');
  const own = await page.$eval(id('partner-tab-agent:pomp'), el => el.dataset.sessionId);
  await click('tab-history');
  await click('history-tab-team');
  await emit(jobs(own, 'unavailable', [worker('pomp-own')], 'own workers'));
  await visible(id('run-stop-pomp-own'));
  assert.equal(await label('running-status-pomp-own'), 'Running', 'A host worker of the open conversation is current without the engine list');
  // Another conversation's snapshot changes nothing here.
  await emit(jobs('someone-else', 'unavailable', [worker('pomp-foreign')]), jobs('someone-else', 'loading', [worker('pomp-foreign')]), ['chat/notice', { level: 'info', message: 'after foreign' }]);
  await page.waitForFunction(() => document.querySelector('#page-chat')?.textContent.includes('after foreign'));
  assert.equal(await page.$(id('running-row-pomp-foreign')), null);
  await visible(id('run-stop-pomp-own'));
  // The connection is lost and returns. The old snapshot stays a record until the host reports the new engine's jobs.
  await emit(['bridge/state', { state: 'reconnecting' }]);
  await gone(id('run-stop-pomp-own'));
  await emit(['bridge/state', { state: 'running' }], ['chat/notice', { level: 'info', message: 'after reconnect' }]);
  await page.waitForFunction(() => document.querySelector('#page-chat')?.textContent.includes('after reconnect'));
  assert.equal(await page.$(id('run-stop-pomp-own')), null, 'A snapshot from before the reconnect offers no Stop');
  assert.notEqual(await label('running-status-pomp-own'), 'Running', 'A snapshot from before the reconnect is not live');
  // A snapshot that overtakes the bridge's `running` belongs to the new connection.
  await emit(['bridge/state', { state: 'starting' }], jobs(own, 'loading', [worker('pomp-next')]), ['bridge/state', { state: 'running' }]);
  await visible(id('run-stop-pomp-next'));

  // The next conversation's messages arrive before React has committed the one before it: its jobs are kept.
  await page.evaluate(({ first, rest }) => {
    const { setTimeout: real } = window;
    window.pompMockHost.emit({ type: first[0], payload: first[1] });
    const held = [];
    window.setTimeout = fn => { held.push(fn); return 0; };
    for (const [type, payload] of rest) window.pompMockHost.emit({ type, payload });
    window.setTimeout = (fn, ms, ...args) => {
      if (fn.name !== 'flush') return real(fn, ms, ...args);
      window.setTimeout = real;
      return real(() => { fn(); held.forEach(deliver => deliver()); }, ms);
    };
  }, { first: info('rapid-1'), rest: [info('rapid-2'), jobs('rapid-2', 'live', [worker('job-rapid')])] });
  await visible(id('running-row-job-rapid'));

  // The page gave up its request when the connection was lost, but the host still finished the switch: only the new conversation shows.
  await load('locale=en&speed=1');
  const left = await page.$eval(id('partner-tab-agent:pomp'), el => el.dataset.sessionId);
  await emit(['chat/turnStarted', { promptId: 'left-turn', text: 'Question of the left chat' }],
    ['permission/request', { requestId: 'left-permission', source: 'hostTool', kind: 'exec', toolName: 'run_terminal', title: 'Left chat permission' }]);
  await page.waitForFunction(() => document.querySelector('#page-chat')?.innerText.includes('Left chat permission'));
  await emit(['session/newResult', { requestId: 'abandoned', status: 'completed' }], tabsState('chat-new', [left]), info('chat-new'));
  await visible('.partner-tab[data-session-id="chat-new"].active');
  await page.waitForFunction(() => !document.querySelector('#page-chat').innerText.includes('Question of the left chat'), { timeout: 3000 })
    .catch(() => assert.fail('The left conversation\'s transcript is shown in the new one'));
  assert.doesNotMatch(await page.$eval('#page-chat', el => el.innerText), /Left chat permission/, 'The left conversation\'s approval is not offered in the new one');
  await page.waitForFunction(() => !document.querySelector('[data-testid="stop"]'));

  // An agent and a team work at the same time: each keeps its own messages and its own Stop across switches.
  await load('locale=en&speed=0.5', 420);
  const agentTab = await page.$eval(id('partner-tab-agent:pomp'), el => el.dataset.sessionId);
  const chatText = () => page.$eval('.transcript', el => el.innerText);
  await sendMessage('Work of the agent chat');
  await click('partner-chip');
  await visible(`${id('partner-popover')} [role="option"]`);
  await page.evaluate(() => [...document.querySelectorAll('[data-testid="partner-popover"] [role="option"]')].find(el => el.innerText.includes('기능 개발팀')).click());
  await visible(`${id('partner-tab-team:feature-dev')}.active`);
  const teamTab = await page.$eval(id('partner-tab-team:feature-dev'), el => el.dataset.sessionId);
  await sendMessage('Work of the team chat');
  await visible(`${id('partner-tab-dot-agent:pomp')}[data-mark="running"]`);
  assert.doesNotMatch(await chatText(), /Work of the agent chat/);
  await (await visible(`${id('partner-tab-agent:pomp')} [role="tab"]`)).click();
  await visible(id('stop'));
  await visible(`${id('partner-tab-dot-team:feature-dev')}[data-mark="running"]`);
  await page.waitForFunction(() => document.querySelector('.transcript')?.innerText.includes('Work of the agent chat'));
  assert.doesNotMatch(await chatText(), /Work of the team chat/);
  await click('stop');
  await gone(id('stop'));
  assert.deepEqual(await page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'chat/stop').map(m => m.payload.sessionId)), [agentTab]);
  await visible(`${id('partner-tab-dot-team:feature-dev')}[data-mark="running"]`);
  await (await visible(`${id('partner-tab-team:feature-dev')} [role="tab"]`)).click();
  await visible(id('stop'));
  await page.waitForFunction(() => document.querySelector('.transcript')?.innerText.includes('Work of the team chat'));
  assert.doesNotMatch(await chatText(), /Work of the agent chat/);
  await click('stop');
  await gone(id('stop'));
  assert.equal(await page.evaluate(() => window.pompMockHost.sent.findLast(m => m.type === 'chat/stop').payload.sessionId), teamTab);

  await load('locale=en&speed=1');
  // Screen control belongs to the conversation that switched it on. A live one replays before its own panels arrive.
  const computer = desktop => ['computer/state', { policy: 'perConversation', available: true, desktop, pending: false, browser: false, acpScope: null, message: null, ownerElsewhere: null }];
  await emit(computer(true));
  await visible(`${id('computer-toggle')}[aria-pressed="true"]`);
  await emit(['session/newResult', { status: 'completed', replaySessionId: 'chat-live' }], tabsState('chat-live', ['chat-new']), info('chat-live'),
    ['chat/replayBegin', {}], ['chat/turnStarted', { promptId: 'live-turn', text: 'Question of the live chat' }], ['chat/replayEnd', {}]);
  await page.waitForFunction(() => document.querySelector('.transcript')?.innerText.includes('Question of the live chat'));
  assert.equal(await page.$(`${id('computer-toggle')}[aria-pressed="true"]`), null, 'The left conversation\'s screen control is not shown as this one\'s');
  await emit(computer(false));
  await visible(`${id('computer-toggle')}[aria-pressed="false"]`);

  // A side question whose engine went away has ended: a new one can be asked after the reconnect.
  await load('locale=en&speed=1');
  const ask = await visible(`${id('composer-input')}:enabled`);
  await ask.focus();
  await page.keyboard.sendCharacter('/btw What is running?');
  await page.keyboard.press('Enter');
  await visible('.btw-status.running');
  await emit(['bridge/state', { state: 'reconnecting' }]);
  await visible('.btw-status.interrupted', 3000);
  await emit(['bridge/state', { state: 'running' }]);
  await (await visible(`${id('btw-input')}:enabled`)).type('And now?');
  await visible(`${id('btw-ask')}:enabled`);

  assert.deepEqual(errors, []);
  console.log('PASS: background-sessions (single-tab switch, running/waiting/unseen-done dots, idle auto-reap persistence, manual stop, tab close confirm, concurrency cap, conversation and reconnect isolation).');
} finally {
  if (browser) await browser.close();
  await server.close();
  await rm(temp, { recursive: true, force: true });
}
