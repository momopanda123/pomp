import { memo, useMemo } from 'react';
import { formatCount, formatDuration } from '../format';
import { useLocale, useT } from '../i18n';
import type { AssistantItem, TeamMessageItem, UserItem } from '../state';

const clocks = new Map<string, Intl.DateTimeFormat>();
function clock(locale: string): Intl.DateTimeFormat {
  let format = clocks.get(locale);
  if (!format) clocks.set(locale, format = new Intl.DateTimeFormat(locale, { hour: '2-digit', minute: '2-digit' }));
  return format;
}

export const BubbleMeta = memo(function BubbleMeta({ item }: { item: UserItem | AssistantItem | TeamMessageItem }) {
  const t = useT();
  const locale = useLocale();
  const stamp = item.timestamp;
  const time = useMemo(() => {
    if (typeof stamp !== 'number' || !Number.isSafeInteger(stamp) || stamp <= 0 || stamp > 8640000000000000) return null;
    const date = new Date(stamp);
    return <time dateTime={date.toISOString()} title={date.toLocaleString(locale)}>{clock(locale).format(date)}</time>;
  }, [stamp, locale]);
  const turn = item.kind === 'assistant' ? item.turnBenchmark : undefined;
  const hasCall = item.kind === 'assistant' && (item.outputTokens != null || item.generationDurationMs != null);
  // Never divide a single call's tokens by a turn's duration or vice versa.
  const ms = hasCall ? item.generationDurationMs : turn?.generationDurationMs;
  const tokens = hasCall ? item.outputTokens : turn?.outputTokens;
  const duration = typeof ms === 'number' && Number.isFinite(ms) && ms > 0 ? ms : undefined;
  const count = typeof tokens === 'number' && Number.isSafeInteger(tokens) && tokens > 0 ? tokens : undefined;
  const rate = count !== undefined && duration !== undefined ? count * 1000 / duration : NaN;
  const estimated = hasCall && item.estimated === true;
  const prefix = estimated ? '≈' : '';
  // A prompt spanning several tool calls may have a measured total but no per-message counts.
  const total = estimated && turn?.outputTokens != null
    ? `${t('benchmark.turnElapsed', { time: formatDuration(turn.durationMs) })} · ${t('benchmark.output', { count: formatCount(turn.outputTokens) })}`
    : undefined;
  const hint = estimated ? t('benchmark.estimated') + (total ? `\n${total}` : '') : undefined;
  return <span className="bubble-meta" data-find-skip>
    {time}
    {item.kind === 'assistant' && item.done && <span className="bubble-performance"
      title={turn ? t('benchmark.turnElapsed', { time: formatDuration(turn.durationMs) }) : undefined}>
      {duration !== undefined && <span>{t('msg.generationTime', { time: formatDuration(duration) })}</span>}
      <span title={Number.isFinite(rate) ? hint : t('benchmark.unavailable')}>{t('benchmark.speed', { speed: Number.isFinite(rate) ? prefix + rate.toFixed(1) : '—' })}</span>
      {count !== undefined && <span title={hint}>{t('benchmark.output', { count: prefix + formatCount(count) })}</span>}
    </span>}
  </span>;
});
