import { memo, useContext, useRef, useState, useSyncExternalStore, type ReactNode } from 'react';
import { parseSentCaseFeedback, sentCaseFeedbackText } from '../caseFeedbackMessage';
import { rememberCopiedMessage } from '../copiedMessage';
import { splitUserReferences } from '../inlineFileReferences';
import { clip, copyText } from '../format';
import { useT, type MessageKey } from '../i18n';
import { useFindReveal } from '../findReveal';
import { engineAbortText, isEngineAbort } from '../engineAbortText';
import type {
  AssistantItem,
  NoticeItem,
  SessionResetItem,
  TeamMessageItem,
  TurnErrorItem,
  UserItem,
} from '../state';
import { AttachmentSummary } from './AttachmentSummary';
import { BubbleFooter } from './BubbleFooter';
import { Avatar, DestinationAvatar } from './AgentsTables';
import { EditorContextChip as CodeLocationChip } from './EditorContextChip';
import { Icon } from './Icon';
import { Markdown } from './Markdown';
import { ChatText } from './ChatNames';
import { plainControls, revealControls } from './RevealControls';
import { UserReferenceText, UserTextBody } from './SentCaseFeedback';
import { isTeamRoundAddress, OpenPartnerContext, useRoleTitle, useTeamTitle } from '../teamsCache';
import { useWorkState } from '../work/store';
import type { RelayStatus, SendTarget } from '../protocol';
import { markMenuHandled, useContextMenu, type ContextMenuItem } from './ContextMenu';
import { Badge, type BadgeTone } from './ui';

/** Non-empty selection text fully inside `root`, or undefined (then "Copy selection" is not offered). */
function selectionIn(root: HTMLElement): string | undefined {
  const selection = window.getSelection();
  if (!selection || selection.isCollapsed) return undefined;
  const text = selection.toString();
  if (!text) return undefined;
  const range = selection.rangeCount > 0 ? selection.getRangeAt(0) : null;
  if (!range || !root.contains(range.commonAncestorContainer)) return undefined;
  return text;
}

/** Who the user's message went to: the destination's picture and name only (the agent of a running member; POMP for the main conversation). */
function TargetBadge({ target }: { target: SendTarget }) {
  const teamTitle = useTeamTitle(target.id);
  const background = useWorkState('background');
  const agent = target.kind === 'instance' ? background?.jobs.find(job => job.id === target.id)?.agent || target.id : target.id;
  const roleTitle = useRoleTitle(agent);
  const title = (target.kind === 'main' ? 'POMP' : target.kind === 'team' ? teamTitle : roleTitle) + (target.kind === 'instance' ? ` #${target.id.slice(-8)}` : '');
  const kind = target.kind === 'main' ? 'main' : target.kind === 'team' ? 'team' : 'agent';
  return <div className="message-target-badge" data-testid="message-target-badge">
    <DestinationAvatar kind={kind} id={kind === 'main' ? undefined : agent} size={14} />
    <span className="message-target-name" title={plainControls(title)}>{revealControls(title)}</span>
  </div>;
}

const RELAY_TONES: Record<RelayStatus, BadgeTone> = { sending: 'info', delivered: 'info', working: 'accent', waiting: 'warn', approval: 'warn', done: 'ok', failed: 'error', stopped: 'neutral', unknown: 'neutral' };

/** Sent messages and their results use the same first row throughout the relay. */
export function RelayHeader({ target, status, result = false }: { target: SendTarget; status: RelayStatus; result?: boolean }) {
  const t = useT();
  const open = useContext(OpenPartnerContext);
  return <div className="relay-header" data-testid={result ? undefined : 'relay-status'} data-relay-status={status}>
    <TargetBadge target={target} />
    <Badge tone={RELAY_TONES[status]} testId={result ? 'relay-result-status' : 'relay-status-badge'}>{t(`relay.status.${status}` as MessageKey)}</Badge>
    {open && target.kind !== 'instance' && <button type="button" className="btn subtle small relay-open" data-testid="relay-open-tab" title={t('relay.openTitle')} onClick={() => open(target)}><Icon name="external" size={12} />{t('relay.open')}</button>}
  </div>;
}

/** The routing brief the host wrapped in comments in a user message: [1] kind, [2] team or agent id, [3] the brief; null when there is none. */
export const teamBriefMatch = (text: string): RegExpExecArray | null => /<!--\s*pomp-(team|agent|dm):([^\s>]+)\s*-->([\s\S]*?)<!--\s*\/pomp-\1\s*-->/.exec(text);

function TeamBriefCard({ teamId, kind = 'team', content, findKey }: { teamId: string; kind?: 'team' | 'agent' | 'dm'; content: string; findKey: string }) {
  const [open, setOpen] = useState(false);
  useFindReveal(findKey, () => setOpen(true));
  const teamTitle = useTeamTitle(teamId);
  const background = useWorkState('background');
  const agent = kind === 'dm' ? background?.jobs.find(job => job.id === teamId)?.agent || teamId : teamId;
  const roleTitle = useRoleTitle(agent);
  const title = kind === 'team' ? teamTitle : roleTitle;

  return (
    <div className="team-brief-card" data-testid={`${kind}-brief-card`} data-find-collapsed={open ? undefined : ''}>
      <button
        type="button"
        className="team-brief-toggle"
        data-testid={`${kind}-brief-toggle`}
        aria-expanded={open}
        onClick={() => setOpen((v) => !v)}
      >
        <Icon name="chevron" size={12} className={open ? 'chevron open' : 'chevron'} />
        <DestinationAvatar kind={kind === 'team' ? 'team' : 'agent'} id={agent} size={14} />
        <strong>{revealControls(title)}</strong>
      </button>
      {open && (
        <div className="team-brief-body" data-testid={`${kind}-brief-body`}>
          <pre><UserReferenceText text={content} reveal /></pre>
        </div>
      )}
    </div>
  );
}

function EditorContextChip({ context }: { context: UserItem['editorContext'] }) {
  return context?.path ? <div className="user-editor-context"><CodeLocationChip context={context} /></div> : null;
}

/** A team reply identifies its author; direct exchanges also name the recipient. */
function TeamSpeaker({ avatar, name, role, children }: { avatar: ReactNode; name: string; role?: string; children?: ReactNode }) {
  return <header className="team-speaker">
    <span className="team-speaker-author">
      {avatar}
      <strong className="team-speaker-name"><bdi>{revealControls(name)}</bdi></strong>
      {role && <bdi className="team-speaker-role" title={plainControls(role)}>{revealControls(role)}</bdi>}
    </span>
    {children}
  </header>;
}

export const UserMessage = memo(function UserMessage({ item, teamChat }: { item: UserItem; teamChat: boolean }) {
  const t = useT();
  const { menuProps, renderMenu } = useContextMenu();
  const bubbleRef = useRef<HTMLDivElement>(null);
  // Host-authored routing briefs stay collapsed; text outside their comments is unchanged.
  const teamMatch = teamBriefMatch(item.text);
  // What "Copy message" puts on the clipboard: readable text. Pasted into the message input it comes back as the message itself, with
  // its chips and attached files (copiedMessage).
  const copyBody = (): string => {
    const readable = (text: string): string => {
      const feedback = parseSentCaseFeedback(text);
      return feedback ? sentCaseFeedbackText(feedback, t) : splitUserReferences(text).map(part => typeof part === 'string'
        ? part : 'startLine' in part ? `${part.path}:${part.startLine}–${part.endLine}\n${part.text}` : part.fullPath).join('');
    };
    // A routing brief is the host's text, not the user's: "Copy message" copies what the user wrote around it (everything when that is nothing).
    const own = teamMatch ? [item.text.slice(0, teamMatch.index), item.text.slice(teamMatch.index + teamMatch[0].length)].map(part => part.trim()).filter(Boolean) : [item.text];
    const plain = own.map(readable).join('\n\n') || readable(item.text);
    const text = own.join('\n\n'), attachments = item.attachments ?? [], requestFiles = item.requestFiles ?? [];
    // Only the user's own draft is remembered (not a brief alone, not the host's wording of case comments), and only when the text leaves something out.
    rememberCopiedMessage(own.length > 0 && !own.some(part => parseSentCaseFeedback(part)) && (attachments.length > 0 || requestFiles.length > 0 || text !== plain)
      ? { plain, text, attachments, requestFiles } : undefined);
    return plain;
  };
  const messageMenu = (): ContextMenuItem[] => {
    const root = bubbleRef.current;
    if (!root) return [];
    const items: ContextMenuItem[] = [{ id: 'copy-message', label: t('menu.copyMessage'), testId: 'context-menu-copy-message', onSelect: () => { void copyText(copyBody()); } }];
    const selected = selectionIn(root);
    if (selected !== undefined) items.push({ id: 'copy-selection', label: t('menu.copySelection'), testId: 'context-menu-copy-selection', onSelect: () => { void copyText(selected); } });
    return items;
  };
  // Attachment chips keep their own menu (copy path); the bubble menu covers the message text.
  const bubbleHandlers = {
    onContextMenu: (event: React.MouseEvent): void => {
      if ((event.target as Element | null)?.closest('[data-attachment-menu]')) return;
      menuProps(messageMenu).onContextMenu?.(event);
      if (event.defaultPrevented) markMenuHandled(event.nativeEvent);
    },
    onKeyDown: (event: React.KeyboardEvent): void => {
      menuProps(messageMenu).onKeyDown?.(event);
    },
  };
  // Dimmed until the host confirms the prompt with chat/turnStarted; marked when its turn ended without running.
  const state = item.failed ? 'failed' : item.promptId === undefined ? 'pending' : '';

  // Check for IRC message: [IRC `a` → `b`]\n\n<body>
  const ircMatch = !teamChat && /^\[IRC `([^`\r\n]+)` → `([^`\r\n]+)`\]\r?\n\r?\n([\s\S]*)$/.exec(item.text.trim());
  if (ircMatch) {
    const from = ircMatch[1]!.trim();
    const to = ircMatch[2]!.trim();
    const body = ircMatch[3]!.trim();
    return (
      <div className={state ? `msg user irc ${state}` : 'msg user irc'}>
        <div className="irc-line" data-testid="irc-line">
          <span className="irc-agents"><ChatText text={from} reveal /> → <ChatText text={to} reveal />:</span>{' '}
          <span className="irc-body"><UserReferenceText text={body} reveal singleLine /></span>
        </div>
        {!!item.requestFiles?.length && <AttachmentSummary files={item.requestFiles} wholeFiles testId="user-request-files" />}
        <EditorContextChip context={item.editorContext} />
        <BubbleFooter item={item} copyBody={copyBody} />
      </div>
    );
  }

  if (teamMatch) {
    const kind = teamMatch[1] as 'team' | 'agent' | 'dm';
    const teamId = teamMatch[2]!;
    const teamContent = teamMatch[3]!.trim();
    const before = item.text.slice(0, teamMatch.index).trim();
    const after = item.text.slice(teamMatch.index + teamMatch[0].length).trim();
    return (
      <div className={state ? `msg user ${state}` : 'msg user'} role="article" aria-label={t('msg.yourMessage')} ref={bubbleRef} tabIndex={-1} {...bubbleHandlers}>
        {before && <UserTextBody text={before} reveal />}
        <TeamBriefCard kind={kind} teamId={teamId} content={teamContent} findKey={item.key} />
        {after && <UserTextBody text={after} reveal />}
        {item.attachments && item.attachments.length > 0 && <AttachmentSummary files={item.attachments} testId="user-attachments" />}
        {!!item.requestFiles?.length && <AttachmentSummary files={item.requestFiles} wholeFiles testId="user-request-files" />}
        <EditorContextChip context={item.editorContext} />
        {item.failed && (
          <div className="user-failed" role="alert">
            <Icon name="error" size={12} />
            <span>{item.failed.message ? `${t('msg.notSent')} — ${engineAbortText(item.failed.message, t)}` : t('msg.notSent')}</span>
          </div>
        )}
        <BubbleFooter item={item} copyBody={copyBody} />
        {renderMenu()}
      </div>
    );
  }

  return (
    <div className={state ? `msg user ${state}` : 'msg user'} role="article" aria-label={t('msg.yourMessage')} ref={bubbleRef} tabIndex={-1} {...bubbleHandlers}>
      {/* No badge = the conversation itself answered; a badge names the one-message target (an agent, team or running member). */}
      {item.target && (item.relay ? <>
        <RelayHeader target={item.target} status={item.relay.status} />
        {item.relay.detail && <div className="relay-status-detail">{revealControls(item.relay.detail)}</div>}
      </> : item.target.kind !== 'main' && <TargetBadge target={item.target} />)}
      {item.steered && <div className={item.withdrawn ? 'message-steered-badge withdrawn' : 'message-steered-badge'} data-testid="message-steered" title={t(item.withdrawn ? 'msg.steerWithdrawnTitle' : 'msg.steeredTitle')}><Icon name={item.withdrawn ? 'stop' : 'zap'} size={12} /><span>{t(item.withdrawn ? 'msg.steerWithdrawn' : 'msg.steered')}</span></div>}
      {item.subagentAccepted && <div className="message-steered-badge" data-testid="message-subagent-accepted" title={t('msg.subagentAcceptedTitle')}><Icon name="check" size={12} /><span>{t('msg.subagentAccepted')}</span></div>}
      <UserTextBody text={item.text} />
      {item.attachments && item.attachments.length > 0 && <AttachmentSummary files={item.attachments} testId="user-attachments" />}
      {!!item.requestFiles?.length && <AttachmentSummary files={item.requestFiles} wholeFiles testId="user-request-files" />}
      <EditorContextChip context={item.editorContext} />
      {item.failed && (
        <div className="user-failed" role="alert">
          <Icon name="error" size={12} />
          <span>{item.failed.message ? `${t('msg.notSent')} — ${engineAbortText(item.failed.message, t)}` : t('msg.notSent')}</span>
        </div>
      )}
      <BubbleFooter item={item} copyBody={copyBody} />
      {renderMenu()}
    </div>
  );
});

interface ResponseScope { canStage?: boolean; root?: string; sessionId?: string }

function useTeamSpeaker(address: string, role?: string) {
  const title = useRoleTitle(role ?? '');
  const generated = isTeamRoundAddress(address, role);
  const name = generated ? title : address;
  const detail = generated ? role : title;
  const badge = detail && detail !== name ? detail : undefined;
  return { name, badge, label: badge ? `${name} (${badge})` : name };
}

export const TeamMessage = memo(function TeamMessage({ item, ...scope }: { item: TeamMessageItem } & ResponseScope) {
  const t = useT();
  const from = useTeamSpeaker(item.from, item.fromRole);
  const to = useTeamSpeaker(item.to, item.toRole);
  const result = item.messageKind === 'result';
  return <ResponseBubble item={item} {...scope} label={result ? t('msg.teamResultFrom', { from: from.label }) : t('msg.teamMessage', { from: from.label, to: to.label })} speaker={
    <TeamSpeaker name={from.name} role={from.badge} avatar={item.fromRole
      ? <DestinationAvatar kind="agent" id={item.fromRole} size={18} />
      : <Avatar name={item.from} label={item.from} size={18} />}>
      {result ? <span className="team-response-label">{t('msg.teamResult')}</span> :
        <span className="team-speaker-recipient" title={plainControls(to.label)}>
          <span aria-hidden="true">→</span><DestinationAvatar kind="agent" id={item.toRole || item.to} size={14} decorativeInitial /><bdi><strong>{revealControls(to.name)}</strong>{to.badge && ` (${plainControls(to.badge)})`}</bdi>
        </span>}
    </TeamSpeaker>
  } />;
});

/** A viewer preference shared by every reasoning block, without rewriting an explicitly opened/closed block. */
const THINKING_EXPAND_KEY = 'pomp.thinking.autoExpand';
let thinkingAutoExpand = (() => {
  try { return localStorage.getItem(THINKING_EXPAND_KEY) === 'true'; } catch { return false; }
})();
const thinkingListeners = new Set<() => void>();
const subscribeThinking = (listener: () => void) => {
  thinkingListeners.add(listener);
  return () => { thinkingListeners.delete(listener); };
};
const setThinkingAutoExpand = (value: boolean) => {
  thinkingAutoExpand = value;
  try { localStorage.setItem(THINKING_EXPAND_KEY, String(value)); } catch { /* Storage is an optional viewer preference. */ }
  thinkingListeners.forEach(listener => listener());
};

/** Reasoning may be toggled per message; the persisted preference applies to every block by default. */
function Thinking({ text, live }: { text: string; live: boolean }) {
  const t = useT();
  const autoExpand = useSyncExternalStore(subscribeThinking, () => thinkingAutoExpand, () => thinkingAutoExpand);
  const [manualOpen, setManualOpen] = useState<boolean | undefined>();
  const open = manualOpen ?? autoExpand;
  const preview = live && !open ? clip(text.slice(-240).trim().split('\n').pop() ?? '', 140) : '';
  return (
    <div className={live ? 'thinking live' : 'thinking'}>
      <div className="thinking-controls">
        <button type="button" className="thinking-head" aria-expanded={open} onClick={() => setManualOpen(!open)}>
          <Icon name="chevron" size={12} className={open ? 'chevron open' : 'chevron'} />
          <span className="thinking-title">{live ? t('msg.thinkingLive') : t('msg.thinking')}</span>
          {preview && <span className="thinking-preview">{preview}</span>}
        </button>
        <button type="button" className="thinking-auto" data-testid="thinking-auto-expand" aria-pressed={autoExpand}
          title={t('msg.thinkingAutoExpand')} onClick={() => { setManualOpen(undefined); setThinkingAutoExpand(!autoExpand); }}>
          {t('msg.thinkingAutoExpand')}
        </button>
      </div>
      {open && <div className="thinking-body">{text}</div>}
    </div>
  );
}

/** All authored replies use one body, footer and context menu. Only host metadata supplies a team speaker. */
export function ResponseBubble({ item, speaker, label, canStage, root, sessionId }: { item: AssistantItem | TeamMessageItem; speaker?: ReactNode; label?: string } & ResponseScope) {
  const t = useT();
  const { menuProps, renderMenu } = useContextMenu();
  const bubbleRef = useRef<HTMLDivElement>(null);
  const messageMenu = (): ContextMenuItem[] => {
    const root = bubbleRef.current;
    if (!root) return [];
    const items: ContextMenuItem[] = [{ id: 'copy-message', label: t('menu.copyMessage'), testId: 'context-menu-copy-message', onSelect: () => { void copyText(item.text); } }];
    const selected = selectionIn(root);
    if (selected !== undefined) items.push({ id: 'copy-selection', label: t('menu.copySelection'), testId: 'context-menu-copy-selection', onSelect: () => { void copyText(selected); } });
    return items;
  };
  const bubbleHandlers = {
    onContextMenu: (event: React.MouseEvent): void => {
      menuProps(messageMenu).onContextMenu?.(event);
      if (event.defaultPrevented) markMenuHandled(event.nativeEvent);
    },
    onKeyDown: (event: React.KeyboardEvent): void => {
      menuProps(messageMenu).onKeyDown?.(event);
    },
  };

  const assistant = item.kind === 'assistant' ? item : undefined;
  const member = item.kind === 'teamMessage';
  const complete = member || (assistant?.done && !assistant.errorMessage && !['length', 'error', 'aborted'].includes(assistant.stopReason ?? ''));

  return (
    <div className={member ? 'msg assistant team-message' : 'msg assistant'} role={label ? 'article' : undefined} aria-label={label && plainControls(label)} data-testid={member ? 'team-message' : undefined} ref={bubbleRef} tabIndex={-1} {...bubbleHandlers}>
      {speaker}
      {assistant?.thinking && <Thinking text={assistant.thinking} live={!assistant.done && !assistant.text} />}
      {item.text && <Markdown text={member ? plainControls(item.text) : item.text} allowStage={!!complete && !!root && !!sessionId} canStage={canStage} root={root} sessionId={sessionId} />}
      {assistant?.errorMessage && (
        <div className="inline-error" role="alert">
          <Icon name="error" size={13} />
          <span>{engineAbortText(assistant.errorMessage, t)}</span>
        </div>
      )}
      {assistant?.stopReason === 'length' && <div className="msg-note">{t('msg.lengthCut')}</div>}
      {(assistant?.textTruncated || assistant?.thinkingTruncated) && <div className="msg-note" data-testid="msg-truncated">{t('msg.truncated')}</div>}
      <BubbleFooter item={item} />
      {renderMenu()}
    </div>
  );
}

export const Notice = memo(function Notice({ item }: { item: NoticeItem }) {
  const t = useT();
  const message = engineAbortText(item.message, t);
  return (
    <div className={item.format === 'pre' ? `notice ${item.level} command-output` : `notice ${item.level}`} role={item.level === 'error' ? 'alert' : 'status'}>
      <Icon name={item.level} size={13} />
      {item.format === 'pre' ? <pre className="notice-pre">{plainControls(message)}</pre> : <span className="notice-text">{message}</span>}
    </div>
  );
});

/** Divider shown when omp continues in a new session: the conversation above is no longer part of its context. */
export const SessionResetNote = memo(function SessionResetNote(_props: { item: SessionResetItem }) {
  const t = useT();
  return (
    <div className="notice warning session-reset" role="status">
      <Icon name="warning" size={13} />
      <span className="notice-text">{t('msg.sessionReset')}</span>
    </div>
  );
});

export const AbortedNote = memo(function AbortedNote({ byEngine, onContinue, disabled }: { byEngine?: boolean; onContinue?: () => void; disabled: boolean }) {
  const t = useT();
  return (
    <div className="notice aborted" role="status" data-testid={byEngine ? 'aborted-by-engine' : undefined}>
      <Icon name="stop" size={11} />
      <span className="notice-text">{t(byEngine ? 'msg.abortedByEngine' : 'msg.aborted')}</span>
      {onContinue && <button type="button" className="btn small" data-testid="continue-stopped" disabled={disabled} onClick={onContinue}><Icon name="play" size={12} />{t('msg.continueStopped')}</button>}
    </div>
  );
});

/**
 * Banner shown when a turn ends with status "error"; offers a retry of the message that turn belonged to when retryable.
 * The retry is disabled when this page no longer knows that message (e.g. the page was reloaded during the turn).
 */
export const TurnErrorBanner = memo(function TurnErrorBanner({
  item,
  canRetry,
  onRetry,
}: {
  item: TurnErrorItem;
  canRetry: boolean;
  onRetry: (item: TurnErrorItem) => void;
}) {
  const t = useT();
  const { code, message, retryable } = item.error;
  return (
    <div className="turn-error" role="alert">
      <div className="turn-error-head">
        <Icon name="error" size={14} />
        <strong>{t('error.turn')}</strong>
        {code && !isEngineAbort(message) && <code className="turn-error-code">{code}</code>}
      </div>
      {message && <div className="turn-error-message">{engineAbortText(message, t)}</div>}
      {retryable && (
        <div className="turn-error-actions">
          <button
            type="button"
            className="btn"
            data-testid="retry"
            disabled={!canRetry || item.retryText === undefined}
            onClick={() => onRetry(item)}
          >
            <Icon name="restart" size={12} />
            {t('error.retry')}
          </button>
        </div>
      )}
    </div>
  );
});
