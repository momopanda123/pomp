import { useMemo, useState, type CSSProperties } from 'react';
import { useT, type MessageKey } from '../i18n';
import { roleDescription, roleJob, roleTitle } from '../bundledDescriptions';
import { send, type ModelRoleKey, type Role, type RoleAvatar, type SetupModel, type SetupModelRoles, type Team } from '../protocol';
import { useAvatarImage } from '../avatarImages';
import { MAIN_ROLE } from '../agentRoster';
import { useRoster } from '../teamsCache';
import { Icon } from './Icon';
import { plainControls, revealControls } from './RevealControls';
import { ViewSection } from './ViewSection';
import { Actions, Badge, Cell, DataTable, IconButton, Pager, Row, SearchBox, Segmented, Toolbar, byName, matches, usePaged } from './ui';

/** Identity colors of the role/team avatars: mid-tone hues that carry white initials on dark and light themes alike. */
export const AVATAR_COLORS = ['#6d5bd0', '#0e7490', '#15803d', '#b45309', '#be123c', '#7e22ce', '#1d4ed8', '#4d7c0f', '#a21caf', '#0f766e'];
export function avatarColor(key: string): string {
  let hash = 0;
  for (const char of key) hash = (hash * 31 + char.codePointAt(0)!) >>> 0;
  return AVATAR_COLORS[hash % AVATAR_COLORS.length]!;
}
/**
 * A role's picture: the shape and color the user chose (or a circle of the role's own color) with its first letter, or the image the
 * user chose for it. `image` shows a given image instead (the picture editor's preview).
 */
export function Avatar({ name, label, size = 24, missing = false, look, scope, image, decorativeInitial }: {
  name: string; label: string; size?: number; missing?: boolean; look?: RoleAvatar | null; scope?: string; image?: string | null; decorativeInitial?: boolean;
}) {
  const stored = useAvatarImage(scope, name, image === undefined ? look?.imageRev : undefined);
  const shown = image === undefined ? stored : image ?? undefined;
  const initial = [...(label.trim() || name)][0]?.toUpperCase() ?? '?';
  // The size and the identity color are data: the stylesheet turns them into the box, the background and the letter size.
  const style = { '--avatar-size': `${size}px`, ...(missing ? {} : { '--avatar-color': look?.color ?? avatarColor(name) }) } as CSSProperties;
  return <span className={`ui-avatar agents-avatar shape-${look?.shape ?? 'circle'}${missing ? ' missing' : ''}${shown ? ' has-image' : ''}`} style={style} aria-hidden="true">
    {missing ? <Icon name="warning" size={11} /> : shown ? <img src={shown} alt="" draggable={false} /> : decorativeInitial ? <span data-avatar-initial={initial} /> : initial}
  </span>;
}

/**
 * Where a message goes, pictured as the Agents tab pictures it: POMP's or the role's own picture, a team as its first members'
 * pictures overlapped (a team has no picture of its own). Reads the roles, teams and POMP's role from the page's contexts.
 */
export function DestinationAvatar({ kind, id, size = 16, decorativeInitial }: { kind: 'main' | 'agent' | 'team'; id?: string; size?: number; decorativeInitial?: boolean }) {
  const t = useT();
  const roster = useRoster();
  if (kind === 'main' || !id) return <Avatar name={MAIN_ROLE.name} label={MAIN_ROLE.title} size={size} look={roster.source?.main?.avatar} scope={MAIN_ROLE.scope} decorativeInitial={decorativeInitial} />;
  const roleAvatar = (name: string) => {
    const role = roster.role(name);
    return <Avatar key={name} name={name} label={roleTitle(role, t, name)} size={size} look={role?.avatar} scope={role?.scope} decorativeInitial={decorativeInitial} />;
  };
  if (kind === 'agent') return roleAvatar(id);
  const members = roster.team(id)?.members;
  return members?.length ? <span className="agents-avatar-stack destination-avatar-stack">{members.slice(0, 3).map(roleAvatar)}</span> : <Icon name="users" size={size} />;
}

type RoleScopeFilter = 'all' | 'project' | 'user';
const isBuiltin = (role: Role) => role.scope === 'bundled' || role.scope === 'extension';
const isFileRole = (role: Role) => role.scope === 'project' || role.scope === 'user';
/** The page form rewrites only plain role files (a custom tool list is kept as it is); anything else is edited in VS. */
export const formEditable = (role: Role) => role.editable && !role.error && !role.note && isFileRole(role);

const engineRoleNames: Record<string, MessageKey> = { '@default': 'agents.modelChat', '@smol': 'agents.modelFastSmol', '@slow': 'agents.modelThinking', '@plan': 'agents.modelArchitect', '@task': 'agents.modelSubtask', '@commit': 'agents.modelCommit', '@vision': 'agents.modelVision' };

/** Use the first entry for the badge, but check all explicit fallbacks before warning. */
function describeModel(model: string | undefined, catalog: ReadonlyMap<string, SetupModel>, ready: boolean, t: ReturnType<typeof useT>) {
  const raw = model?.trim();
  if (!raw) return { label: t('agents.modelChat'), unavailable: false };
  const entries = raw.split(',').map(entry => entry.trim()).filter(Boolean);
  const first = (entries[0] ?? raw).replace(/:[a-z]+$/iu, '');
  const key = first.toLowerCase();
  const alias = engineRoleNames[key];
  const label = alias ? t(alias) : first.startsWith('@') ? first.slice(1)
    : catalog.get(key)?.name || first.slice(first.indexOf('/') + 1) || first;
  // Patterns, aliases, and bare model names are resolved by the engine, not the provider catalog.
  let unavailable = false;
  if (ready) for (const entry of entries) {
    const id = entry.replace(/:[a-z]+$/iu, '');
    if (!id) continue;
    unavailable = !id.startsWith('@') && id.includes('/') && !/[*?]/u.test(id) && !catalog.has(id.toLowerCase());
    if (!unavailable) break;
  }
  return { label: entries.length > 1 ? `${label} +${entries.length - 1}` : label, unavailable };
}

export function RolesCard({ models, modelRoles, catalogReady, connected, inert, busy, dialogOpen, openPending, taskCounts, onShowTasks, onNew, onMessage, onCopy, onEdit, onEditBuiltin, onEditAvatar, onEditMain, onDelete, onOpen }: {
  taskCounts: ReadonlyMap<string, number>; onShowTasks: (name: string) => void;
  models?: SetupModel[]; modelRoles?: SetupModelRoles; catalogReady: boolean; connected: boolean; inert: boolean; busy: boolean; dialogOpen: boolean; openPending: boolean;
  onNew: () => void; onMessage: (role: Role) => void; onCopy: (role: Role) => void; onEdit: (role: Role) => void; onEditBuiltin: (role: Role) => void;
  onEditAvatar: (role: Role) => void; onEditMain: () => void; onDelete: (role: Role) => void; onOpen: (role: Role) => void;
}) {
  const t = useT();
  const [query, setQuery] = useState(''); const [scope, setScope] = useState<RoleScopeFilter>('all');
  // Project roles first, then the user's, then the engine's own; by name inside.
  const rank = (role: Role) => isBuiltin(role) ? 2 : role.scope === 'user' ? 1 : 0;
  const { source, listedRoles: listed, files: { project, user }, role: findRole } = useRoster();
  const main = source?.main, hidden = source?.rolesHidden ?? 0;
  const catalog = useMemo(() => {
    const index = new Map<string, SetupModel>();
    for (const model of models ?? []) {
      const id = `${model.provider}/${model.id}`.toLowerCase();
      if (!index.has(id)) index.set(id, model);
    }
    return index;
  }, [models]);
  const ordered = useMemo(() => [...(scope === 'all' ? listed : scope === 'user' ? user.values() : project.values())]
    .sort((a, b) => rank(a) - rank(b) || byName(roleTitle(a, t), roleTitle(b, t)) || byName(a.name, b.name)), [scope, listed, user, project, t]);
  // POMP's own role, the chat agent, heads the list; it is not a file, so only the whole list shows it, and it cannot be deleted.
  const mainShown = scope === 'all' && matches(query, MAIN_ROLE.title, MAIN_ROLE.name);
  const visible = useMemo(() => {
    const filtered = query.trim() ? ordered.filter(role =>
      matches(query, roleTitle(role, t), role.name, roleJob(role, t), roleDescription(role, t), role.model)) : ordered;
    return mainShown ? [MAIN_ROLE, ...filtered] : filtered;
  }, [mainShown, ordered, query, t]);
  const paged = usePaged(visible, `${scope}:${query}`);
  const blocked = !connected || inert;
  // The picture editor takes POMP as a role of the user's, like a built-in role.
  const mainAsRole: Role = { name: MAIN_ROLE.name, title: MAIN_ROLE.title, job: '', description: '', instructions: '', tools: 'all', scope: MAIN_ROLE.scope, editable: false, avatar: main?.avatar };
  return <ViewSection sectionKey="agents-roles" headingLevel="h2" title={t('agents.roles')} status={<span data-testid="roles-count">{listed.length + 1}</span>} bodyClassName="ui-flush"
    actions={<button type="button" className="btn small" data-testid="new-role-btn" disabled={blocked || dialogOpen} onClick={onNew}><Icon name="plus" size={12} />{t('agents.newRole')}</button>}>
    <Toolbar>
      <SearchBox value={query} onChange={setQuery} testId="roles-search" />
      <Segmented<RoleScopeFilter> label={t('agents.scopeLabel')} testId="roles-scope" value={scope} onChange={setScope} options={[
        { id: 'all', label: t('skills.filterAll'), badge: listed.length + 1, testId: 'roles-scope-all' },
        { id: 'project', label: t('ui.scope.project'), badge: project.size, testId: 'roles-scope-project' },
        { id: 'user', label: t('ui.scope.user'), badge: user.size, testId: 'roles-scope-user' },
      ]} />
    </Toolbar>
    {main?.restartRequired && <div className="ui-card-foot tools-banner-row" role="status" data-testid="main-role-restart-banner">
      <Icon name="warning" size={13} className="ui-warn" /><span className="ui-grow">{t('agents.restartRequired')}</span>
      <button type="button" className="btn small" data-testid="main-role-restart" disabled={blocked || busy} onClick={() => send('bridge/restart', {})}><Icon name="restart" size={12} />{t('setup.restart')}</button>
    </div>}
    <DataTable columns="auto minmax(0, 1fr) auto" label={t('agents.roles')} testId="roles-table" empty={!visible.length} emptyRows={3}
      head={['', t('ui.col.name'), '']}>
      {paged.slice.map(entry => {
        if (entry === MAIN_ROLE) return <Row key="main" testId="role-card-main" className="agents-role-row">
          <Cell><button type="button" className="agents-avatar-button" data-testid="role-avatar-main" aria-label={t('avatar.editFor', { name: MAIN_ROLE.title })}
            title={t('avatar.editFor', { name: MAIN_ROLE.title })} disabled={blocked || dialogOpen} onClick={() => onEditAvatar(mainAsRole)}>
            <Avatar name={MAIN_ROLE.name} label={MAIN_ROLE.title} look={main?.avatar} scope={MAIN_ROLE.scope} />
          </button></Cell>
          <Cell className="agents-name-cell">
            <span className="agents-name-line"><strong>{MAIN_ROLE.title}</strong></span>
            <span className="agents-badges">
              <Badge tone="neutral" icon="cpu" testId="role-model-main">{t('agents.modelChat')}</Badge>
              {main?.scope && <Badge tone={main.scope === 'project' ? 'accent' : 'neutral'} testId="role-scope-main">{main.scope === 'user' ? t('ui.scope.user') : t('ui.scope.project')}</Badge>}
              <Badge>{t('agents.tools.all')}</Badge>
            </span>
          </Cell>
          <Actions>
            <IconButton icon="edit" label={t('agents.edit')} testId="role-edit-main" disabled={blocked || dialogOpen} onClick={onEditMain} />
          </Actions>
        </Row>;
        const role = entry as Role;
        const title = roleTitle(role, t); const job = roleJob(role, t); const description = roleDescription(role, t);
        const usable = findRole(role.name) === role;
        const model = describeModel(role.model, catalog, catalogReady, t);
        const roleAlias = role.model?.trim().startsWith('@') ? role.model.trim().slice(1).toLowerCase() as ModelRoleKey : undefined;
        const resolvedRoleModel = roleAlias && modelRoles?.[roleAlias] ? (modelRoles[roleAlias]?.effective ?? (modelRoles[roleAlias]?.choice === 'model' ? modelRoles[roleAlias]?.model : undefined)) : undefined;
        const resolvedRoleLabel = resolvedRoleModel ? (('name' in resolvedRoleModel && resolvedRoleModel.name) || catalog.get(`${resolvedRoleModel.provider}/${resolvedRoleModel.id}`.toLowerCase())?.name || resolvedRoleModel.id) : undefined;
        const tasks = usable ? taskCounts.get(role.name) : undefined;
        const taskLabel = tasks ? plainControls(t('running.roleCount', { role: title, count: tasks })) : undefined;
        const shadowed = !role.error && !usable;
        const editable = formEditable(role);
        const sub = role.error ? role.error : job || description;
        const scopeTone = role.scope === 'project' ? 'accent' : 'neutral';
        return <Row key={`${role.scope}:${role.name}`} testId={`role-card-${role.name}`} className={`agents-role-row${role.error ? ' has-error' : ''}${shadowed ? ' is-shadowed' : ''}`}>
          <Cell><button type="button" className="agents-avatar-button" data-testid={`role-avatar-${role.scope}-${role.name}`} aria-label={t('avatar.editFor', { name: title })}
            title={plainControls(t('avatar.editFor', { name: title }))} disabled={blocked || dialogOpen} onClick={() => onEditAvatar(role)}>
            <Avatar name={role.name} label={title} look={role.avatar} scope={role.scope} />
          </button></Cell>
          <Cell className="agents-name-cell">
            <span className="agents-name-line">
              <strong>{revealControls(title)}</strong>
              {tasks && <button type="button" className="ui-badge ui-badge-info agents-task-count" data-testid={`role-tasks-${role.name}`}
                aria-label={taskLabel} title={taskLabel} onClick={() => onShowTasks(role.name)}>{tasks}</button>}
              <span className="ui-mono ui-muted agents-id">{revealControls(role.name)}</span>
            </span>
            {sub && <span className={`ui-sub${role.error ? ' ui-err' : ''}`} title={plainControls(role.error ? role.error : job && description && job !== description ? description : sub)}>{revealControls(sub)}</span>}
            <span className="agents-badges">
              {!role.error && <Badge tone={role.model ? 'info' : 'neutral'} icon="cpu" title={[role.model, resolvedRoleLabel, role.thinkingLevel].filter(Boolean).join(' · ') || undefined} testId={`role-model-${role.name}`}>{revealControls(model.label)}</Badge>}
              {isFileRole(role) && <Badge tone={scopeTone}>{role.scope === 'user' ? t('ui.scope.user') : t('ui.scope.project')}</Badge>}
              {!role.error && <Badge>{t(`agents.tools.${role.tools}`)}</Badge>}
              {role.error && <Badge tone="error" icon="error">{t('agents.fileError')}</Badge>}
              {!role.error && role.note && <Badge title={plainControls(role.note)} testId={`role-note-${role.name}`}>{t('agents.editInVs')}</Badge>}
              {shadowed && <Badge title={t('agents.shadowed')} testId={`role-shadowed-${role.scope}-${role.name}`}>{t('agents.hidden')}</Badge>}
              {model.unavailable && <Badge tone="warn" icon="warning" title={t('agents.modelUnavailableWarning')} testId={`role-model-warning-${role.name}`}>{t('status.noModel')}</Badge>}
            </span>
          </Cell>
          <Actions>
            {usable && <IconButton icon="message" label={t('agents.message')} testId={`role-message-${role.name}`} disabled={blocked} onClick={() => onMessage(role)} />}
            {isBuiltin(role) && !role.error && <IconButton icon="copy" label={t('agents.copyRole')} testId={`role-copy-${role.name}`} disabled={blocked || dialogOpen} onClick={() => onCopy(role)} />}
            {editable && <IconButton icon="edit" label={t('agents.edit')} testId={`role-edit-${role.name}`} disabled={blocked || dialogOpen} onClick={() => onEdit(role)} />}
            {role.scope === 'bundled' && usable && <IconButton icon="edit" label={t('agents.edit')} testId={`role-edit-${role.name}`} disabled={blocked || dialogOpen || openPending} onClick={() => onEditBuiltin(role)} />}
            {isFileRole(role) && !editable && <IconButton icon="external" label={t('agents.openInVs')} testId={`role-open-${role.scope}-${role.name}`} disabled={blocked || openPending} onClick={() => onOpen(role)} />}
            {isFileRole(role) && <IconButton icon="trash" tone="danger" label={t('agents.delete')} testId={`role-delete-${role.name}`} disabled={blocked || !role.hash} onClick={() => onDelete(role)} />}
          </Actions>
        </Row>;
      })}
    </DataTable>
    <Pager paged={paged} testId="roles-pager" />
    {hidden > 0 && <p className="ui-note ui-muted" role="status" data-testid="roles-hidden">{t('agents.rolesHidden', { count: hidden })}</p>}
  </ViewSection>;
}

export function TeamsCard({ connected, inert, editorOpen, exportOpen, importOpen, onNew, onImport, onMessage, onEdit, onExport, onDelete }: {
  connected: boolean; inert: boolean; editorOpen: boolean; exportOpen: boolean; importOpen: boolean;
  onNew: () => void; onImport: () => void; onMessage: (team: Team) => void; onEdit: (team: Team) => void; onExport: (team: Team) => void; onDelete: (team: Team) => void;
}) {
  const t = useT();
  const [query, setQuery] = useState('');
  const { source: agents, teamRows: all, role } = useRoster();
  const roleOf = (name: string) => role(name) ?? agents?.roles.find(item => item.name === name);
  const titleOf = (name: string) => roleTitle(roleOf(name), t, name);
  const ordered = useMemo(() => [...all].sort(({ team: a }, { team: b }) =>
    byName(a.title || a.id, b.title || b.id) || byName(a.id, b.id) || a.scope.localeCompare(b.scope)), [all]);
  const visible = useMemo(() => {
    if (!query.trim()) return ordered;
    return ordered.filter(({ team }) => matches(query, team.title, team.id, team.goal)
      || team.members.some(name => matches(query, titleOf(name))));
  }, [ordered, query, agents, role, t]);
  const paged = usePaged(visible, query);
  const blocked = !connected || inert;
  return <ViewSection sectionKey="agents-teams" headingLevel="h2" title={t('agents.teams')} status={<span data-testid="teams-count">{all.length}</span>} bodyClassName="ui-flush"
    actions={<>
      <button type="button" className="btn small subtle" data-testid="import-team-btn" disabled={blocked || importOpen} onClick={onImport}><Icon name="download" size={12} />{t('agents.importTeam')}</button>
      <button type="button" className="btn small" data-testid="new-team-btn" disabled={blocked || editorOpen} onClick={onNew}><Icon name="plus" size={12} />{t('agents.newTeam')}</button>
    </>}>
    <Toolbar><SearchBox value={query} onChange={setQuery} testId="teams-search" /></Toolbar>
    <DataTable columns="minmax(0, 1fr) auto auto" label={t('agents.teams')} testId="teams-table" empty={!visible.length} emptyRows={3}
      head={[t('ui.col.name'), t('agents.membersLabel'), '']}>
      {paged.slice.map(({ team, shadowed, runnable }) => {
        const flow = team.members.map(titleOf).join(team.mode === 'pipeline' ? ' → ' : ' · ');
        return <Row key={`${team.scope}:${team.id}`} testId={`team-card-${team.id}`} className={`agents-team-row${team.error ? ' has-error' : ''}${shadowed ? ' is-shadowed' : ''}`}>
          <Cell className="agents-name-cell">
            <span className="agents-name-line"><strong>{revealControls(team.title)}</strong><span className="ui-mono ui-muted agents-id">{revealControls(team.id)}</span></span>
            {team.error ? <span className="ui-sub ui-err" role="alert">{revealControls(team.error)}</span>
              : (team.goal || flow) && <span className="ui-sub" title={plainControls(team.goal ? `${team.goal}\n${flow}` : flow)}>{revealControls(team.goal || flow)}</span>}
            <span className="agents-badges">
              <Badge tone="info" testId={`team-mode-${team.id}`}>{t(`agents.mode.${team.mode}`)}</Badge>
              <Badge tone={team.scope === 'project' ? 'accent' : 'neutral'}>{team.scope === 'user' ? t('ui.scope.user') : t('ui.scope.project')}</Badge>
              {team.isolation && <Badge testId={`team-isolated-${team.id}`}>{t('agents.isolatedBadge')}</Badge>}
              {shadowed && <Badge title={t('agents.shadowedProject')} testId={`team-shadowed-${team.scope}-${team.id}`}>{t('agents.hidden')}</Badge>}
              {team.missing?.length > 0 && <Badge tone="warn" icon="warning" title={t('agents.missingMembersWarning', { count: team.missing.length })} testId={`team-missing-${team.id}`}>{t('agents.missingCount', { count: team.missing.length })}</Badge>}
              {team.error && <Badge tone="error" icon="error">{t('agents.fileError')}</Badge>}
            </span>
          </Cell>
          <Cell><span className="agents-avatar-stack" title={plainControls(flow)}>
            {team.members.map(name => { const member = roleOf(name); return <Avatar key={name} name={name} label={roleTitle(member, t, name)} size={20} missing={team.missing?.includes(name)} look={member?.avatar} scope={member?.scope} />; })}
          </span></Cell>
          <Actions>
            <IconButton icon="message" label={t('agents.message')} testId={`team-message-${team.id}`} disabled={blocked || !runnable} onClick={() => { if (runnable) onMessage(team); }} />
            <IconButton icon="edit" label={t('agents.edit')} testId={`team-edit-${team.id}`} disabled={blocked || editorOpen} onClick={() => onEdit(team)} />
            <IconButton icon="upload" label={t('agents.exportTeam')} testId={`team-export-${team.id}`} disabled={blocked || exportOpen} onClick={() => onExport(team)} />
            <IconButton icon="trash" tone="danger" label={t('agents.delete')} testId={`team-delete-${team.id}`} disabled={blocked} onClick={() => onDelete(team)} />
          </Actions>
        </Row>;
      })}
    </DataTable>
    <Pager paged={paged} testId="teams-pager" />
    {(agents?.teamsHidden ?? 0) > 0 && <p className="ui-note ui-muted" role="status" data-testid="teams-hidden">{t('agents.teamsHidden', { count: agents!.teamsHidden! })}</p>}
  </ViewSection>;
}
