// Real WebUI with a local protocol fixture. No CLI, account or workspace access.
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const webui = path.join(root, 'src/Pomp.WebUI');
const puppeteer = createRequire(path.join(root, '.agents/webui/tools/package.json'))('puppeteer-core');
const { createServer } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-acp-context-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
let browser;
try {
  await server.listen();
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run', '--disable-background-networking'] });
  const page = await browser.newPage(), errors = [];
  page.on('pageerror', error => errors.push(error.message));
  page.setDefaultTimeout(6500);
  page.setDefaultNavigationTimeout(30_000);
  await page.setViewport({ width: 910, height: 760 });
  await page.evaluateOnNewDocument(() => {
    const bridge = new EventTarget(), requests = [], root = 'C:\\context-fixture';
    const standalone = location.search === '?standalone';
    const sessionId = standalone ? 'acp:example' : 'native-owner';
    const partner = { kind: 'agent', id: 'pomp' };
    const emit = (type, payload) => bridge.dispatchEvent(new MessageEvent('message', { data: { type, payload } }));
    const info = (model, contextUsage, isStreaming = false) => emit('session/info', { sessionId, workingDirectory: root, model, contextUsage, isStreaming });
    const acp = (usage, contextWindow, isStreaming) => info({ provider: 'antigravity-acp', id: 'gemini-4-neon', contextWindow }, usage, isStreaming);
    const native = () => info({ provider: 'fake', id: 'native' }, { tokens: 75000, contextWindow: 200000, percent: 37.5,
      breakdown: { systemPrompt: 5000, systemTools: 10000, hostTools: 6000, mcpTools: 500, systemContext: 1500, skills: 500,
        messages: 58000, autoCompactBuffer: 40000, free: 85000, contextWindow: 200000, measuredAt: '2026-01-01T00:00:00Z' } });
    const projected = ({ tokens = 0, contextWindow = 0, messages = 0, streaming = false, estimated = false } = {}) =>
      acp({ tokens, contextWindow, percent: 0, estimated,
        breakdown: { systemPrompt: 1200, systemTools: 1500, hostTools: 1100, mcpTools: 400, systemContext: 499, skills: 1, messages,
          messagesEstimated: true, autoCompactBuffer: 0, free: Math.max(0, contextWindow - tokens), contextWindow,
          measuredAt: `2026-01-01T00:00:${messages ? '02' : '01'}Z` } }, contextWindow, streaming);
    bridge.postMessage = ({ type, payload }) => {
      if (type === 'ui/ready') setTimeout(() => {
        emit('host/hello', { version: 'test', locale: standalone ? 'ko-KR' : 'en-US', includeEditorContextByDefault: false });
        emit('bridge/state', { state: 'running' });
        emit('conversation/tabsState', { root, sessionId, partner, plans: [], tabs: [{ sessionId, partner }] });
        if (standalone) projected({ tokens: 3200, estimated: true }); else native();
        emit('setup/state', { login: { state: 'idle' }, keys: [], apiKeyProviders: [], providers: [] });
      }, 0);
      if (type === 'workspace/countBasketTokens') requests.push(payload);
    };
    (window.chrome ??= {}).webview = bridge;
    window.fixture = { requests, native, acp, projected, reply(requestId, tokens) {
      emit('workspace/basketTokens', { requestId, ok: true, tokens, editorContext: tokens, attachments: 0 });
    } };
  });
  const id = name => `[data-testid="${name}"]`;
  const value = `${id('context-meter')} .meter-value`;
  const meter = `${id('context-meter')} [role="meter"]`;
  const waitText = (selector, text) => page.waitForFunction((s, part) => document.querySelector(s)?.textContent.includes(part), {}, selector, text);
  const number = 1048576;
  for (const standalone of [false, true]) {
    await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/${standalone ? '?standalone' : ''}`);
    if (standalone) {
      await waitText(value, '3.2k');
      assert.doesNotMatch(await page.$eval(value, el => el.textContent), /≈|</);
      await page.waitForSelector(id('context-bar-seg-skills'), { visible: true });
      // An old engine frame under an ACP session id must not lend it a native window or breakdown.
      await page.evaluate(() => window.fixture.native());
    } else {
      await waitText(value, '75k');
      await page.evaluate(() => window.fixture.acp());
    }
    await waitText(value, '—');
    assert.equal(await page.$eval(id('context-meter'), el => el.title), standalone ? '컨텍스트' : 'Context');
    assert.equal(await page.$(id('context-meter-open')), null);
    assert.equal(await page.$(meter), null);
    assert.doesNotMatch(await page.$eval(value, el => el.textContent), /%|75k|200k/);

    await page.evaluate(size => window.fixture.acp(undefined, size), number);
    await waitText(value, '— / 1M');
    assert.equal(await page.$(meter), null, 'no fabricated zero before the first inference');
    const editor = id('editor-context');
    if ((await page.$eval(editor, el => el.ariaPressed)) !== 'true') await page.click(editor);
    await page.waitForFunction(() => window.fixture.requests.some(row => row.includeEditorContext));
    const request = await page.evaluate(() => window.fixture.requests.findLast(row => row.includeEditorContext));
    assert.equal(request.sessionId, standalone ? 'acp:example' : 'native-owner');
    await page.evaluate(id => window.fixture.reply(id, 1512), request.requestId);
    await page.waitForSelector(id('context-bar-seg-basket'), { visible: true });
    await page.click(id('context-meter-open'));
    await waitText(id('context-seg-basket'), '≈1.5k');
    assert.equal(await page.$(id('context-seg-free')), null);

    // A prompt is present before the first inference. Zero reported usage and no known window
    // must not hide the breakdown, invent a percentage, or clear the editor estimate.
    await page.evaluate(() => window.fixture.projected());
    await waitText(value, '3.2k');
    assert.equal(await page.$(meter), null);
    assert.doesNotMatch(await page.$eval(id('context-meter'), el => el.title), /%|reported|한도|받지|추정치|estimated/i);
    assert.equal(await page.$(id('context-seg-free')), null);
    await waitText(id('context-seg-context'), standalone ? '지식' : 'knowledge');
    const parts = { prompt: '1.2k', tools: '1.1k', mcp: '≈400', context: '499', skills: '1', messages: '≈0', basket: '≈1.5k' };
    for (const [key, expected] of Object.entries(parts)) {
      assert.equal(await page.$eval(`${id(`context-seg-${key}`)} .ctx-tokens`, el => el.textContent), expected);
      if (key === 'messages') continue;
      for (const location of ['bar', 'comp']) {
        assert.ok(await page.$eval(id(`context-${location}-seg-${key}`), el => el.getBoundingClientRect().width >= 1), `${location} shows ${key}`);
      }
    }
    await page.evaluate(size => window.fixture.projected({ tokens: 3200, contextWindow: size, estimated: true, streaming: true }), number);
    await waitText(value, '0% · 3.2k / 1M');
    assert.doesNotMatch(await page.$eval(value, el => el.textContent), /≈|</);
    assert.doesNotMatch(await page.$eval(id('context-meter'), el => el.title), /추정치|estimated|</i);
    await waitText(id('context-seg-skills'), '0.0%');
    await waitText(id('context-seg-basket'), '≈1.5k');
    await page.waitForSelector(id('context-bar-seg-basket'), { visible: true });
    await page.waitForSelector(id('context-comp-seg-skills'), { visible: true });

    // A real total wins while source attribution stays estimated and the same popover stays open.
    await page.evaluate(() => window.fixture.projected({ tokens: 16000, contextWindow: 32000, messages: 12800 }));
    await waitText(value, '50% · 16k / 32k');
    assert.doesNotMatch(await page.$eval(value, el => el.textContent), /≈/);
    await waitText(id('context-seg-messages'), '≈12.8k');
    await waitText(id('context-seg-messages'), '40.0%');
    await waitText(id('context-seg-free'), '50.0%');
    await waitText(id('context-seg-basket'), '4.7%');
    for (const key of Object.keys(parts)) await page.waitForSelector(id(`context-bar-seg-${key}`), { visible: true });
    if (standalone && process.env.POMP_CONTEXT_SCREENSHOT) await page.screenshot({ path: process.env.POMP_CONTEXT_SCREENSHOT });
    if (!standalone) {
      await page.evaluate(() => window.fixture.native());
      await waitText(value, '75k / 200k');
      await waitText(id('context-seg-free'), '42.5%');
      assert.equal(await page.$eval(`${id('context-seg-tools')} .ctx-tokens`, el => el.textContent), '9.5k');
      await waitText(id('context-seg-basket'), '≈1.5k');
      await page.evaluate(() => window.fixture.projected({ tokens: 3200, contextWindow: 32000, estimated: true }));
      await waitText(id('context-seg-tools'), '1.1k');
      await waitText(id('context-seg-basket'), '≈1.5k');
    }
    await page.keyboard.press('Escape');
    await page.click(editor);
    await page.waitForSelector(id('context-bar-seg-basket'), { hidden: true });
    await page.evaluate(id => window.fixture.reply(id, 80000), request.requestId);
    await page.evaluate(() => window.fixture.acp({ tokens: 80, contextWindow: 0, percent: 0, estimated: true }, undefined, true));
    await waitText(value, '80');
    assert.doesNotMatch(await page.$eval(value, el => el.textContent), /%|1M|80k|≈|</);
    assert.equal(await page.$eval(id('context-meter'), el => el.title), standalone ? '컨텍스트 80 토큰' : 'Context: 80 tokens');
    await page.evaluate(size => window.fixture.acp({ tokens: 80, contextWindow: size, percent: 100 * 80 / size, estimated: true }, size, true), number);
    await waitText(value, '0% · 80 / 1M');
    assert.doesNotMatch(await page.$eval(value, el => el.textContent), /≈|</);
    assert.ok(await page.$eval(meter, el => Number(el.ariaValueNow) > 0 && Number(el.ariaValueNow) < 1));
    await page.evaluate(size => window.fixture.acp({ tokens: 11642, contextWindow: size, percent: 100 * 11642 / size }, size), number);
    await waitText(value, '1% · 11.6k / 1M');
    assert.doesNotMatch(await page.$eval(value, el => el.textContent), /≈/);
    assert.equal(await page.$(id('context-bar-seg-basket')), null, 'stale editor reply must not return');
    await page.click(id('context-meter-open'));
    await waitText(id('context-seg-free'), '98.9%');
    assert.equal(await page.$(id('context-seg-tools')), null, 'a total-only snapshot must not reuse an old breakdown');
    if (!standalone) {
      await page.evaluate(() => window.fixture.native());
      await waitText(value, '75k / 200k');
      assert.doesNotMatch(await page.$eval(value, el => el.textContent), /11\.6k/);
    }
  }
  assert.deepEqual(errors, []);
  console.log('PASS: ACP startup, live and measured breakdowns, unknown limits, tiny sources, editor basket and model switches.');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
