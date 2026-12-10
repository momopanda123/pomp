// From the repository root: node --test tests/inline-concurrency.mjs
// Uses the pinned local engine, a disposable profile/workspace and a loopback-only model.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { once, EventEmitter } from 'node:events';
import { access, mkdir, mkdtemp, readFile, rm } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { createInterface } from 'node:readline';

test('registered editor inference completes during streaming and an unanswered native approval', { timeout: 90000 }, async t => {
  const props = await readFile('engines/omp/engine.props', 'utf8');
  const version = props.match(/<PompOmpVersion>([^<]+)</)[1];
  const engine = resolve('artifacts/engines/omp', version, 'omp.exe');
  await access(engine);
  const root = await mkdtemp(join(tmpdir(), 'pomp-inline-'));
  const cwd = join(root, 'workspace');
  const env = {};
  for (const key of ['PATH', 'SystemRoot', 'ComSpec', 'PATHEXT', 'TEMP', 'TMP'])
    if (process.env[key]) env[key] = process.env[key];
  for (const [key, dir] of Object.entries({ HOME: 'home', USERPROFILE: 'home', LOCALAPPDATA: 'local', APPDATA: 'app', XDG_DATA_HOME: 'data', XDG_CONFIG_HOME: 'cfg', XDG_CACHE_HOME: 'cache', XDG_STATE_HOME: 'state', OMP_AGENT_DIR: 'agent', PI_CODING_AGENT_DIR: 'agent', PI_NATIVE_CACHE_DIR: 'native', POMP_STATE_DIR: 'pomp' })) {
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
  const child = spawn(engine, ['--mode', 'rpc-ui', '--cwd', cwd, '--no-session', '--approval-mode', 'always-ask', '--no-extensions', '--no-skills', '--no-rules', '--no-context-files', '--tools', 'write', '-e', resolve('src/Pomp.OmpExtension'), '--model', 'local-proof/local-test'], { cwd, env, windowsHide: true, stdio: 'pipe' });
  const closed = once(child, 'close');
  t.after(async () => {
    child.stdin.end();
    const timer = setTimeout(() => child.kill(), 3000);
    try { await closed; } finally {
      clearTimeout(timer); server.closeAllConnections(); await new Promise(done => server.close(done));
      await rm(root, { recursive: true, force: true, maxRetries: 3, retryDelay: 100 });
    }
  });
  const events = new EventEmitter(); const frames = []; let stderr = ''; let ended = false;
  child.stderr.on('data', chunk => { stderr = (stderr + chunk).slice(-2048); });
  createInterface({ input: child.stdout }).on('line', line => { frames.push(JSON.parse(line)); events.emit('frame'); });
  child.on('close', () => { ended = true; events.emit('frame'); });
  async function waitFor(predicate, from = 0) {
    const signal = AbortSignal.timeout(25000);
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
  await waitFor(f => f.type === 'ready');
  await command('negotiate_protocol', { protocolVersion: 2 });
  const { commands } = await command('get_available_commands');
  assert.ok(commands.some(item => item.name === 'pomp-inline' && item.source === 'extension'));
  const { sessionId } = await command('get_state');
  const main = send('prompt', { message: turn });
  await waitFor(f => f.type === 'message_update' && f.assistantMessageEvent?.delta?.includes('Chat started.'));
  async function caption() {
    const id = randomUUID().replaceAll('-', '');
    const data = Buffer.from(JSON.stringify({ id, sessionId, mode: 'caption', model: '@chat', instruction: 'Summarize.', selection: marker, language: 'C#', prefix: '', suffix: '' })).toString('base64');
    const from = frames.length;
    const local = send('prompt', { message: '/pomp-inline ' + data });
    const f = await waitFor(f => f.type === 'extension_ui_request' && f.method === 'notify' && f.message.startsWith('pomp-inline-result:'), from);
    const reply = JSON.parse(Buffer.from(f.message.slice('pomp-inline-result:'.length), 'base64').toString());
    assert.equal(reply.id, id); assert.equal(reply.text, 'Editor reply.', JSON.stringify(reply));
    const result = await waitFor(f => f.type === 'prompt_result' && f.id === local, from);
    assert.equal(result.agentInvoked, false); assert.equal(result.status, 'completed');
    assert.equal((await command('get_state')).isStreaming, true);
    assert.ok(!frames.some(f => f.type === 'prompt_result' && f.id === main));
  }
  // An editor cancellation closes only the held provider stream. No generic chat abort, no need to wait out the model timeout.
  const completionId = randomUUID().replaceAll('-', '');
  const inline = request => command('prompt', { message: '/pomp-inline ' + Buffer.from(JSON.stringify(request)).toString('base64') });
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
  const helpers = requests.filter(call => JSON.stringify(call.messages).includes(marker));
  assert.equal(helpers.length, 2);
  for (const call of helpers) {
    assert.equal(call.tools?.length ?? 0, 0);
    assert.ok(!JSON.stringify(call.messages).includes(turn));
  }
});
