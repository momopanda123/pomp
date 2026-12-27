// Real WebUI in Edge against the disposable development host. No workspace or engine required.
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const webui = path.join(root, 'src/Pomp.WebUI');
const screenshots = path.join(root, 'artifacts/screenshots');
const puppeteer = createRequire(path.join(root, '.agents/webui/tools/package.json'))('puppeteer-core');
const { createServer } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-task-history-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
let browser;
try {
  await server.listen(); await mkdir(screenshots, { recursive: true });
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run', '--disable-background-networking'] });
  const page = await browser.newPage(); const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  page.setDefaultTimeout(10000); page.setDefaultNavigationTimeout(30000);
  await page.setViewport({ width: 306, height: 780 });
  const id = key => `[data-testid="${key}"]`;
  const visible = key => page.waitForSelector(id(key), { visible: true });
  const gone = key => page.waitForSelector(id(key), { hidden: true });
  const click = async key => (await page.waitForSelector(`${id(key)}:enabled`, { visible: true })).click();
  const text = key => page.$eval(id(key), el => el.textContent);
  const historyOffset = key => page.evaluate(selector => {
    const row = document.querySelector(selector);
    return row ? row.getBoundingClientRect().top - document.querySelector('[data-testid="history-scroll"]').getBoundingClientRect().top : null;
  }, id(key));
  const shot = async name => {
    assert.ok(await page.$eval(id('history-panel'), el => el.scrollWidth <= el.clientWidth && [...el.querySelectorAll('input,button')].every(item => item.getBoundingClientRect().right <= innerWidth)));
    if (name === 'delete' || name === 'clear') {
      const tops = await page.$$eval(`${id('history-confirm')} button`, buttons => buttons.map(button => button.getBoundingClientRect().top));
      assert.equal(tops[0], tops[1], 'cancel and confirm stay together at narrow widths');
    }
    await page.screenshot({ path: path.join(screenshots, `task-history-${name}-narrow-ko.png`) });
  };
  const open = async (background = 'ok') => {
    await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=ko-KR&autosend=0&speed=3&advisors=populated&background=${background}`);
    await page.waitForSelector(`${id('composer-input')}:enabled`, { visible: true, timeout: 30000 });
    await click('tab-agents'); await click('agents-tab-running'); await visible('running-row-job-mock-1');
  };
  const changes = () => page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'workspace/background' && m.payload.action !== 'refresh').map(m => m.payload));
  const scope = { root: 'C:\\repo\\Pomp', sessionId: 'mock-session', state: 'live' };
  const emit = (jobs, extra = {}) => page.evaluate(payload => window.pompMockHost.emit({ type: 'workspace/backgroundState', payload }), { ...scope, message: '', jobs, ...extra });
  const active = { id: 'implement', agent: 'implementer', description: '핵심 모듈 구현', status: 'running' };
  const finished = { id: 'design', agent: 'architect', description: '인터페이스 설계', status: 'completed' };
  const failed = { id: 'check', agent: 'tester', description: '통합 테스트 실행', status: 'failed' };
  const cancelled = { id: 'review', agent: 'reviewer', description: '코드 검토', status: 'cancelled' };
  await open();
  await emit([active, finished, failed, cancelled]); await visible('running-delete-design');
  assert.equal(await page.$(id('running-delete-implement')), null);
  await shot('list');
  await click('running-delete-design'); await visible('history-confirm');
  assert.match(await text('history-confirm'), /인터페이스 설계/);
  await shot('delete'); await page.keyboard.press('Escape'); await gone('history-confirm');
  await page.waitForSelector(`${id('running-delete-design')}:focus`);
  await click('history-clear'); await click('history-cancel'); assert.deepEqual(await changes(), []);
  await click('running-delete-design'); await click('history-confirm-yes'); await gone('running-row-design');
  const [deletion] = await changes(); assert.ok(deletion.requestId);
  assert.deepEqual(deletion, { ...scope, action: 'delete', id: 'design', requestId: deletion.requestId });
  await click('tab-agents'); await click('agents-tab-running'); await visible('running-row-check');
  assert.equal(await page.$(id('running-row-design')), null);
  assert.deepEqual(await page.$$eval('[data-testid^="running-row-"]', rows => rows.map(r => r.dataset.testid).sort()),
    ['running-row-check', 'running-row-implement', 'running-row-review']);

  // Only one row matches. Others extend beyond the viewport, and an unrecognized live status must survive.
  const unknown = { ...active, id: 'unknown', status: 'transitioning', description: '상태 확인' };
  const more = Array.from({ length: 20 }, (_, i) => ({ ...cancelled, id: `extra-${i}`, status: i % 2 ? 'error' : 'stopped' }));
  await emit([active, unknown, failed, cancelled, ...more]); await visible('running-row-unknown');
  assert.equal(await page.$(id('running-delete-unknown')), null);
  await page.focus(id('history-search')); await page.keyboard.sendCharacter('통합 테스트'); await gone('running-row-review');
  const blank = async () => {
    await page.waitForFunction(() => !document.querySelector('[data-testid="history-log"]')?.childElementCount);
    assert.equal((await text('history-scroll')).trim(), '');
    assert.ok(await page.$eval(id('history-clear'), el => el.disabled));
  };
  assert.equal(await page.$$eval('[data-testid^="running-row-"]', rows => rows.length), 1); await click('history-clear');
  assert.match(await text('history-confirm'), /1건/); await shot('clear');
  await click('history-confirm-yes'); await blank();
  const [, clear] = await changes(); assert.ok(clear.requestId && clear.requestId !== deletion.requestId);
  assert.deepEqual(clear, { ...scope, action: 'clear', ids: ['check'], requestId: clear.requestId });
  await click('tab-agents'); await click('agents-tab-running'); await visible('running-row-implement');
  await visible('running-row-unknown'); await visible('running-row-review'); await visible('running-row-extra-19');
  await click('history-clear'); await click('history-confirm-yes'); await gone('running-row-review');
  assert.equal(await page.$$eval('[data-testid^="running-row-"]', rows => rows.length), 2);
  assert.ok(await page.$eval(id('history-clear'), el => el.disabled));

  // A disconnect must invalidate even a clear confirmation. A cold archive may have no session ID.
  await emit([active, finished]); await click('history-clear'); await visible('history-confirm');
  await emit([active, finished], { state: 'archived', sessionId: '' }); await gone('history-confirm');
  await visible('running-delete-implement'); assert.equal((await changes()).length, 3);
  await click('history-clear'); assert.match(await text('history-confirm'), /보관 기록.*2건/);
  await click('history-confirm-yes'); await blank();
  const archived = (await changes()).at(-1); assert.equal(archived.state, 'archived'); assert.equal(archived.sessionId, '');
  await shot('empty');

  await open('error'); await emit([finished], { controlPending: true }); await visible('running-delete-design');
  assert.ok(await page.$eval(id('running-delete-design'), el => el.disabled));
  await emit([finished]); await click('running-delete-design'); await click('history-confirm-yes');
  await visible('running-control-message'); assert.match(await text('running-control-message'), /삭제하지 못했어요/);
  await page.waitForSelector(`${id('running-delete-design')}:enabled`); await visible('running-row-design');
  await open(); await click('history-tab-all');
  assert.deepEqual(await page.$$eval('#page-history .work-chip', buttons => buttons.map(b => b.firstChild.textContent)),
    ['전체', '대화', '에이전트', '팀', '조언자', '워크플로', '자동화', '원격']);
  await click('history-tab-advisor');
  await page.waitForFunction(() => document.querySelector('[data-testid="history-log"]')?.textContent.includes('Parser.Next'));
  await click('history-tab-all');
  await page.evaluate(({ root, sessionId }) => {
    const at = minute => new Date(2026, 6, 10, 15, minute, 45).toISOString();
    const emit = (type, payload) => window.pompMockHost.emit({ type, payload });
    emit('agents/historyState', { entries: [{ id: 'request', sessionId, status: 'completed', target: { kind: 'team', id: 'team', title: 'QA' },
      startedAt: at(7), text: 'fixture team request', members: [] }], truncated: false });
    emit('workspace/backgroundState', { root, sessionId, state: 'live', message: '', jobs: [
      { id: 'old', agent: 'developer', description: 'fixture active job', status: 'running', lastUpdate: Date.parse(at(3)) },
      { id: 'new', agent: 'developer', description: 'fixture completed job', status: 'completed', lastUpdate: Date.parse(at(6)) },
    ] });
    emit('agentHooks/state', { root, sessionId, rules: [], log: [], runs: [
      { id: 'auto', ruleId: 'a', rule: 'fixture automation', trigger: 'schedule', status: 'failed', at: at(4) },
      { id: 'flow', ruleId: 'deleted', workflowId: 'w', rule: 'fixture linked workflow', trigger: 'schedule', status: 'done', at: at(5),
        sessionId: 'deleted-session', detail: 'Saved workflow result' },
      { id: 'legacy', ruleId: 'workflow:w', rule: 'fixture direct workflow', trigger: 'manual', status: 'done', at: at(2) },
    ] });
    emit('remote/state', { connectors: [], activity: [{ at: at(1), connector: 'remote', kind: 'command', level: 'info', text: 'fixture remote' }] });
  }, scope);
  const fill = async (key, value) => page.$eval(id(key), (input, value) => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(input, value);
    input.dispatchEvent(new Event('input', { bubbles: true }));
  }, value);
  await fill('history-search', 'FIXTURE');
  const times = () => page.$$eval('#page-history time', rows => rows.map(row => new Date(row.dateTime).getMinutes()));
  await visible('running-row-old');
  assert.deepEqual(await times(), [7, 6, 5, 4, 3, 2, 1], 'active jobs must not float above newer events');
  // An old/deleted session ID does not make a conversation available. Details belong to the log itself (no extra action buttons).
  assert.equal(await page.$(id('history-open-run:flow')), null);
  const teamMeta = await page.$eval(`${id('history-row-request:request')} .history-meta`, el => {
    const [badge, source] = el.children;
    const b = badge?.getBoundingClientRect();
    const s = source?.getBoundingClientRect();
    return {
      count: el.children.length,
      firstIsBadge: badge?.classList.contains('ui-badge') ?? false,
      badgeText: badge?.textContent?.trim() ?? '',
      sourceText: source?.textContent?.trim() ?? '',
      sameLine: !!b && !!s && Math.abs(b.top - s.top) < 6 && b.right <= s.left + 1,
    };
  });
  assert.deepEqual(teamMeta, { count: 2, firstIsBadge: true, badgeText: '완료', sourceText: '팀 · QA', sameLine: true });
  const workflowRow = id('history-row-run:flow');
  await page.click(`${workflowRow} .history-summary`);
  await page.waitForSelector(`${workflowRow} .history-detail`, { visible: true });
  assert.equal(await page.$(`${workflowRow} .history-detail button`), null, 'history detail must not render extra action buttons');
  assert.match(await text('history-row-run:flow'), /Saved workflow result/);
  await shot('detail');
  await page.click(`${workflowRow} .history-summary`);
  await page.waitForSelector(`${workflowRow} .history-detail`, { hidden: true });
  assert.equal(await page.evaluate(() => window.pompMockHost.sent.some(m => m.type === 'session/history' && m.payload.action === 'switch')), false);
  assert.ok(await page.$$eval('#page-history time', clocks => clocks.every(clock =>
    clock.getBoundingClientRect().right <= clock.nextElementSibling.getBoundingClientRect().left + 1)));
  for (const [view, expected] of Object.entries({ agent: [6, 3], team: [7], workflow: [5, 2], automation: [4], remote: [1] })) {
    await click(`history-tab-${view}`); assert.deepEqual(await times(), expected, view);
  }
  await click('history-tab-all'); await click('history-filter');
  await fill('history-from', '2026-07-10T15:03'); await fill('history-to', '2026-07-10T15:05');
  assert.deepEqual(await times(), [5, 4, 3], 'end minute includes the last second');
  await page.select(id('history-status'), 'failed'); assert.deepEqual(await times(), [4]);
  await fill('history-from', '2026-07-10T15:06'); await visible('history-range-error'); assert.deepEqual(await times(), []);
  await click('history-reset'); await fill('history-search', ''); await click('history-tab-agent');
  const jobStart = Date.now();
  const jobRows = Array.from({ length: 130 }, (_, n) => ({ ...finished, id: `job-${n}`, lastUpdate: jobStart - n * 60000 }));
  await emit(jobRows);
  await fill('history-search', 'job-'); await page.select(id('history-status'), 'done');
  await visible('running-row-job-0');
  assert.equal(await page.$(id('running-row-job-129')), null);
  assert.equal(await page.$('#page-history .ui-pager'), null);
  for (let step = 0; step < 10 && !await page.$(id('running-row-job-129')); step++) {
    const before = await page.$eval(id('history-log'), el => el.children.length);
    await page.$eval(id('history-scroll'), el => { el.scrollTop = el.scrollHeight; });
    await page.waitForFunction(before => document.querySelector('[data-testid="history-log"]').children.length > before, {}, before);
  }
  await visible('running-row-job-129');
  assert.deepEqual(await page.$$eval('[data-testid^="running-row-job-"]', rows => rows.map(r => r.dataset.testid)),
    Array.from({ length: 130 }, (_, n) => `running-row-job-${n}`));
  // Returning from the current chat must find the clicked row beyond the initial batch, even if the feed
  // arrives late and new records have pushed it beyond the number of rows previously rendered.
  await page.$eval(id('running-row-job-94'), row => row.scrollIntoView({ block: 'center' }));
  const jobOffset = await historyOffset('running-row-job-94');
  await click('history-open-job:job-94');
  await page.waitForSelector(`${id('tab-chat')}[aria-selected="true"]`);
  await emit([]);
  await click('tab-history'); await visible('history-panel');
  const arrivals = Array.from({ length: 75 }, (_, n) => ({ ...finished, id: `job-new-${n}`, lastUpdate: jobStart + (75 - n) * 60000 }));
  await emit([...arrivals, ...jobRows]);
  await visible('running-row-job-new-0');
  const restored = await historyOffset('running-row-job-94');
  assert.ok(restored !== null && Math.abs(restored - jobOffset) <= 2,
    `History should restore the opened job at ${jobOffset}px after delayed data, got ${restored}`);
  assert.equal(await page.$eval(id('history-search'), input => input.value), 'job-');
  assert.equal(await page.$eval(id('history-status'), input => input.value), 'done');
  await visible('history-status');
  await page.$eval(id('history-scroll'), el => { el.scrollTop = 0; });
  await page.waitForFunction(() => document.querySelector('[data-testid="running-row-job-new-0"]').getBoundingClientRect().top > 0);
  await emit([{ ...finished, id: 'job-newest', lastUpdate: jobStart + 80 * 60000 }, ...arrivals, ...jobRows]);
  await visible('running-row-job-newest');
  assert.ok(await page.$eval(id('history-scroll'), el => el.scrollTop < el.clientHeight), 'refresh must not undo a manual scroll');
  await fill('history-search', 'job-129');
  assert.deepEqual(await page.$$eval('[data-testid^="running-row-job-"]', rows => rows.map(r => r.dataset.testid)), ['running-row-job-129']);
  await shot('filtered');
  await open(); await click('history-tab-all');
  await page.waitForFunction(() => document.querySelector('[data-testid="history-log"]')?.textContent.includes('Parser.Next'));
  for (const view of ['all', 'session', 'agent', 'team', 'advisor', 'workflow', 'automation', 'remote']) {
    await click(`history-tab-${view}`);
    assert.deepEqual(await page.$$eval('#page-history .ui-toolbar button', buttons => buttons.filter(b => /제거|삭제|지우기/.test(b.textContent + b.title)).map(b => b.textContent.trim())), ['제거'], view);
    if (view === 'workflow') await blank();
    else if (view === 'session') {
      assert.ok(await page.$eval(id('history-clear'), el => el.disabled), 'saved conversations are never bulk-removed');
    } else {
      await click('history-clear'); await visible('history-confirm');
      assert.doesNotMatch(await text('history-confirm'), /까요|없어요|[?]/);
      await page.keyboard.press('Escape'); await gone('history-confirm');
      await page.waitForSelector(`${id('history-clear')}:focus`);
    }
  }
  const clearSelection = async () => { await click('history-clear'); await click('history-confirm-yes'); };
  await fill('history-search', '/status'); await clearSelection(); await blank();
  await fill('history-search', ''); assert.match(await text('history-log'), /47700/);
  await click('history-tab-advisor'); await fill('history-search', 'Parser.Next'); await clearSelection(); await blank();
  await fill('history-search', ''); assert.match(await text('history-log'), /Parser.ReadAll/);
  await click('history-tab-agent'); await clearSelection(); await blank();
  await click('history-tab-team'); await visible('running-row-job-mock-1');
  await clearSelection(); await gone('running-row-job-mock-1'); await visible('running-row-job-mock-2');
  await visible('history-row-request:history-feature'); // pinned
  await page.evaluate(() => {
    const { automation } = window.pompMockHost;
    automation.runs.push({ id: 'wf', ruleId: 'workflow:review', rule: 'WF 1', trigger: 'manual', at: '2026-10-19T00:00:00Z', status: 'done' });
    automation.push();
  });
  await click('history-tab-workflow'); await visible('history-row-run:wf'); await clearSelection(); await blank();
  await click('history-tab-automation'); assert.match(await text('history-log'), /아침 코드 점검/);
  await fill('history-search', 'verify-build'); await click('history-clear');
  await fill('history-search', ''); await gone('history-confirm');
  await fill('history-search', 'verify-build'); await clearSelection(); await blank();
  await fill('history-search', ''); assert.match(await text('history-log'), /format-on-save/);
  await click('history-tab-session');
  const savedSessionCount = await page.$$eval('[data-testid^="history-row-session:"]', rows => rows.length);
  assert.ok(savedSessionCount >= 2, 'workspace conversations appear in History > Conversations');
  await click('history-tab-all'); await click('history-clear');
  await page.evaluate(() => {
    const { automation } = window.pompMockHost;
    automation.runs.unshift({ id: 'newest', ruleId: 'a', rule: 'New arrival', trigger: 'manual', at: new Date().toISOString(), status: 'done' });
    automation.push();
  });
  await click('history-confirm-yes');
  await page.waitForFunction(expected => document.querySelector('[data-testid="history-log"]')?.childElementCount === expected, {}, 4 + savedSessionCount);
  await visible('history-row-run:newest'); await visible('history-row-run:run-4');
  await visible('running-row-job-mock-2'); await visible('history-row-request:history-feature');
  await click('tab-chat'); await click('tab-history'); await click('history-tab-advisor'); await blank();
  await click('history-tab-remote'); await blank();

  // Row buttons: Open directly to the left of Remove, concise tooltips with no sentence descriptions, no extra detail buttons.
  await open(); await click('history-tab-session');
  const firstSessionRow = await page.$eval('[data-testid^="history-row-session:"]', el => el.dataset.testid);
  const rowButtons = await page.$$eval(`${id(firstSessionRow)} .ui-actions button`, buttons =>
    buttons.map(b => ({ testid: b.dataset.testid, title: b.title, label: b.getAttribute('aria-label') })));
  assert.ok(rowButtons.length >= 1 && rowButtons[0].title === '열기' && rowButtons[0].label === '열기', `expected plain '열기' tooltip, got ${JSON.stringify(rowButtons)}`);
  if (rowButtons.length > 1) {
    assert.equal(rowButtons[1].title, '제거');
    assert.equal(rowButtons[1].label, '제거');
  }
  const otherSessionOpen = await page.$$eval('[data-testid^="history-open-session:"]', buttons => {
    const other = buttons.find(b => !b.closest('.history-row')?.textContent?.includes('현재'));
    return other?.dataset.testid ?? null;
  });
  assert.ok(otherSessionOpen, 'a non-current saved conversation exposes an Open button');
  await click(otherSessionOpen);
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'session/history' && m.payload.action === 'switch'));
  await page.waitForSelector(`${id('tab-chat')}[aria-selected="true"]`);
  await page.waitForFunction(() => !document.querySelector('[data-testid="partner-tabs"]')?.textContent?.includes('(2)'));
  const pompTabs = await page.$$eval('[data-testid="partner-tabs"] [role="tab"]', tabs => tabs.map(t => t.textContent?.trim() ?? ''));
  assert.equal(pompTabs.filter(label => label.startsWith('POMP')).length, 1, `expected a single POMP tab, got: ${pompTabs.join(', ')}`);

  // Opening a middle turn from History centers that turn in the transcript with earlier turns above and later turns below.
  await open();
  await page.evaluate(({ sessionId }) => {
    const emit = (type, payload) => window.pompMockHost.emit({ type, payload });
    emit('chat/replayBegin', { truncated: false });
    const base = Date.UTC(2026, 9, 10, 9, 0, 0);
    for (let i = 1; i <= 14; i++) {
      const promptId = `restored-turn-${i}`;
      emit('chat/turnStarted', { promptId, main: true, text: `Turn ${i}: check module ${i} behavior`, timestamp: base + i * 60000 });
      const msgId = `restored-msg-${i}`;
      emit('chat/assistantStart', { messageId: msgId, timestamp: base + i * 60000 + 5000 });
      emit('chat/assistantDelta', { messageId: msgId, kind: 'text', delta: `Answer ${i}.\n` + 'Details line for vertical scroll coverage.\n'.repeat(6) });
      emit('chat/assistantEnd', { messageId: msgId, stopReason: 'stop' });
      emit('chat/turnEnd', { promptId, status: 'completed' });
    }
    emit('chat/replayEnd', {});
    emit('agents/historyState', {
      entries: [{
        id: 'req-middle', sessionId, status: 'completed',
        target: { kind: 'agent', id: 'developer', title: 'Developer' },
        startedAt: new Date(base + 7 * 60000).toISOString(),
        text: 'Turn 7: check module 7 behavior', members: [],
      }, {
        id: 'req-owner', sessionId, status: 'completed', promptId: 'live-owner',
        target: { kind: 'agent', id: 'developer', title: 'Developer' },
        startedAt: new Date(base + 3 * 60000).toISOString(),
        text: 'Turn 3: check module 3 behavior', members: [{ jobId: 'late-finish', agent: 'developer', status: 'completed', toolCount: 1 }],
      }],
      truncated: false,
    });
  }, scope);
  await click('tab-history'); await click('history-tab-agent');
  await visible('history-open-request:req-middle');
  assert.equal(await page.$eval(id('history-open-request:req-middle'), el => el.title), '열기');
  assert.equal(await page.$eval(id('history-delete-request:req-middle'), el => el.title), '제거');
  await click('history-open-request:req-middle');
  await page.waitForSelector(`${id('tab-chat')}[aria-selected="true"]`);
  await page.waitForSelector('.jump-highlight > *', { visible: true });
  const scrollState = await page.evaluate(() => {
    const scroller = document.querySelector('.transcript');
    const hit = document.querySelector('.jump-highlight > *');
    if (!scroller || !hit) return null;
    const s = scroller.getBoundingClientRect();
    const h = hit.getBoundingClientRect();
    return {
      scrollTop: scroller.scrollTop,
      scrollHeight: scroller.scrollHeight,
      clientHeight: scroller.clientHeight,
      hitText: hit.textContent?.trim() ?? '',
      visibleInViewport: h.top >= s.top - 4 && h.bottom <= s.bottom + 4,
    };
  });
  assert.ok(scrollState, 'transcript and highlighted turn must exist');
  assert.match(scrollState.hitText, /Turn 7: check module 7 behavior/);
  assert.ok(scrollState.visibleInViewport, `expected Turn 7 inside viewport: ${JSON.stringify(scrollState)}`);
  assert.ok(scrollState.scrollTop > 40, `expected earlier turns scrollable above (scrollTop=${scrollState.scrollTop})`);
  assert.ok(scrollState.scrollTop + scrollState.clientHeight < scrollState.scrollHeight - 40,
    `expected later turns scrollable below: ${JSON.stringify(scrollState)}`);

  // The engine gives restored turns new prompt IDs. A long-running member finished during turn 12 but belongs to turn 3.
  await emit([{ ...finished, id: 'late-finish', promptId: 'live-owner', lastUpdate: Date.UTC(2026, 9, 10, 9, 12) }]);
  await page.evaluate(() => {
    const bridge = window.chrome.webview, post = bridge.postMessage.bind(bridge);
    bridge.postMessage = frame => {
      if (frame.type !== 'agents/history' || frame.payload.action !== 'refresh') post(frame);
    };
  });
  await click('tab-history'); await click('history-tab-agent');
  await click('history-open-job:late-finish');
  await page.waitForFunction(() => document.querySelector('.jump-highlight .user-text')?.textContent.includes('Turn 3:'));
  await click('tab-history'); await click('history-tab-workflow');
  await page.evaluate(({ root, sessionId }) => window.pompMockHost.emit({ type: 'agentHooks/state', payload: {
    root, sessionId, rules: [], log: [], runs: [{ id: 'linked-run', ruleId: 'workflow:a', sessionId, rule: 'linked run',
      trigger: 'manual', status: 'done', at: new Date(Date.UTC(2026, 9, 10, 9, 5)).toISOString() }],
  } }), scope);
  await click('history-open-run:linked-run');
  await page.waitForFunction(() => document.querySelector('.jump-highlight .user-text')?.textContent.includes('Turn 5:'));
  await click('tab-history'); await click('history-tab-advisor');
  await page.evaluate(() => window.pompMockHost.emit({ type: 'chat/advisorNotes', payload: {
    notes: [{ advisor: 'review', severity: 'nit', note: 'Rename `tmp` in `Parser.Next` to say what it holds.' }],
  } }));
  const noteOpen = await page.waitForFunction(() =>
    [...document.querySelectorAll('.history-row')].find(row => row.textContent.includes('Parser.Next'))?.querySelector('[data-testid^="history-open-note:"]')?.dataset.testid);
  await click(await noteOpen.jsonValue());
  await page.waitForFunction(() => document.querySelector('.jump-highlight')?.textContent.includes('Parser.Next'));
  assert.equal(await page.evaluate(() => window.pompMockHost.sent.some(m => m.type === 'chat/send' ||
    (m.type === 'agentHooks/command' && m.payload.action === 'runWorkflow') || (m.type === 'agents/history' && m.payload.action === 'rerun'))), false);
  // Opening a relayed request navigates to targetSessionId (not the sender tab), sends ZERO chat/send or rerun commands,
  // leaves composer empty, and matches prompts wrapped in host routing briefs without colliding with similar text.
  await open();
  await page.evaluate(({ root, sessionId }) => {
    const emit = (type, payload) => window.pompMockHost.emit({ type, payload });
    const targetSession = 'target-team-session';
    const base = Date.UTC(2026, 11, 8, 12, 0, 0);
    // The fixture owns this tab. Do not let the mock reject it before the controlled acknowledgement below.
    const bridge = window.chrome.webview, post = bridge.postMessage.bind(bridge);
    bridge.postMessage = frame => {
      if (frame.type === 'conversation/tab' && frame.payload.sessionId === targetSession) window.pompMockHost.sent.push(frame);
      else post(frame);
    };
    emit('conversation/tabsState', {
      root,
      sessionId,
      partner: { kind: 'agent', id: 'pomp' },
      plans: [],
      tabs: [
        { sessionId, partner: { kind: 'agent', id: 'pomp' }, title: 'POMP' },
        { sessionId: targetSession, partner: { kind: 'team', id: 'feature-dev' }, title: '기능 개발팀' },
      ],
      backgroundSessions: [],
    });
    emit('agents/historyState', {
      entries: [{
        id: 'req-relayed',
        sessionId,
        targetSessionId: targetSession,
        promptId: 'relay-ca1f1c21',
        status: 'completed',
        target: { kind: 'team', id: 'feature-dev', title: '기능 개발팀' },
        startedAt: new Date(base + 7 * 60000).toISOString(),
        text: '흠',
        members: [],
      }],
      truncated: false,
    });
  }, scope);
  const sentBeforeRelayOpen = await page.evaluate(() => window.pompMockHost.sent.length);
  await click('tab-history'); await click('history-tab-team');
  await visible('history-open-request:req-relayed');
  await click('history-open-request:req-relayed');
  await page.waitForSelector(`${id('tab-chat')}[aria-selected="true"]`);
  await page.waitForFunction(start => window.pompMockHost.sent.slice(start).some(m => m.type === 'conversation/tab' && m.payload.action === 'activate'), {}, sentBeforeRelayOpen);
  const relayOpenSent = await page.evaluate(start => window.pompMockHost.sent.slice(start), sentBeforeRelayOpen);
  assert.ok(relayOpenSent.some(m => m.type === 'conversation/tab' && m.payload.action === 'activate' && m.payload.sessionId === 'target-team-session'),
    `expected activation of target-team-session, got ${JSON.stringify(relayOpenSent)}`);
  assert.equal(relayOpenSent.some(m => m.type === 'chat/send'), false, 'Open must never send a new chat message');
  assert.equal(relayOpenSent.some(m => m.type === 'agents/history' && m.payload.action === 'rerun'), false, 'Open must never rerun a history entry');
  assert.equal(await page.$eval(id('composer-input'), el => el.textContent?.trim() ?? ''), '', 'Open must leave composer empty');

  // Simulate host completing activation and replaying target-team-session with routing-brief-wrapped turns ("흠..?" vs "흠").
  await page.evaluate(({ root }) => {
    const emit = (type, payload) => window.pompMockHost.emit({ type, payload });
    const targetSession = 'target-team-session';
    const activateReq = window.pompMockHost.sent.findLast(m => m.type === 'conversation/tab' && m.payload.action === 'activate');
    const base = Date.UTC(2026, 11, 8, 12, 0, 0);
    emit('session/newResult', { requestId: activateReq?.payload?.requestId, status: 'completed' });
    emit('session/info', { sessionId: targetSession, workingDirectory: root, isStreaming: false, recoveryStatus: 'ready' });
    emit('conversation/tabsState', {
      root,
      sessionId: targetSession,
      partner: { kind: 'team', id: 'feature-dev' },
      title: '기능 개발팀',
      plans: [],
      tabs: [
        { sessionId: 'mock-session', partner: { kind: 'agent', id: 'pomp' }, title: 'POMP' },
        { sessionId: targetSession, partner: { kind: 'team', id: 'feature-dev' }, title: '기능 개발팀' },
      ],
      backgroundSessions: [],
    });
    emit('chat/replayBegin', { truncated: false });
    for (let i = 1; i <= 14; i++) {
      const promptId = `restored-team-${i}`;
      const body = i === 4 ? '흠..?' : i === 7 ? '흠' : `팀 요청 ${i}`;
      const text = `<!-- pomp-team:feature-dev -->\n# Team Coordination: feature-dev\n<!-- /pomp-team -->\n\n${body}`;
      emit('chat/turnStarted', { promptId, team: 'feature-dev', text, timestamp: base + i * 60000 });
      emit('chat/teamMessage', {
        id: `tm-${i}`, teamId: 'feature-dev', from: 'ScoutOne', fromRole: 'scout', to: 'lead',
        text: `팀 답변 ${i}\n` + '스크롤 확인용 상세 내용.\n'.repeat(6), messageKind: 'result', timestamp: base + i * 60000 + 5000,
      });
      emit('chat/turnEnd', { promptId, status: 'completed' });
    }
    emit('chat/replayEnd', {});
  }, scope);
  await page.waitForSelector('.jump-highlight > *', { visible: true });
  const teamJump = await page.evaluate(() => {
    const scroller = document.querySelector('.transcript');
    const hit = document.querySelector('.jump-highlight > *');
    if (!scroller || !hit) return null;
    const s = scroller.getBoundingClientRect();
    const h = hit.getBoundingClientRect();
    return {
      scrollTop: scroller.scrollTop,
      scrollHeight: scroller.scrollHeight,
      clientHeight: scroller.clientHeight,
      hitText: hit.textContent?.trim() ?? '',
      bodyText: [...hit.querySelectorAll('.user-text')].map(el => el.textContent?.trim() ?? '').join('\n'),
      visibleInViewport: h.top >= s.top - 4 && h.bottom <= s.bottom + 4,
    };
  });
  // The team's closing answer is part of its chat; the coordinator's narration between tool calls and its reasoning are not.
  await page.evaluate(() => {
    const emit = (type, payload) => window.pompMockHost.emit({ type, payload });
    const say = (messageId, stopReason, text) => {
      emit('chat/assistantStart', { messageId });
      emit('chat/assistantDelta', { messageId, kind: 'thinking', delta: 'coordinator reasoning' });
      emit('chat/assistantDelta', { messageId, kind: 'text', delta: text });
      emit('chat/assistantEnd', { messageId, stopReason });
    };
    emit('chat/turnStarted', { promptId: 'team-final', team: 'feature-dev', text: 'team final request' });
    say('team-step', 'toolUse', 'coordinator narration');
    emit('chat/teamMessage', { id: 'tm-final', teamId: 'feature-dev', from: 'ScoutOne', fromRole: 'scout', to: 'lead', text: 'member report', messageKind: 'result' });
    say('team-end', 'stop', 'team closing answer');
    emit('chat/turnEnd', { promptId: 'team-final', status: 'completed' });
    emit('chat/turnStarted', { promptId: 'team-acp', team: 'feature-dev', text: 'team acp request' });
    say('acp-step', 'end_turn', 'coordinator narration');
    say('acp-end', 'end_turn', 'acp closing answer');
    emit('chat/turnEnd', { promptId: 'team-acp', status: 'completed' });
  });
  await page.waitForFunction(() => document.querySelector('.transcript')?.textContent.includes('acp closing answer'));
  const teamText = await page.$eval('.transcript', el => el.textContent);
  assert.ok(teamText.indexOf('member report') < teamText.indexOf('team closing answer'), 'the closing answer follows the member reports');
  assert.doesNotMatch(teamText, /coordinator (narration|reasoning)/);
  assert.ok(teamText.includes('team closing answer'), 'the next request keeps the earlier answer');
  assert.ok(teamJump, 'team transcript and highlighted turn must exist');
  assert.equal(teamJump.bodyText, '흠', `expected exact "흠" body, got ${JSON.stringify(teamJump)}`);
  assert.doesNotMatch(teamJump.hitText, /흠\.\.\?/);
  assert.ok(teamJump.visibleInViewport, `expected exact "흠" turn inside viewport: ${JSON.stringify(teamJump)}`);
  assert.ok(teamJump.scrollTop > 40, `expected earlier team turns scrollable above (scrollTop=${teamJump.scrollTop})`);
  assert.ok(teamJump.scrollTop + teamJump.clientHeight < teamJump.scrollHeight - 40,
    `expected later team turns scrollable below: ${JSON.stringify(teamJump)}`);

  // Opening a historical session of a retired/deleted team keeps its tab visible, active and closable in PartnerPicker,
  // and opening an older session past page 1 of an already-open partner tab aligns the SessionHistory combo to that page and scrolls li.current into view.
  await open();
  await click('tab-chat');
  await page.evaluate(({ root }) => {
    const emit = (type, payload) => window.pompMockHost.emit({ type, payload });
    const base = Date.UTC(2026, 11, 22, 10, 0, 0);
    const pompEntries = Array.from({ length: 24 }, (_, idx) => ({
      id: `pomp-handle-${idx}`,
      sessionId: idx === 0 ? 'mock-session' : `pomp-old-${idx}`,
      title: idx === 0 ? '현재 POMP 대화' : `오래된 POMP 세션 ${idx}`,
      modifiedUtc: new Date(base - idx * 60000).toISOString(),
      messageCount: 4,
      current: idx === 0,
      partner: { kind: 'agent', id: 'pomp' },
    }));
    const retiredEntry = {
      id: 'retired-handle-1',
      sessionId: 'retired-team-session',
      title: '삭제된 팀 t1 대화',
      modifiedUtc: new Date(base - 30 * 60000).toISOString(),
      messageCount: 6,
      current: false,
      partner: { kind: 'team', id: 't-retired' },
    };
    const devEntry = {
      id: 'dev-handle-1',
      sessionId: 'dev-cold-session',
      title: '개발자 콜드 세션 제목',
      modifiedUtc: new Date(base - 25 * 60000).toISOString(),
      messageCount: 2,
      current: false,
      partner: { kind: 'agent', id: 'developer' },
    };
    const allEntries = [...pompEntries, devEntry, retiredEntry];
    let currentSessionId = 'mock-session';
    let openTabs = [
      { sessionId: 'dev-cold-session', partner: { kind: 'agent', id: 'developer' }, title: 'Developer' },
      { sessionId: 'mock-session', partner: { kind: 'agent', id: 'pomp' }, title: 'POMP' },
      { sessionId: 'retired-team-session', partner: { kind: 'team', id: 't-retired' }, title: 't-retired' },
    ];
    const publishHistory = requestId => emit('session/historyState', {
      requestId,
      root,
      current: { sessionId: currentSessionId },
      entries: allEntries.map(entry => ({ ...entry, current: entry.sessionId === currentSessionId })),
    });
    const publishTabs = () => {
      const activeRow = openTabs.find(t => t.sessionId === currentSessionId) ?? openTabs[0];
      emit('conversation/tabsState', {
        root,
        sessionId: currentSessionId,
        partner: activeRow.partner,
        title: activeRow.title,
        plans: [],
        tabs: openTabs,
        backgroundSessions: [],
      });
    };
    const bridge = window.chrome.webview;
    const origPost = bridge.postMessage.bind(bridge);
    let delayNextActivate = true;
    bridge.postMessage = frame => {
      window.pompMockHost.sent.push(frame);
      if (frame.type === 'session/history' && frame.payload.action === 'refresh') {
        publishHistory(frame.payload.requestId);
        return;
      }
      if (frame.type === 'agentHooks/command' && frame.payload.action === 'refresh') {
        emit('agentHooks/state', {
          requestId: frame.payload.requestId,
          root,
          sessionId: currentSessionId,
          rules: [],
          log: [],
          runs: [],
          schedules: [],
        });
        return;
      }
      if (frame.type === 'advisors/command' && frame.payload.action === 'history') {
        emit('advisors/reply', { requestId: frame.payload.requestId, ok: true, notes: [] });
        return;
      }
      if (frame.type === 'conversation/tab' && frame.payload.action === 'activate') {
        const target = frame.payload.sessionId;
        const finish = () => {
          currentSessionId = target;
          emit('session/newResult', { requestId: frame.payload.requestId, status: 'completed', replaySessionId: target });
          publishTabs();
          emit('session/info', { sessionId: target, workingDirectory: root, isStreaming: false, recoveryStatus: 'ready' });
          emit('chat/replayBegin', { truncated: false });
          emit('chat/replayEnd', {});
        };
        if (delayNextActivate && target === 'dev-cold-session') {
          delayNextActivate = false;
          window.setTimeout(finish, 250);
          return;
        }
        finish();
        return;
      }
      if (frame.type === 'session/history' && frame.payload.action === 'switch') {
        const chosen = allEntries.find(e => e.id === frame.payload.id);
        if (chosen) {
          currentSessionId = chosen.sessionId;
          const idx = openTabs.findIndex(t => t.partner.kind === chosen.partner.kind && t.partner.id === chosen.partner.id);
          if (idx >= 0) openTabs[idx] = { ...openTabs[idx], sessionId: chosen.sessionId };
          else openTabs.push({ sessionId: chosen.sessionId, partner: chosen.partner, title: chosen.partner.id });
          emit('session/newResult', { requestId: frame.payload.requestId, status: 'completed' });
          publishTabs();
          emit('session/info', { sessionId: currentSessionId, workingDirectory: root, isStreaming: false, recoveryStatus: 'ready' });
          emit('chat/replayBegin', { truncated: false });
          emit('chat/replayEnd', {});
          publishHistory(frame.payload.requestId);
          return;
        }
      }
      origPost(frame);
    };
    publishTabs();
    // Seed history state via a normal refresh triggered by opening the History tab below.
  }, scope);

  // 1) Open already-open cold Developer tab from History -> header shows real session title even during preview, then settles active.
  await click('tab-history'); await click('history-tab-session');
  await visible('history-open-session:dev-handle-1');
  await click('history-open-session:dev-handle-1');
  await page.waitForSelector(`${id('tab-chat')}[aria-selected="true"]`);
  assert.equal(await text('session-name'), '개발자 콜드 세션 제목', 'cold tab preview must show real session title, not partner name');
  await page.waitForSelector(`${id('partner-tab-agent:developer')}.active`);
  await page.waitForSelector(`${id('composer-input')}:enabled`);
  assert.equal(await text('session-name'), '개발자 콜드 세션 제목');

  // 2) Open already-open retired/deleted team t-retired from History -> tab MUST be visible and active (never hidden by PartnerPicker).
  await click('tab-history'); await click('history-tab-session');
  await visible('history-open-session:retired-handle-1');
  await click('history-open-session:retired-handle-1');
  await page.waitForSelector(`${id('tab-chat')}[aria-selected="true"]`);
  await page.waitForSelector(`${id('partner-tab-team:t-retired')}.active`, { visible: true });
  assert.equal(await text('session-name'), '삭제된 팀 t1 대화');
  await click('session-quick');
  await page.waitForSelector(`${id('session-list')} li.current`, { visible: true });
  assert.match(await page.$eval(`${id('session-list')} li.current`, el => el.textContent ?? ''), /삭제된 팀 t1 대화/);
  await page.keyboard.press('Escape');

  // 3) Open an older POMP session (#22 of 24) while POMP tab is already open -> POMP tab focuses, header updates,
  // and opening the session combo automatically jumps to the page containing li.current and scrolls it into view.
  await click('tab-history'); await click('history-tab-session');
  await visible('history-open-session:pomp-handle-22');
  await page.$eval(id('history-row-session:pomp-handle-22'), row => row.scrollIntoView({ block: 'end' }));
  const savedOffset = await historyOffset('history-row-session:pomp-handle-22');
  await click('history-open-session:pomp-handle-22');
  await page.waitForSelector(`${id('tab-chat')}[aria-selected="true"]`);
  await page.waitForSelector(`${id('partner-tab-agent:pomp')}.active[data-session-id="pomp-old-22"]`, { visible: true });
  assert.equal(await text('session-name'), '오래된 POMP 세션 22');
  await click('session-quick');
  await page.waitForSelector(`${id('session-list')} li.current[data-testid="session-row-pomp-handle-22"]`, { visible: true });
  const comboCheck = await page.evaluate(() => {
    const list = document.querySelector('#conversation-list');
    const row = document.querySelector('[data-testid="session-row-pomp-handle-22"]');
    if (!list || !row) return null;
    const lr = list.getBoundingClientRect();
    const rr = row.getBoundingClientRect();
    return {
      isCurrent: row.classList.contains('current'),
      pagerText: document.querySelector('[data-testid="session-pager"]')?.textContent?.trim() ?? '',
      visibleInCombo: rr.top >= lr.top - 2 && rr.bottom <= lr.bottom + 2,
    };
  });
  assert.ok(comboCheck?.isCurrent, `expected pomp-old-22 marked current in combo: ${JSON.stringify(comboCheck)}`);
  assert.ok(comboCheck.visibleInCombo, `expected li.current scrolled into view in combo: ${JSON.stringify(comboCheck)}`);
  // User can still manually page back without being snapped back to the current session's page.
  await page.click(`${id('session-pager')} button`);
  await page.waitForSelector(id('session-row-pomp-handle-22'), { hidden: true });
  await page.keyboard.press('Escape');
  await click('tab-history'); await visible('history-row-session:pomp-handle-22');
  const returnedOffset = await historyOffset('history-row-session:pomp-handle-22');
  assert.ok(Math.abs(returnedOffset - savedOffset) <= 2,
    `switching to a saved conversation should retain its History position: ${savedOffset}px -> ${returnedOffset}px`);
  assert.ok(await page.$('#history-session'), 'return to the original conversation category, not All');
  await click('history-tab-all');
  assert.equal(await page.$eval(id('history-scroll'), el => el.scrollTop), 0, 'changing category starts at the newest result');

  // Hold the session list and unrelated advisor reply. A sender is not a valid substitute while the receiver is unresolved.
  await open(); await click('tab-chat');
  await page.evaluate(({ root, sessionId }) => {
    const bridge = window.chrome.webview, post = bridge.postMessage.bind(bridge);
    const emit = (type, payload) => window.pompMockHost.emit({ type, payload });
    const partner = { kind: 'agent', id: 'pomp' };
    const older = '2026-11-20T12:00:00Z', newer = '2026-11-21T12:00:00Z', visit = '2026-11-22T12:00:00Z';
    const sender = { id: 'sender', sessionId, title: 'Newer chat', partner, modifiedUtc: newer };
    const receiver = { id: 'saved', sessionId: 'receiver', title: 'Older chat', partner, activityUtc: older, modifiedUtc: older };
    const publish = (requestId, current, entries) => emit('session/historyState', { requestId, root, current: { sessionId: current }, entries });
    const request = { id: 'delayed', sessionId, targetSessionId: 'receiver', target: partner, text: 'find the selected request',
      status: 'completed', startedAt: older, members: [] };
    const turn = promptId => {
      emit('chat/turnStarted', { promptId, main: true, text: request.text, timestamp: Date.parse(older) });
      emit('chat/turnEnd', { promptId, status: 'completed' });
    };
    turn('stale-sender-turn');
    emit('agents/historyState', { entries: [request], truncated: false });
    const holds = window.historyHolds = { reads: [],
      first() { publish(holds.reads[0], sessionId, [sender, receiver]); },
      info() { emit('session/info', { workingDirectory: root, sessionId: 'receiver', sessionName: 'Receiver confirmed', isStreaming: false }); },
      finish() {
        emit('session/newResult', { requestId: holds.switch, status: 'completed' });
        emit('session/info', { workingDirectory: root, sessionId: 'receiver', isStreaming: false });
        emit('conversation/tabsState', { root, sessionId: 'receiver', partner, plans: [], tabs: [{ sessionId: 'receiver', partner }] });
        emit('chat/replayBegin', {});
        turn('correct-receiver-turn');
        emit('chat/replayEnd', {});
      },
      lists() {
        const visited = { ...receiver, title: 'Restored chat', modifiedUtc: visit, visitedUtc: visit };
        publish(holds.switch, 'receiver', [visited, sender]);
        publish(holds.reads[1], sessionId, [sender]);
      },
    };
    bridge.postMessage = frame => {
      const { type, payload } = frame;
      if (type === 'session/history' && payload.action === 'refresh') { holds.reads.push(payload.requestId); return; }
      if (type === 'session/history' && payload.action === 'switch') {
        window.pompMockHost.sent.push(frame); holds.switch = payload.requestId; return;
      }
      if (type === 'advisors/command' && payload.action === 'history') return;
      if (type === 'agents/history' && payload.action === 'refresh') return;
      post(frame);
    };
  }, scope);
  await click('tab-history'); await click('history-tab-agent');
  const delayedOpen = id('history-open-request:delayed');
  await visible('history-row-request:delayed');
  assert.equal(await page.$(`${delayedOpen}:enabled`), null, 'a pending refresh must not redirect the request to the sender');
  await page.evaluate(() => window.historyHolds.first());
  await page.waitForSelector(`${delayedOpen}:enabled`);
  await click('tab-chat'); await click('tab-history'); await click('history-tab-agent');
  await page.waitForFunction(() => window.historyHolds.reads.length === 2);
  assert.ok(await page.$(`${delayedOpen}:enabled`), 'known receiver must open during a slow refresh');
  await click('history-open-request:delayed');
  await page.waitForSelector(`${id('tab-chat')}[aria-selected="true"]`);
  const switches = await page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'session/history' && m.payload.action === 'switch').map(m => m.payload.id));
  assert.deepEqual(switches, ['saved']);
  assert.equal(await text('session-name'), 'Older chat', 'show the selected conversation immediately');
  await page.evaluate(() => window.historyHolds.info());
  await page.waitForFunction(() => document.querySelector('[data-testid="session-name"]').textContent === 'Receiver confirmed');
  assert.doesNotMatch(await page.$eval('.transcript', el => el.textContent), /find the selected request/, 'do not display the sender while awaiting the result');
  await page.evaluate(() => window.historyHolds.finish());
  await page.waitForSelector('.jump-highlight > *', { visible: true });
  assert.match(await page.$eval('.jump-highlight > *', el => el.textContent), /find the selected request/);
  await page.evaluate(() => window.historyHolds.lists());
  await page.waitForFunction(() => document.querySelector('[data-testid="session-name"]').textContent === 'Restored chat');
  await click('tab-history'); await click('history-tab-session');
  const order = await page.$$eval('[data-testid^="history-row-session:"]', rows =>
    rows.map(row => [row.dataset.testid, row.querySelector('time').dateTime]));
  assert.deepEqual(order, [['history-row-session:sender', '2026-11-21T12:00:00.000Z'], ['history-row-session:saved', '2026-11-20T12:00:00.000Z']],
    'an open changes current/visit metadata, never the activity timestamp, order or row count');

  assert.deepEqual(errors, []);
  console.log('PASS: task actions, protected jobs, archive scope, eight history filters, Open/Remove, single-tab switch, relayed target, turn jump, retired tabs, slow refresh and stable chronology.');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
