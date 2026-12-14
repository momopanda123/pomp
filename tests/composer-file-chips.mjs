// node tests/composer-file-chips.mjs — Edge renders the actual composer; VS host replies are fixtures.
// A file chosen with @, a file dropped on the input, and a copied message pasted back all show as chips in the input.
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const webui = path.join(root, 'src/Pomp.WebUI');
const require = createRequire(path.join(root, '.agents/webui/tools/package.json'));
const puppeteer = require('puppeteer-core');
const { createServer } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-file-chips-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
let browser;
try {
  await server.listen();
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run'] });
  const page = await browser.newPage();
  const input = '[data-testid="composer-input"]', chip = `${input} [data-testid="draft-file-chip"]`, errors = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.setViewport({ width: 505, height: 710 });
  await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=idle&autosend=0&wordCompletion=0`);
  await page.waitForSelector(`textarea${input}:enabled`);
  const cdp = await page.createCDPSession();
  await cdp.send('Browser.grantPermissions', { origin: new URL(page.url()).origin, permissions: ['clipboardReadWrite', 'clipboardSanitizedWrite'] });

  const sent = type => page.evaluate(type => window.pompMockHost.sent.filter(m => m.type === type).map(m => m.payload), type);
  const emit = (type, payload) => page.evaluate((type, payload) => window.pompMockHost.emit({ type, payload }), type, payload);
  const frames = () => page.evaluate(() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done))));
  const value = () => page.$eval(input, el => el.value);
  const chips = () => page.$$eval(chip, els => els.map(el => [el.title || el.getAttribute('aria-description'), el.querySelector('.editor-context-name').textContent]));
  const chipCount = n => page.waitForFunction((css, n) => document.querySelectorAll(css).length === n, {}, chip, n);
  const basket = () => page.evaluate(() => Number(document.querySelector('[data-testid="context-chip"] .context-count-value')?.textContent ?? 0));
  const file = relative => ({ path: relative, fullPath: `C:\\repo\\Pomp\\${relative.replaceAll('/', '\\')}` });
  const chord = async (...keys) => {
    for (const modifier of keys.slice(0, -1)) await page.keyboard.down(modifier);
    try { await page.keyboard.press(keys.at(-1)); }
    finally { for (const modifier of keys.slice(0, -1).reverse()) await page.keyboard.up(modifier); }
  };

  const face = (index, fraction = 0.35) => page.$$eval(chip, (els, index, fraction) => {
    const box = els[index].getBoundingClientRect();
    return { x: box.left + box.width * fraction, y: box.top + box.height / 2 };
  }, index, fraction);
  const dragFile = async (index, point, midway) => {
    const from = await face(index);
    await page.mouse.move(from.x, from.y); await page.mouse.down();
    try {
      await page.mouse.move(point.x, point.y, { steps: 8 });
      if (midway) await midway();
    } finally { await page.mouse.up(); }
    await frames();
  };
  const positions = () => page.$eval(input, el => [el.value, el.selectionStart, el.selectionEnd, el === document.activeElement]);

  // 1. A file chosen from the @ list is a chip, not "@path" text; the engine still gets the @ token.
  const program = file('src/Pomp.Sample/Program.cs');
  await page.type(input, 'look @Prog');
  await page.waitForSelector('.mention-option');
  await page.keyboard.press('Enter');
  await chipCount(1); await frames();
  assert.deepEqual(await chips(), [[program.fullPath, 'Program.cs']], 'the chosen file shows as a chip with its name');
  assert.deepEqual(await page.$eval(input, el => [el.value, el.selectionStart, el.selectionEnd, el === document.activeElement]), ['look \uFFFC ', 7, 7, true],
    'the @query is replaced by the chip and the caret follows it');
  assert.equal(await basket(), 1, 'the chosen file is in the basket');
  // The chip stands for the file: removing it takes the file out of the basket again.
  await page.keyboard.press('Backspace'); await page.keyboard.press('Backspace');
  await chipCount(0);
  assert.equal(await value(), 'look ');
  await page.waitForFunction(() => !Number(document.querySelector('[data-testid="context-chip"] .context-count-value')?.textContent ?? 0));
  await page.keyboard.type('@Prog');
  await page.waitForSelector('.mention-option');
  await page.keyboard.press('Enter');
  await chipCount(1); await frames();
  await page.keyboard.type('and');
  // A symbol names its line: the chip shows it and the token carries it.
  const worker = { ...file('src/Pomp.Sample/Worker.cs'), kind: 'symbol', symbol: 'Run', line: 12 };
  await page.keyboard.type(' @Run');
  const lookup = await (await page.waitForFunction(() => window.pompMockHost.sent.filter(m => m.type === 'workspace/findFiles').map(m => m.payload).find(p => p.query === 'Run'))).jsonValue();
  await new Promise(done => setTimeout(done, 200)); // the mock's own answer for "Run" came first
  await emit('workspace/files', { requestId: lookup.requestId, files: [worker], truncated: false });
  await page.waitForFunction(() => document.querySelector('.mention-option .mention-symbol')?.textContent === 'Run:12');
  await page.keyboard.press('Enter');
  await chipCount(2); await frames();
  assert.deepEqual(await chips(), [[program.fullPath, 'Program.cs'], [worker.fullPath, 'Worker.cs:12']]);
  assert.equal(await value(), 'look \uFFFC and \uFFFC ');
  await dragFile(1, await face(0, 0.1));
  assert.deepEqual(await positions(), ['look \uFFFC\uFFFC and  ', 6, 6, true], 'dragging a symbol to the left of a file moves just the symbol');
  assert.deepEqual(await chips(), [[worker.fullPath, 'Worker.cs:12'], [program.fullPath, 'Program.cs']]);
  await chord('Control', 'z'); await frames();
  assert.equal(await value(), 'look \uFFFC and \uFFFC ', 'one undo restores both chips and all spaces');
  await page.keyboard.press('ArrowRight');
  await page.keyboard.press('Enter');
  const [mentioned] = await (await page.waitForFunction(() => { const all = window.pompMockHost.sent.filter(m => m.type === 'chat/send'); return all.length ? all.map(m => m.payload) : null; })).jsonValue();
  assert.equal(mentioned.text.trimEnd(), 'look @src/Pomp.Sample/Program.cs and @src/Pomp.Sample/Worker.cs#L12', 'the message is sent with the @ tokens the engine reads');
  assert.equal(mentioned.attachments, undefined, 'a file that is only a chip is not listed as an attachment as well');

  // 2. Files dropped on the input become chips where they were dropped; the host is asked for them like for a paste.
  await page.reload();
  await page.waitForSelector(`textarea${input}:enabled`);
  await page.type(input, 'one two');
  const between = await page.$eval(input, el => {
    const style = getComputedStyle(el), box = el.getBoundingClientRect();
    const ctx = document.createElement('canvas').getContext('2d'); ctx.font = style.font;
    return { x: box.left + el.clientLeft + parseFloat(style.paddingLeft) + ctx.measureText('one').width, y: box.top + el.clientTop + parseFloat(style.paddingTop) + parseFloat(style.lineHeight) / 2 };
  });
  const drop = (point, uris) => page.evaluate((point, uris) => {
    const target = document.elementFromPoint(point.x, point.y);
    const data = new DataTransfer(); data.setData('text/uri-list', uris.join('\r\n'));
    const init = { dataTransfer: data, bubbles: true, cancelable: true, clientX: point.x, clientY: point.y };
    target.dispatchEvent(new DragEvent('dragover', init));
    target.dispatchEvent(new DragEvent('drop', init));
    return target.closest('[data-testid="composer-input"]') ? 'composer-input' : target.closest('[data-testid]')?.dataset.testid ?? target.tagName;
  }, point, uris);
  const a = file('docs/a.md'), b = file('docs/b.md'), c = file('자료/작업 메모.txt');
  const uri = f => 'file:///' + f.fullPath.replaceAll('\\', '/').split('/').map(encodeURIComponent).join('/').replace('C%3A', 'C:');
  assert.equal(await drop(between, [uri(a)]), 'composer-input');
  const first = (await sent('ui/dropFiles')).at(-1);
  assert.deepEqual(first.paths, [a.fullPath]);
  assert.ok(first.requestId && first.sessionId, 'a drop on the input asks for its files by request, not for the basket');
  await chipCount(1); // the reserved place, until the host answers
  await emit('ui/pasteFilesResult', { requestId: first.requestId, sessionId: first.sessionId, files: [a] });
  await page.waitForFunction((css, title) => {
    const el = document.querySelector(css);
    return (el?.title || el?.getAttribute('aria-description')) === title;
  }, {}, chip, a.fullPath);
  assert.equal(await value(), 'one\uFFFC two', 'the chip is where the file was dropped');
  assert.equal(await basket(), 1);
  // Now the input is the rich editor: a second drop at its end, two files at once.
  const end = await page.$eval(input, el => { const box = el.getBoundingClientRect(); return { x: box.right - 6, y: box.bottom - 6 }; });
  assert.equal(await drop(end, [uri(b), uri(c)]), 'composer-input');
  const second = (await sent('ui/dropFiles')).at(-1);
  assert.deepEqual(second.paths, [b.fullPath, c.fullPath]);
  await emit('ui/pasteFilesResult', { requestId: second.requestId, sessionId: second.sessionId, files: [b, c] });
  await chipCount(3);
  await page.waitForFunction((css, title) => {
    const el = [...document.querySelectorAll(css)].at(-1);
    return (el?.title || el?.getAttribute('aria-description')) === title;
  }, {}, chip, c.fullPath);
  assert.equal(await value(), 'one\uFFFC two\uFFFC\uFFFC');
  assert.deepEqual((await chips()).map(([title]) => title), [a.fullPath, b.fullPath, c.fullPath]);
  await dragFile(1, await face(2, 0.9));
  assert.deepEqual((await chips()).map(([title]) => title), [a.fullPath, c.fullPath, b.fullPath], 'adjacent chips from the same host result swap without a text change');
  assert.equal(await basket(), 3);
  assert.equal((await sent('ui/dropFiles')).length, 2, 'internal moves never request another attachment');
  await chord('Control', 'z'); await frames();
  assert.deepEqual((await chips()).map(([title]) => title), [a.fullPath, b.fullPath, c.fullPath]);
  await page.keyboard.press('ArrowRight');
  // No file comes back (a folder, a missing file): the reserved place goes away and the text is as it was.
  assert.equal(await drop(between, [uri(file('docs'))]), 'composer-input');
  const empty = (await sent('ui/dropFiles')).at(-1);
  await chipCount(4);
  await emit('ui/pasteFilesResult', { requestId: empty.requestId, sessionId: empty.sessionId, files: [] });
  await chipCount(3);
  assert.equal(await value(), 'one\uFFFC two\uFFFC\uFFFC');
  // Anywhere else on the page a drop still only fills the basket.
  const outside = await page.$eval('.transcript', el => { const box = el.getBoundingClientRect(); return { x: box.left + box.width / 2, y: box.top + 40 }; });
  await drop(outside, [uri(a)]);
  const basketOnly = (await sent('ui/dropFiles')).at(-1);
  assert.deepEqual([basketOnly.paths, basketOnly.requestId, basketOnly.sessionId], [[a.fullPath], undefined, undefined]);
  await chipCount(3);

  // 3. A message copied from the chat and pasted into the input comes back with its chips and its attached files.
  const attached = file('자료/따로.txt');
  await emit('composer/prefill', { sessionId: first.sessionId, files: [attached] });
  await page.waitForFunction(() => Number(document.querySelector('[data-testid="context-chip"] .context-count-value')?.textContent ?? 0) === 4);
  await page.click('[data-testid="send"]');
  await page.waitForSelector('.user-text-content [data-testid="inline-file-chip"]');
  const [original] = await sent('chat/send');
  assert.deepEqual(original.attachments, [{ path: attached.fullPath }]);
  await page.waitForFunction(css => document.querySelector(css)?.value === '', {}, `textarea${input}`);
  await page.click('.msg.user [data-testid="bubble-copy"]');
  await page.waitForFunction(() => navigator.clipboard.readText().then(text => text.startsWith('one')));
  assert.equal(await page.evaluate(() => navigator.clipboard.readText()), `one${a.fullPath} two${b.fullPath}${c.fullPath}`, 'the clipboard itself holds readable text');
  await page.focus(input);
  await chord('Control', 'v');
  await chipCount(3);
  assert.equal(await value(), 'one\uFFFC two\uFFFC\uFFFC', 'the pasted message has its chips, not their paths as text');
  assert.deepEqual((await chips()).map(([title]) => title), [a.fullPath, b.fullPath, c.fullPath]);
  await page.waitForFunction(() => Number(document.querySelector('[data-testid="context-chip"] .context-count-value')?.textContent ?? 0) === 4);
  await page.click('[data-testid="send"]');
  const again = await (await page.waitForFunction(() => { const all = window.pompMockHost.sent.filter(m => m.type === 'chat/send'); return all.length > 1 ? all[1].payload : null; })).jsonValue();
  assert.equal(again.text, original.text, 'the pasted copy is sent as the same message');
  assert.deepEqual(again.attachments, original.attachments, 'with the same attached files');
  // Other text on the clipboard is pasted as text, also when an older message was copied before.
  await page.waitForFunction(css => document.querySelector(css)?.value === '', {}, `textarea${input}`);
  await page.evaluate(() => navigator.clipboard.writeText('just text'));
  await page.focus(input);
  await chord('Control', 'v');
  await page.waitForFunction(css => document.querySelector(css)?.value === 'just text', {}, input);
  assert.equal(await basket(), 0);
  // 4. Mentioning a different role in a message addressed to a team must not redirect delivery.
  await page.reload();
  await page.waitForSelector(`textarea${input}:enabled`);
  await page.click('[data-testid="send-target-chip"]');
  await page.locator('[data-testid="send-target-popover"] [role="option"][title="feature-dev"]').click();
  await page.waitForSelector('[data-testid="send-target-chip"].highlighted');
  const target = () => page.$eval('[data-testid="send-target-chip"]', el => el.textContent);
  const recipient = await target();
  await page.type(input, 'Review with @tester');
  await page.waitForSelector('[data-testid="mention-target-agent-tester"][aria-selected="true"]');
  await page.keyboard.press('Enter');
  const tag = `${input} [data-testid="draft-mention-chip"]`;
  await page.waitForSelector(`${tag} .agents-avatar`); await frames();
  assert.equal(await target(), recipient);
  assert.equal(await basket(), 0);
  await page.keyboard.type('and @architect');
  await page.waitForSelector('[data-testid="mention-target-agent-architect"][aria-selected="true"]');
  await page.keyboard.press('Tab'); await frames();
  const labels = css => page.$$eval(css, els => els.map(el => el.querySelector('bdi').textContent));
  const names = await labels(tag);
  assert.equal(names.length, 2);
  assert.match(names[0], /^@.+/u); assert.notEqual(names[1], names[0]);
  await page.keyboard.type('today');
  await page.click('[data-testid="send"]');
  await page.waitForSelector('.msg.user [data-testid="inline-mention-chip"]');
  const [withTags] = await sent('chat/send');
  assert.deepEqual([withTags.team, withTags.agent, withTags.agentInstance, withTags.attachments], ['feature-dev', undefined, undefined, undefined]);
  assert.equal(withTags.text, 'Review with @[agent:tester] and @[agent:architect] today');
  assert.deepEqual(await labels('.msg.user [data-testid="inline-mention-chip"]'), names);
  assert.notEqual(await target(), recipient, 'the explicit recipient still resets after a successful send');
  await page.click('.msg.user [data-testid="bubble-copy"]');
  await page.waitForFunction(() => navigator.clipboard.readText().then(text => text === 'Review with @tester and @architect today'));
  await page.focus(input);
  await chord('Control', 'v');
  await page.waitForSelector(`${tag} .agents-avatar`);
  assert.deepEqual(await labels(tag), names, 'copying restores both roles but never the message recipient');
  assert.notEqual(await target(), recipient);
  // 5. Real pointer capture, two identical display names, Korean text and a code snapshot.
  await page.reload();
  await page.waitForSelector(`textarea${input}:enabled`);
  await page.focus(input);
  const korean = '시작부분\n한글본문';
  await cdp.send('Input.insertText', { text: korean });
  const code = { path: 'src/주문.cs', startLine: 5, endLine: 7, text: 'int before = 1;' };
  await emit('composer/prefill', { codeReference: code }); await frames();
  const prefix = await value();
  assert.equal(prefix, `${korean}⟦주문.cs:L5-L7⟧`);
  const paths = ['C:\\repo\\첫째\\파일.cpp', 'C:\\repo\\둘째\\파일.cpp'];
  await emit('composer/prefill', { inlinePaths: paths }); await chipCount(2); await frames();
  const middle = await page.$eval(input, el => {
    const range = document.createRange();
    range.setStart(el.firstChild, 2); range.collapse(true);
    const r = range.getBoundingClientRect();
    return { x: r.left, y: r.top + r.height / 2 };
  });
  await dragFile(1, outside);
  await dragFile(1, middle, () => page.keyboard.press('Escape'));
  assert.equal(await value(), `${prefix}\uFFFC\uFFFC`, 'dropping outside or pressing Escape leaves the draft intact');
  await dragFile(1, middle, async () => {
    const shots = path.join(root, 'artifacts/screenshots');
    await mkdir(shots, { recursive: true });
    await page.screenshot({ path: path.join(shots, 'composer-file-drag.png') });
  });
  const moved = `시작\uFFFC${prefix.slice(2)}\uFFFC`;
  assert.deepEqual(await positions(), [moved, 3, 3, true], 'a drop between syllables leaves the caret immediately after the moved chip');
  assert.deepEqual((await chips()).map(([title]) => title), [...paths].reverse());
  await chord('Control', 'z'); await frames();
  assert.equal(await value(), `${prefix}\uFFFC\uFFFC`);
  assert.deepEqual((await chips()).map(([title]) => title), paths);
  await chord('Control', 'y'); await frames();
  assert.equal(await value(), moved);
  await dragFile(0, await face(1, 0.9));
  assert.deepEqual(await positions(), [`${prefix}\uFFFC\uFFFC`, prefix.length + 2, prefix.length + 2, true], 'moving right accounts for the removed atom');
  await cdp.send('Input.insertText', { text: '확인' });
  await page.click('[data-testid="send"]');
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/send'));
  const [result] = await sent('chat/send');
  assert.deepEqual([...result.text.matchAll(/<pomp_file_reference>([^<]*)<\/pomp_file_reference>/gu)].map(m => JSON.parse(m[1]).fullPath), paths);
  assert.deepEqual(JSON.parse(result.text.match(/<pomp_code_reference>([^<]*)<\/pomp_code_reference>/u)[1]), code);
  assert.ok(result.text.startsWith(korean) && result.text.endsWith('확인'));
  assert.equal(result.attachments, undefined);
  assert.deepEqual(errors, []);
  console.log('PASS: file drag, cancellation, undo/redo, Korean text, references, role chips, basket, explicit team delivery, copied messages and plain text.');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
