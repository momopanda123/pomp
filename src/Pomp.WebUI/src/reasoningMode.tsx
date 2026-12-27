import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type Dispatch, type ReactNode, type RefObject } from 'react';
import { isAcpChat, MAX_ULTRA_WORKERS, persistentLabel, ultraHint, workerSettings, type ModeControls, type PersistentPicker } from './modeContext';
import { PersistentThinkingPicker } from './components/ModelPickers';
import { currentTask, latestPrompt, nativeTask, turnJobs, UltraWorkerPanel, type WorkerTask } from './components/UltraWorkerPanel';
import { UltraWorkerPicker, type WorkerProgress } from './components/UltraWorkerPicker';
import { Icon } from './components/Icon';
import { formatCount, newId } from './format';
import { useT, type Translate } from './i18n';
import { send, type PersistentThinking, type Role, type SessionMode, type SetupModel, type UltraWorkerEntry } from './protocol';
import { fixedLevels, isAcpRole, reservedModel, thinkingLabel } from './setup';
import { useSetupCommands } from './setupCommands';
import type { Action, AppState } from './state';
import { plainControls } from './components/RevealControls';
import { useWorkState } from './work/store';

type Mode = SessionMode['mode'];
type WorkerSettings = Pick<SessionMode, 'ultraWorkers' | 'ultraWorker' | 'ultraThinking'>;
interface Change extends WorkerSettings {
  scope: string;
  mode: Mode;
  automatic?: boolean;
  requestId?: string;
  acknowledged?: boolean;
  immediate?: boolean;
  minutes?: string;
  persistentThinking?: PersistentThinking;
  restoreMode?: 'normal' | 'ultra';
  restoreWorker?: WorkerSettings;
  initialWorkers?: UltraWorkerEntry[];
  command?: { draft: AppState['composer']; done: () => boolean };
}

function active(info: SessionMode) {
  return info.phase === 'requesting' || info.phase === 'running' || info.phase === 'resting';
}

function validMinutes(value: string, max: number) {
  const minutes = Number(value);
  return /^\d+$/.test(value) && minutes >= 1 && minutes <= max;
}

function needsRearm(info: SessionMode) {
  return info.mode === 'persistent' && (info.phase === 'expired' || info.phase === 'limited');
}

function matches(info: SessionMode, target: WorkerSettings & Pick<SessionMode, 'mode' | 'persistentThinking'>) {
  if (info.mode !== target.mode) return false;
  if (target.mode === 'persistent') return info.persistentThinking === target.persistentThinking;
  if (target.mode !== 'ultra') return true;
  const current = info.ultraWorkers;
  return !!current && current.length === target.ultraWorkers?.length && target.ultraWorkers.every(
    ({ worker, thinking }, index) => current[index].worker === worker && current[index].thinking === thinking);
}

function normalizeMode(info?: SessionMode, remembered?: UltraWorkerEntry[]): SessionMode | undefined {
  if (!info) return;
  const maxWorkers = Math.max(1, info.maxUltraWorkers ?? MAX_ULTRA_WORKERS);
  let workers = info.ultraWorkers;
  if (!workers?.length && info.mode !== 'ultra') workers = remembered;
  if (!workers?.length) workers = [{ worker: info.ultraWorker, thinking: info.ultraThinking }];
  else if (workers.length > maxWorkers) workers = workers.slice(0, maxWorkers);
  else if (workers === info.ultraWorkers && info.ultraWorker === workers[0].worker && info.ultraThinking === workers[0].thinking) return info;
  return { ...info, ...workerSettings(workers) };
}

function persistentChoices(levels: string[] | undefined, managed: boolean): PersistentThinking[] {
  const fixed = levels ? fixedLevels.filter(level => levels.includes(level)) : [];
  // Auto is a Persistent strategy, not one of the engine's advertised effort levels.
  if (managed && !fixed.some(level => level !== 'off')) return [];
  return ['auto', ...fixed];
}

// Native auto and role routes resolve at delegation time.
function offeredLevels(model: string | undefined, models?: SetupModel[]) {
  if (!model) return { levels: fixedLevels };
  const slash = model.indexOf('/');
  const provider = model.slice(0, slash), id = model.slice(slash + 1);
  const match = models?.find(item => item.provider === provider && item.id === id);
  const levels = models && fixedLevels.filter(level => match?.thinkingLevels?.includes(level));
  // The host reads each ACP model's efforts in the background. Until then the list is absent, which is not a refusal.
  const acp = isAcpRole(model);
  const unknownAcp = acp && !!match && !match.thinkingLevels;
  return { levels, missingAcp: !match && acp, unknownAcp };
}

function wireSummary(t: Translate, info: SessionMode, persistentThinking?: PersistentThinking) {
  const unknown = t('mode.unknown');
  const ultra = info.mode === 'ultra';
  const managed = ultra ? info.ultraManaged : info.mode === 'persistent' && info.persistentManaged;
  const selected = [t('mode.requested', { mode: t(`mode.${info.mode}`) }), managed && t('mode.managed'),
    info.mode === 'persistent' && persistentLabel(t, persistentThinking),
    ultra && ultraHint(t, info),
    ultra && info.ultraWorkers && t('mode.workerThinking', { level: info.ultraWorkers.map(row => thinkingLabel(t, row.thinking ?? 'auto')).join(', ') })].filter(Boolean).join(' · ');
  const effort = t('mode.effort', { effort: info.effort || unknown });
  // Without sentMode nobody saw the request: a missing tier is unknown then, not omitted. The raw response is never seen.
  if ((managed || ultra) && !info.sentMode) return info.effort ? `${selected} · ${effort}` : selected;
  return [selected, t('mode.wire', { mode: info.sentMode || unknown }), effort,
    t('mode.tiers', { sent: info.sentTier ?? (info.sentMode ? t('mode.omitted') : unknown), received: info.responseTier ?? unknown })].join(' · ');
}

function modeDetails(t: Translate, info: SessionMode) {
  if (info.mode === 'persistent' && info.persistentManaged) return t('mode.managedInfo');
  if (info.mode !== 'ultra') return t('mode.noGuarantee');
  return info.sentMode ? `${t('mode.ultraInfo')} ${t('mode.noGuarantee')}` : t('mode.ultraInfo');
}

function clock(ms: number) {
  const seconds = Math.max(0, Math.floor(ms / 1000));
  const hours = Math.floor(seconds / 3600);
  const minutes = Math.floor(seconds / 60) % 60;
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${hours ? `${hours}:${pad(minutes)}` : minutes}:${pad(seconds % 60)}`;
}

function progress(t: Translate, info: SessionMode, now: number) {
  const live = active(info);
  return {
    phase: info.phase && t(`mode.${info.phase}`),
    elapsed: live && info.startedAt !== undefined && t('mode.elapsed', { time: clock(now - info.startedAt) }),
    remaining: live && info.deadline !== undefined && t('mode.remaining', { time: clock(info.deadline - now) }),
    tokens: info.tokens !== undefined && t('mode.tokens', { count: formatCount(info.tokens) }),
  };
}

function ModeTimeline({ info, action, children }: { info: SessionMode; action?: ReactNode; children?: ReactNode }) {
  const t = useT();
  const tick = active(info) && (info.startedAt !== undefined || info.deadline !== undefined);
  const [, setNow] = useState(0);
  useEffect(() => {
    if (!tick) return;
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, [tick]);
  const { phase, elapsed, remaining, tokens } = progress(t, info, Date.now());
  return <div className="mode-timeline" data-testid="mode-timeline">
    <strong>{t(`mode.${info.mode}`)} {phase}</strong>
    {action}
    {info.warning && <span className="mode-warning" role="alert">{plainControls(info.warning)}</span>}
    {elapsed && <span>{elapsed}</span>}
    {remaining && <span className={elapsed ? 'mode-remaining' : undefined}>{remaining}</span>}
    {tokens && <span className="mode-tokens">{tokens}</span>}
    {children}
  </div>;
}

/** Keep the synchronous send lock until BOTH the correlated acknowledgement and the matching session snapshot arrive. */
export function useReasoningMode(state: AppState, role: (name: string) => Role | undefined, dispatch: Dispatch<Action>, t: Translate, idle: boolean,
  locked: RefObject<boolean>, otherRequest: () => boolean) {
  const session = state.session;
  const acp = isAcpChat(session, state.setup?.currentModel);
  // Normal snapshots omit workers. Remember only host-confirmed Ultra rows, never a pending picker edit.
  const sessionId = session?.sessionId;
  const workerHistory = useMemo(() => new Map<string, UltraWorkerEntry[]>(), [session?.workingDirectory]);
  const info = useMemo(() => normalizeMode(session?.mode, sessionId ? workerHistory.get(sessionId) : undefined),
    [session?.mode, sessionId, workerHistory]);
  useLayoutEffect(() => {
    if (sessionId && info?.mode === 'ultra' && info.ultraWorkers) workerHistory.set(sessionId, info.ultraWorkers);
  }, [info, sessionId, workerHistory]);
  useEffect(() => {
    const tabs = state.tabs;
    if (!tabs || tabs.sessionId !== sessionId) return;
    for (const id of workerHistory.keys()) {
      if (id !== sessionId && !tabs.tabs.some(tab => tab.sessionId === id)) workerHistory.delete(id);
    }
  }, [state.tabs, sessionId, workerHistory]);
  const scope = useMemo(() => JSON.stringify([session?.workingDirectory, session?.sessionId, session?.model?.provider, session?.model?.id]),
    [session?.workingDirectory, session?.sessionId, session?.model?.provider, session?.model?.id]);
  const [change, setChange] = useState<Change>();
  const selected = change ?? info;
  const workers = selected?.mode === 'ultra' ? selected.ultraWorkers : undefined;
  const setupModel = state.setup?.currentModel;
  const sameModel = !setupModel || !session?.model ||
    (session.model.provider === setupModel.provider && session.model.id === setupModel.id);
  const chatLevels = sameModel ? state.setup?.thinkingLevels : undefined;
  const catalog = state.setup?.models;
  const initialWorkers = change?.initialWorkers;
  const rows = useMemo(() => workers?.map(entry => {
    const { worker, thinking } = entry;
    const agent = worker?.startsWith('agent:') ? role(worker.slice(6)) : undefined;
    const model = worker?.startsWith('model:') ? worker.slice(6) : isAcpRole(agent?.model) ? agent?.model : undefined;
    const inheritAcp = acp && (!worker || (!!agent && !agent.model));
    const { levels, missingAcp, unknownAcp } = inheritAcp
      ? { levels: fixedLevels.filter(level => chatLevels?.includes(level)), missingAcp: false, unknownAcp: false }
      : offeredLevels(model, catalog);
    // Picker edits replace just the changed entry. Retain saved overrides even if a removal shifted the row.
    const keepSaved = unknownAcp && initialWorkers?.includes(entry);
    return { levels, missingAcp, resetThinking: !!thinking && !keepSaved && !levels?.some(level => level === thinking) };
  }) ?? [], [workers, role, acp, chatLevels, catalog, initialWorkers]);
  const chatThinking = session?.thinkingLevel || (sameModel && state.setup?.currentThinking);
  const managed = !!info?.persistentManaged;
  const choices = useMemo(() => persistentChoices(chatLevels, managed), [chatLevels, managed]);
  const inherited = managed ? choices.find(level => level === chatThinking) : 'auto';
  const { post: postSetup, feedback } = useSetupCommands(state.setupReplies, t);
  const models = feedback('models');
  const requestModels = useCallback(() => postSetup('models', requestId => ({ requestId, action: 'listModels' })), [postSetup]);
  // A restored session or /ultra model can select a direct worker before the picker has ever been opened.
  const loadingLevels = !models.done && !models.error && !state.setup?.modelsError && rows.some(row => !row.levels);
  const waitingForLevels = loadingLevels && rows.some(row => !row.levels && (row.resetThinking || row.missingAcp));
  useEffect(() => {
    if (loadingLevels && !models.pending && !change?.requestId) requestModels();
  }, [loadingLevels, models.pending, change?.requestId, requestModels]);
  // Hosts without worker streams still list the engine's own jobs. Each keeps the row it was first seen for: the engine
  // moves a job to the end of its list whenever it changes.
  const background = useWorkState('background');
  const slots = info?.mode === 'ultra' ? info.ultraWorkers?.length ?? 0 : 0;
  const runs = state.ultraWorkerRuns;
  const nativePrompt = slots && !runs.length ? latestPrompt(state.activePromptId, state.items) : undefined;
  const jobOrder = useMemo(() => new Map<string, number>(), [sessionId, nativePrompt]);
  const tasks = useMemo((): WorkerTask[] => {
    if (!slots || runs.length) return slots ? runs : [];
    return turnJobs(background, sessionId, nativePrompt, state.items).map(job => {
      if (!jobOrder.has(job.id)) jobOrder.set(job.id, jobOrder.size);
      return nativeTask(job, jobOrder.get(job.id)!, background!.sessionId, nativePrompt!);
    }).sort((a, b) => a.workerIndex - b.workerIndex);
  }, [slots, runs, background, sessionId, nativePrompt, nativePrompt ? state.items : undefined, jobOrder]);
  const workerTokens = tasks.reduce((sum, task) => sum + (task.tokens ?? 0), 0);
  // The turn's own count already includes its workers; a fresh ready mode has no run tokens yet.
  const shownInfo = info && info.phase && info.phase !== 'ready' && info.tokens === undefined && workerTokens > 0
    ? { ...info, tokens: workerTokens } : info;
  const [openWorker, setOpenWorker] = useState<{ slot: number; taskId?: string }>();
  const openWorkerButton = useRef<HTMLButtonElement>(null);
  useLayoutEffect(() => setOpenWorker(undefined), [session?.workingDirectory, sessionId]);
  // An edit or a removed row closes its chat for good: a row added again later starts collapsed.
  useLayoutEffect(() => {
    if (openWorker && (change || openWorker.slot >= slots)) setOpenWorker(undefined);
  }, [openWorker, change, slots]);
  const closeWorker = () => {
    openWorkerButton.current?.focus({ preventScroll: true });
    setOpenWorker(undefined);
  };
  const tasksOf = (slot: number) => tasks.filter(task => task.workerIndex % slots === slot);
  const workerProgress = (slot: number): WorkerProgress | undefined => {
    const own = tasksOf(slot);
    const task = currentTask(own);
    if (!task && (!tasks.length || !info || !active(info))) return;
    const open = openWorker?.slot === slot;
    return { status: task?.status ?? 'waiting', text: task ? task.progressText || t(`mode.${task.status}`) : t('mode.workerWaiting'),
      count: own.length, open, buttonRef: openWorkerButton, onToggle: () => open ? closeWorker() : setOpenWorker({ slot }) };
  };
  const automatic = useRef(new Set<string>());
  const disabled = !idle || !session?.sessionId || !info || active(info) || !!change;
  const notice = (message: string, level: 'warning' | 'error' | 'info' = 'warning') => dispatch({ type: 'localNotice', level, message });
  const finish = () => { locked.current = false; setChange(undefined); };
  const post = (next: Change) => {
    const requestId = newId();
    if (!send('session/mode', { requestId, mode: next.mode, sessionId: session?.sessionId,
      ...(next.mode === 'persistent' ? { maxMinutes: Number(next.minutes) } : {}),
      ...(next.mode === 'persistent' && next.persistentThinking ? { persistentThinking: next.persistentThinking } : {}),
      ...(next.restoreMode ? { restoreMode: next.restoreMode } : {}),
      ...(next.ultraWorkers ? { ultraWorkers: next.ultraWorkers } : {}),
      ...(next.ultraWorker ? { ultraWorker: next.ultraWorker } : {}),
      ...(next.ultraThinking ? { ultraThinking: next.ultraThinking } : {}) })) {
      finish(); notice(t('error.hostUnavailable'), 'error'); return;
    }
    setChange({ ...next, requestId });
  };
  const restore = (previous: Change) => {
    if (!previous.restoreMode) return;
    locked.current = true;
    post({ scope: previous.scope, mode: previous.restoreMode, ...previous.restoreWorker });
  };
  const start = (next: Change) => {
    if (disabled || locked.current || otherRequest()) { notice(t('mode.idle')); return; }
    locked.current = true;
    if (next.mode === 'ultra') {
      // Even without confirmation, reconcile an inherited level against the selected model before posting.
      setChange({ ...next, immediate: info.confirm === false, initialWorkers: info.ultraWorkers });
      return;
    }
    if (next.mode === 'persistent') {
      next.minutes = String(info.durationMinutes ?? info.maxMinutes);
      const editLimit = info.mode === 'persistent' && !next.persistentThinking;
      next.persistentThinking ??= info.mode === 'persistent' ? info.persistentThinking : inherited;
      // Opening the idle limit is an explicit edit even if confirmations are off.
      if (editLimit || info.confirm !== false || !validMinutes(next.minutes, info.maxMinutes)) {
        if (!chatLevels) postSetup('thinking', requestId => ({ requestId, action: 'listThinking' }));
        setChange(next); return;
      }
    }
    post(next);
  };
  const report = (ultraStatus = false) => {
    if (!info) return;
    const explainUltra = ultraStatus && info.ultraAvailable && info.mode !== 'ultra';
    const stats = Object.values(progress(t, shownInfo ?? info, Date.now())).filter(Boolean).join(' · ');
    const duration = info.durationMinutes && t('mode.selectedDuration', { count: info.durationMinutes });
    notice([wireSummary(t, info, info.persistentThinking ?? inherited), duration, stats, needsRearm(info) && t('mode.rearm'), info.warning, modeDetails(t, info),
      explainUltra && `${t('mode.ultra')} · ${ultraHint(t, info)}`, explainUltra && t('mode.ultraInfo'),
      ultraStatus && t('mode.syntax')].filter(Boolean).join('\n'), 'info');
  };
  const unsupported = (mode: Mode) => notice(mode === 'ultra'
    ? t('mode.ultraUnavailable')
    : t('mode.unsupported', { mode: t(`mode.${mode}`) }));
  const choose = (mode: Mode, done?: () => boolean, options: WorkerSettings & Pick<Change, 'restoreMode'> = {}) => {
    if (!info || (mode === 'persistent' && !info.persistentAvailable) || (mode === 'ultra' && !info.ultraAvailable)) {
      unsupported(mode); return;
    }
    const settings = mode === 'ultra' && !options.ultraWorkers ? workerSettings(info.ultraWorkers ?? [{}]) : options;
    const next = { scope, mode, ...settings, persistentThinking: mode === 'persistent' ? info.persistentThinking : undefined };
    if (matches(info, next)) { done?.(); return; }
    start({ ...next, restoreWorker: options.restoreMode === 'ultra' && info.ultraWorkers ? workerSettings(info.ultraWorkers) : undefined,
      command: done ? { draft: state.composer, done } : undefined });
  };
  const command: ModeControls['command'] = (name, args, done) => {
    const verb = args.toLowerCase();
    if (verb === 'status') {
      report(name === 'ultra');
      if (!(name === 'persistent' ? info?.persistentAvailable : info?.ultraAvailable)) unsupported(name);
      done(); return;
    }
    if (!verb || verb === 'on' || verb === 'off') {
      const off = verb === 'off' || (!verb && info?.mode === name);
      const mode = off ? (info?.mode === name ? 'normal' : info?.mode ?? name) : name;
      choose(mode, done); return;
    }
    if (name === 'ultra') {
      const current = info?.ultraWorkers ?? [{}];
      if (verb === 'auto') {
        choose(name, done, workerSettings(current.map(entry => entry.worker ? { thinking: entry.thinking } : entry)));
        return;
      }
      const selector = /^(?:agent[ \t]+([\w.-]+)|model[ \t]+([^/\s]+\/[^/\s]\S*))$/iu.exec(args);
      if (!selector) { notice(t('mode.syntax')); return; }
      const route = selector[1] ? role(selector[1])?.model : selector[2];
      if (route && reservedModel.test(route) && !isAcpRole(route)) { notice(t('setup.acp.unavailable')); return; }
      const ultraWorker = selector[1] ? `agent:${selector[1]}` : `model:${selector[2]}`;
      choose(name, done, workerSettings(current[0].worker === ultraWorker ? current
        : current.with(0, { worker: ultraWorker, thinking: current[0].thinking })));
      return;
    }
    if (args.startsWith('/') || state.composer.selectedTarget) { notice(t('mode.task')); return; }
    if (disabled || otherRequest()) { notice(info ? t('mode.idle') : t('mode.unsupported', { mode: t('mode.persistent') })); return; }
    if (needsRearm(info)) { notice(t('mode.rearm')); return; }
    const restoreMode = info.mode === 'persistent' ? undefined : info.mode;
    choose(name, () => done(args, restoreMode), { restoreMode });
  };

  useLayoutEffect(() => {
    if (!change) {
      if (!disabled && info.defaultPersistent && info.persistentAvailable && info.mode === 'normal' && !locked.current && !otherRequest() && !automatic.current.has(scope)) {
        automatic.current.add(scope);
        start({ scope, mode: 'persistent', automatic: true });
      }
      return;
    }
    if (!locked.current) return;
    if (scope !== change.scope || !info || state.bridge.state !== 'running') {
      finish(); notice(t('mode.changed')); return;
    }
    const draft = change.command?.draft;
    const interrupted = !idle || otherRequest() ||
      (change.mode === 'persistent' && !!change.requestId && (active(info) || needsRearm(info))) ||
      !!draft && (state.composer.text !== draft.text ||
        state.composer.attachments !== draft.attachments || state.composer.requestFiles !== draft.requestFiles ||
        state.composer.references !== draft.references || state.composer.composing || (!!change.restoreMode && !!state.composer.selectedTarget));
    if (!change.requestId) {
      if (interrupted || active(info)) { finish(); notice(t('mode.changed')); }
      else if (change.mode === 'ultra' && !info.ultraAvailable) { finish(); unsupported('ultra'); }
      else if (change.mode === 'ultra') {
        if (waitingForLevels) return;
        if (rows.some(row => row.missingAcp)) { finish(); notice(t('setup.acp.unavailable')); return; }
        const maxWorkers = Math.max(1, info.maxUltraWorkers ?? MAX_ULTRA_WORKERS);
        const trimmed = workers && workers.length > maxWorkers ? workers.slice(0, maxWorkers) : workers;
        const resetNeeded = !!trimmed && rows.slice(0, trimmed.length).some(row => row.resetThinking);
        const next = trimmed && (trimmed !== workers || resetNeeded)
          ? { ...change, ...workerSettings(trimmed.map((entry, i) => rows[i].resetThinking ? { worker: entry.worker } : entry)) }
          : change;
        if (change.immediate) post(next);
        else if (next !== change) setChange(next);
      }
      else if (change.mode === 'persistent' && !info.persistentAvailable) { finish(); unsupported('persistent'); }
      else if (change.mode === 'persistent' && needsRearm(info)) { finish(); notice(t('mode.rearm')); }
      else if (change.mode === 'persistent' && chatLevels) {
        if (change.persistentThinking && !choices.includes(change.persistentThinking)) {
          finish(); notice(t('picker.levelUnsupported'));
        } else if (info.mode !== 'persistent' && !change.persistentThinking && inherited) {
          setChange({ ...change, persistentThinking: inherited });
        }
      }
      return;
    }
    if (!change.acknowledged) {
      const reply = state.modeResult;
      if (reply?.requestId !== change.requestId) return;
      if (!reply.ok) { finish(); notice(t('mode.failed', { error: reply.error || t('mode.unknown') }), 'error'); return; }
    }
    if (!matches(info, change) ||
        (change.mode === 'persistent' && info.durationMinutes !== Number(change.minutes))) {
      // A later unrelated reply must not erase this acknowledgement while the matching snapshot is in flight.
      if (!change.acknowledged) setChange({ ...change, acknowledged: true });
      return;
    }
    finish();
    if (interrupted) notice(t('mode.changed'));
    // The host owns restoration once chat/send is accepted. Before that point the page must undo a temporary selection.
    const completed = !interrupted && (change.command?.done() ?? true);
    if (!completed) restore(change);
  });
  useEffect(() => {
    if (!change?.requestId) return;
    const timer = window.setTimeout(() => {
      notice(t('mode.failed', { error: t('setup.noReply') }), 'error');
      if (change.restoreMode) restore(change);
      else finish();
    }, 15_000);
    return () => window.clearTimeout(timer);
  }, [change?.requestId]);

  const persistent: PersistentPicker | undefined = selected?.mode === 'persistent' && info ? {
    value: selected.persistentThinking ?? inherited,
    levels: choices,
    disabled: !info.persistentAvailable || needsRearm(info) || (change ? !!change.requestId : disabled),
    choose: persistentThinking => {
      if (change) setChange({ ...change, persistentThinking });
      else start({ scope, mode: 'persistent', persistentThinking });
    },
  } : undefined;
  const changing = change?.requestId || change?.immediate;
  const cancel = () => {
    if (change?.automatic) post({ scope, mode: 'normal' });
    else finish();
  };
  const controls: ModeControls = { info, persistent, pending: !!change, pendingMode: change?.mode, cancel: change && !changing ? cancel : undefined,
    disabled, command, change: choose };
  const maxWorkers = Math.max(1, info?.maxUltraWorkers ?? MAX_ULTRA_WORKERS);
  const changeWorkers = (entries: UltraWorkerEntry[]) => {
    const settings = workerSettings(entries.slice(0, maxWorkers));
    if (change) setChange({ ...change, ...settings });
    else choose('ultra', undefined, settings);
  };
  const workersDisabled = !info?.ultraAvailable || (change ? !!changing : disabled);
  const addWorkerButton = workers && <button type="button" className="btn subtle mode-worker-add" data-testid="ultra-worker-add"
    title={t('mode.workerAdd')} aria-label={t('mode.workerAdd')} disabled={workersDisabled || workers.length >= maxWorkers}
    onClick={() => changeWorkers([...workers, {}])}>+</button>;
  const picker = workers && <div className="mode-workers" key={scope}>
    {rows.map(({ levels }, index) => <UltraWorkerPicker key={index} workers={workers} index={index} levels={levels}
      setup={state.setup} models={models} requestModels={requestModels} onChange={changeWorkers}
      disabled={workersDisabled} progress={change ? undefined : workerProgress(index)} />)}
  </div>;
  const invalid = change?.mode === 'ultra' ? waitingForLevels
    : change?.mode === 'persistent' && !!info && !validMinutes(change.minutes ?? '', info.maxMinutes);
  const unchanged = info && change?.mode === 'persistent' && matches(info, change) && info.durationMinutes === Number(change.minutes);
  const apply = () => {
    if (!change || !info) return;
    if (change.mode !== 'ultra' || !matches(info, change)) { post(change); return; }
    // These rows are already in effect: close the edit as an applied one, without a request.
    finish(); change.command?.done();
  };
  const panel = change && info ? <div className="mode-pending" data-testid="mode-pending" role="status">
    {changing ? <>{t('mode.changing')}{picker}</> : <>
      <strong>{t(`mode.${change.mode}`)}{change.restoreMode && ` · ${t('mode.once')}`}</strong>
      {addWorkerButton}
      {picker}
      {change.mode === 'persistent' && <>
        {persistent && choices.length > 0 && <PersistentThinkingPicker picker={persistent} />}
        <label className="mode-duration">{t('mode.duration')}
          <input className="field" data-testid="persistent-minutes" inputMode="numeric" value={change.minutes}
            title={t('mode.range', { max: info.maxMinutes })} aria-invalid={invalid}
            onFocus={event => event.currentTarget.select()}
            onChange={event => setChange({ ...change, minutes: event.target.value })}
            onKeyDown={event => {
              if (event.nativeEvent.isComposing || event.keyCode === 229) return;
              if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); cancel(); }
            }} />
          {t('mode.minutes')}
        </label>
        {invalid && <span className="mode-warning" role="alert">{t('mode.range', { max: info.maxMinutes })}</span>}
        {!!info.tokenLimit && <span>{t('mode.limit', { count: formatCount(info.tokenLimit) })}</span>}
      </>}
      <div className="mode-actions">
        <button type="button" className="btn small primary" data-testid="mode-confirm"
          disabled={invalid || unchanged} onClick={apply}>{t('mode.apply')}</button>
        <button type="button" className="btn small" data-testid="mode-cancel" onClick={cancel}>{t('mode.cancel')}</button>
      </div>
    </>}
  </div> : info && shownInfo && (info.mode !== 'normal' || info.warning) ? <ModeTimeline info={shownInfo} action={addWorkerButton}>
    {picker}
    {info.mode === 'persistent' && !active(info) && !needsRearm(info) &&
      <button type="button" className="btn small mode-duration-edit" data-testid="persistent-edit"
        disabled={disabled || !info.persistentAvailable} onClick={() => start({ scope, mode: 'persistent' })}>
        {info.durationMinutes ? t('mode.selectedDuration', { count: info.durationMinutes }) : t('mode.duration')}
        <Icon name="edit" size={12} />
      </button>}
  </ModeTimeline> : null;
  const openTasks = openWorker ? tasksOf(openWorker.slot) : [];
  const workerPanel = !change && openWorker && openWorker.slot < slots && workerProgress(openWorker.slot) ? <UltraWorkerPanel slot={openWorker.slot}
    name={info?.ultraWorkers?.[openWorker.slot]?.worker?.slice(6) || t('mode.ultraAuto')}
    tasks={openTasks} task={openTasks.find(task => task.taskId === openWorker.taskId) ?? currentTask(openTasks)}
    sessionId={sessionId} replies={state.agentsReplies}
    onSelect={taskId => setOpenWorker({ slot: openWorker.slot, taskId })} onCollapse={closeWorker} /> : null;
  return { controls, panel, workerPanel };
}
