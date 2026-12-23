import { useEffect, useState } from 'react';
import { sameRoot } from '../knowledge';
import { onMessage, send, type ProjectHookState } from '../protocol';
import { useWorkScope, useWorkState } from '../work/store';
import { useRefreshOnShow } from '../useRefreshOnShow';

export interface ProjectHooks {
  state?: ProjectHookState;
  transportError: boolean;
  command: (action: 'cancel' | 'refresh' | { action: 'clear'; ids: string[] }) => boolean;
}

/** This conversation's hook runtime (`workspace/hooksState`): the listening switch, the running hook and the run history. */
export function useProjectHooks({ sessionId, workspaceKey, disabled, inert }: { sessionId?: string; workspaceKey: string; disabled: boolean; inert: boolean }): ProjectHooks {
  useWorkScope(workspaceKey, sessionId);
  const state = useWorkState('hooks');
  const [transportError, setTransportError] = useState(false);
  useEffect(() => {
    setTransportError(false);
    return onMessage(message => {
      if (message.type !== 'workspace/hooksState' || (workspaceKey && !sameRoot(message.payload.root, workspaceKey)) || (sessionId && message.payload.sessionId !== sessionId)) return;
      setTransportError(false);
    });
  }, [workspaceKey, sessionId]);
  useRefreshOnShow(!disabled && !inert, () => { send('workspace/hooks', { action: 'refresh' }); }, `${workspaceKey}|${sessionId}`);
  /** False when nothing was sent (no state yet, hidden, or no host). */
  function command(action: Parameters<ProjectHooks['command']>[0]): boolean {
    if (disabled || inert) return false;
    if (action === 'refresh') return send('workspace/hooks', { action });
    if (!state) return false;
    const sent = send('workspace/hooks', { ...(action === 'cancel' ? { action } : action), root: state.root, sessionId: state.sessionId });
    if (!sent) setTransportError(true);
    return sent;
  }
  return { state, transportError, command };
}
