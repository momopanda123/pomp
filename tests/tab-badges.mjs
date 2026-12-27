// Real React shell navigation and tab badges in disposable Edge.
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const webui = path.join(root, 'src/Pomp.WebUI');
const puppeteer = createRequire(path.join(root, '.agents/webui/tools/package.json'))('puppeteer-core');
const { createServer } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-tab-badges-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0, hmr: false } });
const shotDir = process.env.SHOT_DIR || '';
let browser;

try {
  await server.listen();
  browser = await puppeteer.launch({
    executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
    headless: true,
    userDataDir: path.join(temp, 'edge'),
    args: ['--no-first-run', '--disable-background-networking'],
  });
  const page = await browser.newPage();
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  const id = key => `[data-testid="${key}"]`;
  const visible = sel => page.waitForSelector(sel, { visible: true, timeout: 8000 });
  const gone = key => page.waitForSelector(id(key), { hidden: true, timeout: 8000 });
  const click = async key => (await visible(`${id(key)}:enabled`)).click();
  const text = key => page.$eval(id(key), el => el.innerText.trim());
  const shot = async name => { if (shotDir) await page.screenshot({ path: path.join(shotDir, `${name}.png`) }); };
  const load = async (options = '', width = 420) => {
    await page.setViewport({ width, height: 760 });
    await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=ko&theme=dark&autosend=0&speed=3&${options}`);
    await visible(`${id('composer-input')}:enabled`);
  };
  const badgeIs = (key, expected) => page.waitForFunction(
    (sel, val) => document.querySelector(sel)?.textContent?.trim() === val,
    { timeout: 8000 },
    id(key),
    String(expected),
  );

  if (shotDir) await mkdir(shotDir, { recursive: true });

  // ---- 1. Tools > Knowledge proposals + sub-chip unseen pill ----
  await load();
  await badgeIs('tools-badge', 2);
  await shot('tab-badges-all-ko-dark');

  await click('tab-tools');
  await gone('tools-badge');
  await visible(id('tools-tab-knowledge'));
  const landedOnKnowledge = await page.$eval(id('tools-tab-knowledge'), el => el.getAttribute('aria-selected') === 'true');
  if (!landedOnKnowledge) {
    await badgeIs('tools-tab-knowledge-unseen', 2);
    await click('tools-tab-knowledge');
  }
  await gone('tools-tab-knowledge-unseen');

  // Tools > Conversation active: new Knowledge proposal shows unseen pill on Knowledge chip.
  await click('tools-tab-conversation');
  await page.evaluate(() => window.pompMockHost.knowledge.propose('Sub-tab rule', 'Keep badge on Knowledge chip.'));
  await gone('tools-badge');
  await badgeIs('tools-tab-knowledge-unseen', 1);
  await click('tools-tab-knowledge');
  await gone('tools-tab-knowledge-unseen');

  // ---- 2. Tools > Skills / MCP / Rules diagnostics & errors ----
  await click('tab-chat');
  await visible(`${id('tab-chat')}[aria-selected="true"]`);
  await gone('tools-badge');
  await page.evaluate(() => {
    window.pompMockHost.emit({ type: 'skills/state', payload: { skills: [], diagnostics: ['Invalid SKILL.md'] } });
    window.pompMockHost.emit({ type: 'mcp/state', payload: { servers: [{ name: 'bad-mcp', scope: 'project', type: 'stdio', command: 'missing', enabled: true, error: 'ENOENT' }], restartRequired: true } });
    window.pompMockHost.emit({ type: 'rules/state', payload: { rules: [], diagnostics: ['Bad rule frontmatter'] } });
  });
  await badgeIs('tools-badge', 4); // 1 skill + 2 mcp (error + restart) + 1 rule
  await click('tab-tools');
  await visible(`${id('tab-tools')}[aria-selected="true"]`);
  await click('tools-tab-conversation');
  // Wait for each clean snapshot before injecting diagnostics for this tab navigation.
  await gone('tools-tab-skills-unseen'); await gone('tools-tab-mcp-unseen'); await gone('tools-tab-rules-unseen');
  await page.evaluate(() => {
    window.pompMockHost.emit({ type: 'skills/state', payload: { skills: [], diagnostics: ['Invalid SKILL.md'] } });
    window.pompMockHost.emit({ type: 'mcp/state', payload: { servers: [{ name: 'bad-mcp', scope: 'project', type: 'stdio', command: 'missing', enabled: true, error: 'ENOENT' }], restartRequired: true } });
    window.pompMockHost.emit({ type: 'rules/state', payload: { rules: [], diagnostics: ['Bad rule frontmatter'] } });
  });
  await badgeIs('tools-tab-skills-unseen', 1);
  await badgeIs('tools-tab-mcp-unseen', 2);
  await badgeIs('tools-tab-rules-unseen', 1);
  await click('tools-tab-skills'); await gone('tools-tab-skills-unseen');
  await click('tools-tab-mcp'); await gone('tools-tab-mcp-unseen');
  await click('tools-tab-rules'); await gone('tools-tab-rules-unseen');
  await click('tab-chat');
  await visible(`${id('tab-chat')}[aria-selected="true"]`);
  await gone('tools-badge');

  // ---- 3. Knowledge proposal while on Chat + deferred startup update ----
  await page.evaluate(() => window.pompMockHost.knowledge.propose('Cache rules', 'Use bounded LRU.'));
  await badgeIs('tools-badge', 1);

  await load('knowledge=deterministic', 320);
  await visible(id('knowledge-update-dialog'));
  await click('knowledge-update-later');
  await gone('knowledge-update-dialog');
  await badgeIs('tools-badge', 3); // 2 seeded proposals + 1 deferred update
  // After clicking Later, shell-more (...) and POMP 업데이트 show red badge 4, while 다시 시작 has NO duplicate badge.
  await badgeIs('shell-more-badge', 4);
  assert.equal(await page.$eval(id('shell-more'), el => el.title), '더 보기');
  await shot('shell-more-update-badge-320');
  await click('shell-more');
  await visible(id('shell-menu'));
  await badgeIs('shell-menu-update-badge', 4);
  await gone('shell-menu-restart-badge');
  await shot('shell-menu-update-only-320');
  // Clicking Restart still reopens the deferred startup update dialog automatically.
  await click('shell-menu-restart');
  await gone('shell-menu');
  await visible(id('knowledge-update-dialog'));
  await click('knowledge-update-later');
  await gone('knowledge-update-dialog');
  await badgeIs('shell-more-badge', 4);
  // Direct "POMP 업데이트" menu entry opens the update dialog without restarting.
  await click('shell-more');
  await click('shell-menu-update');
  await visible(id('knowledge-update-dialog'));
  await click('knowledge-update-later');
  await gone('knowledge-update-dialog');
  await badgeIs('shell-more-badge', 4);
  // Real restart-needed (saving an API key on Accounts tab): NO setup-restart top banner, NO active Accounts dot,
  // shell-more combines update (4) + restart (1) = 5, and 다시 시작 gets its own badge (1).
  await click('tab-accounts');
  await visible(id('setup-panel'));
  await gone('accounts-restart');
  await click('key-toggle');
  await visible(id('key-provider-openai'));
  await click('key-provider-openai');
  await visible(id('key-input'));
  await page.type(id('key-input'), 'sk-test-restart-badge-1234567890');
  await click('key-save');
  await badgeIs('shell-more-badge', 5);
  assert.equal(await page.$eval(id('shell-more'), el => el.title), '더 보기');
  await visible(id('usage-updated'));
  await visible(`${id('accounts-restart')}:enabled`);
  await click('tab-accounts');
  const placement = await page.$eval(id('accounts-restart'), button => {
    const time = document.querySelector('[data-testid="usage-updated"]').getBoundingClientRect();
    const rect = button.getBoundingClientRect();
    return { gap: button.parentElement.getBoundingClientRect().right - rect.right,
      after: rect.left > time.right, offset: Math.abs(rect.top + rect.height / 2 - time.top - time.height / 2) };
  });
  assert.ok(placement.after && placement.gap <= 10 && placement.offset <= 1, JSON.stringify(placement));
  await shot('accounts-restart-320');
  await gone('setup-restart');
  await gone('accounts-attention');
  await click('shell-more');
  await visible(id('shell-menu'));
  await badgeIs('shell-menu-update-badge', 4);
  await badgeIs('shell-menu-restart-badge', 1);
  await shot('shell-menu-update-and-restart-320');
  await click('shell-more');
  await gone('shell-menu');
  await click('accounts-restart');
  await visible(id('knowledge-update-dialog'));
  await click('knowledge-update-later');
  await gone('knowledge-update-dialog');
  await gone('accounts-restart');
  await badgeIs('shell-more-badge', 4);
  await click('tab-chat');
  await visible(`${id('tab-chat')}[aria-selected="true"]`);

  // ---- 4. Work tab: status transition (waiting -> failed), case-insensitive hook failure, failed terminal job ----
  await page.evaluate(() => {
    window.pompMockHost.emit({
      type: 'agentHooks/state',
      payload: {
        requestId: null, root: 'C:\\repo\\Pomp', autoForward: false, forwards: 0, maxForwards: 10, log: [], rules: [],
        runs: [{ id: 'test-run-1', ruleId: 'r1', rule: 'Nightly', trigger: 'schedule', status: 'waiting', at: new Date().toISOString() }],
      },
    });
  });
  await badgeIs('work-badge', 1);
  await click('tab-work');
  await visible(`${id('tab-work')}[aria-selected="true"]`);
  await gone('work-badge');
  await click('tab-chat');
  await visible(`${id('tab-chat')}[aria-selected="true"]`);
  await gone('work-badge');

  await page.evaluate(() => {
    window.pompMockHost.emit({
      type: 'agentHooks/state',
      payload: {
        requestId: null, root: 'C:\\repo\\Pomp', autoForward: false, forwards: 0, maxForwards: 10, log: [], rules: [],
        runs: [{ id: 'test-run-1', ruleId: 'r1', rule: 'Nightly', trigger: 'schedule', status: 'failed', at: new Date().toISOString(), detail: 'Exit 1' }],
      },
    });
    window.pompMockHost.emit({
      type: 'workspace/hooksState',
      payload: {
        root: 'c:\\repo\\pomp', sessionId: '', enabled: true, running: false, attempts: 1, skipped: 0, message: '',
        history: [{ name: 'lint', event: 'ide.saved', path: 'a.cs', status: 'failed', createdUtc: '2026-01-01T00:00:00Z', jobId: 'h-test-1', error: 'Syntax error' }],
      },
    });
    window.pompMockHost.emit({
      type: 'workspace/terminalState',
      payload: {
        paused: false,
        jobs: [
          { id: 'term-1', origin: { sessionId: '' }, root: 'C:\\repo\\Pomp', command: 'dotnet test', state: 'exited', background: true, output: '', truncated: false, exitCode: 1 },
          // Hook-backed job with same id as h-test-1 must NOT double-count, and Chat run_terminal toolCallId must NOT badge Work.
          { id: 'h-test-1', origin: { sessionId: '' }, root: 'C:\\repo\\Pomp', command: 'lint', state: 'exited', background: true, output: '', truncated: false, exitCode: 1 },
          { id: 'chat-term-1', origin: { sessionId: 's1', toolCallId: 'tc-1' }, root: 'C:\\repo\\Pomp', command: 'fail', state: 'exited', background: false, output: '', truncated: false, exitCode: 1 },
        ],
      },
    });
  });
  await badgeIs('work-badge', 3); // run-1:failed + hook lint:failed + standalone terminal term-1:exit 1 (no hook dup, no Chat toolCallId)

  // ---- 5. Agents tab: broken role + failed background job + sub-chip unseen pill ----
  await page.evaluate(() => {
    window.pompMockHost.emit({
      type: 'agents/state',
      payload: {
        root: 'C:\\repo\\Pomp',
        roles: [{ name: 'broken-role', scope: 'project', tools: 'readOnly', editable: false, error: 'Invalid frontmatter' }],
        teams: [],
        diagnostics: [],
        main: { restartRequired: false },
      },
    });
    window.pompMockHost.emit({
      type: 'workspace/backgroundState',
      payload: {
        root: 'C:\\repo\\Pomp', state: 'live', message: '', controlVersion: 0, stopAvailable: false, controlPending: false, controlMessage: '', controlRequestId: '',
        jobs: [{ id: 'bg-fail-1', agent: 'reviewer', description: 'Check PR', status: 'failed' }],
      },
    });
  });
  await badgeIs('agents-badge', 2);
  await click('tab-agents');
  await gone('agents-badge');
  await badgeIs('agents-tab-running-unseen', 1);
  await click('agents-tab-roles');
  await click('agents-tab-running');
  await gone('agents-tab-running-unseen');

  // While the engine list is not read, only this conversation's host workers count, and none of them outlives the connection.
  await click('tab-chat');
  await visible(`${id('tab-chat')}[aria-selected="true"]`);
  const unread = (sessionId, state, ids) => page.evaluate((sessionId, state, ids) => window.pompMockHost.emit({ type: 'workspace/backgroundState', payload: {
    root: 'C:\\repo\\Pomp', sessionId, state, message: '', controlVersion: 0, stopAvailable: false, controlPending: false, controlMessage: '', controlRequestId: '',
    jobs: ids.map(id => ({ id, agent: 'reviewer', description: id, status: 'failed' })) } }), sessionId, state, ids);
  const openId = await page.$eval(id('partner-tab-agent:pomp'), el => el.dataset.sessionId);
  await unread(openId, 'unavailable', ['pomp-failed', 'engine-job']);
  await badgeIs('agents-badge', 1);
  await unread('another-conversation', 'unavailable', ['pomp-a', 'pomp-b']);
  await unread('another-conversation', 'live', ['job-a', 'job-b', 'job-c']);
  await page.evaluate(() => window.pompMockHost.emit({ type: 'session/info', payload: { sessionId: 'badge-probe', workingDirectory: 'C:\\repo\\Pomp', isStreaming: false } }));
  await gone('agents-badge');
  await page.evaluate(sessionId => window.pompMockHost.emit({ type: 'session/info', payload: { sessionId, workingDirectory: 'C:\\repo\\Pomp', isStreaming: false } }), openId);
  await unread(openId, 'unavailable', ['pomp-failed']);
  await badgeIs('agents-badge', 1);
  await page.evaluate(() => {
    for (const state of ['reconnecting', 'running']) window.pompMockHost.emit({ type: 'bridge/state', payload: { state } });
  });
  await gone('agents-badge');
  await unread(openId, 'loading', ['pomp-next-1', 'pomp-next-2']);
  await badgeIs('agents-badge', 2);
  await click('tab-agents');
  await gone('agents-badge');

  // ---- 6. Remote tab: connector error + error activity ----
  await click('tab-chat');
  await visible(`${id('tab-chat')}[aria-selected="true"]`);
  await page.evaluate(() => {
    window.pompMockHost.emit({
      type: 'remote/state',
      payload: {
        connectors: [{
          id: 'conn-1', type: 'telegram', name: 'TG', enabled: true, values: {}, secrets: {}, workspace: null,
          state: 'error', detail: '401 Unauthorized', identity: null,
          lease: { owner: 'this', label: null, since: null, takeoverPending: true },
          access: 'ask', sessionPolicy: 'room', defaultTarget: { kind: 'main', id: null }, routes: [],
          allowDirect: true, allowRooms: false, users: [], rooms: [],
          limits: { tokensPerMessage: 200000, tokensPerDay: 2000000, messagesPerHour: 30, staleMinutes: 10 },
          usage: null, pairing: null,
          capabilities: { buttons: true, edit: true, threads: false, attachments: false, approvals: true, maxMessageLength: 4000, markup: 'markdown' },
          inboundUrl: null,
        }],
        activity: [{ at: '2026-12-19T00:00:00Z', connector: 'conn-1', level: 'error', kind: 'auth', user: null, room: null, text: 'Token rejected' }],
      },
    });
  });
  await badgeIs('remote-badge', 3); // conn error + takeoverPending + error activity
  await shot('tab-badges-320');
  await click('tab-remote');
  await gone('remote-badge');
  // Switch to Remote > Share, emit a new remote error, and verify Messenger chip shows unseen badge until visited.
  await click('remote-tab-share');
  await page.evaluate(() => {
    window.pompMockHost.emit({
      type: 'remote/state',
      payload: {
        connectors: [],
        activity: [{ at: '2026-12-19T00:05:00Z', connector: 'conn-1', level: 'error', kind: 'auth', user: null, room: null, text: 'Rate limited' }],
      },
    });
  });
  await badgeIs('remote-tab-messenger-unseen', 1);
  await click('remote-tab-messenger');
  await gone('remote-tab-messenger-unseen');

  // ---- 7. Chat tab: advisor note + error notice arrive while away ----
  await click('tab-work');
  await visible(`${id('tab-work')}[aria-selected="true"]`);
  await page.evaluate(() => {
    window.pompMockHost.emit({ type: 'chat/advisorNotes', payload: { notes: [{ advisor: 'security', severity: 'concern', note: 'Check auth header' }] } });
    window.pompMockHost.emit({ type: 'chat/notice', payload: { level: 'error', message: 'Background relay failed' } });
  });
  await badgeIs('chat-badge', 2);
  await click('tab-chat');
  await gone('chat-badge');

  // ---- 8. Accounts tab: offline local server triggers red dot ----
  await page.evaluate(() => {
    window.pompMockHost.emit({
      type: 'setup/state',
      payload: {
        providers: [], keys: [],
        localServers: [{ id: 'local-1', name: 'Local', address: 'http://127.0.0.1:9999/v1', api: 'openai-completions', savedUtc: '2026-12-19T00:00:00Z', status: 'offline' }],
        login: { state: 'idle' },
      },
    });
  });
  await visible(id('accounts-attention'));

  assert.deepEqual(errors, []);
  await load('background=ok', 460);
  await click('tab-remote');
  await page.keyboard.press('ArrowRight');
  assert.equal(await page.evaluate(() => document.activeElement.id), 'tab-history', 'Right from Remote opens History before Accounts');
  await visible('#page-history ' + id('history-log'));
  await page.waitForFunction(() => {
    const rows = document.querySelector('[data-testid="history-log"]')?.textContent;
    return rows?.includes('verify-build') && rows.includes('실패 알림');
  }, { timeout: 8000 });
  assert.match(await text('history-log'), /아침 코드 점검/);
  await page.evaluate(() => window.pompMockHost.emit({ type: 'workspace/terminalState', payload: {
    paused: false, jobs: [{ id: 'term-error', origin: { sessionId: 'mock-session' }, root: 'C:\\repo\\Pomp', command: 'dotnet test',
      state: 'exited', background: true, output: '', truncated: false, exitCode: 1 }],
  } }));
  await badgeIs('work-badge', 1); // History has seen the automation and hook failures, not this terminal failure.
  await page.keyboard.press('ArrowRight');
  assert.equal(await page.evaluate(() => document.activeElement.id), 'tab-accounts');
  await page.keyboard.press('ArrowLeft');
  await click('history-tab-team'); await visible('#page-history ' + id('running-row-job-mock-1'));
  await click('tab-work'); await click('work-tab-automation'); await click('automation-open-history');
  await visible('#page-history ' + id('history-clear'));
  await click('history-clear'); await visible(id('history-confirm'));
  await click('history-tab-agent'); await gone('history-confirm');
  await click('history-tab-automation'); await gone('history-confirm');
  assert.match(await text('history-log'), /아침 코드 점검/);
  for (const width of [250, 306, 390, 440, 450, 540]) {
    await page.setViewport({ width, height: 760 });
    assert.ok(await page.$eval('.shell-tabs', bar => [...bar.children].every(tab =>
      tab.scrollWidth <= tab.clientWidth && tab.getBoundingClientRect().right <= bar.getBoundingClientRect().right + 1)), `tab overflow at ${width}px`);
  }
  assert.deepEqual(errors, []);
  await click('history-tab-team'); await visible(id('running-row-job-mock-1'));
  await page.evaluate(() => window.pompMockHost.emit({ type: 'session/info', payload: {
    sessionId: 'acp:history', workingDirectory: 'C:\\repo\\Pomp', isStreaming: false,
  } }));
  await gone('running-row-job-mock-1');
  await click('history-tab-automation');
  // session/info changes the page only. The mock engine still replies for mock-session.
  await page.evaluate(() => window.pompMockHost.emit({ type: 'agentHooks/state', payload: {
    root: 'C:\\repo\\Pomp', sessionId: 'acp:history', autoForward: false, forwards: 0, maxForwards: 10, log: [], rules: [],
    runs: window.pompMockHost.automation.runs,
  } }));
  await visible('#page-history ' + id('history-log'));
  assert.match(await text('history-log'), /아침 코드 점검/);
  assert.doesNotMatch(await text('history-log'), /verify-build/);
  assert.deepEqual(errors, []);
  console.log('PASS: shell badges, status transitions, keyboard navigation, History views, ACP scope, confirmation isolation and narrow tab layout.');
} finally {
  if (browser) await browser.close();
  await server.close();
  await rm(temp, { recursive: true, force: true });
}
