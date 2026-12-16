import { memo, useEffect, useImperativeHandle, useRef, useState, type RefObject } from 'react';
import { focusControlOrInput } from '../composerControls';
import { newId } from '../format';
import { useT } from '../i18n';
import { send, type ComputerReplyPayload, type ComputerStatePayload } from '../protocol';
import { reportStatus } from '../statusBar';
import { FAST_REPLY_TIMEOUT_MS } from './ComposerMeters';
import { ConfirmPopover } from './ConfirmPopover';
import { Icon } from './Icon';
import { plainControls } from './RevealControls';

export interface ComputerToggleProps {
  acp: boolean;
  computer?: ComputerStatePayload | null;
  reply?: ComputerReplyPayload | null;
  /** A synchronous refusal leaves /computer in the draft; enabling still requires the button's confirmation. */
  commandRef: RefObject<(() => boolean) | null>;
  /** Where a refusal or failure of the /computer command is told: the chat (a click on the button reports to the status bar). */
  onCommandNotice?: (message: string) => void;
  connected: boolean;
  /** The composer takes no requests now (a dialog, another view, a new conversation starting). */
  blocked: boolean;
  inputRef: RefObject<HTMLElement | null>;
}

/**
 * The composer's screen & input control button (after Live): whether the model may see and drive the screen in this conversation.
 * One conversation on the PC holds it; while another one does, the button is disabled and names it. Hidden when the option is off.
 */
function ComputerToggleView({ acp, computer, reply, commandRef, onCommandNotice, connected, blocked, inputRef }: ComputerToggleProps) {
  const t = useT();
  const [localPending, setLocalPending] = useState<string | null>(null);
  const pendingRef = useRef<string | null>(null);
  const [confirmOpen, setConfirmOpen] = useState(false);
  // The button and its confirmation: a press anywhere else cancels. The popover floats above the composer.
  const anchorRef = useRef<HTMLSpanElement>(null);
  const buttonRef = useRef<HTMLButtonElement>(null);
  const current = acp === !!computer?.acpScope;
  const available = current && computer?.policy === 'perConversation' && computer.available;
  const desktop = current && computer?.desktop === true;
  const owner = !desktop && computer?.ownerElsewhere ? computer.ownerElsewhere : null;
  const isPending = computer?.pending === true || localPending !== null;
  const label = t('computer.label');
  // Computer use alone is exclusive. The host switches at once in both directions, also while a reply runs.
  const refusal = owner ? t('computer.ownedElsewhere', { label: plainControls(owner) })
    : !available ? (computer?.message ? plainControls(computer.message) : t('computer.unavailable'))
    : null;
  const disabled = !connected || blocked || (!desktop && refusal !== null) || isPending;
  const title = !desktop && refusal ? refusal : label;
  const close = () => { setConfirmOpen(false); focusControlOrInput(buttonRef.current, inputRef.current, { preventScroll: true }); };
  // The switch the /computer command started: its refusal and its failed reply go to the chat, a click's to the status bar.
  const fromCommand = useRef(false);
  const report = (message: string, level: 'warning' | 'error' = 'error') => {
    if (fromCommand.current && onCommandNotice) onCommandNotice(message); else reportStatus(message, level);
  };
  const change = (enabled: boolean) => {
    if (disabled || pendingRef.current) return false;
    const requestId = newId();
    pendingRef.current = requestId; setLocalPending(requestId);
    if (!send('computer/set', { requestId, desktop: enabled, acpScope: computer?.acpScope ?? undefined })) {
      pendingRef.current = null; setLocalPending(null); report(t('error.hostUnavailable')); return false;
    }
    return true;
  };
  const toggle = (command = false): boolean => {
    if (disabled || pendingRef.current || computer?.policy !== 'perConversation') {
      const reason = computer?.policy !== 'perConversation' ? t('slash.computerOff') : refusal ?? t('slash.busy');
      if (command) onCommandNotice?.(reason); else reportStatus(reason, 'warning');
      return false;
    }
    fromCommand.current = command;
    if (desktop) return change(false);
    setConfirmOpen(true); return true;
  };
  useImperativeHandle(commandRef, () => () => toggle(true));

  // Only the correlated reply acknowledges our request; an old idle state must not clear it.
  useEffect(() => {
    if (!reply || reply.requestId !== pendingRef.current) return;
    pendingRef.current = null; setLocalPending(null);
    if (!reply.ok) report(reply.error || t('computer.failed'));
  }, [reply, t]);
  useEffect(() => {
    if (!connected) { pendingRef.current = null; setLocalPending(null); }
    if (disabled) setConfirmOpen(false);
  }, [connected, disabled]);
  // A request whose reply never comes (its conversation was left, the host dropped it) gives the button back, unless the host itself
  // still reports the switch as running.
  const hostPending = computer?.pending === true;
  useEffect(() => {
    if (localPending === null || hostPending) return;
    const timer = window.setTimeout(() => {
      if (pendingRef.current !== localPending) return;
      pendingRef.current = null; setLocalPending(null); report(t('setup.noReply'));
    }, FAST_REPLY_TIMEOUT_MS);
    return () => window.clearTimeout(timer);
  }, [localPending, hostPending, t]);

  if (!computer || computer.policy === 'off') return null;
  return <span className="computer-toggle-wrapper" ref={anchorRef} title={title}>
    <button ref={buttonRef} type="button" className="icon-btn" data-testid="computer-toggle" aria-pressed={desktop} aria-label={title} title={title}
      disabled={disabled} aria-busy={isPending || undefined} onMouseDown={event => event.preventDefault()} onClick={() => toggle()}>
      {isPending ? <span className="spinner" aria-hidden="true" /> : <Icon name="screen" size={14} />}
    </button>
    {confirmOpen && <ConfirmPopover anchorRef={anchorRef} testId="computer-confirm-popover" label={label} question={t('computer.confirmQuestion')}
      cancelLabel={t('dialog.cancel')} confirmLabel={t('computer.turnOn')} cancelTestId="computer-confirm-cancel" confirmTestId="computer-confirm-enable"
      confirmDisabled={disabled} onCancel={close} onConfirm={() => { close(); change(true); }} />}
  </span>;
}

export const ComputerToggle = memo(ComputerToggleView);
