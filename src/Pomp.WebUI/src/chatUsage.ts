import { makeTranslate, type Locale, type Translate } from './i18n';
import { ACP_PROVIDER, providerLabel, type SetupState, type SetupUsage } from './setup';
import type { NoticeItem, TranscriptItem } from './state';
import { formatUsageAccountLabel, limitName, limitTimeText, limitWindowText, planLabel, reportedFraction, usageAmountText, usagePercent, usageStatusText } from './usage';

/** A local command result is not part of the engine replay. Keep the latest invocation at its place in its own chat. */
interface Entry { after?: string; notice: NoticeItem }
export interface ChatUsage {
  entries: ReadonlyMap<string, Entry>;
  /** After a failure, retry explicitly even if a lost host snapshot still says it is loading. */
  failed?: boolean;
  pending?: { id: string; post: boolean; acknowledged: boolean; baseline?: SetupUsage };
}

export function requestChatUsage(current: ChatUsage | undefined, id: string, owner: string, after: string | undefined, setup: SetupState | null, t: Translate): ChatUsage {
  const loading = setup?.usageLoading === true && !current?.failed;
  const pending = current?.pending ?? { id, post: !loading, acknowledged: loading, baseline: setup?.usage };
  const key = `usage:${pending.id}`;
  if (current?.entries.get(owner)?.notice.key === key) return current;
  const entries = new Map(current?.entries);
  entries.set(owner, { after, notice: { kind: 'notice', key, level: 'info', message: t('setup.usage.loading') } });
  return { pending, entries };
}

export function finishChatUsage(current: ChatUsage, message: string, error: boolean): ChatUsage {
  const entries = new Map(current.entries);
  const notice: NoticeItem = { kind: 'notice', key: `usage:${current.pending!.id}`, level: error ? 'error' : 'info', format: 'pre', message };
  for (const [owner, entry] of entries) if (entry.notice.key === notice.key) entries.set(owner, { ...entry, notice });
  return { entries, failed: error };
}

/** Consume ordered host snapshots, even when the acknowledgement and completion reach React in a single batch. */
export function receiveChatUsage(current: ChatUsage, setup: SetupState, replyId: string | undefined, error: string | undefined, locale: Locale, at: number): ChatUsage {
  const pending = current.pending!;
  const own = replyId === pending.id;
  if (own && error) return finishChatUsage(current, error, true);
  if (!own && !pending.acknowledged) return current;
  const usage = setup.usage;
  // A failed fetch retains the last good report and its timestamp. A revision advances even if the timestamp did not.
  if (!setup.usageLoading && usage && (usage.revision !== undefined ? usage.revision !== pending.baseline?.revision
    : usage.error || !pending.baseline || usage.fetchedAt !== pending.baseline.fetchedAt)) {
    if (!usage.error) return finishChatUsage(current, formatChatUsage(usage, setup, locale, at), false);
    // A native refresh failure retains old native rows. Only the independent CLI report is fresh.
    const reports = usage.reports.filter(report => report.provider === ACP_PROVIDER);
    const message = reports.length ? usage.error + '\n' + formatChatUsage({ reports }, setup, locale, at) : usage.error;
    return finishChatUsage(current, message, true);
  }
  // Capture the baseline on the ACK: the previous fetch may have completed between the click and this one starting.
  return own ? { ...current, pending: { ...pending, acknowledged: true, baseline: setup.usageLoading ? setup.usage : pending.baseline } } : current;
}

function formatChatUsage(usage: SetupUsage, setup: SetupState, locale: Locale, at: number): string {
  const t = makeTranslate(locale);
  const lines: string[] = [];
  for (const report of usage.reports) {
    if (!report.limits.length) continue;
    const provider = providerLabel(report.provider, setup.providers?.find(row => row.id === report.provider)?.name);
    const account = formatUsageAccountLabel(report, usage.reports);
    lines.push([provider, report.plan && t('usage.plan', { plan: planLabel(report.plan) }), account].filter(Boolean).join(' · '));
    for (const limit of report.limits) {
      const name = limitName(t, limit);
      const fraction = reportedFraction(limit);
      const percent = fraction === undefined ? undefined : t('slash.usageUsed', { amount: usagePercent(fraction) });
      const amount = limit.unit === 'percent' && percent ? undefined : usageAmountText(limit, locale, t);
      lines.push('  ' + [name, limitWindowText(t, limit), percent, amount,
        !percent && !amount && usageStatusText(limit, t, at), limitTimeText(limit, at, locale, t)].filter(Boolean).join(' · '));
    }
  }
  if (usage.unreportedProviders?.includes(ACP_PROVIDER)) lines.push(t('meter.quotaAcpFailed'));
  for (const provider of usage.reauthProviders ?? []) {
    lines.push(`${providerLabel(provider, setup.providers?.find(row => row.id === provider)?.name)} · ${t('meter.quotaReauth')}`);
  }
  const time = usage.fetchedAt === undefined ? undefined : t('setup.usage.updated', { time: new Date(usage.fetchedAt).toLocaleString(locale) });
  const heading = [t('slash.usageTitle'), time].filter(Boolean).join(' · ');
  return `${heading}\n${lines.length ? lines.join('\n') : t('slash.usageEmpty')}`;
}

export function withChatUsage(items: TranscriptItem[], entry: Entry | undefined): TranscriptItem[] {
  if (!entry) return items;
  const index = entry.after === undefined ? 0 : items.findLastIndex(item => item.key === entry.after) + 1 || items.length;
  return items.toSpliced(index, 0, entry.notice);
}
