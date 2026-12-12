/**
 * Dev-only Work tab data (`?work=1`, `?work=many` for thousands of tasks): conversation plans, isolated results and problems.
 */
import type { AgentPlanPhase, HostToUi, IsolationResult, UiToHost, WorkspaceProblem } from '../protocol';

type Post = <K extends keyof HostToUi>(type: K, payload: HostToUi[K]) => void;

export function createMockWork(post: Post, root: string, session: () => string, onPlanChanged: () => void, liveSessions: () => readonly string[]) {
  const mode = new URLSearchParams(window.location.search).get('work') ?? '';
  const many = mode === 'many';
  const enabled = mode === '1' || many;
  const ko = !new URLSearchParams(window.location.search).get('locale')?.startsWith('en');
  let initialPlan: AgentPlanPhase[] = enabled ? [
    { name: ko ? '할인 규칙 정리' : 'Discount rules', tasks: [
      { content: ko ? '주문 할인 규칙 정리' : 'Collect the order discount rules', status: 'completed' },
      { content: ko ? '할인 계산 테스트 작성' : 'Write discount calculation tests', status: 'completed' },
      { content: ko ? 'CalculateTotal 수정' : 'Fix CalculateTotal', status: 'in_progress' },
    ] },
    { name: ko ? '확인' : 'Verify', tasks: [
      { content: ko ? '회원 할인 경계값 처리' : 'Member discount boundaries', status: 'pending' },
      { content: ko ? '빌드와 테스트 실행' : 'Build and run the tests', status: 'pending' },
    ] },
  ] : [];
  if (many) initialPlan = Array.from({ length: 12 }, (_, p) => ({ name: (ko ? '단계 ' : 'Phase ') + (p + 1), tasks: Array.from({ length: 250 }, (_, t) => ({
    content: (ko ? '작업 ' : 'Task ') + (p * 250 + t + 1) + (t % 7 === 0 ? (ko ? ' 테스트 보강' : ' strengthen tests') : ''), status: p < 4 ? 'completed' : p === 4 && t < 30 ? 'in_progress' : 'pending' })) }));
  const plans = new Map<string, { phases: AgentPlanPhase[]; revision: number; running: boolean }>();
  const planFor = (id: string) => {
    let value = plans.get(id);
    if (!value) {
      value = { phases: plans.size === 0 ? initialPlan : [], revision: 1, running: false };
      plans.set(id, value);
    }
    return value;
  };
  const planInfo = (id = session()) => {
    const { phases: plan, revision: planRevision } = planFor(id);
    const tasks = plan.flatMap(phase => phase.tasks); let left = 200;
    const first = plan.slice(0, 20).map(phase => { const taken = phase.tasks.slice(0, Math.max(0, left)); left -= taken.length; return { name: phase.name, tasks: taken }; }).filter(phase => phase.tasks.length);
    return { todoPhases: first, planTruncated: tasks.length > 200, planTaskCount: tasks.length, planOpenCount: tasks.filter(task => !['completed', 'abandoned'].includes(task.status)).length, planRevision: tasks.length ? 'r' + planRevision : undefined };
  };
  let isolation: IsolationResult[] = enabled ? [{
    id: 'iso-1', root, agent: ko ? '구현자' : 'implementer', job: 'job-1', status: 'pending', message: '', createdAt: new Date(Date.now() - 600_000).toISOString(),
    patchPath: `${root}\\.pomp\\isolation\\iso-1.patch`,
    files: [{ path: 'Models/Order.cs', kind: 'modify', added: 6, removed: 2 }, { path: 'Models/Coupon.cs', kind: 'create', added: 40, removed: 0 }],
  }] : [];
  let problems: WorkspaceProblem[] = enabled ? [
    { id: 'p1', source: 'compiler', severity: 'error', code: 'CS0103', message: ko ? "'discount' 이름이 현재 컨텍스트에 없습니다." : "The name 'discount' does not exist in the current context", path: `${root}\\Services\\OrderService.cs`, line: 31 },
    { id: 'p2', source: 'compiler', severity: 'warning', code: 'CS0168', message: ko ? "'unusedProbe' 변수가 선언되었지만 사용되지 않았습니다." : "The variable 'unusedProbe' is declared but never used", path: `${root}\\Services\\OrderService.cs`, line: 22 },
    { id: 'p3', source: 'compiler', severity: 'warning', code: 'CA1822', message: ko ? '멤버를 static으로 표시하세요.' : 'Mark members as static', path: `${root}\\Models\\Order.cs`, line: 12 },
    { id: 'p4', source: 'agent', severity: 'warning', code: 'review', message: ko ? '회원 할인이 대량 할인 전에 적용됩니다. 대량 할인 기준(수량 10개 이상)은 할인 전 금액으로 판단해야 하는데, 지금은 회원 할인을 먼저 빼고 남은 금액으로 판단해서 경계 근처 주문이 대량 할인을 받지 못합니다.' : 'The member discount is applied before the bulk discount. The bulk threshold (10 or more) must be judged on the amount before discounts; now the member discount is taken first, so orders near the threshold miss the bulk discount.', path: `${root}\\Services\\OrderService.cs`, line: 40,
      evidence: 'var total = order.Subtotal;\nif (order.Customer.IsMember) total -= total * MemberRate;\nif (total >= BulkThreshold) total -= total * BulkRate;', reporter: 'reviewer-strict' },
    { id: 'p5', source: 'agent', severity: 'warning', code: 'agent-review', message: ko ? '주문이 비어 있을 때 할인 계산이 0으로 나눕니다.' : 'The discount divides by zero for an empty order.', path: `${root}\\Services\\OrderService.cs`, line: 52,
      evidence: 'var average = total / order.Lines.Count;', reporter: 'main' },
  ] : [];

  const postIsolation = (requestId?: string) => post('workspace/isolationState', { requestId: requestId ?? null, items: isolation });
  const postProblems = () => post('workspace/problemsState', { root, items: problems, truncated: false, updatedUtc: new Date().toISOString() });

  function handle(type: string, payload: unknown): boolean {
    const planCommand = type.startsWith('workspace/agentPlan');
    if (!enabled && !planCommand) return false;
    if (planCommand) {
      const fields = payload && typeof payload === 'object' ? payload : {};
      const id = 'sessionId' in fields && typeof fields.sessionId === 'string' ? fields.sessionId : '';
      const requestId = 'requestId' in fields && typeof fields.requestId === 'string' ? fields.requestId : '';
      if (!('root' in fields) || fields.root !== root || !liveSessions().includes(id)) {
        const error = ko ? '워크플로의 대화나 작업 영역이 바뀌었어요.' : 'The workflow conversation or workspace changed.';
        if (type === 'workspace/agentPlanPage') post('workspace/agentPlanPageResult', { requestId, ok: false, error, page: 0, size: 20, total: 0, completedCount: 0, phases: [], rows: [] });
        else post('workspace/agentPlanResult', { requestId, ok: false, error });
        return true;
      }
    }
    switch (type) {
      case 'workspace/isolation': {
        const command = payload as UiToHost['workspace/isolation'];
        if (command.action === 'apply') isolation = isolation.map(item => item.id === command.id ? { ...item, status: 'applied' } : item);
        if (command.action === 'discard') isolation = isolation.filter(item => item.id !== command.id);
        window.setTimeout(() => postIsolation(command.requestId), 120); return true;
      }
      case 'workspace/problems': {
        const command = payload as UiToHost['workspace/problems'];
        if (command.action === 'dismiss') problems = problems.filter(item => item.id !== command.id);
        post('workspace/problemsReply', { requestId: command.requestId, ok: true }); postProblems(); return true;
      }
      case 'workspace/agentPlanPage': {
        const command = payload as UiToHost['workspace/agentPlanPage']; const q = (command.query ?? '').toLowerCase();
        const { phases: plan, revision: planRevision, running } = planFor(command.sessionId);
        const rows = plan.flatMap((phase, p) => phase.tasks.map((task, t) => ({ phase: p, task: t, content: task.content, status: task.status })))
          .filter(row => !q || row.content.toLowerCase().includes(q) || plan[row.phase].name.toLowerCase().includes(q));
        const size = Math.min(100, Math.max(1, command.size)); const page = Math.min(Math.max(0, command.page), Math.max(0, Math.ceil(rows.length / size) - 1));
        window.setTimeout(() => post('workspace/agentPlanPageResult', { requestId: command.requestId, ok: true, revision: 'r' + planRevision, editable: !running, editableWhileWorking: true, page, size, total: rows.length,
          completedCount: plan.reduce((count, phase) => count + phase.tasks.filter(task => task.status === 'completed').length, 0),
          phases: plan.map((phase, index) => ({ index, name: phase.name, taskCount: phase.tasks.length })), rows: rows.slice(page * size, page * size + size) }), 60);
        return true;
      }
      case 'workspace/agentPlanEdit': {
        const command = payload as UiToHost['workspace/agentPlanEdit'];
        const model = planFor(command.sessionId);
        const { phases: plan, revision: planRevision } = model;
        const fail = (error: string) => window.setTimeout(() => post('workspace/agentPlanResult', { requestId: command.requestId, ok: false, error }), 80);
        if (command.revision !== 'r' + planRevision) { fail(ko ? '그 사이 워크플로가 바뀌었어요.' : 'The workflow changed meanwhile.'); return true; }
        const next = plan.map(phase => ({ name: phase.name, tasks: phase.tasks.map(task => ({ ...task })) }));
        if (command.op === 'addTask') next[command.phase]?.tasks.push({ content: command.content, status: command.status ?? 'pending' });
        else if (command.op === 'updateTask') { const task = next[command.phase]?.tasks[command.task]; if (task) { if (command.content !== undefined) task.content = command.content; if (command.status) task.status = command.status; } }
        else if (command.op === 'deleteTask') { next[command.phase]?.tasks.splice(command.task, 1); if (next[command.phase] && !next[command.phase].tasks.length) next.splice(command.phase, 1); }
        else if (command.op === 'addPhase') next.push({ name: command.name, tasks: [{ content: command.content, status: command.status ?? 'pending' }] });
        else if (command.op === 'clearCompleted') {
          if (!next.some(phase => phase.tasks.some(task => task.status === 'completed'))) { fail(ko ? '완료된 작업이 없어요.' : 'There are no completed tasks.'); return true; }
          const cleared = next.filter(phase => phase.tasks.some(task => task.status === 'completed'));
          for (const phase of cleared) phase.tasks = phase.tasks.filter(task => task.status !== 'completed');
          next.splice(0, next.length, ...next.filter(phase => phase.tasks.length || !cleared.includes(phase)));
        }
        else if (command.op === 'moveTask') {
          const from = next[command.phase]; const into = next[command.toPhase]; const task = from?.tasks[command.task];
          if (!from || !into || !task) { fail(ko ? '워크플로에 없는 단계나 작업이에요.' : 'That phase or task is not in the workflow.'); return true; }
          from.tasks.splice(command.task, 1); into.tasks.splice(command.toTask, 0, task);
          if (!from.tasks.length) next.splice(next.indexOf(from), 1);
        }
        else if (command.op === 'startTask') {
          const task = next[command.phase]?.tasks[command.task];
          if (!task || task.status === 'completed') { fail(ko ? '이미 완료된 작업이에요.' : 'That task is already completed.'); return true; }
          for (const other of next.flatMap(phase => phase.tasks)) if (other.status === 'in_progress') other.status = 'pending';
          task.status = 'in_progress';
        }
        model.phases = next; model.revision++; onPlanChanged();
        window.setTimeout(() => post('workspace/agentPlanResult', { requestId: command.requestId, ok: true }), 120); return true;
      }
      case 'workspace/agentPlan': {
        const command = payload as UiToHost['workspace/agentPlan'];
        const model = planFor(command.sessionId);
        model.phases = command.phases; model.revision++; onPlanChanged();
        window.setTimeout(() => post('workspace/agentPlanResult', { requestId: command.requestId, ok: true }), 120); return true;
      }
      case 'workspace/agentPlanAction': {
        // In-process mock envelopes have already passed the root/session guard; validate action-specific fields here.
        const command = payload as Record<string, unknown>;
        const model = planFor(String(command.sessionId));
        if (command.action !== 'stop' && command.action !== 'continue' && (command.action !== 'run' || typeof command.task !== 'string' || !command.task.trim())) {
          post('workspace/agentPlanResult', { requestId: String(command.requestId), ok: false, error: ko ? '워크플로 작업이 올바르지 않아요.' : 'Invalid workflow action.' }); return true;
        }
        model.running = command.action !== 'stop';
        onPlanChanged();
        post('workspace/agentPlanResult', { requestId: String(command.requestId), ok: true });
        return true;
      }
      default: return false;
    }
  }
  function snapshot(): void {
    if (!enabled) return;
    postIsolation(); postProblems();
  }
  return { enabled, handle, snapshot, sessionInfo: planInfo, isPlanRunning: (id: string) => planFor(id).running };
}
