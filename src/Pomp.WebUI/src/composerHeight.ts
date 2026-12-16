import { useSyncExternalStore } from 'react';

/**
 * The message box height the user dragged the composer's top edge to (px), shared by every composer on the page (the main chat
 * and the partner tabs); null = automatic, the box follows its content up to 200px. Kept like the other composer preferences.
 */
const STORAGE_KEY = 'pomp.composer.height';
export const COMPOSER_MIN_HEIGHT_PX = 28;
const listeners = new Set<() => void>();
let height: number | null = load();

function load(): number | null {
  try {
    const raw: unknown = JSON.parse(localStorage.getItem(STORAGE_KEY) || 'null');
    return typeof raw === 'number' && Number.isFinite(raw) && raw >= COMPOSER_MIN_HEIGHT_PX ? Math.round(raw) : null;
  } catch { return null; }
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => { listeners.delete(listener); };
}

export function useComposerHeight(): number | null {
  return useSyncExternalStore(subscribe, () => height);
}

/** The tallest the message box may be in this window: the transcript above it keeps room to read. */
export function composerMaxHeight(): number {
  return Math.max(COMPOSER_MIN_HEIGHT_PX * 3, window.innerHeight - 260);
}

/** A height within this window's limits. */
export function clampComposerHeight(value: number): number {
  return Math.round(Math.min(composerMaxHeight(), Math.max(COMPOSER_MIN_HEIGHT_PX, value)));
}

export function setComposerHeight(next: number | null): void {
  height = next === null ? null : clampComposerHeight(next);
  try {
    if (height === null) localStorage.removeItem(STORAGE_KEY);
    else localStorage.setItem(STORAGE_KEY, JSON.stringify(height));
  } catch { /* A viewer preference; blocked storage keeps it for this page only. */ }
  for (const listener of listeners) listener();
}
