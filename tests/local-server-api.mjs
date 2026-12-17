// node --test tests/local-server-api.mjs — the bundled engine against loopback model servers; no real profile, no provider account.
//
// A model server saved in the account tab speaks one of three API formats (extensions/local-models.ts). For each, a loopback server
// that speaks only that format: the engine has to list its models, send the turn to that format's endpoint with the saved key, and
// show the reply.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once, EventEmitter } from 'node:events';
import { createServer } from 'node:http';
import { access, mkdir, mkdtemp, readFile, rm, watch, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { createInterface } from 'node:readline';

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

/** Real bundled engine, private profile and only a loopback model server. */
async function loopback(t, format, { saved, address, extensions = [], modelId = 'test-model', modelsBody, propsBody, ollamaShow, onChat } = {}) {
  const version = (await readFile('engines/omp/engine.props', 'utf8')).match(/<PompOmpVersion>([^<]+)/)[1];
  const engine = process.env.POMP_TEST_ENGINE ?? resolve('artifacts/engines/omp', version, 'omp.exe');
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

  // With base thinking off, Persistent mode with persistentThinking='high' must NOT be rewritten back to off.
  send('set_thinking_level', 'set-off-again', { level: 'off' });
  assert.ok((await wait(f => f.id === 'set-off-again')).success);
  send('set_pomp_mode', 'mode-p', { mode: 'persistent', maxMinutes: 60, tokenLimit: 0, inherit: false, persistentThinking: 'high' });
  const modeRes = await wait(f => f.id === 'mode-p');
  assert.ok(modeRes.success, `persistent mode failed: ${modeRes.error}`);
  const beforePersistent = chatPosts().length;
  send('prompt', 'p-persistent', { message: 'Persistent high check' });
  await wait(f => f.type === 'prompt_result' && f.id === 'p-persistent');
  const persistentSent = chatPosts().at(-1)?.body;
  assert.ok(chatPosts().length > beforePersistent && persistentSent);
  assert.equal(persistentSent.enable_thinking, true, 'persistent high must keep enable_thinking=true');
  assert.equal(persistentSent.reasoning_effort, 'high', 'persistent high must send reasoning_effort=high');
  send('set_pomp_mode', 'mode-n', { mode: 'normal' });
  assert.ok((await wait(f => f.id === 'mode-n')).success);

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

  // knowledge-select mode must also disable Qwen4 reasoning and send delimited request + candidates.
  const selectId = '0123456789abcdef0123456789abcdef';
  const selectPayload = Buffer.from(JSON.stringify({
    id: selectId,
    mode: 'knowledge-select',
    prefix: 'Fix SQL migration script\nActive file: db/migrate.sql',
    selection: JSON.stringify([{ id: '11111111111111111111111111111111', name: 'DB', summary: 'Use reversible SQL migrations.' }]),
    suffix: '',
    instruction: '',
    language: '',
    sessionId,
  })).toString('base64');
  const beforeSelect = chatPosts().length;
  send('prompt', 'inline-ks', { message: `/pomp-inline ${selectPayload}` });
  const selectFrame = await wait(f => f.method === 'notify' && f.message?.startsWith(inlinePrefix) && JSON.parse(Buffer.from(f.message.slice(inlinePrefix.length), 'base64')).id === selectId);
  const selectResult = JSON.parse(Buffer.from(selectFrame.message.slice(inlinePrefix.length), 'base64'));
  assert.equal(selectResult.error, undefined, `knowledge-select returned error: ${selectResult.error}`);
  const selectSent = chatPosts().at(-1)?.body;
  assert.ok(chatPosts().length > beforeSelect && selectSent, 'knowledge-select must reach local server');
  assert.equal(selectSent.enable_thinking, false, 'knowledge-select must disable thinking');
  assert.equal(selectSent.reasoning_effort, undefined, 'knowledge-select must omit reasoning_effort');
  const userContent = JSON.stringify(selectSent.messages ?? []);
  assert.match(userContent, /<user_request>/);
  assert.match(userContent, /<knowledge_candidates>/);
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
  const version = (await readFile('engines/omp/engine.props', 'utf8')).match(/<PompOmpVersion>([^<]+)/)[1];
  const engine = process.env.POMP_TEST_ENGINE ?? resolve('artifacts/engines/omp', version, 'omp.exe');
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
