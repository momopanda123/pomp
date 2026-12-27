// Finds the Korean/English text pairs of the host (C#) and the engine extension (TypeScript) without compiling them.
// Used by scripts and tests that keep the translation files complete.
import fs from 'node:fs';
import path from 'node:path';

const SKIP = new Set(['node_modules', 'obj', 'bin', 'dist', 'vendor', 'web']);

export function sourceFiles(root, extension) {
  const found = [];
  const walk = folder => {
    for (const entry of fs.readdirSync(folder, { withFileTypes: true })) {
      const full = path.join(folder, entry.name);
      if (entry.isDirectory()) { if (!SKIP.has(entry.name)) walk(full); }
      else if (entry.name.endsWith(extension)) found.push(full);
    }
  };
  walk(root);
  return found.sort();
}

const ESCAPES = { n: '\n', r: '\r', t: '\t', 0: '\0', '"': '"', "'": "'", '`': '`', '\\': '\\', $: '$' };

/** Reads one string literal at `i`. Interpolated literals come back with `holes`. Null when no literal starts there. */
export function readLiteral(text, i, csharp) {
  const start = i;
  let verbatim = false, interpolated = false;
  if (csharp) while (text[i] === '$' || text[i] === '@') { if (text[i] === '$') interpolated = true; else verbatim = true; i++; }
  const quote = text[i];
  if (quote !== '"' && (csharp || (quote !== "'" && quote !== '`'))) return null;
  if (!csharp && quote === '`') interpolated = true;
  if (csharp && text.startsWith('"""', i) && !verbatim) { // raw text: never shown to a user, only skipped
    const fence = /^"+/.exec(text.slice(i, i + 20))[0];
    if (fence.length > 2 && fence.length !== 4) { const close = text.indexOf(fence, i + fence.length); return { value: '', holes: [], interpolated: true, end: close + fence.length }; }
  }
  i++;
  let value = ''; const holes = [];
  for (;;) {
    const c = text[i];
    if (c === undefined) throw new Error('unterminated literal at ' + start);
    if (c === quote) {
      if (verbatim && text[i + 1] === quote) { value += quote; i += 2; continue; }
      return { value, holes, interpolated: holes.length > 0, end: i + 1 };
    }
    if (c === '\\' && !verbatim) {
      const next = text[i + 1];
      if (next === 'u') {
        if (text[i + 2] === '{') { const close = text.indexOf('}', i); value += String.fromCodePoint(parseInt(text.slice(i + 3, close), 16)); i = close + 1; continue; }
        value += String.fromCharCode(parseInt(text.slice(i + 2, i + 6), 16)); i += 6; continue;
      }
      if (next === '\n') { i += 2; continue; }
      value += ESCAPES[next] ?? '\\' + next; i += 2; continue;
    }
    if (interpolated && csharp && (c === '{' || c === '}') && text[i + 1] === c) { value += c; i += 2; continue; }
    if (interpolated && (csharp ? c === '{' : c === '$' && text[i + 1] === '{')) {
      const from = i + (csharp ? 1 : 2);
      const end = skipCode(text, from, csharp, ['}']);
      value += '{' + holes.length + '}'; holes.push(text.slice(from, end)); i = end + 1; continue;
    }
    value += c; i++;
  }
}

/** The index of the first of `stops` at nesting depth zero. */
export function skipCode(text, i, csharp, stops) {
  let depth = 0;
  for (; i < text.length; i++) {
    const c = text[i];
    if (depth === 0 && stops.includes(c)) return i;
    if (c === '/' && text[i + 1] === '/') { i = text.indexOf('\n', i); if (i < 0) return text.length; continue; }
    if (c === '/' && text[i + 1] === '*') { i = text.indexOf('*/', i + 2) + 1; if (i === 0) throw new Error('unterminated comment'); continue; }
    if (csharp && c === "'") { i += text[i + 1] === '\\' ? 3 : 2; while (i < text.length && text[i] !== "'") i++; continue; }
    if (c === '"' || (!csharp && (c === "'" || c === '`')) || (csharp && (c === '$' || c === '@') && /^[$@]{1,3}"/.test(text.slice(i, i + 4)))) {
      i = readLiteral(text, i, csharp).end - 1; continue;
    }
    if (c === '(' || c === '[' || c === '{') depth++;
    else if (c === ')' || c === ']' || c === '}') depth--;
  }
  return i;
}

/** The arguments of the call whose opening parenthesis is at `open`. */
export function callArguments(text, open, csharp) {
  const args = [];
  let i = open + 1;
  for (;;) {
    const end = skipCode(text, i, csharp, [',', ')']);
    const arg = text.slice(i, end).trim();
    if (arg) args.push(arg);
    if (text[end] !== ',') return { args, end: end + 1 };
    i = end + 1;
  }
}

/** "literal" + "literal" folded into one text; null when any part is not a plain literal. */
export function constantText(arg, csharp) {
  let i = 0, value = '';
  for (;;) {
    while (/\s/.test(arg[i] ?? '')) i++;
    const literal = readLiteral(arg, i, csharp);
    if (!literal || literal.interpolated) return null;
    value += literal.value; i = literal.end;
    while (/\s/.test(arg[i] ?? '')) i++;
    if (i >= arg.length) return value;
    if (arg[i] !== '+') return null;
    i++;
  }
}

/** Calls of `names` (Pick, L, ...) in one source text. */
export function findCalls(text, names, csharp) {
  const calls = [];
  const pattern = new RegExp(`(?<![\\w])(${names.join('|')})\\(`, 'g');
  for (let match; (match = pattern.exec(text));) {
    const line = text.lastIndexOf('\n', match.index) + 1;
    if (/^\s*(\/\/|\*)/.test(text.slice(line, match.index))) continue;
    const open = match.index + match[0].length - 1;
    const { args, end } = callArguments(text, open, csharp);
    calls.push({ name: match[1], index: match.index, end, args, line: text.slice(0, match.index).split('\n').length });
  }
  return calls;
}

const HANGUL = /[가-힣]/;

/** Every opening parenthesis of the code itself (none inside literals or comments). */
function* parentheses(text, csharp) {
  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if (c === '/' && text[i + 1] === '/') { i = text.indexOf('\n', i); if (i < 0) return; continue; }
    if (c === '/' && text[i + 1] === '*') { i = text.indexOf('*/', i + 2) + 1; if (i === 0) throw new Error('unterminated comment'); continue; }
    if (csharp && c === "'") { i += text[i + 1] === '\\' ? 3 : 2; while (i < text.length && text[i] !== "'") i++; continue; }
    if (c === '"' || (csharp && (c === '$' || c === '@') && /^[$@]{1,3}"/.test(text.slice(i, i + 4)))) {
      const literal = readLiteral(text, i, csharp);
      // Calls inside the holes of an interpolated text count too.
      if (literal.holes.length) for (let at = i, h = 0; h < literal.holes.length; h++) {
        at = text.indexOf(literal.holes[h], at);
        for (const open of parentheses(literal.holes[h], csharp)) yield at + open;
        at += literal.holes[h].length;
      }
      i = literal.end - 1; continue;
    }
    if (c === '(') yield i;
  }
}

/** Splits an expression at its top-level `+`; null when it has another top-level operator (a conditional, `??`). */
export function sumParts(arg, csharp) {
  const parts = [];
  for (let i = 0; ;) {
    const end = skipCode(arg, i, csharp, ['+', '?', '=']);
    if (end < arg.length && arg[end] === '?' && arg[end + 1] !== '.' && arg[end + 1] !== '[') return null;
    if (end < arg.length && arg[end] === '=') return null;
    if (end < arg.length && arg[end] === '?') { // a?.b stays one operand
      const rest = skipCode(arg, end + 1, csharp, ['+', '?', '=']);
      if (arg[rest] === '?' || arg[rest] === '=') return null;
      parts.push(arg.slice(i, rest).trim()); if (rest >= arg.length) return parts; i = rest + 1; continue;
    }
    parts.push(arg.slice(i, end).trim());
    if (end >= arg.length) return parts;
    i = end + 1;
  }
}

/** "a " + x + $" b {y}" as the template "a {0} b {1}" with holes [x, y]; `known` keeps the numbering of an earlier template. */
export function template(arg, csharp, known = []) {
  const parts = sumParts(arg, csharp);
  if (!parts) return null;
  const holes = [...known]; let text = '', literals = 0;
  const hole = code => { let at = holes.indexOf(code); if (at < 0) { at = holes.length; holes.push(code); } return '{' + at + '}'; };
  for (const part of parts) {
    const literal = part && readLiteral(part, 0, csharp);
    if (literal && literal.end === part.length) {
      literals++;
      let index = 0;
      text += literal.holes.length
        ? literal.value.replace(/\{(\d+)\}/g, (whole, n) => Number(n) === index ? hole(literal.holes[index++].trim()) : whole)
        : literal.value;
    } else text += hole(part);
  }
  return literals ? { text, holes } : null;
}

/** Neighbouring arguments (or tuple items) that hold a Korean text and then its English one. */
export function findPairs(text, csharp) {
  const pairs = [];
  for (const open of parentheses(text, csharp)) {
    const { args, end } = callArguments(text, open, csharp);
    for (let i = 0; i + 1 < args.length; i++) {
      const korean = template(args[i], csharp), english = template(args[i + 1], csharp, korean?.holes);
      if (!korean || !HANGUL.test(korean.text) || !english || HANGUL.test(english.text)) continue;
      const name = /(\w+)$/.exec(text.slice(Math.max(0, open - 60), open))?.[1] ?? '';
      pairs.push({ name, open, end, args, index: i, korean: korean.text, english: english.text, holes: english.holes,
        line: text.slice(0, open).split('\n').length });
    }
  }
  return pairs;
}
