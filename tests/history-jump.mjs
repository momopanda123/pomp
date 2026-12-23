// Real Transcript, React and layout. Drive the host's replay/page boundaries explicitly, without any live conversation.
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
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-history-jump-'));
const server = await createServer({
  root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 },
  plugins: [{ name: 'transcript-fixture', enforce: 'pre', load(id) {
    if (id.endsWith('/src/main.tsx')) return `
      import { StrictMode } from 'react';
      import { createRoot } from 'react-dom/client';
      import { flushSync } from 'react-dom';
      import { Transcript } from './components/Transcript';
      import './styles/base.css';
      import './styles/chat.css';
      const el = document.getElementById('root');
      el.style.display = 'flex';
      const root = createRoot(el);
      window.paint = props => flushSync(() => root.render(<StrictMode><Transcript {...props} /></StrictMode>));
    `;
  } }],
});
let browser;
try {
  await server.listen();
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
    headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run', '--disable-background-networking'] });
  const page = await browser.newPage();
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.setViewport({ width: 520, height: 400 });
  await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/`);
  await page.waitForFunction(() => window.paint, { timeout: 5000 });
  const result = await page.evaluate(async () => {
    const loads = [], consumed = [];
    const stamp = Date.UTC(2026, 10, 4);
    const turn = (key, text = key, timestamp = stamp + 60000) => ({ kind: 'user', key, clientMessageId: key, promptId: key, text, timestamp });
    const group = prefix => Array.from({ length: 10 }, (_, i) => turn(`${prefix}-${i}`));
    const tail = [...group('later'), turn('similar', 'Review this again', stamp), turn('repeat', 'Review this')];
    const older = (cursor, loading = false) => cursor ? { sessionId: 'chat', cursor, remaining: cursor, loading } : null;
    const props = { sessionId: 'chat', busy: false, replaying: true, replayRevision: 0, replayTruncated: false, items: tail, olderHistory: null,
      olderPrependSeq: 0, onLoadOlder: () => { loads.push(props.olderHistory.cursor); return true; }, onJumpConsumed: seq => consumed.push(seq) };
    const target = (seq, extra) => ({ sessionId: 'chat', seq, timestamp: stamp, text: 'Review this', ...extra });
    const render = patch => window.paint(Object.assign(props, patch));
    const hit = () => document.querySelector('.jump-highlight')?.dataset.findKey ?? null;
    const tick = () => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(() => done())));
    const prepend = (cursor, page) => {
      render({ olderHistory: older(props.olderHistory.cursor, true) });
      render({ items: [...page, ...props.items], olderHistory: older(cursor), olderPrependSeq: props.olderPrependSeq + Number(!!page.length) });
    };
    render({});
    render({ replaying: false, replayRevision: 1, olderHistory: older(23), jumpTarget: target(1, { promptId: 'wanted' }) });
    // Repaints before the request commits must not count as more pages. One reply advances the cursor with no visible rows.
    render({ items: [...tail] });
    const initial = [hit(), [...loads], [...consumed]];
    for (let cursor = 22; cursor > 0; cursor--) prepend(cursor, cursor === 21 ? [] : [turn(`restored-${cursor}`)]);
    prepend(undefined, [...group('before'), turn('wanted', 'Review this', stamp)]);
    await tick();
    const el = document.querySelector('.transcript');
    const centered = () => {
      const box = document.querySelector('.jump-highlight > *')?.getBoundingClientRect();
      return box && Math.abs(box.top + box.height / 2 - el.getBoundingClientRect().top - el.clientHeight / 2) < 2
        && el.scrollTop > 0 && el.scrollTop + el.clientHeight < el.scrollHeight;
    };
    const deep = [hit(), centered(), [...loads], [...consumed]];
    // Relayed requests have no prompt ID. The repeated text in the newer slice belongs to a different turn.
    render({ jumpTarget: target(2), items: tail, olderHistory: older(9) });
    const waiting = hit();
    prepend(undefined, [...group('older'), turn('exact', '<!-- pomp-team:test -->route<!-- /pomp-team -->\nReview this', stamp)]);
    await tick();
    const exact = [hit(), centered()];
    el.scrollTop += 100;
    await tick();
    render({ jumpTarget: target(3) });
    const again = [hit(), centered()];
    // A genuine scroll while a page is pending cancels navigation; the late reply must preserve the reading position.
    render({ jumpTarget: target(4, { promptId: 'late', text: 'Late turn', timestamp: undefined }), olderHistory: older(7) });
    render({ olderHistory: older(7, true) });
    el.dispatchEvent(new WheelEvent('wheel', { deltaY: 100, bubbles: true }));
    el.scrollTop += 100;
    await tick();
    const position = () => document.querySelector('[data-find-key="exact"] > *').getBoundingClientRect().top;
    const before = position();
    prepend(undefined, [turn('late', 'Late turn')]);
    await tick();
    const cancelled = [hit(), Math.abs(before - position()) < 2, [...consumed]];
    // A failed page reports the same cursor. No endless retry, no false match, but a new Open can retry it.
    render({ olderHistory: older(5), jumpTarget: target(5, { promptId: 'missing', text: 'Absent', timestamp: undefined }) });
    prepend(5, []);
    render({ items: [...props.items] });
    const failed = [[...loads.slice(23)], [...consumed]];
    render({ jumpTarget: target(6, { promptId: 'retried' }) });
    prepend(undefined, [...group('previous'), turn('retried')]);
    const retried = [hit(), loads.slice(23), [...consumed]];
    // Neither an unrelated timestamp nor a substring should stand in for an absent request.
    render({ jumpTarget: target(7, { text: 'Review' }) });
    const absent = hit();
    // A record with no timestamp cannot disambiguate two identical requests on separate pages.
    render({ olderHistory: older(3), items: tail, jumpTarget: target(8, { timestamp: undefined }) });
    prepend(undefined, [turn('another', 'Review this')]);
    const ambiguous = [hit(), loads.slice(27), consumed.slice(6)];
    // A failure and request can arrive in one React commit, with no intermediate loading paint.
    render({ olderHistory: older(2), jumpTarget: target(9, { promptId: 'missing' }) });
    render({ olderHistory: older(2) });
    const batchedFailure = [hit(), loads.slice(28), consumed.slice(8)];
    // Jump to latest supersedes the pending target as well as the old scroll anchor.
    render({ olderHistory: null, jumpTarget: target(10, { promptId: 'later-5' }) });
    render({ olderHistory: older(1), jumpTarget: target(11, { promptId: 'ancient' }) });
    render({ olderHistory: older(1, true) });
    document.querySelector('[data-testid="jump-latest"]').click();
    await tick();
    prepend(undefined, [turn('ancient')]);
    await tick();
    const latest = [hit(), el.scrollHeight - el.clientHeight - el.scrollTop < 2, consumed.slice(9)];
    // Restoring a saved session regenerates prompt IDs. A confirmed restored turn does not need the entire journal.
    const recent = [...group('start'), turn('restored-recent', 'Review this', stamp), ...group('end')];
    render({ items: recent, olderHistory: older(50), jumpTarget: target(12, { promptId: 'original-live' }) });
    const restored = [hit(), loads.at(-1), centered()];
    return { initial, deep, waiting, exact, again, cancelled, failed, retried, absent, ambiguous, batchedFailure, latest, restored };
  });
  assert.deepEqual(errors, []);
  assert.deepEqual(result, {
    initial: [null, [23], []], deep: ['wanted', true, Array.from({ length: 23 }, (_, i) => 23 - i), [1]],
    waiting: null, exact: ['exact', true], again: ['exact', true], cancelled: [null, true, [1, 2, 3, 4]],
    failed: [[9, 7, 5], [1, 2, 3, 4, 5]], retried: ['retried', [9, 7, 5, 5], [1, 2, 3, 4, 5, 6]],
    absent: null, ambiguous: [null, [3], [7, 8]], batchedFailure: [null, [2], [9]],
    latest: [null, true, [10, 11]],
    restored: ['restored-recent', 1, true],
  });
  console.log('PASS: History jumps across delayed and empty pages, repeated text, cancellation and failed loads.');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
