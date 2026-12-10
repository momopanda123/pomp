import type { MessageKey, Translate } from './i18n';
import { parseForm, spansText, type FormBlock, type FormField, type FormModel } from './formModel';
import type { ToolItem, TranscriptItem } from './state';

// What the transcript shows for a question the model asked through a tool: the questions with the user's answers, read from
// the call's arguments and its result text, never the raw form HTML or the engine's JSON.

/** omp's `ask` (an HTML form) and the Q&A extension's edit-plan card (src/Pomp.OmpExtension/lib/tool-targets.ts). */
export const ASK_TOOL = 'ask';
export const EDIT_PLAN_TOOL = 'choose_edit_plan';

/** One question and the user's answer; `answer` null: nothing was answered for it. `options`: the offered choices, the chosen ones marked. */
export interface QaRow {
  question: string;
  answer: string | null;
  options?: { text: string; chosen: boolean }[];
}

export interface QuestionExchange {
  kind: 'ask' | 'editPlan';
  /** The text the form opens with, without what a question below repeats. */
  intro: string;
  rows: QaRow[];
  /** The answers are final: the call finished and its result was read. */
  answered: boolean;
  /** How the answers were given, when not by the user's submit. */
  notice?: MessageKey;
  /** A result that names no answers (the model-facing reason), shown as it is. */
  raw?: string;
}

// omp's ask result (packages/coding-agent/src/prompts/tools/ask-result.md): a head line, the submitted data as JSON, optional notes.
const ASK_HEADS: readonly (readonly [string, MessageKey | undefined])[] = [
  ['User answers:', undefined],
  ["No answer before the timeout; submitted the form's current values:", 'qa.timedOut'],
  ['Ask interrupted by message. Answers the user gave before it:', 'qa.interrupted'],
];
const ASK_CANCELLED = /^(?:Ask tool was cancelled by the user|Ask input was cancelled)\b/;

// The edit-plan tool's results (src/Pomp.OmpExtension/extensions/questions.ts).
const PLAN_SELECTED = /^(?:User-selected edit plan|Use the plan already selected): ([\s\S]+)$/;
const PLAN_TYPED = /^The user typed their own plan instead of the proposed ones(?: \(cut to \d+ characters\))?\. Follow it: ([\s\S]+)$/;
const PLAN_NONE = /^No edit plan was selected\./;

/** The submitted data of an ask result and how it was given; undefined when the text is not such a result. */
function askData(resultText: string): { data: Record<string, unknown>; notice?: MessageKey } | undefined {
  const text = resultText.trimStart();
  for (const [head, notice] of ASK_HEADS) {
    if (!text.startsWith(head)) continue;
    const body = text.slice(head.length);
    // JSON escapes line breaks inside strings: a line that starts the notes can only be the template's own.
    const notes = body.indexOf('\nOption notes:');
    try {
      const data: unknown = JSON.parse(notes >= 0 ? body.slice(0, notes) : body);
      return data !== null && typeof data === 'object' && !Array.isArray(data) ? { data: data as Record<string, unknown>, notice } : undefined;
    } catch {
      return undefined;
    }
  }
  return undefined;
}

function blocksText(blocks: readonly FormBlock[]): string[] {
  const parts: string[] = [];
  for (const block of blocks) {
    if (block.kind === 'text') parts.push(spansText(block.spans).trim());
    else if (block.kind === 'list') parts.push(...block.items.map(item => `• ${spansText(item).trim()}`));
    else if (block.kind === 'pre') parts.push(block.text.trim());
  }
  return parts.filter(Boolean);
}

/** The paragraphs before the first fieldset, field or card. */
function introParts(form: FormModel): string[] {
  const parts: string[] = [];
  for (const section of form.sections) {
    if (section.fieldset) break;
    const end = section.blocks.findIndex(block => block.kind === 'field' || block.kind === 'card');
    parts.push(...blocksText(end < 0 ? section.blocks : section.blocks.slice(0, end)));
    if (end >= 0) break;
  }
  return parts;
}

function answerText(field: FormField, value: unknown, t: Translate): string | null {
  if (value === undefined || value === null) return null;
  if (typeof value === 'boolean') return t(value ? 'askForm.yes' : 'askForm.no');
  if (field.kind === 'text') {
    const text = String(value);
    return text.trim() ? text : null;
  }
  const values = Array.isArray(value) ? value : [value];
  // A value no option has is the free-text "Other" answer.
  const labels = values.map(entry => {
    const option = field.options.find(candidate => candidate.value === String(entry));
    return option ? spansText(option.label).trim() || option.value : String(entry);
  }).filter(Boolean);
  return labels.length > 0 ? labels.join(', ') : null;
}

function askExchange(item: ToolItem, t: Translate): QuestionExchange | undefined {
  const html = item.args?.html;
  if (typeof html !== 'string') return undefined;
  const done = item.state === 'done';
  const result = done ? item.resultText ?? '' : '';
  const given = done ? askData(result) : undefined;
  const cancelled = done && !given && ASK_CANCELLED.test(result.trimStart());
  // Any other failure (an invalid form, a stopped engine) keeps the plain tool card and its error line.
  if (done && item.isError && !given && !cancelled) return undefined;
  let form: FormModel;
  try {
    form = parseForm(html);
  } catch {
    return undefined;
  }
  const data = given?.data ?? {};
  const rows: QaRow[] = [];
  const named = new Set<string>();
  for (const field of form.fields) {
    // Fields that share a name submit one value: one row.
    if (field.name && named.has(field.name)) continue;
    if (field.name) named.add(field.name);
    rows.push({ question: field.question || field.name, answer: field.name ? answerText(field, data[field.name], t) : null });
  }
  for (const card of form.cards) {
    const value = card.name ? data[card.name] : undefined;
    rows.push({
      question: blocksText(card.blocks).join(' ') || card.name,
      answer: value === true ? card.yes ?? t('askForm.yes') : value === false ? card.no ?? t('askForm.no') : null,
    });
  }
  if (rows.length === 0) return undefined;
  // A question is often the paragraph right before its options: that paragraph stays with the question only.
  const asked = new Set(rows.map(row => row.question));
  return {
    kind: 'ask',
    intro: introParts(form).filter(part => !asked.has(part)).join('\n'),
    rows,
    answered: done,
    notice: cancelled ? 'dialog.outcome.cancelled' : given?.notice,
    raw: done && !given && !cancelled && result.trim() ? result.trim() : undefined,
  };
}

function editPlanExchange(item: ToolItem, t: Translate): QuestionExchange | undefined {
  const plans = item.args?.plans;
  if (!Array.isArray(plans) || plans.length === 0 || !plans.every(plan => typeof plan === 'string')) return undefined;
  const done = item.state === 'done';
  const result = done ? (item.resultText ?? '').trim() : '';
  if (done && item.isError) return undefined;
  const selected = PLAN_SELECTED.exec(result)?.[1]?.trim();
  const typed = selected === undefined ? PLAN_TYPED.exec(result)?.[1]?.trim() : undefined;
  const none = PLAN_NONE.test(result);
  const listed = selected !== undefined && plans.includes(selected);
  return {
    kind: 'editPlan',
    intro: '',
    rows: [{
      question: t('qa.editPlan.question'),
      options: (plans as string[]).map(text => ({ text, chosen: listed && text === selected })),
      answer: typed !== undefined ? t('qa.editPlan.own', { plan: typed }) : selected !== undefined && !listed ? selected : none ? t('qa.editPlan.none') : null,
    }],
    answered: done,
    raw: done && selected === undefined && typed === undefined && !none && result ? result : undefined,
  };
}

/** The questions and answers of a finished or running question tool call; undefined for any other call, or when the plain card says it better. */
export function questionExchange(item: ToolItem, t: Translate): QuestionExchange | undefined {
  if (item.toolName === ASK_TOOL) return askExchange(item, t);
  if (item.toolName === EDIT_PLAN_TOOL) return editPlanExchange(item, t);
  return undefined;
}

/** The text a question card shows, for the conversation search while the card is closed. */
export function exchangeTexts(exchange: QuestionExchange): [questions: string, answers: string] {
  return [
    [exchange.intro, ...exchange.rows.flatMap(row => [row.question, ...(row.options ?? []).map(option => option.text)])].filter(Boolean).join('\n'),
    [...exchange.rows.map(row => row.answer ?? ''), exchange.raw ?? ''].filter(Boolean).join('\n'),
  ];
}

/** The newest tool call of the current turn is a question tool still waiting: its card shows the answer, so no separate record is kept. */
export function questionToolWaiting(items: readonly TranscriptItem[]): boolean {
  for (let index = items.length - 1; index >= 0; index--) {
    const item = items[index]!;
    if (item.kind === 'user') return false;
    if (item.kind === 'tool') return item.state === 'running' && (item.toolName === ASK_TOOL || item.toolName === EDIT_PLAN_TOOL);
  }
  return false;
}
