import { memo, useMemo, useState, type Dispatch } from 'react';
import { requestFileIdentity } from '../composerState';
import type { DraftRequestFile } from '../protocol';
import type { Action } from '../state';
import { copyText } from '../format';
import { useT, type MessageKey } from '../i18n';
import { markMenuHandled, useContextMenu } from './ContextMenu';
import { Icon } from './Icon';
import { plainControls, revealControls } from './RevealControls';
import { DataTable, matches, Pager, SearchBox, Toolbar, usePaged } from './ui';

type PathEntry = { path: string; fullPath?: string; kind?: string };

function kindKey(kind?: string, plural = false): MessageKey {
  switch (kind) {
    case 'solution': return plural ? 'composer.solutions' : 'composer.solution';
    case 'project': return plural ? 'composer.projects' : 'composer.project';
    case 'folder': return plural ? 'composer.folders' : 'composer.folder';
    default: return plural ? 'composer.wholeFiles' : 'composer.wholeFile';
  }
}

function scopeKey(files: readonly PathEntry[]): MessageKey {
  const kind = files[0]?.kind;
  return files.some(file => file.kind !== kind) ? 'composer.requestScope' : kindKey(kind, files.length > 1);
}

export const RequestScope = memo(function RequestScope({ files, dispatch }: { files: DraftRequestFile[]; dispatch: Dispatch<Action> }) {
  const t = useT();
  const scope = scopeKey(files);
  return <div className="request-files" data-testid="request-files" role="group" aria-label={t(scope)}>
    <strong>{t(scope)}</strong>
    {files.length > 1 && <button type="button" className="icon-btn" data-testid="request-files-clear" aria-label={t('composer.clearFiles')} onClick={() => dispatch({ type: 'requestFilesSet', files: [] })}><Icon name="x" size={12} /></button>}
    <div className="request-file-list">
      {files.map(file => {
        const name = scope === 'composer.requestScope' ? `${t(kindKey(file.kind))} · ${file.path}` : file.path;
        return <span className="request-file" key={requestFileIdentity(file)} aria-description={plainControls(file.fullPath)} data-testid="request-file">
          <span>{revealControls(name)}</span>
          <button type="button" className="icon-btn" data-testid="request-file-remove" aria-label={t('composer.removeFile', { name: plainControls(name) })} onClick={() => dispatch({ type: 'requestFilesSet', files: files.filter(other => other !== file) })}><Icon name="x" size={10} /></button>
        </span>;
      })}
    </div>
  </div>;
});

/** A sent or queued message's attachments or request scope: a count and a searchable, paged list of paths. */
export function AttachmentSummary({ files, testId, requestScope = false }: { files: readonly PathEntry[]; testId?: string; requestScope?: boolean }) {
  const t = useT();
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState('');
  const shown = useMemo(() => files.filter(file => matches(query, file.path, file.fullPath)), [files, query]);
  const paged = usePaged(shown, query, 10);
  const { menuProps, renderMenu } = useContextMenu();
  const scope = useMemo(() => requestScope ? scopeKey(files) : undefined, [requestScope, files]);
  const label = scope ? `${t(scope)} · ${files.length}` : t('composer.attachedCount', { count: files.length });
  return <div className="attachment-summary" data-testid={testId}>
    <button type="button" className="context-count filled" aria-expanded={open} aria-label={label} title={scope ? undefined : label} data-testid={testId && `${testId}-toggle`}
      onClick={() => setOpen(!open)}><Icon name={scope ? 'context' : 'paperclip'} size={12} />{scope && <span>{t(scope)}</span>}<span className="context-count-value">{files.length}</span></button>
    {open && <div className="attachment-summary-list">
      {files.length > 10 && <Toolbar><SearchBox value={query} onChange={setQuery} testId={testId && `${testId}-search`} /></Toolbar>}
      <DataTable columns="minmax(0, 1fr)" head={[t(scope ?? 'basket.files.column')]} label={t(scope ?? 'composer.attachments')} empty={!shown.length} emptyRows={1}>
        {paged.slice.map((file, index) => <div className="ui-tr" role="row" key={`${file.fullPath ?? file.path}:${index}`}>
          <span role="cell" className={scope ? 'ui-cell ui-cell-wrap' : 'ui-cell'} title={scope ? undefined : file.fullPath ?? file.path}
            aria-description={scope ? plainControls(file.fullPath ?? file.path) : undefined} tabIndex={-1} data-attachment-menu onContextMenu={event => {
            menuProps(() => [{ id: 'copy-path', label: t('menu.copyPath'), testId: 'context-menu-copy-path', onSelect: () => { void copyText(file.fullPath ?? file.path); } }]).onContextMenu?.(event);
            if (event.defaultPrevented) markMenuHandled(event.nativeEvent);
          }}>{scope === 'composer.requestScope' && `${t(kindKey(file.kind))} · `}{revealControls(file.path)}</span>
        </div>)}
      </DataTable>
      <Pager paged={paged} testId={testId && `${testId}-pager`} />
    </div>}
    {renderMenu()}
  </div>;
}
