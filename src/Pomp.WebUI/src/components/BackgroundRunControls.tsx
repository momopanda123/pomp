import { useEffect, useRef, useState } from 'react';
import { newId } from '../format';
import { useT } from '../i18n';
import { onMessage, send, type BackgroundAgentJob, type BackgroundAgentState, type UiToHost } from '../protocol';
import { revealControls } from './RevealControls';

const STOPPABLE = ['running', 'pending', 'queued', 'inProgress'];
/** A member that has not ended yet: the states the host's stop accepts. */
export const isRunningJob = (job: BackgroundAgentJob) => STOPPABLE.includes(job.status);
/** The snapshot is current for this job. The host runs `pomp-` workers itself, so theirs is also while the engine's own list is not read. */
export const isCurrentJob = (state: BackgroundAgentState | undefined, job: BackgroundAgentJob) =>
  state?.state === 'live' || ((state?.state === 'loading' || state?.state === 'unavailable') && job.id.startsWith('pomp-'));

/**
 * Controls stay generation- and session-bound, just as in the former background Work panel. Pause/resume/cancel need the
 * engine's control protocol; without it, Stop (one member only, after confirmation) appears when the engine offers POMP's stop command.
 */
export function BackgroundRunControls({ state, job, sessionId, disabled }: { state: BackgroundAgentState | undefined; job: BackgroundAgentJob; sessionId?: string; disabled: boolean }) {
  if (!sessionId || state?.sessionId !== sessionId || !isCurrentJob(state, job) || !isRunningJob(job)) return null;
  const controlled = state.state === 'live' && state.controlVersion === 1 && !!job.control;
  if (!controlled && !state.stopAvailable) return null;
  // Unmount confirmations and pending requests whenever their actual target changes, even for reused job IDs.
  return <JobControls key={JSON.stringify([state.root, sessionId, job.id, controlled && job.control?.generation])}
    state={state} job={job} controlled={controlled} disabled={disabled} />;
}

/** Reset controls on an archive/session change without remounting the entire history log. */
export function useBackgroundControl(state: BackgroundAgentState | undefined) {
  const root = state?.root, sessionId = state?.sessionId;
  const t = useT(); const request = useRef<string | null>(null); const [pending, setPending] = useState(false); const [error, setError] = useState('');
  useEffect(() => { request.current = null; setPending(false); setError(''); }, [root, sessionId, state?.state]);
  useEffect(() => onMessage(message => {
    if (message.type !== 'workspace/backgroundState' || message.payload.sessionId !== sessionId || message.payload.root !== root) return;
    if (request.current && message.payload.controlRequestId === request.current && !message.payload.controlPending) { request.current = null; setPending(false); }
  }), [sessionId, root]);
  useEffect(() => {
    if (!pending) return;
    const timer = window.setTimeout(() => { request.current = null; setPending(false); setError(t('setup.noReply')); }, 20000);
    return () => window.clearTimeout(timer);
  }, [pending, t]);
  const blocked = !state || pending || !!state.controlPending;
  const run = (command: Pick<UiToHost['workspace/background'], 'action' | 'id' | 'ids' | 'generation' | 'state'>) => {
    if (blocked || request.current) return;
    const requestId = newId(); request.current = requestId; setPending(true); setError('');
    if (!send('workspace/background', { ...command, requestId, root, sessionId })) { request.current = null; setPending(false); setError(t('error.hostUnavailable')); }
  };
  return { blocked, pending, error, run };
}

function JobControls({ state, job, controlled, disabled }: { state: BackgroundAgentState; job: BackgroundAgentJob; controlled: boolean; disabled: boolean }) {
  const t = useT();
  const { blocked: busy, error, run } = useBackgroundControl(state);
  const [confirming, setConfirming] = useState(false); const stopButton = useRef<HTMLButtonElement>(null); const confirmButton = useRef<HTMLButtonElement>(null);
  useEffect(() => { if (confirming) confirmButton.current?.focus(); }, [confirming]);
  const blocked = disabled || busy;
  const post = (action: 'pause' | 'resume' | 'cancel' | 'stop') => {
    if (!disabled) run(action === 'stop' ? { action, id: job.id } : { action, id: job.id, generation: job.control!.generation });
  };
  const cancelStop = () => { setConfirming(false); stopButton.current?.focus(); };
  const failure = error && <span className="ui-note run-control-error" role="alert">{revealControls(error)}</span>;
  if (!controlled) return <>
    <button ref={stopButton} className="btn small danger" type="button" data-testid={`run-stop-${job.id}`} disabled={blocked} aria-expanded={confirming} onClick={() => setConfirming(true)}>{t('runs.stop')}</button>
    {confirming && <span className="run-stop-confirm" role="group" aria-label={t('runs.stopConfirm')} data-testid={`run-stop-confirm-${job.id}`} onKeyDown={event => {
      if (event.key === 'Escape' && !event.nativeEvent.isComposing) { event.preventDefault(); event.stopPropagation(); cancelStop(); }
    }}>
      <span>{t('runs.stopQuestion')}</span>
      <button className="btn subtle small" type="button" onClick={cancelStop}>{t('dialog.cancel')}</button>
      <button ref={confirmButton} className="btn small danger" type="button" data-testid={`run-stop-yes-${job.id}`} disabled={blocked} onClick={() => { setConfirming(false); post('stop'); }}>{t('runs.stopConfirm')}</button>
    </span>}
    {failure}
  </>;
  return <><button className="btn subtle small" type="button" data-testid={`run-pause-${job.id}`} disabled={blocked || job.control!.state === 'pauseRequested'} onClick={() => post('pause')}>{t('queue.pause')}</button><button className="btn subtle small" type="button" data-testid={`run-resume-${job.id}`} disabled={blocked || job.control!.state !== 'pauseRequested'} onClick={() => post('resume')}>{t('queue.resume')}</button><button className="btn small danger" type="button" data-testid={`run-cancel-${job.id}`} disabled={blocked} onClick={() => post('cancel')}>{t('dialog.cancel')}</button>{failure}</>;
}
