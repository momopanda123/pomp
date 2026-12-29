import type { MessageKey, Translate } from './i18n';
import type { CommandInfo } from './protocol';
import rpcSlashFallbacks from './rpc-slash-fallbacks.json' with { type: 'json' };

/** Recognized but unavailable actions must not fall through to a model prompt. */
const noPromptFallback: ReadonlySet<string> = new Set(rpcSlashFallbacks.unavailable);
const workspaceActions: ReadonlySet<string> = new Set(rpcSlashFallbacks.workspace);
const isWorkspaceSlash = (name: string): boolean => workspaceActions.has(name.split(':', 1)[0]!);
const slashToken = /^\s*\/(skill:\S+|[^\s/:]+:\S*|[^\s/]+)(?=\s|$)/u;

/** The engine must not independently replace a VS workspace or delete/rotate a live POMP session. */
export function managedSlashNotice(text: string): MessageKey | undefined {
  const token = slashToken.exec(text)?.[1];
  if (!token) return undefined;
  if (isWorkspaceSlash(token)) return 'slash.workspaceManaged';
  if (token === 'fresh' || token.startsWith('fresh:')) return 'slash.freshUnavailable';
  const verb = /^\s*\/session[:\s]\s*(\S+)/u.exec(text)?.[1];
  return verb?.toLowerCase() === 'delete' ? 'slash.sessionManaged' : undefined;
}

/** The page's own commands: it handles them itself and never sends the typed text on (`goal` opens the goal card; `steer` and `btw` post their own messages). */
export const BUILTIN_COMMANDS = ['new', 'sessions', 'goal', 'rename', 'model', 'thinking', 'persistent', 'ultra', 'permissions', 'compact', 'accounts', 'login', 'usage', 'work', 'agents', 'computer', 'agent', 'team', 'steer', 'btw', 'help'] as const;
export type BuiltinCommand = typeof BUILTIN_COMMANDS[number];
export const isBuiltinCommand = (name: string): name is BuiltinCommand => (BUILTIN_COMMANDS as readonly string[]).includes(name);
/** POMP's plumbing commands: the host sends them programmatically, so the command list never offers them (typed text still goes to the host as written). */
export const isHiddenCommand = (name: string): boolean => name.startsWith('pomp-');

/**
 * Commands the bundled agent ships outside its builtins (by name and source) that the palette leaves out. `autoresearch` is the
 * engine's benchmark loop, not a POMP goal run. `annotate` (omp 18.12.1) shows its annotation views only in omp's terminal UI (over RPC
 * the engine draws nothing), so the bundled annotation command is also refused when typed.
 */
const ENGINE_SHIPPED: ReadonlyMap<string, string> = new Map([['autoresearch', 'extension'], ['init', 'file'], ['annotate', 'custom']]);
const isEngineShipped = (command: CommandInfo): boolean => command.source !== undefined && ENGINE_SHIPPED.get(command.name) === command.source;

/**
 * POMP's engine-side commands under their plain names. The palette lists the plain name (when the engine lists the registered one);
 * the host sends the registered name (`pomp-…`, which keeps them clear of the engine's own commands) and keeps the typed text in the
 * conversation. Typing the registered name still works, it is just not listed (docs/ui-protocol.md, slash commands).
 */
export const POMP_COMMANDS: Readonly<Record<string, { engine: string; label: MessageKey; subcommands?: readonly { name: string; label?: MessageKey }[] }>> = {
  plan: { engine: 'pomp-plan', label: 'slash.plan' },
  map: { engine: 'pomp-map', label: 'slash.map' },
  review: { engine: 'pomp-review', label: 'slash.review' },
  doctor: {
    engine: 'pomp-doctor',
    label: 'slash.doctor',
    subcommands: [{ name: 'prompt-audit', label: 'slash.doctor.promptAudit' }],
  },
  max: { engine: 'pomp-max', label: 'slash.max' },
  rules: { engine: 'pomp-rules', label: 'slash.rules' },
  resources: { engine: 'pomp-resources', label: 'slash.resources' },
  guard: { engine: 'pomp-guard', label: 'slash.guard' },
  'vs-status': { engine: 'pomp-context', label: 'slash.vsStatus' },
  skill: { engine: 'pomp-skill', label: 'slash.skill' },
  command: { engine: 'pomp-command', label: 'slash.command' },
  recipe: { engine: 'pomp-recipe', label: 'slash.recipe' },
};
const POMP_ENGINE_NAMES = new Set(Object.values(POMP_COMMANDS).map(command => command.engine));
/** Alternate typed spellings run the canonical built-in; the palette lists each action only once. */
export const COMMAND_ALIASES: Readonly<Record<string, BuiltinCommand>> = { 'pomp-compact': 'compact', stear: 'steer', effort: 'thinking' };

/** One palette entry: `group` is set for the skills, which are listed after the commands under their own heading. */
export interface PaletteCommand extends CommandInfo { group?: 'skills' }

/** The skill identity; names with a slash are only callable with their explicit skill: prefix. */
function skillName(command: CommandInfo): string | undefined {
  if (command.source !== undefined && command.source !== 'skill') return undefined;
  if (!command.name.startsWith('skill:')) return undefined;
  const name = command.name.slice('skill:'.length);
  return name.length <= 128 && /^[A-Za-z0-9][A-Za-z0-9._:-]*(?:\/[A-Za-z0-9._:-]+)?(?:~[1-9][0-9]*)?$/u.test(name) ? name : undefined;
}

/**
 * The engine's builtins that stay in the palette, with the label POMP wrote for each. Every other builtin is not listed: POMP's commands
 * and the Tools tab do those jobs, and the output of the rest is the engine's own. A typed name still runs; `effort` is the page's own.
 */
export const LISTED_ENGINE_COMMANDS: ReadonlyMap<string, MessageKey> = new Map<string, MessageKey>([
  ['context', 'slash.context'], ['fast', 'slash.fast'], ['tools', 'slash.tools'], ['mcp', 'slash.mcp'],
]);

/**
 * POMP's built-ins and its own engine commands with short labels, then the engine builtins that stay (see LISTED_ENGINE_COMMANDS) and the
 * commands somebody added (a file, an extension, an MCP prompt) by name only, without the plumbing ones; then the enabled skills under
 * their plain names in a group of their own. One entry per function: a command of the user's own with a name POMP's command takes
 * keeps it (POMP's is then not listed under the plain name). `skillsOff` are skills the Tools tab switched off.
 */
export function commandCatalog(host: readonly CommandInfo[], t: Translate, skillsOff: readonly string[] = []): PaletteCommand[] {
  const nativeNames = new Set(host.filter(c => c.source === 'builtin').flatMap(c => [c.name, ...(c.aliases ?? [])]));
  const extensions = new Set(host.filter(c => c.source === 'extension' || c.source === undefined).map(c => c.name));
  const own: PaletteCommand[] = BUILTIN_COMMANDS.map(name => ({ name, description: t(`slash.${name}`) }));
  // A command somebody else defined under POMP's plain name (not an engine builtin) is theirs.
  const taken = (plain: string): boolean => host.some(command => command.name === plain && command.source !== 'builtin');
  const pomp: PaletteCommand[] = Object.entries(POMP_COMMANDS)
    .filter(([plain, command]) => extensions.has(command.engine) && !isBuiltinCommand(plain) && !taken(plain))
    .map(([plain, command]) => ({
      name: plain,
      description: t(command.label),
      ...(command.subcommands ? { subcommands: command.subcommands.map(sub => ({ name: sub.name, ...(sub.label ? { description: t(sub.label) } : {}) })) } : {}),
    }));
  const shown = new Set([...own, ...pomp].map(command => command.name));
  // A builtin of the engine is listed only when it is on the list (under POMP's label); a command somebody added is theirs and keeps its place.
  const labelOf = (command: CommandInfo): MessageKey | undefined => command.source === 'builtin' ? LISTED_ENGINE_COMMANDS.get(command.name) : undefined;
  const engine: PaletteCommand[] = host
    .filter(command => !shown.has(command.name) && !isHiddenCommand(command.name) && !isWorkspaceSlash(command.name) && !isEngineShipped(command) && !Object.hasOwn(COMMAND_ALIASES, command.name) && skillName(command) === undefined
      && !(command.name.includes(':') && nativeNames.has(command.name.split(':', 1)[0]!))
      && (command.source !== 'builtin' || labelOf(command) !== undefined))
    .map(command => {
      const label = labelOf(command);
      const subs = command.name === 'mcp' && command.source === 'builtin'
        ? command.subcommands?.filter(s => !['unauth', 'reconnect', 'notifications', 'reload'].includes(s.name))
        : command.subcommands;
      return { name: command.name, ...(label ? { description: t(label) } : {}), ...(subs ? { subcommands: subs.map(sub => ({ name: sub.name })) } : {}) };
    });
  // The host maps a plain name to the skill only when no engine command has it, a builtin that is not listed here included.
  const reserved = new Set([...shown, ...nativeNames, ...Object.keys(COMMAND_ALIASES), ...host.map(command => command.name)]);
  const off = new Set(skillsOff);
  const skills: PaletteCommand[] = [];
  for (const command of host) {
    const name = skillName(command);
    // A switched-off skill is not listed (the engine drops it from its own list too). A real command with the plain name wins it;
    // the skill then stays reachable under its engine name.
    if (name === undefined || off.has(name)) continue;
    const entry = reserved.has(name) || name.includes('/') || name.startsWith('skill:') || isHiddenCommand(name) || isWorkspaceSlash(name) || (name.includes(':') && nativeNames.has(name.split(':', 1)[0]!)) ? command.name : name;
    skills.push({ name: entry, group: 'skills' });
  }
  skills.sort((a, b) => (a.name < b.name ? -1 : a.name > b.name ? 1 : 0));
  return [...own, ...pomp, ...engine, ...skills];
}

/** POMP's commands that hand their text to the model (engine names): the context basket's checked references go with them. */
const REFERENCE_COMMANDS: ReadonlySet<string> = new Set(['pomp-plan', 'pomp-map', 'pomp-review', 'pomp-skill', 'pomp-command', 'pomp-recipe']);

/**
 * A command that must not run while an Antigravity model is selected. In a tab of its own (`standalone`) no engine is there to run POMP's
 * or omp's commands, and the CLI would get them as plain text. In an ordinary tab the engine is there, but a command that hands its text
 * to a model would be answered by the previous one, and `/compact` and `/context` would act on that model's context.
 * The disabled chat settings (fast mode, …) are never applied to that engine either.
 */
export function acpRefusesCommand(name: string, commands: readonly CommandInfo[], standalone: boolean): boolean {
  if (/^(?:(?:fast|ultrafast)(?::|$)|(?:computer|permissions):)/u.test(name)) return true;
  if (standalone) return isBuiltinCommand(name) || name.startsWith('skill:') || name.startsWith('pomp-') || Object.hasOwn(POMP_COMMANDS, name) || LISTED_ENGINE_COMMANDS.has(name) || noPromptFallback.has(name) || isWorkspaceSlash(name) || name === 'fresh';
  if (name === 'compact' || name === 'context') return true;
  const resolved = resolveEngineCommand(name, commands);
  if (resolved === undefined) return false;
  if (resolved.startsWith('skill:') || REFERENCE_COMMANDS.has(resolved)) return true;
  const source = commands.find(command => command.name === resolved)?.source;
  return source === 'file' || source === 'custom' || source === 'mcp_prompt';
}

/** The command that must not run in an Antigravity chat when a text goes out or is edited in the queue. The page's own commands never work from there, except a `/steer` around a message. */
export function refusedAcpCommand(text: string, commands: readonly CommandInfo[], standalone: boolean): string | undefined {
  const match = slashToken.exec(text);
  if (!match) return undefined;
  const token = match[1]!;
  const name = Object.hasOwn(COMMAND_ALIASES, token) ? COMMAND_ALIASES[token]! : token;
  if (name === 'steer') return refusedAcpCommand(text.slice(match[0].length), commands, standalone);
  return isBuiltinCommand(name) || acpRefusesCommand(name, commands, standalone) ? name : undefined;
}

/** Match the host's dispatch precedence. Unknown ordinary text is not an error, but an unavailable explicit action must never become inference. */
export function resolveEngineCommand(name: string, commands: readonly CommandInfo[], skillsOff: readonly string[] = []): string | undefined {
  if (isWorkspaceSlash(name)) return undefined;
  const named = commands.find(c => c.name === name);
  const nativeName = (key: string): boolean => commands.some(c => c.source === 'builtin' && (c.name === key || c.aliases?.includes(key)));
  if (name.startsWith('skill:')) return named && skillName(named) && !skillsOff.includes(name.slice(6)) ? name : undefined;
  if (named && named.source !== 'builtin') {
    return (name === 'annotate' && named.source === 'custom') || (name.includes(':') && nativeName(name.split(':', 1)[0]!)) ? undefined : name;
  }
  const pomp = Object.hasOwn(POMP_COMMANDS, name) ? POMP_COMMANDS[name]!.engine : undefined;
  if (pomp && commands.some(c => c.name === pomp && (c.source === 'extension' || c.source === undefined))) return pomp;
  if (named || nativeName(name)) return name;
  const colon = name.indexOf(':');
  if (colon > 0) {
    const prefix = name.slice(0, colon);
    if (nativeName(prefix)) return isBuiltinCommand(prefix) || Object.hasOwn(COMMAND_ALIASES, prefix) ? undefined : prefix;
  }
  if (commands.some(c => c.name === `skill:${name}` && skillName(c) === name)) return skillsOff.includes(name) ? undefined : `skill:${name}`;
  return pomp || POMP_ENGINE_NAMES.has(name) || noPromptFallback.has(name) || skillsOff.includes(name) ? undefined : name;
}

/** Bind a submitted command to its engine spelling; a catalog change while queued must not turn it into ordinary conversation. */
export function expectedEngineCommand(text: string, commands: readonly CommandInfo[]): string | undefined {
  const match = slashToken.exec(text);
  if (!match) return undefined;
  const name = resolveEngineCommand(match[1]!, commands);
  return name && commands.some(c => c.name === name || (c.source === 'builtin' && c.aliases?.includes(name))) ? name : undefined;
}

/**
 * True when a typed slash command takes the context basket's checked references (mirror of the host's PompSession.TakesReferences): one
 * of POMP's task commands, a skill or a prompt file, after the same name mapping the host does. Any other command goes without them and
 * leaves the basket as it is.
 */
export function slashTakesReferences(text: string, commands: readonly CommandInfo[]): boolean {
  const match = slashToken.exec(text);
  if (!match) return false;
  const engine = resolveEngineCommand(match[1]!, commands);
  if (!engine || (!text.slice(match[0].length).trim() && ['pomp-plan', 'pomp-skill', 'pomp-command', 'pomp-recipe'].includes(engine))) return false;
  if (REFERENCE_COMMANDS.has(engine) || engine.startsWith('skill:')) return true;
  return commands.some(command => command.name === engine && command.source === 'file');
}

export interface SlashMatch { name: string; description?: string; value: string; subcommands?: CommandInfo['subcommands']; group?: 'skills' }

/** Only a collapsed caret in the leading command token (or its first subcommand) activates completion. */
export function slashMatches(text: string, caret: number, selectionEnd: number, commands: readonly PaletteCommand[]): SlashMatch[] | null {
  if (!text.startsWith('/') || caret !== selectionEnd || caret < 1) return null;
  const prefix = text.slice(1, caret);
  if (/\r|\n/u.test(prefix)) return null;
  const space = prefix.indexOf(' ');
  if (space < 0) {
    if (/\s/u.test(prefix)) return null;
    return commands.filter(command => command.name.toLocaleLowerCase().startsWith(prefix.toLocaleLowerCase()))
      .map(command => ({ ...command, value: `/${command.name} ` }));
  }
  const command = commands.find(item => item.name === prefix.slice(0, space));
  const query = prefix.slice(space + 1);
  if (!command?.subcommands?.length || /\s/u.test(query)) return null;
  return command.subcommands.filter(item => item.name.toLocaleLowerCase().startsWith(query.toLocaleLowerCase()))
    .map(item => ({ ...item, value: `/${command.name} ${item.name} ` }));
}
