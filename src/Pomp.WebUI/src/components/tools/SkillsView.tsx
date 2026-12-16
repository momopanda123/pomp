import { useEffect, useRef, useState, type CSSProperties } from 'react';
import { skillDescription } from '../../bundledDescriptions';
import { toolsTranslate, type ToolsTranslate } from '../../i18n/toolsStrings';
import type { SkillInfo } from '../../toolsProtocol';
import type { ToolsController } from '../../toolsState';
import { Icon } from '../Icon';
import { SectionRefresh, ViewSection } from '../ViewSection';
import { Badge, DataTable, IconButton, Pager, SearchBox, Segmented, Switch, Toolbar, usePaged, type BadgeTone } from '../ui';
import { categoryLabel, skillOn, skillRows, writableSkill, type SkillFilter } from './extensionRows';
import { useSkillManager, type SkillManager } from './SkillManage';

/** The kind badge of a skill: where its file lives (POMP's own skills have none). */
export function skillKind(t: ToolsTranslate, skill: SkillInfo): { label: string; tone: BadgeTone } | null {
  return skill.source === 'project' ? { label: t('skills.kind.project'), tone: 'accent' } : skill.source === 'user' ? { label: t('skills.kind.user'), tone: 'neutral' }
    : skill.source === 'omp' ? { label: t('skills.kind.omp'), tone: 'neutral' } : skill.source === 'installed' ? { label: t('ext.installed'), tone: 'neutral' } : null;
}

/**
 * Tools › Skills: switches by name, file actions by source. Search and the on/off filter narrow the list; it pages by 20.
 * The props are ToolsTab's: the controller, the UI language, whether the host is usable, whether a reply runs, and how a skill goes into the chat input.
 */
export function SkillsView({ controller, locale, disabled, busy, onUseSkill }: { controller: ToolsController; locale: string; disabled: boolean; busy: boolean; onUseSkill: (name: string) => void }) {
  const t = toolsTranslate(locale);
  const [filter, setFilter] = useState<SkillFilter>('all'); const [query, setQuery] = useState('');
  // A switch disables itself while its request runs: the control takes the focus back once the request is done.
  const root = useRef<HTMLDivElement>(null); const search = useRef<HTMLInputElement>(null); const refocus = useRef('');
  const settled = !controller.pending('skills');
  useEffect(() => {
    const name = refocus.current; if (!name || !settled) return;
    refocus.current = '';
    if (document.activeElement && document.activeElement !== document.body) return;
    // A different scope can now own the switch, or the on/off filter can hide every copy.
    const control = root.current?.querySelector<HTMLElement>(`[data-testid="skill-toggle-${CSS.escape(name)}"]`);
    (control ?? search.current)?.focus();
  });
  // A new skill has to show: a search or a filter that would hide it is dropped.
  const [created, setCreated] = useState<{ scope: string; name: string }>();
  const manager = useSkillManager({ controller, locale, disabled, busy, onUseSkill, onCreated: (scope, name) => { setQuery(''); setFilter('all'); setCreated({ scope, name }); }, onControl: name => { refocus.current = name; } });
  const all = controller.skills.skills;
  const rows = skillRows(all, filter, query, skill => skillDescription(skill, t), category => categoryLabel(t, category));
  const paged = usePaged(rows, `${filter}\n${query}`);
  // Only the first eligible row on this page owns the controls. Their scope includes filtered and off-page copies.
  const owners = new Map<string, SkillInfo>();
  for (const row of paged.slice) if (row.source !== 'installed' && !row.unreadable && !owners.has(row.name)) owners.set(row.name, row);
  const shared = new Set<string>();
  let onCount = 0;
  for (const row of all) {
    if (skillOn(row)) onCount++;
    const owner = owners.get(row.name);
    if (owner && owner !== row && row.source !== 'installed' && !row.unreadable) shared.add(row.name);
  }
  useEffect(() => {
    if (!created || disabled || manager.editing) return;
    const index = rows.findIndex(row => row.source === created.scope && row.name === created.name);
    if (index < 0) return;
    const page = Math.floor(index / paged.size);
    if (paged.page !== page) { paged.setPage(page); return; }
    const row = root.current?.querySelector<HTMLElement>(`[data-scope="${created.scope}"][data-testid="skill-row-${CSS.escape(created.name)}"]`);
    if (row) { row.focus(); setCreated(undefined); }
  }, [created, disabled, manager.editing, rows, paged.page, paged.size, paged.setPage]);
  const refreshing = controller.pending('skills');
  return <div className="tools-scroll-body tools-list-panel" ref={root} data-testid="skills-view">
    <ViewSection sectionKey="tools-skills" className="ui-page-section" title={t('tools.skills')} status={all.length} bodyClassName="ui-flush"
      actions={<>
        <button type="button" className="btn small subtle" data-testid="skills-import" disabled={manager.locked} onClick={manager.startImport}><Icon name="download" size={12} />{t('tools.import')}</button>
        <button type="button" className="btn small" data-testid="skills-create" data-tools-dialog-fallback="skill" disabled={manager.locked} onClick={manager.startCreate}><Icon name="plus" size={12} />{t('skills.create')}</button>
        <SectionRefresh onClick={() => { void controller.command('skills', { action: 'refresh' }); }} disabled={disabled || refreshing} testId="skills-refresh" />
      </>}>
      <div className="ui-page-content">
        {manager.dialogs}
        <Toolbar>
          <SearchBox inputRef={search} value={query} onChange={setQuery} testId="skills-search" />
          <Segmented<SkillFilter> label={t('skills.filter')} testId="skills-filter" value={filter} onChange={setFilter} options={[
            { id: 'all', label: t('skills.filterAll'), badge: all.length, testId: 'skills-filter-all' },
            { id: 'on', label: t('skills.filterOn'), badge: onCount, testId: 'skills-filter-on' },
            { id: 'off', label: t('skills.filterOff'), badge: all.length - onCount, testId: 'skills-filter-off' }]} />
        </Toolbar>
        <p className="ui-note ui-muted">{t('skills.scopeHint')}</p>
        {manager.createdNote && <p className="ui-note" role="status" data-testid="skills-created">{manager.createdNote}</p>}
        {manager.together.length > 0 && <p className="ui-note" role="status" data-testid="skills-together">{t('ext.together', { names: manager.together.join(', ') })}</p>}
        {manager.readError && <p className="ui-note" role="alert" data-testid="skills-read-error">{manager.readError}</p>}
        {controller.skills.diagnostics.map((note, index) => <p className="ui-note ui-muted" role="status" key={index}>{note}</p>)}
        {controller.errors('skills').map((error, index) => <p className="ui-note" role="alert" key={index}>{error}</p>)}
        <div className="tools-narrow" style={{ '--ui-cols-narrow': 'auto minmax(0, 1fr) auto' } as CSSProperties}>
          <DataTable columns="auto minmax(0, 1fr) auto auto" label={t('tools.skills')} testId="skills-table" empty={!rows.length} emptyRows={3}
            head={['', t('tcol.name'), <span className="narrow-hide">{t('tcol.kind')}</span>, '']}>
            {paged.slice.map(skill => <SkillRow key={`${skill.source}:${skill.name}`} skill={skill} manager={manager} t={t}
              controls={owners.get(skill.name) === skill} shared={shared.has(skill.name)} />)}
          </DataTable>
        </div>
      </div>
      <Pager paged={paged} testId="skills-pager" />
    </ViewSection>
  </div>;
}

/** One skill: switch, name with its description (and any host note), kind, actions. The row takes focus after it was created. */
function SkillRow({ skill, manager, t, controls, shared }: { skill: SkillInfo; manager: SkillManager; t: ToolsTranslate; controls: boolean; shared: boolean }) {
  const { locked } = manager;
  const on = skillOn(skill); const kind = skillKind(t, skill); const writable = writableSkill(skill); const describe = skillDescription(skill, t);
  const note = skill.note || (skill.unreadable ? t('tools.unreadable') : on && !skill.invocable ? t('skills.notInvocable') : '');
  return <div className="ui-tr" role="row" tabIndex={-1} data-testid={`skill-row-${skill.name}`} data-kind="skill" data-scope={skill.source} data-on={on}>
    <span role="cell" className="ui-cell">{controls && <Switch checked={on} showLabel={false} label={t(shared ? 'skills.toggleShared' : 'skills.toggle', { name: skill.name })} disabled={locked} testId={`skill-toggle-${skill.name}`} onChange={() => manager.toggle(skill)} />}</span>
    <span role="cell" className="ui-cell">
      <span className="tools-name-line"><strong>{skill.name}</strong>{kind && <span className="inline-kind"><Badge tone={kind.tone}>{kind.label}</Badge></span>}
        {skill.catalogUpdate && <Badge tone="warn" testId={`skill-update-${skill.name}`}>{t('ext.update')}</Badge>}</span>
      {describe && <span className="ui-sub" title={describe}>{describe}</span>}
      {controls && shared && <span className="ui-sub">{t('skills.toggleShared', { name: skill.name })}</span>}
      {note && <span className="ui-sub ui-warn" title={note}>{note}</span>}
    </span>
    <span role="cell" className="ui-cell narrow-hide">{kind && <Badge tone={kind.tone}>{kind.label}</Badge>}</span>
    <span role="cell" className="ui-cell ui-actions">
      {!skill.unreadable && <IconButton icon="send" label={t('skills.useInChat')} disabled={locked || !skill.invocable || !on} testId={`skill-manage-use-${skill.name}`} onClick={() => manager.use(skill)} />}
      {writable && !skill.unreadable && <IconButton icon="edit" label={t('skills.edit')} disabled={locked} testId={`skills-edit-${skill.source}-${skill.name}`} onClick={() => manager.edit(skill)} />}
      {controls && skill.overridden === true && <IconButton icon="undo" label={t('skills.resetOverride')} disabled={locked} testId={`skill-reset-${skill.name}`} onClick={() => manager.reset(skill)} />}
      <IconButton icon="external" label={t('skills.open')} disabled={locked || !skill.file} testId={`skill-open-${skill.name}`} onClick={() => manager.open(skill)} />
      {writable && <IconButton icon="trash" tone="danger" label={t('tools.delete')} disabled={locked || !skill.hash} testId={`skill-delete-${skill.name}`} onClick={() => manager.remove(skill)} />}
    </span>
  </div>;
}
