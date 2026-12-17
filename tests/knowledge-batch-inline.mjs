// node --test tests/knowledge-batch-inline.mjs — real bundled RPC engine, private profile, loopback only.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import { once, EventEmitter } from 'node:events';
import { access, mkdir, mkdtemp, readFile, rm } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { createInterface } from 'node:readline';

test('knowledge waits for a one-shot disclosure decision and batches pin the exact model and endpoint', { timeout: 90000 }, async t => {
  const version = (await readFile('engines/omp/engine.props', 'utf8')).match(/<PompOmpVersion>([^<]+)/)[1];
  const engine = process.env.POMP_TEST_ENGINE ?? resolve('artifacts/engines/omp', version, 'omp.exe');
  await access(engine);
  const root = await mkdtemp(join(tmpdir(), 'pomp-summary-'));
  const cwd = join(root, 'workspace'); await mkdir(cwd);
  const env = Object.fromEntries(['PATH', 'SystemRoot', 'ComSpec', 'PATHEXT', 'TEMP', 'TMP'].filter(k => process.env[k]).map(k => [k, process.env[k]]));
  for (const [key, dir] of Object.entries({ HOME: 'home', USERPROFILE: 'home', APPDATA: 'app', LOCALAPPDATA: 'local', XDG_DATA_HOME: 'data', XDG_CONFIG_HOME: 'config', XDG_CACHE_HOME: 'cache', XDG_STATE_HOME: 'state', OMP_AGENT_DIR: 'agent', PI_CODING_AGENT_DIR: 'agent', PI_NATIVE_CACHE_DIR: 'native', POMP_STATE_DIR: 'pomp' })) {
    env[key] = join(root, dir); await mkdir(env[key], { recursive: true });
  }
  const events = new EventEmitter();
  const received = [], unexpectedRoutes = [];
  const server = createServer(async (req, res) => {
    if (req.url === '/v1/models') return res.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify({
      data: ['chat', 'summary'].map(id => ({ id, context_length: 128000, max_output_tokens: 4096, reasoning: true })),
    }));
    if (req.method !== 'POST' || req.url !== '/v1/chat/completions') {
      if (req.method === 'POST' && /completions|responses|messages/.test(req.url)) unexpectedRoutes.push(req.url);
      return res.writeHead(404).end();
    }
    let body = ''; for await (const chunk of req) body += chunk;
    const data = JSON.parse(body); received.push(data);
    res.writeHead(200, { 'content-type': 'text/event-stream' });
    const send = (delta, finish_reason) => res.write(`data: ${JSON.stringify({ id: 'note', model: data.model, object: 'chat.completion.chunk', choices: [{ index: 0, delta, finish_reason }] })}\n\n`);
    send({ role: 'assistant', content: 'Compact notes.' }, null);
    if (body.includes('HOLD_NOTE')) {
      res.once('close', () => events.emit('aborted'));
      events.emit('started');
      return;
    }
    send({}, body.includes('CUT_NOTE') ? 'length' : 'stop');
    res.end('data: [DONE]\n\n');
  });
  server.listen(0, '127.0.0.1'); await once(server, 'listening');
  const address = `http://127.0.0.1:${server.address().port}`;
  const serverHash = (url, api = 'openai-completions') => createHash('sha256').update(`${url}\n${api}`).digest('hex');
  Object.assign(env, { OMP_SKIP_SETUP: '1', PI_NO_TITLE: '1', PI_AUTO_QA: '0', PI_AUTO_QA_PUSH: '0', POMP_HOST: '1', POMP_VERIFY_GATE: '0',
    POMP_LOCAL_MODELS: JSON.stringify([{ id: 'local-proof', name: 'Loopback', address: address + '/' }]) });
  const child = spawn(engine, ['--mode', 'rpc-ui', '--cwd', cwd, '--no-session', '--no-extensions', '--no-skills', '--no-rules', '--no-context-files',
    '-e', resolve('src/Pomp.OmpExtension'), '-e', resolve('tests/knowledge-batch-inline-delay.ts'), '--model', 'local-proof/chat'], { cwd, env, windowsHide: true, stdio: 'pipe' });
  const closed = once(child, 'close');
  t.after(async () => {
    child.stdin.end();
    const timer = setTimeout(() => child.kill(), 3000);
    try { await closed; } finally {
      clearTimeout(timer); server.closeAllConnections(); await new Promise(done => server.close(done));
      await rm(root, { recursive: true, force: true, maxRetries: 3, retryDelay: 100 });
    }
  });
  const frames = []; let stderr = '';
  child.stderr.on('data', chunk => { stderr = (stderr + chunk).slice(-2048); });
  const prefix = 'pomp-inline-result:';
  createInterface({ input: child.stdout }).on('line', line => {
    const frame = JSON.parse(line);
    if (frame.method === 'notify' && frame.message?.startsWith(prefix)) frame.reply = JSON.parse(Buffer.from(frame.message.slice(prefix.length), 'base64'));
    frames.push(frame); events.emit('frame');
  });
  child.on('close', () => events.emit('frame'));
  async function waitFor(predicate, timeout = 15000) {
    const signal = AbortSignal.timeout(timeout);
    for (;;) {
      const frame = frames.find(predicate); if (frame) return frame;
      if (child.exitCode != null) throw new Error(`Engine exited: ${stderr}`);
      try { await once(events, 'frame', { signal }); }
      catch (cause) { throw new Error(`Waiting for ${predicate}: ${frames.slice(-6).map(f => f.type)}; ${stderr}`, { cause }); }
    }
  }
  async function command(type, data = {}) {
    const id = randomUUID(); child.stdin.write(JSON.stringify({ type, id, ...data }) + '\n');
    const response = await waitFor(frame => frame.type === 'response' && frame.id === id);
    assert.equal(response.success, true, JSON.stringify(response)); return response.data;
  }
  await waitFor(frame => frame.type === 'ready', 45000);
  await command('negotiate_protocol', { protocolVersion: 2 });
  let { sessionId } = await command('get_state');
  const inline = (request, delayed = false) => command('prompt', {
    message: (delayed ? '/pomp-inline-delayed ' : '/pomp-inline ') + Buffer.from(JSON.stringify({ sessionId, ...request })).toString('base64'),
  });
  const nonce = () => randomUUID().replaceAll('-', '');
  const approved = 'local-proof/summary';
  const request = (selection, overrides = {}) => ({
    id: nonce(), permit: nonce(), mode: 'knowledge-batch', model: approved, serverHash: serverHash(address),
    selection, instruction: 'Style', prefix: '', suffix: '', language: 'Markdown', ...overrides,
  });
  async function firstNotice(payload) {
    const { reply } = await waitFor(frame => frame.reply?.id === payload.id);
    assert.equal(reply.sessionId, sessionId);
    return reply;
  }
  async function handoff(payload) {
    const { challenge, ...metadata } = await firstNotice(payload);
    assert.match(challenge, /^[a-f0-9]{32}$/, JSON.stringify(metadata));
    assert.deepEqual(metadata, { id: payload.id, sessionId }, 'The readiness notice exposed the permit or model input.');
    return { mode: 'continue', id: payload.id, challenge, permit: payload.permit };
  }
  async function result(payload) {
    const { reply } = await waitFor(frame => frame.reply?.id === payload.id && !frame.reply.challenge);
    assert.equal(reply.sessionId, sessionId);
    assert.equal(reply.permit, payload.permit);
    return reply;
  }
  async function summarize(payload) {
    await inline(payload);
    const grant = await handoff(payload);
    await inline(grant);
    await inline(grant); // A duplicate must never repeat the provider call.
    return result(payload);
  }
  for (const model of [undefined, '@chat', '@smol', 'local-proof/summ']) {
    const payload = request('UNAPPROVED_NOTE', { model });
    await inline(payload);
    assert.match((await firstNotice(payload)).error, /^(?:invalid-model|model-unavailable)$/);
  }
  // Same provider/model pair, but the saved server was replaced or its protocol was changed.
  for (const hash of [undefined, serverHash(address + '/old'), serverHash(address, 'openai-responses')]) {
    const payload = request('OLD_ENDPOINT_NOTE', { serverHash: hash });
    await inline(payload);
    assert.equal((await firstNotice(payload)).error, 'model-unavailable');
  }

  const advance = () => command('prompt', { message: '/pomp-inline-advance' });
  const interrupted = request('INTERRUPTED_NOTE', { instruction: 'notes' });
  await inline(interrupted, true);
  await waitFor(frame => frame.message === 'pomp-held-key:' + interrupted.id);
  await inline({ id: interrupted.id, mode: 'cancel' }, true);
  await advance();
  for (const instruction of ['notes', 'credentials', 'count', 'refresh']) {
    const payload = request('STALE_NOTE', { instruction });
    await inline(payload, true);
    if (instruction === 'notes' || instruction === 'credentials') {
      await waitFor(frame => frame.message === 'pomp-held-key:' + payload.id);
      assert.ok(!frames.some(frame => frame.reply?.id === payload.id), 'Permission was requested before credentials were ready.');
      await advance();
    }
    if (instruction === 'notes') {
      // The host found that the target changed during credential lookup. Even replaying a
      // correctly formed continue after cancellation cannot send the stale copy.
      const grant = await handoff(payload);
      await inline({ mode: 'cancel', id: payload.id }, true);
      await inline(grant, true);
    } else if (instruction === 'refresh') {
      const grant = await handoff(payload);
      await advance(); // Replace the registry entry after counting, while the host rechecks.
      await inline(grant, true);
      assert.equal((await result(payload)).error, 'model-unavailable');
    } else {
      assert.equal((await firstNotice(payload)).error, 'model-unavailable', `Endpoint changed during ${instruction}.`);
    }
  }

  const rejected = request('REJECTED_NOTE');
  await inline(rejected);
  const stale = await handoff(rejected);
  for (const forged of [{ sessionId: nonce() }, { id: nonce() }, { permit: nonce() }, { challenge: nonce() }])
    await inline({ ...stale, ...forged });
  await inline({ mode: 'cancel', id: rejected.id });
  await inline(stale);
  const held = request('HOLD_NOTE');
  await inline(held);
  const grant = await handoff(held);
  await inline(stale);
  assert.equal(received.length, 0, 'Unapproved notes reached the model.');
  const started = once(events, 'started', { signal: AbortSignal.timeout(10000) });
  await inline(grant); await started;
  const stopped = once(events, 'aborted', { signal: AbortSignal.timeout(5000) });
  await inline({ mode: 'cancel', id: held.id }); await stopped;

  assert.equal((await summarize(request('CUT_NOTE'))).error, 'invalid-result', 'A truncated answer was accepted.');
  const reply = await summarize(request('SAVED_NOTE', { prefix: '{"scope":"project","currentMode":"manual"}', thinkingLevel: 'high' }));
  assert.equal(reply.text, 'Compact notes.', JSON.stringify(reply));
  assert.equal(`${reply.model.provider}/${reply.model.id}`, approved);
  assert.match(JSON.stringify(received.at(-1).messages), /<knowledge_meta>.*<knowledge_notes>.*SAVED_NOTE/);
  assert.equal(received.at(-1).reasoning_effort, 'high', 'knowledge-batch must honor requested thinkingLevel');

  // Single summaries retain helper-model resolution but must also wait for the host.
  const single = { mode: 'knowledge', model: '@chat', serverHash: undefined };
  const withdrawn = request('WITHDRAWN_NOTE', single);
  await inline(withdrawn);
  const late = await handoff(withdrawn);
  await inline({ mode: 'cancel', id: withdrawn.id });
  await inline(late);
  assert.equal((await summarize(request('SINGLE_NOTE', single))).model.id, 'chat');
  assert.match(JSON.stringify(received.at(-1).messages), /<knowledge_notes>.*SINGLE_NOTE/);
  assert.ok(!frames.some(frame => frame.reply?.id === interrupted.id), 'Cancelled credential lookup still requested permission.');
  for (const cancelled of [held, rejected, withdrawn])
    assert.ok(!frames.some(frame => frame.reply?.id === cancelled.id && !frame.reply.challenge), 'A cancelled request produced a delayed result.');
  assert.doesNotMatch(JSON.stringify(await command('get_messages')), /_NOTE|pomp-inline/);

  const old = request('SWITCHED_NOTE');
  await inline(old);
  const oldGrant = await handoff(old);
  assert.equal((await command('new_session')).cancelled, false);
  const previous = sessionId;
  sessionId = (await command('get_state')).sessionId;
  assert.notEqual(sessionId, previous);
  await inline({ ...oldGrant, sessionId: previous });
  await inline(oldGrant);
  assert.equal((await summarize(request('FRESH_NOTE', { thinkingLevel: 'off' }))).text, 'Compact notes.');
  assert.equal(received.at(-1).reasoning_effort, undefined, 'thinkingLevel=off must disable reasoning_effort');
  assert.deepEqual(unexpectedRoutes, []);
  assert.deepEqual(received.map(item => item.model), ['summary', 'summary', 'summary', 'chat', 'summary']);
  assert.ok(received.every(item => !item.tools?.length));
  assert.doesNotMatch(JSON.stringify(received), /INTERRUPTED_NOTE|STALE_NOTE|REJECTED_NOTE|WITHDRAWN_NOTE|SWITCHED_NOTE/);
});
