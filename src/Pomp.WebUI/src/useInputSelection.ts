import { useLayoutEffect, useRef, type RefObject } from 'react';
import type { SelectionRange } from './referenceDraft';
import type { ComposerInputElement } from './components/AttachmentInputElement';

/** React's beforeInput emulation skips some native paste/delete/IME edits. Read the selection before WebView2 changes it. */
export function useInputSelection(input: RefObject<ComposerInputElement | null>, editorKey: string | number | undefined, rich: boolean) {
  const previous = useRef<SelectionRange | undefined>(undefined);
  useLayoutEffect(() => {
    const el = input.current;
    if (!el) return;
    const capture = () => { previous.current = { start: el.selectionStart, end: el.selectionEnd }; };
    el.addEventListener('beforeinput', capture);
    return () => { el.removeEventListener('beforeinput', capture); previous.current = undefined; };
  }, [input, editorKey, rich]);
  return () => { const range = previous.current; previous.current = undefined; return range; };
}
