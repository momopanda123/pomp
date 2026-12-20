import { useCallback, useEffect, useId, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { roleTitle } from '../../bundledDescriptions';
import type { ConversationPlan } from '../../conversationProtocol';
import { newId } from '../../format';
import { useT } from '../../i18n';
import type { SendResult } from '../../limits';
import { onMessage, send } from '../../protocol';
import { useRoster } from '../../teamsCache';
import { AgentPlan } from '../AgentPlan';
import { DestinationAvatar } from '../AgentsTables';
import { Icon } from '../Icon';
import { PickerPopover, type PickerItem } from '../ModelPickers';
import { revealControls } from '../RevealControls';

interface ConversationPlansProps {
  root: string;
  plans: ConversationPlan[];
  activeSessionId?: string;
  locale: string;
  inert?: boolean;
  disabled?: boolean;
  /** Save as workflow: the selected plan's tasks, named after its conversation. */
  onSaveWorkflow?: (draft: { name: string; tasks: string[] }) => void;
}

type PlanAction = 'continue' | 'run' | 'stop';
const REPLY_TIMEOUT_MS = 30000;
const working = (plan: ConversationPlan) => plan.isStreaming || plan.hasPendingAsyncWork;
const scopeKey = (root: string, sessionId: string) => JSON.stringify([root, sessionId]);

/** Plan selection is workspace-local, not navigation to the conversation that owns the plan. */
export function ConversationPlans(props: ConversationPlansProps) {
  return <WorkspacePlans key={props.root} {...props} />;
}

function WorkspacePlans({ root, plans, activeSessionId, locale, inert = false, disabled = false, onSaveWorkflow }: ConversationPlansProps) {
  const t = useT();
  const { role, runnableTeam } = useRoster();
  const fallback = plans.find(plan => plan.sessionId === activeSessionId) ?? plans[0];
  const [selectedId, setSelectedId] = useState<string>();
  const explicit = plans.find(plan => plan.sessionId === selectedId);
  const selected = explicit ?? fallback;
  // Follow the active chat until the user chooses a plan; forget a closed choice instead of reviving it later.
  if (selectedId !== undefined && !explicit) setSelectedId(undefined);
  const partnerRef = useCallback((partner: ConversationPlan['partner']): { kind: 'agent' | 'team'; id: string } =>
    partner.kind === 'team' ? { kind: 'team', id: partner.id || '' } : { kind: 'agent', id: partner.kind === 'agent' && partner.id ? partner.id : 'pomp' }, []);
  const partnerName = useCallback((partner: ConversationPlan['partner']) => {
    if (partner.kind === 'team') return (partner.id && runnableTeam(partner.id)?.title) || partner.id || t('work.plan.partner.team');
    const id = partner.kind === 'agent' && partner.id ? partner.id : 'pomp';
    return roleTitle(role(id), t, id === 'pomp' ? 'POMP' : id);
  }, [role, runnableTeam, t]);
  const label = useCallback((plan: ConversationPlan) => {
    const who = partnerName(plan.partner);
    return plan.title ? `(${who}) ${plan.title}` : `(${who})`;
  }, [partnerName]);
  return <div className="ui-gap" data-testid="conversation-plans" inert={inert || undefined}>
    {/* No open conversation: the plan card keeps its header and blank rows, with nothing to act on. */}
    {!selected ? <AgentPlan root={root} session={null} locale={locale} layout="page" busy={false} disabled inert={inert}
      onContinue={() => {}} onRunTask={() => ({ ok: false, reason: 'busy' })} onStop={() => {}} /> :
      <SelectedPlan key={scopeKey(root, selected.sessionId)} root={root} plan={selected} locale={locale} inert={inert} disabled={disabled} onSaveWorkflow={onSaveWorkflow}
        selector={<PlanConversationPicker plans={plans} selected={selected} disabled={inert} partnerRef={partnerRef} partnerName={partnerName} fullLabel={label} onSelect={setSelectedId} />} />}
  </div>;
}

function PlanConversationPicker({ plans, selected, disabled, partnerRef, partnerName, fullLabel, onSelect }: {
  plans: ConversationPlan[];
  selected: ConversationPlan;
  disabled: boolean;
  partnerRef: (partner: ConversationPlan['partner']) => { kind: 'agent' | 'team'; id: string };
  partnerName: (partner: ConversationPlan['partner']) => string;
  fullLabel: (plan: ConversationPlan) => string;
  onSelect: (sessionId: string) => void;
}) {
  const t = useT();
  const id = useId();
  const root = useRef<HTMLDivElement>(null);
  const button = useRef<HTMLButtonElement>(null);
  const [open, setOpen] = useState(false);
  useEffect(() => { if (disabled) setOpen(false); }, [disabled]);
  useEffect(() => {
    if (!open) return;
    const outside = (event: PointerEvent) => { if (event.target instanceof Node && !root.current?.contains(event.target)) setOpen(false); };
    document.addEventListener('pointerdown', outside, true);
    return () => document.removeEventListener('pointerdown', outside, true);
  }, [open]);
  const items = useMemo<PickerItem[]>(() => plans.map(plan => {
    const ref = partnerRef(plan.partner);
    const who = partnerName(plan.partner);
    return {
      id: plan.sessionId,
      label: plan.title || who,
      title: fullLabel(plan),
      current: plan.sessionId === selected.sessionId,
      icon: <DestinationAvatar kind={ref.kind} id={ref.id} size={16} />,
      testId: `plan-conversation-option-${plan.sessionId}`,
    };
  }), [plans, selected.sessionId, partnerRef, partnerName, fullLabel]);
  const selectedRef = partnerRef(selected.partner);
  const selectedText = selected.title || partnerName(selected.partner);
  const selectedTitle = fullLabel(selected);
  return <div ref={root} className="ui-field plan-conversation-field plan-conversation-picker" onKeyDown={event => {
    if (event.key === 'Escape' && open && !event.defaultPrevented && !event.nativeEvent.isComposing && event.keyCode !== 229) {
      event.preventDefault(); event.stopPropagation(); setOpen(false); button.current?.focus();
    }
  }}>
    <button ref={button} type="button" className="plan-conversation-trigger" data-testid="plan-conversation" disabled={disabled}
      aria-label={`${t('work.plan.conversation')}: ${selectedTitle}`} aria-haspopup="listbox" aria-expanded={open} aria-controls={open ? id : undefined}
      title={selectedTitle} onClick={() => setOpen(previous => !previous)}>
      <span className="plan-conversation-icon"><DestinationAvatar kind={selectedRef.kind} id={selectedRef.id} size={16} /></span>
      <span className="plan-conversation-label">{revealControls(selectedText)}</span>
      <Icon name="chevronDown" size={11} className="plan-conversation-caret" />
    </button>
    {open && <PickerPopover placement="inline" anchorRef={root} id={id} testId="plan-conversation-popover" label={t('work.plan.conversation')}
      items={items} markCurrent="background" onEscape={() => { setOpen(false); button.current?.focus(); }} onChoose={item => {
        onSelect(item.id); setOpen(false); button.current?.focus();
      }} />}
  </div>;
}

/** Unmounting a selection retires its requests before old AgentPlan edit replies can invoke a run callback. */
function SelectedPlan({ root, plan, locale, inert, disabled, selector, onSaveWorkflow }: {
  root: string; plan: ConversationPlan; locale: string; inert: boolean; disabled: boolean; selector: ReactNode;
  onSaveWorkflow?: (draft: { name: string; tasks: string[] }) => void;
}) {
  const t = useT();
  const [pending, setPending] = useState<PlanAction | null>(null);
  const [error, setError] = useState('');
  const request = useRef<{ id: string; action: PlanAction; timer?: number } | null>(null);
  const mounted = useRef(false);
  const latest = useRef({ plan, inert, disabled, t });
  latest.current = { plan, inert, disabled, t };

  useLayoutEffect(() => {
    mounted.current = true;
    const release = onMessage(message => {
      if (message.type !== 'workspace/agentPlanResult' || !request.current || message.payload.requestId !== request.current.id) return;
      window.clearTimeout(request.current.timer);
      request.current = null;
      setPending(null);
      setError(message.payload.ok ? '' : message.payload.error || latest.current.t('work.plan.actionFailed'));
    });
    return () => {
      mounted.current = false;
      release();
      window.clearTimeout(request.current?.timer);
      request.current = null;
    };
  }, []);

  const act = (action: PlanAction, task?: string, marked?: boolean): SendResult => {
    const current = latest.current;
    if (!mounted.current || current.inert || current.disabled || (request.current && (action !== 'stop' || request.current.action === 'stop'))) return { ok: false, reason: 'busy' };
    if (!root || !current.plan.ready) {
      setError(current.t('error.hostUnavailable'));
      return { ok: false, reason: 'hostUnavailable' };
    }
    // Stop supersedes a waiting action; its late reply must not settle this request or restore its error.
    window.clearTimeout(request.current?.timer);
    const pendingRequest = { id: `plan-action:${newId()}`, action, timer: undefined as number | undefined };
    request.current = pendingRequest;
    setError('');
    if (!send('workspace/agentPlanAction', {
      requestId: pendingRequest.id, root, sessionId: plan.sessionId, action,
      ...(action === 'run' ? { task, marked } : {}),
    })) {
      request.current = null;
      setPending(null);
      setError(current.t('error.hostUnavailable'));
      return { ok: false, reason: 'hostUnavailable' };
    }
    // A synchronous host reply may already have settled the request.
    if (request.current === pendingRequest) {
      setPending(action);
      pendingRequest.timer = window.setTimeout(() => {
        if (request.current !== pendingRequest) return;
        request.current = null;
        setPending(null);
        setError(latest.current.t('work.plan.actionUnconfirmed'));
      }, REPLY_TIMEOUT_MS);
    }
    return { ok: true };
  };

  return <AgentPlan key={scopeKey(root, plan.sessionId)} root={root} session={plan} sessionId={plan.ready ? plan.sessionId : undefined} locale={locale} layout="page"
    busy={working(plan)} disabled={disabled || !root || !plan.ready} inert={inert}
    selector={selector} actionPending={pending !== null} stopPending={pending === 'stop'}
    notices={<>
      {!plan.ready && <div className="ui-note" role="status">{t('work.plan.conversationOffline')}</div>}
      {pending && <div className="ui-note" role="status" data-testid="plan-action-pending">{t('work.plan.actionPending')}</div>}
      {error && <div className="ui-note" role="alert" data-testid="plan-action-error">{error}</div>}
    </>}
    onContinue={() => { act('continue'); }} onRunTask={(task, marked) => act('run', task, marked)} onStop={() => { act('stop'); }}
    onSaveWorkflow={onSaveWorkflow && (tasks => onSaveWorkflow({ name: plan.title, tasks }))} />;
}
