import { useMemo } from 'react';
import { parseTerminalDiagnostics } from '../terminalDiagnostics';
import { useT } from '../i18n';
import { revealControls } from './RevealControls';
export function TerminalDiagnostics({ output, truncated }: { output: string; truncated: boolean }) {
  const report = useMemo(() => parseTerminalDiagnostics(output), [output]); const t = useT();
  return <details className="terminal-diagnostics">
    <summary>{t('terminal.findings')} ({report.findings.length})</summary>

    <ol>{report.findings.map((finding, index) => <li key={index}>
      <strong>{finding.severity}{finding.code ? ` ${revealControls(finding.code)}` : ''}</strong>{' '}
      {finding.path && <span>{revealControls(finding.path)}{finding.line ? `:${finding.line}` : ''}{finding.column ? `:${finding.column}` : ''} · </span>}
      {revealControls(finding.message)}{finding.occurrences > 1 ? ` (×${finding.occurrences})` : ''}
    </li>)}</ol>
    {(truncated || report.limited) && <p>{t('terminal.truncated')}</p>}
  </details>;
}
