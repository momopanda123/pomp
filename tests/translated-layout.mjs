// The chat page in every language at narrow widths: texts are the language's own and no control is cut or pushed out.
// node tests/translated-layout.mjs [code]     SHOT_DIR=<folder> keeps screenshots
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';
import { pathToFileURL } from 'node:url';
import { files, LOCALES, root } from './lib/texts.mjs';

const webui = path.join(root, 'src/Pomp.WebUI');
const puppeteer = createRequire(path.join(root, '.agents/webui/tools/package.json'))('puppeteer-core');
const { createServer } = await import(pathToFileURL(path.join(webui, 'node_modules/vite/dist/node/index.js')));
const temp = await mkdtemp(path.join(tmpdir(), 'pomp-translated-'));
const server = await createServer({ root: webui, cacheDir: path.join(temp, 'vite'), logLevel: 'error', server: { host: '127.0.0.1', port: 0 } });
const shots = process.env.SHOT_DIR || '';
const TABS = ['chat', 'work', 'agents', 'tools', 'remote', 'history', 'accounts'];
let browser;

/** Controls whose text is cut without an ellipsis, or that lie outside the page. */
const broken = () => {
  const found = []; const width = document.documentElement.clientWidth;
  if (document.documentElement.scrollWidth > width) found.push('the page scrolls sideways');
  for (const el of document.querySelectorAll('button, [role=tab], select, label, th, h2, h3, .ui-badge')) {
    if (!el.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true })) continue;
    const box = el.getBoundingClientRect(); if (!box.width || !box.height) continue;
    let scroller = el.parentElement; while (scroller && !/auto|scroll/.test(getComputedStyle(scroller).overflowX)) scroller = scroller.parentElement;
    const name = `${el.tagName.toLowerCase()} "${(el.innerText || el.getAttribute('aria-label') || '').trim().slice(0, 40)}"`;
    if (!scroller && (box.right > width + 1 || box.left < -1)) found.push(`${name} lies outside`);
    const style = getComputedStyle(el);
    if (el.tagName !== 'SELECT' && el.scrollWidth > el.clientWidth + 2 && style.overflowX !== 'visible' && style.textOverflow !== 'ellipsis' && !el.querySelector('*')) found.push(`${name} is cut`);
  }
  for (const text of document.querySelectorAll('.composer-bar .chip-text')) if (text.checkVisibility() && text.scrollWidth > text.clientWidth + 1 && text.clientWidth < 22 && !text.closest('.picker-model'))
    found.push(`the chip "${text.textContent}" has no room`);
  return [...new Set(found)];
};

try {
  if (shots) await mkdir(shots, { recursive: true });
  await server.listen();
  browser = await puppeteer.launch({ executablePath: process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
    headless: true, userDataDir: path.join(temp, 'edge'), args: ['--no-first-run', '--disable-background-networking'] });
  const page = await browser.newPage(); const errors = []; page.on('pageerror', e => errors.push(e.message));
  const id = key => `[data-testid="${key}"]`; const problems = [];
  const only = process.argv[2]; const codes = only ? [only] : ['en', ...LOCALES];
  for (const code of codes) for (const width of [360, 460]) {
    await page.setViewport({ width, height: 760 });
    await page.goto(`http://127.0.0.1:${server.httpServer.address().port}/?scenario=chat&locale=${code}&theme=dark&autosend=0&speed=3`);
    await page.waitForSelector(`${id('composer-input')}:enabled`, { visible: true, timeout: 20000 });
    await page.waitForFunction(lang => document.documentElement.lang === lang, { timeout: 8000 }, code);
    for (const tab of TABS) {
      await page.$eval(id(`tab-${tab}`), el => el.click());
      await page.waitForFunction(sel => document.querySelector(sel)?.getAttribute('aria-selected') === 'true', { timeout: 8000 }, id(`tab-${tab}`));
      await new Promise(done => setTimeout(done, 400));
      for (const what of await page.evaluate(broken)) problems.push(`${code} ${width}px ${tab}: ${what}`);
      if (shots) await page.screenshot({ path: path.join(shots, `${code}-${width}-${tab}.png`) });
    }
    if (code !== 'en') {
      const table = JSON.parse(await readFile(files.web(code), 'utf8'));
      assert.equal(await page.$eval(id('tab-history'), el => el.getAttribute('title') || el.innerText.trim()).then(text => text.startsWith(table['tab.history'])), true, `${code} does not show its own texts`);
    }
  }
  assert.deepEqual(errors, []);
  assert.equal(problems.length, 0, `${problems.length} problems\n${problems.slice(0, 120).join('\n')}`);
  console.log(`PASS: ${codes.length} languages at 360 and 460 px.`);
} finally {
  await browser?.close(); await server.close();
  await rm(temp, { recursive: true, force: true, maxRetries: 5 }).catch(() => {});
}
