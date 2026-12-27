import { existsSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';

/**
 * Generates `dist/THIRD-PARTY-NOTICES.txt` from the non-dev packages in `package-lock.json` and `node_modules`.
 * Type-only `@types/*` packages emit no runtime code into the bundle and are excluded.
 */
export function writeThirdPartyNotices(root) {
  const lock = JSON.parse(readFileSync(resolve(root, 'package-lock.json'), 'utf8'));
  const entries = new Map();

  for (const [key, meta] of Object.entries(lock.packages ?? {})) {
    if (!key || meta.dev) continue;
    const dir = resolve(root, key);
    const pkgPath = join(dir, 'package.json');
    if (!existsSync(pkgPath)) continue;
    const pkg = JSON.parse(readFileSync(pkgPath, 'utf8'));
    const name = pkg.name ?? key.replace(/^.*node_modules\//, '');
    if (name.startsWith('@types/')) continue;
    const id = `${name}@${pkg.version}`;
    if (entries.has(id)) continue;

    const files = readdirSync(dir);
    const licenseFile = files.find(f => /^licen[cs]e(?:\.(?:txt|md|apache|mit))?$/i.test(f));
    const noticeFile = files.find(f => /^notice(?:\.(?:txt|md))?$/i.test(f));
    const licenseId = typeof pkg.license === 'string' ? pkg.license : pkg.license?.type ?? 'See license text';
    const rawLicense = licenseFile ? readFileSync(join(dir, licenseFile), 'utf8').replace(/\r\n/g, '\n').trim() : '';
    const rawNotice = noticeFile ? readFileSync(join(dir, noticeFile), 'utf8').replace(/\r\n/g, '\n').trim() : '';
    const repo = typeof pkg.repository === 'string' ? pkg.repository : pkg.repository?.url ?? '';
    const author = typeof pkg.author === 'string' ? pkg.author : pkg.author?.name ?? '';

    let text = rawLicense;
    if (!text) {
      const parts = [`License: ${licenseId}`];
      if (author) parts.push(`Author: ${author}`);
      if (repo) parts.push(`Repository: ${repo}`);
      text = parts.join('\n');
    }
    if (rawNotice) text += `\n\n--- NOTICE ---\n${rawNotice}`;
    entries.set(id, { id, name, version: pkg.version, licenseId, text });
  }

  const sorted = [...entries.values()].sort((a, b) => a.id.localeCompare(b.id, 'en'));
  const header = [
    'POMP WebUI — Third-Party Software Notices',
    '=========================================',
    '',
    'Generated from src/Pomp.WebUI/package-lock.json for all non-dev runtime',
    'packages bundled into the POMP WebUI. Dual-licensed packages (such as',
    'DOMPurify, MPL-2.0 OR Apache-2.0) are used under Apache-2.0.',
    '',
    `Packages (${sorted.length}):`,
    ...sorted.map(e => `- ${e.id} (${e.licenseId})`),
    '',
  ].join('\n');

  const body = sorted
    .map(e => `${'='.repeat(79)}\n${e.id} (${e.licenseId})\n${'-'.repeat(79)}\n\n${e.text}`)
    .join('\n\n');

  writeFileSync(resolve(root, 'dist', 'THIRD-PARTY-NOTICES.txt'), `${header}\n${body}\n`, 'utf8');
}
