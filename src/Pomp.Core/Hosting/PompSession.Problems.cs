using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Internal;
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        /// <summary>
        /// Takes its turn in this tab's command queue: the new tab refreshes its tool list there, and a second tool command in between
        /// would drop the result this one waits for.
        /// </summary>
        internal async Task SendProblemsAsync(string session, ProblemsCommandPayload request, Action checkSource, CancellationToken token)
        {
            ExceptionDispatchInfo? failure = null;
            await _commands.Enqueue(async () =>
            {
                try { await SendProblemsInTurnAsync(session, request, checkSource, token).ConfigureAwait(false); }
                catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            }).ConfigureAwait(false);
            failure?.Throw();
        }

        // The host owns this new tab exclusively until admission. Never queue a choice for a later conversation.
        private async Task SendProblemsInTurnAsync(string session, ProblemsCommandPayload request, Action checkSource, CancellationToken token)
        {
            static InvalidOperationException Refused() => new InvalidOperationException(PompLanguage.Pick(
                "선택한 모델이나 추론 수준을 적용하지 못했어요.", "Could not apply the selected model or thinking level."));
            static InvalidOperationException NotSent() => new InvalidOperationException(PompLanguage.Pick(
                "에이전트에게 요청을 보내지 못했어요.", "Could not send the request to the agent."));
            checkSource();
            var level = request.ThinkingLevel;
            if (IsAcp)
            {
                var client = _acpClient ?? throw Refused();
                if (level != null && client.Thinking != level) await client.SetThinkingAsync(level, token).ConfigureAwait(false);
                if (client != _acpClient || client.Model.Id != request.ModelId || level != null && client.Thinking != level) throw Refused();
                PublishAcpInfo();
            }
            else
            {
                // /pomp-partner new also applies the role's defaults. Await it before overriding them on this engine only.
                await ApplyConversationPartnerAsync(session, assigned: true, requireSuccess: true).ConfigureAwait(false);
                var connection = _epochConnection ?? throw Refused();
                var model = await connection.SendCommandAsync(OmpCommands.SetModel(request.Provider!, request.ModelId!), TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
                if (!model.Success) throw Refused();
                if (level != null)
                {
                    var thinking = await connection.SendCommandAsync(OmpCommands.SetThinkingLevel(level), TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                    if (!thinking.Success) throw Refused();
                }
                var result = await connection.SendCommandAsync(OmpCommands.GetState(), TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                if (!result.Success || result.Data is not JObject state) throw NotSent();
                // This tab's engine has only just started and is often not settled yet: a send that skips the queue would be refused.
                state = await WaitForSettledStateAsync(connection, state, token, "Problem request").ConfigureAwait(false);
                if (state.GetBool("isSettled") != true) throw NotSent();
                // A background refresh may still hold an answer from before that. It must not make the conversation busy again.
                lock (_stateLock) _streamingRevision++;
                if (state.GetString("sessionId") != session ||
                    state.GetObject("model") is not JObject selected || selected.GetString("provider") != request.Provider || selected.GetString("id") != request.ModelId ||
                    level != null && state.GetString("thinkingLevel") != level || !ApplyState(state, currentLocked: () => ReferenceEquals(connection, _epochConnection)))
                    throw Refused();
            }
            checkSource();
            long generation;
            Recipient recipient;
            lock (_stateLock)
            {
                if (_partnerSession != session || _partner.Kind != "agent" || _partner.Id != request.Agent || _sessionSwitchUncertain ||
                    _info.Model?.Provider != request.Provider || _info.Model?.Id != request.ModelId || level != null && _info.ThinkingLevel != level) throw Refused();
                generation = _chatStopGeneration;
                recipient = CurrentRecipientLocked();
            }
            var send = new ChatSendPayload { ClientMessageId = "problems-" + request.RequestId, Text = request.Text!, IncludeEditorContext = false };
            if (!await HandleChatSendAsync(send, generation, recipient, token, session, bypassQueue: true).ConfigureAwait(false))
                throw NotSent();
        }
    }
}
