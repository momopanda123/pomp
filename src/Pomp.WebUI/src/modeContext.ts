import { createContext } from 'react';
import type { Translate } from './i18n';
import type { ModelInfo, PersistentThinking, SessionInfoPayload, SessionMode } from './protocol';
import { ACP_PROVIDER, isAcpSession, thinkingLabel } from './setup';

/** Chat controls follow the selected model, even when a native conversation still owns the tab. */
export function isAcpChat(session: SessionInfoPayload | null, fallback?: ModelInfo): boolean {
  return isAcpSession(session) || (session?.model ?? fallback)?.provider === ACP_PROVIDER;
}

type Mode = SessionMode['mode'];
export interface PersistentPicker {
  value?: PersistentThinking;
  levels: PersistentThinking[];
  disabled: boolean;
  choose: (level: PersistentThinking) => void;
}

export function persistentLabel(t: Translate, value?: PersistentThinking) {
  if (!value) return t('mode.inherited');
  return value === 'auto' ? t('mode.variable') : t('mode.fixed', { level: thinkingLabel(t, value) });
}

export interface ModeControls {
  info?: SessionMode;
  persistent?: PersistentPicker;
  pending: boolean;
  /** The mode a change switches to, from the moment it is chosen (its confirmation panel included) until the engine confirms it. */
  pendingMode?: Mode;
  /** Closes a change still waiting for confirmation (the panel's 취소); absent once its request is on the way. */
  cancel?: () => void;
  disabled: boolean;
  change: (mode: Mode) => void;
  command: (name: Exclude<Mode, 'normal'>, args: string, done: (task?: string, restoreMode?: 'normal' | 'ultra') => boolean) => void;
}
export const ModeContext = createContext<ModeControls | null>(null);

export function ultraHint(t: Translate, managed?: boolean, worker?: string) {
  return t(managed ? 'mode.ultraManagedHint' : 'mode.ultraHint', { worker: worker ?? t('mode.ultraAuto') });
}
