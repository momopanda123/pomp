// node --test tests/reasoning-engine.mjs — packaged RPC host, POMP extension and provider adapters. No account.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { EventEmitter, once } from 'node:events';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import test from 'node:test';

const model = 'gpt-6.3-astra';
// GPT-6 can keep the original effort on the envelope and change it in the input.
const sentEffort = body => body.input?.findLast(item=>item.type==='configuration_update')?.reasoning?.effort ?? body.reasoning?.effort;
const claudeEffort = body => body.messages.findLast(msg=>msg.output_config?.effort)?.output_config.effort ?? body.output_config?.effort;
// GPT-6.2+ on Responses carries the system prompt as a leading developer input item (omp 19.6), older envelopes as `instructions`.
const systemText = body => body.instructions ?? JSON.stringify((body.input ?? []).filter(item => item.role === 'developer' || item.role === 'system'));
function answerOpenAI(res, seq, model, scenario, text = 'loopback reply') {
  res.writeHead(200, { 'content-type': 'text/event-stream' });
  let index = 0;
  const emit = (type, data) => res.write(`event: ${type}\ndata: ${JSON.stringify({type, sequence_number:index++, ...data})}\n\n`);
  const output = [], id = 'msg_' + seq;
  const base = { id:'resp_' + seq, object:'response', created_at:Math.floor(Date.now()/1000), model };
  emit('response.created', {response:{...base,status:'in_progress',output}});
  if (scenario === 'hold') return;
  const item = (data, initial = data) => {
    emit('response.output_item.added', {output_index:output.length,item:initial});
    emit('response.output_item.done', {output_index:output.length,item:data});
    output.push(data);
  };
  if (scenario === 'expire' || scenario === 'timed') {
    item({type:'reasoning_deadline',id:'deadline_'+seq,reason:'activated',deadline:new Date(Date.now() + (scenario === 'expire' ? 100 : 30000)).toISOString()});
    if (scenario === 'expire') return;
  }
  const part = {type:'output_text', text, annotations:[]};
  const msg = {id,type:'message',role:'assistant',status:'in_progress',content:[]};
  const ref = {output_index:output.length, item_id:id, content_index:0};
  emit('response.output_item.added',{output_index:output.length,item:msg});
  emit('response.content_part.added',{...ref,part:{...part,text:''}});
  emit('response.output_text.delta',{...ref,delta:text}); emit('response.output_text.done',{...ref,text});
  emit('response.content_part.done',{...ref,part});
  const done = {...msg,status:'completed',content:[part]};
  emit('response.output_item.done',{output_index:output.length,item:done}); output.push(done);
  emit('response.completed',{response:{...base,status:'completed',output,usage:{input_tokens:10,output_tokens:2,total_tokens:12},
    ...(scenario === 'fast' ? {service_tier:'default'} : {})}});
  res.end();
}

function answerClaude(res, seq, model, scenario) {
  res.writeHead(200, { 'content-type': 'text/event-stream' });
  const emit = (type, data) => res.write(`event: ${type}\ndata: ${JSON.stringify({type,...data})}\n\n`);
  emit('message_start',{message:{id:`msg_${seq}`,type:'message',role:'assistant',model,content:[],
    stop_reason:null,stop_sequence:null,usage:{input_tokens:10,output_tokens:0}}});
  const tool = scenario === 'clock' || scenario === 'sleep';
  if (tool) {
    const name = scenario === 'clock' ? 'current_time' : 'sleep';
    emit('content_block_start',{index:0,content_block:{type:'tool_use',id:`toolu_${seq}`,name,input:{}}});
    const input = name === 'sleep' ? {duration_ms:60000} : {};
    emit('content_block_delta',{index:0,delta:{type:'input_json_delta',partial_json:JSON.stringify(input)}});
  } else {
    emit('content_block_start',{index:0,content_block:{type:'text',text:''}});
    emit('content_block_delta',{index:0,delta:{type:'text_delta',text:'loopback reply'}});
  }
  emit('content_block_stop',{index:0});
  emit('message_delta',{delta:{stop_reason:tool ? 'tool_use' : 'end_turn',stop_sequence:null},
    usage:{input_tokens:10,output_tokens:2}});
  emit('message_stop',{});
  res.end();
}

const gemini = 'gemini-2.5-flash';
function answerGemini(res) {
  res.writeHead(200, { 'content-type': 'text/event-stream' });
  res.end(`data: ${JSON.stringify({ candidates:[{content:{role:'model',parts:[{text:'loopback reply'}]},finishReason:'STOP'}],
    usageMetadata:{promptTokenCount:10,candidatesTokenCount:2,totalTokenCount:12} })}\n\n`);
}

test('Astra Fast, Ultra and Persistent; managed Ultra and Persistent on Terra, Claude and Gemini', {timeout:60000}, async t => {
  const version = (await readFile('engines/omp/engine.props','utf8')).match(/<PompOmpVersion>([^<]+)/)[1];
  const exe = process.env.POMP_TEST_ENGINE ?? resolve('artifacts/engines/omp',version,'omp.exe');
  const root = await mkdtemp(join(tmpdir(),'pomp-mode-rpc-'));
  const env = Object.fromEntries(['PATH','SystemRoot','ComSpec','PATHEXT','TEMP','TMP'].filter(k=>process.env[k]).map(k=>[k,process.env[k]]));
  for (const [key,folder] of Object.entries({ HOME:'home',USERPROFILE:'home',LOCALAPPDATA:'local',APPDATA:'app',XDG_DATA_HOME:'data',XDG_CONFIG_HOME:'config',XDG_CACHE_HOME:'cache',XDG_STATE_HOME:'state',OMP_AGENT_DIR:'agent',PI_CODING_AGENT_DIR:'agent',PI_NATIVE_CACHE_DIR:'native',POMP_STATE_DIR:'pomp' })) {
    env[key] = join(root,folder); await mkdir(env[key],{recursive:true});
  }
  const frames = [], calls = [], judgments = [], events = new EventEmitter();
  let scenario, start, next = 0, reason = '', ended = false;
  const server = createServer(async (req,res) => {
    const path = req.url.split('?')[0];
    const answer = path === '/v1/messages' ? answerClaude : path === '/v1/responses' ? answerOpenAI
      : path === `/v1beta/models/${gemini}:streamGenerateContent` ? answerGemini : undefined;
    if (req.method !== 'POST' || !answer) return res.writeHead(404).end();
    let raw = ''; for await (const chunk of req) raw += chunk;
    const body = JSON.parse(raw);
    // The real auto-thinking judge sends a tool-free request for the current turn only.
    if (answer === answerOpenAI && !body.tools?.length) {
      const verdict = raw.match(/case variable-(low|high)/)?.[1];
      if (verdict) {
        judgments.push(verdict);
        return answerOpenAI(res,`judge_${judgments.length}`,body.model,'judge',verdict);
      }
    }
    if (!body.tools?.length || body.max_tokens === 0) return answer(res,'side',body.model,'metadata');
    // Only the first request of a turn can ask for a tool. Its continuation must finish the turn.
    const step = calls.length === start ? scenario : 'reply';
    calls.push(body); answer(res,calls.length,body.model,step); events.emit('change');
  });
  server.listen(0,'127.0.0.1'); await once(server,'listening');
  const origin = `http://127.0.0.1:${server.address().port}`, url = `${origin}/v1`;
  await writeFile(join(env.OMP_AGENT_DIR,'models.yml'), `providers:\n  openai:\n    baseUrl: ${url}\n  anthropic:\n    baseUrl: ${origin}\n  google:\n    baseUrl: ${origin}/v1beta\n`);
  const config = join(root,'settings.yml');
  await writeFile(config, 'modelRoles:\n  judge: openai/gpt-5.6-terra\ntools:\n  commands: false\nmcp:\n  shared: false\nbrowser:\n  enabled: false\nproviders:\n  openaiResponsesWebsockets: false\n');
  Object.assign(env,{POMP_HOST:'1',OMP_SKIP_SETUP:'1',PI_AUTO_QA:'0',PI_AUTO_QA_PUSH:'0',PI_NO_TITLE:'1',POMP_VERIFY_GATE:'0',OPENAI_API_KEY:'local-only',
    ANTHROPIC_API_KEY:'local-only',GEMINI_API_KEY:'local-only',OMP_DAEMON_IDLE_GRACE_MS:'500',HTTPS_PROXY:'http://127.0.0.1:1',HTTP_PROXY:'http://127.0.0.1:1',NO_PROXY:'127.0.0.1,localhost'});
  const child = spawn(exe, ['--mode','rpc-ui','--no-session','--offline','--no-extensions','--no-context-files','--no-rules','--no-skills',
    '--config',config,'-e',resolve('src/Pomp.OmpExtension'),'--model',`openai/${model}`],{cwd:root,env,windowsHide:true});
  const closed = once(child,'close');
  t.after(async () => {
    child.stdin.end(); const timer = setTimeout(()=>child.kill(),2000);
    try { await closed; } finally {
      clearTimeout(timer); server.closeAllConnections(); await new Promise(done=>server.close(done));
      await rm(root,{recursive:true,force:true,maxRetries:5});
    }
  });
  child.stderr.on('data',buf=>reason=(reason+buf).slice(-1000));
  child.once('close',()=>{ ended = true; events.emit('change'); });
  createInterface({input:child.stdout}).on('line',line=>{
    const f = JSON.parse(line); frames.push(f); events.emit('change');
    if (f.type === 'extension_error' || f.type === 'prompt_result' && f.error) reason += JSON.stringify(f).slice(0,500);
  });
  const trace = () => `${scenario}: ${reason} ${frames.filter(f=>['pomp_mode','prompt_result','response','notice'].includes(f.type)).slice(-5).map(f=>JSON.stringify(f).slice(0,550)).join('\n')}`;
  const wait = async predicate => {
    const signal = AbortSignal.timeout(next === 0 ? 35000 : 12000);
    while (!predicate()) {
      assert.ok(!ended, trace());
      try { await once(events,'change',{signal}); } catch { assert.fail(trace()); }
    }
  };
  const rpc = async (type,args={},ok=true) => {
    const id = String(++next);
    child.stdin.write(JSON.stringify({type,id,...args})+'\n');
    const match = () => frames.find(f=>f.id===id && f.type==='response');
    await wait(match); assert.equal(match().success,ok,trace()); return match().data;
  };
  const state = async () => (await rpc('get_state')).pompMode;
  const select = (mode,options={},ok=true) => rpc('set_pomp_mode',{mode,...options},ok);
  const turn = async (name,phase='completed') => {
    const at = frames.length;
    const sawPhase = value => frames.some((f,i)=>i>=at && f.type==='pomp_mode' && f.pompMode.phase===value && f.sessionId===initial.sessionId);
    const settled = () => frames.some((f,i)=>i>=at && f.type==='session_settled');
    scenario = name; start = calls.length;
    await rpc('prompt',{message:`case ${name}`});
    if (name === 'hold' || name === 'sleep') {
      if (name === 'sleep') {
        await wait(()=>sawPhase('resting') || settled());
        assert.ok(sawPhase('resting'),trace());
      } else await wait(()=>calls.length > start);
      await select('normal',{},false); await rpc('abort');
    }
    await wait(settled);
    assert.equal(calls.length,start+(name === 'clock' ? 2 : 1),trace());
    const result = await state();
    if (phase !== null) {
      assert.equal(result.phase,phase,trace());
      assert.ok(sawPhase(phase),trace());
    }
    return result;
  };
  const managedUltra = async (name, available, sentMode) => {
    assert.equal(available.ultraAvailable,true);
    assert.equal(available.ultraManaged,true);
    await select('ultra');
    const result = await turn(`${name}-ultra`);
    assert.equal(result.mode,'ultra');
    assert.equal(result.ultraManaged,true);
    assert.equal(result.sentMode,sentMode);
    assert.equal(result.delegated,false);
    return calls.at(-1);
  };
  await wait(()=>frames.some(f=>f.type==='ready')); await rpc('negotiate_protocol',{protocolVersion:2});
  const initial = await rpc('get_state');
  assert.equal(initial.model.id,model); assert.equal(initial.model.baseUrl,url);
  assert.deepEqual(initial.pompMode,{mode:'normal',phase:'ready',persistentAvailable:true,ultraAvailable:true});
  for (const options of [{maxMinutes:0},{maxMinutes:43201},{tokenLimit:-1},{restoreMode:'ultra'}]) await select('persistent',options,false);
  for (const mode of ['normal','ultra']) await select(mode,{persistentThinking:'high'},false);
  for (const maxUltraWorkers of [0,17,1.5,null,'2']) await select('ultra',{maxUltraWorkers},false);
  await select('ultra',{maxUltraWorkers:1,ultraWorkers:[{},{}]},false);
  await select('persistent',{maxUltraWorkers:2},false);
  for (const persistentThinking of ['inherit','extreme','',null,42]) await select('persistent',{persistentThinking},false);
  assert.deepEqual(await state(),initial.pompMode);
  await rpc('set_thinking_level',{level:'medium'}); await rpc('set_fast_mode',{enabled:true});
  const fast = await turn('fast'); assert.equal(calls.at(-1).service_tier,'priority');
  assert.equal(fast.sentTier,'priority'); assert.equal(fast.responseTier,'default'); assert.equal(fast.tokens,12);
  await rpc('set_fast_mode',{enabled:false}); const off = await turn('off');
  assert.equal(calls.at(-1).service_tier,undefined); assert.equal(off.sentTier,undefined); assert.equal(off.responseTier,undefined);
  await select('ultra'); await rpc('set_thinking_level',{level:'low'});
  assert.equal((await rpc('get_state')).configuredThinkingLevel,'low');
  const ultra = await turn('ultra'); const req = calls.at(-1);
  assert.equal(ultra.sentMode,'ultra'); assert.equal(ultra.effort,'max'); assert.equal(req.reasoning.effort,'max');
  assert.equal(ultra.delegated,false); assert.match(JSON.stringify(req),/Ultra: automatically delegate/);
  assert.ok(['task','wait'].every(key=>req.tools.some(tool=>tool.name===key)));
  const beforeSelection = calls.length;
  const catalog = (await rpc('get_available_models')).models;
  const terraModel = catalog.find(m=>m.provider==='openai' && m.id==='gpt-5.6-terra');
  assert.ok(terraModel.reasoning && terraModel.thinking.efforts.includes('medium'));
  const direct = 'model:openai/'+terraModel.id;
  assert.equal((await select('ultra',{ultraWorker:direct,ultraThinking:'off'})).ultraThinking,'off');
  const worker = 'agent:developer';
  assert.equal((await select('ultra',{ultraWorker:worker,ultraThinking:'low'})).ultraWorker,worker);
  for (const mode of ['normal','persistent']) await select(mode,{ultraThinking:'high'},false);
  for (const ultraThinking of ['auto','ultra','extreme','']) await select('ultra',{ultraThinking},false);
  const unsupported = ['minimal','low','medium','high','xhigh','max'].find(level=>!terraModel.thinking.efforts.includes(level));
  if (unsupported) await select('ultra',{ultraWorker:direct,ultraThinking:unsupported},false);
  assert.equal((await state()).ultraThinking,'low');
  for (const ultraWorker of ['agent:no-such-pomp-role','model:openai/no-such-pomp-model','model:openai/*','model:missing-provider']) {
    await select('ultra',{ultraWorker},false);
    assert.equal((await state()).ultraWorker,worker);
  }
  assert.equal(calls.length,beforeSelection);
  const adaptive = await select('persistent',{maxMinutes:1,restoreMode:'ultra',persistentThinking:'auto'});
  assert.equal(adaptive.persistentThinking,'auto'); assert.equal(adaptive.persistentManaged,undefined);
  await rpc('set_thinking_level',{level:'high'},false);
  await rpc('goal',{op:'create',objective:'do not run'},false);
  const timed = await turn('timed'); const body = calls.at(-1);
  assert.equal(timed.mode,'ultra'); assert.equal(timed.sentMode,'persistent'); assert.equal(timed.effort,undefined);
  assert.equal(timed.ultraWorker,worker);
  assert.equal(timed.ultraThinking,'low');
  assert.equal(timed.persistentThinking,undefined);
  assert.doesNotMatch(systemText(body),/Ultra: automatically delegate/);
  assert.deepEqual(body.reasoning,{experimental:{persistent:{deadline:'24h'}}});
  assert.ok(body.tools.some(t=>t.type==='clock')); assert.equal(body.store,false); assert.ok(body.include.includes('reasoning.encrypted_content'));
  assert.ok(timed.deadline > timed.startedAt && timed.deadline - timed.startedAt < 45000);
  await select('persistent',{maxMinutes:1,restoreMode:'ultra'});
  const cancelled = await turn('hold','cancelled');
  assert.equal(cancelled.mode,'ultra'); assert.equal(cancelled.ultraWorker,worker);
  assert.equal(cancelled.ultraThinking,'low');
  const automatic = await select('ultra');
  assert.equal(automatic.ultraWorker,undefined); assert.equal(automatic.ultraThinking,undefined);
  await select('ultra',{ultraWorker:worker,ultraThinking:'high'});
  const normal = await select('normal');
  assert.equal(normal.ultraWorker,undefined); assert.equal(normal.ultraThinking,undefined);
  assert.equal((await rpc('get_state')).thinkingLevel,'low');
  const workers = [{ worker: direct, thinking: 'medium' }, { worker, thinking: 'low' }];
  await select('ultra',{maxUltraWorkers:16,ultraWorkers:workers});
  await select('ultra',{ultraWorkers:[workers[0],{worker:'model:openai/not-available'}]},false);
  await rpc('set_model',{provider:'openai',modelId:terraModel.id});
  assert.deepEqual((await state()).ultraWorkers,workers);
  assert.equal((await state()).mode,'ultra');
  await rpc('set_model',{provider:'openai',modelId:model});
  assert.deepEqual((await state()).ultraWorkers,workers);
  await select('normal');
  await rpc('set_thinking_level',{level:'medium'});
  const clockNames = ['current_time','sleep'];
  await rpc('set_fast_mode',{enabled:true});
  const fixed = await select('persistent',{persistentThinking:'high',restoreMode:'normal',maxMinutes:1});
  assert.equal(fixed.persistentThinking,'high'); assert.equal(fixed.persistentManaged,true);
  await rpc('set_thinking_level',{level:'low'},false);
  const restored = await turn('astra-fixed'), astra = calls.at(-1);
  assert.equal(restored.mode,'normal'); assert.equal(restored.persistentThinking,undefined);
  assert.equal(restored.persistentManaged,undefined); assert.equal(restored.sentMode,'normal');
  assert.equal(restored.effort,'high'); assert.equal(sentEffort(astra),'high');
  assert.equal(astra.service_tier,'priority'); assert.equal(astra.reasoning.experimental,undefined);
  assert.ok(!astra.tools.some(t=>t.type==='clock'));
  for (const name of clockNames) assert.ok(astra.tools.some(t=>t.name===name));
  assert.match(systemText(astra),/Persistent \(POMP\)/);
  await rpc('set_fast_mode',{enabled:false});
  await turn('astra-restored');
  assert.equal(sentEffort(calls.at(-1)),'medium');
  assert.ok(!calls.at(-1).tools.some(t=>clockNames.includes(t.name) || t.type==='clock'));
  await select('persistent',{maxMinutes:1440,tokenLimit:8});
  assert.equal((await turn('cap','limited')).tokens,12);
  const cutoff = calls.length;
  await rpc('prompt',{message:'must not renew'},false);
  assert.match(frames.find(f=>f.type==='response' && f.id===String(next)).error,/limit reached/);
  assert.equal(calls.length,cutoff); assert.equal((await state()).phase,'limited');
  await select('normal'); await select('persistent',{maxMinutes:1}); await turn('expire','expired');
  await rpc('set_model',{provider:'openai',modelId:'gpt-5.6-terra'});
  const changed = await state(); assert.equal(changed.mode,'normal'); assert.equal(changed.sentMode,undefined);
  assert.equal(changed.persistentAvailable,true);
  await rpc('set_thinking_level',{level:'medium'});
  const terraUltra = await managedUltra('terra',changed,'normal');
  assert.equal(terraUltra.model,'gpt-5.6-terra');
  assert.equal(terraUltra.reasoning.effort,'medium');
  assert.equal(terraUltra.reasoning.experimental,undefined);
  assert.match(systemText(terraUltra),/Ultra: automatically delegate/);
  await select('persistent',{maxMinutes:1});
  const terra = await turn('terra'), responses = calls.at(-1);
  assert.equal(terra.tokens,12);
  assert.equal(terra.persistentManaged,true); assert.equal(terra.sentMode,'normal');
  assert.equal(responses.model,'gpt-5.6-terra');
  assert.equal(responses.reasoning.effort,'medium');
  assert.equal(responses.reasoning.experimental,undefined);
  assert.ok(!responses.tools.some(t=>t.type==='clock'));
  for (const name of clockNames) assert.ok(responses.tools.some(t=>t.name===name && t.type==='function' && t.parameters.type==='object'));
  assert.match(systemText(responses),/Persistent \(POMP\)/);

  const variable = await select('persistent',{persistentThinking:'auto',maxMinutes:1});
  assert.equal(variable.persistentThinking,'auto'); assert.equal(variable.persistentManaged,true);
  await rpc('cycle_thinking_level',{},false);
  if (unsupported) await select('persistent',{persistentThinking:unsupported},false);
  for (const level of ['low','high']) {
    const run = await turn(`variable-${level}`);
    assert.equal(run.persistentThinking,'auto'); assert.equal(run.effort,level);
    assert.equal(sentEffort(calls.at(-1)),level);
    const snapshot = await rpc('get_state');
    assert.equal(snapshot.configuredThinkingLevel,'medium'); assert.equal(snapshot.thinkingLevel,'medium');
  }
  assert.deepEqual(judgments,['low','high']);
  const afterAuto = await managedUltra('terra-restored',variable,'normal');
  assert.equal(sentEffort(afterAuto),'medium'); assert.equal((await state()).persistentThinking,undefined);
  await select('persistent',{persistentThinking:'low'});
  await rpc('set_thinking_level',{level:'high'},false);
  const pinned = await turn('terra-fixed');
  assert.equal(pinned.persistentThinking,'low'); assert.equal(sentEffort(calls.at(-1)),'low');
  assert.equal((await rpc('get_state')).configuredThinkingLevel,'medium');

  const claude = 'claude-sonnet-4-6';
  await rpc('set_model',{provider:'anthropic',modelId:claude});
  const switched = await rpc('get_state');
  assert.equal(switched.model.baseUrl,origin);
  assert.equal(switched.pompMode.mode,'normal'); assert.equal(switched.pompMode.phase,'ready');
  assert.equal(switched.pompMode.persistentThinking,undefined);
  assert.equal(switched.pompMode.persistentAvailable,true);
  await rpc('set_thinking_level',{level:'medium'});
  const claudeUltra = await managedUltra('claude',switched.pompMode);
  assert.equal(claudeUltra.model,claude);
  assert.equal(claudeUltra.output_config.effort,'medium');
  assert.equal(claudeUltra.reasoning,undefined);
  assert.match(JSON.stringify(claudeUltra.system),/Ultra: automatically delegate/);
  await select('normal');
  await select('persistent',{maxMinutes:1,restoreMode:'normal',persistentThinking:'high'});
  const clock = await turn('clock'), messages = calls.at(-2), continuation = calls.at(-1);
  assert.equal(clock.persistentThinking,undefined);
  assert.equal(clock.mode,'normal'); assert.equal(clock.tokens,24);
  assert.equal(clock.persistentManaged,true); assert.equal(clock.sentMode,undefined);
  assert.ok(Math.abs(clock.deadline-clock.startedAt-60000)<1000,trace());
  assert.equal(messages.model,claude);
  assert.equal(claudeEffort(messages),'high'); assert.equal(claudeEffort(continuation),'high');
  assert.equal(messages.reasoning,undefined);
  assert.ok(!messages.tools.some(t=>t.type==='clock'));
  for (const name of clockNames) assert.ok(messages.tools.some(t=>t.name===name && t.input_schema.type==='object'));
  assert.match(JSON.stringify(messages.system),/Persistent \(POMP\)/);
  const result = continuation.messages.flatMap(m=>m.content).find(block=>block.type==='tool_result' && block.tool_use_id===`toolu_${calls.length-1}`);
  assert.ok(result && !result.is_error,trace());
  assert.match(JSON.stringify(result.content),/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d UTC/);

  await select('persistent',{maxMinutes:1});
  await turn('sleep','cancelled');
  await select('persistent',{maxMinutes:1,tokenLimit:8});
  assert.equal((await turn('claude-cap','limited')).tokens,12);
  await select('normal');
  assert.equal((await turn('claude-off',null)).mode,'normal');
  assert.equal(claudeEffort(calls.at(-1)),'medium');
  assert.ok(!calls.at(-1).tools.some(t=>clockNames.includes(t.name) || t.type==='clock'));

  await rpc('set_model',{provider:'google',modelId:gemini});
  assert.equal((await rpc('get_state')).model.baseUrl,`${origin}/v1beta`);
  await select('persistent',{maxMinutes:1});
  await rpc('set_thinking_level',{level:'medium'});
  await rpc('set_fast_mode',{enabled:true});
  const google = await turn('gemini');
  assert.equal(google.persistentManaged,true); assert.equal(google.tokens,12);
  const request = calls.at(-1);
  assert.ok(request.generationConfig.thinkingConfig.thinkingBudget > 0);
  assert.equal(request.serviceTier,'priority');
  assert.equal(request.reasoning,undefined);
  assert.match(JSON.stringify(request.systemInstruction),/Persistent \(POMP\)/);
  const functions = request.tools.flatMap(t=>t.functionDeclarations ?? []);
  for (const name of clockNames) assert.ok(functions.some(fn=>fn.name===name));
  await rpc('set_fast_mode',{enabled:false});
  assert.equal((await turn('gemini-standard')).mode,'persistent');
  assert.notEqual(calls.at(-1).serviceTier,'priority');
  const googleUltra = await managedUltra('gemini',google);
  assert.deepEqual(googleUltra.generationConfig.thinkingConfig,request.generationConfig.thinkingConfig);
  assert.equal(googleUltra.reasoning,undefined);
  assert.match(JSON.stringify(googleUltra.systemInstruction),/Ultra: automatically delegate/);
  const googleTools = googleUltra.tools.flatMap(t=>t.functionDeclarations ?? []).map(fn=>fn.name);
  assert.ok(['task','wait'].every(name=>googleTools.includes(name)));
  assert.ok(!clockNames.some(name=>googleTools.includes(name)));
  const disabled = await select('persistent',{persistentThinking:'off'});
  assert.equal(disabled.persistentThinking,'off');
  await turn('gemini-fixed-off');
  assert.equal(calls.at(-1).generationConfig.thinkingConfig.thinkingBudget,0);
  assert.equal((await rpc('get_state')).configuredThinkingLevel,'medium');
  // 30*24h (43200 min) is the maximum Persistent budget and must not overflow setTimeout's 32-bit limit.
  await select('persistent',{maxMinutes:43201},false);
  const thirtyDays = await select('persistent',{maxMinutes:43200});
  assert.equal(thirtyDays.mode,'persistent');
  const longRun = await turn('thirty-day-persistent');
  assert.equal(longRun.mode,'persistent');
  assert.notEqual(longRun.phase,'expired');
  assert.ok(Math.abs(longRun.deadline - longRun.startedAt - 43200 * 60000) < 5000, trace());

  assert.equal((await rpc('new_session')).cancelled,false);
  const fresh = await rpc('get_state');
  assert.notEqual(fresh.sessionId,initial.sessionId);
  assert.equal(fresh.pompMode.mode,'normal'); assert.equal(fresh.pompMode.persistentThinking,undefined);

  await rpc('set_model',{provider:'openai',modelId:'gpt-4.1'});
  const legacy = await select('persistent');
  assert.equal(legacy.persistentManaged,true); assert.equal(legacy.persistentThinking,undefined);
  for (const persistentThinking of ['auto','off','medium']) await select('persistent',{persistentThinking},false);
  assert.deepEqual(await state(),legacy);
});
