import { Fragment } from 'react';
import { useRemainingQuota } from '../hooks';
import { useT } from '../i18n';
import type { UsageLimit, UsageReport } from '../protocol';
import { ACP_PROVIDER, providerLabel, providerName, type SetupState } from '../setup';
import { acpPool, formatUsageAccountLabel, limitName, limitStatus, limitWindowText, planLabel, quotaGauge, usageSlots } from '../usage';
import { revealControls } from './RevealControls';
import { UsageRow } from './UsageRow';

/** Only windows actually reported by the provider are rendered. */
export function SubscriptionUsage({ report, modelId, now, locale }: { report: UsageReport; modelId: string | undefined; now: number; locale: string }) {
  const t = useT();
  const slots = usageSlots(report.limits, modelId);
  const view = { now, locale, observedAt: report.fetchedAt };
  if (report.provider === ACP_PROVIDER && slots.models.length) {
    const pools = new Map<string, typeof slots.models>();
    for (const item of slots.models) {
      const pool = acpPool(item.limit.tier) ?? t('usage.slot.models');
      const group = pools.get(pool);
      if (group) group.push(item);
      else pools.set(pool, [item]);
    }
    return <div className="subscription-usage" data-testid="subscription-usage">
      {[...pools].map(([pool, group]) => {
        const first = group[0]!;
        return <Fragment key={pool}>
          <div className="usage-slot-head">{pool}{first.current && <span className="usage-badge">{t('usage.slot.current')}</span>}</div>
          {group.map(({ limit }, i) => <UsageRow key={i} limit={limit} {...view} grouped />)}
        </Fragment>;
      })}
      {[slots.session, slots.weekly, ...slots.others].map((limit, i) => limit && <UsageRow key={i} limit={limit} {...view} />)}
    </div>;
  }
  return (
    <div className="subscription-usage" data-testid="subscription-usage">
      {slots.session && <UsageRow limit={slots.session} {...view} />}
      {slots.weekly && <UsageRow limit={slots.weekly} {...view} />}
      {slots.models.length > 0 && (
        <>
          <div className="usage-slot-head">{t('usage.slot.models')}</div>
          {slots.models.map(({ limit, current }, index) => (
            <UsageRow key={`m${index}`} limit={limit} {...view} badge={current ? t('usage.slot.current') : undefined} />
          ))}
        </>
      )}
      {slots.others.map((limit, index) => (
        <UsageRow key={`o${index}`} limit={limit} {...view} />
      ))}
    </div>
  );
}

/** "Pro Lite 요금제 · user@example.com": the plan and account a report belongs to, when the provider says. */
export function reportCaption(t: ReturnType<typeof useT>, report: UsageReport, peers?: readonly UsageReport[]): string | undefined {
  const account = peers ? formatUsageAccountLabel(report, peers) : report.account;
  const parts = [report.plan ? t('usage.plan', { plan: planLabel(report.plan) }) : undefined, account].filter(Boolean);
  return parts.length > 0 ? parts.join(' · ') : undefined;
}

/** A closed account's one-line usage: its tightest limit, "주간 42%", in the limit's status colour. */
export function LimitSummary({ limit, now, locale, observedAt, testId }: { limit: UsageLimit; now: number; locale: string; observedAt?: string; testId?: string }) {
  const t = useT(), remaining = useRemainingQuota();
  const { text } = quotaGauge(limit, observedAt, now, remaining, locale, t);
  const windowText = limitWindowText(t, limit);
  return <span className={`acct-summary usage-row ${limitStatus(limit, now, observedAt)}`} data-testid={testId}><span className="acct-summary-name">{revealControls(windowText ? `${limitName(t, limit)} ${windowText}` : limitName(t, limit))}</span><strong>{revealControls(text)}</strong></span>;
}

/** Every subscription's usage, grouped by provider (the composer's usage popover). */
export function UsageOverview({ setup, provider, modelId, now, locale }: { setup: SetupState | null; provider: string | undefined; modelId: string | undefined; now: number; locale: string }) {
  const t = useT();
  const reports = setup?.usage?.reports ?? [];
  const missingAcp = setup?.usage?.unreportedProviders?.includes(ACP_PROVIDER);
  if (reports.length === 0 && !missingAcp) return null;
  const providerTotals = new Map<string, number>();
  for (const report of reports) providerTotals.set(report.provider, (providerTotals.get(report.provider) ?? 0) + 1);
  const providerSeen = new Map<string, number>();
  return (
    <ul className="usage-overview">
      {reports.map((report, index) => {
        const ordinal = (providerSeen.get(report.provider) ?? 0) + 1;
        providerSeen.set(report.provider, ordinal);
        const multi = (providerTotals.get(report.provider) ?? 0) > 1;
        const baseCaption = reportCaption(t, report, reports);
        const caption = baseCaption ?? (multi ? `#${ordinal}` : undefined);
        return (
          <li key={`${report.provider}:${report.credentialId ?? ''}:${index}`} className="usage-overview-item" data-testid="usage-overview-item">
            <div className="acct-head">
              <span className="acct-name">{revealControls(providerLabel(report.provider, providerName(setup?.providers, report.provider)))}</span>
            </div>
            {caption && <div className="acct-label" title={caption}>{revealControls(caption)}</div>}
            <SubscriptionUsage report={report} modelId={report.provider === provider ? modelId : undefined} now={now} locale={locale} />
          </li>
        );
      })}
      {missingAcp && <li className="usage-overview-item" data-testid="usage-overview-item">
        <span className="acct-name">{providerLabel(ACP_PROVIDER, providerName(setup?.providers, ACP_PROVIDER))}</span>
        <span className="hint">{t('meter.quotaAcpFailed')}</span>
      </li>}
    </ul>
  );
}
