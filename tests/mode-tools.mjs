// node --test tests/mode-tools.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter, once } from 'node:events';
import { spawn } from 'node:child_process';
import { createServer } from 'node:http';
import { mkdir, mkdtemp, rm, watch, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { findOmpEngine } from './lib/omp-engine.mjs';
import tools from '../src/Pomp.OmpExtension/extensions/tools.ts';

const codex = { provider: 'openai-codex', id: 'gpt-6.3-astra', api: 'openai-codex-responses' };
function session(kind = 'main') {
 const bus = new EventEmitter(), handlers = new EventEmitter(), registered = new Map(), commands = new Map();
 const active = ['read'], resting = [], notices = [], branch = [], levels = [];
 const ctx = { model: codex, agent: { kind }, hasPendingMessages: () => false, isIdle: () => true,
  sessionManager: { getSessionId: () => 's1', getBranch: () => branch.slice() },
  ui: { notify: text => {
   const [name, value] = text.split(':');
   if (name === 'pomp-mode-resting') resting.push(value === '1');
   else notices.push(JSON.parse(Buffer.from(value, 'base64')));
  } } };
 const pi = {
  events: { on(name, fn) { bus.on(name, fn); return () => bus.off(name, fn); }, emit: bus.emit.bind(bus) },
  on: handlers.on.bind(handlers), registerCommand: (name, def) => commands.set(name, def),
  registerTool: def => { registered.set(def.name, def); if (!def.defaultInactive) active.push(def.name); },
  getActiveTools: () => active.slice(), getAllTools: () => [{name:'read'}, ...registered.values()],
  setActiveTools: async names => active.splice(0, active.length, ...names),
  appendEntry: (customType, data) => branch.push({ type:'custom', customType, data }),
  setThinkingLevel: level => { levels.push(level); branch.push({ type:'thinking_level_change', thinkingLevel:level, configured:level }); },
 };
 const original = process.env.POMP_HOST;
 try { process.env.POMP_HOST = '1'; tools(pi); }
 finally { if (original === undefined) delete process.env.POMP_HOST; else process.env.POMP_HOST = original; }
 const fire = async (name, event = {}) => {
  let result;
  for (const fn of handlers.listeners(name)) result = await fn(event, ctx) ?? result;
  return result;
 };
 const mode = (value = {}) => bus.emit('pomp:mode', { mode:'persistent', provider:codex.provider, model:codex.id, clock:'codex', ...value });
 const host = value => commands.get('pomp-mode').handler(Buffer.from(JSON.stringify({ provider:codex.provider, model:codex.id, ...value })).toString('base64'), ctx);
 return { ctx, resting, notices, active, mode, fire, host, branch, levels,
  start: () => fire('before_agent_start', {systemPrompt:[]}),
  choose: args => commands.get('pomp-tools').handler(args, ctx),
  now: () => registered.get('current_time').execute('c', {}, undefined, undefined, ctx),
  sleep: (duration_ms, signal) => registered.get('sleep').execute('s', {duration_ms}, signal, undefined, ctx),
 };
}

test('only the matching Codex Persistent run can call its clock; the tool picker cannot enable it', async () => {
 const s = session();
 await s.start(); assert.deepEqual(s.active, ['read']);
 await s.choose('set ["read","sleep"]');
 assert.ok(s.notices.at(-1).error); assert.deepEqual(s.active, ['read']);
 s.mode(); await s.start(); assert.deepEqual(s.active, ['read','current_time','sleep']);
 await s.choose('list');
 for (const names of [s.notices.at(-1).active, s.notices.at(-1).defaults, s.notices.at(-1).all.map(tool => tool.name)]) assert.deepEqual(names, ['read']);
 const result = await s.now();
 assert.match(result.content[0].text, /^It is \d{4}-\d\d-\d\d \d\d:\d\d:\d\d UTC\.$/);
 assert.ok(Math.abs(Date.now() - Date.parse(result.details.current_time)) < 2000);
 for (const mode of [{mode:'normal'}, {mode:'ultra'}, {model:'other'}, {provider:'openai',clock:'server'}]) {
  s.ctx.model = mode.provider ? {provider:'openai', api:'openai-responses', id:codex.id} : codex;
  s.mode(mode); await s.start(); assert.deepEqual(s.active, ['read']);
  await assert.rejects(s.now(), /active Persistent/);
 }
 s.ctx.model = codex;
 s.mode(); await s.start(); await s.fire('session_switch'); await s.start(); assert.deepEqual(s.active, ['read']);
 const child = session('sub');
 child.mode(); await child.start(); assert.deepEqual(child.active, ['read']);
 await assert.rejects(child.sleep(1), /active Persistent/);
 child.mode({inherit:true}); await child.start(); assert.deepEqual(child.active, ['read','current_time','sleep']);
 assert.match((await child.sleep(1)).content[0].text, /^Wall time: \d+\.\d{4} seconds\nSleep completed\.$/);
 assert.deepEqual(child.resting, [], 'a subagent\'s sleep is not the conversation\'s phase');
});

test('managed clock follows the selected model and child policy, not its provider family', async () => {
 const s = session('sub');
 const gemini = {provider:'google',id:'gemini-2.5-flash',api:'google-generative-ai'};
 s.ctx.model = gemini;
 const selection = {provider:gemini.provider,model:gemini.id,clock:'pomp'};
 s.mode(selection); await s.start(); assert.deepEqual(s.active,['read']);
 s.mode({...selection,inherit:true}); await s.start();
 assert.deepEqual(s.active,['read','current_time','sleep']);
 const wait = s.sleep(60000);
 s.mode({...selection,model:'another',inherit:true});
 await assert.rejects(wait,/cancelled/);
 await s.start(); assert.deepEqual(s.active,['read']);
 await assert.rejects(s.now(), /active Persistent/);
});

test('sleep obeys pending input, steering, abort, shutdown and a shortened active deadline', {timeout:3000}, async () => {
 const s = session(); s.mode(); await s.start();
 for (const value of [0,-1,1.5,'10',43200001]) await assert.rejects(s.sleep(value), /duration_ms/);
 await assert.rejects(s.sleep(60,AbortSignal.abort()), {name:'AbortError'});
 s.ctx.hasPendingMessages = () => true;
 assert.match((await s.sleep(43200000)).content[0].text, /interrupted by new input/);
 s.ctx.hasPendingMessages = () => false; assert.deepEqual(s.resting, []);
 const controller = new AbortController();
 const first = s.sleep(43200000, controller.signal), second = s.sleep(60000);
 controller.abort(); await assert.rejects(first,{name:'AbortError'});
 assert.deepEqual(s.resting, [true]);
 await s.fire('input',{text:'Please stop waiting.'});
 assert.match((await second).content[0].text, /Sleep interrupted by new input\./);
 assert.deepEqual(s.resting,[true,false]);
 const expiring = s.sleep(60000); s.mode({deadline:Date.now() + 2});
 await assert.rejects(expiring,/deadline reached/); await assert.rejects(s.now(),/deadline reached/);
 s.mode(); const switched = s.sleep(60000); s.mode({mode:'normal'});
 await assert.rejects(switched,/cancelled/);
 s.mode(); const closing = s.sleep(60000); await s.fire('session_shutdown');
 await assert.rejects(closing,/cancelled/);
 assert.deepEqual(s.resting,[true,false,true,false,true,false,true,false]);
});

test('a level left by an unfinished run is put back once, and never over a later choice', async () => {
 const s = session();
 const started = { mode:'persistent', clock:'pomp', deadline:Date.now()+60000, thinking:'high', thinkingBefore:'auto' };
 const applied = level => s.branch.push({ type:'thinking_level_change', thinkingLevel:level, configured:level });
 await s.host(started); applied('high');
 await s.host(started);
 assert.deepEqual(s.levels, [], 'a running level is left alone');
 // The process ended here; the conversation is opened again.
 await s.host({mode:'normal'});
 assert.deepEqual(s.levels, ['auto']);
 applied('high');
 await s.host({mode:'normal'});
 assert.deepEqual(s.levels, ['auto'], 'a level chosen after the recovery stays');

 await s.host(started); applied('high'); applied('low');
 await s.host({mode:'normal'});
 assert.deepEqual(s.levels, ['auto'], 'the host had already changed the level');
 await s.host(started);
 await s.host({mode:'normal'});
 assert.deepEqual(s.levels, ['auto'], 'the run ended before its level was set');
});

test('the host learns the tier and effort of real main requests only', async () => {
 const s = session();
 const request = payload => s.fire('before_provider_request', { payload });
 await request({ service_tier:'priority', reasoning:{effort:'high'} });
 assert.deepEqual(s.notices, [], 'a request outside a run is not the conversation\'s');
 s.ctx.isIdle = () => false;
 const seen = { provider:codex.provider, model:codex.id };
 await request({ service_tier:'priority', reasoning:{effort:'high'} });
 await request({ service_tier:'priority', reasoning:{effort:'high'} });
 assert.deepEqual(s.notices, [{ ...seen, mode:'normal', effort:'high', tier:'priority' }]);
 // A chained frame repeats the envelope and names a changed effort once, in its input.
 await request({ previous_response_id:'r1', reasoning:{effort:'high'}, input:[{type:'configuration_update',reasoning:{effort:'low'}}] });
 await request({ previous_response_id:'r2', reasoning:{effort:'high'}, input:[{type:'message'}] });
 assert.deepEqual(s.notices.slice(1), [{ ...seen, mode:'normal', effort:'low' }], 'an omitted tier is reported as absent');
 await request({ reasoning:{effort:'disabled'} });
 assert.deepEqual(s.notices.at(-1), { ...seen, mode:'persistent', effort:'disabled' });
 await s.start(); await request({ reasoning:{effort:'disabled'} });
 assert.equal(s.notices.length, 4, 'every run reports its own first request');

 s.ctx.model = { provider:'anthropic', id:'claude', api:'anthropic-messages' };
 await request({ service_tier:'auto' });
 const child = session('sub'); child.ctx.isIdle = () => false;
 await child.fire('before_provider_request', { payload:{ service_tier:'priority' } });
 assert.equal(s.notices.length, 4); assert.deepEqual(child.notices, []);
});

test('a live run reaches same-model subagents only with the inherit option, and ends with it', async () => {
 const main = session();
 const run = { mode:'persistent', clock:'pomp', deadline:Date.now()+60000, thinking:'high', thinkingBefore:'low' };
 const spawn = async model => {
  const child = session('sub');
  if (model) child.ctx.model = model;
  await child.fire('session_start'); await child.start();
  return child;
 };
 await main.host({ ...run, inherit:false });
 assert.deepEqual((await spawn()).active, ['read']);
 await main.host({ ...run, inherit:true });
 const child = await spawn(), other = await spawn({ ...codex, id:'other' });
 assert.deepEqual(child.active, ['read','current_time','sleep']); assert.deepEqual(child.levels, ['high']);
 assert.deepEqual(other.active, ['read']); assert.deepEqual(other.levels, []);
 const wait = child.sleep(60000);
 await main.host({mode:'normal'});
 await assert.rejects(wait, /cancelled/);
 await child.start(); assert.deepEqual(child.active, ['read']);
 await main.host({ ...run, inherit:true }); await main.fire('session_switch');
 assert.deepEqual((await spawn()).active, ['read'], 'a mode of the previous conversation is not inherited');
 for (const s of [main, child, other]) await s.fire('session_shutdown');
});

test('official omp gets the Ultra host tools and the Persistent clock from /pomp-mode, and loses them in normal mode', {timeout:60000}, async t => {
 const engine = findOmpEngine();
 const root = await mkdtemp(join(tmpdir(),'pomp-mode-host-'));
 const env = Object.fromEntries(['PATH','SystemRoot','ComSpec','PATHEXT'].filter(k => process.env[k]).map(k => [k,process.env[k]]));
 for (const [key,dir] of Object.entries({HOME:'home',USERPROFILE:'home',APPDATA:'app',LOCALAPPDATA:'local',XDG_CONFIG_HOME:'config',XDG_CACHE_HOME:'cache',XDG_DATA_HOME:'data',XDG_STATE_HOME:'state',PI_CODING_AGENT_DIR:'agent',OMP_AGENT_DIR:'agent',PI_NATIVE_CACHE_DIR:'native',POMP_STATE_DIR:'pomp',OMP_DAEMON_DIR:'daemon',TMP:'temp',TEMP:'temp'})) {
  env[key] = join(root,dir); await mkdir(env[key],{recursive:true});
 }
 const cwd = join(root,'work'); await mkdir(cwd);
 const config = join(root,'config.yml');
 await writeFile(config,'tools:\n  commands: false\nmcp:\n  shared: false\nbrowser:\n  enabled: false\n');
 const frames = [], requests = [], events = new EventEmitter();
 let script = [], serial = 0, stderr = '', ended = false, next = 0;
 const server = createServer(async (req,res) => {
  if (req.url === '/v1/models') return res.writeHead(200,{'content-type':'application/json'}).end(JSON.stringify({data:[{id:'fixture',context_length:128000}]}));
  if (req.method !== 'POST' || req.url !== '/v1/chat/completions') return res.writeHead(404).end();
  let raw = ''; for await (const chunk of req) raw += chunk;
  const body = JSON.parse(raw);
  let step = {text:'Metadata'};
  if (body.tools?.length) { requests.push(body); step = script.shift() ?? {text:'Done.'}; }
  const delta = step.tool
   ? {role:'assistant',tool_calls:[{index:0,id:'call'+ ++serial,type:'function',function:{name:step.tool,arguments:JSON.stringify(step.args)}}]}
   : {role:'assistant',content:step.text};
  res.writeHead(200,{'content-type':'text/event-stream'});
  for (const [part,finish_reason] of [[delta,null],[{},step.tool ? 'tool_calls' : 'stop']])
   res.write(`data: ${JSON.stringify({id:'proof',object:'chat.completion.chunk',model:'fixture',choices:[{index:0,delta:part,finish_reason}]})}\n\n`);
  res.end('data: [DONE]\n\n');
 });
 server.listen(0,'127.0.0.1'); await once(server,'listening');
 Object.assign(env,{OMP_SKIP_SETUP:'1',PI_NO_TITLE:'1',PI_AUTO_QA:'0',PI_AUTO_QA_PUSH:'0',POMP_HOST:'1',POMP_LANGUAGE:'en',POMP_VERIFY_GATE:'0',OMP_DAEMON_IDLE_GRACE_MS:'500',
  POMP_LOCAL_MODELS:JSON.stringify([{id:'local-proof',name:'Fixture',address:`http://127.0.0.1:${server.address().port}/v1`}]),
  HTTP_PROXY:'http://127.0.0.1:1',HTTPS_PROXY:'http://127.0.0.1:1',ALL_PROXY:'http://127.0.0.1:1',NO_PROXY:'127.0.0.1,localhost'});
 const child = spawn(engine,['--mode','rpc-ui','--offline','--cwd',cwd,'--config',config,'--no-session','--no-extensions','--no-skills','--no-rules',
  '--no-context-files','--approval-mode','always-ask','-e',resolve('src/Pomp.OmpExtension'),'--model','local-proof/fixture'],{cwd,env,windowsHide:true});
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
  if (f.type === 'host_tool_call') {
   const text = f.toolName === 'delegate_task' ? 'Started task t1.' : f.toolName === 'task_status' ? `Worker report for ${f.arguments.taskId}.` : 'Cancelled.';
   send({type:'host_tool_result',id:f.id,result:{content:[{type:'text',text}]}});
  }
  if (f.type === 'extension_ui_request' && f.method === 'select' && f.title.startsWith('Allow tool:'))
   send({type:'extension_ui_response',id:f.id,value:f.options[0]});
  events.emit('change');
 });
 async function until(predicate, from = 0) {
  const signal = AbortSignal.timeout(next ? 15000 : 35000);
  const trace = () => `${predicate}; ${stderr}; ${frames.slice(-6).map(f => JSON.stringify(f).slice(0,400)).join('; ')}`;
  while (!frames.some((frame,i) => i >= from && predicate(frame))) {
   assert.ok(!ended,trace());
   try { await once(events,'change',{signal}); } catch { assert.fail(trace()); }
  }
  return frames.find((frame,i) => i >= from && predicate(frame));
 }
 async function rpc(type,args={}) {
  const id = 'rpc'+ ++next; send({type,id,...args});
  const response = await until(f => f.type === 'response' && f.id === id);
  assert.equal(response.success,true,response.error);
  return response.data;
 }
 async function mode(value) {
  const encoded = Buffer.from(JSON.stringify({provider:'local-proof',model:'fixture',...value})).toString('base64');
  const id = 'mode'+ ++next; send({type:'prompt',id,message:`/pomp-mode ${encoded}`});
  assert.equal((await until(f => f.type === 'prompt_result' && f.id === id)).status,'completed');
 }
 async function turn(...steps) {
  script = steps;
  const at = frames.length, from = requests.length;
  await rpc('prompt',{message:'Examine the independent module.'});
  await until(f => f.type === 'session_settled',at);
  assert.equal(script.length,0,'every scripted step was requested');
  return {sent:requests.slice(from), seen:frames.slice(at)};
 }
 const hostTools = ['delegate_task','task_status','task_cancel'], clocks = ['current_time','sleep'];
 const offered = (body, names) => names.filter(name => body.tools.some(tool => tool.function.name === name));
 const system = body => JSON.stringify(body.messages.filter(m => m.role === 'system' || m.role === 'developer'));
 const plain = async () => {
  const [body] = (await turn({text:'Done.'})).sent;
  assert.deepEqual(offered(body,[...hostTools,...clocks]),[]);
  assert.doesNotMatch(system(body),/Ultra:|Persistent \(POMP\)/);
 };

 await until(f => f.type === 'ready');
 await rpc('negotiate_protocol',{protocolVersion:2});
 await rpc('set_host_tools',{tools:hostTools.map(name => ({name,description:name,loadMode:'essential',parameters:{type:'object',properties:{tasks:{type:'array',items:{type:'string'}},taskId:{type:'string'}}}}))});
 await plain();

 await mode({mode:'ultra'});
 const ultra = await turn({tool:'delegate_task',args:{tasks:['Check module A.']}},{tool:'task_status',args:{taskId:'t1'}},{text:'All results collected.'});
 assert.deepEqual(offered(ultra.sent[0],hostTools),hostTools);
 assert.deepEqual(offered(ultra.sent[0],clocks),[]);
 assert.match(system(ultra.sent[0]),/Ultra: split independent substantive work across POMP workers with `delegate_task/);
 assert.deepEqual(ultra.seen.filter(f => f.type === 'host_tool_call').map(f => [f.toolName,f.arguments.tasks ?? f.arguments.taskId]),
  [['delegate_task',['Check module A.']],['task_status','t1']]);
 assert.match(JSON.stringify(ultra.sent[2].messages.filter(m => m.role === 'tool')),/Started task t1\.[\s\S]*Worker report for t1\./);
 assert.equal(ultra.seen.find(f => f.type === 'prompt_result')?.status,'completed');

 await mode({mode:'persistent',clock:'pomp',inherit:false,deadline:Date.now()+3600000});
 script = [{tool:'sleep',args:{duration_ms:60000}}];
 const at = frames.length, from = requests.length;
 await rpc('prompt',{message:'Wait for the build.'});
 await until(f => f.method === 'notify' && f.message === 'pomp-mode-resting:1',at);
 await rpc('abort');
 await until(f => f.method === 'notify' && f.message === 'pomp-mode-resting:0',at);
 await until(f => f.type === 'session_settled',at);
 assert.deepEqual(offered(requests[from],clocks),clocks);
 assert.deepEqual(offered(requests[from],hostTools),[]);
 assert.match(system(requests[from]),/Persistent \(POMP\)/);

 await mode({mode:'normal'});
 await plain();
});
