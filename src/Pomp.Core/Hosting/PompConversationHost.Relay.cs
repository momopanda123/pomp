using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Ui;

namespace Pomp.Hosting
{
    // A message to another agent or team (docs/architecture.md §8.3) is delivered to that partner's own conversation tab: the tab that is
    // open for it, else one opened in the background (the visible tab stays). There it is an ordinary message of that tab. The sending
    // conversation is told where the message stands and, once, how it ended.
    public sealed partial class PompConversationHost : IPartnerRelayHost
    {
        /// <summary>Outcomes kept for conversations that are not shown; the oldest give way.</summary>
        private const int MaxRelayBacklog = 100;

        private sealed class RelayDelivery
        {
            public RelayDelivery(PartnerRelay relay)
            {
                Relay = relay;
                Latest = new RelayUpdate { RelayId = relay.Id, Status = "sending", Target = relay.Target };
            }
            public PartnerRelay Relay { get; }
            public PompSession? Target { get; set; }
            public RelayUpdate Latest { get; set; }
            public bool Done => Latest.Terminal;
        }

        private sealed class RelayOutcome
        {
            public string Root { get; set; } = "";
            public string Session { get; set; } = "";
            public RelayUpdate Update { get; set; } = new RelayUpdate();
        }

        private readonly Dictionary<string, RelayDelivery> _relays = new Dictionary<string, RelayDelivery>(StringComparer.Ordinal);
        private readonly List<RelayOutcome> _relayBacklog = new List<RelayOutcome>();

        string? IPartnerRelayHost.Refusal(PompSession source)
        {
            lock (_gate)
            {
                if (_disposed || !_channels.ContainsKey(source)) return PompLanguage.Pick("요청한 대화가 닫혔어요.", "The requesting conversation is closed.");
                if (_root.Length == 0) return PompLanguage.Pick("연결된 작업 영역이 없어요.", "No workspace is connected.");
                if (_workspaceEpoch.IsCancellationRequested || !SameRoot(source.ConversationRoot, _root))
                    return PompLanguage.Pick("작업 영역이 바뀌는 중이에요.", "The workspace is changing.");
            }
            return null;
        }

        void IPartnerRelayHost.Deliver(PompSession source, PartnerRelay relay)
        {
            var delivery = new RelayDelivery(relay);
            lock (_gate) _relays[relay.Id] = delivery;
            // With the tab commands: a tab is never opened twice, and messages to one partner arrive in the order they were sent.
            var model = source.AcpModelId;
            _tabCommands.Enqueue(() => DeliverRelayAsync(delivery, model)).Forget(_logger, "message to another conversation tab");
        }

        RelayUpdate? IPartnerRelayHost.StatusOf(string root, string sourceSession, string relayId)
        {
            lock (_gate)
                return _relays.TryGetValue(relayId, out var delivery) && !delivery.Done
                    && delivery.Relay.SourceSession == sourceSession && SameRoot(delivery.Relay.Root, root)
                    ? delivery.Latest
                    : null;
        }

        IReadOnlyList<RelayUpdate> IPartnerRelayHost.LiveFor(string root, string sourceSession)
        {
            lock (_gate) return _relays.Values.Where(delivery => delivery.Relay.SourceSession == sourceSession && SameRoot(root, delivery.Relay.Root))
                .Select(delivery => delivery.Latest).ToList();
        }

        // Neither tab commands nor engine commands: the recipient may be waiting for this very decision before
        // acknowledging its prompt. The live delivery identifies the recipient; the page cannot select a process by id.
        private void RouteRelayApproval(PompSession source, JObject args)
        {
            var page = source.RelayApprovalPage;
            var sourceId = args.GetString("sourceSessionId");
            var session = args.GetString("sessionId");
            var relayId = args.GetString("relayId");
            var approvalId = args.GetString("approvalId");
            var requestId = args.GetString("requestId");
            var reply = new JObject { ["requestId"] = requestId, ["relayId"] = relayId, ["approvalId"] = approvalId,
                ["sourceSessionId"] = sourceId, ["sessionId"] = session };
            string? selected;
            PompSession? recipient = null;
            RelayDelivery? delivery = null;
            RelayUpdate? update = null;
            CancellationToken workspace = default;
            lock (_gate)
            {
                if (_disposed || !ReferenceEquals(_active, source)) return;
                selected = source.ConversationId;
                if (!string.IsNullOrEmpty(requestId) && relayId != null && approvalId != null && session != null && sourceId != null &&
                    sourceId == selected && args.GetString("root") == _root && !_workspaceEpoch.IsCancellationRequested &&
                    source.CanRequestRelayApproval(sourceId, _root) && _relays.TryGetValue(relayId, out delivery) &&
                    delivery.Relay.SourceSession == sourceId && SameRoot(delivery.Relay.Root, _root) && delivery.Target != null &&
                    _channels.ContainsKey(delivery.Target) && delivery.Latest.SessionId == session && delivery.Latest.ApprovalId == approvalId)
                {
                    recipient = delivery.Target; update = delivery.Latest; workspace = _workspaceEpoch.Token;
                }
            }
            JObject? permission = null;
            var error = recipient == null ? "stale" : recipient.HandleRelayApproval(delivery!.Relay, update!, args, workspace, page, out permission);
            if (permission != null && update!.Superseded) { permission = null; error = "stale"; }
            reply["ok"] = error == null;
            if (error != null) reply["error"] = error;
            if (permission != null) reply["permission"] = permission;
            source.PostRelayApprovalReply(selected, reply, page);
        }

        IReadOnlyList<RelayUpdate> IPartnerRelayHost.TakeBacklog(string root, string sessionId)
        {
            lock (_gate)
            {
                var mine = _relayBacklog.Where(outcome => outcome.Session == sessionId && SameRoot(outcome.Root, root)).ToList();
                foreach (var outcome in mine) _relayBacklog.Remove(outcome);
                return mine.Select(outcome => outcome.Update).ToList();
            }
        }

        private bool HasRelayBacklog() { lock (_gate) return _relayBacklog.Count > 0; }

        private async Task DeliverRelayAsync(RelayDelivery delivery, string? model)
        {
            var relay = delivery.Relay;
            try
            {
                string root; CancellationToken epoch;
                lock (_gate)
                {
                    if (_disposed) throw new ObjectDisposedException(nameof(PompConversationHost));
                    if (delivery.Done) return;
                    root = _root; epoch = _workspaceEpoch.Token;
                }
                if (epoch.IsCancellationRequested || !SameRoot(relay.Root, root))
                    throw new InvalidOperationException(PompLanguage.Pick("작업 영역이 바뀌었어요.", "The workspace changed."));
                // The canonical Default conversation has its own manifest field, not a partner row (or an additional POMP tab). One named by
                // its id goes to the default agent when it is restored, as from the conversation list; without any agent it stays as it is.
                var named = relay.TargetSession != null && relay.Target.Kind == "main";
                var partner = named ? InitialPartner(root) ?? relay.Target
                    : relay.Target.Kind == "main" ? RequireDefaultPartner(root) : relay.Target;
                var id = relay.TargetSession ?? _tabs.OpenSession(root, partner) ?? MostRecent(root, partner);
                // A conversation named by its id works in the background: its partner's tab keeps the conversation it shows.
                if (relay.TargetSession != null && Find(root, relay.TargetSession) == null) EnsureBackgroundCapacity(root);
                var inheritAcp = !relay.FromHook && relay.RunAccess == null && relay.SourceSession is not (AutomationSource or RemoteSource);
                var acp = inheritAcp && id == null && model != null && PompSession.InheritAcp(root, _options, partner);
                var (target, created) = await OpenChildAsync(root, id, partner, null, epoch,
                    acp: acp, modelId: acp ? model : null, allowAcp: true, background: relay.TargetSession != null).ConfigureAwait(false);
                // A live conversation keeps the partner it has.
                relay.Target = named && !created ? target.ConversationPartner : partner;
                // Without a partner only a message to the conversation itself is taken.
                if (relay.Target.Kind == "main") relay.Send.Main = true;
                try
                {
                    epoch.ThrowIfCancellationRequested();
                    if (target.ConversationId == relay.SourceSession) throw new InvalidOperationException(PompLanguage.Pick("보내는 탭과 받는 탭이 같아요.", "The sending and receiving tabs are the same."));
                    if (relay.TargetSession != null)
                    {
                        if (target.ConversationId != relay.TargetSession)
                            throw new InvalidOperationException(PompLanguage.Pick("요청한 대화를 복원하지 못했어요.", "The requested conversation was not restored."));
                        if (created) lock (_gate) DemoteToBackgroundLocked(target, root, relay.Target);
                    }
                    else if (target.ConversationId is string targetId) _tabs.Observe(root, targetId, created ? relay.Target : null);
                }
                catch { if (created) RemoveChild(target); throw; }
                PublishTabs();
                lock (_gate)
                {
                    if (delivery.Done) return;
                    if (!_channels.ContainsKey(target)) throw new InvalidOperationException(PompLanguage.Pick("받는 탭이 닫혔어요.", "That tab was closed."));
                    delivery.Target = target;
                }
                ForwardRelay(delivery, new RelayUpdate { RelayId = relay.Id, Status = "delivered", SessionId = target.ConversationId });
                target.AcceptRelay(relay);
            }
            catch (OperationCanceledException)
            {
                ForwardRelay(delivery, new RelayUpdate { RelayId = relay.Id, Status = "failed", RejectedClientMessageId = relay.SourceClientMessageId,
                    Error = PompLanguage.Pick("작업 영역이 바뀌었어요.", "The workspace changed.") });
            }
            catch (Exception ex)
            {
                _logger.Warn("A message could not be delivered to another conversation tab: " + ex.Message);
                ForwardRelay(delivery, new RelayUpdate { RelayId = relay.Id, Status = "failed", RejectedClientMessageId = relay.SourceClientMessageId, Error = ex.Message });
            }
        }

        /// <summary>The receiving conversation reports a state of the message, or its end.</summary>
        private void OnRelayChanged(object? sender, RelayChangedEventArgs e)
        {
            RelayDelivery? delivery;
            lock (_gate) _relays.TryGetValue(e.Update.RelayId, out delivery);
            if (delivery != null && ReferenceEquals(sender, delivery.Target)) ForwardRelay(delivery, e.Update);
        }

        /// <summary>The tab a message went to is gone (closed, another workspace, the window closes): the message ends there.</summary>
        private void StopRelaysTo(PompSession target)
        {
            RelayDelivery[] open;
            lock (_gate) open = _relays.Values.Where(delivery => ReferenceEquals(delivery.Target, target) && !delivery.Done).ToArray();
            foreach (var delivery in open)
                ForwardRelay(delivery, new RelayUpdate
                {
                    RelayId = delivery.Relay.Id, Status = "stopped",
                    Error = PompLanguage.Pick("받는 탭이 닫혔어요.", "That tab was closed."),
                });
        }

        /// <summary>
        /// To the conversation that sent the message, when it is shown by a live child. A state that cannot be shown is dropped (the next
        /// one or a restore tells it again); an outcome waits until that conversation is shown again in this window.
        /// </summary>
        private void ForwardRelay(RelayDelivery delivery, RelayUpdate update)
        {
            var relay = delivery.Relay;
            update.Target = relay.Target; update.RunId = relay.RunId; update.FromHook = relay.FromHook;
            PompSession? source;
            lock (_gate)
            {
                var previous = delivery.Latest;
                if (_disposed || delivery.Done || (!update.Terminal && update.Revision < previous.Revision)) return;
                update.SessionId ??= previous.SessionId;
                previous.Superseded = true;
                delivery.Latest = update;
                if (update.Terminal) _relays.Remove(relay.Id);
                source = _channels.Keys.FirstOrDefault(session => session.ConversationId == relay.SourceSession && SameRoot(session.ConversationRoot, relay.Root));
            }
            // An automation run's message: no conversation sent it, its run history row follows it.
            if (relay.SourceSession == AutomationSource) { OnAutomationRelay(relay, update); return; }
            // A messenger's message: the remote channel hub follows it.
            if (relay.SourceSession == RemoteSource) { OnRemoteRelay(delivery, update); return; }
            if (source != null && source.ApplyRelayUpdate(relay.SourceSession, update)) return;
            if (!update.Terminal) return;
            KeepRelayOutcome(relay.Root, relay.SourceSession, update);
            // It may have become showable between the attempt and the note.
            source?.PullRelayBacklog();
        }

        private void KeepRelayOutcome(string root, string session, RelayUpdate update)
        {
            lock (_gate)
            {
                _relayBacklog.Add(new RelayOutcome { Root = root, Session = session, Update = update });
                if (_relayBacklog.Count > MaxRelayBacklog) _relayBacklog.RemoveAt(0);
            }
        }
    }
}
