import { createContext } from 'react';
import type { Translate } from './i18n';
import type { PersistentThinking, SessionMode } from './protocol';
import { thinkingLabel } from './setup';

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
  disabled: boolean;
  change: (mode: Mode) => void;
  command: (name: Exclude<Mode, 'normal'>, args: string, done: (task?: string, restoreMode?: 'normal' | 'ultra') => boolean) => void;
}
export const ModeContext = createContext<ModeControls | null>(null);

export function ultraHint(t: Translate, managed?: boolean, worker?: string) {
  return t(managed ? 'mode.ultraManagedHint' : 'mode.ultraHint', { worker: worker ?? t('mode.ultraAuto') });
}
