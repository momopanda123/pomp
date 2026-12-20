import { createContext, useContext, useEffect, useId, useMemo, useRef, useState, type ReactNode } from 'react';
import { useLocale, useT } from '../../i18n';
import { isKnowledgeModel } from '../../knowledge';
import { useKnowledge } from '../../knowledgeState';
import type { BridgeStatePayload, KnowledgeCommand, KnowledgeMigration, KnowledgeSummaryJob, SetupModel } from '../../protocol';
import { localizedProviderName, modelKey, ompModels, providerName, thinkingLabel, type SetupState } from '../../setup';
import type { SetupCommands } from '../../setupCommands';
import { AgentDialog } from '../AgentDialog';
import { revealControls } from '../RevealControls';
import { Field, IconButton } from '../ui';

const THINKING_LEVELS = ['off', 'minimal', 'low', 'medium', 'high', 'xhigh', 'max'] as const;

interface ModelSource { connected: boolean; setup: SetupState | null; cmd: SetupCommands }
interface Offer { root: string; opener: HTMLElement | null; previousJobId?: string; runningJobId?: string }
export interface KnowledgeUpdateContextValue {
  open: (opener: HTMLElement | null, planId?: string) => void;
  /** Clears per-page seen memory so pending updates re-open on POMP restart. */
  rearm: () => void;
  connected: boolean;
  visible: boolean;
  /** Number of pending update items/categories (0 when up to date or actively running). */
  pendingCount: number;
  /** Localized labels of pending update categories for tooltips and menu hints. */
  pendingLabels: readonly string[];
  planId?: string;
}
const UpdateContext = createContext<KnowledgeUpdateContextValue | null>(null);

export const useKnowledgeUpdate = () => useContext(UpdateContext);

function summaryNeedsAttention(job: KnowledgeSummaryJob | undefined): boolean {
  if (!job || job.status === 'running') return false;
  const processed = job.completed + job.failed + job.skipped;
  return job.failed > 0 || processed < job.total || !!job.error;
}

function categoryLabel(t: ReturnType<typeof useT>, id: string): string {
  switch (id) {
    case 'knowledgeProject': return t('update.cat.knowledgeProject');
    case 'knowledgeUser': return t('update.cat.knowledgeUser');
    case 'knowledgeLocal': return t('update.cat.knowledgeLocal');
    case 'apiKeys': return t('update.cat.apiKeys');
    case 'skillSwitches': return t('update.cat.skillSwitches');
    case 'projectRoles': return t('update.cat.projectRoles');
    case 'workspaceFiles': return t('update.cat.workspaceFiles');
    case 'sessions': return t('update.cat.sessions');
    case 'sessionTitles': return t('update.cat.sessionTitles');
    case 'chatTabs': return t('update.cat.chatTabs');
    default: return id;
  }
}

/** Lives above conversation tabs so each update plan is offered once and stays locked inside the modal while running. */
export function KnowledgeUpdates({ root, suspended, bridgeState, children, ...source }: ModelSource & {
  root: string; suspended: boolean; bridgeState?: BridgeStatePayload['state']; children: ReactNode;
}) {
  const t = useT();
  const { migration, summaryJob, notice, ready } = useKnowledge();
  const seen = useRef(new Set<string>());
  const seenJobs = useRef(new Set<string>());
  const prevDeferred = useRef(migration?.deferred);
  const prevBridgeState = useRef(bridgeState);
  const [offer, setOffer] = useState<Offer>();
  const planId = migration?.planId;
  // An unreadable file can prevent creation of a plan. Offer a rescan, not a stale approval.
  const offerKey = planId ?? (migration?.error ? `${root}\0${migration.error}` : undefined);
  const jobId = summaryJob?.jobId;
  const jobRunning = summaryJob?.status === 'running';
  const running = migration?.running === true || jobRunning;
  const attention = summaryNeedsAttention(summaryJob);
  const currentOffer = offer?.root === root ? offer : undefined;
  // A persisted result belongs to the earlier job, not the new plan. Keep it available on
  // explicit reopen, but only follow a running or replacement job through the file handoff.
  // Finish the existing bar only for a job we saw running. Never reopen a persisted success.
  const finishing = !running && !planId && !migration?.error && !notice && !attention &&
    summaryJob?.status === 'completed' && currentOffer?.runningJobId === jobId;
  const activeJob = jobRunning || finishing || (!running && !planId && attention && jobId !== currentOffer?.previousJobId) ? summaryJob : undefined;
  const visible = ready && (running || (!suspended && !!currentOffer && !!(planId || activeJob || migration?.error || notice)));
  useEffect(() => {
    const bridgeRestarted = prevBridgeState.current !== undefined && prevBridgeState.current !== 'running' && bridgeState === 'running';
    prevBridgeState.current = bridgeState;
    const deferredCleared = prevDeferred.current === true && migration?.deferred === false;
    prevDeferred.current = migration?.deferred;
    if ((deferredCleared || bridgeRestarted) && planId && !migration?.deferred) {
      seen.current.delete(planId);
    }

    if (!ready) return;
    if (suspended && !running) {
      if (offer) setOffer(undefined);
      return;
    }
    if (finishing) {
      // Allow the existing width transition to reach 100% after the final checkpoint.
      const timer = window.setTimeout(() => setOffer(undefined), 200);
      return () => window.clearTimeout(timer);
    }
    const newOffer = offerKey ? !migration?.deferred && !seen.current.has(offerKey) : attention && jobId && !seenJobs.current.has(jobId);
    if (visible || newOffer) {
      if (offerKey) seen.current.add(offerKey);
      if (jobId) seenJobs.current.add(jobId);
      const enteringPlan = planId && (!running || !currentOffer);
      const previousJobId = jobRunning ? undefined : enteringPlan ? jobId : currentOffer?.previousJobId;
      const runningJobId = jobRunning ? jobId : undefined;
      if (!currentOffer || currentOffer.previousJobId !== previousJobId || currentOffer.runningJobId !== runningJobId) {
        const opener = currentOffer ? currentOffer.opener : document.activeElement instanceof HTMLElement ? document.activeElement : null;
        setOffer({ root, opener, previousJobId, runningJobId });
      }
    } else if (offer) setOffer(undefined);
    return undefined;
  }, [root, ready, suspended, bridgeState, planId, offerKey, migration?.deferred, running, finishing, attention, jobId, jobRunning, offer, currentOffer, visible]);

  const connected = source.connected && !source.setup?.restartRecommended;
  const { pendingCount, pendingLabels } = useMemo(() => {
    if (!ready || running) return { pendingCount: 0, pendingLabels: [] as string[] };
    if (planId) {
      if (migration?.categories?.length) {
        return {
          pendingCount: migration.categories.length,
          pendingLabels: migration.categories.map(c => categoryLabel(t, c.id)),
        };
      }
      const scopes = (['project', 'user'] as const).filter(s => !!migration?.[s]);
      if (scopes.length > 0) {
        return {
          pendingCount: scopes.length,
          pendingLabels: scopes.map(s => categoryLabel(t, s === 'project' ? 'knowledgeProject' : 'knowledgeUser')),
        };
      }
      return { pendingCount: 1, pendingLabels: [t('knowledge.update')] };
    }
    if (migration?.error || attention) {
      return { pendingCount: 1, pendingLabels: [t('knowledge.update')] };
    }
    return { pendingCount: 0, pendingLabels: [] as string[] };
  }, [ready, running, planId, migration?.categories, migration?.project, migration?.user, migration?.error, attention, t]);

  const value = useMemo<KnowledgeUpdateContextValue>(() => ({
    connected,
    visible,
    pendingCount,
    pendingLabels,
    planId,
    open: (opener: HTMLElement | null, id?: string) => {
      if (id) seen.current.add(id);
      if (jobId) seenJobs.current.add(jobId);
      setOffer({ root, opener, previousJobId: id ? jobId : undefined });
    },
    rearm: () => {
      seen.current.clear();
      seenJobs.current.clear();
    },
  }), [root, connected, visible, pendingCount, pendingLabels, planId, jobId]);
  const close = () => {
    if (running) return;
    if (jobId) seenJobs.current.add(jobId);
    if (planId) seen.current.add(planId);
    setOffer(undefined);
  };
  return <UpdateContext value={value}>
    <div className="app" inert={visible || undefined}>{children}</div>
    {visible && <KnowledgeUpdateDialog
      key={root}
      {...source}
      connected={connected}
      migration={migration}
      summaryJob={activeJob}
      opener={currentOffer?.opener ?? null}
      close={close}
    />}
  </UpdateContext>;
}

function KnowledgeUpdateDialog({ migration, summaryJob, opener, close, connected, setup, cmd }: ModelSource & {
  migration?: KnowledgeMigration; summaryJob?: KnowledgeSummaryJob; opener: HTMLElement | null; close: () => void;
}) {
  const t = useT(); const locale = useLocale(); const title = useId();
  const { command, notice } = useKnowledge();
  const [picked, setPicked] = useState<string>();
  const [thinking, setThinking] = useState('');
  const [pending, setPending] = useState(false);
  const [actionPending, setActionPending] = useState(false);
  const [error, setError] = useState('');
  const [reselect, setReselect] = useState(false);
  const planId = migration?.planId;
  const fileRunning = migration?.running === true;
  const jobRunning = summaryJob?.status === 'running';
  const finishing = summaryJob?.status === 'completed' && !summaryNeedsAttention(summaryJob);
  const running = fileRunning || jobRunning || finishing;
  const locked = pending || running || actionPending;
  const retryJob = reselect && !running ? summaryJob : undefined;
  const activeSummaryJob = retryJob ? undefined : summaryJob;
  const needsModel = !!retryJob || (!!planId && (migration?.needsModel
    ?? !!(migration?.project || migration?.user || migration?.categories?.some(c => c.id === 'knowledgeProject' || c.id === 'knowledgeUser'))));
  // Keep the choice across a rescan or a local step. It is not approval to run a new plan.
  const canPickModel = connected && !running && !activeSummaryJob;
  const keysFirst = !!planId && migration?.categories?.some(c => c.id === 'apiKeys');
  useEffect(() => { setError(''); }, [planId]);

  const requested = useRef(false);
  useEffect(() => {
    if (!canPickModel) { requested.current = false; return; }
    if (requested.current) return;
    requested.current = true;
    if (!setup?.models && !cmd.feedback('models').pending) cmd.post('models', requestId => ({ action: 'listModels', requestId }));
    if (!setup?.editorModel?.effective && !setup?.editorModel?.resolving && !cmd.feedback('resolveEditorModel').pending)
      cmd.post('resolveEditorModel', requestId => ({ action: 'resolveEditorModel', requestId }));
    if (!setup?.providers?.some(provider => provider.authenticated) && !cmd.feedback('providers').pending)
      cmd.post('providers', requestId => ({ action: 'listProviders', requestId }));
  }, [canPickModel, setup, cmd]);

  const { catalog, groups } = useMemo(() => {
    const models = new Map<string, SetupModel>();
    const grouped = new Map<string, { label: string; items: { key: string; model: SetupModel }[] }>();
    if (!canPickModel || setup?.modelsError) {
      return { catalog: models, groups: [] as { provider: string; label: string; items: { key: string; model: SetupModel }[] }[] };
    }
    const providerLabel = (provider: string) =>
      setup?.localServers.find(item => item.id === provider)?.name ?? localizedProviderName(providerName(setup?.providers, provider), t);
    for (const model of ompModels(setup?.models) ?? []) {
      if (!isKnowledgeModel(model.provider, model.id)) continue;
      const server = setup?.localServers.find(item => item.id === model.provider);
      if (server?.status === 'offline' || server?.status === 'restartRequired') continue;
      const key = modelKey(model);
      models.set(key, model);
      let entry = grouped.get(model.provider);
      if (!entry) {
        entry = { label: providerLabel(model.provider), items: [] };
        grouped.set(model.provider, entry);
      }
      entry.items.push({ key, model });
    }
    return {
      catalog: models,
      groups: Array.from(grouped, ([provider, entry]) => ({ provider, ...entry })),
    };
  }, [canPickModel, setup?.models, setup?.modelsError, setup?.localServers, setup?.providers, t]);

  const editor = setup?.editorModel;
  const helper = editor?.choice === 'model' ? editor.model : editor?.effective;
  useEffect(() => {
    if (picked !== undefined && catalog.has(picked)) return;
    if (helper && catalog.has(modelKey(helper))) { setPicked(modelKey(helper)); return; }
    if (setup?.currentModel && catalog.has(modelKey(setup.currentModel))) { setPicked(modelKey(setup.currentModel)); return; }
    const first = catalog.keys().next().value;
    if (first) setPicked(first);
  }, [picked, helper, setup?.currentModel, catalog]);

  const model = picked ? catalog.get(picked) : undefined;
  const knownLevels = model?.thinkingLevels;
  const availableLevels = useMemo(
    () => knownLevels !== undefined ? THINKING_LEVELS.filter(level => knownLevels.includes(level)) : THINKING_LEVELS,
    [knownLevels],
  );
  useEffect(() => {
    if (thinking && !availableLevels.some(level => level === thinking)) setThinking('');
  }, [thinking, availableLevels]);

  const server = model ? setup?.localServers.find(item => item.id === model.provider) : undefined;
  const unavailable = !catalog.size;
  const hasDeterministic = !!migration?.categories?.some(c => c.id !== 'knowledgeProject' && c.id !== 'knowledgeUser');
  // Updating keys invalidates the catalog. Never submit an old selection with the credentials step.
  const localFirst = !!planId && (keysFirst || (unavailable && hasDeterministic));
  const rescan = !planId && !retryJob;
  const confirmDisabled = locked || (needsModel && !localFirst && !model);

  const categoryRows = useMemo(() => {
    if (migration?.categories?.length) {
      return migration.categories.map(item => ({
        id: item.id,
        label: categoryLabel(t, item.id),
        count: t('knowledge.count', { count: item.count.toLocaleString(locale) }),
      }));
    }
    return (['project', 'user'] as const)
      .filter(scope => !!migration?.[scope])
      .map(scope => ({
        id: scope,
        label: categoryLabel(t, scope === 'project' ? 'knowledgeProject' : 'knowledgeUser'),
        count: t('knowledge.count', { count: migration![scope]!.toLocaleString(locale) }),
      }));
  }, [migration, t, locale]);

  const showProgress = running || !!activeSummaryJob;
  const progressData = useMemo(() => {
    const job = activeSummaryJob;
    const p = job ?? migration?.progress;
    const fileSteps = job?.fileSteps ?? 0;
    const total = fileSteps + (p?.total ?? 0);
    const completed = fileSteps + (p?.completed ?? 0);
    const skipped = p?.skipped ?? 0;
    // A failed item remains outstanding across retry. Rounding up must not signal an early finish.
    const processed = completed + skipped;
    const pct = total ? Math.min(job && !finishing ? 99 : 100, Math.floor(100 * processed / total)) : 0;
    const heading = job && !finishing ? t(`knowledge.job.${job.status}`) : t('knowledge.updating');
    const modelText = job && (job.thinkingLevel
      ? `${job.provider} / ${job.modelId} · ${thinkingLabel(t, job.thinkingLevel)}`
      : `${job.provider} / ${job.modelId}`);
    return {
      heading, processed, total, completed, failed: p?.failed ?? 0, skipped, pct,
      current: job || !p?.current ? p?.current : categoryLabel(t, p.current),
      modelText, errorText: job?.error,
    };
  }, [activeSummaryJob, finishing, migration?.progress, t]);

  async function submit(payload: KnowledgeCommand) {
    setPending(true); setError('');
    const result = await command(payload);
    if (result.ok) setReselect(false);
    else setError(result.error || t('tools.failed'));
    setPending(false);
  }
  function dismiss() {
    if (locked) return;
    if (planId && !showProgress) void command({ action: 'deferMigration', planId });
    close();
  }
  function confirm() {
    if (confirmDisabled) return;
    if (rescan) {
      void submit({ action: 'refresh' });
      return;
    }
    if (needsModel && !localFirst && model) {
      const choice = {
        provider: model.provider,
        modelId: model.id,
        ...(thinking ? { thinkingLevel: thinking } : {}),
        ...(server ? { server: { address: server.address, api: server.api } } : {}),
      };
      if (retryJob) void submit({ action: 'retryReoptimize', jobId: retryJob.jobId, ...choice });
      else if (planId) void submit({ action: 'migrate', planId, ...choice });
    } else if (planId) void submit({ action: 'migrate', planId });
  }
  async function jobAction(action: 'cancelReoptimize' | 'retryReoptimize') {
    if (!activeSummaryJob || actionPending) return;
    if (action === 'retryReoptimize' && (activeSummaryJob.status === 'paused' || (activeSummaryJob.large ?? 0) > 0)) {
      setReselect(true);
      return;
    }
    setActionPending(true); setError('');
    const reply = await command({ action, jobId: activeSummaryJob.jobId });
    if (!reply.ok) {
      setError(reply.error || t('tools.failed'));
      if (action === 'retryReoptimize') setReselect(true);
    }
    setActionPending(false);
  }

  const displayError = error || progressData.errorText || retryJob?.error || migration?.error || notice;
  const retryAvailable = !!activeSummaryJob && !jobRunning && (activeSummaryJob.failed > 0 || activeSummaryJob.completed + activeSummaryJob.failed + activeSummaryJob.skipped < activeSummaryJob.total);

  return <AgentDialog className="knowledge-update-dialog" testId="knowledge-update-dialog" labelledBy={title} onClose={dismiss} returnFocus={opener} dismissible={!locked}>
    <div className="dialog-head"><h4 id={title}>{t('knowledge.update')}</h4>
      {!locked && <IconButton icon="x" label={t('agents.close')} testId="knowledge-update-close" onClick={dismiss} />}</div>
    <div className="dialog-form">
      {!showProgress && categoryRows.length > 0 && <div className="knowledge-update-targets" data-testid="knowledge-update-target">
        <span className="ui-muted">{t('knowledge.target')}</span>
        <ul className="knowledge-update-list">
          {categoryRows.map(row => <li key={row.id} className="knowledge-update-target">
            <span>{row.label}</span>
            <strong>{row.count}</strong>
          </li>)}
        </ul>
      </div>}

      {!showProgress && <>
        <Field label={t('knowledge.model')}>{id => <select id={id} data-testid="knowledge-update-model" disabled={locked || unavailable}
          value={model ? picked : ''} onChange={event => { setPicked(event.target.value); }}>
          <option value="" disabled>{t('setup.editorModel.title')}</option>
          {groups.map(group => <optgroup key={group.provider} label={group.label}>
            {group.items.map(({ key, model: item }) => <option key={key} value={key}>{item.name || item.id}</option>)}
          </optgroup>)}
        </select>}</Field>
        <Field label={t('status.thinking')}>{id => <select id={id} data-testid="knowledge-update-thinking"
          disabled={locked || unavailable || !model || availableLevels.length === 0}
          value={thinking} onChange={event => setThinking(event.target.value)}>
          <option value="">{t('thinking.auto')}</option>
          {availableLevels.map(level => <option key={level} value={level}>{thinkingLabel(t, level)}</option>)}
        </select>}</Field>
        {needsModel && (unavailable || keysFirst) && <span className="ui-muted" role="status">{t(localFirst
          ? (keysFirst ? 'update.apiKeysFirstNote' : 'update.localFirstNote')
          : setup?.restartRecommended ? 'setup.restartNotice'
          : connected && cmd.feedback('models').pending ? 'picker.loading' : 'knowledge.noModel')}</span>}
      </>}

      {showProgress && <section className="knowledge-update-progress" data-testid="knowledge-update-progress">
        <div className="knowledge-update-count" role="status">
          <strong>{progressData.heading}</strong>
          {progressData.total > 0 && <span>{`${progressData.processed} / ${progressData.total} (${progressData.pct}%)`}</span>}
        </div>
        <div className="knowledge-progress-track" role="progressbar" aria-valuemin={0} aria-valuemax={Math.max(progressData.total, 1)} aria-valuenow={progressData.processed}>
          <div className={`knowledge-progress-fill${progressData.total === 0 ? ' is-indeterminate' : ''}`} data-testid="knowledge-update-progress-bar"
            style={progressData.total > 0 ? { width: `${progressData.pct}%` } : undefined} />
        </div>
        {progressData.current && <span className="knowledge-progress-current">{revealControls(progressData.current)}</span>}
        {progressData.modelText && <span className="ui-mono knowledge-model">{progressData.modelText}</span>}
        {progressData.total > 0 && <span className="ui-muted">{t('knowledge.results', { completed: progressData.completed, failed: progressData.failed, skipped: progressData.skipped })}</span>}
      </section>}

      {displayError && <span className="ui-err" role="alert">{revealControls(displayError)}</span>}
    </div>
    <div className="dialog-foot">
      {!showProgress && <>
        <button type="button" className="btn" disabled={locked} data-testid="knowledge-update-later" onClick={dismiss}>{t('knowledge.later')}</button>
        <button type="button" className="btn primary" disabled={confirmDisabled} data-testid="knowledge-update-confirm" onClick={confirm}>
          {t(locked ? 'knowledge.updating' : rescan ? 'setup.retry' : 'knowledge.confirmUpdate')}
        </button>
      </>}
      {showProgress && jobRunning && <button type="button" className="btn" disabled={actionPending} data-testid="knowledge-job-cancel"
        onClick={() => void jobAction('cancelReoptimize')}>{t('knowledge.stop')}</button>}
      {showProgress && !locked && <>
        {retryAvailable && <button type="button" className="btn primary" disabled={actionPending || !connected} data-testid="knowledge-job-retry"
          onClick={() => void jobAction('retryReoptimize')}>{t('setup.retry')}</button>}
        <button type="button" className="btn" disabled={actionPending} data-testid="knowledge-update-done-close" onClick={dismiss}>{t('agents.close')}</button>
      </>}
    </div>
  </AgentDialog>;
}
