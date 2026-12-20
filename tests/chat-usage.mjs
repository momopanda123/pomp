// Real Edge/WebUI, with the usage acknowledgement and report delivered separately, as in Visual Studio.
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { checkBottomMeter } from './quota-meter-checks.mjs';

const root = fileURLToPath(new URL('../', import.meta.url));
const webui = path.join(root, 'src/Pomp.WebUI');
const puppeteer = createRequire(path.join(root, '.agents/webui/tools/package.json'))('puppeteer-core');
const { createServer } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-chat-usage-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
let browser;
try {
  await server.listen();
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run'] });
  const page = await browser.newPage(), errors = [];
  page.on('pageerror', error => errors.push(error.message));
  page.setDefaultTimeout(6500);
  page.setDefaultNavigationTimeout(30_000); // Initial navigation compiles the Vite graph; interaction deadlines stay short.
  await page.setViewport({ width: 950, height: 750 });
  await page.evaluateOnNewDocument(() => {
    const bridge = new EventTarget(), sent = [], root = 'C:\\usage-fixture';
    const deadlines = new Map(), schedule = window.setTimeout.bind(window), cancel = window.clearTimeout.bind(window);
    window.setTimeout = (fn, ms, ...args) => {
      const id = schedule(fn, ms, ...args);
      if (ms === 60_000) deadlines.set(id, () => fn(...args));
      return id;
    };
    window.clearTimeout = id => { deadlines.delete(id); cancel(id); };
    const emit = (type, payload) => bridge.dispatchEvent(new MessageEvent('message', { data: { type, payload } }));
    const ultra = 'google-ai-ultra', codex = 'openai-codex';
    const expires = new Date(Date.now() + 3600_000).toISOString();
    const separate = location.search === '?partners';
    const limits = percent => [
      { provider: codex, limits: [{ label: 'Weekly', usedFraction: separate ? percent / 100 : 0.24, status: 'ok' }] },
      { provider: ultra, limits: [{ label: 'Hydrogen', modelId: 'gemini-4-hydrogen', window: 'Allowance', resetsAt: expires, usedFraction: percent / 100, status: 'ok' }, { label: 'Neon', modelId: 'gemini-4-neon', window: 'Allowance', resetsAt: expires, usedFraction: 0.19, status: 'ok' }] },
    ];
    const fetchedAt = new Date().toISOString();
    const snapshots = new Map();
    let model = { provider: codex, id: 'codex-fixture' }, session = 'Source', usage = separate ? undefined : { fetchedAt, revision: 1, reports: limits(37) }, loading = false;
    let login = { state: 'idle' };
    const setup = requestId => emit('setup/state', { ...(requestId ? { requestId } : {}), login, keys: [], apiKeyProviders: [], providers: [ultra, codex].map(id => ({ id, name: id, kind: 'signIn', authenticated: true, available: true })), currentModel: model, usageLoading: loading, usage });
    const info = () => emit('session/info', { sessionId: session, sessionName: session, workingDirectory: root, model, isStreaming: false, hasPendingAsyncWork: false });
    const partner = { kind: 'agent', id: 'pomp' };
    const agents = [{ sessionId: 'Source', partner }, { sessionId: 'Dev', partner: { kind: 'agent', id: 'developer' } },
      { sessionId: 'Review', partner: { kind: 'agent', id: 'reviewer' } }];
    const tabs = () => emit('conversation/tabsState', { root, sessionId: session, partner: agents.find(row => row.sessionId === session)?.partner ?? partner, plans: [],
      tabs: separate ? agents : [{ sessionId: 'Source', partner }, ...(session === 'Source' ? [] : [{ sessionId: session, partner, title: session }])] });
    bridge.postMessage = frame => {
      sent.push(frame);
      if (frame.type === 'ui/ready') setTimeout(() => { window.fixture.locale('en-US', location.search === '?remaining' ? true : undefined); emit('bridge/state', { state: 'running' }); tabs(); info(); setup(); }, 0);
      if (frame.type === 'setup/command' && frame.payload.action === 'listUsage') {
        loading = true;
        const owner = session;
        // A detached tab's acknowledgement may never reach the page.
        if (!separate || owner !== 'Source') setTimeout(() => { if (session === owner) setup(frame.payload.requestId); }, 0);
      }
      if (frame.type === 'conversation/tab' && frame.payload.action === 'activate') setTimeout(() => {
        snapshots.set(session, { usage, loading });
        session = frame.payload.sessionId;
        ({ usage, loading = false } = snapshots.get(session) ?? {});
        emit('session/newResult', { requestId: frame.payload.requestId, status: 'completed' });
        tabs(); info();
        if (session !== 'Review') setup();
      }, 0);
      if (frame.type === 'session/new') setTimeout(() => { session = 'Other'; emit('session/newResult', { requestId: frame.payload.requestId, status: 'completed' }); tabs(); info(); setup(); }, 0);
    };
    (window.chrome ??= {}).webview = bridge;
    window.fixture = {
      requests: () => sent.filter(m => m.type === 'setup/command' && m.payload.action === 'listUsage').length,
      login(state) { login = { state, provider: ultra }; setup(); },
      locale(locale, showRemainingQuota) { emit('host/hello', { version: 'test', locale, ...(showRemainingQuota === undefined ? {} : { showRemainingQuota }) }); },
      expireLookup() { for (const [id, done] of [...deadlines]) { window.clearTimeout(id); done(); } },
      modelCalls: () => sent.filter(m => m.type === 'chat/send' || m.type === 'chat/steer').length,
      setModel(provider, id) { model = provider ? { provider, id } : undefined; info(); setup(); },
      report(provider, id, report) { model = provider ? { provider, id } : undefined; loading = false; usage = report; info(); setup(); },
      publishSetup: () => setup(),
      complete(percent, failure) { loading = false; usage = { fetchedAt, revision: (usage?.revision ?? 0) + 1, reports: percent == null ? [] : limits(percent), ...(failure ? { error: failure } : {}) }; setup(); },
    };
  });
  await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/`);
  const id = name => `[data-testid="${name}"]`;
  const input = id('composer-input'), transcript = '.transcript-content';
  const command = async name => { await page.waitForSelector(`${input}:enabled`); await page.type(input, name); await page.click(id('send')); };
  const text = selector => page.$eval(selector, el => el.innerText);
  const show = (selector, part) => page.waitForFunction((sel, s) => document.querySelector(sel)?.innerText.includes(s), {}, selector, part);
  const requests = () => page.evaluate(() => window.fixture.requests());
  const begin = async () => { const n = await requests(); await command('/usage'); await page.waitForFunction(previous => window.fixture.requests() > previous, {}, n); assert.equal(await page.$eval('#page-chat', el => el.hidden), false); };
  const complete = (percent, failure) => page.evaluate((p, f) => window.fixture.complete(p, f), percent, failure);

  await page.waitForSelector(id('quota-next') + ':enabled'); await page.click(id('quota-next'));
  await show(id('quota-open'), '37%'); assert.match(await text(id('quota-open')), /Hydrogen/);
  await page.click(id('quota-open')); await show(id('quota-popover'), '19%'); await page.keyboard.press('Escape');
  await page.evaluate(() => window.fixture.setModel()); await show(id('quota-provider'), 'OpenAI');
  await page.click(id('quota-next')); await show(id('quota-open'), '37%');
  await page.evaluate(() => window.fixture.setModel('google-ai-ultra', 'unlisted-gemini'));
  await show(id('quota-open'), '37%');
  await page.evaluate(() => window.fixture.setModel('google-ai-ultra', 'gemini-4-neon'));
  await show(id('quota-open'), '19%'); assert.doesNotMatch(await text(id('quota-open')), /37%/);

  await begin(); const pendingCount = await requests();
  await command('/usage'); assert.equal(await requests(), pendingCount, 'repeat submissions share a pending lookup');
  assert.doesNotMatch(await text(transcript), /37%|24%/, 'acknowledgement must not print the cached quotas');
  await complete(61.7); await show(transcript, '62%');
  const result = await text(transcript); for (const field of ['Google AI Ultra', 'Hydrogen', 'Neon', '19%', '24%']) assert.ok(result.includes(field), field);
  assert.match(result, /reset/i); assert.equal(await page.$eval('#page-chat', el => el.hidden), false);

  await begin(); await complete(null); await page.waitForFunction(sel => /no (?:usage|account)|(?:not|no).*reported|unavailable/i.test(document.querySelector(sel)?.innerText ?? ''), {}, transcript);
  await begin(); await complete(93, 'Quota service timed out'); await show(transcript, 'Quota service timed out');
  assert.doesNotMatch(await text(transcript), /93%/, 'on lookup failure the retained limits are not a fresh result');
  await begin(); await page.evaluate(() => window.fixture.expireLookup()); await show(transcript, 'Try /usage again');
  await complete(87); assert.doesNotMatch(await text(transcript), /87%/, 'a late completion must not overwrite the timed-out command');
  await page.click(id('quota-refresh')); await page.waitForSelector(`${id('quota-refresh')}:disabled`);
  await command('/usage'); await complete(84); await show(transcript, '84%');
  await begin(); await page.click(id('new-session')); await page.waitForSelector('.partner-tab.active[data-session-id="Other"]');
  await complete(78); await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
  assert.doesNotMatch(await text(transcript), /78%/, 'late quota results must not appear in a different chat');
  for (const name of ['/accounts', '/login']) { await command(name); await page.waitForSelector('#page-accounts:not([hidden])'); await page.click(id('tab-chat')); }
  const ultra = 'google-ai-ultra', neon = 'gemini-4-neon';
  const report = data => page.evaluate((p, m, u) => window.fixture.report(p, m, u), ultra, neon, { fetchedAt: new Date().toISOString(), ...data });
  const denied = { reports: [], unreportedProviders: [ultra], reauthProviders: [ultra] };
  await report(denied);
  await show(id('quota-meter'), 'Sign in again');
  await begin(); await report({ ...denied, revision: 100 });
  await show(transcript, 'Google AI Ultra · Sign in again');
  await command('/accounts'); await show(id('account-google-ai-ultra'), 'Sign in again');
  const n = await requests();
  await page.click(id('usage-refresh')); await page.waitForSelector(`${id('usage-refresh')}:disabled`);
  await page.evaluate(() => window.fixture.login('running'));
  await page.waitForSelector(`${id('logout-google-ai-ultra')}:disabled`);
  await page.evaluate(() => window.fixture.login('succeeded'));
  await page.waitForSelector(`${id('logout-google-ai-ultra')}:enabled`);
  assert.equal(await requests(), n + 1, 'do not race a running pre-login lookup');
  await report(denied);
  await page.waitForFunction(count => window.fixture.requests() === count + 2, {}, n);
  await report({ reports: [{ provider: ultra, limits: [{ label: 'Monthly', window: 'Monthly', shared: true, usedFraction: 0.375, status: 'ok' }] }] });
  await show(id('account-google-ai-ultra'), '38%');
  await page.click(id('tab-chat')); await show(id('quota-open'), '38%');
  assert.equal(await requests(), n + 2, 'the new login gets exactly one fresh lookup');
  await checkBottomMeter(page, process.argv[2]);
  assert.equal(await page.evaluate(() => window.fixture.modelCalls()), 0);
  // A new document receives the host's saved preference in its first hello, before setup/state.
  await page.goto(new URL('?remaining', page.url()).href);
  await show(id('quota-open'), '76% left');
  await page.click(id('model-chip'));
  await page.waitForSelector(id('model-popover-search'), { visible: true });
  assert.equal(await page.$(`${id('model-popover')} .usage-bar`), null);
  assert.doesNotMatch(await text(id('model-popover')), /76%/);
  await show(id('quota-open'), '76% left');
  await page.keyboard.press('Escape');
  await command('/accounts'); await page.waitForSelector('#page-accounts:not([hidden])');
  await show('#page-accounts .acct-list', '76% left');
  // Actual partner buttons, same provider/model, all within one automatic refresh interval.
  await page.goto(new URL('?partners', page.url()).href);
  const activate = async session => {
    const tab = `.partner-tab[data-session-id="${session}"]`;
    await page.click(`${tab} [role="tab"]`);
    await page.waitForSelector(`${tab}.active`);
    await page.waitForSelector(`${input}:enabled`);
  };
  await show(id('quota-meter'), 'Checking usage');
  assert.equal(await requests(), 1);
  await activate('Dev');
  await page.waitForFunction(() => window.fixture.requests() === 2);
  await show(id('quota-meter'), 'Checking usage');
  await complete(52);
  await show(id('quota-open'), '52%');
  if (process.env.SHOT_DIR) await page.screenshot({ path: path.join(process.env.SHOT_DIR, 'agent-quota.png') });
  await activate('Review');
  // The setup snapshot can arrive after session/info, replacing a fresh report by an empty cache.
  await page.evaluate(() => window.fixture.publishSetup());
  await show(id('quota-meter'), 'Checking usage');
  assert.equal(await requests(), 3);
  await complete(48);
  await show(id('quota-open'), '48%');
  await activate('Dev');
  await show(id('quota-open'), '52%');
  await activate('Source');
  await show(id('quota-meter'), 'Checking usage');
  assert.equal(await requests(), 3, 'Revisiting a fresh or already loading tab must not duplicate lookups');
  await complete(50);
  await show(id('quota-open'), '50%');
  assert.deepEqual(errors, []);
  console.log('PASS: Ultra carousel, unmatched and exact model; /usage fresh chat report, pending coalescence, reset, empty/error, session switch, no model call; /accounts and /login navigation.');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
