// Verifies:
// 1. All 4 bubble footer actions (copy / rewind / retry / fork) appear on both user and assistant bubbles in exact order,
//    and clicking rewind on an assistant reply rewinds to before that turn and puts the prompt back in the composer.
// 2. Agent role editor separates live Accounts presets from a searchable model list for connected providers.
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const webui = path.join(root, 'src/Pomp.WebUI');
const require = createRequire(path.join(root, '.agents/webui/tools/package.json'));
const puppeteer = require('puppeteer-core');
const { createServer } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-bubble-and-role-model-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });

let browser;
try {
  await server.listen();
  browser = await puppeteer.launch({
    executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
    headless: true,
    userDataDir: path.join(temp, 'edge'),
    args: ['--no-first-run'],
  });
  const page = await browser.newPage();
  await page.setViewport({ width: 650, height: 900 });
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  const id = name => `[data-testid="${name}"]`;
  const click = async name => { const el = await page.waitForSelector(id(name), { visible: true }); await el.click(); };

  await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=ko&autosend=0&wordCompletion=0&speed=50`);
  await page.waitForSelector(`${id('composer-input')}:enabled`);
  await page.waitForSelector('.partner-tab.active');

  // ---- Part 1: 4 bubble footer buttons on user & assistant bubbles + rewind behavior + thinking auto-expand option ----
  const input = id('composer-input');
  await page.focus(input);
  await page.keyboard.sendCharacter('첫 번째 질문');
  await page.waitForSelector(`${id('send')}:enabled`);
  await click('send');
  await page.waitForFunction(() => document.querySelectorAll('.msg.user').length === 1 && document.querySelectorAll('.msg.assistant [data-testid="bubble-fork"]:enabled').length >= 1 && !document.querySelector('[data-testid="stop"]'));
  const firstTurnAssistants = (await page.$$('.msg.assistant')).length;

  // Thinking block has no inline auto-expand button, and starts collapsed when option is off.
  assert.equal(await page.$(id('thinking-auto-expand')), null, 'inline thinking auto-expand button must be removed');
  const firstThinkingHeads = await page.$$('.thinking-head');
  assert.ok(firstThinkingHeads.length >= 1, 'mock chat turn should render thinking block');
  for (const head of firstThinkingHeads) {
    assert.equal(await head.evaluate(el => el.getAttribute('aria-expanded')), 'false');
  }

  // Enabling autoExpandThinking via host/hello must NOT force-expand already-rendered thinking blocks,
  // and must automatically expand only newly mounted thinking blocks!
  await page.evaluate(() => {
    window.pompMockHost.emit({
      type: 'host/hello',
      payload: { version: '0.3.0-mock', locale: 'ko-KR', includeEditorContextByDefault: true, composerPredictions: false, wordCompletion: false, autoExpandThinking: true },
    });
  });
  await new Promise(r => setTimeout(r, 80));
  for (const head of await page.$$('.thinking-head')) {
    assert.equal(await head.evaluate(el => el.getAttribute('aria-expanded')), 'false', 'existing thinking blocks must not be force-expanded');
  }

  await page.focus(input);
  await page.keyboard.sendCharacter('두 번째 질문');
  await page.waitForSelector(`${id('send')}:enabled`);
  await click('send');
  await page.waitForFunction(prev => document.querySelectorAll('.msg.user').length === 2 && document.querySelectorAll('.msg.assistant [data-testid="bubble-fork"]:enabled').length > prev && !document.querySelector('[data-testid="stop"]'), {}, firstTurnAssistants);

  // Turn 1's thinking stays collapsed; Turn 2's newly mounted thinking auto-expanded!
  assert.equal(await page.$(id('thinking-auto-expand')), null);
  const allThinkingExpanded = await page.$$eval('.thinking-head', els => els.map(el => el.getAttribute('aria-expanded')));
  assert.ok(allThinkingExpanded.length > firstThinkingHeads.length, 'second turn should add new thinking blocks');
  assert.equal(allThinkingExpanded[0], 'false', 'existing thinking block must stay collapsed');
  assert.equal(allThinkingExpanded.at(-1), 'true', 'new thinking block must auto-expand when option is enabled');

  for (const selector of ['.msg.user', '.msg.assistant']) {
    const groups = await page.$$eval(`${selector} .bubble-actions`, els =>
      els.map(group => [...group.querySelectorAll('button')].map(b => ({ testId: b.dataset.testid, text: b.textContent.trim(), title: b.title, disabled: b.disabled }))),
    );
    assert.ok(groups.length >= 2, `${selector} count`);
    for (const buttons of groups) {
      assert.deepEqual(buttons.map(b => b.testId), ['bubble-copy', 'bubble-rewind', 'bubble-retry', 'bubble-fork']);
      assert.deepEqual(buttons.map(b => b.text), ['', '', '', ''], 'all 4 bubble action buttons must be icon-only');
      assert.deepEqual(buttons.map(b => b.title), ['메시지 복사', '되돌리기', '다시 실행', '분기']);
      assert.equal(buttons[1].disabled, false, `${selector} rewind must be enabled`);
      assert.equal(buttons[2].disabled, false, `${selector} retry must be enabled`);
      assert.equal(buttons[3].disabled, false, `${selector} fork must be enabled`);
    }
  }

  // Verify the 4 icon buttons stay on the same row as the output-token metric and right-aligned, even in a narrow pane.
  for (const width of [650, 300]) {
    await page.setViewport({ width, height: 900 });
    const alignment = await page.evaluate(() => {
      const footers = [...document.querySelectorAll('.msg.assistant .bubble-footer')];
      const footer = footers.find(f => f.querySelector('.bubble-performance'));
      if (!footer) return null;
      const footerRect = footer.getBoundingClientRect();
      const actionsRect = footer.querySelector('.bubble-actions').getBoundingClientRect();
      const spans = [...footer.querySelectorAll('.bubble-performance > span')];
      const lastMetricRect = spans.at(-1).getBoundingClientRect();
      return {
        footerRight: footerRect.right,
        actionsRight: actionsRect.right,
        actionsTop: actionsRect.top,
        actionsBottom: actionsRect.bottom,
        metricTop: lastMetricRect.top,
        metricBottom: lastMetricRect.bottom,
      };
    });
    assert.ok(alignment, `assistant footer with performance metrics at ${width}px`);
    assert.ok(Math.abs(alignment.actionsRight - alignment.footerRight) <= 2, `actions must be right-aligned at ${width}px: ${JSON.stringify(alignment)}`);
    assert.ok(Math.abs(alignment.actionsBottom - alignment.metricBottom) <= 4, `actions must share the same row as output tokens at ${width}px: ${JSON.stringify(alignment)}`);
  }
  await page.setViewport({ width: 650, height: 900 });

  // Click 되돌리기 on the last assistant reply (from Turn 2) -> rewinds back before Turn 2 and puts Turn 2's prompt into composer without resending.
  const assistantRewinds = await page.$$('.msg.assistant [data-testid="bubble-rewind"]');
  await assistantRewinds.at(-1).click();
  await page.waitForFunction(() => document.querySelector('[data-testid="composer-input"]')?.value === '두 번째 질문');
  const rewoundUserTexts = await page.$$eval('.msg.user', els => els.map(el => el.textContent));
  assert.ok(rewoundUserTexts.some(text => text.includes('첫 번째 질문')), 'Turn 1 must remain after rewind');
  assert.ok(!rewoundUserTexts.some(text => text.includes('두 번째 질문')), 'Turn 2 must be removed from transcript after rewind');
  const rewindCmd = await page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'chat/messageAction').at(-1).payload);
  assert.equal(rewindCmd.action, 'rewind');
  assert.equal(rewindCmd.role, 'assistant');

  // ---- Part 2: Live presets and direct model selection ----
  // Configure 빠른 모델 (@smol) in Accounts tab first so we can verify live sync in Agent Edit!
  await click('tab-accounts');
  await page.waitForSelector(id('model-role-smol'), { visible: true });
  await click('model-role-smol');
  await page.waitForSelector(id('model-role-popover'), { visible: true });
  const pickedOption = await page.waitForSelector(`${id('model-role-popover')} [role="option"]:is([title*="/"],[aria-description*="/"])`, { visible: true });
  const pickedTitle = await pickedOption.evaluate(el => el.title || el.ariaDescription);
  const pickedName = await pickedOption.evaluate(el => el.querySelector('.picker-label')?.textContent?.trim());
  await pickedOption.click();
  await page.waitForSelector(`${id('model-role-smol')}.pinned`);

  // Open Agents > Roles > Edit built-in scout (which uses @smol)
  await click('tab-agents');
  await click('agents-tab-roles');
  await page.waitForSelector(id('role-edit-scout'), { visible: true });
  await click('role-edit-scout');
  await page.waitForSelector(id('role-editor'), { visible: true });

  assert.equal(await page.$(id('role-model-direct-picker')), null);
  const triggerText = await page.$eval(id('role-model-picker'), el => el.textContent);
  assert.ok(triggerText.includes('빠른 모델'), `trigger must show role name: ${triggerText}`);
  assert.ok(triggerText.includes('@smol'), `trigger must show @smol: ${triggerText}`);
  assert.ok(triggerText.includes(pickedName), `trigger must show Accounts-configured model (${pickedName}): ${triggerText}`);

  await click('role-model-picker');
  await page.waitForSelector(id('role-model-popover'), { visible: true });
  const presets = await page.$$eval(`${id('role-model-popover')} [role="option"]`, rows => rows.map(row => row.dataset.testid));
  assert.deepEqual(presets, ['same', 'smol', 'slow', 'task', 'plan', 'commit', 'vision', 'direct'].map(key => `role-model-${key}`));
  assert.equal(await page.$eval(id('role-model-direct'), el => el.textContent.trim()), '직접 선택');
  assert.ok(await page.$eval(id('role-model-direct'), el => {
    const rect = el.getBoundingClientRect();
    return document.elementFromPoint(rect.left + rect.width / 2, rect.top + rect.height / 2)?.closest('[role="option"]') === el;
  }), 'Direct selection should be visible without scrolling past the Save bar');
  const smolRowText = await page.$eval(`${id('role-model-popover')} ${id('role-model-smol')}`, el => el.textContent);
  assert.ok(smolRowText.includes(pickedName), `smol option must show configured model: ${smolRowText}`);

  await click('role-model-direct');
  assert.equal(await page.$eval(id('role-save-btn'), el => el.disabled), true, 'blank direct selection must not save as same-as-chat');
  await click('role-model-direct-picker');
  const directList = id('role-model-direct-popover');
  const pickedSelector = `${directList} [role="option"]:is([title="${pickedTitle}"],[aria-description="${pickedTitle}"])`;
  await page.waitForSelector(pickedSelector, { visible: true });
  assert.deepEqual(await page.$$eval(`${directList} .picker-group`, rows => rows.map(row => row.textContent.trim())), ['Anthropic', 'OpenAI']);
  await page.type(id('role-model-direct-popover-search'), pickedName);
  await page.click(pickedSelector);
  assert.ok((await page.$eval(id('role-model-direct-picker'), el => el.textContent)).includes(pickedName));
  assert.equal(await page.$eval(id('role-save-btn'), el => el.disabled), false);

  // Switch to @task (하위 작업 모델) and save the role override!
  await click('role-model-picker');
  await click('role-model-task');
  await page.waitForSelector(id('role-model-popover'), { hidden: true });
  assert.ok((await page.$eval(id('role-model-picker'), el => el.textContent)).includes('하위 작업 모델'));
  assert.equal(await page.$(id('role-model-direct-picker')), null);
  await click('role-save-btn');
  await page.waitForSelector(id('role-editor'), { hidden: true });

  const savedCmd = await page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'agents/command' && m.payload.action === 'saveRole').at(-1).payload);
  assert.equal(savedCmd.role.name, 'scout');
  assert.equal(savedCmd.role.model, '@task');

  // A stale catalog after logout must not expose that account, even if another method uses the same display name.
  await click('role-edit-implementer');
  await click('role-model-picker');
  await click('role-model-direct');
  await click('role-model-direct-picker');
  await page.waitForSelector(directList, { visible: true });
  // A changed account list makes the page ask for usage and models again. The mock would answer with its own accounts, so these answer instead.
  const showSetup = state => page.evaluate(state => {
    const bridge = window.chrome.webview;
    window.pompSetup ??= { post: bridge.postMessage };
    window.pompSetup.state = state;
    const answer = requestId => window.pompMockHost.emit({ type: 'setup/state', payload: { ...window.pompSetup.state, requestId } });
    bridge.postMessage = function (message) {
      if (message.type !== 'setup/command') return window.pompSetup.post.call(this, message);
      window.setTimeout(() => answer(message.payload.requestId), 0);
    };
    answer();
  }, state);
  const accounts = {
    login: { state: 'idle' },
    providers: [
      { id: 'openai-codex', name: 'OpenAI', authenticated: true, available: true },
      { id: 'openai', name: 'OpenAI', authenticated: false, available: true },
      { id: 'openai-codex-device', name: 'OpenAI', authenticated: false, available: true },
      { id: 'google', name: 'Google', kind: 'apiKey', authenticated: true, available: true },
      { id: 'antigravity-acp', name: 'Antigravity ACP', authenticated: false, available: true },
    ],
    keys: [{ provider: 'openrouter', envVar: 'OPENROUTER_API_KEY', savedUtc: '2026-01-01T00:00:00Z' }],
    apiKeyProviders: [{ id: 'openai' }, { id: 'openrouter' }],
    models: [
      { provider: 'openai-codex', id: 'luna' }, { provider: 'openai', id: 'luna' }, { provider: 'openai-codex-device', id: 'luna' },
      { provider: 'openrouter', id: 'vendor/Model-A' }, { provider: 'google', id: 'gemini' }, { provider: 'antigravity-acp', id: 'gemini-pro' },
    ],
  };
  await showSetup({ ...accounts,
    localServers: [{ id: 'local-qwen4', name: 'Qwen4 Local', address: 'http://127.0.0.1:8080/v1', api: 'openai-completions', hasKey: false, savedUtc: '2026-01-01T00:00:00Z' }],
    models: [...accounts.models, { provider: 'local-qwen4', id: 'qwen4-35b-a3b', name: 'qwen4-35b-a3b', thinkingLevels: ['off', 'low', 'high', 'xhigh'] }],
  });
  await page.waitForSelector(`${directList} [role="option"][title="local-qwen4/qwen4-35b-a3b"]`, { visible: true });
  const options = await page.$$eval(`${directList} [role="option"]`, rows => rows.map(row => row.title || row.ariaDescription).sort());
  assert.deepEqual(options, ['google/gemini', 'local-qwen4/qwen4-35b-a3b', 'openai-codex/luna', 'openrouter/vendor/Model-A']);
  const groups = await page.$$eval(`${directList} .picker-group`, rows => rows.map(row => row.textContent.trim()));
  assert.ok(groups.includes('Qwen4 Local'), `local server group must appear in RoleModelPicker: ${JSON.stringify(groups)}`);
  // Selecting a local reasoning model narrows thinking levels to its supported efforts and resets incompatible medium -> auto.
  await page.type(id('role-model-direct-popover-search'), 'qwen4');
  await page.keyboard.press('Enter');
  assert.deepEqual(await page.$$eval('#role-thinking-select option', opts => opts.map(o => o.value)), ['auto', 'off', 'low', 'high', 'xhigh']);
  assert.equal(await page.$eval('#role-thinking-select', el => el.value), 'auto');
  // An ACP model whose efforts the host has not read yet offers them all; once they are known, only those.
  const acpLevels = async thinkingLevels => {
    await showSetup({ ...accounts, providers: accounts.providers.map(item => item.id === 'antigravity-acp' ? { ...item, authenticated: true } : item),
      models: [...accounts.models.filter(item => item.provider !== 'antigravity-acp'), { provider: 'antigravity-acp', id: 'gemini-pro', name: 'Gemini Pro', ...(thinkingLevels && { thinkingLevels }) }] });
  };
  await acpLevels();
  await click('role-model-direct-picker');
  await page.waitForSelector(`${directList} [role="option"][title="antigravity-acp/gemini-pro"]`, { visible: true });
  await page.type(id('role-model-direct-popover-search'), 'gemini pro');
  await page.keyboard.press('Enter');
  await page.select('#role-thinking-select', 'xhigh');
  assert.equal(await page.$eval(id('role-save-btn'), el => el.disabled), false, 'an effort of an ACP model that is not read yet must not block saving');
  await acpLevels(['low', 'high']);
  await page.waitForFunction(selector => document.querySelector(selector).disabled, {}, id('role-save-btn'));
  await page.select('#role-thinking-select', 'high');
  await click('role-model-direct-picker');
  await showSetup(accounts);
  await page.waitForSelector(`${directList} [role="option"][title="openrouter/vendor/Model-A"]`, { visible: true });
  await page.type(id('role-model-direct-popover-search'), 'vendor');
  await page.keyboard.press('Enter');
  await click('role-save-btn');
  await page.waitForSelector(id('role-editor'), { hidden: true });
  const savedDirect = await page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'agents/command' && m.payload.action === 'saveRole').at(-1).payload);
  assert.equal(savedDirect.role.model, 'openrouter/vendor/Model-A');
  await click('role-edit-implementer');
  assert.equal(await page.$eval(id('role-model-picker'), el => el.textContent.trim()), '직접 선택');
  assert.ok((await page.$eval(id('role-model-direct-picker'), el => el.textContent)).includes('vendor/Model-A'));
  await page.evaluate(() => { window.chrome.webview.postMessage = window.pompSetup.post; });
  await page.keyboard.press('Escape');
  await page.waitForSelector(id('role-editor'), { hidden: true });

  // ---- Part 3: Chat tabs are named by agent (POMP / role / team), never raw first-prompt sentences or session UUIDs ----
  await click('tab-chat');
  await page.evaluate(() => {
    const emit = (type, payload) => window.pompMockHost.emit({ type, payload });
    const root = 'C:\\\\src\\\\Pomp.Sample';
    const namedId = '01a25ce4-b2fc-7650-aaaa-111111111111';
    const titledId = '01a25cf6-d30f-73b0-bbbb-222222222222';
    const emptyId = '01a26313-f93b-7010-cccc-333333333333';
    emit('session/info', {
      sessionId: titledId,
      workingDirectory: root,
      isStreaming: false,
      hasPendingAsyncWork: false,
      recoveryStatus: 'ready',
    });
    emit('chat/replayBegin', { truncated: false });
    emit('chat/turnStarted', { promptId: 'p1', text: '조사하지 말고 바로 진행해: Program.cs 수정' });
    emit('chat/turnEnd', { promptId: 'p1', status: 'completed' });
    emit('chat/replayEnd', {});
    emit('conversation/tabsState', {
      root,
      sessionId: titledId,
      partner: { kind: 'agent', id: 'pomp' },
      plans: [],
      tabs: [
        { sessionId: 'primary-role-session', partner: { kind: 'agent', id: 'pomp' }, title: 'POMP', isRunning: false },
        { sessionId: namedId, partner: { kind: 'agent', id: 'pomp' }, title: '백엔드 리팩터링', isRunning: false },
        { sessionId: titledId, partner: { kind: 'agent', id: 'pomp' }, title: titledId, isRunning: false },
        { sessionId: emptyId, partner: { kind: 'agent', id: 'pomp' }, title: emptyId, isRunning: false },
      ],
    });
  });
  await page.waitForSelector('[data-testid="partner-tab-01a25ce4-b2fc-7650-aaaa-111111111111"]');
  const tabLabels = await page.$$eval('.partner-tab .partner-tab-text', els => els.map(el => el.textContent.trim()));
  assert.equal(tabLabels[0], 'POMP');
  assert.ok(tabLabels.includes('POMP · 백엔드 리팩터링'), `named chat missing: ${JSON.stringify(tabLabels)}`);
  assert.ok(tabLabels.includes('POMP (2)') && tabLabels.includes('POMP (3)'), `unnamed chats show ordinals, never prompts: ${JSON.stringify(tabLabels)}`);
  for (const label of tabLabels) {
    assert.ok(!/^01a2[0-9a-f-]+/i.test(label), `tab must never display raw session UUID: ${label}`);
    assert.ok(!label.includes('조사하지 말고'), `tab must never display raw user prompt sentence: ${label}`);
    assert.notEqual(label, '새 대화');
  }

  // ---- Part 4: Right-click selection copy across user question + assistant answer, gaps, and code blocks ----
  await page.evaluate(() => {
    window.__copiedTexts = [];
    Object.defineProperty(navigator, 'clipboard', {
      configurable: true,
      value: {
        writeText: async (text) => {
          window.__copiedTexts.push(text);
        },
      },
    });
    const emit = (type, payload) => window.pompMockHost.emit({ type, payload });
    emit('chat/replayBegin', { truncated: false });
    emit('chat/turnStarted', { promptId: 'rc1', text: '에이전트 질문 텍스트 확인' });
    emit('chat/assistantStart', { messageId: 'rc-m1' });
    emit('chat/assistantDelta', {
      messageId: 'rc-m1',
      kind: 'text',
      delta: '에이전트 답변 본문입니다.\n\n```ts\nconst answer = 42;\nconsole.log(answer);\n```\n\n마무리 문장입니다.',
    });
    emit('chat/assistantEnd', { messageId: 'rc-m1', stopReason: 'stop' });
    emit('chat/turnEnd', { promptId: 'rc1', status: 'completed' });
    emit('chat/replayEnd', {});
  });
  await page.waitForFunction(() => document.querySelector('.msg.user')?.textContent?.includes('에이전트 질문 텍스트 확인') && document.querySelector('.msg.assistant .codeblock pre'));

  // Verify ::selection highlight stays visibly distinct from the dark chat background even if a VS theme sends a dark --pomp-selection-bg.
  const selectionStyle = await page.evaluate(() => {
    document.documentElement.style.setProperty('--pomp-selection-bg', 'rgba(30, 30, 30, 0.4)');
    const parseRgb = s => (s.match(/[\d.]+/g) ?? []).slice(0, 3).map(Number);
    const dist = (a, b) => Math.hypot(a[0] - b[0], a[1] - b[1], a[2] - b[2]);
    const bodyBg = getComputedStyle(document.body).backgroundColor;
    const userBg = getComputedStyle(document.querySelector('.msg.user')).backgroundColor;
    const asstSelBg = getComputedStyle(document.querySelector('.msg.assistant .md p'), '::selection').backgroundColor;
    const userSelBg = getComputedStyle(document.querySelector('.msg.user .user-text'), '::selection').backgroundColor;
    const codeSelBg = getComputedStyle(document.querySelector('.msg.assistant .codeblock pre'), '::selection').backgroundColor;
    return {
      bodyBg, userBg, asstSelBg, userSelBg, codeSelBg,
      asstDist: dist(parseRgb(asstSelBg), parseRgb(bodyBg)),
      userDist: dist(parseRgb(userSelBg), parseRgb(userBg)),
    };
  });
  assert.ok(selectionStyle.asstDist >= 60, `assistant ::selection must clearly contrast with body bg: ${JSON.stringify(selectionStyle)}`);
  assert.ok(selectionStyle.userDist >= 60, `user ::selection must clearly contrast with bubble bg: ${JSON.stringify(selectionStyle)}`);

  // Case 4a: Real mouse drag across UserMessage (질문) -> ResponseBubble (답변), then real right-click on the selected 답변 text.
  const dragCoords = await page.evaluate(() => {
    const userEl = document.querySelector('.msg.user .user-text');
    const firstPara = document.querySelector('.msg.assistant .md p');
    const uRect = userEl.getBoundingClientRect();
    const aRect = firstPara.getBoundingClientRect();
    return {
      startX: uRect.left + 4,
      startY: uRect.top + uRect.height / 2,
      endX: aRect.left + Math.min(aRect.width - 4, 120),
      endY: aRect.top + aRect.height / 2,
      rightClickX: aRect.left + 32,
      rightClickY: aRect.top + aRect.height / 2,
    };
  });
  await page.mouse.move(dragCoords.startX, dragCoords.startY);
  await page.mouse.down();
  await page.mouse.move(dragCoords.endX, dragCoords.endY, { steps: 8 });
  await page.mouse.up();
  const draggedSelection = await page.evaluate(() => window.getSelection()?.toString() ?? '');
  assert.ok(draggedSelection.includes('에이전트 질문'), `expected user question in drag selection: ${JSON.stringify(draggedSelection)}`);
  assert.ok(draggedSelection.includes('에이전트 답변'), `expected assistant answer in drag selection: ${JSON.stringify(draggedSelection)}`);

  await page.mouse.click(dragCoords.rightClickX, dragCoords.rightClickY, { button: 'right' });
  await page.waitForSelector(id('context-menu'), { visible: true });
  const bubbleMenuItems = await page.$$eval(`${id('context-menu')} [role^="menuitem"]`, els => els.map(el => ({ testId: el.dataset.testid, label: el.textContent.trim() })));
  assert.deepEqual(bubbleMenuItems.map(i => i.testId), ['context-menu-copy-selection', 'context-menu-copy-message'], `cross-bubble menu items: ${JSON.stringify(bubbleMenuItems)}`);
  assert.equal(bubbleMenuItems[0].label, '선택 영역 복사');
  await click('context-menu-copy-selection');
  await page.waitForSelector(id('context-menu'), { hidden: true });
  await page.waitForFunction(() => window.__copiedTexts.length === 1);
  assert.equal(await page.evaluate(() => window.__copiedTexts[0]), draggedSelection);

  // Case 4b: Same cross-bubble selection, right-clicking on .transcript-content outside bubbles (gap / padding) still offers 선택 영역 복사.
  const gapPoint = await page.evaluate(() => {
    const userNode = document.querySelector('.msg.user .user-text').firstChild;
    const asstNode = document.querySelector('.msg.assistant .md p').firstChild;
    const range = document.createRange();
    range.setStart(userNode, 0);
    range.setEnd(asstNode, asstNode.textContent.length);
    const sel = window.getSelection();
    sel.removeAllRanges();
    sel.addRange(range);
    const uRect = document.querySelector('.msg.user').getBoundingClientRect();
    const aRect = document.querySelector('.msg.assistant').getBoundingClientRect();
    return {
      expected: sel.toString(),
      x: uRect.left + 20,
      y: (uRect.bottom + aRect.top) / 2,
    };
  });
  await page.mouse.click(gapPoint.x, gapPoint.y, { button: 'right' });
  await page.waitForSelector(id('context-menu'), { visible: true });
  const gapMenuItems = await page.$$eval(`${id('context-menu')} [role^="menuitem"]`, els => els.map(el => el.dataset.testid));
  assert.deepEqual(gapMenuItems, ['context-menu-copy-selection']);
  await click('context-menu-copy-selection');
  await page.waitForSelector(id('context-menu'), { hidden: true });
  await page.waitForFunction(() => window.__copiedTexts.length === 2);
  assert.equal(await page.evaluate(() => window.__copiedTexts[1]), gapPoint.expected);

  // Case 4c: Selecting text inside a .codeblock and right-clicking offers 선택 영역 복사 first alongside 코드 복사.
  const codePoint = await page.evaluate(() => {
    const pre = document.querySelector('.msg.assistant .codeblock pre');
    const walker = document.createTreeWalker(pre, NodeFilter.SHOW_TEXT);
    const firstText = walker.nextNode();
    const range = document.createRange();
    range.setStart(firstText, 0);
    range.setEnd(firstText, Math.min(12, firstText.textContent.length));
    const sel = window.getSelection();
    sel.removeAllRanges();
    sel.addRange(range);
    const rect = pre.getBoundingClientRect();
    return {
      expected: sel.toString(),
      x: rect.left + 16,
      y: rect.top + 12,
    };
  });
  assert.ok(codePoint.expected.length > 0);
  await page.mouse.click(codePoint.x, codePoint.y, { button: 'right' });
  await page.waitForSelector(id('context-menu'), { visible: true });
  const codeMenuItems = await page.$$eval(`${id('context-menu')} [role^="menuitem"]`, els => els.map(el => el.dataset.testid));
  assert.deepEqual(codeMenuItems, ['context-menu-copy-selection', 'context-menu-copy-code']);
  await click('context-menu-copy-selection');
  await page.waitForSelector(id('context-menu'), { hidden: true });
  await page.waitForFunction(() => window.__copiedTexts.length === 3);
  assert.equal(await page.evaluate(() => window.__copiedTexts[2]), codePoint.expected);

  // Case 4d: With no selection, right-clicking .transcript-content background suppresses the browser menu and opens no POMP menu.
  const suppressed = await page.evaluate(() => {
    window.getSelection()?.removeAllRanges();
    const content = document.querySelector('.transcript-content');
    const event = new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 4, clientY: 4 });
    content.dispatchEvent(event);
    return { defaultPrevented: event.defaultPrevented, menuOpen: !!document.querySelector('[data-testid="context-menu"]') };
  });
  assert.equal(suppressed.defaultPrevented, true, 'background right-click without selection must still suppress browser menu');
  assert.equal(suppressed.menuOpen, false, 'no POMP menu should open on empty background without selection');

  // ---- Part 5: Accounts restart-needed marks shell-more (...) -> Restart with red circle (no top panel banner), and clicking active Accounts tab scrolls to top ----
  await page.setViewport({ width: 650, height: 420 });
  await click('tab-accounts');
  await page.waitForSelector(id('setup-panel'), { visible: true });
  await page.waitForSelector(id('key-toggle'), { visible: true });
  assert.equal(await page.$(id('accounts-attention')), null, 'no attention dot before restart is needed');
  assert.equal(await page.$(id('shell-more-badge')), null, 'no restart badge on ... before restart is needed');
  await click('key-toggle');
  await page.waitForSelector(id('key-provider-local'), { visible: true });
  await click('key-provider-local');
  await page.waitForSelector(id('local-name'), { visible: true });
  await page.type(id('local-name'), 'Local Test');
  await page.type(id('local-address'), 'http://127.0.0.1:8080/v1');
  await click('key-save');
  await page.waitForSelector(id('key-form'), { hidden: true });
  await page.waitForFunction(() => document.querySelector('.setup-body').innerText.includes('Local Test'));
  assert.equal(await page.$(id('shell-more-badge')), null, 'an own local server applies without a restart');
  await click('key-toggle');
  await click('key-provider-openrouter');
  await page.waitForSelector(id('key-input'), { visible: true });
  await page.type(id('key-input'), 'sk-test-restart-badge-1234567890');
  const scrolledDown = await page.evaluate(() => {
    const body = document.querySelector('.setup-body');
    body.scrollTop = body.scrollHeight;
    return body.scrollTop;
  });
  assert.ok(scrolledDown > 50, `setup-body must be scrollable before saving: scrollTop=${scrolledDown}`);
  await click('key-save');
  await page.waitForSelector(id('shell-more-badge'), { visible: true });
  assert.equal(await page.$eval(id('shell-more-badge'), el => el.textContent.trim()), '1', 'shell-more badge must show 1 restart reason');
  assert.equal(await page.$(id('setup-restart')), null, 'Accounts panel must not render a top restart banner');
  assert.equal(await page.$(id('accounts-attention')), null, 'active Accounts tab must not show a red dot for restart');
  await click('shell-more');
  await page.waitForSelector(id('shell-menu-restart-badge'), { visible: true });
  assert.equal(await page.$eval(id('shell-menu-restart-badge'), el => el.textContent.trim()), '1', 'Restart menu item must show red badge 1');
  assert.equal(await page.$(id('shell-menu-update-badge')), null, 'Update menu item must not appear when only restart is needed');
  await click('shell-more');
  await click('tab-accounts');
  await new Promise(r => setTimeout(r, 60));
  assert.equal(await page.$eval('.setup-body', el => el.scrollTop), 0, 'clicking active Accounts tab header must scroll back to top');
  await click('tab-chat');
  assert.ok(await page.$(id('shell-more-badge')), 'restart badge must remain on ... across tab switches');
  await click('shell-more');
  await click('shell-menu-restart');
  await page.waitForSelector(id('shell-more-badge'), { hidden: true, timeout: 8000 });
  await page.setViewport({ width: 650, height: 900 });

  assert.deepEqual(errors, []);
  console.log('PASS role-model-and-bubble-actions (4 bubble buttons + rewind + agent presets and connected models + right-click selection copy + unified ... restart badge)');
} finally {
  await browser?.close().catch(() => {});
  await server.close().catch(() => {});
  await rm(temp, { recursive: true, force: true }).catch(() => {});
}
