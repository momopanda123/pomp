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
    let model = cached[0], thinkingLevel = 'medium', models, thinkingLevels, editorModel, modelRoles = {}, pending;
    const info = () => emit('session/info', { sessionId: 'picker', workingDirectory: root, model, thinkingLevel, isStreaming: false, hasPendingAsyncWork: false });
    const accounts = [{ id: provider, name: 'Fixture', authenticated: true, available: true }];
    let providers = accounts, providersError, login = { state: 'idle' }, localServers = [], autoReplyModels = false;
    const setup = (requestId, error) => emit('setup/state', { requestId, error, login, keys: [], apiKeyProviders: [], localServers, providers, providersError, currentModel: model, models, editorModel, modelRoles, thinkingLevels });
    bridge.postMessage = ({ type, payload }) => {
      if (type === 'ui/ready') setTimeout(() => {
        emit('host/hello', { version: 'test', locale: 'en-US' });
        emit('bridge/state', { state: 'running' });
        emit('conversation/tabsState', { root, sessionId: 'picker', partner: { kind: 'agent', id: 'pomp' }, plans: [], tabs: [{ sessionId: 'picker', partner: { kind: 'agent', id: 'pomp' } }] });
        info(); setup();
      }, 0);
      if (type !== 'setup/command') return;
      commands.push(payload);
      const { action, requestId, provider, modelId } = payload;
      if (action === 'listModels' || action === 'refreshModels') {
        if (autoReplyModels) { setTimeout(() => setup(requestId), 0); return; }
        pending = payload; return;
      }
      setTimeout(() => {
        if (action === 'setModel') { model = { provider, id: modelId }; info(); }
        if (action === 'setEditorModel') editorModel = { choice: payload.choice, model: payload.choice === 'model' ? { provider, id: modelId } : undefined };
        if (action === 'setModelRole') {
          const effective = payload.choice === 'model' ? ((models ?? []).find(m => m.provider === provider && m.id === modelId) ?? { provider, id: modelId }) : { ...model };
          modelRoles = { ...modelRoles, [payload.role]: { choice: payload.choice, ...(payload.choice === 'model' ? { model: { provider, id: modelId } } : {}), effective } };
        }
        if (action === 'listThinking') thinkingLevels = model.id === target.id ? levels : ['off'];
        if (action === 'setThinking') { thinkingLevel = payload.level; info(); }
        if (action === 'loginConsole' || action === 'login') login = { state: 'failed', provider: provider ?? '', message: 'Sign-in failed' };
        if (action === 'listProviders' && providersError) { providersError = undefined; providers = accounts; }
        setup(requestId);
      }, 0);
    };
    (window.chrome ??= {}).webview = bridge;
    window.fixture = {
      commands,
      clearModels() { models = undefined; setup(); },
      failProviders(required) {
        providers = undefined; providersError = 'Helper unavailable'; login = { state: 'idle' };
        if (required) emit('bridge/state', { state: 'failed', reason: 'setupRequired' });
        setup();
      },
      emptyProviders() { providers = []; providersError = undefined; setup(); },
      setLocalCatalog(nextServers, nextModels, locale) {
        autoReplyModels = true;
        providers = accounts;
        providersError = undefined;
        login = { state: 'idle' };
        if (locale) emit('host/hello', { version: 'test', locale });
        emit('bridge/state', { state: 'running' });
        localServers = nextServers;
        models = nextModels;
        setup();
      },
      reply(error, large) {
        // A late discovery must still be selectable past the former 5,000-row cutoff.
        const extra = large ? Array.from({ length: 5000 }, (_, i) => ({ provider, id: `other-${i}` })) : [];
        if (!error) models = pending.action === 'listModels' ? (models ?? cached) : [...cached, ...extra, target];
        setup(pending.requestId, error);
        pending = undefined;
      },
    };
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
  await reply('Cannot read cached models');
  await click(id('picker-retry'));
  await page.waitForSelector(refresh + busy);
  assert.deepEqual(await requests(), ['listModels', 'listModels'], 'retrying a list must not start online discovery');
  await reply();
  await page.waitForSelector(refresh + ':enabled');
  await page.keyboard.press('Escape');
  await click(id('model-chip'));
  assert.deepEqual(await search(model, 'astra-6.3'), []);
  assert.deepEqual(await requests(), ['listModels', 'listModels'], 'reopening a cached picker must not rediscover models');
  await click(`${refresh}[aria-label="Refresh model lists"]`);
  await click(refresh + busy);
  assert.deepEqual(await requests(), ['listModels', 'listModels', 'refreshModels']);
  await reply('Discovery offline');
  await page.waitForSelector(id('picker-error'));
  assert.equal(await page.$(id('picker-retry')), null, 'the online refresh is its own retry');
  await click(refresh);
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
  const accountRefresh = `${id('setup-panel')} button[aria-label="Refresh model lists"]`;
  const count = selector => page.$$eval(selector, nodes => nodes.length);
  await click(id('editor-model-refresh'));
  await page.waitForSelector(id('editor-model-refresh') + busy);
  assert.equal(await count(accountRefresh), 1);
  await click(id('editor-model-model'));
  await page.waitForSelector(id(`${editor}-refresh`) + busy);
  assert.equal(await count(accountRefresh), 1, 'opening the picker moves the pending action instead of creating another');
  assert.deepEqual(await search(editor, 'astra-6.3'), ['Auto', title]);
  assert.deepEqual(await requests(), ['listModels', 'listModels', 'refreshModels', 'refreshModels', 'refreshModels']);
  await reply('Discovery unavailable');
  await page.waitForSelector(id('editor-model-list-error'));
  assert.equal(await page.$(id('editor-model-retry')), null);
  await page.keyboard.press('Escape');
  await page.waitForSelector(`${id('editor-model-model')}:focus`);
  assert.match(await page.$eval(`${id('setup-editor-model')} [role="alert"]`, el => el.textContent), /Discovery unavailable/);
  await click(id('editor-model-model'));
  assert.deepEqual(await search(editor, 'astra-6.3'), ['Auto', title]);
  await click(id(`${editor}-refresh`));
  await page.waitForSelector(id(`${editor}-refresh`) + busy);
  await reply(undefined, true);
  await page.waitForSelector(id(`${editor}-refresh`) + ':enabled');
  await click(`${id(editor)} ${tip(title)}`);
  await page.waitForSelector(`${id('editor-model-model')}.pinned`);
  assert.deepEqual(await requests(), ['listModels', 'listModels', 'refreshModels', 'refreshModels', 'refreshModels', 'refreshModels']);
  assert.deepEqual(await page.evaluate(() => window.fixture.commands.filter(c => ['setModel', 'setEditorModel'].includes(c.action)).map(c => [c.action, c.provider, c.modelId])), [['setModel', target.provider, target.id], ['setEditorModel', target.provider, target.id]]);

  // Role model selection (e.g. slow / reasoning model) shares the same catalog and resets back to auto.
  await click(id('model-role-slow'));
  await page.waitForSelector(id('model-role-popover'));
  assert.deepEqual(await search('model-role-popover', 'astra-6.3'), ['Auto', title]);
  await click(`${id('model-role-popover')} ${tip(title)}`);
  await page.waitForSelector(`${id('model-role-slow')}.pinned`);
  assert.equal(await page.$eval(id('model-role-slow-effective'), el => el.textContent), target.name);
  await click(id('model-role-slow'));
  await click(id('model-role-auto'));
  await page.waitForSelector(`${id('model-role-slow')}:not(.pinned)`);
  assert.deepEqual(
    await page.evaluate(() => window.fixture.commands.filter(c => c.action === 'setModelRole').map(c => [c.role, c.choice, c.provider ?? null, c.modelId ?? null])),
    [['slow', 'model', target.provider, target.id], ['slow', 'auto', null, null]],
  );

  await page.evaluate(() => window.fixture.clearModels());
  await click(id('editor-model-model'));
  await page.waitForSelector(id(`${editor}-refresh`) + busy);
  await reply('Saved servers unavailable');
  await click(id('editor-model-retry'));
  await page.waitForSelector(id(`${editor}-refresh`) + busy);
  assert.deepEqual((await requests()).slice(-2), ['listModels', 'listModels']);
  await reply();
  await page.waitForSelector(id(`${editor}-refresh`) + ':enabled');
  await page.keyboard.press('Escape');
  await page.waitForSelector(id('editor-model-refresh') + ':enabled');

  const terminal = `${id('providers-console')}, ${id('login-console')}`;
  for (const required of [false, true]) {
    await page.evaluate(required => window.fixture.failProviders(required), required);
    await page.waitForSelector(id('providers-error'), { visible: true });
    assert.equal(await count(`${id('setup-panel')} [role="alert"]`), 1);
    assert.equal(await count(`[data-testid^="providers-retry"]`), 1);
    await click(id('providers-console'));
    await page.waitForSelector(id('login-failed'), { visible: true });
    assert.equal(await count(terminal), 1, 'only one providerless console action after login fails');
    if (required) {
      await page.waitForSelector(id('editor-model-refresh') + ':disabled');
      await click(`${id('setup-editor-model')} .view-section-toggle[aria-expanded="false"]`);
      await page.waitForSelector(id('editor-model-model') + ':disabled', { visible: true });
      await page.evaluate(() => window.fixture.emptyProviders());
      await page.waitForSelector(id('providers-error'), { hidden: true });
      assert.equal(await count(terminal), 1, 'an empty list still offers exactly one console action');
    } else {
      await click(id('providers-retry'));
      await page.waitForSelector(id('provider-list'), { visible: true });
      assert.equal(await page.$(id('providers-error')), null);
      await click(`${id('provider-list')} [data-provider="${target.provider}"]`);
      await click(id('login-retry'));
      await click(id('login-console'));
      await page.waitForSelector(id('login-failed'), { visible: true });
      assert.deepEqual(await page.evaluate(() => window.fixture.commands.filter(c => c.action === 'loginConsole').map(c => c.provider ?? null)), [null, target.provider]);
    }
  }
  // Offline, empty-online, and restart-required local servers stay visible with status badges in model pickers and Accounts.
  await page.evaluate(() => {
    window.fixture.setLocalCatalog([
      { id: 'local-tailscale', name: 'Tailscale', address: 'http://100.84.116.92:8080/v1', api: 'openai-completions', hasKey: false, savedUtc: '2026-12-16T00:00:00Z', status: 'online' },
      { id: 'local-lan', name: '로컬망', address: 'http://192.168.0.47:8080/v1', api: 'openai-completions', hasKey: false, savedUtc: '2026-12-16T00:00:00Z', status: 'offline', statusDetail: '연결 시간 초과' },
      { id: 'local-empty', name: 'LM Studio', address: 'http://127.0.0.1:1234/v1', api: 'openai-completions', hasKey: false, savedUtc: '2026-12-16T00:00:00Z', status: 'online' },
      { id: 'local-new', name: '새 서버', address: 'http://192.168.0.99:8080/v1', api: 'openai-completions', hasKey: false, savedUtc: '2026-12-16T00:00:00Z', status: 'restartRequired' },
    ], [
      { provider: 'local-tailscale', id: 'qwen4-35b-a3b', name: 'qwen4-35b-a3b' },
      // Even if a previously online server still has a cached model in omp while now offline, it must show as offline instead of clickable.
      { provider: 'local-lan', id: 'qwen4-35b-a3b', name: 'qwen4-35b-a3b' },
    ], 'ko-KR');
  });
  // Accounts > Saved keys / local servers shows live online/offline/restart badges.
  await click(id('tab-accounts'));
  await page.waitForSelector(id('local-status-local-lan'), { visible: true });
  assert.equal(await page.$eval(id('local-status-local-tailscale'), el => el.textContent.trim()), '온라인');
  assert.equal(await page.$eval(id('local-status-local-lan'), el => el.textContent.trim()), '오프라인');
  assert.equal(await page.$eval(id('local-status-detail-local-lan'), el => el.textContent.trim()), '연결 시간 초과');
  assert.equal(await page.$eval(id('local-status-local-new'), el => el.textContent.trim()), '재시작 필요');

  // Accounts > Model selection picker shows offline, empty, and restart-required local servers as disabled groups.
  await click(id('editor-model-model'));
  await page.waitForSelector(id('picker-local-offline-local-lan'), { visible: true });
  assert.equal(await page.$eval(id('picker-local-offline-local-lan'), el => el.getAttribute('aria-disabled')), 'true');
  assert.ok(await page.$(id('picker-local-empty-local-empty')), 'online server with 0 models must appear');
  assert.ok(await page.$(id('picker-local-restart-local-new')), 'newly added server awaiting restart must appear');
  await page.keyboard.press('Escape');

  // Switch back to Chat tab and verify Composer model picker behavior.
  await click(id('tab-chat'));
  await click(id('model-chip'));
  await page.waitForSelector(id('picker-local-offline-local-lan'), { visible: true });
  const composerGroups = await page.$$eval(`${id(model)} [role="group"]`, nodes => nodes.map(node => ({
    aria: node.getAttribute('aria-label'),
    badge: node.querySelector('.picker-group .ui-badge')?.textContent?.trim() ?? null,
    options: [...node.querySelectorAll('[role="option"]')].map(opt => ({
      label: opt.querySelector('.picker-label')?.textContent?.trim(),
      hint: opt.querySelector('.picker-hint')?.textContent?.trim() ?? null,
      disabled: opt.getAttribute('aria-disabled') === 'true',
      title: opt.title || opt.ariaDescription,
    })),
  })));
  const lanGroup = composerGroups.find(g => g.aria?.startsWith('로컬망'));
  assert.ok(lanGroup, `offline local server group missing: ${JSON.stringify(composerGroups)}`);
  assert.equal(lanGroup.badge, '오프라인');
  assert.deepEqual(lanGroup.options.map(o => ({ label: o.label, hint: o.hint, disabled: o.disabled })), [
    { label: '연결 시간 초과', hint: '192.168.0.47:8080', disabled: true },
  ]);
  const tailscaleGroup = composerGroups.find(g => g.aria === 'Tailscale');
  assert.ok(tailscaleGroup && tailscaleGroup.badge === null && tailscaleGroup.options.length === 1 && !tailscaleGroup.options[0].disabled);
  assert.ok(composerGroups.indexOf(tailscaleGroup) < composerGroups.indexOf(lanGroup), 'online providers must appear before offline servers');

  // Clicking the offline row must NOT send setModel or close the popover.
  const setModelBefore = await page.evaluate(() => window.fixture.commands.filter(c => c.action === 'setModel').length);
  await click(id('picker-local-offline-local-lan'));
  assert.ok(await page.$(id(model)), 'clicking offline row must keep model popover open');
  assert.equal(await page.evaluate(() => window.fixture.commands.filter(c => c.action === 'setModel').length), setModelBefore);

  // Searching by address or offline keyword finds the offline server; searching by model picks the online server on Enter.
  await click(id(`${model}-search`));
  await page.keyboard.type('192.168.0.47');
  assert.equal(await page.$$eval(`${id(model)} [role="option"]`, rows => rows.length), 1);
  assert.ok(await page.$(id('picker-local-offline-local-lan')));
  await page.keyboard.down('Control'); await page.keyboard.press('a'); await page.keyboard.up('Control');
  await page.keyboard.type('오프라인');
  assert.equal(await page.$$eval(`${id(model)} [role="option"]`, rows => rows.length), 1);
  assert.ok(await page.$(id('picker-local-offline-local-lan')));
  await page.keyboard.down('Control'); await page.keyboard.press('a'); await page.keyboard.up('Control');
  await page.keyboard.type('qwen4');
  assert.equal(await page.$$eval(`${id(model)} [role="option"]`, rows => rows.length), 1);
  await page.keyboard.press('Enter');
  await page.waitForSelector(id(model), { hidden: true });
  assert.deepEqual(
    await page.evaluate(() => window.fixture.commands.filter(c => c.action === 'setModel').at(-1)),
    { requestId: await page.evaluate(() => window.fixture.commands.filter(c => c.action === 'setModel').at(-1).requestId), action: 'setModel', sessionId: 'picker', provider: 'local-tailscale', modelId: 'qwen4-35b-a3b' },
  );

  assert.deepEqual(errors, []);
  console.log('PASS: model listing, discovery and retries, search, exact chat/editor choices, thinking levels, offline local servers, and account recovery.');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
