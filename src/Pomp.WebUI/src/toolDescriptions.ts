import { localeFromHost, makeTranslate, type MessageKey } from './i18n';
import { toolHelpStrings } from './i18n/toolHelpStrings';
import type { ConversationTool } from './toolsProtocol';


const equivalent: Record<string, string> = {
  todo_write: 'todo', ast_grep_search: 'ast_grep', web_fetch: 'fetch', agent: 'task', subagent: 'task', agent_message: 'send_message',
};

export function toolDescription(tool: ConversationTool, locale: string): string {
  const t = makeTranslate(localeFromHost(locale));
  if (tool.group === 'mcp') {
    const description = tool.description?.trim();
    const normalize = (value: string) => value.toLowerCase().replace(/[^\p{L}\p{N}]+/gu, ' ').trim();
    if (description) {
      const text = normalize(description);
      const name = normalize(tool.name);
      const server = normalize(tool.server ?? '');
      if (text && text !== name && text !== server && text !== 'mcp' && text !== `${name} mcp` && text !== `${server} ${name}` && text !== `${name} ${server}`) return description;
    }
    return t('toolHelp.mcp', { server: tool.server ?? 'MCP' });
  }
  const key = `toolHelp.${Object.hasOwn(equivalent, tool.name) ? equivalent[tool.name] : tool.name}`;
  return t(Object.hasOwn(toolHelpStrings.en, key) ? key as MessageKey : 'toolHelp.none');
}
