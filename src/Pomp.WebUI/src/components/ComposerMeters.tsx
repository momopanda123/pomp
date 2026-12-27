import { memo, useEffect, useLayoutEffect, useRef, useState, type CSSProperties } from 'react';
import { useStatusReport } from '../statusBar';
import { useRemainingQuota, useUsageNow } from '../hooks';
import { useLocale, useT, type MessageKey } from '../i18n';
import { onMessage, send, type BasketTokens, type FastMode, type RequestFile, type SessionInfoPayload, type UsageLimit, type UsageStatus } from '../protocol';
import { newId } from '../format';
import { breakdownTokens, CONTEXT_SEGMENT_KEYS, gapFor, layoutSegments, type ContextSegmentKey } from '../contextSegments';
import '../styles/context-meter.css';
import { ACP_PROVIDER, providerLabel, providerName, type SetupReply, type SetupState } from '../setup';
import { useSetupCommands } from '../setupCommands';
import { claimUsageRequest, formatUsageAccountLabel, limitName, limitStatus, limitTimeText, quotaGauge, USAGE_REPLY_TIMEOUT_MS, usageSlots } from '../usage';
import { Icon } from './Icon';
import { plainControls, revealControls } from './RevealControls';
import { UsageOverview } from './SubscriptionUsage';

/** 1234 → "1.2k", 200000 → "200k", 1048576 → "1M": token counts for a one-line meter. */
export function shortTokens(value: number): string {
  const abs = Math.abs(value);
  const trim = (n: number): string => (n >= 100 ? Math.round(n).toString() : n.toFixed(1).replace(/\.0$/, ''));
  if (abs >= 1_000_000) return `${trim(value / 1_000_000)}M`;
  if (abs >= 1_000) return `${trim(value / 1_000)}k`;
  return Math.round(value).toString();
}

/** ok below 70 %, warning from 70 %, exhausted from 90 % (compaction is near). */
const contextStatus = (percent: number): UsageStatus => (percent >= 90 ? 'exhausted' : percent >= 70 ? 'warning' : 'ok');

// ---- Context (above the message box) ----------------------------------------------------------------------------------

/** What the next message adds (editor context, attachment list) is asked for this long after its inputs settle. */
const BASKET_DEBOUNCE_MS = 500;

interface BasketInputs {
  workspaceKey?: string;
  sessionId?: string;
  includeEditorContext?: boolean;
  editorSnapshot?: string;
  readOnly?: boolean;
  attachmentPaths?: readonly string[];
  requestFiles?: RequestFile[];
  connected?: boolean;
  /** The context was measured again (after a turn): the basket is estimated again too. */
  measuredAt?: string;
  reply?: BasketTokens | null;
}

/**
 * The basket estimate for the bar: sends `workspace/countBasketTokens` when its inputs change (debounced) and keeps only the reply
 * to the latest request. A failed reply hides the basket segment.
 */
function useBasketEstimate({ workspaceKey, sessionId, includeEditorContext, editorSnapshot, readOnly, attachmentPaths, requestFiles, connected, measuredAt, reply }: BasketInputs): number {
  const latestId = useRef<string | null>(null);
  const refreshEstimate = useRef<(() => void) | null>(null);
  const [accepted, setAccepted] = useState<BasketTokens | null>(null);
  useEffect(() => {
    setAccepted(null);
    if (!connected || (!includeEditorContext && !attachmentPaths?.length && !requestFiles?.length && !readOnly)) return;
    let timer: number;
    const request = () => {
      const requestId = newId();
      latestId.current = requestId;
      send('workspace/countBasketTokens', { requestId, root: workspaceKey ?? '', ...(sessionId ? { sessionId } : {}), includeEditorContext: includeEditorContext === true,
        ...(includeEditorContext && editorSnapshot ? { editorSnapshot } : {}),
        ...(readOnly ? { readOnly } : {}),
        attachments: attachmentPaths?.map((path) => ({ path })), ...(requestFiles?.length ? { requestFiles } : {}) });
    };
    const refresh = () => {
      window.clearTimeout(timer);
      timer = window.setTimeout(request, BASKET_DEBOUNCE_MS);
    };
    refreshEstimate.current = refresh;
    refresh();
    // The selection or active document may have changed since the composer lost focus.
    if (includeEditorContext && !editorSnapshot) window.addEventListener('focus', refresh);
    return () => {
      refreshEstimate.current = null;
      latestId.current = null;
      window.clearTimeout(timer);
      window.removeEventListener('focus', refresh);
    };
  }, [connected, workspaceKey, sessionId, includeEditorContext, editorSnapshot, readOnly, attachmentPaths, requestFiles]);
  // A new usage measurement does not invalidate the same draft. Keep its estimate during the refresh.
  useEffect(() => { if (measuredAt) refreshEstimate.current?.(); }, [measuredAt]);
  useEffect(() => {
    if (reply && reply.requestId === latestId.current) setAccepted(reply);
  }, [reply]);
  return accepted?.ok && accepted.tokens > 0 ? accepted.tokens : 0;
}

type SegmentKey = ContextSegmentKey | 'basket';

const NO_BREAKDOWN: Record<ContextSegmentKey, number> = { prompt: 0, tools: 0, mcp: 0, context: 0, skills: 0, messages: 0 };

const SEGMENT_LABELS: Record<SegmentKey, MessageKey> = {
  prompt: 'meter.seg.prompt',
  tools: 'meter.seg.tools',
  mcp: 'meter.seg.mcp',
  context: 'meter.seg.context',
  skills: 'meter.seg.skills',
  messages: 'meter.seg.messages',
  basket: 'meter.seg.basket',
};

interface ContextMeterProps extends Omit<BasketInputs, 'measuredAt' | 'reply'> {
  acp: boolean;
  session: SessionInfoPayload | null;
  /** The latest `workspace/basketTokens` reply. */
  basketTokens?: BasketTokens | null;
}

/** How full the model's context window is, from the engine's last state: a bar split by source and "42% · 84k / 200k". */
function ContextMeterView({ session, acp, basketTokens, workspaceKey, sessionId, includeEditorContext, editorSnapshot, readOnly, attachmentPaths, requestFiles, connected }: ContextMeterProps) {
  const t = useT(); const locale = useLocale();
  const current = !acp || session?.model?.provider === ACP_PROVIDER;
  const usage = current ? session?.contextUsage : undefined;
  const breakdown = usage?.breakdown;
  const measuredAt = acp && session?.isStreaming ? undefined : breakdown?.measuredAt ?? (acp ? session?.model?.id : undefined);
  const basket = useBasketEstimate({ workspaceKey, sessionId, includeEditorContext, editorSnapshot, readOnly, attachmentPaths, requestFiles, connected, measuredAt, reply: basketTokens });
  const contextWindow = usage?.contextWindow || breakdown?.contextWindow || (current && session?.model?.contextWindow) || 0;
  const tokens = breakdown ? breakdownTokens(breakdown) : undefined;
  const used = tokens ? CONTEXT_SEGMENT_KEYS.reduce((sum, key) => sum + tokens[key], 0) : 0;
  // A zero ACP reading can precede the first inference, even with a populated prompt.
  const usePromptEstimate = acp && usage?.tokens === 0 && used > 0;
  const total = usePromptEstimate ? used : usage?.tokens;

  const [open, setOpen] = useState(false);
  const rootRef = useRef<HTMLDivElement>(null);
  const buttonRef = useRef<HTMLButtonElement>(null);
  const barRef = useRef<HTMLSpanElement>(null);
  const popRef = useRef<HTMLDivElement>(null);
  const [barPx, setBarPx] = useState(0);
  const [placement, setPlacement] = useState<CSSProperties>({ visibility: 'hidden' });
  const hasDetails = !!breakdown || (total !== undefined && contextWindow > 0) || basket > 0;
  useEffect(() => { if (!hasDetails) setOpen(false); }, [hasDetails]);

  useLayoutEffect(() => {
    const bar = barRef.current;
    if (!bar) return;
    setBarPx(bar.getBoundingClientRect().width);
    if (typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(() => setBarPx(bar.getBoundingClientRect().width));
    observer.observe(bar);
    return () => observer.disconnect();
  }, [hasDetails]);

  // The popover opens upwards or downwards, whichever has the room, and never taller than that room.
  const rowCount = (breakdown ? CONTEXT_SEGMENT_KEYS.length : 0) + (basket > 0 ? 1 : 0) + (total !== undefined && contextWindow > 0 ? 1 : 0);
  useLayoutEffect(() => {
    if (!open) return;
    const place = (): void => {
      const root = rootRef.current;
      const pop = popRef.current;
      const parent = pop?.offsetParent as HTMLElement | null;
      if (!root || !pop || !parent) return;
      const anchor = root.getBoundingClientRect();
      const frame = parent.getBoundingClientRect();
      const need = pop.scrollHeight + 2;
      const above = anchor.top - 8;
      const below = window.innerHeight - anchor.bottom - 8;
      const up = need <= above || (need > below && above >= below);
      const room = Math.max(60, Math.min(up ? above : below, 460));
      setPlacement(up ? { bottom: frame.bottom - anchor.top + 3, maxHeight: room } : { top: anchor.bottom - frame.top + 3, maxHeight: room });
    };
    place();
    window.addEventListener('resize', place);
    return () => window.removeEventListener('resize', place);
  }, [open, rowCount, barPx]);

  useEffect(() => {
    if (!open) return;
    popRef.current?.focus({ preventScroll: true });
    const onPointerDown = (event: PointerEvent): void => {
      if (event.target instanceof Node && rootRef.current?.contains(event.target)) return;
      setOpen(false);
    };
    document.addEventListener('pointerdown', onPointerDown, true);
    return () => document.removeEventListener('pointerdown', onPointerDown, true);
  }, [open]);

  if (!acp && !usage && !contextWindow && !basket) return null;
  const percent = total !== undefined && contextWindow > 0 ? Math.min(100, Math.max(0, acp ? (100 * total) / contextWindow : (usage?.percent ?? (100 * total) / contextWindow))) : undefined;
  const status = percent === undefined ? 'unknown' : contextStatus(percent);
  const percentLabel = percent === undefined ? undefined : Math.round(percent);
  const count = total !== undefined ? shortTokens(total) : '—';
  const value = contextWindow > 0
    ? `${percentLabel === undefined ? '' : `${percentLabel}% · `}${count} / ${shortTokens(contextWindow)}`
    : total !== undefined ? t('tokens.exact', { count }) : count;
  const title = total === undefined ? t('meter.context')
    : percentLabel !== undefined ? t('status.context', { percent: percentLabel, tokens: total.toLocaleString(locale), window: contextWindow.toLocaleString(locale) })
    : t('meter.contextNoLimit', { tokens: total.toLocaleString(locale) });

  // Without a window, show composition rather than implying a percentage of capacity.
  const composition = (position: 'bar' | 'comp') => (
    <span className="ctx-composition" data-testid={position === 'comp' ? 'context-composition' : undefined} aria-hidden="true">
      {tokens && used > 0 ? CONTEXT_SEGMENT_KEYS.map((key) => tokens[key] > 0 &&
        <span key={key} className={`ctx-seg ctx-${key}`} data-testid={`context-${position}-seg-${key}`} style={{ flexGrow: tokens[key] }} />)
        : total !== undefined && total > 0 && <span className="ctx-seg usage-fill" style={{ flexGrow: total }} />}
      {basket > 0 && <span className="ctx-seg ctx-basket" data-testid={`context-${position}-seg-basket`} style={{ flexGrow: basket }} />}
    </span>
  );
  const hasComposition = used > 0 || basket > 0;
  const progress = Math.min(100, Math.max(0, percent ?? 0));
  const filledPx = progress > 0 ? Math.max(1, (progress / 100) * barPx) : 0;
  const basketPx = contextWindow > 0 ? (basket / contextWindow) * barPx : 0;
  const painted = contextWindow > 0 && (tokens || basketPx > 0) && barPx > 0 ? layoutSegments(tokens ?? NO_BREAKDOWN, filledPx, basketPx, barPx) : [];
  const contextSegments = painted.filter((segment) => segment.key !== 'basket');
  const basketSegment = painted.find((segment) => segment.key === 'basket');

  const bar = (
    <span
      ref={barRef}
      className="usage-bar meter-bar"
      role={percent === undefined ? 'img' : 'meter'}
      aria-label={percent === undefined ? title : t('meter.context')}
      aria-valuemin={percent === undefined ? undefined : 0}
      aria-valuemax={percent === undefined ? undefined : 100}
      aria-valuenow={percent === undefined ? undefined : progress}
      aria-valuetext={percent === undefined ? undefined : value}
    >
      {!contextWindow && hasComposition ? composition('bar') : (tokens || basketPx > 0) && barPx > 0 ? (
        <span className="ctx-track">
          {filledPx > 0 && (
            <span className="ctx-filled" style={{ width: filledPx, gap: gapFor(filledPx) }}>
              {contextSegments.length > 0
                ? contextSegments.map((segment) => <span key={segment.key} className={`ctx-seg ctx-${segment.key}`} data-testid={`context-bar-seg-${segment.key}`} style={{ width: segment.width }} />)
                : <span className="usage-fill" />}
            </span>
          )}
          {basketSegment && <span className="ctx-seg ctx-basket" data-testid="context-bar-seg-basket" style={{ width: basketSegment.width, marginLeft: filledPx > 0 ? gapFor(filledPx) : 0 }} />}
        </span>
      ) : (
        <span className="usage-fill" style={{ width: `${progress}%`, minWidth: progress > 0 ? 1 : 0 }} />
      )}
    </span>
  );

  if (!hasDetails) {
    return (
      <div className={`meter context-meter ${status}`} data-testid="context-meter" title={title}>
        {/* The bar and its value speak for themselves; the name stays in the tooltip and the accessible label. */}
        {bar}
        <span className="meter-value">{value}</span>
      </div>
    );
  }

  const tokensOf = (key: SegmentKey): number => (key === 'basket' ? basket : tokens?.[key] ?? 0);
  const percentOf = (count: number): string => contextWindow <= 0 ? '—' : `${((count / contextWindow) * 100).toFixed(1)}%`;
  const row = (key: SegmentKey, estimated: boolean) => (
    <li className="ctx-row" key={key} data-testid={`context-seg-${key}`}>
      <span className={`ctx-swatch ctx-${key}`} aria-hidden="true" />
      <span className="ctx-label">{t(SEGMENT_LABELS[key])}</span>
      <span className="ctx-tokens">{estimated ? '≈' : ''}{shortTokens(tokensOf(key))}</span>
      <span className="ctx-percent">{percentOf(tokensOf(key))}</span>
    </li>
  );
  const heading = contextWindow > 0 ? t('meter.breakdownTitle', { tokens: count, window: shortTokens(contextWindow) }) : title;
  const free = total === undefined || contextWindow <= 0 ? undefined
    : breakdown && !usePromptEstimate && (!acp || breakdown.contextWindow === contextWindow) ? breakdown.free : contextWindow - total;
  return (
    <div
      className={`meter context-meter ${status}`}
      ref={rootRef}
      data-testid="context-meter"
      title={title}
      onKeyDown={(event) => {
        if (event.key !== 'Escape' || !open || event.nativeEvent.isComposing) return;
        event.preventDefault();
        event.stopPropagation();
        setOpen(false);
        buttonRef.current?.focus({ preventScroll: true });
      }}
    >
      <button
        ref={buttonRef}
        type="button"
        className="context-meter-open"
        data-testid="context-meter-open"
        aria-haspopup="dialog"
        aria-expanded={open}
        aria-label={title}
        onClick={() => {
          if (!open) setPlacement({ visibility: 'hidden' });
          setOpen(!open);
        }}
      >
        {bar}
        <span className="meter-value">{value}{basket > 0 && !contextWindow && ` +${shortTokens(basket)}`}</span>
      </button>
      {open && (
        <div ref={popRef} className="context-breakdown" role="dialog" aria-label={heading} data-testid="context-breakdown" tabIndex={-1} style={placement}>
          <div className="context-breakdown-head">{heading}</div>
          {hasComposition && composition('comp')}
          <ul className="ctx-rows">
            {breakdown && CONTEXT_SEGMENT_KEYS.map((key) => row(key, key === 'mcp' || (key === 'messages' && breakdown.messagesEstimated === true)))}
            {basket > 0 && row('basket', true)}
            {free !== undefined && (
              <li className="ctx-row ctx-free" data-testid="context-seg-free">
                <span className="ctx-swatch" aria-hidden="true" />
                <span className="ctx-label">{t('meter.seg.free')}</span>
                <span className="ctx-tokens">{shortTokens(Math.max(0, free))}</span>
                <span className="ctx-percent">{percentOf(Math.max(0, free))}</span>
              </li>
            )}
          </ul>
        </div>
      )}
    </div>
  );
}

export const ContextMeter = memo(ContextMeterView);

// ---- Quota (below the composer bar) -----------------------------------------------------------------------------------

/**
 * The chat's usage meter stays one line: as many limits as fit whole, each at its own width (5 hours, the week, the current
 * model's own family, then the rest); the others are counted ("+2") and listed in the popover. At least one is always shown.
 */
const LIMIT_GAP_PX = 10;

/**
 * How many limits fit on the meter's line (the bars' button), without a "+N" after them and with one, from the widths of a hidden
 * copy of every limit (name, a short bar, value).
 */
function limitRoom(line: HTMLElement, sizes: HTMLElement): { all: number; withMore: number } {
  const free = line.clientWidth - 4;
  const widths = [...sizes.querySelectorAll<HTMLElement>('.quota-limit')].map((item) => item.getBoundingClientRect().width);
  const more = sizes.querySelector<HTMLElement>('.meter-more')?.getBoundingClientRect().width ?? 0;
  const fit = (room: number): number => {
    let used = 0;
    let count = 0;
    for (const width of widths) {
      used += (count > 0 ? LIMIT_GAP_PX : 0) + width;
      if (used > room) break;
      count++;
    }
    return Math.max(1, count);
  };
  return { all: fit(free), withMore: fit(free - more - LIMIT_GAP_PX) };
}

/** Usage is refreshed on its own while the page is open and idle: often enough to notice a limit filling up, not more. */
const AUTO_REFRESH_MS = 5 * 60_000;

interface QuotaMeterProps {
  session: SessionInfoPayload | null;
  setup: SetupState | null;
  replies: SetupReply[];
  connected: boolean;
  busy: boolean;
  locale: string;
  /** Opens the accounts tab (the popover's "manage accounts"). */
  onManage?: () => void;
}

/**
 * The current account's usage limits: one small bar per limit of the current model's provider.
 * Asked for when the page connects and after a turn, at most once a minute (claimUsageRequest), and every five minutes while idle.
 */
function QuotaMeterView({ session, setup, replies, connected, busy, locale, onManage }: QuotaMeterProps) {
  const t = useT();
  const remaining = useRemainingQuota();
  const { post, feedback } = useSetupCommands(replies);
  const model = session?.model ?? setup?.currentModel;
  const provider = model?.provider;
  const ready = !!provider || setup !== null;
  const usage = setup?.usage;
  const usageFeedback = feedback('usage');
  const loading = setup?.usageLoading === true || usageFeedback.pending;
  const needsAcp = !!setup?.providers?.some(account => account.id === ACP_PROVIDER && account.authenticated)
    && !usage?.reports.some(report => report.provider === ACP_PROVIDER) && !usage?.unreportedProviders?.includes(ACP_PROVIDER);
  const latest = useRef({ usage, loading });
  latest.current = { usage, loading };
  const [askedAt, setAskedAt] = useState(() => Date.now());
  // At a limit's reset time the meter shows the new window at once, also while POMP answers; a fresh report is asked for when it does not.
  const clock = useUsageNow(usage);
  const now = Math.max(askedAt, clock);
  const sessionId = session?.sessionId;
  // The destination's setup/state can follow session/info. Reconsider the first lookup when
  // the previous report or loading flag disappears, even if the model has not changed.
  const missing = !usage || needsAcp;
  useEffect(() => {
    if (!connected || !ready || (busy && !missing)) return;
    const ask = (): void => {
      const at = Date.now();
      setAskedAt(at);
      if (claimUsageRequest(sessionId, latest.current.usage, latest.current.loading, at, needsAcp)) {
        post('usage', (requestId) => ({ requestId, action: 'listUsage' }), undefined, USAGE_REPLY_TIMEOUT_MS);
      }
    };
    ask();
    const timer = window.setInterval(ask, AUTO_REFRESH_MS);
    return () => window.clearInterval(timer);
  }, [sessionId, connected, ready, provider, busy, post, clock, needsAcp, missing, missing && loading]);

  // The usage popover closes on a click outside it or Escape (like the other composer popovers).
  const [open, setOpen] = useState(false);
  const rootRef = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (!open) return;
    const onPointerDown = (event: PointerEvent): void => {
      if (event.target instanceof Node && rootRef.current?.contains(event.target)) return;
      setOpen(false);
    };
    document.addEventListener('pointerdown', onPointerDown, true);
    return () => document.removeEventListener('pointerdown', onPointerDown, true);
  }, [open]);

  // Start at the active provider, then show reported and connected accounts, including those that returned no quota.
  const available = new Set<string>();
  if (provider) available.add(provider);
  for (const report of usage?.reports ?? []) available.add(report.provider);
  for (const id of usage?.unreportedProviders ?? []) available.add(id);
  for (const account of setup?.providers ?? []) if (account.authenticated) available.add(account.id);
  for (const key of setup?.keys ?? []) available.add(key.provider);
  const providers = [...available];
  const [picked, setPicked] = useState<{ id: string; from: 'next' | 'prev' }>();
  useEffect(() => setPicked(undefined), [provider]);
  const shownProvider = picked && providers.includes(picked.id) ? picked.id : provider ?? providers[0];
  const slide = picked && picked.id === shownProvider ? picked.from : undefined;
  const index = shownProvider ? providers.indexOf(shownProvider) : -1;
  const many = providers.length > 1;
  const step = (by: 1 | -1): void => {
    const next = providers[index + by];
    if (next) setPicked({ id: next, from: by > 0 ? 'next' : 'prev' });
  };

  // The line's room follows the pane's width, the provider name beside it and the limits' own widths: measured after every render
  // (the values only change with the usage) and whenever the meter's width changes.
  const [room, setRoom] = useState({ all: 2, withMore: 1 });
  const trackRef = useRef<HTMLDivElement>(null);
  const measure = useRef((): void => {
    const track = trackRef.current;
    const line = track?.querySelector<HTMLElement>('.quota-open');
    const sizes = track?.querySelector<HTMLElement>('.quota-measure');
    if (!line || !sizes) return;
    const next = limitRoom(line, sizes);
    setRoom((last) => (last.all === next.all && last.withMore === next.withMore ? last : next));
  }).current;
  useLayoutEffect(measure);
  useLayoutEffect(() => {
    const track = trackRef.current;
    if (!track || typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(measure);
    observer.observe(track);
    return () => observer.disconnect();
  }, [ready]);

  if (!ready) return null;

  const current = shownProvider === provider;
  const modelId = model?.id;
  const activeCredId = setup?.providers?.find((p) => p.id === shownProvider)?.accounts?.find((a) => a.active)?.credentialId;
  const reports = (usage?.reports ?? [])
    .filter((report) => report.provider === shownProvider)
    .sort((a, b) => {
      if (activeCredId === undefined) return 0;
      const aActive = a.credentialId === activeCredId || a.credentialIds?.includes(activeCredId) ? 1 : 0;
      const bActive = b.credentialId === activeCredId || b.credentialIds?.includes(activeCredId) ? 1 : 0;
      return bActive - aActive;
    });
  const error = usageFeedback.error || (shownProvider === ACP_PROVIDER ? undefined : usage?.error);
  // Shared windows and the current model come first; other model quotas retain their own scope, even without a selected model.
  const allItems: { name: string; value: string; share?: number; status: UsageStatus; detail?: string }[] = [];
  for (const [index, report] of reports.entries()) {
    const slots = usageSlots(report.limits, current ? modelId : undefined);
    const account = reports.length > 1 ? formatUsageAccountLabel(report, reports) || `#${index + 1}` : undefined;
    const start = allItems.length;
    const add = (limit: UsageLimit): void => {
      const label = limitName(t, limit), gauge = quotaGauge(limit, report.fetchedAt, now, remaining, locale, t);
      allItems.push({ name: account ? `${label} · ${account}` : label, share: gauge.fraction, status: limitStatus(limit, now, report.fetchedAt),
        value: gauge.text, detail: limitTimeText(limit, now, locale, t) });
    };
    if (slots.session) add(slots.session);
    if (slots.weekly) add(slots.weekly);
    for (const model of slots.models) if (model.current) add(model.limit);
    for (const limit of slots.others) add(limit);
    // An overview (or an unrecognized model) still has real, named quotas. Never sum different models or accounts.
    if (!current || !modelId || allItems.length === start)
      for (const model of slots.models) if (!model.current) add(model.limit);
  }
  const items = allItems.length <= room.all ? allItems : allItems.slice(0, room.withMore); const moreLimits = allItems.length - items.length;
  const updated = usage?.fetchedAt !== undefined ? new Date(usage.fetchedAt).toLocaleTimeString(locale, { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }) : undefined;
  const refresh = (
    <button
      type="button"
      className="icon-btn meter-refresh"
      data-testid="quota-refresh"
      disabled={!connected || loading}
      title={t('meter.quotaRefresh')}
      aria-label={t('meter.quotaRefresh')}
      onClick={() => post('usage', (requestId) => ({ requestId, action: 'listUsage' }), undefined, USAGE_REPLY_TIMEOUT_MS)}
    >
      {loading ? <span className="spinner" aria-hidden="true" /> : <Icon name="restart" size={11} />}
    </button>
  );

  const empty = items.length > 0 ? null : loading || (shownProvider === ACP_PROVIDER && needsAcp && !error) ? <span className="meter-muted">{t('meter.quotaChecking')}</span>
    : shownProvider === ACP_PROVIDER && usage?.unreportedProviders?.includes(ACP_PROVIDER) ? <span className="meter-muted">{t('meter.quotaAcpFailed')}</span>
    : error ? <span className="meter-muted error" title={plainControls(error)}>{t('meter.quotaFailed')}</span>
    : shownProvider && usage?.reauthProviders?.includes(shownProvider) ? <span className="meter-muted">{t('meter.quotaReauth')}</span>
    : <span className="meter-muted">{t(!usage ? 'meter.quota' : shownProvider && usage.unreportedProviders?.includes(shownProvider) ? 'meter.quotaUnreported' : 'meter.quotaNone')}</span>;
  const body = usage && (usage.reports.length || usage.unreportedProviders?.includes(ACP_PROVIDER)) ? (
      <button
        type="button"
        className="quota-limits quota-open"
        data-testid="quota-open"
        aria-haspopup="dialog"
        aria-expanded={open}
        title={updated ? t('meter.quotaUpdated', { time: updated }) : undefined}
        onClick={() => {
          // The popover names each subscription by its provider: the list may not be loaded yet (the Accounts tab loads it).
          if (!open && provider !== ACP_PROVIDER && !setup?.providers?.some(account => account.id !== ACP_PROVIDER) && !feedback('providers').pending && connected) post('providers', (requestId) => ({ requestId, action: 'listProviders' }));
          if (!open && !setup?.models && usage.reports.some(report => report.provider === ACP_PROVIDER) && !feedback('models').pending && connected) post('models', requestId => ({ requestId, action: 'listModels' }));
          setOpen(!open);
        }}
      >
        {empty}
        {items.map(({ name, value, share, status, detail }, key) => (
            <span className={`quota-limit usage-row ${status}`} key={key} data-testid="quota-limit" title={plainControls([name, value, detail].filter(Boolean).join(' · '))}>
              <span className="meter-name">{revealControls(name)}</span>
              {share !== undefined && <span className="usage-bar meter-bar" aria-hidden="true">
                <span className="usage-fill" style={{ width: `${share * 100}%` }} />
              </span>}
              <span className="meter-value">{revealControls(value)}</span>
            </span>
        ))}
        {moreLimits > 0 && <span className="meter-more" data-testid="quota-more">+{moreLimits}</span>}
      </button>
    ) : empty;

  return (
    <div
      className="meter quota-meter"
      ref={rootRef}
      data-testid="quota-meter"
      aria-label={t('meter.quota')}
      role="group"
      onKeyDown={(event) => {
        if (event.key !== 'Escape' || !open || event.nativeEvent.isComposing) return;
        event.preventDefault();
        event.stopPropagation();
        setOpen(false);
      }}
    >
      {many && (
        <button type="button" className="icon-btn quota-step" data-testid="quota-prev" disabled={index <= 0} title={t('meter.quotaPrev')} aria-label={t('meter.quotaPrev')} onClick={() => step(-1)}>
          <Icon name="chevronLeft" size={11} />
        </button>
      )}
      <div className="quota-track" ref={trackRef}>
        <div className="quota-measure" aria-hidden="true">
          {allItems.map(({ name, share, value }, key) => (
            <span className="quota-limit" key={key}>
              <span className="meter-name">{revealControls(name)}</span>
              {share !== undefined && <span className="meter-bar" />}
              <span className="meter-value">{revealControls(value)}</span>
            </span>
          ))}
          <span className="meter-more">+{allItems.length}</span>
        </div>
        <div key={shownProvider} className={`quota-slide${slide ? ` from-${slide}` : ''}`} data-testid="quota-slide" data-provider={shownProvider}>
          {shownProvider && (many || !provider) && <span className="quota-provider" data-testid="quota-provider">{revealControls(providerLabel(shownProvider, providerName(setup?.providers, shownProvider)))}</span>}
          {items.length > 0 && error && <span className="quota-stale" role="img" aria-label={t('meter.quotaStale')} title={plainControls(`${t('meter.quotaStale')}: ${error}`)}><Icon name="warning" size={12} /></span>}
          {body}
        </div>
      </div>
      {many && (
        <button type="button" className="icon-btn quota-step" data-testid="quota-next" disabled={index >= providers.length - 1} title={t('meter.quotaNext')} aria-label={t('meter.quotaNext')} onClick={() => step(1)}>
          <Icon name="chevron" size={11} />
        </button>
      )}
      {refresh}
      {open && (
        <div className="quota-popover" role="dialog" aria-label={t('meter.quotaTitle')} data-testid="quota-popover">
          <div className="quota-popover-head">{t('meter.quotaTitle')}</div>
          <UsageOverview setup={setup} provider={provider} modelId={modelId} now={now} locale={locale} />
          <div className="quota-popover-foot">
            {updated && <span className="hint">{t('meter.quotaUpdated', { time: updated })}</span>}
            {onManage && (
              <button type="button" className="btn subtle small" data-testid="quota-manage" onClick={() => { setOpen(false); onManage(); }}>
                {t('meter.quotaManage')}
              </button>
            )}
          </div>
        </div>
      )}
    </div>
  );
}

export const QuotaMeter = memo(QuotaMeterView);

// ---- Fast mode (next to the effort chip) ------------------------------------------------------------------------------

/** How long a fast-mode, computer-use or permission-mode toggle waits for its reply before it gives the button back. */
export const FAST_REPLY_TIMEOUT_MS = 15_000;

/** omp's fast mode: the priority service tier of the current model's family (omp's `/fast`). A toggle with a lightning bolt. */
function FastToggleView({ acp, fast, connected }: { acp: boolean; fast: FastMode | undefined; connected: boolean }) {
  const t = useT();
  const [pending, setPending] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (pending === null) return;
    const off = onMessage((message) => {
      if (message.type !== 'session/fastResult' || message.payload.requestId !== pending) return;
      setPending(null);
      setError(message.payload.ok ? null : message.payload.error || t('fast.failed'));
    });
    const timer = window.setTimeout(() => {
      setPending(null);
      setError(t('setup.noReply'));
    }, FAST_REPLY_TIMEOUT_MS);
    return () => {
      off();
      window.clearTimeout(timer);
    };
  }, [pending, t]);

  useEffect(() => {
    if (!connected) setPending(null);
  }, [connected]);

  useStatusReport(error && plainControls(error));
  const available = !acp && fast?.available === true;
  const enabled = !acp && fast?.enabled === true;
  const title = acp ? t('setup.acp.unsupported', { control: t('fast.label') })
    : t(error ? 'fast.failed' : !available ? 'fast.unavailable'
      : !enabled ? 'fast.off' : fast?.active ? 'fast.on' : 'fast.requested');
  // Unavailable stays hoverable (aria-disabled, not disabled) so its tooltip can say why; WebView2 shows no tooltip on a disabled button.
  const inactive = !connected || !available || pending !== null;
  return (
    <button
      type="button"
      className={`icon-btn fast-toggle${error ? ' failed' : ''}`}
      data-testid="fast-toggle"
      aria-pressed={enabled}
      aria-label={t('fast.label')}
      aria-disabled={inactive}
      title={title}
      onClick={() => {
        if (inactive) return;
        const requestId = newId();
        setError(null);
        if (send('session/fast', { requestId, enabled: !enabled })) setPending(requestId);
        else setError(t('error.hostUnavailable'));
      }}
    >
      {pending !== null ? <span className="spinner" aria-hidden="true" /> : <Icon name="zap" size={13} />}
    </button>
  );
}

export const FastToggle = memo(FastToggleView);
