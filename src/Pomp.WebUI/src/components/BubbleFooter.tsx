import { createContext, useContext, useEffect, useId, useMemo, useRef, useState } from 'react';
import { roleTitle } from '../bundledDescriptions';
import { copyText } from '../format';
import { reportStatus } from '../statusBar';
import { useT } from '../i18n';
import type { MessageAction, MessageTarget, SendTarget } from '../protocol';
import type { AssistantItem, RelayResultItem, TeamMessageItem, UserItem } from '../state';
import { targetKey, useRoster } from '../teamsCache';
import { DestinationAvatar } from './AgentsTables';
import { BubbleMeta } from './BubbleMeta';
import { Icon } from './Icon';
import { PickerPopover } from './ModelPickers';
import { matches } from './ui';

type Scope = { sessionId?: string; idle: boolean };
type BubbleAction = Exclude<MessageAction, 'cancel'>;
const controls = [
  { action: 'rewind', icon: 'undo', label: 'bubble.rewind' },
  { action: 'retry', icon: 'restart', label: 'bubble.retry' },
  { action: 'fork', icon: 'branch', label: 'bubble.fork' },
] as const;

export function canActOnBubble(scope: Scope, target: MessageTarget, action: BubbleAction): boolean {
  if (!scope.sessionId || scope.sessionId !== target.sessionId) return false;
  if (!scope.idle || !target.entryId) return false;
  if (action === 'fork') return true;
  if (action === 'rewind') return !!target.retryEntryId || target.role === 'user';
  return target.canRetry === true;
}

export const BubbleActionsContext = createContext<(Scope & {
  run: (target: MessageTarget, action: BubbleAction) => void;
  /** The agent or team of this conversation: its own answers are not handed to itself. */
  partner?: { kind: string; id?: string };
  /** Hands the turn an answer ends to another agent or team. */
  forward: (item: AssistantItem, target: SendTarget) => void;
  /** A forward still waits for the earlier page with its question: no second one starts meanwhile. */
  forwarding: boolean;
}) | null>(null);

function ForwardButton({ item }: { item: AssistantItem }) {
  const actions = useContext(BubbleActionsContext)!;
  const roster = useRoster();
  const t = useT();
  const id = useId();
  const root = useRef<HTMLSpanElement>(null);
  const button = useRef<HTMLButtonElement>(null);
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState('');
  const disabled = !actions.idle || actions.forwarding || !item.text.trim() || actions.sessionId !== item.actionTarget?.sessionId;
  useEffect(() => {
    if (!open) return;
    if (disabled) { setOpen(false); return; }
    const outside = (event: PointerEvent) => { if (event.target instanceof Node && !root.current?.contains(event.target)) setOpen(false); };
    document.addEventListener('pointerdown', outside, true);
    return () => document.removeEventListener('pointerdown', outside, true);
  }, [open, disabled]);
  const targets = useMemo(() => {
    if (!open) return [];
    const own = actions.partner;
    return [
      ...roster.roles.filter(role => own?.kind !== 'agent' || own.id !== role.name).map(role => ({ target: { kind: 'agent', id: role.name } as SendTarget, label: roleTitle(role, t), group: t('mode.workerAgents') })),
      ...roster.runnableTeams.filter(team => own?.kind !== 'team' || own.id !== team.id).map(team => ({ target: { kind: 'team', id: team.id } as SendTarget, label: team.title || team.id, group: t('agents.view.teams') })),
    ];
  }, [open, roster, actions.partner, t]);
  const items = targets.filter(entry => matches(query, entry.label, entry.target.id)).map(({ target, label, group }) => ({
    id: targetKey(target), label, title: target.id, group, groupKey: target.kind, current: false, testId: `forward-${target.kind}-${target.id}`,
    icon: <DestinationAvatar kind={target.kind === 'team' ? 'team' : 'agent'} id={target.id} size={16} />,
  }));
  const close = () => { setOpen(false); button.current?.focus({ preventScroll: true }); };
  const label = t('bubble.forward');
  return <span className="bubble-forward" ref={root} onBlur={e => {
    if (!e.currentTarget.contains(e.relatedTarget as Node | null)) setOpen(false);
  }}>
    <button ref={button} type="button" title={label} aria-label={label} data-testid="bubble-forward" disabled={disabled}
      aria-haspopup="listbox" aria-expanded={open} aria-controls={open ? id : undefined} onClick={() => { setQuery(''); setOpen(!open); }}>
      <Icon name="forward" size={12} />
    </button>
    {open && <PickerPopover placement="inline" anchorRef={button} id={id} testId="forward-picker" label={label}
      search={targets.length > 10 ? { value: query, onChange: setQuery, label, placeholder: label } : undefined} items={items}
      status={items.length ? null : <div className="picker-status" role="status">{t('mode.workerMissing')}</div>}
      onEscape={close} onChoose={choice => {
        const chosen = targets.find(entry => targetKey(entry.target) === choice.id);
        close();
        if (chosen) actions.forward(item, chosen.target);
      }} />}
  </span>;
}

export function BubbleFooter({ item, onCopy }: { item: UserItem | AssistantItem | TeamMessageItem | RelayResultItem; onCopy?: () => Promise<boolean> }) {
  const actions = useContext(BubbleActionsContext);
  const t = useT();
  const target = item.kind === 'assistant' || item.kind === 'user' ? item.actionTarget : undefined;
  const [copied, setCopied] = useState(false);
  useEffect(() => {
    if (!copied) return;
    const timer = window.setTimeout(() => setCopied(false), 1600);
    return () => window.clearTimeout(timer);
  }, [copied]);
  const copyLabel = t(copied ? 'code.copied' : 'menu.copyMessage');
  return (
    <div className="bubble-footer">
      {item.kind !== 'relayResult' && <BubbleMeta item={item} />}
      <div className="bubble-actions" role="group" aria-label={t('bubble.actions')} data-find-skip>
        <button type="button" title={copyLabel} aria-label={copyLabel} data-testid="bubble-copy" disabled={!item.text && !(item.kind === 'user' && item.attachments?.length)}
          onClick={async () => { if (await (onCopy ? onCopy() : copyText(item.text ?? ''))) setCopied(true); else reportStatus(t('msg.copyFailed')); }}>
          <Icon name={copied ? 'check' : 'copy'} size={12} />
        </button>
        {actions && target?.entryId && controls.map(({ action, icon, label }) => {
          const text = t(label);
          return <button key={action} type="button" title={text} aria-label={text}
            data-testid={`bubble-${action}`} disabled={!canActOnBubble(actions, target, action)}
            onClick={() => actions.run(target, action)}><Icon name={icon} size={12} /></button>;
        })}
        {actions && target?.entryId && item.kind === 'assistant' && <ForwardButton item={item} />}
      </div>
    </div>
  );
}
