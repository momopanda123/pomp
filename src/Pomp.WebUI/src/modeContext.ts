import { createContext } from 'react';
import type { Translate } from './i18n';
import type { ModelInfo, PersistentThinking, SessionInfoPayload, SessionMode, UltraWorkerEntry } from './protocol';
import { ACP_PROVIDER, hasPersistent, hasUltra, isAcpSession, thinkingLabel } from './setup';

/** Chat controls follow the selected model, even when a native conversation still owns the tab. */
export function isAcpChat(session: SessionInfoPayload | null, fallback?: ModelInfo): boolean {
  return isAcpSession(session) || (session?.model ?? fallback)?.provider === ACP_PROVIDER;
}

type Mode = SessionMode['mode'];
/** What a button or a command switches on and off, beside the other one. */
export type ModePart = 'persistent' | 'ultra';

export const hasPart = (mode: Mode | undefined, part: ModePart) => part === 'ultra' ? hasUltra(mode) : hasPersistent(mode);

export function withPart(mode: Mode, part: ModePart, on: boolean): Mode {
  const persistent = part === 'persistent' ? on : hasPersistent(mode), ultra = part === 'ultra' ? on : hasUltra(mode);
  return persistent ? ultra ? 'persistent-ultra' : 'persistent' : ultra ? 'ultra' : 'normal';
}

export function modeName(t: Translate, mode: Mode) {
  return mode === 'persistent-ultra' ? `${t('mode.persistent')} + ${t('mode.ultra')}` : t(`mode.${mode}`);
}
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
  change: (part: ModePart, on: boolean) => void;
  command: (name: ModePart, args: string, done: (task?: string, restoreMode?: 'normal' | 'ultra') => boolean) => void;
}
export const ModeContext = createContext<ModeControls | null>(null);

export const MAX_ULTRA_WORKERS = 4;

export function workerSettings(ultraWorkers: UltraWorkerEntry[]) {
  const { worker, thinking } = ultraWorkers[0];
  return { ultraWorkers, ultraWorker: worker, ultraThinking: thinking };
}

export function ultraHint(t: Translate, info: SessionMode) {
  const auto = t('mode.ultraAuto');
  const worker = info.ultraWorkers?.map(entry => entry.worker ?? auto).join(', ') || info.ultraWorker || auto;
  return t(info.ultraManaged ? 'mode.ultraManagedHint' : 'mode.ultraHint', { worker });
}
