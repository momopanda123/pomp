// Verifies Transcript auto-scroll resilience across tool-progress collapse + streaming bursts,
// tab switches (display:none), real user wheel pause/resume, batched user+assistant send, and short-session olderHistory prepend.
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
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-autoscroll-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });

function turnFrames(fromTurn, toTurn) {
  const frames = [];
  for (let i = fromTurn; i <= toTurn; i++) {
    const uId = `u-${i}`, aId = `a-${i}`;
    frames.push(
      { type: 'chat/turnStarted', payload: { promptId: uId, text: `Question ${i}\nLine B\nLine C` } },
      { type: 'chat/assistantStart', payload: { messageId: aId } },
      { type: 'chat/assistantDelta', payload: { messageId: aId, kind: 'text', delta: `Answer ${i}\nParagraph line 1\nParagraph line 2\nParagraph line 3.` } },
      { type: 'chat/assistantEnd', payload: { messageId: aId, stopReason: 'stop' } },
      { type: 'chat/turnEnd', payload: { promptId: uId, status: 'completed' } },
    );
  }
  return frames;
}

const waitFrames = page => page.evaluate(() => new Promise(r => requestAnimationFrame(() => requestAnimationFrame(() => r()))));
const scrollInfo = page => page.evaluate(() => {
  const el = document.querySelector('.transcript');
  return {
    scrollTop: el.scrollTop,
    scrollHeight: el.scrollHeight,
    clientHeight: el.clientHeight,
    distance: el.scrollHeight - el.scrollTop - el.clientHeight,
    hasJump: !!document.querySelector('[data-testid="jump-latest"]'),
  };
});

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
  const errors = [];
  page.on('pageerror', err => errors.push(err.message));
  await page.setViewport({ width: 520, height: 640 });
  await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=ko&autosend=0&wordCompletion=0`, { waitUntil: 'load' });
  await page.waitForSelector('[data-testid="composer-input"]:enabled');

  const sessionId = await page.$eval('.partner-tab.active', el => el.dataset.sessionId);

  // Seed 8 turns so the transcript overflows the 640px viewport.
  await page.evaluate((frames) => {
    const emit = (type, payload) => window.pompMockHost.emit({ type, payload });
    emit('chat/replayBegin', { truncated: false });
    for (const f of frames) emit(f.type, f.payload);
    emit('chat/replayEnd', {});
  }, turnFrames(1, 8));
  await page.waitForFunction(() => document.querySelectorAll('.msg.assistant').length === 8);
  await waitFrames(page);
  let info = await scrollInfo(page);
  assert.ok(info.scrollHeight > info.clientHeight + 200, 'transcript must overflow viewport');
  assert.ok(info.distance < 4 && !info.hasJump, `starts at bottom: ${JSON.stringify(info)}`);

  // 1. Tool progress collapse + immediate streaming growth must never disable auto-scroll.
  await page.evaluate(() => {
    const emit = (type, payload) => window.pompMockHost.emit({ type, payload });
    emit('chat/turnStarted', { promptId: 'live-1', text: 'Run build and inspect logs' });
    emit('chat/toolStart', { toolCallId: 'tool-1', toolName: 'bash', args: { command: 'dotnet build' } });
    emit('chat/toolProgress', { toolCallId: 'tool-1', text: Array.from({ length: 12 }, (_, i) => `Compiling step ${i + 1}...`).join('\n') });
  });
  await waitFrames(page);
  info = await scrollInfo(page);
  assert.ok(info.distance < 4 && !info.hasJump, `pinned during tool progress: ${JSON.stringify(info)}`);

  assert.equal(await page.evaluate(() => [...document.querySelectorAll('.md-block p')].some(p => /Paragraph line 1<br>\s*Paragraph line 2/.test(p.innerHTML))), true,
    'an answer keeps one item per line');

  // Collapse tool-progress (toolEnd) and stream several chunks right away.
  await page.evaluate(() => {
    const emit = (type, payload) => window.pompMockHost.emit({ type, payload });
    emit('chat/toolEnd', { toolCallId: 'tool-1', state: 'done', resultText: 'Build succeeded', durationMs: 850 });
    emit('chat/assistantStart', { messageId: 'live-a-1' });
    emit('chat/assistantDelta', { messageId: 'live-a-1', kind: 'text', delta: 'First streaming block:\n' + 'Line A\n'.repeat(10) });
  });
  await waitFrames(page);
  await page.evaluate(() => {
    window.pompMockHost.emit({ type: 'chat/assistantDelta', payload: { messageId: 'live-a-1', kind: 'text', delta: 'Second streaming block:\n' + 'Line B\n'.repeat(12) } });
  });
  await waitFrames(page);
  info = await scrollInfo(page);
  assert.ok(info.distance < 4 && !info.hasJump, `stays pinned after tool-progress collapse + streaming: ${JSON.stringify(info)}`);

  // 2. Switching away to another tab (display:none) while streaming continues, then returning to Chat.
  await page.click('[data-testid="tab-accounts"]');
  await waitFrames(page);
  await page.evaluate(() => {
    for (let i = 0; i < 5; i++) {
      window.pompMockHost.emit({ type: 'chat/assistantDelta', payload: { messageId: 'live-a-1', kind: 'text', delta: `Background chunk ${i}\nDetail line 1\nDetail line 2\n` } });
    }
  });
  await waitFrames(page);
  await page.click('[data-testid="tab-chat"]');
  await waitFrames(page);
  info = await scrollInfo(page);
  assert.ok(info.distance < 4 && !info.hasJump, `stays pinned after tab switch while streaming: ${JSON.stringify(info)}`);

  // Further streaming after returning to Chat continues following.
  await page.evaluate(() => {
    window.pompMockHost.emit({ type: 'chat/assistantDelta', payload: { messageId: 'live-a-1', kind: 'text', delta: 'Post-tab-return streaming lines:\n' + 'Line C\n'.repeat(8) } });
  });
  await waitFrames(page);
  info = await scrollInfo(page);
  assert.ok(info.distance < 4 && !info.hasJump, `continues following after returning to Chat: ${JSON.stringify(info)}`);

  // 3. Real mouse wheel UP pauses auto-scroll; further streaming must NOT yank user back to bottom.
  const box = await page.$eval('.transcript', el => { const r = el.getBoundingClientRect(); return { x: r.left + r.width / 2, y: r.top + r.height / 2 }; });
  await page.mouse.move(box.x, box.y);
  await page.mouse.wheel({ deltaY: -320 });
  await waitFrames(page);
  const scrolledUp = await scrollInfo(page);
  assert.ok(scrolledUp.distance > 100 && scrolledUp.hasJump, `wheel up pauses auto-scroll: ${JSON.stringify(scrolledUp)}`);

  await page.evaluate(() => {
    window.pompMockHost.emit({ type: 'chat/assistantDelta', payload: { messageId: 'live-a-1', kind: 'text', delta: 'More text while user is reading above:\n' + 'Line D\n'.repeat(10) } });
  });
  await waitFrames(page);
  const afterStreamWhileUp = await scrollInfo(page);
  assert.ok(Math.abs(afterStreamWhileUp.scrollTop - scrolledUp.scrollTop) < 4, `reading position preserved while streaming: before=${scrolledUp.scrollTop} after=${afterStreamWhileUp.scrollTop}`);
  assert.ok(afterStreamWhileUp.hasJump, 'jump button remains visible while scrolled up');

  // Switching tabs and returning while scrolled up preserves reading position (does not reset to 0 or bottom).
  await page.click('[data-testid="tab-accounts"]');
  await waitFrames(page);
  await page.click('[data-testid="tab-chat"]');
  await waitFrames(page);
  const afterTabReturnWhileUp = await scrollInfo(page);
  assert.ok(Math.abs(afterTabReturnWhileUp.scrollTop - scrolledUp.scrollTop) < 4, `reading position preserved across tab switch: expected=${scrolledUp.scrollTop} actual=${afterTabReturnWhileUp.scrollTop}`);

  // 4. Scrolling back down to bottom via wheel resumes auto-scroll.
  await page.mouse.move(box.x, box.y);
  await page.mouse.wheel({ deltaY: 2000 });
  await waitFrames(page);
  info = await scrollInfo(page);
  assert.ok(info.distance < 4 && !info.hasJump, `wheel down back to bottom resumes follow: ${JSON.stringify(info)}`);

  await page.evaluate(() => {
    window.pompMockHost.emit({ type: 'chat/assistantDelta', payload: { messageId: 'live-a-1', kind: 'text', delta: 'Resumed streaming:\n' + 'Line E\n'.repeat(8) } });
    window.pompMockHost.emit({ type: 'chat/assistantEnd', payload: { messageId: 'live-a-1', stopReason: 'stop' } });
    window.pompMockHost.emit({ type: 'chat/turnEnd', payload: { promptId: 'live-1', status: 'completed' } });
  });
  await waitFrames(page);
  info = await scrollInfo(page);
  assert.ok(info.distance < 4 && !info.hasJump, `auto-scroll stays active after wheel-down resume: ${JSON.stringify(info)}`);

  // 5. Batched new user message + assistantStart while scrolled up still jumps to bottom and follows.
  await page.mouse.wheel({ deltaY: -400 });
  await waitFrames(page);
  assert.ok((await scrollInfo(page)).hasJump, 'scrolled up before batched send');
  await page.evaluate(() => {
    const emit = (type, payload) => window.pompMockHost.emit({ type, payload });
    emit('chat/turnStarted', { promptId: 'live-2', text: 'Next question sent while scrolled up' });
    emit('chat/assistantStart', { messageId: 'live-a-2' });
    emit('chat/assistantDelta', { messageId: 'live-a-2', kind: 'text', delta: 'Immediate reply\n'.repeat(6) });
  });
  await waitFrames(page);
  info = await scrollInfo(page);
  assert.ok(info.distance < 4 && !info.hasJump, `batched turnStarted+assistantStart jumps to bottom: ${JSON.stringify(info)}`);

  // 6. Short restored session auto-prepending olderHistory keeps bottom-follow active.
  await page.evaluate((sid, frames) => {
    const emit = (type, payload) => window.pompMockHost.emit({ type, payload });
    emit('chat/replayBegin', { truncated: false });
    for (const f of frames) emit(f.type, f.payload);
    emit('chat/olderHistory', { sessionId: sid, cursor: 10, remaining: 10 });
    emit('chat/replayEnd', {});
  }, sessionId, turnFrames(10, 10));
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/loadOlder' && m.payload.before === 10));
  const loadReq = await page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'chat/loadOlder').at(-1).payload);
  await page.evaluate((sid, requestId, frames) => {
    window.pompMockHost.emit({
      type: 'chat/olderLoaded',
      payload: { requestId, sessionId: sid, ok: true, before: 10, nextCursor: 0, remaining: 0, frames },
    });
  }, sessionId, loadReq.requestId, turnFrames(1, 9));
  await page.waitForFunction(() => document.querySelectorAll('.msg.assistant').length === 10);
  await waitFrames(page);
  info = await scrollInfo(page);
  assert.ok(info.distance < 4 && !info.hasJump, `short restored session stays pinned after auto olderHistory prepend: ${JSON.stringify(info)}`);

  await page.evaluate(() => {
    const emit = (type, payload) => window.pompMockHost.emit({ type, payload });
    emit('chat/turnStarted', { promptId: 'after-prepend', text: 'Follow-up after prepend' });
    emit('chat/assistantStart', { messageId: 'after-prepend-a' });
    emit('chat/assistantDelta', { messageId: 'after-prepend-a', kind: 'text', delta: 'Streaming after prepend\n'.repeat(10) });
  });
  await waitFrames(page);
  info = await scrollInfo(page);
  assert.ok(info.distance < 4 && !info.hasJump, `auto-scroll still follows after auto olderHistory prepend: ${JSON.stringify(info)}`);

  assert.deepEqual(errors, []);
  console.log('PASS: Transcript auto-scroll (tool-progress collapse, tab switch, wheel pause/resume, reading position restore, batched send, short-session olderHistory prepend).');
} finally {
  await browser?.close().catch(() => {});
  await server.close().catch(() => {});
  await rm(temp, { recursive: true, force: true }).catch(() => {});
}
