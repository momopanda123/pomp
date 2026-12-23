import { useEffect, useRef } from 'react';

/** Refresh once per committed show or scope change, not on callback changes or StrictMode effect replay. */
export function useRefreshOnShow(visible: boolean, refresh: () => void, scope = ''): void {
  const latest = useRef(refresh);
  latest.current = refresh;
  const shown = useRef<string | null>(null);
  useEffect(() => {
    if (!visible) { shown.current = null; return; }
    if (shown.current === scope) return;
    let cancelled = false;
    // Run after replayed subscriptions have settled; a replay cleanup cancels only its own queued call.
    queueMicrotask(() => {
      if (cancelled || shown.current === scope) return;
      shown.current = scope;
      latest.current();
    });
    return () => { cancelled = true; };
    // Do not clear shown on cleanup: StrictMode replays mount effects without a real hide.
  }, [visible, scope]);
}
