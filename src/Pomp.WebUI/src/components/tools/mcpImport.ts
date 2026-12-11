import { utf8Bytes } from '../../resourceBytes';
import { MASKED_ENV, type McpServer, type ResourceScope } from '../../toolsProtocol';

/** A server the editor can save without changing its meaning, or the reason for skipping it. */
export interface McpImportEntry { name: string; server?: McpServer; error?: 'fields' | 'variable' | 'invalid' | 'exists'; fields?: string[] }
export const MCP_IMPORT_MAX_BYTES = 65536;
const known = { type: true, command: true, args: true, env: true, url: true, headers: true, disabled: true, enabled: true };
const isObject = (value: unknown): value is Record<string, unknown> => typeof value === 'object' && value !== null && !Array.isArray(value);
const text = (value: unknown, max: number): value is string => typeof value === 'string' && value.length <= max && !value.includes('\0');
export const serverNameValid = (name: string) => name.length <= 100 && /^[A-Za-z0-9_.:-]+(?: [A-Za-z0-9_.:-]+)*$/.test(name) && !/\s$/.test(name);
// eslint-disable-next-line no-control-regex
export const commandValid = (value: unknown): value is string => text(value, 4096) && !!value.trim() && !/[\x00-\x1f\x7f-\x9f]/.test(value);
export const argsValid = (args: unknown): args is string[] => Array.isArray(args) && args.length <= 200 && args.every(arg => text(arg, 4096));
export const envNameValid = (name: string) => /^[A-Za-z_][A-Za-z0-9_]{0,127}$/.test(name) && !/\s$/.test(name);
export const envValueValid = (value: unknown): value is string => text(value, 8192);
export const HEADER_NAME = /^[!#$%&'*+\-.^_`|~0-9A-Za-z]{1,128}$/;
// eslint-disable-next-line no-control-regex
export const headerValueValid = (value: unknown): value is string => text(value, 8192) && !/[\x00-\x08\x0a-\x1f\x7f]/.test(value);
export function urlValid(value: unknown): value is string {
  if (!text(value, 4096) || !/^https?:\/\//i.test(value) || /[\s\\]/.test(value)) return false;
  try { const url = new URL(value); return !!url.hostname && !url.username && !url.password; } catch { return false; }
}

/** JSON.parse keeps only the last duplicate. An ambiguous configuration must not be silently imported. Input is already valid JSON. */
function repeatedKey(json: string): boolean {
  const objects: Set<string>[] = [];
  for (const [token] of json.matchAll(/"(?:[^"\\]|\\.)*"(?:\s*:)?|[{}]/g)) {
    if (token === '{') objects.push(new Set());
    else if (token === '}') objects.pop();
    else if (token.endsWith(':')) {
      const key = JSON.parse(token.slice(0, -1)) as string;
      const keys = objects[objects.length - 1]!;
      if (keys.has(key)) return true;
      keys.add(key);
    }
  }
  return false;
}

/** Claude/Cursor mcpServers, VS Code servers, or a bare name → server map. One invalid server does not hide its valid siblings. */
export function parseMcpImport(json: string, scope: ResourceScope, existing: McpServer[]): McpImportEntry[] | null {
  if (!json.trim() || json.length > MCP_IMPORT_MAX_BYTES || (json.length * 3 > MCP_IMPORT_MAX_BYTES && utf8Bytes(json) > MCP_IMPORT_MAX_BYTES)) return null;
  let root: unknown;
  try { root = JSON.parse(json); } catch { return null; }
  if (!isObject(root) || repeatedKey(json)) return null;
  const wrapped = (key: string) => {
    const value = root[key];
    return Object.hasOwn(root, key) && !(isObject(value) && (typeof value.command === 'string' || typeof value.url === 'string'));
  };
  const native = wrapped('mcpServers'), vscode = wrapped('servers');
  if (native && vscode) return null;
  const map = native ? root.mcpServers : vscode ? root.servers : root;
  if (!isObject(map) || !Object.keys(map).length) return null;
  const overrides = (key: string) => {
    const list = native ? root[key] : undefined;
    return list === undefined ? new Set<string>() : Array.isArray(list) && list.every(v => typeof v === 'string') ? new Set<string>(list) : null;
  };
  const on = overrides('enabledServers'), off = overrides('disabledServers');
  if (!on || !off) return null;
  const occupied = new Set(existing.filter(row => row.scope === scope).map(row => row.name));
  return Object.entries(map).map(([name, raw]) => {
    if (!serverNameValid(name) || !isObject(raw)) return { name, error: 'invalid' };
    const fields = Object.keys(raw).filter(key => !Object.hasOwn(known, key));
    if (fields.length) return { name, error: 'fields', fields };
    const type = raw.type === undefined ? (raw.url !== undefined ? 'http' : 'stdio') : raw.type === 'streamable-http' ? 'http' : raw.type;
    if (type !== 'stdio' && type !== 'http' && type !== 'sse') return { name, error: 'invalid' };
    if ((raw.disabled !== undefined && typeof raw.disabled !== 'boolean') || (raw.enabled !== undefined && typeof raw.enabled !== 'boolean') || (raw.enabled !== undefined && raw.disabled === raw.enabled)) return { name, error: 'invalid' };
    const enabled = !off.has(name) && (on.has(name) || (raw.enabled !== false && raw.disabled !== true));
    const env = raw.env === undefined ? {} : raw.env, headers = raw.headers === undefined ? {} : raw.headers;
    if (!isObject(env) || Object.keys(env).length > 100 || !Object.entries(env).every(([key, value]) => envNameValid(key) && envValueValid(value) && value !== MASKED_ENV) ||
        new Set(Object.keys(env).map(key => key.toUpperCase())).size !== Object.keys(env).length) return { name, error: 'invalid' };
    if (!isObject(headers) || Object.keys(headers).length > 100 || !Object.entries(headers).every(([key, value]) => HEADER_NAME.test(key) && !/\s$/.test(key) && headerValueValid(value) && value !== MASKED_ENV) ||
        new Set(Object.keys(headers).map(key => key.toLowerCase())).size !== Object.keys(headers).length) return { name, error: 'invalid' };
    // Native discovery expands ${VAR} / ${VAR:-default}, but cannot supply editor prompts, IDE variables or plugin-relative paths.
    const foreign = /\$\{(?:[^}:]+:(?!-)|(?:workspaceFolder(?:Basename)?|userHome|file(?:WorkspaceFolder|Basename(?:NoExtension)?|Dirname(?:Basename)?|Extname)?|relativeFile(?:Dirname)?|cwd|pathSeparator|\/|execPath|lineNumber|selectedText|defaultBuildTask|CLAUDE_(?:PLUGIN_ROOT|PLUGIN_DATA|PROJECT_DIR|SKILL_DIR)|user_config\.[^}]+)\})/;
    const unsupported = (value: unknown) => typeof value === 'string' && foreign.test(value);
    if (unsupported(raw.command) || unsupported(raw.url) || (Array.isArray(raw.args) && raw.args.some(unsupported)) ||
      Object.values(env).some(unsupported) || Object.values(headers).some(unsupported)) return { name, error: 'variable' };
    let server: McpServer;
    if (type === 'stdio') {
      const args = raw.args === undefined ? [] : raw.args;
      if (!commandValid(raw.command) || !argsValid(args) || raw.url !== undefined || raw.headers !== undefined) return { name, error: 'invalid' };
      server = { name, scope, type, enabled, command: raw.command, args, env: env as Record<string, string> };
    } else {
      if (!urlValid(raw.url) || raw.command !== undefined || raw.args !== undefined || Object.keys(env).length) return { name, error: 'invalid' };
      server = { name, scope, type, enabled, url: raw.url, ...(Object.keys(headers).length ? { headers: headers as Record<string, string> } : {}) };
    }
    return occupied.has(name) ? { name, server, error: 'exists' } : { name, server };
  });
}
