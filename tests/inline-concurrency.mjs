// From the repository root: node --test tests/inline-concurrency.mjs
// Uses the installed engine, a disposable profile/workspace and a loopback-only model.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { once, EventEmitter } from 'node:events';
import { access, mkdir, mkdtemp, rm } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { findOmpEngine, OMP_READY_MS, startOmpDaemon } from './lib/omp-engine.mjs';

test('registered editor inference completes during streaming and an unanswered native approval', { timeout: OMP_READY_MS + 65000 }, async t => {
  const engine = findOmpEngine();
  await access(engine);
  const root = await mkdtemp(join(tmpdir(), 'pomp-inline-'));
  const cwd = join(root, 'workspace');
  const env = {};
  for (const key of ['PATH', 'SystemRoot', 'ComSpec', 'PATHEXT'])
    if (process.env[key]) env[key] = process.env[key];
  for (const [key, dir] of Object.entries({ HOME: 'home', USERPROFILE: 'home', LOCALAPPDATA: 'local', APPDATA: 'app', XDG_DATA_HOME: 'data', XDG_CONFIG_HOME: 'cfg', XDG_CACHE_HOME: 'cache', XDG_STATE_HOME: 'state', OMP_AGENT_DIR: 'agent', PI_CODING_AGENT_DIR: 'agent', PI_NATIVE_CACHE_DIR: 'native', POMP_STATE_DIR: 'pomp', OMP_DAEMON_DIR: 'daemon', TEMP: 'tmp', TMP: 'tmp' })) {
    env[key] = join(root, dir);
    await mkdir(env[key], { recursive: true });
  }
  await mkdir(cwd);
  const marker = 'PRIVATE_EDITOR_ONLY';
  const turn = 'CHAT_TURN_ONLY';
  const requests = [];
  let releaseStream;
  const network = new EventEmitter();
  const server = createServer(async (req, res) => {
    if (req.method === 'GET' && req.url === '/v1/models') {
      res.setHeader('content-type', 'application/json');
      res.end(JSON.stringify({ data: [{ id: 'local-test', context_length: 128000, max_output_tokens: 4096, reasoning_efforts: [] }] }));
      return;
    }
    if (req.method !== 'POST' || req.url !== '/v1/chat/completions') { res.writeHead(404).end(); return; }
    req.setEncoding('utf8'); // Chunks can end in the middle of a multibyte code point.
    let body = ''; for await (const chunk of req) body += chunk;
    const data = JSON.parse(body); requests.push(data);
    const editor = body.includes(marker);
    const chat = body.includes(turn);
    res.writeHead(200, { 'content-type': 'text/event-stream' });
    const send = (delta, finish_reason = null) => res.write(`data: ${JSON.stringify({ id: 'local-test', object: 'chat.completion.chunk', model: 'local-test', choices: [{ index: 0, delta, finish_reason }] })}\n\n`);
    const finish = reason => { send({}, reason); res.end('data: [DONE]\n\n'); };
    if (body.includes('HOLD_INLINE_COMPLETION')) {
      send({ role: 'assistant', content: 'unfinished' });
      res.once('close', () => network.emit('cancelled'));
      network.emit('started');
    } else if (chat && !editor && !data.messages.some(m => m.role === 'tool')) {
      // Keep a real model stream open until the first caption has returned. Then ask for
      // a write, which the native always-ask policy must hold until our explicit Deny.
      send({ role: 'assistant', content: 'Chat started.' });
      releaseStream = () => {
        send({ tool_calls: [{ index: 0, id: 'call_1', type: 'function', function: { name: 'write', arguments: JSON.stringify({ path: 'must-not-exist.txt', content: 'denied write' }) } }] });
        finish('tool_calls');
      };
    } else {
      send({ role: 'assistant', content: editor ? 'Editor reply.' : 'Done.' });
      finish('stop');
    }
  });
  server.listen(0, '127.0.0.1'); await once(server, 'listening');
  Object.assign(env, { OMP_SKIP_SETUP: '1', PI_NO_TITLE: '1', PI_AUTO_QA: '0', PI_AUTO_QA_PUSH: '0', POMP_HOST: '1', POMP_VERIFY_GATE: '0', POMP_LOCAL_MODELS: JSON.stringify([{ id: 'local-proof', name: 'Loopback', address: `http://127.0.0.1:${server.address().port}/v1` }]) });
  let stopDaemon, closeClient;
  t.after(async () => {
    try { await closeClient?.(); } finally {
      server.closeAllConnections(); await new Promise(done => server.close(done));
      await stopDaemon?.();
      await rm(root, { recursive: true, force: true, maxRetries: 3, retryDelay: 100 });
    }
  });
  stopDaemon = await startOmpDaemon(engine, env);
  const child = spawn(engine, ['--mode', 'rpc-ui', '--offline', '--cwd', cwd, '--no-session', '--approval-mode', 'always-ask', '--no-extensions', '--no-skills', '--no-rules', '--no-context-files', '--tools', 'write', '-e', resolve('src/Pomp.OmpExtension'), '--model', 'local-proof/local-test'], { cwd, env, windowsHide: true, stdio: 'pipe' });
  const closed = once(child, 'close');
  closeClient = async () => {
    child.stdin.end();
    const timer = setTimeout(() => child.kill(), 3000);
    try { await closed; } finally { clearTimeout(timer); }
  };
  const events = new EventEmitter(); const frames = []; let stderr = ''; let ended = false;
  child.stderr.on('data', chunk => { stderr = (stderr + chunk).slice(-2048); });
  const inlinePrefix = 'pomp-inline-result:';
  createInterface({ input: child.stdout }).on('line', line => {
    const frame = JSON.parse(line);
    // The host acknowledges the file guard immediately. Only the user's native approval stays unanswered.
    if (frame.type === 'extension_ui_request' && frame.method === 'confirm' && frame.title === 'pomp-write-hold')
      child.stdin.write(JSON.stringify({ type: 'extension_ui_response', id: frame.id, confirmed: true }) + '\n');
    if (frame.method === 'notify' && frame.message?.startsWith(inlinePrefix))
      frame.reply = JSON.parse(Buffer.from(frame.message.slice(inlinePrefix.length), 'base64'));
    frames.push(frame); events.emit('frame');
  });
  child.on('close', () => { ended = true; events.emit('frame'); });
  async function waitFor(predicate, from = 0, timeout = 25000) {
    const signal = AbortSignal.timeout(timeout);
    for (;;) {
      const hit = frames.slice(from).find(predicate); if (hit) return hit;
      if (ended) throw new Error(`Engine exited: ${stderr}`);
      try { await once(events, 'frame', { signal }); }
      catch (error) { throw new Error(`Waiting for ${predicate}: ${frames.slice(-6).map(f => f.type)}; ${stderr}`, { cause: error }); }
    }
  }
  function send(type, data = {}) {
    const id = randomUUID(); child.stdin.write(JSON.stringify({ id, type, ...data }) + '\n'); return id;
  }
  async function command(type, args) {
    const id = send(type, args); const response = await waitFor(f => f.type === 'response' && f.id === id);
    assert.equal(response.success, true, JSON.stringify(response)); return response.data;
  }
  await waitFor(f => f.type === 'ready', 0, OMP_READY_MS);
  await command('negotiate_protocol', { protocolVersion: 2 });
  const { commands } = await command('get_available_commands');
  assert.ok(commands.some(item => item.name === 'pomp-inline' && item.source === 'extension'));
  const { sessionId } = await command('get_state');
  const nonce = () => randomUUID().replaceAll('-', '');
  const inline = request => command('prompt', { message: '/pomp-inline ' + Buffer.from(JSON.stringify(request)).toString('base64') });
  // Same limits as the editor, well over 100k base64 characters but exactly 24,000 UTF-16
  // selection units. A prefix or suffix may be clipped by VS, never the requested replacement.
  const edit = {
    id: nonce(), permit: nonce(), sessionId, mode: 'edit', model: '@chat', instruction: 'EDIT_PAYLOAD', language: 'C#',
    prefix: '앞'.repeat(12000), selection: '한글\u{20000}'.repeat(6000), suffix: '뒤'.repeat(4000),
  };
  const before = requests.length;
  for (const invalid of [
    { ...edit, id: nonce(), selection: edit.selection + 'x' },
    { ...edit, id: nonce(), mode: 'knowledge-batch' },
  ]) {
    await inline(invalid);
    const { reply } = await waitFor(frame => frame.reply?.id === invalid.id);
    assert.equal(reply.error, 'input-too-large');
    assert.equal(reply.permit, invalid.permit);
  }
  const abandoned = { ...edit, id: nonce(), permit: nonce(), instruction: 'CANCELLED_EDIT' };
  await inline(abandoned);
  const stale = await waitFor(frame => frame.reply?.id === abandoned.id);
  assert.match(stale.reply.challenge, /^[a-f0-9]{32}$/);
  await inline({ id: abandoned.id, sessionId, mode: 'cancel' });
  await inline({ id: abandoned.id, sessionId, mode: 'continue', challenge: stale.reply.challenge, permit: abandoned.permit });
  await inline(edit);
  const { reply: ready } = await waitFor(frame => frame.reply?.id === edit.id);
  assert.match(ready.challenge, /^[a-f0-9]{32}$/);
  assert.equal(ready.permit, undefined);
  assert.equal(requests.length, before, 'The model received source before the editor was revalidated');
  await inline({ id: edit.id, sessionId, mode: 'continue', challenge: ready.challenge, permit: edit.permit });
  const { reply: edited } = await waitFor(frame => frame.reply?.id === edit.id && !frame.reply.challenge);
  assert.equal(edited.text, 'Done.');
  assert.equal(edited.permit, edit.permit);
  assert.equal(requests.length, before + 1);
  const received = JSON.stringify(requests.at(-1).messages);
  for (const text of [edit.instruction, edit.prefix, edit.selection, edit.suffix]) assert.ok(received.includes(text));
  assert.equal(requests.at(-1).tools?.length ?? 0, 0);
  const main = send('prompt', { message: turn });
  await waitFor(f => f.type === 'message_update' && f.assistantMessageEvent?.delta?.includes('Chat started.'));
  async function caption() {
    const id = randomUUID().replaceAll('-', '');
    const data = Buffer.from(JSON.stringify({ id, sessionId, mode: 'caption', model: '@chat', instruction: 'Summarize.', selection: marker, language: 'C#', prefix: '', suffix: '' })).toString('base64');
    const from = frames.length;
    const local = send('prompt', { message: '/pomp-inline ' + data });
    const { reply } = await waitFor(f => f.reply?.id === id, from);
    assert.equal(reply.id, id); assert.equal(reply.text, 'Editor reply.', JSON.stringify(reply));
    const result = await waitFor(f => f.type === 'prompt_result' && f.id === local, from);
    assert.equal(result.agentInvoked, false); assert.equal(result.status, 'completed');
    assert.equal((await command('get_state')).isStreaming, true);
    assert.ok(!frames.some(f => f.type === 'prompt_result' && f.id === main));
  }
  // An editor cancellation closes only the held provider stream. No generic chat abort, no need to wait out the model timeout.
  const completionId = nonce();
  const started = once(network, 'started', { signal: AbortSignal.timeout(10000) });
  await inline({ id: completionId, sessionId, mode: 'complete', model: '@chat', prefix: 'HOLD_INLINE_COMPLETION', suffix: '', instruction: '', language: 'C++', selection: '', timeoutMs: 60000 });
  await started;
  const stopped = once(network, 'cancelled', { signal: AbortSignal.timeout(10000) });
  await inline({ id: completionId, sessionId, mode: 'cancel' });
  await stopped;
  await caption(); releaseStream();
  const approval = await waitFor(f => f.type === 'extension_ui_request' && f.method === 'select' && f.title.startsWith('Allow tool: write'));
  await caption();
  assert.ok(approval.options.includes('Deny'));
  child.stdin.write(JSON.stringify({ id: approval.id, type: 'extension_ui_response', value: 'Deny' }) + '\n');
  const completed = await waitFor(f => f.type === 'prompt_result' && f.id === main);
  assert.equal(completed.status, 'completed'); assert.equal(completed.agentInvoked, true);
  await assert.rejects(access(join(cwd, 'must-not-exist.txt')), { code: 'ENOENT' });
  const history = JSON.stringify(await command('get_messages'));
  assert.ok(history.includes(turn)); assert.ok(!history.includes(marker) && !history.includes('/pomp-inline') && !history.includes('Editor reply.'));
  assert.doesNotMatch(history, /EDIT_PAYLOAD|CANCELLED_EDIT|한글/);
  const helpers = requests.filter(call => JSON.stringify(call.messages).includes(marker));
  assert.equal(helpers.length, 2);
  for (const call of helpers) {
    assert.equal(call.tools?.length ?? 0, 0);
    assert.ok(!JSON.stringify(call.messages).includes(turn));
  }
});
