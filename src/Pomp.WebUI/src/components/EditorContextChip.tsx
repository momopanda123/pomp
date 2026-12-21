import { useT } from '../i18n';
import type { TurnStartedPayload } from '../protocol';
import { Icon } from './Icon';
import { plainControls, revealControls } from './RevealControls';

export function EditorContextChip({ context }: { context: NonNullable<TurnStartedPayload['editorContext']> & { projectPath?: string } }) {
  const t = useT();
  const { path, startLine, endLine, caretLine, projectPath } = context;
  const location = projectPath ? `${path}\n${projectPath}` : path;
  const line = (value: number | undefined): value is number => Number.isSafeInteger(value) && value! > 0;
  const lines = line(startLine) && line(endLine)
    ? startLine === endLine ? t('msg.editorLine', { line: startLine }) : t('msg.editorSelection', { start: startLine, end: endLine })
    : line(caretLine) ? t('msg.editorCaret', { line: caretLine }) : '';
  return <span className="editor-context-chip" data-testid="editor-context-chip" role="note" title={plainControls(location)} aria-label={plainControls(t('msg.editorContext', { path: location, lines: lines ? ` · ${lines}` : '' }))}>
    <Icon name="context" size={12} />
    <span className="editor-context-name">{revealControls(path.split(/[\\/]/u).pop() || path)}</span>
    {lines && <span className="editor-context-lines">· {lines}</span>}
  </span>;
}
