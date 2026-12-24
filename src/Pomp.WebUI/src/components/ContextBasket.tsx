import { memo, useEffect, useMemo, useRef, useState, type Dispatch, type DragEvent } from 'react';
import { requestFileIdentity } from '../composerState';
import { copyText, newId } from '../format';
import { isFileDrag } from '../hooks';
import type { DraftRequestFile, KnowledgeItem, WorkspaceFile, ModelInfo, RequestFile } from '../protocol';
import type { Action } from '../state';
import { describeRequestFiles } from './AttachmentSummary';
import { DraftTokenCounter } from './DraftTokenCounter';
import { markMenuHandled, useContextMenu, type ContextMenuItem } from './ContextMenu';
import { revealControls } from './RevealControls';
import { useRefreshOnShow } from '../useRefreshOnShow';
import { ViewSection } from './ViewSection';
import { KnowledgeChecklist } from './KnowledgeChecklist';
import { usableKnowledge } from '../knowledge';
import { useKnowledge } from '../knowledgeState';
import { useT } from '../i18n';
import { Actions, DataTable, IconButton, Pager, usePaged } from './ui';
import { Icon } from './Icon';

const RequestScope = memo(function RequestScope({ draftRequestFiles, dispatch, disabled }: {
  draftRequestFiles: DraftRequestFile[]; dispatch: Dispatch<Action>; disabled: boolean;
}) {
  const t = useT();
  const title = t('composer.requestScope');
  const { labels } = describeRequestFiles(draftRequestFiles, t);
  return <ViewSection sectionKey="context-scope" title={title} status={draftRequestFiles.length} bodyClassName="ui-flush" data-testid="request-files"
    actions={draftRequestFiles.length > 1 ? <IconButton icon="x" label={t('composer.clearFiles')} testId="request-files-clear" disabled={disabled}
      onClick={() => dispatch({ type: 'requestFilesSet', files: [] })} /> : null}>
    <DataTable columns="auto minmax(0, 1fr) auto" label={title} empty={!draftRequestFiles.length} emptyRows={1}>
      {draftRequestFiles.map((file, index) => {
        const { icon, kindLabel, primary, secondary, detail } = labels[index]!;
        const modeTip = t(file.strict ? 'basket.scope.strictTip' : 'basket.scope.defaultTip');
        return <div className="ui-tr" role="row" key={requestFileIdentity(file)} data-testid="request-file" title={detail} aria-description={detail}>
          <span role="cell" className="ui-cell ui-muted context-scope-kind" title={kindLabel} aria-label={kindLabel}><Icon name={icon} size={13} /></span>
          <span role="cell" className="ui-cell context-scope-item">
            <span className="context-scope-primary">{revealControls(primary)}</span>
            {secondary && <span className="context-scope-secondary ui-muted">{revealControls(secondary)}</span>}
          </span>
          <Actions>
            <button type="button" className={file.strict ? 'scope-mode-toggle strict' : 'scope-mode-toggle'} data-testid="request-file-strict"
              aria-pressed={!!file.strict} aria-label={modeTip} title={modeTip} disabled={disabled}
              onClick={() => dispatch({
                type: 'requestFilesSet',
                files: draftRequestFiles.map(other => other === file ? { ...other, strict: other.strict ? undefined : true } : other),
              })}>{t(file.strict ? 'basket.scope.strict' : 'basket.scope.default')}</button>
            <IconButton icon="x" label={t('composer.removeFile', { name: detail })} testId="request-file-remove" disabled={disabled}
              onClick={() => dispatch({ type: 'requestFilesSet', files: draftRequestFiles.filter(other => other !== file) })} />
          </Actions>
        </div>;
      })}
    </DataTable>
  </ViewSection>;
});

/** Work targets and attachments go with the next message; the choice of knowledge and rules stays with the conversation. */
export function ContextBasket({ files, draftRequestFiles, requestFiles, readOnly, dispatch, locale, workspaceKey, sessionId, model, connected, disabled, visible = false }: {
  visible?: boolean; files: WorkspaceFile[]; draftRequestFiles?: DraftRequestFile[]; requestFiles?: RequestFile[]; readOnly?: boolean;
  dispatch: Dispatch<Action>; locale: string; workspaceKey?: string; sessionId?: string; model?: ModelInfo; connected: boolean; disabled: boolean;
}) {
  const t = useT();
  const ko = locale.toLowerCase().startsWith('ko');
  // The attached files, paged (a basket can hold thousands).
  const pagedFiles = usePaged(files, workspaceKey ?? '', 10);
  const drag = useRef<{ nonce: string; path: string; signature: string; workspace?: string } | null>(null);
  const signature = useMemo(() => JSON.stringify(files.map(file => file.fullPath)), [files]);
  const dragType = 'application/x-pomp-context-order';
  // These rows take only their own reordering; files dragged in from outside go on to the page (useFileDrops).
  const drop = (event: DragEvent, beforePath?: string) => {
    if (isFileDrag(event.dataTransfer.types)) return;
    event.preventDefault(); event.stopPropagation();
    const source = drag.current; drag.current = null;
    if (disabled || !source || source.workspace !== workspaceKey || source.signature !== signature ||
        event.dataTransfer.getData(dragType) !== source.nonce) return;
    dispatch({ type: 'attachmentReorder', fullPath: source.path, beforePath });
  };
  useEffect(() => { drag.current = null; }, [workspaceKey, signature, disabled]);
  // The knowledge the person ticks goes with every message of this conversation until it is unticked.
  const knowledge = useKnowledge();
  const usable = usableKnowledge(knowledge.items);
  const picked = useMemo(() => new Set(knowledge.selected), [knowledge.selected]);
  const selectionVersion = useMemo(() => visible
    ? JSON.stringify([knowledge.selected, knowledge.items.filter(item => picked.has(item.id)).map(item => [item.id, item.revision]), knowledge.rules]) : '',
  [visible, knowledge.selected, knowledge.items, knowledge.rules, picked]);
  // Each refusal belongs to the conversation it was given in: a switch also ends the requests of the one left.
  const scope = `${workspaceKey ?? ''}\n${sessionId ?? ''}`;
  const [failure, setFailure] = useState<{ scope: string; part: 'knowledge' | 'rules'; text: string }>();
  const errorOf = (part: 'knowledge' | 'rules') => failure?.scope === scope && failure.part === part ? failure.text : '';
  const knowledgeError = errorOf('knowledge'), ruleError = errorOf('rules');
  useRefreshOnShow(visible && connected, knowledge.refresh);
  // The boxes stay enabled while a command waits, so the keyboard focus stays on them. A tick changes only its own item: one refused before it is not sent again.
  const toggleKnowledge = async (item: KnowledgeItem, checked: boolean) => {
    setFailure(undefined);
    const reply = await knowledge.command(selected => {
      const ids = selected.filter(id => id !== item.id);
      return { action: 'select', ids: checked ? [...ids, item.id] : ids };
    });
    if (!reply.ok) setFailure({ scope, part: 'knowledge', text: reply.error || t('tools.failed') });
  };
  const toggleRule = async (id: string, on: boolean) => {
    setFailure(undefined);
    const reply = await knowledge.command({ action: 'selectRule', id, on });
    if (!reply.ok) setFailure({ scope, part: 'rules', text: reply.error || t('tools.failed') });
  };
  const { menuProps, renderMenu: renderBasketMenu } = useContextMenu();
  const chipMenu = (file: WorkspaceFile): ContextMenuItem[] => {
    const items: ContextMenuItem[] = [{ id: 'copy-path', label: t('menu.copyPath'), testId: 'context-menu-copy-path', onSelect: () => { void copyText(file.fullPath); } }];
    // A page of the list cannot be dragged onto another page: the top and bottom moves cross pages.
    if (!disabled) items.push(
      { id: 'move-top', label: t('menu.moveTop'), testId: 'context-menu-move-top', onSelect: () => { if (files[0] && files[0] !== file) dispatch({ type: 'attachmentReorder', fullPath: file.fullPath, beforePath: files[0].fullPath }); } },
      { id: 'move-bottom', label: t('menu.moveBottom'), testId: 'context-menu-move-bottom', onSelect: () => { dispatch({ type: 'attachmentReorder', fullPath: file.fullPath }); } },
      { id: 'remove', label: t('menu.removeAttachment'), testId: 'context-menu-remove-attachment', onSelect: () => { dispatch({ type: 'attachmentRemove', fullPath: file.fullPath }); } });
    return items;
  };
  const chipHandlers = (file: WorkspaceFile) => ({
    onContextMenu: (event: React.MouseEvent): void => {
      menuProps(() => chipMenu(file)).onContextMenu?.(event);
      if (event.defaultPrevented) markMenuHandled(event.nativeEvent);
    },
    onKeyDown: (event: React.KeyboardEvent): void => {
      menuProps(() => chipMenu(file)).onKeyDown?.(event);
    },
  });
  return <section className="context-basket">
    <header className="context-basket-summary">
      <h3>{ko ? '컨텍스트 바구니' : 'Context basket'}</h3>
      {visible && <DraftTokenCounter files={files} requestFiles={requestFiles} readOnly={readOnly} selectionVersion={selectionVersion} root={workspaceKey} sessionId={sessionId} model={model} connected={connected} locale={locale} />}
    </header>
    {visible && <RequestScope draftRequestFiles={draftRequestFiles ?? []} dispatch={dispatch} disabled={disabled} />}
    <ViewSection sectionKey="context-files" title={t('composer.attachments')} status={files.length} bodyClassName="ui-flush">
      <div onDragOver={event => {
        if (isFileDrag(event.dataTransfer.types)) return;
        event.preventDefault(); event.dataTransfer.dropEffect = !disabled && drag.current ? 'move' : 'none';
      }} onDrop={event => drop(event)}>
        <DataTable columns="auto auto minmax(0, 1fr) auto" label={t('composer.attachments')} testId="basket-files" empty={!files.length} emptyRows={1}>
          {pagedFiles.slice.map(file => <div className="ui-tr" role="row" key={file.fullPath} data-testid="basket-file" onDrop={event => drop(event, file.fullPath)}>
            <span role="cell" className="ui-cell ui-muted context-file-order">{files.indexOf(file) + 1}</span>
            <span role="cell" className="ui-cell"><button type="button" className="icon-btn context-file-handle" draggable={!disabled} disabled={disabled} title={t('basket.reorder', { name: file.path })} aria-label={t('basket.reorder', { name: file.path })}
              onDragStart={event => {
                if (disabled) { event.preventDefault(); return; }
                const nonce = newId(); drag.current = { nonce, path: file.fullPath, signature, workspace: workspaceKey };
                event.dataTransfer.effectAllowed = 'move'; event.dataTransfer.setData(dragType, nonce);
              }} onDragEnd={() => { drag.current = null; }}><Icon name="grip" size={14} /></button></span>
            <span role="cell" className="ui-cell context-file-path"><span tabIndex={-1} data-attachment-menu title={file.fullPath} {...chipHandlers(file)}>{revealControls(file.path)}</span></span>
            <Actions><IconButton icon="x" label={t('menu.removeAttachment')} testId="basket-file-remove" disabled={disabled} onClick={() => dispatch({ type: 'attachmentRemove', fullPath: file.fullPath })} /></Actions>
          </div>)}
        </DataTable>
      </div>
      <Pager paged={pagedFiles} testId="basket-file-pager" />
    </ViewSection>
    <ViewSection sectionKey="context-knowledge" title={t('tools.knowledge')} status={usable.filter(item => picked.has(item.id)).length} bodyClassName={usable.length ? '' : 'ui-flush'} data-testid="basket-knowledge-section">
      {usable.length ? <KnowledgeChecklist items={usable} checked={item => picked.has(item.id)} onToggle={(item, checked) => { void toggleKnowledge(item, checked); }}
        disabled={disabled || !connected} testId="basket-knowledge" /> : <DataTable columns="1fr" label={t('tools.knowledge')} empty emptyRows={1} />}
      {knowledgeError && <p className="ui-note" role="alert" data-testid="basket-knowledge-error">{revealControls(knowledgeError)}</p>}
    </ViewSection>
    <ViewSection sectionKey="context-rules" title={t('tools.rules')} status={knowledge.rules.filter(rule => rule.selected).length} bodyClassName={knowledge.rules.length ? '' : 'ui-flush'} data-testid="basket-rules-section">
      {knowledge.rules.length ? <ul className="knowledge-checklist" data-testid="basket-rules">{knowledge.rules.map(rule => <li key={rule.id}>
        <label><input type="checkbox" data-testid={`basket-rule-${rule.id}`} checked={rule.selected} disabled={disabled || !connected || !sessionId}
          onChange={event => { void toggleRule(rule.id, event.target.checked); }} /><span>{revealControls(rule.name)}</span></label>
      </li>)}</ul> : <DataTable columns="1fr" label={t('tools.rules')} empty emptyRows={1} />}
      {ruleError && <p className="ui-note" role="alert" data-testid="basket-rules-error">{revealControls(ruleError)}</p>}
    </ViewSection>
    {renderBasketMenu()}
  </section>;
}
