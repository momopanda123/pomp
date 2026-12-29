import { reportStatus, useStatusReport } from '../statusBar';
import { Fragment, useCallback, useContext, useEffect, useId, useLayoutEffect, useMemo, useRef, useState, type ClipboardEvent, type CompositionEvent, type Dispatch, type DragEvent, type FormEvent, type KeyboardEvent, type PointerEvent as ReactPointerEvent, type RefObject } from 'react';
import { isAcpChat, ModeContext } from '../modeContext';
import { parseClipboardReference } from '../codeReferences';
import { copiedMessage, rememberCopiedDraft } from '../copiedMessage';
import { referenceTitle, validInlineFile } from '../inlineFileReferences';
import { isFileDrag, sendDroppedFiles } from '../hooks';
import { editReferenceDraft, editTextareaDraft, expandReferenceDraft, hasInlineChips, insertReferences, pathReferences, removeDraftRanges, resolveFilePaste, restoreReferenceDraft, type ReferenceDraft, type SelectionRange } from '../referenceDraft';
import { useInputSelection } from '../useInputSelection';
import { addAttachments, applyReferenceEdit, conflictingRanges, MENTION_LIMIT, requestFileFromPayload, requestScopeError, restoreRequestFiles, type ComposerState } from '../composerState';
import { COMPOSER_CONTROLS, focusControlOrInput, setComposerControlHidden, showAllComposerControls, useHiddenComposerControls } from '../composerControls';
import { clampComposerHeight, composerMaxHeight, COMPOSER_MIN_HEIGHT_PX, setComposerHeight, useComposerHeight } from '../composerHeight';
import { applyDictation, startDictationAnchor, type DictationAnchor } from '../dictation';
import { newId } from '../format';
import type { ConversationPartner } from '../conversationProtocol';
import { useT, type MessageKey, type Translate } from '../i18n';
import { usableKnowledge } from '../knowledge';
import { useKnowledge } from '../knowledgeState';
import { promptRejection, type SendFailure, type SendResult } from '../limits';
import { onMessage, send, APPROVAL_MODES, DEFAULT_SHORTCUTS, type CommandInfo, type ApprovalMode, type PageShortcuts, type PermissionModeResult, type BasketTokens, type ModelInfo, type SendTarget, type SessionInfoPayload, type WorkspaceFile } from '../protocol';
import { requestFilePayload, type DraftRequestFile, type ComputerReplyPayload, type ComputerStatePayload, type DictationReplyPayload, type DictationStatePayload, type EditorFollowState, type UiToHost } from '../protocol';
import { matchesShortcut } from '../shortcuts';
import { useComposerPrediction } from '../useComposerPrediction';
import { useHostCommand } from '../useHostCommand';
import { useWordCompletion } from '../useWordCompletion';
import { ComposerField, fieldInput } from './ComposerField';
import { AttachmentInputElement, type ComposerInputElement } from './AttachmentInputElement';
import { acpRefusesCommand, commandCatalog, managedSlashNotice, isBuiltinCommand, COMMAND_ALIASES, resolveEngineCommand, slashMatches, slashTakesReferences, type BuiltinCommand, type SlashMatch, type PaletteCommand } from '../slashCommands';
import { isAcpSession, type SetupReply, type SetupState } from '../setup';
import type { Action, EditorPrefill, TranscriptItem } from '../state';
import { targetKey, targetPayload } from '../teamsCache';
import { relayTarget, useRecipients } from './useRecipients';
import { ComputerToggle } from './ComputerToggle';
import { DictationButton } from './DictationButton';
import { ConfirmPopover } from './ConfirmPopover';
import { markMenuHandled, useContextMenu, type ContextMenuItem } from './ContextMenu';
import { PickerPopover } from './ModelPickers';
import { plainControls, revealControls } from './RevealControls';
import { ContextBasket } from './ContextBasket';
import { DestinationAvatar } from './AgentsTables';
import { Icon } from './Icon';
import { ModelPickers } from './ModelPickers';
import { ContextMeter, FAST_REPLY_TIMEOUT_MS, QuotaMeter } from './ComposerMeters';
import { matches as matchesQuery } from './ui';
import { promptHistory, type PromptEntry } from '../promptHistory';

const MAX_HEIGHT_PX = 200;
const STOP_FEEDBACK_MS = 4000;
// Popups inside the composer keep their own right-click and keyboard menus; the composer's control menu skips them.
const COMPOSER_POPUPS = '.context-popover, .context-breakdown, .picker-pop, .mention-popup, .quota-popover, .confirm-popover, .context-menu';
const MENTION_DEBOUNCE_MS = 150;
// The page and the host carry these out themselves; see acpRefusesCommand for the others.
const ACP_LOCAL: Partial<Record<BuiltinCommand, true>> = {
  new: true, sessions: true, model: true, thinking: true, accounts: true, login: true, usage: true,
  agents: true, agent: true, team: true, steer: true, help: true, persistent: true, ultra: true, permissions: true, computer: true,
  rename: true, work: true, btw: true,
};
const WITH_ARGS: Partial<Record<BuiltinCommand, true>> = { compact: true, rename: true, goal: true, persistent: true, ultra: true, steer: true, btw: true, agent: true, team: true };
export type AppCommand = Exclude<BuiltinCommand, 'model' | 'thinking' | 'persistent' | 'ultra' | 'permissions' | 'agent' | 'team' | 'computer' | 'steer' | 'help'>;

interface ComposerProps {
  locale: string;
  workspaceKey?: string;
  sessionId?: string; model?: ModelInfo;
  /** What the model and thinking-level pickers show and change. */
  session: SessionInfoPayload | null;
  setup: SetupState | null;
  setupReplies: SetupReply[];
  /** Opens the account panel (offered at the foot of the model picker). */
  onManageAccounts: () => void;
  inputRef: RefObject<ComposerInputElement | null>;
  connected: boolean;
  composerPredictions?: boolean;
  /** Word completion (Tools > Options > Pomp > Chat): the rest of the word being typed, from this workspace's words. */
  wordCompletion?: boolean;
  /** The conversation: its words feed word completion. */
  transcript: readonly TranscriptItem[];
  busy: boolean;
  queueBlocked?: boolean;
  insertSkill?: { name: string; seq: number };
  /** Text the user chose elsewhere (a saved prompt or note) to put at the caret. */
  insertText?: { text: string; seq: number };
  basketRequest?: number;
  /** The latest workspace/basketTokens reply (what the next message adds beyond its text): the context bar's hatched part. */
  basketTokens?: BasketTokens | null;
  active: boolean;
  requestPending: boolean;
  newSessionPending: boolean;
  includeEditorContext: boolean;
  onIncludeEditorContextChange: (value: boolean) => void;
  draft: ComposerState;
  composerTab: string;
  /** A local text draft only. No session controls or engine shortcuts until its actual session is routable. */
  switchingDraft?: { sessionId?: string; draft: ComposerState };
  dispatch: Dispatch<Action>;
  /** `target` undefined: the chosen one-message target; null: the conversation itself. Editor sends also name the draft owner. */
  onSend: (text: string, attachments: WorkspaceFile[], clearDraft?: boolean, target?: SendTarget | null, preserveDraftTarget?: boolean, includeEditorContext?: boolean, requestFiles?: DraftRequestFile[], editorOwner?: string, restoreMode?: 'normal' | 'ultra', editorSnapshot?: string, readOnly?: boolean) => SendResult;
  onStop: () => void;
  commands: CommandInfo[];
  /** Commands the host left out because the list passed its message size. */
  commandsHidden?: number;
  onCommand: (name: AppCommand, args: string) => SendResult;
  /** `/steer <text>`: to the running agent now (with nothing running, an ordinary send) with the draft's attachments. */
  onSteer: (text: string, attachments: WorkspaceFile[], requestFiles?: DraftRequestFile[]) => SendResult;
  /** Skills the Tools tab switched off: the command list leaves them out. */
  skillsOff?: readonly string[];
  /** The next editor request for this confirmed conversation. */
  prefill?: EditorPrefill;
  /** The page's shortcuts (host/hello); absent = DEFAULT_SHORTCUTS. */
  shortcuts?: PageShortcuts;
  /** Applied host approval mode shown by the permission chip. */
  approvalMode?: ApprovalMode;
  questionsEnabled?: boolean;
  /** The latest permission/modeResult. */
  permissionModeReply?: PermissionModeResult | null;
  editorFollow?: EditorFollowState | null;
  /** Computer use of this conversation (computer/state, computer/reply). */
  computer?: ComputerStatePayload | null;
  computerReply?: ComputerReplyPayload | null;
  /** Voice input of this conversation (dictation/state, dictation/reply): the microphone button left of Send. */
  dictation?: DictationStatePayload | null;
  dictationReply?: DictationReplyPayload | null;
  workTargets?: boolean;
  onSelectTarget: (target?: SendTarget) => void;
  /** The current partner is reached by clearing the one-message target, not by relaying to itself. */
  partner?: ConversationPartner;
  /** `/agent name` and `/team id` without a message open that partner tab instead of a one-message target. */
  onOpenPartner: (target: SendTarget, defer: false) => SendResult;
}

function failureText(t: Translate, failure: SendFailure): string | null {
  switch (failure.reason) {
    case 'tooLarge':
      return t('composer.tooLarge');
    case 'tooLargeEncoded':
      return t('composer.tooLargeEncoded');
    case 'tooManyChars':
      return t('dialog.charLimit');
    case 'hostUnavailable':
      return t('composer.sendFailed');
    case 'busy':
    case 'notified':
      return null;
  }
}

function FilePath({ path }: { path: string }) {
  const split = Math.max(path.lastIndexOf('/'), path.lastIndexOf('\\')) + 1;
  return <><span className="file-directory">{revealControls(path.slice(0, split))}</span><strong>{revealControls(path.slice(split))}</strong></>;
}

function LiveEditorControls({ state, disabled, shortcuts, inputRef, t }: { state?: EditorFollowState | null; disabled: boolean; shortcuts: PageShortcuts; inputRef: RefObject<HTMLElement | null>; t: Translate }) {
  const [pending, setPending] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    if (pending && state?.requestId === pending) {
      setPending(null);
      setError(state.error || null);
    }
  }, [state, pending]);
  useEffect(() => {
    if (!pending) return;
    const timer = window.setTimeout(() => { setPending(null); setError(t('setup.noReply')); }, FAST_REPLY_TIMEOUT_MS);
    return () => window.clearTimeout(timer);
  }, [pending, t]);
  const unavailable = !state || disabled || pending !== null;
  const request = useCallback((action: Omit<UiToHost['ui/editorFollow'], 'requestId'>) => {
    if (unavailable) return;
    inputRef.current?.focus({ preventScroll: true });
    const requestId = newId();
    setError(null); setPending(requestId);
    if (!send('ui/editorFollow', { ...action, requestId })) {
      setPending(null); setError(t('error.hostUnavailable'));
    }
  }, [unavailable, inputRef, t]);
  useEffect(() => {
    const onKeyDown = (event: globalThis.KeyboardEvent): void => {
      if (unavailable || event.defaultPrevented || document.querySelector('.overlay .dialog')) return;
      const input = inputRef.current;
      if (!input || input.closest('[hidden], [inert]')) return;
      // Other explicit inputs (search, rename, settings, terminal) retain their own keyboard and focus.
      const target = event.target;
      if (target instanceof Element && target !== input && target.closest('input, textarea, select, [contenteditable]:not([contenteditable="false"]), [role="textbox"], .xterm')) return;
      const live = matchesShortcut(event, shortcuts.liveFollow);
      if (!live && !matchesShortcut(event, shortcuts.liveBookmarks)) return;
      event.preventDefault(); event.stopPropagation();
      request(live ? { action: 'set', live: !state?.live } : { action: 'set', bookmarks: !state?.bookmarks });
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [unavailable, inputRef, shortcuts.liveFollow, shortcuts.liveBookmarks, state?.live, state?.bookmarks, request]);
  // Named like the other composer buttons; the shortcut is in aria-keyshortcuts (and in the screen guide).
  const liveLabel = t('composer.live');
  const bookmarksLabel = t('composer.bookmarks');
  // A failed Live/bookmark change is reported in the VS status bar, not between the buttons.
  useStatusReport(error);
  return <span className="live-editor-controls" role="group" aria-label={t('composer.liveControls')}>
    <button type="button" className="icon-btn" data-testid="live-bookmarks" aria-pressed={state?.bookmarks === true} aria-label={bookmarksLabel} aria-keyshortcuts={shortcuts.liveBookmarks.replace(/^Ctrl\+/, 'Control+').replace(/\bEsc$/, 'Escape') || undefined} disabled={unavailable}
      title={bookmarksLabel} onMouseDown={event => event.preventDefault()} onClick={() => request({ action: 'set', bookmarks: !state?.bookmarks })}><Icon name="bookmark" size={14} /></button>
    <button type="button" className="icon-btn" data-testid="live-follow" aria-pressed={state?.live === true} aria-label={liveLabel} aria-keyshortcuts={shortcuts.liveFollow.replace(/^Ctrl\+/, 'Control+').replace(/\bEsc$/, 'Escape') || undefined} disabled={unavailable}
      title={liveLabel} onMouseDown={event => event.preventDefault()} onClick={() => request({ action: 'set', live: !state?.live })}><Icon name="live" size={14} /></button>
  </span>;
}

export function Composer({ locale, workspaceKey, sessionId, model, session, setup, setupReplies, onManageAccounts, inputRef, connected, composerPredictions = false, wordCompletion = false, transcript, busy, queueBlocked = false, insertSkill, insertText, basketRequest = 0, basketTokens, active, requestPending, newSessionPending, includeEditorContext, onIncludeEditorContextChange, draft, composerTab, switchingDraft, dispatch, onSend, onStop, commands, commandsHidden, onCommand, onSteer, skillsOff, prefill, shortcuts = DEFAULT_SHORTCUTS, approvalMode, permissionModeReply, questionsEnabled, editorFollow, computer, computerReply, dictation, dictationReply, workTargets, onSelectTarget, partner, onOpenPartner }: ComposerProps) {
  const { selectedTarget } = draft;
  const t = useT();
  const standalone = isAcpSession(session);
  const acp = isAcpChat(session, setup?.currentModel);
  const focusInput = useCallback(() => inputRef.current?.focus(), [inputRef]);
  const [failure, setFailure] = useState<SendFailure | null>(null);
  const shownDraft = switchingDraft?.draft ?? draft;
  const shownTab = switchingDraft ? switchingDraft.sessionId : composerTab;
  // The native editor owns its preedit range until commit or blur. Replacing the last chip with
  // a first syllable can temporarily make the mirrored draft plain; do not replace its DOM node.
  const ime = useRef<{ owner: string; rich: boolean; trailing: number | null } | null>(null);
  const composition = ime.current;
  const composing = composition !== null && (switchingDraft !== undefined || connected) && (composition.owner === shownTab || (composition.owner === '' && !switchingDraft && shownDraft.composing));
  // Native undo belongs to one unsent draft. Once it contains a chip, keep the same editor
  // even when the last chip is cut; Undo must be able to put that chip back.
  const editor = useRef({ key: 0, tab: shownTab, workspace: workspaceKey, rich: false });
  const resetEditor = useRef(false);
  const interrupted = composition !== null && !composing;
  const changedTab = shownTab !== editor.current.tab && !(editor.current.tab === '' && shownTab && !switchingDraft);
  const newEditor = resetEditor.current || interrupted || changedTab || (!!editor.current.workspace && editor.current.workspace !== workspaceKey);
  const editorKey = editor.current.key + Number(newEditor);
  const rich = composing ? composition.rich : hasInlineChips(shownDraft) || (!newEditor && editor.current.rich);
  const previousSelection = useInputSelection(inputRef, editorKey, rich);
  useEffect(() => {
    if (!rich || !shownTab) return;
    return onMessage(message => {
      const el = inputRef.current;
      if (message.type === 'ui/pasteFilesResult' && message.payload.sessionId === shownTab && el instanceof AttachmentInputElement)
        el.rememberPasteResult(message.payload.requestId, message.payload.files);
    });
  }, [inputRef, rich, shownTab]);
  const endComposition = useCallback(() => {
    const current = ime.current;
    if (!current) return;
    ime.current = null;
    dispatch({ type: 'composerComposition', sessionId: current.owner, composing: false });
  }, [dispatch]);
  useLayoutEffect(() => {
    editor.current = { key: editorKey, tab: shownTab, workspace: workspaceKey, rich };
    resetEditor.current = false;
    if (interrupted) endComposition();
    // The first session/info names the existing anonymous draft, not a new editor.
    else if (ime.current?.owner === '' && shownTab) ime.current.owner = shownTab;
  }, [shownTab, workspaceKey, rich, interrupted, editorKey, endComposition]);
  const latest = useRef(draft);
  latest.current = draft;
  const popupId = useId();
  const slashId = useId();
  const noticeId = useId();
  const [inputFocused, setInputFocused] = useState(false);
  const [caret, setCaret] = useState({ start: draft.text.length, end: draft.text.length });
  const [slashDismissed, setSlashDismissed] = useState<string | null>(null);
  const [slashSelected, setSlashSelected] = useState(0);
  const [helpOpen, setHelpOpen] = useState(false);
  const [basketOpen, setBasketOpen] = useState(false);
  const basketRef = useRef<HTMLDivElement>(null);
  const basketButton = useRef<HTMLButtonElement>(null);
  const basketPop = useRef<HTMLDivElement>(null);
  const focusBasketOnOpen = useRef(false);
  const basketByKey = useRef(false);
  const basketComposing = useRef(false);
  useLayoutEffect(() => {
    if (!basketOpen || !focusBasketOnOpen.current) return;
    focusBasketOnOpen.current = false;
    const visible = (element: HTMLElement) => element.getClientRects().length > 0 && !element.closest('[hidden], [inert]');
    // Opened from the keyboard: the first attached file (its menu opens with the context-menu key).
    const file = basketByKey.current ? [...(basketPop.current?.querySelectorAll<HTMLElement>('[data-attachment-menu]') ?? [])].find(visible) : undefined;
    const control = file ?? [...(basketPop.current?.querySelectorAll<HTMLElement>('button:not(:disabled), input:not(:disabled), select:not(:disabled), textarea:not(:disabled), summary, [tabindex="0"]') ?? [])]
      .find(visible);
    (control ?? basketPop.current)?.focus({ preventScroll: true });
  }, [basketOpen]);
  // A native "choose recipient" command owns a tentative scope. Closing without a choice discards both.
  const [targetOpen, setTargetOpen] = useState<boolean | EditorPrefill>(false);
  // After an editor append, collapse the old rich selection before the next keystroke. DOM offsets use LF.
  const appendTab = useRef<string | undefined>(undefined);
  useLayoutEffect(() => {
    const tab = appendTab.current;
    appendTab.current = undefined;
    const el = inputRef.current;
    if (!tab || tab !== shownTab || !el || ime.current) return;
    const end = el.value.length;
    el.setSelectionRange(end, end);
    setCaret({ start: end, end });
  }, [shownDraft.text, shownTab, inputRef]);
  const chooseTarget = useCallback((target?: SendTarget) => {
    if (typeof targetOpen === 'object') {
      if (targetOpen.text) appendTab.current = targetOpen.sessionId;
      dispatch({ type: 'confirmRecipientPrefill', payload: targetOpen, target });
    } else onSelectTarget(target);
    setTargetOpen(false);
  }, [targetOpen, dispatch, onSelectTarget]);
  /** The send-target picker's search (shown past ten entries); empty again whenever the picker closes. */
  const [targetQuery, setTargetQuery] = useState('');
  useEffect(() => { if (!targetOpen) setTargetQuery(''); }, [targetOpen]);
  const targetRef = useRef<HTMLDivElement>(null);
  const targetButton = useRef<HTMLButtonElement>(null);
  // The applied POMP setting is shared across models and conversations.
  const permissionMode: ApprovalMode = approvalMode ?? 'alwaysAsk';
  const [permissionOpen, setPermissionOpen] = useState(false);
  const [permissionConfirm, setPermissionConfirm] = useState(false);
  const [permissionPending, setPermissionPending] = useState<string | null>(null);
  const permissionPendingRef = useRef<string | null>(null);
  const [permissionError, setPermissionError] = useState<string | null>(null);
  const permissionRef = useRef<HTMLDivElement>(null);
  const permissionButton = useRef<HTMLButtonElement>(null);
  const modes = useContext(ModeContext);
  const settingsLocked = !active || !connected || newSessionPending || !!modes?.pending;
  const permissionDisabled = settingsLocked || permissionPending !== null;
  const canSetQuestions = !settingsLocked && !!workspaceKey && !!sessionId && typeof questionsEnabled === 'boolean';
  const questions = useHostCommand('chat/questions', 'chat/questionsResult', { root: workspaceKey, sessionId }, canSetQuestions, () => {});
  const { mentions, resolve: resolveRecipient, choices, selected: selectedDestination, stepTarget, targetLost } = useRecipients({ partner, selectedTarget });
  const hasTargets = choices.length > 0 || !!selectedTarget;
  const targetLabel = selectedDestination?.name ?? selectedTarget?.id ?? t('composer.sendTarget');
  // An agent or team runs the message in its own tab and only the result comes back.
  const targetTitle = selectedDestination ? t('composer.targetRelayTitle', { name: selectedDestination.label }) : targetLost ?? t('composer.sendTarget');
  useEffect(() => {
    if (settingsLocked) { setTargetOpen(false); setBasketOpen(false); }
    else if (typeof targetOpen === 'object' && (targetOpen.sessionId !== sessionId || !hasTargets)) setTargetOpen(false);
  }, [settingsLocked, targetOpen, sessionId, hasTargets]);

  useEffect(() => {
    if (!targetOpen) return;
    const pointer = (event: PointerEvent) => {
      if (event.target instanceof Node && !targetRef.current?.contains(event.target)) setTargetOpen(false);
    };
    document.addEventListener('pointerdown', pointer, true);
    return () => document.removeEventListener('pointerdown', pointer, true);
  }, [targetOpen]);
  useEffect(() => {
    if (!permissionOpen) return;
    const pointer = (event: PointerEvent) => {
      if (event.target instanceof Node && !permissionRef.current?.contains(event.target)) setPermissionOpen(false);
    };
    document.addEventListener('pointerdown', pointer, true);
    return () => document.removeEventListener('pointerdown', pointer, true);
  }, [permissionOpen]);
  useEffect(() => { if (permissionDisabled) { setPermissionOpen(false); setPermissionConfirm(false); } }, [permissionDisabled]);
  useEffect(() => { if (targetOpen) { setPermissionOpen(false); setPermissionConfirm(false); } }, [targetOpen]);
  // Only the correlated result ends this request. host/hello carries the applied mode to every page.
  useEffect(() => {
    if (!permissionModeReply || permissionModeReply.requestId !== permissionPendingRef.current) return;
    permissionPendingRef.current = null; setPermissionPending(null);
    setPermissionError(permissionModeReply.ok ? null : permissionModeReply.error || t('error.hostUnavailable'));
  }, [permissionModeReply, t]);
  useEffect(() => {
    if (!permissionPending) return;
    const timer = window.setTimeout(() => {
      permissionPendingRef.current = null; setPermissionPending(null); setPermissionError(t('setup.noReply'));
    }, FAST_REPLY_TIMEOUT_MS);
    return () => window.clearTimeout(timer);
  }, [permissionPending, t]);
  useEffect(() => {
    permissionPendingRef.current = null; setPermissionPending(null); setPermissionError(null);
    setPermissionOpen(false); setPermissionConfirm(false);
  }, [connected, acp, sessionId, model?.id]);
  const setApprovalMode = (mode: ApprovalMode): void => {
    if (permissionDisabled || permissionPendingRef.current) return;
    const requestId = newId();
    permissionPendingRef.current = requestId; setPermissionPending(requestId); setPermissionError(null);
    if (!send('permission/mode', { requestId, mode })) {
      permissionPendingRef.current = null; setPermissionPending(null); setPermissionError(t('error.hostUnavailable'));
    }
  };
  const closePermission = (): void => { setPermissionOpen(false); setPermissionConfirm(false); focusControlOrInput(permissionButton.current, inputRef.current, { preventScroll: true }); };
  const closePermissionPopups = (): void => { setPermissionOpen(false); setPermissionConfirm(false); };
  const choosePermission = (mode: ApprovalMode): void => {
    if (mode === permissionMode) { closePermission(); return; }
    if (mode === 'yolo') { setPermissionOpen(false); setPermissionConfirm(true); return; }
    closePermission(); setApprovalMode(mode);
  };
  const [pickerRequest, setPickerRequest] = useState<{ kind: 'model' | 'thinking'; revision: number }>();
  const catalog = useMemo<PaletteCommand[]>(() => standalone
    ? commandCatalog([], t).filter(command => isBuiltinCommand(command.name) && ACP_LOCAL[command.name])
    : commandCatalog(commands, t, skillsOff).filter(command => !acp || !acpRefusesCommand(command.name, commands, false)), [standalone, acp, commands, t, skillsOff]);
  const matches = useMemo(() => slashMatches(draft.text, caret.start, caret.end, catalog), [draft.text, caret, catalog]);
  // Typed text that matches no command is not a command list: the arrows, Tab and Enter stay the input's own.
  const slash = connected && !draft.composing && !requestPending && (helpOpen || slashDismissed !== draft.text) ? (helpOpen ? catalog.map(command => ({ ...command, value: `/${command.name} ` })) : matches?.length ? matches : null) : null;
  const slashIndex = slash?.length ? Math.min(slashSelected, slash.length - 1) : 0;
  useEffect(() => { setSlashSelected(0); }, [draft.text, helpOpen]);
  useEffect(() => { if (slash?.length) document.getElementById(`${slashId}-${slashIndex}`)?.scrollIntoView({ block: 'nearest' }); }, [slashId, slashIndex, slash?.length]);
  useEffect(() => { if (requestPending) { setHelpOpen(false); setSlashDismissed(draft.text); } }, [requestPending]);
  useEffect(() => {
    if (!basketOpen) return;
    const pointer = (event: PointerEvent) => { if (event.target instanceof Node && !basketRef.current?.contains(event.target)) setBasketOpen(false); };
    document.addEventListener('pointerdown', pointer, true);
    return () => document.removeEventListener('pointerdown', pointer, true);
  }, [basketOpen]);
  const consumedSkill = useRef<number | undefined>(undefined);
  const lastSkill = useRef<string | undefined>(undefined);
  useEffect(() => {
    if (!insertSkill || consumedSkill.current === insertSkill.seq || requestPending || draft.composing) return;
    consumedSkill.current = insertSkill.seq;
    const listed = catalog.filter(command => command.group === 'skills').map(command => command.name);
    const qualified = `skill:${insertSkill.name}`;
    const entry = listed.find(name => (name === qualified || name === insertSkill.name) && resolveEngineCommand(name, commands, skillsOff) === qualified);
    if (!entry) {
      dispatch({ type: 'localNotice', level: 'warning', message: t('slash.unavailable', { command: `/${qualified}` }) });
      return;
    }
    // Only a leading palette shortcut is rewritten by the host. In prose the engine needs its explicit skill token.
    const token = `/${qualified}`;
    const oldSkills = [...draft.text.matchAll(/(?<!\S)\/(\S+?)(?=\s|$)[ \t]?/gu)].filter(match =>
      match[1] === lastSkill.current || (match[1]!.startsWith('skill:') ? resolveEngineCommand(match[1]!, commands, skillsOff)?.startsWith('skill:')
        : match.index === 0 && listed.includes(match[1]!)));
    lastSkill.current = qualified;
    const offset = (position: number) => Math.max(0, position - oldSkills.reduce((removed, match) => removed + Math.max(0, Math.min(position - match.index, match[0].length)), 0));
    const source = removeDraftRanges(draft, oldSkills.map(m => ({ start: m.index, end: m.index + m[0].length })));
    const range = { start: offset(caret.start), end: offset(caret.end) };
    const before = source.text.slice(0, range.start); const after = source.text.slice(range.end);
    const insertion = `${before && !/\s$/u.test(before) ? ' ' : ''}${token}${after.startsWith(' ') ? '' : ' '}`;
    const next = before + insertion + after; const position = before.length + insertion.length;
    dispatch({ type: 'composerReplace', draft: editReferenceDraft(source, next, position, range), caret: position });
    setCaret({ start: position, end: position }); setSlashDismissed(next);
    window.requestAnimationFrame(() => { inputRef.current?.focus(); inputRef.current?.setSelectionRange(position, position); });
  }, [insertSkill, requestPending, draft.composing]);
  const consumedText = useRef<number | undefined>(undefined);
  useEffect(() => {
    // A saved prompt or note the user chose: inserted at the caret as text, never sent automatically.
    if (!insertText || consumedText.current === insertText.seq || requestPending || draft.composing) return;
    consumedText.current = insertText.seq;
    const value = insertText.text.slice(0, 24000);
    if (!value.trim()) return;
    const before = draft.text.slice(0, caret.start); const after = draft.text.slice(caret.end);
    const insertion = `${before && !before.endsWith('\n') ? '\n' : ''}${value}${after && !after.startsWith('\n') ? '\n' : ''}`;
    const next = before + insertion + after; const position = before.length + insertion.length;
    dispatch({ type: 'composerEdit', text: next, caret: position, selectionEnd: position, previous: caret });
    setCaret({ start: position, end: position });
    window.requestAnimationFrame(() => { inputRef.current?.focus(); inputRef.current?.setSelectionRange(position, position); });
  }, [insertText, requestPending, draft.composing]);
  // Bind speech to the draft and caret at the button press, not the first render of an engine frame:
  // a fast failure/final result can arrive in the same React batch as the starting state.
  const dictationScope = `${workspaceKey ?? ''}\n${sessionId ?? ''}`;
  const dictationCapture = useRef<{ anchor: DictationAnchor; text: string; scope: string; recorded: boolean } | null>(null);
  const dictationCaret = useRef<{ text: string; position: number; scope: string } | null>(null);
  const [dictationRequested, setDictationRequested] = useState(false);
  const dictating = dictationRequested || (connected && !!dictation && dictation.state !== 'idle');
  const endDictation = (): void => { dictationCapture.current = null; setDictationRequested(false); };
  const beginDictation = (captureId: string): void => {
    const input = inputRef.current;
    const selection = input ? { start: input.selectionStart, end: input.selectionEnd } : caret;
    dictationCapture.current = { anchor: startDictationAnchor(captureId, draft.text, selection), text: draft.text, scope: dictationScope, recorded: false };
    setDictationRequested(true);
  };
  const refuseDictation = (captureId: string): void => {
    if (dictationCapture.current?.anchor.captureId === captureId) endDictation();
  };
  useLayoutEffect(() => {
    const pending = dictationCaret.current;
    if (!pending) return;
    if (pending.scope !== dictationScope) { dictationCaret.current = null; return; }
    if (pending.text !== draft.text) return;
    dictationCaret.current = null;
    // React has committed the new textarea value; requestAnimationFrame can run before that commit.
    inputRef.current?.setSelectionRange(pending.position, pending.position);
    setCaret({ start: pending.position, end: pending.position });
  }, [draft.text, dictationScope]);
  useEffect(() => {
    const capture = dictationCapture.current;
    if (!capture) return;
    if (!connected || capture.scope !== dictationScope) { endDictation(); return; }
    // A prefill, recovered message or another control replaced this draft. Never splice late speech into it.
    if (draft.text !== capture.text) {
      endDictation();
      if (dictation?.state !== 'idle') send('dictation/set', { requestId: newId(), on: false });
      return;
    }
    if (dictation?.captureId !== capture.anchor.captureId) return;
    const idle = dictation.state === 'idle';
    capture.recorded ||= dictation.state === 'recording' || dictation.state === 'transcribing';
    const anchor = capture.anchor;
    const edit = applyDictation(draft.text, anchor, dictation.text);
    if (!edit) return; // The full draft check above owns invalidation.
    capture.anchor = edit.anchor; capture.text = edit.text;
    if (edit.text !== draft.text) {
      dictationCaret.current = { text: edit.text, position: edit.caret, scope: dictationScope };
      dispatch({ type: 'composerEdit', text: edit.text, caret: edit.caret, selectionEnd: edit.caret, previous: { start: anchor.start, end: anchor.start + anchor.written.length } });
    }
    if (!idle) return;
    endDictation();
    if (dictation.error) reportStatus(plainControls(dictation.error), 'error');
    else if (capture.recorded && !edit.anchor.spoken) reportStatus(t('dictation.noSpeech'), 'warning');
  }, [dictation, draft.text, dictationScope, connected]);
  const consumedBasket = useRef(0);
  useEffect(() => {
    if (!basketRequest || consumedBasket.current === basketRequest || settingsLocked) return;
    consumedBasket.current = basketRequest; setBasketOpen(true);
  }, [basketRequest, settingsLocked]);
  const text = draft.text.trim();
  // An inline file's full path is already in the prompt, at its caret position. Only explicit basket files need the host's path list.
  const basketFiles = useMemo(() => draft.attachments.filter(file => !file.inlineOnly), [draft.attachments]);
  const sendPaths = useMemo(() => basketFiles.map(file => file.fullPath), [basketFiles]);
  const scoped = !!draft.requestFiles?.length;
  const editorSnapshot = !scoped && includeEditorContext ? draft.editorSnapshot : undefined;
  const scopeError = useMemo(() => (workTargets !== true && (draft.readOnly || editorSnapshot)) || (draft.readOnly && selectedTarget?.kind === 'instance')
    ? 'composer.unsupportedScope' : requestScopeError(draft.requestFiles, workTargets), [draft.requestFiles, draft.readOnly, editorSnapshot, selectedTarget?.kind, workTargets]);
  const requestFiles = useMemo(() => scopeError ? undefined : draft.requestFiles?.map(requestFilePayload), [draft.requestFiles, scopeError]);
  const contextTitle = t(editorSnapshot ? 'composer.capturedContext' : 'composer.includeContext');
  const checkSize = (raw: string, message: string) => promptRejection(raw, {
    type: 'chat/send', payload: { clientMessageId: 'draft', text: message, includeEditorContext: !scoped && includeEditorContext, editorSnapshot,
      ...targetPayload(selectedTarget), attachments: sendPaths.map(path => ({ path })), ...(scoped ? { requestFiles } : {}), ...(draft.readOnly ? { readOnly: true } : {}) },
  }, sendPaths);
  const rejection = useMemo(() => checkSize(draft.text, text), [text, draft.text, sendPaths, includeEditorContext, editorSnapshot, selectedTarget, requestFiles, draft.readOnly]);
  // Waiting for delivery of an earlier chat message blocks another send, not reading usage/help or opening a page or picker.
  const localWhileSending = queueBlocked && /^\/(?:usage|help|accounts|login|work|agents|sessions|model|thinking|effort|permissions)(?=\s|$)/u.test(text);
  const canSend = connected && !scopeError && !targetLost && !modes?.pending && !questions.pending && (!queueBlocked || localWhileSending) && !requestPending && !newSessionPending && !draft.composing && !draft.pendingReferences?.length && !draft.references?.some(span => 'pasteId' in span) && !dictating && (text.length > 0 || !scoped && draft.attachments.length > 0);
  const failureMessage = scopeError ? t(scopeError) : failure ? failureText(t, failure) : rejection ? failureText(t, rejection) : null;
  // The composer's notices go to the VS status bar (with errors in the POMP log), not as text between its controls.
  useStatusReport(failureMessage);
  useStatusReport(draft.fileError, 'warning');
  useStatusReport(targetLost, 'warning');
  useStatusReport(permissionError);
  useStatusReport(questions.error);
  const mention = connected && !draft.composing ? draft.mention : null;
  const { prediction, discard: discardPrediction } = useComposerPrediction({
    inputRef, enabled: composerPredictions, sessionId, text: draft.text, caret, focused: inputFocused,
    suppressed: !connected || requestPending || newSessionPending || queueBlocked || draft.composing || dictating || slash !== null || mention !== null,
  });
  const { completion: word, dismiss: dismissWord, accepted: acceptedWord } = useWordCompletion({
    enabled: wordCompletion, workspaceKey: workspaceKey ?? '', sessionId, items: transcript, text: draft.text, caret, focused: inputFocused,
    suppressed: requestPending || draft.composing || dictating || slash !== null || mention !== null,
  });

  // Clipboard and reference-only editor commands share the DOM selection after composition.
  // References accompanying a question are already part of its appended text.
  const insertedCaret = useRef<{ tab: string; range: SelectionRange; direction?: 'forward' | 'backward' | 'none'; references: ReferenceDraft['references'] } | null>(null);
  useLayoutEffect(() => {
    const pending = insertedCaret.current;
    if (!pending || pending.references !== shownDraft.references || pending.tab !== shownTab) return;
    insertedCaret.current = null;
    if (ime.current) return; // A later native selection supersedes this insertion's saved caret.
    const el = inputRef.current;
    // A one-for-one paste reply usually changes only the chip label. Reinstalling the same
    // range interrupts a mouse drag and can flip the anchor for the next Shift+Arrow.
    if (el && (el.selectionStart !== pending.range.start || el.selectionEnd !== pending.range.end ||
        (pending.range.start !== pending.range.end && pending.direction && pending.direction !== el.selectionDirection))) {
      el.setSelectionRange(pending.range.start, pending.range.end, pending.direction);
    }
    setCaret(pending.range);
  }, [shownTab, shownDraft.references, inputRef]);
  useLayoutEffect(() => {
    const el = inputRef.current;
    const pending = shownDraft.pendingReferences;
    const ready = shownDraft.references?.find(span => 'pasteId' in span && span.files !== undefined);
    if (!pending?.length && !ready) return;
    if (!el || shownTab === undefined || ime.current || shownDraft.composing || (!switchingDraft && dictating)) return;
    if (ready && 'pasteId' in ready && ready.files) {
      // Replacing the temporary chip must not steal the caret from text entered while VS read the clipboard.
      const edit = resolveFilePaste(shownDraft, { ...ready, files: ready.files });
      const offset = (raw: number) => raw - (shownDraft.text.slice(0, raw).match(/\r\n/gu)?.length ?? 0);
      const start = offset(ready.start), end = offset(ready.end);
      const delta = edit.text.replace(/\r\n?/gu, '\n').length - shownDraft.text.replace(/\r\n?/gu, '\n').length;
      const move = (at: number) => at <= start ? at : Math.max(at, end) + delta;
      insertedCaret.current = { tab: shownTab, references: edit.references, range: { start: move(el.selectionStart), end: move(el.selectionEnd) }, direction: el.selectionDirection };
      dispatch({ type: 'applyDraftReferences', sessionId: shownTab, previous: shownDraft, draft: edit, keepPending: true });
      return;
    }
    if (!pending?.length) return;
    const range = { start: el.selectionStart, end: el.selectionEnd };
    // DOM offsets count CRLF in a restored/host draft as one character. Keep the surrounding source text exact.
    if (el.value !== shownDraft.text) {
      if (el.value !== shownDraft.text.replace(/\r\n?/gu, '\n')) return;
      for (const crlf of shownDraft.text.matchAll(/\r\n/gu)) {
        if (crlf.index < range.start) range.start++;
        if (crlf.index < range.end) range.end++; else break;
      }
    }
    const edit = insertReferences(shownDraft, range, pending);
    const position = el.selectionStart + (range.end - range.start) + edit.text.length - shownDraft.text.length;
    insertedCaret.current = { tab: shownTab, references: edit.references, range: { start: position, end: position } };
    dispatch({ type: 'applyDraftReferences', sessionId: shownTab, previous: shownDraft, draft: edit });
    setFailure(null); setHelpOpen(false);
  }, [shownDraft, shownTab, dictating, switchingDraft, dispatch, inputRef]);
  /** Gives a reserved place back when no host answer will come for it. */
  const releaseFiles = (owner: string, requestId: string, error?: string): void => dispatch({ type: 'host', batch: [{ at: Date.now(),
    msg: { type: 'ui/pasteFilesResult', payload: { sessionId: owner, requestId, files: [], error } } }] });
  // The rich input handles its own atoms. A draft of only code snapshots still uses a textarea.
  const copyCodeSelection = (event: ClipboardEvent<ComposerInputElement>): void => {
    const el = event.currentTarget;
    if (!(el instanceof HTMLTextAreaElement) || !shownDraft.references?.length || composing) return;
    const { value, selectionStart: start, selectionEnd: end } = el;
    if (start === end) return;
    const plain = value.slice(start, end);
    const source = value === shownDraft.text ? shownDraft : editTextareaDraft(shownDraft, value, end);
    if (!rememberCopiedDraft(event.clipboardData, plain, source, start, end)) return;
    event.preventDefault();
    event.clipboardData.setData('text/plain', plain);
    if (event.type === 'cut' && !el.readOnly) el.ownerDocument.execCommand('delete');
  };
  const onPaste = (event: ClipboardEvent<ComposerInputElement>): void => {
    if (event.currentTarget.readOnly || shownTab === undefined) return;
    const data = event.clipboardData;
    const reference = parseClipboardReference(data) ?? (data.types.includes('text/html') && /<span\b[^<>]*?\sdata-pomp-paths="1"/i.test(data.getData('text/html'))
      ? pathReferences(data.getData('text/plain').split(/\r\n?|\n/u)) : undefined);
    const message = reference ? undefined : copiedMessage(data);
    const insert = reference ?? (message && 'fragment' in message ? message : undefined);
    if (insert) {
      event.preventDefault(); discardPrediction();
      dispatch({ type: 'queueDraftReference', sessionId: shownTab, reference: insert });
    } else if (message && 'attachments' in message && !switchingDraft) {
      // Validate the entire copy before inserting even its text. A different version of the same range cannot be merged.
      event.preventDefault(); discardPrediction();
      const invalid = message.readOnly && workTargets !== true ? 'composer.unsupportedScope' : requestScopeError(message.requestFiles, workTargets);
      if (invalid || !message.attachments.every(validInlineFile) || conflictingRanges(draft.requestFiles, message.requestFiles)) {
        reportStatus(t(invalid ?? 'composer.invalidPrefill')); return;
      }
      if (draft.editorSnapshot && message.requestFiles.length) { reportStatus(t('composer.snapshotCommand')); return; }
      if (message.text) dispatch({ type: 'queueDraftReference', sessionId: shownTab, reference: { fragment: restoreReferenceDraft(message.text) } });
      if (message.attachments.length) dispatch({ type: 'attachmentsAdd', files: [...message.attachments] });
      if (message.requestFiles.length || message.readOnly) dispatch({ type: 'requestFilesSet',
        files: restoreRequestFiles(draft, message.requestFiles).requestFiles ?? [], readOnly: draft.readOnly || message.readOnly });
    } else if (!switchingDraft && !data.types.includes('text/plain') && (data.files.length > 0 || data.types.includes('Files'))) {
      event.preventDefault();
      if (!shownTab || !connected) return;
      discardPrediction();
      const requestId = newId();
      // Read the clipboard now, but reserve its DOM position only when the IME releases the selection.
      dispatch({ type: 'queueDraftReference', sessionId: shownTab, reference: { pasteId: requestId } });
      if (!send('ui/pasteFiles', { sessionId: shownTab, requestId })) releaseFiles(shownTab, requestId, t('error.hostUnavailable'));
    }
  };
  // Files dropped on the input become chips where they were dropped, like a paste, and are in the basket through them. Anywhere else on
  // the page they only go into the basket (useFileDrops), which also takes this drop when the input cannot.
  const onDrop = (event: DragEvent<ComposerInputElement>): void => {
    const el = event.currentTarget;
    if (!isFileDrag(event.dataTransfer.types) || el.readOnly || switchingDraft || !shownTab || !connected) return;
    event.preventDefault(); event.stopPropagation();
    discardPrediction();
    if (!ime.current) {
      if (el instanceof AttachmentInputElement) el.placeCaretAt(event);
      else {
        const at = document.caretPositionFromPoint?.(event.clientX, event.clientY);
        if (at?.offsetNode === el) el.setSelectionRange(at.offset, at.offset);
      }
      // Where the browser cannot tell the place, the files follow a selection instead of replacing it.
      if (el.selectionStart !== el.selectionEnd) el.setSelectionRange(el.selectionEnd, el.selectionEnd);
      el.focus({ preventScroll: true });
    }
    const requestId = newId();
    dispatch({ type: 'queueDraftReference', sessionId: shownTab, reference: { pasteId: requestId } });
    if (!sendDroppedFiles(event.dataTransfer, () => t('composer.dropUnsupported'), { sessionId: shownTab, requestId })) releaseFiles(shownTab, requestId);
  };
  const mentionTargets = useMemo(() => mentions(mention?.query), [mentions, mention?.query]);
  const mentionCount = mentionTargets.length + (mention?.files.length ?? 0);
  const mentionIndex = mentionCount ? Math.min(mention?.selected ?? 0, mentionCount - 1) : 0;

  // Only the query/range changes start a timer. Receiving results or moving the highlighted row does not re-query.
  const mentionStart = mention?.start;
  const mentionQuery = mention?.query;
  useEffect(() => {
    if (!connected || draft.composing || mentionStart === undefined || mentionQuery === undefined) return;
    const timer = window.setTimeout(() => {
      const requestId = newId();
      dispatch({ type: 'mentionRequested', requestId, start: mentionStart, query: mentionQuery });
      if (!send('workspace/findFiles', { requestId, query: mentionQuery, limit: MENTION_LIMIT })) {
        dispatch({ type: 'workspaceFailed', requestId, message: t('composer.filesFailed') });
      }
    }, MENTION_DEBOUNCE_MS);
    return () => window.clearTimeout(timer);
  }, [connected, draft.composing, mentionStart, mentionQuery, dispatch, t]);

  useEffect(() => {
    const active = document.getElementById(`${popupId}-${mentionIndex}`);
    active?.scrollIntoView({ block: 'nearest' });
  }, [popupId, mentionIndex, mentionCount]);

  // Page-local chords (not VS bindings): the destination picker (default Ctrl+Alt+T) and the permission-mode picker (default Alt+Q) toggle
  // their popups; the previous / next target chords (default Alt+, / Alt+.) step through the picker's agents and teams, past either end back to
  // the chat's partner; the basket chord (default Alt+;) opens the context basket on its first file or closes it, and the editor-context chord
  // (default Alt+') switches "include editor context". Inert while composing text, while a mention/slash popup owns the keyboard, while a
  // modal owns it, or while the control cannot open.
  useEffect(() => {
    const targetChord = hasTargets ? shortcuts.sendTargetPicker : '';
    const stepChords = choices.length > 0 ? [shortcuts.previousTarget, shortcuts.nextTarget] : ['', ''];
    const permissionChord = shortcuts.permissionMode;
    const basketChord = shortcuts.contextBasket, contextChord = shortcuts.editorContext;
    if (!targetChord && !permissionChord && !stepChords[0] && !stepChords[1] && !basketChord && !contextChord) return;
    const onKeyDown = (event: globalThis.KeyboardEvent): void => {
      const forTarget = !!targetChord && matchesShortcut(event, targetChord);
      const step = forTarget ? 0 : stepChords[0] && matchesShortcut(event, stepChords[0]) ? -1 : stepChords[1] && matchesShortcut(event, stepChords[1]) ? 1 : 0;
      const forPermission = !forTarget && !step && !!permissionChord && matchesShortcut(event, permissionChord);
      const forBasket = !forTarget && !step && !forPermission && !!basketChord && matchesShortcut(event, basketChord);
      const forContext = !forTarget && !step && !forPermission && !forBasket && !!contextChord && matchesShortcut(event, contextChord);
      if (!forTarget && !forPermission && !step && !forBasket && !forContext) return;
      if (settingsLocked || draft.composing) return;
      if (document.querySelector('.overlay .dialog, [role="dialog"][aria-modal="true"]')) return;
      if (mention || (slash && slash.length > 0)) return;
      event.preventDefault();
      if (forBasket) {
        if (basketOpen) { setBasketOpen(false); inputRef.current?.focus({ preventScroll: true }); }
        else { setTargetOpen(false); closePermissionPopups(); basketByKey.current = true; focusBasketOnOpen.current = true; setBasketOpen(true); }
      } else if (forContext) {
        onIncludeEditorContextChange(scoped || !includeEditorContext);
      } else if (step) {
        chooseTarget(stepTarget(step));
      } else if (forTarget) {
        setTargetOpen(previous => {
          if (previous) focusControlOrInput(targetButton.current, inputRef.current);
          return !previous;
        });
      } else if (!permissionDisabled) {
        if (permissionOpen || permissionConfirm) closePermission();
        else { setTargetOpen(false); setPermissionOpen(true); }
      }
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [hasTargets, shortcuts.sendTargetPicker, shortcuts.previousTarget, shortcuts.nextTarget, shortcuts.permissionMode, shortcuts.contextBasket, shortcuts.editorContext, settingsLocked, draft.composing, mention, slash, permissionDisabled, permissionOpen, permissionConfirm, choices, stepTarget, chooseTarget, basketOpen, includeEditorContext, onIncludeEditorContextChange, scoped]);

  const [stopping, setStopping] = useState(false);
  useEffect(() => {
    if (!busy || !stopping) return;
    const id = window.setTimeout(() => setStopping(false), STOP_FEEDBACK_MS);
    return () => window.clearTimeout(id);
  }, [busy, stopping]);
  useEffect(() => { if (!busy) setStopping(false); }, [busy]);

  // Height follows content, unless the user dragged the composer's top edge: then it is that height and the content scrolls inside.
  // The fit below writes style.height directly and never touches state, so it cannot feed back into the observer. A ResizeObserver
  // watches width/visibility only — container-only width changes and hidden→shown transitions refit even when every prop is unchanged.
  const manualHeight = useComposerHeight();
  const manualRef = useRef(manualHeight);
  const fitInput = useCallback(() => {
    const el = inputRef.current;
    if (!el) return;
    const manual = manualRef.current;
    if (manual !== null) {
      el.style.maxHeight = 'none';
      el.style.height = `${Math.min(manual, composerMaxHeight())}px`;
      return;
    }
    el.style.maxHeight = '';
    if (!(el instanceof HTMLTextAreaElement)) { el.style.height = ''; return; } // The rich editor sizes to its inline contents in CSS.
    el.style.height = 'auto';
    // An empty field stays one line: a narrow field would otherwise grow to fit the wrapped placeholder.
    if (!el.value) return;
    const border = el.offsetHeight - el.clientHeight;
    el.style.height = `${Math.min(el.scrollHeight + border, MAX_HEIGHT_PX)}px`;
  }, [inputRef]);

  useLayoutEffect(() => {
    manualRef.current = manualHeight;
    fitInput();
  }, [manualHeight, fitInput, rich, shownTab]);

  // A dragged height is kept, but a smaller window shows less of it so the transcript keeps room.
  useEffect(() => {
    if (manualHeight === null) return;
    window.addEventListener('resize', fitInput);
    return () => window.removeEventListener('resize', fitInput);
  }, [manualHeight, fitInput]);

  const [resizing, setResizing] = useState(false);
  const startResize = (event: ReactPointerEvent<HTMLDivElement>): void => {
    const el = inputRef.current;
    if (event.button !== 0 || !el) return;
    event.preventDefault();
    const handle = event.currentTarget;
    handle.setPointerCapture(event.pointerId);
    const startY = event.clientY, start = el.getBoundingClientRect().height;
    let latest = start, moved = false;
    const move = (next: PointerEvent): void => {
      if (!moved && Math.abs(next.clientY - startY) < 2) return;
      moved = true;
      latest = clampComposerHeight(start + startY - next.clientY);
      el.style.maxHeight = 'none';
      el.style.height = `${latest}px`;
    };
    const end = (last: PointerEvent): void => {
      handle.removeEventListener('pointermove', move);
      handle.removeEventListener('pointerup', end);
      handle.removeEventListener('pointercancel', end);
      if (handle.hasPointerCapture(last.pointerId)) handle.releasePointerCapture(last.pointerId);
      setResizing(false);
      // A click without a drag (the first half of a double-click) keeps the current mode.
      if (moved && last.type === 'pointerup') setComposerHeight(latest);
      else fitInput();
    };
    handle.addEventListener('pointermove', move);
    handle.addEventListener('pointerup', end);
    handle.addEventListener('pointercancel', end);
    setResizing(true);
  };
  const resizeByKey = (event: KeyboardEvent<HTMLDivElement>): void => {
    const el = inputRef.current;
    if (!el) return;
    const current = manualHeight ?? el.getBoundingClientRect().height;
    const step = event.shiftKey ? 64 : 16;
    const next = event.key === 'ArrowUp' ? current + step : event.key === 'ArrowDown' ? current - step
      : event.key === 'Home' ? COMPOSER_MIN_HEIGHT_PX : event.key === 'End' ? composerMaxHeight() : null;
    if (next === null) return;
    event.preventDefault(); event.stopPropagation();
    setComposerHeight(next);
  };

  useLayoutEffect(() => {
    fitInput();
  }, [shownDraft.text, fitInput]);

  useEffect(() => {
    const el = inputRef.current;
    if (!(el instanceof HTMLTextAreaElement) || typeof ResizeObserver === 'undefined') return;
    const seen = { width: 0, raf: 0 };
    const schedule = (width: number): void => {
      // Schedule one rAF per width change, and only for a laid-out (nonzero-width) box: while hidden
      // there is nothing to fit, and the nonzero transition after showing schedules the real refit.
      if (width === seen.width) return;
      seen.width = width;
      if (width === 0 || seen.raf !== 0) return;
      seen.raf = window.requestAnimationFrame(() => { seen.raf = 0; if (seen.width > 0) fitInput(); });
    };
    const observer = new ResizeObserver((entries) => {
      const width = entries[entries.length - 1]?.contentRect.width ?? 0;
      schedule(Math.round(width));
    });
    observer.observe(el);
    return () => { observer.disconnect(); if (seen.raf !== 0) { window.cancelAnimationFrame(seen.raf); seen.raf = 0; } };
  }, [fitInput, rich, shownTab]);
  useEffect(() => { fitInput(); }, [fitInput, connected, requestPending]);

  // The basket opens above the whole composer: its height is the room above it (a tall input or many attachments leave less), up to the
  // nearest ancestor that clips (the tab page under the tab bar).
  useLayoutEffect(() => {
    const pop = basketPop.current;
    if (!basketOpen || !pop) return;
    const apply = (): void => {
      let top = 0;
      for (let element = pop.parentElement; element; element = element.parentElement) {
        if (getComputedStyle(element).overflowY !== 'visible') { top = Math.max(0, element.getBoundingClientRect().top); break; }
      }
      const room = pop.getBoundingClientRect().bottom - top - 6;
      pop.style.setProperty('--basket-max', `${Math.floor(Math.max(96, Math.min(room, 430)))}px`);
    };
    apply();
    window.addEventListener('resize', apply);
    return () => window.removeEventListener('resize', apply);
  }, [basketOpen, draft.text, draft.attachments.length, draft.requestFiles]);

  // A confirmed question sends separately from the draft. A refused send is staged with its
  // original scope, never retried in another conversation.
  const consumedPrefill = useRef<EditorPrefill | undefined>(undefined);
  const attemptedPrefill = useRef<EditorPrefill | undefined>(undefined);
  useEffect(() => {
    if (!prefill || consumedPrefill.current === prefill || !active || newSessionPending || !sessionId
      || prefill.sessionId !== sessionId || composerTab !== sessionId) return;
    const composing = !!ime.current || draft.composing;
    const target = relayTarget(prefill.target, partner);
    let sent = false;
    if (prefill.text && prefill.send && attemptedPrefill.current !== prefill) {
      attemptedPrefill.current = prefill;
      if (connected) {
        // An editor command owns only what it captured, never the draft's basket, mentions, recipient or scope.
        sent = onSend(prefill.text, prefill.files ?? [], false, target ?? null, true, !!prefill.includeEditorContext, prefill.requestFiles, sessionId, undefined, prefill.editorSnapshot, prefill.readOnly).ok;
      }
    }
    // An independent send needs no input edit. Stage a refused request only after the IME commits,
    // even if the chat becomes available in the meantime: the host must not get a second attempt.
    if (composing && !sent) return;
    consumedPrefill.current = prefill;
    if (!composing && !requestPending) inputRef.current?.focus({ preventScroll: true });
    if (prefill.text && !prefill.send && !prefill.pickTarget) appendTab.current = prefill.sessionId;
    dispatch({ type: 'consumeEditorPrefill', payload: prefill, sent, target });
    if (prefill.pickTarget) { setBasketOpen(false); setTargetOpen(prefill); }
    else setTargetOpen(previous => typeof previous === 'object' ? false : previous);
  }, [prefill, active, newSessionPending, sessionId, composerTab, connected, requestPending, draft, partner?.kind, partner?.id, onSend, dispatch, inputRef]);

  /** A slash command's refusal: a warning in the chat (with the command's syntax when an argument is missing); the typed command stays in the input. */
  const refuseCommand = (reason: string, usage?: MessageKey): void => {
    dispatch({ type: 'localNotice', level: 'warning', message: usage ? t('slash.syntax', { reason, usage: t(usage) }) : reason });
    inputRef.current?.focus();
  };
  /** A slash command that was not sent: said in the chat, unless the page already did (`notified`). */
  const commandFailed = (failure: SendFailure): void => {
    if (failure.reason !== 'notified') dispatch({ type: 'localNotice', level: 'warning', message: failureText(t, failure) ?? t('slash.busy') });
  };
  const computerNotice = useCallback((message: string) => dispatch({ type: 'localNotice', level: 'warning', message }), [dispatch]);
  const computerCommand = useRef<(() => boolean) | null>(null);

  /** `steer`: a plain message goes to the working agent now, exactly as `/steer` sends it. Commands run as they always do. */
  const submit = (steer = false): void => {
    if (!canSend || ime.current) return;
    if (editorSnapshot && text.startsWith('/')) { refuseCommand(t('composer.snapshotCommand')); return; }
    const wire = draft.references?.length ? expandReferenceDraft(draft) : text;
    const commandText = wire.trim();
    const command = /^\/([^\s]+)(?:\s+([\s\S]*))?$/u.exec(commandText);
    const refused = draft.references?.length ? checkSize(wire, wire) : rejection;
    if (refused) { if (command) commandFailed(refused); else setFailure(refused); inputRef.current?.focus(); return; }
    // Alternate spellings are page commands too, not slash text for the engine's queue.
    const typed = command ? (Object.hasOwn(COMMAND_ALIASES, command[1]!) ? COMMAND_ALIASES[command[1]!] : command[1]!) : undefined;
    // These wrappers send their body as an ordinary request. No engine command or live steer can inherit read-only mode.
    if (draft.readOnly && commandText.startsWith('/') && typed !== 'agent' && typed !== 'team' && typed !== 'steer') {
      refuseCommand(t('composer.filesCommand')); return;
    }
    if (scoped && (typed === 'btw' || typed === 'goal')) {
      refuseCommand(t('composer.filesCommand')); return;
    }
    // A native tab can still run engine commands. Never apply a disabled chat setting to its background engine.
    if (acp && typed && (!standalone || !isBuiltinCommand(typed) || !ACP_LOCAL[typed]) && acpRefusesCommand(typed, commands, standalone)) {
      refuseCommand(t('setup.acp.unsupported', { control: `/${typed}` })); return;
    }
    if (command && typed && isBuiltinCommand(typed) && (!standalone || ACP_LOCAL[typed])) {
      const name = typed;
      // These show their text (a title, a card, a question) instead of sending it: a mention stays as it was typed.
      const shown = (name === 'goal' || name === 'rename' || name === 'btw') && draft.references?.length
        ? /^\S+\s+([\s\S]*)$/u.exec(expandReferenceDraft(draft, true).trim())?.[1] : command[2];
      const args = shown?.trim() ?? '';
      if (args && !WITH_ARGS[name]) {
        refuseCommand(t('slash.noArguments', { command: `/${command[1]}` })); return;
      }
      if (name === 'persistent' || name === 'ultra') {
        if (!modes) { refuseCommand(t('error.hostUnavailable')); return; }
        setFailure(null);
        modes.command(name, args, (task, restoreMode) => {
          if (task) {
            const result = onSend(task, basketFiles, true, null, false, includeEditorContext, draft.requestFiles, undefined, restoreMode);
            if (!result.ok) { commandFailed(result); return false; }
          } else dispatch({ type: 'composerEdit', text: '', caret: 0, selectionEnd: 0 });
          recalled.current = null; resetEditor.current = true;
          inputRef.current?.focus();
          return true;
        });
        return;
      }
      let result: SendResult;
      if (name === 'model' || name === 'thinking') { setPickerRequest(previous => ({ kind: name, revision: (previous?.revision ?? 0) + 1 })); result = { ok: true }; }
      else if (name === 'permissions') {
        if (permissionDisabled) { refuseCommand(t(connected ? 'slash.permissionsBlocked' : 'error.hostUnavailable')); return; }
        else { setTargetOpen(false); setBasketOpen(false); setPermissionConfirm(false); setPermissionOpen(true); result = { ok: true }; }
      }
      else if (name === 'help') { setHelpOpen(true); result = { ok: true }; }
      else if (name === 'computer') result = computerCommand.current?.() ? { ok: true } : { ok: false, reason: 'notified' };
      else if (name === 'steer') {
        if (!args && (draft.readOnly || scoped || basketFiles.length === 0)) { refuseCommand(t('steer.empty'), 'slash.args.steer'); return; }
        result = onSteer(args, basketFiles, draft.requestFiles);
      }
      else if (name === 'agent' || name === 'team') {
        const args = /^(\S+)(?:\s+([\s\S]*))?$/u.exec(command[2]?.trim() ?? '');
        const target = args ? resolveRecipient(name, args[1]!) : undefined;
        if (!target) {
          refuseCommand(args ? t('composer.targetUnknown', { name: args[1]! }) : t('composer.targetRequired'), name === 'team' ? 'slash.args.team' : 'slash.args.agent');
          return;
        }
        // A name alone switches the conversation partner (a tab); with a message it is a one-message target.
        const message = args?.[2]?.trim();
        if (draft.readOnly && !message) { refuseCommand(t('composer.filesCommand')); return; }
        if (!sessionId) result = { ok: false, reason: 'busy' };
        else if (!message) result = onOpenPartner(target, false);
        else {
          // An explicit address applies only to this send. A refusal must not change the next message's recipient.
          result = onSend(message, basketFiles, true, relayTarget(target, partner) ?? null, false, undefined, draft.requestFiles);
        }
      }
      else result = onCommand(name, args);
      setFailure(null);
      if (!result.ok) commandFailed(result);
      if (result.ok) { recalled.current = null; resetEditor.current = true; }
      if (result.ok) dispatch({ type: 'composerEdit', text: '', caret: 0, selectionEnd: 0 });
    } else {
      // A slash command takes the basket's checked files when it hands its text to the model; any other command leaves the basket for the next message.
      if (command && !standalone) {
        if (scoped) { refuseCommand(t('composer.filesCommand')); return; }
        const managed = managedSlashNotice(commandText);
        if (managed) { refuseCommand(t(managed)); return; }
        const resolved = resolveEngineCommand(command[1]!, commands, skillsOff);
        if (resolved === undefined) { refuseCommand(t('slash.unavailable', { command: `/${command[1]}` })); return; }
        if (resolved === 'pomp-plan' && !command[2]?.trim()) { refuseCommand(t('plan.empty'), 'slash.args.plan'); return; }
      }
      const keepBasket = !standalone && command !== null && !slashTakesReferences(commandText, commands);
      const result = steer && !command ? onSteer(wire, basketFiles, draft.requestFiles)
        : onSend(wire, keepBasket ? [] : basketFiles, !keepBasket, undefined, false, undefined, draft.requestFiles, undefined, undefined, editorSnapshot);
      if (!result.ok && command) { setFailure(null); commandFailed(result); }
      else setFailure(result.ok ? null : result);
      if (result.ok) { recalled.current = null; resetEditor.current = true; }
      if (result.ok && keepBasket) dispatch({ type: 'composerEdit', text: '', caret: 0, selectionEnd: 0 });
    }
    if (!(command && typed === 'permissions')) inputRef.current?.focus();
  };

  const choose = (item: WorkspaceFile | SendTarget): void => {
    if (ime.current || !connected || !draft.mention) return;
    const caret = draft.mention.start + 1 + (draft.text.startsWith(' ', draft.mention.end) ? 0 : 1);
    if ('path' in item) dispatch({ type: 'mentionSelect', file: item });
    else if (item.kind === 'agent' || item.kind === 'team') dispatch({ type: 'mentionSelect', partner: { kind: item.kind, id: item.id } });
    else return;
    setFailure(null);
    window.requestAnimationFrame(() => {
      const el = inputRef.current;
      el?.focus();
      el?.setSelectionRange(caret, caret);
      // Focus/selection events can observe the pre-insertion caret and reopen the old
      // @query. Synchronize the reducer after the final caret is placed, even when
      // WebView2 emits no selectionchange for setSelectionRange.
      dispatch({ type: 'composerCaret', caret, selectionEnd: caret });
    });
  };

  const chooseSlash = (item: SlashMatch): void => {
    if (ime.current || draft.composing) return;
    // Typed "/…" completion replaces the token up to the caret and the rest of that token. The toolbar list never wipes the draft: a leading
    // command token (not a path like /usr/bin) is replaced by the choice, any other text keeps going after the inserted command.
    const lead = helpOpen ? /^\/(?:skill:\S+|[^\s/]*)(?=\s|$)/u.exec(draft.text)?.[0] : undefined;
    const rest = !helpOpen ? draft.text.slice(caret.start).replace(/^\S*[ \t]?/u, '') : lead === undefined ? draft.text : draft.text.slice(lead.length).replace(/^[ \t]/u, '');
    const value = item.value + rest;
    dispatch({ type: 'composerEdit', text: value, caret: item.value.length, selectionEnd: item.value.length });
    setHelpOpen(false); setSlashDismissed(value); setCaret({ start: item.value.length, end: item.value.length });
    window.requestAnimationFrame(() => { inputRef.current?.focus(); inputRef.current?.setSelectionRange(item.value.length, item.value.length); });
  };

  // The prompts sent before, newest last: ↑ in an empty input brings back the newest, ↑/↓ on a prompt brought back unchanged step
  // through them, and ↓ past the newest empties the input again. A prompt being written is never replaced.
  type RecallContext = Pick<ComposerState, 'attachments' | 'requestFiles' | 'readOnly'>;
  const recalled = useRef<{ index: number; draft: ReferenceDraft; tab: string; context: RecallContext; staged: RecallContext } | null>(null);
  const recall = (by: -1 | 1): boolean => {
    const entries = promptHistory(workspaceKey ?? '');
    const last = recalled.current;
    const browsing = last?.tab === composerTab && last.draft.text === draft.text && last.draft.references === draft.references &&
      last.context.requestFiles === draft.requestFiles && last.context.attachments === draft.attachments && last.context.readOnly === draft.readOnly ? last : null;
    // A scope picked before browsing wins. Merge only into the original basket, not the previous history entry.
    const staged = browsing?.staged ?? { requestFiles: draft.requestFiles, attachments: draft.attachments, readOnly: draft.readOnly };
    const put = (entry: PromptEntry, index: number | null): void => {
      const saved = typeof entry === 'string' ? undefined : entry;
      if (draft.editorSnapshot && saved?.requestFiles?.length) { reportStatus(t('composer.snapshotCommand')); return; }
      const restored = restoreReferenceDraft(typeof entry === 'string' ? entry : entry.text);
      const requestFiles = staged.requestFiles ?? saved?.requestFiles?.map(requestFileFromPayload);
      const readOnly = staged.readOnly || saved?.readOnly;
      const merged = !saved?.attachments?.length ? staged.attachments : !staged.attachments.length ? saved.attachments
        : addAttachments({ ...draft, attachments: staged.attachments }, saved.attachments).attachments;
      // The rows of the prompt's own chips, as the reducer will have them (older history has none): stepping on compares this list.
      const attachments = applyReferenceEdit({ ...draft, references: undefined, attachments: merged }, restored).attachments;
      const value = restored.text;
      recalled.current = index === null ? null : { index, draft: restored, tab: composerTab, context: { requestFiles, attachments, readOnly }, staged };
      if (requestFiles !== draft.requestFiles || readOnly !== draft.readOnly) dispatch({ type: 'requestFilesSet', files: requestFiles ?? [], readOnly: !!readOnly });
      if (attachments !== draft.attachments) dispatch({ type: 'attachmentsSet', files: attachments });
      dispatch({ type: 'composerReplace', draft: restored, caret: value.length });
      dispatch({ type: 'mentionDismiss' });
      if (value.startsWith('/')) setSlashDismissed(value);
      setCaret({ start: value.length, end: value.length });
      if (failure) setFailure(null);
      window.requestAnimationFrame(() => inputRef.current?.setSelectionRange(value.length, value.length));
    };
    if (browsing === null) {
      if (draft.text !== '' || by > 0 || entries.length === 0) return false;
      put(entries[entries.length - 1]!, entries.length - 1);
      return true;
    }
    const index = browsing.index + by;
    if (index < 0) return true;
    if (index >= entries.length) put('', null);
    else put(entries[index]!, index);
    return true;
  };

  // With "Enter" the key sends (Shift+Enter breaks the line, Ctrl+Enter steers); with "Ctrl+Enter" only that sends and Enter breaks the line.
  const isSendKey = (event: KeyboardEvent<ComposerInputElement>): boolean => event.key === 'Enter' && !event.shiftKey && (shortcuts.send !== 'Ctrl+Enter' || event.ctrlKey);
  const onKeyDown = (event: KeyboardEvent<ComposerInputElement>): void => {
    if (event.target instanceof Element && event.target.closest('button')) return; // Activating an attachment's remove button is not Send.
    // A candidate-confirmation Enter belongs to the IME, not to Send (including after compositionend).
    if (ime.current || draft.composing || event.nativeEvent.isComposing || event.keyCode === 229) { discardPrediction(); return; }
    // The Enter that accepted a suggestion must be released before it can submit the completed command.
    if (event.repeat && isSendKey(event)) { event.preventDefault(); return; }
    if (dictating) {
      // The input is read-only while a capture runs: Esc or the send key ends the capture. Its text stays and nothing is sent.
      if (event.key === 'Escape' || isSendKey(event)) { event.preventDefault(); send('dictation/set', { requestId: newId(), on: false }); }
      return;
    }
    // A word completion takes Tab before a sentence prediction; Esc clears both.
    if (word && !slash && !mention) {
      if (event.key === 'Tab' && !event.shiftKey && !event.ctrlKey && !event.altKey && !event.metaKey) {
        const el = event.currentTarget;
        if (el.value === draft.text && el.selectionStart === word.at && el.selectionEnd === word.at) {
          event.preventDefault();
          const value = draft.text.slice(0, word.at) + word.rest + draft.text.slice(word.at);
          const position = word.at + word.rest.length;
          discardPrediction();
          acceptedWord(word.prefix + word.rest);
          setCaret({ start: position, end: position });
          dispatch({ type: 'composerEdit', text: value, caret: position, selectionEnd: position });
          if (failure) setFailure(null);
          window.requestAnimationFrame(() => el.setSelectionRange(position, position));
          return;
        }
      }
      if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); dismissWord(); discardPrediction(); return; }
    }
    if (prediction && !slash && !mention) {
      if (event.key === 'Tab' && !event.shiftKey && !event.ctrlKey && !event.altKey && !event.metaKey) {
        const el = event.currentTarget;
        if (el.value === draft.text && el.selectionStart === draft.text.length && el.selectionEnd === draft.text.length) {
          event.preventDefault();
          const value = draft.text + prediction;
          discardPrediction();
          setCaret({ start: value.length, end: value.length });
          dispatch({ type: 'composerEdit', text: value, caret: value.length, selectionEnd: value.length });
          if (failure) setFailure(null);
          window.requestAnimationFrame(() => el.setSelectionRange(value.length, value.length));
          return;
        }
      }
      if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); discardPrediction(); return; }
    }
    if (['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown', 'Home', 'End', 'PageUp', 'PageDown', 'Tab', 'Escape', 'Enter'].includes(event.key)) discardPrediction();
    const menuArrow = !event.shiftKey && !event.ctrlKey && !event.altKey && !event.metaKey && (event.key === 'ArrowDown' || event.key === 'ArrowUp');
    if (slash) {
      if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); setSlashDismissed(draft.text); setHelpOpen(false); return; }
      if (menuArrow) {
        event.preventDefault(); if (slash.length) setSlashSelected((slashIndex + (event.key === 'ArrowDown' ? 1 : -1) + slash.length) % slash.length); return;
      }
      if ((event.key === 'Enter' || event.key === 'Tab') && !event.shiftKey && slash.length > 0) { event.preventDefault(); chooseSlash(slash[slashIndex]!); return; }
      if (event.key === 'Tab' && !event.shiftKey) { event.preventDefault(); return; }
      if (isSendKey(event) && slash.length === 0 && (text === '/' || isBuiltinCommand(text.slice(1)))) { event.preventDefault(); return; }
    }
    if (mention) {
      if (event.key === 'Escape') { event.preventDefault(); dispatch({ type: 'mentionDismiss' }); return; }
      if (menuArrow) {
        event.preventDefault(); dispatch({ type: 'mentionMove', offset: event.key === 'ArrowDown' ? 1 : -1, count: mentionCount }); return;
      }
      if ((event.key === 'Enter' || event.key === 'Tab') && !event.shiftKey) {
        event.preventDefault();
        const target = mentionTargets[mentionIndex]?.target;
        const file = mention.files[mentionIndex - mentionTargets.length];
        if (target) choose(target);
        else if (file) choose(file);
        return; // loading/empty list must never accidentally send @query
      }
    }
    if ((event.key === 'ArrowUp' || event.key === 'ArrowDown') && !event.shiftKey && !event.ctrlKey && !event.altKey && !event.metaKey && recall(event.key === 'ArrowUp' ? -1 : 1)) {
      event.preventDefault();
      return;
    }
    // Escape never stops a running reply: it is Visual Studio's key for leaving a tool window and the key that dismisses popups and
    // request cards, so a press meant for those stopped replies by accident. The stop button stops a reply.
    if (!isSendKey(event)) return;
    event.preventDefault();
    submit(shortcuts.send !== 'Ctrl+Enter' && event.ctrlKey && !event.altKey);
  };

  const pickFiles = (): void => {
    if (!connected || draft.pickerRequestId || ime.current) return;
    const requestId = newId();
    dispatch({ type: 'pickerRequested', requestId });
    if (!send('workspace/pickFiles', { requestId })) dispatch({ type: 'workspaceFailed', requestId, message: t('composer.filesFailed') });
  };

  const insertMention = (): void => {
    const el = inputRef.current;
    if (!el || !connected || ime.current) return;
    const start = el.selectionStart;
    const prefix = start > 0 && !/[\s([{]/u.test(draft.text[start - 1]!) ? ' ' : '';
    const value = draft.text.slice(0, start) + prefix + '@' + draft.text.slice(el.selectionEnd);
    const caret = start + prefix.length + 1;
    dispatch({ type: 'composerEdit', text: value, caret, selectionEnd: caret, previous: { start, end: el.selectionEnd } });
    window.requestAnimationFrame(() => { el.focus(); el.setSelectionRange(caret, caret); });
  };

  // Files, folders and symbols that go with the next message, and the knowledge selected for the conversation.
  const knowledge = useKnowledge();
  const selectedKnowledge = usableKnowledge(knowledge.items).filter(item => knowledge.selected.includes(item.id)).length;
  const basketCount = (draft.requestFiles?.length ?? 0) + draft.attachments.length + selectedKnowledge;
  const placeholder = !connected ? t('composer.placeholderOffline') : dictating ? t('composer.placeholderDictation') : newSessionPending ? t('composer.placeholderNewSession') : requestPending ? t('composer.placeholderPending') : busy ? t('composer.placeholderBusy') : t('composer.placeholder');

  // Right-click on the composer background: which controls it shows (checked = shown). Text fields keep their edit menu.
  const hiddenControls = useHiddenComposerControls();
  useEffect(() => {
    if (hiddenControls.includes('dictation') && dictating) send('dictation/set', { requestId: newId(), on: false });
  }, [hiddenControls, dictating]);
  const { menuProps: controlsMenuProps, renderMenu: renderControlsMenu } = useContextMenu();
  const controlsMenu = controlsMenuProps((): ContextMenuItem[] => [
    ...COMPOSER_CONTROLS.map(control => ({
      id: control, label: t(`composerControl.${control}` as MessageKey), checked: !hiddenControls.includes(control), testId: `composer-control-${control}`,
      onSelect: () => setComposerControlHidden(control, !hiddenControls.includes(control)),
    })),
    ...(hiddenControls.length > 1 ? [{ id: 'show-all', label: t('composerControl.showAll'), testId: 'composer-control-show-all', onSelect: showAllComposerControls }] : []),
  ]);

  // Preview and confirmed views share these handlers and the same editor for the same draft.
  const recordInput = (el: ComposerInputElement, previous?: SelectionRange) => {
    const edit = fieldInput(el, shownDraft, previous);
    if (switchingDraft) {
      if (shownTab !== undefined) dispatch({ type: 'editTabDraft', sessionId: shownTab, ...edit });
    } else dispatch({ type: 'composerInput', ...edit });
    setCaret({ start: edit.caret, end: edit.selectionEnd });
  };
  const onInput = (event: FormEvent<ComposerInputElement>) => {
    const el = event.currentTarget;
    discardPrediction();
    // A character passed through before a late commit (space/punctuation) stays after the syllable.
    if (ime.current && (event.nativeEvent as InputEvent).inputType === 'insertText') ime.current.trailing = el.value.length - el.selectionEnd;
    recordInput(el, previousSelection());
    setHelpOpen(false);
    if (failure) setFailure(null);
  };
  const onCompositionStart = () => {
    if (shownTab === undefined) return;
    discardPrediction();
    ime.current = { owner: shownTab, rich, trailing: null };
    dispatch({ type: 'composerComposition', sessionId: shownTab, composing: true });
  };
  const onCompositionEnd = (event: CompositionEvent<ComposerInputElement>) => {
    const current = ime.current, el = event.currentTarget;
    if (!current || current.owner !== shownTab) return;
    if (current.trailing !== null && el.selectionStart === el.selectionEnd) {
      const at = Math.max(0, el.value.length - current.trailing);
      if (el.selectionEnd !== at) el.setSelectionRange(at, at);
    }
    recordInput(el);
    endComposition();
    if (!switchingDraft) dispatch({ type: 'composerCaret', caret: el.selectionStart, selectionEnd: el.selectionEnd });
  };

  // Keep the same keyed field and textarea across confirmation, so typing/focus survives the handover.
  // None of the replay's cards, old pickers, or session-scoped keyboard handlers are actionable here.
  if (switchingDraft) return <div className="composer">
    <div key="field" className="composer-field">
      <div key="input" className="composer-input-shell">
        <ComposerField inputRef={inputRef} className="composer-input" data-testid="composer-input" data-pomp-composer=""
          editorKey={editorKey} rich={rich} composing={composing} draft={shownDraft} readOnly={!shownTab} aria-label={t('composer.input')} placeholder={t('composer.placeholderNewSession')}
          onCopy={copyCodeSelection} onCut={copyCodeSelection} onPaste={onPaste} onInput={onInput} onCompositionStart={onCompositionStart} onCompositionEnd={onCompositionEnd} onBlur={endComposition}
          onKeyDown={event => { if (event.key === 'Enter' && !ime.current && !event.nativeEvent.isComposing && event.keyCode !== 229 && !event.shiftKey) event.preventDefault(); }} />
      </div>
      <div className="composer-send"><button type="button" className="btn primary composer-send-btn" disabled data-testid="send" aria-label={t('composer.send')}><Icon name="arrowUp" size={14} /></button></div>
    </div>
  </div>;

  return (
    <div className="composer" data-hide={hiddenControls.join(' ') || undefined}
      onContextMenu={event => {
        if (event.target instanceof Element && event.target.closest(COMPOSER_POPUPS)) return;
        controlsMenu.onContextMenu(event);
        if (event.defaultPrevented) markMenuHandled(event.nativeEvent);
      }}
      onKeyDown={event => {
        if (event.target instanceof Element && event.target.closest(`${COMPOSER_POPUPS}, input, textarea, [contenteditable="true"]`)) return;
        controlsMenu.onKeyDown(event);
      }}
      onCompositionStartCapture={() => { basketComposing.current = true; }}
      onCompositionEndCapture={() => { basketComposing.current = false; }}
      onKeyDownCapture={event => {
        if (!basketOpen || event.key !== 'Escape' || ime.current || draft.composing || basketComposing.current || event.nativeEvent.isComposing || event.keyCode === 229) return;
        // Innermost popup first: an open mention/slash list, the target picker or another picker closes before the basket does.
        const innerPopup = event.target instanceof Element && !basketPop.current?.contains(event.target) && !!event.target.closest('.picker-pop, [role="listbox"]');
        if (mention || (slash && slash.length > 0) || targetOpen || innerPopup) return;
        event.preventDefault(); event.stopPropagation(); setBasketOpen(false);
        (basketByKey.current ? inputRef.current : basketButton.current)?.focus({ preventScroll: true });
      }}>
      {/* The top edge: drag to set the message box height (shared by every chat tab), double-click for automatic again. */}
      <div className={resizing ? 'composer-splitter dragging' : 'composer-splitter'} role="separator" aria-orientation="horizontal" tabIndex={0}
        data-testid="composer-splitter" aria-label={t('composer.resize')} title={t('composer.resizeHint')}
        aria-valuemin={COMPOSER_MIN_HEIGHT_PX} aria-valuemax={composerMaxHeight()} aria-valuenow={manualHeight ?? undefined}
        aria-valuetext={manualHeight === null ? t('composer.resizeAuto') : undefined}
        onPointerDown={startResize} onDoubleClick={() => setComposerHeight(null)} onKeyDown={resizeByKey} />
      {/* Everything about the context of the next message in one row: how full the window is, what is attached, editor context. */}
      <div className="context-row" role="group" aria-label={t('meter.context')} data-testid="context-row">
        <span className="context-tools">
          <button type="button" className="icon-btn" data-testid="mention" disabled={!connected || draft.composing} title={t('composer.mention')} aria-label={t('composer.mention')} onMouseDown={(event) => event.preventDefault()} onClick={insertMention}><Icon name="at" size={14} /></button>
          <button type="button" className="icon-btn" data-testid="slash" disabled={!connected || requestPending || newSessionPending || draft.composing} title={t('slash.title')} aria-label={t('slash.title')}
            aria-haspopup="listbox" aria-expanded={slash !== null} onMouseDown={event => event.preventDefault()} onClick={() => {
              // A toggle: a second click (or a click while the typed "/…" list is open) closes the command list.
              if (slash) { setHelpOpen(false); setSlashDismissed(draft.text); }
              else { setHelpOpen(true); setSlashDismissed(null); }
              inputRef.current?.focus();
            }}><Icon name="slash" size={14} /></button>
          <button type="button" className="icon-btn" data-testid="attach" disabled={!connected || draft.composing || !!draft.pickerRequestId} title={t('composer.attach')} aria-label={t('composer.attach')} onClick={pickFiles}><Icon name="paperclip" size={14} /></button>
          <div className="basket-anchor" ref={basketRef}>
            <button ref={basketButton} type="button" className={basketCount > 0 ? 'context-count filled' : 'context-count'} data-testid="context-chip" disabled={settingsLocked} title={t('composer.basket', { count: basketCount })}
              aria-label={t('composer.basket', { count: basketCount })} aria-expanded={basketOpen} onClick={event => {
                focusBasketOnOpen.current = !basketOpen && event.detail === 0; basketByKey.current = false;
                setBasketOpen(!basketOpen);
              }}><Icon name="paperclip" size={12} /><span className="context-count-value">{basketCount}</span></button>
            <div ref={basketPop} className="context-popover" data-testid="context-popover" hidden={!basketOpen} tabIndex={-1}>
              <ContextBasket visible={basketOpen} files={draft.attachments} draftRequestFiles={draft.requestFiles} requestFiles={requestFiles} readOnly={draft.readOnly} dispatch={dispatch} locale={locale} workspaceKey={workspaceKey} sessionId={sessionId} model={model} connected={connected && !scopeError} disabled={settingsLocked || draft.composing} />
            </div>
          </div>
          <LiveEditorControls state={editorFollow} disabled={!active || newSessionPending || draft.composing} shortcuts={shortcuts} inputRef={inputRef} t={t} />
          <ComputerToggle key={`${dictationScope}:${acp}:${computer?.acpScope ?? ''}`} acp={acp} computer={computer} reply={computerReply} commandRef={computerCommand} onCommandNotice={computerNotice} connected={connected} blocked={newSessionPending} inputRef={inputRef} />
          <button type="button" className="icon-btn" data-testid="editor-context" disabled={settingsLocked || draft.composing} aria-pressed={!scoped && includeEditorContext} title={contextTitle} aria-label={contextTitle} onClick={() => onIncludeEditorContextChange(scoped || !includeEditorContext)}><Icon name="context" size={14} /></button>
        </span>
        <ContextMeter key={dictationScope} acp={acp} session={session} basketTokens={basketTokens} workspaceKey={workspaceKey} sessionId={sessionId} includeEditorContext={!scoped && !text.startsWith('/') && includeEditorContext} editorSnapshot={editorSnapshot} readOnly={draft.readOnly} attachmentPaths={sendPaths} requestFiles={requestFiles} connected={connected && !scopeError} />
      </div>
      {/* The notices are shown in the VS status bar; screen readers get them here (not drawn), and the input refers to the reason. */}
      <div className="sr-only" id={noticeId} role="alert" data-testid="composer-notice">
        {[failureMessage, draft.fileError, targetLost, permissionError, questions.error].filter(Boolean).join(' ')}
      </div>
      <div key="field" className="composer-field">
        {slash && <div className="mention-popup slash-popup" data-testid="slash-popup">
          <div className="mention-head">{t('slash.title')}</div>
          <div className="mention-list" id={slashId} role="listbox" aria-label={t('slash.title')}>
            {slash.map((item, index) => <Fragment key={item.value}>
              {item.group === 'skills' && slash[index - 1]?.group !== 'skills' && <div className="slash-group" role="presentation" data-testid="slash-group-skills">{t('slash.group.skills')}</div>}
              <button type="button" role="option" tabIndex={-1} id={`${slashId}-${index}`} aria-selected={index === slashIndex}
                className={index === slashIndex ? 'mention-option selected' : 'mention-option'} onMouseDown={event => event.preventDefault()} onClick={() => chooseSlash(item)}>
                <strong>{revealControls(item.value.trim())}</strong>
                {item.description && <span className="slash-description">{revealControls(item.description)}</span>}
              </button>
            </Fragment>)}
          </div>
          {(commandsHidden ?? 0) > 0 && <div className="mention-status" role="status" data-testid="slash-hidden">{t('slash.hidden', { count: commandsHidden! })}</div>}
        </div>}
        {mention && !slash && (
          <div className="mention-popup" data-testid="mention-popup">
            <div className="mention-head">{t('composer.mention')}</div>
            <div id={popupId} className="mention-list" role="listbox" aria-label={t('composer.mention')}>
              {mentionTargets.length > 0 && <div className="mention-group" data-testid="mention-targets-group">{t('composer.mentionTargets')}</div>}
              {mentionTargets.map((item, index) => <button type="button" role="option" tabIndex={-1} id={`${popupId}-${index}`} key={item.key} data-testid={`mention-target-${item.target.kind}-${item.target.id}`}
                aria-selected={index === mentionIndex} className={index === mentionIndex ? 'mention-option selected' : 'mention-option'} title={item.title}
                onMouseDown={event => event.preventDefault()} onClick={() => choose(item.target)}><span className="mention-avatar" aria-hidden="true"><DestinationAvatar kind={item.avatar.kind} id={item.avatar.id} size={14} /></span><strong>{revealControls(item.label)}</strong><span className="hint">{revealControls(item.target.id)}</span></button>)}
              {mentionTargets.length > 0 && mention.files.length > 0 && <div className="mention-group">{t('composer.mentionFiles')}</div>}
              {mention.files.map((file, index) => (
                <button type="button" role="option" tabIndex={-1} id={`${popupId}-${index + mentionTargets.length}`} key={`${file.fullPath}:${index}`} aria-selected={index + mentionTargets.length === mentionIndex}
                  className={index + mentionTargets.length === mentionIndex ? 'mention-option selected' : 'mention-option'} title={plainControls(referenceTitle(file))}
                  onMouseDown={(event) => event.preventDefault()} onClick={() => choose(file)}>
                  <span aria-hidden="true">{file.kind === 'folder' ? '▱' : file.kind === 'document' ? '▧' : (file.kind === 'symbol' || file.kind === 'code') ? '◇' : '▤'}</span> <FilePath path={file.path} />
                  {(file.kind === 'symbol' || file.kind === 'code') && <span className="mention-symbol">{revealControls(file.symbol || 'source')}:{file.line}{file.column ? `:${file.column}` : ''}</span>}
                  {mention.hints?.get(file)?.owner && <span className="mention-symbol">{revealControls(mention.hints.get(file)!.owner)}</span>}
                </button>
              ))}
            </div>
            {(mention.pending || mention.error || mention.files.length === 0 || mention.truncated) && (
              <div className="mention-status" role="status">{mention.pending ? t('composer.filesLoading') : mention.error ?? (mention.files.length === 0 ? t('composer.filesEmpty') : t('composer.filesTruncated', { count: mention.files.length }))}</div>
            )}
          </div>
        )}
        <div key="input" className="composer-input-shell">
        <ComposerField inputRef={inputRef} className="composer-input" data-testid="composer-input" data-pomp-composer="" spellCheck={false} readOnly={dictating}
          editorKey={editorKey} rich={rich} composing={composing} draft={draft} hint={word ? { text: word.rest, at: word.at, testId: 'composer-word-ghost' } : prediction ? { text: prediction, at: draft.text.length } : undefined}
          disabled={!connected} placeholder={placeholder} aria-label={t('composer.input')} aria-invalid={failureMessage !== null}
          aria-describedby={failureMessage || targetLost ? noticeId : undefined}
          role="combobox" aria-autocomplete="list" aria-haspopup="listbox" aria-expanded={slash !== null || mention !== null} aria-controls={slash ? slashId : mention ? popupId : undefined}
          aria-activedescendant={slash?.length ? `${slashId}-${slashIndex}` : mentionCount > 0 ? `${popupId}-${mentionIndex}` : undefined}
          onFocus={() => setInputFocused(true)} onPointerDown={discardPrediction}
          onCopy={copyCodeSelection} onCut={copyCodeSelection} onPaste={onPaste} onDrop={onDrop} onInput={onInput} onCompositionStart={onCompositionStart} onCompositionEnd={onCompositionEnd}
          onSelect={(event) => {
            const el = event.currentTarget;
            if (el.selectionStart !== caret.start || el.selectionEnd !== caret.end) discardPrediction();
            if (!ime.current && document.activeElement === el) { setCaret({ start: el.selectionStart, end: el.selectionEnd }); dispatch({ type: 'composerCaret', caret: el.selectionStart, selectionEnd: el.selectionEnd }); }
          }}
          onBlur={event => {
            discardPrediction(); setInputFocused(false);
            endComposition();
            const el = event.currentTarget; setCaret({ start: el.selectionStart, end: el.selectionEnd });
            if (latest.current.mention) dispatch({ type: 'mentionDismiss' });
            // Options and the "/" button keep the focus (preventDefault on mousedown), so a blur means "clicked elsewhere".
            if (slash) { setHelpOpen(false); setSlashDismissed(draft.text); }
          }} onKeyDown={onKeyDown} />
        </div>
        {/* Send (Enter) sits next to the text it sends, the microphone that dictates into that text after it; Stop joins them while a
            reply runs. Stop is shown first but comes last in the tab order: a Tab from the message (a completion that had just gone
            away) must not put the focus on it, where the next Enter or Space would stop the reply. */}
        <div className="composer-send">
          <button type="button" className="btn primary composer-send-btn" data-testid="send" disabled={!canSend} title={t(busy ? 'queue.send' : 'composer.send')} aria-label={t(busy ? 'queue.send' : 'composer.send')} onClick={() => submit()}><Icon name="arrowUp" size={14} /><span className="sr-only">{t(busy ? 'queue.send' : 'composer.send')}</span></button>
          <DictationButton key={dictationScope} dictation={dictation} reply={dictationReply} connected={connected} blocked={requestPending || newSessionPending || draft.composing} inputRef={inputRef} onStart={beginDictation} onStartFailed={refuseDictation} />
          {busy && <button type="button" className="btn stop composer-send-btn" data-testid="stop" title={stopping ? t('composer.stopping') : t('composer.stop')} aria-label={stopping ? t('composer.stopping') : t('composer.stop')} disabled={!connected || stopping} onClick={() => { setStopping(true); onStop(); }}><Icon name="stop" size={11} /><span className="sr-only">{stopping ? t('composer.stopping') : t('composer.stop')}</span></button>}
        </div>
      </div>
      <div className="composer-bar">
        <div className="permission-mode-anchor" ref={permissionRef} onKeyDown={event => {
          if (event.key === 'Escape' && permissionOpen && !event.nativeEvent.isComposing && event.keyCode !== 229) {
            event.preventDefault(); event.stopPropagation(); closePermission();
          }
        }}>
          <button ref={permissionButton} type="button" className={`chip permission-mode-chip${permissionMode !== 'alwaysAsk' ? ' highlighted' : ''}`} data-testid="permission-mode-chip" data-mode={permissionMode}
            disabled={permissionDisabled} title={t('perm.mode')} aria-label={t('perm.mode')} aria-haspopup="listbox" aria-expanded={permissionOpen}
            onClick={() => { setTargetOpen(false); setPermissionConfirm(false); setPermissionOpen(!permissionOpen); }}>
            {permissionPending !== null ? <span className="spinner" aria-hidden="true" /> : <Icon name="shield" size={12} />}
            <span className="chip-text">{t(`perm.mode.${permissionMode}`)}</span>
            <Icon name="chevronDown" size={11} className="chip-caret" />
          </button>
          {permissionOpen && <PickerPopover placement="up" anchorRef={permissionRef} id={`${popupId}-permission`} testId="permission-mode-popover" label={t('perm.mode')}
            items={APPROVAL_MODES.map(mode => ({ id: mode, label: t(`perm.mode.${mode}`), current: mode === permissionMode, testId: `permission-mode-${mode}` }))}
            onChoose={item => choosePermission(item.id as ApprovalMode)} />}
          {permissionConfirm && <ConfirmPopover anchorRef={permissionRef} testId="permission-mode-confirm" label={t('perm.mode')} question={t('perm.mode.confirmYolo')} enterConfirms
            cancelLabel={t('dialog.cancel')} confirmLabel={t('perm.allow')} cancelTestId="permission-mode-confirm-cancel" confirmTestId="permission-mode-confirm-allow"
            confirmDisabled={permissionDisabled} onCancel={closePermission} onConfirm={() => { closePermission(); setApprovalMode('yolo'); }} />}
        </div>
        {hasTargets && (
          <div className="send-target-anchor" ref={targetRef} onKeyDown={event => {
            if (event.key === 'Escape' && targetOpen && !event.nativeEvent.isComposing && event.keyCode !== 229) {
              event.preventDefault(); event.stopPropagation(); setTargetOpen(false); focusControlOrInput(targetButton.current, inputRef.current);
            }
          }}>
            <button
              ref={targetButton}
              type="button"
              className={`chip send-target-chip${selectedTarget ? ' highlighted active' : ''}`}
              data-testid="send-target-chip"
              disabled={!connected || draft.composing}
              title={plainControls(targetTitle)}
              aria-label={plainControls(targetTitle)}
              aria-haspopup="listbox"
              aria-expanded={!!targetOpen}
              onClick={() => setTargetOpen(!targetOpen)}
            >
              {selectedDestination ? <DestinationAvatar kind={selectedDestination.avatar.kind} id={selectedDestination.avatar.id} size={14} /> : <Icon name="users" size={12} />}
              <span className="chip-text">{revealControls(targetLabel)}</span>
              <Icon name="chevronDown" size={11} className="chip-caret" />
            </button>
            {targetOpen && <PickerPopover placement="up" anchorRef={targetRef} id={`${popupId}-target`} testId="send-target-popover" label={t('composer.sendTarget')}
              markCurrent="background"
              items={[
                { id: targetKey(), reset: true, testId: 'send-target-none', label: t('composer.targetNone'), current: !selectedTarget, icon: <Icon name="users" size={14} /> },
                ...choices.filter(item => matchesQuery(targetQuery, item.label, item.title)).map(item => {
                  const team = item.target.kind === 'team';
                  return { id: item.key, label: item.label, title: item.title, current: item === selectedDestination,
                    groupKey: team ? 'teams' : 'agents', group: t(team ? 'composer.targetTeams' : 'composer.targetAgents'),
                    icon: <DestinationAvatar kind={item.avatar.kind} id={item.avatar.id} /> };
                }),
              ]}
              search={choices.length > 10 ? { value: targetQuery, onChange: setTargetQuery, placeholder: t('ui.search'), label: t('ui.search') } : undefined}
              onChoose={item => {
                const target = item.reset ? undefined : choices.find(entry => entry.key === item.id)?.target;
                if (!item.reset && !target) return;
                chooseTarget(target); focusInput();
              }} />}
          </div>
        )}
        <ModelPickers
          session={session}
          setup={setup}
          replies={setupReplies}
          connected={!settingsLocked}
          variant="composer"
          onManage={onManageAccounts}
          onChosen={focusInput}
          pickerRequest={pickerRequest}
        />
        <button type="button" className="icon-btn questions-toggle" role="switch" aria-label={t('composer.questions')} aria-checked={questionsEnabled === true}
          title={t('composer.questions')} data-testid="questions-switch" disabled={!canSetQuestions || questions.pending}
          onClick={() => questions.run({ enabled: !questionsEnabled })}>
          {questions.pending ? <span className="spinner" aria-hidden="true" /> : <Icon name={questionsEnabled === false ? 'questionOff' : 'question'} size={14} />}
        </button>
      </div>
      <QuotaMeter key={sessionId} session={session} setup={setup} replies={setupReplies} connected={connected && !newSessionPending} busy={busy} locale={locale} onManage={onManageAccounts} />
      {renderControlsMenu()}
    </div>
  );
}
