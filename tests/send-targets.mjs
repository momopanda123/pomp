// Real Edge/WebUI, disposable dev-host workspace. Create recipients through the same forms a user uses.
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const webui = path.join(root, 'src/Pomp.WebUI');
const require = createRequire(path.join(root, '.agents/webui/tools/package.json'));
const puppeteer = require('puppeteer-core');
const { createServer } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-recipients-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
let browser;
try {
  await server.listen();
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run'] });
  const page = await browser.newPage(); await page.setViewport({ width: 650, height: 900 });
  const id = name => `[data-testid="${name}"]`;
  const click = async name => { const el = await page.waitForSelector(id(name), { visible: true }); await el.click(); };
  const fill = async (selector, text) => { await page.focus(selector); await page.keyboard.down('Control'); await page.keyboard.press('A'); await page.keyboard.up('Control'); await page.keyboard.type(text); };
  const input = id('composer-input'), pop = id('send-target-popover');
  const option = title => `${pop} [role="option"][title="${title}"]`;
  const active = () => page.$eval('.partner-tab.active', el => el.dataset.sessionId);
  const errors = []; page.on('pageerror', e => errors.push(e.message));
  await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=en&autosend=0&wordCompletion=0`);
  await page.waitForSelector(`${input}:enabled`);
  await click('tab-agents'); await click('agents-tab-roles'); await click('role-message-architect');
  await page.waitForSelector(`${id('partner-tab-agent:architect')}.active`);
  await page.waitForSelector(`${input}:enabled`);
  const source = await active(); assert.ok(source);
  for (const width of [190, 360, 650]) {
    await page.setViewport({ width, height: 900 });
    await click('send-target-chip'); await page.waitForSelector(option('POMP'), { visible: true });
    const bounds = await page.$eval(pop, el => {
      const { left, right } = el.getBoundingClientRect();
      return { left, right, viewport: document.documentElement.clientWidth };
    });
    assert.ok(bounds.left >= 0 && bounds.right <= bounds.viewport, `recipient list clipped at ${width}px: ${JSON.stringify(bounds)}`);
    assert.equal(await page.$(option('routing-scribe')), null);
    await page.keyboard.press('Escape');
  }

  await click('tab-agents'); await click('new-role-btn');
  await fill('#role-title-input', 'Routing Scribe'); await fill('#role-name-input', 'routing-scribe');
  await fill('#role-desc-input', 'Checks delivery of code review notes.'); await click('role-save-btn');
  await page.waitForSelector(id('role-save-btn'), { hidden: true });
  await click('agents-tab-teams'); await click('new-team-btn');
  await fill('#team-title-input', 'Routing Pair'); await fill('#team-id-input', 'routing-pair');
  for (const member of ['routing-scribe', 'architect']) {
    await fill(id('team-member-search'), member); await click(`team-member-add-${member}`);
  }
  await click('team-save-btn'); await page.waitForSelector(id('team-save-btn'), { hidden: true });
  await click('tab-chat'); assert.equal(await active(), source);
  for (const [recipient, wireKey, expected] of [['routing-scribe', 'agent', 'routing-scribe'], ['routing-pair', 'team', 'routing-pair'], ['POMP', 'toMain', true]]) {
    await click('send-target-chip'); const el = await page.waitForSelector(option(recipient), { visible: true }); await el.click();
    await fill(input, `Delivery to ${recipient}`); await click('send');
    await page.waitForFunction(text => window.pompMockHost.sent.some(m => m.type === 'chat/send' && m.payload.text === text), {}, `Delivery to ${recipient}`);
    const frame = await page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'chat/send').at(-1).payload);
    assert.equal(frame[wireKey], expected); assert.equal(frame.sessionId, source); assert.equal(frame.main, undefined);
    assert.equal(await active(), source, 'relay must not switch the sender');
  }
  const mainResult = await page.waitForFunction(() => [...document.querySelectorAll('[data-testid="relay-result"]')].find(el => el.querySelector('.message-target-name')?.textContent === 'POMP'));
  await (await mainResult.asElement().$(id('relay-open-tab'))).click();
  await page.waitForSelector(`${id('partner-tab-main')}.active`);
  await click('partner-tab-team:routing-pair');
  await page.waitForSelector(`${id('partner-tab-team:routing-pair')}.active`);
  await page.waitForFunction(() => [...document.querySelectorAll('.msg.user')].some(el => el.textContent.includes('Delivery to routing-pair')));
  const teamSession = await active(); assert.notEqual(teamSession, source);
  await click('send-target-chip'); await (await page.waitForSelector(option('POMP'), { visible: true })).click();
  await fill(input, 'Team asks POMP'); await click('send');
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/send' && m.payload.text === 'Team asks POMP' && m.payload.toMain === true));
  assert.equal(await active(), teamSession);
  assert.deepEqual(errors, []);
  console.log('PASS: existing agent tab → create role and team → send separately to both and POMP → open canonical Default; team tab → send to POMP without switching.');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
