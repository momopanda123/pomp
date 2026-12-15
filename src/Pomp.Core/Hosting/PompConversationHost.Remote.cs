using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Features.RemoteChannels;
using Pomp.Internal;
using Pomp.Ui;

namespace Pomp.Hosting
{
    // Messenger remote control (docs/remote-channels.md "허브와 호스트"): the window's remote channel hub hands each messenger message over
    // as a RemoteDelivery. It goes into its conversation like an automation run's message (a PartnerRelay of the source "remote"), so the
    // queue, approvals, permissions and limits apply unchanged; the delivery's access and token budget hold for its turn. Its states come back
    // as RemoteDeliveryUpdates, with the approvals and simple questions the messenger can answer as prompts.
    public sealed partial class PompConversationHost : IRemoteChannelHost
    {
        /// <summary>The source of a remote message's delivery: no conversation sent it.</summary>
        internal const string RemoteSource = "remote";
        private const int PromptDetailChars = 1500;
        private static readonly TimeSpan RemoteModelsAge = TimeSpan.FromMinutes(1);

        /// <summary>A delivery that has not ended.</summary>
        private sealed class RemoteRun
        {
            public RemoteRun(string deliveryId, string relayId) { DeliveryId = deliveryId; RelayId = relayId; }
            public string DeliveryId { get; }
            public string RelayId { get; }
            /// <summary>The last update raised (none twice in a row).</summary>
            public RemoteDeliveryUpdate? Last;
            /// <summary>What it waits for now, as the messenger was asked.</summary>
            public RemotePrompt? Prompt;
        }

        private readonly RemoteChannelHub _remote;
        // DeliveryChanged in the order the states arrived, never under a lock or on the thread of a conversation's event.
        private readonly SerialQueue _remoteEvents;
        private readonly Dictionary<string, RemoteRun> _remoteRuns = new Dictionary<string, RemoteRun>(StringComparer.Ordinal);
        /// <summary>Tab badges by workspace (full path), then conversation id.</summary>
        private readonly Dictionary<string, Dictionary<string, RemoteSessionMark>> _remoteMarks =
            new Dictionary<string, Dictionary<string, RemoteSessionMark>>(StringComparer.OrdinalIgnoreCase);
        private string _windowLabel = "VS";
        private IReadOnlyList<string> _remoteModels = Array.Empty<string>();
        /// <summary>The workspace <see cref="_remoteModels"/> was asked for.</summary>
        private string _remoteModelsRoot = "";
        private DateTimeOffset _remoteModelsAt = DateTimeOffset.MinValue;
        private Task<IReadOnlyList<string>?>? _remoteModelsLoad;
        private string _remoteModelsLoadRoot = "";
        /// <summary>Advanced by every question and by <see cref="ForgetRemoteModels"/>: an older answer is neither kept nor given.</summary>
        private long _remoteModelsGeneration;
        private static readonly TimeSpan RemoteModelsWait = TimeSpan.FromSeconds(15);

        public event EventHandler? WorkspaceChanged;
        public event EventHandler<RemoteDeliveryUpdate>? DeliveryChanged;

        /// <summary>
        /// Whether the user has an enabled messenger connection (<c>remote-channels/connectors.json</c>, docs/remote-channels.md "저장 위치"):
        /// then VS starts the conversation host at load, without the chat window, so messages are taken. A cheap file read; never throws.
        /// </summary>
        public static bool HasEnabledRemoteConnectors(string dataDirectory)
        {
            try
            {
                var file = Path.Combine(dataDirectory, "remote-channels", "connectors.json");
                if (!File.Exists(file) || new FileInfo(file).Length > 16 * 1024 * 1024) return false;
                // A connector without "enabled" is enabled, as the store reads it.
                return (JObject.Parse(File.ReadAllText(file))["connectors"] as JArray)?.OfType<JObject>()
                    .Any(connector => connector["enabled"]?.Type != JTokenType.Boolean || (bool)connector["enabled"]!) == true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is Newtonsoft.Json.JsonException
                || ex is ArgumentException || ex is NotSupportedException || ex is System.Security.SecurityException) { return false; }
        }

        public string? WorkspaceRoot { get { lock (_gate) return RemoteRootLocked(); } }

        public string WindowLabel { get { lock (_gate) return _windowLabel; } }

        /// <summary>The solution folder; not POMP's own folder that stands in while no solution is open.</summary>
        private string? RemoteRootLocked()
        {
            if (_disposed || _root.Length == 0) return null;
            return SameRoot(_root, Path.Combine(_environment.DataDirectory, "workspace")) ? null : _root;
        }

        private bool RemoteRootIs(string root)
        {
            lock (_gate) return RemoteRootLocked() is string current && !_workspaceEpoch.IsCancellationRequested && SameRoot(root, current);
        }

        private static string RootKey(string root)
        {
            try { return Path.GetFullPath(root).TrimEnd('\\', '/'); }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException) { return root; }
        }

        /// <summary>The workspace of the window changed (<see cref="_root"/> is the new one): the hub hears of it and the window's name follows.</summary>
        private void OnRemoteWorkspaceChanged(string root)
        {
            var folder = Path.GetFileName(root.TrimEnd('\\', '/'));
            lock (_gate) _windowLabel = RemoteRootLocked() == null || string.IsNullOrEmpty(folder) ? "VS" : folder;
            ForgetRemoteModels();
            NameWindowAsync(root).Forget(_logger, "window name");
            try { WorkspaceChanged?.Invoke(this, EventArgs.Empty); }
            catch (Exception ex) { _logger.Warn("A workspace change observer failed: " + ex.Message); }
        }

        private async Task NameWindowAsync(string root)
        {
            CancellationToken epoch;
            lock (_gate) { if (_disposed || RemoteRootLocked() == null) return; epoch = _workspaceEpoch.Token; }
            try
            {
                var solution = await _adapters.Solution.GetSolutionLocationAsync(epoch).ConfigureAwait(false);
                var name = solution?.Name?.Trim();
                if (string.IsNullOrEmpty(name) || name!.Length > 120 || name.Any(char.IsControl)) return;
                lock (_gate) if (!_disposed && SameRoot(_root, root)) _windowLabel = name;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.Debug("The solution name could not be read: " + ex.Message); }
        }

        // ---- deliveries -------------------------------------------------------------------------------------------------

        public Task<string> DeliverAsync(RemoteDelivery delivery, CancellationToken cancellationToken)
        {
            if (delivery == null) throw new ArgumentNullException(nameof(delivery));
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (string.IsNullOrEmpty(delivery.Id) || delivery.Target == null || delivery.Target.Kind is not (RemoteTargetKind.Main or RemoteTargetKind.Agent or RemoteTargetKind.Team)
                || (delivery.Target.Kind != RemoteTargetKind.Main && string.IsNullOrWhiteSpace(delivery.Target.Id)))
                return Task.FromException<string>(new RemoteChannelException(PompLanguage.Pick("대화 상대가 올바르지 않아요.", "The conversation partner is invalid.")));
            // A message is never a command of the conversation (/new, /model, …): the hub answers commands itself.
            if ((delivery.Text ?? "").TrimStart().StartsWith("/", StringComparison.Ordinal))
                return Task.FromException<string>(new RemoteChannelException(PompLanguage.Pick("명령은 대화로 보낼 수 없어요.", "A command cannot be sent to the conversation.")));
            lock (_gate)
            {
                if (_disposed) return Task.FromException<string>(new RemoteChannelException(PompLanguage.Pick("VS 창이 닫혔어요.", "The VS window closed.")));
                if (_remoteRuns.ContainsKey(delivery.Id))
                    return Task.FromException<string>(new RemoteChannelException(PompLanguage.Pick("이미 전달한 메시지예요.", "This message was already delivered.")));
            }
            // With the tab commands: tabs open one at a time, never in the middle of another tab change.
            _tabCommands.Enqueue(() => DeliverRemoteAsync(delivery, completion, cancellationToken)).Forget(_logger, "remote message");
            return completion.Task;
        }

        private async Task DeliverRemoteAsync(RemoteDelivery delivery, TaskCompletionSource<string> completion, CancellationToken cancellationToken)
        {
            PompSession? opened = null;
            try
            {
                string root; CancellationToken epoch;
                lock (_gate)
                {
                    if (_disposed) throw new RemoteChannelException(PompLanguage.Pick("VS 창이 닫혔어요.", "The VS window closed."));
                    if (RemoteRootLocked() == null) throw new RemoteChannelException(PompLanguage.Pick("VS에 열린 작업 영역이 없어요.", "No workspace is open in VS."));
                    if (_workspaceEpoch.IsCancellationRequested || !SameRoot(delivery.Root, _root))
                        throw new RemoteChannelException(PompLanguage.Pick("VS의 작업 영역이 바뀌었어요.", "The workspace in VS changed."));
                    root = _root; epoch = _workspaceEpoch.Token;
                }
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(epoch, cancellationToken);
                var partner = delivery.Target.Kind == RemoteTargetKind.Main ? RequireDefaultPartner(root) : new ConversationPartnerPayload { Kind = delivery.Target.Kind, Id = delivery.Target.Id };
                ActiveSession.CheckConversationPartner(partner);
                var (id, slot) = RemoteConversation(root, delivery.SessionId, partner);
                var (target, created) = await OpenChildAsync(root, id, partner, null, linked.Token, slot, allowAcp: false).ConfigureAwait(false);
                if (created) opened = target;
                var sessionId = target.ConversationId ?? throw new InvalidOperationException(PompLanguage.Pick("대화를 시작하지 못했어요.", "The conversation did not start."));
                linked.Token.ThrowIfCancellationRequested();
                _tabs.Observe(root, sessionId, created ? partner : null, slot);
                // Only a conversation this message starts gets the room's name: a reopened one (after a restart, /sessions) keeps the user's.
                if (created && id == null && !string.IsNullOrWhiteSpace(delivery.Title)) await target.NameConversationAsync(delivery.Title.Trim(), linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                opened = null; // An open tab: it stays until the user closes it.
                PublishTabs();
                var relay = new PartnerRelay
                {
                    Id = "remote-" + Guid.NewGuid().ToString("N"), Target = partner, SourceSession = RemoteSource, Root = root,
                    RunId = delivery.Id, RunAccess = delivery.Access is RemoteAccess.ReadOnly or RemoteAccess.Mode ? delivery.Access : RemoteAccess.Ask,
                    RunBudget = delivery.TokenBudget is long budget && budget > 0 ? budget : (long?)null,
                    Send = new ChatSendPayload
                    {
                        ClientMessageId = "remote-" + Guid.NewGuid().ToString("N"), IncludeEditorContext = false, Text = delivery.Text ?? "",
                        Attachments = delivery.Attachments == null || delivery.Attachments.Count == 0 ? null
                            : delivery.Attachments.Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => new ChatAttachment { Path = path }).ToList(),
                    },
                };
                var relayDelivery = new RelayDelivery(relay) { Target = target };
                lock (_gate)
                {
                    if (_disposed) throw new RemoteChannelException(PompLanguage.Pick("VS 창이 닫혔어요.", "The VS window closed."));
                    if (!_channels.ContainsKey(target)) throw new InvalidOperationException(PompLanguage.Pick("대화 탭이 닫혔어요.", "The conversation tab was closed."));
                    _relays[relay.Id] = relayDelivery;
                    _remoteRuns[delivery.Id] = new RemoteRun(delivery.Id, relay.Id);
                }
                completion.TrySetResult(sessionId);
                ForwardRelay(relayDelivery, new RelayUpdate { RelayId = relay.Id, Status = "delivered", SessionId = sessionId });
                target.AcceptRelay(relay);
                WarmRemoteModels(root);
            }
            catch (Exception ex)
            {
                if (opened != null) RemoveChild(opened);
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested) { completion.TrySetCanceled(); return; }
                completion.TrySetException(ex switch
                {
                    RemoteChannelException refusal => refusal,
                    OperationCanceledException or ObjectDisposedException => new RemoteChannelException(PompLanguage.Pick("VS의 작업 영역이 바뀌었거나 창이 닫혔어요.", "The workspace in VS changed or the window closed.")),
                    // The conversation's own refusals are written for the user.
                    InvalidOperationException or ArgumentException => new RemoteChannelException(ex.Message),
                    _ => new RemoteChannelException(PompLanguage.Pick("대화를 열지 못했어요.", "The conversation could not be opened.")),
                });
                if (!(ex is RemoteChannelException)) _logger.Warn("A remote message was not delivered: " + ex.Message);
            }
        }

        /// <summary>
        /// The conversation to continue (null: a new one) and the tab slot it opens in. A conversation continues when it still exists with the
        /// same partner; a new one always gets a tab of its own (an additional tab, like an automation run's).
        /// </summary>
        private (string? Id, string? Slot) RemoteConversation(string root, string? sessionId, ConversationPartnerPayload partner)
        {
            var fresh = (default(string), Guid.NewGuid().ToString("N"));
            if (string.IsNullOrEmpty(sessionId)) return fresh;
            var tabs = _tabs.Read(root);
            var row = tabs.Conversations.FirstOrDefault(entry => entry.SessionId == sessionId);
            if (row == null || row.Partner.Kind != partner.Kind || row.Partner.Id != partner.Id) return fresh;
            var live = Find(root, sessionId!);
            if (live == null)
            {
                try { if (new RecentSessionStore(_environment.DataDirectory, root).FindConversationFile(sessionId!) == null) return fresh; }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { _logger.Warn("A remote conversation could not be found: " + ex.Message); return fresh; }
            }
            // Opening a closed conversation must not replace the agent's current tab.
            return (sessionId, row.Slot ?? (live != null || row.Open ? null : Guid.NewGuid().ToString("N")));
        }

        /// <summary>A state of a remote message's delivery (ForwardRelay): the hub hears it as a <see cref="RemoteDeliveryUpdate"/>.</summary>
        private void OnRemoteRelay(RelayDelivery delivery, RelayUpdate update)
        {
            RemoteRun? run; PompSession? session; CancellationToken workspace;
            lock (_gate)
            {
                if (delivery.Relay.RunId is not string id || !_remoteRuns.TryGetValue(id, out run)) return;
                session = delivery.Target; workspace = _disposed ? new CancellationToken(true) : _workspaceEpoch.Token;
            }
            // One state at a time per delivery: what a prompt shows is read from the conversation in the order the states came.
            lock (run)
            {
                var next = RemoteUpdate(run, delivery, update, session, workspace);
                if (next == null) return;
                bool raise;
                lock (_gate)
                {
                    run.Prompt = next.Prompt;
                    raise = run.Last == null || !SameUpdate(run.Last, next);
                    if (raise) run.Last = next;
                    if (next.Terminal) _remoteRuns.Remove(run.DeliveryId);
                }
                if (raise) _remoteEvents.Enqueue(() => { RaiseDeliveryChanged(next); return Task.CompletedTask; }).Forget(_logger, "remote delivery update");
            }
        }

        private void RaiseDeliveryChanged(RemoteDeliveryUpdate update)
        {
            try { DeliveryChanged?.Invoke(this, update); }
            catch (Exception ex) { _logger.Warn("A remote delivery observer failed: " + ex.Message); }
        }

        private static bool SameUpdate(RemoteDeliveryUpdate a, RemoteDeliveryUpdate b) =>
            a.Status == b.Status && a.SessionId == b.SessionId && a.Detail == b.Detail && a.Text == b.Text && a.Truncated == b.Truncated && a.Error == b.Error
            && a.Prompt?.Id == b.Prompt?.Id && a.Prompt?.Kind == b.Prompt?.Kind;

        /// <summary>The update a relay state means for the messenger; null when there is nothing to say (the asked thing changed meanwhile).</summary>
        private RemoteDeliveryUpdate? RemoteUpdate(RemoteRun run, RelayDelivery delivery, RelayUpdate update, PompSession? session, CancellationToken workspace)
        {
            var next = new RemoteDeliveryUpdate
            {
                DeliveryId = run.DeliveryId, SessionId = update.SessionId, Tokens = session?.RelayRunTokens(delivery.Relay.Id) ?? 0,
            };
            switch (update.Status)
            {
                case "sending":
                case "delivered":
                    next.Status = RemoteDeliveryStatus.Delivered;
                    break;
                case "working":
                    next.Status = RemoteDeliveryStatus.Working;
                    break;
                case "approval":
                {
                    if (session == null || update.ApprovalId == null) return null;
                    if (session.HandleRelayApproval(delivery.Relay, update, new JObject { ["action"] = "inspect" }, workspace, CancellationToken.None, out var permission) != null
                        || permission == null) return null;
                    next.Status = RemoteDeliveryStatus.Prompt;
                    next.Prompt = ApprovalPrompt(update.ApprovalId, permission);
                    break;
                }
                case "waiting":
                {
                    if (update.DialogId == null)
                    {
                        next.Status = RemoteDeliveryStatus.Waiting;
                        next.Detail = PompLanguage.Pick("대화의 대기열이 멈춰 있어요. VS에서 대기열을 다시 시작해 주세요.", "The conversation's queue is paused. Resume it in VS.");
                        break;
                    }
                    if (session == null) return null;
                    var inspected = session.HandleRelayDialog(delivery.Relay, update, workspace, null, out var dialog);
                    // Approval-shaped dialogs and every dialog of a read-only message are answered in VS only.
                    if (inspected != null && inspected != UiHub.RelayDialogInVs) return null;
                    next.Prompt = inspected == null && dialog != null ? DialogPrompt(update.DialogId, dialog) : null;
                    next.Status = next.Prompt != null ? RemoteDeliveryStatus.Prompt : RemoteDeliveryStatus.Waiting;
                    if (next.Prompt == null) next.Detail = PompLanguage.Pick("VS에서 답이 필요해요.", "An answer is needed in VS.");
                    break;
                }
                case "done":
                    next.Status = RemoteDeliveryStatus.Done;
                    next.Text = update.Text;
                    next.Truncated = update.Truncated;
                    break;
                case "failed":
                    next.Status = RemoteDeliveryStatus.Failed;
                    next.Error = update.Error ?? update.Detail ?? PompLanguage.Pick("실행하지 못했어요.", "It could not run.");
                    break;
                case "stopped":
                    next.Status = RemoteDeliveryStatus.Stopped;
                    next.Detail = session?.RelayRunStopReason(delivery.Relay.Id) ?? update.Error ?? update.Detail;
                    break;
                default:
                    return null;
            }
            return next;
        }

        /// <summary>A tool approval as the messenger shows it: the tool's title, what it would do, allow or deny (never a remembered grant).</summary>
        private static RemotePrompt ApprovalPrompt(string approvalId, JObject permission)
        {
            var title = permission.GetString("title")?.Trim();
            if (string.IsNullOrEmpty(title)) title = permission.GetString("toolName") ?? PompLanguage.Pick("도구 실행", "Run a tool");
            var parts = new List<string>();
            var message = permission.GetString("message")?.Trim();
            // An engine prompt's message starts with its title line.
            if (!string.IsNullOrEmpty(message))
            {
                if (message!.StartsWith(title!, StringComparison.Ordinal)) message = message.Substring(title!.Length).Trim();
                if (message.Length > 0) parts.Add(message);
            }
            var target = permission.GetString("target")?.Trim();
            if (!string.IsNullOrEmpty(target) && !parts.Any(part => part.Contains(target!))) parts.Add(target!);
            var diff = permission.GetString("diff")?.Trim();
            if (!string.IsNullOrEmpty(diff)) parts.Add(diff!);
            return new RemotePrompt
            {
                Id = approvalId, Kind = RemotePromptKind.Approval, Title = title!, Detail = Excerpt(parts),
                Options = new[]
                {
                    new RemotePromptOption { Id = "allow", Label = PompLanguage.Pick("허용", "Allow"), Style = "primary" },
                    new RemotePromptOption { Id = "deny", Label = PompLanguage.Pick("거부", "Deny"), Style = "danger" },
                },
            };
        }

        /// <summary>A select, confirm or input dialog as the messenger asks it; null for any other (a form, an editor: answered in VS).</summary>
        private static RemotePrompt? DialogPrompt(string dialogId, JObject dialog)
        {
            var method = dialog.GetString("method");
            var title = dialog.GetString("title")?.Trim();
            var message = dialog.GetString("message")?.Trim();
            if (string.IsNullOrEmpty(title)) { title = message; message = null; }
            var prompt = new RemotePrompt { Id = dialogId, Title = string.IsNullOrEmpty(title) ? PompLanguage.Pick("질문", "Question") : title!, Detail = Excerpt(new[] { message }) };
            switch (method)
            {
                case "select":
                    var choices = (dialog["options"] as JArray)?.Where(item => item.Type == JTokenType.String).Select(item => (string)item!).ToList();
                    if (choices == null || choices.Count == 0) return null;
                    prompt.Kind = RemotePromptKind.Select;
                    prompt.Options = choices.Select((label, i) => new RemotePromptOption { Id = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), Label = label }).ToList();
                    return prompt;
                case "confirm":
                    prompt.Kind = RemotePromptKind.Confirm;
                    prompt.Options = new[]
                    {
                        new RemotePromptOption { Id = "yes", Label = PompLanguage.Pick("예", "Yes"), Style = "primary" },
                        new RemotePromptOption { Id = "no", Label = PompLanguage.Pick("아니요", "No") },
                    };
                    return prompt;
                case "input":
                    prompt.Kind = RemotePromptKind.Input;
                    if (prompt.Detail == null && dialog.GetString("placeholder") is string placeholder) prompt.Detail = Excerpt(new[] { placeholder });
                    return prompt;
                default:
                    return null;
            }
        }

        private static string? Excerpt(IEnumerable<string?> parts)
        {
            var text = string.Join("\n", parts.Where(part => !string.IsNullOrWhiteSpace(part))).Trim();
            if (text.Length == 0) return null;
            return text.Length <= PromptDetailChars ? text : text.Substring(0, PromptDetailChars - 1) + "…";
        }

        /// <summary>The hub shows a refusal other than "stale" to the messenger user as it is.</summary>
        private static string InvalidAnswer => PompLanguage.Pick("그 답은 고를 수 없어요.", "That answer is not one of the choices.");

        /// <summary>
        /// Answers what a delivery waits for, through the same checks as an answer on the page. A dialog only a person in VS may answer
        /// (approval-shaped, or any dialog of a read-only message) is refused here too, not only left out of the prompts.
        /// </summary>
        public string? AnswerPrompt(string deliveryId, string promptId, string answer)
        {
            RemotePrompt prompt; RelayDelivery? delivery; PompSession target; RelayUpdate latest; CancellationToken workspace;
            lock (_gate)
            {
                if (_disposed || deliveryId == null || !_remoteRuns.TryGetValue(deliveryId, out var run) || run.Prompt == null || run.Prompt.Id != promptId
                    || !_relays.TryGetValue(run.RelayId, out delivery) || delivery.Target == null || !_channels.ContainsKey(delivery.Target)) return "stale";
                prompt = run.Prompt; target = delivery.Target; latest = delivery.Latest; workspace = _workspaceEpoch.Token;
            }
            string? error;
            switch (prompt.Kind)
            {
                case RemotePromptKind.Approval:
                    if (answer is not ("allow" or "deny")) return InvalidAnswer;
                    if (latest.ApprovalId != promptId) return "stale";
                    error = target.HandleRelayApproval(delivery!.Relay, latest, new JObject { ["action"] = "respond", ["decision"] = answer }, workspace, CancellationToken.None, out _);
                    break;
                case RemotePromptKind.Select:
                case RemotePromptKind.Confirm:
                case RemotePromptKind.Input:
                    DialogAnswer reply;
                    if (prompt.Kind == RemotePromptKind.Select)
                    {
                        var option = prompt.Options.FirstOrDefault(item => item.Id == answer);
                        if (option == null) return InvalidAnswer;
                        reply = new DialogAnswer { Value = option.Label };
                    }
                    else if (prompt.Kind == RemotePromptKind.Confirm)
                    {
                        if (answer is not ("yes" or "no")) return InvalidAnswer;
                        reply = new DialogAnswer { Confirmed = answer == "yes" };
                    }
                    else reply = new DialogAnswer { Value = answer ?? "" };
                    if (latest.DialogId != promptId) return "stale";
                    error = target.HandleRelayDialog(delivery!.Relay, latest, workspace, reply, out _);
                    break;
                default:
                    return "stale";
            }
            return error switch
            {
                null or "stale" => error,
                UiHub.RelayDialogInVs => PompLanguage.Pick("이 질문은 VS에서 답해야 해요.", "This must be answered in VS."),
                _ => InvalidAnswer,
            };
        }

        // ---- the other host functions ---------------------------------------------------------------------------------

        public Task<bool> StopAsync(string root, string sessionId, CancellationToken cancellationToken)
        {
            if (!RemoteRootIs(root) || string.IsNullOrEmpty(sessionId)) return Task.FromResult(false);
            return Task.FromResult(Find(root, sessionId)?.StopRunningReply() ?? false);
        }

        public RemoteSessionStatus? Status(string root, string sessionId)
        {
            if (!RemoteRootIs(root) || string.IsNullOrEmpty(sessionId)) return null;
            var partner = _tabs.Get(root, sessionId);
            var target = new RemoteTarget { Kind = partner.Kind, Id = partner.Kind == "main" ? null : partner.Id };
            var live = Find(root, sessionId);
            if (live != null)
                return new RemoteSessionStatus
                {
                    SessionId = sessionId, Title = live.ConversationName, Target = target, Running = live.ConversationRunning,
                    Waiting = live.ConversationWaiting, Queued = live.QueuedCount, Model = live.ConversationModel, Paused = live.QueuePaused,
                };
            var entry = RecentEntries(root).FirstOrDefault(row => row.GetString("sessionId") == sessionId);
            return entry == null ? null : new RemoteSessionStatus { SessionId = sessionId, Title = EntryTitle(entry), Target = target };
        }

        public IReadOnlyList<RemoteSessionSummary> RecentSessions(string root, RemoteTarget target, int limit)
        {
            if (!RemoteRootIs(root) || target == null || limit <= 0) return Array.Empty<RemoteSessionSummary>();
            var wanted = target.Kind == RemoteTargetKind.Main ? new WorkspacePartners(root, _options).Initial(InitialAgent)
                : new ConversationPartnerPayload { Kind = target.Kind, Id = target.Id };
            if (wanted == null) return Array.Empty<RemoteSessionSummary>();
            var partners = _tabs.All(root);
            return RecentEntries(root).Where(entry =>
            {
                var id = entry.GetString("sessionId");
                if (string.IsNullOrEmpty(id)) return false;
                return partners.TryGetValue(id!, out var partner) && partner.Kind == wanted.Kind && partner.Id == wanted.Id;
            }).Take(limit).Select(entry => new RemoteSessionSummary
            {
                SessionId = entry.GetString("sessionId")!, Title = EntryTitle(entry),
                Modified = DateTimeOffset.TryParse(entry.GetString("modifiedUtc"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : (DateTimeOffset?)null,
            }).ToList();
        }

        /// <summary>The workspace's saved conversations, newest first (none when the list cannot be read).</summary>
        private IEnumerable<JObject> RecentEntries(string root)
        {
            try { return (new RecentSessionStore(_environment.DataDirectory, root).List()["entries"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>(); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { _logger.Warn("The conversation list could not be read: " + ex.Message); return new List<JObject>(); }
        }

        private static string? EntryTitle(JObject entry) => string.IsNullOrWhiteSpace(entry.GetString("title")) ? null : entry.GetString("title");

        public IReadOnlyList<RemoteTargetInfo> Targets(string root)
        {
            if (!RemoteRootIs(root)) return Array.Empty<RemoteTargetInfo>();
            try
            {
                var (roles, teams) = ActiveSession.ConversationPartners();
                return roles.Select(role => new RemoteTargetInfo { Target = new RemoteTarget { Kind = RemoteTargetKind.Agent, Id = role.Id }, Title = role.Title })
                    .Concat(teams.Select(team => new RemoteTargetInfo { Target = new RemoteTarget { Kind = RemoteTargetKind.Team, Id = team.Id }, Title = team.Title })).ToList();
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { _logger.Warn("The agent roles and teams could not be read: " + ex.Message); return Array.Empty<RemoteTargetInfo>(); }
        }

        /// <summary>
        /// The engine's list for <paramref name="root"/>, kept for a minute. With none kept (or an older one) this waits for the engine's answer,
        /// at most <see cref="RemoteModelsWait"/> and as long as the token allows; past that, the list kept for this workspace (possibly none).
        /// An empty answer is never kept; a list asked for another workspace (or before the accounts changed) is never answered.
        /// </summary>
        public async Task<IReadOnlyList<string>> ModelsAsync(string root, CancellationToken cancellationToken)
        {
            Task<IReadOnlyList<string>?> load;
            lock (_gate)
            {
                if (KeptRemoteModelsLocked(root) is { } kept) return kept;
                if (_disposed || !RemoteRootIs(root)) return Array.Empty<string>();
                load = RemoteModelsLoadLocked(root);
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(RemoteModelsWait);
            try
            {
                var models = await load.WithCancellation(deadline.Token).ConfigureAwait(false);
                lock (_gate) return models != null && RemoteRootIs(root) ? models : Array.Empty<string>();
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                lock (_gate) return RemoteRootIs(root) && SameRoot(_remoteModelsRoot, root) ? _remoteModels : Array.Empty<string>();
            }
        }

        /// <summary>The list kept for <paramref name="root"/> while it is less than a minute old and that is still the workspace; else null.</summary>
        private IReadOnlyList<string>? KeptRemoteModelsLocked(string root) =>
            !_disposed && _remoteModels.Count > 0 && DateTimeOffset.UtcNow - _remoteModelsAt < RemoteModelsAge && SameRoot(_remoteModelsRoot, root)
                && RemoteRootIs(root) ? _remoteModels : null;

        /// <summary>
        /// The accounts or model servers changed (a sign-in, a key, a shared server) or the workspace did: the kept list and a question
        /// still going are forgotten, so the next /model asks the engine again.
        /// </summary>
        private void ForgetRemoteModels()
        {
            lock (_gate)
            {
                _remoteModelsGeneration++;
                _remoteModels = Array.Empty<string>(); _remoteModelsRoot = ""; _remoteModelsAt = DateTimeOffset.MinValue;
                _remoteModelsLoad = null;
            }
        }

        public Task<bool> ResumeAsync(string root, string sessionId, CancellationToken cancellationToken)
        {
            if (!RemoteRootIs(root) || string.IsNullOrEmpty(sessionId)) return Task.FromResult(false);
            return Task.FromResult(Find(root, sessionId)?.ResumeQueue() ?? false);
        }

        /// <summary>Asks for the list in the background when none is kept for the workspace (after a delivery, so /model answers at once).</summary>
        private void WarmRemoteModels(string root)
        {
            lock (_gate) if (!_disposed && KeptRemoteModelsLocked(root) == null && RemoteRootIs(root)) RemoteModelsLoadLocked(root);
        }

        /// <summary>
        /// The one question going on for <paramref name="root"/> (started now when none is): never more than one at a time. Its result is null
        /// when it no longer counts (the workspace or the accounts changed meanwhile).
        /// </summary>
        private Task<IReadOnlyList<string>?> RemoteModelsLoadLocked(string root)
        {
            if (_remoteModelsLoad != null && SameRoot(_remoteModelsLoadRoot, root)) return _remoteModelsLoad;
            var generation = ++_remoteModelsGeneration;
            _remoteModelsLoadRoot = root;
            // The engine of a tab of that workspace: the selected one first, else any that runs (all read the same accounts).
            var sessions = _channels.Keys.Where(child => SameRoot(child.ConversationRoot, root)).ToList();
            var preferred = sessions.Contains(_active) && _active.IsEngineRunning ? _active : sessions.FirstOrDefault(child => child.IsEngineRunning) ?? _active;
            return _remoteModelsLoad = Task.Run(() => LoadRemoteModelsAsync(preferred, root, generation));
        }

        private async Task<IReadOnlyList<string>?> LoadRemoteModelsAsync(PompSession session, string root, long generation)
        {
            try
            {
                using var deadline = new CancellationTokenSource(RemoteModelsWait);
                // Waiting is bounded; the start itself is never cancelled from here.
                if (!session.IsEngineRunning) await session.EnsureStartedAsync(CancellationToken.None).WithCancellation(deadline.Token).ConfigureAwait(false);
                var models = await session.AvailableModelsAsync(deadline.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    if (generation != _remoteModelsGeneration || !RemoteRootIs(root) || !SameRoot(session.ConversationRoot, root)) return null;
                    // An empty list (an engine without accounts yet) is answered but never kept: the next question asks again.
                    if (models.Count > 0) { _remoteModels = models; _remoteModelsRoot = root; _remoteModelsAt = DateTimeOffset.UtcNow; }
                    return models;
                }
            }
            catch (Exception ex)
            {
                _logger.Debug("The model list for remote control could not be read: " + ex.Message);
                lock (_gate) return generation == _remoteModelsGeneration && SameRoot(_remoteModelsRoot, root) ? _remoteModels : null;
            }
            finally { lock (_gate) if (generation == _remoteModelsGeneration) _remoteModelsLoad = null; }
        }

        public async Task<string?> SetModelAsync(string root, string sessionId, string model, CancellationToken cancellationToken)
        {
            if (!RemoteRootIs(root)) return PompLanguage.Pick("VS의 작업 영역이 바뀌었어요.", "The workspace in VS changed.");
            var session = string.IsNullOrEmpty(sessionId) ? null : Find(root, sessionId);
            if (session == null) return PompLanguage.Pick("이 대화는 VS에 열려 있지 않아요.", "This conversation is not open in VS.");
            var slash = (model ?? "").IndexOf('/');
            if (slash <= 0 || slash == model!.Length - 1) return PompLanguage.Pick("모델은 공급자/ID 형식으로 적어 주세요.", "Write the model as provider/id.");
            var error = await session.SwitchModelAsync(model.Substring(0, slash).Trim(), model.Substring(slash + 1).Trim(), cancellationToken).ConfigureAwait(false);
            if (error == null) PublishTabs();
            return error;
        }

        public void MarkRemoteSessions(string root, IReadOnlyList<RemoteSessionMark> sessions)
        {
            if (string.IsNullOrEmpty(root)) return;
            var marks = new Dictionary<string, RemoteSessionMark>(StringComparer.Ordinal);
            foreach (var mark in sessions ?? Array.Empty<RemoteSessionMark>())
                if (mark != null && !string.IsNullOrEmpty(mark.SessionId)) marks[mark.SessionId] = mark;
            lock (_gate)
            {
                if (_disposed) return;
                if (marks.Count == 0) _remoteMarks.Remove(RootKey(root)); else _remoteMarks[RootKey(root)] = marks;
            }
            PublishTabs();
        }

        /// <summary>The messenger badges of the tabs of <paramref name="root"/> (PublishTabs).</summary>
        private void ApplyRemoteMarks(string root, IEnumerable<ConversationTabPayload> tabs)
        {
            Dictionary<string, RemoteSessionMark>? marks;
            lock (_gate) _remoteMarks.TryGetValue(RootKey(root), out marks);
            foreach (var tab in tabs)
                tab.Remote = marks != null && marks.TryGetValue(tab.SessionId, out var mark) ? new RemoteTabPayload { Type = mark.ChannelType, Label = mark.ChannelLabel } : null;
        }

        public void PostToPage(string type, JObject payload)
        {
            if (string.IsNullOrEmpty(type) || payload == null) return;
            IUiChannel? page;
            lock (_gate) page = _disposed ? null : _page;
            if (page == null || !page.IsReady) return;
            page.PostAsync(new UiMessage(type, payload)).Forget(_logger, "remote state");
        }

        public void Notify(string level, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            PompSession active;
            lock (_gate) { if (_disposed) return; active = _active; }
            active.PostAutomationNotice(text, level is "warning" or "error" ? level : "info");
        }
    }
}
