using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Pomp.Diagnostics;

namespace Pomp.Features.RemoteChannels
{
    // Inbound messages (docs/remote-channels.md "메시지 처리"): dedupe, auth, pairing, stale messages, prompt answers, commands, limits,
    // attachments, routing and delivery. One message at a time per connector (Runtime.Inbound).
    public sealed partial class RemoteChannelHub
    {
        internal const int MaxAttachments = 5;
        internal const long MaxAttachmentBytes = 20L * 1024 * 1024;
        private static readonly TimeSpan HintInterval = TimeSpan.FromHours(24);
        internal const int MaxHinted = 1000;
        private static readonly Regex CommandPattern = new Regex(@"^[/!]([A-Za-z]+)(?:@\S+)?(?:\s+([\s\S]*))?$", RegexOptions.CultureInvariant);
        private static readonly string[] KnownCommands = { "help", "start", "pair", "new", "sessions", "agent", "team", "main", "stop", "resume", "status", "model" };
        private static readonly TimeSpan ModelsTimeout = TimeSpan.FromSeconds(15);

        private sealed class ParsedCommand
        {
            public ParsedCommand(string name, string argument, string prefix)
            {
                Name = name;
                Argument = argument;
                Prefix = prefix;
            }

            public string Name { get; }
            public string Argument { get; }
            public string Prefix { get; }
        }

        /// <summary>A "/" or "!" command (both are always accepted); replies name commands with the messenger's own prefix.</summary>
        private static ParsedCommand? ParseCommand(string text, string prefix)
        {
            var match = CommandPattern.Match(text);
            if (!match.Success) return null;
            return new ParsedCommand(match.Groups[1].Value.ToLowerInvariant(), match.Groups[2].Value.Trim(), prefix);
        }

        /// <summary>What users of this messenger type before commands: the type's <see cref="ChannelTypeInfo.CommandPrefix"/> ("!" on Slack and Mattermost).</summary>
        private string Prefix(RemoteConnector connector)
        {
            var prefix = _registry.Find(connector.Type)?.Info.CommandPrefix;
            return string.IsNullOrEmpty(prefix) ? "/" : prefix!;
        }

        private async Task ProcessInboundAsync(Runtime rt, ChannelInbound m)
        {
            RemoteConnector connector;
            lock (_gate)
            {
                if (!rt.Leased || _disposed) return;
                connector = rt.Config;
            }
            if (!Remember(rt, m)) return;
            var isAction = m.Kind == ChannelInboundKind.Action;
            var text = (m.Text ?? "").Trim();
            var command = isAction ? null : ParseCommand(text, Prefix(connector));
            if (!isAction && !m.Direct && !m.Addressed) return; // Shared rooms: only what is meant for the bot.

            if (command?.Name == "pair")
            {
                await PairAsync(rt, m, command).ConfigureAwait(false);
                return;
            }
            if (!IsAllowed(connector, m))
            {
                await DenyAsync(rt, connector, m, text, isAction).ConfigureAwait(false);
                return;
            }
            if (isAction)
            {
                await HandleActionAsync(rt, m).ConfigureAwait(false);
                return;
            }
            if (IsStale(connector, m))
            {
                NoteStale(rt, m, text);
                return;
            }
            if (command == null && FindPendingPrompt(rt, m) is PendingPrompt pending)
            {
                await AnswerByTextAsync(rt, m, pending, text).ConfigureAwait(false);
                return;
            }
            if (command != null)
            {
                await RunCommandAsync(rt, connector, m, command).ConfigureAwait(false);
                return;
            }
            await DeliverAsync(rt, connector, m, text).ConfigureAwait(false);
        }

        /// <summary>False when the same message (or the same button press) was already handled.</summary>
        private static bool Remember(Runtime rt, ChannelInbound m)
        {
            if (string.IsNullOrEmpty(m.MessageId)) return true;
            var key = m.RoomId + "\n" + m.MessageId + "\n" + m.Kind + "\n" + (m.ActionId ?? "") + "\n" + (m.Kind == ChannelInboundKind.Action ? m.UserId : "");
            if (!rt.Seen.Add(key)) return false;
            rt.SeenOrder.Enqueue(key);
            while (rt.SeenOrder.Count > 512) rt.Seen.Remove(rt.SeenOrder.Dequeue());
            return true;
        }

        private static bool IsAllowed(RemoteConnector connector, ChannelInbound m)
        {
            var user = connector.Users.Any(u => u.Id == m.UserId);
            if (m.Direct) return connector.AllowDirect && user;
            return connector.AllowRooms && user && connector.Rooms.Any(r => r.Id == m.RoomId);
        }

        private async Task DenyAsync(Runtime rt, RemoteConnector connector, ChannelInbound m, string text, bool isAction)
        {
            AddActivity(new RemoteActivityEntry { Connector = rt.Id, Level = "warn", Kind = RemoteActivityKind.Denied, User = Sender(m), Room = Place(m), Text = isAction ? RemoteChannelTexts.ActivityButton : text });
            if (!m.Direct || isAction || connector.Users.Any(u => u.Id == m.UserId)) return; // Rooms stay silent.
            var now = _clock();
            if (rt.Hinted.TryGetValue(m.UserId, out var last) && now - last < HintInterval) return;
            RememberHint(rt.Hinted, m.UserId, now);
            await ReplyAsync(rt, m, RemoteChannelTexts.PairingHint(Prefix(connector))).ConfigureAwait(false);
        }

        /// <summary>Notes a pairing hint; forgets hints older than a day and keeps at most <see cref="MaxHinted"/> (oldest dropped).</summary>
        internal static void RememberHint(Dictionary<string, DateTimeOffset> hinted, string userId, DateTimeOffset now)
        {
            foreach (var expired in hinted.Where(pair => now - pair.Value >= HintInterval).Select(pair => pair.Key).ToList()) hinted.Remove(expired);
            if (!hinted.ContainsKey(userId) && hinted.Count >= MaxHinted)
                foreach (var oldest in hinted.OrderBy(pair => pair.Value).Take(hinted.Count - MaxHinted + 1).Select(pair => pair.Key).ToList()) hinted.Remove(oldest);
            hinted[userId] = now;
        }

        private static string PairHash(string connectorId, string code) => RemoteJson.Sha256(connectorId + ":" + code);

        private async Task PairAsync(Runtime rt, ChannelInbound m, ParsedCommand command)
        {
            var code = new string(command.Argument.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
            var now = _clock();
            var outcome = "";
            const string Ignore = "\u0000ignore";
            string? error;
            List<RemoteConnector> result;
            try
            {
                error = _store.Mutate(list =>
                {
                    var connector = list.FirstOrDefault(c => c.Id == rt.Id);
                    if (connector?.Pairing == null || connector.Pairing.ExpiresAt <= now) return Ignore;
                    if (code.Length == 8 && PairHash(connector.Id, code) == connector.Pairing.Hash)
                    {
                        var user = connector.Users.FirstOrDefault(u => u.Id == m.UserId);
                        if (user == null) connector.Users.Add(new RemoteConnectorUser { Id = m.UserId, Name = m.UserName, PairedAt = now });
                        else user.Name = m.UserName ?? user.Name;
                        if (!m.Direct && !connector.Rooms.Any(r => r.Id == m.RoomId))
                            connector.Rooms.Add(new RemoteConnectorRoom { Id = m.RoomId, Name = m.RoomName, AddedAt = now });
                        connector.Pairing = null;
                        outcome = "ok";
                        return null;
                    }
                    // Any other code, an empty one included, spends one of the 5 tries: no reply tells for free whether pairing is open.
                    connector.Pairing.Tries++;
                    outcome = "wrong";
                    if (connector.Pairing.Tries >= 5)
                    {
                        connector.Pairing = null;
                        outcome = "exhausted";
                    }
                    return null;
                }, out result);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _logger.Warn("Remote channels: pairing not saved (" + ex.GetType().Name + ").");
                return;
            }
            if (error == null)
            {
                lock (_gate)
                {
                    _connectors = result;
                    if (result.FirstOrDefault(c => c.Id == rt.Id) is RemoteConnector updated) rt.Config = updated;
                    if (outcome != "wrong") _pairingCodes.Remove(rt.Id);
                }
            }
            switch (outcome)
            {
                case "ok":
                    AddActivity(new RemoteActivityEntry { Connector = rt.Id, Kind = RemoteActivityKind.Pair, User = Sender(m), Room = Place(m), Text = RemoteChannelTexts.ActivityPaired });
                    try { _host.Notify("info", RemoteChannelTexts.NotifyPaired(rt.Config.Name, Sender(m))); }
                    catch (Exception ex) { _logger.Debug("Remote channels: notify failed (" + ex.GetType().Name + ")."); }
                    await ReplyAsync(rt, m, RemoteChannelTexts.PairOk).ConfigureAwait(false);
                    break;
                case "wrong":
                    AddActivity(new RemoteActivityEntry { Connector = rt.Id, Level = "warn", Kind = RemoteActivityKind.Denied, User = Sender(m), Room = Place(m), Text = RemoteChannelTexts.ActivityWrongCode });
                    await ReplyAsync(rt, m, RemoteChannelTexts.PairWrong).ConfigureAwait(false);
                    break;
                case "exhausted":
                    AddActivity(new RemoteActivityEntry { Connector = rt.Id, Level = "warn", Kind = RemoteActivityKind.Denied, User = Sender(m), Room = Place(m), Text = RemoteChannelTexts.ActivityCodeDropped });
                    await ReplyAsync(rt, m, RemoteChannelTexts.PairExhausted).ConfigureAwait(false);
                    break;
            }
            SchedulePublish();
        }

        private bool IsStale(RemoteConnector connector, ChannelInbound m) =>
            connector.Limits.StaleMinutes > 0 && m.At != default && _clock() - m.At > TimeSpan.FromMinutes(connector.Limits.StaleMinutes);

        /// <summary>Counts a stale message; the room's summary goes out once the messages queued so far (the burst) are handled.</summary>
        private void NoteStale(Runtime rt, ChannelInbound m, string text)
        {
            var key = m.RoomId + "\n" + (m.ThreadId ?? "");
            AddActivity(new RemoteActivityEntry { Connector = rt.Id, Kind = RemoteActivityKind.Stale, User = Sender(m), Room = Place(m), Text = text });
            if (rt.StaleRooms.TryGetValue(key, out var count))
            {
                rt.StaleRooms[key] = count + 1;
                return;
            }
            rt.StaleRooms[key] = 1;
            var room = m.RoomId;
            var thread = m.ThreadId;
            rt.Inbound.Enqueue(async () =>
            {
                if (!rt.StaleRooms.TryGetValue(key, out var total)) return;
                rt.StaleRooms.Remove(key);
                await SendAsync(rt, room, thread, RemoteChannelTexts.Stale(total), null).ConfigureAwait(false);
            });
        }

        // Commands (docs/remote-channels.md "메신저 명령")

        private async Task RunCommandAsync(Runtime rt, RemoteConnector connector, ChannelInbound m, ParsedCommand command)
        {
            AddActivity(new RemoteActivityEntry { Connector = rt.Id, Kind = RemoteActivityKind.Command, User = Sender(m), Room = Place(m), Text = (m.Text ?? "").Trim() });
            var p = command.Prefix;
            if (!KnownCommands.Contains(command.Name))
            {
                await ReplyAsync(rt, m, RemoteChannelTexts.UnknownCommand(p)).ConfigureAwait(false);
                return;
            }
            if (command.Name == "help" || command.Name == "start")
            {
                await ReplyAsync(rt, m, RemoteChannelTexts.Help(p)).ConfigureAwait(false);
                return;
            }
            var root = _host.WorkspaceRoot;
            if (string.IsNullOrEmpty(root))
            {
                await ReplyAsync(rt, m, RemoteChannelTexts.NoWorkspace).ConfigureAwait(false);
                return;
            }
            string reply;
            try
            {
                reply = await CommandReplyAsync(rt, connector, m, command, root!).ConfigureAwait(false);
            }
            catch (RemoteChannelException ex)
            {
                reply = ex.Message;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException) && !(ex is OperationCanceledException))
            {
                _logger.Warn("Remote channels: command " + command.Name + " failed (" + ex.GetType().Name + ").");
                reply = RemoteChannelTexts.CommandFailed;
            }
            await ReplyAsync(rt, m, reply).ConfigureAwait(false);
        }

        private async Task<string> CommandReplyAsync(Runtime rt, RemoteConnector connector, ChannelInbound m, ParsedCommand command, string root)
        {
            var p = command.Prefix;
            var key = SessionKey(connector, m);
            var map = RemoteSessionMap.LoadForEdit(RemoteSessionMap.PathFor(_folder, connector.Id, root));
            map.Entries.TryGetValue(key, out var entry);
            var target = ResolveTarget(connector, m, entry);
            // The conversation this room talks to now: none when the mapped one belongs to another partner (a /agent switch).
            var current = entry?.SessionId != null && entry.Target.SameAs(target) ? entry.SessionId : null;
            switch (command.Name)
            {
                case "new":
                {
                    if (entry != null && entry.SessionId != null)
                    {
                        entry.SessionId = null;
                        entry.Title = null;
                        entry.UpdatedAt = _clock();
                        map.Save();
                        UpdateMarks();
                    }
                    return RemoteChannelTexts.NewConversation(TargetTitle(root, target));
                }
                case "sessions":
                {
                    var sessions = _host.RecentSessions(root, target, 10);
                    if (command.Argument.Length == 0)
                    {
                        if (sessions.Count == 0) return RemoteChannelTexts.NoSessions;
                        var list = new StringBuilder();
                        for (var i = 0; i < sessions.Count; i++)
                        {
                            var s = sessions[i];
                            list.Append(i + 1).Append(". ").Append(string.IsNullOrWhiteSpace(s.Title) ? s.SessionId : s.Title);
                            if (s.Modified.HasValue) list.Append(" · ").Append(TimeZoneInfo.ConvertTime(s.Modified.Value, TimeZoneInfo.Local).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture));
                            if (entry?.SessionId == s.SessionId) list.Append(" ←");
                            list.Append('\n');
                        }
                        return list.Append(RemoteChannelTexts.SessionsHint(p)).ToString();
                    }
                    if (!int.TryParse(command.Argument, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) || number < 1 || number > sessions.Count)
                        return RemoteChannelTexts.SessionNumberInvalid;
                    var chosen = sessions[number - 1];
                    entry ??= new RemoteSessionEntry();
                    map.Entries[key] = entry;
                    entry.SessionId = chosen.SessionId;
                    entry.Target = target.Clone();
                    entry.Title = chosen.Title;
                    entry.UpdatedAt = _clock();
                    map.Save();
                    UpdateMarks();
                    return RemoteChannelTexts.SessionSwitched(string.IsNullOrWhiteSpace(chosen.Title) ? chosen.SessionId : chosen.Title!);
                }
                case "agent":
                case "team":
                {
                    var team = command.Name == "team";
                    var kind = team ? RemoteTargetKind.Team : RemoteTargetKind.Agent;
                    var targets = _host.Targets(root).Where(t => t.Target.Kind == kind).ToList();
                    if (command.Argument.Length == 0)
                    {
                        if (targets.Count == 0) return RemoteChannelTexts.NoTargets(team);
                        var list = new StringBuilder();
                        foreach (var t in targets)
                        {
                            list.Append("• ").Append(t.Title);
                            if (!string.Equals(t.Title, t.Target.Id, StringComparison.OrdinalIgnoreCase)) list.Append(" (").Append(t.Target.Id).Append(')');
                            if (t.Target.SameAs(target)) list.Append(" ←");
                            list.Append('\n');
                        }
                        return list.Append(RemoteChannelTexts.TargetsHint(p, team)).ToString();
                    }
                    var name = command.Argument.TrimStart('@');
                    var found = targets.FirstOrDefault(t => string.Equals(t.Target.Id, name, StringComparison.OrdinalIgnoreCase))
                        ?? targets.FirstOrDefault(t => string.Equals(t.Title, name, StringComparison.OrdinalIgnoreCase));
                    if (found == null) return RemoteChannelTexts.TargetNotFound(name);
                    SetOverride(map, key, entry, found.Target);
                    return RemoteChannelTexts.TargetSet(found.Title);
                }
                case "main":
                    SetOverride(map, key, entry, new RemoteTarget { Kind = RemoteTargetKind.Main });
                    return RemoteChannelTexts.TargetSet("POMP");
                case "stop":
                {
                    if (current == null) return RemoteChannelTexts.NoConversation;
                    var stopped = await _host.StopAsync(root, current, _life.Token).ConfigureAwait(false);
                    return stopped ? RemoteChannelTexts.StopDone : RemoteChannelTexts.NothingRunning;
                }
                case "resume":
                {
                    if (current == null) return RemoteChannelTexts.NoConversation;
                    var resumed = await _host.ResumeAsync(root, current, _life.Token).ConfigureAwait(false);
                    return resumed ? RemoteChannelTexts.Resumed : RemoteChannelTexts.NothingPaused;
                }
                case "status":
                {
                    var status = current != null ? _host.Status(root, current) : null;
                    // A paused queue never hides a reply that is running or waiting for an answer: show both.
                    var live = status == null ? null
                        : status.Waiting ? RemoteChannelTexts.ProgressWaiting
                        : status.Running ? RemoteChannelTexts.ProgressRunning(status.Queued)
                        : null;
                    var paused = status?.Paused == true ? RemoteChannelTexts.ProgressPaused(p) : null;
                    var progress = live != null && paused != null ? live + " · " + paused : live ?? paused ?? RemoteChannelTexts.ProgressIdle;
                    RemoteUsage usage;
                    lock (_usageGate) usage = RemoteUsage.Load(UsagePath(connector.Id), _clock());
                    string state;
                    lock (_gate) state = rt.State;
                    var conversation = current == null ? null : status?.Title ?? entry?.Title;
                    return RemoteChannelTexts.StatusText(connector.Name + " · " + state, TargetTitle(root, target), conversation, status?.Model, progress, usage.Tokens, usage.Messages);
                }
                case "model":
                {
                    var status = current != null ? _host.Status(root, current) : null;
                    if (command.Argument.Length > 0 && (current == null || status == null)) return RemoteChannelTexts.NoConversation;
                    var models = await ModelsAsync(root).ConfigureAwait(false);
                    if (command.Argument.Length == 0)
                    {
                        var text = new StringBuilder(RemoteChannelTexts.ModelCurrent(status?.Model ?? "-"));
                        if (models.Count == 0) return text.Append('\n').Append(RemoteChannelTexts.ModelsUnavailable).ToString();
                        foreach (var model in models.Take(20)) text.Append("\n• ").Append(model);
                        return text.Append('\n').Append(RemoteChannelTexts.ModelHint(p)).ToString();
                    }
                    if (models.Count == 0) return RemoteChannelTexts.ModelsUnavailable;
                    var wanted = models.FirstOrDefault(model => string.Equals(model, command.Argument, StringComparison.OrdinalIgnoreCase));
                    if (wanted == null) return RemoteChannelTexts.ModelNotFound(command.Argument);
                    var error = await _host.SetModelAsync(root, current!, wanted, _life.Token).ConfigureAwait(false);
                    return error ?? RemoteChannelTexts.ModelSet(wanted);
                }
                default:
                    return RemoteChannelTexts.UnknownCommand(p);
            }
        }

        /// <summary>The engine's model list, waiting at most 15 s for it; empty when it is not there yet.</summary>
        private async Task<IReadOnlyList<string>> ModelsAsync(string root)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
            cts.CancelAfter(ModelsTimeout);
            try
            {
                return await _host.ModelsAsync(root, cts.Token).ConfigureAwait(false) ?? Array.Empty<string>();
            }
            catch (OperationCanceledException) when (!_life.IsCancellationRequested)
            {
                return Array.Empty<string>();
            }
        }

        /// <summary>
        /// Sets the room's own target. Another partner means another conversation: the mapped one is let go (the next message opens
        /// one), so /status, /model, /stop and /resume never act on the previous partner's conversation.
        /// </summary>
        private void SetOverride(RemoteSessionMap map, string key, RemoteSessionEntry? entry, RemoteTarget target)
        {
            if (entry == null)
            {
                entry = new RemoteSessionEntry { Target = target.Clone() };
                map.Entries[key] = entry;
            }
            var released = entry.SessionId != null && !entry.Target.SameAs(target);
            if (released)
            {
                entry.SessionId = null;
                entry.Title = null;
                entry.Target = target.Clone();
            }
            entry.Override = target.Clone();
            entry.UpdatedAt = _clock();
            map.Save();
            if (released) UpdateMarks();
        }

        // Routing (docs/remote-channels.md "라우팅과 대화 매핑")

        internal static string SessionKeyFor(string policy, string roomId, string? threadId)
        {
            if (policy == RemoteSessionPolicy.Shared) return "shared";
            if (policy == RemoteSessionPolicy.Thread && !string.IsNullOrEmpty(threadId)) return "thread:" + roomId + "/" + threadId;
            return "room:" + roomId;
        }

        private static string SessionKey(RemoteConnector connector, ChannelInbound m) => SessionKeyFor(connector.SessionPolicy, m.RoomId, m.ThreadId);

        private static RemoteRoute? MatchRoute(RemoteConnector connector, ChannelInbound m) =>
            (string.IsNullOrEmpty(m.ThreadId) ? null : connector.Routes.FirstOrDefault(r => r.Room == m.RoomId && r.Thread == m.ThreadId))
            ?? connector.Routes.FirstOrDefault(r => r.Room == m.RoomId && string.IsNullOrEmpty(r.Thread));

        private static RemoteTarget ResolveTarget(RemoteConnector connector, ChannelInbound m, RemoteSessionEntry? entry) =>
            (entry?.Override ?? MatchRoute(connector, m)?.Target ?? connector.DefaultTarget).Clone();

        private string TargetTitle(string? root, RemoteTarget target)
        {
            if (target.Kind == RemoteTargetKind.Main) return "POMP";
            if (!string.IsNullOrEmpty(root))
            {
                try
                {
                    var found = _host.Targets(root!).FirstOrDefault(t => t.Target.SameAs(target));
                    if (found != null && !string.IsNullOrWhiteSpace(found.Title)) return found.Title;
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    _logger.Debug("Remote channels: targets not read (" + ex.GetType().Name + ").");
                }
            }
            return target.Id ?? target.Kind;
        }

        private string UsagePath(string id) => Path.Combine(_folder, "usage", id + ".json");

        private async Task DeliverAsync(Runtime rt, RemoteConnector connector, ChannelInbound m, string text)
        {
            var root = _host.WorkspaceRoot;
            if (string.IsNullOrEmpty(root))
            {
                await ReplyAsync(rt, m, RemoteChannelTexts.NoWorkspace).ConfigureAwait(false);
                return;
            }
            if (text.Length == 0 && m.Files.Count == 0) return;

            var now = _clock();
            RemoteUsage usage;
            lock (_usageGate)
            {
                try { usage = RemoteUsage.Load(UsagePath(connector.Id), now); }
                catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
                {
                    _logger.Warn("Remote channels: usage not read (" + ex.GetType().Name + ").");
                    AddActivity(new RemoteActivityEntry { Connector = rt.Id, Level = "error", Kind = RemoteActivityKind.Message, User = Sender(m), Room = Place(m), Text = RemoteChannelTexts.DeliverFailed });
                    usage = null!;
                }
            }
            if (usage == null)
            {
                await ReplyAsync(rt, m, RemoteChannelTexts.DeliverFailed).ConfigureAwait(false);
                return;
            }
            string? limit = null;
            if (connector.Limits.MessagesPerHour > 0 && usage.Recent.Count >= connector.Limits.MessagesPerHour)
                limit = RemoteChannelTexts.LimitHour(connector.Limits.MessagesPerHour);
            else if (connector.Limits.TokensPerDay > 0 && usage.Tokens >= connector.Limits.TokensPerDay)
                limit = RemoteChannelTexts.LimitDay(connector.Limits.TokensPerDay);
            if (limit != null)
            {
                AddActivity(new RemoteActivityEntry { Connector = rt.Id, Level = "warn", Kind = RemoteActivityKind.Limit, User = Sender(m), Room = Place(m), Text = text });
                await ReplyAsync(rt, m, limit).ConfigureAwait(false);
                return;
            }

            var (attachments, skipped) = await DownloadAsync(connector, m).ConfigureAwait(false);
            if (skipped > 0) await ReplyAsync(rt, m, RemoteChannelTexts.AttachmentsSkipped(skipped)).ConfigureAwait(false);
            if (text.Length == 0 && attachments.Count == 0) return;

            var key = SessionKey(connector, m);
            RemoteSessionMap map;
            try { map = RemoteSessionMap.LoadForEdit(RemoteSessionMap.PathFor(_folder, connector.Id, root!)); }
            catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
            {
                _logger.Warn("Remote channels: session map not read (" + ex.GetType().Name + ").");
                AddActivity(new RemoteActivityEntry { Connector = rt.Id, Level = "error", Kind = RemoteActivityKind.Message, User = Sender(m), Room = Place(m), Text = RemoteChannelTexts.DeliverFailed });
                await ReplyAsync(rt, m, RemoteChannelTexts.DeliverFailed).ConfigureAwait(false);
                return;
            }
            map.Entries.TryGetValue(key, out var entry);
            var route = MatchRoute(connector, m);
            var target = ResolveTarget(connector, m, entry);
            var access = route?.Access ?? connector.Access;
            var sessionId = entry?.SessionId != null && entry.Target.SameAs(target) ? entry.SessionId : null;
            var title = connector.Name + " · " + (m.Direct ? Sender(m) : (string.IsNullOrWhiteSpace(m.RoomName) ? m.RoomId : m.RoomName!));
            var typeName = _registry.Find(connector.Type)?.Info.Name ?? connector.Type;
            var delivery = new RemoteDelivery
            {
                Id = "d-" + Guid.NewGuid().ToString("N"),
                Root = root!,
                SessionId = sessionId,
                Target = target,
                Title = title,
                ChannelType = connector.Type,
                ChannelLabel = connector.Name,
                Access = access,
                TokenBudget = TurnBudget(connector.Limits, usage.Tokens),
                Text = ContextLine(typeName, connector, m, access) + "\n\n" + (text.Length > 0 ? text : RemoteChannelTexts.EmptyMessage),
                Attachments = attachments,
            };
            var targetTitle = TargetTitle(root, target);
            var track = new DeliveryTrack(delivery.Id, rt, m, targetTitle, now, _logger) { Root = root!, Prefix = Prefix(connector) };
            _tracks[delivery.Id] = track;
            string deliveredTo;
            try
            {
                deliveredTo = await _host.DeliverAsync(delivery, _life.Token).ConfigureAwait(false);
            }
            catch (RemoteChannelException ex)
            {
                DropTrack(track);
                await ReplyAsync(rt, m, ex.Message).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (_life.IsCancellationRequested)
            {
                DropTrack(track);
                return;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                DropTrack(track);
                _logger.Warn("Remote channels: delivery failed (" + ex.GetType().Name + ").");
                await ReplyAsync(rt, m, RemoteChannelTexts.DeliverFailed).ConfigureAwait(false);
                return;
            }

            // The host took the message: whatever fails below, its updates must flow (Ready), or the room never hears back.
            try
            {
                lock (_usageGate)
                {
                    try
                    {
                        var current = RemoteUsage.Load(UsagePath(connector.Id), now);
                        current.Messages++;
                        current.Recent.Add(now);
                        current.LastAt = now;
                        current.Save(UsagePath(connector.Id));
                    }
                    catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
                    {
                        _logger.Warn("Remote channels: usage not saved (" + ex.GetType().Name + ").");
                    }
                }
                AddActivity(new RemoteActivityEntry { Connector = rt.Id, Kind = RemoteActivityKind.Message, User = Sender(m), Room = Place(m), Text = text.Length > 0 ? text : RemoteChannelTexts.EmptyMessage });

                var sameSession = entry != null && entry.SessionId == deliveredTo;
                entry ??= new RemoteSessionEntry();
                map.Entries[key] = entry;
                entry.Title = sameSession ? entry.Title ?? title : title;
                entry.SessionId = deliveredTo;
                entry.Target = target.Clone();
                entry.UpdatedAt = now;
                try
                {
                    map.Save();
                }
                catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
                {
                    _logger.Warn("Remote channels: conversation mapping not saved (" + ex.GetType().Name + ").");
                }
                UpdateMarks();

                track.SessionId = deliveredTo;
                track.LastStatusText = RemoteChannelTexts.Received(targetTitle);
                track.StatusMessageId = await SendAsync(rt, m.RoomId, m.ThreadId, track.LastStatusText, m.MessageId).ConfigureAwait(false);
                track.LastEditAt = _clock();
            }
            finally
            {
                track.Ready.TrySetResult(true);
            }
        }

        /// <summary>
        /// One turn's token budget: the per-message limit, capped by what is left of today's limit, so a single turn cannot run past the
        /// daily limit; null when neither applies.
        /// </summary>
        internal static long? TurnBudget(RemoteLimits limits, long usedToday)
        {
            long? budget = limits.TokensPerMessage > 0 ? limits.TokensPerMessage : (long?)null;
            if (limits.TokensPerDay > 0)
            {
                var left = Math.Max(1, limits.TokensPerDay - usedToday);
                budget = budget.HasValue ? Math.Min(budget.Value, left) : left;
            }
            return budget;
        }

        /// <summary>The one English line in front of the user's text: who wrote from where, and how to answer.</summary>
        private static string ContextLine(string typeName, RemoteConnector connector, ChannelInbound m, string access)
        {
            string Clean(string value) => value.Replace('\r', ' ').Replace('\n', ' ').Replace('"', '\'').Trim();
            var line = new StringBuilder("[Remote message via ").Append(Clean(typeName))
                .Append(" (\"").Append(Clean(connector.Name)).Append("\") from ").Append(Clean(Sender(m)))
                .Append(m.Direct ? ", direct message" : ", room \"" + Clean(string.IsNullOrWhiteSpace(m.RoomName) ? m.RoomId : m.RoomName!) + "\"")
                .Append(". Answers are relayed to the messenger: be concise.");
            if (access == RemoteAccess.ReadOnly) line.Append(" Read-only: do not change files or run commands.");
            return line.Append(']').ToString();
        }

        private static string Sender(ChannelInbound m) => string.IsNullOrWhiteSpace(m.UserName) ? m.UserId : m.UserName!;

        private static string Place(ChannelInbound m) => m.Direct ? "DM" : (string.IsNullOrWhiteSpace(m.RoomName) ? m.RoomId : m.RoomName!);

        /// <summary>Downloads up to 5 files of at most 20 MB each into inbox/&lt;id&gt;/&lt;yyyyMMdd&gt;/; returns their paths and how many were left out.</summary>
        private async Task<(List<string> Paths, int Skipped)> DownloadAsync(RemoteConnector connector, ChannelInbound m)
        {
            var paths = new List<string>();
            var skipped = 0;
            if (m.Files.Count == 0) return (paths, 0);
            var day = TimeZoneInfo.ConvertTime(_clock(), TimeZoneInfo.Local).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var folder = Path.Combine(_folder, "inbox", connector.Id, day);
            for (var i = 0; i < m.Files.Count; i++)
            {
                var file = m.Files[i];
                if (i >= MaxAttachments || (file.Size ?? 0) > MaxAttachmentBytes)
                {
                    skipped++;
                    continue;
                }
                var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + "-" + SafeName(file.Name));
                try
                {
                    Directory.CreateDirectory(folder);
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
                    cts.CancelAfter(TimeSpan.FromMinutes(2));
                    using (var source = await file.Open(cts.Token).ConfigureAwait(false))
                    using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        var buffer = new byte[81920];
                        long total = 0;
                        int read;
                        while ((read = await source.ReadAsync(buffer, 0, buffer.Length, cts.Token).ConfigureAwait(false)) > 0)
                        {
                            total += read;
                            if (total > MaxAttachmentBytes) throw new InvalidDataException("too large");
                            await target.WriteAsync(buffer, 0, read, cts.Token).ConfigureAwait(false);
                        }
                    }
                    paths.Add(path);
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    skipped++;
                    _logger.Debug("Remote channels: attachment not taken (" + ex.GetType().Name + ").");
                    try { if (File.Exists(path)) File.Delete(path); }
                    catch (Exception deleteError) when (deleteError is IOException || deleteError is UnauthorizedAccessException) { }
                }
            }
            return (paths, skipped);
        }

        private static string SafeName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var safe = new StringBuilder();
            var raw = name ?? "";
            raw = raw.Substring(Math.Max(raw.LastIndexOf('/'), raw.LastIndexOf('\\')) + 1);
            foreach (var c in raw) safe.Append(invalid.Contains(c) || char.IsControl(c) ? '_' : c);
            var text = safe.ToString().Trim().TrimStart('.');
            if (text.Length == 0) text = "file";
            if (text.Length > 80)
            {
                var extension = Path.GetExtension(text);
                if (extension.Length > 16) extension = "";
                text = text.Substring(0, 80 - extension.Length) + extension;
            }
            return text;
        }
    }
}
