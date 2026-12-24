import { useEffect, useRef, useState } from 'react';
import { useViewChoice } from '../../useViewChoice';
import { useKnowledge } from '../../knowledgeState';
import { sameRoot } from '../../knowledge';
import { useTabBadgeState, type ToolsSubKeys } from '../../tabBadges';
import { toolsTranslate } from '../../i18n/toolsStrings';
import { toolsTabDomains, useToolsState } from '../../toolsState';
import { normalizeToolsView, toolsViews, type ToolsView } from '../../toolsViews';
import type { ConversationPartner } from '../../conversationProtocol';
import type { KnowledgeDraft } from '../../protocol';
import { ConversationTools } from './ConversationTools';
import { KnowledgeView } from './KnowledgeView';
import { McpView } from './McpView';
import { RulesView } from './RulesView';
import { SkillsView } from './SkillsView';
import { ViewChips } from './ViewChips';
import './tools.css';

export { normalizeToolsView, toolsViews, type ToolsView };
export interface ToolsTabProps {
  locale: string; workspaceKey: string; sessionId?: string; connected: boolean; busy: boolean; active: boolean;
  /** Whose conversation this is: the tool selection is this conversation's, every other view is shared by all agents. */
  partner?: ConversationPartner; partnerName: string; acp?: boolean;
  newSessionPending?: boolean; inert?: boolean; requestedView?: ToolsView;
  onViewChange?: (view: ToolsView) => void; onUseSkill: (name: string) => void;
  /** The editor's "Add to Knowledge ▸ New" (knowledge/draft; each `seq` once): the Knowledge view opens its new-knowledge form with these lines. */
  knowledgeDraft?: { payload: KnowledgeDraft; seq: number } | null;
  /** Puts the text into the chat input and opens Chat. */
  onInsertText?: (text: string) => void;
  /** Reports unseen-eligible diagnostic/error keys for Skills, MCP, and Rules to the shell tab badges. */
  onSubKeysChange?: (keys: ToolsSubKeys) => void;
}
export function ToolsTab({ locale, workspaceKey, sessionId, connected, busy, active, partner, partnerName, acp = false, newSessionPending = false, inert = false,
  requestedView, onViewChange, onUseSkill, knowledgeDraft, onInsertText, onSubKeysChange }: ToolsTabProps) {
  const knowledge = useKnowledge();
  const { unseenSkills, unseenMcp, unseenKnowledge, unseenRules } = useTabBadgeState();
  const [controllerView, setControllerView] = useState<ToolsView>(() => normalizeToolsView(requestedView));
  const t = toolsTranslate(locale);
  // The last knowledge draft that is done with. It lives here, outside the sub-views that are rebuilt for every conversation, so a draft
  // whose form was saved or cancelled does not open that form again in the next conversation.
  const knowledgeDraftDone = useRef(0);
  const controller = useToolsState({ locale, workspaceKey, sessionId, connected, busy, active, view: controllerView, disabled: inert || newSessionPending, domains: toolsTabDomains });
  const subKeySigRef = useRef('');
  useEffect(() => {
    if (!onSubKeysChange) return;
    const skills = controller.skills.diagnostics.map(text => `skill-diag:${text}`);
    const mcp: string[] = [];
    for (const server of controller.mcp.servers) {
      if (server.error) mcp.push(`mcp-error:${server.scope}:${server.name}:${server.error}`);
    }
    if (controller.mcp.message) mcp.push(`mcp-msg:${controller.mcp.message}`);
    if (controller.mcp.restartRequired) mcp.push('mcp-restart');
    const rules = controller.rules.diagnostics.map(text => `rule-diag:${text}`);
    const sig = JSON.stringify([skills, mcp, rules]);
    if (sig === subKeySigRef.current) return;
    subKeySigRef.current = sig;
    onSubKeysChange({ skills, mcp, rules });
  }, [controller.skills.diagnostics, controller.mcp.servers, controller.mcp.message, controller.mcp.restartRequired, controller.rules.diagnostics, onSubKeysChange]);
  const counts: Record<ToolsView, number> = { conversation: controller.tools.tools.length, skills: controller.skills.skills.length, mcp: controller.mcp.servers.length, knowledge: knowledge.items.filter(item => !item.candidate).length, rules: controller.rules.rules.length };
  const [view, change] = useViewChoice({ views: toolsViews, requested: normalizeToolsView(requestedView), active: active && !inert, scope: workspaceKey + ':' + (sessionId ?? ''), count: item => counts[item], onChange: next => { setControllerView(next); onViewChange?.(next); } });
  useEffect(() => { setControllerView(view); }, [view]);
  // The editor's "Add to Knowledge" chose Knowledge: it stays open even while its list is still empty (a draft waiting when the page starts).
  useEffect(() => {
    if (knowledgeDraft && (!workspaceKey || sameRoot(knowledgeDraft.payload.root, workspaceKey))) change('knowledge');
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [knowledgeDraft?.seq]);
  const disabled = inert || !active || !connected || newSessionPending;
  return <div className="tools-tab" data-testid="tools-tab" inert={inert || undefined}>
    <ViewChips prefix="tools" label={t('tools.nav')} active={view} onChange={change} inert={inert}
      views={toolsViews.map(id => {
        const subUnseen = id === 'skills' ? unseenSkills : id === 'mcp' ? unseenMcp : id === 'knowledge' ? unseenKnowledge : id === 'rules' ? unseenRules : 0;
        return { id, label: id === 'conversation' ? t('tools.agentTools', { name: partnerName }) : t(`tools.${id}`), badge: counts[id],
          ...(view !== id && subUnseen > 0 ? { unseen: subUnseen } : {}) };
      })} />
    <div className="tools-view-stack" key={`${workspaceKey}:${sessionId ?? ''}`}>{toolsViews.map(item => <section key={item} id={`tools-${item}`} role="tabpanel" aria-labelledby={`tools-tab-${item}`} hidden={view !== item} inert={inert || view !== item || undefined} className="tools-view">
      {item === 'conversation' && <ConversationTools controller={controller} locale={locale} disabled={disabled} busy={busy} partner={partner} acp={acp} />}
      {item === 'skills' && <SkillsView controller={controller} locale={locale} disabled={disabled} busy={busy} onUseSkill={onUseSkill} />}
      {item === 'mcp' && <McpView controller={controller} locale={locale} disabled={disabled} busy={busy} />}
      {item === 'knowledge' && <KnowledgeView key={knowledge.ready ? 'ready' : 'waiting'} locale={locale} workspaceKey={workspaceKey} active={active && !inert && view === item}
        disabled={inert || !active || newSessionPending || !knowledge.ready} draft={knowledgeDraft} draftDone={knowledgeDraftDone} onInsertText={onInsertText}
        onCreateRule={connected ? (rule => controller.command('rules', { action: 'create', ...rule })) : undefined}
        onSwitchToRules={() => change('rules')} />}
      {item === 'rules' && <RulesView controller={controller} locale={locale} disabled={disabled} onSwitchToKnowledge={() => change('knowledge')} />}
    </section>)}</div>
  </div>;
}
