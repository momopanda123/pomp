import { useCallback, useEffect, useLayoutEffect, useMemo, useReducer, useRef, useState } from 'react';
import { roleTitle } from './bundledDescriptions';
import { engineAbortText } from './engineAbortText';
import { emptyComposer } from './composerState';
import { withChatUsage } from './chatUsage';
import { USAGE_REPLY_TIMEOUT_MS } from './usage';
import { Composer, type AppCommand } from './components/Composer';
import type { ComposerInputElement } from './components/AttachmentInputElement';
import { ConnectionBanner } from './components/ConnectionBanner';
import { EngineNotice } from './components/EngineNotice';
import { GenericDialog, PermissionDialog, type DialogResponse } from './components/Dialogs';
import { GoalCard } from './components/GoalCard';
import { Transcript } from './components/Transcript';
import { RelayApprovals } from './components/RelayApprovals';
import { BubbleActionsContext, canActOnBubble } from './components/BubbleFooter';
import { SessionHistory } from './components/SessionHistory';
import { SessionHeader } from './components/SessionHeader';
import { PartnerPicker, type OpenPartnerTab, type TabSwitch } from './components/PartnerPicker';
import { ChatQueue } from './components/ChatQueue';
import { LiveAgentProgress } from './components/LiveAgentProgress';
import { BtwPanel } from './components/BtwPanel';
import { availableWhileRequired, TabBar, type ShellTab } from './components/TabBar';
import { SetupPanel } from './components/SetupPanel';
import { RemotePanel } from './components/RemotePanel';
import { AgentsPanel, type AgentsView } from './components/AgentsPanel';
import { WorkTab, type RequestedWorkView } from './components/work/WorkTab';
import { ToolsTab } from './components/tools/ToolsTab';
import { toolsTarget, type ToolsView } from './toolsViews';
import { newId } from './format';
import { useGoalCard } from './goalCard';
import type { ConversationPartner, ConversationPlan } from './conversationProtocol';
import { RemainingQuotaContext, useEscapeToComposer, useFileDrops, useGlobalErrorLogging, useHostFocusRedirect, useHostPump } from './hooks';
import { I18nContext, LocaleContext, makeTranslate, type MessageKey } from './i18n';
import { dialogResponseRejection, MAX_BTW_CHARS, MAX_GOAL_CHARS, permissionResponseRejection, promptRejection, type SendResult } from './limits';
import { send, type MessageAction, type MessageTarget, type PermissionDecision, type SendTarget, type WorkspaceFile } from './protocol';
import { matchesShortcut, normalizeShortcuts, vsKeyChord } from './shortcuts';
import { sameRoot } from './knowledge';
import { KnowledgeProvider } from './knowledgeState';
import { sessionLabel, useSessionHistory } from './sessionHistory';
import { isSetupRequired } from './setup';
import { useSetupCommands } from './setupCommands';
import { expectedEngineCommand } from './slashCommands';
import { btwTurns, defaultTabShown, editorSession, initialState, isBusy, reducer, type AppState, type RequestOutcome, type TurnErrorItem } from './state';
import { useWorkAttention } from './workAttention';
import { useTabBadges } from './tabBadges';
import { effectiveRoles, MainRoleContext, OpenPartnerContext, RolesContext, targetPayload, TeamsContext } from './teamsCache';
import { rememberPrompt } from './promptHistory';
import { useStatusReport } from './statusBar';
import { UndeliveredStatusBanner } from './components/UndeliveredStatusBanner';
import './styles/conversations.css';
import { Icon } from './components/Icon';

/** What a permission decision leaves in the transcript. */
const PERMISSION_OUTCOME: Record<PermissionDecision, RequestOutcome> = { allow: 'allow', deny: 'deny', alwaysAllow: 'always', allowForSession: 'session' };
const NO_PLANS: ConversationPlan[] = [];
const NO_ROSTER = [] as const;
/** The chat's activity chips are named like the views they open. */
const ACTIVITY_LABELS = { review: 'work.view.review', codeReview: 'work.view.codeReview', workflow: 'work.workflow', history: 'work.history.title' } as const satisfies Record<string, MessageKey>;

export function App() {
  const [state, dispatch] = useReducer(reducer, initialState);
  const inputRef = useRef<ComposerInputElement>(null);
  const [tab, setTab] = useState<ShellTab | 'login'>('chat');
  const [workView, setWorkView] = useState<RequestedWorkView>('review');
  const [toolsView, setToolsView] = useState<ToolsView>('conversation');
  const [agentsView, setAgentsView] = useState<AgentsView>('roles');
  const [listOpen, setListOpen] = useState(false);
  const listRef = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (!listOpen) return;
    const outside = (event: PointerEvent): void => {
      const target = event.target;
      if (target instanceof Node && listRef.current?.contains(target)) return;
      // Let the opener's click toggle the list once, including clicks on its SVG.
      if (target instanceof Element && target.closest('[aria-controls="conversation-list"]')) return;
      // Unlike Escape/Close, an outside press must keep focus on the clicked control. Whatever is focused in the list blurs first, while
      // it is still mounted: an inline rename saves on blur, and an unmounted input gets no blur event.
      const active = document.activeElement;
      if (active instanceof HTMLElement && listRef.current?.contains(active)) active.blur();
      setListOpen(false);
    };
    document.addEventListener('pointerdown', outside, true);
    return () => document.removeEventListener('pointerdown', outside, true);
  }, [listOpen]);
  const [insertSkill, setInsertSkill] = useState<{ name: string; seq: number }>();
  const [insertText, setInsertText] = useState<{ text: string; seq: number }>();
  const [basketRequest] = useState(0);
  /** Agents tab "Message" on a role or team and `/agent name`: open (or switch to) that agent's or team's tab, its own conversation. */
  const openPartnerTab = useRef<OpenPartnerTab | null>(null);
  const translate = useMemo(() => makeTranslate(state.locale), [state.locale]);
  // One setup-command controller for the Accounts, Remote and Agents pages: an answer that arrives while its page is off screen is kept.
  const setupCmd = useSetupCommands(state.setupReplies, translate);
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
  const workspaceKey = state.session?.workingDirectory ?? '';
  const plans = state.tabs && sameRoot(state.tabs.root, workspaceKey) ? state.tabs.plans : NO_PLANS;
  const attention = useWorkAttention(state.session, plans);
  const workCount = attention.review + attention.codeReview + attention.workflow + attention.history;
  const accountAttention = setupRequired || state.setup?.restartRecommended === true || state.setup?.usage?.reports.some(report => report.limits.some(limit => limit.status === 'exhausted')) === true;
  const permission = state.permissions[0]; const dialog = state.dialogs[0];
  const modal = permission !== undefined || dialog !== undefined;
  // The page's shortcuts (Tools > Options > Pomp > Shortcuts), with defaults for an older host.
  const shortcuts = useMemo(() => normalizeShortcuts(state.hello?.shortcuts), [state.hello?.shortcuts]);
  useEffect(() => {
    function permissionShortcut(event: KeyboardEvent) {
      if (!matchesShortcut(event, shortcuts.permissionsView)) return;
      event.preventDefault(); setToolsView('permissions'); setTab('tools');
    }
    window.addEventListener('keydown', permissionShortcut);
    return () => window.removeEventListener('keydown', permissionShortcut);
  }, [shortcuts.permissionsView]);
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
  const goal = useGoalCard(workspaceKey, sessionId ?? '');
  const scopedTabs = state.tabs && sameRoot(state.tabs.root, workspaceKey) && sessionId && state.tabs.sessionId === sessionId && state.tabs.partner.kind !== 'main' ? state.tabs : null;
  const partnerName = scopedTabs ? (scopedTabs.partner.kind === 'agent'
    ? roleTitle(effectiveRoles(state.agents?.roles ?? []).find(role => role.name === scopedTabs.partner.id), translate, scopedTabs.partner.id)
    : scopedTabs.title || state.agents?.teams.find(team => team.id === scopedTabs.partner.id)?.title || scopedTabs.partner.id) : undefined;
  // Only the display follows the click. Commands, request IDs, live events and draft ownership keep using real host state.
  const roster = state.tabs && sameRoot(state.tabs.root, workspaceKey) ? state.tabs : null;
  const preview = !!activation || !!state.warmReplaySessionId;
  const previewId = activation ? activation.desired ?? roster?.main ?? undefined : state.warmReplaySessionId;
  const previewRow = preview && previewId ? roster?.tabs.find(row => row.sessionId === previewId) : undefined;
  const knownPreview = previewId && (previewRow || roster?.main === previewId) ? previewId : undefined;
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
  const switchingDraft = preview ? { sessionId: knownPreview, draft: knownPreview === state.composerTab ? state.composer
    : knownPreview && Object.hasOwn(state.drafts, knownPreview) ? state.drafts[knownPreview]! : emptyComposer } : undefined;
  function postTab(command: TabSwitch): boolean {
    const requestId = newId();
    pendingSwitch.current = { id: requestId, activating: command.action === 'activate' };
    if (!send('conversation/tab', { ...command, requestId })) { pendingSwitch.current = undefined; dispatch({ type: 'localNotice', level: 'error', message: makeTranslate(latest.current.locale)('error.hostUnavailable') }); return false; }
    dispatch({ type: 'newSessionRequested', requestId, activate: command.action === 'activate' ? command.sessionId ?? null : undefined });
    setListOpen(false); return true;
  }
  function switchTab(command: TabSwitch): boolean {
    if (command.action === 'activate') {
      pendingPartnerFocus.current = undefined;
      if (pendingSwitch.current?.activating) {
        dispatch({ type: 'chooseTab', requestId: pendingSwitch.current.id, target: command.sessionId ?? null });
        return true;
      }
      if (command.sessionId ? command.sessionId === latest.current.session?.sessionId : defaultTabShown(latest.current) === true) return true;
    }
    return canSwitchTab() && postTab(command);
  }
  const pendingPartnerFocus = useRef<ConversationPartner | undefined>(undefined);
  const openPartner = useCallback((target: SendTarget, defer = true): SendResult => {
    if (target.kind !== 'instance') {
      const partner: ConversationPartner = target.kind === 'main' ? { kind: 'main' } : { kind: target.kind, id: target.id };
      if (!defer && pendingSwitch.current) return { ok: false, reason: 'busy' };
      const result: SendResult = openPartnerTab.current?.(partner, defer) ?? { ok: false, reason: 'busy' };
      if (!result.ok) return result;
      pendingPartnerFocus.current = partner;
    }
    // A running member of this conversation is a one-message target here.
    else if (!pendingSwitch.current && !latest.current.warmReplaySessionId) dispatch({ type: 'selectTarget', target });
    setTab('chat'); setListOpen(false);
    if (target.kind === 'instance') window.requestAnimationFrame(() => inputRef.current?.focus());
    return { ok: true };
  }, []);
  const latest = useRef(state); latest.current = state;
  const activeTab = tab === 'login' || (setupRequired && !availableWhileRequired(tab)) ? 'accounts' : tab;
  // Approvals and questions of this conversation, and of the tabs in the background (a message sent to another tab can end up waiting there).
  const backgroundWaiting = !state.tabs || !sameRoot(state.tabs.root, workspaceKey) ? 0
    : state.tabs.tabs.filter(item => item.waiting && item.sessionId !== sessionId).length + (state.tabs.mainWaiting && state.tabs.main !== sessionId && state.tabs.sessionId !== state.tabs.main ? 1 : 0);
  const tabBadges = useTabBadges(activeTab, { sessionId, items: state.items, replaying: state.replaying, replayRevision: state.replayRevision, requests: state.permissions.length + state.dialogs.length + backgroundWaiting });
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
    if (setupRequired) setTab('accounts'); else if (wasRequired.current) setTab('chat');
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
    if (byKeys) return;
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
  const sendMessage = useCallback((text: string, attachments: WorkspaceFile[] = [], clearDraft = false, target?: SendTarget | null | 'local', preserveDraftTarget = false, includeEditorContext?: boolean, requestFiles: WorkspaceFile[] = [], editorOwner?: string): SendResult => {
    const current = latest.current;
    if (requestFiles.length && !text.trim()) return { ok: false, reason: 'notified' };
    // Check the actual outgoing text, not just the outer command: /agent, /team and /steer unwrap their message first.
    if (requestFiles.length && text.trimStart().startsWith('/')) {
      dispatch({ type: 'localNotice', level: 'warning', message: makeTranslate(current.locale)('composer.filesCommand') });
      return { ok: false, reason: 'notified' };
    }
    const destination = target === undefined ? current.selectedTarget : target === 'local' ? undefined : target ?? undefined;
    const expectedCommand = expectedEngineCommand(text, current.commands.commands);
    if (expectedCommand && destination) {
      dispatch({ type: 'localNotice', level: 'warning', message: makeTranslate(current.locale)('slash.remoteTarget') });
      return { ok: false, reason: 'notified' };
    }
    const queued = current.phase === 'running' || current.session?.isStreaming === true;
    if (pendingSwitch.current || current.warmReplaySessionId || (!queued && sending.current) || queueSubmitting.current || current.replaying || current.phase === 'sending' || current.pendingNewSession !== undefined || current.permissions.length > 0 || current.dialogs.length > 0) return { ok: false, reason: 'busy' };
    if (current.bridge.state !== 'running') return { ok: false, reason: 'hostUnavailable' };
    if (current.session?.recoveryStatus === 'restoring' || current.session?.recoveryStatus === 'failed') return { ok: false, reason: 'busy' };
    if (editorOwner !== undefined && editorOwner !== editorSession(current)) return { ok: false, reason: 'busy' };
    const id = newId();
    const message = { clientMessageId: id, sessionId: current.session?.sessionId, text, ...(expectedCommand ? { expectedCommand } : {}), includeEditorContext: !requestFiles.length && (includeEditorContext ?? current.includeEditorContext),
      ...(requestFiles.length ? { requestFiles: requestFiles.map(file => ({ path: file.fullPath })) } : {}),
      ...(attachments.length > 0 ? { attachments: attachments.map(file => ({ path: file.fullPath })) } : {}), ...(target === 'local' ? { main: true as const } : targetPayload(destination)) };
    const rejection = promptRejection(text, { type: 'chat/send', payload: message }, attachments.map(file => file.fullPath));
    if (rejection) return { ok: false, ...rejection };
    if (queued) queueSubmitting.current = id; else sending.current = true;
    if (!send('chat/send', message)) { sending.current = false; queueSubmitting.current = undefined; return { ok: false, reason: 'hostUnavailable' }; }
    dispatch({ type: 'userSend', id, at: Date.now(), text, attachments, requestFiles, clearDraft, target: destination, preserveDraftTarget, queued });
    rememberPrompt(current.session?.workingDirectory ?? '', text); // every sent prompt, also one an editor command composed
    return { ok: true };
  }, []);
  useEffect(() => { if (!busy) sending.current = false; }, [busy]);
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
  const steerMessage = useCallback((text: string, attachments: WorkspaceFile[] = [], requestFiles: WorkspaceFile[] = []): SendResult => {
    const current = latest.current;
    if (requestFiles.length && !text.trim()) return { ok: false, reason: 'notified' };
    // An explicitly chosen one-message recipient must never be redirected to the working agent in this tab.
    if (current.selectedTarget || text.trimStart().startsWith('/') || !(current.phase === 'running' || current.session?.isStreaming === true)) return sendMessage(text, attachments, true, undefined, false, undefined, requestFiles);
    if (current.bridge.state !== 'running') return { ok: false, reason: 'hostUnavailable' };
    if (pendingSwitch.current || current.warmReplaySessionId || current.replaying || current.pendingNewSession !== undefined || current.session?.recoveryStatus === 'restoring' || current.session?.recoveryStatus === 'failed') return { ok: false, reason: 'busy' };
    const message = { clientMessageId: newId(), sessionId: current.session?.sessionId, text, includeEditorContext: !requestFiles.length && current.includeEditorContext,
      ...(requestFiles.length ? { requestFiles: requestFiles.map(file => ({ path: file.fullPath })) } : {}),
      ...(attachments.length > 0 ? { attachments: attachments.map(file => ({ path: file.fullPath })) } : {}) };
    const rejection = promptRejection(text, { type: 'chat/send', payload: message }, attachments.map(file => file.fullPath));
    if (rejection) return { ok: false, ...rejection };
    if (!send('chat/steer', message)) return { ok: false, reason: 'hostUnavailable' };
    dispatch({ type: 'userSend', id: message.clientMessageId, at: Date.now(), text, attachments, requestFiles, clearDraft: true, queued: true, preserveDraftTarget: true });
    rememberPrompt(current.session?.workingDirectory ?? '', text);
    return { ok: true };
  }, [sendMessage]);
  /** Whether the side panel's topic has an answer on its way (or a question omp has not taken yet). */
  const btwRunning = (): boolean => { const panel = latest.current.btw; return !!panel && (panel.pending !== undefined || btwTurns(panel.record).at(-1)?.status === 'running'); };
  /** Stops only the side panel's own answer; the conversation's run is never touched. */
  const cancelBtw = (): void => { const panel = latest.current.btw; if (panel && btwRunning()) send('btw/cancel', panel.topicId ? { recordId: panel.topicId } : {}); };
  /** `/btw [question]`: open a new side topic; only a nonempty question starts an engine request. */
  const openBtw = (question: string): SendResult => {
    if (pendingSwitch.current) return { ok: false, reason: 'busy' };
    if (latest.current.bridge.state !== 'running') return { ok: false, reason: 'hostUnavailable' };
    if (question.length > MAX_BTW_CHARS) return refuseCommand(translate('slash.btwTooLong'));
    cancelBtw();
    const pending = question ? { requestId: newId(), question } : undefined;
    if (pending && !send('btw/ask', pending)) return { ok: false, reason: 'hostUnavailable' };
    dispatch({ type: 'btwOpen', pending, sessionId: latest.current.session?.sessionId });
    return { ok: true };
  };
  /** A follow-up in the panel's topic (a new topic when the first question never started one). */
  const askBtw = (question: string): boolean => {
    const panel = latest.current.btw;
    if (!panel || pendingSwitch.current) return false;
    const requestId = newId();
    if (!send('btw/ask', { requestId, question, ...(panel.topicId ? { recordId: panel.topicId } : {}) })) return false;
    dispatch({ type: 'btwAsk', requestId, question });
    return true;
  };
  const closeBtw = (): void => { if (pendingSwitch.current) return; cancelBtw(); dispatch({ type: 'btwClose' }); window.requestAnimationFrame(() => inputRef.current?.focus()); };
  const retryTurn = useCallback((item: TurnErrorItem) => {
    if (item.retryText === undefined) return;
    const result = sendMessage(item.retryText, item.retryAttachments, false, item.retryTarget?.kind === 'main' ? 'local' : item.retryTarget ?? null, true, undefined, item.retryRequestFiles);
    if (!result.ok && result.reason !== 'busy') dispatch({ type: 'localNotice', level: 'error', message: makeTranslate(latest.current.locale)('error.hostUnavailable') });
  }, [sendMessage]);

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
    return !pendingSwitch.current && !current.pendingNewSession && !current.pendingMessageAction && !current.tabActivation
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
  const historyScope = useRef({ workspaceKey, sessionId });
  useEffect(() => {
    const before = historyScope.current; historyScope.current = { workspaceKey, sessionId };
    if (before.workspaceKey !== workspaceKey || (before.sessionId !== sessionId && !history.pendingId)) setListOpen(false);
  }, [workspaceKey, sessionId, history.pendingId]);
  const sessionBlocked = !connected || recovering || busy || newSessionPending || modal || state.session?.hasPendingAsyncWork === true || attention.terminal > 0 || state.pendingQueued.some(item => !item.failed);
  const tabBlocked = !connected || recovering || newSessionPending;
  const actionSession = conversationReady && !newSessionPending && !state.replaying ? sessionId : undefined;
  // Commands stay on the live sending page and never use a tab preview, a restored title, or a partner-name lookup.
  const approvalSource = activeTab === 'chat' && workspaceKey && actionSession && roster?.sessionId === actionSession && !roster.pendingAction ? actionSession : undefined;
  const canPostApproval = useCallback((root: string, source: string, approval: AppState['relayApprovals'][number]) => {
    const current = latest.current, tabs = current.tabs;
    return canSwitchTab() && activeTabRef.current === 'chat' && !current.replaying && !current.warmReplaySessionId
      && current.session?.recoveryStatus !== 'failed' && current.session?.sessionId === source && sameRoot(current.session.workingDirectory, root)
      && tabs?.sessionId === source && !tabs.pendingAction && sameRoot(tabs.root, root) && approval.sessionId !== source
      && (approval.target.kind === 'main' ? tabs.main === approval.sessionId
        : tabs.tabs.some(row => row.sessionId === approval.sessionId && row.partner.kind === approval.target.kind && row.partner.id === approval.target.id))
      && current.relayApprovals.includes(approval);
  }, [canSwitchTab]);
  const actionPrompt = state.phase === 'running' && state.activePromptId !== state.cancellingPromptId ? state.activePromptId : undefined;
  const continueStopped = useCallback((promptId: string) => {
    if (!actionSession || pendingSwitch.current || sending.current || queueSubmitting.current) return;
    const requestId = newId();
    pendingSwitch.current = { id: requestId };
    if (!send('chat/messageAction', { action: 'continue', requestId, promptId, sessionId: actionSession })) {
      pendingSwitch.current = undefined;
      dispatch({ type: 'localNotice', level: 'error', message: makeTranslate(latest.current.locale)('error.hostUnavailable') });
      return;
    }
    dispatch({ type: 'messageActionRequested', requestId });
  }, [actionSession]);
  const bubbleActions = useMemo(() => {
    const scope = { sessionId: actionSession, activePromptId: actionPrompt, idle: !sessionBlocked };
    return { ...scope, run(target: MessageTarget, action: MessageAction) {
      if (!canActOnBubble(scope, target, action) || pendingSwitch.current
        || (action !== 'cancel' && (sending.current || queueSubmitting.current))
        || !latest.current.items.some(item => (item.kind === 'user' || item.kind === 'assistant') && item.actionTarget === target)) return;
      // Take the same synchronous lock as Send/New/Tab before posting; only host events change the transcript.
      const requestId = newId();
      pendingSwitch.current = { id: requestId };
      if (!send('chat/messageAction', { requestId, action, sessionId: target.sessionId, role: target.role, bubbleId: target.bubbleId,
        ...(action === 'cancel' ? { promptId: target.promptId } : { entryId: target.entryId }) })) {
        pendingSwitch.current = undefined;
        dispatch({ type: 'localNotice', level: 'error', message: makeTranslate(latest.current.locale)('error.hostUnavailable') });
        return;
      }
      dispatch({ type: 'messageActionRequested', requestId, cancelPromptId: action === 'cancel' ? target.promptId : undefined });
    } };
  }, [actionSession, actionPrompt, sessionBlocked]);
  const openList = () => { if (!preview) { setTab('chat'); setListOpen(true); history.command('refresh'); } };
  const closeList = () => { setListOpen(false); window.requestAnimationFrame(() => document.querySelector<HTMLButtonElement>('[data-testid="session-quick"]')?.focus()); };
  const openWork = (view?: RequestedWorkView) => { setWorkView(view ?? workView); setTab('work'); };
  const openRuns = () => { setAgentsView('running'); setTab('agents'); };
  /** A Tools view id (a chip, an id older builds used, or `hooks`) opens where it lives now: a Tools chip, or the Work tab's Automation view for the project hooks. Other ids are ignored. */
  const openTools = (view: string) => {
    const target = toolsTarget(view);
    if (target?.tab === 'tools') { setToolsView(target.view); setTab('tools'); }
    // The rules name roles and teams: the list is read again, as opening the Agents tab does.
    else if (target) { openWork(target.view); if (connected) send('agents/command', { requestId: newId(), action: 'refresh' }); }
  };
  /** An automation run's conversation (a background tab): switched to like a history entry, then Chat shows it. */
  const openConversation = (id: string) => { if (switchSession(newId(), workspaceKey, id)) { setTab('chat'); setListOpen(false); } };
  const workRequest = state.workRequest;
  useEffect(() => {
    if (!workRequest || modal) return;
    if (['review', 'progress', 'plan', 'workflow', 'codeReview', 'automation', 'terminal', 'history'].includes(workRequest.view)) openWork(workRequest.view as RequestedWorkView);
    else if (workRequest.view === 'background') openRuns();
    else openTools(workRequest.view);
  }, [workRequest?.seq]);
  // The editor's "Add to Knowledge ▸ New": Tools › Knowledge opens its new-knowledge form with the lines (a draft for another workspace is not ours).
  const draftSeq = state.knowledgeDraft?.seq;
  useEffect(() => {
    const draft = state.knowledgeDraft;
    if (!draft || (workspaceKey && !sameRoot(draft.payload.root, workspaceKey))) return;
    setToolsView('knowledge'); setTab('tools');
  }, [draftSeq]);
  /** A started workflow (Work or Tools) sends its task to the current conversation and opens Chat. */
  const continueWork = (task?: string) => {
    const instruction = state.locale.startsWith('ko') ? '현재 작업 계획을 확인하고 미완료 단계부터 이어서 진행해 주세요. 기존 변경과 검증 결과를 먼저 확인하고, 완료하지 않은 작업을 완료했다고 보고하지 마세요.' : 'Review the current work plan and continue from the unfinished step. Check existing changes and verification evidence first; do not report unverified work as complete.';
    const result = sendMessage(task ? instruction + '\n\n' + task : instruction, [], false, 'local'); if (result.ok) setTab('chat');
  };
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
    if (setupRequired && !availableWhileRequired(next)) return;
    chatByTabKeys.current = byKeys && next === 'chat';
    if (next === 'work') openWork();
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
        if (scopedTabs) return refuseCommand(translate('composer.goalPartnerTab'));
        if (goal.card) return refuseCommand(translate('slash.goalPending'));
        if (!actionSession || !workspaceKey) return { ok: false, reason: 'busy' };
        goal.open(args); return { ok: true };
      case 'btw': return openBtw(args);
    }
  };
  const planTotal = state.session?.planTaskCount ?? 0;
  const planOpen = state.session?.planOpenCount ?? 0;
  const completed = planTotal - planOpen;

  const requestCard = permission
    ? <PermissionDialog key={permission.requestId} request={permission} position={state.permissionDone + 1} total={state.permissionDone + state.permissions.length} shortcuts={shortcuts} onRespond={respondPermission} onExpired={dropPermission} />
    : dialog
      ? <GenericDialog key={dialog.requestId} request={dialog} position={state.dialogDone + 1} total={state.dialogDone + state.dialogs.length} shortcuts={shortcuts} onRespond={respondDialog} onDraftChange={(requestId, text) => dispatch({ type: 'dialogDraft', requestId, text })} onExpired={dropDialog} />
      : goal.card
        ? <GoalCard key={goal.card.key} card={goal.card} root={workspaceKey} sessionId={sessionId ?? ''} busy={busy || newSessionPending} onClose={goal.close} />
        : null;

  return <RemainingQuotaContext value={state.hello?.showRemainingQuota === true}>
    <LocaleContext value={state.locale}><I18nContext value={translate}><KnowledgeProvider root={workspaceKey} sessionId={sessionId} connected={connected}><TeamsContext value={state.agents?.teams ?? NO_ROSTER}><RolesContext value={state.agents?.roles ?? NO_ROSTER}><MainRoleContext value={state.agents?.main}><OpenPartnerContext value={openPartner}><div className="app">
    <TabBar active={activeTab} onChange={changeTab} bridge={state.bridge} required={setupRequired} badges={tabBadges} accountAttention={accountAttention} inert={false} engine={state.engine} />
    <main className="main">
      <section id="page-chat" className="tab-page chat-page" role="tabpanel" aria-labelledby="tab-chat" hidden={activeTab !== 'chat'} inert={activeTab !== 'chat' || undefined}>
        <SessionHeader sessionId={shownId} name={preview ? snapshot?.title : sessionName} title={preview ? sessionLabel(translate, shownId, snapshot?.title || previewRow?.title) : sessionTitle} history={history} disabled={!actionSession} newDisabled={tabBlocked} onNew={newSession} listOpen={listOpen} onToggleList={() => { if (listOpen) closeList(); else openList(); }}>
          <PartnerPicker key={workspaceKey} tabs={roster} agents={state.agents} replies={state.conversationReplies} sessionId={sessionId} disabled={!connected || (recovering && !activation) || (navigationPending && !activation)} activating={activation?.desired} replaySessionId={state.warmReplaySessionId} busy={busy || state.session?.hasPendingAsyncWork === true} lockedTitle={newSessionPending ? translate('partner.locked') : undefined} openRef={openPartnerTab} shortcuts={shortcuts} input={inputRef} onSwitch={switchTab} onRefreshRoster={() => { if (connected) send('agents/command', { requestId: newId(), action: 'refresh' }); }} />
        </SessionHeader>
        <div className="conversation-list-anchor">{listOpen && <div ref={listRef} id="conversation-list" className="conversation-list"><SessionHistory locale={state.locale} sessionId={sessionId} sessionName={sessionName} sessionTitle={sessionTitle} partner={scopedTabs?.partner ?? { kind: 'main' }} history={history} renameDisabled={!actionSession} disabled={sessionBlocked} newDisabled={tabBlocked} switchDisabled={tabBlocked} onNew={newSession} onOpened={closeList} onClose={closeList} /></div>}</div>
        <ConnectionBanner bridge={state.bridge} onRestart={() => send('bridge/restart', {})} onOpenLog={() => send('log/open', {})} /><EngineNotice engine={state.engine} /><UndeliveredStatusBanner />
        {!preview && (recovering || recoveryFailed) && <div className={recoveryFailed ? 'banner error' : 'banner warning'} role="status" data-testid="session-recovery">
          {recoveryFailed ? <Icon name="error" size={14} /> : <span className="spinner" aria-hidden="true" />}
          <span className="banner-text">{state.session?.recoveryMessage || translate('recovery.checking')}</span>
          {recoveryFailed && connected && <span className="banner-actions">
            <button type="button" className="btn primary" onClick={() => send('session/recover', {})}>{translate('recovery.retry')}</button>
            <button type="button" className="btn" onClick={openList}>{translate('recovery.openHistory')}</button>
            <button type="button" className="btn" disabled={tabBlocked} onClick={newSession}>{translate('recovery.new')}</button>
          </span>}
        </div>}
        <BubbleActionsContext.Provider value={bubbleActions}>
          <Transcript key={shownId} preview={preview} controlsEnabled={conversationReady && !newSessionPending && !state.replaying}
            root={preview ? undefined : workspaceKey} sessionId={preview ? undefined : sessionId} teamId={shownPartner?.kind === 'team' ? shownPartner.id : undefined}
            items={transcriptItems} busy={!preview && busy} replaying={!preview && state.replaying}
            pendingAsyncWork={state.session?.hasPendingAsyncWork !== false}
            replayRevision={state.replayRevision} replayTruncated={preview ? !!snapshot?.truncated : state.replayTruncated} showTurnBenchmarks={state.hello?.showTurnBenchmarks !== false}
            canRetry={conversationReady && !state.replaying && !busy && !newSessionPending && !modal} onRetry={retryTurn} onContinue={continueStopped}
            request={preview ? null : requestCard} findEnabled={activeTab === 'chat' && !preview} shortcuts={shortcuts} />
        </BubbleActionsContext.Provider>
        {approvalSource && roster && <RelayApprovals approvals={state.relayApprovals} root={workspaceKey} sourceSessionId={approvalSource} tabs={roster} canPost={canPostApproval} />}
        {!preview && (planOpen > 0 || workCount > 0 || attention.hooks > 0) && <div className="activity-chips" data-testid="activity-chips">
          {planOpen > 0 && <button className="activity-chip" type="button" data-testid="activity-plan" onClick={() => openWork('progress')}>{translate('work.view.progress')} {completed}/{planTotal}</button>}
          {(['review', 'codeReview', 'workflow', 'history'] as const).filter(view => attention[view] > 0).map(view => <button className="activity-chip" type="button" key={view} data-testid={`activity-${view}`} onClick={() => openWork(view)}>{translate(ACTIVITY_LABELS[view])} {attention[view]}</button>)}
          {attention.hooks > 0 && <button className="activity-chip" type="button" data-testid="activity-hooks" onClick={() => openTools('hooks')}>{translate('work.view.automation')} {attention.hooks}</button>}
        </div>}
        {!preview && state.btw && <BtwPanel panel={state.btw} name={partnerName ?? 'POMP'} connected={conversationReady && !newSessionPending} onAsk={askBtw} onClose={closeBtw} />}
        {!preview && <LiveAgentProgress disabled={!conversationReady || newSessionPending || state.replaying} sessionId={sessionId} promptId={state.activePromptId} items={state.items} />}
        {!preview && <ChatQueue state={state.queue} replies={state.conversationReplies} sessionId={sessionId} disabled={!conversationReady || newSessionPending || modal} pendingSends={state.pendingQueued} onRecover={item => { dispatch({ type: 'recoverQueueSend', id: item.clientMessageId }); inputRef.current?.focus(); }} />}
        <Composer locale={state.locale} workspaceKey={workspaceKey} sessionId={sessionId} model={state.session?.model} session={state.session} setup={state.setup} setupReplies={state.setupReplies} onManageAccounts={() => changeTab('accounts')} inputRef={inputRef} connected={conversationReady && !preview} busy={busy}
          defaultTab={defaultTabShown(state)}
          active={activeTab === 'chat' && !preview} switchingDraft={switchingDraft} composerTab={state.composerTab}
          queueBlocked={state.phase === 'sending' || state.pendingQueued.some(item => !item.failed)} requestPending={modal || state.replaying || activeTab !== 'chat' || preview} newSessionPending={newSessionPending} draft={state.composer} dispatch={dispatch} includeEditorContext={state.includeEditorContext} onIncludeEditorContextChange={value => dispatch({ type: 'setIncludeEditorContext', value })} onSend={sendMessage} onSteer={steerMessage} onStop={() => { if (!pendingSwitch.current && sessionId) send('chat/stop', { sessionId }); }}
          questionsEnabled={state.hello?.questionsEnabled}
          commands={state.commands.commands} commandsHidden={state.commands.hidden} onCommand={handleCommand} skillsOff={goal.skillsOff} prefill={prefill} insertSkill={insertSkill} insertText={insertText} basketRequest={basketRequest} basketTokens={state.basketTokens} agents={state.agents} shortcuts={shortcuts}
          composerPredictions={state.hello?.composerPredictions === true} wordCompletion={state.hello?.wordCompletion !== false} transcript={state.items} approvalMode={state.hello?.approvalMode} permissionModeReply={state.permissionModeReply} editorFollow={state.editorFollow} computer={state.computer} computerReply={state.computerReply} dictation={state.dictation} dictationReply={state.dictationReply} selectedTarget={state.selectedTarget} onSelectTarget={target => dispatch({ type: 'selectTarget', target })} partnerName={partnerName} partner={scopedTabs?.partner} onOpenPartner={openPartner} />
      </section>
      <section id="page-work" className="tab-page work-page" role="tabpanel" aria-labelledby="tab-work" hidden={activeTab !== 'work'} inert={activeTab !== 'work' || preview || undefined}>
        <WorkTab locale={state.locale} plans={plans} workspaceKey={workspaceKey} sessionId={sessionId} connected={conversationReady} busy={busy} newSessionPending={newSessionPending} inert={activeTab !== 'work' || preview} attention={attention} requestedView={workView} onViewChange={setWorkView} onContinue={continueWork} onSolve={text => {
          const result = sendMessage(text, [], false, undefined, true, false); if (result.ok) setTab('chat');
          return result;
        }} onOpenWorkflows={() => openTools('workflows')} agents={state.agents} onShowPermissions={() => openTools('permissions')} onOpenConversation={openConversation} />
      </section>
      <section id="page-agents" className="tab-page agents-page" role="tabpanel" aria-labelledby="tab-agents" hidden={activeTab !== 'agents'} inert={activeTab !== 'agents' || preview || undefined}>
        <AgentsPanel agents={state.agents} replies={state.agentsReplies} setup={state.setup} setupReplies={state.setupReplies} cmd={setupCmd} connected={connected} inert={activeTab !== 'agents' || preview} sessionId={sessionId} view={agentsView} onViewChange={setAgentsView} onSelectTarget={openPartner} workspaceKey={workspaceKey} busy={busy} />
      </section>
      <section id="page-tools" className="tab-page" role="tabpanel" aria-labelledby="tab-tools" hidden={activeTab !== 'tools'} inert={activeTab !== 'tools' || preview || undefined}>
        <ToolsTab active={activeTab === 'tools' && !preview} locale={state.locale} workspaceKey={workspaceKey} sessionId={sessionId} connected={connected} busy={busy} newSessionPending={newSessionPending} inert={activeTab !== 'tools' || preview} requestedView={toolsView} onViewChange={setToolsView} onUseSkill={name => { setTab('chat'); setListOpen(false); setInsertSkill(previous => ({ name, seq: (previous?.seq ?? 0) + 1 })); }} knowledgeDraft={state.knowledgeDraft} onInsertText={insertIntoChat} />
      </section>
      <section id="page-remote" className="tab-page" role="tabpanel" aria-labelledby="tab-remote" hidden={activeTab !== 'remote'} inert={activeTab !== 'remote' || undefined}>
        {activeTab === 'remote' && <RemotePanel setup={state.setup} replies={state.setupReplies} cmd={setupCmd} required={setupRequired} connected={connected} />}
      </section>
      <section id="page-accounts" className="tab-page" role="tabpanel" aria-labelledby="tab-accounts" hidden={activeTab !== 'accounts'} inert={activeTab !== 'accounts' || undefined}>
        {activeTab === 'accounts' && <SetupPanel setup={state.setup} replies={state.setupReplies} cmd={setupCmd} sessionModel={state.session?.model} required={setupRequired} showSignIn={tab === 'login'} connected={connected} locale={state.locale} inert={false} onOpenRemote={() => changeTab('remote')} />}
      </section>
    </main>
  </div></OpenPartnerContext></MainRoleContext></RolesContext></TeamsContext></KnowledgeProvider></I18nContext></LocaleContext>
  </RemainingQuotaContext>;
}
