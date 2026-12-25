// node tests/steer-key.mjs — Ctrl+Enter in the real composer (Edge) steers a running task like /steer; Enter and the Send button queue.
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
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-steer-key-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
let browser;
try {
  await server.listen();
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run'] });
  const page = await browser.newPage();
  const input = '[data-testid="composer-input"]', errors = [];
  page.on('pageerror', error => errors.push(error.message));
  const url = `http://127.0.0.1:${server.httpServer.address().port}/?scenario=idle&locale=en&autosend=0&wordCompletion=0&knowledge=empty`;
  /** Keeps the page's own sends from the mock engine, so the running turn stays as the test set it. */
  const open = async running => {
    await page.goto(url); await page.waitForSelector(`${input}:enabled`); await page.waitForSelector('.partner-tab.active');
    await page.evaluate(running => {
      const bridge = window.chrome.webview, deliver = bridge.postMessage.bind(bridge);
      window.outbound = [];
      bridge.postMessage = frame => frame.type === 'chat/send' || frame.type === 'chat/steer' ? window.outbound.push([frame.type, frame.payload]) : deliver(frame);
      if (running) window.pompMockHost.emit({ type: 'chat/turnStarted', payload: { promptId: 'live', text: 'Live request', main: true } });
    }, running);
    if (running) await page.waitForSelector('[data-testid="stop"]');
  };
  const press = async ctrl => {
    if (ctrl) await page.keyboard.down('Control');
    try { await page.keyboard.press('Enter'); } finally { if (ctrl) await page.keyboard.up('Control'); }
  };
  const outcome = async () => {
    await page.waitForFunction(() => window.outbound.length === 1);
    return page.evaluate(() => window.outbound.map(([type, { text, agent }]) => [type, text, agent ?? null])[0]);
  };
  const type = async text => { await page.focus(input); await page.keyboard.type(text); };

  await open(true); await type('Change direction'); await press(true);
  assert.deepEqual(await outcome(), ['chat/steer', 'Change direction', null], 'Ctrl+Enter reaches the running task now');
  await page.waitForFunction(css => document.querySelector(css).value === '', {}, input);

  await open(true); await type('Do this next'); await press(false);
  assert.deepEqual(await outcome(), ['chat/send', 'Do this next', null], 'Enter still queues');

  await open(true); await type('Do this after'); await page.click('[data-testid="send"]');
  assert.deepEqual(await outcome(), ['chat/send', 'Do this after', null], 'the Send button still queues');

  await open(false); await type('Start here'); await press(true);
  assert.deepEqual(await outcome(), ['chat/send', 'Start here', null], 'with nothing running it is an ordinary message');

  // A chosen recipient gets the message; it must not end up in this conversation's running task.
  await open(true); await page.click('[data-testid="send-target-chip"]');
  await (await page.waitForSelector('[data-testid="send-target-popover"] [role="option"][title="tester"]', { visible: true })).click();
  await page.waitForSelector('[data-testid="send-target-chip"].highlighted');
  await type('For the tester'); await press(true);
  assert.deepEqual(await outcome(), ['chat/send', 'For the tester', 'tester']);

  // Where Ctrl+Enter is the chosen send key it is the only one, so it keeps sending.
  await open(true);
  await page.evaluate(() => window.pompMockHost.emit({ type: 'host/hello', payload: { version: 'test', vsVersion: 'test', locale: 'en', includeEditorContextByDefault: false, workTargets: true, wordCompletion: false, approvalMode: 'alwaysAsk', questionsEnabled: true, shortcuts: { send: 'Ctrl+Enter' } } }));
  await page.evaluate(() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done))));
  await type('First line'); await press(false); await type('second line');
  assert.equal(await page.evaluate(() => window.outbound.length), 0, 'Enter breaks the line');
  await press(true);
  assert.deepEqual(await outcome(), ['chat/send', 'First line\nsecond line', null]);
  assert.deepEqual(errors, []);
  console.log('PASS: Ctrl+Enter steers the running task, sends when idle, honors a recipient and the Ctrl+Enter send setting; Enter and Send still queue.');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
