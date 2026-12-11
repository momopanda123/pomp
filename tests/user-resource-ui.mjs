// Real React forms in a disposable Edge profile; only the WebView2/VS boundary is simulated. No executable or MCP endpoint is contacted.
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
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
      await click('tab-tools'); await click(`tools-tab-${section}`); await visible(`${id(section === 'skills' ? 'skills-create' : 'mcp-add')}:enabled`);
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
    await click('skill-open-visual-studio'); await visible(`${id('skills-create')}:enabled`); assert.equal((await last('skills', 'open')).scope, 'installed'); assert.equal(await page.$(id('skill-toggle-visual-studio')), null);
    await click(`skill-toggle-${name}`, 'user'); await visible(`${scoped(`skill-reset-${name}`, 'project')}:enabled`);
    assert.equal(await page.$eval(scoped(`skill-manage-use-${name}`, 'project'), b => b.disabled), true);
    await click(`skill-reset-${name}`, 'project'); await gone(`skill-reset-${name}`);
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
