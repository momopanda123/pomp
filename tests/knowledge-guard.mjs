// node --test tests/knowledge-guard.mjs — exercise the actual pre-approval hook, never execute the requested operations.
import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { createRequire } from 'node:module';

// The extension's bundled YAML reader uses the CommonJS built-ins provided by the native runtime.
globalThis.require = createRequire(import.meta.url);
const { default: permissions } = await import('../src/Pomp.OmpExtension/extensions/permissions.ts');
delete globalThis.require;
const { default: preEdit } = await import('../src/Pomp.OmpExtension/extensions/pre-edit.ts');

function fixture(t,native=false) {
 const sandbox=mkdtempSync(join(tmpdir(),'pomp-guard-'));
 t.after(()=>rmSync(sandbox,{recursive:true,force:true,maxRetries:3}));
 const root=join(sandbox,'project'),home=join(sandbox,'home'),data=join(sandbox,'profile'),base=join(sandbox,'copies');
 const member=native?join(base,'acp-worker','solution'):join(base,'agent','m');
 for(const folder of [join(root,'.pomp','local'),join(home,'.pomp'),data,member])mkdirSync(folder,{recursive:true});
 for(const [key,value] of Object.entries({POMP_HOST:'1',POMP_USER_HOME:home,POMP_DATA_DIR:data,POMP_WORKTREE_BASE:base,
  POMP_NATIVE_WORKER:native?'1':'0',POMP_SOLUTION_ROOT:native?member:root,POMP_NATIVE_POLICY_ROOT:root})){
  const previous=process.env[key];
  t.after(()=>{if(previous===undefined)delete process.env[key];else process.env[key]=previous;});
  process.env[key]=value;
 }
 let hook;
 permissions({on(name,handler){if(name==='tool_call')hook=handler;},registerCommand(){}});
 const call=(toolName,input,cwd=root,kind='main')=>hook({toolName,input},{cwd,agent:{kind}});
 return {root,home,data,member,call};
}

test('a native worker cannot write over unsaved Visual Studio edits, and its isolated copy stays writable',t=>{
 const {root,member}=fixture(t,true);
 // The worker reads only the editor snapshot from the parent, keeping its own state folder.
 const state=join(root,'..','worker-state'),dirty=join(root,'src','Dirty.cs');
 for(const folder of [state,join(root,'src'),join(member,'src')])mkdirSync(folder,{recursive:true});
 writeFileSync(dirty,'');writeFileSync(join(member,'src','Dirty.cs'),'');
 const publish=isDirty=>writeFileSync(join(state,'vs-state.json'),JSON.stringify({solutionRoot:root,openDocuments:[{path:dirty,isDirty}]}));
 publish(true);
 for(const [key,value] of Object.entries({POMP_STATE_DIR:member,POMP_WORKER_EDITOR_STATE:join(state,'vs-state.json'),POMP_PRE_EDIT_MODE:'block'})){
  const previous=process.env[key];
  t.after(()=>{if(previous===undefined)delete process.env[key];else process.env[key]=previous;});
  process.env[key]=value;
 }
 let hook;const commands=[];
 preEdit({on(name,handler){if(name==='tool_call')hook=handler;},registerCommand(name){commands.push(name);}});
 // The host refuses a worker that does not advertise the guard.
 assert.deepEqual(commands,['pomp-guard']);
 const call=(toolName,input,cwd)=>hook({toolName,input},{cwd});
 const writes=path=>[['write',{path,content:''}],['edit',{input:`[${path}#aaaa]\nREM`}],['ast_edit',{paths:[path]}],
  ['lsp',{action:'rename',file:path,new_name:'Other'}],['lsp',{action:'rename_file',file:path,new_name:'Other.cs'}]];
 for(const [toolName,input] of writes('src/Dirty.cs')){
  assert.equal(call(toolName,input,root)?.block,true,toolName);
  // The same relative name in the worker's copy is another file.
  assert.equal(call(toolName,input,member),undefined,toolName);
 }
 for(const [toolName,input] of writes(dirty))assert.equal(call(toolName,input,member)?.block,true,`${toolName} from the copy`);
 assert.equal(call('ast_edit',{paths:['src']},root)?.block,true);
 assert.equal(call('write',{path:'src/Clean.cs',content:''},root),undefined);
 // The host keeps the file current: a saved document is writable again.
 publish(false);
 assert.equal(call('write',{path:dirty,content:''},root),undefined);
 rmSync(join(state,'vs-state.json'));
 assert.equal(call('write',{path:dirty,content:''},root)?.block,true,'missing editor state cannot authorize a worker write');
});

for(const configured of [false,true])test(`native ACP worker protects both copies and uses the original policy (configured=${configured})`,t=>{
 const {root,home,data,member,call}=fixture(t,true);
 const policy=join(root,'.pomp','permissions.json');
 if(configured)writeFileSync(policy,JSON.stringify({version:1,default:'deny',rules:[{tool:'*',effect:'allow'}]}));
 mkdirSync(join(member,'.pomp'));
 writeFileSync(join(member,'.pomp','permissions.json'),JSON.stringify({version:1,default:'deny',rules:[]}));
 const write=path=>call('write',{path,content:''},member);
 assert.equal(write('src/file.cs'),undefined);
 for(const path of ['.pomp/knowledge.v3.json','.pomp/knowledge/notes.md',join(root,'.pomp','knowledge.json'),join(root,'.pomp','knowledge','team.md'),join(root,'.pomp','knowledge.v3.json'),
  join(member,'.pomp','local','knowledge-order.v3.json'),join(member,'.pomp','local','knowledge.lock'),join(home,'.pomp','knowledge.v3.json'),join(home,'.pomp','knowledge','mine.md'),'~/.pomp/knowledge.json','~/.pomp/knowledge/mine.md',
  join(data,'knowledge-v2','d'.repeat(64)+'.json')]){
  assert.equal(write(path)?.block,true,path);
  assert.equal(call('move',{source:'notes.json',destination:path},member)?.block,true,path);
 }
 assert.equal(call('write',{path:'notes.json'},root)?.block,true);
 writeFileSync(policy,JSON.stringify({version:1,default:'deny',rules:[{tool:'write',effect:'allow',paths:['src']}]}));
 assert.equal(write('notes.json')?.block,true);
 assert.equal(write(join(member,'src','file.cs')),undefined);
});

for(const configured of [false,true])test(`knowledge writes never reach ordinary approval (${configured?'allow-all project policy':'no project policy'})`,t=>{
 const {root,home,data,member,call}=fixture(t);
 if(configured)writeFileSync(join(root,'.pomp','permissions.json'),JSON.stringify({version:1,default:'deny',rules:[{tool:'*',effect:'allow'}]}));
 const mine=join(home,'.pomp','knowledge.v3.json'),project='.pomp/knowledge.v3.json';
 const denied=(tool,args,...context)=>assert.equal(call(tool,args,...context)?.block,true,`${tool}: ${JSON.stringify(args)}`);
 for(const path of [project,'.pomp/knowledge.json','.pomp/knowledge/notes.md','.pomp/knowledge/sub/a.md','.pomp/knowledge','src/../.pomp/knowledge.v79.json','.POMP\\KNOWLEDGE.V3.JSON',
  '.pomp/local/knowledge.json','.pomp/local/knowledge.lock','.pomp/local/knowledge.backup.json','~/.pomp/knowledge.backup.json','~/.pomp/knowledge.lock','~/.pomp/knowledge/personal.md','.pomp/local/knowledge-order.v3.json','.pomp/local/knowledge-sessions.json',
  '~/.pomp/knowledge.v3.complete',mine,pathToFileURL(mine).href,
  '.pomp/local/knowledge-backups/original.bak','~/.pomp/knowledge/knowledge-backups/mine.bak',
  '~/.pomp/knowledge-backups','~/.pomp/knowledge-backups/mine.bak',
  join(data,'knowledge-v2','a'.repeat(64)+'.json'),join(data,'knowledge','0'.repeat(64)+'.json')]){
  denied('write',{path,content:''});
  denied('edit',{input:`[ordinary.txt#aaaa]\nREM\n[${path}#baba]\nREM`},root,'sub');
 }
 denied('edit',{input:'@@:open README\n@@:find\nx\n@@:rep\ny\n@@:open ".pomp/knowledge.v3.json"\n@@:find\na\n@@:rep\nb'});
 denied('edit',{input:`[ordinary.txt#1234]\nMV ${project}`});
 denied('apply_patch',{input:`*** Begin Patch\n*** Update File: file\n*** Move to: ${mine}\n*** End Patch`});
 denied('edit',{path:'ordinary.txt',edits:[{op:'update',rename:project}]});
 denied('move',{source:project,destination:'backup.json'});
 denied('delete',{files:[...Array(110).fill('notes.txt'),{path:project}]});
 denied('delete',{files:[{path:join(home,'.pomp','knowledge-backups','mine.bak')}]},member,'sub');
 denied('lsp',{action:'rename_file',file:'.pomp/new.json',new_name:'knowledge.v3.json'});
 denied('ast_edit',{paths:['ordinary.json',project]});
 denied('rename_project_file',{path:'.pomp/copy.json',newName:'knowledge.json'});
 denied('edit_buffer_hashline',{input:`[${project}#a0a0]\nCUT 1.=1`});
 denied('write',{path:project},member,'sub');
 denied('write',{path:join(root,project)},member,'sub');
 denied('write',{path:mine},member,'sub');
 symlinkSync(join(root,'.pomp'),join(root,'alias'),'junction');
 denied('write',{path:'alias/knowledge.v9.json'});
 writeFileSync(join(root,project),'{}');
 denied('ast_edit',{paths:['.pomp/*.json']});
 mkdirSync(join(root,'.pomp','knowledge'),{recursive:true});
 writeFileSync(join(root,'.pomp','knowledge','notes.md'),'hello');
 denied('ast_edit',{paths:['.pomp/knowledge/*.md']});

 for(const [tool,input] of [
  ['write',{path:'README.md',content:`File: ${project}\nPath: ${mine}`}],
  ['write',{path:'fixtures/.pomp/knowledge.v3.json',content:'example'}],
  ['write',{path:'fixtures/.pomp/knowledge/example.md',content:'example'}],
  ['write',{path:'.pomp/knowledge-notes.md',content:'example'}],
  ['write',{path:'.pomp/knowledge.v3.json.example'}],['write',{path:'.pomp/permissions.json'}],
  ['write',{path:'local://.pomp/knowledge.json'}],['read',{path:project}],['read',{path:'.pomp/knowledge/notes.md'}],
  ['edit',{input:`@@:open ordinary.txt\n@@:find\nx\n@@:rep\nMV ${project}\n*** Delete File: ${mine}`}],
  ['edit',{path:'ordinary.txt',new_string:project}],['ast_edit',{paths:['*.cs'],replacement:project}],
  ['lsp',{action:'rename_file',file:project,new_name:'backup',apply:false}],
  ['manage_knowledge',{action:'add',tag:project,text:mine}],['propose_knowledge',{tag:'docs',text:project}],
 ])assert.equal(call(tool,input),undefined,`${tool}: ${JSON.stringify(input)}`);
});
