import { fileIdentity, requestFileIdentity } from './composerState';
import type { Translate } from './i18n';
import type { DraftRequestFile, WorkspaceFile } from './protocol';
import type { AssistantItem, TranscriptItem, UserItem } from './state';

/** A message that began a turn, not one that went into a running one or came from another conversation. */
const beginsTurn = (item: TranscriptItem): boolean => item.kind === 'user' && !item.steered && !item.subagentAccepted && !item.relay;

/** No request stands before `answer` on the page: its own can only be on an earlier one. */
export const questionIsEarlier = (items: readonly TranscriptItem[], answer: AssistantItem): boolean => {
  const end = items.findIndex(item => item.key === answer.key);
  return end >= 0 && !items.slice(0, end).some(beginsTurn);
};

/** The files of the turn's messages, each once: a file named again counts as it was last (its range's fingerprint), but stays strict. */
function turnFiles(messages: readonly UserItem[]): { attachments: WorkspaceFile[]; requestFiles: DraftRequestFile[] } {
  const attachments = new Map<string, WorkspaceFile>(), requestFiles = new Map<string, DraftRequestFile>();
  for (const message of messages) {
    for (const file of message.attachments ?? []) attachments.set(fileIdentity(file.fullPath), file);
    for (const file of message.requestFiles ?? []) {
      const id = requestFileIdentity(file);
      requestFiles.set(id, requestFiles.get(id)?.strict && !file.strict ? { ...file, strict: true } : file);
    }
  }
  return { attachments: [...attachments.values()], requestFiles: [...requestFiles.values()] };
}

/**
 * The question and the answer (up to `answer`) of the turn it belongs to, as one message another agent or team can go on from.
 * The files are those of the question and of the messages steered into the turn.
 * Undefined when the page does not hold the question: its files and its read-only restriction are then unknown.
 * In a team's conversation (`team`) only the answer itself goes along, as the transcript shows nothing else of the coordinator.
 */
export function forwardTurn(items: readonly TranscriptItem[], answer: AssistantItem, t: Translate, team = false): { text: string; question: UserItem; attachments: WorkspaceFile[]; requestFiles: DraftRequestFile[] } | undefined {
  // The transcript may show a copy of the item (a team's answer without its reasoning).
  const end = items.findIndex(item => item.key === answer.key);
  const { promptId } = answer, request = answer.actionTarget?.retryEntryId;
  let start = promptId === undefined ? -1 : items.findLastIndex((item, index) => index < end && item.kind === 'user' && item.promptId === promptId);
  // A run the engine started itself (background work that ended) and a turn split by paging know their request by its entry only.
  if (start < 0 && request) {
    start = items.findLastIndex((item, index) => index < end && item.kind === 'user' && item.actionTarget?.entryId === request);
    const steered = items[start];
    if (steered?.kind === 'user' && steered.steered) start = items.findLastIndex((item, index) => index < start && beginsTurn(item));
  }
  const question = items[start];
  if (question?.kind !== 'user') return undefined;
  const asked = [question], answers: string[] = [];
  // Saved answers name the last user message before them, which can be a steered one.
  const requests = new Set([request, question.actionTarget?.entryId]);
  for (const item of items.slice(start + 1, end + 1)) {
    if (item.kind === 'user' && item.steered && !item.withdrawn) { asked.push(item); requests.add(item.actionTarget?.entryId); }
    else if (item.kind === 'assistant' && item.text.trim() && (team ? item.key === answer.key
      : item.key === answer.key || promptId !== undefined && item.promptId === promptId || item.actionTarget?.retryEntryId !== undefined && requests.has(item.actionTarget.retryEntryId))) answers.push(item.text.trim());
  }
  if (!answers.length) return undefined;
  const asking = asked.map(item => item.text.trim()).filter(Boolean).join('\n\n');
  return {
    text: [t('forward.intro'), ...(asking ? [`## ${t('forward.request')}\n\n${asking}`] : []), `## ${t('forward.answer')}\n\n${answers.join('\n\n')}`].join('\n\n'),
    question,
    ...turnFiles(asked),
  };
}
