// node --test tests/reasoning-engine.mjs — installed official omp, the POMP extension and its provider adapters on loopback. No account.
//
// The host owns the mode: it offers its worker tools with set_host_tools, sets the mode with /pomp-mode, and sets thinking and
// Fast with omp's own RPCs.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { EventEmitter, once } from 'node:events';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import test from 'node:test';
import { findOmpEngine } from './lib/omp-engine.mjs';

const gemini = 'gemini-2.5-flash';
const SLEEP = { duration_ms: 60000 };

/** One reply per wire format: a short text, or a `sleep` call. */
function answerOpenAI(res, seq, model, sleep) {
  res.writeHead(200, { 'content-type': 'text/event-stream' });
  let sequence_number = 0;
  const emit = (type, data) => res.write(`event: ${type}\ndata: ${JSON.stringify({ type, sequence_number: sequence_number++, ...data })}\n\n`);
  const response = { id: 'resp_' + seq, object: 'response', created_at: Math.floor(Date.now() / 1000), model };
  emit('response.created', { response: { ...response, status: 'in_progress', output: [] } });
  const text = { type: 'output_text', text: 'loopback reply', annotations: [] };
  const item = sleep
    ? { type: 'function_call', id: 'fc_' + seq, call_id: 'call' + seq, name: 'sleep', arguments: JSON.stringify(SLEEP) }
    : { type: 'message', id: 'msg_' + seq, role: 'assistant', content: [text] };
  const ref = { output_index: 0, item_id: item.id };
  emit('response.output_item.added', { output_index: 0, item: { ...item, status: 'in_progress', ...(sleep ? { arguments: '' } : { content: [] }) } });
  if (sleep) {
    emit('response.function_call_arguments.delta', { ...ref, delta: item.arguments });
    emit('response.function_call_arguments.done', { ...ref, arguments: item.arguments });
  } else {
    emit('response.content_part.added', { ...ref, content_index: 0, part: { ...text, text: '' } });
    emit('response.output_text.delta', { ...ref, content_index: 0, delta: text.text });
    emit('response.output_text.done', { ...ref, content_index: 0, text: text.text });
    emit('response.content_part.done', { ...ref, content_index: 0, part: text });
  }
  const done = { ...item, status: 'completed' };
  emit('response.output_item.done', { output_index: 0, item: done });
  emit('response.completed', { response: { ...response, status: 'completed', output: [done], usage: { input_tokens: 10, output_tokens: 2, total_tokens: 12 } } });
  res.end();
}

function answerClaude(res, seq, model, sleep) {
  res.writeHead(200, { 'content-type': 'text/event-stream' });
  const emit = (type, data) => res.write(`event: ${type}\ndata: ${JSON.stringify({ type, ...data })}\n\n`);
  emit('message_start', { message: { id: `msg_${seq}`, type: 'message', role: 'assistant', model, content: [], stop_reason: null, stop_sequence: null, usage: { input_tokens: 10, output_tokens: 0 } } });
  if (sleep) {
    emit('content_block_start', { index: 0, content_block: { type: 'tool_use', id: `toolu_${seq}`, name: 'sleep', input: {} } });
    emit('content_block_delta', { index: 0, delta: { type: 'input_json_delta', partial_json: JSON.stringify(SLEEP) } });
  } else {
    emit('content_block_start', { index: 0, content_block: { type: 'text', text: '' } });
    emit('content_block_delta', { index: 0, delta: { type: 'text_delta', text: 'loopback reply' } });
  }
  emit('content_block_stop', { index: 0 });
  emit('message_delta', { delta: { stop_reason: sleep ? 'tool_use' : 'end_turn', stop_sequence: null }, usage: { input_tokens: 10, output_tokens: 2 } });
  emit('message_stop', {});
  res.end();
}

function answerGemini(res, seq, model, sleep) {
  res.writeHead(200, { 'content-type': 'text/event-stream' });
  res.end(`data: ${JSON.stringify({ candidates: [{ content: { role: 'model', parts: [sleep ? { functionCall: { name: 'sleep', args: SLEEP } } : { text: 'loopback reply' }] }, finishReason: 'STOP' }],
    usageMetadata: { promptTokenCount: 10, candidatesTokenCount: 2, totalTokenCount: 12 } })}\n\n`);
}

/** Where each format carries the tools, the system prompt, the thinking level and the Fast tier. */
const openai = {
  tools: body => body.tools.map(tool => tool.name),
  // GPT-6.2+ on Responses carries the system prompt as a leading developer input item, older envelopes as `instructions`.
  system: body => JSON.stringify([body.instructions, ...body.input.filter(item => item.role === 'developer' || item.role === 'system')]),
  // GPT-6 can keep the original effort on the envelope and change it in the input.
  effort: body => body.input.findLast(item => item.type === 'configuration_update')?.reasoning?.effort ?? body.reasoning?.effort,
  tier: body => body.service_tier,
};
const claude = {
  tools: body => body.tools.map(tool => tool.name),
  system: body => JSON.stringify(body.system),
  effort: body => body.thinking?.type === 'adaptive' ? body.messages.findLast(msg => msg.output_config?.effort)?.output_config.effort ?? body.output_config?.effort : 'off',
};
const google = {
  tools: body => body.tools.flatMap(tool => tool.functionDeclarations ?? []).map(fn => fn.name),
  system: body => JSON.stringify(body.systemInstruction),
  effort: body => body.generationConfig.thinkingConfig?.thinkingBudget,
  tier: body => body.serviceTier,
};

test('the host\'s Fast, thinking, Persistent and Ultra settings reach OpenAI, Claude and Gemini, and a new session starts normal', { timeout: 120000 }, async t => {
  const exe = findOmpEngine();
  const root = await mkdtemp(join(tmpdir(), 'pomp-mode-rpc-'));
  const env = Object.fromEntries(['PATH', 'SystemRoot', 'ComSpec', 'PATHEXT', 'TEMP', 'TMP'].filter(k => process.env[k]).map(k => [k, process.env[k]]));
  for (const [key, folder] of Object.entries({ HOME: 'home', USERPROFILE: 'home', LOCALAPPDATA: 'local', APPDATA: 'app', XDG_DATA_HOME: 'data', XDG_CONFIG_HOME: 'config', XDG_CACHE_HOME: 'cache', XDG_STATE_HOME: 'state', OMP_AGENT_DIR: 'agent', PI_CODING_AGENT_DIR: 'agent', PI_NATIVE_CACHE_DIR: 'native', POMP_STATE_DIR: 'pomp' })) {
    env[key] = join(root, folder); await mkdir(env[key], { recursive: true });
  }
  const frames = [], calls = [], reported = [], events = new EventEmitter();
  let sleepNext = false, next = 0, stderr = '', ended = false;
  const server = createServer(async (req, res) => {
    const path = req.url.split('?')[0];
    const geminiModel = /^\/v1beta\/models\/([^/:]+):streamGenerateContent$/.exec(path)?.[1];
    const answer = path === '/v1/messages' ? answerClaude : path === '/v1/responses' ? answerOpenAI : geminiModel ? answerGemini : undefined;
    if (req.method !== 'POST' || !answer) return res.writeHead(404).end();
    let raw = ''; for await (const chunk of req) raw += chunk;
    const body = JSON.parse(raw);
    // Tool-free requests are omp's own side calls, not the turn.
    if (!body.tools?.length) return answer(res, 'side', body.model, false);
    calls.push(body);
    answer(res, calls.length, body.model ?? geminiModel, sleepNext);
    sleepNext = false;
    events.emit('change');
  });
  server.listen(0, '127.0.0.1'); await once(server, 'listening');
  const origin = `http://127.0.0.1:${server.address().port}`;
  await writeFile(join(env.OMP_AGENT_DIR, 'models.yml'), `providers:\n  openai:\n    baseUrl: ${origin}/v1\n  anthropic:\n    baseUrl: ${origin}\n  google:\n    baseUrl: ${origin}/v1beta\n`);
  const config = join(root, 'settings.yml');
  await writeFile(config, 'tools:\n  commands: false\nmcp:\n  shared: false\nbrowser:\n  enabled: false\nproviders:\n  openaiResponsesWebsockets: false\n');
  Object.assign(env, { POMP_HOST: '1', OMP_SKIP_SETUP: '1', PI_AUTO_QA: '0', PI_AUTO_QA_PUSH: '0', PI_NO_TITLE: '1', POMP_VERIFY_GATE: '0', OPENAI_API_KEY: 'local-only',
    ANTHROPIC_API_KEY: 'local-only', GEMINI_API_KEY: 'local-only', OMP_DAEMON_IDLE_GRACE_MS: '500', HTTPS_PROXY: 'http://127.0.0.1:1', HTTP_PROXY: 'http://127.0.0.1:1', NO_PROXY: '127.0.0.1,localhost' });
  const child = spawn(exe, ['--mode', 'rpc-ui', '--no-session', '--offline', '--no-extensions', '--no-context-files', '--no-rules', '--no-skills',
    '--config', config, '-e', resolve('src/Pomp.OmpExtension'), '--model', 'openai/gpt-6.3-astra'], { cwd: root, env, windowsHide: true });
  const closed = once(child, 'close');
  t.after(async () => {
    child.stdin.end(); const timer = setTimeout(() => child.kill(), 2000);
    try { await closed; } finally {
      clearTimeout(timer); server.closeAllConnections(); await new Promise(done => server.close(done));
      await rm(root, { recursive: true, force: true, maxRetries: 10, retryDelay: 150 });
    }
  });
  const send = frame => child.stdin.write(JSON.stringify(frame) + '\n');
  child.stderr.on('data', buf => stderr = (stderr + buf).slice(-1000));
  child.once('close', () => { ended = true; events.emit('change'); });
  createInterface({ input: child.stdout }).on('line', line => {
    const f = JSON.parse(line); frames.push(f);
    if (f.method === 'notify' && f.message?.startsWith('pomp-mode-sent:')) reported.push(JSON.parse(Buffer.from(f.message.slice(15), 'base64')));
    if (f.type === 'extension_error') stderr += JSON.stringify(f).slice(0, 500);
    events.emit('change');
  });
  const trace = () => `${stderr} ${frames.filter(f => ['prompt_result', 'response', 'extension_ui_request'].includes(f.type)).slice(-5).map(f => JSON.stringify(f).slice(0, 550)).join('\n')}`;
  async function until(predicate, from = 0) {
    const signal = AbortSignal.timeout(next ? 12000 : 35000);
    const found = () => frames.find((frame, i) => i >= from && predicate(frame));
    while (!found()) {
      assert.ok(!ended, trace());
      try { await once(events, 'change', { signal }); } catch { assert.fail(`${predicate}: ${trace()}`); }
    }
    return found();
  }
  const rpc = async (type, args = {}) => {
    const id = 'rpc' + ++next; send({ type, id, ...args });
    const response = await until(f => f.type === 'response' && f.id === id);
    assert.equal(response.success, true, `${type}: ${response.error}`);
    return response.data;
  };
  let provider, modelId;
  const use = async (nextProvider, nextModel) => {
    provider = nextProvider; modelId = nextModel;
    await rpc('set_model', { provider, modelId });
    assert.equal((await rpc('get_state')).model.baseUrl, { openai: `${origin}/v1`, anthropic: origin, google: `${origin}/v1beta` }[provider]);
  };
  const mode = async value => {
    const encoded = Buffer.from(JSON.stringify({ provider, model: modelId, ...value })).toString('base64');
    const id = 'mode' + ++next; send({ type: 'prompt', id, message: `/pomp-mode ${encoded}` });
    assert.equal((await until(f => f.type === 'prompt_result' && f.id === id)).status, 'completed');
  };
  const turn = async () => {
    const at = frames.length, start = calls.length;
    await rpc('prompt', { message: `turn ${next}` });
    await until(f => f.type === 'session_settled', at);
    assert.equal(calls.length, start + 1, trace());
    return calls.at(-1);
  };
  const hostTools = ['delegate_task', 'task_status', 'task_cancel'], clocks = ['current_time', 'sleep'];
  const offered = (wire, body, names) => names.filter(name => wire.tools(body).includes(name));
  const assertNormal = (wire, body) => {
    assert.deepEqual(offered(wire, body, [...hostTools, ...clocks]), [], `${modelId}: mode tools on a normal turn`);
    assert.doesNotMatch(wire.system(body), /Ultra:|Persistent \(POMP\)/);
  };
  /** What the extension tells the host is what this server received. */
  const assertReported = body => {
    const effort = openai.effort(body), tier = openai.tier(body);
    assert.deepEqual(reported.at(-1), { provider, model: modelId, mode: 'normal', ...(effort && { effort }), ...(tier && { tier }) });
  };
  /** A Persistent turn that sleeps until the user stops it; the host learns the resting phase from the notices. */
  const persistent = async wire => {
    await mode({ mode: 'persistent', clock: 'pomp', inherit: false, deadline: Date.now() + 3600000 });
    const at = frames.length, start = calls.length;
    sleepNext = true;
    await rpc('prompt', { message: 'Wait for the build.' });
    await until(f => f.method === 'notify' && f.message === 'pomp-mode-resting:1', at);
    await rpc('abort');
    await until(f => f.method === 'notify' && f.message === 'pomp-mode-resting:0', at);
    await until(f => f.type === 'session_settled', at);
    const body = calls[start];
    assert.deepEqual(offered(wire, body, clocks), clocks, modelId);
    assert.deepEqual(offered(wire, body, hostTools), [], modelId);
    if (wire === openai) assertReported(body);
    assert.match(wire.system(body), /Persistent \(POMP\)/);
    return body;
  };
  const ultra = async wire => {
    await mode({ mode: 'ultra' });
    const body = await turn();
    assert.deepEqual(offered(wire, body, hostTools), hostTools, modelId);
    assert.deepEqual(offered(wire, body, clocks), [], modelId);
    assert.match(wire.system(body), /Ultra: split independent substantive work across POMP workers with `delegate_task/);
    return body;
  };

  await until(f => f.type === 'ready');
  await rpc('negotiate_protocol', { protocolVersion: 2 });
  await rpc('set_host_tools', { tools: hostTools.map(name => ({ name, description: name, loadMode: 'essential', parameters: { type: 'object', properties: {} } })) });
  const initial = await rpc('get_state');

  for (const [name, model, wire, efforts] of [
    // Astra has no `none` effort on the wire: omp sends its lowest one for `off`.
    ['openai', 'gpt-6.3-astra', openai, ['low', 'medium', 'high', 'low']],
    ['openai', 'gpt-5.6-terra', openai, ['low', 'medium', 'high', 'none']],
    ['anthropic', 'claude-sonnet-4-6', claude, ['low', 'medium', 'high', 'off']],
    ['google', gemini, google, undefined],
  ]) await t.test(model, async () => {
    await use(name, model);
    // The mode set for the previous model must not follow the conversation to this one.
    assertNormal(wire, await turn());

    const sent = [];
    for (const level of ['low', 'medium', 'high', 'off']) {
      await rpc('set_thinking_level', { level });
      sent.push(wire.effort(await turn()));
    }
    if (efforts) assert.deepEqual(sent, efforts);
    else {
      // Gemini 2.5 takes a token budget: it grows with the level and `off` is zero.
      const [low, medium, high, off] = sent;
      assert.ok(0 < low && low < medium && medium < high, `budgets ${sent}`);
      assert.equal(off, 0);
    }
    await rpc('set_thinking_level', { level: 'medium' });

    if (wire.tier) {
      await rpc('set_fast_mode', { enabled: true });
      const fast = await turn();
      assert.equal(wire.tier(fast), 'priority');
      if (wire === openai) assertReported(fast);
      await rpc('set_fast_mode', { enabled: false });
      const plain = await turn();
      assert.equal(wire.tier(plain), undefined);
      if (wire === openai) assertReported(plain);
      else assert.ok(!reported.some(sent => sent.model === modelId), 'only observed wire formats are reported');
    }

    const run = await persistent(wire);
    assert.equal(wire.effort(run), sent[1], 'Persistent keeps the level the host selected');
    // The host set a level for a run that never ended: the next mode state puts the ordinary one back.
    await mode({ mode: 'persistent', clock: 'pomp', deadline: Date.now() + 3600000, thinking: 'high', thinkingBefore: 'medium' });
    await rpc('set_thinking_level', { level: 'high' });
    await ultra(wire);
    assert.equal((await rpc('get_state')).configuredThinkingLevel, 'medium');
    await mode({ mode: 'normal' });
    assertNormal(wire, await turn());
    // Left on, to prove the next model and the new session do not inherit it.
    await mode({ mode: 'ultra' });
  });

  assert.equal((await rpc('new_session')).cancelled, false);
  assert.notEqual((await rpc('get_state')).sessionId, initial.sessionId);
  assertNormal(google, await turn());
  await persistent(google);
  assert.equal((await rpc('new_session')).cancelled, false);
  assertNormal(google, await turn());
});
