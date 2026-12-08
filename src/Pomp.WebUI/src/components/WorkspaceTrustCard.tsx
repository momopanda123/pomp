import { useEffect, useRef, useState } from 'react';
import { newId } from '../format';
import { useT, type MessageKey } from '../i18n';
import { onMessage, send, type UiToHost, type WorkspaceTrustState } from '../protocol';
import { Icon } from './Icon';
import { revealControls } from './RevealControls';

const KINDS = ['settings', 'mcp', 'tools', 'lsp', 'plugins', 'extensions', 'include', 'advisors'];

/**
 * In place of the connection banner when omp did not start because the workspace has engine configuration the user has not trusted
 * (bridge reason `workspaceTrustRequired`, docs/ui-protocol.md "작업 영역 신뢰"): what omp would run, each file openable in VS, and
 * trust (exactly the listed set: its fingerprint) or don't start. Nothing here starts omp but "trust".
 */
export function WorkspaceTrustCard({ review = false, onTrusted }: { review?: boolean; onTrusted?: () => void }) {
  const t = useT();
  const [state, setState] = useState<WorkspaceTrustState>();
  const [pending, setPending] = useState(false);
  const [error, setError] = useState('');
  const [declined, setDeclined] = useState(false);
  const request = useRef<{ id: string; action: UiToHost['workspace/trust']['action'] } | undefined>(undefined);

  function command(action: UiToHost['workspace/trust']['action'], extra: Partial<UiToHost['workspace/trust']> = {}) {
    if (request.current) return;
    const requestId = newId();
    request.current = { id: requestId, action };
    if (!send('workspace/trust', { requestId, action, root: state?.root, ...extra })) {
      request.current = undefined; setError(t('error.hostUnavailable')); return;
    }
    setPending(true); setError('');
  }

  useEffect(() => onMessage(message => {
    if (message.type !== 'workspace/trustState') return;
    const reply = request.current && message.payload.requestId === request.current.id ? request.current : undefined;
    if (message.payload.requestId && !reply) return;
    setState(message.payload);
    if (reply) {
      request.current = undefined; setPending(false); setError(message.payload.error ?? '');
      if (reply.action === 'trust' && message.payload.trusted && !message.payload.error) onTrusted?.();
    }
  }), [onTrusted]);
  // The launch may have posted its state before this card mounted: ask once.
  useEffect(() => { command('refresh'); }, []);
  useEffect(() => {
    if (!pending) return;
    const timer = window.setTimeout(() => { request.current = undefined; setPending(false); setError(t('error.hostUnavailable')); }, 15000);
    return () => window.clearTimeout(timer);
  }, [pending, t]);

  if (!state || (!review && (!state.required || state.trusted))) {
    return <div className="banner warning" role="status" data-testid="workspace-trust-checking">
      <span className="banner-text">{error || t('trust.checking')}</span>
      {error && <button type="button" className="btn small" disabled={pending} onClick={() => command('refresh')}>{t('setup.retry')}</button>}
    </div>;
  }
  const kind = (value: string) => t((KINDS.includes(value) ? `trust.kind.${value}` : 'trust.kind.settings') as MessageKey);
  return <div className="banner warning workspace-trust" role="alert" data-testid="workspace-trust">
    <Icon name="warning" size={14} />
    <div className="banner-text">
      {review && <code className="banner-detail">{revealControls(state.root)}</code>}
      <strong>{t(!state.required ? 'policy.trust.notNeeded' : state.trusted ? 'policy.trust.accepted' : 'trust.title')}</strong>
      <ul className="workspace-trust-files" data-testid="workspace-trust-files">{state.files.map(file => <li key={file.path + '\0' + (file.detail ?? '')}>
        <code title={file.path}>{revealControls(file.path)}</code>
        <span className="workspace-trust-kind">{kind(file.kind)}{file.detail && <> · {revealControls(file.detail)}</>}</span>
        <button type="button" className="btn subtle small" data-testid={`workspace-trust-open-${file.path}`} disabled={pending} onClick={() => command('open', { path: file.path })}>{t('trust.open')}</button>
      </li>)}</ul>
      {state.truncated && <span className="banner-detail">{t('trust.more')}</span>}
      {declined && <span className="banner-detail" role="status" data-testid="workspace-trust-declined">{t('trust.declined')}</span>}
      {error && <span className="banner-detail workspace-trust-error" role="alert" data-testid="workspace-trust-error">{revealControls(error)}</span>}
    </div>
    {state.required && !state.trusted && <span className="banner-actions">
      <button type="button" className="btn primary" data-testid="workspace-trust-accept" disabled={pending || state.truncated || !state.fingerprint} onClick={() => command('trust', { fingerprint: state.fingerprint })}>{t(review ? 'policy.trust.accept' : 'trust.trust')}</button>
      {!review && !declined && <button type="button" className="btn" data-testid="workspace-trust-decline" disabled={pending} onClick={() => setDeclined(true)}>{t('trust.decline')}</button>}
    </span>}
  </div>;
}
