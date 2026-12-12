// node tests/editor-session-routing.mjs — real Edge UI, with VS transport frames released in native host order.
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
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-editor-session-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
let browser;
try {
  await server.listen();
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run'] });
  for (const [duringSwitch, team] of [[false, false], [true, false], [false, true]]) {
    const page = await browser.newPage(), errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.setViewport({ width: 505, height: 710 });
    await page.evaluateOnNewDocument(isTeam => {
      const transport = new EventTarget(), sent = [], root = 'C:\\editor-routing';
      const partner = isTeam ? { kind: 'team', id: 'reviewers' } : { kind: 'main' };
      const emit = (type, payload) => transport.dispatchEvent(new MessageEvent('message', { data: { type, payload } }));
      const tabs = id => emit('conversation/tabsState', { root, sessionId: id, partner, main: isTeam ? 'Default' : 'Old', mainRunning: !isTeam, plans: [],
        tabs: [...(isTeam ? [{ sessionId: 'Old', partner, title: 'Old team discussion', isRunning: true }] : []), ...(id === 'New' ? [{ sessionId: 'New', partner, title: 'New chat' }] : [])] });
      const info = id => emit('session/info', { sessionId: id, workingDirectory: root, sessionName: id + ' chat', isStreaming: id === 'Old' });
      const ask = (sessionId, text) => emit('composer/prefill', { sessionId, text, send: true, includeEditorContext: true });
      transport.postMessage = frame => {
        sent.push(frame);
        if (frame.type === 'ui/ready') setTimeout(() => {
          emit('bridge/state', { state: 'running' }); tabs('Old'); info('Old');
          emit('chat/turnStarted', { promptId: 'old-turn', text: 'Original question in Old' });
        }, 0);
      };
      (window.chrome ??= {}).webview = transport;
      window.editorFixture = { sent, ask, info, insert(sessionId, path) {
        emit('composer/prefill', { sessionId, codeReference: { path, startLine: 1, endLine: 1, text: 'const count = 2;' } });
      }, selectNew() {
        const request = sent.findLast(m => m.type === 'session/new');
        emit('session/newResult', { requestId: request.payload.requestId, status: 'completed' }); tabs('New');
      } };
    }, team);
    await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/`);
    await page.waitForSelector('[data-testid="new-session"]:enabled');
    await page.waitForFunction(() => document.querySelector('.transcript-content')?.textContent.includes('Original question in Old'));
    await page.click('[data-testid="new-session"]');
    await page.waitForFunction(() => window.editorFixture.sent.some(m => m.type === 'session/new'));
    const question = duringSwitch ? 'Explain selected code during new session startup.' : 'Review selected code in the new chat.';
    const paint = () => page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    await page.evaluate(() => window.editorFixture.selectNew());
    if (duringSwitch) {
      await page.evaluate(text => window.editorFixture.ask('New', text), question); await paint();
      assert.equal(await page.evaluate(() => window.editorFixture.sent.some(m => m.type === 'chat/send' || m.type === 'conversation/tab')), false, 'must wait for the new session info');
    }
    await page.evaluate(() => window.editorFixture.info('New'));
    await page.waitForSelector('.partner-tab[data-session-id="New"] [aria-selected="true"]');
    const input = 'textarea[data-testid="composer-input"]';
    const ime = !duringSwitch && !team ? await page.createCDPSession() : undefined;
    if (ime) {
      await page.waitForSelector(`${input}:enabled`);
      await page.type(input, 'draft: ');
      await ime.send('Input.imeSetComposition', { text: 'ㅎ', selectionStart: 1, selectionEnd: 1 });
    }
    if (!duringSwitch) await page.evaluate(text => window.editorFixture.ask('New', text), question);
    await page.waitForFunction(() => window.editorFixture.sent.some(m => m.type === 'chat/send'), { timeout: 6000 });
    if (ime) {
      // The editor sent a separate request. The IME must still own the same preedit range, not just show the old text.
      await ime.send('Input.imeSetComposition', { text: '한', selectionStart: 1, selectionEnd: 1 });
      assert.deepEqual(await page.$eval(input, el => [el === document.activeElement, el.value]), [true, 'draft: 한']);
      await ime.send('Input.insertText', { text: '한' });
      const switchAway = async () => {
        const other = await browser.newPage(); await other.bringToFront();
        await page.waitForFunction(() => !document.hasFocus(), { polling: 20, timeout: 3000 });
        await page.bringToFront(); await page.waitForFunction(() => document.hasFocus());
        await other.close();
      };
      const transitions = () => page.evaluate(() => window.editorFixture.sent.filter(m => m.type === 'ui/composerIme').map(m => m.payload.action));
      await switchAway();
      assert.deepEqual((await transitions()).slice(-2), ['hangul', 'resume']);
      await ime.send('Input.imeSetComposition', { text: '글', selectionStart: 1, selectionEnd: 1 });
      await switchAway();
      assert.equal((await transitions()).filter(action => action === 'resume').length, 2, 'one IME restore per application return, even with preedit active');
      assert.deepEqual(await page.$eval(input, el => [el === document.activeElement, el.value]), [true, 'draft: 한글']);
      await ime.send('Input.insertText', { text: ' ' }); await page.keyboard.type('a');
      assert.equal((await transitions()).at(-1), 'latin');
      await switchAway(); await page.keyboard.type('b');
      assert.equal(await page.$eval(input, el => el.value), 'draft: 한글 ab');
      await page.keyboard.press('Tab'); await page.focus(input);
      assert.equal((await transitions()).at(-1), 'sample', 'ordinary field navigation must not restore a previous mode');
      await ime.detach();
    }
    // A late post from the old session must neither queue behind the new request nor reselect the old tab.
    await page.evaluate(() => {
      const host = window.editorFixture;
      host.ask('Old', 'late question for Old');
      host.insert('Old', 'Stale.cs'); host.insert('New', 'Current.cs');
    });
    await page.waitForFunction(() => document.querySelector('[data-testid="composer-input"]').value.includes('Current.cs'));
    const frames = await page.evaluate(() => window.editorFixture.sent);
    assert.deepEqual(frames.filter(m => m.type === 'chat/send').map(m => [m.payload.sessionId, m.payload.text, m.payload.includeEditorContext]), [['New', question, true]]);
    assert.notEqual(frames.find(m => m.type === 'chat/send').payload.main, true, 'do not bypass the selected team with a forced main-model send');
    assert.ok(!frames.some(m => m.type === 'conversation/tab'), 'an editor action must not request tab activation');
    assert.equal(await page.$eval('.partner-tab[data-session-id="New"] [role="tab"]', el => el.getAttribute('aria-selected')), 'true');
    assert.doesNotMatch(await page.$eval('[data-testid="composer-input"]', el => el.value), /late question|Stale\.cs/);
    // Only an explicit click may take us back. Inspect Old's cached conversation before supplying any host replay.
    await page.click('.partner-tab[data-session-id="Old"] [role="tab"]');
    await page.waitForFunction(() => document.querySelector('.transcript-content')?.textContent.includes('Original question in Old'));
    const previous = await page.$eval('.transcript-content', el => el.textContent);
    assert.ok(!previous.includes(question) && !previous.includes('late question'), 'the previous transcript was not edited');
    assert.deepEqual(errors, []); await page.close();
  }
  console.log('PASS: + then editor Ask/Review stays in the new general or team conversation; stale commands ignored and delayed session/info never routes to Old.');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
