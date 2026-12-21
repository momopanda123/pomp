import type { DraftRequestFile, WorkspaceFile } from './protocol';
import type { ReferenceDraft } from './referenceDraft';
import { copyText, newId } from './format';

interface CopiedMessage {
  text: string;
  attachments: readonly WorkspaceFile[];
  requestFiles: readonly DraftRequestFile[];
  readOnly?: boolean;
}

type CopiedDraft = { fragment: ReferenceDraft };
const draftType = 'application/x-pomp-draft';
let copied: ({ id: string; plain: string } & (CopiedMessage | CopiedDraft)) | undefined;
const lf = (text: string): string => text.replace(/\r\n?/gu, '\n');

/** Use the same WebView clipboard format as a native draft selection. Only the readable text and a nonce leave the page. */
export async function copyMessage(plain: string, message?: CopiedMessage): Promise<boolean> {
  copied = undefined;
  if (!message) return copyText(plain);
  const id = newId();
  let tagged = false;
  const write = (event: ClipboardEvent) => {
    if (!event.clipboardData) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    event.clipboardData.setData('text/plain', plain);
    event.clipboardData.setData(draftType, id);
    tagged = true;
  };
  document.addEventListener('copy', write, true);
  try {
    if (document.execCommand('copy') && tagged) {
      copied = { id, plain, ...message };
      return true;
    }
  } catch { /* A browser without synchronous copy can still copy plain text. */ }
  finally { document.removeEventListener('copy', write, true); }
  return copyText(plain);
}

/** Keep the exact selected atoms locally. A matching display label alone must never resurrect a code snapshot. */
export function rememberCopiedDraft(data: DataTransfer, plain: string, draft: ReferenceDraft, start: number, end: number): boolean {
  copied = undefined;
  const spans = draft.references?.filter(span => span.start >= start && span.end <= end);
  if (!spans?.length || spans.some(span => 'pasteId' in span)) return false;
  const id = newId();
  data.setData(draftType, id);
  copied = { id, plain, fragment: { text: draft.text.slice(start, end),
    references: spans.map(span => ({ ...span, start: span.start - start, end: span.end - start })) } };
  return true;
}

/** Windows can change line endings. The clipboard never supplies the actual chip identities. */
export function copiedMessage(data: DataTransfer): CopiedMessage | CopiedDraft | undefined {
  if (!copied || data.getData(draftType) !== copied.id) return;
  const plain = data.getData('text/plain');
  return plain && lf(plain) === lf(copied.plain) ? copied : undefined;
}
