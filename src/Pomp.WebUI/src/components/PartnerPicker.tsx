import { roleTitle } from '../bundledDescriptions';
import { useEffect, useImperativeHandle, useLayoutEffect, useRef, useState, type KeyboardEvent, type RefObject } from 'react';
import type { SendResult } from '../limits';
import type { PageShortcuts, UiToHost } from '../protocol';
import type { CommandReply, ConversationPartner, ConversationTab, TabsState } from '../conversationProtocol';
import { useConversationCommands } from '../conversationCommands';
import { useT } from '../i18n';
import { useRoster } from '../teamsCache';
import { PickerPopover } from './ModelPickers';
import { matches } from './ui';
import { Icon } from './Icon';
import { ConfirmPopover } from './ConfirmPopover';
import { plainControls, revealControls } from './RevealControls';
import { useStatusReport } from '../statusBar';
import { matchesShortcut } from '../shortcuts';
import { sessionLabel } from '../sessionHistory';

const MAIN = 'main';
const partnerKey = (partner: ConversationPartner) => `${partner.kind}:${partner.id ?? ''}`;

export type TabSwitch = Omit<UiToHost['conversation/tab'], 'requestId'>;
export type OpenPartnerTab = (partner: ConversationPartner, defer: boolean) => SendResult;

/** Chat tabs have independent engines. An in-flight open takes time to initialize, but never waits for the current run to finish. */
export function PartnerPicker({ tabs, replies, sessionId, sessionTitles, disabled, activating, replaySessionId, lockedTitle, busy, openRef, shortcuts, input, onSwitch, onRefreshRoster }: {
  tabs: TabsState | null; replies: CommandReply[]; sessionId?: string;
  sessionTitles?: ReadonlyMap<string, { name?: string; title?: string }>;
  disabled: boolean; busy: boolean;
  /** Latest locally requested existing tab; null = Default, undefined = no activation in flight. */
  activating?: string | null;
  /** The switch is confirmed but its history is still arriving: navigation stays usable, mutations do not. */
  replaySessionId?: string;
  /** Why a switch is temporarily unavailable, for the tooltip. */
  lockedTitle?: string;
  /** Open (or switch to) an agent or team tab from elsewhere: the Agents tab or `/agent name`. */
  openRef: RefObject<OpenPartnerTab | null>;
  /** Tools > Options > Pomp > Shortcuts: the previous / next chat tab from anywhere in the chat. */
  shortcuts: Pick<PageShortcuts, 'previousChatTab' | 'nextChatTab'>;
  /** The message input: a chat-tab shortcut pressed while typing gives the focus back to it. */
  input: RefObject<HTMLElement | null>;
  /** Sends a conversation-changing tab command (the page waits for its `session/newResult`); false when it cannot go now. */
  onSwitch: (command: TabSwitch) => boolean;
  /** Asks the host to rescan agents and teams, so a role or team file created outside POMP shows up in the add list. */
  onRefreshRoster?: () => void;
}) {
  const t = useT(); const [open, setOpen] = useState(false);
  const [confirming, setConfirming] = useState<{ tab: ConversationTab; name: string }>();
  const [query, setQuery] = useState(''); useEffect(() => { if (!open) setQuery(''); }, [open]);
  const pending = useRef<ConversationPartner | undefined>(undefined);
  const root = useRef<HTMLDivElement>(null); const add = useRef<HTMLButtonElement>(null);
  const row = useRef<HTMLDivElement>(null);
  const tabButtons = useRef(new Map<string, HTMLButtonElement>());
  // Restore focus after the last switch, but never take it back from a field the user started typing in meanwhile.
  const focusAfter = useRef<'tab' | 'input' | undefined>(undefined);
  const { post, pending: closing, error } = useConversationCommands(replies, sessionId);
  const scoped = tabs && sessionId && tabs.sessionId === sessionId ? tabs : null;
  const partner = scoped?.partner ?? { kind: 'main' as const };
  const { source, roles, runnableTeams: teams, role, runnableTeam } = useRoster();
  const partnerLabel = ({ kind, id }: ConversationPartner) => kind === 'agent' ? roleTitle(role(id), t, id) : runnableTeam(id)?.title || id;
  // The current conversation is always a tab (also one whose tab was closed while it stayed open). Until the roster is known every tab
  // stays; afterwards a tab whose agent or team no longer exists is left out, unless it is the current one.
  const listed = tabs?.tabs ?? [];
  const current = listed.find(tab => tab.sessionId === sessionId) ??
    (scoped && sessionId && sessionId !== scoped.main && (partner.kind !== 'main' || scoped.main)
      ? { sessionId, partner, title: scoped.title } : undefined);
  const extras = listed.filter(tab => tab.partner.kind === 'main' || tab.isRunning || tab.waiting || !source || tab.sessionId === current?.sessionId
    || (tab.partner.kind === 'agent' ? role(tab.partner.id) : runnableTeam(tab.partner.id)));
  if (current && !listed.includes(current)) extras.push(current);
  const firstForPartner = new Map<string, ConversationTab>();
  const sharedPartner = new Set<string>();
  for (const tab of extras) {
    const id = partnerKey(tab.partner);
    if (firstForPartner.has(id)) sharedPartner.add(id); else firstForPartner.set(id, tab);
  }
  const tabDisplayTitle = (tab: ConversationTab, partnerName?: string): string | undefined => {
    const raw = tab.title?.trim();
    const own = raw && raw !== tab.sessionId && (!partnerName || raw !== `${partnerName} · ${tab.sessionId}`) ? raw : undefined;
    const entry = sessionTitles?.get(tab.sessionId);
    if (tab.partner.kind === 'main') return entry?.name || own || entry?.title;
    const cleanOwn = own && own !== partnerName && own !== tab.partner.id ? own : undefined;
    return entry?.name || cleanOwn || entry?.title;
  };
  const name = (tab: ConversationTab) => {
    if (tab.partner.kind === 'main') {
      const title = tabDisplayTitle(tab);
      return title ? sessionLabel(t, tab.sessionId, title) : t('session.untitled');
    }
    const label = partnerLabel(tab.partner) || '';
    if (!sharedPartner.has(partnerKey(tab.partner))) return label;
    const detail = tabDisplayTitle(tab, label);
    return `${label} · ${detail ? sessionLabel(t, tab.sessionId, detail) : tab.sessionId.slice(-8)}`;
  };
  const activeKey = current?.sessionId ?? MAIN;
  const keys = [MAIN, ...extras.map(tab => tab.sessionId)];
  const activationLocked = disabled || closing || (!sessionId && activating === undefined);
  const locked = activationLocked || activating !== undefined || !!replaySessionId;
  const pendingTab = activating === null ? MAIN : activating ?? (tabs?.pendingSessionId && tabs.pendingSessionId === tabs.main ? MAIN : tabs?.pendingSessionId);
  const pendingRow = pendingTab && pendingTab !== MAIN ? extras.find(tab => tab.sessionId === pendingTab) : undefined;
  const pendingPartner = activating === undefined ? tabs?.pendingPartner : undefined;
  const pendingName = pendingPartner ? pendingPartner.kind === 'main' ? t('partner.main')
    : partnerLabel(pendingPartner)
    : pendingRow ? name(pendingRow) : t('partner.main');

  useEffect(() => { if (locked) setOpen(false); }, [locked]);
  useEffect(() => { if (confirming && !extras.some(tab => tab.sessionId === confirming.tab.sessionId)) setConfirming(undefined); }, [confirming, extras]);
  useEffect(() => {
    if (!open) return;
    const outside = (event: PointerEvent) => { if (event.target instanceof Node && !root.current?.contains(event.target)) setOpen(false); };
    document.addEventListener('pointerdown', outside, true); return () => document.removeEventListener('pointerdown', outside, true);
  }, [open]);

  const switchTo = (command: TabSwitch, focus: 'tab' | 'input' = 'tab') => {
    const accepted = onSwitch(command);
    if (accepted) focusAfter.current = focus;
    return accepted;
  };
  const activate = (key: string, focus: 'tab' | 'input' = 'tab') => {
    pending.current = undefined;
    const command: TabSwitch = key === MAIN ? { action: 'activate' } : { action: 'activate', sessionId: key };
    // Even an apparently current tab can retarget a switch posted earlier in this same event loop.
    return key === activeKey && activating === undefined ? onSwitch(command) : switchTo(command, focus);
  };
  /** An agent or team: its open tab, else a new conversation with it (the host decides, so a tab is never opened twice). */
  const openPartner = (target: ConversationPartner) => {
    if (target.kind === 'main') return activate(MAIN, 'input');
    if (partnerKey(target) === partnerKey(partner)) return true;
    const key = partnerKey(target);
    const existing = !sharedPartner.has(key) && firstForPartner.get(key);
    return existing ? activate(existing.sessionId) : switchTo({ action: 'open', partner: target });
  };
  const scrollTab = (key: string) => {
    const strip = row.current; const tab = tabButtons.current.get(key)?.parentElement;
    if (!strip || !tab) return;
    const outer = strip.getBoundingClientRect(); const inner = tab.getBoundingClientRect();
    // The add button stays at the row's right edge: a tab is shown left of it, never under it.
    const right = outer.right - (add.current?.getBoundingClientRect().width ?? 0);
    if (inner.left < outer.left) strip.scrollLeft -= outer.left - inner.left;
    else if (inner.right > right) strip.scrollLeft += inner.right - right;
  };
  useLayoutEffect(() => {
    const target = focusAfter.current;
    if (locked || !target) return;
    focusAfter.current = undefined;
    const focused = document.activeElement;
    if (focused && focused !== document.body && !root.current?.contains(focused)) return;
    if (target === 'input') input.current?.focus({ preventScroll: true });
    else tabButtons.current.get(activeKey)?.focus({ preventScroll: true });
    scrollTab(activeKey);
  });
  const revealKey = activating !== undefined ? activating ?? MAIN : replaySessionId ? replaySessionId === tabs?.main ? MAIN : replaySessionId : activeKey;
  useLayoutEffect(() => { scrollTab(revealKey); }, [revealKey, keys.join('\n')]);
  useEffect(() => {
    const strip = row.current;
    if (!strip) return;
    const observer = new ResizeObserver(() => scrollTab(revealKey));
    observer.observe(strip); return () => observer.disconnect();
  }, [revealKey]);
  // A slash command needs the result now so a failed post keeps the draft. Other navigation can wait for an in-flight switch.
  useImperativeHandle(openRef, () => (target, defer) => {
    if (locked && !defer) return { ok: false, reason: 'busy' };
    pending.current = locked ? target : undefined;
    return locked || openPartner(target) ? { ok: true } : { ok: false, reason: 'notified' };
  });
  useEffect(() => {
    const target = pending.current;
    if (!target || locked) return;
    pending.current = undefined; openPartner(target);
  });
  const close = (tab: ConversationTab, label: string) => {
    if (locked) return;
    if (tab.sessionId === activeKey ? busy : tab.isRunning) { setConfirming({ tab, name: label }); setOpen(false); return; }
    closeConfirmed(tab);
  };
  const closeConfirmed = (tab: ConversationTab) => {
    if (locked || !extras.some(item => item.sessionId === tab.sessionId)) return;
    setConfirming(undefined);
    // Closing the current tab returns to the Default tab (a switch of conversation); another tab just goes.
    if (tab.sessionId === activeKey) switchTo({ action: 'close', sessionId: tab.sessionId });
    else if (post('conversation/tab', { action: 'close', sessionId: tab.sessionId })) tabButtons.current.get(activeKey)?.focus({ preventScroll: true });
  };
  const items = open ? [
    ...roles.map(role => ({ id: `agent:${role.name}`, label: roleTitle(role, t), groupKey: 'agents', group: t('partner.agents') })),
    ...teams.map(team => ({ id: `team:${team.id}`, label: team.title || team.id, groupKey: 'teams', group: t('partner.teams') })),
  ].filter(item => matches(query, item.label, item.id.slice(item.id.indexOf(':') + 1))).map(item => ({
    ...item, current: item.id === partnerKey(partner), hint: firstForPartner.has(item.id) ? t('partner.open') : undefined,
  })) : [];
  const arrows = (event: KeyboardEvent<HTMLDivElement>) => {
    if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key) || !(event.target instanceof HTMLElement) || event.target.getAttribute('role') !== 'tab') return;
    const buttons = [...(root.current?.querySelectorAll<HTMLButtonElement>('[role="tab"]') ?? [])];
    const index = buttons.indexOf(event.target as HTMLButtonElement);
    const next = event.key === 'Home' ? 0 : event.key === 'End' ? buttons.length - 1 : (index + (event.key === 'ArrowRight' ? 1 : -1) + buttons.length) % buttons.length;
    event.preventDefault(); buttons[next]?.focus(); scrollTab(keys[next]!);
  };
  // The previous / next chat tab from anywhere in the chat, also while typing; it wraps around. Not while another field (a search, a
  // rename, the terminal) has the keyboard, in a dialog, or while the chat page is not shown.
  useEffect(() => {
    const onKeyDown = (event: globalThis.KeyboardEvent): void => {
      const step = matchesShortcut(event, shortcuts.previousChatTab) ? -1 : matchesShortcut(event, shortcuts.nextChatTab) ? 1 : 0;
      if (step === 0 || event.defaultPrevented || root.current?.closest('[hidden], [inert]') || document.querySelector('.overlay .dialog')) return;
      const target = event.target;
      if (target instanceof Element && target !== input.current && target.closest('input, textarea, select, [contenteditable]:not([contenteditable="false"]), [role="textbox"], .xterm')) return;
      event.preventDefault();
      if (activationLocked || keys.length < 2) return;
      activate(keys[(keys.indexOf(revealKey) + step + keys.length) % keys.length]!, root.current?.contains(document.activeElement) ? 'tab' : 'input');
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  });

  // Notices of the tab strip (a failed close, the team's restarted members) go to the VS status bar, not as text inside the tab row.
  useStatusReport(error);
  useStatusReport(scoped?.message, 'info');
  return <div className="partner-picker" ref={root} data-testid="partner-tabs" onKeyDown={event => {
    if (!event.defaultPrevented && event.key === 'Escape' && open && !event.nativeEvent.isComposing && event.keyCode !== 229) { event.preventDefault(); event.stopPropagation(); setOpen(false); add.current?.focus(); }
  }}>
    <div className="partner-tabs" ref={row} role="tablist" aria-label={t('partner.label')} onKeyDown={arrows}>
      {keys.map((key, index) => {
        const tab = extras[index - 1];
        const label = tab ? name(tab) : t('partner.main'); const active = key === revealKey;
        // Work or a question in a tab that is not on screen (a message sent to it from another tab, or its own run): waiting outranks running.
        const mark = active ? undefined : (tab ? tab.waiting : scoped?.mainWaiting) ? 'waiting' as const : (tab ? tab.isRunning : scoped?.mainRunning) ? 'running' as const : undefined;
        const markText = mark ? t(mark === 'waiting' ? 'partner.tabWaiting' : 'partner.tabRunning') : '';
        const testKey = !tab ? MAIN : tab.partner.kind === 'main' || firstForPartner.get(partnerKey(tab.partner)) !== tab ? key : partnerKey(tab.partner);
        // A disabled button shows no tooltip in every browser: the tab itself says why it cannot be chosen now.
        const title = activationLocked && !active && lockedTitle ? lockedTitle : plainControls(`${t('partner.label')}: ${label}${markText ? ` · ${markText}` : ''}`);
        return <div key={key} className={`partner-tab${active ? ' active' : ''}${pendingTab === key ? ' pending' : ''}`} data-testid={`partner-tab-${testKey}`} data-session-id={tab?.sessionId ?? tabs?.main} title={title}>
          <button ref={button => { if (button) tabButtons.current.set(key, button); else tabButtons.current.delete(key); }} type="button" role="tab" className="partner-tab-main" aria-selected={active} aria-busy={pendingTab === key || undefined} tabIndex={active ? 0 : -1} disabled={activationLocked && !active}
            title={title} onClick={() => { if (!activationLocked) activate(key); }} onFocus={() => scrollTab(key)}>
            {pendingTab === key ? <span className="spinner" aria-hidden="true" /> : <Icon name={!tab || tab.partner.kind === 'main' ? 'chat' : tab.partner.kind === 'team' ? 'users' : 'user'} size={12} />}<span className="partner-tab-text">{revealControls(label)}</span>
            {mark && <span className={`partner-tab-dot ${mark}`} data-testid={`partner-tab-dot-${testKey}`} data-mark={mark} role="img" aria-label={markText} />}
          </button>
          {tab && <button type="button" className="partner-tab-close" data-testid={`partner-close-${testKey}`} disabled={locked}
            title={plainControls(t('partner.close', { name: label }))} aria-label={plainControls(t('partner.close', { name: label }))} onClick={() => close(tab, label)}><Icon name="x" size={10} /></button>}
        </div>;
      })}
      <button ref={add} type="button" className="partner-tab-add" data-testid="partner-chip" disabled={locked} title={locked && lockedTitle ? lockedTitle : t('partner.add')} aria-label={t('partner.add')}
        aria-expanded={open} aria-haspopup="listbox" onClick={() => { if (!open) onRefreshRoster?.(); setOpen(!open); }}><Icon name="plus" size={12} /></button>
    </div>
    {activating !== undefined ? <span className="sr-only" role="status" data-testid="partner-pending">{t('partner.locked')}: {pendingName}</span>
      : tabs?.pendingAction && <span className="partner-pending" role="status" data-testid="partner-pending">
        {tabs.pendingAction === 'new' ? t('partner.pendingNew') : t('partner.pending', { name: pendingName || t('partner.main') })}
      </span>}
    {confirming && <ConfirmPopover anchorRef={root} testId="partner-close-confirm" className="partner-close-confirm"
      label={t('partner.close', { name: confirming.name })} question={t('partner.closeRunningQuestion', { name: confirming.name })}
      cancelLabel={t('session.cancel')} confirmLabel={t('partner.closeRunning')}
      cancelTestId="partner-close-cancel" confirmTestId="partner-close-accept" confirmDisabled={locked}
      onCancel={() => { setConfirming(undefined); tabButtons.current.get(confirming.tab.sessionId)?.focus(); }}
      onConfirm={() => closeConfirmed(confirming.tab)} />}
    {open && <PickerPopover placement="inline" anchorRef={root} id="partner-picker" testId="partner-popover" label={t('partner.add')} items={items}
      search={roles.length + teams.length > 10 ? { value: query, onChange: setQuery, placeholder: t('ui.search'), label: t('ui.search') } : undefined}
      onEscape={() => { setOpen(false); add.current?.focus(); }} onChoose={item => {
        const colon = item.id.indexOf(':');
        if (openPartner({ kind: item.id.slice(0, colon) as 'agent' | 'team', id: item.id.slice(colon + 1) })) setOpen(false);
      }} />}
  </div>;
}
