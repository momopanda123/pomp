import type { ExtensionAPI, ExtensionCommandContext } from '@oh-my-pi/pi-coding-agent';
import fs from 'node:fs';
import path from 'node:path';
import { antigravitySelector, directPath, resolveRole, type RoleInfo } from '../lib/agent-roles.ts';
import { syncHostTools } from '../lib/mode-tools.ts';
import { allowHostTeamReview, isReadOnlyRequest, revokeHostTeamReview } from './permissions.ts';
import { planCardNeeded } from './questions.ts';
import { isPompHost, pick, readVsState } from '../lib/vs-state.ts';

// Teams (docs/architecture.md §8.2): /pomp-team and membersOnly.

interface TeamData {
  id: string;
  title: string;
  goal: string;
  members: string[];
  mentionOnlyMembers?: string[];
  mode?: 'lead' | 'parallel' | 'pipeline';
  instructions?: string;
  membersOnly?: boolean;
  /** Work outside the original checkout (docs/architecture.md §8.11). */
  isolation?: boolean;
}

const ID_REGEX = /^[a-z0-9-]{2,40}$/;
const MAX_TEAM_BYTES = 32 * 1024;
const STRUCTURED_AGENT_MENTION = /@\[agent:([a-z0-9-]{2,40})\]/gi;
const STRUCTURED_TEAM_MENTION = /@\[team:([a-z0-9-]{2,40})\]/gi;
const STRIPPED_TAG_BLOCKS = /<(pomp_file_reference|pomp_code_reference|vs_context|pomp_knowledge|pomp_request_files|team_knowledge|pomp_read_only|pomp_stopped_reply)\b[^>]*>[\s\S]*?<\/\1>/gi;
const ATTACHED_PATHS = /^\s*Attached workspace references, highest priority first\. [^\r\n]*\r?\n(?:- [^\r\n]+(?:\r?\n|$))+/u;
const KOREAN_PARTICLE_STARTS = new Set(['은', '는', '이', '가', '을', '를', '에', '한', '께', '야', '아', '님', '와', '과', '도', '만', '로', '으']);

function isAsciiMentionChar(code: number): boolean {
  return (code >= 48 && code <= 57) || (code >= 65 && code <= 90) || (code >= 97 && code <= 122) || code === 95 || code === 45;
}

function containsPlainMention(text: string, handle: string): boolean {
  if (!text || !handle) return false;
  const lowerText = text.toLowerCase();
  const lowerHandle = handle.toLowerCase();
  const lastCode = lowerHandle.charCodeAt(lowerHandle.length - 1);
  let idx = 0;
  while ((idx = lowerText.indexOf('@', idx)) >= 0) {
    const start = idx + 1;
    if (lowerText.startsWith(lowerHandle, start)) {
      const prevCode = idx > 0 ? lowerText.charCodeAt(idx - 1) : 0;
      const leftOk = idx === 0 || (!isAsciiMentionChar(prevCode) && prevCode !== 46);
      const end = start + lowerHandle.length;
      let rightOk = true;
      if (end < lowerText.length) {
        const nextCode = lowerText.charCodeAt(end);
        const nextChar = text[end]!;
        if (isAsciiMentionChar(nextCode)) rightOk = false;
        else if (lastCode > 0x7f && /[\p{L}\p{N}]/u.test(nextChar) && !KOREAN_PARTICLE_STARTS.has(nextChar)) rightOk = false;
      }
      if (leftOk && rightOk) return true;
    }
    idx = start;
  }
  return false;
}

export function resolveActiveTeamMembers(
  members: readonly string[],
  mentionOnlyMembers: readonly string[] | undefined,
  membersInfo: readonly Pick<RoleInfo, 'name' | 'title'>[],
  userMessage: string,
): string[] {
  if (!mentionOnlyMembers?.length) return [...members];
  const mentionOnly = new Set(mentionOnlyMembers.map((m) => m.toLowerCase()));
  const cleaned = typedText(userMessage);
  const mentioned = new Set<string>();
  for (const match of cleaned.matchAll(STRUCTURED_AGENT_MENTION)) {
    if (match[1]) mentioned.add(match[1].toLowerCase());
  }
  const titles = new Map<string, string>();
  for (const info of membersInfo) {
    if (info.title?.trim()) titles.set(info.name.toLowerCase(), info.title.trim());
  }
  for (const member of members) {
    const key = member.toLowerCase();
    if (!mentionOnly.has(key) || mentioned.has(key)) continue;
    if (containsPlainMention(cleaned, member)) {
      mentioned.add(key);
      continue;
    }
    const title = titles.get(key);
    if (title && title.toLowerCase() !== key && containsPlainMention(cleaned, title)) {
      mentioned.add(key);
    }
  }
  return members.filter((member) => {
    const key = member.toLowerCase();
    return !mentionOnly.has(key) || mentioned.has(key);
  });
}

/** The message without what POMP attached to it: only the user's own words name anyone. */
export function typedText(message: string): string {
  return message ? message.replace(STRIPPED_TAG_BLOCKS, ' ').replace(ATTACHED_PATHS, '') : '';
}

function findTeamFile(teamId: string, solutionRoot: string): string | undefined {
  const userAppData = process.env.APPDATA || (process.env.USERPROFILE ? path.join(process.env.USERPROFILE, 'AppData', 'Roaming') : '');
  return [path.join(solutionRoot, '.pomp', 'teams', `${teamId}.json`),
    ...(userAppData ? [path.join(userAppData, 'Pomp', 'teams', `${teamId}.json`)] : [])].find(file => fs.existsSync(file));
}

function teamLists(teamId: string, agent: string, solutionRoot: string): boolean {
  const file = findTeamFile(teamId, solutionRoot);
  if (!file || !directPath(file)) return false;
  try {
    if (fs.statSync(file).size > MAX_TEAM_BYTES) return false;
    const team = JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, '')) as Partial<TeamData> | null;
    return team?.id === teamId && Array.isArray(team.members) && team.members.includes(agent) && !team.mentionOnlyMembers?.includes(agent);
  } catch {
    return false;
  }
}

/** Whether the user's words ask for this agent: its `@[agent:…]` or typed @name or @title, or an `@[team:…]` it always works in. */
export function namesAgent(message: string, agent: string, solutionRoot: string): boolean {
  const title = resolveRole(agent, solutionRoot)?.title;
  if (resolveActiveTeamMembers([agent], [agent], title ? [{ name: agent, title }] : [], message).length) return true;
  return [...typedText(message).matchAll(STRUCTURED_TEAM_MENTION)].some(match => teamLists(match[1]!.toLowerCase(), agent, solutionRoot));
}

export function approvalTasks(input: unknown): { agent: string; task: string }[] | undefined {
  if (!input || typeof input !== 'object') return undefined;
  const value = input as { agent?: unknown; task?: unknown; tasks?: unknown };
  const items = Array.isArray(value.tasks) ? value.tasks : [value];
  if (items.length === 0) return undefined;
  const result: { agent: string; task: string }[] = [];
  for (const item of items) {
    if (!item || typeof item !== 'object') return undefined;
    const task = item as { agent?: unknown; task?: unknown; steps?: unknown };
    const assignment = task.task ?? (Array.isArray(task.steps) && task.steps.every(s => typeof s === 'string') ? task.steps.join('\n') : undefined);
    // An omitted agent is resolved by engine settings unavailable here: do not guess a display assignment.
    if (typeof task.agent !== 'string' || !task.agent.trim() || task.agent.length > 128 || /[\x00-\x1f]/.test(task.agent) ||
        typeof assignment !== 'string' || assignment.length > 8000 || assignment.includes('\0')) return undefined;
    result.push({ agent: task.agent.trim(), task: assignment });
  }
  return result;
}

export default function teams(pi: ExtensionAPI): void {
  if (!isPompHost()) return;

  // Which agents the main agent may spawn until its turn ends: a team's members (membersOnly). A message to one agent is not relayed
  // through this conversation: the host delivers it to that agent's own conversation tab (docs/architecture.md §8.3).
  let activeMembersOnly: { teamId: string; label: string; allowed: Set<string> } | null = null;
  // The team whose turn is running: the host's `run_team` tool, which dispatches the members, is callable.
  let activeTeam: TeamData | undefined;
  pi.on('before_agent_start', async (_event, ctx) => {
    if (ctx.agent?.kind === 'main') await syncHostTools(pi, ['run_team'], activeTeam !== undefined, planCardNeeded());
  });

  pi.on('tool_call', (event, ctx) => {
    try {
      if (ctx?.agent?.kind === 'sub') return;
      if (event.toolName !== 'task') return;
      if (activeTeam) return { block: true, reason: 'Use run_team to dispatch the selected team.' };
      const input = event.input as Record<string, unknown>;
      const tasks = approvalTasks(input);
      const sessionId = ctx.sessionManager?.getSessionId();
      if (tasks && typeof sessionId === 'string' && sessionId && typeof event.toolCallId === 'string' && event.toolCallId.length <= 200)
        ctx.ui.notify('pomp-task-details:' + Buffer.from(JSON.stringify({ sessionId, toolCallId: event.toolCallId, tasks })).toString('base64'), 'info');
      if (input.isolated === true || Array.isArray(input.tasks) && input.tasks.some(task => task?.isolated === true))
        return { block: true, reason: 'pomp: isolated task runs are only for teams with isolated work trees. Run the task without `isolated`.' };
    } catch {
      // omp treats a throwing handler as a block for every tool: this guard only ever blocks on purpose.
      return undefined;
    }
  });

  pi.on('tool_result', (event, ctx) => {
    if (event.toolName !== 'task' || ctx?.agent?.kind === 'sub') return;
    const sessionId = ctx.sessionManager?.getSessionId();
    if (typeof sessionId === 'string' && typeof event.toolCallId === 'string')
      ctx.ui.notify('pomp-task-details:' + Buffer.from(JSON.stringify({ sessionId, toolCallId: event.toolCallId, ended: true })).toString('base64'), 'info');
  });

  pi.on('before_subagent_spawn', event => {
    if (activeMembersOnly && !activeMembersOnly.allowed.has(event.agent)) {
      const allowed = Array.from(activeMembersOnly.allowed);
      return {
        block: true,
        reason: `Agent '${event.agent}' is blocked by ${activeMembersOnly.label} (allowed: ${allowed.length ? allowed.join(', ') : 'none'}).`,
      };
    }
    if (activeTeam) return { block: true, reason: 'Use run_team to dispatch the selected team.' };
  });

  const clearRestrictions = (): void => {
    activeMembersOnly = null;
    activeTeam = undefined;
    revokeHostTeamReview();
  };
  // The restrictions last for the user's whole turn: a run that settles only to continue (a member's result is awaited, a todo
  // reminder, a retry, a compaction) keeps them.
  pi.on('agent_end', (event, ctx) => {
    if (ctx.agent?.kind === 'sub' || (event as { willContinue?: unknown } | undefined)?.willContinue === true) return;
    clearRestrictions();
  });
  for (const name of ['session_start', 'session_switch', 'session_clear', 'session_branch'] as const)
    pi.on(name, (_event, ctx) => { if (ctx?.agent?.kind !== 'sub') clearRestrictions(); });

  const teamCommand = (pipelineCommand: boolean) => ({
    description: pipelineCommand ? 'Dispatch a POMP team in one isolated worktree' : 'Execute a team dispatch with coordinated instructions',
    handler: async (args: string, ctx: ExtensionCommandContext) => {
      if (ctx.agent?.kind !== 'main' || !ctx.isIdle()) {
        ctx.ui.notify('Team messages must start in an idle group conversation.', 'warning');
        return;
      }
      const match = /^\s*([a-z0-9-]{2,40})(?:\s+([\s\S]*))?$/.exec(args);
      if (!match) {
        ctx.ui.notify('Team ID or message is missing.', 'warning');
        return;
      }

      const teamId = match[1]!;
      // Only the text after the routing marker belongs to the user. The host supplies each member's own history.
      const userMessage = (match[2] ?? '').replace(/^--(?:new|continue(?:\s+\S+)?)(?:\s+|$)/, '');

      const solutionRoot = readVsState()?.solutionRoot ?? process.env.POMP_SOLUTION_ROOT ?? ctx.cwd;
      const teamFilePath = findTeamFile(teamId, solutionRoot);
      if (!teamFilePath) {
        ctx.ui.notify(`Team not found: ${teamId}`, 'warning');
        return;
      }

      if (!directPath(teamFilePath)) {
        ctx.ui.notify(`Team file traverses a symlink: ${teamId}`, 'warning');
        return;
      }

      let team: TeamData;
      try {
        const stat = fs.statSync(teamFilePath);
        if (stat.size > MAX_TEAM_BYTES) {
          ctx.ui.notify(`Team file is too large: ${teamId}`, 'warning');
          return;
        }
        const text = fs.readFileSync(teamFilePath, 'utf8');
        team = JSON.parse(text.replace(/^\uFEFF/, '')) as TeamData;
      } catch (err) {
        ctx.ui.notify(`Failed to read team file: ${String(err)}`, 'warning');
        return;
      }

      if (team === null || typeof team !== 'object' || team.id !== teamId) {
        ctx.ui.notify(`Invalid team format or ID in ${teamId}`, 'warning');
        return;
      }
      if (team.id === 'main' || team.id === 'sub') {
        ctx.ui.notify(`Reserved team ID '${team.id}' cannot be run`, 'warning');
        return;
      }
      if (typeof team.title !== 'string' || !team.title || team.title.length > 40) {
        ctx.ui.notify(`Team title is invalid`, 'warning');
        return;
      }
      // The goal is optional, as in POMP's team editor (AgentRoster: at most 400 characters); an empty one adds no line to the brief.
      if (team.goal !== undefined && (typeof team.goal !== 'string' || team.goal.length > 400)) {
        ctx.ui.notify(`Team goal is invalid`, 'warning');
        return;
      }
      if (team.instructions !== undefined && (typeof team.instructions !== 'string' || team.instructions.length > 8000)) {
        ctx.ui.notify(`Team instructions are too long`, 'warning');
        return;
      }
      if (!Array.isArray(team.members) || team.members.length < 2) {
        ctx.ui.notify(`Team member count is invalid`, 'warning');
        return;
      }
      const uniqueMembers = new Set(team.members);
      if (uniqueMembers.size !== team.members.length) {
        ctx.ui.notify(`Team has duplicate members`, 'warning');
        return;
      }
      if (team.isolation !== undefined && typeof team.isolation !== 'boolean') {
        ctx.ui.notify(`Team isolation value is invalid`, 'warning');
        return;
      }
      const mentionOnlyMembers: string[] = [];
      if (team.mentionOnlyMembers !== undefined) {
        if (!Array.isArray(team.mentionOnlyMembers) || !team.mentionOnlyMembers.every((m) => typeof m === 'string')) {
          ctx.ui.notify(`Team mentionOnlyMembers value is invalid`, 'warning');
          return;
        }
        for (const m of team.mentionOnlyMembers) {
          if (uniqueMembers.has(m) && !mentionOnlyMembers.includes(m)) mentionOnlyMembers.push(m);
        }
      }
      const isolated = team.isolation === true;
      const mode = team.mode === 'parallel' || team.mode === 'pipeline' ? team.mode : 'lead';
      const sharedIsolation = isolated && mode === 'pipeline';
      if (pipelineCommand !== sharedIsolation) {
        ctx.ui.notify(pick('팀 설정이 바뀌었거나 현재 실행 방식을 사용할 수 없어요.', 'Team settings changed or this dispatch mode is unavailable.'), 'warning');
        return;
      }

      const membersInfo: RoleInfo[] = [];
      for (const member of team.members) {
        if (typeof member !== 'string' || !ID_REGEX.test(member)) {
          ctx.ui.notify(`Invalid member name: ${member}`, 'warning');
          return;
        }
        const info = resolveRole(member, solutionRoot);
        if (!info) {
          ctx.ui.notify(`Team member role not found: ${member}`, 'warning');
          return;
        }
        // The host runs these members over ACP, with exactly one model.
        if (antigravitySelector(info.model) && (info.model.length > 200 || !/^antigravity-acp\/[^\s\x00-\x1f\x7f,:@*?[\]{}]+$/.test(info.model))) {
          ctx.ui.notify(pick("'{0}'에 Antigravity ACP 모델 하나를 선택해 주세요.", "Select a single Antigravity ACP model for '{0}'.", info.name), 'warning');
          return;
        }
        membersInfo.push(info);
      }

      const activeMembers = resolveActiveTeamMembers(team.members, mentionOnlyMembers, membersInfo, userMessage);
      if (activeMembers.length === 0) {
        const tags = team.members.map((m) => `@${m}`).join(', ');
        ctx.ui.notify(
          pick("응답할 팀원이 없어요. @태그로 팀원을 지정해 주세요. ({0})", "No team members matched. Tag a member with @ to ask them. ({0})", tags),
          'warning',
        );
        return;
      }
      const activeSet = new Set(activeMembers);
      const activeMembersInfo = membersInfo.filter((m) => activeSet.has(m.name));

      if (!pi.getAllTools().some(t => t.name === 'run_team')) {
        ctx.ui.notify(pick('팀 대화를 시작할 수 없습니다. 팀 라우팅을 지원하는 POMP 엔진이 필요합니다.', 'Team dispatch unavailable: this engine does not support team routing.'), 'warning');
        return;
      }

      const readOnly = isReadOnlyRequest(userMessage);
      const guidance = mode === 'pipeline' ? 'Complete your stage using the preceding member’s actual handoff when supplied.'
        : mode === 'parallel' ? 'Give your independent answer; coordinate directly where your work overlaps.'
          : 'Discuss substantive proposals with your teammates. Report your own conclusion and any disagreement.';
      const worktree = readOnly ? 'Read only. Return findings; do not make changes or execute commands.' : sharedIsolation
        ? 'All stages work in the same isolated copy, not the original checkout. Read, modify, and test the accumulated file changes from earlier stages as needed for your role. Only the final change set is offered for approval.'
        : isolated ? 'Your changes stay in your isolated work tree for review.'
          : mode === 'pipeline' ? 'Work in the shared checkout with the changes left by previous stages.'
            : 'Before editing shared files, coordinate directly with the other members to prevent conflicts.';

      activeMembersOnly = team.membersOnly === false ? null : { teamId: team.id, label: `team '${team.id}' (membersOnly)`, allowed: activeSet };
      activeTeam = team;
      // Keeps Ultra's workers off for this turn (delegation.ts).
      pi.events.emit('pomp:team-round', { sessionId: ctx.sessionManager.getSessionId() });
      if (readOnly) allowHostTeamReview();
      // The host shows only what follows the closing marker as the user's message, so every instruction stays inside the brief.
      const brief = [
        `<!-- pomp-team:${team.id} -->`,
        `# Team Coordination: ${team.title} (ID: ${team.id})`,
        team.goal?.trim() ? `Goal: ${team.goal}` : '',
        `Execution Mode: ${mode} - ${guidance}`,
        team.instructions ? `Team Instructions: ${team.instructions}` : '',
        `## Team Members`,
        ...activeMembersInfo.map((m) => `- ${m.name} (${m.title}): ${m.job} [Model: ${m.model}]`),
        '## Group conversation',
        worktree,
        `Call the \`run_team\` host tool now with {} to dispatch the selected team (${team.title}) on the user request, then present the returned reports clearly in the user's language without redoing their work.`,
        `<!-- /pomp-team -->`,
      ].filter(Boolean).join('\n\n');
      void Promise.resolve(pi.sendUserMessage(userMessage ? `${brief}\n\n${userMessage}` : brief)).catch(error => {
        if (activeTeam === team) {
          clearRestrictions();
          pi.events.emit('pomp:team-round-failed', {});
        }
        ctx.ui.notify(`Team message was not delivered: ${String(error)}`, 'warning');
      });
    },
  });
  pi.registerCommand('pomp-team', teamCommand(false));
  pi.registerCommand('pomp-team-pipeline', teamCommand(true));
}
