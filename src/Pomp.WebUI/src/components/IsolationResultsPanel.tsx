import { useEffect, useRef, useState } from 'react';
import { useT } from '../i18n';
import { onMessage, send, type IsolationResult, type UiToHost } from '../protocol';
import { newId } from '../format';
import { revealControls } from './RevealControls';
import type { WorkLayout } from './WorkPanel';
import { ViewSection } from './ViewSection';
import { Icon } from './Icon';
import { Actions, Badge, Cell, DataTable, IconButton, Pager, Row, usePaged, type BadgeTone } from './ui';
import { useWorkState } from '../work/store';
import { isolationNeedsAttention } from '../workAttention';
import { useRefreshOnShow } from '../useRefreshOnShow';
import { stateLabel } from '../stateLabels';
import '../styles/work-tab.css';

const REPLY_TIMEOUT_MS = 15000;
const COLUMNS = 'minmax(0, 1fr) auto auto auto';

/**
 * Isolated team and member results (docs/architecture.md §8.11). Nothing here writes files: Apply asks the host, which shows
 * its approval card and writes after approval. One request at a time; pushes refresh the list only.
 */
export function IsolationResultsPanel({ locale, inert, connected = true }: { locale: string; inert: boolean; connected?: boolean; layout?: WorkLayout }) {
  const items = useWorkState('isolation').filter(item => item.status !== 'applied'); const hidden = useWorkState('isolationHidden');
  const paged = usePaged(items);
  const t = useT();
  const [pending, setPending] = useState<string | null>(null);
  const [error, setError] = useState('');
  const [discarding, setDiscarding] = useState<string>();
  const [open, setOpen] = useState(new Set<string>());
  const confirm = useRef<HTMLButtonElement>(null);
  useEffect(() => { if (discarding) confirm.current?.focus(); }, [discarding]);
  useEffect(() => onMessage(message => {
    if (message.type === 'workspace/isolationState' && message.payload.requestId != null && message.payload.requestId === pending) setPending(null);
  }), [pending]);
  // The host shows a result as applying while its approval card waits for the user: that is an answer in progress, not a missing reply.
  const applying = items.some(item => item.status === 'applying');
  useEffect(() => {
    if (!pending || applying) return;
    const timer = window.setTimeout(() => { setPending(null); setError(t('setup.noReply')); }, REPLY_TIMEOUT_MS);
    return () => window.clearTimeout(timer);
  }, [pending, applying, t]);
  useEffect(() => { if (discarding && !items.some(item => item.id === discarding)) setDiscarding(undefined); }, [items, discarding]);
  const command = (action: UiToHost['workspace/isolation']['action'], item?: IsolationResult) => {
    if (!connected || inert || pending) return;
    const requestId = newId();
    if (send('workspace/isolation', { action, requestId, ...(item ? { id: item.id, root: item.root } : {}) })) { setPending(requestId); setError(''); }
    else setError(t('error.hostUnavailable'));
  };
  useRefreshOnShow(connected && !inert, () => command('refresh'));
  // Keeping the result returns the focus to its discard button, so the keyboard user stays where they were.
  const keepDiscard = (from: HTMLElement) => {
    const button = from.closest('[data-testid="isolation-item"]')?.querySelector<HTMLButtonElement>('[data-testid="isolation-discard"]');
    setDiscarding(undefined); button?.focus();
  };
  if (!items.length && !hidden) return null;
  const kind: Record<IsolationResult['files'][number]['kind'], [string, BadgeTone]> = { create: [t('work.kind.create'), 'ok'], delete: [t('work.kind.delete'), 'error'], modify: [t('work.kind.modify'), 'warn'] };
  const tone = (status: IsolationResult['status']): BadgeTone => status === 'pending' ? 'info' : status === 'blocked' || status === 'failed' ? 'error' : status === 'applying' ? 'warn' : 'neutral';
  const busy = !!pending || applying;
  const toggle = (id: string) => setOpen(before => { const next = new Set(before); if (next.has(id)) next.delete(id); else next.add(id); return next; });
  return <ViewSection sectionKey="work-isolation" className="ui-page-section" headingLevel="h2" title={t('work.isolation.title')} bodyClassName="ui-flush" inert={inert || undefined}
    status={items.reduce((count, item) => isolationNeedsAttention(item) ? count + 1 : count, 0)}>
    <DataTable columns={COLUMNS} label={t('work.isolation.title')} head={[t('work.isolation.source'), t('ui.col.status'), t('work.lines'), '']}>
      {paged.slice.map(item => {
        const shown = open.has(item.id) || item.status === 'blocked' || item.status === 'failed';
        const added = item.files.reduce((n, file) => n + file.added, 0); const removed = item.files.reduce((n, file) => n + file.removed, 0);
        return <div key={item.id} role="rowgroup" data-testid="isolation-item" data-status={item.status}>
          <Row>
            <Cell><button type="button" className="work-row-toggle" aria-expanded={shown} onClick={() => toggle(item.id)}>
              <Icon name={shown ? 'chevronDown' : 'chevron'} size={12} /><strong>{revealControls(item.agent || t('work.isolation.memberFallback'))}</strong>
            </button><span className="ui-sub">{t('work.isolation.fileCount', { count: item.files.length })}{item.createdAt ? ` · ${new Date(item.createdAt).toLocaleString(locale, { month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit' })}` : ''}</span></Cell>
            <Cell><Badge tone={tone(item.status)} title={item.status}>{stateLabel(item.status, locale)}</Badge></Cell>
            <Cell className="ui-mono"><span className="diff-add">+{added}</span> <span className="diff-del">−{removed}</span></Cell>
            <Actions>
              <IconButton icon="check" label={t('work.isolation.apply')} testId="isolation-apply" disabled={busy || item.status !== 'pending'} onClick={() => command('apply', item)} />
              <IconButton icon="external" label={t('work.isolation.openPatch')} testId="isolation-open" disabled={!!pending} onClick={() => command('openPatch', item)} />
              <IconButton icon="trash" tone="danger" label={t(item.status === 'pending' ? 'work.isolation.discard' : 'work.isolation.remove')} testId="isolation-discard"
                disabled={!!pending || item.status === 'applying'} onClick={() => { if (item.status === 'pending') setDiscarding(item.id); else command('discard', item); }} />
            </Actions>
          </Row>
          {item.message && <div className="ui-note" role={item.status === 'blocked' || item.status === 'failed' ? 'alert' : 'status'}>{revealControls(item.message)}</div>}
          {discarding === item.id && <div className="ui-card-foot" role="group" data-testid="isolation-discard-confirm" onKeyDown={event => {
            if (event.key === 'Escape' && !event.nativeEvent.isComposing) { event.preventDefault(); event.stopPropagation(); keepDiscard(event.currentTarget); }
          }}>
            <span className="ui-grow">{t('work.isolation.discardQuestion')}</span>
            <button type="button" className="btn" onClick={event => keepDiscard(event.currentTarget)}>{t('ui.cancel')}</button>
            <button type="button" ref={confirm} className="btn danger" data-testid="isolation-discard-yes" disabled={!!pending} onClick={() => { setDiscarding(undefined); command('discard', item); }}>{t('work.isolation.discardYes')}</button>
          </div>}
          {shown && <IsolationFiles files={item.files} kind={kind} />}
        </div>;
      })}
    </DataTable>
    <Pager paged={paged} testId="isolation-pager" />
    {hidden > 0 && <p className="ui-note ui-muted" role="status" data-testid="isolation-hidden">{t('work.isolation.hidden', { count: hidden })}</p>}
    {error && <p className="ui-note" role="alert" data-testid="isolation-error">{revealControls(error)}</p>}
  </ViewSection>;
}

/** The files of one result, 20 a page. */
function IsolationFiles({ files, kind }: { files: IsolationResult['files']; kind: Record<IsolationResult['files'][number]['kind'], [string, BadgeTone]> }) {
  const paged = usePaged(files, '', 10);
  return <div className="isolation-files">{paged.slice.map(file => <div key={file.path} className="isolation-file">
    <Icon name="file" size={13} className="ui-muted" /><span className="ui-mono isolation-path" title={file.path}>{revealControls(file.path)}</span>
    <Badge tone={kind[file.kind][1]}>{kind[file.kind][0]}</Badge>
    <span className="ui-mono"><span className="diff-add">+{file.added}</span> <span className="diff-del">−{file.removed}</span></span>
  </div>)}<Pager paged={paged} testId="isolation-files-pager" /></div>;
}
