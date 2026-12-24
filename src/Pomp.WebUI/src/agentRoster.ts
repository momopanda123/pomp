import type { AgentsStatePayload, Role, Team, ToolPreset } from './protocol';
import type { MessageKey } from './i18n';
import { isAcpRole, reservedModel } from './setup';

const roleRank = { user: 0, project: 1, extension: 2, bundled: 3 };
const reserved = (name: string) => name === 'main' || name === 'sub';
/** What the built-in read-only preset selects (the host's ReadOnlyToolSet, a role's `tools: 'readOnly'`). */
export const READ_ONLY_TOOLS: readonly string[] = ['read', 'find', 'grep', 'glob', 'lsp', 'yield'];
/** Preset names ignore case, like the host's. */
export const sameName = (first?: string, second?: string) => first !== undefined && first.toLowerCase() === second?.toLowerCase();

/** Usable beats broken, then explicit winner beats inferred scope. */
export function resolveRoles(files: readonly Role[], includeBroken = false) {
  const byName = new Map<string, Role>();
  for (const role of files) {
    if (role.shadowed || reserved(role.name) || (role.error && !includeBroken)) continue;
    const current = byName.get(role.name);
    if (!current || (current.error && !role.error) || (!!current.error === !!role.error &&
      (current.shadowed !== role.shadowed ? role.shadowed === false : roleRank[role.scope] < roleRank[current.scope]))) {
      byName.set(role.name, role);
    }
  }
  return byName;
}

/** Inactive files are editable only through an explicit scope. New hosts nest them under the winner. */
function scopedFiles(files: readonly Role[], listed: ReadonlyMap<string, Role>) {
  const project = new Map<string, Role>(), user = new Map<string, Role>();
  function add(role: Role) {
    if ((role.scope !== 'project' && role.scope !== 'user') || reserved(role.name)) return;
    const scoped = role.scope === 'project' ? project : user;
    if (!scoped.has(role.name) || listed.get(role.name) === role) scoped.set(role.name, role);
  }
  for (const role of files) {
    add(role);
    role.otherScopes?.forEach(add);
  }
  return { project, user };
}

/** One immutable host snapshot. Editing includes broken definitions; routing never does. */
export function createRoster(source: AgentsStatePayload | null, _acpChat = false) {
  const files = source?.roles ?? [];
  const byName = resolveRoles(files);
  function acpRoleProblem(role: Role, unavailable = false): MessageKey | undefined {
    if (role.model) {
      if (!reservedModel.test(role.model)) return;
      if (!isAcpRole(role.model) || unavailable) return 'setup.acp.unavailable';
    }
    return undefined;
  }
  // Keep misconfigured roles editable, but do not offer them as delegation targets.
  const roles: Role[] = [];
  let restricted = false;
  for (const role of byName.values()) {
    if (acpRoleProblem(role)) restricted = true;
    else roles.push(role);
  }
  // A broken file can precede a valid definition of the same name. Preserve both lists' insertion order.
  const listed = files.some(file => file.error) ? resolveRoles(files, true) : byName;
  const listedRoles = listed === byName && !restricted ? roles : [...listed.values()];

  function memberError(members: readonly string[]) {
    if (members.length < 2) return 'membersMin';
    if (new Set(members).size !== members.length) return 'membersDuplicate';
    if (members.some(name => !byName.has(name))) return 'missingMember';
    return null;
  }

  function acpTeamProblem(members: readonly string[]): MessageKey | undefined {
    for (const name of members) {
      const role = byName.get(name);
      if (!role) continue;
      const problem = acpRoleProblem(role);
      if (problem) return problem;
    }
    return undefined;
  }

  // Unlike roles, even a broken project team hides the user file. Explicit host flags take precedence.
  const all = source?.teams ?? [];
  const projects = new Set<string>();
  for (const team of all) {
    if (team.scope === 'project' && team.shadowed !== true) projects.add(team.id.toLowerCase());
  }
  const teams: Team[] = [], runnableTeams: Team[] = [];
  const byId = new Map<string, Team>(), runnableById = new Map<string, Team>();
  const teamRows = all.map(team => {
    const key = team.id.toLowerCase();
    const shadowed = typeof team.shadowed === 'boolean' ? team.shadowed : team.scope !== 'project' && projects.has(key);
    if (shadowed) return { team, shadowed, runnable: false };
    teams.push(team);
    if (!byId.has(key)) byId.set(key, team);
    const acpProblem = acpTeamProblem(team.members);
    const runnable = !team.error && !team.missing?.length && !memberError(team.members) && !acpProblem;
    if (runnable) {
      runnableTeams.push(team);
      if (!runnableById.has(team.id)) runnableById.set(team.id, team);
    }
    return { team, shadowed, runnable, acpProblem };
  });

  const roleFiles = scopedFiles(files, listed);
  return {
    source, roles, teams, runnableTeams, teamRows, memberError, acpRoleProblem, acpTeamProblem,
    listedRoles, files: roleFiles,
    toolPresets: source?.toolPresets ?? [],
    /** The role files a change of the preset rewrites. */
    presetRoles: (preset: ToolPreset) => [...roleFiles.user.values(), ...roleFiles.project.values()].filter(role => sameName(role.toolsPreset, preset.name)),
    role: (name?: string) => name === undefined ? undefined : byName.get(name),
    team: (id: string) => byId.get(id.toLowerCase()),
    // Chat tabs carry the exact id of a runnable definition, not a case-insensitive file reference.
    runnableTeam: (id?: string) => id === undefined ? undefined : runnableById.get(id),
  };
}
