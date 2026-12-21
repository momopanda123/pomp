import { useEffect, useId, useMemo, useRef, useState } from 'react';
import { roleTitle } from '../bundledDescriptions';
import { newId } from '../format';
import { useT } from '../i18n';
import { MAX_ULTRA_WORKERS } from '../modeContext';
import { send, type UltraWorkerEntry } from '../protocol';
import { isAcpRole, groupModelsWithServers, hostProviderName, localizedProviderName, thinkingLabel, type SetupState } from '../setup';
import type { Feedback } from '../setupCommands';
import { useRoster } from '../teamsCache';
import { DestinationAvatar } from './AgentsTables';
import { Icon } from './Icon';
import { PickerPopover, unavailableServerPickerItem } from './ModelPickers';
import { plainControls, revealControls } from './RevealControls';
import { matches } from './ui';

interface WorkerProps {
  workers: UltraWorkerEntry[];
  index: number;
  maxWorkers?: number;
  setup: SetupState | null;
  models: Feedback;
  requestModels: () => void;
  levels?: string[];
  disabled: boolean;
  onChange: (workers: UltraWorkerEntry[]) => void;
}

/** Both controls edit only session/mode, never the chat model or its thinking level. */
export function UltraWorkerPicker({ workers, index, maxWorkers = MAX_ULTRA_WORKERS, setup, models, requestModels, levels, disabled, onChange }: WorkerProps) {
  const t = useT();
  const button = useRef<HTMLButtonElement>(null);
  const { worker, thinking } = workers[index];
  const { roles } = useRoster();
  const id = useId();
  const root = useRef<HTMLDivElement>(null);
  const thinkingButton = useRef<HTMLButtonElement>(null);
  const [open, setOpen] = useState<'worker' | 'thinking'>();
  const [query, setQuery] = useState('');
  const thinkingDisabled = disabled || (!levels?.length && !thinking);
  const close = () => {
    setOpen(undefined);
    (open === 'thinking' ? thinkingButton : button).current?.focus({ preventScroll: true });
  };
  useEffect(() => {
    if (!open) return;
    if (disabled || (open === 'thinking' && thinkingDisabled)) { setOpen(undefined); return; }
    const outside = (event: PointerEvent) => { if (event.target instanceof Node && !root.current?.contains(event.target)) setOpen(undefined); };
    document.addEventListener('pointerdown', outside, true);
    return () => document.removeEventListener('pointerdown', outside, true);
  }, [open, disabled, thinkingDisabled]);

  const items = useMemo(() => {
    if (!open) return [];
    if (open === 'thinking') return ['auto', ...(levels ?? [])].map(level => ({
      id: level, testId: `ultra-thinking-${level}`, current: level === (thinking ?? 'auto'), label: thinkingLabel(t, level),
    }));
    const auto = t('mode.ultraAuto');
    const label = (provider: string) => localizedProviderName(hostProviderName(setup?.providers, provider), t);
    const agents = roles.filter(role => matches(query, role.name, role.title, role.model)
      && (!isAcpRole(role.model) || setup?.models?.some(item => `${item.provider}/${item.id}` === role.model)));
    const groups = groupModelsWithServers(setup?.models ?? [], setup?.models ? setup.localServers : undefined, query, label, t);
    return [
      ...(matches(query, auto) ? [{ id: 'auto', label: auto, current: !worker, testId: 'ultra-worker-auto' }] : []),
      ...agents.map(role => ({ id: `agent:${role.name}`, label: roleTitle(role, t), title: role.name, hint: role.model,
        groupKey: 'agents', group: t('mode.workerAgents'), current: worker === `agent:${role.name}`,
        icon: <DestinationAvatar kind="agent" id={role.name} size={16} />, testId: 'ultra-worker-agent' })),
      ...groups.flatMap(group =>
        group.unavailable
          ? [unavailableServerPickerItem(group, t, { groupKey: `models:${group.provider}`, group: t('mode.workerModels', { provider: group.label }) })]
          : group.models.map(model => {
              const path = `${model.provider}/${model.id}`;
              return { id: `model:${path}`, label: model.name || model.id, title: path, groupKey: `models:${group.provider}`,
                group: t('mode.workerModels', { provider: group.label }), current: worker === `model:${path}`, testId: 'ultra-worker-model' };
            }),
      ),
    ];
  }, [open, query, roles, setup?.models, setup?.localServers, setup?.providers, worker, thinking, levels, t]);
  const name = worker && plainControls(worker.slice(6));
  const value = !name ? t('mode.ultraAuto') : worker?.startsWith('agent:') ? t('mode.workerRole', { name }) : name;
  const label = `${t('mode.submodel')}: ${value}`;
  const level = thinkingLabel(t, thinking ?? 'auto');
  const thinkingTitle = t('mode.workerThinking', { level });
  const error = setup?.modelsError ?? models.error;
  return <div className="mode-worker" ref={root} onBlur={event => {
    if (event.relatedTarget instanceof Node && !event.currentTarget.contains(event.relatedTarget)) setOpen(undefined);
  }}>
    <div className="mode-worker-ops">
      <button type="button" className="btn subtle" data-testid="ultra-worker-add" title={t('mode.workerAdd')} aria-label={t('mode.workerAdd')}
        disabled={disabled || workers.length >= maxWorkers} onClick={() => onChange([...workers, {}])}>+</button>
      <button type="button" className="btn subtle" data-testid="ultra-worker-remove" title={t('mode.workerRemove')} aria-label={t('mode.workerRemove')}
        disabled={disabled || workers.length <= 1} onClick={() => onChange(workers.filter((_, i) => i !== index))}>−</button>
    </div>
    <button ref={button} className="btn small" type="button" data-testid={index ? `ultra-worker-${index}` : 'ultra-worker'} aria-label={label} title={label} disabled={disabled}
      aria-haspopup="listbox" aria-expanded={open === 'worker'} aria-controls={open === 'worker' ? id : undefined} onClick={() => {
        if (open === 'worker') { close(); return; }
        setQuery(''); setOpen('worker');
        send('agents/command', { action: 'refresh', requestId: newId() });
        if (!models.pending && (!setup?.models || error || setup.localServers.length)) requestModels();
      }}><span><span className="mode-worker-label">{t('mode.submodel')}: </span>{value}</span><Icon name="chevronDown" size={11} /></button>
    <button ref={thinkingButton} className="btn small mode-thinking" type="button" data-testid={index ? `ultra-thinking-${index}` : 'ultra-thinking'}
      aria-label={thinkingTitle} title={thinkingTitle} disabled={thinkingDisabled}
      aria-haspopup="listbox" aria-expanded={open === 'thinking'} aria-controls={open === 'thinking' ? id : undefined}
      onClick={() => open === 'thinking' ? close() : setOpen('thinking')}>
      <span><span className="mode-worker-label">{t('picker.thinkingShort')}: </span>{level}</span><Icon name="chevronDown" size={11} />
    </button>
    {open === 'thinking' && !thinkingDisabled && <PickerPopover placement="up" anchorRef={thinkingButton} id={id}
      testId="ultra-thinking-picker" label={thinkingTitle} onEscape={close} items={items}
      onChoose={item => {
        close();
        if (!item.current) onChange(workers.with(index, { worker, thinking: item.id === 'auto' ? undefined : item.id }));
      }} />}
    {open === 'worker' && !disabled && <PickerPopover placement="up" anchorRef={button} id={id} testId="ultra-worker-picker" label={t('mode.workerSearch')}
      search={{ value: query, onChange: setQuery, label: t('mode.workerSearch'), placeholder: t('mode.workerSearch') }} items={items}
      status={models.pending ? <div className="picker-status" role="status">{t('picker.loading')}</div>
        : error ? <div className="picker-status error" role="alert">{revealControls(error)}<button type="button" className="btn subtle" onClick={requestModels}>{t('picker.retry')}</button></div>
          : !items.length ? <div className="picker-status" role="status">{t('mode.workerMissing')}</div> : null}
      onEscape={close} onChoose={item => {
        close();
        if (!item.current) onChange(workers.with(index, { worker: item.id === 'auto' ? undefined : item.id, thinking }));
      }} />}
  </div>;
}
