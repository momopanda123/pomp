// The only model used by NativePipelineIntegration. No access to RPC or the worktree.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { once } from 'node:events';
import { existsSync, readFileSync, readdirSync } from 'node:fs';

const members = process.argv.slice(2);
const stages = [...members, ...members.slice(0, 2)];
let stage = 0, step = 'read', serial = 0;
function reject(res, message) {
  res.writeHead(400, { 'content-type': 'application/json' });
  res.end(JSON.stringify({ error: { type: 'invalid_request_error', message } }));
}
const server = createServer(async (req, res) => {
  try {
    if (req.url === '/v1/models') {
      res.writeHead(200, { 'content-type': 'application/json' });
      return res.end(JSON.stringify({ data: [{ id: 'local-test', context_length: 128000, max_output_tokens: 4096 }] }));
    }
    if (req.method !== 'POST' || req.url !== '/v1/chat/completions') return res.writeHead(404).end();
    let raw = ''; for await (const chunk of req) raw += chunk;
    const { messages, tools } = JSON.parse(raw);
    const promptText = JSON.stringify(messages.filter(m => ['system', 'developer', 'user'].includes(m.role)));
    const role = members.find(name => promptText.includes('PIPELINE_ROLE_' + name));
    const send = (answer, reason) => {
      const chunk = (delta, finish_reason) => `data: ${JSON.stringify({ id: 'pipeline', object: 'chat.completion.chunk',
        model: 'local-test', choices: [{ index: 0, delta, finish_reason }] })}\n\n`;
      res.writeHead(200, { 'content-type': 'text/event-stream' });
      res.end(chunk({ role: 'assistant', ...answer }, null) + chunk({}, reason) + 'data: [DONE]\n\n');
    };
    const call = (name, args) => send({ tool_calls: [{ index: 0, id: 'c' + ++serial, type: 'function',
      function: { name, arguments: JSON.stringify(args) } }] }, 'tool_calls');
    if (!role && !tools?.length) return send({ content: 'Pipeline' }, 'stop'); // title generation
    if (!role && tools?.some(t => t.function?.name === 'run_team')) {
      // With Q&A on, the extension starts workers only after the user selected a plan.
      const called = messages.slice(messages.findLastIndex(m => m.role === 'user') + 1).flatMap(m => m.tool_calls ?? []).map(c => c.function.name);
      if (called.includes('run_team')) return send({ content: 'Pipeline run finished.' }, 'stop');
      if (called.includes('choose_edit_plan') || !tools.some(t => t.function?.name === 'choose_edit_plan')) return call('run_team', {});
      return call('choose_edit_plan', { plans: ['Write one contribution per member in the isolated copy'] });
    }
    assert.ok(role, 'Unexpected model call outside a team member');
    assert.ok(promptText.includes('User-approved scope (do not exceed):') && promptText.includes('Write one contribution per member in the isolated copy'),
      'The host lost the approved plan at worker launch');
    assert.equal(role, stages[stage], `Out-of-order member at stage ${stage + 1}`);
    const index = members.indexOf(role), run = stage < members.length ? 1 : 2;
    assert.equal(readFileSync('seed.txt', 'utf8'), 'disk-only-seed');
    for (const name of members) assert.ok(!existsSync(name + '.txt'), `Original changed during ${role}`);
    const patches = '.pomp/local/isolation';
    assert.equal(existsSync(patches) ? readdirSync(patches).filter(f => f.endsWith('.patch')).length : 0,
      run - 1, 'A partial patch was published during a stage');
    if (step === 'read') {
      step = 'write';
      return call('read', { path: (index ? members[index - 1] : 'seed') + '.txt' });
    }
    const result = JSON.stringify(messages.findLast(m => m.role === 'tool')?.content ?? '');
    if (step === 'write') {
      // Only tool results count, never handoff prose, role text or a prior assistant's arguments.
      const previous = index ? `${members[index - 1]}-contribution-${run}` : 'disk-only-seed';
      assert.ok(result.includes(previous), `${role} did not read ${previous} from disk: ${result}`);
      if (run === 2 && index === 1) step = 'failed';
      else if (index === 0 && tools.some(t => t.function?.name === 'choose_edit_plan')) {
        step = 'plan';
        return call('choose_edit_plan', { plans: ['Write one contribution per member in the isolated copy'] });
      }
    }
    if (step === 'failed') return reject(res, 'Deliberate second member failure');
    if (step === 'plan') assert.match(result, /User-selected edit plan:/);
    if (step !== 'report') {
      step = 'report';
      return call('write', { path: role + '.txt', content: `${role}-contribution-${run}` });
    }
    assert.ok(existsSync('.pomp/local/wt') && readdirSync('.pomp/local/wt', { recursive: true })
      .some(file => file.endsWith(role + '.txt')), `${role} did not write to the shared copy: ${result}`);
    stage++; step = 'read';
    send({ content: 'My stage is complete.' }, 'stop');
  } catch (error) {
    console.error(error); process.exitCode = 1;
    reject(res, 'Scripted pipeline assertion failed');
  }
});
server.listen(0, '127.0.0.1'); await once(server, 'listening');
console.log(`http://127.0.0.1:${server.address().port}/v1`);
process.stdin.resume(); await once(process.stdin, 'end');
server.close(); server.closeAllConnections();
assert.equal(stage, stages.length - 1, 'Missing native stage');
assert.equal(step, 'failed', 'The deliberate failure was not reached');
