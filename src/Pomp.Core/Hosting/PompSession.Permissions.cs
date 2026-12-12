using System;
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
        /// <summary>The shared, applied setting is read for each new approval; a dialog already on screen keeps its own answer.</summary>
        private async Task HandlePermissionModeAsync(JObject args)
        {
            var requestId = args.GetString("requestId") ?? string.Empty;
            string? error = null;
            try
            {
                if (!OmpApprovalModeExtensions.TryParseUiValue(args.GetString("mode"), out var wanted))
                    throw new InvalidOperationException(PompLanguage.Pick("권한 모드 값이 올바르지 않아요.", "The permission mode is invalid."));
                if (!(_settings is IApprovalModeWriter writer))
                    throw new InvalidOperationException(PompLanguage.Pick("권한 모드를 바꿀 수 없어요.", "The permission mode cannot be changed."));
                var previous = _settings.ApprovalMode;
                if (wanted != previous)
                {
                    await writer.SetApprovalModeAsync(wanted, _disposeCts.Token).ConfigureAwait(false);
                    _logger.Info("Approval mode set to " + wanted + " from the chat window (" + previous + " before).");
                }
            }
            catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                _logger.Warn("Permission mode change refused: " + ex.Message);
            }

            _ui.Post(UiMessageTypes.PermissionModeResult, new PermissionModeResultPayload { RequestId = requestId, Ok = error == null, Mode = _settings.ApprovalMode, Error = error }, UiDelivery.State);
        }
    }
}
