// node --test tests/extension-slash-commands.mjs — installed engine, isolated workspace and loopback-only scripted chat endpoint.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { once, EventEmitter } from 'node:events';
import { mkdtemp, mkdir, writeFile, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join, resolve, dirname } from 'node:path';
import { createServer } from 'node:http';
import { createInterface } from 'node:readline';
import { findOmpEngine, OMP_READY_MS, startOmpDaemon } from './lib/omp-engine.mjs';
import planGuard, { planOnlyActive } from '../src/Pomp.OmpExtension/extensions/plan-guard.ts';
import { featuresText } from '../src/Pomp.OmpExtension/extensions/features-guidance.ts';

test('chat resource guidance advertises only callable management tools and never instructs direct config writes', () => {
 for(const names of [[],['manage_skills'],['manage_mcp'],['manage_skills','manage_mcp']]) {
  const text=featuresText(new Set(names));
  for(const name of ['manage_skills','manage_mcp'])assert.equal(text.includes('`'+name+'`'),names.includes(name));
  assert.match(text,/Never edit the config\/overlay directly/);
 }
});

test('a rejected plan dispatch explains the failure and does not block the next ordinary turn', async () => {
 const original=process.env.POMP_HOST, commands=new Map(), notices=[];
 try {
  process.env.POMP_HOST='1';
  planGuard({on(){},registerTool(){},registerCommand(name,def){commands.set(name,def);},
   sendUserMessage:async()=>{assert.equal(planOnlyActive(),true);throw Error('No model selected.');}});
 } finally { if(original===undefined)delete process.env.POMP_HOST;else process.env.POMP_HOST=original; }
 await commands.get('pomp-plan').handler('Plan the fixture',{isIdle:()=>true,ui:{notify:(message,type)=>notices.push([message,type])}});
 assert.deepEqual(notices,[['No model selected.','warning']]);assert.equal(planOnlyActive(),false);
});

test('POMP registered chat commands act on this RPC session, its available tools, and its workspace', async t => {
 const engine=findOmpEngine();
 const root=await mkdtemp(join(tmpdir(),'pomp-slash-')), cwd=join(root,'work');
 const env=Object.fromEntries(['PATH','SystemRoot','ComSpec','PATHEXT'].filter(k=>process.env[k]).map(k=>[k,process.env[k]]));
 for(const [key,dir] of Object.entries({HOME:'home',USERPROFILE:'home',APPDATA:'app',LOCALAPPDATA:'local',XDG_CONFIG_HOME:'config',XDG_CACHE_HOME:'cache',XDG_DATA_HOME:'data',XDG_STATE_HOME:'state',PI_CODING_AGENT_DIR:'agent',OMP_AGENT_DIR:'agent',PI_NATIVE_CACHE_DIR:'native',POMP_STATE_DIR:'pomp',OMP_DAEMON_DIR:'daemon',TMP:'temp',TEMP:'temp'})) {
  env[key]=join(root,dir); await mkdir(env[key],{recursive:true});
 }
 async function file(path,body){await mkdir(dirname(path),{recursive:true});await writeFile(path,body);}
 await file(join(cwd,'note.cs'),'// untouched');
 await file(join(env.POMP_STATE_DIR,'vs-state.json'),JSON.stringify({solutionPath:join(cwd,'Fixture.sln'),solutionRoot:cwd,activeDocument:join(cwd,'note.cs'),openDocuments:[{path:join(cwd,'note.cs'),isDirty:true}]}));
 await file(join(cwd,'.pomp/rules/plain.mdc'),'Check C#.');
 await file(join(cwd,'.pomp/rules/typescript.mdc'),'---\nglobs: "*.ts"\nalwaysApply: false\n---\nCheck TS.');
 await file(join(cwd,'.pomp/rules/broken.mdc'),'---\ndescription: [private-rule-header\n---\nPrivate invalid body.');
 await file(join(cwd,'note.cs.mdc'),'Private companion.');
 await file(join(cwd,'.pomp/rules/sub/nested.mdc'),'Private nested.');
 const autoFile=join(cwd,'.pomp/rules/topic.mdc'), autoBody='Turn-specific topic text.';
 await file(autoFile,autoBody);
 await file(join(cwd,'.pomp/rules/.disabled/topic.auto'),'');
 await file(join(cwd,'.pomp/rules/muted.mdc'),'Private disabled.');
 await file(join(cwd,'.pomp/rules/.disabled/muted.off'),'');
 const originPosts=[]; let attemptWrite=false, plannedCall, latestMessages;
 const server=createServer(async(req,res)=>{
  if(req.url==='/v1/models')return res.writeHead(200,{'content-type':'application/json'}).end(JSON.stringify({data:[{id:'small',context_length:64000},{id:'huge',context_length:1000000}]}));
  if(req.url!=='/v1/chat/completions'||req.method!=='POST')return res.writeHead(404).end();
  let raw='';for await(const chunk of req)raw+=chunk;
  const {messages,tools}=JSON.parse(raw);
  latestMessages=messages;
  // Resource announcements can follow the user message; rules belong only in the background instructions.
  const texts=messages.filter(m=>m.role==='user').flatMap(m=>typeof m.content==='string'?[m.content]:m.content.filter(p=>p.type==='text').map(p=>p.text));
  originPosts.push(...texts);
  const write=attemptWrite&&texts.some(s=>s.includes('POMP plan-only task:'))&&tools?.some(t=>t.function?.name==='write');
  if(write)attemptWrite=false;
  const call=write?['write',{path:'scratch.txt',content:'incorrectly permitted'}]:plannedCall&&tools?.some(t=>t.function?.name===plannedCall[0])?plannedCall:undefined;
  if(call===plannedCall)plannedCall=undefined;
  const delta=call?{role:'assistant',tool_calls:[{index:0,id:'probe-'+originPosts.length,type:'function',function:{name:call[0],arguments:JSON.stringify(call[1])}}]}:{role:'assistant',content:'Fixture response.'};
  res.writeHead(200,{'content-type':'text/event-stream'});
  for(const [payload,finish_reason] of [[delta,null],[{},call?'tool_calls':'stop']])res.write(`data: ${JSON.stringify({id:'sample',object:'chat.completion.chunk',model:'huge',choices:[{index:0,delta:payload,finish_reason}]})}\n\n`);
  res.end('data: [DONE]\n\n');
 });
 server.listen(0,'127.0.0.1');await once(server,'listening');
 const address=`http://127.0.0.1:${server.address().port}/v1`;
 // Use the same host-tool RPC and top-level tool setting as POMP. Only the VS implementation on the far side is a fixture.
 const config=join(root,'overlay.yml'), tools=['build_codebase_context','review_source'];
 await file(config,'tools:\n  commands: false\n  approval:\n'+tools.map(name=>'    '+name+': allow\n').join(''));
 Object.assign(env,{OMP_SKIP_SETUP:'1',PI_AUTO_QA:'0',PI_AUTO_QA_PUSH:'0',PI_AI_CODEX_CLIENT_VERSION:'0.1.0',POMP_HOST:'1',POMP_LANGUAGE:'en',POMP_VS_VERSION:'FixtureVS',POMP_PRE_EDIT_MODE:'warn',POMP_HOST_TOOLS:[...tools,'report_review_findings'].join(','),POMP_LOCAL_MODELS:JSON.stringify([{id:'local-proof',name:'Test',address}]),HTTP_PROXY:'http://127.0.0.1:1',HTTPS_PROXY:'http://127.0.0.1:1',ALL_PROXY:'http://127.0.0.1:1',NO_PROXY:'127.0.0.1,localhost'});
 let stopDaemon, closeClient;
 t.after(async()=>{
  try { await closeClient?.(); }
  finally {
   server.closeAllConnections();
   await new Promise(done=>server.close(done));
   await stopDaemon?.();
   await rm(root,{recursive:true,force:true,maxRetries:4});
  }
 });
 stopDaemon=await startOmpDaemon(engine,env);
 const ext=resolve('src/Pomp.OmpExtension/extensions');
 const child=spawn(engine,['--mode','rpc-ui','--offline','--cwd',cwd,'--config',config,'--no-session','--no-extensions','--no-skills','--no-rules','--no-context-files',...['local-models','resources','permissions','pre-edit','plan-guard','pomp-context','role-memory','commands'].flatMap(n=>['-e',join(ext,n+'.ts')]),'--model','local-proof/small'],{cwd,env,windowsHide:true});
 const closed=once(child,'close');
 closeClient=async()=>{child.stdin.end();const timer=setTimeout(()=>child.kill(),1500);try{await closed;}finally{clearTimeout(timer);}};
 const frames=[],events=new EventEmitter();let serial=0,stderr='',ended=false,confirm=true;
 const send=f=>child.stdin.write(JSON.stringify(f)+'\n');
 child.stderr.on('data',b=>stderr=(stderr+b).slice(-2000));
 createInterface({input:child.stdout}).on('line',line=>{const f=JSON.parse(line);frames.push(f);
  if(f.type==='extension_ui_request'&&f.method==='select')send({id:f.id,type:'extension_ui_response',value:f.options.find(x=>x==='local-proof/huge')??'Deny'});
  if(f.type==='extension_ui_request'&&f.method==='confirm')send({id:f.id,type:'extension_ui_response',confirmed:confirm});
  if(f.type==='host_tool_call')send({type:'host_tool_result',id:f.id,result:{content:[{type:'text',text:'Synthetic workspace result'}],details:{}}});
  events.emit('change');});child.once('close',()=>{ended=true;events.emit('change');});
 async function waitFor(predicate,start=0,timeout=15000){const signal=AbortSignal.timeout(timeout);for(;;){const match=frames.slice(start).find(predicate);if(match)return match;if(ended)throw Error(stderr);try{await once(events,'change',{signal});}catch{throw Error(`Timeout: ${frames.slice(-4).map(f=>JSON.stringify(f).slice(0,350))}; ${stderr}`);}}}
 async function rpc(type,args={}){const id=String(++serial);send({type,id,...args});const f=await waitFor(f=>f.type==='response'&&f.id===id);assert.equal(f.success,true,JSON.stringify(f));return f.data;}
 async function slash(line){const start=frames.length,id=String(++serial);send({type:'prompt',id,message:'/pomp-'+line});const done=await waitFor(f=>f.type==='prompt_result'&&f.id===id,start);assert.equal(done.status,'completed',JSON.stringify(done));return frames.slice(start);}
 async function notice(line,re){const batch=await slash(line);const f=batch.find(f=>f.type==='extension_ui_request'&&f.method==='notify'&&re.test(f.message));assert.ok(f,`${line.slice(0,50)}: ${batch.filter(f=>f.method==='notify').map(f=>f.message)}`);return f.message;}
 await waitFor(f=>f.type==='ready',0,OMP_READY_MS);await rpc('negotiate_protocol',{protocolVersion:2});
 await notice('plan',/Usage: \/plan/);
 for(const [cmd,re] of [['review test',/source review tool is unavailable/],['map test',/codebase context is unavailable/]])await notice(cmd,re);
 assert.equal(originPosts.length,0,'unavailable host tools should never trigger model work');
 await rpc('set_host_tools',{tools:tools.map(name=>({name,description:'Fixture '+name,loadMode:'essential',parameters:{type:'object',properties:{characterBudget:{type:'integer'}}}}))});
 const rules=await notice('rules',/plain \(pinned\)/);assert.match(rules,/broken\.mdc/);assert.match(rules,/typescript \(pinned\)/);
 assert.match(rules,/topic \(auto\)/);assert.doesNotMatch(rules,/muted|private-rule-header|Private |Check TS|note\.cs\.mdc|nested|\*\.ts|Turn-specific/);
 await notice('guard',/guard: warn, 1 open documents, 1 unsaved files[\s\S]*note\.cs/);
 await notice('context',new RegExp(`FixtureVS[\\s\\S]*Fixture\\.sln[\\s\\S]*${tools.length} of ${tools.length + 1} VS tools callable`));
 for(const n of ['guard','context','rules','resources'])await notice(n+' ignored',/takes no arguments/);
 await notice('resources',/No .pomp resources/);
 for(const n of ['skill','command','recipe']){await notice(n,/Usage:/);await notice(n+' absent',/Could not find absent[\s\S]*\/resources/);}
 await file(join(cwd,'.pomp/skills/native/SKILL.md'),'---\ndescription: Named skill\n---\nNative body $ARGUMENTS');
 await notice('resources',/Native skills/);
 for(const [kind,name,body] of [['skills','legacy/SKILL','Legacy body'],['commands','do','Command body $ARGUMENTS'],['agents','inspector','Recipe body']])await file(join(cwd,'.pomp',kind,name+'.md'),body);
 // A full global scope used to exclude all three workspace resources, or even load a stale global command in their place.
 const globalCommands=join(env.HOME,'.pomp','commands');await file(join(globalCommands,'do.md'),'Outdated global command');
 await Promise.all(Array.from({length:102},(_,i)=>file(join(globalCommands,'z'+i+'.txt'),'')));
 const resources=await notice('resources',/skills\/legacy/);assert.match(resources,/commands\/do/);assert.match(resources,/agents\/inspector/);assert.match(resources,/discovery limited/);
 await notice('max local-proof/small',/unavailable or does not advertise/);await notice('max nowhere/invalid',/unavailable or does not advertise/);
 confirm=false;await slash('max local-proof/huge');assert.equal((await rpc('get_state')).model.id,'small');confirm=true;
 const max=await slash('max');assert.ok(max.some(f=>f.method==='select'&&f.options.includes('local-proof/huge')&&!f.options.includes('local-proof/small')));assert.equal((await rpc('get_state')).model.id,'huge');
 for(const n of ['map','review'])await notice(n+' '+'x'.repeat(8001),/exceed 8,000/);
 for(const [line,re,not] of [
  ['map src/focus',/build_codebase_context[\s\S]*24000[\s\S]*src\/focus/],
  ['review changed lines',/changed lines[\s\S]*review_source/,/report_review_findings/],['skill NATIVE a$&b',/Native body a\$&b/],['command do line1\nline2',/Command body line1[\s\S]*line2/],['recipe inspector evidence',/Recipe body[\s\S]*User arguments:[\s\S]*evidence/],['plan audit only',/POMP plan-only task:[\s\S]*audit only/]
 ]){
  const command=line.split(' ')[0], call={map:['build_codebase_context',{characterBudget:24000}],review:['review_source',{}]}[command];
  const index=originPosts.length;attemptWrite=command==='plan';
  plannedCall=attemptWrite?['todo',{op:'init',list:[{phase:'Inspection',items:['Read note.cs before editing']}]}]:call;
  const batch=await slash(line);
  if(command==='map'){
   const sent=JSON.stringify(latestMessages);
   assert.match(sent,/Check C#\./);assert.match(sent,/Check TS\./);
   assert.doesNotMatch(sent,/Turn-specific topic text|Private (companion|nested|invalid body|disabled)/);
   const sessionId=(await rpc('get_state')).sessionId;
   await file(join(env.POMP_STATE_DIR,'session-knowledge.json'),JSON.stringify({root:cwd,sessionId,items:[{title:'Example',body:'Reference note for review.'}],rules:[{file:autoFile,hash:createHash('sha256').update(autoBody).digest('hex')}]}));
  }else if(command==='review'){
   const system=JSON.stringify(latestMessages.filter(m=>m.role==='system'||m.role==='developer'));
   assert.match(system,/Check C#\.[\s\S]*Turn-specific topic text[\s\S]*Reference note for review\./);
   assert.equal(system.split(autoBody).length,2,'exactly one copy in the system context');
   assert.doesNotMatch(JSON.stringify(latestMessages.filter(m=>m.role==='user')),/Turn-specific topic text|Check C#\./);
   await rm(join(env.POMP_STATE_DIR,'session-knowledge.json'));
  }else if(command==='skill'){
   assert.doesNotMatch(JSON.stringify(latestMessages),/Turn-specific topic text|Reference note for review/);
   assert.match(JSON.stringify(latestMessages),/Check C#\./);
   const sessionId=(await rpc('get_state')).sessionId;
   await file(join(env.POMP_STATE_DIR,'session-knowledge.json'),JSON.stringify({root:cwd,sessionId,items:[],excludedRules:['project:Plain']}));
  }else if(command==='command'){
   // The conversation left one rule out: neither the model nor /rules sees it.
   assert.match(JSON.stringify(latestMessages),/Check TS\./);assert.doesNotMatch(JSON.stringify(latestMessages),/Check C#\./);
   assert.doesNotMatch(await notice('rules',/typescript \(pinned\)/),/plain/);
   await rm(join(env.POMP_STATE_DIR,'session-knowledge.json'));
  }
  if(call)assert.deepEqual(batch.find(f=>f.type==='host_tool_call'&&f.toolName===call[0])?.arguments,call[1],line);
  const message=originPosts.slice(index).find(x=>re.test(x));assert.ok(message,`${line}: ${batch.filter(f=>f.method==='notify').map(f=>f.message)}; ${originPosts.slice(index).map(x=>x?.slice(0,140))}`);if(not)assert.doesNotMatch(message,not);
  if(command==='plan'){
   assert.equal(attemptWrite,false,'scripted plan attempted a native write');assert.ok(JSON.stringify(batch).includes('Plan-only turn:'),'plan guard refused native write');
   await assert.rejects(readFile(join(cwd,'scratch.txt')),{code:'ENOENT'});
   const {todoPhases}=await rpc('get_state');assert.equal(todoPhases[0]?.name,'Inspection');assert.equal(todoPhases[0]?.tasks[0]?.content,'Read note.cs before editing');
  }
 }
 const start=frames.length;
 plannedCall=['write',{path:'review-only.txt',content:'Must never reach disk'}];
 send({type:'prompt',id:'scope-review',message:'Review this method\n\n<pomp_read_only>Read only. Do not edit files or execute commands.</pomp_read_only>'});
 await waitFor(f=>f.type==='prompt_result'&&f.id==='scope-review'&&f.status==='completed',start);
 assert.equal(plannedCall,undefined);
 assert.match(JSON.stringify(frames.slice(start)),/Read-only request\./);
 await assert.rejects(readFile(join(cwd,'review-only.txt')),{code:'ENOENT'});
});
