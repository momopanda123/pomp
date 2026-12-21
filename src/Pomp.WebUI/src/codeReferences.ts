import { validRequestPath } from './protocol';

/** An immutable excerpt of the editor buffer, not a path to dereference at send time. */
export interface CodeReference {
  path: string;
  projectPath?: string;
  startLine: number;
  endLine: number;
  text: string;
}

export function validCodeReference(value: unknown): value is CodeReference {
  if (!value || typeof value !== 'object') return false;
  const { path, projectPath, startLine, endLine, text } = value as Partial<CodeReference>;
  return typeof path === 'string' && path.length <= 4096 && path.trim().length > 0 && !/[\u0000-\u001f\u007f-\u009f]/u.test(path)
    && (projectPath === undefined || validRequestPath(projectPath))
    && typeof startLine === 'number' && Number.isSafeInteger(startLine) && startLine > 0
    && typeof endLine === 'number' && Number.isSafeInteger(endLine) && endLine >= startLine && endLine <= 2_147_483_647
    && typeof text === 'string' && text.length > 0 && text.length <= 100_000;
}

/** Windows CF_HTML travels through WebView2 as text/html. Never paste HTML or trust a hidden selection different from the visible plain text. */
export function parseClipboardReference(data: DataTransfer): CodeReference | undefined {
  if (!data.types.includes('text/html')) return undefined;
  const html = data.getData('text/html');
  const marker = /<span\b[^<>]*?\sdata-pomp-code-ref="([A-Za-z0-9+/=]+)"/i.exec(html)?.[1];
  if (!marker || marker.length > 850_000) return undefined;
  try {
    const bytes = Uint8Array.from(atob(marker), c => c.charCodeAt(0));
    const ref: unknown = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(bytes));
    if (!validCodeReference(ref)) return undefined;
    const plain = data.getData('text/plain');
    return plain === ref.text || plain.replace(/\r\n?/g, '\n') === ref.text.replace(/\r\n?/g, '\n') ? ref : undefined;
  } catch { return undefined; }
}

const open = '<pomp_code_reference>';
const close = '</pomp_code_reference>';

/** Data only: even XML/HTML routing markers from the selected code cannot close its wrapper or impersonate host context. */
export function encodeCodeReference({ path, projectPath, startLine, endLine, text }: CodeReference): string {
  return open + JSON.stringify({ path, projectPath, startLine, endLine, text }).replaceAll('<', '\\u003c') + close;
}

export function splitCodeReferences(text: string): (string | CodeReference)[] {
  const parts: (string | CodeReference)[] = [];
  let consumed = 0;
  for (let start = text.indexOf(open); start >= 0; start = text.indexOf(open, start + open.length)) {
    const from = start + open.length;
    const end = text.indexOf('<', from);
    if (end < 0) break;
    if (!text.startsWith(close, end)) continue;
    let ref: unknown;
    try { ref = JSON.parse(text.slice(from, end)); } catch { continue; }
    if (!validCodeReference(ref)) continue;
    if (start > consumed) parts.push(text.slice(consumed, start));
    parts.push(ref);
    consumed = end + close.length;
  }
  if (consumed < text.length || !parts.length) parts.push(text.slice(consumed));
  return parts;
}
