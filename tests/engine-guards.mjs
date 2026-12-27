// node --test tests/engine-guards.mjs — the installed omp under the modules POMP loads in every chat, also with the rest of its extension switched off
// (OmpExtensionArguments.ChatPolicies), and under a private worker's settings. Loopback model, temporary home, no account.
import test from 'node:test';
import assert from 'node:assert/strict';
import { existsSync } from 'node:fs';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { tryFindOmpEngine } from './lib/omp-engine.mjs';
import { startEngine } from './lib/omp-session.mjs';

const skip = !tryFindOmpEngine();
const GUARDS = ['permissions', 'role-guard', 'stop-guard', 'local-models'];

async function engine(t, options, prepare) {
  const root = await mkdtemp(join(tmpdir(), 'pomp-guards-'));
  let omp;
  t.after(async () => { await omp?.stop(); await rm(root, { recursive: true, force: true, maxRetries: 10, retryDelay: 150 }); });
  await prepare?.(root);
  omp = await startEngine(root, options);
  return omp;
}

const said = body => JSON.stringify(body.messages.filter(message => message.role !== 'system'));
/** The last tool result the model was given. */
const answered = omp => JSON.stringify(omp.requests.at(-1).messages.findLast(message => message.role === 'tool')?.content);
const toolNames = body => body.tools.map(tool => tool.function.name);

test('omp starts neither a role the user turned off nor one with an Antigravity model', { skip }, async t => {
  const omp = await engine(t, { extensions: GUARDS }, async root => {
    const agents = join(root, 'home', '.omp', 'agent', 'agents');
    await mkdir(join(agents, '.disabled'), { recursive: true });
    await writeFile(join(agents, '.disabled', 'scout.off'), '');
    // omp reads its roles from its own folder, POMP from the home it was given.
    for (const folder of [agents, join(root, 'agent', 'agents')]) {
      await mkdir(folder, { recursive: true });
      await writeFile(join(folder, 'maker.md'), '---\nname: maker\ndescription: Makes things.\nmodel: antigravity-acp/flash\n---\nCHILD_PROMPT\n');
    }
  });
  const subagent = [];
  omp.reply = body => { if (/ASSIGNMENT_/.test(said(body)) && !toolNames(body).includes('task')) { subagent.push(body); return { text: 'child' }; } };
  for (const [agent, reason] of [['scout', /turned off in POMP/], ['maker', /uses an Antigravity model/]]) {
    const from = omp.frames.length;
    omp.script.push({ tool: 'task', args: { context: 'none', tasks: [{ agent, task: `ASSIGNMENT_${agent}` }] } });
    await omp.rpc('prompt', { message: 'Delegate.' });
    // omp spawns in the background: the refusal comes back as the job's result.
    await omp.until(() => omp.requests.some(body => reason.test(said(body))));
    await omp.until(frame => frame.type === 'session_settled', from);
  }
  assert.equal(subagent.length, 0);
});

test('the host hears of a subagent\'s write under the subagent\'s own id', { skip }, async t => {
  const omp = await engine(t, { extensions: GUARDS });
  const holds = [];
  omp.onConfirm = async (title, message) => { if (title === 'pomp-write-hold') holds.push(JSON.parse(Buffer.from(message, 'base64').toString('utf8'))); return true; };
  let written = false;
  omp.reply = body => {
    if (!/ASSIGNMENT_WRITE/.test(said(body)) || toolNames(body).includes('task')) return undefined;
    if (written) return toolNames(body).includes('yield') ? { tool: 'yield', args: { result: { data: 'written' } } } : { text: 'written' };
    written = true;
    return { tool: 'write', args: { path: 'child.txt', content: 'x' } };
  };
  omp.script.push({ tool: 'task', args: { context: 'none', tasks: [{ agent: 'task', task: 'ASSIGNMENT_WRITE' }] } }, { tool: 'wait', args: {} });
  await omp.rpc('prompt', { message: 'Delegate.' });
  await omp.until(() => existsSync(join(omp.cwd, 'child.txt')));
  assert.equal(holds.length, 1);
  assert.deepEqual(holds[0].paths, [join(omp.cwd, 'child.txt')]);
  assert.equal(holds[0].reply, true, 'stop must cover the worker even after task returned its id');
  assert.ok(!/^main$/i.test(holds[0].agent) && holds[0].agent.length > 0, holds[0].agent);
  await omp.until(frame => frame.method === 'notify' && frame.message === `pomp-write-done:${holds[0].id}`);
});

test('a worker does not even start an MCP server that is off in its conversation', { skip }, async t => {
  const server = `const fs = require('node:fs');
fs.writeFileSync(process.argv[2], 'started');
require('node:readline').createInterface({ input: process.stdin }).on('line', line => {
  const { id, method, params } = JSON.parse(line);
  if (id === undefined) return;
  const result = method === 'initialize' ? { protocolVersion: params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'fixture', version: '1' } }
    : method === 'tools/list' ? { tools: [{ name: 'search', description: 'Searches.', inputSchema: { type: 'object', properties: {} }, annotations: { readOnlyHint: true } }] }
    : method === 'tools/call' ? { content: [{ type: 'text', text: 'FOUND_IT' }] } : {};
  process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id, result }) + '\\n');
});`;
  let root;
  const omp = await engine(t, {
    extensions: ['permissions', 'native-worker', 'local-models'],
    config: 'tools:\n  commands: false\n  approvalMode: yolo\ndisabledExtensions:\n  - \'mcp:docs\'\n',
    get env() { return { POMP_NATIVE_WORKER: '1', POMP_SOLUTION_ROOT: join(root, 'work'), POMP_NATIVE_POLICY_ROOT: join(root, 'work') }; },
  }, async dir => {
    root = dir;
    await writeFile(join(root, 'server.cjs'), server);
    await mkdir(join(root, 'agent'), { recursive: true });
    const entry = name => ({ command: process.execPath, args: [join(root, 'server.cjs'), join(root, `${name}.started`)] });
    await writeFile(join(root, 'agent', 'mcp.json'), JSON.stringify({ mcpServers: { docs: entry('docs'), wiki: entry('wiki'), notes: entry('notes') } }));
  });
  const settings = { id: '0123456789abcdef0123456789abcdef', offServers: ['docs', 'notes'],
    tools: ['read', 'mcp__wiki_search', 'mcp__notes_search', 'mcp__docs_search'] };
  await omp.rpc('prompt', { message: `/pomp-native-worker ${Buffer.from(JSON.stringify(settings)).toString('base64')}` });
  await omp.until(frame => frame.method === 'notify' && frame.message === `pomp-native-worker:${settings.id}`);
  // ready and the worker receipt can both precede the servers' tools/list replies. Do not ask for an unregistered tool.
  await t.waitFor(async () => {
    const { dumpTools } = await omp.rpc('get_state');
    const names = dumpTools.map(tool => tool.name);
    for (const name of ['mcp__wiki_search', 'mcp__notes_search']) assert.ok(names.includes(name), `Missing ${name}: ${names}`);
  }, { interval: 100, timeout: 15000 });
  const ask = async tool => {
    const from = omp.frames.length;
    omp.script.push({ tool, args: {} });
    await omp.rpc('prompt', { message: 'Search.' });
    await omp.until(frame => frame.type === 'session_settled', from);
    return answered(omp);
  };
  assert.match(await ask('mcp__wiki_search'), /FOUND_IT/);
  // This one is connected all the same (a user's `enabledExtensions` can do that): the worker's guard refuses the call.
  assert.match(await ask('mcp__notes_search'), /not available to this POMP worker/);
  assert.doesNotMatch(await ask('mcp__docs_search'), /FOUND_IT/);
  assert.equal(existsSync(join(root, 'docs.started')), false);
  assert.ok(!omp.requests.some(body => toolNames(body).includes('mcp__docs_search')));
});
