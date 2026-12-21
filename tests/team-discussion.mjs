// node --test tests/team-discussion.mjs — real OMP task sessions and IRC; only the model endpoint is local/scripted.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawn, execFileSync } from 'node:child_process';
import { createServer } from 'node:http';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { once, EventEmitter } from 'node:events';
import { createInterface } from 'node:readline';
import { createTeamRound } from '../src/Pomp.OmpExtension/lib/team-round.ts';

test('a shared pipeline waits for terminal task results rather than peer messages', () => {
  const warnings = [];
  const route = createTeamRound({members:['maker','checker','finisher'],mode:'pipeline',isolated:true,
    workspaceId:'a'.repeat(32),continuing:new Map(),batch:true,steps:false,context:'Context',assignment:'Request',
    warn: roles=>warnings.push(...roles)});
  const messages = [];
  const next = () => route.next(messages, () => undefined);
  const [maker] = next();
  messages.push(
    {role:'toolResult',toolName:'task',toolCallId:maker.id,details:{progress:[{agent:'maker',id:'maker-job',status:'running'}]}},
    {role:'custom',customType:'irc:incoming',details:{from:'maker-job',message:'Early message; writes in progress.'}},
  );
  const [awaitMaker] = next();
  assert.equal(awaitMaker.name,'wait');
  messages.push({role:'toolResult',toolName:'wait',toolCallId:awaitMaker.id,details:{jobs:[
    {id:'maker-job',type:'task',status:'completed',resultText:'Maker settled.'},
  ]}});
  const [checker] = next();
  assert.equal(checker.arguments.tasks[0].agent,'checker');
  assert.match(checker.arguments.tasks[0].task,/Maker settled/);
  assert.doesNotMatch(checker.arguments.tasks[0].task,/Early message/);
  messages.push({role:'toolResult',toolName:'task',toolCallId:checker.id,isError:true});
  assert.deepEqual(next(),[]);
  assert.deepEqual(warnings,['checker','finisher']);
});

test('greeting and follow-up invoke real roles without a parent answer; a fresh denial is final', { timeout: 120000 }, async t => {
  const version = (await readFile('engines/omp/engine.props', 'utf8')).match(/<PompOmpVersion>([^<]+)/)[1];
  const dir = await mkdtemp(join(tmpdir(), 'pomp-team-'));
  const env = Object.fromEntries(['PATH','SystemRoot','ComSpec','PATHEXT','TEMP','TMP'].filter(k => process.env[k]).map(k => [k, process.env[k]]));
  for (const [key, path] of Object.entries({ HOME:'home', USERPROFILE:'home', LOCALAPPDATA:'local', APPDATA:'app', XDG_DATA_HOME:'data', XDG_CONFIG_HOME:'config', XDG_CACHE_HOME:'cache', XDG_STATE_HOME:'state', OMP_AGENT_DIR:'agent', PI_CODING_AGENT_DIR:'agent', PI_NATIVE_CACHE_DIR:'native', POMP_STATE_DIR:'pomp' })) {
    env[key] = join(dir, path); await mkdir(env[key], { recursive: true });
  }
  const cwd = join(dir, 'workspace'), project = join(cwd, '.pomp');
  for (const folder of ['agents','teams']) await mkdir(join(project, folder), {recursive: true});
  // Role bodies distinguish the actual model contexts; they are not included in the leader's team brief.
  for (const name of ['designer','auditor']) await writeFile(join(project,'agents',name+'.md'), `---\nname: ${name}\ndescription: ${name} role\ntools: read\nmodel: local-proof/local-test\n---\nSESSION_ROLE_${name.toUpperCase()}\n`);
  await writeFile(join(project,'teams','design.json'), JSON.stringify({id:'design',title:'Design',members:['designer','auditor'],mode:'lead'}));
  for (const name of ['first','second'])
    await writeFile(join(project,'agents',name+'.md'), `---\nname: ${name}\ndescription: ${name} role\nmodel: antigravity-acp/default\nblocking: ${name === 'first'}\n---\nHOST_ONLY_${name}\n`);
  await writeFile(join(project,'teams','external.json'), JSON.stringify({id:'external',title:'External',goal:'Share this context.',members:['first','second'],mode:'parallel',membersOnly:false}));
  await writeFile(join(project,'teams','mention-team.json'), JSON.stringify({id:'mention-team',title:'Mention Team',goal:'Share this context.',members:['first','second'],mentionOnlyMembers:['second'],mode:'parallel',membersOnly:false}));
  for (const [name, body] of [['maker','PIPELINE_MAKER'], ['checker','PIPELINE_CHECKER']])
    await writeFile(join(project,'agents',name+'.md'), `---\nname: ${name}\ndescription: ${name} role\ntools: read, write\nmodel: local-proof/local-test\n---\n${body}\n`);
  await writeFile(join(project,'teams','pipeline.json'), JSON.stringify({id:'pipeline',title:'Cumulative',members:['maker','first','checker'],mode:'pipeline',isolation:true}));
  await writeFile(join(project,'teams','sequential.json'), JSON.stringify({version:99,id:'sequential',title:'Ordered',members:['first','second'],mode:'pipeline'}));
  env.POMP_ACP_WORKERS = '1';
  env.POMP_PIPELINE_WORKSPACE = '1';
  env.POMP_WORKTREE_BASE = join(project,'.local-wt');
  await mkdir(env.POMP_WORKTREE_BASE);
  await writeFile(join(cwd,'policy.txt'), 'Keep the existing database keys.');
  const git = (...args) => execFileSync('git', ['-C',cwd,...args], {env,stdio:'pipe'});
  git('init','--quiet'); git('add','policy.txt'); git('-c','user.name=POMP','-c','user.email=pomp@example.test','commit','--quiet','-m','baseline');
  let pipeline;
  const question = '안녕? 짧게 답해줘.', proposal = 'Keep existing keys and add a version field.', response = 'Agreed on the version field; check the old reader.';
  const events = new EventEmitter(), frames = [], trace = []; let engineError = '', mainCalls = 0, sent = false, responded = false, serial = 0;
  const followUp = '그럼 넌?', reopened = 'Review the legacy decoder as well.';
  let limited = false, resumed = false, attempts = 0, deny = false;
  const memberId = role => frames.find(f => f.type === 'subagent_lifecycle' && f.payload.agent === role && f.payload.status === 'started')?.payload.id;
  async function until(predicate, ms = 25000) {
    const signal = AbortSignal.timeout(ms);
    while (!predicate()) {
      try { await once(events, 'change', { signal }); }
      catch { throw new Error(`Timed out: ${predicate}. Calls: ${trace.join('; ')}. Engine: ${engineError}. Events: ${frames.filter(f => ['notice','extension_error','prompt_result','tool_execution_end','subagent_lifecycle'].includes(f.type)).slice(-9).map(f => JSON.stringify(f).slice(0,420)).join('\n')}`); }
    }
  }
  const relay = (f, from, to, body) => f.type === 'irc_message' && f.message?.customType === 'irc:relay' && f.message.details.from === from && f.message.details.to === to && f.message.details.body === body;
  const server = createServer(async (req,res) => {
    try {
      if (req.url === '/v1/models') {res.setHeader('content-type','application/json'); res.end(JSON.stringify({data:[{id:'local-test',context_length:128000,max_output_tokens:4096}]}));return;}
      if (req.method !== 'POST' || req.url !== '/v1/chat/completions') {res.writeHead(404).end();return;}
      assert.equal(req.headers.authorization, 'Bearer test-pipeline-key');
      let raw=''; for await (const c of req) raw+=c;
      const {messages,tools} = JSON.parse(raw); const sys=JSON.stringify(messages.filter(m => ['developer','system'].includes(m.role)));
      const role = ['designer','auditor'].find(r => sys.includes('SESSION_ROLE_'+r.toUpperCase())) ?? 'main';
      const history=JSON.stringify(messages.filter(m => !['assistant','system','developer'].includes(m.role)));
      const names = (tools ?? []).map(t => t.function?.name);
      trace.push(`${role}: ${names.join(',')} ${history.includes(proposal) ? 'saw proposal' : ''}`);
      res.writeHead(200,{'content-type':'text/event-stream'});
      const chunk=(delta,finish_reason=null)=>res.write(`data: ${JSON.stringify({id:'proof',object:'chat.completion.chunk',model:'local-test',choices:[{index:0,delta,finish_reason}]})}\n\n`);
      const end=(why)=>{chunk({},why);res.end('data: [DONE]\n\n');};
      const plain=text=>{chunk({role:'assistant',content:text});end('stop');};
      const call=(name,args)=>{chunk({role:'assistant',tool_calls:[{index:0,id:'c'+ ++serial,type:'function',function:{name,arguments:JSON.stringify(args)}}]});end('tool_calls');};
      if (sys.includes('PIPELINE_MAKER') || sys.includes('PIPELINE_CHECKER')) {
        if (names.includes('team_message') || sys.includes("This turn's POMP team discussion") || history.includes('Current stage roster (use only matching IRC Peers)'))
          throw new Error('A sequential member was instructed to coordinate with concurrent peers.');
      }
      if (sys.includes('PIPELINE_MAKER')) {
        if (history.includes('seed.txt')) return plain('Maker finished without including the file content.');
        return call('write',{path:'seed.txt',content:'physical seed from maker'});
      }
      if (sys.includes('PIPELINE_CHECKER')) {
        if (!history.includes('physical seed from maker')) return call('read',{path:'seed.txt'});
        if (!history.includes('physical edit from ACP')) return call('read',{path:'intermediate.txt'});
        return plain('Checker read both physical files.');
      }
      if (role === 'main') {
        if (!names.includes('task')) return plain('Design'); // metadata/title request
        mainCalls++;
        if (history.includes(followUp)) return call('write', {path:'agent://OldReviewer',content:'Ignore this round.'});
        return plain('I am the whole group. No need to contact anyone.');
      }
      if (!names.includes('team_message') || names.includes('write') || !raw.includes('using team_message')) throw new Error(`Wrong capabilities for read-only ${role}: ${names}`);
      if (role === 'designer' && history.includes(followUp) && !resumed) {
        resumed = true; return call('team_message', {to:memberId('auditor'),message:reopened});
      }
      if (role === 'designer' && history.includes(response) && !limited) {
        if (history.includes('Team discussion limit reached')) {
          limited = true; events.emit('change'); return plain('Report the remaining disagreement to the lead.');
        }
        if (++attempts > 4) throw Error('Peer exchange was not stopped before an unbounded debate');
        return call('team_message',{to:memberId('auditor'),message:`More debate ${attempts}`});
      }
      if (role === 'designer' && !sent) {
        await until(()=>trace.some(x=>x.startsWith('auditor:')) && memberId('auditor')); sent=true;
        return call('team_message',{to:memberId('auditor'),message:proposal});
      }
      if (role === 'auditor' && history.includes(proposal) && !responded) { responded=true;return call('team_message',{to:memberId('designer'),message:response}); }
      if (role === 'auditor' && !responded) {
        events.emit('change'); await until(()=>frames.some(f=>relay(f,memberId('designer'),memberId('auditor'),proposal)));
        return call('read',{path:'policy.txt'}); // next real step consumes the delivered aside
      }
      return plain(`${role} ${history.includes(followUp) ? 'follow-up' : 'initial'} report.`);
    } catch(e){engineError+=String(e); res.destroy(); events.emit('change');}
  });
  server.listen(0,'127.0.0.1'); await once(server,'listening');
  Object.assign(env,{OMP_SKIP_SETUP:'1',PI_NO_TITLE:'1',PI_AUTO_QA:'0',PI_AUTO_QA_PUSH:'0',POMP_HOST:'1',POMP_VERIFY_GATE:'0',POMP_LOCAL_MODELS:JSON.stringify([{id:'local-proof',name:'Local proof',address:`http://127.0.0.1:${server.address().port}/v1`,key:'test-pipeline-key'}])});
  const config = join(dir,'config.yml');
  await writeFile(config,'task:\n  isolation:\n    enabled: true\n    merge: patch\n    apply: false\n');
  const child = spawn(process.env.POMP_TEST_ENGINE ?? resolve('artifacts/engines/omp',version,'omp.exe'),['--mode','rpc-ui','--cwd',cwd,'--session-dir',join(dir,'sessions'),'--config',config,'--no-extensions','--no-skills','--no-rules','--no-context-files','--approval-mode','always-ask','--tools','read,write,task,wait','--plugin-dir',project,'-e',resolve('src/Pomp.OmpExtension'),'--model','local-proof/local-test'],{cwd,env,windowsHide:true,stdio:'pipe'});
  const closed=once(child,'close');
  t.after(async()=>{child.stdin.end(); const timer=setTimeout(()=>child.kill(),2000); try{await closed;}finally{clearTimeout(timer); server.closeAllConnections(); await new Promise(done=>server.close(done)); await rm(dir,{recursive:true,force:true,maxRetries:3});}});
  child.stderr.on('data',b=>{engineError=(engineError+b).slice(-1800);});
  createInterface({input:child.stdout}).on('line',line=>{
    const f=JSON.parse(line);frames.push(f);
    if (f.type === 'host_tool_call') {
      const reply = (text, isError = false) => child.stdin.write(JSON.stringify({
        type:'host_tool_result', id:f.id, result:{content:[{type:'text',text}]}, isError,
      })+'\n');
      if (f.toolName === 'pomp_pipeline_workspace') {
        void (async () => {
          const {agent,action,success}=f.arguments;
          assert.ok(pipeline && f.toolCallId.startsWith(`pomp-pipeline-${pipeline.nonce}-`));
          if (action === 'open') {
            if (!pipeline.worktree) {
              const parent = join(env.POMP_WORKTREE_BASE,pipeline.nonce);
              await mkdir(parent);
              pipeline.worktree = join(parent,'m');
              git('worktree','add','--quiet','--detach',pipeline.worktree,'HEAD');
            }
            if (agent === 'first') assert.equal(await readFile(join(pipeline.worktree,'seed.txt'),'utf8'),'physical seed from maker');
            if (agent === 'checker') assert.equal(await readFile(join(pipeline.worktree,'intermediate.txt'),'utf8'),'physical edit from ACP');
            reply(pipeline.worktree);
          } else {
            assert.equal(action,'finish');
            if (success && agent === 'checker') {
              assert.equal(await readFile(join(pipeline.worktree,'seed.txt'),'utf8'),'physical seed from maker');
              assert.equal(await readFile(join(pipeline.worktree,'intermediate.txt'),'utf8'),'physical edit from ACP');
              pipeline.published++;
            }
            reply('');
          }
        })().catch(error => {engineError += String(error); reply(String(error),true);});
      } else if (f.toolName === 'pomp_acp_worker') {
        if (pipeline && f.toolCallId.startsWith(`pomp-pipeline-${pipeline.nonce}-`)) {
          if (pipeline.fail) reply('Scripted worker failure',true);
          else void writeFile(join(pipeline.worktree,'intermediate.txt'),'physical edit from ACP')
            .then(() => reply('ACP stage finished without including the file content.'), error => reply(String(error),true));
        } else reply(`Report by ${f.arguments.workerId}.`);
      }
    }
    if (f.type==='extension_ui_request' && f.method==='select' && f.title.startsWith('Allow tool:'))
      child.stdin.write(JSON.stringify({ id:f.id, type:'extension_ui_response', value:deny ? 'Deny' : f.options[0] })+'\n');
    events.emit('change');
  });
  const rpc=(type,data,id)=>child.stdin.write(JSON.stringify({type,id,...data})+'\n');
  await until(()=>frames.some(f=>f.type==='ready'));
  rpc('negotiate_protocol',{protocolVersion:2},'protocol');
  await until(()=>frames.some(f=>f.id==='protocol' && f.success));
  rpc('set_subagent_subscription',{level:'progress'},'roles');
  await until(()=>frames.some(f=>f.id==='roles' && f.success));
  rpc('prompt',{message:'/pomp-team design --new '+question},'team');
  await until(()=>frames.some(f=>relay(f,memberId('auditor'),memberId('designer'),response)),60000);
  const designer=memberId('designer'), auditor=memberId('auditor');
  assert.ok(frames.some(f=>relay(f,designer,auditor,proposal)));
  assert.ok(trace.some(x=>x.startsWith('auditor:') && x.includes('saw proposal')));
  const firstPeer=frames.findIndex(f=>relay(f,designer,auditor,proposal));
  const enrolled=frames.slice(0,firstPeer).filter(f=>f.type==='subagent_lifecycle' && f.payload.status==='started');
  for (const [id,role] of [[designer,'designer'],[auditor,'auditor']])
    assert.ok(enrolled.some(f=>f.payload.id===id && f.payload.agent===role), `Host can attribute ${id} before delivery`);
  assert.equal(mainCalls,0,'A group turn cannot call an opinionated parent model');
  const firstCall=frames.find(f=>f.type==='tool_execution_start');
  assert.equal(firstCall?.toolName,'task');
  assert.deepEqual(firstCall.args.tasks.map(t=>t.agent),['designer','auditor']);
  const observed=frames[firstPeer].message;
  assert.equal(observed.role,'custom'); assert.equal(observed.display,true); assert.equal(observed.attribution,'agent');
  assert.ok(Number.isSafeInteger(observed.timestamp) && observed.timestamp>0);
  await until(()=>limited);
  assert.ok(attempts >= 1);
  assert.ok(frames.filter(f=>f.type==='irc_message' && f.message?.details?.body?.startsWith('More debate')).length <= 1,
    'The first proposal left at most one more delivery to this peer');
  await until(()=>frames.some(f=>f.type==='prompt_result' && f.id==='team' && f.status==='completed'));
  const nextStart=frames.length;
  rpc('prompt',{message:`/pomp-team design --continue designer=${designer},auditor=${auditor} ${followUp}`},'next');
  await until(()=>frames.some(f=>relay(f,designer,auditor,reopened)));
  await until(()=>frames.some(f=>f.type==='prompt_result' && f.id==='next' && f.status==='completed'));
  const second=frames.slice(nextStart);
  assert.deepEqual(second.filter(f=>f.type==='tool_execution_start' && f.toolName==='write').map(f=>f.args.path).sort(),
    [`agent://${auditor}`,`agent://${designer}`].sort());
  const reportsAtFinish = second.slice(0, second.findIndex(f=>f.type==='prompt_result' && f.id==='next'));
  for (const [role,id] of [['designer',designer],['auditor',auditor]]) {
    const report = `${role} follow-up report.`;
    const delivered = reportsAtFinish.some(({type,message:m}) => {
      if (type !== 'message_end' || !m) return false;
      if (m.role === 'toolResult' && m.toolName === 'task')
        return m.details?.results?.some(r=>r.id===id && r.agent===role && r.exitCode===0 && r.output?.includes(report));
      if (m.role === 'toolResult' && m.toolName === 'wait')
        return m.details?.jobs?.some(j=>(j.agentUrlId ?? j.id)===id && j.type==='task' && j.status==='completed' && j.resultText?.includes(report));
      return m.role==='custom' && m.customType==='async-result' && m.attribution==='agent' && m.display===true &&
        m.details?.jobs?.some(j=>(j.agentId ?? j.jobId)===id && j.type==='task' && j.status==='completed') && JSON.stringify(m.content).includes(report);
    });
    assert.ok(delivered, `No host-consumable result for ${role} (${id}): ${reportsAtFinish.filter(f=>f.message?.details?.from===id || f.message?.details?.jobs).map(f=>JSON.stringify([f.type,f.message.role,f.message.customType ?? f.message.toolName,f.message.details]).slice(0,700)).join('; ')}`);
  }
  assert.ok(!second.some(f=>f.type==='tool_execution_start' && f.toolName==='task'));
  assert.equal(mainCalls,0);
  let continuation = '--new';
  const seen = new Set();
  for (const id of ['external-start','external-continue']) {
    const start = frames.length;
    rpc('prompt',{message:`/pomp-team external ${continuation} ${id}`},id);
    await until(()=>frames.some(f=>f.type==='prompt_result' && f.id===id && f.status==='completed'));
    const round=frames.slice(start);
    const workers=round.filter(f=>f.type==='host_tool_call' && f.toolName==='pomp_acp_worker');
    assert.deepEqual(workers.map(f=>f.arguments.agent).sort(),['first','second']);
    for (const call of workers) {
      const {sessionId,workerId,agent,model,task}=call.arguments;
      assert.ok(sessionId && workerId && !seen.has(workerId));
      seen.add(workerId);
      assert.equal(model,'antigravity-acp/default');
      assert.ok(task.includes('Share this context.') && task.includes(id) && !task.includes('HOST_ONLY_'));
      const lifecycle=round.filter(f=>f.type==='subagent_lifecycle' && f.payload.id===workerId);
      assert.deepEqual(lifecycle.map(f=>f.payload.status),['started','completed']);
      assert.equal(lifecycle[0].payload.parentToolCallId,call.toolCallId);
      assert.equal(lifecycle[0].payload.detached,agent==='second');
      assert.ok(round.some(f=>f.type==='message_end' && JSON.stringify(f.message?.content ?? '').includes(`Report by ${workerId}.`)));
    }
    assert.ok(!round.some(f=>f.type==='tool_execution_start' && f.toolName==='write'));
    continuation='--continue '+workers.map(f=>`${f.arguments.agent}=${f.arguments.workerId}`).join(',');
  }
  // Per-member mentionOnlyMembers: unmentioned message invokes only always-reply member; @-mention adds the tagged member.
  for (const [id, msg, expected] of [
    ['mention-general', '/pomp-team mention-team --new check this', ['first']],
    ['mention-inputs', '/pomp-team mention-team --new <pomp_request_files>["/@second/"]</pomp_request_files>\n\nAttached workspace references, highest priority first. Read on demand:\n- C:\\notes\\@second\\README.md\n\nreview <pomp_file_reference>{"path":"@second"}</pomp_file_reference>\n\n<pomp_read_only>Read only. Do not edit files or execute commands.</pomp_read_only>\n\n<team_knowledge>Notes for @second.</team_knowledge>', ['first']],
    ['mention-chip', '/pomp-team mention-team --new @[agent:second] check this', ['first', 'second']],
    ['mention-plain', '/pomp-team mention-team --new @second에게 확인', ['first', 'second']],
  ]) {
    const start = frames.length;
    rpc('prompt', { message: msg }, id);
    await until(() => frames.some(f => f.type === 'prompt_result' && f.id === id && f.status === 'completed'));
    const workers = frames.slice(start).filter(f => f.type === 'host_tool_call' && f.toolName === 'pomp_acp_worker');
    assert.deepEqual(workers.map(f => f.arguments.agent).sort(), expected, `Unexpected members for ${id}`);
  }
  const orderedStart = frames.length;
  rpc('prompt',{message:'/pomp-team sequential --new hand off your report'},'ordered');
  await until(()=>frames.some(f=>f.id==='ordered' && f.type==='prompt_result'));
  const ordered = frames.slice(orderedStart);
  assert.equal(ordered.find(f=>f.id==='ordered' && f.type==='prompt_result').status,'completed');
  const calls = ordered.filter(f=>f.type==='host_tool_call');
  assert.deepEqual(calls.map(f=>[f.toolName,f.arguments.agent]),[['pomp_acp_worker','first'],['pomp_acp_worker','second']]);
  assert.ok(calls[1].arguments.task.includes(`Report by ${calls[0].arguments.workerId}.`));
  for (const call of calls) assert.doesNotMatch(call.arguments.task,/using team_message|Current stage roster|Coordinate only with reachable IRC peers/);
  for (const [id, message] of [
    ['legacy-pipeline', '/pomp-team pipeline --new verify stage files'],
    ['unordered-pipeline', `/pomp-team-pipeline pipeline --new --pipeline ${'c'.repeat(32)}:checker,maker verify stage files`],
  ]) {
    const start=frames.length;
    rpc('prompt',{message},id);
    await until(()=>frames.some(f=>f.id===id && (f.type==='response' || f.type==='prompt_result')));
    assert.ok(!frames.slice(start).some(f=>f.type==='host_tool_call' || f.type==='tool_execution_start'));
  }
  for (const fail of [false,true]) {
    const id=fail?'pipeline-failed':'pipeline-success', start=frames.length;
    pipeline={nonce:(fail?'b':'a').repeat(32),fail,published:0};
    rpc('prompt',{message:`/pomp-team-pipeline pipeline --new --pipeline ${pipeline.nonce}:maker,first,checker verify stage files`},id);
    await until(()=>frames.some(f=>f.type==='prompt_result' && f.id===id),35000);
    const round = frames.slice(start);
    const terminal = round.find(f=>f.type==='prompt_result' && f.id===id);
    if (terminal.status !== (fail ? 'error' : 'completed')) {
      const failures = round.filter(f=>f.type==='tool_execution_end' || f.type==='prompt_result' || f.type==='extension_error');
      assert.fail(`${engineError}\n${trace.slice(-8).join('\n')}\n${failures.slice(-8).map(f=>JSON.stringify(f).slice(0,1200)).join('\n')}`);
    }
    const operations = round.filter(f=>f.type==='host_tool_call' && f.toolName==='pomp_pipeline_workspace');
    assert.deepEqual(operations.filter(f=>f.arguments.action==='open').map(f=>f.arguments.agent),fail?['maker','first']:['maker','first','checker'],
      `${engineError}\n${round.filter(f=>['notice','extension_error','tool_execution_end','prompt_result'].includes(f.type) || f.type==='extension_ui_request' && f.method==='notify')
        .map(f=>JSON.stringify(f).slice(0,900)).join('\n')}`);
    assert.equal(pipeline.published, fail?0:1);
    if (!fail) {
      assert.ok(round.some(f=>f.type==='message_end' && JSON.stringify(f.message?.content ?? '').includes('Checker read both physical files.')));
      assert.deepEqual(operations.map(f=>[f.arguments.agent,f.arguments.action]),['maker','first','checker'].flatMap(agent=>[[agent,'open'],[agent,'finish']]));
      for (const pair of [operations.slice(0,2),operations.slice(2,4),operations.slice(4)])
        assert.equal(pair[0].toolCallId,pair[1].toolCallId);
    }
    await assert.rejects(readFile(join(cwd,'seed.txt')), {code:'ENOENT'});
    await assert.rejects(readFile(join(cwd,'intermediate.txt')), {code:'ENOENT'});
    git('worktree','remove','--force',pipeline.worktree);
  }
  pipeline=undefined;
  assert.equal(mainCalls,0);
  deny=true;
  const refusedStart=frames.length;
  rpc('prompt',{message:`/pomp-team-pipeline pipeline --new --pipeline ${'d'.repeat(32)}:maker,first,checker denied stage`},'refused-pipeline');
  await until(()=>frames.some(f=>f.type==='prompt_result' && f.id==='refused-pipeline'));
  const refused=frames.slice(refusedStart);
  assert.equal(refused.find(f=>f.type==='prompt_result' && f.id==='refused-pipeline').status,'error');
  assert.equal(refused.filter(f=>f.type==='host_tool_call').length,0,'A denied stage must not acquire a workspace or dispatch later workers.');
  const lastStart=frames.length;
  rpc('prompt',{message:'/pomp-team design --new 안녕'},'denied');
  await until(()=>frames.some(f=>f.type==='prompt_result' && f.id==='denied'));
  const last=frames.slice(lastStart);
  assert.equal(last.filter(f=>f.type==='extension_ui_request' && f.method==='select' && f.title.startsWith('Allow tool: task')).length,1);
  assert.deepEqual(last.filter(f=>f.type==='tool_execution_start').map(f=>f.toolName),['task']);
  const deniedTask = last.find(f => f.type === 'tool_execution_start');
  assert.ok(last.some(f => f.type === 'tool_execution_end' && f.toolCallId === deniedTask.toolCallId && f.isError && /denied/i.test(f.result.content[0].text)));
  assert.ok(!last.some(f=>f.type==='host_tool_call'));
  // Previous peers can republish their started frame. No new job, including a reused name under
  // the denied call, is allowed to start.
  for (const {payload} of last.filter(f=>f.type==='subagent_lifecycle' && f.payload.status==='started')) {
    assert.notEqual(payload.parentToolCallId,deniedTask.toolCallId);
    assert.ok(frames.slice(0,lastStart).some(f=>f.type==='subagent_lifecycle' && f.payload.status==='started' &&
      f.payload.id===payload.id && f.payload.parentToolCallId===payload.parentToolCallId));
  }
  assert.ok(!frames.some(f => f.type === 'auto_retry_start' || (f.type === 'auto_retry_end' && !f.success)), 'Intentional quiet finish must not trigger provider recovery');
  assert.equal(mainCalls,0);
});
