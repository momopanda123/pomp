// Real bundled omp task/wait, teams and POMP RPC. Both model replies and CLI completions are local fixtures.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { EventEmitter, once } from 'node:events';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import test from 'node:test';

test('ACP roles, mixed teams and Ultra workers run through native task/wait in one conversation', { timeout: 90000 }, async t => {
  const version = (await readFile('engines/omp/engine.props', 'utf8')).match(/<PompOmpVersion>([^<]+)/)[1];
  const root = await mkdtemp(join(tmpdir(), 'pomp-worker-'));
  const env = Object.fromEntries(['PATH','SystemRoot','ComSpec','PATHEXT','TEMP','TMP'].filter(k => process.env[k]).map(k => [k, process.env[k]]));
  for (const [key, dir] of Object.entries({HOME:'home',USERPROFILE:'home',LOCALAPPDATA:'local',APPDATA:'app',XDG_DATA_HOME:'data',XDG_CONFIG_HOME:'config',XDG_CACHE_HOME:'cache',XDG_STATE_HOME:'state',OMP_AGENT_DIR:'agent',PI_CODING_AGENT_DIR:'agent',PI_NATIVE_CACHE_DIR:'native',POMP_STATE_DIR:'pomp'})) {
    env[key] = join(root, dir); await mkdir(env[key], {recursive:true});
  }
  const cwd = join(root,'workspace'), project = join(cwd,'.pomp');
  for (const dir of ['agents','teams']) await mkdir(join(project,dir), {recursive:true});
  const role = (name, model, tools='') => writeFile(join(project,'agents',`${name}.md`),
    `---\nname: ${name}\ndescription: ${name} specialist\nmodel: ${model}\n${tools}---\nSESSION_ROLE_${name}\n`);
  await role('research','antigravity-acp/flash');
  await role('restricted','antigravity-acp/flash','tools: read\n');
  await role('native','local-proof/local-test','tools: read\n');
  await writeFile(join(project,'teams','mixed.json'), JSON.stringify({id:'mixed',title:'Mixed',mode:'parallel',membersOnly:true,members:['research','native']}));
  const frames = [], events = new EventEmitter();
  let scenario, next = 0, turns = 0, serial = 0, error = '', closed = false;
  const workerRequests = new Map();
  const server = createServer(async (req,res) => {
    if (req.url === '/v1/models') return res.end(JSON.stringify({data:['local-test','worker-a','worker-b'].map(id=>({id,context_length:128000,max_output_tokens:4096}))}));
    if (req.method !== 'POST' || req.url !== '/v1/chat/completions') return res.writeHead(404).end();
    let raw = ''; for await (const chunk of req) raw += chunk;
    const {tools,messages,model} = JSON.parse(raw);
    const system = JSON.stringify(messages.filter(m => ['developer','system'].includes(m.role)));
    res.writeHead(200,{'content-type':'text/event-stream'});
    const send = (delta, finish_reason=null) => res.write(`data: ${JSON.stringify({id:'local',object:'chat.completion.chunk',model:'local-test',choices:[{index:0,delta,finish_reason}]})}\n\n`);
    const end = why => { send({},why); res.end('data: [DONE]\n\n'); };
    const plain = content => { send({role:'assistant',content}); end('stop'); };
    const call = (name,args) => { send({role:'assistant',tool_calls:[{index:0,id:'call'+ ++serial,type:'function',function:{name,arguments:JSON.stringify(args)}}]}); end('tool_calls'); };
    if (scenario==='rotate' && system.includes('SESSION_ROLE_native')) {
      const name = /Inspect (One|Two|Three) files/.exec(JSON.stringify(messages.filter(m=>m.role==='user')))?.[1];
      if (name) workerRequests.set(name,model);
      return plain('Worker '+name);
    }
    if (system.includes('SESSION_ROLE_native')) return plain('Native member report');
    const names = tools?.map(tool=>tool.function?.name) ?? [];
    if (scenario==='pomp' && names.length && messages.some(m=>m.role==='user' && JSON.stringify(m.content).includes('Inspect Check files')))
      return plain(`RESULT pomp ${model} ${names.includes('write') ? 'writable' : 'restricted'}`);
    if (!names.includes('task')) return plain('Metadata');
    if (names.includes('pomp_acp_worker') || system.includes('SESSION_ROLE_research')) error += 'ACP exposed as a model tool or delegated to a native provider.';
    const task = (name,agent) => ({name,agent,task:`Inspect ${name} files`,solutionSpace:'Report the affected file.'});
    if (turns++ === 0) {
      const tasks = scenario === 'parallel' ? [task('Alpha'),task('Beta','developer')] :
        scenario === 'rotate' ? [task('One','native'),task('Two','native'),task('Three','native')] :
        scenario === 'different' ? [task('Alpha'),task('Beta','developer')] :
        scenario === 'removed' ? [task('Explicit','pomp'),task('Implicit')] :
        scenario === 'pomp' || scenario === 'override' ? [task('Check','pomp')] :
        [task('Review',scenario==='role' || scenario==='selected' ? 'research' : undefined)];
      return call('task',{context:'Check compatibility',tasks});
    }
    if (scenario !== 'removed' && turns === 2 && !raw.includes(`RESULT ${scenario}`)) return call('wait',{});
    return plain('Completed '+scenario);
  });
  server.listen(0,'127.0.0.1'); await once(server,'listening');
  Object.assign(env,{OMP_SKIP_SETUP:'1',PI_NO_TITLE:'1',PI_AUTO_QA:'0',PI_AUTO_QA_PUSH:'0',POMP_HOST:'1',POMP_ACP_WORKERS:'1',POMP_VERIFY_GATE:'0',
    POMP_LOCAL_MODELS:JSON.stringify([{id:'local-proof',name:'Local proof',address:`http://127.0.0.1:${server.address().port}/v1`}]),
    HTTPS_PROXY:'http://127.0.0.1:1',HTTP_PROXY:'http://127.0.0.1:1',NO_PROXY:'localhost,127.0.0.1'});
  const child = spawn(process.env.POMP_TEST_ENGINE ?? resolve('artifacts/engines/omp',version,'omp.exe'),
    ['--mode','rpc-ui','--offline','--cwd',cwd,'--session-dir',join(root,'sessions'),'--no-extensions','--no-skills','--no-rules','--no-context-files',
      '--approval-mode','always-ask','--tools','read,write,task,wait','--plugin-dir',project,'-e',resolve('src/Pomp.OmpExtension'),'--model','local-proof/local-test'],
    {cwd,env,windowsHide:true});
  const done = once(child,'close');
  t.after(async()=>{child.stdin.end(); const timer=setTimeout(()=>child.kill(),2000); try{await done;} finally {
    clearTimeout(timer); server.closeAllConnections(); await new Promise(resolve=>server.close(resolve)); await rm(root,{recursive:true,force:true,maxRetries:5});
  }});
  const send = frame => child.stdin.write(JSON.stringify(frame)+'\n');
  child.on('close',()=>{closed=true;events.emit('change');});
  child.stderr.on('data',buf=>error=(error+buf).slice(-1500));
  createInterface({input:child.stdout}).on('line',line=>{
    const frame = JSON.parse(line); frames.push(frame);
    if (frame.type==='extension_ui_request' && frame.method==='select' && frame.title.startsWith('Allow tool:'))
      send({type:'extension_ui_response',id:frame.id,value:frame.options[0]});
    events.emit('change');
  });
  const trace = () => `${scenario}: ${error}\n`+frames.filter(f=>['response','notice','extension_error','prompt_result','tool_execution_end','host_tool_call','host_tool_cancel','subagent_lifecycle'].includes(f.type)).slice(-12).map(f=>JSON.stringify(f).slice(0,700)).join('\n');
  async function until(pred) {
    const signal = AbortSignal.timeout(next ? 12000 : 30000);
    while (!pred()) { assert.ok(!closed,trace()); try { await once(events,'change',{signal}); } catch { assert.fail(trace()); } }
  }
  const rpc = async (type,args={},success=true) => {
    const id='cmd'+ ++next; send({type,id,...args});
    const response = () => frames.find(f=>f.type==='response' && f.id===id);
    await until(response); assert.equal(response().success,success,trace()); return response().data;
  };
  await until(()=>frames.some(f=>f.type==='ready'));
  await rpc('negotiate_protocol',{protocolVersion:2}); await rpc('set_subagent_subscription',{level:'progress'});
  const initial = await rpc('get_state');
  const run = async (name,model,worker,expected=1) => {
    scenario=name; turns=0;
    if (worker) await rpc('set_pomp_mode',{mode:'ultra',ultraWorker:worker});
    const at=frames.length, id='turn-'+name;
    const group = type=>frames.slice(at).filter(f=>f.type===type);
    const calls = ()=>group('host_tool_call').filter(f=>f.toolName==='pomp_acp_worker');
    const ended = ()=>group('prompt_result').some(f=>f.id===id);
    send({type:'prompt',id,message:name==='mixed' ? '/pomp-team mixed --new Review the files' : `Use delegated tasks for ${name}`});
    if (expected) await until(()=>calls().length>=expected || ended());
    assert.equal(calls().length,expected,trace());
    assert.equal(new Set(calls().map(c=>c.arguments.workerId)).size,expected);
    for (const {arguments:a} of calls()) {
      assert.equal(a.sessionId,initial.sessionId);
      if (name==='different') {
        const first = a.task.includes('Inspect Alpha files');
        assert.equal(a.model,first ? 'antigravity-acp/flash' : 'antigravity-acp/pro');
        assert.equal(a.thinking,first ? 'low' : 'high');
      } else assert.equal(a.model,'antigravity-acp/'+model);
      assert.ok(a.task?.trim()); assert.ok(a.workerId);
      if (name==='role' || name==='mixed' || name==='selected') assert.equal(a.agent,'research');
      if (name==='override') assert.equal(a.agent,'pomp');
      if (name!=='mixed') assert.match(a.task,/Check compatibility/);
    }
    if (name==='cancel') {
      const job = group('subagent_lifecycle').find(f=>f.payload.status==='started');
      assert.ok(job,trace());
      const cancelled = await rpc('cancel_subagent',{subagentId:job.payload.id});
      assert.equal(cancelled.cancelled,true,trace());
      await until(()=>group('host_tool_cancel').some(f=>f.targetId===calls()[0].id));
    } else {
      for (const call of calls().reverse()) send({type:'host_tool_result',id:call.id,result:{content:[{type:'text',text:`RESULT ${name} ${call.arguments.workerId}`}]}});
    }
    await until(()=>ended() && group('session_settled').length>0);
    const delivered = JSON.stringify(group('message_end').map(f=>f.message).filter(m=>m.role==='toolResult' || m.customType==='async-result'));
    if (name!=='cancel') for (const call of calls()) assert.ok(delivered.includes(`RESULT ${name} ${call.arguments.workerId}`),trace());
    if (name==='mixed') assert.match(delivered,/Native member report/);
    if (name==='pomp') {
      assert.ok(group('subagent_lifecycle').some(f=>f.payload.status==='started' && f.payload.agent==='pomp'),trace());
      assert.match(delivered,/RESULT pomp local-test writable/);
    }
    if (name==='removed') {
      const failed = group('tool_execution_end').find(f=>f.toolName==='task');
      assert.ok(failed?.isError,trace());
      assert.match(failed.result.content[0].text,/Unknown agent "pomp"/);
      assert.match(failed.result.content[0].text,/Unknown agent "task"/);
      assert.ok(!group('subagent_lifecycle').some(f=>f.payload.status==='started' && f.payload.parentToolCallId===failed.toolCallId),trace());
    }
    const state=await rpc('get_state');
    assert.equal(state.sessionId,initial.sessionId); assert.equal(state.model.id,initial.model.id); assert.equal(calls().length,expected);
    assert.doesNotMatch(error,/ACP exposed/);
    if (worker) await rpc('set_pomp_mode',{mode:'normal'});
  };
  await run('role','flash');
  await run('mixed','flash');
  await rpc('set_pomp_mode',{mode:'ultra',ultraWorker:'agent:restricted'},false);
  await rpc('set_pomp_mode',{mode:'ultra',ultraWorker:'model:antigravity-acp/*'},false);
  await run('selected','flash','agent:research');
  await run('parallel','pro','model:antigravity-acp/pro',2);
  await run('cancel','pro','model:antigravity-acp/pro');
  await rpc('set_pomp_mode',{mode:'ultra',ultraWorkers:[{worker:'model:local-proof/worker-a'},{worker:'model:local-proof/worker-b'}]});
  await run('rotate',undefined,undefined,0);
  assert.deepEqual(Object.fromEntries(workerRequests),{One:'worker-a',Two:'worker-b',Three:'worker-a'},trace());
  await rpc('set_pomp_mode',{mode:'ultra',ultraWorkers:[{worker:'model:antigravity-acp/flash',thinking:'low'},{worker:'model:antigravity-acp/pro',thinking:'high'}]});
  await run('different',undefined,undefined,2);
  await rpc('set_pomp_mode',{mode:'normal'});
  // Keep the original task menu alive while deleting both an explicit role and the implicit default.
  await run('pomp',undefined,undefined,0);
  const switches = join(env.USERPROFILE,'.omp','agent','agents','.disabled');
  await mkdir(switches,{recursive:true});
  for (const name of ['pomp','task']) await writeFile(join(switches,name+'.off'),'');
  await rpc('set_pomp_mode',{mode:'ultra',ultraWorker:'agent:pomp'},false);
  await run('removed',undefined,undefined,0);
  await role('pomp','antigravity-acp/flash');
  await run('override','flash');
  await rm(join(project,'agents','pomp.md'));
  await rpc('set_pomp_mode',{mode:'ultra',ultraWorker:'agent:pomp'},false);
});
