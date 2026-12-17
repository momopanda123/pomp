import { randomUUID } from 'node:crypto';

// The SDK calls this planner only for the owning main session. It executes the returned calls
// through the ordinary agent loop. A tool invocation is NOT evidence that a member was reached.
type Call = { id: string; name: 'task' | 'write' | 'wait'; arguments: Record<string, unknown> };
type Member = { role: string; id?: string; report?: string; failed?: boolean };
type Live = (id: string) => { role: string; busy: boolean } | undefined;
interface Message {
  role: string; toolCallId?: string; toolName?: string; customType?: string; isError?: boolean;
  content?: string | { type: string; text?: string }[];
  details?: {
    progress?: { agent: string; id: string; status: string }[] | boolean;
    results?: { agent: string; id: string; exitCode: number; output: string; aborted?: boolean; error?: string }[];
    message?: string | { receipts?: { to: string; outcome: string }[] };
    from?: string; interrupted?: boolean;
    jobs?: { id?: string; agentUrlId?: string; agentId?: string; jobId?: string; type?: string; status?: string; resultText?: string }[];
  };
}
const textOf = (m: Message): string => typeof m.content === 'string' ? m.content : m.content?.filter(c => c.type === 'text').map(c => c.text).join('\n') ?? '';
export interface TeamPlan {
  members: string[]; continuing: Map<string, string>; mode: 'lead' | 'parallel' | 'pipeline';
  isolated: boolean; workspaceId?: string; hostIsolated?: ReadonlySet<string>; context: string; assignment: string; batch: boolean; steps: boolean;
  warn: (roles: string[]) => void;
}
export interface TeamRound { next(messages: readonly Message[], live: Live): Call[] }

// Native pushes carry bodies in the notice, not details.jobs. Never hand the next
// pipeline stage another job's text or a successful receipt as its predecessor's reply.
function pushedBody(m: Message, index: number): string | undefined {
  const jobs = m.details?.jobs;
  if (!jobs?.[index]?.jobId) return;
  const notice = textOf(m);
  if (!notice.startsWith('<system-notice>\n') || !notice.endsWith('\n</system-notice>')) return;
  const body = notice.slice(0, -'\n</system-notice>'.length);
  if (jobs.length === 1) {
    const prefix = `<system-notice>\nBackground job ${jobs[index]!.jobId} has completed.`;
    const header = 'Resume your work using the result below.\n';
    const result = body.slice(prefix.length).trimStart();
    return body.startsWith(prefix) && result.startsWith(header) ? result.slice(header.length).trim() : undefined;
  }
  const boundary = (i: number) => {
    const prefix = `\n── Job ${jobs[i]!.jobId} `;
    const pos = body.indexOf(prefix);
    return pos === body.lastIndexOf(prefix) ? pos : -1;
  };
  const pos = boundary(index), end = index + 1 < jobs.length ? boundary(index + 1) : body.length;
  const line = body.indexOf('\n', pos + 1);
  if (pos >= 0 && line >= 0 && end > line && body.slice(pos, line).endsWith(' ──')) return body.slice(line + 1, end).trim();
}

export function createTeamRound(plan: TeamPlan): TeamRound {
  const nonce = randomUUID().replace(/-/g, '');
  const members: Member[] = plan.members.map(role => ({ role }));
  const pending = new Map<string, { call: Call; members: Member[] }>();
  let offset = -1, next = 0, sequence = 0, waits = 0, stopped = false;
  const call = (name: Call['name'], args: Call['arguments'], group: Member[]): Call => {
    const id = plan.workspaceId && name === 'task' ? `pomp-pipeline-${plan.workspaceId}-${randomUUID()}` : `pt${nonce}${++sequence}`;
    const c = { id, name, arguments: args };
    pending.set(c.id, { call: c, members: group });
    return c;
  };
  const fail = (group: Member[]) => {
    const missing = group.filter(m => !m.failed && !m.report);
    if (!missing.length) return;
    for (const m of missing) m.failed = true;
    plan.warn(missing.map(m => m.role));
  };
  function observe(m: Message) {
    const receipt = m.role === 'toolResult' && m.toolCallId ? pending.get(m.toolCallId) : undefined;
    const d = m.details;
    if (receipt) {
      pending.delete(receipt.call.id);
      if (m.isError || m.toolName !== receipt.call.name) {
        fail(receipt.members);
        if (receipt.call.name === 'wait') stopped = true;
        return;
      }
      if (m.toolName === 'task') {
        for (const member of receipt.members) {
          const result = d?.results?.find(r => r.agent === member.role);
          const progress = Array.isArray(d?.progress) ? d.progress.find(r => r.agent === member.role) : undefined;
          if (result?.exitCode === 0 && !result.aborted && !result.error && result.output?.trim()) { member.id = result.id; member.report = result.output; }
          else if (!result && progress?.id && ['running', 'pending', 'completed'].includes(progress.status)) member.id = progress.id;
          else fail([member]);
        }
      } else if (m.toolName === 'write') {
        const member = receipt.members[0]!;
        const delivery = typeof d?.message === 'object' && d.message?.receipts?.find(r => r.to === member.id);
        if (!delivery || !['injected', 'woken', 'revived'].includes(delivery.outcome)) fail([member]);
      }
    }
  }
  function observeReports(m: Message) {
    const d = m.details;
    // A peer can post a finding while its worktree still has active writers. Only a
    // terminal task result can hand off the shared filesystem to the next stage.
    if (!plan.workspaceId && m.role === 'custom' && m.customType === 'irc:incoming' && typeof d?.message === 'string' && d.progress !== true) {
      const member = members.find(r => r.id === d.from && !r.failed);
      if (member && d.message.trim()) member.report = d.message;
    }
    if ((m.role === 'custom' && m.customType === 'async-result') || (m.role === 'toolResult' && m.toolName === 'wait')) {
      for (const [index, job] of (d?.jobs ?? []).entries()) {
        const id = job.agentUrlId ?? job.agentId ?? job.jobId ?? job.id;
        const member = members.find(r => r.id && r.id === id && !r.failed);
        if (!member || job.type !== 'task') continue;
        if (job.status === 'completed') {
          const body = job.resultText || (m.role === 'custom' ? pushedBody(m, index) : undefined);
          if (body?.trim() && !body.startsWith('Wake turn produced no output.') && !body.startsWith(`Wake turn completed; ${id} sent a message`))
            member.report = body;
        } else if (job.status === 'failed' || job.status === 'cancelled') fail([member]);
      }
    }
  }
  return {
    next(messages: readonly Message[], live: Live): Call[] {
      if (stopped) return [];
      if (offset < 0) offset = messages.length;
      // Consume receipts before reports: a very fast async completion can precede the task
      // receipt that assigns its actual instance ID. Never consult messages from older rounds.
      for (let i = offset; i < messages.length; i++) observe(messages[i]!);
      for (let i = offset; i < messages.length; i++) observeReports(messages[i]!);
      // A report can accompany an interrupted or just-settled wait in the same step.
      for (let i = offset; i < messages.length; i++) {
        const m = messages[i]!;
        if (m.role === 'toolResult' && m.toolName === 'wait' && m.toolCallId?.startsWith(`pt${nonce}`) &&
            !m.details?.interrupted && textOf(m).startsWith('Nothing to wait for:'))
          fail(members.slice(0, next));
      }
      offset = messages.length;
      // A dropped/invalid tool call may never fire tool_call/tool_result hooks. No retry,
      // particularly after denial. Missing a wait result likewise must not spin.
      for (const entry of pending.values()) { fail(entry.members); if (entry.call.name === 'wait') stopped = true; }
      pending.clear();
      const unresolved = members.slice(0, next).filter(m => !m.failed && !m.report);
      if (unresolved.length && !stopped && waits++ < 8 * members.length + 12) return [call('wait', {}, unresolved)];
      if (unresolved.length) fail(unresolved);
      if (stopped || next === members.length) return [];
      if (plan.mode === 'pipeline' && next && !members[next - 1]!.report) { fail(members.slice(next)); stopped = true; return []; }
      const handoff = next && plan.mode === 'pipeline' ? `\n\nPrevious stage (${members[next - 1]!.role}):\n${members[next - 1]!.report}` : '';
      const group = members.slice(next, plan.mode === 'pipeline' ? next + 1 : undefined);
      next += group.length;
      const calls: Call[] = [], fresh: Member[] = [];
      const targets = new Map<Member, string>();
      for (const member of group) {
        const id = plan.continuing.get(member.role);
        if (id && live(id)?.role === member.role) { member.id = id; targets.set(member, id); }
        else {
          const stem = member.role.replace(/(^|-)([a-z])/g, (_, _dash, ch: string) => ch.toUpperCase()).replace(/[^A-Za-z0-9]/g, '').slice(0, 14);
          targets.set(member, `Team${stem}${nonce.slice(0, 8)}N${members.indexOf(member) + 1}`);
        }
      }
      const instructions = plan.mode === 'pipeline' ? `${plan.assignment}${handoff}`
        : `${plan.assignment}\n\nCurrent stage roster (use only matching IRC Peers): ${[...targets].map(([m, id]) => `${m.role}: ${id}`).join(', ')}.`;
      for (const member of group) {
        if (member.id) {
          calls.push(call('write', { path: `agent://${member.id}`, content: `${plan.context}\n\n${instructions}` }, [member]));
        } else fresh.push(member);
      }
      const tasks = fresh.map(m => {
        const assignment = `${plan.batch ? '' : plan.context + '\n\n'}${instructions}`;
        const itemIsolated = plan.isolated && !plan.hostIsolated?.has(m.role);
        return { agent: m.role, name: targets.get(m), ...(plan.steps ? { steps: [assignment] } : { task: assignment }),
          solutionSpace: 'Respond to the user from your assigned role.', ...(itemIsolated ? { isolated: true } : {}) };
      });
      if (tasks.length && plan.batch) calls.unshift(call('task', { context: plan.context, tasks }, fresh));
      else tasks.forEach((task, i) => calls.push(call('task', task, [fresh[i]!])));
      return calls;
    },
  };
}
