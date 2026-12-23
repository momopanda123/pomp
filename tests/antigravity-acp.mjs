// Edge + the DEV mock only. No CLI, provider credentials or account changes.
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const webui = path.join(root, 'src/Pomp.WebUI');
const puppeteer = createRequire(path.join(root, '.agents/webui/tools/package.json'))('puppeteer-core');
const { createServer } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-acp-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
let browser;
try {
  await server.listen();
  browser = await puppeteer.launch({
    executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
    headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run'],
  });
  const page = await browser.newPage();
  await page.setViewport({ width: 660, height: 920 });
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  const id = name => `[data-testid="${name}"]`;
  const visible = selector => page.waitForSelector(selector, { visible: true });
  const click = async (name, suffix = '') => (await visible(id(name) + suffix)).click();
  const option = title => ` [role="option"]:is([title="${title}"],[aria-description="${title}"])`;
  const provider = 'antigravity-acp';
  const native = 'anthropic/claude-sonnet-5-5';
  const flash = `${provider}/gemini-flash`, pro = `${provider}/gemini-pro`;
  const frames = type => page.evaluate(type => window.pompMockHost.sent.filter(frame => frame.type === type).map(frame => frame.payload), type);
  const model = name => page.waitForFunction(name =>
    document.querySelector('[data-testid="model-chip"]:enabled:not([aria-busy])')?.textContent.includes(name), {}, name);
  const fill = async text => {
    await page.focus(id('composer-input'));
    await page.keyboard.down('Control'); await page.keyboard.press('A'); await page.keyboard.up('Control');
    await page.keyboard.sendCharacter(text);
  };
  const url = `http://127.0.0.1:${server.httpServer.address().port}/?locale=en&autosend=0&wordCompletion=0&speed=50`;
  const controls = ['permission-mode-chip', 'questions-switch', 'model-chip', 'thinking-chip', 'persistent-toggle', 'fast-toggle', 'context-meter'];
  const layout = () => page.evaluate(names => names.map(name => {
    const el = document.querySelector(`[data-testid="${name}"]`);
    if (!el || !el.getClientRects().length) throw Error(`Missing ${name}`);
    return [name, el.getBoundingClientRect().top];
  }).map(([name, y], _, all) => [name, Math.round((y - all[2][1]) / 12)]), controls);
  const permission = mode => visible(`${id('permission-mode-chip')}:enabled[data-mode="${mode}"]`);
  const checkAcp = async (mode = 'alwaysAsk') => {
    await permission(mode);
    await visible(`${id('computer-toggle')}:enabled[aria-pressed="false"]`);
    await visible(`${id('persistent-toggle')}[aria-disabled="false"][aria-pressed="false"]`);
    await visible(`${id('ultra-toggle')}[aria-disabled="false"][aria-pressed="false"]`);
    await visible(`${id('questions-switch')}:enabled[aria-checked="true"]`);
    await visible(`${id('fast-toggle')}[aria-disabled="true"][aria-pressed="false"]`);
    for (const [name, title] of [['persistent-toggle', 'Enable Persistent'], ['ultra-toggle', 'Enable Ultra'], ['questions-switch', 'Q&A'], ['fast-toggle', 'Antigravity ACP does not support Fast mode.']]) {
      assert.equal(await page.$eval(id(name), el => el.title || el.ariaDescription), title);
    }
    await click('fast-toggle');
    assert.deepEqual(await frames('session/fast'), []);
    assert.equal(await page.$(id('mode-confirm')), null);
    await visible(`${id('context-meter')} [role="meter"]`);
    assert.match(await page.$eval(id('context-meter'), el => el.textContent), /%.*256/i);
    await click('context-meter-open');
    await visible(id('context-seg-skills'));
    await visible(id('context-seg-context'));
    await page.keyboard.press('Escape');
  };
  const command = async text => { await fill(text); await click('send', ':enabled'); };
  const shown = (selector, text) => page.waitForFunction((selector, text) =>
    [...document.querySelectorAll(selector)].some(el => el.innerText.includes(text)), {}, selector, text);
  const exerciseAcpControls = async () => {
    const count = (await frames('computer/set')).length;
    await click('computer-toggle'); await click('computer-confirm-cancel');
    assert.equal((await frames('computer/set')).length, count);
    await click('computer-toggle'); await click('computer-confirm-enable');
    await visible(`${id('computer-toggle')}:enabled[aria-pressed="true"]`);
    if (process.env.POMP_DESKTOP_SCREENSHOT) await page.screenshot({ path: process.env.POMP_DESKTOP_SCREENSHOT });
    await click('computer-toggle'); await visible(`${id('computer-toggle')}:enabled[aria-pressed="false"]`);
    const [on, off] = (await frames('computer/set')).slice(count);
    assert.ok(on.desktop && !off.desktop && on.acpScope && on.acpScope === off.acpScope);
    for (const control of ['live-bookmarks', 'live-follow']) {
      await click(control, ':enabled[aria-pressed="false"]');
      await click(control, ':enabled[aria-pressed="true"]');
      await visible(`${id(control)}:enabled[aria-pressed="false"]`);
    }
    const before = (await frames('permission/mode')).length;
    await click('permission-mode-chip');
    await visible(id('permission-mode-popover'));
    assert.deepEqual(await page.$$eval(`${id('permission-mode-popover')} [role="option"]`, rows => rows.map(el => el.dataset.testid)),
      ['permission-mode-alwaysAsk', 'permission-mode-write', 'permission-mode-yolo']);
    if (process.env.POMP_PERMISSION_SCREENSHOT) await page.screenshot({ path: process.env.POMP_PERMISSION_SCREENSHOT });
    await click('permission-mode-yolo'); await click('permission-mode-confirm-cancel');
    await permission('alwaysAsk');
    assert.equal((await frames('permission/mode')).length, before);
    await click('permission-mode-chip'); await click('permission-mode-yolo'); await click('permission-mode-confirm-allow');
    await permission('yolo');
    await click('permission-mode-chip'); await click('permission-mode-alwaysAsk'); await permission('alwaysAsk');
    await click('permission-mode-chip'); await click('permission-mode-write'); await permission('write');
    assert.deepEqual((await frames('permission/mode')).slice(before).map(c => c.mode), ['yolo', 'alwaysAsk', 'write']);
    await click('model-chip');
    await visible(id('model-popover') + option(pro));
    assert.equal(await page.$(`${id('model-popover')} [role="option"][title*="orchestrator"]`), null);
    assert.doesNotMatch(await page.$eval(id('model-popover'), el => el.textContent), /Orchestrator/);
    await page.keyboard.press('Escape');
    await click('thinking-chip');
    await visible(id('thinking-popover'));
    assert.equal(await page.$(id('mode-ultra')), null);
    assert.equal(await page.$('.acp-pair'), null);
    assert.equal(await page.$(id('acp-planner-model')), null);
    assert.equal(await page.$(id('acp-executor-model')), null);
    await page.keyboard.press('Escape');
  };
  const exerciseModes = async sessionId => {
    await command('/permissions'); await click('permission-mode-write'); await permission('write');
    await command('/permissions'); await click('permission-mode-alwaysAsk'); await permission('alwaysAsk');
    await command('/computer'); await click('computer-confirm-enable');
    await visible(`${id('computer-toggle')}:enabled[aria-pressed="true"]`);
    await command('/computer'); await visible(`${id('computer-toggle')}:enabled[aria-pressed="false"]`);
    const requests = () => page.evaluate(() => window.pompMockHost.sent.filter(({ type }) =>
      ['chat/send', 'session/mode'].includes(type)));
    const before = (await requests()).length;
    const initialLevel = await page.$eval(id('thinking-chip'), el => el.innerText.trim());
    const nextLevel = initialLevel === 'Low' ? 'high' : 'low';
    const thinkingChanges = async () => (await frames('setup/command')).filter(p => p.action === 'setThinking');
    const priorChanges = (await thinkingChanges()).length;
    await command('/fast on');
    await shown('.notice.warning', 'Antigravity ACP does not support /fast');
    assert.equal((await requests()).length, before);
    assert.equal(await page.$eval(id('composer-input'), el => el.value), '/fast on');
    await fill('keep my draft');
    for (const enabled of [false, true]) {
      await click('questions-switch', ':enabled');
      await visible(`${id('questions-switch')}:enabled[aria-checked="${enabled}"]`);
      const answer = (await frames('chat/questions')).at(-1);
      assert.deepEqual([answer.sessionId, answer.enabled], [sessionId, enabled]);
      assert.ok(answer.root);
    }
    await click('persistent-toggle');
    await shown(id('mode-pending'), 'Token limit:');
    await click('persistent-thinking');
    assert.deepEqual(await page.$$eval(`${id('persistent-thinking-picker')} [role="option"]`, rows => rows.map(el => el.dataset.testid)),
      ['persistent-thinking-auto', 'persistent-thinking-low', 'persistent-thinking-high']);
    await click('persistent-thinking-auto');
    await click('persistent-minutes');
    await page.keyboard.down('Control'); await page.keyboard.press('A'); await page.keyboard.up('Control');
    await page.keyboard.type('7');
    await click('mode-confirm', ':enabled');
    await shown(id('persistent-edit'), 'Time limit: 7 min');
    const shots = process.env.POMP_SCREENSHOT_DIR;
    if (shots) {
      await mkdir(shots, { recursive: true });
      await page.screenshot({ path: path.join(shots, 'acp-persistent.png') });
    }
    await visible(`${id('persistent-toggle')}[aria-pressed="true"][aria-disabled="false"]`);
    assert.equal(await page.$eval(id('composer-input'), el => el.value), 'keep my draft');
    await command('/persistent status');
    await shown('.notice.info', 'Selected: Persistent · POMP-managed · Auto');
    await command('/persistent off');
    await visible(`${id('persistent-toggle')}[aria-pressed="false"][aria-disabled="false"]`);
    await click('ultra-toggle');
    await click('ultra-worker');
    await visible(id('ultra-worker-picker') + option('implementer'));
    await click('ultra-worker-picker', option(flash));
    await click('ultra-thinking', ':enabled');
    await click('ultra-thinking-low');
    await click('mode-confirm', ':enabled');
    await shown(id('mode-timeline'), flash);
    await command('/ultra agent implementer');
    await click('ultra-thinking', ':enabled');
    assert.deepEqual(await page.$$eval(`${id('ultra-thinking-picker')} [role="option"]`, rows => rows.map(el => el.dataset.testid)),
      ['ultra-thinking-auto', 'ultra-thinking-low', 'ultra-thinking-high']);
    await click('ultra-thinking-high');
    await click('mode-confirm', ':enabled');
    await shown(id('mode-timeline'), 'implementer (agent)');
    await command('/ultra status');
    await shown('.notice.info', 'Selected: Ultra · POMP-managed');
    await shown('.notice.info', 'Submodel thinking: High');
    await command(`/ultra model ${pro}`);
    await click('mode-confirm', ':enabled');
    await shown(id('mode-timeline'), pro);
    await command('/persistent finish the task');
    await shown(id('mode-pending'), 'This task only');
    await click('persistent-thinking');
    await click('persistent-thinking-low');
    assert.deepEqual((await requests()).slice(before).map(f => f.payload.mode), ['persistent', 'normal', 'ultra', 'ultra', 'ultra']);
    await click('mode-confirm', ':enabled');
    await visible(`${id('mode-timeline')} ${id('ultra-worker')}:enabled`);
    await shown(id('mode-timeline'), pro);
    await shown(id('mode-timeline'), 'Thinking: High');
    const ordered = (await requests()).slice(before);
    assert.ok(ordered.every(f => f.payload.sessionId === sessionId));
    assert.deepEqual(ordered.map(({ type, payload: p }) => type === 'chat/send' ? [type, p.text, p.restoreMode]
      : p.mode === 'ultra' ? [p.mode, p.ultraWorker, p.ultraThinking]
      : p.mode === 'persistent' ? [p.mode, p.persistentThinking, p.maxMinutes, p.restoreMode] : [p.mode]), [
      ['persistent', 'auto', 7, undefined], ['normal'], ['ultra', `model:${flash}`, 'low'],
      ['ultra', 'agent:implementer', 'high'], ['ultra', `model:${pro}`, 'high'],
      ['persistent', 'low', 30, 'ultra'], ['chat/send', 'finish the task', 'ultra'],
    ]);
    assert.equal((await thinkingChanges()).length, priorChanges, 'worker and Persistent efforts do not change the chat effort');
    await click('thinking-chip');
    await click('thinking-popover', option(nextLevel));
    await shown(`${id('thinking-chip')}:not([aria-busy])`, nextLevel === 'low' ? 'Low' : 'High');
    assert.deepEqual((await thinkingChanges()).slice(priorChanges).map(p => p.level), [nextLevel]);
    assert.equal((await requests()).length, before + ordered.length);
    await visible(`${id('ultra-toggle')}[aria-pressed="true"][aria-disabled="false"]`);
    await shown(id('mode-timeline'), pro); await shown(id('mode-timeline'), 'Thinking: High');
    await click('model-chip', ':enabled'); await click('model-popover', option(flash)); await model('Gemini Flash');
    assert.ok(await page.$(`${id('ultra-toggle')}[aria-pressed="true"]`));
    await shown(id('mode-timeline'), pro); await shown(id('mode-timeline'), 'Thinking: High');
    await click('ultra-toggle'); await page.waitForSelector(id('mode-timeline'), { hidden: true });
    assert.equal((await frames('session/mode')).at(-1).mode, 'normal');
    await click('ultra-toggle'); await shown(id('mode-pending'), pro); await shown(id('mode-pending'), 'Thinking: High');
    await click('mode-cancel');
    assert.deepEqual(await frames('session/fast'), []);
    assert.deepEqual(await frames('conversation/tab'), []);
    assert.deepEqual(await frames('session/new'), []);
    assert.deepEqual(await page.$$eval('.partner-tab', rows => rows.map(el => el.dataset.sessionId)), [sessionId]);
  };
  await page.goto(`${url}&scenario=chat`);
  await visible(`${id('partner-tab-agent:pomp')}.active[data-session-id]`);
  await model('Claude Sonnet');
  const owner = await page.$eval(id('partner-tab-agent:pomp'), el => el.dataset.sessionId);
  assert.ok(owner && !owner.startsWith('acp:'));
  const sameConversation = async draft => {
    assert.deepEqual(await page.$$eval('.partner-tab', rows => rows.map(el => el.dataset.sessionId)), [owner]);
    await visible(`${id('partner-tab-agent:pomp')}.active`);
    assert.equal(await page.$eval(id('composer-input'), el => el.value), draft);
  };
  await fill('native draft');
  await click('tab-accounts');
  await visible(id('login-anthropic'));
  await click('login-antigravity-acp');
  assert.equal(await page.$(id('login-starting')), null, 'ACP sign-in must not show starting card');
  assert.equal(await page.$(id('login-running')), null, 'ACP sign-in must not show running card');
  await visible(`${id('login-antigravity-acp')} ${id('provider-connected')}`);
  assert.equal(await page.$(id('login-card')), null, 'no login progress group or succeeded banner after sign-in');
  assert.equal(await page.$(id('login-succeeded')), null);
  assert.equal(await page.$('.login-section'), null);
  assert.match(await page.$eval(id('account-antigravity-acp'), el => el.textContent), /official Antigravity CLI/);
  await visible(id('logout-antigravity-acp'));
  await visible(id('account-summary-antigravity-acp'));
  await click('account-toggle-antigravity-acp');
  await visible(`${id('account-antigravity-acp')} ${id('subscription-usage')}`);
  const acpAccountText = await page.$eval(id('account-antigravity-acp'), el => el.textContent);
  assert.match(acpAccountText, /Gemini/);
  assert.match(acpAccountText, /Claude\/GPT/);
  assert.doesNotMatch(acpAccountText, /Gemini Flash|Claude Opus 5\.5/);
  assert.equal(await page.$(`${id('account-antigravity-acp')} .usage-slot-models`), null);
  const bars = await page.$$eval(`${id('account-antigravity-acp')} .usage-bar`, list => list.map(el => el.getBoundingClientRect().left));
  assert.equal(bars.length, 4); assert.equal(new Set(bars).size, 1, 'the two groups share full-width account columns');
  for (const [button, list] of [['editor-model-model', 'editor-model-popover'], ['model-role-task', 'model-role-popover']]) {
    await click(button, ':enabled');
    await visible(id(list) + option(native));
    assert.equal(await page.$(`${id(list)} [role="option"][title^="${provider}/"]`), null);
    await page.keyboard.press('Escape');
  }
  await click('tab-chat');
  await model('Claude Sonnet');
  await sameConversation('native draft');
  // In-place selection must not clear the worker or change the tab's draft, even before its first prompt.
  await command(`/ultra model ${flash}`);
  await click('mode-confirm', ':enabled'); await shown(id('mode-timeline'), flash);
  await fill('native draft');
  await click('model-chip'); await click('model-popover', option(pro)); await model('Gemini Pro');
  assert.ok(await page.$(id('mode-timeline')), 'Ultra must survive native → ACP');
  await shown(id('mode-timeline'), flash); await sameConversation('native draft');
  await click('model-chip'); await click('model-popover', option(native)); await model('Claude Sonnet');
  assert.ok(await page.$(id('mode-timeline')), 'Ultra must survive ACP → native');
  await shown(id('mode-timeline'), flash); await sameConversation('native draft');
  await click('ultra-toggle'); await page.waitForSelector(id('mode-timeline'), { hidden: true });
  const nativeLayout = await layout();
  await click('permission-mode-chip'); await click('permission-mode-write'); await permission('write');
  await click('partner-chip');
  await visible(`${id('partner-popover')} [role="option"]`);
  assert.doesNotMatch(await page.$eval(id('partner-popover'), el => el.textContent), /Antigravity ACP/);
  await page.keyboard.press('Escape');
  await click('model-chip');
  await click('model-popover', option(flash));
  await model('Gemini Flash');
  await sameConversation('native draft');
  await visible(`${id('quota-slide')}[data-provider="antigravity-acp"] ${id('quota-limit')}`);
  const bar = await page.$eval(id('quota-open'), el => el.textContent);
  assert.match(bar, /Gemini/); assert.doesNotMatch(bar, /Claude|GPT/);
  await click('quota-open');
  const subscriptions = await page.$$eval(`${id('quota-popover')} ${id('usage-overview-item')}`, items => items.map(item => item.innerText));
  const acpUsage = subscriptions.find(text => text.includes('Antigravity ACP'));
  assert.ok(acpUsage && subscriptions.some(text => !text.includes('Antigravity ACP')), JSON.stringify(subscriptions));
  for (const label of ['Gemini', 'Claude/GPT', '5 hours', 'Weekly', '63%', '50%']) assert.ok(acpUsage.includes(label), acpUsage);
  assert.doesNotMatch(acpUsage, /Gemini Flash|Claude Opus 5\.5/);
  assert.equal(await page.$(`${id('quota-popover')} .usage-slot-models`), null);
  await page.keyboard.press('Escape');
  await checkAcp('write');
  assert.deepEqual(await layout(), nativeLayout, 'switching to ACP preserves the composer rows');
  await click('thinking-chip');
  assert.equal(await page.$(id('acp-worker-hint')), null);
  assert.deepEqual(await page.$$eval(`${id('thinking-popover')} [role="option"]`, rows => rows.map(el => el.title || el.ariaDescription)),
    ['low', 'high']);
  await click('thinking-popover', option('low'));
  await visible(`${id('thinking-chip')}:not([aria-busy])`);
  await fill('draft from agy');
  await click('session-quick');
  await visible(`${id('session-list')} ${id('session-row-menu')}`);
  await click('session-quick');
  await click('tab-agents');
  await visible(id('agents-tab-running'));
  await click('agents-tab-advisors');
  await click('advisor-new', ':enabled');
  await click('advisor-model-picker');
  await visible(id('advisor-model-popover') + option(native));
  assert.equal(await page.$(`${id('advisor-model-popover')} [role="option"][title^="${provider}/"]`), null);
  await page.keyboard.press('Escape');
  await click('advisor-cancel');
  await click('agents-tab-roles');
  await click('role-edit-implementer');
  await page.select('#role-tools-select', 'readOnly');
  await page.select('#role-thinking-select', 'max');
  await click('role-model-picker');
  await click('role-model-direct');
  await click('role-model-direct-picker');
  await click('role-model-direct-popover', option(pro));
  assert.match(await page.$eval(id('role-model-direct-picker'), el => el.textContent), /Gemini Pro/);
  assert.equal(await page.$(id('role-acp-tools')), null);
  assert.equal(await page.$eval('#role-tools-select', el => el.value), 'readOnly', 'keep readOnly role permissions on ACP');
  assert.equal(await page.$eval(id('role-save-btn'), el => el.disabled), false, 'readOnly ACP role can be saved');
  assert.deepEqual(await page.$$eval('#role-thinking-select option', options => options.map(o => o.value)), ['auto', 'low', 'high']);
  await page.select('#role-tools-select', 'all');
  await page.select('#role-thinking-select', 'high');
  await click('role-save-btn', ':enabled');
  await page.waitForSelector(id('role-editor'), { hidden: true });
  assert.match(await page.$eval(id('role-model-implementer'), el => el.textContent), /Gemini Pro/);
  assert.equal((await frames('agents/command')).filter(p => p.action === 'saveRole').at(-1).role.model, pro);
  await click('agents-tab-teams');
  const projectTeam = `${id('team-card-feature-dev')}:not(.is-shadowed)`;
  // Read-only members inheriting ACP (architect) are runnable just like native roles.
  await visible(`${projectTeam} ${id('team-message-feature-dev')}:enabled`);
  await (await visible(`${projectTeam} ${id('team-edit-feature-dev')}`)).click();
  assert.equal(await page.$(id('team-acp-restrictions')), null);
  await visible(`${id('team-save-btn')}:enabled`);
  await click('team-isolation-input');
  await visible(`${id('team-save-btn')}:enabled`);
  assert.equal(await page.$(id('team-acp-restrictions')), null);
  await click('team-isolation-input');
  await click('team-save-btn', ':enabled');
  await visible(`${projectTeam} ${id('team-message-feature-dev')}:enabled`);
  await click('tab-chat');
  await click('model-chip');
  await visible(id('model-popover') + option(pro));
  await click('model-popover', option(native));
  await visible(`${id('persistent-toggle')}[aria-disabled="false"]`);
  assert.deepEqual(await layout(), nativeLayout);
  await model('Claude Sonnet');
  await sameConversation('draft from agy');
  await permission('write');
  await click('permission-mode-chip'); await click('permission-mode-alwaysAsk'); await permission('alwaysAsk');

  // Selecting another ACP model before any prompt must not require an existing CLI history entry.
  await click('model-chip'); await click('model-popover', option(pro));
  await model('Gemini Pro'); await sameConversation('draft from agy'); await checkAcp();
  await exerciseAcpControls(); await sameConversation('draft from agy');
  await click('model-chip'); await click('model-popover', option(native));
  await model('Claude Sonnet'); await sameConversation('draft from agy');
  await permission('write');
  await click('permission-mode-chip'); await click('permission-mode-alwaysAsk'); await permission('alwaysAsk');

  const applyWorker = async (selector, level) => {
    await click('ultra-thinking', ':enabled');
    assert.deepEqual(await page.$$eval(`${id('ultra-thinking-picker')} [role="option"]`, rows => rows.map(row => row.dataset.testid)),
      ['ultra-thinking-auto', 'ultra-thinking-low', 'ultra-thinking-high']);
    await click(`ultra-thinking-${level}`);
    await click('mode-confirm', ':enabled');
    await visible(`${id('mode-timeline')} ${id('ultra-worker')}:enabled`);
    const reply = (await frames('session/mode')).at(-1);
    assert.deepEqual([reply.sessionId, reply.mode, reply.ultraWorker, reply.ultraThinking], [owner, 'ultra', selector, level]);
    await model('Claude Sonnet');
  };
  await click('ultra-toggle');
  await shown(id('mode-pending'), flash);
  await applyWorker(`model:${flash}`, 'low');
  await sameConversation('draft from agy');
  await click('ultra-worker');
  await click('ultra-worker-picker', option('implementer'));
  await applyWorker('agent:implementer', 'high');
  await sameConversation('draft from agy');
  for (const [command, selector, level] of [[`/ultra model ${pro}`, `model:${pro}`, 'low'], ['/ultra agent implementer', 'agent:implementer', 'high']]) {
    await fill(command);
    await click('send', ':enabled');
    await visible(id('mode-pending'));
    await applyWorker(selector, level);
    await sameConversation('');
  }
  const setup = await frames('setup/command');
  assert.deepEqual(setup.filter(p => p.action === 'login').map(p => p.provider), [provider]);
  assert.deepEqual(setup.filter(p => p.action === 'setModel').map(p => `${p.provider}/${p.modelId}`), [pro, native, flash, native, pro, native]);
  assert.equal(setup.some(p => p.action === 'setOrchestrator'), false);
  assert.deepEqual(setup.filter(p => p.action === 'setThinking').map(p => p.level), ['low']);
  assert.ok(!setup.some(p => ['loginConsole', 'answerPrompt', 'logout'].includes(p.action)));
  assert.deepEqual(await frames('conversation/tab'), []);
  assert.deepEqual(await frames('session/new'), []);
  assert.deepEqual(await frames('chat/send'), []);
  await click('model-chip'); await click('model-popover', option(pro));
  await model('Gemini Pro');
  await visible(`${id('ultra-toggle')}[aria-pressed="true"]`);
  await shown(id('mode-timeline'), 'implementer (agent)'); await shown(id('mode-timeline'), 'Thinking: High');
  await exerciseModes(owner);
  await sameConversation('');

  // Signing out of Antigravity ACP removes it from Connected Accounts and restores the native chat model.
  await click('tab-accounts');
  await click('logout-antigravity-acp');
  await click('logout-yes-antigravity-acp');
  await page.waitForSelector(id('account-antigravity-acp'), { hidden: true });
  assert.equal(await page.$(`${id('login-antigravity-acp')} ${id('provider-connected')}`), null);
  assert.deepEqual((await frames('setup/command')).filter(p => p.action === 'logout').map(p => p.provider), [provider]);
  await click('tab-chat');
  await model('Claude Sonnet');

  // Without a native credential the original agent keeps its tab in a CLI-only conversation.
  await page.goto(`${url}&scenario=chat&accounts=none`);
  await click('login-antigravity-acp');
  await visible(`${id('partner-tab-agent:pomp')}.active[data-session-id^="acp:"]`);
  await model('Gemini Pro');
  await checkAcp();
  await exerciseModes(await page.$eval(id('partner-tab-agent:pomp'), el => el.dataset.sessionId));
  await visible(`${id('quota-open')} ${id('quota-limit')}`);
  assert.match(await page.$eval(id('quota-open'), el => el.textContent), /Gemini/);
  await click('model-chip'); await click('model-popover', option(`${provider}/claude-opus-5-5`));
  await model('Claude Opus');
  const thirdParty = await page.$eval(id('quota-open'), el => el.textContent);
  assert.match(thirdParty, /Claude\/GPT/); assert.doesNotMatch(thirdParty, /Gemini/);
  assert.equal(await page.$$eval('.partner-tab', rows => rows.length), 1);
  await click('session-quick');
  await visible(id('session-list'));
  await click('session-row-menu');
  await visible(id('session-copy-id'));
  await visible(id('session-rename'));
  await visible(id('session-delete'));
  assert.equal(await page.$(id('session-preview')), null);
  await click('session-quick');
  await page.setViewport({ width: 474, height: 674 });
  await checkAcp();
  await exerciseAcpControls();
  await click('model-chip'); await click('model-popover', option(`${provider}/claude-opus-5-5`)); await model('Claude Opus');
  await click('persistent-toggle');
  await click('persistent-thinking');
  assert.deepEqual(await page.$$eval(`${id('persistent-thinking-picker')} [role="option"]`, rows => rows.map(el => el.dataset.testid)),
    ['persistent-thinking-auto', 'persistent-thinking-high']);
  await page.keyboard.press('Escape');
  await click('mode-cancel');
  await click('ultra-toggle');
  await shown(id('mode-pending'), pro);
  await click('ultra-worker'); await click('ultra-worker-auto');
  await click('ultra-thinking');
  assert.deepEqual(await page.$$eval(`${id('ultra-thinking-picker')} [role="option"]`, rows => rows.map(el => el.dataset.testid)),
    ['ultra-thinking-auto', 'ultra-thinking-high']);
  await page.keyboard.press('Escape');
  await click('mode-cancel');
  const priorAnswers = await page.$$eval('.msg.assistant .bubble-performance', rows => rows.length);
  await fill('ACP footer'); await click('send', ':enabled');
  await page.waitForFunction(prior => !document.querySelector('[data-testid="stop"]') && [...document.querySelectorAll('.msg.assistant .bubble-performance')].slice(prior).some(el => el.textContent.includes('899')), {}, priorAnswers);
  for (const role of ['user', 'assistant']) {
    const buttons = await page.$$eval(`.msg.${role} .bubble-actions`, groups => [...groups.at(-1).querySelectorAll('button:enabled')].map(button => button.dataset.testid));
    assert.deepEqual(buttons, ['bubble-copy', 'bubble-rewind', 'bubble-retry', 'bubble-fork']);
  }
  const stats = await page.$$eval('.msg.assistant .bubble-footer', groups => {
    const footer = groups.at(-1);
    return { time: footer.querySelector('time')?.dateTime, values: [...footer.querySelectorAll('.bubble-performance > span')].map(el => el.textContent) };
  });
  assert.ok(Number.isFinite(Date.parse(stats.time)));
  assert.match(stats.values[0], /8[.]0.?s/); assert.match(stats.values[1], /112[.]4/); assert.match(stats.values[2], /899/);
  assert.deepEqual(await frames('conversation/tab'), []);
  assert.deepEqual(errors, []);
  console.log('PASS ACP sign-in, in-place chat model and drafts, roles, teams, Ultra workers and CLI-only history');
} finally {
  await browser?.close();
  await server.close();
  await rm(temp, { recursive: true, force: true });
}
