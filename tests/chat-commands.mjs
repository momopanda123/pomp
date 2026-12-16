// Exercise the actual composer, pickers, panels and reducer in Edge. Only the VS/engine bridge is a test double.
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url)), webui = path.join(root, 'src/Pomp.WebUI');
const puppeteer = createRequire(path.join(root, '.agents/webui/tools/package.json'))('puppeteer-core');
const { createServer } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-commands-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
let browser;
try {
  await server.listen();
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run'] });
  const page = await browser.newPage(); await page.setViewport({ width: 850, height: 900 });
  const errors = []; page.on('pageerror', e => errors.push(e.message));
  page.setDefaultTimeout(6000); page.setDefaultNavigationTimeout(30000);
  const id = name => `[data-testid="${name}"]`, input = id('composer-input');
  const visible = async selector => page.waitForSelector(selector, { visible: true });
  const click = async selector => (await visible(selector)).click();
  const fill = async text => { await page.focus(input); await page.keyboard.down('Control'); await page.keyboard.press('A'); await page.keyboard.up('Control'); await page.keyboard.sendCharacter(text); };
  const draft = () => page.$eval(input, el => el.value);
  const command = async (name, key = false) => { await fill(name); if (key) await page.keyboard.press('Enter'); else await click(`${id('send')}:enabled`); };
  const shown = (sel, text) => page.waitForFunction((s, t) => [...document.querySelectorAll(s)].some(el => el.innerText.includes(t)), {}, sel, text);
  const frames = type => page.evaluate(t => window.pompMockHost.sent.filter(m => m.type === t).map(m => m.payload), type);
  const emit = (type, payload) => page.evaluate((type, payload) => window.pompMockHost.emit({ type, payload }), type, payload);
  const warning = async (name, message) => {
    const selector = '.transcript .notice.warning';
    const before = await page.evaluateHandle(sel => [...document.querySelectorAll(sel)].at(-1), selector);
    try {
      await command(name);
      await page.waitForFunction((sel, text, prior) => {
        const last = [...document.querySelectorAll(sel)].at(-1);
        return last !== prior && last?.innerText.includes(text);
      }, {}, selector, message, before);
      assert.equal(await draft(), name);
    } finally { await before.dispose(); }
  };
  const test = async (name, run, options = '') => {
    if (process.argv[2] && !name.includes(process.argv[2])) return;
    await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?${options}&scenario=chat&locale=en&autosend=0&wordCompletion=0&speed=3`);
    try {
      // The dev bridge is imported after the shell loads; its first Vite transform can outlast an interaction deadline.
      await page.waitForSelector(`${input}:enabled`, { visible: true, timeout: page.getDefaultNavigationTimeout() });
      await visible('.partner-tab.active[data-session-id]'); await run();
    } catch (e) { throw new Error([name, ...errors].join(': '), { cause: e }); }
    console.log(`PASS ${name}`);
  };

  await test('help, navigation, usage, sessions, rename, compact and new', async () => {
    // Keyboard completion is not execution. Mouse choosing from /help is not execution either.
    await fill('/hel'); await page.keyboard.press('Tab'); assert.equal(await draft(), '/help ');
    await page.keyboard.press('Enter'); await visible(id('slash-popup'));
    const names = await page.$$eval(`${id('slash-popup')} [role="option"] strong`, nodes => nodes.map(n => n.innerText));
    assert.ok(names.includes('/thinking') && !names.includes('/effort'));
    await click(`${id('slash-popup')} ::-p-text(/sessions)`);
    assert.equal(await draft(), '/sessions '); assert.equal(await page.$(id('sessions-panel')), null);
    await page.keyboard.press('Enter'); await visible(`${id('session-list')} li`);
    assert.equal(await page.$$eval('#page-chat button[aria-label="New conversation" i]', buttons => buttons.length), 1);
    await page.keyboard.press('Escape');
    await command('/rename Slash fixture', true); await shown(id('session-name'), 'Slash fixture');
    for (const text of ['/compact retain tests', '/pomp-compact retain docs']) {
      const n = (await frames('session/history')).filter(f => f.action === 'compact').length;
      await command(text, true);
      await page.waitForFunction(n => [...document.querySelectorAll('.transcript .notice')].filter(el => el.innerText.includes('Context compacted:')).length > n, {}, n);
      assert.equal((await frames('session/history')).filter(f => f.action === 'compact').at(-1).instructions, text.split(' ').slice(1).join(' '));
    }
    for (const [name, tab] of [['accounts', 'accounts'], ['login', 'accounts'], ['work', 'work'], ['agents', 'agents']]) {
      await command(`/${name}`); await visible(`#page-${tab}:not([hidden])`); await click(id('tab-chat'));
    }
    await command('/usage'); await shown('.transcript', 'Account usage'); await shown('.transcript', '%'); assert.equal(await page.$eval('#page-chat', el => el.hidden), false);
    const original = await page.$eval('.partner-tab.active', el => el.dataset.sessionId);
    await command('/new'); await page.waitForFunction(before => { const current = document.querySelector('.partner-tab.active')?.dataset.sessionId; return current && current !== before; }, {}, original);
    assert.equal((await frames('chat/send')).length, 0); assert.equal((await frames('session/new')).length, 1);
    await click(`${id('session-name')}:enabled`); await visible(id('session-rename-input'));
    assert.equal(await page.$eval(id('session-rename-input'), el => el.placeholder), 'Rename conversation');
    await page.keyboard.sendCharacter('Inline fixture'); await page.keyboard.press('Enter');
    await shown(id('session-name'), 'Inline fixture');
  });

  await test('Korean inline session rename uses rename placeholder instead of new conversation', async () => {
    const original = await page.$eval('.partner-tab.active', el => el.dataset.sessionId);
    await command('/new'); await page.waitForFunction(before => { const current = document.querySelector('.partner-tab.active')?.dataset.sessionId; return current && current !== before; }, {}, original);
    await click(`${id('session-name')}:enabled`); await visible(id('session-rename-input'));
    assert.equal(await page.$eval(id('session-rename-input'), el => el.placeholder), '대화명 변경');
    await page.keyboard.press('Escape');
    await click(id('session-quick')); await visible(`${id('session-list')} li.current`);
    await click(`.session-list li.current ${id('session-row-menu')}:enabled`);
    const labels = await page.$$eval('.session-row-actions [role="menuitem"]', nodes => nodes.map(n => n.innerText.trim()));
    assert.deepEqual(labels, ['미리보기', '대화명 변경', '삭제']);
    const idCheck = await page.evaluate(() => {
      const actions = document.querySelector('.session-row-actions');
      const idEl = actions?.querySelector('[data-testid="session-row-id"]');
      const previewEl = actions?.querySelector('[data-testid="session-preview"]');
      const copyBtn = idEl?.querySelector('[data-testid="session-copy-id"]');
      return {
        text: idEl?.querySelector('code')?.textContent?.trim(),
        copyTitle: copyBtn?.getAttribute('title'),
        beforePreview: !!(idEl && previewEl && (idEl.compareDocumentPosition(previewEl) & Node.DOCUMENT_POSITION_FOLLOWING)),
      };
    });
    const currentId = await page.$eval('.partner-tab.active', el => el.dataset.sessionId);
    assert.equal(idCheck.text, currentId, 'session row actions must display the session ID');
    assert.equal(idCheck.copyTitle, '세션 ID 복사');
    assert.equal(idCheck.beforePreview, true, 'session ID + copy button must appear left of 미리보기');
    await page.evaluate(() => {
      window.__copiedSessionId = '';
      Object.defineProperty(navigator, 'clipboard', {
        configurable: true,
        value: { writeText: async value => { window.__copiedSessionId = value; } },
      });
    });
    await click(id('session-copy-id'));
    await page.waitForFunction(expected => window.__copiedSessionId === expected, {}, currentId);
    await click(id('session-rename')); await visible(id('session-row-rename-input'));
    assert.equal(await page.$eval(id('session-row-rename-input'), el => el.placeholder), '대화명 변경');
    await page.keyboard.press('Escape');
    assert.equal(await page.$(id('session-row-rename')), null);
    assert.ok(await page.$(id('sessions-panel')), 'Escape cancels row rename without closing the list');
  }, 'locale=ko');

  await test('conversation list menu renames both noncurrent and current conversations', async () => {
    const original = await page.$eval('.partner-tab.active', el => el.dataset.sessionId);
    await command('/new'); await page.waitForFunction(before => { const current = document.querySelector('.partner-tab.active')?.dataset.sessionId; return current && current !== before; }, {}, original);
    await click(id('session-quick')); await visible(`${id('session-list')} li:not(.current)`);
    const otherMenu = `.session-list li:not(.current) ${id('session-row-menu')}:enabled`;
    await click(otherMenu);
    const labels = await page.$$eval('.session-row-actions [role="menuitem"]', nodes => nodes.map(n => n.innerText.trim()));
    assert.deepEqual(labels, ['Preview', 'Rename', 'Delete']);
    await click(id('session-rename')); await visible(id('session-row-rename-input'));
    assert.equal(await page.$eval(id('session-row-rename-input'), el => el.placeholder), 'Rename conversation');
    await page.keyboard.sendCharacter('Renamed history row');
    await page.keyboard.press('Enter');
    await shown('.session-list li:not(.current) .session-title', 'Renamed history row');
    const renameFrame = (await frames('session/history')).filter(f => f.action === 'rename').at(-1);
    assert.ok(renameFrame.id && renameFrame.root && renameFrame.sessionId, 'list rename sends target identity');
    assert.notEqual(await page.$eval(id('session-name'), el => el.innerText), 'Renamed history row');
    await click(`.session-list li.current ${id('session-row-menu')}:enabled`);
    await click(id('session-rename')); await visible(id('session-row-rename-input'));
    await page.keyboard.sendCharacter('Renamed current via list');
    await click(`${id('session-row-rename-save')}:enabled`);
    await shown('.session-list li.current .session-title', 'Renamed current via list');
    await shown(id('session-name'), 'Renamed current via list');
  });

  await test('palette preserves multiline drafts and never executes a held completion key', async () => {
    await fill('/ne'); await page.keyboard.down('Enter'); await page.keyboard.down('Enter'); await page.keyboard.up('Enter');
    assert.equal(await draft(), '/new '); assert.equal((await frames('session/new')).length, 0);
    await fill('/he'); await page.keyboard.down('Shift'); await page.keyboard.press('Enter'); await page.keyboard.up('Shift'); await page.keyboard.type('second line');
    await page.keyboard.down('Control'); await page.keyboard.press('Home'); await page.keyboard.up('Control'); await page.keyboard.press('End');
    await visible(id('slash-popup')); await page.keyboard.press('Tab'); assert.equal(await draft(), '/help \nsecond line');
    await fill('/skill:example/deep task'); await click(id('slash')); await click(`${id('slash-popup')} ::-p-text(/rename)`);
    assert.equal(await draft(), '/rename task'); assert.equal((await frames('chat/send')).length, 0);
  });

  await test('login reveals provider chooser without automatically signing in', async () => {
    const chooser = id('setup-add'), toggle = `${chooser} .view-section-toggle`;
    await command('/accounts'); await visible(`${chooser} [data-provider="anthropic"]`);
    await click(toggle); await visible(`${toggle}[aria-expanded="false"]`); await click(id('tab-chat'));
    await command('/accounts'); await visible(`${toggle}[aria-expanded="false"]`); await click(id('tab-chat'));
    await command('/login'); await visible(`${toggle}[aria-expanded="true"]`);
    await page.waitForFunction(sel => document.querySelector(sel).contains(document.activeElement), {}, chooser);
    assert.equal((await frames('setup/command')).filter(f => f.action === 'login').length, 0);
    await click(`${chooser} [data-provider="anthropic"]`); await visible(id('login-running'));
    assert.equal((await frames('setup/command')).findLast(f => f.action === 'login').provider, 'anthropic');
    await click(id('login-cancel')); assert.equal((await frames('chat/send')).length, 0);
  });

  await test('healthy connection is read-only; only failure offers recovery', async () => {
    const dot = id('connection-dot');
    await click(dot);
    await emit('bridge/state', { state: 'reconnecting' }); await click(dot);
    await emit('bridge/state', { state: 'failed', reason: 'workspaceTrustRequired' }); await click(dot);
    assert.deepEqual(await frames('bridge/restart'), []);
    await emit('bridge/state', { state: 'failed' });
    await click(`button${dot}`);
    assert.equal((await frames('bridge/restart')).length, 1);
  });

  await test('restore-all only appears for several hidden composer controls', async () => {
    const open = async () => {
      await page.click(id('mention'), { button: 'right' });
      await visible(id('composer-control-live'));
    };
    await open(); await click(id('composer-control-live'));
    await open(); assert.equal(await page.$(id('composer-control-show-all')), null);
    await click(id('composer-control-bookmarks'));
    await open(); await click(id('composer-control-show-all'));
    await visible(id('live-follow')); await visible(id('live-bookmarks'));
  });

  await test('selectors and computer consent', async () => {
    await command('/model'); await click(`${id('model-popover')} [title="openai-codex/gpt-6-luna"]`);
    await shown(`${id('pickers-composer')} ${id('model-chip')}`, 'Luna'); assert.equal((await frames('setup/command')).findLast(m => m.action === 'setModel').modelId, 'gpt-6-luna');
    for (const [name, level] of [['thinking', 'low'], ['effort', 'high']]) {
      await command(`/${name}`); await click(`${id('thinking-popover')} [role="option"][title="${level}"]`);
      await page.waitForFunction(level => document.querySelector('[data-testid="pickers-composer"] [data-testid="thinking-chip"]').title.includes(level), {}, level);
      assert.equal((await frames('setup/command')).findLast(m => m.action === 'setThinking').level, level);
    }
    await command('/permissions'); await click(id('permission-mode-write')); await visible(`${id('permission-mode-chip')}[data-mode="write"]`);
    assert.equal((await frames('permission/mode')).at(-1).mode, 'write');
    await command('/computer'); await visible(id('computer-confirm-popover')); assert.equal((await frames('computer/set')).length, 0);
    await click(id('computer-confirm-enable')); await visible(`${id('computer-toggle')}[aria-pressed="true"]`);
    await command('/computer'); await visible(`${id('computer-toggle')}[aria-pressed="false"]`);
    assert.deepEqual((await frames('computer/set')).map(f => f.desktop), [true, false]);
    assert.equal((await frames('chat/send')).length, 0);
  });

  await test('tools only configures goal tools; chat confirms the goal and budget', async () => {
    await fill('Keep this draft');
    await click(id('tab-tools')); await click(id('tools-tab-conversation'));
    await visible(`${id('tool-request_goal_run')}:enabled`);
    assert.equal(await page.$$eval('#tools-conversation button', buttons => buttons.some(b => b.innerText.trim() === 'Goal run')), false);
    await click(`${id('tool-goal')}:enabled`); await click(`${id('tools-apply')}:enabled`);
    await visible(`${id('tool-goal')}[aria-checked="false"]:enabled`);
    const active = (await frames('tools/command')).findLast(f => f.action === 'set').active;
    assert.ok(!active.includes('goal') && active.includes('request_goal_run'));
    await click(id('tab-chat'));
    assert.equal(await draft(), 'Keep this draft');
    assert.equal(await page.$(id('goal-text')), null);
    await command('/goal Audit the build', true);
    await visible(id('goal-text'));
    await click(id('tab-tools')); await visible(id('tool-goal')); await click(id('tab-chat'));
    assert.equal(await page.$eval(id('goal-text'), el => el.value), 'Audit the build');
    await page.focus(id('goal-text')); await page.keyboard.down('Control'); await page.keyboard.press('A'); await page.keyboard.up('Control'); await page.keyboard.press('Backspace');
    await click(`${id('goal-start')}:enabled`); await visible(id('goal-error'));
    assert.deepEqual(await frames('workspace/goal'), []);
    await page.type(id('goal-text'), 'Check the build'); await page.type(id('goal-budget'), '12000');
    await click(`${id('goal-start')}:enabled`);
    const requests = await frames('workspace/goal');
    assert.equal(requests.length, 1); assert.equal(requests[0].action, 'start');
    assert.equal(requests[0].text, 'Check the build'); assert.equal(requests[0].tokenBudget, 12000);
    assert.deepEqual(await frames('chat/send'), []);
  });

  await test('goal confirmation and side questions', async () => {
    await command('/goal Audit the fixture', true); assert.equal(await page.$eval(id('goal-text'), el => el.value), 'Audit the fixture');
    assert.equal((await frames('workspace/goal')).length, 0);
    await warning('/goal Replace this', 'open goal card'); assert.equal(await page.$eval(id('goal-text'), el => el.value), 'Audit the fixture');
    await click(`${id('goal-start')}:enabled`); const frame = (await frames('workspace/goal')).at(-1); assert.equal(frame.text, 'Audit the fixture'); assert.equal(frame.action, 'start');
    await emit('workspace/goalState', { requestId: frame.requestId, ok: false, stage: 'refused', error: 'Fixture refusal' }); await shown(id('goal-error'), 'Fixture refusal'); await click(id('goal-cancel'));
    await command('/btw'); await visible(id('btw-panel')); assert.equal((await frames('btw/ask')).length, 0); await click(id('btw-close'));
    await command('/btw What changed?', true); await shown(id('btw-turn'), 'What changed?'); await shown('.btw-answer', 'second step');
    assert.equal((await frames('btw/ask')).at(-1).question, 'What changed?'); assert.doesNotMatch(await page.$eval('.transcript', el => el.innerText), /What changed\?/);
    await click(id('btw-close')); assert.equal((await frames('chat/stop')).length, 0); assert.equal((await frames('chat/send')).length, 0);
  });

  await test('workspace and session identity never change behind the host', async () => {
    for (const cmd of ['/move C:/other', '/cd:C:/other', '/wt branch', '/worktree branch', '/add-dir extra', '/remove-dir extra'])
      await warning(cmd, 'open the solution or folder in Visual Studio');
    await warning('/session:DELETE', 'confirm which one to delete');
    await warning('/fresh', 'Use /new');
    assert.equal((await frames('chat/send')).length, 0);
  });

  await test('recipients and steering', async () => {
    for (const [name, target] of [['agent', 'architect'], ['team', 'feature-dev']]) {
      const original = await page.$eval('.partner-tab.active', el => el.dataset.sessionId);
      await command(`/${name} ${target} Relay to ${target}`, true);
      const message = (await frames('chat/send')).at(-1); assert.equal(message[name], target); assert.equal(message.text, `Relay to ${target}`); assert.equal(message.sessionId, original);
      await shown(id('relay-result'), ''); assert.equal(await page.$eval('.partner-tab.active', el => el.dataset.sessionId), original);
      await command(`/${name} ${target}`, true); await visible(`${id(`partner-tab-${name}:${target}`)}.active`);
      if (name === 'team') await warning('/goal Not in this tab', 'goal');
      else {
        await command('/goal Review this change', true);
        await visible(id('goal-text'));
        assert.equal(await page.$eval(id('goal-text'), el => el.value), 'Review this change');
        await click(id('goal-cancel'));
      }
      await command(`/${name} ${target} Local reply`, true); const own = (await frames('chat/send')).at(-1);
      assert.equal(own[name], undefined); assert.equal(own.text, 'Local reply'); assert.notEqual(own.sessionId, original);
      await click(`${id('partner-tab-agent:pomp')} [role="tab"]`); await visible(`${id('partner-tab-agent:pomp')}.active`);
    }
    await command('/steer Begin running', true); assert.equal((await frames('chat/send')).at(-1).text, 'Begin running');
    await visible(id('stop')); await command('/stear Change direction', true);
    await shown('.transcript .msg.user', 'Change direction'); assert.equal((await frames('chat/steer')).at(-1).text, 'Change direction');
  }, 'speed=1');

  await test('guarded delivery, busy reports and chosen steering recipient', async () => {
    // Stall the mock bridge's acknowledgement. This interval occurs between chat/send and turnStarted in VS.
    await page.evaluate(() => {
      const bridge = window.chrome.webview, deliver = bridge.postMessage.bind(bridge);
      bridge.postMessage = frame => {
        if (frame.type === 'chat/send' && frame.payload.text === 'Await receipt') window.held = frame.payload;
        else deliver(frame);
      };
    });
    await command('Await receipt', true);
    await fill('Second message'); assert.equal(await page.$eval(id('send'), e => e.disabled), true);
    await command('/usage'); await shown('.transcript', 'Account usage');
    await command('/work'); await visible('#page-work:not([hidden])'); await click(id('tab-chat'));
    const held = await page.evaluate(() => window.held);
    await emit('chat/turnStarted', { promptId: 'running-fixture', clientMessageId: held.clientMessageId, text: held.text });
    await warning('/compact Keep details', 'Wait for the reply');
    await command('/goal Wait until idle', true); await visible(id('goal-cancel') + ':enabled'); assert.equal(await page.$eval(id('goal-start'), e => e.disabled), true);
    await click(id('goal-cancel')); await command('/btw Still running?', true); await shown('.btw-answer', 'second step'); await click(id('btw-close'));
    await click(id('send-target-chip')); await click(`${id('send-target-popover')} [role="option"][title="architect"]`);
    await command('/steer Deliver to architect', true); const sent = (await frames('chat/send')).at(-1);
    assert.equal(sent.agent, 'architect'); assert.equal(sent.text, 'Deliver to architect'); assert.equal((await frames('chat/steer')).length, 0);
  });

  await test('partner tab refusal is synchronous and never reposted', async () => {
    await page.evaluate(() => {
      const bridge = window.chrome.webview, deliver = bridge.postMessage.bind(bridge);
      window.tabPosts = 0;
      bridge.postMessage = frame => {
        if (frame.type === 'conversation/tab') { window.tabPosts++; throw new Error('fixture: tab transport unavailable'); }
        deliver(frame);
      };
    });
    await command('/agent architect', true); await visible('.transcript .notice.error');
    assert.equal(await draft(), '/agent architect');
    await command('/help'); await visible(id('slash-popup'));
    assert.equal(await page.evaluate(() => window.tabPosts), 1);
  });

  await test('package skill descriptions are searchable and usable', async () => {
    const descriptions = { 'case-review': 'test cases as cards', diagram: 'SVG files', 'page-design': 'screen layouts', 'vs-project': 'build settings' };
    await click('#tab-tools'); await click(id('tools-tab-skills')); await visible(id('skills-search'));
    await emit('commands/state', { commands: Object.keys(descriptions).map(name => ({ name: `skill:${name}`, source: 'skill' })) });
    await emit('skills/state', { skills: Object.keys(descriptions).map(name => ({ name, source: 'omp', description: '', invocable: true, enabled: true })), diagnostics: [] });
    const search = id('skills-search');
    for (const [name, query] of Object.entries(descriptions)) {
      await page.focus(search); await page.keyboard.down('Control'); await page.keyboard.press('A'); await page.keyboard.up('Control'); await page.keyboard.sendCharacter(query);
      await shown(id(`skill-row-${name}`), query);
      assert.equal(await page.$$eval('[data-kind="skill"]', rows => rows.length), 1);
    }
    await click(id('skill-manage-use-vs-project')); await visible(input);
    assert.equal((await draft()).trim(), '/skill:vs-project');
  });

  await test('request scope survives a conversation history preview', async () => {
    const original = await page.$eval('.partner-tab.active', el => el.dataset.sessionId);
    await command('/new');
    await page.waitForFunction(before => { const current = document.querySelector('.partner-tab.active')?.dataset.sessionId; return current && current !== before; }, {}, original);
    const project = { path: 'src/App.csproj', fullPath: 'C:\\workspace\\src\\App.csproj', kind: 'project' };
    await emit('composer/prefill', { requestFiles: [project], text: 'Review this project.', send: false });
    await visible(id('request-file'));
    assert.equal(await draft(), 'Review this project.');
    await click(`${id('send')}:enabled`);
    await shown(id('user-request-files'), 'Project');
    await click(id('session-quick'));
    await click(`.session-list li.current ${id('session-row-menu')}:enabled`);
    await click(id('session-preview'));
    await shown(id('history-request-files'), 'Project');
    await click(id('history-request-files-toggle'));
    await shown(`${id('history-request-files')} [data-attachment-menu]`, project.fullPath);
  });

  await test('guarded catalog and whole-file draft routing', async () => {
    await emit('commands/state', { commands: [{ name: 'pomp-plan', source: 'extension' }, { name: 'skill:demo', source: 'skill' }] });
    for (const cmd of ['/plan', '/pomp-plan']) await warning(cmd, 'Usage: /plan');
    await emit('skills/state', { skills: [{ name: 'demo', description: 'Demo', source: 'user', invocable: true, enabled: false }], diagnostics: [] });
    await warning('/skill:demo go', '/skill:demo is not available');
    await warning('/demo go', '/demo is not available'); await warning('/map go', '/map is not available');
    await emit('composer/prefill', { requestFiles: [{ path: 'sample.cs', fullPath: 'C:\\workspace\\sample.cs' }] });
    await visible(id('request-file'));
    for (const cmd of ['/context', '/steer /context', '/agent architect /context', '/btw What changed?', '/goal Verify files']) await warning(cmd, 'Clear the request scope');
    await command('/work'); await visible('#page-work:not([hidden])'); await click(id('tab-chat')); await visible(id('request-file'));
    assert.equal((await frames('chat/send')).length, 0);
    assert.equal(await page.$(id('request-files-clear')), null);
    await click(id('request-file-remove'));
    await emit('composer/prefill', { requestFiles: ['a.cs', 'b.cs'].map(path => ({ path, fullPath: `C:\\workspace\\${path}` })) });
    await click(id('request-files-clear'));
    await page.waitForSelector(id('request-files'), { hidden: true });
    await emit('commands/state', { commands: [{ name: 'plan', source: 'file' }, { name: 'pomp-plan', source: 'extension' }] });
    await warning('/agent architect /plan', 'recipient’s conversation tab'); assert.equal((await frames('chat/send')).length, 0);
    await command('/plan'); const plan = (await frames('chat/send')).at(-1);
    assert.equal(plan.text, '/plan', 'the user command does not require a POMP task');
    assert.equal(plan.expectedCommand, 'plan', 'a queued file command must not silently become inference if the catalog changes');
  });

  await test('refusals preserve text and cannot launch work', async () => {
    for (const name of ['new', 'sessions', 'model', 'thinking', 'effort', 'permissions', 'accounts', 'login', 'usage', 'work', 'agents', 'computer', 'help']) await warning(`/${name} unexpected task`, `/${name} takes no arguments`);
    for (const [command, reason] of [['/goal', 'Usage: /goal'], ['/rename', 'Usage: /rename'], ['/steer', 'Usage: /steer'], ['/stear', 'Usage: /steer'], ['/agent', 'Usage: /agent'], ['/team', 'Usage: /team'], ['/agent unknown', 'unknown'], ['/team absent', 'absent'], ['/computer', 'OtherProject'], ['/compact ' + 'a'.repeat(2001), '2,000'], ['/btw ' + 'b'.repeat(20001), '20,000']]) await warning(command, reason);
    await warning('/goal ' + 'g'.repeat(16001), '16,000');
    for (const type of ['session/new', 'chat/send', 'chat/steer', 'computer/set', 'btw/ask', 'workspace/goal']) assert.equal((await frames(type)).length, 0, type);
    assert.equal((await frames('session/history')).some(f => ['compact', 'rename'].includes(f.action)), false);
  }, 'computer=owned');
  assert.deepEqual(errors, []);
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
