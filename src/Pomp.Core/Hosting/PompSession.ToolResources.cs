using System;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Ui;

namespace Pomp.Hosting
{
    /// <summary>Project hook files (<c>.pomp/hooks/*.md</c>) edited from the Tools tab.</summary>
    public sealed partial class PompSession
    {
        private HooksStatePayload _hooksView = new HooksStatePayload();

        /// <summary>Hooks belong to a workspace: without one the list is empty and nothing can be written.</summary>
        private HookCatalog HookFiles() { lock (_stateLock) return new HookCatalog(_workingDirectory); }

        private HooksStatePayload HooksView() { lock (_stateLock) return _hooksView; }

        private void PublishHooks() { lock (_resourcePublishLock) _ui.Post(UiMessageTypes.HooksState, HooksView(), UiDelivery.State); }

        /// <summary>Also after a project policy change: the list says whether hooks can run at all.</summary>
        private void RefreshHooks()
        {
            HooksStatePayload view;
            try { view = HookFiles().View(); }
            catch (Exception ex) { view = new HooksStatePayload(); view.Diagnostics.Add(ResourceError(ex)); }
            lock (_stateLock) _hooksView = view;
            PublishHooks();
        }

        /// <summary>Hook files only: running a hook still needs the conversation switch, a valid project policy and a one-time approval.</summary>
        private async Task HandleHooksAsync(JObject payload)
        {
            var id = payload.GetString("requestId") ?? ""; string? error = null;
            try
            {
                var command = new UiMessage("", payload).PayloadAs<HooksCommandPayload>() ?? throw new ArgumentException(); string? open = null;
                if (command.Action != "refresh" && ResourcesBusy()) throw new InvalidOperationException(ResourceBusyMessage());
                if (command.Action == "create") HookFiles().Create(command.Name ?? "", command.Hook);
                else if (command.Action == "update") HookFiles().Update(command.Id ?? "", command.ExpectedHash, command.Hook);
                else if (command.Action == "setEnabled") HookFiles().SetEnabled(command.Id ?? "", command.ExpectedHash, command.Enabled ?? throw new ArgumentException(PompLanguage.Pick("켜기 또는 끄기를 고르지 않았어요.", "No on/off value was chosen.")));
                else if (command.Action == "delete") HookFiles().Delete(command.Id ?? "", command.ExpectedHash);
                else if (command.Action == "open") open = HookFiles().FileOf(command.Id ?? "");
                else if (command.Action != "refresh") throw new ArgumentException(PompLanguage.Pick("알 수 없는 훅 동작이에요.", "Unknown hooks action."));
                RefreshHooks();
                if (open != null) await OpenResourceAsync(open, "open hook", PompLanguage.Pick("훅 파일을 VS 편집기에서 열지 못했어요.", "Could not open the hook in the VS editor.")).ConfigureAwait(false);
            }
            catch (Exception ex) { error = ResourceError(ex); }
            _ui.Post(UiMessageTypes.HooksReply, new UiCommandReplyPayload { RequestId = id, Ok = error == null, Error = error }, UiDelivery.State);
        }

        private async Task OpenResourceAsync(string file, string what, string failure)
        {
            ProjectData.CheckDirectPath(file);
            if (!File.Exists(file)) throw new FileNotFoundException(PompLanguage.Pick("파일이 더 이상 없어요.", "The file no longer exists."));
            var opened = await AdapterGuard.TryRunAsync(token => _adapters.Editor.OpenDocumentAsync(file, null, token), _options.AdapterTimeout, _logger, what, _disposeCts.Token).ConfigureAwait(false);
            if (!opened.Succeeded || !opened.Value) throw new InvalidOperationException(failure);
        }
    }
}
