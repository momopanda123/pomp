// node tests/composer-resize.mjs — real Edge + the production WebUI bundle: the composer's top edge resizes the message box.
// Only the WebView transport is substituted; the splitter is driven with real (CDP) mouse and keyboard input.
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
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-composer-resize-'));
const screenshot = path.join(root, 'artifacts/screenshots/composer-resize.png');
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
  const viewport = { width: 480, height: 820 };
  await page.setViewport(viewport);
  await page.evaluateOnNewDocument(() => {
    const transport = new EventTarget();
    const emit = (type, payload) => transport.dispatchEvent(new MessageEvent('message', { data: { type, payload } }));
    transport.postMessage = message => {
      if (message.type !== 'ui/ready') return;
      setTimeout(() => {
        emit('bridge/state', { state: 'running' });
        emit('conversation/tabsState', { root: 'C:\\pomp-resize-proof', partner: { kind: 'agent', id: 'pomp' }, sessionId: 'Main', plans: [], tabs: [{ sessionId: 'Main', partner: { kind: 'agent', id: 'pomp' } }] });
        emit('session/info', { sessionId: 'Main', sessionName: 'Main', workingDirectory: 'C:\\pomp-resize-proof', isStreaming: false });
        emit('chat/replayBegin', {});
        for (let i = 0; i < 12; i++) {
          const promptId = `p${i}`, messageId = `m${i}`;
          emit('chat/turnStarted', { promptId, text: `question ${i}` });
          emit('chat/assistantStart', { messageId });
          emit('chat/assistantDelta', { messageId, kind: 'text', delta: `answer ${i}` });
          emit('chat/assistantEnd', { messageId, stopReason: 'stop' });
          emit('chat/turnEnd', { promptId, status: 'completed' });
        }
        emit('chat/replayEnd', {});
      }, 0);
    };
    (window.chrome ??= {}).webview = transport;
  });
  const url = `http://127.0.0.1:${server.httpServer.address().port}/`;
  const splitter = '[data-testid="composer-splitter"]', input = '[data-testid="composer-input"]';
  const height = selector => page.$eval(selector, el => el.getBoundingClientRect().height);
  const stored = () => page.evaluate(() => localStorage.getItem('pomp.composer.height'));
  const open = async () => {
    await page.goto(url, { waitUntil: 'load' });
    await page.waitForSelector(splitter, { visible: true });
    await page.waitForFunction(selector => !document.querySelector(selector)?.disabled, { timeout: 5000 }, input);
  };
  const drag = async dy => {
    const box = await (await page.$(splitter)).boundingBox();
    const x = box.x + box.width / 2, y = box.y + box.height / 2;
    await page.mouse.move(x, y);
    await page.mouse.down();
    await page.mouse.move(x, y + dy, { steps: 12 });
    await page.mouse.up();
  };
  const near = (actual, expected, message) => assert.ok(Math.abs(actual - expected) <= 2, `${message}: ${actual} vs ${expected}`);
  const max = viewport.height - 260;
  await mkdir(path.dirname(screenshot), { recursive: true });

  await open();
  // The edge is a separator straddling the border, with the resize cursor; automatic at first.
  assert.equal(await page.$eval(splitter, el => getComputedStyle(el).cursor), 'ns-resize');
  assert.equal(await page.$eval(splitter, el => el.getAttribute('role') + '|' + el.getAttribute('aria-orientation')), 'separator|horizontal');
  assert.equal(await stored(), null);
  const auto = await height(input);
  const transcriptBefore = await height('.transcript');

  // Dragging up grows the box by the distance; the transcript gives the room; the height is remembered.
  await drag(-150);
  near(await height(input), auto + 150, 'dragged height');
  near(await height('.transcript'), transcriptBefore - 150, 'transcript shrinks by the same amount');
  assert.equal(Number(await stored()), Math.round(await height(input)));

  // A dragged height stays put while typing: long content scrolls inside instead of growing the box.
  const dragged = await height(input);
  await page.focus(input);
  for (let i = 0; i < 20; i++) { await page.keyboard.type(`line ${i}`); await page.keyboard.down('Shift'); await page.keyboard.press('Enter'); await page.keyboard.up('Shift'); }
  near(await height(input), dragged, 'height while typing');
  assert.ok(await page.$eval(input, el => el.scrollHeight > el.clientHeight + 20), 'the long draft scrolls inside the box');
  await page.screenshot({ path: screenshot });
  await page.keyboard.down('Control'); await page.keyboard.press('KeyA'); await page.keyboard.up('Control'); await page.keyboard.press('Backspace');
  near(await height(input), dragged, 'height after clearing');

  // Reopening the page keeps the dragged height.
  await open();
  near(await height(input), dragged, 'height after reload');

  // Dragging down shrinks it, never below one line; far up stops at the window's limit.
  await drag(400);
  near(await height(input), 28, 'minimum');
  await drag(-2000);
  near(await height(input), max, 'maximum');

  // Double-click: automatic again, the preference is gone.
  const box = await (await page.$(splitter)).boundingBox();
  await page.mouse.click(box.x + box.width / 2, box.y + box.height / 2, { count: 2 });
  await page.waitForFunction(() => localStorage.getItem('pomp.composer.height') === null, { timeout: 3000 });
  near(await height(input), auto, 'automatic height');
  // In automatic mode a long draft grows the box again (up to its 200px limit).
  await page.focus(input);
  for (let i = 0; i < 20; i++) { await page.keyboard.type(`line ${i}`); await page.keyboard.down('Shift'); await page.keyboard.press('Enter'); await page.keyboard.up('Shift'); }
  near(await height(input), 200, 'automatic growth limit');
  await page.keyboard.down('Control'); await page.keyboard.press('KeyA'); await page.keyboard.up('Control'); await page.keyboard.press('Backspace');

  // Keyboard: arrows move it by 16px (Shift: 64px), Home/End go to the limits.
  await page.focus(splitter);
  await page.keyboard.press('ArrowUp');
  await page.keyboard.press('ArrowUp');
  near(await height(input), auto + 32, 'two arrow presses');
  await page.keyboard.down('Shift'); await page.keyboard.press('ArrowDown'); await page.keyboard.up('Shift');
  near(await height(input), 28, 'Shift+ArrowDown stops at the minimum');
  await page.keyboard.press('End');
  near(await height(input), max, 'End');
  await page.keyboard.press('Home');
  near(await height(input), 28, 'Home');
  assert.equal(await page.$eval(splitter, el => el.getAttribute('aria-valuenow')), '28');

  assert.deepEqual(errors, []);
  console.log(`PASS composer resize (drag, limits, typing keeps the dragged height, reload, double-click automatic, keyboard). Screenshot: ${screenshot}`);
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
