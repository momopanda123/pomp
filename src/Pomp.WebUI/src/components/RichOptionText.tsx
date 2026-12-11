import { Fragment, type ReactNode } from 'react';

// Text the model wrote for a choice (an edit plan, a select option): a title line, optional detail lines ("- " bullets), `code` and
// **bold**. Only phrasing elements, so it can sit inside the option's button. Anything else stays literal text.

const INLINE = /(`[^`\n]+`|\*\*[^*\n]+\*\*)/;
const BULLET = /^\s*(?:[-*•]|\d+[.)])\s+/;

function inline(text: string): ReactNode {
  const parts = text.split(INLINE);
  if (parts.length === 1) return text;
  return parts.map((part, index) => {
    if (index % 2 === 0) return part ? <Fragment key={index}>{part}</Fragment> : null;
    return part.startsWith('`')
      ? <code key={index} className="rich-code">{part.slice(1, -1)}</code>
      : <strong key={index}>{part.slice(2, -2)}</strong>;
  });
}

export function RichOptionText({ text }: { text: string }) {
  const lines = text.split('\n').map((line) => line.trimEnd()).filter((line, index) => index === 0 || line.trim().length > 0);
  if (lines.length === 1) return <span className="rich-option">{inline(lines[0]!)}</span>;
  return (
    <span className="rich-option multi">
      <span className="rich-title">{inline(lines[0]!)}</span>
      {lines.slice(1).map((line, index) => {
        const bullet = BULLET.exec(line);
        return (
          <span key={index} className={bullet ? 'rich-detail bullet' : 'rich-detail'}>
            {inline(bullet ? line.slice(bullet[0].length) : line.trim())}
          </span>
        );
      })}
    </span>
  );
}
