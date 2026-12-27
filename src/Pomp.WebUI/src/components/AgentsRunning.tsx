import { useEffect, useMemo } from 'react';
import { formatDuration } from '../format';
import { useNow } from '../hooks';
import { useLocale, useT } from '../i18n';
import type { BackgroundAgentJob, BackgroundAgentState } from '../protocol';
import { useWorkState } from '../work/store';
import { isCurrentJob, isRunningJob } from './BackgroundRunControls';

export interface ObservedAgents {
  state?: BackgroundAgentState;
  active: BackgroundAgentJob[];
  counts: ReadonlyMap<string, number>;
  starts: ReadonlyMap<string, number>;
}

/** Only current jobs of this conversation contribute to activity. Archives have no live clocks or run controls. */
export function useObservedAgents(sessionId: string | undefined, connected: boolean): ObservedAgents {
  const snapshot = useWorkState('background');
  // A snapshot without a session is kept: it carries the startup `unavailable` message.
  const state = snapshot && ['live', 'loading', 'unavailable'].includes(snapshot.state) && snapshot.sessionId && snapshot.sessionId !== sessionId ? undefined : snapshot;
  const observed = useMemo(() => {
    const active: BackgroundAgentJob[] = [];
    const counts = new Map<string, number>();
    const bound = !!sessionId && state?.sessionId === sessionId;
    for (const job of state?.jobs ?? []) {
      if (connected && bound && isCurrentJob(state, job) && isRunningJob(job)) {
        active.push(job);
        counts.set(job.agent, (counts.get(job.agent) ?? 0) + 1);
      }
    }
    return { state, active, counts };
  }, [state, sessionId, connected]);

  // The final duration may be from an earlier progress report. Remember start estimates even for jobs off the current page.
  const starts = useMemo(() => new Map<string, number>(), [state?.root, sessionId, connected]);
  useEffect(() => {
    for (const job of observed.active) {
      const reported = job.progress?.durationMs;
      if (reported == null || job.lastUpdate == null) continue;
      const start = job.lastUpdate - reported;
      starts.set(job.id, Math.min(starts.get(job.id) ?? start, start));
    }
  }, [observed.active, starts]);
  return { ...observed, starts };
}

export function TaskTime({ job, live, start }: { job: BackgroundAgentJob; live: boolean; start?: number }) {
  const t = useT(); const locale = useLocale(); const reported = job.progress?.durationMs; const update = job.lastUpdate;
  const now = useNow(live && reported != null && update != null, 1000);
  const duration = reported == null || update == null ? reported : live ? reported + Math.max(0, now - update) : Math.max(reported, update - (start ?? update));
  const ended = !isRunningJob(job) && update ? new Date(update) : undefined;
  if (!ended && duration == null) return null;
  const endedLabel = ended ? t('running.endedAt', { time: ended.toLocaleTimeString(locale, { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }) }) : '';
  return <span className="ui-muted" data-testid={`running-time-${job.id}`} title={ended?.toLocaleString(locale)}>{[duration != null && formatDuration(duration), endedLabel].filter(Boolean).join(' · ')}</span>;
}
