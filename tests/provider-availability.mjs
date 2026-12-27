// node tests/provider-availability.mjs — headless Edge + the DEV mock. What the accounts page, the key picker, the role model picker and the
// messenger settings offer when omp's provider list, a provider, a messenger type or a target is missing, unavailable or only temporarily unknown.
// Every case runs; all failures are reported together.
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const webui = path.join(root, 'src/Pomp.WebUI');
const puppeteer = createRequire(path.join(root, '.agents/webui/tools/package.json'))('puppeteer-core');
const { createServer } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-provider-availability-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0, hmr: false, watch: null } });
let browser;
const failures = [];
try {
  await server.listen();
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run', '--disable-background-networking'] });
  const id = name => `[data-testid="${name}"]`;
  const errors = [];

  /** A page whose `setup/command` and `remote/command` are answered from `setup` / `remote`; `unreachable` actions fail to post. */
  const open = async ({ setup, remote, unreachable = [] }) => {
    const page = await browser.newPage();
    page.on('pageerror', error => errors.push(error.message));
    page.setDefaultTimeout(5000);
    page.setDefaultNavigationTimeout(60_000);
    await page.setViewport({ width: 660, height: 1000 });
    await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=en&autosend=0&wordCompletion=0&speed=50`);
    await page.waitForSelector(`${id('composer-input')}:enabled`, { timeout: 30_000 });
    await page.evaluate((setup, remote, unreachable) => {
      const bridge = window.chrome.webview, post = bridge.postMessage;
      const sent = [];
      window.fixture = {
        sent, setup, remote,
        show(requestId) { window.pompMockHost.emit({ type: 'setup/state', payload: { ...window.fixture.setup, requestId } }); },
        showRemote(requestId) { window.pompMockHost.emit({ type: 'remote/state', payload: { ...window.fixture.remote, requestId, ok: true } }); },
      };
      bridge.postMessage = function (message) {
        if (message.type !== 'setup/command' && message.type !== 'remote/command') return post.call(this, message);
        if (unreachable.includes(message.payload.action)) throw new Error('unreachable');
        sent.push(message.payload);
        if (message.type === 'setup/command') setTimeout(() => window.fixture.show(message.payload.requestId), 0);
        else setTimeout(() => window.fixture.showRemote(message.payload.requestId), 0);
      };
      if (setup) window.fixture.show();
      if (remote) window.fixture.showRemote();
    }, setup ?? null, remote ?? null, unreachable);
    return page;
  };
  const click = async (page, name) => { const el = await page.waitForSelector(`${id(name)}:enabled`, { visible: true }); await el.click(); };
  const test = async (name, state, run) => {
    let page;
    try { page = await open(state); await run(page); console.log(`ok   ${name}`); }
    catch (error) { failures.push(name); console.log(`FAIL ${name}\n     ${String(error.message).split('\n').slice(0, 12).join('\n     ')}`); }
    finally { await page?.close(); }
  };

  const acp = { id: 'antigravity-acp', name: 'Antigravity ACP', kind: 'signIn', authenticated: false, available: true };
  const base = { login: { state: 'idle' }, keys: [], apiKeyProviders: [], localServers: [], providers: [acp] };

  // ---- Accounts: the host always adds its own ACP row, also when omp's list could not be read ----
  await test('a growing catalog keeps its last service and the separate ACP entry', { setup: { ...base, providers: [
    ...Array.from({ length: 501 }, (_, i) => ({ ...acp, id: `service-${i}`, name: `Service ${i}` })), acp,
  ] } }, async page => {
    await click(page, 'tab-accounts');
    await page.waitForSelector(id('provider-service-0'));
    assert.ok(await page.$(id('login-antigravity-acp')), 'ACP entry missing');
    await page.type(id('provider-search'), 'service-500');
    await page.waitForSelector(id('provider-service-500'));
  });
  await test('usage that arrives before omp\'s list does not call a subscription an API key', { setup: { ...base,
    usage: { revision: 1, fetchedAt: '2026-01-01T00:00:00Z', reports: [{ provider: 'anthropic', limits: [] }] } } }, async page => {
    await click(page, 'tab-accounts');
    await page.waitForSelector('.acct-name');
    assert.equal(await page.$(id('account-kind-anthropic')), null, 'an unlisted provider has a sign-in kind');
    await page.evaluate(entry => { window.fixture.setup.providers = [...window.fixture.setup.providers, entry]; window.fixture.show(); },
      { id: 'anthropic', name: 'Anthropic', kind: 'signIn', authenticated: true, available: true, accounts: [{ credentialId: 1, label: 'me@example.com', type: 'oauth' }] });
    await page.waitForFunction(sel => /subscription/i.test(document.querySelector(sel)?.textContent ?? ''), {}, id('account-kind-anthropic'));
  });
  await test('a failed omp list keeps ACP and still offers the terminal sign-in', { setup: { ...base, providersError: 'Helper unavailable' } }, async page => {
    await click(page, 'tab-accounts');
    await page.waitForSelector(id('providers-error'));
    assert.equal(await page.$eval(id('login-antigravity-acp'), el => el.disabled), false, 'ACP does not depend on omp');
    await click(page, 'providers-console');
    assert.deepEqual(await page.evaluate(() => window.fixture.sent.filter(c => c.action === 'loginConsole').map(c => c.provider ?? null)), [null]);
  });
  await test('a list request that never reached the host ends in an error with a retry, not in endless loading', { setup: base, unreachable: ['listProviders'] }, async page => {
    await click(page, 'tab-accounts');
    await page.waitForSelector(id('providers-retry'), { visible: true });
    assert.equal(await page.$(id('providers-loading')), null);
  });
  await test('sign-in entries whose short names are equal stay distinguishable', { setup: { ...base, providers: [acp,
    { id: 'anthropic', name: 'Anthropic (Claude Pro/Max)', kind: 'signIn', authenticated: false, available: true },
    { id: 'acme', name: 'Acme Code', kind: 'signIn', authenticated: false, available: true },
    { id: 'acme-global', name: 'Acme Code (Global)', kind: 'signIn', authenticated: false, available: true },
    { id: 'twin-a', name: 'Twin', kind: 'signIn', authenticated: false, available: true },
    { id: 'twin-b', name: 'Twin', kind: 'signIn', authenticated: false, available: false },
  ] } }, async page => {
    await click(page, 'tab-accounts');
    await page.waitForSelector(id('provider-acme'));
    assert.deepEqual(await page.$$eval(`${id('provider-list')} .prov-tile`, tiles => tiles.map(tile => [tile.querySelector('.prov-tile-name').textContent, tile.disabled])),
      [['Anthropic', false], ['Antigravity ACP', false], ['Acme Code', false], ['Acme Code (Global)', false], ['Twin (twin-a)', false], ['Twin (twin-b)', true]]);
  });
  await test('a key entry omp cannot use is disabled; an unavailable sign-in does not take the API key away', { setup: { ...base,
    providers: [acp,
      { id: 'anthropic', name: 'Anthropic', kind: 'signIn', authenticated: false, available: false },
      { id: 'steady', name: 'Steady', kind: 'apiKey', authenticated: false, available: true },
      { id: 'gone', name: 'Gone', kind: 'apiKey', authenticated: false, available: false }],
    apiKeyProviders: [{ id: 'anthropic', label: 'Anthropic', envVar: 'A' }, { id: 'steady', label: 'Steady', envVar: 'S' }, { id: 'gone', label: 'Gone', envVar: 'G' }, { id: 'openai', label: 'OpenAI', envVar: 'O' }],
    keys: [{ id: 'k1', provider: 'gone', envVar: 'G', savedUtc: '2026-01-01T00:00:00Z', active: true }],
  } }, async page => {
    await click(page, 'tab-accounts');
    await page.waitForSelector(id('saved-key-gone'));
    if (!await page.$(id('key-provider-list'))) await click(page, 'key-toggle');
    await page.waitForSelector(id('key-provider-gone'));
    assert.deepEqual(await page.$$eval(`${id('key-provider-list')} .prov-tile`, tiles => tiles.map(tile => [tile.dataset.testid, tile.disabled])), [
      ['key-provider-local', false], ['key-provider-anthropic', false], ['key-provider-steady', false], ['key-provider-gone', true], ['key-provider-openai', false]]);
    assert.match(await page.$eval(id('key-provider-gone'), el => el.textContent), /Unavailable/);
    assert.equal(await page.$eval(id('remove-key-gone'), el => el.disabled), false, 'the saved key stays and can be removed');
  });

  // ---- Role model picker ----
  const models = [
    { provider: 'anthropic', id: 'sonnet' }, { provider: 'openai-codex', id: 'luna' }, { provider: 'corp-gateway', id: 'corp-1' },
    { provider: 'groq', id: 'llama' }, { provider: 'antigravity-acp', id: 'gemini-pro' }, { provider: 'local-removed', id: 'qwen' }, { provider: 'gone', id: 'g1' },
  ];
  const direct = async page => {
    await click(page, 'tab-agents');
    await click(page, 'agents-tab-roles');
    await click(page, 'role-edit-scout');
    await click(page, 'role-model-picker');
    await click(page, 'role-model-direct');
    await click(page, 'role-model-direct-picker');
    await page.waitForSelector(id('role-model-direct-popover'));
    await page.waitForFunction(() => !document.querySelector('[data-testid="role-model-direct-popover"] .picker-status:not(.error)[role="status"]')?.textContent.includes('Loading'));
    return page.$$eval(`${id('role-model-direct-popover')} [role="option"]`, rows => rows.map(row => row.title || row.ariaDescription).sort());
  };
  const keyed = { ...base, models, apiKeyProviders: [{ id: 'groq', label: 'Groq', envVar: 'GROQ_API_KEY' }, { id: 'anthropic', label: 'Anthropic', envVar: 'ANTHROPIC_API_KEY' }] };
  await test('role models: omp\'s models stay selectable while its sign-in list cannot be read', { setup: { ...keyed, providersError: 'Helper unavailable' } }, async page => {
    assert.deepEqual(await direct(page), ['anthropic/sonnet', 'corp-gateway/corp-1', 'gone/g1', 'groq/llama', 'openai-codex/luna']);
    assert.match(await page.$eval(`${id('role-model-direct-popover')} [role="alert"]`, el => el.textContent), /Helper unavailable/);
  });
  const listed = [acp,
    { id: 'openai-codex', name: 'OpenAI', kind: 'signIn', authenticated: false, available: true },
    { id: 'anthropic', name: 'Anthropic', kind: 'signIn', authenticated: false, available: false },
    { id: 'gone', name: 'Gone', kind: 'apiKey', authenticated: true, available: false }];
  const savedKey = [{ id: 'k1', provider: 'anthropic', envVar: 'ANTHROPIC_API_KEY', savedUtc: '2026-01-01T00:00:00Z', active: true }];
  await test('role models: a provider omp configures without a sign-in entry is offered, a signed-out or unusable one is not', { setup: { ...keyed, providers: listed, keys: savedKey } }, async page => {
    assert.deepEqual(await direct(page), ['anthropic/sonnet', 'corp-gateway/corp-1', 'groq/llama']);
  });
  await test('role models: a removed key\'s models are not offered from the engine still running with it', { setup: { ...keyed, providers: listed, keys: savedKey, restartRecommended: true } }, async page => {
    assert.deepEqual(await direct(page), ['anthropic/sonnet', 'corp-gateway/corp-1']);
  });

  // ---- Messenger settings ----
  const caps = { buttons: true, edit: true, threads: true, attachments: true, approvals: false, maxMessageLength: 4096, markup: 'html' };
  const field = (key, type, extra = {}) => ({ key, label: key, labelKo: key, type, required: false, default: null, placeholder: null, options: null, advanced: false, ...extra });
  const connector = (id, type, extra) => ({ id, type, name: id, enabled: true, values: {}, secrets: {}, workspace: null, state: 'connected', detail: null, identity: null,
    lease: { owner: 'this', label: 'Proof', since: null, takeoverPending: false }, access: 'ask', sessionPolicy: 'room', defaultTarget: { kind: 'main', id: null }, routes: [], allowDirect: true, allowRooms: true,
    users: [], rooms: [], limits: { tokensPerMessage: 1, tokensPerDay: 1, messagesPerHour: 1, staleMinutes: 1 }, usage: null, pairing: null, capabilities: caps, inboundUrl: null, ...extra });
  const remote = {
    window: 'Proof', workspace: 'C:\\proof', activity: [], targets: [{ kind: 'team', id: 'dev', title: 'Dev' }],
    types: [{ id: 'telegram', name: 'Telegram', nameKo: null, builtIn: true, order: 10, commandPrefix: '/', help: null, helpKo: null, capabilities: caps, fields: [field('markup', 'select', { options: ['plain', 'markdown'], default: 'plain' })] }],
    connectors: [
      connector('c-lost', 'telegram', { values: { markup: 'rich' }, defaultTarget: { kind: 'agent', id: 'debugger' }, routes: [{ id: 'r-1', room: '-1', thread: null, label: null, target: { kind: 'agent', id: 'debugger' }, access: null }] }),
      connector('c-old', 'oldchat', { state: 'error', detail: 'Unknown messenger type.', values: { url: 'https://old.example' }, secrets: { token: true } }),
      connector('c-old-off', 'oldchat', { enabled: false, state: 'off' }),
    ],
  };
  const chosen = (page, name) => page.$eval(id(name), select => { const option = select.selectedOptions[0]; return [option.value, option.textContent, option.disabled]; });
  await test('messenger: a target or option that is not offered now is shown as saved and survives another change', { remote }, async page => {
    await click(page, 'tab-remote');
    await click(page, 'remote-open-c-lost');
    await click(page, 'remote-detail-tab-settings');
    await page.waitForSelector(id('remote-edit-target'));
    assert.deepEqual(await chosen(page, 'remote-edit-target'), ['agent:debugger', 'debugger · Unavailable', true]);
    assert.deepEqual(await chosen(page, 'remote-edit-field-markup'), ['rich', 'rich · Unavailable', true]);
    await page.type(id('remote-edit-name'), '2');
    await click(page, 'remote-edit-submit');
    const update = await page.evaluate(() => window.fixture.sent.find(c => c.action === 'update'));
    assert.deepEqual(Object.keys(update).sort(), ['action', 'id', 'name', 'requestId']);
    await click(page, 'remote-detail-tab-access');
    await page.waitForSelector(id('remote-route-0-target'));
    assert.deepEqual(await chosen(page, 'remote-route-0-target'), ['agent:debugger', 'debugger · Unavailable', true]);
  });
  await test('messenger: a connection of a type this POMP no longer has says so, can be turned off or deleted, and nothing else', { remote }, async page => {
    await click(page, 'tab-remote');
    await page.waitForSelector(id('remote-connector-c-old'));
    assert.equal(await page.$eval(id('remote-enable-c-old'), el => el.disabled), false, 'an enabled one can be turned off');
    assert.equal(await page.$eval(id('remote-enable-c-old-off'), el => el.disabled), true);
    await click(page, 'remote-open-c-old');
    await page.waitForSelector(id('remote-overview'));
    assert.deepEqual(await page.evaluate(() => ['remote-pair', 'remote-test', 'remote-delete'].map(name => document.querySelector(`[data-testid="${name}"]`).disabled)), [true, true, false]);
    await click(page, 'remote-detail-tab-settings');
    await page.waitForSelector(id('remote-type-unavailable'));
    assert.match(await page.$eval(id('remote-type-unavailable'), el => el.textContent), /oldchat.*Unavailable/);
    assert.deepEqual(await page.evaluate(() => window.fixture.sent.filter(c => !['refresh'].includes(c.action))), []);
  });

  assert.deepEqual(errors, []);
  assert.deepEqual(failures, []);
  console.log('PASS: provider, key, role model and messenger availability.');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
