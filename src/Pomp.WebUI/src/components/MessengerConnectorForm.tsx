import { useState, type ReactNode } from 'react';
import { useLocale, useT } from '../i18n';
import {
  LIMIT_KEYS, isSecretField, parseTargetKey, sameTarget, targetKey,
  type ConnectorDraft, type RemoteAccess, type RemoteField, type RemoteSessionPolicy, type RemoteTargetOption, type RemoteTargetRef, type RemoteType,
} from '../remoteChannels';
import { Icon } from './Icon';
import { plainControls } from './RevealControls';
import { Field, Segmented, Switch } from './ui';

const ACCESS: readonly RemoteAccess[] = ['ask', 'readOnly', 'mode'];
const POLICIES: readonly RemoteSessionPolicy[] = ['room', 'thread', 'shared'];

/** The label of a schema field in the page's language. */
export function useFieldLabel(): (field: RemoteField) => string {
  const ko = useLocale() === 'ko';
  return field => (ko && field.labelKo) || field.label;
}

/** A saved choice that is not offered now: shown as it is (a select would otherwise show its first option), but not selectable again. */
function UnavailableOption({ value, label }: { value: string; label: string }) {
  const t = useT();
  return <option value={value} disabled>{`${plainControls(label)} · ${t('setup.add.unavailable')}`}</option>;
}

/** The options of a target select, with the saved target even while its role or team is missing or could not be listed. */
export function TargetOptions({ targets, value }: { targets: readonly RemoteTargetOption[]; value: RemoteTargetRef }) {
  const t = useT();
  const key = targetKey(value);
  return <>
    <option value="main">{t('remote.m.targetMain')}</option>
    {key !== 'main' && !targets.some(target => sameTarget(target, value)) && <UnavailableOption value={key} label={value.id!} />}
    {targets.map(target => <option key={targetKey(target)} value={targetKey(target)}>
      {plainControls(t(target.kind === 'team' ? 'remote.m.targetTeam' : 'remote.m.targetAgent', { title: target.title }))}</option>)}
  </>;
}

interface SettingsProps {
  type: RemoteType;
  draft: ConnectorDraft;
  onChange: (draft: ConnectorDraft) => void;
  /** `create`: name, the type's fields, default target and access (the rest starts at its default); `edit`: every setting. */
  mode: 'create' | 'edit';
  /** Which secrets are stored (edit); empty for a new connection. A stored secret is never shown, only "set". */
  stored: Record<string, boolean>;
  targets: readonly RemoteTargetOption[];
  /** This window's workspace (the pin option), and the connection's pinned one when it differs. */
  workspace: string | null;
  pinned: string | null;
  /** The connection's live capabilities (the type's before connecting): without threads there is no per-thread policy. */
  threads: boolean;
  pending: boolean;
  /** Prefix of the controls' test ids (`remote-new`, `remote-edit`). */
  testId: string;
}

/**
 * A connection's settings: name, its type's schema fields (docs/remote-channels.md "설정 스키마"), default target, workspace pin, access,
 * conversation policy and DM/room switches; the type's advanced fields and the limits under a collapsed "Advanced". A secret is typed
 * into a password field and lives only in the draft until the one command that carries it; a stored secret shows "set" with
 * replace / clear, and its value is never asked for or shown.
 */
export function ConnectorSettings({ type, draft, onChange, mode, stored, targets, workspace, pinned, threads, pending, testId }: SettingsProps) {
  const t = useT(); const label = useFieldLabel();
  const [advancedOpen, setAdvancedOpen] = useState(false);
  const set = (patch: Partial<ConnectorDraft>) => onChange({ ...draft, ...patch });
  const setValue = (key: string, value: string) => set({ values: { ...draft.values, [key]: value } });
  const setSecret = (key: string, value: string | null | undefined) => {
    const secrets = { ...draft.secrets };
    if (value === undefined) delete secrets[key]; else secrets[key] = value;
    set({ secrets });
  };

  const control = (field: RemoteField): ReactNode => {
    const placeholder = field.placeholder ?? (isSecretField(field) ? undefined : field.default ?? undefined);
    const fieldTest = `${testId}-field-${field.key}`;
    const heading = <>{plainControls(label(field))}{field.required && <span className="remote-required" title={t('remote.m.required')} aria-label={t('remote.m.required')}>*</span>}</>;
    if (field.type === 'bool') {
      const value = draft.values[field.key] ?? field.default ?? '';
      return <div key={field.key} className="ui-field remote-bool-field">
        <Switch checked={value.trim().toLowerCase() === 'true'} label={plainControls(label(field))} testId={fieldTest} disabled={pending}
          onChange={next => setValue(field.key, next ? 'true' : 'false')} />
      </div>;
    }
    if (isSecretField(field)) {
      const typed = draft.secrets[field.key];
      const has = stored[field.key] === true;
      const editing = !has || typeof typed === 'string';
      return <Field key={field.key} label={heading}>{id => editing ? <span className="remote-secret-row">
        {field.type === 'secretTextarea'
          ? <textarea id={id} className="remote-secret-text ui-mono" data-testid={fieldTest} rows={3} autoComplete="off" spellCheck={false} disabled={pending}
            value={typed ?? ''} placeholder={placeholder} onChange={event => setSecret(field.key, event.target.value)} />
          : <input id={id} type="password" className="ui-mono" data-testid={fieldTest} autoComplete="new-password" spellCheck={false} disabled={pending}
            value={typed ?? ''} placeholder={placeholder} onChange={event => setSecret(field.key, event.target.value)} />}
        {has && <button type="button" className="btn subtle small" data-testid={`${fieldTest}-undo`} disabled={pending} onClick={() => setSecret(field.key, undefined)}>{t('remote.m.secretUndo')}</button>}
      </span> : <span className="remote-secret-row" id={id}>
        {typed === null
          ? <span className="ui-badge ui-badge-warn" data-testid={`${fieldTest}-cleared`}>{t('remote.m.secretCleared')}</span>
          : <span className="ui-badge ui-badge-ok" data-testid={`${fieldTest}-set`}><Icon name="check" size={11} />{t('remote.m.secretSet')}</span>}
        {typed === null
          ? <button type="button" className="btn subtle small" data-testid={`${fieldTest}-undo`} disabled={pending} onClick={() => setSecret(field.key, undefined)}>{t('remote.m.secretUndo')}</button>
          : <>
            <button type="button" className="btn subtle small" data-testid={`${fieldTest}-replace`} disabled={pending} onClick={() => setSecret(field.key, '')}>{t('remote.m.secretReplace')}</button>
            <button type="button" className="btn subtle small" data-testid={`${fieldTest}-clear`} disabled={pending} onClick={() => setSecret(field.key, null)}>{t('remote.m.secretClear')}</button>
          </>}
      </span>}</Field>;
    }
    const value = draft.values[field.key] ?? '';
    const chosen = value || field.default || '';
    return <Field key={field.key} label={heading}>{id => field.type === 'select'
      ? <select id={id} data-testid={fieldTest} value={chosen} disabled={pending} onChange={event => setValue(field.key, event.target.value)}>
        {!field.required && !field.default && <option value="" />}
        {chosen && !field.options?.includes(chosen) && <UnavailableOption value={chosen} label={chosen} />}
        {(field.options ?? []).map(option => <option key={option} value={option}>{plainControls(option)}</option>)}
      </select>
      : field.type === 'textarea'
        ? <textarea id={id} data-testid={fieldTest} rows={3} spellCheck={false} disabled={pending} value={value} placeholder={placeholder ?? undefined}
          onChange={event => setValue(field.key, event.target.value)} />
        : <input id={id} type={field.type === 'number' ? 'number' : field.type === 'url' ? 'url' : 'text'} className={field.type === 'url' ? 'ui-mono' : undefined}
          data-testid={fieldTest} autoComplete="off" spellCheck={false} disabled={pending} value={value} placeholder={placeholder ?? undefined}
          onChange={event => setValue(field.key, event.target.value)} />}</Field>;
  };

  const advanced = type.fields.filter(field => field.advanced);
  const workspaces = [...new Set([workspace, pinned].filter((item): item is string => !!item))];
  const edit = mode === 'edit';
  return <div className="ui-form remote-form" data-testid={`${testId}-fields`}>
    <Field label={t('remote.m.name')}>{id => <input id={id} type="text" data-testid={`${testId}-name`} maxLength={80} disabled={pending} value={draft.name}
      onChange={event => set({ name: event.target.value })} />}</Field>
    {type.fields.filter(field => !field.advanced).map(control)}
    <Field label={t('remote.m.target')}>{id => <select id={id} data-testid={`${testId}-target`} disabled={pending} value={targetKey(draft.defaultTarget)}
      onChange={event => set({ defaultTarget: parseTargetKey(event.target.value) })}>
      <TargetOptions targets={targets} value={draft.defaultTarget} />
    </select>}</Field>
    {edit && <Field label={t('remote.m.workspace')}>{id => <select id={id} data-testid={`${testId}-workspace`} disabled={pending} value={draft.workspace ?? ''}
      onChange={event => set({ workspace: event.target.value || null })}>
      <option value="">{t('remote.m.workspaceNone')}</option>
      {workspaces.map(path => <option key={path} value={path}>{plainControls(path)}</option>)}
    </select>}</Field>}
    <div className="ui-field"><label>{t('remote.m.access')}</label>
      <Segmented<RemoteAccess> label={t('remote.m.access')} testId={`${testId}-access`} value={draft.access} disabled={pending} onChange={access => set({ access })}
        options={ACCESS.map(id => ({ id, label: t(`remote.m.access.${id}`), testId: `${testId}-access-${id}` }))} />
    </div>
    {edit && <>
      <div className="ui-field"><label>{t('remote.m.policy')}</label>
        <PolicySwitch value={draft.sessionPolicy} threads={threads} disabled={pending} testId={`${testId}-policy`} onChange={sessionPolicy => set({ sessionPolicy })} />
      </div>
      <div className="remote-switches">
        <Switch checked={draft.allowDirect} label={t('remote.m.allowDirect')} testId={`${testId}-allowDirect`} disabled={pending} onChange={allowDirect => set({ allowDirect })} />
        <Switch checked={draft.allowRooms} label={t('remote.m.allowRooms')} testId={`${testId}-allowRooms`} disabled={pending} onChange={allowRooms => set({ allowRooms })} />
      </div>
    </>}
    {(advanced.length > 0 || edit) && <div className="remote-advanced">
      <button type="button" className="view-section-toggle remote-advanced-toggle" aria-expanded={advancedOpen} data-testid={`${testId}-advanced`} onClick={() => setAdvancedOpen(!advancedOpen)}>
        <Icon name={advancedOpen ? 'chevronDown' : 'chevron'} size={12} /><span>{t('remote.m.advanced')}</span>
      </button>
      {advancedOpen && <div className="remote-advanced-body">
        {advanced.map(control)}
        {edit && <fieldset className="remote-limits">
          <legend>{t('remote.m.limits')} <span className="hint">{t('remote.m.limitHint')}</span></legend>
          <div className="ui-field-row">
            {LIMIT_KEYS.map(key => <Field key={key} label={t(`remote.m.limit.${key}`)}>{id => <input id={id} type="number" min={0} step={1} data-testid={`${testId}-limit-${key}`}
              disabled={pending} value={String(draft.limits[key])}
              onChange={event => { const next = Math.max(0, Math.floor(Number(event.target.value) || 0)); set({ limits: { ...draft.limits, [key]: next } }); }} />}</Field>)}
          </div>
        </fieldset>}
      </div>}
    </div>}
  </div>;
}

function PolicySwitch({ value, threads, disabled, testId, onChange }: { value: RemoteSessionPolicy; threads: boolean; disabled: boolean; testId: string; onChange: (policy: RemoteSessionPolicy) => void }) {
  const t = useT();
  // Segmented has no per-option disabling: a radio group of its look, with "per thread" off for a messenger without threads.
  return <div className="ui-seg" role="radiogroup" aria-label={t('remote.m.policy')} data-testid={testId}>
    {POLICIES.map(policy => <button key={policy} type="button" role="radio" aria-checked={value === policy} className={value === policy ? 'on' : ''}
      data-testid={`${testId}-${policy}`} disabled={disabled || (policy === 'thread' && !threads && value !== 'thread')} onClick={() => onChange(policy)}>{t(`remote.m.policy.${policy}`)}</button>)}
  </div>;
}
