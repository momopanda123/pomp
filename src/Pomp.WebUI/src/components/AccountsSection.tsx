import { useEffect, useId, useMemo, useRef, useState } from 'react';
import { useUsageNow } from '../hooks';
import { useT } from '../i18n';
import { send, type SetupProviderAccount, type UsageReport } from '../protocol';
import { ACP_PROVIDER, needsAccountRestart, providerLabel, providerName, type AccountKind, type SetupState } from '../setup';
import { LOGOUT_REPLY_TIMEOUT_MS, type SetupCommands } from '../setupCommands';
import { Icon } from './Icon';
import { Note } from './Note';
import { plainControls, revealControls } from './RevealControls';
import { LimitSummary, SubscriptionUsage } from './SubscriptionUsage';
import { useKnowledgeUpdate } from './tools/KnowledgeUpdateDialog';
import { SectionRefresh, useRememberedOpen, ViewSection } from './ViewSection';
import { formatUsageAccountLabel, tightestLimit } from '../usage';
import { Badge } from './ui';

/** "구독" (an engine sign-in) or "API 키" (a saved or environment key): the only thing said about how an account is connected. */
export function AccountKindBadge({ kind, testId }: { kind: AccountKind; testId?: string }) {
  const t = useT();
  return <Badge tone={kind === 'subscription' ? 'info' : 'neutral'} icon={kind === 'apiKey' ? 'key' : undefined} testId={testId}>{t(kind === 'subscription' ? 'ui.sub' : 'ui.apiKey')}</Badge>;
}

export type ListState = 'loading' | 'ready' | 'error';

interface AccountsSectionProps {
  setup: SetupState;
  /** The account panel's commands: a sign-out is posted through it and its answer is read from it. */
  cmd: SetupCommands;
  /** Whether the provider list (which says who is signed in) is loading, ready or failed. */
  state: ListState;
  /** A usage request is running (the host's flag, or this page's command waiting for its answer). */
  usageBusy: boolean;
  /** The answer to the page's own `listUsage` was an error. */
  usageError?: string;
  locale: string;
  inert: boolean;
  onRefreshUsage: () => void;
}

interface Account {
  /** Unique row key (`${providerId}:${credentialId}` when stored account id is known). */
  rowKey: string;
  /** Stable DOM test-id suffix: `providerId` when only one row exists for that provider, else `${providerId}-${credentialId}`. */
  testKey: string;
  /** Storage key for disclosure preference. */
  openKey: string;
  id: string;
  /** Stored omp credential row id for per-account sign-out. */
  credentialId?: number;
  /** Whether this stored account is currently active when multiple accounts exist for the provider. */
  active?: boolean;
  /** Whether the provider currently has more than one stored account row. */
  multiAccount?: boolean;
  /** Display label for this specific account (email / org / plan). */
  accountLabel?: string;
  /** The tab's display name (providerLabel). */
  name: string;
  /** Unknown while the provider is not listed: usage alone does not say how the account signed in. */
  kind?: AccountKind;
  /** Signed in as far as the provider list knows: a row that only has usage numbers has nothing to sign out of. */
  authenticated: boolean;
  reauth?: boolean;
  reports: UsageReport[];
}

function normalizeMatchText(value: string): string {
  return value.trim().toLowerCase();
}

function isGenericCredentialLabel(label: string): boolean {
  return /^(?:oauth credential|api key)?\s*#\d+$/i.test(label.trim());
}

function reportMatchesAccountById(report: UsageReport, stored: SetupProviderAccount): boolean {
  if (report.credentialId !== undefined && report.credentialId === stored.credentialId) return true;
  if (report.credentialIds?.includes(stored.credentialId)) return true;
  return false;
}

function reportMatchesAccountFallback(report: UsageReport, stored: SetupProviderAccount, providerReports: readonly UsageReport[]): boolean {
  if (report.credentialId !== undefined || report.credentialIds?.length) return false;

  const label = normalizeMatchText(stored.label);
  const detail = stored.detail ? normalizeMatchText(stored.detail) : '';
  const account = report.account ? normalizeMatchText(report.account) : '';
  const org = report.org ? normalizeMatchText(report.org) : '';
  const accountId = report.accountId ? normalizeMatchText(report.accountId) : '';

  if (account && org && label === `${account} (${org})`) return true;
  if (account) {
    const collides = providerReports.some((other) => other !== report && other.account && normalizeMatchText(other.account) === account);
    if (!collides && (label === account || label.startsWith(`${account} (`) || detail.includes(account))) return true;
  }
  if (accountId && (label === accountId || detail.includes(`account ${accountId}`))) return true;
  return false;
}

function logoutMatchesAccount(tag: string | undefined, account: Account): boolean {
  if (!tag) return false;
  if (tag === account.rowKey) return true;
  return account.credentialId === undefined && tag.startsWith(`${account.id}:`);
}

/**
 * Sign out of an account (or, when `credentialId` is absent, every stored sign-in of the provider).
 * "Sign out" asks first, inline under the row's head (Cancel has the focus, Esc closes it), then posts `logout`.
 */
function AccountLogout({ account, cmd, disabled }: { account: Account; cmd: SetupCommands; disabled: boolean }) {
  const t = useT();
  const [asking, setAsking] = useState(false);
  const opener = useRef<HTMLButtonElement>(null);
  const cancel = useRef<HTMLButtonElement>(null);
  const answer = logoutMatchesAccount(cmd.sent.logout?.tag, account) ? cmd.feedback('logout') : undefined;
  const pending = answer?.pending === true;
  // One sign-out at a time, whichever row asked for it.
  const busy = cmd.feedback('logout').pending;
  const displayName = account.accountLabel && account.credentialId !== undefined ? `${account.name} (${account.accountLabel})` : account.name;
  const title = t('setup.accounts.logoutTitle', { name: displayName });
  const question = t(account.multiAccount ? 'setup.accounts.logoutQuestionSingle' : 'setup.accounts.logoutQuestion');

  useEffect(() => {
    if (asking) cancel.current?.focus();
  }, [asking]);

  // A disabled button cannot keep the focus: it comes back when the answer is in, this row is still there and the user has not gone elsewhere.
  const wasPending = useRef(false);
  useEffect(() => {
    if (wasPending.current && !pending && document.hasFocus() && (document.activeElement === document.body || document.activeElement === opener.current)) opener.current?.focus();
    wasPending.current = pending;
  }, [pending]);

  const close = (): void => {
    setAsking(false);
    opener.current?.focus();
  };
  const confirm = (): void => {
    setAsking(false);
    cmd.post(
      'logout',
      (requestId) => ({
        requestId,
        action: 'logout',
        provider: account.id,
        ...(account.credentialId !== undefined ? { credentialId: account.credentialId } : {}),
      }),
      account.rowKey,
      LOGOUT_REPLY_TIMEOUT_MS,
    );
  };

  return (
    <>
      <button
        ref={opener}
        type="button"
        className="btn subtle small acct-logout"
        data-testid={`logout-${account.testKey}`}
        disabled={disabled || busy}
        aria-busy={pending || undefined}
        aria-expanded={asking}
        aria-label={pending ? undefined : plainControls(title)}
        onClick={() => setAsking(true)}
      >
        {pending ? (
          <>
            <span className="spinner" aria-hidden="true" />
            {t('setup.accounts.loggingOut')}
          </>
        ) : (
          t('setup.accounts.logout')
        )}
      </button>
      {asking && (
        <div
          className="acct-confirm"
          role="group"
          aria-label={plainControls(title)}
          data-testid={`logout-confirm-${account.testKey}`}
          // A click on its text leaves the focus inside, so Esc still closes it (instead of moving to the composer).
          tabIndex={-1}
          onKeyDown={(event) => {
            if (event.key === 'Escape' && !event.nativeEvent.isComposing) {
              event.preventDefault();
              event.stopPropagation();
              close();
            }
          }}
        >
          <span className="acct-confirm-title">{revealControls(title)}</span>
          <span className="acct-confirm-question">{question}</span>
          <div className="ui-form-actions">
            <button ref={cancel} type="button" className="btn subtle small" data-testid={`logout-cancel-${account.testKey}`} onClick={close}>
              {t('dialog.cancel')}
            </button>
            <button type="button" className="btn small danger" data-testid={`logout-yes-${account.testKey}`} disabled={disabled || busy} onClick={confirm}>
              {t('setup.accounts.logout')}
            </button>
          </div>
        </div>
      )}
      {answer?.error && <div className="acct-note"><Note tone="error" text={answer.error} onDismiss={() => cmd.clear('logout')} /></div>}
      {answer?.done && (
        <span className="hint warn acct-note" role="status" data-testid={`logout-still-${account.testKey}`}>
          {t('setup.accounts.stillSignedIn')}
        </span>
      )}
    </>
  );
}

/**
 * One connected account: the head (name, kind, address, sign-out) opens and closes its usage like a section. The current model's
 * provider is open until the viewer chooses; a closed account names its tightest limit in the head.
 */
function AccountItem({ account, allReports, cmd, disabled, current, modelId, loading, now, locale }: { account: Account; allReports: readonly UsageReport[]; cmd: SetupCommands; disabled: boolean; current: boolean; modelId: string | undefined; loading: boolean; now: number; locale: string }) {
  const t = useT(); const bodyId = useId();
  const [open, setOpen] = useRememberedOpen(account.openKey, current);
  const emails = [...new Set(account.reports.map((report) => formatUsageAccountLabel(report, allReports)).filter((value): value is string => !!value))];
  const headLabel = account.accountLabel ?? (emails.length === 1 ? emails[0] : undefined);
  const hasBody = account.reports.length > 0 || loading;
  const top = tightestLimit(account.reports, account.id, modelId, now);
  const passiveLogout = !account.authenticated && logoutMatchesAccount(cmd.sent.logout?.tag, account) ? cmd.feedback('logout') : undefined;
  return (
    <li className="acct" data-testid={`account-${account.testKey}`} data-provider={account.id} data-credential-id={account.credentialId}>
      <div className="acct-head">
        <button type="button" className="acct-toggle" data-testid={`account-toggle-${account.testKey}`} aria-expanded={hasBody ? open : undefined} aria-controls={hasBody ? bodyId : undefined}
          disabled={!hasBody} title={t(open ? 'section.collapse' : 'section.expand')} onClick={() => setOpen(!open)}>
          {hasBody && <Icon name={open ? 'chevronDown' : 'chevron'} size={12} />}
          <span className="acct-who">
            <span className="acct-title">
              <span className="acct-name">{revealControls(account.name)}</span>
              {account.kind && <AccountKindBadge kind={account.kind} testId={`account-kind-${account.testKey}`} />}
              {account.multiAccount && account.active && <Badge tone="ok" icon="check" testId={`account-active-${account.testKey}`}>{t('setup.keys.active')}</Badge>}
            </span>
            {headLabel && <span className="acct-label" data-testid="account-label" title={plainControls(headLabel)}>{revealControls(headLabel)}</span>}
            {account.id === ACP_PROVIDER && !headLabel && <span className="acct-label">{t('setup.acp.signIn')}</span>}
          </span>
          {!open && top && <LimitSummary limit={top.limit} observedAt={top.report.fetchedAt} now={now} locale={locale} testId={`account-summary-${account.testKey}`} />}
          {!open && account.reports.length === 0 && loading && <span className="acct-summary usage-row unknown" role="status"><span className="acct-summary-name">{t('setup.usage.loading')}</span></span>}
          {account.reauth && !loading && <span className="acct-summary usage-row unknown" role="status"><span className="acct-summary-name">{t('meter.quotaReauth')}</span></span>}
        </button>
        {account.authenticated && <AccountLogout account={account} cmd={cmd} disabled={disabled} />}
        {passiveLogout?.error && <div className="acct-note"><Note tone="error" text={passiveLogout.error} onDismiss={() => cmd.clear('logout')} /></div>}
        {passiveLogout?.done && (
          <span className="hint warn acct-note" role="status" data-testid={`logout-still-${account.testKey}`}>
            {t('setup.accounts.stillSignedIn')}
          </span>
        )}
      </div>
      {open && hasBody && (
        <div className="acct-body" id={bodyId}>
          {account.reports.length === 0
            ? <span className="acct-usage-status ui-muted" role="status">{t('setup.usage.loading')}</span>
            : account.reports.map((report, index) => {
              const reportLabel = formatUsageAccountLabel(report, allReports);
              return (
                <div className="acct-report" key={`${report.account ?? ''}:${report.org ?? ''}:${index}`}>
                  {emails.length > 1 && reportLabel && <div className="acct-label" data-testid="account-label" title={plainControls(reportLabel)}>{revealControls(reportLabel)}</div>}
                  {report.limits.length > 0 && <SubscriptionUsage report={report} modelId={modelId} now={now} locale={locale} />}
                </div>
              );
            })}
        </div>
      )}
    </li>
  );
}

export function AccountsSection({ setup, cmd, state, usageBusy, usageError, locale, inert, onRefreshUsage }: AccountsSectionProps) {
  const t = useT();
  const titleId = useId();
  const updates = useKnowledgeUpdate();
  const restart = needsAccountRestart(setup);
  const usage = setup.usage;
  const providers = setup.providers;
  const now = useUsageNow(usage);
  const currentProvider = setup.currentModel?.provider;
  const currentModelId = setup.currentModel?.id;
  const loginState = setup.login.state;

  const allReports = useMemo(() => (providers ? usage?.reports ?? [] : []), [providers, usage]);

  const accounts = useMemo<Account[]>(() => {
    // Until the provider list arrives a usage report has only the provider's internal id: wait instead of showing that id.
    const reports = allReports;
    const matchedReports = new Set<UsageReport>();
    const savedKeys = new Set(setup.keys.map((saved) => saved.provider));
    const list: Account[] = [];

    for (const provider of providers ?? []) {
      if (!provider.authenticated) continue;
      const providerReports = reports.filter((report) => report.provider === provider.id);
      const displayName = providerLabel(provider.id, provider.name);
      const stored = provider.accounts;
      if (stored && stored.length > 0) {
        const providerReauth = usage?.reauthProviders?.includes(provider.id) === true;
        for (const entry of stored) {
          // Explicit credentialId / credentialIds matches may belong to multiple stored accounts (merged org/plan reports).
          let entryReports = providerReports.filter((report) =>
            reportMatchesAccountById(report, entry) || (!matchedReports.has(report) && reportMatchesAccountFallback(report, entry, providerReports)),
          );
          if (entryReports.length === 0 && stored.length === 1) {
            const unmatched = providerReports.filter((report) => !matchedReports.has(report)
              && (report.credentialId === undefined || report.credentialId === entry.credentialId)
              && (!report.credentialIds?.length || report.credentialIds.includes(entry.credentialId)));
            if (unmatched.length === 1) entryReports = unmatched;
          }
          for (const report of entryReports) matchedReports.add(report);
          const single = stored.length === 1;
          const kind: AccountKind = provider.kind === 'apiKey' || entry.type === 'api_key' ? 'apiKey' : 'subscription';
          const fallbackLabel = entryReports.length === 1 ? formatUsageAccountLabel(entryReports[0]!, reports) : undefined;
          const accountLabel = isGenericCredentialLabel(entry.label) && fallbackLabel ? fallbackLabel : entry.label;
          list.push({
            rowKey: `${provider.id}:${entry.credentialId}`,
            testKey: single ? provider.id : `${provider.id}-${entry.credentialId}`,
            openKey: single ? `account:${provider.id}` : `account:${provider.id}:${entry.credentialId}`,
            id: provider.id,
            credentialId: entry.credentialId,
            active: entry.active === true,
            multiAccount: !single,
            accountLabel,
            name: displayName,
            kind,
            authenticated: true,
            reauth: providerReauth && entryReports.length === 0,
            reports: entryReports,
          });
        }
        continue;
      }

      // No stored credential rows (ACP, older engine without get_logout_accounts, or env/API-key-only auth).
      const hasStoredRowsList = Array.isArray(stored);
      const apiKey = provider.kind === 'apiKey' || (hasStoredRowsList && stored.length === 0 && provider.id !== ACP_PROVIDER);
      const canSignOut = !hasStoredRowsList && !(apiKey && savedKeys.has(provider.id));
      for (const report of providerReports) matchedReports.add(report);
      list.push({
        rowKey: provider.id,
        testKey: provider.id,
        openKey: `account:${provider.id}`,
        id: provider.id,
        name: displayName,
        kind: apiKey ? 'apiKey' : 'subscription',
        authenticated: canSignOut,
        reauth: usage?.reauthProviders?.includes(provider.id),
        reports: providerReports,
      });
    }

    const unmatchedByProvider = new Map<string, UsageReport[]>();
    for (const report of reports) {
      if (matchedReports.has(report)) continue;
      const bucket = unmatchedByProvider.get(report.provider);
      if (bucket) bucket.push(report);
      else unmatchedByProvider.set(report.provider, [report]);
    }
    for (const [providerId, providerReports] of unmatchedByProvider) {
      // The host's own ACP row arrives before omp's list: a provider that is not listed yet has no known sign-in kind.
      const reportKind: AccountKind | undefined = providers?.some((provider) => provider.id === providerId) ? 'apiKey' : undefined;
      const displayName = providerLabel(providerId, providerName(providers, providerId));
      const existingCount = list.filter((account) => account.id === providerId).length;
      if (existingCount === 0 && providerReports.length === 1) {
        list.push({
          rowKey: providerId,
          testKey: providerId,
          openKey: `account:${providerId}`,
          id: providerId,
          name: displayName,
          kind: reportKind,
          authenticated: false,
          reports: providerReports,
        });
      } else {
        providerReports.forEach((report, index) => {
          const suffix = report.credentialId ?? index;
          list.push({
            rowKey: `${providerId}:report:${suffix}`,
            testKey: `${providerId}-report-${suffix}`,
            openKey: `account:${providerId}:report:${suffix}`,
            id: providerId,
            accountLabel: formatUsageAccountLabel(report, reports),
            name: displayName,
            kind: reportKind,
            authenticated: false,
            reports: [report],
          });
        });
      }
    }
    return list;
  }, [providers, allReports, usage, setup.keys]);

  // A new sign-in retires the note of an earlier sign-out (the provider may be signed in again).
  useEffect(() => {
    if (loginState === 'running') cmd.clear('logout');
  }, [loginState]);

  const updated = usage?.fetchedAt !== undefined ? new Date(usage.fetchedAt).toLocaleTimeString(locale, { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }) : undefined;
  const showTime = accounts.length > 0 && !usageBusy && updated;
  const showLoading = accounts.length > 0 && usageBusy && usage;
  // The host reports a failed fetch in the usage itself and, for this page's own command, as the answer: show the text once.
  const usageFailure = usage?.error ?? usageError;

  return (
    <ViewSection sectionKey="setup-accounts" className="setup-section acct-section" headingId={titleId} aria-labelledby={titleId} data-testid="setup-accounts" title={t('setup.accounts.title')} status={state === 'ready' ? accounts.length : undefined}
      bodyClassName="ui-flush" actions={<SectionRefresh testId="usage-refresh" label={t('setup.usage.refresh')} disabled={inert} busy={usageBusy} onClick={onRefreshUsage} />}>

      {state === 'loading' && (
        <div className="setup-loading acct-inset" role="status" data-testid="accounts-loading">
          <span className="spinner" aria-hidden="true" />
          <span className="setup-running-text">{t('setup.accounts.loading')}</span>
        </div>
      )}

      {state === 'ready' && accounts.length === 0 && <div className="ui-empty-rows acct-empty" aria-hidden="true" />}

      {accounts.length > 0 && (
        <ul className="acct-list" data-testid="account-list">
          {accounts.map((account) => (
            <AccountItem key={account.rowKey} account={account} allReports={allReports} cmd={cmd} disabled={inert || loginState === 'running'} current={account.id === currentProvider}
              modelId={account.id === currentProvider ? currentModelId : undefined} loading={usageBusy && !account.reports.length} now={now} locale={locale} />
          ))}
        </ul>
      )}

      {(showLoading || showTime || restart) && (
        <div className="ui-card-foot acct-foot">
          {showLoading && (
            <span className="hint usage-status" role="status" data-testid="usage-loading">
              <span className="spinner" aria-hidden="true" />
              {t('setup.usage.loading')}
            </span>
          )}
          {showTime && (
            <span className="hint usage-status" data-testid="usage-updated">
              <Icon name="history" size={12} />
              {t('setup.usage.updated', { time: showTime })}
            </span>
          )}
          {restart && <button type="button" className="btn small" data-testid="accounts-restart"
            disabled={inert || loginState === 'running'} onClick={() => { updates?.rearm(); send('bridge/restart', {}); }}>
            <Icon name="restart" size={12} />{t('setup.restart')}
          </button>}
        </div>
      )}
      {usageFailure && !usageBusy && <div className="acct-inset"><Note tone="error" text={t('setup.usage.failed')} detail={usageFailure} /></div>}
    </ViewSection>
  );
}
