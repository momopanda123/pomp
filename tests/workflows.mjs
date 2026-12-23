// Edge over the WebUI's disposable development host. No user workspace, execution engine or credentials.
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
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-workflows-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
let browser;
try {
  await server.listen(); await mkdir(screenshots, { recursive: true });
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run', '--disable-background-networking'] });
  const page = await browser.newPage(); const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  page.setDefaultTimeout(10000);
  page.setDefaultNavigationTimeout(30000);
  const id = key => `[data-testid="${key}"]`;
  const visible = selector => page.waitForSelector(selector, { visible: true });
  const click = async key => (await visible(`${id(key)}:not(:disabled)`)).click();
  const text = key => page.$eval(id(key), el => el.textContent);
  const value = key => page.$eval(id(key), el => el.value);
  const fill = async (key, content) => {
    await page.focus(id(key)); await page.keyboard.down('Control'); await page.keyboard.press('A'); await page.keyboard.up('Control');
    await page.keyboard.sendCharacter(content);
  };
  const commands = action => page.evaluate(a => window.pompMockHost.sent.filter(m => m.type === 'agentHooks/command' && m.payload.action === a).map(m => m.payload), action);
  const shot = name => page.screenshot({ path: path.join(screenshots, name + '-ko.png') });
  const rowId = async (prefix, name) => {
    const row = await page.waitForFunction((prefix, name) => [...document.querySelectorAll(`[data-testid^="${prefix}"]`)].find(el => el.textContent.includes(name) && el.getClientRects().length)?.dataset.testid.slice(prefix.length), {}, prefix, name);
    return row.jsonValue();
  };
  await page.setViewport({ width: 460, height: 830 });
  await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=ko-KR&autosend=0&wordCompletion=0&speed=3`);
  await page.waitForSelector(`${id('composer-input')}:enabled`, { visible: true, timeout: 30000 });
  await click('tab-agents'); assert.match(await text('agents-tab-running'), /작업기록/);
  await click('tab-work'); await click('work-tab-progress'); assert.match(await text('work-tab-progress'), /워크플로/);
  await click('workflow-create');
  const name = '변경 파일 점검'; const first = '변경된 파일 목록 확인'; const second = '수정 범위에 맞는 테스트 확인';
  await fill('workflow-name', name); await fill('workflow-task-0', second); await click('workflow-add-task');
  await click('workflow-save');
  assert.match(await text('workflow-editor'), /1~600/); assert.deepEqual(await commands('saveWorkflow'), []);
  await fill('workflow-task-1', first); await click('workflow-up-1');
  assert.equal(await value('workflow-task-0'), first); assert.equal(await value('workflow-task-1'), second);
  await click('workflow-add-task'); await click('workflow-remove-task-2');
  await page.setViewport({ width: 306, height: 730 });
  assert.equal(await page.$eval(id('workflow-editor'), el => el.scrollWidth <= el.clientWidth && [...el.querySelectorAll('button,textarea')].every(item => item.getBoundingClientRect().right <= innerWidth)), true);
  await shot('workflow-editor-narrow'); await page.setViewport({ width: 460, height: 830 });
  await click('workflow-save'); const workflow = await rowId('workflow-row-', name);
  assert.deepEqual((await commands('saveWorkflow'))[0].workflow, { name, tasks: [first, second] });
  assert.deepEqual(await commands('runWorkflow'), []);
  assert.equal(await page.evaluate(() => window.pompMockHost.sent.some(m => m.type === 'chat/send')), false);
  await click('workflow-create'); await fill('workflow-name', ` ${name} `); await fill('workflow-task-0', '다른 작업'); await click('workflow-save');
  assert.match(await text('workflow-editor'), /이미 사용/); await page.keyboard.press('Escape');
  await click(`workflow-run-${workflow}`);
  await page.waitForFunction(key => window.pompMockHost.automation.runs.some(run => run.ruleId === `workflow:${key}`), {}, workflow);
  await click('work-tab-automation'); await click('hooks-create'); await fill('hooks-name', '빌드 후 점검'); await click('automation-kind-workflow');
  await page.select(id('hooks-event'), 'ide.build.succeeded'); await click('hooks-save');
  assert.match(await text('hooks-editor'), /저장된 워크플로를 선택/);
  await page.select(id('hooks-workflow'), workflow); await visible(id('hooks-access-readOnly'));
  await page.focus(id('hooks-name'));
  await shot('workflow-automation'); await click('hooks-save');
  const rule = await rowId('hooks-rule-', '빌드 후 점검');
  assert.ok((await text(`hooks-rule-${rule}`)).includes(name));
  const saved = (await commands('save')).at(-1).rule;
  assert.equal(saved.action, 'workflow'); assert.equal(saved.workflowId, workflow); assert.equal(saved.enabled, false);
  assert.equal(saved.event, 'ide.build.succeeded'); assert.equal(saved.message, '');
  await click('work-tab-progress');
  assert.equal(await page.$eval(id(`workflow-delete-${workflow}`), el => el.disabled), true);
  assert.match(await text(`workflow-row-${workflow}`), /빌드 후 점검/);
  await click(`workflow-edit-${workflow}`); assert.equal(await value('workflow-task-0'), first);
  const renamed = '변경 검증'; await fill('workflow-name', renamed); await fill('workflow-task-1', '테스트 결과 요약'); await click('workflow-save');
  assert.equal(await rowId('workflow-row-', renamed), workflow); await shot('workflows');
  await click('work-tab-automation');
  assert.equal(await page.$(id('automation-use')), null);
  await click(`hooks-open-${rule}`);
  assert.equal(await value('hooks-workflow'), workflow);
  assert.equal(await page.$eval(id('hooks-workflow'), el => el.selectedOptions[0].textContent), renamed);
  await page.select(id('hooks-event'), 'schedule'); await fill('hooks-message', '요약은 한국어로'); await click('hooks-save');
  await visible(id(`hooks-next-${rule}`));
  const schedule = (await commands('save')).at(-1).rule;
  assert.equal(schedule.event, 'schedule'); assert.equal(schedule.workflowId, workflow); assert.equal(schedule.message, '요약은 한국어로');
  await click(`hooks-run-${rule}`);
  await page.waitForFunction(key => window.pompMockHost.automation.runs.some(run => run.ruleId === key), {}, rule);
  await click(`hooks-remove-${rule}`); await click('hooks-delete-yes');
  await page.waitForSelector(id(`hooks-rule-${rule}`), { hidden: true }); await click('work-tab-progress');
  await click(`workflow-delete-${workflow}`); await visible(id('workflow-delete-confirm')); await page.keyboard.press('Escape');
  await click(`workflow-delete-${workflow}`); await click('workflow-delete-confirm'); await page.waitForSelector(id(`workflow-row-${workflow}`), { hidden: true });
  await click('workflow-refresh'); await visible(`${id('workflow-create')}:enabled`); assert.equal(await page.$(id(`workflow-row-${workflow}`)), null);
  await click('work-tab-automation'); await click('hooks-create'); await click('automation-kind-workflow');
  assert.equal(await page.$eval(id('hooks-workflow'), el => [...el.options].some(o => o.value)), false);

  // 작업 저장: the live conversation workflow opens the list's editor with its tasks in plan order (abandoned ones left out).
  const base = `http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=ko-KR&autosend=0&wordCompletion=0&speed=3`;
  const openWork = async query => {
    await page.goto(base + query); await page.waitForSelector(`${id('composer-input')}:enabled`, { visible: true, timeout: 30000 });
    await click('tab-work'); await click('work-tab-progress'); await visible(id('plan-task-0-0'));
  };
  const taskValues = () => page.$$eval('[data-testid^="workflow-task-"]', els => els.map(el => el.value));
  await openWork('&work=1');
  await click('plan-edit-1-0'); await page.select(`${id('plan-task-form')} select`, 'abandoned'); await click('plan-task-save');
  await page.waitForFunction(key => document.querySelector(key)?.textContent.includes('중단'), {}, id('plan-task-1-0'));
  const combo = await page.$eval(id('plan-conversation'), el => ({
    label: el.querySelector('.plan-conversation-label')?.textContent ?? '',
    title: el.getAttribute('title') ?? '',
    hasIcon: !!el.querySelector('.plan-conversation-icon > *'),
  }));
  assert.ok(combo.hasIcon, 'Conversation combobox must render partner icon');
  assert.ok(combo.label.length > 0 && !combo.label.startsWith('('), combo.label);
  assert.match(combo.title, /^\([^)]+\) .+/);
  assert.doesNotMatch(combo.label, / — |에이전트:|· \d+\/\d+/);
  const planName = combo.label || '대화 워크플로';
  await click('plan-conversation'); await visible(id('plan-conversation-popover'));
  await shot('workflow-plan-picker');
  const firstOption = await page.$eval(`${id('plan-conversation-popover')} [role="option"]`, el => ({
    label: el.querySelector('.picker-label')?.textContent ?? '',
    hasIcon: !!el.querySelector('.picker-icon > *'),
  }));
  assert.ok(firstOption.hasIcon, 'Conversation combobox option must render partner icon');
  assert.ok(!firstOption.label.startsWith('('), firstOption.label);
  await page.keyboard.press('Escape'); await page.waitForSelector(id('plan-conversation-popover'), { hidden: true });
  await click('plan-save-workflow'); await visible(id('workflow-editor'));
  assert.equal(await value('workflow-name'), planName);
  assert.deepEqual(await taskValues(), ['주문 할인 규칙 정리', '할인 계산 테스트 작성', 'CalculateTotal 수정', '빌드와 테스트 실행']);
  assert.equal(await page.$(id('workflow-trimmed')), null);
  await fill('workflow-task-3', '빌드와 테스트 실행 후 결과 요약'); await shot('workflow-from-plan'); await click('workflow-save');
  const fromPlan = await rowId('workflow-row-', planName);
  assert.deepEqual((await commands('saveWorkflow')).at(-1).workflow,
    { name: planName, tasks: ['주문 할인 규칙 정리', '할인 계산 테스트 작성', 'CalculateTotal 수정', '빌드와 테스트 실행 후 결과 요약'] });
  await click(`workflow-edit-${fromPlan}`); assert.equal(await value('workflow-task-3'), '빌드와 테스트 실행 후 결과 요약'); await page.keyboard.press('Escape');
  // Saving the same conversation again gets a free name; an editor already open keeps its unsaved text.
  await click('plan-save-workflow'); await visible(id('workflow-editor'));
  assert.equal(await value('workflow-name'), `${planName} (2)`); await page.keyboard.press('Escape');
  await click('workflow-create'); await fill('workflow-name', '작성 중');
  await click('plan-save-workflow'); await visible(id('workflow-draft-error'));
  assert.match(await text('workflow-draft-error'), /편집 중인 워크플로/); assert.equal(await value('workflow-name'), '작성 중');
  await page.focus(id('workflow-name')); await page.keyboard.press('Escape'); await page.waitForSelector(id('workflow-editor'), { hidden: true });
  assert.equal((await commands('saveWorkflow')).length, 1);
  // An unnamed conversation (the engine's plan title is "새 대화"): the workflow is named like its tab, by its first question.
  await click('tab-chat'); await click('new-session');
  await page.waitForFunction(() => !document.querySelector('[data-testid="session-name"]')?.textContent.includes('Pomp 개발 세션'));
  const question = '결제 모듈의 예외 처리 점검';
  await fill('composer-input', question); await page.keyboard.press('Enter');
  await page.waitForFunction(q => document.querySelector('[data-testid="session-name"]')?.textContent.includes(q), {}, question);
  if (await page.$(`${id('stop')}:not(:disabled)`)) await click('stop');
  await click('tab-work'); await click('work-tab-progress');
  await click('plan-add'); await fill('plan-task-content', '예외 경로 목록 만들기'); await click('plan-task-save');
  await page.waitForFunction(key => document.querySelector(key)?.textContent.includes('예외 경로'), {}, id('plan-task-0-0'));
  const unnamedCombo = await page.$eval(id('plan-conversation'), el => ({
    label: el.querySelector('.plan-conversation-label')?.textContent ?? '',
    title: el.getAttribute('title') ?? '',
    hasIcon: !!el.querySelector('.plan-conversation-icon > *'),
  }));
  assert.ok(unnamedCombo.hasIcon, 'Unnamed conversation combobox must render partner icon');
  assert.equal(unnamedCombo.label, question);
  assert.match(unnamedCombo.title, /^\([^)]+\) /);
  assert.ok(unnamedCombo.title.endsWith(`) ${question}`), unnamedCombo.title);
  assert.doesNotMatch(unnamedCombo.label, / — |에이전트:|· \d+\/\d+/);
  await click('plan-save-workflow'); await visible(id('workflow-editor'));
  assert.equal(await value('workflow-name'), question);
  await page.focus(id('workflow-name')); await page.keyboard.press('Escape'); await page.waitForSelector(id('workflow-editor'), { hidden: true });
  // A plan longer than a workflow: the first 50 tasks, with a note.
  await openWork('&work=many');
  await click('plan-save-workflow'); await visible(id('workflow-trimmed'));
  const many = await taskValues();
  assert.equal(many.length, 50); assert.equal(many[0], '작업 1 테스트 보강'); assert.equal(many[49], '작업 50 테스트 보강');
  await click('workflow-save'); await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'agentHooks/command' && m.payload.action === 'saveWorkflow'));
  assert.equal((await commands('saveWorkflow')).at(-1).workflow.tasks.length, 50);
  // A fresh wheel gesture at either scroll edge belongs to the panel, not the workflow pager.
  await page.waitForSelector(id('workflow-editor'), { hidden: true });
  await page.evaluate(() => {
    const { root, sessionId } = window.pompMockHost.sent.findLast(m => m.type === 'agentHooks/command').payload;
    window.pompMockHost.emit({ type: 'agentHooks/state', payload: {
      root, sessionId, requestId: null, log: [], rules: [], autoForward: false, forwards: 0, maxForwards: 10,
      workflows: Array.from({ length: 50 }, (_, i) => ({ id: `w${i}`, name: `Workflow ${i}`, tasks: ['Check'], revision: 1 })),
    } });
  });
  const wheelAtEdge = async deltaY => {
    const start = await page.$eval('#work-progress', (panel, down) => {
      panel.scrollTop = down ? panel.scrollHeight : 0;
      return performance.now();
    }, deltaY > 0);
    await page.waitForFunction(start => performance.now() - start > 240, {}, start);
    const before = await text('workflow-pager');
    const uncanceled = await page.$eval(id('workflow-table'), (table, deltaY) =>
      table.dispatchEvent(new WheelEvent('wheel', { deltaY, bubbles: true, cancelable: true })), deltaY);
    assert.ok(uncanceled, 'Workflow wheel must leave native scrolling enabled');
    assert.equal(await text('workflow-pager'), before);
  };
  await visible(`${id('workflow-pager-next')}:enabled`);
  await wheelAtEdge(140);
  await click('workflow-pager-next'); await visible(`${id('workflow-pager-prev')}:enabled`);
  await wheelAtEdge(-140);
  await click('workflow-pager-prev'); await visible(id('workflow-row-w0'));
  assert.deepEqual(errors, []);
  console.log('PASS: workflow task order, narrow editor, validation, isolated run, disabled rule link, rename, schedule, run now, unlink and deletion; saving a conversation workflow (plan order, abandoned left out, edit before save, free name, open editor kept, 50-task cut).');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
