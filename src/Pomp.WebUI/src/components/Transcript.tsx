import { memo, useCallback, useDeferredValue, useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { useT } from '../i18n';
import type { TranscriptItem, TurnErrorItem } from '../state';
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
      const proposalId = item.toolName === 'present_case_feedback' && item.state === 'done' && !item.isError ? caseProposalId(item.resultText) : null;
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
  hasOlderHistory?: boolean;
  loadingOlderHistory?: boolean;
  olderPrependSeq?: number;
  onLoadOlder?: () => void;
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
}

/** Scrollable message list. Follows the newest content until the user scrolls up; scrolling back down resumes it. */
export const Transcript = memo(function Transcript({ items: history, busy, pendingAsyncWork, replaying, replayRevision, replayTruncated, hasOlderHistory = false, loadingOlderHistory = false, olderPrependSeq = 0, onLoadOlder, showTurnBenchmarks = true, canRetry, onRetry, onContinue, request, root, sessionId, teamId, controlsEnabled, preview, findEnabled = true, shortcuts }: TranscriptProps) {
  const t = useT();
  // The session assistant operates the team; it is not a speaker. Project before preview, Find and
  // rendering so a hidden parent turn cannot leave a blank bubble, search target or benchmark.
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
  const finder = useTranscriptFind({ wrap: wrapRef, scroller: scrollRef, content: contentRef, items, t, enabled: findEnabled, sessionId, reserved: shortcuts ? Object.values(shortcuts).map(chord => formatChord(chord)) : [] });
  const follow = useRef(true);
  const lastTop = useRef(0);
  const [away, setAway] = useState(false);
  const replayRef = useRef(replaying);
  replayRef.current = replaying;
  const olderStateRef = useRef({ hasOlderHistory, loadingOlderHistory, preview: !!preview, onLoadOlder });
  olderStateRef.current = { hasOlderHistory, loadingOlderHistory, preview: !!preview, onLoadOlder };
  const scrollAnchor = useRef<{ key?: string; offsetTop: number; scrollHeight: number; scrollTop: number } | null>(null);
  const lastPrependSeq = useRef(olderPrependSeq);

  const captureAnchor = useCallback((el: HTMLDivElement) => {
    const scrollerTop = el.getBoundingClientRect().top;
    const wrappers = contentRef.current?.querySelectorAll<HTMLElement>('[data-find-key]');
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

  const maybeLoadOlder = useCallback((el: HTMLDivElement) => {
    const { hasOlderHistory: hasOlder, loadingOlderHistory: loadingOlder, preview: isPreview, onLoadOlder: load } = olderStateRef.current;
    if (!hasOlder || loadingOlder || isPreview || !load || replayRef.current) return;
    if (el.scrollTop <= TOP_LOAD_THRESHOLD && (!follow.current || el.scrollHeight <= el.clientHeight + 4)) {
      captureAnchor(el);
      load();
    }
  }, [captureAnchor]);

  const scrollToBottom = useCallback(() => {
    const el = scrollRef.current;
    if (el) el.scrollTop = el.scrollHeight;
  }, []);

  const onScroll = useCallback(() => {
    const el = scrollRef.current;
    if (!el || replayRef.current) return;
    const atBottom = el.scrollHeight - el.scrollTop - el.clientHeight < BOTTOM_SLACK;
    if (atBottom) follow.current = true;
    else if (el.scrollTop < lastTop.current - 1) follow.current = false; // the user scrolled up
    lastTop.current = el.scrollTop;
    setAway(!atBottom);
    if (!follow.current) captureAnchor(el);
    maybeLoadOlder(el);
  }, [captureAnchor, maybeLoadOlder]);

  useLayoutEffect(() => {
    if (olderPrependSeq === lastPrependSeq.current) return;
    lastPrependSeq.current = olderPrependSeq;
    const el = scrollRef.current;
    const anchor = scrollAnchor.current;
    if (!el || !anchor) return;
    follow.current = false;
    let restored = false;
    if (anchor.key && contentRef.current) {
      const wrappers = contentRef.current.querySelectorAll<HTMLElement>('[data-find-key]');
      for (const wrapper of wrappers) {
        if (wrapper.dataset.findKey !== anchor.key) continue;
        const child = wrapper.firstElementChild as HTMLElement | null;
        if (child) {
          const diff = child.getBoundingClientRect().top - (el.getBoundingClientRect().top + anchor.offsetTop);
          if (Math.abs(diff) > 0.5) el.scrollTop += diff;
          restored = true;
        }
        break;
      }
    }
    if (!restored) {
      const delta = el.scrollHeight - anchor.scrollHeight;
      if (delta > 0) el.scrollTop = anchor.scrollTop + delta;
    }
    lastTop.current = el.scrollTop;
    setAway(el.scrollHeight - el.scrollTop - el.clientHeight >= BOTTOM_SLACK);
  }, [olderPrependSeq]);

  useEffect(() => {
    const el = scrollRef.current;
    if (!el || !hasOlderHistory || loadingOlderHistory || replaying || preview) return;
    maybeLoadOlder(el);
  }, [hasOlderHistory, loadingOlderHistory, replaying, preview, paintedItems.length, maybeLoadOlder]);

  const jumpToLatest = useCallback(() => {
    follow.current = true;
    scrollToBottom();
  }, [scrollToBottom]);

  // Content growth (streaming text, expanding a card) and viewport changes (composer resize) keep the tail in view.
  useLayoutEffect(() => {
    const scroller = scrollRef.current;
    const content = contentRef.current;
    if (!scroller || !content) return;
    const observer = new ResizeObserver(() => {
      if (follow.current && !replayRef.current) scrollToBottom();
    });
    observer.observe(content);
    observer.observe(scroller);
    return () => observer.disconnect();
  }, [scrollToBottom]);

  // Sending a message always jumps to the bottom.
  const last = items[items.length - 1];
  const lastKey = last?.kind === 'user' ? last.key : undefined;
  useLayoutEffect(() => {
    if (lastKey === undefined || replaying) return;
    follow.current = true;
    scrollToBottom();
  }, [lastKey, replaying, scrollToBottom]);

  useLayoutEffect(() => {
    if (replaying || replayRevision === 0) return;
    follow.current = true;
    setAway(false);
    scrollToBottom();
    lastTop.current = scrollRef.current?.scrollTop ?? 0;
  }, [replaying, replayRevision, scrollToBottom]);

  const streaming = items.some((it) => (it.kind === 'assistant' && !it.done) || (it.kind === 'tool' && it.state === 'running'));
  const lastTurnItem = items.findLast(it => it.kind === 'aborted' || it.kind === 'user' || it.kind === 'assistant' || it.kind === 'turnError' || it.kind === 'sessionReset');

  return (
    <div className={replaying ? 'transcript-wrap replaying' : 'transcript-wrap'} ref={wrapRef}>
      <div className={showTurnBenchmarks ? 'transcript' : 'transcript hide-benchmarks'} ref={scrollRef} onScroll={onScroll} aria-busy={replaying}>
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
            <div key={item.key} className={FIND_ITEM} data-find-key={item.key}>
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
