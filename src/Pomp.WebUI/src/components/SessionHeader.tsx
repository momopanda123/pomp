import { useEffect, useRef, useState, type ReactNode } from 'react';
import { useT } from '../i18n';
import type { BackgroundSession } from '../conversationProtocol';
import type { SessionHistoryController } from '../sessionHistory';
import { Icon } from './Icon';
import { revealControls } from './RevealControls';
import { useStatusReport } from '../statusBar';

/**
 * Inline rename, like renaming a file in an explorer: Enter or a click anywhere else saves a changed name, Escape (or an unchanged or
 * empty name) leaves it as it was. No confirm/cancel buttons. `onDone(restoreFocus)`: true after Enter/Escape (the keyboard stays in
 * the header), false after a click elsewhere (focus stays where the user clicked). Empty names remain placeholders.
 */
function SessionRename({ name, disabled, onSave, onDone }: { name: string; disabled: boolean; onSave: (name: string) => boolean; onDone: (restoreFocus: boolean) => void }) {
  const t = useT(); const [value, setValue] = useState(name); const finished = useRef(false);
  const finish = (save: boolean, restoreFocus: boolean): void => {
    if (finished.current) return;
    finished.current = true;
    const next = value.trim();
    if (save && next && next !== name.trim() && !disabled) onSave(next);
    onDone(restoreFocus);
  };
  return <input autoFocus className="session-rename" data-testid="session-rename-input" aria-label={t('session.name')} value={value} maxLength={120} disabled={disabled}
    placeholder={t('session.rename')} onFocus={event => event.currentTarget.select()} onChange={event => setValue(event.target.value)}
    onBlur={() => finish(true, false)} onKeyDown={event => {
      if (event.nativeEvent.isComposing || event.keyCode === 229) return;
      if (event.key === 'Enter') { event.preventDefault(); finish(true, true); }
      else if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); finish(false, true); }
    }} />;
}

export function SessionHeader({ readOnly, sessionId, name, title, history, backgroundSessions, disabled, newDisabled, onNew, listOpen, onToggleList, children }: {
  readOnly?: boolean; sessionId?: string; name?: string; title: string; history: SessionHistoryController; backgroundSessions?: readonly BackgroundSession[]; disabled: boolean; newDisabled: boolean; onNew: () => void;
  listOpen: boolean; onToggleList: () => void; children?: ReactNode;
}) {
  const t = useT(); const [editing, setEditing] = useState(false); const nameButton = useRef<HTMLButtonElement>(null);
  const returnToName = useRef(false);
  const renameDisabled = disabled || !sessionId || history.busyFor('rename');
  useEffect(() => { returnToName.current = false; setEditing(false); }, [sessionId]);
  useEffect(() => {
    if (!returnToName.current || editing || renameDisabled) return;
    returnToName.current = false;
    if (document.activeElement === document.body) nameButton.current?.focus();
  }, [editing, renameDisabled]);
  // A failed rename or conversation-list request is reported in the VS status bar, not as a line under the header (the open list
  // shows its own error).
  useStatusReport(listOpen ? null : history.error);
  const bg = backgroundSessions ?? [];
  const bgWaiting = bg.filter(item => item.waiting).length;
  const bgDone = bg.filter(item => item.completedUnseen && !item.waiting && !item.isRunning).length;
  const bgRunning = bg.filter(item => item.isRunning && !item.waiting).length;
  const quickParts = [t('session.quick')];
  if (bgWaiting > 0) quickParts.push(t('session.bg.summaryWaiting', { count: bgWaiting }));
  if (bgDone > 0) quickParts.push(t('session.bg.summaryDone', { count: bgDone }));
  if (bgRunning > 0) quickParts.push(t('session.bg.summaryRunning', { count: bgRunning }));
  const quickTitle = quickParts.join(' · ');
  const badgeTotal = bgWaiting + bgDone;
  return <div className="session-header" data-testid="session-header">
    {readOnly ? <span className="session-name" data-testid="session-name">{revealControls(title)}</span> : editing ? <SessionRename name={name || ''} disabled={renameDisabled} onSave={value => history.command('rename', value)} onDone={restoreFocus => { returnToName.current = restoreFocus; setEditing(false); }} />
      : <button ref={nameButton} className="session-name" type="button" disabled={renameDisabled} title={t('session.rename')} data-testid="session-name" onClick={() => setEditing(true)}>{revealControls(title)}</button>}
    <button className="icon-btn session-quick-btn" type="button" data-testid="session-quick" aria-label={quickTitle} title={quickTitle} aria-controls="conversation-list" aria-expanded={listOpen} onClick={onToggleList}>
      <Icon name="chevronDown" size={12} />
      {bgWaiting > 0 ? <span className="session-quick-count" data-testid="session-quick-badge" aria-hidden="true">{badgeTotal > 99 ? '99+' : badgeTotal}</span>
        : bgDone > 0 ? <span className="session-quick-dot done" data-testid="session-quick-dot" data-state="done" aria-hidden="true" />
        : bgRunning > 0 ? <span className="session-quick-dot running" data-testid="session-quick-dot" data-state="running" aria-hidden="true" />
        : null}
    </button>
    <button className="icon-btn" type="button" data-testid="new-session" disabled={newDisabled} title={t('status.newSession')} aria-label={t('status.newSession')} onClick={onNew}><Icon name="plus" /></button>
    {children}
  </div>;
}
