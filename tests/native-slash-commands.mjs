// Run: node --test tests/native-slash-commands.mjs. Only the model and MCP server are loopback/scripted.
import test from 'node:test';
import assert from 'node:assert/strict';
import { once, EventEmitter } from 'node:events';
import { mkdtemp, mkdir, writeFile, rm } from 'node:fs/promises';
import { execFileSync, spawn } from 'node:child_process';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { findOmpEngine } from './lib/omp-engine.mjs';

const mcpFixture = `import { createInterface } from 'node:readline';
createInterface({input:process.stdin}).on('line', line => {
 const {id,method,params}=JSON.parse(line); if (id===undefined) return;
 const result=method==='initialize'?{protocolVersion:params.protocolVersion,capabilities:{tools:{},resources:{},prompts:{}},serverInfo:{name:'audit',version:'1'}}:
  method==='tools/list'?{tools:[{name:'audit_echo',description:'An offline test tool',inputSchema:{type:'object',properties:{}}}]}:
  method==='resources/list'?{resources:[{uri:'audit://document',name:'test document'}]}:
  method==='prompts/list'?{prompts:[{name:'fixture-prompt',description:'Offline prompt',arguments:[{name:'topic',required:true}]}]}:
  method==='prompts/get'?{messages:[{role:'user',content:{type:'text',text:'Resolved fixture prompt: '+params.arguments.topic}}]}:{};
 console.log(JSON.stringify({jsonrpc:'2.0',id,result}));
});`;

for (const discovery of [false,true]) test(discovery ? 'shipped rpc-ui executes native text, file, skill, custom and MCP actions' : 'default POMP engine excludes bundled custom commands; typing absent names is ordinary native input', {timeout:90000}, async t => {
  const engine = findOmpEngine();
  const root = await mkdtemp(join(tmpdir(), 'pomp-native-slash-'));
  const cwd = join(root,'workspace'); await mkdir(cwd);
  const env = Object.fromEntries(['PATH','SystemRoot','ComSpec','PATHEXT'].filter(k=>process.env[k]).map(k=>[k,process.env[k]]));
  for (const [key,dir] of Object.entries({TEMP:'tmp',TMP:'tmp',HOME:'home',USERPROFILE:'home',APPDATA:'app',LOCALAPPDATA:'local',XDG_DATA_HOME:'data',XDG_CONFIG_HOME:'config',XDG_CACHE_HOME:'cache',XDG_STATE_HOME:'state',OMP_AGENT_DIR:'agent',PI_CODING_AGENT_DIR:'agent',PI_NATIVE_CACHE_DIR:'native',OMP_DAEMON_DIR:'daemon'})) {
    env[key]=join(root,dir); await mkdir(env[key],{recursive:true});
  }
  // No real Git configuration, hooks, remotes, credentials or branches are used by the navigation probes.
  Object.assign(env,{GIT_CONFIG_NOSYSTEM:'1',GIT_CONFIG_GLOBAL:join(root,'fixture.gitconfig'),GIT_TERMINAL_PROMPT:'0'});
  execFileSync('git',['init','--quiet'],{cwd,env,windowsHide:true});
  const version = execFileSync(engine,['--version'],{cwd,env,windowsHide:true,encoding:'utf8'}).match(/^omp\/(\S+)/)[1];
  const atLeast = min => version.localeCompare(min, undefined, {numeric:true}) >= 0;
  const requests=[];let rejectedShares=0;
  const server=createServer(async (req,res)=>{
    if(req.url==='/v1/models') {res.setHeader('content-type','application/json');return res.end(JSON.stringify({data:[{id:'audit',context_length:65536,max_output_tokens:4096}]}));}
    if(req.url==='/reject-share' && req.method==='POST' && req.headers['content-type']==='application/octet-stream') {
      // Reject, never retain or publish even the encrypted fixture. Do not echo data or a share key.
      ++rejectedShares;req.resume();return res.writeHead(403).end('Private fixture refuses sharing');
    }
    if(req.url!=='/v1/chat/completions') return res.writeHead(404).end();
    let body=''; for await(const part of req) body+=part; requests.push(JSON.parse(body));
    res.writeHead(200,{'content-type':'text/event-stream'});
    for(const [delta,finish_reason] of [[{role:'assistant',content:'Offline reply.'},null],[{},'stop']])
      res.write('data: '+JSON.stringify({id:'audit',object:'chat.completion.chunk',model:'audit',choices:[{index:0,delta,finish_reason}]})+'\n\n');
    res.end('data: [DONE]\n\n');
  });
  server.listen(0,'127.0.0.1'); await once(server,'listening');
  Object.assign(env,{OMP_SKIP_SETUP:'1',PI_AUTO_QA:'0',PI_AUTO_QA_PUSH:'0',PI_NO_TITLE:'1',POMP_HOST:'1',OPENAI_API_KEY:'unused-offline-fixture',OMP_DAEMON_IDLE_GRACE_MS:'500',POMP_LOCAL_MODELS:JSON.stringify([{id:'local-proof',name:'Offline fixture',address:`http://127.0.0.1:${server.address().port}/v1`}])});
  env.POMP_HOST_TOOLS='review_source';
  const fixture=join(root,'mcp.mjs'); await writeFile(fixture,mcpFixture);
  const stdio={type:'stdio',command:process.execPath,args:[fixture]};
  await writeFile(join(env.OMP_AGENT_DIR,'mcp.json'),JSON.stringify({mcpServers:{seed:stdio,tools:{...stdio,args:[fixture,'shadowed-prompt']}}}));
  await mkdir(join(cwd,'.omp','commands'),{recursive:true});await mkdir(join(cwd,'.omp','skills','audit-skill'),{recursive:true});
  await writeFile(join(cwd,'.omp','commands','audit-file.md'),'Expanded local command: $ARGUMENTS\n');
  await writeFile(join(cwd,'.omp','skills','audit-skill','SKILL.md'),'---\nname: audit-skill\ndescription: An isolated audit skill.\n---\nFixture skill instruction from disk.\n');
  const config=join(root,'config.yml'); await writeFile(config,`share:\n  serverUrl: http://127.0.0.1:${server.address().port}/reject-share\n  store: blob\ncommit:\n  enabled: false\nbrowser:\n  enabled: false\nsecurity:\n  enabled: false\ntools:\n  commands: false\nskills:\n  includeSkills: [audit-skill]\n  enableAgentsUser: false\n  enableAgentsProject: false\n  enableClaudeProject: false\n  enablePiUser: false\nmcp:\n  shared: false\n  startupTimeoutMs: 0\n  enableProjectConfig: true\n`);
  const child=spawn(engine,['--mode','rpc-ui','--offline','--cwd',cwd,'--config',config,'--no-session','--no-rules','--no-context-files',...(discovery?[]:['--no-extensions']),'-e',resolve('src/Pomp.OmpExtension'),'--model','local-proof/audit'],{cwd,env,windowsHide:true});
  const closed=once(child,'close'); const changes=new EventEmitter(), frames=[]; let ended=false,stderr='';
  child.stderr.on('data',chunk=>{stderr=(stderr+chunk).slice(-1800);});
  createInterface({input:child.stdout}).on('line',line=>{frames.push(JSON.parse(line)); changes.emit('change');});
  child.on('close',()=>{ended=true;changes.emit('change');});
  t.after(async()=>{child.stdin.end();const stop=setTimeout(()=>child.kill(),2000);try{await closed;}finally{clearTimeout(stop);server.closeAllConnections();await new Promise(done=>server.close(done));await rm(root,{recursive:true,force:true,maxRetries:10,retryDelay:150});}});
  async function wait(start,match,timeout=15000){let pos=start;const signal=AbortSignal.timeout(timeout);for(;;){while(pos<frames.length){const f=frames[pos++];if(match(f))return f;}if(ended)throw Error(stderr);try{await once(changes,'change',{signal});}catch{throw Error(`Missing RPC frame: ${stderr}; ${frames.slice(start).map(f=>f.type+':'+(f.status??f.method??f.error??'')).join(', ')}`);}}}
  let serial=0;const exercised=new Set();
  async function rpc(type,data={}){const start=frames.length,id=String(++serial);if(type==='prompt')exercised.add(data.message.split(/\s/,1)[0].slice(1));child.stdin.write(JSON.stringify({type,id,...data})+'\n');const reply=await wait(start,f=>f.type==='response'&&f.id===id);assert.ok(reply.success,JSON.stringify(reply));return {start,id,data:reply.data};}
  async function local(message,expected){const requestCount=requests.length;const {start,data}=await rpc('prompt',{message});assert.equal(data?.agentInvoked,false,message);const output=frames.slice(start).filter(f=>f.type==='command_output').map(f=>f.text).join('\n');assert.match(output,expected,message+': '+output);assert.equal(requests.length,requestCount,message);return output;}
  async function modelInput(message){const from=requests.length;const {id,start}=await rpc('prompt',{message});await wait(start,f=>f.type==='prompt_result'&&f.id===id);const messages=requests.slice(from).at(-1)?.messages??[];const lastAnswer=messages.findLastIndex(m=>m.role==='assistant');return messages.slice(lastAnswer+1).filter(m=>m.role==='user').map(m=>typeof m.content==='string'?m.content:m.content.map(p=>p.text).join('\n')).join('\n');}
  await wait(0,f=>f.type==='ready',45000);await rpc('negotiate_protocol',{protocolVersion:2});
  await rpc('set_host_tools',{tools:[{name:'review_source',description:'Isolated review fixture',loadMode:'essential',parameters:{type:'object',properties:{}}}]});
  const commands=(await rpc('get_available_commands')).data.commands;
  if(process.env.POMP_TEST_LIST_NATIVE) for(const source of new Set(commands.map(c=>c.source)))t.diagnostic(source+': '+commands.filter(c=>c.source===source).map(c=>c.name+(c.aliases?.length?' ('+c.aliases.join('|')+')':'')).join(', '));
  for(const name of ['context','tools','fast','mcp'])assert.ok(commands.some(c=>c.name===name&&c.source==='builtin'));
  assert.ok(!commands.some(c=>c.name==='hotkeys'));
  if(!discovery) {
    assert.ok(!commands.some(c=>c.source==='custom'&&['green','review','annotate'].includes(c.name)));
    const unexpanded=await modelInput('/green');assert.match(unexpanded,/^\/green$/m);assert.doesNotMatch(unexpanded,/current branch CI green/);
    assert.match(await modelInput('/init'),/write AGENTS\.md to project root/);
    const {start,id}=await rpc('prompt',{message:'/autoresearch off'});await wait(start,f=>f.type==='prompt_result'&&f.id===id);
    assert.ok(frames.slice(start).some(f=>f.method==='notify'&&f.message==='Autoresearch mode disabled'));return;
  }
  assert.ok(commands.some(c=>c.name==='green'&&c.source==='custom'));
  await local('/context',/Context window: 65536 tokens/);await local('/tools',/^\* read$/m);
  await rpc('set_model',{provider:'openai',modelId:'gpt-5.6-terra'});
  for(const [input,enabled] of [['on',true],['off',false],['',true]]){await local(('/fast '+input).trim(),enabled?/Fast mode enabled/:/Fast mode disabled/);assert.equal((await rpc('get_state')).data.fastModeEnabled,enabled);}
  await local('/fast ultra',/Ultrafast mode enabled/);assert.equal((await rpc('get_state')).data.fastModeActive,true);
  await local('/ultrafast off',/Ultrafast mode disabled/);assert.equal((await rpc('get_state')).data.fastModeEnabled,false);
  await local('/slow on',/Slow mode on/);assert.equal((await rpc('get_state')).data.slowModeEnabled,true);await local('/slow off',/Slow mode off/);
  await local('/effort low',/Thinking set to low/);assert.equal((await rpc('get_state')).data.thinkingLevel,'low');
  await local('/fast nonsense',/Usage: \/fast/); await rpc('set_model',{provider:'local-proof',modelId:'audit'});
  await local('/fast on',/unavailable for/);assert.equal((await rpc('get_state')).data.fastModeEnabled,false);
  await local('/plan on',/Plan mode on\./);
  await local('/plan off',/Plan mode off\./);
  // Text/report actions use the actual dispatcher. Refusal branches are intentional for operations that
  // would open external UI, touch credentials, publish data, or create a worktree.
  await writeFile(join(cwd,'.omp','commands','reload-proof.md'),'Discovered after startup: $ARGUMENTS\n');
  for(const [line,answer] of [
    ['/model',/Current model: local-proof\/audit/], ['/models',/Current model: local-proof\/audit/], ['/switch',/Current model: local-proof\/audit/],
    ['/security status',/Security is disabled/], ['/advisor configure',/only available in the interactive TUI/],
    ['/export --copy',/Use \/dump/], ['/trace',/No session file yet/], ['/dump',/## Configuration\s+Model: local-proof\/audit/],
    ['/share',/HTTP 403 \(Private fixture refuses sharing\)/], ['/browser visible',/Browser capability is disabled/],
    ['/computer off',/Computer use (?:disabled for this session|is unavailable)/],
    ['/skillful off',/Skill listing disabled for this session/], ['/skillful status',/Skill listing: off/],
    ['/extended-context status',/Extended context is (?:on|off)/], ['/prewalk off',/Prewalk already off/],
    ['/modelpreset list',/No model presets saved/], ['/sampling temperature 0.3',/temperature: 0\.3/], ['/sampling',/temperature: 0\.3/],
    ['/todo append audit checklist',/Appended to Audit: Checklist/], ['/todo done checklist',/Checklist/i],
    ['/session info',/CWD: .*workspace/], ['/session delete',/No session file to delete \(in-memory session\)/], ['/jobs',/No background jobs running/],
    ['/usage invalid-operand',/Usage: \/usage \[show\|reset/], ['/stats --unsupported',/Unknown option: --unsupported/],
    ['/perf 0',/Usage: \/perf \[days\]/], ['/changelog last 1',new RegExp(`^## \\[${version.replaceAll('.', '\\.')}\\]`)],
    ['/commit',/needs the eval tool and the `commit.enabled` setting/], ['/ssh list',/No SSH hosts configured/],
    ['/compact shake ignored-focus',/does not take focus instructions/],
    ['/shake images',/No images in the model context/], ['/handoff --local',/No recorded task to hand off/], ['/retry',/Nothing to retry/],
    ['/memory unknown',/Usage: \/memory/], ['/pin',/Session pinned/], ['/unpin',/Session unpinned/],
    ['/wt invalid..branch',/Invalid branch name/], ['/worktree invalid..branch',/Invalid branch name/],
    ['/marketplace help',/Marketplace commands:/], ['/plugins',/No plugins installed/], ['/plugin',/No plugins installed/],
    ['/reload keep',/^Reloaded[.;] [\s\S]*Extension hooks and tools are unchanged/],
    ['/refresh',/^(?:Applied the held context changes\.|Nothing to apply; the model already has the current context\.)/],
    ['/force absent-fixture-tool',/Tool "absent-fixture-tool" is not currently active/], ['/force: absent-fixture-tool',/Tool "absent-fixture-tool" is not currently active/],
    ['/forget-approvals',/Remembered approvals forgotten/],
    ...(atLeast('19.8.12') ? [['/text-tools',/Text tool calls for local-proof\/audit: off/]] : []),
    ...(atLeast('19.8.13') ? [['/dose',/does not take neuron doses/]] : []),
    ['/goal',/Usage: \/goal <objective>/], ['/loop',/Loop mode enabled/], ['/loop',/Loop mode disabled/],
  ]) await t.test(line,()=>local(line,answer));
  assert.equal(rejectedShares,1,'the disposable receiver refused the only share attempt');
  // /fresh rotates the provider-side id, so the RPC input guard marks the otherwise successful
  // command aborted. Distinguish that ticket from an aborted model turn or a new transcript.
  {const original=(await rpc('get_state')).data;const before=requests.length;
   const {start,id}=await rpc('prompt',{message:'/fresh'});const result=await wait(start,f=>f.type==='prompt_result'&&f.id===id);
   assert.match(frames.slice(start).filter(f=>f.type==='command_output').map(f=>f.text).join('\n'),/Fresh provider session started/);
   assert.equal(result.status,'aborted');assert.equal((await rpc('get_state')).data.sessionId,original.sessionId);
   assert.equal(requests.length,before);}
  // With native default title.icons, even a caller-supplied title goes to the title model for a
  // decorative card. The scripted loopback returns no valid card; the literal title is retained.
  {const before=requests.length;const {start,data}=await rpc('prompt',{message:'/rename native-fixture-title'});
   assert.equal(data.agentInvoked,false);assert.ok(frames.slice(start).some(f=>f.type==='command_output'&&f.text.includes('Session renamed to native-fixture-title')));
   assert.ok(requests.slice(before).some(r=>r.messages.some(m=>m.role==='user'&&JSON.stringify(m.content).includes('native-fixture-title'))));}
  assert.equal((await rpc('get_state')).data.sessionName,'native-fixture-title');
  assert.equal((await rpc('get_state')).data.todoPhases[0].tasks[0].status,'completed');
  const extra=join(root,'extra');await mkdir(extra);
  await local('/add-dir '+extra,/Added .*extra/);await local('/dirs',/extra/);
  await local('/remove-dir '+extra,/Removed .*extra/);assert.doesNotMatch(await local('/dirs',/working directory/),/extra/);
  await local('/mcp',/\/mcp list/);await local('/mcp help',/\/mcp add/);await local('/mcp list',/seed \| stdio \| enabled/);
  const q=p=>`"${p.replaceAll('\\','/')}"`;
  await local(`/mcp add audit --scope user -- ${q(process.execPath)} ${q(fixture)}`,/Added MCP server "audit" \(user\)/);
  await local('/mcp list',/audit \| stdio \| enabled/);await local('/mcp test audit',/connected \(1 tools\).*audit_echo/s);
  // POMP rejects this ambiguous spelling; the raw engine connects to audit, not "audit extra".
  await local('/mcp test audit extra',/Server "audit" connected/);
  await local('/mcp resources',/audit\/audit:\/\/document/);await local('/mcp prompts',/audit\/fixture-prompt/);
  await local('/mcp disable audit',/disabled/);await local('/mcp list',/audit \| stdio \| disabled/);
  await local('/mcp enable audit',/enabled/);await local('/mcp reauth missing',/not found/);
  for(const verb of ['unauth','notifications','reconnect'])await local('/mcp '+verb+' audit',/TUI/);
  await local('/mcp reload',/MCP runtime reload requested/);
  const after=(await rpc('get_available_commands')).data.commands;
  assert.ok(!after.some(row=>row.name==='audit:fixture-prompt'),'native reload must not claim to connect newly configured servers');
  await local('/mcp rm audit --scope user',/Removed server/);assert.doesNotMatch(await local('/mcp list',/seed \| stdio \| enabled/),/^audit \|/m);
  assert.ok(after.some(row=>row.name==='audit-file'&&row.source==='file'));assert.match(await modelInput('/audit-file file-arg'),/Expanded local command: file-arg/);
  assert.ok(after.some(row=>row.name==='reload-proof'&&row.source==='file'),'reload keep picks up a new file command');
  assert.match(await modelInput('/reload-proof new-command'),/Discovered after startup: new-command/);
  assert.ok(after.some(row=>row.name==='skill:audit-skill'&&row.source==='skill'));const skill=await modelInput('/skill:audit-skill isolated-skill-argument');assert.match(skill,/Fixture skill instruction from disk/);assert.match(skill,/isolated-skill-argument/);
  assert.ok(after.some(row=>row.name==='seed:fixture-prompt'&&row.source==='mcp_prompt'),'startup MCP prompt in native catalogue');
  assert.match(await modelInput('/seed:fixture-prompt prompted-topic'),/Resolved fixture prompt: prompted-topic/);
  // The native catalogue includes this, but the colon parser dispatches the /tools builtin first.
  assert.ok(after.some(row=>row.name==='tools:fixture-prompt'&&row.source==='mcp_prompt'),JSON.stringify(after.filter(row=>row.source==='mcp_prompt')));
  await local('/tools:fixture-prompt wrong-target',/^\* read$/m);
  assert.match(await modelInput('/green'),/current branch CI green/);assert.match(await modelInput('/hotkeys'),/^\/hotkeys$/m);
  assert.match(await modelInput('/pomp-review fixed-test-focus'),/with this focus: fixed-test-focus/);
  {const start=frames.length;const execution=modelInput('/review');
   const selected=await wait(start,f=>f.method==='select');const value=selected.options.find(s=>s.includes('Custom review'));assert.ok(value);
   child.stdin.write(JSON.stringify({type:'extension_ui_response',id:selected.id,value})+'\n');
   const editor=await wait(start,f=>f.method==='editor');child.stdin.write(JSON.stringify({type:'extension_ui_response',id:editor.id,value:'native-review-test-focus'})+'\n');
   assert.match(await execution,/native-review-test-focus/);}
  // A direct literal skips annotation's source picker and reaches its terminal-only custom overlay.
  {const before=requests.length;const {start,id}=await rpc('prompt',{message:'/annotate "example text"'});await wait(start,f=>f.type==='prompt_result'&&f.id===id);
   assert.equal(requests.length,before);assert.ok(!frames.slice(start).some(f=>f.type==='extension_ui_request'&&['select','editor','input','form'].includes(f.method)));}
  assert.match(await modelInput('/ratchet isolated-flow'),/<ratchet-request>\s*isolated-flow\s*<\/ratchet-request>/);
  // The interview kickoff reaches the model as a hidden message carrying the rough goal.
  {const from=requests.length;const {id,start}=await rpc('prompt',{message:'/guided-goal fixture-objective'});await wait(start,f=>f.type==='prompt_result'&&f.id===id);
   assert.match(JSON.stringify(requests.slice(from).at(-1)?.messages??[]),/<rough-goal>[^<]*fixture-objective[^<]*<\/rough-goal>/);}
  // Last: relocating the real native session changes its cwd (the VS host has its own workspace).
  await local('/move '+extra,/Moved to .*extra/);await local('/session info',/CWD: .*extra/);
  await local('/cd '+cwd,/Moved to .*workspace/);await local('/session info',/CWD: .*workspace/);
  const offered=commands.filter(c=>c.source==='builtin').flatMap(c=>[c.name,...c.aliases??[]]);
  assert.deepEqual(offered.filter(name=>!exercised.has(name)),[],'every pinned builtin name and alias was actually submitted');
});
