import { useEffect, useId, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore, type ComponentProps, type KeyboardEvent, type PointerEvent as ReactPointerEvent, type RefObject } from 'react';
import { createPortal } from 'react-dom';
import { roleTitle } from '../bundledDescriptions';
import { newId } from '../format';
import { useT } from '../i18n';
import { send, type UltraWorkerEntry, type UltraWorkerStatus } from '../protocol';
import { isAcpRole, groupModelsWithServers, hostProviderName, localizedProviderName, thinkingLabel, type SetupState } from '../setup';
import type { Feedback } from '../setupCommands';
import { useRoster } from '../teamsCache';
import { DestinationAvatar } from './AgentsTables';
import { Icon } from './Icon';
import { PickerPopover, unavailableServerPickerItem } from './ModelPickers';
import { plainControls, revealControls } from './RevealControls';
import { matches } from './ui';

/** What the row's worker is doing in the current turn; the message opens and closes its chat. */
export interface WorkerProgress {
  status: UltraWorkerStatus | 'waiting';
  text: string;
  /** Tasks the row got in this turn. */
  count: number;
  open: boolean;
  /** Set to the button of the open chat, which takes the focus back when the chat closes. */
  buttonRef: RefObject<HTMLButtonElement | null>;
  onToggle: () => void;
}

/**
 * How the settings list is shown, shared by every chat tab. The height (px) is kept like the composer's; null = automatic, the
 * list follows its rows up to the limit in CSS. A folded list stays folded until the page closes.
 */
interface WorkerListView { height: number | null; collapsed: boolean }
const HEIGHT_KEY = 'pomp.ultraWorkers.height';
/** One row. */
const LIST_MIN_HEIGHT_PX = 24;
const viewListeners = new Set<() => void>();
let listView: WorkerListView = { height: loadListHeight(), collapsed: false };

function loadListHeight(): number | null {
  try {
    const raw: unknown = JSON.parse(localStorage.getItem(HEIGHT_KEY) || 'null');
    return typeof raw === 'number' && Number.isFinite(raw) && raw >= LIST_MIN_HEIGHT_PX ? Math.round(raw) : null;
  } catch { return null; }
}

function subscribeListView(listener: () => void): () => void {
  viewListeners.add(listener);
  return () => { viewListeners.delete(listener); };
}

export function useWorkerListView(): WorkerListView {
  return useSyncExternalStore(subscribeListView, () => listView);
}

export function setWorkerListView(change: Partial<WorkerListView>): void {
  listView = { ...listView, ...change };
  if (change.height !== undefined) {
    try {
      if (change.height === null) localStorage.removeItem(HEIGHT_KEY);
      else localStorage.setItem(HEIGHT_KEY, JSON.stringify(change.height));
    } catch { /* A viewer preference; blocked storage keeps it for this page only. */ }
  }
  for (const listener of viewListeners) listener();
}

/** The tallest the list may be now. The layout knows: all of its rows, or what the conversation's own room leaves (see .mode-setup). */
function listMaxHeight(list: HTMLElement): number {
  const { scrollTop, style: { maxHeight } } = list;
  list.style.maxHeight = 'none';
  const max = Math.floor(list.getBoundingClientRect().height);
  list.style.maxHeight = maxHeight;
  list.scrollTop = scrollTop;
  return Math.max(LIST_MIN_HEIGHT_PX, max);
}

/** The panel's top edge, used like the composer's: drag, arrow keys, Home and End set the list's height; a double-click makes it automatic. */
export function WorkerListSplitter({ list, rows }: { list: RefObject<HTMLDivElement | null>; rows: number }) {
  const t = useT();
  const { height } = useWorkerListView();
  const [dragging, setDragging] = useState(false);
  const [max, setMax] = useState(LIST_MIN_HEIGHT_PX);
  const measure = () => { if (list.current) setMax(listMaxHeight(list.current)); };
  useLayoutEffect(measure, [list, rows, height]);
  const start = (event: ReactPointerEvent<HTMLDivElement>): void => {
    const el = list.current;
    if (event.button !== 0 || !el) return;
    event.preventDefault();
    const handle = event.currentTarget;
    handle.setPointerCapture(event.pointerId);
    const startY = event.clientY, before = el.style.maxHeight, limit = listMaxHeight(el);
    const from = Math.round(el.getBoundingClientRect().height);
    let latest = from;
    const move = (next: PointerEvent): void => {
      const moved = startY - next.clientY;
      if (latest === from && Math.abs(moved) < 2) return;
      latest = Math.round(Math.min(limit, Math.max(LIST_MIN_HEIGHT_PX, from + moved)));
      el.style.maxHeight = `${latest}px`;
    };
    const end = (last: PointerEvent): void => {
      handle.removeEventListener('pointermove', move);
      handle.removeEventListener('pointerup', end);
      handle.removeEventListener('pointercancel', end);
      if (handle.hasPointerCapture(last.pointerId)) handle.releasePointerCapture(last.pointerId);
      setDragging(false);
      // A click without a drag (the first half of a double-click) keeps the current height, automatic included.
      if (latest !== from && last.type === 'pointerup') setWorkerListView({ height: latest });
      else el.style.maxHeight = before;
    };
    handle.addEventListener('pointermove', move);
    handle.addEventListener('pointerup', end);
    handle.addEventListener('pointercancel', end);
    setDragging(true);
  };
  const byKey = (event: KeyboardEvent<HTMLDivElement>): void => {
    const el = list.current;
    if (!el) return;
    const current = Math.round(el.getBoundingClientRect().height), step = event.shiftKey ? 64 : 16;
    const next = event.key === 'ArrowUp' ? current + step : event.key === 'ArrowDown' ? current - step
      : event.key === 'Home' ? LIST_MIN_HEIGHT_PX : event.key === 'End' ? Infinity : null;
    if (next === null) return;
    event.preventDefault(); event.stopPropagation();
    const fitted = Math.min(listMaxHeight(el), Math.max(LIST_MIN_HEIGHT_PX, next));
    if (fitted !== current) setWorkerListView({ height: fitted });
  };
  return <div className={dragging ? 'composer-splitter mode-splitter dragging' : 'composer-splitter mode-splitter'} role="separator" aria-orientation="horizontal" tabIndex={0}
    data-testid="ultra-workers-splitter" aria-label={t('mode.workersResize')} title={t('composer.resizeHint')}
    aria-valuemin={LIST_MIN_HEIGHT_PX} aria-valuemax={max} aria-valuenow={height === null ? undefined : Math.min(height, max)}
    aria-valuetext={height === null ? t('composer.resizeAuto') : undefined}
    onFocus={measure} onPointerDown={start} onDoubleClick={() => setWorkerListView({ height: null })} onKeyDown={byKey} />;
}

/** A row's list opens in the panel around the scrolling rows, which would clip it. */
function WorkerPopover({ popRef, ...props }: Omit<ComponentProps<typeof PickerPopover>, 'placement'> & { popRef: RefObject<HTMLDivElement | null> }) {
  const panel = props.anchorRef.current?.closest('.mode-workers')?.parentElement;
  return panel && createPortal(<div className="mode-worker-pop" ref={popRef}><PickerPopover placement="up" {...props} /></div>, panel);
}

interface WorkerProps {
  workers: UltraWorkerEntry[];
  index: number;
  setup: SetupState | null;
  models: Feedback;
  requestModels: () => void;
  levels?: string[];
  disabled: boolean;
  /** Rows cannot be removed while they are at work. */
  running: boolean;
  onChange: (workers: UltraWorkerEntry[]) => void;
  progress?: WorkerProgress;
}

/** Both controls edit only session/mode, never the chat model or its thinking level. */
export function UltraWorkerPicker({ workers, index, setup, models, requestModels, levels, disabled, running, onChange, progress }: WorkerProps) {
  const t = useT();
  const button = useRef<HTMLButtonElement>(null);
  const { worker, thinking } = workers[index];
  const { roles } = useRoster();
  const id = useId();
  const root = useRef<HTMLDivElement>(null), pop = useRef<HTMLDivElement>(null);
  const thinkingButton = useRef<HTMLButtonElement>(null);
  const [open, setOpen] = useState<'worker' | 'thinking'>();
  const [query, setQuery] = useState('');
  const thinkingDisabled = disabled || (!levels?.length && !thinking);
  const close = () => {
    setOpen(undefined);
    (open === 'thinking' ? thinkingButton : button).current?.focus({ preventScroll: true });
  };
  useEffect(() => {
    if (!open) return;
    if (disabled || (open === 'thinking' && thinkingDisabled)) { setOpen(undefined); return; }
    const outside = (event: PointerEvent) => { if (event.target instanceof Node && !root.current?.contains(event.target) && !pop.current?.contains(event.target)) setOpen(undefined); };
    document.addEventListener('pointerdown', outside, true);
    // The popover got the room above its row when it opened: scrolling the row away closes it.
    const list = root.current?.closest('.mode-workers'), top = list?.scrollTop;
    const scrolled = () => { if (list?.scrollTop !== top) close(); };
    list?.addEventListener('scroll', scrolled);
    return () => { document.removeEventListener('pointerdown', outside, true); list?.removeEventListener('scroll', scrolled); };
  }, [open, disabled, thinkingDisabled]);

  const items = useMemo(() => {
    if (!open) return [];
    if (open === 'thinking') return ['auto', ...(levels ?? [])].map(level => ({
      id: level, testId: `ultra-thinking-${level}`, current: level === (thinking ?? 'auto'), label: thinkingLabel(t, level),
    }));
    const auto = t('mode.ultraAuto');
    const label = (provider: string) => localizedProviderName(hostProviderName(setup?.providers, provider), t);
    const agents = roles.filter(role => matches(query, role.name, role.title, role.model)
      && (!isAcpRole(role.model) || setup?.models?.some(item => `${item.provider}/${item.id}` === role.model)));
    const groups = groupModelsWithServers(setup?.models ?? [], setup?.models ? setup.localServers : undefined, query, label, t);
    return [
      ...(matches(query, auto) ? [{ id: 'auto', label: auto, current: !worker, testId: 'ultra-worker-auto' }] : []),
      ...agents.map(role => ({ id: `agent:${role.name}`, label: roleTitle(role, t), title: role.name, hint: role.model,
        groupKey: 'agents', group: t('mode.workerAgents'), current: worker === `agent:${role.name}`,
        icon: <DestinationAvatar kind="agent" id={role.name} size={16} />, testId: 'ultra-worker-agent' })),
      ...groups.flatMap(group =>
        group.unavailable
          ? [unavailableServerPickerItem(group, t, { groupKey: `models:${group.provider}`, group: t('mode.workerModels', { provider: group.label }) })]
          : group.models.map(model => {
              const path = `${model.provider}/${model.id}`;
              return { id: `model:${path}`, label: model.name || model.id, title: path, groupKey: `models:${group.provider}`,
                group: t('mode.workerModels', { provider: group.label }), current: worker === `model:${path}`, testId: 'ultra-worker-model' };
            }),
      ),
    ];
  }, [open, query, roles, setup?.models, setup?.localServers, setup?.providers, worker, thinking, levels, t]);
  const name = worker && plainControls(worker.slice(6));
  const value = !name ? t('mode.ultraAuto') : worker?.startsWith('agent:') ? t('mode.workerRole', { name }) : name;
  const label = `${t('mode.submodel')}: ${value}`;
  const level = thinkingLabel(t, thinking ?? 'auto');
  const thinkingTitle = t('mode.workerThinking', { level });
  const error = setup?.modelsError ?? models.error;
  const progressText = progress && plainControls(progress.text);
  return <div className="mode-worker" ref={root} onBlur={event => {
    if (event.relatedTarget instanceof Node && !event.currentTarget.contains(event.relatedTarget) && !pop.current?.contains(event.relatedTarget)) setOpen(undefined);
  }}>
    {!running && <div className="mode-worker-ops">
      <button type="button" className="btn subtle" data-testid="ultra-worker-remove" title={t('mode.workerRemove')} aria-label={t('mode.workerRemove')}
        disabled={disabled || workers.length <= 1} onClick={() => onChange(workers.filter((_, i) => i !== index))}>−</button>
    </div>}
    <button ref={button} className="btn small" type="button" data-testid={index ? `ultra-worker-${index}` : 'ultra-worker'} aria-label={label} title={label} disabled={disabled}
      aria-haspopup="listbox" aria-expanded={open === 'worker'} aria-controls={open === 'worker' ? id : undefined} onClick={() => {
        if (open === 'worker') { close(); return; }
        setQuery(''); setOpen('worker');
        send('agents/command', { action: 'refresh', requestId: newId() });
        if (!models.pending && (!setup?.models || error || setup.localServers.length)) requestModels();
      }}><span><span className="mode-worker-label">{t('mode.submodel')}: </span>{value}</span><Icon name="chevronDown" size={11} /></button>
    <button ref={thinkingButton} className="btn small mode-thinking" type="button" data-testid={index ? `ultra-thinking-${index}` : 'ultra-thinking'}
      aria-label={thinkingTitle} title={thinkingTitle} disabled={thinkingDisabled}
      aria-haspopup="listbox" aria-expanded={open === 'thinking'} aria-controls={open === 'thinking' ? id : undefined}
      onClick={() => open === 'thinking' ? close() : setOpen('thinking')}>
      <span><span className="mode-worker-label">{t('picker.thinkingShort')}: </span>{level}</span><Icon name="chevronDown" size={11} />
    </button>
    {progress && <button ref={progress.open ? progress.buttonRef : undefined} type="button"
      className={`btn subtle small mode-worker-progress status-${progress.status}${progress.open ? ' is-open' : ''}`}
      data-testid={`ultra-worker-progress-${index}`} aria-expanded={progress.open}
      title={`${t(progress.open ? 'mode.workerCollapse' : 'mode.workerOpen')} · ${progressText?.slice(0, 300)}`}
      onClick={progress.onToggle} onKeyDown={event => {
        if (event.key === 'Escape' && progress.open) { event.preventDefault(); event.stopPropagation(); progress.onToggle(); }
      }}>
      {progress.status === 'running' ? <span className="spinner" aria-hidden="true" />
        : <Icon name={progress.status === 'completed' ? 'check' : progress.status === 'error' ? 'error' : 'dot'} size={11} />}
      <span className="mode-worker-progress-text">{progressText}</span>
      {progress.count > 1 && <span className="mode-worker-progress-count">×{progress.count}</span>}
      <Icon name={progress.open ? 'chevronDown' : 'chevron'} size={11} />
    </button>}
    {open === 'thinking' && !thinkingDisabled && <WorkerPopover popRef={pop} anchorRef={thinkingButton} id={id}
      testId="ultra-thinking-picker" label={thinkingTitle} onEscape={close} items={items}
      onChoose={item => {
        close();
        if (!item.current) onChange(workers.with(index, { worker, thinking: item.id === 'auto' ? undefined : item.id }));
      }} />}
    {open === 'worker' && !disabled && <WorkerPopover popRef={pop} anchorRef={button} id={id} testId="ultra-worker-picker" label={t('mode.workerSearch')}
      search={{ value: query, onChange: setQuery, label: t('mode.workerSearch'), placeholder: t('mode.workerSearch') }} items={items}
      status={models.pending ? <div className="picker-status" role="status">{t('picker.loading')}</div>
        : error ? <div className="picker-status error" role="alert">{revealControls(error)}<button type="button" className="btn subtle" onClick={requestModels}>{t('picker.retry')}</button></div>
          : !items.length ? <div className="picker-status" role="status">{t('mode.workerMissing')}</div> : null}
      onEscape={close} onChoose={item => {
        close();
        if (!item.current) onChange(workers.with(index, { worker: item.id === 'auto' ? undefined : item.id, thinking }));
      }} />}
  </div>;
}
