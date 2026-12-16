using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Protocol;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        private const string AcpOwnPlanEn = "Other: type your own", AcpOwnPlanKo = "직접 입력";
        private const string AcpDeclinePlanEn = "Make no changes", AcpDeclinePlanKo = "변경하지 않기";

        // Match the native questions.ts card limits. Keep its control rows out of model-supplied
        // titles even with the inline styling understood by RichOptionText.
        private static bool ValidAcpPlan(string plan)
        {
            if (plan.Length is 0 or > 1200 || char.IsWhiteSpace(plan[0]) || char.IsWhiteSpace(plan[plan.Length - 1])) return false;
            var lines = 1;
            foreach (var ch in plan)
            {
                if (ch == '\n')
                {
                    if (++lines > 7) return false;
                }
                else if (char.IsControl(ch) || ch is '\u2028' or '\u2029' || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format) return false;
            }
            var newline = plan.IndexOf('\n');
            if ((newline < 0 ? plan.Length : newline) > 120) return false;
            var title = (newline < 0 ? plan : plan.Substring(0, newline)).Replace("**", "").Replace("`", "").Trim();
            return title.Length != 0 && title is not (AcpOwnPlanEn or AcpOwnPlanKo or AcpDeclinePlanEn or AcpDeclinePlanKo);
        }

        private static List<string> AcpPlanOptions(JObject args)
        {
            const string invalid = "Supply only plans: one to four distinct strings, each with a title of up to 120 characters, at most six detail lines and 1200 characters total, without tabs or other control characters.";
            if (args.Count != 1 || args["plans"] is not JArray plans || plans.Count is < 1 or > 4) throw new ArgumentException(invalid);
            var options = new List<string>(plans.Count + 2);
            foreach (var item in plans)
            {
                if (item.Type != JTokenType.String || (string?)item is not string plan || !ValidAcpPlan(plan) || options.Contains(plan))
                    throw new ArgumentException(invalid);
                options.Add(plan);
            }
            return options;
        }

        private async Task<string?> ChooseAcpEditPlanAsync(JObject args, CancellationToken token)
        {
            const string tool = "choose_edit_plan";
            const int ownPlanChars = 2000;
            var options = AcpPlanOptions(args);
            var own = PompLanguage.Pick(AcpOwnPlanKo, AcpOwnPlanEn);
            var decline = PompLanguage.Pick(AcpDeclinePlanKo, AcpDeclinePlanEn);
            options.Add(own);
            options.Add(decline);

            AcpRun run;
            CancellationTokenSource epoch;
            string? session;
            lock (_stateLock)
            {
                if (_acpRun == null || _unattended || token.IsCancellationRequested) return null;
                run = _acpRun;
                epoch = _epoch;
                session = _info.SessionId;
            }
            bool SameTranscript()
            {
                lock (_stateLock) return epoch == _epoch && session == _info.SessionId;
            }
            bool Current()
            {
                lock (_stateLock) return !token.IsCancellationRequested && run == _acpRun && !run.Turn.StopRequested
                    && !run.Stop.IsCancellationRequested && !_sessionSwitchUncertain && WorkspaceSwitchBlock() == null;
            }

            // Only a fresh, local UiHub request can supply an answer. The hub removes the waiter
            // and dismisses its card on turn/request cancellation, including during a page reload.
            if (!Current()) return null;
            var id = "acp-plan-" + Guid.NewGuid().ToString("N");
            var result = "No edit plan was selected.";
            _ui.Post(UiMessageTypes.ChatToolStart, new ChatToolStartPayload
            {
                ToolCallId = id, ToolName = tool, Args = args, IsHostTool = true,
            }, UiDelivery.Transcript, SameTranscript);
            try
            {
                // As on native, backing out of an empty custom entry returns to the choices.
                for (var round = 0; round < 8 && Current(); round++)
                {
                    var choice = await _ui.RequestDialogAsync(new DialogRequestPayload
                    {
                        RequestId = Guid.NewGuid().ToString("N"), Method = OmpUiMethods.Select, Options = options,
                        Title = PompLanguage.Pick("어떤 방안으로 수정할까요?", "Which edit plan should I implement?"),
                    }, token).ConfigureAwait(false);
                    if (!Current() || choice.Cancelled || choice.Value is not string value || value == decline || !options.Contains(value)) return null;
                    if (value != own)
                    {
                        result = "User-selected edit plan: " + value;
                        return value;
                    }

                    var input = await _ui.RequestDialogAsync(new DialogRequestPayload
                    {
                        RequestId = Guid.NewGuid().ToString("N"), Method = OmpUiMethods.Input,
                        Title = PompLanguage.Pick("원하는 수정 방안을 입력하세요", "Type the edit plan you want"),
                    }, token).ConfigureAwait(false);
                    if (!Current()) return null;
                    if (input.Cancelled || input.Value?.Trim() is not string text || text.Length == 0) continue;
                    var cut = text.Length > ownPlanChars;
                    if (cut) text = text.Substring(0, char.IsHighSurrogate(text[ownPlanChars - 1]) ? ownPlanChars - 1 : ownPlanChars);
                    result = "The user typed their own plan instead of the proposed ones" + (cut ? " (cut to 2000 characters)" : "") + ". Follow it: " + text;
                    return text;
                }
                return null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
            finally
            {
                _ui.Post(UiMessageTypes.ChatToolEnd, new ChatToolEndPayload
                {
                    ToolCallId = id, ToolName = tool, ResultText = result,
                }, UiDelivery.Transcript, SameTranscript);
            }
        }
    }
}
