import { AttachmentSummary } from './AttachmentSummary';
import { useEffect, useRef, useState } from 'react';
import { UserTextPreview } from './SentCaseFeedback';
import { useT } from '../i18n';
import { sessionLabel, type SessionHistoryController } from '../sessionHistory';
import type { ConversationPartner } from '../conversationProtocol';
import { ConfirmPopover } from './ConfirmPopover';
import { Icon } from './Icon';
import { revealControls } from './RevealControls';
import { SessionRename } from './SessionHeader';
import { Pager, SearchBox, usePaged } from './ui';

/**
 * The conversation list of the current tab: a dropdown under the session header that closes on an outside press, Escape or a choice; previews
 * expand under their row. It lists only the conversations with the tab's partner (POMP conversations in the Default tab), and a chosen one
 * opens in this tab.
 */
export function SessionHistory({ locale, sessionId, sessionName, sessionTitle, partner, history, disabled, renameDisabled, newDisabled, switchDisabled, onNew, onOpened, onClose }: {
  locale: string; sessionId?: string; sessionName?: string; sessionTitle: string; partner: ConversationPartner; history: SessionHistoryController;
  disabled: boolean; renameDisabled: boolean; newDisabled: boolean; switchDisabled: boolean; onNew: () => void; onOpened: () => void; onClose?: () => void;
}) {
  const t = useT(); const [query, setQuery] = useState(''); const [editing, setEditing] = useState(false);
  const [deleting, setDeleting] = useState<{ id: string; name: string; root: string; sessionId: string }>();
  const deleteAnchor = useRef<HTMLDivElement>(null);
  const [menu, setMenu] = useState<string>(); const [previewId, setPreviewId] = useState<string>();
  const opener = useRef<HTMLButtonElement | null>(null);
  const cancelDelete = () => { setDeleting(undefined); window.requestAnimationFrame(() => opener.current?.focus()); };
  const closeMenu = () => { setMenu(undefined); window.requestAnimationFrame(() => opener.current?.focus()); };
  useEffect(() => { if (menu) document.querySelector<HTMLButtonElement>('[data-testid="sessions-panel"] [role="menuitem"]:not(:disabled)')?.focus(); }, [menu]);
  // A short list needs no filter field (like the other pickers): the search appears only past ten conversations. Opening puts the
  // keyboard on the search when there is one, else on the current conversation's row.
  // A filter in use keeps its field, so a list that shrinks to ten or fewer while filtered can still be cleared.
  const tabEntries = history.state.entries.filter(entry => (entry.partner?.kind ?? 'main') === partner.kind && (partner.kind === 'main' || entry.partner?.id === partner.id));
  const searchable = tabEntries.length > 10 || query !== '';
  const panel = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const root = panel.current;
    (root?.querySelector<HTMLElement>('[data-testid="session-search"]') ?? root?.querySelector<HTMLElement>('li.current [data-testid="session-open"]') ?? root?.querySelector<HTMLElement>('[data-testid="session-open"]'))?.focus({ preventScroll: true });
  }, [searchable]);
  useEffect(() => { setEditing(false); setDeleting(undefined); setMenu(undefined); setPreviewId(undefined); }, [sessionId, history.state.root]);
  // The confirmation sits under the list: in a long or scrolled list it would open out of sight, and the delete would seem to do nothing.
  useEffect(() => { if (deleting) deleteAnchor.current?.scrollIntoView?.({ block: 'nearest' }); }, [deleting]);
  const entries = tabEntries.filter(entry => `${entry.title ?? ''} ${entry.name ?? ''} ${entry.sessionId ?? ''}`.toLocaleLowerCase().includes(query.toLocaleLowerCase()));
  const paged = usePaged(entries, query);
  const date = (value?: string) => value && Number.isFinite(Date.parse(value)) ? new Date(value).toLocaleString(locale) : '';
  return <div ref={panel} className="sessions-panel" data-testid="sessions-panel" onKeyDown={event => {
    if (event.nativeEvent.isComposing || event.keyCode === 229 || event.key !== 'Escape') return;
    event.preventDefault(); event.stopPropagation(); if (deleting) cancelDelete(); else if (menu) closeMenu(); else onClose?.();
  }}>
    <div className="sessions-toolbar"><strong>{t('session.list')}</strong>
      <button className="icon-btn" type="button" disabled={history.pending} title={t('session.refresh')} aria-label={t('session.refresh')} onClick={() => history.command('refresh')}><Icon name="restart" /></button>
      <button className="icon-btn" type="button" data-testid="sessions-new" disabled={newDisabled} onClick={onNew} title={t('status.newSession')} aria-label={t('status.newSession')}><Icon name="plus" /></button>
    </div>
    {searchable && <SearchBox value={query} onChange={setQuery} label={t('session.search')} testId="session-search" />}
    {switchDisabled && <p className="hint" data-testid="session-switch-blocked">{t('session.blocked')}</p>}
    {history.pending && <div className="picker-status" role="status" data-testid="session-loading"><span className="spinner" aria-hidden="true" /><span>{t('session.loading')}</span></div>}
    {history.error && <div className="composer-error" role="alert" data-testid="session-error"><Icon name="error" size={12} /><span>{revealControls(history.error)}</span></div>}
    <ol className="session-list" data-testid="session-list">{paged.slice.map(entry => {
      const current = sessionId !== undefined ? entry.sessionId === sessionId : entry.current === true;
      const title = current ? sessionTitle : sessionLabel(t, entry.sessionId ?? entry.id, entry.title);
      const emptyCurrent = current && entry.messageCount === 0 && !entry.name?.trim();
      const preview = previewId === entry.id && history.state.preview?.id === entry.id ? history.state.preview : undefined;
      return <li key={entry.id} className={current ? 'current' : ''} data-testid={`session-row-${entry.id}`} aria-busy={history.pendingId === entry.id || undefined}>
        <div className="session-row-main">
          <button className="session-row-open" type="button" data-testid="session-open" disabled={history.pending || (!current && switchDisabled)} onClick={() => { if (current) onOpened(); else if (history.command('switch', entry.id)) onOpened(); }}>
            <strong className="session-title">{current && <Icon name="check" size={12} />}{revealControls(title)}</strong>
            <span className="session-meta">{date(entry.modifiedUtc || entry.visitedUtc)}{entry.messageCount !== undefined && <> · {t('session.messages', { count: entry.messageCount })}</>}</span>
          </button>
          <button type="button" className="icon-btn" data-testid="session-row-menu" disabled={history.pending} title={t('session.actions')} aria-label={t('session.actions')} aria-expanded={menu === entry.id} aria-haspopup="menu" onClick={event => { opener.current = event.currentTarget; setMenu(menu === entry.id ? undefined : entry.id); }}><Icon name="more" /></button>
        </div>
        {menu === entry.id && <div className="session-row-actions" role="menu" onKeyDown={event => {
          if (event.nativeEvent.isComposing || event.keyCode === 229) return;
          const items = Array.from(event.currentTarget.querySelectorAll<HTMLButtonElement>('[role="menuitem"]:not(:disabled)'));
          if (!items.length || !['ArrowDown', 'ArrowUp', 'Home', 'End'].includes(event.key)) return;
          event.preventDefault(); const index = items.indexOf(document.activeElement as HTMLButtonElement);
          items[event.key === 'Home' ? 0 : event.key === 'End' ? items.length - 1 : (index + (event.key === 'ArrowDown' ? 1 : -1) + items.length) % items.length]?.focus();
        }}>
          <button className="btn subtle" type="button" role="menuitem" data-testid="session-preview" disabled={history.pending} onClick={() => {
            closeMenu(); if (previewId === entry.id) setPreviewId(undefined); else if (history.command('preview', entry.id)) setPreviewId(entry.id);
          }}>{t('session.preview')}</button>
          {current && <button className="btn subtle" type="button" role="menuitem" data-testid="session-rename" disabled={renameDisabled || history.busyFor('rename')} onClick={() => { setMenu(undefined); setEditing(true); }}>{t('session.rename')}</button>}
          <button className="btn subtle danger" type="button" role="menuitem" data-testid="session-delete" disabled={disabled || history.pending || emptyCurrent || !entry.sessionId}
            title={emptyCurrent ? t('session.alreadyEmpty') : undefined}
            onClick={() => { if (!entry.sessionId) return; setMenu(undefined); setDeleting({ id: entry.id, name: title, root: history.state.root, sessionId: entry.sessionId }); }}>{t('session.delete')}</button>
        </div>}
        {preview && <section className="session-preview" data-testid="session-preview-content" aria-label={t('session.preview')}>
          {preview.messages.map((message, index) => <article key={index}>
            <strong>{message.role === 'user' ? t('session.roleUser') : t('session.roleAssistant')}</strong>
            <p>{message.role === 'user' ? <UserTextPreview text={message.text} truncated={message.truncated} /> : revealControls(message.text)}</p>
            {!!message.requestFiles?.length && <AttachmentSummary files={message.requestFiles} wholeFiles testId="history-request-files" />}
            {message.truncated && <span className="hint">{t('session.messageTruncated')}</span>}
          </article>)}
          {preview.truncated && <p className="hint">{t('history.truncated')}</p>}
        </section>}
      </li>;
    })}</ol>
    <Pager paged={paged} testId="session-pager" />
    {(history.state.hidden ?? 0) > 0 && <p className="hint" role="status" data-testid="session-hidden">{t('session.hidden', { count: history.state.hidden! })}</p>}

    {deleting && <div ref={deleteAnchor} className="session-delete-anchor">
      <ConfirmPopover anchorRef={deleteAnchor} testId="session-delete-confirm" label={t('session.delete')}
        question={t('session.deleteQuestion', { name: deleting.name })} cancelLabel={t('session.cancel')} confirmLabel={t('session.delete')}
        cancelTestId="session-delete-cancel" confirmTestId="session-delete-accept" className="session-delete-confirm" enterConfirms
        confirmDisabled={disabled || history.pending} onCancel={cancelDelete} onConfirm={() => { if (history.command('delete', deleting.id, deleting)) setDeleting(undefined); }} />
    </div>}
    {editing && <SessionRename name={sessionName || history.state.current?.name || ''} disabled={renameDisabled || history.busyFor('rename')} onSave={value => history.command('rename', value)} onDone={restoreFocus => { setEditing(false); if (restoreFocus) window.requestAnimationFrame(() => opener.current?.focus()); }} />}
  </div>;
}
