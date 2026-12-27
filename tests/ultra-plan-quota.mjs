// node --test tests/ultra-plan-quota.mjs — the installed omp with POMP's quota reader (extensions/google-ai-ultra-usage.ts), synthetic OAuth, loopback HTTP only.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { createServer } from 'node:http';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { findOmpEngine } from './lib/omp-engine.mjs';

const provider = 'google-ai-ultra';
const quotaPath = '/v1alpha:getUsagePerUserQuota';
const access = 'unused-fake-ultra-access', refresh = 'unused-fake-ultra-refresh', brokerToken = 'unused-fake-broker-token';
const accountId = 'ultra-fixture', email = 'ultra@example.invalid';
const brokerProvider = 'openai-codex', brokerAccount = 'broker-fixture';
const scope = 'https://www.googleapis.com/auth/generative-language.peruserquota';
const reset = '2031-02-01T08:00:00Z';

// Never forward credentials or network configuration from the user's environment.
async function run(engine, args, cwd, env, input = '') {
  const child = spawn(engine, args, { cwd, env, windowsHide: true, timeout: 20000, stdio: 'pipe' });
  const closed = once(child, 'close');
  let stdout = '', stderr = '';
  child.stdout.on('data', c => stdout += c);
  child.stderr.on('data', c => stderr += c);
  child.stdin.end(input);
  const [code, signal] = await closed;
  return { code, stdout, stderr, detail: `${args.join(' ')}: ${signal ?? ''} ${stderr.slice(-2000)}` };
}

/** The broker without accounts POMP gives omp after the real one did not answer (ProviderSetup.ReadLocalUsageAsync). */
function noBroker() {
  const now = Date.now();
  const document = { generation: 1, generatedAt: now, serverNowMs: now, credentials: [], reports: [], disabled: [], refresher: { enabled: false, intervalMs: 60000, skewMs: 0, nextSweepInMs: 60000 } };
  return { OMP_AUTH_BROKER_URL: `data:application/json,${encodeURIComponent(JSON.stringify(document))}#`, OMP_AUTH_BROKER_TOKEN: 'none', OMP_AUTH_BROKER_SNAPSHOT_TTL_MS: '0' };
}

test('omp reads Google AI Ultra plan quota, without generation, from the local OAuth account', async t => {
  const engine = findOmpEngine();
  const root = await mkdtemp(join(tmpdir(), 'pomp-ultra-'));
  t.after(() => rm(root, { recursive: true, force: true, maxRetries: 4 }));
  const requests = [], unexpected = [], brokerPaths = [];
  let mode;
  const server = createServer((req, res) => {
    const json = (body, status = 200) => res.writeHead(status, { 'content-type': 'application/json' }).end(JSON.stringify(body));
    const host = `127.0.0.1:${server.address().port}`;
    if (req.headers.host === host && req.method === 'GET') {
      if (req.url === quotaPath && req.headers.authorization === `Bearer ${access}`) {
        requests.push(req.url);
        if (mode === 'malformed') return res.writeHead(200, { 'content-type': 'application/json' }).end('{');
        if (mode === 'denied') return json({ error: { code: 403 } }, 403);
        if (mode === 'outage') return json({}, 503);
        if (mode === 'empty') return json({ resetTime: reset });
        if (mode === 'invalid') return json({ remainingPercentage: '0' });
        const remainingPercentage = mode === 'exhausted' ? 0 : mode === 'unused' ? 100 : 62.5;
        return json({ remainingPercentage, resetTime: reset, modelUsages: [
          { modelId: 'gemini-4-neon', usedPercentage: 80 }, { modelId: 'gemini-4-carbon', usedPercentage: 20 },
        ] });
      }
      if (mode.startsWith('hybrid') && req.headers.authorization === `Bearer ${brokerToken}`) {
        const path = new URL(req.url, `http://${host}`).pathname;
        brokerPaths.push(path);
        const now = Date.now();
        const remote = { id: 3, provider: brokerProvider, identityKey: null, rotatesInMs: null,
          credential: { type: 'oauth', access: 'unused-fake-remote-access', refresh: '__remote__', expires: now + 3600000, accountId: brokerAccount } };
        const snapshot = { generation: 1, generatedAt: now, serverNowMs: now, credentials: [remote],
          refresher: { enabled: false, intervalMs: 60000, skewMs: 0, nextSweepInMs: 60000 } };
        if (path === '/v1/snapshot') return json(snapshot);
        if (path === '/v1/snapshot/stream') {
          res.writeHead(200, { 'content-type': 'text/event-stream' });
          res.write(`data: ${JSON.stringify({ ...snapshot, kind: 'snapshot' })}\n\n`);
          return;
        }
        if (path === '/v1/usage') {
          if (mode === 'hybrid-outage') return json({ error: 'unavailable' }, 503);
          return json({ generatedAt: now, reports: [{ provider: brokerProvider, fetchedAt: now, metadata: { accountId: brokerAccount },
            limits: [{ id: 'weekly', label: 'Weekly', scope: { provider: brokerProvider, accountId: brokerAccount }, amount: { unit: 'percent', usedFraction: 0.2 } }] }] });
        }
        if (path === '/v1/credentials/disabled') return json({ generatedAt: now, disabled: [] });
      }
    }
    unexpected.push(`${req.method} ${req.url}`);
    return json({}, 403);
  });
  // Refuse proxy tunneling as well: no forwarding, DNS resolution or non-loopback connection.
  server.on('connect', (req, sock) => { unexpected.push(`CONNECT ${req.url}`); sock.destroy(); });
  server.listen(0, '127.0.0.1'); await once(server, 'listening');
  t.after(async () => { server.closeAllConnections(); await new Promise(done => server.close(done)); });
  const origin = `http://127.0.0.1:${server.address().port}`;

  for (const scenario of ['missing', 'success', 'exhausted', 'unused', 'malformed', 'denied', 'outage', 'empty', 'invalid', 'hybrid', 'hybrid-outage']) await t.test(scenario, async () => {
    mode = scenario; requests.length = 0; unexpected.length = 0; brokerPaths.length = 0;
    const cwd = join(root, scenario, 'workspace'); await mkdir(cwd, { recursive: true });
    const env = Object.fromEntries(['PATH', 'SystemRoot', 'ComSpec', 'PATHEXT'].filter(k => process.env[k]).map(k => [k, process.env[k]]));
    for (const [key, dir] of Object.entries({ HOME: 'home', USERPROFILE: 'home', APPDATA: 'app', LOCALAPPDATA: 'local', XDG_DATA_HOME: 'data', XDG_CONFIG_HOME: 'config', XDG_CACHE_HOME: 'cache', XDG_STATE_HOME: 'state', OMP_AGENT_DIR: 'agent', PI_CODING_AGENT_DIR: 'agent', TEMP: 'temp', TMP: 'temp' })) {
      env[key] = join(root, scenario, dir); await mkdir(env[key], { recursive: true });
    }
    Object.assign(env, { PI_NATIVE_CACHE_DIR: join(root, 'native'), OMP_AUTH_ENCRYPT: '0', OMP_SKIP_SETUP: '1', PI_AUTO_QA: '0', PI_AUTO_QA_PUSH: '0',
      // Turn off the unrelated Codex client-version registry lookup during catalog initialization.
      PI_AI_CODEX_CLIENT_VERSION: '0.1.0', HTTP_PROXY: origin, HTTPS_PROXY: origin, ALL_PROXY: origin, NO_PROXY: '127.0.0.1,localhost',
      OMP_DAEMON_DIR: join(root, scenario, 'daemon') });
    // A real provider baseUrl override. The quota reader takes its origin only, not its path.
    await writeFile(join(env.PI_CODING_AGENT_DIR, 'models.yml'), `providers:\n  ${provider}:\n    baseUrl: ${origin}/v1beta\n`);
    if (scenario !== 'missing') {
      const credential = { type: 'oauth', access, refresh, expires: Date.now() + 3600000, scope, accountId, email };
      const imported = await run(engine, ['auth', 'import', '-'], cwd, env, JSON.stringify({ version: 1, credentials: [{ provider, credential }] }));
      assert.equal(imported.code, 0, imported.detail);
    }
    if (scenario.startsWith('hybrid')) Object.assign(env, { OMP_AUTH_BROKER_URL: origin, OMP_AUTH_BROKER_TOKEN: brokerToken, OMP_AUTH_BROKER_SNAPSHOT_TTL_MS: '0' });
    const command = ['usage', '--json', '-e', resolve('src/Pomp.OmpExtension/extensions/google-ai-ultra-usage.ts')];
    let usage = await run(engine, command, cwd, env);
    // A configured broker that cannot report usage fails the whole command. POMP then asks again for the accounts of this PC alone.
    if (scenario === 'hybrid-outage') {
      assert.equal(usage.code, 1, usage.detail);
      assert.match(usage.stderr, /auth broker did not answer/);
      for (const secret of [access, refresh, brokerToken]) assert.ok(!(usage.stdout + usage.stderr).includes(secret), 'no credentials in the failure');
      assert.ok(brokerPaths.includes('/v1/usage'), 'broker queried');
      assert.deepEqual(requests, []);
      usage = await run(engine, command, cwd, { ...env, ...noBroker() });
    }
    assert.deepEqual(unexpected, [], 'unexpected network requests');
    assert.equal(usage.code, 0, usage.detail);
    const raw = usage.stdout;
    assert.deepEqual(requests, scenario === 'missing' ? [] : [quotaPath], 'one account-wide quota request, no per-model probes');
    for (const secret of [access, refresh, brokerToken]) assert.ok(!raw.includes(secret), 'no credentials in raw report');
    const { generatedAt, reports, accountsWithoutUsage, disabledCredentials } = JSON.parse(raw);
    assert.ok(generatedAt > 0);
    assert.deepEqual(disabledCredentials, []);
    if (['missing', 'denied', 'outage', 'empty', 'invalid', 'malformed'].includes(scenario)) {
      assert.deepEqual(reports, []);
      assert.deepEqual(accountsWithoutUsage.map(a => [a.provider, a.accountId]), scenario === 'missing' ? [] : [[provider, accountId]]);
      if (scenario !== 'missing') assert.equal(accountsWithoutUsage[0].usageAuthRejected, scenario === 'denied' ? 403 : undefined);
      return;
    }
    assert.deepEqual(accountsWithoutUsage, []);
    assert.deepEqual(reports.map(r => r.provider).sort(), scenario === 'hybrid' ? [provider, brokerProvider].sort() : [provider]);
    if (scenario === 'hybrid') assert.equal(reports.find(r => r.provider === brokerProvider).limits[0].amount.usedFraction, 0.2);
    const { limits, metadata } = reports.find(r => r.provider === provider);
    assert.equal(metadata.accountId, accountId);
    assert.equal(metadata.email, email);
    assert.equal(limits.length, 1, 'per-model usage shares are not quota windows');
    const [limit] = limits;
    assert.equal(limit.scope.provider, provider);
    assert.equal(limit.scope.accountId, accountId);
    assert.equal(limit.scope.shared, true);
    assert.equal(limit.scope.modelId, undefined);
    assert.equal(limit.window.id, 'monthly');
    assert.equal(limit.window.resetsAt, Date.parse(reset));
    const used = scenario === 'exhausted' ? 1 : scenario === 'unused' ? 0 : 0.375;
    assert.equal(limit.amount.usedFraction, used);
    assert.equal(limit.amount.remainingFraction, 1 - used);
    assert.equal(limit.status, used === 1 ? 'exhausted' : 'ok');
    if (scenario === 'hybrid') assert.ok(brokerPaths.includes('/v1/usage'), 'broker queried, but Ultra came from the local device');
    if (scenario === 'success' && process.env.POMP_ULTRA_QUOTA_CAPTURE) {
      const path = resolve(process.env.POMP_ULTRA_QUOTA_CAPTURE);
      await mkdir(dirname(path), { recursive: true }); await writeFile(path, raw);
    }
  });
});
