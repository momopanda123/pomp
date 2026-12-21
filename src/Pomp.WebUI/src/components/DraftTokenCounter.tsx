import { useEffect, useState } from 'react';
import { useT } from '../i18n';
import { newId } from '../format';
import { onMessage, send, type HostToUi, type ModelInfo, type RequestFile } from '../protocol';
import type { ComposerState } from '../composerState';
import { plainControls } from './RevealControls';

/** Mounted only while the basket is open. The host renders the session's actual selected knowledge and file references together. */
export function DraftTokenCounter({ files, requestFiles, readOnly, selectionVersion, root, sessionId, model, connected, locale }: {
  files: ComposerState['attachments']; requestFiles?: RequestFile[]; readOnly?: boolean; selectionVersion: string; root?: string; sessionId?: string; model?: ModelInfo; connected: boolean; locale: string;
}) {
  const [result, setResult] = useState<HostToUi['workspace/tokenCount']>();
  const t = useT();
  const modelId = model?.id; const provider = model?.provider;
  const available = connected && !!root && !!sessionId && !!modelId && !!provider;
  useEffect(() => {
    setResult(undefined);
    if (!available) return;
    const requestId = newId();
    let timeout: number;
    const unsubscribe = onMessage(message => {
      if (message.type !== 'workspace/tokenCount' || message.payload.requestId !== requestId) return;
      window.clearTimeout(timeout);
      const data = message.payload;
      if (data.error) { setResult(data); return; }
      if (data.root?.replaceAll('\\', '/').toLowerCase() !== root.replaceAll('\\', '/').toLowerCase() || data.modelId !== modelId || data.provider !== provider ||
        !Number.isSafeInteger(data.tokens) || data.tokens! < 0 || data.tokens! > 512000 ||
        !data.method || !['catalog-native', 'fallback-native', 'byte-upperbound', 'byte-estimate', 'empty'].includes(data.method)) {
        setResult({ requestId, error: t('tools.failed') }); return;
      }
      setResult(data);
    });
    const debounce = window.setTimeout(() => {
      timeout = window.setTimeout(() => setResult({ requestId, error: t('setup.noReply') }), 12000);
      if (!send('workspace/countDraftTokens', { requestId, root, sessionId, modelId, provider, text: '', attachments: files.filter(file => !file.inlineOnly).map(file => ({ path: file.fullPath })),
        ...(requestFiles?.length ? { requestFiles } : {}), ...(readOnly ? { readOnly: true } : {}) })) {
        window.clearTimeout(timeout); setResult({ requestId, error: t('error.hostUnavailable') });
      }
    }, 180);
    return () => { unsubscribe(); window.clearTimeout(debounce); window.clearTimeout(timeout); };
  }, [available, root, sessionId, modelId, provider, files, requestFiles, readOnly, selectionVersion, t]);

  const estimated = result?.estimated || result?.method === 'byte-estimate' || result?.method === 'byte-upperbound';
  return <span role="status" className="draft-token-result" data-testid="basket-token-result"
    title={result?.error ? plainControls(result.error) : t('basket.totalHint')}>
    {!available || result?.error ? '—' : result?.tokens == null ? '…' :
      t(estimated ? 'tokens.estimate' : 'tokens.exact', { count: result.tokens.toLocaleString(locale) })}
  </span>;
}
