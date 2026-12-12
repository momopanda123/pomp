import { splitCodeReferences, type CodeReference } from './codeReferences';

export interface InlineFile { path: string; fullPath: string }
/** A named reference in the user's sentence, never a delivery instruction. */
export interface PartnerMention { kind: 'agent' | 'team'; id: string }

export function mentionText({ kind, id }: PartnerMention): string {
  // Keep the stable roster ID, not a possibly localized or ambiguous display name.
  return `@[${kind}:${id}]`;
}

export function referenceBasename(path: string): string {
  return path.slice(Math.max(path.lastIndexOf('/'), path.lastIndexOf('\\')) + 1) || path;
}

const open = '<pomp_file_reference>';
const close = '</pomp_file_reference>';
const maxPath = 32_767; // Windows extended-length path limit, in UTF-16 units.
const maxPayload = '{"path":"","fullPath":""}'.length + 2 * maxPath * 6; // A unit may be escaped as \uXXXX.

function validPath(value: unknown): value is string {
  return typeof value === 'string' && value.length <= maxPath && value.trim().length > 0 && !/[\u0000-\u001f\u007f-\u009f]/u.test(value);
}

export function validInlineFile(value: unknown): value is InlineFile {
  if (!value || typeof value !== 'object') return false;
  const { path, fullPath } = value as Partial<InlineFile>;
  return validPath(path) && validPath(fullPath);
}

/** A data record, not a link or markup. Neither path can close its wrapper or impersonate another reference. */
export function encodeInlineFile(file: InlineFile): string {
  if (!validInlineFile(file)) throw new RangeError('Invalid inline file path');
  const { path, fullPath } = file;
  return open + JSON.stringify({ path, fullPath }).replaceAll('<', '\\u003c') + close;
}

export function splitInlineFiles(text: string): (string | InlineFile)[] {
  const parts: (string | InlineFile)[] = [];
  let consumed = 0;
  for (let start = text.indexOf(open); start >= 0; start = text.indexOf(open, start + open.length)) {
    const from = start + open.length;
    const end = text.indexOf('<', from);
    if (end < 0) break;
    if (end - from > maxPayload || !text.startsWith(close, end)) continue;
    let file: unknown;
    try { file = JSON.parse(text.slice(from, end)); } catch { continue; }
    if (!validInlineFile(file) || Object.keys(file).length !== 2) continue;
    if (start > consumed) parts.push(text.slice(consumed, start));
    parts.push(file);
    consumed = end + close.length;
  }
  if (consumed < text.length || !parts.length) parts.push(text.slice(consumed));
  return parts;
}

/** Only explicit tags carry identity. A file named @developer, an email, and code/file payloads stay untouched. */
export function splitUserReferences(text: string): (string | CodeReference | InlineFile | PartnerMention)[] {
  const code = splitCodeReferences(text);
  const parts = text.includes(open)
    ? code.flatMap<string | CodeReference | InlineFile>(part => typeof part === 'string' ? splitInlineFiles(part) : [part])
    : code;
  if (!text.includes('@[')) return parts;
  const result: (string | CodeReference | InlineFile | PartnerMention)[] = [];
  for (const part of parts) {
    if (typeof part !== 'string') { result.push(part); continue; }
    let at = 0;
    for (const match of part.matchAll(/@\[(agent|team):([a-z0-9-]{2,40})\]/gu)) {
      if (at < match.index) result.push(part.slice(at, match.index));
      result.push({ kind: match[1] === 'team' ? 'team' : 'agent', id: match[2]! });
      at = match.index + match[0].length;
    }
    if (!at || at < part.length) result.push(part.slice(at));
  }
  return result;
}

/** The host can clip a display-only title or preview in the middle of an encoded file. Never guess its missing path. */
export function omitClippedFile(text: string): string {
  const start = text.lastIndexOf('<pomp_');
  if (start < 0) return text;
  const tail = text.slice(start);
  const prefix = open + '{"path":"';
  if (!prefix.startsWith(tail)) {
    if (!tail.startsWith(prefix)) return text;
    const closer = tail.indexOf('<', open.length);
    if (closer >= 0 && (tail.length - closer >= close.length || !close.startsWith(tail.slice(closer)))) return text;
  }
  return text.slice(0, start) + '…';
}
