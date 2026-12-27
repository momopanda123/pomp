// node --test tests/antigravity-worker.mjs — the installed official omp with the POMP extension. Antigravity workers are the host's:
// in Ultra the model gets the host's worker tools, never an engine-side ACP tool. Model replies and the host are local fixtures.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { EventEmitter, once } from 'node:events';
import { copyFile, mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import test from 'node:test';
import { findOmpEngine } from './lib/omp-engine.mjs';

test('Antigravity Ultra runs through the host tools, and turned-off built-in roles stay off until a project role replaces them', { timeout: 90000 }, async t => {
  const engine = findOmpEngine();
  const root = await mkdtemp(join(tmpdir(), 'pomp-worker-'));
  const env = Object.fromEntries(['PATH','SystemRoot','ComSpec','PATHEXT','TEMP','TMP'].filter(k => process.env[k]).map(k => [k, process.env[k]]));
  for (const [key, dir] of Object.entries({HOME:'home',USERPROFILE:'home',LOCALAPPDATA:'local',APPDATA:'app',XDG_DATA_HOME:'data',XDG_CONFIG_HOME:'config',XDG_CACHE_HOME:'cache',XDG_STATE_HOME:'state',OMP_AGENT_DIR:'agent',PI_CODING_AGENT_DIR:'agent',PI_NATIVE_CACHE_DIR:'native',POMP_STATE_DIR:'pomp'})) {
    env[key] = join(root, dir); await mkdir(env[key], {recursive:true});
  }
  const cwd = join(root,'workspace'), project = join(cwd,'.pomp');
  // What the host hands omp: its copy of the role files, with POMP's own `pomp` role.
  const roles = join(root,'engine-roles');
  for (const folder of [join(project,'agents'), join(roles,'agents')]) await mkdir(folder, {recursive:true});
  await copyFile(resolve('src/Pomp.OmpExtension/builtin-roles/pomp.md'), join(roles,'agents','pomp.md'));

  const frames = [], requests = [], events = new EventEmitter();
  let script = [], serial = 0, stderr = '', ended = false, next = 0;
  const server = createServer(async (req,res) => {
    if (req.url === '/v1/models') return res.writeHead(200,{'content-type':'application/json'}).end(JSON.stringify({data:[{id:'local-test',context_length:128000,max_output_tokens:4096}]}));
    if (req.method !== 'POST' || req.url !== '/v1/chat/completions') return res.writeHead(404).end();
    let raw = ''; for await (const chunk of req) raw += chunk;
    const body = JSON.parse(raw);
    const main = body.messages.some(m => m.role === 'user' && JSON.stringify(m.content).includes('Please coordinate'));
    let step = {text:'Worker finished.'};
    if (body.tools?.length && main) {
      requests.push(body);
      // A spawned task reports through a background job: collect it before closing the turn.
      const last = body.messages.at(-1);
      step = script.shift() ?? (last.role === 'tool' && /Spawned \d+ background/.test(JSON.stringify(last.content)) ? {tool:'wait'} : {text:'Coordinated.'});
    }
    const delta = step.tool
      ? {role:'assistant',tool_calls:[{index:0,id:'call'+ ++serial,type:'function',function:{name:step.tool,arguments:JSON.stringify(step.args ?? {})}}]}
      : {role:'assistant',content:step.text};
    res.writeHead(200,{'content-type':'text/event-stream'});
    for (const [part,finish_reason] of [[delta,null],[{},step.tool ? 'tool_calls' : 'stop']])
      res.write(`data: ${JSON.stringify({id:'local',object:'chat.completion.chunk',model:'local-test',choices:[{index:0,delta:part,finish_reason}]})}\n\n`);
    res.end('data: [DONE]\n\n');
  });
  server.listen(0,'127.0.0.1'); await once(server,'listening');
  Object.assign(env,{OMP_SKIP_SETUP:'1',PI_NO_TITLE:'1',PI_AUTO_QA:'0',PI_AUTO_QA_PUSH:'0',POMP_HOST:'1',POMP_LANGUAGE:'en',POMP_VERIFY_GATE:'0',OMP_DAEMON_IDLE_GRACE_MS:'500',
    POMP_LOCAL_MODELS:JSON.stringify([{id:'local-proof',name:'Local proof',address:`http://127.0.0.1:${server.address().port}/v1`}]),
    HTTP_PROXY:'http://127.0.0.1:1',HTTPS_PROXY:'http://127.0.0.1:1',ALL_PROXY:'http://127.0.0.1:1',NO_PROXY:'127.0.0.1,localhost'});
  const config = join(root,'config.yml');
  await writeFile(config,'tools:\n  commands: false\nmcp:\n  shared: false\nbrowser:\n  enabled: false\n');
  const child = spawn(engine,['--mode','rpc-ui','--offline','--cwd',cwd,'--session-dir',join(root,'sessions'),'--config',config,'--no-extensions','--no-skills','--no-rules','--no-context-files',
    '--approval-mode','always-ask','--tools','read,write,task,wait','--plugin-dir',roles,'--plugin-dir',project,'-e',resolve('src/Pomp.OmpExtension'),'--model','local-proof/local-test'],{cwd,env,windowsHide:true});
  const closed = once(child,'close');
  t.after(async () => {
    child.stdin.end(); const timer = setTimeout(() => child.kill(),2000);
    try { await closed; } finally {
      clearTimeout(timer); server.closeAllConnections(); await new Promise(done => server.close(done));
      await rm(root,{recursive:true,force:true,maxRetries:10,retryDelay:150});
    }
  });
  const send = frame => child.stdin.write(JSON.stringify(frame)+'\n');
  child.stderr.on('data', b => { stderr = (stderr+b).slice(-1800); });
  child.once('close', () => { ended = true; events.emit('change'); });
  createInterface({input:child.stdout}).on('line', line => {
    const f = JSON.parse(line); frames.push(f);
    if (f.type === 'host_tool_call') send({type:'host_tool_result',id:f.id,result:{content:[{type:'text',text:'Started task t1.'}]}});
    if (f.type === 'extension_ui_request' && f.method === 'select' && f.title.startsWith('Allow tool:'))
      send({type:'extension_ui_response',id:f.id,value:f.options[0]});
    events.emit('change');
  });
  async function until(predicate, from = 0) {
    const signal = AbortSignal.timeout(next ? 15000 : 35000);
    const found = () => frames.find((frame,i) => i >= from && predicate(frame));
    const trace = () => `${predicate}; ${stderr}; ${frames.filter(f => ['prompt_result','response','extension_error','tool_execution_end','subagent_lifecycle','host_tool_call'].includes(f.type)).slice(-8).map(f => JSON.stringify(f).slice(0,500)).join('\n')}`;
    while (!found()) {
      assert.ok(!ended,trace());
      try { await once(events,'change',{signal}); } catch { assert.fail(trace()); }
    }
    return found();
  }
  async function rpc(type,args={}) {
    const id = 'rpc'+ ++next; send({type,id,...args});
    const response = await until(f => f.type === 'response' && f.id === id);
    assert.equal(response.success,true,response.error);
  }
  async function command(message) {
    const id = 'cmd'+ ++next; send({type:'prompt',id,message});
    assert.equal((await until(f => f.type === 'prompt_result' && f.id === id)).status,'completed',message);
  }
  const mode = value => command('/pomp-mode '+Buffer.from(JSON.stringify({provider:'local-proof',model:'local-test',...value})).toString('base64'));
  async function turn(...steps) {
    script = steps;
    const at = frames.length, from = requests.length;
    await rpc('prompt',{message:'Please coordinate the compatibility check.'});
    await until(f => f.type === 'session_settled',at);
    assert.equal(script.length,0,'every scripted step was requested');
    return {sent:requests.slice(from), seen:frames.slice(at)};
  }
  const hostTools = ['delegate_task','task_status','task_cancel'];
  const names = body => body.tools.map(tool => tool.function.name);
  const offered = body => hostTools.filter(name => names(body).includes(name));
  const system = body => JSON.stringify(body.messages.filter(m => ['system','developer'].includes(m.role)));
  const ultraGuidance = /Ultra: split independent substantive work across POMP workers/;

  await until(f => f.type === 'ready');
  await rpc('negotiate_protocol',{protocolVersion:2});
  await rpc('set_subagent_subscription',{level:'progress'});
  await rpc('set_host_tools',{tools:hostTools.map(name => ({name,description:name,loadMode:'essential',parameters:{type:'object',properties:{tasks:{type:'array',items:{type:'string'}},taskId:{type:'string'}}}}))});

  await mode({mode:'ultra',ultraWorker:'model:antigravity-acp/flash'});
  const antigravity = await turn({tool:'delegate_task',args:{tasks:['Inspect the files.']}},{text:'Coordinated.'});
  assert.deepEqual(offered(antigravity.sent[0]),hostTools);
  assert.match(system(antigravity.sent[0]),ultraGuidance);
  assert.deepEqual(antigravity.seen.filter(f => f.type === 'host_tool_call').map(f => [f.toolName,f.arguments.tasks]),[['delegate_task',['Inspect the files.']]]);

  // The host's workers stand in for `task`: with it switched off, they are off too.
  await command('/pomp-tools set ["read","write","wait"]');
  const withoutTask = await turn({text:'Coordinated.'});
  assert.ok(!names(withoutTask.sent[0]).includes('task'));
  assert.deepEqual(offered(withoutTask.sent[0]),[]);
  assert.doesNotMatch(system(withoutTask.sent[0]),ultraGuidance);
  await command('/pomp-tools reset');
  assert.deepEqual(offered((await turn({text:'Coordinated.'})).sent[0]),hostTools);

  await mode({mode:'normal'});
  const taskCall = (...agents) => ({tool:'task',args:{context:'Check compatibility',tasks:agents.map((agent,i) => ({name:`${agent}Check${i}`,agent,task:'Inspect the files.',solutionSpace:'Report the affected file.'}))}});
  const started = seen => seen.filter(f => f.type === 'subagent_lifecycle' && f.payload.status === 'started').map(f => f.payload.agent).sort();
  const results = seen => JSON.stringify(seen.filter(f => f.type === 'tool_execution_end' || f.type === 'message_end').map(f => f.result ?? f.message));

  const enabled = await turn(taskCall('pomp','task'));
  assert.deepEqual(offered(enabled.sent[0]),[]);
  assert.deepEqual(started(enabled.seen),['pomp','task']);

  // omp would run an Antigravity role on another model without a word.
  await writeFile(join(project,'agents','flash.md'),'---\nname: flash\ndescription: Antigravity worker\nmodel: antigravity-acp/flash\n---\nWork.\n');
  const unsupported = await turn(taskCall('flash'));
  assert.deepEqual(started(unsupported.seen),[]);
  assert.match(results(unsupported.seen),/uses an Antigravity model/);

  const switches = join(env.USERPROFILE,'.omp','agent','agents','.disabled');
  await mkdir(switches,{recursive:true});
  for (const name of ['pomp','task']) await writeFile(join(switches,name+'.off'),'');
  const off = await turn(taskCall('pomp','task'));
  assert.deepEqual(started(off.seen),[]);
  for (const name of ['pomp','task']) assert.match(results(off.seen),new RegExp(`Role \\\\?"${name}\\\\?" is turned off in POMP`));

  await writeFile(join(project,'agents','pomp.md'),'---\nname: pomp\ndescription: Project general worker\n---\nPROJECT_POMP\n');
  const replaced = await turn(taskCall('pomp','task'));
  assert.deepEqual(started(replaced.seen),['pomp']);
  assert.match(results(replaced.seen),/Role \\*"task\\*" is turned off in POMP/);
});
