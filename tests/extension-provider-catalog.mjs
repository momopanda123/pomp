// node --test tests/extension-provider-catalog.mjs — which providers take a key in the running omp, and what a model shared by another PC
// may think with when this PC's omp does not know the model.
import test from 'node:test';
import assert from 'node:assert/strict';
import { extractProviderMeta } from '../src/Pomp.OmpExtension/extensions/provider-meta.ts';
import { readModelsDetailed } from '../src/Pomp.OmpExtension/extensions/local-models.ts';

const DAY = 86_400_000;

/** Compiled omp rules with one API-key provider and the given one. */
const rules = entry => ({
  auth: { providers: [{ id: 'steady', name: 'Steady', login: { kind: 'api-key' }, env: { vars: ['STEADY_API_KEY'] } }, entry] },
  providers: {},
  endpointTypes: { engine: {} },
});
const entry = values => ({ id: 'service', name: 'Service', login: { kind: 'api-key' }, env: { vars: ['SERVICE_API_KEY'] }, ...values });
const keyIds = values => extractProviderMeta(rules(entry(values))).apiKeys.map(([id]) => id);

test('a provider omp turned off takes no key, from the announced moment on', () => {
  assert.deepEqual(keyIds({}), ['service', 'steady']);
  assert.deepEqual(keyIds({ disabled: 'Shut down.' }), ['steady']);
  assert.deepEqual(keyIds({ disabled: 'Shut down.', disabledFrom: Date.now() - DAY }), ['steady']);
  assert.deepEqual(keyIds({ disabled: 'Shuts down soon.', disabledFrom: Date.now() + DAY }), ['service', 'steady']);
  assert.deepEqual(extractProviderMeta(rules(entry({ id: 'engine', disabled: 'Gone.' }))).selfHosted, []);
  assert.deepEqual(extractProviderMeta(rules(entry({ storeAs: 'steady', disabled: 'Gone.' }))).storedUnder, []);
});

test('a provider that moved from a key to a sign-in is reported without a key', () => {
  const meta = extractProviderMeta(rules(entry({ login: { kind: 'oauth-code' }, storeAs: 'steady' })));
  assert.deepEqual(meta.apiKeys.map(([id]) => id), ['steady']);
  assert.deepEqual(meta.storedUnder, [['service', 'steady']]);
});

/** An omp whose every entry signs in with an account: it takes no pasted key at all, and its rules are readable. */
const accountsOnly = () => ({
  auth: { providers: ['oauth-code', 'device-code', 'custom'].map(kind => ({ id: kind, name: kind, login: { kind } })) },
  providers: { 'oauth-code': { id: 'oauth-code', envVars: ['OAUTH_CODE_TOKEN'] } },
  endpointTypes: {},
});

test('an omp without key entries is reported as such, an unrecognized one is not', () => {
  assert.deepEqual(extractProviderMeta(accountsOnly()),
    { storedUnder: [], apiKeys: [], selfHosted: [], keyVariables: [['oauth-code', 'OAUTH_CODE_TOKEN']] });

  const change = apply => { const changed = accountsOnly(); apply(changed); return extractProviderMeta(changed); };
  const first = changed => changed.auth.providers[0];
  const unreadable = {
    'a renamed kind of login': changed => { first(changed).login.kind = 'apiKey'; },
    'a login that is no object': changed => { first(changed).login = 'api-key'; },
    'a moved kind': changed => { first(changed).login = { type: 'api-key' }; },
    'a moved login': changed => {
      changed.auth.providers = changed.auth.providers.map(({ login, ...entry }) => ({ ...entry, signIn: login }));
      changed.providers['oauth-code'].seed = { models: [] };
    },
    'a renamed id': changed => { changed.auth.providers[0] = { key: 'x', login: { kind: 'custom' } }; },
    'an entry that is nothing': changed => { changed.auth.providers.push(null); },
    'a key entry whose variable is not found': changed => { first(changed).login.kind = 'api-key'; changed.providers['oauth-code'].envVars = []; changed.providers.other = { id: 'other', envVars: ['OTHER_KEY'] }; },
    'no entries at all': changed => { changed.auth.providers = []; },
    'no providers at all': changed => { changed.providers = {}; },
  };
  for (const [what, apply] of Object.entries(unreadable)) assert.equal(change(apply), null, what);
});

test('renamed variables are not taken for providers that lost their key', () => {
  const changed = rules(entry({}));
  changed.providers = { service: { id: 'service', env: ['SERVICE_API_KEY'] }, other: { id: 'other', env: ['OTHER_API_KEY'] } };
  assert.equal(extractProviderMeta(changed), null);
});

test('every provider omp reads a key for is reported with its variable, but not one that is turned off', () => {
  const variables = values => {
    const changed = rules(entry({ login: { kind: 'oauth-code' }, ...values }));
    changed.providers = { service: { id: 'service', envVars: ['SERVICE_KEY', 'OLD_KEY'] }, unlisted: { id: 'unlisted', envVars: ['UNLISTED_KEY'] } };
    return extractProviderMeta(changed).keyVariables;
  };
  assert.deepEqual(variables({}), [['service', 'SERVICE_KEY'], ['steady', 'STEADY_API_KEY'], ['unlisted', 'UNLISTED_KEY']]);
  assert.deepEqual(variables({ disabled: 'Shut down.' }), [['steady', 'STEADY_API_KEY'], ['unlisted', 'UNLISTED_KEY']]);
});

test('a provider omp cannot sign in to takes a key when omp knows its models and nothing else is needed', () => {
  const offered = (values, provider) => {
    const changed = rules(entry({ login: undefined, ...values }));
    changed.providers = { service: { id: 'service', envVars: ['SERVICE_KEY'], ...provider } };
    return extractProviderMeta(changed).apiKeys.some(([id]) => id === 'service');
  };
  assert.equal(offered({}, { seed: { models: [] } }), true);
  assert.equal(offered({}, { discovery: { label: 'Service' } }), true);
  assert.equal(offered({}, {}), false, 'omp has no address for it, like Azure');
  assert.equal(offered({ env: { hook: 'service' } }, { seed: { models: [] } }), false, 'its credentials are more than a key, like Bedrock');
  assert.equal(offered({ disabled: 'Gone.' }, { seed: { models: [] } }), false);
});

test('a shared model keeps exactly the levels the sharing PC advertises when this omp does not know it', async () => {
  const row = (id, efforts) => ({ id: `openai/${id}`, owned_by: 'openai', ...(efforts ? { reasoning_efforts: efforts } : {}) });
  const body = JSON.stringify({ data: [
    row('new-model', ['minimal', 'low', 'medium', 'high', 'xhigh', 'max']),
    row('narrow', ['high']),
    row('no-thinking', []),
    // The name looks like a reasoning family, but the sharing PC says nothing about it.
    row('deepseek-r1'),
  ] });
  const fetched = async () => ({ ok: true, status: 200, text: async () => body });
  const found = await readModelsDetailed({ id: 'local-shared', name: 'Shared', address: 'https://127.0.0.1:1/v1', shared: true }, fetched, () => undefined);
  assert.equal(found.ok, true);
  const thinking = Object.fromEntries(found.models.map(model => [model.id, [model.reasoning, model.thinking?.efforts]]));
  assert.deepEqual(thinking, {
    'openai/new-model': [true, ['minimal', 'low', 'medium', 'high', 'xhigh', 'max']],
    'openai/narrow': [true, ['high']],
    'openai/no-thinking': [false, undefined],
    'openai/deepseek-r1': [false, undefined],
  });
});
