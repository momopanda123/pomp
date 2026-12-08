// node --test tests/extended-context.mjs — no model request, no real profile, no restart.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once, EventEmitter } from 'node:events';
import { access, mkdir, mkdtemp, readFile, rename, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { setTimeout as delay } from 'node:timers/promises';

test('the active GPT model gains and releases its extended window through the watched POMP overlay', async t => {
  const version = (await readFile('engines/omp/engine.props', 'utf8')).match(/<PompOmpVersion>([^<]+)/)[1];
  const engine = process.env.POMP_TEST_ENGINE ?? resolve('artifacts/engines/omp', version, 'omp.exe');
  await access(engine);
  const root = await mkdtemp(join(tmpdir(), 'pomp-extended-context-'));
  const env = Object.fromEntries(['PATH', 'SystemRoot', 'ComSpec', 'PATHEXT', 'TEMP', 'TMP'].filter(k => process.env[k]).map(k => [k, process.env[k]]));
  for (const [key, dir] of Object.entries({ HOME:'home', USERPROFILE:'home', LOCALAPPDATA:'local', APPDATA:'app', XDG_DATA_HOME:'data', XDG_CONFIG_HOME:'config', XDG_CACHE_HOME:'cache', XDG_STATE_HOME:'state', OMP_AGENT_DIR:'agent', PI_CODING_AGENT_DIR:'agent', PI_NATIVE_CACHE_DIR:'native' })) {
    env[key] = join(root, dir); await mkdir(env[key], { recursive: true });
  }
  Object.assign(env, { OMP_SKIP_SETUP:'1', OPENAI_API_KEY:'unused-test-key', PI_NO_TITLE:'1', PI_AUTO_QA:'0', PI_AUTO_QA_PUSH:'0' });
  const overlay = join(root, 'pomp-overlay.yml');
  async function apply(enabled) {
    await writeFile(overlay + '.tmp', `extendedContext: ${enabled}\ntask:\n  maxRecursionDepth: 1\n`);
    await rename(overlay + '.tmp', overlay);
  }
  await apply(false);
  // Use the pinned offline catalogue: this model advertises both a standard and an extended capacity.
  const modelKey = 'openai/gpt-5.6-terra';
  const child = spawn(engine, ['--mode','rpc-ui','--config',overlay,'--model',modelKey,'--offline','--no-session','--no-extensions','--no-skills','--no-rules','--no-context-files'], { cwd:root, env, windowsHide:true });
  const closed = once(child, 'close');
  t.after(async () => {
    child.stdin.end(); const stop = setTimeout(() => child.kill(), 2000);
    try { await closed; } finally { clearTimeout(stop); await rm(root, { recursive:true, force:true, maxRetries:3 }); }
  });
  const events = new EventEmitter(); let ready = false, ended = false, stderr = '', reply, id = 0;
  child.stderr.on('data', data => { stderr = (stderr + data).slice(-2000); });
  createInterface({ input: child.stdout }).on('line', line => {
    const frame = JSON.parse(line);
    if (frame.type === 'ready') ready = true;
    if (frame.type === 'response' && frame.id === String(id)) reply = frame;
    events.emit('change');
  });
  child.once('close', () => { ended = true; events.emit('change'); });
  async function until(predicate) {
    const signal = AbortSignal.timeout(20000);
    while (!predicate()) {
      if (ended) throw new Error(`Engine exited: ${stderr}`);
      await once(events, 'change', { signal });
    }
  }
  async function command(type, args = {}) {
    reply = undefined; child.stdin.write(JSON.stringify({ id: String(++id), type, ...args }) + '\n');
    await until(() => reply); assert.equal(reply.success, true, JSON.stringify(reply)); return reply.data;
  }
  let originalSession;
  async function window() {
    const { model, contextUsage, sessionId } = await command('get_state');
    assert.ok(sessionId);
    originalSession ??= sessionId;
    assert.equal(sessionId, originalSession);
    assert.equal(`${model.provider}/${model.id}`, modelKey);
    if (contextUsage) assert.equal(contextUsage.contextWindow, model.contextWindow);
    return model.contextWindow;
  }
  await until(() => ready); await command('negotiate_protocol', { protocolVersion:2 });
  const standard = await window(); assert.ok(Number.isSafeInteger(standard) && standard > 0);
  for (const enabled of [true, false]) {
    await apply(enabled);
    const deadline = Date.now() + 10000;
    for (;;) {
      const observed = await window();
      if (enabled ? observed > standard : observed === standard) break;
      assert.ok(Date.now() < deadline, `extendedContext=${enabled}; standard window ${standard}, engine still reports ${observed}`);
      await delay(200);
    }
  }
});
