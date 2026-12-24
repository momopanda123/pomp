import { isBuiltinRoleName, roleDescription, roleJob, roleTitle } from '../bundledDescriptions';
import { useEffect, useMemo, useRef, useState, type DragEvent } from 'react';
import { newId } from '../format';
import { useT, type MessageKey } from '../i18n';
import {
  send,
  type AgentsReplyPayload,
  type KnowledgeItem,
  type ModelInfo,
  type Role,
  type SendTarget,
  type RoleScope,
  type RoleTools,
  type Team,
  type TeamImportPreview,
  type TeamMode,
  type TeamScope,
} from '../protocol';
import { fixedLevels, isAcpRole, isAcpSession, reservedModel, type SetupReply, type SetupState } from '../setup';
import { REPLY_TIMEOUT_MS, type SetupCommands } from '../setupCommands';
import { sameName } from '../agentRoster';
import { useRoster } from '../teamsCache';
import { AgentDialog } from './AgentDialog';
import { AdvisorsPanel } from './AdvisorsPanel';
import { Avatar, RolesCard, TeamsCard } from './AgentsTables';
import { useHistorySources } from './HistoryPanel';
import { AvatarEditor } from './AvatarEditor';
import { SharedInstructionsEditor } from './MainRoleEditor';
import { Actions, Badge, Cell, DataTable, IconButton, PAGE_SIZE, Pager, Row, SearchBox, Switch, byName, matches, usePaged, type BadgeTone } from './ui';
import { advisorCount } from '../advisors';

export const agentsViews = ['roles', 'teams', 'advisors'] as const;
const emptyTaskCounts = new Map<string, number>();
const acpViews: readonly typeof agentsViews[number][] = ['roles', 'teams'];
export type AgentsView = typeof agentsViews[number] | 'history' | 'runs' | 'hooks';
export function normalizeAgentsView(view: AgentsView): typeof agentsViews[number] { return view === 'teams' || view === 'advisors' ? view : 'roles'; }
import { RoleModelPicker } from './RoleModelPicker';
import { Icon } from './Icon';
import { plainControls, revealControls } from './RevealControls';
import { ScopeChoice } from './tools/InPageDialog';
import { ViewChips } from './tools/ViewChips';
import { useTabBadgeState } from '../tabBadges';
import { useViewChoice } from '../useViewChoice';
import { usableKnowledge } from '../knowledge';
import { useKnowledge } from '../knowledgeState';
import { KnowledgeChecklist } from './KnowledgeChecklist';

const RESERVED_NAMES = new Set(['main', 'sub']);
const SLUG_REGEX = /^[a-z0-9-]{2,40}$/;

function validateSlug(slug: string, existingNames: string[] = [], builtinName = false): string | null {
  if (!slug) return 'slugRequired';
  if (!SLUG_REGEX.test(slug)) return 'slugInvalid';
  if (RESERVED_NAMES.has(slug) || (!builtinName && isBuiltinRoleName(slug))) return 'slugReserved';
  if (existingNames.includes(slug)) return 'slugDuplicate';
  return null;
}

type TemplateKey = 'architect' | 'implementer' | 'reviewer' | 'tester' | 'doc-writer' | 'explorer';
/** A starting point for a new role; its texts are the `agents.template.<key>.*` entries of the localization table. */
interface TemplateDef { key: TemplateKey; name: string; tools: RoleTools }
const TEMPLATES: TemplateDef[] = [
  { key: 'architect', name: 'architect', tools: 'readOnly' },
  { key: 'implementer', name: 'implementer', tools: 'all' },
  { key: 'reviewer', name: 'reviewer-custom', tools: 'readOnly' },
  { key: 'tester', name: 'tester', tools: 'all' },
  { key: 'doc-writer', name: 'doc-writer', tools: 'all' },
  { key: 'explorer', name: 'explorer', tools: 'readOnly' },
];

/**
 * The longest text the host saves per field (AgentRoster.cs). A file edited outside the page can hold more: the editors then name the
 * field and refuse to save instead of cutting the text off.
 */
const ROLE_LIMITS = { title: 40, job: 80, description: 1000, instructions: 24000 } as const;
const TEAM_LIMITS = { title: 40, goal: 400, instructions: 8000 } as const;
type RoleTextField = keyof typeof ROLE_LIMITS;
type TeamTextField = keyof typeof TEAM_LIMITS;
const ROLE_FIELD_IDS: Record<RoleTextField, string> = { title: 'role-title-input', job: 'role-job-input', description: 'role-desc-input', instructions: 'role-instr-input' };
const TEAM_FIELD_IDS: Record<TeamTextField, string> = { title: 'team-title-input', goal: 'team-goal-input', instructions: 'team-instr-input' };
/** Save was pressed while a field is too long: the keyboard goes to it and its message comes into view. */
function showField(inputId: string): void {
  const input = document.getElementById(inputId);
  input?.focus({ preventScroll: true });
  input?.parentElement?.scrollIntoView?.({ block: 'nearest' });
}
/** Under a field: its text is longer than can be saved. Shown as soon as that is so, also for a text that was already too long when the editor opened. */
function TooLong({ label, length, max, testId }: { label: string; length: number; max: number; testId: string }) {
  const t = useT();
  if (length <= max) return null;
  return <span className="field-error" role="alert" data-testid={testId}>{t('agents.fieldTooLong', { field: label, max: max.toLocaleString(), count: length.toLocaleString() })}</span>;
}

interface AgentsPanelProps {
  replies: AgentsReplyPayload[];
  setup: SetupState | null;
  setupReplies: SetupReply[];
  /** The setup commands of the Accounts, Remote and Agents pages (one for all, created in `App`). */
  cmd: SetupCommands;
  sessionModel?: ModelInfo;
  connected: boolean;
  inert: boolean;
  onSelectTarget: (target: SendTarget) => void;
  sessionId?: string;
  view: AgentsView;
  onViewChange: (view: AgentsView) => void;
  /** Workspace of the advisors and of the remembered view. */
  workspaceKey?: string;
  /** A reply is running: the roles list refuses changes meanwhile. */
  busy: boolean;
}

export function AgentsPanel({ replies, setup, setupReplies, cmd, sessionModel, connected, inert, onSelectTarget, sessionId, view: requestedView, onViewChange, workspaceKey, busy }: AgentsPanelProps) {
  const t = useT();
  const { unseenAgentRoles, unseenAgentRunning } = useTabBadgeState();
  const acp = isAcpSession({ sessionId });
  const views = acp ? acpViews : agentsViews;
  const { observed, advisors, openHistory } = useHistorySources();
  const { source: agents, listedRoles: listed } = useRoster();
  const counts = { roles: listed.length, teams: agents?.teams.length ?? 0, advisors: advisorCount(advisors.state) };
  const [chosen, chooseView] = useViewChoice({ views, requested: normalizeAgentsView(requestedView), active: !inert, scope: (workspaceKey ?? '') + ':' + (sessionId ?? ''), count: item => counts[item], onChange: onViewChange });
  const view = views.includes(chosen) ? chosen : 'roles';
  const { post: postSetup, feedback: setupFeedback } = cmd;
  const modelsRequested = useRef(false);
  const modelsAnswer = setupFeedback('models');
  useEffect(() => {
    if (!connected || inert || (view !== 'roles' && view !== 'advisors') || modelsRequested.current || setup?.models || setup?.modelsError) return;
    modelsRequested.current = true;
    postSetup('models', requestId => ({ requestId, action: 'listModels' }));
  }, [connected, inert, view, setup?.models, setup?.modelsError, postSetup]);
  const catalogReady = !acp && !!setup?.models && !setup.modelsError && !modelsAnswer.pending && !modelsAnswer.error;

  // App refreshes the roster on tab activation. Only sub-view changes/reconnects need an additional request here.
  const previousRoster = useRef({ view, connected });
  useEffect(() => {
    const previous = previousRoster.current;
    previousRoster.current = { view, connected };
    if (connected && !inert && (view === 'roles' || view === 'teams') && (previous.view !== view || !previous.connected))
      send('agents/command', { requestId: newId(), action: 'refresh' });
  }, [view, connected, inert]);

  // Editor states
  const [editingRole, setEditingRole] = useState<{ isNew: boolean; role: Partial<Role> & { scope: RoleScope } } | null>(null);
  const [editingTeam, setEditingTeam] = useState<{ isNew: boolean; team: Partial<Team> & { scope: TeamScope } } | null>(null);

  const [importingTeam, setImportingTeam] = useState(false);

  // In-page delete confirmation
  const [deleteTarget, setDeleteTarget] = useState<{ kind: 'role'; scope: RoleScope; name: string; title: string; hash?: string } | { kind: 'team'; scope: TeamScope; id: string; title: string; hash?: string } | null>(null);

  const [deletePending, setDeletePending] = useState(false);
  const [avatarRole, setAvatarRole] = useState<Role | null>(null);
  const [editingInstructions, setEditingInstructions] = useState(false);
  const [openPending, setOpenPending] = useState(false);
  const dialogOpenerRef = useRef<HTMLElement | null>(null);

  // Local errors
  const [actionError, setActionError] = useState<string | null>(null);
  const [conflictOccurred, setConflictOccurred] = useState(false);

  const pendingCommandRef = useRef<{ id: string; action: 'delete' | 'open' } | { id: string; action: 'builtin'; role: Role } | null>(null);

  useEffect(() => {
    const pending = pendingCommandRef.current;
    if (!pending) return;
    const rep = replies.find((r) => r.requestId === pending.id);
    if (rep) {
      pendingCommandRef.current = null;
      if (pending.action === 'open') {
        setOpenPending(false);
        if (!rep.ok) setActionError(rep.error || t('agents.saveFailed'));
      } else if (pending.action === 'builtin') {
        setOpenPending(false);
        if (!rep.ok || !rep.role) setActionError(rep.error || t('agents.saveFailed'));
        else if (editingTeam === null && !importingTeam && deleteTarget === null && avatarRole === null && !editingInstructions) {
          // Editing a built-in role writes a role file of its name, which the engine then uses in its place.
          // The answer can take a while: a role editor that is open by now keeps its own role, and no second dialog opens over another one.
          const role = pending.role;
          const builtin = { isNew: true, role: { scope: 'project', name: role.name, nameLocked: true, builtin: true, title: roleTitle(role, t), job: roleJob(role, t),
            description: rep.role.description, instructions: rep.role.instructions, model: rep.role.model, thinkingLevel: rep.role.thinkingLevel, tools: rep.role.tools } as Partial<Role> & { scope: RoleScope } };
          setEditingRole(current => current ?? builtin);
        }
      } else if (pending.action === 'delete') {
        setDeletePending(false);
        if (!rep.ok) {
          setActionError(rep.error || t('agents.deleteFailed'));
          if (rep.error?.includes('해시') || rep.error?.toLowerCase().includes('hash') || rep.error?.toLowerCase().includes('conflict')) {
            setConflictOccurred(true);
          }
        } else {
          setDeleteTarget(null);
        }
      }
    }
  }, [replies, t]);

  useEffect(() => {
    if (!deletePending && !openPending) return;
    const timer = window.setTimeout(() => {
      pendingCommandRef.current = null; setDeletePending(false); setOpenPending(false); setActionError(t('setup.noReply'));
    }, REPLY_TIMEOUT_MS);
    return () => window.clearTimeout(timer);
  }, [deletePending, openPending, t]);
  useEffect(() => {
    if (connected) return;
    pendingCommandRef.current = null; setDeletePending(false); setOpenPending(false);
  }, [connected]);

  // Deleting the active agent can switch conversations before the delete reply arrives.
  useEffect(() => { pendingCommandRef.current = null; setOpenPending(false); setDeletePending(false); setDeleteTarget(null); setActionError(null); }, [workspaceKey]);

  // A built-in role opens in the form with the engine's definition of it.
  const editBuiltin = (role: Role) => {
    if (!connected || inert || pendingCommandRef.current) return;
    const requestId = newId();
    pendingCommandRef.current = { id: requestId, action: 'builtin', role };
    setOpenPending(true);
    setActionError(null);
    if (!send('agents/command', { requestId, action: 'builtinRole', name: role.name })) {
      pendingCommandRef.current = null; setOpenPending(false); setActionError(t('error.hostUnavailable'));
    }
  };
  // Open a role file the form cannot edit in the VS editor.
  const openRole = (role: Role) => {
    if (!connected || inert || pendingCommandRef.current) return;
    const requestId = newId();
    pendingCommandRef.current = { id: requestId, action: 'open' };
    setOpenPending(true);
    setActionError(null);
    if (!send('agents/command', { requestId, action: 'openRole', scope: role.scope as 'project' | 'user', name: role.name })) {
      pendingCommandRef.current = null; setOpenPending(false); setActionError(t('error.hostUnavailable'));
    }
  };
  // Delete execution
  const executeDelete = () => {
    if (!deleteTarget || !connected || inert || pendingCommandRef.current || deletePending) return;
    setDeletePending(true);
    const requestId = newId();
    pendingCommandRef.current = { id: requestId, action: 'delete' };
    setActionError(null);
    setConflictOccurred(false);
    const delivered = deleteTarget.kind === 'role'
      ? send('agents/command', {
        requestId,
        action: 'deleteRole',
        scope: deleteTarget.scope === 'bundled' ? 'bundled' : deleteTarget.scope === 'user' ? 'user' : 'project',
        name: deleteTarget.name,
        expectedHash: deleteTarget.hash,
      }) : send('agents/command', {
        requestId,
        action: 'deleteTeam',
        scope: deleteTarget.scope,
        name: deleteTarget.id,
        expectedHash: deleteTarget.hash,
      });
    if (!delivered) { pendingCommandRef.current = null; setDeletePending(false); setActionError(t('error.hostUnavailable')); }
  };

  return (
    <div className="agents-panel" data-testid="agents-panel" inert={inert || undefined} onClickCapture={event => {
      if (event.target instanceof Element && !event.target.closest('.agents-dialog')) dialogOpenerRef.current = event.target.closest<HTMLElement>('button');
    }}>
      <div className="work-nav agents-nav">
        <ViewChips prefix="agents" label={t('tab.agents')} views={views.map(id => ({
          id, label: t(`agents.view.${id}`), badge: counts[id], unseen: id === 'roles' && view !== id ? unseenAgentRoles : 0,
        }))} active={view} onChange={chooseView} inert={inert} />
        {!acp && <button className="work-chip" type="button" data-testid="agents-tab-running" disabled={inert} onClick={() => openHistory('tasks')}>
          <Icon name="history" size={12} />{t('agents.view.running')}<span className="tab-badge">{observed.active.length}</span>
          {unseenAgentRunning > 0 && <span className="work-chip-unseen" data-testid="agents-tab-running-unseen">{unseenAgentRunning}</span>}
        </button>}
      </div>
      <div className="agents-scroll">
      {actionError && (
        <div className="agents-banner error" role="alert" data-testid="agents-action-error">
          <Icon name="error" size={13} />
          <span>{revealControls(actionError)}</span>
          {conflictOccurred && (
            <button type="button" className="btn subtle small" onClick={() => send('agents/command', { requestId: newId(), action: 'refresh' })}>
              {t('agents.reload')}
            </button>
          )}
        </div>
      )}

      <section id="agents-teams" role="tabpanel" aria-labelledby="agents-tab-teams" className="agents-section" data-testid="agents-teams-section" hidden={view !== 'teams'}>
        <TeamsCard connected={connected} inert={inert}
          editorOpen={editingTeam !== null} importOpen={importingTeam}
          onNew={() => setEditingTeam({ isNew: true, team: { scope: 'project', mode: 'lead', members: [], membersOnly: true, instructions: '' } })}
          onImport={() => setImportingTeam(true)}
          onMessage={team => onSelectTarget({ kind: 'team', id: team.id })}
          onEdit={team => setEditingTeam({ isNew: false, team: { ...team } })}
          onDelete={team => setDeleteTarget({ kind: 'team', scope: team.scope, id: team.id, title: team.title, hash: team.hash })} />
      </section>

      <section id="agents-roles" role="tabpanel" aria-labelledby="agents-tab-roles" className="agents-section" data-testid="agents-roles-section" hidden={view !== 'roles'}>
        <RolesCard models={setup?.models} modelRoles={setup?.modelRoles} catalogReady={catalogReady} connected={connected} inert={inert} busy={busy}
          taskCounts={acp ? emptyTaskCounts : observed.counts} onShowTasks={name => openHistory('tasks', name)}
          dialogOpen={editingRole !== null || avatarRole !== null || editingInstructions || openPending} openPending={openPending}
          onEditInstructions={() => setEditingInstructions(true)}
          onNew={() => setEditingRole({ isNew: true, role: { scope: 'project', tools: 'all', instructions: '' } })}
          onMessage={role => onSelectTarget({ kind: 'agent', id: role.name })}
          onCopy={role => {
            const builtin = role.scope === 'bundled' || role.scope === 'extension';
            setEditingRole({
              isNew: true,
              role: {
                scope: role.scope === 'user' ? 'user' : 'project',
                // Built-in instructions live in the engine; project/user roles copy their own instructions.
                name: `${role.name}-copy`,
                nameLocked: true,
                title: t('agents.copyTitle', { title: roleTitle(role, t) }),
                job: roleJob(role, t),
                description: roleDescription(role, t),
                instructions: builtin ? '' : role.instructions ?? '',
                model: role.model,
                thinkingLevel: role.thinkingLevel,
                tools: role.tools === 'custom' && !role.toolsPreset ? 'readOnly' : role.tools,
                toolsPreset: role.toolsPreset,
                copiedCustomTools: role.tools === 'custom' && !role.toolsPreset,
                copiedBuiltin: builtin,
              } as Partial<Role> & { scope: RoleScope },
            });
          }}
          onEdit={role => setEditingRole({ isNew: false, role: { ...role } })}
          onEditBuiltin={editBuiltin}
          onEditAvatar={setAvatarRole}
          onOpen={openRole}
          onDelete={role => setDeleteTarget({ kind: 'role', scope: role.scope, name: role.name, title: roleTitle(role, t), hash: role.hash })} />
      </section>

      {!acp && <section id="agents-advisors" role="tabpanel" aria-labelledby="agents-tab-advisors" hidden={view !== 'advisors'}><AdvisorsPanel controller={advisors} setup={setup} setupReplies={setupReplies} connected={connected} selected={view === 'advisors'} inert={inert} root={workspaceKey} sessionId={sessionId} /></section>}

      {editingInstructions && <SharedInstructionsEditor returnFocus={dialogOpenerRef.current} disabled={!connected || inert} replies={replies} onClose={() => setEditingInstructions(false)} />}

      {avatarRole && <AvatarEditor role={avatarRole} title={roleTitle(avatarRole, t)} returnFocus={dialogOpenerRef.current} disabled={!connected || inert} replies={replies} onClose={() => setAvatarRole(null)} />}

      {/* ROLE EDITOR MODAL */}
      {editingRole && (
        <RoleEditorDialog
          editingRole={editingRole}
          standalone={acp}
          returnFocus={dialogOpenerRef.current}
          setup={setup}
          cmd={cmd}
          sessionModel={sessionModel}
          disabled={!connected || inert}
          roles={agents?.roles ?? []}
          replies={replies}
          onClose={() => setEditingRole(null)}
          onAssignFailed={setActionError}
        />
      )}

      {/* TEAM EDITOR MODAL */}
      {editingTeam && (
        <TeamEditorDialog
          editingTeam={editingTeam}
          returnFocus={dialogOpenerRef.current}
          disabled={!connected || inert}
          replies={replies}
          onClose={() => setEditingTeam(null)}
          onAssignFailed={setActionError}
        />
      )}

      {/* TEAM TEMPLATE IMPORT DIALOG */}
      {importingTeam && (
        <TeamImportDialog
          returnFocus={dialogOpenerRef.current}
          disabled={!connected || inert}
          replies={replies}
          onClose={() => setImportingTeam(false)}
        />
      )}

      {/* IN-PAGE DELETE CONFIRMATION DIALOG */}
      {deleteTarget && (
        <AgentDialog testId="inpage-confirm-dialog" className="confirm-dialog" labelledBy="confirm-dialog-title" returnFocus={dialogOpenerRef.current} onClose={() => { if (!deletePending) setDeleteTarget(null); }}>
            <h4 id="confirm-dialog-title">
              {deleteTarget.kind === 'role' ? t('agents.confirmDeleteRoleTitle') : t('agents.confirmDeleteTeamTitle')}
            </h4>
            <p>
              {deleteTarget.kind === 'role'
                ? t(deleteTarget.scope === 'bundled' ? 'agents.confirmDeleteBundledBody' : 'agents.confirmDeleteRoleBody', { name: deleteTarget.title })
                : t('agents.confirmDeleteTeamBody', { title: deleteTarget.title })}
            </p>
            {actionError && <div className="dialog-error" role="alert">{revealControls(actionError)}<button type="button" className="btn subtle small" onClick={() => { send('agents/command', { requestId: newId(), action: 'refresh' }); setDeleteTarget(null); }}>{t('agents.reload')}</button></div>}
            <div className="dialog-actions">
              <button type="button" className="btn subtle" data-testid="confirm-cancel-btn" disabled={deletePending} onClick={() => setDeleteTarget(null)}>
                {t('dialog.cancel')}
              </button>
              <button type="button" className="btn danger" data-testid="confirm-proceed-btn" disabled={deletePending || !connected || inert} onClick={executeDelete}>
                {t('agents.delete')}
              </button>
            </div>
        </AgentDialog>
      )}
      </div>
    </div>
  );
}

// -------------------------------------------------------------------------------------------------
// KNOWLEDGE OF A ROLE OR TEAM
// -------------------------------------------------------------------------------------------------

/**
 * The knowledge checklist of a role or team editor. The boxes start from what the knowledge lists for `name` and only what the person
 * ticks or clears is kept; once the role or team is saved, `assign` sends the resulting list as one command (nothing when nothing changed).
 */
function useKnowledgeChoice(kind: 'role' | 'team', name: string, onFailed: (message: string) => void) {
  const knowledge = useKnowledge();
  const items = usableKnowledge(knowledge.items);
  const [choice, setChoice] = useState<Record<string, { value: boolean; rowHash: string }>>({});
  const has = (item: KnowledgeItem) => (kind === 'role' ? item.roles : item.teams).includes(name);
  const checked = (item: KnowledgeItem) => choice[item.id]?.value ?? has(item);
  const toggle = (item: KnowledgeItem, value: boolean) => setChoice(previous => {
    const next = { ...previous };
    if (value === has(item)) delete next[item.id];
    else next[item.id] = { value, rowHash: item.rowHash };
    return next;
  });
  useEffect(() => { knowledge.refresh(); }, []);
  const assign = () => {
    if (!name) return;
    // Only checked/cleared rows participate. Unseen, untouched and candidate-only assignments belong to the store.
    const visibleIds = Object.keys(choice);
    if (!visibleIds.length) return;
    const ids = visibleIds.filter(id => choice[id]!.value);
    const expectedHashes = Object.fromEntries(visibleIds.map(id => [id, choice[id]!.rowHash]));
    void knowledge.command({ action: 'assign', kind, name, visibleIds, ids, expectedHashes }).then(reply => { if (!reply.ok && reply.error) onFailed(reply.error); });
  };
  return { items, checked, toggle, assign };
}

const KNOWLEDGE_PAGE_SIZE = 10;

/** The knowledge of a role or team editor: fixed-height scrollable list with paging so the dialog never grows with count. */
function KnowledgeField({ choice, disabled, testId }: { choice: ReturnType<typeof useKnowledgeChoice>; disabled: boolean; testId: string }) {
  const t = useT();
  const paged = usePaged(choice.items, testId, KNOWLEDGE_PAGE_SIZE);
  const boxRef = useRef<HTMLDivElement>(null);
  useEffect(() => { if (boxRef.current) boxRef.current.scrollTop = 0; }, [paged.page]);
  if (!choice.items.length) return null;
  return (
    <div className="form-field knowledge-checklist-field" role="group" aria-labelledby={`${testId}-label`} data-testid={`${testId}-field`}>
      <label id={`${testId}-label`}>{t('tools.knowledge')}</label>
      <div ref={boxRef} className="knowledge-checklist-box" data-testid={`${testId}-box`}>
        <KnowledgeChecklist items={paged.slice} checked={choice.checked} onToggle={choice.toggle} disabled={disabled} testId={testId} />
      </div>
      <Pager paged={paged} testId={`${testId}-pager`} wheelPaging={false} />
    </div>
  );
}

// -------------------------------------------------------------------------------------------------
// ROLE EDITOR COMPONENT
// -------------------------------------------------------------------------------------------------

const roleThinkingLabels = {
  off: 'agents.thinkingOff', minimal: 'agents.thinkingMinimal', low: 'agents.thinkingLow', medium: 'agents.thinkingMedium',
  high: 'agents.thinkingHigh', xhigh: 'agents.thinkingXhigh', max: 'agents.thinkingMax',
} as const;

function RoleEditorDialog({
  editingRole,
  returnFocus,
  setup,
  cmd,
  sessionModel,
  standalone,
  disabled,
  roles,
  replies,
  onClose,
  onAssignFailed,
}: {
  editingRole: { isNew: boolean; role: Partial<Role> & { scope: RoleScope } };
  returnFocus: HTMLElement | null;
  setup: SetupState | null;
  cmd: SetupCommands;
  sessionModel?: ModelInfo;
  standalone: boolean;
  disabled: boolean;
  roles: Role[];
  replies: AgentsReplyPayload[];
  onClose: () => void;
  /** The role was saved, but its knowledge could not be assigned. */
  onAssignFailed: (message: string) => void;
}) {
  const t = useT();
  const [scope, setScope] = useState<RoleScope>(editingRole.role.scope || 'project');
  const [title, setTitle] = useState(editingRole.role.title || '');
  const [name, setName] = useState(editingRole.role.name || '');
  const [nameEdited, setNameEdited] = useState(!editingRole.isNew || (editingRole.role as Partial<Role> & { nameLocked?: boolean }).nameLocked === true);
  // An edited built-in role: its name stays, and the host writes its file from the engine's definition.
  const builtinEdit = editingRole.isNew && (editingRole.role as Partial<Role> & { builtin?: boolean }).builtin === true;
  const ownTools = editingRole.role.tools === 'custom' && !editingRole.role.toolsPreset && !(editingRole.role as Partial<Role> & { copiedCustomTools?: boolean }).copiedCustomTools;
  const [job, setJob] = useState(editingRole.role.job || '');
  const [description, setDescription] = useState(editingRole.role.description || '');
  const [instructions, setInstructions] = useState(editingRole.role.instructions || '');
  const [model, setModel] = useState<string | undefined>(editingRole.role.model?.trim() ?? '');
  const [thinkingLevel, setThinkingLevel] = useState(editingRole.role.thinkingLevel || 'auto');
  const [tools, setTools] = useState<RoleTools>((editingRole.role as Partial<Role> & { copiedCustomTools?: boolean }).copiedCustomTools ? 'readOnly' : editingRole.role.tools || 'all');
  // A preset takes the place of the other choices.
  const [toolsPreset, setToolsPreset] = useState(editingRole.role.toolsPreset);
  const { toolPresets } = useRoster();
  const presetMissing = toolsPreset !== undefined && !toolPresets.some(preset => sameName(preset.name, toolsPreset));
  const toolsBlocked = presetMissing || (toolsPreset === undefined && tools === 'custom' && !ownTools);
  const [error, setError] = useState<string | null>(null);
  const [conflict, setConflict] = useState(false);
  const [saving, setSaving] = useState(false);
  const savingIdRef = useRef<string | null>(null);
  const knowledgeChoice = useKnowledgeChoice('role', name.trim(), onAssignFailed);

  useEffect(() => {
    if (!savingIdRef.current) return;
    const rep = replies.find((r) => r.requestId === savingIdRef.current);
    if (rep) {
      savingIdRef.current = null;
      setSaving(false);
      if (rep.ok) {
        knowledgeChoice.assign();
        onClose();
      } else {
        setError(rep.error || t('agents.saveFailed'));
        if (rep.error?.includes('해시') || rep.error?.toLowerCase().includes('hash') || rep.error?.toLowerCase().includes('conflict')) {
          setConflict(true);
        }
      }
    }
  }, [replies, t, onClose]);

  useEffect(() => {
    if (!saving) return;
    const timer = window.setTimeout(() => { savingIdRef.current = null; setSaving(false); setError(t('setup.noReply')); }, REPLY_TIMEOUT_MS);
    return () => window.clearTimeout(timer);
  }, [saving, t]);

  // Suggest slug from title when user hasn't explicitly edited name
  const handleTitleChange = (val: string) => {
    setTitle(val);
    if (editingRole.isNew && !nameEdited) {
      const slugCandidate = val
        .trim()
        .toLowerCase()
        .replace(/[^a-z0-9]+/g, '-')
        .replace(/^-|-$/g, '')
        .slice(0, 32);
      if (slugCandidate) setName(slugCandidate);
    }
  };

  const applyTemplate = (tpl: TemplateDef) => {
    setTitle(t(`agents.template.${tpl.key}.title`));
    setName(tpl.name);
    setNameEdited(true);
    setJob(t(`agents.template.${tpl.key}.job`));
    setDescription(t(`agents.template.${tpl.key}.desc`));
    setInstructions(t(`agents.template.${tpl.key}.instr`));
    setTools(tpl.tools);
    setToolsPreset(undefined);
  };

  // Existing files keep their identity, including when editing a hidden project file. New names are global across both scopes.
  const nameError = useMemo(() => {
    const invalid = validateSlug(name, [], builtinEdit || !editingRole.isNew || !roles.some(role => role.name === name && role.scope === 'bundled'));
    if (invalid || !editingRole.isNew) return invalid;
    return roles.some(role => role.name === name && (!builtinEdit || role.scope !== 'bundled' || role.otherScopes?.length)) ? 'slugDuplicate' : null;
  }, [name, roles, editingRole.isNew, builtinEdit]);
  const descriptionError = !description.trim();
  // What a save would write (trimmed), against the host's limits: text over a limit is never cut off, the save waits until it fits.
  const lengths: Record<RoleTextField, number> = { title: title.trim().length, job: job.trim().length, description: description.trim().length, instructions: instructions.trim().length };
  const tooLong = (Object.keys(ROLE_LIMITS) as RoleTextField[]).find(field => lengths[field] > ROLE_LIMITS[field]);
  const acpModel = isAcpRole(model);
  const selectedModel = model && !model.startsWith('@') ? setup?.models?.find(item => `${item.provider}/${item.id}` === model) : undefined;
  // An ACP model the host lists without levels has not been read yet, which is not a refusal. One it does not list supports none.
  const knownLevels = acpModel && !selectedModel ? [] : selectedModel?.thinkingLevels;
  const levels = knownLevels !== undefined ? fixedLevels.filter(level => knownLevels.includes(level)) : fixedLevels;
  const effortMismatch = knownLevels !== undefined && thinkingLevel !== 'auto' && !levels.some(level => level === thinkingLevel);
  const unavailable = reservedModel.test(model ?? '') && !selectedModel;
  const modelBlocked = model === undefined || unavailable || effortMismatch;
  const invalid = modelBlocked || !!nameError || !title.trim() || descriptionError || !!tooLong || toolsBlocked || disabled;
  // Save was pressed: from then on empty required fields say so (not while the role is being written).
  const [attempted, setAttempted] = useState(false);
  const empty = !title.trim() || nameError === 'slugRequired' || !description.trim();
  const shownNameError = nameError && (nameError !== 'slugRequired' || attempted) ? nameError : null;
  const shownDescriptionError = descriptionError && attempted;
  // Save stays pressable while only empty or too long fields stand in the way, so pressing it can name them.
  const blocked = modelBlocked || (!!nameError && nameError !== 'slugRequired') || toolsBlocked || disabled;

  const save = () => {
    if (empty) setAttempted(true);
    if (tooLong) showField(ROLE_FIELD_IDS[tooLong]);
    if (invalid || saving) return;
    setSaving(true);
    setError(null);
    setConflict(false);

    const rolePayload: Role & { builtin?: boolean } = {
      name: name.trim(),
      title: title.trim(),
      job: job.trim(),
      description: description.trim(),
      instructions: instructions.trim(),
      model: model || undefined,
      thinkingLevel: thinkingLevel === 'auto' ? undefined : thinkingLevel,
      tools: toolsPreset === undefined ? tools : 'custom',
      toolsPreset,
      scope: editingRole.isNew ? (scope === 'user' ? 'user' : 'project') : editingRole.role.scope,
      editable: true,
      hash: editingRole.role.hash,
      ...(builtinEdit ? { builtin: true } : {}),
    };

    const requestId = newId();
    savingIdRef.current = requestId;
    if (!send('agents/command', {
      requestId,
      action: 'saveRole',
      scope: rolePayload.scope === 'user' ? 'user' : 'project',
      role: rolePayload,
      expectedHash: editingRole.role.hash,
    })) { savingIdRef.current = null; setSaving(false); setError(t('error.hostUnavailable')); }
  };

  return (
    <AgentDialog testId="role-editor" labelledBy="role-editor-title" returnFocus={returnFocus} onClose={() => { if (!saving) onClose(); }}>
        <div className="dialog-head">
          <h4 id="role-editor-title">{editingRole.isNew && !builtinEdit ? t('agents.createRole') : t('agents.editRole')}</h4>
        </div>

        {editingRole.isNew && !builtinEdit && (
          <div className="templates-bar">
            <span className="templates-label">{t('agents.templates')}</span>
            {TEMPLATES.map((tpl) => (
              <button
                key={tpl.key}
                type="button"
                className="btn subtle small"
                data-testid={`template-${tpl.key}`}
                onClick={() => applyTemplate(tpl)}
              >
                {t(`agents.template.${tpl.key}.title`)}
              </button>
            ))}
          </div>
        )}

        {error && (
          <div className="dialog-error" role="alert">
            <Icon name="error" size={12} />
            <span>{revealControls(error)}</span>
            {conflict && (
              <button type="button" className="btn subtle small" onClick={() => { send('agents/command', { requestId: newId(), action: 'refresh' }); onClose(); }}>
                {t('agents.reload')}
              </button>
            )}
          </div>
        )}

        <div className="dialog-form">
          {editingRole.isNew && (
            <div className="form-field" role="group" aria-labelledby="role-scope-label">
              <label id="role-scope-label">{t('agents.scopeLabel')}</label>
              <ScopeChoice t={t} label={t('agents.scopeLabel')} value={scope === 'user' ? 'user' : 'project'} onChange={setScope} testId="role-scope" />
            </div>
          )}

          <div className="form-field">
            <label htmlFor="role-title-input">{t('agents.titleLabel')}</label>
            <input
              id="role-title-input"
              data-testid="role-title-input"
              type="text"
              maxLength={ROLE_LIMITS.title}
              value={title}
              onChange={(e) => handleTitleChange(e.target.value)}
              aria-invalid={(attempted && !title.trim()) || lengths.title > ROLE_LIMITS.title}
            />
            {attempted && !title.trim() && <span className="field-error" role="alert" data-testid="role-title-error">{t('agents.titleRequired')}</span>}
            <TooLong label={t('agents.titleLabel')} length={lengths.title} max={ROLE_LIMITS.title} testId="role-title-length-error" />
          </div>

          <div className="form-field">
            <label htmlFor="role-name-input">{t('agents.nameLabel')}</label>
            <input
              id="role-name-input"
              data-testid="role-name-input"
              type="text"
              maxLength={40}
              value={name}
              disabled={!editingRole.isNew || builtinEdit}
              onChange={(e) => {
                setName(e.target.value);
                setNameEdited(true);
              }}
            />
            {shownNameError && (
              <span className="field-error" role="alert" data-testid="role-name-error">
                {t(`agents.slugErrors.${shownNameError}` as MessageKey)}
              </span>
            )}
          </div>

          <div className="form-field">
            <label htmlFor="role-job-input">{t('agents.jobLabel')}</label>
            <input
              id="role-job-input"
              data-testid="role-job-input"
              type="text"
              maxLength={ROLE_LIMITS.job}
              value={job}
              onChange={(e) => setJob(e.target.value)}
              aria-invalid={lengths.job > ROLE_LIMITS.job}
            />
            <TooLong label={t('agents.jobLabel')} length={lengths.job} max={ROLE_LIMITS.job} testId="role-job-length-error" />
          </div>

          <div className="form-field">
            <label htmlFor="role-desc-input">{t('agents.descLabel')}</label>
            <textarea
              id="role-desc-input"
              maxLength={ROLE_LIMITS.description}
              rows={2}
              value={description}
              onChange={(e) => setDescription(e.target.value)}
              required aria-invalid={shownDescriptionError || lengths.description > ROLE_LIMITS.description}
            />
            {shownDescriptionError && <span className="field-error" role="alert" data-testid="role-description-error">{t('agents.descriptionRequired')}</span>}
            <TooLong label={t('agents.descLabel')} length={lengths.description} max={ROLE_LIMITS.description} testId="role-description-length-error" />
          </div>

          <div className="form-field">
            <label htmlFor="role-instr-input">{t('agents.instrLabel')}</label>
            <textarea
              id="role-instr-input"
              maxLength={ROLE_LIMITS.instructions}
              rows={4}
              value={instructions}
              onChange={(e) => setInstructions(e.target.value)}
              aria-invalid={lengths.instructions > ROLE_LIMITS.instructions}
            />
            <TooLong label={t('agents.instrLabel')} length={lengths.instructions} max={ROLE_LIMITS.instructions} testId="role-instructions-length-error" />
          </div>

          <div className="form-field">
            <label id="role-model-label">{t('agents.modelLabel')}</label>
            <RoleModelPicker
              setup={setup}
              cmd={cmd}
              sessionModel={sessionModel}
              value={model}
              initialModel={editingRole.role.model}
              standalone={standalone}
              labelledBy="role-model-label"
              onChange={next => {
                setModel(next);
                const nextModel = next && !next.startsWith('@') ? setup?.models?.find(item => `${item.provider}/${item.id}` === next) : undefined;
                const nextLevels = isAcpRole(next) && !nextModel ? [] : nextModel?.thinkingLevels;
                if (nextLevels !== undefined && thinkingLevel !== 'auto' && !nextLevels.includes(thinkingLevel)) setThinkingLevel('auto');
              }}
              disabled={disabled || saving}
            />
            {unavailable && <span className="field-error" role="alert">{t('setup.acp.unavailable')}</span>}
          </div>

          <div className="form-row role-options-row">
            <div className="form-field">
              <label htmlFor="role-thinking-select">{t('status.thinking')}</label>
              <select
                id="role-thinking-select"
                value={thinkingLevel}
                onChange={(e) => setThinkingLevel(e.target.value)}
              >
                <option value="auto">{t('agents.thinkingAuto')}</option>
                {effortMismatch && <option value={thinkingLevel} disabled>{thinkingLevel} · {t('picker.levelUnsupported')}</option>}
                {levels.map(level => <option key={level} value={level}>{t(roleThinkingLabels[level])}</option>)}
              </select>
            </div>

            <div className="form-field">
              <label htmlFor="role-tools-select">{t('agents.toolsLabel')}</label>
              <select
                id="role-tools-select"
                value={toolsPreset === undefined ? tools : `preset:${toolsPreset.toLowerCase()}`}
                aria-invalid={presetMissing}
                // Keys pressed on an option belong to the open list: Escape closes it, not the dialog.
                onKeyDown={e => { if (e.target !== e.currentTarget) e.stopPropagation(); }}
                onChange={(e) => {
                  const preset = e.target.value.startsWith('preset:') ? toolPresets.find(item => `preset:${item.name.toLowerCase()}` === e.target.value) : undefined;
                  setToolsPreset(preset?.name);
                  if (!preset) setTools(e.target.value as RoleTools);
                }}
              >
                <option value="all">{t('agents.tools.all')}</option>
                <option value="readOnly">{t('agents.tools.readOnly')}</option>
                {ownTools && <option value="custom">{t('agents.tools.custom')}</option>}
                {presetMissing && <option value={`preset:${toolsPreset.toLowerCase()}`} disabled>{plainControls(toolsPreset)}</option>}
                {toolPresets.map(preset => <option key={preset.name} value={`preset:${preset.name.toLowerCase()}`}>{plainControls(preset.name)}</option>)}
              </select>
              {presetMissing && <span className="field-error" role="alert" data-testid="role-preset-missing">{t('presets.missing')}</span>}
            </div>
          </div>

          <KnowledgeField choice={knowledgeChoice} disabled={saving} testId="role-knowledge" />
        </div>

        <div className="dialog-foot">
          <button type="button" className="btn subtle" disabled={saving} onClick={onClose}>{t('dialog.cancel')}</button>
          <button
            type="button"
            className="btn primary"
            data-testid="role-save-btn"
            disabled={blocked || saving}
            onClick={save}
          >
            {saving ? <span className="spinner" role="status" aria-label={t('tools.pending')} /> : t('agents.save')}
          </button>
        </div>
    </AgentDialog>
  );
}

// -------------------------------------------------------------------------------------------------
// TEAM EDITOR COMPONENT
// -------------------------------------------------------------------------------------------------

/** The roles a team can still take, searchable and paged (a workspace can hold thousands); a row's plus adds it as the next member. */
function TeamMemberPicker({ roles, onAdd }: { roles: Role[]; onAdd: (name: string) => void }) {
  const t = useT();
  const [query, setQuery] = useState('');
  const shown = useMemo(() => roles.filter(role => matches(query, roleTitle(role, t), role.name, roleJob(role, t)))
    .sort((a, b) => byName(roleTitle(a, t), roleTitle(b, t)) || byName(a.name, b.name)), [roles, query, t]);
  const paged = usePaged(shown, query, 8);
  return <div className="team-member-picker" data-testid="team-member-picker">
    <DataTable columns="auto minmax(0, 1fr) auto" head={['', t('ui.col.name'), '']} label={t('agents.addMember')} testId="team-member-table" empty={!shown.length} emptyRows={1}>
      {paged.slice.map(role => {
        const title = roleTitle(role, t);
        return <Row key={`${role.scope}:${role.name}`} testId={`team-member-option-${role.name}`}>
          <Cell><Avatar name={role.name} label={title} size={20} look={role.avatar} scope={role.scope} /></Cell>
          <Cell className="agents-name-cell"><span className="agents-name-line"><strong>{revealControls(title)}</strong><span className="ui-mono ui-muted agents-id">{revealControls(role.name)}</span></span></Cell>
          <Actions><IconButton icon="plus" label={t('agents.addMember')} testId={`team-member-add-${role.name}`} onClick={() => onAdd(role.name)} /></Actions>
        </Row>;
      })}
    </DataTable>
    <Pager paged={paged} testId="team-member-pager" />
    <SearchBox value={query} onChange={setQuery} label={t('agents.addMember')} testId="team-member-search" />
  </div>;
}

const TEAM_MEMBER_DRAG = 'application/x-pomp-team-member';

function TeamEditorDialog({
  editingTeam,
  returnFocus,
  disabled,
  replies,
  onClose,
  onAssignFailed,
}: {
  editingTeam: { isNew: boolean; team: Partial<Team> & { scope: TeamScope } };
  returnFocus: HTMLElement | null;
  disabled: boolean;
  replies: AgentsReplyPayload[];
  onClose: () => void;
  /** The team was saved, but its knowledge could not be assigned. */
  onAssignFailed: (message: string) => void;
}) {
  const t = useT();
  const roster = useRoster();
  const [scope, setScope] = useState<TeamScope>(editingTeam.team.scope || 'project');
  const [title, setTitle] = useState(editingTeam.team.title || '');
  const [id, setId] = useState(editingTeam.team.id || '');
  const [idEdited, setIdEdited] = useState(!editingTeam.isNew);
  const [goal, setGoal] = useState(editingTeam.team.goal || '');
  const [mode, setMode] = useState<TeamMode>(editingTeam.team.mode || 'lead');
  const [members, setMembers] = useState<string[]>(editingTeam.team.members || []);
  const memberDrag = useRef<{ name: string; nonce: string } | null>(null);
  const [memberDrop, setMemberDrop] = useState<number>();
  const [mentionOnlyMembers, setMentionOnlyMembers] = useState<string[]>(editingTeam.team.mentionOnlyMembers || []);
  const [instructions, setInstructions] = useState(editingTeam.team.instructions || '');
  const [membersOnly, setMembersOnly] = useState(editingTeam.team.membersOnly ?? true);
  const [isolation, setIsolation] = useState(editingTeam.team.isolation ?? false);
  const [error, setError] = useState<string | null>(null);
  const [conflict, setConflict] = useState(false);
  const [saving, setSaving] = useState(false);
  // Save was pressed: from then on a team with too few members says so (not while it is being put together).
  const [attempted, setAttempted] = useState(false);
  const savingIdRef = useRef<string | null>(null);
  const knowledgeChoice = useKnowledgeChoice('team', id.trim(), onAssignFailed);

  useEffect(() => {
    if (!savingIdRef.current) return;
    const rep = replies.find((r) => r.requestId === savingIdRef.current);
    if (rep) {
      savingIdRef.current = null;
      setSaving(false);
      if (rep.ok) {
        knowledgeChoice.assign();
        onClose();
      } else {
        setError(rep.error || t('agents.saveFailed'));
        if (rep.error?.includes('해시') || rep.error?.toLowerCase().includes('hash') || rep.error?.toLowerCase().includes('conflict')) {
          setConflict(true);
        }
      }
    }
  }, [replies, t, onClose]);

  useEffect(() => {
    if (!saving) return;
    const timer = window.setTimeout(() => { savingIdRef.current = null; setSaving(false); setError(t('setup.noReply')); }, REPLY_TIMEOUT_MS);
    return () => window.clearTimeout(timer);
  }, [saving, t]);

  const handleTitleChange = (val: string) => {
    setTitle(val);
    if (editingTeam.isNew && !idEdited) {
      const slugCandidate = val
        .trim()
        .toLowerCase()
        .replace(/[^a-z0-9]+/g, '-')
        .replace(/^-|-$/g, '')
        .slice(0, 32);
      if (slugCandidate) setId(slugCandidate);
    }
  };

  const existingIds = useMemo(() => roster.source?.teams
    .filter(team => team.scope === scope && (editingTeam.isNew || team.id !== editingTeam.team.id))
    .map(team => team.id) ?? [], [roster, scope, editingTeam]);
  const idError = useMemo(() => validateSlug(id, existingIds), [id, existingIds]);
  const memberProblem = useMemo(() => roster.memberError(members), [members, roster]);
  const acpProblem = roster.acpTeamProblem(members);
  const acpConflict = !!acpProblem;
  const membersError = memberProblem ? t(`agents.${memberProblem}`) : null;

  const addMember = (roleName: string) => {
    if (members.includes(roleName)) return;
    setMembers([...members, roleName]);
    // The new member is last: show its page.
    membersPaged.setPage(Math.floor(members.length / PAGE_SIZE));
  };

  const removeMember = (index: number) => {
    const removed = members[index];
    setMembers(members.filter((_, i) => i !== index));
    if (removed) setMentionOnlyMembers(prev => prev.filter(name => name !== removed));
  };

  const toggleMentionOnly = (roleName: string) => {
    setMentionOnlyMembers(prev => prev.includes(roleName) ? prev.filter(name => name !== roleName) : [...prev, roleName]);
  };

  const moveMember = (index: number, target: number) => {
    if (disabled || saving || index < 0 || target < 0 || target >= members.length || index === target) return;
    const next = [...members];
    next.splice(target, 0, next.splice(index, 1)[0]!);
    setMembers(next);
    // A member moved across a page edge stays in view.
    membersPaged.setPage(Math.floor(target / PAGE_SIZE));
  };

  const tooFew = members.length < 2;
  const shownMembersError = membersError && (!tooFew || attempted) ? membersError : null;
  const shownIdError = idError && (idError !== 'slugRequired' || attempted) ? idError : null;
  const membersPaged = usePaged(members, editingTeam.team.id ?? '', PAGE_SIZE);
  const canDragMember = !disabled && !saving && !tooFew;
  function endMemberDrag() {
    memberDrag.current = null;
    setMemberDrop(undefined);
  }
  function handleMemberDrop(event: DragEvent<HTMLDivElement>, drop: boolean) {
    const source = memberDrag.current;
    if (!source || !canDragMember || !event.dataTransfer.types.includes(TEAM_MEMBER_DRAG)) return;
    const element = event.target as Element;
    const row = element.closest<HTMLElement>('.selected-member-row');
    const arrow = element.closest<HTMLButtonElement>('[data-testid="team-members-pager"] button:enabled');
    const from = members.indexOf(source.name);
    // A row is the destination slot. A pager arrow targets the nearest slot on its adjacent page.
    const target = row ? members.indexOf(row.dataset.memberId!) : arrow
      ? arrow.value === 'next' ? membersPaged.to : membersPaged.from - 2 : -1;
    const valid = from >= 0 && target >= 0 && target < members.length && from !== target;
    if (valid) { event.preventDefault(); event.dataTransfer.dropEffect = 'move'; }
    if (!drop) { setMemberDrop(valid ? target : undefined); return; }
    endMemberDrag();
    if (valid && event.dataTransfer.getData(TEAM_MEMBER_DRAG) === source.nonce) moveMember(from, target);
  }
  // What a save would write (trimmed), against the host's limits: text over a limit is never cut off, the save waits until it fits.
  const lengths: Record<TeamTextField, number> = { title: title.trim().length, goal: goal.trim().length, instructions: instructions.trim().length };
  const tooLong = (Object.keys(TEAM_LIMITS) as TeamTextField[]).find(field => lengths[field] > TEAM_LIMITS[field]);
  const save = () => {
    if (tooFew || !title.trim() || idError === 'slugRequired') setAttempted(true);
    if (tooLong) showField(TEAM_FIELD_IDS[tooLong]);
    if (acpConflict || idError || membersError || !title.trim() || tooLong || saving || disabled) return;
    setSaving(true);
    setError(null);
    setConflict(false);

    const mentionOnlySet = new Set(mentionOnlyMembers);
    const teamPayload: Team = {
      id: id.trim(),
      title: title.trim(),
      goal: goal.trim(),
      members,
      mentionOnlyMembers: members.filter(member => mentionOnlySet.has(member)),
      mode,
      instructions: instructions.trim(),
      membersOnly,
      isolation,
      scope: editingTeam.isNew ? scope : editingTeam.team.scope,
      file: editingTeam.team.file || '',
      hash: editingTeam.team.hash || '',
      missing: [],
    };

    const requestId = newId();
    savingIdRef.current = requestId;
    if (!send('agents/command', {
      requestId,
      action: 'saveTeam',
      scope: teamPayload.scope,
      team: teamPayload,
      expectedHash: editingTeam.team.hash,
    })) { savingIdRef.current = null; setSaving(false); setError(t('error.hostUnavailable')); }
  };

  const availableRolesToAdd = useMemo(() => {
    if (!members.length) return roster.roles;
    const assigned = new Set(members);
    return roster.roles.filter(role => !assigned.has(role.name));
  }, [roster, members]);

  return (
    <AgentDialog testId="team-editor" labelledBy="team-editor-title" returnFocus={returnFocus} onClose={() => { if (!saving) onClose(); }}>
        <div className="dialog-head">
          <h4 id="team-editor-title">{editingTeam.isNew ? t('agents.createTeam') : t('agents.editTeam')}</h4>
        </div>

        {error && (
          <div className="dialog-error" role="alert">
            <Icon name="error" size={12} />
            <span>{revealControls(error)}</span>
            {conflict && (
              <button type="button" className="btn subtle small" onClick={() => { send('agents/command', { requestId: newId(), action: 'refresh' }); onClose(); }}>
                {t('agents.reload')}
              </button>
            )}
          </div>
        )}

        <div className="dialog-form">
          {editingTeam.isNew && (
            <div className="form-field" role="group" aria-labelledby="team-scope-label">
              <label id="team-scope-label">{t('agents.scopeLabel')}</label>
              <ScopeChoice t={t} label={t('agents.scopeLabel')} value={scope} onChange={setScope} testId="team-scope" />
            </div>
          )}

          <div className="form-field">
            <label htmlFor="team-title-input">{t('agents.titleLabel')}</label>
            <input
              id="team-title-input"
              data-testid="team-title-input"
              type="text"
              maxLength={TEAM_LIMITS.title}
              value={title}
              onChange={(e) => handleTitleChange(e.target.value)}
              aria-invalid={(attempted && !title.trim()) || lengths.title > TEAM_LIMITS.title}
            />
            {attempted && !title.trim() && <span className="field-error" role="alert" data-testid="team-title-error">{t('agents.titleRequired')}</span>}
            <TooLong label={t('agents.titleLabel')} length={lengths.title} max={TEAM_LIMITS.title} testId="team-title-length-error" />
          </div>

          <div className="form-field">
            <label htmlFor="team-id-input">{t('agents.idLabel')}</label>
            <input
              id="team-id-input"
              data-testid="team-id-input"
              type="text"
              maxLength={40}
              value={id}
              disabled={!editingTeam.isNew}
              onChange={(e) => {
                setId(e.target.value);
                setIdEdited(true);
              }}
            />
            {shownIdError && (
              <span className="field-error" role="alert" data-testid="team-id-error">
                {t(`agents.slugErrors.${shownIdError}` as MessageKey)}
              </span>
            )}
          </div>

          <div className="form-field">
            <label htmlFor="team-goal-input">{t('agents.goalLabel')}</label>
            <textarea
              id="team-goal-input"
              maxLength={TEAM_LIMITS.goal}
              rows={2}
              value={goal}
              onChange={(e) => setGoal(e.target.value)}
              aria-invalid={lengths.goal > TEAM_LIMITS.goal}
            />
            <TooLong label={t('agents.goalLabel')} length={lengths.goal} max={TEAM_LIMITS.goal} testId="team-goal-length-error" />
          </div>

          <div className="form-field">
            <label htmlFor="team-mode-select">{t('agents.modeLabel')}</label>
            <select id="team-mode-select" value={mode} onChange={(e) => setMode(e.target.value as TeamMode)}>
              <option value="lead">{t('agents.mode.lead')}</option>
              <option value="parallel">{t('agents.mode.parallel')}</option>
              <option value="pipeline">{t('agents.mode.pipeline')}</option>
            </select>
          </div>

          {/* Members (two or more, no upper limit), in order, a page at a time */}
          <div className="form-field team-member-order" role="group" aria-labelledby="team-members-label"
            data-member-drop-page={memberDrop === undefined ? undefined : memberDrop < membersPaged.from - 1 ? 'previous' : memberDrop >= membersPaged.to ? 'next' : undefined}
            onDragOver={event => handleMemberDrop(event, false)} onDrop={event => handleMemberDrop(event, true)}
            onDragLeave={event => { if (!(event.relatedTarget instanceof Node) || !event.currentTarget.contains(event.relatedTarget)) setMemberDrop(undefined); }}>
            <label id="team-members-label">{t('agents.membersLabel')}</label>
            {shownMembersError && (
              <span className="field-error" role="alert" data-testid="team-members-error">
                {shownMembersError}
              </span>
            )}
            <div className="selected-members-list">
              {membersPaged.slice.map((memName, at) => {
                const idx = membersPaged.from - 1 + at;
                const memberTitle = roleTitle(roster.role(memName), t, memName);
                const mentionOnly = mentionOnlyMembers.includes(memName);
                return (
                  <div key={memName} className="selected-member-row" data-testid={`team-selected-member-${idx}`} data-member-id={memName}
                    data-member-drop={memberDrop === idx && memberDrag.current ? idx > members.indexOf(memberDrag.current.name) ? 'after' : 'before' : undefined}>
                    <span className="member-handle" title={canDragMember ? t('agents.reorderMember') : undefined}
                      data-testid={`team-member-drag-${memName}`} draggable={canDragMember}
                      onDragStart={event => {
                        const nonce = newId();
                        memberDrag.current = { name: memName, nonce };
                        event.dataTransfer.effectAllowed = 'move';
                        event.dataTransfer.setData(TEAM_MEMBER_DRAG, nonce);
                      }} onDragEnd={endMemberDrag}>
                      <Icon name="grip" size={14} />
                      <span className="member-index">{idx + 1}.</span>
                      <span className="member-title">{revealControls(memberTitle)}</span>
                    </span>
                    <span className="member-slug">({memName})</span>
                    <button
                      type="button"
                      className="member-reply-toggle"
                      aria-pressed={mentionOnly}
                      data-testid={`team-member-mention-only-${memName}`}
                      title={mentionOnly ? t('agents.memberReplyMentionTip') : t('agents.memberReplyAllTip')}
                      onClick={() => toggleMentionOnly(memName)}
                    >
                      {mentionOnly ? t('agents.memberReplyMention') : t('agents.memberReplyAll')}
                    </button>
                    <div className="member-controls">
                      <IconButton icon="arrowUp" label={t('agents.moveUp')} testId={`team-member-up-${memName}`} disabled={disabled || saving || idx === 0} onClick={() => moveMember(idx, idx - 1)} />
                      <IconButton icon="arrowDown" label={t('agents.moveDown')} testId={`team-member-down-${memName}`} disabled={disabled || saving || idx === members.length - 1} onClick={() => moveMember(idx, idx + 1)} />
                      <IconButton icon="x" tone="danger" label={t('agents.removeMember')} testId={`team-member-remove-${memName}`} onClick={() => removeMember(idx)} />
                    </div>
                  </div>
                );
              })}
            </div>

            <Pager paged={membersPaged} testId="team-members-pager" />
            {availableRolesToAdd.length > 0 && <TeamMemberPicker roles={availableRolesToAdd} onAdd={addMember} />}
          </div>

          <div className="form-field">
            <label htmlFor="team-instr-input">{t('agents.instrLabel')}</label>
            <textarea
              id="team-instr-input"
              maxLength={TEAM_LIMITS.instructions}
              rows={3}
              value={instructions}
              onChange={(e) => setInstructions(e.target.value)}
              aria-invalid={lengths.instructions > TEAM_LIMITS.instructions}
            />
            <TooLong label={t('agents.instrLabel')} length={lengths.instructions} max={TEAM_LIMITS.instructions} testId="team-instructions-length-error" />
          </div>

          <div className="form-field switch-field">
            <Switch label={t('agents.membersOnlyDesc')} checked={membersOnly} onChange={setMembersOnly} testId="team-members-only-input" />
            <Switch label={t('agents.isolationDesc')} checked={isolation} onChange={setIsolation} testId="team-isolation-input" />
            {acpProblem && <span className="field-error" role="status" data-testid="team-acp-restrictions">{t(acpProblem)}</span>}
          </div>

          <KnowledgeField choice={knowledgeChoice} disabled={saving} testId="team-knowledge" />
        </div>

        <div className="dialog-foot">
          <button type="button" className="btn subtle" disabled={saving} onClick={onClose}>{t('dialog.cancel')}</button>
          <button
            type="button"
            className="btn primary"
            data-testid="team-save-btn"
            disabled={acpConflict || (!!idError && idError !== 'slugRequired') || (!!membersError && !tooFew) || saving || disabled}
            onClick={save}
          >
            {saving ? <span className="spinner" role="status" aria-label={t('tools.pending')} /> : t('agents.save')}
          </button>
        </div>
    </AgentDialog>
  );
}

// -------------------------------------------------------------------------------------------------
// TEAM TEMPLATE IMPORT DIALOG
// -------------------------------------------------------------------------------------------------

const TEMPLATE_LIMIT_BYTES = 256 * 1024;
/** Import preview: what will be created is good news, a name clash blocks the import. */
const statusTone = (status: string): BadgeTone => status === 'new' ? 'ok' : status === 'conflict' ? 'error' : 'neutral';

function TeamImportDialog({
  returnFocus,
  disabled,
  replies,
  onClose,
}: {
  returnFocus: HTMLElement | null;
  disabled: boolean;
  replies: AgentsReplyPayload[];
  onClose: () => void;
}) {
  const t = useT();
  const [text, setText] = useState('');
  const [scope, setScope] = useState<TeamScope>('project');
  const [preview, setPreview] = useState<TeamImportPreview | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [pending, setPending] = useState(false);
  const [importing, setImporting] = useState(false);
  const pendingIdRef = useRef<string | null>(null);
  const [action, setAction] = useState<'preview' | 'import'>('preview');

  useEffect(() => {
    if (!pendingIdRef.current) return;
    const rep = replies.find((r) => r.requestId === pendingIdRef.current);
    if (rep) {
      pendingIdRef.current = null;
      setPending(false);
      setImporting(false);
      if (rep.ok) {
        if (action === 'preview' && rep.preview) {
          setPreview(rep.preview);
          setError(null);
        } else if (action === 'import') {
          onClose();
        }
      } else {
        setError(rep.error || t('agents.saveFailed'));
      }
    }
  }, [replies, t, onClose, action]);

  useEffect(() => {
    if (!pending) return;
    const timer = window.setTimeout(() => { pendingIdRef.current = null; setPending(false); setImporting(false); setError(t('setup.noReply')); }, REPLY_TIMEOUT_MS);
    return () => window.clearTimeout(timer);
  }, [pending, t]);

  const pastedBytes = new TextEncoder().encode(text).length;
  const textError = !text.trim() ? t('agents.templateEmpty') : pastedBytes > TEMPLATE_LIMIT_BYTES ? t('agents.templateTooLarge') : null;

  const doPreview = () => {
    if (pending || textError || disabled) return;
    const requestId = newId();
    pendingIdRef.current = requestId;
    setAction('preview');
    setPending(true);
    setError(null);
    setPreview(null);
    if (!send('agents/command', { requestId, action: 'previewTeamImport', scope, text })) {
      pendingIdRef.current = null; setPending(false); setError(t('error.hostUnavailable'));
    }
  };

  const doImport = () => {
    if (pending || !preview || disabled) return;
    const requestId = newId();
    pendingIdRef.current = requestId;
    setAction('import');
    setPending(true);
    setImporting(true);
    setError(null);
    if (!send('agents/command', { requestId, action: 'importTeam', scope, text, previewHash: preview.hash })) {
      pendingIdRef.current = null; setPending(false); setImporting(false); setError(t('error.hostUnavailable'));
    }
  };

  // The host imports only a new team: an identical one that already exists is refused like a conflict.
  const blocked = !preview || preview.problems.length > 0 ||
    preview.team.status !== 'new' ||
    preview.roles.some((r) => r.status === 'conflict');

  return (
    <AgentDialog testId="team-import-dialog" labelledBy="team-import-title" returnFocus={returnFocus} onClose={() => { if (!pending) onClose(); }}>
      <div className="dialog-head">
        <h4 id="team-import-title">{t('agents.importTitle')}</h4>
      </div>
      {error && <div className="dialog-error" role="alert"><Icon name="error" size={12} /><span>{revealControls(error)}</span></div>}
      <div className="dialog-form">
        <div className="form-field">
          <label htmlFor="team-import-text">{t('agents.templatePasteHint')}</label>
          <textarea id="team-import-text" data-testid="team-import-text" rows={8} value={text} onChange={(e) => { setText(e.target.value); setPreview(null); }} />
          {textError && text.trim() && <span className="field-error" role="alert" data-testid="team-import-text-error">{textError}</span>}
        </div>
        <div className="form-field" role="group" aria-labelledby="team-import-scope-label">
          <label id="team-import-scope-label">{t('agents.templateScope')}</label>
          <ScopeChoice t={t} label={t('agents.templateScope')} value={scope} onChange={next => { setScope(next); setPreview(null); }} testId="team-import-scope" />
        </div>
        {preview && (
          <div className="form-field template-preview" data-testid="team-import-preview-result">
            <DataTable columns="auto minmax(0, 1fr) auto" label={t('agents.templatePreview')} head={['', t('ui.col.name'), t('ui.col.status')]}>
              <Row testId={`team-import-team-${preview.team.status}`}>
                <Cell><Icon name="users" size={13} /></Cell>
                <Cell><strong>{revealControls(preview.team.title)}</strong> <span className="ui-mono ui-muted">{revealControls(preview.team.id)}</span></Cell>
                <Cell><Badge tone={statusTone(preview.team.status)}>{t(`agents.status.${preview.team.status}`)}</Badge></Cell>
              </Row>
              {preview.roles.map((r) => (
                <Row key={r.name} testId={`team-import-role-${r.name}-${r.status}`}>
                  <Cell><Icon name="user" size={13} /></Cell>
                  <Cell>{revealControls(r.title || r.name)} <span className="ui-mono ui-muted">{revealControls(r.name)}</span></Cell>
                  <Cell><Badge tone={statusTone(r.status)}>{t(`agents.status.${r.status}`)}</Badge></Cell>
                </Row>
              ))}
            </DataTable>
            {preview.problems.length > 0 && (
              <div className="field-error" role="alert" data-testid="team-import-problems">
                {preview.problems.map((p, i) => <p key={i}>{revealControls(p)}</p>)}
              </div>
            )}
            {blocked && <span className="field-error" role="alert" data-testid="team-import-blocked">{t('agents.importBlocked')}</span>}
          </div>
        )}
      </div>
      <div className="dialog-foot">
        <button type="button" className="btn subtle" disabled={pending} onClick={onClose}>{t('dialog.cancel')}</button>
        <button type="button" className="btn subtle" data-testid="team-import-preview" disabled={pending || !!textError || disabled} onClick={doPreview}>{t('agents.templatePreview')}</button>
        <button type="button" className="btn primary" data-testid="team-import-confirm" disabled={pending || blocked || disabled} onClick={doImport}>
          {importing ? <span className="spinner" role="status" aria-label={t('tools.pending')} /> : t('agents.templateImport')}
        </button>
      </div>
    </AgentDialog>
  );
}
