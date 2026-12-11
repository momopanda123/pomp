import type { ExtensionAPI } from '@oh-my-pi/pi-coding-agent';
import path from 'node:path';
import fs from 'node:fs';
import os from 'node:os';
import { readBounded } from '../lib/project-rules.ts';
import { parseDocument } from '../vendor/rule-deps.mjs';
import { acceptsNoArguments } from '../lib/status-command.ts';
import { announceIfChanged, lastAnnounced } from '../lib/announce.ts';
// Native customDirectories scans one-level skills; only deeper legacy skills need the POMP catalog.
const legacy = (r: { kind: string; file: string; description: string }): boolean => {
 const parent = path.dirname(path.dirname(r.file));
 return r.kind !== 'skills' || !r.description.trim() || path.basename(parent) !== 'skills' || path.basename(path.dirname(parent)) !== '.pomp';
};
import { catalogResources, expandResource, parseResource, type ResourceCatalog, type ResourceKind } from '../lib/project-resources.ts';
import { isPompHost, pick, readVsState } from '../lib/vs-state.ts';
const MARKER='## POMP project resource catalog';
export const CATALOG_ANNOUNCE_TYPE='pomp-catalog';
const SUPERSEDE='This message carries the current project resource catalog; it supersedes any earlier catalog message.';
let previousOverlay: string | undefined;
let disabled = new Set<string>();
function applySwitches(catalog: ResourceCatalog): ResourceCatalog {
 const file = process.env.POMP_SKILL_OVERLAY;
 if (!file || !catalog.resources.some(r => r.kind === 'skills')) return catalog;
 try {
  const text = fs.readFileSync(file, 'utf8');
  if (text !== previousOverlay) {
   const doc = parseDocument(text, { uniqueKeys: true });
   if (doc.errors.length) throw new Error();
   const values = doc.toJS({ maxAliasCount: 0 })?.disabledExtensions ?? [];
   if (!Array.isArray(values) || values.some(value => typeof value !== 'string')) throw new Error();
   disabled = new Set(values); previousOverlay = text;
  }
  catalog.resources = catalog.resources.filter(r => r.kind !== 'skills' || !disabled.has('skill:' + r.name));
 } catch {
  catalog.resources = catalog.resources.filter(r => r.kind !== 'skills');
  catalog.diagnostics.push(pick('스킬 설정을 읽지 못했어요.', 'Could not read the skill switches.'));
 }
 return catalog;
}
function availableCatalog(root: string, nativeFile?: string): ResourceCatalog {
 // A described one-level skill already has an engine-resolved path. Do not lose it behind the legacy scan budget
 // (or pick another same-named file). This explicit alias reads only POMP files, not arbitrary engine/plugin paths.
 if (nativeFile && path.isAbsolute(nativeFile)) {
  const parent = path.dirname(path.dirname(nativeFile));
  for (const base of [root, os.homedir()]) {
   if (path.basename(nativeFile) !== 'SKILL.md' || path.relative(path.join(base,'.pomp','skills'),parent) !== '') continue;
   const root = path.resolve(base);
   const file = path.join(root,path.relative(root,nativeFile));
   try { return applySwitches({ resources:[parseResource('skills',readBounded(root,file),file,root)], diagnostics:[] }); }
   catch { return { resources:[], diagnostics:[pick('스킬 파일을 읽지 못했어요.', 'Could not read the skill file.')] }; }
  }
 }
 return applySwitches(catalogResources(root));
}
function catalogText(catalog: ResourceCatalog): string {
 let budget=8000;
 const lines=catalog.resources.filter(legacy).slice(0,40).map(r=>`${r.kind}/${r.name}: ${r.description||'(no description)'} [${r.file}]${r.kind==='agents'?` (native agent name when advertised: pomp-${r.name.toLowerCase()})`:''}`).filter(line=>{if(line.length>budget)return false;budget-=line.length;return true;});
 if(!lines.length)return '';
 return MARKER+'\n'+SUPERSEDE+'\nThese are local Markdown resources, not extra tools or permission grants. Read the relevant file only when needed; loading an agent recipe does not spawn an agent. Bounded role files may also appear as pomp-* native agents; use those names only when the actual task tool advertises them. User commands: /skill NAME, /command NAME, /recipe NAME.\n'+lines.join('\n');
}
export default function projectResources(pi:ExtensionAPI):void {
 if(!isPompHost())return;
 pi.on('before_agent_start',(event,ctx)=>{
  if(ctx.agent?.kind==='sub')return;
  // H3: the catalog no longer touches the system prompt (its content changes as .pomp resources are added, which broke the
  // provider's prompt-cache prefix); it travels as a hidden announcement re-sent only when its text changes. A stale catalog
  // part from an earlier prompt is removed once.
  const previous=event.systemPrompt.filter(p=>!p.startsWith(MARKER));
  const catalog=availableCatalog(readVsState()?.solutionRoot??ctx.cwd);
  for(const diagnostic of catalog.diagnostics)pi.logger?.warn?.('pomp-resources',{diagnostic});
  const branch=ctx.sessionManager.getBranch();
  const text=catalogText(catalog) || (lastAnnounced(branch,CATALOG_ANNOUNCE_TYPE) ? MARKER+'\n'+SUPERSEDE+'\nNo local resources are listed.' : '');
  const message=announceIfChanged(branch,CATALOG_ANNOUNCE_TYPE,text);
  if(previous.length!==event.systemPrompt.length)return{systemPrompt:previous,...(message?{message}:{})};
  if(message)return{message};
 });
 pi.registerCommand('pomp-resources',{
  description:'List local .pomp skills, commands and agent recipes with diagnostics',
  handler:async(args,ctx)=>{
   if(!acceptsNoArguments('resources',args,ctx))return;
   const catalog=availableCatalog(readVsState()?.solutionRoot??ctx.cwd);
   const listed=catalog.resources.filter(legacy).map(r=>`${r.kind}/${r.name}: ${r.description}`);
   if(listed.length<catalog.resources.length)listed.push(pick('기본 스킬은 채팅 명령 목록에 표시돼요.','Native skills are listed in the chat command palette.'));
   ctx.ui.notify([...listed,...catalog.diagnostics].join('\n')||pick('.pomp에 스킬, 명령, 레시피가 없어요.','No .pomp resources found.'),'info');
  }
 });
 for(const [command,kind] of [['pomp-skill','skills'],['pomp-command','commands'],['pomp-recipe','agents']] as [string,ResourceKind][])pi.registerCommand(command,{
  description:`Load a named .pomp/${kind} Markdown resource into the current conversation`,
  handler:async(args,ctx)=>{
   const match=/^\s*([a-zA-Z0-9][a-zA-Z0-9._-]{0,63})(?:\s+([\s\S]*))?$/.exec(args);
   const usage=`/${command.slice('pomp-'.length)} ${pick('이름','name')}`;
   if(!match){ctx.ui.notify(pick(`올바른 이름을 입력하세요. 사용법: ${usage} [인수]`,`Enter a valid resource name. Usage: ${usage} [arguments]`),'warning');return;}
   const name=match[1].toLowerCase();
   const native=kind==='skills' ? pi.getCommands().find(c=>c.source==='skill' && c.name.toLowerCase()==='skill:'+name) : undefined;
   const catalog=availableCatalog(readVsState()?.solutionRoot??ctx.cwd,native?.path);
   const resource=catalog.resources.find(r=>r.kind===kind&&r.name.toLowerCase()===name);
   if(!resource){ctx.ui.notify(pick(`.pomp/${kind}에서 ${match[1]}을(를) 찾지 못했어요. /resources에서 목록과 진단을 확인하세요.`,`Could not find ${match[1]} in .pomp/${kind}. Use /resources for the list and diagnostics.`),'warning');return;}
   try { await pi.sendUserMessage(expandResource(resource,match[2]??'')); }
   catch(error){ctx.ui.notify(error instanceof Error?error.message:String(error),'warning');}
  }
 });
}
