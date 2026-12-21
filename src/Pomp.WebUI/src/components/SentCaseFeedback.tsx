import { parseSentCaseFeedback, sentCaseFeedbackSummary } from '../caseFeedbackMessage';
import { mentionHints, omitClippedFile, referenceName, referenceTitle, splitUserReferences } from '../inlineFileReferences';
import { EditorContextChip } from './EditorContextChip';
import { useT } from '../i18n';
import { plainControls, revealControls } from './RevealControls';
import { Icon } from './Icon';
import { ChatText, PartnerMentionLabel } from './ChatNames';
import './caseFeedback.css';

/** `typed`: the user's own words, where an agent or team name is shown as one only after `@` (ChatText). */
export function UserReferenceText({ text, reveal = false, singleLine = false, typed = false }: { text: string; reveal?: boolean; singleLine?: boolean; typed?: boolean }) {
  const parts = splitUserReferences(text);
  const hints = mentionHints(parts, part => typeof part !== 'string' && 'mention' in part ? part : undefined);
  return <>{parts.map((part, i) => {
    if (typeof part === 'string') return <ChatText key={i} text={singleLine ? part.replace(/\s+/gu, ' ') : part} reveal={reveal} typed={typed} />;
    if ('startLine' in part) return <EditorContextChip key={i} context={part} />;
    if ('kind' in part) return <span key={i} data-testid="inline-mention-chip" className="partner-mention-label inline-mention-chip" title={`@${part.id}`}><PartnerMentionLabel partner={part} /></span>;
    const location = plainControls(referenceTitle(part));
    return <span key={i} className="editor-context-chip" data-testid="inline-file-chip" role="note" title={location} aria-label={location}>
      <Icon name="file" size={12} /><span className="editor-context-name">{revealControls(hints?.get(part)?.name ?? referenceName(part))}</span>
    </span>;
  })}</>;
}

/** Compact list rows share the same ordered file and code chips as the sent bubble. */
export function UserTextPreview({ text, truncated = false }: { text: string; truncated?: boolean }) {
  const t = useT();
  const summary = sentCaseFeedbackSummary(text, t);
  return summary === null ? <UserReferenceText text={truncated ? omitClippedFile(text) : text} reveal typed /> : <>{revealControls(summary)}</>;
}

/** The user's text in a bubble; the host's case-comment message is shown as the cases and comments the user wrote. */
export function UserTextBody({ text, reveal = false }: { text: string; reveal?: boolean }) {
  const t = useT();
  const feedback = parseSentCaseFeedback(text);
  if (!feedback) return <div className="user-text user-text-content" data-testid="user-text-content"><UserReferenceText text={text} reveal={reveal} typed /></div>;
  return (
    <div className="case-sent" data-testid="case-sent">
      <div className="case-sent-head">{t('cases.sent', { count: feedback.count, total: feedback.total })}</div>
      <ol className="case-sent-list">
        {feedback.cases.map(item => (
          <li key={item.caseId} data-testid={`case-sent-${item.caseId}`}>
            <strong className="case-sent-title">{revealControls(item.title)}</strong>
            <div className="user-text"><ChatText text={item.comment} reveal typed /></div>
            {item.extra && <div className="user-text case-sent-extra"><ChatText text={item.extra} reveal typed /></div>}
          </li>
        ))}
      </ol>
    </div>
  );
}
