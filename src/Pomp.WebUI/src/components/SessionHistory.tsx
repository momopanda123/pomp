import { AttachmentSummary } from './AttachmentSummary';
import { useEffect, useLayoutEffect, useRef, useState } from 'react';
import { copyText } from '../format';
import { reportStatus } from '../statusBar';
import { UserTextPreview } from './SentCaseFeedback';
import { useT } from '../i18n';
import { sessionLabel, type SessionHistoryController } from '../sessionHistory';
import type { BackgroundSession, ConversationPartner } from '../conversationProtocol';
import { ConfirmPopover } from './ConfirmPopover';
import { Icon } from './Icon';
import { revealControls } from './RevealControls';
import { Pager, SearchBox, usePaged } from './ui';

/**
 * The conversation list of the current tab: a dropdown under the session header that closes on an outside press, Escape or a choice; previews
 * expand under their row. It lists only the conversations with the tab's partner (POMP conversations in the Default tab), and a chosen one
 * opens in this tab.
 */
export function SessionHistory({ readOnly, locale, sessionId, sessionTitle, currentName, partner, history, backgroundSessions, onOpenBackground, onStopBackground, disabled, renameDisabled, switchDisabled, onClose }: {
  readOnly?: boolean; locale: string; sessionId?: string; sessionTitle: string; currentName?: string; partner: ConversationPartner; history: SessionHistoryController;
  backgroundSessions?: readonly BackgroundSession[]; onOpenBackground?: (sessionId: string) => boolean; onStopBackground?: (sessionId: string) => void;
  disabled: boolean; renameDisabled?: boolean; switchDisabled: boolean; onClose: () => void;
}) {
  const t = useT(); const [query, setQuery] = useState('');
  const [deleting, setDeleting] = useState<{ id: string; name: string; root: string; sessionId: string }>();
  const deleteAnchor = useRef<HTMLDivElement>(null);
  const [renaming, setRenaming] = useState<{ id: string; root: string; sessionId: string; initial: string }>();
  const [renameValue, setRenameValue] = useState('');
  const renameAnchor = useRef<HTMLDivElement>(null);
  const [menu, setMenu] = useState<string>(); const [previewId, setPreviewId] = useState<string>();
  const [copiedId, setCopiedId] = useState<string>();
  const opener = useRef<HTMLButtonElement | null>(null);
  useEffect(() => {
    if (!copiedId) return;
    const timer = window.setTimeout(() => setCopiedId(undefined), 1600);
    return () => window.clearTimeout(timer);
  }, [copiedId]);
  const cancelDelete = () => { setDeleting(undefined); window.requestAnimationFrame(() => opener.current?.focus()); };
  const cancelRename = () => { setRenaming(undefined); window.requestAnimationFrame(() => opener.current?.focus()); };
  const closeMenu = () => { setMenu(undefined); window.requestAnimationFrame(() => opener.current?.focus()); };
  const submitRename = () => {
    if (!renaming || renameDisabled || history.pending) return;
    const next = renameValue.trim();
    if (!next) return;
    if (next === renaming.initial.trim()) { cancelRename(); return; }
    if (history.command('rename', next, { root: renaming.root, id: renaming.id, sessionId: renaming.sessionId })) {
      setRenaming(undefined);
      window.requestAnimationFrame(() => opener.current?.focus());
    }
  };
  // A short list needs no filter field (like the other pickers): the search appears only past ten conversations. Opening puts the
  // keyboard on the search when there is one, else on the current conversation's row.
  // A filter in use keeps its field, so a list that shrinks to ten or fewer while filtered can still be cleared.
  const tabEntries = history.state.entries.filter(entry => (entry.partner?.kind ?? 'main') === partner.kind && (partner.kind === 'main' || entry.partner?.id === partner.id));
  const entryBySessionId = new Map(tabEntries.filter(e => e.sessionId).map(e => [e.sessionId!, e] as const));
  const switchPending = history.busyFor('switch');
  const bgPriority = (item: BackgroundSession) => item.waiting ? 0 : item.isRunning ? 1 : item.completedUnseen ? 2 : 3;
  const bgState = (item: BackgroundSession): 'waiting' | 'running' | 'done' | 'idle' =>
    item.waiting ? 'waiting' : item.isRunning ? 'running' : item.completedUnseen ? 'done' : 'idle';
  const partnerBg = (backgroundSessions ?? [])
    .filter(item => item.sessionId !== sessionId && item.partner.kind === partner.kind && (partner.kind === 'main' || item.partner.id === partner.id))
    .slice()
    .sort((a, b) => bgPriority(a) - bgPriority(b));
  const searchable = tabEntries.length + partnerBg.length > 10 || query !== '';
  const lowerQuery = query.toLocaleLowerCase();
  const visibleBg = partnerBg.filter(bg => {
    const matched = entryBySessionId.get(bg.sessionId);
    return `${bg.title ?? ''} ${matched?.name ?? ''} ${matched?.title ?? ''} ${bg.sessionId}`.toLocaleLowerCase().includes(lowerQuery);
  });
  const bgIds = new Set(partnerBg.map(bg => bg.sessionId));
  const entries = tabEntries.filter(entry => !(entry.sessionId && bgIds.has(entry.sessionId))
    && `${entry.title ?? ''} ${entry.name ?? ''} ${entry.sessionId ?? ''}`.toLocaleLowerCase().includes(lowerQuery));
  const paged = usePaged(entries, query);
  const pageScope = `${sessionId ?? ''}\0${partner.kind}\0${partner.id ?? ''}\0${query}`;
  const userPagedScope = useRef<string | undefined>(undefined);
  const isUserPaged = userPagedScope.current === pageScope;
  const activeIndex = query ? -1 : entries.findIndex(entry => (sessionId !== undefined ? entry.sessionId === sessionId : entry.current === true));
  const targetPage = activeIndex >= 0 ? Math.floor(activeIndex / paged.size) : -1;
  const awaitingCurrentPage = !isUserPaged && targetPage >= 0 && targetPage !== paged.page;
  useLayoutEffect(() => {
    if (!awaitingCurrentPage) return;
    paged.setPage(targetPage);
  }, [awaitingCurrentPage, targetPage, paged.setPage]);
  const pagedControl = { ...paged, setPage: (next: number) => { userPagedScope.current = pageScope; paged.setPage(next); } };
  const panel = useRef<HTMLDivElement>(null);
  const opening = useRef(true);
  useEffect(() => { if (menu) panel.current?.querySelector<HTMLButtonElement>('[role="menuitem"]:enabled')?.focus(); }, [menu]);
  useEffect(() => {
    const root = panel.current;
    if (!root || awaitingCurrentPage || (!opening.current && document.activeElement !== root && document.activeElement !== document.body)) return;
    opening.current = false;
    // Refresh and preview briefly disable the row buttons. Keep Escape available until the request finishes.
    const button = opener.current;
    if (button?.isConnected && button.disabled) { root.focus({ preventScroll: true }); return; }
    const search = root.querySelector<HTMLElement>('[data-testid="session-search"]');
    const currentRow = root.querySelector<HTMLElement>('li.current');
    const target = button?.isConnected ? button : search
      ?? root.querySelector<HTMLElement>('li.current .session-row-open:enabled') ?? root.querySelector<HTMLElement>('.session-list button:enabled')
      ?? root.querySelector<HTMLElement>('.sessions-toolbar button:enabled');
    (target ?? root).focus({ preventScroll: !!search && target === search && !!currentRow });
  }, [searchable, history.pending, awaitingCurrentPage]);
  useEffect(() => {
    if (isUserPaged || targetPage < 0 || awaitingCurrentPage) return;
    panel.current?.querySelector<HTMLElement>('li.current')?.scrollIntoView?.({ block: 'nearest' });
  }, [isUserPaged, targetPage, awaitingCurrentPage, paged.page, paged.size, history.pending, sessionId]);
  useEffect(() => { setDeleting(undefined); setRenaming(undefined); setMenu(undefined); setPreviewId(undefined); }, [sessionId, history.state.root]);
  // The confirmation sits under the list: in a long or scrolled list it would open out of sight, and the delete would seem to do nothing.
  useEffect(() => { if (deleting) deleteAnchor.current?.scrollIntoView?.({ block: 'nearest' }); }, [deleting]);
  useEffect(() => { if (renaming) renameAnchor.current?.scrollIntoView?.({ block: 'nearest' }); }, [renaming]);
  const date = (value?: string) => value && Number.isFinite(Date.parse(value)) ? new Date(value).toLocaleString(locale) : '';
  return <div ref={panel} className="sessions-panel" data-testid="sessions-panel" tabIndex={-1} onKeyDown={event => {
    if (event.nativeEvent.isComposing || event.keyCode === 229 || event.key !== 'Escape') return;
    event.preventDefault(); event.stopPropagation(); if (deleting) cancelDelete(); else if (renaming) cancelRename(); else if (menu) closeMenu(); else onClose();
  }}>
    <div className="sessions-toolbar"><strong>{t('session.list')}</strong>
      <button className="icon-btn" type="button" disabled={history.pending} title={t('session.refresh')} aria-label={t('session.refresh')} onClick={event => { opener.current = event.currentTarget; history.command('refresh'); }}><Icon name="restart" /></button>
    </div>
    {searchable && <SearchBox value={query} onChange={setQuery} label={t('session.search')} testId="session-search" />}
    {switchDisabled && <p className="hint" data-testid="session-switch-blocked">{t('session.blocked')}</p>}
    {history.pending && <div className="picker-status" role="status" data-testid="session-loading"><span className="spinner" aria-hidden="true" /><span>{t('session.loading')}</span></div>}
    {history.error && <div className="composer-error" role="alert" data-testid="session-error"><Icon name="error" size={12} /><span>{revealControls(history.error)}</span></div>}
    {visibleBg.length > 0 && <div className="session-bg-section" data-testid="session-bg-section">
      <div className="session-bg-heading">{t('session.bg.heading')}</div>
      <ol className="session-list session-bg-list" data-testid="session-bg-list">{visibleBg.map(bg => {
        const state = bgState(bg);
        const matched = entryBySessionId.get(bg.sessionId);
        const bgTitle = sessionLabel(t, bg.sessionId, bg.title || matched?.name || matched?.title);
        const stateLabel = t(state === 'waiting' ? 'session.bg.waiting' : state === 'running' ? 'session.bg.running' : state === 'done' ? 'session.bg.done' : 'session.bg.idle');
        const stoppable = !readOnly && (bg.isRunning || bg.waiting) && !!onStopBackground;
        return <li key={bg.sessionId} className={`session-bg-row state-${state}`} data-testid={`session-bg-row-${bg.sessionId}`} data-state={state}>
          <div className="session-row-main">
            <button className="session-row-open" type="button" data-testid={`session-bg-open-${bg.sessionId}`} disabled={switchDisabled} onClick={() => {
              const ok = onOpenBackground ? onOpenBackground(bg.sessionId) : (matched ? history.command('switch', matched.id) : false);
              if (ok) onClose();
            }}>
              <strong className="session-title">
                {state === 'running'
                  ? <span className="spinner session-bg-spinner" data-testid={`session-bg-spinner-${bg.sessionId}`} aria-hidden="true" />
                  : <span className={`session-bg-dot ${state}`} aria-hidden="true" />}
                <span className="session-title-text">{revealControls(bgTitle)}</span>
                <span className={`session-bg-status ${state}`}>{stateLabel}</span>
              </strong>
              {matched && <span className="session-meta">{date(matched.modifiedUtc || matched.visitedUtc)}{matched.messageCount !== undefined && <> · {t('session.messages', { count: matched.messageCount })}</>}</span>}
            </button>
            {stoppable && <button type="button" className="icon-btn" data-testid={`session-bg-stop-${bg.sessionId}`} title={t('session.bg.stop')} aria-label={`${bgTitle} · ${t('session.bg.stop')}`} onClick={() => onStopBackground!(bg.sessionId)}><Icon name="stop" size={11} /></button>}
          </div>
        </li>;
      })}</ol>
    </div>}
    <ol className="session-list" data-testid="session-list">{paged.slice.map(entry => {
      const current = sessionId !== undefined ? entry.sessionId === sessionId : entry.current === true;
      const title = current ? sessionTitle : sessionLabel(t, entry.sessionId ?? entry.id, entry.name || entry.title);
      const emptyCurrent = current && entry.messageCount === 0 && !entry.name?.trim();
      const preview = previewId === entry.id && history.state.preview?.id === entry.id ? history.state.preview : undefined;
      return <li key={entry.id} className={current ? 'current' : ''} data-testid={`session-row-${entry.id}`} aria-busy={history.pendingId === entry.id || undefined}>
        <div className="session-row-main">
          <button className="session-row-open" type="button" data-testid="session-open" disabled={switchPending || (!current && switchDisabled)} onClick={() => { if (current || history.command('switch', entry.id)) onClose(); }}>
            <strong className="session-title">{current && <Icon name="check" size={12} />}{revealControls(title)}</strong>
            <span className="session-meta">{date(entry.modifiedUtc || entry.visitedUtc)}{entry.messageCount !== undefined && <> · {t('session.messages', { count: entry.messageCount })}</>}</span>
          </button>
          {!readOnly && <button type="button" className="icon-btn" data-testid="session-row-menu" disabled={history.pending} title={t('session.actions')} aria-label={t('session.actions')} aria-expanded={menu === entry.id} aria-haspopup="menu" onClick={event => { opener.current = event.currentTarget; setRenaming(undefined); setMenu(menu === entry.id ? undefined : entry.id); }}><Icon name="more" /></button>}
        </div>
        {menu === entry.id && <div className="session-row-actions" role="menu" aria-label={t('session.actions')} onKeyDown={event => {
          if (event.nativeEvent.isComposing || event.keyCode === 229) return;
          const items = Array.from(event.currentTarget.querySelectorAll<HTMLButtonElement>('[role="menuitem"]:not(:disabled)'));
          if (!items.length || !['ArrowDown', 'ArrowUp', 'Home', 'End'].includes(event.key)) return;
          event.preventDefault(); const index = items.indexOf(document.activeElement as HTMLButtonElement);
          items[event.key === 'Home' ? 0 : event.key === 'End' ? items.length - 1 : (index + (event.key === 'ArrowDown' ? 1 : -1) + items.length) % items.length]?.focus();
        }}>
          {entry.sessionId && <span className="session-row-id" data-testid="session-row-id">
            <code title={entry.sessionId}>{entry.sessionId}</code>
            <button type="button" className="icon-btn tiny" data-testid="session-copy-id"
              title={t(copiedId === entry.id ? 'code.copied' : 'session.copyId')}
              aria-label={t(copiedId === entry.id ? 'code.copied' : 'session.copyId')}
              onClick={async () => { if (await copyText(entry.sessionId!)) setCopiedId(entry.id); else reportStatus(t('msg.copyFailed')); }}>
              <Icon name={copiedId === entry.id ? 'check' : 'copy'} size={12} />
            </button>
          </span>}
          {!entry.sessionId?.startsWith('acp:') && <button className="btn subtle" type="button" role="menuitem" data-testid="session-preview" disabled={history.pending} onClick={() => {
            closeMenu(); setRenaming(undefined); if (previewId === entry.id) setPreviewId(undefined); else if (history.command('preview', entry.id)) setPreviewId(entry.id);
          }}>{t('session.preview')}</button>}
          <button className="btn subtle" type="button" role="menuitem" data-testid="session-rename" disabled={renameDisabled || history.pending || !entry.sessionId} onClick={() => {
            if (!entry.sessionId) return;
            const initial = (current ? (currentName ?? entry.name) : entry.name) ?? '';
            setMenu(undefined); setDeleting(undefined);
            setRenaming({ id: entry.id, root: history.state.root, sessionId: entry.sessionId, initial });
            setRenameValue(initial);
          }}>{t('session.renameAction')}</button>
          <button className="btn subtle danger" type="button" role="menuitem" data-testid="session-delete" disabled={disabled || history.pending || emptyCurrent || !entry.sessionId}
            title={emptyCurrent ? t('session.alreadyEmpty') : undefined}
            onClick={() => { if (!entry.sessionId) return; setMenu(undefined); setRenaming(undefined); setDeleting({ id: entry.id, name: title, root: history.state.root, sessionId: entry.sessionId }); }}>{t('session.delete')}</button>
        </div>}
        {renaming?.id === entry.id && <div ref={renameAnchor} className="session-row-rename" data-testid="session-row-rename">
          <input autoFocus className="session-rename" data-testid="session-row-rename-input" aria-label={t('session.name')} placeholder={t('session.rename')}
            maxLength={120} value={renameValue} disabled={renameDisabled || history.pending}
            onFocus={event => event.currentTarget.select()} onChange={event => setRenameValue(event.target.value)}
            onKeyDown={event => {
              if (event.nativeEvent.isComposing || event.keyCode === 229) return;
              if (event.key === 'Enter') { event.preventDefault(); submitRename(); }
              else if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); cancelRename(); }
            }} />
          <button className="btn primary small" type="button" data-testid="session-row-rename-save"
            disabled={renameDisabled || history.pending || !renameValue.trim() || renameValue.trim() === renaming.initial.trim()}
            onClick={submitRename}>{t('session.save')}</button>
          <button className="btn subtle small" type="button" data-testid="session-row-rename-cancel"
            onClick={cancelRename}>{t('session.cancel')}</button>
        </div>}
        {preview && <section className="session-preview" data-testid="session-preview-content" aria-label={t('session.preview')}>
          {preview.messages.map((message, index) => <article key={index}>
            <strong>{message.role === 'user' ? t('session.roleUser') : t('session.roleAssistant')}</strong>
            <p>{message.role === 'user' ? <UserTextPreview text={message.text} truncated={message.truncated} /> : revealControls(message.text)}</p>
            {!!message.requestFiles?.length && <AttachmentSummary files={message.requestFiles} requestScope testId="history-request-files" />}
            {message.truncated && <span className="hint">{t('session.messageTruncated')}</span>}
          </article>)}
          {preview.truncated && <p className="hint">{t('history.truncated')}</p>}
        </section>}
      </li>;
    })}</ol>
    <Pager paged={pagedControl} testId="session-pager" />
    {(history.state.hidden ?? 0) > 0 && <p className="hint" role="status" data-testid="session-hidden">{t('session.hidden', { count: history.state.hidden! })}</p>}

    {deleting && <div ref={deleteAnchor} className="session-delete-anchor">
      <ConfirmPopover anchorRef={deleteAnchor} testId="session-delete-confirm" label={t('session.delete')}
        question={t('session.deleteQuestion', { name: deleting.name })} cancelLabel={t('session.cancel')} confirmLabel={t('session.delete')}
        cancelTestId="session-delete-cancel" confirmTestId="session-delete-accept" className="session-delete-confirm" enterConfirms
        confirmDisabled={disabled || history.pending} onCancel={cancelDelete} onConfirm={() => { if (history.command('delete', deleting.id, deleting)) setDeleting(undefined); }} />
    </div>}
  </div>;
}
