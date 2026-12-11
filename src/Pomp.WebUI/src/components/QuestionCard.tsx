import { memo, useLayoutEffect, useRef, useState } from 'react';
import { formatDuration } from '../format';
import { useT } from '../i18n';
import { useFindReveal } from '../findReveal';
import type { QuestionExchange } from '../questionExchange';
import type { ToolItem } from '../state';
import { Icon } from './Icon';
import { RichOptionText } from './RichOptionText';

/** Taller than this, the questions and answers fold to this height behind a "Show more" toggle. */
const FOLD_PX = 200;

/**
 * A question the model asked through a tool (an `ask` form or the edit-plan card): what was asked and what the user answered.
 * It opens once answered; while the request card below waits for the answer, it stays one line, so the questions are not shown twice.
 */
export const QuestionCard = memo(function QuestionCard({ item, exchange }: { item: ToolItem; exchange: QuestionExchange }) {
  const t = useT();
  const [chosen, setChosen] = useState<boolean | null>(null);
  const open = chosen ?? exchange.answered;
  const [full, setFull] = useState(false);
  const [long, setLong] = useState(false);
  const bodyRef = useRef<HTMLDivElement>(null);
  useFindReveal(item.key, () => { setChosen(true); setFull(true); });

  useLayoutEffect(() => {
    const body = bodyRef.current;
    if (!body) return;
    // The folded body keeps its full scroll height: the toggle stays while it is unfolded, so it can fold again.
    const measure = (): void => setLong(body.scrollHeight > FOLD_PX + 1);
    measure();
    const observer = new ResizeObserver(measure);
    observer.observe(body);
    return () => observer.disconnect();
  }, [open, exchange]);

  const folded = long && !full;
  const running = item.state === 'running';
  const stopped = item.state === 'interrupted' || exchange.notice === 'dialog.outcome.cancelled';
  const statusLabel = stopped ? t('tool.interrupted') : t(`tool.${item.state}`);
  const lead = exchange.intro.split('\n')[0] || exchange.rows[0]?.question || '';
  return (
    // A closed or folded body is searched from the item's data (toolBodyTexts) and unfolds when the search lands in it.
    <div className={`tool question-tool ${stopped ? 'interrupted' : item.state}`} data-testid="question-tool" data-find-collapsed={open && !folded ? undefined : ''}>
      <button type="button" className="tool-head" aria-expanded={open} onClick={() => setChosen(!open)}>
        <span className="tool-status" role="img" aria-label={statusLabel} title={statusLabel}>
          {running ? <span className="spinner" /> : stopped ? <Icon name="stop" size={9} /> : <Icon name="check" size={12} />}
        </span>
        <Icon name="question" size={12} className="question-tool-icon" />
        <span className="tool-name">{t(exchange.kind === 'editPlan' ? 'qa.editPlan.title' : 'dialog.title')}</span>
        <span className="tool-summary" title={open ? undefined : lead}>{open ? '' : lead}</span>
        {item.durationMs !== undefined && <span className="tool-duration">{formatDuration(item.durationMs)}</span>}
        <Icon name="chevron" size={12} className={open ? 'chevron open' : 'chevron'} />
      </button>
      {open && (
        <div ref={bodyRef} className={folded ? 'tool-body qa-body folded' : 'tool-body qa-body'} data-testid="question-body" data-find-skip={folded ? '' : undefined}>
          {exchange.intro && <p className="qa-intro">{exchange.intro}</p>}
          <dl className="qa-list">
            {exchange.rows.map((row, index) => {
              const picked = row.options?.some(option => option.chosen) ?? false;
              const answer = row.answer ?? (picked || exchange.raw ? null : exchange.answered ? t('qa.noAnswer') : t('qa.waiting'));
              return (
                <div className="qa-row" key={index}>
                  <dt className="qa-question">{row.question}</dt>
                  <dd className="qa-answers">
                    {row.options && (
                      <ul className="qa-options">
                        {row.options.map((option, at) => (
                          <li key={at} className={option.chosen ? 'chosen' : undefined} data-testid={option.chosen ? 'question-chosen' : undefined}>
                            <span className="qa-mark">{option.chosen ? <Icon name="check" size={12} /> : '·'}</span>
                            <RichOptionText text={option.text} />
                          </li>
                        ))}
                      </ul>
                    )}
                    {answer !== null && (
                      <div className={row.answer === null ? 'qa-answer none' : 'qa-answer'} data-testid="question-answer">{answer}</div>
                    )}
                  </dd>
                </div>
              );
            })}
          </dl>
          {exchange.notice && <div className="qa-notice">{t(exchange.notice)}</div>}
          {exchange.raw && <div className="qa-raw">{exchange.raw}</div>}
        </div>
      )}
      {open && long && (
        <button type="button" className="qa-fold" aria-expanded={full} data-testid="question-fold" onClick={() => setFull(!full)}>
          {t(full ? 'qa.less' : 'qa.more')}
        </button>
      )}
    </div>
  );
});
