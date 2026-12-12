// Called by tests/chat-usage.mjs. Exercises the actual compact meter, not a slash result or the Accounts screen.
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import path from 'node:path';

export async function checkBottomMeter(page, auditDir) {
  const meter = '[data-testid="quota-meter"]', open = `${meter} [data-testid="quota-open"]`, rows = `${open} [data-testid="quota-limit"]`;
  const frame = () => page.evaluate(() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done))));
  const send = async (provider, model, usage) => { await page.evaluate((p, m, u) => window.fixture.report(p, m, u), provider, model, usage); await frame(); };
  const values = () => page.$$eval(`${rows} .meter-value`, els => els.map(e => e.textContent));
  const time = Date.now(), fetchedAt = new Date(time).toISOString();
  const show = (p, limits, extra = {}) => send(p, 'model-a', { fetchedAt, reports: [{ provider: p, limits }], ...extra });
  const barCount = () => page.$$eval(`${rows} .usage-bar`, els => els.length);

  const preference = async (remaining, locale = 'en-US') => {
    await page.evaluate((loc, mode) => window.fixture.locale(loc, mode), locale, remaining);
    await frame();
  };
  const detail = `${meter} [data-testid="quota-popover"]`;
  const gauge = selector => page.$eval(`${selector} .usage-fill`, fill => ({
    percent: parseFloat(fill.style.width), color: getComputedStyle(fill).backgroundColor,
  }));
  await show('openai-codex', [{ label: 'Weekly', usedFraction: 0.875, status: 'warning' }]);
  await page.click(open); await page.waitForSelector(`${detail} [role="progressbar"]`);
  const requestCount = () => page.evaluate(() => window.fixture.requests());
  const before = await requestCount(), compact = await gauge(rows), expanded = await gauge(detail);
  assert.equal(compact.percent, 87.5); assert.equal(expanded.percent, 87.5);
  for (const [mode, locale, label, percent] of [
    [true, 'en-US', '12% left', 12.5], [true, 'ko-KR', '12% 남음', 12.5],
    [false, 'ko-KR', '88%', 87.5], [true, 'en-US', '12% left', 12.5], [undefined, 'en-US', '88%', 87.5],
  ]) {
    await preference(mode, locale);
    assert.deepEqual(await values(), [label]);
    assert.equal(await page.$eval(`${detail} .usage-value`, e => e.textContent), label);
    const accessible = await page.$eval(`${detail} [role="progressbar"]`, e =>
      ['aria-valuenow', 'aria-valuetext', 'aria-label'].map(key => e.getAttribute(key)));
    const suffix = locale === 'ko-KR' ? (mode ? '잔여량' : '사용량') : (mode ? 'remaining quota' : 'usage');
    assert.deepEqual(accessible.slice(0, 2), [String(percent), label]);
    assert.ok(accessible[2]?.endsWith(` ${suffix}`), `unexpected progressbar label: ${accessible[2]}`);
    assert.equal(await page.$eval(`${detail} [data-status]`, e => e.dataset.status), 'warning');
    assert.deepEqual(await gauge(rows), { percent, color: compact.color });
    assert.deepEqual(await gauge(detail), { percent, color: expanded.color });
  }
  assert.equal(await requestCount(), before, 'changing display mode must reuse the retained measurement');
  await page.keyboard.press('Escape');
  await preference(true);
  for (const [usedFraction, expected] of [[0, '100% left'], [1, '0% left'], [0.375, '62% left']]) {
    await show('openai-codex', [{ label: 'Weekly', usedFraction, status: 'ok' }]);
    assert.deepEqual(await values(), [expected]); assert.equal((await gauge(rows)).percent, (1 - usedFraction) * 100);
  }
  await show('openai-codex', [{ label: 'Weekly', status: 'unknown' }]);
  assert.doesNotMatch((await values()).join(' '), /%/); assert.equal(await barCount(), 0);
  await show('venice', [{ label: 'USD balance', remaining: -2.5, unit: 'usd', status: 'ok' }]);
  assert.deepEqual(await values(), ['-2.5 USD left']); assert.equal(await barCount(), 0, 'no denominator: never invent a progress bar');
  await preference(false);
  await show('charm-hyper', [{ label: 'Balance', remaining: 0, unit: 'credits', status: 'unknown' }]);
  assert.deepEqual(await values(), ['0 credits left']);
  await show('cursor', [{ label: 'Spend', used: 0.26, unit: 'usd', status: 'unknown' }]);
  assert.match((await values())[0], /0\.26 USD/i); assert.equal(await barCount(), 0);
  await show('github-copilot', [{ label: 'Completions', unlimited: true, status: 'ok' }]);
  assert.deepEqual(await values(), ['Unlimited']); assert.equal(await barCount(), 0);
  for (const [provider, resetLabel, event] of [['umans', 'tick', 'Replenishment'], ['synthetic', 'regen', 'Replenishment'], ['kiro', 'expires', 'Expiry']]) {
    await show(provider, [{ label: 'Quota', resetLabel, resetsAt: new Date(time - 1800000).toISOString(), usedFraction: 0.625, status: 'warning' }]);
    assert.deepEqual(await values(), ['63%'], `${provider}: a partial refill or expiry is not a full reset`);
    await page.click(open); await page.waitForSelector('[data-testid="quota-popover"] .usage-reset');
    assert.match(await page.$eval('[data-testid="quota-popover"] .usage-reset', e => e.textContent), new RegExp(event)); await page.keyboard.press('Escape');
  }
  for (const [fraction, used, left] of [[0, '0%', '100%'], [0.001, '<1%', '>99%'], [0.145, '15%', '85%'],
    [0.375, '38%', '62%'], [0.99999, '>99%', '<1%'], [1, '100%', '0%']]) {
    await show('google-ai-ultra', [{ label: 'Allowance', modelId: 'model-a', usedFraction: fraction, status: 'ok' }]);
    assert.deepEqual(await values(), [used]);
    await preference(true, 'ko-KR');
    assert.deepEqual(await values(), [`${left} 남음`]);
    await preference(false);
  }
  const deadline = new Date(time - 60_000).toISOString();
  for (const [observedAt, expected] of [[time - 120_000, '0%'], [time, '64%']]) {
    await send('cline-pass', 'model-a', { fetchedAt, reports: [{ provider: 'cline-pass', fetchedAt: new Date(observedAt).toISOString(), limits: [{ label: 'Weekly', resetsAt: deadline, usedFraction: 0.64, status: 'ok' }] }] });
    assert.deepEqual(await values(), [expected], 'only a full reset AFTER the observation clears the measured value');
    await preference(true);
    assert.deepEqual(await values(), [observedAt < Date.parse(deadline) ? '100% left' : '36% left']);
    await preference(false);
  }
  await show('anthropic', [{ label: 'Weekly', usedFraction: 0.83, status: 'warning' }], { error: 'Network unavailable' });
  assert.deepEqual(await values(), ['83%']); assert.ok(await page.$(`${meter} [aria-label*="previous usage"]`), 'old data after a failure must be marked stale');
  await send('google', 'model-a', { fetchedAt, reports: [], unreportedProviders: ['google-ai-ultra', 'google-ai-ultra'] });
  assert.deepEqual(await values(), []); await page.click(`${meter} [data-testid="quota-next"]`); await frame();
  assert.match(await page.$eval(`${meter} .quota-slide`, el => el.innerText), /Google AI Ultra[\s\S]*No usage returned/);
  const shared = usedFraction => ({ label: 'Weekly', usedFraction, status: 'ok' });
  // A refresh replaces the windows. Do not carry a short one into a weekly-only report,
  // or hide a genuine 0% window when another plan reports it.
  const refresh = `${meter} [data-testid="quota-refresh"]`;
  for (const provider of ['openai-codex', 'anthropic', 'kimi-code', 'kimi-code-global', 'zai']) {
    const short = { label: '1 hour', window: '1h', usedFraction: 0, status: 'ok' };
    const week = { ...shared(0.93), window: '7 days' };
    await show(provider, [{ ...week, usedFraction: 0.92 }, short]);
    for (const includeHour of [false, false, true, false]) {
      const previous = await requestCount();
      await page.click(refresh);
      await page.waitForSelector(`${refresh}:disabled`);
      assert.equal(await requestCount(), previous + 1);
      await show(provider, includeHour ? [short, week] : [week]);
      await page.waitForSelector(`${refresh}:enabled`);
      const visible = await page.$$eval(rows, els => els.map(el => [el.querySelector('.meter-name').textContent, el.querySelector('.meter-value').textContent]));
      assert.deepEqual(visible, includeHour ? [['Weekly', '93%'], ['1 h', '0%']] : [['Weekly', '93%']], provider);
    }
  }
  await send('openai-codex', 'model-a', { fetchedAt, reports: [{ provider: 'openai-codex', account: 'first', limits: [shared(0.1)] }, { provider: 'openai-codex', account: 'second', limits: [shared(0.45)] }] });
  assert.deepEqual(await values(), ['10%', '45%']);
  assert.deepEqual(await page.$$eval(`${rows} .meter-name`, els => els.map(e => e.textContent)), ['Weekly · first', 'Weekly · second']);
  console.log('PASS bottom meter: signed/zero balances, uncapped spend, unlimited, partial refill/expiry, fractional quota, stale/unreported accounts, separate accounts.');
  if (!auditDir) return;

  const read = async file => JSON.parse((await readFile(path.join(auditDir, file), 'utf8')).replace(/^\uFEFF/, ''));
  const native = await read('ultra-host.json');
  assert.deepEqual(native.reports.map(r => r.provider), ['google-ai-ultra']);
  for (const model of ['gemini-3.5-flash-lite', 'gemini-4-carbon', 'gemini-4-hydrogen', 'gemini-4-neon']) {
    await send('google-ai-ultra', model, native);
    assert.deepEqual(await values(), ['38%'], model);
    assert.equal(await page.$eval(`${rows} .meter-name`, e => e.textContent), 'Monthly');
    assert.equal(await barCount(), 1);
  }
  const inputBox = await (await page.$('[data-testid="composer-input"]')).boundingBox();
  const meterBox = await (await page.$(meter)).boundingBox(); assert.ok(meterBox.y >= inputBox.y + inputBox.height);
  await page.evaluate(() => window.fixture.locale('ko-KR')); await frame();
  assert.deepEqual(await values(), ['38%']);
  assert.equal(await page.$eval(`${rows} .meter-name`, e => e.textContent), '월간');
  assert.equal(await page.$eval(`${meter} [data-testid="quota-refresh"]`, e => e.getAttribute('aria-label')), '사용량 새로 고침');
  await (await page.$('.composer')).screenshot({ path: path.join(auditDir, 'ultra-bottom-meter.png') });
  await preference(true, 'ko-KR');
  assert.deepEqual(await values(), ['62% 남음']);
  await (await page.$('.composer')).screenshot({ path: path.join(auditDir, 'ultra-remaining-meter.png') });
  await send('google-ai-ultra', 'gemini-4-neon', { fetchedAt, unreportedProviders: ['google-ai-ultra'], reports: [] });
  assert.match(await page.$eval(`${meter} .quota-slide`, e => e.innerText), /이번 조회에서 이 공급자의 사용량을 받지 못했어요/);
  assert.deepEqual(await values(), []);
  await send('google-ai-ultra', 'gemini-4-neon', { fetchedAt, unreportedProviders: ['google-ai-ultra'], reauthProviders: ['google-ai-ultra'], reports: [] });
  assert.match(await page.$eval(`${meter} .quota-slide`, e => e.innerText), /다시 로그인 필요/);
  assert.equal(await barCount(), 0);
  await page.evaluate(() => window.fixture.locale('en-US')); await frame();
  // Independent oracle on the native provider responses, before C# normalization. A report may be older than today;
  // only a full reset clears its gauge. The popover must preserve EVERY limit, not just the ones fitting the compact row.
  const retryHost = await read('retry-host.json');
  await send('google', 'fixture-model', retryHost);
  await page.click(open);
  const retryValues = await page.$$eval(`${meter} [data-testid="quota-popover"] [data-testid="usage-value"]`, els => els.map(e => e.textContent));
  assert.deepEqual(retryValues, retryHost.reports.flatMap(r => r.limits.map(l => l.status === 'ok' ? 'No recorded limit' : Date.parse(l.resetsAt) <= Date.now() ? 'Retry available' : 'Temporarily limited')));
  assert.equal(await barCount(), 0); await page.keyboard.press('Escape');
  console.log('PASS native stored-key + OAuth retry refusals: availability only, never 0% / 100% account usage.');
  const actualAdapters = await read('adapter-reports.json'), hostAdapters = await read('adapter-host.json');
  const expected = ({ amount: a, status, window: w, notes }, observedAt) => {
    const ratio = a.usedFraction ?? (a.limit > 0 && a.used != null ? a.used / a.limit : a.remainingFraction != null ? 1 - a.remainingFraction : a.unit === 'percent' && a.used != null ? a.used / 100 : undefined);
    if (ratio != null) {
      const p = w?.resetsAt <= Date.now() && w.resetsAt > observedAt && !w.resetLabel ? 0 : Math.min(100, Math.max(0, ratio * 100));
      const v = Math.round(p);
      return v === 0 && p > 0 ? '<1%' : v === 100 && p < 100 ? '>99%' : `${v}%`;
    }
    if (notes?.includes('Unlimited')) return 'Unlimited';
    const unit = a.unit === 'usd' ? ' USD' : a.unit && a.unit !== 'unknown' ? ` ${a.unit}` : '';
    const amount = n => n.toLocaleString('en-US', { maximumSignificantDigits: 9 }) + unit;
    if (a.remaining != null) return `${amount(a.remaining)} left`;
    if (a.used != null) return `${amount(a.used)} used`;
    if (a.limit != null) return `Limit: ${amount(a.limit)}`;
    return ({ ok: 'OK', warning: 'Warning', exhausted: 'Exhausted' })[status] ?? 'Unknown';
  };
  for (const { adapter, report: raw } of actualAdapters) {
    const reports = hostAdapters.reports.filter(r => r.provider === adapter);
    await send(adapter, 'unlisted-model', { ...hostAdapters, reports });
    const expectedValues = raw.limits.map(limit => expected(limit, raw.fetchedAt)).sort();
    if (!expectedValues.length) {
      assert.deepEqual(await values(), []);
      assert.match(await page.$eval(`${meter} .quota-slide`, e => e.innerText), /No usage returned/, adapter);
      continue;
    }
    const compact = await values(); assert.ok(compact.length && compact.every(v => expectedValues.includes(v)), `${adapter}: bottom row ${compact}, expected ${expectedValues}`);
    await page.click(open);
    assert.deepEqual((await page.$$eval(`${meter} [data-testid="quota-popover"] [data-testid="usage-value"]`, els => els.map(e => e.textContent))).sort(), expectedValues, `${adapter}: every provider value`);
    await page.keyboard.press('Escape');
  }
  console.log(`PASS ${actualAdapters.length} real provider adapter outputs -> production C# parser -> bottom GUI and details.`);
  const providers = await read('providers.json'); assert.ok(providers.some(row => row.id === 'google-ai-ultra'));
  assert.equal(new Set(providers.map(p => p.id)).size, providers.length);
  // This covers provider selection and absence of cross-provider data for each catalog route. It is not an upstream service test.
  // Native adapters are exercised separately with their own provider responses; this loop only supplies the GUI boundary.
  const result = await page.evaluate(async (catalog) => {
    const failures = []; let withQuota = 0, withoutQuota = 0;
    for (const [i, row] of catalog.entries()) {
      const id = row.usageProvider || row.id, ratio = ((i % 87) + 1) / 100;
      const other = id === 'openai-codex' ? 'google-ai-ultra' : 'openai-codex';
      const present = row.mode === 'adapter';
      const reports = [{ provider: other, limits: [{ label: 'Unrelated cap', usedFraction: 0.98, status: 'warning' }] }];
      if (present) reports.push({ provider: id, limits: [{ label: 'Measured cap', usedFraction: ratio, status: 'ok' }] });
      window.fixture.report(id, 'audit-model', { fetchedAt: new Date().toISOString(), reports });
      await new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)));
      const slide = document.querySelector('[data-testid="quota-meter"] .quota-slide');
      const number = slide?.querySelector('.meter-value')?.textContent;
      if (slide?.dataset.provider !== id || (present ? number !== `${Math.round(ratio * 100)}%` : number != null || !slide?.textContent.includes('No usage data'))) failures.push(row.id);
      if (present) withQuota++; else withoutQuota++;
    }
    return { failures, withQuota, withoutQuota };
  }, providers);
  assert.deepEqual(result.failures, []);
  console.log(`PASS native Ultra -> C# -> bottom GUI: four models 38%. Catalog GUI routing ${providers.length}/${providers.length}: queried quota ${result.withQuota}, no polled quota ${result.withoutQuota}.`);
}
