using System;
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
    public sealed partial class PompConversationHost
    {
        // One serialized operation, not a tab switch followed by setup commands addressed to whichever tab is now active.
        private async Task SolveProblemsAsync(IUiChannel page, PompSession source, JObject args, CancellationToken epoch)
        {
            var id = args.GetString("requestId");
            if (string.IsNullOrWhiteSpace(id) || id!.Length > 128 || id.Any(char.IsControl)) return;
            var reply = new ProblemsReplyPayload { RequestId = id };
            var root = source.ConversationRoot;
            var sourceId = args.GetString("sessionId");
            void CheckSource()
            {
                epoch.ThrowIfCancellationRequested();
                lock (_gate)
                    if (!ReferenceEquals(page, _page) || root.Length == 0 || string.IsNullOrEmpty(sourceId) ||
                        !SameRoot(root, SelectedRoot(source, sourceId)) || !SameRoot(root, args.GetString("root") ?? ""))
                        throw new InvalidOperationException(PompLanguage.Pick("요청한 대화가 바뀌었어요.", "The requesting conversation changed."));
            }
            try
            {
                CheckSource();
                var request = new ProblemsCommandPayload
                {
                    RequestId = id, Action = "solve", Root = root, SessionId = sourceId, Agent = args.GetString("agent"),
                    Provider = args.GetString("provider"), ModelId = args.GetString("modelId"),
                    ThinkingLevel = args.GetString("thinkingLevel"), Text = args.GetString("text"),
                };
                var acp = request.Provider == AcpCatalog.Provider;
                if (request.Agent == null || !AgentRoster.IsValidName(request.Agent) || string.IsNullOrWhiteSpace(request.Text) || request.Text!.Length > 12000 ||
                    request.Text.TrimStart().StartsWith("/", StringComparison.Ordinal) ||
                    !ProviderSetup.ValidNativeModelPart(request.ModelId) || (acp ? AcpCatalog.IsOrchestratorPreset(request.ModelId) : !ProviderSetup.ValidNativeModelPart(request.Provider)) ||
                    (args["thinkingLevel"] != null && request.ThinkingLevel == null) ||
                    request.ThinkingLevel is string level && (acp ? SetupSanitize.Token(level) != level : !ProviderSetup.IsExplicitThinkingLevel(level)))
                    throw new InvalidOperationException(PompLanguage.Pick("에이전트 요청이 올바르지 않아요.", "Invalid agent request."));
                var partner = new ConversationPartnerPayload { Kind = "agent", Id = request.Agent };
                source.CheckConversationPartner(partner);
                var slot = Guid.NewGuid().ToString("N");
                var (target, _) = await OpenChildAsync(root, null, partner, null, epoch, slot,
                    acp: acp, modelId: request.ModelId, explicitModel: true).ConfigureAwait(false);
                var session = target.ConversationId;
                try
                {
                    if (string.IsNullOrEmpty(session) || session == sourceId || !SamePartner(partner, target.ConversationPartner))
                        throw new InvalidOperationException(PompLanguage.Pick("새 대화를 시작하지 못했어요.", "The new conversation did not start."));
                    // The agent extension reads the partner from this manifest. Never send if the binding could not be saved.
                    _tabs.Observe(root, session!, partner, slot);
                    await target.SendProblemsAsync(session!, request, CheckSource, epoch).ConfigureAwait(false);
                    reply.SessionId = session;
                    reply.Ok = true;
                }
                catch
                {
                    RemoveChild(target);
                    if (session != null && session != sourceId) _tabs.Close(root, session);
                    throw;
                }
            }
            catch (Exception ex)
            {
                _logger.Warn("Could not start the problem-solving agent: " + ex.Message);
                reply.Error = ex is InvalidOperationException ? ex.Message : PompLanguage.Pick("에이전트 요청에 실패했어요.", "The agent request failed.");
            }
            PublishTabs();
            lock (_gate) if (_disposed || !ReferenceEquals(page, _page)) return;
            await page.PostAsync(new UiMessage(UiMessageTypes.ProblemsReply, reply)).ConfigureAwait(false);
        }
    }
}
