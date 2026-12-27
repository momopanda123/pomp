// node --test tests/extension-external-omp.mjs — the extension without omp's internal modules (another official omp version moved them).
//
// Plain Node has no `@oh-my-pi/*` package here, so every internal import of the modules under test fails as it would there.
import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const extension = name => import(`../src/Pomp.OmpExtension/extensions/${name}.ts`);
const REQUEST = '0123456789abcdef0123456789abcdef';

async function temporary(t) {
  const dir = await mkdtemp(join(tmpdir(), 'pomp-external-omp-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  return dir;
}

function environment(t, values) {
  const previous = Object.fromEntries(Object.keys(values).map(key => [key, process.env[key]]));
  const apply = entries => { for (const [key, value] of Object.entries(entries)) if (value === undefined) delete process.env[key]; else process.env[key] = value; };
  apply(values);
  t.after(() => apply(previous));
}

/** Records what an extension registers. */
function recorder() {
  const handlers = {}, commands = {};
  return { handlers, commands, on(name, handler) { handlers[name] = handler; }, registerCommand(name, command) { commands[name] = command; } };
}

const HOST_CONTROLS = ['delegate_task', 'task_status', 'task_cancel', 'run_team', 'computer'];
const MODEL = { provider: 'google', id: 'gemini-2.5-flash' };

/**
 * An omp conversation with the named extensions loaded in order. As in omp, tools the host registers over RPC start active, every
 * `before_agent_start` handler is awaited in turn and unknown names are ignored when the active set changes.
 */
async function conversation(t, extensions, { host = HOST_CONTROLS, kind = 'main', cwd = process.cwd() } = {}) {
  environment(t, { POMP_HOST: '1' });
  const listeners = {}, handlers = {}, commands = {}, notes = [], sent = [];
  const tools = new Map(['read', 'edit', 'task', 'wait', ...host].map(name => [name, { name, description: name }]));
  let active = [...tools.keys()];
  const branch = [];
  const ctx = {
    agent: { kind }, model: MODEL, cwd, isIdle: () => true, hasPendingMessages: () => false,
    sessionManager: { getSessionId: () => 's1', getBranch: () => branch }, ui: { notify: (message, type) => notes.push({ message, type }) },
  };
  const pi = {
    appendEntry(customType, data) { branch.push({ type: 'custom', customType, data }); },
    setThinkingLevel(thinkingLevel) { branch.push({ type: 'thinking_level_change', thinkingLevel }); },
    events: {
      on(name, fn) { (listeners[name] ??= new Set()).add(fn); return () => listeners[name].delete(fn); },
      emit(name, data) { for (const fn of listeners[name] ?? []) fn(data); },
    },
    on(name, handler) { (handlers[name] ??= []).push(handler); },
    registerCommand(name, command) { commands[name] = command; },
    registerTool(tool) { tools.set(tool.name, tool); if (!tool.defaultInactive) active.push(tool.name); },
    getAllTools: () => [...tools.values()],
    getActiveTools: () => [...active],
    async setActiveTools(names) { await Promise.resolve(); active = [...new Set(names)].filter(name => tools.has(name)); },
    async sendUserMessage(text) { sent.push(text); },
  };
  for (const name of extensions) (await extension(name)).default(pi);
  const fire = async (name, event = {}) => {
    const results = [];
    for (const handler of handlers[name] ?? []) results.push(await handler(event, ctx));
    return results.filter(result => result !== undefined);
  };
  return {
    pi, ctx, notes, sent, tools, fire,
    active: () => [...active],
    command: (name, args) => commands[name].handler(args, ctx),
    mode: value => commands['pomp-mode'].handler(encode({ provider: MODEL.provider, model: MODEL.id, ...value }), ctx),
    async start(prompt = 'Do it.') {
      let systemPrompt = [];
      for (const handler of handlers.before_agent_start ?? []) systemPrompt = (await handler({ prompt, systemPrompt }, ctx))?.systemPrompt ?? systemPrompt;
      return systemPrompt.join('\n');
    },
  };
}
const encode = value => Buffer.from(JSON.stringify(value)).toString('base64');
const controls = session => session.active().filter(name => HOST_CONTROLS.includes(name));

test('/pomp-mode applies the host\'s mode and switches the clock tools with it', async t => {
  const s = await conversation(t, ['tools']);
  const modes = [];
  s.pi.events.on('pomp:mode', mode => modes.push(mode));
  const clocks = () => s.active().filter(name => name === 'current_time' || name === 'sleep');
  await s.start();
  assert.deepEqual(clocks(), []);
  const deadline = Date.now() + 60000;
  const persistent = { mode: 'persistent', clock: 'pomp', deadline, inherit: false };
  await s.mode({ ...persistent, ultraWorker: null, ultraWorkers: null });
  assert.deepEqual(modes, [{ provider: MODEL.provider, model: MODEL.id, ...persistent }], 'null fields are left out');
  assert.match(await s.start(), /Persistent \(POMP\)/);
  assert.deepEqual(clocks(), ['current_time', 'sleep']);

  // The host learns the resting phase from notices; a UI that refuses them does not break the sleep.
  s.notes.length = 0;
  const sleep = ms => s.tools.get('sleep').execute('c', { duration_ms: ms }, undefined, undefined, s.ctx);
  await sleep(1);
  assert.deepEqual(s.notes, [{ message: 'pomp-mode-resting:1', type: 'info' }, { message: 'pomp-mode-resting:0', type: 'info' }]);
  const notify = s.ctx.ui.notify;
  s.ctx.ui.notify = () => { throw new Error('closed'); };
  assert.match((await sleep(1)).content[0].text, /Sleep completed/);
  s.ctx.ui.notify = notify;

  // The command also reaches a sleeping run.
  s.notes.length = 0;
  const cancelled = assert.rejects(sleep(60000), /cancelled/);
  await s.mode({ mode: 'normal' });
  await cancelled;
  assert.equal(s.notes.at(-1).message, 'pomp-mode-resting:0');
  assert.doesNotMatch(await s.start(), /Persistent/);
  assert.deepEqual(clocks(), []);

  modes.length = 0;
  const workers = [{ worker: 'agent:developer', thinking: 'high' }, { worker: 'model:google/gemini-2.5-flash' }, {}];
  await s.mode({ mode: 'ultra', ultraWorker: 'agent:developer', ultraWorkers: workers });
  assert.deepEqual(modes, [{ mode: 'ultra', provider: MODEL.provider, model: MODEL.id, ultraWorker: 'agent:developer', ultraWorkers: workers }]);
});

test('/pomp-mode leaves the mode alone for malformed state and outside the main agent', async t => {
  const s = await conversation(t, ['tools']);
  const modes = [];
  s.pi.events.on('pomp:mode', mode => modes.push(mode));
  for (const change of [{ mode: 'turbo' }, { mode: undefined }, { mode: 'normal', provider: 7 }, { mode: 'normal', model: 'm'.repeat(513) }, { mode: 'normal', model: 'a\nb' },
    { mode: 'persistent', clock: 'wall' }, { mode: 'persistent', deadline: '5' }, { mode: 'persistent', deadline: -1 }, { mode: 'persistent', inherit: 1 },
    { mode: 'ultra', ultraWorker: 'w'.repeat(513) }, { mode: 'ultra', ultraWorkers: {} }, { mode: 'ultra', ultraWorkers: [null] },
    { mode: 'ultra', ultraWorkers: [{ thinking: 3 }] }, { mode: 'ultra', ultraWorkers: Array(17).fill({}) }]) {
    s.notes.length = 0;
    await s.mode(change);
    assert.deepEqual(s.notes.map(note => note.type), ['warning'], JSON.stringify(change).slice(0, 80));
  }
  for (const args of ['', '{"mode":"normal"}', encode([]), encode(null), Buffer.from('no json').toString('base64'), 'A'.repeat(33 * 1024)]) {
    s.notes.length = 0;
    await s.command('pomp-mode', args);
    assert.deepEqual(s.notes.map(note => note.type), ['warning'], args.slice(0, 40));
  }
  const sub = await conversation(t, ['tools'], { kind: 'sub' });
  sub.pi.events.on('pomp:mode', mode => modes.push(mode));
  await sub.mode({ mode: 'normal' });
  assert.deepEqual(modes, []);
});

test('host control tools never appear in, or enter, a tool selection', async t => {
  environment(t, { POMP_STATE_DIR: undefined, POMP_SOLUTION_ROOT: undefined });
  const s = await conversation(t, ['tools']);
  const last = () => JSON.parse(Buffer.from(s.notes.at(-1).message.slice('pomp-tools-result:'.length), 'base64').toString('utf8'));
  await s.fire('session_start');
  assert.deepEqual(controls(s), []);
  const ordinary = ['edit', 'read', 'task', 'wait'];
  // The host may register its tools again later; omp then activates them.
  await s.pi.setActiveTools([...s.active(), ...HOST_CONTROLS]);
  await s.command('pomp-tools', 'list');
  const listed = last();
  assert.equal(listed.error, undefined);
  for (const names of [listed.all.map(tool => tool.name), listed.active, listed.defaults, listed.startup]) assert.deepEqual(names, ordinary);
  for (const name of HOST_CONTROLS) {
    await s.command('pomp-tools', `set ${JSON.stringify(['read', name])}`);
    assert.match(last().error, /registered tool names/, name);
  }
  await s.command('pomp-tools', 'set ["read"]');
  assert.equal(last().error, undefined);
  assert.deepEqual(last().active, ['read']);
  await s.command('pomp-tools', 'reset');
  assert.deepEqual(last().active, ordinary);
  assert.deepEqual(controls(s), []);
});

test('Ultra runs through the host\'s worker tools, which are callable only in Ultra', async t => {
  const s = await conversation(t, ['tools', 'delegation']);
  const worker = ['delegate_task', 'task_status', 'task_cancel'];
  const active = () => s.active().filter(name => worker.includes(name));
  assert.match(await s.start(), /with the `task` tool/, 'the ordinary guidance outside Ultra');
  assert.deepEqual(active(), []);
  await s.mode({ mode: 'ultra', ultraWorker: 'agent:developer' });
  const prompt = await s.start();
  assert.deepEqual(active(), worker);
  for (const text of ['delegate_task({ tasks: [', 'task_status({ taskId })', 'task_cancel({ taskId })', 'not the `task` tool']) assert.ok(prompt.includes(text), text);
  assert.equal(prompt.split('## Splitting work across subagents (pomp)').length, 2, 'one delegation section');
  assert.doesNotMatch(prompt, /Applies when you split work yourself/);
  assert.equal((await s.fire('tool_call', { toolName: 'task', input: {} }))[0]?.block, true);
  assert.equal((await s.fire('before_subagent_spawn', { agent: 'maker', invocationKind: 'eval' }))[0]?.block, true);
  await s.mode({ mode: 'ultra', model: 'another-model' });
  await s.start();
  assert.deepEqual(active(), [], 'Ultra belongs to the model it was set for');
  await s.mode({ mode: 'ultra' });
  await s.start();
  assert.deepEqual(active(), worker);
  await s.mode({ mode: 'normal' });
  assert.doesNotMatch(await s.start(), /delegate_task/);
  assert.deepEqual(active(), []);

  const bare = await conversation(t, ['tools', 'delegation'], { host: [] });
  await bare.mode({ mode: 'ultra' });
  const ordinary = await bare.start();
  assert.match(ordinary, /with the `task` tool/);
  assert.doesNotMatch(ordinary, /Ultra:|delegate_task/);
});

test('Ultra leaves the host\'s workers off while the task tool is switched off', async t => {
  const s = await conversation(t, ['tools', 'delegation']);
  const worker = ['delegate_task', 'task_status', 'task_cancel'];
  await s.mode({ mode: 'ultra' });
  // The host registers its tools again later, so they can be active before the turn.
  await s.pi.setActiveTools(['read', 'edit', 'wait', ...worker]);
  assert.doesNotMatch(await s.start(), /delegate_task|Splitting work across subagents/);
  assert.deepEqual(controls(s), []);
  await s.pi.setActiveTools([...s.active(), 'task']);
  assert.match(await s.start(), /delegate_task\(\{ tasks: \[/);
  assert.deepEqual(controls(s), worker);
});

/** A workspace with teams of project roles and a private home folder. */
async function teamWorkspace(t) {
  const home = await temporary(t), cwd = await temporary(t);
  environment(t, { USERPROFILE: home, HOME: home, POMP_USER_HOME: home, APPDATA: home, POMP_STATE_DIR: undefined, POMP_SOLUTION_ROOT: undefined, POMP_LANGUAGE: 'en' });
  for (const folder of ['agents', 'teams']) await mkdir(join(cwd, '.pomp', folder), { recursive: true });
  for (const name of ['maker', 'checker']) await writeFile(join(cwd, '.pomp', 'agents', `${name}.md`), `---\nname: ${name}\ndescription: ${name} role\n---\nWork.\n`);
  const team = (id, more) => writeFile(join(cwd, '.pomp', 'teams', `${id}.json`), JSON.stringify({ id, title: `Team ${id}`, members: ['maker', 'checker'], ...more }));
  await team('design', { mode: 'lead' });
  await team('stages', { mode: 'pipeline', isolation: true });
  return { home, cwd };
}

test('a team turn is dispatched by run_team', async t => {
  const { cwd } = await teamWorkspace(t);
  const s = await conversation(t, ['tools', 'teams', 'delegation', 'computer-guard'], { cwd });
  await s.mode({ mode: 'ultra' });
  await s.start();
  assert.deepEqual(controls(s), ['delegate_task', 'task_status', 'task_cancel']);

  await s.command('pomp-team', 'design --continue maker=Old1,checker=Old2 check the parser');
  assert.deepEqual(s.notes, []);
  assert.equal(s.sent.length, 1);
  const [brief, message] = s.sent[0].split('<!-- /pomp-team -->');
  assert.ok(brief.includes('Call the `run_team` host tool now with {} to dispatch the selected team (Team design) on the user request'));
  assert.ok(brief.startsWith('<!-- pomp-team:design -->') && brief.includes('- maker (') && brief.includes('- checker ('));
  assert.doesNotMatch(brief, /agent:\/\//, 'run_team starts its own members');
  assert.equal(message, '\n\ncheck the parser', 'only the user\'s text follows the brief');
  await s.start(s.sent[0]);
  assert.deepEqual(controls(s), ['run_team'], 'the team replaces Ultra for its turn');
  const spawn = async agent => (await s.fire('before_subagent_spawn', { agent, invocationKind: 'task' }))[0];
  assert.match((await spawn('scout')).reason, /membersOnly/);
  assert.equal((await spawn('maker'))?.block, true, 'a native spawn would bypass the team assignment approval');

  await s.fire('agent_end', { willContinue: true });
  await s.start();
  assert.deepEqual(controls(s), ['run_team'], 'a continuation is still the team\'s turn');
  await s.fire('agent_end', { willContinue: false });
  await s.start();
  assert.deepEqual(controls(s), ['delegate_task', 'task_status', 'task_cancel']);
  assert.equal((await spawn('scout'))?.block, true, 'Ultra resumes outside the team turn');
  await s.mode({ mode: 'normal' });
  await s.start();
  assert.equal(await spawn('scout'), undefined);

  for (const event of ['session_start', 'session_switch']) {
    await s.command('pomp-team', 'design --new again');
    await s.fire(event);
    await s.start();
    assert.ok(!controls(s).includes('run_team'), event);
  }
});

test('an Antigravity role runs only as a member of a host team', async t => {
  const { cwd } = await teamWorkspace(t);
  const role = model => writeFile(join(cwd, '.pomp', 'agents', 'maker.md'), `---\nname: maker\ndescription: maker role\nmodel: ${model}\n---\nWork.\n`);
  await role('antigravity-acp/flash');
  for (const kind of ['main', 'sub']) {
    const s = await conversation(t, ['role-guard'], { cwd, kind });
    const spawn = async (agent, ...patterns) => (await s.fire('before_subagent_spawn', { agent, patterns, invocationKind: 'task' }))[0];
    assert.match((await spawn('maker', 'antigravity-acp/flash'))?.reason ?? '', /uses an Antigravity model/, kind);
    assert.equal((await spawn('checker', 'antigravity-acp/flash'))?.block, true, `${kind}: a model override`);
    assert.equal(await spawn('checker', 'google/gemini-2.5-flash'), undefined, kind);
  }
  const s = await conversation(t, ['teams'], { cwd });
  await s.command('pomp-team', 'design --new go');
  assert.deepEqual(s.notes, []);
  assert.match(s.sent[0], /Call the `run_team` host tool/);
  await s.fire('agent_end', {});
  await role('antigravity-cli/flash');
  await s.command('pomp-team', 'design --new go');
  assert.match(s.notes.at(-1).message, /Select a single Antigravity ACP model for 'maker'/);
  assert.equal(s.sent.length, 1);
});

test('with Q&A on, host workers wait for an edit plan except in a read-only team turn', async t => {
  const { cwd } = await teamWorkspace(t);
  const file = join(cwd, 'questions');
  await writeFile(file, 'true');
  environment(t, { POMP_QUESTIONS_FILE: file, POMP_NATIVE_WORKER: undefined });
  const s = await conversation(t, ['questions', 'permissions', 'tools', 'teams', 'delegation'], { cwd });
  t.after(() => s.fire('session_shutdown'));
  s.ctx.hasUI = true;
  s.ctx.ui.select = async (_title, options) => options[0];
  const call = async toolName => (await s.fire('tool_call', { toolName, toolCallId: 'c', input: {} }))[0];
  const request = async prompt => {
    await s.start(prompt);
    await s.fire('message_start', { message: { role: 'user' } });
    await s.fire('turn_start');
  };
  const workers = ['delegate_task', 'run_team'];
  const gated = async why => { for (const name of workers) assert.match((await call(name))?.reason ?? '', /call choose_edit_plan alone/, `${name}: ${why}`); };
  const open = async why => { for (const name of workers) assert.equal(await call(name), undefined, `${name}: ${why}`); };

  // Without any edit tool the first Ultra turn must still be able to show the card.
  await s.pi.setActiveTools(['read', 'task', 'wait']);
  await s.mode({ mode: 'ultra' });
  await request();
  assert.ok(s.active().includes('delegate_task') && s.active().includes('choose_edit_plan'));
  await gated('no plan yet');
  const card = await s.tools.get('choose_edit_plan').execute('p', { plans: ['Split the parser'] }, undefined, undefined, s.ctx);
  assert.match(card.content[0].text, /User-selected edit plan: Split the parser/);
  await gated('the batch that asked');
  await s.fire('turn_start');
  await open('a selected plan');
  const plans = () => s.notes.filter(n => n.message.startsWith('pomp-worker-plan:'))
    .map(n => JSON.parse(Buffer.from(n.message.slice('pomp-worker-plan:'.length), 'base64').toString()));
  assert.deepEqual(plans(), workers.map(() => ({ sessionId: 's1', toolCallId: 'c', plan: 'Split the parser' })));
  await s.fire('agent_end', {});
  await request();
  await gated('a new request');
  s.ctx.ui.select = async (_title, options) => options.at(-2);
  s.ctx.ui.input = async () => 'Only parser.cs, not decoder.cs';
  await s.tools.get('choose_edit_plan').execute('p2', { plans: ['Edit both'] }, undefined, undefined, s.ctx);
  await s.fire('turn_start');
  await open('a typed plan');
  assert.equal(plans().at(-1).plan, 'Only parser.cs, not decoder.cs');
  await writeFile(file, 'false');
  await open('Q&A off');
  await writeFile(file, 'true');
  await gated('Q&A on again');
  await s.fire('agent_end', {});

  // The host reads from the result whether the user themself chose no changes.
  const choose = async (options, signal) => {
    await request();
    s.ctx.ui.select = async (_title, rows) => options(rows);
    const { details } = await s.tools.get('choose_edit_plan').execute('p3', { plans: ['Edit it'] }, signal, undefined, s.ctx);
    await s.fire('agent_end', {});
    return details;
  };
  assert.deepEqual(await choose(rows => rows.at(-1)), { declined: true });
  assert.deepEqual(await choose(rows => rows[0]), {});
  const stop = new AbortController();
  assert.deepEqual(await choose(() => { stop.abort(); }, stop.signal), {}, 'a stopped turn');

  // Without an edit tool the card comes and goes with the host's worker tools and the Q&A switch.
  const cardActive = () => s.active().includes('choose_edit_plan');
  await s.start();
  assert.ok(cardActive());
  await writeFile(file, 'false');
  await s.start();
  assert.ok(s.active().includes('delegate_task') && !cardActive(), 'Q&A off');
  await writeFile(file, 'true');
  await s.start();
  assert.ok(cardActive());
  await s.mode({ mode: 'normal' });
  await s.start();
  assert.ok(!s.active().includes('delegate_task') && !cardActive(), 'Ultra off');

  await s.command('pomp-team', 'design --new check the parser\n\n<pomp_read_only>Read only. Do not edit files or execute commands.</pomp_read_only>');
  await request(s.sent.at(-1));
  assert.ok(s.active().includes('run_team') && !cardActive());
  assert.equal(await call('run_team'), undefined, 'the read-only team starts without a plan');
  for (const name of workers) assert.match((await call(name)).reason, /^Read-only request/, `${name}: permissions.ts still limits the turn`);
  await s.fire('agent_end', {});
  await request();
  await gated('the turn after a read-only one');
});

test('requireReviewedEdits admits only a read-only team', async t => {
  const { cwd } = await teamWorkspace(t);
  environment(t, { POMP_NATIVE_WORKER: undefined, POMP_DATA_DIR: undefined });
  await writeFile(join(cwd, '.pomp', 'permissions.json'), JSON.stringify({ version: 1, default: 'deny', requireReviewedEdits: true, rules: [{ tool: '*', effect: 'allow' }] }));
  const s = await conversation(t, ['permissions', 'teams'], { cwd });
  t.after(() => s.fire('session_shutdown'));
  const run = async message => {
    await s.command('pomp-team', `design --new ${message}`);
    await s.start(s.sent.at(-1));
    const result = (await s.fire('tool_call', { toolName: 'run_team', toolCallId: 'c', input: {} }))[0];
    await s.fire('agent_end', {});
    return result;
  };
  assert.equal(await run('look\n\n<pomp_read_only>Read only. Do not edit files or execute commands.</pomp_read_only>'), undefined);
  assert.match((await run('fix it')).reason, /requireReviewedEdits/);
});

test('an isolated pipeline starts through run_team', async t => {
  const { cwd } = await teamWorkspace(t);
  const s = await conversation(t, ['teams'], { cwd });
  for (const args of ['--new verify stages', '--continue maker=Old1 verify stages', 'verify stages']) {
    s.sent.length = s.notes.length = 0;
    await s.command('pomp-team-pipeline', `stages ${args}`);
    assert.deepEqual(s.notes, [], args);
    assert.equal(s.sent.length, 1, args);
    assert.ok(s.sent[0].includes('Call the `run_team` host tool now with {}'));
    assert.ok(s.sent[0].endsWith('<!-- /pomp-team -->\n\nverify stages'), args);
    await s.start(s.sent[0]);
    assert.ok(s.active().includes('run_team'));
    assert.equal((await s.fire('tool_call', { toolName: 'task', toolCallId: 'c', input: { agent: 'maker', task: 'x' } }))[0].block, true);
    await s.fire('agent_end', {});
  }
  s.sent.length = s.notes.length = 0;
  await s.command('pomp-team', 'stages --new verify stages');
  await s.command('pomp-team-pipeline', 'design --new verify stages');
  assert.deepEqual(s.notes.map(note => note.type), ['warning', 'warning'], 'the wrong dispatch mode is refused');
  assert.deepEqual(s.sent, []);
});

test('a host without run_team refuses the team turn', async t => {
  const { cwd } = await teamWorkspace(t);
  const none = await conversation(t, ['teams'], { cwd, host: [] });
  for (const [command, team] of [['pomp-team', 'design'], ['pomp-team-pipeline', 'stages']]) {
    none.notes.length = 0;
    await none.command(command, `${team} --new go`);
    assert.match(none.notes.at(-1).message, /Team dispatch unavailable/, command);
  }
  assert.deepEqual(none.sent, []);
  assert.equal((await none.fire('before_subagent_spawn', { agent: 'scout', invocationKind: 'task' })).length, 0, 'a refused team leaves no restriction');
});

test('a built-in role the user turned off cannot be spawned', async t => {
  const { home, cwd } = await teamWorkspace(t);
  const off = join(home, '.omp', 'agent', 'agents', '.disabled');
  await mkdir(off, { recursive: true });
  for (const name of ['scout', 'developer', 'maker']) await writeFile(join(off, `${name}.off`), '');
  await writeFile(join(cwd, '.pomp', 'agents', 'developer.md'), '---\nname: developer\n---\nProject role.');
  for (const kind of ['main', 'sub']) {
    const s = await conversation(t, ['role-guard'], { cwd, kind });
    const spawn = async agent => (await s.fire('before_subagent_spawn', { agent, invocationKind: 'task' }))[0];
    assert.match((await spawn('scout'))?.reason ?? '', /turned off/, kind);
    for (const agent of ['developer', 'reviewer', 'maker', 'unknown']) assert.equal(await spawn(agent), undefined, `${kind}: ${agent}`);
  }
});

test('a read-only team member can message its team and nothing more', async t => {
  const cwd = await temporary(t);
  environment(t, { POMP_SOLUTION_ROOT: cwd, POMP_NATIVE_POLICY_ROOT: cwd, POMP_NATIVE_WORKER: '1', POMP_DATA_DIR: undefined, POMP_HOST_TOOLS: 'team_message' });
  const s = await conversation(t, ['permissions'], { cwd, host: ['team_message'] });
  t.after(() => s.fire('session_shutdown'));
  await s.start('Check it.\n\n<pomp_read_only>Read only. Do not edit files or execute commands.</pomp_read_only>');
  const allowed = async () => {
    const names = [];
    for (const toolName of ['team_message', 'read', 'edit', 'bash', 'task', 'delegate_task', 'run_team', 'mcp__x'])
      if (!(await s.fire('tool_call', { toolName, toolCallId: 'c', input: {} }))[0]?.block) names.push(toolName);
    return names;
  };
  assert.deepEqual(await allowed(), ['team_message', 'read']);
  process.env.POMP_HOST_TOOLS = '';
  assert.deepEqual(await allowed(), ['read'], 'only the host\'s own tool of that name');
});

test('a worker may apply or discard a staged edit only when its role has ast_edit', async t => {
  environment(t, { POMP_NATIVE_WORKER: '1' });
  for (const [tools, expected] of [[['read', 'ast_edit'], ['read', 'ast_edit', 'resolve', 'reject']], [['read', 'resolve', 'reject'], ['read']]]) {
    const s = await conversation(t, ['native-worker'], { host: ['ast_edit', 'resolve', 'reject'] });
    await s.command('pomp-native-worker', encode({ id: REQUEST, tools }));
    const allowed = [];
    for (const toolName of ['read', 'edit', 'task', 'ast_edit', 'resolve', 'reject'])
      if (!(await s.fire('tool_call', { toolName, input: {} }))[0]?.block) allowed.push(toolName);
    assert.deepEqual(allowed, expected);
  }
});

test('a worker cannot call an MCP server the conversation switched off', async t => {
  environment(t, { POMP_NATIVE_WORKER: '1' });
  const s = await conversation(t, ['native-worker'], { host: ['mcp__docs_search', 'mcp__docs_internal_search', 'mcp__my_wiki_read'] });
  const tool = (name, mcpServerName) => s.tools.set(name, { name, description: name, mcpServerName });
  tool('mcp__docs_search', 'Docs');
  tool('mcp__docs_internal_search', 'docs-internal');
  await s.command('pomp-native-worker', encode({ id: REQUEST, offServers: ['docs', 'My Wiki!'] }));
  assert.equal(s.notes.length, 1, 'admitted');
  const blocked = async toolName => (await s.fire('tool_call', { toolName, input: {} }))[0]?.block === true;
  assert.equal(await blocked('mcp__docs_search'), true);
  assert.equal(await blocked('mcp__docs_internal_search'), false, 'another server whose name starts alike');
  assert.equal(await blocked('read'), false);
  assert.equal(await blocked('mcp__my_wiki_read'), true, 'without its server the tool name decides');
  tool('mcp__docs_late', 'docs');
  assert.equal(await blocked('mcp__docs_late'), true, 'a server that connects after the start');

  const malformed = await conversation(t, ['native-worker']);
  await malformed.command('pomp-native-worker', encode({ id: REQUEST, offServers: 'docs' }));
  assert.deepEqual(malformed.notes, []);
});

test('a late MCP connection gives a worker only the tools its role named on enabled servers', async t => {
  environment(t, { POMP_NATIVE_WORKER: '1' });
  const s = await conversation(t, ['native-worker']);
  await s.command('pomp-native-worker', encode({ id: REQUEST, tools: ['read', 'mcp__wiki_search', 'mcp__docs_search'], offServers: ['docs'] }));
  for (const [name, server] of [['mcp__wiki_search', 'wiki'], ['mcp__wiki_edit', 'wiki'], ['mcp__docs_search', 'docs']])
    s.tools.set(name, { name, mcpServerName: server });
  const blocked = async toolName => (await s.fire('tool_call', { toolName, input: {} }))[0]?.block === true;
  assert.equal(await blocked('mcp__wiki_search'), false);
  assert.equal(await blocked('mcp__wiki_edit'), true);
  assert.equal(await blocked('mcp__docs_search'), true);
});

test('a project policy lets a team member message its team unless a rule denies it', async t => {
  const cwd = await temporary(t);
  environment(t, { POMP_SOLUTION_ROOT: cwd, POMP_NATIVE_POLICY_ROOT: cwd, POMP_NATIVE_WORKER: '1', POMP_DATA_DIR: undefined, POMP_HOST_TOOLS: 'team_message' });
  await mkdir(join(cwd, '.pomp'));
  const s = await conversation(t, ['permissions'], { cwd, host: ['team_message'] });
  const allowed = async (policy, toolName = 'team_message') => {
    await writeFile(join(cwd, '.pomp', 'permissions.json'), typeof policy === 'string' ? policy : JSON.stringify({ version: 1, default: 'deny', rules: [], ...policy }));
    return !(await s.fire('tool_call', { toolName, toolCallId: 'c', input: { to: 'maker', message: 'hello' } }))[0]?.block;
  };
  const read = { tool: 'read', effect: 'allow' };
  assert.equal(await allowed({ rules: [read] }), true);
  assert.equal(await allowed({ rules: [read] }, 'edit'), false, 'every other tool still needs a rule');
  assert.equal(await allowed({ rules: [read], requireReviewedEdits: true }), true);
  for (const tool of ['team_message', '*']) assert.equal(await allowed({ rules: [read, { tool, effect: 'deny' }, { tool: 'team_message', effect: 'allow' }] }), false, tool);
  assert.equal(await allowed({ requireSandbox: true }), false);
  assert.equal(await allowed('{'), false, 'an unreadable policy');
  process.env.POMP_HOST_TOOLS = '';
  assert.equal(await allowed({ rules: [read] }), false, 'only the host\'s own tool of that name');
});

test('a project policy that denies task denies the host\'s workers', async t => {
  const cwd = await temporary(t);
  environment(t, { POMP_SOLUTION_ROOT: undefined, POMP_NATIVE_WORKER: undefined, POMP_DATA_DIR: undefined });
  await mkdir(join(cwd, '.pomp'));
  const s = await conversation(t, ['permissions'], { cwd });
  const blocked = async (...rules) => {
    await writeFile(join(cwd, '.pomp', 'permissions.json'), JSON.stringify({ version: 1, default: 'deny', rules }));
    const names = [];
    for (const toolName of ['read', 'task', 'delegate_task', 'run_team', 'task_status'])
      if ((await s.fire('tool_call', { toolName, toolCallId: 'c', input: {} }))[0]?.block) names.push(toolName);
    return names;
  };
  const all = { tool: '*', effect: 'allow' };
  assert.deepEqual(await blocked(all), []);
  assert.deepEqual(await blocked({ tool: 'task', effect: 'deny' }, all), ['task', 'delegate_task', 'run_team']);
  assert.deepEqual(await blocked({ tool: 'task', effect: 'deny', commands: ['build'] }, all), [], 'the rule\'s constraints still apply');
  assert.deepEqual(await blocked({ tool: 'task', effect: 'allow' }), ['read', 'delegate_task', 'run_team', 'task_status'], 'allowing task grants nothing else');
});

test('the host\'s computer tool is callable only while this conversation may control the screen', async t => {
  const state = await temporary(t);
  environment(t, { POMP_STATE_DIR: state, POMP_BROWSER: '0' });
  const authorize = (desktop, sessionId = 's1') => writeFile(join(state, 'computer-state.json'), JSON.stringify({ sessionId, desktop, browser: false }));
  const s = await conversation(t, ['computer-guard']);
  const call = async session => (await session.fire('tool_call', { toolName: 'computer', input: { action: 'screenshot' } }))[0];
  const off = async (session, why) => {
    const prompt = await session.start();
    assert.ok(!session.active().includes('computer'), why);
    assert.match(prompt, /DISABLED for this agent/, why);
    assert.doesNotMatch(prompt, /prelude/, why);
    assert.equal((await call(session))?.block, true, why);
  };
  await off(s, 'no authorization file');
  await authorize(true);
  const prompt = await s.start();
  assert.ok(s.active().includes('computer'));
  assert.match(prompt, /use ONLY the `computer` tool, not the `computer` prelude/);
  assert.doesNotMatch(prompt, /help:\/\/eval\/computer/);
  assert.equal(await call(s), undefined);
  await off(await conversation(t, ['computer-guard'], { kind: 'sub' }), 'subagent');
  await authorize(true, 's2');
  await off(s, 'another conversation');
  await authorize(false);
  await off(s, 'switched off');

  await authorize(true);
  const bare = await conversation(t, ['computer-guard'], { host: [] });
  const hostless = await bare.start();
  assert.match(hostless, /use ONLY the `computer` tool/);
  assert.doesNotMatch(hostless, /help:\/\/eval\/computer/);
  assert.ok(!bare.active().includes('computer'));
});

test('/pomp-computer-sync applies the screen control switch during a reply', async t => {
  const state = await temporary(t);
  environment(t, { POMP_STATE_DIR: state, POMP_BROWSER: '0' });
  const authorize = (desktop, sessionId = 's1') => writeFile(join(state, 'computer-state.json'), JSON.stringify({ sessionId, desktop, browser: false }));
  const s = await conversation(t, ['computer-guard']);
  const synced = async session => { await session.command('pomp-computer-sync', ''); return session.active().includes('computer'); };
  await authorize(false);
  await s.start();
  s.ctx.isIdle = () => false;
  const others = s.active();
  assert.ok(!others.includes('computer'));
  await authorize(true);
  assert.equal(await synced(s), true);
  await authorize(false);
  assert.equal(await synced(s), false);
  assert.deepEqual(s.active(), others, 'the other tools are untouched');
  await authorize(true, 's2');
  assert.equal(await synced(s), false, 'another conversation');
  await authorize(true);
  assert.equal(await synced(s), true);
  await rm(join(state, 'computer-state.json'));
  assert.equal(await synced(s), false, 'no authorization file');
  await authorize(true);
  assert.equal(await synced(await conversation(t, ['computer-guard'], { kind: 'sub' })), false, 'subagent');
  assert.equal(await synced(await conversation(t, ['computer-guard'], { host: [] })), false, 'a host without the tool');
});

test('the internal omp modules are absent in this environment', async () => {
  for (const specifier of ['@oh-my-pi/pi-coding-agent/tools/settings', '@oh-my-pi/pi-catalog/models', '@oh-my-pi/pi-catalog/compat/providers'])
    await assert.rejects(import(specifier), { code: 'ERR_MODULE_NOT_FOUND' });
});

test('computer-guard keeps eval usable and still authorizes direct computer and browser calls without engine settings', async t => {
  const state = await temporary(t);
  environment(t, { POMP_HOST: '1', POMP_STATE_DIR: state, POMP_BROWSER: '0' });
  const guard = await extension('computer-guard');
  assert.equal(await guard.loadEngineSettings(), null);
  const pi = recorder(); guard.default(pi);
  const call = (toolName, kind = 'main', id = 's1') => pi.handlers.tool_call({ toolName }, { agent: { kind }, sessionManager: { getSessionId: () => id } });
  const authorize = (desktop, browser) => writeFile(join(state, 'computer-state.json'), JSON.stringify({ sessionId: 's1', desktop, browser }));

  // No host authorization at all: only ordinary main-agent eval passes.
  assert.equal(await call('eval'), undefined);
  assert.equal(await call('read'), undefined);
  for (const tool of ['computer', 'browser']) assert.equal((await call(tool)).block, true, tool);
  assert.equal((await call('eval', 'sub')).block, true, 'an unreadable authorization file blocks subagent eval');

  await authorize(false, false);
  assert.equal(await call('eval', 'sub'), undefined);
  for (const tool of ['computer', 'browser']) assert.equal((await call(tool)).block, true, tool);

  await authorize(true, false);
  assert.equal(await call('computer'), undefined);
  assert.equal((await call('browser')).block, true);
  assert.equal((await call('computer', 'sub')).block, true);
  assert.equal((await call('computer', 'main', 's2')).block, true, 'another conversation is not authorized');

  // The browser prelude is on for this launch: eval needs the browser authorization.
  process.env.POMP_BROWSER = '1';
  assert.equal((await call('eval')).block, true);
  await authorize(false, true);
  assert.equal(await call('eval'), undefined);
  assert.equal((await call('eval', 'sub')).block, true);
});

test('computer-guard reads live engine settings when omp has them', async t => {
  const state = await temporary(t);
  environment(t, { POMP_HOST: '1', POMP_STATE_DIR: state, POMP_BROWSER: '0' });
  const guard = await extension('computer-guard');
  await writeFile(join(state, 'computer-state.json'), JSON.stringify({ sessionId: 's1', desktop: true, browser: false }));
  let desktop = true, browser = true, approvals = {};
  const pi = recorder(); guard.default(pi, async () => ({ desktop: () => desktop, browser: () => browser, approvals: () => approvals }));
  const evaluate = () => pi.handlers.tool_call({ toolName: 'eval' }, { agent: { kind: 'main' }, sessionManager: { getSessionId: () => 's1' } });
  assert.equal((await evaluate()).block, true, 'the browser is on in the engine but not authorized');
  browser = false;
  assert.equal(await evaluate(), undefined);
  approvals = { computer: 'allow' };
  assert.match((await evaluate()).reason, /tools\.approval\.computer/);
  desktop = () => { throw new Error('changed'); };
  const broken = recorder(); guard.default(broken, async () => ({ desktop, browser: () => false, approvals: () => ({}) }));
  assert.equal((await broken.handlers.tool_call({ toolName: 'eval' }, { agent: { kind: 'main' }, sessionManager: { getSessionId: () => 's1' } })).block, true, 'settings that stop answering fail closed');
});

test('local-models lists a server without omp\'s catalog', async () => {
  const local = await extension('local-models');
  const body = { data: [
    { id: 'openai/first', owned_by: 'openai' },
    { id: 'openai/second', owned_by: 'openai', reasoning_efforts: ['low', 'high'] },
  ] };
  const fetched = async () => ({ ok: true, status: 200, text: async () => JSON.stringify(body) });
  const server = { id: 'local-a', name: 'A', address: 'http://127.0.0.1:1/v1' };
  const found = await local.readModelsDetailed(server, fetched);
  assert.equal(found.ok, true);
  assert.deepEqual(found.models.map(model => model.id), ['openai/first', 'openai/second']);
  assert.equal(found.models[0].reasoning, false, 'an unknown catalog row advertises no reasoning');
  assert.deepEqual(found.models[1].thinking.efforts, ['low', 'high'], 'what the server says itself is kept');
  const injected = await local.readModelsDetailed(server, fetched, () => ({ reasoning: true, thinking: { efforts: ['medium'] } }));
  assert.deepEqual(injected.models[0].thinking.efforts, ['medium'], 'a given catalog is still used');
});

async function providerMeta(t, load) {
  environment(t, { POMP_HOST: '1' });
  const meta = await extension('provider-meta');
  const pi = recorder(); meta.default(pi, load);
  const notes = [];
  return async (args = REQUEST, kind = 'main') => {
    notes.length = 0;
    await pi.commands['pomp-provider-meta'].handler(args, { agent: { kind }, ui: { notify: (message, type) => notes.push({ message, type }) } });
    if (notes.length === 0) return undefined;
    assert.equal(notes.length, 1); assert.equal(notes[0].type, 'info');
    assert.ok(notes[0].message.startsWith('pomp-provider-meta:'));
    return JSON.parse(Buffer.from(notes[0].message.slice('pomp-provider-meta:'.length), 'base64').toString('utf8'));
  };
}

test('provider-meta answers unavailable when the catalog is absent, fails or changed shape', async t => {
  const unavailable = { requestId: REQUEST, unavailable: true };
  const absent = await providerMeta(t);
  assert.deepEqual(await absent(), unavailable);
  assert.equal(await absent('not-a-request'), undefined);
  assert.equal(await absent(REQUEST.toUpperCase()), undefined);
  assert.equal(await absent(REQUEST, 'sub'), undefined, 'only the main agent answers');
  const oauthOnly = { auth: { providers: [{ id: 'a', name: 'A', login: { kind: 'oauth-code' } }] }, providers: {}, endpointTypes: {} };
  for (const rules of [undefined, null, {}, { auth: { providers: {} }, providers: {}, endpointTypes: {} }, { auth: { providers: [null] }, providers: {}, endpointTypes: {} }, oauthOnly])
    assert.deepEqual(await (await providerMeta(t, async () => rules))(), unavailable, JSON.stringify(rules));
  assert.deepEqual(await (await providerMeta(t, async () => { throw new Error('moved'); }))(), unavailable);
});

test('provider-meta extracts the rows the host can use', async t => {
  const key = { kind: 'api-key' };
  const rules = {
    auth: { providers: [
      { id: 'zeta', name: 'Zeta', login: key, env: { vars: ['ZETA_AUTH_KEY'] } },
      { id: 'alpha', name: 'Alpha', login: key, env: { vars: ['ALPHA_AUTH_KEY'] } },
      { id: 'plan', name: 'Plan', login: { kind: 'oauth-code' }, storeAs: 'alpha' },
      { id: 'ollama', name: 'Ollama', login: key },
      { id: 'no-variable', name: 'No variable', login: key },
      { id: 'hooked', name: 'Hooked', login: key, env: { hook: 'x' } },
      { id: 'reserved', name: 'Reserved', login: key, env: { vars: ['POMP_SECRET'] } },
      { id: 'lines', name: 'Two\nlines', login: key, env: { vars: ['LINES_KEY'] } },
      { id: 'Bad Id', name: 'Bad', login: key, env: { vars: ['BAD_KEY'] } },
      { id: 'bad-target', name: 'Bad target', storeAs: '../x' },
    ] },
    providers: { alpha: { id: 'alpha', envVars: ['ALPHA_KEY', 'OTHER'] }, ollama: { id: 'ollama', envVars: ['OLLAMA_KEY'] } },
    endpointTypes: { ollama: {} },
  };
  const expected = {
    requestId: REQUEST,
    storedUnder: [['plan', 'alpha']],
    apiKeys: [['alpha', 'Alpha', 'ALPHA_KEY'], ['zeta', 'Zeta', 'ZETA_AUTH_KEY']],
    selfHosted: [['ollama', 'Ollama']],
    keyVariables: [['alpha', 'ALPHA_KEY'], ['lines', 'LINES_KEY'], ['ollama', 'OLLAMA_KEY'], ['zeta', 'ZETA_AUTH_KEY']],
  };
  assert.deepEqual(await (await providerMeta(t, async () => rules))(), expected);
  assert.deepEqual(await (await providerMeta(t, async () => ({ ...rules, providers: Object.values(rules.providers) })))(), expected, 'a provider list works like a map');
});

test('resolveRole loads POMP\'s own roles and hides disabled built-ins unless a role file overrides them', async t => {
  const home = await temporary(t), project = await temporary(t), other = await temporary(t);
  environment(t, { USERPROFILE: other, HOME: other, POMP_USER_HOME: home });
  const { resolveRole } = await import('../src/Pomp.OmpExtension/lib/agent-roles.ts');
  const developer = resolveRole('developer', project);
  assert.match(developer.instructions, /^Implement the assigned change/);
  assert.equal(developer.thinkingLevel, 'high');
  assert.equal(resolveRole('pomp', undefined).instructions, '', 'pomp built-in omits delegated worker boilerplate in chat partner context');
  assert.equal(resolveRole('scout', project).instructions, '', 'omp\'s own roles keep the engine prompt');

  const agents = join(home, '.omp', 'agent', 'agents');
  await mkdir(join(agents, '.disabled'), { recursive: true });
  for (const name of ['pomp', 'developer', 'scout']) {
    await writeFile(join(agents, '.disabled', `${name}.off`), '');
    assert.equal(resolveRole(name, project), null, name);
  }
  await mkdir(join(project, '.pomp', 'agents'), { recursive: true });
  await writeFile(join(project, '.pomp', 'agents', 'developer.md'), '---\nname: developer\n---\nProject role.');
  assert.equal(resolveRole('developer', project).instructions, 'Project role.');
  await writeFile(join(agents, 'pomp.md'), '---\nname: pomp\n---\nUser role.');
  assert.equal(resolveRole('pomp', project).instructions, 'User role.');
});
