import { createContext, useContext, useEffect, useState } from 'react';
import { copyText } from '../format';
import { reportStatus } from '../statusBar';
import { useT } from '../i18n';
import type { MessageAction, MessageTarget } from '../protocol';
import type { AssistantItem, RelayResultItem, TeamMessageItem, UserItem } from '../state';
import { BubbleMeta } from './BubbleMeta';
import { Icon } from './Icon';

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
}) | null>(null);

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
      </div>
    </div>
  );
}
