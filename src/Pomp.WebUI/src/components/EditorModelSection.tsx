import { useCallback, useEffect, useId, useMemo, useRef, useState } from 'react';
import { useT, type MessageKey } from '../i18n';
import { MODEL_ROLES, type ModelInfo, type ModelRoleKey, type SetupModel, type SetupModelRole } from '../protocol';
import { ompModels, groupModelsWithServers, modelKey, parseModelKey, providerName, localizedProviderName, type SetupState } from '../setup';
import type { SetupCommands } from '../setupCommands';
import { ClampedText } from './ClampedText';
import { Icon } from './Icon';
import { PickerPopover, unavailableServerPickerItem } from './ModelPickers';
import { Note } from './Note';
import { plainControls, revealControls } from './RevealControls';
import { SectionRefresh, ViewSection } from './ViewSection';
import { Badge } from './ui';

interface EditorModelSectionProps {
  setup: SetupState;
  cmd: SetupCommands;
  sessionModel?: ModelInfo;
  connected: boolean;
  inert: boolean;
  /** First-run connection comes first; this optional card starts collapsed. */
  defaultCollapsed?: boolean;
}

type PickerTarget = ModelRoleKey | 'editor';

const AUTO_ITEM_ID = '__auto__';

const ROLE_LABELS: Readonly<Record<ModelRoleKey, MessageKey>> = {
  smol: 'setup.modelRoles.smol.label',
  slow: 'setup.modelRoles.slow.label',
  task: 'setup.modelRoles.task.label',
  plan: 'setup.modelRoles.plan.label',
  commit: 'setup.modelRoles.commit.label',
  vision: 'setup.modelRoles.vision.label',
};

/** Unified model selection list: omp model roles (live overlay) and POMP's helper model. Mounted only in visible Accounts. */
export function EditorModelSection({ setup, cmd, sessionModel, connected, inert, defaultCollapsed = false }: EditorModelSectionProps) {
  const t = useT();
  const id = useId();
  const rootRef = useRef<HTMLElement>(null);
  const buttonRefs = useRef<Partial<Record<PickerTarget, HTMLButtonElement | null>>>({});
  const { post, feedback, sent } = cmd;
  const [openTarget, setOpenTarget] = useState<PickerTarget | null>(null);
  const [firstRunExpanded, setFirstRunExpanded] = useState(false);
  const [query, setQuery] = useState('');
  const editor = setup.editorModel ?? { choice: 'auto' };
  const roleStates = setup.modelRoles ?? {};
  const choice = editor.choice;
  const selected = editor.model;
  const selectedKey = selected ? modelKey(selected) : '';
  const models = useMemo(() => ompModels(setup.models), [setup.models]);
  const label = useCallback((provider: string) => localizedProviderName(providerName(setup.providers, provider), t), [setup.providers, t]);
  const name = (model: SetupModel): string => model.name || models?.find((item) => modelKey(item) === modelKey(model))?.name || model.id;
  const chatModel = sessionModel ?? setup.currentModel;
  const chatKey = chatModel ? modelKey(chatModel) : '';
  const rolesKey = MODEL_ROLES.map((role) => {
    const state = roleStates[role];
    return state?.choice === 'model' && state.model ? `${role}:${modelKey(state.model)}` : `${role}:auto`;
  }).join('|');
  const setAnswer = feedback('setEditorModel');
  const setRoleAnswer = feedback('setModelRole');
  const resolveAnswer = feedback('resolveEditorModel');
  const modelsAnswer = feedback('accountModels');
  const lastWasRefresh = sent.accountModels?.tag === 'refreshModels';
  const lastRoleTag = sent.setModelRole?.tag as ModelRoleKey | undefined;
  const disabled = inert || setAnswer.pending || setRoleAnswer.pending;

  // One resolution per visible choice/role/chat-model or running bridge. Effective/resolving/error replies do not retrigger it.
  const resolved = useRef<string | undefined>(undefined);
  useEffect(() => {
    if (!connected) { resolved.current = undefined; return; }
    const key = JSON.stringify([choice, selectedKey, chatKey, rolesKey]);
    if (resolved.current === key) return;
    resolved.current = key;
    post('resolveEditorModel', (requestId) => ({ requestId, action: 'resolveEditorModel' }));
  }, [connected, choice, selectedKey, chatKey, rolesKey, post]);

  // The list is shared with the composer. Request it once on show/start if unknown, never retry unsolicited error states.
  const requestedModels = useRef(false);
  useEffect(() => {
    if (!connected) { requestedModels.current = false; return; }
    if (requestedModels.current) return;
    requestedModels.current = true;
    if (!models && !setup.modelsError && !modelsAnswer.pending && !modelsAnswer.error) post('accountModels', (requestId) => ({ requestId, action: 'listModels' }));
  }, [connected, models, setup.modelsError, modelsAnswer.pending, modelsAnswer.error, post]);

  useEffect(() => {
    if (!connected || disabled) setOpenTarget(null);
  }, [connected, disabled]);
  useEffect(() => {
    if (!openTarget) return;
    const outside = (event: PointerEvent): void => {
      if (event.target instanceof Node && !rootRef.current?.contains(event.target)) setOpenTarget(null);
    };
    document.addEventListener('pointerdown', outside, true);
    return () => document.removeEventListener('pointerdown', outside, true);
  }, [openTarget]);

  const requestModels = (action: 'listModels' | 'refreshModels'): void => {
    if (connected && !disabled && !modelsAnswer.pending) post('accountModels', (requestId) => ({ requestId, action }), action);
  };
  const refreshModels = { busy: modelsAnswer.pending, onClick: () => requestModels('refreshModels') };

  const togglePicker = (target: PickerTarget): void => {
    if (disabled || !connected) return;
    if (openTarget === target) { setOpenTarget(null); return; }
    setQuery('');
    setOpenTarget(target);
    if (!models || setup.modelsError || setup.localServers.length > 0) requestModels('listModels');
  };

  const resetToAuto = (target: PickerTarget): void => {
    if (disabled) return;
    setOpenTarget(null);
    if (target === 'editor') {
      if (choice !== 'auto') post('setEditorModel', (requestId) => ({ requestId, action: 'setEditorModel', choice: 'auto' }));
      return;
    }
    if (roleStates[target]?.choice === 'model') {
      post('setModelRole', (requestId) => ({ requestId, action: 'setModelRole', role: target, choice: 'auto' }), target);
    }
  };

  const filteredModels = useMemo(
    () => groupModelsWithServers(models ?? [], models ? setup.localServers : undefined, query, label, t),
    [models, setup.localServers, query, label, t],
  );

  const pickerItems = useMemo(() => {
    if (!openTarget) return [];
    const isEditor = openTarget === 'editor';
    const isAuto = isEditor ? choice === 'auto' : roleStates[openTarget]?.choice !== 'model';
    const pinnedKey = isEditor
      ? (choice === 'model' ? selectedKey : '')
      : (roleStates[openTarget]?.choice === 'model' && roleStates[openTarget]?.model ? modelKey(roleStates[openTarget]!.model!) : '');
    const autoItem = {
      id: AUTO_ITEM_ID,
      label: t('setup.modelRoles.auto'),
      current: isAuto,
      reset: true,
      testId: isEditor ? 'editor-model-auto' : 'model-role-auto',
    };
    const modelItems = filteredModels.flatMap((group) =>
      group.unavailable
        ? [unavailableServerPickerItem(group, t)]
        : group.models.map((model) => ({
            id: modelKey(model),
            label: model.name || model.id,
            title: `${model.provider}/${model.id}`,
            current: !isAuto && modelKey(model) === pinnedKey,
            groupKey: group.provider,
            group: group.label,
          })),
    );
    return [autoItem, ...modelItems];
  }, [openTarget, choice, selectedKey, roleStates, filteredModels, t]);

  const modelsError = setup.modelsError ?? modelsAnswer.error;
  const resolving = editor.resolving === true || resolveAnswer.pending;
  const editorError = editor.error ?? setAnswer.error ?? resolveAnswer.error;

  const pickerStatus = (testIdPrefix: string, listCount: number) => (
    <>
      {modelsAnswer.pending || (!models && !modelsError) ? <div className="picker-status" role="status" data-testid={`${testIdPrefix}-loading`}><span className="spinner" aria-hidden="true" />{t('picker.loading')}</div>
        : !modelsError && listCount === 0 ? <div className="picker-status" role="status">{t(models?.length ? 'picker.noMatch' : 'picker.empty')}</div> : null}
      {modelsError && !modelsAnswer.pending && <div className="picker-status error" role="alert" data-testid={`${testIdPrefix}-list-error`}>
        <span className="picker-status-text"><strong>{t('picker.loadFailed')}</strong><ClampedText text={modelsError} /></span>
        {!lastWasRefresh && <button type="button" className="btn subtle" data-testid={`${testIdPrefix}-retry`} disabled={disabled} onClick={() => requestModels('listModels')}>{t('picker.retry')}</button>}
      </div>}
    </>
  );

  const renderRow = (target: PickerTarget) => {
    const isEditor = target === 'editor';
    const roleState: SetupModelRole | undefined = isEditor ? undefined : (roleStates[target] ?? { choice: 'auto' });
    const pinned = isEditor ? choice !== 'auto' : roleState!.choice === 'model';
    const rowLabel = isEditor ? t('setup.editorModel.helperLabel') : t(ROLE_LABELS[target]);
    const nominal = isEditor
      ? (choice === 'chat' ? chatModel : choice === 'model' ? selected : undefined)
      : (pinned ? roleState!.model : undefined);
    const effective = isEditor ? editor.effective : roleState!.effective;
    const shown = effective ?? nominal;
    const shownProvider = shown ? label(shown.provider) : '';
    const busy = isEditor
      ? (resolving || setAnswer.pending)
      : (roleState!.resolving === true || resolveAnswer.pending || (setRoleAnswer.pending && lastRoleTag === target));
    const rowError = isEditor ? editorError : (roleState!.error ?? (lastRoleTag === target ? setRoleAnswer.error : undefined));
    const isOpen = openTarget === target;
    const buttonTestId = isEditor ? 'editor-model-model' : `model-role-${target}`;
    const popoverTestId = isEditor ? 'editor-model-popover' : 'model-role-popover';
    const statusPrefix = isEditor ? 'editor-model' : 'model-role';
    const effectiveTestId = isEditor ? (effective ? 'editor-model-effective' : undefined) : `model-role-${target}-effective`;
    const rowTitle = shown
      ? `${rowLabel} · ${pinned ? '' : `${t('setup.modelRoles.auto')} · `}${shownProvider} · ${name(shown)}`
      : rowLabel;

    return (
      <div key={target} className="model-role-item" data-testid={isEditor ? 'editor-model-item' : `model-role-item-${target}`}>
        <button
          type="button"
          ref={(el) => { buttonRefs.current[target] = el; }}
          className={pinned ? 'model-role-row pinned' : 'model-role-row'}
          data-testid={buttonTestId}
          disabled={disabled || !connected}
          aria-expanded={isOpen}
          aria-controls={isOpen ? `${id}-${target}-models` : undefined}
          title={plainControls(rowTitle)}
          onClick={() => togglePicker(target)}
        >
          <span className="model-role-name">
            <span>{revealControls(rowLabel)}</span>
            {!isEditor && <span className="model-role-key">@{target}</span>}
          </span>
          <span className="model-role-value">
            {!pinned && <span className="model-role-mode">{t('setup.modelRoles.auto')}</span>}
            {busy && !shown
              ? <span className="spinner" aria-hidden="true" />
              : shown && (
                <Badge tone="info" testId={effectiveTestId} title={plainControls(`${shownProvider} · ${name(shown)}`)}>
                  {revealControls(name(shown))}
                </Badge>
              )}
            <Icon name="chevronDown" size={11} />
          </span>
        </button>
        {isOpen && (
          <PickerPopover
            placement="inline"
            anchorRef={rootRef}
            id={`${id}-${target}-models`}
            testId={popoverTestId}
            label={rowLabel}
            items={pickerItems}
            search={{ value: query, onChange: setQuery, placeholder: t('picker.searchPlaceholder'), label: t('picker.search') }}
            refreshModels={refreshModels}
            status={pickerStatus(statusPrefix, pickerItems.length - 1)}
            onChoose={(item) => {
              if (disabled || !connected) return;
              if (item.id === AUTO_ITEM_ID) {
                resetToAuto(target);
                buttonRefs.current[target]?.focus();
                return;
              }
              const model = parseModelKey(item.id);
              if (model) {
                if (isEditor) {
                  if (choice !== 'model' || item.id !== selectedKey) {
                    post('setEditorModel', (requestId) => ({ requestId, action: 'setEditorModel', choice: 'model', provider: model.provider, modelId: model.id }));
                  }
                } else {
                  const currentKey = pinned && roleState!.model ? modelKey(roleState!.model) : '';
                  if (!pinned || item.id !== currentKey) {
                    post('setModelRole', (requestId) => ({ requestId, action: 'setModelRole', role: target, choice: 'model', provider: model.provider, modelId: model.id }), target);
                  }
                }
              }
              setOpenTarget(null);
              buttonRefs.current[target]?.focus();
            }}
          />
        )}
        {rowError && (
          <div className="model-role-error" data-testid={isEditor ? 'editor-model-error' : `model-role-${target}-error`}>
            {revealControls(rowError)}
          </div>
        )}
      </div>
    );
  };

  return (
    <ViewSection sectionKey="setup-editor-model" expanded={defaultCollapsed ? firstRunExpanded : undefined}
      onExpandedChange={(expanded) => { if (defaultCollapsed) setFirstRunExpanded(expanded); if (!expanded) setOpenTarget(null); }}
      title={t('setup.editorModel.title')} headingId={`${id}-title`} className="setup-section editor-model" panelRef={rootRef} aria-labelledby={`${id}-title`} data-testid="setup-editor-model"
      actions={!openTarget ? <SectionRefresh testId="editor-model-refresh" label={t('setup.key.refresh')} disabled={disabled || !connected} {...refreshModels} /> : undefined}
      onKeyDown={(event) => {
        if (event.key !== 'Escape' || !openTarget || event.nativeEvent.isComposing || event.keyCode === 229) return;
        event.preventDefault(); event.stopPropagation();
        const current = openTarget;
        setOpenTarget(null);
        buttonRefs.current[current]?.focus();
      }}
      onBlur={(event) => { if (openTarget && event.relatedTarget instanceof Node && !rootRef.current?.contains(event.relatedTarget)) setOpenTarget(null); }}>
      {!openTarget && lastWasRefresh && !modelsAnswer.pending && modelsError && <Note tone="error" text={t('picker.loadFailed')} detail={modelsError} />}
      <div className="model-role-list" role="group" aria-labelledby={`${id}-title`} data-testid="model-roles-group">
        {MODEL_ROLES.map((role) => renderRow(role))}
        {renderRow('editor')}
      </div>
      {resolving && <span className="sr-only" role="status" data-testid="editor-model-resolving">{t('setup.editorModel.resolving')}</span>}
    </ViewSection>
  );
}
