import type { ExtensionAPI, ExtensionCommandContext } from '@oh-my-pi/pi-coding-agent';
import fs from 'node:fs';
import path from 'node:path';
import { antigravitySelector, directPath, resolveRole, type RoleInfo } from '../lib/agent-roles.ts';
import { createTeamRound, type TeamRound } from '../lib/team-round.ts';
import { isReadOnlyRequest, registerReviewDispatch } from './permissions.ts';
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

/** Whether a `task` call asks for isolated work, respecting host-isolated (ACP) agents that run in host worktrees. */
export function isolationOf(input: unknown, hostIsolated?: ReadonlySet<string>): { any: boolean; all: boolean; hostHasFlag: boolean } {
  const value = (input && typeof input === 'object' ? input : {}) as { agent?: unknown; isolated?: unknown; tasks?: unknown };
  const top = value.isolated === true;
  if (Array.isArray(value.tasks)) {
    let any = top;
    let allNative = value.tasks.length > 0;
    let hostHasFlag = false;
    for (const task of value.tasks) {
      const item = (task && typeof task === 'object' ? task : {}) as { agent?: unknown; isolated?: unknown };
      const flagged = top || item.isolated === true;
      if (flagged) any = true;
      const agent = typeof item.agent === 'string' ? item.agent.trim() : '';
      if (hostIsolated?.has(agent)) {
        if (flagged) hostHasFlag = true;
      } else if (!flagged) {
        allNative = false;
      }
    }
    return { any, all: allNative, hostHasFlag };
  }
  const agent = typeof value.agent === 'string' ? value.agent.trim() : '';
  const isHost = hostIsolated?.has(agent) === true;
  return { any: top, all: isHost ? true : top, hostHasFlag: isHost && top };
}

const ID_REGEX = /^[a-z0-9-]{2,40}$/;
const INSTANCE_REGEX = /^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$/;
const MAX_TEAM_BYTES = 32 * 1024;
const STRUCTURED_AGENT_MENTION = /@\[agent:([a-z0-9-]{2,40})\]/gi;
const STRIPPED_TAG_BLOCKS = /<(pomp_file_reference|pomp_code_reference|vs_context|pomp_knowledge|pomp_request_files|team_knowledge|pomp_read_only)\b[^>]*>[\s\S]*?<\/\1>/gi;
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
  const cleaned = userMessage ? userMessage.replace(STRIPPED_TAG_BLOCKS, ' ').replace(ATTACHED_PATHS, '') : '';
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

function acpRoleProblem(role: RoleInfo): string | undefined {
  if (process.env.POMP_ACP_WORKERS !== '1')
    return pick('로컬 POMP 엔진에서만 Antigravity 작업을 맡길 수 있어요.', 'Antigravity workers require a supported local POMP engine.');
  if (role.model.length > 200 || !/^antigravity-acp\/[^\s\x00-\x1f\x7f,:@*?[\]{}]+$/.test(role.model))
    return pick(`'${role.name}'에 Antigravity ACP 모델 하나를 선택해 주세요.`, `Select a single Antigravity ACP model for '${role.name}'.`);
}

const PEER_EXCHANGE = 'Use the user’s language. Reply as yourself to this user request, not as the group or its leader. For a greeting, answer briefly; do not invent work. For a substantive discussion, send your own finding or question to a relevant current teammate using team_message and their actual instance ID from IRC Peers. Respond to new findings, not acknowledgements. On agreement, repetition or a delivery limit, finish with your own result; do not restart anyone or work around a limit.';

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
  // The isolation team whose turn is running (docs/architecture.md §8.11): only its member tasks run isolated, and all of them do.
  let activeIsolation: string | null = null;
  let activeRound: TeamRound | undefined;
  let activeAcp: Map<string, string> | undefined;
  pi.on('before_agent_start', (event, ctx) => {
    // The engine also uses the members marker to grant its peer messaging tool.
    if (ctx.agent?.kind === 'sub' && /^\[POMP team (members|pipeline): [a-z0-9,-]+\]$/m.exec(event.prompt)?.[1] === 'members')
      return { systemPrompt: [...event.systemPrompt, `## This turn's POMP team discussion\n${PEER_EXCHANGE}`] };
  });

  pi.on('tool_call', (event, ctx) => {
    try {
      if (ctx?.agent?.kind === 'sub') return;
      if (event.toolName !== 'task') return;
      const input = event.input as Record<string, unknown>;
      const tasks = approvalTasks(input);
      const sessionId = ctx.sessionManager?.getSessionId();
      if (tasks && typeof sessionId === 'string' && sessionId && typeof event.toolCallId === 'string' && event.toolCallId.length <= 200)
        ctx.ui.notify('pomp-task-details:' + Buffer.from(JSON.stringify({ sessionId, toolCallId: event.toolCallId, tasks })).toString('base64'), 'info');
      const hostIsolated = activeAcp?.size ? new Set(activeAcp.keys()) : undefined;
      const isolation = isolationOf(input, hostIsolated);
      if (!activeIsolation && isolation.any)
        return { block: true, reason: 'pomp: isolated task runs are only for teams with isolated work trees. Run the task without `isolated`.' };
      if (activeIsolation && (!isolation.all || isolation.hostHasFlag))
        return { block: true, reason: `pomp: team '${activeIsolation}' uses isolated work trees. Set \`isolated: true\` on native member tasks and omit it on host-isolated ACP tasks.` };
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

  pi.on('before_subagent_spawn', (event, ctx) => {
    // task and eval can override the role model. Check both the role on disk and the expanded selectors
    // before omp resolves them, even outside a team or when the name also belongs to a built-in role.
    const role = resolveRole(event.agent, readVsState()?.solutionRoot ?? process.env.POMP_SOLUTION_ROOT ?? ctx?.cwd);
    const expected = activeAcp?.get(event.agent);
    if (expected || (role && antigravitySelector(role.model)) || event.patterns?.some(antigravitySelector)) {
      // Never let a hidden, changed or undiscovered role fall back to a native agent of the same name.
      if (!role || event.invocationKind !== 'task' || ctx?.agent?.kind !== 'main' ||
          (expected && expected !== role.model) || event.patterns?.length !== 1 || event.patterns[0] !== role.model)
        return { block: true, reason: pick('Antigravity 에이전트의 모델을 확인할 수 없어요.', 'The Antigravity role and task model do not match.') };
      const reason = acpRoleProblem(role);
      if (reason) return { block: true, reason };
    }
    if (!activeMembersOnly) return;
    if (!activeMembersOnly.allowed.has(event.agent)) {
      const allowed = Array.from(activeMembersOnly.allowed);
      return {
        block: true,
        reason: `Agent '${event.agent}' is blocked by ${activeMembersOnly.label} (allowed: ${allowed.length ? allowed.join(', ') : 'none'}).`,
      };
    }
  });

  const clearRestrictions = (): void => {
    activeMembersOnly = null;
    activeIsolation = null;
    activeRound = undefined;
    activeAcp = undefined;
    registerReviewDispatch([]);
  };
  // The restrictions last for the user's whole turn: a run that settles only to continue (a member's result is awaited, a todo
  // reminder, a retry, a compaction) keeps them.
  pi.on('agent_end', (event, ctx) => {
    if (ctx.agent?.kind === 'sub' || (event as { willContinue?: unknown } | undefined)?.willContinue === true) return;
    clearRestrictions();
  });
  for (const name of ['session_start', 'session_switch'] as const)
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
      let userMessage = match[2] ?? '';
      // POMP always puts one marker first: `--new` (start the members) or `--continue role=id,...`; the rest is the user's text as typed.
      let continuation: RegExpExecArray | null = null;
      const fresh = /^--new(?:\s+([\s\S]*))?$/.exec(userMessage);
      if (fresh) userMessage = fresh[1] ?? '';
      else {
        continuation = /^--continue(?:\s+(\S+))?(?:\s+([\s\S]*))?$/.exec(userMessage);
        if (continuation) userMessage = continuation[2] ?? '';
      }

      const solutionRoot = readVsState()?.solutionRoot ?? ctx.cwd;
      const projectTeamFile = path.join(solutionRoot, '.pomp', 'teams', `${teamId}.json`);
      const userAppData = process.env.APPDATA || (process.env.USERPROFILE ? path.join(process.env.USERPROFILE, 'AppData', 'Roaming') : '');
      const userTeamFile = userAppData ? path.join(userAppData, 'Pomp', 'teams', `${teamId}.json`) : undefined;

      let teamFilePath: string | null = null;
      if (fs.existsSync(projectTeamFile)) {
        teamFilePath = projectTeamFile;
      } else if (userTeamFile && fs.existsSync(userTeamFile)) {
        teamFilePath = userTeamFile;
      }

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
        team = JSON.parse(text) as TeamData;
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
      let admittedMembers: string[] | undefined;
      let workspaceId: string | undefined;
      if (sharedIsolation) {
        const marker = fresh && /^--pipeline ([a-f0-9]{32}):([a-z0-9,-]+)(?:\s+([\s\S]*))?$/.exec(userMessage);
        if (process.env.POMP_PIPELINE_WORKSPACE !== '1' || !marker) {
          ctx.ui.notify(pick('격리된 순차 실행은 지원되는 POMP 팀 대화에서 시작해 주세요.', 'Start an isolated pipeline from a supported POMP team conversation.'), 'warning');
          return;
        }
        workspaceId = marker[1]!;
        admittedMembers = marker[2]!.split(',');
        let cursor = 0;
        for (const member of team.members) if (member === admittedMembers[cursor]) cursor++;
        if (cursor !== admittedMembers.length) {
          ctx.ui.notify(pick('팀 구성이 바뀌었어요. 다시 보내 주세요.', 'The team roster changed. Send the request again.'), 'warning');
          return;
        }
        userMessage = marker[3] ?? '';
      }

      const membersInfo: RoleInfo[] = [];
      const acp = new Map<string, string>();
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
        if (antigravitySelector(info.model)) {
          const reason = acpRoleProblem(info);
          if (reason) {
            ctx.ui.notify(reason, 'warning');
            return;
          }
          acp.set(member, info.model);
        }
        membersInfo.push(info);
      }

      const activeMembers = admittedMembers ?? resolveActiveTeamMembers(team.members, mentionOnlyMembers, membersInfo, userMessage);
      if (activeMembers.length === 0) {
        const tags = team.members.map((m) => `@${m}`).join(', ');
        ctx.ui.notify(
          pick(`응답할 팀원이 없어요. @태그로 팀원을 지정해 주세요. (${tags})`, `No team members matched. Tag a member with @ to ask them. (${tags})`),
          'warning',
        );
        return;
      }
      const activeSet = new Set(activeMembers);
      const activeMembersInfo = membersInfo.filter((m) => activeSet.has(m.name));
      const activeAcpMap = new Map<string, string>();
      for (const [k, v] of acp) if (activeSet.has(k)) activeAcpMap.set(k, v);

      const continuingMembers = new Map<string, string>();
      for (const entry of (continuation?.[1] ?? '').split(',')) {
        const parts = entry.split('=');
        if (parts.length !== 2 || !ID_REGEX.test(parts[0]!) || !INSTANCE_REGEX.test(parts[1]!) || !activeSet.has(parts[0]!)) continue;
        // External workers finish with a report, not a revivable omp conversation.
        if (activeAcpMap.has(parts[0]!)) continue;
        continuingMembers.set(parts[0]!, parts[1]!);
        if (continuingMembers.size >= 6) break;
      }

      // `--continue` whose entries were all dropped (malformed, non-members) is an ordinary new run. Isolated members cannot be
      // continued (omp keeps no live copy), so an isolation team always starts new ones.
      const readOnly = isReadOnlyRequest(userMessage);
      const continuing = !readOnly && !isolated && continuation !== null && continuingMembers.size > 0;
      const guidance = mode === 'pipeline' ? 'Complete your stage using the preceding member’s actual handoff when supplied.'
        : mode === 'parallel' ? 'Give your independent answer; coordinate directly where your work overlaps.'
          : 'Discuss substantive proposals with your teammates. Report your own conclusion and any disagreement.';
      const worktree = readOnly ? 'Read only. Return findings; do not make changes or execute commands.' : sharedIsolation
        ? 'All stages work in the same isolated copy, not the original checkout. Read, modify, and test the accumulated file changes from earlier stages as needed for your role. Only the final change set is offered for approval.'
        : isolated ? 'Your changes stay in your isolated work tree for review.'
          : mode === 'pipeline' ? 'Work in the shared checkout with the changes left by previous stages.'
            : 'Before editing shared files, coordinate directly with the other members to prevent conflicts.';

      const briefLines = [
        `<!-- pomp-team:${team.id} -->`,
        `# Team Coordination: ${team.title} (ID: ${team.id})`,
        team.goal?.trim() ? `Goal: ${team.goal}` : '',
        `Execution Mode: ${mode} - ${guidance}`,
        team.instructions ? `Team Instructions: ${team.instructions}` : '',
        `## Team Members`,
        ...activeMembersInfo.map((m) => `- ${m.name} (${m.title}): ${m.job} [Model: ${m.model}]`),
        ...(continuing ? [
          `## Continuing members`,
          ...Array.from(continuingMembers, ([role, id]) => `- ${role} -> agent://${id}`),
        ] : []),
        '## Group conversation',
        worktree,
        `<!-- /pomp-team -->`,
      ].filter(Boolean);

      const brief = briefLines.join('\n\n');
      const context = [`Team: ${team.title}`, team.goal, team.instructions, guidance, worktree,
        'Do not build or test unless your assignment requires it.'].filter(Boolean).join('\n');
      const exchange = mode === 'pipeline' ? 'Use the user’s language. Report your stage results and outstanding work directly. Do not message or wait for peers.'
        : activeAcpMap.size
        ? `Use the user’s language. Reply as yourself, not as the group. For a greeting, answer briefly. Antigravity roles (${[...activeAcpMap.keys()].join(', ')}) return one independent report; do not send them messages or wait for peer replies. Coordinate only with reachable IRC peers if team_message is available; otherwise report any overlap to the lead.`
        : PEER_EXCHANGE;
      const assignment = `[POMP team ${mode === 'pipeline' ? 'pipeline' : 'members'}: ${activeMembers.join(',')}]\n${exchange}\n\nUser request:\n${userMessage || team.goal || team.title}`;
      // Read the native schema: batch/flat and task/steps are user settings. Do not
      // change active tools, override a role model, or call tool implementations directly.
      const params = pi.getAllTools().find(t => t.name === 'task')?.parameters;
      const schema = params?.toJsonSchema?.({ fallback: (ctx: { base: unknown }) => ctx.base }) ?? params;
      const props = schema?.properties;
      const item = props?.tasks?.items?.properties ?? props;
      let pipelineFailure: string | undefined;
      const round = createTeamRound({ members: activeMembers, continuing: continuing ? continuingMembers : new Map(),
        mode, isolated, workspaceId, hostIsolated: isolated && activeAcpMap.size ? new Set(activeAcpMap.keys()) : undefined,
        assignment, context, batch: !!props?.tasks, steps: !!item?.steps,
        warn: roles => {
          const message = pick(`응답을 받지 못한 팀원: ${roles.join(', ')}`, `No member response received: ${roles.join(', ')}`);
          if (mode === 'pipeline') pipelineFailure ??= message;
          else ctx.ui.notify(message, 'warning');
        } });
      activeMembersOnly = team.membersOnly === false ? null : { teamId: team.id, label: `team '${team.id}' (membersOnly)`, allowed: activeSet };
      activeIsolation = isolated ? team.id : null;
      activeRound = round;
      activeAcp = activeAcpMap;
      // Functions never cross an RPC/JSON boundary. A validated command, not transcript
      // text or a member wake, owns the route. An incompatible engine must not answer solo.
      let ready = false;
      pi.events.emit('pomp:team-round', { sessionId: ctx.sessionManager.getSessionId(), members: Math.max(2, activeMembers.length),
        sharedIsolation, workspaceId,
        route: (...args: Parameters<typeof round.next>) => {
          if (activeRound !== round) return;
          const calls = round.next(...args);
          // [] means a successful terminal stop to the SDK. Never use it for a failed stage.
          if (pipelineFailure) throw new Error(pipelineFailure);
          if (readOnly) registerReviewDispatch(calls);
          return calls;
        },
        ready: (workspaceSupported?: boolean) => { ready = !sharedIsolation || workspaceSupported === true; } });
      if (!ready) {
        clearRestrictions();
        ctx.ui.notify(pick('팀 대화를 시작할 수 없습니다. 팀 라우팅을 지원하는 POMP 엔진이 필요합니다.', 'Team dispatch unavailable: this engine does not support team routing.'), 'warning');
        return;
      }
      void Promise.resolve(pi.sendUserMessage(userMessage ? `${brief}\n\n${userMessage}` : brief)).catch(error => {
        if (activeRound === round) clearRestrictions();
        ctx.ui.notify(`Team message was not delivered: ${String(error)}`, 'warning');
      });
    },
  });
  pi.registerCommand('pomp-team', teamCommand(false));
  pi.registerCommand('pomp-team-pipeline', teamCommand(true));
}
