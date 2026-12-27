import { createContext, createElement, useContext, useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { isCurrentJob } from './components/BackgroundRunControls';
import type { ShellTab } from './components/TabBar';
import type { HistoryView } from './components/HistoryPanel';
import { knowledgeBadgeKeys, sameRoot } from './knowledge';
import { useKnowledge } from './knowledgeState';
import type { AgentsStatePayload } from './protocol';
import type { RemoteState } from './remoteChannels';
import type { TranscriptItem } from './state';
import { useWorkSnapshot } from './work/store';
import { workBadgeKeys } from './workAttention';

/** Most items remembered as seen per scope; the oldest are forgotten first. */
const SEEN_LIMIT = 2000;

export interface ToolsSubKeys { skills: readonly string[]; mcp: readonly string[]; rules: readonly string[] }
export const EMPTY_TOOLS_SUB_KEYS: ToolsSubKeys = { skills: [], mcp: [], rules: [] };

export interface TabBadges {
  chat: number;
  work: number;
  agents: number;
  tools: number;
  remote: number;
  unseenAgentRoles: number;
  unseenAgentRunning: number;
  unseenSkills: number;
  unseenMcp: number;
  unseenKnowledge: number;
  unseenRules: number;
  unseenRemoteMessenger: number;
}

const emptyBadges: TabBadges = {
  chat: 0, work: 0, agents: 0, tools: 0, remote: 0,
  unseenAgentRoles: 0, unseenAgentRunning: 0,
  unseenSkills: 0, unseenMcp: 0, unseenKnowledge: 0, unseenRules: 0,
  unseenRemoteMessenger: 0,
};
const TabBadgesContext = createContext<TabBadges>(emptyBadges);

export const useTabBadgeState = (): TabBadges => useContext(TabBadgesContext);

/** A reply or alert in the transcript that arrived while Chat was off screen. */
const isReply = (item: TranscriptItem) =>
  (item.kind === 'assistant' && item.done && item.text.trim() !== '')
  || item.kind === 'turnError'
  || item.kind === 'relayResult'
  || item.kind === 'advisor'
  || (item.kind === 'notice' && item.level === 'error');

const isIndependentAlert = (item: TranscriptItem) =>
  item.kind === 'relayResult' || item.kind === 'advisor' || (item.kind === 'notice' && item.level === 'error');

/** Where the transcript stood when Chat left the screen: the last message's reply can still grow, so it is scanned again from there. */
function chatMark(sessionId: string | undefined, revision: number, items: TranscriptItem[]) {
  const start = items.findLastIndex(item => item.kind === 'user') + 1;
  return { sessionId, revision, start, replies: new Set(items.slice(start).filter(isReply).map(item => item.key)) };
}

function recordSeen(current: ReadonlySet<string>, keys: readonly string[]): ReadonlySet<string> {
  const next = new Set(current);
  for (const key of keys) { next.delete(key); next.add(key); }
  for (const key of next) { if (next.size <= SEEN_LIMIT) break; next.delete(key); }
  return next;
}

/** Drop keys that are no longer active so recurring states (e.g. mcp-restart, takeoverPending) alert again when they recur. */
function pruneSeen(current: ReadonlySet<string>, activeKeys: readonly string[]): ReadonlySet<string> {
  if (current.size === 0) return current;
  const active = new Set(activeKeys);
  let removed = false;
  for (const key of current) { if (!active.has(key)) { removed = true; break; } }
  if (!removed) return current;
  const next = new Set<string>();
  for (const key of current) if (active.has(key)) next.add(key);
  return next;
}

function countUnseen(keys: readonly string[], seen: ReadonlySet<string>): number {
  const unique = new Set(keys);
  let count = 0;
  for (const key of unique) if (!seen.has(key)) count++;
  return count;
}

const FAILED_BG_STATUS = new Set(['failed', 'error', 'cancelled', 'aborted', 'stopped']);

function agentRoleKeys(agents: AgentsStatePayload | null): string[] {
  if (!agents) return [];
  const keys: string[] = [];
  for (const role of agents.roles) {
    if (role.error) keys.push(`role-error:${role.scope}:${role.name}:${role.error}`);
  }
  for (const diag of agents.diagnostics ?? []) {
    keys.push(`agents-diag:${diag}`);
  }
  if (agents.main?.restartRequired) keys.push('main-role-restart');
  return keys;
}

function remoteMessengerKeys(remote: RemoteState | null): string[] {
  if (!remote) return [];
  const keys: string[] = [];
  for (const c of remote.connectors) {
    if (c.state === 'error') keys.push(`remote-conn:${c.id}:error:${c.detail ?? ''}`);
    if (c.lease?.takeoverPending) keys.push(`remote-takeover:${c.id}`);
  }
  for (const a of remote.activity) {
    if (a.level === 'error') keys.push(`remote-activity:${a.at}:${a.connector}:${a.kind}:${a.text}`);
  }
  return keys;
}

export interface TabBadgeOptions {
  root?: string;
  workVisible?: boolean;
  historyView?: HistoryView;
  agentsRolesVisible?: boolean;
  skillsVisible?: boolean;
  mcpVisible?: boolean;
  knowledgeVisible?: boolean;
  rulesVisible?: boolean;
  remoteVisible?: boolean;
  agents?: AgentsStatePayload | null;
  remote?: RemoteState | null;
  toolsSubKeys?: ToolsSubKeys;
}

/**
 * The red counts on the tab headers (docs/screen-guide.md "탭 막대"); the active tab header shows none. In memory, this page only.
 * Sub-tab counts stay exposed so the active tab can mark the exact chip containing unseen items.
 */
export function useTabBadges(
  tab: ShellTab,
  chat: { sessionId?: string; items: TranscriptItem[]; replaying: boolean; replayRevision: number; requests: number },
  options: TabBadgeOptions = {},
): TabBadges {
  const { sessionId, items, replaying, replayRevision, requests } = chat;
  const root = options.root ?? '';
  const workVisible = options.workVisible ?? tab === 'work';
  const agentsRolesVisible = options.agentsRolesVisible ?? false;
  const { historyView } = options;
  const agentsRunningVisible = historyView === 'all' || historyView === 'tasks';
  const skillsVisible = options.skillsVisible ?? false;
  const mcpVisible = options.mcpVisible ?? false;
  const knowledgeVisible = options.knowledgeVisible ?? false;
  const rulesVisible = options.rulesVisible ?? false;
  const remoteVisible = options.remoteVisible ?? tab === 'remote';
  const toolsSubKeys = options.toolsSubKeys ?? EMPTY_TOOLS_SUB_KEYS;

  // ---- Chat ----
  const away = tab !== 'chat';
  const itemsRef = useRef(items); itemsRef.current = items;
  const [chatSeen, setChatSeen] = useState(() => chatMark(sessionId, replayRevision, items));
  useLayoutEffect(() => { if (away) setChatSeen(chatMark(sessionId, replayRevision, itemsRef.current)); }, [away, sessionId, replayRevision, replaying]);
  let replies = 0;
  if (away && !replaying && chatSeen.sessionId === sessionId && chatSeen.revision === replayRevision && chatSeen.start <= items.length) {
    let answered = false;
    for (let index = chatSeen.start; index < items.length; index++) {
      const item = items[index]!;
      if (item.kind === 'user') answered = false;
      else if (isIndependentAlert(item)) { if (!chatSeen.replies.has(item.key)) replies++; }
      else if (!answered && isReply(item) && !chatSeen.replies.has(item.key)) { replies++; answered = true; }
    }
  }

  // ---- Work, Agents, Tools, Remote ----
  const rootRef = useRef(root);
  const work = useWorkSnapshot();
  const workKeys = useMemo(() => workBadgeKeys(work), [work]);
  const bgFailures = useMemo(() => {
    const background = work.background;
    if (!background) return [];
    const sameSession = background.state === 'live'
      ? (!background.sessionId || (!!sessionId && background.sessionId === sessionId))
      : (!!sessionId && background.sessionId === sessionId);
    if (!sameSession) return [];
    return background.jobs.filter(job => isCurrentJob(background, job) && FAILED_BG_STATUS.has(job.status.toLowerCase()));
  }, [work.background, sessionId]);
  const bgFailureKeys = useMemo(() => bgFailures.map(job => `bg:${job.id}:${job.status}`), [bgFailures]);
  const roleKeys = useMemo(() => agentRoleKeys(options.agents ?? null), [options.agents]);
  const remoteKeys = useMemo(() => remoteMessengerKeys(options.remote ?? null), [options.remote]);

  const knowledge = useKnowledge();
  const knowledgeKeys = useMemo(() => knowledgeBadgeKeys({
    ready: knowledge.ready,
    items: knowledge.items,
    migration: knowledge.migration,
    summaryJob: knowledge.summaryJob,
    notice: knowledge.notice,
  }), [knowledge.ready, knowledge.items, knowledge.migration, knowledge.summaryJob, knowledge.notice]);

  const [workSeen, setWorkSeen] = useState<ReadonlySet<string>>(() => new Set());
  const [agentRolesSeen, setAgentRolesSeen] = useState<ReadonlySet<string>>(() => new Set());
  const [agentRunningSeen, setAgentRunningSeen] = useState<ReadonlySet<string>>(() => new Set());
  const [skillsSeen, setSkillsSeen] = useState<ReadonlySet<string>>(() => new Set());
  const [mcpSeen, setMcpSeen] = useState<ReadonlySet<string>>(() => new Set());
  const [knowledgeSeen, setKnowledgeSeen] = useState<ReadonlySet<string>>(() => new Set());
  const [rulesSeen, setRulesSeen] = useState<ReadonlySet<string>>(() => new Set());
  const [remoteSeen, setRemoteSeen] = useState<ReadonlySet<string>>(() => new Set());

  useEffect(() => {
    const unchanged = rootRef.current === root || (!!rootRef.current && !!root && sameRoot(rootRef.current, root));
    if (unchanged) return;
    rootRef.current = root;
    setWorkSeen(new Set());
    setAgentRolesSeen(new Set());
    setAgentRunningSeen(new Set());
    setSkillsSeen(new Set());
    setMcpSeen(new Set());
    setKnowledgeSeen(new Set());
    setRulesSeen(new Set());
  }, [root]);

  const syncSeen = (
    visible: boolean,
    readyToPrune: boolean,
    keys: readonly string[],
    seen: ReadonlySet<string>,
    setSeen: (fn: (prev: ReadonlySet<string>) => ReadonlySet<string>) => void,
  ) => {
    if (visible) {
      if (!keys.every(key => seen.has(key))) setSeen(prev => recordSeen(prev, keys));
      return;
    }
    if (!readyToPrune || seen.size === 0) return;
    const pruned = pruneSeen(seen, keys);
    if (pruned !== seen) setSeen(() => pruned);
  };
  useEffect(() => {
    // A category never acknowledges unrelated failures in Work, Agents or Remote.
    if (historyView === 'all' || historyView === 'automation' || historyView === 'workflow') {
      const workflows = new Set(work.automationRuns.filter(run => run.workflowId || run.ruleId?.startsWith('workflow:')).map(run => `automation:${run.id}:${run.status}`));
      const shown = workKeys.filter(key => key.startsWith('hook:') ? historyView !== 'workflow'
        : key.startsWith('automation:') && (historyView === 'all' || workflows.has(key) === (historyView === 'workflow')));
      syncSeen(true, true, shown, workSeen, setWorkSeen);
    } else syncSeen(workVisible, true, workKeys, workSeen, setWorkSeen);
  }, [workVisible, historyView, work.automationRuns, workKeys, workSeen]);
  useEffect(() => syncSeen(agentsRolesVisible, options.agents != null, roleKeys, agentRolesSeen, setAgentRolesSeen), [agentsRolesVisible, options.agents, roleKeys, agentRolesSeen]);
  useEffect(() => {
    if (historyView === 'agent' || historyView === 'team') {
      const shown = bgFailures.filter(job => !!job.team === (historyView === 'team'));
      syncSeen(true, true, shown.map(job => `bg:${job.id}:${job.status}`), agentRunningSeen, setAgentRunningSeen);
    } else {
      const bg = work.background;
      const ready = bg?.state === 'live'
        ? (!bg.sessionId || (!!sessionId && bg.sessionId === sessionId))
        : (bg?.state === 'unavailable' && !!sessionId && bg.sessionId === sessionId);
      syncSeen(agentsRunningVisible, ready, bgFailureKeys, agentRunningSeen, setAgentRunningSeen);
    }
  }, [agentsRunningVisible, historyView, work.background, sessionId, bgFailures, bgFailureKeys, agentRunningSeen]);
  useEffect(() => syncSeen(skillsVisible, true, toolsSubKeys.skills, skillsSeen, setSkillsSeen), [skillsVisible, toolsSubKeys.skills, skillsSeen]);
  useEffect(() => syncSeen(mcpVisible, true, toolsSubKeys.mcp, mcpSeen, setMcpSeen), [mcpVisible, toolsSubKeys.mcp, mcpSeen]);
  useEffect(() => syncSeen(knowledgeVisible, knowledge.ready, knowledgeKeys, knowledgeSeen, setKnowledgeSeen), [knowledgeVisible, knowledge.ready, knowledgeKeys, knowledgeSeen]);
  useEffect(() => syncSeen(rulesVisible, true, toolsSubKeys.rules, rulesSeen, setRulesSeen), [rulesVisible, toolsSubKeys.rules, rulesSeen]);
  useEffect(() => {
    const activity = historyView === 'all' || historyView === 'remote';
    syncSeen(remoteVisible || activity, options.remote != null, activity ? remoteKeys.filter(key => key.startsWith('remote-activity:')) : remoteKeys, remoteSeen, setRemoteSeen);
  }, [remoteVisible, historyView, options.remote, remoteKeys, remoteSeen]);

  const unseenWork = useMemo(() => countUnseen(workKeys, workSeen), [workKeys, workSeen]);
  const unseenAgentRoles = useMemo(() => countUnseen(roleKeys, agentRolesSeen), [roleKeys, agentRolesSeen]);
  const unseenAgentRunning = useMemo(() => countUnseen(bgFailureKeys, agentRunningSeen), [bgFailureKeys, agentRunningSeen]);
  const unseenSkills = useMemo(() => countUnseen(toolsSubKeys.skills, skillsSeen), [toolsSubKeys.skills, skillsSeen]);
  const unseenMcp = useMemo(() => countUnseen(toolsSubKeys.mcp, mcpSeen), [toolsSubKeys.mcp, mcpSeen]);
  const unseenKnowledge = useMemo(() => countUnseen(knowledgeKeys, knowledgeSeen), [knowledgeKeys, knowledgeSeen]);
  const unseenRules = useMemo(() => countUnseen(toolsSubKeys.rules, rulesSeen), [toolsSubKeys.rules, rulesSeen]);
  const unseenRemoteMessenger = useMemo(() => countUnseen(remoteKeys, remoteSeen), [remoteKeys, remoteSeen]);

  return useMemo(() => ({
    chat: tab === 'chat' ? 0 : requests + replies,
    work: tab === 'work' ? 0 : unseenWork,
    agents: tab === 'agents' ? 0 : unseenAgentRoles + unseenAgentRunning,
    tools: tab === 'tools' ? 0 : unseenSkills + unseenMcp + unseenKnowledge + unseenRules,
    remote: tab === 'remote' ? 0 : unseenRemoteMessenger,
    unseenAgentRoles: agentsRolesVisible ? 0 : unseenAgentRoles,
    unseenAgentRunning: agentsRunningVisible ? 0 : unseenAgentRunning,
    unseenSkills: skillsVisible ? 0 : unseenSkills,
    unseenMcp: mcpVisible ? 0 : unseenMcp,
    unseenKnowledge: knowledgeVisible ? 0 : unseenKnowledge,
    unseenRules: rulesVisible ? 0 : unseenRules,
    unseenRemoteMessenger: remoteVisible ? 0 : unseenRemoteMessenger,
  }), [
    tab, requests, replies,
    unseenWork, unseenAgentRoles, unseenAgentRunning,
    unseenSkills, unseenMcp, unseenKnowledge, unseenRules,
    unseenRemoteMessenger,
    agentsRolesVisible, agentsRunningVisible,
    skillsVisible, mcpVisible, knowledgeVisible, rulesVisible, remoteVisible,
  ]);
}

export function TabBadgesProvider({
  tab, chat, options, children,
}: {
  tab: ShellTab;
  chat: { sessionId?: string; items: TranscriptItem[]; replaying: boolean; replayRevision: number; requests: number };
  options: TabBadgeOptions;
  children: ReactNode;
}) {
  const badges = useTabBadges(tab, chat, options);
  return createElement(TabBadgesContext.Provider, { value: badges }, children);
}
