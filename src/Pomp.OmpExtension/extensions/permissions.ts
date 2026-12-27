import type { ExtensionAPI } from '@oh-my-pi/pi-coding-agent';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { createHash } from 'node:crypto';
import { isPompHost, matchDirtyScopes, offeredHostTools, pick, scopeVariants, toAbsolute } from '../lib/vs-state.ts';
import { readBounded } from '../lib/project-rules.ts';
import { validatePolicyRelativePath } from '../lib/policy-path.ts';
import { EDIT_PLAN_TOOL, mutationTargets, TEAM_MESSAGE_TOOL, WORKER_HOST_TOOLS } from '../lib/tool-targets.ts';
import { PLAN_HOST_TOOLS, readOnlyToolAllowed } from './plan-guard.ts';
interface Rule { tool: string; effect: 'allow' | 'deny'; paths?: string[]; commands?: string[] }
interface Policy { version: 1; default: 'deny'; requireSandbox?: boolean; requireReviewedEdits?: boolean; rules: Rule[] }
export interface PolicyDecision { configured: boolean; allowed: boolean; reason: string; fingerprint?: string }
export function parsePolicy(text: string): Policy {
 const policy=JSON.parse(text.replace(/^\uFEFF/,'')) as Policy;
 if(!policy||policy.version!==1||policy.default!=='deny'||!Array.isArray(policy.rules)||policy.rules.length>100)throw new Error('Policy needs version:1, default:"deny", and at most 100 rules');
 if(Object.keys(policy).some(key=>!['version','default','requireSandbox','requireReviewedEdits','rules'].includes(key)))throw new Error('Unknown permission policy field');
 if(policy.requireReviewedEdits!==undefined&&typeof policy.requireReviewedEdits!=='boolean')throw new Error('requireReviewedEdits must be boolean');
 if(policy.requireSandbox!==undefined&&typeof policy.requireSandbox!=='boolean')throw new Error('requireSandbox must be boolean');
 for(const rule of policy.rules){
  if(!rule||typeof rule.tool!=='string'||!/^(?:\*|[a-zA-Z0-9_.:-]{1,100})$/.test(rule.tool)||!['allow','deny'].includes(rule.effect))throw new Error('Invalid permission rule');
  if(Object.keys(rule).some(key=>!['tool','effect','paths','commands'].includes(key)))throw new Error('Unknown rule field');
  for(const key of ['paths','commands'] as const)if(rule[key]!==undefined&&(!Array.isArray(rule[key])||rule[key]!.length===0||rule[key]!.length>30||rule[key]!.some(value=>typeof value!=='string'||!value||value.length>4096||value.includes('\0'))))throw new Error('Invalid '+key+' constraint');
  for(const folder of rule.paths??[]){if(path.isAbsolute(folder)||/^[A-Za-z]:/.test(folder)||folder.startsWith('\\')||folder.split(/[\\/]/).includes('..'))throw new Error('Allowed paths must be workspace-relative files or directories');validatePolicyRelativePath(folder);}
 }
 return policy;
}
function targetPaths(tool: string, input: unknown): string[] {
 if(!input||typeof input!=='object')return[];
 const args=input as Record<string,unknown>;const result:string[]=[];
 for(const key of ['path','file','file_path','filePath','source','destination','oldPath','newPath'])if(typeof args[key]==='string')result.push(args[key] as string);
 if(Array.isArray(args.files))for(const file of args.files.slice(0,101)){
  if(typeof file==='string')result.push(file);else if(file&&typeof file.path==='string')result.push(file.path);
 }
 if(Array.isArray(args.paths))for(const value of args.paths.slice(0,101))if(typeof value==='string')result.push(value);
 // A move or rename writes its destination too (hashline `MV`, `*** Move to`, `edits[].rename`, `lsp rename_file`): a path rule
 // judges it like the file it starts from. The host mirror is ProjectExecutionPolicy.PathsMatch.
 if(tool==='edit'||tool==='apply_patch')for(const file of mutationTargets(tool,input)?.files??[])if(!result.includes(file))result.push(file);
 if(tool==='lsp'&&args.action==='rename_file'&&typeof args.new_name==='string')result.push(args.new_name);
 return result;
}

// These are disk reservations, not permission rules. They hold for both agents and
// isolated members, even with no policy file, and do not inspect source or diff text.
const store = /^knowledge(?:\.v\d+|\.backup)?\.(?:json|complete|lock)(?:\.lock)?$/i;
const localStore = /^knowledge[^/\\]*\.(?:json|complete|lock)(?:\.lock)?$/i;
const legacyStore = /^[0-9a-f]{64}\.json(?:\.lock)?$/i;
const legacyFolders = ['knowledge','knowledge-v2','knowledge-sessions','knowledge-order'];
const win = path.win32;

function diskKey(value:string):string {
 return value.replace(/^\\\\\?\\UNC\\/i,'\\\\').replace(/^\\\\\?\\/,'').replaceAll('\\','/')
  .replace(/:(?![/\\])[^/]*$/,'').replace(/[ .\/]+$/,'').toLowerCase();
}

// Resolve junctions, symlinks and short names. A create can have one or more
// missing components below the alias; resolve the nearest existing ancestor.
function realKey(absolute:string):string|undefined {
 const file=path.sep==='\\'?absolute:absolute.replaceAll('\\','/');
 for(let current=file;;current=path.dirname(current)){
  try{return diskKey(fs.realpathSync.native(current)+file.slice(current.length));}
  catch(error){
   if((error as NodeJS.ErrnoException).code!=='ENOENT'||path.dirname(current)===current)return;
  }
 }
}

function changesKnowledge(root:string,policyRoot:string,tool:string,input:unknown):boolean {
 if(!input||typeof input!=='object')return false;
 const args=input as Record<string,unknown>;
 const targets=mutationTargets(tool==='edit_buffer_hashline'?'edit':tool,input);
 if(!targets&&!['rename_project_file','remove_project_file','add_project_file','move','delete','rename'].includes(tool))return false;
 if(tool==='lsp'&&!targets?.files.length&&!targets?.scopes.length)return false;

 const home=process.env.POMP_USER_HOME||os.homedir();
 const data=process.env.POMP_DATA_DIR||(process.env.LOCALAPPDATA&&path.join(process.env.LOCALAPPDATA,'Pomp'));
 const directories=new Map<string,{dir:string;pattern:RegExp}>();
 const protectedTrees:{key:string;dir:string}[]=[];
 function protect(dir:string,pattern:RegExp):void {
  directories.set(diskKey(dir),{dir,pattern});
 }
 function protectTree(dir:string):void {
  const key=diskKey(dir);
  if(!protectedTrees.some(entry=>entry.key===key))protectedTrees.push({key,dir});
 }
 function project(workspace:string):void {
  protect(path.join(workspace,'.pomp'),store);
  protectTree(path.join(workspace,'.pomp','knowledge'));
  protectTree(path.join(workspace,'.pomp','local','knowledge-backups'));
  protect(path.join(workspace,'.pomp','local'),localStore);
 }
 project(policyRoot);
 if(root!==policyRoot){
  // Members can also run from a subfolder of <base>/<id>/m.
  const base=process.env.POMP_NATIVE_WORKER==='1'?undefined:process.env.POMP_WORKTREE_BASE;
  project(base&&isolatedCopy(root,base,'sub')?path.join(base,path.relative(base,root).split(path.sep)[0],'m'):root);
 }
 protect(path.join(home,'.pomp'),store);
 protectTree(path.join(home,'.pomp','knowledge'));
 protectTree(path.join(home,'.pomp','knowledge-backups'));
 if(data)for(const folder of legacyFolders)protect(path.join(data,folder),legacyStore);

 function reserved(key:string):boolean {
  if(protectedTrees.some(tree=>key===tree.key||key.startsWith(tree.key+'/')))return true;
  const slash=key.lastIndexOf('/');
  return directories.get(key.slice(0,slash))?.pattern.test(key.slice(slash+1))===true;
 }
 function blocked(value:unknown):boolean {
  if(typeof value!=='string')return false;
  const target=value.trim().replace(/^"(.*)"$/,'$1');
  const absolute=toAbsolute(/^~[/\\]/.test(target)?home+target.slice(1):target,root);
  if(!absolute)return false;
  const key=diskKey(absolute);
  if(reserved(key))return true;
  const actual=realKey(absolute);
  return !!actual&&actual!==key&&reserved(actual);
 }

 if(targets?.files.some(blocked))return true;
 if(targets?.scopes.length){
  let recursive=false;
  for(const entry of targets.scopes)for(const scope of scopeVariants(entry,root)){
   if(blocked(scope))return true;
   if(!recursive){
    const absolute=toAbsolute(scope,root);
    if(absolute)recursive=/[*?[\]{}]/.test(scope)||!!fs.statSync(path.sep==='\\'?absolute:absolute.replaceAll('\\','/'),{throwIfNoEntry:false})?.isDirectory();
   }
  }
  if(recursive&&coveredByScope(targets.scopes))return true;
 }
 function coveredByScope(scopes:string[]):boolean {
  // Scope edits and directory renames can reach existing files they do not name
  // individually. Compare using the same glob semantics as the editor guard.
  const docs=[];
  for(const [key,{dir,pattern}] of directories){
   let files:string[];
   try{files=fs.readdirSync(dir);}
   catch(error){
    if((error as NodeJS.ErrnoException).code==='ENOENT')continue;
    throw error;
   }
   for(const name of files)if(pattern.test(name)){
    const file=key+'/'+name.toLowerCase();
    docs.push({display:file,keys:[file]});
   }
  }
  for(const {key,dir} of protectedTrees){
   const stack=[{disk:key,real:dir}];
   while(stack.length){
    const current=stack.pop()!;
    let entries:fs.Dirent[];
    try{entries=fs.readdirSync(current.real,{withFileTypes:true});}
    catch(error){
     if((error as NodeJS.ErrnoException).code==='ENOENT'||(error as NodeJS.ErrnoException).code==='ENOTDIR')continue;
     throw error;
    }
    for(const entry of entries){
     const childKey=current.disk+'/'+entry.name.toLowerCase();
     if(entry.isDirectory())stack.push({disk:childKey,real:path.join(current.real,entry.name)});
     else docs.push({display:childKey,keys:[childKey]});
    }
   }
  }
  return docs.length>0&&matchDirtyScopes({docs},scopes,root).length>0;
 }
 if(tool==='lsp'){
  if(args.action!=='rename_file'||typeof args.new_name!=='string'||typeof args.file!=='string')return false;
  return blocked(args.new_name)||blocked(win.resolve(root,win.dirname(args.file),args.new_name));
 }
 if(tool==='rename_project_file'&&typeof args.path==='string'&&typeof args.newName==='string'
    &&blocked(win.join(win.dirname(args.path),args.newName)))return true;
 if(tool==='add_project_file'&&typeof args.project==='string'&&win.isAbsolute(args.project)&&typeof args.path==='string')
  return blocked(win.join(win.dirname(args.project),args.path));
 if((tool==='move'||tool==='rename'||typeof args.destination==='string')&&(blocked(args.source)||blocked(args.from)||blocked(args.to)))return true;
 if(((!targets||tool==='ast_edit')&&blocked(args.path))||blocked(args.file)||blocked(args.file_path)||blocked(args.filePath)
    ||blocked(args.destination)||blocked(args.oldPath)||blocked(args.newPath))return true;
 for(const key of ['files','paths','edits']){
  const entries=args[key];
  if(!Array.isArray(entries))continue;
  for(const entry of entries){
   if(typeof entry==='string'){
    if(key==='edits'||key==='paths'&&targets&&tool!=='write')continue;
    if(blocked(entry))return true;
   }
   else if(entry&&typeof entry==='object'&&(blocked(entry.path)||blocked(entry.rename)||blocked(entry.destination)))return true;
  }
 }
 return false;
}

function contained(root:string,target:string):boolean {
 const rel=path.relative(root,target);return rel===''||(!path.isAbsolute(rel)&&rel!=='..'&&!rel.startsWith('..'+path.sep));
}
function pathsMatch(root:string,folders:string[],tool:string,input:unknown,deny=false):boolean {
 const targets=targetPaths(tool,input);if(targets.length===0||targets.length>100)return deny;
 const matches=targets.map(value=>{
  if(value.includes('\0')||value.length>4096)return deny;
  if(/^[A-Za-z]:(?![\\/])/.test(value))return deny;
  const full=path.resolve(root,value);if(!contained(root,full))return deny;
  try{const relative=path.relative(root,full);if(relative)validatePolicyRelativePath(relative);}catch{return deny;}
  // Reject existing symlink/junction components, including directories for files not yet created.
  for(let p=full;;p=path.dirname(p)){
   try{if(fs.lstatSync(p).isSymbolicLink())return deny;}catch(error){if((error as NodeJS.ErrnoException).code!=='ENOENT')return deny;}
   if(p===root)break;
  }
  return folders.some(folder=>contained(path.resolve(root,folder),full));
 });
 return deny?matches.some(Boolean):matches.every(Boolean);
}
/**
 * An isolated team member's own copy (docs/architecture.md §8.11): a subagent whose working directory is `<base>\<id>\m` (or a
 * folder in it) under the host's worktree base. Anything else that differs from the workspace stays blocked.
 */
export function isolatedCopy(cwd:string,base:string|undefined,kind:unknown):boolean {
 if(!base||kind!=='sub')return false;
 const rel=path.relative(path.resolve(base),path.resolve(cwd));
 if(!rel||path.isAbsolute(rel))return false;
 const parts=rel.split(path.sep);
 return parts.length>=2&&parts[0]!=='..'&&parts[0]!==''&&parts[1]==='m'&&!parts.includes('..');
}
/**
 * `policyRoot` holds the policy file when it is not `root` itself (an isolated copy is judged by its workspace's file). `readOnlyTeam`: this
 * `run_team` call was admitted for a read-only request, so its members cannot edit.
 */
export function evaluatePolicy(root:string,tool:string,input:unknown,policyRoot?:string,readOnlyTeam=false):PolicyDecision {
 root=path.resolve(root);const policyDir=path.resolve(policyRoot??root);const file=path.join(policyDir,'.pomp','permissions.json');
 let configured=true;
 try{fs.lstatSync(file);}catch(error){if((error as NodeJS.ErrnoException).code==='ENOENT')configured=false;else return{configured:true,allowed:false,reason:'Project permission policy could not be inspected'};}
 try{
  if(changesKnowledge(root,policyDir,tool,input))return{configured,allowed:false,reason:pick(
   '지식 파일은 직접 변경할 수 없어요. 요청한 변경은 manage_knowledge로, 제안은 propose_knowledge로 처리하세요.',
   'Do not change knowledge files directly. Use manage_knowledge for requested changes or propose_knowledge for suggestions.')};
 }catch{return{configured,allowed:false,reason:'The file mutation targets could not be verified.'};}
 if(!configured)return{configured:false,allowed:true,reason:'No .pomp/permissions.json: the normal approvals apply.'};
 try{
  const text=readBounded(policyDir,file);const policy=parsePolicy(text);const fingerprint=createHash('sha256').update(text).digest('hex');
  if(policy.requireSandbox)return{configured:true,allowed:false,fingerprint,reason:'An OS-enforced sandbox was required, but this host does not provide one. Execution is blocked.'};
  if(policy.requireReviewedEdits && !readOnlyTeam && !(PLAN_HOST_TOOLS.has(tool) && offeredHostTools().has(tool))) {
   const action=input&&typeof input==='object'&&'action' in input?input.action:undefined;
   const readOnly=['read','grep','glob','find','ls','todo'].includes(tool)||(tool==='lsp'&&typeof action==='string'&&['diagnostics','definition','references','symbols','hover'].includes(action));
   if(!readOnly)return{configured:true,allowed:false,fingerprint,reason:'This project sets requireReviewedEdits. Writes, execution, child spawning and unknown tools are blocked.'};
  }
  const cwd=(input as {cwd?:unknown;workdir?:unknown})?.cwd??(input as {workdir?:unknown})?.workdir;
  if(cwd!==undefined&&(typeof cwd!=='string'||path.relative(root,path.resolve(root,cwd))!==''))return{configured:true,allowed:false,fingerprint,reason:'Project policy does not allow a tool-specific working-directory override.'};
  const matches=policy.rules.filter(rule=>{
   // Host workers do what `task` does: a rule that denies `task` denies them too. Allowing `task` does not allow them.
   if(rule.tool!=='*'&&rule.tool!==tool&&!(rule.tool==='task'&&rule.effect==='deny'&&WORKER_HOST_TOOLS.has(tool)))return false;
   // A wildcard path deny is about files: these two name none, so only a pathless or explicit rule stops them.
   if(rule.paths&&rule.tool==='*'&&rule.effect==='deny'&&(tool==='resolve'||tool===TEAM_MESSAGE_TOOL))return false;
   if(rule.paths&&!pathsMatch(root,rule.paths,tool,input,rule.effect==='deny'))return false;
   if(rule.commands){const command=(input as {command?:unknown})?.command;if(typeof command!=='string'||!rule.commands.includes(command))return false;}
   return true;
  });
  // A message to a teammate reaches no file or process, so it needs no allow rule; a deny rule still stops it (ProjectExecutionPolicy.CheckTool).
  // Applying an already admitted ast_edit (`resolve`) needs no allow rule either, and a newly imposed deny rule still wins.
  const allowed=!matches.some(rule=>rule.effect==='deny')&&(tool==='resolve'||matches.some(rule=>rule.effect==='allow')||(tool===TEAM_MESSAGE_TOOL&&offeredHostTools().has(tool)));
  return {configured:true,allowed,fingerprint,reason:allowed?'Eligible under project filter; normal host/provider approvals still apply.':'Denied by .pomp/permissions.json (deny rules win; unmatched tools default to deny).'};
 }catch(error){return{configured:true,allowed:false,reason:'Invalid or unreadable project permission policy; check its JSON schema, file size and direct-path access.'};}
}
function audit(tool:string,decision:PolicyDecision,pi:ExtensionAPI):void {
 // Use the host's existing logger/retention instead of making an unbounded source/command transcript.
 try{pi.logger?.info?.('pomp-permission-audit',{time:new Date().toISOString(),tool:tool.slice(0,100),allowed:decision.allowed,policy:decision.fingerprint??'invalid',reason:decision.reason});}catch{/* Logging failure must never disable a denial. */}
}
// The engine loads extension entry points separately. Share only the active turn
// and the one-use team grant inside this conversation's engine, not in its prompt.
const reviewKey = Symbol.for('pomp.reviewTurn');
type ReviewTurn = { active: boolean; allowRunTeam: boolean };
const review: ReviewTurn = (globalThis as typeof globalThis & { [reviewKey]?: ReviewTurn })[reviewKey]
 ??= { active: false, allowRunTeam: false };
export function isReadOnlyRequest(text: string): boolean {
 return text.includes('\n\n<pomp_read_only>Read only. Do not edit files or execute commands.</pomp_read_only>');
}
/** Whether the main conversation's current turn is a read-only request. */
export function isReviewTurnActive(): boolean {
 return review.active;
}
export function revokeHostTeamReview(): void {
 review.allowRunTeam = false;
}
/** Permits one host `run_team` invocation during a read-only team turn (the host forces members read-only). */
export function allowHostTeamReview(): void {
 review.allowRunTeam = true;
}

export default function projectPermissions(pi:ExtensionAPI):void {
 if(!isPompHost())return;
 // Private ACP workers are main agents. The host pins their exact copy as
 // POMP_SOLUTION_ROOT for live edits, separately from the original policy root.
 const native=process.env.POMP_NATIVE_WORKER==='1';
 const hostRoot=process.env.POMP_SOLUTION_ROOT;
 const policyRoot=native?process.env.POMP_NATIVE_POLICY_ROOT:hostRoot;
 if(native&&(!hostRoot||!policyRoot))throw new Error('Missing POMP worker workspace.');
 let localReview = false;
 pi.on('before_agent_start',(event,ctx)=>{
  if (isReadOnlyRequest(event.prompt)) {
   localReview = true;
   if (ctx.agent?.kind !== 'sub') review.active = true;
  }
 });
 function end(sub: boolean): void {
  localReview = false;
  if (!sub) { review.active = false; review.allowRunTeam = false; }
 }
 pi.on('agent_end',(event,ctx)=>{
  if (!('willContinue' in event) || event.willContinue !== true) end(ctx.agent?.kind === 'sub');
 });
 for (const name of ['session_switch','session_clear','session_branch','session_shutdown'] as const)
  pi.on(name,(_event,ctx)=>end(ctx.agent?.kind === 'sub'));
 pi.on('tool_call',(event,ctx)=>{
  let hostTeam = false;
  if (localReview || review.active) {
   hostTeam = ctx.agent?.kind === 'main' && event.toolName === 'run_team' && review.allowRunTeam === true;
   if (hostTeam) review.allowRunTeam = false;
   else if (!readOnlyToolAllowed(event.toolName, event.input) || event.toolName === 'request_goal_run')
    return {block:true,reason:'Read-only request. Explain or review without making changes, running commands or delegating work.'};
  }
  // The POMP plan card only asks the user; it has no project access. The subsequent edit still goes through every rule.
  if(event.toolName===EDIT_PLAN_TOOL)return;
  if(event.toolName==='reject')return;
  const isolated=!native&&!!hostRoot&&isolatedCopy(ctx.cwd,process.env.POMP_WORKTREE_BASE,ctx.agent?.kind);
  const decision=hostRoot && !isolated && path.relative(path.resolve(hostRoot),path.resolve(ctx.cwd))!==''
   ? {configured:true,allowed:false,reason:'The working directory differs from the connected POMP workspace.'}
   : evaluatePolicy(ctx.cwd,event.toolName,event.input,policyRoot,hostTeam);
  if(decision.configured)audit(event.toolName,decision,pi);
  if(!decision.allowed)return{block:true,reason:decision.reason};
 });
 pi.registerCommand('pomp-permissions',{
  description:'Show project tool-policy status without changing permissions',
  handler:async(_args,ctx)=>{
   const root=policyRoot??ctx.cwd;
   const decision=evaluatePolicy(root,'__status__',{});
   ctx.ui.notify(decision.configured?`${path.join(root,'.pomp','permissions.json')}\n${decision.fingerprint && !decision.reason.startsWith('An OS-enforced')?'Default deny tool filter loaded.':decision.reason}`:'No project permission file.','info');
  }
 });
}
