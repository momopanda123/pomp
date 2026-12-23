import { useId, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { roleTitle } from '../../bundledDescriptions';
import { newId } from '../../format';
import { useT } from '../../i18n';
import { onMessage, send } from '../../protocol';
import { fixedLevels, groupModelsWithServers, hostProviderName, localizedProviderName, modelKey, thinkingLabel, type SetupState } from '../../setup';
import type { SetupCommands } from '../../setupCommands';
import { useRoster } from '../../teamsCache';
import { matchesWorkScope } from '../../work/store';
import { DestinationAvatar } from '../AgentsTables';
import { Icon } from '../Icon';
import { PickerPopover, unavailableServerPickerItem, type PickerItem } from '../ModelPickers';
import { revealControls } from '../RevealControls';
import { FormActions, matches } from '../ui';

type Picker = 'agent' | 'model' | 'thinking';

/** These are selections for a new tab. Only Start posts them; no setup or roster settings are written. */
export function ProblemAgentPicker({ root, sessionId, text, setup, cmd, onCancel, onStarted }: {
  root: string; sessionId: string; text: string; setup: SetupState | null; cmd: SetupCommands;
  onCancel: () => void; onStarted: (id: string) => void;
}) {
  const t = useT(); const id = useId(); const { roles } = useRoster();
  const box = useRef<HTMLDivElement>(null);
  const [picker, setPicker] = useState<Picker | undefined>('agent');
  const [query, setQuery] = useState('');
  const [agent, setAgent] = useState<string>();
  const [picked, setPicked] = useState<string>();
  const [effort, setEffort] = useState<string>();
  const [error, setError] = useState('');
  const [pending, setPending] = useState(false);
  const request = useRef<{ id: string; timer: number } | undefined>(undefined);
  const role = roles.find(item => item.name === agent);
  const models = setup?.models;
  const answer = cmd.feedback('models');
  const catalogError = setup?.modelsError || answer.error;
  const model = useMemo(() => {
    if (!models || !role) return;
    const found = picked ? models.find(item => modelKey(item) === picked) :
      models.find(item => `${item.provider}/${item.id}` === role.model) ??
      models.find(item => item.provider === setup?.currentModel?.provider && item.id === setup?.currentModel?.id);
    if (found && setup?.localServers.some(server => server.id === found.provider && (server.status === 'offline' || server.status === 'restartRequired'))) return;
    return found;
  }, [models, setup?.currentModel, setup?.localServers, picked, role]);
  const levels = model?.thinkingLevels ?? fixedLevels;
  const preferred = role?.thinkingLevel ?? setup?.currentThinking;
  const thinking = effort ?? (preferred && levels.some(level => level === preferred) ? preferred : undefined);
  const valid = !!role && !!model && !catalogError && !answer.pending && (!thinking || levels.some(level => level === thinking));
  const items = useMemo<PickerItem[]>(() => {
    if (picker === 'agent') return roles.filter(item => matches(query, roleTitle(item, t), item.name)).map(item => ({
      id: item.name, testId: `problem-agent-choice-${item.name}`, label: roleTitle(item, t), title: item.name, current: item.name === agent,
      icon: <DestinationAvatar kind="agent" id={item.name} size={16} decorativeInitial />,
    }));
    if (picker === 'thinking') return levels.map(level => ({ id: level, label: thinkingLabel(t, level), current: level === thinking, testId: `problem-thinking-${level}` }));
    if (picker !== 'model' || !models) return [];
    const label = (provider: string) => setup?.localServers.find(server => server.id === provider)?.name ?? localizedProviderName(hostProviderName(setup?.providers, provider), t);
    return groupModelsWithServers(models, setup?.localServers, query, label, t).flatMap(group => group.unavailable
      ? [unavailableServerPickerItem(group, t)]
      : group.models.map(item => ({ id: modelKey(item), label: item.name || item.id, title: `${item.provider}/${item.id}`,
        current: item === model, groupKey: group.provider, group: group.label })));
  }, [picker, query, agent, roles, models, model, levels, thinking, setup?.providers, setup?.localServers, t]);
  useLayoutEffect(() => { box.current?.scrollIntoView({ block: 'nearest' }); }, [picker, items.length, error]);
  useLayoutEffect(() => {
    const off = onMessage(message => {
      if (message.type !== 'workspace/problemsReply' || !request.current || message.payload.requestId !== request.current.id) return;
      window.clearTimeout(request.current.timer); request.current = undefined; setPending(false);
      const result = message.payload;
      if (result.ok && result.sessionId && result.sessionId !== sessionId && matchesWorkScope(root, sessionId)) onStarted(result.sessionId);
      else setError(result.error || t('tools.failed'));
    });
    return off;
  }, [root, sessionId, t, onStarted]);
  useLayoutEffect(() => () => window.clearTimeout(request.current?.timer), []);

  const toggle = (next?: Picker) => {
    setQuery(''); setPicker(picker === next ? undefined : next);
    if (!next && picker) requestAnimationFrame(() => box.current?.querySelector<HTMLButtonElement>(`button[aria-haspopup="listbox"][data-picker="${picker}"]`)?.focus({ preventScroll: true }));
  };
  const choose = (item: PickerItem) => {
    if (picker === 'agent') { setAgent(item.id); setPicked(undefined); setEffort(undefined); }
    if (picker === 'model') { setPicked(item.id); setEffort(undefined); }
    if (picker === 'thinking') setEffort(item.id);
    setError(''); toggle();
  };
  const start = () => {
    if (!valid || !role || !model || request.current || !matchesWorkScope(root, sessionId)) return;
    const requestId = newId();
    const timer = window.setTimeout(() => { request.current = undefined; setPending(false); setError(t('tools.noReply')); }, 180000);
    request.current = { id: requestId, timer }; setPending(true); setError(''); toggle();
    if (!send('workspace/problems', { action: 'solve', requestId, root, sessionId, text, agent: role.name,
      provider: model.provider, modelId: model.id, ...(thinking ? { thinkingLevel: thinking } : {}) })) {
      window.clearTimeout(timer); request.current = undefined; setPending(false); setError(t('tools.hostUnavailable'));
    }
  };
  const labels = { agent: t('problems.agent'), model: t('agents.modelLabel'), thinking: t('picker.thinkingShort') };
  const control = (kind: Picker, value: string, disabled = false) => <button type="button" className="btn subtle" data-picker={kind} data-testid={`problem-agent-${kind}`}
    aria-haspopup="listbox" aria-expanded={picker === kind} aria-controls={picker === kind ? id : undefined} disabled={pending || disabled} onClick={() => toggle(kind)}>
    {kind === 'agent' && role && <DestinationAvatar kind="agent" id={role.name} size={16} decorativeInitial />}
    <span className="role-model-summary">{labels[kind]}</span><span className="role-model-label">{revealControls(value)}</span><Icon name="chevronDown" size={11} />
  </button>;
  const refresh = () => {
    if (!pending && !answer.pending) cmd.post('models', requestId => ({ requestId, action: 'refreshModels' }));
  };
  const search = picker === 'model' ? t('picker.search') : t('ui.search');
  return <div ref={box} className="ui-form problem-agent-picker" data-testid="problem-agent-picker" aria-busy={pending} onKeyDown={event => {
    if (!pending && event.key === 'Escape' && !event.defaultPrevented && !event.nativeEvent.isComposing && event.keyCode !== 229) {
      event.preventDefault(); event.stopPropagation(); onCancel();
    }
  }}>
    <div className="role-model-picker">
      {agent && control('agent', role ? roleTitle(role, t) : agent)}
      {role && control('model', model ? model.name || model.id : t('agents.modelSpecific'))}
      {role && control('thinking', thinkingLabel(t, thinking ?? 'auto'), !model || !levels.length)}
      {picker && <PickerPopover key={picker} placement="inline" anchorRef={box} id={id} testId={`problem-${picker}-picker`} label={labels[picker]} items={items}
        search={picker === 'model' || picker === 'agent' && roles.length > 10 ? { label: search, placeholder: search, value: query, onChange: setQuery } : undefined}
        refreshModels={picker === 'model' ? { busy: answer.pending, onClick: refresh } : undefined}
        status={picker === 'model' && answer.pending ? <div className="picker-status" role="status">{t('picker.loading')}</div>
          : !items.length && !catalogError ? <div className="picker-status" role="status">{picker === 'model' && !models?.length ? t('agents.modelEmpty') : t('find.none')}</div> : null}
        onChoose={choose} onEscape={() => agent ? toggle() : onCancel()} />}
    </div>
    {catalogError && role && <div className="picker-status error" role="alert">{revealControls(catalogError)}<button type="button" className="btn subtle" disabled={answer.pending || pending} onClick={refresh}>{t('picker.retry')}</button></div>}
    {error && <div role="alert" className="ui-field-error">{revealControls(error)}</div>}
    <FormActions>
      <button type="button" className="btn" data-testid="problem-agent-cancel" disabled={pending} onClick={onCancel}>{t('dialog.cancel')}</button>
      <button type="button" className="btn primary" data-testid="problem-agent-start" disabled={!valid || pending || !!picker} onClick={start}>
        {pending ? <span className="spinner" aria-hidden="true" /> : <Icon name="send" size={13} />}{t('problems.start')}
      </button>
    </FormActions>
  </div>;
}
