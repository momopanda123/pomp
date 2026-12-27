// The installed omp in RPC mode with a scripted loopback model, in a home of its own below `root`. No account, no network.
import { spawn } from 'node:child_process';
import { EventEmitter, once } from 'node:events';
import { createServer } from 'node:http';
import { mkdir, writeFile } from 'node:fs/promises';
import { join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { findOmpEngine, OMP_READY_MS } from './omp-engine.mjs';

const HOME = {
  HOME: 'home', USERPROFILE: 'home', APPDATA: 'app', LOCALAPPDATA: 'local', XDG_CONFIG_HOME: 'config', XDG_CACHE_HOME: 'cache', XDG_DATA_HOME: 'data',
  XDG_STATE_HOME: 'state', PI_CODING_AGENT_DIR: 'agent', OMP_AGENT_DIR: 'agent', PI_NATIVE_CACHE_DIR: 'native', POMP_STATE_DIR: 'pomp',
  OMP_DAEMON_DIR: 'daemon', TMP: 'temp', TEMP: 'temp',
};

/**
 * `extensions`: modules of src/Pomp.OmpExtension/extensions (`local-models` registers the model). `config`: YAML of the --config overlay.
 * `script`: the model's next replies, `{ tool, args }` or `{ text }`; "Done." when it is empty. `requests`: what the model was asked.
 * `reply`: answers a request itself (subagents ask at any time), or leaves it to the script.
 */
export async function startEngine(root, { extensions = ['local-models'], env: extra = {}, config = '', args = [] } = {}) {
  const env = Object.fromEntries(['PATH', 'SystemRoot', 'ComSpec', 'PATHEXT'].filter(key => process.env[key]).map(key => [key, process.env[key]]));
  for (const [key, folder] of Object.entries(HOME)) await mkdir(env[key] = join(root, folder), { recursive: true });
  const cwd = join(root, 'work'), overlay = join(root, 'overlay.yml');
  await mkdir(cwd, { recursive: true });
  await writeFile(overlay, `browser:\n  enabled: false\nmcp:\n  shared: false\n${config || 'tools:\n  commands: false\n  approvalMode: yolo\n'}`);

  const engine = { cwd, env, frames: [], requests: [], script: [], onConfirm: async () => true };
  const events = new EventEmitter();
  let calls = 0, stderr = '', ended = false;
  const server = createServer(async (req, res) => {
    if (req.url === '/v1/models') return res.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify({ data: [{ id: 'fixture', context_length: 128000 }] }));
    if (req.method !== 'POST') return res.writeHead(404).end();
    let raw = '';
    for await (const chunk of req) raw += chunk;
    const body = JSON.parse(raw);
    // Tool-free requests are omp's own side calls, not the turn.
    let step = { text: 'Metadata' };
    if (body.tools?.length) { engine.requests.push(body); step = engine.reply?.(body) ?? engine.script.shift() ?? { text: 'Done.' }; }
    const delta = step.tool
      ? { role: 'assistant', tool_calls: [{ index: 0, id: `call${++calls}`, type: 'function', function: { name: step.tool, arguments: JSON.stringify(step.args) } }] }
      : { role: 'assistant', content: step.text };
    res.writeHead(200, { 'content-type': 'text/event-stream' });
    for (const [part, finish_reason] of [[delta, null], [{}, step.tool ? 'tool_calls' : 'stop']])
      res.write(`data: ${JSON.stringify({ id: 'fixture', object: 'chat.completion.chunk', model: 'fixture', choices: [{ index: 0, delta: part, finish_reason }] })}\n\n`);
    res.end('data: [DONE]\n\n');
  });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  Object.assign(env, {
    OMP_SKIP_SETUP: '1', PI_NO_TITLE: '1', PI_AUTO_QA: '0', PI_AUTO_QA_PUSH: '0', OMP_DAEMON_IDLE_GRACE_MS: '500', POMP_HOST: '1', POMP_LANGUAGE: 'en', POMP_USER_HOME: env.HOME,
    POMP_LOCAL_MODELS: JSON.stringify([{ id: 'local-fixture', name: 'Fixture', address: `http://127.0.0.1:${server.address().port}/v1` }]),
    // Nothing outside this PC: a proxy nobody listens on.
    HTTP_PROXY: 'http://127.0.0.1:1', HTTPS_PROXY: 'http://127.0.0.1:1', ALL_PROXY: 'http://127.0.0.1:1', NO_PROXY: '127.0.0.1,localhost',
  }, extra);

  const child = spawn(findOmpEngine(), ['--mode', 'rpc-ui', '--offline', '--cwd', cwd, '--config', overlay, '--no-session', '--no-extensions', '--no-skills', '--no-rules', '--no-context-files',
    ...extensions.flatMap(name => ['-e', resolve('src/Pomp.OmpExtension/extensions', `${name}.ts`)]), '--model', 'local-fixture/fixture', ...args], { cwd, env, windowsHide: true });
  const closed = once(child, 'close');
  const send = frame => child.stdin.write(JSON.stringify(frame) + '\n');
  child.stderr.on('data', chunk => { stderr = (stderr + chunk).slice(-3000); });
  child.once('close', () => { ended = true; events.emit('change'); });
  createInterface({ input: child.stdout }).on('line', line => {
    const frame = JSON.parse(line);
    engine.frames.push(frame);
    if (frame.type === 'extension_ui_request') {
      const answer = value => send({ type: 'extension_ui_response', id: frame.id, ...value });
      if (frame.method === 'select') answer({ value: frame.options[0] });
      if (frame.method === 'confirm') engine.onConfirm(frame.title, frame.message).then(confirmed => answer({ confirmed }));
    }
    events.emit('change');
  });

  /** The first frame from index `from` on that satisfies `predicate`. */
  engine.until = async (predicate, from = 0, ms = 30000) => {
    const signal = AbortSignal.timeout(ms);
    for (;;) {
      const found = engine.frames.find((frame, i) => i >= from && predicate(frame));
      if (found) return found;
      const last = () => `${predicate}\n${stderr}\n${engine.frames.slice(-8).map(frame => JSON.stringify(frame).slice(0, 500)).join('\n')}`;
      if (ended) throw new Error(`omp ended: ${last()}`);
      try { await once(events, 'change', { signal }); } catch { throw new Error(`Timed out: ${last()}`); }
    }
  };
  let serial = 0;
  engine.rpc = async (type, fields = {}) => {
    const id = `rpc${++serial}`;
    send({ type, id, ...fields });
    const response = await engine.until(frame => frame.type === 'response' && frame.id === id);
    if (!response.success) throw new Error(`${type}: ${response.error}`);
    return response.data;
  };
  engine.stop = async () => {
    child.stdin.end();
    const timer = setTimeout(() => child.kill(), 2000);
    await closed;
    clearTimeout(timer);
    server.closeAllConnections();
    await new Promise(done => server.close(done));
  };
  try {
    await engine.until(frame => frame.type === 'ready', 0, OMP_READY_MS);
    await engine.rpc('negotiate_protocol', { protocolVersion: 2 });
  } catch (error) {
    await engine.stop();
    throw error;
  }
  return engine;
}
