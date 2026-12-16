// node --test tests/live-edits.mjs — pinned OMP event shapes, real file bytes, and the WebUI reducer's host batch.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import liveEdits, { DISK_EDIT_HOLD_TITLE, DISK_EDIT_PREFIX } from '../src/Pomp.OmpExtension/extensions/live-edits.ts';

process.env.POMP_HOST = '1';
const hash = bytes => createHash('sha256').update(bytes).digest('base64');
function fixture(t) {
  const cwd = mkdtempSync(join(tmpdir(), 'pomp-live-'));
  t.after(() => rmSync(cwd, { recursive: true, force: true }));
  const held = [], notes = [], handlers = new Map();
  const ctx = { cwd, agent: {kind: 'main'}, ui: {
    confirm: async (title, data) => { assert.equal(title, DISK_EDIT_HOLD_TITLE); held.push(JSON.parse(Buffer.from(data, 'base64'))); return true; },
    notify: message => { assert.ok(message.startsWith(DISK_EDIT_PREFIX)); notes.push(JSON.parse(message.slice(DISK_EDIT_PREFIX.length))); },
  }};
  liveEdits({on(name, fn) { handlers.set(name, [...handlers.get(name) ?? [], fn]); }});
  const fire = async (name, data) => { for (const fn of handlers.get(name) ?? []) await fn(data, ctx); };
  const call = (toolCallId, toolName, input) => fire('tool_call', {toolCallId, toolName, input});
  const result = (toolCallId, toolName, input, details, isError = false) => fire('tool_result', {toolCallId, toolName, input, details, isError});
  return { cwd, held, notes, call, result, fire };
}

test('a delayed turn end releases only its denied call, not the following write', async t => {
  const {cwd, held, notes, call, result, fire} = fixture(t);
  const file = join(cwd, 'code.cs'), input = { path: 'code.cs' };
  const original = Buffer.from('\uFEFF이전\r\n', 'utf16le'), changed = Buffer.from('\uFEFF변경\r\n', 'utf16le');
  writeFileSync(file, original);
  await call('denied', 'write', input); await call('next', 'write', input);
  await fire('turn_end', {toolResults: [{toolCallId: 'denied', toolName: 'write', isError: true}]});
  assert.deepEqual(notes, [{id: held[0].id, path: file}]);
  assert.deepEqual(held.map(h => h.paths), [[file], [file]]); assert.notEqual(held[0].id, held[1].id);
  writeFileSync(file, changed); await result('next', 'write', input);
  assert.deepEqual(notes[1], {id: held[1].id, path: file, before: original.toString('base64'), afterHash: hash(changed)});
});

test('a multi-file native edit holds every opened file but not header-like source text', async t => {
  const {cwd, held, notes, call, result} = fixture(t);
  const a = join(cwd, 'a.ts'), b = join(cwd, 'b file.ts'), decoy = join(cwd, 'other.ts');
  for (const file of [a, b, decoy]) writeFileSync(file, 'old');
  const input = { input: '@@:open a.ts\n@@:find\nold\n@@:rep\n\\@@:open other.ts\n*** Move to: other.ts\n@@:open "b\\u0020file.ts"\n@@:find\nold\n@@:rep\nsecond\n*** End Patch' };
  await call('native', 'edit', input);
  assert.deepEqual(held.map(h => h.paths), [[a, b]]);
  writeFileSync(a, '@@:open other.ts\n*** Move to: other.ts'); writeFileSync(b, 'second');
  await result('native', 'edit', input);
  assert.deepEqual(notes.map(n => [n.path, n.before, n.afterHash]), [
    [a, Buffer.from('old').toString('base64'), hash('@@:open other.ts\n*** Move to: other.ts')],
    [b, Buffer.from('old').toString('base64'), hash('second')],
  ]);
});

test('AST glob previews match actual files; only the later resolve reports an edit', async t => {
  const {cwd, held, notes, call, result, fire} = fixture(t);
  const a = join(cwd, 'a.ts'), b = join(cwd, 'b.ts');
  const input = { paths: ['*.ts'], ops: [{pat: 'f()', out: 'g()'}] };
  writeFileSync(a, 'f()'); writeFileSync(b, 'f()');
  const preview = async id => {
    await call(id, 'ast_edit', input);
    await result(id, 'ast_edit', input, {applied: false, files: ['a.ts', 'b.ts'], totalReplacements: 2});
    await fire('turn_end', {toolResults: [{toolCallId: id, toolName: 'ast_edit', isError: false}]});
  };
  const resolve = {reason: 'apply'}, reject = {reason: 'discard'};
  const details = inner => ({reason: 'x', sourceToolName: 'ast_edit', label: 'AST Edit', ...inner});
  await preview('discarded'); await call('reject', 'reject', reject);
  await result('reject', 'reject', reject, details({action: 'discard'}));
  await call('nothing-pending', 'resolve', resolve);
  assert.deepEqual([held, notes], [[], []]);
  await preview('accepted');
  writeFileSync(b, 'f() // edited since preview'); // snapshot at resolve, not at preview
  await call('apply', 'resolve', resolve);
  assert.deepEqual(held.map(h => h.paths), [[a, b]]);
  // OMP reports isError for a stale partial apply; its nested details identify the file it actually changed.
  writeFileSync(b, 'g() // edited since preview');
  await result('apply', 'resolve', resolve, details({action:'apply', sourceResultDetails:{applied:true, files:['b.ts']}}), true);
  assert.deepEqual(notes, [
    {id:held[0].id, path:b, before:Buffer.from('f() // edited since preview').toString('base64'), afterHash:hash('g() // edited since preview')},
    {id:held[0].id, path:a},
  ]);
  // A failed apply has no details and leaves its preview pending: the retry captures the same files again.
  await preview('retried'); await call('failed', 'resolve', resolve); await result('failed', 'resolve', resolve, undefined, true);
  assert.deepEqual(notes.slice(2), [{id:held[1].id, path:a}, {id:held[1].id, path:b}]);
  await call('retry', 'resolve', resolve);
  assert.deepEqual(held.map(h => h.paths), [[a, b], [a, b], [a, b]]);
});

test('an options broadcast in the same render batch keeps the Live toggle acknowledgement', async () => {
  const { createServer } = await import('../src/Pomp.WebUI/node_modules/vite/dist/node/index.js');
  const root = fileURLToPath(new URL('../src/Pomp.WebUI/', import.meta.url));
  const cacheDir = mkdtempSync(join(tmpdir(), 'pomp-live-web-'));
  const server = await createServer({root, cacheDir, optimizeDeps:{noDiscovery:true}, server:{middlewareMode:true}, appType:'custom', logLevel:'error'});
  try {
    const { reducer, initialState } = await server.ssrLoadModule('/src/state.ts');
    const action = (...payloads) => ({type:'host', batch:payloads.map(payload => ({msg:{type:'host/editorFollow', payload}, at:1}))});
    const state = reducer(initialState, action({live:true, bookmarks:false, requestId:'mine'}, {live:true, bookmarks:true}));
    assert.equal(state.editorFollow.requestId, 'mine'); assert.equal(state.editorFollow.bookmarks, true);
    const failed = reducer(state, action({live:true, bookmarks:true, requestId:'next', error:'storage unavailable'}, {live:false, bookmarks:true}));
    assert.deepEqual(failed.editorFollow, {live:false, bookmarks:true, requestId:'next', error:'storage unavailable'});
  } finally { await server.close(); rmSync(cacheDir, {recursive:true, force:true}); }
});
