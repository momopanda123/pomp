import { useCallback, useEffect, useId, useMemo, useRef, useState, type ReactElement } from 'react';
import { copyText } from '../format';
import { useNow } from '../hooks';
import { useLocale, useT, type Translate } from '../i18n';
import {
  createCommand, draftOf, missingRequired, newDraft, parseTargetKey, remainingText, suggestName, targetKey, typeName, updateCommand,
  type ConnectorDraft, type RemoteAccess, type RemoteActivity, type RemoteChannels, type RemoteConnector, type RemoteRoute, type RemoteState, type RemoteType,
} from '../remoteChannels';
import { reportStatus } from '../statusBar';
import { useRefreshOnShow } from '../useRefreshOnShow';
import { Icon } from './Icon';
import { ConnectorSettings, TargetOptions, useFieldLabel } from './MessengerConnectorForm';
import { Note } from './Note';
import { plainControls, revealControls } from './RevealControls';
import { SectionRefresh, ViewSection } from './ViewSection';
import { ViewChips } from './tools/ViewChips';
import { Badge, Field, FormActions, IconButton, Switch, refocus } from './ui';
import '../styles/remote.css';

/** The status line of a connection: `elsewhere` names the window that has it, `waiting` says why. */
export function connectorStateText(t: Translate, connector: RemoteConnector): string {
  if (connector.state === 'elsewhere') return connector.lease.label ? t('remote.m.state.elsewhereAt', { label: connector.lease.label }) : t('remote.m.state.elsewhere');
  const base = t(`remote.m.state.${connector.state}`);
  return (connector.state === 'waiting' || connector.state === 'error') && connector.detail ? `${base} · ${connector.detail}` : base;
}

/** Brand/protocol glyph + subtle tint for each messenger or external adapter type. */
const CHANNEL_GLYPHS: Record<string, { tone: string; svg: ReactElement }> = {
  telegram: {
    tone: 'telegram',
    svg: <path d="M21.2 4.3 2.8 11.4c-.8.3-.8 1.5.1 1.7l4.6 1.4 1.8 5.4c.2.7 1.1.8 1.6.3l2.6-2.5 4.8 3.5c.6.4 1.4.1 1.6-.6l2.8-14.9c.2-.9-.7-1.7-1.5-1.4ZM9.7 14.3l8.1-6.5-6.1 7.6-.4 2.7-1.6-3.8Z" fill="currentColor" stroke="none" />,
  },
  discord: {
    tone: 'discord',
    svg: <path d="M19.5 5.4a16.4 16.4 0 0 0-4.1-1.3l-.5 1a15 15 0 0 0-5.8 0l-.5-1a16.4 16.4 0 0 0-4.1 1.3C1.9 9.3 1.2 13.1 1.6 16.9a16.6 16.6 0 0 0 5 2.5l1.1-1.7a10.6 10.6 0 0 1-1.7-.8l.4-.3a11.7 11.7 0 0 0 11.2 0l.4.3c-.5.3-1.1.6-1.7.8l1.1 1.7a16.6 16.6 0 0 0 5-2.5c.4-4.4-.7-8.2-2.9-11.5ZM8.6 14.5c-1 0-1.8-.9-1.8-2s.8-2 1.8-2 1.8.9 1.8 2-.8 2-1.8 2Zm6.8 0c-1 0-1.8-.9-1.8-2s.8-2 1.8-2 1.8.9 1.8 2-.8 2-1.8 2Z" fill="currentColor" stroke="none" />,
  },
  slack: {
    tone: 'slack',
    svg: <g stroke="currentColor" strokeWidth="2.1" strokeLinecap="round"><line x1="9" y1="4" x2="7.5" y2="20" /><line x1="16.5" y1="4" x2="15" y2="20" /><line x1="4" y1="9" x2="20" y2="9" /><line x1="4" y1="15" x2="20" y2="15" /></g>,
  },
  mattermost: {
    tone: 'mattermost',
    svg: <><path d="M15.4 3.6a8.8 8.8 0 1 1-6.8 0" fill="none" stroke="currentColor" strokeWidth="2.1" strokeLinecap="round" /><path d="M12.2 3.2v8.2a2.2 2.2 0 1 0 2.2 2.2" fill="none" stroke="currentColor" strokeWidth="2.1" strokeLinecap="round" /></>,
  },
  matrix: {
    tone: 'matrix',
    svg: <g fill="none" stroke="currentColor" strokeWidth="1.9" strokeLinecap="round" strokeLinejoin="round"><path d="M5.5 4.5H3.5v15h2M18.5 4.5h2v15h-2" /><path d="M7.5 15V9.5a2 2 0 0 1 4 0V15m0-5.5a2 2 0 0 1 4 0V15" /></g>,
  },
  stdio: {
    tone: 'stdio',
    svg: <g fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round"><polyline points="5 16 10 11 5 6" /><line x1="12" y1="17" x2="19" y2="17" /></g>,
  },
  websocket: {
    tone: 'websocket',
    svg: <g fill="none" stroke="currentColor" strokeWidth="1.9" strokeLinecap="round" strokeLinejoin="round"><path d="M7 8h11l-3-3M17 16H6l3 3" /></g>,
  },
  webhook: {
    tone: 'webhook',
    svg: <g fill="none" stroke="currentColor" strokeWidth="1.9" strokeLinecap="round" strokeLinejoin="round"><path d="M10 13a5 5 0 0 0 7.5.5l2-2a5 5 0 0 0-7-7l-1.2 1.2" /><path d="M14 11a5 5 0 0 0-7.5-.5l-2 2a5 5 0 0 0 7 7l1.2-1.2" /></g>,
  },
};

function ChannelIcon({ type, size = 'md', dot }: { type: string; size?: 'sm' | 'md'; dot?: string }) {
  const entry = CHANNEL_GLYPHS[type];
  const tone = entry?.tone ?? 'custom';
  return <span className={`remote-ch-icon size-${size} tone-${tone}`} aria-hidden="true">
    <svg viewBox="0 0 24 24" width={size === 'sm' ? 13 : 15} height={size === 'sm' ? 13 : 15}>
      {entry?.svg ?? <g fill="none" stroke="currentColor" strokeWidth="1.9" strokeLinecap="round"><path d="M21 11.5a8.5 8.5 0 0 1-12.3 7.6L3 21l1.9-5.7a8.5 8.5 0 1 1 16.1-3.8Z" /></g>}
    </svg>
    {dot && <span className={`remote-dot overlay state-${dot}`} />}
  </span>;
}

/** The parts of a connection's detail: what it is and does now, its settings, and who may use it where (allowlists, routes). */
type DetailTab = 'overview' | 'settings' | 'access';

/**
 * Messenger remote control (docs/remote-channels.md, docs/screen-guide.md "원격 탭"): the connections with their state and switch,
 * adding one (type by group, its help, the schema fields, target and access), the chosen connection's detail in three tabs (overview with
 * pairing, settings, allowlists and routes) and the activity. Every command carries a request id; its answer's error is shown next to the
 * control and the control waits for it. Unsaved settings and routes are saved from a bar pinned to the bottom of the detail; leaving the
 * detail with unsaved changes asks first (save / discard / keep editing).
 */
export function MessengerSection({ remote, inert }: { remote: RemoteChannels; inert: boolean }) {
  const t = useT();
  const titleId = useId();
  const { state } = remote;
  const [adding, setAdding] = useState(false);
  const [selected, setSelected] = useState<string | null>(null);
  const [tab, setTab] = useState<DetailTab>('overview');
  // Unsaved changes in the open detail: leaving it (close, another connection, add) waits for the user's answer in its save bar.
  const [dirty, setDirty] = useState(false);
  const [leaveAsked, setLeaveAsked] = useState(false);
  const leaving = useRef<(() => void) | null>(null);
  const guard = (next: () => void) => { if (dirty) { leaving.current = next; setLeaveAsked(true); } else next(); };
  const onLeave = useCallback((proceed: boolean) => {
    const next = leaving.current; leaving.current = null; setLeaveAsked(false);
    if (proceed) next?.();
  }, []);
  useRefreshOnShow(true, () => { remote.run('refresh', { action: 'refresh' }); });
  const refresh = remote.reply('refresh');

  const connector = state?.connectors.find(item => item.id === selected) ?? null;
  // A connection deleted here or elsewhere leaves nothing to show.
  useEffect(() => { if (selected && state && !connector) setSelected(null); }, [selected, state, connector]);

  if (!state) {
    return <div className="setup-loading" role={refresh?.error ? 'alert' : 'status'} data-testid="remote-m-loading">
      {refresh?.error ? <Icon name="error" size={12} /> : <span className="spinner" aria-hidden="true" />}
      <span className="setup-running-text">{refresh?.error ? revealControls(refresh.error) : t('remote.m.loading')}</span>
      {refresh && !refresh.pending && <button type="button" className="btn subtle" onClick={() => remote.run('refresh', { action: 'refresh' })}>{t('remote.m.reload')}</button>}
    </div>;
  }

  return <div className="remote-shell" data-testid="remote-messenger">
    <ViewSection
      sectionKey="remote-messenger"
      className="setup-section remote-section"
      title={t('remote.m.title')}
      headingLevel="h2"
      headingId={titleId}
      aria-labelledby={titleId}
      bodyClassName="ui-flush"
      status={state.connectors.length > 0 ? state.connectors.length : undefined}
      actions={<>
        {!adding && <button type="button" className="btn small" data-testid="remote-m-add" disabled={inert} onClick={() => guard(() => { setAdding(true); setSelected(null); })}>
          <Icon name="plus" size={12} />{t('remote.m.add')}
        </button>}
        <SectionRefresh testId="remote-m-refresh" label={t('remote.m.refresh')} busy={refresh?.pending} disabled={inert} onClick={() => remote.run('refresh', { action: 'refresh' })} />
      </>}
    >
      {refresh?.error && <div className="ui-form"><Note tone="error" text={refresh.error} onDismiss={() => remote.clear('refresh')} /></div>}

      {adding
        ? <AddConnector state={state} remote={remote} inert={inert} onDone={id => { setAdding(false); if (id) { setTab('overview'); setSelected(id); } }} />
        : state.connectors.length > 0
          ? <ConnectorList state={state} remote={remote} inert={inert} selected={selected} onSelect={id => guard(() => setSelected(id === selected ? null : id))} />
          : <div className="remote-empty" data-testid="remote-m-empty">
            <span className="remote-empty-icon" aria-hidden="true"><Icon name="remote" size={20} /></span>
            <button type="button" className="btn primary small" data-testid="remote-m-empty-add" disabled={inert} onClick={() => setAdding(true)}>
              <Icon name="plus" size={12} />{t('remote.m.emptyAdd')}
            </button>
          </div>}
    </ViewSection>

    {!adding && connector && <ConnectorDetail key={connector.id} state={state} connector={connector} remote={remote} inert={inert} tab={tab} onTab={setTab}
      onDirty={setDirty} leave={leaveAsked} onLeave={onLeave}
      onClose={() => guard(() => { setSelected(null); refocus(`remote-open-${connector.id}`); })} />}

    {state.activity.length > 0 && <ActivitySection state={state} remote={remote} inert={inert} />}
  </div>;
}

/** The display name of a connection's type (its id when the host no longer offers that type). */
function typeLabel(state: RemoteState, id: string, ko: boolean): string {
  const type = state.types.find(item => item.id === id);
  return type ? typeName(type, ko) : id;
}

/**
 * Copies `text` with the page's clipboard helper (as the session ID and message copy buttons do): the button says "copied" for a
 * moment; a failure goes to the VS status bar.
 */
function CopyButton({ text, label, testId }: { text: string; label: string; testId: string }) {
  const t = useT();
  const [copied, setCopied] = useState(false);
  useEffect(() => {
    if (!copied) return;
    const timer = window.setTimeout(() => setCopied(false), 1600);
    return () => window.clearTimeout(timer);
  }, [copied]);
  return <button type="button" className="btn subtle small remote-copy" data-testid={testId} data-copied={copied || undefined} title={copied ? t('remote.m.copied') : label} aria-label={copied ? t('remote.m.copied') : label}
    onClick={async () => { if (await copyText(text)) setCopied(true); else reportStatus(t('remote.m.copyFailed')); }}>
    <Icon name={copied ? 'check' : 'copy'} size={12} />{copied ? t('remote.m.copied') : t('remote.m.copy')}
  </button>;
}

function ConnectorList({ state, remote, inert, selected, onSelect }: { state: RemoteState; remote: RemoteChannels; inert: boolean; selected: string | null; onSelect: (id: string) => void }) {
  const t = useT(); const ko = useLocale() === 'ko';
  return <div className="remote-cards" role="list" aria-label={t('remote.m.title')} data-testid="remote-connectors">
    {state.connectors.map(connector => {
      const enable = remote.reply(`enable:${connector.id}`);
      const text = connectorStateText(t, connector);
      const isSelected = selected === connector.id;
      const dotState = connector.enabled ? connector.state : 'off';
      return <div key={connector.id} role="listitem" className={`remote-card-row${isSelected ? ' selected' : ''}`} data-testid={`remote-connector-${connector.id}`}>
        <button type="button" className="remote-card-hit" data-testid={`remote-open-${connector.id}`} aria-expanded={isSelected}
          aria-label={plainControls(t('remote.m.settingsFor', { name: connector.name }))} onClick={() => onSelect(connector.id)}>
          <ChannelIcon type={connector.type} size="md" dot={dotState} />
          <span className="remote-card-main">
            <span className="remote-card-top">
              <strong className="remote-name">{revealControls(connector.name)}</strong>
              <Badge testId={`remote-type-badge-${connector.id}`}>{plainControls(typeLabel(state, connector.type, ko))}</Badge>
              {connector.identity && <span className="remote-identity">{plainControls(connector.identity)}</span>}
            </span>
            <span className={`remote-card-state state-${dotState}`} data-testid={`remote-state-${connector.id}`} data-state={connector.state} title={plainControls(text)}>
              {revealControls(text)}
            </span>
            {enable?.error && <span className="ui-sub ui-err" role="alert">{revealControls(enable.error)}</span>}
          </span>
          <Icon name={isSelected ? 'chevronDown' : 'chevron'} size={13} className="remote-card-chevron" />
        </button>
        <div className="remote-card-switch">
          <Switch checked={connector.enabled} label={plainControls(t('remote.m.enable', { name: connector.name }))} showLabel={false} testId={`remote-enable-${connector.id}`}
            // A connection whose type this POMP does not have cannot run; one that is on can still be turned off.
            disabled={inert || enable?.pending || (!connector.enabled && !state.types.some(type => type.id === connector.type))}
            onChange={enabled => remote.run(`enable:${connector.id}`, { action: 'setEnabled', id: connector.id, enabled })} />
        </div>
      </div>;
    })}
  </div>;
}

function AddConnector({ state, remote, inert, onDone }: { state: RemoteState; remote: RemoteChannels; inert: boolean; onDone: (createdId?: string) => void }) {
  const t = useT(); const ko = useLocale() === 'ko'; const label = useFieldLabel();
  const [type, setType] = useState<RemoteType | null>(null);
  const [draft, setDraft] = useState<ConnectorDraft | null>(null);
  const create = remote.reply('create');
  const sent = useRef<string | null>(null);
  useEffect(() => {
    if (!create || create.pending || create.requestId !== sent.current) return;
    if (!create.error) { sent.current = null; onDone(create.createdId); }
  }, [create, onDone]);
  const pick = (next: RemoteType) => { remote.clear('create'); setType(next); setDraft(newDraft(next, suggestName(typeName(next, ko), state.connectors))); };

  if (!type || !draft) {
    return <div className="remote-add" data-testid="remote-add">
      <div className="remote-surface-head">
        <span className="remote-surface-title">{t('remote.m.add')}</span>
        <button type="button" className="icon-btn" data-testid="remote-add-cancel" title={t('remote.m.cancel')} aria-label={t('remote.m.cancel')} onClick={() => onDone()}>
          <Icon name="x" size={13} />
        </button>
      </div>
      <div className="remote-picker-body">
        {([true, false] as const).map(builtIn => {
          const group = state.types.filter(item => item.builtIn === builtIn);
          const titleId = `remote-type-group-${builtIn ? 'builtin' : 'external'}`;
          return group.length > 0 && <div key={titleId} className="remote-type-group" role="group" aria-labelledby={titleId} data-testid={titleId}>
            <span id={titleId} className="remote-group-title">{t(builtIn ? 'remote.m.group.builtIn' : 'remote.m.group.external')}</span>
            <div className="remote-types">
              {group.map(item => <button key={item.id} type="button" className={`remote-type tone-${CHANNEL_GLYPHS[item.id]?.tone ?? 'custom'}`}
                data-testid={`remote-type-${item.id}`} disabled={inert} onClick={() => pick(item)}>
                <ChannelIcon type={item.id} size="md" />
                <span className="remote-type-label">{plainControls(typeName(item, ko))}</span>
                <Icon name="chevron" size={12} className="remote-type-arrow" />
              </button>)}
            </div>
          </div>;
        })}
      </div>
    </div>;
  }

  const help = (ko && type.helpKo) || type.help;
  const missing = missingRequired(type, draft);
  const pending = create?.pending === true;
  const error = create?.requestId === sent.current ? create?.error : undefined;
  const canSubmit = !inert && !pending && draft.name.trim() !== '' && missing.length === 0;
  return <form className="remote-add" data-testid="remote-add" autoComplete="off" noValidate
    onSubmit={event => { event.preventDefault(); if (canSubmit) sent.current = remote.run('create', createCommand(type, draft)); }}>
    <div className="remote-surface-head">
      <span className="remote-add-title">
        <button type="button" className="icon-btn" data-testid="remote-add-back" title={t('remote.m.back')} aria-label={t('remote.m.back')} disabled={pending}
          onClick={() => { setType(null); setDraft(null); }}><Icon name="chevronLeft" size={13} /></button>
        <ChannelIcon type={type.id} size="sm" />
        <span>{plainControls(typeName(type, ko))}</span>
      </span>
      <button type="button" className="icon-btn" title={t('remote.m.close')} aria-label={t('remote.m.close')} disabled={pending} onClick={() => onDone()}>
        <Icon name="x" size={13} />
      </button>
    </div>
    {help && <div className="remote-type-help-wrap"><div className="remote-type-help" data-testid="remote-type-help">{help}</div></div>}
    <ConnectorSettings type={type} draft={draft} onChange={setDraft} mode="create" stored={{}} targets={state.targets} workspace={state.workspace} pinned={null}
      threads={type.capabilities.threads} pending={pending} testId="remote-new" />
    <div className="ui-form remote-add-foot">
      {missing.length > 0 && <span className="hint warn" data-testid="remote-new-missing">{t('remote.m.missing', { fields: missing.map(label).join(', ') })}</span>}
      {error && <Note tone="error" text={error} onDismiss={() => remote.clear('create')} />}
      <FormActions>
        <button type="button" className="btn subtle" data-testid="remote-new-cancel" disabled={pending} onClick={() => onDone()}>{t('remote.m.cancel')}</button>
        <button type="submit" className="btn primary" data-testid="remote-new-submit" disabled={!canSubmit}>{t('remote.m.create')}</button>
      </FormActions>
    </div>
  </form>;
}

function ConnectorDetail({ state, connector, remote, inert, tab, onTab, onClose, onDirty, leave, onLeave }: {
  state: RemoteState; connector: RemoteConnector; remote: RemoteChannels; inert: boolean; tab: DetailTab; onTab: (tab: DetailTab) => void; onClose: () => void;
  /** Reports whether there are unsaved changes (the parent asks before leaving). */
  onDirty: (dirty: boolean) => void;
  /** The parent wants to leave this detail: the save bar asks save / discard / keep editing and answers with `onLeave(proceed)`. */
  leave: boolean; onLeave: (proceed: boolean) => void;
}) {
  const t = useT(); const label = useFieldLabel(); const ko = useLocale() === 'ko';
  const id = connector.id;
  const type = state.types.find(item => item.id === connector.type);
  const [edited, setEdited] = useState<ConnectorDraft | null>(null);
  const [editedRoutes, setEditedRoutes] = useState<RemoteRoute[] | null>(null);
  const save = remote.reply(`update:${id}`); const saveRoutes = remote.reply(`routes:${id}`);
  const draft = edited ?? draftOf(connector);
  const update = edited && type ? updateCommand(connector, type, draft) : null;
  const routes = editedRoutes ?? connector.routes;
  // Routes are compared as `setRoutes` would send them: a route typed and erased again is no change.
  const routesPayload = editedRoutes ? routesCommand(editedRoutes) : null;
  const routesChanged = routesPayload !== null && JSON.stringify(routesPayload) !== JSON.stringify(routesCommand(connector.routes));
  const missing = type ? missingRequired(type, draft, connector.secrets) : [];
  const missingRoom = routesChanged && routes.some(route => !route.room.trim());
  const pending = save?.pending === true || saveRoutes?.pending === true;
  // A saved draft is the host's again: the form follows the connection's state from now on. Each part is dropped by its own answer,
  // so a failed half stays editable with its error in the bar.
  const sent = useRef<{ update: string | null; routes: string | null }>({ update: null, routes: null });
  useEffect(() => {
    if (save && !save.pending && save.requestId === sent.current.update && !save.error) { sent.current.update = null; setEdited(null); }
  }, [save]);
  useEffect(() => {
    if (saveRoutes && !saveRoutes.pending && saveRoutes.requestId === sent.current.routes && !saveRoutes.error) { sent.current.routes = null; setEditedRoutes(null); }
  }, [saveRoutes]);
  const discard = () => { setEdited(null); setEditedRoutes(null); remote.clear(`update:${id}`); remote.clear(`routes:${id}`); };
  const changed = update !== null || routesChanged;
  const canSave = !inert && !pending && changed && missing.length === 0 && !missingRoom && draft.name.trim() !== '';
  const submit = () => {
    if (update) sent.current.update = remote.run(`update:${id}`, update);
    if (routesChanged && routesPayload) sent.current.routes = remote.run(`routes:${id}`, { action: 'setRoutes', id, routes: routesPayload });
  };
  const errors = [save?.error, saveRoutes?.error].filter((error): error is string => !!error);
  useEffect(() => { onDirty(changed); }, [changed, onDirty]);
  useEffect(() => () => onDirty(false), [onDirty]);
  // "Save" in the leave question: leave once both answers are in and neither failed; a failure stays here with its error in the bar.
  const savingToLeave = useRef(false);
  useEffect(() => {
    if (!leave || !savingToLeave.current || pending) return;
    savingToLeave.current = false;
    onLeave(errors.length === 0);
  });
  useEffect(() => { if (leave && !changed && !pending && !savingToLeave.current) onLeave(true); }, [leave, changed, pending, onLeave]);

  const dotState = connector.enabled ? connector.state : 'off';

  return <div className={`remote-surface remote-detail${changed || pending ? ' has-savebar' : ''}`} data-testid="remote-detail" data-connector={id}>
    <div className="remote-detail-head">
      <div className="remote-detail-title">
        <ChannelIcon type={connector.type} size="sm" dot={dotState} />
        <strong>{revealControls(connector.name)}</strong>
        <Badge testId="remote-detail-type">{plainControls(type ? typeName(type, ko) : connector.type)}</Badge>
        <button type="button" className="icon-btn remote-detail-close" data-testid="remote-detail-close" title={t('remote.m.close')} aria-label={t('remote.m.close')} onClick={onClose}><Icon name="x" size={12} /></button>
      </div>
      <ViewChips prefix="remote-detail" label={t('remote.m.tabs')} active={tab} onChange={onTab}
        views={(['overview', 'settings', 'access'] as const).map(item => ({ id: item, label: t(`remote.m.tab.${item}`) }))} />
    </div>

    <div className="remote-detail-body" id={`remote-detail-${tab}`} role="tabpanel" aria-labelledby={`remote-detail-tab-${tab}`}>
      {tab === 'overview' && <Overview connector={connector} type={type} remote={remote} inert={inert} />}
      {tab === 'settings' && !type && <div className="ui-form" data-testid="remote-type-unavailable">
        <Note tone="error" text={`${connector.type} · ${t('setup.add.unavailable')}`} />
      </div>}
      {tab === 'settings' && type && <ConnectorSettings type={type} draft={draft} onChange={setEdited} mode="edit" stored={connector.secrets} targets={state.targets}
        workspace={state.workspace} pinned={connector.workspace} threads={connector.capabilities.threads || type.capabilities.threads} pending={pending} testId="remote-edit" />}
      {tab === 'access' && <>
        <AllowList connector={connector} remote={remote} inert={inert} kind="users" />
        <AllowList connector={connector} remote={remote} inert={inert} kind="rooms" />
        <RoutesEditor state={state} connector={connector} routes={routes} onChange={setEditedRoutes} disabled={inert || pending} />
      </>}
    </div>

    {(changed || pending) && <div className={`remote-savebar${leave ? ' asking' : ''}`} role="group" aria-label={t('remote.m.unsaved')} data-testid="remote-savebar">
      {leave && !pending ? <>
        <span className="remote-savebar-text" data-testid="remote-leave-question">{t('remote.m.leaveQuestion')}</span>
        <button autoFocus type="button" className="btn subtle small" data-testid="remote-leave-stay" onClick={() => onLeave(false)}>{t('remote.m.leaveStay')}</button>
        <button type="button" className="btn small danger" data-testid="remote-leave-discard" onClick={() => { discard(); onLeave(true); }}>{t('remote.m.leaveDiscard')}</button>
        <button type="button" className="btn primary small" data-testid="remote-leave-save" disabled={!canSave} onClick={() => { savingToLeave.current = true; submit(); }}>{t('remote.m.leaveSave')}</button>
      </> : <>
      <span className="remote-savebar-text">
        {missing.length > 0
          ? <span className="ui-warn" data-testid="remote-edit-missing">{t('remote.m.missing', { fields: missing.map(label).join(', ') })}</span>
          : missingRoom ? <span className="ui-warn" data-testid="remote-edit-missing">{t('remote.m.routeRoomMissing')}</span>
            : errors.length > 0 ? <span className="ui-err" role="alert" data-testid="remote-savebar-error">{revealControls(errors.join(' · '))}</span> : t('remote.m.unsaved')}
      </span>
      <button type="button" className="btn subtle small" data-testid="remote-edit-cancel" disabled={pending} onClick={discard}>{t('remote.m.cancel')}</button>
      <button type="button" className="btn primary small" data-testid="remote-edit-submit" disabled={!canSave} onClick={submit}>{t('remote.m.save')}</button>
      </>}
    </div>}
  </div>;
}

function Overview({ connector, type, remote, inert }: { connector: RemoteConnector; type: RemoteType | undefined; remote: RemoteChannels; inert: boolean }) {
  const t = useT(); const locale = useLocale();
  const id = connector.id;
  const [asking, setAsking] = useState(false);
  const pair = remote.reply(`pair:${id}`); const test = remote.reply(`test:${id}`); const lease = remote.reply(`lease:${id}`); const del = remote.reply(`delete:${id}`);
  const dotState = connector.enabled ? connector.state : 'off';
  return <div className="ui-form remote-overview" data-testid="remote-overview">
    <div className="remote-summary-grid">
      <div className="remote-summary-cell">
        <span className="remote-summary-label">{t('remote.m.col.state')}</span>
        <span className={`remote-summary-val state-${dotState}`} data-testid="remote-detail-state">{revealControls(connectorStateText(t, connector))}</span>
      </div>
      <div className="remote-summary-cell">
        <span className="remote-summary-label">{t('remote.m.lease')}</span>
        <span className="remote-summary-val" data-testid="remote-lease">
          {connector.lease.owner === 'this' ? t('remote.m.leaseThis') : connector.lease.owner === 'other' ? revealControls(connector.lease.label ?? '?') : t('remote.m.leaseNone')}
          {connector.lease.owner === 'other' && (connector.lease.takeoverPending
            ? <span className="hint" data-testid="remote-takeover-pending"> · {t('remote.m.takeoverPending')}</span>
            : <button type="button" className="btn small remote-inline-btn" data-testid="remote-take-lease" disabled={inert || lease?.pending}
              onClick={() => remote.run(`lease:${id}`, { action: 'takeLease', id })}>{t('remote.m.takeLease')}</button>)}
        </span>
      </div>
      {connector.identity && <div className="remote-summary-cell">
        <span className="remote-summary-label">{t('remote.m.identity')}</span>
        <span className="remote-summary-val ui-mono">{revealControls(connector.identity)}</span>
      </div>}
      {connector.usage && <div className="remote-summary-cell">
        <span className="remote-summary-label">{t('remote.m.usage')}</span>
        <span className="remote-summary-val">{t('remote.m.usageText', { tokens: connector.usage.tokens.toLocaleString(locale), messages: connector.usage.messages })}</span>
      </div>}
    </div>

    <div className="remote-copy-rows">
      {connector.inboundUrl && <div className="remote-copy-row">
        <span className="remote-copy-label">{t('remote.m.inboundUrl')}</span>
        <code className="remote-copy-value" data-testid="remote-inbound-url">{revealControls(connector.inboundUrl)}</code>
        <CopyButton text={connector.inboundUrl} label={t('remote.m.copyInbound')} testId="remote-copy-inbound" />
      </div>}
      <div className="remote-copy-row">
        <span className="remote-copy-label">{t('remote.m.connectorId')}</span>
        <code className="remote-copy-value" data-testid="remote-connector-id">{revealControls(id)}</code>
        <CopyButton text={id} label={t('remote.m.copyId')} testId="remote-copy-id" />
      </div>
    </div>

    {lease?.error && <Note tone="error" text={lease.error} onDismiss={() => remote.clear(`lease:${id}`)} />}

    <div className="remote-detail-actions">
      <button type="button" className="btn small primary" data-testid="remote-pair" disabled={inert || !type || pair?.pending} onClick={() => remote.run(`pair:${id}`, { action: 'pair', id })}>
        <Icon name="key" size={12} />{t('remote.m.pair')}</button>
      <button type="button" className="btn small" data-testid="remote-test" disabled={inert || !type || test?.pending} onClick={() => remote.run(`test:${id}`, { action: 'test', id })}>
        {test?.pending ? <span className="spinner" aria-hidden="true" /> : <Icon name="play" size={12} />}{t('remote.m.test')}</button>
      <button type="button" className="btn small subtle danger remote-delete-btn" data-testid="remote-delete" disabled={inert || del?.pending || asking} onClick={() => setAsking(true)}>
        <Icon name="trash" size={12} />{t('remote.m.delete')}</button>
    </div>

    {asking && <div className="acct-confirm" role="group" aria-label={t('remote.m.delete')} data-testid="remote-delete-confirm" tabIndex={-1}
      onKeyDown={event => { if (event.key === 'Escape' && !event.nativeEvent.isComposing) { event.preventDefault(); event.stopPropagation(); setAsking(false); refocus('remote-delete'); } }}>
      <span className="acct-confirm-question">{revealControls(t('remote.m.deleteQuestion', { name: connector.name }))}</span>
      <div className="ui-form-actions">
        <button autoFocus type="button" className="btn subtle small" data-testid="remote-delete-cancel" onClick={() => { setAsking(false); refocus('remote-delete'); }}>{t('remote.m.cancel')}</button>
        <button type="button" className="btn small danger" data-testid="remote-delete-yes" disabled={inert || del?.pending}
          onClick={() => { setAsking(false); remote.run(`delete:${id}`, { action: 'delete', id }); }}>{t('remote.m.delete')}</button>
      </div>
    </div>}
    {del?.error && <Note tone="error" text={del.error} onDismiss={() => remote.clear(`delete:${id}`)} />}
    {pair?.error && <Note tone="error" text={pair.error} onDismiss={() => remote.clear(`pair:${id}`)} />}
    {test && !test.pending && (test.error || test.message) && <Note tone={test.error ? 'error' : 'ok'} text={test.error ?? test.message ?? ''} onDismiss={() => remote.clear(`test:${id}`)} />}
    {connector.pairing && <PairingPanel connector={connector} prefix={type?.commandPrefix ?? '/'} remote={remote} inert={inert} />}
  </div>;
}

/** The pairing code with the command to send it (`/pair CODE`, or `!pair CODE` where the messenger keeps `/` for itself). */
function PairingPanel({ connector, prefix, remote, inert }: { connector: RemoteConnector; prefix: string; remote: RemoteChannels; inert: boolean }) {
  const t = useT();
  const pairing = connector.pairing!;
  const command = `${prefix}pair ${pairing.code}`;
  const now = useNow(true, 1000);
  const expires = Date.parse(pairing.expiresAt);
  const remaining = Number.isNaN(expires) ? undefined : expires - now;
  const expired = remaining !== undefined && remaining <= 0;
  const cancel = remote.reply(`cancelPairing:${connector.id}`);
  return <div className="remote-pairing" data-testid="remote-pairing" role="group" aria-label={t('remote.m.pairCode')}>
    <div className="remote-pair-head">
      <span className="remote-pair-label">{t('remote.m.pairCode')}</span>
      {!expired && remaining !== undefined && <span className="remote-pair-timer" data-testid="remote-pair-remaining">{t('remote.m.pairRemaining', { time: remainingText(remaining) })}</span>}
    </div>
    {expired
      ? <span className="hint warn" data-testid="remote-pair-expired">{t('remote.m.pairExpired')}</span>
      : <>
        <div className="remote-pair-line">
          <span className="remote-pair-code ui-mono" data-testid="remote-pair-code">{revealControls(pairing.code)}</span>
          <CopyButton text={command} label={t('remote.m.copyPair', { command })} testId="remote-pair-copy" />
        </div>
        <div className="remote-pair-foot">
          <span className="remote-pair-hint" data-testid="remote-pair-hint">{revealControls(t('remote.m.pairHint', { command }))}</span>
          <button type="button" className="btn subtle small" data-testid="remote-pair-cancel" disabled={inert || cancel?.pending}
            onClick={() => remote.run(`cancelPairing:${connector.id}`, { action: 'cancelPairing', id: connector.id })}>{t('remote.m.cancel')}</button>
        </div>
      </>}
    {expired && <button type="button" className="btn subtle small" data-testid="remote-pair-cancel" disabled={inert || cancel?.pending}
      onClick={() => remote.run(`cancelPairing:${connector.id}`, { action: 'cancelPairing', id: connector.id })}>{t('remote.m.cancel')}</button>}
    {cancel?.error && <Note tone="error" text={cancel.error} onDismiss={() => remote.clear(`cancelPairing:${connector.id}`)} />}
  </div>;
}

function AllowList({ connector, remote, inert, kind }: { connector: RemoteConnector; remote: RemoteChannels; inert: boolean; kind: 'users' | 'rooms' }) {
  const t = useT(); const locale = useLocale();
  const items = kind === 'users' ? connector.users.map(user => ({ id: user.id, name: user.name, at: user.pairedAt })) : connector.rooms.map(room => ({ id: room.id, name: room.name, at: room.addedAt }));
  const title = t(kind === 'users' ? 'remote.m.users' : 'remote.m.rooms');
  return <div className="remote-allow-block" data-testid={`remote-${kind}`}>
    <div className="remote-allow-head">
      <span className="remote-group-title">{title}</span>
      {items.length > 0 && <Badge>{items.length}</Badge>}
    </div>
    {items.length === 0
      ? <span className="remote-allow-empty">—</span>
      : <div className="remote-allow-list" role="list" aria-label={title}>
        {items.map(item => {
          const slot = `${kind}:${connector.id}:${item.id}`; const answer = remote.reply(slot); const name = item.name || item.id;
          return <div key={item.id} role="listitem" className="remote-allow-row" data-testid={`remote-${kind}-${item.id}`}>
            <div className="remote-allow-info" title={plainControls(item.id)}>
              <strong className="remote-name">{revealControls(name)}</strong>
              <span className="remote-allow-meta ui-mono">{plainControls(item.name ? item.id : '')}{item.at ? `${item.name ? ' · ' : ''}${new Date(item.at).toLocaleDateString(locale)}` : ''}</span>
              {answer?.error && <span className="ui-sub ui-err" role="alert">{revealControls(answer.error)}</span>}
            </div>
            <IconButton icon="trash" tone="danger" testId={`remote-remove-${kind}-${item.id}`} disabled={inert || answer?.pending}
              label={plainControls(t(kind === 'users' ? 'remote.m.removeUser' : 'remote.m.removeRoom', { name }))}
              onClick={() => remote.run(slot, kind === 'users' ? { action: 'removeUser', id: connector.id, user: item.id } : { action: 'removeRoom', id: connector.id, room: item.id })} />
          </div>;
        })}
      </div>}
  </div>;
}

const ACCESS: readonly RemoteAccess[] = ['ask', 'readOnly', 'mode'];

/** The `setRoutes` list: trimmed, empty optional parts as null, a route the page added without an id. */
function routesCommand(routes: readonly RemoteRoute[]): RemoteRoute[] {
  return routes.map(route => ({ ...(route.id ? { id: route.id } : {}), room: route.room.trim(), thread: route.thread?.trim() || null, label: route.label?.trim() || null, target: route.target, access: route.access }));
}

/** Routes, one labelled block each (fits a narrow tool window). The detail keeps the edited list and saves it from its save bar with `setRoutes`. */
function RoutesEditor({ state, connector, routes, onChange, disabled }: {
  state: RemoteState; connector: RemoteConnector; routes: readonly RemoteRoute[]; onChange: (routes: RemoteRoute[]) => void; disabled: boolean;
}) {
  const t = useT();
  const change = (index: number, patch: Partial<RemoteRoute>) => onChange(routes.map((route, at) => at === index ? { ...route, ...patch } : route));
  const listId = `remote-rooms-${connector.id}`;
  return <div className="ui-form remote-routes" data-testid="remote-routes">
    <div className="remote-allow-head">
      <span className="remote-group-title">{t('remote.m.routes')}</span>
      <button type="button" className="btn small subtle" data-testid="remote-route-add" disabled={disabled}
        onClick={() => onChange([...routes, { room: '', thread: null, label: null, target: { kind: 'main', id: null }, access: null }])}><Icon name="plus" size={12} />{t('remote.m.routeAdd')}</button>
    </div>
    <datalist id={listId}>{connector.rooms.map(room => <option key={room.id} value={room.id}>{plainControls(room.name ?? room.id)}</option>)}</datalist>
    {routes.map((route, index) => {
      const title = t('remote.m.route.title', { n: index + 1 });
      return <section className="remote-route" key={route.id ?? `new-${index}`} data-testid={`remote-route-${index}`} aria-label={title}>
        <div className="remote-route-head">
          <span className="remote-route-title">{title}{route.label ? <span className="hint"> · {plainControls(route.label)}</span> : null}</span>
          <IconButton icon="trash" tone="danger" label={t('remote.m.routeRemove')} testId={`remote-route-${index}-remove`} disabled={disabled}
            onClick={() => onChange(routes.filter((_, at) => at !== index))} />
        </div>
        <div className="ui-field-row">
          <Field label={t('remote.m.route.room')}>{id => <input id={id} type="text" className="ui-mono" list={listId} data-testid={`remote-route-${index}-room`}
            disabled={disabled} value={route.room} onChange={event => change(index, { room: event.target.value })} />}</Field>
          <Field label={t('remote.m.route.thread')}>{id => <input id={id} type="text" className="ui-mono" data-testid={`remote-route-${index}-thread`}
            disabled={disabled || !connector.capabilities.threads} value={route.thread ?? ''} onChange={event => change(index, { thread: event.target.value || null })} />}</Field>
        </div>
        <Field label={t('remote.m.route.label')}>{id => <input id={id} type="text" data-testid={`remote-route-${index}-label`}
          disabled={disabled} value={route.label ?? ''} onChange={event => change(index, { label: event.target.value || null })} />}</Field>
        <div className="ui-field-row">
          <Field label={t('remote.m.route.target')}>{id => <select id={id} data-testid={`remote-route-${index}-target`} disabled={disabled} value={targetKey(route.target)}
            onChange={event => change(index, { target: parseTargetKey(event.target.value) })}>
            <TargetOptions targets={state.targets} value={route.target} />
          </select>}</Field>
          <Field label={t('remote.m.route.access')}>{id => <select id={id} data-testid={`remote-route-${index}-access`} disabled={disabled} value={route.access ?? ''}
            onChange={event => change(index, { access: (event.target.value || null) as RemoteAccess | null })}>
            <option value="">{t('remote.m.route.accessDefault')}</option>
            {ACCESS.map(access => <option key={access} value={access}>{t(`remote.m.access.${access}`)}</option>)}
          </select>}</Field>
        </div>
      </section>;
    })}
  </div>;
}

function ActivitySection({ state, remote, inert }: { state: RemoteState; remote: RemoteChannels; inert: boolean }) {
  const t = useT();
  const titleId = useId();
  const [filter, setFilter] = useState('');
  const clear = remote.reply('clearActivity');
  const names = new Map(state.connectors.map(connector => [connector.id, connector.name]));
  const shown = useMemo(() => state.activity.filter(entry => !filter || entry.connector === filter).sort((a, b) => Date.parse(b.at) - Date.parse(a.at)), [state.activity, filter]);
  return <ViewSection sectionKey="remote-activity" className="setup-section remote-section" title={t('remote.m.activity')} headingId={titleId} aria-labelledby={titleId}
    data-testid="remote-activity" bodyClassName="ui-flush"
    status={shown.length}
    actions={<>
      <select className="remote-activity-filter" aria-label={t('remote.m.activityFilter')} data-testid="remote-activity-filter" value={filter} onChange={event => setFilter(event.target.value)}>
        <option value="">{t('remote.m.activityAll')}</option>
        {state.connectors.map(connector => <option key={connector.id} value={connector.id}>{plainControls(connector.name)}</option>)}
      </select>
      <button type="button" className="btn small subtle" data-testid="remote-activity-clear" disabled={inert || clear?.pending || state.activity.length === 0}
        onClick={() => remote.run('clearActivity', { action: 'clearActivity' })}>{t('remote.m.activityClear')}</button>
    </>}>
    {clear?.error && <div className="ui-form"><Note tone="error" text={clear.error} onDismiss={() => remote.clear('clearActivity')} /></div>}
    <ol className="remote-activity" data-testid="remote-activity-list">
      {shown.map((entry, index) => <ActivityRow key={`${entry.at}-${index}`} entry={entry} name={names.get(entry.connector) ?? entry.connector} />)}
    </ol>
  </ViewSection>;
}

const KINDS: Record<string, true> = { message: true, command: true, approval: true, pair: true, state: true, limit: true, stale: true, denied: true };

function ActivityRow({ entry, name }: { entry: RemoteActivity; name: string }) {
  const t = useT(); const locale = useLocale();
  const at = new Date(entry.at);
  const kind = Object.hasOwn(KINDS, entry.kind) ? t(`remote.m.kind.${entry.kind as 'message'}`) : entry.kind;
  const who = [entry.user, entry.room].filter(Boolean).join(' · ');
  return <li className={`remote-activity-row level-${entry.level}`} data-testid="remote-activity-row">
    <time className="remote-activity-time" dateTime={entry.at} title={Number.isNaN(at.getTime()) ? undefined : at.toLocaleString(locale)}>
      {Number.isNaN(at.getTime()) ? '' : at.toLocaleTimeString(locale, { hour: '2-digit', minute: '2-digit' })}</time>
    <Badge tone={entry.level === 'error' ? 'error' : entry.level === 'warn' ? 'warn' : 'neutral'}>{plainControls(kind)}</Badge>
    <span className="remote-activity-body">
      <span className="remote-activity-meta">{plainControls(who ? `${name} · ${who}` : name)}</span>
      {entry.text && <span className="remote-activity-text">{revealControls(entry.text)}</span>}
    </span>
  </li>;
}
