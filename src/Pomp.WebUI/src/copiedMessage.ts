import type { DraftRequestFile, WorkspaceFile } from './protocol';

/**
 * The user message last copied from the chat (its copy button, or "Copy message"). The clipboard carries only `plain`, the readable
 * text. The message input recognises a paste of exactly that text and puts back what the text cannot carry: file chips and code
 * snapshots (`text`, the message as it was sent) and the files that were attached to it.
 */
export interface CopiedMessage {
  plain: string;
  text: string;
  attachments: readonly WorkspaceFile[];
  requestFiles: readonly DraftRequestFile[];
}

let copied: CopiedMessage | undefined;
const lf = (text: string): string => text.replace(/\r\n?/gu, '\n');

/** `undefined` forgets it: the message copied now has nothing its text does not say. */
export function rememberCopiedMessage(message: CopiedMessage | undefined): void {
  copied = message;
}

/** The remembered message while `plain`, the clipboard's text, is still its copy (Windows may change the line ends). */
export function copiedMessage(plain: string): CopiedMessage | undefined {
  return copied && plain && lf(plain) === lf(copied.plain) ? copied : undefined;
}
