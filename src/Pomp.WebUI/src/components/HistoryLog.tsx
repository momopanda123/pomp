import { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { useLocale, useT } from '../i18n';
import type { BackgroundAgentState } from '../protocol';
import { TaskTime } from './AgentsRunning';
import { BackgroundRunControls, isCurrentJob, isRunningJob } from './BackgroundRunControls';
import { categoryLabel, memberDetails, tones, type Category, type HistoryRow } from './historyRows';
import { TaskProgress, TaskStatus } from './LiveAgentProgress';
import { revealControls } from './RevealControls';
import { Badge, IconButton } from './ui';

const BATCH = 40;
export interface HistoryAnchor { key: string; offset: number }
export interface RowOpenAction {
  disabled: boolean;
  run: (anchor: HistoryAnchor) => void;
}
interface LogProps {
  restore?: HistoryAnchor;
  rows: HistoryRow[]; category: Category; label: string; truncated: boolean;
  state?: BackgroundAgentState; sessionId?: string; starts: ReadonlyMap<string, number>;
  connected: boolean; pending: boolean; blocked: boolean;
  onDelete: (row: HistoryRow) => void; eligible: (row: HistoryRow) => boolean;
  openAction: (row: HistoryRow) => RowOpenAction | undefined;
}

/** Append older rows only when the end reaches the scroller. A new filter remounts at the newest result. */
export function HistoryLog({ rows, category, label, truncated, restore, ...actions }: LogProps) {
  const t = useT();
  const viewport = useRef<HTMLDivElement>(null); const end = useRef<HTMLDivElement>(null);
  const list = useRef<HTMLOListElement>(null);
  const [anchor, setAnchor] = useState(restore);
  const [loaded, setLoaded] = useState(BATCH);
  const index = useMemo(() => anchor ? rows.findIndex(row => row.key === anchor.key) : -1, [anchor, rows]);
  // Include a batch after the target so the bottom edge doesn't clamp a deep return to the wrong offset.
  const limit = index < 0 ? loaded : Math.max(loaded, index + BATCH);
  const more = limit < rows.length;
  const rowOffset = (i: number) => list.current!.children[i]!.getBoundingClientRect().top - viewport.current!.getBoundingClientRect().top;
  const restoredTop = useRef(0);
  useLayoutEffect(() => {
    if (!anchor || index < 0) return;
    const el = viewport.current!;
    // A resized pane can be shorter than the offset at the time of the click.
    const offset = anchor.offset < el.clientHeight ? anchor.offset : el.clientHeight / 2;
    const delta = rowOffset(index) - offset;
    if (Math.abs(delta) > 0.5) el.scrollTop += delta;
    restoredTop.current = el.scrollTop;
  }, [anchor, index, rows.length]);
  // Keep following the row while independent feeds arrive, never after the user takes over.
  const release = () => {
    if (!anchor) return;
    setLoaded(limit);
    setAnchor(undefined);
  };
  useEffect(() => {
    if (!end.current || !more) return;
    const observer = new IntersectionObserver(entries => {
      if (entries.some(entry => entry.isIntersecting)) {
        observer.disconnect(); setLoaded(current => Math.max(current, limit + BATCH));
      }
    }, { root: viewport.current });
    observer.observe(end.current);
    return () => observer.disconnect();
  }, [limit, more]);
  return <div className="history-scroll" ref={viewport} role="tabpanel" id={`history-${category}`} aria-labelledby={`history-tab-${category}`}
    data-testid="history-scroll" tabIndex={0} onPointerDown={release} onKeyDown={release} onWheel={release}
    onScroll={event => { if (anchor && event.currentTarget.scrollTop !== restoredTop.current) release(); }}>
    <ol className="history-log" ref={list} aria-label={label} data-testid="history-log">
      {rows.slice(0, limit).map((row, i) => <LogRow key={row.key} row={row} index={i} rowOffset={rowOffset} {...actions} />)}
    </ol>
    {more ? <div className="history-end" ref={end} aria-hidden="true" /> : truncated && rows.length > 0 && <p className="ui-note ui-muted">{t('history.truncated')}</p>}
  </div>;
}

function LogRow({ row, index, rowOffset, state, sessionId, starts, connected, pending, blocked, eligible, onDelete, openAction }:
  Omit<LogProps, 'rows' | 'category' | 'label' | 'truncated' | 'restore'> & { row: HistoryRow; index: number; rowOffset: (index: number) => number }) {
  const t = useT(); const locale = useLocale(); const [expanded, setExpanded] = useState(false);
  const { job, request } = row;
  const at = Number.isFinite(row.at) ? new Date(row.at) : undefined;
  const current = connected && !!job && isCurrentJob(state, job);
  const running = current && !!job && isRunningJob(job);
  const title = row.title || row.source;
  const metaSource = [t(categoryLabel[row.category]), row.source].filter(Boolean).join(' · ');
  const open = openAction(row);
  return <li className="history-row" data-testid={job ? `running-row-${job.id}` : `history-row-${row.key}`}>
    <button type="button" className="history-summary" aria-expanded={expanded} onClick={() => setExpanded(!expanded)}>
      <time className="ui-mono ui-muted" dateTime={at?.toISOString()} title={at?.toLocaleString(locale)}>
        {at ? <>{at.toTimeString().slice(0, 8)}<span>{at.getFullYear()}-{String(at.getMonth() + 1).padStart(2, '0')}-{String(at.getDate()).padStart(2, '0')}</span></> : '—'}
      </time>
      <span className="history-body">
        <span className="history-title">{revealControls(title)}</span>
        <span className="history-meta">
          {job ? <TaskStatus job={job} live={current} /> : <Badge tone={tones[row.status]}>{revealControls(row.label)}</Badge>}
          <span className="ui-muted history-source">{revealControls(metaSource)}</span>
        </span>
      </span>
    </button>
    {(open || row.removeId) && <span className="ui-actions">
      {open && <IconButton icon="external" label={t('history.open')}
        testId={`history-open-${row.key}`} disabled={open.disabled} onClick={() => open.run({ key: row.key, offset: rowOffset(index) })} />}
      {row.removeId && <IconButton icon="trash" tone="danger" label={t('history.remove')}
        testId={job ? `running-delete-${job.id}` : `history-delete-${row.key}`}
        disabled={blocked || !eligible(row)} onClick={() => onDelete(row)} />}
    </span>}
    {job && <div className="history-job agents-task-details">
      <TaskProgress job={job} /><TaskTime job={job} live={running} start={starts.get(job.id)} />
      {running && <span className="run-row-actions"><BackgroundRunControls state={state} job={job} sessionId={sessionId} disabled={pending} /></span>}
    </div>}
    {expanded && <div className="history-detail">{revealControls([metaSource, request?.text || title, request && memberDetails(request), row.detail].filter(Boolean).join('\n'))}</div>}
  </li>;
}
