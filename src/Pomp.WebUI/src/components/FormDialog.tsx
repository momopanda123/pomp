import { useId, useMemo, useRef, useState, type KeyboardEvent, type ReactNode } from 'react';
import {
  fieldIssue, formData, initialAnswers, isNumeric, parseForm, restoreAnswers, spansText,
  type ChoiceAnswer, type ChoiceField, type FieldAnswer, type FormAnswers, type FormBlock, type FormCard, type FormIssue, type FormSpan, type TextAnswer, type TextField,
} from '../formModel';
import { useCountdown } from '../hooks';
import { useT, type MessageKey } from '../i18n';
import type { SendFailure } from '../limits';
import { dialogTitle } from '../requestTitle';
import { composing, consume, Countdown, keyList, RequestCard, ResponseError, useAnswerChords, useArmed, type DialogResponse, type GenericDialogProps } from './Dialogs';
import { Icon } from './Icon';

const ISSUE_KEYS = {
  required: 'askForm.error.required',
  selectOne: 'askForm.error.selectOne',
  number: 'askForm.error.number',
  min: 'askForm.error.min',
  max: 'askForm.error.max',
  minLength: 'askForm.error.minLength',
  maxLength: 'askForm.error.maxLength',
  email: 'askForm.error.email',
  url: 'askForm.error.url',
  pattern: 'askForm.error.pattern',
  unavailable: 'askForm.error.unavailable',
} as const satisfies Record<FormIssue['code'], MessageKey>;

/** Input types drawn as the browser's own control; anything else (and `number`, checked by the page itself) is a text box. */
const NATIVE_INPUT = /^(?:text|search|email|url|tel|password|date|time|datetime-local|month|week|color)$/;
/** One-line boxes where Enter sends the form, as it does in an HTML form. */
const ENTER_SUBMITS = /^(?:text|search|email|url|tel|password)$/;

function Spans({ spans }: { spans: readonly FormSpan[] }) {
  return (
    <>
      {spans.map((span, index) => {
        switch (span.style) {
          case 'code': return <code key={index}>{span.text}</code>;
          case 'strong': return <strong key={index}>{span.text}</strong>;
          case 'em': return <em key={index}>{span.text}</em>;
          case 'mark': return <mark key={index}>{span.text}</mark>;
          default: return span.text;
        }
      })}
    </>
  );
}

/** A picture of the form; its alternative text when the source is not allowed or does not load. */
function Picture({ src, alt }: { src: string | null; alt: string }) {
  const t = useT();
  const [failed, setFailed] = useState(false);
  if (!src || failed) return <div className="ask-image-alt" data-testid="ask-image-alt">{alt || t('askForm.image')}</div>;
  return <img className="ask-image" src={src} alt={alt} referrerPolicy="no-referrer" draggable={false} onError={() => setFailed(true)} />;
}

function FieldLabel({ spans, required, htmlFor }: { spans: readonly FormSpan[]; required: boolean; htmlFor?: string }) {
  const t = useT();
  if (spans.length === 0 && !required) return null;
  const content = <><Spans spans={spans} />{required && <>{spans.length > 0 && ' '}<span className="ask-required">{t('askForm.required')}</span></>}</>;
  return htmlFor && spans.length > 0 ? <label className="ask-label" htmlFor={htmlFor}>{content}</label> : <div className="ask-label">{content}</div>;
}

interface ControlProps<F, A> {
  id: string;
  field: F;
  answer: A;
  invalid: boolean;
  onChange: (answer: A) => void;
}

function TextControl({ id, field, answer, invalid, onChange }: ControlProps<TextField, TextAnswer>) {
  const common = {
    id,
    value: answer.text,
    'aria-label': field.label.length === 0 ? field.question || undefined : undefined,
    'aria-invalid': invalid,
    'aria-required': field.required || undefined,
    'aria-describedby': invalid ? `${id}-err` : undefined,
    onChange: (event: { target: { value: string } }) => onChange({ text: event.target.value }),
  };
  return (
    <>
      <FieldLabel spans={field.label} required={field.required} htmlFor={id} />
      {field.multiline
        ? <textarea {...common} className="field" rows={Math.min(12, Math.max(2, field.rows))} placeholder={field.placeholder || undefined} />
        : field.type === 'range'
          ? <div className="ask-range"><input {...common} type="range" min={field.min ?? 0} max={field.max ?? 100} step={field.step ?? 1} /><output htmlFor={id}>{answer.text}</output></div>
          : <input {...common} className="field" type={NATIVE_INPUT.test(field.type) ? field.type : 'text'} inputMode={isNumeric(field) ? 'decimal' : undefined} placeholder={field.placeholder || undefined} />}
    </>
  );
}

function ChoiceControl({ id, field, answer, invalid, onChange }: ControlProps<ChoiceField, ChoiceAnswer>) {
  const t = useT();
  const otherRef = useRef<HTMLInputElement>(null);
  const described = invalid ? `${id}-err` : undefined;

  if (field.select && !field.multi) {
    return (
      <>
        <FieldLabel spans={field.label} required={field.required} htmlFor={id} />
        <select id={id} className="field" value={answer.checked[0] ?? ''} aria-label={field.label.length === 0 ? field.question || undefined : undefined}
          aria-invalid={invalid} aria-required={field.required || undefined} aria-describedby={described}
          onChange={(event) => onChange({ ...answer, checked: event.target.value === '' ? [] : [Number(event.target.value)] })}>
          {answer.checked.length === 0 && <option value="" />}
          {field.options.map((option, at) => <option key={at} value={at} disabled={option.disabled}>{spansText(option.label)}</option>)}
        </select>
      </>
    );
  }

  const type = field.multi ? 'checkbox' : 'radio';
  const toggle = (at: number): void => onChange(field.multi
    ? { ...answer, checked: answer.checked.includes(at) ? answer.checked.filter((index) => index !== at) : [...answer.checked, at].sort((a, b) => a - b) }
    : { ...answer, checked: [at], otherOn: false });
  // A chosen radio cannot be changed back by the browser: a second click (or Space) clears an answer that is not required.
  const clear = (chosen: boolean, next: ChoiceAnswer): void => { if (!field.multi && chosen && !field.required) onChange(next); };
  const pickOther = (on: boolean): void => {
    onChange(field.multi ? { ...answer, otherOn: on } : { ...answer, checked: on ? [] : answer.checked, otherOn: on });
    if (on) otherRef.current?.focus();
  };
  const typeOther = (text: string): void => {
    const on = text.trim() !== '';
    onChange({ checked: on && !field.multi ? [] : answer.checked, otherOn: on, other: text });
  };

  return (
    <>
      <FieldLabel spans={field.label} required={field.required} />
      <div className="ask-options" role={field.multi ? 'group' : 'radiogroup'} aria-label={field.question || undefined} aria-required={!field.multi && field.required ? true : undefined} aria-describedby={described}>
        {field.options.map((option, at) => {
          const chosen = answer.checked.includes(at);
          return (
            <label key={at} className={option.disabled ? 'ask-option disabled' : 'ask-option'}>
              <input type={type} name={id} checked={chosen} disabled={option.disabled} aria-invalid={invalid || undefined}
                onChange={() => toggle(at)} onClick={() => clear(chosen, { ...answer, checked: [] })} />
              <span><Spans spans={option.label} /></span>
            </label>
          );
        })}
        {field.other && (
          <div className="ask-option ask-other">
            <label className="ask-other-pick">
              <input type={type} name={id} checked={answer.otherOn} data-testid="ask-other" aria-invalid={invalid || undefined}
                onChange={(event) => pickOther(event.target.checked)} onClick={() => clear(answer.otherOn, { ...answer, otherOn: false })} />
              <span>{t('askForm.other')}</span>
            </label>
            <input ref={otherRef} type="text" className="field ask-other-text" data-testid="ask-other-text" value={answer.other} placeholder={t('askForm.otherPlaceholder')}
              aria-label={t('askForm.otherText')} aria-invalid={invalid || undefined} onChange={(event) => typeOther(event.target.value)} />
          </div>
        )}
      </div>
    </>
  );
}

function DeckCard({ card, verdict, onChange, children }: { card: FormCard; verdict: boolean | null; onChange: (verdict: boolean | null) => void; children: ReactNode }) {
  const t = useT();
  const title = card.blocks.find((block) => block.kind === 'text');
  const side = (value: boolean, label: string): ReactNode => (
    <button type="button" className={verdict === value ? 'btn primary' : 'btn'} aria-pressed={verdict === value} disabled={!card.name}
      data-testid={value ? 'ask-card-yes' : 'ask-card-no'} onClick={() => onChange(verdict === value ? null : value)}>
      {label}
    </button>
  );
  return (
    <div className="ask-card" role="group" aria-label={title ? spansText(title.spans) : card.name || undefined} data-testid="ask-card" data-verdict={verdict === null ? 'skip' : String(verdict)}>
      <div className="ask-card-body">{children}</div>
      <div className="ask-card-actions">
        {side(true, card.yes ?? t('askForm.yes'))}
        {side(false, card.no ?? t('askForm.no'))}
        <button type="button" className="btn subtle" aria-pressed={verdict === null} data-testid="ask-card-skip" onClick={() => onChange(null)}>{t('askForm.skip')}</button>
      </div>
    </div>
  );
}

/**
 * A `form` request (omp's `ask` tool): the whole form as one card. The controls are the page's own, drawn from the parsed model;
 * the form's HTML is never inserted. Submit sends the values by control name, and only once every field passes the form's rules.
 */
export function FormDialog({ request, position, total, shortcuts, onRespond, onDraftChange, onExpired }: GenericDialogProps) {
  const t = useT();
  const uid = useId();
  const cardRef = useRef<HTMLDivElement>(null);
  const armed = useArmed();
  const remaining = useCountdown(request.receivedAt, request.timeoutMs, () => onExpired(request.requestId));
  const locked = !armed || remaining === 0;
  const answered = useRef(false);
  const form = useMemo(() => parseForm(request.html ?? ''), [request.html]);
  // The draft keeps the answers while another request's card stands in for this one.
  const [held, setHeld] = useState(() => ({ form, answers: restoreAnswers(form, request.draft) ?? initialAnswers(form) }));
  const answers = held.form === form ? held.answers : initialAnswers(form);
  // Errors show once Submit was tried, then follow the answers. Not on leaving a field: an error line appearing as the pointer goes
  // down on a button would move that button away from the click.
  const [attempted, setAttempted] = useState(false);
  const [failure, setFailure] = useState<SendFailure | null>(null);

  const issues = form.fields.map((field, index) => fieldIssue(field, answers.fields[index]!));
  const invalid = issues.filter((issue) => issue !== undefined).length;

  const change = (next: FormAnswers): void => {
    setHeld({ form, answers: next });
    setFailure(null);
    onDraftChange(request.requestId, JSON.stringify(next));
  };
  const respond = (response: DialogResponse): void => {
    if (locked || answered.current) return;
    answered.current = true;
    const result = onRespond(request.requestId, response);
    if (!result.ok) {
      answered.current = false;
      setFailure(result); // the answers stay; the same request can be sent or cancelled again
    }
  };
  const cancel = (): void => respond({ cancelled: true });
  const submit = (): void => {
    if (locked || answered.current) return;
    const first = issues.findIndex((issue) => issue !== undefined);
    if (first < 0) {
      respond({ data: formData(form, answers) });
      return;
    }
    // omp fails the whole ask call on an answer that breaks the form's rules: nothing is sent until they hold.
    setAttempted(true);
    cardRef.current?.querySelector<HTMLElement>(`[data-ask-field="${first}"] :is(input, select, textarea):not(:disabled)`)?.focus();
  };
  useAnswerChords(cardRef, shortcuts, submit, cancel);

  const onCardKeyDown = (event: KeyboardEvent<HTMLDivElement>): void => {
    if (composing(event)) return;
    if (event.key === 'Escape') {
      consume(event);
      if (!event.repeat) cancel();
      return;
    }
    if (event.key !== 'Enter' || event.altKey || event.shiftKey) return;
    const target = event.target;
    if (event.ctrlKey || event.metaKey) {
      // Ctrl+Enter sends from anywhere in the card, a multi-line field included (where plain Enter is a line break).
      consume(event);
      if (!event.repeat) submit();
    } else if (target instanceof HTMLInputElement && (target.type === 'checkbox' || target.type === 'radio')) {
      // Enter picks the option like Space; it must not send a half-answered form.
      consume(event);
      if (!event.repeat) target.click();
    } else if (target instanceof HTMLInputElement && ENTER_SUBMITS.test(target.type)) {
      consume(event);
      if (!event.repeat) submit();
    }
  };

  const block = (item: FormBlock, key: number): ReactNode => {
    switch (item.kind) {
      case 'text':
        return item.heading
          ? <div key={key} className="ask-heading" role="heading" aria-level={3}><Spans spans={item.spans} /></div>
          : <p key={key} className="ask-text"><Spans spans={item.spans} /></p>;
      case 'list': {
        const List = item.ordered ? 'ol' : 'ul';
        return <List key={key} className="ask-list">{item.items.map((spans, at) => <li key={at}><Spans spans={spans} /></li>)}</List>;
      }
      case 'pre':
        return <pre key={key} className="ask-pre">{item.text}</pre>;
      case 'table':
        return (
          <div key={key} className="table-wrap">
            <table className="ask-table">
              <tbody>
                {item.rows.map((row, at) => (
                  <tr key={at}>{row.map((cell, column) => (at < item.headerRows ? <th key={column} scope="col"><Spans spans={cell} /></th> : <td key={column}><Spans spans={cell} /></td>))}</tr>
                ))}
              </tbody>
            </table>
          </div>
        );
      case 'image':
        return <Picture key={key} src={item.src} alt={item.alt} />;
      case 'card': {
        const card = form.cards[item.card]!;
        return (
          <DeckCard key={key} card={card} verdict={answers.cards[item.card] ?? null}
            onChange={(verdict) => change({ ...answers, cards: answers.cards.map((old, at) => (at === item.card ? verdict : old)) })}>
            {card.blocks.map(block)}
          </DeckCard>
        );
      }
      case 'field': {
        const index = item.field;
        const field = form.fields[index]!;
        const issue = attempted ? issues[index] : undefined;
        const id = `${uid}f${index}`;
        const set = (answer: FieldAnswer): void => change({ ...answers, fields: answers.fields.map((old, at) => (at === index ? answer : old)) });
        return (
          <div key={key} className="ask-field" data-ask-field={index} data-invalid={issue ? '' : undefined}>
            {field.kind === 'text'
              ? <TextControl id={id} field={field} answer={answers.fields[index] as TextAnswer} invalid={issue !== undefined} onChange={set} />
              : <ChoiceControl id={id} field={field} answer={answers.fields[index] as ChoiceAnswer} invalid={issue !== undefined} onChange={set} />}
            {issue && (
              <div className="ask-error" id={`${id}-err`} role="alert" data-testid="ask-error">
                <Icon name="error" size={12} />
                <span>{t(ISSUE_KEYS[issue.code], { value: issue.arg ?? '' })}</span>
              </div>
            )}
          </div>
        );
      }
    }
  };

  return (
    <RequestCard
      title={dialogTitle(request, t)}
      counter={total > 1 ? t('perm.counter', { index: position, total }) : undefined}
      cardRef={cardRef}
      onCardKeyDown={onCardKeyDown}
      onOutsideKey={(key) => { if (key === 'Escape') cancel(); }}
      footer={
        <>
          {remaining !== null && request.timeoutMs !== undefined && <Countdown remaining={remaining} total={request.timeoutMs} action="defaults" />}
          {attempted && invalid > 0 && (
            <div className="dialog-error" role="alert" data-testid="ask-form-invalid">
              <Icon name="error" size={12} />
              <span>{t('askForm.invalid', { count: invalid })}</span>
            </div>
          )}
          <ResponseError failure={failure} />
          <div className="dialog-actions">
            <button type="button" className="btn primary" data-testid="dialog-ok" disabled={locked} aria-keyshortcuts={keyList(shortcuts.allow, 'Control+Enter')} onClick={submit}>
              {t('askForm.submit')}
            </button>
            <button type="button" className="btn" data-testid="dialog-cancel" disabled={locked} aria-keyshortcuts={keyList(shortcuts.deny, 'Escape')} onClick={cancel}>
              {t('dialog.cancel')}
            </button>
          </div>
        </>
      }
    >
      <div className="ask-form" data-testid="ask-form">
        {form.sections.map((section, at) => (section.fieldset
          ? <fieldset key={at} className="ask-section">{section.title.length > 0 && <legend><Spans spans={section.title} /></legend>}{section.blocks.map(block)}</fieldset>
          : <div key={at} className="ask-section">{section.blocks.map(block)}</div>))}
      </div>
    </RequestCard>
  );
}
