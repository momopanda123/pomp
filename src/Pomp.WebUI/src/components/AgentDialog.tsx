import { useEffect, useRef, type KeyboardEvent, type ReactNode } from 'react';

function dialogControls(dialog: HTMLDivElement) {
  const controls: HTMLElement[] = [];
  for (const element of dialog.querySelectorAll<HTMLElement>('button, input, select, textarea, [tabindex="0"]')) {
    if (!element.matches(':disabled') && element.getClientRects().length > 0) controls.push(element);
  }
  return controls;
}

/** In-page dialog: focus stays inside, Escape closes (unless `dismissible` is false), and closing restores the exact opener. */
export function AgentDialog({ testId, className = '', labelledBy, onClose, returnFocus, dismissible = true, children }: {
  testId: string; className?: string; labelledBy: string; onClose: () => void; returnFocus?: HTMLElement | null; dismissible?: boolean; children: ReactNode;
}) {
  const root = useRef<HTMLDivElement>(null);
  const close = useRef(onClose); close.current = onClose;
  const canDismiss = useRef(dismissible); canDismiss.current = dismissible;
  useEffect(() => {
    const opener = returnFocus ?? (document.activeElement instanceof HTMLElement ? document.activeElement : null);
    const dialog = root.current;
    if (!dialog) return;
    const controls = dialogControls(dialog);
    // Put editors in the first visible field, confirmations on Cancel, and readers on Close.
    (controls.find(control => control.matches('input, textarea:not([readonly])')) ?? controls[0] ?? dialog).focus({ preventScroll: true });
    return () => {
      if (opener?.isConnected && !opener.closest('[inert], [hidden]')) opener.focus({ preventScroll: true });
      else document.querySelector<HTMLElement>('.tabbar [role="tab"][aria-selected="true"]')?.focus({ preventScroll: true });
    };
  }, []);
  // Pending requests can disable the focused control and drop focus outside the dialog. Keep Tab and Escape in the dialog.
  useEffect(() => {
    const lost = (event: globalThis.KeyboardEvent) => {
      if ((event.key !== 'Escape' && event.key !== 'Tab') || event.defaultPrevented || event.isComposing || event.keyCode === 229) return;
      const dialog = root.current;
      if (!dialog || dialog.closest('[hidden], [inert]')) return;
      if (document.activeElement && dialog.contains(document.activeElement)) return;
      event.preventDefault();
      if (event.key === 'Escape') { if (canDismiss.current) close.current(); return; }
      const items = dialogControls(dialog);
      (items[event.shiftKey ? items.length - 1 : 0] ?? dialog).focus();
    };
    document.addEventListener('keydown', lost);
    return () => document.removeEventListener('keydown', lost);
  }, []);
  // Use React's bubble phase: nested picker handlers run before the dialog (a native listener on this
  // element runs before React's delegated handlers and would discard the editor's unsaved fields).
  const keys = (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.defaultPrevented || event.isPropagationStopped() || event.nativeEvent.isComposing || event.keyCode === 229) return;
    if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); if (canDismiss.current) close.current(); }
    if (event.key === 'Tab') {
      const dialog = event.currentTarget;
      const items = dialogControls(dialog);
      const index = items.indexOf(document.activeElement as HTMLElement);
      if (!items.length) { event.preventDefault(); dialog.focus(); }
      else if (event.shiftKey ? index <= 0 : index < 0 || index === items.length - 1) {
        event.preventDefault(); items[event.shiftKey ? items.length - 1 : 0]?.focus();
      }
    }
  };
  return <div className="agents-modal-backdrop" data-testid={testId}>
    <div ref={root} className={`agents-dialog ${className}`} role="dialog" aria-modal="true" aria-labelledby={labelledBy} tabIndex={-1} onKeyDown={keys}>{children}</div>
  </div>;
}
