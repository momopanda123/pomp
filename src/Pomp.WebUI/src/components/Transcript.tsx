import { memo, useCallback, useDeferredValue, useEffect, useLayoutEffect, useMemo, useRef, useState, type KeyboardEvent as ReactKeyboardEvent, type PointerEvent as ReactPointerEvent, type ReactNode, type WheelEvent as ReactWheelEvent } from 'react';
import { useT } from '../i18n';
import type { AssistantItem, OlderHistoryState, TranscriptItem, TurnErrorItem } from '../state';
import { Icon } from './Icon';
import {
  AbortedNote,
  Notice,
  ResponseBubble,
  SessionResetNote,
  TeamMessage,
  TurnErrorBanner,
  UserMessage,
} from './Messages';
import { RequestRecord } from './Dialogs';
import { ToolCard } from './ToolCard';
import { CaseCards, caseProposalId } from './CaseCards';
import { AdvisorNotesCard } from './AdvisorNotes';
import { RelayResultCard } from './RelayResult';
import { FindBar } from './FindBar';
import { FIND_ITEM } from '../transcriptFind';
import { useTranscriptFind } from '../useTranscriptFind';
import { formatChord } from '../shortcuts';
import type { PageShortcuts } from '../protocol';
import { copyText } from '../format';
import { reportStatus } from '../statusBar';
import { isMenuHandled, markMenuHandled, selectedTextIn, useContextMenu, type ContextMenuItem } from './ContextMenu';
import { ChatNames, useChatNames } from './ChatNames';

/** omp's name of the tool, or the one an ACP agent gives it on POMP's MCP server (`mcp_pomp-vs_…`, `pomp-vs: …`). */
const ACP_CASE_FEEDBACK = /(?:^|[:/._\s])(?:mcp_+)?pomp[-_]vs[_:/. ]+present_case_feedback$/i;
const isCaseFeedbackTool = (name: string) => name === 'present_case_feedback' || ACP_CASE_FEEDBACK.test(name);

interface ItemViewProps {
  root?: string; sessionId?: string; controlsEnabled?: boolean;
  item: TranscriptItem;
  teamId?: string;
  hasRelayResult: boolean;
  canRetry: boolean;
  onRetry: (item: TurnErrorItem) => void;
  onContinue?: (promptId: string) => void;
}

const ItemView = memo(function ItemView({ item, teamId, hasRelayResult, canRetry, onRetry, onContinue, root, sessionId, controlsEnabled }: ItemViewProps) {
  switch (item.kind) {
    case 'user':
      return <UserMessage item={item} teamChat={!!teamId} hasRelayResult={hasRelayResult} />;
    case 'assistant':
      return <ResponseBubble item={item} />;
    case 'teamMessage':
      return <TeamMessage item={item} />;
    case 'tool': {
      // Cases the assistant presented appear as cards in its reply, in place of the plain tool row.
      const proposalId = isCaseFeedbackTool(item.toolName) && item.state === 'done' && !item.isError ? caseProposalId(item.resultText) : null;
      return proposalId ? <CaseCards proposalId={proposalId} root={root} sessionId={sessionId} /> : <ToolCard item={item} sessionId={sessionId} controlsEnabled={controlsEnabled} />;
    }
    case 'notice':
      return <Notice item={item} />;
    case 'request':
      return <RequestRecord item={item} />;
    case 'aborted':
      return <AbortedNote byEngine={item.byEngine} onContinue={onContinue && (() => onContinue(item.promptId))} disabled={!canRetry} />;
    case 'sessionReset':
      return <SessionResetNote item={item} />;
    case 'advisor':
      return <AdvisorNotesCard item={item} />;
    case 'relayResult':
      return <RelayResultCard item={item} />;
    case 'turnError':
      return <TurnErrorBanner item={item} canRetry={canRetry} onRetry={onRetry} />;
  }
});

function WorkingIndicator() {
  const t = useT();
  return (
    <div className="working" role="status">
      <span className="dots" aria-hidden="true">
        <i />
        <i />
        <i />
      </span>
      {t('msg.working')}
    </div>
  );
}

/** Distance from the bottom (px) still counted as "at the bottom". */
const BOTTOM_SLACK = 24;
/** Distance from the top (px) at which scrolling up loads the next older page. */
const TOP_LOAD_THRESHOLD = 240;
/** Grace window (ms) attributing subsequent upward scroll events (e.g. smooth wheel/scrollbar click) to a user gesture. */
const USER_SCROLL_GRACE_MS = 350;

/** True if a nested vertically-scrollable element between `target` and `stopAt` can consume an upward wheel scroll. */
function hasScrollableUpAncestor(target: EventTarget | null, stopAt: HTMLElement): boolean {
  let node = target instanceof Element ? target : null;
  while (node && node !== stopAt) {
    if (node instanceof HTMLElement && node.scrollTop > 0 && node.scrollHeight > node.clientHeight + 1) {
      const oy = getComputedStyle(node).overflowY;
      if (oy === 'auto' || oy === 'scroll') return true;
    }
    node = node.parentElement;
  }
  return false;
}

interface TranscriptProps {
  root?: string; sessionId?: string; controlsEnabled?: boolean;
  /** Last known pixels of an open tab, before the host is ready to accept actions for it. */
  preview?: boolean;
  teamId?: string;
  items: TranscriptItem[];
  /** A turn is in progress (or about to start). */
  busy: boolean;
  pendingAsyncWork?: boolean;
  replaying: boolean;
  replayRevision: number;
  replayTruncated: boolean;
  olderHistory: OlderHistoryState | null;
  olderPrependSeq?: number;
  onLoadOlder?: () => boolean;
  showTurnBenchmarks?: boolean;
  /** The composer could take a message right now (connected, idle, no new session pending). */
  canRetry: boolean;
  /** Resends the message the given failed turn belonged to. */
  onRetry: (item: TurnErrorItem) => void;
  onContinue: (promptId: string) => void;
  /** The pending permission / dialog card, shown after the conversation (the oldest request only). */
  request?: ReactNode;
  /** The chat tab is shown: Ctrl+F opens the find bar of this conversation. */
  findEnabled?: boolean;
  /** The page's shortcuts: a chord that is Ctrl+F stays with its own command. */
  shortcuts?: PageShortcuts;
  /** Scroll to a specific turn/record after opening its conversation, loading older pages if needed. */
  jumpTarget?: TranscriptJumpTarget | null;
  onJumpConsumed?: (seq: number) => void;
}

export interface TranscriptJumpRequest {
  sessionId: string;
  promptId?: string;
  text?: string;
  advisor?: string;
  timestamp?: number;
}

export interface TranscriptJumpTarget extends TranscriptJumpRequest {
  seq: number;
}

const stripRoutingBriefs = (text: string) => text.replace(/<!--\s*pomp-(team|agent|dm):[^\s>]+\s*-->[\s\S]*?<!--\s*\/pomp-\1\s*-->/g, ' ');
const normalizeJumpText = (text: string) => stripRoutingBriefs(text).trim().replace(/\s+/g, ' ');

function findJumpItemKey(items: readonly TranscriptItem[], target: TranscriptJumpRequest, hasOlder: boolean): string | undefined {
  if (target.promptId) {
    const byPrompt = items.find(item => item.kind === 'user' && item.promptId === target.promptId);
    if (byPrompt) return byPrompt.key;
    if (hasOlder && (!target.text || target.promptId.startsWith('restored-'))) return undefined;
  }
  const at = Number.isFinite(target.timestamp) ? target.timestamp : undefined;
  // Without a time, the exact text must be unique across the whole conversation.
  if (hasOlder && at === undefined) return undefined;
  const needle = normalizeJumpText(target.text ?? '');
  const timeOnly = !needle && !target.advisor;
  if (timeOnly && at === undefined) return undefined;

  let best: string | undefined;
  let distance = Infinity;
  let oldest = Infinity;
  let tied = false;
  function consider(key: string, timestamp?: number) {
    const diff = at !== undefined && timestamp !== undefined && Number.isFinite(timestamp) ? Math.abs(timestamp - at) : Infinity;
    if (timeOnly && diff > 5 * 60 * 1000) return;
    if (!best || diff < distance) {
      best = key;
      distance = diff;
      tied = false;
    } else if (diff === distance && key !== best) tied = true;
  }
  for (const item of items) {
    if (item.kind === 'user') {
      if (item.timestamp !== undefined && Number.isFinite(item.timestamp)) oldest = Math.min(oldest, item.timestamp);
      // Cold restores replace live IDs. Only a regenerated ID can stand in for one still being sought.
      if (hasOlder && target.promptId && !item.promptId?.startsWith('restored-')) continue;
      // A substring or an unrelated nearby message isn't evidence of a match (especially for short replies).
      if (!target.advisor && (!needle || normalizeJumpText(item.text) === needle)) consider(item.key, item.timestamp);
    } else if (item.kind === 'advisor' && (target.advisor || timeOnly)) {
      for (const note of item.notes) {
        if (target.advisor && note.advisor !== target.advisor) continue;
        if (needle && normalizeJumpText(note.note) !== needle) continue;
        consider(item.key, note.at ? Date.parse(note.at) : undefined);
      }
    }
  }
  // The next page can contain a closer occurrence of the same request. Stop once that is impossible.
  if (hasOlder && at !== undefined && distance > 0 && oldest > at - distance) return undefined;
  return tied ? undefined : best;
}

/** A team's closing answer without the coordinator's reasoning; one object per item, so finished bubbles stay memoized. */
const teamAnswers = new WeakMap<AssistantItem, AssistantItem>();
function teamAnswer(item: AssistantItem): AssistantItem {
  if (!item.thinking) return item;
  let answer = teamAnswers.get(item);
  if (!answer) teamAnswers.set(item, answer = { ...item, thinking: '' });
  return answer;
}

/** Scrollable message list. Follows the newest content until the user scrolls up; scrolling back down resumes it. */
export const Transcript = memo(function Transcript({ items: history, busy, pendingAsyncWork, replaying, replayRevision, replayTruncated, olderHistory, olderPrependSeq = 0, onLoadOlder, showTurnBenchmarks = true, canRetry, onRetry, onContinue, request, root, sessionId, teamId, controlsEnabled, preview, findEnabled = true, shortcuts, jumpTarget, onJumpConsumed }: TranscriptProps) {
  const t = useT();
  const loadingOlderHistory = olderHistory?.loading === true;
  // The session assistant operates the team: only the answer that ends its turn is shown, not its narration between
  // tool calls. Project before preview, Find and rendering so a hidden message cannot leave a blank bubble, search target or benchmark.
  const items = useMemo(() => {
    if (!teamId) return history.some(item => item.kind === 'teamMessage') ? history.filter(item => item.kind !== 'teamMessage') : history;
    const visible: TranscriptItem[] = [];
    const noteUnanswered = () => {
      // A visible result, tool, request or diagnostic already accounts for this turn. A slash
      // command can finish before its detached job; never infer a delivery outcome from it.
      const user = visible.at(-1);
      if (user?.kind === 'user' && user.settled && !user.failed && !user.relay && !user.steered &&
        (!user.target || (user.target.kind === 'team' && user.target.id === teamId)) && !/^\s*(?:\/|<!--)/.test(user.text)) {
        visible.push({ kind: 'notice', key: `unanswered:${user.key}`, level: 'info', message: t('msg.noTeamReplies') });
      }
    };
    for (const item of history) {
      if (item.kind === 'assistant') {
        if (item.errorMessage || item.stopReason === 'error') {
          visible.push({ kind: 'notice', key: item.key, level: 'error', message: item.errorMessage || t('error.turn') });
        } else if (item.stopReason === 'length') {
          visible.push({ kind: 'notice', key: item.key, level: 'warning', message: t('msg.lengthCut') });
        } else if (item.done && item.text.trim() && (item.stopReason === 'stop' || item.stopReason === 'end_turn')) {
          // An ACP agent ends every message of its turn with "end_turn": the last one is the answer.
          if (item.stopReason === 'end_turn') {
            const earlier = visible.findLastIndex(it => it.kind === 'user' || (it.kind === 'assistant' && it.stopReason === 'end_turn'));
            if (visible[earlier]?.kind === 'assistant') visible.splice(earlier, 1);
          }
          visible.push(teamAnswer(item));
        }
      } else if (item.kind !== 'teamMessage' || item.teamId === teamId) {
        if (item.kind === 'user' && !item.steered && !item.subagentAccepted && !item.relay) noteUnanswered();
        visible.push(item);
      }
    }
    if (!busy && !pendingAsyncWork && !request && !replaying && !preview) noteUnanswered();
    return visible;
  }, [history, teamId, t, busy, pendingAsyncWork, request, replaying, preview]);
  const names = useChatNames(items, teamId);
  // New tab = new keyed view. Paint its tail first instead of parsing all cached Markdown on the click.
  // React fills in the entire ordered history at lower priority; authoritative live items are never deferred.
  const firstScreen = useMemo(() => preview && items.length > 24 ? items.slice(-24) : items, [preview, items]);
  const deferred = useDeferredValue(preview ? items : null, preview ? firstScreen : null);
  const paintedItems = preview ? deferred ?? firstScreen : items;
  const relayResults = useMemo(() => {
    const ids = new Set<string>();
    for (const item of paintedItems) if (item.kind === 'relayResult') ids.add(item.relayId);
    return ids;
  }, [paintedItems]);
  const wrapRef = useRef<HTMLDivElement>(null);
  const scrollRef = useRef<HTMLDivElement>(null);
  const contentRef = useRef<HTMLDivElement>(null);
  const { menuProps: transcriptMenuProps, renderMenu: renderTranscriptMenu } = useContextMenu();
  const transcriptSelectionMenu = (): ContextMenuItem[] => {
    const selected = selectedTextIn(contentRef.current);
    if (selected === undefined) return [];
    return [{ id: 'copy-selection', label: t('menu.copySelection'), testId: 'context-menu-copy-selection', onSelect: () => { void copyText(selected).then(ok => { if (!ok) reportStatus(t('msg.copyFailed')); }); } }];
  };
  const follow = useRef(true);
  const lastTop = useRef(0);
  const lastScrollHeight = useRef(0);
  const lastClientHeight = useRef(0);
  const pointerDownInScroller = useRef(false);
  const lastUserScrollUpAt = useRef(-Infinity);
  const [away, setAway] = useState(false);
  const replayRef = useRef(replaying);
  replayRef.current = replaying;
  const pageRequest = useRef<{ source: OlderHistoryState; failed: boolean } | null>(null);
  const jumpStateRef = useRef<{ seq: number; settled: boolean } | null>(null);
  const jumpSeq = !preview && jumpTarget?.sessionId === sessionId ? jumpTarget?.seq : undefined;
  const jumpPending = jumpSeq !== undefined && (jumpStateRef.current?.seq !== jumpSeq || !jumpStateRef.current.settled);
  const [jumpHighlight, setJumpHighlight] = useState<{ seq: number; key: string } | null>(null);
  useLayoutEffect(() => {
    if (jumpStateRef.current?.seq === jumpSeq) return;
    jumpStateRef.current = jumpSeq === undefined ? null : { seq: jumpSeq, settled: false };
    if (jumpSeq !== undefined) {
      setJumpHighlight(null);
      if (pageRequest.current?.failed) pageRequest.current = null;
    }
  }, [jumpSeq]);
  const consumeJump = useCallback(() => {
    const state = jumpStateRef.current;
    if (!state || state.settled) return;
    state.settled = true;
    onJumpConsumed?.(state.seq);
  }, [onJumpConsumed]);
  const interruptJump = useCallback(() => {
    if (pageRequest.current?.failed) pageRequest.current = null;
    if (!jumpStateRef.current || jumpStateRef.current.settled) return;
    follow.current = false;
    consumeJump();
  }, [consumeJump]);
  const scrollAnchor = useRef<{ key?: string; offsetTop: number; scrollHeight: number; scrollTop: number } | null>(null);
  const lastPrependSeq = useRef(olderPrependSeq);

  const onFindNavigate = useCallback(() => {
    interruptJump();
    lastUserScrollUpAt.current = performance.now();
    follow.current = false;
  }, [interruptJump]);
  const finder = useTranscriptFind({ wrap: wrapRef, scroller: scrollRef, content: contentRef, items, t, enabled: findEnabled, sessionId, reserved: shortcuts ? Object.values(shortcuts).map(chord => formatChord(chord)) : [], onNavigate: onFindNavigate });

  useEffect(() => {
    const clearPointer = () => { pointerDownInScroller.current = false; };
    window.addEventListener('pointerup', clearPointer, true);
    window.addEventListener('pointercancel', clearPointer, true);
    return () => {
      window.removeEventListener('pointerup', clearPointer, true);
      window.removeEventListener('pointercancel', clearPointer, true);
    };
  }, []);

  const captureAnchor = useCallback((el: HTMLDivElement) => {
    const scrollerTop = el.getBoundingClientRect().top;
    const wrappers = !follow.current && contentRef.current?.querySelectorAll<HTMLElement>('[data-find-key]');
    let key: string | undefined;
    let offsetTop = 0;
    if (wrappers) {
      for (const wrapper of wrappers) {
        const child = wrapper.firstElementChild as HTMLElement | null;
        if (!child) continue;
        const rect = child.getBoundingClientRect();
        if (rect.height === 0 && rect.width === 0) continue;
        if (rect.bottom > scrollerTop) {
          key = wrapper.dataset.findKey;
          offsetTop = rect.top - scrollerTop;
          break;
        }
      }
    }
    scrollAnchor.current = { key, offsetTop, scrollHeight: el.scrollHeight, scrollTop: el.scrollTop };
  }, []);

  // A reply replaces olderHistory even when React batches away the loading paint. Only a smaller
  // cursor means progress (including a page with no visible rows); don't retry failures on repaint.
  useLayoutEffect(() => {
    const page = pageRequest.current;
    if (!olderHistory || replaying) pageRequest.current = null;
    else if (olderHistory.loading) pageRequest.current = { source: olderHistory, failed: false };
    else if (page && olderHistory.cursor < page.source.cursor) pageRequest.current = null;
    else if (page && olderHistory !== page.source) page.failed = true;
  }, [olderHistory, replaying]);

  const maybeLoadOlder = useCallback((el: HTMLDivElement, forJump = false) => {
    if (!olderHistory || olderHistory.loading || preview || !onLoadOlder || replayRef.current || el.clientHeight === 0) return;
    const pending = jumpStateRef.current && !jumpStateRef.current.settled;
    if (forJump !== !!pending) return;
    if (!forJump && (el.scrollTop > TOP_LOAD_THRESHOLD || (follow.current && el.scrollHeight > el.clientHeight + 4))) return;
    if (!pageRequest.current) {
      captureAnchor(el);
      pageRequest.current = { source: olderHistory, failed: false };
      if (!onLoadOlder()) pageRequest.current.failed = true;
    }
    if (forJump && pageRequest.current.failed) consumeJump();
  }, [olderHistory, preview, onLoadOlder, captureAnchor, consumeJump]);

  const scrollToBottom = useCallback(() => {
    const el = scrollRef.current;
    if (!el || el.clientHeight === 0) return;
    el.scrollTop = el.scrollHeight;
    lastTop.current = el.scrollTop;
    lastScrollHeight.current = el.scrollHeight;
    lastClientHeight.current = el.clientHeight;
    setAway(false);
  }, []);

  const onWheel = useCallback((event: ReactWheelEvent<HTMLDivElement>) => {
    const el = scrollRef.current;
    if (event.deltaY < 0 && (!el || !hasScrollableUpAncestor(event.target, el))) {
      interruptJump();
      lastUserScrollUpAt.current = performance.now();
    } else if (event.deltaY > 0) {
      interruptJump();
      lastUserScrollUpAt.current = -Infinity;
    }
  }, [interruptJump]);

  const onPointerDown = useCallback((event: ReactPointerEvent<HTMLDivElement>) => {
    const el = scrollRef.current;
    if (!el) return;
    pointerDownInScroller.current = true;
    const rect = el.getBoundingClientRect();
    const onScrollbar = event.clientX >= rect.left + el.clientWidth || event.clientX < rect.left + el.clientLeft;
    if (onScrollbar || event.button === 1) {
      interruptJump();
      lastUserScrollUpAt.current = performance.now();
    }
  }, [interruptJump]);

  const onTouchMove = useCallback(() => {
    interruptJump();
    lastUserScrollUpAt.current = performance.now();
  }, [interruptJump]);

  const onScrollerKeyDown = useCallback((event: ReactKeyboardEvent<HTMLDivElement>) => {
    if (event.key === 'PageUp' || event.key === 'ArrowUp' || event.key === 'Home' || (event.key === ' ' && event.shiftKey)) {
      interruptJump();
      lastUserScrollUpAt.current = performance.now();
    } else if (event.key === 'PageDown' || event.key === 'ArrowDown' || event.key === 'End' || event.key === ' ') {
      interruptJump();
    }
  }, [interruptJump]);

  const onScroll = useCallback(() => {
    const el = scrollRef.current;
    if (!el || replayRef.current || el.clientHeight === 0) return;
    const scrollHeight = el.scrollHeight;
    const clientHeight = el.clientHeight;
    const scrollTop = el.scrollTop;
    const distance = scrollHeight - scrollTop - clientHeight;
    const atBottom = distance < BOTTOM_SLACK;
    const movedUp = scrollTop < lastTop.current - 1;
    const layoutChanged = scrollHeight !== lastScrollHeight.current || clientHeight !== lastClientHeight.current;
    const userInitiated = pointerDownInScroller.current || (performance.now() - lastUserScrollUpAt.current) < USER_SCROLL_GRACE_MS;

    if (movedUp && (userInitiated || !layoutChanged)) {
      if (distance > 2) follow.current = false;
    } else if (atBottom) {
      follow.current = true;
    } else if (follow.current && layoutChanged && !userInitiated) {
      // Layout shrank/grew (e.g. tool progress collapsed, composer resized) and browser clamped scrollTop
      // before ResizeObserver ran: stay pinned to the bottom instead of falsely pausing auto-scroll.
      scrollToBottom();
      return;
    }

    lastTop.current = scrollTop;
    lastScrollHeight.current = scrollHeight;
    lastClientHeight.current = clientHeight;
    setAway(!follow.current || !atBottom);
    if (!follow.current) captureAnchor(el);
    maybeLoadOlder(el);
  }, [captureAnchor, maybeLoadOlder, scrollToBottom]);

  useLayoutEffect(() => {
    if (olderPrependSeq === lastPrependSeq.current) return;
    lastPrependSeq.current = olderPrependSeq;
    const el = scrollRef.current;
    const anchor = scrollAnchor.current;
    if (!el || !anchor) return;
    // A scroll back to the tail while the page was in flight supersedes the captured anchor.
    if (follow.current) {
      scrollToBottom();
      return;
    }
    const child = anchor.key && contentRef.current?.querySelector<HTMLElement>(`[data-find-key="${CSS.escape(anchor.key)}"] > *`);
    if (child) {
      const diff = child.getBoundingClientRect().top - (el.getBoundingClientRect().top + anchor.offsetTop);
      if (Math.abs(diff) > 0.5) el.scrollTop += diff;
    } else {
      const delta = el.scrollHeight - anchor.scrollHeight;
      if (delta > 0) el.scrollTop = anchor.scrollTop + delta;
    }
    lastTop.current = el.scrollTop;
    lastScrollHeight.current = el.scrollHeight;
    lastClientHeight.current = el.clientHeight;
    setAway(el.scrollHeight - el.scrollTop - el.clientHeight >= BOTTOM_SLACK);
  }, [olderPrependSeq, scrollToBottom]);

  useEffect(() => {
    if (!jumpHighlight) return;
    const timer = window.setTimeout(() => setJumpHighlight(null), 1800);
    return () => window.clearTimeout(timer);
  }, [jumpHighlight]);

  const jumpToLatest = useCallback(() => {
    consumeJump();
    lastUserScrollUpAt.current = -Infinity;
    follow.current = true;
    scrollToBottom();
  }, [scrollToBottom, consumeJump]);

  // Content growth (streaming text, expanding a card) and viewport changes (composer resize, tab reveal) keep the tail in view.
  useLayoutEffect(() => {
    const scroller = scrollRef.current;
    const content = contentRef.current;
    if (!scroller || !content) return;
    const observer = new ResizeObserver(() => {
      if (replayRef.current) return;
      if (scroller.clientHeight === 0) {
        lastClientHeight.current = 0;
        return;
      }
      const wasHidden = lastClientHeight.current === 0;
      if (follow.current && !(jumpStateRef.current && !jumpStateRef.current.settled)) {
        scrollToBottom();
      } else if (wasHidden) {
        const maxTop = Math.max(0, scroller.scrollHeight - scroller.clientHeight);
        scroller.scrollTop = Math.min(lastTop.current, maxTop);
        lastTop.current = scroller.scrollTop;
        lastScrollHeight.current = scroller.scrollHeight;
        lastClientHeight.current = scroller.clientHeight;
        setAway(scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight >= BOTTOM_SLACK);
      } else {
        lastScrollHeight.current = scroller.scrollHeight;
        lastClientHeight.current = scroller.clientHeight;
        setAway(scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight >= BOTTOM_SLACK);
      }
    });
    observer.observe(content);
    observer.observe(scroller);
    return () => observer.disconnect();
  }, [scrollToBottom]);

  // Follow streaming updates and tab reveals synchronously before the browser's scroll step runs.
  useLayoutEffect(() => {
    const el = scrollRef.current;
    if (!el || replaying || el.clientHeight === 0) return;
    if (jumpPending) return;
    if (follow.current) {
      scrollToBottom();
    } else if (lastClientHeight.current === 0) {
      const maxTop = Math.max(0, el.scrollHeight - el.clientHeight);
      el.scrollTop = Math.min(lastTop.current, maxTop);
      lastTop.current = el.scrollTop;
      lastScrollHeight.current = el.scrollHeight;
      lastClientHeight.current = el.clientHeight;
      setAway(el.scrollHeight - el.scrollTop - el.clientHeight >= BOTTOM_SLACK);
    }
  }, [paintedItems, busy, request, loadingOlderHistory, replaying, findEnabled, jumpPending, scrollToBottom]);

  // Sending a new user message always jumps to the bottom, even when another item arrives in the same batch.
  // Restored turns arriving from RestoreTranscriptAsync never yank a history jump back to the bottom.
  const latestUserKey = useMemo(() => {
    for (let i = items.length - 1; i >= 0; i--) {
      const item = items[i]!;
      if (item.kind === 'user') return item.promptId?.startsWith('restored-') || item.relay ? undefined : item.key;
    }
    return undefined;
  }, [items]);
  const prevUserKey = useRef<string | undefined>(latestUserKey);
  useLayoutEffect(() => {
    const prev = prevUserKey.current;
    prevUserKey.current = latestUserKey;
    if (latestUserKey === undefined || latestUserKey === prev || replaying || jumpPending) return;
    lastUserScrollUpAt.current = -Infinity;
    follow.current = true;
    scrollToBottom();
  }, [latestUserKey, replaying, jumpPending, scrollToBottom]);

  const lastReplayRev = useRef(0);
  useLayoutEffect(() => {
    if (replaying || replayRevision === 0 || replayRevision === lastReplayRev.current) return;
    lastReplayRev.current = replayRevision;
    if (jumpPending) return;
    lastUserScrollUpAt.current = -Infinity;
    follow.current = true;
    scrollToBottom();
  }, [replaying, replayRevision, jumpPending, scrollToBottom]);

  // Center the requested history record in the restored transcript so earlier turns scroll up and later turns scroll down.
  useLayoutEffect(() => {
    const el = scrollRef.current;
    const content = contentRef.current;
    const state = jumpStateRef.current;
    if (!jumpPending || !jumpTarget || !state || state.settled || !el || !content || replaying || loadingOlderHistory) return;
    const hasOlder = !!olderHistory && !!onLoadOlder;
    const matchedKey = findJumpItemKey(paintedItems, jumpTarget, hasOlder);
    const box = matchedKey && content.querySelector<HTMLElement>(`[data-find-key="${CSS.escape(matchedKey)}"] > *`);
    if (!matchedKey || !box) {
      // App supplies the target only after the selected conversation's replay. Never guess readiness by elapsed time.
      if (!hasOlder) consumeJump();
      return;
    }
    const rect = box.getBoundingClientRect();
    const top = rect.top - el.getBoundingClientRect().top + el.scrollTop - Math.max(0, (el.clientHeight - rect.height) / 2);
    // The first turn of this slice may still need the preceding page to fit above the center line.
    if (top < 0 && hasOlder && !pageRequest.current?.failed) return;
    follow.current = false;
    el.scrollTop = top;
    lastTop.current = el.scrollTop;
    lastScrollHeight.current = el.scrollHeight;
    lastClientHeight.current = el.clientHeight;
    setAway(el.scrollHeight - el.scrollTop - el.clientHeight >= BOTTOM_SLACK);
    captureAnchor(el);
    setJumpHighlight({ seq: state.seq, key: matchedKey });
    consumeJump();
  }, [jumpPending, jumpTarget, paintedItems, replaying, olderHistory, loadingOlderHistory, onLoadOlder, consumeJump, captureAnchor]);

  // Request another page only after the current one has been laid out and checked for a match.
  useEffect(() => {
    const el = scrollRef.current;
    if (el) maybeLoadOlder(el, jumpPending);
  }, [jumpPending, jumpSeq, replaying, paintedItems.length, maybeLoadOlder]);

  const streaming = items.some((it) => (it.kind === 'assistant' && !it.done) || (it.kind === 'tool' && it.state === 'running'));
  const lastTurnItem = items.findLast(it => it.kind === 'aborted' || it.kind === 'user' || it.kind === 'assistant' || it.kind === 'turnError' || it.kind === 'sessionReset');

  return (
    <div className={replaying ? 'transcript-wrap replaying' : 'transcript-wrap'} ref={wrapRef}>
      <div className={showTurnBenchmarks ? 'transcript' : 'transcript hide-benchmarks'} ref={scrollRef} onScroll={onScroll} onWheel={onWheel} onPointerDown={onPointerDown} onTouchMove={onTouchMove} onKeyDown={onScrollerKeyDown} aria-busy={replaying}>
        <div className="transcript-content" ref={contentRef} inert={preview || undefined}
          onContextMenu={(event) => {
            if (isMenuHandled(event.nativeEvent)) return;
            transcriptMenuProps(transcriptSelectionMenu).onContextMenu?.(event);
            if (event.defaultPrevented) markMenuHandled(event.nativeEvent);
          }}>
          <FindBar finder={finder} />
          {loadingOlderHistory && <div className="transcript-loading-older" role="status" data-testid="older-history-loading"><span className="spinner" aria-hidden="true" /></div>}
          {replayTruncated && <div className="notice warning" role="status" data-testid="replay-truncated"><Icon name="warning" size={13} /><span>{t('msg.replayTruncated')}</span></div>}
          <ChatNames.Provider value={names}>
          {paintedItems.map((item) => (
            <div key={item.key} className={jumpHighlight?.key === item.key ? `${FIND_ITEM} jump-highlight` : FIND_ITEM} data-find-key={item.key}>
              <ItemView item={item} teamId={teamId} canRetry={canRetry} onRetry={onRetry} onContinue={item.kind === 'aborted' && item === lastTurnItem ? onContinue : undefined}
                hasRelayResult={item.kind === 'user' && !!item.relay && relayResults.has(item.relay.id)}
                root={root} sessionId={sessionId} controlsEnabled={controlsEnabled} />
            </div>
          ))}
          </ChatNames.Provider>
          {request}
          {busy && !streaming && !replaying && !request && <WorkingIndicator />}
          {renderTranscriptMenu()}
        </div>
      </div>
      {away && !replaying && (
        <button type="button" className="jump" data-testid="jump-latest" title={t('scroll.bottom')} aria-label={t('scroll.bottom')} onClick={jumpToLatest}>
          <Icon name="arrowDown" size={14} />
        </button>
      )}
    </div>
  );
});
