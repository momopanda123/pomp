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
const shots = path.join(root, 'artifacts/screenshots');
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
  await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=idle&autosend=0&wordCompletion=0&knowledge=empty`);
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

  // 1. A chosen file or symbol and a literal @path can have exactly the same readable spelling.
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
  const workerChip = [`${worker.fullPath}:12 · Run`, 'Worker.cs:12'];
  await page.keyboard.type(' @Run');
  const lookup = await (await page.waitForFunction(() => window.pompMockHost.sent.filter(m => m.type === 'workspace/findFiles').map(m => m.payload).find(p => p.query === 'Run'))).jsonValue();
  await new Promise(done => setTimeout(done, 200)); // the mock's own answer for "Run" came first
  await emit('workspace/files', { requestId: lookup.requestId, files: [worker], truncated: false });
  await page.waitForFunction(() => document.querySelector('.mention-option .mention-symbol')?.textContent === 'Run:12');
  await page.keyboard.press('Enter');
  await chipCount(2); await frames();
  assert.deepEqual(await chips(), [[program.fullPath, 'Program.cs'], workerChip]);
  assert.equal(await value(), 'look \uFFFC and \uFFFC ');
  await dragFile(1, await face(0, 0.1));
  assert.deepEqual(await positions(), ['look \uFFFC\uFFFC and  ', 6, 6, true], 'dragging a symbol to the left of a file moves just the symbol');
  assert.deepEqual(await chips(), [workerChip, [program.fullPath, 'Program.cs']]);
  await chord('Control', 'z'); await frames();
  assert.equal(await value(), 'look \uFFFC and \uFFFC ', 'one undo restores both chips and all spaces');
  await chord('Control', 'End');
  const token = `@${worker.path}#L12`;
  const literal = `literal ${token} and name@example.org`;
  await cdp.send('Input.insertText', { text: literal });
  await page.keyboard.press('Enter');
  const [mentioned] = await (await page.waitForFunction(() => { const all = window.pompMockHost.sent.filter(m => m.type === 'chat/send'); return all.length ? all.map(m => m.payload) : null; })).jsonValue();
  const record = /<pomp_file_reference>([^<]*)<\/pomp_file_reference>/gu;
  assert.deepEqual([...mentioned.text.matchAll(record)].map(m => JSON.parse(m[1])), [
    { ...program, mention: `@${program.path}` }, { ...file(worker.path), mention: token, line: 12, symbol: worker.symbol },
  ], 'only the selected @ references carry identity on the wire');
  const readable = `look @${program.path} and ${token} ${literal}`;
  assert.equal(mentioned.text.replace(record, (_, json) => JSON.parse(json).mention), readable);
  assert.equal(mentioned.attachments, undefined, 'a file that is only a chip is not listed as an attachment as well');
  const sentChip = '.msg.user [data-testid="inline-file-chip"] .editor-context-name';
  await page.waitForSelector(sentChip);
  assert.deepEqual(await page.$$eval(sentChip, els => els.map(el => el.textContent)), ['Program.cs', 'Worker.cs:12']);
  // The scripted reply soon asks for permission, and an open request locks Send. End it so a slow PC cannot reach that first.
  await page.click('[data-testid="stop"]'); await page.waitForSelector('[data-testid="stop"]', { hidden: true });
  await page.focus(input); await page.keyboard.press('ArrowUp'); await chipCount(2);
  assert.equal(await value(), `look \uFFFC and \uFFFC ${literal}`);
  assert.deepEqual(await chips(), [[program.fullPath, 'Program.cs'], workerChip]);
  assert.equal(await basket(), 2);
  await page.keyboard.press('ArrowDown'); await chipCount(0);
  assert.equal(await basket(), 0, 'leaving prompt history releases the mirrored files');
  await page.click('.msg.user [data-testid="bubble-copy"]');
  await page.waitForFunction(text => navigator.clipboard.readText().then(value => value === text), {}, readable);
  await page.focus(input); await chord('Control', 'v'); await chipCount(2);
  assert.deepEqual(await chips(), [[program.fullPath, 'Program.cs'], workerChip]);
  assert.equal(await value(), `look \uFFFC and \uFFFC ${literal}`);
  await page.click('[data-testid="context-chip"]');
  await page.waitForSelector('[data-testid="basket-file-remove"]');
  await (await page.$$('[data-testid="basket-file-remove"]'))[1].click(); await chipCount(1);
  assert.equal(await value(), `look \uFFFC and  ${literal}`, 'removing a symbol does not edit an identical literal token');
  await page.keyboard.press('Escape');
  await page.click('[data-testid="send"]');
  await page.waitForFunction(() => window.pompMockHost.sent.filter(m => m.type === 'chat/send').length === 2);
  const [, edited] = await sent('chat/send');
  assert.equal(edited.attachments, undefined, 'restoring and editing a mirrored file never promotes it to an explicit attachment');
  assert.deepEqual([...edited.text.matchAll(record)].map(m => JSON.parse(m[1])), [{ ...program, mention: `@${program.path}` }]);

  // A linked declaration and another overload can have the same token, even the same project basename.
  await page.reload(); await page.waitForSelector(`textarea${input}:enabled`);
  const north = { ...worker, symbol: 'Run<T>(T value)', column: 8, projectPath: file('North/App.csproj').fullPath };
  const south = { ...north, projectPath: file('South/App.csproj').fullPath };
  const overload = { ...north, symbol: 'Run(int value)', column: 37 };
  const matches = [north, south, overload];
  const chosen = [south, north, overload];
  await page.type(input, 'Compare ');
  for (const [i, entry] of chosen.entries()) {
    await page.keyboard.type('@#Run');
    // Let the fixture host finish its own empty search before providing the IDE declarations.
    await page.waitForFunction(() => document.querySelector('.mention-popup .mention-status')?.textContent === '');
    const request = (await sent('workspace/findFiles')).at(-1);
    assert.equal(request.query, '#Run');
    await emit('workspace/files', { requestId: request.requestId, files: matches, truncated: false });
    await page.waitForFunction(() => document.querySelectorAll('.mention-popup .mention-option').length === 3);
    if (!i) {
      const options = await page.$$eval('.mention-popup .mention-option', els => els.map(el => [el.textContent, el.title || el.getAttribute('aria-description')]));
      await mkdir(shots, { recursive: true });
      await page.screenshot({ path: path.join(shots, 'composer-linked-mentions.png') });
      assert.match(options[0][0], /North/u); assert.match(options[1][0], /South/u);
      assert.notEqual(options[0][0], options[2][0], 'same-line overloads are distinct before selection');
      matches.forEach(({ symbol, projectPath }, j) => assert.ok(options[j][1].includes(symbol) && options[j][1].includes(projectPath)));
    }
    for (let j = 0; j < matches.indexOf(entry); j++) await page.keyboard.press('ArrowDown');
    await page.keyboard.press('Enter'); await chipCount(i + 1); await frames();
  }
  const labelsBeforeSend = await chips();
  assert.equal(new Set(labelsBeforeSend.map(([, name]) => name)).size, 3);
  chosen.forEach(({ projectPath, symbol }, i) => assert.ok(labelsBeforeSend[i][0].includes(projectPath) && labelsBeforeSend[i][0].includes(symbol)));
  assert.equal(await basket(), 1, 'three mentions mirror just one physical file');
  await page.keyboard.type('please'); await page.click('[data-testid="send"]');
  await page.waitForSelector(sentChip);
  const [compared] = await sent('chat/send');
  assert.deepEqual([...compared.text.matchAll(record)].map(m => JSON.parse(m[1])),
    chosen.map(({ path, fullPath, line, column, symbol, projectPath }) => ({ path, fullPath, mention: token, line, column, symbol, projectPath })));
  assert.deepEqual([compared.requestFiles, compared.attachments], [undefined, undefined], 'neither the projects nor the file were attached or targeted');
  await page.reload(); await page.waitForSelector(`textarea${input}:enabled`);
  await emit('chat/replayBegin', { truncated: false });
  await emit('chat/turnStarted', { promptId: 'links', text: compared.text });
  await emit('chat/turnEnd', { promptId: 'links', status: 'completed' });
  await emit('chat/replayEnd', {});
  await page.waitForSelector(sentChip);
  assert.deepEqual(await page.$$eval(sentChip, els => els.map(el => el.textContent)), labelsBeforeSend.map(([, name]) => name));
  await page.click('.msg.user [data-testid="bubble-copy"]');
  await page.waitForFunction(text => navigator.clipboard.readText().then(value => value === text), {}, `Compare ${token} ${token} ${token} please`);
  await page.focus(input); await chord('Control', 'v'); await chipCount(3);
  assert.deepEqual(await chips(), labelsBeforeSend);
  assert.equal(await basket(), 1);
  await page.click('[data-testid="send"]');
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/send'));
  const [resent] = await sent('chat/send');
  assert.deepEqual([resent.text, resent.attachments, resent.requestFiles], [compared.text, undefined, undefined]);
  await page.reload(); await page.waitForSelector(`textarea${input}:enabled`);
  await page.focus(input); await page.keyboard.press('ArrowUp'); await chipCount(3);
  assert.deepEqual(await chips(), labelsBeforeSend, 'persisted recall preserves the project and signature behind every identical token');
  await page.click(`${chip} button`); await chipCount(2);
  assert.equal(await basket(), 1, 'removing one link keeps the other references');
  await page.click('[data-testid="send"]');
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/send'));
  const [remaining] = await sent('chat/send');
  assert.deepEqual([...remaining.text.matchAll(record)].map(m => JSON.parse(m[1]).projectPath), [north.projectPath, north.projectPath]);

  // Use the shortest distinguishing suffix independently for each file and each nonempty owner.
  await page.reload(); await page.waitForSelector(`textarea${input}:enabled`);
  const sameName = [
    file('lib/DirA/Foo.cs'), file('src/DirB/Foo.cs'),
    ...['One/common/Bar.cs', 'Two/common/Bar.cs', 'Three/Bar.cs'].map(path => ({ ...file(path), projectPath: north.projectPath })),
    program, { ...program, projectPath: north.projectPath }, { ...program, projectPath: south.projectPath },
  ];
  const suffixes = ['DirA/Foo.cs', 'DirB/Foo.cs', 'One/common/Bar.cs', 'Two/common/Bar.cs', 'Three/Bar.cs',
    'Program.cs', 'North/App.csproj · Program.cs', 'South/App.csproj · Program.cs'];
  const sameNameWire = sameName.map(part => `<pomp_file_reference>${JSON.stringify({ ...part, mention: `@${part.path}` })}</pomp_file_reference>`).join(' ');
  await emit('chat/turnStarted', { promptId: 'suffixes', text: sameNameWire });
  await emit('chat/turnEnd', { promptId: 'suffixes', status: 'completed' });
  await page.waitForSelector(sentChip);
  assert.deepEqual(await page.$$eval(sentChip, els => els.map(el => el.textContent)), suffixes);
  await page.click('.msg.user [data-testid="bubble-copy"]');
  await page.waitForFunction(() => navigator.clipboard.readText().then(value => value.includes('DirA/Foo.cs')));
  await page.focus(input); await chord('Control', 'v'); await chipCount(sameName.length);
  assert.deepEqual((await chips()).map(([, name]) => name), suffixes);

  // Older records have no symbol label. A project-qualified plain file still has no line;
  // a malformed owner must not be reinterpreted as a different, unqualified attachment.
  await page.reload(); await page.waitForSelector(`textarea${input}:enabled`);
  const legacy = { ...file(worker.path), mention: token, line: 12 };
  const owned = { ...program, mention: `@${program.path}`, projectPath: south.projectPath };
  const tagged = [legacy, owned, { ...owned, projectPath: ['not a path'] }]
    .map(part => `<pomp_file_reference>${JSON.stringify(part)}</pomp_file_reference>`).join(' ');
  await emit('chat/turnStarted', { promptId: 'old-mention', text: tagged });
  await emit('chat/turnEnd', { promptId: 'old-mention', status: 'completed' });
  await page.waitForSelector(sentChip);
  assert.deepEqual(await page.$$eval(sentChip, els => els.map(el => el.textContent)), ['Worker.cs:12', 'Program.cs']);
  await page.click('.msg.user [data-testid="bubble-copy"]');
  await page.waitForFunction(() => navigator.clipboard.readText().then(value => value.includes('not a path')));
  await page.focus(input); await chord('Control', 'v'); await chipCount(2);
  const restoredTags = await chips();
  assert.ok(restoredTags[1][0].includes(south.projectPath));
  assert.ok((await value()).includes('not a path'));
  await page.click('[data-testid="send"]');
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/send'));
  const [restoredTagsSend] = await sent('chat/send');
  assert.equal(restoredTagsSend.text, tagged);
  assert.equal(restoredTagsSend.attachments, undefined);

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
  assert.equal(await basket(), 1, 'a file dropped on the input is in the basket too');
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
  // A drag of the OS as Solution Explorer makes it: nothing the page can read. Only the effects its source allows can be accepted
  // (1 copy, 2 link, 16 move), with or without Shift, and the open basket takes it like the rest of the page.
  await page.click('[data-testid="context-chip"]');
  const osDrop = async (selector, dragOperationsMask, modifiers = 0) => {
    const before = (await sent('ui/dropFiles')).length;
    const at = await page.$eval(selector, el => { const box = el.getBoundingClientRect(); return { x: box.left + 30, y: box.top + box.height / 2 }; });
    for (const type of ['dragEnter', 'dragOver', 'dragOver', 'drop']) await cdp.send('Input.dispatchDragEvent', { type, ...at, modifiers, data: { items: [], dragOperationsMask } });
    await frames();
    return (await sent('ui/dropFiles')).slice(before);
  };
  await page.waitForSelector('[data-testid="basket-file"]');
  for (const [mask, shift] of [[19, 0], [19, 8], [1, 0], [2, 0], [18, 0], [18, 8]])
    assert.deepEqual(await osDrop('[data-testid="basket-file"]', mask, shift), [{ projectItems: true }], `a drop on the basket, effects ${mask}, modifiers ${shift}`);
  assert.deepEqual(await osDrop('[data-testid="basket-file"]', 16), [], 'a source that only moves would lose its file');
  await page.click('[data-testid="context-chip"]');
  const [linkDrop] = await osDrop(input, 2);
  assert.deepEqual([linkDrop.projectItems, !!linkDrop.requestId], [true, true]);
  await emit('ui/pasteFilesResult', { requestId: linkDrop.requestId, sessionId: linkDrop.sessionId, files: [] });
  await chipCount(3);

  // 3. A message copied from the chat and pasted into the input comes back with its chips and its attached files.
  const attached = a; // The same file can have both roles.
  const declaration = { ...file('src/Order.cs'), kind: 'symbol', projectPath: 'C:\\repo\\App.csproj',
    range: { label: 'Order(string name)', startLine: 4, startColumn: 0, endLine: 7, endColumn: 0, fingerprint: 'b'.repeat(64),
      symbolId: 'd'.repeat(64), symbolKind: 'roslyn.Constructor', nameLine: 4, nameColumn: 7, nameLength: 5 } };
  const linked = { ...declaration, projectPath: 'C:\\repo\\Linked.csproj' };
  await emit('composer/prefill', { sessionId: first.sessionId, files: [b, attached], requestFiles: [linked, declaration], readOnly: true, text: 'Review' });
  await page.waitForFunction(() => Number(document.querySelector('[data-testid="context-chip"] .context-count-value')?.textContent) === 5);
  assert.equal(await page.$('[data-testid="request-files"]'), null);
  await page.click('[data-testid="send"]');
  await page.waitForSelector('.user-text-content [data-testid="inline-file-chip"]');
  const [original] = await sent('chat/send');
  assert.deepEqual(original.attachments, [{ path: attached.fullPath }, { path: b.fullPath }], 'only the files also added by themselves are listed besides the text');
  assert.equal(original.readOnly, true);
  await page.click('[data-testid="stop"]'); await page.waitForSelector('[data-testid="stop"]', { hidden: true });
  await page.waitForFunction(css => document.querySelector(css)?.value === '', {}, `textarea${input}`);
  await page.click('.msg.user [data-testid="bubble-copy"]');
  await page.waitForFunction(() => navigator.clipboard.readText().then(text => text.startsWith('one')));
  const plainCopy = `one${a.fullPath} two${b.fullPath}${c.fullPath}\n\nReview`;
  assert.equal((await page.evaluate(() => navigator.clipboard.readText())).replace(/\r\n?/gu, '\n'), plainCopy, 'the clipboard itself holds readable text');
  const changed = { ...declaration, range: { ...declaration.range, fingerprint: 'c'.repeat(64) } };
  await emit('composer/prefill', { requestFiles: [changed] });
  await page.waitForFunction(() => document.querySelector('[data-testid="context-chip"] .context-count-value').textContent === '1');
  await page.focus(input); await chord('Control', 'v'); await frames();
  assert.equal(await value(), '', 'a different fingerprint on the same declaration rejects the entire paste');
  assert.equal(await basket(), 1);
  await page.click('[data-testid="context-chip"]');
  assert.equal((await page.$$('[data-testid="request-file"]')).length, 1);
  await page.click('[data-testid="request-file-remove"]');
  await page.waitForSelector('[data-testid="request-file"]', { hidden: true });
  await page.click('[data-testid="context-chip"]');
  await page.focus(input);
  await chord('Control', 'v');
  await chipCount(3);
  assert.equal(await value(), 'one\uFFFC two\uFFFC\uFFFC\n\nReview', 'the pasted message has its chips, not their paths as text');
  assert.deepEqual((await chips()).map(([title]) => title), [a.fullPath, b.fullPath, c.fullPath]);
  assert.equal(await basket(), 5);
  await page.click('[data-testid="send"]');
  const again = await (await page.waitForFunction(() => { const all = window.pompMockHost.sent.filter(m => m.type === 'chat/send'); return all.length > 1 ? all[1].payload : null; })).jsonValue();
  assert.equal(again.text, original.text, 'the pasted copy is sent as the same message');
  assert.deepEqual(again.attachments, original.attachments, 'with the same attached files');
  assert.equal(await basket(), 0);
  assert.deepEqual(again.requestFiles, [linked, declaration].map(({ fullPath: path, projectPath, kind, range }) => ({ path, projectPath, kind, range })));
  assert.equal(again.includeEditorContext, false);
  assert.equal(again.readOnly, true);
  // The same visible text copied externally has no message identity and must not revive the old scope.
  await page.waitForFunction(css => document.querySelector(css)?.value === '', {}, `textarea${input}`);
  await page.evaluate(text => navigator.clipboard.writeText(text), plainCopy);
  await page.focus(input);
  await chord('Control', 'v');
  await page.waitForFunction((css, expected) => document.querySelector(css)?.value === expected, {}, input, plainCopy);
  assert.equal(await basket(), 0);
  await page.click('[data-testid="context-chip"]');
  assert.equal(await page.$('[data-testid="request-file"]'), null);
  await page.click('[data-testid="context-chip"]');
  assert.equal((await chips()).length, 0);
  // Recall from persisted history, not from the live clipboard or the previous transcript.
  await page.reload(); await page.waitForSelector(`textarea${input}:enabled`);
  await page.focus(input); await page.keyboard.press('ArrowUp'); await chipCount(3);
  assert.deepEqual((await chips()).map(([title]) => title), [a.fullPath, b.fullPath, c.fullPath]);
  await page.click('[data-testid="send"]');
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/send'));
  const [recalled] = await sent('chat/send');
  assert.deepEqual([recalled.text, recalled.attachments, recalled.requestFiles, recalled.readOnly],
    [original.text, original.attachments, original.requestFiles, true]);
  // Prompts remembered before chips had basket rows hold only text: ↑ still steps through them and lists their files.
  await page.evaluate(files => {
    const key = Object.keys(localStorage).find(name => name.startsWith('pomp.promptHistory:'));
    localStorage.setItem(key, JSON.stringify(files.map(file => `old <pomp_file_reference>${JSON.stringify(file)}</pomp_file_reference>`)));
  }, [a, b]);
  await page.reload(); await page.waitForSelector(`textarea${input}:enabled`);
  await page.focus(input);
  for (const [key, expected] of [['ArrowUp', b], ['ArrowUp', a], ['ArrowDown', b]]) {
    await page.keyboard.press(key);
    await page.waitForFunction((css, title) => { const el = document.querySelector(css); return (el?.title || el?.getAttribute('aria-description')) === title; }, {}, chip, expected.fullPath);
    await frames(); assert.equal(await basket(), 1);
  }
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
  assert.equal(await basket(), 2);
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
  // Cut and paste the last path back beside an explicit attachment to the same file.
  await emit('composer/prefill', { files: [{ path: '파일.cpp', fullPath: paths[1] }] }); await frames();
  await chord('Shift', 'ArrowLeft');
  await chord('Control', 'x'); await chipCount(1);
  assert.equal(await basket(), 2, 'cutting an inline path keeps a same-path attachment');
  await chord('Control', 'v'); await chipCount(2);
  assert.deepEqual((await chips()).map(([title]) => title), paths);
  assert.equal(await basket(), 2);
  await page.click('[data-testid="context-chip"]');
  await page.waitForSelector('[data-testid="basket-file-remove"]');
  await (await page.$$('[data-testid="basket-file-remove"]'))[1].click(); await chipCount(1);
  await page.keyboard.press('Escape'); await frames();
  assert.equal(await basket(), 1, 'removing a file from the basket takes its chip along');
  await page.focus(input); await chord('Control', 'End');
  await cdp.send('Input.insertText', { text: '확인' });
  await page.click('[data-testid="send"]');
  await page.waitForFunction(() => window.pompMockHost.sent.some(m => m.type === 'chat/send'));
  const [result] = await sent('chat/send');
  assert.deepEqual([...result.text.matchAll(/<pomp_file_reference>([^<]*)<\/pomp_file_reference>/gu)].map(m => JSON.parse(m[1]).fullPath), paths.slice(0, 1));
  assert.deepEqual(JSON.parse(result.text.match(/<pomp_code_reference>([^<]*)<\/pomp_code_reference>/u)[1]), code);
  assert.ok(result.text.startsWith(korean) && result.text.endsWith('확인'));
  assert.equal(result.attachments, undefined);
  assert.deepEqual(errors, []);
  console.log('PASS: file drag, cancellation, undo/redo, Korean text, references, role chips, basket, explicit team delivery, copied messages and plain text.');
} finally {
  try { await browser?.close(); } finally { await server.close(); await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 }); }
}
