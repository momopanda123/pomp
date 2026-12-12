import type { ExtensionAPI } from '@oh-my-pi/pi-coding-agent';
import { callableHostTools,isPompHost,pick } from '../lib/vs-state.ts';

export default function commands(pi:ExtensionAPI):void{
 if(!isPompHost())return;
 // Work › 코드 점검 shows who reported a finding: the host tool call does not say which agent made it, so the host hears it first, over
 // the main conversation's channel (a member's own UI may not reach the host). Never throws: omp would read that as a block of every tool.
 let mainUi:{notify:(message:string,type?:'info'|'warning'|'error')=>void}|undefined;
 pi.on('tool_call',(event,ctx)=>{
  try{
   const agent=(ctx as {agent?:{kind?:unknown;name?:unknown}}).agent;
   if(agent?.kind!=='sub')mainUi=ctx.ui;
   if(event.toolName!=='report_review_findings'||typeof event.toolCallId!=='string'||event.toolCallId.length>256)return undefined;
   const note={toolCallId:event.toolCallId,kind:agent?.kind==='sub'?'sub':'main',name:typeof agent?.name==='string'?agent.name.slice(0,64):''};
   (mainUi??ctx.ui).notify('pomp-review-reporter:'+Buffer.from(JSON.stringify(note)).toString('base64'),'info');
  }catch{}
  return undefined;
 });
 function promptCommand(name:string,description:string,prompt:(args:string,tools:ReadonlySet<string>)=>string) {
  pi.registerCommand(name,{description,handler:async(args,ctx)=>{
   try { await pi.sendUserMessage(prompt(args,callableHostTools(pi))); }
   catch(error){ctx.ui.notify(error instanceof Error?error.message:String(error),'warning');}
  }});
 }
 function focus(args:string):string {
  if(args.length>8000)throw new Error(pick('인수는 8,000자까지 쓸 수 있어요.','Arguments exceed 8,000 characters.'));
  return args.trim()?' with this focus: '+args.trim():'';
 }
 promptCommand('pomp-map','Ask the current model to explain a bounded structural codebase map',(args,tools)=>{
  if(!tools.has('build_codebase_context'))throw new Error(pick('코드 구조 정보를 사용할 수 없어요.','Structural codebase context is unavailable.'));
  return 'Use build_codebase_context with a characterBudget of 24000'+focus(args)+'. Explain the folder/file/symbol structure with source citations, coverage omissions and selected excerpts. Do not pretend the structural outline is a semantic summary or complete codebase. Read full current buffers before detailed conclusions. Do not edit files.';
 });
 promptCommand('pomp-review','Review source with local diagnostics and evidence-backed agent findings',(args,tools)=>{
  if(!tools.has('review_source'))throw new Error(pick('이 대화에서는 소스 점검 도구를 사용할 수 없어요.','The source review tool is unavailable in this conversation.'));
  return 'Review the current workspace'+focus(args)+'. First call review_source. It checks syntax only for documents supported by Roslyn. For C/C++ it uses current source snapshots and the existing VS Error List, without compiling. '+
   'Inspect relevant source'+(tools.has('read_buffer')?' with read_buffer':'')+' even when there are no diagnostics. Cite exact file/line evidence and distinguish confirmed diagnostics from hypotheses. '+
   (tools.has('report_review_findings')?'Use report_review_findings with the current review ID and exact live source hash/quoted evidence for useful agent findings. ':'')+
   'Suggest fixes, but do not change code during the review.';
 });
 pi.registerCommand('pomp-max',{description:'Select an authenticated model with at least one million advertised context tokens',handler:async(args,ctx)=>{
  if(!ctx.isIdle()){ctx.ui.notify(pick('응답이 진행 중이에요.','A turn is in progress.'),'warning');return;}
  const spec=args.trim();
  let target=spec?ctx.models.resolve(spec):undefined;
  if(!spec){
   const eligible=ctx.models.list().filter(model=>model.contextWindow>=1000000);
   if(!eligible.length){ctx.ui.notify(pick('연결된 모델 중 100만 토큰 모델이 없어요.','No authenticated model has a one-million-token context.'),'warning');return;}
   const names=eligible.map(model=>`${model.provider}/${model.id}`);const chosen=await ctx.ui.select(pick('100만 토큰 모델','Choose a 1M-context model'),names);
   if(!chosen)return;target=eligible[names.indexOf(chosen)];
  }
  if(!target||target.contextWindow<1000000){ctx.ui.notify(pick('모델을 사용할 수 없거나 100만 토큰 모델이 아니에요.','That model is unavailable or does not advertise a one-million-token context.'),'warning');return;}
  if(!await ctx.ui.confirm(pick('모델을 바꿀까요?','Change model?'),`${target.provider}/${target.id}`))return;
  const ok=await pi.setModel(target);ctx.ui.notify(ok?pick('모델을 선택했어요.','Model selected.'):pick('모델을 선택하지 못했어요.','Model could not be selected.'),ok?'info':'error');
 }});
 // No compaction command of its own: the chat's /compact runs the engine's, and the compaction-context module already gives every compaction
 // (also the automatic ones) the POMP facts a summary must keep. The old /pomp-compact name is mapped to /compact by the chat page.
}
