// Real WebUI in Edge against the disposable development host. No workspace or engine required.
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const webui = path.join(root, 'src/Pomp.WebUI');
const screenshots = path.join(root, 'artifacts/screenshots');
const puppeteer = createRequire(path.join(root, '.agents/webui/tools/package.json'))('puppeteer-core');
const { createServer } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-task-history-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
let browser;
try {
  await server.listen(); await mkdir(screenshots, { recursive: true });
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run', '--disable-background-networking'] });
  const page = await browser.newPage(); const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  page.setDefaultTimeout(10000); page.setDefaultNavigationTimeout(30000);
  await page.setViewport({ width: 306, height: 780 });
  const id = key => `[data-testid="${key}"]`;
  const visible = key => page.waitForSelector(id(key), { visible: true });
  const gone = key => page.waitForSelector(id(key), { hidden: true });
  const click = async key => (await page.waitForSelector(`${id(key)}:enabled`, { visible: true })).click();
  const text = key => page.$eval(id(key), el => el.textContent);
  const shot = async name => {
    assert.ok(await page.$eval(id('agents-running-section'), el => el.scrollWidth <= el.clientWidth && [...el.querySelectorAll('input,button')].every(item => item.getBoundingClientRect().right <= innerWidth)));
    if (name === 'delete' || name === 'clear') {
      const tops = await page.$$eval(`${id('running-confirm')} button`, buttons => buttons.map(button => button.getBoundingClientRect().top));
      assert.equal(tops[0], tops[1], 'cancel and confirm stay together at narrow widths');
    }
    await page.screenshot({ path: path.join(screenshots, `task-history-${name}-narrow-ko.png`) });
  };
  const open = async (background = 'ok') => {
    await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=ko-KR&autosend=0&speed=3&background=${background}`);
    await page.waitForSelector(`${id('composer-input')}:enabled`, { visible: true, timeout: 30000 });
    await click('tab-agents'); await click('agents-tab-running'); await visible('running-row-job-mock-1');
  };
  const changes = () => page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'workspace/background' && m.payload.action !== 'refresh').map(m => m.payload));
  const scope = { root: 'C:\\repo\\Pomp', sessionId: 'mock-session', state: 'live' };
  const emit = (jobs, extra = {}) => page.evaluate(payload => window.pompMockHost.emit({ type: 'workspace/backgroundState', payload }), { ...scope, message: '', jobs, ...extra });
  const active = { id: 'implement', agent: 'implementer', description: '핵심 모듈 구현', status: 'running' };
  const finished = { id: 'design', agent: 'architect', description: '인터페이스 설계', status: 'completed' };
  const failed = { id: 'check', agent: 'tester', description: '통합 테스트 실행', status: 'failed' };
  const cancelled = { id: 'review', agent: 'reviewer', description: '코드 검토', status: 'cancelled' };
  await open();
  await emit([active, finished, failed, cancelled]); await visible('running-delete-design');
  assert.equal(await page.$(id('running-delete-implement')), null);
  assert.match(await text('running-clear'), /전체 삭제/);
  await shot('list');
  await click('running-delete-design'); await visible('running-confirm');
  assert.match(await text('running-confirm'), /인터페이스 설계/);
  await shot('delete'); await page.keyboard.press('Escape'); await gone('running-confirm');
  await page.waitForSelector(`${id('running-delete-design')}:focus`);
  await click('running-clear'); await click('running-cancel'); assert.deepEqual(await changes(), []);
  await click('running-delete-design'); await click('running-confirm-yes'); await gone('running-row-design');
  const [deletion] = await changes(); assert.ok(deletion.requestId);
  assert.deepEqual(deletion, { ...scope, action: 'delete', id: 'design', requestId: deletion.requestId });
  await click('agents-tab-roles'); await click('agents-tab-running'); await visible('running-row-check');
  assert.equal(await page.$(id('running-row-design')), null); assert.equal(await text('running-recent-count'), '2');

  // Only one row matches. Others extend beyond the first page, and an unrecognized live status must survive.
  const unknown = { ...active, id: 'unknown', status: 'transitioning', description: '상태 확인' };
  const more = Array.from({ length: 20 }, (_, i) => ({ ...cancelled, id: `extra-${i}`, status: i % 2 ? 'error' : 'stopped' }));
  await emit([active, unknown, failed, cancelled, ...more]); await visible('running-recent-pager');
  assert.equal(await page.$(id('running-delete-unknown')), null);
  await page.focus(id('running-search')); await page.keyboard.sendCharacter('통합 테스트'); await gone('running-row-review');
  assert.equal(await text('running-recent-count'), '1'); await click('running-clear');
  assert.match(await text('running-confirm'), /22건.*필터 밖 포함/); await shot('clear');
  await click('running-confirm-yes'); await visible('running-empty'); assert.match(await text('running-empty'), /일치하는/);
  const [, clear] = await changes(); assert.ok(clear.requestId && clear.requestId !== deletion.requestId);
  assert.deepEqual(clear, { ...scope, action: 'clear', requestId: clear.requestId });
  await click('agents-tab-roles'); await click('agents-tab-running'); await visible('running-row-implement');
  assert.equal(await text('running-recent-count'), '1'); await visible('running-row-unknown');
  assert.ok(await page.$eval(id('running-clear'), el => el.disabled));

  // A disconnect must invalidate even a clear confirmation. A cold archive may have no session ID.
  await emit([active, finished]); await click('running-clear'); await visible('running-confirm');
  await emit([active, finished], { state: 'archived', sessionId: '' }); await gone('running-confirm');
  await visible('running-delete-implement'); assert.equal((await changes()).length, 2);
  await click('running-clear'); assert.match(await text('running-confirm'), /보관 기록 2건/);
  await click('running-confirm-yes'); await visible('running-empty'); assert.equal(await text('running-empty'), '작업이 없어요.');
  const archived = (await changes()).at(-1); assert.equal(archived.state, 'archived'); assert.equal(archived.sessionId, '');
  await shot('empty');

  await open('error'); await emit([finished], { controlPending: true }); await visible('running-delete-design');
  assert.ok(await page.$eval(id('running-delete-design'), el => el.disabled));
  await emit([finished]); await click('running-delete-design'); await click('running-confirm-yes');
  await visible('running-control-message'); assert.match(await text('running-control-message'), /삭제하지 못했어요/);
  await page.waitForSelector(`${id('running-delete-design')}:enabled`); await visible('running-row-design');
  assert.deepEqual(errors, []);
  console.log('PASS: task history cancel, delete, filtered all-page clear, protected jobs, archive scope, empty state and refused deletion.');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
