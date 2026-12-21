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
  const openBasket = async () => {
    if (await page.$(`${id('context-chip')}[aria-expanded="false"]`)) await click(`${id('context-chip')}:enabled`);
    await visible(id('context-popover'));
  };
  const openScope = async () => {
    await openBasket();
    await visible(`${id('context-popover')} ${id('request-file')}`);
  };
  const expectNoScope = async () => {
    await openBasket();
    await visible(id('request-files'));
    await page.waitForSelector(id('request-file'), { hidden: true });
    await click(id('context-chip'));
  };
  const selectDraft = async () => { await page.focus(input); await page.keyboard.down('Control'); await page.keyboard.press('A'); await page.keyboard.up('Control'); };
  const fill = async text => { await selectDraft(); await page.keyboard.sendCharacter(text); };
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
    await openScope();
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
    await openScope();
    for (const cmd of ['/context', '/steer /context', '/agent architect /context', '/btw What changed?', '/goal Verify files']) await warning(cmd, 'Unavailable with request scope');
    await command('/work'); await visible('#page-work:not([hidden])'); await click(id('tab-chat')); await openScope();
    assert.equal((await frames('chat/send')).length, 0);
    assert.equal(await page.$(id('request-files-clear')), null);
    await click(id('request-file-remove'));
    await expectNoScope();
    await emit('composer/prefill', { requestFiles: ['a.cs', 'b.cs'].map(path => ({ path, fullPath: `C:\\workspace\\${path}` })) });
    await shown(`${id('context-chip')}.filled[aria-expanded="false"] .context-count-value`, '2');
    assert.equal(await page.$(id('request-files')), null, 'no separate work scope bar above the input');
    await openScope();
    await visible(`${id('request-files')} + [data-section-key="context-files"]`);
    await click(id('request-files-clear'));
    await expectNoScope();
    assert.equal(await page.$eval(id('context-chip'), el => el.textContent), '0');
    assert.equal(await page.$(`${id('context-chip')}.filled`), null);
    await emit('commands/state', { commands: [{ name: 'plan', source: 'file' }, { name: 'pomp-plan', source: 'extension' }] });
    await warning('/agent architect /plan', 'recipient’s conversation tab'); assert.equal((await frames('chat/send')).length, 0);
    await command('/plan'); const plan = (await frames('chat/send')).at(-1);
    assert.equal(plan.text, '/plan', 'the user command does not require a POMP task');
    assert.equal(plan.expectedCommand, 'plan', 'a queued file command must not silently become inference if the catalog changes');
  }, 'knowledge=empty');

  await test('refusals preserve text and cannot launch work', async () => {
    for (const name of ['new', 'sessions', 'model', 'thinking', 'effort', 'permissions', 'accounts', 'login', 'usage', 'work', 'agents', 'computer', 'help']) await warning(`/${name} unexpected task`, `/${name} takes no arguments`);
    for (const [command, reason] of [['/goal', 'Usage: /goal'], ['/rename', 'Usage: /rename'], ['/steer', 'Usage: /steer'], ['/stear', 'Usage: /steer'], ['/agent', 'Usage: /agent'], ['/team', 'Usage: /team'], ['/agent unknown', 'unknown'], ['/team absent', 'absent'], ['/computer', 'OtherProject'], ['/compact ' + 'a'.repeat(2001), '2,000'], ['/btw ' + 'b'.repeat(20001), '20,000']]) await warning(command, reason);
    await warning('/goal ' + 'g'.repeat(16001), '16,000');
    for (const type of ['session/new', 'chat/send', 'chat/steer', 'computer/set', 'btw/ask', 'workspace/goal']) assert.equal((await frames(type)).length, 0, type);
    assert.equal((await frames('session/history')).some(f => ['compact', 'rename'].includes(f.action)), false);
  }, 'computer=owned');
  const project = { path: 'Shop.csproj', fullPath: 'C:\\A\\Shop.csproj', kind: 'project' };
  const sharedFile = { path: 'shared/주문.cs', fullPath: 'C:\\Shared\\주문.cs', projectPath: 'C:\\A\\Shop.csproj' };
  const method = { ...sharedFile, kind: 'symbol', range: {
    label: 'Calculate(Order order)', startLine: 41, startColumn: 4, endLine: 68, endColumn: 0, fingerprint: 'a'.repeat(64),
    symbolId: 'b'.repeat(64), symbolKind: 'roslyn.Method', nameLine: 41, nameColumn: 16, nameLength: 9,
  } };
  const overload = { ...method, range: { label: 'Calculate(int count)', startLine: 68, startColumn: 0, endLine: 68, endColumn: 35 } };
  const linked = { ...method, projectPath: 'C:\\B\\Shop.csproj' };
  const selection = { ...sharedFile, kind: 'range', range: { label: 'count', startLine: 68, startColumn: 14, endLine: 68, endColumn: 19 } };
  const wire = ({ fullPath, ...file }) => ({ ...file, path: fullPath });
  const targets = async () => {
    await openScope();
    return page.$$eval(id('request-file'), els => els.map(el => el.getAttribute('aria-description')));
  };

  for (const [locale, placeholder, conflict] of [
    ['en', 'Message input', 'Unavailable with editor context'],
    ['ko-KR', '메시지 입력', '편집기 컨텍스트와 함께 사용 불가'],
  ]) {
    await test(`work targets: ${locale} empty scope and captured context command conflict`, async () => {
      await emit('composer/prefill', { requestFiles: [method] });
      await openScope();
      assert.equal(await draft(), '');
      assert.equal(await page.$eval(input, el => el.placeholder ?? el.dataset.placeholder), placeholder);
      await emit('composer/prefill', { text: 'Review', editorSnapshot: '<vs_context>\nCaptured\n</vs_context>' });
      await expectNoScope();
      await warning('/context', conflict);
      assert.equal((await frames('chat/send')).length, 0);
    }, `locale=${locale}`);
  }

  await test('work targets: exact identity, invalid batches, old hosts and context switching', async () => {
    await page.setViewport({ width: 345, height: 780 });
    try {
      const occurrence = { ...selection, range: { ...selection.range, startColumn: 27, endColumn: 32 } };
      const duplicate = { ...method, path: 'alias.cs', fullPath: 'c:/shared/주문.cs', projectPath: 'c:/a/shop.csproj' };
      const files = [method, linked, duplicate, overload, selection, occurrence, sharedFile];
      await emit('composer/prefill', { requestFiles: files, text: 'Review' });
      const labels = await targets();
      assert.equal(labels.length, 6);
      assert.match(labels[0], /Calculate\(Order order\).*lines 42–68/);
      assert.ok(labels[0].includes(method.projectPath) && labels[1].includes(linked.projectPath));
      const displayed = await page.$$eval(`${id('request-file')} .context-scope-item`, elements => elements.map(el => el.innerText.replace(/\s+/g, ' ').trim()));
      assert.match(displayed[0], /Calculate\(Order order\).*A[\\/]Shop\.csproj.*주문\.cs:42:5–68/u);
      assert.match(displayed[1], /Calculate\(Order order\).*B[\\/]Shop\.csproj.*주문\.cs:42:5–68/u);
      assert.equal(displayed[2].includes('Shop.csproj'), false, 'non-colliding symbol must not append project name');
      assert.notEqual(displayed[3], displayed[4], 'same-line uses must show different columns');
      assert.match(labels[2], /Calculate\(int count\).*line 69/);
      assert.match(labels[3], /69:15–69:19/); assert.match(labels[4], /69:28–69:32/);
      assert.match(labels[5], /Whole file/);
      assert.ok(await page.$eval(id('request-files'), el => el.scrollWidth <= el.clientWidth));
      await (await page.$$(id('request-file-remove')))[1].click();
      const remaining = [labels[0], ...labels.slice(2)];
      await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'workspace/countBasketTokens' && m.payload.requestFiles?.length === 5));
      const estimate = (await frames('workspace/countBasketTokens')).at(-1);
      assert.equal(estimate.includeEditorContext, false);
      assert.deepEqual(estimate.requestFiles, [method, overload, selection, occurrence, sharedFile].map(wire));
      await emit('composer/prefill', { requestFiles: [sharedFile, { ...selection, range: { ...selection.range, endColumn: 14 } }], send: true, text: 'Do not send' });
      await page.waitForFunction(() => document.querySelector('[data-testid="composer-notice"]').textContent === 'Invalid target or reference');
      assert.deepEqual(await targets(), remaining);
      assert.equal(await draft(), 'Review');
      await warning('/steer /context', 'Unavailable with request scope');
      await fill('Review');
      await emit('host/hello', { version: 'legacy', locale: 'en', includeEditorContextByDefault: true });
      await page.waitForFunction(() => document.querySelector('[data-testid="composer-notice"]').textContent.includes('Unsupported scope'));
      await page.keyboard.press('Enter');
      assert.deepEqual(await targets(), remaining);
      assert.equal(await draft(), 'Review');
      assert.equal((await frames('chat/send')).length, 0);
      await click(id('editor-context'));
      await expectNoScope();
      assert.equal(await page.$eval(id('editor-context'), el => el.getAttribute('aria-pressed')), 'true');
    } finally { await page.setViewport({ width: 850, height: 900 }); }
  });

  for (const policy of [{ readOnly: true }, { editorSnapshot: '<vs_context>\nCaptured\n</vs_context>' }]) {
    await test(`work targets: legacy host refuses an unscoped ${Object.keys(policy)[0]} send and its restored draft`, async () => {
      await emit('host/hello', { version: 'legacy', locale: 'en', includeEditorContextByDefault: true });
      await emit('composer/prefill', { ...policy, text: 'Protected request', send: true });
      await shown('.transcript .notice.warning', 'Unsupported scope');
      await page.waitForFunction(() => document.querySelector('[data-testid="composer-notice"]').textContent.includes('Unsupported scope'));
      assert.equal(await draft(), 'Protected request');
      assert.equal(await page.$eval(id('send'), el => el.disabled), true);
      await page.focus(input); await page.keyboard.press('Enter');
      assert.equal((await frames('chat/send')).length, 0);
      if (policy.editorSnapshot) {
        await click(id('editor-context'));
        await click(`${id('send')}:enabled`);
        const [sent] = await frames('chat/send');
        assert.deepEqual([sent.text, sent.editorSnapshot, sent.includeEditorContext], ['Protected request', undefined, false]);
      }
    });
  }

  await test('work targets: per-item strict mode survives duplicate additions and send', async () => {
    await emit('composer/prefill', { requestFiles: [project, { ...method, strict: true }] });
    await openScope();
    const modes = () => page.$$eval('[data-testid="request-file"]', rows => rows.map(row => {
      const toggle = row.querySelector('[data-testid="request-file-strict"]');
      const remove = row.querySelector('[data-testid="request-file-remove"]');
      return [toggle.innerText, toggle.getAttribute('aria-pressed'), toggle.getBoundingClientRect().right <= remove.getBoundingClientRect().left];
    }));
    const normal = ['Default', 'false', true], strict = ['Strict', 'true', true];
    assert.deepEqual(await modes(), [normal, strict]);
    const toggles = await page.$$(id('request-file-strict'));
    await toggles[0].click();
    assert.deepEqual(await modes(), [strict, strict]);
    await toggles[1].click();
    assert.deepEqual(await modes(), [strict, normal]);

    await emit('composer/prefill', { requestFiles: [project], appendRequestFiles: true, text: 'Review scope' });
    await page.waitForFunction(() => document.querySelector('[data-testid="composer-input"]').value === 'Review scope');
    assert.deepEqual(await modes(), [strict, normal]);
    const labels = await targets();
    assert.match(labels[0], /\[Strict\]/);
    assert.doesNotMatch(labels[1], /\[Strict\]/);
    assert.equal(await page.$eval('.context-scope-item', el => el.innerText), project.path);
    await click(`${id('send')}:enabled`);
    const [sent] = await frames('chat/send');
    assert.deepEqual(sent.requestFiles, [wire({ ...project, strict: true }), wire(method)]);
    await click(id('user-request-files-toggle'));
    await shown(id('user-request-files'), '[Strict]');
  });

  await test('work targets: appendRequestFiles accumulates deduplicated targets without replacing', async () => {
    await emit('composer/prefill', { requestFiles: [project], appendRequestFiles: true });
    await shown(`${id('context-chip')}.filled[aria-expanded="false"] .context-count-value`, '1');
    assert.equal(await page.$(id('request-files')), null, 'no separate work scope bar above the input');
    let scope = await targets();
    assert.equal(await page.$eval('[data-section-key="context-scope"]', el => el.querySelectorAll('[data-testid="request-file"]').length), 1);
    assert.equal(scope.length, 1);
    assert.ok(scope[0].includes(project.fullPath));
    assert.equal(await page.$eval(id('editor-context'), el => el.getAttribute('aria-pressed')), 'false');

    await emit('composer/prefill', { requestFiles: [project, method], appendRequestFiles: true });
    await page.waitForFunction(() => document.querySelectorAll('[data-section-key="context-scope"] [data-testid="request-file"]').length === 2);
    scope = await targets();
    assert.equal(scope.length, 2);
    assert.ok(scope[0].includes(project.fullPath));
    assert.ok(scope[1].includes(method.range.label));
    await shown(`${id('context-chip')} .context-count-value`, '2');

    await emit('composer/prefill', { requestFiles: [overload] });
    await page.waitForFunction(label => {
      const rows = [...document.querySelectorAll('[data-section-key="context-scope"] [data-testid="request-file"]')];
      return rows.length === 1 && rows[0].getAttribute('aria-description')?.includes(label);
    }, {}, overload.range.label);
    scope = await targets();
    assert.equal(scope.length, 1);
    assert.ok(scope[0].includes(overload.range.label));
    await shown(`${id('context-chip')} .context-count-value`, '1');
    assert.equal((await frames('chat/send')).length, 0);
  }, 'knowledge=empty');

  await test('work targets: Open Folder and a physical folder at the same path remain distinct', async () => {
    const root = { kind: 'solution', path: 'C:\\Repo\\', fullPath: 'C:\\Repo\\' };
    const physical = { kind: 'folder', path: 'C:\\Repo', fullPath: 'C:\\Repo' };
    await emit('composer/prefill', { requestFiles: [root, physical], text: 'Review' });
    const labels = await targets();
    assert.match(labels[0], /Workspace/); assert.match(labels[1], /Folder/);
    await click(`${id('send')}:enabled`);
    assert.deepEqual((await frames('chat/send')).at(-1).requestFiles, [root, physical].map(wire));
  });

  await test('work targets: Korean scoped history retains overloads and the physical project path', async () => {
    // The quick preview only shows the first six messages, so use a fresh conversation.
    const original = await page.$eval('.partner-tab.active', el => el.dataset.sessionId);
    await command('/new');
    await page.waitForFunction(before => { const current = document.querySelector('.partner-tab.active')?.dataset.sessionId; return current && current !== before; }, {}, original);
    await emit('composer/prefill', { requestFiles: [{ ...method, strict: true }, overload], text: '검토' });
    await openScope();
    await shown(id('request-files'), '요청 범위');
    await shown(id('request-file-strict'), '엄격');
    await shown(id('request-file-strict'), '기본');
    await shown(id('request-file'), '42–68');
    assert.equal(await page.$eval(id('request-file'), el => el.innerText.includes('Shop.csproj')), false, 'non-colliding row must not append project name');
    assert.equal(await page.$eval(`${id('request-file')} .context-scope-kind`, el => el.getAttribute('title')), '심벌');
    await click(`${id('send')}:enabled`);
    await shown(id('user-request-files'), '심벌');
    await click(id('session-quick')); await click(`.session-list li.current ${id('session-row-menu')}:enabled`);
    await click(id('session-preview')); await click(id('history-request-files-toggle'));
    await shown(id('history-request-files'), method.range.label);
    await shown(id('history-request-files'), overload.range.label);
    await shown(id('history-request-files'), method.projectPath);
    await shown(id('history-request-files'), '[엄격]');
  }, 'locale=ko-KR');
  await test('work targets: an explicit write preset supersedes review without discarding the draft', async () => {
    await emit('composer/prefill', { requestFiles: [method], text: 'Review', readOnly: true });
    await openScope();
    await emit('composer/prefill', { requestFiles: [linked], text: '테스트 작성', readOnly: false });
    await page.waitForFunction(() => document.querySelector('[data-testid="composer-input"]').value.endsWith('테스트 작성'));
    assert.equal((await frames('chat/send')).length, 0);
    await click(`${id('send')}:enabled`);
    const [sent] = await frames('chat/send');
    assert.deepEqual([sent.text, sent.requestFiles, sent.readOnly], ['Review\n\n테스트 작성', [wire(linked)], undefined]);
  });

  await test('work targets: ordinary edits, scope and recipient changes keep review read-only', async () => {
    await emit('composer/prefill', { requestFiles: [method], text: 'Review', readOnly: true });
    await openScope();
    await page.focus(input); await page.keyboard.press('End'); await page.keyboard.type(' carefully');
    await click(id('editor-context'));
    await expectNoScope();
    await emit('composer/prefill', { requestFiles: [overload] });
    await openScope();
    await emit('composer/prefill', { target: { kind: 'agent', id: 'tester' } });
    await visible(`${id('send-target-chip')}.highlighted`);
    await click(`${id('send')}:enabled`);
    const [sent] = await frames('chat/send');
    assert.deepEqual([sent.text, sent.requestFiles, sent.agent, sent.readOnly],
      ['Review carefully', [wire(overload)], 'tester', true]);
  });

  for (const policy of [{}, { readOnly: null }]) {
    await test(`work targets: appended question clears review when policy is ${policy.readOnly}`, async () => {
      await emit('composer/prefill', { requestFiles: [method], text: 'Review', readOnly: true });
      await openScope();
      await emit('composer/prefill', { requestFiles: [overload], text: 'Also check errors', ...policy });
      await page.waitForFunction(() => document.querySelector('[data-testid="composer-input"]').value.endsWith('Also check errors'));
      await click(`${id('send')}:enabled`);
      const [sent] = await frames('chat/send');
      assert.deepEqual([sent.text, sent.requestFiles, sent.readOnly], ['Review\n\nAlso check errors', [wire(overload)], undefined]);
    });
  }

  await test('work targets: basket recounts when only the review policy changes', async () => {
    await emit('composer/prefill', { text: 'Review', readOnly: true });
    await page.waitForFunction(() => document.querySelector('[data-testid="composer-input"]').value === 'Review');
    await click(id('context-chip'));
    await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'workspace/countDraftTokens' && m.payload.readOnly === true));
    await emit('composer/prefill', { text: '', readOnly: false });
    await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'workspace/countDraftTokens' && !('readOnly' in m.payload)));
    await page.keyboard.press('Escape');
    await click(`${id('send')}:enabled`);
    const [sent] = await frames('chat/send');
    assert.deepEqual([sent.text, sent.readOnly], ['Review', undefined]);
  });

  await test('work targets: clearing review text normally or at IME commit keeps only the scope', async () => {
    const ime = await page.createCDPSession();
    for (const compose of [false, true]) {
      await emit('composer/prefill', { requestFiles: [linked], text: '설명', readOnly: true });
      await openScope(); await selectDraft();
      if (compose) {
        await ime.send('Input.imeSetComposition', { text: 'ㅎ', selectionStart: 1, selectionEnd: 1 });
        await ime.send('Input.imeSetComposition', { text: '', selectionStart: 0, selectionEnd: 0 });
      } else await page.keyboard.press('Backspace');
      assert.equal(await draft(), '');
      await page.keyboard.sendCharacter('고쳐 줘');
      await click(`${id('send')}:enabled`);
      const sent = (await frames('chat/send')).at(-1);
      assert.deepEqual([sent.text, sent.requestFiles, sent.readOnly], ['고쳐 줘', [wire(linked)], undefined]);
      await expectNoScope();
    }
    await ime.detach();
  });

  await test('work targets: confirmed questions are isolated and mixed references wait for the IME', async () => {
    const attachment = { path: 'Tests.cs', fullPath: 'C:\\repo\\Tests.cs' };
    const first = { path: 'src/주문.cs', startLine: 3, endLine: 4, text: '계산("𐐷");\r\nreturn 1;' };
    const second = { ...first, text: '계산("𐐷");\nreturn 2;' };
    await emit('composer/prefill', { requestFiles: [method, linked], target: { kind: 'agent', id: 'architect' }, send: true, text: 'Draft:', readOnly: true });
    await visible(`${id('send-target-chip')}.highlighted`);
    await emit('composer/prefill', { files: [attachment], codeReferences: [first, { ...second, text: 'x'.repeat(100001) }] });
    await page.waitForFunction(() => document.querySelector('[data-testid="composer-notice"]').textContent === 'Invalid target or reference');
    assert.equal(await draft(), 'Draft:');
    assert.equal(await page.$eval(`${id('context-chip')} .context-count-value`, el => +el.textContent), 2);
    await emit('composer/prefill', { files: [{ path: sharedFile.path, fullPath: sharedFile.fullPath }] });
    await page.waitForFunction(() => document.querySelector('[data-testid="context-chip"] .context-count-value').textContent === '3');
    await openScope();
    const cdp = await page.createCDPSession();
    await page.focus(input); await page.keyboard.press('End');
    await cdp.send('Input.imeSetComposition', { text: 'ㅎ', selectionStart: 1, selectionEnd: 1 });
    await visible(`${id('request-file-remove')}:disabled`);
    await visible(`${id('request-file-strict')}:disabled`);
    await visible(`${id('request-files-clear')}:disabled`);
    await emit('composer/prefill', { requestFiles: [overload], text: 'Only this overload', send: true });
    await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/send'));
    const [question] = await frames('chat/send');
    assert.deepEqual([question.text, question.requestFiles, question.attachments, question.agent, question.includeEditorContext, question.readOnly],
      ['Only this overload', [wire(overload)], undefined, undefined, false, undefined]);
    await emit('composer/prefill', { files: [attachment], codeReferences: [first, second], send: true, text: 'Do not auto-send' });
    await cdp.send('Input.imeSetComposition', { text: '한', selectionStart: 1, selectionEnd: 1 });
    assert.equal(await draft(), 'Draft:한');
    await cdp.send('Input.insertText', { text: '한' }); await cdp.detach();
    await page.waitForFunction(() => document.querySelectorAll('.composer-reference-highlight').length === 2);
    assert.equal((await frames('chat/send')).length, 1);
    await click(`${id('send')}:enabled`);
    const message = (await frames('chat/send')).at(-1);
    assert.equal(message.agent, 'architect');
    assert.equal(message.readOnly, true);
    assert.deepEqual(message.requestFiles, [wire(method), wire(linked)]);
    assert.deepEqual(message.attachments, [{ path: sharedFile.fullPath }, { path: attachment.fullPath }]);
    assert.match(message.text, /^Draft:한<pomp_code_reference>/);
    assert.deepEqual([...message.text.matchAll(/<pomp_code_reference>([^<]*)<\/pomp_code_reference>/gu)].map(m => JSON.parse(m[1])), [first, second]);
  }, 'knowledge=empty');

  await test('work targets: cancel a recipient choice and restore the original tab draft', async () => {
    await emit('composer/prefill', { requestFiles: [method], text: 'Keep this', target: { kind: 'team', id: 'feature-dev' } });
    await visible(`${id('send-target-chip')}.highlighted`);
    const original = await targets();
    const choose = { requestFiles: [linked], pickTarget: true, send: true };
    await emit('composer/prefill', choose);
    await visible(id('send-target-popover')); await page.keyboard.press('Escape');
    await page.waitForSelector(id('send-target-popover'), { hidden: true });
    assert.deepEqual(await targets(), original); assert.equal(await draft(), 'Keep this');
    await emit('composer/prefill', choose);
    await click(`${id('send-target-popover')} [role="option"][title="tester"]`);
    await openScope();
    await page.waitForFunction(path => document.querySelector('[data-testid="request-file"]')?.getAttribute('aria-description')?.includes(path), {}, linked.projectPath);
    assert.equal((await frames('chat/send')).length, 0);
    await command('/agent architect', true);
    await visible(`${id('partner-tab-agent:architect')}.active`);
    await expectNoScope();
    await click(`${id('partner-tab-agent:pomp')} [role="tab"]`); await visible(`${id('partner-tab-agent:pomp')}.active`);
    await visible(`${id('send-target-chip')}.highlighted`);
    await command('Deliver to tester');
    const request = (await frames('chat/send')).at(-1);
    assert.equal(request.agent, 'tester');
    assert.deepEqual(request.requestFiles, [wire(linked)]);
  });
  await test('work targets: history distinguishes identical text, and rewind restores the exact scope', async () => {
    const strictOverload = { ...overload, strict: true };
    for (const target of [method, linked, strictOverload]) {
      await emit('composer/prefill', { requestFiles: [target], text: 'Same question' });
      await openScope(); await click(`${id('send')}:enabled`);
      await expectNoScope();
    }
    await openBasket();
    await page.focus(input);
    for (const [key, expected] of [['ArrowUp', overload.range.label], ['ArrowUp', linked.projectPath], ['ArrowUp', method.projectPath], ['ArrowDown', linked.projectPath]]) {
      await page.keyboard.press(key);
      await page.waitForFunction(expected => document.querySelector('[data-testid="request-file"]')?.getAttribute('aria-description')?.includes(expected), {}, expected);
      assert.equal(await page.$eval(id('request-file-strict'), el => el.getAttribute('aria-pressed')), String(expected === overload.range.label));
    }
    await page.keyboard.press('ArrowDown'); await page.keyboard.press('ArrowDown');
    await expectNoScope();
    await page.waitForFunction(() => document.querySelectorAll('.msg.user [data-testid="bubble-rewind"]:enabled').length >= 3 && !document.querySelector('[data-testid="stop"]'));
    await (await page.$$(`.msg.user ${id('bubble-rewind')}`)).at(-1).click();
    assert.ok((await targets())[0].includes(overload.range.label));
    assert.equal(await draft(), 'Same question');
    await click(`${id('send')}:enabled`);
    assert.deepEqual((await frames('chat/send')).at(-1).requestFiles, [wire(strictOverload)]);
  }, 'speed=30');

  await test('work targets: removing a rewound range does not turn active editor context back on', async () => {
    await emit('composer/prefill', { requestFiles: [selection], text: 'Rewind me' });
    await openScope(); await click(`${id('send')}:enabled`);
    await expectNoScope();
    await click(id('editor-context'));
    await visible(`${id('editor-context')}[aria-pressed=true]`);
    await page.waitForFunction(() => !document.querySelector('[data-testid="stop"]') &&
      [...document.querySelectorAll('.msg.user [data-testid="bubble-rewind"]')].at(-1)?.disabled === false);
    await (await page.$$(`.msg.user ${id('bubble-rewind')}`)).at(-1).click();
    await openScope();
    assert.equal(await draft(), 'Rewind me');
    await click(id('request-file-remove'));
    await expectNoScope();
    assert.equal(await page.$eval(id('editor-context'), el => el.getAttribute('aria-pressed')), 'false');
    await click(`${id('send')}:enabled`);
    assert.equal((await frames('chat/send')).at(-1).includeEditorContext, false);
  }, 'speed=30');

  await test('work targets: queue edits, steering and scoped rejection recovery', async () => {
    await command('Start a turn');
    await visible(id('stop'));
    await emit('composer/prefill', { requestFiles: [{ ...method, strict: true }, selection], text: 'Queue scope' });
    await openScope(); await click(`${id('send')}:enabled`);
    await click(id('queue-toggle'));
    await click('[data-testid^="queue-edit-"]');
    await click(id('queue-editor-request-files-toggle'));
    await shown(id('queue-editor-request-files'), method.range.label);
    await shown(id('queue-editor-request-files'), '[Strict]');
    await page.focus(id('queue-edit-input')); await page.keyboard.press('Home'); await page.keyboard.type('/');
    assert.equal(await page.$eval(id('queue-edit-save'), el => el.disabled), true);
    await page.keyboard.press('Backspace'); await page.keyboard.press('End'); await page.keyboard.type(' edited');
    await click(`${id('queue-edit-save')}:enabled`); await page.waitForSelector(id('queue-editor'), { hidden: true });
    await click('[data-testid^="queue-steer-"]:enabled');
    await shown('.msg.user', 'Queue scope edited');
    await click(id('user-request-files-toggle'));
    await shown(id('user-request-files'), method.range.label);
    await shown(id('user-request-files'), 'count');
    await shown(id('user-request-files'), '[Strict]');
    await page.evaluate(() => {
      const bridge = window.chrome.webview, deliver = bridge.postMessage.bind(bridge);
      bridge.postMessage = frame => {
        if (frame.type === 'chat/steer') window.rejected = frame.payload;
        else deliver(frame);
      };
    });
    const strictOverload = { ...overload, strict: true };
    await emit('composer/prefill', { requestFiles: [strictOverload], text: '/steer Pending revision' });
    await openScope(); await click(`${id('send')}:enabled`);
    const pending = await page.evaluate(() => window.rejected);
    assert.deepEqual(pending.requestFiles, [wire(strictOverload)]);
    await emit('composer/prefill', { requestFiles: [method], text: 'New draft' });
    await openScope();
    await emit('error', { code: 'queue_rejected', clientMessageId: pending.clientMessageId, message: 'Range moved' });
    if (await page.$(`${id('queue-toggle')}[aria-expanded="false"]`)) await click(id('queue-toggle'));
    await visible(`${id('queue-recover')}:disabled`);
    await shown(id('queue-awaiting'), 'Pending revision');
    assert.equal(await draft(), 'New draft');
    const scope = await targets();
    assert.equal(scope.length, 1);
    assert.ok(scope[0].includes(method.range.label));
    await click(`${id('send')}:enabled`);
    const posted = (await frames('chat/send')).at(-1);
    assert.deepEqual([posted.text, posted.requestFiles], ['New draft', [wire(method)]]);
    await click(`${id('queue-recover')}:enabled`);
    assert.ok((await targets())[0].includes(overload.range.label));
    assert.equal(await draft(), 'Pending revision');
    await visible(`${id('request-file-strict')}[aria-pressed="true"]`);
  }, 'speed=0.2');

  await test('work targets: a late validation refusal is consumed once by its own tab', async () => {
    await command('/agent architect', true);
    const tab = name => id(`partner-tab-agent:${name}`);
    const activate = async name => {
      await click(`${tab(name)} [role="tab"]`);
      await visible(`${tab(name)}.active`); await visible(`${input}:enabled`);
    };
    await visible(`${tab('architect')}.active`); await activate('pomp');
    await page.evaluate(() => {
      const bridge = window.chrome.webview, post = bridge.postMessage.bind(bridge);
      window.pending = [];
      bridge.postMessage = frame => frame.type === 'chat/send' ? window.pending.push(frame.payload) : post(frame);
    });
    await emit('composer/prefill', { requestFiles: [linked], text: 'Review the linked method', readOnly: true, target: { kind: 'agent', id: 'tester' } });
    await openScope(); await click(`${id('send')}:enabled`);
    const refusal = async index => {
      const sent = await page.evaluate(i => window.pending[i], index);
      assert.deepEqual([sent.agent, sent.readOnly, sent.requestFiles], ['tester', true, [wire(linked)]]);
      return { code: 'queue_rejected', clientMessageId: sent.clientMessageId, message: 'Target no longer available', retryable: false };
    };
    const first = await refusal(0);
    await activate('architect');
    await fill('Unrelated draft');
    await emit('error', first);
    await activate('pomp');
    await openScope();
    assert.equal(await draft(), 'Review the linked method');
    await click(`${id('send')}:enabled`);
    const second = await refusal(1);
    await activate('architect');
    assert.equal(await draft(), 'Unrelated draft');
    await expectNoScope();
    assert.equal(await page.$(id('queue-awaiting')), null);
    await activate('pomp');
    await emit('chat/replayBegin', { truncated: false });
    await emit('error', first); await emit('error', second); await emit('error', second);
    await emit('chat/replayEnd', {});
    await openScope();
    assert.equal(await draft(), 'Review the linked method');
    assert.equal(await page.$(id('queue-toggle')), null);
    assert.equal(await page.evaluate(() => window.pending.length), 2);
    await click(id('request-file-remove'));
    await click(`${id('send')}:enabled`);
    const unscoped = await page.evaluate(() => window.pending[2]);
    assert.deepEqual([unscoped.agent, unscoped.requestFiles, unscoped.readOnly], ['tester', undefined, true]);
  });

  await test('work targets: queued and replayed banner retries require the original editor entry', async () => {
    const sessionId = await page.$eval('.partner-tab.active', el => el.dataset.sessionId);
    await page.evaluate(() => {
      const bridge = window.chrome.webview, post = bridge.postMessage.bind(bridge);
      window.requests = [];
      bridge.postMessage = frame => ['chat/send', 'chat/steer', 'chat/messageAction'].includes(frame.type) ? window.requests.push(frame) : post(frame);
    });
    const request = async index => (await page.waitForFunction(i => window.requests[i], {}, index)).jsonValue();
    await emit('chat/turnStarted', { promptId: 'busy', text: 'Running' });
    await visible(id('stop'));
    await emit('composer/prefill', { requestFiles: [selection], text: '/steer Review only', readOnly: true });
    await openScope(); await click(`${id('send')}:enabled`);
    const readOnly = await request(0);
    assert.deepEqual([readOnly.type, readOnly.payload.text, readOnly.payload.readOnly, readOnly.payload.requestFiles],
      ['chat/send', 'Review only', true, [wire(selection)]]);
    await emit('chat/queued', { clientMessageId: readOnly.payload.clientMessageId, itemId: 'review' });
    await page.waitForSelector(id('queue-toggle'), { hidden: true });
    const editorSnapshot = '<vs_context>\nactive_path: (untitled)\ncaret: line 2, column 1\nCaptured editor excerpt\n</vs_context>';
    await emit('composer/prefill', { text: 'Explain here', readOnly: true, editorSnapshot, send: true });
    const queued = await request(1);
    assert.deepEqual([queued.type, queued.payload.editorSnapshot], ['chat/send', editorSnapshot]);
    await emit('chat/queued', { clientMessageId: queued.payload.clientMessageId, itemId: 'q' });
    await emit('chat/turnEnd', { promptId: 'busy', status: 'completed' });
    const fail = async (promptId, context) => {
      await emit('chat/turnStarted', { promptId, clientMessageId: `queue-${promptId}`, text: 'Explain here', readOnly: true, ...context });
      await emit('chat/turnEnd', { promptId, status: 'error', error: { code: 'provider_error', message: 'Provider unavailable', retryable: true } });
    };
    const retry = async (promptId, index) => {
      const entryId = `entry-${promptId}`;
      await emit('chat/messageTarget', { sessionId, role: 'user', bubbleId: promptId, entryId, retryEntryId: entryId, canRetry: true });
      await visible(`.msg.user ${id('bubble-retry')}:enabled`);
      await click(`${id('retry')}:enabled`);
      const frame = await request(index);
      assert.equal(frame.type, 'chat/messageAction');
      assert.deepEqual(frame.payload, { requestId: frame.payload.requestId, action: 'retry', sessionId, role: 'user', bubbleId: promptId, entryId });
      await emit('chat/messageActionResult', { requestId: frame.payload.requestId, ok: true });
    };
    await fail('queued', { hasEditorContext: true });
    await click(`${id('retry')}:enabled`);
    await shown('.notice.warning', 'Invalid target or reference');
    assert.equal(await page.evaluate(() => window.requests.length), 2);
    await retry('queued', 2);
    await emit('chat/replayBegin', { truncated: false });
    await fail('restored', { editorContext: { path: 'Original.cs', caretLine: 2 } });
    await emit('chat/replayEnd', {});
    await retry('restored', 3);
    assert.equal(await page.evaluate(() => JSON.stringify(localStorage).includes('Captured editor excerpt')), false);
  });

  await test('work targets: retry preserves strict and default modes', async () => {
    const requestFiles = [wire({ ...method, strict: true }), wire(selection)];
    await emit('chat/turnStarted', { promptId: 'scoped', text: 'Review scope', requestFiles });
    await emit('chat/turnEnd', { promptId: 'scoped', status: 'error', error: { code: 'provider_error', message: 'Provider unavailable', retryable: true } });
    await click(`${id('retry')}:enabled`);
    const [retried] = await frames('chat/send');
    assert.deepEqual(retried.requestFiles, requestFiles);
  });
  assert.deepEqual(errors, []);
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
