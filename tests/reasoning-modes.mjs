// Exercise real composer events in Edge. Only the Visual Studio WebView2 boundary is simulated.
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url)), webui = path.join(root, 'src/Pomp.WebUI');
const puppeteer = createRequire(path.join(root, '.agents/webui/tools/package.json'))('puppeteer-core');
const { createServer } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-modes-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
let browser;
try {
  await server.listen();
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run', '--disable-background-networking'] });
  const page = await browser.newPage(), errors = [];
  page.on('pageerror', error => errors.push(error.message));
  page.setDefaultTimeout(6500); page.setDefaultNavigationTimeout(30000);
  await page.setViewport({ width: 640, height: 800 });
  await page.evaluateOnNewDocument(() => {
    const bridge = new EventTarget(), sent = [];
    const emit = (type, payload) => bridge.dispatchEvent(new MessageEvent('message', { data: { type, payload } }));
    const root = 'C:\\mode-fixture', sessionId = 'chat';
    const model = { provider: 'openai-codex', id: 'gpt-6.3-astra' };
    let currentModel = model, thinkingLevels = ['medium', 'high', 'max'];
    let models, acpLevels = {};
    const learn = levels => { acpLevels = levels; setup(); };
    const setup = requestId => emit('setup/state', { requestId, login: { state: 'idle' }, keys: [], apiKeyProviders: [], providers: [{ id: currentModel.provider, name: 'Fixture', authenticated: true, available: true }], currentModel, thinkingLevels,
      // The host leaves the list out until its background session has read that model's efforts.
      models: currentModel.provider === 'antigravity-acp' ? ['alpha', 'beta'].map(id => ({
        provider: currentModel.provider, id, thinkingLevels: id === currentModel.id ? thinkingLevels : acpLevels[id],
      })) : models });
    const info = (mode, extra, levels) => {
      const next = extra?.model ?? model;
      if (levels || currentModel.provider !== next.provider || currentModel.id !== next.id) {
        currentModel = next;
        if (levels) thinkingLevels = levels;
        setup();
      }
      emit('session/info', { sessionId, workingDirectory: root, model, thinkingLevel: 'medium', isStreaming: false,
        hasPendingAsyncWork: false, fastMode: { available: true, enabled: true, active: true }, ...extra,
        mode: { persistentAvailable: true, ultraAvailable: true, phase: 'ready', mode: 'normal', maxMinutes: 1440,
          durationMinutes: mode.mode === 'persistent' ? 1440 : undefined, ...mode } });
    };
    bridge.postMessage = ({ type, payload }) => {
      sent.push({ type, payload });
      if (type === 'ui/ready') setTimeout(() => {
        emit('host/hello', { version: 'test', locale: new URLSearchParams(location.search).get('locale') || 'en-US', questionsEnabled: true }); emit('bridge/state', { state: 'running' });
        emit('commands/state', { commands: [{ name: 'fast', source: 'builtin' }] });
        emit('conversation/tabsState', { root, sessionId, partner: { kind: 'agent', id: 'pomp' }, plans: [], tabs: [{ sessionId, partner: { kind: 'agent', id: 'pomp' } }] });
        info({ persistentAvailable: false, ultraAvailable: false }); setup();
      }, 0);
      if (type === 'setup/command' && ['listThinking', 'setThinking'].includes(payload.action)) setTimeout(() => setup(payload.requestId), 0);
      if (type === 'setup/command' && payload.action === 'listModels') {
        models = [{ ...model, thinkingLevels: [] },
          { provider: 'openrouter', id: 'Org/Model-1', name: 'Worker One', thinkingLevels: ['off', 'low', 'high'] }];
        setTimeout(() => setup(payload.requestId), 0);
      }
      if (type === 'agents/command' && payload.action === 'refresh') setTimeout(() => emit('agents/state', { root, teams: [], diagnostics: [], roles: [
        { scope: 'bundled', name: 'developer', title: 'Developer', shadowed: true },
        { scope: 'project', name: 'developer', title: 'My developer', model: 'openrouter/Org/Model-1' },
        { scope: 'project', name: 'research', title: 'Alpha worker', model: 'antigravity-acp/alpha' },
        { scope: 'user', name: 'unavailable', title: 'Broken role', error: 'Unusable' },
      ] }), 0);
    };
    (window.chrome ??= {}).webview = bridge;
    window.fixture = { sent, emit, info, learn };
  });
  const url = `http://127.0.0.1:${server.httpServer.address().port}/`;
  const id = name => `[data-testid="${name}"]`, input = id('composer-input'), toggle = id('persistent-toggle'), pending = id('mode-pending');
  const ultra = id('ultra-toggle');
  const level = name => `${id('thinking-popover')} ${id('picker-option')}:not([aria-disabled]):is([title="${name}"],[aria-description="${name}"])`;
  const setThinking = async () => (await frames('setup/command')).filter(m => m.action === 'setThinking').map(m => m.level);
  const wait = selector => page.waitForSelector(selector, { visible: true });
  const click = async selector => (await wait(selector)).click();
  const shown = (selector, text) => page.waitForFunction((s, t) => [...document.querySelectorAll(s)].some(el => el.innerText.includes(t)), {}, selector, text);
  const frames = type => page.evaluate(type => window.fixture.sent.filter(m => m.type === type).map(m => m.payload), type);
  const info = (mode, extra, levels) => page.evaluate((m, e, l) => window.fixture.info(m, e, l), mode, extra, levels);
  const answer = (requestId, error) => page.evaluate((requestId, error) => window.fixture.emit('session/modeResult', { requestId, ok: !error, error }), requestId, error);
  const fill = async text => {
    await page.focus(input); await page.keyboard.down('Control'); await page.keyboard.press('A'); await page.keyboard.up('Control');
    await page.keyboard.sendCharacter(text);
  };
  const command = async text => { await fill(text); await click(`${id('send')}:enabled`); };
  const minutes = id('persistent-minutes'), edit = id('persistent-edit');
  const strategy = id('persistent-thinking'), strategies = id('persistent-thinking-picker');
  const choice = level => id(`persistent-thinking-${level}`);
  const pickPersistent = async level => { await click(strategy); await click(choice(level)); };
  const noChatChanges = async () => {
    assert.ok(!(await frames('setup/command')).some(m => ['setModel', 'setThinking', 'setEditorModel'].includes(m.action)));
    assert.deepEqual(await frames('chat/send'), []);
  };
  const thinking = id('ultra-thinking'), thinkingList = id('ultra-thinking-picker');
  const pickThinking = async level => {
    await click(`${thinking}:enabled`); await click(id(`ultra-thinking-${level}`));
  };
  const noCost = async () => {
    assert.doesNotMatch(await page.$eval(pending, el => el.innerText), /cost|비용/i);
  };
  const enterMinutes = async value => {
    await page.focus(minutes); await page.keyboard.down('Control'); await page.keyboard.press('A'); await page.keyboard.up('Control');
    if (value) await page.keyboard.sendCharacter(value);
    else await page.keyboard.press('Backspace');
  };
  const sentMode = async mode => {
    await shown(pending, 'Changing mode');
    const request = (await frames('session/mode')).at(-1);
    assert.equal(request.mode, mode); assert.equal(request.sessionId, 'chat');
    return request;
  };
  const lastNotice = () => page.$$eval('.notice.info', rows => rows.at(-1).innerText);
  const complete = async mode => {
    const { requestId, persistentThinking } = await sentMode(mode);
    if (mode !== 'persistent') assert.equal(persistentThinking, undefined);
    await info({ mode, persistentThinking }); await answer(requestId); await page.waitForSelector(pending, { hidden: true });
  };
  // One + for the whole section, beside its title; every row starts with its own − on the same left edge.
  const checkRows = async (panel, count, widths) => {
    const { width: before, height } = page.viewport();
    for (const width of widths) {
      await page.setViewport({ width, height: 650 });
      const rows = await page.$eval(panel, el => {
        const rects = selector => [...el.querySelectorAll(selector)].map(node => node.getBoundingClientRect());
        const [title] = rects('strong'), [add] = rects('[data-testid="ultra-worker-add"]'), remove = rects('[data-testid="ultra-worker-remove"]');
        return {
          adds: document.querySelectorAll('[data-testid="ultra-worker-add"]').length,
          removes: document.querySelectorAll('[data-testid="ultra-worker-remove"]').length, rows: rects('.mode-worker').length,
          beside: add.left >= title.right && add.left - title.right <= 10 && add.top < title.bottom && add.bottom > title.top,
          aligned: remove.every((rect, i) => rect.left === remove[0].left && (!i || rect.top >= remove[i - 1].bottom)),
          clear: rects('.mode-worker').every(row => row.left >= add.right || row.top >= add.bottom || row.bottom <= add.top),
          inside: el.scrollWidth <= el.clientWidth && rects('button').every(rect => rect.left >= 0 && rect.right <= innerWidth),
        };
      });
      assert.deepEqual(rows, { adds: 1, removes: count, rows: count, beside: true, aligned: true, clear: true, inside: true }, `${count} Ultra rows at ${width}px`);
    }
    await page.setViewport({ width: before, height });
  };
  const ultraWidths = [190, 300, 360, 420, 540, 640, 777];
  // Applying rows that are already in effect closes the edit and sends nothing.
  const applyUnchanged = async () => {
    const count = (await frames('session/mode')).length;
    await click(`${id('mode-confirm')}:enabled`); await page.waitForSelector(pending, { hidden: true });
    assert.equal((await frames('session/mode')).length, count, 'an unchanged Ultra edit sends no request');
  };
  await page.goto(url);
  await page.waitForSelector(`${toggle}[aria-disabled="true"]`, { visible: true, timeout: 30000 });
  // Four short labels leave room for the model, not a gap beside Thinking.
  await page.setViewport({ width: 540, height: 650 });
  await info({ maxUltraWorkers: 4 }); await click(`${ultra}[aria-disabled="false"]`);
  await checkRows(pending, 1, ultraWidths);
  for (let i = 1; i < 4; i++) {
    await click(`${id('ultra-worker-add')}:enabled`); await wait(id(`ultra-worker-${i}`));
    await checkRows(pending, i + 1, ultraWidths);
  }
  await wait(`${id('ultra-worker-add')}:disabled`);
  const layout = await page.$eval(pending, panel => {
    const rect = name => panel.querySelector(`[data-testid="${name}"]`).getBoundingClientRect();
    const model = rect('ultra-worker-3'), effort = rect('ultra-thinking-3');
    const apply = rect('mode-confirm'), cancel = rect('mode-cancel');
    return {
      modelFillsRow: model.width > effort.width && effort.left - model.right <= 5 && apply.left - effort.right <= 10,
      actionsAtBottom: [apply, cancel].every(b => Math.abs(b.bottom - effort.bottom) <= 1),
    };
  });
  const checkPopup = async (trigger, list, limit) => {
    await click(id(trigger)); await wait(id(list));
    const bounds = await page.evaluate((trigger, list) => {
      const button = document.querySelector(trigger).getBoundingClientRect();
      const menu = document.querySelector(list).getBoundingClientRect();
      return { width: menu.width, above: menu.bottom <= button.top && button.top - menu.bottom < 8,
        anchored: menu.left <= button.left + 1 && menu.right >= button.left && menu.left >= 0 && menu.right <= innerWidth };
    }, id(trigger), id(list));
    await page.keyboard.press('Escape'); await page.waitForSelector(id(list), { hidden: true });
    return bounds.above && bounds.anchored && bounds.width <= limit;
  };
  layout.compactModels = await checkPopup('ultra-worker-3', 'ultra-worker-picker', 300);
  layout.compactThinking = await checkPopup('ultra-thinking-3', 'ultra-thinking-picker', 160);
  assert.deepEqual(layout, { modelFillsRow: true, actionsAtBottom: true, compactModels: true, compactThinking: true });
  await page.setViewport({ width: 190, height: 650 });
  assert.ok(await checkPopup('ultra-worker-1', 'ultra-worker-picker', 190));
  assert.ok(await checkPopup('ultra-thinking-1', 'ultra-thinking-picker', 160));
  await click(id('mode-cancel'));
  await page.setViewport({ width: 640, height: 800 });
  // A host-restored selection survives a normal snapshot and a main-model change, but belongs only to this tab.
  const saved = [{ worker: 'agent:developer', thinking: 'high' }, { worker: 'model:openrouter/Org/Model-1', thinking: 'low' }];
  const nativeUltra = { mode: 'ultra', ultraWorkers: saved };
  await info(nativeUltra); await wait(id('ultra-worker-1'));
  await click(id('thinking-chip')); await wait(level('high'));
  const togglePressed = !!await page.$(`${ultra}[aria-pressed="true"]`);
  const ultraOption = !!await page.$(id('mode-ultra'));
  await click(level('high'));
  assert.deepEqual({ togglePressed, ultraOption, levels: await setThinking(), modes: await frames('session/mode') },
    { togglePressed: true, ultraOption: false, levels: ['high'], modes: [] });
  await info(nativeUltra, { thinkingLevel: 'high' }); await wait(`${ultra}[aria-disabled="false"]`);
  await command('/ultra off'); await complete('normal');
  const switchTab = async sessionId => {
    await page.evaluate(sessionId => {
      const partner = { kind: 'agent', id: 'pomp' };
      window.fixture.emit('conversation/tabsState', { root: 'C:\\mode-fixture', sessionId, partner, plans: [],
        tabs: ['chat', 'other'].map(sessionId => ({ sessionId, partner })) });
      window.fixture.info({ confirm: false }, { sessionId, model: { provider: 'anthropic', id: 'claude-sonnet-4-6' } });
    }, sessionId);
    await wait(`${toggle}[aria-disabled="false"]`);
  };
  await switchTab('other'); await command('/ultra on'); await shown(pending, 'Changing mode');
  const other = (await frames('session/mode')).at(-1);
  assert.equal(other.sessionId, 'other'); assert.deepEqual(other.ultraWorkers, [{}]);
  await info({ mode: 'ultra' }, { sessionId: 'other', model: { provider: 'anthropic', id: 'claude-sonnet-4-6' } });
  await answer(other.requestId); await page.waitForSelector(pending, { hidden: true });
  await switchTab('chat'); await command('/ultra on');
  const restored = await sentMode('ultra');
  assert.deepEqual(restored.ultraWorkers, saved);
  assert.equal(restored.ultraWorker, saved[0].worker); assert.equal(restored.ultraThinking, saved[0].thinking);

  await page.goto(url);
  await wait(`${toggle}[aria-disabled="true"]`);
  assert.ok(await page.$(`${ultra}[aria-disabled="true"][aria-pressed="false"]`));
  await page.click(id('mention'), { button: 'right' }); await click(id('composer-control-ultra'));
  await page.waitForSelector(ultra, { hidden: true }); await wait(toggle);
  await page.click(id('mention'), { button: 'right' }); await click(id('composer-control-ultra')); await wait(ultra);
  await click(id('thinking-chip')); await wait(id('thinking-popover')); assert.equal(await page.$(id('mode-ultra')), null); await page.keyboard.press('Escape');
  await command('/ultra on'); await shown('.notice.warning', 'Ultra is unavailable');
  await shown('.notice.warning', 'The task tool is required');
  await fill('/ult'); await shown(id('slash-popup'), 'agent <role-name>'); await shown(id('slash-popup'), 'model <provider>/<modelId>');
  await info({ sentTier: 'priority', responseTier: 'auto' }); await wait(`${toggle}[aria-disabled="false"]`);
  await fill('/pers'); await shown(id('slash-popup'), '/persistent'); await page.keyboard.press('Tab');
  assert.equal(await page.$eval(input, el => el.value), '/persistent ');
  await command('/persistent status'); await shown('.notice.info', 'Sent tier: priority · Response tier: auto'); await shown('.notice.info', 'do not guarantee speed');
  await info({ maxMinutes: 75, tokenLimit: 50000 }, undefined, ['medium', 'high', 'max', 'persistent', 'ultra', 'auto', 'unknown']);
  // Like Fast and Q&A, the toggle shows the choice from the click on; pressed again before 적용 it cancels the choice.
  await click(toggle); await shown(pending, 'Token limit: 50,000'); await wait(`${toggle}[aria-pressed="true"][aria-disabled="false"]`);
  await click(toggle); await page.waitForSelector(pending, { hidden: true }); await wait(`${toggle}[aria-pressed="false"]`);
  assert.deepEqual(await frames('session/mode'), []);
  await click(toggle); await shown(pending, 'Token limit: 50,000'); await noCost();
  await shown(strategy, 'Auto'); assert.equal(await page.$(id('thinking-chip')), null);
  await click(strategy); await wait(strategies);
  assert.deepEqual(await page.$$eval(`${strategies} [role="option"]`, options => options.map(o => o.innerText.trim())),
    ['Auto', 'Medium', 'High', 'Max']);
  await page.keyboard.press('Escape'); await page.waitForSelector(strategies, { hidden: true });
  await click(strategy); await wait(`${strategies} [role="listbox"]:focus`);
  await page.keyboard.press('End'); await page.keyboard.press('Enter'); await shown(strategy, 'Max');
  assert.equal(await page.$eval(minutes, el => el.value), '75');
  for (const bad of ['', '0', '-3', '1.5', '1e1', '76', '1441']) {
    await enterMinutes(bad);
    await wait(`${minutes}[aria-invalid="true"]`); await shown(pending, '1–75 min');
    await wait(`${id('mode-confirm')}:disabled`); await page.keyboard.press('Enter');
  }
  await enterMinutes('12'); await wait(`${id('mode-confirm')}:enabled`);
  await click(id('mode-cancel')); await page.waitForSelector(pending, { hidden: true });
  assert.deepEqual(await frames('session/mode'), []); await noChatChanges();
  await info({}, undefined, ['medium', 'high', 'max', 'ultra', 'persistent']);
  await click(id('thinking-chip')); await wait(level('medium'));
  assert.deepEqual(await page.$$eval(`${id('thinking-popover')} [role="option"]:not([aria-disabled])`,
    rows => rows.map(row => row.title || row.ariaDescription)), ['medium', 'high', 'max']);
  await click(`${ultra}[aria-disabled="false"]`);
  await wait(`${ultra}[aria-pressed="true"][aria-disabled="false"]`); await wait(`${toggle}[aria-disabled="true"]`);
  assert.equal(await page.$(id('thinking-popover')), null);
  await click(ultra); await page.waitForSelector(pending, { hidden: true }); await wait(`${ultra}[aria-pressed="false"]`);
  await click(ultra); await shown(pending, 'Submodel: Auto'); await shown(thinking, 'Thinking: Auto'); await noCost();
  assert.deepEqual(await frames('session/mode'), []);
  await click(id('mode-confirm')); await wait(`${ultra}[aria-pressed="true"][aria-disabled="true"]`);
  await complete('ultra');
  await wait(`${ultra}[aria-pressed="true"][aria-disabled="false"]`); await wait(`${id('model-chip')}:enabled`);
  await shown(id('thinking-chip'), 'Medium');
  await click(id('ultra-worker')); await wait(id('ultra-worker-picker-search'));
  await page.keyboard.press('Escape'); await page.waitForSelector(id('ultra-worker-picker'), { hidden: true });
  // The native override on the wire is independent of the main model's ordinary thinking level.
  await click(id('thinking-chip')); await click(level('medium')); assert.deepEqual(await setThinking(), []);
  await click(id('thinking-chip')); await click(level('max'));
  assert.deepEqual(await setThinking(), ['max']); assert.equal((await frames('session/mode')).length, 1);
  await info({ mode: 'ultra' }, { thinkingLevel: 'max' });
  await shown(`${id('thinking-chip')}:not([aria-busy])`, 'Max'); await wait(`${ultra}[aria-pressed="true"]`);
  await click(ultra); await complete('normal'); await shown(id('thinking-chip'), 'Medium');
  await command('/ultra on'); await click(id('mode-confirm')); const fail = await sentMode('ultra'); await answer(fail.requestId, 'Rejected by engine');
  await shown('.notice.error', 'Rejected by engine'); assert.equal(await page.$eval(input, el => el.value), '/ultra on');
  await command('/persistent on'); await wait(minutes);
  assert.equal(await page.$eval(minutes, el => el.value), '1440', 'a cancelled duration is not reused');
  await shown(strategy, 'Auto');
  await click(id('mode-confirm')); await complete('persistent');
  assert.equal((await frames('session/mode')).at(-1).persistentThinking, 'auto');
  await shown(id('thinking-chip'), 'Auto');
  await command('/persistent status'); await shown('.notice.info', 'Selected: Persistent · Auto');
  await command('/goal separate task'); await shown('.notice.warning', 'Turn off Persistent'); assert.deepEqual(await frames('workspace/goal'), []);
  const live = { mode: 'persistent', phase: 'resting', tokens: 12345, startedAt: Date.now() - 40000, sentMode: 'persistent' };
  const timeline = id('mode-timeline');
  await info(live, { isStreaming: true }); await shown(timeline, '12,345 tokens'); await shown(timeline, 'Elapsed');
  await wait(`${id('thinking-chip')}:disabled`);
  assert.equal(await page.$(edit), null);
  assert.doesNotMatch(await page.$eval(timeline, el => el.innerText), / left|Sent tier:|Selected:|steer|Stop button/);
  await info({ ...live, deadline: Date.now() + 100000 }, { isStreaming: true }); await shown(timeline, ' left');
  await wait(`${toggle}[aria-disabled="true"]`); await click(id('stop')); assert.equal((await frames('chat/stop')).at(-1).sessionId, 'chat');
  await info({ mode: 'persistent', phase: 'expired', warning: 'Time limit', sentMode: 'persistent' }); await shown(timeline, 'Expired'); await shown(timeline, 'Time limit');
  assert.equal(await page.$(edit), null, 'expired budgets cannot be rearmed by editing');
  await click(id('thinking-chip')); await wait(`${choice('high')}[aria-disabled="true"]`);
  await click(choice('high')); assert.equal(await page.$(pending), null); await page.keyboard.press('Escape');
  assert.doesNotMatch(await page.$eval(timeline, el => el.innerText), /off and on again/);
  await command('/persistent status'); await shown('.notice.info', 'off and on again');
  await shown('.notice.info', 'Sent tier: Omitted (no service_tier sent) · Response tier: Unknown');
  // The host never reads the raw response, so it cannot say that the server left the tier out.
  assert.doesNotMatch(await lastNotice(), /no server echo/);
  await command('/persistent off'); await complete('normal');
  assert.deepEqual(await frames('chat/send'), []);

  await command('/persistent investigate this'); await wait(id('mode-confirm')); await wait(`${id('send')}:disabled`);
  await enterMinutes('1'); await pickPersistent('high'); await click(id('mode-confirm')); const task = await sentMode('persistent');
  assert.equal(task.restoreMode, 'normal'); assert.equal(task.maxMinutes, 1); assert.equal(task.persistentThinking, 'high');
  const taskMode = { mode: 'persistent', persistentManaged: true, persistentThinking: 'high' };
  await answer('stale'); await info(taskMode); await wait(`${toggle}[aria-pressed="true"]`);
  await answer(task.requestId); await wait(`${id('send')}:disabled`);
  assert.deepEqual(await frames('chat/send'), [], 'old budget is not confirmation of a one-minute task');
  await info({ mode: 'persistent', durationMinutes: 1 });
  await wait(`${id('send')}:disabled`); await shown(pending, 'Changing mode');
  assert.deepEqual(await frames('chat/send'), [], 'omitted effort cannot confirm an explicit fixed task');
  await answer('stale'); await info({ ...taskMode, durationMinutes: 1 });
  await page.waitForFunction(() => window.fixture.sent.some(m => m.type === 'chat/send'));
  assert.deepEqual((await frames('chat/send')).map(({ text, restoreMode, sessionId }) => ({ text, restoreMode, sessionId })), [{ text: 'investigate this', restoreMode: 'normal', sessionId: 'chat' }]);

  await page.goto(url); await wait(toggle); await info({ defaultPersistent: true }); await wait(id('mode-confirm'));
  await fill('do not presend'); await page.keyboard.press('Enter'); assert.deepEqual(await frames('chat/send'), []);
  await click(id('mode-cancel')); await complete('normal'); await info({ defaultPersistent: true, sentTier: 'default' });
  await wait(`${id('send')}:enabled`); assert.equal(await page.$(pending), null);
  await command('/persistent delayed'); await click(id('mode-confirm')); const delayed = await sentMode('persistent');
  await fill('changed draft'); await info({ mode: 'persistent', persistentThinking: delayed.persistentThinking }); await answer(delayed.requestId);
  await page.waitForFunction(() => window.fixture.sent.filter(m => m.type === 'session/mode').at(-1)?.payload.mode === 'normal');
  await complete('normal'); assert.deepEqual(await frames('chat/send'), []); assert.equal(await page.$eval(input, el => el.value), 'changed draft');
  await page.goto(url); await wait(toggle); await info({ defaultPersistent: true, confirm: false, maxMinutes: 90 });
  const defaultMode = await sentMode('persistent'); assert.equal(defaultMode.maxMinutes, 90);
  assert.equal(defaultMode.persistentThinking, 'auto');
  const idleMode = { mode: 'persistent', confirm: false, maxMinutes: 90, durationMinutes: 90, persistentThinking: 'auto' };
  await info(idleMode); await answer(defaultMode.requestId);
  await shown(edit, 'Time limit: 90 min'); await fill('unsent draft'); await click(edit);
  assert.equal(await page.$eval(minutes, el => el.value), '90');
  assert.doesNotMatch(await page.$eval(pending, el => el.innerText), /cost/i);
  await wait(`${id('mode-confirm')}:disabled`); await enterMinutes('45');
  await wait(`${id('send')}:disabled`); await click(id('mode-confirm'));
  const changed = await sentMode('persistent'); assert.equal(changed.maxMinutes, 45);
  assert.equal(changed.persistentThinking, 'auto');
  await answer(changed.requestId); await info(idleMode); await wait(`${id('send')}:disabled`);
  const completed = { ...idleMode, durationMinutes: 45, phase: 'completed', startedAt: Date.now() - 123456, deadline: Date.now() + 34567 };
  await info(completed); await shown(edit, 'Time limit: 45 min');
  assert.doesNotMatch(await page.$eval(timeline, el => el.innerText), /Elapsed| left/);
  await click(edit); assert.equal(await page.$eval(minutes, el => el.value), '45');
  await enterMinutes('91'); await shown(pending, '1–90 min');
  await page.keyboard.press('Escape'); await shown(edit, 'Time limit: 45 min');
  assert.equal(await page.$eval(input, el => el.value), 'unsent draft');
  assert.deepEqual((await frames('session/mode')).map(m => m.maxMinutes), [90, 45]); assert.deepEqual(await frames('chat/send'), []);
  await command('/persistent status'); await shown('.notice.info', 'Time limit: 45 min');
  await click(id('thinking-chip')); await wait(choice('high'));
  assert.equal(await page.$(`${id('thinking-popover')} ${id('picker-option')}`), null);
  assert.equal(await page.$(id('mode-ultra')), null);
  await click(choice('high'));
  const effort = await sentMode('persistent');
  assert.equal(effort.maxMinutes, 45); assert.equal(effort.persistentThinking, 'high');
  await answer(effort.requestId); await info(completed); await shown(pending, 'Changing mode');
  await answer(changed.requestId); await wait(`${id('send')}:disabled`);
  const idleHigh = { ...completed, persistentManaged: true, persistentThinking: 'high' };
  await info(idleHigh); await shown(id('thinking-chip'), 'High');
  await command('/persistent status'); await shown('.notice.info', 'POMP-managed · High');
  await command('/persistent on'); assert.equal((await frames('session/mode')).length, 3);
  await click(edit); await shown(strategy, 'High'); await wait(`${id('mode-confirm')}:disabled`);
  await pickPersistent('auto'); await wait(`${id('mode-confirm')}:enabled`);
  await pickPersistent('high'); await wait(`${id('mode-confirm')}:disabled`);
  await enterMinutes('13'); await click(id('mode-confirm'));
  const keepFixed = await sentMode('persistent'); assert.equal(keepFixed.persistentThinking, 'high'); assert.equal(keepFixed.maxMinutes, 13);
  await info({ ...idleHigh, durationMinutes: 13 }); await answer(keepFixed.requestId); await shown(edit, 'Time limit: 13 min');
  await click(id('thinking-chip')); await click(choice('auto')); const variable = await sentMode('persistent');
  assert.equal(variable.persistentThinking, 'auto'); assert.equal(variable.maxMinutes, 13);
  await info({ ...idleMode, durationMinutes: 13 }); await answer(variable.requestId); await shown(id('thinking-chip'), 'Auto');
  await click(toggle); await complete('normal'); await shown(id('thinking-chip'), 'Medium'); await noChatChanges();
  await page.goto(url); await wait(toggle);
  const fast = id('fast-toggle');
  await click(`${fast}[aria-pressed="true"]`);
  const off = (await frames('session/fast')).at(-1); assert.equal(off.enabled, false);
  await page.evaluate(requestId => window.fixture.emit('session/fastResult', { requestId, ok: true, enabled: false, active: false }), off.requestId);
  await info({ sentMode: 'normal', sentTier: 'default', responseTier: 'default' }, { fastMode: { available: true, enabled: false, active: false } });
  await wait(`${fast}[aria-pressed="false"]`);
  await page.hover(toggle); await shown('.pomp-tooltip:not([hidden])', 'Enable Persistent');
  await page.hover(fast); await shown('.pomp-tooltip:not([hidden])', 'Fast mode off');
  assert.equal(await page.$eval('.pomp-tooltip', el => el.textContent), 'Fast mode off');
  await command('/persistent status'); await shown('.notice.info', 'Sent tier: default · Response tier: default');
  await click(`${fast}[aria-disabled="false"]`); assert.deepEqual((await frames('session/fast')).map(m => m.enabled), [false, true]);
  await command('/fast ultra'); assert.equal((await frames('chat/send')).at(-1).text, '/fast ultra');
  assert.deepEqual(await frames('session/mode'), []);
  await page.goto(url); await wait(toggle);
  const managed = { persistentManaged: true, ultraAvailable: false };
  const claude = { model: { provider: 'anthropic', id: 'claude-sonnet-4-6' } };
  await info(managed, claude); await click(`${toggle}[aria-disabled="false"]`);
  await wait(minutes); await shown(strategy, 'Medium'); await noCost(); await click(id('mode-confirm'));
  const local = await sentMode('persistent'); assert.equal(local.persistentThinking, 'medium');
  await info({ ...managed, mode: 'persistent', persistentThinking: local.persistentThinking }, claude); await answer(local.requestId);
  await wait(`${toggle}[aria-pressed="true"]`); await page.waitForSelector(pending, { hidden: true });
  assert.doesNotMatch(await page.$eval('body', el => el.innerText), /POMP manages the clock|Selected: Persistent/);
  await command('/persistent status'); await shown('.notice.info', 'POMP-managed'); await shown('.notice.info', 'POMP manages the clock');
  assert.doesNotMatch(await lastNotice(), /Sent mode:|Sent tier:|Omitted/, 'an unobserved request claims nothing about the wire');
  await info({ ...managed, mode: 'persistent', effort: 'High' }, claude);
  await command('/persistent status'); await shown('.notice.info', 'Effort: High');
  assert.doesNotMatch(await lastNotice(), /Sent mode:|Sent tier:|Omitted/);
  await info({ ...managed, mode: 'persistent', phase: 'running', tokens: 37 }, { ...claude, isStreaming: true });
  await shown(timeline, '37 tokens');
  assert.doesNotMatch(await page.$eval(timeline, el => el.innerText), /Sent mode:|Sent tier:|POMP-managed|steer/);
  await info({ ...managed, mode: 'persistent', phase: 'completed' }, claude);
  await wait(`${toggle}[aria-disabled="false"]`); await click(id('thinking-chip')); await wait(id('thinking-popover'));
  assert.equal(await page.$(id('mode-ultra')), null);
  assert.ok(await page.$(`${id('thinking-popover')} [role="option"]:not([aria-disabled])[aria-selected="false"]`));
  await page.keyboard.press('Escape');
  await click(`${fast}[aria-pressed="true"]`);
  assert.equal((await frames('session/fast')).at(-1).enabled, false);
  assert.deepEqual((await frames('session/mode')).map(m => m.mode), ['persistent']);
  // A legacy managed selection follows chat until explicitly changed. A limit edit must not pin it.
  await click(edit); await shown(strategy, 'Medium'); await enterMinutes('9'); await click(id('mode-confirm'));
  const legacy = await sentMode('persistent'); assert.ok(!('persistentThinking' in legacy));
  await info({ ...managed, mode: 'persistent', durationMinutes: 9 }, claude); await answer(legacy.requestId);
  await shown(edit, 'Time limit: 9 min'); await click(id('thinking-chip')); await click(choice('auto'));
  await shown(strategy, 'Auto'); await click(id('mode-confirm'));
  const localAuto = await sentMode('persistent'); assert.equal(localAuto.persistentThinking, 'auto'); assert.equal(localAuto.maxMinutes, 9);
  await info({ ...managed, mode: 'persistent', persistentThinking: 'auto', durationMinutes: 9 }, claude);
  await answer(localAuto.requestId); await shown(id('thinking-chip'), 'Auto');
  await command('/persistent status'); await shown('.notice.info', 'POMP-managed · Auto');
  await click(edit); await pickPersistent('high'); await info({}, undefined, ['medium', 'max']);
  await page.waitForSelector(pending, { hidden: true }); await shown('.notice.warning', 'model or draft changed');
  assert.equal((await frames('session/mode')).length, 3); await noChatChanges();
  await info(managed, { ...claude, thinkingLevel: 'off' }, ['off', 'low', 'high']);
  await shown(id('thinking-chip'), 'Off'); await click(toggle); await shown(strategy, 'Off');
  await click(strategy); await wait(strategies);
  assert.deepEqual(await page.$$eval(`${strategies} [role="option"]`, options => options.map(o => o.innerText.trim())),
    ['Auto', 'Off', 'Low', 'High']);
  await click(choice('low')); await shown(strategy, 'Low'); await click(id('mode-cancel'));
  await info(managed, { ...claude, thinkingLevel: 'off' }, ['off']);
  await click(toggle); await wait(minutes); assert.equal(await page.$(strategy), null);
  await click(id('mode-confirm')); const noReasoning = await sentMode('persistent');
  assert.ok(!('persistentThinking' in noReasoning));
  await info({ ...managed, mode: 'persistent' }, { ...claude, thinkingLevel: 'off' }); await answer(noReasoning.requestId);
  await wait(edit); await click(id('thinking-chip')); await wait(id('picker-fixed')); assert.equal(await page.$(id('mode-normal')), null);
  assert.equal(await page.$(`${id('thinking-popover')} [data-testid^="persistent-thinking-"]`), null);
  await noChatChanges();
  await page.goto(url); await wait(toggle);
  const managedUltra = { persistentManaged: true, ultraManaged: true };
  const fixed = { ...claude, thinkingLevel: 'off' };
  await info(managedUltra, fixed, ['off']); await wait(`${toggle}[aria-disabled="false"]`);
  await click(ultra); await shown(pending, 'Submodel: Auto'); await shown(thinking, 'Thinking: Auto'); await noCost();
  assert.doesNotMatch(await page.$eval(pending, el => el.innerText), /POMP runs|The model decides|Keep current effort/);
  await click(id('mode-confirm'));
  const automatic = await sentMode('ultra'); assert.ok(!('ultraWorker' in automatic || 'ultraThinking' in automatic));
  const enabled = { ...managedUltra, mode: 'ultra' };
  await info(enabled, fixed); await answer(automatic.requestId); await page.waitForSelector(pending, { hidden: true });
  await shown(id('thinking-chip'), 'Off'); await wait(`${ultra}[aria-pressed="true"]`); await shown(timeline, 'Submodel: Auto');
  assert.doesNotMatch(await page.$eval(timeline, el => el.innerText), /Sent mode:|Sent tier:/);
  await click(id('thinking-chip')); await wait(id('picker-fixed')); await wait(level('off'));
  assert.equal(await page.$(id('mode-normal')), null); await page.keyboard.press('Escape');
  assert.equal((await frames('setup/command')).some(m => m.action === 'setThinking'), false);

  await command('/ultra model missing-provider'); await shown('.notice.warning', 'Usage: /ultra');
  await command('/ultra agent developer extra'); assert.equal((await frames('session/mode')).length, 1);
  await command('/ultra agent developer'); await shown(pending, 'Submodel: developer (agent)');
  await pickThinking('low'); await shown(thinking, 'Thinking: Low'); await click(id('mode-confirm'));
  const agent = await sentMode('ultra'); assert.equal(agent.ultraWorker, 'agent:developer'); assert.equal(agent.ultraThinking, 'low');
  // A matching request id does not confirm the old Ultra worker. A stale answer must not erase the real one either.
  await answer(agent.requestId); await info(enabled, fixed); await wait(`${id('send')}:disabled`);
  assert.equal(await page.$eval(input, el => el.value), '/ultra agent developer');
  await answer(automatic.requestId);
  const byAgent = { ...enabled, ultraWorker: 'agent:developer' };
  const agentLow = { ...byAgent, ultraThinking: 'low' };
  await info(agentLow, fixed); await page.waitForSelector(pending, { hidden: true });
  await shown(timeline, 'developer (agent)'); await shown(thinking, 'Thinking: Low'); await command('/ultra on');
  assert.doesNotMatch(await page.$eval('body', el => el.innerText), /The model decides|Selected: Ultra/);
  await command('/ultra status');
  await shown('.notice.info', 'Submodel: agent:developer'); await shown('.notice.info', 'Submodel thinking: Low');
  await shown('.notice.info', 'The model decides');
  assert.equal((await frames('session/mode')).length, 2);
  await info({ ...agentLow, phase: 'running' }, { ...fixed, isStreaming: true }); await wait(`${toggle}[aria-disabled="true"]`);
  await shown(`${thinking}:disabled`, 'Thinking: Low');
  await wait(`${ultra}[aria-disabled="true"][aria-pressed="true"]`);
  await command('/ultra auto'); await shown('.notice.warning', 'Wait for the current work'); assert.equal((await frames('session/mode')).length, 2);
  await info(agentLow, claude, ['medium', 'high']); await wait(`${toggle}[aria-disabled="false"]`);
  await click(id('thinking-chip')); await click(level('high'));
  assert.deepEqual(await setThinking(), ['high']); assert.equal((await frames('session/mode')).length, 2);
  const high = { ...claude, thinkingLevel: 'high' };
  await info(agentLow, high); await shown(id('thinking-chip'), 'High'); await shown(thinking, 'Thinking: Low');
  await wait(`${ultra}[aria-pressed="true"][aria-disabled="false"]`);
  const route = 'openrouter/Org/Model-1';
  await command(`/ultra model ${route}`); await shown(pending, route); await click(`${id('mode-confirm')}:enabled`);
  const submodel = await sentMode('ultra'); assert.equal(submodel.ultraWorker, `model:${route}`); assert.equal(submodel.ultraThinking, 'low');
  const byModel = { ...enabled, ultraWorker: `model:${route}` };
  const modelLow = { ...byModel, ultraThinking: 'low' };
  await info(modelLow, high); await answer(agent.requestId); await wait(`${id('send')}:disabled`);
  assert.equal(await page.$eval(input, el => el.value), `/ultra model ${route}`);
  await answer(submodel.requestId); await page.waitForSelector(pending, { hidden: true });
  await shown(timeline, route);

  await command('/persistent temporary task'); await shown(pending, 'This task only'); await click(id('mode-confirm')); const temporary = await sentMode('persistent');
  assert.equal(temporary.restoreMode, 'ultra'); assert.ok(!('ultraWorker' in temporary || 'ultraThinking' in temporary));
  assert.equal(temporary.persistentThinking, 'high');
  await fill('changed task'); await info({ ...managedUltra, mode: 'persistent', persistentThinking: temporary.persistentThinking }, high); await answer(temporary.requestId);
  await page.waitForFunction(() => window.fixture.sent.filter(m => m.type === 'session/mode').at(-1)?.payload.mode === 'ultra');
  const rollback = await sentMode('ultra'); assert.equal(rollback.ultraWorker, `model:${route}`); assert.equal(rollback.ultraThinking, 'low');
  assert.ok(!('persistentThinking' in rollback));
  await answer(rollback.requestId); await info(modelLow, high); await page.waitForSelector(pending, { hidden: true });
  await command('/ultra auto'); await shown(pending, 'Submodel: Auto'); await click(id('mode-confirm'));
  const reset = await sentMode('ultra'); assert.ok(!('ultraWorker' in reset)); assert.equal(reset.ultraThinking, 'low');
  await answer(reset.requestId); await wait(`${id('send')}:disabled`); await info({ ...enabled, ultraThinking: 'low' }, high);
  await page.waitForSelector(pending, { hidden: true }); await shown(timeline, 'Submodel: Auto');
  await command('/ultra off'); const disable = await sentMode('normal'); assert.ok(!('ultraWorker' in disable || 'ultraThinking' in disable));
  await info(managedUltra, { ...claude, thinkingLevel: '' }, []); await answer(disable.requestId);
  await page.waitForSelector(pending, { hidden: true }); await click(id('thinking-chip')); await wait(id('picker-fixed'));
  assert.equal(await page.$(`${id('thinking-popover')} [role="option"]`), null);
  await page.keyboard.press('Escape'); assert.deepEqual(await frames('chat/send'), []);
  // A picker choice is scoped to this conversation and does not switch the chat model or rewrite an existing message.
  await page.goto(url); await wait(toggle); await info(managedUltra, fixed, ['off']);
  await fill('unfinished draft');
  const worker = id('ultra-worker'), search = id('ultra-worker-picker-search');
  await click(ultra); await pickThinking('xhigh');
  await shown(thinking, 'Thinking: Extra high'); await shown(worker, 'Submodel: Auto'); await click(worker);
  await shown(id('ultra-worker-picker'), 'My developer');
  await shown(id('ultra-worker-picker'), 'Registered agents'); await shown(id('ultra-worker-picker'), 'Direct model');
  assert.equal(await page.$eval(id('ultra-worker-auto'), el => el.ariaSelected), 'true');
  assert.deepEqual(await page.$$eval(`${id('ultra-worker-agent')} .picker-label`, items => items.map(i => i.innerText)), ['My developer']);
  await click(id('ultra-worker-agent')); await shown(worker, 'developer (agent)');
  assert.deepEqual(await frames('session/mode'), []);
  await click(id('mode-confirm')); const roleChoice = await sentMode('ultra');
  assert.equal(roleChoice.ultraWorker, 'agent:developer'); assert.equal(roleChoice.ultraThinking, 'xhigh');
  await answer(roleChoice.requestId); await info({ ...byAgent, ultraThinking: 'xhigh' }, fixed);
  await shown(`${timeline} ${worker}`, 'developer (agent)');
  await click(worker); await wait(search); await page.type(search, 'Worker One'); await wait(id('ultra-worker-model'));
  await page.keyboard.press('Enter'); await shown(pending, route); await shown(thinking, 'Thinking: Auto');
  await click(id('mode-cancel')); assert.equal((await frames('session/mode')).length, 1);
  await shown(worker, 'developer (agent)'); await shown(thinking, 'Thinking: Extra high');
  await click(worker); await wait(search); await page.type(search, 'openrouter worker');
  await click(id('ultra-worker-model')); await click(thinking); await wait(thinkingList);
  assert.deepEqual(await page.$$eval(`${thinkingList} [role="option"]`, options => options.map(o => o.innerText.trim())),
    ['Auto', 'Off', 'Low', 'High'], 'direct worker levels must not follow the fixed-effort chat model');
  await click(id('ultra-thinking-low')); await click(id('mode-confirm'));
  const modelChoice = await sentMode('ultra');
  assert.equal(modelChoice.ultraWorker, `model:${route}`); assert.equal(modelChoice.ultraThinking, 'low');
  await info(modelLow, fixed); await answer(modelChoice.requestId); await shown(`${timeline} ${worker}`, route);
  await pickThinking('high'); await shown(pending, route); await wait(`${id('mode-confirm')}:enabled`);
  await pickThinking('low'); await applyUnchanged(); await shown(`${timeline} ${thinking}`, 'Low'); await wait(`${id('send')}:enabled`);
  const withAuto = { ...enabled, ultraWorkers: [{ worker: `model:${route}`, thinking: 'low' }, {}] };
  await info(withAuto, fixed); await wait(id('ultra-worker-1'));
  await click(`${id('ultra-worker-add')}:enabled`); await wait(`${pending} ${id('ultra-worker-2')}`); await wait(`${id('mode-confirm')}:enabled`);
  for (const rows of [2, 1]) {
    await page.$$eval(id('ultra-worker-remove'), buttons => buttons.at(-1).click());
    await page.waitForSelector(id(`ultra-worker-${rows}`), { hidden: true }); await wait(`${id('mode-confirm')}:enabled`);
  }
  await wait(`${id('ultra-worker-remove')}:disabled`);
  await click(`${id('ultra-worker-add')}:enabled`); await wait(`${pending} ${id('ultra-worker-1')}`); await applyUnchanged();
  await wait(`${timeline} ${id('ultra-worker-1')}`);
  await info({ ...modelLow, phase: 'running' }, { ...fixed, isStreaming: true }); await wait(`${worker}:disabled`); await wait(`${thinking}:disabled`);
  await info({ ...modelLow, phase: 'completed', confirm: false }, fixed); await click(`${worker}:enabled`);
  await wait(search); await page.keyboard.press('Escape'); await page.waitForSelector(search, { hidden: true });
  await pickThinking('off'); const effortOnly = await sentMode('ultra');
  assert.equal(effortOnly.ultraWorker, `model:${route}`); assert.equal(effortOnly.ultraThinking, 'off');
  await answer(effortOnly.requestId); await info({ ...modelLow, confirm: false }, fixed);
  await wait(`${id('send')}:disabled`); await shown(pending, 'Changing mode');
  await answer(modelChoice.requestId); // Old reply, same route; only the requested thinking snapshot can unlock the draft.
  await info({ ...byModel, ultraThinking: 'off', confirm: false }, fixed); await shown(`${timeline} ${thinking}`, 'Thinking: Off');
  await click(worker); await click(id('ultra-worker-auto')); const autoChoice = await sentMode('ultra');
  assert.ok(!('ultraWorker' in autoChoice)); assert.equal(autoChoice.ultraThinking, 'off');
  await answer(autoChoice.requestId); await info({ ...enabled, ultraThinking: 'off', confirm: false }, fixed);
  await shown(`${timeline} ${worker}`, 'Submodel: Auto');
  await pickThinking('auto'); const clearThinking = await sentMode('ultra');
  assert.ok(!('ultraWorker' in clearThinking || 'ultraThinking' in clearThinking));
  await answer(clearThinking.requestId); await info(enabled, fixed); await shown(`${timeline} ${thinking}`, 'Thinking: Auto');
  await shown(id('thinking-chip'), 'Off'); await wait(`${ultra}[aria-pressed="true"]`);
  assert.equal(await page.$eval(input, el => el.value), 'unfinished draft');
  assert.ok(!(await frames('setup/command')).some(m => ['setModel', 'setThinking', 'setEditorModel'].includes(m.action)));
  assert.deepEqual(await frames('chat/send'), []);
  await info(enabled, { ...fixed, planOpenCount: 2, planTaskCount: 5 });
  await page.evaluate(() => window.fixture.emit('workspace/isolationState', { items: [
    { root: 'C:\\mode-fixture', id: 'isolated', status: 'pending', files: [], agent: 'developer' },
  ] }));
  await shown(id('activity-progress'), '3/5'); await shown(id('activity-progress'), 'Isolated results 1');
  assert.equal((await page.$$('.activity-chips button')).length, 1);
  await click(id('activity-progress')); await wait('#work-progress:not([hidden])');

  // A confirmation-free slash change still needs fresh worker capabilities before inheriting an override.
  await page.goto(url); await wait(toggle); await info({ ...enabled, ultraThinking: 'max', confirm: false }, fixed, ['off']);
  await shown(thinking, 'Thinking: Max');
  const fixedRoute = 'openai-codex/gpt-6.3-astra';
  await command(`/ultra model ${fixedRoute}`);
  await page.waitForFunction(() => window.fixture.sent.some(m => m.type === 'session/mode'));
  const noEffort = await sentMode('ultra');
  assert.equal(noEffort.ultraWorker, `model:${fixedRoute}`); assert.ok(!('ultraThinking' in noEffort));
  assert.ok((await frames('setup/command')).some(m => m.action === 'listModels'));
  await answer(noEffort.requestId); await info({ ...enabled, ultraWorker: noEffort.ultraWorker }, fixed);
  await shown(`${timeline} ${thinking}:disabled`, 'Thinking: Auto');

  // Picker Auto edits one row. The slash command releases every pin without flattening the efforts.
  const mixed = [{ worker: 'agent:developer', thinking: 'low' }, { worker: `model:${route}`, thinking: 'high' }];
  await info({ ...enabled, ultraWorkers: mixed }, fixed); await shown(id('ultra-thinking-1'), 'High');
  await click(worker); await click(id('ultra-worker-auto'));
  await shown(`${pending} ${worker}`, 'Auto'); await shown(`${pending} ${id('ultra-worker-1')}`, route);
  await click(id('mode-cancel')); await shown(`${timeline} ${worker}`, 'developer (agent)');
  await command(`/ultra model ${route}`); await shown(`${pending} ${worker}`, route);
  await click(worker); await click(id('ultra-worker-agent')); await shown(`${pending} ${worker}`, 'developer (agent)');
  await applyUnchanged(); assert.equal(await page.$eval(input, el => el.value), '', 'the applied command leaves the composer');
  for (const count of [1, 2, 3, 4]) {
    await info({ ...enabled, ultraWorkers: [...mixed, {}, {}].slice(0, count) }, fixed);
    await page.waitForFunction((selector, count) => document.querySelectorAll(selector).length === count, {}, id('ultra-worker-remove'), count);
    await checkRows(timeline, count, ultraWidths);
  }
  await wait(`${id('ultra-worker-add')}:disabled`);
  await info({ ...enabled, ultraWorkers: mixed }, fixed); await wait(`${id('ultra-worker-add')}:enabled`);
  await command('/ultra auto'); await click(`${id('mode-confirm')}:enabled`);
  const allAuto = await sentMode('ultra');
  assert.deepEqual(allAuto.ultraWorkers, [{ thinking: 'low' }, { thinking: 'high' }]);
  assert.ok(!('ultraWorker' in allAuto)); assert.equal(allAuto.ultraThinking, 'low');

  await page.goto(url); await wait(toggle);
  const alpha = { model: { provider: 'antigravity-acp', id: 'alpha' }, thinkingLevel: 'high' };
  const beta = { model: { provider: 'antigravity-acp', id: 'beta' } };
  const pinned = [{ worker: 'model:antigravity-acp/alpha', thinking: 'high' }, { worker: 'agent:research', thinking: 'low' }];
  const alphaMode = { ...enabled, ultraWorkers: pinned };
  await info(alphaMode, alpha, ['low', 'high']);
  await click(worker); await shown(id('ultra-worker-picker'), 'Alpha worker'); await page.keyboard.press('Escape');
  await page.waitForSelector(search, { hidden: true });
  await info(alphaMode, beta, ['medium']); await shown(id('thinking-chip'), 'Medium');
  await click(thinking); await wait(id('ultra-thinking-auto'));
  assert.deepEqual(await page.$$eval(`${thinkingList} [role="option"]`, items => items.map(item => item.dataset.testid)),
    ['ultra-thinking-auto'], 'unknown ACP capabilities do not offer new effort choices');
  await page.keyboard.press('Escape'); await page.waitForSelector(thinkingList, { hidden: true });
  await command('/ultra agent research');
  await shown(`${pending} ${thinking}:disabled`, 'Auto'); await shown(`${pending} ${id('ultra-thinking-1')}`, 'Low');
  await click(id('mode-cancel')); await shown(`${timeline} ${thinking}`, 'High');
  await click(`${id('ultra-worker-add')}:enabled`); await click(`${id('mode-confirm')}:enabled`);
  const added = await sentMode('ultra');
  assert.deepEqual(added.ultraWorkers, [...pinned, {}]);
  assert.equal(added.ultraWorker, pinned[0].worker); assert.equal(added.ultraThinking, 'high');
  await info({ ...alphaMode, ultraWorkers: added.ultraWorkers }, beta); await answer(added.requestId);
  await wait(`${timeline} ${id('ultra-worker-2')}`);
  await click(ultra); const acpOff = await sentMode('normal');
  await info({ ...managedUltra, confirm: false }, beta); await answer(acpOff.requestId);
  await page.waitForSelector(pending, { hidden: true }); await command('/ultra on');
  const acpOn = await sentMode('ultra');
  assert.deepEqual(acpOn.ultraWorkers, [...pinned, {}]);
  await info({ ...alphaMode, ultraWorkers: acpOn.ultraWorkers, confirm: false }, beta); await answer(acpOn.requestId);
  await wait(`${timeline} ${worker}:enabled`);
  await command('/ultra model antigravity-acp/beta');
  const toBeta = await sentMode('ultra');
  assert.deepEqual(toBeta.ultraWorkers, [{ worker: 'model:antigravity-acp/beta' }, pinned[1], {}]);
  assert.ok(!('ultraThinking' in toBeta));
  await info({ ...alphaMode, ultraWorkers: toBeta.ultraWorkers }, beta); await answer(toBeta.requestId);
  await page.waitForSelector(pending, { hidden: true }); await info(alphaMode, beta);
  await page.evaluate(() => window.fixture.learn({ alpha: ['low', 'high'] }));
  await click(`${timeline} ${thinking}:enabled`); await wait(id('ultra-thinking-low'));
  assert.deepEqual(await page.$$eval(`${thinkingList} [role="option"]`, items => items.map(item => item.dataset.testid)),
    ['ultra-thinking-auto', 'ultra-thinking-low', 'ultra-thinking-high'], 'a worker on another ACP model offers its own efforts');
  await click(id('ultra-thinking-low')); await click(`${id('mode-confirm')}:enabled`);
  const otherAcp = await sentMode('ultra');
  assert.deepEqual(otherAcp.ultraWorkers, [{ worker: pinned[0].worker, thinking: 'low' }, pinned[1]]);
  await noChatChanges();
  await page.goto(url); await wait(toggle);
  await info(live, { isStreaming: true }); await shown(timeline, 'Resting');
  await command('/steer check the edge cases'); assert.equal((await frames('chat/steer')).at(-1).text, 'check the edge cases');
  assert.deepEqual(await frames('chat/send'), []);
  await page.goto(`${url}?locale=ko-KR`); await wait(toggle);
  const shots = process.env.POMP_SCREENSHOT_DIR;
  if (shots) await mkdir(shots, { recursive: true });
  const fit = async (selector, width, name) => {
    await page.setViewport({ width, height: 650 });
    const strip = await wait(selector);
    const layout = await strip.evaluate(el => ({
      height: el.getBoundingClientRect().height, width: el.clientWidth, content: el.scrollWidth,
      text: el.innerText, controls: [...el.querySelectorAll('button,input')].map(b => b.getBoundingClientRect().right),
      editable: !!el.querySelector('.mode-worker,.mode-duration-edit'),
    }));
    assert.ok(layout.content <= layout.width && layout.controls.every(right => right <= width), JSON.stringify(layout));
    const timelineHeight = width < 300 && layout.editable ? 58 : 30;
    assert.ok(layout.height <= (selector === timeline ? timelineHeight : width >= 640 ? 40 : 105), JSON.stringify(layout));
    assert.doesNotMatch(layout.text, /선택:|추가 지시|중지 버튼|관리해요|실행해요|토큰 사용량과 비용|task와 wait/);
    if (shots && name) await strip.screenshot({ path: path.join(shots, `${name}.png`) });
  };
  await info({ ...managedUltra, maxMinutes: 1440 }, claude);
  const checkToggles = async width => {
    await page.setViewport({ width, height: 650 });
    const group = await page.evaluate(() => ['persistent-toggle', 'ultra-toggle', 'fast-toggle', 'questions-switch'].map(id => {
      const button = document.querySelector(`[data-testid="${id}"]`);
      const { left, right, top, width, height } = button.getBoundingClientRect();
      return { left, right, top, width, height, text: button.innerText, title: button.title, label: button.getAttribute('aria-label') };
    }));
    const [persistent, ultra, fast, questions] = group;
    assert.equal(questions.text, '');
    assert.ok(questions.title);
    assert.equal(questions.label, questions.title);
    assert.ok(questions.right <= width && persistent.left > 0 && ultra.left >= persistent.right && fast.left >= ultra.right && questions.left >= fast.right, JSON.stringify(group));
    assert.ok(group.every(b => b.top === fast.top && b.height === fast.height && b.width === fast.width && b.width > 0), JSON.stringify(group));
    assert.ok(group.slice(1).every((b, i) => Math.abs((questions.left - fast.right) - (b.left - group[i].right)) < 1), JSON.stringify(group));
  };
  for (const width of [190, 300, 360, 640]) await checkToggles(width);
  await click(`${toggle}[aria-disabled="false"]`);
  await shown(pending, '시간 제한'); await noCost();
  assert.equal(await page.$eval(minutes, el => el.value), '1440');
  await fit(pending, 640, 'persistent-confirm-ko'); await enterMinutes('35');
  await fit(pending, 360, 'persistent-edit-ko');
  await shown(strategy, '보통'); await click(strategy); await shown(strategies, '자동'); await shown(strategies, '높음');
  if (shots) await page.screenshot({ path: path.join(shots, 'persistent-thinking-picker-ko.png') });
  await click(choice('high')); await shown(strategy, '높음');
  await fit(pending, 190, 'persistent-compact-ko');
  assert.ok(await page.$eval(`${strategy} span`, el => el.scrollWidth <= el.clientWidth), 'fixed level remains visible at 190px');
  await pickPersistent('auto'); await shown(strategy, '자동');
  await click(id('mode-cancel')); await info({ ...managedUltra, mode: 'persistent', durationMinutes: 35 }, claude);
  await shown(edit, '시간 제한 35분'); await fit(timeline, 190); await fit(timeline, 360, 'persistent-idle-ko');
  await info(managedUltra, claude); await wait(`${toggle}[aria-pressed="false"]`);
  const checkUltraLayout = async width => {
    await fit(pending, width);
    const rects = await page.evaluate(() => ['ultra-worker', 'ultra-thinking', 'mode-confirm', 'mode-cancel'].map(id => {
      const el = document.querySelector(`[data-testid="${id}"]`);
      const { top, bottom, left, right } = el.getBoundingClientRect();
      return { id, top, bottom, left, right };
    }));
    const [w, th, ok, cancelBtn] = rects;
    assert.ok(Math.abs(ok.top - cancelBtn.top) <= 1 && Math.abs(th.top - w.top) <= 1 &&
      w.right <= th.left + 1 && ok.right <= cancelBtn.left + 1 && cancelBtn.right <= width && th.right <= width,
      `Ultra controls must not overlap or overflow at ${width}px: ${JSON.stringify(rects)}`);
    if (width < 300) assert.ok(ok.top >= w.bottom && cancelBtn.top >= th.bottom, `Actions wrap below both worker controls: ${JSON.stringify(rects)}`);
    else assert.ok(Math.abs(ok.top - w.top) <= 1 && th.right <= ok.left + 1,
      `Ultra controls must stay on one row at ${width}px: ${JSON.stringify(rects)}`);
  };
  await page.setViewport({ width: 777, height: 650 });
  await command('/ultra on'); await shown(pending, '서브모델: 자동'); await shown(thinking, '추론: 자동'); await noCost();
  await fit(pending, 777, 'ultra-confirm-ko'); await checkUltraLayout(777); await checkUltraLayout(360); await checkUltraLayout(300); await checkUltraLayout(190);
  await click(thinking); await shown(thinkingList, '매우 높음');
  if (shots) await page.screenshot({ path: path.join(shots, 'ultra-thinking-picker-ko.png') });
  await click(id('ultra-thinking-high')); await shown(thinking, '높음'); await fit(pending, 360, 'ultra-thinking-ko'); await checkUltraLayout(360);
  await click(worker); await wait(id('ultra-worker-agent')); await wait(id('ultra-worker-model'));
  if (shots) await page.screenshot({ path: path.join(shots, 'ultra-worker-ko.png') });
  await click(id('ultra-worker-model')); await checkUltraLayout(420); await checkUltraLayout(360); await checkUltraLayout(300); await click(id('mode-cancel'));
  await page.setViewport({ width: 640, height: 650 });
  await info({ ...managedUltra, mode: 'persistent', phase: 'running', startedAt: Date.now() - 32000,
    deadline: Date.now() + 86368000, tokens: 182202 }, { ...claude, isStreaming: true });
  await shown(timeline, '실행 중'); await shown(timeline, '182,202 토큰'); await shown(timeline, '23:59:');
  await fit(timeline, 640, 'persistent-run-ko'); await fit(timeline, 360); await fit(timeline, 190);
  assert.match(await page.$eval(timeline, el => el.innerText), /경과/);
  await info({ ...byAgent, phase: 'running', tokens: 182202 }, { ...claude, isStreaming: true });
  await shown(timeline, '실행 중'); await shown(timeline, '182,202 토큰'); await fit(timeline, 360, 'ultra-run-ko');
  assert.doesNotMatch(await page.$eval(timeline, el => el.innerText), /위임/, 'the Ultra status shows no delegation wording');
  await info({ ...byModel, phase: 'completed' }, claude); await shown(timeline, '완료'); await fit(timeline, 190, 'ultra-compact-ko');
  await shown(worker, route); await shown(thinking, '자동');
  assert.equal(await page.$eval(worker, el => el.ariaLabel), `서브모델: ${route}`);
  assert.ok(await page.$eval(`${thinking} span`, el => el.scrollWidth <= el.clientWidth), 'worker thinking remains visible at 190px');
  assert.ok(await page.$eval(`${worker} span`, el => el.clientWidth >= 70), 'submodel label remains visible at 190px');
  await click(`${worker}:enabled`); await wait(search); await shown(id('ultra-worker-picker'), '등록 에이전트');
  await shown(id('ultra-worker-picker'), '모델 직접 선택'); await page.keyboard.press('Escape');
  await fit(timeline, 360, 'ultra-idle-ko');

  // Ultra workers: the tokens stay visible, and each row's progress message opens its live chat.
  await page.goto(url); await wait(toggle);
  const emit = (type, payload) => page.evaluate((type, payload) => window.fixture.emit(type, payload), type, payload);
  const run = { sessionId: 'chat', promptId: 'turn-1', taskId: 'task-1', workerIndex: 0 };
  const update = (kind, extra) => emit('ultra/workerUpdate', { ...run, kind, ...extra });
  const delta = (deltaKind, delta, extra) => emit('ultra/workerDelta', { ...run, messageId: 'm1', deltaKind, delta, ...extra });
  const bar = index => id(`ultra-worker-progress-${index}`), chat = id('ultra-worker-panel'), collapse = id('ultra-worker-collapse');
  const gone = selector => page.waitForSelector(selector, { hidden: true });
  const text = selector => page.$eval(selector, el => el.textContent);
  const turn = promptId => emit('chat/turnStarted', { promptId, clientMessageId: promptId, text: 'Split this work' });
  const busyUltra = { ...enabled, ultraWorkers: mixed, phase: 'running', startedAt: Date.now() - 12000 };
  const streaming = { ...fixed, isStreaming: true };
  await info({ ...busyUltra, tokens: 1234 }, streaming); await turn('turn-1');
  for (const width of [640, 400, 360, 300, 240, 190]) {
    await page.setViewport({ width, height: 700 });
    const tokens = await (await wait(`${timeline} .mode-tokens`)).evaluate(el => ({ text: el.innerText, right: el.getBoundingClientRect().right, cut: el.scrollWidth > el.clientWidth }));
    assert.deepEqual({ text: tokens.text, inside: tokens.right <= width, cut: tokens.cut }, { text: '1,234 tokens', inside: true, cut: false }, `Ultra tokens at ${width}px`);
  }
  assert.equal(await page.$(bar(0)), null, 'no progress message before a worker starts');

  const assignment = `Review the parser\n${'and every caller of it '.repeat(20)}end of assignment`;
  await update('start', { workerLabel: 'developer', assignment, progressText: 'Starting' });
  await shown(bar(0), 'Starting'); await shown(bar(1), 'Waiting');
  await update('toolStart', { toolCallId: 'read-1', toolName: 'read', toolArgs: 'src/parser.ts', progressText: 'read src/parser.ts' });
  await shown(bar(0), 'read src/parser.ts'); await wait(`${bar(0)} .spinner`);
  // The pickers are locked while a turn runs; the progress message is not.
  await wait(`${worker}:disabled`); await wait(`${bar(0)}:enabled`);
  for (const width of [900, 640, 400, 360, 300, 260, 190]) {
    await page.setViewport({ width, height: 700 });
    const row = await page.evaluate((worker, thinking, bar, timeline) => {
      const rect = selector => { const { left, right, top, bottom, width } = document.querySelector(selector).getBoundingClientRect(); return { left, right, top, bottom, width }; };
      const line = document.querySelector(timeline);
      return { model: rect(worker), thinking: rect(thinking), bar: rect(bar), row: rect(`${timeline} .mode-worker`), overflow: line.scrollWidth > line.clientWidth };
    }, worker, thinking, bar(0), timeline);
    const fits = !row.overflow && row.bar.right <= width && row.model.right <= row.thinking.left && row.thinking.right <= row.row.right + 1;
    // The model leaves the message its share of the row, unless the message has a line of its own.
    const shared = row.bar.top >= row.model.bottom || row.model.width < row.row.width * .6;
    assert.ok(fits && shared && row.bar.width >= 40, `${width}px: ${JSON.stringify(row)}`);
    if (width >= 300) assert.ok(row.bar.left >= row.thinking.right && Math.abs(row.bar.top - row.model.top) <= 1, `progress beside the pickers at ${width}px: ${JSON.stringify(row)}`);
    else if (width <= 260) assert.ok(row.bar.top >= row.model.bottom && row.bar.width >= row.row.width - 1, `progress on its own line at ${width}px: ${JSON.stringify(row)}`);
  }
  await page.setViewport({ width: 400, height: 700 });
  if (shots) await page.screenshot({ path: path.join(shots, 'ultra-progress.png') });

  await click(bar(0)); await wait(chat); await wait(`${bar(0)}[aria-expanded="true"]`);
  assert.ok((await text(chat)).includes('end of assignment'), 'the whole assignment is shown');
  await shown(chat, 'Submodel #1 · developer'); await shown(id('ultra-worker-status'), 'Running');
  await update('toolUpdate', { toolCallId: 'read-1', text: 'line 1' });
  await update('toolUpdate', { toolCallId: 'read-1', text: 'line 1\nline 2' });
  assert.equal(await text(`${id('ultra-worker-tool')} pre:last-child`), 'line 1\nline 2', 'an update replaces the output');
  await update('toolEnd', { toolCallId: 'read-1', text: 'parser source', progressText: 'read done' });
  await shown(bar(0), 'read done'); await gone(`${id('ultra-worker-tool')} .spinner`);
  await update('toolStart', { toolCallId: 'grep-1', toolName: 'grep', toolArgs: 'parse(' });
  await update('toolEnd', { toolCallId: 'grep-1', isError: true, text: 'no matches' }); await wait(`${id('ultra-worker-tool')}.error`);
  await delta('thinking', 'Weighing ', { progressText: 'Thinking…' }); await delta('thinking', 'the options');
  await shown(bar(0), 'Thinking…'); await wait(`${id('ultra-worker-thinking')}[open]`); await shown(chat, 'Weighing the options');
  await delta('text', '**Found** ', { progressText: 'Writing' }); await delta('text', 'two bugs', { tokens: 321 });
  await shown(`${chat} .btw-answer`, 'Found two bugs'); await shown(bar(0), 'Writing'); await shown(chat, '321 tokens');
  assert.equal(await text(`${chat} .btw-answer strong`), 'Found', 'the answer is rendered as Markdown');
  await shown(timeline, '1,234 tokens');
  assert.deepEqual(await page.$$eval(`${chat} :is(.btw-question,${id('ultra-worker-tool')},${id('ultra-worker-thinking')},.btw-answer)`,
    nodes => nodes.map(node => node.dataset.testid ?? node.className)),
  ['btw-question', 'ultra-worker-tool', 'ultra-worker-tool', 'ultra-worker-thinking', 'btw-answer']);
  if (shots) await page.screenshot({ path: path.join(shots, 'ultra-worker-chat.png') });

  // The chat follows new text until the user scrolls up.
  const scroller = `${chat} .ultra-worker-turns`;
  const position = () => page.$eval(scroller, el => ({ top: el.scrollTop, rest: el.scrollHeight - el.scrollTop - el.clientHeight }));
  const settled = () => page.evaluate(() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done))));
  await delta('text', '\n\nmore'.repeat(60)); await settled();
  const followed = await position(); assert.ok(followed.top > 0 && followed.rest < 2, JSON.stringify(followed));
  await page.$eval(scroller, el => { el.scrollTop = 0; }); await settled();
  await delta('text', '\n\nlast words'); await shown(chat, 'last words'); await settled();
  assert.equal((await position()).top, 0, 'reading earlier text is not interrupted');

  // Collapsing loses nothing, also what arrives meanwhile.
  const before = await text(scroller);
  await click(bar(0)); await gone(chat); await wait(`${bar(0)}[aria-expanded="false"]`);
  await click(bar(0)); await wait(chat); assert.equal(await text(scroller), before);
  await click(collapse); await gone(chat);
  assert.equal(await page.evaluate(() => document.activeElement?.dataset.testid), 'ultra-worker-progress-0', 'the focus returns to the message');
  await delta('text', ' and a postscript');
  await click(bar(0)); await shown(chat, 'and a postscript');
  await page.focus(scroller); await page.keyboard.press('Escape'); await gone(chat);
  assert.deepEqual(await frames('chat/stop'), [], 'Escape only collapses the chat');
  await click(bar(0)); await wait(chat); await page.keyboard.press('Escape'); await gone(chat);

  // Foreign and unknown tasks change nothing; an ended one takes no late text.
  await update('status', { sessionId: 'other', progressText: 'Foreign' }); await update('status', { taskId: 'unknown', progressText: 'Unknown' });
  await update('end', { status: 'completed', text: 'ignored: the answer was streamed', progressText: 'All done', tokens: 400 });
  await shown(bar(0), 'All done'); await wait(`${bar(0)}.status-completed`); await delta('text', 'too late');
  await click(bar(0)); await shown(id('ultra-worker-status'), 'Completed');
  assert.doesNotMatch(await text(chat), /too late|ignored:/);
  // A row's next task becomes the shown one; the earlier ones stay one click away.
  await update('start', { taskId: 'task-3', workerIndex: 2, workerLabel: 'developer', assignment: 'Second task', progressText: 'Second' });
  await shown(bar(0), 'Second'); await shown(bar(0), '×2'); await shown(chat, 'Second task');
  await click(id('ultra-worker-task-0')); await shown(chat, 'last words'); await click(id('ultra-worker-task-1')); await shown(chat, 'Second task');
  await update('toolStart', { taskId: 'task-3', workerIndex: 2, toolCallId: 'bash-1', toolName: 'bash' });
  await update('end', { taskId: 'task-3', workerIndex: 2, status: 'error', text: 'Worker crashed', progressText: 'Failed' });
  await wait(`${bar(0)}.status-error`); await shown(`${chat} .btw-status.error`, 'Worker crashed'); await wait(`${id('ultra-worker-tool')}.error`);
  await update('start', { taskId: 'task-2', workerIndex: 1, workerLabel: 'Worker One', progressText: 'Quick' });
  await update('end', { taskId: 'task-2', workerIndex: 1, status: 'completed', text: 'Only the final answer' });
  await click(bar(1)); await shown(chat, 'Submodel #2 · Worker One'); await shown(`${chat} .btw-answer`, 'Only the final answer');

  // Workers' tokens stand in only while the turn reports none. After the turn the chats still open.
  await info(busyUltra, streaming); await shown(timeline, '400 tokens');
  await info({ ...busyUltra, tokens: 0 }, streaming); await shown(timeline, '0 tokens'); await info({ ...busyUltra, tokens: 5000 }, streaming); await shown(timeline, '5,000 tokens');
  await emit('chat/turnEnd', { promptId: 'turn-1', status: 'completed' });
  await info({ ...busyUltra, phase: 'completed', tokens: 5000 }, fixed); await wait(`${worker}:enabled`);
  await click(bar(0)); await shown(chat, 'Second task');
  await click(worker); await wait(search); await page.keyboard.press('Escape'); await gone(search); await wait(chat);

  // Editing hides the open chat, and removing its row closes it for good.
  await click(bar(1)); await shown(chat, 'Submodel #2 · Worker One');
  const applyRows = async count => {
    await click(`${id('mode-confirm')}:enabled`);
    const request = await sentMode('ultra'); assert.equal(request.ultraWorkers.length, count);
    await info({ ...enabled, ultraWorkers: request.ultraWorkers }, fixed); await answer(request.requestId); await gone(pending);
  };
  await page.$$eval(id('ultra-worker-remove'), buttons => buttons.at(-1).click());
  await wait(pending); await gone(chat); await applyRows(1);
  assert.equal(await page.$(`${timeline} .mode-tokens`), null, 'Ultra Ready must not show previous turn worker tokens');
  await click(`${id('ultra-worker-add')}:enabled`); await applyRows(2);
  await wait(`${bar(1)}[aria-expanded="false"]`); assert.equal(await page.$(chat), null, 'a re-added row does not reopen the old chat');
  assert.equal(await page.$(`${timeline} .mode-tokens`), null, 'Ultra Ready still has no token count after adding a row');

  // The next turn starts empty. Losing the engine cancels what was running.
  await turn('turn-2'); await gone(chat); await gone(bar(0));
  await info(busyUltra, streaming); await update('start', { taskId: 'task-4', promptId: 'turn-2', progressText: 'Running again' });
  await shown(bar(0), 'Running again'); await turn('turn-2'); await shown(bar(0), 'Running again');
  await emit('error', { code: 'ui_delivery_failed', message: 'Messages were lost' }); await wait(`${bar(0)}.status-cancelled`);
  await emit('session/newResult', { status: 'completed' }); await gone(bar(0));
  await update('start', { taskId: 'task-5', promptId: 'turn-2', progressText: 'Running once more' }); await wait(`${bar(0)}.status-running`);
  await emit('bridge/state', { state: 'stopped' }); await wait(`${bar(0)}.status-cancelled`);
  await emit('bridge/state', { state: 'running' });
  await info({ ...managedUltra }, fixed); await gone(chat); await gone(timeline);
  await info({ ...enabled, ultraWorkers: mixed }, fixed); await wait(timeline); assert.equal(await page.$(bar(0)), null);

  // Without streams, the engine's own jobs fill the rows in order and their chat is read from the engine.
  await turn('turn-5'); await info(busyUltra, streaming);
  const job = (n, status, extra) => ({ id: `job-${n}`, agent: 'developer', description: `Native ${n}`, status, promptId: 'turn-5', progress: { tokens: 100 * n, recentTools: ['grep'] }, ...extra });
  const jobs = list => emit('workspace/backgroundState', { root: 'C:\\mode-fixture', sessionId: 'chat', state: 'live', message: '', jobs: list });
  await jobs([job(0, 'completed', { promptId: 'turn-old' }), job(1, 'running'), job(2, 'running')]);
  await shown(bar(0), 'grep · Native 1'); await shown(bar(1), 'grep · Native 2'); await shown(timeline, '300 tokens');
  await click(bar(0)); await shown(chat, 'Loading submodel chat');
  const requests = async () => (await frames('agents/command')).filter(m => m.action === 'transcript');
  const reply = async (messages, extra) => {
    const { requestId } = (await requests()).at(-1);
    await emit('agents/reply', { requestId, ok: true, transcript: { agent: 'developer', truncated: false, messages }, ...extra });
  };
  // The dev server's StrictMode mounts the panel twice, so the count itself is not fixed.
  const asked = async more => {
    const count = (await requests()).length + more;
    await page.waitForFunction(count => window.fixture.sent.filter(m => m.payload.action === 'transcript').length >= count, {}, count);
  };
  assert.deepEqual([...new Set((await requests()).map(m => `${m.sessionId}/${m.subagentId}`))], ['chat/job-1']);
  const opening = [{ role: 'user', text: 'Full native assignment<system-reminder>hidden</system-reminder>' }, { role: 'assistant', text: 'Working on **it**' }];
  await reply(opening); await shown(chat, 'Full native assignment'); await shown(chat, 'Working on it');
  assert.doesNotMatch(await text(chat), /hidden/);
  await asked(1); await reply([...opening, { role: 'toolresult', text: 'grep result' }]); await shown(chat, 'grep result');
  // The engine moves a changed job to the end of its list; the row it belongs to stays. The last messages are read once more.
  const running = (await requests()).length;
  await jobs([job(2, 'running'), job(1, 'completed', { result: 'Result of job 1' })]);
  await wait(`${bar(0)}.status-completed`); await shown(bar(0), 'Result of job 1'); await shown(bar(1), 'Native 2');
  await page.waitForFunction(count => window.fixture.sent.filter(m => m.payload.action === 'transcript').length > count, {}, running);
  await reply([...opening, { role: 'assistant', text: 'Native answer' }]); await shown(chat, 'Native answer');
  const polls = (await requests()).length;
  await new Promise(done => setTimeout(done, 1800)); assert.equal((await requests()).length, polls, 'an ended job is not polled');
  await click(collapse); await gone(chat); await click(bar(0)); await shown(chat, 'Result of job 1');
  await reply([], { ok: false, transcript: undefined, error: 'Messages are gone' }); await shown(chat, 'Messages are gone'); await shown(chat, 'Result of job 1');
  // A job named after its assignment's first heading shows its agent, and an ended one what it found.
  await emit('chat/turnEnd', { promptId: 'turn-5', status: 'completed' }); await turn('turn-6'); await gone(chat);
  for (const [description, status, result, expected] of [
    ['# Target', 'running', null, 'grep · developer'],
    ['# Fix the parser', 'running', null, 'grep · Fix the parser'],
    ['# Target\n- Review   the parser', 'running', null, 'grep · Review the parser'],
    ['# Target', 'completed', '# Summary\n\n- Fixed   two bugs\nMore', 'Fixed two bugs'],
    ['# Target', 'completed', '## Only a heading', 'Only a heading'],
    ['# Target', 'completed', 'x'.repeat(200), 'x'.repeat(140)],
    ['# Target', 'failed', 'Worker crashed', 'Worker crashed'],
    ['# Fix the parser', 'failed', null, 'Fix the parser'],
  ]) {
    await jobs([job(1, status, { promptId: 'turn-6', description, result })]);
    await page.waitForFunction((selector, expected) => document.querySelector(selector)?.textContent === expected, {},
      `${bar(0)}.status-${status === 'failed' ? 'error' : status} .mode-worker-progress-text`, expected);
  }
  assert.deepEqual(errors, []);
  console.log('PASS: reasoning mode capability, consent, Persistent fixed/variable effort, Ultra worker routing, status, telemetry, one-shot task, rollback and default policy.');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
