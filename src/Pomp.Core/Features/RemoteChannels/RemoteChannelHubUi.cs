using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Ui;

namespace Pomp.Features.RemoteChannels
{
    // The Remote tab (docs/remote-channels.md "UI 프로토콜"): remote/state and remote/command.
    public sealed partial class RemoteChannelHub
    {
        private static readonly TimeSpan PairingLifetime = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(20);

        private sealed class CommandResult
        {
            public string? Error { get; set; }
            public string? Message { get; set; }
            public string? CreatedId { get; set; }

            public static CommandResult Ok(string? message = null) => new CommandResult { Message = message };

            public static CommandResult Fail(string error) => new CommandResult { Error = error };
        }

        /// <summary>Queues a remote/state post: built and posted on the thread pool, in call order (never on the caller's thread).</summary>
        private void Publish(string? requestId, CommandResult? result)
        {
            if (_disposed) return;
            _publishQueue.Enqueue(() =>
            {
                PublishNow(requestId, result);
                return Task.CompletedTask;
            });
        }

        private void PublishNow(string? requestId, CommandResult? result)
        {
            if (_disposed) return;
            var payload = new JObject();
            if (requestId != null)
            {
                payload["requestId"] = requestId;
                payload["ok"] = result?.Error == null;
                payload["error"] = result?.Error;
                payload["message"] = result?.Message;
                payload["createdId"] = result?.CreatedId;
            }
            try
            {
                BuildState(payload);
                _host.PostToPage(UiMessageTypes.RemoteState, payload);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                _logger.Warn("Remote channels: state not posted (" + ex.GetType().Name + ").");
            }
        }

        private List<RemoteConnector> Snapshot()
        {
            lock (_gate)
            {
                if (_connectors != null) return _connectors.ToList();
            }
            var loaded = _store.Load(); // Outside the hub lock: the store may wait for another window.
            if (loaded == null) return new List<RemoteConnector>(); // Unreadable or locked right now: not cached, the next read tries again.
            lock (_gate)
            {
                _connectors ??= loaded;
                return _connectors.ToList();
            }
        }

        private void BuildState(JObject payload)
        {
            var now = _clock();
            var root = _host.WorkspaceRoot;
            payload["window"] = _host.WindowLabel;
            payload["workspace"] = root;
            payload["types"] = new JArray(_registry.Types.Select(TypeJson));
            var targets = new JArray();
            if (!string.IsNullOrEmpty(root))
            {
                try
                {
                    foreach (var t in _host.Targets(root!))
                        targets.Add(new JObject { ["kind"] = t.Target.Kind, ["id"] = t.Target.Id, ["title"] = t.Title });
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    _logger.Debug("Remote channels: targets not read (" + ex.GetType().Name + ").");
                }
            }
            payload["targets"] = targets;
            payload["connectors"] = new JArray(Snapshot().Select(c => ConnectorJson(c, now)));
            payload["activity"] = new JArray(_activity.Latest().Select(e => e.ToJson()));
        }

        private static JObject CapabilitiesJson(ChannelCapabilities caps) => new JObject
        {
            ["buttons"] = caps.Buttons,
            ["edit"] = caps.Edit,
            ["threads"] = caps.Threads,
            ["attachments"] = caps.Attachments,
            ["approvals"] = caps.Approvals,
            ["maxMessageLength"] = caps.MaxMessageLength,
            ["markup"] = caps.Markup,
        };

        private static JObject TypeJson(ChannelTypeInfo info) => new JObject
        {
            ["id"] = info.Id,
            ["name"] = Pomp.Hosting.PompLanguage.Translate(info.Name),
            ["nameKo"] = info.NameKo,
            ["commandPrefix"] = info.CommandPrefix,
            ["builtIn"] = info.Order < 100,
            ["order"] = info.Order,
            ["help"] = info.Help == null ? null : Pomp.Hosting.PompLanguage.Translate(info.Help),
            ["helpKo"] = info.HelpKo,
            ["capabilities"] = CapabilitiesJson(info.Capabilities),
            ["fields"] = new JArray(info.Fields.Select(f => new JObject
            {
                ["key"] = f.Key,
                ["label"] = Pomp.Hosting.PompLanguage.Translate(f.Label),
                ["labelKo"] = f.LabelKo,
                ["type"] = f.Type,
                ["required"] = f.Required,
                ["default"] = f.Default,
                ["placeholder"] = f.Placeholder,
                ["options"] = f.Options == null ? null : new JArray(f.Options),
                ["advanced"] = f.Advanced,
            })),
        };

        private JObject ConnectorJson(RemoteConnector c, DateTimeOffset now)
        {
            var type = _registry.Find(c.Type)?.Info;
            Runtime? rt;
            string state, owner;
            string? detail, identity, leaseLabel, code;
            DateTimeOffset? since;
            bool takeoverPending;
            ChannelCapabilities caps;
            lock (_gate)
            {
                _runtimes.TryGetValue(c.Id, out rt);
                state = rt?.State ?? (c.Enabled ? "connecting" : "off");
                if (rt == null && c.Enabled && !_started) state = "off";
                detail = rt?.Detail;
                identity = rt?.Identity;
                owner = rt?.LeaseOwner ?? "none";
                leaseLabel = rt?.LeaseLabel;
                since = rt?.LeaseSince;
                takeoverPending = rt?.TakeoverPending ?? false;
                caps = rt?.Capabilities ?? type?.Capabilities ?? new ChannelCapabilities();
                _pairingCodes.TryGetValue(c.Id, out code);
            }
            var values = new JObject();
            foreach (var pair in c.Values.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (type == null || type.Fields.Any(f => f.Key == pair.Key && !f.IsSecret)) values[pair.Key] = pair.Value;
            }
            var secrets = new JObject();
            if (type != null)
                foreach (var field in type.Fields.Where(f => f.IsSecret)) secrets[field.Key] = c.Secrets.ContainsKey(field.Key);
            else
                foreach (var key in c.Secrets.Keys) secrets[key] = true;
            RemoteUsage usage;
            lock (_usageGate)
            {
                try { usage = RemoteUsage.Load(UsagePath(c.Id), now); }
                catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
                {
                    _logger.Warn("Remote channels: usage not read (" + ex.GetType().Name + ").");
                    usage = new RemoteUsage { Day = RemoteUsage.LocalDay(now) };
                }
            }
            var active = c.Pairing != null && c.Pairing.ExpiresAt > now;
            if (!active || code == null || PairHash(c.Id, code) != c.Pairing!.Hash) code = null; // Another window restarted pairing.
            var pairing = active
                ? new JObject { ["code"] = code == null ? null : code.Substring(0, 4) + "-" + code.Substring(4), ["expiresAt"] = RemoteJson.Date(c.Pairing!.ExpiresAt) }
                : null;
            return new JObject
            {
                ["id"] = c.Id,
                ["type"] = c.Type,
                ["name"] = c.Name,
                ["enabled"] = c.Enabled,
                ["values"] = values,
                ["secrets"] = secrets,
                ["workspace"] = c.Workspace,
                ["inboundUrl"] = type == null ? null : InboundUrl(c, type),
                ["state"] = state,
                ["detail"] = detail,
                ["identity"] = identity,
                ["lease"] = new JObject { ["owner"] = owner, ["label"] = leaseLabel, ["since"] = RemoteJson.Date(since), ["takeoverPending"] = takeoverPending },
                ["access"] = c.Access,
                ["sessionPolicy"] = c.SessionPolicy,
                ["defaultTarget"] = RemoteJson.Target(c.DefaultTarget),
                ["routes"] = new JArray(c.Routes.Select(r => new JObject
                {
                    ["id"] = r.Id,
                    ["room"] = r.Room,
                    ["thread"] = r.Thread,
                    ["label"] = r.Label,
                    ["target"] = RemoteJson.Target(r.Target),
                    ["access"] = r.Access,
                })),
                ["allowDirect"] = c.AllowDirect,
                ["allowRooms"] = c.AllowRooms,
                ["users"] = new JArray(c.Users.Select(u => new JObject { ["id"] = u.Id, ["name"] = u.Name, ["pairedAt"] = RemoteJson.Date(u.PairedAt) })),
                ["rooms"] = new JArray(c.Rooms.Select(r => new JObject { ["id"] = r.Id, ["name"] = r.Name, ["addedAt"] = RemoteJson.Date(r.AddedAt) })),
                ["limits"] = new JObject
                {
                    ["tokensPerMessage"] = c.Limits.TokensPerMessage,
                    ["tokensPerDay"] = c.Limits.TokensPerDay,
                    ["messagesPerHour"] = c.Limits.MessagesPerHour,
                    ["staleMinutes"] = c.Limits.StaleMinutes,
                },
                ["usage"] = usage.ToState(),
                ["pairing"] = pairing,
                ["capabilities"] = CapabilitiesJson(caps),
            };
        }

        /// <summary>
        /// The type's inbound address for this connector: <c>{id}</c> → the connector id, <c>{key}</c> → that non-secret field's value
        /// (else its default). A secret field is never filled in; its placeholder stays as it is.
        /// </summary>
        internal static string? InboundUrl(RemoteConnector c, ChannelTypeInfo type)
        {
            if (string.IsNullOrEmpty(type.InboundUrl)) return null;
            var url = type.InboundUrl!.Replace("{id}", c.Id);
            foreach (var field in type.Fields)
            {
                if (field.IsSecret) continue;
                var placeholder = "{" + field.Key + "}";
                if (url.IndexOf(placeholder, StringComparison.Ordinal) < 0) continue;
                var value = c.Values.TryGetValue(field.Key, out var saved) && !string.IsNullOrWhiteSpace(saved) ? saved.Trim() : field.Default ?? "";
                url = url.Replace(placeholder, value);
            }
            return url;
        }

        // remote/command

        private async Task<CommandResult> ExecuteAsync(string action, JObject p)
        {
            var id = RemoteJson.Str(p, "id");
            switch (action)
            {
                case "refresh":
                {
                    var loaded = _store.Load();
                    if (loaded != null) lock (_gate) _connectors = loaded;
                    RequestCycle();
                    return CommandResult.Ok();
                }
                case "create":
                    return Create(p);
                case "update":
                {
                    var result = Change(id, c =>
                    {
                        var type = _registry.Find(c.Type)?.Info;
                        return type == null ? RemoteChannelTexts.UnknownType : ApplySettings(c, type, p, create: false);
                    });
                    if (result.Error == null && p["name"] != null) UpdateMarks(); // Tab badges show the connector's name.
                    return result;
                }
                case "delete":
                    return await DeleteAsync(id).ConfigureAwait(false);
                case "setEnabled":
                {
                    var enabled = RemoteJson.Bool(p, "enabled", true);
                    var result = Change(id, c => { c.Enabled = enabled; return null; });
                    if (result.Error == null && !enabled) await StandDownNowAsync(id!, remove: false).ConfigureAwait(false);
                    return result;
                }
                case "pair":
                {
                    var code = RemoteJson.RandomBase32(8, upper: true);
                    var expires = _clock() + PairingLifetime;
                    var result = Change(id, c => { c.Pairing = new RemotePairing { Hash = PairHash(c.Id, code), ExpiresAt = expires }; return null; });
                    if (result.Error == null) lock (_gate) _pairingCodes[id!] = code;
                    return result;
                }
                case "cancelPairing":
                {
                    var result = Change(id, c => { c.Pairing = null; return null; });
                    if (result.Error == null) lock (_gate) _pairingCodes.Remove(id!);
                    return result;
                }
                case "removeUser":
                {
                    var user = RemoteJson.Str(p, "user");
                    return Change(id, c => { c.Users.RemoveAll(u => u.Id == user); return null; });
                }
                case "removeRoom":
                {
                    var room = RemoteJson.Str(p, "room");
                    return Change(id, c => { c.Rooms.RemoveAll(r => r.Id == room); return null; });
                }
                case "setRoutes":
                {
                    var routes = ParseRoutes(p["routes"] as JArray, out var error);
                    if (error != null) return CommandResult.Fail(error);
                    return Change(id, c => { c.Routes = routes!; return null; });
                }
                case "takeLease":
                {
                    var connector = Snapshot().FirstOrDefault(c => c.Id == id);
                    if (connector == null) return CommandResult.Fail(RemoteChannelTexts.ConnectorNotFound);
                    var rt = GetRuntime(connector);
                    lock (_gate) rt.WantTakeover = true;
                    if (_started) await CycleAsync().ConfigureAwait(false);
                    return CommandResult.Ok();
                }
                case "clearActivity":
                    _activity.Clear(p["ids"]);
                    return CommandResult.Ok();
                default:
                    return CommandResult.Fail(RemoteChannelTexts.UnknownAction);
            }
        }

        private CommandResult Create(JObject p)
        {
            var factory = _registry.Find(RemoteJson.Str(p, "type") ?? "");
            if (factory == null) return CommandResult.Fail(RemoteChannelTexts.UnknownType);
            var connector = new RemoteConnector
            {
                Id = RemoteJson.NewId("c-", 8),
                Type = factory.Info.Id,
                CreatedAt = _clock(),
                Enabled = RemoteJson.Bool(p, "enabled", true),
            };
            var error = ApplySettings(connector, factory.Info, p, create: true);
            if (error != null) return CommandResult.Fail(error);
            error = Mutate(list =>
            {
                while (list.Any(c => c.Id == connector.Id)) connector.Id = RemoteJson.NewId("c-", 8);
                list.Add(connector);
                return null;
            });
            return error != null ? CommandResult.Fail(error) : new CommandResult { CreatedId = connector.Id };
        }

        private CommandResult Change(string? id, Func<RemoteConnector, string?> change)
        {
            var error = Mutate(list =>
            {
                var connector = list.FirstOrDefault(c => c.Id == id);
                return connector == null ? RemoteChannelTexts.ConnectorNotFound : change(connector);
            });
            return error != null ? CommandResult.Fail(error) : CommandResult.Ok();
        }

        /// <summary>Changes connectors.json, refreshes the snapshot and lets the lease pass apply it.</summary>
        private string? Mutate(Func<List<RemoteConnector>, string?> change)
        {
            string? error;
            List<RemoteConnector> result;
            try
            {
                error = _store.Mutate(change, out result);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _logger.Warn("Remote channels: connectors.json not written (" + ex.GetType().Name + ").");
                return ex is RemoteStoreBusyException ? RemoteChannelTexts.StoreBusy : RemoteChannelTexts.CommandFailed;
            }
            if (error != null) return error;
            lock (_gate)
            {
                _connectors = result;
                foreach (var connector in result)
                    if (_runtimes.TryGetValue(connector.Id, out var rt)) rt.Config = connector;
            }
            RequestCycle();
            return null;
        }

        private async Task<CommandResult> DeleteAsync(string? id)
        {
            var error = Mutate(list => list.RemoveAll(c => c.Id == id) == 0 ? RemoteChannelTexts.ConnectorNotFound : null);
            if (error != null) return CommandResult.Fail(error);
            await StandDownNowAsync(id!, remove: true).ConfigureAwait(false);
            try
            {
                var lease = LeasePath(id!);
                if (File.Exists(lease) && RemoteLeaseFile.Read(lease) == null) File.Delete(lease);
                var usage = UsagePath(id!);
                if (File.Exists(usage)) File.Delete(usage);
                foreach (var folder in new[] { Path.Combine(_folder, "sessions", id!), Path.Combine(_folder, "state", id!) })
                    if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _logger.Debug("Remote channels: files of " + id + " not deleted (" + ex.GetType().Name + ").");
            }
            UpdateMarks();
            return CommandResult.Ok();
        }

        /// <summary>
        /// Stops a disabled or deleted connector right away, serialized with the lease pass so a pass that loaded the old settings
        /// cannot start it again afterwards.
        /// </summary>
        private async Task StandDownNowAsync(string id, bool remove)
        {
            await _cycleGate.WaitAsync().ConfigureAwait(false);
            try
            {
                Runtime? rt;
                lock (_gate)
                {
                    _runtimes.TryGetValue(id, out rt);
                    if (remove)
                    {
                        _runtimes.Remove(id);
                        _pairingCodes.Remove(id);
                        if (rt != null) rt.Removed = true;
                    }
                    else if (rt != null && _connectors?.FirstOrDefault(c => c.Id == id) is RemoteConnector current)
                    {
                        rt.Config = current;
                    }
                }
                if (rt == null) return;
                await StopAdapterAsync(rt).ConfigureAwait(false);
                ReleaseLease(rt);
                if (!remove)
                {
                    lock (_gate)
                    {
                        rt.WantTakeover = false;
                        SetLease(rt, "none", null, null, false);
                    }
                    SetState(rt, "off", null);
                }
            }
            finally
            {
                _cycleGate.Release();
            }
        }

        /// <summary>A connection test's inputs, read under the command gate; the network part runs without it.</summary>
        private sealed class TestPlan
        {
            public TestPlan(RemoteConnector connector, IRemoteChannelFactory factory, RemoteChannelContext context, List<string> secrets)
            {
                Connector = connector;
                Factory = factory;
                Context = context;
                Secrets = secrets;
            }

            public RemoteConnector Connector { get; }
            public IRemoteChannelFactory Factory { get; }
            public RemoteChannelContext Context { get; }
            public List<string> Secrets { get; }
        }

        /// <summary>The test's answer when it needs no connection (this or another window runs it, settings missing), else its plan.</summary>
        private CommandResult? PrepareTest(string? id, out TestPlan? plan)
        {
            plan = null;
            var connector = Snapshot().FirstOrDefault(c => c.Id == id);
            if (connector == null) return CommandResult.Fail(RemoteChannelTexts.ConnectorNotFound);
            var factory = _registry.Find(connector.Type);
            if (factory == null) return CommandResult.Fail(RemoteChannelTexts.UnknownType);
            lock (_gate)
            {
                if (_runtimes.TryGetValue(connector.Id, out var rt))
                {
                    // This window runs it: its live state is the answer (a second connection could steal its updates).
                    if (rt.Leased)
                    {
                        if (rt.State == "connected") return CommandResult.Ok(RemoteChannelTexts.TestConnected(rt.Identity ?? connector.Name));
                        if (rt.State == "error") return CommandResult.Fail(rt.Detail ?? rt.State);
                        return CommandResult.Ok(RemoteChannelTexts.TestState(rt.State, rt.Detail));
                    }
                    if (rt.LeaseOwner == "other") return CommandResult.Ok(RemoteChannelTexts.TestElsewhere(rt.LeaseLabel ?? "?"));
                }
            }
            foreach (var field in factory.Info.Fields)
            {
                if (field.Required && field.IsSecret && !connector.Secrets.ContainsKey(field.Key))
                    return CommandResult.Fail(RemoteChannelTexts.WaitingSecret(Label(field)));
            }
            var secrets = new List<string>();
            var context = BuildContext(connector, factory.Info, secrets);
            if (context == null) return CommandResult.Fail(RemoteChannelTexts.SecretUnreadable);
            context.StateDirectory = Path.Combine(_folder, "state", connector.Id, "test-" + Guid.NewGuid().ToString("N"));
            plan = new TestPlan(connector, factory, context, secrets);
            return null;
        }

        /// <summary>Connects with a throwaway adapter (a tester only checks the settings) and reports what it reached; never under the command gate.</summary>
        private async Task<CommandResult> RunTestAsync(TestPlan plan)
        {
            var connector = plan.Connector;
            var factory = plan.Factory;
            var context = plan.Context;
            var secrets = plan.Secrets;
            var sink = new TestSink();
            IRemoteChannelAdapter? adapter = null;
            try
            {
                Directory.CreateDirectory(context.StateDirectory);
                adapter = factory.Create(context);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
                cts.CancelAfter(TestTimeout);
                // A tester checks the settings without receiving (no long poll that would take pending updates); else start and stop.
                var tester = adapter as IRemoteChannelTester;
                Task<string?> run = tester != null
                    ? tester.TestAsync(cts.Token)
                    : adapter.StartAsync(sink, cts.Token).ContinueWith(t => { t.GetAwaiter().GetResult(); return sink.Identity; }, TaskScheduler.Default);
                if (await Task.WhenAny(run, Task.Delay(TestTimeout + TimeSpan.FromSeconds(1))).ConfigureAwait(false) != run)
                {
                    _ = run.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
                    return CommandResult.Fail(RemoteChannelTexts.TestTimeout);
                }
                var reached = await run.ConfigureAwait(false);
                return CommandResult.Ok(Scrub(RemoteChannelTexts.TestOk(string.IsNullOrWhiteSpace(reached) ? connector.Name : reached!), secrets));
            }
            catch (OperationCanceledException)
            {
                return CommandResult.Fail(RemoteChannelTexts.TestTimeout);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                return CommandResult.Fail(Scrub(ex.Message, secrets));
            }
            finally
            {
                if (adapter is IRemoteChannelTester) DisposeQuietly(adapter);
                else if (adapter != null) await StopQuietlyAsync(adapter).ConfigureAwait(false);
                try
                {
                    if (Directory.Exists(context.StateDirectory)) Directory.Delete(context.StateDirectory, true);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    _logger.Debug("Remote channels: test folder not deleted (" + ex.GetType().Name + ").");
                }
            }
        }

        private sealed class TestSink : IRemoteChannelSink
        {
            public string? Identity { get; private set; }

            public void Receive(ChannelInbound inbound)
            {
            }

            public void SetState(ChannelState state, string? detail = null)
            {
            }

            public void SetIdentity(string? identity) => Identity = identity;

            public void SetCapabilities(ChannelCapabilities capabilities)
            {
            }
        }

        // Validation

        /// <summary>Applies the settings in <paramref name="p"/> (all of them for create, the given ones for update); returns a user-facing error.</summary>
        private string? ApplySettings(RemoteConnector c, ChannelTypeInfo type, JObject p, bool create)
        {
            if (create || p["name"] != null)
            {
                var name = RemoteJson.Str(p, "name")?.Trim();
                if (string.IsNullOrEmpty(name) || name!.Length > 80) return RemoteChannelTexts.NameRequired;
                c.Name = name;
            }
            if (p["values"] is JObject values)
            {
                foreach (var property in values.Properties())
                {
                    var field = type.Fields.FirstOrDefault(f => f.Key == property.Name && !f.IsSecret);
                    if (field == null) continue;
                    var token = property.Value;
                    if (token.Type == JTokenType.Null || (token.Type == JTokenType.String && ((string?)token ?? "").Trim().Length == 0))
                    {
                        c.Values.Remove(field.Key);
                        continue;
                    }
                    var error = NormalizeValue(field, token!, out var normalized);
                    if (error != null) return error;
                    c.Values[field.Key] = normalized;
                }
            }
            if (p["secrets"] is JObject secrets)
            {
                foreach (var property in secrets.Properties())
                {
                    var field = type.Fields.FirstOrDefault(f => f.Key == property.Name && f.IsSecret);
                    if (field == null) continue;
                    var secret = property.Value;
                    if (secret == null || secret.Type == JTokenType.Null) c.Secrets.Remove(field.Key);
                    else if (secret.Type == JTokenType.String && ((string?)secret ?? "").Trim().Length > 0)
                        c.Secrets[field.Key] = RemoteChannelStore.Protect(((string?)secret ?? "").Trim());
                }
            }
            foreach (var key in c.Values.Keys.Where(k => !type.Fields.Any(f => f.Key == k && !f.IsSecret)).ToList()) c.Values.Remove(key);
            foreach (var key in c.Secrets.Keys.Where(k => !type.Fields.Any(f => f.Key == k && f.IsSecret)).ToList()) c.Secrets.Remove(key);
            foreach (var field in type.Fields)
            {
                if (field.Required && !field.IsSecret && string.IsNullOrWhiteSpace(field.Default)
                    && (!c.Values.TryGetValue(field.Key, out var value) || string.IsNullOrWhiteSpace(value)))
                    return RemoteChannelTexts.Required(Label(field));
            }
            if (p.Property("workspace") != null)
            {
                var workspace = RemoteJson.Str(p, "workspace")?.Trim();
                if (string.IsNullOrEmpty(workspace)) c.Workspace = null;
                else
                {
                    bool rooted;
                    try { rooted = Path.IsPathRooted(workspace) && Path.GetFullPath(workspace!).Length > 0; }
                    catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException) { rooted = false; }
                    if (!rooted) return RemoteChannelTexts.InvalidWorkspace;
                    c.Workspace = RemoteSessionMap.NormalizeRoot(workspace!);
                }
            }
            if (p["access"] != null)
            {
                var access = RemoteJson.Str(p, "access");
                if (!IsAccess(access)) return RemoteChannelTexts.InvalidAccess;
                c.Access = access!;
            }
            if (p["sessionPolicy"] != null)
            {
                var policy = RemoteJson.Str(p, "sessionPolicy");
                if (!RemoteSessionPolicy.IsValid(policy)) return RemoteChannelTexts.InvalidSessionPolicy;
                c.SessionPolicy = policy!;
            }
            if (p["defaultTarget"] != null)
            {
                var target = RemoteJson.ParseTarget(p["defaultTarget"] as JObject);
                if (target == null) return RemoteChannelTexts.InvalidTarget;
                c.DefaultTarget = target;
            }
            if (p["allowDirect"] != null) c.AllowDirect = RemoteJson.Bool(p, "allowDirect", c.AllowDirect);
            if (p["allowRooms"] != null) c.AllowRooms = RemoteJson.Bool(p, "allowRooms", c.AllowRooms);
            if (p["limits"] is JObject limits)
            {
                long Read(string key, long current)
                {
                    var token = limits[key];
                    if (token == null) return current;
                    if (token.Type == JTokenType.Integer && (long)token >= 0) return (long)token;
                    if (token.Type == JTokenType.Float && (double)token >= 0 && Math.Floor((double)token) == (double)token) return (long)(double)token;
                    if (token.Type == JTokenType.String && long.TryParse((string?)token, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) return parsed;
                    return -1;
                }
                var tokensPerMessage = Read("tokensPerMessage", c.Limits.TokensPerMessage);
                var tokensPerDay = Read("tokensPerDay", c.Limits.TokensPerDay);
                var messagesPerHour = Read("messagesPerHour", c.Limits.MessagesPerHour);
                var staleMinutes = Read("staleMinutes", c.Limits.StaleMinutes);
                if (staleMinutes > RemoteLimits.MaxStaleMinutes) staleMinutes = RemoteLimits.MaxStaleMinutes;
                if (tokensPerMessage < 0 || tokensPerDay < 0 || messagesPerHour < 0 || staleMinutes < 0) return RemoteChannelTexts.InvalidLimit;
                c.Limits.TokensPerMessage = tokensPerMessage;
                c.Limits.TokensPerDay = tokensPerDay;
                c.Limits.MessagesPerHour = messagesPerHour;
                c.Limits.StaleMinutes = staleMinutes;
            }
            return null;
        }

        private static bool IsAccess(string? value) => value == RemoteAccess.Ask || value == RemoteAccess.ReadOnly || value == RemoteAccess.Mode;

        private static string? NormalizeValue(ChannelConfigField field, JToken token, out string normalized)
        {
            var raw = token.Type == JTokenType.String ? (string)token! : token.Type == JTokenType.Boolean ? ((bool)token ? "true" : "false") : token.ToString(Formatting.None);
            normalized = raw;
            switch (field.Type)
            {
                case ChannelFieldType.Number:
                    if (!long.TryParse(raw.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)) return RemoteChannelTexts.InvalidNumber(Label(field));
                    normalized = number.ToString(CultureInfo.InvariantCulture);
                    return null;
                case ChannelFieldType.Bool:
                    if (!bool.TryParse(raw.Trim(), out var flag)) return RemoteChannelTexts.InvalidBool(Label(field));
                    normalized = flag ? "true" : "false";
                    return null;
                case ChannelFieldType.Select:
                    if (field.Options == null || !field.Options.Contains(raw.Trim())) return RemoteChannelTexts.InvalidOption(Label(field));
                    normalized = raw.Trim();
                    return null;
                case ChannelFieldType.Url:
                {
                    var text = raw.Trim();
                    if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !(uri.Scheme == "http" || uri.Scheme == "https" || uri.Scheme == "ws" || uri.Scheme == "wss"))
                        return RemoteChannelTexts.InvalidUrl(Label(field));
                    normalized = text;
                    return null;
                }
                case ChannelFieldType.Textarea:
                    normalized = raw.Replace("\r\n", "\n");
                    return null;
                default:
                    normalized = raw.Trim();
                    return null;
            }
        }

        private static List<RemoteRoute>? ParseRoutes(JArray? routes, out string? error)
        {
            error = null;
            var list = new List<RemoteRoute>();
            if (routes == null) return list;
            if (routes.Count > 100)
            {
                error = RemoteChannelTexts.InvalidRoute;
                return null;
            }
            foreach (var item in routes)
            {
                if (!(item is JObject route))
                {
                    error = RemoteChannelTexts.InvalidRoute;
                    return null;
                }
                var room = RemoteJson.Str(route, "room")?.Trim();
                var target = RemoteJson.ParseTarget(route["target"] as JObject);
                var access = RemoteJson.Str(route, "access");
                if (string.IsNullOrEmpty(room) || room!.Length > 200 || target == null)
                {
                    error = target == null && !string.IsNullOrEmpty(room) ? RemoteChannelTexts.InvalidTarget : RemoteChannelTexts.InvalidRoute;
                    return null;
                }
                if (access != null && !IsAccess(access))
                {
                    error = RemoteChannelTexts.InvalidAccess;
                    return null;
                }
                var id = RemoteJson.Str(route, "id");
                if (string.IsNullOrEmpty(id) || id!.Length > 20 || !id.StartsWith("r-", StringComparison.Ordinal) || !id.Skip(2).All(ch => (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9')))
                    id = RemoteJson.NewId("r-", 6);
                while (list.Any(r => r.Id == id)) id = RemoteJson.NewId("r-", 6);
                var thread = RemoteJson.Str(route, "thread")?.Trim();
                var label = RemoteJson.Str(route, "label")?.Trim();
                list.Add(new RemoteRoute
                {
                    Id = id!,
                    Room = room,
                    Thread = string.IsNullOrEmpty(thread) ? null : thread,
                    Label = string.IsNullOrEmpty(label) ? null : (label!.Length > 80 ? label.Substring(0, 80) : label),
                    Target = target,
                    Access = access,
                });
            }
            return list;
        }
    }
}
