import { useEffect, useId, useMemo, useRef } from 'react';
import { useT } from '../i18n';
import { send, type ModelInfo } from '../protocol';
import { EditorModelSection } from './EditorModelSection';
import { ACP_PROVIDER, isProviderId, type SetupState } from '../setup';
import { useRetireSeenOnLeave, type SetupCommands, type Slot } from '../setupCommands';
import { claimUsageRequest } from '../usage';
import { AccountsSection, type ListState } from './AccountsSection';
import { ApiKeySection } from './ApiKeySection';
import { Icon } from './Icon';
import { CONSOLE_TAG, LoginCard } from './LoginCard';
import { Note } from './Note';
import { USAGE_REPLY_TIMEOUT_MS } from '../usage';
import { ProvidersSection } from './ProvidersSection';
import { revealControls } from './RevealControls';
import { useRefreshOnShow } from '../useRefreshOnShow';

interface SetupPanelProps {
  /** Latest `setup/state` of the host; null until the first one arrives. */
  setup: SetupState | null;
  /** The setup commands of the Accounts, Remote and Agents pages (one for all, created in `App`). */
  cmd: SetupCommands;
  sessionModel?: ModelInfo;
  acp: boolean;
  /** The engine failed because omp has no model provider: this panel is the main content and cannot be closed. */
  required: boolean;
  /** /login opens the provider chooser; normal Accounts navigation keeps its disclosure preferences. */
  showSignIn?: boolean;
  /** omp is running: its models can be listed and switched. */
  connected: boolean;
  locale: string;
  /** A permission request or question is open above this panel: keep focus and clicks out of it. */
  inert: boolean;
  /** The account tab is a page, never a closable modal. */
  /** Opens the Remote tab (another PC's models): offered on the first-run page, where a PC without internet starts. */
  onOpenRemote?: () => void;
  /** Incremented when the active Accounts tab header is clicked again: scrolls the body back to the top. */
  scrollTopSeq?: number;
}

/** What this page posts through the shared commands: an answer the user has seen here is forgotten when the page goes off screen. */
const ACCOUNT_SLOTS: readonly Slot[] = ['refresh', 'providers', 'usage', 'login', 'cancel', 'answer', 'saveKey', 'removeKey', 'saveLocalServer', 'removeLocalServer', 'accountModels', 'setEditorModel', 'setModelRole', 'resolveEditorModel', 'logout'];
const RESTART_SLOTS: readonly Slot[] = ['saveKey', 'removeKey', 'saveLocalServer', 'removeLocalServer', 'logout'];

/**
 * Accounts: connected accounts with their usage, adding an account (sign-in in the browser, no terminal), connecting
 * with an API key, and the editor-only model preference (chat model/thinking stay in the composer). It is the main content while omp cannot start for lack of a model provider
 * (first run: a short intro and popular providers as big buttons), and the account tab's full-height page otherwise.
 *
 * Secrets — an API key, the answer to a sign-in prompt — exist only in the inputs that take them and in the one command that
 * carries them; they are cleared as soon as that is posted and are never put into reducer state, storage, a log message or an
 * error text.
 */
export function SetupPanel({ acp, setup, cmd, sessionModel, required, showSignIn, connected, locale, inert, scrollTopSeq = 0, onOpenRemote }: SetupPanelProps) {
  const t = useT();
  const id = useId();
  const panelRef = useRef<HTMLElement>(null);
  const bodyRef = useRef<HTMLDivElement>(null);
  const { post, feedback } = cmd;

  const loadProviders = (): void => {
    post('providers', (requestId) => ({ requestId, action: 'listProviders' }));
  };
  const loadUsage = (): void => {
    post('usage', (requestId) => ({ requestId, action: 'listUsage' }), undefined, USAGE_REPLY_TIMEOUT_MS);
  };

  // First show (mount only): ask the host for fresh state and the provider list (which is where the signed-in accounts come from),
  // and for usage unless it is recent. The host also posts state on its own; this makes sure the panel is current.
  useRefreshOnShow(true, () => {
    post('refresh', (requestId) => ({ requestId, action: 'refresh' }));
    loadProviders();
    // Accounts mounts on each activation. Guard effect replay without changing the host-driven first-run flow.
    if (!required && claimUsageRequest(setup?.usage, setup?.usageLoading === true, Date.now())) loadUsage();
  });

  const usageAnswer = feedback('usage');
  const usageBusy = setup?.usageLoading === true || usageAnswer.pending;

  // A lookup started before sign-in cannot include the new account. Wait for it before requesting the new limits.
  const loginState = setup?.login.state;
  const previousLogin = useRef(loginState);
  useEffect(() => {
    if (previousLogin.current === 'running' && loginState === 'succeeded' && !required) {
      if (usageBusy) return;
      loadUsage();
    }
    previousLogin.current = loginState;
  }, [loginState, usageBusy, required]);

  // ---- Providers / accounts ----
  const providers = setup?.providers;
  const providersAnswer = feedback('providers');
  const providersError = setup?.providersError ?? (!providers ? providersAnswer.error : undefined);
  const listState: ListState = providers && (providers.length !== 1 || providers[0]?.id !== ACP_PROVIDER || (providersAnswer.done && !providersError)) ? 'ready' : providersError || providersAnswer.done ? 'error' : 'loading';
  const signIns = useMemo(() => providers?.filter((provider) => provider.kind !== 'apiKey') ?? [], [providers]);
  const consoleFallback = listState !== 'loading' && !signIns.some(provider => provider.available);
  const hasAccount = providers?.some(provider => provider.authenticated) || (setup?.keys.length ?? 0) > 0 || (setup?.localServers.length ?? 0) > 0;

  // ---- Sign in ----
  const login = setup?.login;
  const loginAnswer = feedback('login');
  const loginBusy = login?.state === 'running' || loginAnswer.pending;
  const signIn = (provider: string): void => {
    if (!isProviderId(provider)) return;
    post('login', (requestId) => ({ requestId, action: 'login', provider }), provider);
  };
  const signInConsole = (provider?: string): void => {
    post('login', (requestId) => (provider ? { requestId, action: 'loginConsole', provider } : { requestId, action: 'loginConsole' }), CONSOLE_TAG);
  };
  // A sign-in that is still running when the page goes off screen keeps its command: its result is shown on return.
  useRetireSeenOnLeave(cmd, ACCOUNT_SLOTS, (slot) => slot === 'login' && login?.state === 'running');

  // Scroll the Accounts pane to the top whenever a change triggers (or repeats) the restart notice, or the active Accounts tab is clicked.
  const restartRecommended = setup?.restartRecommended === true;
  const restartActionKey = RESTART_SLOTS.map((slot) => (feedback(slot).done ? cmd.sent[slot]?.requestId ?? '' : '')).join('|');
  const prevRestart = useRef(restartRecommended);
  const prevRestartAction = useRef(restartActionKey);
  const prevScrollTopSeq = useRef(scrollTopSeq);
  useEffect(() => {
    const becameRecommended = !prevRestart.current && restartRecommended;
    const repeatedWhileRecommended = restartRecommended && restartActionKey !== prevRestartAction.current;
    const tabReclicked = scrollTopSeq !== prevScrollTopSeq.current;
    prevRestart.current = restartRecommended;
    prevRestartAction.current = restartActionKey;
    prevScrollTopSeq.current = scrollTopSeq;
    if (!becameRecommended && !repeatedWhileRecommended && !tabReclicked) return;
    const scrollToTop = (): void => {
      const body = bodyRef.current;
      if (!body) return;
      body.scrollTo?.({ top: 0 });
      body.scrollTop = 0;
    };
    scrollToTop();
    const frame = window.requestAnimationFrame(scrollToTop);
    return () => window.cancelAnimationFrame(frame);
  }, [restartRecommended, restartActionKey, scrollTopSeq]);

  const refreshAnswer = feedback('refresh');
  const showAccounts = !required || hasAccount;
  const accountsSection = setup && showAccounts ? <AccountsSection setup={setup} cmd={cmd} state={listState}
    usageBusy={usageBusy} usageError={usageAnswer.error} locale={locale} inert={inert}
    onRefreshUsage={() => { if (!usageBusy) loadUsage(); }} /> : null;
  const editorSection = setup && !acp ? <EditorModelSection setup={setup} cmd={cmd} sessionModel={sessionModel} connected={connected} inert={inert} defaultCollapsed={required} /> : null;
  const loginCard = login && <LoginCard login={login} providers={providers} cmd={cmd} inert={inert} onSignIn={signIn} onConsole={signInConsole} consoleFallback={consoleFallback} />;

  return (
    <div className={required ? 'setup-page required' : 'setup-page'} inert={inert || undefined}>
      <section className="setup-panel" ref={panelRef} aria-labelledby={`${id}-title`} tabIndex={-1} data-testid="setup-panel">
        {/* The tab already says 계정: the title row is only seen on the first-run page (it still names the panel for screen readers). */}
        <div className={required ? 'setup-head' : 'setup-head sr-only'}>
          <span id={`${id}-title`} className="setup-title">
            {required ? t('setup.titleRequired') : t('setup.title')}
          </span>
        </div>

        <div className="setup-body" ref={bodyRef}>
          {setup?.restartRecommended && (
            <div className="setup-notice" role="status" data-testid="setup-restart">
              <Icon name="info" size={13} />
              <span className="setup-notice-text">{t('setup.restartNotice')}</span>
              <button type="button" className="btn primary" disabled={!connected || inert} onClick={() => send('bridge/restart', {})}>
                <Icon name="restart" size={12} />
                {t('setup.restart')}
              </button>
            </div>
          )}

          {required && onOpenRemote && (
            <div className="setup-notice" role="note" data-testid="setup-remote-hint">
              <Icon name="remote" size={13} />
              <span className="setup-notice-text">{t('setup.remoteHint')}</span>
              <button type="button" className="btn subtle" data-testid="setup-remote-open" disabled={inert} onClick={onOpenRemote}>{t('setup.remoteOpen')}</button>
            </div>
          )}

          {!setup && (
            <div className="setup-loading" role={refreshAnswer.error ? 'alert' : 'status'}>
              {refreshAnswer.error ? <Icon name="error" size={12} /> : <span className="spinner" aria-hidden="true" />}
              <span className="setup-running-text">{refreshAnswer.error ? revealControls(refreshAnswer.error) : t('setup.loading')}</span>
              {!refreshAnswer.pending && (
                <button type="button" className="btn subtle" onClick={() => post('refresh', (requestId) => ({ requestId, action: 'refresh' }))}>
                  {t('setup.reload')}
                </button>
              )}
            </div>
          )}

          {setup && login && (
            <>
              {/* Both sections use the same list. Its recovery must stay accessible even when both are collapsed. */}
              {(providersError || listState === 'error') && (
                <div className="setup-stack" data-testid="providers-error">
                  <Note tone="error" text={t('setup.add.failed')} detail={providersError} />
                  <div className="setup-actions">
                    <button type="button" className="btn subtle" data-testid="providers-retry" disabled={inert || providersAnswer.pending}
                      aria-busy={providersAnswer.pending || undefined} onClick={loadProviders}>
                      {providersAnswer.pending && <span className="spinner" aria-hidden="true" />}
                      {t('setup.retry')}
                    </button>
                  </div>
                </div>
              )}
              {!required && <>{accountsSection}{editorSection}</>}

              <ProvidersSection
                signIns={signIns}
                revealOnMount={showSignIn}
                loading={listState === 'loading'}
                required={required}
                busy={loginBusy}
                inert={inert}
                onSignIn={signIn}
                onConsole={consoleFallback ? () => signInConsole() : undefined}
              />

              {!required && loginCard}

              <ApiKeySection setup={setup} cmd={cmd} locale={locale} inert={inert} defaultOpen={!hasAccount && (providers !== undefined || required)} />

              {required && <>{loginCard}{accountsSection}{editorSection}</>}

            </>
          )}
        </div>
      </section>
    </div>
  );
}
