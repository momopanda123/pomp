import { useCallback, useEffect, useLayoutEffect, useMemo, useReducer, useRef, useState, type ComponentProps, type ReactNode } from 'react';
import { roleTitle } from './bundledDescriptions';
import { engineAbortText } from './engineAbortText';
import { emptyComposer, hasDraftInput, requestScopeError } from './composerState';
import { withChatUsage } from './chatUsage';
import { USAGE_REPLY_TIMEOUT_MS } from './usage';
import { Composer, type AppCommand } from './components/Composer';
import type { ComposerInputElement } from './components/AttachmentInputElement';
import { ConnectionBanner } from './components/ConnectionBanner';
import { WorkspaceTrustCard } from './components/WorkspaceTrustCard';
import { GenericDialog, PermissionDialog, type DialogResponse } from './components/Dialogs';
import { GoalCard } from './components/GoalCard';
import { Transcript, type TranscriptJumpRequest, type TranscriptJumpTarget } from './components/Transcript';
import { RelayApprovals, relayRecipients } from './components/RelayApprovals';
import { BubbleActionsContext, canActOnBubble } from './components/BubbleFooter';
import { SessionHistory } from './components/SessionHistory';
import { SessionHeader } from './components/SessionHeader';
import { PartnerPicker, type OpenPartnerTab, type TabSwitch } from './components/PartnerPicker';
import { ChatQueue } from './components/ChatQueue';
import { LiveAgentProgress } from './components/LiveAgentProgress';
import { BtwPanel } from './components/BtwPanel';
import { availableWhileRequired, TabBar, type ShellTab } from './components/TabBar';
import { SetupPanel } from './components/SetupPanel';
import { RemotePanel, type RemoteView } from './components/RemotePanel';
import { HistoryPanel, HistoryProvider, type HistoryPosition, type HistoryView } from './components/HistoryPanel';
import { useRemoteChannels } from './remoteChannels';
import { AgentsPanel, type AgentsView } from './components/AgentsPanel';
import { WorkTab, type WorkView } from './components/work/WorkTab';
import { ToolsTab } from './components/tools/ToolsTab';
import { toolsTarget, type ToolsView } from './toolsViews';
import { newId } from './format';
import { useGoalCard } from './goalCard';
import { isAcpChat, ModeContext } from './modeContext';
import { useReasoningMode } from './reasoningMode';
import type { ConversationPartner, ConversationPlan } from './conversationProtocol';
import { AutoExpandThinkingContext, RemainingQuotaContext, useEscapeToComposer, useFileDrops, useGlobalErrorLogging, useHostFocusRedirect, useHostPump } from './hooks';
import { I18nContext, LocaleContext, makeTranslate, useLoadedLocale } from './i18n';
import { dialogResponseRejection, MAX_BTW_CHARS, MAX_GOAL_CHARS, permissionResponseRejection, promptRejection, type SendResult } from './limits';
import { requestFilePayload, send, WORKSPACE_TRUST_REQUIRED, type DraftRequestFile, type MessageAction, type MessageTarget, type PermissionDecision, type SendTarget, type WorkspaceFile } from './protocol';
import { matchesShortcut, normalizeShortcuts, vsKeyChord } from './shortcuts';
import { sameRoot } from './knowledge';
import { KnowledgeProvider } from './knowledgeState';
import { KnowledgeUpdates, useKnowledgeUpdate } from './components/tools/KnowledgeUpdateDialog';
import { sessionLabel, useSessionHistory } from './sessionHistory';
import { hasPersistent, isAcpSession, isSetupRequired, needsAccountRestart } from './setup';
import { useSetupCommands } from './setupCommands';
import { expectedEngineCommand, refusedAcpCommand } from './slashCommands';
import { btwPanel, btwTurns, editorSession, includesEditorContext, initialState, isBusy, reducer, type AppState, type AssistantItem, type RequestOutcome, type TurnErrorItem } from './state';
import { useWorkAttention } from './workAttention';
import { EMPTY_TOOLS_SUB_KEYS, TabBadgesProvider, useTabBadgeState, type TabBadgeOptions, type ToolsSubKeys } from './tabBadges';
import { createRoster } from './agentRoster';
import { OpenPartnerContext, RosterContext, targetPayload } from './teamsCache';
import { rememberPrompt } from './promptHistory';
import { forwardTurn, questionIsEarlier } from './forwardTurn';
import { useStatusReport } from './statusBar';
import { UndeliveredStatusBanner } from './components/UndeliveredStatusBanner';
import './styles/conversations.css';
import { Icon } from './components/Icon';

/** What a permission decision leaves in the transcript. */
const PERMISSION_OUTCOME: Record<PermissionDecision, RequestOutcome> = { allow: 'allow', deny: 'deny', alwaysAllow: 'always', allowForSession: 'session' };
const NO_PLANS: ConversationPlan[] = [];

function ShellBadges({ tab, toolsView, agentsView, remoteView, historyView, preview, root, chat, agents, remote, toolsSubKeys, children }: {
  tab: ShellTab;
  toolsView: ToolsView;
  agentsView: AgentsView;
  remoteView: RemoteView;
  historyView: HistoryView;
  preview: boolean;
  root: string;
  chat: { sessionId?: string; items: AppState['items']; replaying: boolean; replayRevision: number; requests: number };
  agents: TabBadgeOptions['agents'];
  remote: TabBadgeOptions['remote'];
  toolsSubKeys: ToolsSubKeys;
  children: ReactNode;
}) {
  const updateOpen = useKnowledgeUpdate()?.visible === true;
  const shown = !preview && !updateOpen;
  return <TabBadgesProvider tab={tab} chat={chat} options={{
    root,
    workVisible: tab === 'work' && shown,
    historyView: tab === 'history' && shown ? historyView : undefined,
    agentsRolesVisible: tab === 'agents' && agentsView === 'roles' && shown,
    skillsVisible: tab === 'tools' && toolsView === 'skills' && shown,
    mcpVisible: tab === 'tools' && toolsView === 'mcp' && shown,
    knowledgeVisible: tab === 'tools' && toolsView === 'knowledge' && shown,
    rulesVisible: tab === 'tools' && toolsView === 'rules' && shown,
    remoteVisible: tab === 'remote' && remoteView === 'messenger' && !updateOpen,
    agents,
    remote,
    toolsSubKeys,
  }}>
    {children}
  </TabBadgesProvider>;
}

function BadgedTabBar(props: Omit<ComponentProps<typeof TabBar>, 'badges'>) {
  return <TabBar {...props} badges={useTabBadgeState()} />;
}

export function App() {
  const [current, dispatch] = useReducer(reducer, initialState);
  // A language switch shows once its texts are loaded.
  const locale = useLoadedLocale(current.locale);
  const state = useMemo(() => locale === current.locale ? current : { ...current, locale }, [current, locale]);
  const inputRef = useRef<ComposerInputElement>(null);
  const [tab, setTab] = useState<ShellTab | 'login'>('chat');
  const [workView, setWorkView] = useState<WorkView>('progress');
  const [toolsView, setToolsView] = useState<ToolsView>('conversation');
  const [agentsView, setAgentsView] = useState<AgentsView>('roles');
  const [remoteView, setRemoteView] = useState<RemoteView>('messenger');
  const [{ view: historyView, role: historyRole, restore: historyRestore }, setHistoryRoute] = useState<{
    view: HistoryView; role?: string; restore?: HistoryPosition & { root: string; sessionId: string };
  }>({ view: 'all' });
  const [toolsSubKeys, setToolsSubKeys] = useState<ToolsSubKeys>(EMPTY_TOOLS_SUB_KEYS);
  const [accountsTopSeq, setAccountsTopSeq] = useState(0);
  const [listOpen, setListOpen] = useState(false);
  const listRef = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (!listOpen) return;
    const outside = (event: PointerEvent): void => {
      const target = event.target;
      if (target instanceof Node && listRef.current?.contains(target)) return;
      // Let the opener's click toggle the list once, including clicks on its SVG.
      if (target instanceof Element && target.closest('[aria-controls="conversation-list"]')) return;
      setListOpen(false);
    };
    document.addEventListener('pointerdown', outside, true);
    return () => document.removeEventListener('pointerdown', outside, true);
  }, [listOpen]);
  const [insertSkill, setInsertSkill] = useState<{ name: string; seq: number }>();
  const [insertText, setInsertText] = useState<{ text: string; seq: number }>();
  const [historyOpen, setHistoryOpen] = useState<{
    root: string; sessionId: string; requestId?: string; beforeReplay?: number; jump?: TranscriptJumpTarget;
  }>();
  const jumpSeq = useRef(0);
  const clearJumpTarget = useCallback((seq: number) => {
    setHistoryOpen(current => current?.jump?.seq === seq ? undefined : current);
  }, []);
  const [basketRequest] = useState(0);
  /** Agents tab "Message" on a role or team and `/agent name`: open (or switch to) that agent's or team's tab, its own conversation. */
  const openPartnerTab = useRef<OpenPartnerTab | null>(null);
  const translate = useMemo(() => makeTranslate(state.locale), [state.locale]);
  // One setup-command controller for the Accounts, Remote and Agents pages: an answer that arrives while its page is off screen is kept.
  const setupCmd = useSetupCommands(state.setupReplies, translate);
  // Messenger connections: subscribed before ui/ready is announced, so the state the host posts in reply to it is kept.
  const remote = useRemoteChannels(translate('remote.m.noReply'), translate('remote.m.failed'));
  useHostPump(dispatch); useEscapeToComposer(inputRef); useGlobalErrorLogging();
  useEffect(() => { document.documentElement.lang = state.locale; }, [state.locale]);

  const connected = state.bridge.state === 'running';
  const pendingSwitch = useRef<{ id: string; activating?: boolean } | undefined>(undefined);
  useFileDrops(() => translate('composer.dropUnsupported'), () => !!pendingSwitch.current || !!state.warmReplaySessionId);
  const recovering = state.session?.recoveryStatus === 'restoring';
  const recoveryFailed = state.session?.recoveryStatus === 'failed';
  const conversationReady = connected && !recovering && !recoveryFailed;
  const busy = isBusy(state);
  const setupRequired = isSetupRequired(state.bridge);
  const acp = isAcpSession(state.session);
  const workspaceKey = state.session?.workingDirectory ?? '';
  // Storage belongs to the host, not to an engine connection. Managed tabs can establish the root before a model is configured.
  const knowledgeRoot = workspaceKey || state.tabs?.root || '';
  const trustRequired = sameRoot(state.trustRequired?.root, knowledgeRoot) ? state.trustRequired : undefined;
  const knowledgeHost = !!knowledgeRoot && !!state.hello && !trustRequired && state.bridge.reason !== WORKSPACE_TRUST_REQUIRED;
  const plans = state.tabs && sameRoot(state.tabs.root, workspaceKey) ? state.tabs.plans : NO_PLANS;
  const attention = useWorkAttention(state.session, plans);
  const accountAttention = setupRequired
    || state.setup?.usage?.reports.some(report => report.limits.some(limit => limit.status === 'exhausted')) === true
    || state.setup?.localServers.some(server => server.status === 'offline') === true
    || state.setup?.localServerSyncPending === true
    || state.setup?.login.state === 'failed'
    || !!state.setup?.providersError
    || !!state.setup?.modelsError;
  const accountRestart = needsAccountRestart(state.setup);
  const restartReasons = useMemo(() => {
    const list: string[] = [];
    if (accountRestart) {
      list.push(translate('tab.restartReason.accounts'));
    }
    if (state.agents?.main?.restartRequired === true) {
      list.push(translate('tab.restartReason.agents'));
    }
    if (toolsSubKeys.mcp.includes('mcp-restart')) {
      list.push(translate('tab.restartReason.mcp'));
    }
    return list;
  }, [accountRestart, state.agents?.main?.restartRequired, toolsSubKeys.mcp, translate]);
  const permission = state.permissions[0]; const dialog = state.dialogs[0];
  const modal = permission !== undefined || dialog !== undefined;
  // The page's shortcuts (Tools > Options > Pomp > Shortcuts).
  const shortcuts = useMemo(() => normalizeShortcuts(state.hello?.shortcuts), [state.hello?.shortcuts]);
  // Editor ↔ chat focus: keystrokes inside the WebView never reach Visual Studio's key bindings, so the page sends the host-chrome
  // message itself for the same chord the IDE binding uses (Tools > Options > Pomp > Shortcuts).
  useEffect(() => {
    const onKeyDown = (event: KeyboardEvent): void => {
      if (!matchesShortcut(event, shortcuts.toggleFocus)) return;
      event.preventDefault();
      event.stopPropagation();
      send('ui/toggleFocus', {});
    };
    window.addEventListener('keydown', onKeyDown, true);
    return () => window.removeEventListener('keydown', onKeyDown, true);
  }, [shortcuts.toggleFocus]);
  // Visual Studio keys (F5 starts debugging, Ctrl+Shift+B builds): the page passes on the ones nothing in it handled and that are not
  // its own shortcuts; the host runs the command Visual Studio binds to them. Bubbling, so a field or a panel that uses the key wins.
  useEffect(() => {
    const pageChords: readonly string[] = Object.values(shortcuts);
    const onKeyDown = (event: KeyboardEvent): void => {
      if (event.defaultPrevented) return;
      const chord = vsKeyChord(event);
      if (chord === null || pageChords.includes(chord)) return;
      event.preventDefault();
      send('ui/vsKey', { chord });
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [shortcuts]);
  const activation = state.tabActivation;
  const navigationPending = state.pendingNewSession !== undefined || state.switchingFrom !== undefined || state.pendingMessageAction !== undefined || activation !== undefined;
  const newSessionPending = navigationPending || !!state.warmReplaySessionId;
  // A failed queue send is reported in the VS status bar (and the POMP log), not between the queue and the input.
  useStatusReport(state.sendError ? engineAbortText(state.sendError, translate) : null);
  const sessionId = state.session?.sessionId;
  useEffect(() => {
    // Only the conversation opened from History inherits its return position.
    setHistoryRoute(route => {
      if (route.restore?.root === workspaceKey && route.restore.sessionId === sessionId) return route;
      return route.view === 'all' && !route.restore ? route : { view: 'all' };
    });
  }, [workspaceKey, sessionId]);
  const goal = useGoalCard(workspaceKey, sessionId ?? '');
  const scopedTabs = state.tabs && sameRoot(state.tabs.root, workspaceKey) && sessionId && state.tabs.sessionId === sessionId && state.tabs.partner.kind !== 'main' ? state.tabs : null;
  const acpChat = isAcpChat(state.session, state.setup?.currentModel);
  const agents = useMemo(() => createRoster(state.agents, acpChat), [state.agents, acpChat]);
  const partnerName = useMemo(() => {
    if (!scopedTabs) return;
    const { kind, id } = scopedTabs.partner;
    return kind === 'agent' ? roleTitle(agents.role(id), translate, id)
      : scopedTabs.title || agents.source?.teams.find(team => team.id === id)?.title || id;
  }, [agents, scopedTabs, translate]);
  const selectTarget = useCallback((target?: SendTarget) => dispatch({ type: 'selectTarget', target }), []);
  // Only the display follows the click. Commands, request IDs, live events and draft ownership keep using real host state.
  const roster = state.tabs && sameRoot(state.tabs.root, workspaceKey) ? state.tabs : null;
  const openChatWithJump = useCallback((id: string, position: HistoryPosition, jump?: TranscriptJumpRequest) => {
    const requestId = pendingSwitch.current?.id;
    setHistoryRoute(route => ({ ...route, restore: { ...position, root: workspaceKey, sessionId: id } }));
    setHistoryOpen({ sessionId: id, root: workspaceKey, requestId, beforeReplay: requestId ? state.replayRevision : undefined,
      jump: jump ? { ...jump, seq: ++jumpSeq.current } : undefined });
    setTab('chat');
    setListOpen(false);
  }, [workspaceKey, state.replayRevision]);
  // A saved conversation can have no tab yet. Never show the sender under the destination's header.
  const savedPreview = historyOpen?.requestId && navigationPending && !activation &&
    (!state.pendingNewSession || historyOpen.requestId === state.pendingNewSession) ? historyOpen.sessionId : undefined;
  const preview = !!activation || !!state.warmReplaySessionId || !!savedPreview;
  const previewId = activation ? activation.desired : state.warmReplaySessionId ?? savedPreview;
  const previewRow = preview && previewId
    ? roster?.tabs.find(row => row.sessionId === previewId) ?? roster?.backgroundSessions?.find(row => row.sessionId === previewId)
    : undefined;
  const knownPreview = previewId && (previewRow || previewId === savedPreview) ? previewId : undefined;
  const snapshot = knownPreview ? state.warmTabs?.get(knownPreview) : undefined;
  const shownId = preview ? knownPreview : sessionId;
  const historyItems = preview ? snapshot?.items ?? initialState.items : state.items;
  const usageEntry = shownId ? state.chatUsage?.entries.get(shownId) : undefined;
  const transcriptItems = useMemo(() => withChatUsage(historyItems, usageEntry), [historyItems, usageEntry]);
  const usageRequest = state.chatUsage?.pending;
  const usageRequestId = usageRequest?.id, postUsage = usageRequest?.post;
  useEffect(() => {
    if (!usageRequestId) return;
    if (postUsage && !send('setup/command', { action: 'listUsage', requestId: usageRequestId })) {
      dispatch({ type: 'chatUsageFailed', id: usageRequestId, reason: 'error.hostUnavailable' });
      return;
    }
    const timer = window.setTimeout(() => dispatch({ type: 'chatUsageFailed', id: usageRequestId, reason: 'slash.usageTimedOut' }), USAGE_REPLY_TIMEOUT_MS);
    return () => window.clearTimeout(timer);
  }, [usageRequestId, postUsage]);
  const shownPartner = preview ? previewRow?.partner : roster?.sessionId === sessionId ? roster?.partner : roster?.tabs.find(row => row.sessionId === sessionId)?.partner;
  const switchingDraft = preview ? { sessionId: savedPreview ? undefined : knownPreview, draft: knownPreview === state.composerTab ? state.composer
    : knownPreview && Object.hasOwn(state.drafts, knownPreview) ? state.drafts[knownPreview]! : emptyComposer } : undefined;
  function postTab(command: TabSwitch): boolean {
    const requestId = newId();
    pendingSwitch.current = { id: requestId, activating: command.action === 'activate' };
    if (!send('conversation/tab', { ...command, requestId })) { pendingSwitch.current = undefined; dispatch({ type: 'localNotice', level: 'error', message: makeTranslate(latest.current.locale)('error.hostUnavailable') }); return false; }
    dispatch({ type: 'newSessionRequested', requestId, activate: command.action === 'activate' ? command.sessionId : undefined });
    setListOpen(false); return true;
  }
  function switchTab(command: TabSwitch): boolean {
    if (command.action === 'activate') {
      if (!command.sessionId) return false;
      pendingPartnerFocus.current = undefined;
      if (pendingSwitch.current?.activating) {
        dispatch({ type: 'chooseTab', requestId: pendingSwitch.current.id, target: command.sessionId });
        return true;
      }
      if (command.sessionId === latest.current.session?.sessionId) return true;
    }
    return canSwitchTab() && postTab(command);
  }
  const pendingPartnerFocus = useRef<ConversationPartner | undefined>(undefined);
  const openPartner = useCallback((target: SendTarget, defer = true): SendResult => {
    // A running subagent has no tab of its own.
    if (target.kind === 'instance') return { ok: false, reason: 'notified' };
    const partner: ConversationPartner = target.kind === 'main' ? { kind: 'main' } : { kind: target.kind, id: target.id };
    if (!defer && pendingSwitch.current) return { ok: false, reason: 'busy' };
    const result: SendResult = openPartnerTab.current?.(partner, defer) ?? { ok: false, reason: 'busy' };
    if (!result.ok) return result;
    pendingPartnerFocus.current = partner;
    setTab('chat'); setListOpen(false);
    return { ok: true };
  }, []);
  const latest = useRef(state); latest.current = state;
  const activeTab = tab === 'login' || (setupRequired && !availableWhileRequired(tab, knowledgeHost)) ? 'accounts' : tab;
  useEffect(() => {
    // The mounted log owns the anchor now, including while waiting for a delayed snapshot.
    if (activeTab === 'history' && !preview && historyRestore)
      setHistoryRoute(route => route.restore === historyRestore ? { view: route.view, role: route.role } : route);
  }, [activeTab, preview, historyRestore]);
  const discardOpen = historyOpen && (activeTab !== 'chat' || !connected || recoveryFailed || workspaceKey !== historyOpen.root ||
    (state.pendingNewSession && state.pendingNewSession !== historyOpen.requestId) ||
    (activation && activation.desired !== historyOpen.sessionId) ||
    (!newSessionPending && (sessionId !== historyOpen.sessionId || !historyOpen.jump)));
  useEffect(() => { if (discardOpen) setHistoryOpen(undefined); }, [discardOpen]);
  const jumpTarget = !discardOpen && !newSessionPending && !recovering && !state.replaying &&
    historyOpen?.beforeReplay !== state.replayRevision ? historyOpen?.jump : undefined;
  // Approvals and questions of this conversation, of other tabs, and of hidden background sessions (plus unseen completed background work).
  const backgroundSessions = !state.tabs || !sameRoot(state.tabs.root, workspaceKey) ? [] : (state.tabs.backgroundSessions ?? []);
  const activePartner = shownPartner ?? scopedTabs?.partner ?? { kind: 'main' as const };
  const partnerBackgroundSessions = backgroundSessions.filter(item =>
    item.sessionId !== shownId && item.partner.kind === activePartner.kind && (activePartner.kind === 'main' || item.partner.id === activePartner.id));
  const backgroundWaiting = !state.tabs || !sameRoot(state.tabs.root, workspaceKey) ? 0
    : state.tabs.tabs.filter(item => item.waiting && item.sessionId !== sessionId).length
      + backgroundSessions.filter(item => item.waiting && item.sessionId !== sessionId).length;
  const backgroundUnseenDone = backgroundSessions.filter(item => item.completedUnseen && !item.waiting && !item.isRunning && item.sessionId !== sessionId).length;
  const chatBadgeInput = useMemo(() => ({
    sessionId, items: state.items, replaying: state.replaying, replayRevision: state.replayRevision,
    requests: state.permissions.length + state.dialogs.length + Math.max(backgroundWaiting, state.relayApprovals.length) + backgroundUnseenDone,
  }), [sessionId, state.items, state.replaying, state.replayRevision, state.permissions.length, state.dialogs.length, backgroundWaiting, state.relayApprovals.length, backgroundUnseenDone]);
  const activeTabRef = useRef(activeTab); activeTabRef.current = activeTab;
  const chatShown = useCallback(() => activeTabRef.current === 'chat', []);
  useHostFocusRedirect(inputRef, chatShown);
  useEffect(() => {
    const stopHiddenCapture = () => {
      if (latest.current.dictation && latest.current.dictation.state !== 'idle')
        send('dictation/set', { requestId: newId(), on: false });
    };
    if (activeTab !== 'chat') stopHiddenCapture();
    const onVisibility = () => { if (document.hidden) stopHiddenCapture(); };
    document.addEventListener('visibilitychange', onVisibility);
    window.addEventListener('pagehide', stopHiddenCapture);
    return () => {
      document.removeEventListener('visibilitychange', onVisibility);
      window.removeEventListener('pagehide', stopHiddenCapture);
    };
  }, [activeTab, state.dictation?.captureId]);
  const wasRequired = useRef(false);
  useEffect(() => {
    if (setupRequired) setTab(current => current === 'tools' && knowledgeHost ? current : 'accounts');
    else if (wasRequired.current) setTab(current => current === 'tools' ? current : 'chat');
    wasRequired.current = setupRequired;
  }, [setupRequired]);
  const focused = useRef(false);
  /** The tab bar's arrow keys moved to Chat: the focus stays in the tab list (its own navigation) instead of going to the composer. */
  const chatByTabKeys = useRef(false);
  useEffect(() => {
    const byKeys = chatByTabKeys.current;
    chatByTabKeys.current = false;
    if (!connected || activeTab !== 'chat') { focused.current = false; return; }
    if (focused.current) return;
    focused.current = true;
    if (byKeys || goal.card) return;
    const frame = window.requestAnimationFrame(() => inputRef.current?.focus());
    return () => { window.cancelAnimationFrame(frame); focused.current = false; };
  }, [connected, activeTab]);
  useEffect(() => {
    const requested = pendingPartnerFocus.current;
    if (!requested || state.tabs?.pendingAction || state.tabs?.sessionId !== sessionId || state.tabs?.partner.kind !== requested.kind
      || state.tabs?.partner.id !== requested.id || activeTab !== 'chat') return;
    pendingPartnerFocus.current = undefined;
    window.requestAnimationFrame(() => { if (activeTabRef.current === 'chat') inputRef.current?.focus(); });
  }, [state.tabs, sessionId, activeTab]);

  /** A message while a reply runs is queued, also a question sent from the code editor. */
  const sending = useRef(false); const queueSubmitting = useRef<string | undefined>(undefined);
  const modeLocked = useRef(false);
  const modes = useReasoningMode(state, agents.role, dispatch, translate,
    conversationReady && !busy && !modal && !newSessionPending && !state.pendingMessageAction && !state.tabs?.pendingAction
      && !state.session?.hasPendingAsyncWork && !state.pendingQueued.some(item => !item.failed) && !state.queue.items.length
      && !goal.card && !attention.terminal && (!roster || roster.sessionId === sessionId),
    modeLocked, () => !!pendingSwitch.current || sending.current || !!queueSubmitting.current);
  const refuseScope = (files: DraftRequestFile[]): boolean => {
    const reason = requestScopeError(files, latest.current.hello?.workTargets);
    if (!reason) return false;
    dispatch({ type: 'localNotice', level: 'warning', message: makeTranslate(latest.current.locale)(reason) });
    return true;
  };
  const sendMessage = useCallback((text: string, attachments: WorkspaceFile[] = [], clearDraft = false, target?: SendTarget | null | 'local', preserveDraftTarget = false, includeEditorContext?: boolean, requestFiles: DraftRequestFile[] = [], editorOwner?: string, restoreMode?: 'normal' | 'ultra', snapshot?: string, readOnly?: boolean): SendResult => {
    const current = latest.current;
    if (modeLocked.current) return { ok: false, reason: 'busy' };
    if (requestFiles.length && (!text.trim() || refuseScope(requestFiles))) return { ok: false, reason: 'notified' };
    // Check the actual outgoing text, not just the outer command: /agent, /team and /steer unwrap their message first.
    const editorSnapshot = requestFiles.length ? undefined : snapshot ?? (clearDraft ? current.composer.editorSnapshot : undefined);
    readOnly ??= clearDraft ? current.composer.readOnly : undefined;
    if (current.hello?.workTargets !== true && (readOnly || editorSnapshot)) {
      dispatch({ type: 'localNotice', level: 'warning', message: makeTranslate(current.locale)('composer.unsupportedScope') });
      return { ok: false, reason: 'notified' };
    }
    if ((requestFiles.length || editorSnapshot || readOnly) && text.trimStart().startsWith('/')) {
      dispatch({ type: 'localNotice', level: 'warning', message: makeTranslate(current.locale)('composer.filesCommand') });
      return { ok: false, reason: 'notified' };
    }
    const destination = target === undefined ? current.composer.selectedTarget : target === 'local' ? undefined : target ?? undefined;
    if (readOnly && destination?.kind === 'instance') {
      dispatch({ type: 'localNotice', level: 'warning', message: makeTranslate(current.locale)('composer.invalidPrefill') });
      return { ok: false, reason: 'notified' };
    }
    const expectedCommand = isAcpSession(current.session) ? undefined : expectedEngineCommand(text, current.commands.commands);
    if (expectedCommand && destination) {
      dispatch({ type: 'localNotice', level: 'warning', message: makeTranslate(current.locale)('slash.remoteTarget') });
      return { ok: false, reason: 'notified' };
    }
    const refusedCommand = isAcpChat(current.session, current.setup?.currentModel) ? refusedAcpCommand(text, current.commands.commands, isAcpSession(current.session)) : undefined;
    if (refusedCommand) {
      dispatch({ type: 'localNotice', level: 'warning', message: makeTranslate(current.locale)('setup.acp.unsupported', { control: `/${refusedCommand}` }) });
      return { ok: false, reason: 'notified' };
    }
    const queued = current.phase === 'running' || current.session?.isStreaming === true;
    if (pendingSwitch.current || current.warmReplaySessionId || (!queued && sending.current) || queueSubmitting.current || current.replaying || current.phase === 'sending' || current.pendingNewSession !== undefined || current.permissions.length > 0 || current.dialogs.length > 0) return { ok: false, reason: 'busy' };
    if (current.bridge.state !== 'running') return { ok: false, reason: 'hostUnavailable' };
    if (current.session?.recoveryStatus === 'restoring' || current.session?.recoveryStatus === 'failed') return { ok: false, reason: 'busy' };
    if (editorOwner !== undefined && editorOwner !== editorSession(current)) return { ok: false, reason: 'busy' };
    const id = newId();
    const message = { clientMessageId: id, sessionId: current.session?.sessionId, text, ...(expectedCommand ? { expectedCommand } : {}), includeEditorContext: !requestFiles.length && (!!editorSnapshot || (includeEditorContext ?? includesEditorContext(current))),
      ...(editorSnapshot ? { editorSnapshot } : {}),
      ...(readOnly ? { readOnly: true } : {}),
      ...(restoreMode ? { restoreMode } : {}),
      ...(requestFiles.length ? { requestFiles: requestFiles.map(requestFilePayload) } : {}),
      ...(attachments.length > 0 ? { attachments: attachments.map(file => ({ path: file.fullPath })) } : {}), ...(target === 'local' ? { main: true as const } : targetPayload(destination)) };
    const rejection = promptRejection(text, { type: 'chat/send', payload: message }, attachments.map(file => file.fullPath));
    if (rejection) return { ok: false, ...rejection };
    if (queued) queueSubmitting.current = id; else sending.current = true;
    if (!send('chat/send', message)) { sending.current = false; queueSubmitting.current = undefined; return { ok: false, reason: 'hostUnavailable' }; }
    dispatch({ type: 'userSend', id, at: Date.now(), text, attachments, requestFiles, clearDraft, target: destination, preserveDraftTarget, queued, editorSnapshot, readOnly: message.readOnly });
    // Never persist untitled code in workspace-wide localStorage or recall a question without its captured context.
    if (!editorSnapshot) rememberPrompt(current.session?.workingDirectory ?? '', text, message.requestFiles, clearDraft ? current.composer.attachments : attachments, message.readOnly);
    return { ok: true };
  }, []);
  useEffect(() => { if (!busy) sending.current = false; }, [busy, state.pendingSends]);
  useEffect(() => {
    if (queueSubmitting.current && !state.pendingQueued.some(item => item.clientMessageId === queueSubmitting.current && !item.failed)) queueSubmitting.current = undefined;
  }, [state.pendingQueued]);
  useEffect(() => {
    const timers = state.pendingQueued.filter(item => !item.failed).map(item => window.setTimeout(() => dispatch({ type: 'queueSendUnconfirmed', id: item.clientMessageId }), 15000));
    return () => timers.forEach(window.clearTimeout);
  }, [state.pendingQueued]);
  /**
   * `/steer`: while the agent works the text goes to it now (`chat/steer`), else it is an ordinary send. No bubble before the host's
   * `chat/steered`; until then the message is tracked like a queued send, so a refusal or a lost answer gives the text and files back.
   */
  const steerMessage = useCallback((text: string, attachments: WorkspaceFile[] = [], requestFiles: DraftRequestFile[] = []): SendResult => {
    const current = latest.current;
    if (requestFiles.length && (!text.trim() || refuseScope(requestFiles))) return { ok: false, reason: 'notified' };
    // The working agent cannot inherit a new recipient or a more restrictive policy mid-turn.
    if (current.composer.readOnly || current.composer.selectedTarget || text.trimStart().startsWith('/') || !(current.phase === 'running' || current.session?.isStreaming === true)) return sendMessage(text, attachments, true, undefined, false, undefined, requestFiles);
    if (current.bridge.state !== 'running') return { ok: false, reason: 'hostUnavailable' };
    if (pendingSwitch.current || current.warmReplaySessionId || current.replaying || current.pendingNewSession !== undefined || current.session?.recoveryStatus === 'restoring' || current.session?.recoveryStatus === 'failed') return { ok: false, reason: 'busy' };
    const editorSnapshot = requestFiles.length ? undefined : current.composer.editorSnapshot;
    const message = { clientMessageId: newId(), sessionId: current.session?.sessionId, text, includeEditorContext: !requestFiles.length && includesEditorContext(current),
      ...(editorSnapshot ? { editorSnapshot } : {}),
      ...(requestFiles.length ? { requestFiles: requestFiles.map(requestFilePayload) } : {}),
      ...(attachments.length > 0 ? { attachments: attachments.map(file => ({ path: file.fullPath })) } : {}) };
    const rejection = promptRejection(text, { type: 'chat/send', payload: message }, attachments.map(file => file.fullPath));
    if (rejection) return { ok: false, ...rejection };
    if (!send('chat/steer', message)) return { ok: false, reason: 'hostUnavailable' };
    dispatch({ type: 'userSend', id: message.clientMessageId, at: Date.now(), text, attachments, requestFiles, clearDraft: true, queued: true, preserveDraftTarget: true, editorSnapshot });
    if (!editorSnapshot) rememberPrompt(current.session?.workingDirectory ?? '', text, message.requestFiles, current.composer.attachments);
    return { ok: true };
  }, [sendMessage]);
  /** Whether the side panel's topic has an answer on its way (or a question omp has not taken yet). */
  const btwRunning = (): boolean => { const panel = btwPanel(latest.current); return !!panel && (panel.pending !== undefined || btwTurns(panel.record).at(-1)?.status === 'running'); };
  /** Stops only the side panel's own answer; the conversation's run is never touched. */
  const cancelBtw = (): void => {
    const panel = btwPanel(latest.current);
    if (panel && btwRunning()) send('btw/cancel', { sessionId: latest.current.session?.sessionId, ...(panel.topicId ? { recordId: panel.topicId } : {}) });
  };
  /** Set while a panel opens for the user: one that only comes back with its conversation leaves the focus alone. */
  const btwOpened = useRef(false);
  /** `/btw [question]`: open a new side topic; only a nonempty question starts an engine request. */
  const openBtw = (question: string): SendResult => {
    if (pendingSwitch.current) return { ok: false, reason: 'busy' };
    if (latest.current.bridge.state !== 'running') return { ok: false, reason: 'hostUnavailable' };
    if (question.length > MAX_BTW_CHARS) return refuseCommand(translate('slash.btwTooLong'));
    cancelBtw();
    const pending = question ? { requestId: newId(), question } : undefined;
    if (pending && !send('btw/ask', { ...pending, sessionId: latest.current.session?.sessionId })) return { ok: false, reason: 'hostUnavailable' };
    btwOpened.current = !btwPanel(latest.current);
    dispatch({ type: 'btwOpen', pending });
    return { ok: true };
  };
  /** A follow-up in the panel's topic (a new topic when the first question never started one). */
  const askBtw = (question: string): boolean => {
    const panel = btwPanel(latest.current);
    if (!panel || pendingSwitch.current) return false;
    const requestId = newId();
    if (!send('btw/ask', { requestId, sessionId: latest.current.session?.sessionId, question, ...(panel.topicId ? { recordId: panel.topicId } : {}) })) return false;
    dispatch({ type: 'btwAsk', requestId, question });
    return true;
  };
  const closeBtw = (): void => { if (pendingSwitch.current) return; cancelBtw(); dispatch({ type: 'btwClose' }); window.requestAnimationFrame(() => inputRef.current?.focus()); };

  const respondPermission = useCallback((requestId: string, decision: PermissionDecision, note?: string): SendResult => {
    if (pendingSwitch.current) return { ok: false, reason: 'busy' };
    const response = note ? { requestId, decision, note } : { requestId, decision };
    const request = latest.current.permissions[0];
    if (!request || request.requestId !== requestId) return { ok: false, reason: 'busy' };
    const rejection = permissionResponseRejection(response, request.source);
    if (rejection) return { ok: false, ...rejection };
    if (!send('permission/respond', response)) return { ok: false, reason: 'hostUnavailable' };
    dispatch({ type: 'permissionAnswered', requestId, outcome: PERMISSION_OUTCOME[decision], at: Date.now() }); if (activeTabRef.current === 'chat') inputRef.current?.focus(); return { ok: true };
  }, []);
  const respondDialog = useCallback((requestId: string, response: DialogResponse): SendResult => {
    if (pendingSwitch.current) return { ok: false, reason: 'busy' };
    const message = { requestId, ...response }; const rejection = dialogResponseRejection(message);
    if (rejection) return { ok: false, ...rejection };
    if (!send('dialog/respond', message)) return { ok: false, reason: 'hostUnavailable' };
    dispatch({ type: 'dialogAnswered', requestId, outcome: response.cancelled ? 'cancelled' : 'answered', at: Date.now() }); if (activeTabRef.current === 'chat') inputRef.current?.focus(); return { ok: true };
  }, []);
  const dropPermission = useCallback((requestId: string) => dispatch({ type: 'permissionAnswered', requestId, outcome: 'expired', at: Date.now() }), []);
  const dropDialog = useCallback((requestId: string) => dispatch({ type: 'dialogAnswered', requestId, outcome: 'expired', at: Date.now() }), []);
  const canSwitchTab = useCallback(() => {
    const current = latest.current;
    return !modeLocked.current && !pendingSwitch.current && !current.pendingNewSession && !current.pendingMessageAction && !current.tabActivation
      && current.bridge.state === 'running' && current.session?.recoveryStatus !== 'restoring';
  }, []);
  const newSession = useCallback((): boolean => {
    if (!canSwitchTab()) return false;
    const requestId = newId();
    pendingSwitch.current = { id: requestId };
    if (!send('session/new', { requestId })) { pendingSwitch.current = undefined; dispatch({ type: 'localNotice', level: 'error', message: makeTranslate(latest.current.locale)('error.hostUnavailable') }); return false; }
    dispatch({ type: 'newSessionRequested', requestId, fresh: true }); setTab('chat'); setListOpen(false); return true;
  }, [canSwitchTab]);
  const switchSession = useCallback((requestId: string, root: string, id: string): boolean => {
    if (!canSwitchTab()) return false;
    pendingSwitch.current = { id: requestId };
    if (!send('session/history', { action: 'switch', requestId, root, id })) { pendingSwitch.current = undefined; return false; }
    dispatch({ type: 'newSessionRequested', requestId }); return true;
  }, [canSwitchTab]);
  /** A refusal or failure of a slash command (or of the conversation's rename and compaction): a warning in the chat, where the command was typed. */
  const commandNotice = useCallback((message: string) => dispatch({ type: 'localNotice', level: 'warning', message }), []);
  const history = useSessionHistory(workspaceKey, sessionId, connected, state.locale, switchSession, commandNotice, state.pendingNewSession);
  const listedSession = useMemo(() => sessionId && sameRoot(history.state.root, workspaceKey)
    ? history.state.entries.find(entry => entry.sessionId === sessionId) : undefined, [history.state.entries, history.state.root, workspaceKey, sessionId]);
  const sessionName = state.session?.sessionName || (history.state.current?.sessionId === sessionId && sameRoot(history.state.root, workspaceKey) ? history.state.current?.name : undefined) || listedSession?.name;
  const sessionTitle = sessionLabel(translate, sessionId, sessionName || listedSession?.title || state.firstQuestionTitle);
  const sessionTitles = useMemo(() => {
    const map = new Map<string, { name?: string; title?: string }>();
    if (sameRoot(history.state.root, workspaceKey)) {
      for (const entry of history.state.entries) {
        if (entry.sessionId) map.set(entry.sessionId, { name: entry.name || undefined, title: entry.title || undefined });
      }
    }
    if (state.warmTabs) for (const [id, cached] of state.warmTabs) {
      if (!cached.title) continue;
      const existing = map.get(id);
      if (!existing) map.set(id, { title: cached.title });
      else if (!existing.title) map.set(id, { ...existing, title: cached.title });
    }
    if (sessionId) {
      const existing = map.get(sessionId);
      const name = sessionName || existing?.name;
      const title = existing?.title || state.firstQuestionTitle;
      if (name || title) map.set(sessionId, { name, title });
    }
    return map;
  }, [history.state.entries, history.state.root, workspaceKey, state.warmTabs, sessionId, sessionName, state.firstQuestionTitle]);
  // The engine only knows a conversation's set name: the Work tab names a plan (and a workflow saved from it) like its chat tab,
  // by that name, else the conversation's first question.
  const titledPlans = useMemo(() => plans.map(plan => {
    const entry = sessionTitles.get(plan.sessionId);
    const title = entry?.name || entry?.title;
    return title ? { ...plan, title: sessionLabel(translate, plan.sessionId, title) } : plan;
  }), [plans, sessionTitles, translate]);
  const historyScope = useRef({ workspaceKey, sessionId });
  useEffect(() => {
    const before = historyScope.current; historyScope.current = { workspaceKey, sessionId };
    if (before.workspaceKey !== workspaceKey || (before.sessionId !== sessionId && !history.pendingId)) setListOpen(false);
  }, [workspaceKey, sessionId, history.pendingId]);
  const sessionBlocked = modes.controls.pending || !connected || recovering || busy || newSessionPending || modal || state.session?.hasPendingAsyncWork === true || attention.terminal > 0 || state.pendingQueued.some(item => !item.failed);
  const tabBlocked = modes.controls.pending || !connected || recovering || newSessionPending;
  const actionSession = conversationReady && !modes.controls.pending && !newSessionPending && !state.replaying ? sessionId : undefined;
  // Commands stay on the live sending page and never use a tab preview, a restored title, or a partner-name lookup.
  const approvalSource = activeTab === 'chat' && workspaceKey && actionSession && roster?.sessionId === actionSession && !roster.pendingAction ? actionSession : undefined;
  const canPostApproval = useCallback((root: string, source: string, approval: AppState['relayApprovals'][number]) => {
    const current = latest.current, tabs = current.tabs;
    return canSwitchTab() && activeTabRef.current === 'chat' && !current.replaying && !current.warmReplaySessionId
      && current.session?.recoveryStatus !== 'failed' && current.session?.sessionId === source && sameRoot(current.session.workingDirectory, root)
      && tabs?.sessionId === source && !tabs.pendingAction && sameRoot(tabs.root, root) && approval.sessionId !== source
      && relayRecipients(tabs, approval.target).some(row => row.sessionId === approval.sessionId)
      && current.relayApprovals.includes(approval);
  }, [canSwitchTab]);
  const continueStopped = useCallback((promptId: string) => {
    if (!actionSession || pendingSwitch.current || sending.current || queueSubmitting.current) return;
    const requestId = newId();
    pendingSwitch.current = { id: requestId };
    dispatch({ type: 'messageActionRequested', requestId });
    if (!send('chat/messageAction', { action: 'continue', requestId, promptId, sessionId: actionSession })) {
      pendingSwitch.current = undefined;
      dispatch({ type: 'messageActionAborted', requestId });
      dispatch({ type: 'localNotice', level: 'error', message: makeTranslate(latest.current.locale)('error.hostUnavailable') });
      return;
    }
  }, [actionSession]);
  // Lock the exact cursor snapshot until the reducer replaces it, even when request and reply render together.
  const loadingOlderRef = useRef<AppState['olderHistory']>(null);
  const olderLoadingId = state.olderHistory?.loading ? state.olderHistory.requestId : undefined;
  const loadOlderHistory = useCallback(() => {
    const current = latest.current;
    const older = current.olderHistory;
    if (!older || loadingOlderRef.current === older || older.loading || older.cursor <= 0 || current.replaying || current.bridge.state !== 'running') return false;
    if (older.sessionId !== current.session?.sessionId) return false;
    const requestId = newId();
    loadingOlderRef.current = older;
    dispatch({ type: 'olderHistoryRequested', requestId, sessionId: older.sessionId });
    if (!send('chat/loadOlder', { requestId, sessionId: older.sessionId, before: older.cursor })) {
      dispatch({ type: 'olderHistoryFailed', requestId });
      return false;
    }
    return true;
  }, []);
  useEffect(() => {
    if (!olderLoadingId) return;
    const timer = window.setTimeout(() => dispatch({ type: 'olderHistoryFailed', requestId: olderLoadingId }), 15000);
    return () => window.clearTimeout(timer);
  }, [olderLoadingId]);
  const bubbleActions = useMemo(() => {
    const scope = { sessionId: actionSession, idle: !sessionBlocked };
    return { ...scope, run(target: MessageTarget, action: Exclude<MessageAction, 'cancel'>) {
      if (!canActOnBubble(scope, target, action) || pendingSwitch.current || sending.current || queueSubmitting.current
        || !latest.current.items.some(item => (item.kind === 'user' || item.kind === 'assistant') && item.actionTarget === target)) return;
      // Take the same synchronous lock as Send/New/Tab before posting; only host events change the transcript.
      const requestId = newId();
      pendingSwitch.current = { id: requestId };
      dispatch({ type: 'messageActionRequested', requestId });
      if (!send('chat/messageAction', { requestId, action, sessionId: target.sessionId, role: target.role, bubbleId: target.bubbleId, entryId: target.entryId })) {
        pendingSwitch.current = undefined;
        dispatch({ type: 'messageActionAborted', requestId });
        dispatch({ type: 'localNotice', level: 'error', message: makeTranslate(latest.current.locale)('error.hostUnavailable') });
        return;
      }
    } };
  }, [actionSession, sessionBlocked]);
  const ownPartner = scopedTabs?.partner;
  const [forwarding, setForwarding] = useState<{ item: AssistantItem; target: SendTarget; sessionId?: string }>();
  const askedCursor = useRef<number>(undefined);
  const footerActions = useMemo(() => ({ ...bubbleActions, partner: ownPartner, forwarding: forwarding !== undefined,
    forward(item: AssistantItem, target: SendTarget) {
      askedCursor.current = undefined;
      setForwarding({ item, target, sessionId: latest.current.session?.sessionId });
    } }), [bubbleActions, ownPartner, forwarding]);
  // The question of a long turn can be on an earlier page: that is loaded first, as scrolling up would.
  useEffect(() => {
    if (!forwarding) return;
    const current = latest.current, t = makeTranslate(current.locale), { item, target } = forwarding;
    if (current.session?.sessionId !== forwarding.sessionId) { setForwarding(undefined); return; }
    const turn = forwardTurn(current.items, item, t, ownPartner?.kind === 'team');
    if (!turn && questionIsEarlier(current.items, item)) {
      const older = current.olderHistory;
      if (older?.loading) return;
      // The same cursor again: that page did not come.
      if (older && older.cursor !== askedCursor.current) {
        askedCursor.current = older.cursor;
        // False too when the transcript has just asked for this page itself.
        if (loadOlderHistory() || loadingOlderRef.current === older) return;
      }
    }
    setForwarding(undefined);
    if (!turn) { dispatch({ type: 'localNotice', level: 'error', message: t('bubble.failed') }); return; }
    const result = sendMessage(turn.text, turn.attachments, false, target, true, false, turn.requestFiles, undefined, undefined, undefined, turn.question.readOnly);
    if (!result.ok && result.reason !== 'notified') dispatch({ type: 'localNotice', level: 'error', message: t(({
      tooLarge: 'composer.tooLarge', tooLargeEncoded: 'composer.tooLargeEncoded', tooManyChars: 'dialog.charLimit',
      hostUnavailable: 'error.hostUnavailable', busy: 'composer.sendFailed',
    } as const)[result.reason]) });
  }, [forwarding, state.items, state.olderHistory, sessionId, ownPartner, sendMessage, loadOlderHistory]);
  const retryTurn = useCallback((item: TurnErrorItem) => {
    const current = latest.current;
    const user = current.items.find(entry => entry.key === item.retryUserKey);
    if (user?.kind !== 'user' || item.retryText === undefined || user.promptId !== item.promptId || (user.originTab && user.originTab !== current.composerTab)) return;
    if ((user.hasEditorContext || user.editorContext) && !user.editorSnapshot) {
      // Queued and restored bubbles expose a label, not the captured editor text. Only the
      // host's entry-bound retry can reproduce it; never capture the currently active editor.
      const target = user.actionTarget;
      if (target && canActOnBubble(bubbleActions, target, 'retry')) bubbleActions.run(target, 'retry');
      else dispatch({ type: 'localNotice', level: 'warning', message: makeTranslate(current.locale)('composer.invalidPrefill') });
      return;
    }
    const result = sendMessage(user.text, user.attachments, false, user.target?.kind === 'main' ? 'local' : user.target ?? null,
      true, !!user.editorSnapshot, user.requestFiles, undefined, undefined, user.editorSnapshot, user.readOnly);
    if (!result.ok && result.reason !== 'busy' && result.reason !== 'notified') dispatch({ type: 'localNotice', level: 'error', message: makeTranslate(current.locale)('error.hostUnavailable') });
  }, [bubbleActions, sendMessage]);
  const openList = () => { if (!preview) { setTab('chat'); setListOpen(true); history.command('refresh'); } };
  const closeList = () => { setListOpen(false); window.requestAnimationFrame(() => document.querySelector<HTMLButtonElement>('[data-testid="session-quick"]')?.focus()); };
  const openWork = (view?: WorkView) => { if (view) setWorkView(view); setTab('work'); };
  const openHistory = (view: HistoryView, role?: string) => {
    setHistoryRoute({ view, role }); setTab('history');
  };
  /** A Tools view id (a chip, an id older builds used, or `hooks`) opens where it lives now: a Tools chip, or the Work tab's Automation view for the project hooks. Other ids are ignored. */
  const openTools = (view: string) => {
    const target = toolsTarget(view);
    if (target?.tab === 'tools') { setToolsView(target.view); setTab('tools'); }
    // The rules name roles and teams: the list is read again, as opening the Agents tab does.
    else if (target) { openWork(target.view); if (connected) send('agents/command', { requestId: newId(), action: 'refresh' }); }
  };
  /** An automation run's conversation (a background tab): switched to like a history entry, then Chat shows it. */
  const openConversation = (id: string) => { if (switchSession(newId(), workspaceKey, id)) { setTab('chat'); setListOpen(false); } };
  // The editor's "Add to Knowledge ▸ New": Tools › Knowledge opens its new-knowledge form with the lines (a draft for another workspace is not ours).
  const draftSeq = state.knowledgeDraft?.seq;
  useEffect(() => {
    const draft = state.knowledgeDraft;
    if (!draft || !knowledgeHost || !sameRoot(draft.payload.root, knowledgeRoot)) return;
    setToolsView('knowledge'); setTab('tools');
  }, [draftSeq, knowledgeHost, knowledgeRoot]);
  /** Puts the text into the chat input (not sent) and shows Chat. */
  const insertIntoChat = (text: string) => { setTab('chat'); setListOpen(false); setInsertText(previous => ({ text, seq: (previous?.seq ?? 0) + 1 })); };
  const head = state.editorPrefills[0];
  const prefill = head?.sessionId && head.sessionId === editorSession(state) ? head : undefined;
  // Keep the synchronous send/action lock across the ack → snapshot boundary and across a coalesced switch.
  useLayoutEffect(() => {
    if (activation?.stage === 'next' && pendingSwitch.current?.id === activation.requestId) {
      if (!postTab({ action: 'activate', sessionId: activation.desired ?? undefined }))
        dispatch({ type: 'abandonTab', requestId: activation.requestId });
    } else if (!navigationPending) pendingSwitch.current = undefined;
  });
  useEffect(() => { if (prefill) { setTab('chat'); setListOpen(false); } }, [prefill]);
  const changeTab = (next: ShellTab, byKeys = false) => {
    if (setupRequired && !availableWhileRequired(next, knowledgeHost)) return;
    if (setupRequired && next === 'tools') setToolsView('knowledge');
    chatByTabKeys.current = byKeys && next === 'chat';
    if (next === 'accounts' && activeTab === 'accounts') { setAccountsTopSeq(seq => seq + 1); return; }
    if (next === 'work') openWork();
    else if (next === 'history' && historyView === 'tasks' && !historyRestore) openHistory('all');
    else { setTab(next); if (next === 'agents' && connected) send('agents/command', { requestId: newId(), action: 'refresh' }); }
  };
  /** Says `message` in the chat and keeps the typed command in the input (see commandNotice). */
  const refuseCommand = (message: string): SendResult => { commandNotice(message); return { ok: false, reason: 'notified' }; };
  /** /rename and /compact: they wait only for a session request that changes something; the hook tells their own failures in the chat. */
  const historyCommand = (action: 'rename' | 'compact', value: string): SendResult => {
    if (!connected) return refuseCommand(translate('error.hostUnavailable'));
    if (!actionSession || pendingSwitch.current) return { ok: false, reason: 'busy' };
    if (history.busyFor(action)) return refuseCommand(translate('slash.historyBusy'));
    return history.command(action, value) ? { ok: true } : { ok: false, reason: 'notified' };
  };
  const handleCommand = (name: AppCommand, args: string): SendResult => {
    switch (name) {
      case 'new':
        if (!canSwitchTab()) return refuseCommand(translate('slash.newBlocked'));
        // newSession tells a failed send itself.
        return newSession() ? { ok: true } : { ok: false, reason: 'notified' };
      case 'sessions': openList(); return { ok: true };
      case 'accounts': changeTab('accounts'); return { ok: true };
      case 'login': setTab('login'); return { ok: true };
      case 'usage':
        if (!connected) return refuseCommand(translate('error.hostUnavailable'));
        if (!actionSession || pendingSwitch.current) return { ok: false, reason: 'busy' };
        dispatch({ type: 'chatUsageRequested', id: newId(), sessionId: actionSession }); return { ok: true };
      case 'work': openWork(); return { ok: true };
      case 'agents': changeTab('agents'); return { ok: true };
      case 'rename':
        if (!args) return refuseCommand(translate('slash.syntax', { reason: translate('slash.renameEmpty'), usage: translate('slash.args.rename') }));
        return historyCommand('rename', args);
      case 'compact':
        if (busy || state.session?.hasPendingAsyncWork) return refuseCommand(translate('slash.compactBusy'));
        if (args.length > 2000) return refuseCommand(translate('slash.compactTooLong'));
        return historyCommand('compact', args);
      case 'goal':
        if (!args) return refuseCommand(translate('slash.syntax', { reason: translate('goal.empty'), usage: translate('slash.args.goal') }));
        if (args.length > MAX_GOAL_CHARS) return refuseCommand(translate('slash.goalTooLong'));
        if (hasPersistent(state.session?.mode?.mode)) return refuseCommand(translate('mode.goal'));
        if (scopedTabs?.partner.kind === 'team') return refuseCommand(translate('composer.goalPartnerTab'));
        if (state.composer.requestFiles?.length) return refuseCommand(translate('composer.filesCommand'));
        if (goal.card) return refuseCommand(translate('slash.goalPending'));
        if (!actionSession || !workspaceKey || modal) return refuseCommand(translate('slash.busy'));
        goal.open(args); return { ok: true };
      case 'btw': return openBtw(args);
    }
  };
  const planTotal = state.session?.planTaskCount ?? 0;
  const planOpen = state.session?.planOpenCount ?? 0;
  const completed = planTotal - planOpen;
  const sideQuestion = btwPanel(state);

  const requestCard = permission
    ? <PermissionDialog key={permission.requestId} request={permission} position={state.permissionDone + 1} total={state.permissionDone + state.permissions.length} shortcuts={shortcuts} onRespond={respondPermission} onExpired={dropPermission} />
    : dialog
      ? <GenericDialog key={dialog.requestId} request={dialog} position={state.dialogDone + 1} total={state.dialogDone + state.dialogs.length} shortcuts={shortcuts} onRespond={respondDialog} onDraftChange={(requestId, text) => dispatch({ type: 'dialogDraft', requestId, text })} onExpired={dropDialog} />
      : goal.card
        ? <GoalCard key={goal.card.key} card={goal.card} root={workspaceKey} sessionId={sessionId ?? ''} busy={busy || newSessionPending} onClose={goal.close} />
        : null;

  return <ModeContext value={modes.controls}><RemainingQuotaContext value={state.hello?.showRemainingQuota === true}><AutoExpandThinkingContext value={state.hello?.autoExpandThinking === true}>
    <LocaleContext value={state.locale}><I18nContext value={translate}><KnowledgeProvider root={knowledgeRoot} sessionId={sessionId ?? state.tabs?.sessionId ?? undefined} connected={knowledgeHost}><RosterContext value={agents}><OpenPartnerContext value={openPartner}>
    <KnowledgeUpdates root={knowledgeRoot} suspended={!knowledgeHost || modal || newSessionPending || !!state.relayApprovals.length}
      bridgeState={state.bridge.state} connected={connected} setup={state.setup} cmd={setupCmd}>
    <ShellBadges tab={activeTab} toolsView={toolsView} agentsView={acp && agentsView !== 'roles' && agentsView !== 'teams' ? 'roles' : agentsView} remoteView={setupRequired ? 'share' : remoteView} historyView={historyView} preview={preview} root={knowledgeRoot} chat={chatBadgeInput} agents={state.agents} remote={remote.state} toolsSubKeys={toolsSubKeys}>
    <BadgedTabBar active={activeTab} onChange={changeTab} bridge={state.bridge} required={setupRequired} knowledgeHost={knowledgeHost} accountAttention={accountAttention} restartReasons={restartReasons} inert={false} />
    {trustRequired && state.bridge.reason !== WORKSPACE_TRUST_REQUIRED && <WorkspaceTrustCard key={knowledgeRoot} initial={trustRequired} />}
    <main className="main">
      <section id="page-chat" className="tab-page chat-page" role="tabpanel" aria-labelledby="tab-chat" hidden={activeTab !== 'chat'} inert={activeTab !== 'chat' || undefined}>
        <SessionHeader sessionId={shownId} name={preview ? (snapshot?.title || (shownId ? sessionTitles.get(shownId)?.name : undefined)) : sessionName} title={preview ? sessionLabel(translate, shownId, snapshot?.title || (shownId ? sessionTitles.get(shownId)?.name || sessionTitles.get(shownId)?.title : undefined) || previewRow?.title) : sessionTitle} history={history} backgroundSessions={partnerBackgroundSessions} disabled={!actionSession} newDisabled={tabBlocked} onNew={newSession} listOpen={listOpen} onToggleList={() => { if (listOpen) closeList(); else openList(); }}>
          <PartnerPicker key={workspaceKey} tabs={roster} replies={state.conversationReplies} sessionId={sessionId} sessionTitles={sessionTitles} disabled={!connected || (recovering && !activation) || (navigationPending && !activation)} activating={activation?.desired} replaySessionId={state.warmReplaySessionId} busy={busy || state.session?.hasPendingAsyncWork === true} lockedTitle={newSessionPending ? translate('partner.locked') : undefined} openRef={openPartnerTab} shortcuts={shortcuts} input={inputRef} onSwitch={switchTab} onCreateRole={() => { setAgentsView('roles'); changeTab('agents'); }} onRefreshRoster={() => { if (connected) send('agents/command', { requestId: newId(), action: 'refresh' }); }} />
        </SessionHeader>
        <div className="conversation-list-anchor">{listOpen && <div ref={listRef} id="conversation-list" className="conversation-list"><SessionHistory locale={state.locale} sessionId={sessionId} sessionTitle={sessionTitle} currentName={sessionName} partner={scopedTabs?.partner ?? { kind: 'main' }} history={history} backgroundSessions={partnerBackgroundSessions} onOpenBackground={id => switchTab({ action: 'activate', sessionId: id })} onStopBackground={id => { send('conversation/tab', { requestId: newId(), action: 'stop', sessionId: id }); }} disabled={sessionBlocked} renameDisabled={!actionSession} switchDisabled={tabBlocked} onClose={closeList} /></div>}</div>
        <ConnectionBanner bridge={state.bridge} onRestart={() => send('bridge/restart', {})} onOpenLog={() => send('log/open', {})} /><UndeliveredStatusBanner />
        {!preview && (recovering || recoveryFailed) && <div className={recoveryFailed ? 'banner error' : 'banner warning'} role="status" data-testid="session-recovery">
          {recoveryFailed ? <Icon name="error" size={14} /> : <span className="spinner" aria-hidden="true" />}
          <span className="banner-text">{state.session?.recoveryMessage || translate('recovery.checking')}</span>
          {recoveryFailed && connected && <span className="banner-actions">
            <button type="button" className="btn primary" onClick={() => send('session/recover', {})}>{translate('recovery.retry')}</button>
            <button type="button" className="btn" onClick={openList}>{translate('recovery.openHistory')}</button>
            <button type="button" className="btn" disabled={tabBlocked} onClick={newSession}>{translate('recovery.new')}</button>
          </span>}
        </div>}
        <BubbleActionsContext.Provider value={footerActions}>
          <Transcript key={shownId} preview={preview} controlsEnabled={conversationReady && !newSessionPending && !state.replaying}
            root={preview ? undefined : workspaceKey} sessionId={preview ? undefined : sessionId} teamId={shownPartner?.kind === 'team' ? shownPartner.id : undefined}
            items={transcriptItems} busy={!preview && busy} replaying={!preview && state.replaying}
            pendingAsyncWork={state.session?.hasPendingAsyncWork !== false}
            replayRevision={state.replayRevision} replayTruncated={preview ? !!snapshot?.truncated : state.replayTruncated}
            olderHistory={!preview && state.olderHistory?.sessionId === sessionId ? state.olderHistory : null}
            olderPrependSeq={preview ? 0 : state.olderPrependSeq}
            onLoadOlder={loadOlderHistory}
            showTurnBenchmarks={state.hello?.showTurnBenchmarks !== false}
            canRetry={conversationReady && !state.replaying && !busy && !newSessionPending && !modal} onRetry={retryTurn} onContinue={continueStopped}
            request={preview ? null : requestCard} findEnabled={activeTab === 'chat' && !preview} shortcuts={shortcuts}
            jumpTarget={jumpTarget} onJumpConsumed={clearJumpTarget} />
        </BubbleActionsContext.Provider>
        {approvalSource && roster && <RelayApprovals approvals={state.relayApprovals} root={workspaceKey} sourceSessionId={approvalSource} tabs={roster} canPost={canPostApproval} />}
        {!preview && (planOpen > 0 || attention.isolation > 0 || attention.codeReview > 0 || attention.hooks > 0) && <div className="activity-chips" data-testid="activity-chips">
          {(planOpen > 0 || attention.isolation > 0) && <button className="activity-chip" type="button" data-testid="activity-progress" onClick={() => openWork('progress')}>
            {planOpen > 0 && `${translate('work.view.progress')} ${completed}/${planTotal}`}
            {planOpen > 0 && attention.isolation > 0 && ' · '}
            {attention.isolation > 0 && `${translate('work.isolation.title')} ${attention.isolation}`}
          </button>}
          {attention.codeReview > 0 && <button className="activity-chip" type="button" data-testid="activity-codeReview" onClick={() => openWork('codeReview')}>{translate('work.view.codeReview')} {attention.codeReview}</button>}
          {attention.hooks > 0 && <button className="activity-chip" type="button" data-testid="activity-hooks" onClick={() => openTools('hooks')}>{translate('work.view.automation')} {attention.hooks}</button>}
        </div>}
        {!preview && sideQuestion && <BtwPanel key={sessionId} panel={sideQuestion} name={partnerName ?? 'POMP'} connected={conversationReady && !newSessionPending} opened={btwOpened} onDraft={text => dispatch({ type: 'btwDraft', text })} onAsk={askBtw} onClose={closeBtw} />}
        {!preview && modes.workerPanel}
        {!preview && modes.panel}
        {!preview && <LiveAgentProgress disabled={!conversationReady || newSessionPending || state.replaying} sessionId={sessionId} promptId={state.activePromptId} items={state.items} />}
        {!preview && <ChatQueue refusedCommand={text => acpChat ? refusedAcpCommand(text, state.commands.commands, acp) : undefined} state={state.queue} replies={state.conversationReplies} sessionId={sessionId} disabled={!conversationReady || newSessionPending || modal} pendingSends={state.pendingQueued} recoverDisabled={hasDraftInput(state.composer)} onRecover={item => { dispatch({ type: 'recoverQueueSend', id: item.clientMessageId }); inputRef.current?.focus(); }} />}
        <Composer locale={state.locale} workspaceKey={workspaceKey} sessionId={sessionId} model={state.session?.model} session={state.session} setup={state.setup} setupReplies={state.setupReplies} onManageAccounts={() => changeTab('accounts')} inputRef={inputRef} connected={conversationReady && !preview && (!roster || !!scopedTabs && roster.tabs.some(row => row.sessionId === sessionId))} busy={busy}
          active={activeTab === 'chat' && !preview} switchingDraft={switchingDraft} composerTab={state.composerTab}
          queueBlocked={state.phase === 'sending' || state.pendingQueued.some(item => !item.failed)} requestPending={modal || state.replaying || activeTab !== 'chat' || preview} newSessionPending={newSessionPending} draft={state.composer} dispatch={dispatch} includeEditorContext={includesEditorContext(state)} onIncludeEditorContextChange={value => dispatch({ type: 'setIncludeEditorContext', value })} onSend={sendMessage} onSteer={steerMessage} onStop={() => { if (!pendingSwitch.current && sessionId) send('chat/stop', { sessionId }); }}
          questionsEnabled={state.hello?.questionsEnabled}
          commands={state.commands.commands} commandsHidden={acp ? undefined : state.commands.hidden} onCommand={handleCommand} skillsOff={goal.skillsOff} prefill={prefill} insertSkill={insertSkill} insertText={insertText} basketRequest={basketRequest} basketTokens={state.basketTokens} shortcuts={shortcuts}
          composerPredictions={!acp && state.hello?.composerPredictions === true} wordCompletion={state.hello?.wordCompletion !== false} transcript={state.items} approvalMode={state.hello?.approvalMode} permissionModeReply={state.permissionModeReply} editorFollow={state.editorFollow} computer={state.computer} computerReply={state.computerReply} dictation={state.dictation} dictationReply={state.dictationReply} workTargets={state.hello?.workTargets} onSelectTarget={selectTarget} partner={scopedTabs?.partner} onOpenPartner={openPartner} />
      </section>
      <HistoryProvider workspaceKey={workspaceKey} sessionId={sessionId} connected={connected} ready={conversationReady && !newSessionPending} openHistory={openHistory}
        work={!preview && activeTab === 'work'} automation={!preview && (activeTab === 'work' && workView === 'automation' || activeTab === 'history')}>
      <section id="page-work" className="tab-page work-page" role="tabpanel" aria-labelledby="tab-work" hidden={activeTab !== 'work'} inert={activeTab !== 'work' || preview || undefined}>
        <WorkTab locale={state.locale} plans={titledPlans} workspaceKey={workspaceKey} sessionId={sessionId} connected={conversationReady} busy={busy} newSessionPending={newSessionPending} inert={activeTab !== 'work' || preview} attention={attention} requestedView={workView} onViewChange={setWorkView}
          setup={state.setup} cmd={setupCmd} onOpenConversation={openConversation} onOpenProblemAgent={id => {
            if (switchTab({ action: 'activate', sessionId: id })) { setTab('chat'); setListOpen(false); }
          }} />
      </section>
      <section id="page-agents" className="tab-page agents-page" role="tabpanel" aria-labelledby="tab-agents" hidden={activeTab !== 'agents'} inert={activeTab !== 'agents' || preview || undefined}>
        <AgentsPanel replies={state.agentsReplies} setup={state.setup} setupReplies={state.setupReplies} cmd={setupCmd} sessionModel={state.session?.model} connected={connected} inert={activeTab !== 'agents' || preview} sessionId={sessionId} view={agentsView} onViewChange={setAgentsView} onSelectTarget={openPartner} workspaceKey={workspaceKey} busy={busy} />
      </section>
      <section id="page-tools" className="tab-page" role="tabpanel" aria-labelledby="tab-tools" hidden={activeTab !== 'tools'} inert={activeTab !== 'tools' || preview || undefined}>
        <ToolsTab active={activeTab === 'tools' && !preview} locale={state.locale} workspaceKey={knowledgeRoot} sessionId={sessionId} partner={scopedTabs?.partner} partnerName={partnerName ?? 'POMP'} acp={acp} connected={connected} busy={busy} newSessionPending={newSessionPending} inert={activeTab !== 'tools' || preview} requestedView={toolsView} onViewChange={setToolsView} onUseSkill={name => { setTab('chat'); setListOpen(false); setInsertSkill(previous => ({ name, seq: (previous?.seq ?? 0) + 1 })); }} knowledgeDraft={knowledgeHost ? state.knowledgeDraft : null} onInsertText={insertIntoChat} onSubKeysChange={setToolsSubKeys} />
      </section>
      <section id="page-remote" className="tab-page" role="tabpanel" aria-labelledby="tab-remote" hidden={activeTab !== 'remote'} inert={activeTab !== 'remote' || undefined}>
        {activeTab === 'remote' && <RemotePanel setup={state.setup} replies={state.setupReplies} cmd={setupCmd} required={setupRequired} remote={remote} view={setupRequired ? 'share' : remoteView} onViewChange={setRemoteView} />}
      </section>
      <section id="page-history" className="tab-page" role="tabpanel" aria-labelledby="tab-history" hidden={activeTab !== 'history'} inert={activeTab !== 'history' || preview || undefined}>
        {activeTab === 'history' && !preview && <HistoryPanel key={JSON.stringify([workspaceKey, sessionId])} view={historyView} role={historyRole} onChange={openHistory}
          requests={state.agentHistory} replies={state.conversationReplies} root={workspaceKey} remote={remote} locale={state.locale} sessionId={sessionId} connected={conversationReady && !newSessionPending}
          sessionHistory={history} tabs={roster?.tabs} backgroundSessions={backgroundSessions} switchDisabled={tabBlocked} sessionDeleteDisabled={sessionBlocked}
          restore={historyRestore?.root === workspaceKey && historyRestore.sessionId === sessionId ? historyRestore : undefined}
          onOpenChat={openChatWithJump}
          onActivateTab={id => switchTab({ action: 'activate', sessionId: id })} />}
      </section>
      </HistoryProvider>
      <section id="page-accounts" className="tab-page" role="tabpanel" aria-labelledby="tab-accounts" hidden={activeTab !== 'accounts'} inert={activeTab !== 'accounts' || undefined}>
        {activeTab === 'accounts' && <SetupPanel acp={acp} setup={state.setup} cmd={setupCmd} sessionId={sessionId} sessionModel={state.session?.model} required={setupRequired} showSignIn={tab === 'login'} connected={connected} locale={state.locale} inert={false} scrollTopSeq={accountsTopSeq} onOpenRemote={() => changeTab('remote')} />}
      </section>
    </main>
    </ShellBadges>
  </KnowledgeUpdates></OpenPartnerContext></RosterContext></KnowledgeProvider></I18nContext></LocaleContext>
  </AutoExpandThinkingContext></RemainingQuotaContext></ModeContext>;
}
