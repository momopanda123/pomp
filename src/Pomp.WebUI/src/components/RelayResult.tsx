import { memo } from 'react';
import { useT } from '../i18n';
import type { RelayResultItem } from '../state';
import { useRoleTitle, useTeamTitle } from '../teamsCache';
import { Markdown } from './Markdown';
import { BubbleFooter } from './BubbleFooter';
import { RelayHeader } from './Messages';
import { plainControls, revealControls } from './RevealControls';

/** What came back from the agent or team a message was sent to: its outcome and final answer, once (the work itself stays in that tab). */
export const RelayResultCard = memo(function RelayResultCard({ item }: { item: RelayResultItem }) {
  const t = useT();
  const teamTitle = useTeamTitle(item.target.id);
  const roleTitle = useRoleTitle(item.target.id);
  const team = item.target.kind === 'team';
  const name = team ? teamTitle : item.target.kind === 'main' ? t('state.agent') : roleTitle;
  const text = item.text;
  return <div className={`relay-result ${item.status}`} role="group" aria-label={plainControls(t(team ? 'relay.teamResultTitle' : 'relay.resultTitle', { name }))} data-testid="relay-result" data-relay-status={item.status}>
    <RelayHeader target={item.target} status={item.status} result />
    {text ? <Markdown text={text} />
      : item.status === 'done' && <div className="relay-result-note">{t(team ? 'msg.noTeamReplies' : 'relay.noText')}</div>}
    {item.truncated && <div className="relay-result-note" data-testid="relay-result-truncated">{t('relay.truncated')}</div>}
    {item.error && <div className="relay-result-error" role="alert">{revealControls(item.error)}</div>}
    {text && <BubbleFooter item={item} />}
  </div>;
});
