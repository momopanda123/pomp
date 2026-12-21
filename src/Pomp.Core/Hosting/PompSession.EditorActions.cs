using System;
using System.Collections.Generic;
using System.Linq;
using Pomp.Ui;

namespace Pomp.Hosting
{
    // The editor's POMP menu (explain, review, ask, add file): it fills the chat input through the page, so a message goes the usual way.
    public sealed partial class PompSession
    {
        private readonly List<(ComposerPrefillPayload Payload, DateTime At)> _pendingPrefills = new List<(ComposerPrefillPayload, DateTime)>();

        // Check a modal question before closing it. The chat can still reject a stale target later;
        // its normal rejection path returns the original request to the draft.
        public static void ValidateEditorQuestion(string text, List<ComposerPrefillFile> targets, ComposerPrefillPayload? references = null)
        {
            if (targets.Count != 0)
            {
                var files = targets.Select(f => new ChatAttachment
                {
                    Path = f.FullPath, Kind = f.Kind, ProjectPath = f.ProjectPath, Range = f.Range,
                    Strict = f.Strict == true ? true : (bool?)null,
                }).ToList();
                PromptDisplay.ValidateRequestFiles(files, requireExisting: false);
            }
            // The display path may still be a short label in the picker. Bound the final prefill by
            // the absolute path, reserving the conversation id before the modal releases its input.
            var request = new ComposerPrefillPayload
            {
                CodeReference = references?.CodeReference, CodeReferences = references?.CodeReferences,
                Files = references?.Files, ReferenceOrder = references?.ReferenceOrder, EditorSnapshot = references?.EditorSnapshot,
                IncludeEditorContext = references?.IncludeEditorContext == true,
                RequestFiles = targets.Count == 0 ? null : targets.Select(f => new ComposerPrefillFile
                {
                    Path = f.FullPath, FullPath = f.FullPath, Kind = f.Kind, ProjectPath = f.ProjectPath, Range = f.Range,
                    Strict = f.Strict == true ? true : (bool?)null,
                }).ToList(),
                Text = text,
            };
            CheckPrefillSize(request, reservedBytes: 256 + 16);
        }

        private static void CheckPrefillSize(ComposerPrefillPayload prefill, int reservedBytes = 0)
        {
            if (prefill.ReferenceOrder is string order)
            {
                var files = prefill.Files?.Count ?? 0;
                var code = prefill.CodeReferences?.Count ?? 0;
                if (files == 0 || code == 0 || prefill.InlinePaths != null || order.Length != files + code ||
                    order.Count(c => c == 'f') != files || order.Count(c => c == 'c') != code)
                    throw new InvalidOperationException(PompLanguage.Pick("참고 자료를 다시 선택하세요.", "Select the references again."));
            }
            if (System.Text.Encoding.UTF8.GetByteCount(Pomp.Json.PompJson.Serialize(prefill)) > MaxPromptFrameBytes - reservedBytes)
                throw new InvalidOperationException(PompLanguage.Pick("요청 범위가 너무 커요.", "The request scope is too large."));
        }

        /// <summary>
        /// Puts <paramref name="prefill"/> into the chat input. A page that is not ready yet (the tool window was just opened) gets it with its
        /// <c>ui/ready</c> snapshot, if that comes within a minute.
        /// </summary>
        /// <returns>False if the captured conversation changed before this request could be accepted.</returns>
        public bool PrefillComposer(ComposerPrefillPayload prefill)
        {
            if (prefill == null) throw new ArgumentNullException(nameof(prefill));
            string? sessionId;
            string root;
            lock (_stateLock)
            {
                sessionId = _info.SessionId;
                root = _workingDirectory;
                if ((_sessionSwitchUncertain && sessionId != null) ||
                    (prefill.SessionId != null && prefill.SessionId != (sessionId ?? string.Empty))) return false;
            }
            var reference = prefill.CodeReference;
            var references = prefill.CodeReferences;
            static bool ValidReference(CodeReference? item) => item != null && item.IsValid() &&
                (item.ProjectPath == null || PromptDisplay.ValidTargetPath(item.ProjectPath, "project", requireExisting: false));
            if (reference != null && !ValidReference(reference) || references != null &&
                (reference != null || references.Count == 0 || references.Any(item => !ValidReference(item))))
                throw new ArgumentException(PompLanguage.Pick("코드 참조의 경로, 범위 또는 길이가 올바르지 않아요.", "The code reference has an invalid path, range or length."), nameof(prefill));
            static CodeReference Snapshot(CodeReference item) => new CodeReference
            {
                Path = item.Path, ProjectPath = item.ProjectPath, StartLine = item.StartLine, EndLine = item.EndLine, Text = item.Text,
            };
            var paths = prefill.InlinePaths;
            if (paths != null && (paths.Length == 0 || paths.Any(path => string.IsNullOrWhiteSpace(path) || path.Length > 32767
                || PromptDisplay.UnsafePathText(path) || !System.IO.Path.IsPathRooted(path))))
                throw new ArgumentException(PompLanguage.Pick("참조 경로가 올바르지 않아요.", "Invalid reference path."), nameof(prefill));
            if (prefill.Files?.Any(file => file == null || file.Kind != null || file.Range != null ||
                (file.ProjectPath != null && (prefill.ReferenceOrder == null || !PromptDisplay.ValidTargetPath(file.ProjectPath, "project", requireExisting: false))) ||
                string.IsNullOrWhiteSpace(file.Path) || file.Path.Length > 1024 || PromptDisplay.UnsafePathText(file.Path) ||
                string.IsNullOrWhiteSpace(file.FullPath) || file.FullPath.Length > 1024 || PromptDisplay.UnsafePathText(file.FullPath) ||
                !System.IO.Path.IsPathRooted(file.FullPath) || !System.IO.File.Exists(file.FullPath)) == true)
                throw new ArgumentException(PompLanguage.Pick("참고 파일의 경로를 확인해 주세요.", "Check the paths of all reference files."), nameof(prefill));
            var defaultStrict = (_settings as IWorkScopeSettings)?.DefaultStrictWorkScope == true;
            var requested = prefill.RequestFiles?.Select(file => new ChatAttachment
            {
                Path = file?.FullPath!, Kind = file?.Kind, ProjectPath = file?.ProjectPath, Range = file?.Range,
                Strict = (file?.Strict ?? defaultStrict) ? true : (bool?)null,
            }).ToList();
            // Existence can change while the dialog is open. Let send admission reject stale files
            // with a correlated error, so the user can repair the draft instead of losing the question.
            PromptDisplay.ValidateRequestFiles(requested, requireExisting: false);
            var editorSnapshot = prefill.EditorSnapshot;
            if (editorSnapshot != null)
            {
                if (!prefill.IncludeEditorContext || requested?.Count > 0 || !ValidEditorSnapshot(editorSnapshot))
                    throw new InvalidOperationException(StaleRange);
                RequireEditorSnapshotRead(editorSnapshot, root);
            }
            var bounded = new ComposerPrefillPayload
            {
                SessionId = sessionId,
                Text = prefill.Text,
                ReadOnly = prefill.ReadOnly,
                CodeReference = reference == null ? null : Snapshot(reference),
                CodeReferences = references?.Select(Snapshot).ToList(),
                ReferenceOrder = prefill.ReferenceOrder,
                InlinePaths = paths,
                Files = prefill.Files?.Select(file => new ComposerPrefillFile { FullPath = file.FullPath, Path = file.Path, ProjectPath = file.ProjectPath }).ToList(),
                RequestFiles = prefill.RequestFiles?.Select((file, index) => new ComposerPrefillFile
                {
                    FullPath = file.FullPath, Kind = file.Kind, ProjectPath = file.ProjectPath, Range = PromptDisplay.CopyRange(file.Range),
                    Strict = requested![index].Strict,
                    Path = string.IsNullOrWhiteSpace(file.Path) || file.Path.Length > 4096 || PromptDisplay.UnsafePathText(file.Path) ? file.FullPath : file.Path,
                }).ToList(),
                AppendRequestFiles = prefill.AppendRequestFiles && requested?.Count > 0,
                IncludeEditorContext = requested?.Count > 0 ? false : prefill.IncludeEditorContext,
                EditorSnapshot = editorSnapshot,
                // Reference insertion alone never submits. An explicit question can carry its
                // own references without borrowing any from the draft already on screen.
                Send = prefill.Send && !prefill.AppendRequestFiles && paths == null && !prefill.PickTarget && prefill.Target == null &&
                    !string.IsNullOrWhiteSpace(prefill.Text) && (requested == null || (requested.Count > 0 && !prefill.IncludeEditorContext)) &&
                    (requested?.Count > 0 || editorSnapshot != null || reference == null && references == null && !(prefill.Files?.Count > 0)),
                Target = prefill.Target != null && (prefill.Target.Kind == "agent" || prefill.Target.Kind == "team") && prefill.Target.Id.Length > 0 && prefill.Target.Id.Length <= 200
                    ? new ComposerPrefillTarget { Kind = prefill.Target.Kind, Id = prefill.Target.Id } : null,
            };
            bounded.PickTarget = prefill.PickTarget && bounded.Target == null;
            CheckPrefillSize(bounded);
            // Parked first, then taken back if the page is ready: the hub's lock (IsReady) is never taken inside the state
            // lock, because the page's ready handler takes the state lock (TakePendingUiRequests) inside the hub's.
            lock (_stateLock)
            {
                if (sessionId != _info.SessionId || (_sessionSwitchUncertain && sessionId != null)) return false;
                if (editorSnapshot != null && (WorkspaceSwitchBlock() != null || !WorkPathComparer.Equals(root, _workingDirectory))) return false;
                var now = DateTime.UtcNow;
                _pendingPrefills.RemoveAll(p => now - p.At >= TimeSpan.FromMinutes(1));
                _pendingPrefills.Add((bounded, now));
            }

            if (!_ui.IsReady)
            {
                return true;
            }

            lock (_stateLock)
            {
                if (_pendingPrefills.RemoveAll(p => ReferenceEquals(p.Payload, bounded)) == 0) return true;
            }

            _ui.Post(UiMessageTypes.ComposerPrefill, bounded, UiDelivery.State);
            return true;
        }

        /// <summary>The pending chat input, once and only within a minute of the editor action.</summary>
        private IEnumerable<UiMessage> TakePendingUiRequests()
        {
            var messages = new List<UiMessage>();
            lock (_stateLock)
            {
                var now = DateTime.UtcNow;
                foreach (var pending in _pendingPrefills)
                    if (now - pending.At < TimeSpan.FromMinutes(1) &&
                        (pending.Payload.SessionId == null || (!_sessionSwitchUncertain && pending.Payload.SessionId == _info.SessionId)))
                        messages.Add(new UiMessage(UiMessageTypes.ComposerPrefill, pending.Payload));
                _pendingPrefills.Clear();
            }

            var draft = TakePendingKnowledgeDraft();
            if (draft != null) messages.Add(new UiMessage(UiMessageTypes.KnowledgeDraft, draft));
            return messages;
        }
    }
}
