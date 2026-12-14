import { useCallback, useEffect, useId, useMemo, useRef, useState } from 'react';
import { useT, type MessageKey } from '../i18n';
import { MODEL_ROLES, type ModelInfo, type ModelRoleKey, type SetupModel } from '../protocol';
import { filterModels, groupModels, localizedProviderName, modelKey, providerName, type SetupState } from '../setup';
import type { SetupCommands } from '../setupCommands';
import { Icon } from './Icon';
import { PickerPopover } from './ModelPickers';
import { plainControls, revealControls } from './RevealControls';
import { Badge } from './ui';

const ROLE_LABELS: Readonly<Record<ModelRoleKey, MessageKey>> = {
  smol: 'setup.modelRoles.smol.label',
  slow: 'setup.modelRoles.slow.label',
  task: 'setup.modelRoles.task.label',
  plan: 'setup.modelRoles.plan.label',
  commit: 'setup.modelRoles.commit.label',
  vision: 'setup.modelRoles.vision.label',
};

const CUSTOM_ALIAS_LABELS: Readonly<Record<string, MessageKey>> = {
  '@default': 'agents.modelChat',
};

const ROLE_PREFIX = 'role:';

function isModelRoleKey(name: string): name is ModelRoleKey {
  return (MODEL_ROLES as readonly string[]).includes(name);
}

function parseRoleAlias(value: string): ModelRoleKey | undefined {
  if (!value.startsWith('@')) return undefined;
  const key = value.slice(1).toLowerCase();
  return isModelRoleKey(key) ? key : undefined;
}

function modelDisplayName(model: { provider: string; id: string; name?: string }, catalog?: SetupModel[]): string {
  return model.name || catalog?.find((item) => modelKey(item) === modelKey(model))?.name || model.id;
}

/**
 * Unified agent model selector matching Accounts > Model selection:
 * lists the configured model roles (same-as-chat + @smol/@slow/@task/@plan/@commit/@vision with their live resolved models)
 * together with the searchable, provider-grouped model catalog in one picker.
 */
export function RoleModelPicker({ setup, cmd, sessionModel, value, initialModel, labelledBy, onChange, disabled }: {
  setup: SetupState | null;
  cmd: SetupCommands;
  sessionModel?: ModelInfo;
  value: string;
  initialModel?: string;
  labelledBy?: string;
  onChange: (value: string) => void;
  disabled: boolean;
}) {
  const t = useT();
  const id = useId();
  const root = useRef<HTMLDivElement>(null);
  const button = useRef<HTMLButtonElement>(null);
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState('');
  const { post, feedback } = cmd;
  const modelsAnswer = feedback('models');
  const models = setup?.models;
  const roleStates = setup?.modelRoles ?? {};
  const chatModel = sessionModel ?? setup?.currentModel;
  const providerLabel = useCallback(
    (provider: string) => localizedProviderName(providerName(setup?.providers ?? [], provider), t),
    [setup?.providers, t],
  );

  const requestModels = (action: 'listModels' | 'refreshModels'): void => {
    if (!disabled && !modelsAnswer.pending) post('models', (requestId) => ({ requestId, action }), action);
  };

  const requestedModels = useRef(false);
  useEffect(() => {
    if (disabled || requestedModels.current) return;
    requestedModels.current = true;
    if (!models && !setup?.modelsError && !modelsAnswer.pending && !modelsAnswer.error) requestModels('listModels');
  }, [disabled, models, setup?.modelsError, modelsAnswer.pending, modelsAnswer.error]);

  // Populate live effective models for Accounts > Model selection roles even if Accounts has not been opened yet.
  const resolvedRoles = useRef(false);
  useEffect(() => {
    if (disabled || resolvedRoles.current) return;
    const hasResolved = MODEL_ROLES.some((role) => roleStates[role]?.effective || roleStates[role]?.resolving);
    if (!hasResolved) {
      resolvedRoles.current = true;
      post('resolveEditorModel', (requestId) => ({ requestId, action: 'resolveEditorModel' }));
    } else {
      resolvedRoles.current = true;
    }
  }, [disabled, roleStates, post]);

  useEffect(() => {
    if (disabled) setOpen(false);
  }, [disabled]);

  useEffect(() => {
    if (!open) return;
    const outside = (event: PointerEvent) => {
      if (event.target instanceof Node && !root.current?.contains(event.target)) setOpen(false);
    };
    document.addEventListener('pointerdown', outside, true);
    return () => document.removeEventListener('pointerdown', outside, true);
  }, [open]);

  const normalizedValue = value.trim();
  const selectedRole = parseRoleAlias(normalizedValue);
  const customAliasCandidate = [initialModel?.trim(), normalizedValue].find(
    (candidate): candidate is string => !!candidate && candidate.startsWith('@') && !parseRoleAlias(candidate),
  );
  const chatName = chatModel ? modelDisplayName(chatModel, models) : undefined;

  const roleSummary = useCallback((role: ModelRoleKey) => {
    const state = roleStates[role];
    const pinned = state?.choice === 'model';
    const shown = state?.effective ?? (pinned ? state.model : undefined);
    const shownName = shown ? modelDisplayName(shown, models) : undefined;
    const shownProvider = shown ? providerLabel(shown.provider) : undefined;
    return { pinned, shown, shownName, shownProvider };
  }, [roleStates, models, providerLabel]);

  const items = useMemo(() => {
    const tokens = query.trim().toLowerCase().split(/\s+/).filter(Boolean);
    const matchesQuery = (...fields: (string | undefined)[]): boolean => {
      if (!tokens.length) return true;
      const haystack = fields.filter(Boolean).join(' ').toLowerCase();
      return tokens.every((token) => haystack.includes(token));
    };

    const roleGroup = t('setup.editorModel.title');
    const roleItems: {
      id: string;
      label: string;
      title: string;
      hint?: string;
      current: boolean;
      groupKey: string;
      group: string;
      testId: string;
    }[] = [];

    const sameLabel = t('agents.modelSameAsChat');
    if (matchesQuery(sameLabel, chatName, chatModel?.provider, chatModel?.id)) {
      roleItems.push({
        id: ROLE_PREFIX,
        label: sameLabel,
        title: chatName ? `${sameLabel} · ${chatName}` : sameLabel,
        hint: chatName,
        current: normalizedValue === '',
        groupKey: '__roles__',
        group: roleGroup,
        testId: 'role-model-same',
      });
    }

    for (const role of MODEL_ROLES) {
      const label = t(ROLE_LABELS[role]);
      const alias = `@${role}`;
      const { shown, shownName, shownProvider } = roleSummary(role);
      if (!matchesQuery(label, alias, shownName, shown?.id, shown?.provider, shownProvider)) continue;
      roleItems.push({
        id: `${ROLE_PREFIX}${alias}`,
        label,
        title: shownName ? `${label} (${alias}) · ${shownProvider ? `${shownProvider} · ` : ''}${shownName}` : `${label} (${alias})`,
        hint: shownName ? `${alias} · ${shownName}` : alias,
        current: selectedRole === role,
        groupKey: '__roles__',
        group: roleGroup,
        testId: `role-model-${role}`,
      });
    }

    if (customAliasCandidate) {
      const key = customAliasCandidate.toLowerCase();
      const aliasLabel = CUSTOM_ALIAS_LABELS[key] ? t(CUSTOM_ALIAS_LABELS[key]) : customAliasCandidate.slice(1);
      if (matchesQuery(aliasLabel, customAliasCandidate)) {
        roleItems.push({
          id: `${ROLE_PREFIX}${customAliasCandidate}`,
          label: aliasLabel,
          title: customAliasCandidate,
          hint: customAliasCandidate,
          current: normalizedValue.toLowerCase() === key,
          groupKey: '__roles__',
          group: roleGroup,
          testId: 'role-model-custom-alias',
        });
      }
    }

    const modelItems = groupModels(filterModels(models ?? [], query, providerLabel), providerLabel).flatMap((group) =>
      group.models.map((model) => ({
        id: modelKey(model),
        label: model.name || model.id,
        title: `${model.provider}/${model.id}`,
        current: !selectedRole && `${model.provider}/${model.id}`.toLowerCase() === normalizedValue.toLowerCase(),
        groupKey: group.provider,
        group: group.label,
      })),
    );

    return [...roleItems, ...modelItems];
  }, [query, t, chatName, chatModel, normalizedValue, roleSummary, selectedRole, customAliasCandidate, models, providerLabel]);

  const error = setup?.modelsError ?? modelsAnswer.error;
  const selectedModel = !selectedRole && normalizedValue
    ? models?.find((item) => `${item.provider}/${item.id}`.toLowerCase() === normalizedValue.toLowerCase())
    : undefined;
  const refreshModels = { busy: modelsAnswer.pending, onClick: () => requestModels('refreshModels') };

  let triggerLabel: string;
  let triggerKey: string | undefined;
  let triggerBadge: string | undefined;
  let triggerTitle: string;

  if (!normalizedValue) {
    triggerLabel = t('agents.modelSameAsChat');
    triggerBadge = chatName;
    triggerTitle = chatName ? `${triggerLabel} · ${chatName}` : triggerLabel;
  } else if (selectedRole) {
    const { shownName, shownProvider } = roleSummary(selectedRole);
    triggerLabel = t(ROLE_LABELS[selectedRole]);
    triggerKey = `@${selectedRole}`;
    triggerBadge = shownName;
    triggerTitle = shownName ? `${triggerLabel} (${triggerKey}) · ${shownProvider ? `${shownProvider} · ` : ''}${shownName}` : `${triggerLabel} (${triggerKey})`;
  } else if (normalizedValue.startsWith('@')) {
    const key = normalizedValue.toLowerCase();
    triggerLabel = CUSTOM_ALIAS_LABELS[key] ? t(CUSTOM_ALIAS_LABELS[key]) : normalizedValue.slice(1);
    triggerKey = normalizedValue;
    triggerTitle = normalizedValue;
  } else {
    triggerLabel = selectedModel?.name || normalizedValue;
    triggerBadge = selectedModel ? providerLabel(selectedModel.provider) : undefined;
    triggerTitle = normalizedValue;
  }

  return (
    <div
      ref={root}
      className="role-model-picker"
      onKeyDown={(event) => {
        if (!event.defaultPrevented && event.key === 'Escape' && open && !event.nativeEvent.isComposing && event.keyCode !== 229) {
          event.preventDefault();
          event.stopPropagation();
          setOpen(false);
          button.current?.focus();
        }
      }}
    >
      <button
        ref={button}
        type="button"
        className="btn subtle"
        data-testid="role-model-picker"
        disabled={disabled}
        aria-labelledby={labelledBy}
        aria-haspopup="listbox"
        aria-expanded={open}
        aria-controls={open ? id : undefined}
        title={plainControls(triggerTitle)}
        onClick={() => {
          if (open) {
            setOpen(false);
            return;
          }
          setQuery('');
          setOpen(true);
          if (!models || setup?.modelsError || (setup?.localServers.length ?? 0) > 0) requestModels('listModels');
        }}
      >
        <span className="role-model-summary">
          <span className="role-model-label">{revealControls(triggerLabel)}</span>
          {triggerKey && <span className="model-role-key">{revealControls(triggerKey)}</span>}
        </span>
        <span className="role-model-value">
          {triggerBadge && <Badge tone="info">{revealControls(triggerBadge)}</Badge>}
          <Icon name="chevronDown" size={11} />
        </span>
      </button>
      {open && (
        <PickerPopover
          placement="inline"
          anchorRef={root}
          id={id}
          testId="role-model-popover"
          label={t('agents.modelLabel')}
          items={items}
          search={{ value: query, onChange: setQuery, placeholder: t('picker.searchPlaceholder'), label: t('picker.search') }}
          refreshModels={refreshModels}
          status={
            modelsAnswer.pending || (!models && !error) ? (
              <div className="picker-status" role="status">{t('picker.loading')}</div>
            ) : error ? (
              <div className="picker-status error" role="alert">
                {revealControls(error)}
                <button type="button" className="btn subtle" onClick={() => requestModels('listModels')}>{t('picker.retry')}</button>
              </div>
            ) : !items.length ? (
              <div className="picker-status" role="status">{t(models?.length ? 'picker.noMatch' : 'picker.empty')}</div>
            ) : null
          }
          onEscape={() => {
            setOpen(false);
            button.current?.focus();
          }}
          onChoose={(item) => {
            if (item.id.startsWith(ROLE_PREFIX)) {
              onChange(item.id.slice(ROLE_PREFIX.length));
            } else {
              const selected = models?.find((model) => modelKey(model) === item.id);
              if (selected) onChange(`${selected.provider}/${selected.id}`);
            }
            setOpen(false);
            button.current?.focus();
          }}
        />
      )}
    </div>
  );
}
