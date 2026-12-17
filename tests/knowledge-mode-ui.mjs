// Real React knowledge dialogs and list in disposable Edge; only the WebView2/VS boundary is simulated.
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
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-knowledge-mode-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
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
  await page.setViewport({ width: 520, height: 820 });
  await page.setRequestInterception(true);
  page.on('request', r => {
    const u = new URL(r.url());
    void (u.hostname === '127.0.0.1' || ['data:', 'blob:'].includes(u.protocol) ? r.continue() : r.abort());
  });
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  const id = key => `[data-testid="${key}"]`;
  const visible = sel => page.waitForSelector(sel, { visible: true, timeout: 8000 });
  const click = async key => (await visible(`${id(key)}:enabled`)).click();
  const gone = key => page.waitForSelector(id(key), { hidden: true, timeout: 8000 });
  const frames = action => page.evaluate(action => window.pompMockHost.sent.filter(m => m.type === 'knowledge/command' && m.payload.action === action).map(m => m.payload), action);

  const text = key => page.$eval(id(key), el => el.innerText.trim());
  const shot = async name => { if (shotDir) await page.screenshot({ path: path.join(shotDir, `${name}.png`) }); };
  const load = async (locale, theme, width, options) => {
    await page.setViewport({ width, height: 820 });
    await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=${locale}&theme=${theme}&autosend=0&speed=3&${options}`);
  };
  const showKnowledge = async () => {
    await visible(`${id('composer-input')}:enabled`);
    await click('tab-tools');
    await click('tools-tab-knowledge');
    await visible(`${id('knowledge-refresh')}:enabled`);
  };
  const openKnowledge = async (locale, theme, width = 520, options = '') => {
    await load(locale, theme, width, options);
    await showKnowledge();
    await visible(`${id('knowledge-create')}:enabled`);
  };
  // Observe host-issued revisions and job IDs without relying on the mock's ID generator.
  const observeKnowledge = () => page.evaluate(() => {
    window.chrome.webview.addEventListener('message', ({ data }) => {
      if (data.type === 'knowledge/state') window.lastKnowledge = data.payload;
    });
  });
  const knowledgeReply = async action => {
    await page.waitForFunction(action => {
      const sent = window.pompMockHost.sent.findLast(m => m.type === 'knowledge/command' && m.payload.action === action);
      return sent && sent.payload.requestId === window.lastKnowledge?.requestId;
    }, { timeout: 8000 }, action);
    return page.evaluate(() => window.lastKnowledge);
  };
  const fitsNarrow = async key => {
    const overflow = await page.$eval(id(key), panel => {
      const viewport = document.documentElement;
      const clipped = [viewport, panel].filter(el => el.scrollWidth > el.clientWidth + 1);
      for (const control of panel.querySelectorAll('button, select, input[type="checkbox"]')) {
        const bounds = control.getBoundingClientRect();
        if (bounds.left < -1 || bounds.right > viewport.clientWidth + 1) clipped.push(control);
      }
      return clipped.map(el => el.dataset.testid || el.tagName);
    });
    assert.deepEqual(overflow, [], `${key} must fit at 320px without horizontal scrolling or clipped controls`);
  };

  if (shotDir) await mkdir(shotDir, { recursive: true });

  // 1. Korean dark mode: verify search icon button, no toolbar text update buttons, 3-mode selects, header stats, create/edit dialogs.
  await openKnowledge('ko', 'dark', 520);
  await visible(id('knowledge-list'));
  await visible(id('knowledge-search'));
  await visible(id('knowledge-search-submit'));
  assert.equal(await page.$eval(id('knowledge-search-submit'), el => el.innerText.trim()), '', 'Search button must be magnifying-glass icon only (no text)');
  await gone('knowledge-update');
  await gone('knowledge-reoptimize');
  await page.type(id('knowledge-search'), 'Review');
  await click('knowledge-search-submit');
  assert.equal(await page.$$eval('[data-knowledge-id]', rows => rows.length), 1);
  await page.focus(id('knowledge-search'));
  await page.keyboard.down('Control'); await page.keyboard.press('A'); await page.keyboard.up('Control'); await page.keyboard.press('Backspace');
  await page.waitForFunction(() => document.querySelectorAll('[data-knowledge-id]').length === 3);
  const modes = await page.$$eval('.knowledge-mode-select', els => els.map(el => ({ testId: el.dataset.testid, value: el.value, mode: el.dataset.mode })));
  assert.deepEqual(modes.map(m => m.value), ['pinned', 'auto', 'manual'], 'Seeded rows should show pinned, auto, manual modes');
  const pinnedStat = await page.$eval(id('knowledge-selected-count'), el => el.innerText.trim());
  assert.equal(pinnedStat, '고정 1개');

  await shot('knowledge-ko-dark');

  // Switch the second row ('auto') -> 'pinned' and verify setMode command + updated pinned count.
  const secondTestId = modes[1].testId;
  await page.select(id(secondTestId), 'pinned');
  await page.waitForFunction(sel => document.querySelector(sel)?.innerText.trim() === '고정 2개', {}, id('knowledge-selected-count'));
  const setModes = await frames('setMode');
  assert.equal(setModes.at(-1).mode, 'pinned');

  // Switch back to 'auto'.
  await page.select(id(secondTestId), 'auto');
  await page.waitForFunction(sel => document.querySelector(sel)?.innerText.trim() === '고정 1개', {}, id('knowledge-selected-count'));

  // Open Create dialog: defaults to auto + session; autoRetention hides for pinned/manual and reappears for auto.
  await click('knowledge-create');
  await visible(id('knowledge-editor'));
  assert.equal(await page.$eval(id('knowledge-mode'), el => el.value), 'auto');
  assert.equal(await page.$eval(id('knowledge-auto-retention'), el => el.value), 'session');
  await shot('knowledge-create-ko-dark');

  await page.select(id('knowledge-mode'), 'manual');
  assert.equal(await page.$(id('knowledge-auto-retention')), null, 'autoRetention field must hide for manual mode');
  await page.select(id('knowledge-mode'), 'pinned');
  assert.equal(await page.$(id('knowledge-auto-retention')), null, 'autoRetention field must hide for pinned mode');
  await page.select(id('knowledge-mode'), 'auto');
  await visible(id('knowledge-auto-retention'));
  await page.select(id('knowledge-auto-retention'), 'turn');
  await page.type(id('knowledge-name'), 'DB 규칙');
  await page.type(id('knowledge-text'), 'SQL 마이그레이션 규칙');
  await click('knowledge-scope-user');
  await click('knowledge-scope-project');
  await click('knowledge-save');
  await gone('knowledge-editor');
  const created = (await frames('create')).at(-1);
  assert.equal(created.knowledge.scope, 'project');
  assert.equal(created.knowledge.mode, 'auto');
  assert.equal(created.knowledge.autoRetention, 'turn');

  // Edit the newly created knowledge: must preserve mode='auto' and autoRetention='turn', then update to session.
  const createdRow = await page.$$eval('[data-knowledge-id]', rows => rows.find(r => r.innerText.includes('DB 규칙'))?.dataset.knowledgeId);
  assert.ok(createdRow, 'Created knowledge row should appear');
  await click(`knowledge-edit-${createdRow}`);
  await visible(id('knowledge-editor'));
  assert.equal(await page.$eval(id('knowledge-mode'), el => el.value), 'auto');
  assert.equal(await page.$eval(id('knowledge-auto-retention'), el => el.value), 'turn');
  await shot('knowledge-edit-ko-dark');
  await page.select(id('knowledge-auto-retention'), 'session');
  await click('knowledge-save');
  await gone('knowledge-editor');
  const updated = (await frames('update')).at(-1);
  assert.equal(updated.knowledge.mode, 'auto');
  assert.equal(updated.knowledge.autoRetention, 'session');

  // 2. Light mode + narrow 320px check (no horizontal overflow).
  await openKnowledge('ko', 'light', 320);
  await visible(id('knowledge-list'));
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth);
  assert.equal(overflow, false, 'Knowledge view must not overflow horizontally at 320px width');
  await shot('knowledge-ko-light-narrow');

  // 3. English mode check.
  await openKnowledge('en', 'dark', 520);
  const enOptions = await page.$eval('.knowledge-mode-select', el => [...el.options].map(o => o.textContent));
  assert.deepEqual(enOptions, ['Pinned', 'Auto', 'Manual']);

  const dialog = 'knowledge-update-dialog';
  const model = 'knowledge-update-model';
  const thinking = 'knowledge-update-thinking';
  const confirm = 'knowledge-update-confirm';
  const later = 'knowledge-update-later';
  const noPillsOrCheckbox = async () => {
    for (const key of ['knowledge-update-ai', 'knowledge-update-keep', 'knowledge-update-share', 'knowledge-update-external', 'knowledge-update-cost', 'knowledge-update-server'])
      await gone(key);
  };
  const chooseModel = async (provider, modelId = 'gpt-6-luna') => {
    const value = JSON.stringify([provider, modelId]);
    await visible(`${id(model)}:enabled`);
    await page.waitForFunction((sel, value) => [...document.querySelector(sel).options].some(o => o.value === value),
      { timeout: 8000 }, id(model), value);
    assert.deepEqual(await page.select(id(model), value), [value]);
  };
  const onlyScope = async (allowed, blocked) => {
    const selected = `${id(`knowledge-scope-${allowed}`)}:enabled[aria-checked="true"]`;
    await visible(`${id(`knowledge-scope-${blocked}`)}:disabled`);
    await visible(selected);
    await page.focus(selected);
    await page.keyboard.press(allowed === 'user' ? 'Home' : 'End');
    assert.equal(await page.$eval(id(`knowledge-scope-${allowed}`), el => el.getAttribute('aria-checked')), 'true',
      'Keyboard navigation must not move into a blocked scope');
  };

  // 4. With no catalog, update requires a model; defer keeps working with personal knowledge, and Refresh reopens the update dialog.
  await load('en', 'light', 320, 'knowledge=project&models=error');
  await visible(id(dialog));
  const prompt = await text(dialog);
  assert.match(prompt, /Update knowledge/);
  assert.match(prompt, /This project\s*3/);
  assert.doesNotMatch(prompt, /All my projects|Coding conventions|Review checklist/);
  await noPillsOrCheckbox();
  await visible(id(model));
  await visible(id(thinking));
  await visible(`${id(confirm)}:disabled`);
  await fitsNarrow(dialog);
  await shot('knowledge-update-en-light-narrow');
  await click(later);
  await gone(dialog);
  await showKnowledge();
  const [deferred] = await frames('deferMigration');
  assert.ok(deferred.planId && deferred.requestId && deferred.root);
  assert.deepEqual(await frames('migrate'), []);
  await gone('knowledge-update');
  await gone('knowledge-reoptimize');
  await gone(dialog);
  const personal = await page.$eval('[data-knowledge-id]', row => row.dataset.knowledgeId);
  await click(`knowledge-edit-${personal}`);
  await onlyScope('user', 'project');
  await click('knowledge-cancel');
  await click('knowledge-create');
  await page.type(id('knowledge-name'), 'Personal notes');
  await click('knowledge-scope-project');
  await visible(`${id('knowledge-scope-project')}[aria-checked="true"]`);
  await visible(`${id('knowledge-save')}:disabled`);
  await click('knowledge-scope-update');
  await visible(id(dialog));
  await click(later);
  await gone(dialog);
  await visible(`${id('knowledge-scope-project')}[aria-checked="true"]`);
  await visible(`${id('knowledge-save')}:disabled`);
  assert.deepEqual(await frames('create'), [], 'Deferring must not create in either scope');
  await click('knowledge-scope-user');
  await click('knowledge-save');
  await gone('knowledge-editor');
  assert.equal((await frames('create')).at(-1).knowledge.scope, 'user');

  // A host push can change availability while the form is open, not just when the dialog mounts.
  await click('knowledge-create');
  await page.type(id('knowledge-name'), 'Draft');
  const pushBlocked = (blocked, planId) => page.evaluate(({ root, blocked, planId }) => window.pompMockHost.emit({
    type: 'knowledge/state', payload: { root, items: [], selected: [], migration: {
      planId, deferred: true, blocked, ...(planId ? { user: 1 } : { error: 'Check or restore the file' }),
    } },
  }), { root: deferred.root, blocked, planId });
  await pushBlocked(['user'], 'changed-plan');
  await visible(`${id('knowledge-scope-user')}[aria-checked="true"]`);
  await visible(`${id('knowledge-save')}:disabled`);
  await click('knowledge-scope-project');
  await visible(`${id('knowledge-save')}:enabled`);
  await pushBlocked(['project', 'user']);
  await visible(`${id('knowledge-save')}:disabled`);
  await click('knowledge-cancel');
  await visible(`${id('knowledge-create')}:disabled`);
  // Clicking the top-right Refresh button detects the deferred/updatable knowledge and opens the update dialog.
  await click('knowledge-refresh');
  await visible(id(dialog));
  await noPillsOrCheckbox();
  await visible(`${id(confirm)}:disabled`);
  // Another window's progress must not discard this dialog or hide a recoverable publish failure.
  const updateState = running => page.evaluate(({ root, planId, running }) => window.pompMockHost.emit({
    type: 'knowledge/state', payload: { root, items: [], selected: [], migration: {
      planId, deferred: true, project: 3, blocked: ['project'], running, error: running ? undefined : 'Check the project file',
    } },
  }), { root: deferred.root, planId: deferred.planId, running });
  await updateState(true);
  await visible(`${id(confirm)}:disabled`);
  await updateState(false);
  assert.match(await text(dialog), /Check the project file/);
  await click(later);
  await gone(dialog);

  // 5. Two scopes, model + thinking selection directly in dialog, Refresh reopens after Escape, progress, cancellation and retry.
  const accounts = 'accounts=openai,openai-codex';
  await load('ko', 'dark', 320, `knowledge=migrate&${accounts}`);
  await visible(id(dialog));
  await observeKnowledge();
  const both = await text(dialog);
  assert.match(both, /지식 업데이트/);
  assert.match(both, /이 프로젝트\s*3개/);
  assert.match(both, /내 모든 프로젝트\s*1개/);
  assert.doesNotMatch(both, /AI로 다시 요약|기존 지식 보존|Coding conventions|My conventions/);
  assert.equal(await text(later), '나중에');
  await noPillsOrCheckbox();
  await visible(`${id(model)}:enabled`);
  await visible(id(thinking));
  await page.keyboard.press('Escape');
  await gone(dialog);
  await showKnowledge();
  await gone('knowledge-update');
  const [escaped] = await frames('deferMigration');
  assert.ok(escaped.planId);
  await click('knowledge-create');
  await page.type(id('knowledge-name'), '프로젝트 지식');
  await page.type(id('knowledge-text'), '업데이트 후 이 프로젝트에 저장');
  await click('knowledge-scope-project');
  await visible(`${id('knowledge-save')}:disabled`);
  await shot('knowledge-project-scope-pending');
  await click('knowledge-scope-update');
  await visible(id(dialog));
  await chooseModel('openai-codex');
  await chooseModel('openai');
  await page.select(id(thinking), 'high');
  assert.equal(await page.$eval(id(thinking), el => el.value), 'high');
  await fitsNarrow(dialog);
  await shot('knowledge-update-ai-ko-dark-narrow');
  await page.evaluate(() => window.pompMockHost.knowledge.setOptimizeDelay(30_000));
  await click(confirm);
  await gone(dialog);
  await visible(`${id('knowledge-job-cancel')}:enabled`);
  const [consented] = await frames('migrate');
  assert.equal(consented.planId, escaped.planId);
  assert.equal(consented.root, escaped.root);
  assert.deepEqual([consented.provider, consented.modelId, consented.thinkingLevel], ['openai', 'gpt-6-luna', 'high']);
  assert.equal(consented.server, undefined);
  assert.deepEqual(await frames('reoptimize'), [], 'Migration consent must not start a second whole-library batch');
  const job = await page.evaluate(() => window.lastKnowledge.summaryJob);
  assert.ok(job.jobId && job.current && job.thinkingLevel === 'high');
  const progress = await text('knowledge-job');
  assert.match(progress, /지식 업데이트 중/);
  assert.match(progress, /0\s*\/\s*3/);
  assert.match(progress, /높음/);
  assert.ok(progress.includes(job.current));
  await gone('knowledge-scope-update');
  await visible(`${id('knowledge-scope-project')}[aria-checked="true"]`);
  assert.equal(await page.$eval(id('knowledge-name'), el => el.value), '프로젝트 지식');
  await click('knowledge-save');
  await gone('knowledge-editor');
  const projectDraft = (await frames('create')).at(-1);
  assert.deepEqual([projectDraft.knowledge.scope, projectDraft.piece.text], ['project', '업데이트 후 이 프로젝트에 저장']);
  await fitsNarrow('knowledge-job');
  await shot('knowledge-job-ko-dark-narrow');
  await click('knowledge-job-cancel');
  await visible(`${id('knowledge-job-retry')}:enabled`);
  assert.equal((await frames('cancelReoptimize')).at(-1).jobId, job.jobId);
  await page.evaluate(() => {
    window.pompMockHost.knowledge.setOptimizeDelay(40);
    window.pompMockHost.knowledge.failNextOptimize('Invalid model response');
  });
  await click('knowledge-job-retry');
  await page.waitForFunction(() => window.lastKnowledge.summaryJob?.status === 'completed' && window.lastKnowledge.summaryJob.failed === 1, { timeout: 8000 });
  await visible(`${id('knowledge-job-retry')}:enabled`);
  assert.match(await text('knowledge-job'), /지식 업데이트 확인 필요/);
  assert.match(await text('knowledge-job'), /Invalid model response/);
  await click('knowledge-job-retry');
  await page.waitForFunction(() => window.lastKnowledge.summaryJob?.status === 'completed' && window.lastKnowledge.summaryJob.failed === 0, { timeout: 8000 });
  assert.equal(await page.evaluate(() => window.lastKnowledge.summaryJob.completed), 3);
  assert.equal((await frames('retryReoptimize')).at(-1).jobId, job.jobId);
  await gone('knowledge-job');
  // The persisted terminal job must not bring back a success banner on refresh or tab changes.
  await click('knowledge-refresh');
  await visible(`${id('knowledge-refresh')}:enabled`);
  await gone(dialog);
  await gone('knowledge-job');
  await click('tab-chat');
  await gone('knowledge-job');

  // 6. A case-insensitive collision: choose by scope, reselect after a revision change, preserve editor anchors.
  await openKnowledge('en', 'light', 520, `knowledge=duplicate&${accounts}`);
  await observeKnowledge();
  await click('knowledge-create');
  const note = 'Keep this rule personal.';
  await page.type(id('knowledge-text'), note);
  await page.type(id('knowledge-name'), 'CODING CONVENTIONS');
  await visible(`${id('knowledge-save')}:disabled`);
  const matches = await page.$$eval('[data-testid^="knowledge-name-match-"]', buttons =>
    buttons.map(b => ({ key: b.dataset.testid, label: b.innerText })));
  const user = matches.find(m => /\buser\b/i.test(m.label));
  const project = matches.find(m => /\bproject\b/i.test(m.label));
  assert.ok(user && project && user.key !== project.key, 'Each duplicate must display its own scope');
  for (const match of [user, project]) assert.match(match.label, /coding conventions/i);
  await shot('knowledge-duplicates-en-light');
  await click(user.key);
  await visible(`${id('knowledge-save')}:enabled`);
  const userId = user.key.slice('knowledge-name-match-'.length);
  await page.evaluate(id => window.pompMockHost.knowledge.change(id), userId);
  await visible(`${id('knowledge-save')}:disabled`);
  assert.deepEqual(await frames('addPiece'), []);
  const twins = await page.evaluate(() => window.lastKnowledge.items.filter(item => item.name.toLowerCase() === 'coding conventions')
    .map(({ id, revision, scope }) => ({ id, revision, scope })));
  const target = scope => twins.find(item => item.scope === scope);
  await click(user.key);
  await click('knowledge-save');
  await gone('knowledge-editor');
  const anchor = { path: 'src/Rules.cs', startLine: 21, endLine: 22 };
  const lines = 'UseProjectRules();\nSave();';
  await page.evaluate(draft => window.pompMockHost.knowledge.draft(draft), { ...anchor, text: lines });
  await visible(id('knowledge-anchor'));
  await page.type(id('knowledge-name'), 'coding conventions');
  await visible(`${id('knowledge-save')}:disabled`);
  await click(project.key);
  await click('knowledge-save');
  await gone('knowledge-editor');
  assert.deepEqual(await frames('create'), []);
  assert.deepEqual((await frames('addPiece')).map(({ id, revision, piece }) => ({ id, revision, piece })), [
    { id: target('user').id, revision: target('user').revision, piece: { text: note } },
    { id: target('project').id, revision: target('project').revision, piece: { text: lines, anchor } },
  ]);
  for (const [scope, own, other] of [['user', note, lines], ['project', lines, note]]) {
    await click(`knowledge-toggle-${target(scope).id}`);
    const pieces = await text(`knowledge-pieces-${target(scope).id}`);
    assert.ok(pieces.includes(own) && !pieces.includes(other), `Only ${scope} should receive its selected text`);
  }

  // Even a unique exact name must go through addPiece rather than the old create-by-name path.
  const single = await page.evaluate(() => {
    const { id, revision, name } = window.lastKnowledge.items.find(item => item.name === 'Review checklist');
    return { id, revision, name };
  });
  await click('knowledge-create');
  await page.type(id('knowledge-name'), single.name);
  await visible(id('knowledge-existing'));
  await page.type(id('knowledge-text'), 'Check nullable input.');
  await click('knowledge-save');
  await gone('knowledge-editor');
  const added = (await frames('addPiece')).at(-1);
  assert.deepEqual([added.id, added.revision, added.piece.text], [single.id, single.revision, 'Check nullable input.']);
  assert.deepEqual(await frames('create'), []);

  // 7. A trust revocation takes priority even while the update dialog is open.
  await load('en', 'light', 320, `knowledge=project&${accounts}`);
  await visible(id(dialog));
  await chooseModel('openai');
  await page.evaluate(() => {
    const bridge = window.chrome.webview;
    const post = bridge.postMessage;
    let revoke = false;
    bridge.postMessage = function (message) {
      if (message.type !== 'knowledge/command' || message.payload.action !== 'migrate') return post.call(this, message);
      const { root, requestId } = message.payload;
      const trust = { root, required: true, trusted: false, files: [{ path: '.mcp.json', kind: 'mcp' }], fingerprint: 'mock-mcp-config-1' };
      if (revoke) bridge.postMessage = post;
      window.pompMockHost.emit({ type: 'workspace/trustState', payload: revoke ? trust : { ...trust, root: `${root}/other` } });
      window.pompMockHost.emit({ type: 'knowledge/state', payload: { root: '', requestId, selected: [], items: [], error: 'Check workspace trust.' } });
      revoke = true;
    };
  });
  await click(confirm);
  await visible(`${id(dialog)} [role="alert"]`);
  assert.match(await text(dialog), /Check workspace trust/);
  await click(confirm);
  await visible(id('workspace-trust'));
  await gone(dialog);
  await click('workspace-trust-accept');
  await gone('workspace-trust');

  // 8. Local server binding: restart blocks update until restart, and a stopped job keeps its approved endpoint across restart.
  const serverOptions = 'knowledge=project&localServers=1&accounts=openai-codex,local-box-1';
  const loopback = { address: 'http://127.0.0.1:8080/v1', api: 'openai-responses' };
  const changeServer = () => page.evaluate(server => window.chrome.webview.postMessage({ type: 'setup/command', payload: {
    action: 'saveLocalServer', requestId: 'change-endpoint', id: 'local-box-1', name: 'Box 1', ...server,
  } }), loopback);
  await load('ko', 'dark', 320, serverOptions);
  await visible(id(dialog));
  await chooseModel('local-box-1', 'llama3.2');
  await observeKnowledge();
  await page.evaluate(() => window.pompMockHost.knowledge.setOptimizeDelay(30_000));
  await click(confirm);
  await gone(dialog);
  await showKnowledge();
  const [serverUpdate] = await frames('migrate');
  assert.deepEqual(serverUpdate.server, { address: 'http://10.0.0.1:8000/v1', api: 'openai-completions' });
  const localJob = await page.evaluate(() => window.lastKnowledge.summaryJob);
  assert.equal(localJob.total, 2, 'Only converted non-candidates belong in this batch');
  await click('knowledge-job-cancel');
  await visible(`${id('knowledge-job-retry')}:enabled`);
  await changeServer();
  await visible(`${id('knowledge-job-retry')}:disabled`);
  await page.evaluate(() => window.chrome.webview.postMessage({ type: 'bridge/restart', payload: {} }));
  await click('knowledge-job-retry');
  await visible(`${id('knowledge-job')} [role="alert"]`);
  assert.match(await text('knowledge-job'), /Start a new batch/);
  const [retry] = await frames('retryReoptimize');
  assert.equal(retry.jobId, localJob.jobId);
  assert.equal(retry.server, undefined);

  // 9. The selection can be much larger than the rows that fit. Changing one checkbox must retain every other ID.
  await openKnowledge('en', 'light', 720, 'knowledge=selected');
  await observeKnowledge();
  await click('tab-chat');
  await click('context-chip');
  await visible(id('basket-knowledge'));
  const snapshot = await knowledgeReply('refresh');
  const last = snapshot.selected.at(-1);
  const add = snapshot.items.find(item => !item.candidate && item.mode === 'auto').id;
  assert.ok(snapshot.selected.length > 200);
  await visible(`${id(`basket-knowledge-${last}`)}:checked`);
  await page.evaluate(snapshot => window.pompMockHost.emit({ type: 'knowledge/state',
    payload: { ...snapshot, requestId: null, hidden: snapshot.items.length - 2, items: snapshot.items.slice(0, 2) } }), snapshot);
  await gone(`basket-knowledge-${last}`);
  await click(`basket-knowledge-${add}`);
  const updatedSelection = await knowledgeReply('select');
  assert.deepEqual(updatedSelection.selected, [...snapshot.selected, add]);

  // Save a partial role checklist and then clear a team checkbox. Never unassign a hidden row or include a proposal.
  await openKnowledge('en', 'light', 720);
  await observeKnowledge();
  await click('tab-agents');
  await click('agents-tab-roles');
  await click('roles-scope-project');
  await click('role-edit-architect');
  await visible(id('role-knowledge'));
  const { items } = await knowledgeReply('refresh');
  const pinned = items.find(item => item.roles.includes('architect'));
  const checklist = items.find(item => item.teams.includes('feature-dev'));
  await visible(`${id(`role-knowledge-${pinned.id}`)}:checked`);
  await page.evaluate(id => {
    const snapshot = window.lastKnowledge;
    window.pompMockHost.emit({ type: 'knowledge/state', payload: {
      ...snapshot, requestId: null, items: snapshot.items.filter(item => item.id !== id), hidden: 1,
    } });
  }, pinned.id);
  await gone(`role-knowledge-${pinned.id}`);
  await click(`role-knowledge-${checklist.id}`);
  await click('role-save-btn');
  await gone('role-editor');
  const roleSaved = await knowledgeReply('assign');
  assert.deepEqual(roleSaved.items.filter(item => item.roles.includes('architect')).map(item => item.id), [pinned.id, checklist.id]);
  const [roleEdit] = await frames('assign');
  assert.deepEqual([roleEdit.kind, roleEdit.visibleIds, roleEdit.ids], ['role', [checklist.id], [checklist.id]]);
  await click('agents-tab-teams');
  await (await visible(`${id('team-card-feature-dev')}:not(.is-shadowed) ${id('team-edit-feature-dev')}`)).click();
  await visible(`${id(`team-knowledge-${checklist.id}`)}:checked`);
  await click(`team-knowledge-${checklist.id}`);
  await click('team-save-btn');
  await gone('team-editor');
  const teamSaved = await knowledgeReply('assign');
  assert.ok(!teamSaved.items.find(item => item.id === checklist.id).teams.includes('feature-dev'));
  const teamEdit = (await frames('assign')).at(-1);
  assert.deepEqual([teamEdit.kind, teamEdit.visibleIds, teamEdit.ids], ['team', [checklist.id], []]);

  assert.deepEqual(errors, []);
  console.log('PASS: knowledge modes, consent, trust, model binding, duplicate targets, selection and assignment preservation, narrow layout and i18n.');
} finally {
  if (browser) await browser.close();
  await server.close();
  await rm(temp, { recursive: true, force: true });
}
