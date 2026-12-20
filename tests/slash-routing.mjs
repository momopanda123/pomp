// Run with Node 24+: node --test tests/slash-routing.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { commandCatalog, expectedEngineCommand, managedSlashNotice, resolveEngineCommand, slashMatches, slashTakesReferences } from '../src/Pomp.WebUI/src/slashCommands.ts';
import { normalizeCommandsState } from '../src/Pomp.WebUI/src/protocol.ts';

const file = name => ({ name, source: 'file' });
const skill = name => ({ name: `skill:${name}`, source: 'skill' });
const extension = name => ({ name, source: 'extension' });
const builtin = (name, aliases = []) => ({ name, source: 'builtin', aliases });
const names = catalog => catalog.map(item => item.name);
const palette = (rows, off) => commandCatalog(rows, key => key, off);

test('palette spellings invoke the chosen skill, without taking an alias from a page, native or project command', () => {
  const long = `org/${'q'.repeat(124)}`;
  const rows = normalizeCommandsState({ commands: [builtin('model', ['models']), builtin('tools'), extension('pomp-plan'),
    file('review'), skill('stear'), skill('pomp-compact'), skill('models'), skill('review'), skill('plan'), skill(long), skill('off'),
    { name: 'audit:explain', source: 'mcp_prompt' }, { name: 'tools:explain', source: 'mcp_prompt' }, file('models:explain'), skill('plain')] }).commands;
  const entries = palette(rows, ['off']);
  const expected = [long, 'stear', 'pomp-compact', 'models', 'review', 'plan'];
  assert.deepEqual(new Set(names(entries.filter(e => e.group === 'skills'))), new Set([...expected.map(n => `skill:${n}`), 'plain']));
  for (const n of expected) assert.equal(resolveEngineCommand(`skill:${n}`, rows), `skill:${n}`);
  assert.equal(resolveEngineCommand('plain', rows), 'skill:plain');
  assert.equal(resolveEngineCommand('models', rows), 'models');
  assert.ok(names(entries).includes('audit:explain')); assert.equal(resolveEngineCommand('audit:explain', rows), 'audit:explain');
  for (const shadowed of ['tools:explain','models:explain']) { assert.ok(!names(entries).includes(shadowed)); assert.equal(resolveEngineCommand(shadowed, rows), undefined); }
  assert.equal(resolveEngineCommand('review', rows), 'review'); assert.equal(resolveEngineCommand('plan', rows), 'pomp-plan');
  assert.equal(resolveEngineCommand('plan', [skill('plan')]), 'skill:plan');
  for (const unavailable of ['resources','pomp-resources','workflow','pomp-workflow','skill:absent','hotkeys','annotate','green','mcp','fast','off','skill:off'])
    assert.equal(resolveEngineCommand(unavailable, rows, ['off']), undefined, unavailable);
  assert.equal(resolveEngineCommand('workflow', [file('workflow')]), 'workflow');
  assert.equal(resolveEngineCommand('workflow', [skill('workflow')]), 'skill:workflow');
  assert.equal(resolveEngineCommand('hotkeys', [file('hotkeys')]), 'hotkeys');
  assert.equal(resolveEngineCommand('green', [{ name: 'green', source: 'custom' }]), 'green');
  assert.equal(resolveEngineCommand('unrelated', rows), 'unrelated');
  const native = [builtin('move', ['cd']), builtin('wt', ['worktree']), builtin('mcp'), builtin('usage')];
  for (const cmd of ['move','cd','wt','worktree','add-dir','remove-dir','cd:C:/outside','usage:reset'])
    assert.equal(resolveEngineCommand(cmd, native), undefined, cmd);
  assert.equal(expectedEngineCommand('/mcp:test server', native), 'mcp');
  assert.equal(expectedEngineCommand('/usr/bin', native), undefined);
  for (const cmd of ['/session DELETE', '/session:delete', ' /session\nDELETE', '/fresh', '/worktree:C:/dir'])
    assert.ok(managedSlashNotice(cmd), cmd);
  for (const cmd of ['/session info','/session:unpin','/usr/bin','/skill:move','/refresh'])
    assert.equal(managedSlashNotice(cmd), undefined, cmd);
});

test('basket follows the selected implementation and cannot replace a required task or name', () => {
  for (const n of ['plan','skill','command','recipe']) {
    const rows = [extension('pomp-' + n)];
    assert.equal(slashTakesReferences(' /' + n + '\t ', rows), false, n);
    assert.equal(slashTakesReferences(' /' + n + '\nreal argument', rows), true, n);
  }
  assert.equal(slashTakesReferences('/review', [extension('pomp-review'), { name: 'review', source: 'custom' }]), false);
  assert.equal(slashTakesReferences('/plan', [file('plan')]), true);
  assert.equal(slashTakesReferences('/skill:org/a', [skill('org/a')]), true);
  assert.equal(slashTakesReferences('/skill:org/a', []), false);
});

test('MCP subcommand completion only offers RPC verbs, without hiding a user-defined subcommand', () => {
  const verbs = ['list','add','test','reauth','reload','notifications','reconnect','unauth'].map(name => ({ name }));
  const list = cmd => names(slashMatches('/mcp ', 5, 5, palette([{ ...cmd, subcommands: verbs }])));
  assert.deepEqual(list(builtin('mcp')), ['list','add','test','reauth']);
  assert.deepEqual(list(file('mcp')), names(verbs));
});

test('doctor maps to pomp-doctor, autocompletes prompt-audit, and does not attach basket references', () => {
  const rows = [extension('pomp-doctor')];
  assert.equal(resolveEngineCommand('doctor', rows), 'pomp-doctor');
  assert.equal(resolveEngineCommand('doctor', []), undefined);
  assert.equal(resolveEngineCommand('pomp-doctor', []), undefined);
  assert.equal(expectedEngineCommand('/doctor prompt-audit .pomp/skills', rows), 'pomp-doctor');
  assert.equal(slashTakesReferences('/doctor', rows), false);
  assert.equal(slashTakesReferences('/doctor prompt-audit', rows), false);
  const subs = slashMatches('/doctor ', 8, 8, palette(rows));
  assert.deepEqual(subs?.map(item => ({ name: item.name, value: item.value })), [
    { name: 'prompt-audit', value: '/doctor prompt-audit ' },
  ]);
  const filtered = slashMatches('/doctor pr', 10, 10, palette(rows));
  assert.deepEqual(filtered?.map(item => item.name), ['prompt-audit']);
});
