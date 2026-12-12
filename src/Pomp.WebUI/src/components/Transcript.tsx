import { memo, useCallback, useDeferredValue, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { useT } from '../i18n';
import type { AssistantItem, TranscriptItem, TurnErrorItem, UserItem } from '../state';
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
import { ChatNames, useChatNames } from './ChatNames';

// Prompt identity covers older live frames; even a truncated leading turn with neither
// identity gets one fallback action, not a new request for every assistant entry.
function retryRequest(item: UserItem | AssistantItem) {
  return item.actionTarget?.retryEntryId ?? item.promptId ?? item.actionTarget?.promptId;
}

interface ItemViewProps {
  root?: string; sessionId?: string; controlsEnabled?: boolean;
  item: TranscriptItem;
  teamId?: string;
  showRetry: boolean;
  hasRelayResult: boolean;
  canRetry: boolean;
  onRetry: (item: TurnErrorItem) => void;
  onContinue?: (promptId: string) => void;
}

const ItemView = memo(function ItemView({ item, teamId, showRetry, hasRelayResult, canRetry, onRetry, onContinue, root, sessionId, controlsEnabled }: ItemViewProps) {
  switch (item.kind) {
    case 'user':
      return <UserMessage item={item} teamChat={!!teamId} showRetry={showRetry} hasRelayResult={hasRelayResult} />;
    case 'assistant':
      return <ResponseBubble item={item} showRetry={showRetry} />;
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
export const Transcript = memo(function Transcript({ items: history, busy, pendingAsyncWork, replaying, replayRevision, replayTruncated, showTurnBenchmarks = true, canRetry, onRetry, onContinue, request, root, sessionId, teamId, controlsEnabled, preview, findEnabled = true, shortcuts }: TranscriptProps) {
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
  // A request can have many saved replies. Prefer the question, otherwise its last visible
  // reply (e.g. a trimmed replay). Fork still uses each bubble's own entry.
  const { retryOwners, relayResults } = useMemo(() => {
    const retryOwners = new Map<string | undefined, TranscriptItem>();
    const relayResults = new Set<string>();
    for (const item of paintedItems) {
      if (item.kind === 'relayResult') relayResults.add(item.relayId);
      if (item.kind !== 'user' && item.kind !== 'assistant') continue;
      const target = item.actionTarget;
      if (!target?.entryId || !target.canRetry) continue;
      const request = retryRequest(item);
      if (item.kind === 'user' || retryOwners.get(request)?.kind !== 'user') retryOwners.set(request, item);
    }
    return { retryOwners, relayResults };
  }, [paintedItems]);
  const wrapRef = useRef<HTMLDivElement>(null);
  const scrollRef = useRef<HTMLDivElement>(null);
  const contentRef = useRef<HTMLDivElement>(null);
  const finder = useTranscriptFind({ wrap: wrapRef, scroller: scrollRef, content: contentRef, items, t, enabled: findEnabled, sessionId, reserved: shortcuts ? Object.values(shortcuts).map(chord => formatChord(chord)) : [] });
  const follow = useRef(true);
  const lastTop = useRef(0);
  const [away, setAway] = useState(false);
  const replayRef = useRef(replaying);
  replayRef.current = replaying;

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
  }, []);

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
        <div className="transcript-content" ref={contentRef} inert={preview || undefined}>
          <FindBar finder={finder} />
          {replayTruncated && <div className="notice warning" role="status" data-testid="replay-truncated"><Icon name="warning" size={13} /><span>{t('msg.replayTruncated')}</span></div>}
          <ChatNames.Provider value={names}>
          {paintedItems.map((item) => (
            <div key={item.key} className={FIND_ITEM} data-find-key={item.key}>
              <ItemView item={item} teamId={teamId} canRetry={canRetry} onRetry={onRetry} onContinue={item.kind === 'aborted' && item === lastTurnItem ? onContinue : undefined}
                showRetry={(item.kind === 'user' || item.kind === 'assistant') && retryOwners.get(retryRequest(item)) === item}
                hasRelayResult={item.kind === 'user' && !!item.relay && relayResults.has(item.relay.id)}
                root={root} sessionId={sessionId} controlsEnabled={controlsEnabled} />
            </div>
          ))}
          </ChatNames.Provider>
          {request}
          {busy && !streaming && !replaying && !request && <WorkingIndicator />}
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
