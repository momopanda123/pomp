using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Protocol;

namespace Pomp.Hosting
{
    // What the conversation host needs of one conversation for messenger remote control (docs/remote-channels.md "그 밖의 호스트 기능").
    public sealed partial class PompSession
    {
        /// <summary>The conversation's engine runs (it can answer commands).</summary>
        internal bool IsEngineRunning => _bridge.State == BridgeState.Running;

        /// <summary>Messages waiting in this conversation's queue.</summary>
        internal int QueuedCount { get { lock (_stateLock) return _chatQueue.Count; } }

        /// <summary>The conversation's model as "provider/id", or null before the engine reported one.</summary>
        internal string? ConversationModel
        {
            get { lock (_stateLock) return _info.Model is { } model && !string.IsNullOrEmpty(model.Provider) && !string.IsNullOrEmpty(model.Id) ? model.Provider + "/" + model.Id : null; }
        }

        /// <summary>The agent roles and teams a message can go to (as <see cref="CheckRelayTarget"/> accepts them), with their titles.</summary>
        internal (IReadOnlyList<(string Id, string Title)> Roles, IReadOnlyList<(string Id, string Title)> Teams) ConversationPartners()
        {
            var roster = GetAgentRoster();
            var roles = roster.ListRoles();
            return (
                roles.Where(role => !role.Shadowed && string.IsNullOrEmpty(role.Error) && AgentRoster.IsValidName(role.Name))
                    .Select(role => (role.Name, string.IsNullOrWhiteSpace(role.Title) ? role.Name : role.Title)).ToList(),
                roster.ListTeams(roles).Where(team => !team.Shadowed && string.IsNullOrEmpty(team.Error))
                    .Select(team => (team.Id, string.IsNullOrWhiteSpace(team.Title) ? team.Id : team.Title)).ToList());
        }

        /// <summary>Stops the running reply like the stop button; false when nothing runs.</summary>
        internal bool StopRunningReply()
        {
            if (!ConversationRunning) return false;
            QueueChatStop().Forget(_logger, "remote stop");
            return true;
        }

        /// <summary>Stops any active work in a background conversation (reply, pending approval/dialog, queued messages, goal, terminal).</summary>
        internal bool StopBackgroundWork()
        {
            var hadQueue = false;
            lock (_stateLock)
            {
                if (_chatQueue.Count > 0)
                {
                    _chatQueue.Clear();
                    _queueSession = null;
                    hadQueue = true;
                }
            }
            if (hadQueue) PublishChatQueue();
            if (!ConversationRunning && !ConversationWaiting && !HasWorkAtRisk && !hadQueue) return false;
            QueueChatStop().Forget(_logger, "background stop");
            return true;
        }

        /// <summary>The models this conversation's engine can switch to, as "provider/id"; throws when it cannot tell.</summary>
        internal async Task<IReadOnlyList<string>> AvailableModelsAsync(CancellationToken token)
        {
            if (_bridge.State != BridgeState.Running) throw new InvalidOperationException("The engine is not running.");
            var response = await _bridge.SendCommandAsync(OmpCommands.GetAvailableModels(), TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
            if (!response.Success) throw new InvalidOperationException("The model list could not be loaded.");
            var rows = response.Data is JArray array ? array : (response.Data as JObject)?["models"] as JArray;
            return (rows ?? new JArray()).OfType<JObject>()
                .Select(row => (Provider: row.GetString("provider"), Id: row.GetString("id")))
                .Where(model => ModelPart(model.Provider) && !AcpCatalog.IsReserved(model.Provider) && ModelPart(model.Id))
                .Select(model => model.Provider + "/" + model.Id).Distinct(StringComparer.Ordinal).ToList();
        }

        /// <summary>Switches this conversation's model like the model picker; null when done, else why not (localized).</summary>
        internal async Task<string?> SwitchModelAsync(string provider, string id, CancellationToken token)
        {
            if (!ModelPart(provider) || !ModelPart(id)) return PompLanguage.Pick("모델은 공급자/ID 형식으로 적어 주세요.", "Write the model as provider/id.");
            if (AcpCatalog.IsReserved(provider)) return PompLanguage.Pick("이 공급자는 원격 대화에 사용할 수 없어요.", "This provider cannot be used in remote conversations.");
            if (_bridge.State != BridgeState.Running) return PompLanguage.Pick("이 대화의 엔진이 실행 중이 아니에요.", "This conversation's engine is not running.");
            try
            {
                var response = await _bridge.SendCommandAsync(OmpCommands.SetModel(provider, id), TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
                if (!response.Success) return PompLanguage.Pick("그 모델을 선택하지 못했어요.", "That model could not be selected.");
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _logger.Warn("A remote model switch failed: " + ex.Message);
                return PompLanguage.Pick("그 모델을 선택하지 못했어요.", "That model could not be selected.");
            }
            RequestInfoRefresh();
            return null;
        }

        private static bool ModelPart(string? value) =>
            !string.IsNullOrEmpty(value) && value!.Length <= 200 && !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c));
    }
}
