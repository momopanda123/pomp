// Real React Knowledge <-> Rules interop, direct .md/.mdc file open, and clickable code anchor jump in disposable Edge.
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
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-kn-rules-'));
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
  const sentOf = (type, action) => page.evaluate((t, a) =>
    window.pompMockHost.sent.filter(m => m.type === t && m.payload.action === a).map(m => m.payload), type, action);
  const lastRuleCommand = async action => {
    const command = (await sentOf('rules/command', action)).at(-1);
    delete command.requestId;
    return command;
  };
  const formControls = key => page.$$eval(`${id(key)} :is(input, textarea, select, [role="switch"])`, nodes => nodes.map(el => el.dataset.testid));
  const fieldValue = key => page.$eval(id(key), el => el.value);
  const shot = async name => { if (shotDir) await page.screenshot({ path: path.join(shotDir, `${name}.png`) }); };
  const load = async (locale, theme, width) => {
    await page.setViewport({ width, height: 820 });
    await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=${locale}&theme=${theme}&autosend=0&speed=3`);
    await visible(`${id('composer-input')}:enabled`);
    await click('tab-tools');
    await click('tools-tab-knowledge');
    await visible(`${id('knowledge-create')}:enabled`);
  };
  const fitsNarrow = async key => {
    const overflow = await page.$eval(id(key), panel => {
      const viewport = document.documentElement;
      const clipped = [viewport, panel].filter(el => el.scrollWidth > el.clientWidth + 1);
      for (const control of panel.querySelectorAll('button, select, input[type="checkbox"]')) {
        const bounds = control.getBoundingClientRect();
        if (bounds.width === 0 && bounds.height === 0) continue;
        if (bounds.left < -1 || bounds.right > viewport.clientWidth + 1) clipped.push(control);
      }
      return clipped.map(el => el.dataset.testid || el.tagName);
    });
    assert.deepEqual(overflow, [], `${key} must fit at 320px without horizontal scrolling or clipped controls`);
  };

  if (shotDir) await mkdir(shotDir, { recursive: true });

  // 1. File, code and rule shortcuts live in Edit; no expandable sources or counts in the table.
  await load('ko', 'dark', 520);
  const firstId = await page.$eval('[data-knowledge-id]', el => el.dataset.knowledgeId);
  assert.ok(firstId, 'Expected seeded knowledge row');

  assert.doesNotMatch(await page.$eval(id('knowledge-list'), el => el.innerText), /자료/);
  assert.equal(await page.$(`${id('knowledge-list')} :is([aria-expanded], [aria-label="VS에서 열기"], [aria-label="규칙으로"], [data-testid^="knowledge-count-"], [data-testid^="knowledge-anchor-open-"])`), null);
  await shot('knowledge-list-ko-dark');
  await click(`knowledge-edit-${firstId}`);
  await visible(id('knowledge-editor-file'));
  await visible(id('knowledge-editor-to-rule'));
  await shot('knowledge-editor-ko-dark');

  // Click code anchor button -> sends openAnchor with exact path & startLine
  const anchorBtn = await visible('[data-testid^="knowledge-anchor-open-"]:enabled');
  await anchorBtn.click();
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'knowledge/command' && m.payload.action === 'openAnchor'));
  const anchorCmd = (await sentOf('knowledge/command', 'openAnchor')).at(-1);
  assert.equal(anchorCmd.path, 'src/Pomp.Core/Features/KnowledgeStore.cs');
  assert.equal(anchorCmd.line, 40);

  await click('knowledge-editor-open-file');
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'knowledge/command' && m.payload.action === 'open'));
  assert.deepEqual((await sentOf('knowledge/command', 'open')).map(cmd => cmd.id), [firstId]);
  assert.match(await page.$eval(`${id('knowledge-editor-file')} code`, el => el.innerText), /\.md$/);
  await click('knowledge-editor-to-rule');
  await visible(id('knowledge-to-rule-dialog'));
  assert.equal(await fieldValue('knowledge-to-rule-mode'), 'pinned');
  await shot('knowledge-to-rule-ko-dark');
  await page.keyboard.press('Escape');
  await gone('knowledge-to-rule-dialog');

  // A direct file edit can change the row without touching revision. Even after the host refreshes
  // the list with a conflict, resubmitting the open editor must not overwrite the newer file.
  await page.evaluate(() => {
    window.chrome.webview.addEventListener('message', ({ data }) => {
      if (data.type === 'knowledge/state') window.lastKnowledge = data.payload;
      if (data.type === 'rules/reply' && data.payload.document) window.lastRule = data.payload.document;
    });
  });
  await click('knowledge-refresh');
  await page.waitForFunction(() => window.lastKnowledge?.requestId === window.pompMockHost.sent.findLast(m =>
    m.type === 'knowledge/command' && m.payload.action === 'refresh').payload.requestId);
  const itemState = () => page.evaluate(id => window.lastKnowledge.items.find(item => item.id === id), firstId);
  const initial = await itemState();
  const [proposal] = initial.proposals;
  assert.ok(proposal && initial.anchors.length === 1);
  assert.match(initial.body, /^Prefer small modules\.\nKeep public interfaces narrow\.\n\n`src\/Pomp.Core\/Features\/KnowledgeStore.cs` lines 40–43:\n```\npublic sealed class KnowledgeStore/);
  assert.ok(!initial.body.includes(proposal.text));
  await visible(id(`knowledge-candidate-${proposal.id}`));
  // Proposals are part of the one knowledge list: a proposed knowledge is a row without mode, order or edit controls.
  const sections = () => page.$$eval(`${id('knowledge-view')} .view-section`, els => els.length);
  const listRows = () => page.$$eval(`${id('knowledge-list')} .knowledge-group`, els => els.map(el => el.dataset.testid));
  const proposed = await page.evaluate(() => window.lastKnowledge.items.find(item => item.candidate));
  const proposedRow = `knowledge-row-${proposed.id}`;
  assert.equal(await sections(), 1);
  assert.equal((await listRows())[0], proposedRow);
  assert.match(await page.$eval(id(proposedRow), el => el.innerText), /제안[\s\S]*The list endpoint pages by cursor/);
  assert.equal(await page.$(`${id(proposedRow)} :is(select, [draggable="true"], [data-testid^="knowledge-edit-"], [data-testid^="knowledge-delete-"])`), null);
  assert.deepEqual(await page.$$eval('[data-testid^="knowledge-proposed-"]', els => els.map(el => el.dataset.testid)), [`knowledge-proposed-${proposed.id}`, `knowledge-proposed-${firstId}`]);
  assert.equal((await listRows()).length, 4);
  // Alt+Up on the first saved knowledge must not try to pass the proposed one.
  await page.focus(`[data-knowledge-handle="${firstId}"]`);
  await page.keyboard.down('Alt'); await page.keyboard.press('ArrowUp'); await page.keyboard.up('Alt');
  assert.deepEqual(await sentOf('knowledge/command', 'move'), []);
  // Dragging over a proposal row points below the knowledge it belongs to, without a gap in the marker.
  const nextId = (await listRows())[2].slice('knowledge-row-'.length);
  assert.equal(await page.evaluate(async (source, over) => {
    const dataTransfer = new DataTransfer();
    const fire = (el, type) => el.dispatchEvent(new DragEvent(type, { bubbles: true, cancelable: true, dataTransfer }));
    const handle = document.querySelector(`[data-knowledge-handle="${source}"]`);
    fire(handle, 'dragstart'); fire(document.querySelector(over), 'dragover');
    await new Promise(done => setTimeout(done, 100));
    const side = document.querySelector(over).closest('.knowledge-group').dataset.dropSide;
    fire(handle, 'dragend');
    return side;
  }, nextId, id(`knowledge-candidate-${proposal.id}`)), 'after');
  assert.equal(await page.$eval(`${id(`knowledge-candidate-${proposal.id}`)} > [role="cell"]`, el => el.ariaColSpan), '2');
  // A page takes as many knowledge as fit with their proposals.
  await page.evaluate(() => {
    const { items, ...state } = window.lastKnowledge;
    const item = items.find(entry => !entry.candidate);
    window.pompMockHost.emit({ type: 'knowledge/state', payload: { ...state, requestId: undefined, items: Array.from({ length: 60 }, (_, index) =>
      ({ ...item, id: `many-${index}`, name: `Many ${index}`, proposals: [{ id: `many-proposal-${index}`, text: 'One more line.' }] })) } });
  });
  await visible(id('knowledge-pager'));
  await new Promise(done => setTimeout(done, 500));
  const fit = await page.$eval(id('knowledge-pager'), pager => {
    let host = pager.parentElement;
    while (host.parentElement && !['auto', 'scroll'].includes(getComputedStyle(host).overflowY)) host = host.parentElement;
    return { content: host.scrollHeight, height: host.clientHeight, items: document.querySelectorAll('.knowledge-group').length };
  });
  assert.ok(fit.items >= 4 && fit.items < 60 && fit.content <= fit.height + 1, JSON.stringify(fit));
  await click('knowledge-refresh');
  await visible(id(`knowledge-candidate-${proposal.id}`));
  await shot('knowledge-proposals-ko-dark');
  const replaceText = async (key, value) => {
    await (await visible(`${id(key)}:enabled`)).focus();
    await page.keyboard.down('Control');
    await page.keyboard.press('a');
    await page.keyboard.up('Control');
    await page.keyboard.press('Backspace');
    if (value) await page.keyboard.sendCharacter(value);
  };
  await click(`knowledge-edit-${firstId}`);
  const fields = `${id('knowledge-editor')} textarea`;
  assert.deepEqual(await page.$$eval(fields, nodes => nodes.map(el => [el.dataset.testid, el.value, el.readOnly])), [
    ['knowledge-text', initial.body, false],
  ]);
  const area = await visible(id('knowledge-text'));
  await area.evaluate(el => el.scrollIntoView({ block: 'center' }));
  const bounds = await area.boundingBox();
  await page.mouse.move(bounds.x + bounds.width - 5, bounds.y + bounds.height - 5);
  await page.mouse.down();
  await page.mouse.move(bounds.x + bounds.width - 35, bounds.y + bounds.height + 45, { steps: 10 });
  await page.mouse.up();
  const resized = await area.boundingBox();
  assert.ok(resized.height >= bounds.height + 25, 'Dragging the resize grip increases the editor height');
  assert.equal(resized.width, bounds.width);
  await shot('knowledge-edit-resized-ko-dark');
  const edited = `${initial.body.replace('small modules', 'narrow modules').replace('string _root', 'string _path')}\n\n${'Long Markdown.  \n'.repeat(500)}End`;
  await replaceText('knowledge-text', edited);
  await page.select(id('knowledge-mode'), 'manual');
  await click('knowledge-save');
  await gone('knowledge-editor');
  const commands = await sentOf('knowledge/command', 'update');
  assert.equal(commands.length, 1);
  assert.equal(commands[0].expectedHash, initial.rowHash);
  assert.equal(commands[0].revision, initial.revision);
  assert.equal(commands[0].knowledge.body, edited);
  const saved = await itemState();
  assert.equal(saved.mode, 'manual');
  assert.equal(saved.revision, initial.revision + 1);
  assert.equal(saved.body, edited);
  assert.deepEqual(saved.anchors, initial.anchors);
  assert.deepEqual(saved.proposals, [proposal]);

  const stale = await page.evaluate(id => {
    const state = structuredClone(window.lastKnowledge);
    const item = state.items.find(entry => entry.id === id);
    item.rowHash = 'a'.repeat(64);
    delete state.requestId;
    window.pompMockHost.emit({ type: 'knowledge/state', payload: state });
    return { revision: item.revision, expectedHash: item.rowHash };
  }, firstId);
  await click(`knowledge-edit-${firstId}`);
  await page.type(id('knowledge-name'), ' obsolete');
  await replaceText('knowledge-text', 'Obsolete changes');
  for (let attempt = 0; attempt < 2; attempt++) {
    await click('knowledge-save');
    await visible(id('knowledge-editor-error'));
    const update = (await sentOf('knowledge/command', 'update')).at(-1);
    assert.deepEqual({ revision: update.revision, expectedHash: update.expectedHash }, stale);
    assert.equal(update.knowledge.body, 'Obsolete changes');
    assert.equal(await page.$eval(id('knowledge-text'), el => el.value), 'Obsolete changes');
    assert.deepEqual(await itemState(), saved);
  }
  await click('knowledge-cancel');
  await gone('knowledge-editor');

  // 2. Knowledge -> Rule (COPY): anchors remain Markdown, manual knowledge becomes an automatic rule.
  await click(`knowledge-edit-${firstId}`);
  await click('knowledge-editor-to-rule');
  await visible(id('knowledge-to-rule-dialog'));
  const prefilledName = await page.$eval(id('knowledge-to-rule-name'), el => el.value);
  assert.equal(prefilledName, 'coding-conventions', 'Slug should prefill from English knowledge name');
  assert.deepEqual(await formControls('knowledge-to-rule-dialog'), [
    'knowledge-to-rule-name', 'knowledge-to-rule-mode', 'knowledge-to-rule-description', 'knowledge-to-rule-body',
  ]);
  assert.equal(await fieldValue('knowledge-to-rule-mode'), 'auto');
  const body = await page.$eval(id('knowledge-to-rule-body'), el => el.value);
  assert.equal(body, edited);
  assert.ok(!body.includes(proposal.text));
  await shot('knowledge-to-rule-dialog');
  // The pending agent proposal isn't in the rule body. Do not move it, or silently discard it.
  await page.click(`${id('knowledge-to-rule-transfer')} button:nth-child(2)`);
  await click('knowledge-to-rule-submit');
  await visible(id('knowledge-to-rule-error'));
  assert.deepEqual(await sentOf('rules/command', 'create'), []);
  assert.deepEqual(await sentOf('knowledge/command', 'delete'), []);
  await page.click(`${id('knowledge-to-rule-transfer')} button:first-child`);
  await click('knowledge-to-rule-submit');
  await gone('knowledge-to-rule-dialog');

  // Switched to Rules tab and new rule appears
  await visible(id('rules-view'));
  await visible(id('rules-row-project-coding-conventions'));
  assert.deepEqual(await lastRuleCommand('create'), {
    action: 'create', scope: 'project', name: 'coding-conventions', mode: 'auto', description: initial.name, body: edited,
  });
  assert.equal(await fieldValue('rules-mode-project-coding-conventions'), 'auto');

  // Original knowledge is still present (copy mode)
  await click('tools-tab-knowledge');
  await visible(id(`knowledge-row-${firstId}`));

  await click(`knowledge-accept-${proposal.id}`);
  await gone(`knowledge-candidate-${proposal.id}`);
  assert.equal((await itemState()).body, `${edited}\n\n${proposal.text}`);
  const accepted = (await sentOf('knowledge/command', 'acceptProposal')).at(-1);
  assert.deepEqual([accepted.proposalId, accepted.expectedHash], [proposal.id, saved.rowHash]);
  const pending = await page.evaluate(() => window.lastKnowledge.items.find(item => item.candidate));
  await click(`knowledge-reject-${pending.proposals[0].id}`);
  await gone(proposedRow);
  assert.equal((await listRows()).length, 3);
  // A new proposal adds one row to the same list, never a section.
  await page.evaluate(() => window.pompMockHost.knowledge.propose('Cache rules', 'Use a bounded cache.'));
  await visible('[data-testid^="knowledge-proposed-"]');
  assert.equal(await sections(), 1);
  assert.equal((await listRows()).length, 4);
  const added = await page.evaluate(() => window.lastKnowledge.items.find(item => item.candidate));
  await click(`knowledge-reject-${added.proposals[0].id}`);
  await gone(`knowledge-row-${added.id}`);
  assert.deepEqual((await sentOf('knowledge/command', 'rejectProposal')).map(cmd => cmd.proposalId), [pending.proposals[0].id, added.proposals[0].id]);
  assert.equal(await page.evaluate(id => window.lastKnowledge.items.some(item => item.id === id), pending.id), false);

  // 3. Knowledge -> Rule (MOVE): the rule contains the full document.
  const secondId = await page.$$eval('[data-knowledge-id]', els => els[1].dataset.knowledgeId);
  await click(`knowledge-edit-${secondId}`);
  await click('knowledge-editor-to-rule');
  await visible(id('knowledge-to-rule-dialog'));
  assert.equal(await page.$(id('knowledge-to-rule-source')), null);
  assert.equal(await fieldValue('knowledge-to-rule-mode'), 'auto');
  await page.select(id('knowledge-to-rule-mode'), 'pinned');
  const moveBody = await page.$eval(id('knowledge-to-rule-body'), el => el.value);
  assert.match(moveBody, /Check error paths first\./);
  assert.match(moveBody, /return Task\.CompletedTask;/);
  assert.match(moveBody, /catch \(Exception ex\)/);
  // Switch to Move
  const moveBtn = await page.$(`${id('knowledge-to-rule-transfer')} button:nth-child(2)`);
  await moveBtn.click();
  await click('knowledge-to-rule-submit');
  await gone('knowledge-to-rule-dialog');
  await visible(id('rules-row-project-review-checklist'));
  assert.equal(await fieldValue('rules-mode-project-review-checklist'), 'pinned');
  const moved = await lastRuleCommand('create');
  assert.equal(moved.body, moveBody);
  assert.equal(moved.mode, 'pinned');

  // Verify moved knowledge was removed from Knowledge list
  await click('tools-tab-knowledge');
  await gone(`knowledge-row-${secondId}`);

  // 4. Rules edit dialog: file bar + VS open + Rule -> Knowledge (COPY & MOVE)
  await click('tools-tab-rules');
  await visible(id('rules-view'));
  await visible(`${id('rules-edit-project-csharp-style')}:enabled`);
  assert.equal(await page.$(`${id('rules-table')} :is([data-testid^="rules-open-"], [data-testid^="rules-to-knowledge-"], [aria-label="VS에서 열기"], [aria-label="지식으로"])`), null);
  assert.equal(await page.$(`${id('rules-table')} [role="switch"]`), null);
  assert.deepEqual(await page.$$eval(`${id('rules-table')} [role="columnheader"]`, cells => cells.map(cell => cell.textContent)), ['이름', '적용', '']);
  assert.equal(await page.$eval(`${id('rules-row-project-csharp-style')} .tools-name-line .ui-badge`, el => el.textContent?.trim()), '프로젝트');
  assert.deepEqual(await page.$eval(id('rules-mode-project-csharp-style'), el => [...el.options].map(o => o.textContent)), ['비활성', '고정', '자동']);
  assert.equal(await fieldValue('rules-mode-project-csharp-style'), 'pinned');
  assert.equal(await fieldValue('rules-mode-project-legacy-rule'), 'disabled');
  await shot('rules-list-ko-dark');
  await click('rules-edit-project-csharp-style');
  await visible(id('rules-edit-form'));
  await visible(id('rules-edit-file'));
  await visible(id('rules-edit-to-knowledge'));
  assert.deepEqual(await formControls('rules-edit-form'), ['rules-edit-mode', 'rules-edit-description', 'rules-edit-body']);
  assert.equal(await fieldValue('rules-edit-mode'), 'pinned');
  await shot('rules-editor-ko-dark');
  await click('rules-edit-open-file');
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'rules/command' && m.payload.action === 'open'));
  assert.equal((await sentOf('rules/command', 'open')).at(-1).name, 'csharp-style');

  // Rule -> Knowledge (COPY) from inside edit dialog
  await replaceText('rules-edit-body', edited);
  await click('rules-edit-to-knowledge');
  await visible(id('rules-to-knowledge-dialog'));
  const knName = await page.$eval(id('rules-to-knowledge-name'), el => el.value);
  assert.equal(knName, 'C# conventions for this solution.');
  assert.equal(await fieldValue('rules-to-knowledge-mode'), 'pinned');
  assert.equal(await page.$eval(id('rules-to-knowledge-text'), el => el.value), edited);
  await shot('rules-to-knowledge-dialog');
  await click('rules-to-knowledge-submit');
  await gone('rules-to-knowledge-dialog');
  await visible(id('knowledge-view'));
  await page.waitForFunction(() => [...document.querySelectorAll('[data-knowledge-id]')].some(el => el.innerText.includes('C# conventions for this solution.')));

  const copied = (await sentOf('knowledge/command', 'create')).at(-1).knowledge;
  assert.equal(copied.body, edited);
  assert.equal(copied.mode, 'pinned');
  // Rule -> Knowledge (MOVE) from editor: deletes original rule and creates knowledge
  await click('tools-tab-rules');
  await visible(id('rules-row-project-csharp-style'));
  await visible(`${id('rules-mode-user-review-tone')}:enabled`);
  await page.select(id('rules-mode-user-review-tone'), 'auto');
  await visible(`${id('rules-mode-user-review-tone')}[data-mode="auto"]:enabled`);
  await click('rules-edit-user-review-tone');
  await click('rules-edit-to-knowledge');
  await visible(id('rules-to-knowledge-dialog'));
  assert.equal(await fieldValue('rules-to-knowledge-mode'), 'auto');
  const moveRuleBtn = await page.$(`${id('rules-to-knowledge-transfer')} button:nth-child(2)`);
  await moveRuleBtn.click();
  await click('rules-to-knowledge-submit');
  await gone('rules-to-knowledge-dialog');
  await visible(id('knowledge-view'));
  await page.waitForFunction(() => [...document.querySelectorAll('[data-knowledge-id]')].some(el => el.innerText.includes('Keep review comments short.')));
  await click('tools-tab-rules');
  await gone('rules-row-user-review-tone');

  // Both moves are destination-first. A concurrent source edit must keep both copies, leave the
  // original tab and form visible, and report the failed deletion there.
  await click('rules-edit-project-legacy-rule');
  await visible(id('rules-edit-content'));
  assert.equal(await fieldValue('rules-edit-mode'), 'disabled');
  await click('rules-edit-to-knowledge');
  await visible(id('rules-to-knowledge-dialog'));
  assert.equal(await fieldValue('rules-to-knowledge-mode'), 'auto');
  assert.equal(await fieldValue('rules-to-knowledge-text'), '# Legacy\nCustom frontmatter the form cannot edit.');
  await page.click(`${id('rules-to-knowledge-transfer')} button:nth-child(2)`);
  const originalHash = await page.evaluate(() => window.lastRule.hash);
  await page.evaluate(expectedHash => window.chrome.webview.postMessage({ type: 'rules/command', payload: {
    action: 'update', requestId: 'external-rule-edit', scope: 'project', name: 'legacy-rule', expectedHash, content: 'Intervening rule edit',
  } }), originalHash);
  await page.waitForFunction(() => window.lastRule.content === 'Intervening rule edit');
  await click('rules-to-knowledge-submit');
  await visible(id('rules-to-knowledge-error'));
  await visible(id('rules-view'));
  const ruleDelete = (await sentOf('rules/command', 'delete')).at(-1);
  assert.equal(ruleDelete.expectedHash, originalHash);
  await visible(`${id('rules-to-knowledge-name')}:disabled`);
  await visible(`${id('rules-to-knowledge-text')}:disabled`);
  const notesCreated = (await sentOf('knowledge/command', 'create')).length;
  await page.evaluate(id => window.pompMockHost.knowledge.change(id), ruleDelete.forKnowledge.id);
  await click('rules-to-knowledge-submit');
  await page.waitForFunction(sel => document.querySelector(sel)?.textContent.includes('destination knowledge changed'), {}, id('rules-to-knowledge-error'));
  assert.equal((await sentOf('knowledge/command', 'create')).length, notesCreated);
  assert.deepEqual((await sentOf('rules/command', 'delete')).at(-1).forKnowledge, ruleDelete.forKnowledge);
  await page.focus(id('rules-to-knowledge-submit'));
  await page.keyboard.press('Escape');
  await gone('rules-to-knowledge-dialog');
  await click('rules-edit-project-legacy-rule');
  assert.equal(await (await visible(id('rules-edit-body'))).evaluate(el => el.value), 'Intervening rule edit');
  assert.equal(await fieldValue('rules-edit-mode'), 'disabled');
  await page.keyboard.press('Escape');
  await gone('rules-edit-form');

  await click('tools-tab-knowledge');
  await page.waitForFunction(() => [...document.querySelectorAll('[data-knowledge-id]')].some(el => el.innerText.includes('Legacy rule with custom keys.')));
  const personal = await page.evaluate(() => window.lastKnowledge.items.find(item => item.name === 'My conventions'));
  await click(`knowledge-edit-${personal.id}`);
  await click('knowledge-editor-to-rule');
  await visible(id('knowledge-to-rule-dialog'));
  await page.click(`${id('knowledge-to-rule-transfer')} button:nth-child(2)`);
  await page.evaluate(() => window.pompMockHost.knowledge.propose('My conventions', 'A proposal arrived during transfer.'));
  await page.waitForFunction(() => document.body.innerText.includes('A proposal arrived during transfer.'));
  await click('knowledge-to-rule-submit');
  await visible(id('knowledge-to-rule-error'));
  await visible(id('knowledge-view'));
  const protectedDelete = (await sentOf('knowledge/command', 'delete')).at(-1);
  assert.equal(protectedDelete.revision, personal.revision);
  assert.equal(protectedDelete.expectedHash, personal.rowHash);
  await visible(`${id('knowledge-to-rule-name')}:disabled`);
  await visible(`${id('knowledge-to-rule-body')}:disabled`);
  const rulesCreated = (await sentOf('rules/command', 'create')).length;
  await page.evaluate(({ scope, id, hash }) => window.chrome.webview.postMessage({ type: 'rules/command', payload: {
    action: 'update', requestId: 'external-destination-edit', scope, name: id, expectedHash: hash, content: 'New destination text',
  } }), protectedDelete.forRule);
  await page.waitForFunction(() => window.lastRule.content === 'New destination text');
  await click('knowledge-to-rule-submit');
  await page.waitForFunction(sel => document.querySelector(sel)?.textContent.includes('destination rule changed'), {}, id('knowledge-to-rule-error'));
  assert.equal((await sentOf('rules/command', 'create')).length, rulesCreated);
  assert.deepEqual((await sentOf('knowledge/command', 'delete')).at(-1).forRule, protectedDelete.forRule);
  await page.focus(id('knowledge-to-rule-submit'));
  await page.keyboard.press('Escape');
  await gone('knowledge-to-rule-dialog');
  await visible(id(`knowledge-row-${personal.id}`));
  assert.ok(await page.evaluate(() => document.body.innerText.includes('A proposal arrived during transfer.')));
  await click('tools-tab-rules');
  await visible(id('rules-row-user-my-conventions'));

  // 5. A rule can consist solely of guidance. Changing its mode leaves the file and hash intact.
  const guidance = 'When editing `src/**/*.cs`, keep public APIs small.\nDo not reformat unrelated lines.';
  await click('rules-create');
  await visible(id('rules-editor'));
  assert.deepEqual(await formControls('rules-editor'), ['rules-name', 'rules-mode', 'rules-description', 'rules-body']);
  assert.equal(await fieldValue('rules-mode'), 'auto');
  // A name the file system rule rejects is reported as a name problem and is not sent.
  const createsBefore = (await sentOf('rules/command', 'create')).length;
  await page.type(id('rules-name'), '언어 규칙');
  await replaceText('rules-body', guidance);
  await click('rules-save');
  await visible(id('rules-validation'));
  assert.match(await page.$eval(id('rules-validation'), el => el.innerText), /^이름/);
  assert.equal((await sentOf('rules/command', 'create')).length, createsBefore);
  await replaceText('rules-name', 'body-guidance');
  await shot('rules-new-ko-dark');
  await click('rules-save');
  await gone('rules-editor');
  assert.deepEqual(await lastRuleCommand('create'), {
    action: 'create', scope: 'project', name: 'body-guidance', mode: 'auto', description: '', body: guidance,
  });
  const rowMode = id('rules-mode-project-body-guidance');
  await visible(`${rowMode}[data-mode="auto"]:enabled`);
  await click('rules-edit-project-body-guidance');
  await visible(id('rules-edit-body'));
  const createdRule = await page.evaluate(() => window.lastRule);
  assert.equal(createdRule.content, `---\ndescription: ""\n---\n\n${guidance}\n`);
  assert.deepEqual(createdRule.form, { description: '', body: guidance });
  assert.equal(await fieldValue('rules-edit-body'), guidance);
  await page.keyboard.press('Escape');
  await gone('rules-edit-form');
  for (const mode of ['disabled', 'pinned', 'auto']) {
    await page.select(rowMode, mode);
    await visible(`${rowMode}[data-mode="${mode}"]:enabled`);
    assert.deepEqual(await lastRuleCommand('setMode'), {
      action: 'setMode', scope: 'project', name: 'body-guidance', mode, expectedHash: createdRule.hash,
    });
  }
  await click('rules-edit-project-body-guidance');
  await visible(id('rules-edit-body'));
  assert.deepEqual(await page.evaluate(() => window.lastRule), createdRule);
  const description = 'Review "public" APIs';
  const revised = `${guidance}\nKeep tests focused.`;
  await page.select(id('rules-edit-mode'), 'pinned');
  await replaceText('rules-edit-description', description);
  await replaceText('rules-edit-body', revised);
  await click('rules-edit-save');
  await gone('rules-edit-form');
  assert.deepEqual(await lastRuleCommand('update'), {
    action: 'update', scope: 'project', name: 'body-guidance', expectedHash: createdRule.hash, mode: 'pinned', description, body: revised,
  });
  await visible(`${rowMode}[data-mode="pinned"]:enabled`);
  await click('rules-edit-project-body-guidance');
  await visible(id('rules-edit-body'));
  assert.equal(await fieldValue('rules-edit-mode'), 'pinned');
  assert.equal(await fieldValue('rules-edit-description'), description);
  assert.equal(await fieldValue('rules-edit-body'), revised);
  assert.equal(await page.evaluate(() => window.lastRule.content), `---\ndescription: ${JSON.stringify(description)}\n---\n\n${revised}\n`);
  await page.keyboard.press('Escape');
  await gone('rules-edit-form');

  // Old targeting fields do not become controls. Custom YAML must survive import, mode changes and raw edits.
  const legacy = '---\ndescription: "Old rule"\nalwaysApply: false\nglobs: ["**/*.ts"]\n---\nKeep the old guidance.';
  const custom = legacy.replace('globs:', 'custom:\n  level: 3\nglobs:');
  for (const [name, content] of [['aa-legacy', legacy], ['aa-사용자-규칙', custom]]) {
    await click('rules-import');
    await visible(id('rules-content'));
    assert.equal(await fieldValue('rules-mode'), 'auto');
    await page.select(id('rules-mode'), 'disabled');
    await page.type(id('rules-name'), name);
    await replaceText('rules-content', content);
    await click('rules-save');
    await gone('rules-editor');
    assert.deepEqual(await lastRuleCommand('import'), { action: 'import', scope: 'project', name, mode: 'disabled', content });
    await visible(`${id(`rules-mode-project-${name}`)}[data-mode="disabled"]:enabled`);
    await click(`rules-edit-project-${name}`);
    await visible(id('rules-edit-form'));
    assert.equal(await page.evaluate(() => window.lastRule.content), content);
    if (name === 'aa-legacy') {
      assert.deepEqual(await formControls('rules-edit-form'), ['rules-edit-mode', 'rules-edit-description', 'rules-edit-body']);
      assert.equal(await fieldValue('rules-edit-body'), 'Keep the old guidance.');
      await page.keyboard.press('Escape');
    } else {
      assert.equal(await fieldValue('rules-edit-content'), custom);
      await replaceText('rules-edit-content', `${custom}\nKeep this line.`);
      await click('rules-edit-save');
      await gone('rules-edit-form');
      const update = await lastRuleCommand('update');
      assert.equal(update.content, `${custom}\nKeep this line.`);
      assert.ok(!('mode' in update));
      await click('rules-edit-project-aa-사용자-규칙');
      await visible(id('rules-edit-content'));
      assert.equal(await fieldValue('rules-edit-content'), update.content);
      assert.equal(await fieldValue('rules-edit-mode'), 'disabled');
      await page.keyboard.press('Escape');
    }
    await gone('rules-edit-form');
  }

  // 6. Narrow 320px layout verification & screenshots (dark KO + light EN)
  await load('ko', 'dark', 320);
  await fitsNarrow('knowledge-view');
  await shot('narrow-knowledge-ko-dark');
  const narrowFirst = await page.$eval('[data-knowledge-id]', el => el.dataset.knowledgeId);
  await click(`knowledge-edit-${narrowFirst}`);
  await fitsNarrow('knowledge-editor');
  await shot('narrow-knowledge-editor-ko-dark');
  await click('knowledge-cancel');
  await gone('knowledge-editor');
  await click('tools-tab-rules');
  await visible(id('rules-view'));
  await fitsNarrow('rules-view');
  await shot('narrow-rules-ko-dark');

  await load('en', 'light', 320);
  await fitsNarrow('knowledge-view');
  await shot('narrow-knowledge-en-light');
  await click('tools-tab-rules');
  await visible(id('rules-view'));
  await visible(id('rules-mode-project-csharp-style'));
  await fitsNarrow('rules-view');
  assert.deepEqual(await page.$eval(id('rules-mode-project-csharp-style'), el => [...el.options].map(o => o.textContent)), ['Disabled', 'Pinned', 'Auto']);
  await shot('narrow-rules-en-light');

  assert.deepEqual(errors, []);
  console.log('PASS: knowledge file and anchor open, Knowledge <-> Rules copy/move, rule creation, modes, edits, imports, and 320px layouts.');
} finally {
  if (browser) await browser.close();
  await server.close();
  await rm(temp, { recursive: true, force: true });
}
