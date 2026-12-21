import { useMemo, useState } from 'react';
import { referenceBasename } from '../inlineFileReferences';
import type { DraftRequestFile, WorkRange } from '../protocol';
import { copyText } from '../format';
import { useT, type MessageKey, type Translate } from '../i18n';
import { markMenuHandled, useContextMenu } from './ContextMenu';
import { Icon, type IconName } from './Icon';
import { plainControls, revealControls } from './RevealControls';
import { DataTable, matches, Pager, SearchBox, Toolbar, usePaged } from './ui';

type PathEntry = { path: string; fullPath?: string; kind?: string; projectPath?: string; range?: WorkRange; strict?: boolean };

function scopeKind(file: PathEntry) {
  return file.kind === 'solution' && /[\\/]$/u.test(file.fullPath ?? file.path) ? 'workspace' : file.kind;
}

function kindKey(kind?: string, plural = false): MessageKey {
  switch (kind) {
    case 'workspace': return 'composer.workspace';
    case 'solution': return plural ? 'composer.solutions' : 'composer.solution';
    case 'project': return plural ? 'composer.projects' : 'composer.project';
    case 'folder': return plural ? 'composer.folders' : 'composer.folder';
    case 'symbol': return plural ? 'composer.symbols' : 'composer.symbol';
    case 'range': return plural ? 'composer.ranges' : 'composer.range';
    default: return plural ? 'composer.wholeFiles' : 'composer.wholeFile';
  }
}

function kindIcon(kind?: string): IconName {
  switch (kind) {
    case 'workspace':
    case 'solution': return 'layers';
    case 'project': return 'box';
    case 'folder': return 'folder';
    case 'symbol': return 'code';
    case 'range': return 'context';
    default: return 'file';
  }
}

function scopeKey(files: readonly PathEntry[]): MessageKey {
  const kind = files.length ? scopeKind(files[0]!) : undefined;
  return files.some(file => scopeKind(file) !== kind) ? 'composer.requestScope' : kindKey(kind, files.length > 1);
}

function rangeLines(range: WorkRange) {
  const start = range.startLine + 1;
  const end = range.endLine + (range.endColumn ? 1 : 0);
  return { start, end, compact: start === end ? `${start}` : `${start}–${end}` };
}

function workspaceName(path: string) {
  const trimmed = path.replace(/[\\/]+$/u, '');
  return referenceBasename(trimmed) || path;
}

/** The last line belongs to the target only if the half-open span includes a character on it. */
function describe(file: PathEntry, scope: MessageKey, t: Translate) {
  const kind = scopeKind(file);
  const kindLabel = t(kindKey(kind));
  const icon = kindIcon(kind);
  const { range, projectPath } = file;
  const prefix = `${kindLabel} · `;
  const path = file.fullPath ?? file.path;
  let detail = file.strict ? `${prefix}[${t('basket.scope.strict')}] ` : prefix, location = path;
  let primary: string;
  let secondary: string | undefined;
  if (range) {
    const { start, end, compact } = rangeLines(range);
    const lines = start === end ? t('msg.editorLine', { line: start }) : t('msg.editorSelection', { start, end });
    const fileName = referenceBasename(file.path);
    detail += `${range.label} · ${lines} · `;
    location += `:${start}:${range.startColumn + 1}–${end}${range.endColumn ? `:${range.endColumn}` : ''}`;
    if (kind === 'symbol') {
      primary = range.label;
      secondary = `${fileName}:${compact}`;
    } else {
      primary = `${fileName}:${compact}`;
    }
  } else if (kind === 'workspace') {
    primary = workspaceName(file.path);
  } else if (kind === 'solution' || kind === 'project') {
    primary = referenceBasename(file.path);
  } else {
    primary = file.path;
  }
  detail += location + (projectPath ? ` · ${projectPath}` : '');
  const summary = scope === 'composer.requestScope' ? detail : detail.slice(prefix.length);
  return { icon, kindLabel, primary, secondary, detail: plainControls(detail), summary: plainControls(summary) };
}

export function describeRequestFiles(files: readonly DraftRequestFile[], t: Translate) {
  const scope = scopeKey(files);
  const labels = files.map(file => describe(file, scope, t));
  // Disambiguate only exact display collisions. Full paths and owning projects stay in tooltips.
  const groups = new Map<string, number[]>();
  labels.forEach(({ icon, primary, secondary }, index) => {
    const key = `${icon}\0${primary}\0${secondary ?? ''}`;
    const group = groups.get(key);
    if (group) group.push(index);
    else groups.set(key, [index]);
  });
  for (const group of groups.values()) {
    if (group.length === 1) continue;
    const first = files[group[0]!]!;
    const linked = group.some(index => files[index]!.projectPath !== first.projectPath);
    const locations = group.map(index => {
      const file = files[index]!;
      return (linked ? file.projectPath ?? file.fullPath : file.fullPath).replaceAll('\\', '/');
    });
    const different = locations.some(path => path !== locations[0]);
    let offset = 0;
    if (different) {
      const path = locations[0]!;
      while (offset < path.length && locations.every(other => other[offset] === path[offset])) offset++;
      offset = path.lastIndexOf('/', offset - 1) + 1;
    }
    group.forEach((index, i) => {
      const { range, path } = files[index]!;
      const where = different ? locations[i]!.slice(offset) : referenceBasename(locations[i]!);
      if (range) {
        const fileName = referenceBasename(path);
        const end = range.endColumn ? `${range.endLine + 1}:${range.endColumn}` : `${range.endLine}`;
        const cols = `${range.startLine + 1}:${range.startColumn + 1}–${end}`;
        if (scopeKind(files[index]!) === 'symbol') {
          labels[index]!.secondary = different ? `${where} · ${fileName}:${cols}` : `${fileName}:${cols}`;
        } else {
          labels[index]!.primary = `${fileName}:${cols}`;
          if (different) labels[index]!.secondary = where;
        }
      } else {
        labels[index]!.secondary = where;
      }
    });
  }
  return { scope, labels };
}

/** A sent or queued message's attachments or request scope: a count and a searchable, paged list of paths. */
export function AttachmentSummary({ files, testId, requestScope = false }: { files: readonly PathEntry[]; testId?: string; requestScope?: boolean }) {
  const t = useT();
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState('');
  const shown = useMemo(() => query ? files.filter(file => matches(query, file.path, file.fullPath, file.projectPath, file.range?.label)) : files, [files, query]);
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
        {paged.slice.map((file, index) => {
          const detail = scope ? describe(file, scope, t).detail : undefined;
          return <div className="ui-tr" role="row" key={`${file.fullPath ?? file.path}:${index}`}>
            <span role="cell" className={scope ? 'ui-cell ui-cell-wrap' : 'ui-cell'} title={detail ?? file.fullPath ?? file.path}
              aria-description={detail} tabIndex={-1} data-attachment-menu onContextMenu={event => {
                menuProps(() => [{ id: 'copy-path', label: t('menu.copyPath'), testId: 'context-menu-copy-path', onSelect: () => { void copyText(file.fullPath ?? file.path); } }]).onContextMenu?.(event);
                if (event.defaultPrevented) markMenuHandled(event.nativeEvent);
              }}>{detail ?? revealControls(file.path)}</span>
          </div>;
        })}
      </DataTable>
      <Pager paged={paged} testId={testId && `${testId}-pager`} />
    </div>}
    {renderMenu()}
  </div>;
}
