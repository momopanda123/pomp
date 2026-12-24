import { useEffect, useId, useMemo, useRef, useState } from 'react';
import type { ConversationPartner } from '../../conversationProtocol';
import { useT } from '../../i18n';
import type { ToolsTranslate } from '../../i18n/toolsStrings';
import { toolDescription } from '../../toolDescriptions';
import { TOOL_GROUPS, type ConversationTool } from '../../toolsProtocol';
import type { ToolsController } from '../../toolsState';
import { Icon } from '../Icon';
import { ViewSection } from '../ViewSection';
import { Cell, DataTable, IconButton, Row, SearchBox, Switch, Toolbar } from '../ui';
import { ToolPresets, type PresetDialog } from './ToolPresets';
import './conversation.css';

// Put the goal controls first and show the experiment loop in execution order.
const toolOrder: Partial<Record<ConversationTool['group'], readonly string[]>> = {
  planning: ['goal', 'request_goal_run', 'todo', 'todo_write', 'enter_plan_only'],
  autoresearch: ['init_experiment', 'run_experiment', 'log_experiment', 'update_notes'],
};

// Keep punctuation in tool IDs and server names, but accept both spellings of C++.
const searchText = (text: string) => text.toLowerCase().replaceAll('c++', 'cpp');

interface Group {
  id: string; label: string; category: string;
  entries: { tool: ConversationTool; description: string; text: string }[];
}

function groupedTools(tools: ConversationTool[], locale: string, t: ToolsTranslate): Group[] {
  const groups = new Map<string, ConversationTool[]>();
  for (const tool of tools) {
    const key = tool.group === 'mcp' ? `mcp:${tool.server ?? ''}` : tool.group;
    const entries = groups.get(key);
    if (entries) entries.push(tool); else groups.set(key, [tool]);
  }
  for (const entries of groups.values()) {
    const order = toolOrder[entries[0].group];
    entries.sort((a, b) => (order && order.indexOf(a.name) - order.indexOf(b.name)) || a.name.localeCompare(b.name));
  }
  return [...groups].sort(([a, left], [b, right]) => TOOL_GROUPS.indexOf(left[0].group) - TOOL_GROUPS.indexOf(right[0].group) || a.localeCompare(b))
    .map(([id, tools]) => {
      const { group, server } = tools[0];
      const label = group === 'mcp' ? t('tools.group.mcp', { server: server ?? '' }) : t(`tools.group.${group}`);
      const category = searchText(`${id} ${label}${group === 'host' ? ' Visual Studio' : ''}`);
      const entries = tools.map(tool => {
        const description = toolDescription(tool, locale);
        return { tool, description, text: searchText(`${tool.name} ${description}`) };
      });
      return { id, label, category, entries };
    });
}

function ToolGroup({ group, matches, selected, disabled, onChange }: {
  group: Group; matches?: Group['entries']; selected: Set<string>; disabled: boolean;
  onChange: (names: string[], checked: boolean) => void;
}) {
  const { id, label, entries } = group;
  const bodyId = useId();
  const hasChanges = entries.some(({ tool }) => selected.has(tool.name) !== tool.active);
  const [expanded, setExpanded] = useState(id === 'planning' || hasChanges);
  // Filtering temporarily opens matches, without discarding disclosure choices or the controller's full draft.
  const [collapsedMatch, setCollapsedMatch] = useState(false);
  useEffect(() => { setCollapsedMatch(false); }, [matches]);
  // Opening a singleton would remove the very switch the user just activated.
  useEffect(() => { if (hasChanges && entries.length > 1) setExpanded(true); }, [hasChanges, entries.length]);
  const rows = matches ?? entries;
  const open = matches ? !collapsedMatch : expanded;
  if (!rows.length) return null;
  const count = rows.reduce((sum, { tool }) => sum + Number(selected.has(tool.name)), 0);
  const all = count === rows.length;
  return <div role="rowgroup" className="conv-tool-group">
    <Row className={`conv-group-row${count > 0 && !all ? ' conv-partial' : ''}`} testId={`tool-group-row-${id}`}>
      <Cell>
        <button type="button" className="conv-group-toggle" data-testid={`tool-expand-${id}`} aria-expanded={open} aria-controls={bodyId}
          title={label} onClick={() => matches ? setCollapsedMatch(open) : setExpanded(!open)}>
          <Icon name={open ? 'chevronDown' : 'chevron'} size={12} /><strong>{label}</strong>
        </button>
      </Cell>
      <Cell className="conv-count"><span data-testid={`tool-count-${id}`}>{count}/{rows.length}</span></Cell>
      <Cell className="conv-switch">{(!open || rows.length > 1) && <Switch label={label} showLabel={false} checked={all} disabled={disabled || (!!matches && !open)} testId={`tool-group-${id}`}
        onChange={() => onChange(rows.map(({ tool }) => tool.name), !all)} />}</Cell>
    </Row>
    <div id={bodyId} role="rowgroup" data-testid={`tool-list-${id}`} hidden={!open}>
      {rows.map(({ tool, description }) => {
        const on = selected.has(tool.name);
        return <Row key={tool.name} className={`conv-tool-row${on !== tool.active ? ' conv-changed' : ''}`}>
          <Cell wrap title={tool.name}><span className="ui-mono conv-tool-name">{tool.name}</span><span className="ui-sub">{description}</span></Cell>
          <Cell className="conv-switch"><Switch label={tool.name} showLabel={false} checked={on} disabled={disabled} testId={`tool-${tool.name}`} onChange={next => onChange([tool.name], next)} /></Cell>
        </Row>;
      })}
    </div>
  </div>;
}
export function ConversationTools({ controller, locale, disabled, busy, partner, acp }: {
  controller: ToolsController; locale: string; disabled: boolean; busy: boolean; partner?: ConversationPartner; acp: boolean;
}) {
  const { tools } = controller; const t = useT();
  const selected = controller.selectedTools;
  const changes = tools.tools.filter(tool => selected.has(tool.name) !== tool.active).length;
  const locked = disabled || busy || tools.pending || !tools.available || controller.pending('tools');
  const [preset, setPreset] = useState<string>();
  const [presetDialog, setPresetDialog] = useState<PresetDialog>();
  // What a preset dialog is about to save stays as it was when the dialog opened.
  const frozen = locked || !!presetDialog;
  const ordered = useMemo(() => groupedTools(tools.tools, locale, t), [tools.tools, locale, t]);
  const [query, setQuery] = useState('');
  const search = useRef<HTMLInputElement>(null);
  const list = useRef<HTMLDivElement>(null);
  const matches = useMemo(() => {
    const normalized = searchText(query.trim());
    if (!normalized) return undefined;
    const terms = normalized.split(/\s+/);
    return ordered.map(({ category, entries }) => entries.filter(({ text }) => terms.every(term => category.includes(term) || text.includes(term))));
  }, [ordered, query]);
  // Reset is a host command for the entire set, not a per-match switch.
  const resettable = !matches && (changes > 0 || tools.tools.some(tool => tool.active !== tool.defaultActive));
  function filter(value: string) {
    setQuery(value);
    list.current?.scrollTo(0, 0);
  }
  const active = tools.tools.filter(tool => tool.active).length;
  function toggle(names: string[], checked: boolean) {
    if (frozen) return;
    controller.toggleTools(names, checked);
  }
  async function reset() {
    if (frozen || !resettable) return;
    const reply = await controller.command('tools', { action: 'reset' });
    // The tools are the agent's own again: a preset chosen before must not take them over with the next save.
    if (reply.ok) setPreset(undefined);
  }
  return <div className="tools-scroll-body tools-list-panel" ref={list}>
    <ViewSection sectionKey="tools-selection" className="tools-section conv-tools" title={t('tools.title')} bodyClassName="ui-flush"
      status={<span data-testid="tools-active-count">{active}/{tools.tools.length}</span>}>
      <Toolbar>
        <SearchBox label={t('tools.search')} inputRef={search} value={query} onChange={filter} testId="tools-search"
          onKeyDown={event => {
            if (event.key === 'Escape' && !event.nativeEvent.isComposing && query) { event.preventDefault(); event.stopPropagation(); filter(''); }
          }} />
        {query && <IconButton icon="x" label={t('tools.clearSearch')} testId="tools-search-clear" onClick={() => { filter(''); search.current?.focus(); }} />}
      </Toolbar>
      <div className="ui-page-content">
        {!acp && <ToolPresets controller={controller} partner={partner} locked={locked} choice={preset} onChoice={setPreset} dialog={presetDialog} onDialog={setPresetDialog} />}
        {busy && <p className="ui-note ui-muted" role="status">{t('tools.busy')}</p>}
        {!tools.available && <p className="ui-note ui-muted" role="status">{t('tools.unavailable')}</p>}
        {tools.message && <p className="ui-note ui-muted" role="status">{tools.message}</p>}
        <DataTable columns="minmax(0, 1fr) 48px 40px" label={t('tools.title')} testId="tools-table" empty={!tools.tools.length && !matches} emptyRows={3}
          head={[t('perm.tool'), t('ui.on'), '']}>
          {ordered.map((group, index) => <ToolGroup key={group.id} group={group} matches={matches?.[index]}
            selected={selected} disabled={frozen} onChange={toggle} />)}
        </DataTable>
        {matches && !matches.some(rows => rows.length) && <p className="ui-note ui-muted" role="status" data-testid="tools-search-empty">{t('tools.noMatch')}</p>}
        {(['refresh', 'set', 'reset'] as const).map(action => { const { error } = controller.feedback('tools', action); return error && <p className="ui-note" role="alert" key={action}>{error}</p>; })}
      </div>
      <div className="ui-card-foot conv-foot" data-testid="tools-action-bar">
        <span className="ui-grow ui-muted" data-testid="tools-change-count" role="status" aria-live="polite">{t('tools.changes', { count: changes })}</span>
        <button type="button" className="btn small subtle" data-testid="tools-reset" disabled={frozen || !resettable} onClick={() => { void reset(); }}>{t('tools.defaults')}</button>
        <button type="button" className="btn small primary" data-testid="tools-apply" disabled={frozen || changes === 0} onClick={() => { if (!frozen && changes) void controller.command('tools', { action: 'set', active: [...selected].sort() }); }}>{t('tools.apply')}</button>
      </div>
    </ViewSection>
  </div>;
}
