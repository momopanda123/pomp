// node --test tests/local-server-api.mjs — the installed engine against loopback model servers; no real profile, no provider account.
//
// A model server saved in the account tab speaks one of three API formats (extensions/local-models.ts). For each, a loopback server
// that speaks only that format: the engine has to list its models, send the turn to that format's endpoint with the saved key, and
// show the reply.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once, EventEmitter } from 'node:events';
import { createServer } from 'node:http';
import { createHash, createHmac } from 'node:crypto';
import { access, mkdir, mkdtemp, rm, watch, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { findOmpEngine } from './lib/omp-engine.mjs';

const KEY = 'loopback-key-0123456789';
const sse = (res, events) => { res.writeHead(200, { 'content-type': 'text/event-stream' }); for (const [event, data] of events) res.write(`event: ${event}\ndata: ${JSON.stringify(data)}\n\n`); res.end(); };

/** What each format's server answers a turn with: the reply text in that format's own stream. */
const FORMATS = {
  'openai-completions': {
    path: '/v1/chat/completions',
    models: { object: 'list', data: [{ id: 'test-model', object: 'model', owned_by: 'loopback' }] },
    reply(res, text) {
      res.writeHead(200, { 'content-type': 'text/event-stream' });
      const chunk = (delta, finish_reason = null) => res.write('data: ' + JSON.stringify({ id: 'c1', object: 'chat.completion.chunk', model: 'test-model', choices: [{ index: 0, delta, finish_reason }] }) + '\n\n');
      chunk({ role: 'assistant', content: text }); chunk({}, 'stop'); res.end('data: [DONE]\n\n');
    },
  },
  'openai-responses': {
    path: '/v1/responses',
    models: { object: 'list', data: [{ id: 'test-model', object: 'model', owned_by: 'loopback' }] },
    reply(res, text) {
      const message = (status, content) => ({ id: 'msg_1', type: 'message', status, role: 'assistant', content });
      const part = { type: 'output_text', text, annotations: [] };
      const response = (status, output) => ({ id: 'resp_1', object: 'response', created_at: 1, status, model: 'test-model', output, ...(status === 'completed' ? { usage: { input_tokens: 1, output_tokens: 1, total_tokens: 2 } } : {}) });
      sse(res, [
        ['response.created', { type: 'response.created', sequence_number: 0, response: response('in_progress', []) }],
        ['response.output_item.added', { type: 'response.output_item.added', sequence_number: 1, output_index: 0, item: message('in_progress', []) }],
        ['response.content_part.added', { type: 'response.content_part.added', sequence_number: 2, item_id: 'msg_1', output_index: 0, content_index: 0, part: { ...part, text: '' } }],
        ['response.output_text.delta', { type: 'response.output_text.delta', sequence_number: 3, item_id: 'msg_1', output_index: 0, content_index: 0, delta: text }],
        ['response.output_text.done', { type: 'response.output_text.done', sequence_number: 4, item_id: 'msg_1', output_index: 0, content_index: 0, text }],
        ['response.content_part.done', { type: 'response.content_part.done', sequence_number: 5, item_id: 'msg_1', output_index: 0, content_index: 0, part }],
        ['response.output_item.done', { type: 'response.output_item.done', sequence_number: 6, output_index: 0, item: message('completed', [part]) }],
        ['response.completed', { type: 'response.completed', sequence_number: 7, response: response('completed', [message('completed', [part])]) }],
      ]);
    },
  },
  'anthropic-messages': {
    path: '/v1/messages',
    models: { data: [{ type: 'model', id: 'test-model', display_name: 'Test Model', created_at: '2026-01-01T00:00:00Z' }], has_more: false, first_id: 'test-model', last_id: 'test-model' },
    reply(res, text) {
      sse(res, [
        ['message_start', { type: 'message_start', message: { id: 'msg_1', type: 'message', role: 'assistant', model: 'test-model', content: [], stop_reason: null, stop_sequence: null, usage: { input_tokens: 1, output_tokens: 1 } } }],
        ['content_block_start', { type: 'content_block_start', index: 0, content_block: { type: 'text', text: '' } }],
        ['content_block_delta', { type: 'content_block_delta', index: 0, delta: { type: 'text_delta', text } }],
        ['content_block_stop', { type: 'content_block_stop', index: 0 }],
        ['message_delta', { type: 'message_delta', delta: { stop_reason: 'end_turn', stop_sequence: null }, usage: { output_tokens: 2 } }],
        ['message_stop', { type: 'message_stop' }],
      ]);
    },
  },
};

/** Real installed engine, private profile and only a loopback model server. */
async function loopback(t, format, { saved, address, extensions = [], modelId = 'test-model', modelsBody, propsBody, ollamaShow, onChat } = {}) {
  const engine = findOmpEngine();
  await access(engine);
  const temp = await mkdtemp(join(tmpdir(), 'pomp-server-api-'));
  const env = Object.fromEntries(['PATH', 'SystemRoot', 'ComSpec', 'PATHEXT', 'TEMP', 'TMP'].filter(k => process.env[k]).map(k => [k, process.env[k]]));
  const cwd = join(temp, 'workspace'); await mkdir(cwd);
  for (const [key, dir] of Object.entries({ HOME: 'home', USERPROFILE: 'home', APPDATA: 'app', LOCALAPPDATA: 'local', XDG_DATA_HOME: 'data', XDG_CONFIG_HOME: 'config', XDG_CACHE_HOME: 'cache', XDG_STATE_HOME: 'state', OMP_AGENT_DIR: 'agent', PI_CODING_AGENT_DIR: 'agent', PI_NATIVE_CACHE_DIR: 'native' })) {
    env[key] = join(temp, dir); await mkdir(env[key], { recursive: true });
  }
  const text = `reply through ${format}`;
  const requests = [], changed = new EventEmitter();
  const server = createServer(async (req, res) => {
    let body = ''; for await (const chunk of req) body += chunk;
    // The path without its query: the engine adds one of its own to Anthropic turns (`?beta=true`).
    const path = new URL(req.url, 'http://loopback').pathname;
    requests.push({ method: req.method, path, headers: req.headers, body: body ? JSON.parse(body) : undefined });
    changed.emit('frame');
    if (req.method === 'GET' && path === '/v1/models') { res.setHeader('content-type', 'application/json'); return res.end(JSON.stringify(modelsBody ?? FORMATS[format].models)); }
    if (req.method === 'GET' && path === '/props' && propsBody) { res.setHeader('content-type', 'application/json'); return res.end(JSON.stringify(propsBody)); }
    if (req.method === 'POST' && path === '/api/show' && ollamaShow) {
      const parsed = body ? JSON.parse(body) : {};
      const shown = ollamaShow[parsed.name];
      if (shown) { res.setHeader('content-type', 'application/json'); return res.end(JSON.stringify(shown)); }
    }
    // Only this format's endpoint exists: a turn sent in another format gets a 404 and never a reply.
    if (req.method === 'POST' && path === FORMATS[format].path) {
      if (onChat) return onChat(req, res, { closeServer });
      return FORMATS[format].reply(res, text);
    }
    res.writeHead(404).end();
  });
  let serverClosed = false;
  const closeServer = async () => {
    if (serverClosed) return;
    serverClosed = true;
    server.closeAllConnections();
    await new Promise(done => server.close(done));
  };
  server.listen(0, '127.0.0.1'); await once(server, 'listening');
  const port = server.address().port;
  const root = `http://127.0.0.1:${port}`;
  Object.assign(env, { OMP_SKIP_SETUP: '1', PI_AUTO_QA: '0', PI_AUTO_QA_PUSH: '0', PI_NO_TITLE: '1', POMP_HOST: '1', OMP_DAEMON_DIR: join(temp, 'daemon'),
    POMP_LOCAL_MODELS: JSON.stringify([{ id: 'local-proof', name: 'Loopback', address: root + address, key: KEY, ...(saved ? { api: saved } : {}) }]) });
  const config = join(temp, 'tools.yml'); await writeFile(config, 'tools:\n  commands: false\n');
  // Own the helper process: a detached daemon may keep its working directory open on Windows after the RPC client exits.
  await mkdir(env.OMP_DAEMON_DIR);
  const changes = watch(env.OMP_DAEMON_DIR, { signal: AbortSignal.timeout(20000) });
  const ready = (async () => { for await (const event of changes) if (event.filename === 'token') return; })();
  const daemon = spawn(engine, ['__omp_worker_daemon'], {cwd: env.OMP_DAEMON_DIR, env: {...env, OMP_DAEMON_IDLE_GRACE_MS: '120000'}, windowsHide: true, stdio: 'ignore'});
  const daemonClosed = once(daemon, 'close');
  let closeClient;
  t.after(async () => {
    try { await closeClient?.(); } finally {
      await closeServer();
      daemon.kill(); await daemonClosed;
      await rm(temp, { recursive: true, force: true, maxRetries: 3 });
    }
  });
  await Promise.race([ready, daemonClosed.then(() => { throw Error('Private daemon exited before startup'); })]);
  const child = spawn(engine, ['--mode', 'rpc-ui', '--cwd', cwd, '--session-dir', join(temp, 'sessions'), '--config', config, '--no-extensions', '--no-skills', '--no-rules', '--no-context-files',
    ...['local-models', ...extensions].flatMap(name => ['-e', resolve(`src/Pomp.OmpExtension/extensions/${name}.ts`)]),
    '--model', `local-proof/${modelId}`], { cwd, env, windowsHide: true, stdio: 'pipe' });
  const closed = once(child, 'close'); let stderr = ''; child.stderr.on('data', c => stderr = (stderr + c).slice(-1500));
  const frames = [];
  createInterface({ input: child.stdout }).on('line', line => { try { frames.push(JSON.parse(line)); } catch { return; } changed.emit('frame'); });
  closeClient = async () => {
    child.stdin.end(); const kill = setTimeout(() => child.kill(), 2000);
    try { await closed; } finally { clearTimeout(kill); }
  };
  const send = (type, id, payload = {}) => child.stdin.write(JSON.stringify({ type, id, ...payload }) + '\n');
  const wait = async match => {
    const signal = AbortSignal.timeout(40000); let next = 0;
    for (;;) {
      while (next < frames.length) { const frame = frames[next++]; if (match(frame)) return frame; if (frame.type === 'extension_error') assert.fail(JSON.stringify(frame)); }
      try { await once(changed, 'frame', { signal }); } catch { assert.fail(`No matching frame; ${stderr}; asked: ${requests.map(r => r.method + ' ' + r.path).join(', ')}`); }
    }
  };
  await wait(f => f.type === 'ready'); send('negotiate_protocol', 'hello', { protocolVersion: 2 }); await wait(f => f.id === 'hello' && f.success);
  return { send, wait, frames, requests, text, changed, port, closeServer };
}

async function turn(t, format, options) {
  const { send, wait, frames, requests, text } = await loopback(t, format, options);
  send('get_available_models', 'models'); const listed = await wait(f => f.id === 'models');
  send('prompt', 'p1', { message: 'Say something.' }); await wait(f => f.type === 'prompt_result' && f.id === 'p1');
  const model = (listed.data?.models ?? listed.data ?? []).find(row => row.provider === 'local-proof');
  return { requests, model, shown: frames.some(frame => JSON.stringify(frame).includes(text)), text };
}

test('bundled advisors review on a local chat model without WATCHDOG files or a configured advisor model', async t => {
  const { send, wait, requests, changed } = await loopback(t, 'openai-completions', { address: '/v1', extensions: ['advisor'] });
  send('get_state', 'session');
  let { sessionId } = (await wait(f => f.id === 'session')).data;
  let serial = 0;
  async function advisor(action, options = {}) {
    const request = (++serial).toString(16).padStart(32, '0');
    const encoded = Buffer.from(JSON.stringify({ action, sessionId, expires: Date.now() + 15000, ...options })).toString('base64');
    const prefix = 'pomp-advisor-result:';
    send('prompt', request, { message: `/pomp-advisor ${encoded} --request ${request}` });
    const reply = await wait(f => f.type === 'response' && f.id === request);
    assert.ok(reply.success, reply.error);
    // An extension prompt receives a bare acknowledgement. Require its correlated
    // notification below and check actual model traffic, not a builtin-only field.
    const decode = f => JSON.parse(Buffer.from(f.message.slice(prefix.length), 'base64'));
    const result = decode(await wait(f => f.method === 'notify' && f.message?.startsWith(prefix) && decode(f).request === request));
    assert.equal(result.ok, true, result.error);
    return result.state;
  }
  const initial = await advisor('status');
  assert.equal(initial.enabled, false);
  assert.deepEqual(initial.files, []);
  assert.equal(initial.roster.length, 2);
  const names = ['Code Review', 'Test Coverage'];
  for (const name of names) assert.ok(initial.roster.some(r => r.name === name && r.scope === 'bundled' && !r.enabled));
  const onlyCode = await advisor('apply', { enabled: true, choices: { 'code-review': true } });
  assert.deepEqual(onlyCode.advisors.filter(a => a.model).map(a => a.name), ['Code Review']);
  const both = await advisor('apply', { enabled: true, choices: { 'code-review': true, 'test-coverage': true } });
  assert.deepEqual(both.advisors.filter(a => a.model === 'local-proof/test-model').map(a => a.name).sort(), names);
  assert.ok(!requests.some(r => r.method === 'POST'), 'loading and toggling must not invoke a model');
  send('prompt', 'review-turn', { message: 'Review the empty input branch and test plan.' });
  await wait(f => f.type === 'prompt_result' && f.id === 'review-turn');
  const signal = AbortSignal.timeout(6000);
  for (const { name, definition } of initial.roster) {
    const review = () => requests.find(r => r.body?.messages?.some(m => ['system', 'developer'].includes(m.role) && JSON.stringify(m.content).includes(JSON.stringify(definition.instructions).slice(1, -1))));
    while (!review()) {
      try { await once(changed, 'frame', { signal }); } catch { assert.fail(`${name} never reached the local model (${requests.filter(r => r.body).length} turns)`); }
    }
    assert.ok(!review().body.tools?.some(t => ['bash', 'write', 'edit'].includes(t.function?.name)));
  }
  const off = await advisor('apply', { enabled: false, choices: { 'code-review': false, 'test-coverage': false } });
  assert.equal(off.enabled, false);
  assert.deepEqual(off.files, []);
  await advisor('apply', { enabled: true, choices: { 'test-coverage': true } });
  send('new_session', 'new');
  const switched = await wait(f => f.id === 'new' && f.type === 'response');
  assert.ok(switched.success && !switched.data.cancelled, switched.error);
  send('get_state', 'next');
  const next = (await wait(f => f.id === 'next')).data;
  assert.notEqual(next.sessionId, sessionId);
  sessionId = next.sessionId;
  assert.equal((await advisor('status')).enabled, false, 'a new conversation must not inherit the previous paid review');
});

for (const [name, format, options] of [
  ['a server saved without a format is asked in Chat Completions', 'openai-completions', { saved: undefined, address: '/v1' }],
  ['a Responses server gets the turn on /v1/responses', 'openai-responses', { saved: 'openai-responses', address: '/v1' }],
  ['an Anthropic Messages server, saved by its root address, gets the turn on /v1/messages', 'anthropic-messages', { saved: 'anthropic-messages', address: '' }],
]) {
  test(name, async t => {
    const { requests, model, shown, text } = await turn(t, format, options);
    assert.equal(model?.api, format, 'the engine lists the server\'s model under the saved format');
    const turns = requests.filter(request => request.method === 'POST');
    assert.ok(turns.length > 0, 'the turn reached the server');
    assert.deepEqual([...new Set(turns.map(request => request.path))], [FORMATS[format].path], 'the turn went to this format\'s endpoint only');
    assert.equal(turns[0].body.model, 'test-model');
    assert.equal(turns[0].headers.authorization, `Bearer ${KEY}`, 'the saved key authenticates the turn');
    const list = requests.find(request => request.method === 'GET' && request.path === '/v1/models');
    assert.equal(list?.headers.authorization, `Bearer ${KEY}`, 'the saved key authenticates the model list');
    if (format === 'anthropic-messages') {
      assert.equal(list.headers['anthropic-version'], '2023-06-01');
      assert.ok(turns[0].headers['anthropic-version'], 'the engine speaks the Anthropic protocol version');
      assert.ok(Array.isArray(turns[0].body.messages) && Number.isInteger(turns[0].body.max_tokens));
    }
    assert.ok(shown, `the reply "${text}" reached the conversation`);
  });
}

test('llama.cpp / Strata local reasoning model discovers efforts, vision, limits, off disabling, persistent override, and inline disabling', async t => {
  const modelId = 'qwen4-35b-a3b-gsq-rco-iq3_s';
  const qwen4Template = `{%- set enable_thinking = enable_thinking | default(none) -%}
{%- set reasoning_effort = reasoning_effort | default(none) -%}
{%- if reasoning_effort is not none and reasoning_effort not in ('xhigh', 'high', 'low', 'off') -%}
{{- raise_exception('Unexpected reasoning effort') -}}
{%- endif -%}
{%- if enable_thinking is false %}<|no_think|>{% endif %}`;
  const { send, wait, requests } = await loopback(t, 'openai-completions', {
    address: '/v1',
    modelId,
    extensions: ['inline', 'tools'],
    modelsBody: {
      object: 'list',
      data: [{
        id: modelId,
        object: 'model',
        owned_by: 'strata',
        max_model_len: 262144,
        context_length: 262144,
        limit: { context: 262144, output: 262136 },
        meta: { n_ctx: 262144, llamaswap: { max_output_tokens: 262136 } },
        architecture: { input_modalities: ['text', 'image'], output_modalities: ['text'] },
      }],
    },
    propsBody: {
      model_alias: modelId,
      default_generation_settings: { n_ctx: 262144 },
      modalities: { vision: true },
      chat_template_caps: { supports_tools: true, supports_preserve_reasoning: true },
      chat_template: qwen4Template,
    },
  });

  send('get_available_models', 'models');
  const listed = await wait(f => f.id === 'models');
  const model = (listed.data?.models ?? listed.data ?? []).find(row => row.provider === 'local-proof' && row.id === modelId);
  assert.ok(model, 'Strata model should be listed');
  assert.equal(model.reasoning, true);
  assert.deepEqual(model.thinking?.efforts, ['low', 'high', 'xhigh']);
  assert.deepEqual(model.input, ['text', 'image']);
  assert.equal(model.contextWindow, 262144);
  assert.equal(model.maxTokens, 262136);

  send('get_available_thinking_levels', 'levels');
  const levels = (await wait(f => f.id === 'levels')).data;
  assert.deepEqual(levels?.levels ?? levels, ['off', 'low', 'high', 'xhigh']);

  const chatPosts = () => requests.filter(r => r.method === 'POST' && r.path === '/v1/chat/completions');
  for (const level of ['off', 'low', 'high', 'xhigh']) {
    send('set_thinking_level', `set-${level}`, { level });
    const setRes = await wait(f => f.id === `set-${level}`);
    assert.ok(setRes.success, `set_thinking_level(${level}) failed: ${setRes.error}`);
    const before = chatPosts().length;
    send('prompt', `p-${level}`, { message: `Test ${level}` });
    await wait(f => f.type === 'prompt_result' && f.id === `p-${level}`);
    const sent = chatPosts().at(-1)?.body;
    assert.ok(chatPosts().length > before && sent, `turn for ${level} must hit completions`);
    if (level === 'off') {
      assert.equal(sent.enable_thinking, false, 'off must send enable_thinking=false');
      assert.equal(sent.reasoning_effort, undefined, 'off must omit reasoning_effort');
      assert.equal(sent.chat_template_kwargs?.enable_thinking, false, 'off must set chat_template_kwargs.enable_thinking=false');
      assert.equal(sent.chat_template_kwargs?.reasoning_effort, undefined, 'off must omit chat_template_kwargs.reasoning_effort');
    } else {
      assert.equal(sent.enable_thinking, true, `${level} must send enable_thinking=true`);
      assert.equal(sent.reasoning_effort, level, `${level} must send matching reasoning_effort`);
      assert.equal(sent.chat_template_kwargs?.reasoning_effort, level, `${level} must pass reasoning_effort in chat_template_kwargs`);
    }
  }

  // With base thinking off, a Persistent run at `high` (the host raises the level, then sets the mode) must NOT be rewritten back to off.
  const setLevel = async (id, level) => {
    send('set_thinking_level', id, { level });
    const reply = await wait(f => f.id === id);
    assert.ok(reply.success, `set_thinking_level(${level}) failed: ${reply.error}`);
  };
  const setMode = async (id, mode) => {
    const encoded = Buffer.from(JSON.stringify({ provider: 'local-proof', model: modelId, ...mode })).toString('base64');
    send('prompt', id, { message: `/pomp-mode ${encoded}` });
    const result = await wait(f => f.type === 'prompt_result' && f.id === id);
    assert.equal(result.status, 'completed', `/pomp-mode failed: ${JSON.stringify(result)}`);
  };
  await setLevel('set-off-again', 'off');
  await setLevel('set-high', 'high');
  await setMode('mode-p', { mode: 'persistent', clock: 'pomp', inherit: false, deadline: Date.now() + 3600000 });
  const beforePersistent = chatPosts().length;
  send('prompt', 'p-persistent', { message: 'Persistent high check' });
  await wait(f => f.type === 'prompt_result' && f.id === 'p-persistent');
  const persistentSent = chatPosts().at(-1)?.body;
  assert.ok(chatPosts().length > beforePersistent && persistentSent);
  assert.equal(persistentSent.enable_thinking, true, 'persistent high must keep enable_thinking=true');
  assert.equal(persistentSent.reasoning_effort, 'high', 'persistent high must send reasoning_effort=high');
  assert.ok(persistentSent.tools.some(tool => tool.function?.name === 'sleep'), 'the Persistent clock must be on the wire');
  await setLevel('set-off-persistent', 'off');
  send('prompt', 'p-persistent-off', { message: 'Persistent off check' });
  await wait(f => f.type === 'prompt_result' && f.id === 'p-persistent-off');
  const persistentOff = chatPosts().at(-1)?.body;
  assert.notEqual(persistentOff, persistentSent);
  assert.equal(persistentOff.enable_thinking, false, 'persistent off must send enable_thinking=false');
  assert.equal(persistentOff.reasoning_effort, undefined, 'persistent off must omit reasoning_effort');
  await setMode('mode-n', { mode: 'normal' });
  await setLevel('set-off-normal', 'off');

  // Inline completion must also truly disable Qwen4 reasoning instead of falling back to low.
  send('get_state', 'state-inline');
  const { sessionId } = (await wait(f => f.id === 'state-inline')).data;
  const inlineId = 'abcdef0123456789abcdef0123456789';
  const payload = Buffer.from(JSON.stringify({
    id: inlineId, mode: 'complete', prefix: 'const x = ', selection: '', suffix: ';', instruction: '', language: 'typescript', sessionId,
  })).toString('base64');
  const beforeInline = chatPosts().length;
  send('prompt', 'inline-req', { message: `/pomp-inline ${payload}` });
  const inlinePrefix = 'pomp-inline-result:';
  await wait(f => f.method === 'notify' && f.message?.startsWith(inlinePrefix) && JSON.parse(Buffer.from(f.message.slice(inlinePrefix.length), 'base64')).id === inlineId);
  const inlineSent = chatPosts().at(-1)?.body;
  assert.ok(chatPosts().length > beforeInline && inlineSent, 'inline completion must reach local server');
  assert.equal(inlineSent.enable_thinking, false, 'inline completion must send enable_thinking=false');
  assert.equal(inlineSent.reasoning_effort, undefined, 'inline completion must omit reasoning_effort');
  assert.equal(inlineSent.chat_template_kwargs?.enable_thinking, false);
  assert.equal(inlineSent.chat_template_kwargs?.reasoning_effort, undefined);

  // Each stage is a separate tool-free helper request, with its own delimited catalog.
  for (const [mode, id, candidate] of [
    ['rule-select', '0123456789abcdef0123456789abcdef', { id: 'rule:0', name: 'SQL', body: 'In migrations, include rollback.' }],
    ['knowledge-select', '1123456789abcdef0123456789abcdef', { id: '11111111111111111111111111111111', name: 'DB', summary: 'Use reversible SQL migrations.' }],
  ]) {
    const request = Buffer.from(JSON.stringify({ id, mode, prefix: 'Fix SQL migration script\nTarget file: db/migrate.sql',
      selection: JSON.stringify([candidate]), suffix: '', instruction: '', language: '', sessionId })).toString('base64');
    const before = chatPosts().length;
    send('prompt', 'inline-' + mode, { message: `/pomp-inline ${request}` });
    const frame = await wait(f => f.method === 'notify' && f.message?.startsWith(inlinePrefix) && JSON.parse(Buffer.from(f.message.slice(inlinePrefix.length), 'base64')).id === id);
    const result = JSON.parse(Buffer.from(frame.message.slice(inlinePrefix.length), 'base64'));
    assert.equal(result.error, undefined, `${mode} returned error: ${result.error}`);
    const sent = chatPosts().at(-1)?.body;
    assert.ok(chatPosts().length > before && sent, `${mode} must reach local server`);
    assert.equal(sent.enable_thinking, false);
    assert.equal(sent.reasoning_effort, undefined);
    const content = JSON.stringify(sent.messages);
    assert.match(content, /<user_request>[\s\S]*db\/migrate\.sql/);
    if (mode === 'rule-select') {
      assert.match(content, /<rule_candidates>[\s\S]*In migrations, include rollback\./);
      assert.doesNotMatch(content, /<knowledge_candidates>/);
    } else {
      assert.match(content, /<knowledge_candidates>[\s\S]*Use reversible SQL migrations\./);
      assert.doesNotMatch(content, /<rule_candidates>|In migrations, include rollback\./);
    }
  }
});

test('Ollama local server discovers thinking, vision, and context length from /api/show', async t => {
  const modelId = 'custom-vision-thinker:14b';
  const { send, wait } = await loopback(t, 'openai-completions', {
    address: '/v1',
    modelId,
    modelsBody: {
      object: 'list',
      data: [{ id: modelId, object: 'model', owned_by: 'library' }],
    },
    ollamaShow: {
      [modelId]: {
        capabilities: ['completion', 'tools', 'thinking', 'vision'],
        model_info: { 'qwen2.context_length': 131072 },
      },
    },
  });
  send('get_available_models', 'models');
  const listed = await wait(f => f.id === 'models');
  const model = (listed.data?.models ?? listed.data ?? []).find(row => row.provider === 'local-proof' && row.id === modelId);
  assert.ok(model, 'Ollama model should be listed');
  assert.equal(model.reasoning, true);
  assert.deepEqual(model.thinking?.efforts, ['low', 'medium', 'high']);
  assert.deepEqual(model.input, ['text', 'image']);
  assert.equal(model.contextWindow, 131072);
  send('get_available_thinking_levels', 'levels');
  const levels = (await wait(f => f.id === 'levels')).data;
  assert.deepEqual(levels?.levels ?? levels, ['off', 'low', 'medium', 'high']);
});

test('local server closed before turn fails fast with unreachable notification', async t => {
  const { send, wait, frames, port, closeServer } = await loopback(t, 'openai-completions', { address: '/v1' });
  await closeServer();
  const started = Date.now();
  send('prompt', 'p-down', { message: 'Are you still there?' });
  const result = await wait(f => f.type === 'prompt_result' && f.id === 'p-down');
  const elapsedMs = Date.now() - started;
  assert.ok(elapsedMs < 8000, `expected fast disconnect failure (<8s), took ${elapsedMs}ms`);
  assert.equal(result.status, 'aborted');
  assert.equal(result.sessionSettled, true);
  const prefix = 'pomp-local-models-unreachable:';
  const note = frames.find(f => f.type === 'extension_ui_request' && f.method === 'notify' && f.message?.startsWith(prefix));
  assert.ok(note, 'expected pomp-local-models-unreachable host notification');
  const payload = JSON.parse(Buffer.from(note.message.slice(prefix.length), 'base64').toString('utf8'));
  assert.equal(payload.provider, 'local-proof');
  assert.equal(payload.name, 'Loopback');
  assert.equal(payload.host, '127.0.0.1');
  assert.equal(payload.port, port);
  assert.equal(payload.code, 'ECONNREFUSED');
});

test('local server dying mid-stream fails fast on retry instead of hanging', async t => {
  const { send, wait, frames, port } = await loopback(t, 'openai-completions', {
    address: '/v1',
    onChat(req, res, { closeServer }) {
      res.writeHead(200, { 'content-type': 'text/event-stream' });
      res.write('data: ' + JSON.stringify({ id: 'c1', object: 'chat.completion.chunk', model: 'test-model', choices: [{ index: 0, delta: { role: 'assistant', content: 'partial...' }, finish_reason: null }] }) + '\n\n');
      setTimeout(() => {
        req.socket.destroy();
        void closeServer();
      }, 150);
    },
  });
  const started = Date.now();
  send('prompt', 'p-drop', { message: 'Stream then die.' });
  const result = await wait(f => f.type === 'prompt_result' && f.id === 'p-drop');
  const elapsedMs = Date.now() - started;
  assert.ok(elapsedMs < 8000, `expected fast mid-stream disconnect failure (<8s), took ${elapsedMs}ms`);
  assert.equal(result.sessionSettled, true);
  const prefix = 'pomp-local-models-unreachable:';
  const note = frames.find(f => f.type === 'extension_ui_request' && f.method === 'notify' && f.message?.startsWith(prefix));
  assert.ok(note, 'expected pomp-local-models-unreachable notification after server closed mid-stream');
  const payload = JSON.parse(Buffer.from(note.message.slice(prefix.length), 'base64').toString('utf8'));
  assert.equal(payload.port, port);
  assert.equal(payload.code, 'ECONNREFUSED');
});

test('local-models reports online, offline, HTTP error, empty, and recovery statuses at startup and refresh', async t => {
  const engine = findOmpEngine();
  await access(engine);
  const temp = await mkdtemp(join(tmpdir(), 'pomp-server-status-'));
  const env = Object.fromEntries(['PATH', 'SystemRoot', 'ComSpec', 'PATHEXT', 'TEMP', 'TMP'].filter(k => process.env[k]).map(k => [k, process.env[k]]));
  const cwd = join(temp, 'workspace'); await mkdir(cwd);
  for (const [key, dir] of Object.entries({ HOME: 'home', USERPROFILE: 'home', APPDATA: 'app', LOCALAPPDATA: 'local', XDG_DATA_HOME: 'data', XDG_CONFIG_HOME: 'config', XDG_CACHE_HOME: 'cache', XDG_STATE_HOME: 'state', OMP_AGENT_DIR: 'agent', PI_CODING_AGENT_DIR: 'agent', PI_NATIVE_CACHE_DIR: 'native' })) {
    env[key] = join(temp, dir); await mkdir(env[key], { recursive: true });
  }

  let liveMode = 'ok';
  const liveServer = createServer((req, res) => {
    const path = new URL(req.url, 'http://loopback').pathname;
    if (req.method === 'GET' && path === '/v1/models') {
      if (liveMode === 'auth') { res.writeHead(401).end('Unauthorized'); return; }
      if (liveMode === 'empty') { res.setHeader('content-type', 'application/json'); res.end(JSON.stringify({ object: 'list', data: [] })); return; }
      res.setHeader('content-type', 'application/json');
      res.end(JSON.stringify({ object: 'list', data: [{ id: 'shared-model', object: 'model', owned_by: 'loopback' }] }));
      return;
    }
    res.writeHead(404).end();
  });
  liveServer.listen(0, '127.0.0.1'); await once(liveServer, 'listening');
  const livePort = liveServer.address().port;

  // Bind and immediately close a second port to guarantee a fast ECONNREFUSED offline server.
  const deadProbe = createServer((_req, res) => res.end());
  deadProbe.listen(0, '127.0.0.1'); await once(deadProbe, 'listening');
  const deadPort = deadProbe.address().port;
  await new Promise(done => deadProbe.close(done));

  const servers = [
    { id: 'local-tailscale', name: 'Tailscale', address: `http://127.0.0.1:${livePort}/v1` },
    { id: 'local-lan', name: 'Local LAN', address: `http://127.0.0.1:${deadPort}/v1` },
  ];
  Object.assign(env, {
    OMP_SKIP_SETUP: '1', PI_AUTO_QA: '0', PI_AUTO_QA_PUSH: '0', PI_NO_TITLE: '1', POMP_HOST: '1',
    OMP_DAEMON_DIR: join(temp, 'daemon'),
    POMP_LOCAL_MODELS: JSON.stringify(servers),
  });
  const config = join(temp, 'tools.yml'); await writeFile(config, 'tools:\n  commands: false\n');
  await mkdir(env.OMP_DAEMON_DIR);
  const changes = watch(env.OMP_DAEMON_DIR, { signal: AbortSignal.timeout(20000) });
  const ready = (async () => { for await (const event of changes) if (event.filename === 'token') return; })();
  const daemon = spawn(engine, ['__omp_worker_daemon'], { cwd: env.OMP_DAEMON_DIR, env: { ...env, OMP_DAEMON_IDLE_GRACE_MS: '120000' }, windowsHide: true, stdio: 'ignore' });
  const daemonClosed = once(daemon, 'close');
  let closeClient;
  let liveClosed = false;
  const closeLive = async () => {
    if (liveClosed) return;
    liveClosed = true;
    liveServer.closeAllConnections();
    await new Promise(done => liveServer.close(done));
  };
  t.after(async () => {
    try { await closeClient?.(); } finally {
      await closeLive();
      daemon.kill(); await daemonClosed;
      await rm(temp, { recursive: true, force: true, maxRetries: 3 });
    }
  });
  await Promise.race([ready, daemonClosed.then(() => { throw Error('Private daemon exited before startup'); })]);
  const child = spawn(engine, ['--mode', 'rpc-ui', '--cwd', cwd, '--session-dir', join(temp, 'sessions'), '--config', config, '--no-extensions', '--no-skills', '--no-rules', '--no-context-files',
    '-e', resolve('src/Pomp.OmpExtension/extensions/local-models.ts'),
    '--model', 'local-tailscale/shared-model'], { cwd, env, windowsHide: true, stdio: 'pipe' });
  const closed = once(child, 'close');
  let stderr = ''; child.stderr.on('data', c => stderr = (stderr + c).slice(-1500));
  const frames = [], changed = new EventEmitter();
  createInterface({ input: child.stdout }).on('line', line => { try { frames.push(JSON.parse(line)); } catch { return; } changed.emit('frame'); });
  closeClient = async () => {
    child.stdin.end(); const kill = setTimeout(() => child.kill(), 2000);
    try { await closed; } finally { clearTimeout(kill); }
  };
  const send = (type, id, payload = {}) => child.stdin.write(JSON.stringify({ type, id, ...payload }) + '\n');
  const wait = async match => {
    const signal = AbortSignal.timeout(40000); let next = 0;
    for (;;) {
      while (next < frames.length) { const frame = frames[next++]; if (match(frame)) return frame; if (frame.type === 'extension_error') assert.fail(JSON.stringify(frame)); }
      try { await once(changed, 'frame', { signal }); } catch { assert.fail(`No matching frame; ${stderr}`); }
    }
  };
  await wait(f => f.type === 'ready');
  send('negotiate_protocol', 'hello', { protocolVersion: 2 });
  await wait(f => f.id === 'hello' && f.success);

  const statusPrefix = 'pomp-local-models-status:';
  const resultPrefix = 'pomp-local-models-result:';
  const startupFrame = await wait(f => f.type === 'extension_ui_request' && f.method === 'notify' && f.message?.startsWith(statusPrefix));
  const startup = JSON.parse(Buffer.from(startupFrame.message.slice(statusPrefix.length), 'base64').toString('utf8'));
  const byId = list => Object.fromEntries(list.map(row => [row.id, row]));
  const initial = byId(startup.statuses);
  assert.equal(initial['local-tailscale']?.status, 'online');
  assert.equal(initial['local-tailscale']?.models, 1);
  assert.equal(initial['local-lan']?.status, 'offline');
  assert.equal(initial['local-lan']?.code, 'ECONNREFUSED');

  const refresh = async reqHex => {
    send('prompt', `r-${reqHex}`, { message: `/pomp-local-models ${reqHex}` });
    const ack = await wait(f => f.type === 'response' && f.id === `r-${reqHex}`);
    assert.ok(ack.success, ack.error);
    const frame = await wait(f => f.type === 'extension_ui_request' && f.method === 'notify' && f.message?.startsWith(resultPrefix) &&
      JSON.parse(Buffer.from(f.message.slice(resultPrefix.length), 'base64').toString('utf8')).id === reqHex);
    return JSON.parse(Buffer.from(frame.message.slice(resultPrefix.length), 'base64').toString('utf8'));
  };

  // HTTP 401 on live server -> offline with HTTP_401.
  liveMode = 'auth';
  const authRes = await refresh('11111111111111111111111111111111');
  assert.equal(byId(authRes.statuses)['local-tailscale']?.status, 'offline');
  assert.equal(byId(authRes.statuses)['local-tailscale']?.code, 'HTTP_401');

  // Empty model list -> online with models: 0.
  liveMode = 'empty';
  const emptyRes = await refresh('22222222222222222222222222222222');
  assert.equal(byId(emptyRes.statuses)['local-tailscale']?.status, 'online');
  assert.equal(byId(emptyRes.statuses)['local-tailscale']?.models, 0);

  // Shut down live server -> offline with ECONNREFUSED.
  await closeLive();
  const downRes = await refresh('33333333333333333333333333333333');
  assert.equal(byId(downRes.statuses)['local-tailscale']?.status, 'offline');
  assert.equal(byId(downRes.statuses)['local-tailscale']?.code, 'ECONNREFUSED');
  assert.equal(byId(downRes.statuses)['local-lan']?.status, 'offline');
});

test('local-models hot-syncs non-shared add, edit, key change, rebind, removal, and rejects forged sync without restart', { timeout: 90000 }, async t => {
  const engine = findOmpEngine();
  await access(engine);
  const temp = await mkdtemp(join(tmpdir(), 'pomp-local-hotsync-'));
  const env = Object.fromEntries(['PATH', 'SystemRoot', 'ComSpec', 'PATHEXT', 'TEMP', 'TMP'].filter(k => process.env[k]).map(k => [k, process.env[k]]));
  const cwd = join(temp, 'workspace'); await mkdir(cwd);
  for (const [key, dir] of Object.entries({ HOME: 'home', USERPROFILE: 'home', APPDATA: 'app', LOCALAPPDATA: 'local', XDG_DATA_HOME: 'data', XDG_CONFIG_HOME: 'config', XDG_CACHE_HOME: 'cache', XDG_STATE_HOME: 'state', OMP_AGENT_DIR: 'agent', PI_CODING_AGENT_DIR: 'agent', PI_NATIVE_CACHE_DIR: 'native' })) {
    env[key] = join(temp, dir); await mkdir(env[key], { recursive: true });
  }

  let dispatched = false, childReply;
  const startMockServer = async (modelId, expectedKey, replyText, port = 0) => {
    const authHeaders = [];
    let chatHits = 0, listHits = 0;
    const srv = createServer((req, res) => {
      const url = new URL(req.url, 'http://loopback');
      const chunks = []; req.on('data', c => chunks.push(c));
      req.on('end', () => {
        if (req.method === 'GET' && url.pathname === '/v1/models') {
          listHits++;
          if (expectedKey && req.headers.authorization !== `Bearer ${expectedKey}`) { res.writeHead(401).end(); return; }
          res.setHeader('content-type', 'application/json');
          res.end(JSON.stringify({ object: 'list', data: [{ id: modelId, object: 'model', owned_by: 'loopback' }] }));
          return;
        }
        if (req.method === 'POST' && url.pathname === '/v1/chat/completions') {
          chatHits++;
          authHeaders.push(req.headers.authorization);
          if (expectedKey && req.headers.authorization !== `Bearer ${expectedKey}`) { res.writeHead(401).end(); return; }
          res.setHeader('content-type', 'text/event-stream');
          const body = JSON.parse(Buffer.concat(chunks).toString('utf8'));
          const input = JSON.stringify(body.messages.filter(m => m.role === 'user'));
          let delta = { role: 'assistant', content: replyText };
          if (input.includes('CHECK_CHILD_ROUTE') && body.tools?.length) {
            childReply = replyText;
          } else if (!dispatched && input.includes('Launch a worker') && body.tools?.some(t => t.function.name === 'task')) {
            dispatched = true;
            const args = { context: 'Read-only check.', tasks: [{ agent: 'scout', task: 'CHECK_CHILD_ROUTE: reply with OK.', solutionSpace: 'one answer' }] };
            delta = { role: 'assistant', tool_calls: [{ index: 0, id: 'child', type: 'function', function: { name: 'task', arguments: JSON.stringify(args) } }] };
          }
          const id = 'chatcmpl-' + chatHits;
          const chunk = delta => `data: ${JSON.stringify({ id, object: 'chat.completion.chunk', created: 0, model: modelId, choices: [{ index: 0, delta, finish_reason: null }] })}\n\n`;
          res.end(
            chunk(delta)
            + `data: ${JSON.stringify({ id, object: 'chat.completion.chunk', created: 0, model: modelId, choices: [{ index: 0, delta: {}, finish_reason: delta.tool_calls ? 'tool_calls' : 'stop' }], usage: { prompt_tokens: 4, completion_tokens: 2, total_tokens: 6 } })}\n\n`
            + 'data: [DONE]\n\n',
          );
          return;
        }
        res.writeHead(404).end();
      });
    });
    srv.listen(port, '127.0.0.1'); await once(srv, 'listening');
    return {
      address: `http://127.0.0.1:${srv.address().port}/v1`,
      hits: () => chatHits,
      lists: () => listHits,
      authHeaders,
      close: () => { srv.closeAllConnections(); return new Promise(done => srv.close(done)); },
    };
  };

  const sharedSrv = await startMockServer('shared-only', 'shared-key', 'SHARED_OK');
  const srvA = await startMockServer('alpha', 'key-alpha', 'FROM_A');
  const srvB = await startMockServer('alpha', 'key-beta', 'FROM_B');
  const deadProbe = createServer((_req, res) => res.end());
  deadProbe.listen(0, '127.0.0.1'); await once(deadProbe, 'listening');
  const deadPort = deadProbe.address().port;
  const deadAddress = `http://127.0.0.1:${deadPort}/v1`;
  let recovered;
  await new Promise(done => deadProbe.close(done));

  const syncToken = 'a'.repeat(64);
  const sign = (reqId, encoded) => createHmac('sha256', syncToken).update(`${reqId}\n${encoded}`).digest('hex');

  Object.assign(env, {
    OMP_SKIP_SETUP: '1', PI_AUTO_QA: '0', PI_AUTO_QA_PUSH: '0', PI_NO_TITLE: '1', POMP_HOST: '1',
    OMP_DAEMON_DIR: join(temp, 'daemon'),
    POMP_LOCAL_MODELS_TOKEN: syncToken,
    POMP_LOCAL_MODELS: JSON.stringify([
      { id: 'local-shared', name: 'Shared PC', address: sharedSrv.address, key: 'shared-key', shared: true },
      { id: 'local-old', name: 'Removed after launch', address: srvA.address, key: 'key-alpha' },
    ]),
  });
  const config = join(temp, 'tools.yml');
  await writeFile(config, 'tools:\n  commands: false\ntask:\n  agentModelOverrides:\n    scout: local-hot/alpha\n');
  await mkdir(env.OMP_DAEMON_DIR);
  const changes = watch(env.OMP_DAEMON_DIR, { signal: AbortSignal.timeout(20000) });
  const ready = (async () => { for await (const event of changes) if (event.filename === 'token') return; })();
  const daemon = spawn(engine, ['__omp_worker_daemon'], { cwd: env.OMP_DAEMON_DIR, env: { ...env, OMP_DAEMON_IDLE_GRACE_MS: '120000' }, windowsHide: true, stdio: 'ignore' });
  const daemonClosed = once(daemon, 'close');
  let closeClient;
  t.after(async () => {
    try { await closeClient?.(); } finally {
      await Promise.all([sharedSrv.close(), srvA.close(), srvB.close(), recovered?.close()]);
      daemon.kill(); await daemonClosed;
      await rm(temp, { recursive: true, force: true, maxRetries: 3 });
    }
  });
  await Promise.race([ready, daemonClosed.then(() => { throw Error('Private daemon exited before startup'); })]);
  const child = spawn(engine, ['--mode', 'rpc-ui', '--cwd', cwd, '--session-dir', join(temp, 'sessions'), '--config', config, '--no-extensions', '--no-skills', '--no-rules', '--no-context-files',
    '-e', resolve('src/Pomp.OmpExtension/extensions/local-models.ts'),
    '-e', resolve('src/Pomp.OmpExtension/extensions/inline.ts'),
    '--tools', 'read,task,wait', '--model', 'local-shared/shared-only'], { cwd, env, windowsHide: true, stdio: 'pipe' });
  const closed = once(child, 'close');
  let stderr = ''; child.stderr.on('data', c => stderr = (stderr + c).slice(-1500));
  const frames = [], changed = new EventEmitter();
  createInterface({ input: child.stdout }).on('line', line => { try { frames.push(JSON.parse(line)); } catch { return; } changed.emit('frame'); });
  closeClient = async () => {
    child.stdin.end(); const kill = setTimeout(() => child.kill(), 2000);
    try { await closed; } finally { clearTimeout(kill); }
  };
  const send = (type, id, payload = {}) => child.stdin.write(JSON.stringify({ type, id, ...payload }) + '\n');
  const wait = async (match, from = 0) => {
    const signal = AbortSignal.timeout(40000); let next = from;
    for (;;) {
      while (next < frames.length) { const frame = frames[next++]; if (match(frame)) return frame; if (frame.type === 'extension_error') assert.fail(JSON.stringify(frame)); }
      try { await once(changed, 'frame', { signal }); } catch {
        const trace = frames.slice(from).filter(f => ['subagent_lifecycle', 'tool_execution_end', 'prompt_result'].includes(f.type));
        assert.fail(`No matching frame for ${match}; ${JSON.stringify(trace.slice(-5)).slice(-1200)}; ${stderr}`);
      }
    }
  };
  await wait(f => f.type === 'ready');
  send('negotiate_protocol', 'hello', { protocolVersion: 2 });
  await wait(f => f.id === 'hello' && f.success);

  const resultPrefix = 'pomp-local-models-result:';
  const unreachablePrefix = 'pomp-local-models-unreachable:';
  const listModels = async reqId => {
    send('get_available_models', reqId);
    const res = await wait(f => f.type === 'response' && f.id === reqId);
    assert.ok(res.success, res.error);
    return (res.data?.models ?? res.data ?? []).map(m => `${m.provider}/${m.id}`);
  };
  const syncNonShared = async (reqHex, list) => {
    let message = `/pomp-local-models ${reqHex}`;
    if (list) {
      const encoded = Buffer.from(JSON.stringify(list)).toString('base64');
      message += ` sync ${sign(reqHex, encoded)} ${encoded}`;
    }
    send('prompt', `sync-${reqHex}`, { message });
    const ack = await wait(f => f.type === 'response' && f.id === `sync-${reqHex}`);
    assert.ok(ack.success, ack.error);
    const frame = await wait(f => f.type === 'extension_ui_request' && f.method === 'notify' && f.message?.startsWith(resultPrefix) &&
      JSON.parse(Buffer.from(f.message.slice(resultPrefix.length), 'base64').toString('utf8')).id === reqHex);
    return JSON.parse(Buffer.from(frame.message.slice(resultPrefix.length), 'base64').toString('utf8'));
  };

  // 1. Forged sync signature must be silently ignored (no provider added).
  const forgedEncoded = Buffer.from(JSON.stringify([{ id: 'local-evil', name: 'Evil', address: srvA.address }])).toString('base64');
  send('prompt', 'forged', { message: `/pomp-local-models aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa sync ${'0'.repeat(64)} ${forgedEncoded}` });
  const forgedAck = await wait(f => f.type === 'response' && f.id === 'forged');
  assert.ok(forgedAck.success);
  const afterForged = await listModels('m-forged');
  assert.ok(afterForged.includes('local-shared/shared-only'));
  assert.ok(!afterForged.some(id => id.startsWith('local-evil/')), 'Forged sync must not register a provider');

  // 2. Authenticated sync adds non-shared local-hot -> Server A while preserving shared server.
  const added = await syncNonShared('11111111111111111111111111111111', [
    { id: 'local-hot', name: 'Hot A', address: srvA.address, key: 'key-alpha' },
  ]);
  const addedById = Object.fromEntries(added.statuses.map(s => [s.id, s]));
  assert.equal(addedById['local-shared']?.status, 'online');
  assert.equal(addedById['local-hot']?.status, 'online');
  assert.equal(addedById['local-hot']?.models, 1);
  const modelsAfterAdd = await listModels('m-add');
  assert.ok(modelsAfterAdd.includes('local-shared/shared-only') && modelsAfterAdd.includes('local-hot/alpha'));

  // Select local-hot/alpha and send a real turn -> must hit Server A with key-alpha.
  send('set_model', 'sel-a', { provider: 'local-hot', modelId: 'alpha' });
  assert.ok((await wait(f => f.type === 'response' && f.id === 'sel-a')).success);
  const beforeTurnA = frames.length;
  send('prompt', 'turn-a', { message: 'hello a' });
  await wait(f => f.type === 'agent_end', beforeTurnA);
  assert.equal(srvA.hits(), 1);
  assert.equal(srvA.authHeaders[0], 'Bearer key-alpha');

  // 3. Authenticated sync edits local-hot -> Server B (new address + new key, same model id) -> rebinds active model with zero restart.
  const edited = await syncNonShared('22222222222222222222222222222222', [
    { id: 'local-hot', name: 'Hot B', address: srvB.address, key: 'key-beta' },
  ]);
  assert.equal(Object.fromEntries(edited.statuses.map(s => [s.id, s]))['local-hot']?.status, 'online');
  const beforeTurnB = frames.length;
  send('prompt', 'turn-b', { message: 'hello b' });
  await wait(f => f.type === 'agent_end', beforeTurnB);
  assert.equal(srvA.hits(), 1, 'Edited server must not send traffic to previous endpoint');
  assert.equal(srvB.hits(), 1, 'Active model must rebind to updated endpoint without restart');
  assert.equal(srvB.authHeaders[0], 'Bearer key-beta');

  // Verify inline.ts matchesServer sees the live edited Server B hash and rejects Server A's stale hash.
  send('get_state', 'st-inline');
  const stRes = await wait(f => f.type === 'response' && f.id === 'st-inline');
  const sessionId = stRes.data.sessionId;
  const inlinePrefix = 'pomp-inline-result:';
  const staleHash = createHash('sha256').update(`${srvA.address}\nopenai-completions`).digest('hex');
  const staleInlineReq = Buffer.from(JSON.stringify({
    id: '55555555555555555555555555555555', mode: 'knowledge-batch', model: 'local-hot/alpha',
    serverHash: staleHash, permit: '66666666666666666666666666666666', sessionId,
    prefix: 'Name', selection: 'Notes', suffix: '', instruction: '', language: '',
  })).toString('base64');
  const beforeInline = frames.length;
  send('prompt', 'inline-stale', { message: `/pomp-inline ${staleInlineReq}` });
  const staleInlineNote = await wait(f => f.type === 'extension_ui_request' && f.method === 'notify' && f.message?.startsWith(inlinePrefix), beforeInline);
  const staleInlineResult = JSON.parse(Buffer.from(staleInlineNote.message.slice(inlinePrefix.length), 'base64').toString('utf8'));
  assert.equal(staleInlineResult.error, 'model-unavailable', 'inline.ts must reject stale pre-edit serverHash without restart');

  let inlineSerial = 0;
  const inline = async (mode, extra = {}) => {
    const id = (++inlineSerial).toString(16).padStart(32, '0');
    const data = { id, mode, sessionId, prefix: 'private code', selection: 'private notes', suffix: '', instruction: '', language: 'C#', ...extra };
    const start = frames.length;
    send('prompt', `inline-${id}`, { message: '/pomp-inline ' + Buffer.from(JSON.stringify(data)).toString('base64') });
    const note = await wait(f => f.method === 'notify' && f.message?.startsWith(inlinePrefix), start);
    const answer = JSON.parse(Buffer.from(note.message.slice(inlinePrefix.length), 'base64'));
    assert.equal(answer.id, id);
    return answer;
  };
  assert.equal((await inline('complete', { localServerSyncPending: true })).error, 'model-unavailable');
  // A reachable replacement with a different roster must not lend its key to the old chat model.
  await syncNonShared('a1'.repeat(16), [{ id: 'local-hot', name: 'Other', address: sharedSrv.address, key: 'shared-key' }]);
  assert.equal((await inline('edit', { model: '@chat' })).error, 'model-unavailable');
  assert.equal(srvB.hits(), 1);
  assert.equal(sharedSrv.hits(), 0);

  // 4. Editing local-hot to an offline address clears old models and refuses sending to Server B.
  const offlineRes = await syncNonShared('33333333333333333333333333333333', [
    { id: 'local-hot', name: 'Hot Dead', address: deadAddress, key: 'key-recovered' },
  ]);
  assert.equal(Object.fromEntries(offlineRes.statuses.map(s => [s.id, s]))['local-hot']?.status, 'offline');
  assert.ok(!(await listModels('m-offline')).includes('local-hot/alpha'), 'Edited offline server must not retain old endpoint models');
  for (const mode of ['complete', 'edit', 'caption', 'prompt', 'rule-select', 'knowledge-select']) {
    assert.equal((await inline(mode)).error, 'model-unavailable', mode);
  }
  const beforeOfflineTurn = frames.length;
  send('prompt', 'turn-offline', { message: 'should fail fast' });
  const offlineNote = await wait(f => f.type === 'extension_ui_request' && f.method === 'notify' && f.message?.startsWith(unreachablePrefix), beforeOfflineTurn);
  const offlinePayload = JSON.parse(Buffer.from(offlineNote.message.slice(unreachablePrefix.length), 'base64').toString('utf8'));
  assert.equal(offlinePayload.provider, 'local-hot');
  assert.equal(offlinePayload.code, 'ECONNREFUSED');
  await wait(f => f.type === 'agent_end' || f.type === 'prompt_result', beforeOfflineTurn);
  assert.equal(srvB.hits(), 1, 'Stale model must not hit previous server B after endpoint edit');

  // No second edit, set_model or restart: an ordinary listing should reconnect the still-selected model.
  recovered = await startMockServer('alpha', 'key-recovered', 'RECOVERED', deadPort);
  const refreshed = await syncNonShared('a2'.repeat(16));
  assert.equal(refreshed.statuses.find(s => s.id === 'local-hot').status, 'online');
  assert.equal((await inline('caption', { model: '@chat' })).text, 'RECOVERED');
  const beforeRecovery = frames.length;
  send('prompt', 'turn-recovered', { message: 'hello again' });
  await wait(f => f.type === 'agent_end', beforeRecovery);
  assert.deepEqual(recovered.authHeaders, ['Bearer key-recovered', 'Bearer key-recovered']);
  assert.equal(srvB.hits(), 1);

  // Rebinding the extension for an actual worker must neither probe the removed launch server nor reset inline routing.
  send('set_subagent_subscription', 'listen', { level: 'progress' });
  await wait(f => f.id === 'listen' && f.success);
  const oldLists = srvA.lists();
  const beforeChild = frames.length;
  send('prompt', 'turn-child', { message: 'Launch a worker' });
  const started = await wait(f => f.type === 'subagent_lifecycle' && f.payload.status === 'started', beforeChild);
  const finished = await wait(f => f.type === 'subagent_lifecycle' && f.payload.id === started.payload.id && f.payload.status !== 'started', beforeChild);
  assert.equal(finished.payload.status, 'completed', JSON.stringify(finished.payload));
  assert.equal(childReply, 'RECOVERED', 'The worker must use the new address and credential');
  await wait(f => f.type === 'session_settled', beforeChild);
  assert.equal(srvA.lists(), oldLists, 'A worker probed the removed launch address');
  assert.equal((await inline('caption')).text, 'RECOVERED');
  assert.ok(recovered.authHeaders.every(value => value === 'Bearer key-recovered'));
  const beforeRemoval = recovered.hits();

  // 5. Removing local-hot unregisters it while keeping local-shared and blocks stale inline and chat requests.
  const removed = await syncNonShared('44444444444444444444444444444444', []);
  assert.deepEqual(removed.statuses.map(s => s.id), ['local-shared']);
  const modelsAfterRemove = await listModels('m-remove');
  assert.ok(modelsAfterRemove.includes('local-shared/shared-only'));
  assert.ok(!modelsAfterRemove.some(id => id.startsWith('local-hot/')));
  assert.equal((await inline('complete')).error, 'model-unavailable');
  const beforeRemovedTurn = frames.length;
  send('prompt', 'turn-removed', { message: 'should reject removed provider' });
  const rejected = await wait(f =>
    (f.type === 'response' && f.id === 'turn-removed' && f.success === false)
    || (f.type === 'prompt_result' && f.id === 'turn-removed' && f.error)
    || (f.type === 'extension_ui_request' && f.method === 'notify' && f.message?.startsWith(unreachablePrefix)), beforeRemovedTurn);
  assert.ok(rejected, 'Prompt on removed local server must be rejected');
  if (rejected.type === 'response' || rejected.type === 'prompt_result') {
    assert.match(String(rejected.error ?? ''), /No API key found for local-hot/i);
  } else {
    const removedPayload = JSON.parse(Buffer.from(rejected.message.slice(unreachablePrefix.length), 'base64').toString('utf8'));
    assert.equal(removedPayload.code, 'SERVER_REMOVED');
  }
  assert.equal(srvB.hits(), 1);
  assert.equal(recovered.hits(), beforeRemoval);

  // A legal Windows launch value can exceed both the old sync and status limits after UTF-8/Base64 encoding.
  const korean = Array.from({ length: 16 }, (_, i) => ({
    id: `local-kr-${i}`, name: `한글 서버 ${i}`, address: `${srvA.address}/${'가'.repeat(1450)}/${i}/v1`,
  }));
  let padding = 30000 - JSON.stringify(korean).length;
  for (const row of korean) {
    const length = Math.min(500, padding);
    row.address = row.address.replace('/v1/', `/v1/${'a'.repeat(length)}`);
    padding -= length;
  }
  const json = JSON.stringify(korean);
  assert.equal(json.length, 30000);
  assert.ok(Buffer.from(json).toString('base64').length > 65536);
  const unicode = await syncNonShared('a3'.repeat(16), korean);
  assert.equal(unicode.failed, undefined);
  assert.deepEqual(unicode.statuses.filter(s => s.id.startsWith('local-kr-')).map(s => s.address), korean.map(s => s.address));
  korean[0].name += 'x';
  assert.equal((await syncNonShared('a4'.repeat(16), korean)).failed, true);
  assert.ok((await listModels('after-oversize')).includes('local-shared/shared-only'));
});
