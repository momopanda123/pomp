// node --test tests/stop-guard.mjs — a stopped reply changes no more files (extensions/stop-guard.ts). The last test runs the installed omp with a
// loopback model in a temporary home; the host's locks (EngineWriteHolds) are taken by PowerShell there, as Node cannot open a file unshared.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { existsSync } from 'node:fs';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { homedir, tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { tryFindOmpEngine } from './lib/omp-engine.mjs';
import { startEngine } from './lib/omp-session.mjs';

process.env.POMP_HOST = '1';
delete process.env.POMP_NATIVE_WORKER;
const { default: stopGuard, WRITE_HOLD_TITLE, WRITE_DONE_PREFIX } = await import('../src/Pomp.OmpExtension/extensions/stop-guard.ts');

const cwd = resolve(tmpdir(), 'pomp-stop-guard');
const main = { kind: 'main', id: 'Main' };

/** The host's end: the holds it was told of, its next answer and the calls that are done. */
function host() {
  const h = { holds: [], done: [], detached: [], answer: true };
  h.ui = {
    async confirm(title, message) {
      assert.equal(title, WRITE_HOLD_TITLE);
      h.holds.push(JSON.parse(Buffer.from(message, 'base64').toString('utf8')));
      return h.answer;
    },
    notify(message) {
      if (message.startsWith(WRITE_DONE_PREFIX)) h.done.push(message.slice(WRITE_DONE_PREFIX.length));
      if (message.startsWith('pomp-write-detach:')) h.detached.push(message.slice('pomp-write-detach:'.length));
    },
  };
  return h;
}

/** One session of the extension: omp runs it again for every subagent, whose own UI does nothing. */
function session(h, agent = main) {
  const handlers = {};
  stopGuard({ on: (name, handler) => { handlers[name] = handler; } });
  const ui = agent.kind === 'main' ? h.ui : { confirm: async () => assert.fail('a subagent has no dialogs'), notify() {} };
  const fire = (name, event = {}) => handlers[name]?.(event, { agent, ui, cwd });
  fire('session_start');
  let serial = 0;
  return {
    fire,
    call: (toolName, input = {}, { id = `${agent.id}${++serial}`, parentToolCallId } = {}) => fire('tool_call', { toolName, toolCallId: id, input, parentToolCallId }),
    result: (toolCallId, toolName = 'edit', rest = {}) => fire('tool_result', { toolName, toolCallId, ...rest }),
  };
}

test('the host learns every file before a tool may change it, and when the tool is done', async () => {
  const h = host(), s = session(h);
  const patch = '*** Begin Patch\n*** Update File: a.txt\n@@\n-a\n+b\n*** Delete File: sub/b.txt\n*** Update File: c.txt\n*** Move to: d.txt\n*** End Patch';
  assert.equal(await s.call('edit', { input: patch }, { id: 'e' }), undefined);
  assert.deepEqual(h.holds[0], { id: h.holds[0].id, agent: 'Main', reply: true, paths: ['a.txt', 'sub/b.txt', 'c.txt', 'd.txt'].map(file => resolve(cwd, file)) });
  assert.deepEqual(h.done, []);
  s.result('e');
  assert.deepEqual(h.done, [h.holds[0].id]);

  await s.call('write', { path: '~/new.txt', content: 'x' });
  assert.deepEqual(h.holds[1].paths, [join(homedir(), 'new.txt')]);
  await s.call('lsp', { action: 'rename_file', file: 'old.ts', new_name: 'new.ts' });
  assert.deepEqual(h.holds[2].paths, [resolve(cwd, 'old.ts'), resolve(cwd, 'new.ts')]);

  h.holds.length = 0;
  await s.call('read', { path: 'a.txt' });
  await s.call('write', { path: 'agent://worker', content: 'x' });
  await s.call('bash', { command: 'del a.txt' });
  assert.deepEqual(h.holds, []);
});

test('resolve holds the files its staged ast_edit matched', async () => {
  const h = host(), s = session(h);
  await s.call('ast_edit', { paths: ['src/**/*.ts'], ops: [] }, { id: 'p' });
  assert.deepEqual(h.holds, [], 'a preview writes nothing');
  s.result('p', 'ast_edit', { details: { applied: false, files: ['src/x.ts', 'src/y.ts'], totalReplacements: 3 } });
  await s.call('resolve', { reason: 'ok' }, { id: 'r' });
  assert.deepEqual(h.holds[0].paths, [resolve(cwd, 'src/x.ts'), resolve(cwd, 'src/y.ts')]);
  s.result('r', 'resolve', { details: { sourceToolName: 'ast_edit' } });
  await s.call('resolve', { reason: 'again' });
  assert.equal(h.holds.length, 1);
});

test('a late or unacknowledged write cannot run, even if the host disconnects', async () => {
  const h = host(), s = session(h);
  h.answer = false;
  assert.equal((await s.call('edit', { path: 'a.txt' }, { id: 'late' })).block, true);
  s.fire('turn_end', { toolResults: [{ toolCallId: 'late', isError: true }] });
  assert.deepEqual(h.done, [], 'the host never kept it');
  h.answer = undefined;
  assert.equal((await s.call('write', { path: 'b.txt', content: 'x' })).block, true);
  assert.deepEqual(h.done, [h.holds.at(-1).id], 'release a registration whose answer was lost');
  h.ui.confirm = async () => { throw new Error('closed'); };
  assert.equal((await s.call('edit', { path: 'a.txt' })).block, true);
});

test('a silent host cannot grant a write by timing out', async t => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const h = host(), s = session(h);
  const pending = Promise.withResolvers();
  h.answer = pending.promise;
  const call = s.call('edit', { path: 'a.txt' });
  t.mock.timers.runAll();
  assert.equal((await call).block, true);
  pending.resolve(true);
  assert.deepEqual(h.done, [h.holds[0].id]);
});

test('calls that never ran end with their turn, their caller or their session', async () => {
  const h = host(), s = session(h);
  await s.call('edit', { path: 'refused.txt' }, { id: 'a' });
  await s.call('edit', { path: 'next-turn.txt' }, { id: 'b' });
  s.fire('turn_end', { toolResults: [{ toolCallId: 'a', isError: true }] });
  assert.deepEqual(h.done, [h.holds[0].id]);
  await s.call('write', { path: 'nested.txt' }, { id: 'n', parentToolCallId: 'script' });
  s.result('script', 'eval');
  assert.deepEqual(h.done, [h.holds[0].id, h.holds[2].id]);
  s.fire('session_shutdown');
  assert.deepEqual(h.done, [h.holds[0].id, h.holds[2].id, h.holds[1].id]);
});

test('task returns before its worker starts; only workers of the stopped reply lose write access', async () => {
  const h = host(), s = session(h);
  s.fire('agent_start');
  const prior = session(h, { kind: 'sub', id: 'Prior', parentId: 'Main' });
  await prior.call('edit', { path: 'ongoing.txt' });
  s.fire('agent_end', { messages: [{ role: 'assistant', stopReason: 'stop' }] });
  assert.deepEqual(h.detached, [h.holds[0].id], 'the next reply must not lock the earlier worker');
  s.fire('agent_start');
  await s.call('task', {}, { id: 't' });
  s.result('t', 'task');
  const child = session(h, { kind: 'sub', id: 'Maker', parentId: 'Main' });
  const nested = session(h, { kind: 'sub', id: 'Nested', parentId: 'Maker' });
  await s.call('wait', {}, { id: 'w' });
  await child.call('edit', { path: 'a.txt' });
  assert.equal(h.holds.at(-1).reply, true);
  await nested.call('edit', { path: 'b.txt' });
  assert.equal(h.holds.at(-1).reply, true);
  await s.call('eval', {}, { id: 'script' });
  await prior.call('edit', { path: 'independent.txt' });
  assert.equal(h.holds.at(-1).reply, false);
  const approval = Promise.withResolvers();
  h.answer = approval.promise;
  const late = child.call('edit', { path: 'late.txt' });
  s.fire('agent_end', { messages: [{ role: 'assistant', stopReason: 'aborted' }] });
  approval.resolve(true);
  assert.equal((await late).block, true, 'an old approval cannot revive the stopped child');
  s.fire('agent_start');
  assert.equal((await nested.call('write', { path: 'late.txt', content: 'x' })).block, true);
  assert.equal(await prior.call('edit', { path: 'independent.txt' }), undefined);
  assert.equal(await s.call('edit', { path: 'new-reply.txt' }), undefined);
  for (const agent of [prior, child, nested, s]) agent.fire('session_shutdown');
});

test('a stopped reply does not outlive its session', async () => {
  for (const event of ['session_switch', 'session_clear', 'session_branch', 'session_shutdown']) {
    const h = host(), s = session(h);
    s.fire('agent_start');
    s.fire('agent_end', { messages: [{ role: 'assistant', stopReason: 'aborted' }] });
    const late = session(h, { kind: 'sub', id: 'Late', parentId: 'Main' });
    assert.equal((await late.call('edit', { path: 'a.txt' })).block, true);
    s.fire(event);
    const next = session(h, { kind: 'sub', id: 'Next', parentId: 'Main' });
    assert.equal(await next.call('edit', { path: 'a.txt' }), undefined, event);
    next.fire('session_shutdown');
    late.fire('session_shutdown');
  }
});

test('a refused main call stops the reply even without an aborted message', async () => {
  const h = host(), s = session(h);
  s.fire('agent_start');
  h.answer = false;
  await s.call('edit', { path: 'a.txt' });
  s.fire('agent_end', { messages: [{ role: 'assistant', stopReason: 'stop' }] });
  h.answer = true;
  const late = session(h, { kind: 'sub', id: 'Late', parentId: 'Main' });
  assert.equal((await late.call('edit', { path: 'a.txt' })).block, true);
  late.fire('session_shutdown');
  s.fire('session_shutdown');
});

test('the held path is the file the tool changes', async () => {
  const h = host(), s = session(h);
  const long = `\\\\?\\C:\\${'d'.repeat(200)}\\${'f'.repeat(100)}.txt`;
  for (const [path, expected] of [
    ['~temp.txt', resolve(cwd, '~temp.txt')],
    ['~$Report.docx', resolve(cwd, '~$Report.docx')],
    ['~', homedir()],
    ['~\\a.txt', join(homedir(), 'a.txt')],
    ["'a'", resolve(cwd, "'a'")],
    ['"b.txt"', resolve(cwd, 'b.txt')],
    [long, long],
    ['\\\\?\\UNC\\server\\share\\a.txt', '\\\\?\\UNC\\server\\share\\a.txt'],
  ]) {
    await s.call('write', { path, content: 'x' });
    assert.deepEqual(h.holds.at(-1).paths, [expected], path);
  }
  s.fire('session_shutdown');
});

test('a private worker needs no guard: its process ends with the stop', t => {
  process.env.POMP_NATIVE_WORKER = '1';
  t.after(() => { delete process.env.POMP_NATIVE_WORKER; });
  stopGuard({ on: () => assert.fail('registered') });
});

/** Opens the files as EngineWriteHolds does and keeps them until `release`. */
async function lock(files) {
  const script = `$ErrorActionPreference='Stop';$held=@();foreach($f in $env:LOCK_FILES -split '\\|'){$held+=if(Test-Path -LiteralPath $f){[IO.FileStream]::new($f,'Open','Read','Read',1)}`
    + `else{[IO.FileStream]::new($f,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None,1,[IO.FileOptions]::DeleteOnClose)}}`
    + `;[Console]::Out.WriteLine('held');[void][Console]::In.ReadLine();$held|%{$_.Dispose()}`;
  const child = spawn('powershell.exe', ['-NoProfile', '-Command', script], { env: { ...process.env, LOCK_FILES: files.join('|') }, windowsHide: true });
  let error = '';
  child.stderr.on('data', chunk => { error += chunk; });
  const closed = once(child, 'close');
  const held = createInterface({ input: child.stdout });
  if (await Promise.race([once(held, 'line').then(([line]) => line), closed.then(() => undefined)]) !== 'held') throw new Error(error);
  return async () => { child.stdin.end('\n'); await closed; };
}

test('the installed omp changes none of the files the host locked for a stop', { skip: process.platform !== 'win32' || !tryFindOmpEngine() }, async t => {
  const root = await mkdtemp(join(tmpdir(), 'pomp-stop-'));
  let omp;
  t.after(async () => { await omp?.stop(); await rm(root, { recursive: true, force: true, maxRetries: 10, retryDelay: 150 }); });
  omp = await startEngine(root, { extensions: ['permissions', 'stop-guard', 'local-models'], env: { PI_EDIT_VARIANT: 'apply_patch' } });
  const file = name => join(omp.cwd, name), text = name => readFile(file(name), 'utf8');
  const before = { 'edit.txt': 'old\n', 'delete.txt': 'keep\n', 'move.txt': 'here\n' };
  const patch = body => ({ tool: 'edit', args: { input: `*** Begin Patch\n${body}\n*** End Patch` } });
  const calls = {
    edit: patch('*** Update File: edit.txt\n@@\n-old\n+new'),
    delete: patch('*** Delete File: delete.txt'),
    move: patch('*** Update File: move.txt\n*** Move to: moved.txt\n@@\n-here\n+there'),
    create: { tool: 'write', args: { path: 'created.txt', content: 'x\n' } },
  };
  for (const [name, call] of Object.entries(calls)) await t.test(name, async () => {
    for (const [target, content] of Object.entries(before)) await writeFile(file(target), content);
    let release;
    // The stop arrives when omp has the host's answer but has not written yet.
    omp.onConfirm = async (title, message) => {
      if (title !== WRITE_HOLD_TITLE) return true;
      release = await lock(JSON.parse(Buffer.from(message, 'base64').toString('utf8')).paths);
      return true;
    };
    const from = omp.frames.length;
    omp.script.push(call);
    await omp.rpc('prompt', { message: 'Change the file.' });
    const end = await omp.until(frame => frame.type === 'tool_execution_end', from);
    assert.equal(end.isError, true, JSON.stringify(end));
    await omp.rpc('abort');
    await release();
    assert.ok(omp.frames.some((frame, i) => i >= from && frame.method === 'notify' && frame.message?.startsWith(WRITE_DONE_PREFIX)), 'the call was reported as done');
    for (const [target, content] of Object.entries(before)) assert.equal(await text(target), content, target);
    for (const target of ['moved.txt', 'created.txt']) assert.equal(existsSync(file(target)), false, target);

    // Without a stop the same call works.
    omp.onConfirm = async () => true;
    const again = omp.frames.length;
    omp.script.push(call);
    await omp.rpc('prompt', { message: 'Change the file.' });
    const ok = await omp.until(frame => frame.type === 'tool_execution_end', again);
    assert.equal(ok.isError, false, JSON.stringify(ok));
    await omp.until(frame => frame.type === 'session_settled', again);
    for (const target of ['moved.txt', 'created.txt']) await rm(file(target), { force: true });
  });
});
