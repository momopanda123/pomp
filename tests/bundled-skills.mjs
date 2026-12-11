// node --test tests/bundled-skills.mjs. Real bundled engine and package; only inference is a loopback recorder.
import assert from 'node:assert/strict';
import test from 'node:test';
import { spawn } from 'node:child_process';
import { once, EventEmitter } from 'node:events';
import { mkdir, mkdtemp, readFile, readdir, rename, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { createInterface } from 'node:readline';

test('every shipped skill is discoverable, switches live and sends its own instructions, directory and argument', { timeout: 120000 }, async t => {
  const pkg = resolve('src/Pomp.OmpExtension'), catalog = join(pkg, 'catalog', 'skills');
  const entries = JSON.parse(await readFile(join(pkg, 'catalog', 'catalog.json'), 'utf8')).entries.filter(e => e.kind === 'skill');
  const skills = new Map();
  for (const directory of [catalog, join(pkg, 'skills')]) {
    for (const folder of await readdir(directory, { withFileTypes: true })) {
      if (!folder.isDirectory()) continue;
      const dir = join(directory, folder.name);
      const source = (await readFile(join(dir, 'SKILL.md'), 'utf8')).replace(/\r\n/g, '\n');
      const id = folder.name, fm = /^---\n[\s\S]*?\n---\n/.exec(source);
      assert.ok(fm && !skills.has(id), dir);
      skills.set(id, { dir, body: source.slice(fm[0].length).trim() });
    }
  }
  const off = entries.filter(e => !e.defaultEnabled).map(e => e.id);
  // These companion pages must be readable via the native skill:// resolver, not merely present on disk.
  const pages = new Map();
  for (const { body } of skills.values()) for (const [, url, owner, file] of body.matchAll(/`(skill:\/\/([\w-]+)\/([\w./-]+\.md))`/g)) {
    if (pages.has(url)) continue;
    const source = await readFile(join(skills.get(owner).dir, file), 'utf8');
    pages.set(url, source.match(/^#\s+(.+)$/m)[1].trim());
  }
  const version = (await readFile('engines/omp/engine.props', 'utf8')).match(/<PompOmpVersion>([^<]+)/)[1];
  const engine = process.env.POMP_TEST_ENGINE || resolve('artifacts/engines/omp', version, 'omp.exe');
  const root = await mkdtemp(join(tmpdir(), 'pomp skill audit-'));
  const cwd = join(root, 'workspace'), overlay = join(root, 'overlay.yml'); await mkdir(cwd);
  const env = Object.fromEntries(['PATH', 'SystemRoot', 'ComSpec', 'PATHEXT'].filter(k => process.env[k]).map(k => [k, process.env[k]]));
  for (const [key, dir] of Object.entries({ HOME:'home', USERPROFILE:'home', TEMP:'tmp', TMP:'tmp', APPDATA:'app', LOCALAPPDATA:'local', XDG_CONFIG_HOME:'cfg', XDG_DATA_HOME:'data', XDG_CACHE_HOME:'cache', XDG_STATE_HOME:'state', OMP_AGENT_DIR:'agent', PI_CODING_AGENT_DIR:'agent', PI_NATIVE_CACHE_DIR:'native', OMP_DAEMON_DIR:'daemon', POMP_STATE_DIR:'pomp' })) {
    env[key] = join(root, dir); await mkdir(env[key], { recursive: true });
  }
  async function configure(disabled) {
    await writeFile(overlay + '.tmp', `tools:\n  commands: false\nskills:\n  customDirectories: [${JSON.stringify(catalog)}]\ndisabledExtensions: ${JSON.stringify(disabled.map(id => 'skill:' + id))}\n`);
    await rename(overlay + '.tmp', overlay);
  }
  await configure(off);
  let delivered, system, resourceCalls;
  const seenResources = new Set();
  const content = m => (typeof m.content === 'string' ? m.content : m.content.map(part => part.text ?? '').join('\n')).replace(/\r\n/g, '\n');
  const server = createServer(async (req, res) => {
    if (req.url === '/v1/models') return res.writeHead(200, { 'content-type':'application/json' }).end(JSON.stringify({ data:[{ id:'recorder', context_length:500000, max_output_tokens:256 }] }));
    if (req.url !== '/v1/chat/completions' || req.method !== 'POST') return res.writeHead(404).end();
    const chunks = []; for await (const chunk of req) chunks.push(chunk);
    const { messages } = JSON.parse(Buffer.concat(chunks));
    const latest = messages.slice(messages.findLastIndex(m => m.role === 'assistant') + 1);
    const requestedResources = latest.some(m => m.role === 'user' && content(m).includes('pomp-skill-check/resources'));
    for (const m of latest) {
      if (m.role === 'tool' && resourceCalls) {
        const call = resourceCalls.find(c => c.id === m.tool_call_id);
        if (call && content(m).includes(pages.get(JSON.parse(call.function.arguments).path))) seenResources.add(call.id);
      }
      if (m.role !== 'user') continue;
      const text = content(m);
      if (text.includes('pomp-skill-check/')) {
        delivered = text;
        system = messages.filter(x => x.role === 'system' || x.role === 'developer').map(content).join('\n');
      }
    }
    res.writeHead(200, { 'content-type':'text/event-stream' });
    if (requestedResources) resourceCalls = [...pages.keys()].map((path, index) => ({ index, id:`audit_read_${index}`, type:'function', function:{ name:'read', arguments:JSON.stringify({ path, i:'Reading bundled companion page' }) } }));
    const answer = requestedResources ? [[{ role:'assistant', tool_calls:resourceCalls }, null], [{}, 'tool_calls']] : [[{ role:'assistant', content:'Received.' }, null], [{}, 'stop']];
    for (const [delta, finish_reason] of answer)
      res.write('data: ' + JSON.stringify({ id:'record', object:'chat.completion.chunk', model:'recorder', choices:[{ index:0, delta, finish_reason }] }) + '\n\n');
    res.end('data: [DONE]\n\n');
  });
  server.listen(0, '127.0.0.1'); await once(server, 'listening');
  Object.assign(env, { OMP_SKIP_SETUP:'1', PI_NO_TITLE:'1', PI_AUTO_QA:'0', PI_AUTO_QA_PUSH:'0', OMP_DAEMON_IDLE_GRACE_MS:'300', POMP_HOST:'1', POMP_LOCAL_MODELS:JSON.stringify([{ id:'local-proof', name:'Recorder', address:`http://127.0.0.1:${server.address().port}/v1` }]) });
  const child = spawn(engine, ['--mode','rpc-ui','--offline','--cwd',cwd,'--no-session','--no-context-files','--no-rules','--no-extensions','--config',overlay,'-e',pkg,'--model','local-proof/recorder'], { cwd, env, windowsHide:true });
  const closed = once(child, 'close');
  // Dispose in dependency order, including on a failed assertion.
  t.after(async () => { child.stdin.end(); const stop = setTimeout(() => child.kill(), 1500); try { await closed; } finally { clearTimeout(stop); server.closeAllConnections(); await new Promise(done => server.close(done)); await rm(root, { recursive:true, force:true, maxRetries:10, retryDelay:150 }); } });
  const events = new EventEmitter(), replies = new Map(), outcomes = new Map(); let ready = false, ended = false, serial = 0, commandNames, stderr = '';
  child.stderr.on('data', chunk => { stderr = (stderr + chunk).slice(-1600); });
  createInterface({ input:child.stdout }).on('line', line => {
    const f = JSON.parse(line);
    if (f.type === 'ready') ready = true;
    else if (f.type === 'response') replies.set(f.id, f);
    else if (f.type === 'prompt_result') outcomes.set(f.id, f);
    else if (f.type === 'available_commands_update') commandNames = skillNames(f.commands);
    else return;
    events.emit('change');
  });
  child.on('close', () => { ended = true; events.emit('change'); });
  function skillNames(commands) { return commands.filter(c => c.source === 'skill' && c.name.startsWith('skill:')).map(c => c.name.slice(6)).sort(); }
  function shipped(names) { return names?.filter(n => skills.has(n)); }
  const expected = disabled => [...skills.keys()].filter(n => !disabled.includes(n)).sort();
  async function until(fn, label) {
    const signal = AbortSignal.timeout(20000);
    while (!fn()) { assert.ok(!ended, stderr || 'engine exited'); try { await once(events, 'change', { signal }); } catch { assert.fail(`${label}; current skills=${commandNames}; ${stderr}`); } }
  }
  async function rpc(type, data = {}) {
    const id = String(++serial); child.stdin.write(JSON.stringify({ type, id, ...data }) + '\n');
    await until(() => replies.has(id), type); const f = replies.get(id); replies.delete(id); assert.ok(f.success, JSON.stringify(f)); return { id, data:f.data };
  }
  await until(() => ready, 'ready'); await rpc('negotiate_protocol', { protocolVersion:2 });
  const listed = skillNames((await rpc('get_available_commands')).data.commands);
  assert.deepEqual(shipped(listed), expected(off), 'fresh profile');
  async function prompt(message) {
    delivered = system = undefined;
    const { id } = await rpc('prompt', { message });
    await until(() => outcomes.has(id), message); const outcome = outcomes.get(id); outcomes.delete(id);
    assert.equal(outcome.status, 'completed', `${message}: ${JSON.stringify(outcome.error)}`);
    assert.ok(delivered && system, message);
  }
  function styles(chat, korean) {
    for (const [name, heading, enabled] of [['chat-style','## POMP chat reply style (pomp)',chat], ['fluent-korean','## Fluent Korean (pomp)',korean]]) {
      assert.equal(system.includes(heading), enabled, `${name}: system heading`);
      assert.equal(system.includes(skills.get(name).body), enabled, `${name}: active style instructions`);
    }
  }
  await prompt('pomp-skill-check/default'); styles(true, false);
  await configure([]);
  await until(() => shipped(commandNames)?.length === skills.size, 'live enable');
  for (const [name, { body, dir }] of skills) {
    const args = 'pomp-skill-check/' + name;
    await prompt(`/skill:${name} ${args}`); styles(true, true);
    assert.ok(delivered?.includes(body), `missing or wrong skill body: ${name}`);
    assert.ok(delivered.includes(args) && delivered.replaceAll('\\', '/').includes(dir.replaceAll('\\', '/')), `wrong arguments or resource base: ${name}`);
  }
  await prompt('pomp-skill-check/resources');
  assert.deepEqual([...seenResources].sort(), resourceCalls.map(c => c.id).sort(), 'the real read tool returned each companion page');
  await configure([...skills.keys()]);
  await until(() => shipped(commandNames)?.length === 0, 'live disable');
  await prompt('pomp-skill-check/disabled'); styles(false, false);
  await configure(off);
  await until(() => JSON.stringify(shipped(commandNames)) === JSON.stringify(expected(off)), 'restore defaults');
  t.diagnostic(`${skills.size} complete prompts delivered; ${pages.size} linked companion pages read by the engine; ${expected(off).length} shipped skills enabled on a clean profile and after reset.`);
});
