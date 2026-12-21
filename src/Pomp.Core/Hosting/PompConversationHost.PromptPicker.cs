using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed class PromptAgentOption
    {
        public PromptAgentOption(string kind, string id, string title)
        {
            Kind = kind;
            Id = id;
            Title = title;
        }

        public string Kind { get; }
        public string Id { get; }
        public string Title { get; }
    }

    public sealed class PromptSessionOption
    {
        public PromptSessionOption(string? sessionId, string title, bool isNew = false, bool isCurrent = false, bool isOpen = false)
        {
            SessionId = sessionId;
            Title = title;
            IsNew = isNew;
            IsCurrent = isCurrent;
            IsOpen = isOpen;
        }

        public string? SessionId { get; }
        public string Title { get; }
        public bool IsNew { get; }
        public bool IsCurrent { get; }
        public bool IsOpen { get; }
    }

    public sealed class PromptTargetCatalog
    {
        public PromptTargetCatalog(IReadOnlyList<PromptAgentOption> agents,
            IReadOnlyDictionary<string, IReadOnlyList<PromptSessionOption>> sessionsByAgentKey,
            string? activeAgentKey, string? activeSessionId)
        {
            Agents = agents;
            SessionsByAgentKey = sessionsByAgentKey;
            ActiveAgentKey = activeAgentKey;
            ActiveSessionId = activeSessionId;
        }

        public IReadOnlyList<PromptAgentOption> Agents { get; }
        public IReadOnlyDictionary<string, IReadOnlyList<PromptSessionOption>> SessionsByAgentKey { get; }
        public string? ActiveAgentKey { get; }
        public string? ActiveSessionId { get; }
        public static string AgentKey(string kind, string id) => kind + "\n" + id;
    }

    public sealed partial class PompConversationHost
    {
        private static string PromptTitle(string? title, string fallback) =>
            string.IsNullOrWhiteSpace(title) ? fallback : Regex.Replace(title!.Trim(), @"\s+", " ");

        // Before chat startup the child has no workspace. Match ListEditorSendTargets without starting it.
        private static List<PromptAgentOption> PromptAgents(AgentRoster roster, IReadOnlyList<AgentRole> roles)
        {
            var agents = new List<PromptAgentOption>();
            var usable = new HashSet<string>(StringComparer.Ordinal);
            foreach (var role in roles)
            {
                if (role.Shadowed || !string.IsNullOrEmpty(role.Error) || !AgentRoster.IsValidName(role.Name)) continue;
                usable.Add(role.Name);
                agents.Add(new PromptAgentOption("agent", role.Name, PromptTitle(role.Title, role.Name)));
            }
            foreach (var team in roster.ListTeams(roles))
            {
                if (team.Shadowed || !string.IsNullOrEmpty(team.Error) || team.Missing.Count != 0 || string.IsNullOrEmpty(team.Id)) continue;
                if (team.Members.Count < 2 || !team.Members.All(usable.Contains) || team.Members.Distinct(StringComparer.Ordinal).Count() != team.Members.Count) continue;
                agents.Add(new PromptAgentOption("team", team.Id, PromptTitle(team.Title, team.Id)));
            }
            agents.Sort((a, b) => a.Kind == b.Kind ? NameOrder.Compare(a.Title, b.Title) : string.CompareOrdinal(a.Kind, b.Kind));
            return agents;
        }

        /// <summary>Snapshot for the editor prompt. No engine startup, tab commands or provider requests.</summary>
        public PromptTargetCatalog GetPromptTargetCatalog(string? workspaceRoot = null)
        {
            PompSession active; string root;
            lock (_gate) { active = _active; root = _root; }
            var childRoot = active.ConversationRoot;
            if (root.Length == 0) root = !string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot) ? workspaceRoot! : childRoot;
            var activeId = active.ConversationId;
            var rows = _tabs.Read(root).Conversations;
            var byId = rows.ToDictionary(row => row.SessionId, StringComparer.Ordinal);
            var partner = activeId != null && byId.TryGetValue(activeId, out var row) && row.Partner.Kind != "main"
                ? row.Partner : active.ConversationPartner;
            if (partner.Kind == "main") partner = InitialPartner(root);

            IReadOnlyList<AgentRole>? roles = null;
            List<PromptAgentOption> agents;
            if (SameRoot(root, childRoot))
                agents = active.ListEditorSendTargets(0).Select(t => new PromptAgentOption(t.Kind, t.Id, PromptTitle(t.Title, t.Id))).ToList();
            else
            {
                var roster = new AgentRoster(root, _options.UserHome, _options.UserTeamsDirectory);
                roles = roster.ListRoles();
                agents = PromptAgents(roster, roles);
            }
            var selected = partner == null ? null : agents.FirstOrDefault(a => a.Kind == partner.Kind && a.Id == partner.Id);
            if (selected == null && activeId != null && partner?.Id is string partnerId && new WorkspacePartners(root, _options).Available(partner))
            {
                selected = new PromptAgentOption(partner.Kind, partnerId, partnerId);
                agents.Add(selected);
            }
            selected ??= agents.FirstOrDefault();
            var activeKey = selected == null ? null : PromptTargetCatalog.AgentKey(selected.Kind, selected.Id);

            var activeTitle = active.ConversationTitle;
            var titles = new Dictionary<string, string>(StringComparer.Ordinal);
            var history = new List<ConversationTabStore.Entry>();
            if (root.Length != 0)
            {
                try
                {
                    var store = new RecentSessionStore(_environment.DataDirectory, root);
                    var entries = (JArray)store.List(active.ConversationFile, activeId, activeTitle)["entries"]!;
                    foreach (var entry in entries)
                    {
                        if ((string?)entry["sessionId"] is not string id || !byId.TryGetValue(id, out var saved) || titles.ContainsKey(id)) continue;
                        titles.Add(id, (string?)entry["title"] ?? "");
                        if (!saved.Open && !PompSession.IsAcpId(id)) history.Add(saved);
                    }
                }
                catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
                {
                    _logger.Warn("Could not list recent conversations for the editor prompt: " + ex.Message);
                }
            }
            // ACP has no native journals. Use only locally known sessions; never query a running ACP client here.
            if (rows.Any(r => PompSession.IsAcpId(r.SessionId)))
            {
                var meta = _tabs.ReadAcpMeta(root);
                for (var i = rows.Count - 1; i >= 0; i--)
                {
                    var saved = rows[i];
                    if (!PompSession.IsAcpId(saved.SessionId) || meta.Hidden.Contains(saved.SessionId)) continue;
                    if (meta.Titles.TryGetValue(saved.SessionId, out var title)) titles[saved.SessionId] = title;
                    if (!saved.Open) history.Add(saved);
                }
            }

            var open = rows.Where(r => r.Open).ToList();
            var background = new List<(string? Id, ConversationPartnerPayload Partner, string? Title)>();
            lock (_gate)
            {
                foreach (var pair in _background)
                    if (SameRoot(pair.Value.Root, root))
                        background.Add((pair.Key.ConversationId ?? pair.Key.JournalOwner.Id, pair.Value.Partner, pair.Key.ConversationTitle ?? pair.Value.KnownTitle));
            }
            var savedByPartner = history.ToLookup(r => (r.Partner.Kind, r.Partner.Id));
            var sessions = new Dictionary<string, IReadOnlyList<PromptSessionOption>>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var agent in agents)
            {
                var key = PromptTargetCatalog.AgentKey(agent.Kind, agent.Id);
                var target = new ConversationPartnerPayload { Kind = agent.Kind, Id = agent.Id };
                var options = new List<PromptSessionOption>();
                sessions.Add(key, options);
                seen.Clear();
                void Add(string? id, string? title, bool current = false, bool isOpen = true)
                {
                    if (string.IsNullOrEmpty(id) || !seen.Add(id!)) return;
                    if (string.IsNullOrWhiteSpace(title)) titles.TryGetValue(id!, out title);
                    var fallback = current ? PompLanguage.Pick("현재 대화", "Current conversation") : id!.Substring(0, Math.Min(12, id.Length));
                    options.Add(new PromptSessionOption(id, PromptTitle(title, fallback), isCurrent: current, isOpen: isOpen));
                }

                if (SamePartner(target, partner)) Add(activeId, activeTitle, current: true);
                foreach (var tab in open)
                    if (tab.SessionId != activeId && SamePartner(target, tab.Partner)) Add(tab.SessionId, Find(root, tab.SessionId)?.ConversationTitle);
                foreach (var live in background)
                    if (SamePartner(target, live.Partner)) Add(live.Id, live.Title);

                var savedRows = savedByPartner[(agent.Kind, agent.Id)];
                if (savedRows.Any())
                {
                    // Same selector as UsesAcpRole, with one roster read for all agents rather than one per history group.
                    roles ??= new AgentRoster(root, _options.UserHome, _options.UserTeamsDirectory).ListRoles();
                    var acp = agent.Kind == "agent" && AgentRoster.IsAntigravitySelector(roles.FirstOrDefault(r => !r.Shadowed && r.Name == agent.Id)?.Model);
                    var limit = options.Count + 20;
                    foreach (var saved in savedRows)
                    {
                        if (PompSession.IsAcpId(saved.SessionId) != acp) continue;
                        Add(saved.SessionId, null, isOpen: false);
                        if (options.Count == limit) break;
                    }
                }
                options.Add(new PromptSessionOption(null, PompLanguage.Pick("새 대화", "New conversation"), isNew: true));
            }
            return new PromptTargetCatalog(agents, sessions, activeKey, activeId);
        }

        public async Task<PompSession> SelectPromptSessionAsync(string partnerKind, string partnerId, string? sessionId, bool startNew, CancellationToken token)
        {
            await EnsureStartedAsync(token).ConfigureAwait(false);
            PompSession? selected = null;
            ExceptionDispatchInfo? failure = null;
            await _tabCommands.Enqueue(async () =>
            {
                // SerialQueue normally logs and swallows UI command failures. The editor must not send on failure.
                try
                {
                    token.ThrowIfCancellationRequested();
                    var partner = new ConversationPartnerPayload { Kind = partnerKind, Id = partnerId };
                    if (partnerKind is not ("agent" or "team") || string.IsNullOrWhiteSpace(partnerId))
                        throw new ArgumentException(PompLanguage.Pick("대화 상대가 올바르지 않아요.", "The conversation partner is invalid."));
                    var current = ActiveSession;
                    // Startup can report a temporary id while the selected journal is being restored.
                    await current.WaitForConversationAsync(token).ConfigureAwait(false);
                    var currentId = current.ConversationId;
                    var root = SelectedRoot(current, currentId);
                    if (!SameRoot(root, await WorkspaceRootAsync(token).ConfigureAwait(false)))
                        throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 바뀌었어요.", "Workspace changed."));
                    current.CheckConversationPartner(partner);
                    var currentPartner = _tabs.Get(root, currentId);
                    if (currentPartner.Kind == "main") currentPartner = current.ConversationPartner;
                    if (currentPartner.Kind == "main") currentPartner = RequireDefaultPartner(root);
                    var same = SamePartner(currentPartner, partner);
                    if (!startNew && same && (string.IsNullOrEmpty(sessionId) || currentId == sessionId))
                    {
                        selected = current;
                        return;
                    }
                    token.ThrowIfCancellationRequested();
                    if (startNew)
                    {
                        var model = current.AcpModelId;
                        var acp = model != null && PompSession.InheritAcp(root, _options, partner);
                        if (same && !acp && !current.IsAcp && !current.IsConversationChangeBusy &&
                            !(partner.Kind == "agent" && PompSession.UsesAcpRole(root, _options, partner.Id)) &&
                            await current.TryChangeIdleConversationAsync(null).ConfigureAwait(false))
                        {
                            // A handled /new can still have been cancelled or refused by the engine.
                            if (current.ConversationId == currentId)
                                throw new InvalidOperationException(PompLanguage.Pick("새 대화를 시작하지 못했어요.", "The new conversation did not start."));
                        }
                        else
                        {
                            var owner = same ? current : _tabs.OpenSession(root, partner) is string openId ? Find(root, openId) : null;
                            await ReplacePromptSlotAsync(root, partner, current, owner, acpModel: acp ? model : null).ConfigureAwait(false);
                        }
                    }
                    else if (string.IsNullOrEmpty(sessionId))
                    {
                        var id = _tabs.OpenSession(root, partner) ?? MostRecent(root, partner);
                        var model = current.AcpModelId;
                        var acp = id == null && model != null && PompSession.InheritAcp(root, _options, partner);
                        await ActivateAsync(root, id, partner, null, acp: acp, modelId: acp ? model : null).ConfigureAwait(false);
                    }
                    else
                    {
                        await OpenPromptSessionAsync(root, partner, sessionId!, current, currentPartner).ConfigureAwait(false);
                    }
                    selected = ActiveSession;
                    await selected.WaitForConversationAsync(token).ConfigureAwait(false);
                    if (!startNew && !string.IsNullOrEmpty(sessionId) && selected.ConversationId != sessionId)
                        throw new InvalidOperationException(PompLanguage.Pick("요청한 대화를 복원하지 못했어요.", "The requested conversation was not restored."));
                }
                catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            }).ConfigureAwait(false);
            failure?.Throw();
            token.ThrowIfCancellationRequested();
            return selected!;
        }

        private async Task OpenPromptSessionAsync(string root, ConversationPartnerPayload partner, string id,
            PompSession current, ConversationPartnerPayload currentPartner)
        {
            var live = Find(root, id);
            var rows = _tabs.Read(root).Conversations;
            var row = rows.FirstOrDefault(r => r.SessionId == id);
            if (live != null && live.IsHiddenBackground)
            {
                if (!SamePartner(BackgroundPartner(live), partner))
                    throw new InvalidOperationException(PompLanguage.Pick("선택한 대화의 상대가 바뀌었어요.", "The selected conversation's partner changed."));
                await ActivateHiddenBackgroundAsync(root, live, partner, current, currentPartner, null).ConfigureAwait(false);
                return;
            }
            if (row == null || !SamePartner(row.Partner, partner))
                throw new InvalidOperationException(PompLanguage.Pick("선택한 대화의 상대가 바뀌었어요.", "The selected conversation's partner changed."));
            if (live != null && row.Open)
            {
                await ActivateAsync(root, id, partner, null, existing: live, openTab: true, requireOpenRow: true).ConfigureAwait(false);
                return;
            }

            var acp = PompSession.IsAcpId(id);
            if (!row.Open && (acp != (partner.Kind == "agent" && PompSession.UsesAcpRole(root, _options, partner.Id)) ||
                (acp && _tabs.ReadAcpMeta(root).Hidden.Contains(id))))
                throw new InvalidOperationException(PompLanguage.Pick("이 대화를 다시 열 수 없어요.", "This conversation cannot be reopened."));
            string? file = null;
            if (!acp)
            {
                // OpenChildAsync treats a missing journal as a new conversation. Never silently redirect an explicit selection.
                file = new RecentSessionStore(_environment.DataDirectory, root).FindConversationFile(id)
                    ?? throw new InvalidOperationException(PompLanguage.Pick("저장된 대화를 찾을 수 없어요.", "The saved conversation was not found."));
                lock (_gate)
                    if (_channels.Keys.Any(s => !ReferenceEquals(s, live) && string.Equals(s.ConversationFile, file, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException(PompLanguage.Pick("선택한 대화와 파일의 세션 ID가 달라요.", "The selected conversation and the file have different session IDs."));
            }
            if (row.Open)
            {
                await ActivateAsync(root, id, partner, null, slot: row.Slot, file: file, openTab: true).ConfigureAwait(false);
                return;
            }
            var owner = current;
            if (!SamePartner(currentPartner, partner))
            {
                var slot = row.Slot == null ? null : rows.FirstOrDefault(r => r.Open && r.Slot == row.Slot && SamePartner(r.Partner, partner));
                var ownerId = slot?.SessionId ?? _tabs.OpenSession(root, partner);
                owner = ownerId == null ? null : Find(root, ownerId);
            }
            await ReplacePromptSlotAsync(root, partner, current, owner, id, file, live).ConfigureAwait(false);
        }

        private Task ReplacePromptSlotAsync(string root, ConversationPartnerPayload partner, PompSession current,
            PompSession? owner, string? id = null, string? file = null, PompSession? live = null, string? acpModel = null)
        {
            var busy = owner != null && owner.IsConversationChangeBusy;
            if (busy) EnsureBackgroundCapacity(root);
            // closeSessionId alone disposes the previous active child. For another partner, dispose only its displaced owner.
            return ActivateAsync(root, id, partner, null, existing: live, slot: owner?.ConversationSlot, file: file, replaceSlot: true,
                closeSessionId: busy ? null : owner?.ConversationId,
                disposeReplaced: !busy && !ReferenceEquals(owner, current) ? owner : null,
                demoteToBackground: busy ? owner : null, demotePartner: busy ? partner : null,
                acp: acpModel != null, modelId: acpModel);
        }
    }
}
