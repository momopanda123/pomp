// node --test tests/mode-tools.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter, once } from 'node:events';
import { spawn } from 'node:child_process';
import { createServer } from 'node:http';
import { mkdir, mkdtemp, readFile, rm, watch, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import tools from '../src/Pomp.OmpExtension/extensions/tools.ts';
import delegation from '../src/Pomp.OmpExtension/extensions/delegation.ts';
// GPT-6.2+ on Responses carries the system prompt as a leading developer input item (omp 19.6), older envelopes as `instructions`.
const systemText = body => body.instructions ?? JSON.stringify((body.input ?? []).filter(item => item.role === 'developer' || item.role === 'system'));

const codex = { provider: 'openai-codex', id: 'gpt-6.3-astra', api: 'openai-codex-responses' };
function session(kind = 'main') {
 const bus = new EventEmitter(), handlers = new EventEmitter(), registered = new Map(), commands = new Map();
 const active = ['read'], resting = [], notices = [];
 bus.on('pomp:resting', event => resting.push(event.resting));
 const ctx = { model: codex, agent: { kind }, hasPendingMessages: () => false, isIdle: () => true,
  ui: { notify: text => notices.push(JSON.parse(Buffer.from(text.split(':')[1], 'base64'))) } };
 const pi = {
  events: { on(name, fn) { bus.on(name, fn); return () => bus.off(name, fn); }, emit: bus.emit.bind(bus) },
  on: handlers.on.bind(handlers), registerCommand: (name, def) => commands.set(name, def),
  registerTool: def => { registered.set(def.name, def); if (!def.defaultInactive) active.push(def.name); },
  getActiveTools: () => active.slice(), getAllTools: () => [{name:'read'}, ...registered.values()],
  setActiveTools: async names => active.splice(0, active.length, ...names),
 };
 const original = process.env.POMP_HOST;
 try { process.env.POMP_HOST = '1'; tools(pi); delegation(pi); }
 finally { if (original === undefined) delete process.env.POMP_HOST; else process.env.POMP_HOST = original; }
 const fire = async (name, event = {}) => {
  let result;
  for (const fn of handlers.listeners(name)) result = await fn(event, ctx) ?? result;
  return result;
 };
 const mode = (value = {}) => bus.emit('pomp:mode', { mode:'persistent', provider:codex.provider, model:codex.id, clock:'codex', ...value });
 return { bus, ctx, resting, notices, active, mode, fire,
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
 assert.deepEqual(child.resting, [true,false]);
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

test('Ultra does not infer delegation from an attempted or unrelated spawn, or grant disabled tools', async () => {
 const s = session(); let count = 0;
 s.bus.on('pomp:delegated', () => count++);
 s.mode({mode:'ultra'});
 assert.equal(await s.start(), undefined); assert.deepEqual(s.active,['read']);
 s.active.push('task'); assert.doesNotMatch((await s.start()).systemPrompt.join(' '), /Ultra:/);
 s.active.push('wait'); assert.match((await s.start()).systemPrompt.join(' '), /Ultra:/);
 const started = id => s.bus.emit('task:subagent:lifecycle',{status:'started',parentToolCallId:id});
 await s.fire('before_subagent_spawn',{invocationKind:'task',parentToolCallId:'denied'});
 await s.fire('before_subagent_spawn',{invocationKind:'eval',parentToolCallId:'eval'});
 started('eval'); started('unrelated'); assert.equal(count,0);
 await s.fire('agent_end',{willContinue:false}); started('denied'); assert.equal(count,0);
});

test('Ultra rejects a different task role and counts only the selected worker’s actual start', async () => {
 const s = session(); s.active.push('task','wait');
 s.mode({mode:'ultra',ultraWorker:'agent:developer'});
 await s.start();
 let count = 0;
 s.bus.on('pomp:delegated', () => count++);
 const spawn = agent => s.fire('before_subagent_spawn',{invocationKind:'task',agent,parentToolCallId:agent});
 const lifecycle = (agent,status) => s.bus.emit('task:subagent:lifecycle',{status,parentToolCallId:agent,agent});
 assert.equal((await spawn('scout'))?.block,true);
 lifecycle('scout','started');
 assert.notEqual((await spawn('developer'))?.block,true);
 assert.equal(count,0);
 lifecycle('developer','started'); assert.equal(count,1);
 lifecycle('developer','started'); assert.equal(count,1);
 assert.equal((await spawn('reviewer'))?.block,true);
 await s.fire('agent_end',{willContinue:false});
 s.bus.emit('pomp:team-round',{});
 assert.doesNotMatch((await s.start()).systemPrompt.join(' '),/Ultra: automatically delegate/);
 assert.notEqual((await spawn('scout'))?.block,true);
 lifecycle('scout','started'); assert.equal(count,1);
 await s.fire('agent_end',{willContinue:false});
 assert.equal((await spawn('scout'))?.block,true);
});

test('Ultra ACP requires a verified engine and allows read-only/custom roles like native workers', async t => {
 const root = await mkdtemp(join(tmpdir(), 'pomp-acp-roles-'));
 const saved = Object.fromEntries(['POMP_ACP_WORKERS','POMP_STATE_DIR','POMP_SOLUTION_ROOT','HOME','USERPROFILE'].map(k => [k, process.env[k]]));
 t.after(async () => {
  for (const [name,value] of Object.entries(saved)) {
   if (value === undefined) delete process.env[name]; else process.env[name] = value;
  }
  await rm(root, {recursive:true,force:true});
 });
 Object.assign(process.env,{POMP_SOLUTION_ROOT:root, POMP_STATE_DIR:root, HOME:root, USERPROFILE:root});
 delete process.env.POMP_ACP_WORKERS;
 const s = session(); s.active.push('task','wait');
 s.mode({mode:'ultra',ultraWorker:'model:antigravity-acp/default'});
 const spawn = agent => s.fire('before_subagent_spawn',{invocationKind:'task',agent,parentToolCallId:agent});
 assert.equal((await spawn('task'))?.block,true);
 process.env.POMP_ACP_WORKERS = '1';
 assert.match((await s.start()).systemPrompt.join(' '),/Antigravity ACP model antigravity-acp\/default/);
 assert.notEqual((await spawn('scout'))?.block,true);
 assert.notEqual((await spawn('task'))?.block,true);
 assert.equal((await spawn('nonexistent-role'))?.block,true);
 s.bus.emit('pomp:team-round',{});
 assert.notEqual((await spawn('scout'))?.block,true);
});

// The offline fixture keeps workers on the parent provider. Astra and its
// configured Developer use Responses; the managed pair use Chat Completions.
function answerAstra(res, id, model, name, args) {
 res.writeHead(200,{'content-type':'text/event-stream'});
 let sequence_number = 0;
 const emit = (type,data) => res.write(`event: ${type}\ndata: ${JSON.stringify({type,sequence_number:sequence_number++,...data})}\n\n`);
 const response = {id:'resp_'+id,object:'response',created_at:Math.floor(Date.now()/1000),model};
 emit('response.created',{response:{...response,status:'in_progress',output:[]}});
 const item = args
  ? {type:'function_call',id:'fc_'+id,call_id:'call'+id,name,arguments:JSON.stringify(args)}
  : {type:'message',id:'msg_'+id,role:'assistant',content:[{type:'output_text',text:name,annotations:[]}]};
 const ref = {output_index:0,item_id:item.id};
 emit('response.output_item.added',{output_index:0,item:{...item,status:'in_progress',...(args ? {arguments:''} : {content:[]})}});
 if (args) {
  emit('response.function_call_arguments.delta',{...ref,delta:item.arguments});
  emit('response.function_call_arguments.done',{...ref,arguments:item.arguments});
 } else {
  emit('response.content_part.added',{...ref,content_index:0,part:{...item.content[0],text:''}});
  emit('response.output_text.delta',{...ref,content_index:0,delta:name});
  emit('response.output_text.done',{...ref,content_index:0,text:name});
  emit('response.content_part.done',{...ref,content_index:0,part:item.content[0]});
 }
 const done = {...item,status:'completed'};
 emit('response.output_item.done',{output_index:0,item:done});
 emit('response.completed',{response:{...response,status:'completed',output:[done],usage:{input_tokens:10,output_tokens:2,total_tokens:12}}});
 res.end();
}

test('managed and native Ultra route parallel workers, report actual starts and honor denial', {timeout:60000}, async t => {
 const version = (await readFile('engines/omp/engine.props','utf8')).match(/<PompOmpVersion>([^<]+)/)[1];
 const root = await mkdtemp(join(tmpdir(),'pomp-ultra-'));
 const env = Object.fromEntries(['PATH','SystemRoot','ComSpec','PATHEXT'].filter(k => process.env[k]).map(k => [k,process.env[k]]));
 for (const [key,dir] of Object.entries({HOME:'home',USERPROFILE:'home',APPDATA:'app',LOCALAPPDATA:'local',XDG_CONFIG_HOME:'config',XDG_CACHE_HOME:'cache',XDG_DATA_HOME:'data',XDG_STATE_HOME:'state',PI_CODING_AGENT_DIR:'agent',OMP_AGENT_DIR:'agent',PI_NATIVE_CACHE_DIR:'native',POMP_STATE_DIR:'pomp',OMP_DAEMON_DIR:'daemon',TMP:'temp',TEMP:'temp'})) {
  env[key] = join(root,dir); await mkdir(env[key],{recursive:true});
 }
 const cwd = join(root,'work'); await mkdir(cwd);
 const overlay = join(root,'overlay.yml');
 const roles = ['scout','developer','reviewer'];
 const developerModel = 'gpt-5.6-terra';
 await writeFile(overlay, 'tools:\n  commands: false\nmcp:\n  shared: false\nbrowser:\n  enabled: false\nproviders:\n  openaiResponsesWebsockets: false\ntask:\n  enableEffort: true\n  maxEffort: high\n  agentModelOverrides:\n    developer: openai/'+developerModel+'\n');
 let serial = 0, native = false, deny, dispatched, waits, failure, stderr = '', prefix, workerEffort, limit;
 const events = new EventEmitter(), frames = [], workers = new Set(), pending = [];
 const release = () => {
  // Force the first wave to fill the limit before any worker can finish. Queued jobs must then drain.
  if (workers.size >= limit && waits) pending.splice(0).forEach(done => done());
 };
 const server = createServer(async (req,res) => {
  try {
   if (req.url === '/v1/models') return res.writeHead(200,{'content-type':'application/json'}).end(JSON.stringify({data:['fixture','worker'].map(id => ({id,context_length:128000}))}));
   const responses = req.url === '/v1/responses';
   if ((!responses && req.url !== '/v1/chat/completions') || req.method !== 'POST') return res.writeHead(404).end();
   let raw = ''; for await (const chunk of req) raw += chunk;
   const body = JSON.parse(raw);
   const {model,messages = [],tools = []} = body;
   const names = tools.map(t => responses ? t.name : t.function?.name);
   const sys = responses ? systemText(body) : JSON.stringify(messages.filter(m => m.role === 'system' || m.role === 'developer'));
   const user = JSON.stringify((responses ? body.input : messages).filter(m => m.role === 'user'));
   const job = roles.find(name => user.includes(prefix+name));
   const send = (name,args) => {
    if (responses) return answerAstra(res,++serial,model,name,args);
    const delta = args ? {role:'assistant',tool_calls:[{index:0,id:'call'+ ++serial,type:'function',function:{name,arguments:JSON.stringify(args)}}]} : {role:'assistant',content:name};
    res.writeHead(200,{'content-type':'text/event-stream'});
    for (const [body,finish_reason] of [[delta,null],[{},args?'tool_calls':'stop']])
     res.write(`data: ${JSON.stringify({id:'proof',object:'chat.completion.chunk',model,choices:[{index:0,delta:body,finish_reason}]})}\n\n`);
    res.end('data: [DONE]\n\n');
   };
   if (!names.length) return send('Fixture'); // title and task label requests
   assert.ok(!names.includes('sleep') && !names.includes('current_time'));
   if (!responses) {
    assert.equal(body.reasoning_effort,undefined);
    assert.equal(body.reasoning,undefined);
   }
   if (job) {
    assert.equal(deny,false);
    assert.equal(model,native ? developerModel : 'worker');
    if (native) assert.equal(body.reasoning?.effort,workerEffort,`${prefix}${job}: worker effort on the wire`);
    assert.doesNotMatch(sys,/Ultra: automatically delegate/);
    workers.add(job);
    pending.push(() => send('Result for '+prefix+job));
    release();
    return;
   }
   assert.equal(responses,native);
   assert.equal(model,native ? codex.id : 'fixture');
   assert.match(sys,/Ultra: automatically delegate/);
   if (native) assert.equal(body.reasoning.effort,'max');
   assert.ok(names.includes('task') && names.includes('wait'));
   if (dispatched < roles.length) {
    // With a cap, overlap separate task calls as well as workers inside the second batch.
    const batch = roles.slice(dispatched, !dispatched && limit < roles.length ? 1 : roles.length);
    dispatched += batch.length;
    return send('task',{context:'Three independent checks. No changes.',tasks:batch.map(job => ({
     agent:native ? 'developer' : job, task:prefix+job+' — report your result only.', solutionSpace:'one known check',
     ...(native ? {effort:workerEffort === 'low' ? 'hi' : 'lo'} : {}),
    }))});
   }
   if (!deny && (!waits || !roles.every(role => raw.includes('Result for '+prefix+role)))) {
    if (++waits > 6) throw Error('Missing worker deliveries: '+raw.slice(-1500));
    send('wait',{});
    release();
    return;
   }
   send(deny ? 'Refused.' : 'All results collected.');
  } catch (error) { failure = error; events.emit('change'); res.destroy(); }
 });
 server.listen(0,'127.0.0.1'); await once(server,'listening');
 const address = `http://127.0.0.1:${server.address().port}/v1`;
 await writeFile(join(env.OMP_AGENT_DIR,'models.yml'), `providers:\n  openai:\n    baseUrl: ${address}\n`);
 Object.assign(env,{OMP_SKIP_SETUP:'1',PI_AI_CODEX_CLIENT_VERSION:'0.1.0',PI_NO_TITLE:'1',PI_AUTO_QA:'0',PI_AUTO_QA_PUSH:'0',POMP_HOST:'1',POMP_LANGUAGE:'en',OPENAI_API_KEY:'local-only',
  POMP_LOCAL_MODELS:JSON.stringify([{id:'local-proof',name:'Fixture',address}]),
  HTTP_PROXY:'http://127.0.0.1:1',HTTPS_PROXY:'http://127.0.0.1:1',ALL_PROXY:'http://127.0.0.1:1',NO_PROXY:'127.0.0.1,localhost'});
 const ext = resolve('src/Pomp.OmpExtension/extensions');
 const engine = process.env.POMP_TEST_ENGINE ?? resolve('artifacts/engines/omp',version,'omp.exe');
 // As in local-server-api.mjs, own the private daemon so it cannot keep the Windows temp folder locked.
 const changes = watch(env.OMP_DAEMON_DIR, {signal:AbortSignal.timeout(20000)});
 const ready = (async () => { for await (const change of changes) if (change.filename === 'token') return; })();
 const daemon = spawn(engine,['__omp_worker_daemon'],{cwd:env.OMP_DAEMON_DIR,env:{...env,OMP_DAEMON_IDLE_GRACE_MS:'120000'},windowsHide:true,stdio:'ignore'});
 const daemonClosed = once(daemon,'close');
 let closeClient;
 t.after(async () => {
  try { await closeClient?.(); }
  finally {
   server.closeAllConnections(); await server[Symbol.asyncDispose]();
   daemon.kill(); await daemonClosed;
   await rm(root,{recursive:true,force:true,maxRetries:4});
  }
 });
 await Promise.race([ready,daemonClosed.then(() => { throw Error('Private daemon exited before startup'); })]);
 const child = spawn(engine,[
  '--mode','rpc-ui','--offline','--cwd',cwd,'--config',overlay,'--no-session','--no-extensions','--no-skills',
  '--no-rules','--no-context-files','--approval-mode','always-ask','--tools','read,task,wait',
  ...['local-models','tools','delegation'].flatMap(n => ['-e',join(ext,n+'.ts')]),'--model','local-proof/fixture',
 ],{cwd,env,windowsHide:true});
 const closed = once(child,'close');
 closeClient = async () => {
  child.stdin.end();
  const timer = setTimeout(() => child.kill(),1500);
  try { await closed; } finally { clearTimeout(timer); }
 };
 child.stderr.on('data', b => { stderr = (stderr+b).slice(-1800); });
 child.once('close', () => { failure ??= Error('Engine closed: '+stderr); events.emit('change'); });
 const send = frame => child.stdin.write(JSON.stringify(frame)+'\n');
 createInterface({input:child.stdout}).on('line', line => {
  const f = JSON.parse(line); frames.push(f);
  if (f.type === 'extension_error') failure = Error(JSON.stringify(f));
  if (f.type === 'extension_ui_request' && f.method === 'select' && f.title.startsWith('Allow tool:'))
   send({type:'extension_ui_response',id:f.id,value:deny?'Deny':f.options[0]});
  events.emit('change');
 });
 async function until(predicate, from = 0) {
  const signal = AbortSignal.timeout(20000);
  while (!failure && !frames.some((frame,i) => i >= from && predicate(frame))) {
   try { await once(events,'change',{signal}); }
   catch { throw Error(`Timeout: ${predicate}; workers: ${[...workers]}; ${stderr}; ${frames.slice(-6).map(f => JSON.stringify(f).slice(0,400)).join('; ')}`); }
  }
  if (failure) throw failure;
 }
 await until(f => f.type === 'ready');
 async function rpc(type,args={},ok=true) {
  const id = 'rpc'+frames.length;
  send({type,id,...args});
  const reply = f => f.type === 'response' && f.id === id;
  await until(reply);
  const response = frames.find(reply);
  assert.equal(response.success,ok,response.error);
  return response.data;
 }
 await rpc('negotiate_protocol',{protocolVersion:2});
 await rpc('set_subagent_subscription',{level:'progress'});
 await rpc('set_pomp_mode',{mode:'ultra',ultraWorker:'model:local-proof/worker',ultraThinking:'high'},false);
 assert.equal((await rpc('get_state')).pompMode.mode,'normal');
 // An explicit worker level wins over the parent's task hint, but never over the operator's ceiling.
 for (const {ultraWorker,ultraThinking,expected,maxUltraWorkers} of [
  {ultraWorker:'model:local-proof/worker'},
  {ultraWorker:'agent:developer',ultraThinking:'low',expected:'low',maxUltraWorkers:1},
  {ultraWorker:`model:openai/${developerModel}`,ultraThinking:'medium',expected:'medium',maxUltraWorkers:2},
  {ultraThinking:'xhigh',expected:'high'},
 ]) {
  if (expected && !native) {
   native = true;
   await rpc('set_model',{provider:'openai',modelId:codex.id});
   const switched = await rpc('get_state');
   assert.equal(switched.model.baseUrl,address);
   assert.equal(switched.pompMode.mode,'ultra');
   assert.equal(switched.pompMode.ultraWorker,'model:local-proof/worker');
  }
  workerEffort = expected;
  prefix = `${ultraThinking ?? 'local'}-work-`;
  limit = maxUltraWorkers ?? roles.length;
  const selected = await rpc('set_pomp_mode',{mode:'ultra',ultraWorker,ultraThinking,maxUltraWorkers});
  assert.equal(selected.ultraAvailable,true);
  assert.equal(selected.ultraManaged,native ? undefined : true);
  assert.equal(selected.ultraWorker,ultraWorker);
  assert.equal(selected.ultraThinking,ultraThinking);
  for (deny of !native || ultraWorker === 'agent:developer' ? [false,true] : [false]) {
   const start = frames.length;
   dispatched = 0; waits = 0; workers.clear();
   const id = prefix+(deny ? 'deny' : 'allow');
   send({id,type:'prompt',message:'Examine the three independent modules.'});
   await until(f => f.type === 'session_settled',start);
   const observed = frames.slice(start);
   assert.ok(observed.some(f => f.type === 'prompt_result' && f.id === id && f.status === 'completed'));
   const approval = observed.findIndex(f => f.type === 'extension_ui_request' && f.title?.startsWith('Allow tool: task'));
   assert.notEqual(approval,-1);
   const delegated = f => f.type === 'pomp_mode' && f.pompMode.delegated === true;
   const beforeApproval = observed.slice(0,approval);
   assert.ok(beforeApproval.some(f => f.type === 'pomp_mode' && f.pompMode.delegated === false));
   assert.ok(!beforeApproval.some(delegated));
   assert.equal(observed.some(delegated),!deny);
   const launched = observed.filter(f => f.type === 'subagent_lifecycle' && f.payload.status === 'started');
   const active = new Set();
   let peak = 0;
   for (const f of observed) {
    if (f.type !== 'subagent_lifecycle') continue;
    if (f.payload.status === 'started') active.add(f.payload.id);
    else active.delete(f.payload.id);
    peak = Math.max(peak,active.size);
   }
   assert.equal(peak,deny ? 0 : limit,`${prefix}peak concurrent workers across task calls`);
   assert.deepEqual(launched.map(f => f.payload.agent).sort(),deny ? [] : roles.map(role => native ? 'developer' : role).sort());
   const result = (await rpc('get_state')).pompMode;
   assert.equal(result.phase,'completed');
   assert.equal(result.ultraWorker,ultraWorker);
   assert.equal(result.ultraThinking,ultraThinking);
   assert.equal(result.delegated,!deny);
   assert.equal(result.sentMode,native ? 'ultra' : undefined);
   assert.deepEqual(workers,new Set(deny ? [] : roles));
   if (!deny) {
    assert.ok(observed.some(f => f.type === 'tool_execution_end' && f.toolName === 'wait' && !f.isError));
    assert.ok(observed.some(f => f.message?.role === 'assistant' && JSON.stringify(f.message.content).includes('All results collected.')));
   }
  }
 }
});
