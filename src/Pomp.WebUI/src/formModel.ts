/**
 * The HTML `<form>` of an omp `form` request (the `ask` tool) as a field model. The page draws its own controls from this model;
 * the HTML itself never reaches the page's DOM (DOMParser builds an inert document: no script runs, nothing is loaded).
 *
 * It follows the engine's reader (packages/coding-agent/src/tools/html-form/parse.ts and data.ts in omp 19): the engine checks
 * the submitted `data` against its own reading of the same HTML, so names, option values, the array-or-single shape and the
 * automatic "Other" answer must come out the same here.
 */

/** Inline emphasis kept from `<code>`, `<strong>`/`<b>`, `<em>`/`<i>` and `<mark>`. */
export type FormSpanStyle = 'code' | 'strong' | 'em' | 'mark';

/** A run of inline text; "\n" inside `text` is a hard line break (`<br>`). */
export interface FormSpan {
  text: string;
  style?: FormSpanStyle;
}

export interface ChoiceOption {
  value: string;
  label: FormSpan[];
  checked: boolean;
  disabled: boolean;
}

/** A radio group (`multi: false`), a checkbox group (`multi: true`) or a `<select>` (`select: true`). */
export interface ChoiceField {
  kind: 'choice';
  name: string;
  multi: boolean;
  select: boolean;
  /** The page adds a free-text "Other" answer: radio and checkbox groups of two or more options without an option labelled Other. */
  other: boolean;
  /** The control's own label; empty for radio/checkbox groups, whose question is the text before them. */
  label: FormSpan[];
  options: ChoiceOption[];
  required: boolean;
  /** What the field asks, as plain text: its label, else the text right before it, its section title, a lone option's label, its name. */
  question: string;
}

/** A single-line `<input>` or a `<textarea>` (`multiline`). */
export interface TextField {
  kind: 'text';
  name: string;
  /** The `<input type>` in lower case; "textarea" for a textarea. */
  type: string;
  multiline: boolean;
  label: FormSpan[];
  value: string;
  placeholder: string;
  required: boolean;
  min?: number;
  max?: number;
  step?: number;
  pattern?: string;
  minLength?: number;
  maxLength?: number;
  rows: number;
  question: string;
}

export type FormField = ChoiceField | TextField;

/** One yes/no question of a `<booldeck>`: answered true, false, or skipped (left out of the data). */
export interface FormCard {
  /** The name its answer is submitted under; a card without one cannot be answered. */
  name: string;
  /** Its content: text, lists, code, tables and pictures, never fields. */
  blocks: FormBlock[];
  /** Labels of the two sides (the card's `yes`/`no`, else its deck's); undefined: the page's own "Yes"/"No". */
  yes?: string;
  no?: string;
}

export type FormBlock =
  | { kind: 'text'; spans: FormSpan[]; heading: boolean }
  | { kind: 'list'; items: FormSpan[][]; ordered: boolean }
  | { kind: 'pre'; text: string }
  | { kind: 'table'; rows: FormSpan[][][]; headerRows: number }
  /** `src` is a `data:image/` or http(s) URL the page may load; null when the source is anything else (only `alt` is shown). */
  | { kind: 'image'; src: string | null; alt: string }
  /** Index into {@link FormModel.fields}. */
  | { kind: 'field'; field: number }
  /** Index into {@link FormModel.cards}. */
  | { kind: 'card'; card: number };

/** A `<fieldset>` (titled by its `<legend>`) or the loose content between fieldsets. */
export interface FormSection {
  title: FormSpan[];
  blocks: FormBlock[];
  fieldset: boolean;
}

export interface FormModel {
  sections: FormSection[];
  /** Every control the user answers, in document order. */
  fields: FormField[];
  /** `<input type="hidden">` pairs, submitted as they are. */
  hidden: [name: string, value: string][];
  cards: FormCard[];
}

/** Submitted value of one control. */
export type FormValue = string | number | boolean | string[];
export type FormData = Record<string, FormValue>;

export interface TextAnswer {
  text: string;
}

/** The checked option indices and the free-text "Other" answer (`otherOn`: it is chosen). */
export interface ChoiceAnswer {
  checked: number[];
  otherOn: boolean;
  other: string;
}

export type FieldAnswer = TextAnswer | ChoiceAnswer;

/** Everything the user entered; plain JSON, so the page can keep it while the card is not shown. */
export interface FormAnswers {
  fields: FieldAnswer[];
  /** Per card: true, false, or null while skipped. */
  cards: (boolean | null)[];
}

/** Why an answer cannot be submitted. `arg` is the limit or the pattern the message names. */
export interface FormIssue {
  code: 'required' | 'selectOne' | 'number' | 'min' | 'max' | 'minLength' | 'maxLength' | 'email' | 'url' | 'pattern' | 'unavailable';
  arg?: string | number;
}

// Sets and a Map, not object literals: the keys are tag names from model-written HTML, and `constructor` must not find a prototype member.
const SKIPPED = new Set(['button', 'head', 'iframe', 'link', 'meta', 'noscript', 'script', 'style', 'template', 'title']);
const BLOCK = new Set(['address', 'article', 'aside', 'blockquote', 'dd', 'details', 'div', 'dl', 'dt', 'figure', 'figcaption', 'footer', 'header', 'li', 'main', 'nav', 'p', 'section']);
const HEADING = new Set(['h1', 'h2', 'h3', 'h4', 'h5', 'h6', 'summary']);
const STYLE_OF = new Map<string, FormSpanStyle>([['b', 'strong'], ['code', 'code'], ['em', 'em'], ['i', 'em'], ['kbd', 'code'], ['mark', 'mark'], ['samp', 'code'], ['strong', 'strong'], ['tt', 'code']]);
const IGNORED_INPUTS = new Set(['button', 'file', 'image', 'reset', 'submit']);
const CONTROL_SELECTOR = 'input, select, textarea';

/** Only pictures the page can show without running or navigating anything: an image `data:` URI or an http(s) URL. */
const IMAGE_SOURCE = /^(?:https?:\/\/|data:image\/)/i;

const isElement = (node: Node): node is Element => node.nodeType === 1;
const childElements = (element: Element): Element[] => Array.from(element.children);
const all = (root: ParentNode, selector: string): Element[] => Array.from(root.querySelectorAll(selector));

function appendSpan(spans: FormSpan[], text: string, style: FormSpanStyle | undefined): void {
  if (!text) return;
  const last = spans[spans.length - 1];
  if (last && last.style === style) last.text += text;
  else spans.push(style ? { text, style } : { text });
}

/** The non-empty parts as one line, separated by " · ". */
function joinSpans(parts: FormSpan[][]): FormSpan[] {
  const joined: FormSpan[] = [];
  for (const part of parts) {
    if (part.length === 0) continue;
    if (joined.length > 0) appendSpan(joined, ' · ', undefined);
    for (const span of part) appendSpan(joined, span.text, span.style);
  }
  return joined;
}

/** Whitespace as HTML layout collapses it: runs become one space, spaces next to a hard break vanish, the ends are trimmed. */
function normalizeSpans(spans: FormSpan[]): FormSpan[] {
  const out: FormSpan[] = [];
  for (const span of spans) appendSpan(out, span.text.replace(/[^\S\n]+/g, ' ').replace(/ ?\n ?/g, '\n'), span.style);
  const first = out[0];
  if (first) first.text = first.text.replace(/^\s+/, '');
  const last = out[out.length - 1];
  if (last) last.text = last.text.replace(/\s+$/, '');
  return out.filter((span) => span.text !== '');
}

export const spansText = (spans: readonly FormSpan[]): string => spans.map((span) => span.text).join('');

/** One field per radio/checkbox type and name. Undefined for other controls. */
function choiceGroupKey(control: Element): string | undefined {
  const type = (control.getAttribute('type') ?? '').toLowerCase();
  if (control.localName !== 'input' || (type !== 'radio' && type !== 'checkbox')) return undefined;
  return `${type}\0${control.getAttribute('name') ?? ''}`;
}

/** Hidden inputs, buttons and file pickers ask nothing. */
function isField(control: Element): boolean {
  const type = (control.getAttribute('type') ?? '').toLowerCase();
  return control.localName !== 'input' || (type !== 'hidden' && !IGNORED_INPUTS.has(type));
}

function svgTitle(svg: Element): string {
  const label = svg.getAttribute('aria-label');
  if (label) return label.trim();
  const title = childElements(svg).find((child) => child.localName === 'title');
  return (title?.textContent ?? '').replace(/\s+/g, ' ').trim();
}

/** An inline `<svg>` as an image `data:` URI: drawn like any picture, so nothing inside it can run or load. */
function svgSource(svg: Element): string | null {
  try {
    return `data:image/svg+xml;charset=utf-8,${encodeURIComponent(new XMLSerializer().serializeToString(svg))}`;
  } catch {
    return null;
  }
}

const sideLabel = (element: Element, name: 'yes' | 'no'): string | undefined => element.getAttribute(name)?.replace(/\s+/g, ' ').trim() || undefined;

const placeholderAttr = (control: Element): string => (control.getAttribute('placeholder') ?? '').replace(/[^\S\n]*\r?\n\s*/g, ' ');

function numberAttr(element: Element, name: string): number | undefined {
  const raw = element.getAttribute(name);
  if (raw === null || raw.trim() === '') return undefined;
  const value = Number(raw);
  return Number.isFinite(value) ? value : undefined;
}

class FormBuilder {
  private readonly sections: FormSection[] = [];
  private readonly fields: FormField[] = [];
  private readonly hidden: [string, string][] = [];
  private readonly cards: FormCard[] = [];
  /** Inside a `<card>`: content only, no controls and no sections. */
  private inCard = false;
  /** Radio and checkbox groups by type and name: every option of one joins the first option's field. */
  private readonly groups = new Map<string, ChoiceField>();
  /** `<label for>` elements by the id of the control they name. */
  private readonly labelFor = new Map<string, Element>();
  private section: FormSection = { title: [], blocks: [], fieldset: false };
  private inline: FormSpan[] = [];
  private fieldsetDepth = 0;
  private readonly root: Element;

  constructor(root: Element) {
    this.root = root;
    this.sections.push(this.section);
  }

  build(): FormModel {
    const ids = new Set<string>();
    for (const control of all(this.root, CONTROL_SELECTOR)) if (control.id) ids.add(control.id);
    for (const label of all(this.root, 'label')) {
      const target = label.getAttribute('for');
      if (target && ids.has(target) && !this.labelFor.has(target)) this.labelFor.set(target, label);
    }
    this.children(this.root, undefined);
    this.flush(false);
    for (const field of this.fields) {
      if (field.kind !== 'choice' || field.select || field.options.length < 2) continue;
      field.other = !field.options.some((option) => /^\s*other\b/i.test(spansText(option.label)));
    }
    const sections = this.sections.filter((section) => section.blocks.length > 0 || section.title.length > 0);
    this.nameQuestions(sections);
    return { sections, fields: this.fields, hidden: this.hidden, cards: this.cards };
  }

  private nameQuestions(sections: FormSection[]): void {
    const flat = (text: string): string => text.replace(/\s+/g, ' ').trim();
    for (const section of sections) {
      const title = spansText(section.title);
      let caption = '';
      for (const block of section.blocks) {
        if (block.kind !== 'field') {
          caption = block.kind === 'text' ? spansText(block.spans) : '';
          continue;
        }
        const field = this.fields[block.field]!;
        const lone = field.kind === 'choice' && field.options.length === 1 ? spansText(field.options[0]!.label) : '';
        field.question = flat(spansText(field.label) || caption || title || lone || field.name);
        caption = '';
      }
    }
  }

  private children(node: Node, style: FormSpanStyle | undefined): void {
    for (const child of Array.from(node.childNodes)) this.walk(child, style);
  }

  private walk(node: Node, style: FormSpanStyle | undefined): void {
    if (node.nodeType === 3) {
      appendSpan(this.inline, (node as Text).data, style);
      return;
    }
    if (!isElement(node)) return;
    const tag = node.localName;
    if (SKIPPED.has(tag)) return;
    switch (tag) {
      case 'br':
        appendSpan(this.inline, '\n', undefined);
        return;
      case 'hr':
        this.flush(false);
        return;
      case 'input':
      case 'select':
      case 'textarea':
        this.control(node, undefined);
        return;
      case 'label':
        this.label(node, style);
        return;
      case 'fieldset':
        // A card has no sections: its fieldset is a plain block.
        if (this.inCard) break;
        this.fieldset(node);
        return;
      case 'booldeck':
        if (!this.inCard) this.deck(node);
        return;
      case 'card':
        // A card inside a card is a card of its deck on its own, not part of this one.
        if (this.inCard) return;
        break;
      case 'legend':
        this.flush(false);
        this.children(node, style);
        this.flush(true);
        return;
      case 'ul':
      case 'ol':
        this.list(node, tag === 'ol');
        return;
      case 'pre':
        // A Mermaid diagram (`<pre class="mermaid">`) is shown as its source.
        this.flush(false);
        this.section.blocks.push({ kind: 'pre', text: (node.textContent ?? '').replace(/\s+$/, '') });
        return;
      case 'table':
        this.table(node);
        return;
      case 'img': {
        const src = node.getAttribute('src')?.trim();
        if (!src) return;
        this.flush(false);
        this.section.blocks.push({ kind: 'image', src: IMAGE_SOURCE.test(src) ? src : null, alt: (node.getAttribute('alt') ?? '').trim() });
        return;
      }
      case 'svg':
        this.flush(false);
        this.section.blocks.push({ kind: 'image', src: svgSource(node), alt: svgTitle(node) });
        return;
    }
    if (HEADING.has(tag)) {
      this.flush(false);
      this.children(node, style);
      this.flush(true);
      return;
    }
    if (BLOCK.has(tag) || tag === 'fieldset') {
      this.flush(false);
      this.children(node, style);
      this.flush(false);
      return;
    }
    this.children(node, STYLE_OF.get(tag) ?? style);
  }

  /** A `<booldeck>`: each `<card>` in it becomes a card; anything else inside is dropped. */
  private deck(deck: Element): void {
    this.flush(false);
    const yes = sideLabel(deck, 'yes');
    const no = sideLabel(deck, 'no');
    const outer = this.section;
    this.inCard = true;
    for (const card of all(deck, 'card')) {
      this.section = { title: [], blocks: [], fieldset: false };
      this.children(card, undefined);
      this.flush(false);
      outer.blocks.push({ kind: 'card', card: this.cards.length });
      this.cards.push({ name: card.getAttribute('name') ?? '', blocks: this.section.blocks, yes: sideLabel(card, 'yes') ?? yes, no: sideLabel(card, 'no') ?? no });
    }
    this.inCard = false;
    this.section = outer;
  }

  /** Emits the buffered inline content as a text block. */
  private flush(heading: boolean): void {
    const spans = normalizeSpans(this.inline);
    this.inline = [];
    if (spans.length > 0) this.section.blocks.push({ kind: 'text', spans, heading });
  }

  /** Inline spans of `element`, skipping controls (their label is the text around them). */
  private spansOf(element: Element): FormSpan[] {
    const spans: FormSpan[] = [];
    const visit = (node: Node, style: FormSpanStyle | undefined): void => {
      if (node.nodeType === 3) {
        appendSpan(spans, (node as Text).data, style);
        return;
      }
      if (!isElement(node)) return;
      const tag = node.localName;
      if (SKIPPED.has(tag) || tag === 'input' || tag === 'select' || tag === 'textarea' || tag === 'svg') return;
      if (tag === 'br') {
        appendSpan(spans, '\n', undefined);
        return;
      }
      // Labels stay text: a picture inside one reads as its alt text.
      if (tag === 'img') {
        appendSpan(spans, node.getAttribute('alt') ?? '', style);
        return;
      }
      if (BLOCK.has(tag) || HEADING.has(tag)) appendSpan(spans, ' ', undefined);
      for (const child of Array.from(node.childNodes)) visit(child, STYLE_OF.get(tag) ?? style);
    };
    for (const child of Array.from(element.childNodes)) visit(child, undefined);
    return normalizeSpans(spans);
  }

  private label(label: Element, style: FormSpanStyle | undefined): void {
    const controls = all(label, CONTROL_SELECTOR);
    if (controls.length === 0) {
      const target = label.getAttribute('for');
      if (target && this.labelFor.get(target) === label) return;
      this.children(label, style);
      return;
    }
    this.flush(false);
    const spans = this.spansOf(label);
    for (const control of controls) this.control(control, spans);
  }

  private fieldset(fieldset: Element): void {
    this.flush(false);
    const legend = childElements(fieldset).find((child) => child.localName === 'legend');
    if (this.fieldsetDepth > 0) {
      // Nested fieldsets stay in the outer section; their legend becomes a heading.
      if (legend) this.walk(legend, undefined);
    } else {
      this.startSection(legend ? this.spansOf(legend) : [], true);
    }
    this.fieldsetDepth++;
    for (const child of Array.from(fieldset.childNodes)) if (child !== legend) this.walk(child, undefined);
    this.flush(false);
    this.fieldsetDepth--;
    if (this.fieldsetDepth === 0) this.startSection([], false);
  }

  private startSection(title: FormSpan[], fieldset: boolean): void {
    if (this.section.blocks.length === 0 && this.section.title.length === 0) {
      this.section.title = title;
      this.section.fieldset = fieldset;
      return;
    }
    this.section = { title, blocks: [], fieldset };
    this.sections.push(this.section);
  }

  private list(list: Element, ordered: boolean): void {
    this.flush(false);
    if (list.querySelector(CONTROL_SELECTOR)) {
      // A list of controls is layout, not content: walk it as flow.
      this.children(list, undefined);
      this.flush(false);
      return;
    }
    const items = childElements(list).filter((child) => child.localName === 'li').map((item) => this.spansOf(item)).filter((spans) => spans.length > 0);
    if (items.length > 0) this.section.blocks.push({ kind: 'list', items, ordered });
  }

  private table(table: Element): void {
    this.flush(false);
    const rows = all(table, 'tr').filter((row) => row.closest('table') === table);
    const cellsOf = (row: Element): Element[] => childElements(row).filter((cell) => cell.localName === 'td' || cell.localName === 'th');
    if (!table.querySelector(CONTROL_SELECTOR)) {
      const cells = rows.map((row) => cellsOf(row).map((cell) => this.spansOf(cell)));
      let headerRows = 0;
      while (headerRows < rows.length && (rows[headerRows]!.closest('thead') !== null || cellsOf(rows[headerRows]!).every((cell) => cell.localName === 'th'))) headerRows++;
      if (cells.some((row) => row.length > 0)) this.section.blocks.push({ kind: 'table', rows: cells, headerRows });
      return;
    }
    // A table of controls. In a decision matrix (a group's options side by side in one row) each row's text becomes a line and
    // each unlabelled control borrows its column header. A group spread down a column, one option per row, is a list of options
    // instead: each is labelled by its row's text.
    const rowKeys = rows.map((row) => cellsOf(row).flatMap((cell) => all(cell, CONTROL_SELECTOR).filter(isField).map(choiceGroupKey)));
    // A merged cell moves the cells after it out of their rows and columns: such a table keeps the matrix rules.
    const merged = rows.some((row) => cellsOf(row).some((cell) => ['rowspan', 'colspan'].some((name) => {
      const span = Number.parseInt(cell.getAttribute(name) ?? '1', 10);
      return !Number.isNaN(span) && span !== 1;
    })));
    const hasText = rows.map((row) => cellsOf(row).some((cell) => !cell.querySelector(CONTROL_SELECTOR) && this.spansOf(cell).length > 0));
    const isRowOption = (key: string | undefined): key is string =>
      !merged && key !== undefined && rowKeys.every((keys) => keys.indexOf(key) === keys.lastIndexOf(key))
      && rowKeys.filter((keys, at) => hasText[at] && keys.includes(key)).length > 1;
    let header: FormSpan[][] = [];
    rows.forEach((row, index) => {
      const cells = cellsOf(row);
      if (cells.every((cell) => cell.localName === 'th') && !row.querySelector(CONTROL_SELECTOR)) {
        header = cells.map((cell) => this.spansOf(cell));
        return;
      }
      const plain = cells.filter((cell) => !cell.querySelector(CONTROL_SELECTOR)).map((cell) => this.spansOf(cell));
      const text = joinSpans(plain);
      const cellTexts = plain.map(spansText);
      const keys = rowKeys[index]!;
      // A row that holds only row options adds no line of its own: its text joins their labels. A card drops its controls, so its rows stay text.
      const optionRow = !this.inCard && hasText[index]! && keys.length > 0 && keys.every(isRowOption);
      if (text.length > 0 && !optionRow) this.section.blocks.push({ kind: 'text', spans: text, heading: false });
      const asked = this.section.blocks.at(-1)?.kind === 'text' || this.section.title.length > 0;
      const captioned = !this.inCard && (new Set(keys.filter(isRowOption)).size > 1 || !asked);
      cells.forEach((cell, column) => {
        for (const control of all(cell, CONTROL_SELECTOR)) {
          const key = choiceGroupKey(control);
          const own = control.closest('label');
          const spans = own && cell.contains(own) ? this.spansOf(own) : this.spansOf(cell);
          let label = spans.length > 0 ? spans : (header[column] ?? []);
          if (optionRow) {
            const named = spans.length > 0 ? spans : this.detachedLabel(control);
            label = joinSpans([cellTexts.includes(spansText(named)) ? [] : named, text]);
          } else if (spans.length === 0 && isRowOption(key)) {
            const named = this.detachedLabel(control);
            const rowLabel = named.length > 0 ? named : text.length > 0 ? text : joinSpans(cells.map((other) => (other === cell ? [] : this.spansOf(other))));
            if (rowLabel.length > 0) label = rowLabel;
          }
          const caption = header[column];
          if (captioned && isRowOption(key) && !this.groups.has(key) && caption && caption.length > 0) this.section.blocks.push({ kind: 'text', spans: caption, heading: false });
          this.control(control, label);
        }
      });
    });
  }

  /** Label of a control outside any wrapping `<label>`: `<label for>`, then `aria-label`, `title`. */
  private detachedLabel(control: Element): FormSpan[] {
    const label = control.id ? this.labelFor.get(control.id) : undefined;
    if (label) return this.spansOf(label);
    const text = control.getAttribute('aria-label') ?? control.getAttribute('title');
    return text ? normalizeSpans([{ text }]) : [];
  }

  private control(control: Element, wrapping: FormSpan[] | undefined): void {
    this.flush(false);
    if (this.inCard) return;
    const label = wrapping && wrapping.length > 0 ? wrapping : this.detachedLabel(control);
    const name = control.getAttribute('name') ?? '';
    const required = control.hasAttribute('required');
    const tag = control.localName;
    if (tag === 'select') {
      const multi = control.hasAttribute('multiple');
      const options: ChoiceOption[] = all(control, 'option').map((option) => {
        const text = (option.textContent ?? '').replace(/\s+/g, ' ').trim();
        return { value: option.getAttribute('value') ?? text, label: [{ text }], checked: option.hasAttribute('selected'), disabled: option.hasAttribute('disabled') };
      });
      // A single select always has a selection: the first enabled option unless one is marked.
      if (!multi && !options.some((option) => option.checked)) {
        const first = options.find((option) => !option.disabled);
        if (first) first.checked = true;
      }
      this.addField({ kind: 'choice', name, multi, select: true, other: false, label, options, required, question: '' });
      return;
    }
    if (tag === 'textarea') {
      // The HTML parser has already dropped the newline right after the start tag.
      this.addField({
        kind: 'text', name, type: 'textarea', multiline: true, label: label.length > 0 ? label : this.nameLabel(name), value: control.textContent ?? '',
        placeholder: placeholderAttr(control), required, minLength: numberAttr(control, 'minlength'), maxLength: numberAttr(control, 'maxlength'),
        rows: numberAttr(control, 'rows') ?? 4, question: '',
      });
      return;
    }
    const type = (control.getAttribute('type') ?? 'text').toLowerCase();
    const value = control.getAttribute('value');
    if (!isField(control)) {
      if (type === 'hidden' && name) this.hidden.push([name, value ?? '']);
      return;
    }
    if (type === 'radio' || type === 'checkbox') {
      const option: ChoiceOption = { value: value ?? 'on', label: label.length > 0 ? label : [{ text: value ?? name }], checked: control.hasAttribute('checked'), disabled: control.hasAttribute('disabled') };
      const key = choiceGroupKey(control)!;
      const group = this.groups.get(key);
      if (group) {
        group.options.push(option);
        group.required ||= required;
        return;
      }
      const field: ChoiceField = { kind: 'choice', name, multi: type === 'checkbox', select: false, other: false, label: [], options: [option], required, question: '' };
      this.groups.set(key, field);
      this.addField(field);
      return;
    }
    this.addField({
      kind: 'text', name, type, multiline: false, label: label.length > 0 ? label : this.nameLabel(name), value: value ?? '', placeholder: placeholderAttr(control), required,
      min: numberAttr(control, 'min'), max: numberAttr(control, 'max'), step: numberAttr(control, 'step'), pattern: control.getAttribute('pattern') ?? undefined,
      minLength: numberAttr(control, 'minlength'), maxLength: numberAttr(control, 'maxlength'), rows: 1, question: '',
    });
  }

  /** Last-resort label from the control name: `sentry_dsn` → `sentry dsn`. */
  private nameLabel(name: string): FormSpan[] {
    return name ? [{ text: name.replace(/[_-]+/g, ' ') }] : [];
  }

  private addField(field: FormField): void {
    this.section.blocks.push({ kind: 'field', field: this.fields.length });
    this.fields.push(field);
  }
}

/** Parses the form HTML; content outside the first `<form>` is ignored when there is one. */
export function parseForm(html: string): FormModel {
  const document = new DOMParser().parseFromString(html, 'text/html');
  return new FormBuilder(document.querySelector('form') ?? document.body).build();
}

/** A checkbox group or multi-select of two or more options reports an array; every other choice reports one value. */
export const isArrayChoice = (field: ChoiceField): boolean => field.multi && field.options.length > 1;

/** `number` and `range` inputs submit a number, not text. */
export const isNumeric = (field: TextField): boolean => field.type === 'number' || field.type === 'range';

/** What a browser shows for a control without a value: the answer starts from that, so what is seen is what is sent. */
function initialText(field: TextField): string {
  if (field.type === 'range' && field.value.trim() === '') {
    // A slider without a value rests in the middle of its range, on a step.
    const min = field.min ?? 0;
    const max = field.max ?? 100;
    const step = field.step !== undefined && field.step > 0 ? field.step : 1;
    return String(max < min ? min : Number((min + Math.round((max - min) / 2 / step) * step).toFixed(10)));
  }
  if (field.type === 'color' && !/^#[0-9a-f]{6}$/i.test(field.value)) return '#000000';
  return field.value;
}

/** The form as it arrives: preselected options and prefilled text, every card skipped. */
export function initialAnswers(form: FormModel): FormAnswers {
  return {
    fields: form.fields.map((field): FieldAnswer => {
      if (field.kind === 'text') return { text: initialText(field) };
      const checked = field.options.flatMap((option, index) => (option.checked ? [index] : []));
      // A radio group or single select holds one answer: the first preselected option that can be submitted, as the engine reads it.
      const single = checked.find((index) => !field.options[index]!.disabled) ?? checked[0];
      return { checked: isArrayChoice(field) || single === undefined ? checked : [single], otherOn: false, other: '' };
    }),
    cards: form.cards.map(() => null),
  };
}

/** Answers kept from an earlier showing of the same card, when they still fit the form; else null. */
export function restoreAnswers(form: FormModel, draft: string | undefined): FormAnswers | null {
  if (!draft) return null;
  let saved: unknown;
  try {
    saved = JSON.parse(draft);
  } catch {
    return null;
  }
  const { fields, cards } = (saved ?? {}) as Partial<FormAnswers>;
  if (!Array.isArray(fields) || !Array.isArray(cards) || fields.length !== form.fields.length || cards.length !== form.cards.length) return null;
  const fits = form.fields.every((field, index) => {
    const answer = fields[index] as Partial<TextAnswer & ChoiceAnswer> | null;
    if (!answer || typeof answer !== 'object') return false;
    if (field.kind === 'text') return typeof answer.text === 'string';
    return Array.isArray(answer.checked) && answer.checked.every((at: unknown) => Number.isInteger(at) && (at as number) >= 0 && (at as number) < field.options.length)
      && typeof answer.otherOn === 'boolean' && typeof answer.other === 'string';
  });
  return fits && cards.every((card) => card === null || typeof card === 'boolean') ? { fields, cards } : null;
}

/** The "Other" text a choice answer carries; empty when the field has no such answer or it is not chosen. */
function otherText(field: ChoiceField, answer: ChoiceAnswer): string {
  return field.other && answer.otherOn ? answer.other.trim() : '';
}

/** The value a field submits; undefined when it submits nothing (no option chosen). */
export function fieldValue(field: FormField, answer: FieldAnswer): FormValue | undefined {
  if (field.kind === 'text') {
    const text = 'text' in answer ? answer.text : '';
    if (isNumeric(field) && text.trim() !== '') {
      const number = Number(text);
      if (Number.isFinite(number)) return number;
    }
    return text;
  }
  if (!('checked' in answer)) return isArrayChoice(field) ? [] : undefined;
  // One entry per option value: the engine refuses a value listed twice.
  const values: string[] = [];
  field.options.forEach((option, index) => {
    if (answer.checked.includes(index) && !option.disabled && !values.includes(option.value)) values.push(option.value);
  });
  const typed = otherText(field, answer);
  if (isArrayChoice(field)) return typed && !values.includes(typed) ? [...values, typed] : values;
  return typed || values[0];
}

/** `^(?:pattern)$` as HTML matches `pattern`; undefined for an invalid pattern (it is ignored). */
function compilePattern(pattern: string): RegExp | undefined {
  try {
    return new RegExp(`^(?:${pattern})$`, 'v');
  } catch {
    return undefined;
  }
}

/**
 * Why the answer cannot be submitted (the engine fails the whole `ask` call on such data), or undefined when it can:
 * `required` (blank text counts as empty), numeric `min`/`max`, `minlength`/`maxlength`, `email`, `url` and `pattern`.
 */
export function fieldIssue(field: FormField, answer: FieldAnswer): FormIssue | undefined {
  const value = fieldValue(field, answer);
  if (field.kind === 'choice') {
    // Typed text that names a switched-off option would be read as that option, which cannot be submitted.
    const typed = 'checked' in answer ? otherText(field, answer) : '';
    if (typed && field.options.some((option) => option.value === typed) && !field.options.some((option) => option.value === typed && !option.disabled)) return { code: 'unavailable' };
    const empty = value === undefined || (Array.isArray(value) && value.length === 0);
    if (!field.required || !empty) return undefined;
    return { code: isArrayChoice(field) ? 'selectOne' : 'required' };
  }
  const text = value === undefined ? '' : String(value);
  if (text.trim() === '') return field.required ? { code: 'required' } : undefined;
  if (isNumeric(field)) {
    const number = Number(text);
    if (!Number.isFinite(number)) return { code: 'number' };
    if (field.min !== undefined && number < field.min) return { code: 'min', arg: field.min };
    if (field.max !== undefined && number > field.max) return { code: 'max', arg: field.max };
  }
  if (field.minLength !== undefined && text.length < field.minLength) return { code: 'minLength', arg: field.minLength };
  if (field.maxLength !== undefined && text.length > field.maxLength) return { code: 'maxLength', arg: field.maxLength };
  if (field.type === 'email' && !/^[^\s@]+@[^\s@]+$/.test(text)) return { code: 'email' };
  if (field.type === 'url' && !URL.canParse(text)) return { code: 'url' };
  if (field.pattern && compilePattern(field.pattern)?.test(text) === false) return { code: 'pattern', arg: field.pattern.length > 40 ? `${field.pattern.slice(0, 39)}…` : field.pattern };
  return undefined;
}

/**
 * The `data` of the answer, by control name: hidden inputs, then each field's value, then each answered card.
 * Fields that share a name share one entry; a later field's blank answer does not replace an earlier field's real one.
 */
export function formData(form: FormModel, answers: FormAnswers): FormData {
  // A null prototype keeps a control named `__proto__` an ordinary key.
  const data: FormData = Object.create(null);
  for (const [name, value] of form.hidden) data[name] = value;
  const filled = new Set<string>();
  form.fields.forEach((field, index) => {
    if (!field.name) return;
    const value = fieldValue(field, answers.fields[index]!);
    if (value === undefined) return;
    const blank = value === '' || (Array.isArray(value) && value.length === 0);
    if (blank && filled.has(field.name)) return;
    if (!blank) filled.add(field.name);
    data[field.name] = value;
  });
  form.cards.forEach((card, index) => {
    const verdict = answers.cards[index];
    if (card.name && typeof verdict === 'boolean') data[card.name] = verdict;
  });
  return data;
}
