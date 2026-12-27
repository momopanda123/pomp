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
    // The first load compiles the page and takes about 6 s on an idle PC.
    await page.waitForSelector(`${id('composer-input')}:enabled`, { visible: true });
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
  const modes = await page.$$eval(`${id('knowledge-list')} select[data-mode]`, els => els.map(el => ({ testId: el.dataset.testid, value: el.value, mode: el.dataset.mode })));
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
  await observeKnowledge();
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
  const documentBody = `# SQL 마이그레이션 규칙\n\n${'이전 데이터 보존  \n'.repeat(700)}끝`;
  await page.focus(id('knowledge-text'));
  await page.keyboard.sendCharacter(documentBody);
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
  assert.equal(created.knowledge.body, documentBody);
  assert.equal((await knowledgeReply('create')).items.find(item => item.id === createdRow).body, documentBody);
  await click(`knowledge-edit-${createdRow}`);
  await visible(id('knowledge-editor'));
  assert.equal(await page.$eval(id('knowledge-mode'), el => el.value), 'auto');
  assert.equal(await page.$eval(id('knowledge-auto-retention'), el => el.value), 'turn');
  assert.equal(await page.$eval(id('knowledge-text'), el => el.value), documentBody);
  await page.focus(id('knowledge-text'));
  await page.keyboard.down('Control'); await page.keyboard.press('End'); await page.keyboard.up('Control');
  await page.keyboard.type(' v2');
  await shot('knowledge-edit-ko-dark');
  await page.select(id('knowledge-auto-retention'), 'session');
  await click('knowledge-save');
  await gone('knowledge-editor');
  const updated = (await frames('update')).at(-1);
  assert.equal(updated.knowledge.mode, 'auto');
  assert.equal(updated.knowledge.autoRetention, 'session');
  assert.equal(updated.knowledge.body, `${documentBody} v2`);
  await click(`knowledge-edit-${createdRow}`);
  assert.equal(await page.$eval(id('knowledge-text'), el => el.value), `${documentBody} v2`);
  await click('knowledge-cancel');
  await gone('knowledge-editor');

  // 2. Light mode + narrow 320px check (no horizontal overflow).
  await openKnowledge('ko', 'light', 320);
  await visible(id('knowledge-list'));
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth);
  assert.equal(overflow, false, 'Knowledge view must not overflow horizontally at 320px width');
  await shot('knowledge-ko-light-narrow');

  // 3. English mode check.
  await openKnowledge('en', 'dark', 520);
  const enOptions = await page.$eval(`${id('knowledge-list')} select[data-mode]`, el => [...el.options].map(o => o.textContent));
  assert.deepEqual(enOptions, ['Pinned', 'Auto', 'Manual']);

  const dialog = 'knowledge-update-dialog';
  const model = 'knowledge-update-model';
  const thinking = 'knowledge-update-thinking';
  const confirm = 'knowledge-update-confirm';
  const later = 'knowledge-update-later';
  const watchProgress = () => page.evaluate(() => {
    window.updateProgress = [];
    new MutationObserver(() => {
      const bar = document.querySelector('[data-testid="knowledge-update-progress"] [role="progressbar"]');
      if (!bar) return;
      const percent = parseInt(bar.firstElementChild.style.width);
      const value = Number(bar.getAttribute('aria-valuenow')), total = Number(bar.getAttribute('aria-valuemax'));
      window.updateProgress.push({ value, total, percent, status: window.lastKnowledge?.summaryJob?.status });
    }).observe(document.body, { attributes: true, childList: true, subtree: true });
  });
  const history = () => page.evaluate(() => window.updateProgress);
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
  assert.match(prompt, /Update POMP/);
  assert.match(prompt, /Project knowledge\s*3/);
  assert.doesNotMatch(prompt, /All my projects|User knowledge|Global knowledge|Coding conventions|Review checklist/);
  const zOrder = await page.evaluate(() => ({
    backdrop: Number(getComputedStyle(document.querySelector('.agents-modal-backdrop')).zIndex),
    tabbar: Number(getComputedStyle(document.querySelector('.tabbar')).zIndex),
  }));
  assert.ok(zOrder.backdrop > zOrder.tabbar, `Modal backdrop z-index (${zOrder.backdrop}) must exceed tabbar (${zOrder.tabbar})`);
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
  await visible(id('knowledge-update-progress'));
  assert.equal(await page.$(id('knowledge-update-close')), null);
  await updateState(false);
  assert.match(await text(dialog), /Check the project file/);
  await pushBlocked(['project']);
  await page.waitForFunction(sel => document.querySelector(sel)?.innerText.includes('Check or restore the file'), { timeout: 8000 }, id(dialog));
  await visible(`${id(confirm)}:enabled`);
  assert.equal(await text(confirm), 'Retry');
  const deferrals = (await frames('deferMigration')).length;
  await click(later);
  await gone(dialog);
  assert.equal((await frames('deferMigration')).length, deferrals, 'An error without a plan must not reuse the previous approval');

  // A clean workspace stays quiet. A real read error can be the only update signal, with no plan ID.
  await openKnowledge('ko', 'dark', 320, 'knowledge=empty&accounts=openai');
  await gone(dialog);
  const emptyRoot = (await frames('refresh')).at(-1).root;
  const readError = () => page.evaluate(root => window.pompMockHost.emit({ type: 'knowledge/state', payload: {
    root, items: [], selected: [], migration: { blocked: ['project'], needsModel: false, error: '프로젝트: 파일 확인·복구 필요' },
  } }), emptyRoot);
  await readError();
  await visible(id(dialog));
  await chooseModel('openai');
  await visible(`${id(thinking)}:enabled`);
  assert.equal(await text(confirm), '다시 시도');
  await click(later);
  await gone(dialog);
  await readError();
  await visible(id('shell-more-badge'));
  await gone(dialog);
  await click('shell-more');
  await click('shell-menu-update');
  await click(confirm);
  await gone(dialog);
  await gone('shell-more-badge');
  assert.deepEqual(await frames('migrate'), []);

  // A read error has no approval token. Retry must rescan first, not reuse a stale plan or lose the selected model.
  await load('ko', 'dark', 320, 'knowledge=project&accounts=openai,openai-codex');
  await visible(id(dialog));
  const rootForRetry = (await frames('refresh')).at(-1).root;
  await page.evaluate(root => window.pompMockHost.emit({ type: 'knowledge/state', payload: {
    root, items: [], selected: [], migration: { blocked: [], needsModel: false, error: '대화: 파일을 읽을 수 없습니다.' },
  } }), rootForRetry);
  await page.waitForFunction(sel => document.querySelector(sel)?.innerText.includes('대화: 파일'), {}, id(dialog));
  await chooseModel('openai');
  await page.select(id(thinking), 'high');
  await fitsNarrow(dialog);
  await shot('update-read-error-ko');
  const beforeRetry = (await frames('refresh')).length;
  await click(confirm);
  await visible(id('knowledge-update-target'));
  assert.equal((await frames('refresh')).length, beforeRetry + 1);
  assert.deepEqual(await frames('migrate'), []);
  assert.equal(await page.$eval(id(model), el => el.value), JSON.stringify(['openai', 'gpt-6-luna']));
  assert.equal(await page.$eval(id(thinking), el => el.value), 'high');
  await click(confirm);
  await gone(dialog);
  const [rescanned] = await frames('migrate');
  assert.deepEqual([rescanned.provider, rescanned.modelId, rescanned.thinkingLevel], ['openai', 'gpt-6-luna', 'high']);

  // 4b. Local updates keep both selectors visible and work even without a model.
  await load('ko', 'dark', 320, 'knowledge=deterministic&models=error');
  await visible(id(dialog));
  const detText = await text(dialog);
  assert.match(detText, /POMP 업데이트/);
  assert.match(detText, /API 키\s*2개/);
  assert.match(detText, /스킬 설정\s*3개/);
  assert.match(detText, /프로젝트 역할\s*1개/);
  assert.match(detText, /작업 영역 데이터\s*2개/);
  await visible(`${id(model)}:disabled`);
  await visible(`${id(thinking)}:disabled`);
  assert.doesNotMatch(detText, /모델 없이/);
  await visible(`${id(confirm)}:enabled`);
  await page.evaluate(() => window.pompMockHost.knowledge.setBatchDelay(250));
  await click(confirm);
  await visible(id('knowledge-update-progress'));
  await visible(id('knowledge-update-progress-bar'));
  assert.equal(await page.$('.knowledge-activity'), null, 'No progress panel may appear above chat box');
  assert.equal(await page.$(id('knowledge-update-close')), null, 'Close X button must be hidden while running');
  assert.equal(await page.$(id(later)), null, 'Later button must be hidden while running');
  await page.keyboard.press('Escape');
  await visible(id(dialog));
  await fitsNarrow(dialog);
  await shot('update-deterministic-progress-ko-dark-narrow');
  await gone(dialog);
  await gone('shell-more-badge');
  assert.equal(await page.$eval('.app', el => el.hasAttribute('inert')), false, 'App must not remain inert after deterministic update finishes');

  // 4c. Even without a catalog, local settings can be updated. The remaining knowledge still needs consent.
  await load('en', 'light', 320, 'knowledge=migrate&models=error');
  await visible(`${id(model)}:disabled`);
  await observeKnowledge();
  assert.match(await text(dialog), /API keys are updated first/);
  await page.evaluate(() => window.pompMockHost.knowledge.setBatchDelay(120));
  await click(confirm);
  await visible(id('knowledge-update-progress'));
  await page.waitForFunction(sel => document.querySelector(sel)?.innerText.includes('No model available'), { timeout: 8000 }, id(dialog));
  await visible(`${id(confirm)}:disabled`);
  const offline = await frames('migrate');
  assert.equal(offline.length, 1);
  assert.equal(offline[0].provider, undefined);
  assert.equal(offline[0].modelId, undefined);
  const remaining = await page.evaluate(() => window.lastKnowledge.migration);
  assert.notEqual(remaining.planId, offline[0].planId);
  assert.deepEqual(remaining.categories.map(c => c.id), ['knowledgeProject', 'knowledgeUser']);
  await click(later);
  await gone(dialog);
  assert.equal((await frames('deferMigration')).at(-1).planId, remaining.planId);

  // 4d. A new plan wins over old results. A local-only update leaves retries available without opening a success or stale result dialog.
  const accounts = 'accounts=openai,openai-codex';
  for (const priorJob of ['paused', 'oversize']) {
    await load('en', 'light', 520, `knowledge=deterministic&priorJob=${priorJob}&${accounts}`);
    await visible(id('knowledge-update-target'));
    assert.equal(await page.$(id('knowledge-job-retry')), null);
    await observeKnowledge();
    await page.evaluate(() => window.pompMockHost.knowledge.setBatchDelay(60));
    await click(confirm);
    await visible(id('knowledge-update-progress'));
    await gone(dialog);
    const old = await page.evaluate(() => window.lastKnowledge.summaryJob);
    assert.ok(old.jobId);
    await click('shell-more');
    await click('shell-menu-update');
    await click('knowledge-job-retry');
    await visible(id(model));
    assert.deepEqual(await frames('retryReoptimize'), [], 'Reselecting a model must wait for confirmation');
    await click('knowledge-update-close');
    await gone(dialog);
    await showKnowledge();
    await click('knowledge-refresh');
    await click('knowledge-job-retry');
    await chooseModel('openai-codex');
    await page.select(id(thinking), 'high');
    await click(confirm);
    await gone(dialog);
    const [resumed] = await frames('retryReoptimize');
    assert.deepEqual([resumed.jobId, resumed.provider, resumed.modelId, resumed.thinkingLevel], [old.jobId, 'openai-codex', 'gpt-6-luna', 'high']);
    assert.deepEqual(await frames('reoptimize'), [], 'Changing models must not include unrelated knowledge');
    assert.equal(await page.evaluate(() => window.lastKnowledge.summaryJob.completed), 1);
  }

  // An empty item is terminal even when a different item needs another attempt.
  await openKnowledge('en', 'light', 520, accounts);
  await observeKnowledge();
  await click('knowledge-create');
  await page.type(id('knowledge-name'), 'No material yet');
  await click('knowledge-save');
  await gone('knowledge-editor');
  const materials = () => page.evaluate(() => window.lastKnowledge.items.map(({ id, body, anchors, proposals }) => ({ id, body, anchors, proposals })));
  const beforeBatch = await materials();
  await page.evaluate(() => {
    const { root, summaryPlanId } = window.lastKnowledge;
    window.pompMockHost.knowledge.setBatchDelay(60);
    window.pompMockHost.knowledge.failNextBatchItem('Temporary failure');
    window.chrome.webview.postMessage({ type: 'knowledge/command', payload: {
      root, action: 'reoptimize', requestId: 'mixed-batch', planId: summaryPlanId, provider: 'openai', modelId: 'gpt-6-luna',
    } });
  });
  await visible(`${id('knowledge-job-retry')}:enabled`);
  const mixed = await page.evaluate(() => window.lastKnowledge.summaryJob);
  assert.deepEqual([mixed.skipped, mixed.failed, mixed.completed], [1, 1, mixed.total - 2]);
  await click('knowledge-job-retry');
  await page.waitForFunction(() => window.lastKnowledge.summaryJob?.status === 'completed' && !window.lastKnowledge.summaryJob.failed, { timeout: 8000 });
  const retried = await page.evaluate(() => window.lastKnowledge.summaryJob);
  assert.deepEqual([retried.completed, retried.skipped, retried.total], [mixed.total - 1, 1, mixed.total]);
  assert.deepEqual(await materials(), beforeBatch);
  await gone(dialog);
  await click('knowledge-refresh');
  await knowledgeReply('refresh');
  await gone(dialog);

  const blankId = await page.evaluate(() => window.lastKnowledge.items.find(item => item.name === 'No material yet').id);
  await click(`knowledge-edit-${blankId}`);
  assert.equal(await page.$eval(id('knowledge-text'), el => el.value), '');
  await page.select(id('knowledge-mode'), 'manual');
  await click('knowledge-save');
  await gone('knowledge-editor');
  assert.equal((await frames('update')).at(-1).knowledge.body, undefined);
  assert.equal((await materials()).find(item => item.id === blankId).body, '');
  await click(`knowledge-edit-${blankId}`);
  await page.type(id('knowledge-text'), 'First saved material');
  await click('knowledge-save');
  await gone('knowledge-editor');
  assert.equal((await frames('update')).at(-1).knowledge.body, 'First saved material');
  assert.equal((await materials()).find(item => item.id === blankId).body, 'First saved material');
  await click(`knowledge-edit-${blankId}`);
  await page.focus(id('knowledge-text'));
  await page.keyboard.down('Control'); await page.keyboard.press('A'); await page.keyboard.up('Control'); await page.keyboard.press('Backspace');
  await click('knowledge-save');
  await gone('knowledge-editor');
  assert.equal((await frames('update')).at(-1).knowledge.body, '');
  assert.equal((await materials()).find(item => item.id === blankId).body, '');

  // 5. Online mixed plan: apply local settings before model consent, then keep cancellation and retries in the same dialog.
  await load('ko', 'dark', 320, `knowledge=migrate&${accounts}`);
  await visible(id(dialog));
  await observeKnowledge();
  const both = await text(dialog);
  assert.match(both, /POMP 업데이트/);
  assert.match(both, /프로젝트 지식\s*3개/);
  assert.match(both, /전역 지식\s*1개/);
  assert.match(both, /API 키\s*2개/);
  assert.doesNotMatch(both, /AI로 다시 요약|기존 지식 보존|Coding conventions|My conventions/);
  assert.equal(await text(later), '나중에');
  await noPillsOrCheckbox();
  await chooseModel('openai-codex');
  await visible(`${id(thinking)}:enabled`);
  await visible(`${id(confirm)}:enabled`);
  await page.keyboard.press('Escape');
  await gone(dialog);
  await showKnowledge();
  await gone('knowledge-update');
  const [escaped] = await frames('deferMigration');
  assert.ok(escaped.planId);
  // Preload an authenticated catalog before reopening: missing models must not be what forces the local step.
  await page.evaluate(() => {
    const bridge = window.chrome.webview;
    bridge.addEventListener('message', ({ data }) => {
      if (data.type === 'setup/state' && data.payload.requestId === 'preload-models') window.availableModels = data.payload.models;
    });
    bridge.postMessage({ type: 'setup/command', payload: { action: 'listModels', requestId: 'preload-models' } });
  });
  await page.waitForFunction(() => window.availableModels?.some(m => m.provider === 'openai'), { timeout: 8000 });
  await click('knowledge-create');
  await page.type(id('knowledge-name'), '프로젝트 지식');
  await page.type(id('knowledge-text'), '업데이트 후 이 프로젝트에 저장');
  await click('knowledge-scope-project');
  await visible(`${id('knowledge-save')}:disabled`);
  await shot('knowledge-project-scope-pending');
  await click('knowledge-scope-update');
  await chooseModel('openai-codex');
  await page.select(id(thinking), 'high');
  await page.evaluate(() => window.pompMockHost.knowledge.setBatchDelay(120));
  await watchProgress();
  await click(confirm);
  await visible(id('knowledge-update-progress'));
  await visible(`${id(model)}:enabled`);
  assert.equal(await page.$eval(id(model), el => el.value), JSON.stringify(['openai-codex', 'gpt-6-luna']));
  assert.equal(await page.$eval(id(thinking), el => el.value), 'high');
  const [local] = await frames('migrate');
  assert.equal(local.planId, escaped.planId);
  assert.deepEqual([local.provider, local.modelId, local.thinkingLevel, local.server], [undefined, undefined, undefined, undefined]);
  const aiPlan = await page.evaluate(() => window.lastKnowledge.migration);
  assert.ok(aiPlan.planId && aiPlan.planId !== escaped.planId);
  assert.doesNotMatch(await text(dialog), /API 키/);
  await chooseModel('openai');
  await page.select(id(thinking), 'high');
  assert.equal(await page.$eval(id(thinking), el => el.value), 'high');
  await fitsNarrow(dialog);
  await shot('knowledge-update-ai-ko-dark-narrow');
  await page.evaluate(() => window.pompMockHost.knowledge.setBatchDelay(30_000));
  await click(confirm);
  await visible(id('knowledge-update-progress'));
  await visible(`${id('knowledge-job-cancel')}:enabled`);
  assert.equal(await page.$('.knowledge-activity'), null, 'No separate progress strip above chat box');
  assert.equal(await page.$(id('knowledge-update-close')), null, 'Close X button must stay hidden while running');
  assert.equal(await page.$(id(later)), null, 'Later button must stay hidden while running');
  await page.keyboard.press('Escape');
  await visible(id(dialog));
  assert.equal(await page.$eval('.app', el => el.hasAttribute('inert')), true, 'App behind modal must stay inert while running');
  const [, consented] = await frames('migrate');
  assert.equal(consented.planId, aiPlan.planId);
  assert.equal(consented.root, escaped.root);
  assert.deepEqual([consented.provider, consented.modelId, consented.thinkingLevel], ['openai', 'gpt-6-luna', 'high']);
  assert.equal(consented.server, undefined);
  assert.deepEqual(await frames('reoptimize'), [], 'Migration consent must not start a second whole-library batch');
  const job = await page.evaluate(() => window.lastKnowledge.summaryJob);
  assert.ok(job.jobId && job.current && job.thinkingLevel === 'high');
  const progress = await text('knowledge-update-progress');
  assert.match(progress, /업데이트 중/);
  assert.match(progress, /3\s*\/\s*6\s*\(50%\)/);
  assert.match(progress, /높음/);
  assert.ok(progress.includes(job.current));
  await fitsNarrow(dialog);
  await shot('knowledge-job-ko-dark-narrow');
  await click('knowledge-job-cancel');
  await visible(`${id('knowledge-job-retry')}:enabled`);
  await visible(`${id('knowledge-update-close')}:enabled`);
  assert.equal((await frames('cancelReoptimize')).at(-1).jobId, job.jobId);
  await page.evaluate(() => {
    window.pompMockHost.knowledge.setBatchDelay(40);
    window.pompMockHost.knowledge.failNextBatchItem('Invalid model response');
  });
  await click('knowledge-job-retry');
  await page.waitForFunction(() => window.lastKnowledge.summaryJob?.status === 'completed' && window.lastKnowledge.summaryJob.failed === 1, { timeout: 8000 });
  await visible(`${id('knowledge-job-retry')}:enabled`);
  assert.match(await text(dialog), /업데이트 확인 필요/);
  assert.match(await text(dialog), /Invalid model response/);
  assert.match(await text('knowledge-update-progress'), /5\s*\/\s*6\s*\(83%\)/);
  await click('knowledge-job-retry');
  await page.waitForFunction(() => window.lastKnowledge.summaryJob?.status === 'completed' && window.lastKnowledge.summaryJob.failed === 0, { timeout: 8000 });
  assert.equal(await page.evaluate(() => window.lastKnowledge.summaryJob.completed), 3);
  assert.equal((await frames('retryReoptimize')).at(-1).jobId, job.jobId);
  await gone(dialog);
  const samples = await history();
  assert.deepEqual([...new Set(samples.map(p => p.value))], [0, 1, 2, 3, 4, 5, 6]);
  assert.ok(samples.every((p, i) => p.total === 6 && (!i || p.percent >= samples[i - 1].percent)),
    'File conversion, renewed consent, model processing and retries must share one nondecreasing bar');
  assert.ok(samples.every(p => p.percent !== 100 || (p.status === 'completed' && p.value === 6)));
  assert.equal(samples.at(-1).percent, 100);
  assert.equal(await page.$('.knowledge-activity'), null, 'No progress strip after completion');
  // The persisted terminal job must not bring back a success banner on refresh or tab changes.
  await click('knowledge-refresh');
  await visible(`${id('knowledge-refresh')}:enabled`);
  await gone(dialog);
  await click('tab-chat');
  assert.equal(await page.$('.knowledge-activity'), null);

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
  const user = matches.find(m => /\bglobal\b/i.test(m.label));
  const project = matches.find(m => /\bproject\b/i.test(m.label));
  assert.ok(user && project && user.key !== project.key, 'Each duplicate must display its own scope');
  for (const match of [user, project]) assert.match(match.label, /coding conventions/i);
  await shot('knowledge-duplicates-en-light');
  await click(user.key);
  await visible(`${id('knowledge-save')}:enabled`);
  const userId = user.key.slice('knowledge-name-match-'.length);
  await page.evaluate(id => window.pompMockHost.knowledge.change(id), userId);
  await visible(`${id('knowledge-save')}:disabled`);
  assert.deepEqual(await frames('append'), []);
  const twins = await page.evaluate(() => window.lastKnowledge.items.filter(item => item.name.toLowerCase() === 'coding conventions')
    .map(({ id, revision, scope, rowHash }) => ({ id, revision, scope, expectedHash: rowHash })));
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
  assert.deepEqual((await frames('append')).map(({ id, revision, scope, expectedHash, text, anchor }) => ({ id, revision, scope, expectedHash, text, anchor })), [
    { ...target('user'), text: note, anchor: undefined },
    { ...target('project'), text: lines, anchor },
  ]);
  for (const [scope, own, other] of [['user', note, lines], ['project', lines, note]]) {
    await click(`knowledge-edit-${target(scope).id}`);
    const body = await page.$eval(id('knowledge-text'), el => el.value);
    assert.ok(body.includes(own) && !body.includes(other), `Only ${scope} should receive its selected text`);
    if (scope === 'project') assert.ok(body.endsWith(`\n\n\`src/Rules.cs\` lines 21–22:\n\`\`\`\n${lines}\n\`\`\``));
    await click('knowledge-cancel');
  }

  // A unique exact name appends the full Markdown, not a new document with the same name.
  const single = await page.evaluate(() => {
    const { id, revision, name } = window.lastKnowledge.items.find(item => item.name === 'Review checklist');
    return { id, revision, name };
  });
  await click('knowledge-create');
  await page.type(id('knowledge-name'), single.name);
  await visible(id('knowledge-existing'));
  await page.focus(id('knowledge-text'));
  await page.keyboard.sendCharacter(documentBody);
  await click('knowledge-save');
  await gone('knowledge-editor');
  const added = (await frames('append')).at(-1);
  assert.deepEqual([added.id, added.revision, added.text], [single.id, single.revision, documentBody]);
  const appended = (await knowledgeReply('append')).items.find(item => item.id === single.id);
  assert.ok(appended.body.startsWith('Check error paths first.') && appended.body.endsWith(`\n\n${documentBody}`));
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

  // 8. A new AI plan replaces an earlier failed job; retrying its replacement cannot silently change the endpoint.
  const serverOptions = 'knowledge=project&priorJob=failed&localServers=1&accounts=openai-codex,local-box-1';
  const loopback = { address: 'http://127.0.0.1:8080/v1', api: 'openai-responses' };
  const changeServer = () => page.evaluate(server => window.chrome.webview.postMessage({ type: 'setup/command', payload: {
    action: 'saveLocalServer', requestId: 'change-endpoint', id: 'local-box-1', name: 'Box 1', ...server,
  } }), loopback);
  await load('ko', 'dark', 320, serverOptions);
  await visible(id(dialog));
  await chooseModel('local-box-1', 'llama3.2');
  assert.doesNotMatch(await text(dialog), /Previous job interrupted/);
  await observeKnowledge();
  await page.evaluate(() => window.pompMockHost.knowledge.setBatchDelay(30_000));
  await click(confirm);
  await visible(id('knowledge-update-progress'));
  await visible(`${id('knowledge-job-cancel')}:enabled`);
  const [serverUpdate] = await frames('migrate');
  assert.deepEqual(serverUpdate.server, { address: 'http://10.0.0.1:8000/v1', api: 'openai-completions' });
  const localJob = await page.evaluate(() => window.lastKnowledge.summaryJob);
  assert.equal(localJob.total, 2, 'Only converted non-candidates belong in this batch');
  await click('knowledge-job-cancel');
  await visible(`${id('knowledge-job-retry')}:enabled`);
  await changeServer();
  // Non-shared local server edits apply live without requiring an engine restart, while still blocking silent batch retry on a changed endpoint.
  await visible(`${id('knowledge-job-retry')}:enabled`);
  await click('knowledge-job-retry');
  await visible(`${id(dialog)} [role="alert"]`);
  assert.match(await text(dialog), /Start a new batch/);
  const [retry] = await frames('retryReoptimize');
  assert.equal(retry.jobId, localJob.jobId);
  assert.equal(retry.server, undefined);
  await chooseModel('local-box-1', 'llama3.2');
  await page.evaluate(() => window.pompMockHost.knowledge.setBatchDelay(60));
  await click(confirm);
  await gone(dialog);
  const [, approved] = await frames('retryReoptimize');
  assert.equal(approved.jobId, localJob.jobId);
  assert.deepEqual(approved.server, loopback);
  assert.equal(await page.evaluate(() => window.lastKnowledge.summaryJob.completed), localJob.total);
  assert.deepEqual(await frames('reoptimize'), []);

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

  // Two quick ticks, the first refused: the second is still applied, without the refused one.
  await openKnowledge('ko', 'dark', 460);
  await click('tab-chat');
  await click('context-chip');
  await visible(id('basket-knowledge'));
  const ticks = await page.evaluate(() => {
    const { webview } = window.chrome;
    const post = webview.postMessage;
    window.sentSelections = [];
    webview.postMessage = function (message) {
      if (message.type !== 'knowledge/command' || message.payload.action !== 'select') return post.call(this, message);
      window.sentSelections.push(message.payload.ids);
      if (window.sentSelections.length > 1) return post.call(this, message);
      setTimeout(() => window.pompMockHost.emit({ type: 'knowledge/state', payload: { root: message.payload.root, requestId: message.payload.requestId, error: 'Refused here' } }), 100);
    };
    const boxes = [...document.querySelectorAll('[data-testid="basket-knowledge"] input:not(:checked)')].slice(0, 2);
    for (const box of boxes) box.click();
    return boxes.map(box => box.dataset.testid.slice('basket-knowledge-'.length));
  });
  assert.equal(ticks.length, 2);
  await visible(`${id(`basket-knowledge-${ticks[1]}`)}:checked`);
  await visible(id('basket-knowledge-error'));
  const [refusedIds, appliedIds] = await page.evaluate(() => window.sentSelections);
  assert.ok(refusedIds.includes(ticks[0]) && appliedIds.includes(ticks[1]) && !appliedIds.includes(ticks[0]), JSON.stringify([refusedIds, appliedIds]));
  assert.equal(await page.$(`${id(`basket-knowledge-${ticks[0]}`)}:checked`), null);

  // The basket always shows both groups. A rule is ticked until this conversation leaves it out; a disabled rule is not listed.
  const basketGroups = () => page.$$eval('.context-basket .view-section', sections => sections.map(section =>
    [section.dataset.sectionKey, section.querySelector('.view-section-status').innerText.trim()]));
  await openKnowledge('ko', 'dark', 460, 'knowledge=empty&rules=empty');
  await click('tab-chat');
  await click('context-chip');
  await visible(id('basket-rules-section'));
  assert.deepEqual((await basketGroups()).slice(-2), [['context-knowledge', '0'], ['context-rules', '0']]);
  await shot('basket-empty');
  await openKnowledge('ko', 'dark', 460);
  await click('tab-chat');
  await click('context-chip');
  await visible(`${id('basket-rule-project:csharp-style')}:checked`);
  assert.equal(await page.$(id('basket-rule-project:legacy-rule')), null);
  assert.deepEqual((await basketGroups()).at(-1), ['context-rules', '2']);
  await click('basket-rule-project:csharp-style');
  await visible(`${id('basket-rule-project:csharp-style')}:enabled:not(:checked)`);
  assert.equal(await page.evaluate(() => document.activeElement.dataset.testid), 'basket-rule-project:csharp-style', 'A tick must keep the keyboard focus');
  assert.deepEqual((await frames('selectRule')).map(({ id, on }) => ({ id, on })), [{ id: 'project:csharp-style', on: false }]);
  assert.deepEqual((await basketGroups()).at(-1), ['context-rules', '1']);
  await shot('basket-rules');
  // A refusal is shown in the conversation it was given in, not in the next one.
  await page.evaluate(() => {
    const { webview } = window.chrome;
    const post = webview.postMessage;
    webview.postMessage = function (message) {
      if (message.type !== 'knowledge/command' || message.payload.action !== 'selectRule') return post.call(this, message);
      webview.postMessage = post;
      setTimeout(() => window.pompMockHost.emit({ type: 'knowledge/state', payload: { root: message.payload.root, requestId: message.payload.requestId, error: 'Refused here' } }));
    };
  });
  await click('basket-rule-project:csharp-style');
  await visible(id('basket-rules-error'));
  await click('new-session');
  await gone('basket-rules-error');
  await click('context-chip');
  await visible(`${id('basket-rule-project:csharp-style')}:enabled`);
  assert.equal(await page.$(id('basket-rules-error')), null);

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

  // Role editor knowledge checklist keeps a fixed height with scrolling and paging, preserving toggles across pages.
  await click('agents-tab-roles');
  await click('roles-scope-project');
  await click('role-edit-architect');
  await visible(id('role-knowledge-box'));
  const smallHeight = await page.$eval(id('role-knowledge-box'), el => Math.round(el.getBoundingClientRect().height));
  assert.equal(smallHeight, 136);
  const manyIds = Array.from({ length: 15 }, (_, index) => `paged-k-${index + 1}`);
  await page.evaluate(ids => {
    const snapshot = window.lastKnowledge;
    const base = snapshot.items[0];
    const items = ids.map((id, index) => ({
      ...base,
      id,
      name: `Paged Knowledge ${index + 1}`,
      roles: [],
      teams: [],
      candidate: false,
      body: `Paged document ${index + 1}`, anchors: [], proposals: [],
    }));
    window.pompMockHost.emit({ type: 'knowledge/state', payload: { ...snapshot, requestId: null, hidden: 0, items } });
  }, manyIds);
  await visible(id('role-knowledge-pager'));
  await page.$eval(id('role-knowledge-field'), el => el.scrollIntoView({ block: 'center' }));
  await shot('role-knowledge-paged');
  const largeMetrics = await page.$eval(id('role-knowledge-box'), el => ({
    height: Math.round(el.getBoundingClientRect().height),
    scrollHeight: el.scrollHeight,
    clientHeight: el.clientHeight,
    rows: el.querySelectorAll('li').length,
  }));
  assert.equal(largeMetrics.height, smallHeight);
  assert.equal(largeMetrics.rows, 10);
  assert.ok(largeMetrics.scrollHeight > largeMetrics.clientHeight, '10 rows should scroll inside fixed box');
  await click(`role-knowledge-${manyIds[0]}`);
  await click('role-knowledge-pager-next');
  await visible(id(`role-knowledge-${manyIds[10]}`));
  await click(`role-knowledge-${manyIds[10]}`);
  await click('role-knowledge-pager-prev');
  await visible(`${id(`role-knowledge-${manyIds[0]}`)}:checked`);
  await click('role-knowledge-pager-next');
  await visible(`${id(`role-knowledge-${manyIds[10]}`)}:checked`);
  await page.keyboard.press('Escape');

  assert.deepEqual(errors, []);
  console.log('PASS: knowledge modes, consent, trust, model binding, duplicate targets, selection and assignment preservation, narrow layout and i18n.');
} finally {
  if (browser) await browser.close();
  await server.close();
  await rm(temp, { recursive: true, force: true });
}
