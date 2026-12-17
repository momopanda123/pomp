import { createContext, useContext, useEffect, useId, useMemo, useRef, useState, type ReactNode } from 'react';
import { useLocale, useT } from '../../i18n';
import { isKnowledgeModel } from '../../knowledge';
import { useKnowledge } from '../../knowledgeState';
import type { KnowledgeCommand, KnowledgeMigration, KnowledgeSummaryJob, SetupModel } from '../../protocol';
import { localizedProviderName, modelKey, ompModels, providerName, thinkingLabel, type SetupState } from '../../setup';
import type { SetupCommands } from '../../setupCommands';
import { AgentDialog } from '../AgentDialog';
import { revealControls } from '../RevealControls';
import { Field, IconButton } from '../ui';

const THINKING_LEVELS = ['off', 'minimal', 'low', 'medium', 'high', 'xhigh', 'max'] as const;

interface ModelSource { connected: boolean; setup: SetupState | null; cmd: SetupCommands }
interface Offer { root: string; planId: string; opener: HTMLElement | null }
const UpdateContext = createContext<{ open: (opener: HTMLElement | null, planId: string) => void; connected: boolean } | null>(null);

export const useKnowledgeUpdate = () => useContext(UpdateContext);

/** Lives above conversation tabs so each opaque plan is offered once. Explicit refresh can reopen a deferred plan. */
export function KnowledgeUpdates({ root, suspended, children, ...source }: ModelSource & { root: string; suspended: boolean; children: ReactNode }) {
  const { migration, ready } = useKnowledge();
  const seen = useRef(new Set<string>());
  const [offer, setOffer] = useState<Offer>();
  const planId = migration?.planId;
  // A progress push can keep the same plan. A changed target set must never inherit approval from the open form.
  const current = offer && ready && offer.root === root && offer.planId === planId;
  useEffect(() => {
    if (ready && !suspended && planId && !migration?.running && !migration?.deferred && !seen.current.has(planId)) {
      seen.current.add(planId);
      setOffer({ root, planId, opener: document.activeElement instanceof HTMLElement ? document.activeElement : null });
    } else if (offer && !current) setOffer(undefined);
  }, [root, ready, suspended, planId, migration?.running, migration?.deferred, offer, current]);
  const visible = current && !suspended;
  const connected = source.connected && !source.setup?.restartRecommended;
  const value = useMemo(() => ({
    connected,
    open: (opener: HTMLElement | null, id: string) => {
      seen.current.add(id);
      setOffer({ root, planId: id, opener });
    },
  }), [root, connected]);
  return <UpdateContext value={value}>
    <div className="app" inert={visible || undefined}>{children}</div>
    {visible && migration && <KnowledgeUpdateDialog key={offer.planId} {...source} connected={connected}
      planId={offer.planId} migration={migration}
      opener={offer.opener} close={() => setOffer(active => active === offer ? undefined : active)} />}
  </UpdateContext>;
}

function KnowledgeUpdateDialog({ planId, migration, opener, close, connected, setup, cmd }: ModelSource & {
  planId: string; migration: KnowledgeMigration; opener: HTMLElement | null; close: () => void;
}) {
  const t = useT(); const locale = useLocale(); const title = useId();
  const { command, summaryJob } = useKnowledge();
  const [picked, setPicked] = useState<string>();
  const [thinking, setThinking] = useState('');
  const [pending, setPending] = useState(false);
  const [error, setError] = useState('');
  const busy = summaryJob?.status === 'running';
  const requested = useRef(false);
  useEffect(() => {
    if (!connected) { requested.current = false; return; }
    if (requested.current || busy) return;
    requested.current = true;
    if (!setup?.models && !cmd.feedback('models').pending) cmd.post('models', requestId => ({ action: 'listModels', requestId }));
    if (!setup?.editorModel?.effective && !setup?.editorModel?.resolving && !cmd.feedback('resolveEditorModel').pending)
      cmd.post('resolveEditorModel', requestId => ({ action: 'resolveEditorModel', requestId }));
    if (!setup?.providers?.some(provider => provider.authenticated) && !cmd.feedback('providers').pending)
      cmd.post('providers', requestId => ({ action: 'listProviders', requestId }));
  }, [connected, busy, setup, cmd]);

  const { catalog, groups } = useMemo(() => {
    const models = new Map<string, SetupModel>();
    const grouped = new Map<string, { label: string; items: { key: string; model: SetupModel }[] }>();
    if (!connected || setup?.modelsError) return { catalog: models, groups: [] as { provider: string; label: string; items: { key: string; model: SetupModel }[] }[] };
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
  }, [connected, setup?.models, setup?.modelsError, setup?.localServers, setup?.providers, t]);

  const editor = setup?.editorModel;
  const helper = editor?.choice === 'model' ? editor.model : editor?.effective;
  // Auto-select helper model, else current chat model, else first available catalog model.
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
  const unavailable = busy || !catalog.size;
  const disabled = pending || migration.running || !model || unavailable;

  const targets = (['project', 'user'] as const)
    .map(scope => migration[scope] ? `${t(`skills.source.${scope}`)} ${t('knowledge.count', { count: migration[scope]!.toLocaleString(locale) })}` : '')
    .filter(Boolean)
    .join(' · ');

  async function submit(payload: KnowledgeCommand) {
    setPending(true); setError('');
    const result = await command(payload);
    if (result.ok) close();
    else { setError(result.error || t('tools.failed')); setPending(false); }
  }
  function dismiss() {
    if (pending) return;
    void command({ action: 'deferMigration', planId });
    close();
  }
  function confirm() {
    if (disabled || !model) return;
    void submit({
      action: 'migrate',
      planId,
      provider: model.provider,
      modelId: model.id,
      ...(thinking ? { thinkingLevel: thinking } : {}),
      ...(server ? { server: { address: server.address, api: server.api } } : {}),
    });
  }
  return <AgentDialog className="knowledge-update-dialog" testId="knowledge-update-dialog" labelledBy={title} onClose={dismiss} returnFocus={opener}>
    <div className="dialog-head"><h4 id={title}>{t('knowledge.update')}</h4>
      <IconButton icon="x" label={t('agents.close')} disabled={pending} testId="knowledge-update-close" onClick={dismiss} /></div>
    <div className="dialog-form">
      {targets && <div className="knowledge-update-target" data-testid="knowledge-update-target">
        <span className="ui-muted">{t('knowledge.target')}</span>
        <strong>{targets}</strong>
      </div>}
      <Field label={t('knowledge.model')}>{id => <select id={id} data-testid="knowledge-update-model" disabled={pending || unavailable}
        value={model ? picked : ''} onChange={event => { setPicked(event.target.value); }}>
        <option value="" disabled>{t('setup.editorModel.title')}</option>
        {groups.map(group => <optgroup key={group.provider} label={group.label}>
          {group.items.map(({ key, model: item }) => <option key={key} value={key}>{item.name || item.id}</option>)}
        </optgroup>)}
      </select>}</Field>
      <Field label={t('status.thinking')}>{id => <select id={id} data-testid="knowledge-update-thinking"
        disabled={pending || unavailable || !model || availableLevels.length === 0}
        value={thinking} onChange={event => setThinking(event.target.value)}>
        <option value="">{t('thinking.auto')}</option>
        {availableLevels.map(level => <option key={level} value={level}>{thinkingLabel(t, level)}</option>)}
      </select>}</Field>
      {unavailable && <span className="ui-muted" role="status">{t(busy ? 'knowledge.updating' : setup?.restartRecommended ? 'setup.restartNotice'
        : connected && cmd.feedback('models').pending ? 'picker.loading' : 'knowledge.noModel')}</span>}
      {(error || migration.error) && <span className="ui-err" role="alert">{revealControls(error || migration.error!)}</span>}
    </div>
    <div className="dialog-foot">
      <button type="button" className="btn" disabled={pending} data-testid="knowledge-update-later" onClick={dismiss}>{t('knowledge.later')}</button>
      <button type="button" className="btn primary" disabled={disabled} data-testid="knowledge-update-confirm" onClick={confirm}>{t(migration.running ? 'knowledge.updating' : 'knowledge.confirmUpdate')}</button>
    </div>
  </AgentDialog>;
}

/** A non-modal progress strip: commands acknowledge startup, the job itself outlives its initiating conversation. */
export function KnowledgeActivity({ inKnowledge }: { inKnowledge: boolean }) {
  const { migration, summaryJob, notice } = useKnowledge();
  const t = useT();
  const [dismissed, setDismissed] = useState<string>();
  const error = migration?.error || (inKnowledge ? undefined : notice);
  return <>
    {(migration?.running || (error && (inKnowledge || dismissed !== error))) && <div className="knowledge-activity" data-testid="knowledge-update-status">
      {migration?.running ? <span role="status">{t('knowledge.updating')}</span> : <div className="knowledge-update-count">
        <span role="alert">{revealControls(error!)}</span>
        {!inKnowledge && <IconButton icon="x" label={t('agents.close')} onClick={() => setDismissed(error)} />}
      </div>}
    </div>}
    {summaryJob && <SummaryProgress key={summaryJob.jobId} job={summaryJob} inKnowledge={inKnowledge} />}
  </>;
}

function SummaryProgress({ job, inKnowledge }: { job: KnowledgeSummaryJob; inKnowledge: boolean }) {
  const { pending, command } = useKnowledge(); const t = useT();
  const updates = useContext(UpdateContext);
  const [dismissed, setDismissed] = useState<KnowledgeSummaryJob['status']>();
  const [error, setError] = useState('');
  const processed = job.completed + job.failed + job.skipped;
  const running = job.status === 'running';
  const retry = !running && (job.failed > 0 || processed < job.total);
  if (job.status === 'completed' && !retry && !job.error) return null;
  if (!running && dismissed === job.status && !(inKnowledge && retry)) return null;
  async function change() {
    setError(''); setDismissed(undefined);
    const reply = await command({ action: running ? 'cancelReoptimize' : 'retryReoptimize', jobId: job.jobId });
    if (!reply.ok) setError(reply.error || t('tools.failed'));
  }
  const modelText = job.thinkingLevel
    ? `${job.provider} / ${job.modelId} · ${thinkingLabel(t, job.thinkingLevel)}`
    : `${job.provider} / ${job.modelId}`;
  return <section className="knowledge-activity" data-testid="knowledge-job">
    <div className="knowledge-update-count" role="status"><strong>{t(`knowledge.job.${job.status}`)}</strong><span>{processed} / {job.total}</span></div>
    {job.current && <span>{revealControls(job.current)}</span>}
    <span className="ui-mono knowledge-model">{modelText}</span>
    <div className="knowledge-job-actions">
      <span>{t('knowledge.results', { completed: job.completed, failed: job.failed, skipped: job.skipped })}</span>
      {(running || retry) && <button type="button" className="btn small" disabled={pending || (retry && !updates?.connected)} onClick={() => void change()}
        data-testid={running ? 'knowledge-job-cancel' : 'knowledge-job-retry'}>{t(running ? 'knowledge.stop' : 'setup.retry')}</button>}
      {!running && !(inKnowledge && retry) && <IconButton icon="x" label={t('agents.close')} testId="knowledge-job-close" onClick={() => setDismissed(job.status)} />}
    </div>
    {(error || job.error) && <span role="alert">{revealControls(error || job.error!)}</span>}
  </section>;
}
