// Real Edge/WebUI, disposable dev-host workspace. Create recipients through the same forms a user uses.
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
const { createServer } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-recipients-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
let browser;
try {
  await server.listen();
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run'] });
  const page = await browser.newPage(); await page.setViewport({ width: 650, height: 900 });
  const id = name => `[data-testid="${name}"]`;
  const click = async name => { const el = await page.waitForSelector(id(name), { visible: true }); await el.click(); };
  const fill = async (selector, text) => { await page.focus(selector); await page.keyboard.down('Control'); await page.keyboard.press('A'); await page.keyboard.up('Control'); await page.keyboard.sendCharacter(text); };
  const input = id('composer-input'), pop = id('send-target-popover');
  const option = title => `${pop} [role="option"][title="${title}"]`;
  const active = () => page.$eval('.partner-tab.active', el => el.dataset.sessionId);
  const chip = id('send-target-chip'), none = id('send-target-none');
  const choose = async recipient => {
    await click('send-target-chip');
    await (await page.waitForSelector(option(recipient), { visible: true })).click();
    await page.waitForSelector(`${chip}.highlighted`);
  };
  const continueHere = async (session, text, label = 'Send to') => {
    await page.waitForSelector(`${input}:focus`);
    assert.equal(await page.$eval(input, el => el.value), text);
    assert.equal(await page.$eval(`${chip} .chip-text`, el => el.textContent), label);
    assert.equal(await page.$(`${chip}.highlighted`), null);
    assert.equal(await active(), session);
    await page.keyboard.press('Enter');
    await page.waitForFunction(text => window.pompMockHost.sent.some(m => m.type === 'chat/send' && m.payload.text === text), {}, text);
    const sent = await page.evaluate(text => window.pompMockHost.sent.filter(m => m.type === 'chat/send' && m.payload.text === text).map(m => m.payload), text);
    assert.equal(sent.length, 1);
    assert.equal(sent[0].sessionId, session);
    for (const key of ['agent', 'team', 'agentInstance', 'main', 'toMain']) assert.equal(sent[0][key], undefined, key);
    assert.equal(await active(), session);
  };
  const errors = []; page.on('pageerror', e => errors.push(e.message));
  await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=en&autosend=0&wordCompletion=0`);
  await page.waitForSelector(`${input}:enabled`);
  const pompTab = id('partner-tab-agent:pomp');
  await page.waitForSelector(`${pompTab}.active`);
  const initialSession = await active();
  assert.ok(initialSession);
  assert.equal(await page.$(id('partner-tab-main')), null);
  await click('send-target-chip'); await page.waitForSelector(option('architect'));
  assert.equal(await page.$(option('pomp')), null, 'the current agent is not a relay target');
  assert.equal(await page.$(option('Main chat')), null);
  await page.keyboard.press('Escape');
  await click('tab-agents'); await click('agents-tab-roles');
  await page.waitForSelector(id('role-message-architect'), { visible: true });
  const checkRoster = async () => {
    const cards = await page.$$eval('[data-testid^="role-card-"]', rows => rows.map(row => row.dataset.testid));
    assert.equal(cards.length, new Set(cards).size, 'one card per role, including POMP');
    for (const badge of [id('roles-count'), `${id('agents-tab-roles')} .tab-badge`, `${id('roles-scope-all')} .tab-badge`])
      assert.equal(await page.$eval(badge, el => Number(el.textContent)), cards.length, badge);
    return cards.sort();
  };
  const original = await checkRoster();
  // Both dialogs must accept Escape without requiring a click inside the form.
  assert.ok(original.includes('role-card-pomp'));
  assert.ok(!original.includes('role-card-main'));
  assert.equal(await page.$(id('role-avatar-main')), null);
  for (const opener of ['new-role-btn', 'role-avatar-bundled-pomp']) {
    await click(opener);
    await page.waitForFunction(() => document.activeElement.closest('.agents-dialog') && document.activeElement.getClientRects().length > 0);
    await page.keyboard.press('Escape');
    await page.waitForSelector('.agents-dialog', { hidden: true });
  }
  assert.deepEqual(await checkRoster(), original);
  assert.ok(await page.$(id('role-avatar-user-architect')));
  assert.ok(await page.$(id('role-card-broken-role')));
  assert.equal(await page.$(id('role-message-broken-role')), null);
  await click('roles-scope-project');
  assert.ok(await page.$(id('role-shadowed-project-architect')));
  assert.equal(await page.$(id('role-message-architect')), null);
  await click('role-edit-architect');
  assert.ok(await page.$(`${id('role-name-input')}:disabled`));
  await fill('#role-title-input', 'Project architect'); await click('role-save-btn');
  await page.waitForSelector(id('role-editor'), { hidden: true });
  await click('roles-scope-all');
  assert.ok(await page.$(id('role-avatar-user-architect')), 'editing an inactive file must not activate it');
  await click('role-delete-architect'); await click('confirm-proceed-btn');
  await page.waitForSelector(id('role-avatar-project-architect'), { visible: true });
  assert.equal(await page.$eval(`${id('role-card-architect')} strong`, el => el.textContent), 'Project architect');
  assert.deepEqual(await checkRoster(), original);

  // Editing a built-in keeps its locked name. Saving and deleting its override must not change the count.
  await click('role-edit-scout'); await page.waitForSelector(`${id('role-name-input')}:disabled`);
  await fill('#role-title-input', 'Project scout');
  await fill('#role-instr-input', 'Check project references.'); await click('role-save-btn');
  await page.waitForSelector(id('role-avatar-project-scout'), { visible: true });
  // The override is a project role: copying it must prefill its own instructions, not the built-in defaults.
  await click('role-copy-scout'); await page.waitForSelector(`${id('role-name-input')}:enabled`);
  assert.equal(await page.$eval(id('role-name-input'), el => el.value), 'scout-copy');
  assert.equal(await page.$eval('#role-instr-input', el => el.value), 'Check project references.');
  await page.keyboard.press('Escape'); await page.waitForSelector(id('role-editor'), { hidden: true });
  assert.deepEqual(await checkRoster(), original);
  await click('tab-chat'); await click('send-target-chip');
  await page.waitForSelector(option('scout'), { visible: true });
  assert.equal((await page.$$(option('scout'))).length, 1);
  assert.match(await page.$eval(option('scout'), el => el.textContent), /Project scout/);
  await page.keyboard.press('Escape'); await click('tab-agents');
  await click('role-delete-scout'); await click('confirm-proceed-btn');
  await page.waitForSelector(id('role-avatar-bundled-scout'), { visible: true });
  assert.deepEqual(await checkRoster(), original);
  // The shipped POMP uses the ordinary role form, not the separate APPEND_SYSTEM editor.
  await click('role-copy-pomp'); await page.waitForSelector(id('role-name-input'));
  assert.equal(await page.$eval(id('role-name-input'), el => el.value), 'pomp-copy');
  await page.keyboard.press('Escape'); await page.waitForSelector(id('role-editor'), { hidden: true });
  await click('role-edit-pomp'); await page.waitForSelector(`${id('role-name-input')}:disabled`);
  assert.ok(await page.$(id('role-model-picker')));
  await fill('#role-title-input', 'Custom POMP'); await fill('#role-instr-input', 'Review every change.');
  await page.select('#role-tools-select', 'readOnly');
  await click('role-save-btn'); await page.waitForSelector(id('role-avatar-project-pomp'));
  assert.equal(await page.$eval(`${id('role-card-pomp')} strong`, el => el.textContent), 'Custom POMP');
  await click('role-edit-pomp'); await page.waitForSelector('#role-instr-input');
  assert.equal(await page.$eval('#role-instr-input', el => el.value), 'Review every change.');
  assert.equal(await page.$eval('#role-tools-select', el => el.value), 'readOnly');
  await page.keyboard.press('Escape'); await page.waitForSelector(id('role-editor'), { hidden: true });
  await click('role-avatar-project-pomp'); await click('avatar-shape-hexagon'); await click('avatar-save');
  await page.waitForSelector(id('avatar-editor'), { hidden: true });
  await click('tab-chat');
  await page.waitForSelector(`${pompTab}.active .agents-avatar.shape-hexagon`);
  assert.equal(await active(), initialSession, 'editing a role must not replace its conversation');
  assert.equal(await page.$eval(`${pompTab} .partner-tab-text`, el => el.textContent), 'Custom POMP');
  await click('partner-chip');
  assert.equal((await page.$$(`${id('partner-popover')} [title="Custom POMP"][data-current="true"]`)).length, 1);
  assert.equal(await page.$(`${id('partner-popover')} [title="POMP"]`), null);
  await page.keyboard.press('Escape');
  await click('tab-agents'); await click('role-message-architect');
  await page.waitForSelector(`${id('partner-tab-agent:architect')}.active`);
  await page.waitForSelector(`${input}:enabled`);
  await choose('pomp');
  assert.equal(await page.$eval(`${chip} .chip-text`, el => el.textContent), 'Custom POMP');
  await fill(input, 'Ask the renamed agent'); await click('send');
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/send' && m.payload.text === 'Ask the renamed agent' && m.payload.agent === 'pomp' && !m.payload.toMain));
  await page.waitForSelector(`${id('relay-result')} ${id('relay-open-tab')}`);
  assert.equal(await page.$eval(`${id('relay-result')} .message-target-name`, el => el.textContent), 'Custom POMP');
  await click('relay-open-tab');
  await page.waitForSelector(`${pompTab}.active`);
  assert.equal(await active(), initialSession);
  await click('tab-agents');
  await click('role-delete-pomp'); await click('confirm-proceed-btn');
  await page.waitForSelector(id('role-avatar-bundled-pomp'));
  await click('role-delete-pomp'); await click('confirm-cancel-btn');
  assert.deepEqual(await checkRoster(), original);
  await click('role-delete-pomp'); await click('confirm-proceed-btn');
  await page.waitForSelector(id('role-card-pomp'), { hidden: true });
  assert.deepEqual(await checkRoster(), original.filter(card => card !== 'role-card-pomp'));
  assert.equal(await page.$(id('role-edit-main')), null);
  assert.equal(await page.$eval(id('shared-instructions-edit'), el => el.textContent), 'Shared instructions');
  await click('shared-instructions-edit'); await page.waitForSelector(`${id('main-role-instructions')}:enabled`);
  assert.equal(await page.$eval(id('main-role-instructions'), el => el.value), '');
  assert.equal(await page.$(`${id('main-role-editor')} .agents-avatar`), null);
  await page.keyboard.press('Escape'); await page.waitForSelector(id('main-role-editor'), { hidden: true });
  const testerName = await page.$eval(`${id('role-card-tester')} strong`, el => el.textContent);
  await click('role-message-architect');
  await page.waitForSelector(`${id('partner-tab-agent:architect')}.active`);
  await page.waitForSelector(`${input}:enabled`);
  const source = await active(); assert.ok(source);
  await click('partner-chip'); await page.waitForSelector(id('partner-popover'));
  assert.equal(await page.$(pompTab), null, 'deleting the active role removes its tab');
  assert.equal(await page.$(id('partner-tab-main')), null);
  assert.doesNotMatch(await page.$eval(id('partner-popover'), el => el.textContent), /POMP|Main chat/);
  await page.keyboard.press('Escape');
  for (const width of [190, 360, 650]) {
    await page.setViewport({ width, height: 900 });
    await click('send-target-chip'); await page.waitForSelector(option('tester'), { visible: true });
    assert.equal(await page.$(option('pomp')), null, 'deleted role cannot be addressed');
    assert.equal(await page.$eval(`${pop} [role="option"]`, el => el.textContent), 'None');
    assert.equal(await page.$(option('Main chat')), null);
    assert.equal(await page.$eval(`${option('tester')} .picker-label`, el => el.textContent), testerName);
    assert.equal(await page.$(option('architect')), null, 'the current partner is not a second reset row');
    assert.deepEqual(await page.$$eval(`${pop} .picker-group`, rows => rows.map(el => el.textContent)), ['Teams', 'Agents']);
    const bounds = await page.$eval(pop, el => {
      const { left, right } = el.getBoundingClientRect();
      return { left, right, viewport: document.documentElement.clientWidth };
    });
    assert.ok(bounds.left >= 0 && bounds.right <= bounds.viewport, `recipient list clipped at ${width}px: ${JSON.stringify(bounds)}`);
    assert.equal(await page.$(option('routing-scribe')), null);
    await page.keyboard.press('Escape');
  }

  await click('tab-agents'); await click('new-role-btn');
  await fill('#role-title-input', 'Routing Scribe');
  await fill('#role-desc-input', 'Checks delivery of code review notes.');
  for (const [scope, duplicate] of [['project', 'tester'], ['user', 'implementer'], ['user', 'scout']]) {
    await click(`role-scope-${scope}`);
    await fill('#role-name-input', duplicate);
    assert.ok(await page.$(id('role-name-error')), `duplicate ${duplicate} in ${scope}`);
    assert.ok(await page.$(`${id('role-save-btn')}:disabled`));
  }
  await click('role-scope-project'); await fill('#role-name-input', 'routing-scribe'); await click('role-save-btn');
  await page.waitForSelector(id('role-save-btn'), { hidden: true });
  await click('agents-tab-teams'); await click('new-team-btn');
  await fill('#team-title-input', 'Routing Pair'); await fill('#team-id-input', 'routing-pair');
  for (const member of ['routing-scribe', 'architect']) {
    await fill(id('team-member-search'), member);
    assert.equal((await page.$$(id(`team-member-add-${member}`))).length, 1);
    await click(`team-member-add-${member}`);
  }
  await click('team-save-btn'); await page.waitForSelector(id('team-save-btn'), { hidden: true });
  await click('tab-chat'); assert.equal(await active(), source);

  // Replayed replies can outlive the original question. Distinct fork cuts survive even
  // when the original request has just one retry, and only the composer stops a live turn.
  const emit = (type, payload) => page.evaluate((type, payload) => window.pompMockHost.emit({ type, payload }), type, payload);
  await emit('chat/queueState', { sessionId: source, paused: false, items: [{ id: 'local', text: 'Continue here', includeEditorContext: false, createdAt: '2026-10-01T08:00:00Z' }] });
  await click('queue-toggle');
  assert.equal(await page.$eval(`${id('queue-item-local')} small`, el => el.textContent), 'This conversation');
  await emit('chat/queueState', { sessionId: source, paused: false, items: [] });
  await emit('chat/turnStarted', { promptId: 'live', text: 'Live request' });
  await emit('chat/messageTarget', { sessionId: source, role: 'user', bubbleId: 'live', promptId: 'live' });
  await page.waitForSelector(`${id('stop')}:enabled`, { visible: true });
  assert.equal(await page.$(id('bubble-cancel')), null);
  await emit('chat/turnEnd', { promptId: 'live', status: 'completed' });
  await page.evaluate(sessionId => {
    const emit = (type, payload) => window.pompMockHost.emit({ type, payload });
    const target = (role, bubbleId, retryEntryId) => emit('chat/messageTarget', { sessionId, role, bubbleId, entryId: `entry-${bubbleId}`, retryEntryId, canRetry: true });
    const reply = (messageId, retryEntryId) => {
      emit('chat/assistantStart', { messageId });
      emit('chat/assistantDelta', { messageId, kind: 'text', delta: messageId });
      emit('chat/assistantEnd', { messageId, stopReason: 'stop' });
      target('assistant', messageId, retryEntryId);
    };
    emit('chat/replayBegin', { truncated: true });
    reply('trimmed-first'); reply('trimmed-last');
    emit('chat/turnStarted', { promptId: 'question', text: 'Question' });
    target('user', 'question', 'entry-question');
    reply('partial', 'entry-question'); reply('answer', 'entry-question');
    reply('separate-request', 'entry-other');
    emit('chat/turnEnd', { promptId: 'question', status: 'completed' });
    emit('chat/relaySent', { relayId: 'legacy', target: { kind: 'main' }, text: 'Archived relay', status: 'unknown' });
    emit('chat/relaySent', { relayId: 'unresolved', target: { kind: 'agent', id: 'tester' }, text: 'No recorded outcome', status: 'unknown' });
    emit('chat/replayEnd', {});
  }, source);
  const openRequest = `${id('relay-status')} ${id('relay-open-tab')}`;
  await page.waitForSelector(openRequest);
  const historical = await page.$$eval('.msg.user', rows => rows.find(el => el.textContent.includes('Archived relay'))?.textContent);
  assert.match(historical, /Archived relay/);
  assert.doesNotMatch(historical, /Main chat|POMP|Open tab/);
  assert.equal(await page.$(id('bubble-cancel')), null);
  assert.equal((await page.$$(id('bubble-rewind'))).length, 6);
  assert.equal((await page.$$(id('bubble-retry'))).length, 6);
  assert.equal((await page.$$(id('bubble-fork'))).length, 6);
  assert.deepEqual(await page.$$eval(`${id('bubble-rewind')}:enabled`, buttons => buttons.map(button => button.closest('.msg').textContent.match(/trimmed-first|trimmed-last|Question|partial|answer|separate-request/)?.[0])),
    ['Question', 'partial', 'answer', 'separate-request']);
  for (const [recipient, wireKey] of [['routing-scribe', 'agent'], ['routing-pair', 'team'], ['tester', 'agent']]) {
    await choose(recipient);
    await fill(input, `Delivery to ${recipient}`); await click('send');
    await page.waitForFunction(text => window.pompMockHost.sent.some(m => m.type === 'chat/send' && m.payload.text === text), {}, `Delivery to ${recipient}`);
    const frame = await page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'chat/send').at(-1).payload);
    assert.equal(frame[wireKey], recipient); assert.equal(frame.sessionId, source);
    assert.equal(frame.main, undefined); assert.equal(frame.toMain, undefined);
    assert.equal(await active(), source, 'relay must not switch the sender');
  }
  const testerResult = await page.waitForFunction(name => [...document.querySelectorAll('[data-testid="relay-result"]')].find(el => el.querySelector('.message-target-name')?.textContent === name), {}, testerName);
  assert.equal((await page.$$(`${id('relay-result')} ${id('relay-open-tab')}`)).length, 3);
  assert.deepEqual(await page.$$eval(openRequest, buttons => buttons.map(button => button.closest('.relay-header').dataset.relayStatus)), ['unknown'],
    'only the request without its own result keeps Open tab, even for the same recipient');
  await fill(input, 'Continue with the architect');
  await choose('routing-pair'); await click('send-target-chip'); await click('send-target-none');
  await continueHere(source, 'Continue with the architect');
  await (await testerResult.asElement().$(id('relay-open-tab'))).click();
  await page.waitForSelector(`${id('partner-tab-agent:tester')}.active`);
  await click('partner-tab-team:routing-pair');
  await page.waitForSelector(`${id('partner-tab-team:routing-pair')}.active`);
  await page.waitForFunction(() => [...document.querySelectorAll('.msg.user')].some(el => el.textContent.includes('Delivery to routing-pair')));
  const teamSession = await active(); assert.notEqual(teamSession, source);
  await page.waitForSelector(`.msg.user ${id('bubble-retry')}:enabled`);
  assert.ok((await page.$$(id('bubble-retry'))).length >= 1, 'team history keeps retry actions');
  assert.ok((await page.$$(id('bubble-rewind'))).length >= 1, 'team history keeps rewind actions');
  await choose('tester');
  await fill(input, 'Team asks tester'); await click('send');
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/send' && m.payload.text === 'Team asks tester' && m.payload.agent === 'tester' && !m.payload.toMain));
  assert.equal(await active(), teamSession);
  await fill(input, 'Continue with the team');
  await choose('tester'); await click('send-target-chip');
  assert.equal(await page.$(option('Main chat')), null);
  assert.equal(await page.$(option('pomp')), null);
  assert.equal(await page.$(option('routing-pair')), null);
  await page.keyboard.press('Home'); await page.keyboard.press('Enter');
  await continueHere(teamSession, 'Continue with the team');

  // Long lists keep the reset in view. Enter after a search must pick a match, not reset the recipient.
  await page.setViewport({ width: 475, height: 760 });
  await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=ko&roles=25&autosend=0&wordCompletion=0`);
  await page.waitForSelector(`${input}:enabled`); await page.waitForSelector('.partner-tab.active');
  const originalTab = await active();
  await fill(input, '여기서 이어서'); await click('send-target-chip');
  await page.waitForSelector(`${none}[aria-selected="true"]`);
  assert.equal(await page.$eval(`${pop} [role="option"]`, el => el.textContent), '선택 없음');
  assert.equal(await page.$(option('기본 대화')), null);
  const search = `${pop} input`;
  await fill(search, 'role-0025'); await page.waitForSelector(`${option('role-0025')}.active`);
  await page.keyboard.press('Enter'); await page.waitForSelector(`${chip}.highlighted`);
  assert.equal(await page.$eval(`${chip} .chip-text`, el => el.textContent), '역할 25');
  await click('send-target-chip'); await page.waitForSelector(`${option('role-0025')}[aria-selected="true"]`);
  await page.waitForFunction(selector => {
    const row = document.querySelector(selector), list = row.closest('[role="listbox"]');
    return list.scrollTop > 0 && Math.abs(row.getBoundingClientRect().top - list.getBoundingClientRect().top) < 3;
  }, {}, none);
  await fill(search, 'no-such-recipient'); await page.keyboard.press('Enter');
  assert.equal(await page.$eval(`${chip} .chip-text`, el => el.textContent), '역할 25');
  await click('send-target-none');
  await click('send-target-chip'); await page.waitForSelector(`${none}[aria-selected="true"]`);
  const shots = path.join(root, 'artifacts/screenshots');
  await mkdir(shots, { recursive: true });
  await page.screenshot({ path: path.join(shots, 'send-target-none-ko.png') });
  await page.keyboard.press('Escape');
  await choose('tester'); await click('send-target-chip'); await click('send-target-none');
  await continueHere(originalTab, '여기서 이어서', '보낼 대상');
  // Losing the last usable agent must not create a replacement chat or make the role editor unreachable.
  await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=en&autosend=0&wordCompletion=0`);
  await page.waitForSelector(`${pompTab}.active`);
  await click('tab-agents'); await click('agents-tab-roles');
  for (const name of ['architect', 'architect', 'implementer', 'reviewer-strict', 'scout', 'tester', 'yaml-reader', 'pomp']) {
    await click(`role-delete-${name}`); await click('confirm-proceed-btn');
    await page.waitForSelector(id('inpage-confirm-dialog'), { hidden: true });
  }
  await click('tab-chat');
  await page.waitForSelector(`${id('partner-chip')}[aria-label="New role"]:enabled`);
  assert.equal(await page.$('.partner-tab'), null);
  await click('partner-chip'); await click('new-role-btn');
  await fill('#role-name-input', 'replacement'); await fill('#role-title-input', 'Replacement');
  await fill('#role-desc-input', 'Review changes.'); await click('role-save-btn');
  await page.waitForSelector(id('role-editor'), { hidden: true });
  await click('role-message-replacement');
  await page.waitForSelector(`${id('partner-tab-agent:replacement')}.active`);
  await page.waitForSelector(`${input}:enabled`);
  assert.equal(await page.$eval('.partner-tabs', strip => strip.querySelectorAll('.partner-tab').length), 1);
  assert.equal(await page.$(pompTab), null);
  assert.deepEqual(errors, []);
  console.log('PASS: role editing, deletion and delivery; clearing a recipient preserves drafts in the current agent or team chat; keyboard, search and sticky reset.');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
