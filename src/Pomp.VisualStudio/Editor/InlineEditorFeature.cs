using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;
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
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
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
        /// <summary>Show the question below the caret; false when the view has no active prompt controller.</summary>
        public static bool TryShowInlinePrompt(ITextView view, EditorChatSelection chat, PromptTargetCatalog catalog,
            IReadOnlyList<ScopeItem> items, Func<CancellationToken, Task<string>>? captureSnapshot)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return view.Properties.TryGetProperty(typeof(ViewController), out ViewController controller) &&
                controller.ShowPrompt(chat, catalog, items, captureSnapshot);
        }

        // Keep the originating VS buffer and session through slot waits and provider setup. A matching
        // file name alone is not enough: projection views and a newly reopened document can share it.
        internal static InlineSource BindSource(PompServices services, PompSession session, string sessionId, string path,
            ITextSnapshot snapshot, Func<bool> current)
        {
            var root = session.EditorSessionContext.WorkspaceRoot;
            var context = new VsAdapterContext(services.Package, services.JoinableTaskFactory, services.Logger);
            return new InlineSource(root, path, sessionId, async token =>
            {
                await services.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                if (!services.IsSelectedEditorSession(session, sessionId) || !current() || !context.IsCurrentWorkspaceRoot(root) ||
                    DocumentTable.TryGetTextBuffer(context, path)?.CurrentSnapshot != snapshot)
                    throw new OperationCanceledException(token);
            });
        }

        /// <summary>An editor command of this view (from InlineCompletionKeys): true when the inline completion took it.</summary>
        internal static bool HandleEditorCommand(ITextView view, VSConstants.VSStd2KCmdID command)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return view.Properties.TryGetProperty(typeof(ViewController), out ViewController controller) && controller.HandleCommand(command);
        }

        internal static void AfterTyping(ITextView view)
        {
            if (view.Properties.TryGetProperty(typeof(ViewController), out ViewController controller)) controller.AfterTyping();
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
            private string suggestion = string.Empty;
            private string suggestionPath = string.Empty;
            private ITextSnapshot? suggestionSnapshot;
            private int suggestionPosition;
            private int typingVersion = -1;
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

            private static readonly HashSet<string> SingleLineConfigExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".ini", ".cfg", ".conf", ".inf", ".properties", ".env", ".toml", ".editorconfig",
            };

            /// <summary>Tab accepts the whole suggestion, Ctrl+Right its next word; Escape dismisses a visible suggestion.</summary>
            internal bool HandleCommand(VSConstants.VSStd2KCmdID command)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (command == VSConstants.VSStd2KCmdID.CANCEL)
                {
                    var hadSuggestion = suggestion.Length > 0;
                    Dismiss();
                    return hadSuggestion;
                }
                if (command == VSConstants.VSStd2KCmdID.SHOWMEMBERLIST ||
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
            private void OnCompositionStart(object sender, TextCompositionEventArgs e)
            {
                // WPF raises PreviewTextInputStart for ordinary ASCII keystrokes too (with CompositionText empty
                // and Text already populated). Only treat an actual IME/dead-key composition as composing.
                if (!InlineCompletionInput.IsImeComposition(e.Text, e.ControlText, e.SystemText, e.TextComposition?.CompositionText))
                    return;
                composing = true;
                Dismiss();
            }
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
                if (applying) return;
                // Undo/Redo can insert text, even text matching the current ghost.
                var version = e.After.Version;
                if (version.ReiteratedVersionNumber != version.VersionNumber) { Dismiss(); return; }
                // Type-through: keep the remaining ghost suggestion without flicker or a new model call
                // when the user types characters that match the start of the active suggestion.
                if (suggestion.Length > 0 && owner is EditorChatSelection activeOwner && suggestionSnapshot == e.Before && e.Changes.Count == 1)
                {
                    var change = e.Changes[0];
                    if (change.OldLength == 0 && change.NewLength > 0 && change.OldPosition == suggestionPosition &&
                        suggestion.StartsWith(change.NewText, StringComparison.Ordinal))
                    {
                        var remaining = suggestion.Substring(change.NewLength);
                        if (remaining.Length == 0) { Dismiss(); return; }
                        Show(new SnapshotPoint(e.After, change.NewEnd), remaining, activeOwner, suggestionPath);
                        return;
                    }
                }
                Dismiss();
                // Only auto-trigger on small typing insertions, not deletions (Backspace/Delete), undo or large pastes.
                var insertedChars = 0;
                foreach (var change in e.Changes)
                {
                    if (change.NewLength > 0) insertedChars += change.NewLength;
                }
                if (insertedChars > 0 && insertedChars <= 16)
                {
                    typingVersion = version.VersionNumber;
                    Schedule();
                }
            }
            private void OnCaret(object sender, CaretPositionChangedEventArgs e)
            {
                if (applying) return;
                if (suggestion.Length > 0 && e.NewPosition.VirtualSpaces == 0 && suggestionSnapshot != null)
                {
                    var newPos = e.NewPosition.BufferPosition;
                    if (newPos.Snapshot == suggestionSnapshot && newPos.Position == suggestionPosition)
                        return;
                    // WpfTextView's caret subscribes to TextBuffer before TextViewCreated, so Caret.PositionChanged
                    // fires on the new snapshot before OnChanged runs type-through. Defer to OnChanged, which will
                    // either advance the suggestion or Dismiss().
                    if (newPos.Snapshot.TextBuffer == suggestionSnapshot.TextBuffer &&
                        newPos.Snapshot.Version.VersionNumber > suggestionSnapshot.Version.VersionNumber)
                        return;
                }
                if (e.OldPosition.VirtualBufferPosition != e.NewPosition.VirtualBufferPosition) Dismiss();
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
                view.TextBuffer.CurrentSnapshot == view.TextSnapshot && view.TextBuffer.CheckEditAccess() &&
                !view.Options.GetOptionValue(DefaultTextViewOptions.ViewProhibitUserInputId) &&
                !view.TextBuffer.IsReadOnly(view.Caret.Position.BufferPosition.Position) && !NativeBufferReadOnly();
            private bool NativeBufferReadOnly()
            {
                // A document can be marked read-only by VS itself, not just by a managed read-only region.
                var adapter = adapters.GetBufferAdapter(view.TextBuffer);
                return adapter != null && (ErrorHandler.Failed(adapter.GetStateFlags(out uint flags)) ||
                    (flags & (uint)(BUFFERSTATEFLAGS.BSF_USER_READONLY | BUFFERSTATEFLAGS.BSF_FILESYS_READONLY)) != 0);
            }
            internal void AfterTyping()
            {
                if (suggestion.Length > 0 && (view.Caret.Position.VirtualSpaces != 0 ||
                    suggestionSnapshot != view.TextSnapshot || suggestionPosition != view.Caret.Position.BufferPosition.Position))
                {
                    Dismiss();
                }
                // The command filter may restart a debounce cancelled by a caret move, but must
                // not create one for a consumed suggestion (including its last character).
                if (view.TextSnapshot.Version.VersionNumber == typingVersion) Schedule();
            }

            private bool IsSingleLineConfigFile()
            {
                if (documents.TryGetTextDocument(view.TextBuffer, out var doc) && !string.IsNullOrEmpty(doc.FilePath))
                {
                    var ext = System.IO.Path.GetExtension(doc.FilePath);
                    if (!string.IsNullOrEmpty(ext) && SingleLineConfigExtensions.Contains(ext)) return true;
                }
                var typeName = view.TextBuffer.ContentType.TypeName;
                return string.Equals(typeName, "ini", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(typeName, "properties", StringComparison.OrdinalIgnoreCase);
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
                if (snapshot.Length > 2_000_000 || !documents.TryGetTextDocument(view.TextBuffer, out var document) ||
                    !VsAdapterContext.IsFilePath(document.FilePath) || VsAdapterContext.NormalizePath(document.FilePath) is not string path) return;
                var position = view.Caret.Position.BufferPosition.Position;
                if (!ScopeSpan.IsBoundary(snapshot, position)) return;
                var line = snapshot.GetLineFromPosition(position);
                var lineSuffix = snapshot.GetText(position, line.End.Position - position);
                if (InlineCompletionInput.ShouldSuppressForSuffix(lineSuffix)) return;
                var chat = new EditorChatSelection(services.ActiveSession);
                if (chat.Id.Length == 0) return;
                bool Current() => version == Interlocked.Read(ref contextVersion) && Eligible() && chat.IsSelected(services) &&
                    view.TextSnapshot == snapshot && VsAdapterContext.SamePath(document.FilePath, path) && view.Caret.Position.BufferPosition.Position == position &&
                    !OtherCompletionActive();
                var source = BindSource(services, chat.Session, chat.Id, path, snapshot, Current);
                var request = new InlineRequest { Prefix = ScopeSpan.Before(snapshot, position, 3200),
                    Suffix = ScopeSpan.After(snapshot, position, 800), Language = view.TextBuffer.ContentType.TypeName };
                var token = input.BeginRequest();
                _ = services.JoinableTaskFactory.RunAsync(async () =>
                {
                    try
                    {
                        var text = await chat.Session.CompleteInlineAsync(request, source, token).ConfigureAwait(false);
                        await services.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                        if (token.IsCancellationRequested || !Current())
                        { services.Logger.Debug("Inline suggestion dropped: the editor changed while it was prepared."); return; }
                        if (string.IsNullOrEmpty(text)) { services.Logger.Debug("Inline suggestion: the model proposed nothing."); return; }
                        var eol = line.LineBreakLength > 0 ? line.GetLineBreakText() : snapshot.LineCount > 1
                            ? snapshot.GetLineFromLineNumber(snapshot.LineCount - 2).GetLineBreakText() : view.Options.GetOptionValue(DefaultOptions.NewLineCharacterOptionId);
                        var linePrefix = snapshot.GetText(line.Start.Position, position - line.Start.Position);
                        var singleLineOnly = lineSuffix.Length != 0 || IsSingleLineConfigFile();
                        var following = !singleLineOnly && (text.IndexOf('\n') >= 0 || text.IndexOf('\r') >= 0)
                            ? Math.Min(5, snapshot.LineCount - line.LineNumber - 1) : 0;
                        var nextLines = following == 0 ? Array.Empty<string>() : new string[following];
                        for (var i = 0; i < following; i++) nextLines[i] = snapshot.GetLineFromLineNumber(line.LineNumber + 1 + i).GetText();
                        text = InlineCompletionInput.FitSuggestion(text, linePrefix, lineSuffix, nextLines, eol, singleLineOnly);
                        if (string.IsNullOrEmpty(text)) { services.Logger.Debug("Inline suggestion dropped after overlap normalization."); return; }
                        const int maxChars = 2000;
                        if (text.Length > maxChars)
                        {
                            var last = text[maxChars - 1];
                            text = text.Substring(0, last == '\r' || char.IsHighSurrogate(last) ? maxChars - 1 : maxChars);
                        }
                        Show(new SnapshotPoint(snapshot, position), text, chat, path);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { services.Logger.Debug("Inline suggestion unavailable: " + ex.Message); }
                });
            }
            private void Show(SnapshotPoint point, string text, EditorChatSelection chat, string path)
            {
                var line = point.GetContainingLine();
                var suffix = point.Snapshot.GetText(point.Position, line.End.Position - point.Position);
                if (InlineCompletionInput.ShouldSuppressForSuffix(suffix)) { Clear(); return; }
                owner = chat; suggestion = text; suggestionPosition = point.Position; suggestionSnapshot = point.Snapshot; suggestionPath = path;
                try { ghost.Show(point, text); }
                catch { Clear(); throw; }
            }
            private void Clear() { suggestion = suggestionPath = string.Empty; owner = null; suggestionSnapshot = null; ghost.Clear(); }
            private void Dismiss() { input.Cancel(); Clear(); }
            private void OnKeyDown(object sender, KeyEventArgs e)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (e.Key == Key.Escape || (!composing && e.Key == Key.ImeProcessed && e.ImeProcessedKey == Key.Escape))
                {
                    var hadSuggestion = suggestion.Length > 0;
                    Dismiss();
                    if (hadSuggestion) e.Handled = true;
                    return;
                }
                // On Korean/CJK Windows with TSF active, Visual Studio delivers Key.ImeProcessed even for plain
                // ASCII typing in English mode. Real IME composition dismisses in OnCompositionStart and
                // non-matching text dismisses in OnChanged; do not dismiss here or type-through breaks.
                if (e.Key == Key.ImeProcessed) return;
                if (composing || suggestion.Length == 0) return;
                var all = e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None;
                var word = e.Key == Key.Right && Keyboard.Modifiers == ModifierKeys.Control;
                if ((all || word) && Accept(all)) e.Handled = true;
            }
            private bool Accept(bool all)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (!ghost.HasCompletePreview || !Eligible() || OtherCompletionActive() || scheduledVersion != Interlocked.Read(ref contextVersion) ||
                    owner is not EditorChatSelection chat || !chat.IsSelected(boundServices!) ||
                    !documents.TryGetTextDocument(view.TextBuffer, out var document) || !VsAdapterContext.SamePath(document.FilePath, suggestionPath) ||
                    suggestionSnapshot != view.TextSnapshot || suggestionPosition != view.Caret.Position.BufferPosition.Position)
                { Dismiss(); return false; }
                var path = suggestionPath;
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
                        Show(end, remaining, chat, path);
                    }
                    return true;
                }
                catch (Exception ex) { PompServices.Current?.Logger.Warn("Inline completion could not be applied.", ex); Clear(); return inserted; }
                finally { applying = false; }
            }
            internal bool ShowPrompt(EditorChatSelection chat, PromptTargetCatalog catalog, IReadOnlyList<ScopeItem> items,
                Func<CancellationToken, Task<string>>? captureSnapshot)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var services = PompServices.Current;
                if (services == null || closed) return false;
                Bind(services);
                Dismiss();
                var snapshot = view.TextSnapshot;
                var point = view.Caret.Position.BufferPosition;
                var line = view.GetTextViewLineContainingBufferPosition(point);
                var bounds = line.GetCharacterBounds(point);
                var anchor = view.VisualElement.PointToScreen(new Point(Math.Max(0, Math.Min(bounds.Left - view.ViewportLeft, view.ViewportWidth)),
                    Math.Max(0, Math.Min(line.Bottom - view.ViewportTop, view.ViewportHeight))));
                prompting = true;
                PromptResult? result;
                try { result = InlineEditPrompt.Ask(view.VisualElement, anchor, catalog, items, captureSnapshot); }
                finally { prompting = false; }
                if (closed) return true;
                view.VisualElement.Focus();
                if (result == null) return true;
                if (view.TextSnapshot != snapshot) { SetStatus(PompLanguage.Pick("POMP: 코드가 바뀌어 질문을 취소했어요.", "POMP: the code changed, so the question was cancelled.")); return true; }
                services.JoinableTaskFactory.RunAsync(() => services.Commands.RunPromptQuestionAsync(chat, result, view))
                    .Task.Forget(services.Logger, "Passing the question to the chat");
                return true;
            }
            private static void SetStatus(string text)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (Package.GetGlobalService(typeof(SVsStatusbar)) is IVsStatusbar statusbar) statusbar.SetText(text);
            }
            private void OnClosed(object sender, EventArgs e)
            {
                closed = true; Dismiss(); Bind(null);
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
