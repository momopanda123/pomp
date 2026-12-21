import { splitCodeReferences, type CodeReference } from './codeReferences';
import { validRequestPath, type WorkspaceFile } from './protocol';

export interface InlineFile { path: string; fullPath: string }
type FileReference = InlineFile & Pick<WorkspaceFile, 'line' | 'column' | 'symbol' | 'projectPath'> & { mention?: string };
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
const maxPayload = 192 + 6 * maxPath * 6; // Paths, quoted @ token, optional project and signature, including JSON escapes.

function validPath(value: unknown): value is string {
  return typeof value === 'string' && value.length <= maxPath && value.trim().length > 0 && !/[\u0000-\u001f\u007f-\u009f]/u.test(value);
}

export function validInlineFile(value: unknown): value is InlineFile {
  if (!value || typeof value !== 'object') return false;
  const { path, fullPath } = value as Partial<InlineFile>;
  return validPath(path) && validPath(fullPath);
}

function positive(value: unknown): value is number {
  return typeof value === 'number' && Number.isSafeInteger(value) && value > 0;
}

function validLocation({ line, column, symbol, projectPath }: FileReference, code = false): boolean {
  if (projectPath !== undefined && !validRequestPath(projectPath)) return false;
  if (line === undefined) return column === undefined && symbol === undefined;
  return positive(line) && (column === undefined || positive(column)) &&
    (symbol === undefined || code && symbol === '' || validPath(symbol));
}

/** Reject a malformed location rather than letting a selected declaration turn into a whole-file mention. */
export function validMentionFile(file: WorkspaceFile): boolean {
  if (!validInlineFile(file)) return false;
  const located = file.kind === 'symbol' || file.kind === 'code';
  return located === (file.line !== undefined) && validLocation(file, file.kind === 'code');
}

export function mentionLine({ kind, line }: WorkspaceFile): number | undefined {
  return (kind === 'symbol' || kind === 'code') && positive(line) ? line : undefined;
}

export function referenceTitle(file: FileReference): string {
  return file.fullPath + (file.line ? `:${file.line}` : '') + (file.column ? `:${file.column}` : '') +
    (file.symbol ? ` · ${file.symbol}` : '') + (file.projectPath ? ` · ${file.projectPath}` : '');
}

export function referenceName(file: FileReference): string {
  return referenceBasename(file.path) + (file.line ? `:${file.line}` : '');
}

export type MentionHints = Map<WorkspaceFile, { owner: string; name: string }>;

/** Count distinct Windows paths from the leaf up. Repeated mentions and absent owners
 * must not force a chip to display additional directories. */
function pathHints(group: WorkspaceFile[], key: 'fullPath' | 'projectPath'): Map<WorkspaceFile, string> | undefined {
  const first = group[0]![key];
  if (group.every(file => file[key] === first)) return;
  type Node = { count: number; children?: Map<string, Node> };
  const root: Node = { count: 0 };
  const seen = new Set<string>();
  for (const file of group) {
    const path = file[key]?.replaceAll('\\', '/').toLowerCase();
    if (!path || seen.has(path)) continue;
    seen.add(path);
    let node = root;
    for (const part of path.split('/').reverse()) {
      const children: Map<string, Node> = node.children ??= new Map();
      let child = children.get(part);
      if (!child) children.set(part, child = { count: 0 });
      child.count++;
      node = child;
    }
  }
  if (seen.size === 1 && first && group.every(file => file[key])) return;
  const hints = new Map<WorkspaceFile, string>();
  for (const file of group) {
    const path = file[key]?.replaceAll('\\', '/');
    if (!path) continue;
    let node = root, start = path.length;
    do {
      const end = start;
      start = path.lastIndexOf('/', end - 1) + 1;
      node = node.children!.get(path.slice(start, end).toLowerCase())!;
      if (node.count === 1 || !start) break;
      start--;
    } while (start > 0);
    hints.set(file, path.slice(start));
  }
  return hints;
}

/** Only lengthen colliding chip labels. Keep the distinguishing part before the ellipsis;
 * two projects may even have the same descriptor name in different directories. */
export function mentionHints<T>(items: readonly T[], fileOf: (item: T) => WorkspaceFile | undefined): MentionHints | undefined {
  if (items.length < 2) return;
  let groups: Map<string, WorkspaceFile[]> | undefined;
  for (const item of items) {
    const file = fileOf(item);
    if (!file) continue;
    const name = referenceName(file).toLowerCase();
    const group = groups?.get(name);
    if (group) group.push(file);
    else (groups ??= new Map()).set(name, [file]);
  }
  if (!groups) return;
  let hints: MentionHints | undefined;
  for (const group of groups.values()) {
    if (group.length < 2) continue;
    const first = group[0]!;
    const owners = pathHints(group, 'projectPath');
    const paths = pathHints(group, 'fullPath');
    const columns = group.some(file => file.column !== first.column);
    const signatures = !columns && group.some(file => file.symbol !== first.symbol);
    if (!owners && !paths && !columns && !signatures) continue;
    for (const file of group) {
      const owner = owners?.get(file) ?? '';
      const path = paths?.get(file) ?? referenceBasename(file.path);
      const prefix = owner ? `${owner} · ` : '';
      const name = columns && file.column ? `${file.line}:${file.column} · ${prefix}${path}` :
        prefix + (signatures && file.symbol ? `${file.symbol} · ` : '') + path + (file.line ? `:${file.line}` : '');
      (hints ??= new Map()).set(file, { owner, name });
    }
  }
  return hints;
}

function fileToken(path: string, line?: number): string {
  return `@${/\s/u.test(path) ? JSON.stringify(path) : path}${line === undefined ? '' : `#L${line}`}`;
}

export function mentionSelectionToken(file: WorkspaceFile): string {
  return fileToken(file.path, mentionLine(file));
}

/** A data record, not a link or markup. A chosen @ token stays visible to the model, but ordinary typed tokens have no metadata. */
export function encodeInlineFile(file: WorkspaceFile, mention?: string): string {
  if (!validInlineFile(file)) throw new RangeError('Invalid inline file path');
  const { path, fullPath } = file;
  const line = mention ? mentionLine(file) : undefined;
  return open + JSON.stringify({ path, fullPath, mention, line, column: line ? file.column : undefined,
    symbol: line && file.kind === 'symbol' ? file.symbol : undefined, projectPath: mention ? file.projectPath : undefined,
  }).replaceAll('<', '\\u003c') + close;
}

function validFileReference(value: unknown): value is FileReference {
  if (!validInlineFile(value)) return false;
  const { path, mention, line, column, symbol, projectPath } = value as FileReference;
  const keys = Object.keys(value).length;
  if (mention === undefined) return keys === 2;
  return keys === 3 + Number(line !== undefined) + Number(column !== undefined) + Number(symbol !== undefined) + Number(projectPath !== undefined)
    && validLocation(value) && mention === fileToken(path, line);
}

export function splitInlineFiles(text: string): (string | FileReference)[] {
  const parts: (string | FileReference)[] = [];
  let consumed = 0;
  for (let start = text.indexOf(open); start >= 0; start = text.indexOf(open, start + open.length)) {
    const from = start + open.length;
    const end = text.indexOf('<', from);
    if (end < 0) break;
    if (end - from > maxPayload || !text.startsWith(close, end)) continue;
    let file: unknown;
    try { file = JSON.parse(text.slice(from, end)); } catch { continue; }
    if (!validFileReference(file)) continue;
    if (start > consumed) parts.push(text.slice(consumed, start));
    parts.push(file);
    consumed = end + close.length;
  }
  if (consumed < text.length || !parts.length) parts.push(text.slice(consumed));
  return parts;
}

/** Only explicit tags carry identity. A file named @developer, an email, and code/file payloads stay untouched. */
export function splitUserReferences(text: string): (string | CodeReference | FileReference | PartnerMention)[] {
  const code = splitCodeReferences(text);
  const parts = text.includes(open)
    ? code.flatMap<string | CodeReference | FileReference>(part => typeof part === 'string' ? splitInlineFiles(part) : [part])
    : code;
  if (!text.includes('@[')) return parts;
  const result: (string | CodeReference | FileReference | PartnerMention)[] = [];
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
