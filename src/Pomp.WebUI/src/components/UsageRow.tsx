import { useRemainingQuota } from '../hooks';
import { useT } from '../i18n';
import type { UsageLimit } from '../protocol';
import { limitName, limitStatus, limitTimeText, limitWindowText, quotaGauge, windowLabel } from '../usage';
import { plainControls, revealControls } from './RevealControls';

/**
 * One limit of an account: its label and window, how much is used as a bar coloured by status (ok / warning / exhausted), and when
 * it resets in local time. Everything the host wrote is shown as text.
 */
export function UsageRow({ limit, now, locale, badge, observedAt, grouped }: { limit: UsageLimit; now: number; locale: string; badge?: string; observedAt?: string; grouped?: boolean }) {
  const t = useT();
  const remaining = useRemainingQuota();
  const { fraction, text } = quotaGauge(limit, observedAt, now, remaining, locale, t);
  const status = limitStatus(limit, now, observedAt);
  const name = grouped && limit.window ? windowLabel(t, limit.window) : limitName(t, limit);
  // The window is a second piece of text only when the label says something else already (otherwise it is the name).
  const windowText = limitWindowText(t, limit);
  const percent = fraction === undefined ? undefined : fraction * 100;
  const reset = limitTimeText(limit, now, locale, t);

  return (
    <div className={`usage-row ${status}`} data-testid="usage-row" data-status={status}>
      <div className="usage-line">
        <span className="usage-name">
          {revealControls(name)}
          {windowText && <span className="usage-window">{revealControls(windowText)}</span>}
          {badge && <span className="usage-badge">{badge}</span>}
        </span>
        <span className="usage-value" data-testid="usage-value">
          {revealControls(text)}
        </span>
      </div>
      {percent !== undefined && (
        <div className="usage-bar" role="progressbar" aria-valuemin={0} aria-valuemax={100} aria-valuenow={percent} aria-valuetext={text} aria-label={plainControls(t(remaining ? 'usage.remainingProgress' : 'usage.progress', { name }))}>
          <span className="usage-fill" style={{ width: `${percent}%` }} />
        </div>
      )}
      {reset && (
        <div className="usage-reset" data-testid="usage-reset">
          {reset}
        </div>
      )}
    </div>
  );
}
