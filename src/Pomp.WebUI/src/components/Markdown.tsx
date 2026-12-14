import type { Token } from 'marked';
import { memo, useCallback, useContext, useMemo, type ContextType, type MouseEvent, type ReactPortal } from 'react';
import { createPortal } from 'react-dom';
import { ChatName, ChatNames } from './ChatNames';
import { copyText } from '../format';
import { reportStatus } from '../statusBar';
import { markMenuHandled, selectedTextIn, useContextMenu, type ContextMenuItem } from './ContextMenu';
import { useT } from '../i18n';
import { lexBlocks, renderBlock } from '../markdown';

/**
 * One top-level markdown block. Re-renders only when its own source text changes, so finished blocks stay untouched while a
 * message streams. The link definitions are part of the comparison: a `[text][ref]` in an earlier block is resolved by a
 * definition that may arrive later, which changes the output without changing the block's source text.
 */
const Block = memo(
  function Block({ token, copyLabel, names }: { token: Token; copyLabel: string; definitions: string; names?: ContextType<typeof ChatNames> }) {
    const root = renderBlock(token, copyLabel);
    const portals: ReactPortal[] = [];
    if (names) {
      const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
      const texts: Text[] = [];
      for (let node = walker.nextNode(); node; node = walker.nextNode())
        if (!node.parentElement?.closest('a, pre, code, kbd, .codeblock')) texts.push(node as Text);
      for (const node of texts) {
        const text = node.data;
        let rest = node, offset = 0;
        for (const match of names(text)) {
          const hit = rest.splitText(match.start - offset);
          rest = hit.splitText(match.name.length);
          const slot = document.createElement('span');
          hit.replaceWith(slot);
          portals.push(createPortal(<ChatName {...match} />, slot, String(portals.length)));
          offset = match.start + match.name.length;
        }
      }
    }
    // The ref owns the sanitized DOM; React owns only the inline names. Return the nodes on ref
    // cleanup so StrictMode can reattach the same fragment without losing the text or the portals.
    return <><div className="md-block" ref={el => {
      if (!el) return;
      el.replaceChildren(root);
      return () => { while (el.firstChild) root.appendChild(el.firstChild); };
    }} />{portals}</>;
  },
  (prev, next) =>
    prev.names === next.names && prev.copyLabel === next.copyLabel && prev.definitions === next.definitions && prev.token.raw === next.token.raw,
);

/** Sanitized markdown; safe to call with partial (still streaming) text. */
export const Markdown = memo(function Markdown({ text }: { text: string }) {
  const t = useT();
  const names = useContext(ChatNames);
  const { blocks, definitions } = useMemo(() => lexBlocks(text), [text]);
  const copyLabel = t('code.copy');
  const copiedLabel = t('code.copied');
  const { menuProps, renderMenu } = useContextMenu();
  const codeMenu = (block: Element): ContextMenuItem[] => {
    const items: ContextMenuItem[] = [];
    const selected = selectedTextIn(block instanceof HTMLElement ? block : null);
    if (selected !== undefined) {
      items.push({ id: 'copy-selection', label: t('menu.copySelection'), testId: 'context-menu-copy-selection', onSelect: () => { void copyText(selected).then(ok => { if (!ok) reportStatus(t('msg.copyFailed')); }); } });
    }
    const code = block.querySelector('pre')?.textContent;
    if (code) items.push({ id: 'copy-code', label: t('menu.copyCode'), testId: 'context-menu-copy-code', onSelect: () => { void copyText(code).then(ok => { if (!ok) reportStatus(t('msg.copyFailed')); }); } });
    return items;
  };

  // Delegated clicks: code block "copy" buttons and links (which must never navigate the chat page itself).
  const onClick = useCallback(
    (event: MouseEvent<HTMLDivElement>) => {
      const target = event.target as Element;
      const button = target.closest('button[data-copy]');
      if (button) {
        const code = button.closest('.codeblock')?.querySelector('pre');
        if (!code) return;
        void copyText(code.textContent ?? '').then((ok) => {
          if (!ok) return;
          button.textContent = copiedLabel;
          window.setTimeout(() => {
            button.textContent = copyLabel;
          }, 1200);
        });
        return;
      }
      const anchor = target.closest('a');
      if (anchor && !anchor.hasAttribute('target')) event.preventDefault();
    },
    [copyLabel, copiedLabel],
  );

  return (
    <div
      className="md"
      onClick={onClick}
      onContextMenu={(event) => {
        const block = (event.target as Element | null)?.closest('.codeblock');
        if (!block) return;
        menuProps(() => codeMenu(block)).onContextMenu?.(event);
        if (event.defaultPrevented) markMenuHandled(event.nativeEvent);
      }}
      onKeyDown={(event) => {
        if (event.key !== 'ContextMenu' && !(event.shiftKey && event.key === 'F10')) return;
        const block = (event.target as Element | null)?.closest('.codeblock');
        if (!block) return;
        menuProps(() => codeMenu(block)).onKeyDown?.(event);
      }}
    >
      {blocks.map((token, index) => (
        <Block key={index} token={token} copyLabel={copyLabel} definitions={definitions} names={token.type === 'code' ? undefined : names} />
      ))}
      {renderMenu()}
    </div>
  );
});
