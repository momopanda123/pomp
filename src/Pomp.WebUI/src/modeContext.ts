import { createContext } from 'react';
import type { Translate } from './i18n';
import type { SessionMode } from './protocol';

type Mode = SessionMode['mode'];
export interface ModeControls {
  info?: SessionMode;
  pending: boolean;
  disabled: boolean;
  change: (mode: Mode) => void;
  command: (name: Exclude<Mode, 'normal'>, args: string, done: (task?: string, restoreMode?: 'normal' | 'ultra') => boolean) => void;
}
export const ModeContext = createContext<ModeControls | null>(null);

export function ultraHint(t: Translate, managed?: boolean, worker?: string) {
  return t(managed ? 'mode.ultraManagedHint' : 'mode.ultraHint', { worker: worker ?? t('mode.ultraAuto') });
}
