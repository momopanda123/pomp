using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        // A team tab can also run ordinary prompts, and a membersOnly=false team may spawn outsiders.
        // Neither a tab label nor a nickname matching a role name proves membership.
        private sealed class PeerDispatch
        {
            public PeerDispatch(string root, string session, string team, OmpConnection origin, HashSet<string> roles, string prompt)
            { Root = root; Session = session; Team = team; Origin = origin; Roles = roles; Prompt = prompt; }
            public readonly string Root, Session, Team, Prompt;
            public readonly OmpConnection Origin;
            public readonly HashSet<string> Roles;
            public readonly Dictionary<string, string> Members = new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly Dictionary<string, long> LastResults = new Dictionary<string, long>(StringComparer.Ordinal);
        }

        private PeerDispatch? _peerDispatch;

        private void BeginPeerDispatchLocked(TurnState turn, string session)
        {
            var previous = _peerDispatch;
            _peerDispatch = null;
            if (_workingDirectory.Length == 0 || session.Length == 0 || turn.Team == null || turn.TeamMembers == null || turn.TeamConnection == null
                || _partnerSession != session || _partner.Kind != "team" || _partner.Id != turn.Team || !_turns.ContainsKey(turn.PromptId)) return;
            var dispatch = new PeerDispatch(_workingDirectory, session, turn.Team, turn.TeamConnection, turn.TeamMembers, turn.PromptId);
            // TeamContinuation pruned this list before dispatch. A continued member has no new started event.
            if (_teamInstances.TryGetValue(turn.Team, out var continued))
                foreach (var pair in continued)
                    if (pair.Value != "Main" && dispatch.Roles.Contains(pair.Key)
                        && (pair.Value.IndexOf('.') < 0 || previous != null && previous.Members.TryGetValue(pair.Value, out var role) && role == pair.Key))
                        dispatch.Members[pair.Value] = pair.Key;
            _peerDispatch = dispatch;
        }

        private bool PeerOwnerLocked(PeerDispatch owner, OmpConnection? origin) => ReferenceEquals(origin, owner.Origin)
            && ReferenceEquals(origin, _epochConnection) && !owner.Origin.IsClosed && !_epoch.IsCancellationRequested
            && !_sessionSwitchUncertain && _recoveryStatus == "ready" && Volatile.Read(ref _workspaceSwitching) == 0
            && owner.Root == _workingDirectory && owner.Session == _info.SessionId && owner.Session == _partnerSession
            && _partner.Kind == "team" && _partner.Id == owner.Team;

        private bool PeerTurnActiveLocked(PeerDispatch dispatch) =>
            _turns.Count == 0 ? !_chatEngineSettled : _turns.ContainsKey(dispatch.Prompt);

        private void ObserveTeamMember(OmpConnection? origin, JObject job)
        {
            lock (_stateLock)
            {
                var dispatch = _peerDispatch;
                if (dispatch == null || !PeerOwnerLocked(dispatch, origin) || (string?)job["status"] != "started"
                    || job["id"] is not JValue { Type: JTokenType.String } nick || job["agent"] is not JValue { Type: JTokenType.String } agent) return;
                // Do not enroll a job from later housekeeping, an ordinary turn, or another
                // dispatch. A local slash command may finish before its admitted work settles.
                if (!PeerTurnActiveLocked(dispatch)) return;
                var id = (string)nick!; var role = (string)agent!;
                if (id == "Main" || !AgentInstanceId.IsMatch(id) || char.IsControl(id[id.Length - 1]) || !dispatch.Roles.Contains(role)) return;
                // A dotted id belongs to its parent, not to the namesake top-level job. Require that parent
                // to have been admitted too; never infer a role by splitting an observed message nickname.
                var dot = id.LastIndexOf('.');
                if (dot >= 0 && !dispatch.Members.ContainsKey(id.Substring(0, dot))) return;
                dispatch.Members[id] = role;
            }
        }

        private void ObserveTeamMessage(OmpFrame frame)
        {
            var origin = _bridge.OriginOf(frame);
            PeerDispatch owner; ChatTeamMessagePayload exchange;
            lock (_stateLock)
            {
                if (_peerDispatch is not PeerDispatch dispatch || !PeerOwnerLocked(dispatch, origin)) return;
                if (frame.Json["message"] is not JObject message || (string?)message["role"] != "custom" || (string?)message["customType"] != "irc:relay"
                    || message["display"]?.Type != JTokenType.Boolean || !(bool)message["display"]! || (string?)message["attribution"] != "agent"
                    || MessageTimestamp(message) is not long stamp || message["details"] is not JObject details
                    || details["from"] is not JValue { Type: JTokenType.String } from || details["to"] is not JValue { Type: JTokenType.String } to
                    || details["body"] is not JValue { Type: JTokenType.String } body || string.IsNullOrWhiteSpace((string?)body)) return;
                var sender = (string)from!; var recipient = (string)to!;
                if (sender == recipient || !dispatch.Members.TryGetValue(sender, out var fromRole) || !dispatch.Members.TryGetValue(recipient, out var toRole)) return;
                owner = dispatch;
                exchange = new ChatTeamMessagePayload { Id = Guid.NewGuid().ToString("N"), TeamId = owner.Team, From = sender, To = recipient,
                    Text = (string)body!, FromRole = fromRole, ToRole = toRole, Timestamp = stamp };
            }
            // Capture for the owner even with no page, including just before an interrupt. Never send
            // a prompt/command to the engine or tie delivery to a page/request cancellation token.
            try { TeamMessageJournal.Append(owner.Root, owner.Session, exchange); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            { _logger.Warn("Could not save the team exchange: " + ex.Message); }
            PostTeamMessage(owner, exchange);
        }

        private void PostTeamMessage(PeerDispatch owner, ChatTeamMessagePayload exchange)
        {
            _ui.Post(UiMessageTypes.ChatTeamMessage, exchange, UiDelivery.Transcript, () =>
            { lock (_stateLock) return PeerOwnerLocked(owner, owner.Origin); });
        }
    }
}
