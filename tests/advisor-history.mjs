// node --test tests/advisor-history.mjs — in-memory engine session and the WebUI development host.
import assert from 'node:assert/strict';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { execute } from '../src/Pomp.OmpExtension/extensions/advisor.ts';

function temporary(t) {
  const dir = mkdtempSync(join(tmpdir(), 'pomp-advisor-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  return dir;
}
const delivery = (id, ...notes) => ({ type: 'custom_message', customType: 'advisor', id, timestamp: '2026-03-01T12:00:00Z', details: { notes } });
const review = { advisor: 'review', severity: 'nit', note: 'Check the last token.' };
const audit = { advisor: 'audit', note: 'Verify input.' };
function session(t, entries, sessionId = 'first', transcript = null) {
  const cwd = temporary(t);
  let durable = structuredClone(entries);
  const sessionManager = {
    getCwd: () => cwd, getSessionId: () => sessionId, getEntries: () => entries.slice(),
    appendCustomEntry(customType, data) { entries.push({ type: 'custom', customType, data }); },
    async flush() { durable = structuredClone(entries); },
  };
  const engine = { cwd, vcsRoot: cwd, agentDir: join(cwd, 'user'), session: {
    sessionManager, isAdvisorEnabled: () => transcript !== null, getAdvisorStatusOverview: () => ({ configured: true, advisors: [] }),
    getAdvisorStats: () => ({ advisors: [] }), formatAdvisorHistoryAsText: () => transcript,
  } };
  const send = (action, args) => execute({ sessionId, expires: Date.now() + 15000, action, ...args }, engine, { sessionManager });
  return { history: name => send('history', { name }), clear: (ids, scope) => send('clearNotes', { ids, ...scope }), reload: () => durable };
}

test('disabled advisors: clearing one occurrence survives reload, preserving the transcript, other notes and later deliveries', async t => {
  const entries = [delivery('one', review, review, audit)];
  const first = session(t, entries);
  const before = (await first.history()).notes;
  assert.ok(before.every(row => typeof row.historyId === 'string' && row.historyId), 'each history note needs an opaque ID');
  assert.equal(new Set(before.map(row => row.historyId)).size, 3);
  entries.push(delivery('two', review));
  const conversation = structuredClone(entries);
  const reply = await first.clear([before[1].historyId]);
  assert.equal(reply.ok, true);
  assert.deepEqual(reply.notes.slice(0, 2), [before[0], before[2]]);
  assert.equal(reply.notes[2].note, review.note);
  assert.ok(!before.some(row => row.historyId === reply.notes[2].historyId));
  const stored = first.reload();
  assert.deepEqual(stored.filter(row => row.type === 'custom_message'), conversation);
  assert.ok(!JSON.stringify(stored.at(-1)).includes(review.note));
  const reopened = session(t, stored);
  assert.deepEqual((await reopened.history()).notes, reply.notes);
  assert.deepEqual((await reopened.history('review')).notes, [before[0], reply.notes[2]]);
  const other = session(t, structuredClone(stored), 'second');
  assert.equal((await other.history()).notes.length, 4);
  await assert.rejects(other.clear([before[0].historyId]));
});

test('stale session, invalid IDs, mixed scopes and repeated clears never remove a valid neighbour', async t => {
  const source = session(t, [delivery('one', review, audit)]);
  const before = (await source.history()).notes;
  const [one, two] = before.map(row => row.historyId);
  assert.ok(one && two && one !== two, 'the clear request needs a distinct target for each advisor');
  for (const ids of [[], undefined, one, [one, null], [one, one], [one, 'f'.repeat(24)]]) await assert.rejects(source.clear(ids));
  await assert.rejects(source.clear([one], { sessionId: 'old' }));
  await assert.rejects(source.clear([one, two], { name: 'review' }));
  await assert.rejects(source.clear([one], { name: '' }));
  assert.deepEqual((await source.history()).notes, before);
  assert.equal((await source.clear([one], { name: 'review' })).ok, true);
  await assert.rejects(source.clear([one, two]));
  assert.deepEqual((await source.history()).notes, [before[1]]);
});

test('clearing the visible window retains older notes, the live transcript and advisor status', async t => {
  const entries = [delivery('earlier', audit)];
  for (let i = 0; i < 22; i++) entries.push(delivery(`id${i}`, { ...review, note: 'x'.repeat(8000) }));
  const source = session(t, entries, 'first', 'Original transcript');
  const visible = await source.history();
  assert.ok(visible.notes.length > 0 && visible.notes.every(note => note.advisor === 'review'));
  const cleared = await source.clear(visible.notes.map(note => note.historyId));
  assert.equal(cleared.notes[0].note, audit.note);
  const refreshed = await source.history();
  assert.deepEqual(refreshed.notes, cleared.notes);
  assert.equal(refreshed.history, 'Original transcript');
  assert.equal(refreshed.state?.enabled, true);
});

test('a corrupt duplicate delivery cannot turn a selection into a multi-row clear', async t => {
  const entries = [delivery('one', review)];
  const source = session(t, entries);
  const [target] = (await source.history()).notes;
  entries.push(structuredClone(entries[0]));
  await assert.rejects(source.clear([target.historyId]));
  assert.equal((await source.history()).notes.length, 2);
});

test('the mock clears a captured selection only in its own session, with advisors turned off', async t => {
  const { createServer } = await import('../src/Pomp.WebUI/node_modules/vite/dist/node/index.js');
  const root = fileURLToPath(new URL('../src/Pomp.WebUI/', import.meta.url));
  const server = await createServer({ root, cacheDir: temporary(t), optimizeDeps: { noDiscovery: true }, server: { middlewareMode: true }, appType: 'custom', logLevel: 'error' });
  t.after(() => server.close());
  const { createMockAdvisors } = await server.ssrLoadModule('/src/dev/mockAdvisors.ts');
  globalThis.window = { location: { search: '?advisors=populated' } };
  t.after(() => { delete globalThis.window; });
  let current = 'first', reply;
  const host = createMockAdvisors({ root: 'demo', sessionId: () => current, model: () => 'demo', post(type, payload) { if (type === 'advisors/reply') reply = payload; } });
  const send = (action, args) => { reply = undefined; host.handle({ requestId: 'test', action, ...args }); return reply; };
  const before = send('history').notes;
  assert.ok(before[0].historyId, 'mock history must also provide stable IDs');
  const scope = { sessionId: current, ids: [before[0].historyId] };
  send('select', { name: 'review', on: true });
  send('disable');
  assert.equal(send('clearNotes', { ...scope, ids: [...scope.ids, 'unknown'] }).ok, false);
  const cleared = send('clearNotes', scope);
  assert.equal(cleared.ok, true);
  assert.equal(cleared.notes.length, 3);
  assert.deepEqual(cleared.notes.slice(0, 2), before.slice(1));
  current = 'second';
  const next = send('history').notes;
  assert.equal(send('clearNotes', { sessionId: 'first', ids: [next[0].historyId] }).ok, false);
  assert.deepEqual(send('history').notes, next);
  current = 'first';
  assert.deepEqual(send('history').notes, cleared.notes);
});
