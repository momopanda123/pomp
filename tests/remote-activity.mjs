// node --test tests/remote-activity.mjs — production state normalization and the development messenger host.
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { createServer } from '../src/Pomp.WebUI/node_modules/vite/dist/node/index.js';

test('only captured remote activity IDs are removed, even after another messenger event', async t => {
  const root = fileURLToPath(new URL('../src/Pomp.WebUI/', import.meta.url));
  const cacheDir = await mkdtemp(join(tmpdir(), 'remote-activity-'));
  const server = await createServer({ root, cacheDir, optimizeDeps: { noDiscovery: true }, server: { middlewareMode: true, hmr: false }, appType: 'custom', logLevel: 'error' });
  t.after(async () => { await server.close(); await rm(cacheDir, { recursive: true, force: true }); });
  const { normalizeRemoteState } = await server.ssrLoadModule('/src/remoteChannels.ts');
  const { createMockRemote } = await server.ssrLoadModule('/src/dev/mockRemote.ts');
  let state;
  const host = createMockRemote((type, payload) => { if (type === 'remote/state') state = normalizeRemoteState(payload); }, { root: 'demo', window: 'demo' });
  host.snapshot();
  const [target, ...others] = state.activity;
  assert.ok(target.id && others.length && others.every(row => row.id && row.id !== target.id), 'activity IDs must survive normalization');
  host.handle({ requestId: 'pair', action: 'pair', id: target.connector });
  const [added] = state.activity;
  assert.ok(added.id && added.id !== target.id);
  const connectors = state.connectors;
  for (const ids of [[], null, target.id, [target.id, 3], ['unknown']]) {
    host.handle({ requestId: 'invalid', action: 'clearActivity', ids });
    assert.deepEqual(state.activity, [added, target, ...others]);
  }
  host.handle({ requestId: 'scoped', action: 'clearActivity', ids: [target.id] });
  assert.deepEqual(state.activity, [added, ...others]);
  assert.deepEqual(state.connectors, connectors);
  host.handle({ requestId: 'messenger', action: 'clearActivity' });
  assert.deepEqual(state.activity, []);
  assert.deepEqual(normalizeRemoteState({ activity: [{ text: 'legacy' }, { id: 1 }, { id: '  ' }] }).activity.map(row => row.id), [undefined, undefined, undefined]);
});
