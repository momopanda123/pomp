import { useId, useState } from 'react';
import { READ_ONLY_TOOLS } from '../../agentRoster';
import { roleTitle } from '../../bundledDescriptions';
import type { ConversationPartner } from '../../conversationProtocol';
import { useT } from '../../i18n';
import type { ToolPreset } from '../../protocol';
import type { ConversationTool } from '../../toolsProtocol';
import { useRoster } from '../../teamsCache';
import type { ToolsController } from '../../toolsState';
import { Icon } from '../Icon';
import { plainControls } from '../RevealControls';
import { FormActions, IconButton } from '../ui';
import { ConfirmDelete, InPageDialog } from './InPageDialog';

const keyOf = (preset: ToolPreset) => `preset:${preset.name.toLowerCase()}`;

/** The one open dialog: the name of a new preset, or the preset whose agents are named before it is saved or deleted. */
export type PresetDialog = { kind: 'new'; name: string } | { kind: 'save' | 'delete'; preset: ToolPreset };

/**
 * Tools › the conversation's tools: choosing a preset puts its tools into the selection (Apply uses them here). The selection is saved
 * into the chosen preset or becomes a new one. Roles pick a preset under their tool scope, so a save or a delete first names the agents it
 * reaches. Two are built in, under the names of a role's `tools`: the default tools (all) and the read tools (readOnly). They stay as they
 * are, so saving changes made to one asks for the name of a new preset.
 *
 * The view owns `choice` and `dialog`: resetting the tools clears the choice, and an open dialog locks the selection it is about.
 */
export function ToolPresets({ controller, partner, locked, choice, onChoice, dialog, onDialog }: {
  controller: ToolsController; partner?: ConversationPartner; locked: boolean;
  choice?: string; onChoice: (choice?: string) => void; dialog?: PresetDialog; onDialog: (dialog?: PresetDialog) => void;
}) {
  const t = useT(); const id = useId(); const roster = useRoster(); const presets = roster.toolPresets;
  const role = partner?.kind === 'agent' ? roster.role(partner.id) : undefined;
  const { tools } = controller.tools; const selected = controller.selectedTools;
  const options: { key: string; label: string; has: (tool: ConversationTool) => boolean; preset?: ToolPreset }[] = [
    { key: 'all', label: t('agents.tools.all'), has: tool => tool.startupActive ?? tool.defaultActive },
    { key: 'readOnly', label: t('agents.tools.readOnly'), has: tool => READ_ONLY_TOOLS.includes(tool.name) },
    ...presets.map(preset => { const names = new Set(preset.tools); return { key: keyOf(preset), label: plainControls(preset.name), has: (tool: ConversationTool) => names.has(tool.name), preset }; }),
  ];
  // Until the user chooses, the row names the preset the tools in use come from: this agent's own one first.
  const inUse = (option: { has: (tool: ConversationTool) => boolean }) => tools.length > 0 && tools.every(tool => tool.active === option.has(tool));
  const own = role?.toolsPreset ? `preset:${role.toolsPreset.toLowerCase()}` : role?.tools ?? 'all';
  const option = choice !== undefined ? options.find(item => item.key === choice) : options.find(item => item.key === own && inUse(item)) ?? options.find(inUse);
  const current = option?.preset;
  const changed = !!option && tools.some(tool => selected.has(tool.name) !== option.has(tool));
  const [error, setError] = useState('');
  const pending = controller.pending('tools');
  // The form stays enabled during its own request, so a refused name keeps the focus. `save` ignores a second one.
  const formLocked = locked && !pending;
  // A project role and a user role may share a title.
  const agentsOf = (preset: ToolPreset) => [...new Set(roster.presetRoles(preset).map(item => roleTitle(item, t)))].join(', ');
  const agents = dialog && dialog.kind !== 'new' ? agentsOf(dialog.preset) : '';

  function choose(next: string) {
    const chosen = options.find(item => item.key === next);
    if (!chosen) return;
    onChoice(next); setError('');
    controller.toggleTools(tools.filter(chosen.has).map(tool => tool.name), true);
    controller.toggleTools(tools.filter(tool => !chosen.has(tool)).map(tool => tool.name), false);
  }
  function show(next?: PresetDialog) { onDialog(next); setError(''); }
  async function save(name: string, replaced?: ToolPreset) {
    if (locked) return;
    const problem = !name ? t('presets.nameRequired') : !selected.size ? t('presets.empty') : '';
    setError(problem);
    if (problem) return;
    const reply = await controller.command('tools', { action: 'savePreset', name, active: [...selected].sort(), expectedHash: replaced?.hash });
    if (!reply.ok) { setError(reply.error ?? ''); return; }
    onChoice(`preset:${name.toLowerCase()}`); show();
  }
  function saveChanges() {
    if (!current) show({ kind: 'new', name: '' });
    else if (agentsOf(current)) show({ kind: 'save', preset: current });
    else void save(current.name, current);
  }
  async function remove(preset: ToolPreset) {
    if (locked) return;
    const reply = await controller.command('tools', { action: 'deletePreset', name: preset.name, expectedHash: preset.hash });
    if (!reply.ok) { setError(reply.error ?? ''); return; }
    onChoice(undefined); show();
  }
  return <>
    <div className="conv-preset">
      <label htmlFor={id}>{t('presets.label')}</label>
      <select id={id} data-testid="tools-preset" value={option?.key ?? ''} disabled={locked || !!dialog} onChange={event => choose(event.target.value)}>
        {!option && <option value="" disabled>{t('presets.none')}</option>}
        {options.map(item => <option key={item.key} value={item.key}>{item.label}</option>)}
      </select>
      <div className="conv-preset-actions">
        <button type="button" className="btn small" data-testid="tools-preset-save" disabled={locked || !!dialog || !changed} onClick={saveChanges}>{t('tools.save')}</button>
        <button type="button" className="btn small" data-testid="tools-preset-new" data-tools-dialog-fallback="preset" disabled={locked || !!dialog}
          onClick={() => show({ kind: 'new', name: '' })}><Icon name="plus" size={12} />{t('presets.new')}</button>
        {current && <IconButton icon="trash" tone="danger" label={t('presets.delete')} disabled={locked || !!dialog} testId="tools-preset-delete" onClick={() => show({ kind: 'delete', preset: current })} />}
      </div>
    </div>
    {error && !dialog && <p role="alert" className="ui-note" data-testid="tools-preset-error">{error}</p>}
    {dialog && dialog.kind !== 'delete' && <InPageDialog title={t(dialog.kind === 'save' ? 'presets.save' : 'presets.new')} testId="tools-preset-form" fallback="preset" onClose={() => show()} pending={pending}>
      <form className="ui-form tools-form" noValidate onSubmit={event => { event.preventDefault(); void (dialog.kind === 'new' ? save(dialog.name.trim()) : save(dialog.preset.name, dialog.preset)); }}>
        {dialog.kind !== 'new' ? agents && <p data-testid="tools-preset-users">{t('presets.users', { agents })}</p> : <fieldset disabled={formLocked}>
          <div className="ui-field"><input aria-label={t('presets.name')} value={dialog.name} maxLength={40} data-testid="tools-preset-name" onChange={event => onDialog({ kind: 'new', name: event.target.value })} /></div>
        </fieldset>}
        {error && <p role="alert" className="ui-err" data-testid="tools-preset-error">{error}</p>}
        <FormActions><button type="button" className="btn" disabled={pending} onClick={() => show()}>{t('tools.cancel')}</button>
          <button type="submit" className="btn primary" data-testid="tools-preset-confirm" disabled={formLocked}>{t('tools.save')}</button></FormActions>
      </form>
    </InPageDialog>}
    {dialog?.kind === 'delete' && <ConfirmDelete t={t} testId="tools-preset-delete-confirm" yesTestId="tools-preset-delete-yes" fallback="preset" question={t('presets.deleteQuestion', { name: plainControls(dialog.preset.name) })}
      locked={locked} pending={pending} onCancel={() => show()} onConfirm={() => { void remove(dialog.preset); }}>
      {agents && <p data-testid="tools-preset-delete-users">{t('presets.users', { agents })}</p>}
      {error && <p role="alert" className="ui-err" data-testid="tools-preset-error">{error}</p>}
    </ConfirmDelete>}
  </>;
}
