// The texts POMP shows, as the translation files must cover them: key -> { english, korean }.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { findCalls, findPairs, sourceFiles, template } from './host-texts.mjs';

export const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const src = (...parts) => path.join(root, 'src', ...parts);
export const LOCALES = ['ja', 'zh-Hans', 'zh-Hant', 'de', 'fr', 'es', 'pt-BR', 'it', 'ru', 'pl', 'cs', 'tr', 'nb'];
export const files = {
  host: code => src('Pomp.Contracts', 'Texts', `${code}.json`),
  extension: code => src('Pomp.OmpExtension', 'lib', 'texts', `${code}.json`),
  web: code => src('Pomp.WebUI', 'src', 'i18n', 'locales', `${code}.json`),
};

const add = (texts, english, korean) => {
  if (!/\p{L}/u.test(english.replace(/\{\w+\}/g, ''))) return; // punctuation around values
  const entry = texts.get(english) ?? { english, korean: new Set() };
  entry.korean.add(korean); texts.set(english, entry);
};

/** Pairs written "Korean, English", the messengers' Label/LabelKo properties and the skill catalog. */
export function hostTexts() {
  const texts = new Map();
  for (const project of ['Pomp.Contracts', 'Pomp.Core', 'Pomp.Tools', 'Pomp.VisualStudio']) for (const file of sourceFiles(src(project), '.cs')) {
    const text = fs.readFileSync(file, 'utf8');
    for (const pair of findPairs(text, true)) {
      if (pair.holes.length) throw new Error(`${file}:${pair.line} builds a text from pieces; use {0} places: ${pair.english}`);
      add(texts, pair.english, pair.korean);
    }
    for (const name of ['Name', 'Label', 'Help']) for (const match of text.matchAll(new RegExp(`\\b${name}Ko = (?=")`, 'g'))) {
      const korean = literalSum(text, match.index + match[0].length);
      // The English property belongs to the same object: the nearest one on either side.
      const english = [...text.matchAll(new RegExp(`\\b${name} = (?=")`, 'g'))].sort((a, b) => Math.abs(a.index - match.index) - Math.abs(b.index - match.index))[0];
      add(texts, literalSum(text, english.index + english[0].length), korean);
    }
  }
  const catalog = JSON.parse(fs.readFileSync(src('Pomp.OmpExtension', 'catalog', 'catalog.json'), 'utf8'));
  for (const entry of catalog.entries) {
    if (entry.titleKo) add(texts, entry.title, entry.titleKo);
    if (entry.descriptionKo) add(texts, entry.description, entry.descriptionKo);
    for (const input of entry.inputs ?? []) if (input.labelKo) add(texts, input.label, input.labelKo);
  }
  return texts;
}

function literalSum(text, at) {
  const end = /[;,}](?=\s*(?:\n|\}|\w+ =|$))/; // enough for object initializers: a literal never ends a line with these outside its quotes
  let depth = false, i = at;
  for (; i < text.length; i++) {
    if (text[i] === '\\' && depth) { i++; continue; }
    if (text[i] === '"') depth = !depth;
    else if (!depth && end.test(text[i])) break;
    else if (!depth && (text[i] === ',' || text[i] === '}')) break;
  }
  return template(text.slice(at, i).trim(), true).text;
}

export function extensionTexts() {
  const texts = new Map();
  for (const folder of ['extensions', 'lib']) for (const file of sourceFiles(src('Pomp.OmpExtension', folder), '.ts')) {
    for (const call of findCalls(fs.readFileSync(file, 'utf8'), ['pick'], false)) {
      if (/^\w+: string/.test(call.args[0])) continue; // its own declaration
      const korean = template(call.args[0], false), english = template(call.args[1], false);
      if (!korean || !english || korean.holes.length || english.holes.length) throw new Error(`${file}:${call.line} must be pick("…{0}…", "…{0}…", value)`);
      add(texts, english.text, korean.text);
    }
  }
  return texts;
}

/** The chat page's own table, read by running its module. */
export async function webTexts() {
  const { build } = await import(pathToFileURL(path.join(root, 'src', 'Pomp.WebUI', 'node_modules', 'vite', 'dist', 'node', 'index.js')).href);
  const result = await build({
    root: src('Pomp.WebUI'), configFile: false, logLevel: 'error',
    build: { write: false, minify: false, lib: { entry: src('Pomp.WebUI', 'src', 'i18n', 'messages.ts'), formats: ['es'] } },
  });
  const code = (Array.isArray(result) ? result[0] : result).output[0].code;
  const { ko, en } = await import('data:text/javascript;base64,' + Buffer.from(code).toString('base64'));
  return new Map(Object.keys(en).filter(key => /\p{L}/u.test(en[key].replace(/\{\w+\}/g, ''))).map(key => [key, { english: en[key], korean: new Set([ko[key]]) }]));
}
