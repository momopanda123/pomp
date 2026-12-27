import { memo, useEffect, useId, useLayoutEffect, useRef, useState, type ReactNode } from 'react';
import { formatCount, newId } from '../format';
import { useT } from '../i18n';
import { memberTranscript } from '../memberTranscript';
import { send, type AgentsReplyPayload, type BackgroundAgentJob, type BackgroundAgentState, type UltraWorkerStatus } from '../protocol';
import type { TranscriptItem, UltraWorkerEntryItem, UltraWorkerRun } from '../state';
import { isCurrentJob, isRunningJob } from './BackgroundRunControls';
import { Icon } from './Icon';
import { Markdown } from './Markdown';
import { plainControls, revealControls } from './RevealControls';
import { Badge, IconButton, type BadgeTone } from './ui';

/** A worker's task. With `job` it is one of the engine's own jobs: its messages are read from the engine while the chat is open. */
export type WorkerTask = UltraWorkerRun & { job?: BackgroundAgentJob };

/** The task a row shows by default: the newest one still running, else the last one. */
export const currentTask = (tasks: WorkerTask[]): WorkerTask | undefined => tasks.findLast(task => task.status === 'running') ?? tasks.at(-1);

/** The running turn's prompt, or the last one that ran. */
export function latestPrompt(activePromptId: string | undefined, items: TranscriptItem[]): string | undefined {
  if (activePromptId) return activePromptId;
  const last = items.findLast(item => item.kind === 'user' && item.promptId !== undefined && !item.steered && !item.subagentAccepted && !item.failed);
  return last?.kind === 'user' ? last.promptId : undefined;
}

/** The engine's jobs of the latest turn, ended ones included. */
export function turnJobs(state: BackgroundAgentState | undefined, sessionId: string | undefined, promptId: string | undefined, items: TranscriptItem[]): BackgroundAgentJob[] {
  if (!promptId || !sessionId || state?.sessionId !== sessionId) return [];
  const start = items.findLastIndex(item => item.kind === 'user' && item.promptId === promptId);
  const tools = new Set(start < 0 ? [] : items.slice(start + 1).filter(item => item.kind === 'tool').map(item => item.toolCallId));
  return state.jobs.filter(job => isCurrentJob(state, job) && (job.promptId ? job.promptId === promptId : !!job.parentToolCallId && tools.has(job.parentToolCallId)));
}

const ENDED: Record<string, UltraWorkerStatus> = { completed: 'completed', failed: 'error', error: 'error' };
/** An assignment without a title is named after its first line, which is often only a section heading. */
const GENERIC_TITLE = /^(?:target|task|assignment|goal|objective|context|background|overview|description|instruction|change|summary)s?:?$/i;

/** The first line that says something: a heading only when nothing else follows it. */
function cleanSnippet(text?: string | null): string {
  let heading = '';
  for (const [raw] of (text ?? '').matchAll(/[^\r\n]+/g)) {
    const line = raw.trim();
    if (!/[\p{L}\p{N}]/u.test(line) || line.startsWith('```')) continue;
    const snippet = line.replace(/^(?:#+|[-*+•]|\d+[.)])\s+/, '').replace(/\s+/g, ' ').match(/^.{0,140}/u)![0];
    if (!/^#+\s/.test(line)) return snippet;
    heading ||= snippet;
  }
  return heading;
}

export function nativeTask(job: BackgroundAgentJob, workerIndex: number, sessionId: string, promptId: string): WorkerTask {
  const running = isRunningJob(job);
  const title = cleanSnippet(job.description);
  const cleanTitle = title && !GENERIC_TITLE.test(title) ? title : job.agent || job.id;
  return { job, sessionId, promptId, taskId: job.id, workerIndex, workerLabel: job.progress?.resolvedModel || job.agent,
    status: running ? 'running' : Object.hasOwn(ENDED, job.status) ? ENDED[job.status]! : 'cancelled',
    assignment: job.description,
    progressText: running ? [job.progress?.recentTools?.[0], cleanTitle].filter(Boolean).join(' · ') : cleanSnippet(job.result) || cleanTitle,
    tokens: job.progress?.tokens ?? undefined, startedAt: 0, entries: [] };
}

type Transcript = NonNullable<AgentsReplyPayload['transcript']>;
const POLL_MS = 1500;
/** The host answers within 15 seconds; after that the request is taken for lost. */
const REPLY_MS = 20_000;

function useTranscript(job: BackgroundAgentJob | undefined, sessionId: string | undefined, replies: AgentsReplyPayload[]) {
  const t = useT();
  const jobId = job?.id;
  const running = !!job && isRunningJob(job);
  const [result, setResult] = useState<{ jobId: string; transcript?: Transcript; error?: string }>();
  const request = useRef<{ id: string; at: number }>(undefined);
  const settle = (id: string, transcript?: Transcript, error?: string) => setResult(old =>
    ({ jobId: id, transcript: transcript ?? (old?.jobId === id ? old.transcript : undefined), error }));
  useEffect(() => {
    // Runs again when the job ends: its last messages can be newer than the request on the way.
    request.current = undefined;
    if (!jobId) return;
    const poll = () => {
      if (request.current && Date.now() - request.current.at < REPLY_MS) return;
      const requestId = newId();
      if (send('agents/command', { requestId, action: 'transcript', sessionId, subagentId: jobId })) request.current = { id: requestId, at: Date.now() };
      else settle(jobId, undefined, t('error.hostUnavailable'));
    };
    poll();
    if (!running) return;
    const timer = window.setInterval(poll, POLL_MS);
    return () => window.clearInterval(timer);
  }, [jobId, running, sessionId]);
  useEffect(() => {
    const reply = request.current && replies.find(item => item.requestId === request.current?.id);
    if (!reply || !jobId) return;
    request.current = undefined;
    if (reply.ok && reply.transcript) settle(jobId, memberTranscript(reply.transcript));
    else settle(jobId, undefined, reply.error || t('mode.error'));
  }, [replies, jobId]);
  return result?.jobId === jobId ? result : undefined;
}

function ToolEntry({ state, name, args, output }: { state: 'running' | 'done' | 'error'; name: string; args?: string; output?: string }) {
  return <details className={`ultra-worker-tool ${state}`} data-testid="ultra-worker-tool">
    <summary>
      {state === 'running' ? <span className="spinner" aria-hidden="true" /> : <Icon name={state === 'error' ? 'error' : 'check'} size={11} />}
      <strong>{revealControls(name)}</strong>
      {args && <span>{revealControls(args)}</span>}
    </summary>
    {args && <pre>{revealControls(args)}</pre>}
    {output && <pre>{revealControls(output)}</pre>}
  </details>;
}

/** Entries keep their identity until they change, so a delta renders only its own message. */
const Entry = memo(function Entry({ entry, streaming }: { entry: UltraWorkerEntryItem; streaming: boolean }) {
  const t = useT();
  if (entry.kind === 'tool') return <ToolEntry state={entry.state} name={entry.toolName} args={entry.toolArgs} output={entry.output} />;
  if (entry.kind === 'status') return <small className={entry.isError ? 'btw-status error' : 'btw-status'} role={entry.isError ? 'alert' : undefined}>{revealControls(entry.text)}</small>;
  return <>
    {entry.thinking && <details className="ultra-worker-thinking" data-testid="ultra-worker-thinking" open={streaming && !entry.text}>
      <summary>{t('picker.thinkingShort')}</summary>
      <div>{revealControls(entry.thinking)}</div>
    </details>}
    {entry.text && <div className="btw-answer"><Markdown text={entry.text} /></div>}
  </>;
});

const EngineMessage = memo(function EngineMessage({ role, text }: { role: string; text: string }) {
  if (role === 'user') return <div className="btw-question">{revealControls(text)}</div>;
  if (role === 'assistant') return <div className="btw-answer"><Markdown text={text} /></div>;
  const line = text.indexOf('\n');
  return <ToolEntry state="done" name={line < 0 ? text : text.slice(0, line)} output={line < 0 ? undefined : text} />;
});

const TONES: Record<UltraWorkerStatus, BadgeTone> = { running: 'info', completed: 'ok', error: 'error', cancelled: 'warn' };

/**
 * One Ultra worker's chat, docked where `/btw` is. It only shows what the worker did: collapsing it stops nothing, and its content
 * lives with the turn, so the worker's progress message opens it again as it was.
 */
export function UltraWorkerPanel({ slot, name, tasks, task, sessionId, replies, onSelect, onCollapse }: {
  slot: number; name: string; tasks: WorkerTask[]; task?: WorkerTask; sessionId?: string; replies: AgentsReplyPayload[];
  onSelect: (taskId: string) => void; onCollapse: () => void;
}) {
  const t = useT(); const titleId = useId();
  const native = useTranscript(task?.job, sessionId, replies);
  const messages = native?.transcript?.messages;
  const running = task?.status === 'running';
  const scroller = useRef<HTMLDivElement>(null);
  const following = useRef(true);
  useLayoutEffect(() => { following.current = true; }, [task?.taskId]);
  useLayoutEffect(() => {
    const element = scroller.current;
    if (element && following.current) element.scrollTop = element.scrollHeight;
  }, [task, native]);
  const title = t('mode.workerChatTitle', { index: slot + 1, name: plainControls(task?.workerLabel || name) });

  let body: ReactNode;
  if (!task) body = null;
  else if (!task.job) body = task.entries.map((entry, index) => <Entry key={entry.kind === 'tool' ? `tool:${entry.toolCallId}` : entry.kind === 'assistant' ? `message:${entry.messageId}` : `status:${index}`}
    entry={entry} streaming={running && index === task.entries.length - 1} />);
  else if (messages?.length) body = messages.map((message, index) => <EngineMessage key={index} role={message.role} text={message.text} />);
  // The engine can have dropped the messages of an ended job; its result comes with the job itself.
  else body = task.job.result && <div className="btw-answer"><Markdown text={task.job.result} /></div>;
  const empty = !task || (task.job ? !messages?.length && !task.job.result : !task.entries.length);

  return <section className="btw-panel ultra-worker-panel" data-testid="ultra-worker-panel" aria-labelledby={titleId} onKeyDown={event => {
    if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); onCollapse(); }
  }}>
    <div className="btw-head">
      <h4 id={titleId} title={title}>{title}</h4>
      {task ? <Badge tone={TONES[task.status]} testId="ultra-worker-status">{t(`mode.${task.status}`)}</Badge> : <Badge>{t('mode.workerWaiting')}</Badge>}
      {!!task?.tokens && <span className="ultra-worker-tokens">{t('mode.tokens', { count: formatCount(task.tokens) })}</span>}
      <IconButton icon="chevronDown" label={t('mode.workerCollapse')} testId="ultra-worker-collapse" onClick={onCollapse} />
      {tasks.length > 1 && <div className="ultra-worker-tasks" role="group" aria-label={t('mode.workerAssignment')}>
        {tasks.map((item, index) => <button key={item.taskId} type="button" className="btn subtle small" data-testid={`ultra-worker-task-${index}`}
          aria-pressed={item === task} title={plainControls(item.assignment.slice(0, 300))} onClick={() => onSelect(item.taskId)}>#{index + 1}</button>)}
      </div>}
    </div>
    <div className="btw-turns ultra-worker-turns" ref={scroller} tabIndex={0} aria-live="polite" aria-labelledby={titleId} onScroll={event => {
      const { scrollHeight, scrollTop, clientHeight } = event.currentTarget;
      following.current = scrollHeight - scrollTop - clientHeight < 24;
    }}>
      {/* The engine's own messages begin with the full assignment. */}
      {task?.assignment && !messages?.some(message => message.role === 'user') && <div className="btw-question">
        <span className="ultra-worker-label">{t('mode.workerAssignment')}</span>{revealControls(task.assignment)}
      </div>}
      {native?.transcript?.truncated && <p className="btw-note">{t('agents.transcriptTruncated')}</p>}
      {body}
      {empty && !native?.error && <p className="btw-note">{t(task?.job && !native ? 'mode.workerLoading' : 'mode.workerNoMessages')}</p>}
      {native?.error && <small className="btw-status error" role="alert">{revealControls(native.error)}</small>}
      {running && <small className="btw-status running ultra-worker-live"><span className="spinner" aria-hidden="true" />{revealControls(task.progressText || t('mode.running'))}</small>}
    </div>
  </section>;
}
