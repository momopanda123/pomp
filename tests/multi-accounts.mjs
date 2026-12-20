// Edge + DEV mock check for multiple accounts and API keys per provider in the Accounts tab.
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const webui = path.join(root, 'src/Pomp.WebUI');
const puppeteer = createRequire(path.join(root, '.agents/webui/tools/package.json'))('puppeteer-core');
const { createServer } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-multi-acct-'));
const screenshotDir = process.env.POMP_SCREENSHOT_DIR;
if (screenshotDir) await mkdir(screenshotDir, { recursive: true });
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
let browser;

try {
  await server.listen();
  browser = await puppeteer.launch({
    executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
    headless: true,
    userDataDir: path.join(temp, 'edge'),
    args: ['--no-first-run'],
  });
  const page = await browser.newPage();
  await page.setViewport({ width: 480, height: 1000 });
  const errors = [];
  page.on('pageerror', (e) => errors.push(e.message));
  const id = (name) => `[data-testid="${name}"]`;
  const visible = (selector) => page.waitForSelector(selector, { visible: true });
  const click = async (name) => (await visible(id(name))).click();
  const frames = (type) => page.evaluate((t) => window.pompMockHost.sent.filter((f) => f.type === t).map((f) => f.payload), type);

  const url = `http://127.0.0.1:${server.httpServer.address().port}/?locale=ko&autosend=0&wordCompletion=0&speed=50`;
  await page.goto(url, { waitUntil: 'networkidle0' });
  await click('tab-accounts');
  await visible(id('account-openai-codex'));
  await visible(id('account-anthropic'));

  // 1. Add a second OpenAI subscription account while keeping the first.
  await click('login-openai-codex');
  await page.waitForFunction(() => document.querySelectorAll('[data-testid^="account-openai-codex-"]').length === 2);
  const codexCountBadge = await page.$eval(`${id('login-openai-codex')} ${id('provider-account-count')}`, (el) => el.textContent);
  assert.equal(codexCountBadge, '2', 'provider tile must show account count 2');
  const labels = await page.$$eval('[data-testid^="account-openai-codex-"] [data-testid="account-label"]', (els) => els.map((e) => e.textContent));
  assert.deepEqual(labels, ['dev.user@example.com', 'dev.user+2@openai-codex.example.com']);

  // 1b. Refresh button next to "Add key" re-probes local servers / models when connected.
  const beforeRefresh = (await frames('setup/command')).length;
  await click('key-refresh');
  assert.ok((await frames('setup/command')).slice(beforeRefresh).some(c => c.action === 'refreshModels'));
  await visible(`${id('key-refresh')}:enabled`);

  // 2. Add two OpenAI API keys with optional labels.
  await click('key-toggle');
  await click('key-provider-openai');
  await page.type(id('key-name'), '개인');
  await page.type(id('key-input'), 'sk-personal-11111111');
  await click('key-save');
  await visible(id('saved-key-openai'));

  await click('key-toggle');
  await click('key-provider-openai');
  await page.type(id('key-name'), '회사');
  await page.type(id('key-input'), 'sk-company-22222222');
  await click('key-save');
  await page.waitForFunction(() => document.querySelectorAll('[data-testid^="saved-key-openai-"]').length === 2);

  // Screenshot at normal and narrow width, including the API key section scrolled into view.
  if (screenshotDir) {
    await page.screenshot({ path: path.join(screenshotDir, 'multi-accounts-480.png'), fullPage: true });
    await page.$eval(id('setup-key'), (el) => el.scrollIntoView({ block: 'end' }));
    await page.evaluate(() => new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r))));
    await page.screenshot({ path: path.join(screenshotDir, 'multi-accounts-keys-480.png'), fullPage: true });
    await page.setViewport({ width: 260, height: 1000 });
    await page.$eval(id('setup-key'), (el) => el.scrollIntoView({ block: 'end' }));
    await page.evaluate(() => new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r))));
    const overflow = await page.evaluate(() => {
      const panel = document.querySelector('[data-testid="setup-panel"] .setup-body');
      return panel ? panel.scrollWidth - panel.clientWidth : 0;
    });
    assert.ok(overflow <= 1, `narrow viewport must not overflow horizontally (overflow=${overflow})`);
    await page.screenshot({ path: path.join(screenshotDir, 'multi-accounts-keys-260.png'), fullPage: true });
    await page.setViewport({ width: 480, height: 1000 });
  }

  // 3. Edit the label of the second key without re-entering its secret.
  const secondKeyEdit = await page.$$eval('[data-testid^="edit-key-openai-"]', (els) => els[1].dataset.testid);
  await click(secondKeyEdit);
  await page.$eval(id('key-name'), (el) => { el.value = ''; });
  await page.focus(id('key-name'));
  await page.keyboard.down('Control'); await page.keyboard.press('A'); await page.keyboard.up('Control');
  await page.keyboard.sendCharacter('업무용');
  await click('key-save');
  await page.waitForFunction(() => document.body.innerText.includes('업무용'));

  // 4. Switch active API key to the second key.
  const useBtn = await page.$eval('[data-testid^="use-key-openai-"]', (el) => el.dataset.testid);
  await click(useBtn);
  await page.waitForFunction(() => [...document.querySelectorAll('[data-testid^="key-status-openai-"]')].filter((e) => e.textContent === '사용 중').length === 1);
  const activateCmds = (await frames('setup/command')).filter((c) => c.action === 'activateKey');
  assert.equal(activateCmds.length, 1);

  // 5. Verify active badge on multi-account OAuth provider and narrow 380px stacking, then sign out only the first account.
  const firstLogout = await page.$$eval('[data-testid^="logout-openai-codex-"]', (els) => els[0].dataset.testid);
  const firstCredId = firstLogout.replace('logout-openai-codex-', '');
  await visible(id(`account-active-openai-codex-${firstCredId}`));
  await page.setViewport({ width: 380, height: 760 });
  const overflow380 = await page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth);
  assert.equal(overflow380, false, 'Accounts tab must not overflow horizontally at 380px width');
  await page.setViewport({ width: 420, height: 760 });
  await click(firstLogout);
  await visible(id(`logout-confirm-openai-codex-${firstCredId}`));
  assert.match(await page.$eval(id(`logout-confirm-openai-codex-${firstCredId}`), (e) => e.textContent), /이 계정만 로그아웃할까요/);
  await click(`logout-yes-openai-codex-${firstCredId}`);
  await visible(id('account-openai-codex'));
  assert.equal(await page.$eval(`${id('account-openai-codex')} [data-testid="account-label"]`, (e) => e.textContent), 'dev.user+2@openai-codex.example.com');
  const logoutCmd = (await frames('setup/command')).filter((c) => c.action === 'logout').at(-1);
  assert.equal(logoutCmd.provider, 'openai-codex');
  assert.equal(logoutCmd.credentialId, Number(firstCredId));

  // 6. Remove the active API key; the standby key must become active again (sole key -> "저장됨").
  const activeKeyRemove = await page.evaluate(() => {
    const rows = [...document.querySelectorAll('[data-testid^="saved-key-openai-"]')];
    const active = rows.find((r) => r.textContent.includes('사용 중'));
    return active?.querySelector('[data-testid^="remove-key-openai-"]')?.dataset.testid;
  });
  assert.ok(activeKeyRemove);
  await click(activeKeyRemove);
  await visible(id('saved-key-openai'));
  assert.match(await page.$eval(id('saved-key-openai'), (e) => e.textContent), /개인/);
  assert.match(await page.$eval(id('saved-key-openai'), (e) => e.textContent), /저장됨/);

  // Saving and applying are distinct. Even removing the last server must leave a visible retry path.
  const pendingServers = localServers => page.evaluate(localServers => window.pompMockHost.emit({ type: 'setup/state', payload: {
    login: { state: 'idle' }, providers: [], keys: [], apiKeyProviders: [], models: [], localServers, localServerSyncPending: true,
  } }), localServers);
  await pendingServers([{ id: 'local-box', name: 'Box', address: 'http://127.0.0.1:8000/v1', status: 'online' }]);
  await visible(id('local-status-local-box'));
  assert.equal(await page.$eval(id('local-status-local-box'), el => el.textContent), '반영 대기');
  assert.equal(await page.$(id('local-sync-pending')), null, 'do not repeat the row status in the header');
  assert.equal(await page.$(`${id('setup-key')} .setup-msg`), null, 'pending changes use a badge, not a message');
  if (screenshotDir) {
    await page.$eval(id('setup-key'), el => el.scrollIntoView({ block: 'center' }));
    await page.screenshot({ path: path.join(screenshotDir, 'pending-local-row.png') });
  }
  await pendingServers([]);
  await page.waitForSelector(id('saved-local-local-box'), { hidden: true });
  const pendingStatus = await visible(`${id('setup-key')} header ${id('local-sync-pending')}`);
  assert.equal(await pendingStatus.evaluate(el => el.textContent), '반영 대기');
  assert.equal(await page.$(`${id('setup-key')} .setup-msg`), null);
  if (screenshotDir) {
    await page.$eval(id('setup-key'), el => el.scrollIntoView({ block: 'center' }));
    await page.screenshot({ path: path.join(screenshotDir, 'pending-local-sync.png') });
  }
  await click('key-refresh');
  await page.waitForSelector(id('local-sync-pending'), { hidden: true });
  await visible(`${id('key-refresh')}:enabled`);
  assert.deepEqual(errors, [], `unexpected page errors: ${errors.join('; ')}`);
  console.log('PASS multi-accounts GUI: add/count/per-account logout OAuth accounts, add/label/edit/activate/remove multiple API keys, narrow 260px layout check.');
} finally {
  if (browser) await browser.close();
  await server.close();
  await rm(temp, { recursive: true, force: true });
}
