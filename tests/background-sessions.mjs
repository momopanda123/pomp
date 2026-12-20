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
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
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

  assert.deepEqual(errors, []);
  console.log('PASS: background-sessions (single-tab switch, running/waiting/unseen-done dots, idle auto-reap persistence, manual stop, tab close confirm, concurrency cap).');
} finally {
  if (browser) await browser.close();
  await server.close();
  await rm(temp, { recursive: true, force: true });
}
