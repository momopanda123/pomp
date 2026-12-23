// Isolated WebUI DOM fixture. No desktop interaction, screenshots, workspace or engine.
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
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-problem-agent-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0, hmr: false } });
let browser;
try {
  await server.listen();
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run', '--disable-background-networking'] });
  const page = await browser.newPage(); const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  page.setDefaultTimeout(8000);
  await page.setViewport({ width: 306, height: 760 });
  const selector = key => `[data-testid="${key}"]`;
  const click = async key => {
    const target = await page.waitForSelector(`${selector(key)}:enabled`, { visible: true });
    await target.evaluate(button => button.click());
  };
  const commands = () => page.evaluate(() => window.pompMockHost.sent.filter(({ type, payload }) => type === 'chat/send' || type === 'chat/steer' || type === 'conversation/tab' ||
    type === 'workspace/problems' && payload.action === 'solve' || type === 'setup/command' && payload.action.startsWith('set') || type === 'agents/command' && payload.action === 'saveRole'));
  const open = async locale => {
    await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=${locale}&problems=1&accounts=anthropic,openai-codex&autosend=0&speed=3`);
    await page.waitForSelector(`${selector('composer-input')}:enabled`, { timeout: 30000 });
    await page.waitForSelector(`${selector('partner-tab-agent:pomp')}.active`);
    await page.evaluate(() => window.pompMockHost.emit({ type: 'composer/prefill', payload: { text: 'Unsent draft', send: false } }));
    await page.waitForFunction(() => document.querySelector('[data-testid="composer-input"]')?.value === 'Unsent draft');
    await click('tab-work'); await click('work-tab-codeReview');
    await click('problem-select-mock-error'); await click('problem-select-mock-agent');
    assert.equal(await page.$eval(selector('problems-solve'), el => el.textContent.trim()), locale === 'en' ? 'Agent' : '에이전트');
    await click('problems-solve');
    await page.waitForSelector(`${selector('problem-agent-choice-architect')} .agents-avatar`);
    assert.ok(await page.$(`${selector('problem-agent-choice-pomp')} .agents-avatar`), 'the current role is available as a separate agent conversation');
    assert.deepEqual(await commands(), [], 'opening the chooser must not send or change sessions');
  };
  await open('ko-KR');
  await click('problem-agent-choice-architect'); await click('problem-agent-cancel');
  assert.deepEqual(await commands(), [], 'cancel must leave the chat and its settings alone');
  await click('problems-solve'); await click('problem-agent-choice-architect');
  await click('problem-agent-model');
  const model = await page.waitForSelector(`${selector('problem-model-picker')} [title="anthropic/claude-haiku-4-5"]`);
  await model.evaluate(el => el.click());
  await click('problem-agent-thinking');
  assert.equal(await page.$(selector('problem-thinking-xhigh')), null, 'Haiku does not offer the source model’s xhigh effort');
  await click('problem-thinking-low');
  assert.deepEqual(await commands(), [], 'choosing the agent/model/level is not confirmation');
  assert.ok(await page.$eval(selector('problem-agent-picker'), el => el.scrollWidth <= el.clientWidth));
  await click('problem-agent-start');
  await page.waitForSelector(`${selector('partner-tab-agent:architect')}.active`);
  const target = await page.$eval('.partner-tab.active', el => el.dataset.sessionId);
  assert.ok(target && target !== 'mock-session');
  const [solve, activate, ...extra] = await commands();
  assert.equal(solve.type, 'workspace/problems'); assert.ok(solve.payload.requestId);
  assert.deepEqual(solve.payload, { requestId: solve.payload.requestId, action: 'solve', root: 'C:\\repo\\Pomp', sessionId: 'mock-session', agent: 'architect', provider: 'anthropic', modelId: 'claude-haiku-4-5', thinkingLevel: 'low',
    text: "다음 문제를 해결해 주세요.\n- [에이전트] REVIEW Null access after cancellation (src/Worker.cs:42)\n- [오류] CS0103 The name 'result' does not exist (src/Worker.cs:17)" });
  assert.equal(activate.type, 'conversation/tab'); assert.equal(activate.payload.action, 'activate'); assert.equal(activate.payload.sessionId, target);
  assert.deepEqual(extra, []);
  await page.waitForFunction(() => document.body.innerText.includes('CS0103'));
  await page.$eval(`${selector('partner-tab-agent:pomp')} .partner-tab-main`, button => button.click());
  await page.waitForFunction(() => document.querySelector('[data-testid="composer-input"]')?.value === 'Unsent draft');

  await open('en'); await click('problem-agent-choice-pomp');
  // Delay the host response, then fail the request. A response for an abandoned request cannot activate a tab.
  await page.evaluate(() => {
    const bridge = window.chrome.webview; const post = bridge.postMessage.bind(bridge);
    bridge.postMessage = message => {
      if (message.type === 'workspace/problems' && message.payload.action === 'solve') window.solveRequest = message.payload;
      else post(message);
    };
  });
  const reply = payload => page.evaluate(result => window.pompMockHost.emit({ type: 'workspace/problemsReply', payload: { requestId: window.solveRequest.requestId, ...result } }), payload);
  await click('problem-agent-start');
  assert.ok(await page.$eval(selector('problem-select-mock-error'), input => input.disabled), 'a pending request keeps its selection until the host replies');
  await reply({ ok: false, error: 'Model rejected' });
  await page.waitForFunction(() => document.body.innerText.includes('Model rejected'));
  assert.ok(await page.$eval(selector('problem-select-mock-error'), el => el.checked));
  await click('problem-agent-start'); await click('tab-chat'); await reply({ ok: true, sessionId: 'obsolete' });
  await click('tab-work'); await page.waitForSelector(`${selector('problems-solve')}:enabled`);
  assert.equal(await page.$(selector('problem-agent-picker')), null);
  assert.deepEqual(await commands(), [], 'failure and stale success must not switch, send a fallback, or mutate settings');
  assert.deepEqual(errors, []);
  console.log('PASS: problem agent chooser, isolated run, original draft, cancellation, rejection and stale reply.');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
