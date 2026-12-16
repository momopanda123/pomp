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
    assert.equal(await page.$$eval(id(`skill-reset-${name}`), buttons => buttons.length), 1);
    for (const scope of ['project', 'user']) assert.equal(await page.$eval(scoped(`skill-manage-use-${name}`, scope), b => b.disabled), true);
    await fill('skills-search', 'Updated user notes'); await visible(scoped(`skill-reset-${name}`, 'user'));
    await click(`skill-reset-${name}`); await gone(`skill-reset-${name}`); await visible(`${scoped(`skill-toggle-${name}`, 'user')}:focus`);
    assert.deepEqual((await frames('skills', 'reset')).map(p => [p.name, p.scope]), [[name, undefined]]);
    await fill('skills-search', name);
    await click(`skill-delete-${name}`, 'user'); await shown('skills-delete-confirm', 'All my projects'); await page.keyboard.press('Escape'); assert.deepEqual(await frames('skills', 'delete'), []);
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
    while (await page.$eval(id('skills-pager-next'), el => !el.disabled)) await click('skills-pager-next');
    await visible(scoped(`skill-toggle-${name}`, 'pomp'));
    for (const control of ['toggle', 'reset']) {
      assert.deepEqual(await page.$$eval(id(`skill-${control}-${name}`), buttons => buttons.map(b => b.closest('[data-scope]').dataset.scope)), ['pomp']);
    }
    await click('skills-filter-off'); await visible(scoped(`skill-toggle-${name}`, 'project'));
    assert.equal(await page.$$eval(id(`skill-toggle-${name}`), buttons => buttons.length), 1);
    assert.equal(await page.$$eval(id(`skill-reset-${name}`), buttons => buttons.length), 1);
    await fill('skills-search', 'copy from installed'); await visible(scoped(`skill-open-${name}`, 'installed'));
    assert.equal(await page.$(id(`skill-toggle-${name}`)), null); assert.equal(await page.$(id(`skill-reset-${name}`)), null);
    await fill('skills-search', 'copy from user'); await visible(scoped(`skill-toggle-${name}`, 'user')); await shown(`skill-row-${name}`, 'all scopes');
  });
  await test('Tools keyboard navigation goes straight to Skills and places Knowledge before Rules', 'conversation', async () => {
    await page.focus(id('tools-tab-conversation'));
    for (const [key, view] of [['ArrowRight', 'skills'], ['End', 'rules'], ['ArrowLeft', 'knowledge']]) {
      await page.keyboard.press(key);
      await visible(`${id(`tools-tab-${view}`)}[aria-selected="true"]:focus`);
    }
  });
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
    await gone('catalog-install'); await visible(scoped('mcp-edit-github', 'user')); assert.equal(await page.$(id('catalog-install-github')), null);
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
    await click(`mcp-delete-${name}`, 'user'); await shown('mcp-delete-confirm', 'All my projects'); await page.keyboard.press('Escape'); assert.deepEqual(await frames('mcp', 'delete'), []);
    await click(`mcp-delete-${name}`, 'user'); await click('mcp-delete-yes'); await gone('mcp-delete-confirm'); assert.equal((await last('mcp', 'delete')).scope, 'user');
    await visible(`${scoped(`mcp-test-${name}`, 'project')}:enabled`); await click('mcp-refresh'); await click('mcp-restart'); await gone('mcp-restart-banner');
  });
  await test('a manual MCP definition reserves only its own catalog destination', 'mcp', async () => {
    for (const scope of ['project', 'user']) {
      await click('mcp-add'); await click(`mcp-scope-${scope}`); await fill('mcp-name', 'github'); await fill('mcp-command', 'fixture'); await click('mcp-save'); await gone('mcp-editor');
      if (scope === 'project') {
        await click('catalog-install-github'); await shown('catalog-install', 'All my projects'); assert.equal(await page.$eval(id('mcp-add'), e => e.disabled), true);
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
