import { roleTitle } from '../bundledDescriptions';
import { useEffect, useImperativeHandle, useLayoutEffect, useRef, useState, type KeyboardEvent, type PointerEvent as ReactPointerEvent, type RefObject } from 'react';
import type { SendResult } from '../limits';
import type { PageShortcuts, UiToHost } from '../protocol';
import type { CommandReply, ConversationPartner, ConversationTab, TabsState } from '../conversationProtocol';
import { useConversationCommands } from '../conversationCommands';
import { useT } from '../i18n';
import { messengerGlyph } from '../remoteChannels';
import { useRoster } from '../teamsCache';
import { PickerPopover } from './ModelPickers';
import { DestinationAvatar } from './AgentsTables';
import { matches } from './ui';
import { Icon } from './Icon';
import { ConfirmPopover } from './ConfirmPopover';
import { plainControls, revealControls } from './RevealControls';
import { useStatusReport } from '../statusBar';
import { matchesShortcut } from '../shortcuts';
import { sessionLabel } from '../sessionHistory';

type Partner = { kind: 'agent' | 'team'; id: string };
type Tab = ConversationTab & { partner: Partner };
const named = (partner: ConversationPartner): partner is Partner => (partner.kind === 'agent' || partner.kind === 'team') && !!partner.id;
const partnerKey = (partner: Partner) => `${partner.kind}:${partner.id}`;

export type TabSwitch = Omit<UiToHost['conversation/tab'], 'requestId'>;
export type OpenPartnerTab = (partner: ConversationPartner, defer: boolean) => SendResult;

/** Chat tabs have independent engines. An in-flight open takes time to initialize, but never waits for the current run to finish. */
export function PartnerPicker({ tabs, replies, sessionId, sessionTitles, disabled, activating, replaySessionId, lockedTitle, busy, openRef, shortcuts, input, onSwitch, onRefreshRoster, onCreateRole }: {
  tabs: TabsState | null; replies: CommandReply[]; sessionId?: string;
  sessionTitles?: ReadonlyMap<string, { name?: string; title?: string }>;
  disabled: boolean; busy: boolean;
  /** Latest locally requested existing tab, undefined when no activation is in flight. */
  activating?: string;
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
  onCreateRole: () => void;
}) {
  const t = useT(); const [open, setOpen] = useState(false);
  const [confirming, setConfirming] = useState<{ tab: Tab; name: string; bgCount: number }>();
  const [draggingId, setDraggingId] = useState<string | null>(null);
  const [dropTarget, setDropTarget] = useState<{ id: string; after: boolean } | null>(null);
  const suppressClick = useRef(false);
  const cancelDrag = useRef<(() => void) | null>(null);
  const [query, setQuery] = useState(''); useEffect(() => { if (!open) setQuery(''); }, [open]);
  const pending = useRef<ConversationPartner | undefined>(undefined);
  const root = useRef<HTMLDivElement>(null); const add = useRef<HTMLButtonElement>(null);
  const row = useRef<HTMLDivElement>(null);
  const tabButtons = useRef(new Map<string, HTMLButtonElement>());
  // Restore focus after the last switch, but never take it back from a field the user started typing in meanwhile.
  const focusAfter = useRef<'tab' | 'input' | undefined>(undefined);
  const { post, pending: closing, error } = useConversationCommands(replies, sessionId);
  const scoped = tabs && sessionId && tabs.sessionId === sessionId ? tabs : null;
  const { source, roles, runnableTeams: teams, role, runnableTeam } = useRoster();
  const partnerLabel = ({ kind, id }: Partner) => kind === 'agent' ? roleTitle(role(id), t, id) : runnableTeam(id)?.title || id;
  // The host owns session identity, including restored history. Never invent a tab for an empty workspace.
  const listed = tabs?.tabs.filter((tab): tab is Tab => named(tab.partner) && (!source || tab.isRunning || tab.waiting ||
    (tab.partner.kind === 'agent' ? !!role(tab.partner.id) || !!source.rolesHidden : !!runnableTeam(tab.partner.id) || !!source.teamsHidden))) ?? [];
  const activeKey = sessionId ?? tabs?.sessionId ?? '';
  const current = listed.find(tab => tab.sessionId === activeKey);
  const currentPartner = current && partnerKey(current.partner);
  const firstForPartner = new Map<string, Tab>();
  const sharedPartner = new Set<string>();
  for (const tab of listed) {
    const id = partnerKey(tab.partner);
    if (firstForPartner.has(id)) sharedPartner.add(id); else firstForPartner.set(id, tab);
  }
  const bgByPartner = new Map<string, { waiting: number; done: number; running: number }>();
  for (const bg of tabs?.backgroundSessions ?? []) {
    if (!named(bg.partner)) continue;
    const key = partnerKey(bg.partner);
    const agg = bgByPartner.get(key) ?? { waiting: 0, done: 0, running: 0 };
    if (bg.waiting) agg.waiting++;
    else if (bg.isRunning) agg.running++;
    else if (bg.completedUnseen) agg.done++;
    bgByPartner.set(key, agg);
  }
  // Tabs are named by their agent/team (never raw first-prompt sentences or session UUIDs).
  // Only an explicit user/automation/remote name is used as a qualifier when multiple tabs share a partner.
  const explicitTabName = (tab: Tab, partnerName?: string): string | undefined => {
    const raw = tab.title?.trim();
    const own = raw && raw !== tab.sessionId && (!partnerName || raw !== `${partnerName} · ${tab.sessionId}`) ? raw : undefined;
    const entry = sessionTitles?.get(tab.sessionId);
    const cleanOwn = own && own !== partnerName && own !== tab.partner.id ? own : undefined;
    return entry?.name || cleanOwn;
  };
  const unnamedCounts = new Map<string, number>();
  const keys = listed.map(tab => tab.sessionId);
  const activationLocked = disabled || closing;
  const locked = activationLocked || activating !== undefined || !!replaySessionId;
  const pendingTab = activating ?? tabs?.pendingSessionId;
  const pendingPartner = activating === undefined ? tabs?.pendingPartner : undefined;
  let pendingName = pendingPartner && named(pendingPartner) ? partnerLabel(pendingPartner) : undefined;
  const labels = listed.map(tab => {
    const label = partnerLabel(tab.partner);
    const key = partnerKey(tab.partner);
    let display = label;
    if (tab.remote) display = sessionLabel(t, tab.sessionId, explicitTabName(tab) || tab.remote.label || label);
    else if (sharedPartner.has(key)) {
      const explicit = explicitTabName(tab, label);
      if (explicit) display = `${label} · ${sessionLabel(t, tab.sessionId, explicit)}`;
      else {
        const ordinal = (unnamedCounts.get(key) ?? 0) + 1;
        unnamedCounts.set(key, ordinal);
        if (ordinal > 1) display = `${label} (${ordinal})`;
      }
    }
    if (pendingTab === tab.sessionId) pendingName ??= display;
    return display;
  });
  const createRole = !!source && !roles.length && !teams.length;
  const addLabel = createRole ? t('agents.newRole') : t('partner.add');

  useEffect(() => { if (locked || createRole) setOpen(false); }, [locked, createRole]);
  useEffect(() => {
    if (confirming && (keys.length <= 1 || !keys.includes(confirming.tab.sessionId))) setConfirming(undefined);
  }, [confirming, keys]);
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
    setConfirming(undefined);
    const command: TabSwitch = { action: 'activate', sessionId: key };
    // Even an apparently current tab can retarget a switch posted earlier in this same event loop.
    return key === activeKey && activating === undefined ? onSwitch(command) : switchTo(command, focus);
  };
  /** An agent or team: its open tab, else a new conversation with it (the host decides, so a tab is never opened twice). */
  const openPartner = (target: ConversationPartner) => {
    setConfirming(undefined);
    if (!named(target)) return false;
    const key = partnerKey(target);
    if (key === currentPartner) return true;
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
  const revealKey = activating ?? replaySessionId ?? activeKey;
  const prevReveal = useRef<{ key: string; count: number } | null>(null);
  useLayoutEffect(() => {
    const prev = prevReveal.current;
    prevReveal.current = { key: revealKey, count: keys.length };
    if (!prev || prev.key !== revealKey || keys.length > prev.count) scrollTab(revealKey);
  }, [revealKey, keys.length]);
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
  const close = (tab: Tab, label: string) => {
    if (locked || keys.length <= 1) return;
    const running = tab.sessionId === activeKey ? busy : tab.isRunning;
    const key = partnerKey(tab.partner);
    const isPrimary = !tab.remote && firstForPartner.get(key) === tab;
    const bgAgg = isPrimary ? bgByPartner.get(key) : undefined;
    const bgCount = bgAgg ? bgAgg.waiting + bgAgg.running : 0;
    if (running || bgCount > 0) { setConfirming({ tab, name: label, bgCount }); setOpen(false); return; }
    closeConfirmed(tab);
  };
  const closeConfirmed = (tab: Tab) => {
    if (locked || keys.length <= 1 || !keys.includes(tab.sessionId)) return;
    setConfirming(undefined);
    const isActive = tab.sessionId === activeKey;
    const payload: TabSwitch = { action: 'close', sessionId: tab.sessionId, ...(isActive ? { switching: true } : {}) };
    // Closing the current tab switches to a remaining neighbor; another tab closes in place without moving scroll.
    if (isActive) switchTo(payload);
    else {
      const keyboardClose = document.activeElement instanceof HTMLElement && document.activeElement.matches(':focus-visible');
      if (post('conversation/tab', payload) && keyboardClose) {
        const index = keys.indexOf(tab.sessionId);
        const neighbor = keys[index + 1] ?? keys[index - 1];
        if (neighbor) tabButtons.current.get(neighbor)?.focus({ preventScroll: true });
      }
    }
  };
  const items = open ? [
    ...roles.map(role => ({ id: `agent:${role.name}`, label: roleTitle(role, t), groupKey: 'agents', group: t('partner.agents'), icon: <DestinationAvatar kind="agent" id={role.name} size={16} decorativeInitial /> })),
    ...teams.map(team => ({ id: `team:${team.id}`, label: team.title || team.id, groupKey: 'teams', group: t('partner.teams'), icon: <DestinationAvatar kind="team" id={team.id} size={16} decorativeInitial /> })),
  ].filter(item => matches(query, item.label, item.id.slice(item.id.indexOf(':') + 1))).map(item => ({
    ...item, current: item.id === currentPartner, hint: firstForPartner.has(item.id) ? t('partner.open') : undefined,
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

  const canReorder = !locked && keys.length > 1;
  useEffect(() => { if (!canReorder) cancelDrag.current?.(); }, [canReorder]);
  useEffect(() => () => { cancelDrag.current?.(); }, []);
  const commitReorder = (sourceId: string, targetId: string, after: boolean) => {
    if (!canReorder || sourceId === targetId) return;
    const from = keys.indexOf(sourceId);
    const to = keys.indexOf(targetId);
    if (from < 0 || to < 0) return;
    const nextIndex = (from < to ? to - 1 : to) + (after ? 1 : 0);
    if (nextIndex === from) return;
    post('conversation/tab', { action: 'reorder', sessionId: sourceId, targetSessionId: targetId, after });
  };
  const startTabDrag = (sourceId: string, event: ReactPointerEvent<HTMLDivElement>) => {
    if (!canReorder || event.button !== 0) return;
    if (event.target instanceof Element && event.target.closest('.partner-tab-close')) return;
    cancelDrag.current?.();
    const startX = event.clientX;
    const startY = event.clientY;
    let active = false;
    let currentDrop: { id: string; after: boolean } | null = null;
    const prevSelect = document.body.style.userSelect;
    const prevCursor = document.body.style.cursor;

    const findDrop = (clientX: number): { id: string; after: boolean } | null => {
      const strip = row.current;
      if (!strip) return null;
      const tabEls = Array.from(strip.querySelectorAll<HTMLElement>('.partner-tab[data-session-id]'));
      if (tabEls.length < 2) return null;
      const first = tabEls[0]!;
      const last = tabEls[tabEls.length - 1]!;
      const firstRect = first.getBoundingClientRect();
      const lastRect = last.getBoundingClientRect();
      let chosen: { id: string; after: boolean } | null = null;
      if (clientX <= firstRect.left + firstRect.width / 2) {
        chosen = { id: first.dataset.sessionId!, after: false };
      } else if (clientX >= lastRect.left + lastRect.width / 2) {
        chosen = { id: last.dataset.sessionId!, after: true };
      } else {
        for (const el of tabEls) {
          const rect = el.getBoundingClientRect();
          if (clientX <= rect.right) {
            chosen = { id: el.dataset.sessionId!, after: clientX >= rect.left + rect.width / 2 };
            break;
          }
        }
      }
      if (!chosen || chosen.id === sourceId) return null;
      return chosen;
    };

    const cleanup = () => {
      window.removeEventListener('pointermove', onMove, true);
      window.removeEventListener('pointerup', onUp, true);
      window.removeEventListener('pointercancel', onCancel, true);
      window.removeEventListener('keydown', onKeyDown, true);
      if (active) {
        document.body.style.userSelect = prevSelect;
        document.body.style.cursor = prevCursor;
      }
      cancelDrag.current = null;
      setDraggingId(null);
      setDropTarget(null);
    };

    const onMove = (moveEvent: PointerEvent) => {
      if (!active) {
        if (Math.hypot(moveEvent.clientX - startX, moveEvent.clientY - startY) < 5) return;
        active = true;
        suppressClick.current = true;
        document.body.style.userSelect = 'none';
        document.body.style.cursor = 'grabbing';
        setDraggingId(sourceId);
        setOpen(false);
        setConfirming(undefined);
      }
      const strip = row.current;
      if (strip) {
        const rect = strip.getBoundingClientRect();
        if (moveEvent.clientX < rect.left + 24) strip.scrollLeft -= 12;
        else if (moveEvent.clientX > rect.right - 36) strip.scrollLeft += 12;
      }
      const next = findDrop(moveEvent.clientX);
      if (next?.id !== currentDrop?.id || next?.after !== currentDrop?.after) {
        currentDrop = next;
        setDropTarget(next);
      }
    };

    const onUp = (upEvent: PointerEvent) => {
      const wasActive = active;
      const target = wasActive ? (findDrop(upEvent.clientX) ?? currentDrop) : null;
      cleanup();
      if (wasActive) {
        window.setTimeout(() => { suppressClick.current = false; }, 0);
        if (target) commitReorder(sourceId, target.id, target.after);
      }
    };

    const onCancel = () => {
      const wasActive = active;
      cleanup();
      if (wasActive) window.setTimeout(() => { suppressClick.current = false; }, 0);
    };

    const onKeyDown = (keyEvent: globalThis.KeyboardEvent) => {
      if (keyEvent.key === 'Escape') {
        keyEvent.preventDefault();
        onCancel();
      }
    };

    cancelDrag.current = onCancel;
    window.addEventListener('pointermove', onMove, true);
    window.addEventListener('pointerup', onUp, true);
    window.addEventListener('pointercancel', onCancel, true);
    window.addEventListener('keydown', onKeyDown, true);
  };

  // Notices of the tab strip (a failed close, the team's restarted members) go to the VS status bar, not as text inside the tab row.
  useStatusReport(error);
  useStatusReport(scoped?.message, 'info');
  return <div className="partner-picker" ref={root} data-testid="partner-tabs" onKeyDown={event => {
    if (!event.defaultPrevented && event.key === 'Escape' && open && !event.nativeEvent.isComposing && event.keyCode !== 229) { event.preventDefault(); event.stopPropagation(); setOpen(false); add.current?.focus(); }
  }}>
    <div className="partner-tabs" ref={row} role="tablist" aria-label={t('partner.label')} onKeyDown={arrows}>
      {listed.map((tab, index) => {
        const key = tab.sessionId;
        const label = labels[index]!; const active = key === revealKey;
        const pKey = partnerKey(tab.partner);
        const bgAgg = !tab.remote && firstForPartner.get(pKey) === tab ? bgByPartner.get(pKey) : undefined;
        // Work or a question in a tab that is not on screen (a message sent to it from another tab, its own run, or its hidden background sessions): waiting > unseen done > running.
        const mark = active ? undefined
          : (tab.waiting || (bgAgg?.waiting ?? 0) > 0) ? 'waiting' as const
          : (bgAgg?.done ?? 0) > 0 ? 'done' as const
          : (tab.isRunning || (bgAgg?.running ?? 0) > 0) ? 'running' as const
          : undefined;
        const markText = mark ? t(mark === 'waiting' ? 'partner.tabWaiting' : mark === 'done' ? 'partner.tabDone' : 'partner.tabRunning') : '';
        const testKey = firstForPartner.get(partnerKey(tab.partner)) === tab ? partnerKey(tab.partner) : key;
        // A conversation mapped to a messenger (docs/remote-channels.md "탭 배지"): a compact glyph of its type, its label in the tooltip.
        const remoteText = tab.remote ? t('remote.m.badge', { label: tab.remote.label }) : '';
        // A disabled button shows no tooltip in every browser: the tab itself says why it cannot be chosen now.
        const title = activationLocked && !active && lockedTitle ? lockedTitle : plainControls(`${t('partner.label')}: ${label}${remoteText ? ` · ${remoteText}` : ''}${markText ? ` · ${markText}` : ''}`);
        const closable = keys.length > 1;
        const dropClass = dropTarget?.id === key ? (dropTarget.after ? ' drop-after' : ' drop-before') : '';
        return <div key={key} className={`partner-tab${active ? ' active' : ''}${pendingTab === key ? ' pending' : ''}${closable ? '' : ' unclosable'}${draggingId === key ? ' dragging' : ''}${dropClass}`}
          data-testid={`partner-tab-${testKey}`} data-session-id={key} title={title}
          onPointerDown={event => startTabDrag(key, event)}>
          <button ref={button => { if (button) tabButtons.current.set(key, button); else tabButtons.current.delete(key); }} type="button" role="tab" className="partner-tab-main" aria-selected={active} aria-busy={pendingTab === key || undefined} tabIndex={active ? 0 : -1} disabled={activationLocked && !active}
            title={title} onClick={() => { if (suppressClick.current) { suppressClick.current = false; return; } if (!activationLocked) activate(key); }} onFocus={() => scrollTab(key)}>
            {pendingTab === key ? <span className="spinner" aria-hidden="true" /> : <DestinationAvatar kind={tab.partner.kind} id={tab.partner.id} size={14} decorativeInitial />}<span className="partner-tab-text">{revealControls(label)}</span>
            {tab.remote && <span className={`partner-tab-remote type-${tab.remote.type.replace(/[^a-z0-9-]/gi, '')}`} data-testid={`partner-tab-remote-${testKey}`} data-type={tab.remote.type}
              role="img" aria-label={plainControls(remoteText)} title={plainControls(tab.remote.label)}>{messengerGlyph(tab.remote.type)}</span>}
            {mark && <span className={`partner-tab-dot ${mark}`} data-testid={`partner-tab-dot-${testKey}`} data-mark={mark} role="img" aria-label={markText} />}
          </button>
          {closable && <button type="button" className="partner-tab-close" data-testid={`partner-close-${testKey}`} disabled={locked}
            title={plainControls(t('partner.close', { name: label }))} aria-label={plainControls(t('partner.close', { name: label }))} onClick={() => close(tab, label)}><Icon name="x" size={10} /></button>}
        </div>;
      })}
      <button ref={add} type="button" className="partner-tab-add" data-testid="partner-chip" disabled={locked} title={locked && lockedTitle ? lockedTitle : addLabel} aria-label={addLabel}
        aria-expanded={createRole ? undefined : open} aria-haspopup={createRole ? undefined : 'listbox'} onClick={() => {
          setConfirming(undefined);
          if (createRole) { onCreateRole(); return; }
          if (!open) onRefreshRoster?.();
          setOpen(!open);
        }}><Icon name="plus" size={12} /></button>
    </div>
    {activating !== undefined ? <span className="sr-only" role="status" data-testid="partner-pending">{t('partner.locked')}{pendingName && `: ${pendingName}`}</span>
      : tabs?.pendingAction && <span className="partner-pending" role="status" data-testid="partner-pending">
        {tabs.pendingAction === 'new' ? t('partner.pendingNew') : pendingName ? t('partner.pending', { name: pendingName }) : t('partner.locked')}
      </span>}
    {confirming && <ConfirmPopover anchorRef={root} testId="partner-close-confirm" className="partner-close-confirm"
      label={t('partner.close', { name: confirming.name })}
      question={confirming.bgCount > 0 ? t('partner.closeRunningBackgroundQuestion', { name: confirming.name, count: confirming.bgCount }) : t('partner.closeRunningQuestion', { name: confirming.name })}
      cancelLabel={t('session.cancel')} confirmLabel={t('partner.closeRunning')}
      cancelTestId="partner-close-cancel" confirmTestId="partner-close-accept" confirmDisabled={locked}
      onCancel={() => { setConfirming(undefined); tabButtons.current.get(confirming.tab.sessionId)?.focus(); }}
      onConfirm={() => closeConfirmed(confirming.tab)} />}
    {open && <PickerPopover placement="inline" anchorRef={root} id="partner-picker" testId="partner-popover" label={t('partner.add')} items={items}
      search={roles.length + teams.length > 10 ? { value: query, onChange: setQuery, placeholder: t('ui.search'), label: t('ui.search') } : undefined}
      onEscape={() => { setOpen(false); add.current?.focus(); }} onChoose={item => {
        const colon = item.id.indexOf(':');
        const kind = item.id.slice(0, colon) as Partner['kind'];
        if (openPartner({ kind, id: item.id.slice(colon + 1) })) setOpen(false);
      }} />}
  </div>;
}
