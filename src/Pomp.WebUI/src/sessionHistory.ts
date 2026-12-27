import { useCallback, useEffect, useRef, useState } from 'react';
import { newId } from './format';
import { localeFromHost, makeTranslate, type Translate } from './i18n';
import { sameRoot } from './knowledge';
import { onMessage, send, type SessionHistoryState, type UiToHost } from './protocol';
import { omitClippedFile, referenceBasename, splitUserReferences } from './inlineFileReferences';

type HistoryAction = UiToHost['session/history']['action'];
interface Pending { action: HistoryAction; sessionId?: string; switchingTo?: string; timer?: number; fromList?: boolean }
const READS: Partial<Record<HistoryAction, true>> = { refresh: true, preview: true, messages: true };
const isRead = (request: Pending) => READS[request.action] || (request.action === 'switch' && request.timer !== undefined);
/** The current conversation's own changes (also the /rename and /compact commands): their failures are told in the chat, the host's too. */
const CHAT_ACTIONS: Partial<Record<HistoryAction, true>> = { rename: true, compact: true };

/** A display label, never a rename: an empty session stays eligible for empty-session handling. */
export function sessionLabel(t: Translate, id: string | undefined, title?: string): string {
  if (title && (title.includes('<pomp_') || title.includes('@['))) {
    // The live first question and the host's history title are both capped at 120; the host also trims trailing space.
    const preview = title.length >= 119 ? omitClippedFile(title) : title;
    return splitUserReferences(preview).map(part => typeof part === 'string' ? part : 'kind' in part ? `@${part.id}` : referenceBasename(part.path)).join('');
  }
  return title || (id ? t('session.unnamedId', { id: id.slice(-8) }) : t('session.untitled'));
}

/**
 * One correlated store for the chat header and session page; previews never replace the list.
 * `pendingSwitch`: the navigation acknowledgement and its updated conversation list may arrive separately.
 */
export function useSessionHistory(workspaceKey: string, sessionId: string | undefined, connected: boolean, locale: string,
  onSwitch: (requestId: string, root: string, id: string) => boolean, onChatNotice: (message: string) => void,
  pendingSwitch?: string) {
  const [state, setState] = useState<SessionHistoryState>({ root: '', entries: [] });
  const [pending, setPending] = useState(false);
  const [error, setError] = useState('');
  const [pendingId, setPendingId] = useState<string>();
  const requests = useRef(new Map<string, Pending>());
  const snapshot = useRef(state); snapshot.current = state;
  const currentScope = useRef(workspaceKey); currentScope.current = workspaceKey;
  const currentSession = useRef(sessionId); currentSession.current = sessionId;
  const refreshNeeded = useRef(true);
  const t = makeTranslate(localeFromHost(locale));
  useEffect(() => {
    for (const request of requests.current.values()) window.clearTimeout(request.timer);
    requests.current.clear(); setPending(false); setPendingId(undefined); setState({ root: '', entries: [] }); setError('');
    const off = onMessage(message => {
      if (currentScope.current !== workspaceKey || (message.type !== 'session/historyState' && message.type !== 'session/newResult')) return;
      const id = message.payload.requestId;
      const request = id && requests.current.get(id);
      if (!id || !request) return;
      if (message.type === 'session/newResult') {
        if (request.action !== 'switch' || message.payload.status !== 'completed' || request.timer !== undefined) return;
        // The host publishes the list after restoring chat. Only that read, not the switch itself, has a timeout.
        request.timer = window.setTimeout(() => {
          if (!requests.current.delete(id)) return;
          refreshNeeded.current = true;
          setPending(requests.current.size > 0);
        }, 15000);
        return;
      }
      const payload = message.payload;
      const action = request.action;
      window.clearTimeout(request.timer); requests.current.delete(id);
      setPending(requests.current.size > 0); setPendingId(undefined);
      if ((payload.root && !sameRoot(payload.root, currentScope.current)) ||
        (request.sessionId !== currentSession.current && action !== 'switch' && action !== 'delete')) return;
      // A header /rename or /compact failure is a chat notice of the host; a conversation-list rename shows its error in the list.
      setError(CHAT_ACTIONS[action] && !request.fromList ? '' : payload.error ?? '');
      if (!payload.error) setState(previous => ({ ...previous, ...payload,
        root: payload.root || previous.root,
        entries: ['preview', 'messages', 'compact'].includes(action) ? previous.entries : payload.entries,
        hidden: ['preview', 'messages', 'compact'].includes(action) ? previous.hidden : payload.hidden,
      }));
    });
    return () => {
      off(); for (const request of requests.current.values()) window.clearTimeout(request.timer);
      requests.current.clear();
    };
  }, [workspaceKey]);
  useEffect(() => {
    if (connected) return;
    for (const request of requests.current.values()) window.clearTimeout(request.timer);
    requests.current.clear(); setPending(false); setPendingId(undefined);
  }, [connected]);
  // An abandoned change may have no list reply. A completed switch still owns its correlated list.
  useEffect(() => {
    let ended = false;
    for (const [id, request] of requests.current) if (request.action === 'switch' && !isRead(request) && id !== pendingSwitch) { requests.current.delete(id); ended = true; }
    if (ended) { setPending(requests.current.size > 0); setPendingId(undefined); }
  }, [pendingSwitch, pending]);

  /** True while another request keeps `action` from starting now (a rename or compaction waits only for a request that changes something). */
  const busyFor = useCallback((action: HistoryAction): boolean => {
    for (const request of requests.current.values()) {
      if (!isRead(request) || !(CHAT_ACTIONS[action] || action === 'switch')) return true;
    }
    return false;
  }, []);

  const command = useCallback((action: HistoryAction, value?: string, selection?: { root: string; id?: string; sessionId: string }): boolean => {
    if (!connected || currentScope.current !== workspaceKey || currentSession.current !== sessionId || busyFor(action)) return false;
    const fromList = action === 'rename' && selection !== undefined;
    const fail = (message: string): void => { if (CHAT_ACTIONS[action] && !fromList) onChatNotice(message); else setError(message); };
    if (action === 'rename' && (!value?.trim() || value.trim().length > 120 || /[\p{Cc}\p{Cf}]/u.test(value))) {
      fail(t('session.invalidName')); return false;
    }
    if (fromList && (!selection?.id || !selection.sessionId || !sameRoot(selection.root, currentScope.current) || selection.root !== snapshot.current.root ||
      !snapshot.current.entries.some(entry => entry.id === selection.id && entry.sessionId === selection.sessionId))) {
      fail(t('session.selectionChanged')); return false;
    }
    const selected = action === 'switch' || action === 'preview' ? snapshot.current.entries.find(entry => entry.id === value) : undefined;
    if ((action === 'switch' || action === 'preview') && (!sameRoot(snapshot.current.root, currentScope.current) || !selected)) {
      fail(t('session.selectionChanged')); return false;
    }
    if (action === 'delete' && (!selection?.sessionId || !sameRoot(selection.root, currentScope.current) || selection.root !== snapshot.current.root ||
      !snapshot.current.entries.some(entry => entry.id === value && entry.sessionId === selection.sessionId))) {
      fail(t('session.selectionChanged')); return false;
    }
    const requestId = newId();
    const root = snapshot.current.root ?? currentScope.current;
    const payload = { action, requestId, ...(action === 'rename'
      ? (fromList ? { name: value!.trim(), root: selection!.root, id: selection!.id, sessionId: selection!.sessionId } : { name: value!.trim(), sessionId })
      : action === 'compact' ? { instructions: value ?? '' }
      : action === 'delete' ? { id: value, root: selection!.root, sessionId: selection!.sessionId }
      : action === 'preview' ? { id: value }
      : action === 'messages' ? { sessionId, cursor: value } : {}) } as UiToHost['session/history'];
    // Register before posting: a synchronous dev host can already reply to this request.
    // A switch can wait for a running turn to finish. Its answer is not bounded by the usual read-request timeout.
    const timer = action === 'switch' ? undefined : window.setTimeout(() => {
      if (!requests.current.delete(requestId)) return;
      setPending(requests.current.size > 0); setPendingId(undefined); fail(t('session.noReply'));
    }, action === 'delete' ? 60000 : action === 'compact' ? 360000 : action === 'messages' || action === 'rename' ? 30000 : 15000);
    requests.current.set(requestId, { action, sessionId, timer, fromList, switchingTo: action === 'switch' ? selected?.sessionId : undefined });
    setPending(true); setPendingId(action === 'delete' ? value : fromList ? selection!.id : undefined); setError('');
    const accepted = action === 'switch' ? onSwitch(requestId, root, value ?? '') : send('session/history', payload);
    if (!accepted) {
      window.clearTimeout(timer); requests.current.delete(requestId); setPending(requests.current.size > 0); setPendingId(undefined); fail(t('error.hostUnavailable')); return false;
    }
    if (action === 'switch') {
      // Retire reads from the source even if its late list beats session/info.
      for (const [id, request] of requests.current) if (id !== requestId && isRead(request)) {
        window.clearTimeout(request.timer); requests.current.delete(id);
      }
      setPending(requests.current.size > 0);
    }
    return true;
  }, [connected, workspaceKey, onSwitch, onChatNotice, busyFor, sessionId, t]);

  const commandRef = useRef(command); commandRef.current = command;
  useEffect(() => {
    const listed = connected && !!sessionId && snapshot.current.current?.sessionId === sessionId && sameRoot(snapshot.current.root, workspaceKey);
    refreshNeeded.current = !listed;
    for (const [id, request] of requests.current) {
      if (request.action === 'switch' && sessionId && request.switchingTo === sessionId) {
        refreshNeeded.current = false;
        continue;
      }
      if (request.sessionId === sessionId || request.action === 'delete') continue;
      window.clearTimeout(request.timer); requests.current.delete(id);
    }
    setPending(requests.current.size > 0);
    setState(previous => ({ ...previous, current: listed ? previous.current : undefined, preview: undefined, messages: undefined, nextCursor: undefined, totalMessages: undefined }));
    setError('');
  }, [workspaceKey, sessionId, connected]);
  useEffect(() => {
    if (connected && refreshNeeded.current && commandRef.current('refresh')) refreshNeeded.current = false;
  }, [workspaceKey, sessionId, connected, pending]);
  return { state, pending, pendingId, error, command, busyFor };
}

export type SessionHistoryController = ReturnType<typeof useSessionHistory>;
