// node --test tests/chat-edit-choice.mjs — real packaged engine, temporary workspace, scripted local model.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { once, EventEmitter } from 'node:events';
import { createServer } from 'node:http';
import { createRequire } from 'node:module';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { pathToFileURL } from 'node:url';

// Use the real chat page and a disposable WebView transport instead of manufacturing the user's response.
async function openChat(temp) {
  const web = resolve('src/Pomp.WebUI');
  const { createServer } = await import(pathToFileURL(join(web,'node_modules/vite/dist/node/index.js')));
  const puppeteer = createRequire(resolve('.agents/webui/tools/package.json'))('puppeteer-core');
  const vite = await createServer({root:web,cacheDir:join(temp,'vite'),logLevel:'error',server:{host:'127.0.0.1',port:0}});
  await vite.listen();
  let browser;
  const close = async () => { try { await browser?.close(); } finally { await vite.close(); } };
  try {
    browser = await puppeteer.launch({executablePath:process.env.EDGE_PATH || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',headless:true,userDataDir:join(temp,'edge')});
    const page = await browser.newPage(); await page.setViewport({width:500,height:800});
    await page.goto(`http://127.0.0.1:${vite.httpServer.address().port}/?scenario=chat&locale=ko&autosend=0`);
    await page.waitForSelector('[data-testid="composer-input"]');
    const show=frame=>page.evaluate(({id,method,title,options})=>window.pompMockHost.emit({type:'dialog/request',payload:{requestId:id,method,title,options}}),frame);
    const reply=async frame=>{
      const sent=await page.waitForFunction(id=>window.pompMockHost.sent.find(m=>m.type==='dialog/respond' && m.payload.requestId===id)?.payload,{},frame.id);
      const {requestId,...response}=await sent.jsonValue(); assert.equal(requestId,frame.id);
      return response;
    };
    return {close, async answer(frame, option) {
      await show(frame);
      await page.waitForSelector('.request-card .option:not([disabled])',{visible:true});
      const buttons=await page.$$('.request-card .option');
      assert.deepEqual(await Promise.all(buttons.map(button=>button.evaluate(el=>el.innerText.trim()))),frame.options);
      if (option===undefined) await page.click('[data-testid="dialog-cancel"]');
      else await buttons[frame.options.indexOf(option)].click();
      return reply(frame);
    }, async type(frame, text) {
      await show(frame);
      await page.waitForSelector('[data-testid="dialog-ok"]:not([disabled])',{visible:true});
      await page.type('.request-card input.field',text);
      await page.keyboard.press('Enter');
      return reply(frame);
    }};
  } catch(error) { await close(); throw error; }
}

// The permission mode alone decides which tool calls the user is asked about; the plan card is the same in both.
for (const approval of ['yolo','always-ask']) test(`edit plans gate file edits only (${approval})`, { timeout: 90000 }, async t => {
  const temp = await mkdtemp(join(tmpdir(), 'pomp-edit-choice-'));
  const env = Object.fromEntries(['PATH','SystemRoot','ComSpec','PATHEXT','TEMP','TMP'].filter(k => process.env[k]).map(k => [k, process.env[k]]));
  const cwd = join(temp,'workspace'); await mkdir(cwd);
  for (const [key,dir] of Object.entries({HOME:'home',USERPROFILE:'home',APPDATA:'app',LOCALAPPDATA:'local',XDG_DATA_HOME:'data',XDG_CONFIG_HOME:'config',XDG_CACHE_HOME:'cache',XDG_STATE_HOME:'state',OMP_AGENT_DIR:'agent',PI_CODING_AGENT_DIR:'agent',PI_NATIVE_CACHE_DIR:'native'})) {
    env[key]=join(temp,dir); await mkdir(env[key],{recursive:true});
  }
  const file='example.js', contents=()=>readFile(join(cwd,file),'utf8');
  const original='value();\n', revised='roundValue();\n';
  await writeFile(join(cwd,file),original);
  env.POMP_QUESTIONS_FILE=join(temp,'questions.enabled'); await writeFile(env.POMP_QUESTIONS_FILE,'true');
  const plans=['호출부에서 반올림하지 않고 원래 값을 사용합니다.','호출부를 roundValue()로 변경합니다.'];
  const ownPlan='value() 호출을 지우고 설명 주석만 남깁니다.', ownResult='// explained\n';
  let step=0, attempt=0, mode='choose', selectedSeen=false, commandRan=false;
  const server=createServer(async (req,res)=>{
    if (req.url==='/v1/models') {res.setHeader('content-type','application/json'); return res.end(JSON.stringify({data:[{id:'test-model',context_length:65536,max_output_tokens:4096}]}));}
    if(req.url!=='/v1/chat/completions') return res.writeHead(404).end();
    let body=''; for await (const chunk of req) body+=chunk;
    const {messages,tools}=JSON.parse(body), names=(tools??[]).map(x=>x.function?.name);
    res.writeHead(200,{'content-type':'text/event-stream'});
    const chunk=(delta,finish_reason=null)=>res.write('data: '+JSON.stringify({id:'proof',object:'chat.completion.chunk',model:'test-model',choices:[{index:0,delta,finish_reason}]})+'\n\n');
    const finish=reason=>{chunk({},reason);res.end('data: [DONE]\n\n');};
    const text=()=>{chunk({role:'assistant',content:'Done.'}); finish('stop');};
    const call=(name,args)=>{chunk({role:'assistant',tool_calls:[{index:0,id:'step'+ ++attempt,type:'function',function:{name,arguments:JSON.stringify(args)}}]});finish('tool_calls');};
    if(!names.includes('write')) return text(); // Session title requests have no editing tools.
    switch(++step) {
      case 1:
        // The output differs from the command text, so a refusal that quotes the call cannot pass for a run.
        if(mode==='command') return call('bash',{command:'echo $((40+2))-ran'});
        return call('write',{path:file,content:mode==='off'?'direct':'premature'});
      case 2:
        if(mode==='command') { commandRan=JSON.stringify(messages.filter(m=>m.role==='tool').at(-1)??{}).includes('42-ran'); return text(); }
        if(mode==='off') return text();
        return call('choose_edit_plan',{plans});
      case 3: {
        const result=messages.filter(m=>m.role==='tool').at(-1);
        selectedSeen=JSON.stringify(result??{}).includes(mode==='own'?ownPlan:plans[1]);
        if (!selectedSeen || mode==='cancel') return call('write',{path:file,content:'ignored choice'});
        if (mode==='own') return call('edit',{input:`@@:open ${file}\n@@:find\n${revised.trimEnd()}\n@@:rep\n${ownResult.trimEnd()}`});
        return call('ast_edit',{paths:[file],ops:[{pat:'value()',out:'roundValue()'}]});
      }
      case 4: if(mode==='choose') return call('resolve',{reason:'Apply the selected approach.'}); return text();
      default: return text();
    }
  });
  server.listen(0,'127.0.0.1'); await once(server,'listening');
  Object.assign(env,{OMP_SKIP_SETUP:'1',PI_AUTO_QA:'0',PI_AUTO_QA_PUSH:'0',POMP_HOST:'1',POMP_LANGUAGE:'ko',POMP_LOCAL_MODELS:JSON.stringify([{id:'local-proof',name:'Loopback',address:`http://127.0.0.1:${server.address().port}/v1`}])});
  const version=(await readFile('engines/omp/engine.props','utf8')).match(/<PompOmpVersion>([^<]+)/)[1];
  const ext=resolve('src/Pomp.OmpExtension/extensions');
  // POMP's overlay is not used here; like it, make every tool a direct call under its own name.
  const config=join(temp,'tools.yml'); await writeFile(config,'tools:\n  commands: false\n');
  const child=spawn(process.env.POMP_TEST_ENGINE??resolve('artifacts/engines/omp',version,'omp.exe'),['--mode','rpc-ui','--cwd',cwd,'--session-dir',join(temp,'sessions'),'--config',config,'--no-extensions','--no-skills','--no-rules','--no-context-files','--approval-mode',approval,'-e',join(ext,'local-models.ts'),'-e',join(ext,'questions.ts'),'-e',join(ext,'live-edits.ts'),'--model','local-proof/test-model'],{cwd,env,windowsHide:true,stdio:'pipe'});
  const closed=once(child,'close'); let stderr=''; child.stderr.on('data',c=>stderr=(stderr+c).slice(-1500));
  const frames=[],changed=new EventEmitter(),approvals=[];
  createInterface({input:child.stdout}).on('line',line=>{
    const frame=JSON.parse(line); frames.push(frame); changed.emit('frame');
    if (frame.type!=='extension_ui_request') return;
    const reply=payload=>child.stdin.write(JSON.stringify({type:'extension_ui_response',id:frame.id,...payload})+'\n');
    if (frame.method==='confirm' && frame.title==='pomp-disk-edit-hold') reply({confirmed:true});
    // The permission mode's own approval card, answered like a user who allows the call.
    else if (frame.method==='select' && frame.title?.startsWith('Allow tool:')) { approvals.push(JSON.stringify(frame)); reply({value:frame.options[0]}); }
  });
  let chatPage;
  t.after(async()=>{child.stdin.end(); const kill=setTimeout(()=>child.kill(),2000); try { await closed; } finally {clearTimeout(kill);server.closeAllConnections();await new Promise(done=>server.close(done));await chatPage?.close();await rm(temp,{recursive:true,force:true,maxRetries:3});}});
  chatPage=await openChat(temp);
  const send=(type,id,payload={})=>child.stdin.write(JSON.stringify({type,id,...payload})+'\n');
  const wait=async(from,match)=>{
    const signal=AbortSignal.timeout(18000); let next=from;
    for(;;){while(next<frames.length){const f=frames[next++]; if(match(f))return f; if(f.type==='extension_error')assert.fail(JSON.stringify(f));}try{await once(changed,'frame',{signal});}catch{assert.fail(`No matching frame; ${stderr}; ${frames.slice(-8).map(f=>f.type+':'+(f.result?.content?.[0]?.text??f.status??'')).join(', ')}`);}}
  };
  await wait(0,f=>f.type==='ready');send('negotiate_protocol','hello',{protocolVersion:2});await wait(0,f=>f.id==='hello'&&f.success);
  const planCard=f=>f.type==='extension_ui_request'&&f.method==='select'&&!f.title?.startsWith('Allow tool:');
  for(mode of ['choose','cancel','own','command','off']){
    step=0; selectedSeen=false; commandRan=false; const start=frames.length, before=await contents();
    if(mode==='off') await writeFile(env.POMP_QUESTIONS_FILE,'false');
    send('prompt',mode,{message:`${mode}: fix ${file}`});
    if(mode==='choose'||mode==='cancel'||mode==='own'){
      const dialog=await wait(start,planCard);
      assert.deepEqual(dialog.options,[...plans,'직접 입력','변경하지 않기']); assert.equal(await contents(),before,'model wrote before the user answered');
      send('extension_ui_response',dialog.id,await chatPage.answer(dialog,mode==='cancel'?undefined:mode==='own'?'직접 입력':plans[1]));
      if(mode==='own'){
        const field=await wait(start,f=>f.type==='extension_ui_request'&&f.method==='input');
        assert.equal(await contents(),before,'opening the text card is not a decision');
        send('extension_ui_response',field.id,await chatPage.type(field,ownPlan));
      }
    }
    const result=await wait(start,f=>f.type==='prompt_result'&&f.id===mode);
    assert.ok(result.status==='completed'||(mode==='cancel'&&result.status==='aborted'),JSON.stringify(result));
    assert.equal(await contents(),mode==='choose'?revised:mode==='own'?ownResult:mode==='off'?'direct':before);
    if(mode==='command') {
      assert.ok(commandRan,'a command that edits nothing runs without an edit plan');
      assert.equal(frames.slice(start).some(planCard),false,'a command must not raise the plan card');
    }
    if(mode==='choose'||mode==='own') {
      assert.ok(selectedSeen,'the chosen option must reach the model');
      const applied=frames.slice(start).filter(f=>f.method==='notify' && f.message?.startsWith('pomp-disk-edit:'))
        .map(f=>JSON.parse(f.message.slice('pomp-disk-edit:'.length))).filter(n=>n.afterHash);
      assert.equal(applied.length,1,'Live must receive each applied AST or native edit once, not the preview');
      assert.equal(resolve(applied[0].path).toLowerCase(),join(cwd,file).toLowerCase());
      assert.equal(Buffer.from(applied[0].before,'base64').toString('utf8'),before);
      assert.equal(applied[0].afterHash,createHash('sha256').update(mode==='own'?ownResult:revised).digest('base64'));
    }
    await wait(start,f=>f.type==='session_settled');
  }
  assert.deepEqual(approvals.filter(a=>a.includes('choose_edit_plan')),[],'the plan card itself never needs a tool approval');
  assert.equal(approvals.some(a=>a.includes('premature')||a.includes('ignored choice')),false,'an edit the plan gate refuses is not offered for approval');
  assert.equal(approvals.length>0,approval==='always-ask','only the permission mode decides whether a tool call is asked about');
});
