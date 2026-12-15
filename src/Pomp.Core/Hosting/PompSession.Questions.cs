using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        private volatile bool _questionPolicyInstalled;
        private bool _questionPolicyFailed;
        /// <summary>An automation run's tab (set before its engine starts): Q&amp;A stays off there, whatever the shared preference says.</summary>
        private volatile bool _unattended;
        // ACP owns its card in the host, independently of the optional native guard. Reading a
        // missing preference is OFF; only native guard installation initializes a default.
        private bool QuestionPolicyAvailable => ((IsAcp || AcpSelected) ? _acpClient != null : _questionPolicyInstalled)
            && ChatBridgeState == BridgeState.Running;
        private bool QuestionsEnabled => !_unattended && QuestionPolicyAvailable && ChatQuestionPreference.Enabled(_environment.DataDirectory);

        /// <summary>Marks this conversation as an automation run's, before its engine starts: its engine gets no Q&amp;A edit-plan card or question dialogs.</summary>
        internal void PrepareUnattended() => _unattended = true;

        private IReadOnlyList<string> ConfigureQuestionPolicy(IReadOnlyList<string> extensions, string directory)
        {
            _questionPolicyInstalled = !_questionPolicyFailed && OmpExtensionArguments.ContainsModule(_environment.ExtensionDirectory, ChatQuestionPreference.Module);
            if (_questionPolicyInstalled)
            {
                try { ChatQuestionPreference.Initialize(directory, true); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
                {
                    _logger.Warn("Could not initialize interactive question policy: " + ex.Message);
                    _questionPolicyInstalled = false;
                }
            }
            if (!_questionPolicyInstalled)
            {
                // No optional package or a broken installation: keep prompts working with the built-in ask tool denied.
                return new[] { "--append-system-prompt", ChatQuestionPreference.TextOnlyInstruction }.Concat(extensions).ToArray();
            }
            if (extensions.Count != 0) return extensions;
            // Do not turn the optional package back on. Load only the bridge's question policy; discovery is a separate setting.
            var package = OmpExtensionArguments.FindPackageDirectory(_environment.ExtensionDirectory)!;
            return new[] { "-e", Path.Combine(package, "extensions", "questions.ts") };
        }

        private async Task VerifyQuestionPolicyAsync(OmpConnection connection, CancellationToken token)
        {
            if (!_questionPolicyInstalled) return;
            try { await RequireEngineCommandsAsync(connection, token, ChatQuestionPreference.Capability).ConfigureAwait(false); }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                // No inference has been admitted yet. The bridge retries startup with native ask denial rather than trust uninstalled hooks.
                _questionPolicyFailed = true;
                throw new InvalidOperationException(PompLanguage.Pick("질문 정책을 확인하지 못해 텍스트 질문 모드로 연결해요.", "The question policy could not be verified; reconnecting in text-only question mode."), ex);
            }
        }

        private void HandleChatQuestions(JObject args)
        {
            var result = new JObject { ["requestId"] = args["requestId"], ["root"] = args["root"], ["sessionId"] = args["sessionId"] };
            try
            {
                lock (_stateLock)
                {
                    if (args["enabled"]?.Type != JTokenType.Boolean || string.IsNullOrWhiteSpace(args.GetString("requestId")))
                        throw new InvalidOperationException(PompLanguage.Pick("질문 설정 요청이 올바르지 않아요.", "Invalid question preference request."));
                    if (args.GetString("root") != _workingDirectory || string.IsNullOrEmpty(_info.SessionId) || args.GetString("sessionId") != _info.SessionId || _sessionSwitchUncertain || WorkspaceSwitchBlock() != null)
                        throw new InvalidOperationException(PompLanguage.Pick("대화가 바뀌었거나 복원 중이에요.", "The conversation changed or is recovering."));
                    if (!QuestionPolicyAvailable)
                        throw new InvalidOperationException(PompLanguage.Pick("대화형 질문 구성 요소를 사용할 수 없어요.", "The interactive question policy is unavailable."));
                    // Native calls consult the file at admission. ACP snapshots it for the entire turn;
                    // a change from another conversation takes effect here on the next turn.
                    if ((IsAcp || AcpSelected) && ChatRunBusyLocked()) throw new InvalidOperationException(ModeBusyMessage);
                    ChatQuestionPreference.Set(_environment.DataDirectory, (bool)args["enabled"]!);
                }
                result["ok"] = true;
                ChatQuestionPreference.Publish(_environment.DataDirectory);
            }
            catch (Exception ex) { result["ok"] = false; result["error"] = ex.Message; }
            result["enabled"] = QuestionsEnabled;
            _ui.Post(UiMessageTypes.ChatQuestionsResult, result, UiDelivery.State);
        }

        private void OnChatQuestionPreferenceChanged(string directory)
        {
            if (!string.Equals(directory, _environment.DataDirectory, StringComparison.OrdinalIgnoreCase)) return;
            RefreshAcpBrief();
            PostHelloIfChanged();
        }
    }
}
