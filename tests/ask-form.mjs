// node --test tests/ask-form.mjs — omp 19.1 `form` requests (the ask tool): the real chat page against the Vite dev server,
// and one round trip through a real engine (POMP_TEST_ENGINE, omp >= 19.1) with a scripted local model.
import test, { after, before } from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once, EventEmitter } from 'node:events';
import { createServer } from 'node:http';
import { createRequire } from 'node:module';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { pathToFileURL } from 'node:url';

let temp, vite, browser, base, requestCount = 0;

before(async () => {
  temp = await mkdtemp(join(tmpdir(), 'pomp-ask-form-'));
  const web = resolve('src/Pomp.WebUI');
  const { createServer: createVite } = await import(pathToFileURL(join(web, 'node_modules/vite/dist/node/index.js')));
  const puppeteer = createRequire(resolve('.agents/webui/tools/package.json'))('puppeteer-core');
  vite = await createVite({ root: web, cacheDir: join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
  await vite.listen();
  base = `http://127.0.0.1:${vite.httpServer.address().port}/`;
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true, userDataDir: join(temp, 'edge') });
});

after(async () => {
  try { await browser?.close(); } finally { await vite?.close(); await rm(temp, { recursive: true, force: true, maxRetries: 3 }); }
});

const OK = '[data-testid="dialog-ok"]', CANCEL = '[data-testid="dialog-cancel"]', CARD = '[data-testid="request-card"]';

/** A chat page with the mock host; `show` raises a form card like the host does, `sent` is the page's answer to it (undefined: none yet). */
async function openChat(t, { locale = 'ko', theme = 'dark' } = {}) {
  const page = await browser.newPage();
  await page.setViewport({ width: 520, height: 900 });
  const errors = []; page.on('pageerror', error => errors.push(error.message));
  t?.after(async () => { await page.close(); assert.deepEqual(errors, [], 'the page threw'); });
  await page.goto(`${base}?scenario=chat&locale=${locale}&theme=${theme}&autosend=0`);
  // The page gives the composer the focus once it has started; a card raised before that would lose the focus to it.
  await page.waitForFunction(() => document.activeElement?.dataset.testid === 'composer-input');
  const ui = {
    page,
    async show(html, extra = {}) {
      const requestId = `form-${++requestCount}`;
      await page.evaluate(payload => window.pompMockHost.emit({ type: 'dialog/request', payload }), { requestId, method: 'form', html, ...extra });
      await page.waitForSelector(`${OK}:not([disabled])`, { visible: true });
      return requestId;
    },
    sent: requestId => page.evaluate(id => window.pompMockHost.sent.find(m => m.type === 'dialog/respond' && m.payload.requestId === id)?.payload, requestId),
    /** Submits and returns the answer without its request id. */
    async submit(requestId) {
      await page.click(OK);
      const sent = await page.waitForFunction(id => window.pompMockHost.sent.find(m => m.type === 'dialog/respond' && m.payload.requestId === id)?.payload, { timeout: 5000 }, requestId);
      const { requestId: echoed, ...answer } = await sent.jsonValue();
      assert.equal(echoed, requestId);
      return answer;
    },
    /** The radio or checkbox whose row reads `text`. */
    option: text => page.evaluateHandle(text => [...document.querySelectorAll('.ask-option')].find(row => row.textContent.trim() === text)?.querySelector('input'), text),
    async pick(text) { const input = await ui.option(text); assert.ok(input.asElement(), `no option "${text}"`); await input.asElement().click(); },
    /** The control of the field labelled `label` (fields without a label: by position). */
    field: label => page.evaluateHandle(label => {
      const fields = [...document.querySelectorAll('[data-ask-field]')];
      const field = typeof label === 'number' ? fields[label] : fields.find(f => f.querySelector('.ask-label')?.firstChild?.textContent.trim() === label);
      return field?.querySelector('input:not([type=radio]):not([type=checkbox]), select, textarea');
    }, label),
    async type(label, text) {
      const control = (await ui.field(label)).asElement(); assert.ok(control, `no field "${label}"`);
      await control.focus();
      await page.keyboard.down('Control'); await page.keyboard.press('KeyA'); await page.keyboard.up('Control'); await page.keyboard.press('Backspace');
      if (text) await control.type(text);
      return control;
    },
    lastOutcome: async () => {
      await page.waitForSelector(CARD, { hidden: true });
      return page.$$eval('[data-testid="request-record"] .request-record-outcome', nodes => nodes.at(-1)?.textContent.trim());
    },
    errors: () => page.$$eval('[data-testid="ask-error"]', nodes => nodes.map(node => node.textContent.trim())),
    text: selector => page.$eval(selector, node => node.textContent.trim()),
    count: selector => page.$$eval(selector, nodes => nodes.length),
  };
  return ui;
}

test('every control kind submits the value shape omp expects', async t => {
  const ui = await openChat(t);
  const id = await ui.show(`<form>
    <fieldset><legend>Store</legend>
      <label><input type="radio" name="store" value="sqlite" checked> SQLite</label>
      <label><input type="radio" name="store" value="redis"> Redis</label>
    </fieldset>
    <p>Unanswered radio</p>
    <label><input type="radio" name="tier" value="a"> Tier A</label><label><input type="radio" name="tier" value="b"> Tier B</label>
    <p>Extras</p>
    <label><input type="checkbox" name="extras" value="ttl" checked> TTL</label>
    <label><input type="checkbox" name="extras" value="encrypt"> Encrypt</label>
    <label><input type="checkbox" name="extras" value="gone" checked disabled> Retired</label>
    <p>Nothing checked</p>
    <label><input type="checkbox" name="none" value="x"> X</label><label><input type="checkbox" name="none" value="y"> Y</label>
    <label><input type="checkbox" name="agree" value="yes"> Lone, checked by the user</label>
    <label><input type="checkbox" name="news"> Lone, left alone</label>
    <label>Region <select name="region"><option value="kr">Seoul</option><option value="jp" selected>Tokyo</option><option>Plain</option></select></label>
    <label>Zones <select name="zones" multiple><option value="a" selected>A</option><option value="b">B</option><option value="c" selected>C</option></select></label>
    <label>One zone <select name="zone1" multiple><option value="only" selected>Only</option></select></label>
    <label>Name <input type="text" name="name" value="pomp"></label>
    <label>Days <input type="number" name="days" value="30" min="1"></label>
    <label>Blank number <input type="number" name="blank"></label>
    <label>Level <input type="range" name="level" min="0" max="10" value="4"></label>
    <label>Note <textarea name="note">first
second</textarea></label>
    <label>When <input type="date" name="when" value="2026-12-10"></label>
    <input type="hidden" name="ticket" value="POMP-19">
    <input type="text" value="unnamed controls are not submitted">
    <input type="submit" value="Go"><button>Nope</button>
  </form>`);
  // What the form holds before the user touches it is what its preselected values say.
  assert.equal(await (await ui.option('SQLite')).evaluate(el => el.checked), true);
  assert.equal(await (await ui.field('Region')).evaluate(el => el.selectedOptions[0].textContent), 'Tokyo');
  assert.equal(await (await ui.field('Note')).evaluate(el => el.value), 'first\nsecond');
  assert.equal(await ui.count(`${CARD} button`), 2, 'only Submit and Cancel: the form\'s own buttons are dropped');

  await ui.pick('Redis');
  await ui.pick('Encrypt');
  await ui.pick('Lone, checked by the user');
  await ui.pick('B'); // a multi-select is drawn as check boxes: zone B joins A and C
  await ui.type('Days', '45');
  await ui.type('Name', '한글 이름');
  assert.deepEqual(await ui.submit(id), { data: {
    ticket: 'POMP-19', store: 'redis', extras: ['ttl', 'encrypt'], none: [], agree: 'yes', region: 'jp', zones: ['a', 'b', 'c'], zone1: 'only',
    name: '한글 이름', days: 45, blank: '', level: 4, note: 'first\nsecond', when: '2026-12-10',
  } });
  assert.equal(await ui.count(CARD), 0);
  assert.equal(await ui.text('[data-testid="request-record"] .request-record-outcome'), '답변함');
});

test('radio and checkbox groups get a free-text Other answer, unless an option is already labelled Other', async t => {
  const ui = await openChat(t, { locale: 'en' });
  const id = await ui.show(`<form>
    <p>Database</p>
    <label><input type="radio" name="db" value="pg" checked> Postgres</label><label><input type="radio" name="db" value="my"> MySQL</label>
    <p>Targets</p>
    <label><input type="checkbox" name="targets" value="win" checked> Windows</label><label><input type="checkbox" name="targets" value="mac"> macOS</label>
    <p>Has its own</p>
    <label><input type="radio" name="own" value="x" checked> X</label><label><input type="radio" name="own" value="other"> Other (say which)</label>
    <label><input type="checkbox" name="single" value="1"> A lone box has no Other</label>
    <label>Region <select name="region"><option>a</option><option>b</option></select></label>
  </form>`);
  assert.equal(await ui.count('[data-testid="ask-other"]'), 2, 'the two groups without an Other option');
  assert.equal(await ui.text('.ask-other-pick'), 'Other');
  assert.equal(await ui.text(OK), 'Submit');

  const [radioOther, boxOther] = await ui.page.$$('[data-testid="ask-other-text"]');
  await radioOther.type('  CockroachDB ');
  assert.equal(await (await ui.option('Postgres')).evaluate(el => el.checked), false, 'typing an Other answer takes the radio choice');
  await boxOther.type('Linux');
  assert.deepEqual(await ui.submit(id), { data: { db: 'CockroachDB', targets: ['win', 'Linux'], own: 'x', region: 'a' } });

  // An Other answer that is chosen but empty is no answer; one that repeats an option is that option, once.
  const second = await ui.show(`<form><p>Required</p>
    <label><input type="radio" name="db" value="pg" required> Postgres</label><label><input type="radio" name="db" value="my"> MySQL</label>
    <p>Targets</p><label><input type="checkbox" name="targets" value="win" checked> Windows</label><label><input type="checkbox" name="targets" value="mac"> macOS</label></form>`);
  const [pickRadio, pickBox] = await ui.page.$$('[data-testid="ask-other"]');
  await pickRadio.click();
  await pickBox.click();
  await ui.page.keyboard.type('win');
  await ui.page.click(OK);
  assert.deepEqual(await ui.errors(), ['This needs an answer.']);
  assert.equal(await ui.sent(second), undefined);
  await ui.pick('MySQL');
  assert.deepEqual(await ui.submit(second), { data: { db: 'my', targets: ['win'] } });
});

test('a booldeck answers true or false per card and leaves skipped cards out', async t => {
  const ui = await openChat(t);
  const pixel = 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==';
  const id = await ui.show(`<form><p>Which findings should I fix?</p>
    <booldeck yes="Fix" no="Ignore">
      <card name="n_plus_one"><p>N+1 queries in /orders</p><pre>orders --&gt; q1</pre></card>
      <card name="stale_badge"><img src="${pixel}" alt="Badge after logout"><p>Badge count lags</p></card>
      <card name="typo" yes="Correct" no="Leave"><p>Typo in the footer</p><input type="text" name="dropped"></card>
      <card name="later"><p>Decide later</p></card>
    </booldeck></form>`);
  assert.equal(await ui.count('[data-testid="ask-card"]'), 4);
  assert.deepEqual(await ui.page.$$eval('[data-testid="ask-card"]', cards => cards.map(card => [...card.querySelectorAll('.ask-card-actions button')].map(b => b.textContent.trim()))),
    [['Fix', 'Ignore', '건너뛰기'], ['Fix', 'Ignore', '건너뛰기'], ['Correct', 'Leave', '건너뛰기'], ['Fix', 'Ignore', '건너뛰기']]);
  assert.equal(await ui.count(`${CARD} [data-ask-field]`), 0, 'a card holds no controls');
  await ui.page.waitForFunction(() => { const img = document.querySelector('.ask-card img'); return img?.complete && img.naturalWidth === 1; }, { timeout: 5000 }); // a data: picture is drawn

  const cards = await ui.page.$$('[data-testid="ask-card"]');
  await (await cards[0].$('[data-testid="ask-card-yes"]')).click();
  await (await cards[1].$('[data-testid="ask-card-no"]')).click();
  await (await cards[2].$('[data-testid="ask-card-yes"]')).click();
  await (await cards[2].$('[data-testid="ask-card-skip"]')).click(); // answered, then skipped after all
  assert.deepEqual(await ui.page.$$eval('[data-testid="ask-card"]', nodes => nodes.map(node => node.dataset.verdict)), ['true', 'false', 'skip', 'skip']);
  assert.deepEqual(await ui.submit(id), { data: { n_plus_one: true, stale_badge: false } });
});

test('constraints are enforced with inline errors and nothing is sent until they hold', async t => {
  const ui = await openChat(t, { locale: 'en' });
  const id = await ui.show(`<form>
    <label>Name <input type="text" name="name" required></label>
    <label>Days <input type="number" name="days" value="0" min="1" max="90"></label>
    <label>Mail <input type="email" name="mail" value="nobody"></label>
    <label>Site <input type="url" name="site" value="example.com"></label>
    <label>Code <input type="text" name="code" value="ab1" pattern="[a-z]{3}"></label>
    <label>Slug <input type="text" name="slug" value="ab" minlength="3" maxlength="5"></label>
    <label>Broken rule <input type="text" name="loose" value="anything" pattern="([a-z"></label>
    <label>Note <textarea name="note" required></textarea></label>
    <p>Pick one</p>
    <label><input type="radio" name="tier" value="a" required> A</label><label><input type="radio" name="tier" value="b"> B</label>
    <p>Pick some</p>
    <label><input type="checkbox" name="tags" value="x" required> X</label><label><input type="checkbox" name="tags" value="y"> Y</label>
  </form>`);
  assert.deepEqual(await ui.errors(), [], 'no error before the user has touched anything');
  await ui.page.click(OK);
  assert.deepEqual(await ui.errors(), ['This needs an answer.', 'Must be at least 1.', 'Enter an email address.', 'Enter a full URL, such as https://example.com.',
    'Does not match the expected format: [a-z]{3}', 'Enter at least 3 characters.', 'This needs an answer.', 'This needs an answer.', 'Select at least one.']);
  assert.equal(await ui.text('[data-testid="ask-form-invalid"]'), 'Fix the 9 marked item(s), then submit.');
  assert.equal(await ui.sent(id), undefined, 'an invalid form is not sent');
  assert.equal(await ui.page.evaluate(() => document.activeElement?.closest('[data-ask-field]')?.dataset.askField), '0', 'the first invalid field has the focus');
  assert.equal(await (await ui.field('Name')).evaluate(el => el.getAttribute('aria-invalid')), 'true');

  await ui.type('Name', '   '); // only spaces is still empty
  await ui.type('Days', '91');
  await ui.type('Slug', 'abcdef');
  await ui.page.click(OK);
  assert.deepEqual((await ui.errors()).slice(0, 2), ['This needs an answer.', 'Must be at most 90.']);
  assert.equal((await ui.errors())[5], 'Enter at most 5 characters.');
  await ui.type('Days', 'many');
  assert.equal((await ui.errors())[1], 'Enter a number.');
  assert.equal(await ui.sent(id), undefined);

  await ui.type('Name', 'pomp');
  await ui.type('Days', '7');
  await ui.type('Mail', 'me@example.com');
  await ui.type('Site', 'https://example.com/a');
  await ui.type('Code', 'abc');
  await ui.type('Slug', 'abcd');
  await ui.type('Note', 'done');
  await ui.pick('B');
  await ui.pick('Y');
  assert.deepEqual(await ui.errors(), []);
  assert.equal(await ui.count('[data-testid="ask-form-invalid"]'), 0);
  assert.deepEqual(await ui.submit(id), { data: { name: 'pomp', days: 7, mail: 'me@example.com', site: 'https://example.com/a', code: 'abc', slug: 'abcd', loose: 'anything', note: 'done', tier: 'b', tags: ['y'] } });
});

test('context is drawn as the page\'s own elements and the form\'s HTML never reaches the page', async t => {
  const ui = await openChat(t);
  const id = await ui.show(`<form onsubmit="window.__pwned = 'submit'">
    <script>window.__pwned = 'script'</script><style>.request-card { display: none !important }</style>
    <h3>Findings</h3>
    <p onclick="window.__pwned = 'click'" style="position:fixed;inset:0">Sessions are <strong>lost</strong> on <code>restart</code>.<br>See <a href="https://example.invalid/leave" target="_top">the report</a>.</p>
    <ul><li>one</li><li>two <em>items</em></li></ul>
    <ol><li>first</li></ol>
    <table><tr><th>Store</th><th>Cost</th></tr><tr><td>SQLite</td><td>low</td></tr></table>
    <pre>line 1
  line 2</pre>
    <img src="javascript:window.__pwned='img'" alt="Scripted picture" onerror="window.__pwned = 'onerror'">
    <img src="shots/local.png" alt="Local picture">
    <img src="file:///C:/Windows/win.ini" alt="File picture">
    <svg viewBox="0 0 10 10" aria-label="Inline drawing" onload="window.__pwned = 'svg'"><script>window.__pwned = 'svg-script'</script><rect width="10" height="10"/></svg>
    <iframe src="https://example.invalid/frame"></iframe><object data="x"></object>
    <label>Answer <input type="text" name="answer" value="ok" onfocus="window.__pwned = 'focus'" autofocus></label>
  </form>`);
  await (await ui.field('Answer')).asElement().click();
  await ui.page.click('.ask-text');
  await ui.page.waitForFunction(() => { const img = document.querySelector('img.ask-image'); return !img || (img.complete && img.naturalWidth > 0); }, { timeout: 5000 });
  const drawn = await ui.page.evaluate(card => {
    const root = document.querySelector(card);
    const visible = root.getBoundingClientRect();
    return {
      pwned: window.__pwned ?? null,
      forbidden: root.querySelectorAll('script, style, a, iframe, object, form, svg:not(.icon), [onclick], [onfocus], [onerror], [onload], [style*="fixed"], [autofocus]').length,
      heading: root.querySelector('.ask-heading')?.textContent,
      text: root.querySelector('.ask-text')?.innerText,
      marks: [...root.querySelectorAll('.ask-text strong, .ask-text code')].map(node => node.textContent),
      lists: [...root.querySelectorAll('ul.ask-list li, ol.ask-list li')].map(node => node.textContent),
      table: [...root.querySelectorAll('.ask-table tr')].map(row => [...row.children].map(cell => `${cell.localName}:${cell.textContent}`)),
      pre: root.querySelector('.ask-pre')?.textContent,
      alts: [...root.querySelectorAll('[data-testid="ask-image-alt"]')].map(node => node.textContent),
      pictures: [...root.querySelectorAll('img.ask-image')].map(img => [img.alt, img.src.slice(0, 19)]),
      shown: visible.width > 0 && visible.height > 0,
    };
  }, CARD);
  assert.deepEqual(drawn, {
    pwned: null, forbidden: 0, heading: 'Findings', text: 'Sessions are lost on restart.\nSee the report.', marks: ['lost', 'restart'], lists: ['one', 'two items', 'first'],
    table: [['th:Store', 'th:Cost'], ['td:SQLite', 'td:low']], pre: 'line 1\n  line 2', alts: ['Scripted picture', 'Local picture', 'File picture'],
    pictures: [['Inline drawing', 'data:image/svg+xml;']], shown: true,
  });
  assert.equal(await ui.page.evaluate(() => location.pathname), '/', 'nothing navigated');
  assert.deepEqual(await ui.submit(id), { data: { answer: 'ok' } });
});

test('keyboard: Tab walks the controls, Enter sends from a one-line field only, Esc cancels', async t => {
  const ui = await openChat(t);
  const html = `<form><label>Title <input type="text" name="title"></label><label>Body <textarea name="body"></textarea></label>
    <p>Kind</p><label><input type="radio" name="kind" value="bug"> Bug</label><label><input type="radio" name="kind" value="task"> Task</label></form>`;
  const id = await ui.show(html);
  await ui.page.waitForFunction(card => document.activeElement === document.querySelector(card), {}, CARD);
  const focused = () => ui.page.evaluate(() => { const el = document.activeElement; return el.dataset.testid ?? `${el.localName}:${el.getAttribute('type') ?? ''}`; });
  const order = [];
  for (let i = 0; i < 7; i++) { await ui.page.keyboard.press('Tab'); order.push(await focused()); }
  assert.deepEqual(order, ['input:text', 'textarea:', 'input:radio', 'ask-other-text', 'dialog-ok', 'dialog-cancel', order[6]]);
  assert.notEqual(order[6], 'dialog-cancel', 'the card is not a focus trap');

  const body = await ui.type('Body', 'line 1');
  await ui.page.keyboard.press('Enter');
  await body.type('line 2');
  assert.equal(await body.evaluate(el => el.value), 'line 1\nline 2', 'Enter in a multi-line field is a line break');
  assert.equal(await ui.sent(id), undefined);
  await (await ui.option('Task')).asElement().focus();
  await ui.page.keyboard.press('Enter');
  assert.equal(await (await ui.option('Task')).evaluate(el => el.checked), true, 'Enter on an option picks it');
  assert.equal(await ui.sent(id), undefined);
  await ui.type('Title', 'From the keyboard');
  await ui.page.keyboard.press('Enter');
  await ui.page.waitForSelector(CARD, { hidden: true });
  assert.deepEqual(await ui.sent(id), { requestId: id, data: { title: 'From the keyboard', body: 'line 1\nline 2', kind: 'task' } });

  const second = await ui.show(html);
  await ui.type('Body', 'Ctrl+Enter sends from here too');
  await ui.page.keyboard.down('Control'); await ui.page.keyboard.press('Enter'); await ui.page.keyboard.up('Control');
  await ui.page.waitForSelector(CARD, { hidden: true });
  assert.deepEqual((await ui.sent(second)).data, { title: '', body: 'Ctrl+Enter sends from here too' });

  const third = await ui.show(html);
  await ui.type('Title', 'thrown away');
  await ui.page.keyboard.press('Escape');
  await ui.page.waitForSelector(CARD, { hidden: true });
  assert.deepEqual(await ui.sent(third), { requestId: third, cancelled: true });
  assert.equal(await ui.lastOutcome(), '취소함');
});

test('cancel, the engine\'s withdrawal and the timeout send no values', async t => {
  const ui = await openChat(t);
  const html = '<form><label>Name <input type="text" name="name" value="default" required></label></form>';
  const cancelled = await ui.show(html);
  await ui.type('Name', '');
  await ui.page.click(CANCEL); // cancelling needs no valid form
  await ui.page.waitForSelector(CARD, { hidden: true });
  assert.deepEqual(await ui.sent(cancelled), { requestId: cancelled, cancelled: true });

  const withdrawn = await ui.show(html);
  await ui.page.evaluate(requestId => window.pompMockHost.emit({ type: 'dialog/dismiss', payload: { requestId, reason: 'cancelled' } }), withdrawn);
  await ui.page.waitForSelector(CARD, { hidden: true });
  assert.equal(await ui.sent(withdrawn), undefined);

  // The countdown of the other cards; at its end the buttons lock and the card goes away without an answer (the host reports timedOut).
  const timed = await ui.show(html, { timeoutMs: 2500 });
  assert.match(await ui.text('.timeout-text'), /^\d초 후 미리 선택된 값으로 진행해요$/);
  await ui.page.waitForSelector(`${OK}[disabled]`, { timeout: 5000 });
  assert.equal(await ui.text('.timeout-text'), '시간이 초과됐어요');
  await ui.page.keyboard.press('Escape');
  await ui.page.waitForSelector(CARD, { hidden: true, timeout: 6000 });
  assert.equal(await ui.sent(timed), undefined);
  assert.equal(await ui.lastOutcome(), '만료됨');
});

test('answers survive another request taking the card\'s place, in the light theme too', async t => {
  const ui = await openChat(t, { theme: 'light' });
  const id = await ui.show('<form><label>Name <input type="text" name="name"></label><p>Kind</p><label><input type="radio" name="kind" value="bug"> Bug</label><label><input type="radio" name="kind" value="task"> Task</label></form>');
  await ui.type('Name', 'kept');
  await ui.pick('Task');
  const colours = await ui.page.evaluate(card => { const style = getComputedStyle(document.querySelector(`${card} input.field`)); return [style.backgroundColor, style.color]; }, CARD);
  assert.notEqual(colours[0], colours[1], 'the field is readable');
  await ui.page.evaluate(() => window.pompMockHost.emit({ type: 'permission/request', payload: { requestId: 'perm-over-form', source: 'hostTool', kind: 'fileWrite', toolName: 'edit', title: 'Write file', message: 'Update Program.cs' } }));
  await ui.page.waitForSelector('[data-testid="perm-deny"]:not([disabled])');
  assert.equal(await ui.count('[data-testid="ask-form"]'), 0, 'the approval comes first');
  await ui.page.click('[data-testid="perm-deny"]');
  await ui.page.waitForSelector(`${OK}:not([disabled])`);
  assert.equal(await (await ui.field('Name')).evaluate(el => el.value), 'kept');
  assert.deepEqual(await ui.submit(id), { data: { name: 'kept', kind: 'task' } });
});

// A scripted model calls ask with a form; the engine sends one `form` request; the chat page answers it; the values reach the model.
test('real engine: an ask form is answered in the chat page and its values reach the model', { timeout: 120000 }, async t => {
  const pinned = (await readFile('engines/omp/engine.props', 'utf8')).match(/<PompOmpVersion>([^<]+)/)[1];
  const engine = process.env.POMP_TEST_ENGINE ?? resolve('artifacts/engines/omp', pinned, 'omp.exe');

  const home = await mkdtemp(join(tmpdir(), 'pomp-ask-engine-'));
  const env = Object.fromEntries(['PATH', 'SystemRoot', 'ComSpec', 'PATHEXT', 'TEMP', 'TMP'].filter(k => process.env[k]).map(k => [k, process.env[k]]));
  const cwd = join(home, 'workspace'); await mkdir(cwd);
  for (const [key, dir] of Object.entries({ HOME: 'home', USERPROFILE: 'home', APPDATA: 'app', LOCALAPPDATA: 'local', XDG_DATA_HOME: 'data', XDG_CONFIG_HOME: 'config', XDG_CACHE_HOME: 'cache', XDG_STATE_HOME: 'state', OMP_AGENT_DIR: 'agent', PI_CODING_AGENT_DIR: 'agent', PI_NATIVE_CACHE_DIR: 'native' })) {
    env[key] = join(home, dir); await mkdir(env[key], { recursive: true });
  }
  const config = join(home, 'config.yml'); await writeFile(config, 'tools:\n  commands: false\n');
  const html = '<form><p>Sessions are lost on restart.</p><fieldset><legend>Session store</legend>'
    + '<label><input type="radio" name="store" value="sqlite" checked> SQLite</label><label><input type="radio" name="store" value="redis"> Redis</label></fieldset>'
    + '<p>Platforms</p><label><input type="checkbox" name="platforms" value="win" checked> Windows</label><label><input type="checkbox" name="platforms" value="mac"> macOS</label>'
    + '<label>Lifetime (days) <input type="number" name="ttl_days" value="30" min="1" required></label><input type="hidden" name="ticket" value="POMP-19"></form>';
  let step = 0, calls = 0, toolNames = [], result;
  const server = createServer(async (req, res) => {
    if (req.url === '/v1/models') { res.setHeader('content-type', 'application/json'); return res.end(JSON.stringify({ data: [{ id: 'test-model', context_length: 65536, max_output_tokens: 4096 }] })); }
    if (req.url !== '/v1/chat/completions') return res.writeHead(404).end();
    let body = ''; for await (const chunk of req) body += chunk;
    const { messages, tools } = JSON.parse(body), names = (tools ?? []).map(x => x.function?.name);
    res.writeHead(200, { 'content-type': 'text/event-stream' });
    const chunk = (delta, finish_reason = null) => res.write('data: ' + JSON.stringify({ id: 'proof', object: 'chat.completion.chunk', model: 'test-model', choices: [{ index: 0, delta, finish_reason }] }) + '\n\n');
    const finish = reason => { chunk({}, reason); res.end('data: [DONE]\n\n'); };
    if (!names.includes('ask')) { if (names.length) toolNames = names; chunk({ role: 'assistant', content: 'Done.' }); return finish('stop'); } // title requests carry no tools
    if (++step === 1) { chunk({ role: 'assistant', tool_calls: [{ index: 0, id: 'ask' + ++calls, type: 'function', function: { name: 'ask', arguments: JSON.stringify({ html }) } }] }); return finish('tool_calls'); }
    result = messages.filter(m => m.role === 'tool').at(-1);
    chunk({ role: 'assistant', content: 'Thanks.' }); finish('stop');
  });
  server.listen(0, '127.0.0.1'); await once(server, 'listening');
  Object.assign(env, { OMP_SKIP_SETUP: '1', PI_AUTO_QA: '0', PI_AUTO_QA_PUSH: '0', POMP_HOST: '1', POMP_LANGUAGE: 'ko', POMP_LOCAL_MODELS: JSON.stringify([{ id: 'local-proof', name: 'Loopback', address: `http://127.0.0.1:${server.address().port}/v1` }]) });
  const child = spawn(engine, ['--mode', 'rpc-ui', '--cwd', cwd, '--session-dir', join(home, 'sessions'), '--config', config, '--no-extensions', '--no-skills', '--no-rules', '--no-context-files',
    '--approval-mode', 'yolo', '-e', resolve('src/Pomp.OmpExtension/extensions/local-models.ts'), '--model', 'local-proof/test-model'], { cwd, env, windowsHide: true, stdio: 'pipe' });
  const closed = once(child, 'close'); let stderr = ''; child.stderr.on('data', c => stderr = (stderr + c).slice(-1500));
  const frames = [], changed = new EventEmitter();
  createInterface({ input: child.stdout }).on('line', line => { frames.push(JSON.parse(line)); changed.emit('frame'); });
  t.after(async () => { child.stdin.end(); const kill = setTimeout(() => child.kill(), 2000); try { await closed; } finally { clearTimeout(kill); server.closeAllConnections(); await new Promise(done => server.close(done)); await rm(home, { recursive: true, force: true, maxRetries: 3 }); } });
  const send = (type, id, payload = {}) => child.stdin.write(JSON.stringify({ type, id, ...payload }) + '\n');
  const wait = async (from, match) => {
    const signal = AbortSignal.timeout(30000); let next = from;
    for (;;) {
      while (next < frames.length) { const f = frames[next++]; if (match(f)) return f; if (f.type === 'extension_error') assert.fail(JSON.stringify(f)); }
      try { await once(changed, 'frame', { signal }); } catch { assert.fail(`No matching frame; tools: ${toolNames}; ${stderr}; ${frames.slice(-8).map(f => f.type + ':' + (f.method ?? f.status ?? '')).join(', ')}`); }
    }
  };
  const ui = await openChat(t, { locale: 'en' });
  /** Shows the engine's request in the page exactly as the host forwards it (id, html, timeout). */
  const forward = async frame => {
    await ui.page.evaluate(payload => window.pompMockHost.emit({ type: 'dialog/request', payload }), { requestId: frame.id, method: 'form', html: frame.html, ...(frame.timeout > 0 ? { timeoutMs: frame.timeout } : {}) });
    await ui.page.waitForSelector(`${OK}:not([disabled])`, { visible: true });
  };
  await wait(0, f => f.type === 'ready'); send('negotiate_protocol', 'hello', { protocolVersion: 2 }); await wait(0, f => f.id === 'hello' && f.success);

  send('prompt', 'answer', { message: 'Ask me how to store sessions.' });
  const form = await wait(0, f => f.type === 'extension_ui_request' && f.method === 'form');
  assert.equal(form.html, html, 'the engine sends the model\'s form whole');
  assert.equal(frames.some(f => f.type === 'extension_ui_request' && ['select', 'input', 'editor'].includes(f.method)), false, 'no field-by-field dialogs');
  await forward(form);
  assert.equal(await ui.count('[data-testid="request-card"]'), 1, 'one card for the whole form');
  await ui.pick('Redis');
  await ui.pick('macOS');
  const [, otherPlatform] = await ui.page.$$('[data-testid="ask-other-text"]');
  await otherPlatform.type('Linux');
  await ui.type('Lifetime (days)', '0');
  await ui.page.click(OK);
  assert.deepEqual(await ui.errors(), ['Must be at least 1.']);
  assert.equal(await ui.sent(form.id), undefined, 'an entry that breaks the form cannot be submitted');
  await ui.type('Lifetime (days)', '45');
  const answer = await ui.submit(form.id);
  assert.deepEqual(answer, { data: { ticket: 'POMP-19', store: 'redis', platforms: ['win', 'mac', 'Linux'], ttl_days: 45 } });
  send('extension_ui_response', form.id, answer); // what the host sends for dialog/respond.data
  const done = await wait(0, f => f.type === 'prompt_result' && f.id === 'answer');
  assert.equal(done.status, 'completed', JSON.stringify(done));
  const seen = JSON.stringify(result ?? {});
  for (const part of ['User answers', '\\"store\\": \\"redis\\"', '\\"ttl_days\\": 45', '\\"Linux\\"', '\\"ticket\\": \\"POMP-19\\"']) assert.ok(seen.includes(part), `the tool result lacks ${part}: ${seen}`);
  await wait(0, f => f.type === 'session_settled');

  // Cancelling in the page answers the engine too: the ask call ends and the turn stops.
  step = 0; const start = frames.length;
  send('prompt', 'cancel', { message: 'Ask me again.' });
  const again = await wait(start, f => f.type === 'extension_ui_request' && f.method === 'form');
  await forward(again);
  await ui.page.click(CANCEL);
  await ui.page.waitForSelector(CARD, { hidden: true });
  const { requestId, ...cancelled } = await ui.sent(again.id);
  assert.deepEqual(cancelled, { cancelled: true });
  send('extension_ui_response', requestId, cancelled);
  const stopped = await wait(start, f => f.type === 'prompt_result' && f.id === 'cancel');
  assert.equal(stopped.status, 'aborted', JSON.stringify(stopped));
});
