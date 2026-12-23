import { useEffect, useRef, useState, type KeyboardEvent } from 'react';
import { useT } from '../i18n';
import { send, WORKSPACE_TRUST_REQUIRED, type BridgeStatePayload, type EngineInfo } from '../protocol';
import { engineSummary } from './EngineNotice';
import { Icon, type IconName } from './Icon';
import { plainControls } from './RevealControls';
import { useKnowledgeUpdate } from './tools/KnowledgeUpdateDialog';
import type { TabBadges } from '../tabBadges';

export type ShellTab = 'chat' | 'work' | 'agents' | 'tools' | 'remote' | 'history' | 'accounts';
const tabs: { id: ShellTab; icon: IconName }[] = [
  { id: 'chat', icon: 'chat' }, { id: 'work', icon: 'work' }, { id: 'agents', icon: 'users' }, { id: 'tools', icon: 'tool' }, { id: 'remote', icon: 'remote' },
  { id: 'history', icon: 'history' }, { id: 'accounts', icon: 'user' },
];

/** Accounts and Remote can provide a model; trusted knowledge storage does not require one. */
export const availableWhileRequired = (tab: ShellTab, knowledgeHost: boolean): boolean =>
  tab === 'accounts' || tab === 'remote' || (tab === 'tools' && knowledgeHost);

/**
 * `badges`: the red counts of unseen items on Chat, Work, Agents, Tools and Remote (zero for the tab on screen); `accountAttention`: a red
 * dot while an account needs the user, not on the Accounts tab itself. The mark sits on the icon's corner and takes no room, so the row
 * never shifts or wraps (docs/screen-guide.md "탭 막대").
 */
export function TabBar({ active, onChange, bridge, required, knowledgeHost, badges, accountAttention, restartReasons = [], inert, engine = null }: {
  active: ShellTab; onChange: (tab: ShellTab, byKeys?: boolean) => void; bridge: BridgeStatePayload; required: boolean; knowledgeHost: boolean;
  badges: TabBadges; accountAttention: boolean; restartReasons?: readonly string[]; inert: boolean; engine?: EngineInfo | null;
}) {
  const t = useT();
  const updates = useKnowledgeUpdate();
  const root = useRef<HTMLDivElement>(null);
  const more = useRef<HTMLButtonElement>(null);
  const [menu, setMenu] = useState(false);
  const close = () => { setMenu(false); more.current?.focus(); };
  useEffect(() => {
    if (!menu) return;
    const pointer = (event: PointerEvent) => { if (event.target instanceof Node && !root.current?.contains(event.target)) setMenu(false); };
    document.addEventListener('pointerdown', pointer, true);
    return () => document.removeEventListener('pointerdown', pointer, true);
  }, [menu]);
  useEffect(() => { if (inert) setMenu(false); }, [inert]);
  const keys = (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.nativeEvent.isComposing || event.keyCode === 229) return;
    const target = event.target as HTMLElement;
    if (target.getAttribute('role') !== 'tab' || !['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return;
    event.preventDefault();
    const enabled = tabs.filter(tab => !required || availableWhileRequired(tab.id, knowledgeHost));
    const index = enabled.findIndex(tab => tab.id === target.dataset.tab);
    const next = event.key === 'Home' ? enabled[0]! : event.key === 'End' ? enabled.at(-1)! : enabled[(index + (event.key === 'ArrowRight' ? 1 : -1) + enabled.length) % enabled.length]!;
    onChange(next.id, true); root.current?.querySelector<HTMLButtonElement>(`[data-tab="${next.id}"]`)?.focus();
  };
  const engineLine = engine ? engineSummary(t, engine) : null;
  const status = required ? t('bridge.setupRequired') : bridge.state === 'failed' && bridge.reason === WORKSPACE_TRUST_REQUIRED ? t('bridge.trustRequired') : t(`bridge.${bridge.state}`);
  const reconnect = !required && bridge.state === 'failed' && bridge.reason !== WORKSPACE_TRUST_REQUIRED;
  const updateCount = updates && !updates.visible ? updates.pendingCount : 0;
  const updateShown = updateCount > 99 ? '99+' : String(updateCount);
  const updateItemsText = updates?.pendingLabels.length ? updates.pendingLabels.join(', ') : '';
  const restartCount = restartReasons.length;
  const restartShown = restartCount > 99 ? '99+' : String(restartCount);
  const restartItemsText = restartReasons.join(', ');
  const moreCount = updateCount + restartCount;
  const moreShown = moreCount > 99 ? '99+' : String(moreCount);
  const moreTitle = t('tab.more');
  const restartTitle = restartCount > 0
    ? (restartItemsText
      ? t('tab.moreRestartList', { label: t('setup.restart'), count: restartShown, items: restartItemsText })
      : t('tab.moreRestart', { label: t('setup.restart'), count: restartShown }))
    : undefined;
  return <div className="tabbar" ref={root} inert={inert || undefined}>
    <div className="shell-tabs" role="tablist" aria-label="POMP" onKeyDown={keys}>
      {tabs.map(tab => {
        const label = t(`tab.${tab.id}`);
        const disabled = required && !availableWhileRequired(tab.id, knowledgeHost);
        const count = tab.id === 'chat' ? badges.chat
          : tab.id === 'work' ? badges.work
          : tab.id === 'agents' ? badges.agents
          : tab.id === 'tools' ? badges.tools
          : tab.id === 'remote' ? badges.remote
          : 0;
        const dot = tab.id === 'accounts' && active !== 'accounts' && accountAttention;
        const shown = count > 99 ? '99+' : String(count);
        const name = count > 0 ? t('tab.unseen', { label, count: shown }) : dot ? t('tab.attention', { label }) : label;
        return <button key={tab.id} id={`tab-${tab.id}`} data-tab={tab.id} data-testid={`tab-${tab.id}`} type="button" role="tab"
          aria-selected={active === tab.id} aria-controls={`page-${tab.id}`} tabIndex={active === tab.id ? 0 : -1}
          className="shell-tab" disabled={disabled} title={name} aria-label={name} onClick={() => onChange(tab.id)}>
          <span className="tab-icon"><Icon name={tab.icon} size={13} />
            {count > 0 ? <span className="tab-count" data-testid={`${tab.id}-badge`} aria-hidden="true">{shown}</span>
              : dot && <span className="tab-dot" data-testid={`${tab.id}-attention`} aria-hidden="true" />}</span>
          <span className="tab-label">{label}</span>
        </button>;
      })}
    </div>
    <div className="tab-actions">
      {reconnect
        ? <button className="icon-btn state-failed" type="button" data-testid="connection-dot" title={`${status} · ${t('tab.reconnect')}`} aria-label={`${status} · ${t('tab.reconnect')}`} onClick={() => { updates?.rearm(); send('bridge/restart', {}); }}><span className="dot" /></button>
        : <span className={`connection-state state-${required ? 'setup' : bridge.state}`} data-testid="connection-dot" role="img" title={status} aria-label={status}><span className="dot" /></span>}
      <button ref={more} className="icon-btn" type="button" data-testid="shell-more" title={moreTitle} aria-label={moreTitle} aria-haspopup="menu" aria-expanded={menu} onClick={() => setMenu(!menu)}>
        <span className="tab-icon"><Icon name="more" />
          {moreCount > 0 && <span className="tab-count" data-testid="shell-more-badge" aria-hidden="true">{moreShown}</span>}
        </span>
      </button>
      <button className="icon-btn" type="button" data-testid="settings" title={t('status.settings')} aria-label={t('status.settings')} onClick={() => send('settings/open', {})}><Icon name="settings" /></button>
    </div>
    {menu && <div className="shell-menu" role="menu" data-testid="shell-menu" onKeyDown={event => {
      if (event.nativeEvent.isComposing || event.keyCode === 229) return;
      if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); close(); }
      if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
        event.preventDefault(); const items = [...event.currentTarget.querySelectorAll<HTMLButtonElement>('button')];
        const index = items.indexOf(document.activeElement as HTMLButtonElement); items[(index + (event.key === 'ArrowDown' ? 1 : -1) + items.length) % items.length]?.focus();
      }
    }}>
      <button autoFocus type="button" role="menuitem" onClick={() => { send('log/open', {}); close(); }}><span>{t('banner.showLog')}</span></button>
      {updateCount > 0 && <button type="button" role="menuitem" data-testid="shell-menu-update"
        title={updateItemsText || undefined}
        aria-label={updateItemsText ? t('tab.moreUpdateList', { label: t('knowledge.update'), count: updateShown, items: updateItemsText }) : t('tab.moreUpdate', { label: t('knowledge.update'), count: updateShown })}
        onClick={() => { setMenu(false); updates?.open(more.current, updates.planId); }}>
        <span>{t('knowledge.update')}</span>
        <span className="work-chip-unseen" data-testid="shell-menu-update-badge" aria-hidden="true">{updateShown}</span>
      </button>}
      <button type="button" role="menuitem" data-testid="shell-menu-restart"
        title={restartTitle}
        aria-label={restartTitle}
        onClick={() => { updates?.rearm(); send('bridge/restart', {}); close(); }}>
        <span>{t('setup.restart')}</span>
        {restartCount > 0 && <span className="work-chip-unseen" data-testid="shell-menu-restart-badge" aria-hidden="true">{restartShown}</span>}
      </button>
      {engine && engineLine && <div className={`shell-menu-info${engine.verified ? '' : ' unverified'}`} role="none" data-testid="engine-info" title={engine.path ? plainControls(engine.path) : undefined}>{engineLine}</div>}
    </div>}
  </div>;
}
