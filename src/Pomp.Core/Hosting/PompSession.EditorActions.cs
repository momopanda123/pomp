using System;
using System.Collections.Generic;
using System.Linq;
using Pomp.Ui;

namespace Pomp.Hosting
{
    // The editor's POMP menu (explain, review, ask, add file): it fills the chat input through the page, so a message goes the usual way.
    public sealed partial class PompSession
    {
        private ComposerPrefillPayload? _pendingPrefill;
        private DateTime _pendingPrefillAt;
        private WorkOpenPayload? _pendingWorkOpen;
        private DateTime _pendingWorkOpenAt;

        /// <summary>
        /// Puts <paramref name="prefill"/> into the chat input. A page that is not ready yet (the tool window was just opened) gets it with its
        /// <c>ui/ready</c> snapshot, if that comes within a minute.
        /// </summary>
        /// <returns>False if the captured conversation changed before this request could be accepted.</returns>
        public bool PrefillComposer(ComposerPrefillPayload prefill)
        {
            if (prefill == null) throw new ArgumentNullException(nameof(prefill));
            string? sessionId;
            lock (_stateLock)
            {
                sessionId = _info.SessionId;
                if ((_sessionSwitchUncertain && sessionId != null) ||
                    (prefill.SessionId != null && prefill.SessionId != (sessionId ?? string.Empty))) return false;
            }
            var reference = prefill.CodeReference;
            if (reference != null && !reference.IsValid())
                throw new ArgumentException(PompLanguage.Pick("코드 참조의 경로, 범위 또는 길이가 올바르지 않아요.", "The code reference has an invalid path, range or length."), nameof(prefill));
            var requested = prefill.RequestFiles?.Select(file => new ChatAttachment { Path = file?.FullPath! }).ToList();
            PromptDisplay.ValidateRequestFiles(requested);
            var bounded = new ComposerPrefillPayload
            {
                SessionId = sessionId,
                Text = prefill.Text == null ? null : prefill.Text.Length <= 4000 ? prefill.Text : prefill.Text.Substring(0, 4000),
                CodeReference = reference,
                Files = prefill.Files?.Where(file => file != null && file.FullPath.Length > 0 && file.FullPath.Length <= 1024 && file.Path.Length <= 1024).ToList(),
                RequestFiles = prefill.RequestFiles?.Select(file => new ComposerPrefillFile { FullPath = file.FullPath, Path = string.IsNullOrEmpty(file.Path) || file.Path.Length > 4096 ? file.FullPath : file.Path }).ToList(),
                IncludeEditorContext = requested?.Count > 0 ? false : prefill.IncludeEditorContext,
                Send = reference == null && !(requested?.Count > 0) && prefill.Send,
                Target = prefill.Target != null && (prefill.Target.Kind == "agent" || prefill.Target.Kind == "team") && prefill.Target.Id.Length > 0 && prefill.Target.Id.Length <= 200
                    ? new ComposerPrefillTarget { Kind = prefill.Target.Kind, Id = prefill.Target.Id } : null,
            };
            bounded.PickTarget = prefill.PickTarget && bounded.Target == null;
            if (System.Text.Encoding.UTF8.GetByteCount(Pomp.Json.PompJson.Serialize(bounded)) > MaxPromptFrameBytes)
                throw new InvalidOperationException(PompLanguage.Pick("전체 파일 요청이 너무 커요.", "The whole-file request is too large."));
            // Parked first, then taken back if the page is ready: the hub's lock (IsReady) is never taken inside the state
            // lock, because the page's ready handler takes the state lock (TakePendingUiRequests) inside the hub's.
            lock (_stateLock)
            {
                if (sessionId != _info.SessionId || (_sessionSwitchUncertain && sessionId != null)) return false;
                _pendingPrefill = bounded;
                _pendingPrefillAt = DateTime.UtcNow;
            }

            if (!_ui.IsReady)
            {
                return true;
            }

            lock (_stateLock)
            {
                if (!ReferenceEquals(_pendingPrefill, bounded))
                {
                    return true; // A ready snapshot delivered it (or a newer request replaced it).
                }

                _pendingPrefill = null;
            }

            _ui.Post(UiMessageTypes.ComposerPrefill, bounded, UiDelivery.State);
            return true;
        }

        /// <summary>
        /// Opens a view of the work tab after something the user started outside the page (an inline edit proposal). A page that is
        /// reloading gets it with its <c>ui/ready</c> snapshot, if that comes within a minute.
        /// </summary>
        private void OpenWorkView(string view)
        {
            var open = new WorkOpenPayload { View = view };
            // Same parking order as PrefillComposer.
            lock (_stateLock)
            {
                _pendingWorkOpen = open;
                _pendingWorkOpenAt = DateTime.UtcNow;
            }

            if (!_ui.IsReady)
            {
                return;
            }

            lock (_stateLock)
            {
                if (!ReferenceEquals(_pendingWorkOpen, open))
                {
                    return;
                }

                _pendingWorkOpen = null;
            }

            _ui.Post(UiMessageTypes.WorkOpen, open, UiDelivery.State);
        }

        /// <summary>The requests waiting for the page (each once; dropped when older than a minute): the work view, then the chat input.</summary>
        private IEnumerable<UiMessage> TakePendingUiRequests()
        {
            var messages = new List<UiMessage>();
            lock (_stateLock)
            {
                var now = DateTime.UtcNow;
                if (_pendingWorkOpen != null && now - _pendingWorkOpenAt < TimeSpan.FromMinutes(1)) messages.Add(new UiMessage(UiMessageTypes.WorkOpen, _pendingWorkOpen));
                if (_pendingPrefill != null && now - _pendingPrefillAt < TimeSpan.FromMinutes(1) &&
                    (_pendingPrefill.SessionId == null || (!_sessionSwitchUncertain && _pendingPrefill.SessionId == _info.SessionId)))
                    messages.Add(new UiMessage(UiMessageTypes.ComposerPrefill, _pendingPrefill));
                _pendingWorkOpen = null;
                _pendingPrefill = null;
            }

            var draft = TakePendingKnowledgeDraft();
            if (draft != null) messages.Add(new UiMessage(UiMessageTypes.KnowledgeDraft, draft));
            return messages;
        }
    }
}
