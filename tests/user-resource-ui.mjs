// Real React forms in a disposable Edge profile; only the WebView2/VS boundary is simulated. No executable or MCP endpoint is contacted.
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url)), webui = path.join(root, 'src/Pomp.WebUI');
const puppeteer = createRequire(path.join(root, '.agents/webui/tools/package.json'))('puppeteer-core');
const { createServer } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-user-resources-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
let browser;
try {
  await server.listen();
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run', '--disable-background-networking'] });
  const page = await browser.newPage(); await page.setViewport({ width: 1100, height: 950 });
  await page.setRequestInterception(true);
  page.on('request', r => { const u = new URL(r.url()); void (u.hostname === '127.0.0.1' || ['data:', 'blob:'].includes(u.protocol) ? r.continue() : r.abort()); });
  const errors = []; page.on('pageerror', e => errors.push(e.message));
  const id = key => `[data-testid="${key}"]`;
  const scoped = (key, scope) => `[data-scope="${scope}"] ${id(key)}`;
  const visible = sel => page.waitForSelector(sel, { visible: true, timeout: 6500 });
  const click = async (key, scope) => (await visible(`${scope ? scoped(key, scope) : id(key)}:enabled`)).click();
  const gone = key => page.waitForSelector(id(key), { hidden: true, timeout: 6500 });
  const shown = (key, text) => page.waitForFunction((sel, text) => document.querySelector(sel)?.innerText.includes(text), { timeout: 6500 }, id(key), text);
  const value = async key => (await visible(id(key))).evaluate(el => el.value);
  const fill = async (key, text) => { await (await visible(id(key))).focus(); await page.keyboard.down('Control'); await page.keyboard.press('A'); await page.keyboard.up('Control'); await page.keyboard.sendCharacter(text); };
  const frames = (domain, action) => page.evaluate((domain, action) => window.pompMockHost.sent.filter(m => m.type === `${domain}/command` && m.payload.action === action).map(m => m.payload), domain, action);
  const last = async (domain, action) => (await frames(domain, action)).at(-1);
  const emit = (type, payload) => page.evaluate((type, payload) => window.pompMockHost.emit({ type, payload }), type, payload);
  const test = async (name, section, run, locale = 'en', options = '') => {
    if (process.argv[2] && !name.includes(process.argv[2])) return;
    try {
      await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=${locale}&autosend=0&speed=3&${options}`);
      await page.waitForSelector(`${id('composer-input')}:enabled`, { timeout: 30000 });
      if (section) {
        const ready = { skills: 'skills-create', mcp: 'mcp-add', conversation: 'tool-group-files' };
        await click('tab-tools'); await click(`tools-tab-${section}`); await visible(`${id(ready[section])}:enabled`);
      }
      await run(); assert.deepEqual(errors, []); console.log(`PASS ${name}`);
    } catch (cause) { throw new Error(`${name}: ${errors.join('; ')}`, { cause }); }
  };
  await test('skill scope, form limits, raw edits, override, open, use, deletion and refresh', 'skills', async () => {
    const name = 'audit-notes';
    await click('skills-create'); await fill('skills-name', 'con'); await click('skills-create-save'); await shown('skills-validation', 'device names');
    await fill('skills-name', name); await click('skills-create-save'); await shown('skills-validation', 'description');
    await fill('skills-description', 'Project notes'); await fill('skills-body', '가'.repeat(11000)); await click('skills-create-save'); await shown('skills-validation', 'large');
    assert.deepEqual(await frames('skills', 'create'), []);
    await fill('skills-body', 'Project content'); await click('skills-create-save'); await gone('skills-create-form');
    await click('skills-create'); await click('skills-scope-user'); await fill('skills-name', name); await fill('skills-description', 'User notes'); await fill('skills-body', 'User content');
    await click('skills-create-save'); await gone('skills-create-form'); await shown('skill-row-audit-notes', 'all scopes');
    await click(`skills-edit-user-${name}`); assert.equal(await value('skills-edit-body'), 'User content');
    await fill('skills-edit-description', 'Updated user notes'); await click('skills-edit-save'); await gone('skills-editor');
    assert.equal((await last('skills', 'update')).scope, 'user'); assert.ok((await last('skills', 'update')).expectedHash);
    await click(`skills-edit-project-${name}`); assert.equal(await value('skills-edit-body'), 'Project content'); await page.keyboard.press('Escape');
    await click('skills-edit-project-deep-local'); const raw = await value('skills-edit-content'); assert.match(raw, /extra: nested-only/);
    await fill('skills-edit-content', `${raw}\nAdditional guidance`); await click('skills-edit-save'); await gone('skills-editor'); assert.equal((await last('skills', 'update')).content, `${raw}\nAdditional guidance`);
    await fill('skills-search', 'visual-studio');
    await click('skill-open-visual-studio'); await visible(`${id('skills-create')}:enabled`); assert.equal((await last('skills', 'open')).scope, 'installed'); assert.equal(await page.$(id('skill-toggle-visual-studio')), null);
    await fill('skills-search', '');
    assert.equal(await page.$$eval(id(`skill-toggle-${name}`), buttons => buttons.length), 1);
    await click(`skill-open-${name}`, 'user'); await visible(`${id('skills-create')}:enabled`); assert.equal((await last('skills', 'open')).scope, 'user');
    await click(`skill-toggle-${name}`); await visible(`${id(`skill-toggle-${name}`)}:focus`);
    assert.deepEqual((await frames('skills', 'disable')).map(p => [p.name, p.scope]), [[name, undefined]]);
    assert.equal(await page.$(id(`skill-reset-${name}`)), null);
    for (const scope of ['project', 'user']) assert.equal(await page.$eval(scoped(`skill-manage-use-${name}`, scope), b => b.disabled), true);
    await fill('skills-search', 'Updated user notes');
    await visible(`${scoped(`skill-toggle-${name}`, 'user')}[aria-checked="false"]`);
    await click(`skill-toggle-${name}`, 'user');
    await visible(`${scoped(`skill-toggle-${name}`, 'user')}[aria-checked="true"]:focus`);
    assert.deepEqual((await frames('skills', 'enable')).map(p => [p.name, p.scope]), [[name, undefined]]);
    const shots = path.join(root, 'artifacts/screenshots');
    await mkdir(shots, { recursive: true });
    await (await visible(`${id(`skill-row-${name}`)}[data-scope="user"]`)).screenshot({ path: path.join(shots, 'skill-toggle-only.png') });
    await fill('skills-search', name);
    await click(`skill-delete-${name}`, 'user'); await shown('skills-delete-confirm', 'Global'); await page.keyboard.press('Escape'); assert.deepEqual(await frames('skills', 'delete'), []);
    await click(`skill-delete-${name}`, 'user'); await click('skills-delete-yes'); await gone('skills-delete-confirm');
    assert.equal((await last('skills', 'delete')).scope, 'user'); assert.equal(await page.$(`${id(`skill-row-${name}`)}[data-scope="user"]`), null);
    await click('skills-refresh'); await visible(`${scoped(`skill-manage-use-${name}`, 'project')}:enabled`);
    await emit('commands/state', { commands: [{ name: `skill:${name}`, source: 'skill' }] }); await click(`skill-manage-use-${name}`, 'project');
    assert.equal((await value('composer-input')).trim(), `/skill:${name}`);
    await click('tab-tools'); await click('tools-tab-skills'); await visible(`${id('skills-create')}:enabled`);
    await emit('commands/state', { commands: [{ name: 'skill:custom/name~2', source: 'skill' }] });
    await emit('skills/state', { skills: [{ name: 'custom/name~2', source: 'omp', description: 'Second command', invocable: true }], diagnostics: [] });
    await fill('skills-search', 'Second command'); await shown('skill-row-custom/name~2', 'Second command');
    await click('skill-manage-use-custom/name~2'); assert.match(await value('composer-input'), /\/skill:custom\/name~2/);
  });
  await test('shared skill controls follow the eligible rows across pages, filters and search', 'skills', async () => {
    const name = 'shared-recipe';
    const skills = Array.from({ length: 22 }, (_, i) => ({ name: `extra-${String(i).padStart(2, '0')}`, source: 'installed', description: '', invocable: true }));
    for (const source of ['project', 'user', 'installed', 'omp', 'pomp']) skills.push({
      name, source, description: `copy from ${source}`, unreadable: source === 'omp', enabled: false, overridden: true, invocable: false,
    });
    await emit('skills/state', { skills, diagnostics: [] });
    await visible(scoped(`skill-toggle-${name}`, 'project'));

    // A fresh wheel gesture at either scroll edge must not page; the explicit arrows still do.
    const pageRange = () => page.$eval(`${id('skills-pager')} .ui-pager-range`, el => el.textContent);
    const wheelAtEdge = async (deltaY, availableArrow) => {
      await visible(`${id(availableArrow)}:enabled`);
      const range = await pageRange();
      const { x, y, start } = await page.$eval(id('skills-view'), async (panel, down) => {
        panel.scrollTop = down ? panel.scrollHeight : 0;
        await new Promise(resolve => requestAnimationFrame(resolve));
        const section = panel.querySelector('.ui-page-section');
        const clip = panel.getBoundingClientRect(), card = section.getBoundingClientRect();
        const x = Math.max(clip.left, card.left) + 16;
        const y = (Math.max(clip.top, card.top) + Math.min(clip.bottom, card.bottom)) / 2;
        if (!section.contains(document.elementFromPoint(x, y))) throw new Error('Wheel must target the skills card');
        return { x, y, start: performance.now() };
      }, deltaY > 0);
      // The shared pager treats a wheel arriving within 220 ms of scrolling as the same gesture.
      await page.waitForFunction(start => performance.now() - start > 240, {}, start);
      await page.mouse.move(x, y);
      await page.mouse.wheel({ deltaY });
      await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
      assert.equal(await pageRange(), range);
    };
    await wheelAtEdge(140, 'skills-pager-next');
    while (await page.$eval(id('skills-pager-next'), el => !el.disabled)) await click('skills-pager-next');
    await visible(scoped(`skill-toggle-${name}`, 'pomp'));
    await wheelAtEdge(-140, 'skills-pager-prev');
    const lastRange = await pageRange();
    await click('skills-pager-prev');
    assert.notEqual(await pageRange(), lastRange);
    await click('skills-pager-next');
    assert.deepEqual(await page.$$eval(id(`skill-toggle-${name}`), buttons => buttons.map(b => b.closest('[data-scope]').dataset.scope)), ['pomp']);
    await click('skills-filter-off'); await visible(scoped(`skill-toggle-${name}`, 'project'));
    assert.equal(await page.$$eval(id(`skill-toggle-${name}`), buttons => buttons.length), 1);
    assert.equal(await page.$(id(`skill-reset-${name}`)), null);
    await fill('skills-search', 'copy from installed'); await visible(scoped(`skill-open-${name}`, 'installed'));
    assert.equal(await page.$(id(`skill-toggle-${name}`)), null);
    await fill('skills-search', 'copy from user'); await visible(scoped(`skill-toggle-${name}`, 'user')); await shown(`skill-row-${name}`, 'all scopes');
  });
  await test('every skill shows its scope and only the user\'s own are custom', 'skills', async () => {
    const row = (name, source, scope) => ({ name, source, ...(scope ? { scope } : {}), description: '', invocable: true });
    await emit('skills/state', { diagnostics: [], skills: [row('in-project', 'project'), row('everywhere', 'user'), row('shipped', 'pomp'), row('extension', 'installed'),
      row('omp-project', 'omp', 'project'), row('omp-user', 'omp', 'user'), row('omp-unknown', 'omp'), row('omp-invalid', 'omp', 'elsewhere')] });
    await visible(id('skill-row-omp-unknown'));
    const kinds = selector => page.$$eval(`${id('skills-table')} [data-kind="skill"]`, (rows, selector) => Object.fromEntries(rows.map(row =>
      [row.dataset.testid.slice('skill-row-'.length), [...row.querySelectorAll(selector)].filter(el => el.getClientRects().length).map(el => el.textContent)])), selector);
    const expected = { 'in-project': ['프로젝트', '커스텀'], everywhere: ['전역', '커스텀'], shipped: ['전역'], extension: ['전역'],
      'omp-project': ['프로젝트'], 'omp-user': ['전역'], 'omp-unknown': [], 'omp-invalid': [] };
    assert.deepEqual(await kinds('.tools-kinds .ui-badge'), expected);
    const viewport = page.viewport();
    try {
      // A narrow pane drops the column and keeps the same badges next to the name.
      await page.setViewport({ width: 320, height: 800 });
      await page.waitForFunction(() => document.querySelector('.inline-kind .ui-badge')?.getClientRects().length);
      assert.deepEqual(await kinds('.inline-kind .ui-badge'), expected);
      assert.deepEqual((await kinds('.tools-kinds .ui-badge'))['in-project'], []);
      assert.ok(await page.$eval(id('skills-view'), el => el.scrollWidth <= el.clientWidth + 1));
    } finally { await page.setViewport(viewport); }
  }, 'ko');
  await test('CodeGraph stays opt-in and prefills the bundled skill command', 'skills', async () => {
    await fill('skills-search', 'codegraph');
    await shown('skill-row-codegraph', '호출·변경 영향 분석');
    const viewport = page.viewport();
    try {
      await page.setViewport({ width: 250, height: 650 });
      const row = await visible(id('skill-row-codegraph'));
      const { lines, clipped } = await row.evaluate(row => {
        const text = row.querySelector('.ui-sub');
        const range = document.createRange();
        range.selectNodeContents(text);
        const bounds = text.getBoundingClientRect();
        const rects = [...range.getClientRects()];
        return {
          lines: new Set(rects.map(rect => rect.top)).size,
          clipped: rects.some(rect => rect.right > bounds.right + 1 || rect.bottom > bounds.bottom + 1),
        };
      });
      assert.ok(lines === 1 && !clipped, 'The full description fits on one line in a narrow skills row');
      const shots = path.join(root, 'artifacts/screenshots');
      await mkdir(shots, { recursive: true });
      await row.screenshot({ path: path.join(shots, 'codegraph-skill-ko-narrow.png') });
    } finally { await page.setViewport(viewport); }
    await visible(`${id('skill-toggle-codegraph')}[aria-checked="false"]`);
    await visible(`${id('skill-manage-use-codegraph')}:disabled`);
    await click('skill-toggle-codegraph');
    await visible(`${id('skill-toggle-codegraph')}[aria-checked="true"]`);
    await emit('commands/state', { commands: [{ name: 'skill:codegraph', source: 'skill' }] });
    await click('skill-manage-use-codegraph');
    assert.equal((await value('composer-input')).trim(), '/skill:codegraph');
  }, 'ko');
  await test('Tools keyboard navigation goes straight to Skills and places Knowledge before Rules', 'conversation', async () => {
    await page.focus(id('tools-tab-conversation'));
    for (const [key, view] of [['ArrowRight', 'skills'], ['End', 'rules'], ['ArrowLeft', 'knowledge']]) {
      await page.keyboard.press(key);
      await visible(`${id(`tools-tab-${view}`)}[aria-selected="true"]:focus`);
    }
  });
  await test('team actions omit Export and still open Import and Edit', null, async () => {
    await click('tab-agents');
    await click('agents-tab-teams');
    const row = `${id('team-card-feature-dev')}:not(.is-shadowed)`;
    const iconCenters = group => group.evaluate(el => [...el.children].map(icon => {
      const { x, y, width, height } = icon.getBoundingClientRect();
      return [x + width / 2, y + height / 2, width];
    }));
    for (const [idValue, teamRow, names, mode] of [
      ['feature-dev', row, ['개인 설계자', '구현자', '꼼꼼한 리뷰어'], 'Discussion'],
      ['quick-review', id('team-card-quick-review'), ['Scout', '외부 읽기 역할'], 'Pipeline'],
      ['missing-team', id('team-card-missing-team'), ['개인 설계자', 'ghost-role'], 'Parallel'],
    ]) {
      const avatar = await visible(`${teamRow} .team-member-avatars`);
      assert.deepEqual(await avatar.evaluate(el => el.title.split('\n')), names);
      assert.equal(await avatar.evaluate(el => el.querySelectorAll('.agents-avatar').length), names.length);
      assert.equal(await avatar.$('.team-member-overflow'), null);
      const [[x1, y1, size], [x2, y2], third] = await iconCenters(avatar);
      if (third) {
        const [x3, y3] = third;
        assert.ok(x2 < x1 && x1 < x3 && y1 < y2 && y2 === y3, 'Three members form a triangle');
        assert.ok(Math.max(x3 - x2, Math.hypot(x2 - x1, y2 - y1), Math.hypot(x3 - x1, y3 - y1)) < size,
          'The three avatars overlap each other');
      } else {
        assert.ok(x1 < x2 && y1 === y2 && x2 - x1 < size, 'Two members overlap side by side');
      }
      assert.equal(await page.$eval(`${teamRow} ${id(`team-mode-${idValue}`)}`, el => el.innerText), mode);
    }
    const rowHeight = await page.$eval(row, el => el.offsetHeight);
    const shots = path.join(root, 'artifacts/screenshots');
    await mkdir(shots, { recursive: true });
    await (await visible(row)).screenshot({ path: path.join(shots, 'team-avatars-triangle.png') });
    assert.equal(await page.$eval(`${id('team-card-missing-team')} .ui-sub`, el => el.innerText), '개인 설계자, ghost-role');
    assert.equal(await page.$(`${id('teams-table')} button[aria-label="Export"]`), null);
    await click('import-team-btn');
    await visible(id('team-import-dialog'));
    await page.keyboard.press('Escape');
    await gone('team-import-dialog');
    await (await visible(`${row} ${id('team-edit-feature-dev')}:enabled`)).click();
    await visible(id('team-editor'));
    for (const member of ['tester', 'scout']) {
      await fill('team-member-search', member);
      await click(`team-member-add-${member}`);
    }
    await click('team-save-btn');
    await gone('team-editor');
    const stack = `${row} .team-member-avatars`;
    assert.equal(await (await visible(`${stack} .team-member-overflow`)).evaluate(el => el.innerText), '+2');
    assert.equal(await page.$$eval(`${stack} .agents-avatar`, avatars => avatars.length), 3);
    assert.deepEqual(await page.$eval(stack, el => el.title.split('\n')), ['개인 설계자', '구현자', '꼼꼼한 리뷰어', '2 more']);
    const [[left, top, size], [right, firstRow], [leftAgain, bottom], [lastX, lastY, overflowSize]] = await iconCenters(await visible(stack));
    assert.ok(left < right && top < bottom && Math.max(right - left, bottom - top) < size && overflowSize === size,
      'Overflow fits the overlapping 2×2 grid');
    assert.deepEqual([leftAgain, firstRow, lastX, lastY], [left, top, right, bottom]);
    assert.equal(await page.$eval(row, el => el.offsetHeight), rowHeight);
    await (await visible(row)).screenshot({ path: path.join(shots, 'team-avatars-overflow.png') });
    await (await visible(`${row} ${id('team-edit-feature-dev')}:enabled`)).click();
    await visible(id('team-member-remove-tester'));
    await visible(id('team-member-remove-scout'));
  });
  await test('team editor puts mode and member search in the requested order', null, async () => {
    const viewport = page.viewport();
    try {
      await page.setViewport({ width: 403, height: 831 });
      await click('tab-agents');
      await click('agents-tab-teams');
      await (await visible(`${id('team-card-feature-dev')}:not(.is-shadowed) ${id('team-edit-feature-dev')}:enabled`)).click();
      const editor = await visible(id('team-editor'));
      await visible(id('team-member-search'));
      const layout = await editor.evaluate(el => {
        const goal = el.querySelector('#team-goal-input');
        const mode = el.querySelector('#team-mode-select');
        const table = el.querySelector('[data-testid="team-member-table"]').getBoundingClientRect();
        const search = el.querySelector('[data-testid="team-member-search"]');
        const box = search.closest('.ui-search').getBoundingClientRect();
        return {
          modeAfterGoal: goal.closest('.form-field').nextElementSibling === mode.closest('.form-field'),
          belowList: box.top >= table.bottom,
          aligned: Math.abs(box.left - table.left) <= 1 && Math.abs(box.right - table.right) <= 1,
          placeholder: search.placeholder,
        };
      });
      assert.deepEqual(layout, { modeAfterGoal: true, belowList: true, aligned: true, placeholder: '구성원 추가' });
      const shots = path.join(root, 'artifacts/screenshots');
      await mkdir(shots, { recursive: true });
      await editor.screenshot({ path: path.join(shots, 'team-editor-order-ko.png') });
      await fill('team-member-search', 'yaml-reader');
      await visible(id('team-member-add-yaml-reader'));
      assert.equal(await page.$(id('team-member-option-scout')), null);
      await click('team-member-add-yaml-reader');
      await visible(id('team-member-remove-yaml-reader'));

      const order = () => editor.$$eval('[data-member-id]', rows => rows.map(row => row.dataset.memberId));
      const before = await order();
      assert.equal(before.at(-1), 'yaml-reader');
      await click(`team-member-mention-only-${before[0]}`);
      await page.setDragInterception(true);
      try {
        const from = await visible(id(`team-member-drag-${before[0]}`));
        const to = await visible(id(`team-selected-member-${before.length - 1}`));
        await from.dragAndDrop(to);
        assert.deepEqual(await order(), [...before.slice(1), before[0]], 'A drop moves one member and shifts the intervening rows');
        await (await visible(id(`team-member-drag-${before[0]}`))).dragAndDrop(await visible(id('team-selected-member-0')));
        assert.deepEqual(await order(), before, 'Dragging up restores the original order');
        await (await visible(id(`team-member-drag-${before.at(-1)}`))).dragAndDrop(await visible(id('team-selected-member-0')));
      } finally { await page.setDragInterception(false); }
      assert.deepEqual(await frames('agents', 'saveTeam'), [], 'Reordering stays local until Save');
      await (await visible(id('team-editor'))).screenshot({ path: path.join(shots, 'team-editor-drag-ko.png') });
      await click('team-save-btn');
      await gone('team-editor');
      const saved = (await last('agents', 'saveTeam')).team;
      const reordered = [before.at(-1), ...before.slice(0, -1)];
      assert.deepEqual(saved.members, reordered);
      assert.ok(saved.mentionOnlyMembers.includes(before[0]), 'Reply settings stay with the member, not the row');
      await (await visible(`${id('team-card-feature-dev')}:not(.is-shadowed) ${id('team-edit-feature-dev')}:enabled`)).click();
      assert.deepEqual(await (await visible(id('team-editor'))).$$eval('[data-member-id]', rows => rows.map(row => row.dataset.memberId)), reordered);
    } finally { await page.setViewport(viewport); }
  }, 'ko');
  await test('team member drag crosses a page in both directions', null, async () => {
    await click('tab-agents');
    await click('agents-tab-teams');
    const names = Array.from({ length: 21 }, (_, i) => `test-role-${i + 1}`);
    // Drive a team larger than a page while keeping the regular mock's role validation and save path.
    await page.evaluate(members => {
      const webview = window.chrome.webview;
      const extendRoster = ({ data }) => {
        if (data.type !== 'agents/state' || !data.payload.teams.some(t => t.id === 'feature-dev')) return;
        webview.removeEventListener('message', extendRoster);
        const { payload } = data;
        const role = payload.roles.find(r => r.name === 'developer');
        const template = payload.teams.find(t => t.id === 'feature-dev' && t.scope === 'project');
        window.pompMockHost.emit({ type: 'agents/state', payload: {
          ...payload, roles: [...payload.roles, ...members.map(name => ({ ...role, name, title: name, scope: 'project' }))],
          teams: [...payload.teams, { ...template, id: 'paged-team', title: 'Paged team', members, mentionOnlyMembers: [] }],
        } });
      };
      webview.addEventListener('message', extendRoster);
      webview.postMessage({ type: 'agents/command', payload: { action: 'refresh', requestId: 'paged-members' } });
    }, names);
    await click('team-edit-paged-team');
    const dragToPage = async (member, direction) => {
      const target = await visible(`${id(`team-members-pager-${direction}`)}:enabled`);
      await target.scrollIntoView();
      await (await visible(id(`team-member-drag-${member}`))).dragAndDrop(target);
    };
    await page.setDragInterception(true);
    try {
      await dragToPage(names[19], 'next');
      await visible(`${id('team-selected-member-20')}[data-member-id="${names[19]}"]`);
      await dragToPage(names[19], 'prev');
      await visible(`${id('team-selected-member-19')}[data-member-id="${names[19]}"]`);
    } finally { await page.setDragInterception(false); }
    await click('team-save-btn');
    await gone('team-editor');
    assert.deepEqual((await last('agents', 'saveTeam')).team.members, names);
  });
  await test('isolated pipeline result appears as one team patch in the work pane', null, async () => {
    const items = [{
      id: 'pipeline-run', root: 'C:\\repo\\Pomp', agent: '순차 개발 팀', status: 'pending',
      files: [{ path: 'src/first.ts', kind: 'modify', added: 1, removed: 1 }, { path: 'src/empty.txt', kind: 'create', added: 0, removed: 0 }],
    }];
    await emit('workspace/isolationState', { items });
    await click('activity-progress');
    const refresh = await page.waitForFunction(() => window.pompMockHost.sent.find(m => m.type === 'workspace/isolation' && m.payload.action === 'refresh')?.payload.requestId);
    await emit('workspace/isolationState', { requestId: await refresh.jsonValue(), items });
    const result = await visible(id('isolation-item'));
    assert.equal((await page.$$(id('isolation-item'))).length, 1);
    assert.equal(await result.$eval('.work-row-toggle', el => el.innerText), '순차 개발 팀');
    await (await result.$('.work-row-toggle')).click();
    await shown('isolation-item', 'src/first.ts');
    await shown('isolation-item', 'src/empty.txt');
    await visible(`${id('isolation-apply')}:enabled`);
    const shots = path.join(root, 'artifacts/screenshots');
    await mkdir(shots, { recursive: true });
    await (await visible('#work-progress')).screenshot({ path: path.join(shots, 'team-isolation-result-ko.png') });
    await click('isolation-apply');
    await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'workspace/isolation' &&
      m.payload.action === 'apply' && m.payload.id === 'pipeline-run' && m.payload.root === 'C:\\repo\\Pomp'));
    // Approval of the combined diff is always one-shot, even in a team conversation.
    await emit('permission/request', {
      requestId: 'team-patch', source: 'hostTool', kind: 'fileWrite', toolName: 'apply_isolation_result',
      title: `팀 ${items[0].agent}의 격리 결과를 적용할까요?`, canRemember: false, target: items[0].root,
      diff: 'diff --git a/src/first.ts b/src/first.ts\n--- a/src/first.ts\n+++ b/src/first.ts\n@@ -1 +1 @@\n-old\n+new\ndiff --git a/src/empty.txt b/src/empty.txt\nnew file mode 100644\nindex 0000000..e69de29\n',
    });
    await click('tab-chat');
    await visible(`${id('perm-allow')}:enabled`);
    const card = await visible('.request-card');
    const review = await card.evaluate(el => el.innerText);
    assert.ok(review.includes(items[0].agent) && items[0].files.every(file => review.includes(file.path)));
    assert.equal(await card.$(`${id('perm-always')},${id('perm-session')}`), null);
    await card.screenshot({ path: path.join(shots, 'team-patch-approval-ko.png') });
    await click('perm-deny');
    await gone('perm-allow');
  }, 'ko');
  for (const kind of ['dark', 'light']) {
    await test(`conversation toggles stay distinct with a gray VS tab color (${kind})`, null, async () => {
      await emit('theme/changed', { kind, colors: { '--pomp-button-bg': '#3f3f46', '--pomp-button-fg': '#ffffff' } });
      const fillColor = key => page.$eval(id(key), button => getComputedStyle(button.querySelector('.ui-switch-track') ?? button).backgroundColor);
      await visible(`${id('live-follow')}[aria-pressed="false"]:enabled`);
      await visible(`${id('questions-switch')}[aria-checked="true"]:enabled`);
      const off = await fillColor('live-follow'), on = await fillColor('questions-switch');
      assert.notEqual(off, on);
      assert.equal(off, 'rgba(0, 0, 0, 0)');
      await click('live-follow');
      await visible(`${id('live-follow')}[aria-pressed="true"]:enabled`);
      await click('questions-switch');
      await visible(`${id('questions-switch')}[aria-checked="false"]:enabled`);
      await page.mouse.move(1, 1);
      assert.equal(await fillColor('live-follow'), on);
      assert.equal(await fillColor('questions-switch'), off);
      const original = page.viewport();
      try {
        await page.setViewport({ width: 190, height: 650 });
        await click('questions-switch');
        await visible(`${id('questions-switch')}[aria-checked="true"]:enabled`);
        await page.mouse.move(1, 1);
        assert.equal(await fillColor('questions-switch'), on);
      } finally { await page.setViewport(original); }
      await click('tab-tools'); await click('tools-tab-conversation');
      const group = 'tool-group-files';
      await visible(`${id(group)}:enabled`);
      const checked = await page.$eval(id(group), el => el.getAttribute('aria-checked') === 'true');
      const trackColor = await fillColor(group);
      if (checked) assert.equal(trackColor, on); else { assert.notEqual(trackColor, on); assert.notEqual(trackColor, 'rgba(0, 0, 0, 0)'); }
      await click(group); await page.mouse.move(1, 1);
      await visible(`${id(group)}[aria-checked="${!checked}"]`);
      const toggledTrack = await fillColor(group);
      if (checked) { assert.notEqual(toggledTrack, on); assert.notEqual(toggledTrack, 'rgba(0, 0, 0, 0)'); } else assert.equal(toggledTrack, on);
    }, 'ko', `theme=${kind}`);
  }
  await test('conversation groups offer one switch when expanded to a single tool or match', 'conversation', async () => {
    await fill('tools-search', 'mcp_docs_'); await visible(`${id('tool-group-mcp:docs')}:enabled`);
    await fill('tools-search', 'mcp_docs_read'); await visible(id('tool-mcp_docs_read'));
    assert.equal(await page.$(id('tool-group-mcp:docs')), null);
    await click('tool-mcp_docs_read'); await click('tools-apply'); await visible(`${id('tool-mcp_docs_read')}:enabled`);
    const { active } = await last('tools', 'set');
    assert.ok(!active.includes('mcp_docs_read') && active.includes('mcp_docs_search'));
    await click('tools-search-clear');
    await emit('tools/state', { available: true, pending: false, tools: [{ name: 'fetch', group: 'web', active: true, defaultActive: true, description: 'Fetch' }] });
    await shown('tool-count-web', '1/1'); await click('tool-group-web'); await shown('tool-count-web', '0/1');
    await click('tool-expand-web'); await visible(id('tool-fetch'));
    assert.equal(await page.$(id('tool-group-web')), null);
    await click('tool-fetch'); await shown('tool-count-web', '1/1');
    await click('tool-expand-web'); await visible(`${id('tool-group-web')}:enabled`); await gone('tool-fetch');
  });
  await test('tool presets: saved from the conversation, chosen by a role, changed with its agents named, deleted', 'conversation', async () => {
    const chips = await page.$$eval('[data-testid="tools-tab"] .work-nav > *', nodes => nodes.map(node => node.childNodes[0].textContent));
    assert.deepEqual(chips, ['POMP 도구', '스킬', 'MCP', '지식', '규칙']);
    // Two presets are built in: this conversation starts with the default one, and neither can be deleted.
    const names = selector => page.$eval(selector, el => [...el.options].map(option => option.textContent));
    assert.deepEqual(await names(id('tools-preset')), ['기본', '읽기 도구']); assert.equal(await value('tools-preset'), 'all'); await gone('tools-preset-delete');
    await page.select(id('tools-preset'), 'readOnly'); await gone('tools-preset-delete');
    assert.deepEqual(await page.$$eval('[data-testid^="tool-count-"]', nodes => nodes.map(node => node.textContent).filter(text => !text.startsWith('0/'))), ['5/5']);
    await page.select(id('tools-preset'), 'all'); await shown('tools-change-count', '0');
    const choices = () => names('#role-tools-select');
    await click('tab-agents'); await click('agents-tab-roles'); await click('role-edit-implementer'); await visible('#role-tools-select');
    assert.deepEqual(await choices(), ['기본', '읽기 도구']);
    await page.keyboard.press('Escape'); await gone('role-editor'); await click('tab-tools'); await click('tools-tab-conversation');

    // Nothing differs from the chosen preset yet, so there is nothing to save. A new preset takes the tools as they are switched now.
    const saveButton = id('tools-preset-save');
    assert.deepEqual(await page.$$eval('.conv-preset-actions > button', nodes => nodes.map(node => node.textContent)), ['저장', '새 프리셋']); await visible(`${saveButton}:disabled`);
    await click('tool-group-web'); await visible(`${saveButton}:enabled`); await click('tools-preset-new');
    assert.equal(await page.$eval(id('tools-preset-form'), el => el.querySelectorAll('label').length), 0); await click('tools-preset-confirm');
    await shown('tools-preset-error', '이름'); assert.deepEqual(await frames('tools', 'savePreset'), []);
    await fill('tools-preset-name', '코드 검토용'); await click('tools-preset-confirm'); await gone('tools-preset-form');
    const created = await last('tools', 'savePreset');
    assert.equal(created.expectedHash, undefined);
    assert.ok(created.active.includes('read') && !created.active.includes('web_search'));
    assert.equal(await value('tools-preset'), 'preset:코드 검토용'); await visible(`${saveButton}:disabled`);
    await click('tools-preset-new'); await fill('tools-preset-name', '코드 검토용'); await click('tools-preset-confirm');
    await shown('tools-preset-error', '이미'); await page.keyboard.press('Escape'); await gone('tools-preset-form'); await gone('tools-preset-error');
    // Saving a preset neither applies nor drops the selection of this conversation; choosing it restores its tools.
    await shown('tools-change-count', '2'); assert.deepEqual(await frames('tools', 'set'), []);
    await click('tool-group-web'); await shown('tools-change-count', '0');
    await page.select(id('tools-preset'), 'all'); await page.select(id('tools-preset'), 'preset:코드 검토용'); await shown('tools-change-count', '2');
    // An open dialog keeps the tools it is about as they are.
    await click('tools-preset-new'); await visible(id('tools-preset-form'));
    for (const control of ['tool-fetch', 'tools-reset', 'tools-apply']) await visible(`${id(control)}:disabled`);
    await page.keyboard.press('Escape'); await gone('tools-preset-form'); await visible(`${id('tools-apply')}:enabled`);
    // Going back to the agent's own tools leaves the chosen preset too: the next save must not write them into it.
    await click('tools-reset'); await shown('tools-change-count', '0'); await page.waitForFunction(selector => document.querySelector(selector).value === 'all', {}, id('tools-preset'));
    await visible(`${saveButton}:disabled`); await page.select(id('tools-preset'), 'preset:코드 검토용'); await shown('tools-change-count', '2');
    // Save puts later changes into the chosen preset, at once while no agent uses it. A built-in one stays: its changes become a new preset.
    await click('tool-fetch'); await click('tools-preset-save'); await visible(`${saveButton}:disabled`); await gone('tools-preset-form');
    const changed = await last('tools', 'savePreset');
    assert.equal(changed.name, '코드 검토용'); assert.ok(changed.expectedHash && changed.active.includes('fetch') && !changed.active.includes('web_search'));
    await page.select(id('tools-preset'), 'all'); await click('tool-fetch'); await click('tools-preset-save');
    assert.equal(await page.$eval(`${id('tools-preset-form')} h3`, el => el.textContent), '새 프리셋'); await page.keyboard.press('Escape'); await gone('tools-preset-form');
    await page.select(id('tools-preset'), 'preset:코드 검토용'); await shown('tools-change-count', '1');

    // Every role can take it: one of all projects like one of this project.
    await click('tab-agents'); await click('agents-tab-roles'); await click('role-edit-reviewer-strict'); await visible('#role-tools-select');
    assert.deepEqual(await choices(), ['기본', '읽기 도구', '코드 검토용']); assert.equal(await page.$eval('#role-tools-select', el => el.value), 'readOnly');
    await page.keyboard.press('Escape'); await gone('role-editor');
    await click('role-edit-implementer'); await visible('#role-tools-select');
    // A long list scrolls inside its picker, and Escape closes the picker, not the form.
    await page.$eval('#role-tools-select', el => { for (let i = 0; i < 30; i++) el.add(new Option(`긴 목록 ${i}`, `extra-${i}`)); });
    await page.click('#role-tools-select');
    const picker = await page.$eval('#role-tools-select', async el => { await new Promise(done => setTimeout(done, 300)); const first = el.options[0].getBoundingClientRect(), last = el.options[el.options.length - 1].getBoundingClientRect();
      return { open: el.matches(':open'), content: last.bottom - first.top, height: parseFloat(getComputedStyle(el, '::picker(select)').height) }; });
    assert.ok(picker.open && picker.height <= 180 && picker.content > picker.height * 2, JSON.stringify(picker));
    await page.keyboard.press('Escape'); await visible(id('role-editor')); assert.equal(await page.$eval('#role-tools-select', el => el.matches(':open')), false);
    await page.$eval('#role-tools-select', el => { for (const option of [...el.options]) if (option.value.startsWith('extra-')) option.remove(); });
    await page.select('#role-tools-select', 'preset:코드 검토용'); await click('role-save-btn'); await gone('role-editor');
    const { role } = await last('agents', 'saveRole');
    assert.equal(role.toolsPreset, '코드 검토용'); assert.equal(role.tools, 'custom'); await shown('role-tools-implementer', '코드 검토용');
    // A copy for all projects keeps it.
    await click('role-copy-implementer'); await click('role-scope-user'); await visible(`${id('role-save-btn')}:enabled`);
    assert.equal(await page.$eval('#role-tools-select', el => el.value), 'preset:코드 검토용');
    await page.keyboard.press('Escape'); await gone('role-editor');
    await click('role-edit-implementer'); await page.select('#role-tools-select', 'readOnly'); await click('role-save-btn'); await gone('role-editor');
    assert.equal((await last('agents', 'saveRole')).role.toolsPreset, undefined); await shown('role-tools-implementer', '읽기 도구');
    await page.evaluate(() => window.chrome.webview.addEventListener('message', ({ data }) => { if (data.type === 'agents/state') window.lastAgents = data.payload; }));
    await click('role-edit-implementer'); await page.select('#role-tools-select', 'preset:코드 검토용'); await click('role-save-btn'); await gone('role-editor');

    // Its agents are named before a change reaches them.
    await click('tab-tools'); await click('tools-tab-conversation'); await click('tool-fetch'); const saves = (await frames('tools', 'savePreset')).length;
    await click('tools-preset-save'); await shown('tools-preset-users', '구현자'); assert.equal((await frames('tools', 'savePreset')).length, saves);
    // The last agent leaves the preset while the dialog is open: no sentence without names.
    const linked = await page.evaluate(() => window.lastAgents);
    await emit('agents/state', { ...linked, roles: linked.roles.map(({ toolsPreset, ...role }) => role) });
    await gone('tools-preset-users'); await visible(`${id('tools-preset-confirm')}:enabled`);
    await emit('agents/state', linked); await shown('tools-preset-users', '구현자');
    await click('tools-preset-confirm'); await gone('tools-preset-form');
    // Nothing is left to save, so the focus does not go back to the disabled button.
    await page.waitForFunction(selector => document.activeElement === document.querySelector(selector), {}, id('tools-preset-new'));
    const spread = await last('tools', 'savePreset'); assert.ok(spread.expectedHash && spread.expectedHash !== changed.expectedHash && !spread.active.includes('fetch'));

    const original = page.viewport();
    try {
      for (const width of [450, 300, 190]) {
        await page.setViewport({ width, height: 650 });
        assert.ok(await page.$eval('[data-testid="tools-tab"]', el => [...el.querySelectorAll('.work-nav > *, .conv-preset > *, .conv-preset-actions > *')].every(node => node.getBoundingClientRect().right <= innerWidth)), `overflow at ${width}`);
      }
    } finally { await page.setViewport(original); }
    // A refused deletion says why and keeps the preset.
    const saved = await page.evaluate(() => window.lastAgents);
    await emit('agents/state', { ...saved, toolPresets: saved.toolPresets.map(preset => ({ ...preset, hash: 'stale' })) });
    await click('tools-preset-delete'); await click('tools-preset-delete-yes'); await shown('tools-preset-error', 'changed');
    await page.keyboard.press('Escape'); await gone('tools-preset-delete-confirm'); await gone('tools-preset-error');
    await emit('agents/state', saved); assert.deepEqual(await names(id('tools-preset')), ['기본', '읽기 도구', '코드 검토용']);
    await click('tools-preset-delete'); await shown('tools-preset-delete-users', '구현자'); await click('tools-preset-delete-yes'); await gone('tools-preset-delete-confirm');
    assert.ok((await last('tools', 'deletePreset')).expectedHash); assert.deepEqual(await names(id('tools-preset')), ['기본', '읽기 도구']);
  }, 'ko');
  await test('conversation group search exposes all four AutoResearch tools and the Git risk', 'conversation', async () => {
    const list = id('tool-list-autoresearch');
    for (const query of ['자동 연구', 'AutoResearch']) {
      await fill('tools-search', query);
      await visible(id('tool-log_experiment'));
      assert.equal(await page.$eval(id('tool-expand-autoresearch'), button => button.innerText), '자동 연구');
      assert.deepEqual(await page.$$eval(`${list} .conv-tool-name`, names => names.map(name => name.innerText)),
        ['init_experiment', 'run_experiment', 'log_experiment', 'update_notes']);
    }
    await shown('tool-list-autoresearch', 'Git');
    await click('tools-search-clear');
    await visible(id('tool-goal')); await visible(id('tool-request_goal_run'));
    assert.equal(await page.$$eval('#tools-conversation button', buttons => buttons.some(b => b.innerText.trim() === '목표 실행')), false);
    const shots = path.join(root, 'artifacts/screenshots');
    await mkdir(shots, { recursive: true });
    const viewport = page.viewport();
    await page.setViewport({ width: 475, height: 900 });
    await (await visible('#tools-conversation .conv-tools')).screenshot({ path: path.join(shots, 'tools-groups-ko.png') });
    await page.setViewport(viewport);
  }, 'ko');
  await test('startup trust retains every detail with one open action per path and rejects stale consent', null, async () => {
    await emit('bridge/state', { state: 'failed', reason: 'workspaceTrustRequired' });
    await visible(id('workspace-trust-files'));
    const path = '.mcp.json', root = 'C:\\repo\\Pomp';
    await emit('workspace/trustState', { root, required: true, trusted: false, fingerprint: 'fixture', files: [
      { path, kind: 'mcp', detail: 'first endpoint' }, { path: '.omp/config.yml', kind: 'settings', detail: 'project defaults' },
      { path, kind: 'mcp', detail: 'second endpoint' },
    ] });
    for (const detail of ['first endpoint', 'second endpoint', 'project defaults']) await shown('workspace-trust-files', detail);
    assert.equal(await page.$$eval(id(`workspace-trust-open-${path}`), buttons => buttons.length), 1);
    await visible(id('workspace-trust-open-.omp/config.yml')); await click(`workspace-trust-open-${path}`);
    assert.deepEqual(await page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'workspace/trust' && m.payload.action === 'open').map(m => m.payload.path)), [path]);
    await shown('workspace-trust-error', 'Opening this file requires Visual Studio.');
    await emit('workspace/trustState', { root, required: true, trusted: false, fingerprint: 'old', files: [{ path, kind: 'mcp', detail: 'old endpoint' }] });
    await shown('workspace-trust-files', 'old endpoint');
    await click('workspace-trust-accept');
    await shown('workspace-trust-error', 'The configuration changed.');
    await click('workspace-trust-accept');
    await gone('workspace-trust');
    await visible(`${id('composer-input')}:enabled`);
  });
  await test('skill pick cancellation, preview, conflict and scoped import', 'skills', async () => {
    await click('skills-import'); await shown('skills-import-summary', 'release-notes'); await shown('skills-import-summary', '3');
    await page.keyboard.press('Escape'); await gone('skills-import-form'); assert.deepEqual(await frames('skills', 'import'), []);
    await click('skills-import'); await click('skills-import-scope-user'); await click('skills-import-save'); await shown('skills-import-error', 'already exists');
    await click('skills-import-scope-project'); await click('skills-import-save'); await gone('skills-import-form');
    const [user, project] = await frames('skills', 'import'); assert.equal(user.scope, 'user'); assert.equal(project.scope, 'project'); assert.equal(user.ticket, project.ticket);
    assert.equal(await page.$$eval(id('skill-row-release-notes'), rows => rows.length), 2);
    await click('skill-delete-release-notes', 'user'); await click('skills-delete-yes'); await gone('skills-delete-confirm');
    await click('skills-import'); await click('skills-import-scope-user'); await click('skills-import-save'); await gone('skills-import-form');
    await visible(scoped('skills-edit-user-release-notes', 'user')); assert.equal((await last('skills', 'import')).scope, 'user');
  });
  await test('new skill remains reachable beyond the first page of a filtered collection', 'skills', async () => {
    await fill('skills-search', 'team recipe'); await click('skills-create'); await fill('skills-name', 'zzz-new-skill'); await fill('skills-description', 'Notes about review');
    await click('skills-create-save'); await gone('skills-create-form'); await visible(id('skill-row-zzz-new-skill'));
    assert.equal(await value('skills-search'), ''); assert.equal(await page.evaluate(() => document.activeElement.dataset.testid), 'skill-row-zzz-new-skill');
  }, 'en', 'bulk=1');
  await test('MCP entry and refresh load the catalog once and keep installation locked until the reply', 'mcp', async () => {
    const before = (await frames('mcp', 'refresh')).length;
    await emit('catalog/state', { entries: [] }); await gone('catalog-row-github');
    await click('tools-tab-skills'); await click('tools-tab-mcp'); await visible(`${id('catalog-install-github')}:enabled`);
    assert.equal((await frames('mcp', 'refresh')).length, before + 1);
    await page.evaluate(() => {
      const bridge = window.chrome.webview, deliver = bridge.postMessage.bind(bridge);
      bridge.postMessage = frame => {
        if (frame.type !== 'mcp/command' || frame.payload.action !== 'refresh') return deliver(frame);
        bridge.postMessage = deliver;
        window.rejectRefresh = () => window.pompMockHost.emit({ type: 'mcp/reply', payload: { requestId: frame.payload.requestId, ok: false, error: 'Fixture refresh failed' } });
      };
    });
    await click('mcp-refresh'); await visible(`${id('mcp-refresh')}:disabled`);
    assert.equal(await page.$eval(id('catalog-install-github'), b => b.disabled), true);
    await page.evaluate(() => window.rejectRefresh()); await shown('mcp-view', 'Fixture refresh failed');
    await emit('catalog/state', { entries: [] }); await gone('catalog-row-github');
    await click('mcp-refresh'); await visible(`${id('catalog-install-github')}:enabled`);
    assert.equal((await frames('mcp', 'refresh')).length, before + 2);
    assert.deepEqual(await frames('catalog', 'refresh'), []);
    assert.doesNotMatch(await page.$eval(id('mcp-view'), el => el.innerText), /Fixture refresh failed/);
    await click('catalog-install-github'); await fill('catalog-input-token', 'fixture'); await click('catalog-install-run');
    await gone('catalog-install'); await visible(scoped('mcp-edit-github', 'user')); assert.equal(await page.$(id('catalog-install-github')), null); await shown('catalog-row-github', 'Installed');
    assert.deepEqual((await frames('catalog', 'install')).map(p => [p.id, p.scope]), [['github', 'user']]);
  });
  await test('MCP transport editor, masks, scope collisions, test, toggle, delete and restart', 'mcp', async () => {
    const name = 'audit-server', args = ['--fixture', '', 'two\nlines', ' spaced '];
    await click('mcp-add'); await fill('mcp-name', 'bad/name'); await click('mcp-save'); await shown('mcp-validation', 'single spaces');
    await fill('mcp-name', name); await fill('mcp-command', 'fixture-only'); await fill('mcp-args', '[1]'); await click('mcp-save'); await shown('mcp-validation', 'array');
    await fill('mcp-args', JSON.stringify(args)); await click('mcp-env-add'); await fill('mcp-env-name-0', 'TOKEN'); await fill('mcp-env-value-0', 'test-fixture-only'); await click('mcp-save'); await gone('mcp-editor');
    assert.deepEqual((await last('mcp', 'save')).server.args, args); await shown(`mcp-row-${name}`, '••••');
    await click(`mcp-edit-${name}`, 'project'); assert.equal(await value('mcp-env-value-0'), '••••'); await fill('mcp-env-name-0', 'RENAMED'); await click('mcp-save'); await shown('mcp-validation', 'value again');
    await fill('mcp-env-name-0', 'TOKEN'); await fill('mcp-command', 'fixture-updated'); await click('mcp-save'); await gone('mcp-editor');
    const saved = await last('mcp', 'save'); assert.deepEqual(saved.server.args, args); assert.deepEqual(saved.server.env, { TOKEN: '••••' }); assert.ok(saved.expectedHash);
    await click(`mcp-test-${name}`, 'project'); await shown('mcp-test-output', 'Connected'); assert.equal((await last('mcp', 'test')).scope, 'project'); assert.ok((await last('mcp', 'test')).expectedHash);
    await click(`mcp-toggle-${name}`, 'project'); await visible(id('mcp-test-stale')); assert.equal(await page.$eval(scoped(`mcp-test-${name}`, 'project'), b => b.disabled), true);
    await click(`mcp-toggle-${name}`, 'project'); await click('mcp-add'); await click('mcp-scope-user'); await fill('mcp-name', name); await click('mcp-type-sse');
    assert.equal(await page.$(id('mcp-env-add')), null); await fill('mcp-url', 'http://user@127.0.0.1/fixture'); await click('mcp-save'); await shown('mcp-validation', 'invalid');
    await fill('mcp-url', 'http://127.0.0.1/fixture'); await click('mcp-header-add'); await fill('mcp-header-name-0', 'X-Fixture'); await fill('mcp-header-value-0', 'fixture-value');
    await click('mcp-save'); await gone('mcp-editor'); assert.equal((await last('mcp', 'save')).server.type, 'sse');
    for (const scope of ['project', 'user']) assert.equal(await page.$eval(scoped(`mcp-test-${name}`, scope), b => b.disabled), true);
    await click(`mcp-edit-${name}`, 'user'); assert.equal(await value('mcp-header-value-0'), '••••'); await click('mcp-type-http');
    await fill('mcp-url', 'http://127.0.0.1:12345/other'); await click('mcp-save'); await shown('mcp-validation', 'Re-enter');
    await fill('mcp-url', 'http://127.0.0.1/newpath'); await fill('mcp-header-name-0', 'x-fixture'); await click('mcp-save'); await gone('mcp-editor');
    assert.deepEqual((await last('mcp', 'save')).server.headers, { 'x-fixture': '••••' });
    await click(`mcp-delete-${name}`, 'user'); await shown('mcp-delete-confirm', 'Global'); await page.keyboard.press('Escape'); assert.deepEqual(await frames('mcp', 'delete'), []);
    await click(`mcp-delete-${name}`, 'user'); await click('mcp-delete-yes'); await gone('mcp-delete-confirm'); assert.equal((await last('mcp', 'delete')).scope, 'user');
    await visible(`${scoped(`mcp-test-${name}`, 'project')}:enabled`); await click('mcp-refresh'); await click('mcp-restart'); await gone('mcp-restart-banner');
  });
  await test('a manual MCP definition reserves only its own catalog destination', 'mcp', async () => {
    for (const scope of ['project', 'user']) {
      await click('mcp-add'); await click(`mcp-scope-${scope}`); await fill('mcp-name', 'github'); await fill('mcp-command', 'fixture'); await click('mcp-save'); await gone('mcp-editor');
      if (scope === 'project') {
        await click('catalog-install-github'); await shown('catalog-install', 'Global'); assert.equal(await page.$eval(id('mcp-add'), e => e.disabled), true);
        await page.keyboard.press('Escape'); await gone('catalog-install');
      }
    }
    await shown('catalog-row-github', 'already exists'); assert.equal(await page.$(id('catalog-install-github')), null);
    await click('mcp-delete-github', 'user'); await click('mcp-delete-yes'); await gone('mcp-delete-confirm'); await visible(id('catalog-install-github'));
    assert.deepEqual(await frames('catalog', 'install'), []); await visible(scoped('mcp-edit-github', 'project'));
  });
  await test('MCP JSON wrappers, invalid siblings, secret preview, partial save, retry and stop', 'mcp', async () => {
    await click('mcp-import'); await fill('mcp-import-text', '{"servers":{"demo":{"command":"a","command":"b"}}}'); await visible(id('mcp-import-unreadable'));
    const incoming = { servers: { tracker: { command: 'demo' }, 'batch-http': { type: 'streamable-http', url: 'http://127.0.0.1/fixture', headers: { Authorization: 'fixture-header' } }, broken: null, cwd: { command: 'demo', cwd: 'other' }, unresolved: { command: 'demo', args: ['${input:port}'] }, editorEnv: { command: 'demo', env: { TOKEN: '${env:FIXTURE}' } }, projectPath: { command: '${workspaceFolder}/server' }, 'remote-env': { url: 'http://127.0.0.1/mcp', env: { KEY: 'unused' } }, 'batch-retry': { command: 'demo', disabled: true } } };
    await fill('mcp-import-text', JSON.stringify(incoming)); await shown('mcp-import-run', 'Import 3'); await click('mcp-import-scope-user'); await shown('mcp-import-run', 'Import 2');
    const preview = await page.$eval(id('mcp-import-preview'), e => e.innerText); assert.match(preview, /name already exists/); assert.match(preview, /cwd/); assert.match(preview, /••••/); assert.ok(!preview.includes('fixture-header'));
    await click('mcp-import-cancel'); await gone('mcp-import-dialog'); assert.deepEqual(await frames('mcp', 'save'), []);
    await page.evaluate(() => {
      const bridge = window.chrome.webview, deliver = bridge.postMessage.bind(bridge); let fail = true;
      bridge.postMessage = frame => {
        if (frame.type === 'mcp/command' && frame.payload.action === 'save') {
          if (frame.payload.name === 'batch-retry' && fail) { fail = false; window.pompMockHost.emit({ type: 'mcp/reply', payload: { requestId: frame.payload.requestId, ok: false, error: 'Fixture write conflict' } }); return; }
          if (frame.payload.name === 'hold') { window.finishHeld = () => deliver(frame); return; }
        }
        deliver(frame);
      };
    });
    await click('mcp-import'); await click('mcp-import-scope-user'); await fill('mcp-import-text', JSON.stringify(incoming)); await click('mcp-import-run');
    await shown('mcp-import-dialog', 'Fixture write conflict'); await shown('mcp-import-dialog', 'Saved 1'); await shown('mcp-import-run', 'Import 1'); await click('mcp-import-run'); await gone('mcp-import-dialog'); await shown('mcp-import-done', 'Saved 2');
    const saved = await frames('mcp', 'save'); assert.deepEqual(saved.map(s => [s.name, s.scope, s.server.enabled]), [['batch-http', 'user', true], ['batch-retry', 'user', false]]);
    await click('mcp-import'); await fill('mcp-import-text', JSON.stringify({ mcpServers: { hold: { command: 'only', enabled: true }, unsaved: { command: 'unused' } }, disabledServers: ['hold'] })); await click('mcp-import-run');
    await shown('mcp-import-cancel', 'Stop after'); await click('mcp-import-cancel'); await page.evaluate(() => window.finishHeld()); await gone('mcp-import-dialog'); await shown('mcp-import-done', 'Saved 1');
    assert.equal((await last('mcp', 'save')).server.enabled, false); assert.equal(await page.$(id('mcp-row-unsaved')), null);
    const bare = { bare: { type: 'sse', url: 'http://127.0.0.1/test', headers: { 'X-Fixture': '${FIXTURE:-default}' } } };
    await click('mcp-import'); await fill('mcp-import-text', JSON.stringify(bare)); await click('mcp-import-run'); await gone('mcp-import-dialog'); await shown('mcp-row-bare', 'sse');
    assert.equal((await last('mcp', 'save')).server.headers['X-Fixture'], '${FIXTURE:-default}');
  });
  await test('workspace switch cannot retarget the rest of a pending MCP import', 'mcp', async () => {
    await page.evaluate(() => {
      const bridge = window.chrome.webview, deliver = bridge.postMessage.bind(bridge);
      window.batchWrites = [];
      bridge.postMessage = frame => {
        if (frame.type === 'mcp/command' && frame.payload.action === 'save') {
          window.batchWrites.push(frame.payload.name);
          if (frame.payload.name !== 'fresh-after-switch') { window.heldResourceWrite = frame.payload; return; }
        }
        deliver(frame);
      };
    });
    await click('mcp-import'); await fill('mcp-import-text', '{"first":{"command":"fixture"},"second":{"command":"fixture"}}'); await click('mcp-import-run'); await shown('mcp-import-cancel', 'Stop after');
    const sessionId = await page.$eval('.partner-tab.active[data-session-id]', el => el.dataset.sessionId);
    await emit('session/info', { sessionId, workingDirectory: 'C:\\isolated-next-workspace', sessionName: 'Fixture switch', isStreaming: false });
    await gone('mcp-import-dialog'); await page.evaluate(() => window.pompMockHost.emit({ type: 'mcp/reply', payload: { requestId: window.heldResourceWrite.requestId, ok: true } }));
    assert.equal(await page.$(id('mcp-import-dialog')), null);
    await click('tab-tools'); await click('tools-tab-mcp'); await click('mcp-import'); await fill('mcp-import-text', '{"fresh-after-switch":{"command":"fixture"}}'); await click('mcp-import-run');
    await gone('mcp-import-dialog'); await shown('mcp-row-fresh-after-switch', 'fixture');
    assert.deepEqual(await page.evaluate(() => window.batchWrites), ['first', 'fresh-after-switch']);
  });
  await test('Korean import diagnosis distinguishes unsupported editor variables from native expressions', 'mcp', async () => {
    await click('mcp-import'); await fill('mcp-import-text', JSON.stringify({ servers: { editor: { command: 'fixture', args: ['${input:port}'] }, native: { command: 'fixture', env: { OPTION: '${OPTION:-default}' } } } }));
    await shown('mcp-import-preview', '원래 편집기'); await shown('mcp-import-run', '1개 가져오기'); await click('mcp-import-cancel');
    assert.deepEqual(await frames('mcp', 'save'), []);
  }, 'ko');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
