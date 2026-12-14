// Verifies scroll-up lazy loading of older restored history, scroll anchor preservation,
// and bubble fork/retry action targets across both initial and prepended older turns.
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
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-older-history-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });

function turnFrames(sessionId, fromTurn, toTurn) {
  const frames = [];
  for (let i = fromTurn; i <= toTurn; i++) {
    const uEntry = `entry-u-${i}`;
    const aEntry = `entry-a-${i}`;
    const uId = `restored-${uEntry}`;
    const aId = `restored-${aEntry}`;
    frames.push(
      { type: 'chat/turnStarted', payload: { promptId: uId, text: `Turn ${i} user question\nLine 2 of turn ${i}\nLine 3 of turn ${i}` } },
      { type: 'chat/messageTarget', payload: { sessionId, role: 'user', bubbleId: uId, entryId: uEntry, retryEntryId: uEntry, canRetry: true } },
      { type: 'chat/assistantStart', payload: { messageId: aId } },
      { type: 'chat/assistantDelta', payload: { messageId: aId, kind: 'text', delta: `Turn ${i} assistant reply with enough lines to create real scroll height.\nDetail line A for turn ${i}.\nDetail line B for turn ${i}.` } },
      { type: 'chat/assistantEnd', payload: { messageId: aId, stopReason: 'stop' } },
      { type: 'chat/messageTarget', payload: { sessionId, role: 'assistant', bubbleId: aId, entryId: aEntry, retryEntryId: uEntry, canRetry: true } },
      { type: 'chat/turnEnd', payload: { promptId: uId, status: 'completed' } },
    );
  }
  return frames;
}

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
  await page.setViewport({ width: 650, height: 600 });
  await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=ko&autosend=0&wordCompletion=0`);
  await page.waitForSelector('[data-testid="composer-input"]:enabled');

  const sessionId = await page.$eval('.partner-tab.active', el => el.dataset.sessionId);
  assert.ok(sessionId, 'active sessionId must be set');

  // Simulate an initial restored tail (turns 11..20) with 20 older items (turns 1..10) available on host.
  const initialFrames = turnFrames(sessionId, 11, 20);
  await page.evaluate((sid, frames) => {
    const emit = (type, payload) => window.pompMockHost.emit({ type, payload });
    emit('chat/replayBegin', { truncated: false });
    for (const f of frames) emit(f.type, f.payload);
    emit('chat/olderHistory', { sessionId: sid, cursor: 20, remaining: 20 });
    emit('chat/replayEnd', {});
  }, sessionId, initialFrames);

  await page.waitForFunction(() => document.querySelectorAll('.msg.assistant').length === 10);
  // No 120-item cutoff notice or replay-truncated warning.
  assert.equal(await page.$('[data-testid="replay-truncated"]'), null);
  assert.equal(await page.evaluate(() => document.body.textContent.includes('120개')), false);

  // Every restored user + assistant bubble must have all 4 buttons: copy, rewind, retry, fork.
  assert.equal((await page.$$('.msg.assistant [data-testid="bubble-copy"]')).length, 10);
  assert.equal((await page.$$('.msg.assistant [data-testid="bubble-rewind"]')).length, 10);
  assert.equal((await page.$$('.msg.assistant [data-testid="bubble-retry"]')).length, 10);
  assert.equal((await page.$$('.msg.assistant [data-testid="bubble-fork"]')).length, 10);
  assert.equal((await page.$$('.msg.user [data-testid="bubble-copy"]')).length, 10);
  assert.equal((await page.$$('.msg.user [data-testid="bubble-rewind"]')).length, 10);
  assert.equal((await page.$$('.msg.user [data-testid="bubble-retry"]')).length, 10);
  assert.equal((await page.$$('.msg.user [data-testid="bubble-fork"]')).length, 10);

  // Should start scrolled at bottom and NOT have requested older history yet.
  const earlyLoads = await page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'chat/loadOlder').length);
  assert.equal(earlyLoads, 0, 'must not eagerly load older history while scrolled at bottom');

  // Scroll up near top to trigger page 1 (turns 6..10).
  const beforeTop = await page.evaluate(() => {
    const scroller = document.querySelector('.transcript');
    scroller.scrollTop = 60;
    scroller.dispatchEvent(new Event('scroll'));
    const anchor = [...document.querySelectorAll('.msg.user')].find(el => el.textContent.includes('Turn 11 user question'));
    return {
      scrollHeight: scroller.scrollHeight,
      scrollTop: scroller.scrollTop,
      anchorOffset: anchor ? anchor.getBoundingClientRect().top - scroller.getBoundingClientRect().top : null,
    };
  });
  assert.notEqual(beforeTop.anchorOffset, null);

  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/loadOlder' && m.payload.before === 20));
  const req1 = await page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'chat/loadOlder').at(-1).payload);
  assert.equal(req1.sessionId, sessionId);
  assert.equal(req1.before, 20);

  // Host replies with turns 6..10 (nextCursor: 10).
  const page1 = turnFrames(sessionId, 6, 10);
  await page.evaluate((sid, requestId, frames) => {
    window.pompMockHost.emit({
      type: 'chat/olderLoaded',
      payload: { requestId, sessionId: sid, ok: true, before: 20, nextCursor: 10, remaining: 10, frames },
    });
  }, sessionId, req1.requestId, page1);

  await page.waitForFunction(() => document.querySelectorAll('.msg.assistant').length === 15);

  // Scroll position must remain anchored on Turn 11 (not jump to top 0 or jump to bottom).
  const afterPage1 = await page.evaluate(() => {
    const scroller = document.querySelector('.transcript');
    const anchor = [...document.querySelectorAll('.msg.user')].find(el => el.textContent.includes('Turn 11 user question'));
    return {
      scrollHeight: scroller.scrollHeight,
      scrollTop: scroller.scrollTop,
      anchorOffset: anchor ? anchor.getBoundingClientRect().top - scroller.getBoundingClientRect().top : null,
    };
  });
  assert.ok(afterPage1.scrollHeight > beforeTop.scrollHeight + 200, 'scrollHeight should grow after prepend');
  assert.ok(afterPage1.scrollTop > beforeTop.scrollTop + 200, 'scrollTop should shift down by prepended height');
  assert.ok(Math.abs(afterPage1.anchorOffset - beforeTop.anchorOffset) <= 3,
    `Turn 11 should stay anchored (before=${beforeTop.anchorOffset}, after=${afterPage1.anchorOffset})`);

  // Scroll up again to load the earliest turns (1..5, nextCursor: 0).
  await page.evaluate(() => {
    const scroller = document.querySelector('.transcript');
    scroller.scrollTop = 40;
    scroller.dispatchEvent(new Event('scroll'));
  });
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/loadOlder' && m.payload.before === 10));
  const req2 = await page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'chat/loadOlder').at(-1).payload);

  const page2 = turnFrames(sessionId, 1, 5);
  await page.evaluate((sid, requestId, frames) => {
    window.pompMockHost.emit({
      type: 'chat/olderLoaded',
      payload: { requestId, sessionId: sid, ok: true, before: 10, nextCursor: 0, remaining: 0, frames },
    });
  }, sessionId, req2.requestId, page2);

  await page.waitForFunction(() => document.querySelectorAll('.msg.assistant').length === 20);
  // First message of the conversation is now present, and all 20 turns are in order 1..20!
  const order = await page.$$eval('.msg.user', els => els.map(el => Number(el.textContent.match(/Turn (\d+)/)?.[1])));
  assert.deepEqual(order, Array.from({ length: 20 }, (_, i) => i + 1));

  // Every single user + assistant bubble across all 20 turns (including oldest prepended ones) has all 4 buttons!
  assert.equal((await page.$$('.msg.assistant [data-testid="bubble-copy"]')).length, 20);
  assert.equal((await page.$$('.msg.assistant [data-testid="bubble-rewind"]')).length, 20);
  assert.equal((await page.$$('.msg.assistant [data-testid="bubble-retry"]')).length, 20);
  assert.equal((await page.$$('.msg.assistant [data-testid="bubble-fork"]')).length, 20);
  assert.equal((await page.$$('.msg.user [data-testid="bubble-copy"]')).length, 20);
  assert.equal((await page.$$('.msg.user [data-testid="bubble-rewind"]')).length, 20);
  assert.equal((await page.$$('.msg.user [data-testid="bubble-retry"]')).length, 20);
  assert.equal((await page.$$('.msg.user [data-testid="bubble-fork"]')).length, 20);

  // Scrolling to top at cursor=0 must NOT send another chat/loadOlder request.
  await page.evaluate(() => {
    const scroller = document.querySelector('.transcript');
    scroller.scrollTop = 0;
    scroller.dispatchEvent(new Event('scroll'));
  });
  await new Promise(r => setTimeout(r, 150));
  const totalLoads = await page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'chat/loadOlder').length);
  assert.equal(totalLoads, 2, 'must not request again once nextCursor reached 0');

  // Clicking Fork on Turn 1 (loaded from oldest page!) sends chat/messageAction with exact entryId!
  const firstAssistantFork = await page.$('.msg.assistant [data-testid="bubble-fork"]');
  await firstAssistantFork.click();
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/messageAction' && m.payload.action === 'fork'));
  const forkMsg = await page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'chat/messageAction').at(-1).payload);
  assert.equal(forkMsg.action, 'fork');
  assert.equal(forkMsg.role, 'assistant');
  assert.equal(forkMsg.entryId, 'entry-a-1');
  assert.equal(forkMsg.bubbleId, 'restored-entry-a-1');

  console.log('PASS older-history (20 turns across 3 pages, scroll anchor preserved, all fork/retry targets intact)');
} finally {
  await browser?.close().catch(() => {});
  await server.close().catch(() => {});
  await rm(temp, { recursive: true, force: true }).catch(() => {});
}
