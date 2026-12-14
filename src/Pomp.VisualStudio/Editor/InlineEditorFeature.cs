using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Utilities;
using Pomp.Adapters;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.VisualStudio.Composition;
using Pomp.VisualStudio.Adapters;
using Pomp.VisualStudio.Interop;

namespace Pomp.VisualStudio.Editor
{
    [Export(typeof(IWpfTextViewCreationListener))]
    [ContentType("code")]
    [TextViewRole(PredefinedTextViewRoles.Editable)]
    internal sealed class InlineEditorFeature : IWpfTextViewCreationListener
    {
        /// <summary>The POMP prompt at the selection of <paramref name="view"/>; false when that editor has none (not a code editor, closed) or "edit" cannot run there.</summary>
        public static bool TryShowInlinePrompt(ITextView view, EditorChatSelection chat, PromptAction main)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return view.Properties.TryGetProperty(typeof(ViewController), out ViewController controller) && controller.ShowPrompt(chat, main);
        }

        /// <summary>An editor command of this view (from InlineCompletionKeys): true when the inline completion took it.</summary>
        internal static bool HandleEditorCommand(ITextView view, VSConstants.VSStd2KCmdID command)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return view.Properties.TryGetProperty(typeof(ViewController), out ViewController controller) && controller.HandleCommand(command);
        }

        internal static void AfterTyping(ITextView view)
        {
            if (view.Properties.TryGetProperty(typeof(ViewController), out ViewController controller)) controller.Schedule();
        }

        [Import] public ITextDocumentFactoryService Documents = null!;
        [Import] public ITextBufferUndoManagerProvider UndoManagers = null!;
        [Import] public IEditorOperationsFactoryService EditorOperations = null!;
        [Import] public IVsEditorAdaptersFactoryService EditorAdapters = null!;
        [Import] public ICompletionBroker Completion = null!;
        [Import] public IAsyncCompletionBroker AsyncCompletion = null!;
        public void TextViewCreated(IWpfTextView textView) => _ = new ViewController(textView, Documents, UndoManagers,
            EditorOperations.GetEditorOperations(textView), EditorAdapters, Completion, AsyncCompletion);

        private sealed class ViewController
        {
            private readonly IWpfTextView view;
            private readonly ITextDocumentFactoryService documents;
            private readonly ITextBufferUndoManagerProvider undoManagers;
            private readonly ICompletionBroker completion;
            private readonly IAsyncCompletionBroker asyncCompletion;
            private readonly IEditorOperations operations;
            private readonly IVsEditorAdaptersFactoryService adapters;
            private readonly IMultiSelectionBroker selections;
            private readonly InlineCompletionGhost ghost;
            private readonly InlineCompletionInput input;
            private CancellationTokenSource? editRequest;
            private string suggestion = string.Empty;
            private ITextSnapshot? suggestionSnapshot;
            private int suggestionPosition;
            private PompServices? boundServices;
            private EditorChatSelection? owner;
            private long contextVersion, scheduledVersion;
            private bool applying, composing, closed, prompting;

            public ViewController(IWpfTextView view, ITextDocumentFactoryService documents, ITextBufferUndoManagerProvider undoManagers,
                IEditorOperations operations, IVsEditorAdaptersFactoryService adapters, ICompletionBroker completion, IAsyncCompletionBroker asyncCompletion)
            {
                this.view = view; this.documents = documents; this.undoManagers = undoManagers; this.completion = completion; this.asyncCompletion = asyncCompletion;
                this.operations = operations; this.adapters = adapters; selections = view.GetMultiSelectionBroker(); ghost = InlineCompletionGhost.For(view);
                input = new InlineCompletionInput(view.VisualElement.Dispatcher, OnTimer);
                view.TextBuffer.Changed += OnChanged;
                view.Caret.PositionChanged += OnCaret;
                selections.MultiSelectionSessionChanged += OnSelection;
                view.TextBuffer.ReadOnlyRegionsChanged += OnReadOnlyChanged;
                view.Options.OptionChanged += OnOptionChanged;
                view.LostAggregateFocus += OnLostFocus;
                view.Properties.AddProperty(typeof(ViewController), this);
                view.Closed += OnClosed;
                view.VisualElement.PreviewKeyDown += OnKeyDown;
                view.VisualElement.AddHandler(TextCompositionManager.PreviewTextInputStartEvent, new TextCompositionEventHandler(OnCompositionStart), true);
                view.VisualElement.AddHandler(TextCompositionManager.PreviewTextInputUpdateEvent, new TextCompositionEventHandler(OnCompositionStart), true);
                view.VisualElement.AddHandler(TextCompositionManager.PreviewTextInputEvent, new TextCompositionEventHandler(OnCompositionEnd), true);
            }
            private bool OtherCompletionActive() => completion.IsCompletionActive(view) || asyncCompletion.IsCompletionActive(view);

            /// <summary>Tab accepts the whole suggestion, Ctrl+Right its next word; Escape drops it and still reaches the editor.</summary>
            internal bool HandleCommand(VSConstants.VSStd2KCmdID command)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (command == VSConstants.VSStd2KCmdID.CANCEL || command == VSConstants.VSStd2KCmdID.SHOWMEMBERLIST ||
                    command == VSConstants.VSStd2KCmdID.COMPLETEWORD || command == VSConstants.VSStd2KCmdID.AUTOCOMPLETE)
                { Dismiss(); return false; }
                if (suggestion.Length == 0) return false;
                switch (command)
                {
                    case VSConstants.VSStd2KCmdID.TAB: return Accept(all: true);
                    case VSConstants.VSStd2KCmdID.WORDNEXT: return Accept(all: false);
                    default: return false;
                }
            }
            private void OnCompositionStart(object sender, TextCompositionEventArgs e) { composing = true; Dismiss(); }
            private void OnCompositionEnd(object sender, TextCompositionEventArgs e)
            {
                if (!composing) return;
                composing = false;
                if (e.Text.Length != 0) Schedule();
            }
            private void OnChanged(object sender, TextContentChangedEventArgs e)
            {
                if (!input.Dispatcher.CheckAccess())
                {
                    OnContextChanged(sender, e);
                    return;
                }
                if (!applying) { Dismiss(); Schedule(); }
            }
            private void OnCaret(object sender, CaretPositionChangedEventArgs e)
            {
                if (!applying && e.OldPosition.VirtualBufferPosition != e.NewPosition.VirtualBufferPosition) Dismiss();
            }
            private void OnSelection(object sender, EventArgs e)
            {
                if (!applying && (selections.HasMultipleSelections || selections.IsBoxSelection || !view.Selection.IsEmpty)) Dismiss();
            }
            private void OnReadOnlyChanged(object sender, SnapshotSpanEventArgs e) => OnContextChanged(sender, e);
            private void OnOptionChanged(object sender, EditorOptionChangedEventArgs e)
            {
                if (e.OptionId == DefaultTextViewOptions.ViewProhibitUserInputId.Name) Dismiss();
            }
            private void OnLostFocus(object sender, EventArgs e) { composing = false; Dismiss(); }
            private void Bind(PompServices? services)
            {
                if (boundServices == services) return;
                if (boundServices != null) { boundServices.Settings.Changed -= OnContextChanged; boundServices.ActiveSessionChanged -= OnContextChanged; }
                boundServices = services;
                if (services != null) { services.Settings.Changed += OnContextChanged; services.ActiveSessionChanged += OnContextChanged; }
            }
            private void OnContextChanged(object? sender, EventArgs e)
            {
                Interlocked.Increment(ref contextVersion);
                // Active-session notifications can arrive from the engine off the UI thread. Even before this
                // callback gets its turn, an old response (or Tab on an old ghost) must fail the version check.
                if (input.Dispatcher.CheckAccess()) { if (!closed) Dismiss(); return; }
                var services = PompServices.Current;
                var factory = services?.JoinableTaskFactory ?? ThreadHelper.JoinableTaskFactory;
                factory.RunAsync(async () =>
                {
                    await factory.SwitchToMainThreadAsync();
                    if (!closed && scheduledVersion != Interlocked.Read(ref contextVersion)) Dismiss();
                }).Task.Forget((IPompLogger?)services?.Logger ?? NullPompLogger.Instance, "Dismissing a stale inline suggestion");
            }
            private bool Eligible() => !closed && !composing && !prompting && boundServices != null &&
                PompServices.Current == boundServices && boundServices.Settings.InlineCompletionsEnabled && view.HasAggregateFocus &&
                view.Selection.IsEmpty && !selections.HasMultipleSelections && !selections.IsBoxSelection && view.Caret.Position.VirtualSpaces == 0 &&
                view.TextBuffer.CurrentSnapshot == view.TextSnapshot && !view.Options.GetOptionValue(DefaultTextViewOptions.ViewProhibitUserInputId) &&
                !view.TextBuffer.IsReadOnly(view.Caret.Position.BufferPosition.Position) && !NativeBufferReadOnly();
            private bool NativeBufferReadOnly()
            {
                // A document can be marked read-only by VS itself, not just by a managed read-only region.
                var adapter = adapters.GetBufferAdapter(view.TextBuffer);
                return adapter != null && (ErrorHandler.Failed(adapter.GetStateFlags(out uint flags)) ||
                    (flags & (uint)(BUFFERSTATEFLAGS.BSF_USER_READONLY | BUFFERSTATEFLAGS.BSF_FILESYS_READONLY)) != 0);
            }
            internal void Schedule()
            {
                Bind(PompServices.Current);
                // Changed can run before the view catches up with the buffer or collapses a replaced
                // selection. Validate the settled caret, snapshot and editability when the timer fires.
                if (!closed && !composing && !prompting && boundServices?.Settings.InlineCompletionsEnabled == true &&
                    view.HasAggregateFocus && view.Roles.Contains(PredefinedTextViewRoles.Structured))
                {
                    scheduledVersion = Interlocked.Read(ref contextVersion);
                    input.Restart();
                }
                else input.Cancel();
            }
            private void OnTimer()
            {
                var services = boundServices;
                var version = scheduledVersion;
                if (services == null || version != Interlocked.Read(ref contextVersion) || !Eligible() || OtherCompletionActive()) return;
                var snapshot = view.TextSnapshot;
                if (snapshot.Length > 2_000_000) return;
                var position = view.Caret.Position.BufferPosition.Position;
                var request = new InlineRequest { Prefix = snapshot.GetText(Math.Max(0, position - 3200), Math.Min(position, 3200)),
                    Suffix = snapshot.GetText(position, Math.Min(800, snapshot.Length - position)), Language = view.TextBuffer.ContentType.TypeName };
                var chat = new EditorChatSelection(services.ActiveSession);
                if (chat.Id.Length == 0) return;
                var token = input.BeginRequest();
                _ = services.JoinableTaskFactory.RunAsync(async () =>
                {
                    try
                    {
                        var text = await chat.Session.CompleteInlineAsync(request, token).ConfigureAwait(false);
                        await services.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                        if (token.IsCancellationRequested || version != Interlocked.Read(ref contextVersion) || !Eligible() || !chat.IsSelected(services) ||
                            view.TextSnapshot != snapshot || view.Caret.Position.BufferPosition.Position != position || OtherCompletionActive())
                        { services.Logger.Debug("Inline suggestion dropped: the editor changed while it was prepared."); return; }
                        if (string.IsNullOrEmpty(text)) { services.Logger.Debug("Inline suggestion: the model proposed nothing."); return; }
                        if (text.IndexOfAny(Newlines) >= 0)
                        {
                            var line = snapshot.GetLineFromPosition(position);
                            var eol = line.LineBreakLength > 0 ? line.GetLineBreakText() : snapshot.LineCount > 1
                                ? snapshot.GetLineFromLineNumber(snapshot.LineCount - 2).GetLineBreakText() : view.Options.GetOptionValue(DefaultOptions.NewLineCharacterOptionId);
                            text = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", eol);
                        }
                        const int maxChars = 2000;
                        if (text.Length > maxChars)
                        {
                            var last = text[maxChars - 1];
                            text = text.Substring(0, last == '\r' || char.IsHighSurrogate(last) ? maxChars - 1 : maxChars);
                        }
                        Show(new SnapshotPoint(snapshot, position), text, chat);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { services.Logger.Debug("Inline suggestion unavailable: " + ex.Message); }
                });
            }
            private static readonly char[] Newlines = { '\r', '\n' };
            private void Show(SnapshotPoint point, string text, EditorChatSelection chat)
            {
                owner = chat; suggestion = text; suggestionPosition = point.Position; suggestionSnapshot = point.Snapshot;
                try { ghost.Show(point, text); }
                catch { Clear(); throw; }
            }
            private void Clear() { suggestion = string.Empty; owner = null; suggestionSnapshot = null; ghost.Clear(); }
            private void Dismiss() { input.Cancel(); Clear(); }
            private void OnKeyDown(object sender, KeyEventArgs e)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (e.Key == Key.Escape || e.Key == Key.ImeProcessed) { Dismiss(); return; }
                if (composing || suggestion.Length == 0) return;
                var all = e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None;
                var word = e.Key == Key.Right && Keyboard.Modifiers == ModifierKeys.Control;
                if ((all || word) && Accept(all)) e.Handled = true;
            }
            private bool Accept(bool all)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (!Eligible() || OtherCompletionActive() || scheduledVersion != Interlocked.Read(ref contextVersion) ||
                    owner is not EditorChatSelection chat || !chat.IsSelected(boundServices!) ||
                    suggestionSnapshot != view.TextSnapshot || suggestionPosition != view.Caret.Position.BufferPosition.Position)
                { Dismiss(); return false; }
                var text = InlineCompletionInput.Take(suggestion, all, out var remaining);
                var anchor = new SnapshotPoint(view.TextSnapshot, suggestionPosition);
                var inserted = false;
                applying = true;
                try
                {
                    Dismiss();
                    using var undo = undoManagers.GetTextBufferUndoManager(view.TextBuffer).TextBufferUndoHistory.CreateTransaction("Pomp inline completion");
                    operations.AddBeforeTextBufferChangePrimitive();
                    using var edit = view.TextBuffer.CreateEdit();
                    if (!edit.Insert(anchor.Position, text)) return false;
                    edit.Apply();
                    if (edit.Canceled) return false;
                    inserted = true;
                    var end = anchor.TranslateTo(view.TextBuffer.CurrentSnapshot, PointTrackingMode.Positive);
                    view.Caret.MoveTo(end);
                    operations.AddAfterTextBufferChangePrimitive();
                    undo.Complete();
                    // A formatter or another extension can synchronously make a second edit during Apply.
                    if (remaining.Length != 0 && end.Snapshot.Version == anchor.Snapshot.Version.Next && end.Snapshot == view.TextSnapshot &&
                        Eligible() && !OtherCompletionActive() && scheduledVersion == Interlocked.Read(ref contextVersion) &&
                        chat.IsSelected(boundServices!) && view.Caret.Position.BufferPosition == end)
                    {
                        Show(end, remaining, chat);
                    }
                    return true;
                }
                catch (Exception ex) { PompServices.Current?.Logger.Warn("Inline completion could not be applied.", ex); Clear(); return inserted; }
                finally { applying = false; }
            }
            internal bool ShowPrompt(EditorChatSelection chat, PromptAction main)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var services = PompServices.Current;
                if (services == null || closed) return false;
                var snapshot = view.TextSnapshot;
                var spans = view.GetMultiSelectionBroker().AllSelections.Select(selection => selection.Extent.SnapshotSpan).ToArray();
                if (spans.Length == 0) spans = new[] { new SnapshotSpan(snapshot, view.Caret.Position.BufferPosition.Position, 0) };
                // A question only needs the editor context; an edit needs a saved document and bounded selections.
                var canEdit = documents.TryGetTextDocument(view.TextBuffer, out var document) && snapshot.Length <= 500000 &&
                    spans.Length <= 5 && spans.All(s => s.Snapshot == snapshot && s.Length <= 24000) &&
                    !view.Options.GetOptionValue(DefaultTextViewOptions.ViewProhibitUserInputId) && !NativeBufferReadOnly();
                if (main == PromptAction.Edit && !canEdit) return false;
                Dismiss();
                var point = view.Caret.Position.BufferPosition; var line = view.GetTextViewLineContainingBufferPosition(point); var bounds = line.GetCharacterBounds(point);
                var anchor = view.VisualElement.PointToScreen(new Point(Math.Max(0, Math.Min(bounds.Left - view.ViewportLeft, view.ViewportWidth)),
                    Math.Max(0, Math.Min(line.Bottom - view.ViewportTop, view.ViewportHeight))));
                prompting = true;
                PromptResult? result;
                try { result = InlineEditPrompt.Ask(view.VisualElement, anchor, main, canEdit); }
                finally { prompting = false; }
                view.VisualElement.Focus();
                if (result == null || closed) return true;
                if (!chat.IsSelected(services))
                {
                    SetStatus(PompLanguage.Pick("POMP: 대화가 바뀌어 질문을 취소했어요.", "POMP: the conversation changed; the question was cancelled."));
                    return true;
                }
                if (result.Action != PromptAction.Edit)
                {
                    // The chat collects the editor context when the message is sent: the selection is still the one the prompt was about.
                    var text = result.Text; var send = result.Action == PromptAction.Ask;
                    _ = services.JoinableTaskFactory.RunAsync(async () =>
                    {
                        try { await services.Commands.AskInChatAsync(chat, text, send); }
                        catch (Exception ex) { services.Logger.Warn("The question could not be passed to the chat.", ex); }
                    });
                    return true;
                }

                var instruction = result.Text;
                if (document == null) return true;
                if (view.TextSnapshot != snapshot) { SetStatus(PompLanguage.Pick("POMP: 코드가 바뀌어 질문을 취소했어요.", "POMP: the code changed, so the question was cancelled.")); return true; }
                CancelEdit(); editRequest = new CancellationTokenSource(); var token = editRequest.Token;
                var assistant = chat.Session; var sessionId = chat.Id;
                var path = document.FilePath;
                var root = assistant.EditorSessionContext.WorkspaceRoot;
                void RequireCurrentEditor(CancellationToken cancellation)
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    cancellation.ThrowIfCancellationRequested();
                    if (closed || view.TextSnapshot != snapshot || document.FilePath != path ||
                        !services.IsSelectedEditorSession(assistant, sessionId) ||
                        view.Options.GetOptionValue(DefaultTextViewOptions.ViewProhibitUserInputId) || NativeBufferReadOnly())
                        throw new OperationCanceledException();
                }

                SetStatus(PompLanguage.Pick("POMP: 수정 미리 보기를 준비하는 중", "POMP: preparing the edit preview"));
                _ = services.JoinableTaskFactory.RunAsync(async () =>
                {
                    try
                    {
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, services.Package.DisposalToken);
                        var plan = new List<PlannedChange>(spans.Length);
                        var preview = new StringBuilder();
                        var eol = TextContent.DetectLineEnding(snapshot.GetText(0, Math.Min(snapshot.Length, 8000)));
                        foreach (var span in spans.OrderBy(s => s.Start.Position))
                        {
                            var start = span.Start.Position; var end = span.End.Position;
                            var selection = span.GetText();
                            var replacement = await assistant.CompleteInlineAsync(new InlineRequest {
                                IsEdit = true, Prefix = snapshot.GetText(Math.Max(0, start - 12000), Math.Min(start, 12000)), Selection = selection,
                                Suffix = snapshot.GetText(end, Math.Min(4000, snapshot.Length - end)), Instruction = instruction, Language = snapshot.ContentType.TypeName }, linked.Token).ConfigureAwait(false);
                            await services.JoinableTaskFactory.SwitchToMainThreadAsync(linked.Token);
                            RequireCurrentEditor(linked.Token);
                            var fitted = InlineEditText.FitReplacement(replacement, selection, eol);
                            if (selection == fitted) continue;
                            plan.Add(new PlannedChange(start, span.Length, fitted));
                            var line = span.Start.GetContainingLine();
                            preview.Append("@@ ").Append(line.LineNumber + 1).Append(':').Append(start - line.Start.Position + 1).Append(" @@\n");
                            AppendPreview(preview, '-', selection);
                            AppendPreview(preview, '+', fitted);
                        }
                        if (plan.Count == 0) { SetStatus(PompLanguage.Pick("POMP: 수정할 내용이 없어요.", "POMP: no changes.")); return; }
                        await services.Commands.ShowChatAsync(focus: true);
                        await services.JoinableTaskFactory.SwitchToMainThreadAsync(linked.Token);
                        RequireCurrentEditor(linked.Token);
                        var approved = await assistant.RequestInlineEditAsync(root, path, preview.ToString(), linked.Token).ConfigureAwait(false);
                        await services.JoinableTaskFactory.SwitchToMainThreadAsync(linked.Token);
                        if (!approved) { SetStatus(PompLanguage.Pick("POMP: 수정을 적용하지 않았어요.", "POMP: edit not applied.")); return; }
                        RequireCurrentEditor(linked.Token);
                        Dismiss();
                        applying = true;
                        try
                        {
                            var applied = services.Adapters.TextBuffers.ApplyInlineEdit(root, path, snapshot, plan);
                            if (!applied.Applied || applied.Error != null) throw new InvalidOperationException(applied.Error);
                        }
                        finally { applying = false; }
                        SetStatus(PompLanguage.Pick("POMP: 편집기에 수정을 적용했어요.", "POMP: edit applied in the editor."));
                    }
                    catch (Exception ex)
                    {
                        await services.JoinableTaskFactory.SwitchToMainThreadAsync();
                        if (ex is OperationCanceledException) SetStatus(PompLanguage.Pick("POMP: 질문을 취소했어요.", "POMP: the question was cancelled."));
                        else
                        {
                            services.Logger.Warn("The inline edit failed.", ex);
                            SetStatus(PompLanguage.Pick("POMP: 질문 실패 — ", "POMP: the question failed — ") + ex.Message);
                        }
                    }
                });
                return true;
            }
            // Prefix every source line, including empty lines, so model text cannot add headers to the preview.
            private static void AppendPreview(StringBuilder preview, char prefix, string text)
            {
                var start = 0;
                for (var i = 0; i < text.Length; i++)
                {
                    if (!TextLineBreaks.IsBreak(text[i])) continue;
                    preview.Append(prefix).Append(text, start, i - start).Append('\n');
                    if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    start = i + 1;
                }
                if (start < text.Length) preview.Append(prefix).Append(text, start, text.Length - start).Append("\n\\ No newline at end of selection\n");
            }
            private void CancelEdit() { try { editRequest?.Cancel(); } catch (ObjectDisposedException) { } editRequest?.Dispose(); editRequest = null; }
            private static void SetStatus(string text)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (Package.GetGlobalService(typeof(SVsStatusbar)) is IVsStatusbar statusbar) statusbar.SetText(text);
            }
            private void OnClosed(object sender, EventArgs e)
            {
                closed = true; Dismiss(); CancelEdit(); Bind(null);
                view.TextBuffer.Changed -= OnChanged; view.Caret.PositionChanged -= OnCaret; selections.MultiSelectionSessionChanged -= OnSelection;
                view.TextBuffer.ReadOnlyRegionsChanged -= OnReadOnlyChanged; view.Options.OptionChanged -= OnOptionChanged;
                view.LostAggregateFocus -= OnLostFocus; view.Closed -= OnClosed; view.Properties.RemoveProperty(typeof(ViewController)); view.VisualElement.PreviewKeyDown -= OnKeyDown;
                TextCompositionManager.RemovePreviewTextInputStartHandler(view.VisualElement, OnCompositionStart);
                TextCompositionManager.RemovePreviewTextInputUpdateHandler(view.VisualElement, OnCompositionStart);
                TextCompositionManager.RemovePreviewTextInputHandler(view.VisualElement, OnCompositionEnd);
            }
        }
    }
}
