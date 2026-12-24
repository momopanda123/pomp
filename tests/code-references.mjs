// node tests/code-references.mjs — Edge renders the actual composer; VS host replies are fixtures.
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
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-references-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
let browser;
try {
  await server.listen();
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run'] });
  const page = await browser.newPage();
  const input = '[data-testid="composer-input"]', errors = [];
  const chord = async (...keys) => {
    for (const modifier of keys.slice(0, -1)) await page.keyboard.down(modifier);
    try { await page.keyboard.press(keys.at(-1)); }
    finally { for (const modifier of keys.slice(0, -1).reverse()) await page.keyboard.up(modifier); }
  };
  page.on('pageerror', error => errors.push(error.message));
  await page.setViewport({ width: 505, height: 710 });
  await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=idle&autosend=0&wordCompletion=0&knowledge=empty`);
  await page.waitForSelector(`${input}:enabled`);
  const cdp = await page.createCDPSession();
  await cdp.send('Browser.grantPermissions', { origin: new URL(page.url()).origin, permissions: ['clipboardReadWrite', 'clipboardSanitizedWrite'] });
  const first = { path: 'src/주문.cs', startLine: 17, endLine: 18, text: 'if (x < 7)\r\n    First("</pomp_code_reference>");' };
  const second = { ...first, text: '// unsaved edit\r\nSecond();' };
  const removed = { ...first, text: 'MustNotReachTheModel();' };
  const paste = (ref, text, html = true) => page.$eval(input, (el, { text, encoded, html }) => {
    const data = new DataTransfer(); data.setData('text/plain', text);
    if (html) data.setData('text/html', `<span data-pomp-code-ref="${encoded}"></span>`);
    return el.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
  }, { text, encoded: Buffer.from(JSON.stringify(ref)).toString('base64'), html });
  const refsInDraft = n => page.waitForFunction(n => document.querySelectorAll('.composer-reference-highlight').length === n, {}, n);
  const sendFrames = () => page.evaluate(() => window.pompMockHost.sent.filter(m => m.type === 'chat/send'));
  const checkScope = async () => {
    await page.click('[data-testid="context-chip"]');
    await page.waitForSelector('[data-testid="context-popover"] [data-testid="request-file"]', { visible: true });
    assert.equal((await page.$$('[data-testid="request-file"]')).length, 1);
    await page.click('[data-testid="context-chip"]');
  };
  await page.type(input, 'before|after'); await page.keyboard.press('Home');
  for (let i = 0; i < 6; ++i) await page.keyboard.press('ArrowRight');
  await page.keyboard.down('Shift'); await page.keyboard.press('ArrowRight'); await page.keyboard.up('Shift');
  assert.equal(await paste(first, first.text, false), true, 'ordinary copied code keeps native paste');
  assert.equal(await paste(first, 'different visible code'), true, 'HTML metadata may not substitute hidden code');
  assert.equal(await paste(first, first.text.replaceAll('\r\n', '\n')), false);
  await refsInDraft(1);
  // Focus leaves the editor for a VS command. It must retain the saved selection, not append at the end.
  await page.focus('[data-testid="send-target-chip"]');
  await page.evaluate(ref => window.pompMockHost.emit({ type: 'composer/prefill', payload: { codeReference: ref } }), second);
  await refsInDraft(2);
  assert.equal(await page.$eval(input, el => el === document.activeElement && el.value.startsWith('before') && el.value.endsWith('after') && !el.value.includes('|') && !el.value.includes('Second();')), true);
  // Same label, different snapshot. Inserting then deleting the last one must not select a different snapshot by label.
  await page.keyboard.press('End'); assert.equal(await paste(removed, removed.text), false); await refsInDraft(3);
  const label = await page.$eval('.composer-reference-highlight', el => el.textContent);
  await page.keyboard.down('Shift'); for (let i = 0; i < label.length; ++i) await page.keyboard.press('ArrowLeft'); await page.keyboard.up('Shift');
  await page.keyboard.press('Backspace'); await refsInDraft(2);
  // A code-only draft still uses the native textarea. Identical labels must not alias the captured text.
  await chord('Control', 'a'); await chord('Control', 'c');
  const copiedLabels = `before${label}${label}after`;
  assert.equal(await page.evaluate(() => navigator.clipboard.readText()), copiedLabels);
  await page.keyboard.press('Backspace'); await refsInDraft(0);
  await chord('Control', 'v'); await refsInDraft(2);
  assert.equal((await sendFrames()).length, 0, 'neither command auto-sends');
  await page.click('[data-testid="send"]');
  await page.waitForSelector('.user-text-content .editor-context-chip');
  const [message] = await sendFrames();
  const snapshots = [...message.payload.text.matchAll(/<pomp_code_reference>([^<]*)<\/pomp_code_reference>/g)].map(m => JSON.parse(m[1]));
  assert.deepEqual(snapshots, [first, second]);
  assert.match(message.payload.text, /^before<pomp_code_reference>/); assert.match(message.payload.text, /<\/pomp_code_reference>after$/);
  assert.doesNotMatch(message.payload.text, /MustNotReachTheModel/);
  const body = '.user-text-content:has(.editor-context-chip)';
  assert.deepEqual(await page.$$eval(body + ' .editor-context-chip', els => els.map(el => el.title)), [first.path, second.path]);
  assert.doesNotMatch(await page.$eval(body, el => el.textContent), /Second\(|pomp_code_reference/);
  await page.click('.msg.user [data-testid="bubble-copy"]');
  await page.waitForFunction(() => navigator.clipboard.readText().then(text => text.includes('Second();')));
  const readable = await page.evaluate(() => navigator.clipboard.readText());
  await page.focus(input); await chord('Control', 'v'); await refsInDraft(2);
  assert.equal(await page.$eval(input, el => el.value), copiedLabels);
  await page.click('[data-testid="send"]');
  await page.waitForFunction(() => window.pompMockHost.sent.filter(m => m.type === 'chat/send').length === 2);
  assert.equal((await sendFrames())[1].payload.text, message.payload.text, 'message copy preserves exact CRLF and both captured sources');
  await page.evaluate(text => navigator.clipboard.writeText(text), readable);
  await page.focus(input); await chord('Control', 'v');
  assert.equal(await page.$eval(input, el => el.value), readable.replace(/\r\n?/gu, '\n'));
  await refsInDraft(0);
  // An independent editor question carries only its own references. It never consumes or alters the current draft.
  await page.reload(); await page.waitForSelector(`textarea${input}:enabled`);
  await page.type(input, 'stay here');
  const scope = { path: 'Order.cs', fullPath: 'C:\\repo\\Order.cs' };
  const related = { path: 'Tests.cs', fullPath: 'C:\\repo\\Tests.cs' };
  const question = { text: 'Review', send: true, readOnly: true, requestFiles: [scope], codeReferences: [first, second], files: [related] };
  await page.evaluate(payload => window.pompMockHost.emit({ type: 'composer/prefill', payload }), question);
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/send'));
  const [{ payload: independent }] = await sendFrames();
  assert.deepEqual([independent.requestFiles, independent.attachments, independent.readOnly], [[{ path: scope.fullPath }], [{ path: related.fullPath }], true]);
  assert.match(independent.text, /^Review<pomp_code_reference>/u);
  assert.deepEqual([...independent.text.matchAll(/<pomp_code_reference>([^<]*)<\/pomp_code_reference>/gu)].map(m => JSON.parse(m[1])), [first, second]);
  assert.equal(await page.$eval(input, el => el.value), 'stay here');
  await refsInDraft(0);
  // Two projects link the same source; selecting the intervening file must not group the snapshots or change the work scope.
  const sourceA = { ...first, projectPath: 'C:\\repo\\App.csproj' };
  const sourceB = { ...second, projectPath: 'C:\\repo\\Library.csproj' };
  const relatedFile = { ...related, projectPath: sourceB.projectPath };
  const mixed = { ...question, referenceOrder: 'cfc', codeReferences: [sourceA, sourceB], files: [relatedFile] };
  const prefill = payload => page.evaluate(payload => window.pompMockHost.emit({ type: 'composer/prefill', payload }), payload);
  const ordered = message => [...message.text.matchAll(/<pomp_(code|file)_reference>([^<]+)<\/pomp_\1_reference>/gu)].map(match => JSON.parse(match[2]));
  const verifyMixed = message => {
    const [a, file, b, ...extra] = ordered(message);
    assert.deepEqual([a, b, ...extra], [sourceA, sourceB]);
    assert.deepEqual([file.path, file.fullPath, file.projectPath], [related.path, related.fullPath, sourceB.projectPath]);
    assert.deepEqual(message.requestFiles, [{ path: scope.fullPath }]);
    assert.equal(message.attachments?.length ?? 0, 0);
    assert.equal(message.readOnly, true);
  };
  await prefill(mixed);
  await page.waitForFunction(() => window.pompMockHost.sent.filter(m => m.type === 'chat/send').length === 2);
  verifyMixed((await sendFrames())[1].payload);
  assert.equal(await page.$eval(input, el => el.value), 'stay here');
  await page.reload(); await page.waitForSelector(`textarea${input}:enabled`);
  for (const referenceOrder of ['cf', 'fxc', 'ccfF', 'ffc']) await prefill({ ...mixed, referenceOrder });
  await prefill({ ...mixed, send: false });
  await page.waitForSelector(`${input} [data-testid="draft-file-chip"]`);
  assert.equal((await sendFrames()).length, 0);
  assert.equal(await page.$eval(input, el => el.value), `Review${label}\uFFFC${label}`);
  assert.equal(await page.$eval('[data-testid="context-chip"] .context-count-value', el => Number(el.textContent)), 2);
  await page.click('[data-testid="send"]');
  await page.waitForSelector('.user-text-content [data-testid="inline-file-chip"]');
  const originalMixed = (await sendFrames())[0].payload;
  verifyMixed(originalMixed);
  assert.deepEqual(await page.$$eval(body + ' .editor-context-chip', els => els.map(el => el.dataset.testid)),
    ['editor-context-chip', 'inline-file-chip', 'editor-context-chip']);
  await page.click('.msg.user [data-testid="bubble-copy"]');
  await page.waitForFunction(() => navigator.clipboard.readText().then(text => text.includes('Review') && text.includes('Second();')));
  await page.focus(input); await chord('Control', 'v');
  await page.waitForSelector(`${input} [data-testid="draft-file-chip"]`);
  await page.click('[data-testid="send"]');
  await page.waitForFunction(() => window.pompMockHost.sent.filter(m => m.type === 'chat/send').length === 2);
  verifyMixed((await sendFrames())[1].payload);
  assert.equal((await sendFrames())[1].payload.text, originalMixed.text);
  await page.reload(); await page.waitForSelector(`textarea${input}:enabled`);
  await prefill({ ...mixed, text: '/goal refused' });
  await page.waitForSelector(`${input} [data-testid="draft-file-chip"]`);
  assert.equal(await page.$eval(input, el => el.value), `/goal refused${label}\uFFFC${label}`);
  assert.equal((await sendFrames()).length, 0);
  await page.click(`${input} [data-testid="draft-file-chip"] button`);
  await page.waitForFunction(() => !document.querySelector('[data-testid="draft-file-chip"]'));
  assert.equal(await page.$eval(input, el => el.value), `/goal refused${label}${label}`);
  assert.equal(await page.$eval('[data-testid="context-chip"] .context-count-value', el => Number(el.textContent)), 1);
  await checkScope();
  // The rich editor retains native undo after removing the last file. Inspect the
  // actual snapshots on retry, not the textarea overlay of the plain editor.
  await page.focus(input); await chord('Control', 'Home'); await page.keyboard.press('Delete');
  await page.click('[data-testid="send"]');
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/send'));
  const retried = (await sendFrames())[0].payload;
  assert.deepEqual(ordered(retried), [sourceA, sourceB]);
  assert.deepEqual(retried.requestFiles, [{ path: scope.fullPath }]);
  assert.equal(retried.readOnly, true);
  assert.equal(retried.attachments?.length ?? 0, 0);
  // Shift+Enter appends to a rich draft, even across an old selection containing a chip.
  await page.reload(); await page.waitForSelector(`textarea${input}:enabled`);
  await page.type(input, 'Keep @Prog');
  await page.waitForSelector('.mention-option'); await page.keyboard.press('Enter');
  await page.waitForSelector(`${input} [data-testid="draft-file-chip"]`);
  await page.keyboard.type('intact');
  const richText = 'Keep \uFFFC intact';
  await page.$eval(input, el => el.setSelectionRange(2, 9, 'backward'));
  await prefill({ ...mixed, text: 'Review\r\nthis', send: false });
  const appended = `${richText}\n\nReview\nthis${label}\uFFFC${label}`;
  await page.waitForFunction(css => document.querySelectorAll(`${css} [data-testid="draft-file-chip"]`).length === 2, {}, input);
  const selection = () => page.$eval(input, el => [el.value, el.selectionStart, el.selectionEnd]);
  assert.deepEqual(await selection(), [appended, appended.length, appended.length]);
  await page.$eval(input, el => el.setSelectionRange(3, 3));
  await prefill({ text: 'Ask', requestFiles: [scope], pickTarget: true, codeReference: first });
  await page.locator('[data-testid="send-target-popover"] [role="option"][title="tester"]').click();
  const confirmed = `${appended}\n\nAsk${label}`;
  await page.waitForFunction(css => document.querySelector(css).value.includes('Ask'), {}, input);
  assert.deepEqual(await selection(), [confirmed, confirmed.length, confirmed.length]);
  await page.focus(input); await page.$eval(input, el => el.setSelectionRange(1, 3));
  await prefill({ codeReference: second });
  await page.waitForFunction(css => document.querySelector(css).value.startsWith('K⟦'), {}, input);
  assert.equal((await selection())[0], `K${label}${confirmed.slice(3)}`);
  await page.click('[data-testid="send"]');
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/send'));
  const [confirmedSend] = await sendFrames();
  assert.deepEqual(ordered(confirmedSend.payload).map(ref => ref.text ?? ref.path),
    [second.text, 'src/Pomp.Sample/Program.cs', sourceA.text, related.path, sourceB.text, first.text]);
  assert.deepEqual([confirmedSend.payload.agent, confirmedSend.payload.readOnly], ['tester', undefined]);
  // A reference-only picker action waits for composition and inserts at the saved caret,
  // not the end of the draft. Two linked files must not collapse into one mention.
  await page.reload(); await page.waitForSelector(`textarea${input}:enabled`);
  await prefill({ requestFiles: [scope] });
  await checkScope();
  await page.type(input, 'LR'); await page.keyboard.press('ArrowLeft');
  await cdp.send('Input.imeSetComposition', { text: 'ㅎ', selectionStart: 1, selectionEnd: 1 });
  await prefill({ referenceOrder: 'fcf', files: [{ ...relatedFile, projectPath: sourceA.projectPath }, relatedFile],
    codeReferences: [sourceA], send: true, text: 'Must not send' });
  await cdp.send('Input.imeSetComposition', { text: '한', selectionStart: 1, selectionEnd: 1 });
  assert.equal(await page.$eval(input, el => el.value), 'L한R');
  await cdp.send('Input.insertText', { text: '한' });
  await page.waitForFunction(() => document.querySelectorAll('[data-testid="draft-file-chip"]').length === 2);
  assert.equal(await page.$eval(input, el => el.value), `L한\uFFFC${label}\uFFFCR`);
  assert.equal((await sendFrames()).length, 0);
  await page.click('[data-testid="send"]');
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/send'));
  const atCaret = (await sendFrames())[0].payload;
  assert.deepEqual(ordered(atCaret).map(ref => [ref.fullPath ?? ref.path, ref.projectPath]),
    [[related.fullPath, sourceA.projectPath], [first.path, sourceA.projectPath], [related.fullPath, sourceB.projectPath]]);
  assert.deepEqual(atCaret.requestFiles, [{ path: scope.fullPath }]);
  assert.equal(atCaret.attachments?.length ?? 0, 0);
  // A refused slash request returns to the empty draft once, including its singular codeReference.
  await page.reload(); await page.waitForSelector(`textarea${input}:enabled`);
  await page.evaluate(payload => window.pompMockHost.emit({ type: 'composer/prefill', payload }),
    { text: '/goal refused', send: true, requestFiles: [scope], codeReference: first, files: [related] });
  await refsInDraft(1);
  assert.equal(await page.$eval(input, el => el.value), `/goal refused${label}`);
  assert.equal((await sendFrames()).length, 0);
  await checkScope();
  assert.equal(await page.$eval('[data-testid="context-chip"] .context-count-value', el => Number(el.textContent)), 2);
  // An unscoped read-only instruction cannot run an engine command via a wrapper. Clearing the draft ends it.
  await page.reload(); await page.waitForSelector(`textarea${input}:enabled`);
  await page.evaluate(() => window.pompMockHost.emit({ type: 'composer/prefill', payload: { text: '/steer /context', readOnly: true } }));
  await page.waitForFunction(css => document.querySelector(css).value === '/steer /context', {}, input);
  await page.click('[data-testid="send"]');
  assert.equal(await page.$eval(input, el => el.value), '/steer /context');
  assert.equal(await page.evaluate(() => window.pompMockHost.sent.some(m => ['chat/send', 'chat/steer'].includes(m.type))), false);
  await page.focus(input); await chord('Control', 'a'); await page.keyboard.press('Backspace');
  await page.keyboard.type('New instruction'); await page.click('[data-testid="send"]');
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/send'));
  assert.equal((await sendFrames())[0].payload.readOnly, undefined);
  // Explorer references use the saved insertion point, not the currently open file or request scope.
  await page.reload();
  await page.waitForSelector(`textarea${input}:enabled`);
  await page.type(input, 'a|b'); await page.keyboard.press('Home'); await page.keyboard.press('ArrowRight');
  await page.keyboard.down('Shift'); await page.keyboard.press('ArrowRight'); await page.keyboard.up('Shift');
  await page.focus('[data-testid="send-target-chip"]');
  const paths = ['C:\\repo\\App.slnx', 'C:\\repo\\src\\App.csproj', 'C:\\repo\\한글 폴더'];
  await page.evaluate(inlinePaths => window.pompMockHost.emit({ type: 'composer/prefill', payload: { inlinePaths, send: true, text: 'not a request' } }), paths);
  await page.waitForFunction(() => document.querySelectorAll('[data-testid="draft-file-chip"]').length === 3);
  const pastePaths = plain => page.$eval('[data-testid="composer-input"]', (el, value) => {
    const data = new DataTransfer();
    data.setData('text/plain', value);
    data.setData('text/html', '<span data-pomp-paths="1">C:\\hidden</span>');
    return el.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
  }, plain);
  await pastePaths('not a path');
  assert.equal(await page.$eval(input, el => el.value.endsWith('not a pathb')), true, 'an invalid path is pasted as plain text at the caret');
  const copied = ['C:\\repo\\a.cpp', 'C:\\repo\\b.cpp'];
  assert.equal(await pastePaths(copied.join('\r\n')), false);
  await page.waitForFunction(() => document.querySelectorAll('[data-testid="draft-file-chip"]').length === 5);
  const count = () => page.$eval('[data-testid="context-chip"] .context-count-value', el => Number(el.textContent));
  assert.equal(await count(), 5, 'every path chip of the input is in the basket');
  const same = { path: 'a.cpp', fullPath: copied[0] };
  await page.evaluate(file => window.pompMockHost.emit({ type: 'composer/prefill', payload: { files: [file] } }), same);
  await page.click('[data-testid="context-chip"]');
  await page.waitForFunction(path => [...document.querySelectorAll('[data-testid="basket-file"] [data-attachment-menu]')].some(el => el.textContent === path), {}, same.path);
  assert.deepEqual(await page.$$eval('[data-testid="basket-file"] [data-attachment-menu]', els => els.map(el => el.textContent)), [...paths, same.path, copied[1]]);
  await (await page.$$('[data-testid="basket-file-remove"]'))[3].click();
  await page.waitForFunction(() => document.querySelector('[data-testid="context-chip"] .context-count-value').textContent === '4');
  assert.equal((await page.$$('[data-testid="draft-file-chip"]')).length, 4, 'removing a basket file removes its chip');
  await page.keyboard.press('Escape');
  assert.equal((await sendFrames()).length, 0);
  await page.click('[data-testid="send"]');
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/send'));
  const [{ payload: explorer }] = await sendFrames();
  assert.match(explorer.text, /^a<pomp_file_reference>.*<\/pomp_file_reference>not a path<pomp_file_reference>.*<\/pomp_file_reference>b$/u);
  assert.deepEqual([...explorer.text.matchAll(/<pomp_file_reference>([^<]*)<\/pomp_file_reference>/gu)].map(m => JSON.parse(m[1]).fullPath), [...paths, copied[1]]);
  assert.equal(explorer.requestFiles?.length ?? 0, 0);
  assert.equal(explorer.attachments?.length ?? 0, 0);
  // A fresh conversation uses the real system paste shortcut and Chromium IME, not synthetic input events.
  await page.setViewport({ width: 320, height: 710 });
  await page.reload();
  await page.waitForSelector(`textarea${input}:enabled`);
  const value = () => page.$eval(input, el => el.value);
  const selected = () => page.$eval(input, el => [el.value.slice(el.selectionStart, el.selectionEnd), el.selectionDirection]);
  const drag = async (from, to) => {
    await page.mouse.move(from.x, from.y); await page.mouse.down();
    await page.mouse.move(to.x, to.y, { steps: 8 }); await page.mouse.up();
  };
  // Select with the pointer, not setSelectionRange: exercise the actual hit target and the
  // native selection, including backward dragging, replacement, and both clipboard directions.
  await page.type(input, 'one two three');
  const [start, mid, end] = await page.$eval(input, el => {
    const style = getComputedStyle(el), box = el.getBoundingClientRect();
    const ctx = document.createElement('canvas').getContext('2d'); ctx.font = style.font;
    return [4, 5, 7].map(n => ({ x: box.left + el.clientLeft + parseFloat(style.paddingLeft) + ctx.measureText(el.value.slice(0, n)).width,
      y: box.top + el.clientTop + parseFloat(style.paddingTop) + parseFloat(style.lineHeight) / 2 }));
  });
  await drag(end, start); assert.deepEqual(await selected(), ['two', 'backward']);
  await page.mouse.click(mid.x, mid.y, { count: 2 }); assert.match((await selected())[0], /^two ?$/u); // Windows can include the trailing space.
  await page.keyboard.press('ArrowLeft'); await drag(end, start);
  await chord('Control', 'c'); assert.equal(await page.evaluate(() => navigator.clipboard.readText()), 'two');
  await chord('Control', 'x'); assert.equal(await value(), 'one  three');
  await chord('Control', 'z'); assert.equal(await value(), 'one two three');
  await chord('Control', 'y'); assert.equal(await value(), 'one  three');
  await chord('Control', 'v'); assert.equal(await value(), 'one two three');
  await chord('Control', 'a'); await page.keyboard.type('@.md');
  await page.waitForSelector('[data-testid="mention-popup"]');
  await chord('Shift', 'ArrowUp'); assert.deepEqual(await selected(), ['@.md', 'backward']);
  await page.keyboard.press('Backspace'); assert.equal(await value(), '');
  const pasteShortcut = async () => {
    await page.keyboard.down('Control'); await page.keyboard.press('v'); await page.keyboard.up('Control');
  };
  const copyPng = () => page.evaluate(async () => {
    const canvas = document.createElement('canvas');
    canvas.width = canvas.height = 1;
    const png = await new Promise(resolve => canvas.toBlob(resolve, 'image/png'));
    await navigator.clipboard.write([new ClipboardItem({ 'image/png': png })]);
  });
  const file = path => ({ path, fullPath: `C:\\repo\\Pomp\\${path.replaceAll('/', '\\')}` });
  const a = file('.pomp/local/clipboard/clipboard-ba63e817db07495a987167168ac34dfa.png');
  const b = file('자료/작업 메모.txt');
  const basket = file('자료/따로.txt');
  const chip = `${input} [data-testid="draft-file-chip"]`;
  const chipCount = n => page.waitForFunction((chip, n, paths) => {
    const els = [...document.querySelectorAll(chip)];
    return els.length === n && els.every(el => paths.includes(el.title || el.getAttribute('aria-description')));
  }, {}, chip, n, [a.fullPath, b.fullPath]);
  let pastes = 0;
  const pasteImage = async () => {
    await pasteShortcut();
    const request = await page.waitForFunction(n => window.pompMockHost.sent.filter(m => m.type === 'ui/pasteFiles')[n]?.payload, {}, pastes++);
    return request.jsonValue();
  };
  const reply = (request, attached) => page.evaluate((payload, file) => window.pompMockHost.emit({
    type: 'ui/pasteFilesResult', payload: { ...payload, files: [file] },
  }), request, attached);
  await page.type(input, 'before|after');
  await page.keyboard.press('Home');
  for (let i = 0; i < 'before'.length; i++) await page.keyboard.press('ArrowRight');
  await page.keyboard.down('Shift'); await page.keyboard.press('ArrowRight'); await page.keyboard.up('Shift');
  await copyPng();
  const firstRequest = await pasteImage();
  await page.waitForFunction(sel => document.querySelector(sel)?.isContentEditable && document.activeElement === document.querySelector(sel), {}, input);
  await chord('Control', 'z'); assert.equal(await value(), 'before|after', 'undo first file paste restores the selected text');
  await chord('Control', 'y');
  assert.deepEqual(await page.$eval(input, el => [el.value, el.selectionStart, el.selectionEnd]),
    ['before\uFFFCafter', 7, 7], 'redo places the insertion point after the restored paste');
  await page.keyboard.type('A');
  const secondRequest = await pasteImage();
  await page.keyboard.type('B');
  // Assembly order comes from paste positions, even with text typed and the host replying in reverse.
  await reply(secondRequest, b); await reply(firstRequest, a); await chipCount(2);
  assert.deepEqual(await page.$$eval(chip, els => els.map(el => {
    const path = el.title || el.getAttribute('aria-description');
    return { path, editable: el.isContentEditable, name: el.innerText.includes(path.split('\\').at(-1)), remove: !!el.querySelector('button') };
  })), [a, b].map(f => ({ path: f.fullPath, editable: false, name: true, remove: true })));
  assert.ok(await page.$eval(chip, el => [...el.querySelectorAll('*')].some(child =>
    child.textContent === (el.title || el.getAttribute('aria-description')).split('\\').at(-1) && getComputedStyle(child).textOverflow === 'ellipsis' && child.clientWidth > 0 && child.scrollWidth > child.clientWidth)),
  'the long PNG filename must actually overflow its ellipsis box in a narrow composer');
  await page.evaluate((sessionId, file) => window.pompMockHost.emit({ type: 'composer/prefill', payload: { sessionId, files: [file] } }), firstRequest.sessionId, basket);

  // Clicking the face once followed by typing must replace exactly that occurrence, not put the caret beside it.
  const duplicate = async () => { await reply(await pasteImage(), a); await chipCount(3); };
  const delayed = await pasteImage();
  await page.waitForFunction(css => document.querySelectorAll(css).length === 3, {}, chip);
  await chord('Control', 'z'); await chipCount(2); await reply(delayed, a);
  await chord('Control', 'y'); await chipCount(3);
  const last = (await page.$$(chip)).at(-1);
  const face = await last.$('svg:not(button svg)');
  await face.click();
  await page.keyboard.type('X'); await chipCount(2);
  await duplicate(); await page.keyboard.press('Backspace'); await chipCount(2);
  await duplicate(); await (await page.$$(`${chip} button`)).at(-1).click(); await chipCount(2);

  // Compose a Korean syllable beside the ordinary pasted text, then place an ASCII edit inside that run.
  await page.evaluate(() => navigator.clipboard.writeText('원문'));
  await pasteShortcut();
  await page.waitForFunction(sel => document.querySelector(sel).innerText.includes('원문'), {}, input);
  for (const text of ['ㅎ', '하', '한']) {
    await cdp.send('Input.imeSetComposition', { text, selectionStart: 1, selectionEnd: 1 });
  }
  await cdp.send('Input.insertText', { text: '한' });
  await page.keyboard.press('ArrowLeft'); await page.keyboard.type(':');
  const visibleSentence = (selector, pillSelector) => page.$eval(selector, (el, pillSelector) => {
    const copy = el.cloneNode(true);
    for (const pill of copy.querySelectorAll(pillSelector)) pill.replaceWith(`{${pill.title || pill.getAttribute('aria-description')}}`);
    return copy.textContent;
  }, pillSelector);
  const expectedFiles = `before{${a.fullPath}}A{${b.fullPath}}BX원문:한after`;
  assert.equal(await visibleSentence(input, '[data-testid="draft-file-chip"]'), expectedFiles);

  // With a block selected, one click must place a real insertion caret, not leave a chip
  // selected. Type at the hit position and verify that neither attachment gets replaced.
  const original = await value();
  const targets = await page.$eval(input, el => {
    const chips = [...el.querySelectorAll('[data-attachment-key]')];
    const text = el.firstChild, r = document.createRange(); r.setStart(text, 2); r.setEnd(text, 3);
    const char = r.getBoundingClientRect();
    return [{ x: char.left + char.width / 4, y: char.top + char.height / 2, at: 2 },
      ...chips.flatMap((chip, i) => {
        const box = chip.getBoundingClientRect(), remove = chip.querySelector('button').getBoundingClientRect();
        const start = el.value.indexOf('\uFFFC', i ? el.value.indexOf('\uFFFC') + 1 : 0);
        return [{ x: box.left + 3, y: box.top + box.height / 2, at: start },
          { x: remove.left - 2, y: box.top + box.height / 2, at: start + 1 }];
      })];
  });
  for (const { x, y, at } of targets) {
    await chord('Control', 'a'); assert.equal((await selected())[0], original);
    await page.mouse.click(x, y);
    assert.deepEqual(await page.$eval(input, el => [el === document.activeElement, el.selectionStart, el.selectionEnd]), [true, at, at]);
    await page.keyboard.type('!');
    assert.equal(await value(), original.slice(0, at) + '!' + original.slice(at));
    await page.keyboard.press('Backspace'); await chipCount(2);
  }
  await page.click('[data-testid="send"]');
  await page.waitForSelector('.user-text-content [data-testid="inline-file-chip"]');
  const [withFiles] = await sendFrames();
  const wire = f => `<pomp_file_reference>${JSON.stringify(f)}</pomp_file_reference>`;
  assert.equal(withFiles.payload.text, `before${wire(a)}A${wire(b)}BX원문:한after`);
  assert.deepEqual(withFiles.payload.attachments, [{ path: basket.fullPath }]);
  assert.equal(await visibleSentence('.user-text-content:has([data-testid="inline-file-chip"])', '[data-testid="inline-file-chip"]'), expectedFiles);
  assert.equal(await page.$eval(`textarea${input}`, el => el.value), '');

  // Force the file/reply race while Chromium still has a live preedit range. The paste event is
  // supplied here because a platform clipboard shortcut is allowed to commit the IME first.
  await page.reload();
  const plain = await page.waitForSelector(`textarea${input}:enabled`);
  await page.focus('[data-testid="send-target-chip"]');
  await page.evaluate(() => window.pompMockHost.emit({ type: 'permission/request', payload: {
    requestId: 'ime-focus', source: 'hostTool', kind: 'fileWrite', toolName: 'edit', title: 'Write file', message: 'Update Program.cs',
  } }));
  await page.waitForFunction(() => !!document.activeElement?.closest('.request-card'));
  await page.type(input, 'left|right');
  await plain.evaluate(el => el.setSelectionRange(4, 5));
  const preedit = text => cdp.send('Input.imeSetComposition', { text, selectionStart: 1, selectionEnd: 1 });
  await preedit('ㅎ');
  assert.equal(await plain.evaluate(el => {
    const clipboardData = new DataTransfer();
    clipboardData.items.add(new File(['image'], 'captured.png', { type: 'image/png' }));
    return el.dispatchEvent(new ClipboardEvent('paste', { clipboardData, bubbles: true, cancelable: true }));
  }), false);
  const request = await page.waitForFunction(() => window.pompMockHost.sent.find(m => m.type === 'ui/pasteFiles')?.payload);
  await page.evaluate((request, file) => {
    window.pompMockHost.emit({ type: 'ui/pasteFilesResult', payload: { ...request, files: [file] } });
    window.pompMockHost.emit({ type: 'permission/dismiss', payload: { requestId: 'ime-focus' } });
    window.pompMockHost.emit({ type: 'chat/turnStarted', payload: { promptId: 'background', text: 'Background transcript update' } });
    window.pompMockHost.emit({ type: 'chat/turnEnd', payload: { promptId: 'background', status: 'completed' } });
  }, await request.jsonValue(), a);
  await page.waitForFunction(() => [...document.querySelectorAll('.user-text-content')].some(el => el.textContent.includes('Background transcript update')));
  await page.evaluate(() => new Promise(requestAnimationFrame)); // The dismissed card's scheduled focus restoration has run.
  assert.deepEqual(await plain.evaluate(el => [el === document.activeElement, el.value, el.selectionStart, el.selectionEnd]),
    [true, 'leftㅎright', 5, 5]);
  await preedit('하'); await preedit('한'); await cdp.send('Input.insertText', { text: '한' });
  await chipCount(1);
  assert.equal(await visibleSentence(input, '[data-testid="draft-file-chip"]'), `left한{${a.fullPath}}right`);

  // The paste was held until the syllable committed. Undo only the paste, then redo the
  // resolved file identity rather than a stale loading placeholder.
  await chord('Control', 'z'); assert.equal(await value(), 'left한right');
  await chord('Control', 'y'); await chipCount(1);
  assert.equal(await visibleSentence(input, '[data-testid="draft-file-chip"]'), `left한{${a.fullPath}}right`);
  const [left, right] = await page.$eval(input, el => {
    const at = (node, offset) => {
      const r = document.createRange(); r.setStart(node, offset); r.collapse(true); const box = r.getBoundingClientRect();
      return { x: box.left, y: box.top + box.height / 2 };
    };
    return [at(el.firstChild, 4), at(el.lastChild, 2)];
  });
  await page.mouse.click(left.x, left.y); await page.keyboard.down('Shift');
  try { await page.click(`${chip} .editor-context-name`); } finally { await page.keyboard.up('Shift'); }
  assert.deepEqual(await selected(), ['한\uFFFC', 'forward']);
  await page.keyboard.press('ArrowRight');
  await drag(right, left); assert.deepEqual(await selected(), ['한\uFFFCri', 'backward']);
  const inside = await page.$eval(input, el => {
    const range = document.createRange(); range.setStart(el.lastChild, 1); range.setEnd(el.lastChild, 2);
    const box = range.getBoundingClientRect(); return { x: box.left + box.width / 4, y: box.top + box.height / 2 };
  });
  await page.mouse.click(inside.x, inside.y); await page.keyboard.type('!');
  assert.equal(await value(), 'left한\uFFFcr!ight');
  await page.keyboard.press('Backspace'); await drag(right, left);
  await chord('Control', 'x'); assert.equal(await value(), 'leftght');
  assert.equal(await page.evaluate(() => navigator.clipboard.readText()), `한${a.path}ri`);
  await chord('Control', 'z'); await chipCount(1);
  await chord('Control', 'y'); assert.equal(await value(), 'leftght');
  await chord('Control', 'z'); await chipCount(1);

  // Replacing the only selected chip makes the mirrored draft plain on the first update. The
  // actual contenteditable must remain the native composition owner through the following updates.
  const richInput = await page.$(input);
  await page.keyboard.press('ArrowRight'); // From a caret, a face click still selects that one chip for replacement.
  await page.click(`${chip} svg`);
  await preedit('ㄱ');
  assert.deepEqual(await richInput.evaluate(el => [el === document.activeElement, el.value, el.selectionStart, el.selectionEnd]),
    [true, 'left한ㄱright', 6, 6]);
  await preedit('그'); await preedit('글'); await cdp.send('Input.insertText', { text: '글' });
  assert.deepEqual(await richInput.evaluate(el => [el === document.activeElement, el.value, el.selectionStart, el.selectionEnd]),
    [true, 'left한글right', 6, 6]);
  await page.keyboard.type('!');
  await page.keyboard.press('Enter');
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/send' && m.payload.text === 'left한글!right'));
  assert.deepEqual(errors, []);
  console.log('PASS: code snapshots and ordered file pills; native paste, click selection, atomic deletion, Korean composition, basket and sent wire.');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
