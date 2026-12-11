// Real WebUI and mouse/keyboard input in isolated Edge; only Visual Studio's WebView2 boundary is simulated.
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const webui = path.join(root, 'src/Pomp.WebUI');
const puppeteer = createRequire(path.join(root, '.agents/webui/tools/package.json'))('puppeteer-core');
const { createServer } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-model-pickers-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
let browser;
try {
  await server.listen();
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run', '--disable-background-networking'] });
  const page = await browser.newPage(), errors = [];
  page.on('pageerror', error => errors.push(error.message));
  page.setDefaultTimeout(6500);
  page.setDefaultNavigationTimeout(30_000);
  await page.setViewport({ width: 950, height: 750 });
  const target = { provider: 'fixture-provider', id: 'gpt-6.3-astra', name: 'Astra' };
  const levels = ['low', 'medium', 'high', 'xhigh', 'max'];
  await page.evaluateOnNewDocument((target, levels) => {
    const bridge = new EventTarget(), commands = [];
    const emit = (type, payload) => bridge.dispatchEvent(new MessageEvent('message', { data: { type, payload } }));
    const provider = target.provider, root = 'C:\\picker-fixture';
    const cached = [{ provider, id: 'gpt-6.2-astra' }, { provider, id: 'gpt-6.3-other' }];
    let model = cached[0], thinkingLevel = 'medium', models, thinkingLevels, editorModel, pending;
    const info = () => emit('session/info', { sessionId: 'picker', workingDirectory: root, model, thinkingLevel, isStreaming: false, hasPendingAsyncWork: false });
    const setup = (requestId, error) => emit('setup/state', { requestId, error, login: { state: 'idle' }, keys: [], apiKeyProviders: [], providers: [{ id: provider, name: 'Fixture', authenticated: true, available: true }], currentModel: model, models, editorModel, thinkingLevels });
    bridge.postMessage = ({ type, payload }) => {
      if (type === 'ui/ready') setTimeout(() => {
        emit('host/hello', { version: 'test', locale: 'en-US' });
        emit('bridge/state', { state: 'running' });
        emit('conversation/tabsState', { root, sessionId: 'picker', partner: { kind: 'main' }, main: 'picker', plans: [], tabs: [] });
        info(); setup();
      }, 0);
      if (type !== 'setup/command') return;
      commands.push(payload);
      const { action, requestId, provider, modelId } = payload;
      if (action === 'listModels' || action === 'refreshModels') { pending = payload; return; }
      setTimeout(() => {
        if (action === 'setModel') { model = { provider, id: modelId }; info(); }
        if (action === 'setEditorModel') editorModel = { choice: payload.choice, model: { provider, id: modelId } };
        if (action === 'listThinking') thinkingLevels = model.id === target.id ? levels : ['off'];
        if (action === 'setThinking') { thinkingLevel = payload.level; info(); }
        setup(requestId);
      }, 0);
    };
    (window.chrome ??= {}).webview = bridge;
    window.fixture = { commands, reply(error, large) {
      // A late discovery must still be selectable past the former 5,000-row cutoff.
      const extra = large ? Array.from({ length: 5000 }, (_, i) => ({ provider, id: `other-${i}` })) : [];
      if (!error) models = pending.action === 'listModels' ? cached : [...cached, ...extra, target];
      setup(pending.requestId, error);
      pending = undefined;
    } };
  }, target, levels);
  await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/`);
  const id = name => `[data-testid="${name}"]`;
  const click = async selector => { await page.waitForSelector(selector, { visible: true }); await page.click(selector); };
  const requests = () => page.evaluate(() => window.fixture.commands.map(c => c.action).filter(a => a === 'listModels' || a === 'refreshModels'));
  const reply = (error, large = false) => page.evaluate((error, large) => window.fixture.reply(error, large), error, large);
  // The custom tooltip moves title to aria-description on hover.
  const tip = value => `:is([title$="${value}"],[aria-description$="${value}"])`;
  const search = async (picker, query) => {
    await click(id(`${picker}-search`));
    await page.keyboard.down('Control'); await page.keyboard.press('a'); await page.keyboard.up('Control');
    await page.keyboard.type(query);
    return page.$$eval(`${id(picker)} [role="option"]`, rows => rows.map(row => row.title || row.ariaDescription));
  };
  const model = 'model-popover', editor = 'editor-model-popover', title = `${target.provider}/${target.id}`;
  const refresh = id(`${model}-refresh`), busy = ':disabled[aria-busy="true"]';
  await click(`${id('model-chip')}:enabled`);
  await click(refresh + busy);
  assert.deepEqual(await requests(), ['listModels']);
  await reply();
  await page.waitForSelector(refresh + ':enabled');
  await page.keyboard.press('Escape');
  await click(id('model-chip'));
  assert.deepEqual(await search(model, 'astra-6.3'), []);
  assert.deepEqual(await requests(), ['listModels'], 'reopening a cached picker must not rediscover models');
  await click(`${refresh}[aria-label="Refresh model lists"]`);
  await click(refresh + busy);
  assert.deepEqual(await requests(), ['listModels', 'refreshModels']);
  await reply('Discovery offline');
  await page.waitForSelector(id('picker-error'));
  await click(id('picker-retry'));
  await page.waitForSelector(refresh + busy);
  await reply();
  await page.waitForSelector(`${id(model)} ${tip(title)}`);
  assert.equal(await page.$eval(id(`${model}-search`), input => input.value), 'astra-6.3');
  for (const query of ['astra 6.3', 'GPT 6.3 Astra', target.id, 'astra-6.3']) assert.deepEqual(await search(model, query), [title], query);
  await click(`${id(model)} ${tip(title)}`);
  await page.waitForSelector(`${id('model-chip')}${tip(title)}:not([aria-busy])`);
  await click(id('thinking-chip'));
  const thinking = `${id('thinking-popover')} [role="option"]:not([aria-disabled])`;
  await page.waitForSelector(`${thinking}${tip('max')}`);
  assert.deepEqual(await page.$$eval(thinking, rows => rows.map(row => row.title || row.ariaDescription)), levels);
  await click(`${thinking}${tip('max')}`);
  await page.waitForSelector(`${id('thinking-chip')}${tip('max')}:not([aria-busy])`);

  await click(id('model-chip')); await click(id('picker-manage'));
  await click(id('editor-model-model'));
  assert.deepEqual(await search(editor, 'astra-6.3'), [title]);
  assert.deepEqual(await requests(), ['listModels', 'refreshModels', 'refreshModels']);
  await click(id(`${editor}-refresh`));
  await page.waitForSelector(id(`${editor}-refresh`) + busy);
  await reply(undefined, true);
  await page.waitForSelector(id(`${editor}-refresh`) + ':enabled');
  await click(`${id(editor)} ${tip(title)}`);
  await page.waitForSelector(`${id('editor-model-model')}[aria-checked="true"]`);
  assert.deepEqual(await requests(), ['listModels', 'refreshModels', 'refreshModels', 'refreshModels']);
  assert.deepEqual(await page.evaluate(() => window.fixture.commands.filter(c => ['setModel', 'setEditorModel'].includes(c.action)).map(c => [c.action, c.provider, c.modelId])), [['setModel', target.provider, target.id], ['setEditorModel', target.provider, target.id]]);
  assert.deepEqual(errors, []);
  console.log('PASS: cached listing, pending refresh, retry, search variants, exact chat/editor choices and active thinking levels.');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
