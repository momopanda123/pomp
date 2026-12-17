import { useCallback, useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { useT, type MessageKey } from '../i18n';
import { MODEL_ROLES, type ModelInfo, type ModelRoleKey, type SetupModel } from '../protocol';
import { ACP_PROVIDER, groupModelsWithServers, hasUnavailableLocalServers, localizedProviderName, providerName, type SetupState } from '../setup';
import type { SetupCommands } from '../setupCommands';
import { Icon } from './Icon';
import { PickerPopover, unavailableServerPickerItem } from './ModelPickers';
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

interface Preset {
  id: string;
  label: string;
  title: string;
  testId: string;
  alias?: string;
  badge?: string;
}

function modelDisplayName(model: SetupModel, catalog?: SetupModel[]): string {
  return model.name || catalog?.find(item => item.provider === model.provider && item.id === model.id)?.name || model.id;
}

type Picker = 'preset' | 'direct';

export function RoleModelPicker({ setup, cmd, sessionModel, standalone, value, initialModel, labelledBy, onChange, disabled }: {
  setup: SetupState | null;
  cmd: SetupCommands;
  sessionModel?: ModelInfo;
  standalone: boolean;
  /** Empty string follows chat; undefined is Direct selection awaiting a model. */
  value: string | undefined;
  initialModel?: string;
  labelledBy: string;
  onChange: (value: string | undefined) => void;
  disabled: boolean;
}) {
  const t = useT();
  const id = useId();
  const root = useRef<HTMLDivElement>(null);
  const presetButton = useRef<HTMLButtonElement>(null);
  const directButton = useRef<HTMLButtonElement>(null);
  const [open, setOpen] = useState<Picker | null>(null);
  const [query, setQuery] = useState('');
  const { post, feedback } = cmd;
  const modelsAnswer = feedback('models');
  const providersAnswer = feedback('providers');
  const models = setup?.models;
  const providers = setup?.providers;
  const keys = setup?.keys;
  const localServers = setup?.localServers;
  const roleStates = setup?.modelRoles;
  const chatModel = sessionModel ?? setup?.currentModel;
  const providerLabel = useCallback(
    (provider: string) => localServers?.find(server => server.id === provider)?.name ?? localizedProviderName(providerName(providers, provider), t),
    [localServers, providers, t],
  );

  const presetId = value === '' ? '' : value?.startsWith('@') ? value.toLowerCase() : 'direct';
  const direct = presetId === 'direct';
  // The host includes the CLI row even before the native sign-in helper has run.
  const providersMissing = !providers || (!standalone && providers.length === 1 && providers[0]?.id === ACP_PROVIDER && !providersAnswer.done);
  const providersError = setup?.providersError ?? providersAnswer.error;
  const modelsError = setup?.modelsError ?? modelsAnswer.error;
  const requestedProviders = useRef(false);
  useEffect(() => {
    if (!direct || disabled || !providersMissing || providersAnswer.pending || providersError || requestedProviders.current) return;
    requestedProviders.current = true;
    post('providers', requestId => ({ requestId, action: 'listProviders' }));
  }, [direct, disabled, providersMissing, providersAnswer.pending, providersError, post]);

  const requestCatalog = (refresh: boolean) => {
    if (disabled) return;
    if (!providersAnswer.pending && (refresh || providersMissing || providersError)) {
      post('providers', requestId => ({ requestId, action: 'listProviders' }));
    }
    if (!modelsAnswer.pending && (refresh || !models || modelsError || (localServers?.length ?? 0) > 0)) {
      const action = refresh ? 'refreshModels' : 'listModels';
      post('models', requestId => ({ requestId, action }), action);
    }
  };

  // Populate live effective models for Accounts > Model selection roles even if Accounts has not been opened yet.
  const resolvedRoles = useRef(false);
  useEffect(() => {
    if (standalone || disabled || resolvedRoles.current) return;
    resolvedRoles.current = true;
    if (!MODEL_ROLES.some(role => roleStates?.[role]?.effective || roleStates?.[role]?.resolving)) {
      post('resolveEditorModel', requestId => ({ requestId, action: 'resolveEditorModel' }));
    }
  }, [standalone, disabled, roleStates, post]);

  useEffect(() => {
    if (disabled) setOpen(null);
  }, [disabled]);

  useEffect(() => {
    if (!open) return;
    const outside = (event: PointerEvent) => {
      if (event.target instanceof Node && !root.current?.contains(event.target)) setOpen(null);
    };
    document.addEventListener('pointerdown', outside, true);
    return () => document.removeEventListener('pointerdown', outside, true);
  }, [open]);

  const presets = useMemo(() => {
    const same = t('agents.modelSameAsChat');
    const chatName = chatModel && modelDisplayName(chatModel, models);
    const choices: Preset[] = [{
      id: '', label: same, title: chatName ? `${same} · ${chatName}` : same, badge: chatName, testId: 'role-model-same',
    }];
    for (const role of MODEL_ROLES) {
      const state = roleStates?.[role];
      const shown = state?.effective ?? (state?.choice === 'model' ? state.model : undefined);
      const badge = shown && modelDisplayName(shown, models);
      const alias = `@${role}`;
      const label = t(ROLE_LABELS[role]);
      const title = `${label} (${alias})` + (shown ? ` · ${providerLabel(shown.provider)} · ${badge}` : '');
      choices.push({ id: alias, label, title, badge, alias, testId: `role-model-${role}` });
    }
    // Keep a file's own engine alias selectable without treating it as a provider model.
    const custom = initialModel?.trim();
    if (custom?.startsWith('@') && !choices.some(item => item.id === custom.toLowerCase())) {
      const label = custom.toLowerCase() === '@default' ? t('agents.modelChat') : custom.slice(1);
      choices.push({ id: custom, label, title: custom, alias: custom, testId: 'role-model-custom-alias' });
    }
    const label = t('agents.modelDirect');
    choices.push({ id: 'direct', label, title: label, testId: 'role-model-direct' });
    return choices.map(choice => ({
      ...choice,
      current: choice.id.toLowerCase() === presetId,
      hint: choice.alias && choice.badge ? `${choice.alias} · ${choice.badge}` : choice.alias ?? choice.badge,
      groupKey: 'roles',
      group: t('setup.editorModel.title'),
    }));
  }, [chatModel, models, roleStates, providerLabel, initialModel, presetId, t]);
  const preset = presets.find(item => item.current)!;

  const catalog = useMemo(() => {
    if (open !== 'direct' || !models) return [];
    // Sign-in methods are already resolved to account IDs by the host. A saved API key or local
    // server can also connect a provider with no sign-in entry. Neither an offered key type nor a model implies login.
    const connected = new Set<string>();
    for (const key of keys ?? []) connected.add(key.provider);
    for (const server of localServers ?? []) connected.add(server.id);
    for (const account of providers ?? []) {
      if (!account.available) connected.delete(account.id);
      else if (account.authenticated) connected.add(account.id);
    }
    return models.filter(model => connected.has(model.provider));
  }, [open, models, keys, localServers, providers]);

  const modelItems = useMemo(() => {
    if (open !== 'direct' || !models) return [];
    return groupModelsWithServers(catalog, localServers, query, providerLabel, t).flatMap(group =>
      group.unavailable
        ? [unavailableServerPickerItem(group, t)]
        : group.models.map(model => {
            const path = `${model.provider}/${model.id}`;
            return { id: path, label: model.name || model.id, title: path, current: value === path, groupKey: group.provider, group: group.label };
          }),
    );
  }, [open, models, catalog, localServers, query, providerLabel, value, t]);

  // The dialog scrolls separately from the list. Expose the entire picker, including the
  // last preset, rather than only the initially focused row above the fixed Save bar.
  useLayoutEffect(() => {
    if (open) root.current?.scrollIntoView({ block: 'nearest' });
  }, [open, modelItems.length > 0]);

  const selectedModel = useMemo(() => direct && value
    ? models?.find(model => `${model.provider}/${model.id}` === value)
    : undefined, [direct, value, models]);
  const busy = providersAnswer.pending || modelsAnswer.pending;
  const error = providersError ?? modelsError;

  const close = () => {
    setOpen(null);
    (open === 'direct' ? directButton : presetButton).current?.focus();
  };

  const trigger = (picker: Picker, label: string, title: string, badge?: string, alias?: string) => (
    <button
      ref={picker === 'direct' ? directButton : presetButton}
      type="button"
      className="btn subtle"
      data-testid={picker === 'direct' ? 'role-model-direct-picker' : 'role-model-picker'}
      disabled={disabled}
      aria-labelledby={picker === 'preset' ? labelledBy : undefined}
      aria-label={picker === 'direct' && value ? t('picker.modelAria', { name: plainControls(label) }) : undefined}
      aria-haspopup="listbox"
      aria-expanded={open === picker}
      aria-controls={open === picker ? id : undefined}
      title={plainControls(title)}
      onClick={() => {
        if (open === picker) { setOpen(null); return; }
        if (picker === 'direct') {
          setQuery('');
          requestCatalog(false);
        }
        setOpen(picker);
      }}
    >
      <span className="role-model-summary">
        <span className="role-model-label">{revealControls(label)}</span>
        {alias && <span className="model-role-key">{revealControls(alias)}</span>}
      </span>
      <span className="role-model-value">
        {badge && <Badge tone="info">{revealControls(badge)}</Badge>}
        <Icon name="chevronDown" size={11} />
      </span>
    </button>
  );

  return (
    <div
      ref={root}
      className="role-model-picker"
      onKeyDown={event => {
        if (!event.defaultPrevented && event.key === 'Escape' && open && !event.nativeEvent.isComposing && event.keyCode !== 229) {
          event.preventDefault();
          event.stopPropagation();
          close();
        }
      }}
    >
      {trigger('preset', preset.label, preset.title, preset.badge, preset.alias)}
      {open === 'preset' && !disabled && (
        <PickerPopover
          placement="inline"
          anchorRef={root}
          id={id}
          testId="role-model-popover"
          label={t('agents.modelLabel')}
          items={presets}
          onEscape={close}
          onChoose={item => {
            if (!item.current) onChange(item.id === 'direct' ? undefined : item.id);
            close();
          }}
        />
      )}
      {direct && trigger('direct', selectedModel ? modelDisplayName(selectedModel) : value || t('agents.modelSpecific'),
        value || t('agents.modelSpecific'), selectedModel && providerLabel(selectedModel.provider))}
      {open === 'direct' && !disabled && (
        <PickerPopover
          placement="inline"
          anchorRef={root}
          id={id}
          testId="role-model-direct-popover"
          label={t('agents.modelSpecific')}
          items={modelItems}
          search={{ value: query, onChange: setQuery, placeholder: t('picker.searchPlaceholder'), label: t('picker.search') }}
          refreshModels={{ busy, onClick: () => requestCatalog(true) }}
          status={busy ? (
            <div className="picker-status" role="status">{t(providersAnswer.pending ? 'setup.add.loading' : 'picker.loading')}</div>
          ) : error ? (
            <div className="picker-status error" role="alert">
              {revealControls(error)}
              <button type="button" className="btn subtle" onClick={() => requestCatalog(false)}>{t('picker.retry')}</button>
            </div>
          ) : !modelItems.length ? (
            <div className="picker-status" role="status">{t(catalog.length || hasUnavailableLocalServers(models, localServers) ? 'find.none' : 'agents.modelEmpty')}</div>
          ) : null}
          onEscape={close}
          onChoose={item => {
            onChange(item.id);
            close();
          }}
        />
      )}
    </div>
  );
}
