// node tests/chat-tab-paint.mjs — real Edge + the production WebUI bundle, with host responses explicitly held until after the screen proof.
// The budget is for what users run: React's development build (StrictMode double renders, dev-only timers) takes several times longer.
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
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-tab-paint-'));
const screenshot = process.env.POMP_TAB_SCREENSHOT || path.join(root, 'artifacts/screenshots/chat-tab-warm.png');
const outDir = path.join(temp, 'dist');
await build({ root: webui, configLoader: 'runner', configFile: path.join(webui, 'vite.config.ts'), cacheDir: path.join(temp, 'vite'), logLevel: 'warn', build: { outDir, emptyOutDir: true } });
const server = await preview({ root: webui, configLoader: 'runner', configFile: path.join(webui, 'vite.config.ts'), logLevel: 'warn', build: { outDir }, preview: { host: '127.0.0.1', port: 0 } });
let browser;
try {
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true,
    userDataDir: path.join(temp, 'edge'), args: ['--no-first-run', '--no-default-browser-check'] });
  const page = await browser.newPage();
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.setViewport({ width: 480, height: 820 });
  // Only the WebView transport is substituted. No app imports, DOM mutation or page-state changes to simulate a click or paint.
  await page.evaluateOnNewDocument(() => {
    const transport = new EventTarget(); const sent = [];
    const emit = (type, payload) => transport.dispatchEvent(new MessageEvent('message', { data: { type, payload } }));
    const scope = sessionId => {
      const root = 'C:\\pomp-tab-proof';
      const partner = { kind: 'agent', id: 'pomp' };
      emit('conversation/tabsState', { root, partner, sessionId, plans: [],
        tabs: [{ sessionId: 'Alpha', partner }, { sessionId: 'Beta', title: 'Beta discussion', partner }] });
      emit('session/info', { sessionId, sessionName: `${sessionId} discussion`, workingDirectory: root, isStreaming: false });
    };
    const turn = (session, i) => {
      const promptId = `${session}-${i}`, messageId = `${promptId}-reply`;
      emit('chat/turnStarted', { promptId, text: `${session} question ${i}` });
      emit('chat/assistantStart', { messageId });
      emit('chat/assistantDelta', { messageId, kind: 'text', delta: `**${session} answer ${i}**: the result belongs to this conversation.` });
      emit('chat/assistantEnd', { messageId, stopReason: 'stop' });
      emit('chat/turnEnd', { promptId, status: 'completed' });
    };
    transport.postMessage = message => {
      sent.push(message);
      if (message.type === 'ui/ready') setTimeout(() => {
        emit('bridge/state', { state: 'running' }); scope('Alpha');
        emit('chat/replayBegin', {}); for (let i = 0; i < 30; i++) turn('Alpha', i); emit('chat/replayEnd', {});
      }, 0);
    };
    (window.chrome ??= {}).webview = transport;
    window.proof = { sent, emit, scope, turn, ack(id) {
      const command = sent.findLast(m => m.type === 'conversation/tab');
      emit('session/newResult', { requestId: command.payload.requestId, status: 'completed', replaySessionId: id }); scope(id);
    } };
  });
  await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/`, { waitUntil: 'load' });
  const input = '[data-testid="composer-input"]';
  const tab = id => `.partner-tab[data-session-id="${id}"] [role="tab"]`;
  const visible = text => page.waitForFunction(text => document.querySelector('.transcript-content')?.textContent.includes(text), {}, text);
  await visible('Alpha answer 29');
  await page.type(input, 'Alpha draft');
  await page.click(tab('Beta'));
  await page.waitForFunction(() => !document.querySelector('.transcript-content').textContent.includes('Alpha question'));
  await page.evaluate(() => { const h = window.proof; h.ack('Beta'); h.emit('chat/replayBegin', {}); h.turn('Beta', 0); h.emit('chat/replayEnd', {}); });
  await visible('Beta answer 0'); await page.type(input, 'Beta draft');

  // Arm before a trusted pointer click. The second rAF observes a frame after the target bubble was laid out inside the viewport.
  await page.evaluate(() => document.addEventListener('click', event => {
    if (!event.isTrusted) return;
    const started = event.timeStamp;
    function frame() {
      const item = [...document.querySelectorAll('.msg.assistant strong')].find(el => el.textContent === 'Alpha answer 29');
      const rect = item?.getBoundingClientRect(), scroller = document.querySelector('.transcript').getBoundingClientRect();
      if (!rect || rect.width <= 0 || rect.bottom <= scroller.top || rect.top >= scroller.bottom) return requestAnimationFrame(frame);
      requestAnimationFrame(() => { window.proof.paintMs = performance.now() - started; });
    }
    requestAnimationFrame(frame);
  }, { once: true, capture: true }));
  await page.click(tab('Alpha'));
  await page.waitForFunction(() => Number.isFinite(window.proof.paintMs), { timeout: 4000 });
  const ms = await page.evaluate(() => window.proof.paintMs);
  assert.ok(ms < 300, `click to painted warm transcript: ${ms.toFixed(1)} ms (budget 300 ms)`);
  await page.waitForFunction(() => document.querySelectorAll('.msg.assistant strong').length === 30);
  assert.deepEqual(await page.$$eval('.msg.assistant strong', els => els.map(el => el.textContent)), Array.from({ length: 30 }, (_, i) => `Alpha answer ${i}`));
  assert.equal(await page.$eval(input, el => el.value), 'Alpha draft');
  assert.equal(await page.$eval('[data-testid="send"]', el => el.disabled), true);
  assert.equal(await page.$eval(tab('Alpha'), el => el.getAttribute('aria-selected')), 'true');
  await mkdir(path.dirname(screenshot), { recursive: true }); await page.screenshot({ path: screenshot });
  await page.focus(input); await page.keyboard.press('End'); await page.keyboard.type(' while waiting'); await page.keyboard.press('Enter');
  assert.equal(await page.evaluate(() => window.proof.sent.some(m => m.type === 'chat/send')), false);
  await page.click(tab('Beta')); await visible('Beta answer 0');
  assert.equal(await page.$eval(input, el => el.value), 'Beta draft');
  await page.click(tab('Alpha')); await visible('Alpha answer 29');
  assert.equal(await page.$eval(input, el => el.value), 'Alpha draft while waiting');
  await page.evaluate(() => window.proof.ack('Alpha'));
  // Ack + matching snapshots are not a replay. Prove that routing is still fenced and partial frames never replace the visible history.
  await page.evaluate(() => { const h = window.proof; h.emit('chat/replayBegin', {}); h.turn('Alpha', 30); });
  await page.waitForFunction(() => !document.querySelector('[data-testid="partner-pending"]'));
  assert.equal(await page.$eval('[data-testid="send"]', el => el.disabled), true);
  assert.equal(await page.$$eval('.msg.assistant strong', els => els.at(-1).textContent), 'Alpha answer 29');
  await page.evaluate(() => window.proof.emit('chat/replayEnd', {})); await visible('Alpha answer 30');
  assert.deepEqual(await page.$$eval('.msg.assistant strong', els => els.map(el => el.textContent)), ['Alpha answer 30']);
  await page.click('[data-testid="send"]');
  const sends = await page.evaluate(() => window.proof.sent.filter(m => m.type === 'chat/send').map(m => [m.payload.sessionId, m.payload.text]));
  assert.deepEqual(sends, [['Alpha', 'Alpha draft while waiting']]);
  await page.click(tab('Beta')); await visible('Beta answer 0');
  await page.evaluate(() => { const h = window.proof; h.ack('Beta'); h.emit('chat/replayBegin', {}); h.emit('chat/replayEnd', {}); });
  await page.waitForFunction(() => !document.querySelector('.msg.assistant') && !document.querySelector('[data-testid="send"]').disabled);
  assert.equal(await page.$eval(input, el => el.value), 'Beta draft', 'an authoritative empty replay replaces stale history, not the draft');
  assert.deepEqual(errors, []);
  console.log(`PASS warm Edge click → painted transcript: ${ms.toFixed(1)} ms (60 bubbles; host acknowledgement withheld). Screenshot: ${screenshot}`);
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
