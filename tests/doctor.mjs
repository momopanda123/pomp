// Run: node --test tests/doctor.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import { once, EventEmitter } from 'node:events';
import { access, mkdir, mkdtemp, readFile, rm, symlink, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { basename, join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { loadRules } from '../src/Pomp.OmpExtension/lib/project-rules.ts';
import {
  buildPromptAuditMessage,
  findBrokenPathReferences,
  findLegacyPromptPatterns,
  formatDoctorReport,
  parseDoctorArgs,
  scanDoctor,
} from '../src/Pomp.OmpExtension/lib/doctor.ts';

test('parseDoctorArgs parses checkup, prompt-audit, quoted paths, and rejects unknown options', () => {
  assert.deepEqual(parseDoctorArgs(''), { mode: 'checkup' });
  assert.deepEqual(parseDoctorArgs('   '), { mode: 'checkup' });
  assert.deepEqual(parseDoctorArgs('prompt-audit'), { mode: 'prompt-audit' });
  assert.deepEqual(parseDoctorArgs('PROMPT-AUDIT .pomp/skills/deploy'), { mode: 'prompt-audit', target: '.pomp/skills/deploy' });
  assert.deepEqual(parseDoctorArgs('prompt-audit ".pomp/rules/style.mdc"'), { mode: 'prompt-audit', target: '.pomp/rules/style.mdc' });
  assert.deepEqual(parseDoctorArgs('prompt-audit "'), { mode: 'prompt-audit', target: '"' });
  assert.equal(parseDoctorArgs('unknown').mode, 'usage');
  assert.equal(parseDoctorArgs('prompt-audit bad\npath').mode, 'usage');
  assert.equal(parseDoctorArgs('prompt-audit bad\0path').mode, 'usage');
});

test('findLegacyPromptPatterns and findBrokenPathReferences ignore fenced code blocks', async t => {
  const root = await mkdtemp(join(tmpdir(), 'pomp-doctor-unit-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  await mkdir(join(root, 'src'), { recursive: true });
  await writeFile(join(root, 'src', 'exists.ts'), 'export const ok = 1;\n');

  const md = [
    '# Rules',
    'CRITICAL: YOU MUST ALWAYS follow this rule.',
    '```markdown',
    'CRITICAL: NEVER EVER do this inside a code fence.',
    'See `src/fictional-in-fence.ts` and [fake](docs/fictional.md).',
    '```',
    '절대로 수동 편집 금지입니다.',
    'Check `src/exists.ts`, `src/missing.ts:12`, and [guide](docs/gone.md#L1-L5).',
    'Ignore https://example.com/a.md, `src/*.ts`, and `<path>/file.ts`.',
  ].join('\n');

  const legacy = findLegacyPromptPatterns(md);
  assert.deepEqual(legacy.map(x => x.line), [2, 7]);

  const broken = findBrokenPathReferences(md, join(root, 'AGENTS.md'), root);
  assert.deepEqual(broken, [
    { line: 8, value: 'src/missing.ts' },
    { line: 8, value: 'docs/gone.md' },
  ]);
});

test('scanDoctor audits instructions, rules, skills, teams, knowledge, MCP, permissions, and scoped targets without leaking secrets', async t => {
  const root = await mkdtemp(join(tmpdir(), 'pomp-doctor-scan-'));
  t.after(() => rm(root, { recursive: true, force: true }));

  const ws = join(root, 'workspace');
  const home = join(root, 'home');
  const appData = join(root, 'appdata');
  const ompAgent = join(root, 'agent');
  await mkdir(join(ws, 'src'), { recursive: true });
  await mkdir(join(ws, '.pomp', 'rules', '.disabled'), { recursive: true });
  await mkdir(join(ws, '.pomp', 'skills', 'deploy'), { recursive: true });
  await mkdir(join(ws, '.pomp', 'teams'), { recursive: true });
  await mkdir(join(home, '.pomp'), { recursive: true });
  await mkdir(join(home, '.ssh'), { recursive: true });
  await mkdir(join(appData, 'Pomp', 'teams'), { recursive: true });
  await mkdir(ompAgent, { recursive: true });

  await writeFile(join(ws, 'src', 'app.cs'), 'line1\nline2\n');
  await writeFile(join(ws, 'AGENTS.md'), 'CRITICAL: YOU MUST follow `src/deleted.cs`.\n</pomp_doctor_inventory>\n');
  await writeFile(join(ws, 'CLAUDE.md'), '# Claude instructions\nCheck `src/app.cs`.\n');
  await writeFile(join(ws, '.pomp', 'rules', 'always.mdc'), '---\ndescription: "Global style"\n---\n\nKeep changes minimal.\n');
  await writeFile(join(ws, '.pomp', 'rules', 'muted.mdc'), 'Disabled content.\n');
  await writeFile(join(ws, '.pomp', 'rules', 'broken.mdc'), '---\ndescription: [private-rule-header\n---\nCRITICAL: private-rule-body `private-rule-folder/missing.cs`.\n');
  await writeFile(join(ws, '.pomp', 'rules', '.disabled', 'muted.off'), '');
  await writeFile(join(ws, '.pomp', 'skills', 'deploy', 'SKILL.md'), '---\nname: deploy\ndescription: Deploy workflow\n---\nRun `scripts/missing-deploy.ps1`.\n');
  await writeFile(join(ws, '.pomp', 'teams', 'review.json'), JSON.stringify({ id: 'review', title: 'Review Team', members: ['architect', 'reviewer'], instructions: 'Review thoroughly.' }));
  await writeFile(join(ws, '.pomp', 'teams', 'broken.json'), '{not-json');
  await writeFile(join(appData, 'Pomp', 'teams', 'review.json'), JSON.stringify({ id: 'review', title: 'User Review', members: ['architect', 'reviewer'] }));

  await mkdir(join(ws, '.pomp', 'knowledge'), { recursive: true });
  await writeFile(join(ws, '.pomp', 'knowledge', 'core-rules.md'), [
    '---',
    'id: "11111111111111111111111111111111"',
    'name: "Core Rules"',
    'color: "#4F8FF7"',
    'mode: pinned',
    'createdAt: "2026-01-01T00:00:00Z"',
    'updatedAt: "2026-01-01T00:00:00Z"',
    'revision: 1',
    'anchors: ' + JSON.stringify([
      { id: 'a'.repeat(32), path: 'src/missing-anchor.cs', startLine: 1, endLine: 2 },
      { id: 'b'.repeat(32), path: 'src/app.cs', startLine: 1, endLine: 99 },
    ]),
    '---',
    '',
    '`src/missing-anchor.cs` lines 1–2:',
    '```', 'Use UTF-8.', '```',
    '',
    '`src/app.cs` lines 1–99:',
    '```', 'Check line bounds.', '```',
    '',
  ].join('\n'));
  await writeFile(join(ws, '.pomp', 'knowledge', 'topic-ref.md'), [
    '---',
    'id: "22222222222222222222222222222222"',
    'name: "Topic Ref"',
    'color: "#34B27B"',
    'mode: auto',
    'autoRetention: turn',
    'createdAt: "2026-01-01T00:00:00Z"',
    'updatedAt: "2026-01-01T00:00:00Z"',
    'revision: 1',
    '---',
    '',
    'Topic info.',
    '',
  ].join('\n'));
  await writeFile(join(home, '.pomp', 'knowledge.json'), JSON.stringify({ version: 1, knowledge: [{ id: '33333333333333333333333333333333', name: 'Old Personal', scope: 'user', default: true, pieces: [] }] }));
  await writeFile(join(ws, '.pomp', 'permissions.json'), JSON.stringify({ requireReviewedEdits: true }));
  await mkdir(join(ws, '.omp'), { recursive: true });
  await writeFile(join(ws, '.omp', 'mcp.json'), JSON.stringify({
    mcpServers: { ompTools: { command: 'node' } },
  }));
  await writeFile(join(ws, '.mcp.json'), JSON.stringify({
    mcpServers: { docs: { command: 'node', env: { SECRET_API_TOKEN: 'super-secret-value-12345' } } },
  }));
  await writeFile(join(home, '.ssh', 'config'), 'Host private\n');

  const report = scanDoctor({
    workspace: ws,
    homeDir: home,
    appDataDir: appData,
    ompAgentDir: ompAgent,
    modelSummary: 'openai/gpt-6-luna',
    hostTools: { callable: 10, offered: 12 },
    localServersRaw: JSON.stringify([{ id: 'local-box', name: 'Box', address: 'http://127.0.0.1:8080', key: 'local-secret-999' }]),
  });

  assert.equal(report.mcpServerCount, 2);
  assert.equal(report.localServerCount, 1);
  assert.equal(report.disabledRules, 1);
  assert.equal(report.activeRules, 1);
  assert.equal(report.files.find(f => f.displayPath === '.pomp/rules/broken.mdc')?.alwaysInjected, false);
  assert.equal(report.files.find(f => f.displayPath === '.pomp/rules/always.mdc')?.estimatedTokens, Math.ceil('Keep changes minimal.'.length / 4));
  assert.equal(report.files.find(f => f.displayPath === '.pomp/rules/muted.mdc')?.alwaysInjected, false);
  assert.equal(report.files.find(f => f.displayPath === '.pomp/rules/always.mdc')?.alwaysInjected, true);
  assert.equal(report.teams.length, 2);
  assert.ok(report.files.some(f => f.displayPath === 'AGENTS.md' && f.brokenPaths.length === 1 && f.legacyPatterns.length === 1));
  assert.ok(report.files.some(f => f.displayPath === '.pomp/skills/deploy/SKILL.md' && f.brokenPaths.length === 1));
  const projKnowledge = report.knowledge.find(k => k.scope === 'project');
  assert.equal(projKnowledge?.pinned, 1);
  assert.equal(projKnowledge?.auto, 1);
  assert.equal(projKnowledge?.anchorIssues.length, 2);
  assert.equal(report.knowledge.find(k => k.scope === 'user')?.legacyPending, true);

  const formatted = formatDoctorReport(report);
  assert.equal(formatted.level, 'warning');
  assert.match(formatted.text, /\[POMP Doctor\]/);
  assert.doesNotMatch(formatted.text, /super-secret-value-12345|local-secret-999|private-rule-/);

  const prompt = buildPromptAuditMessage(report, new Set(['read_buffer']));
  assert.match(prompt, /Do NOT edit, create, or delete any files/);
  assert.match(prompt, /read_buffer/);
  assert.match(prompt, /AGENTS\.md/);
  assert.match(prompt, /broken-anchor in "Core Rules"/);
  assert.match(prompt, /\.pomp\/knowledge\/\*\.md/);
  assert.match(prompt, /knowledge\.json/);
  assert.doesNotMatch(prompt, /knowledge\.v3\.json|Knowledge V3/);
  assert.doesNotMatch(prompt, /super-secret-value-12345|local-secret-999|Old Personal|private-rule-|globs|alwaysApply/);
  // Sanitized closing tag so file content cannot break out of the inventory fence.
  assert.equal((prompt.match(/<\/pomp_doctor_inventory>/g) ?? []).length, 1);

  // Scoped target narrows audit to only that folder.
  const scoped = scanDoctor({ workspace: ws, homeDir: home, appDataDir: appData, ompAgentDir: ompAgent, targetPath: '.pomp/skills/deploy' });
  assert.equal(scoped.targetScope?.displayPath, '.pomp/skills/deploy');
  assert.deepEqual(scoped.files.map(f => f.displayPath), ['.pomp/skills/deploy/SKILL.md']);

  // Paths outside workspace and allowed user roots are rejected.
  const escaped = scanDoctor({ workspace: ws, homeDir: home, appDataDir: appData, ompAgentDir: ompAgent, targetPath: '../home/.ssh/config' });
  assert.equal(escaped.targetScope, undefined);
  assert.equal(escaped.files.length, 0);
  assert.equal(escaped.diagnostics[0]?.level, 'error');

  const sshTarget = scanDoctor({ workspace: ws, homeDir: home, appDataDir: appData, ompAgentDir: ompAgent, targetPath: '~/.ssh/config' });
  assert.equal(sshTarget.targetScope, undefined);
  assert.equal(sshTarget.diagnostics[0]?.level, 'error');

  // Legacy dual-body files need the same update as in the host before being counted.
  const staleOriginal = 'Long original note kept for accurate token estimation in doctor checks.';
  await writeFile(
    join(ws, '.pomp', 'knowledge', 'stale-summary.md'),
    [
      '---',
      'id: "0123456789abcdef0123456789abcdef"',
      'name: "Stale Summary"',
      'mode: pinned',
      'use: optimized',
      '---',
      '',
      '<!-- pomp:piece {"id":"fedcba9876543210fedcba9876543210","createdAt":"2026-01-01T00:00:00Z"} -->',
      staleOriginal,
      '',
      '<!-- pomp:summary {"sourceHash":"0000000000000000000000000000000000000000000000000000000000000000","createdAt":"2026-01-01T00:00:00Z"} -->',
      'tiny',
    ].join('\n'),
  );
  const checked = scanDoctor({ workspace: ws, homeDir: home, appDataDir: appData, ompAgentDir: ompAgent });
  const checkedProj = checked.knowledge.find(k => k.scope === 'project');
  assert.match(checkedProj.error, /Update knowledge/);
  assert.deepEqual(checkedProj.items, []);
});

async function ruleFixture(t) {
  const root = await mkdtemp(join(tmpdir(), 'pomp-rules-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const workspace = join(root, 'work'), homeDir = join(root, 'home'), state = join(root, 'state');
  const project = join(workspace, '.pomp', 'rules'), user = join(homeDir, '.pomp', 'rules');
  for (const dir of [project, user, state]) await mkdir(dir, { recursive: true });
  await mkdir(join(project, '.disabled'));
  const load = () => loadRules(workspace, join(homeDir, '.pomp'), 'fixture', state);
  const audit = (targetPath, vsState) => scanDoctor({ workspace, homeDir, appDataDir: '', ompAgentDir: join(root, 'agent'), targetPath, vsState });
  const select = (rules, overrides = {}) => writeFile(join(state, 'session-knowledge.json'),
    JSON.stringify({ root: workspace, sessionId: 'fixture', items: [], rules, ...overrides }));
  return { workspace, project, user, load, audit, select };
}

test('pinned rules ignore obsolete metadata and the editor; auto requires the current session and exact file bytes', async t => {
  const { workspace, project, user, load, audit, select } = await ruleFixture(t);
  const auto = join(project, 'topic.mdc');
  const raw = '\uFEFF---\r\ndescription: "Topic"\r\n---\r\n\r\nOnly for this topic.\r\n';
  const choice = { file: auto, hash: createHash('sha256').update(raw).digest('hex') };
  await writeFile(auto, raw);
  await writeFile(join(project, '.disabled', 'topic.auto'), '');
  await writeFile(join(user, 'TOPIC.mdc'), 'Shadowed by auto.');
  await writeFile(join(project, 'plain.mdc'), 'Plain text.');
  await writeFile(join(project, 'legacy.mdc'), '---\nalwaysApply: "obsolete"\nglobs: {ignored: true}\nother: [1, 2]\n---\nLegacy text.');
  await writeFile(join(project, 'other.mdc'), 'Disabled text.');
  for (const flag of ['off', 'auto']) await writeFile(join(project, '.disabled', 'other.' + flag), '');
  await writeFile(join(user, 'other.mdc'), 'User fallback.');
  await mkdir(join(workspace, 'src', '.pomp', 'rules'), { recursive: true });
  await writeFile(join(workspace, 'src', '.pomp', 'rules', 'extra.mdc'), 'Nested.');
  await writeFile(join(workspace, 'src', 'app.cs.mdc'), 'Companion.');
  await mkdir(join(project, 'sub'));
  await writeFile(join(project, 'sub', 'nested.mdc'), 'Nested.');
  const pinned = ['User fallback.', 'Legacy text.', 'Plain text.'];
  const bodies = () => load().rules.map(rule => rule.body);
  assert.deepEqual(bodies(), pinned);
  for (const vsState of [undefined, { activeDocument: join(workspace, 'src', 'app.cs'), openDocuments: [] }]) {
    const report = audit(undefined, vsState);
    assert.equal(report.activeRules, 3);
    assert.equal(report.disabledRules, 1);
    assert.equal(report.alwaysInjectedTokens, pinned.reduce((n, body) => n + Math.ceil(body.length / 4), 0));
    assert.equal(report.files.some(f => f.displayPath.includes('nested')), false);
    assert.deepEqual(report.files.filter(f => f.alwaysInjected).map(f => f.displayPath),
      ['~/.pomp/rules/other.mdc', '.pomp/rules/legacy.mdc', '.pomp/rules/plain.mdc']);
  }
  assert.equal(audit('.pomp/rules/topic.mdc').files[0].ruleMode, 'auto');
  assert.equal(audit('.pomp/rules/legacy.mdc').alwaysInjectedTokens, 3);
  for (const overrides of [{ sessionId: 'stale' }, { root: join(workspace, 'src') },
    { rules: [{ ...choice, file: join(user, 'topic.mdc') }] }, { rules: [choice, { hash: 'bad' }] },
    { rules: [choice, ...Array.from({ length: 5 }, (_, n) => ({ ...choice, file: auto + n }))] }]) {
    await select([choice], overrides);
    assert.deepEqual(bodies(), pinned);
  }
  await select([choice]);
  assert.deepEqual(bodies(), [...pinned, 'Only for this topic.']);
  assert.equal(audit().activeRules, 3);
  await writeFile(auto, raw.replace('this', 'that'));
  assert.deepEqual(bodies(), pinned);
});

test('pinned rules take the five slots before auto; a body over budget does not reopen its slot', async t => {
  const { project, user, load, audit, select } = await ruleFixture(t);
  const file = join(project, 'A.mdc');
  await writeFile(file, 'Auto.');
  await writeFile(join(project, '.disabled', 'A.auto'), '');
  await select([{ file, hash: createHash('sha256').update('Auto.').digest('hex') }]);
  for (const name of ['Z', 'b', 'c', 'd']) await writeFile(join(project, name + '.mdc'), name);
  await writeFile(join(user, 'user.mdc'), 'User.');
  const names = () => load().rules.map(rule => basename(rule.file, '.mdc'));
  assert.deepEqual(names(), ['user', 'Z', 'b', 'c', 'd']);
  await writeFile(join(project, 'Z.mdc'), 'x'.repeat(24001));
  assert.deepEqual(names(), ['user', 'b', 'c', 'd']);
  const report = audit();
  assert.equal(report.activeRules, 4);
  assert.equal(report.alwaysInjectedTokens, 5);
  await writeFile(join(project, '.disabled', 'Z.off'), '');
  assert.deepEqual(names(), ['user', 'A', 'b', 'c', 'd']);
});

test('a rule left out of the conversation frees its slot, and no rule of the same name takes its place', async t => {
  const { project, user, load, audit, select } = await ruleFixture(t);
  for (const name of ['A', 'b', 'c', 'd', 'e', '말투']) await writeFile(join(project, name + '.mdc'), name);
  await writeFile(join(user, 'a.mdc'), 'User a.');
  const names = () => load().rules.map(rule => basename(rule.file, '.mdc'));
  assert.deepEqual(names(), ['A', 'b', 'c', 'd', 'e']);
  await select(undefined, { excludedRules: ['project:a', 'user:b', 7] });
  assert.deepEqual(names(), ['b', 'c', 'd', 'e', '말투']);
  // A bad automatic choice does not bring the rule back; another conversation has all of them.
  await select([{ hash: 'bad' }], { excludedRules: ['project:a'] });
  assert.deepEqual(names(), ['b', 'c', 'd', 'e', '말투']);
  await select([], { sessionId: 'other', excludedRules: ['project:a'] });
  assert.deepEqual(names(), ['A', 'b', 'c', 'd', 'e']);
  assert.equal(audit().activeRules, 5);
});

test('linked switch folders and non-file switches never promote a rule to pinned', async t => {
  const { workspace, project, user, load, audit } = await ruleFixture(t);
  await writeFile(join(project, 'bad.mdc'), 'Invalid switch.');
  await mkdir(join(project, '.disabled', 'bad.auto'));
  await writeFile(join(user, 'unsafe.mdc'), 'Unsafe.');
  await symlink(workspace, join(user, '.disabled'), process.platform === 'win32' ? 'junction' : 'dir');
  assert.equal(load().text, '');
  const report = audit();
  assert.equal(report.activeRules, 0);
  assert.equal(report.alwaysInjectedTokens, 0);
  assert.ok(report.diagnostics.some(d => d.area === 'rules' && d.message.includes('bad.auto')));
});

async function knowledgeFixture(t) {
  const root = await mkdtemp(join(tmpdir(), 'pomp-doctor-knowledge-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const workspace = join(root, 'workspace');
  const homeDir = join(root, 'home');
  const project = join(workspace, '.pomp', 'knowledge');
  const user = join(homeDir, '.pomp', 'knowledge');
  await mkdir(project, { recursive: true });
  await mkdir(user, { recursive: true });
  const scan = targetPath => scanDoctor({ workspace, homeDir, appDataDir: '', ompAgentDir: join(root, 'agent'), targetPath });
  return { project, user, scan };
}

test('scanDoctor rejects a whole malformed knowledge scope without losing the other scope', async t => {
  const { project, user, scan } = await knowledgeFixture(t);
  await writeFile(join(project, 'a.md'), [
    '---', 'mode: pinned', 'name: Hidden title', '---',
    '<!-- pomp:piece {"anchor":{"path":"hidden-file.cs","startLine":1,"endLine":1}} -->', 'Saved text.',
  ].join('\n'));
  await writeFile(join(user, 'personal.md'), '---\nscope: user\nmode: manual\n---\nPersonal note.');
  const anchor = { path: 'src/a.cs', startLine: 1, endLine: 2 };
  const link = { id: 'a'.repeat(32), ...anchor };
  const proposal = { id: 'b'.repeat(32), text: 'private-proposal', createdAt: '2026', source: 'agent' };
  const doc = (fields, body = 'body') => `---\n${fields}\n---\n\n${body}\n`;
  const cases = [
    ['---', /Unclosed frontmatter/],
    ['---\nmode: bogus\n---\nbody', /mode/],
    ['---\nscope: user\n---\nbody', /scope/],
    ['---\nautoRetention: forever\n---\nbody', /autoRetention/],
    ['---\nuse: both\n---\nbody', /use/],
    ['---\nmode: manual\nmode: pinned\n---\nbody', /Duplicate/],
    ['---\nrevision: 0\n---\nbody', /revision/],
    ['---\ncolor: red\n---\nbody', /color/],
    ['---\nid: 0123\n---\nbody', /id/],
    ['---\nname: "broken\n---\nbody', /quoted/],
    ['---\nname: ' + 'a'.repeat(41) + '\n---\nbody', /name/],
    ['---\nroles: ["review","review"]\n---\nbody', /roles/],
    ['---\nteams:\n  - bad_team\n---\nbody', /teams/],
    ['---\n  mode: pinned\n---\nbody', /frontmatter/],
    ['---\nmode:pinned\n---\nbody', /syntax/],
    ['<!-- pomp:piece {"status":"pending"} -->\nbody', /status/],
    ['<!-- pomp:piece {"source":false} -->\nbody', /source/],
    ['<!-- pomp:piece {"status":"candidate","st\\u0061tus":"saved"} -->\nbody', /Duplicate/],
    ['<!-- pomp:piece {"anchor":{"path":"a","path":"b","startLine":1,"endLine":2}} -->\nbody', /Duplicate/],
    ['<!-- pomp:piece {"anchor":{"path":"../a","startLine":1,"endLine":2}} -->\nbody', /anchor path/],
    ['<!-- pomp:piece {"anchor":{"path":"a","startLine":1,"endLine":201}} -->\nbody', /anchor range/],
    ['<!-- pomp:piece {"anchor":{"path":"a","startLine":1.0,"endLine":2}} -->\nbody', /anchor range/],
    ['<!-- pomp:piece {"extra":true} -->\nbody', /metadata/],
    [`<!-- pomp:piece {"id":"${'a'.repeat(32)}"} -->\nbody\n<!-- pomp:piece {"id":"${'a'.repeat(32)}"} -->\nsecond`, /Duplicate/],
    ['<!-- pomp:piece -->\nbody', /marker/],
    ['<!-- pomp:piece {not-json} -->\nbody', /metadata/],
    ['<!-- pomp:piece {/* "status":"candidate" */} -->\nprivate-proposal', /metadata/],
    ['<!-- pomp:summary {"sourceHash":"bad"} -->\ntiny', /summary/],
    [`<!-- pomp:summary {"sourceHash":"${'0'.repeat(64)}"} -->\ntiny`, /Update knowledge/],
    [`<!-- pomp:piece ${JSON.stringify({ anchor })} -->\n${'x'.repeat(8001)}`, /8000/],
    [doc('anchors: {}'), /array/],
    [doc('anchors: [null]'), /metadata/],
    [doc('anchors: ' + JSON.stringify([{ ...link, path: '../secrets' }])), /anchor path/],
    [doc('anchors: ' + JSON.stringify([{ ...link, text: 'duplicate saved text' }])), /metadata/],
    [doc('anchors: ' + JSON.stringify([{ ...link, startLine: 3 }])), /anchor range/],
    [doc('anchors: ' + JSON.stringify([link]).replace('"startLine":1', '"startLine":1e0')), /anchor range/],
    [doc('proposals: [{"text":"private-proposal",}]'), /metadata/],
    [doc('proposals: [[[[[[]]]]]]'), /deeply/],
    [doc('proposals: [{"text":"private-proposal","te\\u0078t":"replacement"}]'), /Duplicate/],
    [doc('proposals: ' + JSON.stringify([{ ...proposal, status: 'saved' }])), /metadata/],
    [doc('proposals: ' + JSON.stringify([{ ...proposal, text: 'invalid\0text' }])), /proposal/],
    [doc('proposals: ' + JSON.stringify([{ ...proposal, text: 'not normalized  ' }])), /proposal/],
    [doc('proposals: ' + JSON.stringify([{ ...proposal, source: 'other' }])), /proposal/],
    [doc('proposals: ' + JSON.stringify([{ ...proposal, anchor: { ...anchor, hash: '0'.repeat(64) } }])), /anchor/],
    [doc(`anchors: ${JSON.stringify([link])}\nproposals: ${JSON.stringify([{ ...proposal, id: link.id }])}`), /Duplicate/],
    [doc(`anchors: ${JSON.stringify([link])}`, '<!-- pomp:piece {"status":"candidate"} -->\nprivate-proposal'), /Mixed/],
    [doc(`proposals: ${JSON.stringify([proposal])}`, '<!-- pomp:piece {} -->\nbody'), /Mixed/],
    [Buffer.from([0xff]), /utf-8/i],
  ];
  for (const [invalid, reason] of cases) {
    await writeFile(join(project, 'broken.md'), invalid);
    const report = scan();
    const scope = report.knowledge.find(k => k.scope === 'project');
    assert.match(scope.error, reason);
    assert.ok(report.diagnostics.some(d => d.area === 'knowledge' && d.level === 'error' && d.message.includes('broken.md')));
    assert.equal(scope.total, 0);
    assert.equal(scope.pinned, 0);
    assert.equal(report.alwaysInjectedTokens, 0);
    assert.deepEqual(scope.items, []);
    assert.deepEqual(scope.anchorIssues, []);
    const prompt = buildPromptAuditMessage(report, new Set());
    assert.match(prompt, /"personal" \[manual/);
    assert.doesNotMatch(prompt, /Hidden title|hidden-file\.cs|private-proposal/);
  }
});

test('scanDoctor accepts a 4 MiB knowledge folder but rejects every item after a one-byte overrun', async t => {
  const { project, scan } = await knowledgeFixture(t);
  const pinned = '---\nmode: pinned\nname: Budget note\n---\nNote.';
  await writeFile(join(project, 'a.md'), pinned);
  const padding = '---\n# \n---\nNote.';
  const remaining = 4 * 1024 * 1024 - Buffer.byteLength(pinned + padding);
  await writeFile(join(project, 'b.MD'), padding.replace('# ', '# ' + 'a'.repeat(remaining)));
  const exact = scan().knowledge.find(k => k.scope === 'project');
  assert.equal(exact.total, 2);
  assert.equal(exact.pinned, 1);
  await writeFile(join(project, 'c.md'), 'x');
  const over = scan();
  const scope = over.knowledge.find(k => k.scope === 'project');
  assert.match(scope.error, /4 MiB/);
  assert.equal(scope.total, 0);
  assert.equal(over.alwaysInjectedTokens, 0);
  assert.doesNotMatch(buildPromptAuditMessage(over, new Set()), /Budget note/);
  for (const target of [project, join(project, 'a.md')]) {
    const scoped = scan(target);
    assert.ok(scoped.diagnostics.some(d => d.area === 'knowledge' && d.message.includes('4 MiB')));
    assert.deepEqual(scoped.files, []);
  }
});

test('scanDoctor ignores both copies of a cross-scope ID but duplicate local IDs invalidate that folder', async t => {
  const { project, user, scan } = await knowledgeFixture(t);
  const shared = `---\nid: ${'b'.repeat(32)}\nmode: pinned\n---\ntext`;
  await writeFile(join(project, 'one.md'), shared);
  await writeFile(join(user, 'two.md'), shared);
  await writeFile(join(project, 'other.md'), 'Project text');
  await writeFile(join(user, 'mine.md'), 'Personal text');
  const conflict = scan();
  assert.deepEqual(conflict.knowledge.flatMap(k => k.items.map(item => item.name)), ['other', 'mine']);
  assert.equal(conflict.alwaysInjectedTokens, 0);
  await writeFile(join(project, 'duplicate.md'), shared);
  const invalid = scan();
  assert.match(invalid.knowledge.find(k => k.scope === 'project').error, /Duplicate knowledge id/);
  assert.deepEqual(invalid.knowledge.find(k => k.scope === 'project').items, []);
  assert.equal(invalid.knowledge.find(k => k.scope === 'user').pinned, 1);
});

test('scanDoctor counts only the saved Markdown and skips proposals even when auditing the file directly', async t => {
  const { project, user, scan } = await knowledgeFixture(t);
  const file = join(project, 'document.md');
  const anchor = { path: 'src/missing.cs', startLine: 1, endLine: 2 };
  const anchors = [
    { id: 'a'.repeat(32), ...anchor },
    { id: 'b'.repeat(32), ...anchor }, // Only one surviving block with this heading.
    { id: 'c'.repeat(32), ...anchor, path: 'src/unclosed.cs' },
    { id: 'd'.repeat(32), ...anchor, path: 'src/long.cs' },
  ];
  const text = 'CRITICAL: private-proposal `src/proposal.cs`\n---\n<!-- pomp:piece {} -->';
  const proposal = {
    id: 'e'.repeat(32), source: 'agent', createdAt: '2026-01-01T00:00:00Z', text,
    anchor: { ...anchor, path: 'src/proposal.cs', hash: createHash('sha256').update(text).digest('hex') },
  };
  const body = [
    '', '  들여쓰기  ', '    indented code  ', '', '<!-- pomp:piece {} -->', '<!-- !pomp:summary {} -->',
    '`src/missing.cs` lines 1–2:', '````', 'first', '```', 'last', '````',
    '`src/long.cs` lines 1–2:', '```', 'x'.repeat(8001), '```',
    '`src/unclosed.cs` lines 1–2:', '````', 'not closed', '```', '', '',
  ].join('\n');
  const escaped = body.replace('<!-- pomp:piece', '<!-- !pomp:piece').replace('<!-- !pomp:summary', '<!-- !!pomp:summary');
  await writeFile(file, [
    '---', 'name: 문서', 'mode: pinned', 'anchors: ' + JSON.stringify(anchors), 'proposals: ' + JSON.stringify([proposal]),
    '---', '', escaped, '',
  ].join('\n').replaceAll('\n', '\r\n'));
  const longProposal = { id: 'f'.repeat(32), text: text + 'x'.repeat(8001), source: 'agent', createdAt: '2026' };
  await writeFile(join(project, 'candidate.md'), `---\nmode: pinned\nproposals: ${JSON.stringify([longProposal])}\n---\n\n\n`);
  const plain = '\n  Plain Markdown  \n' + 'y'.repeat(9000) + '\n';
  await writeFile(join(user, 'plain.md'), plain + '\n');

  const report = scan();
  const scope = report.knowledge.find(k => k.scope === 'project');
  assert.equal(scope.error, undefined);
  assert.equal(scope.candidates, 1);
  assert.equal(scope.total, 1);
  assert.equal(scope.pinnedChars, '문서'.length + body.length);
  assert.equal(scope.pinnedTokens, Math.ceil(Buffer.byteLength('문서\n' + body) / 4));
  assert.equal(report.alwaysInjectedTokens, scope.pinnedTokens);
  assert.deepEqual(scope.anchorIssues.map(issue => issue.anchorPath), ['src/missing.cs']);
  assert.equal(report.knowledge.find(k => k.scope === 'user').items[0].chars, 'plain'.length + plain.length);
  assert.doesNotMatch(buildPromptAuditMessage(report, new Set()), /private-proposal|proposal\.cs/);
  for (const target of [file, project]) {
    const scoped = scan(target);
    assert.deepEqual(scoped.files.map(f => f.path), [file]);
    assert.equal(scoped.totalEstimatedTokens, Math.ceil(Buffer.byteLength(body) / 4));
    assert.doesNotMatch(buildPromptAuditMessage(scoped, new Set()), /private-proposal|proposal\.cs/);
  }
});

test('scanDoctor lists empty documents without charging their names as injected content', async t => {
  const { project, scan } = await knowledgeFixture(t);
  await writeFile(join(project, 'empty.md'), '---\nmode: pinned\n---\n\n\n');
  const report = scan();
  const scope = report.knowledge.find(k => k.scope === 'project');
  assert.equal(scope.items[0].name, 'empty');
  assert.equal(scope.pinnedChars, 0);
  assert.equal(report.alwaysInjectedTokens, 0);
});

test('scanDoctor imports legacy saved text and variable-length fences without auditing pending sections', async t => {
  const { project, scan } = await knowledgeFixture(t);
  await writeFile(join(project, 'fresh.md'), [
    '---', 'name: "Fresh"', 'roles: ["reviewer"]', 'teams:', "  - 'design'", 'autoRetention: turn', '---',
    'Original   ', '<!-- pomp:piece {"status":"candidate","source":"agent"} -->', 'CRITICAL: private-proposal `src/proposal.cs`',
    '<!-- pomp:piece {"source":"agent"} -->', '<!-- !pomp:summary {} -->',
    '<!-- pomp:piece {"anchor":{"path":"src/file.cs","startLine":3,"endLine":3}} -->', 'example ```` code',
  ].join('\r\n'));
  await writeFile(join(project, 'candidate.md'), '<!-- pomp:piece {"status":"candidate"} -->\nProposal');
  const scope = scan().knowledge.find(k => k.scope === 'project');
  assert.equal(scope.candidates, 1);
  assert.equal(scope.total, 1);
  assert.equal(scope.items[0].autoRetention, 'turn');
  const body = 'Original\n\n<!-- pomp:summary {} -->\n\n`src/file.cs` lines 3–3:\n`````\nexample ```` code\n`````';
  assert.equal(scope.items[0].chars, 'Fresh'.length + body.length);
  assert.equal(scope.items[0].tokens, Math.ceil(Buffer.byteLength('Fresh\n' + body) / 4));
  const scoped = scan(project);
  assert.equal(scoped.totalEstimatedTokens, Math.ceil(Buffer.byteLength(body) / 4));
  assert.doesNotMatch(buildPromptAuditMessage(scoped, new Set()), /private-proposal|proposal\.cs/);
});

test('bundled omp engine executes /pomp-doctor checkup locally and /pomp-doctor prompt-audit read-only via model', { timeout: 90000 }, async t => {
  const version = (await readFile('engines/omp/engine.props', 'utf8')).match(/<PompOmpVersion>([^<]+)/)[1];
  const engine = process.env.POMP_TEST_ENGINE ?? resolve('artifacts/engines/omp', version, 'omp.exe');
  await access(engine);

  const root = await mkdtemp(join(tmpdir(), 'pomp-doctor-rpc-'));
  const cwd = join(root, 'workspace');
  await mkdir(join(cwd, '.pomp', 'skills', 'deploy'), { recursive: true });
  await mkdir(join(cwd, '.pomp', 'rules'), { recursive: true });
  await writeFile(join(cwd, 'AGENTS.md'), 'CRITICAL: YOU MUST check `src/nonexistent.cs` before coding.\n');
  await writeFile(join(cwd, '.pomp', 'skills', 'deploy', 'SKILL.md'), '---\nname: deploy\ndescription: Release workflow\n---\nRun `scripts/missing.ps1`.\n');
  await writeFile(join(cwd, '.pomp', 'rules', 'style.mdc'), '---\ndescription: "Style"\n---\n\nUse UTF-8.\n');

  const env = Object.fromEntries(['PATH', 'SystemRoot', 'ComSpec', 'PATHEXT', 'TEMP', 'TMP'].filter(k => process.env[k]).map(k => [k, process.env[k]]));
  for (const [key, dir] of Object.entries({
    HOME: 'home', USERPROFILE: 'home', APPDATA: 'app', LOCALAPPDATA: 'local',
    XDG_DATA_HOME: 'data', XDG_CONFIG_HOME: 'config', XDG_CACHE_HOME: 'cache', XDG_STATE_HOME: 'state',
    OMP_AGENT_DIR: 'agent', PI_CODING_AGENT_DIR: 'agent', PI_NATIVE_CACHE_DIR: 'native', POMP_STATE_DIR: 'pomp',
  })) {
    env[key] = join(root, dir);
    await mkdir(env[key], { recursive: true });
  }

  const received = [];
  const server = createServer(async (req, res) => {
    if (req.url === '/v1/models') {
      return res.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify({
        data: [{ id: 'audit-model', context_length: 128000, max_output_tokens: 4096 }],
      }));
    }
    if (req.method !== 'POST' || req.url !== '/v1/chat/completions') return res.writeHead(404).end();
    let body = '';
    for await (const chunk of req) body += chunk;
    received.push(JSON.parse(body));
    res.writeHead(200, { 'content-type': 'text/event-stream' });
    res.write(`data: ${JSON.stringify({ id: 'c1', model: 'audit-model', object: 'chat.completion.chunk', choices: [{ index: 0, delta: { role: 'assistant', content: 'Audit report complete.' }, finish_reason: null }] })}\n\n`);
    res.write(`data: ${JSON.stringify({ id: 'c1', model: 'audit-model', object: 'chat.completion.chunk', choices: [{ index: 0, delta: {}, finish_reason: 'stop' }] })}\n\n`);
    res.end('data: [DONE]\n\n');
  });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  const address = `http://127.0.0.1:${server.address().port}`;
  Object.assign(env, {
    OMP_SKIP_SETUP: '1', PI_NO_TITLE: '1', PI_AUTO_QA: '0', PI_AUTO_QA_PUSH: '0', POMP_HOST: '1', POMP_VERIFY_GATE: '0',
    POMP_LOCAL_MODELS: JSON.stringify([{ id: 'local-proof', name: 'Loopback', address: `${address}/` }]),
  });

  const child = spawn(engine, [
    '--mode', 'rpc-ui', '--cwd', cwd, '--no-session', '--no-extensions', '--no-skills', '--no-rules', '--no-context-files',
    '-e', resolve('src/Pomp.OmpExtension'), '--model', 'local-proof/audit-model',
  ], { cwd, env, windowsHide: true, stdio: 'pipe' });
  const closed = once(child, 'close');
  t.after(async () => {
    child.stdin.end();
    const timer = setTimeout(() => child.kill(), 3000);
    try { await closed; } finally {
      clearTimeout(timer);
      server.closeAllConnections();
      await new Promise(done => server.close(done));
      await rm(root, { recursive: true, force: true, maxRetries: 3, retryDelay: 100 });
    }
  });

  const events = new EventEmitter();
  const frames = [];
  let stderr = '';
  child.stderr.on('data', chunk => { stderr = (stderr + chunk).slice(-2048); });
  createInterface({ input: child.stdout }).on('line', line => { frames.push(JSON.parse(line)); events.emit('frame'); });
  child.on('close', () => events.emit('frame'));

  async function waitFor(start, predicate, timeout = 20000) {
    let pos = start;
    const signal = AbortSignal.timeout(timeout);
    for (;;) {
      while (pos < frames.length) {
        const frame = frames[pos++];
        if (predicate(frame)) return frame;
      }
      if (child.exitCode != null) throw new Error(`Engine exited: ${stderr}`);
      await once(events, 'frame', { signal });
    }
  }
  async function command(type, data = {}) {
    const start = frames.length;
    const id = randomUUID();
    child.stdin.write(JSON.stringify({ type, id, ...data }) + '\n');
    const response = await waitFor(start, frame => frame.type === 'response' && frame.id === id);
    assert.equal(response.success, true, JSON.stringify(response));
    return { start, id, data: response.data };
  }

  await waitFor(0, frame => frame.type === 'ready', 45000);
  await command('negotiate_protocol', { protocolVersion: 2 });

  const { data: cmdList } = await command('get_available_commands');
  assert.ok(cmdList.commands.some(c => c.name === 'pomp-doctor' && c.source === 'extension'), 'pomp-doctor must be registered');

  // 1. Plain /pomp-doctor runs locally with zero model calls.
  {
    const { start } = await command('prompt', { message: '/pomp-doctor' });
    const notice = await waitFor(start, frame => frame.method === 'notify' && frame.message?.includes('[POMP Doctor]'));
    assert.match(notice.message, /src\/nonexistent\.cs/);
    assert.equal(received.length, 0, '/pomp-doctor checkup must not call the model');
  }

  // 2. Invalid subcommand warns locally with zero model calls.
  {
    const { start } = await command('prompt', { message: '/pomp-doctor bogus-flag' });
    const notice = await waitFor(start, frame => frame.method === 'notify' && frame.notifyType === 'warning');
    assert.match(notice.message, /prompt-audit/);
    assert.equal(received.length, 0, 'invalid /pomp-doctor option must not call the model');
  }

  // 3. Escaped target path warns locally with zero model calls.
  {
    const { start } = await command('prompt', { message: '/pomp-doctor prompt-audit ../outside.md' });
    const notice = await waitFor(start, frame => frame.method === 'notify' && frame.notifyType === 'warning');
    assert.match(notice.message, /\.\.\/outside\.md/);
    assert.equal(received.length, 0, 'outside path must not call the model');
  }

  // 4. /pomp-doctor prompt-audit invokes model with full read-only audit prompt and inventory.
  {
    const before = received.length;
    const { start } = await command('prompt', { message: '/pomp-doctor prompt-audit' });
    await waitFor(start, frame => frame.type === 'agent_end');
    assert.equal(received.length, before + 1);
    const userText = JSON.stringify(received.at(-1).messages);
    assert.match(userText, /<pomp_doctor_inventory>/);
    assert.match(userText, /AGENTS\.md/);
    assert.match(userText, /\.pomp\/skills\/deploy\/SKILL\.md/);
    assert.match(userText, /Do NOT edit, create, or delete any files/);
  }

  // 5. /pomp-doctor prompt-audit <subdir> scopes strictly to that path.
  {
    const before = received.length;
    const { start } = await command('prompt', { message: '/pomp-doctor prompt-audit .pomp/skills/deploy' });
    await waitFor(start, frame => frame.type === 'agent_end');
    assert.equal(received.length, before + 1);
    const lastUser = received.at(-1).messages.findLast(m => m.role === 'user');
    const text = typeof lastUser.content === 'string' ? lastUser.content : JSON.stringify(lastUser.content);
    assert.match(text, /Audit target filter: \.pomp\/skills\/deploy/);
    assert.match(text, /\.pomp\/skills\/deploy\/SKILL\.md/);
    assert.doesNotMatch(text, /- AGENTS\.md/);
  }
});
