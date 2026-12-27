// Every text POMP shows has a translation in every language, with the same places, line breaks and edges.
// node tests/translations.mjs [code]
import assert from 'node:assert/strict';
import fs from 'node:fs';
import { extensionTexts, files, hostTexts, LOCALES, webTexts } from './lib/texts.mjs';

const areas = { host: hostTexts(), extension: extensionTexts(), web: await webTexts() };
const places = text => (text.match(/\{\w+\}/g) ?? []).sort().join(' ');
const breaks = text => text.split('\n').length;
const edges = text => JSON.stringify([/^[ \n]*/.exec(text)[0], /[ \n]*$/.exec(text)[0]]);
const problems = [];
const wanted = process.argv[2] ? [process.argv[2]] : LOCALES;
for (const code of wanted) for (const [area, texts] of Object.entries(areas)) {
  const table = JSON.parse(fs.readFileSync(files[area](code), 'utf8'));
  const say = (key, what) => problems.push(`${code} ${area}: ${what}: ${JSON.stringify(key)}`);
  for (const [key, { english }] of texts) {
    const text = table[key];
    if (typeof text !== 'string' || !text.trim()) say(key, 'no translation');
    else if (places(text) !== places(english)) say(key, 'other places');
    else if (breaks(text) !== breaks(english)) say(key, 'other line breaks');
    else if (edges(text) !== edges(english)) say(key, 'other spaces at the ends');
    else if (/[가-힣]/.test(text)) say(key, 'Korean left');
  }
  for (const key of Object.keys(table)) if (!texts.has(key)) say(key, 'unused');
}
assert.equal(problems.length, 0, `${problems.length} problems\n${problems.slice(0, 100).join('\n')}`);
console.log(`PASS: ${Object.values(areas).reduce((n, texts) => n + texts.size, 0)} texts in ${wanted.length} languages.`);
