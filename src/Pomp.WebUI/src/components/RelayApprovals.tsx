import { memo, useCallback, useEffect, useRef, useState } from 'react';
import type { TabsState } from '../conversationProtocol';
import { newId } from '../format';
import { useT, type MessageKey } from '../i18n';
import { envelopeRejection, type SendResult } from '../limits';
import { onMessage, send, type RelayApprovalAction, type UiToHost } from '../protocol';
import type { AppState, PendingPermission } from '../state';
import { useRoleTitle, useTeamTitle } from '../teamsCache';
import { PermissionDialog } from './Dialogs';
import { plainControls, revealControls } from './RevealControls';

type Approval = AppState['relayApprovals'][number];
type Scope = { root: string; sourceSessionId: string; canPost: (root: string, source: string, approval: Approval) => boolean };
type View = { kind: 'ready'; permission: PendingPermission } | { kind: 'status'; label: MessageKey }
  | { kind: 'error'; label: MessageKey; detail?: string; retry: boolean };

/** The live conversations a relay to this partner can be in: its tabs and those working in the background. */
export const relayRecipients = (tabs: TabsState, target: Approval['target']) =>
  [...tabs.tabs, ...(tabs.backgroundSessions ?? []).filter(row => row.isLive)].filter(row => row.partner.kind === target.kind && row.partner.id === target.id);

/** Keyed to one exact registration. The inspected body and correlation live here, never in a transcript or a tab snapshot. */
function ApprovalCard({ approval, root, sourceSessionId, canPost, suffix }: Scope & { approval: Approval; suffix?: string }) {
  const t = useT();
  const role = useRoleTitle(approval.target.id), team = useTeamTitle(approval.target.id);
  const name = plainControls([approval.target.kind === 'team' ? team : role, suffix].filter(Boolean).join(' · '));
  const [view, setView] = useState<View>({ kind: 'status', label: 'session.loading' });
  const cancel = useRef<(() => void) | null>(null);
  const issue = useCallback((action: RelayApprovalAction): SendResult => {
    if (cancel.current) return { ok: false, reason: 'busy' };
    if (!canPost(root, sourceSessionId, approval)) {
      setView({ kind: 'error', label: 'relay.approvalStale', retry: false });
      return { ok: false, reason: 'notified' };
    }
    const { relayId, sessionId, approvalId } = approval;
    const requestId = newId();
    const command: UiToHost['chat/relayApproval'] = { root, sourceSessionId, sessionId, relayId, approvalId, requestId, ...action };
    const rejection = envelopeRejection({ type: 'chat/relayApproval', payload: command });
    if (rejection) {
      if (action.action === 'inspect') setView({ kind: 'error', label: 'dialog.tooLarge', retry: false });
      return { ok: false, ...rejection };
    }
    const clear = () => { off(); window.clearTimeout(timer); cancel.current = null; };
    const off = onMessage(message => {
      if (message.type !== 'chat/relayApprovalReply') return;
      const reply = message.payload;
      if (reply.requestId !== requestId || reply.relayId !== relayId || reply.approvalId !== approvalId
        || reply.sourceSessionId !== sourceSessionId || reply.sessionId !== sessionId) return;
      clear();
      if (!canPost(root, sourceSessionId, approval) || reply.error === 'stale') {
        setView({ kind: 'error', label: 'relay.approvalStale', retry: false });
      } else if (reply.ok !== true) {
        setView({ kind: 'error', label: 'relay.approvalRejected', detail: reply.error, retry: true });
      } else if (action.action === 'respond') {
        setView({ kind: 'status', label: 'perm.outcome.handled' });
      } else {
        const p = reply.permission;
        if (p?.requestId !== approvalId || (p.source !== 'hostTool' && p.source !== 'ompApproval')
          || typeof p.kind !== 'string' || typeof p.toolName !== 'string' || typeof p.title !== 'string') {
          setView({ kind: 'error', label: 'relay.approvalInvalid', retry: true });
        } else setView({ kind: 'ready', permission: { ...p, receivedAt: Date.now() } });
      }
    });
    const timer = window.setTimeout(() => {
      clear(); setView({ kind: 'error', label: 'setup.noReply', retry: true });
    }, 15000);
    cancel.current = clear;
    if (!send('chat/relayApproval', command)) {
      clear();
      // For a failed button click the shared dialog keeps its exact note and offers the same decision again.
      if (action.action === 'inspect') setView({ kind: 'error', label: 'error.hostUnavailable', retry: true });
      return { ok: false, reason: 'hostUnavailable' };
    }
    if (cancel.current === clear) setView({ kind: 'status', label: action.action === 'inspect' ? 'session.loading' : 'relay.approvalResponding' });
    return { ok: true };
  }, [approval, root, sourceSessionId, canPost]);

  useEffect(() => {
    // StrictMode may immediately retire this mount. Only the surviving card needs to inspect.
    const start = window.setTimeout(() => issue({ action: 'inspect' }), 0);
    return () => { window.clearTimeout(start); cancel.current?.(); };
  }, [issue]);

  return <section className="relay-approval" data-testid="relay-approval-card">
    <strong>{t(approval.target.kind === 'team' ? 'relay.teamApproval' : 'relay.agentApproval', { name })}</strong>
    {view.kind === 'ready' ? <PermissionDialog request={view.permission} position={1} total={1}
      onRespond={(_id, decision, note) => issue({ action: 'respond', decision, note })}
      onExpired={() => setView({ kind: 'error', label: 'perm.expired', retry: false })} />
      : view.kind === 'status' ? <span role="status">{t(view.label)}</span>
      : <div className="relay-approval-error" role="alert">
        {t(view.label)} {view.detail && revealControls(view.detail)}
        {view.retry && <button type="button" className="btn small" onClick={() => issue({ action: 'inspect' })}>{t('relay.reloadApproval')}</button>}
      </div>}
  </section>;
}

export const RelayApprovals = memo(function RelayApprovals({ approvals, tabs, ...scope }: Scope & { approvals: Approval[]; tabs: TabsState }) {
  const shown = new Set<string>();
  const cards = approvals.flatMap(approval => {
    const peers = relayRecipients(tabs, approval.target);
    const row = peers.find(entry => entry.sessionId === approval.sessionId);
    // A queued message steered into an existing turn can share its permission. Show that registration once.
    if (!row || approval.sessionId === scope.sourceSessionId || shown.has(approval.approvalId)) return [];
    shown.add(approval.approvalId);
    const suffix = peers.length > 1 ? row.title || row.sessionId.slice(-8) : undefined;
    return [<ApprovalCard key={JSON.stringify([scope.root, scope.sourceSessionId, approval.sessionId, approval.relayId, approval.approvalId])}
      {...scope} approval={approval} suffix={suffix} />];
  });
  return cards.length ? <div className="relay-approvals" data-testid="relay-approvals">{cards}</div> : null;
});
