// Verify POMP in the + partner picker, agent/team DestinationAvatar icons on chat tabs,
// closable POMP tab (when >1 tab), adjacent-tab close switching, inactive close scroll preservation,
// and non-deadlocking error reply recovery.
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
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-partner-tabs-'));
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
  await page.setViewport({ width: 520, height: 820 });
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  const id = name => `[data-testid="${name}"]`;
  const click = async selector => { const el = await page.waitForSelector(selector, { visible: true }); await el.click(); };

  await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=ko&autosend=0&wordCompletion=0`);
  await page.waitForSelector(`${id('composer-input')}:enabled`);
  const pomp = id('partner-tab-agent:pomp'), closePomp = id('partner-close-agent:pomp');
  const choosePomp = `${id('partner-popover')} [role="option"][title="POMP"]`;
  await page.waitForSelector(`${pomp}.active`);

  // 1. The starter is a single real agent session, with the same close and avatar rules as any other.
  assert.equal(await page.$(id('partner-tab-main')), null);
  assert.equal((await page.$$('.partner-tab')).length, 1);
  const initial = await page.$eval(pomp, el => el.dataset.sessionId);
  assert.ok(initial);
  assert.equal(await page.$(closePomp), null, 'single remaining tab must not have a close button');
  assert.ok(await page.$(`${pomp} .partner-tab-main > .agents-avatar`), 'POMP tab must render its DestinationAvatar');
  assert.equal(await page.$(`${pomp} .partner-tab-main > svg`), null, 'POMP tab must not render generic person icon');

  // 2. POMP appears exactly once in Agents with its avatar icon and Open hint.
  await click(id('partner-chip'));
  await page.waitForSelector(id('partner-popover'), { visible: true });
  const options = await page.$$eval(`${id('partner-popover')} [role="option"]`, els => els.map(el => ({
    label: el.querySelector('.picker-label')?.textContent?.trim(),
    hint: el.querySelector('.picker-hint')?.textContent?.trim() ?? '',
    hasAvatar: !!el.querySelector('.picker-icon .agents-avatar, .picker-icon .destination-avatar-stack'),
    current: el.dataset.current === 'true',
  })));
  assert.ok(!options.some(o => o.label === '기본 대화'));
  assert.deepEqual(options.filter(o => o.current).map(o => o.label), ['POMP']);
  assert.deepEqual(options.filter(o => o.label === 'POMP').map(o => o.hint), ['열림']);
  assert.ok(options.every(o => o.hasAvatar), `every + add option must show an avatar: ${JSON.stringify(options)}`);

  // Open an agent tab (architect) and a team tab (feature-dev) via the + popover.
  await click(`${id('partner-popover')} [role="option"][title="개인 설계자"]`);
  await page.waitForSelector(`${id('partner-tab-agent:architect')}.active`);
  assert.ok(await page.$(`${id('partner-tab-agent:architect')} .partner-tab-main > .agents-avatar`), 'agent tab must render agent avatar');
  assert.equal(await page.$(`${id('partner-tab-agent:architect')} .partner-tab-main > svg`), null, 'agent tab must not render generic person icon');
  assert.ok(await page.$(closePomp), 'POMP tab must show close button once multiple tabs exist');
  await click(id('partner-chip')); await click(choosePomp);
  await page.waitForSelector(`${pomp}.active`);
  assert.equal(await page.$eval(pomp, el => el.dataset.sessionId), initial, 'selecting an open agent reuses its existing session');
  assert.equal((await page.$$('.partner-tab')).length, 2);

  await click(id('partner-chip'));
  await page.waitForSelector(id('partner-popover'), { visible: true });
  await click(`${id('partner-popover')} [role="option"][title="기능 개발팀"]`);
  await page.waitForSelector(`${id('partner-tab-team:feature-dev')}.active`);
  assert.ok(await page.$(`${id('partner-tab-team:feature-dev')} .partner-tab-main > .destination-avatar-stack`), 'team tab must render overlapped member avatars');

  // 3. Closing active tab at index 2 (feature-dev) switches to left neighbor (architect), not jumping all the way to POMP.
  await click(id('partner-close-team:feature-dev'));
  await page.waitForSelector(id('partner-tab-team:feature-dev'), { hidden: true });
  await page.waitForSelector(`${id('partner-tab-agent:architect')}.active`);

  // 4. Closing inactive POMP tab leaves only architect (with no close button), and + -> POMP reopens POMP!
  await click(closePomp);
  await page.waitForSelector(pomp, { hidden: true });
  await page.waitForSelector(`${id('partner-tab-agent:architect')}.active`);
  assert.equal(await page.$(id('partner-close-agent:architect')), null, 'last remaining agent tab must not have a close button');
  const closed = await page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'conversation/tab' && m.payload.action === 'close').at(-1).payload);
  assert.equal(closed.sessionId, initial);
  assert.equal(closed.main, undefined);

  await click(id('partner-chip'));
  await page.waitForSelector(id('partner-popover'), { visible: true });
  const pompWhenClosed = await page.$eval(choosePomp, el => ({
    hint: el.querySelector('.picker-hint')?.textContent?.trim() ?? '',
    current: el.dataset.current === 'true',
  }));
  assert.equal(pompWhenClosed.hint, '', 'closed POMP must not show open hint');
  assert.equal(pompWhenClosed.current, false, 'closed POMP must not be current');
  await click(choosePomp);
  await page.waitForSelector(`${pomp}.active`);
  assert.ok(await page.$(closePomp), 'reopened POMP must be closable again while architect is open');
  const reopened = await page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'conversation/tab').at(-1).payload);
  assert.deepEqual(reopened.partner, { kind: 'agent', id: 'pomp' });

  // 5. Closing active POMP tab switches to architect cleanly.
  await click(closePomp);
  await page.waitForSelector(pomp, { hidden: true });
  await page.waitForSelector(`${id('partner-tab-agent:architect')}.active`);

  // Reopen POMP so we can test scroll preservation and error-reply non-deadlock.
  await click(id('partner-chip'));
  await page.waitForSelector(id('partner-popover'), { visible: true });
  await click(choosePomp);
  await page.waitForSelector(`${pomp}.active`);

  // 6. Inactive tab close must not yank horizontal scroll back to 0 when tabs still overflow.
  await page.setViewport({ width: 230, height: 820 });
  await click(id('partner-chip'));
  await click(`${id('partner-popover')} [role="option"][title="꼼꼼한 리뷰어"]`);
  await page.waitForSelector(`${id('partner-tab-agent:reviewer-strict')}.active`);
  await click(id('partner-chip'));
  await click(`${id('partner-popover')} [role="option"][title="기능 개발팀"]`);
  await page.waitForSelector(`${id('partner-tab-team:feature-dev')}.active`);
  await click(`${pomp} [role="tab"]`);
  await page.waitForSelector(`${pomp}.active`);
  const beforeScroll = await page.$eval('.partner-tabs', el => { el.scrollLeft = el.scrollWidth; return el.scrollLeft; });
  assert.ok(beforeScroll > 0, `expected overflow tab strip at 230px viewport, got scrollLeft=${beforeScroll}`);
  await click(id('partner-close-team:feature-dev'));
  await page.waitForSelector(id('partner-tab-team:feature-dev'), { hidden: true });
  const scrollState = await page.$eval('.partner-tabs', el => ({ left: el.scrollLeft, max: el.scrollWidth - el.clientWidth }));
  assert.ok(scrollState.max > 0, `expected remaining 3 tabs to still overflow: ${JSON.stringify(scrollState)}`);
  assert.ok(scrollState.left > 0, `closing inactive tab must not reset scrollLeft to 0 (before=${beforeScroll}, after=${JSON.stringify(scrollState)})`);

  // 7. Defense-in-depth: if host answers a switching close with a conversation/tabReply error instead of session/newResult,
  // pendingNewSession must clear instead of permanently deadlocking the UI.
  await page.setViewport({ width: 520, height: 820 });
  await click(`${id('partner-tab-agent:architect')} [role="tab"]`);
  await page.waitForSelector(`${id('partner-tab-agent:architect')}.active`);
  await page.evaluate(() => {
    const bridge = window.chrome.webview, deliver = bridge.postMessage.bind(bridge);
    bridge.postMessage = frame => {
      if (frame.type === 'conversation/tab' && frame.payload.action === 'close') {
        window.pompMockHost.emit({ type: 'conversation/tabReply', payload: { requestId: frame.payload.requestId, ok: false, error: '테스트 닫기 오류' } });
        return;
      }
      deliver(frame);
    };
  });
  await click(id('partner-close-agent:architect'));
  await page.waitForFunction(() => document.querySelector('.transcript .notice.error')?.textContent?.includes('테스트 닫기 오류'));
  assert.equal(await page.$eval(id('partner-chip'), el => el.disabled), false, 'UI must unlock after tabReply error instead of deadlocking');
  assert.equal(await page.$eval(id('partner-close-agent:architect'), el => el.disabled), false, 'close button must unlock after error');

  assert.deepEqual(errors, []);
  console.log('PASS partner-tabs-close-and-avatars');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
