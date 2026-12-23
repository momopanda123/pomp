import { useViewChoice } from '../../useViewChoice';
import type { WorkAttention } from '../../workAttention';
import { useWorkScope, useWorkSnapshot } from '../../work/store';
import { useT } from '../../i18n';
import { ConversationPlans } from './ConversationPlans';
import type { ConversationPlan } from '../../conversationProtocol';
import { AgentRulesView } from '../AgentRulesView';
import { useHistorySources } from '../HistoryPanel';
import { SavedWorkflows, type WorkflowDraft } from './SavedWorkflows';
import { newId } from '../../format';
import { ProblemsPanel } from '../CodeReviewPanel';
import type { SetupState } from '../../setup';
import type { SetupCommands } from '../../setupCommands';
import { InteractiveTerminalPanel } from '../InteractiveTerminalPanel';
import { IsolationResultsPanel } from '../IsolationResultsPanel';
import { ViewChips } from '../tools/ViewChips';
import { useState } from 'react';
import '../tools/tools.css';

export const workViews = ['progress', 'codeReview', 'automation'] as const;
export type WorkView = typeof workViews[number];
export interface WorkTabProps {
  locale: string; plans: ConversationPlan[]; workspaceKey: string; sessionId?: string;
  connected: boolean; busy: boolean; newSessionPending?: boolean; inert?: boolean; attention: WorkAttention;
  requestedView?: WorkView; onViewChange?: (view: WorkView) => void;
  setup: SetupState | null; cmd: SetupCommands;
  onOpenProblemAgent: (sessionId: string) => void;
  onOpenConversation: (sessionId: string) => void;
}

export function WorkTab({ locale, plans, workspaceKey, sessionId, connected, busy, newSessionPending = false, inert = false,
  attention, requestedView = 'progress', onViewChange, setup, cmd, onOpenProblemAgent, onOpenConversation }: WorkTabProps) {
  useWorkScope(workspaceKey, sessionId);
  const { interactive } = useWorkSnapshot();
  const { rules, runtime } = useHistorySources();
  const [automationCount, setAutomationCount] = useState<number | undefined>(undefined);
  // A conversation workflow handed to the workflow list's editor (작업 저장); the list takes it once.
  const [workflowDraft, setWorkflowDraft] = useState<WorkflowDraft>();
  const terminal = interactive.enabled && interactive.supported;
  const counts: Record<WorkView, number | undefined> = {
    progress: plans.reduce((sum, plan) => sum + plan.planTaskCount, 0) + rules.workflows.length + attention.isolation + (terminal && interactive.terminalId ? 1 : 0),
    codeReview: attention.codeReview,
    automation: automationCount,
  };
  const [view, change] = useViewChoice({ views: workViews, requested: requestedView, active: !inert, scope: workspaceKey + ':' + (sessionId ?? ''), count: item => counts[item], onChange: onViewChange });
  const t = useT();
  const inactive = (item: WorkView) => inert || view !== item;
  return <div className="tools-tab" data-testid="work-tab" inert={inert || undefined}>
    <ViewChips prefix="work" label={t('work.view.nav')} active={view} onChange={change} inert={inert}
      views={workViews.map(id => ({ id, label: t(`work.view.${id}`), badge: counts[id] }))} />
    <div className="tools-view-stack" key={workspaceKey}>
      {workViews.map(item => <section key={item === 'progress' ? item : `${item}:${sessionId ?? ''}`} id={`work-${item}`} role="tabpanel" aria-labelledby={`work-tab-${item}`}
        className={`tools-view work-combined-view${view === item ? ' active' : ''}`} hidden={view !== item} inert={inactive(item) || undefined}>
        {item === 'progress' && <div className="work-combined-body">
          <IsolationResultsPanel key={`isolation:${sessionId ?? ''}`} locale={locale} connected={connected && !newSessionPending} inert={inactive(item) || newSessionPending} />
          <ConversationPlans root={workspaceKey} plans={plans} activeSessionId={sessionId} locale={locale} inert={inactive(item)}
            onSaveWorkflow={draft => setWorkflowDraft({ ...draft, key: newId() })} />
          <SavedWorkflows rules={rules} disabled={inactive(item) || !connected || newSessionPending || !sessionId} onOpenConversation={onOpenConversation}
            draft={workflowDraft} onDraftTaken={() => setWorkflowDraft(undefined)} />
          {terminal && <InteractiveTerminalPanel key={`terminal:${sessionId ?? ''}`} layout="page" locale={locale} connected={connected && !newSessionPending} inert={inactive(item) || !connected || newSessionPending} />}
        </div>}
        {item === 'codeReview' && <ProblemsPanel layout="page" locale={locale} connected={connected} inert={!connected || inactive(item) || newSessionPending}
          sessionId={sessionId} setup={setup} cmd={cmd} onOpenProblemAgent={onOpenProblemAgent} />}
        {item === 'automation' && <AgentRulesView rules={rules} runtime={runtime} onCount={setAutomationCount} locale={locale} workspaceKey={workspaceKey} sessionId={sessionId} connected={connected} busy={busy} newSessionPending={newSessionPending}
          inert={inert} selected={view === 'automation'} />}
      </section>)}
    </div>
  </div>;
}
